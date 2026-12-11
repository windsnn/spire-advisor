#!/usr/bin/env bash
# SpireAdvisorPlus 推理服务启停脚本（手机 / Linux / macOS 本机运行）
#
#   ./start_model.sh              # 后台启动
#   ./start_model.sh start -f     # 前台启动（日志直接刷屏）
#   ./start_model.sh stop
#   ./start_model.sh restart
#   ./start_model.sh status
#
# 可选参数：--host <addr>  --port <n>  --device <auto|cpu|cuda|mps>  --model <name>
set -u

ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
PY="$ROOT/.venv/bin/python"
SERVER="$ROOT/server/advisor_server.py"
MODELS="$ROOT/models"
VOCAB="$ROOT/vocab"

STATE_DIR="${SPIREADVISOR_HOME:-$HOME/.spireadvisor}"
PID_FILE="$STATE_DIR/advisor_server.pid"
LOG_FILE="$STATE_DIR/advisor_server.log"

HOST="127.0.0.1"
PORT="47800"
DEVICE="auto"
MODEL=""
FOREGROUND=0
ACTION="start"

die() { printf '\033[31m[错误]\033[0m %s\n' "$*" >&2; exit 1; }
info() { printf '\033[36m[信息]\033[0m %s\n' "$*"; }
ok() { printf '\033[32m[完成]\033[0m %s\n' "$*"; }

# ---- 参数解析 ----
while [ $# -gt 0 ]; do
    case "$1" in
        start|stop|restart|status) ACTION="$1" ;;
        -f|--foreground) FOREGROUND=1 ;;
        --host) HOST="${2:-}"; shift ;;
        --port) PORT="${2:-}"; shift ;;
        --device) DEVICE="${2:-}"; shift ;;
        --model) MODEL="${2:-}"; shift ;;
        -h|--help) sed -n '2,10p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) die "未知参数: $1（-h 查看用法）" ;;
    esac
    shift
done

mkdir -p "$STATE_DIR"

running_pid() {
    [ -f "$PID_FILE" ] || return 1
    local pid
    pid="$(cat "$PID_FILE" 2>/dev/null)"
    [ -n "${pid:-}" ] || return 1
    kill -0 "$pid" 2>/dev/null || return 1
    # 防止 PID 被系统复用后误判：确认确实是推理服务进程
    grep -q "advisor_server.py" "/proc/$pid/cmdline" 2>/dev/null || return 1
    printf '%s' "$pid"
}

port_open() {
    (exec 3<>"/dev/tcp/127.0.0.1/$PORT") 2>/dev/null && exec 3>&- && return 0
    return 1
}

do_status() {
    local pid
    if pid="$(running_pid)"; then
        ok "运行中 (PID $pid) -> tcp://$HOST:$PORT"
        [ -f "$LOG_FILE" ] && grep -E "READY|listening" "$LOG_FILE" | tail -1
        return 0
    fi
    if port_open; then
        info "端口 $PORT 已被其他进程占用（非本脚本启动的服务）"
        return 1
    fi
    info "未运行"
    return 1
}

do_stop() {
    local pid
    if ! pid="$(running_pid)"; then
        rm -f "$PID_FILE"
        info "未运行，无需停止"
        return 0
    fi
    info "正在停止 (PID $pid) ..."
    kill "$pid" 2>/dev/null
    for _ in $(seq 1 50); do
        kill -0 "$pid" 2>/dev/null || break
        sleep 0.2
    done
    if kill -0 "$pid" 2>/dev/null; then
        info "进程未响应，强制结束"
        kill -9 "$pid" 2>/dev/null
        sleep 0.5
    fi
    rm -f "$PID_FILE"
    ok "已停止"
}

do_start() {
    local pid
    if pid="$(running_pid)"; then
        info "已在运行 (PID $pid)，如需重启请用: $0 restart"
        return 0
    fi

    # ---- 环境检查 ----
    [ -f "$SERVER" ] || die "找不到服务端主程序: $SERVER"
    if [ ! -x "$PY" ]; then
        die "找不到 Python 环境: $PY
  请先在项目根目录执行以下两条命令创建环境：
    python3 -m venv .venv
    .venv/bin/pip install -r server/requirements.txt"
    fi
    [ -d "$MODELS" ] || die "找不到模型目录: $MODELS"
    if ! ls "$MODELS"/*.pt >/dev/null 2>&1; then
        die "模型目录里没有 .pt 权重: $MODELS
  请从 https://github.com/YuuLuo/spirenet/releases 下载后放进该目录。"
    fi
    if port_open; then
        die "端口 $PORT 已被占用，请换端口（如 --port 47900）或先停止占用该端口的进程。"
    fi

    local args=(
        -X utf8 -u -B "$SERVER"
        --models-dir "$MODELS"
        --vocab-dir "$VOCAB"
        --host "$HOST"
        --port "$PORT"
        --device "$DEVICE"
    )
    [ -n "$MODEL" ] && args+=(--model "$MODEL")

    if [ "$FOREGROUND" -eq 1 ]; then
        info "前台启动 tcp://$HOST:$PORT （Ctrl+C 结束）"
        # exec 会保留当前 shell 的 PID，提前写下来，status / stop 才能认出这个进程
        echo "$$" > "$PID_FILE"
        trap 'rm -f "$PID_FILE"' EXIT INT TERM
        exec "$PY" "${args[@]}"
    fi

    info "后台启动 tcp://$HOST:$PORT ..."
    : > "$LOG_FILE"
    nohup "$PY" "${args[@]}" > "$LOG_FILE" 2>&1 < /dev/null &
    local newpid=$!
    echo "$newpid" > "$PID_FILE"

    # 等模型加载完成（首次加载几个模型约需数秒到数十秒）
    local i
    for i in $(seq 1 120); do
        if grep -q "READY listening" "$LOG_FILE" 2>/dev/null; then
            ok "启动成功 (PID $newpid)"
            grep -E "READY listening" "$LOG_FILE" | tail -1
            info "日志: $LOG_FILE"
            return 0
        fi
        if ! kill -0 "$newpid" 2>/dev/null; then
            rm -f "$PID_FILE"
            printf '\033[31m[错误]\033[0m 服务启动失败，日志末尾：\n' >&2
            tail -25 "$LOG_FILE" >&2
            exit 1
        fi
        sleep 0.5
    done

    info "已启动但 60 秒内未见 READY（可能仍在加载权重），可稍后用 status 查看："
    tail -5 "$LOG_FILE"
}

case "$ACTION" in
    start) do_start ;;
    stop) do_stop ;;
    restart) do_stop; do_start ;;
    status) do_status ;;
esac

<#
Package a clean, self-contained QQ-group player release ZIP of SpireAdvisorPlus (non-broadcast edition)
at dist\SpireAdvisorPlus-v<Version>-STS2-v0.115.0.zip.

By default, produces a slim weight-free archive (no *.pt files bundled; leaves a clear placeholder
in models\ instructing players to drop downloaded .pt weights there). Pass -IncludeModels to bundle
local .pt weights explicitly.

NEVER modifies any Slay the Spire 2 installation or running processes.

Usage:
    # Default slim release ZIP (without .pt weights)
    powershell -ExecutionPolicy Bypass -File scripts\package_release_zip.ps1

    # Optional: include .pt weights explicitly
    powershell -ExecutionPolicy Bypass -File scripts\package_release_zip.ps1 -IncludeModels -ModelsSourceDir <dir>
#>
param(
    [switch]$NoBuild,
    [switch]$IncludeModels,
    [string]$ModelsSourceDir = "",
    [string[]]$ModelFiles = @(
        "IRONCLAD-s49r4-h18-v97070-ema.pt",
        "SILENT-s59r4-h18-v244774-ema.pt",
        "DEFECT-s48d12-h15-v104813-ema.pt",
        "REGENT-s58r4-h15-v64618-ema.pt",
        "NECROBINDER-s50r4-h12-v107696-ema.pt",
        "FOOL-s44fr4-h15-v255133-ema.pt"
    )
)

$ErrorActionPreference = 'Stop'
$repoDir = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$buildScript = Join-Path $PSScriptRoot 'build_mod.ps1'
$manifest = Get-Content -LiteralPath (Join-Path $repoDir 'mod\SpireAdvisorPlus.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$ver = $manifest.version
$gameVer = "v$($manifest.min_game_version)"
$pkgName = "SpireAdvisorPlus-v$ver-STS2-$gameVer"

$distRoot = Join-Path $repoDir 'dist'
$modDist = Join-Path $distRoot 'SpireAdvisorPlus'
$stageRoot = Join-Path $distRoot "_stage_$pkgName"
$pkgDir = Join-Path $stageRoot $pkgName
$zipPath = Join-Path $distRoot "$pkgName.zip"

if (-not $NoBuild) {
    & $buildScript
    if ($LASTEXITCODE -ne 0) { throw "build_mod.ps1 failed" }
}

$requiredBundledFiles = @(
    'SpireAdvisorPlus.dll',
    'SpireAdvisorPlus.json',
    'vocab\vocab.json',
    'vocab\catalog.json',
    'vocab\removal-ratings.json',
    'vocab\fair-localization-eng.json',
    'vocab\v01131\vocab.json',
    'vocab\v01131\catalog.json',
    'vocab\v01131\removal-ratings.json',
    'server\advisor_server.py',
    'server\infer.py',
    'server\mirror_probe.py',
    'server\protocol.py',
    'server\ux_guard.py',
    'server\requirements.txt',
    'server\start_server.ps1',
    'server\start_server.sh',
    'server\spire\structured_obs.py',
    'server\spire\public_inputs_v2.py',
    'server\spire\pubv2_rms.py',
    'server\spire\fool_mech.py',
    'server\spire\crystal_mech.py',
    'server\spire\crystal_mech_v2.py',
    'server\spire\class_deck_mech.py',
    'server\spire\combat_tactical_v2.py',
    'server\spire\pile_forecast_v1.py',
    'server\spire\pile_forecast_v2.py',
    'server\spire\macro_obs_v1.py',
    'server\spire\macro_pubrun_fix_v1.py',
    'server\spire\calc5_inputs.py',
    'server\spire\calc6_inputs.py',
    'server\spire\calc6r6_inputs_v1.py',
    'server\spire\draw_top_select_v1.py',
    'server\spire\dominated_and_power_first_v1.py',
    'server\spire\enchant_select_v1.py',
    'server\spire\orb_control_v1.py',
    'server\spire\fool_control_v1.py',
    'server\spire\defect_detail_v1.py',
    'server\spire\ironclad_control_v1.py',
    'server\spire\ironclad_control_v2.py',
    'server\spire\silent_control_v1.py',
    'server\spire\silent_control_v2.py',
    'server\spire\regent_control_v1.py',
    'server\spire\regent_control_v2.py',
    'server\spire\necro_control_v1.py',
    'server\spire\necro_control_v2.py'
)

foreach ($relReq in $requiredBundledFiles) {
    $req = Join-Path $modDist $relReq
    if (-not (Test-Path -LiteralPath $req)) {
        throw "Missing built mod output: $req"
    }
}

if (Test-Path -LiteralPath $stageRoot) { Remove-Item -LiteralPath $stageRoot -Recurse -Force }
if (Test-Path -LiteralPath $zipPath) { Remove-Item -LiteralPath $zipPath -Force }

New-Item -ItemType Directory -Force -Path `
    (Join-Path $pkgDir 'mod\SpireAdvisorPlus\vocab'), `
    (Join-Path $pkgDir 'server\spire'), `
    (Join-Path $pkgDir 'vocab'), `
    (Join-Path $pkgDir 'vocab\v01131'), `
    (Join-Path $pkgDir 'models') | Out-Null

# 1. Mod payload (ready to copy directly into <GameDir>\mods\SpireAdvisorPlus\ — includes bundled server/ & full vocab/ for auto-start!)
Copy-Item -Path (Join-Path $modDist '*') -Destination (Join-Path $pkgDir 'mod\SpireAdvisorPlus') -Recurse -Force

# 2. Lean non-broadcast Python inference server (strictly clean source files, zero __pycache__/logs)
$serverSrc = Join-Path $repoDir 'server'
foreach ($f in @('advisor_server.py', 'infer.py', 'mirror_probe.py', 'protocol.py', 'ux_guard.py', 'requirements.txt', 'start_server.ps1', 'start_server.sh')) {
    Copy-Item -LiteralPath (Join-Path $serverSrc $f) -Destination (Join-Path $pkgDir "server\$f")
}
Get-ChildItem -LiteralPath (Join-Path $serverSrc 'spire') -Filter '*.py' -File | ForEach-Object {
    Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $pkgDir "server\spire\$($_.Name)")
}

# 3. Full v0.114.0 vocab + catalog + removal-ratings + fair-localization-eng,
#    PLUS v0.113.1 compatibility vocab/catalog/removal-ratings (required for GitHub spirenet v1.0/v1.1 weights!)
$vocabSrc = Join-Path $repoDir 'vocab'
foreach ($f in @('vocab.json', 'catalog.json', 'removal-ratings.json', 'fair-localization-eng.json')) {
    $srcFile = Join-Path $vocabSrc $f
    if (-not (Test-Path -LiteralPath $srcFile)) { throw "Missing vocab file: $srcFile" }
    Copy-Item -LiteralPath $srcFile -Destination (Join-Path $pkgDir "vocab\$f")
}
$vocab1131Src = Join-Path $vocabSrc 'v01131'
foreach ($f in @('vocab.json', 'catalog.json', 'removal-ratings.json')) {
    $srcFile = Join-Path $vocab1131Src $f
    if (-not (Test-Path -LiteralPath $srcFile)) { throw "Missing v0.113.1 compat vocab file: $srcFile" }
    Copy-Item -LiteralPath $srcFile -Destination (Join-Path $pkgDir "vocab\v01131\$f")
}

# 4. Models directory: weight-free placeholder by default (pass -IncludeModels to bundle .pt weights)
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$crlf = "`r`n"

$modelsPlaceholder = @(
    '请将下载好的模型权重文件（.pt）直接放入本目录（models\）或游戏内 HUD「打开模型目录」指向的目录即可自动识别：',
    '',
    "  - 本版本（v$ver，适配游戏 v$gameVer）保持全部现有 SpireNet 权重 100% 兼容（词表与模型 ID 无破坏性变更），完整支持 Calc6r6（reset_flags=268434203，34 张表）、全 6 角色 1207 专精控制（v2.2 / Calc6r4 / 134216475）与恐惧模式（Dread）权重：",
    '      六角色推荐 EMA 权重（v2.2）：DEFECT-s48d12-h15-v104813-ema.pt / SILENT-s59r4-h18-v244774-ema.pt /',
    '      REGENT-s58r4-h15-v64618-ema.pt / NECROBINDER-s50r4-h12-v107696-ema.pt / IRONCLAD-s49r4-h18-v97070-ema.pt / FOOL-s44fr4-h15-v255133-ema.pt',
    '      同时支持最新 Calc6r6 及恐惧模式（Dread）权重，标准/恐惧自动双向热切换',
    '  - 100% 向后兼容 1130all（Calc3/Calc4）、GitHub SpireNet v2.0 / v2.1 权重及旧版 v1.1（rf=795，已内置 v0.113.1 兼容表），发布页：',
    '      https://github.com/YuuLuo/spirenet/releases',
    '  - 支持同角色同时放入 1 个标准权重与 1 个恐惧权重，自动模式会按当前对局自动匹配（也可在 F11 设置菜单中手动固定）。',
    '',
    '提示：本目录支持同时放入全部 6 个角色的 .pt 权重，且支持运行时热添加新角色权重，',
    '开局选对应角色与模式时会自动热切换模型并动态协商观测协议（795 / 6939 / 16775963 / 33553179 / 67107611 / 134216475 / 268434203），无需手动改配置或重启服务！'
) -join $crlf
[IO.File]::WriteAllText((Join-Path $pkgDir 'models\请把权重放这里.txt'), $modelsPlaceholder + $crlf, $utf8NoBom)

$bundledModels = @()
if ($IncludeModels) {
    foreach ($mf in $ModelFiles) {
        $cand = $null
        $repoModel = Join-Path $repoDir "models\$mf"
        if (Test-Path -LiteralPath $repoModel) {
            $cand = $repoModel
        } elseif ($ModelsSourceDir -and (Test-Path -LiteralPath (Join-Path $ModelsSourceDir $mf))) {
            $cand = Join-Path $ModelsSourceDir $mf
        }
        if ($cand) {
            Copy-Item -LiteralPath $cand -Destination (Join-Path $pkgDir "models\$mf")
            $bundledModels += $mf
        } else {
            Write-Warning "Model checkpoint not found (skipped): $mf"
        }
    }
}

# 5. Top-level docs & convenient double-click Windows launchers
# IMPORTANT: Keep ALL .bat files strictly 100% pure ASCII (zero non-ASCII bytes and no chcp 65001)
# to avoid the notorious Windows cmd.exe UTF-8 multibyte seek bug (where cmd.exe skips into the middle
# of a Chinese echo line and tries to execute Chinese text as a command on CP936/CP437 Windows).
# All Chinese banners, window titles, and guidance are rendered cleanly by server\start_server.ps1.
Copy-Item -LiteralPath (Join-Path $repoDir 'README.md') -Destination (Join-Path $pkgDir 'README.md')
Copy-Item -LiteralPath (Join-Path $repoDir 'LICENSE') -Destination (Join-Path $pkgDir 'LICENSE')

$asciiEnc = [System.Text.Encoding]::ASCII
function Write-PureAsciiBat {
    param([string]$Path, [string[]]$Lines)
    $text = ($Lines -join $crlf) + $crlf
    foreach ($ch in $text.ToCharArray()) {
        if ([int]$ch -ge 128) {
            throw "Non-ASCII character U+$(([int]$ch).ToString('X4')) detected in batch launcher: $Path"
        }
    }
    [IO.File]::WriteAllText($Path, $text, $asciiEnc)
}

$batAuto = @(
    '@echo off',
    'setlocal',
    'pushd "%~dp0"',
    'set "PS_EXE=%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe"',
    'if not exist "%PS_EXE%" set "PS_EXE=powershell.exe"',
    '"%PS_EXE%" -NoProfile -ExecutionPolicy Bypass -File "%~dp0server\start_server.ps1" %*',
    'set "EXIT_CODE=%ERRORLEVEL%"',
    'popd',
    'if not "%EXIT_CODE%"=="0" (',
    '    echo.',
    '    echo [SpireAdvisorPlus] Server exited with code %EXIT_CODE%. Please review the messages above.',
    '    pause',
    ')',
    'endlocal & exit /b %EXIT_CODE%'
)
Write-PureAsciiBat -Path (Join-Path $pkgDir '启动推理服务.bat') -Lines $batAuto

$modelsSection = if ($bundledModels.Count -gt 0) {
    $lines = ($bundledModels | ForEach-Object { "  - $_" }) -join "`n"
@"
本包已内置以下模型权重（models/ 目录）：
$lines
"@
} else {
@"
本压缩包【不含 .pt 模型权重文件】，请将下载好的角色权重直接放入模型目录即可自动识别：
  1) 全 6 角色最新 SpireNet v2.2（1207 控制架构）与 Calc6r6 / 恐惧模式（Dread）19M EMA 权重（兼容游戏 v0.115.0 / v0.114.0）：
       支持 铁甲战士 / 静默猎手 / 故障机器人 / 储君 / 亡灵契约师 / 愚者 全部标准与恐惧模式权重，
       同角色同时存放标准与恐惧权重时会自动按当前对局模式精准匹配。
  2) 100% 向后兼容 1130all（Calc3/Calc4）、GitHub SpireNet v2.0 / v2.1 / v1.1 权重：
       https://github.com/YuuLuo/spirenet/releases
       （已内置 v0.115.0/v0.114.0 与 v0.113.1 兼容词表）

支持同时放入全部 6 个角色的 .pt 权重，并支持运行时热添加新角色权重：
开局选对应角色与模式时会自动热切换模型并动态协商观测协议（795 / 6939 / 16775963 / 33553179 / 67107611 / 134216475 / 268434203），无需手动改配置或重启服务！
"@
}

$guide = @"
====================================================================
  SpireAdvisorPlus v$ver — 《杀戮尖塔2》($gameVer) 玩家版 AI 顾问与自动爬塔
====================================================================

本压缩包为【非直播纯净玩家精简版】，不含任何 OBS / 直播导播台组件。
严格遵循公平原则：仅读取玩家屏幕公开信息，不读牌序/随机种子，不改存档与游戏规则。

--------------------------------------------------------------------
一、放入模型权重（models/ 目录）
--------------------------------------------------------------------
$modelsSection

--------------------------------------------------------------------
二、快速安装与使用（零 Python 自动引导，开箱即用！）
--------------------------------------------------------------------
方式 A（推荐：全自动随游戏启停，无需手动开黑框）：
  1) 将本包内的整个文件夹：
         mod\SpireAdvisorPlus
     复制到《杀戮尖塔2》游戏目录下的 mods\ 文件夹中，最终路径形如：
         <你的Steam库>\steamapps\common\Slay the Spire 2\mods\SpireAdvisorPlus\SpireAdvisorPlus.dll
  2) 启动游戏，在【设置 → Mods】中勾选启用 SpireAdvisorPlus（首次启用按游戏提示重启一次）。
  3) 在游戏右上角 HUD 面板点击【📂 打开模型目录】（默认位于 %LOCALAPPDATA%\SpireAdvisor\models\），
     将下载好的 .pt 权重文件直接放进去（也可放到 <游戏目录>\mods\SpireAdvisorPlus\models\）。
     放好后无需重启游戏，Mod 会在几秒内自动检测到模型并在后台启动推理服务，关游戏自动退出零残留！

方式 B（可选：手动启动本地推理服务窗口）：
  1) 将下载好的 .pt 权重放入本解压包的 models\ 目录。
  2) Windows 直接双击【启动推理服务.bat】（macOS / Linux 运行 sh server/start_server.sh）。
  3) 看到 listening on tcp://127.0.0.1:47800 即启动成功；进游戏后 Mod 会自动接入外部服务，绝不冲突。

零 Python 自动引导说明：
  * 无需自己提前安装 Python！如果本机已有 64 位 Python 3.10~3.13 会自动创建 ~/.spireadvisor/venv；
    如果本机完全没装 Python（或系统 Python 创建环境失败），会自动从华为云/阿里云镜像或官网下载
    仅约 11 MB 的绿色便携版 Python 3.11 解压到 ~/.spireadvisor/py311（免管理员权限、不改系统 PATH）。
  * 首次运行会自动安装 torch 与 numpy（约 1~3 分钟，支持阿里云/腾讯云/清华国内镜像回退与断点自愈）；
    后续每次启动几秒即连！

--------------------------------------------------------------------
三、快捷键一览
--------------------------------------------------------------------
  F6          开 / 关 画面 Top-K 高亮框（默认开）
  F7          展开 / 收起 详情信息（Δlogit、策略熵、耗时等）
  F8          显示 / 隐藏 HUD 面板
  F9          单步辅助点击（默认关闭，可在 F11 设置菜单中开启）
  F10         开 / 关 自动爬塔（默认关闭；开启后 AI 按设定节奏自动操作）
  F11         打开 / 关闭【游戏内设置菜单】（也可直接点击 HUD 右上角 ⚙ 设置 按钮；Esc 关闭）

--------------------------------------------------------------------
四、游戏内设置菜单（F11）与全部时长调节
--------------------------------------------------------------------
在游戏内按 F11 或点击 HUD 顶部【⚙ 设置(F11)】按钮即可打开设置窗口，
支持 4 档一键节奏预设（极速 / 标准 / 舒适观赏 / 慢速解说）、核心开关、
滑块 + [-]/[+] 微调，所有修改【实时生效并自动保存】，支持一键【恢复默认】：

  【功能开关】
   - 自动爬塔 (F10)
   - 画面高亮 (F6)
   - 单步辅助点击 (F9)
   - 结算后自动开新局（默认 AUTO / -1 跟随上局模式、角色与进阶，支持标准与恐惧模式及恐惧轮换角色；可在设置菜单指定重开模式/固定角色/A0~A10；有未完成存档时会优先继续而非放弃）
   - 自动运行时后台保活（切出窗口不降帧、不静音）
   - 自动启停本地服务（含一键打开模型目录 / 重启服务 / 下载权重按钮）

  【全部 12 项时长 / 延迟设置】
   1. 战斗出牌 / 用药间隔         默认  650 ms（范围 50 ~ 15000 ms）
   2. 战斗结束回合延迟             默认  800 ms（范围 50 ~ 15000 ms）
   3. 选牌界面每步延迟             默认  900 ms（范围 50 ~ 15000 ms）
   4. 选地图路线延迟               默认 1500 ms（范围 50 ~ 30000 ms）
   5. 商店/事件/火堆/奖励延迟      默认 1500 ms（范围 50 ~ 30000 ms）
   6. 打开商店货架等待             默认  800 ms（范围 600 ~ 15000 ms）
   7. 自动推进 / 拾金币延迟        默认  500 ms（范围 50 ~ 15000 ms）
   8. 结算界面停留时长             默认 4000 ms（范围 500 ~ 30000 ms）
   9. 主菜单自动开局等待           默认 2500 ms（范围 500 ~ 30000 ms）
  10. 决策画面扫描间隔             默认  100 ms（范围 30 ~ 2000 ms）
  11. 防悬浮窗遮挡延迟 (0=关)      默认 1000 ms（范围 0 ~ 10000 ms）
  12. 防连点冷却时长               默认 3500 ms（范围 500 ~ 15000 ms）

--------------------------------------------------------------------
五、v$ver 主要更新与修复
--------------------------------------------------------------------
  - 修复选牌界面悬停后「推荐」跳到另一张同名卡的问题：
      * 现象：在「移除 / 变化 / 升级」这类界面里有多张同名卡（例如 4 张打击）时，鼠标悬停会让金色推荐框连同百分比一起
        换到另一张打击上，看起来像 AI 改主意了。
      * 原因：同名卡在模型眼里是【同一个选项】（一个概率），高亮却按界面节点顺序去取「第一个」实例；悬停时游戏会重排
        节点并插入悬停预览用的卡片节点（与真卡是同一张卡），于是框和 F9 点击都可能落到另一张、甚至落到预览上。
      * 现在：高亮与 F9 共用同一套定位，固定绑定到该选项在候选列表里的代表实例，并排除所有悬停预览节点；同一次决策内
        不再重新绑定，悬停、动画、滚动都不会让推荐换卡。AI 的概率本身没有变化。
  - 修复「手操拟合度」的计分口径（上一版有几处会算出明显不合理的结果）：
      * 奖励界面：AI 建议全部跳过而你拿了无用奖励时，原来会算出接近 100% 的高分（公式方向写反），现在越低越好；
        拿了推荐奖励再加一点不推荐的，也不会比什么都不拿分更低。
      * 商店界面：把「离开商店」一起算进竞争项，AI 想攒钱时乱买不会白拿满分。
      * 多张选牌：确认 / 取消 / 跳过作为竞争项一起参与比价，选了一部分就停不再算满分。
      * 水晶球：每次揭示都按揭示后的最新局势重新计分（原来是按第一次的报价表冻结）。
      * 同名奖励（两份同额金币、两瓶同款药水）不再互相覆盖。
      * 在奖励 / 商店界面顺手喝药、丢药水，不再把已积累的整屏计分清空。
      * 战斗里有多张同名手牌时，按界面显示的合并概率计分（原来按单张算，会让拟合度虚高）。
      * 只有唯一合法动作的强制步骤（如带药水时的开箱）不再被算成一步 100% 的满分决策。
      * 权重改为按「同样多选项全部均分」的最大不确定性归一化：AI 在 15 张牌里给出 75% 的明确推荐，不再被压到最低档
        （原来以固定的 1 bit 当分母，选项一多就全部饱和成「AI 也拿不准」）。
  - 修复「升级（锻造）/ 移除 / 变化」这类选牌界面的拟合度算错：
      * 现象：先点一张低权重牌 → 拟合度掉到很低；点「取消」改选高权重牌 → 变成接近满分；之后无论再点哪张都停在满分。
      * 原因：勾选预览被当成了最终决策。每次点牌都在累加概率质量，而「取消勾选」这一步被直接忽略，于是已选张数 k 与
        分子分母一起虚增，累加到后面必然算出 ~100%。
      * 现在：整张选牌界面算【一个决策点】。勾选、取消勾选、来回预览全部不计分，只有点确认 / 选满自动提交 / 取消整个
        界面时才按最终结果结算一次；即使中途取消重选，也只会留下最终那一次的分数。
  - 修复拟合度的「全局」范围：改为按对局种子识别同一局，存档后继续游戏（SL）不再把本局已记录的楼层清空；只有真正
    回到更早楼层时才丢弃被放弃的后续楼层，开新局从 0 重新统计。
  - 「拟合」悬浮窗文案重写：明确写出统计范围（本局全部手操、F9/F10 不计）、加权拟合度与「首选一致步数」的区别；
    分维度改为「战术出牌 / 局外构筑」，最大分歧改按「AI 把握程度 × 偏离程度」排序，并逐步标注双方概率。
  - 新增【手操拟合度】：HUD 指标行实时显示本局你的出牌/选牌与 AI 策略的一致度（100% = 每一步都与 AI 首选相同），
      * 单步得分按 exp(Δlogit) 计算：AI 认为两张牌 46%/44% 时选次优仍计 ~96%，只有真正逆着强偏好才会明显掉分。
      * 按策略熵加权：唯一解 / 闭眼过牌 / 强制推进的回合权重自动降低，让关键抉择说话。
      * 仅统计你【手动】做出的决策；F9 单步辅助与 F10 自动接管执行的步骤整步跳过，绝不用 AI 跟自己比刷成 100%。
      * 鼠标悬停在「拟合」上可查看本局手操步数、与 AI 首选一致的步数、分维度（战术 / 局外）得分，以及分歧最大的 3 步
        （层数 / 你的选择 / AI 首选 / 双方概率 / 该步认可度）。
      * 所有「多次点选、顺序无关」的界面都按首屏冻结报价计分，先后顺序完全不影响结果：
         - 奖励：整屏按「拿到的概率质量 / 冻结表里最优的同样多张」计分，并把「跳过」作为竞争项；拿走全部推荐项就是 100%
         - 商店：整篮对着进店时的报价表打分（买几件就跟最优的前几件比），「离开商店」同样纳入竞争项
         - 多张选牌：按整组计算，与最优 k 张相比，选哪张先后无关
         - 水晶球：每次揭示后按最新局势重新计分
      * 战斗仍逐步独立计分（出牌顺序真实影响牌序与能量，本就有序）。
      * 跳过选牌后返回重选只记最终结果，不会因为多操作一次而掉分。
      * 读档（SL）或回到上一层会丢弃被放弃的后续楼层，已完成楼层保留；开新局才清零。
      * 可在 F11 设置【手操拟合度】开关中随时关闭；F11 另有【分维度拟合】开关，可把战术与宏观分开显示。
  - 安卓 / 手机端：奖励选牌与「选一张牌」界面是二次确认（第一次点牌只是钉住卡面，再由注入的确认按钮提交），
    接管现在会自动按下该按钮；桌面上不存在该节点，行为不变。
  - 全面适配《杀戮尖塔2》官方 v0.115.0（更新 MelodyCmd.Walk / ConductorsBaton / YahPower / DamagePreviewTiming 编码接口并刷新 v0.115.0 英文词表基线；现有全部权重 100% 兼容免重训）。
  - 稳定性与核心 Bug 修复：
      * 修复 Windows 托管服务子进程继承游戏存档句柄导致的 progress.save / current_run.save 存档锁故障（采用 Win32 PROC_THREAD_ATTRIBUTE_HANDLE_LIST 精准白名单隔离并剥离 SENTRY_GODOT_LIB_PATH）。
      * 修复自动爬塔打开商店后在 0.4s 遗物闪烁动画期间触发购买引发的 NMerchantCard.DoRelicFlash 空指针崩溃（Harmony 异步等待 + 商店打开最小延迟保护 600ms）。
      * 修复 47800 端口被其他软件占用时误判为推理服务的假连接问题（改用协议 hello 握手探测，遇到非 SpireAdvisorPlus 占用时自动回退可用空闲端口）。
      * 修复首次安装 torch/numpy 依赖自检吞错导致的 1+ 小时循环重装问题（支持 Microsoft Store Python / pymanager 识别，捕获真实 import torch 报错，识别 VC++/DLL/虚拟内存错误立即熔断并给出清晰指引）。
      * 修复孤注一掷（TheGambitPower）防斩杀悬崖计算盲区、补齐 UXGuard 对多莉之镜禁复制诅咒 / 提琴×赌博筹码防空弃 / 熔岩灯与飞翼吊坠遗物顺序 / 异质菌与星尘免毒杀等护航规则，修复 Apple Silicon MPS int64 scatter_reduce 兼容问题。
  - 界面与易用性升级：
      * HUD 与 F11 设置栏完整展示 Mod 版本号、完整模型文件名与训练步数 vXXXXXX 及协议标签（不再裁切尾部版本号）。
      * F11 新增「自定义速度模板」（一键命名保存、覆盖、切换、删除全部 12 项时长与扫描参数）。
      * F11 新增「界面语言」单语言切换（跟随游戏 / 简体中文 / English，无中英混排，实时刷新）。
      * 掌机与高缩放体验优化：HUD 标题栏新增可点击「详情」「收起（折叠为可点击迷你条）」按钮；F11 新增实时 HUD 缩放滑块（65%–180%）、显示条数 Top-N、概率截断 Top-P 与战斗附带行开关，并优化窄屏流式换行与滚动条防溢出。
  - 清理历史遗留的仅猎手/仅机器人旧批处理启动器，统一使用【启动推理服务.bat】与游戏内自动热切换。

--------------------------------------------------------------------
六、历史版本要点（v1.5.0 / v1.4.0 / v1.3.0 / v1.2.0）
--------------------------------------------------------------------
  - v1.5.0：修复 Trial（审判）事件弃局弹窗卡死与循环；支持 S49 结构化观测与热添加多角色切换；
    全面加固零 Python 引导（Windows Job Object 进程树清理、并发引导锁 .bootstrap.lock、venv/pip 断点自愈、
    curl/IWR 镜像回退、主线程零卡顿）；升级 UXGuard v6。
  - v1.4.0：内置本地推理服务自动启停与零 Python 绿色便携版引导（约 11 MB）。
  - v1.3.0 / v1.2.0：配套 SpireNet v2.0 权重并内置 v0.113.1 兼容词表；兼容 BaseLib 等其他 Mod；
    修复残留悬浮说明框遮挡画面及瓶中精灵 / 蜥蜴尾巴复活误判问题。

--------------------------------------------------------------------
七、常见问题
--------------------------------------------------------------------
  Q1: HUD 提示“未找到模型权重”或“未连接推理服务”？
  A1: 请点击 HUD 上的【📂 打开模型目录】确认已放入 .pt 权重文件；首次启动安装 torch/numpy 需 1~3 分钟
      （HUD 会实时显示进度，可点【📄 查看进度日志】查看详情）。若手动运行外部服务，请确认已显示
      listening on tcp://127.0.0.1:47800。

  Q2: 配置文件和日志在哪里？
  A2: 本地安装时配置保存在 <游戏目录>\mods\SpireAdvisorPlus\SpireAdvisor.config.json，
      Steam 创意工坊安装时保存在 %LOCALAPPDATA%\SpireAdvisor\SpireAdvisor.config.json；
      日志保存在 %LOCALAPPDATA%\SpireAdvisor\advisor.log（引导日志为 server_bootstrap.log）。

  Q3: 没有独立显卡（仅 CPU）能运行吗？
  A3: 可以！推理服务默认 -Device auto（有 CUDA/MPS 优先用 GPU，否则自动用 CPU）；
      单帧推理在 CPU 上通常仅需几十毫秒。也可手动传 -Device cpu 启动。

更多模型权重与开源代码：https://github.com/YuuLuo/spirenet
"@
[IO.File]::WriteAllText((Join-Path $pkgDir '使用说明.txt'), ($guide -replace "`r?`n", $crlf) + $crlf, $utf8NoBom)

# Purge any transient/generated artifacts from staging before validation & zipping
Get-ChildItem -LiteralPath $pkgDir -Recurse -Directory -Force -ErrorAction SilentlyContinue |
    Where-Object { $_.Name -ieq '__pycache__' } |
    ForEach-Object { Remove-Item -LiteralPath $_.FullName -Recurse -Force }
Get-ChildItem -LiteralPath $pkgDir -Recurse -File -Force -ErrorAction SilentlyContinue |
    Where-Object {
        $_.Extension -in @('.pyc', '.pyo', '.log') -or
        $_.Name -ieq 'SpireAdvisor.config.json'
    } |
    ForEach-Object { Remove-Item -LiteralPath $_.FullName -Force }

# Validate all critical bundled files in both mod\SpireAdvisorPlus\ and top-level server\/vocab\
foreach ($relReq in $requiredBundledFiles) {
    $inMod = Join-Path $pkgDir ("mod\SpireAdvisorPlus\" + $relReq)
    if (-not (Test-Path -LiteralPath $inMod)) {
        throw "Staged release ZIP mod payload missing required file: $inMod"
    }
}
foreach ($relTop in @(
    'server\advisor_server.py',
    'server\infer.py',
    'server\mirror_probe.py',
    'server\protocol.py',
    'server\ux_guard.py',
    'server\requirements.txt',
    'server\start_server.ps1',
    'server\start_server.sh',
    'server\spire\structured_obs.py',
    'server\spire\public_inputs_v2.py',
    'server\spire\pubv2_rms.py',
    'server\spire\fool_mech.py',
    'server\spire\crystal_mech.py',
    'server\spire\crystal_mech_v2.py',
    'server\spire\class_deck_mech.py',
    'server\spire\combat_tactical_v2.py',
    'server\spire\pile_forecast_v1.py',
    'server\spire\pile_forecast_v2.py',
    'server\spire\macro_obs_v1.py',
    'server\spire\macro_pubrun_fix_v1.py',
    'server\spire\calc5_inputs.py',
    'server\spire\calc6_inputs.py',
    'server\spire\calc6r6_inputs_v1.py',
    'server\spire\draw_top_select_v1.py',
    'server\spire\dominated_and_power_first_v1.py',
    'server\spire\enchant_select_v1.py',
    'server\spire\orb_control_v1.py',
    'server\spire\fool_control_v1.py',
    'server\spire\defect_detail_v1.py',
    'server\spire\ironclad_control_v1.py',
    'server\spire\ironclad_control_v2.py',
    'server\spire\silent_control_v1.py',
    'server\spire\silent_control_v2.py',
    'server\spire\regent_control_v1.py',
    'server\spire\regent_control_v2.py',
    'server\spire\necro_control_v1.py',
    'server\spire\necro_control_v2.py',
    'vocab\vocab.json',
    'vocab\catalog.json',
    'vocab\removal-ratings.json',
    'vocab\fair-localization-eng.json',
    'vocab\v01131\vocab.json',
    'vocab\v01131\catalog.json',
    'vocab\v01131\removal-ratings.json'
)) {
    $inTop = Join-Path $pkgDir $relTop
    if (-not (Test-Path -LiteralPath $inTop)) {
        throw "Staged release ZIP top-level payload missing required file: $inTop"
    }
}

# 6. Create clean ZIP archive
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stageRoot,
    $zipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false
)

# Clean staging folder
Remove-Item -LiteralPath $stageRoot -Recurse -Force

$zipInfo = Get-Item -LiteralPath $zipPath
$zipSha = (Get-FileHash -Algorithm SHA256 -LiteralPath $zipPath).Hash.ToLower()
Write-Host ""
Write-Host "============================================================"
Write-Host "Release ZIP ready -> $zipPath"
Write-Host ("  Size   : {0:N0} bytes ({1:N2} MiB)" -f $zipInfo.Length, ($zipInfo.Length / 1MB))
Write-Host "  SHA256 : $zipSha"
$modelsSummary = if ($bundledModels.Count -gt 0) { $bundledModels -join ', ' } else { 'none (weight-free slim release; placeholder added in models\)' }
Write-Host "  Models : $modelsSummary"
Write-Host "============================================================"

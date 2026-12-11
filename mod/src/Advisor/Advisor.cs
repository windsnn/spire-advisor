using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Godot;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Decisions;
using SpireAdvisor.Game;
using SpireAdvisor.Net;
using SpireAdvisor.Ui;
using SpireHost.Driver;

namespace SpireAdvisor.Advisor;

/// <summary>
/// Per-frame loop (SceneTree.process_frame): scan the game for a decision point, encode the public observation frame,
/// query the local inference server asynchronously, update the HUD + Top-K UI highlights, and optionally drive
/// watchable auto-play (F10). Runs on the main thread and never blocks on network I/O.
/// </summary>
public sealed class AdvisorLoop : IDisposable
{
    private readonly Config _cfg;
    private readonly string _configPath;
    private readonly FrameSource _frames;
    private readonly Node _root;
    private readonly Scanner _scanner;
    private readonly AdvisorClient _client;
    private readonly ManagedServer? _server;
    private Hud _hud = null!;
    private readonly TopBarWinRate _topBarWinRate;
    private readonly TopBarHpPopup _hpPopup;
    private SettingsPanel _settings = null!;
    private Highlighter _marks = null!;
    private bool _pendingUiRebuild;
    private readonly AutoPlay _autoPlay;
    private readonly Key _highlightKey, _toggleKey, _detailKey, _assistKey, _autoplayKey, _settingsKey;
    private bool _highlightDown, _toggleDown, _detailDown, _assistDown, _autoplayDown, _settingsDown;
    private int _seenConnectGen = -1;
    private string _liveModelName = "";
    private string _liveModelFile = "";
    private int _liveModelVersion;
    private string _liveModelCharacter = "";
    private bool? _liveModelIsDread;
    private string _liveFrameCharacter = "";
    private string _liveSelectionMode = "auto";
    private string _liveSelectedModel = "auto";
    private string _autoSwitchError = "";
    private string _modelSwitchError = "";
    private readonly List<ModelOption> _availableModels = new List<ModelOption>();
    private long _controlSerial;
    private long _pendingSelectSerial;
    private bool _modelSwitching;
    private bool _autoPlayMismatchPaused;
    private int _rfMismatchStreak;
    private int _lastMismatchRf;
    private double _lastFrameMs;
    private CardSelectKind _shownSelKind;
    private readonly List<CardModel> _shownPicked = new List<CardModel>();
    private CardSelectBuilder? _shownSelection;
    private int _shownAutoIndex = -1;
    private readonly string _session = Guid.NewGuid().ToString("N").Substring(0, 8);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _nextScan;

    // ---- the decision point on screen ----
    private ulong _lastHash;
    private int _lastEpisode = -1;
    private int _step;
    private int _autoSteps;
    private bool _skipNextStepIncrement;
    private long _serial;
    private long _shownSerial = -1;
    private readonly List<LegalAction> _shownActions = new List<LegalAction>();
    private readonly List<string> _shownLabels = new List<string>();
    private DecisionKind _shownKind;
    private ScanState _shownState;
    // Whether the shown decision belongs to combat (a COMBAT frame, or a card pick raised inside a combat).
    private bool _shownInCombat;
    private string _contextLine = "";
    private JsonObject? _reply;
    private double? _runPwin;
    private double _encodeMs;

    // ---- the previous ASKED decision, until the action taken there is known ----
    private readonly List<LegalAction> _asked = new List<LegalAction>();
    private readonly List<string> _askedLabels = new List<string>();
    private DecisionKind _askedKind;
    private CardSelectBuilder? _askedSelection;
    private int[] _askedPicked = Array.Empty<int>();
    private bool _askedOpen;
    private ulong _askedHash;
    private int _askedStep = -1;
    private int _askedFloor;
    private bool _askedByAi;
    private int _prevAction = -1;
    private int _prevStepId = -1;
    private bool _shownMapPeek;
    private bool _askedInCombat;
    private JsonObject? _askedReply;

    private string _lastError = "";
    private string _serverError = "";
    private string _autoPlayWarning = "";
    private string _fitTipCache = "";
    private string _fitTipKey = "";

    /// <summary>Agreement between the player's own choices and the model's policy, accumulated for this run.</summary>
    private readonly FitTracker _fit = new FitTracker();

    /// <summary>Multi-pick accumulator for the card-select prompt currently open (one entry per prompt, not per pick).</summary>
    private FitAccum? _fitAccum;

    /// <summary>Accumulator for a free-take list screen (reward / shop shelf / treasure relic), one entry per screen.</summary>
    private FitSet? _fitSet;

    /// <summary>A takeable list screen: the values frozen when it was first acted on, plus what was taken since.</summary>
    private sealed class FitSet
    {
        public string Key = "";
        public string Kind = "";
        public string KindLabel = "";
        public int Floor;
        public double EntropyNorm;

        /// <summary>True for a free-take list (reward) scored as one collected/total entry; false for a shop shelf
        /// whose purchases are each committed on their own against the frozen table.</summary>
        public bool Collect = true;

        public double ProceedProb;
        public string ProceedLabel = "";

        public readonly List<(string Label, double Prob)> Offered = new List<(string Label, double Prob)>(8);
        public readonly List<int> TakenIndices = new List<int>(8);
        public readonly List<string> Taken = new List<string>(8);
    }

    /// <summary>The scanner episode this statistic belongs to (changes whenever the game swaps out the RunState).</summary>
    private int _fitEpisode = -1;

    /// <summary>Highest floor seen, so moving backwards can drop the abandoned future.</summary>
    private int _lastFitFloor;

    /// <summary>Picks of one card-select prompt, scored as a SET against the first snapshot so the pick order never
    /// matters and the shrinking candidate list cannot make the last pick look like a free 100%.</summary>
    private sealed class FitAccum
    {
        public string Key = "";
        public int Floor;
        public string Kind = "";
        public bool IsCombat;
        public double ChosenMass;
        public double EntropyNorm;
        public double StopProb;
        public string StopLabel = "";
        public readonly List<string> Chosen = new List<string>(4);

        /// <summary>Frozen probability of every candidate at the FIRST pick, keyed by option ordinal.</summary>
        public readonly Dictionary<int, double> Offered = new Dictionary<int, double>();

        /// <summary>Label per ordinal, for the tooltip.</summary>
        public readonly Dictionary<int, string> Labels = new Dictionary<int, string>();

        /// <summary>Copies available per ordinal (a merged pile option can be picked more than once).</summary>
        public readonly Dictionary<int, int> Copies = new Dictionary<int, int>();

        /// <summary>Picks taken per ordinal.</summary>
        public readonly Dictionary<int, int> Picked = new Dictionary<int, int>();
    }

    /// <summary>The current ASK decision with its reply, for assist / auto-play (null otherwise).</summary>
    public Decision? AskDecision { get; private set; }

    public JsonObject? AskReply => _shownState == ScanState.Ask && _shownSerial == _serial ? _reply : null;

    public ScanResult? LastScan { get; private set; }

    /// <summary>Incremented on every scanner Step() so AutoPlay never double-fires on a stale LastScan.</summary>
    public long ScanGeneration { get; private set; }

    /// <summary>Active run context for read-only Harmony trackers (e.g. DrawKnowledgeTracker).</summary>
    public RunContext? CurrentRunContext => _scanner.EnsureRunContext();

    /// <summary>Active run context queried inside Harmony draw-knowledge hooks (never wipes in-flight _op.Value).</summary>
    public RunContext? CurrentRunContextFromHook => _scanner.EnsureRunContext(fromHook: true);

    /// <summary>Content hash of the most recently encoded decision frame (changes on every distinct game state).</summary>
    public ulong DecisionHash => _lastHash;

    public void RequestImmediateScan() => _nextScan = 0;

    public AdvisorLoop(Config cfg, string configPath, FrameSource frames, Node root, ManagedServer? server = null)
    {
        _cfg = cfg;
        _configPath = configPath;
        _frames = frames;
        _root = root;
        _server = server;
        _scanner = new Scanner(frames);
        _autoPlay = new AutoPlay(cfg);
        RefreshBackgroundGuard();
        _client = new AdvisorClient(cfg.ServerHost, server != null && cfg.AutoManageServer ? server.EffectivePort : cfg.ServerPort);
        if (server != null)
        {
            server.EffectivePortChanged += port => _client.SetPort(port);
            server.ServerReady += () => _client.WakeReconnect();
        }
        _highlightKey = ParseKeyOrDefault(cfg.HighlightKey, Key.F6);
        _detailKey = ParseKeyOrDefault(cfg.DetailKey, Key.F7);
        _toggleKey = ParseKeyOrDefault(cfg.ToggleKey, Key.F8);
        _assistKey = ParseKeyOrDefault(cfg.AssistKey, Key.F9);
        _autoplayKey = ParseKeyOrDefault(cfg.AutoplayKey, Key.F10);
        _settingsKey = ParseKeyOrDefault(cfg.SettingsKey, Key.F11);
        _topBarWinRate = new TopBarWinRate(cfg.ShowTopbarWinrate, cfg.ShowCombatHpLoss);
        _hpPopup = new TopBarHpPopup(_root, _cfg.HudScale);
        _hpPopup.HpModified = () =>
        {
            _lastHash = 0;
            _nextScan = 0;
        };
        _hpPopup.RewindAvailabilityQuery = () =>
        {
            bool zh = Labels.Chinese;
            if (FloorHistory.IsRestoring)
            {
                return (false, zh ? "正在回到上一层..." : "Rewinding floor...");
            }
            if (FloorHistory.TryPeekPreviousFloor(out FloorHistory.FloorSnapshot? prev) && prev != null)
            {
                return (true, zh ? $"回到上一层 (第 {prev.DisplayFloor} 层)" : $"Back to Floor {prev.DisplayFloor}");
            }
            return (false, zh ? "暂无更早楼层存档" : "No earlier floor saved");
        };
        _hpPopup.RewindRequested = () =>
        {
            bool zh = Labels.Chinese;
            if (FloorHistory.IsRestoring)
            {
                return (false, zh ? "正在回退中，请稍候" : "Rewind in progress");
            }
            if (!FloorHistory.TryPeekPreviousFloor(out _))
            {
                return (false, zh ? "暂无更早楼层可回退" : "No previous floor snapshot");
            }
            if (_autoPlay.Enabled)
            {
                _autoPlay.Enabled = false;
                _autoPlay.ResetPending();
                RefreshBackgroundGuard();
                _settings.RefreshFromConfig();
                SyncAutoplayBadge();
            }
            _hpPopup.Hide();
            ResetRunState();
            _ = TriggerFloorRewindAsync();
            return (true, "");
        };
        _autoPlay.OnAutoPaused = msg =>
        {
            _autoPlayWarning = msg;
            RefreshBackgroundGuard();
            _settings.RefreshFromConfig();
            SyncAutoplayBadge();
            ConnectionStatus(null);
            Render();
        };
        BuildUi(
            hudPos: new Vector2(cfg.HudX, cfg.HudY),
            hudVisible: cfg.StartVisible,
            hudDetailed: cfg.StartDetailed,
            hudCollapsed: cfg.HudCollapsed,
            settingsPos: null,
            reopenSettings: false);
    }

    private void BuildUi(
        Vector2 hudPos,
        bool hudVisible,
        bool hudDetailed,
        bool hudCollapsed,
        Vector2? settingsPos,
        bool reopenSettings)
    {
        _hud = new Hud(_root, _cfg.HudScale, hudPos, hudVisible, hudDetailed, hudCollapsed);
        _hud.SetKeysHint(_cfg.DetailKey, _cfg.ToggleKey, _cfg.SettingsKey, _cfg.AutoplayKey);
        _marks = new Highlighter(_root, _cfg.HudScale) { Enabled = _cfg.HighlightEnabled };
        _settings = new SettingsPanel(
            _root,
            _cfg,
            _configPath,
            _cfg.HudScale,
            () => _autoPlay.Enabled,
            en => SetAutoplayEnabled(en, "settings"),
            _server,
            initialPosition: settingsPos);
        _settings.Changed = () =>
        {
            _autoPlay.ApplyConfig(_cfg);
            _marks.Enabled = _cfg.HighlightEnabled;
            _marks.Clear();
            _topBarWinRate.Enabled = _cfg.ShowTopbarWinrate;
            _topBarWinRate.ShowHpLoss = _cfg.ShowCombatHpLoss;
            _topBarWinRate.Sync(IsInSoloRun());
            _lastMarked = -1;
            RefreshBackgroundGuard();
            SyncAutoplayBadge();
            Render();
        };
        _settings.UiRebuildRequested = () => _pendingUiRebuild = true;
        _settings.Closed = () =>
        {
            _lastMarked = -1;
            _nextScan = 0;
            SyncAutoplayBadge();
        };
        _settings.SelectModelRequested = RequestSelectModel;
        _settings.RefreshModelsRequested = () => RequestListModels(refresh: true);
        _hud.AutoplayToggled = () => SetAutoplayEnabled(!_autoPlay.Enabled, "hud");
        _hud.OpenSettings = () => _settings.Toggle();
        _hud.DetailToggled = () => Render();
        _hud.CollapsedChanged = collapsed =>
        {
            _cfg.HudCollapsed = collapsed;
            try { _cfg.Save(_configPath); } catch { }
        };
        _hud.Moved = p =>
        {
            _cfg.HudX = p.X;
            _cfg.HudY = p.Y;
            try { _cfg.Save(_configPath); } catch { }
        };
        SyncSettingsModelState();
        SyncAutoplayBadge();
        if (reopenSettings)
        {
            _settings.Show();
        }
    }

    private void RebuildUiNow()
    {
        _pendingUiRebuild = false;
        bool wasSettingsOpen = _settings.Visible;
        Vector2 settingsPos = _settings.PanelPosition;
        Vector2 hudPos = _hud.Position;
        bool hudVisible = _hud.Visible;
        bool hudDetailed = _hud.Detailed;
        bool hudCollapsed = _hud.Collapsed;

        Labels.Detect(_cfg.Language);
        Entry.EnsureFontsForCurrentLanguage();

        try { _settings.Dispose(); } catch { }
        try { _hud.Dispose(); } catch { }
        try { _marks.Dispose(); } catch { }

        _hpPopup.SetScale(_cfg.HudScale);
        _hpPopup.RefreshLanguage();
        BuildUi(hudPos, hudVisible, hudDetailed, hudCollapsed, settingsPos, wasSettingsOpen);

        if (AskDecision != null && LastScan != null)
        {
            _shownLabels.Clear();
            for (int i = 0; i < AskDecision.Actions.Count; i++)
            {
                _shownLabels.Add(Labels.Of(AskDecision, i));
            }
            _contextLine = ContextLine(AskDecision, LastScan);
        }
        _lastMarked = -1;
        _topBarWinRate.Sync(IsInSoloRun());
        UpdateHeaderModel();
        UpdateMismatchWarning();
        if (_shownState is ScanState.NoRun or ScanState.Multiplayer)
        {
            if (_shownState == ScanState.Multiplayer)
            {
                _hud.SetStatus(Labels.Chinese ? "多人对局：暂不支持" : "multiplayer run: not supported");
            }
            else if (!_client.Connected)
            {
                ConnectionStatus(null);
            }
            else
            {
                string readyText = Labels.Chinese ? "本地 AI 已就绪 · 等待对局开始" : "AI server ready · waiting for a run";
                _hud.SetStatus(!string.IsNullOrEmpty(_autoPlayWarning) ? _autoPlayWarning : readyText);
            }
            _hud.SetMetrics(null, null, null, null, null);
        }
        else
        {
            ConnectionStatus(null);
            Render();
        }
    }

    public void Dispose()
    {
        try { _settings.Dispose(); } catch { }
        try { _hud.Dispose(); } catch { }
        try { _hpPopup.Dispose(); } catch { }
        try { _marks.Dispose(); } catch { }
        try { _topBarWinRate.Dispose(); } catch { }
        try { _client.Dispose(); } catch { }
    }

    private bool IsInSoloRun()
    {
        RunManager? rm = RunManager.Instance;
        if (rm == null || !rm.IsInProgress)
        {
            return false;
        }
        RunState? state = rm.DebugOnlyGetState();
        return state != null && state.Players.Count == 1;
    }

    private void RefreshBackgroundGuard()
    {
        BackgroundGuard.SetActive(_cfg.BackgroundKeepAlive && _autoPlay.Enabled);
    }

    private static Key ParseKeyOrDefault(string? name, Key fallback) =>
        !string.IsNullOrWhiteSpace(name) && Enum.TryParse(name, true, out Key k) ? k : fallback;

    /// <summary>Applies one recommended action through the game's UI entry points.</summary>
    public Action<Decision, int>? Assist;

    private bool _firstFrame = true;

    public void OnFrame()
    {
        bool didStep = false;
        try
        {
            if (_firstFrame)
            {
                _firstFrame = false;
                Log.Info("first frame");
            }
            if (_pendingUiRebuild)
            {
                RebuildUiNow();
            }
            double now = _clock.Elapsed.TotalMilliseconds;
            Keys();
            CheckReconnect();
            PollControlReplies();
            PollReply();
            if (!_client.Connected && _runPwin.HasValue)
            {
                _runPwin = null;
                _topBarWinRate.SetWinRate(null);
                _topBarWinRate.SetCombatHpLoss(null, null, null);
            }
            bool inSoloRun = IsInSoloRun();
            _topBarWinRate.Sync(inSoloRun);
            _hpPopup.Sync(inSoloRun, now);
            if (_settings.Visible && _hpPopup.Visible)
            {
                _hpPopup.Hide();
            }
            if (now >= _nextScan)
            {
                _nextScan = now + _cfg.ScanIntervalMs;
                Step(now);
                didStep = true;
            }
            if (_settings.Visible)
            {
                if (_lastMarked >= 0)
                {
                    _marks.Clear();
                    _lastMarked = -1;
                }
            }
            else
            {
                RefreshMarks(now);
                _marks.Update((now - _lastFrameMs) / 1000.0);
            }
            _lastFrameMs = now;
            _settings.Tick(now);
            bool mismatchPaused = _autoPlay.Enabled && IsSevereCharacterMismatch();
            if (mismatchPaused != _autoPlayMismatchPaused)
            {
                _autoPlayMismatchPaused = mismatchPaused;
                if (mismatchPaused)
                {
                    Log.Warn($"autoplay paused due to character/model mismatch (run={CurrentRunCharacterId()}, model={_liveModelCharacter}, file={_liveModelFile})");
                }
                else if (_autoPlay.Enabled)
                {
                    Log.Info($"autoplay resumed after character/model match (run={CurrentRunCharacterId()}, model={_liveModelCharacter}, file={_liveModelFile})");
                }
                UpdateHeaderModel();
                UpdateMismatchWarning();
                ConnectionStatus(null);
            }
            SyncAutoplayBadge();
            _autoPlay.Tick(this, now, paused: _settings.Visible || mismatchPaused || _modelSwitching);
            if (didStep)
            {
                _lastError = "";
            }
        }
        catch (Exception e)
        {
            string msg = e.GetType().Name + ": " + e.Message;
            if (msg != _lastError)
            {
                _lastError = msg;
                Log.Error("advisor loop: " + e);
            }
            _hud.SetStatus((Labels.Chinese ? "内部错误（已记录日志）: " : "internal error (logged): ") + msg);
        }
    }

    private bool ApplyResetFlags(int flags)
    {
        if (!_frames.SetResetFlags(flags))
        {
            return false;
        }
        _lastHash = 0;
        _reply = null;
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        _prevAction = -1;
        _prevStepId = -1;
        _shownMapPeek = false;
        _nextScan = 0;
        Log.Info($"encoder reset_flags -> {flags} (known_draw={_frames.Encoder.Options.KnownDrawPositions}, structured_refs={_frames.Encoder.Options.StructuredRefs}, public_inputs_v2={_frames.Encoder.Options.PublicInputsV2}, calc3_bits=0x{((flags >> 14) & 0x3FF):X3}, calc4={_frames.Encoder.Options.Calc4Truth}, calc5={_frames.Encoder.Options.Calc5Truth}, calc6={_frames.Encoder.Options.Calc6Truth}, calc6r5={_frames.Encoder.Options.UseCalc6r5}, calc6r6={_frames.Encoder.Options.Calc6r6Truth})");
        return true;
    }

    private void CheckReconnect()
    {
        if (!_client.Connected)
        {
            return;
        }
        int cgen = _client.ConnectGeneration;
        if (cgen == _seenConnectGen)
        {
            return;
        }
        _seenConnectGen = cgen;
        _rfMismatchStreak = 0;
        _lastMismatchRf = 0;
        _modelSwitching = false;
        _modelSwitchError = "";
        _liveModelName = "";
        _liveModelFile = "";
        _liveModelVersion = 0;
        _liveModelCharacter = "";
        _liveModelIsDread = null;
        _liveFrameCharacter = "";
        _autoSwitchError = "";
        if (_client.Hello != null)
        {
            ApplyModelMetaFromReply(_client.Hello, isFullHello: true);
        }
        if (_client.Hello?["model"]?["tokenizer"]?["reset_flags"] is JsonValue hrf && hrf.TryGetValue(out int helloRf))
        {
            ApplyResetFlags(helloRf);
        }
        // Force immediate re-query of the current decision point after a fresh connection or server restart
        // without double-incrementing _step for the same decision.
        bool hadAskDecision = _shownState == ScanState.Ask && (_lastHash != 0 || _step > 0);
        if (hadAskDecision)
        {
            _skipNextStepIncrement = true;
        }
        _lastHash = 0;
        _reply = null;
        _serverError = "";
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        _prevAction = -1;
        _prevStepId = -1;
        _shownMapPeek = false;
        _nextScan = 0;

        // Re-apply persisted manual model selection automatically on fresh server connection.
        string wanted = (_cfg.SelectedModel ?? "auto").Trim();
        if (!string.IsNullOrEmpty(wanted)
            && !string.Equals(wanted, "auto", StringComparison.OrdinalIgnoreCase)
            && (!string.Equals(_liveSelectionMode, "manual", StringComparison.OrdinalIgnoreCase)
                || (!string.Equals(_liveModelFile, wanted, StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(_liveSelectedModel, wanted, StringComparison.OrdinalIgnoreCase))))
        {
            RequestSelectModel(wanted);
        }
        else
        {
            SyncSettingsModelState();
            UpdateHeaderModel();
            UpdateMismatchWarning();
        }
    }

    private string CurrentRunCharacterId()
    {
        if (_shownState is ScanState.NoRun or ScanState.Multiplayer)
        {
            return "";
        }
        try
        {
            RunState? run = RunManager.Instance?.DebugOnlyGetState();
            if (run != null && run.Players.Count == 1 && run.Players[0]?.Character?.Id != null)
            {
                return Labels.NormalizeCharacterId(run.Players[0].Character.Id.Entry);
            }
        }
        catch { }
        return _liveFrameCharacter;
    }

    private GameMode CurrentRunGameModeEnum()
    {
        if (_shownState == ScanState.Multiplayer)
        {
            return GameMode.None;
        }
        try
        {
            RunManager? rm = RunManager.Instance;
            if (rm == null || !rm.IsInProgress || rm.HasRunEnded)
            {
                return GameMode.None;
            }
            RunState? run = rm.DebugOnlyGetState();
            if (run != null && run.Players.Count == 1)
            {
                return run.GameMode;
            }
        }
        catch { }
        return GameMode.None;
    }

    private string CurrentRunGameMode()
    {
        GameMode gm = CurrentRunGameModeEnum();
        return gm == GameMode.None ? "" : gm.ToString();
    }

    private void RequestListModels(bool refresh)
    {
        if (!_client.Connected)
        {
            PopulateLocalFallbackModels();
            SyncSettingsModelState();
            return;
        }
        Request req = new Request { Serial = ++_controlSerial };
        req.Header["op"] = "list_models";
        req.Header["refresh"] = refresh;
        _client.PostControl(req);
    }

    private void RequestSelectModel(string target)
    {
        string normalized = string.IsNullOrWhiteSpace(target) ? "auto" : target.Trim();
        _cfg.SelectedModel = normalized;
        _modelSwitchError = "";
        if (!_client.Connected)
        {
            SyncSettingsModelState();
            return;
        }
        _modelSwitching = true;
        Request req = new Request { Serial = ++_controlSerial };
        _pendingSelectSerial = req.Serial;
        req.Header["op"] = "select_model";
        req.Header["model"] = normalized;
        if (string.Equals(normalized, "auto", StringComparison.OrdinalIgnoreCase))
        {
            string runChar = CurrentRunCharacterId();
            if (!string.IsNullOrEmpty(runChar))
            {
                req.Header["character"] = runChar;
            }
            string runMode = CurrentRunGameMode();
            if (!string.IsNullOrEmpty(runMode))
            {
                req.Header["game_mode"] = runMode;
            }
        }
        _client.PostControl(req);
        Log.Info($"requesting model switch -> {normalized}");
        SyncSettingsModelState();
        UpdateMismatchWarning();
        ConnectionStatus(null);
        Render();
    }

    private void PopulateLocalFallbackModels()
    {
        if (_server == null)
        {
            return;
        }
        List<string> files = _server.ScanLocalModelFiles();
        _availableModels.Clear();
        for (int i = 0; i < files.Count; i++)
        {
            string f = files[i];
            bool active = !string.IsNullOrEmpty(_liveModelFile) && string.Equals(f, _liveModelFile, StringComparison.OrdinalIgnoreCase);
            _availableModels.Add(new ModelOption(f, GuessCharFromFileName(f), active, false, isDread: GuessIsDreadFromFileName(f)));
        }
    }

    private static bool GuessIsDreadFromFileName(string name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        if (name.Contains("恐惧")) return true;
        string stem = Path.GetFileNameWithoutExtension(name);
        return Regex.IsMatch(stem, "(?<![a-z])dread(?![a-z])", RegexOptions.IgnoreCase);
    }

    private static string GuessCharFromFileName(string name)
    {
        string low = (name ?? "").ToLowerInvariant();
        if (low.Contains("defect") || low.Contains("robot") || low.Contains("故障") || low.Contains("机器人")) return "DEFECT";
        if (low.Contains("ironclad") || low.Contains("warrior") || low.Contains("铁甲") || low.Contains("战士")) return "IRONCLAD";
        if (low.Contains("fool") || low.Contains("愚者")) return "FOOL";
        if (low.Contains("regent") || low.Contains("储君")) return "REGENT";
        if (low.Contains("necrobinder") || low.Contains("necro") || low.Contains("亡灵") || low.Contains("契约师")) return "NECROBINDER";
        if (low.Contains("silent") || low.Contains("静默") || low.Contains("猎手")) return "SILENT";
        return "";
    }

    private void ApplyModelMetaFromReply(JsonObject reply, bool isFullHello)
    {
        if (reply["model"] is JsonObject mo)
        {
            string? name = (string?)mo["name"];
            if (!string.IsNullOrEmpty(name)) _liveModelName = name;
            string? file = (string?)mo["file"];
            if (!string.IsNullOrEmpty(file)) _liveModelFile = file;
            string? ch = (string?)mo["character"];
            if (!string.IsNullOrEmpty(ch)) _liveModelCharacter = Labels.NormalizeCharacterId(ch);
            else if (isFullHello) _liveModelCharacter = "";
            if (mo["version"] is JsonValue mv && mv.TryGetValue(out int mvi))
            {
                _liveModelVersion = mvi;
            }
            if (mo["is_dread"] is JsonValue mid && mid.TryGetValue(out bool midVal))
            {
                _liveModelIsDread = midVal;
            }
            else if (isFullHello)
            {
                _liveModelIsDread = null;
            }
        }
        else if (reply["model"] is JsonValue rmn && rmn.TryGetValue(out string? rmName) && !string.IsNullOrEmpty(rmName))
        {
            _liveModelName = rmName;
        }
        if (reply["version"] is JsonValue rmv && rmv.TryGetValue(out int rmVer))
        {
            _liveModelVersion = rmVer;
        }
        if (reply["model_file"] is JsonValue mf && mf.TryGetValue(out string? mfStr) && !string.IsNullOrEmpty(mfStr))
        {
            _liveModelFile = mfStr;
        }
        if (reply.ContainsKey("model_character"))
        {
            string? mc = reply["model_character"] is JsonValue mcv && mcv.TryGetValue(out string? mcs) ? mcs : null;
            _liveModelCharacter = string.IsNullOrEmpty(mc) ? "" : Labels.NormalizeCharacterId(mc);
        }
        if (reply.ContainsKey("model_is_dread"))
        {
            _liveModelIsDread = reply["model_is_dread"] is JsonValue mdv && mdv.TryGetValue(out bool mdVal) ? mdVal : null;
        }
        if (reply.ContainsKey("frame_character"))
        {
            string? fc = reply["frame_character"] is JsonValue fcv && fcv.TryGetValue(out string? fcs) ? fcs : null;
            if (!string.IsNullOrEmpty(fc))
            {
                _liveFrameCharacter = Labels.NormalizeCharacterId(fc);
            }
        }
        if (reply["selection_mode"] is JsonValue smv && smv.TryGetValue(out string? smStr) && !string.IsNullOrEmpty(smStr))
        {
            _liveSelectionMode = smStr;
        }
        if (reply["selected_model"] is JsonValue selV && selV.TryGetValue(out string? selStr) && !string.IsNullOrEmpty(selStr))
        {
            _liveSelectedModel = selStr;
        }
        if (reply.ContainsKey("auto_switch_error"))
        {
            string? err = reply["auto_switch_error"] is JsonValue ev && ev.TryGetValue(out string? es) ? es : null;
            _autoSwitchError = err ?? "";
        }
        if (reply["available_models"] is JsonArray arr)
        {
            _availableModels.Clear();
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JsonObject item) continue;
                string file = (string?)item["file"] ?? "";
                if (string.IsNullOrEmpty(file)) continue;
                string id = (string?)item["id"] ?? file;
                string ch = item["character"] is JsonValue cv && cv.TryGetValue(out string? cs) && !string.IsNullOrEmpty(cs)
                    ? Labels.NormalizeCharacterId(cs)
                    : "";
                bool active = item["active"]?.GetValue<bool>() == true;
                bool failed = item["failed"]?.GetValue<bool>() == true;
                bool isDread = item["is_dread"] is JsonValue idv && idv.TryGetValue(out bool idb) && idb;
                _availableModels.Add(new ModelOption(file, ch, active, failed, id, isDread));
            }
        }
        else if (!string.IsNullOrEmpty(_liveModelFile) && _availableModels.Count > 0)
        {
            // Keep Active indicator synced after infer auto-switches even before list_models runs.
            for (int i = 0; i < _availableModels.Count; i++)
            {
                ModelOption cur = _availableModels[i];
                bool act = string.Equals(cur.File, _liveModelFile, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(cur.Id, _liveSelectedModel, StringComparison.OrdinalIgnoreCase);
                if (cur.Active != act)
                {
                    _availableModels[i] = new ModelOption(cur.File, cur.Character, act, cur.Failed, cur.Id, cur.IsDread);
                }
            }
        }
    }

    private void PollControlReplies()
    {
        while (true)
        {
            JsonObject? reply = _client.TakeControlReply(out long cserial);
            if (reply == null)
            {
                return;
            }
            if (reply["ok"]?.GetValue<bool>() != true)
            {
                string err = (string?)reply["error"] ?? "unknown error";
                Log.Warn($"control request #{cserial} failed: {err}");
                if (cserial == _pendingSelectSerial)
                {
                    _modelSwitching = false;
                    _modelSwitchError = err;
                }
                else if (_availableModels.Count == 0)
                {
                    PopulateLocalFallbackModels();
                }
                SyncSettingsModelState();
                UpdateMismatchWarning();
                ConnectionStatus(null);
                continue;
            }
            string op = (string?)reply["op"] ?? "";
            ApplyModelMetaFromReply(reply, isFullHello: op == "select_model");
            if (op == "select_model" || cserial == _pendingSelectSerial)
            {
                _modelSwitching = false;
                _modelSwitchError = "";
                _serverError = "";
                _rfMismatchStreak = 0;
                _lastMismatchRf = 0;
                if (reply["reset_flags"] is JsonValue rfv && rfv.TryGetValue(out int rf))
                {
                    ApplyResetFlags(rf);
                }
                else if (reply["model"]?["tokenizer"]?["reset_flags"] is JsonValue mrf && mrf.TryGetValue(out int mrfVal))
                {
                    ApplyResetFlags(mrfVal);
                }
                if (_shownState == ScanState.Ask && (_lastHash != 0 || _step > 0))
                {
                    _skipNextStepIncrement = true;
                }
                _lastHash = 0;
                _reply = null;
                _runPwin = null;
                _topBarWinRate.SetWinRate(null);
                _topBarWinRate.SetCombatHpLoss(null, null, null);
                _askedOpen = false;
                _askedHash = 0;
                _askedStep = -1;
                _prevAction = -1;
                _prevStepId = -1;
                _shownMapPeek = false;
                _nextScan = 0;
                Log.Info($"model switched -> file={_liveModelFile} char={_liveModelCharacter} mode={_liveSelectionMode} rf={_frames.CurrentResetFlags}");
            }
            SyncSettingsModelState();
            UpdateHeaderModel();
            UpdateMismatchWarning();
            ConnectionStatus(null);
            Render();
        }
    }

    private bool IsSevereCharacterMismatch()
    {
        if (!string.IsNullOrEmpty(_modelSwitchError))
        {
            return true;
        }
        if (!_client.Connected)
        {
            return false;
        }
        string runChar = CurrentRunCharacterId();
        string modelChar = _liveModelCharacter;
        return !string.IsNullOrEmpty(runChar)
            && !string.IsNullOrEmpty(modelChar)
            && !string.Equals(runChar, modelChar, StringComparison.OrdinalIgnoreCase);
    }

    private string? BuildMismatchWarning(out bool severe)
    {
        severe = false;
        bool zh = Labels.Chinese;
        string pausedNote = _autoPlay.Enabled
            ? (zh ? "（自动爬塔已暂停）" : " (Auto-Play paused)")
            : "";
        if (!string.IsNullOrEmpty(_modelSwitchError))
        {
            severe = true;
            return (zh ? $"⚠ 切换模型失败：{_modelSwitchError}" : $"⚠ Model switch failed: {_modelSwitchError}") + pausedNote;
        }
        if (!_client.Connected)
        {
            return null;
        }
        string runChar = CurrentRunCharacterId();
        string modelChar = _liveModelCharacter;
        if (!string.IsNullOrEmpty(runChar) && !string.IsNullOrEmpty(modelChar)
            && !string.Equals(runChar, modelChar, StringComparison.OrdinalIgnoreCase))
        {
            severe = true;
            string runName = Labels.CharacterName(runChar);
            string modelName = Labels.CharacterName(modelChar);
            string fileNote = string.IsNullOrEmpty(_liveModelFile) ? _liveModelName : _liveModelFile;
            if (string.Equals(_liveSelectionMode, "manual", StringComparison.OrdinalIgnoreCase))
            {
                return (zh
                    ? $"⚠ 角色与模型不匹配：当前【{runName}】，已手动固定【{modelName}】模型（{fileNote}）— 请按 {_cfg.SettingsKey} 切回自动或更换模型"
                    : $"⚠ Character/model mismatch: playing [{runName}] with pinned [{modelName}] model ({fileNote}) — press {_cfg.SettingsKey} to switch or restore Auto") + pausedNote;
            }
            if (!string.IsNullOrEmpty(_autoSwitchError))
            {
                return (zh
                    ? $"⚠ 自动切换【{runName}】模型失败：{_autoSwitchError}（当前仍使用【{modelName}】模型）"
                    : $"⚠ Auto-switch for [{runName}] failed: {_autoSwitchError} (still using [{modelName}] model)") + pausedNote;
            }
            return (zh
                ? $"⚠ 角色与模型不匹配：当前【{runName}】，模型目录未找到对应权重，当前使用【{modelName}】模型 — 请放入对应 .pt 或按 {_cfg.SettingsKey} 手动切换"
                : $"⚠ Character/model mismatch: playing [{runName}], no matching .pt in models/ (using [{modelName}] model) — add {runName} .pt or press {_cfg.SettingsKey}") + pausedNote;
        }
        if (!string.IsNullOrEmpty(_autoSwitchError) && !string.IsNullOrEmpty(runChar))
        {
            severe = false;
            return zh
                ? $"⚠ 自动切换模型异常：{_autoSwitchError}"
                : $"⚠ Auto-switch warning: {_autoSwitchError}";
        }
        if (_liveModelIsDread.HasValue
            && string.Equals(_liveSelectionMode, "manual", StringComparison.OrdinalIgnoreCase))
        {
            GameMode runMode = CurrentRunGameModeEnum();
            string fileNote = string.IsNullOrEmpty(_liveModelFile) ? _liveModelName : _liveModelFile;
            if (runMode == GameMode.Standard && _liveModelIsDread.Value)
            {
                severe = false;
                return zh
                    ? $"ℹ 当前为标准模式，已手动固定【恐惧】模型（{fileNote}）— 可按 {_cfg.SettingsKey} 切回自动匹配"
                    : $"ℹ Standard run with pinned [Dread] model ({fileNote}) — press {_cfg.SettingsKey} to restore Auto";
            }
            if (runMode == GameMode.Dread && !_liveModelIsDread.Value)
            {
                severe = false;
                return zh
                    ? $"ℹ 当前为恐惧模式，已手动固定【标准】模型（{fileNote}）— 可按 {_cfg.SettingsKey} 切回自动匹配"
                    : $"ℹ Dread run with pinned [Standard] model ({fileNote}) — press {_cfg.SettingsKey} to restore Auto";
            }
        }
        return null;
    }

    private void UpdateMismatchWarning()
    {
        string? warn = BuildMismatchWarning(out bool severe);
        _hud.SetWarning(warn, severe);
        SyncSettingsModelState(warn, severe);
    }

    private void SyncSettingsModelState()
    {
        string? warn = BuildMismatchWarning(out bool severe);
        SyncSettingsModelState(warn, severe);
    }

    private string CurrentProtocolTag()
    {
        SpireHost.Obs.Encoding.EncoderOptions o = _frames.Encoder.Options;
        if (o.Calc6r6Truth) return "Calc6r6";
        if (o.UseCalc6r5) return "Calc6r5";
        if (o.Calc6Truth) return "Calc6r4";
        if (o.Calc5Truth) return "Calc5";
        if (o.Calc4Truth) return "Calc4";
        if (o.PublicInputsV2 && o.Calc) return "Calc3";
        if (o.PublicInputsV2) return "PubV2";
        return o.Calc ? "Calc" : "";
    }

    private void SyncSettingsModelState(string? warn, bool severe)
    {
        if (!_client.Connected && _availableModels.Count == 0)
        {
            PopulateLocalFallbackModels();
        }
        string mode = _client.Connected
            ? _liveSelectionMode
            : (string.Equals(_cfg.SelectedModel, "auto", StringComparison.OrdinalIgnoreCase) ? "auto" : "manual");
        string selected = _client.Connected ? _liveSelectedModel : (_cfg.SelectedModel ?? "auto");
        _settings.SetModelState(
            _availableModels,
            mode,
            selected,
            _client.Connected ? (string.IsNullOrEmpty(_liveModelFile) ? _liveModelName : _liveModelFile) : "",
            _liveModelCharacter,
            CurrentRunCharacterId(),
            _modelSwitching,
            warn,
            severe,
            _liveModelVersion,
            _client.Connected ? CurrentProtocolTag() : null);
    }

    private void Keys()
    {
        bool h = Input.IsKeyPressed(_highlightKey);
        bool d = Input.IsKeyPressed(_detailKey);
        bool t = Input.IsKeyPressed(_toggleKey);
        bool a = Input.IsKeyPressed(_assistKey);
        bool ap = Input.IsKeyPressed(_autoplayKey);
        bool st = Input.IsKeyPressed(_settingsKey);

        if (h && !_highlightDown)
        {
            _marks.Enabled = !_marks.Enabled;
            _cfg.HighlightEnabled = _marks.Enabled;
            _cfg.Save(_configPath);
            _lastMarked = -1;
            _settings.RefreshFromConfig();
            Render();
        }
        if (t && !_toggleDown)
        {
            _hud.Toggle();
            Render();
        }
        if (d && !_detailDown)
        {
            _hud.ToggleDetail();
            Render();
        }
        if (a && !_assistDown && _cfg.AssistClickEnabled)
        {
            AssistTop();
        }
        if (ap && !_autoplayDown)
        {
            SetAutoplayEnabled(!_autoPlay.Enabled, "hotkey");
        }
        if (st && !_settingsDown)
        {
            _settings.Toggle();
        }

        _highlightDown = h;
        _detailDown = d;
        _toggleDown = t;
        _assistDown = a;
        _autoplayDown = ap;
        _settingsDown = st;
    }

    /// <summary>Applies the recommended action of the current decision (only when assist_click_enabled is true).</summary>
    public bool AssistTop()
    {
        JsonObject? reply = AskReply;
        Decision? d = AskDecision;
        if (reply == null || d == null || Assist == null)
        {
            return false;
        }
        if (reply["actions"] is not JsonArray acts || acts.Count == 0 || acts[0]?["row"] is not JsonValue rv || !rv.TryGetValue(out int row))
        {
            return false;
        }
        if (row < 0 || row >= d.Actions.Count)
        {
            return false;
        }
        NoteAiAction();
        Assist(d, row);
        return true;
    }

    private void ResetRunState()
    {
        AskDecision = null;
        _lastHash = 0;
        _shownSerial = -1;
        _reply = null;
        _runPwin = null;
        _topBarWinRate.SetWinRate(null);
        _topBarWinRate.SetCombatHpLoss(null, null, null);
        _shownActions.Clear();
        _shownLabels.Clear();
        _shownPicked.Clear();
        _shownInCombat = false;
        _shownSelection = null;
        _shownAutoIndex = -1;
        _ranked.Clear();
        _lastMarked = -1;
        _asked.Clear();
        _askedLabels.Clear();
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        _askedSelection = null;
        _askedReply = null;
        _prevAction = -1;
        _prevStepId = -1;
        _shownMapPeek = false;
        _step = 0;
        _autoSteps = 0;
        _skipNextStepIncrement = false;
        _serverError = "";
        _liveFrameCharacter = "";
        _rfMismatchStreak = 0;
        _lastMismatchRf = 0;
        _askedFloor = 0;
        _askedByAi = false;
        _fitAccum = null;
        _fitSet = null;
        InputLog.Events.Clear();
    }

    private void Step(double nowMs)
    {
        ScanGeneration++;
        ScanResult r = _scanner.Scan();
        LastScan = r;
        SyncFitRun();
        if (r.State is ScanState.NoRun or ScanState.Multiplayer)
        {
            ResetRunState();
            _shownState = r.State;
            _shownKind = DecisionKind.None;
            if (r.State == ScanState.Multiplayer)
            {
                _hud.SetStatus(Labels.Chinese ? "多人对局：暂不支持" : "multiplayer run: not supported");
                _hud.SetQuickActions(null);
            }
            else if (!_client.Connected)
            {
                ConnectionStatus(null);
            }
            else
            {
                UpdateHeaderModel();
                string readyText = Labels.Chinese ? "本地 AI 已就绪 · 等待对局开始" : "AI server ready · waiting for a run";
                _hud.SetStatus(!string.IsNullOrEmpty(_autoPlayWarning) ? _autoPlayWarning : readyText);
                _hud.SetQuickActions(null);
            }
            _hud.SetContext("");
            _hud.ClearRows();
            _hud.SetMetrics(null, null, null, null, null);
            _marks.Clear();
            UpdateMismatchWarning();
            return;
        }
        if (r.State == ScanState.Busy)
        {
            AskDecision = null;
            _marks.Clear();
            _lastMarked = -1;
            ConnectionStatus(Labels.Chinese ? "等待中 · " + BusyText(r.Note) : "waiting · " + r.Note);
            UpdateMismatchWarning();
            return;
        }
        Decision d = r.Decision;
        int episode = _scanner.Episode;
        if (episode != _lastEpisode)
        {
            _lastEpisode = episode;
            ResetRunState();
            _autoPlayWarning = "";
        }
        bool isMapPeek = r.State == ScanState.Ask
            && d.Kind == DecisionKind.Map
            && (r.MapPeek || (_askedOpen && _askedKind != DecisionKind.Map && InputLog.Events.Count == 0));
        long t0 = Stopwatch.GetTimestamp();
        int encodedStep = (_skipNextStepIncrement && r.State == ScanState.Ask && !isMapPeek && _step > 0) ? _step : _step + 1;
        byte[] frame = _frames.Encode(d, episode, encodedStep, _autoSteps);
        _encodeMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        ulong hash = FrameSource.ContentHash(frame);
        AskDecision = r.State == ScanState.Ask ? d : null;
        if (hash == _lastHash)
        {
            if (_askedOpen && _shownState == ScanState.Ask && !_shownMapPeek && InputLog.Events.Count > 0)
            {
                InputLog.PruneUnmatched(_asked);
            }
            ConnectionStatus(null);
            UpdateMismatchWarning();
            if (!_settings.Visible && _lastMarked < 0 && ((_shownSerial == _serial && _reply != null) || _shownState == ScanState.Auto))
            {
                Render();
            }
            return;
        }
        bool uiConfirmHold = r.State == ScanState.Auto && r.UiOnly;
        bool returnToAsked = r.State == ScanState.Ask && !isMapPeek && _askedOpen && hash == _askedHash && InputLog.Events.Count == 0;
        bool holdAsked = uiConfirmHold || isMapPeek || returnToAsked;
        if (returnToAsked && _askedStep > 0 && encodedStep != _askedStep)
        {
            frame = _frames.Encode(d, episode, _askedStep, _autoSteps);
        }
        _lastHash = hash;
        _serverError = "";
        if (!holdAsked)
        {
            ResolvePrevious(r);
        }
        _shownState = r.State;
        _shownKind = d.Kind;
        _shownInCombat = IsCombatDecision(d);
        _shownMapPeek = isMapPeek;
        _shownActions.Clear();
        _shownActions.AddRange(d.Actions);
        _shownAutoIndex = r.AutoIndex;
        _shownSelection = d.Kind == DecisionKind.CardSelect ? r.Selection : null;
        _shownSelKind = d.Context is CardSelectContext scx ? scx.Kind : CardSelectKind.Unknown;
        _shownPicked.Clear();
        if (d.Context is CardSelectContext scx2)
        {
            _shownPicked.AddRange(scx2.Picked);
        }
        _lastMarked = -1;
        _shownLabels.Clear();
        for (int i = 0; i < d.Actions.Count; i++)
        {
            _shownLabels.Add(Labels.Of(d, i));
        }
        _contextLine = ContextLine(d, r);
        _reply = null;
        Request req = new Request { Serial = ++_serial, Frame = frame };
        req.Header["op"] = "infer";
        req.Header["id"] = _serial;
        req.Header["game"] = _session + "-" + episode;
        req.Header["reset_flags"] = _frames.CurrentResetFlags;
        string runGameMode = CurrentRunGameMode();
        if (!string.IsNullOrEmpty(runGameMode))
        {
            req.Header["game_mode"] = runGameMode;
        }
        bool advanceAsk = r.State == ScanState.Ask && !isMapPeek && !returnToAsked;
        int loggedPrev = advanceAsk ? _prevAction : -1;
        if (advanceAsk)
        {
            if (_skipNextStepIncrement && _step > 0)
            {
                _skipNextStepIncrement = false;
            }
            else
            {
                _step++;
                _skipNextStepIncrement = false;
            }
            req.Header["prev_action"] = _prevAction;
            if (_prevStepId >= 0)
            {
                req.Header["prev_step_id"] = _prevStepId;
            }
            req.Header["peek"] = false;
            _autoSteps = 0;
            _asked.Clear();
            _asked.AddRange(d.Actions);
            _askedLabels.Clear();
            _askedLabels.AddRange(_shownLabels);
            _askedKind = d.Kind;
            _askedInCombat = IsCombatDecision(d);
            _askedSelection = r.Selection;
            _askedPicked = r.Selection != null ? (int[])r.Selection.Context.OptionPicked.Clone() : Array.Empty<int>();
            _askedHash = hash;
            _askedStep = _step;
            _askedFloor = d.Episode?.Run?.TotalFloor ?? 0;
            _askedByAi = false;
            _askedOpen = true;
            _askedReply = null;
            _prevAction = -1;
            _prevStepId = -1;
        }
        else
        {
            if (r.State == ScanState.Auto && !r.UiOnly)
            {
                _autoSteps++;
            }
            req.Header["prev_action"] = -1;
            req.Header["peek"] = true;
        }
        if (_cfg.DumpFrames)
        {
            string dir = Path.Combine(Log.Dir, "frames", _session + "-" + episode);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, $"{_serial:D5}-{d.Kind}{(r.State == ScanState.Auto ? "-auto" : "")}.bin"), frame);
        }
        _client.Post(req);
        Log.Info($"decision #{_serial} {r.State} {d.Kind} actions={d.Actions.Count} prev={loggedPrev} peek={!advanceAsk} encode={_encodeMs:0.00}ms bytes={frame.Length}");
        ConnectionStatus(null);
        Render();
        _ = nowMs;
    }

    private void ResolvePrevious(ScanResult now)
    {
        if (!_askedOpen)
        {
            InputLog.Events.Clear();
            return;
        }
        int resolvedStep = _askedStep;
        _askedOpen = false;
        _askedHash = 0;
        _askedStep = -1;
        bool isSelect = _askedKind == DecisionKind.CardSelect && _askedSelection != null;
        int action = isSelect ? SelectionStep(now) : InputLog.Match(_asked, InputLog.Events);
        InputLog.Events.Clear();
        _prevAction = action;
        _prevStepId = action >= 0 ? resolvedStep : -1;
        bool byAi = _askedByAi;
        _askedByAi = false;
        if (byAi)
        {
            // The advisor itself played this step: drop the pending picks so the model is never measured against itself.
            _fitAccum = null;
        }
        else if (action >= 0)
        {
            ScoreAction(action);
        }
        if (_cfg.LogDecisions)
        {
            DecisionLog(action);
        }
    }

    private int SelectionStep(ScanResult now)
    {
        CardSelectBuilder sel = _askedSelection!;
        if (now.Selection != null && ReferenceEquals(now.Selection.Prompt, sel.Prompt))
        {
            int[] picked = now.Selection.Context.OptionPicked;
            int changed = -1;
            for (int i = 0; i < picked.Length; i++)
            {
                int diff = picked[i] - _askedPicked[i];
                if (diff == 0)
                {
                    continue;
                }
                if (diff != 1 || changed >= 0)
                {
                    return -1;
                }
                changed = i;
            }
            return changed < 0 ? -1 : FindAsked(Verb.SelectCard, changed);
        }
        if (sel.Prompt.Task == null || !sel.Prompt.Task.IsCompletedSuccessfully)
        {
            return -1;
        }
        int before = 0;
        foreach (int c in _askedPicked)
        {
            before += c;
        }
        object? result = sel.Prompt.Task.GetType().GetProperty("Result")!.GetValue(sel.Prompt.Task);
        List<CardModel> final = result switch
        {
            CardModel one => new List<CardModel> { one },
            IEnumerable<CardModel> many => new List<CardModel>(many),
            _ => new List<CardModel>(),
        };
        if (final.Count == 0)
        {
            int skip = FindAsked(Verb.Skip, -1);
            return skip >= 0 ? skip : FindAsked(Verb.Cancel, -1);
        }
        if (final.Count == before)
        {
            return FindAsked(Verb.ConfirmSelection, -1);
        }
        if (final.Count == before + 1)
        {
            foreach (CardModel c in final)
            {
                int o = sel.OrdinalOf(c);
                if (o >= 0 && _askedPicked[o] < CountIn(final, sel, o))
                {
                    return FindAsked(Verb.SelectCard, o);
                }
            }
        }
        return -1;
    }

    private static int CountIn(List<CardModel> cards, CardSelectBuilder sel, int ordinal)
    {
        int n = 0;
        foreach (CardModel c in cards)
        {
            if (sel.OrdinalOf(c) == ordinal)
            {
                n++;
            }
        }
        return n;
    }

    private int FindAsked(Verb verb, int sourceIndex)
    {
        for (int i = 0; i < _asked.Count; i++)
        {
            if (_asked[i].Verb == verb && (sourceIndex < 0 || _asked[i].Source.Index == sourceIndex))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>
    /// Marks the current ASK decision as executed by the advisor itself (F9 assist / F10 auto-play) so the player/model
    /// fit statistic never counts the model's own output as a player choice.
    /// </summary>
    public void NoteAiAction() => _askedByAi = true;

    /// <summary>
    /// Keeps the statistic attached to the run and prunes abandoned futures. A new RunState instance (save/load, or a
    /// brand-new run) that sits at or below the highest floor reached drops that floor and everything after it, so
    /// reloading or rewinding can never keep counting a future the player no longer occupies, while plain forward play
    /// never prunes anything. Steps are re-scored under their original keys, so replaying them replaces instead of adds.
    /// </summary>
    private void SyncFitRun()
    {
        RunState? run = null;
        try { run = RunManager.Instance?.DebugOnlyGetState(); } catch { }
        if (run == null || run.Players.Count != 1)
        {
            return;
        }
        bool swapped = _scanner.Episode != _fitEpisode;
        _fitEpisode = _scanner.Episode;
        int floor = run.TotalFloor;
        if (floor <= 0)
        {
            return;
        }
        if (swapped ? floor <= _lastFitFloor : floor < _lastFitFloor)
        {
            _fit.PruneAtOrAboveFloor(floor);
            _fitAccum = null;
            _fitSet = null;
        }
        else if (floor != _lastFitFloor && _fitSet != null)
        {
            // Walking out of the room closes its screen (a shop has no Proceed button).
            if (_fitSet.Collect)
            {
                CommitSet();
            }
            _fitSet = null;
        }
        _lastFitFloor = floor;
    }

    /// <summary>
    /// Routes one resolved player action to the right kind of entry:
    /// list screens (rewards/shop/treasure) score per item so the ORDER of taking things never matters; a combat step is
    /// its own decision point; a card-select prompt is one entry scored as a set; everything else is keyed by the
    /// decision point itself, so revisiting it replaces its score instead of adding a second sample.
    /// </summary>
    private void ScoreAction(int action)
    {
        switch (_askedKind)
        {
            case DecisionKind.Reward:
                // Free-take list screen: every row is collectable at no cost, so the ORDER is meaningless and the whole
                // screen is one entry scored as the value collected against the value that was on the table.
                AccumulateSet(action);
                break;

            case DecisionKind.Shop:
                // Exclusive by gold, and the model RE-RANKS after every purchase: each item is scored against the table
                // frozen when the shelf was first acted on, never against the shrunken list left behind by the previous
                // purchase (which would make the last item always win). Same purchases in any order score the same.
                AccumulateShop(action);
                break;

            case DecisionKind.Treasure:
                RecordFit(action, "I|" + _askedKind + "|" + _askedFloor + "|" + LabelAt(action), isCombat: false);
                break;

            case DecisionKind.Combat:
                RecordFit(action, "S|" + _askedFloor + "|" + _askedStep, isCombat: true);
                break;

            case DecisionKind.CardSelect:
                AccumulatePickSet(
                    action,
                    "G|" + DecisionKind.CardSelect + "|" + _askedFloor + "|" + SelectionSignature(),
                    Labels.Kind(DecisionKind.CardSelect),
                    a => a.Verb == Verb.SelectCard,
                    a => a.Source.Index,
                    isCombat: _askedInCombat);
                break;

            case DecisionKind.Crystal:
                // Revealing cells updates board knowledge after every click, so each reveal is scored against
                // the model's updated policy for that step rather than a frozen initial table.
                RecordFit(action, "C|" + _askedFloor + "|" + _askedStep, isCombat: false);
                break;

            default:
                RecordFit(action, "G|" + _askedKind + "|" + _askedFloor + "|" + DecisionSignature(), isCombat: _askedInCombat);
                break;
        }
    }

    /// <summary>
    /// Free-take list screens (rewards): the model assigns rows canonical sequential preferences, but picking in any
    /// order or leaving worthless items behind should not be penalized.
    /// <para>
    /// The screen is scored against the ideal take-set (rows with positive probability that AI preferred over Proceed/leaving).
    /// Taking all recommended items gives 1.0 in any order; leaving unrecommended items costs nothing.
    /// </para>
    /// </summary>
    private void AccumulateSet(int action)
    {
        string kind = _askedKind.ToString();
        if (_fitSet != null && (!string.Equals(_fitSet.Kind, kind, StringComparison.Ordinal) || _fitSet.Floor != _askedFloor))
        {
            CommitSet();
            _fitSet = null;
        }
        Verb? verb = action >= 0 && action < _asked.Count ? _asked[action].Verb : (Verb?)null;
        if (verb is Verb.UsePotion or Verb.DiscardPotion)
        {
            RecordFit(action, "G|" + _askedKind + "|" + _askedFloor + "|" + DecisionSignature(), isCombat: false);
            return;
        }
        bool isTake = verb == Verb.ChooseOption;
        if (!isTake)
        {
            // Proceed / skip: close the screen. Nothing taken at all is an ordinary single-choice decision.
            if (_fitSet != null)
            {
                CommitSet();
                _fitSet = null;
            }
            else
            {
                RecordFit(action, "T|" + _askedKind + "|" + _askedFloor + "|skip", isCombat: false);
            }
            return;
        }
        _fitSet ??= new FitSet
        {
            Kind = kind,
            Floor = _askedFloor,
            KindLabel = Labels.Kind(_askedKind),
            Key = "T|" + _askedKind + "|" + _askedFloor,
            Collect = true,
        };
        if (_fitSet.Offered.Count == 0)
        {
            SnapshotOffered(_fitSet);
        }
        string label = LabelAt(action);
        int idx = FindUntakenOfferIndex(_fitSet, label);
        if (idx >= 0)
        {
            _fitSet.TakenIndices.Add(idx);
            _fitSet.Taken.Add(label);
        }
        CommitSet();
    }

    /// <summary>
    /// Shop shelf: scored as a basket against the probability table frozen when the shelf was first acted on.
    /// Taking k items compares the mass of the purchased basket against the mass of the top-k items in the initial offer
    /// (including leaving the shop), so the ORDER of purchases does not matter and subsequent purchases do not suffer an
    /// artificial drop against an item that has already been bought.
    /// </summary>
    private void AccumulateShop(int action)
    {
        string kind = _askedKind.ToString();
        if (_fitSet != null && (!string.Equals(_fitSet.Kind, kind, StringComparison.Ordinal) || _fitSet.Floor != _askedFloor))
        {
            // Screen switched: flush a pending collect entry (reward) before dropping it; shop rows are already committed.
            if (_fitSet.Collect)
            {
                CommitSet();
            }
            _fitSet = null;
        }
        Verb? verb = action >= 0 && action < _asked.Count ? _asked[action].Verb : (Verb?)null;
        if (verb is Verb.UsePotion or Verb.DiscardPotion)
        {
            RecordFit(action, "G|" + _askedKind + "|" + _askedFloor + "|" + DecisionSignature(), isCombat: false);
            return;
        }
        bool isTake = verb == Verb.ChooseOption;
        if (!isTake)
        {
            // Left the shelf without buying: one ordinary decision on the full screen.
            if (_fitSet == null)
            {
                RecordFit(action, "T|" + _askedKind + "|" + _askedFloor + "|leave", isCombat: false);
            }
            _fitSet = null;
            return;
        }
        _fitSet ??= new FitSet
        {
            Kind = kind,
            Floor = _askedFloor,
            KindLabel = Labels.Kind(_askedKind),
            Key = "T|" + _askedKind + "|" + _askedFloor,
            Collect = false,
        };
        if (_fitSet.Offered.Count == 0)
        {
            SnapshotOffered(_fitSet);
        }
        string label = LabelAt(action);
        int idx = FindUntakenOfferIndex(_fitSet, label);
        if (idx < 0)
        {
            // A row that appeared after the snapshot (restocked) is left unjudged rather than guessed.
            return;
        }
        _fitSet.TakenIndices.Add(idx);
        _fitSet.Taken.Add(label);
        CommitShop();
    }

    private static int FindUntakenOfferIndex(FitSet set, string label)
    {
        int bestIdx = -1;
        double bestProb = -1.0;
        for (int i = 0; i < set.Offered.Count; i++)
        {
            if (set.TakenIndices.Contains(i))
            {
                continue;
            }
            if (string.Equals(set.Offered[i].Label, label, StringComparison.Ordinal) && set.Offered[i].Prob > bestProb)
            {
                bestProb = set.Offered[i].Prob;
                bestIdx = i;
            }
        }
        return bestIdx;
    }

    private void CommitShop()
    {
        FitSet? set = _fitSet;
        if (set == null || set.Offered.Count == 0 || set.TakenIndices.Count == 0)
        {
            return;
        }
        int k = set.TakenIndices.Count;
        // Include leaving the shop (Proceed) as a competing option so buying items when AI wanted to save gold
        // cannot score 100% by only comparing against other shelf items.
        List<(string Label, double Prob, bool IsProceed)> pool = new List<(string, double, bool)>(set.Offered.Count + 1);
        for (int i = 0; i < set.Offered.Count; i++)
        {
            pool.Add((set.Offered[i].Label, set.Offered[i].Prob, false));
        }
        if (set.ProceedProb > 0.0)
        {
            pool.Add((string.IsNullOrEmpty(set.ProceedLabel) ? "Proceed" : set.ProceedLabel, set.ProceedProb, true));
        }
        pool.Sort((x, y) => y.Prob.CompareTo(x.Prob));

        double ideal = 0.0;
        for (int i = 0; i < k && i < pool.Count; i++)
        {
            ideal += pool[i].Prob;
        }
        if (ideal <= 1e-9)
        {
            return;
        }

        double takenMass = 0.0;
        for (int i = 0; i < set.TakenIndices.Count; i++)
        {
            int idx = set.TakenIndices[i];
            if (idx >= 0 && idx < set.Offered.Count)
            {
                takenMass += set.Offered[idx].Prob;
            }
        }

        double score = Math.Clamp(takenMass / ideal, 0.0, 1.0);
        string top = pool.Count > 0 ? pool[0].Label : "";
        double topProb = pool.Count > 0 ? (pool[0].IsProceed ? pool[0].Prob : ideal / k) : ideal / k;
        _fit.Set(
            set.Key,
            score,
            set.EntropyNorm,
            set.Floor,
            set.KindLabel,
            string.Join(" + ", set.Taken),
            takenMass / k,
            top,
            topProb,
            isCombat: false);
    }

    /// <summary>Freezes the probability of every takeable row the first time this screen is acted on.</summary>
    private void SnapshotOffered(FitSet set)
    {
        if (_askedReply?["actions"] is not JsonArray acts)
        {
            return;
        }
        int unbannedCount = 0;
        double shannon = 0.0;
        for (int i = 0; i < acts.Count; i++)
        {
            if (acts[i] is not JsonObject a || a["banned"]?.GetValue<bool>() == true)
            {
                continue;
            }
            if (a["row"] is not JsonValue rv || !rv.TryGetValue(out int row))
            {
                continue;
            }
            if (row < 0 || row >= _asked.Count)
            {
                continue;
            }
            unbannedCount++;
            double prob = Num(a["prob"]) ?? 0.0;
            if (prob > 1e-12)
            {
                shannon -= prob * Math.Log(prob);
            }
            if (_asked[row].Verb == Verb.ChooseOption)
            {
                set.Offered.Add((LabelAt(row), prob));
            }
            else if (_asked[row].Verb == Verb.Proceed)
            {
                set.ProceedProb = prob;
                set.ProceedLabel = LabelAt(row);
            }
        }
        // If UXGuard masked everything down to a single unbanned option, it is a forced click, not a real choice.
        if (unbannedCount <= 1)
        {
            set.Offered.Clear();
            return;
        }
        set.EntropyNorm = Math.Clamp(shannon / Math.Log(2.0), 0.0, 1.0);
    }

    private void CommitSet()
    {
        FitSet? set = _fitSet;
        if (set == null || set.Offered.Count == 0)
        {
            return;
        }
        // Ideal take target: rows that AI wanted to take (strictly better than Proceed/abandoning).
        // If Proceed was banned or has negligible prob, any row with positive prob is considered desirable.
        double threshold = Math.Max(1e-4, set.ProceedProb);
        double targetMass = 0.0;
        string topLabel = "";
        double topProb = 0.0;
        for (int i = 0; i < set.Offered.Count; i++)
        {
            double p = set.Offered[i].Prob;
            if (p >= threshold)
            {
                targetMass += p;
            }
            if (p > topProb)
            {
                topProb = p;
                topLabel = set.Offered[i].Label;
            }
        }
        string skipLabel = string.IsNullOrEmpty(set.ProceedLabel) ? "Skip" : set.ProceedLabel;

        // All rows below proceed threshold means AI preferred skipping everything.
        if (targetMass <= 1e-9)
        {
            if (set.TakenIndices.Count == 0)
            {
                // Player correctly skipped everything!
                _fit.Set(
                    set.Key,
                    1.0,
                    set.EntropyNorm,
                    set.Floor,
                    set.KindLabel,
                    skipLabel,
                    set.ProceedProb,
                    skipLabel,
                    set.ProceedProb,
                    isCombat: false);
            }
            else
            {
                // Player took items that AI wanted to skip
                double unwantedTaken = 0.0;
                for (int i = 0; i < set.TakenIndices.Count; i++)
                {
                    int idx = set.TakenIndices[i];
                    if (idx >= 0 && idx < set.Offered.Count)
                    {
                        unwantedTaken += set.Offered[idx].Prob;
                    }
                }
                double avgTaken = unwantedTaken / set.TakenIndices.Count;
                double score = Math.Clamp(avgTaken / Math.Max(1e-4, set.ProceedProb), 0.0, 1.0);
                _fit.Set(
                    set.Key,
                    score,
                    set.EntropyNorm,
                    set.Floor,
                    set.KindLabel,
                    string.Join(" + ", set.Taken),
                    avgTaken,
                    skipLabel,
                    set.ProceedProb,
                    isCombat: false);
            }
            return;
        }

        // targetMass > 0: AI wanted to take items with p >= threshold.
        double gain = 0.0;
        double penalty = 0.0;
        double takenMass = 0.0;
        for (int i = 0; i < set.TakenIndices.Count; i++)
        {
            int idx = set.TakenIndices[i];
            if (idx >= 0 && idx < set.Offered.Count)
            {
                double p = set.Offered[idx].Prob;
                takenMass += p;
                if (p >= threshold)
                {
                    gain += p;
                }
                else
                {
                    // Penalize taking unwanted items (items worse than Proceed)
                    penalty += (threshold - p);
                }
            }
        }

        double scoreVal;
        if (set.TakenIndices.Count == 0)
        {
            // Player took nothing when AI wanted something: relative score is ProceedProb / targetMass
            scoreVal = Math.Clamp(set.ProceedProb / targetMass, 0.0, 1.0);
        }
        else
        {
            scoreVal = Math.Clamp(gain / (targetMass + penalty), 0.0, 1.0);
        }

        _fit.Set(
            set.Key,
            scoreVal,
            set.EntropyNorm,
            set.Floor,
            set.KindLabel,
            set.TakenIndices.Count > 0 ? string.Join(" + ", set.Taken) : skipLabel,
            set.TakenIndices.Count > 0 ? takenMass / set.TakenIndices.Count : set.ProceedProb,
            topLabel,
            topProb,
            isCombat: false);
    }

    private string LabelAt(int action) =>
        action >= 0 && action < _askedLabels.Count ? _askedLabels[action] : "#" + action;

    /// <summary>
    /// Shared core for every decision point where the player makes SEVERAL picks out of a list that the model re-ranks
    /// after each one (multi-pick card select, crystal-sphere reveals). The shrunk list renormalises, so whatever is
    /// picked last is always its own best row and would score 100% for free. The probability table of the first screen is
    /// frozen instead, every pick is judged against it, and the entry is the picked mass over the exact best-k mass of
    /// that frozen table. Pick order therefore cannot move the score, and k picks are compared against the best k.
    /// </summary>
    private void AccumulatePickSet(
        int action,
        string key,
        string kindLabel,
        Func<LegalAction, bool> isPick,
        Func<LegalAction, int> keyOf,
        bool isCombat = false)
    {
        if (_fitAccum != null && !string.Equals(_fitAccum.Key, key, StringComparison.Ordinal))
        {
            CommitAccum();
            _fitAccum = null;
        }
        Verb? verb = action >= 0 && action < _asked.Count ? _asked[action].Verb : (Verb?)null;
        bool pick = action >= 0 && action < _asked.Count && isPick(_asked[action]);
        if (!pick)
        {
            if (_fitAccum == null || verb == Verb.Cancel)
            {
                // Skipping, confirming with nothing picked, or cancelling an in-progress selection
                // is scored as a single decision on the same key (replacing any tentative partial picks).
                _fitAccum = null;
                RecordFit(action, key, isCombat: isCombat);
            }
            else
            {
                double stopFactor = 1.0;
                if (verb == Verb.ConfirmSelection && TryScore(action, out double pConfirm, out double pBest, out _, out _) && pBest > 0.0)
                {
                    stopFactor = Math.Clamp(pConfirm / pBest, 0.0, 1.0);
                }
                CommitAccum(stopFactor);
                _fitAccum = null;
            }
            return;
        }
        _fitAccum ??= new FitAccum { Key = key, Floor = _askedFloor, Kind = kindLabel, IsCombat = isCombat };
        if (_fitAccum.Offered.Count == 0)
        {
            SnapshotPicks(_fitAccum, isPick, keyOf);
        }
        int ordinal = keyOf(_asked[action]);
        if (!_fitAccum.Offered.TryGetValue(ordinal, out double p))
        {
            return;
        }
        _fitAccum.ChosenMass += p;
        _fitAccum.Picked.TryGetValue(ordinal, out int used);
        _fitAccum.Picked[ordinal] = used + 1;
        _fitAccum.Chosen.Add(_fitAccum.Labels.TryGetValue(ordinal, out string? lbl) ? lbl : LabelAt(action));
        CommitAccum();
    }

    /// <summary>Freezes the probability of every pickable row of the currently asked screen.</summary>
    private void SnapshotPicks(FitAccum acc, Func<LegalAction, bool> isPick, Func<LegalAction, int> keyOf)
    {
        if (_askedReply?["actions"] is not JsonArray acts)
        {
            return;
        }
        int unbannedCount = 0;
        double shannon = 0.0;
        for (int i = 0; i < acts.Count; i++)
        {
            if (acts[i] is not JsonObject a || a["banned"]?.GetValue<bool>() == true)
            {
                continue;
            }
            if (a["row"] is not JsonValue rv || !rv.TryGetValue(out int row))
            {
                continue;
            }
            if (row < 0 || row >= _asked.Count)
            {
                continue;
            }
            unbannedCount++;
            double prob = Num(a["prob"]) ?? 0.0;
            if (prob > 1e-12)
            {
                shannon -= prob * Math.Log(prob);
            }
            if (!isPick(_asked[row]))
            {
                if (_asked[row].Verb is Verb.Skip or Verb.ConfirmSelection && prob > acc.StopProb)
                {
                    acc.StopProb = prob;
                    acc.StopLabel = LabelAt(row);
                }
                continue;
            }
            int ordinal = keyOf(_asked[row]);
            acc.Offered[ordinal] = prob;
            acc.Labels[ordinal] = LabelAt(row);
            if (!acc.Copies.ContainsKey(ordinal))
            {
                acc.Copies[ordinal] = 1;
            }
        }
        if (unbannedCount <= 1)
        {
            acc.Offered.Clear();
            return;
        }
        // Merged pile options stand for several identical instances, so the best-k pool must honour that count.
        if (_askedSelection != null)
        {
            CardSelectContext ctx = _askedSelection.Context;
            IReadOnlyList<CardModel> opts = ctx.Options;
            for (int i = 0; i < opts.Count; i++)
            {
                if (acc.Offered.ContainsKey(i) && ctx.OptionCounts != null && i < ctx.OptionCounts.Count)
                {
                    acc.Copies[i] = Math.Max(1, ctx.OptionCounts[i]);
                }
            }
        }
        acc.EntropyNorm = Math.Clamp(shannon / Math.Log(2.0), 0.0, 1.0);
    }

    private void CommitAccum(double stopFactor = 1.0)
    {
        FitAccum? acc = _fitAccum;
        if (acc == null || acc.Offered.Count == 0 || acc.Chosen.Count == 0)
        {
            return;
        }
        // Exact best-k of the frozen table: take the highest probabilities, honouring how many copies each option has.
        // Also include the best Skip/Confirm action as a competing option so picking when AI wanted to skip is penalised.
        int k = acc.Chosen.Count;
        List<KeyValuePair<int, double>> pool = new List<KeyValuePair<int, double>>(acc.Offered.Count * 2 + 1);
        foreach (KeyValuePair<int, double> kv in acc.Offered)
        {
            acc.Copies.TryGetValue(kv.Key, out int copies);
            for (int c = 0; c < Math.Max(1, copies); c++)
            {
                pool.Add(kv);
            }
        }
        if (acc.StopProb > 0.0)
        {
            pool.Add(new KeyValuePair<int, double>(-1, acc.StopProb));
        }
        pool.Sort((x, y) => y.Value.CompareTo(x.Value));
        double ideal = 0.0;
        for (int i = 0; i < k && i < pool.Count; i++)
        {
            ideal += pool[i].Value;
        }
        if (ideal <= 1e-9)
        {
            return;
        }
        string top = "";
        double topProb = ideal / k;
        if (pool.Count > 0)
        {
            if (pool[0].Key < 0)
            {
                top = string.IsNullOrEmpty(acc.StopLabel) ? "Skip" : acc.StopLabel;
                topProb = pool[0].Value;
            }
            else if (acc.Labels.TryGetValue(pool[0].Key, out string? tl))
            {
                top = tl;
            }
        }
        double score = Math.Clamp((acc.ChosenMass / ideal) * stopFactor, 0.0, 1.0);
        _fit.Set(
            acc.Key,
            score,
            acc.EntropyNorm,
            acc.Floor,
            acc.Kind,
            string.Join(" + ", acc.Chosen),
            acc.ChosenMass / k,
            top,
            topProb,
            isCombat: acc.IsCombat);
    }

    /// <summary>
    /// Reads the taken row's probability and the best legal row's probability out of the reply for this decision point,
    /// collapsing identical actions (same label and delta_logit, matching the HUD display) so duplicate cards in hand
    /// share their combined probability mass. Returns false when fewer than two distinct unbanned options exist.
    /// </summary>
    private bool TryScore(int action, out double pChosen, out double pBest, out double entropy, out string topLabel)
    {
        pChosen = 0.0;
        pBest = 0.0;
        entropy = 0.0;
        topLabel = "";
        JsonObject? reply = _askedReply;
        if (reply?["actions"] is not JsonArray acts || acts.Count == 0)
        {
            return false;
        }

        List<(string Label, double Prob, double Delta, bool HasChosen)> groups = new List<(string, double, double, bool)>(acts.Count);
        bool foundChosen = false;
        for (int i = 0; i < acts.Count; i++)
        {
            if (acts[i] is not JsonObject a || a["banned"]?.GetValue<bool>() == true)
            {
                continue;
            }
            if (a["row"] is not JsonValue rv || !rv.TryGetValue(out int row))
            {
                continue;
            }
            double prob = Num(a["prob"]) ?? 0.0;
            double delta = Num(a["delta_logit"]) ?? 0.0;
            string label = LabelAt(row);
            bool isChosen = row == action;
            if (isChosen)
            {
                foundChosen = true;
            }
            int g = groups.FindIndex(x => string.Equals(x.Label, label, StringComparison.Ordinal) && Math.Abs(x.Delta - delta) < 1e-5);
            if (g >= 0)
            {
                groups[g] = (groups[g].Label, groups[g].Prob + prob, groups[g].Delta, groups[g].HasChosen || isChosen);
            }
            else
            {
                groups.Add((label, prob, delta, isChosen));
            }
        }

        // Skip trivial 1-choice screens (e.g. UXGuard banned the only alternative like DiscardPotion).
        if (!foundChosen || groups.Count <= 1)
        {
            return false;
        }

        double shannon = 0.0;
        for (int i = 0; i < groups.Count; i++)
        {
            double p = groups[i].Prob;
            if (groups[i].HasChosen)
            {
                pChosen = p;
            }
            if (p > pBest)
            {
                pBest = p;
                topLabel = groups[i].Label;
            }
            if (p > 1e-12)
            {
                shannon -= p * Math.Log(p);
            }
        }

        // Calibrated certainty weight: 1 bit (50/50 split = ln 2) saturates entropy_norm to 1.0 regardless of N.
        entropy = Math.Clamp(shannon / Math.Log(2.0), 0.0, 1.0);
        return pBest > 0.0;
    }

    private void RecordFit(int action, string key, bool isCombat = false)
    {
        if (!TryScore(action, out double pChosen, out double pBest, out double entropy, out string topLabel) || pBest <= 0.0)
        {
            return;
        }
        string chosenLabel = action < _askedLabels.Count ? _askedLabels[action] : "#" + action;
        _fit.Set(key, pChosen / pBest, entropy, _askedFloor, Labels.Kind(_askedKind), chosenLabel, pChosen, topLabel, pBest, isCombat);
    }

    /// <summary>FNV-1a over the visible action labels: identifies one decision point by what it actually offered.</summary>
    private string DecisionSignature()
    {
        uint h = 2166136261u;
        for (int i = 0; i < _askedLabels.Count; i++)
        {
            string s = _askedLabels[i] ?? "";
            for (int c = 0; c < s.Length; c++)
            {
                h = (h ^ s[c]) * 16777619u;
            }
            h = (h ^ '\u0001') * 16777619u;
        }
        return h.ToString("x8");
    }

    /// <summary>
    /// Identifies the card-select prompt itself (kind, pick budget and the candidate list) instead of its action labels,
    /// which carry a "(N left)" counter that changes with every pick.
    /// </summary>
    private string SelectionSignature()
    {
        CardSelectBuilder? sel = _askedSelection;
        if (sel == null)
        {
            return "-";
        }
        CardSelectContext ctx = sel.Context;
        System.Text.StringBuilder sb = new System.Text.StringBuilder(96);
        sb.Append((int)ctx.Kind).Append(':').Append(ctx.MaxSelect);
        IReadOnlyList<CardModel> opts = ctx.Options;
        for (int i = 0; i < opts.Count; i++)
        {
            sb.Append('|').Append(opts[i]?.Id?.Entry ?? "?");
        }
        uint h = 2166136261u;
        for (int i = 0; i < sb.Length; i++)
        {
            h = (h ^ sb[i]) * 16777619u;
        }
        return h.ToString("x8");
    }

    /// <summary>HUD tooltip body: decision count plus the three largest player/model disagreements of this run.</summary>
    private string FitTooltip()
    {
        string key = $"{_fit.Count}|{_fit.Perfect}|{_fit.SyncRate:0.0000}|{_fit.CombatCount}|{_fit.CombatSyncRate:0.0000}|{_fit.MacroCount}|{_fit.MacroSyncRate:0.0000}";
        if (key == _fitTipKey)
        {
            return _fitTipCache;
        }
        _fitTipKey = key;
        _fitTipCache = BuildFitTooltip();
        return _fitTipCache;
    }

    private string BuildFitTooltip()
    {
        if (!_fit.HasData)
        {
            return Labels.Chinese
                ? "尚无手操决策：接管(F9/F10)与强制推进不计入拟合度"
                : "No player decisions yet: assist (F9) / auto-play (F10) steps are not counted";
        }
        bool zh = Labels.Chinese;
        System.Text.StringBuilder sb = new System.Text.StringBuilder(320);
        double totalRate = _fit.SyncRate ?? 0.0;
        sb.Append(zh
            ? $"【综合拟合度】{(totalRate * 100.0):0.0}%\n手操 {_fit.Count} 步 · 首选一致 {_fit.Perfect} 步（{(_fit.Count > 0 ? _fit.Perfect * 100.0 / _fit.Count : 0.0):0.0}%）"
            : $"【Overall Fit】{(totalRate * 100.0):0.0}%\n{_fit.Count} steps · {_fit.Perfect} matched top ({(_fit.Count > 0 ? _fit.Perfect * 100.0 / _fit.Count : 0.0):0.0}%)");

        if (_fit.CombatCount > 0 && _fit.CombatSyncRate.HasValue)
        {
            double cr = _fit.CombatSyncRate.Value;
            sb.Append('\n').Append(zh
                ? $"├ 战术出牌: {(cr * 100.0):0.0}% ({_fit.CombatCount}步 · 一致 {_fit.CombatPerfect})"
                : $"├ Tactics (Combat): {(cr * 100.0):0.0}% ({_fit.CombatCount} steps · {_fit.CombatPerfect} matched)");
        }
        if (_fit.MacroCount > 0 && _fit.MacroSyncRate.HasValue)
        {
            double mr = _fit.MacroSyncRate.Value;
            sb.Append('\n').Append(zh
                ? $"└ 宏观构筑: {(mr * 100.0):0.0}% ({_fit.MacroCount}步 · 一致 {_fit.MacroPerfect})"
                : $"└ Strategy (Macro): {(mr * 100.0):0.0}% ({_fit.MacroCount} steps · {_fit.MacroPerfect} matched)");
        }

        IReadOnlyList<FitTracker.WorstStep> worst = _fit.Worst;
        if (worst.Count > 0)
        {
            sb.Append('\n').Append(zh ? "最大分歧:" : "Biggest Disagreements:");
            for (int i = 0; i < worst.Count; i++)
            {
                FitTracker.WorstStep w = worst[i];
                sb.Append('\n').Append(zh
                    ? $"{w.Kind} · 第{w.Floor}层：你选「{w.Chosen}」({w.ChosenProb * 100:0.#}%)，AI 首选「{w.Top}」({w.TopProb * 100:0.#}%) · 得分 {w.Score * 100:0.#}%"
                    : $"{w.Kind} · floor {w.Floor}: you 「{w.Chosen}」({w.ChosenProb * 100:0.#}%), AI 「{w.Top}」({w.TopProb * 100:0.#}%) · score {w.Score * 100:0.#}%");
            }
        }
        return sb.ToString();
    }

    private void DecisionLog(int action)
    {
        JsonObject? reply = _askedReply;
        JsonArray top = new JsonArray();
        if (reply?["actions"] is JsonArray acts)
        {
            for (int i = 0; i < Math.Min(3, acts.Count); i++)
            {
                int row = (int)acts[i]!["row"]!;
                top.Add(new JsonObject { ["row"] = row, ["label"] = row < _askedLabels.Count ? _askedLabels[row] : "?", ["prob"] = (double)acts[i]!["prob"]! });
            }
        }
        JsonObject line = new JsonObject
        {
            ["t"] = DateTime.Now.ToString("o"),
            ["game"] = _session + "-" + _lastEpisode,
            ["step"] = _step,
            ["kind"] = _askedKind.ToString(),
            ["pwin"] = reply?["pwin"]?.DeepClone(),
            ["ux_guard_event"] = reply?["ux_guard_event"]?.DeepClone(),
            ["top3"] = top,
            ["chosen"] = action,
            ["chosen_label"] = action >= 0 && action < _askedLabels.Count ? _askedLabels[action] : null,
            ["agrees"] = top.Count > 0 && action >= 0 && (int)top[0]!["row"]! == action,
        };
        File.AppendAllText(Path.Combine(Log.Dir, "decisions-" + DateTime.Now.ToString("yyyyMMdd") + ".jsonl"), line.ToJsonString() + "\n");
    }

    private void PollReply()
    {
        JsonObject? reply = _client.TakeReply(out long serial);
        if (reply == null)
        {
            return;
        }
        // Always sync model metadata and reset_flags even if a newer scan superseded this serial,
        // so a slow auto-switch / reset_flags_mismatch negotiation is never dropped.
        ApplyModelMetaFromReply(reply, isFullHello: false);
        if (reply["reset_flags"] is JsonValue rfv && rfv.TryGetValue(out int rf))
        {
            bool changed = ApplyResetFlags(rf);
            if (reply["ok"]?.GetValue<bool>() != true && string.Equals((string?)reply["error"], "reset_flags_mismatch", StringComparison.Ordinal))
            {
                if (changed)
                {
                    _rfMismatchStreak = 0;
                    _lastMismatchRf = rf;
                }
                else
                {
                    if (_lastMismatchRf == rf)
                    {
                        _rfMismatchStreak++;
                    }
                    else
                    {
                        _lastMismatchRf = rf;
                        _rfMismatchStreak = 1;
                    }
                    if (_rfMismatchStreak >= 2)
                    {
                        _shownSerial = serial;
                        _reply = null;
                        _serverError = Labels.Chinese
                            ? $"观测协议不匹配 (reset_flags={rf})：请确认 SpireAdvisor Mod 与本地推理服务已同步更新到同一版本"
                            : $"Frame schema mismatch (reset_flags={rf}): ensure SpireAdvisor mod and inference server are updated to the same version";
                        UpdateHeaderModel();
                        UpdateMismatchWarning();
                        ConnectionStatus(null);
                        Render();
                        return;
                    }
                    _lastHash = 0;
                    _reply = null;
                    _askedOpen = false;
                    _askedHash = 0;
                    _askedStep = -1;
                    _prevAction = -1;
                    _prevStepId = -1;
                    _shownMapPeek = false;
                }
                _serverError = "";
                if (_shownState == ScanState.Ask && _step > 0)
                {
                    _skipNextStepIncrement = true;
                }
                _nextScan = 0;
                UpdateHeaderModel();
                UpdateMismatchWarning();
                return;
            }
        }
        if (serial != _serial)
        {
            return;
        }
        if (reply["ok"]?.GetValue<bool>() != true)
        {
            _shownSerial = serial;
            _reply = null;
            _serverError = (Labels.Chinese ? "推理服务报错: " : "server error: ") + (string?)reply["error"];
            UpdateHeaderModel();
            UpdateMismatchWarning();
            ConnectionStatus(null);
            Render();
            return;
        }
        _rfMismatchStreak = 0;
        _lastMismatchRf = 0;
        _serverError = "";
        _shownSerial = serial;
        _reply = reply;
        if (_shownState == ScanState.Ask && !_shownMapPeek)
        {
            _askedReply = reply;
        }
        ConnectionStatus(null);
        Render();
    }

    private void ConnectionStatus(string? busy)
    {
        if (_client.Connected)
        {
            _hud.SetQuickActions(null);
            string? status = busy;
            if (string.IsNullOrEmpty(status))
            {
                bool waitingInfer = _shownState is ScanState.Ask or ScanState.Auto && (_shownSerial != _serial || _reply == null);
                status = !string.IsNullOrEmpty(_serverError) ? _serverError
                    : _modelSwitching ? (Labels.Chinese ? "⏳ 正在切换并加载模型…" : "⏳ Switching & loading model…")
                    : waitingInfer ? (Labels.Chinese ? "⏳ 正在推理 / 切换模型…" : "⏳ Thinking / switching model…")
                    : _autoPlayMismatchPaused ? (Labels.Chinese ? "⏸ 自动爬塔已暂停：角色与模型不匹配（切换匹配模型后自动恢复）" : "⏸ Auto-Play paused: character/model mismatch (resumes once matched)")
                    : !string.IsNullOrEmpty(_autoPlayWarning) ? _autoPlayWarning
                    : null;
            }
            _hud.SetStatus(status);
            return;
        }

        bool zh = Labels.Chinese;
        ManagedServer? srv = _server;
        if (srv == null)
        {
            _hud.SetQuickActions(null);
            _hud.SetStatus((zh ? "未连接推理服务（自动重连中）" : "inference server not connected (retrying) ") + _cfg.ServerHost + ":" + _client.Port);
            return;
        }

        switch (srv.State)
        {
            case ManagedServerState.WaitingForModels:
                _hud.SetStatus(zh
                    ? "未找到模型权重 (.pt)：请从 GitHub 下载角色权重放入 models 目录（放好后几秒内自动启动，无需重启游戏）"
                    : "No .pt model weights found: download weights from GitHub into the models folder (auto-starts in seconds, no restart needed)");
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "📂 打开模型目录" : "📂 Open Models Folder", srv.OpenModelsFolder),
                    (zh ? "🌐 下载模型" : "🌐 Download Models", srv.OpenDownloadPage),
                });
                break;

            case ManagedServerState.InstallingPython:
                _hud.SetStatus(zh
                    ? "首次启动：未检测到本机 Python，正在自动下载绿色便携版 Python 3.11（仅约 11 MB，免安装不改系统）…"
                    : "First-time setup: downloading portable Python 3.11 (~11 MB, isolated, no system install)…");
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "📄 查看进度日志" : "📄 View Setup Log", srv.OpenLogFile),
                });
                break;

            case ManagedServerState.CreatingVenv:
                _hud.SetStatus(zh
                    ? "首次启动：正在自动创建独立 Python 虚拟环境，请稍候…"
                    : "First-time setup: creating isolated Python environment…");
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "📄 查看进度日志" : "📄 View Setup Log", srv.OpenLogFile),
                });
                break;

            case ManagedServerState.InstallingDeps:
                {
                    string prog = srv.Detail;
                    _hud.SetStatus(string.IsNullOrEmpty(prog)
                        ? (zh
                            ? "首次启动：正在安装 PyTorch / NumPy（自动测速选源，仅首次需 1~3 分钟）…"
                            : "First-time setup: installing PyTorch / NumPy (auto-selecting fastest mirror)…")
                        : (zh
                            ? $"首次启动：{prog}"
                            : $"First-time setup: {prog}"));
                    _hud.SetQuickActions(new (string, Action)[]
                    {
                        (zh ? "📄 查看进度日志" : "📄 View Setup Log", srv.OpenLogFile),
                    });
                    break;
                }

            case ManagedServerState.Starting:
            case ManagedServerState.Idle:
                _hud.SetStatus(zh
                    ? "正在自动启动本地 AI 推理服务并加载模型…"
                    : "Starting local AI inference server & loading model…");
                _hud.SetQuickActions(null);
                break;

            case ManagedServerState.Running:
                _client.WakeReconnect();
                _hud.SetStatus(zh
                    ? "本地 AI 推理服务已就绪，正在连接…"
                    : "Local AI inference server ready, connecting…");
                _hud.SetQuickActions(null);
                break;

            case ManagedServerState.NoPython:
                _hud.SetStatus(zh
                    ? "未检测到 Python 3.10+：请安装 Python 3.11/3.12（务必勾选 Add python.exe to PATH）后点击重试"
                    : "Python 3.10+ not found: install Python 3.11/3.12 (check 'Add to PATH') then click Retry");
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "🌐 下载 Python" : "🌐 Get Python", srv.OpenPythonDownloadPage),
                    (zh ? "🔄 重试" : "🔄 Retry", srv.RequestRestart),
                    (zh ? "📄 日志" : "📄 Log", srv.OpenLogFile),
                });
                break;

            case ManagedServerState.InstallFailed:
            case ManagedServerState.Failed:
                string err = string.IsNullOrEmpty(srv.Detail) ? "" : $" ({srv.Detail})";
                _hud.SetStatus((zh ? "本地推理服务启动失败" : "Local inference server failed") + err);
                _hud.SetQuickActions(new (string, Action)[]
                {
                    (zh ? "🔄 重试" : "🔄 Retry", srv.RequestRestart),
                    (zh ? "📂 模型目录" : "📂 Models", srv.OpenModelsFolder),
                    (zh ? "📄 查看日志" : "📄 View Log", srv.OpenLogFile),
                });
                break;

            case ManagedServerState.NoServerFiles:
                _hud.SetStatus(zh
                    ? "未找到内置推理服务文件 (server/)，请手动启动推理服务或重新订阅最新工坊版本"
                    : "Bundled server/ files not found; start inference server manually or re-subscribe Workshop");
                _hud.SetQuickActions(null);
                break;

            default:
                _hud.SetQuickActions(null);
                _hud.SetStatus((zh ? "未连接推理服务（自动重连中）" : "inference server not connected (retrying) ") + _cfg.ServerHost + ":" + _client.Port);
                break;
        }
    }

    private AutoplayStatus ComputeAutoplayStatus()
    {
        if (!_autoPlay.Enabled)
        {
            return AutoplayStatus.Off;
        }
        if (_autoPlayMismatchPaused)
        {
            return AutoplayStatus.PausedMismatch;
        }
        if (!_autoPlay.CoversCurrentPhase)
        {
            return AutoplayStatus.Standby;
        }
        if (_settings.Visible || _modelSwitching)
        {
            return AutoplayStatus.PausedBusy;
        }
        return AutoplayStatus.Running;
    }

    private void SyncAutoplayBadge()
    {
        _hud.SetAutoplayState(ComputeAutoplayStatus(), _cfg.AutoplayKey);
    }

    private void SetAutoplayEnabled(bool enabled, string source)
    {
        if (_autoPlay.Enabled == enabled)
        {
            SyncAutoplayBadge();
            return;
        }
        _autoPlay.Enabled = enabled;
        _autoPlay.ResetPending();
        _autoPlayWarning = "";
        _autoPlayMismatchPaused = enabled && IsSevereCharacterMismatch();
        RefreshBackgroundGuard();
        Log.Info($"{source} auto-play -> {(enabled ? "ON" : "OFF")}" + (_autoPlayMismatchPaused ? " (paused: mismatch)" : ""));
        _settings.RefreshFromConfig();
        UpdateHeaderModel();
        UpdateMismatchWarning();
        SyncAutoplayBadge();
        ConnectionStatus(null);
        Render();
    }

    private void UpdateHeaderModel()
    {
        JsonObject? hello = _client.Hello;
        string modelLabel = string.IsNullOrEmpty(_liveModelFile) ? _liveModelName : Path.GetFileNameWithoutExtension(_liveModelFile);
        int modelVer = _liveModelVersion;
        if (string.IsNullOrEmpty(modelLabel) && hello?["model"] is JsonObject m)
        {
            modelLabel = (string?)m["name"] ?? "";
            if (m["version"] is JsonValue hv && hv.TryGetValue(out int hvi))
            {
                modelVer = hvi;
            }
        }
        string modePrefix = string.Equals(_liveSelectionMode, "manual", StringComparison.OrdinalIgnoreCase)
            ? (Labels.Chinese ? "[手动] " : "[Pin] ")
            : "";
        string proto = _client.Connected ? CurrentProtocolTag() : "";
        string portNote = _server != null && _cfg.AutoManageServer && _server.EffectivePort != _cfg.ServerPort
            ? $" · :{_server.EffectivePort}"
            : "";
        if (!string.IsNullOrEmpty(modelLabel))
        {
            string formatted = Labels.FormatModelVersion(modelLabel, modelVer, proto);
            string fullTooltip = Labels.FormatModelVersion(string.IsNullOrEmpty(_liveModelFile) ? modelLabel : _liveModelFile, modelVer, proto);
            _hud.SetModel(modePrefix + formatted + portNote, fullTooltip);
        }
        else
        {
            _hud.SetModel("", "");
        }
    }

    private void Render()
    {
        UpdateHeaderModel();
        UpdateMismatchWarning();
        if (_shownState is ScanState.NoRun or ScanState.Multiplayer)
        {
            return;
        }
        string kind = Labels.Kind(_shownKind);
        JsonObject? reply = _shownSerial == _serial ? _reply : null;
        string? uxEv = reply?["ux_guard_event"]?.GetValue<string>();
        string? uxReason = reply?["ux_guard_reason"]?.GetValue<string>();
        string uxNote = uxEv switch
        {
            "poison_lethal" => Labels.Chinese ? " · [UXGuard 毒杀收尾]" : " · [UXGuard poison lethal]",
            "reward_reopen" => Labels.Chinese ? " · [UXGuard 防重开]" : " · [UXGuard no-reopen]",
            "pointless_potion_discard" => Labels.Chinese ? " · [UXGuard 防弃药]" : " · [UXGuard keep potion]",
            "trial_double_down" => Labels.Chinese ? " · [UXGuard 拦截审判弃局]" : " · [UXGuard blocked Trial abandon]",
            "dollys_mirror_curse" => Labels.Chinese ? " · [UXGuard 禁复制诅咒]" : " · [UXGuard no Curse copy]",
            "fiddle_gambling_chip" => Labels.Chinese ? " · [UXGuard 提琴禁弃牌]" : " · [UXGuard Fiddle keep hand]",
            "reward_relic_order" or "relic_before_card" =>
                (string.Equals(uxReason, "BOWLER_HAT", StringComparison.OrdinalIgnoreCase)
                 || string.Equals(uxReason, "DRAGON_FRUIT", StringComparison.OrdinalIgnoreCase))
                    ? (Labels.Chinese ? " · [UXGuard 先领遗物再领金币]" : " · [UXGuard claim relic before gold]")
                    : (Labels.Chinese ? " · [UXGuard 先领遗物再选牌]" : " · [UXGuard claim relic before card]"),
            _ => "",
        };
        _hud.SetContext((_shownState == ScanState.Auto
            ? kind + (Labels.Chinese ? " · 自动推进（训练时不询问模型）" : " · auto-advanced (not asked in training)")
            : kind + _contextLine) + uxNote);
        if (reply == null)
        {
            List<HudRow> pending = new List<HudRow>();
            for (int i = 0; i < Math.Min(_shownLabels.Count, _cfg.TopN); i++)
            {
                pending.Add(new HudRow { Text = _shownLabels[i], Prob = 0, DeltaLogit = 0, Pending = true });
            }
            string waitFooter = _modelSwitching
                ? (Labels.Chinese ? "切换模型中…" : "switching model…")
                : (Labels.Chinese ? "推理中…" : "thinking…");
            _hud.SetRows(pending, Array.Empty<HudRow>(), "", waitFooter);
            if (_shownState == ScanState.Auto && !_settings.Visible && _shownAutoIndex >= 0 && _shownAutoIndex < _shownActions.Count)
            {
                MarkOnGameUi(Array.Empty<(HudRow, int, int, int)>());
            }
            return;
        }
        bool inCombat = reply["hp_pred"] != null && reply["hp_pred"]!.GetValueKind() != System.Text.Json.JsonValueKind.Null;
        double? pwin = Num(reply["pwin"]);
        if (pwin.HasValue)
        {
            _runPwin = pwin;
            _topBarWinRate.SetWinRate(_runPwin);
        }
        int? curHp = null;
        int? maxHp = null;
        if (inCombat && TryGetPlayerHp(out int ch, out int mh))
        {
            curHp = ch;
            maxHp = mh;
        }
        _hud.SetMetrics(pwin, Num(reply["value"]), inCombat ? Num(reply["hp_pred"]) : null, Num(reply["floors_pred"]),
            Num(reply["infer_ms"]) + _encodeMs, curHp, maxHp,
            _cfg.ShowFitRate ? _fit.SyncRate : null,
            _cfg.ShowFitRate ? FitTooltip() : null,
            _cfg.ShowFitRate ? _fit.CombatSyncRate : null,
            _cfg.ShowFitRate ? _fit.MacroSyncRate : null,
            _cfg.ShowDetailedFit);
        _topBarWinRate.SetCombatHpLoss(inCombat ? Num(reply["hp_pred"]) : null, curHp, maxHp);
        JsonArray acts = (JsonArray)reply["actions"]!;
        // Collapse identical actions (e.g. duplicate cards in hand) while STRICTLY preserving the server's
        // single-action policy order (firstOrder) so HUD Top-1, gold highlight, F9 AssistTop, and F10 AutoPlay
        // ALWAYS agree on the exact same action.
        List<(HudRow row, int count, int first, int firstOrder)> merged = new List<(HudRow, int, int, int)>();
        for (int i = 0; i < acts.Count; i++)
        {
            JsonObject a = (JsonObject)acts[i]!;
            int row = (int)a["row"]!;
            string text = row < _shownLabels.Count ? _shownLabels[row] : "#" + row;
            double prob = (double)a["prob"]!, delta = (double)a["delta_logit"]!;
            bool banned = a["banned"]?.GetValue<bool>() == true;
            int k = merged.FindIndex(m => m.row.Text == text && m.row.Banned == banned && Math.Abs(m.row.DeltaLogit - delta) < 1e-5);
            if (k >= 0)
            {
                HudRow r0 = merged[k].row;
                r0.Prob += prob;
                merged[k] = (r0, merged[k].count + 1, merged[k].first, merged[k].firstOrder);
                continue;
            }
            merged.Add((new HudRow { Text = text, Prob = prob, DeltaLogit = delta, Banned = banned }, 1, row, i));
        }
        merged.Sort((x, y) =>
            x.row.Banned != y.row.Banned ? x.row.Banned.CompareTo(y.row.Banned) :
            x.firstOrder.CompareTo(y.firstOrder));
        List<HudRow> rows = new List<HudRow>();
        List<HudRow> extra = new List<HudRow>();
        bool useTopP = _cfg.TopP < 0.999f;
        double cumProb = 0.0;
        for (int i = 0; i < merged.Count; i++)
        {
            HudRow h = merged[i].row;
            if (merged[i].count > 1)
            {
                h.Text += Labels.Chinese ? $"（同牌{merged[i].count}张）" : $" ({merged[i].count} copies)";
            }
            h.Best = i == 0 && _shownState == ScanState.Ask;
            int first = merged[i].first;
            bool withinTopP = !useTopP || i == 0 || (!h.Banned && cumProb < _cfg.TopP);
            if (rows.Count < _cfg.TopN && withinTopP)
            {
                rows.Add(h);
                if (!h.Banned)
                {
                    cumProb += h.Prob;
                }
            }
            else if (_cfg.ShowCombatExtraRows && _shownKind == DecisionKind.Combat && first < _shownActions.Count
                     && _shownActions[first].Verb is Verb.EndTurn or Verb.UsePotion)
            {
                extra.Add(h);
            }
        }
        string modelFooter = string.IsNullOrEmpty(_liveModelFile)
            ? ""
            : " · " + Labels.FormatModelVersion(_liveModelFile, _liveModelVersion, CurrentProtocolTag());
        string footer = (Labels.Chinese
            ? $"熵 {Num(reply["entropy"]):0.00} (归一 {Num(reply["entropy_norm"]):0.00}) · 合法动作 {acts.Count} · 步 {_step} · 编码 {_encodeMs:0.0} ms"
            : $"entropy {Num(reply["entropy"]):0.00} (norm {Num(reply["entropy_norm"]):0.00}) · {acts.Count} legal · step {_step} · encode {_encodeMs:0.0} ms")
            + modelFooter;
        _hud.SetRows(rows, extra, "", footer);
        MarkOnGameUi(merged);
    }

    private long _lastMarked = -1;
    private readonly List<(int row, double prob)> _ranked = new List<(int, double)>();
    private double _nextResolve;

    private void RefreshMarks(double now)
    {
        if (now < _nextResolve || _lastMarked < 0 || _lastMarked != _serial || _ranked.Count == 0)
        {
            return;
        }
        if (!HighlightCovers(_shownInCombat))
        {
            _nextResolve = now + 400;
            _marks.Clear();
            return;
        }
        _nextResolve = now + 400;
        _marks.Set(_shownKind, _shownActions, _shownSelKind, _shownPicked, _shownSelection, _ranked, _shownState == ScanState.Auto, _serial);
    }

    /// <summary>
    /// Scope gate of the on-screen highlights: <see cref="Config.ScopeCombat"/> marks only combat decisions,
    /// <see cref="Config.ScopeOutside"/> everything but combat, <see cref="Config.ScopeAll"/> both.
    /// (The F6 hotkey / "highlight_enabled" switch stays the master on/off.)
    /// </summary>
    private bool HighlightCovers(bool inCombat) => _cfg.HighlightMode switch
    {
        Config.ScopeCombat => inCombat,
        Config.ScopeOutside => !inCombat,
        _ => true,
    };

    /// <summary>A decision raised inside combat: a COMBAT frame, or a card pick whose combat flag is set.</summary>
    private static bool IsCombatDecision(Decision d) =>
        d.Kind == DecisionKind.Combat || (d.Context is CardSelectContext cs && cs.InCombat);

    private void MarkOnGameUi(IReadOnlyList<(HudRow row, int count, int first, int firstOrder)> merged)
    {
        if (_settings.Visible || _lastMarked == _serial)
        {
            return;
        }
        if (!HighlightCovers(_shownInCombat))
        {
            if (_lastMarked >= 0)
            {
                _marks.Clear();
            }
            _lastMarked = _serial;
            _ranked.Clear();
            return;
        }
        _lastMarked = _serial;
        List<(int row, double prob)> ranked = _ranked;
        ranked.Clear();
        if (_shownState == ScanState.Auto)
        {
            if (_shownAutoIndex >= 0 && _shownAutoIndex < _shownActions.Count)
            {
                ranked.Add((_shownAutoIndex, 1.0));
            }
        }
        else
        {
            int maxMarks = _cfg.HighlightTopK;
            for (int i = 0; i < merged.Count && ranked.Count < maxMarks; i++)
            {
                if (!merged[i].row.Banned)
                {
                    ranked.Add((merged[i].first, merged[i].row.Prob));
                }
            }
        }
        _marks.Set(_shownKind, _shownActions, _shownSelKind, _shownPicked, _shownSelection, ranked, _shownState == ScanState.Auto, _serial);
    }

    private async System.Threading.Tasks.Task TriggerFloorRewindAsync()
    {
        try
        {
            (bool ok, string err) = await FloorHistory.RestorePreviousFloorAsync();
            if (!ok && !string.IsNullOrEmpty(err))
            {
                _hud.SetStatus((Labels.Chinese ? "回到上一层失败: " : "Floor rewind failed: ") + err);
            }
            else
            {
                _lastHash = 0;
                _nextScan = 0;
            }
        }
        catch (Exception e)
        {
            Log.Error("TriggerFloorRewindAsync failed: " + e);
        }
    }

    private static bool TryGetPlayerHp(out int curHp, out int maxHp)
    {
        curHp = 0;
        maxHp = 0;
        try
        {
            RunState? run = RunManager.Instance?.DebugOnlyGetState();
            if (run != null && run.Players.Count > 0 && run.Players[0]?.Creature != null)
            {
                curHp = run.Players[0].Creature.CurrentHp;
                maxHp = run.Players[0].Creature.MaxHp;
                return maxHp > 0;
            }
        }
        catch { }
        return false;
    }

    private static double? Num(JsonNode? n) => n == null || n.GetValueKind() == System.Text.Json.JsonValueKind.Null ? null : (double)n;

    private static string ContextLine(Decision d, ScanResult r)
    {
        bool zh = Labels.Chinese;
        RunState? run = d.Episode?.Run;
        string floor = run == null ? "" : (zh ? $" · 第{run.CurrentActIndex + 1}幕 {run.TotalFloor}层" : $" · act {run.CurrentActIndex + 1} floor {run.TotalFloor}");
        if (d.Context is CombatContext cc && cc.State != null)
        {
            var pcs = run?.Players[0].PlayerCombatState;
            return floor + (zh ? $" · 回合 {cc.State.RoundNumber}" : $" · turn {cc.State.RoundNumber}") + (pcs != null ? (zh ? $" · 能量 {pcs.Energy}" : $" · energy {pcs.Energy}") : "");
        }
        if (d.Context is CardSelectContext sc)
        {
            return floor + (zh ? $" · 已选 {sc.Picked.Count}/{sc.MaxSelect}" : $" · picked {sc.Picked.Count}/{sc.MaxSelect}");
        }
        return floor;
    }

    private static string BusyText(string note) => note switch
    {
        "EnemySide" => "敌方回合",
        "ExecutorRunning" or "QueueNotEmpty" or "busy" => "动作执行中",
        "EndingPlayerTurn" => "回合结束中",
        "room change" => "切换房间",
        "popup" => "弹窗",
        "paused" => "已暂停",
        "overlay" => "界面打开中",
        "event loading" => "事件加载中",
        "rest" => "火堆动画中",
        "card select" => "选牌准备中",
        "card reward" => "卡牌奖励准备中",
        "crystal sphere" => "水晶球动画中",
        "selection screen opening" => "选择界面打开中",
        "reviving" => "复活中",
        "game over" => "对局结束",
        _ => note,
    };
}

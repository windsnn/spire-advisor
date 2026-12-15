using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Actions;
using MegaCrit.Sts2.Core.Entities.CardRewardAlternatives;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.RestSite;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Rooms;
using MegaCrit.Sts2.Core.Rewards;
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
    private CardModel[] _askedPickedCards = Array.Empty<CardModel>();
    private Task<int?>? _askedCardRewardTask;
    private CardCreationResult[] _askedCardRewardOptions = Array.Empty<CardCreationResult>();
    private CardRewardAlternative[] _askedCardRewardExtras = Array.Empty<CardRewardAlternative>();
    private object? _askedCardRewardRef;
    private Task<IEnumerable<IReadOnlyList<CardModel>>>? _askedBundleTask;
    private SelectionPrompt? _activeSelectPrompt;
    private object? _pendingParentToken;
    private object? _pendingParentRewardRef;
    private bool _askedOpen;
    private ulong _askedHash;
    private long _askedSerial;
    private int _askedStep = -1;
    private int _askedFloor;
    private bool _askedByAi;
    private bool _inStep;
    private SpireAdvisor.Game.InputEvent? _executingCombatEvent;
    private GameAction? _executingCombatAction;
    private readonly List<SpireAdvisor.Game.InputEvent> _singleCombatEvent = new List<SpireAdvisor.Game.InputEvent>(1);
    private int _prevAction = -1;
    private int _prevStepId = -1;
    private bool _shownMapPeek;
    private bool _inMapPeek;
    private bool _proceedOpenedMap;
    private bool _wasInPendingMap;
    private int _pendingMapVisitedCount = -1;
    private bool _mapUnlockedInRoom;
    private object? _mapUnlockedRoom;
    private object? _askedRoom;
    private bool _awaitingProceedMap;
    private object? _awaitingProceedRoom;
    private DecisionKind _awaitingProceedKind;
    private double _awaitingProceedUntilMs;
    private const double ProceedTransitionGraceMs = 2500.0;
    private bool _heldConfirmPopup;
    private bool _askedInCombat;
    private string _askedEventId = "";
    private string?[] _askedShopCardTitles = Array.Empty<string?>();
    private string?[] _askedRestLabels = Array.Empty<string?>();
    private bool _askedRewardOpenPotionSlot;
    private bool _askedRewardHasEctoplasm;
    private JsonObject? _askedReply;

    private string _lastError = "";
    private string _serverError = "";
    private string _autoPlayWarning = "";
    private string _fitTipCache = "";
    private string _fitTipKey = "";

    /// <summary>Unified agreement between the player's own choices and the model's policy, accumulated for this run.</summary>
    private readonly FitTracker _fit = new FitTracker();

    /// <summary>Per-floor AI weights persisted for the run-history hover tip.</summary>
    private readonly RunWeightsStore _weights = new RunWeightsStore();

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
        _client.SetPreciseQueueMode(cfg.PreciseFitCapture);
        if (server != null)
        {
            server.IsClientConnected = () => _client.Connected;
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
        InputLog.BeforeInput += OnBeforeLocalInput;
        InputLog.AfterInput += OnAfterLocalInput;
        InputLog.BeforeCombatActionExecute += OnBeforeCombatActionExecute;
        InputLog.AfterActionFinished += OnAfterActionFinished;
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
            _client.SetPreciseQueueMode(_cfg.PreciseFitCapture);
            if (!_cfg.PreciseFitCapture)
            {
                _executingCombatEvent = null;
                _executingCombatAction = null;
            }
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
        if (_shownState == ScanState.RunEnded)
        {
            RenderRunEndedHud();
        }
        else if (_shownState is ScanState.NoRun or ScanState.Multiplayer)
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
        InputLog.BeforeInput -= OnBeforeLocalInput;
        InputLog.AfterInput -= OnAfterLocalInput;
        InputLog.BeforeCombatActionExecute -= OnBeforeCombatActionExecute;
        InputLog.AfterActionFinished -= OnAfterActionFinished;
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

    /// <summary>Applies one recommended action and invokes the supplied callback at the exact moment UI input is dispatched.</summary>
    public Action<Decision, int, Action?>? AssistWithDispatch;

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

    private void InvalidateAskedState(bool clearCardSelect, bool keepMapPeek = false)
    {
        if (_askedOpen || _executingCombatEvent.HasValue)
        {
            Log.Info($"[Fit] invalidate-asked kind={_askedKind} serial={_askedSerial} step={_askedStep} f={_askedFloor} clearSelect={clearCardSelect} keepMapPeek={keepMapPeek} events={InputLog.Events.Count}");
        }
        Game.Assist.CancelPending();
        _askedOpen = false;
        _askedHash = 0;
        _askedSerial = 0;
        _askedStep = -1;
        _executingCombatEvent = null;
        _executingCombatAction = null;
        _askedReply = null;
        _askedByAi = false;
        _askedRoom = null;
        _askedEventId = "";
        _askedShopCardTitles = Array.Empty<string?>();
        _askedRestLabels = Array.Empty<string?>();
        _askedRewardOpenPotionSlot = false;
        _askedRewardHasEctoplasm = false;
        _askedPickedCards = Array.Empty<CardModel>();
        _askedCardRewardTask = null;
        _askedCardRewardOptions = Array.Empty<CardCreationResult>();
        _askedCardRewardExtras = Array.Empty<CardRewardAlternative>();
        _askedCardRewardRef = null;
        _askedBundleTask = null;
        _prevAction = -1;
        _prevStepId = -1;
        _shownMapPeek = false;
        if (!keepMapPeek)
        {
            _inMapPeek = false;
            _proceedOpenedMap = false;
            _wasInPendingMap = false;
            _mapUnlockedInRoom = false;
            _mapUnlockedRoom = null;
        }
        _heldConfirmPopup = false;
        InputLog.Events.Clear();
        if (clearCardSelect)
        {
            _fit.ClearAllPending();
            _activeSelectPrompt = null;
            _pendingParentToken = null;
            _pendingParentRewardRef = null;
            _awaitingProceedMap = false;
            _awaitingProceedRoom = null;
            _awaitingProceedKind = DecisionKind.None;
            _awaitingProceedUntilMs = 0;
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
        InvalidateAskedState(clearCardSelect: false);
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
        _fit.FlushAbandonedPendingReplies();
        InvalidateAskedState(clearCardSelect: true);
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
                InvalidateAskedState(clearCardSelect: true);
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

    /// <summary>
    /// Executes one AI-recommended action and binds AI attribution strictly to the exact moment the UI input is
    /// dispatched, preventing sticky _askedByAi flags or cross-state misattribution across async frame delays.
    /// </summary>
    public bool DispatchAiAction(Decision d, int row, ulong expectedHash)
    {
        if ((AssistWithDispatch == null && Assist == null) || Game.Assist.Running)
        {
            return false;
        }
        if (row < 0 || row >= d.Actions.Count)
        {
            return false;
        }
        ulong targetHash = expectedHash;
        int targetStep = _askedOpen && _askedHash == expectedHash ? _askedStep : -1;
        SelectionPrompt? targetPrompt = d.Context is CardSelectContext ? _shownSelection?.Prompt : null;

        void OnDispatch()
        {
            bool matchedAsked = _askedOpen && _askedHash == targetHash && _askedStep == targetStep;
            bool matchedSelect = targetPrompt != null && ReferenceEquals(_activeSelectPrompt, targetPrompt);
            if (matchedAsked || matchedSelect)
            {
                _askedByAi = true;
                if (targetPrompt != null)
                {
                    _fit.MarkCardSelectAiTainted(targetPrompt);
                }
                Log.Info($"[Fit] ai-dispatch row={row} label=\"{Labels.Of(d, row)}\" kind={d.Kind} serial={_askedSerial} step={_askedStep} matchedAsked={matchedAsked} matchedSelect={matchedSelect}");
            }
            else
            {
                Log.Info($"[Fit] ai-dispatch-miss row={row} kind={d.Kind} targetStep={targetStep} curOpen={_askedOpen} curStep={_askedStep} curSerial={_askedSerial}");
            }
        }

        if (AssistWithDispatch != null)
        {
            AssistWithDispatch(d, row, OnDispatch);
        }
        else
        {
            OnDispatch();
            Assist!(d, row);
        }
        return true;
    }

    /// <summary>Applies the recommended action of the current decision (only when assist_click_enabled is true).</summary>
    public bool AssistTop()
    {
        JsonObject? reply = AskReply;
        Decision? d = AskDecision;
        if (reply == null || d == null)
        {
            return false;
        }
        if (reply["actions"] is not JsonArray acts || acts.Count == 0 || acts[0]?["row"] is not JsonValue rv || !rv.TryGetValue(out int row))
        {
            return false;
        }
        return DispatchAiAction(d, row, _lastHash);
    }

    private void ResetRunState()
    {
        Game.Assist.CancelPending();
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
        _askedSerial = 0;
        _askedStep = -1;
        _executingCombatEvent = null;
        _executingCombatAction = null;
        _askedSelection = null;
        _askedPicked = Array.Empty<int>();
        _askedPickedCards = Array.Empty<CardModel>();
        _askedCardRewardTask = null;
        _askedCardRewardOptions = Array.Empty<CardCreationResult>();
        _askedCardRewardExtras = Array.Empty<CardRewardAlternative>();
        _askedCardRewardRef = null;
        _askedBundleTask = null;
        _activeSelectPrompt = null;
        _pendingParentToken = null;
        _pendingParentRewardRef = null;
        _askedReply = null;
        _prevAction = -1;
        _prevStepId = -1;
        _shownMapPeek = false;
        _inMapPeek = false;
        _proceedOpenedMap = false;
        _wasInPendingMap = false;
        _pendingMapVisitedCount = -1;
        _mapUnlockedInRoom = false;
        _mapUnlockedRoom = null;
        _askedRoom = null;
        _awaitingProceedMap = false;
        _awaitingProceedRoom = null;
        _awaitingProceedKind = DecisionKind.None;
        _awaitingProceedUntilMs = 0;
        _heldConfirmPopup = false;
        _step = 0;
        _autoSteps = 0;
        _skipNextStepIncrement = false;
        _serverError = "";
        _liveFrameCharacter = "";
        _rfMismatchStreak = 0;
        _lastMismatchRf = 0;
        _askedFloor = 0;
        _askedByAi = false;
        _askedInCombat = false;
        _askedEventId = "";
        _askedShopCardTitles = Array.Empty<string?>();
        _askedRestLabels = Array.Empty<string?>();
        _askedRewardOpenPotionSlot = false;
        _askedRewardHasEctoplasm = false;
        _fit.ClearAllPending();
        InputLog.Events.Clear();
    }

    private void FinalizeActiveCardSelectIfClosed()
    {
        SelectionPrompt? prompt = _activeSelectPrompt;
        if (prompt == null || prompt.IsOpen)
        {
            return;
        }
        _activeSelectPrompt = null;
        if (ReferenceEquals(_pendingParentToken, prompt))
        {
            _pendingParentToken = null;
        }
        List<CardModel>? final = ReadSelectionFinal(prompt);
        List<object>? finalCards = null;
        List<string>? finalLabels = null;
        if (final != null)
        {
            finalCards = new List<object>(final.Count);
            finalLabels = new List<string>(final.Count);
            for (int i = 0; i < final.Count; i++)
            {
                finalCards.Add(final[i]);
                finalLabels.Add(Labels.Card(final[i]));
            }
        }
        _fit.FinalizeCardSelectIfClosed(prompt, finalCards, finalLabels);
    }

    private void OnBeforeLocalInput()
    {
        if (!_cfg.PreciseFitCapture || _inStep || Game.Assist.Running || Game.Assist.IsDispatchingInput)
        {
            return;
        }
        if (!_askedOpen || InputLog.Events.Count > 0)
        {
            Step(_clock.Elapsed.TotalMilliseconds, fromPreInput: true);
        }
    }

    private void OnAfterLocalInput()
    {
        if (_cfg.PreciseFitCapture)
        {
            RequestImmediateScan();
        }
    }

    private void OnBeforeCombatActionExecute(GameAction action)
    {
        if (!_cfg.PreciseFitCapture || _inStep)
        {
            return;
        }
        CombatManager? cm = CombatManager.Instance;
        if (cm == null || !cm.IsInProgress)
        {
            return;
        }
        if (!InputLog.TryEventFromGameAction(action, out SpireAdvisor.Game.InputEvent ev))
        {
            return;
        }
        if (!_askedOpen || _executingCombatEvent.HasValue || _askedKind != DecisionKind.Combat)
        {
            Step(_clock.Elapsed.TotalMilliseconds, fromPreInput: true, allowExecutingAction: action);
        }
        if (_askedOpen && _askedKind == DecisionKind.Combat && !_executingCombatEvent.HasValue)
        {
            _executingCombatEvent = ev;
            _executingCombatAction = action;
            Log.Info($"[Fit] combat-exec arm {InputLog.FormatEvent(ev)} serial={_askedSerial} step={_askedStep} f={_askedFloor} action={action.GetType().Name}");
        }
    }

    private void OnAfterActionFinished(GameAction action)
    {
        if (_executingCombatAction != null && ReferenceEquals(action, _executingCombatAction))
        {
            _executingCombatAction = null;
            if (action.State != GameActionState.Finished)
            {
                string evStr = _executingCombatEvent.HasValue ? InputLog.FormatEvent(_executingCombatEvent.Value) : "none";
                Log.Info($"[Fit] combat-exec abort state={action.State} ev={evStr} serial={_askedSerial} step={_askedStep} clearedEvents={InputLog.Events.Count}");
                _executingCombatEvent = null;
                InputLog.Events.Clear();
            }
        }
        if (_cfg.PreciseFitCapture)
        {
            RequestImmediateScan();
        }
    }

    private void Step(double nowMs, bool fromPreInput = false, GameAction? allowExecutingAction = null)
    {
        if (_inStep)
        {
            return;
        }
        _inStep = true;
        try
        {
            StepCore(nowMs, fromPreInput, allowExecutingAction);
        }
        finally
        {
            _inStep = false;
        }
    }

    private void StepCore(double nowMs, bool fromPreInput, GameAction? allowExecutingAction)
    {
        ScanGeneration++;
        ScanResult r = _scanner.Scan(allowExecutingAction);
        if ((fromPreInput || allowExecutingAction != null) && r.State is ScanState.NoRun or ScanState.RunEnded or ScanState.Multiplayer or ScanState.Busy)
        {
            return;
        }
        LastScan = r;
        SyncFitRun(r);
        if (!_askedOpen && _activeSelectPrompt != null && !_activeSelectPrompt.IsOpen)
        {
            FinalizeActiveCardSelectIfClosed();
        }
        if (r.State == ScanState.RunEnded)
        {
            ResetRunState();
            _shownState = ScanState.RunEnded;
            _shownKind = DecisionKind.None;
            _marks.Clear();
            RenderRunEndedHud();
            return;
        }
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
        if (_heldConfirmPopup && d.Kind != DecisionKind.Confirm)
        {
            int pruned = InputLog.PruneConfirmCancelEvents();
            if (pruned > 0)
            {
                Log.Info($"[Fit] input prune-confirm-cancel removed={pruned}");
            }
            _heldConfirmPopup = false;
        }
        object? currentRoom = d.Episode?.Run?.CurrentRoom;
        bool hasTravelEvent = InputLog.Events.Exists(e => e.Verb == Verb.Travel);
        bool hasProceedEvent = InputLog.Events.Exists(e => e.Verb == Verb.Proceed);
        bool hasNonProceedEvent = InputLog.Events.Exists(e => e.Verb != Verb.Proceed);

        if (_awaitingProceedMap)
        {
            bool sameRoomAndKind = d.Kind == _awaitingProceedKind && ReferenceEquals(currentRoom, _awaitingProceedRoom);
            if (!sameRoomAndKind || hasNonProceedEvent || nowMs >= _awaitingProceedUntilMs)
            {
                string endReason = !sameRoomAndKind
                    ? $"transition->{d.Kind}"
                    : (hasNonProceedEvent ? "non-proceed-input" : "timeout");
                Log.Info($"[Fit] proceed-await-end reason={endReason} awaited={_awaitingProceedKind} next={r.State}/{d.Kind} sameRoom={ReferenceEquals(currentRoom, _awaitingProceedRoom)}");
                if (d.Kind == DecisionKind.Map && ReferenceEquals(currentRoom, _awaitingProceedRoom))
                {
                    _proceedOpenedMap = true;
                }
                else if (!ReferenceEquals(currentRoom, _awaitingProceedRoom) && _fit.HasPendingProceedOrSkips)
                {
                    _fit.CommitPendingProceedAndDeferredSkips();
                }
                else if (hasNonProceedEvent || (sameRoomAndKind && nowMs >= _awaitingProceedUntilMs))
                {
                    _fit.CancelPendingProceed();
                    _mapUnlockedInRoom = false;
                    _mapUnlockedRoom = null;
                    _prevAction = -1;
                    _prevStepId = -1;
                    _lastHash = 0;
                }
                _awaitingProceedMap = false;
                _awaitingProceedRoom = null;
                _awaitingProceedKind = DecisionKind.None;
                _awaitingProceedUntilMs = 0;
            }
            else
            {
                InputLog.Events.RemoveAll(e => e.Verb == Verb.Proceed);
                AskDecision = null;
                _marks.Clear();
                _lastMarked = -1;
                _shownState = ScanState.Busy;
                ConnectionStatus(Labels.Chinese ? "等待中 · 正在切换地图" : "waiting · opening map");
                UpdateMismatchWarning();
                return;
            }
        }

        // If we just exited a Map screen (including single-node ScanState.Auto maps) before ResolvePrevious,
        // settle or cancel any pending Proceed / deferred CardReward skips based on whether we actually left the room.
        if (d.Kind != DecisionKind.Map && _wasInPendingMap)
        {
            _wasInPendingMap = false;
            int visitedCount = d.Episode?.Run?.VisitedMapCoords.Count ?? -1;
            bool travelledByCoords = _pendingMapVisitedCount >= 0 && visitedCount > _pendingMapVisitedCount;
            _pendingMapVisitedCount = -1;
            if (hasTravelEvent || travelledByCoords || !ReferenceEquals(currentRoom, _mapUnlockedRoom))
            {
                _fit.CommitPendingProceedAndDeferredSkips();
            }
            else if (_askedKind != DecisionKind.Map)
            {
                _fit.CancelPendingProceed();
            }
        }

        if (!ReferenceEquals(currentRoom, _mapUnlockedRoom) || d.Kind == DecisionKind.Combat)
        {
            if (_mapUnlockedRoom != null && !ReferenceEquals(currentRoom, _mapUnlockedRoom) && _fit.HasPendingProceedOrSkips)
            {
                _fit.CommitPendingProceedAndDeferredSkips();
            }
            _mapUnlockedInRoom = false;
            _mapUnlockedRoom = null;
        }

        if (!_askedOpen && !fromPreInput && hasProceedEvent && !hasNonProceedEvent
            && d.Kind is not (DecisionKind.Map or DecisionKind.Combat or DecisionKind.Confirm))
        {
            InputLog.Events.RemoveAll(e => e.Verb == Verb.Proceed);
            _mapUnlockedInRoom = true;
            _mapUnlockedRoom = currentRoom;
            _awaitingProceedMap = true;
            _awaitingProceedRoom = currentRoom;
            _awaitingProceedKind = d.Kind;
            _awaitingProceedUntilMs = nowMs + ProceedTransitionGraceMs;
            AskDecision = null;
            _marks.Clear();
            _lastMarked = -1;
            _shownState = ScanState.Busy;
            Log.Info($"[Fit] proceed-await-start kind={d.Kind} serial=0 step={_step} f={d.Episode?.Run?.TotalFloor ?? 0} byAi=False auto=True");
            ConnectionStatus(Labels.Chinese ? "等待中 · 正在切换地图" : "waiting · opening map");
            UpdateMismatchWarning();
            return;
        }

        bool openedMapViaProceed = d.Kind == DecisionKind.Map
            && (_proceedOpenedMap || hasProceedEvent);
        if (d.Kind == DecisionKind.Map && openedMapViaProceed)
        {
            _proceedOpenedMap = true;
            _mapUnlockedInRoom = true;
            _mapUnlockedRoom = currentRoom;
            _wasInPendingMap = true;
            _pendingMapVisitedCount = d.Episode?.Run?.VisitedMapCoords.Count ?? -1;
        }
        else if (d.Kind == DecisionKind.Map && _fit.HasPendingProceedOrSkips && !r.MapPeek)
        {
            _wasInPendingMap = true;
            if (_pendingMapVisitedCount < 0)
            {
                _pendingMapVisitedCount = d.Episode?.Run?.VisitedMapCoords.Count ?? -1;
            }
        }
        else if (d.Kind != DecisionKind.Map)
        {
            _proceedOpenedMap = false;
        }

        bool isUnlockedReopenMap = d.Kind == DecisionKind.Map && !r.MapPeek && _mapUnlockedInRoom;
        bool isMapPeek = r.State == ScanState.Ask
            && d.Kind == DecisionKind.Map
            && !hasTravelEvent
            && !openedMapViaProceed
            && !isUnlockedReopenMap
            && (r.MapPeek
                || _inMapPeek
                || (_askedOpen && _askedKind != DecisionKind.Map && InputLog.Events.Count == 0));
        if (d.Kind != DecisionKind.Map || !isMapPeek)
        {
            _inMapPeek = false;
        }
        else
        {
            _inMapPeek = true;
        }
        long t0 = Stopwatch.GetTimestamp();
        int encodedStep = (_skipNextStepIncrement && r.State == ScanState.Ask && !isMapPeek && _step > 0) ? _step : _step + 1;
        byte[] frame = _frames.Encode(d, episode, encodedStep, _autoSteps);
        _encodeMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
        ulong hash = FrameSource.ContentHash(frame);
        AskDecision = r.State == ScanState.Ask ? d : null;
        if (hash == _lastHash)
        {
            if (fromPreInput || allowExecutingAction != null)
            {
                return;
            }
            if (isMapPeek && _askedOpen && InputLog.Events.Count > 0)
            {
                InvalidateAskedState(clearCardSelect: false, keepMapPeek: true);
                _skipNextStepIncrement = false;
            }
            else if (_askedOpen && _shownState == ScanState.Ask && !_shownMapPeek && InputLog.Events.Count > 0)
            {
                int pruned = InputLog.PruneUnmatched(_asked);
                if (pruned > 0)
                {
                    Log.Info($"[Fit] input prune-unmatched removed={pruned} remaining={InputLog.Events.Count} kind={_askedKind} step={_askedStep}");
                }
            }
            ConnectionStatus(null);
            UpdateMismatchWarning();
            if (!_settings.Visible && _lastMarked < 0 && ((_shownSerial == _serial && _reply != null) || _shownState == ScanState.Auto))
            {
                Render();
            }
            return;
        }
        if (isMapPeek && _askedOpen && InputLog.Events.Count > 0)
        {
            // Player used/discarded a potion while peeking at the map; invalidate the stale pre-peek frame
            // instead of pairing a MapPeek potion action with the previous room/reward decision.
            InvalidateAskedState(clearCardSelect: false, keepMapPeek: true);
            _skipNextStepIncrement = false;
        }
        bool uiConfirmHold = r.State == ScanState.Auto && (r.UiOnly || d.Kind == DecisionKind.Confirm);
        if (uiConfirmHold && d.Kind == DecisionKind.Confirm)
        {
            _heldConfirmPopup = true;
        }
        bool returnToAsked = r.State == ScanState.Ask && !isMapPeek && _askedOpen && hash == _askedHash && InputLog.Events.Count == 0;
        bool holdAsked = uiConfirmHold || isMapPeek || returnToAsked;
        if (holdAsked && _askedOpen)
        {
            Log.Info($"[Fit] hold-asked kind={_askedKind} serial={_askedSerial} step={_askedStep} uiConfirm={uiConfirmHold} mapPeek={isMapPeek} returnToAsked={returnToAsked} next={r.State}/{d.Kind}");
        }
        if (returnToAsked && _askedStep > 0 && encodedStep != _askedStep)
        {
            frame = _frames.Encode(d, episode, _askedStep, _autoSteps);
        }
        _lastHash = hash;
        _serverError = "";
        if (!holdAsked)
        {
            ResolvePrevious(r, nowMs);
            if (_awaitingProceedMap)
            {
                AskDecision = null;
                _marks.Clear();
                _lastMarked = -1;
                _shownState = ScanState.Busy;
                ConnectionStatus(Labels.Chinese ? "等待中 · 正在切换地图" : "waiting · opening map");
                UpdateMismatchWarning();
                return;
            }
        }
        if (!_askedOpen && d.Episode?.Run is { } settledRun && settledRun.CurrentRoom is { } settledRoom)
        {
            _fit.CaptureCheckpoint(
                settledRun.CurrentActIndex,
                settledRun.VisitedMapCoords?.Count ?? -1,
                settledRun.TotalFloor,
                settledRoom.IsPreFinished);
        }
        _shownState = r.State;
        _shownKind = d.Kind;
        _shownInCombat = IsCombatDecision(d);
        _shownMapPeek = isMapPeek;
        _shownActions.Clear();
        _shownActions.AddRange(d.Actions);
        _shownAutoIndex = r.AutoIndex;
        _shownSelection = d.Kind == DecisionKind.CardSelect ? r.Selection : null;
        if (d.Kind == DecisionKind.CardSelect && r.Selection != null)
        {
            _activeSelectPrompt = r.Selection.Prompt;
        }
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
        bool sendAutoFeedback = !advanceAsk && r.State == ScanState.Auto && !isMapPeek && !returnToAsked && _prevAction >= 0;
        req.IsPeek = !advanceAsk;
        int loggedPrev = (advanceAsk || sendAutoFeedback) ? _prevAction : -1;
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
            _askedEventId = d.Kind == DecisionKind.Event && d.Context is EventContext eventCtx ? eventCtx.EventId : "";
            if (d.Kind == DecisionKind.Shop)
            {
                _askedShopCardTitles = new string?[d.Actions.Count];
                for (int si = 0; si < d.Actions.Count; si++)
                {
                    LegalAction sa = d.Actions[si];
                    if (sa.Verb != Verb.ChooseOption || sa.Source.Kind != RefKind.ShopEntry) continue;
                    _askedShopCardTitles[si] = sa.Source.ShopEntry switch
                    {
                        MerchantCardEntry mce when mce.CreationResult != null => Labels.Card(mce.CreationResult.Card),
                        MerchantRelicEntry mre when mre.Model != null => LabelText(mre.Model.Title),
                        MerchantPotionEntry mpe when mpe.Model != null => LabelText(mpe.Model.Title),
                        _ => null,
                    };
                }
            }
            else
            {
                _askedShopCardTitles = Array.Empty<string?>();
            }
            if (d.Kind == DecisionKind.Rest)
            {
                _askedRestLabels = new string?[d.Actions.Count];
                for (int ri = 0; ri < d.Actions.Count; ri++)
                {
                    LegalAction ra = d.Actions[ri];
                    if (ra.Verb == Verb.ChooseOption && ra.Source.Kind == RefKind.RestOption)
                    {
                        _askedRestLabels[ri] = RestHistoryLabel(ra.Source.RestOption);
                    }
                }
            }
            else
            {
                _askedRestLabels = Array.Empty<string?>();
            }
            bool hasOpenPotionSlot = false;
            bool hasEctoplasm = false;
            if (d.Kind == DecisionKind.Reward && d.Episode?.Run is RunState rewardRun
                && d.ActingSeat >= 0 && d.ActingSeat < rewardRun.Players.Count)
            {
                var rewardPlayer = rewardRun.Players[d.ActingSeat];
                hasOpenPotionSlot = rewardPlayer.HasOpenPotionSlots;
                IReadOnlyList<RelicModel> ownedRelics = rewardPlayer.Relics;
                for (int ri = 0; ri < ownedRelics.Count; ri++)
                {
                    if (string.Equals(ownedRelics[ri].Id.Entry, "ECTOPLASM", StringComparison.OrdinalIgnoreCase))
                    {
                        hasEctoplasm = true;
                        break;
                    }
                }
            }
            _askedRewardOpenPotionSlot = hasOpenPotionSlot;
            _askedRewardHasEctoplasm = hasEctoplasm;
            _askedSelection = r.Selection;
            _askedPicked = r.Selection != null ? (int[])r.Selection.Context.OptionPicked.Clone() : Array.Empty<int>();
            _askedPickedCards = r.Selection != null ? r.Selection.Context.Picked.ToArray() : Array.Empty<CardModel>();
            if (d.Kind == DecisionKind.CardReward && r.CardRewardScreen != null)
            {
                _askedCardRewardTask = r.CardRewardScreen._completionSource?.Task;
                _askedCardRewardOptions = r.CardRewardScreen._options.ToArray();
                _askedCardRewardExtras = r.CardRewardScreen._extraOptions.ToArray();
                _askedCardRewardRef = d.Context is CardRewardContext crc ? crc.Reward : null;
            }
            else
            {
                _askedCardRewardTask = null;
                _askedCardRewardOptions = Array.Empty<CardCreationResult>();
                _askedCardRewardExtras = Array.Empty<CardRewardAlternative>();
                _askedCardRewardRef = null;
            }
            _askedBundleTask = d.Kind == DecisionKind.Bundle ? r.BundleScreen?._completionSource?.Task : null;
            _askedHash = hash;
            _askedSerial = req.Serial;
            _askedStep = _step;
            _askedFloor = d.Episode?.Run?.TotalFloor ?? 0;
            _askedRoom = currentRoom;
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
            if (sendAutoFeedback)
            {
                req.Header["prev_action"] = _prevAction;
                if (_prevStepId >= 0)
                {
                    req.Header["prev_step_id"] = _prevStepId;
                }
                _prevAction = -1;
                _prevStepId = -1;
            }
            else
            {
                req.Header["prev_action"] = -1;
            }
            req.Header["peek"] = true;
        }
        if (_cfg.DumpFrames)
        {
            string dir = Path.Combine(Log.Dir, "frames", _session + "-" + episode);
            Directory.CreateDirectory(dir);
            File.WriteAllBytes(Path.Combine(dir, $"{_serial:D5}-{d.Kind}{(r.State == ScanState.Auto ? "-auto" : "")}.bin"), frame);
        }
        _client.Post(req);
        if (fromPreInput || allowExecutingAction != null)
        {
            _nextScan = nowMs + _cfg.ScanIntervalMs;
        }
        string preTag = fromPreInput ? (allowExecutingAction != null ? " execPre=True" : " preInput=True") : "";
        Log.Info($"decision #{_serial} {r.State} {d.Kind} f={d.Episode?.Run?.TotalFloor ?? 0} step={(advanceAsk ? _step : encodedStep)} actions={d.Actions.Count} prev={loggedPrev} peek={!advanceAsk}{preTag} encode={_encodeMs:0.00}ms bytes={frame.Length}");
        ConnectionStatus(null);
        Render();
    }

    private void ResolvePrevious(ScanResult now, double nowMs)
    {
        if (!_askedOpen)
        {
            InputLog.Events.Clear();
            _executingCombatEvent = null;
            _executingCombatAction = null;
            return;
        }
        Game.Assist.CancelPending(includeDispatched: false);
        int resolvedStep = _askedStep;
        long askedSerial = _cfg.PreciseFitCapture ? _askedSerial : 0;
        SpireAdvisor.Game.InputEvent? resolvedCombatEv = _executingCombatEvent;
        _executingCombatEvent = null;
        _executingCombatAction = null;
        _askedOpen = false;
        _askedHash = 0;
        _askedSerial = 0;
        _askedStep = -1;
        bool isSelect = _askedKind == DecisionKind.CardSelect && _askedSelection != null;
        bool isCardReward = _askedKind == DecisionKind.CardReward && _askedCardRewardTask != null;
        bool isBundle = _askedKind == DecisionKind.Bundle && _askedBundleTask != null;
        int action;
        int fitAction;
        string matchSrc;
        string evDesc = resolvedCombatEv.HasValue ? InputLog.FormatEvent(resolvedCombatEv.Value) : InputLog.FormatEvents(InputLog.Events);
        List<SpireAdvisor.Game.InputEvent> resolvedEvents = new(InputLog.Events);
        if (isSelect)
        {
            action = SelectionStep(now);
            fitAction = action;
            matchSrc = "select";
        }
        else if (isCardReward)
        {
            action = CardRewardStep();
            fitAction = action;
            matchSrc = "cardReward";
        }
        else if (isBundle)
        {
            action = BundleStep();
            fitAction = action;
            matchSrc = "bundle";
        }
        else if (_cfg.PreciseFitCapture && _askedKind == DecisionKind.Combat && resolvedCombatEv.HasValue)
        {
            _singleCombatEvent.Clear();
            _singleCombatEvent.Add(resolvedCombatEv.Value);
            action = InputLog.MatchDetailed(_asked, _singleCombatEvent, out fitAction);
            matchSrc = "combatExec";
        }
        else if (_cfg.PreciseFitCapture)
        {
            action = InputLog.MatchDetailed(_asked, InputLog.Events, out fitAction);
            matchSrc = "precise";
        }
        else
        {
            action = InputLog.Match(_asked, InputLog.Events);
            fitAction = action;
            matchSrc = "match";
        }
        InputLog.Events.Clear();
        _prevAction = action;
        _prevStepId = action >= 0 ? resolvedStep : -1;
        bool byAi = _askedByAi;
        _askedByAi = false;
        int loggedRow = fitAction >= 0 ? fitAction : action;
        string loggedLabel = loggedRow >= 0 && loggedRow < _askedLabels.Count ? _askedLabels[loggedRow] : ("#" + loggedRow);
        Log.Info($"[Fit] resolve serial={askedSerial} step={resolvedStep} f={_askedFloor} {_askedKind}->{now.State}/{now.Decision.Kind} src={matchSrc} act={action} fit={fitAction} label=\"{loggedLabel}\" byAi={byAi} hasReply={_askedReply != null} events=[{evDesc}]");
        if (isSelect)
        {
            bool cancelledBackToParent = !byAi
                && !_askedSelection!.Prompt.IsOpen
                && _pendingParentToken != null
                && ReferenceEquals(_pendingParentToken, _askedSelection.Prompt)
                && action >= 0 && action < _asked.Count && _asked[action].Verb == Verb.Cancel;
            if (cancelledBackToParent)
            {
                // Hand-cancelled out of a cancelable sub-selection (e.g. Rest -> Smith -> Cancel back to Rest):
                // reset server CycleBan/history so the explored parent option keeps its original model probability weights.
                _prevAction = -1;
                _prevStepId = -1;
                _pendingParentToken = null;
            }
            else if (!_askedSelection!.Prompt.IsOpen && ReferenceEquals(_pendingParentToken, _askedSelection.Prompt))
            {
                _pendingParentToken = null;
            }
            ScoreCardSelection(now, action, byAi, askedSerial);
            RecordHistoryCardSelect(now);
            if (!_askedSelection!.Prompt.IsOpen && ReferenceEquals(_activeSelectPrompt, _askedSelection.Prompt))
            {
                _activeSelectPrompt = null;
            }
        }
        else
        {
            bool rewardStillPresent = false;
            if (_askedKind == DecisionKind.CardReward)
            {
                object? parentToken = _pendingParentToken;
                object? rewardRef = _pendingParentRewardRef ?? _askedCardRewardRef;
                _pendingParentToken = null;
                _pendingParentRewardRef = null;
                _askedCardRewardRef = null;

                rewardStillPresent = rewardRef != null
                    && now.State is ScanState.Ask or ScanState.Auto
                    && now.Decision.Kind == DecisionKind.Reward
                    && ContainsRewardRef(now.Decision.Actions, rewardRef);

                if (action < 0 || rewardStillPresent)
                {
                    // Player pressed Back OR pressed Skip (in STS2, SkipCardRewardAlternative does NOT remove
                    // the CardReward from NRewardsScreen — the player can reopen it anytime until leaving via Map).
                    if (parentToken != null)
                    {
                        _fit.CancelPendingParent(parentToken);
                    }
                    if (rewardStillPresent && action >= 0 && !byAi && rewardRef != null)
                    {
                        _fit.StageDeferredRewardSkip(
                            rewardRef,
                            _askedInCombat ? FitDomain.Combat : FitDomain.Macro,
                            _askedFloor,
                            Labels.Kind(_askedKind),
                            _askedKind.ToString(),
                            action,
                            _askedReply,
                            _asked,
                            _askedLabels,
                            replySerial: askedSerial,
                            offerHash: CardRewardOfferHash(_asked, now.Decision.Episode?.Run));
                    }
                    // Keep _prevAction / _prevStepId intact when action >= 0 (e.g. Skip) so the server
                    // records the CardReward decline in PublicHistory, CycleBan, and UXGuard instead of
                    // resetting trackers and leaving the skipped CardReward recommended at 100%.
                }
                else
                {
                    // CardReward was genuinely consumed (a card was picked or a consuming alternative like Singing Bowl).
                    _fit.RemoveDeferredRewardSkip(rewardRef);
                    if (parentToken != null)
                    {
                        _fit.CommitPendingParent(parentToken);
                    }
                }
                RecordHistoryCardReward(loggedRow);
            }

            if (_askedKind == DecisionKind.Event)
            {
                RecordHistoryEventChoice(loggedRow);
            }

            if (_askedKind == DecisionKind.Shop)
            {
                RecordHistoryShop(resolvedEvents);
            }

            if (_askedKind == DecisionKind.Rest)
            {
                RecordHistoryRest(loggedRow);
            }

            if (_askedKind == DecisionKind.Reward)
            {
                RecordHistoryReward();
            }

            if (_askedKind == DecisionKind.Treasure)
            {
                RecordHistoryTreasure();
            }

            if (_askedKind == DecisionKind.Bundle)
            {
                RecordHistoryBundle(action);
            }

            if (_askedKind == DecisionKind.Map)
            {
                if (fitAction >= 0 && fitAction < _asked.Count && _asked[fitAction].Verb == Verb.Travel)
                {
                    RecordHistoryMap(fitAction);
                    // Irreversible point reached: travelling to the next map node commits any staged Proceed & skipped CardRewards.
                    _fit.CommitPendingProceedAndDeferredSkips();
                }
                else if (now.Decision.Kind != DecisionKind.Map)
                {
                    // Closed map back to Reward / Shop / Rest / Event without travelling: cancel staged Proceed and reset CycleBan.
                    Log.Info($"[Fit] map-close-no-travel serial={askedSerial} step={resolvedStep} next={now.Decision.Kind}");
                    _fit.CancelPendingProceed();
                    _prevAction = -1;
                    _prevStepId = -1;
                }
            }

            bool matchedProceed = fitAction >= 0
                && fitAction < _asked.Count
                && _asked[fitAction].Verb == Verb.Proceed;
            bool awaitingSameRoomProceedTransition = _askedKind != DecisionKind.Map
                && matchedProceed
                && now.State is ScanState.Ask or ScanState.Auto
                && now.Decision.Kind == _askedKind
                && ReferenceEquals(now.Decision.Episode?.Run?.CurrentRoom, _askedRoom);

            if (byAi)
            {
                // The advisor itself played this step: clear any stale selection session and never measure AI against itself.
                _fit.ClearPendingCardSelect();
                _activeSelectPrompt = null;
                _pendingParentToken = null;
                _pendingParentRewardRef = null;
                if (awaitingSameRoomProceedTransition)
                {
                    _mapUnlockedInRoom = true;
                    _mapUnlockedRoom = _askedRoom;
                    _awaitingProceedMap = true;
                    _awaitingProceedRoom = _askedRoom;
                    _awaitingProceedKind = _askedKind;
                    _awaitingProceedUntilMs = nowMs + ProceedTransitionGraceMs;
                    Log.Info($"[Fit] proceed-await-start kind={_askedKind} serial={askedSerial} step={resolvedStep} f={_askedFloor} byAi=True");
                }
            }
            else if (fitAction >= 0 && !rewardStillPresent)
            {
                bool openedCancelableSelect = now.State == ScanState.Ask
                    && now.Decision.Kind == DecisionKind.CardSelect
                    && now.Decision.Context is CardSelectContext csc
                    && csc.Cancelable
                    && now.Selection != null;
                bool openedBackableCardReward = _askedKind == DecisionKind.Reward
                    && now.State == ScanState.Ask
                    && now.Decision.Kind == DecisionKind.CardReward;
                bool openedBackableMapViaProceed = _askedKind != DecisionKind.Map
                    && matchedProceed
                    && now.State is ScanState.Ask or ScanState.Auto
                    && (now.Decision.Kind == DecisionKind.Map || awaitingSameRoomProceedTransition);

                if (openedCancelableSelect)
                {
                    _pendingParentToken = now.Selection!.Prompt;
                    _pendingParentRewardRef = null;
                    _fit.StageParentDecision(
                        now.Selection.Prompt,
                        _askedInCombat ? FitDomain.Combat : FitDomain.Macro,
                        _askedFloor,
                        Labels.Kind(_askedKind),
                        _askedKind.ToString(),
                        fitAction,
                        _askedReply,
                        _asked,
                        _askedLabels,
                        replySerial: askedSerial);
                }
                else if (openedBackableCardReward)
                {
                    object? rewardToken = MegaCrit.Sts2.Core.Nodes.Screens.Overlays.NOverlayStack.Instance?.Peek() as object
                        ?? now.Decision.Context;
                    object? rewardRef = fitAction < _asked.Count ? _asked[fitAction].Source.Object : null;
                    if (rewardToken != null)
                    {
                        _pendingParentToken = rewardToken;
                        _pendingParentRewardRef = rewardRef;
                        _fit.StageParentDecision(
                            rewardToken,
                            _askedInCombat ? FitDomain.Combat : FitDomain.Macro,
                            _askedFloor,
                            Labels.Kind(_askedKind),
                            _askedKind.ToString(),
                            fitAction,
                            _askedReply,
                            _asked,
                            _askedLabels,
                            rewardRef,
                            replySerial: askedSerial);
                    }
                    else
                    {
                        _fit.RecordStep(
                            _askedInCombat ? FitDomain.Combat : FitDomain.Macro,
                            _askedFloor,
                            Labels.Kind(_askedKind),
                            _askedKind.ToString(),
                            fitAction,
                            _askedReply,
                            _asked,
                            _askedLabels,
                            replySerial: askedSerial);
                    }
                }
                else if (openedBackableMapViaProceed)
                {
                    _fit.StagePendingProceed(
                        _askedInCombat ? FitDomain.Combat : FitDomain.Macro,
                        _askedFloor,
                        Labels.Kind(_askedKind),
                        _askedKind.ToString(),
                        fitAction,
                        _askedReply,
                        _asked,
                        _askedLabels,
                        replySerial: askedSerial);
                    if (awaitingSameRoomProceedTransition)
                    {
                        _mapUnlockedInRoom = true;
                        _mapUnlockedRoom = _askedRoom;
                        _awaitingProceedMap = true;
                        _awaitingProceedRoom = _askedRoom;
                        _awaitingProceedKind = _askedKind;
                        _awaitingProceedUntilMs = nowMs + ProceedTransitionGraceMs;
                        Log.Info($"[Fit] proceed-await-start kind={_askedKind} serial={askedSerial} step={resolvedStep} f={_askedFloor} byAi=False");
                    }
                }
                else
                {
                    _fit.RecordStep(
                        _askedInCombat ? FitDomain.Combat : FitDomain.Macro,
                        _askedFloor,
                        Labels.Kind(_askedKind),
                        _askedKind.ToString(),
                        fitAction,
                        _askedReply,
                        _asked,
                        _askedLabels,
                        replySerial: askedSerial,
                        rewardHasOpenPotionSlot: _askedRewardOpenPotionSlot,
                        rewardHasEctoplasm: _askedRewardHasEctoplasm);
                }
            }
        }
        if (_cfg.LogDecisions)
        {
            DecisionLog(fitAction >= 0 ? fitAction : action);
        }
    }

    private static bool ContainsRewardRef(IReadOnlyList<LegalAction> actions, object rewardRef)
    {
        for (int i = 0; i < actions.Count; i++)
        {
            if (actions[i].Source.Kind == RefKind.Reward && ReferenceEquals(actions[i].Source.Object, rewardRef))
            {
                return true;
            }
        }
        return false;
    }

    private static ulong CardRewardOfferHash(IReadOnlyList<LegalAction> actions, RunState? run)
    {
        ulong h = 14695981039346656037UL;
        static void Mix(ref ulong hash, string? text)
        {
            if (text != null)
            {
                for (int i = 0; i < text.Length; i++)
                {
                    hash ^= text[i];
                    hash *= 1099511628211UL;
                }
            }
            hash ^= 0xFFUL;
            hash *= 1099511628211UL;
        }
        static void MixInt(ref ulong hash, int val)
        {
            hash ^= unchecked((uint)val);
            hash *= 1099511628211UL;
        }
        if (run != null && run.Players.Count > 0)
        {
            var p = run.Players[0];
            var deck = p.Deck.Cards;
            MixInt(ref h, deck.Count);
            for (int i = 0; i < deck.Count; i++)
            {
                CardModel dc = deck[i];
                Mix(ref h, dc.Id.Entry);
                MixInt(ref h, dc.CurrentUpgradeLevel);
                Mix(ref h, dc.Enchantment?.Id.Entry);
                MixInt(ref h, dc.Enchantment?.Amount ?? 0);
            }
            var relics = p.Relics;
            MixInt(ref h, relics.Count);
            for (int i = 0; i < relics.Count; i++)
            {
                Mix(ref h, relics[i].Id.Entry);
            }
        }
        for (int i = 0; i < actions.Count; i++)
        {
            LegalAction a = actions[i];
            MixInt(ref h, (int)a.Verb);
            if (a.Verb == Verb.PickOfferCard && a.Source.Kind == RefKind.Card && a.Source.Object is CardModel card)
            {
                Mix(ref h, card.Id.Entry);
                MixInt(ref h, card.CurrentUpgradeLevel);
                Mix(ref h, card.Enchantment?.Id.Entry);
                MixInt(ref h, card.Enchantment?.Amount ?? 0);
            }
            else if (a.Verb == Verb.ChooseOption && a.Source.Kind == RefKind.CardRewardAlt && a.Source.Object is CardRewardAlternative alt)
            {
                Mix(ref h, alt.OptionId);
            }
        }
        return h == 0 ? 1UL : h;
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
        List<CardModel>? final = ReadSelectionFinal(sel.Prompt);
        if (final == null)
        {
            return -1;
        }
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

    /// <summary>
    /// Resolves a completed CardReward screen from its authoritative completion task rather than UI click hooks,
    /// so mobile two-tap confirmation (STS2Mobile) and multi-card preview clicks never drop or conflict.
    /// </summary>
    private int CardRewardStep()
    {
        Task<int?>? task = _askedCardRewardTask;
        CardCreationResult[] options = _askedCardRewardOptions;
        CardRewardAlternative[] extras = _askedCardRewardExtras;
        _askedCardRewardTask = null;
        _askedCardRewardOptions = Array.Empty<CardCreationResult>();
        _askedCardRewardExtras = Array.Empty<CardRewardAlternative>();
        if (task == null || !task.IsCompletedSuccessfully)
        {
            return -1;
        }
        int? picked = task.Result;
        if (!picked.HasValue)
        {
            return -1;
        }
        int idx = picked.Value;
        if (idx >= 0 && idx < options.Length)
        {
            CardModel card = options[idx].Card;
            for (int i = 0; i < _asked.Count; i++)
            {
                if (_asked[i].Verb == Verb.PickOfferCard
                    && _asked[i].Source.Index == idx
                    && ReferenceEquals(_asked[i].Source.Object, card))
                {
                    return i;
                }
            }
            for (int i = 0; i < _asked.Count; i++)
            {
                if (_asked[i].Verb == Verb.PickOfferCard && ReferenceEquals(_asked[i].Source.Object, card))
                {
                    return i;
                }
            }
            return FindAsked(Verb.PickOfferCard, idx);
        }
        int extraIdx = idx - options.Length;
        if (extraIdx >= 0 && extraIdx < extras.Length)
        {
            CardRewardAlternative alt = extras[extraIdx];
            for (int i = 0; i < _asked.Count; i++)
            {
                if (_asked[i].Verb == Verb.ChooseOption && ReferenceEquals(_asked[i].Source.Object, alt))
                {
                    return i;
                }
            }
        }
        return -1;
    }

    /// <summary>
    /// Resolves a completed NChooseABundleSelectionScreen from its authoritative completion task rather than UI button hooks.
    /// </summary>
    private int BundleStep()
    {
        Task<IEnumerable<IReadOnlyList<CardModel>>>? task = _askedBundleTask;
        _askedBundleTask = null;
        if (task == null || !task.IsCompletedSuccessfully)
        {
            return -1;
        }
        IReadOnlyList<CardModel>? chosen = task.Result?.FirstOrDefault();
        if (chosen == null)
        {
            return FindAsked(Verb.Skip, -1);
        }
        for (int i = 0; i < _asked.Count; i++)
        {
            if (_asked[i].Verb == Verb.ChooseOption && ReferenceEquals(_asked[i].Source.Object, chosen))
            {
                return i;
            }
        }
        for (int i = 0; i < _asked.Count; i++)
        {
            if (_asked[i].Verb == Verb.ChooseOption
                && _asked[i].Source.Object is IReadOnlyList<CardModel> offer
                && offer.Count == chosen.Count
                && offer.SequenceEqual(chosen))
            {
                return i;
            }
        }
        return -1;
    }

    /// <summary>The cards a completed selection prompt returned; null while it is still open or its result is unreadable.</summary>
    private static List<CardModel>? ReadSelectionFinal(SelectionPrompt prompt)
    {
        var task = prompt.Task;
        if (task == null || !task.IsCompletedSuccessfully)
        {
            return null;
        }
        object? result;
        try
        {
            System.Reflection.PropertyInfo? prop = task.GetType().GetProperty("Result");
            if (prop == null)
            {
                return null;
            }
            result = prop.GetValue(task);
        }
        catch
        {
            return null;
        }
        return result switch
        {
            CardModel one => new List<CardModel> { one },
            IEnumerable<CardModel> many => new List<CardModel>(many),
            _ => new List<CardModel>(),
        };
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
    /// Keeps the unified fit statistic attached to the run and prunes abandoned timelines on seed changes, floor rollbacks,
    /// same-floor save/load restarts, and combat round rollbacks. Waits until the run scene and room transition have
    /// settled so save/load reloads never observe a stale pre-AppendToMapPointHistory <see cref="RunState.TotalFloor"/>.
    /// </summary>
    private void SyncFitRun(ScanResult scan)
    {
        RunState? run = null;
        RunManager? rm = null;
        try
        {
            rm = RunManager.Instance;
            run = rm?.DebugOnlyGetState();
        }
        catch { }

        if (run == null)
        {
            PotionStash.SyncRun(null);
            return;
        }
        if (run.Players.Count != 1 || scan.State is ScanState.NoRun or ScanState.RunEnded or ScanState.Multiplayer)
        {
            return;
        }
        // Sync the run-weights file before the roomSettled check: the opening map can be shown while
        // CurrentRoom is still null, and its travel choice still belongs to floor 1.
        try
        {
            _weights.SyncRun(run.Rng.StringSeed, run.Players[0].Character.Id.Entry);
        }
        catch { }
        bool roomSettled = false;
        try
        {
            roomSettled = rm != null
                && NRun.Instance != null
                && !rm.IsChangingRooms
                && !(NMapScreen.Instance?.IsTraveling ?? false)
                && run.CurrentRoom != null;
        }
        catch { }
        if (!roomSettled)
        {
            return;
        }

        // Rolls the potion stash back when a save is loaded, so SL can never hand out a duplicate potion.
        PotionStash.SyncRun(run);
        // Same for the history weights: a reload drops entries recorded in the abandoned attempt.
        _weights.SyncRoom(run);

        ulong seed = 0;
        try { seed = run.Rng.Seed; } catch { }
        CombatState? combatState = null;
        int combatRound = 0;
        try
        {
            CombatManager? cm = CombatManager.Instance;
            if (cm != null && cm.IsInProgress)
            {
                combatState = cm.DebugOnlyGetState();
                combatRound = combatState?.RoundNumber ?? 0;
            }
        }
        catch { }
        int actIndex = 0;
        int visitedCount = -1;
        bool isPreFinished = false;
        bool isPreFinishedCombat = false;
        try
        {
            actIndex = run.CurrentActIndex;
            visitedCount = run.VisitedMapCoords?.Count ?? -1;
            AbstractRoom? room = run.CurrentRoom;
            isPreFinished = room?.IsPreFinished ?? false;
            isPreFinishedCombat = room is CombatRoom;
        }
        catch { }
        _fit.SyncRun(
            run,
            seed,
            run.TotalFloor,
            _scanner.Episode,
            combatState,
            combatRound,
            actIndex,
            visitedCount,
            isPreFinished,
            isPreFinishedCombat);
    }

    private void ScoreCardSelection(ScanResult now, int action, bool byAi, long askedSerial)
    {
        CardSelectBuilder sel = _askedSelection!;
        SelectionPrompt prompt = sel.Prompt;
        int pickedBefore = _askedPickedCards.Length > 0 ? _askedPickedCards.Length : 0;
        if (pickedBefore == 0)
        {
            for (int i = 0; i < _askedPicked.Length; i++)
            {
                pickedBefore += _askedPicked[i];
            }
        }

        List<int>? finalOrdinals = null;
        List<string>? finalLabels = null;
        List<object>? pickedAfterCards = null;
        if (prompt.IsOpen)
        {
            if (now.Selection != null && ReferenceEquals(now.Selection.Prompt, sel.Prompt))
            {
                IReadOnlyList<CardModel> after = now.Selection.Context.Picked;
                pickedAfterCards = new List<object>(after.Count);
                for (int i = 0; i < after.Count; i++)
                {
                    pickedAfterCards.Add(after[i]);
                }
            }
        }
        else
        {
            List<CardModel>? final = ReadSelectionFinal(prompt);
            if (final != null)
            {
                finalOrdinals = new List<int>(final.Count);
                finalLabels = new List<string>(final.Count);
                pickedAfterCards = new List<object>(final.Count);
                for (int i = 0; i < final.Count; i++)
                {
                    pickedAfterCards.Add(final[i]);
                    finalLabels.Add(Labels.Card(final[i]));
                    int ord = sel.OrdinalOf(final[i]);
                    if (ord >= 0)
                    {
                        finalOrdinals.Add(ord);
                    }
                }
            }
        }

        _fit.HandleCardSelect(
            prompt,
            prompt.IsOpen,
            byAi,
            _askedInCombat ? FitDomain.Combat : FitDomain.Macro,
            _askedFloor,
            Labels.Kind(DecisionKind.CardSelect),
            action,
            pickedBefore,
            sel.Context.OptionCounts,
            _askedReply,
            _asked,
            _askedLabels,
            finalOrdinals,
            finalLabels,
            pickedAfterCards,
            replySerial: askedSerial);
    }

    /// <summary>HUD tooltip body: decision count plus the three largest player/model disagreements of this run.</summary>
    private string FitTooltip()
    {
        string key = $"{Labels.Chinese}|{_fit.Count}|{_fit.Perfect}|{_fit.HasBothDomains}|{_fit.SyncRate:0.0000}|{_fit.CombatCount}|{_fit.CombatSyncRate:0.0000}|{_fit.MacroCount}|{_fit.MacroSyncRate:0.0000}";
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
        System.Text.StringBuilder sb = new System.Text.StringBuilder(384);
        double totalRate = _fit.SyncRate ?? 0.0;
        string balanceNote = _fit.HasBothDomains
            ? (zh ? " · 战斗/宏观各占 50%" : " · 50% Combat / 50% Macro")
            : "";
        sb.Append(zh
            ? $"【本局拟合度】{(totalRate * 100.0):0.0}%（按 AI 把握程度加权{balanceNote}）\n统计范围：本局全部手操决策（F9/F10 接管不计）\n累计 {_fit.Count} 步 · 与 AI 首选一致 {_fit.Perfect} 步（{(_fit.Count > 0 ? _fit.Perfect * 100.0 / _fit.Count : 0.0):0.0}%）"
            : $"【Run Fit】{(totalRate * 100.0):0.0}% (policy-weighted{balanceNote})\nScope: every manual decision of this run (F9/F10 excluded)\n{_fit.Count} steps · {_fit.Perfect} matched the AI top pick ({(_fit.Count > 0 ? _fit.Perfect * 100.0 / _fit.Count : 0.0):0.0}%)");

        if (_fit.CombatCount > 0 && _fit.CombatSyncRate.HasValue)
        {
            double cr = _fit.CombatSyncRate.Value;
            sb.Append('\n').Append(zh
                ? $"├ 战斗拟合 {(cr * 100.0):0.0}% · {_fit.CombatCount} 步（一致 {_fit.CombatPerfect} 步）"
                : $"├ Combat fit {(cr * 100.0):0.0}% · {_fit.CombatCount} steps ({_fit.CombatPerfect} matched)");
        }
        if (_fit.MacroCount > 0 && _fit.MacroSyncRate.HasValue)
        {
            double mr = _fit.MacroSyncRate.Value;
            sb.Append('\n').Append(zh
                ? $"└ 宏观拟合 {(mr * 100.0):0.0}% · {_fit.MacroCount} 步（一致 {_fit.MacroPerfect} 步）"
                : $"└ Macro fit {(mr * 100.0):0.0}% · {_fit.MacroCount} steps ({_fit.MacroPerfect} matched)");
        }

        IReadOnlyList<FitTracker.WorstStep> worst = _fit.Worst;
        if (worst.Count > 0)
        {
            sb.Append('\n').Append(zh
                ? "最大分歧（按「AI 把握 × 偏离程度」排序）："
                : "Biggest disagreements (AI confidence x deviation):");
            for (int i = 0; i < worst.Count; i++)
            {
                FitTracker.WorstStep w = worst[i];
                string domainTag = w.Domain == FitDomain.Combat
                    ? (zh ? "战斗" : "Combat")
                    : (zh ? "宏观" : "Macro");
                sb.Append('\n').Append(zh
                    ? $"· [{domainTag}] {w.Kind} · 第{w.Floor}层：你「{w.Chosen}」({w.ChosenProb * 100:0.#}%)，AI 首选「{w.Top}」({w.TopProb * 100:0.#}%) » 认可度 {w.Score * 100:0.#}%"
                    : $"· [{domainTag}] {w.Kind} · floor {w.Floor}: you 「{w.Chosen}」({w.ChosenProb * 100:0.#}%), AI 「{w.Top}」({w.TopProb * 100:0.#}%) » fit {w.Score * 100:0.#}%");
            }
        }
        return sb.ToString();
    }

    private static Dictionary<int, double> ReplyProbs(JsonObject? reply)
    {
        var probs = new Dictionary<int, double>();
        if (reply?["actions"] is JsonArray acts)
        {
            for (int i = 0; i < acts.Count; i++)
            {
                if (acts[i] is JsonObject a && a["row"] is JsonValue rv && rv.TryGetValue(out int row))
                {
                    probs[row] = Num(a["prob"]) ?? 0.0;
                }
            }
        }
        return probs;
    }

    /// <summary>First reply on a floor: its P(win) is the "P(win) after entering this floor" shown in run history.</summary>
    private void RecordHistoryPwin(JsonObject reply)
    {
        try
        {
            if (_askedFloor <= 0) return;
            if (Num(reply["pwin"]) is not double pwin || !double.IsFinite(pwin)) return;
            _weights.RecordPwin(_askedFloor, pwin);
        }
        catch (Exception e)
        {
            Log.Warn("history weights pwin failed: " + e.Message);
        }
    }

    /// <summary>Map travel: saves the weight of the chosen node (and every candidate) for the floor being entered.</summary>
    private void RecordHistoryMap(int chosenRow)
    {
        try
        {
            if (_askedReply == null || chosenRow < 0 || chosenRow >= _asked.Count) return;
            if (_asked[chosenRow].Verb != Verb.Travel) return;
            Dictionary<int, double> probs = ReplyProbs(_askedReply);
            var options = new List<RunWeightsStore.WeightEntry>();
            for (int i = 0; i < _asked.Count; i++)
            {
                if (_asked[i].Verb != Verb.Travel || !probs.TryGetValue(i, out double p)) continue;
                string optLabel = i < _askedLabels.Count ? _askedLabels[i] : "?";
                options.Add(new RunWeightsStore.WeightEntry
                {
                    Key = optLabel,
                    Label = optLabel,
                    Prob = Math.Round(p, 4),
                });
            }
            double chosenProb = probs.TryGetValue(chosenRow, out double cp) ? cp : 0.0;
            string label = chosenRow < _askedLabels.Count ? _askedLabels[chosenRow] : "?";
            int targetFloor = _askedFloor + 1;
            _weights.RecordMap(targetFloor, label, chosenProb, options);
            Log.Info($"[Weights] map -> floor {targetFloor} chosen=\"{label}\" p={chosenProb:0.000}");
        }
        catch (Exception e)
        {
            Log.Warn("history weights map failed: " + e.Message);
        }
    }

    /// <summary>Card reward: saves every offered card's weight and the skip-all weight; the unified store places each
    /// after its name in the history tooltip (skip-all as a new tinted row on the side the player used).</summary>
    private void RecordHistoryCardReward(int chosenRow)
    {
        try
        {
            if (_askedKind != DecisionKind.CardReward || _askedReply == null || _asked.Count == 0) return;
            if (chosenRow < 0 || chosenRow >= _asked.Count) return;
            Dictionary<int, double> probs = ReplyProbs(_askedReply);
            var offerParts = new List<string>();
            for (int i = 0; i < _asked.Count; i++)
            {
                LegalAction a = _asked[i];
                if (a.Verb == Verb.PickOfferCard && a.Source.Kind == RefKind.Card && a.Source.Object != null)
                {
                    offerParts.Add(a.Source.Card.Id.Entry);
                }
            }
            string offerKey = string.Join(",", offerParts);
            bool skipped = false;
            LegalAction chosenAction = _asked[chosenRow];
            if (chosenAction.Verb == Verb.Skip)
            {
                skipped = true;
            }
            else if (chosenAction.Verb == Verb.ChooseOption && chosenAction.Source.Kind == RefKind.CardRewardAlt)
            {
                try { skipped = string.Equals(chosenAction.Source.CardRewardAlt?.OptionId, "Skip", StringComparison.OrdinalIgnoreCase); } catch { }
            }

            var entries = new List<RunWeightsStore.WeightEntry>();
            for (int i = 0; i < _asked.Count; i++)
            {
                LegalAction a = _asked[i];
                double p = probs.TryGetValue(i, out double pv) ? pv : 0.0;
                if (a.Verb == Verb.PickOfferCard && a.Source.Kind == RefKind.Card && a.Source.Object != null)
                {
                    string label = Labels.Card(a.Source.Card);
                    if (string.IsNullOrEmpty(label)) continue;
                    entries.Add(new RunWeightsStore.WeightEntry
                    {
                        Key = $"card_reward:{offerKey}:{label}",
                        Label = label,
                        Prob = p,
                    });
                }
                else if (a.Verb == Verb.ChooseOption && a.Source.Kind == RefKind.CardRewardAlt)
                {
                    string? optId = null;
                    try { optId = a.Source.CardRewardAlt?.OptionId; } catch { }
                    if (string.Equals(optId, "Skip", StringComparison.OrdinalIgnoreCase))
                    {
                        entries.Add(new RunWeightsStore.WeightEntry
                        {
                            Key = $"card_reward:{offerKey}:skip",
                            Label = Labels.Chinese ? "全跳" : "Skip all",
                            Prob = p,
                            Row = skipped ? "reward" : "skipped",
                        });
                    }
                }
            }
            if (entries.Count == 0) return;
            _weights.RecordEntries(_askedFloor, entries);
            Log.Info($"[Weights] card reward floor {_askedFloor} entries={entries.Count} skipped={skipped}");
        }
        catch (Exception e)
        {
            Log.Warn("history weights card reward failed: " + e.Message);
        }
    }

    /// <summary>Event: saves every offered option's weight; the unified store writes each after the matching
    /// "chose / skipped" line (options whose titles carry unmatched variables are skipped).</summary>
    private void RecordHistoryEventChoice(int chosenRow)
    {
        try
        {
            if (_askedKind != DecisionKind.Event || _askedReply == null || _asked.Count == 0) return;
            Dictionary<int, double> probs = ReplyProbs(_askedReply);
            var raw = new List<(string Label, double Prob)>();
            for (int i = 0; i < _asked.Count; i++)
            {
                LegalAction a = _asked[i];
                if (a.Verb != Verb.ChooseOption || a.Source.Kind != RefKind.EventOption) continue;
                EventOption? opt = a.Source.EventOption;
                if (opt == null) continue;
                string label = ChoiceTitle(opt);
                if (string.IsNullOrEmpty(label)) continue;
                if (label.IndexOf('{') >= 0 || label.IndexOf('}') >= 0) continue;
                raw.Add((label, probs.TryGetValue(i, out double p) ? p : 0.0));
            }
            if (raw.Count == 0) return;
            string signature = string.Join("|", raw.ConvertAll(r => r.Label));
            var entries = new List<RunWeightsStore.WeightEntry>(raw.Count);
            foreach ((string label, double prob) in raw)
            {
                entries.Add(new RunWeightsStore.WeightEntry
                {
                    Key = $"event:{_askedEventId}:{signature}:{label}",
                    Label = label,
                    Prob = prob,
                });
            }
            _weights.RecordEntries(_askedFloor, entries);
            Log.Info($"[Weights] event \"{_askedEventId}\" floor {_askedFloor} entries={entries.Count}");
        }
        catch (Exception e)
        {
            Log.Warn("history weights event choice failed: " + e.Message);
        }
    }

    /// <summary>Shop: records the weight of every purchase made in this decision tick (purchased cards, relics and
    /// potions all show up in run history; skipped stock is left without a weight). Multiple quick purchases can
    /// land in one tick, so every matched purchase event is written, not just the first one.</summary>
    private void RecordHistoryShop(List<SpireAdvisor.Game.InputEvent> events)
    {
        try
        {
            if (_askedKind != DecisionKind.Shop || _askedReply == null || events.Count == 0) return;
            Dictionary<int, double> probs = ReplyProbs(_askedReply);
            var entries = new List<RunWeightsStore.WeightEntry>();
            foreach (SpireAdvisor.Game.InputEvent e in events)
            {
                if (e.Verb != Verb.ChooseOption) continue;
                int idx = InputLog.MatchAction(_asked, e);
                if (idx < 0 || idx >= _asked.Count) continue;
                if (_asked[idx].Verb != Verb.ChooseOption || _asked[idx].Source.Kind != RefKind.ShopEntry) continue;
                string? label = idx < _askedShopCardTitles.Length ? _askedShopCardTitles[idx] : null;
                if (string.IsNullOrEmpty(label)) continue;
                double prob = probs.TryGetValue(idx, out double p) ? p : 0.0;
                entries.Add(new RunWeightsStore.WeightEntry
                {
                    Key = $"shop:{label}",
                    Label = label,
                    Prob = prob,
                });
                Log.Info($"[Weights] shop floor {_askedFloor} bought \"{label}\" p={prob:0.000}");
            }
            if (entries.Count == 0) return;
            _weights.RecordEntries(_askedFloor, entries);
        }
        catch (Exception e)
        {
            Log.Warn("history weights shop failed: " + e.Message);
        }
    }

    /// <summary>Reward screen: records the weight of every offered relic / potion / special card reward, so the
    /// entry shows a weight whether the player took it or left it (the run history lists both).</summary>
    private void RecordHistoryReward()
    {
        try
        {
            if (_askedKind != DecisionKind.Reward || _askedReply == null) return;
            Dictionary<int, double> probs = ReplyProbs(_askedReply);
            var entries = new List<RunWeightsStore.WeightEntry>();
            for (int i = 0; i < _asked.Count; i++)
            {
                LegalAction a = _asked[i];
                if (a.Verb != Verb.ChooseOption || a.Source.Kind != RefKind.Reward) continue;
                string? label = RewardHistoryLabel(a.Source.Reward);
                if (string.IsNullOrEmpty(label)) continue;
                entries.Add(new RunWeightsStore.WeightEntry
                {
                    Key = $"reward:{label}",
                    Label = label,
                    Prob = probs.TryGetValue(i, out double p) ? p : 0.0,
                });
            }
            if (entries.Count == 0) return;
            _weights.RecordEntries(_askedFloor, entries);
            Log.Info($"[Weights] reward floor {_askedFloor} entries={entries.Count}");
        }
        catch (Exception e)
        {
            Log.Warn("history weights reward failed: " + e.Message);
        }
    }

    private static string? RewardHistoryLabel(Reward reward)
    {
        return reward switch
        {
            RelicReward rr when rr.Relic != null => LabelText(rr.Relic.Title),
            PotionReward pr when pr.Potion != null => LabelText(pr.Potion.Title),
            SpecialCardReward scr when scr._card != null => Labels.Card(scr._card),
            _ => null,
        };
    }

    /// <summary>Treasure chest: records the weight of every offered relic (the picked one shows up in run history).</summary>
    private void RecordHistoryTreasure()
    {
        try
        {
            if (_askedKind != DecisionKind.Treasure || _askedReply == null) return;
            Dictionary<int, double> probs = ReplyProbs(_askedReply);
            var entries = new List<RunWeightsStore.WeightEntry>();
            for (int i = 0; i < _asked.Count; i++)
            {
                LegalAction a = _asked[i];
                if (a.Verb != Verb.ChooseOption || a.Source.Kind != RefKind.TreasureRelic) continue;
                string label = LabelText(a.Source.Relic.Title);
                if (string.IsNullOrEmpty(label)) continue;
                entries.Add(new RunWeightsStore.WeightEntry
                {
                    Key = $"treasure:{label}",
                    Label = label,
                    Prob = probs.TryGetValue(i, out double p) ? p : 0.0,
                });
            }
            if (entries.Count == 0) return;
            _weights.RecordEntries(_askedFloor, entries);
            Log.Info($"[Weights] treasure floor {_askedFloor} entries={entries.Count}");
        }
        catch (Exception e)
        {
            Log.Warn("history weights treasure failed: " + e.Message);
        }
    }

    /// <summary>Card bundle pick (ScrollBoxes relic): every card in the chosen bundle is added to the deck and
    /// shows up in the history rewards list, so each gets the bundle option's weight.</summary>
    private void RecordHistoryBundle(int chosenRow)
    {
        try
        {
            if (_askedKind != DecisionKind.Bundle || _askedReply == null) return;
            if (chosenRow < 0 || chosenRow >= _asked.Count) return;
            LegalAction a = _asked[chosenRow];
            if (a.Verb != Verb.ChooseOption || a.Source.Kind != RefKind.Bundle || a.Source.Object == null) return;
            IReadOnlyList<CardModel> cards = (IReadOnlyList<CardModel>)a.Source.Object;
            Dictionary<int, double> probs = ReplyProbs(_askedReply);
            double prob = probs.TryGetValue(chosenRow, out double p) ? p : 0.0;
            var entries = new List<RunWeightsStore.WeightEntry>();
            foreach (CardModel card in cards)
            {
                string label = Labels.Card(card);
                if (string.IsNullOrEmpty(label)) continue;
                entries.Add(new RunWeightsStore.WeightEntry
                {
                    Key = $"bundle:{label}",
                    Label = label,
                    Prob = prob,
                });
            }
            if (entries.Count == 0) return;
            _weights.RecordEntries(_askedFloor, entries);
            Log.Info($"[Weights] bundle floor {_askedFloor} cards={entries.Count} p={prob:0.000}");
        }
        catch (Exception e)
        {
            Log.Warn("history weights bundle failed: " + e.Message);
        }
    }

    /// <summary>Card selection (rest upgrades, event enchants, removals, transforms and multi-card reward grids):
    /// records the weight of every card actually picked since the last ask, using the title the run history shows
    /// for the affected card. Cards only offered and skipped are never written.</summary>
    private void RecordHistoryCardSelect(ScanResult now)
    {
        try
        {
            if (_askedKind != DecisionKind.CardSelect || _askedReply == null || _askedSelection == null) return;
            CardSelectBuilder sel = _askedSelection;
            if (sel.Prompt.Kind is CardSelectKind.Hand or CardSelectKind.HandDiscard or CardSelectKind.HandUpgrade
                or CardSelectKind.CombatPile or CardSelectKind.Unknown) return;
            if (!sel.Prompt.IsOpen && (sel.Prompt.Task == null || !sel.Prompt.Task.IsCompletedSuccessfully)) return;

            List<CardModel>? current;
            if (now.Selection != null && ReferenceEquals(now.Selection.Prompt, sel.Prompt))
            {
                current = new List<CardModel>(now.Selection.Context.Picked);
            }
            else
            {
                current = ReadSelectionFinal(sel.Prompt);
            }
            if (current == null || current.Count <= _askedPickedCards.Length) return;

            // Multiset difference: the cards picked since the last ask (baseline is _askedPickedCards).
            var baseline = new Dictionary<CardModel, int>(ReferenceEqualityComparer.Instance);
            foreach (CardModel c in _askedPickedCards)
            {
                baseline[c] = baseline.TryGetValue(c, out int n) ? n + 1 : 1;
            }
            var newlyPicked = new List<(int Ordinal, CardModel Card)>();
            foreach (CardModel c in current)
            {
                if (baseline.TryGetValue(c, out int n) && n > 0)
                {
                    baseline[c] = n - 1;
                    continue;
                }
                int ordinal = sel.OrdinalOf(c);
                if (ordinal >= 0) newlyPicked.Add((ordinal, c));
            }
            if (newlyPicked.Count == 0) return;

            Dictionary<int, double> probs = ReplyProbs(_askedReply);
            string kind = sel.Prompt.Kind.ToString();
            var entries = new List<RunWeightsStore.WeightEntry>();
            foreach ((int ordinal, CardModel card) in newlyPicked)
            {
                string label = Labels.Card(card);
                if (string.IsNullOrEmpty(label)) continue;
                int row = FindAsked(Verb.SelectCard, ordinal);
                if (row < 0) continue;
                double prob = probs.TryGetValue(row, out double p) ? p : 0.0;
                entries.Add(new RunWeightsStore.WeightEntry
                {
                    Key = $"select:{kind}:{label}",
                    Label = label,
                    Prob = prob,
                });
                Log.Info($"[Weights] card select {kind} floor {_askedFloor} card \"{label}\" p={prob:0.000}");
            }
            if (entries.Count > 0)
            {
                _weights.RecordEntries(_askedFloor, entries);
            }
        }
        catch (Exception e)
        {
            Log.Warn("history weights card select failed: " + e.Message);
        }
    }

    /// <summary>Rest site: records the weight of the chosen option, using the same localized title the run history
    /// shows for that option id.</summary>
    private void RecordHistoryRest(int chosenRow)
    {
        try
        {
            if (_askedKind != DecisionKind.Rest || _askedReply == null
                || chosenRow < 0 || chosenRow >= _asked.Count) return;
            string? label = chosenRow < _askedRestLabels.Length ? _askedRestLabels[chosenRow] : null;
            if (string.IsNullOrEmpty(label)) return;
            Dictionary<int, double> probs = ReplyProbs(_askedReply);
            double prob = probs.TryGetValue(chosenRow, out double p) ? p : 0.0;
            _weights.RecordEntries(_askedFloor, new List<RunWeightsStore.WeightEntry>
            {
                new RunWeightsStore.WeightEntry
                {
                    Key = $"rest:{label}",
                    Label = label,
                    Prob = prob,
                },
            });
            Log.Info($"[Weights] rest floor {_askedFloor} choice \"{label}\" p={prob:0.000}");
        }
        catch (Exception e)
        {
            Log.Warn("history weights rest failed: " + e.Message);
        }
    }

    private static string RestHistoryLabel(RestSiteOption opt)
    {
        try
        {
            return LabelText(new MegaCrit.Sts2.Core.Localization.LocString("rest_site_ui", "OPTION_" + opt.OptionId + ".name"));
        }
        catch
        {
            return "";
        }
    }

    private static string LabelText(MegaCrit.Sts2.Core.Localization.LocString loc)
    {
        try
        {
            string? t = loc.GetFormattedText();
            if (!string.IsNullOrWhiteSpace(t)) return t;
        }
        catch
        {
            // fall through
        }
        try
        {
            return loc.GetRawText() ?? "";
        }
        catch
        {
            return "";
        }
    }

    private static string ChoiceTitle(EventOption opt)
    {
        try
        {
            string? title = opt.Title?.GetFormattedText();
            if (!string.IsNullOrWhiteSpace(title)) return title;
        }
        catch
        {
            // fall through to the raw text
        }
        try
        {
            string? raw = opt.Title?.GetRawText();
            if (!string.IsNullOrWhiteSpace(raw)) return raw;
        }
        catch
        {
            // ignore
        }
        return opt.TextKey ?? "";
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
        bool fitUpdated = false;
        bool latestUpdated = false;
        while (true)
        {
            JsonObject? reply = _client.TakeReply(out long serial);
            if (reply == null)
            {
                break;
            }
            // Always sync model metadata and reset_flags even if a newer scan superseded this serial,
            // so a slow auto-switch / reset_flags_mismatch negotiation is never dropped.
            ApplyModelMetaFromReply(reply, isFullHello: false);
            if (reply["reset_flags"] is JsonValue rfv && rfv.TryGetValue(out int rf))
            {
                bool changed = ApplyResetFlags(rf);
                if (reply["ok"]?.GetValue<bool>() != true && string.Equals((string?)reply["error"], "reset_flags_mismatch", StringComparison.Ordinal))
                {
                    if (_fit.DropPendingReply(serial))
                    {
                        fitUpdated = true;
                    }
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
                        InvalidateAskedState(clearCardSelect: false);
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
            bool ok = reply["ok"]?.GetValue<bool>() == true;
            if (ok)
            {
                if (_fit.ResolvePendingReply(serial, reply))
                {
                    fitUpdated = true;
                }
            }
            else if (_fit.DropPendingReply(serial))
            {
                fitUpdated = true;
            }
            if (serial != _serial)
            {
                if (!ok)
                {
                    Log.Warn($"[Fit] stale-reply-error serial={serial} curSerial={_serial} err={(string?)reply["error"]}");
                }
                continue;
            }
            if (!ok)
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
                RecordHistoryPwin(reply);
            }
            latestUpdated = true;
        }
        if (latestUpdated || fitUpdated)
        {
            if (latestUpdated)
            {
                ConnectionStatus(null);
            }
            Render();
        }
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
        if (!enabled)
        {
            Game.Assist.CancelPending(includeDispatched: false);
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

    private void RenderRunEndedHud()
    {
        UpdateHeaderModel();
        UpdateMismatchWarning();
        if (!_client.Connected)
        {
            ConnectionStatus(null);
        }
        else
        {
            string endedText = Labels.Chinese ? "对局已结束" : "Run ended";
            _hud.SetStatus(!string.IsNullOrEmpty(_autoPlayWarning) ? _autoPlayWarning : endedText);
            _hud.SetQuickActions(null);
        }
        _hud.SetContext("");
        _hud.ClearRows();
        _hud.SetMetrics(
            pwin: null,
            value: null,
            hpPred: null,
            floors: null,
            ms: null,
            curHp: null,
            maxHp: null,
            fitRate: _cfg.ShowFitRate ? _fit.SyncRate : null,
            fitTooltip: _cfg.ShowFitRate ? FitTooltip() : null,
            combatFitRate: _cfg.ShowFitRate ? _fit.CombatSyncRate : null,
            macroFitRate: _cfg.ShowFitRate ? _fit.MacroSyncRate : null,
            detailedFit: _cfg.ShowDetailedFit);
    }

    private void Render()
    {
        if (_shownState == ScanState.RunEnded)
        {
            RenderRunEndedHud();
            return;
        }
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

    /// <summary>A decision raised inside combat: single source of truth shared with <see cref="FitTracker"/>.</summary>
    private static bool IsCombatDecision(Decision d) =>
        FitTracker.ResolveDomain(d) == FitDomain.Combat;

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
        "event dialogue" => "对话中",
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

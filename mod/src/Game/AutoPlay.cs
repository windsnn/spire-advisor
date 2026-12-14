using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Characters;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.Capstones;
using MegaCrit.Sts2.Core.Nodes.Screens.CharacterSelect;
using MegaCrit.Sts2.Core.Nodes.Screens.Dread;
using MegaCrit.Sts2.Core.Nodes.Screens.GameOverScreen;
using MegaCrit.Sts2.Core.Nodes.Screens.MainMenu;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using SpireAdvisor.Advisor;
using SpireAdvisor.Decisions;
using SpireHost.Driver;

namespace SpireAdvisor.Game;

/// <summary>
/// Watchable, human-paced auto-play driver (toggled live via F10, disabled by default).
/// Executes the advisor's Top-1 recommendation strictly through the game's normal UI entry points
/// with configurable pacing delays and optional auto-restart (disabled by default).
/// Never modifies saves, profiles, or RNG seeds.
/// </summary>
public sealed class AutoPlay
{
    public bool Enabled { get; set; }
    public bool AutoRestart { get; set; }

    /// <summary>
    /// Which phase the takeover applies to: <see cref="Config.ScopeAll"/> (whole run),
    /// <see cref="Config.ScopeCombat"/> (combat only) or <see cref="Config.ScopeOutside"/> (everything but combat).
    /// </summary>
    public string Mode { get; set; } = Config.ScopeAll;
    public string RestartGameMode { get; set; } = "AUTO";
    public string Character { get; set; } = "AUTO";
    public int Ascension { get; set; } = -1;

    public int CombatCardMs { get; set; } = 650;
    public int CombatEndTurnMs { get; set; } = 800;
    public int MapMs { get; set; } = 1500;
    public int MacroMs { get; set; } = 1500;
    public int CardSelectMs { get; set; } = 900;
    public int ShopOpenMs { get; set; } = 800;
    public int AutoProceedMs { get; set; } = 500;
    public int GameOverMs { get; set; } = 4000;
    public int MenuStartMs { get; set; } = 2500;
    public int HoverClearMs { get; set; } = 1000;
    public int DoubleClickGuardMs { get; set; } = 3500;

    private ulong _pendingSig;
    private double _executeAtMs;
    private string _plannedLabel = "";

    private ulong _lastExecSig;
    private double _lastExecMs;
    private long _lastExecScanGen = -1;
    private long _failedBeforeExec;
    private long _cancelledBeforeExec;
    private bool _awaitingExecOutcome;
    private bool _lastAttemptCountedFailure;
    private int _consecutiveFailures;
    private ulong _failTrackSig;
    private double _lastFtueDismissMs = -10000;
    private double _lastAncientAdvanceMs = -10000;
    private double _lastTickMs;

    private double _gameOverSeenMs = -1;
    private double _menuSeenMs = -1;
    private double _simpleCardsViewSeenMs = -1;
    private int _menuFailCount;
    private double _menuBackoffUntilMs;
    private bool _restarting;
    private RunState? _handledGameOverRun;
    private NMerchantInventory? _openedShopInventory;
    private string _lastRunCharacter = "";
    private int _lastRunAscension = -1;
    private GameMode _lastRunGameMode = GameMode.None;
    private bool _lastRunRotatingDread;

    // Hover-tooltip hygiene during auto-play (never hijacks OS mouse cursor)
    private bool _hasMousePos;
    private Vector2 _lastMousePos;
    private double _lastHumanMouseMoveMs = -10000;
    private Control? _lastClearedHoverControl;

    /// <summary>Invoked when AutoPlay auto-pauses itself (e.g. circuit breaker after repeated failures).</summary>
    public Action<string>? OnAutoPaused;

    public bool IsRestarting => _restarting;

    /// <summary>Whether the takeover scope covers the current phase (combat vs. everywhere else).</summary>
    public bool CoversCurrentPhase => Covers(IsInCombatNow());

    /// <summary>Combat is in progress: the same signal the scanner uses to build a COMBAT decision.</summary>
    public static bool IsInCombatNow() => CombatManager.Instance?.IsInProgress == true;

    /// <summary>Scope test shared by the takeover gate and the HUD badge.</summary>
    public bool Covers(bool inCombat) => Mode switch
    {
        Config.ScopeCombat => inCombat,
        Config.ScopeOutside => !inCombat,
        _ => true,
    };

    public AutoPlay(Config cfg)
    {
        Enabled = cfg.AutoplayEnabled;
        ApplyConfig(cfg);
    }

    /// <summary>Applies live configuration changes (e.g. from the in-game settings panel) immediately.</summary>
    public void ApplyConfig(Config cfg)
    {
        bool prevAutoRestart = AutoRestart;
        AutoRestart = cfg.AutoplayAutoRestart;
        Mode = Config.NormalizeScope(cfg.AutoplayMode);
        if (!prevAutoRestart && AutoRestart)
        {
            _handledGameOverRun = null;
            _menuFailCount = 0;
            _menuBackoffUntilMs = 0;
        }
        RestartGameMode = Config.NormalizeAutoplayGameMode(cfg.AutoplayGameMode);
        Character = string.IsNullOrWhiteSpace(cfg.AutoplayCharacter) ? "AUTO" : cfg.AutoplayCharacter.Trim().ToUpperInvariant();
        Ascension = Math.Clamp(cfg.AutoplayAscension, -1, 10);
        CombatCardMs = Math.Clamp(cfg.AutoplayDelayCombatCardMs, 50, 15000);
        CombatEndTurnMs = Math.Clamp(cfg.AutoplayDelayCombatEndTurnMs, 50, 15000);
        MapMs = Math.Clamp(cfg.AutoplayDelayMapMs, 50, 30000);
        MacroMs = Math.Clamp(cfg.AutoplayDelayMacroMs, 50, 30000);
        CardSelectMs = Math.Clamp(cfg.AutoplayDelayCardSelectMs, 50, 15000);
        ShopOpenMs = Math.Clamp(cfg.AutoplayDelayShopOpenMs, 600, 15000);
        AutoProceedMs = Math.Clamp(cfg.AutoplayDelayAutoProceedMs, 50, 15000);
        GameOverMs = Math.Clamp(cfg.AutoplayDelayGameOverMs, 500, 30000);
        MenuStartMs = Math.Clamp(cfg.AutoplayDelayMenuStartMs, 500, 30000);
        HoverClearMs = Math.Clamp(cfg.AutoplayHoverClearMs, 0, 10000);
        DoubleClickGuardMs = Math.Clamp(cfg.AutoplayDoubleClickGuardMs, 500, 15000);
    }

    public void ResetPending()
    {
        _pendingSig = 0;
        _plannedLabel = "";
        _gameOverSeenMs = -1;
        _menuSeenMs = -1;
        _simpleCardsViewSeenMs = -1;
        _menuFailCount = 0;
        _menuBackoffUntilMs = 0;
        _handledGameOverRun = null;
        _lastExecSig = 0;
        _lastExecScanGen = -1;
        _awaitingExecOutcome = false;
        _lastAttemptCountedFailure = false;
        _consecutiveFailures = 0;
        _failTrackSig = 0;
    }

    private void TripCircuitBreaker(string reasonZh, string reasonEn)
    {
        Enabled = false;
        ResetPending();
        string msg = Labels.Chinese ? reasonZh : reasonEn;
        Log.Warn("autoplay paused: " + msg);
        OnAutoPaused?.Invoke(msg);
    }

    public void Tick(AdvisorLoop loop, double nowMs, bool paused = false)
    {
        _lastTickMs = nowMs;

        // Always remember the player's actual mode, character, ascension & rotating Dread flag even before F10 Auto-Play
        // is turned on, so Auto-Restart ("AUTO" / -1) seamlessly continues the same mode, character & ascension after game over.
        RunState? observedRun = RunManager.Instance.DebugOnlyGetState();
        if (observedRun != null && observedRun.Players.Count > 0)
        {
            string? entry = observedRun.Players[0].Character?.Id.Entry;
            if (!string.IsNullOrWhiteSpace(entry))
            {
                _lastRunCharacter = entry.ToUpperInvariant();
            }
            _lastRunAscension = Math.Clamp(observedRun.AscensionLevel, 0, 10);
            if (observedRun.GameMode != GameMode.None)
            {
                _lastRunGameMode = observedRun.GameMode;
            }
            _lastRunRotatingDread = observedRun.Players[0].ExtraFields?.IsPlayingRotatingCharacter ?? false;
        }

        if (!Enabled)
        {
            ResetPending();
            _hasMousePos = false;
            _lastClearedHoverControl = null;
            return;
        }
        // Scope gate: outside the configured phase (combat-only takeover between fights, or vice versa)
        // the driver stays completely passive, so the player keeps playing those stretches by hand.
        if (!CoversCurrentPhase)
        {
            _pendingSig = 0;
            _awaitingExecOutcome = false;
            _lastAttemptCountedFailure = false;
            _menuSeenMs = -1;
            _simpleCardsViewSeenMs = -1;
            _gameOverSeenMs = -1;
            return;
        }
        if (paused)
        {
            _pendingSig = 0;
            _menuSeenMs = -1;
            _simpleCardsViewSeenMs = -1;
            return;
        }
        if (HoverClearMs > 0)
        {
            UpdateHoverHygiene(nowMs);
        }
        if (_restarting)
        {
            return;
        }

        // Auto-dismiss first-time tutorial modals (NFtue) ONLY while AutoPlay is enabled, via normal button ForceClick.
        if (NModalContainer.Instance?.OpenModal is NFtue && nowMs - _lastFtueDismissMs >= 600)
        {
            if (Assist.TryDismissFtueModal())
            {
                _lastFtueDismissMs = nowMs;
                _pendingSig = 0;
                loop.RequestImmediateScan();
                return;
            }
        }

        RunState? run = RunManager.Instance.DebugOnlyGetState();
        // Guard against transient HP==0 frames during Fairy in a Bottle / Lizard Tail revivals:
        // RunState.IsGameOver only checks Players.All(p => p.Creature.IsDead), whereas RunManager.HasRunEnded
        // is set only after the run genuinely ends.
        bool isRealGameOver = run != null && (RunManager.Instance.HasRunEnded || (run.IsGameOver && NOverlayStack.Instance?.Peek() is NGameOverScreen));
        if (run != null && !isRealGameOver)
        {
            _handledGameOverRun = null;
            _menuFailCount = 0;
            _menuBackoffUntilMs = 0;
        }

        if (run != null && isRealGameOver)
        {
            _pendingSig = 0;
            _menuSeenMs = -1;
            _openedShopInventory = null;
            if (!AutoRestart || ReferenceEquals(_handledGameOverRun, run))
            {
                return;
            }
            if (_gameOverSeenMs < 0)
            {
                _gameOverSeenMs = nowMs;
                Log.Info("autoplay: game over detected, will restart after summary");
            }
            int initialWait = Math.Clamp(Math.Min(GameOverMs, 2200), 600, 3000);
            if (nowMs - _gameOverSeenMs >= initialWait)
            {
                _restarting = true;
                _handledGameOverRun = run;
                _gameOverSeenMs = -1;
                _ = HandleGameOverAndRestartAsync();
            }
            return;
        }
        _gameOverSeenMs = -1;

        if (run == null)
        {
            _openedShopInventory = null;
            _pendingSig = 0;
            NMainMenu? mm = NGame.Instance?.MainMenu;
            bool mainMenuClean = mm != null
                && GodotObject.IsInstanceValid(mm)
                && mm.IsVisibleInTree()
                && !(mm.SubmenuStack?.SubmenusOpen ?? false)
                && NModalContainer.Instance?.OpenModal == null;
            if (AutoRestart && mainMenuClean && nowMs >= _menuBackoffUntilMs)
            {
                if (_menuSeenMs < 0)
                {
                    _menuSeenMs = nowMs;
                }
                if (nowMs - _menuSeenMs >= MenuStartMs)
                {
                    _restarting = true;
                    _menuSeenMs = -1;
                    _ = StartFromMainMenuAsync();
                }
            }
            else
            {
                _menuSeenMs = -1;
            }
            return;
        }
        _menuSeenMs = -1;

        if (_openedShopInventory != null && (!TryGetActiveShop(out NMerchantInventory? activeShopInv, out _) || !ReferenceEquals(activeShopInv, _openedShopInventory)))
        {
            _openedShopInventory = null;
        }

        if (Assist.Running)
        {
            return;
        }

        if (_awaitingExecOutcome)
        {
            _awaitingExecOutcome = false;
            loop.RequestImmediateScan();
            if (Assist.Cancelled > _cancelledBeforeExec)
            {
                _lastExecSig = 0;
                _lastAttemptCountedFailure = false;
            }
            else if (Assist.Failed > _failedBeforeExec)
            {
                _consecutiveFailures++;
                _lastAttemptCountedFailure = true;
                if (_consecutiveFailures >= 5)
                {
                    TripCircuitBreaker(
                        "自动运行已暂停：连续 5 次点击失败，请手动处理当前界面",
                        "Auto-play paused: 5 consecutive action failures — please handle the current screen");
                    return;
                }
            }
            else
            {
                _lastAttemptCountedFailure = false;
            }
        }

        // Auto-dismiss read-only card summary capstones (e.g. Pandora's Box NSimpleCardsViewScreen)
        // after a watchable showcase delay so players see the transformed cards without stalling Auto-Play.
        // Never touches player-opened Pause / Deck / Settings capstones.
        if (NCapstoneContainer.Instance?.CurrentCapstoneScreen is NSimpleCardsViewScreen cardsView
            && GodotObject.IsInstanceValid(cardsView))
        {
            _pendingSig = 0;
            if (NModalContainer.Instance?.OpenModal != null)
            {
                _simpleCardsViewSeenMs = -1;
                return;
            }
            if (_simpleCardsViewSeenMs < 0)
            {
                _simpleCardsViewSeenMs = nowMs;
                Log.Info("autoplay: detected NSimpleCardsViewScreen (e.g. Pandora's Box preview); will auto-confirm after showcase delay");
            }
            int viewDelayMs = Math.Clamp(Math.Max(MacroMs, 1500), 1000, 4500);
            if (nowMs - _simpleCardsViewSeenMs >= viewDelayMs)
            {
                NButton? confirmBtn = cardsView.GetNodeOrNull<NButton>("ConfirmButton");
                if (confirmBtn != null && GodotObject.IsInstanceValid(confirmBtn) && confirmBtn.Visible && confirmBtn.IsEnabled)
                {
                    Log.Info("autoplay: auto-confirming NSimpleCardsViewScreen");
                    confirmBtn.ForceClick();
                    Assist.DismissStuckHoverTips(releaseFocus: true);
                    loop.RequestImmediateScan();
                    _simpleCardsViewSeenMs = nowMs + 1000;
                }
            }
            return;
        }
        _simpleCardsViewSeenMs = -1;

        // Ancient dialogue (e.g. Neow) fast advance: runs even while Scanner marks dialogue as Busy("event dialogue"),
        // with short ~350ms pacing WITHOUT recording _lastExecSig so multi-line introductions never stall.
        if (run.CurrentRoom is MegaCrit.Sts2.Core.Rooms.EventRoom
            && NModalContainer.Instance?.OpenModal == null
            && NCapstoneContainer.Instance?.InUse != true
            && !RunManager.Instance.IsPaused
            && !RunManager.Instance.IsChangingRooms
            && NOverlayStack.Instance?.Peek() == null
            && NRun.Instance?.EventRoom is NEventRoom evRoom && GodotObject.IsInstanceValid(evRoom)
            && evRoom.Layout is NAncientEventLayout anc && GodotObject.IsInstanceValid(anc)
            && anc._dialogueHitbox is NClickableControl hit && GodotObject.IsInstanceValid(hit)
            && hit.Visible && hit.IsEnabled)
        {
            _pendingSig = 0;
            if (nowMs - _lastAncientAdvanceMs >= 350)
            {
                _lastAncientAdvanceMs = nowMs;
                hit.EmitSignal(NClickableControl.SignalName.Released, hit);
                Assist.DismissStuckHoverTips(releaseFocus: true);
            }
            return;
        }

        // Never double-fire on a stale LastScan before Scanner has run a fresh Step().
        if (loop.ScanGeneration == _lastExecScanGen)
        {
            return;
        }

        ScanResult? scan = loop.LastScan;
        if (scan == null || scan.State is ScanState.NoRun or ScanState.RunEnded or ScanState.Multiplayer or ScanState.Busy)
        {
            _pendingSig = 0;
            return;
        }

        Decision d = scan.Decision;

        int targetRow;
        bool isAuto = scan.State == ScanState.Auto;
        if (isAuto)
        {
            targetRow = scan.AutoIndex;
        }
        else
        {
            JsonObject? reply = loop.AskReply;
            if (reply == null || loop.AskDecision == null || !ReferenceEquals(loop.AskDecision, d))
            {
                _pendingSig = 0;
                return;
            }
            if (reply["actions"] is not JsonArray arr || arr.Count == 0)
            {
                return;
            }
            targetRow = (int)arr[0]!["row"]!;
            if (scan.AutoIndex >= 0 && scan.AutoIndex < d.Actions.Count && !IsRowBanned(arr, scan.AutoIndex))
            {
                targetRow = scan.AutoIndex;
            }
        }

        if (targetRow < 0 || targetRow >= d.Actions.Count)
        {
            return;
        }

        // Include frame content hash & CardSelect pick progress so consecutive clicks on the same duplicate card class
        // (e.g. picking 2 Defends in a multi-card Transform screen) never stall on the anti-double-click guard,
        // while an unchanged frame still blocks accidental double-clicks.
        ulong pickedSalt = d.Context is CardSelectContext csc ? ((ulong)(uint)csc.Picked.Count * 0x9E3779B97F4A7C15UL) : 0UL;
        ulong sig = d.ShapeHash()
            ^ (loop.DecisionHash * 0xBF58476D1CE4E5B9UL)
            ^ pickedSalt
            ^ ((ulong)(uint)targetRow << 32)
            ^ (isAuto ? 0x8000000000000000UL : 0UL);
        if (sig == 0)
        {
            sig = 1;
        }

        if (sig != _failTrackSig)
        {
            _failTrackSig = sig;
            _consecutiveFailures = 0;
            _lastAttemptCountedFailure = false;
        }

        // Anti-double-click guard: never re-fire the exact same decision signature within DoubleClickGuardMs.
        if (sig == _lastExecSig && nowMs - _lastExecMs < DoubleClickGuardMs)
        {
            _pendingSig = 0;
            return;
        }

        if (sig != _pendingSig)
        {
            int delay = d.Kind == DecisionKind.Shop && NeedsShopInventoryOpen(d.Actions[targetRow].Verb)
                ? Math.Clamp(MacroMs / 3, 250, 550)
                : ComputeDelayMs(d, targetRow, scan);
            _pendingSig = sig;
            _executeAtMs = nowMs + delay;
            _plannedLabel = Labels.Of(d, targetRow);
            return;
        }

        if (nowMs < _executeAtMs)
        {
            return;
        }

        // Shop / Fake Merchant UX: always open the inventory first (even when leaving without buying)
        // so items & highlight box are visible and purchases never happen from outside the UI.
        if (d.Kind == DecisionKind.Shop && TryOpenShopInventoryFor(d.Actions[targetRow].Verb))
        {
            int afterOpenDelay = d.Actions[targetRow].Verb == Verb.Proceed
                ? Math.Clamp(Math.Max(ShopOpenMs + 700, Math.Min(MacroMs, 1800)), 900, 15000)
                : Math.Clamp(ShopOpenMs, 100, 15000);
            _executeAtMs = nowMs + afterOpenDelay;
            return;
        }

        if (sig == _lastExecSig && !_lastAttemptCountedFailure)
        {
            _consecutiveFailures++;
            if (_consecutiveFailures >= 5)
            {
                TripCircuitBreaker(
                    $"自动运行已暂停：同一操作连续 5 次未生效（{_plannedLabel}），请手动处理",
                    $"Auto-play paused: action did not advance after 5 retries ({_plannedLabel})");
                return;
            }
        }

        _lastExecSig = sig;
        _lastExecMs = nowMs;
        _lastExecScanGen = loop.ScanGeneration;
        _failedBeforeExec = Assist.Failed;
        _cancelledBeforeExec = Assist.Cancelled;
        _awaitingExecOutcome = true;
        _lastAttemptCountedFailure = false;
        _pendingSig = 0;
        _lastHumanMouseMoveMs = -10000;
        _lastClearedHoverControl = null;
        Log.Info($"autoplay click: {d.Kind}{(isAuto ? "/auto" : "")} -> {_plannedLabel}");
        loop.DispatchAiAction(d, targetRow, loop.DecisionHash);
        loop.RequestImmediateScan();
    }

    private void UpdateHoverHygiene(double nowMs)
    {
        try
        {
            NGame? game = NGame.Instance;
            Viewport? vp = game != null && GodotObject.IsInstanceValid(game) ? game.GetViewport() : null;
            if (vp == null)
            {
                return;
            }
            bool focused = DisplayServer.WindowIsFocused();
            Vector2 pos = vp.GetMousePosition();
            if (!_hasMousePos)
            {
                _hasMousePos = true;
                _lastMousePos = pos;
            }
            else if (focused && pos.DistanceSquaredTo(_lastMousePos) > 4f)
            {
                _lastMousePos = pos;
                _lastHumanMouseMoveMs = nowMs;
                _lastClearedHoverControl = null;
                return;
            }
            if (!focused || (nowMs - _lastHumanMouseMoveMs) >= HoverClearMs)
            {
                _lastClearedHoverControl = Assist.DismissStuckHoverTips(
                    releaseFocus: true,
                    unhoverParkedControl: true,
                    previouslyCleared: _lastClearedHoverControl);
            }
        }
        catch
        {
            // Non-fatal UI hygiene; never interrupt auto-play loop.
        }
    }

    private static bool IsRowBanned(JsonArray actions, int row)
    {
        for (int i = 0; i < actions.Count; i++)
        {
            if (actions[i] is JsonObject obj
                && obj["row"] is JsonValue rv
                && rv.TryGetValue(out int r)
                && r == row)
            {
                return obj["banned"]?.GetValue<bool>() == true;
            }
        }
        return false;
    }

    private int ComputeDelayMs(Decision d, int row, ScanResult scan)
    {
        LegalAction a = d.Actions[row];
        if (d.Kind == DecisionKind.Map && a.Verb == Verb.Travel)
        {
            return MapMs;
        }
        if (scan.State == ScanState.Auto || (scan.AutoIndex >= 0 && row == scan.AutoIndex))
        {
            return scan.UiOnly ? Math.Max(220, AutoProceedMs * 2 / 3) : AutoProceedMs;
        }
        if (d.Kind == DecisionKind.Combat)
        {
            return a.Verb == Verb.EndTurn ? CombatEndTurnMs : CombatCardMs;
        }
        if (d.Kind == DecisionKind.CardSelect)
        {
            return CardSelectMs;
        }
        return MacroMs;
    }

    private static bool TryGetActiveShop(out NMerchantInventory? inv, out NMerchantButton? button)
    {
        NMerchantRoom? room = NRun.Instance?.MerchantRoom;
        if (room != null && GodotObject.IsInstanceValid(room))
        {
            inv = room.Inventory;
            button = room.MerchantButton;
            return inv != null && GodotObject.IsInstanceValid(inv);
        }
        NFakeMerchant? fake = NRun.Instance?.EventRoom?.CustomEventNode as NFakeMerchant;
        if (fake != null && GodotObject.IsInstanceValid(fake))
        {
            inv = fake.Inventory;
            button = fake.MerchantButton;
            return inv != null && GodotObject.IsInstanceValid(inv);
        }
        inv = null;
        button = null;
        return false;
    }

    private bool NeedsShopInventoryOpen(Verb verb)
    {
        if (verb is Verb.UsePotion or Verb.DiscardPotion)
        {
            return false;
        }
        if (!TryGetActiveShop(out NMerchantInventory? inv, out NMerchantButton? btn) || inv == null)
        {
            return false;
        }
        if (inv.IsOpen)
        {
            _openedShopInventory = inv;
            return false;
        }
        if (verb != Verb.ChooseOption && ReferenceEquals(_openedShopInventory, inv))
        {
            return false;
        }
        return btn != null && GodotObject.IsInstanceValid(btn) && btn.IsEnabled && btn.IsVisibleInTree();
    }

    private bool TryOpenShopInventoryFor(Verb verb)
    {
        if (verb is Verb.UsePotion or Verb.DiscardPotion)
        {
            return false;
        }
        if (!TryGetActiveShop(out NMerchantInventory? inv, out NMerchantButton? btn) || inv == null)
        {
            return false;
        }
        if (inv.IsOpen)
        {
            _openedShopInventory = inv;
            return false;
        }
        if (verb != Verb.ChooseOption && ReferenceEquals(_openedShopInventory, inv))
        {
            return false;
        }
        if (btn == null || !GodotObject.IsInstanceValid(btn) || !btn.IsEnabled || !btn.IsVisibleInTree())
        {
            return false;
        }
        btn.ForceClick();
        Assist.DismissStuckHoverTips(releaseFocus: true);
        _openedShopInventory = inv;
        return true;
    }

    private static async Task<bool> WaitUntil(Func<bool> cond, double timeoutSeconds)
    {
        double deadline = Time.GetTicksMsec() / 1000.0 + timeoutSeconds;
        while (!cond())
        {
            if (Time.GetTicksMsec() / 1000.0 > deadline)
            {
                return false;
            }
            await Assist.Frames(2);
        }
        return true;
    }

    private async Task WaitMsResponsive(int totalMs)
    {
        if (totalMs <= 0)
        {
            return;
        }
        double endTick = (double)Time.GetTicksMsec() + totalMs;
        while (Enabled && (double)Time.GetTicksMsec() < endTick)
        {
            await Assist.Frames(3);
        }
    }

    private void RecordMenuFailure()
    {
        _menuFailCount++;
        if (_menuFailCount >= 3)
        {
            TripCircuitBreaker(
                "自动开局已暂停：主菜单连续 3 次启动失败（请检查未揭晓的时间线纪元或存档状态）",
                "Auto-start paused: 3 consecutive main menu launch failures (check Timeline epochs or save state)");
        }
        else
        {
            _menuBackoffUntilMs = _lastTickMs + 5000.0 * _menuFailCount;
        }
    }

    private async Task HandleGameOverAndRestartAsync()
    {
        try
        {
            _openedShopInventory = null;
            NGameOverScreen? go = null;
            await WaitUntil(() => (go = NOverlayStack.Instance?.Peek() as NGameOverScreen) != null || !RunManager.Instance.IsInProgress, 20);
            if (!Enabled || !AutoRestart)
            {
                return;
            }
            if (go != null && GodotObject.IsInstanceValid(go))
            {
                NGameOverContinueButton? cont = go._continueButton ?? Assist.FindAll<NGameOverContinueButton>(go).FirstOrDefault();
                if (cont != null && await WaitUntil(() => !GodotObject.IsInstanceValid(go) || (GodotObject.IsInstanceValid(cont) && cont.IsEnabled && cont.IsVisibleInTree()), 20))
                {
                    if (!Enabled || !AutoRestart) return;
                    if (GodotObject.IsInstanceValid(go) && GodotObject.IsInstanceValid(cont) && cont.IsEnabled && cont.IsVisibleInTree())
                    {
                        cont.ForceClick();
                    }
                }

                // Wait for either Daily mode's LeaderboardButton or the MainMenuButton to become ready.
                NGameOverContinueButton? lbBtn = null;
                NReturnToMainMenuButton? mmBtn = null;
                await WaitUntil(() =>
                {
                    if (!GodotObject.IsInstanceValid(go)) return true;
                    lbBtn = go._leaderboardButton;
                    mmBtn = go._mainMenuButton ?? Assist.FindAll<NReturnToMainMenuButton>(go).FirstOrDefault();
                    bool lbReady = lbBtn != null && GodotObject.IsInstanceValid(lbBtn) && lbBtn.Visible && lbBtn.IsEnabled;
                    bool mmReady = mmBtn != null && GodotObject.IsInstanceValid(mmBtn) && mmBtn.Visible && mmBtn.IsEnabled;
                    return lbReady || mmReady;
                }, 35);
                if (!Enabled || !AutoRestart)
                {
                    return;
                }
                if (GodotObject.IsInstanceValid(go) && lbBtn != null && GodotObject.IsInstanceValid(lbBtn) && lbBtn.Visible && lbBtn.IsEnabled)
                {
                    lbBtn.ForceClick();
                    await WaitUntil(() =>
                    {
                        if (!GodotObject.IsInstanceValid(go)) return true;
                        mmBtn = go._mainMenuButton ?? Assist.FindAll<NReturnToMainMenuButton>(go).FirstOrDefault();
                        return mmBtn != null && GodotObject.IsInstanceValid(mmBtn) && mmBtn.Visible && mmBtn.IsEnabled;
                    }, 20);
                    if (!Enabled || !AutoRestart)
                    {
                        return;
                    }
                }
                await WaitMsResponsive(GameOverMs);
                if (!Enabled || !AutoRestart)
                {
                    return;
                }
                if (GodotObject.IsInstanceValid(go) && mmBtn != null && GodotObject.IsInstanceValid(mmBtn) && mmBtn.IsEnabled && mmBtn.IsVisibleInTree())
                {
                    mmBtn.ForceClick();
                }
            }

            await WaitUntil(() => !RunManager.Instance.IsInProgress, 30);
            await Assist.Frames(25);
            if (!Enabled || !AutoRestart)
            {
                return;
            }
            NMainMenu? mm = NGame.Instance?.MainMenu;
            if ((mm == null || !GodotObject.IsInstanceValid(mm) || !mm.IsVisibleInTree()) && NGame.Instance != null && GodotObject.IsInstanceValid(NGame.Instance))
            {
                await NGame.Instance.ReturnToMainMenu();
            }
            if (!await WaitUntil(() => NGame.Instance?.MainMenu is NMainMenu m && GodotObject.IsInstanceValid(m) && m.IsVisibleInTree(), 30))
            {
                Log.Warn("autoplay: timed out waiting for main menu after game over");
                return;
            }
            await Assist.Frames(20);
            if (!Enabled || !AutoRestart)
            {
                return;
            }
            mm = NGame.Instance?.MainMenu;
            if (mm != null && GodotObject.IsInstanceValid(mm) && (mm.SubmenuStack?.SubmenusOpen ?? false))
            {
                // E.g. NTimelineScreen opened for discovered epochs; never hijack player submenus.
                Log.Info("autoplay: main menu submenu is open after game over (e.g. Timeline); skipping auto-launch");
                return;
            }
            if (!await LaunchSoloRunOnMenuAsync() && Enabled && AutoRestart)
            {
                RecordMenuFailure();
            }
        }
        catch (Exception e)
        {
            Log.Error("autoplay post-run restart failed: " + e);
            if (Enabled && AutoRestart)
            {
                RecordMenuFailure();
            }
        }
        finally
        {
            _restarting = false;
        }
    }

    private async Task StartFromMainMenuAsync()
    {
        try
        {
            if (Enabled && AutoRestart)
            {
                bool started = await LaunchSoloRunOnMenuAsync();
                if (!started && Enabled && AutoRestart)
                {
                    RecordMenuFailure();
                }
            }
        }
        catch (Exception e)
        {
            Log.Error("autoplay menu start failed: " + e);
            if (Enabled && AutoRestart)
            {
                RecordMenuFailure();
            }
        }
        finally
        {
            _restarting = false;
        }
    }

    private async Task<bool> LaunchSoloRunOnMenuAsync()
    {
        NMainMenu? mm = NGame.Instance?.MainMenu;
        if (mm == null || !GodotObject.IsInstanceValid(mm) || !mm.IsVisibleInTree())
        {
            return false;
        }
        if ((mm.SubmenuStack?.SubmenusOpen ?? false) || NModalContainer.Instance?.OpenModal != null)
        {
            return false;
        }

        // Safe save protection: if an existing saved run is present, resume it instead of abandoning it.
        NButton? contBtn = mm.GetNodeOrNull<NButton>("MainMenuTextButtons/ContinueButton");
        if (contBtn != null && GodotObject.IsInstanceValid(contBtn) && contBtn.Visible && contBtn.IsEnabled)
        {
            Log.Info("autoplay: resuming existing saved run via ContinueButton");
            contBtn.ForceClick();
            bool resumed = await WaitUntil(() =>
                (RunManager.Instance.IsInProgress && RunManager.Instance.DebugOnlyGetState()?.CurrentRoom != null && !RunManager.Instance.IsChangingRooms)
                || NModalContainer.Instance?.OpenModal != null, 45);
            await Assist.Frames(10);
            if (resumed && RunManager.Instance.IsInProgress)
            {
                _menuFailCount = 0;
                return true;
            }
            Log.Warn("autoplay: ContinueButton failed to resume saved run");
            return false;
        }

        NButton? spBtn = mm.GetNodeOrNull<NButton>("MainMenuTextButtons/SingleplayerButton");
        if (spBtn == null || !GodotObject.IsInstanceValid(spBtn) || !spBtn.Visible || !spBtn.IsEnabled)
        {
            Log.Warn("autoplay: SingleplayerButton not available or disabled on main menu (unrevealed epochs / locked state)");
            return false;
        }
        string? targetChar = string.Equals(Character, "AUTO", StringComparison.OrdinalIgnoreCase)
            ? (!string.IsNullOrEmpty(_lastRunCharacter) ? _lastRunCharacter : null)
            : Character;
        int targetAscCfg = Ascension < 0 ? _lastRunAscension : Ascension;
        bool wantDread = string.Equals(RestartGameMode, "DREAD", StringComparison.OrdinalIgnoreCase)
            || (string.Equals(RestartGameMode, "AUTO", StringComparison.OrdinalIgnoreCase) && _lastRunGameMode == GameMode.Dread);

        Log.Info($"autoplay: starting new solo run (mode={(wantDread ? "Dread" : "Standard")} char={targetChar ?? "KEEP_CURRENT"} asc={(wantDread ? "A10(Dread)" : (targetAscCfg >= 0 ? "A" + targetAscCfg : "KEEP_CURRENT"))} rotating={_lastRunRotatingDread})");
        spBtn.ForceClick();

        NCharacterSelectScreen? charSel = null;
        NSingleplayerSubmenu? spSubmenu = null;
        NButton? standard = null;
        bool opened = await WaitUntil(() =>
        {
            if (!GodotObject.IsInstanceValid(mm)) return true;
            charSel = FindCharacterSelectScreen(mm);
            spSubmenu = FindSingleplayerSubmenu(mm);
            standard = spSubmenu?._standardButton
                ?? spSubmenu?.GetNodeOrNull<NButton>("%StandardButton")
                ?? mm.GetNodeOrNull<Control>("Submenus/SingleplayerSubmenu")?.GetNodeOrNull<NButton>("%StandardButton");
            return (charSel != null && GodotObject.IsInstanceValid(charSel) && charSel.Visible)
                || (standard != null && GodotObject.IsInstanceValid(standard) && standard.Visible);
        }, 15);
        if (!opened || !Enabled || !AutoRestart || !GodotObject.IsInstanceValid(mm))
        {
            return false;
        }
        bool charSelVisible = charSel != null && GodotObject.IsInstanceValid(charSel) && charSel.Visible;
        if (!charSelVisible)
        {
            if (wantDread)
            {
                NButton? dreadBtn = spSubmenu?._dreadButton
                    ?? spSubmenu?.GetNodeOrNull<NButton>("%DreadButton")
                    ?? mm.GetNodeOrNull<Control>("Submenus/SingleplayerSubmenu")?.GetNodeOrNull<NButton>("%DreadButton");
                if (dreadBtn != null && GodotObject.IsInstanceValid(dreadBtn) && dreadBtn.Visible && dreadBtn.IsEnabled)
                {
                    dreadBtn.ForceClick();
                    NDreadScreen? dreadScreen = null;
                    bool dreadOpened = await WaitUntil(() =>
                    {
                        if (!GodotObject.IsInstanceValid(mm)) return true;
                        dreadScreen = FindDreadScreen(mm);
                        return dreadScreen != null && GodotObject.IsInstanceValid(dreadScreen) && dreadScreen.Visible;
                    }, 15);
                    if (!dreadOpened || !Enabled || !AutoRestart || dreadScreen == null || !GodotObject.IsInstanceValid(dreadScreen))
                    {
                        return false;
                    }
                    return await LaunchDreadRunScreenAsync(dreadScreen, targetChar);
                }
                Log.Warn("autoplay: Dread mode is locked or unavailable on SingleplayerSubmenu; falling back to Standard mode");
            }
            if (standard != null && GodotObject.IsInstanceValid(standard))
            {
                standard.ForceClick();
                if (!await WaitUntil(() => !GodotObject.IsInstanceValid(mm) || (FindCharacterSelectScreen(mm)?.Visible ?? false), 15))
                {
                    return false;
                }
            }
        }
        if (!GodotObject.IsInstanceValid(mm))
        {
            return false;
        }

        NCharacterSelectScreen? screen = FindCharacterSelectScreen(mm);
        if (screen == null || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }

        // Wait for any pending character unlock animation on CharacterSelectScreen to finish.
        await WaitUntil(() =>
            !Enabled || !AutoRestart || !GodotObject.IsInstanceValid(screen)
            || SaveManager.Instance?.Progress?.PendingCharacterUnlock == ModelId.none, 15);
        if (!Enabled || !AutoRestart || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }

        await Assist.Frames(6);
        if (!GodotObject.IsInstanceValid(screen))
        {
            return false;
        }
        // Dismiss NAscensionSingleplayerFtue if it appeared after an unlock.
        if (NModalContainer.Instance?.OpenModal is NFtue)
        {
            await WaitUntil(() => !Enabled || !AutoRestart || NModalContainer.Instance?.OpenModal is not NFtue || Assist.TryDismissFtueModal(), 5);
            await Assist.Frames(4);
        }
        if (!Enabled || !AutoRestart || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }

        Node? container = screen.GetNodeOrNull("CharSelectButtons/ButtonContainer");
        if (container != null && GodotObject.IsInstanceValid(container) && !string.IsNullOrEmpty(targetChar))
        {
            NCharacterSelectButton? btn = Assist.FindAll<NCharacterSelectButton>(container)
                .FirstOrDefault(b => GodotObject.IsInstanceValid(b) && b.Character != null && string.Equals(b.Character.Id.Entry, targetChar, StringComparison.OrdinalIgnoreCase));
            if (btn != null && !btn.IsLocked && btn.Visible)
            {
                btn.Select();
            }
            else
            {
                Log.Warn($"autoplay: target character '{targetChar}' is locked or unavailable; keeping current unlocked character");
            }
        }
        await Assist.Frames(8);
        if (!GodotObject.IsInstanceValid(screen))
        {
            return false;
        }
        if (screen.Lobby != null && targetAscCfg >= 0)
        {
            int targetAsc = Math.Clamp(targetAscCfg, 0, Math.Max(0, screen.Lobby.MaxAscension));
            if (screen.Lobby.Ascension != targetAsc)
            {
                screen.Lobby.SyncAscensionChange(targetAsc);
            }
        }
        await Assist.Frames(5);
        if (!Enabled || !AutoRestart || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }
        NButton? confirm = screen.GetNodeOrNull<NButton>("ConfirmButton");
        if (confirm != null && GodotObject.IsInstanceValid(confirm)
            && await WaitUntil(() => !GodotObject.IsInstanceValid(confirm) || (confirm.IsEnabled && confirm.IsVisibleInTree()), 10))
        {
            if (!Enabled || !AutoRestart || !GodotObject.IsInstanceValid(confirm) || !confirm.IsEnabled)
            {
                return false;
            }
            confirm.ForceClick();
            // Embark may open NAcceptTutorialsFtue (first run) or NAscensionSingleplayerFtue; dismiss cleanly via UI button.
            await WaitUntil(() =>
            {
                if (NModalContainer.Instance?.OpenModal is NFtue)
                {
                    Assist.TryDismissFtueModal();
                }
                return RunManager.Instance.IsInProgress
                    && RunManager.Instance.DebugOnlyGetState()?.CurrentRoom != null
                    && !RunManager.Instance.IsChangingRooms;
            }, 45);
            await Assist.Frames(10);
            if (RunManager.Instance.IsInProgress)
            {
                _menuFailCount = 0;
                return true;
            }
        }
        return false;
    }

    private static NSingleplayerSubmenu? FindSingleplayerSubmenu(NMainMenu mm)
    {
        if (mm.SubmenuStack?.Peek() is NSingleplayerSubmenu top && GodotObject.IsInstanceValid(top))
        {
            return top;
        }
        NSingleplayerSubmenu? direct = mm.GetNodeOrNull<NSingleplayerSubmenu>("Submenus/SingleplayerSubmenu");
        if (direct != null && GodotObject.IsInstanceValid(direct))
        {
            return direct;
        }
        return Assist.FindAll<NSingleplayerSubmenu>(mm).FirstOrDefault(s => GodotObject.IsInstanceValid(s) && s.Visible);
    }

    private static NCharacterSelectScreen? FindCharacterSelectScreen(NMainMenu mm)
    {
        if (mm.SubmenuStack?.Peek() is NCharacterSelectScreen top && GodotObject.IsInstanceValid(top))
        {
            return top;
        }
        NCharacterSelectScreen? direct = mm.GetNodeOrNull<NCharacterSelectScreen>("Submenus/CharacterSelectScreen");
        if (direct != null && GodotObject.IsInstanceValid(direct))
        {
            return direct;
        }
        return Assist.FindAll<NCharacterSelectScreen>(mm).FirstOrDefault(s => GodotObject.IsInstanceValid(s) && s.Visible);
    }

    private static NDreadScreen? FindDreadScreen(NMainMenu mm)
    {
        if (mm.SubmenuStack?.Peek() is NDreadScreen top && GodotObject.IsInstanceValid(top))
        {
            return top;
        }
        NDreadScreen? direct = mm.GetNodeOrNull<NDreadScreen>("Submenus/DreadScreen");
        if (direct != null && GodotObject.IsInstanceValid(direct))
        {
            return direct;
        }
        Node? submenus = mm.GetNodeOrNull("Submenus");
        if (submenus != null && GodotObject.IsInstanceValid(submenus))
        {
            NDreadScreen? child = Assist.FindAll<NDreadScreen>(submenus).FirstOrDefault(s => GodotObject.IsInstanceValid(s) && s.Visible);
            if (child != null)
            {
                return child;
            }
        }
        return Assist.FindAll<NDreadScreen>(mm).FirstOrDefault(s => GodotObject.IsInstanceValid(s) && s.Visible);
    }

    private async Task<bool> DismissDreadDisclaimerIfPresentAsync(NDreadScreen screen)
    {
        NDreadInfoDisclaimer? disc = Assist.FindAll<NDreadInfoDisclaimer>(screen)
            .FirstOrDefault(d => GodotObject.IsInstanceValid(d) && !d.IsQueuedForDeletion());
        if (disc == null)
        {
            return false;
        }
        NButton? okBtn = disc._confirmButton
            ?? disc.GetNodeOrNull<NButton>("%ConfirmButton")
            ?? Assist.FindAll<NDreadDisclaimerConfirmButton>(disc).FirstOrDefault(GodotObject.IsInstanceValid);
        if (okBtn != null && GodotObject.IsInstanceValid(okBtn))
        {
            await WaitUntil(() => !Enabled || !AutoRestart || !GodotObject.IsInstanceValid(disc) || !GodotObject.IsInstanceValid(okBtn) || okBtn.IsEnabled, 5);
            if (!Enabled || !AutoRestart)
            {
                return false;
            }
            if (GodotObject.IsInstanceValid(disc) && GodotObject.IsInstanceValid(okBtn) && okBtn.IsEnabled)
            {
                Log.Info("autoplay: dismissing NDreadInfoDisclaimer");
                okBtn.ForceClick();
                await WaitUntil(() => !GodotObject.IsInstanceValid(disc) || !disc.IsInsideTree() || disc.IsQueuedForDeletion(), 5);
                await Assist.Frames(4);
                return true;
            }
        }
        return false;
    }

    private async Task<bool> LaunchDreadRunScreenAsync(NDreadScreen screen, string? targetChar)
    {
        // Wait for any pending character unlock animation to finish.
        await WaitUntil(() =>
            !Enabled || !AutoRestart || !GodotObject.IsInstanceValid(screen)
            || SaveManager.Instance?.Progress?.PendingCharacterUnlock == ModelId.none, 15);
        if (!Enabled || !AutoRestart || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }

        await Assist.Frames(6);
        if (!GodotObject.IsInstanceValid(screen))
        {
            return false;
        }

        await DismissDreadDisclaimerIfPresentAsync(screen);
        if (!Enabled || !AutoRestart || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }
        if (NModalContainer.Instance?.OpenModal is NFtue)
        {
            await WaitUntil(() => !Enabled || !AutoRestart || NModalContainer.Instance?.OpenModal is not NFtue || Assist.TryDismissFtueModal(), 5);
            await Assist.Frames(4);
        }
        if (!Enabled || !AutoRestart || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }

        // Wait for any Dread win-streak / chain-break animation to complete (which disables buttons while running).
        await WaitUntil(() =>
            !Enabled || !AutoRestart || !GodotObject.IsInstanceValid(screen)
            || (!screen._doingChainAnimation && screen._lobby != null), 15);
        if (!Enabled || !AutoRestart || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }
        await Assist.Frames(6);
        if (!GodotObject.IsInstanceValid(screen))
        {
            return false;
        }

        // Dismiss a delayed disclaimer if it appeared while waiting.
        await DismissDreadDisclaimerIfPresentAsync(screen);
        if (!Enabled || !AutoRestart || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }

        NCharacterSelectButton? rotBtn = screen._rotatingCharacterButton;
        NDreadBeginRotationTickbox? tickbox = screen._startRotationTickbox ?? screen.GetNodeOrNull<NDreadBeginRotationTickbox>("%RotatingTickbox");
        Control? container = screen._charButtonContainer ?? screen.GetNodeOrNull<Control>("%ButtonContainer");
        var charButtons = (container != null && GodotObject.IsInstanceValid(container)
                ? Assist.FindAll<NCharacterSelectButton>(container)
                : screen._charSelectButtons)
            .Where(b => b != null && GodotObject.IsInstanceValid(b) && !ReferenceEquals(b, rotBtn) && b.Character != null && b.Character is not RotatingCharacter)
            .ToList();

        bool wantRotating = string.Equals(Character, "AUTO", StringComparison.OrdinalIgnoreCase) && _lastRunRotatingDread;
        if (wantRotating)
        {
            if (rotBtn != null && GodotObject.IsInstanceValid(rotBtn) && rotBtn.Visible && !rotBtn.IsLocked)
            {
                if (!rotBtn.IsSelected)
                {
                    rotBtn.Select();
                }
            }
            else
            {
                if (screen._selectedButton == null || !GodotObject.IsInstanceValid(screen._selectedButton) || screen._selectedButton.IsLocked)
                {
                    NCharacterSelectButton? pick = (!string.IsNullOrEmpty(targetChar)
                            ? charButtons.FirstOrDefault(b => !b.IsLocked && b.Visible && string.Equals(b.Character!.Id.Entry, targetChar, StringComparison.OrdinalIgnoreCase))
                            : null)
                        ?? charButtons.FirstOrDefault(b => !b.IsLocked && b.Visible);
                    pick?.Select();
                }
                await Assist.Frames(4);
                if (!GodotObject.IsInstanceValid(screen))
                {
                    return false;
                }
                if (tickbox != null && GodotObject.IsInstanceValid(tickbox) && tickbox.Visible && tickbox.IsEnabled && !tickbox.IsTicked)
                {
                    tickbox.ForceClick();
                }
            }
        }
        else
        {
            NCharacterSelectButton? picked = null;
            if (!string.IsNullOrEmpty(targetChar))
            {
                picked = charButtons.FirstOrDefault(b => string.Equals(b.Character!.Id.Entry, targetChar, StringComparison.OrdinalIgnoreCase));
                if (picked != null && !picked.IsLocked && picked.Visible)
                {
                    picked.Select();
                }
                else
                {
                    Log.Warn($"autoplay: Dread target character '{targetChar}' is locked or unavailable; keeping current unlocked character");
                    picked = null;
                }
            }
            if (picked == null
                && (screen._selectedButton == null
                    || !GodotObject.IsInstanceValid(screen._selectedButton)
                    || ReferenceEquals(screen._selectedButton, rotBtn)
                    || screen._selectedButton.Character is RotatingCharacter
                    || screen._selectedButton.IsLocked))
            {
                charButtons.FirstOrDefault(b => !b.IsLocked && b.Visible)?.Select();
            }
            await Assist.Frames(4);
            if (!GodotObject.IsInstanceValid(screen))
            {
                return false;
            }
            if (tickbox != null && GodotObject.IsInstanceValid(tickbox) && tickbox.Visible && tickbox.IsEnabled && tickbox.IsTicked)
            {
                tickbox.ForceClick();
            }
        }

        await Assist.Frames(6);
        if (!Enabled || !AutoRestart || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }

        // Dread mode is fixed at Ascension 10 — never call SyncAscensionChange on NDreadScreen.
        NButton? confirm = screen._embarkButton ?? screen.GetNodeOrNull<NButton>("%ConfirmButton");
        if (confirm != null && GodotObject.IsInstanceValid(confirm)
            && await WaitUntil(() =>
            {
                if (!GodotObject.IsInstanceValid(screen) || !GodotObject.IsInstanceValid(confirm)) return true;
                return !screen._doingChainAnimation && confirm.IsEnabled && confirm.IsVisibleInTree();
            }, 15))
        {
            if (!Enabled || !AutoRestart || !GodotObject.IsInstanceValid(confirm) || !confirm.IsEnabled)
            {
                return false;
            }
            confirm.ForceClick();
            await WaitUntil(() =>
            {
                if (NModalContainer.Instance?.OpenModal is NFtue)
                {
                    Assist.TryDismissFtueModal();
                }
                return RunManager.Instance.IsInProgress
                    && RunManager.Instance.DebugOnlyGetState()?.CurrentRoom != null
                    && !RunManager.Instance.IsChangingRooms;
            }, 45);
            await Assist.Frames(10);
            if (RunManager.Instance.IsInProgress)
            {
                _menuFailCount = 0;
                return true;
            }
        }
        return false;
    }
}

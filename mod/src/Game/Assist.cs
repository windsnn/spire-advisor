using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Godot;
using MegaCrit.Sts2.Core.Combat;
using MegaCrit.Sts2.Core.Entities.Cards;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.Helpers;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Models.Potions;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.Cards;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Combat;
using MegaCrit.Sts2.Core.Nodes.Events;
using MegaCrit.Sts2.Core.Nodes.Events.Custom;
using MegaCrit.Sts2.Core.Nodes.Events.Custom.CrystalSphere;
using MegaCrit.Sts2.Core.Nodes.Ftue;
using MegaCrit.Sts2.Core.Nodes.GodotExtensions;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Rewards;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Nodes.Screens.Map;
using MegaCrit.Sts2.Core.Nodes.Screens.Overlays;
using MegaCrit.Sts2.Core.Nodes.Screens.Shops;
using MegaCrit.Sts2.Core.Nodes.RestSite;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Decisions;
using SpireHost.Driver;

namespace SpireAdvisor.Game;

/// <summary>
/// The opt-in assist (assist_click_enabled + assist key; and the isolated test driver): performs ONE recommended action
/// the way a player does it, through the same UI nodes and entry points the game's own input handlers use (button
/// ForceClick, card holder Pressed signals, TryManualPlay / EnqueueManualUse as NCardPlay / NPotionHolder call them).
/// The game validates everything itself; nothing is set directly.
/// </summary>
public static class Assist
{
    public static bool Running { get; private set; }
    public static bool IsDispatchingInput { get; private set; }

    public static long Applied, Failed, Cancelled;

    private static CancellationTokenSource? _pendingCts;
    private static long _generation;
    private static bool _dispatchedCurrent;

    /// <summary>
    /// Cancels any in-flight async UI assist task before it injects an action (e.g. on reconnect, model switch,
    /// protocol reset, or when the player preempts the decision state).
    /// </summary>
    public static void CancelPending(bool includeDispatched = false)
    {
        if (!includeDispatched && _dispatchedCurrent)
        {
            return;
        }
        _generation++;
        _dispatchedCurrent = false;
        Running = false;
        CancellationTokenSource? cts = _pendingCts;
        _pendingCts = null;
        if (cts != null)
        {
            try { cts.Cancel(); } catch { }
            try { cts.Dispose(); } catch { }
        }
    }

    public static void Apply(Decision d, int index) => Apply(d, index, null);

    public static void Apply(Decision d, int index, Action? onDispatch)
    {
        if (Running)
        {
            return;
        }
        LegalAction a = d.Actions[index];
        string label = Labels.Of(d, index);
        CancelPending(includeDispatched: true);
        CancellationTokenSource cts = new CancellationTokenSource();
        _pendingCts = cts;
        _dispatchedCurrent = false;
        long gen = _generation;
        Running = true;
        _ = Run(d.Kind, a, d.Context, label, gen, cts.Token, onDispatch);
    }

    private static async Task Run(DecisionKind kind, LegalAction a, object? context, string label, long gen, CancellationToken ct, Action? onDispatch)
    {
        try
        {
            bool ok = await Perform(kind, a, context, ct, onDispatch);
            if (ct.IsCancellationRequested)
            {
                Cancelled++;
            }
            else if (ok)
            {
                Applied++;
            }
            else
            {
                Failed++;
                Log.Warn($"assist: could not perform {kind} {a.Verb} '{label}'");
            }
        }
        catch (OperationCanceledException)
        {
            Cancelled++;
        }
        catch (Exception e)
        {
            if (ct.IsCancellationRequested)
            {
                Cancelled++;
            }
            else
            {
                Failed++;
                Log.Error($"assist: {kind} {a.Verb} '{label}' threw {e}");
            }
        }
        finally
        {
            IsDispatchingInput = false;
            if (gen == _generation)
            {
                Running = false;
                if (_pendingCts != null && _pendingCts.Token == ct)
                {
                    try { _pendingCts.Dispose(); } catch { }
                    _pendingCts = null;
                }
            }
            DismissStuckHoverTips(releaseFocus: true);
            // Also clear one frame later in case ForceClick/transition spawned a focused tooltip on the next frame.
            if (NGame.Instance != null && GodotObject.IsInstanceValid(NGame.Instance))
            {
                Callable.From(() => DismissStuckHoverTips(releaseFocus: true)).CallDeferred();
            }
        }
    }

    private static void Dispatch(CancellationToken ct, Action? onDispatch, Action invoke)
    {
        ct.ThrowIfCancellationRequested();
        _dispatchedCurrent = true;
        IsDispatchingInput = true;
        try
        {
            onDispatch?.Invoke();
            invoke();
        }
        finally
        {
            IsDispatchingInput = false;
        }
    }

    private static T Dispatch<T>(CancellationToken ct, Action? onDispatch, Func<T> invoke)
    {
        ct.ThrowIfCancellationRequested();
        _dispatchedCurrent = true;
        IsDispatchingInput = true;
        try
        {
            onDispatch?.Invoke();
            return invoke();
        }
        finally
        {
            IsDispatchingInput = false;
        }
    }

    /// <summary>
    /// Clears lingering hover explanation tooltips (NHoverTipSet) and stale Godot UI focus caused by
    /// programmatic clicks or a stationary mouse parked over an icon/card/relic/button during auto-play.
    /// Never moves the user's OS cursor.
    /// </summary>
    public static Control? DismissStuckHoverTips(bool releaseFocus = true, bool unhoverParkedControl = false, Control? previouslyCleared = null)
    {
        Control? cleared = previouslyCleared;
        try
        {
            Viewport? vp = NGame.Instance?.GetViewport();
            if (vp != null)
            {
                if (releaseFocus && vp.GuiGetFocusOwner() != null)
                {
                    vp.GuiReleaseFocus();
                }
                if (unhoverParkedControl)
                {
                    Control? hovered = vp.GuiGetHoveredControl();
                    if (hovered != null && GodotObject.IsInstanceValid(hovered) && !ReferenceEquals(hovered, previouslyCleared))
                    {
                        // Walk up briefly to unhover the interactive control itself (e.g. NRelic / NMapPoint / NButton)
                        Node? cur = hovered;
                        for (int depth = 0; depth < 4 && cur is Control ctrl && GodotObject.IsInstanceValid(ctrl); depth++)
                        {
                            ctrl.EmitSignal(Control.SignalName.MouseExited);
                            if (ctrl is NClickableControl || ctrl is NCardHolder)
                            {
                                break;
                            }
                            cur = ctrl.GetParent();
                        }
                        cleared = hovered;
                    }
                    else if (hovered == null)
                    {
                        cleared = null;
                    }
                }
            }
            Node? tipContainer = NGame.Instance?.HoverTipsContainer;
            if (tipContainer != null && GodotObject.IsInstanceValid(tipContainer) && tipContainer.GetChildCount() > 0)
            {
                NHoverTipSet.Clear();
            }
        }
        catch
        {
            // Non-fatal UI hygiene; never interrupt gameplay.
        }
        return cleared;
    }

    public static async Task Frames(int n, CancellationToken ct = default)
    {
        SceneTree t = (SceneTree)Engine.GetMainLoop();
        for (int i = 0; i < n; i++)
        {
            ct.ThrowIfCancellationRequested();
            await t.ToSignal(t, SceneTree.SignalName.ProcessFrame);
        }
        ct.ThrowIfCancellationRequested();
    }

    public static List<T> FindAll<T>(Node start) where T : Node
    {
        List<T> found = new List<T>();
        Rec(start, found);
        return found;
    }

    private static void Rec<T>(Node n, List<T> found) where T : Node
    {
        if (!GodotObject.IsInstanceValid(n))
        {
            return;
        }
        if (n is T t)
        {
            found.Add(t);
        }
        foreach (Node c in n.GetChildren())
        {
            Rec(c, found);
        }
    }

    internal static bool Clickable(Control? c) => c != null && GodotObject.IsInstanceValid(c) && c.IsVisibleInTree() && !c.IsQueuedForDeletion() && (c is not NClickableControl cc || cc.IsEnabled);

    /// <summary>
    /// Node name of the confirm button the Android port injects for its second-tap selection confirmation
    /// (its MobileSelectionConfirmationPatches: "mobile_selection_confirmation", on by default on mobile).
    /// </summary>
    private const string MobileSelectionConfirmName = "AndroidMobileConfirm";

    /// <summary>
    /// The Android port turns the first tap on a reward / choose-a-card holder into "pin the card, arm this button"
    /// instead of completing the pick, so a picked card has to be confirmed by a second press. Returns null on the
    /// desktop build, where the port never injects the node.
    /// </summary>
    internal static NConfirmButton? FindMobileSelectionConfirm(Node screen)
    {
        if (!GodotObject.IsInstanceValid(screen))
        {
            return null;
        }
        NConfirmButton? b = screen.GetNodeOrNull<NConfirmButton>(MobileSelectionConfirmName);
        return Clickable(b) ? b : null;
    }

    /// <summary>
    /// Second half of a mobile-confirmed pick: the port arms the button inside the same press handler, but a screen
    /// without the node (desktop, or a non-confirming screen) is left alone and costs a single lookup.
    /// </summary>
    private static async Task<bool> PressMobileSelectionConfirm(Node screen)
    {
        for (int i = 0; i < 4; i++)
        {
            if (!GodotObject.IsInstanceValid(screen))
            {
                return false;
            }
            NConfirmButton? b = screen.GetNodeOrNull<NConfirmButton>(MobileSelectionConfirmName);
            if (b == null)
            {
                return false;
            }
            if (Clickable(b))
            {
                b.ForceClick();
                return true;
            }
            // Armed but still animating in (or not yet enabled for this holder): give it a couple of frames.
            await Frames(2);
        }
        return false;
    }

    /// <summary>
    /// The holder a pick of <paramref name="instances"/> should be marked / clicked on. Shared by the assist and the
    /// highlighter so the frame is always on the card that would be clicked.
    /// <para>
    /// A merged class is ONE option made of several identical cards, and every copy is legal, but the copy that is
    /// chosen must not depend on the node tree: the game reorders children while hovering (and the deck grid
    /// virtualises off-window rows), so a "first holder in the tree" lookup makes the recommendation jump to another
    /// copy under the cursor. The copy that comes first in the candidate list (CardSelectBuilder.Raw, fixed for the
    /// whole prompt) is used instead. Hover previews are never candidates: they show the same CardModel again.
    /// </para>
    /// </summary>
    internal static NCardHolder? PickHolder(Node screen, IReadOnlyCollection<CardModel> instances, CardSelectBuilder? builder)
    {
        if (!GodotObject.IsInstanceValid(screen) || instances.Count == 0)
        {
            return null;
        }
        IReadOnlyList<CardModel>? raw = builder?.Raw;
        NCardHolder? best = null;
        int bestRank = int.MaxValue;
        foreach (NCardHolder h in FindAll<NCardHolder>(screen))
        {
            if (!GodotObject.IsInstanceValid(h) || h.IsQueuedForDeletion() || !h.IsVisibleInTree())
            {
                continue;
            }
            if (h.CardModel == null || !instances.Contains(h.CardModel) || InHoverPreview(h))
            {
                continue;
            }
            int rank = 0;
            if (raw != null)
            {
                rank = -1;
                for (int i = 0; i < raw.Count; i++)
                {
                    if (ReferenceEquals(raw[i], h.CardModel))
                    {
                        rank = i;
                        break;
                    }
                }
                if (rank < 0)
                {
                    continue;
                }
            }
            if (rank < bestRank)
            {
                bestRank = rank;
                best = h;
            }
        }
        return best;
    }

    /// <summary>A holder that lives in one of the game's hover / enlarge previews (the same card drawn a second time).</summary>
    private static bool InHoverPreview(Node n)
    {
        for (Node? p = n; p != null; p = p.GetParent())
        {
            if (p is NPreviewCardHolder or NCardPreviewContainer or NGridCardPreviewContainer or NMessyCardPreviewContainer)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Typed helper locating the confirm button on concrete card selection screens (preferring preview confirm when open).
    /// Shared by Assist (ConfirmSelection / Skip) and Highlighter so both agree on the exact target node.
    /// </summary>
    internal static NConfirmButton? FindDeckConfirmButton(Node screen, bool preferPreview)
    {
        if (!GodotObject.IsInstanceValid(screen))
        {
            return null;
        }
        NConfirmButton? preview = null;
        NConfirmButton? main = null;
        switch (screen)
        {
            case NDeckCardSelectScreen dc:
                if (dc._previewContainer != null && GodotObject.IsInstanceValid(dc._previewContainer) && dc._previewContainer.Visible)
                {
                    preview = dc._previewConfirmButton;
                }
                main = dc._confirmButton;
                break;
            case NDeckTransformSelectScreen dt:
                if (dt._previewContainer != null && GodotObject.IsInstanceValid(dt._previewContainer) && dt._previewContainer.Visible)
                {
                    preview = dt._previewConfirmButton;
                }
                main = dt._confirmButton;
                break;
            case NDeckUpgradeSelectScreen du:
                if (du._upgradeSinglePreviewContainer != null && GodotObject.IsInstanceValid(du._upgradeSinglePreviewContainer) && du._upgradeSinglePreviewContainer.Visible)
                {
                    preview = du._singlePreviewConfirmButton;
                }
                else if (du._upgradeMultiPreviewContainer != null && GodotObject.IsInstanceValid(du._upgradeMultiPreviewContainer) && du._upgradeMultiPreviewContainer.Visible)
                {
                    preview = du._multiPreviewConfirmButton;
                }
                break;
            case NDeckEnchantSelectScreen de:
                if (de._enchantSinglePreviewContainer != null && GodotObject.IsInstanceValid(de._enchantSinglePreviewContainer) && de._enchantSinglePreviewContainer.Visible)
                {
                    preview = de._singlePreviewConfirmButton;
                }
                else if (de._enchantMultiPreviewContainer != null && GodotObject.IsInstanceValid(de._enchantMultiPreviewContainer) && de._enchantMultiPreviewContainer.Visible)
                {
                    preview = de._multiPreviewConfirmButton;
                }
                main = de._confirmButton;
                break;
            case NSimpleCardSelectScreen sc:
                main = sc._confirmButton;
                break;
            case NCombatPileCardSelectScreen cp:
                main = cp._confirmButton;
                break;
            default:
                return FindAll<NConfirmButton>(screen).FirstOrDefault(Clickable);
        }
        if (preferPreview)
        {
            if (Clickable(preview))
            {
                return preview;
            }
            if (Clickable(main))
            {
                return main;
            }
        }
        else
        {
            if (Clickable(main))
            {
                return main;
            }
            if (Clickable(preview))
            {
                return preview;
            }
        }
        return null;
    }

    internal static void FindDeckCancelButtons(Node screen, out NBackButton? previewCancel, out NBackButton? closeBtn)
    {
        previewCancel = null;
        closeBtn = null;
        if (!GodotObject.IsInstanceValid(screen))
        {
            return;
        }
        switch (screen)
        {
            case NDeckCardSelectScreen dc:
                if (dc._previewContainer != null && GodotObject.IsInstanceValid(dc._previewContainer) && dc._previewContainer.Visible)
                {
                    previewCancel = dc._previewCancelButton;
                }
                closeBtn = dc._closeButton;
                break;
            case NDeckTransformSelectScreen dt:
                if (dt._previewContainer != null && GodotObject.IsInstanceValid(dt._previewContainer) && dt._previewContainer.Visible)
                {
                    previewCancel = dt._previewCancelButton;
                }
                closeBtn = dt._closeButton;
                break;
            case NDeckUpgradeSelectScreen du:
                if (du._upgradeSinglePreviewContainer != null && GodotObject.IsInstanceValid(du._upgradeSinglePreviewContainer) && du._upgradeSinglePreviewContainer.Visible)
                {
                    previewCancel = du._singlePreviewCancelButton;
                }
                else if (du._upgradeMultiPreviewContainer != null && GodotObject.IsInstanceValid(du._upgradeMultiPreviewContainer) && du._upgradeMultiPreviewContainer.Visible)
                {
                    previewCancel = du._multiPreviewCancelButton;
                }
                closeBtn = du._closeButton;
                break;
            case NDeckEnchantSelectScreen de:
                if (de._enchantSinglePreviewContainer != null && GodotObject.IsInstanceValid(de._enchantSinglePreviewContainer) && de._enchantSinglePreviewContainer.Visible)
                {
                    previewCancel = de._singlePreviewCancelButton;
                }
                else if (de._enchantMultiPreviewContainer != null && GodotObject.IsInstanceValid(de._enchantMultiPreviewContainer) && de._enchantMultiPreviewContainer.Visible)
                {
                    previewCancel = de._multiPreviewCancelButton;
                }
                closeBtn = de._closeButton;
                break;
        }
    }

    /// <summary>
    /// Dismisses an open first-time-user-experience (NFtue) tutorial modal by clicking its visible enabled
    /// confirm/next button via ForceClick() (never mutates save files directly). Called ONLY by AutoPlay when enabled.
    /// </summary>
    public static bool TryDismissFtueModal()
    {
        try
        {
            if (NModalContainer.Instance?.OpenModal is not NFtue ftue || !GodotObject.IsInstanceValid(ftue) || ftue.IsQueuedForDeletion())
            {
                return false;
            }
            NButton? btn = ftue switch
            {
                NCombatRulesFtue f => f._nextButton,
                NShuffleFtue f => f._confirmButton,
                NCannotPlayCardFtue f => f._confirmButton,
                NObtainPotionFtue f => f._confirmButton,
                NMerchantFtue f => f._confirmButton,
                NRestSiteFtue f => f._confirmButton,
                NRelicRewardFtue f => f._confirmButton,
                NCombatRewardFtue f => f._confirmButton,
                NPowerCardFtue f => f._confirmButton,
                NMapSelectFtue f => f._confirmButton,
                NCanPlayCardsFtue f => f._confirmButton,
                NAcceptTutorialsFtue f => f._verticalPopup?.YesButton,
                NAscensionSingleplayerFtue f => f.Modulate.A >= 0.5f ? f.GetNodeOrNull<NButton>("%FtueConfirmButton") : null,
                _ => ftue.GetNodeOrNull<NButton>("%FtueConfirmButton") ?? FindAll<NFtueConfirmButton>(ftue).FirstOrDefault(Clickable),
            };
            if (!Clickable(btn))
            {
                return false;
            }
            Log.Info($"autoplay: dismissing FTUE modal {ftue.GetType().Name}");
            btn!.ForceClick();
            DismissStuckHoverTips(releaseFocus: true);
            return true;
        }
        catch (Exception e)
        {
            Log.Warn("TryDismissFtueModal failed: " + e.Message);
            return false;
        }
    }

    private static async Task<bool> Perform(DecisionKind kind, LegalAction a, object? context, CancellationToken ct, Action? onDispatch)
    {
        ct.ThrowIfCancellationRequested();
        RunManager rm = RunManager.Instance;
        switch (a.Verb)
        {
            case Verb.PlayCard:
                return Dispatch(ct, onDispatch, () => a.Source.Card.TryManualPlay(a.Target.IsNone ? null : a.Target.Creature));
            case Verb.UsePotion:
            {
                Player owner = a.Source.PotionOwner;
                PotionModel? potion = a.Source.Index >= 0 && a.Source.Index < owner.PotionSlots.Count ? owner.PotionSlots[a.Source.Index] : null;
                if (potion == null)
                {
                    return false;
                }
                if (potion is FoulPotion && !CombatManager.Instance.IsInProgress)
                {
                    NMerchantRoom? room = NRun.Instance?.MerchantRoom;
                    NFakeMerchant? fake = NRun.Instance?.EventRoom?.CustomEventNode as NFakeMerchant;
                    NMerchantInventory? inv = room != null && GodotObject.IsInstanceValid(room)
                        ? room.Inventory
                        : (fake != null && GodotObject.IsInstanceValid(fake) ? fake.Inventory : null);
                    if (inv != null && GodotObject.IsInstanceValid(inv) && inv.IsOpen)
                    {
                        NBackButton? back = FindAll<NBackButton>(inv).FirstOrDefault(Clickable);
                        if (back != null)
                        {
                            back.ForceClick();
                            await Frames(10, ct);
                        }
                    }
                }
                ct.ThrowIfCancellationRequested();
                potion = a.Source.Index >= 0 && a.Source.Index < owner.PotionSlots.Count ? owner.PotionSlots[a.Source.Index] : null;
                if (potion == null)
                {
                    return false;
                }
                Creature? target = a.Target.IsNone ? a.Payload as Creature : a.Target.Creature;
                Dispatch(ct, onDispatch, () => potion.EnqueueManualUse(target));
                return true;
            }
            case Verb.DiscardPotion:
            {
                Player owner = a.Source.PotionOwner;
                Dispatch(ct, onDispatch, () => rm.ActionQueueSynchronizer.RequestEnqueue(new DiscardPotionGameAction(owner, (uint)a.Source.Index, CombatManager.Instance.IsInProgress)));
                return true;
            }
            case Verb.EndTurn:
            {
                NEndTurnButton? b = NCombatRoom.Instance?.Ui?.EndTurnButton;
                if (b == null)
                {
                    return false;
                }
                Dispatch(ct, onDispatch, () => b.CallReleaseLogic());
                return true;
            }
            case Verb.Travel:
            {
                NMapScreen? map = NMapScreen.Instance;
                MapPoint mp = a.Source.MapPoint;
                NMapPoint? node = map == null ? null : FindAll<NMapPoint>(map).FirstOrDefault(p => p.Point == mp && p.IsEnabled);
                if (node == null)
                {
                    return false;
                }
                Dispatch(ct, onDispatch, () => node.ForceClick());
                return true;
            }
        }
        switch (kind)
        {
            case DecisionKind.Reward:
                return Reward(a, ct, onDispatch);
            case DecisionKind.CardReward:
                return await CardReward(a, ct, onDispatch);
            case DecisionKind.CardSelect:
                return await CardSelect(a, (CardSelectContext)context!, ct, onDispatch);
            case DecisionKind.Event:
                return Event(a, ct, onDispatch);
            case DecisionKind.Rest:
                return Rest(a, ct, onDispatch);
            case DecisionKind.Shop:
                return await Shop(a, ct, onDispatch);
            case DecisionKind.Treasure:
                return await Treasure(a, ct, onDispatch);
            case DecisionKind.Confirm:
                return Confirm(a, ct, onDispatch);
            case DecisionKind.Bundle:
                return await Bundle(a, ct, onDispatch);
            case DecisionKind.Crystal:
                return await Crystal(a, ct, onDispatch);
        }
        return false;
    }

    private static bool Confirm(LegalAction a, CancellationToken ct, Action? onDispatch)
    {
        if (NModalContainer.Instance?.OpenModal is not NAbandonRunConfirmPopup popup || !GodotObject.IsInstanceValid(popup))
        {
            return false;
        }
        NVerticalPopup? vp = popup._verticalPopup;
        if (vp == null || !GodotObject.IsInstanceValid(vp))
        {
            return false;
        }
        NPopupYesNoButton? btn = a.Source.Index == 1 ? vp.YesButton : vp.NoButton;
        if (!Clickable(btn))
        {
            return false;
        }
        Dispatch(ct, onDispatch, () => btn!.ForceClick());
        return true;
    }

    private static bool Reward(LegalAction a, CancellationToken ct, Action? onDispatch)
    {
        if (NOverlayStack.Instance?.Peek() is not NRewardsScreen screen)
        {
            return false;
        }
        if (a.Verb == Verb.Proceed)
        {
            if (!Clickable(screen._proceedButton))
            {
                return false;
            }
            Dispatch(ct, onDispatch, () => screen._proceedButton.ForceClick());
            return true;
        }
        Reward r = a.Source.Reward;
        NRewardButton? b = FindAll<NRewardButton>(screen).FirstOrDefault(x => x.Reward == r && Clickable(x));
        if (b == null)
        {
            return false;
        }
        Dispatch(ct, onDispatch, () => b.ForceClick());
        return true;
    }

    private static async Task<bool> CardReward(LegalAction a, CancellationToken ct, Action? onDispatch)
    {
        if (NOverlayStack.Instance?.Peek() is not NCardRewardSelectionScreen screen || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }
        if (a.Verb == Verb.PickOfferCard)
        {
            NCardHolder? h = FindAll<NCardHolder>(screen._cardRow).FirstOrDefault(x => Clickable(x) && x._isClickable && x.CardModel == a.Source.Card);
            if (h == null)
            {
                return false;
            }
            Dispatch(ct, onDispatch, () => h.EmitSignal(NCardHolder.SignalName.Pressed, h));
            // Mobile: the press above only pins the card, the injected confirm button submits it.
            await PressMobileSelectionConfirm(screen);
            return true;
        }
        int k = -1;
        for (int i = 0; i < screen._extraOptions.Count; i++)
        {
            if (ReferenceEquals(screen._extraOptions[i], a.Source.CardRewardAlt))
            {
                k = i;
            }
        }
        List<NCardRewardAlternativeButton> buttons = FindAll<NCardRewardAlternativeButton>(screen._rewardAlternativesContainer).Where(b => !b.IsQueuedForDeletion()).ToList();
        if (k < 0 || k >= buttons.Count || !Clickable(buttons[k]))
        {
            return false;
        }
        Dispatch(ct, onDispatch, () => buttons[k].ForceClick());
        return true;
    }

    private static async Task<bool> CardSelect(LegalAction a, CardSelectContext sel, CancellationToken ct, Action? onDispatch)
    {
        IOverlayScreen? top = NOverlayStack.Instance?.Peek();
        NPlayerHand? hand = NPlayerHand.Instance;
        bool handMode = sel.Kind is CardSelectKind.Hand or CardSelectKind.HandDiscard or CardSelectKind.HandUpgrade;
        if (handMode && hand?.PeekButton != null && GodotObject.IsInstanceValid(hand.PeekButton) && hand.PeekButton.IsPeeking)
        {
            hand.PeekButton.SetPeeking(false);
            await Frames(2, ct);
            hand = NPlayerHand.Instance;
        }
        else if (!handMode && top is NCardGridSelectionScreen peekGrid && peekGrid._peekButton != null && GodotObject.IsInstanceValid(peekGrid._peekButton) && peekGrid._peekButton.IsPeeking)
        {
            peekGrid._peekButton.SetPeeking(false);
            await Frames(2, ct);
            top = NOverlayStack.Instance?.Peek();
        }
        else if (!handMode && top is NChooseACardSelectionScreen peekChoose && peekChoose._peekButton != null && GodotObject.IsInstanceValid(peekChoose._peekButton) && peekChoose._peekButton.IsPeeking)
        {
            peekChoose._peekButton.SetPeeking(false);
            await Frames(2, ct);
            top = NOverlayStack.Instance?.Peek();
        }
        ct.ThrowIfCancellationRequested();
        switch (a.Verb)
        {
            case Verb.SelectCard:
            {
                CardSelectBuilder? b = Entry.Loop?.LastScan?.Selection;
                List<CardModel> instances = new List<CardModel>();
                if (b != null)
                {
                    foreach (CardModel c in b.Raw)
                    {
                        if (b.OrdinalOf(c) == a.Source.Index && !sel.Picked.Contains(c))
                        {
                            instances.Add(c);
                        }
                    }
                }
                else
                {
                    instances.Add(a.Source.Card);
                }
                if (handMode)
                {
                    NHandCardHolder? h = hand?.ActiveHolders.FirstOrDefault(x => GodotObject.IsInstanceValid(x) && x.CardNode?.Model is CardModel cm && instances.Contains(cm));
                    if (h == null)
                    {
                        return false;
                    }
                    Dispatch(ct, onDispatch, () => h.EmitSignal(NCardHolder.SignalName.Pressed, h));
                    return true;
                }
                if (top is not Node screen)
                {
                    return false;
                }
                NCardHolder? holder = PickHolder(screen, instances, b);
                if (screen is NCardGridSelectionScreen grid && grid._grid != null)
                {
                    NCardGrid cardGrid = grid._grid;
                    CardModel? targetCard = null;
                    if (holder == null)
                    {
                        // NCardGrid virtualizes off-screen rows in a sliding window; scroll target card into view first
                        // so viewers see it and NCardGrid allocates its NGridCardHolder.
                        IReadOnlyList<CardModel> sorted = cardGrid.SortedCards;
                        int cardIdx = -1;
                        for (int i = 0; i < sorted.Count; i++)
                        {
                            if (instances.Contains(sorted[i]))
                            {
                                cardIdx = i;
                                targetCard = sorted[i];
                                break;
                            }
                        }
                        if (cardIdx >= 0 && targetCard != null)
                        {
                            int cols = Math.Max(1, cardGrid.Columns);
                            int row = cardIdx / cols;
                            float stepY = cardGrid._cardSize.Y + cardGrid.CardPadding;
                            float cardY = cardGrid.YOffset + 80f + cardGrid._cardSize.Y * 0.5f + row * stepY;
                            float desired = -cardY + cardGrid.Size.Y * 0.5f;
                            float lo = Math.Min(cardGrid.ScrollLimitBottom, cardGrid.ScrollLimitTop);
                            float hi = Math.Max(cardGrid.ScrollLimitBottom, cardGrid.ScrollLimitTop);
                            float targetY = Math.Clamp(desired, lo, hi);
                            cardGrid.SetScrollPosition(targetY);
                            int maxSteps = Math.Max(8, cardGrid.GetTotalRowCount() + 4);
                            for (int step = 0; step < maxSteps; step++)
                            {
                                await Frames(2, ct);
                                if (!GodotObject.IsInstanceValid(cardGrid))
                                {
                                    return false;
                                }
                                cardGrid.AllocateCardHolders();
                                holder = cardGrid.GetCardHolder(targetCard);
                                if (holder != null && holder.IsVisibleInTree())
                                {
                                    break;
                                }
                            }
                            if (holder != null)
                            {
                                await Frames(6, ct);
                                if (!GodotObject.IsInstanceValid(cardGrid) || !GodotObject.IsInstanceValid(holder))
                                {
                                    return false;
                                }
                            }
                        }
                    }
                    ct.ThrowIfCancellationRequested();
                    if (holder != null && GodotObject.IsInstanceValid(cardGrid) && GodotObject.IsInstanceValid(holder))
                    {
                        Dispatch(ct, onDispatch, () => cardGrid.EmitSignal(NCardGrid.SignalName.HolderPressed, holder));
                        return true;
                    }
                    targetCard ??= instances.FirstOrDefault();
                    if (targetCard != null && GodotObject.IsInstanceValid(grid))
                    {
                        Log.Info($"assist: CardSelect grid fallback OnCardClicked for '{targetCard.Id.Entry}' (off-window holder)");
                        Dispatch(ct, onDispatch, () => grid.OnCardClicked(targetCard));
                        return true;
                    }
                    return false;
                }
                if (holder == null)
                {
                    return false;
                }
                Dispatch(ct, onDispatch, () => holder.EmitSignal(NCardHolder.SignalName.Pressed, holder));
                // Mobile: same second-tap confirmation as the reward screen (NChooseACardSelectionScreen).
                await PressMobileSelectionConfirm(screen);
                return true;
            }
            case Verb.ConfirmSelection:
            {
                if (handMode)
                {
                    NConfirmButton? cb = hand?._selectModeConfirmButton;
                    if (!Clickable(cb))
                    {
                        return false;
                    }
                    Dispatch(ct, onDispatch, () => cb!.ForceClick());
                    return true;
                }
                if (top is not Node screen || !GodotObject.IsInstanceValid(screen))
                {
                    return false;
                }
                bool dispatched = false;
                for (int i = 0; i < 4; i++)
                {
                    if (!GodotObject.IsInstanceValid(screen))
                    {
                        return true;
                    }
                    NConfirmButton? c = FindDeckConfirmButton(screen, preferPreview: true);
                    if (c == null)
                    {
                        return i > 0;
                    }
                    Dispatch(ct, dispatched ? null : onDispatch, () => c.ForceClick());
                    dispatched = true;
                    await Frames(4, ct);
                    if (NOverlayStack.Instance?.Peek() != top)
                    {
                        return true;
                    }
                }
                return NOverlayStack.Instance?.Peek() != top;
            }
            case Verb.Skip:
            {
                if (top is NChooseACardSelectionScreen choose)
                {
                    if (!Clickable(choose._skipButton))
                    {
                        return false;
                    }
                    Dispatch(ct, onDispatch, () => choose._skipButton.ForceClick());
                    return true;
                }
                if (handMode)
                {
                    NConfirmButton? cb = hand?._selectModeConfirmButton;
                    if (!Clickable(cb))
                    {
                        return false;
                    }
                    Dispatch(ct, onDispatch, () => cb!.ForceClick());
                    return true;
                }
                if (top is Node s2 && GodotObject.IsInstanceValid(s2))
                {
                    bool dispatched = false;
                    for (int i = 0; i < 4; i++)
                    {
                        if (!GodotObject.IsInstanceValid(s2))
                        {
                            return true;
                        }
                        NConfirmButton? c = FindDeckConfirmButton(s2, preferPreview: true);
                        if (c == null)
                        {
                            return i > 0;
                        }
                        Dispatch(ct, dispatched ? null : onDispatch, () => c.ForceClick());
                        dispatched = true;
                        await Frames(4, ct);
                        if (NOverlayStack.Instance?.Peek() != top)
                        {
                            return true;
                        }
                    }
                    return NOverlayStack.Instance?.Peek() != top;
                }
                return false;
            }
            case Verb.Cancel:
            {
                if (top is not Node screen || !GodotObject.IsInstanceValid(screen))
                {
                    return false;
                }
                bool dispatched = false;
                FindDeckCancelButtons(screen, out NBackButton? previewCancel, out NBackButton? closeBtn);
                if (Clickable(previewCancel))
                {
                    Dispatch(ct, onDispatch, () => previewCancel!.ForceClick());
                    dispatched = true;
                    await Frames(4, ct);
                    if (!GodotObject.IsInstanceValid(screen) || NOverlayStack.Instance?.Peek() != top)
                    {
                        return true;
                    }
                }
                NBackButton? back = Clickable(closeBtn)
                    ? closeBtn
                    : FindAll<NBackButton>(screen).FirstOrDefault(Clickable);
                if (back == null)
                {
                    return false;
                }
                Dispatch(ct, dispatched ? null : onDispatch, () => back.ForceClick());
                return true;
            }
        }
        return false;
    }

    private static bool Event(LegalAction a, CancellationToken ct, Action? onDispatch)
    {
        if (a.Verb == Verb.Proceed && NOverlayStack.Instance?.Peek() is NCrystalSphereScreen crystal)
        {
            // a finished Crystal Sphere: its screen's proceed button is the event's PROCEED (RunManager.Proceed)
            if (!Clickable(crystal._proceedButton))
            {
                return false;
            }
            Dispatch(ct, onDispatch, () => crystal._proceedButton.ForceClick());
            return true;
        }
        NEventRoom? ev = NRun.Instance?.EventRoom;
        if (ev == null || ev.Layout == null)
        {
            return false;
        }
        if (ev.Layout is NAncientEventLayout anc && anc._dialogueHitbox is NClickableControl hit && hit.Visible && hit.IsEnabled)
        {
            ct.ThrowIfCancellationRequested();
            hit.EmitSignal(NClickableControl.SignalName.Released, hit);
            return true;
        }
        List<NEventOptionButton> buttons = ev.Layout.OptionButtons.Where(b => b.Option != null && !b.IsQueuedForDeletion()).ToList();
        NEventOptionButton? pick = a.Verb == Verb.Proceed
            ? buttons.FirstOrDefault(b => Clickable(b))
            : buttons.FirstOrDefault(b => ReferenceEquals(b.Option, a.Source.EventOption) && Clickable(b));
        if (pick == null)
        {
            return false;
        }
        Dispatch(ct, onDispatch, () => pick.ForceClick());
        return true;
    }

    private static bool Rest(LegalAction a, CancellationToken ct, Action? onDispatch)
    {
        NRestSiteRoom? rest = NRun.Instance?.RestSiteRoom;
        if (rest == null || !GodotObject.IsInstanceValid(rest))
        {
            return false;
        }
        if (a.Verb == Verb.Proceed)
        {
            if (!Clickable(rest.ProceedButton))
            {
                return false;
            }
            Dispatch(ct, onDispatch, () => rest.ProceedButton.ForceClick());
            return true;
        }
        NRestSiteButton? b = FindAll<NRestSiteButton>(rest).FirstOrDefault(x => Clickable(x) && ReferenceEquals(x.Option, a.Source.RestOption));
        if (b == null)
        {
            return false;
        }
        Dispatch(ct, onDispatch, () => b.ForceClick());
        return true;
    }

    private static async Task<bool> Shop(LegalAction a, CancellationToken ct, Action? onDispatch)
    {
        NMerchantRoom? room = NRun.Instance?.MerchantRoom;
        NEventRoom? ev = NRun.Instance?.EventRoom;
        NFakeMerchant? fake = ev?.CustomEventNode as NFakeMerchant;
        NMerchantInventory? inv = room != null ? room.Inventory : fake?.Inventory;
        if (a.Verb == Verb.Proceed)
        {
            NProceedButton? proceed = room != null ? room.ProceedButton : fake?._proceedButton;
            if (proceed == null)
            {
                return false;
            }
            if ((inv != null && inv.IsOpen) || !Clickable(proceed))
            {
                NBackButton? back = inv == null ? null : FindAll<NBackButton>(inv).FirstOrDefault(Clickable);
                back?.ForceClick();
                await Frames(10, ct);
            }
            proceed = room != null ? room.ProceedButton : fake?._proceedButton;
            if (!Clickable(proceed))
            {
                return false;
            }
            Dispatch(ct, onDispatch, () => proceed!.ForceClick());
            return true;
        }
        if (inv != null && !inv.IsOpen)
        {
            NMerchantButton? btn = room != null ? room.MerchantButton : fake?.MerchantButton;
            if (btn != null && Clickable(btn))
            {
                btn.ForceClick();
                await Frames(15, ct);
            }
        }
        // Issue #13: wait for any in-flight NMerchantCard.DoRelicFlash() (0.4s timer from Egg/FresnelLens)
        // before PurchaseLocalEntry clears _cardEntry.CreationResult to null.
        await AsyncActivityTracker.WaitPendingShopRelicFlashesAsync(700, ct);
        ct.ThrowIfCancellationRequested();
        MerchantEntry entry = a.Source.ShopEntry;
        if (!entry.IsStocked || !entry.EnoughGold)
        {
            return false;
        }
        // NMerchantSlot.OnSelected: the purchase entry point of the open inventory
        // NMerchantSlot.OnSelected starts the purchase and returns; a card removal then waits for its selection screen.
        Dispatch(ct, onDispatch, () => { _ = TaskHelper.RunSafely(RunManager.Instance.MerchantSynchronizer.PurchaseLocalEntry(entry)); });
        return true;
    }

    private static async Task<bool> Treasure(LegalAction a, CancellationToken ct, Action? onDispatch)
    {
        NTreasureRoom? t = NRun.Instance?.TreasureRoom;
        if (t == null || !GodotObject.IsInstanceValid(t))
        {
            return false;
        }
        switch (a.Verb)
        {
            case Verb.OpenChest:
                if (!Clickable(t._chestButton))
                {
                    return false;
                }
                Dispatch(ct, onDispatch, () => t._chestButton.ForceClick());
                return true;
            case Verb.Skip:
            {
                ulong deadline = Time.GetTicksMsec() + 2700;
                while (GodotObject.IsInstanceValid(t) && !Clickable(t.ProceedButton) && Time.GetTicksMsec() < deadline)
                {
                    await Frames(2, ct);
                }
                if (!GodotObject.IsInstanceValid(t) || !Clickable(t.ProceedButton))
                {
                    return false;
                }
                Dispatch(ct, onDispatch, () => t.ProceedButton.ForceClick());
                return true;
            }
            case Verb.Proceed:
                if (!Clickable(t.ProceedButton))
                {
                    return false;
                }
                Dispatch(ct, onDispatch, () => t.ProceedButton.ForceClick());
                return true;
            case Verb.ChooseOption:
            {
                var holders = t._relicCollection?.HoldersInUse;
                if (holders == null || a.Source.Index < 0 || a.Source.Index >= holders.Count)
                {
                    return false;
                }
                var holder = holders[a.Source.Index];
                if (!Clickable(holder))
                {
                    return false;
                }
                Dispatch(ct, onDispatch, () => holder.ForceClick());
                return true;
            }
        }
        return false;
    }

    private static async Task<bool> Bundle(LegalAction a, CancellationToken ct, Action? onDispatch)
    {
        if (NOverlayStack.Instance?.Peek() is not NChooseABundleSelectionScreen screen || !GodotObject.IsInstanceValid(screen))
        {
            return false;
        }
        if (screen._peekButton != null && GodotObject.IsInstanceValid(screen._peekButton) && screen._peekButton.IsPeeking)
        {
            screen._peekButton.SetPeeking(false);
            await Frames(2, ct);
            if (!GodotObject.IsInstanceValid(screen) || NOverlayStack.Instance?.Peek() != screen)
            {
                return false;
            }
        }
        if (screen._bundlePreviewContainer != null && GodotObject.IsInstanceValid(screen._bundlePreviewContainer) && screen._bundlePreviewContainer.Visible)
        {
            if (a.Verb == Verb.ChooseOption && screen._selectedBundle != null && ReferenceEquals(screen._selectedBundle.Bundle, a.Source.Object))
            {
                if (!Clickable(screen._previewConfirmButton))
                {
                    return false;
                }
                Dispatch(ct, onDispatch, () => screen._previewConfirmButton.ForceClick());
                return true;
            }
            if (!Clickable(screen._previewCancelButton))
            {
                return false;
            }
            screen._previewCancelButton.ForceClick();
            await Frames(4, ct);
            if (!GodotObject.IsInstanceValid(screen) || NOverlayStack.Instance?.Peek() != screen)
            {
                return false;
            }
        }
        if (a.Verb == Verb.Skip)
        {
            if (!Clickable(screen._skipButton))
            {
                return false;
            }
            Dispatch(ct, onDispatch, () => screen._skipButton.ForceClick());
            return true;
        }
        List<NCardBundle> bundles = FindAll<NCardBundle>(screen);
        NCardBundle? b = bundles.FirstOrDefault(x => GodotObject.IsInstanceValid(x) && ReferenceEquals(x.Bundle, a.Source.Object));
        if (b == null || !Clickable(b.Hitbox))
        {
            return false;
        }
        b.Hitbox.ForceClick();
        await Frames(6, ct);
        if (!GodotObject.IsInstanceValid(screen) || !Clickable(screen._previewConfirmButton))
        {
            return false;
        }
        Dispatch(ct, onDispatch, () => screen._previewConfirmButton.ForceClick());
        return true;
    }

    private static async Task<bool> Crystal(LegalAction a, CancellationToken ct, Action? onDispatch)
    {
        if (NOverlayStack.Instance?.Peek() is not NCrystalSphereScreen screen)
        {
            return false;
        }
        CrystalSphereMinigame m = screen._entity;
        CrystalSphereMinigame.CrystalSphereToolType tool = (CrystalSphereMinigame.CrystalSphereToolType)a.Aux;
        if (m.CrystalSphereTool != tool)
        {
            (tool == CrystalSphereMinigame.CrystalSphereToolType.Big ? screen._bigDivinationButton : screen._smallDivinationButton).ForceClick();
            await Frames(3, ct);
        }
        if (!GodotObject.IsInstanceValid(screen))
        {
            return false;
        }
        CrystalSphereCell cell = (CrystalSphereCell)a.Source.Object!;
        NCrystalSphereCell? node = FindAll<NCrystalSphereCell>(screen).FirstOrDefault(c => ReferenceEquals(c.Entity, cell));
        if (node == null)
        {
            return false;
        }
        Dispatch(ct, onDispatch, () =>
        {
            node.EmitSignal(Control.SignalName.MouseEntered);
            node.ForceClick();
            node.EmitSignal(Control.SignalName.MouseExited);
        });
        return true;
    }
}

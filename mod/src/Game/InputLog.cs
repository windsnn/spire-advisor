using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Merchant;
using MegaCrit.Sts2.Core.Entities.Creatures;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Events;
using MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent;
using MegaCrit.Sts2.Core.GameActions;
using MegaCrit.Sts2.Core.GameActions.Multiplayer;
using MegaCrit.Sts2.Core.Hooks;
using MegaCrit.Sts2.Core.Map;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Multiplayer.Game;
using MegaCrit.Sts2.Core.Nodes.Cards.Holders;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.Rooms;
using MegaCrit.Sts2.Core.Nodes.Screens.CardSelection;
using MegaCrit.Sts2.Core.Rewards;
using MegaCrit.Sts2.Core.Runs;
using SpireAdvisor.Decisions;
using SpireHost.Driver;

namespace SpireAdvisor.Game;

/// <summary>One input of the local player as the game received it (read-only prefixes on the entry points the UI calls).</summary>
public struct InputEvent
{
    public Verb Verb;
    public object? Source;
    public object? Target;
    public int Index;

    public override string ToString() => Verb + " " + (Source?.GetType().Name ?? "-") + " #" + Index;
}

/// <summary>
/// The local player's inputs since the last decision point, so that the advisor can tell the inference server which
/// action was taken at the previous asked decision (the server keeps the actor's per-game trackers: public history and
/// cycle bans). Every patch is a prefix that only records its arguments.
/// </summary>
public static class InputLog
{
    public static readonly List<InputEvent> Events = new List<InputEvent>(8);
    public static int PatchCount { get; private set; }

    /// <summary>Fires on the main thread right before a valid local input is appended to <see cref="Events"/>.</summary>
    public static event Action? BeforeInput;

    /// <summary>Fires on the main thread right after a valid local input is appended to <see cref="Events"/>.</summary>
    public static event Action? AfterInput;

    /// <summary>Fires right before a queued <see cref="GameAction"/> starts executing on the main thread.</summary>
    public static event Action<GameAction>? BeforeCombatActionExecute;

    /// <summary>Fires right after <see cref="ActionExecutor.AfterActionFinished"/> completes for an action.</summary>
    public static event Action<GameAction>? AfterActionFinished;

    public static void Install(Harmony h)
    {
        PatchCount = 0;
        Patch(h, typeof(ActionQueueSynchronizer), nameof(ActionQueueSynchronizer.RequestEnqueue), nameof(PreEnqueue));
        Patch(h, typeof(GameAction), nameof(GameAction.Execute), nameof(PreGameActionExecute));
        PatchPostfix(h, typeof(ActionExecutor), nameof(ActionExecutor.AfterActionFinished), nameof(PostActionFinished));
        Patch(h, typeof(MapSelectionSynchronizer), nameof(MapSelectionSynchronizer.OnLocalPlayerVotedFor), nameof(PreMapVote));
        Patch(h, typeof(EventSynchronizer), nameof(EventSynchronizer.ChooseLocalOption), nameof(PreEventOption));
        Patch(h, typeof(RestSiteSynchronizer), nameof(RestSiteSynchronizer.ChooseLocalOption), nameof(PreRestOption));
        Patch(h, typeof(MerchantSynchronizer), nameof(MerchantSynchronizer.PurchaseLocalEntry), nameof(PrePurchase));
        Patch(h, typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SelectLocalReward), nameof(PreReward));
        Patch(h, typeof(RewardsSetSynchronizer), nameof(RewardsSetSynchronizer.SkipLocalRewardsSet), nameof(PreProceed));
        Patch(h, typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.PickRelicLocally), nameof(PreRelic));
        Patch(h, typeof(TreasureRoomRelicSynchronizer), nameof(TreasureRoomRelicSynchronizer.SkipRelicLocally), nameof(PreRelicSkip));
        Patch(h, typeof(RunManager), nameof(RunManager.Proceed), nameof(PreProceed));
        Patch(h, typeof(RunManager), nameof(RunManager.ProceedFromTerminalRewardsScreen), nameof(PreProceed));
        Patch(h, typeof(ActChangeSynchronizer), nameof(ActChangeSynchronizer.SetLocalPlayerReady), nameof(PreProceed));
        Patch(h, typeof(CrystalSphereMinigame), nameof(CrystalSphereMinigame.CellClicked), nameof(PreCrystalCell));
        Patch(h, typeof(NTreasureRoom), nameof(NTreasureRoom.OnChestButtonReleased), nameof(PreOpenChest));
        Patch(h, typeof(NEventRoom), nameof(NEventRoom.OptionButtonClicked), nameof(PreEventOptionButton));
        Patch(h, typeof(NAbandonRunConfirmPopup), nameof(NAbandonRunConfirmPopup.OnNoButtonPressed), nameof(PreAbandonNo));
        Patch(h, typeof(NAbandonRunConfirmPopup), nameof(NAbandonRunConfirmPopup.OnYesButtonPressed), nameof(PreAbandonYes));
    }

    private static void Patch(Harmony h, Type type, string method, string prefix)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(type, method);
            if (target == null)
            {
                Log.Warn($"InputLog skipped missing target {type.Name}.{method}");
                return;
            }
            h.Patch(target, prefix: new HarmonyMethod(typeof(InputLog).GetMethod(prefix, BindingFlags.NonPublic | BindingFlags.Static)));
            PatchCount++;
        }
        catch (Exception e)
        {
            Log.Warn($"InputLog patch {type.Name}.{method} failed: {e.Message}");
        }
    }

    private static void PatchPostfix(Harmony h, Type type, string method, string postfix)
    {
        try
        {
            MethodInfo? target = AccessTools.Method(type, method);
            if (target == null)
            {
                Log.Warn($"InputLog skipped missing target {type.Name}.{method}");
                return;
            }
            h.Patch(target, postfix: new HarmonyMethod(typeof(InputLog).GetMethod(postfix, BindingFlags.NonPublic | BindingFlags.Static)));
            PatchCount++;
        }
        catch (Exception e)
        {
            Log.Warn($"InputLog patch {type.Name}.{method} failed: {e.Message}");
        }
    }

    private static void Add(Verb verb, object? source, object? target = null, int index = -1)
    {
        try { BeforeInput?.Invoke(); } catch { }
        if (Events.Count < 64)
        {
            InputEvent ev = new InputEvent { Verb = verb, Source = source, Target = target, Index = index };
            Events.Add(ev);
            Log.Info($"[Fit] input +{FormatEvent(ev)} events={Events.Count}");
        }
        try { AfterInput?.Invoke(); } catch { }
    }

    public static string FormatEvent(in InputEvent ev)
    {
        string src = DescribeObject(ev.Source);
        string tgt = DescribeObject(ev.Target);
        return tgt == "-"
            ? $"{ev.Verb}({src},#{ev.Index})"
            : $"{ev.Verb}({src}->{tgt},#{ev.Index})";
    }

    public static string FormatEvents(IReadOnlyList<InputEvent> events)
    {
        if (events.Count == 0)
        {
            return "";
        }
        if (events.Count == 1)
        {
            return FormatEvent(events[0]);
        }
        string[] parts = new string[events.Count];
        for (int i = 0; i < events.Count; i++)
        {
            parts[i] = FormatEvent(events[i]);
        }
        return string.Join(", ", parts);
    }

    private static string DescribeObject(object? obj)
    {
        if (obj == null)
        {
            return "-";
        }
        try
        {
            return obj switch
            {
                CardModel c => c.Id?.Entry ?? "Card",
                RelicModel r => r.Id?.Entry ?? "Relic",
                Creature cr => cr.Name ?? "Creature",
                Type t => t.Name,
                Reward rw => rw.GetType().Name,
                MerchantEntry me => me.GetType().Name,
                EventOption eo => eo.TextKey ?? "EventOption",
                CrystalSphereCell cell => $"Cell({cell.X},{cell.Y})",
                _ => obj.GetType().Name,
            };
        }
        catch
        {
            return obj.GetType().Name;
        }
    }

    public static bool TryEventFromGameAction(GameAction action, out InputEvent ev)
    {
        RunState? run = RunManager.Instance?.DebugOnlyGetState();
        Player? local = run != null && run.Players.Count == 1 ? run.Players[0] : null;
        if (local != null && action.OwnerId != local.NetId)
        {
            ev = default;
            return false;
        }
        switch (action)
        {
            case PlayCardAction pc:
                Creature? target = pc.Target ?? (pc.TargetId.HasValue ? pc.Player?.Creature?.CombatState?.GetCreature(pc.TargetId) : null);
                ev = new InputEvent { Verb = Verb.PlayCard, Source = pc.NetCombatCard.ToCardModel(), Target = target, Index = -1 };
                return true;
            case UsePotionAction up when up.WasEnqueuedInCombat:
                ev = new InputEvent { Verb = Verb.UsePotion, Source = up.Player, Target = up.Player.Creature.CombatState?.GetCreature(up.TargetId), Index = (int)up.PotionIndex };
                return true;
            case DiscardPotionGameAction dp when dp.WasEnqueuedInCombat:
                ev = new InputEvent { Verb = Verb.DiscardPotion, Source = dp._player, Target = null, Index = (int)dp._potionSlotIndex };
                return true;
            case EndPlayerTurnAction:
                ev = new InputEvent { Verb = Verb.EndTurn, Source = null, Target = null, Index = -1 };
                return true;
            default:
                ev = default;
                return false;
        }
    }

    private static void PreGameActionExecute(GameAction __instance)
    {
        try { BeforeCombatActionExecute?.Invoke(__instance); } catch { }
    }

    private static void PostActionFinished(GameAction action)
    {
        try { AfterActionFinished?.Invoke(action); } catch { }
    }

    private static void PreEnqueue(GameAction action)
    {
        switch (action)
        {
            case PlayCardAction pc:
                Add(Verb.PlayCard, pc.NetCombatCard.ToCardModel(), pc.Target ?? (pc.TargetId.HasValue ? pc.Player?.Creature?.CombatState?.GetCreature(pc.TargetId) : null));
                break;
            case UsePotionAction up:
                Add(Verb.UsePotion, up.Player, up.Player.Creature.CombatState?.GetCreature(up.TargetId), (int)up.PotionIndex);
                break;
            case DiscardPotionGameAction dp:
                Add(Verb.DiscardPotion, dp._player, null, (int)dp._potionSlotIndex);
                break;
            case EndPlayerTurnAction:
                Add(Verb.EndTurn, null);
                break;
        }
    }

    private static void PreMapVote(MapCoord coord) => Add(Verb.Travel, null, null, coord.row * 64 + coord.col);

    private static void PreEventOption(int index) => Add(Verb.ChooseOption, typeof(MegaCrit.Sts2.Core.Events.EventOption), null, index);

    private static void PreRestOption(int index) => Add(Verb.ChooseOption, typeof(MegaCrit.Sts2.Core.Entities.RestSite.RestSiteOption), null, index);

    private static void PrePurchase(MerchantEntry entry)
    {
        if (entry == null || !entry.IsStocked || !entry.EnoughGold)
        {
            return;
        }
        RunState? run = RunManager.Instance?.DebugOnlyGetState();
        if (run != null && run.Players.Count == 1)
        {
            Player player = run.Players[0];
            if (entry is MerchantPotionEntry pe
                && (pe.Model == null || !player.HasOpenPotionSlots || !Hook.ShouldProcurePotion(run, player.Creature.CombatState, pe.Model, player)))
            {
                return;
            }
            if (entry is MerchantCardRemovalEntry && !RoomDecisions.AnyDeckCard(player, upgradable: false))
            {
                return;
            }
        }
        Add(Verb.ChooseOption, entry);
    }

    private static void PreReward(Reward reward)
    {
        if (reward == null || reward.SuccessfullySelected)
        {
            return;
        }
        RunState? run = RunManager.Instance?.DebugOnlyGetState();
        if (run != null && run.Players.Count == 1 && !RoomDecisions.IsTakeEffective(reward, run.Players[0], run))
        {
            return;
        }
        Add(Verb.ChooseOption, reward);
    }

    private static void PreRelic(int? index) => Add(index.HasValue ? Verb.ChooseOption : Verb.Skip, typeof(RelicModel), null, index ?? -1);

    private static void PreRelicSkip() => Add(Verb.Skip, typeof(RelicModel));

    private static void PreProceed() => Add(Verb.Proceed, null);

    private static void PreCrystalCell(CrystalSphereMinigame __instance, CrystalSphereCell clickedCell)
    {
        if (clickedCell != null)
        {
            Add(Verb.CrystalClick, clickedCell, null, (int)__instance.CrystalSphereTool);
        }
    }

    private static void PreOpenChest() => Add(Verb.OpenChest, null);

    private static void PreEventOptionButton(NEventRoom __instance, EventOption option, int index)
    {
        if (option == null || option.IsLocked || !option.IsProceed || __instance._event == null || __instance._event.IsFinished)
        {
            return;
        }
        Add(Verb.ChooseOption, option, null, index);
    }

    private static void PreAbandonNo(NAbandonRunConfirmPopup __instance)
    {
        if (__instance._mainMenuNode == null)
        {
            Add(Verb.ChooseOption, typeof(ConfirmContext), null, 0);
        }
    }

    private static void PreAbandonYes(NAbandonRunConfirmPopup __instance)
    {
        if (__instance._mainMenuNode == null)
        {
            Add(Verb.ChooseOption, typeof(ConfirmContext), null, 1);
        }
    }

    /// <summary>Drops stale no-op events that do not match any legal action of the unchanged asked frame.</summary>
    public static int PruneUnmatched(List<LegalAction> actions)
    {
        int removed = 0;
        for (int i = Events.Count - 1; i >= 0; i--)
        {
            if (MatchOne(actions, Events[i]) < 0)
            {
                Events.RemoveAt(i);
                removed++;
            }
        }
        return removed;
    }

    /// <summary>Drops transient "Abandon Run -> No" dismissal events after returning from the held confirm popup.</summary>
    public static int PruneConfirmCancelEvents()
    {
        int removed = 0;
        for (int i = Events.Count - 1; i >= 0; i--)
        {
            InputEvent e = Events[i];
            if (e.Verb == Verb.ChooseOption && e.Source is Type t && t == typeof(ConfirmContext) && e.Index == 0)
            {
                Events.RemoveAt(i);
                removed++;
            }
        }
        return removed;
    }

    /// <summary>
    /// The index in <paramref name="actions"/> (the asked decision's canonical list) of the single input recorded since,
    /// or -1 when there was none, several, or one that matches no action. Several inputs of one kind that the host
    /// counts as one action (PROCEED reaches more than one entry point) collapse.
    /// </summary>
    public static int Match(List<LegalAction> actions, List<InputEvent> events)
        => MatchDetailed(actions, events, out _);

    /// <summary>
    /// Like <see cref="Match"/>, while also outputting <paramref name="firstFitAction"/>: when multiple distinct actions
    /// occur inside a single scan tick (for example playing a card and immediately ending turn), sequence sync must reset
    /// to -1 for the server, but the first matched action still genuinely executed from the asked state and can be scored.
    /// </summary>
    public static int MatchDetailed(List<LegalAction> actions, List<InputEvent> events, out int firstFitAction)
    {
        int found = -1;
        bool hasProceedAction = actions.Exists(a => a.Verb == Verb.Proceed);
        bool hasSkipAction = actions.Exists(a => a.Verb == Verb.Skip);
        bool hasProceedEvent = events.Exists(ev => ev.Verb == Verb.Proceed);
        foreach (InputEvent e in events)
        {
            int k = MatchOne(actions, e);
            if (k < 0)
            {
                // Ignore a trailing secondary Proceed fired internally by an already-matched Skip or IsProceed EventOption.
                if (e.Verb == Verb.Proceed && found >= 0 && !hasProceedAction)
                {
                    continue;
                }
                // NTreasureRoom.OnProceedButtonPressed always invokes PickRelicLocally(null) before RunManager.Proceed();
                // when relics are already finished, ignore that leading Skip(RelicModel) before Proceed.
                if (e.Verb == Verb.Skip && ReferenceEquals(e.Source, typeof(RelicModel)) && !hasSkipAction && hasProceedAction && hasProceedEvent)
                {
                    continue;
                }
                // Fallback when a Proceed button skipped a relic without firing PickRelicLocally.
                if (e.Verb == Verb.Proceed && events.Count == 1 && !hasProceedAction && hasSkipAction)
                {
                    int skipIdx = actions.FindIndex(a => a.Verb == Verb.Skip);
                    if (skipIdx >= 0)
                    {
                        found = skipIdx;
                        continue;
                    }
                }
                firstFitAction = found;
                return -1;
            }
            if (found >= 0 && found != k)
            {
                firstFitAction = found;
                return -1;
            }
            found = k;
        }
        firstFitAction = found;
        return found;
    }

    /// <summary>The index in <paramref name="actions"/> that one recorded input matches, or -1.</summary>
    public static int MatchAction(List<LegalAction> actions, InputEvent e) => MatchOne(actions, e);

    private static int MatchOne(List<LegalAction> actions, InputEvent e)
    {
        for (int i = 0; i < actions.Count; i++)
        {
            LegalAction a = actions[i];
            if (a.Verb != e.Verb)
            {
                continue;
            }
            bool ok = e.Verb switch
            {
                Verb.PlayCard => ReferenceEquals(a.Source.Object, e.Source) && (a.Target.IsNone ? e.Target == null : ReferenceEquals(a.Target.Object, e.Target)),
                Verb.UsePotion => a.Source.Index == e.Index && (a.Target.IsNone || ReferenceEquals(a.Target.Object, e.Target)),
                Verb.DiscardPotion => a.Source.Index == e.Index,
                Verb.EndTurn or Verb.Proceed or Verb.OpenChest => true,
                Verb.Travel => a.Source.Index == e.Index,
                Verb.PickOfferCard => ReferenceEquals(a.Source.Object, e.Source),
                Verb.Skip => true,
                Verb.CrystalClick => ReferenceEquals(a.Source.Object, e.Source) && a.Aux == e.Index,
                Verb.ChooseOption => e.Source is Type t
                    ? (t == typeof(ConfirmContext)
                        ? a.Source.Kind == RefKind.ConfirmChoice && a.Source.Index == e.Index
                        : a.Source.Object != null && t.IsInstanceOfType(a.Source.Object) && a.Source.Index == e.Index)
                    : ReferenceEquals(a.Source.Object, e.Source),
                _ => false,
            };
            if (ok)
            {
                return i;
            }
        }
        return -1;
    }
}

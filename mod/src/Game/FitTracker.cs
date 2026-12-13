using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using SpireHost.Driver;

namespace SpireAdvisor.Game;

/// <summary>
/// Two disjoint evaluation domains for player/model agreement:
/// <list type="bullet">
///   <item><see cref="Combat"/>: all non-forced decisions during combat (card plays, combat potions, end turn, and in-combat card selections).</item>
///   <item><see cref="Macro"/>: all non-forced decisions outside combat (map, rewards, card rewards, shop, rest, events, treasure, bundles, crystal sphere, and out-of-combat card selections).</item>
/// </list>
/// </summary>
public enum FitDomain
{
    Macro = 0,
    Combat = 1,
}

/// <summary>
/// Unified player-vs-model agreement tracker.
/// <para>
/// Every non-forced decision point (after excluding single-action/AutoGold frames, peek frames, AI-assisted F9/F10 actions,
/// and decisions collapsing to &lt;= 1 unbanned canonical option) is evaluated on the exact same probability-mass basis:
/// <c>score = p_chosen / p_best</c>, weighted by normalized Shannon certainty <c>0.15 + 0.85 * (1 - entropy_norm)</c>.
/// </para>
/// </summary>
public sealed class FitTracker
{
    /// <summary>One scored decision point, kept for the HUD tooltip's "biggest disagreements" list.</summary>
    public readonly struct WorstStep
    {
        public readonly FitDomain Domain;
        public readonly double Score;
        public readonly int Floor;
        public readonly string Kind;
        public readonly string Chosen;
        public readonly string Top;
        public readonly double TopProb;
        public readonly double ChosenProb;

        public WorstStep(FitDomain domain, double score, int floor, string kind, string chosen, string top, double topProb, double chosenProb)
        {
            Domain = domain;
            Score = score;
            Floor = floor;
            Kind = kind;
            Chosen = chosen;
            Top = top;
            TopProb = topProb;
            ChosenProb = chosenProb;
        }
    }

    public readonly struct CanonicalOption
    {
        public readonly string Label;
        public readonly double Prob;
        public readonly double MatchScore;
        public readonly bool IsStop;
        public readonly int PrimaryRow;
        public readonly int Ordinal;

        public CanonicalOption(string label, double prob, double matchScore, bool isStop, int primaryRow, int ordinal)
        {
            Label = label;
            Prob = prob;
            MatchScore = matchScore;
            IsStop = isStop;
            PrimaryRow = primaryRow;
            Ordinal = ordinal;
        }
    }

    public readonly struct CanonicalFrame
    {
        public readonly IReadOnlyList<CanonicalOption> Options;
        public readonly IReadOnlyDictionary<int, int> RowToCanonical;
        public readonly double EntropyNorm;
        public readonly double Weight;
        public readonly int TopIndex;
        public readonly string TopLabel;
        public readonly double TopProb;

        public bool IsDecision => Options != null && Options.Count >= 2 && TopProb > 0.0;

        public CanonicalFrame(
            IReadOnlyList<CanonicalOption> options,
            IReadOnlyDictionary<int, int> rowToCanonical,
            double entropyNorm,
            double weight,
            int topIndex,
            string topLabel,
            double topProb)
        {
            Options = options;
            RowToCanonical = rowToCanonical;
            EntropyNorm = entropyNorm;
            Weight = weight;
            TopIndex = topIndex;
            TopLabel = topLabel;
            TopProb = topProb;
        }
    }

    private sealed class Entry
    {
        public long Seq;
        public FitDomain Domain;
        public double Score;
        public double Weight;
        public int Floor;
        public string Kind = "";
        public string Chosen = "";
        public string Top = "";
        public double TopProb;
        public double ChosenProb;
    }

    private sealed class CardSelectStep
    {
        public bool IsPending;
        public long ReplySerial;
        public int ChosenRow;
        public IReadOnlyList<LegalAction>? Actions;
        public IReadOnlyList<string>? Labels;
        public double Score;
        public double Weight;
        public string ChosenLabel = "";
        public double ChosenProb;
        public string TopLabel = "";
        public double TopProb;
        public int PickedCountBefore;
    }

    private sealed class PickedCardRecord
    {
        public object? CardRef;
        public int Ordinal;
        public CardSelectStep? Step;
    }

    private sealed class CardSelectSession
    {
        public long Seq;
        public object Token = null!;
        public FitDomain Domain;
        public int Floor;
        public string KindLabel = "";
        public string Key = "";
        public bool TaintedByAi;
        public readonly List<PickedCardRecord> NetPicks = new List<PickedCardRecord>(8);
        public CardSelectStep? TerminalStep;
        public IReadOnlyList<string>? FinalFallbackLabels;
    }

    private sealed class StagedStep
    {
        public long Seq;
        public object? PromptToken;
        public object? RewardRef;
        public ulong OfferHash;
        public FitDomain Domain;
        public int Floor;
        public string KindLabel = "";
        public string KindCode = "";
        public int ChosenRow;
        public long ReplySerial;
        public JsonObject? Reply;
        public IReadOnlyList<LegalAction> Actions = Array.Empty<LegalAction>();
        public IReadOnlyList<string> Labels = Array.Empty<string>();
    }

    private sealed class PendingReplyEntry
    {
        public long Seq;
        public string Key = "";
        public long Serial;
        public FitDomain Domain;
        public int Floor;
        public string KindLabel = "";
        public string KindCode = "";
        public int ChosenRow;
        public IReadOnlyList<LegalAction> Actions = Array.Empty<LegalAction>();
        public IReadOnlyList<string> Labels = Array.Empty<string>();
    }

    private readonly struct SaveCheckpoint
    {
        public readonly long Seq;
        public readonly int Floor;

        public SaveCheckpoint(long seq, int floor)
        {
            Seq = seq;
            Floor = floor;
        }
    }

    private readonly record struct SaveCheckpointKey(int ActIndex, int VisitedCount, bool IsPreFinished);

    private const int MaxWorst = 3;
    private const int MaxEntries = 4096;
    private const int MaxPendingReplies = 64;
    private const double MinWeight = 0.15;
    private const double MaxWeight = 2.0;

    private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
    private readonly List<string> _order = new List<string>(128);
    private readonly Dictionary<int, int> _floorSeq = new Dictionary<int, int>();
    private readonly Dictionary<long, PendingReplyEntry> _pendingReplies = new Dictionary<long, PendingReplyEntry>();
    private readonly Queue<long> _pendingReplyOrder = new Queue<long>(16);
    private readonly List<CardSelectSession> _pendingCardSelectCommits = new List<CardSelectSession>(4);
    private readonly Dictionary<SaveCheckpointKey, SaveCheckpoint> _checkpoints = new Dictionary<SaveCheckpointKey, SaveCheckpoint>();
    private readonly object _lock = new object();

    private object? _lastRunToken;
    private object? _lastCombatToken;
    private ulong _seed;
    private long _seq;
    private int _lastFloor;
    private int _lastEpisode = -1;
    private int _lastCombatRound;
    private bool _lastPreFinished;
    private CardSelectSession? _cardSelect;
    private StagedStep? _pendingParent;
    private StagedStep? _pendingProceed;
    private readonly List<StagedStep> _deferredRewardSkips = new List<StagedStep>(4);

    public int Count
    {
        get { lock (_lock) { return _entries.Count; } }
    }

    public int Perfect
    {
        get
        {
            lock (_lock)
            {
                int n = 0;
                foreach (Entry e in _entries.Values)
                {
                    if (e.Score >= 0.999)
                    {
                        n++;
                    }
                }
                return n;
            }
        }
    }

    public bool HasData
    {
        get { lock (_lock) { return _entries.Count > 0; } }
    }

    /// <summary>Entropy-weighted agreement in [0, 1], or null before the first scored decision.</summary>
    public double? SyncRate => ComputeSyncRate(null);

    /// <summary>Combat tactical decisions (card plays, combat potions, end turn, in-combat card selects).</summary>
    public int CombatCount => CountByDomain(FitDomain.Combat);

    public int CombatPerfect => PerfectByDomain(FitDomain.Combat);

    public double? CombatSyncRate => ComputeSyncRate(FitDomain.Combat);

    /// <summary>Macro decisions (all non-combat non-forced decisions).</summary>
    public int MacroCount => CountByDomain(FitDomain.Macro);

    public int MacroPerfect => PerfectByDomain(FitDomain.Macro);

    public double? MacroSyncRate => ComputeSyncRate(FitDomain.Macro);

    /// <summary>True when both Combat and Macro domains have recorded decisions (so SyncRate uses a 50/50 balanced blend).</summary>
    public bool HasBothDomains
    {
        get
        {
            lock (_lock)
            {
                bool hasCombat = false;
                bool hasMacro = false;
                foreach (Entry e in _entries.Values)
                {
                    if (e.Domain == FitDomain.Combat) hasCombat = true;
                    else hasMacro = true;
                    if (hasCombat && hasMacro) return true;
                }
                return false;
            }
        }
    }

    /// <summary>True when a multi-step CardSelect session is currently open and waiting for completion.</summary>
    public bool HasPendingCardSelect
    {
        get { lock (_lock) { return _cardSelect != null; } }
    }

    public object? PendingCardSelectToken
    {
        get { lock (_lock) { return _cardSelect?.Token; } }
    }

    public bool HasPendingProceedOrSkips
    {
        get { lock (_lock) { return _pendingProceed != null || _deferredRewardSkips.Count > 0; } }
    }

    /// <summary>Up to three decision points the model was confident about and the player diverged from, ensuring both Combat and Macro disagreements are represented when present.</summary>
    public IReadOnlyList<WorstStep> Worst
    {
        get
        {
            lock (_lock)
            {
                Entry? bestCombat = null;
                double bestCombatRegret = -1.0;
                Entry? bestMacro = null;
                double bestMacroRegret = -1.0;

                foreach (Entry e in _entries.Values)
                {
                    if (e.Score >= 0.999)
                    {
                        continue;
                    }
                    double regret = e.Weight * (1.0 - e.Score);
                    if (e.Domain == FitDomain.Combat)
                    {
                        if (regret > bestCombatRegret)
                        {
                            bestCombatRegret = regret;
                            bestCombat = e;
                        }
                    }
                    else
                    {
                        if (regret > bestMacroRegret)
                        {
                            bestMacroRegret = regret;
                            bestMacro = e;
                        }
                    }
                }

                List<Entry> worst = new List<Entry>(MaxWorst);
                if (bestCombat != null) worst.Add(bestCombat);
                if (bestMacro != null) worst.Add(bestMacro);

                if (worst.Count < MaxWorst)
                {
                    List<Entry> extras = new List<Entry>();
                    foreach (Entry e in _entries.Values)
                    {
                        if (e.Score >= 0.999 || ReferenceEquals(e, bestCombat) || ReferenceEquals(e, bestMacro))
                        {
                            continue;
                        }
                        extras.Add(e);
                    }
                    extras.Sort((a, b) => (b.Weight * (1.0 - b.Score)).CompareTo(a.Weight * (1.0 - a.Score)));
                    for (int i = 0; i < extras.Count && worst.Count < MaxWorst; i++)
                    {
                        worst.Add(extras[i]);
                    }
                }

                worst.Sort((a, b) => (b.Weight * (1.0 - b.Score)).CompareTo(a.Weight * (1.0 - a.Score)));

                WorstStep[] result = new WorstStep[worst.Count];
                for (int i = 0; i < worst.Count; i++)
                {
                    Entry e = worst[i];
                    result[i] = new WorstStep(e.Domain, e.Score, e.Floor, e.Kind, e.Chosen, e.Top, e.TopProb, e.ChosenProb);
                }
                return result;
            }
        }
    }

    /// <summary>Resolves the evaluation domain strictly by whether the decision belongs to active combat.</summary>
    public static FitDomain ResolveDomain(Decision d) =>
        d.Kind == DecisionKind.Combat || (d.Context is CardSelectContext cs && cs.InCombat)
            ? FitDomain.Combat
            : FitDomain.Macro;

    /// <summary>
    /// Synchronizes run identity and prunes abandoned timelines on seed changes, floor rollbacks, save/load reloads
    /// (restoring back to the exact save checkpoint when known, or falling back to floor pruning while preserving
    /// already-won combat records on pre-finished reward reloads), and same-combat round rollbacks.
    /// </summary>
    public void SyncRun(ulong seed, int floor, int episode, int combatRound = 0) =>
        SyncRun(null, seed, floor, episode, null, combatRound);

    public void SyncRun(
        object? runToken,
        ulong seed,
        int floor,
        int episode,
        object? combatToken = null,
        int combatRound = 0,
        int actIndex = 0,
        int visitedCount = -1,
        bool isPreFinished = false,
        bool isPreFinishedCombat = false)
    {
        lock (_lock)
        {
            bool runInstanceChanged = runToken != null && _lastRunToken != null && !ReferenceEquals(runToken, _lastRunToken);
            bool episodeChanged = episode != _lastEpisode;
            bool reloaded = runInstanceChanged || episodeChanged;

            if (seed != _seed)
            {
                _seed = seed;
                ClearLocked();
                _lastFloor = 0;
                _lastEpisode = episode;
                _lastCombatRound = 0;
                _lastCombatToken = null;
                _lastPreFinished = false;
                _lastRunToken = runToken;
                reloaded = false;
            }
            if (floor <= 0)
            {
                if (reloaded)
                {
                    ClearLocked();
                    _lastFloor = 0;
                    _lastCombatRound = 0;
                    _lastCombatToken = null;
                    _lastPreFinished = false;
                }
                _lastEpisode = episode;
                if (runToken != null)
                {
                    _lastRunToken = runToken;
                }
                return;
            }

            bool hasCheckpoint = false;
            SaveCheckpoint checkpoint = default;
            SaveCheckpointKey cpKey = default;
            if (visitedCount >= 0)
            {
                cpKey = new SaveCheckpointKey(actIndex, visitedCount, isPreFinished);
                hasCheckpoint = _checkpoints.TryGetValue(cpKey, out checkpoint);
            }

            bool floorMovedBack = floor < _lastFloor;
            bool sameCombat = combatToken != null && _lastCombatToken != null && ReferenceEquals(combatToken, _lastCombatToken);
            bool allowLegacyRoundCheck = combatToken == null && _lastCombatToken == null;
            bool combatRolledBack = !reloaded
                && (sameCombat || allowLegacyRoundCheck)
                && combatRound > 0
                && _lastCombatRound > 0
                && floor == _lastFloor
                && combatRound < _lastCombatRound;

            if (reloaded)
            {
                if (hasCheckpoint)
                {
                    PruneAfterSeqLocked(checkpoint.Seq, floor);
                    _cardSelect = null;
                    _pendingParent = null;
                    _pendingProceed = null;
                    _deferredRewardSkips.Clear();
                }
                else if (floorMovedBack || (floor <= _lastFloor && HasEntriesAtOrAboveFloorLocked(floor)))
                {
                    PruneAtOrAboveFloorLocked(floor, preserveCombatAtFloor: isPreFinished && isPreFinishedCombat);
                    _cardSelect = null;
                    _pendingParent = null;
                    _pendingProceed = null;
                    _deferredRewardSkips.Clear();
                }
                _lastPreFinished = isPreFinished;
            }
            else if (floorMovedBack || combatRolledBack)
            {
                PruneAtOrAboveFloorLocked(floor);
                _cardSelect = null;
                _pendingParent = null;
                _pendingProceed = null;
                _deferredRewardSkips.Clear();
            }

            if (!isPreFinished)
            {
                _lastPreFinished = false;
            }

            _lastFloor = floor;
            _lastEpisode = episode;
            if (runToken != null)
            {
                _lastRunToken = runToken;
            }
            _lastCombatToken = combatToken;
            _lastCombatRound = combatRound > 0 ? combatRound : 0;
        }
    }

    /// <summary>
    /// Captures the save checkpoint for the settled room state once any previous-room transition decision has been
    /// resolved and recorded. Non-pre-finished checkpoints are recorded once on first settled entry; pre-finished
    /// checkpoints are updated whenever the room transitions into <c>IsPreFinished</c>.
    /// </summary>
    public void CaptureCheckpoint(int actIndex, int visitedCount, int floor, bool isPreFinished)
    {
        if (visitedCount < 0 || floor <= 0)
        {
            return;
        }
        lock (_lock)
        {
            SaveCheckpointKey key = new SaveCheckpointKey(actIndex, visitedCount, isPreFinished);
            if (!isPreFinished)
            {
                _lastPreFinished = false;
                if (!_checkpoints.ContainsKey(key))
                {
                    _checkpoints[key] = new SaveCheckpoint(_seq, floor);
                }
            }
            else if (!_lastPreFinished || !_checkpoints.ContainsKey(key))
            {
                _lastPreFinished = true;
                _checkpoints[key] = new SaveCheckpoint(_seq, floor);
            }
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            ClearLocked();
            _seed = 0;
            _lastFloor = 0;
            _lastEpisode = -1;
            _lastCombatRound = 0;
            _lastPreFinished = false;
            _lastRunToken = null;
            _lastCombatToken = null;
        }
    }

    /// <summary>
    /// Discards any in-progress card-selection session (e.g. when a non-CardSelect AI step runs or run resets).
    /// </summary>
    public void ClearPendingCardSelect()
    {
        lock (_lock)
        {
            _cardSelect = null;
            _pendingParent = null;
        }
    }

    public void ClearAllPending()
    {
        lock (_lock)
        {
            _cardSelect = null;
            _pendingParent = null;
            _pendingProceed = null;
            _deferredRewardSkips.Clear();
        }
    }

    /// <summary>
    /// Stages a parent decision (such as Rest -> Smith, Shop -> Purge, or Reward -> CardReward) that opened a
    /// backable/cancelable child overlay. It is only committed once the child action takes irreversible effect.
    /// </summary>
    public void StageParentDecision(
        object promptToken,
        FitDomain domain,
        int floor,
        string kindLabel,
        string kindCode,
        int chosenRow,
        JsonObject? reply,
        IReadOnlyList<LegalAction> actions,
        IReadOnlyList<string> labels,
        object? rewardRef = null,
        long replySerial = 0)
    {
        lock (_lock)
        {
            _pendingParent = MakeStagedStep(++_seq, promptToken, rewardRef, domain, floor, kindLabel, kindCode, chosenRow, reply, actions, labels, replySerial);
        }
    }

    private static StagedStep MakeStagedStep(
        long seq,
        object? promptToken,
        object? rewardRef,
        FitDomain domain,
        int floor,
        string kindLabel,
        string kindCode,
        int chosenRow,
        JsonObject? reply,
        IReadOnlyList<LegalAction> actions,
        IReadOnlyList<string> labels,
        long replySerial,
        ulong offerHash = 0)
    {
        return new StagedStep
        {
            Seq = seq,
            PromptToken = promptToken,
            RewardRef = rewardRef,
            OfferHash = offerHash,
            Domain = domain,
            Floor = floor,
            KindLabel = kindLabel,
            KindCode = kindCode,
            ChosenRow = chosenRow,
            ReplySerial = reply == null ? replySerial : 0,
            Reply = reply,
            Actions = new List<LegalAction>(actions),
            Labels = new List<string>(labels),
        };
    }

    private void CommitStagedStepLocked(StagedStep step)
    {
        if (step.ChosenRow < 0)
        {
            return;
        }
        long seq = step.Seq > 0 ? step.Seq : ++_seq;
        if (step.Reply == null)
        {
            if (step.ReplySerial > 0)
            {
                string pendingKey = NextKeyLocked(step.Domain, step.KindCode, step.Floor);
                EnqueuePendingReplyLocked(new PendingReplyEntry
                {
                    Seq = seq,
                    Key = pendingKey,
                    Serial = step.ReplySerial,
                    Domain = step.Domain,
                    Floor = step.Floor,
                    KindLabel = step.KindLabel,
                    KindCode = step.KindCode,
                    ChosenRow = step.ChosenRow,
                    Actions = step.Actions,
                    Labels = step.Labels,
                });
            }
            return;
        }
        CanonicalFrame frame = BuildCanonicalFrame(step.Reply, step.Actions, step.Labels);
        if (!frame.IsDecision || !frame.RowToCanonical.TryGetValue(step.ChosenRow, out int canonIdx))
        {
            return;
        }
        CanonicalOption chosen = frame.Options[canonIdx];
        double score = Math.Clamp(chosen.Prob / frame.TopProb, 0.0, 1.0);
        double weight = ApplyStrategicWeight(step.Domain, step.KindCode, frame.Weight);
        string key = NextKeyLocked(step.Domain, step.KindCode, step.Floor);
        PutEntryLocked(key, step.Domain, score, weight, step.Floor, step.KindLabel, chosen.Label, chosen.Prob, frame.TopLabel, frame.TopProb, seq);
    }

    public void CommitPendingParent(object promptToken)
    {
        lock (_lock)
        {
            if (_pendingParent != null && ReferenceEquals(_pendingParent.PromptToken, promptToken))
            {
                StagedStep parent = _pendingParent;
                _pendingParent = null;
                CommitStagedStepLocked(parent);
            }
        }
    }

    public void CancelPendingParent(object promptToken)
    {
        lock (_lock)
        {
            if (_pendingParent != null && ReferenceEquals(_pendingParent.PromptToken, promptToken))
            {
                _pendingParent = null;
            }
        }
    }

    /// <summary>
    /// Records that the player opened a CardReward and clicked Skip (which keeps the CardReward in NRewardsScreen),
    /// holding it until the player actually travels to the next map node without claiming it.
    /// </summary>
    public void StageDeferredRewardSkip(
        object rewardRef,
        FitDomain domain,
        int floor,
        string kindLabel,
        string kindCode,
        int chosenRow,
        JsonObject? reply,
        IReadOnlyList<LegalAction> actions,
        IReadOnlyList<string> labels,
        long replySerial = 0,
        ulong offerHash = 0)
    {
        lock (_lock)
        {
            StagedStep step = MakeStagedStep(++_seq, null, rewardRef, domain, floor, kindLabel, kindCode, chosenRow, reply, actions, labels, replySerial, offerHash);
            for (int i = 0; i < _deferredRewardSkips.Count; i++)
            {
                if (ReferenceEquals(_deferredRewardSkips[i].RewardRef, rewardRef))
                {
                    if (offerHash != 0 && _deferredRewardSkips[i].OfferHash == offerHash)
                    {
                        return;
                    }
                    _deferredRewardSkips[i] = step;
                    return;
                }
            }
            _deferredRewardSkips.Add(step);
        }
    }

    public void RemoveDeferredRewardSkip(object? rewardRef)
    {
        if (rewardRef == null)
        {
            return;
        }
        lock (_lock)
        {
            for (int i = _deferredRewardSkips.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_deferredRewardSkips[i].RewardRef, rewardRef))
                {
                    _deferredRewardSkips.RemoveAt(i);
                }
            }
        }
    }

    /// <summary>
    /// Stages a room/reward Proceed click that opened the Map screen, committing only once a map node is chosen.
    /// </summary>
    public void StagePendingProceed(
        FitDomain domain,
        int floor,
        string kindLabel,
        string kindCode,
        int chosenRow,
        JsonObject? reply,
        IReadOnlyList<LegalAction> actions,
        IReadOnlyList<string> labels,
        long replySerial = 0)
    {
        lock (_lock)
        {
            _pendingProceed = MakeStagedStep(++_seq, null, null, domain, floor, kindLabel, kindCode, chosenRow, reply, actions, labels, replySerial);
        }
    }

    public void CommitPendingProceedAndDeferredSkips()
    {
        lock (_lock)
        {
            if (_pendingProceed != null)
            {
                StagedStep proc = _pendingProceed;
                _pendingProceed = null;
                CommitStagedStepLocked(proc);
            }
            if (_deferredRewardSkips.Count > 0)
            {
                for (int i = 0; i < _deferredRewardSkips.Count; i++)
                {
                    CommitStagedStepLocked(_deferredRewardSkips[i]);
                }
                _deferredRewardSkips.Clear();
            }
        }
    }

    public void CancelPendingProceed()
    {
        lock (_lock)
        {
            _pendingProceed = null;
        }
    }

    public void MarkCardSelectAiTainted(object promptToken)
    {
        lock (_lock)
        {
            if (_cardSelect != null && ReferenceEquals(_cardSelect.Token, promptToken))
            {
                _cardSelect.TaintedByAi = true;
            }
        }
    }

    /// <summary>
    /// Collapses unbanned server actions into canonical options (identical visible label and score share their mass),
    /// recovering the raw softmax distribution from logits whenever <c>ux_guard_event == "poison_lethal"</c>.
    /// </summary>
    public static CanonicalFrame BuildCanonicalFrame(
        JsonObject? reply,
        IReadOnlyList<LegalAction> actions,
        IReadOnlyList<string> labels)
    {
        if (reply?["actions"] is not JsonArray acts || acts.Count == 0 || actions.Count == 0)
        {
            return default;
        }

        bool isPoisonLethal = string.Equals((string?)reply["ux_guard_event"], "poison_lethal", StringComparison.Ordinal);

        List<(int Row, string Label, double Prob, double MatchScore, bool IsStop, int Ordinal)> raw =
            new List<(int, string, double, double, bool, int)>(acts.Count);

        double maxLogit = double.NegativeInfinity;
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
            if (row < 0 || row >= actions.Count)
            {
                continue;
            }

            string label = row < labels.Count ? labels[row] : "#" + row;
            double prob = Num(a["prob"]) ?? 0.0;
            double logit = Num(a["logit"]) ?? 0.0;
            double delta = Num(a["delta_logit"]) ?? 0.0;
            if (isPoisonLethal && logit > maxLogit)
            {
                maxLogit = logit;
            }

            LegalAction act = actions[row];
            bool isStop = act.Verb is Verb.Skip or Verb.Cancel or Verb.ConfirmSelection;
            int ordinal = act.Verb == Verb.SelectCard ? act.Source.Index : -1;
            double matchScore = isPoisonLethal ? logit : delta;
            raw.Add((row, label, prob, matchScore, isStop, ordinal));
        }

        if (raw.Count <= 1)
        {
            return default;
        }

        if (isPoisonLethal)
        {
            double expSum = 0.0;
            for (int i = 0; i < raw.Count; i++)
            {
                double e = Math.Exp(raw[i].MatchScore - maxLogit);
                expSum += e;
                var item = raw[i];
                item.Prob = e;
                raw[i] = item;
            }
            if (expSum <= 1e-12 || !double.IsFinite(expSum))
            {
                return default;
            }
            for (int i = 0; i < raw.Count; i++)
            {
                var item = raw[i];
                item.Prob /= expSum;
                raw[i] = item;
            }
        }

        List<CanonicalOption> merged = new List<CanonicalOption>(raw.Count);
        Dictionary<int, int> rowToCanon = new Dictionary<int, int>(raw.Count);
        for (int i = 0; i < raw.Count; i++)
        {
            var r = raw[i];
            int group = -1;
            for (int j = 0; j < merged.Count; j++)
            {
                if (merged[j].IsStop == r.IsStop
                    && string.Equals(merged[j].Label, r.Label, StringComparison.Ordinal)
                    && Math.Abs(merged[j].MatchScore - r.MatchScore) < 1e-5)
                {
                    group = j;
                    break;
                }
            }
            if (group >= 0)
            {
                CanonicalOption prev = merged[group];
                merged[group] = new CanonicalOption(
                    prev.Label,
                    prev.Prob + r.Prob,
                    prev.MatchScore,
                    prev.IsStop,
                    prev.PrimaryRow,
                    prev.Ordinal >= 0 ? prev.Ordinal : r.Ordinal);
                rowToCanon[r.Row] = group;
            }
            else
            {
                int idx = merged.Count;
                merged.Add(new CanonicalOption(r.Label, r.Prob, r.MatchScore, r.IsStop, r.Row, r.Ordinal));
                rowToCanon[r.Row] = idx;
            }
        }

        if (merged.Count <= 1)
        {
            return default;
        }

        double totalProb = 0.0;
        for (int i = 0; i < merged.Count; i++)
        {
            totalProb += merged[i].Prob;
        }
        if (totalProb <= 1e-12 || !double.IsFinite(totalProb))
        {
            return default;
        }
        if (Math.Abs(totalProb - 1.0) > 1e-6)
        {
            for (int i = 0; i < merged.Count; i++)
            {
                CanonicalOption o = merged[i];
                merged[i] = new CanonicalOption(o.Label, o.Prob / totalProb, o.MatchScore, o.IsStop, o.PrimaryRow, o.Ordinal);
            }
        }

        int topIdx = 0;
        double topProb = -1.0;
        string topLabel = "";
        double shannon = 0.0;
        for (int i = 0; i < merged.Count; i++)
        {
            double p = merged[i].Prob;
            if (p > topProb)
            {
                topProb = p;
                topIdx = i;
                topLabel = merged[i].Label;
            }
            if (p > 1e-12)
            {
                shannon -= p * Math.Log(p);
            }
        }
        if (topProb <= 0.0)
        {
            return default;
        }

        double entropyNorm = Math.Clamp(shannon / Math.Log(merged.Count), 0.0, 1.0);
        double weight = MinWeight + (1.0 - MinWeight) * (1.0 - entropyNorm);
        return new CanonicalFrame(merged, rowToCanon, entropyNorm, weight, topIdx, topLabel, topProb);
    }

    /// <summary>
    /// Scores any single-step decision (all combat actions and all non-CardSelect macro actions, as well as instant single-pick CardSelects).
    /// When <paramref name="reply"/> is null because inference is still in flight, reserves a chronological slot keyed by
    /// <paramref name="replySerial"/> so <see cref="ResolvePendingReply"/> scores it as soon as the reply arrives.
    /// </summary>
    public bool RecordStep(
        FitDomain domain,
        int floor,
        string kindLabel,
        string kindCode,
        int chosenRow,
        JsonObject? reply,
        IReadOnlyList<LegalAction> actions,
        IReadOnlyList<string> labels,
        long replySerial = 0)
    {
        if (chosenRow < 0 || chosenRow >= actions.Count)
        {
            return false;
        }
        if (reply == null)
        {
            if (replySerial <= 0)
            {
                return false;
            }
            lock (_lock)
            {
                string key = NextKeyLocked(domain, kindCode, floor);
                EnqueuePendingReplyLocked(new PendingReplyEntry
                {
                    Seq = ++_seq,
                    Key = key,
                    Serial = replySerial,
                    Domain = domain,
                    Floor = floor,
                    KindLabel = kindLabel,
                    KindCode = kindCode,
                    ChosenRow = chosenRow,
                    Actions = new List<LegalAction>(actions),
                    Labels = new List<string>(labels),
                });
            }
            return true;
        }
        CanonicalFrame frame = BuildCanonicalFrame(reply, actions, labels);
        if (!frame.IsDecision || !frame.RowToCanonical.TryGetValue(chosenRow, out int canonIdx))
        {
            return false;
        }
        CanonicalOption chosen = frame.Options[canonIdx];
        double score = Math.Clamp(chosen.Prob / frame.TopProb, 0.0, 1.0);
        double weight = ApplyStrategicWeight(domain, kindCode, frame.Weight);
        lock (_lock)
        {
            string key = NextKeyLocked(domain, kindCode, floor);
            PutEntryLocked(key, domain, score, weight, floor, kindLabel, chosen.Label, chosen.Prob, frame.TopLabel, frame.TopProb, ++_seq);
        }
        return true;
    }

    private static double ApplyStrategicWeight(FitDomain domain, string kindCode, double baseWeight)
    {
        if (domain == FitDomain.Macro && kindCode is nameof(DecisionKind.Map) or nameof(DecisionKind.CardReward) or nameof(DecisionKind.Treasure) or nameof(DecisionKind.Bundle) or nameof(DecisionKind.CardSelect))
        {
            return Math.Clamp(baseWeight * 1.5, MinWeight, MaxWeight);
        }
        return baseWeight;
    }

    /// <summary>
    /// Handles a resolved frame of a CardSelect prompt using a unified net-committed-path model:
    /// <list type="bullet">
    ///   <item>Tracks the exact stack of currently selected cards so unchecked/cancelled exploratory clicks are pruned cleanly.</item>
    ///   <item>Evaluates each net committed action (SelectCard / ConfirmSelection / Skip / Cancel) on its own step's <see cref="CanonicalFrame"/>, avoiding step-0 freezing bias, Skip-in-pool corruption, and duplicate-card ordinal loss.</item>
    ///   <item>Aggregates the net path by weighted arithmetic mean into one decision point without exponential multi-pick decay.</item>
    /// </list>
    /// </summary>
    public void HandleCardSelect(
        object promptToken,
        bool promptIsOpen,
        bool byAi,
        FitDomain domain,
        int floor,
        string kindLabel,
        int chosenRow,
        int pickedBeforeCount,
        IReadOnlyList<int>? optionCounts,
        JsonObject? reply,
        IReadOnlyList<LegalAction> actions,
        IReadOnlyList<string> labels,
        IReadOnlyList<int>? finalOrdinals = null,
        IReadOnlyList<string>? finalFallbackLabels = null,
        IReadOnlyList<object>? pickedAfterCards = null,
        long replySerial = 0)
    {
        _ = optionCounts;
        lock (_lock)
        {
            CardSelectSession? session = _cardSelect;
            if (session != null && !ReferenceEquals(session.Token, promptToken))
            {
                session = null;
                _cardSelect = null;
            }

            Verb chosenVerb = chosenRow >= 0 && chosenRow < actions.Count ? actions[chosenRow].Verb : (Verb)(-1);
            CardSelectStep? step = TryBuildCardSelectStep(chosenRow, pickedBeforeCount, reply, actions, labels, replySerial);

            if (promptIsOpen)
            {
                if (session == null)
                {
                    session = new CardSelectSession
                    {
                        Seq = ++_seq,
                        Token = promptToken,
                        Domain = domain,
                        Floor = floor,
                        KindLabel = kindLabel,
                        Key = NextKeyLocked(domain, nameof(DecisionKind.CardSelect), floor),
                    };
                    _cardSelect = session;
                }
                else
                {
                    session.Seq = ++_seq;
                }
                if (byAi)
                {
                    session.TaintedByAi = true;
                    return;
                }
                if (session.TaintedByAi)
                {
                    return;
                }

                if (pickedAfterCards != null)
                {
                    SyncNetPicks(session, pickedAfterCards, chosenVerb, step);
                }
                else if (chosenVerb == Verb.SelectCard)
                {
                    int ord = actions[chosenRow].Source.Index;
                    session.NetPicks.Add(new PickedCardRecord
                    {
                        CardRef = actions[chosenRow].Source.Object,
                        Ordinal = ord,
                        Step = step,
                    });
                }

                if (chosenVerb == Verb.ConfirmSelection)
                {
                    session.TerminalStep = step;
                }
                else if (chosenVerb == Verb.SelectCard || (pickedAfterCards != null && pickedAfterCards.Count < session.NetPicks.Count))
                {
                    session.TerminalStep = null;
                }
                return;
            }

            // Prompt just completed / closed.
            _cardSelect = null;
            StagedStep? pendingParent = _pendingParent != null && ReferenceEquals(_pendingParent.PromptToken, promptToken)
                ? _pendingParent
                : null;
            if (pendingParent != null)
            {
                _pendingParent = null;
            }

            bool hasConfirmedSelection = chosenVerb is Verb.SelectCard or Verb.ConfirmSelection or Verb.Skip
                || (pickedAfterCards != null && pickedAfterCards.Count > 0)
                || (finalOrdinals != null && finalOrdinals.Count > 0);
            bool wasCancelled = chosenVerb == Verb.Cancel
                || (pendingParent != null && !hasConfirmedSelection);

            if (wasCancelled && pendingParent != null)
            {
                // Player cancelled out of a cancelable sub-selection (e.g. Rest -> Smith -> Cancel back to Rest):
                // discard both the tentative parent click and the child cancel so weights/fit stay untouched.
                return;
            }

            if (pendingParent != null)
            {
                CommitStagedStepLocked(pendingParent);
            }

            if (byAi || (session != null && session.TaintedByAi))
            {
                return;
            }

            if (session == null)
            {
                // Instant single-click selection prompt (e.g. ChooseACard / HandUpgrade, or single-step Skip/Cancel).
                if (step != null)
                {
                    if (step.IsPending)
                    {
                        string key = NextKeyLocked(domain, nameof(DecisionKind.CardSelect), floor);
                        EnqueuePendingReplyLocked(new PendingReplyEntry
                        {
                            Seq = ++_seq,
                            Key = key,
                            Serial = step.ReplySerial,
                            Domain = domain,
                            Floor = floor,
                            KindLabel = kindLabel,
                            KindCode = nameof(DecisionKind.CardSelect),
                            ChosenRow = step.ChosenRow,
                            Actions = step.Actions!,
                            Labels = step.Labels!,
                        });
                    }
                    else
                    {
                        double weight = ApplyStrategicWeight(domain, nameof(DecisionKind.CardSelect), step.Weight);
                        string key = NextKeyLocked(domain, nameof(DecisionKind.CardSelect), floor);
                        PutEntryLocked(key, domain, step.Score, weight, floor, kindLabel, step.ChosenLabel, step.ChosenProb, step.TopLabel, step.TopProb, ++_seq);
                    }
                }
                return;
            }

            session.Seq = ++_seq;

            if (finalFallbackLabels != null && finalFallbackLabels.Count > 0)
            {
                session.FinalFallbackLabels = finalFallbackLabels;
            }

            if (chosenVerb is Verb.Skip or Verb.Cancel)
            {
                session.NetPicks.Clear();
                session.TerminalStep = step;
            }
            else if (chosenVerb == Verb.ConfirmSelection)
            {
                // Preserve NetPicks unless final card list genuinely shrank/changed count unexpectedly.
                if (pickedAfterCards != null && pickedAfterCards.Count != session.NetPicks.Count)
                {
                    SyncNetPicks(session, pickedAfterCards, chosenVerb, null);
                }
                session.TerminalStep = step;
            }
            else if (pickedAfterCards != null)
            {
                SyncNetPicks(session, pickedAfterCards, chosenVerb, chosenVerb == Verb.SelectCard ? step : null);
            }
            else if (chosenVerb == Verb.SelectCard)
            {
                int ord = actions[chosenRow].Source.Index;
                session.NetPicks.Add(new PickedCardRecord
                {
                    CardRef = actions[chosenRow].Source.Object,
                    Ordinal = ord,
                    Step = step,
                });
            }
            else if (finalOrdinals != null && finalOrdinals.Count == 0)
            {
                session.NetPicks.Clear();
            }

            CommitCardSelectLocked(session);
        }
    }

    /// <summary>
    /// Completes and scores a pending CardSelect session whose prompt has closed (e.g. after a single-option Auto
    /// ConfirmSelection click when EffMin &lt; EffMax &amp;&amp; NeedConfirm == true).
    /// </summary>
    public void FinalizeCardSelectIfClosed(object promptToken, IReadOnlyList<object>? finalCards, IReadOnlyList<string>? finalLabels)
    {
        lock (_lock)
        {
            CardSelectSession? session = _cardSelect;
            StagedStep? pendingParent = _pendingParent != null && ReferenceEquals(_pendingParent.PromptToken, promptToken)
                ? _pendingParent
                : null;
            if (pendingParent != null)
            {
                _pendingParent = null;
            }

            if (session == null || !ReferenceEquals(session.Token, promptToken))
            {
                if (pendingParent != null && finalCards != null && finalCards.Count > 0)
                {
                    CommitStagedStepLocked(pendingParent);
                }
                return;
            }
            _cardSelect = null;

            if (pendingParent != null && (finalCards == null || finalCards.Count == 0))
            {
                // Closed without selecting any card: cancel back to parent screen, discard both.
                return;
            }
            if (pendingParent != null)
            {
                CommitStagedStepLocked(pendingParent);
            }

            if (session.TaintedByAi)
            {
                return;
            }
            if (finalLabels != null && finalLabels.Count > 0)
            {
                session.FinalFallbackLabels = finalLabels;
            }
            if (finalCards != null && finalCards.Count == 0)
            {
                session.NetPicks.Clear();
            }
            else if (finalCards != null && finalCards.Count != session.NetPicks.Count)
            {
                SyncNetPicks(session, finalCards, Verb.ConfirmSelection, null);
            }
            session.Seq = ++_seq;
            CommitCardSelectLocked(session);
        }
    }

    private static CardSelectStep? TryBuildCardSelectStep(
        int chosenRow,
        int pickedBeforeCount,
        JsonObject? reply,
        IReadOnlyList<LegalAction> actions,
        IReadOnlyList<string> labels,
        long replySerial = 0)
    {
        if (chosenRow < 0 || chosenRow >= actions.Count)
        {
            return null;
        }
        if (reply == null)
        {
            if (replySerial <= 0)
            {
                return null;
            }
            return new CardSelectStep
            {
                IsPending = true,
                ReplySerial = replySerial,
                ChosenRow = chosenRow,
                Actions = new List<LegalAction>(actions),
                Labels = new List<string>(labels),
                PickedCountBefore = pickedBeforeCount,
            };
        }
        CanonicalFrame frame = BuildCanonicalFrame(reply, actions, labels);
        if (!frame.IsDecision || !frame.RowToCanonical.TryGetValue(chosenRow, out int canonIdx))
        {
            return null;
        }
        CanonicalOption chosen = frame.Options[canonIdx];
        double score = Math.Clamp(chosen.Prob / frame.TopProb, 0.0, 1.0);
        return new CardSelectStep
        {
            Score = score,
            Weight = frame.Weight,
            ChosenLabel = chosen.Label,
            ChosenProb = chosen.Prob,
            TopLabel = frame.TopLabel,
            TopProb = frame.TopProb,
            PickedCountBefore = pickedBeforeCount,
        };
    }

    private static void SyncNetPicks(
        CardSelectSession session,
        IReadOnlyList<object> pickedAfterCards,
        Verb chosenVerb,
        CardSelectStep? selectStep)
    {
        // Keep previously recorded picks that still exist in pickedAfterCards (matched by object reference).
        bool[] matchedAfter = new bool[pickedAfterCards.Count];
        List<PickedCardRecord> kept = new List<PickedCardRecord>(pickedAfterCards.Count);

        for (int i = 0; i < session.NetPicks.Count; i++)
        {
            PickedCardRecord rec = session.NetPicks[i];
            if (rec.CardRef == null)
            {
                continue;
            }
            int foundIdx = -1;
            for (int j = 0; j < pickedAfterCards.Count; j++)
            {
                if (!matchedAfter[j] && ReferenceEquals(pickedAfterCards[j], rec.CardRef))
                {
                    foundIdx = j;
                    break;
                }
            }
            if (foundIdx >= 0)
            {
                matchedAfter[foundIdx] = true;
                kept.Add(rec);
            }
        }

        int addedCount = 0;
        for (int j = 0; j < pickedAfterCards.Count; j++)
        {
            if (!matchedAfter[j])
            {
                addedCount++;
            }
        }

        CardSelectStep? stepForNew = addedCount == 1 && chosenVerb == Verb.SelectCard ? selectStep : null;
        for (int j = 0; j < pickedAfterCards.Count; j++)
        {
            if (!matchedAfter[j])
            {
                kept.Add(new PickedCardRecord
                {
                    CardRef = pickedAfterCards[j],
                    Ordinal = -1,
                    Step = stepForNew,
                });
            }
        }

        session.NetPicks.Clear();
        session.NetPicks.AddRange(kept);
    }

    private void CommitCardSelectLocked(CardSelectSession session)
    {
        if (SessionHasPendingStepsLocked(session))
        {
            if (!_pendingCardSelectCommits.Contains(session))
            {
                if (_pendingCardSelectCommits.Count >= 32)
                {
                    _pendingCardSelectCommits.RemoveAt(0);
                }
                _pendingCardSelectCommits.Add(session);
            }
            return;
        }

        List<CardSelectStep> steps = new List<CardSelectStep>(session.NetPicks.Count + 1);
        for (int i = 0; i < session.NetPicks.Count; i++)
        {
            CardSelectStep? s = session.NetPicks[i].Step;
            if (s != null && !s.IsPending && s.Weight > 0.0)
            {
                steps.Add(s);
            }
        }
        if (session.TerminalStep != null && !session.TerminalStep.IsPending && session.TerminalStep.Weight > 0.0)
        {
            steps.Add(session.TerminalStep);
        }
        if (steps.Count == 0)
        {
            return;
        }

        double wSum = 0.0;
        double wsSum = 0.0;
        CardSelectStep worst = steps[0];
        double worstRegret = -1.0;
        for (int i = 0; i < steps.Count; i++)
        {
            CardSelectStep s = steps[i];
            wSum += s.Weight;
            wsSum += s.Weight * s.Score;
            double regret = s.Weight * (1.0 - s.Score);
            if (regret > worstRegret)
            {
                worstRegret = regret;
                worst = s;
            }
        }
        if (wSum <= 1e-12)
        {
            return;
        }

        double finalScore = Math.Clamp(wsSum / wSum, 0.0, 1.0);
        double avgWeight = ApplyStrategicWeight(session.Domain, nameof(DecisionKind.CardSelect), wSum / steps.Count);

        string outChosenLabel;
        double outChosenProb;
        string outTopLabel;
        double outTopProb;

        if (steps.Count == 1)
        {
            outChosenLabel = steps[0].ChosenLabel;
            outChosenProb = steps[0].ChosenProb;
            outTopLabel = steps[0].TopLabel;
            outTopProb = steps[0].TopProb;
        }
        else if (finalScore < 0.999 && worst.Score < 0.999)
        {
            bool zh = Decisions.Labels.Chinese;
            string prefix = zh ? $"已选{worst.PickedCountBefore}张时·" : $"at {worst.PickedCountBefore} picked · ";
            outChosenLabel = prefix + worst.ChosenLabel;
            outChosenProb = worst.ChosenProb;
            outTopLabel = worst.TopLabel;
            outTopProb = worst.TopProb;
        }
        else if (session.FinalFallbackLabels != null && session.FinalFallbackLabels.Count > 0)
        {
            outChosenLabel = string.Join(" + ", session.FinalFallbackLabels);
            outTopLabel = outChosenLabel;
            outChosenProb = worst.ChosenProb;
            outTopProb = worst.TopProb;
        }
        else
        {
            outChosenLabel = worst.ChosenLabel;
            outChosenProb = worst.ChosenProb;
            outTopLabel = worst.TopLabel;
            outTopProb = worst.TopProb;
        }

        PutEntryLocked(
            session.Key,
            session.Domain,
            finalScore,
            avgWeight,
            session.Floor,
            session.KindLabel,
            outChosenLabel,
            outChosenProb,
            outTopLabel,
            outTopProb,
            session.Seq > 0 ? session.Seq : ++_seq);
    }

    /// <summary>Direct entry insertion (primarily for unit tests or custom synthetic recordings).</summary>
    public void Set(
        string key,
        FitDomain domain,
        double score,
        double entropyNorm,
        int floor,
        string kind,
        string chosenLabel,
        double chosenProb,
        string topLabel,
        double topProb)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }
        double h = double.IsFinite(entropyNorm) ? Math.Clamp(entropyNorm, 0.0, 1.0) : 0.0;
        double weight = MinWeight + (1.0 - MinWeight) * (1.0 - h);
        lock (_lock)
        {
            PutEntryLocked(key, domain, score, weight, floor, kind, chosenLabel, chosenProb, topLabel, topProb, ++_seq);
        }
    }

    public void PruneAtOrAboveFloor(int floor)
    {
        if (floor <= 0)
        {
            return;
        }
        lock (_lock)
        {
            PruneAtOrAboveFloorLocked(floor);
        }
    }

    private void PutEntryLocked(
        string key,
        FitDomain domain,
        double score,
        double weight,
        int floor,
        string kind,
        string chosenLabel,
        double chosenProb,
        string topLabel,
        double topProb,
        long seq)
    {
        Entry entry = new Entry
        {
            Seq = seq,
            Domain = domain,
            Score = double.IsFinite(score) ? Math.Clamp(score, 0.0, 1.0) : 0.0,
            Weight = double.IsFinite(weight) ? Math.Clamp(weight, MinWeight, MaxWeight) : MinWeight,
            Floor = floor,
            Kind = kind ?? "",
            Chosen = chosenLabel ?? "",
            ChosenProb = double.IsFinite(chosenProb) ? Math.Clamp(chosenProb, 0.0, 1.0) : 0.0,
            Top = topLabel ?? "",
            TopProb = double.IsFinite(topProb) ? Math.Clamp(topProb, 0.0, 1.0) : 0.0,
        };

        if (!_entries.ContainsKey(key))
        {
            _order.Add(key);
            if (_order.Count > MaxEntries)
            {
                _entries.Remove(_order[0]);
                _order.RemoveAt(0);
            }
        }
        _entries[key] = entry;
    }

    /// <summary>
    /// Attaches an arrived inference reply to any staged, pending single-step, or CardSelect decision recorded while
    /// inference was still in flight. Returns true when at least one scored entry was updated.
    /// </summary>
    public bool ResolvePendingReply(long serial, JsonObject reply)
    {
        if (serial <= 0 || reply == null)
        {
            return false;
        }
        bool changed = false;
        lock (_lock)
        {
            if (_pendingParent != null && _pendingParent.Reply == null && _pendingParent.ReplySerial == serial)
            {
                _pendingParent.Reply = reply;
            }
            if (_pendingProceed != null && _pendingProceed.Reply == null && _pendingProceed.ReplySerial == serial)
            {
                _pendingProceed.Reply = reply;
            }
            for (int i = 0; i < _deferredRewardSkips.Count; i++)
            {
                if (_deferredRewardSkips[i].Reply == null && _deferredRewardSkips[i].ReplySerial == serial)
                {
                    _deferredRewardSkips[i].Reply = reply;
                }
            }

            if (_cardSelect != null)
            {
                ResolveSessionStepsLocked(_cardSelect, serial, reply);
            }
            for (int i = _pendingCardSelectCommits.Count - 1; i >= 0; i--)
            {
                CardSelectSession s = _pendingCardSelectCommits[i];
                ResolveSessionStepsLocked(s, serial, reply);
                if (!SessionHasPendingStepsLocked(s))
                {
                    _pendingCardSelectCommits.RemoveAt(i);
                    CommitCardSelectLocked(s);
                    changed = true;
                }
            }

            if (_pendingReplies.Remove(serial, out PendingReplyEntry? pending))
            {
                CanonicalFrame frame = BuildCanonicalFrame(reply, pending.Actions, pending.Labels);
                if (frame.IsDecision && frame.RowToCanonical.TryGetValue(pending.ChosenRow, out int canonIdx))
                {
                    CanonicalOption chosen = frame.Options[canonIdx];
                    double score = Math.Clamp(chosen.Prob / frame.TopProb, 0.0, 1.0);
                    double weight = ApplyStrategicWeight(pending.Domain, pending.KindCode, frame.Weight);
                    PutEntryLocked(pending.Key, pending.Domain, score, weight, pending.Floor, pending.KindLabel, chosen.Label, chosen.Prob, frame.TopLabel, frame.TopProb, pending.Seq > 0 ? pending.Seq : ++_seq);
                    changed = true;
                }
            }
        }
        return changed;
    }

    public bool DropPendingReply(long serial)
    {
        if (serial <= 0)
        {
            return false;
        }
        bool changed = false;
        lock (_lock)
        {
            _pendingReplies.Remove(serial);
            if (_pendingParent != null && _pendingParent.ReplySerial == serial) _pendingParent.ReplySerial = 0;
            if (_pendingProceed != null && _pendingProceed.ReplySerial == serial) _pendingProceed.ReplySerial = 0;
            for (int i = 0; i < _deferredRewardSkips.Count; i++)
            {
                if (_deferredRewardSkips[i].ReplySerial == serial) _deferredRewardSkips[i].ReplySerial = 0;
            }
            if (_cardSelect != null)
            {
                DropSessionPendingSerialLocked(_cardSelect, serial);
            }
            for (int i = _pendingCardSelectCommits.Count - 1; i >= 0; i--)
            {
                CardSelectSession s = _pendingCardSelectCommits[i];
                DropSessionPendingSerialLocked(s, serial);
                if (!SessionHasPendingStepsLocked(s))
                {
                    _pendingCardSelectCommits.RemoveAt(i);
                    CommitCardSelectLocked(s);
                    changed = true;
                }
            }
        }
        return changed;
    }

    /// <summary>
    /// Cleans up pending reply placeholders whose requests were dropped across a client reconnect, committing any
    /// CardSelect sessions that already have resolved steps.
    /// </summary>
    public void FlushAbandonedPendingReplies()
    {
        lock (_lock)
        {
            _pendingReplies.Clear();
            _pendingReplyOrder.Clear();
            if (_pendingParent != null && _pendingParent.Reply == null) _pendingParent.ReplySerial = 0;
            if (_pendingProceed != null && _pendingProceed.Reply == null) _pendingProceed.ReplySerial = 0;
            for (int i = 0; i < _deferredRewardSkips.Count; i++)
            {
                if (_deferredRewardSkips[i].Reply == null) _deferredRewardSkips[i].ReplySerial = 0;
            }
            if (_cardSelect != null)
            {
                DropAllSessionPendingLocked(_cardSelect);
            }
            for (int i = _pendingCardSelectCommits.Count - 1; i >= 0; i--)
            {
                CardSelectSession s = _pendingCardSelectCommits[i];
                _pendingCardSelectCommits.RemoveAt(i);
                DropAllSessionPendingLocked(s);
                CommitCardSelectLocked(s);
            }
        }
    }

    private void EnqueuePendingReplyLocked(PendingReplyEntry entry)
    {
        while (_pendingReplies.Count >= MaxPendingReplies && _pendingReplyOrder.Count > 0)
        {
            long old = _pendingReplyOrder.Dequeue();
            _pendingReplies.Remove(old);
        }
        _pendingReplies[entry.Serial] = entry;
        _pendingReplyOrder.Enqueue(entry.Serial);
    }

    private static bool SessionHasPendingStepsLocked(CardSelectSession session)
    {
        for (int i = 0; i < session.NetPicks.Count; i++)
        {
            if (session.NetPicks[i].Step?.IsPending == true) return true;
        }
        return session.TerminalStep?.IsPending == true;
    }

    private static void ResolveSessionStepsLocked(CardSelectSession session, long serial, JsonObject reply)
    {
        for (int i = 0; i < session.NetPicks.Count; i++)
        {
            CardSelectStep? s = session.NetPicks[i].Step;
            if (s != null && s.IsPending && s.ReplySerial == serial)
            {
                ApplyReplyToCardSelectStepLocked(s, reply);
            }
        }
        if (session.TerminalStep != null && session.TerminalStep.IsPending && session.TerminalStep.ReplySerial == serial)
        {
            ApplyReplyToCardSelectStepLocked(session.TerminalStep, reply);
        }
    }

    private static void ApplyReplyToCardSelectStepLocked(CardSelectStep step, JsonObject reply)
    {
        step.IsPending = false;
        if (step.Actions == null || step.Labels == null)
        {
            step.Weight = 0.0;
            return;
        }
        CardSelectStep? resolved = TryBuildCardSelectStep(step.ChosenRow, step.PickedCountBefore, reply, step.Actions, step.Labels);
        step.Actions = null;
        step.Labels = null;
        if (resolved == null)
        {
            step.Weight = 0.0;
            return;
        }
        step.Score = resolved.Score;
        step.Weight = resolved.Weight;
        step.ChosenLabel = resolved.ChosenLabel;
        step.ChosenProb = resolved.ChosenProb;
        step.TopLabel = resolved.TopLabel;
        step.TopProb = resolved.TopProb;
    }

    private static void DropSessionPendingSerialLocked(CardSelectSession session, long serial)
    {
        for (int i = 0; i < session.NetPicks.Count; i++)
        {
            CardSelectStep? s = session.NetPicks[i].Step;
            if (s != null && s.IsPending && s.ReplySerial == serial)
            {
                s.IsPending = false;
                s.Weight = 0.0;
                s.Actions = null;
                s.Labels = null;
            }
        }
        if (session.TerminalStep != null && session.TerminalStep.IsPending && session.TerminalStep.ReplySerial == serial)
        {
            session.TerminalStep.IsPending = false;
            session.TerminalStep.Weight = 0.0;
            session.TerminalStep.Actions = null;
            session.TerminalStep.Labels = null;
        }
    }

    private static void DropAllSessionPendingLocked(CardSelectSession session)
    {
        for (int i = 0; i < session.NetPicks.Count; i++)
        {
            CardSelectStep? s = session.NetPicks[i].Step;
            if (s != null && s.IsPending)
            {
                s.IsPending = false;
                s.Weight = 0.0;
                s.Actions = null;
                s.Labels = null;
            }
        }
        if (session.TerminalStep != null && session.TerminalStep.IsPending)
        {
            session.TerminalStep.IsPending = false;
            session.TerminalStep.Weight = 0.0;
            session.TerminalStep.Actions = null;
            session.TerminalStep.Labels = null;
        }
    }

    private bool HasEntriesAtOrAboveFloorLocked(int floor)
    {
        foreach (Entry e in _entries.Values)
        {
            if (e.Floor >= floor)
            {
                return true;
            }
        }
        foreach (PendingReplyEntry p in _pendingReplies.Values)
        {
            if (p.Floor >= floor)
            {
                return true;
            }
        }
        for (int i = 0; i < _pendingCardSelectCommits.Count; i++)
        {
            if (_pendingCardSelectCommits[i].Floor >= floor)
            {
                return true;
            }
        }
        return false;
    }

    private void PruneAfterSeqLocked(long watermarkSeq, int floor)
    {
        List<string>? dead = null;
        foreach (KeyValuePair<string, Entry> kv in _entries)
        {
            if (kv.Value.Seq > watermarkSeq || kv.Value.Floor > floor)
            {
                (dead ??= new List<string>()).Add(kv.Key);
            }
        }
        if (dead != null)
        {
            for (int i = 0; i < dead.Count; i++)
            {
                _entries.Remove(dead[i]);
                _order.Remove(dead[i]);
            }
        }
        List<long>? deadPending = null;
        foreach (KeyValuePair<long, PendingReplyEntry> kv in _pendingReplies)
        {
            if (kv.Value.Seq > watermarkSeq || kv.Value.Floor > floor)
            {
                (deadPending ??= new List<long>()).Add(kv.Key);
            }
        }
        if (deadPending != null)
        {
            for (int i = 0; i < deadPending.Count; i++)
            {
                _pendingReplies.Remove(deadPending[i]);
            }
        }
        for (int i = _pendingCardSelectCommits.Count - 1; i >= 0; i--)
        {
            if (_pendingCardSelectCommits[i].Seq > watermarkSeq || _pendingCardSelectCommits[i].Floor > floor)
            {
                _pendingCardSelectCommits.RemoveAt(i);
            }
        }
        List<SaveCheckpointKey>? deadCps = null;
        foreach (KeyValuePair<SaveCheckpointKey, SaveCheckpoint> kv in _checkpoints)
        {
            if (kv.Value.Seq > watermarkSeq || kv.Value.Floor > floor)
            {
                (deadCps ??= new List<SaveCheckpointKey>()).Add(kv.Key);
            }
        }
        if (deadCps != null)
        {
            for (int i = 0; i < deadCps.Count; i++)
            {
                _checkpoints.Remove(deadCps[i]);
            }
        }
        List<int>? deadFloors = null;
        foreach (int f in _floorSeq.Keys)
        {
            if (f > floor)
            {
                (deadFloors ??= new List<int>()).Add(f);
            }
        }
        if (deadFloors != null)
        {
            for (int i = 0; i < deadFloors.Count; i++)
            {
                _floorSeq.Remove(deadFloors[i]);
            }
        }
        if (_seq > watermarkSeq)
        {
            _seq = watermarkSeq;
        }
    }

    private void PruneAtOrAboveFloorLocked(int floor, bool preserveCombatAtFloor = false)
    {
        bool ShouldPrune(int entryFloor, FitDomain domain) =>
            preserveCombatAtFloor
                ? (entryFloor > floor || (entryFloor == floor && domain != FitDomain.Combat))
                : entryFloor >= floor;

        List<string>? dead = null;
        foreach (KeyValuePair<string, Entry> kv in _entries)
        {
            if (ShouldPrune(kv.Value.Floor, kv.Value.Domain))
            {
                (dead ??= new List<string>()).Add(kv.Key);
            }
        }
        if (dead != null)
        {
            for (int i = 0; i < dead.Count; i++)
            {
                _entries.Remove(dead[i]);
                _order.Remove(dead[i]);
            }
        }
        List<long>? deadPending = null;
        foreach (KeyValuePair<long, PendingReplyEntry> kv in _pendingReplies)
        {
            if (ShouldPrune(kv.Value.Floor, kv.Value.Domain))
            {
                (deadPending ??= new List<long>()).Add(kv.Key);
            }
        }
        if (deadPending != null)
        {
            for (int i = 0; i < deadPending.Count; i++)
            {
                _pendingReplies.Remove(deadPending[i]);
            }
        }
        for (int i = _pendingCardSelectCommits.Count - 1; i >= 0; i--)
        {
            if (ShouldPrune(_pendingCardSelectCommits[i].Floor, _pendingCardSelectCommits[i].Domain))
            {
                _pendingCardSelectCommits.RemoveAt(i);
            }
        }
        List<SaveCheckpointKey>? deadCps = null;
        foreach (KeyValuePair<SaveCheckpointKey, SaveCheckpoint> kv in _checkpoints)
        {
            if (preserveCombatAtFloor ? kv.Value.Floor > floor : kv.Value.Floor >= floor)
            {
                (deadCps ??= new List<SaveCheckpointKey>()).Add(kv.Key);
            }
        }
        if (deadCps != null)
        {
            for (int i = 0; i < deadCps.Count; i++)
            {
                _checkpoints.Remove(deadCps[i]);
            }
        }
        List<int>? deadFloors = null;
        foreach (int f in _floorSeq.Keys)
        {
            if (preserveCombatAtFloor ? f > floor : f >= floor)
            {
                (deadFloors ??= new List<int>()).Add(f);
            }
        }
        if (deadFloors != null)
        {
            for (int i = 0; i < deadFloors.Count; i++)
            {
                _floorSeq.Remove(deadFloors[i]);
            }
        }
    }

    private void ClearLocked()
    {
        _entries.Clear();
        _order.Clear();
        _floorSeq.Clear();
        _pendingReplies.Clear();
        _pendingReplyOrder.Clear();
        _pendingCardSelectCommits.Clear();
        _checkpoints.Clear();
        _seq = 0;
        _cardSelect = null;
        _pendingParent = null;
        _pendingProceed = null;
        _deferredRewardSkips.Clear();
    }

    private int CountByDomain(FitDomain domain)
    {
        lock (_lock)
        {
            int n = 0;
            foreach (Entry e in _entries.Values)
            {
                if (e.Domain == domain)
                {
                    n++;
                }
            }
            return n;
        }
    }

    private int PerfectByDomain(FitDomain domain)
    {
        lock (_lock)
        {
            int n = 0;
            foreach (Entry e in _entries.Values)
            {
                if (e.Domain == domain && e.Score >= 0.999)
                {
                    n++;
                }
            }
            return n;
        }
    }

    private string NextKeyLocked(FitDomain domain, string kindCode, int floor)
    {
        _floorSeq.TryGetValue(floor, out int seq);
        _floorSeq[floor] = seq + 1;
        return $"{domain}|{kindCode}|{floor}|{seq}";
    }

    private double? ComputeSyncRate(FitDomain? filter)
    {
        lock (_lock)
        {
            if (filter.HasValue)
            {
                return ComputeDomainRateLocked(filter.Value);
            }
            double? combat = ComputeDomainRateLocked(FitDomain.Combat);
            double? macro = ComputeDomainRateLocked(FitDomain.Macro);
            if (combat.HasValue && macro.HasValue)
            {
                return 0.5 * combat.Value + 0.5 * macro.Value;
            }
            return combat ?? macro;
        }
    }

    private double? ComputeDomainRateLocked(FitDomain domain)
    {
        double sum = 0.0;
        double wsum = 0.0;
        foreach (Entry e in _entries.Values)
        {
            if (e.Domain != domain)
            {
                continue;
            }
            sum += e.Weight * e.Score;
            wsum += e.Weight;
        }
        return wsum > 0.0 ? sum / wsum : (double?)null;
    }

    private static double? Num(JsonNode? n) =>
        n == null || n.GetValueKind() == System.Text.Json.JsonValueKind.Null ? null : (double)n;
}

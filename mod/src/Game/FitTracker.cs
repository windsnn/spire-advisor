using System;
using System.Collections.Generic;

namespace SpireAdvisor.Game;

/// <summary>
/// Agreement between the player's own choices and the model's policy, one entry per decision point.
/// </summary>
/// <remarks>
/// Entries are keyed by the identity of the decision point (kind + floor + the room/prompt it belongs to), not by the
/// individual click. Re-asking the same point (skip a card reward and come back, re-open a reward screen, replay a
/// selection) therefore REPLACES its entry instead of adding a second sample, so the number always reflects where the
/// player finally landed. A card-select prompt is scored once, when the prompt completes, never per tick of a candidate.
/// <para>
/// Each entry is scored as the probability mass of the set actually taken divided by the mass of the best set of the
/// same size (<c>Σp(chosen) / Σp(top |k|)</c>). For a single choice this is exactly the relative score
/// <c>exp(Δlogit)</c>; for a multi-pick screen it makes the ORDER of the picks irrelevant, which is what matters when a
/// reward list or a shop is consumed.
/// </para>
/// <para>
/// The weight of an entry is the model's certainty: entropy normalised by a uniform choice over the same N options, so
/// a sharp policy over a wide screen counts almost fully and a coin flip counts for <see cref="MinWeight"/>.
/// </para>
/// </remarks>
public sealed class FitTracker
{
    /// <summary>One scored decision point, kept for the HUD tooltip's "biggest disagreements" list.</summary>
    public readonly struct WorstStep
    {
        public readonly double Score;
        public readonly int Floor;
        public readonly string Kind;
        public readonly string Chosen;
        public readonly string Top;
        public readonly double TopProb;
        public readonly double ChosenProb;

        public WorstStep(double score, int floor, string kind, string chosen, string top, double topProb, double chosenProb)
        {
            Score = score;
            Floor = floor;
            Kind = kind;
            Chosen = chosen;
            Top = top;
            TopProb = topProb;
            ChosenProb = chosenProb;
        }
    }

    private sealed class Entry
    {
        public double Score;
        public double Weight;
        public int Floor;
        public string Kind = "";
        public bool IsCombat;
        public string Chosen = "";
        public string Top = "";
        public double TopProb;
        public double ChosenProb;
    }

    private const int MaxWorst = 3;
    private const int MaxEntries = 512;
    private const double MinWeight = 0.15;

    private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
    private readonly List<string> _order = new List<string>(64);
    private readonly object _lock = new object();

    /// <summary>Number of scored decision points in this run.</summary>
    public int Count
    {
        get { lock (_lock) { return _entries.Count; } }
    }

    /// <summary>How many of them ended exactly on the model's preferred pick(s).</summary>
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
    public double? SyncRate
    {
        get
        {
            lock (_lock)
            {
                double sum = 0.0;
                double wsum = 0.0;
                foreach (Entry e in _entries.Values)
                {
                    sum += e.Weight * e.Score;
                    wsum += e.Weight;
                }
                return wsum > 0.0 ? sum / wsum : (double?)null;
            }
        }
    }

    /// <summary>Combat tactical decisions (card plays, potions, end turn).</summary>
    public int CombatCount
    {
        get
        {
            lock (_lock)
            {
                int n = 0;
                foreach (Entry e in _entries.Values)
                {
                    if (e.IsCombat)
                    {
                        n++;
                    }
                }
                return n;
            }
        }
    }

    public int CombatPerfect
    {
        get
        {
            lock (_lock)
            {
                int n = 0;
                foreach (Entry e in _entries.Values)
                {
                    if (e.IsCombat && e.Score >= 0.999)
                    {
                        n++;
                    }
                }
                return n;
            }
        }
    }

    public double? CombatSyncRate
    {
        get
        {
            lock (_lock)
            {
                double sum = 0.0;
                double wsum = 0.0;
                foreach (Entry e in _entries.Values)
                {
                    if (e.IsCombat)
                    {
                        sum += e.Weight * e.Score;
                        wsum += e.Weight;
                    }
                }
                return wsum > 0.0 ? sum / wsum : (double?)null;
            }
        }
    }

    /// <summary>Macro / deckbuilding / pathing decisions (rewards, shop, cards, map, rest, events).</summary>
    public int MacroCount
    {
        get
        {
            lock (_lock)
            {
                int n = 0;
                foreach (Entry e in _entries.Values)
                {
                    if (!e.IsCombat)
                    {
                        n++;
                    }
                }
                return n;
            }
        }
    }

    public int MacroPerfect
    {
        get
        {
            lock (_lock)
            {
                int n = 0;
                foreach (Entry e in _entries.Values)
                {
                    if (!e.IsCombat && e.Score >= 0.999)
                    {
                        n++;
                    }
                }
                return n;
            }
        }
    }

    public double? MacroSyncRate
    {
        get
        {
            lock (_lock)
            {
                double sum = 0.0;
                double wsum = 0.0;
                foreach (Entry e in _entries.Values)
                {
                    if (!e.IsCombat)
                    {
                        sum += e.Weight * e.Score;
                        wsum += e.Weight;
                    }
                }
                return wsum > 0.0 ? sum / wsum : (double?)null;
            }
        }
    }

    /// <summary>Up to three decision points the model was confident about and the player still left: ranked by weighted
    /// regret (confidence x deviation), worst first.</summary>
    public IReadOnlyList<WorstStep> Worst
    {
        get
        {
            lock (_lock)
            {
                List<Entry> worst = new List<Entry>(MaxWorst);
                foreach (Entry e in _entries.Values)
                {
                    if (e.Score >= 0.999)
                    {
                        continue;
                    }
                    // Weighted regret: a confident policy the player went against matters far more than a step the model
                    // itself was clueless about, which would otherwise flood the list with coin flips.
                    double regret = e.Weight * (1.0 - e.Score);
                    int idx = worst.FindIndex(x => regret > x.Weight * (1.0 - x.Score));
                    if (idx < 0)
                    {
                        idx = worst.Count;
                    }
                    if (idx >= MaxWorst)
                    {
                        continue;
                    }
                    worst.Insert(idx, e);
                    if (worst.Count > MaxWorst)
                    {
                        worst.RemoveAt(worst.Count - 1);
                    }
                }
                WorstStep[] result = new WorstStep[worst.Count];
                for (int i = 0; i < worst.Count; i++)
                {
                    Entry e = worst[i];
                    result[i] = new WorstStep(e.Score, e.Floor, e.Kind, e.Chosen, e.Top, e.TopProb, e.ChosenProb);
                }
                return result;
            }
        }
    }

    /// <summary>Inserts or REPLACES the score of one decision point (same key = the same point revisited).</summary>
    public void Set(
        string key,
        double score,
        double entropyNorm,
        int floor,
        string kind,
        string chosenLabel,
        double chosenProb,
        string topLabel,
        double topProb,
        bool isCombat = false)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }
        double s = double.IsFinite(score) ? Math.Clamp(score, 0.0, 1.0) : 0.0;
        double h = double.IsFinite(entropyNorm) ? Math.Clamp(entropyNorm, 0.0, 1.0) : 0.0;

        // Weight reflects certainty: when entropy is low (AI has a sharp, confident policy),
        // decisions carry high diagnostic value (weight -> 1.0). When entropy is near 1.0 (AI is uncertain
        // and uniform), weight drops towards MinWeight so coin-flip steps don't skew the metric.
        Entry entry = new Entry
        {
            Score = s,
            Weight = MinWeight + (1.0 - MinWeight) * (1.0 - h),
            Floor = floor,
            Kind = kind ?? "",
            IsCombat = isCombat,
            Chosen = chosenLabel ?? "",
            ChosenProb = double.IsFinite(chosenProb) ? Math.Clamp(chosenProb, 0.0, 1.0) : 0.0,
            Top = topLabel ?? "",
            TopProb = double.IsFinite(topProb) ? Math.Clamp(topProb, 0.0, 1.0) : 0.0,
        };

        lock (_lock)
        {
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
    }

    /// <summary>
    /// Drops every entry at or above <paramref name="floor"/>: used when the run moves backwards (a save/load back to
    /// an earlier point) so the abandoned future never keeps counting.
    /// </summary>
    public void PruneAtOrAboveFloor(int floor)
    {
        if (floor <= 0)
        {
            return;
        }
        lock (_lock)
        {
            List<string> dead = null!;
            foreach (KeyValuePair<string, Entry> kv in _entries)
            {
                if (kv.Value.Floor >= floor)
                {
                    (dead ??= new List<string>()).Add(kv.Key);
                }
            }
            if (dead == null)
            {
                return;
            }
            for (int i = 0; i < dead.Count; i++)
            {
                _entries.Remove(dead[i]);
                _order.Remove(dead[i]);
            }
        }
    }

    public void Reset()
    {
        lock (_lock)
        {
            _entries.Clear();
            _order.Clear();
        }
    }
}

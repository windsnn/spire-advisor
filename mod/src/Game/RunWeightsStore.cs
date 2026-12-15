using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using MegaCrit.Sts2.Core.Runs;

namespace SpireAdvisor.Game;

/// <summary>
/// Per-run, per-floor snapshot of the model's live weights: the P(win) of the first state after entering each floor,
/// the weight the map showed for the node that led into it, and one unified list of "what the run history shows →
/// its weight" entries (offered/picked cards, skip-all, event options, shop purchases, rest and upgrade/enchant
/// choices). Persisted as JSON under <c>&lt;data dir&gt;/runweights/&lt;seed&gt;.json</c> so the native run-history
/// hover tip can show them after the run ends. Does not touch game saves, RNG, or game state.
/// </summary>
public sealed class RunWeightsStore
{
    /// <summary>One weight to show in the history tooltip. With <see cref="Row"/> null the tooltip appends it after
    /// the matching label wherever that label appears in the native text; with "reward"/"skipped" it becomes a new
    /// tinted entry row in that list (used by skip-all, which has no native history line).</summary>
    public sealed class WeightEntry
    {
        [JsonPropertyName("key")] public string Key { get; set; } = "";
        [JsonPropertyName("label")] public string Label { get; set; } = "";
        [JsonPropertyName("prob")] public double Prob { get; set; }
        [JsonPropertyName("row")] public string? Row { get; set; }
    }

    public sealed class MapRecord
    {
        [JsonPropertyName("label")] public string Label { get; set; } = "";
        [JsonPropertyName("prob")] public double Prob { get; set; }
        [JsonPropertyName("options")] public List<WeightEntry> Options { get; set; } = new();
    }

    public sealed class FloorRecord
    {
        [JsonPropertyName("pwin")] public double? Pwin { get; set; }
        [JsonPropertyName("map")] public MapRecord? Map { get; set; }
        [JsonPropertyName("entries")] public List<WeightEntry> Entries { get; set; } = new();
    }

    private sealed class RunFile
    {
        [JsonPropertyName("version")] public int Version { get; set; } = 2;
        [JsonPropertyName("seed")] public string Seed { get; set; } = "";
        [JsonPropertyName("character")] public string Character { get; set; } = "";
        [JsonPropertyName("updated")] public string Updated { get; set; } = "";
        [JsonPropertyName("floors")] public Dictionary<int, FloorRecord> Floors { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // Read-through cache for the history tooltip: seed -> (file mtime, parsed file).
    private static readonly Dictionary<string, (DateTime WriteUtc, RunFile File)> Cache = new();

    private RunFile _file = new();
    private string _seed = "";
    private string _path = "";

    // Save/load rollback (same idea as PotionStash/FitTracker): the game writes a save when a room is entered and
    // restores it into a brand-new RunState. We snapshot the floor records per room position and restore that
    // snapshot when a reload is detected, undoing anything recorded in the abandoned attempt.
    private const int MaxCheckpoints = 256;
    private readonly Dictionary<(int Act, int Visited, bool PreFinished), Dictionary<int, FloorRecord>> _checkpoints = new();
    private readonly List<(int Act, int Visited, bool PreFinished)> _checkpointOrder = new();
    private RunState? _activeRun;
    private ulong _roomSeed;
    private (int Act, int Visited, bool PreFinished) _activeKey = (-1, -1, false);

    private static string Dir => Path.Combine(Log.Dir, "runweights");

    private static string SafeName(string seed)
    {
        var sb = new System.Text.StringBuilder(seed.Length);
        foreach (char c in seed)
        {
            if (char.IsLetterOrDigit(c) || c == '-' || c == '_')
            {
                sb.Append(c);
            }
        }
        return sb.Length > 0 ? sb.ToString() : "unknown";
    }

    private static string PathFor(string seed) => Path.Combine(Dir, SafeName(seed) + ".json");

    /// <summary>Switches to this run's file (in memory), loading an existing file when the run is resumed. Cheap no-op
    /// when the seed has not changed, so it is safe to call from the per-scan sync.</summary>
    public void SyncRun(string seed, string character)
    {
        if (string.IsNullOrWhiteSpace(seed) || string.IsNullOrEmpty(Log.Dir))
        {
            return;
        }
        if (string.Equals(seed, _seed, StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(character) && _file.Character.Length == 0)
            {
                _file.Character = character;
            }
            return;
        }
        _seed = seed;
        _path = PathFor(seed);
        RunFile? loaded = null;
        try
        {
            if (File.Exists(_path))
            {
                loaded = JsonSerializer.Deserialize<RunFile>(File.ReadAllText(_path), JsonOpts);
            }
        }
        catch (Exception e)
        {
            Log.Warn($"run weights load failed ({_path}): {e.Message}");
        }
        loaded ??= new RunFile();
        loaded.Seed = seed;
        if (!string.IsNullOrEmpty(character) && loaded.Character.Length == 0)
        {
            loaded.Character = character;
        }
        loaded.Floors ??= new Dictionary<int, FloorRecord>();
        _file = loaded;
    }

    private FloorRecord GetFloor(int floor)
    {
        if (!_file.Floors.TryGetValue(floor, out FloorRecord? rec) || rec == null)
        {
            rec = new FloorRecord();
            _file.Floors[floor] = rec;
        }
        rec.Entries ??= new List<WeightEntry>();
        return rec;
    }

    /// <summary>Win rate of the first state observed after entering the floor. Only the first value per floor is kept.</summary>
    public void RecordPwin(int floor, double pwin)
    {
        if (floor <= 0 || _path.Length == 0 || !double.IsFinite(pwin))
        {
            return;
        }
        FloorRecord rec = GetFloor(floor);
        if (rec.Pwin.HasValue)
        {
            return;
        }
        rec.Pwin = Math.Round(Math.Clamp(pwin, 0.0, 1.0), 4);
        Save();
    }

    /// <summary>Weight the map gave the node that leads into <paramref name="targetFloor"/> (chosen row + all candidates).</summary>
    public void RecordMap(int targetFloor, string label, double prob, List<WeightEntry> options)
    {
        if (targetFloor <= 0 || _path.Length == 0)
        {
            return;
        }
        FloorRecord rec = GetFloor(targetFloor);
        rec.Map = new MapRecord
        {
            Label = label,
            Prob = Math.Round(Math.Clamp(prob, 0.0, 1.0), 4),
            Options = options,
        };
        Save();
    }

    /// <summary>Upserts the given history-displayable weights on this floor, matching by <see cref="WeightEntry.Key"/>.
    /// Re-asking the same prompt updates its entries in place; new prompts append.</summary>
    public void RecordEntries(int floor, List<WeightEntry> entries)
    {
        if (floor <= 0 || _path.Length == 0 || entries == null || entries.Count == 0)
        {
            return;
        }
        FloorRecord rec = GetFloor(floor);
        bool changed = false;
        foreach (WeightEntry e in entries)
        {
            if (e == null || string.IsNullOrEmpty(e.Label))
            {
                continue;
            }
            if (string.IsNullOrEmpty(e.Key))
            {
                e.Key = e.Label;
            }
            e.Prob = Math.Round(Math.Clamp(e.Prob, 0.0, 1.0), 4);
            WeightEntry? existing = rec.Entries.FirstOrDefault(x => x.Key == e.Key);
            if (existing == null)
            {
                rec.Entries.Add(e);
            }
            else
            {
                existing.Label = e.Label;
                existing.Prob = e.Prob;
                existing.Row = e.Row;
            }
            changed = true;
        }
        if (changed)
        {
            Save();
        }
    }

    private void Save()
    {
        if (_path.Length == 0)
        {
            return;
        }
        try
        {
            Directory.CreateDirectory(Dir);
            _file.Updated = DateTime.Now.ToString("o");
            string json = JsonSerializer.Serialize(_file, JsonOpts);
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception e)
        {
            Log.Warn($"run weights save failed ({_path}): {e.Message}");
        }
    }

    /// <summary>Called once per settled scan frame. Detects a save/load (SL: the game restores into a brand-new
    /// <see cref="RunState"/>) and rolls the recorded weights back to what they were when the current room was
    /// entered, so an abandoned attempt can never leak a wrong weight into the history tooltip.</summary>
    public void SyncRoom(RunState? run)
    {
        if (run == null)
        {
            return;
        }
        try
        {
            ulong seed = run.Rng.Seed;
            (int, int, bool) key = RoomKey(run);
            if (_activeRun == null || seed != _roomSeed)
            {
                _checkpoints.Clear();
                _checkpointOrder.Clear();
                _roomSeed = seed;
                _activeRun = run;
                _activeKey = key;
                CheckpointAt(key);
                return;
            }
            if (!ReferenceEquals(run, _activeRun))
            {
                _activeRun = run;
                _activeKey = key;
                if (_checkpoints.TryGetValue(key, out Dictionary<int, FloorRecord>? snapshot))
                {
                    _file.Floors = CloneFloors(snapshot);
                    Save();
                    Log.Info($"[Weights] reload: rolled back to checkpoint act={key.Item1} visited={key.Item2} pre={key.Item3} floors={_file.Floors.Count}");
                }
                return;
            }
            if (!key.Equals(_activeKey))
            {
                _activeKey = key;
                CheckpointAt(key);
            }
        }
        catch (Exception e)
        {
            Log.Warn("run weights room sync failed: " + e.Message);
        }
    }

    private static (int Act, int Visited, bool PreFinished) RoomKey(RunState run)
    {
        int act = 0;
        int visited = -1;
        bool pre = false;
        try
        {
            act = run.CurrentActIndex;
            visited = run.VisitedMapCoords?.Count ?? -1;
            pre = run.CurrentRoom?.IsPreFinished ?? false;
        }
        catch
        {
            // partial state; still yields a stable key
        }
        return (act, visited, pre);
    }

    private void CheckpointAt((int Act, int Visited, bool PreFinished) key)
    {
        if (_checkpoints.ContainsKey(key))
        {
            return;
        }
        _checkpoints[key] = CloneFloors(_file.Floors);
        _checkpointOrder.Add(key);
        while (_checkpointOrder.Count > MaxCheckpoints)
        {
            _checkpoints.Remove(_checkpointOrder[0]);
            _checkpointOrder.RemoveAt(0);
        }
    }

    private static Dictionary<int, FloorRecord> CloneFloors(Dictionary<int, FloorRecord> src)
    {
        var copy = new Dictionary<int, FloorRecord>(src.Count);
        foreach (KeyValuePair<int, FloorRecord> kv in src)
        {
            copy[kv.Key] = CloneFloor(kv.Value);
        }
        return copy;
    }

    private static FloorRecord CloneFloor(FloorRecord f) => new()
    {
        Pwin = f.Pwin,
        Map = f.Map == null
            ? null
            : new MapRecord
            {
                Label = f.Map.Label,
                Prob = f.Map.Prob,
                Options = f.Map.Options == null ? new List<WeightEntry>() : f.Map.Options.Select(CloneEntry).ToList(),
            },
        Entries = f.Entries == null ? new List<WeightEntry>() : f.Entries.Select(CloneEntry).ToList(),
    };

    private static WeightEntry CloneEntry(WeightEntry e) => new()
    {
        Key = e.Key,
        Label = e.Label,
        Prob = e.Prob,
        Row = e.Row,
    };

    /// <summary>Reads the saved record for the history hover tip (cached by file mtime). Never throws.</summary>
    public static FloorRecord? Lookup(string seed, int floor)
    {
        if (string.IsNullOrWhiteSpace(seed) || floor <= 0 || string.IsNullOrEmpty(Log.Dir))
        {
            return null;
        }
        string path = PathFor(seed);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }
            DateTime writeUtc = File.GetLastWriteTimeUtc(path);
            if (!Cache.TryGetValue(seed, out (DateTime WriteUtc, RunFile File) entry) || entry.WriteUtc != writeUtc)
            {
                RunFile? file = JsonSerializer.Deserialize<RunFile>(File.ReadAllText(path), JsonOpts);
                if (file == null)
                {
                    return null;
                }
                entry = (writeUtc, file);
                Cache[seed] = entry;
            }
            return entry.File.Floors != null && entry.File.Floors.TryGetValue(floor, out FloorRecord? rec) ? rec : null;
        }
        catch (Exception e)
        {
            Log.Warn($"run weights lookup failed ({path}): {e.Message}");
            return null;
        }
    }
}

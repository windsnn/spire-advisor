using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using HarmonyLib;
using MegaCrit.Sts2.Core.Nodes;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Managers;

namespace SpireAdvisor.Game;

/// <summary>
/// Captures per-floor <see cref="SerializableRun"/> snapshots whenever the game saves a solo run
/// (before entering each new map node), enabling true multi-floor rewind to the previous floor.
/// </summary>
public static class FloorHistory
{
    private const int MaxSnapshots = 24;

    public sealed class FloorSnapshot
    {
        [JsonPropertyName("start_time")] public long StartTime { get; set; }
        [JsonPropertyName("act_index")] public int ActIndex { get; set; }
        [JsonPropertyName("visited_count")] public int VisitedCount { get; set; }
        [JsonPropertyName("floor_reached")] public int FloorReached { get; set; }
        [JsonPropertyName("display_floor")] public int DisplayFloor { get; set; }
        [JsonPropertyName("save_json")] public string SaveJson { get; set; } = "";
        [JsonPropertyName("stash_json")] public string StashJson { get; set; } = "";
    }

    private sealed class PersistedHistory
    {
        [JsonPropertyName("start_time")] public long StartTime { get; set; }
        [JsonPropertyName("snapshots")] public List<FloorSnapshot> Snapshots { get; set; } = new();
    }

    private static readonly object LockObj = new();
    private static readonly List<FloorSnapshot> Snapshots = new();
    private static long _activeRunStartTime;
    private static bool _loadedFromDisk;
    private static Func<string>? _stashSerializer;
    private static Action<string>? _stashDeserializer;

    public static bool IsRestoring { get; private set; }

    public static int PatchCount { get; private set; }

    public static void SetStashBridge(Func<string>? serializer, Action<string>? deserializer)
    {
        _stashSerializer = serializer;
        _stashDeserializer = deserializer;
    }

    public static void Install(Harmony harmony)
    {
        MethodInfo? target = AccessTools.Method(
            typeof(RunSaveManager),
            nameof(RunSaveManager.SaveRun),
            new[] { typeof(SerializableRun), typeof(bool) });
        if (target == null)
        {
            Log.Warn("FloorHistory: RunSaveManager.SaveRun(SerializableRun, bool) not found");
            return;
        }
        harmony.Patch(
            target,
            prefix: new HarmonyMethod(typeof(FloorHistory), nameof(OnSaveRunPrefix)));
        PatchCount = 1;
        SetStashBridge(PotionStash.ExportJson, PotionStash.ImportJson);
        EnsureLoadedFromDisk();
    }

    private static void OnSaveRunPrefix(SerializableRun save, bool isMultiplayer)
    {
        if (isMultiplayer || IsRestoring || save == null)
        {
            return;
        }
        try
        {
            RecordSnapshot(save);
        }
        catch (Exception e)
        {
            Log.Warn($"FloorHistory.RecordSnapshot failed: {e.Message}");
        }
    }

    private static void RecordSnapshot(SerializableRun save)
    {
        int visited = save.VisitedMapCoords?.Count ?? 0;
        int actIdx = save.CurrentActIndex;
        int floorReached = save.FloorReached;
        int displayFloor = Math.Max(1, floorReached + 1);
        long startTime = save.StartTime;
        PotionStash.BindRunStartTime(startTime);
        string saveJson = JsonSerializationUtility.ToJson(save);
        if (string.IsNullOrEmpty(saveJson))
        {
            return;
        }
        string stashJson = "";
        try
        {
            stashJson = _stashSerializer?.Invoke() ?? "";
        }
        catch { }

        lock (LockObj)
        {
            EnsureLoadedFromDiskUnlocked();
            if (_activeRunStartTime != startTime)
            {
                Snapshots.Clear();
                _activeRunStartTime = startTime;
            }

            // If we rewound and took a different path (or re-entered an earlier act/visited count),
            // prune any future-branch snapshots deeper than this new entry point.
            for (int i = Snapshots.Count - 1; i >= 0; i--)
            {
                FloorSnapshot s = Snapshots[i];
                bool isStrictlyAfter = s.ActIndex > actIdx
                    || (s.ActIndex == actIdx && s.VisitedCount > visited);
                if (isStrictlyAfter)
                {
                    Snapshots.RemoveAt(i);
                }
            }

            // Keep the initial entry snapshot for each (ActIndex, VisitedCount) so mid-floor
            // saves (e.g. post-combat rewards) do not overwrite the clean floor-entry state.
            FloorSnapshot? existing = Snapshots.FirstOrDefault(s => s.ActIndex == actIdx && s.VisitedCount == visited);
            if (existing != null)
            {
                return;
            }

            Snapshots.Add(new FloorSnapshot
            {
                StartTime = startTime,
                ActIndex = actIdx,
                VisitedCount = visited,
                FloorReached = floorReached,
                DisplayFloor = displayFloor,
                SaveJson = saveJson,
                StashJson = stashJson,
            });
            if (Snapshots.Count > MaxSnapshots)
            {
                Snapshots.RemoveAt(0);
            }
            SaveToDiskUnlocked();
        }
    }

    public static bool TryPeekPreviousFloor(out FloorSnapshot? previous)
    {
        previous = null;
        RunState? state = RunManager.Instance?.DebugOnlyGetState();
        if (state == null)
        {
            return false;
        }
        int curAct = state.CurrentActIndex;
        int curVisited = state.VisitedMapCoords?.Count ?? 0;

        lock (LockObj)
        {
            EnsureLoadedFromDiskUnlocked();
            for (int i = Snapshots.Count - 1; i >= 0; i--)
            {
                FloorSnapshot s = Snapshots[i];
                if (s.ActIndex < curAct || (s.ActIndex == curAct && s.VisitedCount < curVisited))
                {
                    previous = s;
                    return true;
                }
            }
        }
        return false;
    }

    public static async Task<(bool ok, string error)> RestorePreviousFloorAsync()
    {
        if (IsRestoring)
        {
            return (false, "Rewind already in progress");
        }
        if (!TryPeekPreviousFloor(out FloorSnapshot? target) || target == null)
        {
            return (false, "No previous floor snapshot");
        }

        SerializableRun? prevRun;
        try
        {
            ReadSaveResult<SerializableRun> readRes = JsonSerializationUtility.FromJson<SerializableRun>(target.SaveJson);
            if (!readRes.Success || readRes.SaveData == null)
            {
                return (false, readRes.ErrorMessage ?? "Failed to deserialize snapshot");
            }
            prevRun = readRes.SaveData;
        }
        catch (Exception e)
        {
            Log.Error($"FloorHistory.FromJson failed: {e}");
            return (false, e.Message);
        }

        IsRestoring = true;
        bool fadedOut = false;
        try
        {
            NGame? game = NGame.Instance;
            RunManager? rm = RunManager.Instance;
            if (game == null || rm == null)
            {
                return (false, "Game instance unavailable");
            }

            try { NHoverTipSet.Clear(); } catch { }

            if (game.Transition != null)
            {
                await game.Transition.FadeOut();
                fadedOut = true;
            }

            // Pop snapshots from target onward (will be re-recorded cleanly if needed, keeping target as current floor entry)
            lock (LockObj)
            {
                for (int i = Snapshots.Count - 1; i >= 0; i--)
                {
                    FloorSnapshot s = Snapshots[i];
                    if (s.ActIndex > target.ActIndex
                        || (s.ActIndex == target.ActIndex && s.VisitedCount > target.VisitedCount))
                    {
                        Snapshots.RemoveAt(i);
                    }
                }
                SaveToDiskUnlocked();
            }

            try
            {
                _stashDeserializer?.Invoke(target.StashJson ?? "");
            }
            catch (Exception se)
            {
                Log.Warn($"FloorHistory stash restore failed: {se.Message}");
            }

            rm.CleanUp(graceful: false);
            RunState runState = RunState.FromSerializable(prevRun);
            await rm.SetUpSavedSingleplayer(runState, prevRun);
            await game.LoadRun(runState, prevRun.PreFinishedRoom);

            if (SaveManager.Instance != null)
            {
                try
                {
                    RunSaveManager? rsm = AccessTools.FieldRefAccess<SaveManager, RunSaveManager>(SaveManager.Instance, "_runSaveManager");
                    if (rsm != null)
                    {
                        await rsm.SaveRun(prevRun, isMultiplayer: false);
                    }
                }
                catch (Exception sve)
                {
                    Log.Warn($"FloorHistory sync SaveRun failed: {sve.Message}");
                }
            }

            Log.Info($"FloorHistory: restored floor {target.DisplayFloor} (act={target.ActIndex}, visited={target.VisitedCount})");
            return (true, "");
        }
        catch (Exception e)
        {
            Log.Error($"FloorHistory.RestorePreviousFloorAsync failed: {e}");
            return (false, e.Message);
        }
        finally
        {
            if (fadedOut && NGame.Instance?.Transition != null)
            {
                try { await NGame.Instance.Transition.FadeIn(); } catch { }
            }
            IsRestoring = false;
        }
    }

    private static string HistoryFilePath()
    {
        if (string.IsNullOrEmpty(Entry.DataDir))
        {
            return "";
        }
        return Path.Combine(Entry.DataDir, "floor_history.json");
    }

    private static void EnsureLoadedFromDisk()
    {
        lock (LockObj)
        {
            EnsureLoadedFromDiskUnlocked();
        }
    }

    private static void EnsureLoadedFromDiskUnlocked()
    {
        if (_loadedFromDisk)
        {
            return;
        }
        _loadedFromDisk = true;
        try
        {
            string path = HistoryFilePath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return;
            }
            string raw = File.ReadAllText(path);
            PersistedHistory? data = JsonSerializer.Deserialize<PersistedHistory>(raw);
            if (data != null && data.Snapshots.Count > 0)
            {
                _activeRunStartTime = data.StartTime;
                Snapshots.Clear();
                Snapshots.AddRange(data.Snapshots.TakeLast(MaxSnapshots));
            }
        }
        catch (Exception e)
        {
            Log.Warn($"FloorHistory load failed: {e.Message}");
        }
    }

    private static void SaveToDiskUnlocked()
    {
        try
        {
            string path = HistoryFilePath();
            if (string.IsNullOrEmpty(path))
            {
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            PersistedHistory data = new PersistedHistory
            {
                StartTime = _activeRunStartTime,
                Snapshots = Snapshots.ToList(),
            };
            File.WriteAllText(path, JsonSerializer.Serialize(data));
        }
        catch (Exception e)
        {
            Log.Warn($"FloorHistory save failed: {e.Message}");
        }
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Saves;
using SpireAdvisor.Decisions;

namespace SpireAdvisor.Game;

/// <summary>
/// Temporary potion stash: move potions out of <see cref="Player"/> slots and back, nothing else.
/// <para>
/// The stash is memory-only (never written to disk) and it survives floor changes, but it is part of the run's state in
/// the sense that matters: reloading a save (SL) rolls it back to what it was when the current room was entered.
/// Without that rollback a stashed potion would come back twice - the belt is restored from the save while the stash
/// would still hold the copy - which is the "free potion" bug this class exists to avoid.
/// </para>
/// <para>
/// Moves potions via <see cref="Player.RemoveUsedPotionInternal"/> and <see cref="Player.AddPotionInternal"/>
/// without triggering discard relic hooks or history pollution.
/// </para>
/// </summary>
public static class PotionStash
{
    public sealed class StashedPotionItem
    {
        [JsonPropertyName("category")] public string Category { get; set; } = "";
        [JsonPropertyName("entry")] public string EntryName { get; set; } = "";
    }

    private const int MaxCheckpoints = 256;

    private static readonly object LockObj = new();
    private static readonly List<StashedPotionItem> Items = new();

    // Stash contents captured the first time each map position was entered in this run. A save is written when a room is
    // entered, so the checkpoint for a position is exactly the stash state that save represents.
    private static readonly Dictionary<long, List<StashedPotionItem>> Checkpoints = new();
    private static readonly List<long> CheckpointOrder = new();

    private static RunState? _activeRun;
    private static ulong _activeSeed;
    private static long _activeKey = long.MinValue;

    public static int Revision { get; private set; }

    /// <summary>
    /// Called once per scan frame. Detects a save/load (SL) - which restores into a fresh <see cref="RunState"/> - and
    /// rolls the stash back to the checkpoint of the position being re-entered.
    /// </summary>
    public static void SyncRun(RunState? run)
    {
        lock (LockObj)
        {
            SyncRunUnlocked(run);
        }
    }

    private static void SyncRunUnlocked(RunState? run)
    {
        if (run == null)
        {
            if (_activeRun != null || Items.Count > 0 || Checkpoints.Count > 0)
            {
                Items.Clear();
                Checkpoints.Clear();
                CheckpointOrder.Clear();
                _activeRun = null;
                _activeSeed = 0;
                _activeKey = long.MinValue;
                Revision++;
            }
            return;
        }

        ulong seed;
        try
        {
            seed = run.Rng.Seed;
        }
        catch
        {
            return;
        }

        long key;
        try
        {
            int act = run.CurrentActIndex;
            int visited = run.VisitedMapCoords?.Count ?? 0;
            key = ((long)act << 32) | (uint)visited;
        }
        catch
        {
            return;
        }

        if (_activeRun == null || seed != _activeSeed)
        {
            Items.Clear();
            Checkpoints.Clear();
            CheckpointOrder.Clear();
            _activeSeed = seed;
            _activeRun = run;
            _activeKey = long.MinValue;
            Revision++;
            CheckpointAt(key);
            _activeKey = key;
            return;
        }

        // The game restores a save into a brand-new RunState instance. That is the moment to undo whatever the player did
        // to the stash since that save was written.
        bool reloaded = !ReferenceEquals(run, _activeRun);
        _activeRun = run;

        if (reloaded)
        {
            int before = Items.Count;
            Items.Clear();
            if (Checkpoints.TryGetValue(key, out List<StashedPotionItem>? checkpoint))
            {
                Items.AddRange(checkpoint.Select(Clone));
            }
            _activeKey = key;
            Revision++;
            if (before != Items.Count)
            {
                Log.Info($"[PotionStash] reload: stash rolled back to {Items.Count} item(s) for the room being re-entered");
            }
            return;
        }

        if (key != _activeKey)
        {
            _activeKey = key;
            CheckpointAt(key);
        }
    }

    private static void CheckpointAt(long key)
    {
        if (Checkpoints.ContainsKey(key))
        {
            return;
        }
        Checkpoints[key] = Items.Select(Clone).ToList();
        CheckpointOrder.Add(key);
        while (CheckpointOrder.Count > MaxCheckpoints)
        {
            Checkpoints.Remove(CheckpointOrder[0]);
            CheckpointOrder.RemoveAt(0);
        }
    }

    private static StashedPotionItem Clone(StashedPotionItem x)
        => new() { Category = x.Category, EntryName = x.EntryName };

    public static IReadOnlyList<StashedPotionItem> GetItems()
    {
        lock (LockObj)
        {
            return Items.Select(Clone).ToList();
        }
    }

    public static bool TryResolvePreview(StashedPotionItem item, out PotionModel? model)
    {
        model = null;
        if (string.IsNullOrEmpty(item.Category) || string.IsNullOrEmpty(item.EntryName))
        {
            return false;
        }
        try
        {
            ModelId id = new ModelId(item.Category, item.EntryName);
            PotionModel canonical = SaveUtil.PotionOrDeprecated(id);
            model = canonical.ToMutable();
            return model != null;
        }
        catch
        {
            return false;
        }
    }

    public static (bool ok, string message) StashSlot(Player? player, int slotIndex)
    {
        bool zh = Labels.Chinese;
        if (player == null)
        {
            return (false, zh ? "未在对局中" : "Not in a run");
        }
        IReadOnlyList<PotionModel?> slots = player.PotionSlots;
        if (slotIndex < 0 || slotIndex >= slots.Count)
        {
            return (false, zh ? "无效药水栏位" : "Invalid potion slot");
        }
        PotionModel? potion = slots[slotIndex];
        if (potion == null)
        {
            return (false, zh ? "该栏位没有药水" : "Slot is empty");
        }

        try
        {
            ModelId id = potion.Id;
            if (string.IsNullOrEmpty(id.Category) || string.IsNullOrEmpty(id.Entry))
            {
                return (false, zh ? "药水标识无效" : "Invalid potion id");
            }

            string title = potion.Title.GetFormattedText();
            player.RemoveUsedPotionInternal(potion);

            lock (LockObj)
            {
                Items.Add(new StashedPotionItem { Category = id.Category, EntryName = id.Entry });
                Revision++;
            }

            return (true, zh ? $"已暂存 {title}" : $"Stashed {title}");
        }
        catch (Exception e)
        {
            Log.Warn($"PotionStash.StashSlot failed: {e.Message}");
            return (false, e.Message);
        }
    }

    public static (int count, string message) StashAll(Player? player)
    {
        bool zh = Labels.Chinese;
        if (player == null)
        {
            return (0, zh ? "未在对局中" : "Not in a run");
        }
        int stashed = 0;
        IReadOnlyList<PotionModel?> slots = player.PotionSlots;
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i] != null)
            {
                (bool ok, _) = StashSlot(player, i);
                if (ok)
                {
                    stashed++;
                }
            }
        }
        return stashed > 0
            ? (stashed, zh ? $"已暂存 {stashed} 瓶药水" : $"Stashed {stashed} potion(s)")
            : (0, zh ? "没有可暂存的药水" : "No potions to stash");
    }

    public static (bool ok, string message) RetrieveAt(Player? player, int stashIndex)
    {
        bool zh = Labels.Chinese;
        if (player == null)
        {
            return (false, zh ? "未在对局中" : "Not in a run");
        }

        int emptySlot = FindFirstEmptySlot(player);
        if (emptySlot < 0)
        {
            return (false, zh ? "药水栏已满，请先使用或暂存一瓶" : "Potion belt full");
        }

        StashedPotionItem? target;
        lock (LockObj)
        {
            if (stashIndex < 0 || stashIndex >= Items.Count)
            {
                return (false, zh ? "暂存项不存在" : "Stashed item missing");
            }
            target = Items[stashIndex];
        }

        try
        {
            if (!TryResolvePreview(target, out PotionModel? potion) || potion == null)
            {
                return (false, zh ? "药水数据无效" : "Invalid potion data");
            }
            PotionProcureResult addRes = player.AddPotionInternal(potion, emptySlot, silent: false);
            if (!addRes.success)
            {
                return (false, zh ? "放入药水栏失败" : "Failed to restore potion");
            }

            lock (LockObj)
            {
                if (stashIndex >= 0
                    && stashIndex < Items.Count
                    && Items[stashIndex].Category == target.Category
                    && Items[stashIndex].EntryName == target.EntryName)
                {
                    Items.RemoveAt(stashIndex);
                    Revision++;
                }
            }

            string title = potion.Title.GetFormattedText();
            return (true, zh ? $"已取回 {title}" : $"Retrieved {title}");
        }
        catch (Exception e)
        {
            Log.Warn($"PotionStash.RetrieveAt failed: {e.Message}");
            return (false, e.Message);
        }
    }

    private static int FindFirstEmptySlot(Player player)
    {
        IReadOnlyList<PotionModel?> slots = player.PotionSlots;
        for (int i = 0; i < slots.Count; i++)
        {
            if (slots[i] == null)
            {
                return i;
            }
        }
        return -1;
    }
}

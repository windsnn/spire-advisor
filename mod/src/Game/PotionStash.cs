using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using MegaCrit.Sts2.Core.Entities.Players;
using MegaCrit.Sts2.Core.Entities.Potions;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Saves;
using SpireAdvisor.Decisions;

namespace SpireAdvisor.Game;

/// <summary>
/// Temporary potion stash attached to the current solo run and synchronized with
/// <see cref="FloorHistory"/> snapshots so rewinding a floor also restores its stash state.
/// Moves potions into and out of <see cref="Player"/> slots via <see cref="Player.RemoveUsedPotionInternal"/>
/// and <see cref="Player.AddPotionInternal"/> without triggering discard relic hooks or history pollution.
/// </summary>
public static class PotionStash
{
    public sealed class StashedPotionItem
    {
        [JsonPropertyName("category")] public string Category { get; set; } = "";
        [JsonPropertyName("entry")] public string EntryName { get; set; } = "";
    }

    private sealed class PersistedStash
    {
        [JsonPropertyName("start_time")] public long StartTime { get; set; }
        [JsonPropertyName("items")] public List<StashedPotionItem> Items { get; set; } = new();
    }

    private static readonly object LockObj = new();
    private static readonly List<StashedPotionItem> Items = new();
    private static long _activeRunStartTime;
    private static bool _loadedFromDisk;

    public static int Revision { get; private set; }

    public static void BindRunStartTime(long startTime)
    {
        if (startTime <= 0)
        {
            return;
        }
        lock (LockObj)
        {
            EnsureLoadedFromDiskUnlocked();
            if (_activeRunStartTime != startTime)
            {
                _activeRunStartTime = startTime;
                Items.Clear();
                Revision++;
                SaveToDiskUnlocked();
            }
        }
    }

    public static IReadOnlyList<StashedPotionItem> GetItems()
    {
        lock (LockObj)
        {
            EnsureLoadedFromDiskUnlocked();
            return Items.Select(x => new StashedPotionItem { Category = x.Category, EntryName = x.EntryName }).ToList();
        }
    }

    public static string ExportJson()
    {
        lock (LockObj)
        {
            EnsureLoadedFromDiskUnlocked();
            return JsonSerializer.Serialize(Items);
        }
    }

    public static void ImportJson(string json)
    {
        lock (LockObj)
        {
            Items.Clear();
            if (!string.IsNullOrWhiteSpace(json))
            {
                try
                {
                    List<StashedPotionItem>? parsed = JsonSerializer.Deserialize<List<StashedPotionItem>>(json);
                    if (parsed != null)
                    {
                        Items.AddRange(parsed.Where(p => !string.IsNullOrEmpty(p.Category) && !string.IsNullOrEmpty(p.EntryName)));
                    }
                }
                catch (Exception e)
                {
                    Log.Warn($"PotionStash.ImportJson failed: {e.Message}");
                }
            }
            Revision++;
            SaveToDiskUnlocked();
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
                EnsureLoadedFromDiskUnlocked();
                Items.Add(new StashedPotionItem { Category = id.Category, EntryName = id.Entry });
                Revision++;
                SaveToDiskUnlocked();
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
            EnsureLoadedFromDiskUnlocked();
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
                    SaveToDiskUnlocked();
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

    private static string StashFilePath()
    {
        if (string.IsNullOrEmpty(Entry.DataDir))
        {
            return "";
        }
        return Path.Combine(Entry.DataDir, "potion_stash.json");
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
            string path = StashFilePath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
            {
                return;
            }
            string raw = File.ReadAllText(path);
            PersistedStash? data = JsonSerializer.Deserialize<PersistedStash>(raw);
            if (data != null && data.Items != null)
            {
                _activeRunStartTime = data.StartTime;
                Items.Clear();
                Items.AddRange(data.Items.Where(p => !string.IsNullOrEmpty(p.Category) && !string.IsNullOrEmpty(p.EntryName)));
            }
        }
        catch (Exception e)
        {
            Log.Warn($"PotionStash load failed: {e.Message}");
        }
    }

    private static void SaveToDiskUnlocked()
    {
        try
        {
            string path = StashFilePath();
            if (string.IsNullOrEmpty(path))
            {
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            PersistedStash data = new PersistedStash
            {
                StartTime = _activeRunStartTime,
                Items = Items.ToList(),
            };
            File.WriteAllText(path, JsonSerializer.Serialize(data));
        }
        catch (Exception e)
        {
            Log.Warn($"PotionStash save failed: {e.Message}");
        }
    }
}

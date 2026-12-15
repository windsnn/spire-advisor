using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Models;
using MegaCrit.Sts2.Core.Nodes.HoverTips;
using MegaCrit.Sts2.Core.Nodes.Screens.RunHistoryScreen;
using MegaCrit.Sts2.Core.Runs;
using MegaCrit.Sts2.Core.Runs.History;
using MegaCrit.Sts2.Core.Saves;
using MegaCrit.Sts2.Core.Saves.Runs;
using MegaCrit.Sts2.addons.mega_text;
using SpireAdvisor.Decisions;
using SpireAdvisor.Ui;

namespace SpireAdvisor.Game;

/// <summary>
/// Read-only Harmony hook that adds the saved AI weights to the native run-history hover tip, using the mod's
/// accent colour: the entry (map-node) weight + post-entry win rate next to the floor title, and one unified pass
/// that writes each saved weight after the exact history entry it belongs to. Reward / skipped rows are aligned
/// against the structured <see cref="PlayerMapPointHistoryEntry"/> in the same order the native tooltip renders
/// them, and event / rest lines are matched against the localized "Chose / Skipped {Choice}" pattern taken from the
/// tooltip itself, so there is no heuristic matching on rendered text. Entries with an explicit row (skip-all) have
/// no native history line and are appended as new tinted rows. Changes no game state, saves, or RNG.
/// </summary>
public static class HistoryWeightsTip
{
    public static int PatchCount { get; private set; }

    private const string EntryWeightNode = "AdvisorEntryWeight";
    private const string AppliedMeta = "advisor_weights_applied";
    private const string CardIconPath = "res://images/packed/sprite_fonts/card_icon.png";

    private static string _seed = "";
    private static int _floor;

    // Mod accent colour (same as the HUD's accent).
    private static Color ModColor => Hud.BetaAccent;
    private static string ModHex => ModColor.ToHtml(false);

    public static void Install(Harmony h)
    {
        MethodInfo? onFocus = AccessTools.Method(typeof(NMapPointHistoryEntry), "OnFocus", Type.EmptyTypes)
            ?? AccessTools.Method(typeof(NMapPointHistoryEntry), "OnFocus");
        if (onFocus != null)
        {
            h.Patch(onFocus, prefix: new HarmonyMethod(typeof(HistoryWeightsTip), nameof(OnFocusPrefix)));
            PatchCount++;
        }
        MethodInfo? populate = AccessTools.Method(typeof(NMapPointHistoryHoverTip), "PopulateRewardAndSkippedEntries")
            ?? AccessTools.Method(typeof(NMapPointHistoryHoverTip), "PopulateRewardAndSkippedEntries", new[] { typeof(PlayerMapPointHistoryEntry) });
        if (populate != null)
        {
            h.Patch(populate, postfix: new HarmonyMethod(typeof(HistoryWeightsTip), nameof(PopulatePostfix)));
            PatchCount++;
        }
    }

    /// <summary>Captures the run seed + floor of the history entry being hovered, before its tooltip is built.</summary>
    private static void OnFocusPrefix(NMapPointHistoryEntry __instance)
    {
        try
        {
            _seed = __instance._runHistory?.Seed ?? "";
            _floor = __instance.FloorNum;
        }
        catch (Exception e)
        {
            _seed = "";
            Log.Warn("history weights focus capture failed: " + e.Message);
        }
    }

    private static void PopulatePostfix(NMapPointHistoryHoverTip __instance)
    {
        try
        {
            if (string.IsNullOrEmpty(_seed) || !GodotObject.IsInstanceValid(__instance)) return;
            if (__instance.HasMeta(AppliedMeta)) return;
            __instance.SetMeta(AppliedMeta, true);

            int floor = __instance._floorNum > 0 ? __instance._floorNum : _floor;
            RunWeightsStore.FloorRecord? rec = RunWeightsStore.Lookup(_seed, floor);
            if (rec == null) return;

            bool zh = Labels.Chinese;
            TryRun("title", () => ApplyTitleWeight(__instance, rec, zh));
            TryRun("entries", () => ApplyEntryWeights(__instance, rec, zh));
        }
        catch (Exception e)
        {
            Log.Warn("history weights tooltip failed: " + e.Message);
        }
    }

    private static void TryRun(string part, Action action)
    {
        try
        {
            action();
        }
        catch (Exception e)
        {
            Log.Warn($"history weights {part} failed: {e.Message}");
        }
    }

    private static string Pct(double v) => (Math.Clamp(v, 0.0, 1.0) * 100.0).ToString("0.#") + "%";

    /// <summary>Entry weight + win rate in the mod colour right next to the "第N层" title.</summary>
    private static void ApplyTitleWeight(NMapPointHistoryHoverTip tip, RunWeightsStore.FloorRecord rec, bool zh)
    {
        if (rec.Map == null && !rec.Pwin.HasValue) return;
        MegaLabel? title = tip._titleLabel;
        if (title == null || !GodotObject.IsInstanceValid(title)) return;

        Label? label = title.GetNodeOrNull<Label>(EntryWeightNode);
        if (label == null)
        {
            label = new Label
            {
                Name = EntryWeightNode,
                MouseFilter = Control.MouseFilterEnum.Ignore,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
            };
            label.AddThemeColorOverride("font_color", ModColor);
            title.AddChild(label);
        }
        Font? font = title.GetThemeFont("font");
        int fontPx = title.GetThemeFontSize("font_size");
        if (font != null)
        {
            label.AddThemeFontOverride("font", font);
        }
        if (fontPx > 0)
        {
            label.AddThemeFontSizeOverride("font_size", fontPx);
        }

        // Every gap (title -> 进层, label -> value, group -> group) is the same single space in the
        // same font and size, so the indentation stays uniform regardless of which parts are present.
        var parts = new List<string>();
        if (rec.Map != null)
        {
            parts.Add(zh ? $"进层 {Pct(rec.Map.Prob)}" : $"Entry {Pct(rec.Map.Prob)}");
        }
        if (rec.Pwin.HasValue)
        {
            parts.Add(zh ? $"胜率 {Pct(rec.Pwin.Value)}" : $"Win {Pct(rec.Pwin.Value)}");
        }
        label.Text = string.Join(" ", parts);

        float titleWidth;
        try
        {
            titleWidth = font != null
                ? font.GetStringSize(title.Text, HorizontalAlignment.Left, -1, Math.Max(fontPx, 1)).X
                : title.GetMinimumSize().X;
        }
        catch
        {
            titleWidth = title.GetMinimumSize().X;
        }
        label.Position = new Vector2(titleWidth + SpaceWidth(font, fontPx), 0);
        label.Size = new Vector2(300, Math.Max(fontPx, 14) + 4);
    }

    private static float SpaceWidth(Font? font, int fontPx)
    {
        int px = Math.Max(fontPx, 1);
        if (font != null)
        {
            try
            {
                return font.GetStringSize(" ", HorizontalAlignment.Left, -1, px).X;
            }
            catch
            {
                // fall through to the estimate
            }
        }
        return px * 0.25f;
    }

    /// <summary>Writes every saved weight after the exact history entry it belongs to. Rows with an explicit
    /// <see cref="RunWeightsStore.WeightEntry.Row"/> (skip-all) are appended as new tinted entry rows.</summary>
    private static void ApplyEntryWeights(NMapPointHistoryHoverTip tip, RunWeightsStore.FloorRecord rec, bool zh)
    {
        if (rec.Entries == null || rec.Entries.Count == 0) return;

        // Skip-all (and any other row-only entries) have no native history line.
        var rowParts = new List<(string Row, List<string> Parts)>();
        var labelEntries = new List<RunWeightsStore.WeightEntry>();
        foreach (RunWeightsStore.WeightEntry entry in rec.Entries)
        {
            if (entry == null || string.IsNullOrEmpty(entry.Label)) continue;
            if (!string.IsNullOrEmpty(entry.Row))
            {
                List<string>? parts = null;
                foreach ((string row, List<string> existing) in rowParts)
                {
                    if (row == entry.Row)
                    {
                        parts = existing;
                        break;
                    }
                }
                if (parts == null)
                {
                    parts = new List<string>();
                    rowParts.Add((entry.Row, parts));
                }
                parts.Add(Pct(entry.Prob));
            }
            else
            {
                labelEntries.Add(entry);
            }
        }

        PlayerMapPointHistoryEntry? playerEntry = null;
        try
        {
            playerEntry = tip._entry?.PlayerStats?.FirstOrDefault(e => e.PlayerId == tip._playerId);
        }
        catch
        {
            // fall through: without the structured entry only the skip-all row is applied
        }

        if (playerEntry != null && labelEntries.Count > 0)
        {
            var pool = new LabelPool(labelEntries);
            ApplyRowListWeights(tip._rewardRows, BuildRewardTitles(tip, playerEntry), pool);
            ApplyRowListWeights(tip._skippedRows, BuildSkippedTitles(playerEntry), pool);
            ApplyActionChoiceWeights(tip, pool);
        }

        string skipTitle = zh ? "全跳 " : "Skip all ";
        foreach ((string row, List<string> parts) in rowParts)
        {
            if (parts.Count == 0) continue;
            string text = skipTitle + string.Join(" ", parts);
            if (row == "reward")
            {
                AppendEntryRow(tip._rewardRows, tip._rewardStatsContainer, text);
            }
            else if (row == "skipped")
            {
                AppendEntryRow(tip._skippedRows, tip._skippedStatsContainer, text);
            }
        }
    }

    /// <summary>One weight per label, consumed once, so duplicate entry names attach in order.</summary>
    private sealed class LabelPool
    {
        private readonly Dictionary<string, Queue<RunWeightsStore.WeightEntry>> _map = new();

        public LabelPool(IEnumerable<RunWeightsStore.WeightEntry> entries)
        {
            foreach (RunWeightsStore.WeightEntry e in entries)
            {
                if (!_map.TryGetValue(e.Label, out Queue<RunWeightsStore.WeightEntry>? q))
                {
                    q = new Queue<RunWeightsStore.WeightEntry>();
                    _map[e.Label] = q;
                }
                q.Enqueue(e);
            }
        }

        public bool TryTake(string label, out RunWeightsStore.WeightEntry entry)
        {
            if (_map.TryGetValue(label, out Queue<RunWeightsStore.WeightEntry>? q) && q.Count > 0)
            {
                entry = q.Dequeue();
                return true;
            }
            entry = null!;
            return false;
        }
    }

    // ---- Reward / skipped lists: aligned with the structured history entry list ------------------------------

    /// <summary>Titles of the native reward-list entries, in the exact iteration order of
    /// NMapPointHistoryHoverTip.PopulateRewardAndSkippedEntries. Null marks entries that never carry a weight.</summary>
    private static List<string?> BuildRewardTitles(NMapPointHistoryHoverTip tip, PlayerMapPointHistoryEntry e)
    {
        var titles = new List<string?>();
        if (tip.ShowGold && e.GoldGained > 0) titles.Add(null);
        foreach (BlitzMerchantHistoryEntry b in e.BlitzMerchantChoices)
        {
            if (b.wasPicked) titles.Add(null);
        }
        foreach (SerializableCard c in e.CardsGained) titles.Add(SerializableCardTitle(c));
        foreach (ModelChoiceHistoryEntry r in e.RelicChoices)
        {
            if (r.wasPicked) titles.Add(RelicTitle(r.choice));
        }
        foreach (ModelChoiceHistoryEntry p in e.PotionChoices)
        {
            if (p.wasPicked) titles.Add(PotionTitle(p.choice));
        }
        foreach (SerializableCard c in e.CardsRemoved) titles.Add(SerializableCardTitle(c));
        foreach (ModelId id in e.RelicsRemoved) titles.Add(RelicTitle(id));
        foreach (ModelId id in e.UpgradedCards) titles.Add(CardTitle(id));
        foreach (ModelId id in e.DowngradedCards) titles.Add(CardTitle(id));
        foreach (CardEnchantmentHistoryEntry en in e.CardsEnchanted) titles.Add(SerializableCardTitle(en.Card));
        foreach (CardTransformationHistoryEntry tr in e.CardsTransformed) titles.Add(SerializableCardTitle(tr.OriginalCard));
        return titles;
    }

    /// <summary>Titles of the native skipped-list entries, in the exact iteration order of
    /// NMapPointHistoryHoverTip.PopulateRewardAndSkippedEntries.</summary>
    private static List<string?> BuildSkippedTitles(PlayerMapPointHistoryEntry e)
    {
        var titles = new List<string?>();
        foreach (BlitzMerchantHistoryEntry b in e.BlitzMerchantChoices)
        {
            if (!b.wasPicked) titles.Add(null);
        }
        foreach (CardChoiceHistoryEntry c in e.CardChoices)
        {
            if (!c.wasPicked) titles.Add(SerializableCardTitle(c.Card));
        }
        foreach (ModelChoiceHistoryEntry r in e.RelicChoices)
        {
            if (!r.wasPicked) titles.Add(RelicTitle(r.choice));
        }
        foreach (ModelChoiceHistoryEntry p in e.PotionChoices)
        {
            if (!p.wasPicked) titles.Add(PotionTitle(p.choice));
        }
        return titles;
    }

    /// <summary>Native formats entries as "\t" + entry + "\n" per list item, split across the row labels in order.
    /// So the flattened lines of <paramref name="rows"/> correspond one-to-one with the structured titles. We insert
    /// each weight right after the entry's own title (which starts right after its icon), never by string search.</summary>
    private static void ApplyRowListWeights(List<RichTextLabel>? rows, List<string?> titles, LabelPool pool)
    {
        if (rows == null || rows.Count == 0 || titles.Count == 0) return;

        var lines = new List<(RichTextLabel Row, int Start, int End)>();
        foreach (RichTextLabel row in rows)
        {
            if (row == null || !GodotObject.IsInstanceValid(row)) continue;
            string text = row.Text ?? "";
            int pos = 0;
            while (pos <= text.Length)
            {
                int nl = text.IndexOf('\n', pos);
                int end = nl < 0 ? text.Length : nl;
                if (end > pos) lines.Add((row, pos, end));
                if (nl < 0) break;
                pos = nl + 1;
            }
        }
        if (lines.Count != titles.Count) return;

        // Back to front so earlier offsets in the same row stay valid after later insertions.
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            string? title = titles[i];
            if (string.IsNullOrEmpty(title)) continue;
            if (!pool.TryTake(title, out RunWeightsStore.WeightEntry entry)) continue;

            (RichTextLabel row, int start, int end) = lines[i];
            string text = row.Text ?? "";
            int ts = start;
            while (ts < end && (text[ts] == '\t' || text[ts] == ' ')) ts++;
            int imgEnd = ts < end ? text.IndexOf("[/img]", ts, end - ts, StringComparison.Ordinal) : -1;
            if (imgEnd >= 0) ts = imgEnd + 6;
            if (ts + title.Length > end) continue;
            if (string.CompareOrdinal(text, ts, title, 0, title.Length) != 0) continue;

            string suffix = row.BbcodeEnabled ? $" [color=#{ModHex}]{Pct(entry.Prob)}[/color]" : $" {Pct(entry.Prob)}";
            int insertAt = ts + title.Length;
            row.Text = text.Substring(0, insertAt) + suffix + text.Substring(insertAt);
        }
    }

    private static string? SerializableCardTitle(SerializableCard card)
    {
        try
        {
            return CardModel.FromSerializable(card).Title;
        }
        catch
        {
            return null;
        }
    }

    private static string? CardTitle(ModelId id)
    {
        try
        {
            return SaveUtil.CardOrDeprecated(id).Title;
        }
        catch
        {
            return null;
        }
    }

    private static string? RelicTitle(ModelId id)
    {
        try
        {
            return LocText(SaveUtil.RelicOrDeprecated(id).Title);
        }
        catch
        {
            return null;
        }
    }

    private static string? PotionTitle(ModelId id)
    {
        try
        {
            return LocText(SaveUtil.PotionOrDeprecated(id).Title);
        }
        catch
        {
            return null;
        }
    }

    private static string? LocText(LocString? loc)
    {
        if (loc == null) return null;
        try
        {
            string? t = loc.GetFormattedText();
            if (!string.IsNullOrWhiteSpace(t)) return t;
        }
        catch
        {
            // fall through to the raw text
        }
        try
        {
            return loc.GetRawText();
        }
        catch
        {
            return null;
        }
    }

    // ---- Action-stats choice lines: matched against the game's own Chose / Skipped pattern -------------------

    /// <summary>
    /// Matches every tab-prefixed stats line that equals the localized "Chose {Choice}" / "Skipped {Choice}"
    /// template filled with an exact weight label. The template comes from the tooltip's own LocStrings, so there is
    /// no hardcoded wording; an exact full-line match means e.g. "观察" cannot match another option name.
    /// </summary>
    private static void ApplyActionChoiceWeights(NMapPointHistoryHoverTip tip, LabelPool pool)
    {
        RichTextLabel? stats = tip._actionStats;
        if (stats == null || !GodotObject.IsInstanceValid(stats)) return;
        string text = stats.Text ?? "";
        if (text.Length == 0) return;

        (string Prefix, string Suffix) chose = ChoiceAffixes(tip._chose);
        (string Prefix, string Suffix) skipped = ChoiceAffixes(tip._skipped);
        if (chose.Prefix.Length == 0 && skipped.Prefix.Length == 0) return;

        string[] lines = text.Split('\n');
        bool changed = false;
        for (int li = 0; li < lines.Length; li++)
        {
            string line = lines[li];
            if (line.Length < 2 || line[0] != '\t') continue;
            int contentStart = 1;
            while (contentStart < line.Length && line[contentStart] == ' ') contentStart++;
            string content = line.Substring(contentStart);

            foreach ((string Prefix, string Suffix) affix in new[] { chose, skipped })
            {
                if (affix.Prefix.Length == 0) continue;
                if (!content.StartsWith(affix.Prefix, StringComparison.Ordinal)) continue;
                if (!content.EndsWith(affix.Suffix, StringComparison.Ordinal)) continue;
                int coreStart = affix.Prefix.Length;
                int coreEnd = content.Length - affix.Suffix.Length;
                if (coreEnd <= coreStart) continue;
                string choice = content.Substring(coreStart, coreEnd - coreStart);
                if (!pool.TryTake(choice, out RunWeightsStore.WeightEntry entry)) continue;

                string suffix = stats.BbcodeEnabled
                    ? $" [color=#{ModHex}]{Pct(entry.Prob)}[/color]"
                    : $" {Pct(entry.Prob)}";
                int insertAt = contentStart + coreEnd;
                lines[li] = line.Substring(0, insertAt) + suffix + line.Substring(insertAt);
                changed = true;
                break;
            }
        }
        if (changed) stats.Text = string.Join("\n", lines);
    }

    /// <summary>Splits a localized template such as "Chose {Choice}" into the text before and after the Choice
    /// placeholder. Uses the game's own localized pattern, never hardcoded strings.</summary>
    private static (string Prefix, string Suffix) ChoiceAffixes(LocString? template)
    {
        if (template == null) return ("", "");
        string raw;
        try
        {
            raw = template.GetRawText() ?? "";
        }
        catch
        {
            return ("", "");
        }
        int open = raw.IndexOf('{');
        if (open < 0) return ("", "");
        int close = raw.IndexOf('}', open + 1);
        if (close < 0) return ("", "");
        return (raw.Substring(0, open), raw.Substring(close + 1));
    }

    /// <summary>Appends a native-style entry to the last visible row of the list, using the same tab/newline layout
    /// as PopulateRewardAndSkippedEntries. The icon sits flush against the text with no separator space so the
    /// horizontal offset matches native rows such as "破灭 0.4%".</summary>
    private static void AppendEntryRow(List<RichTextLabel>? rows, Control? container, string text)
    {
        if (rows == null || rows.Count == 0) return;
        RichTextLabel? row = null;
        foreach (RichTextLabel candidate in rows)
        {
            if (candidate == null || !GodotObject.IsInstanceValid(candidate) || !candidate.Visible) continue;
            row = candidate;
        }
        if (row == null)
        {
            row = rows[0];
            if (row == null || !GodotObject.IsInstanceValid(row)) return;
        }

        string entry = row.BbcodeEnabled
            ? $"[img color=#{ModHex} align=top]{CardIconPath}[/img][color=#{ModHex}]{text}[/color]"
            : text;
        string current = row.Text ?? "";
        row.Text = current.Trim().Length > 0 ? current + "\n\t" + entry : "\t" + entry;

        if (container != null && GodotObject.IsInstanceValid(container))
        {
            container.Visible = true;
        }
    }
}

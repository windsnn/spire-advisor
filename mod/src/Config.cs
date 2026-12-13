using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpireAdvisor;

/// <summary>
/// A user-saved timing &amp; scan speed template persisted inside <see cref="Config.CustomSpeedPresets"/>.
/// </summary>
public sealed class CustomSpeedPreset
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("scan_interval_ms")] public int ScanIntervalMs { get; set; } = 100;
    [JsonPropertyName("autoplay_delay_combat_card_ms")] public int AutoplayDelayCombatCardMs { get; set; } = 650;
    [JsonPropertyName("autoplay_delay_combat_end_turn_ms")] public int AutoplayDelayCombatEndTurnMs { get; set; } = 800;
    [JsonPropertyName("autoplay_delay_map_ms")] public int AutoplayDelayMapMs { get; set; } = 1500;
    [JsonPropertyName("autoplay_delay_macro_ms")] public int AutoplayDelayMacroMs { get; set; } = 1500;
    [JsonPropertyName("autoplay_delay_card_select_ms")] public int AutoplayDelayCardSelectMs { get; set; } = 900;
    [JsonPropertyName("autoplay_delay_shop_open_ms")] public int AutoplayDelayShopOpenMs { get; set; } = 800;
    [JsonPropertyName("autoplay_delay_auto_proceed_ms")] public int AutoplayDelayAutoProceedMs { get; set; } = 500;
    [JsonPropertyName("autoplay_delay_game_over_ms")] public int AutoplayDelayGameOverMs { get; set; } = 4000;
    [JsonPropertyName("autoplay_delay_menu_start_ms")] public int AutoplayDelayMenuStartMs { get; set; } = 2500;
    [JsonPropertyName("autoplay_hover_clear_ms")] public int AutoplayHoverClearMs { get; set; } = 1000;
    [JsonPropertyName("autoplay_double_click_guard_ms")] public int AutoplayDoubleClickGuardMs { get; set; } = 3500;

    public void Clamp()
    {
        Name = (Name ?? "").Trim();
        if (Name.Length > 24)
        {
            Name = Name.Substring(0, 24).Trim();
        }
        ScanIntervalMs = Math.Clamp(ScanIntervalMs, 30, 2000);
        AutoplayDelayCombatCardMs = Math.Clamp(AutoplayDelayCombatCardMs, 50, 15000);
        AutoplayDelayCombatEndTurnMs = Math.Clamp(AutoplayDelayCombatEndTurnMs, 50, 15000);
        AutoplayDelayMapMs = Math.Clamp(AutoplayDelayMapMs, 50, 30000);
        AutoplayDelayMacroMs = Math.Clamp(AutoplayDelayMacroMs, 50, 30000);
        AutoplayDelayCardSelectMs = Math.Clamp(AutoplayDelayCardSelectMs, 50, 15000);
        AutoplayDelayShopOpenMs = Math.Clamp(AutoplayDelayShopOpenMs, 600, 15000);
        AutoplayDelayAutoProceedMs = Math.Clamp(AutoplayDelayAutoProceedMs, 50, 15000);
        AutoplayDelayGameOverMs = Math.Clamp(AutoplayDelayGameOverMs, 500, 30000);
        AutoplayDelayMenuStartMs = Math.Clamp(AutoplayDelayMenuStartMs, 500, 30000);
        AutoplayHoverClearMs = Math.Clamp(AutoplayHoverClearMs, 0, 10000);
        AutoplayDoubleClickGuardMs = Math.Clamp(AutoplayDoubleClickGuardMs, 500, 15000);
    }
}

/// <summary>
/// User configuration (SpireAdvisor.config.json), auto-generated with safe defaults on first launch.
/// Stored next to SpireAdvisorPlus.dll for local installs, or in %LOCALAPPDATA%\SpireAdvisor (~/Library/Application Support/SpireAdvisor
/// on macOS) when loaded from Steam Workshop so Workshop updates never overwrite user settings.
/// </summary>
public sealed class Config
{
    /// <summary>Takeover / highlight scope covering the whole run (combat and everything else).</summary>
    public const string ScopeAll = "ALL";

    /// <summary>Scope covering combat decisions only (playing cards, potions, ending the turn).</summary>
    public const string ScopeCombat = "COMBAT";

    /// <summary>Scope covering every decision except combat (map, rewards, shop, events, rest, card picks outside combat).</summary>
    public const string ScopeOutside = "OUTSIDE";

    [JsonPropertyName("server_host")] public string ServerHost { get; set; } = "127.0.0.1";
    [JsonPropertyName("server_port")] public int ServerPort { get; set; } = 47800;
    [JsonPropertyName("auto_manage_server")] public bool AutoManageServer { get; set; } = true;
    [JsonPropertyName("models_dir")] public string ModelsDir { get; set; } = "";
    [JsonPropertyName("selected_model")] public string SelectedModel { get; set; } = "auto";
    [JsonPropertyName("server_device")] public string ServerDevice { get; set; } = "auto";
    [JsonPropertyName("server_python")] public string ServerPython { get; set; } = "";
    [JsonPropertyName("language")] public string Language { get; set; } = "auto";
    [JsonPropertyName("scan_interval_ms")] public int ScanIntervalMs { get; set; } = 100;
    [JsonPropertyName("top_n")] public int TopN { get; set; } = 8;
    [JsonPropertyName("top_p")] public float TopP { get; set; } = 1.0f;
    [JsonPropertyName("show_combat_extra_rows")] public bool ShowCombatExtraRows { get; set; } = true;

    // ---- Hotkeys (Godot Key enum names) ----
    [JsonPropertyName("highlight_key")] public string HighlightKey { get; set; } = "F6";
    [JsonPropertyName("detail_key")] public string DetailKey { get; set; } = "F7";
    [JsonPropertyName("toggle_key")] public string ToggleKey { get; set; } = "F8";
    [JsonPropertyName("assist_key")] public string AssistKey { get; set; } = "F9";
    [JsonPropertyName("autoplay_key")] public string AutoplayKey { get; set; } = "F10";
    [JsonPropertyName("settings_key")] public string SettingsKey { get; set; } = "F11";

    // ---- In-Game Highlight & Single-Step Assist ----
    // Scope of the on-screen action highlights (the F6 hotkey / "highlight_enabled" still switches them on & off):
    //   "ALL" = combat + everywhere else, "COMBAT" = combat screens only, "OUTSIDE" = everything but combat.
    [JsonPropertyName("highlight_enabled")] public bool HighlightEnabled { get; set; } = true;
    [JsonPropertyName("highlight_mode")] public string HighlightMode { get; set; } = ScopeAll;
    [JsonPropertyName("highlight_top_k")] public int HighlightTopK { get; set; } = 3;
    [JsonPropertyName("assist_click_enabled")] public bool AssistClickEnabled { get; set; } = false;

    // ---- Watchable Auto-Play (ALL OFF by default; press F10 in-game to toggle) ----
    // Takeover scope: "ALL" = whole run, "COMBAT" = combat only, "OUTSIDE" = everything but combat
    // (map, rewards, shop, events, rest, and the auto-restart / main-menu driving that starts runs).
    [JsonPropertyName("autoplay_enabled")] public bool AutoplayEnabled { get; set; } = false;
    [JsonPropertyName("autoplay_mode")] public string AutoplayMode { get; set; } = ScopeAll;
    [JsonPropertyName("autoplay_auto_restart")] public bool AutoplayAutoRestart { get; set; } = false;
    [JsonPropertyName("autoplay_game_mode")] public string AutoplayGameMode { get; set; } = "AUTO";
    [JsonPropertyName("autoplay_character")] public string AutoplayCharacter { get; set; } = "AUTO";
    [JsonPropertyName("autoplay_ascension")] public int AutoplayAscension { get; set; } = -1;
    [JsonPropertyName("autoplay_delay_combat_card_ms")] public int AutoplayDelayCombatCardMs { get; set; } = 650;
    [JsonPropertyName("autoplay_delay_combat_end_turn_ms")] public int AutoplayDelayCombatEndTurnMs { get; set; } = 800;
    [JsonPropertyName("autoplay_delay_map_ms")] public int AutoplayDelayMapMs { get; set; } = 1500;
    [JsonPropertyName("autoplay_delay_macro_ms")] public int AutoplayDelayMacroMs { get; set; } = 1500;
    [JsonPropertyName("autoplay_delay_card_select_ms")] public int AutoplayDelayCardSelectMs { get; set; } = 900;
    [JsonPropertyName("autoplay_delay_shop_open_ms")] public int AutoplayDelayShopOpenMs { get; set; } = 800;
    [JsonPropertyName("autoplay_delay_auto_proceed_ms")] public int AutoplayDelayAutoProceedMs { get; set; } = 500;
    [JsonPropertyName("autoplay_delay_game_over_ms")] public int AutoplayDelayGameOverMs { get; set; } = 4000;
    [JsonPropertyName("autoplay_delay_menu_start_ms")] public int AutoplayDelayMenuStartMs { get; set; } = 2500;
    [JsonPropertyName("autoplay_hover_clear_ms")] public int AutoplayHoverClearMs { get; set; } = 1000;
    [JsonPropertyName("autoplay_double_click_guard_ms")] public int AutoplayDoubleClickGuardMs { get; set; } = 3500;
    [JsonPropertyName("custom_speed_presets")] public List<CustomSpeedPreset> CustomSpeedPresets { get; set; } = new List<CustomSpeedPreset>();

    // Keep full FPS & background audio only while Auto-Play is active (never mutates game save prefs).
    [JsonPropertyName("background_keep_alive")] public bool BackgroundKeepAlive { get; set; } = true;

    // ---- Diagnostics & HUD Appearance ----
    [JsonPropertyName("log_decisions")] public bool LogDecisions { get; set; } = false;
    [JsonPropertyName("dump_frames")] public bool DumpFrames { get; set; } = false;
    [JsonPropertyName("hud_scale")] public float HudScale { get; set; } = 1.0f;
    [JsonPropertyName("hud_x")] public float HudX { get; set; } = -1;
    [JsonPropertyName("hud_y")] public float HudY { get; set; } = 132;
    [JsonPropertyName("start_visible")] public bool StartVisible { get; set; } = true;
    [JsonPropertyName("start_detailed")] public bool StartDetailed { get; set; } = false;
    [JsonPropertyName("hud_collapsed")] public bool HudCollapsed { get; set; } = false;
    [JsonPropertyName("show_topbar_winrate")] public bool ShowTopbarWinrate { get; set; } = true;
    [JsonPropertyName("show_combat_hp_loss")] public bool ShowCombatHpLoss { get; set; } = true;

    // HUD metric: how closely the player's own choices follow the model's policy (entropy-weighted, AI steps excluded).
    [JsonPropertyName("show_fit_rate")] public bool ShowFitRate { get; set; } = true;

    // Split fit rate on HUD: show separate Combat (tactics) and Macro (deckbuilding/pathing) fit metrics.
    [JsonPropertyName("show_detailed_fit")] public bool ShowDetailedFit { get; set; } = false;

    // Exact burst/in-flight fit capture (instant pre-input/action capture + FIFO Ask queue + async pending reply scoring).
    // Defaults to ON on desktop (PC/macOS/Linux) and OFF on Android mobile to avoid inference backlog on slower CPUs.
    [JsonPropertyName("precise_fit_capture")] public bool PreciseFitCapture { get; set; } = !OperatingSystem.IsAndroid();

    private static readonly JsonSerializerOptions Json = new JsonSerializerOptions { WriteIndented = true };

    public static string NormalizeLanguage(string? lang)
    {
        if (string.IsNullOrWhiteSpace(lang))
        {
            return "auto";
        }
        string low = lang.Trim().ToLowerInvariant();
        if (low is "zh" or "zhs" or "zht" or "zh-cn" or "zh_cn" or "zh-tw" or "zh_tw" or "chinese")
        {
            return "zh";
        }
        if (low is "en" or "eng" or "en-us" or "en_us" or "en-gb" or "en_gb" or "english")
        {
            return "en";
        }
        return "auto";
    }

    public static string NormalizeScope(string? scope)
    {
        if (string.IsNullOrWhiteSpace(scope))
        {
            return ScopeAll;
        }
        return scope.Trim().ToUpperInvariant() switch
        {
            "ALL" or "FULL" or "BOTH" => ScopeAll,
            "COMBAT" or "COMBAT_ONLY" => ScopeCombat,
            "OUTSIDE" or "NONCOMBAT" or "OUT_OF_COMBAT" => ScopeOutside,
            _ => ScopeAll,
        };
    }

    public static string NormalizeAutoplayGameMode(string? mode)
    {
        if (string.IsNullOrWhiteSpace(mode))
        {
            return "AUTO";
        }
        return mode.Trim().ToUpperInvariant() switch
        {
            "AUTO" => "AUTO",
            "STANDARD" => "STANDARD",
            "DREAD" => "DREAD",
            _ => "AUTO",
        };
    }

    public CustomSpeedPreset SaveOrUpdateCustomPreset(string name)
    {
        ClampTimings();
        string clean = (name ?? "").Trim();
        if (clean.Length > 24)
        {
            clean = clean.Substring(0, 24).Trim();
        }
        CustomSpeedPreset preset = new CustomSpeedPreset
        {
            Name = clean,
            ScanIntervalMs = ScanIntervalMs,
            AutoplayDelayCombatCardMs = AutoplayDelayCombatCardMs,
            AutoplayDelayCombatEndTurnMs = AutoplayDelayCombatEndTurnMs,
            AutoplayDelayMapMs = AutoplayDelayMapMs,
            AutoplayDelayMacroMs = AutoplayDelayMacroMs,
            AutoplayDelayCardSelectMs = AutoplayDelayCardSelectMs,
            AutoplayDelayShopOpenMs = AutoplayDelayShopOpenMs,
            AutoplayDelayAutoProceedMs = AutoplayDelayAutoProceedMs,
            AutoplayDelayGameOverMs = AutoplayDelayGameOverMs,
            AutoplayDelayMenuStartMs = AutoplayDelayMenuStartMs,
            AutoplayHoverClearMs = AutoplayHoverClearMs,
            AutoplayDoubleClickGuardMs = AutoplayDoubleClickGuardMs,
        };
        preset.Clamp();
        CustomSpeedPresets ??= new List<CustomSpeedPreset>();
        int idx = CustomSpeedPresets.FindIndex(p => string.Equals(p.Name, preset.Name, StringComparison.OrdinalIgnoreCase));
        if (idx >= 0)
        {
            CustomSpeedPresets[idx] = preset;
        }
        else
        {
            if (CustomSpeedPresets.Count >= 12)
            {
                CustomSpeedPresets.RemoveAt(0);
            }
            CustomSpeedPresets.Add(preset);
        }
        return preset;
    }

    public void ApplyCustomSpeedPreset(CustomSpeedPreset p)
    {
        if (p == null)
        {
            return;
        }
        p.Clamp();
        ScanIntervalMs = p.ScanIntervalMs;
        AutoplayDelayCombatCardMs = p.AutoplayDelayCombatCardMs;
        AutoplayDelayCombatEndTurnMs = p.AutoplayDelayCombatEndTurnMs;
        AutoplayDelayMapMs = p.AutoplayDelayMapMs;
        AutoplayDelayMacroMs = p.AutoplayDelayMacroMs;
        AutoplayDelayCardSelectMs = p.AutoplayDelayCardSelectMs;
        AutoplayDelayShopOpenMs = p.AutoplayDelayShopOpenMs;
        AutoplayDelayAutoProceedMs = p.AutoplayDelayAutoProceedMs;
        AutoplayDelayGameOverMs = p.AutoplayDelayGameOverMs;
        AutoplayDelayMenuStartMs = p.AutoplayDelayMenuStartMs;
        AutoplayHoverClearMs = p.AutoplayHoverClearMs;
        AutoplayDoubleClickGuardMs = p.AutoplayDoubleClickGuardMs;
        ClampTimings();
    }

    public bool DeleteCustomSpeedPreset(string name)
    {
        if (CustomSpeedPresets == null || string.IsNullOrWhiteSpace(name))
        {
            return false;
        }
        int removed = CustomSpeedPresets.RemoveAll(p => string.Equals(p.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));
        return removed > 0;
    }

    public void ClampTimings()
    {
        ServerHost = string.IsNullOrWhiteSpace(ServerHost) ? "127.0.0.1" : ServerHost.Trim();
        ServerPort = ServerPort is >= 1 and <= 65535 ? ServerPort : 47800;
        SelectedModel = string.IsNullOrWhiteSpace(SelectedModel) ? "auto" : SelectedModel.Trim();
        Language = NormalizeLanguage(Language);
        HudScale = float.IsFinite(HudScale) ? Math.Clamp(HudScale, 0.65f, 1.8f) : 1.0f;
        TopN = Math.Clamp(TopN, 1, 16);
        TopP = float.IsFinite(TopP) ? Math.Clamp(TopP, 0.50f, 1.0f) : 1.0f;
        if (TopP >= 0.999f)
        {
            TopP = 1.0f;
        }
        HighlightTopK = Math.Clamp(HighlightTopK, 0, 16);
        HighlightMode = NormalizeScope(HighlightMode);
        AutoplayMode = NormalizeScope(AutoplayMode);
        AutoplayGameMode = NormalizeAutoplayGameMode(AutoplayGameMode);
        AutoplayCharacter = string.IsNullOrWhiteSpace(AutoplayCharacter) ? "AUTO" : AutoplayCharacter.Trim().ToUpperInvariant();
        AutoplayAscension = Math.Clamp(AutoplayAscension, -1, 10);
        ScanIntervalMs = Math.Clamp(ScanIntervalMs, 30, 2000);
        AutoplayDelayCombatCardMs = Math.Clamp(AutoplayDelayCombatCardMs, 50, 15000);
        AutoplayDelayCombatEndTurnMs = Math.Clamp(AutoplayDelayCombatEndTurnMs, 50, 15000);
        AutoplayDelayMapMs = Math.Clamp(AutoplayDelayMapMs, 50, 30000);
        AutoplayDelayMacroMs = Math.Clamp(AutoplayDelayMacroMs, 50, 30000);
        AutoplayDelayCardSelectMs = Math.Clamp(AutoplayDelayCardSelectMs, 50, 15000);
        // NMerchantCard.DoRelicFlash runs a 0.4s tween after opening the shop; clamp >= 600ms to prevent NRE.
        AutoplayDelayShopOpenMs = Math.Clamp(AutoplayDelayShopOpenMs, 600, 15000);
        AutoplayDelayAutoProceedMs = Math.Clamp(AutoplayDelayAutoProceedMs, 50, 15000);
        AutoplayDelayGameOverMs = Math.Clamp(AutoplayDelayGameOverMs, 500, 30000);
        AutoplayDelayMenuStartMs = Math.Clamp(AutoplayDelayMenuStartMs, 500, 30000);
        AutoplayHoverClearMs = Math.Clamp(AutoplayHoverClearMs, 0, 10000);
        AutoplayDoubleClickGuardMs = Math.Clamp(AutoplayDoubleClickGuardMs, 500, 15000);
        CustomSpeedPresets ??= new List<CustomSpeedPreset>();
        List<CustomSpeedPreset> clean = new List<CustomSpeedPreset>(Math.Min(CustomSpeedPresets.Count, 12));
        for (int i = 0; i < CustomSpeedPresets.Count; i++)
        {
            CustomSpeedPreset? p = CustomSpeedPresets[i];
            if (p == null) continue;
            p.Clamp();
            if (string.IsNullOrEmpty(p.Name)) continue;
            int dup = clean.FindIndex(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
            if (dup >= 0) clean[dup] = p;
            else if (clean.Count < 12) clean.Add(p);
        }
        CustomSpeedPresets = clean;
    }

    public void ResetSettingsToDefaults()
    {
        Config d = new Config();
        SelectedModel = d.SelectedModel;
        Language = d.Language;
        HudScale = d.HudScale;
        TopN = d.TopN;
        TopP = d.TopP;
        ShowCombatExtraRows = d.ShowCombatExtraRows;
        HudCollapsed = d.HudCollapsed;
        ScanIntervalMs = d.ScanIntervalMs;
        HighlightEnabled = d.HighlightEnabled;
        HighlightMode = d.HighlightMode;
        HighlightTopK = d.HighlightTopK;
        AssistClickEnabled = d.AssistClickEnabled;
        ShowTopbarWinrate = d.ShowTopbarWinrate;
        ShowCombatHpLoss = d.ShowCombatHpLoss;
        ShowFitRate = d.ShowFitRate;
        ShowDetailedFit = d.ShowDetailedFit;
        PreciseFitCapture = d.PreciseFitCapture;
        AutoplayAutoRestart = d.AutoplayAutoRestart;
        AutoplayMode = d.AutoplayMode;
        AutoplayGameMode = d.AutoplayGameMode;
        AutoplayCharacter = d.AutoplayCharacter;
        AutoplayAscension = d.AutoplayAscension;
        BackgroundKeepAlive = d.BackgroundKeepAlive;
        AutoplayDelayCombatCardMs = d.AutoplayDelayCombatCardMs;
        AutoplayDelayCombatEndTurnMs = d.AutoplayDelayCombatEndTurnMs;
        AutoplayDelayMapMs = d.AutoplayDelayMapMs;
        AutoplayDelayMacroMs = d.AutoplayDelayMacroMs;
        AutoplayDelayCardSelectMs = d.AutoplayDelayCardSelectMs;
        AutoplayDelayShopOpenMs = d.AutoplayDelayShopOpenMs;
        AutoplayDelayAutoProceedMs = d.AutoplayDelayAutoProceedMs;
        AutoplayDelayGameOverMs = d.AutoplayDelayGameOverMs;
        AutoplayDelayMenuStartMs = d.AutoplayDelayMenuStartMs;
        AutoplayHoverClearMs = d.AutoplayHoverClearMs;
        AutoplayDoubleClickGuardMs = d.AutoplayDoubleClickGuardMs;
        // Note: CustomSpeedPresets is intentionally preserved on Reset Defaults (users manage them individually).
    }

    public static Config Load(string path)
    {
        if (!File.Exists(path))
        {
            Config c = new Config();
            c.Save(path);
            return c;
        }
        Config loaded = JsonSerializer.Deserialize<Config>(File.ReadAllText(path)) ?? throw new InvalidDataException("empty config " + path);
        loaded.ClampTimings();
        return loaded;
    }

    public void Save(string path)
    {
        string? dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, Json));
        File.Move(tmp, path, overwrite: true);
    }
}

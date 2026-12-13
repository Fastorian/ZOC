using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zoc.Core;

/// <summary>
/// Настройки ZOC. Имена полей совпадают с python-версией (settings.json),
/// чтобы можно было продолжить работу с существующим файлом.
/// </summary>
public sealed class AppSettings
{
    [JsonPropertyName("zapret_dir")] public string ZapretDir { get; set; } = "";
    [JsonPropertyName("timeout")] public int Timeout { get; set; } = 6;
    [JsonPropertyName("deep_check")] public bool DeepCheck { get; set; }
    [JsonPropertyName("baseline_check")] public bool BaselineCheck { get; set; } = true;
    [JsonPropertyName("target_preset")] public string TargetPreset { get; set; } =
        "Быстрый набор (популярные сервисы)";

    [JsonPropertyName("window_geometry")] public string WindowGeometry { get; set; } = "1600x900";
    [JsonPropertyName("window_left")] public double? WindowLeft { get; set; }
    [JsonPropertyName("window_top")] public double? WindowTop { get; set; }
    [JsonPropertyName("window_geometry_compact")] public string WindowGeometryCompact { get; set; } = "";
    [JsonPropertyName("log_expanded")] public bool LogExpanded { get; set; }
    [JsonPropertyName("journal_hidden")] public bool JournalHidden { get; set; }
    [JsonPropertyName("sidebar_collapsed")] public bool SidebarCollapsed { get; set; }
    [JsonPropertyName("warp_mode")] public string WarpMode { get; set; } = "Только трафик";
    [JsonPropertyName("warp_protocol")] public string WarpProtocol { get; set; } = "auto";

    [JsonPropertyName("tg_host")] public string TelegramHost { get; set; } = "127.0.0.1";
    [JsonPropertyName("tg_port")] public int TelegramPort { get; set; } = 1443;
    [JsonPropertyName("tg_secret")] public string TelegramSecret { get; set; } = "";
    [JsonPropertyName("tg_dc_ips")] public string TelegramDcIps { get; set; } =
        "2:149.154.167.220\n4:149.154.167.220";
    [JsonPropertyName("tg_verbose")] public bool TelegramVerbose { get; set; }
    [JsonPropertyName("tg_buf_kb")] public int TelegramBufferKb { get; set; } = 256;
    [JsonPropertyName("tg_pool_size")] public int TelegramPoolSize { get; set; } = 4;
    [JsonPropertyName("tg_cfproxy")] public bool TelegramCfProxy { get; set; } = true;
    [JsonPropertyName("tg_h2")] public bool TelegramH2 { get; set; } = true;
    [JsonPropertyName("tg_no_secure")] public bool TelegramNoSecure { get; set; }
    [JsonPropertyName("tg_fake_tls")] public string TelegramFakeTls { get; set; } = "";
    [JsonPropertyName("tg_force_test_dc")] public bool TelegramForceTestDc { get; set; }
    [JsonPropertyName("tg_proxy_protocol")] public bool TelegramProxyProtocol { get; set; }
    [JsonPropertyName("tg_cf_domains")] public string TelegramCfDomains { get; set; } = "";
    [JsonPropertyName("tg_worker_domains")] public string TelegramWorkerDomains { get; set; } = "";
    [JsonPropertyName("tg_log_mb")] public int TelegramLogMaxMb { get; set; } = 5;
    [JsonPropertyName("tg_autostart")] public bool TelegramAutoStart { get; set; } = true;
    [JsonPropertyName("tg_service")] public bool TelegramService { get; set; }

    [JsonPropertyName("music_service")] public string MusicService { get; set; } = "vk";
    [JsonPropertyName("yandex_api_key")] public string YandexApiKey { get; set; } = "";
    [JsonPropertyName("yandex_oauth")] public string YandexOAuth { get; set; } = "";
    [JsonPropertyName("yandex_user_id")] public long YandexUserId { get; set; }
    [JsonPropertyName("yandex_user_name")] public string YandexUserName { get; set; } = "";
    [JsonPropertyName("music_cache_limit_gb")] public int MusicCacheLimitGb { get; set; } = 2;
    [JsonPropertyName("lyrics_font")] public string LyricsFont { get; set; } = "";
    [JsonPropertyName("lyrics_font_size"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public double LyricsFontSize { get; set; } = 14;
    [JsonPropertyName("lyrics_offset"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public double LyricsOffsetSeconds { get; set; }
    [JsonPropertyName("lyrics_line_spacing"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public double LyricsLineSpacing { get; set; } = 1.32;
    [JsonPropertyName("lyrics_visible"), JsonConverter(typeof(LenientBoolConverter))] public bool LyricsVisible { get; set; }
    [JsonPropertyName("minimize_to_tray")] public bool MinimizeToTray { get; set; } = true;
    [JsonPropertyName("autostart_minimized")] public bool AutostartMinimized { get; set; } = true;

    [JsonPropertyName("game_strategy")] public string GameStrategy { get; set; } = "";
    [JsonPropertyName("game_timeout")] public int GameTimeout { get; set; } = 6;
    [JsonPropertyName("game_baseline")] public bool GameBaseline { get; set; } = true;
    [JsonPropertyName("game_deep")] public bool GameDeep { get; set; }
    [JsonPropertyName("game_mode_detection")] public string GameModeDetection { get; set; } = "ask";
    [JsonPropertyName("game_mode_strategy")] public string GameModeStrategy { get; set; } = "";
    [JsonPropertyName("game_mode_session")] public Dictionary<string, JsonElement> GameModeSession { get; set; } = new();
    [JsonPropertyName("game_library")] public List<JsonElement> GameLibrary { get; set; } = new();
    [JsonPropertyName("game_library_scanned")] public bool GameLibraryScanned { get; set; }
    [JsonPropertyName("nexus_api_key")] public string NexusApiKey { get; set; } = "";
    [JsonPropertyName("coop_default_mods")] public Dictionary<string, string> CoopDefaultMods { get; set; } = new();
    [JsonPropertyName("custom_games")] public List<JsonElement> CustomGames { get; set; } = new();
    [JsonPropertyName("custom_launcher_games")] public List<CustomLauncherGame> CustomLauncherGames { get; set; } = new();
    [JsonPropertyName("custom_services")] public List<CustomServiceEntry> CustomServices { get; set; } = new();
    [JsonPropertyName("hidden_services")] public List<string> HiddenServices { get; set; } = new();
    [JsonPropertyName("services_expanded")] public bool ServicesExpanded { get; set; } = true;
    [JsonPropertyName("hidden_games")] public List<JsonElement> HiddenGames { get; set; } = new();
    [JsonPropertyName("game_overrides")] public Dictionary<string, JsonElement> GameOverrides { get; set; } = new();
    [JsonPropertyName("game_profiles")] public Dictionary<string, GameProfile> GameProfiles { get; set; } = new();
    [JsonPropertyName("game_modes")] public Dictionary<string, JsonElement> GameModes { get; set; } = new();

    [JsonPropertyName("game_custom_services")] public List<GameServiceRecord> GameCustomServices { get; set; } = new();
    [JsonPropertyName("game_service_overrides")] public Dictionary<string, GameServiceRecord> GameServiceOverrides { get; set; } = new();
    [JsonPropertyName("game_hidden_services")] public List<string> GameHiddenServices { get; set; } = new();

    [JsonPropertyName("opt_install_service")] public bool OptInstallService { get; set; } = true;
    [JsonPropertyName("opt_game_filter")] public bool OptGameFilter { get; set; } = true;
    [JsonPropertyName("opt_ipset")] public bool OptIpset { get; set; } = true;
    [JsonPropertyName("opt_strategies")] public List<JsonElement> OptStrategies { get; set; } = new();

    [JsonPropertyName("theme")] public string Theme { get; set; } = "sweetch";
    [JsonPropertyName("theme_accent")] public string ThemeAccent { get; set; } = "crimson";
    [JsonPropertyName("ui_scale")] public int UiScale { get; set; } = 100;
    [JsonPropertyName("compact_mode")] public bool CompactMode { get; set; }

    // Своя тема: базовый режим, фон, акцент, шрифт, размер текста и радиусы.
    [JsonPropertyName("custom_base")] public string CustomBase { get; set; } = "dark";
    [JsonPropertyName("custom_bg")] public string CustomBackground { get; set; } = "#141218";
    [JsonPropertyName("custom_surface")] public string CustomSurface { get; set; } = "";
    [JsonPropertyName("custom_accent")] public string CustomAccentColor { get; set; } = "#E0705B";
    [JsonPropertyName("custom_font")] public string CustomFont { get; set; } = "";
    [JsonPropertyName("custom_text_scale")] public int CustomTextScale { get; set; } = 100;
    [JsonPropertyName("custom_radius")] public int CustomRadius { get; set; } = 10;
    [JsonPropertyName("theme_fonts")] public Dictionary<string, string> ThemeFonts { get; set; } = new();
    [JsonPropertyName("theme_font_sizes")] public Dictionary<string, int> ThemeFontSizes { get; set; } = new();

    // Ключи разделов, скрытых пользователем в боковой панели.
    [JsonPropertyName("hidden_nav_items")] public List<string> HiddenNavItems { get; set; } = new();

    [JsonPropertyName("nav_order")] public List<string> NavOrder { get; set; } = new();

    [JsonPropertyName("auto_check_enabled")] public bool AutoCheckEnabled { get; set; }
    [JsonPropertyName("last_auto_check")] public long LastAutoCheck { get; set; }
    [JsonPropertyName("watchdog_zapret")] public bool WatchdogZapret { get; set; }
    [JsonPropertyName("watchdog_warp")] public bool WatchdogWarp { get; set; }
    [JsonPropertyName("last_watchdog_warp")] public long LastWatchdogWarp { get; set; }

    [JsonPropertyName("palette_favorites")] public List<JsonElement> PaletteFavorites { get; set; } = new();
    [JsonPropertyName("palette_history")] public List<JsonElement> PaletteHistory { get; set; } = new();

    [JsonPropertyName("notify_warp")] public bool NotifyWarp { get; set; } = true;
    [JsonPropertyName("notify_zapret")] public bool NotifyZapret { get; set; } = true;
    [JsonPropertyName("notify_game")] public bool NotifyGame { get; set; } = true;
    [JsonPropertyName("notify_updates")] public bool NotifyUpdates { get; set; } = true;

    [JsonPropertyName("dns_custom_presets")] public List<DnsCustomPreset> DnsCustomPresets { get; set; } = new();
    [JsonPropertyName("hosts_service_overrides")] public Dictionary<string, HostsServiceOverride> HostsServiceOverrides { get; set; } = new();
    [JsonPropertyName("hosts_hidden_services")] public List<string> HostsHiddenServices { get; set; } = new();
    [JsonPropertyName("addresses_auto_cdn")] public bool AddressesAutoCdn { get; set; } = true;
    [JsonPropertyName("zoc_update_url")] public string ZocUpdateUrl { get; set; } = "";
    [JsonPropertyName("zoc_update_auto")] public bool ZocUpdateAuto { get; set; } = true;
    [JsonPropertyName("zoc_last_zoc_check")] public long ZocLastZocCheck { get; set; }

    [JsonPropertyName("converter")] public ConverterSettings Converter { get; set; } = new();
    [JsonPropertyName("hotkeys_enabled")] public bool HotkeysEnabled { get; set; } = true;
    [JsonPropertyName("hotkey_warp")] public string HotkeyWarp { get; set; } = "Ctrl+Alt+W";
    [JsonPropertyName("hotkey_maximize")] public string HotkeyMaximize { get; set; } = "Ctrl+Alt+M";
    [JsonPropertyName("hotkey_music_play")] public string HotkeyMusicPlayPause { get; set; } = "Ctrl+Alt+Space";
    [JsonPropertyName("hotkey_music_next")] public string HotkeyMusicNext { get; set; } = "Ctrl+Alt+Right";
    [JsonPropertyName("hotkey_music_prev")] public string HotkeyMusicPrevious { get; set; } = "Ctrl+Alt+Left";
    [JsonPropertyName("hotkey_music_overlay")] public string HotkeyMusicOverlay { get; set; } = "Ctrl+Alt+O";
    [JsonPropertyName("volume_wheel_button")] public string VolumeWheelButton { get; set; } = "XButton1";
    [JsonPropertyName("now_playing_bg_mode")] public string NowPlayingBackgroundMode { get; set; } = "cover";
    [JsonPropertyName("now_playing_bg_quality")] public string NowPlayingBackgroundQuality { get; set; } = "high";
    [JsonPropertyName("now_playing_bg_fps")] public int NowPlayingBackgroundFps { get; set; } = 20;
    [JsonPropertyName("now_playing_bg_effects")] public int NowPlayingBackgroundEffects { get; set; } = 100;
    [JsonPropertyName("now_playing_bg_brightness"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int NowPlayingBackgroundBrightness { get; set; } = 75;
    [JsonPropertyName("now_playing_video_quality")] public string NowPlayingVideoQuality { get; set; } = "hd720";
    [JsonPropertyName("now_playing_bg_scope")] public string NowPlayingBackgroundScope { get; set; } = "all";
    [JsonPropertyName("now_playing_bg_images")] public List<string> NowPlayingBackgroundImages { get; set; } = new();
    [JsonPropertyName("now_playing_bg_selected")] public string NowPlayingBackgroundSelectedImage { get; set; } = "";
    [JsonPropertyName("now_playing_cover_style")] public string NowPlayingCoverStyle { get; set; } = "square";
    [JsonPropertyName("now_playing_progress_style")] public string NowPlayingProgressStyle { get; set; } = "spectrum";
    [JsonPropertyName("player_progress_style")] public string PlayerProgressStyle { get; set; } = "bars";
    [JsonPropertyName("music_volume")] public double MusicVolume { get; set; } = 70;
    [JsonPropertyName("system_volume")] public int SystemVolume { get; set; } = 100;
    [JsonPropertyName("crossfade_seconds")] public int CrossfadeSeconds { get; set; }
    [JsonPropertyName("volume_normalization")] public bool VolumeNormalization { get; set; }
    [JsonPropertyName("equalizer_enabled")] public bool EqualizerEnabled { get; set; }
    [JsonPropertyName("equalizer_preset")] public string EqualizerPreset { get; set; } = "flat";
    [JsonPropertyName("equalizer_bands")] public List<double>? EqualizerBands { get; set; }
    [JsonPropertyName("mono_audio")] public bool MonoAudio { get; set; }
    [JsonPropertyName("output_device")] public int OutputDevice { get; set; } = -1;
    [JsonPropertyName("back_button_mode")] public string BackButtonMode { get; set; } = "smart";
    [JsonPropertyName("back_button_threshold")] public int BackButtonThreshold { get; set; } = 3;
    [JsonPropertyName("resume_playback")] public bool ResumePlayback { get; set; } = true;
    [JsonPropertyName("player_style")] public string PlayerStyle { get; set; } = "standard";
    [JsonPropertyName("resume_track")] public string ResumeTrackJson { get; set; } = "";
    [JsonPropertyName("resume_position")] public double ResumePositionSeconds { get; set; }

    [JsonPropertyName("auto_install_zapret")] public bool AutoInstallZapret { get; set; }
    [JsonPropertyName("start_tab")] public string StartTab { get; set; } = "";
    [JsonPropertyName("start_program_page")] public string StartProgramPage { get; set; } = "";
    [JsonPropertyName("network_expanded")] public bool NetworkExpanded { get; set; } = true;

    // VK Музыка: храним только защищённый токен, пароль не сохраняется.
    [JsonPropertyName("vk_token")] public string VkTokenProtected { get; set; } = "";
    [JsonPropertyName("vk_oauth_link")] public string VkOAuthProtected { get; set; } = "";
    [JsonPropertyName("vk_oauth_saved_at")] public string VkOAuthSavedAt { get; set; } = "";
    [JsonPropertyName("vk_user_id")] public long VkUserId { get; set; }
    [JsonPropertyName("vk_user_name")] public string VkUserName { get; set; } = "";
    [JsonPropertyName("vk_client")] public string VkClient { get; set; } = "android";

    /// <summary>Ключи, которых нет в модели (новые версии python-клиента), сохраняем как есть.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Extra { get; set; } = new();
}

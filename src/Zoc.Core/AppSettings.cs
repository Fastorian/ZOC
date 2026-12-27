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
    [JsonPropertyName("window_rect_px")] public string WindowRectPx { get; set; } = "";
    [JsonPropertyName("window_monitor")] public string WindowMonitor { get; set; } = "";
    [JsonPropertyName("window_maximized")] public bool WindowMaximized { get; set; }
    [JsonPropertyName("log_expanded")] public bool LogExpanded { get; set; }
    [JsonPropertyName("journal_hidden")] public bool JournalHidden { get; set; }
    [JsonPropertyName("sidebar_collapsed")] public bool SidebarCollapsed { get; set; }
    [JsonPropertyName("warp_mode")] public string WarpMode { get; set; } = "Только трафик";
    [JsonPropertyName("warp_protocol")] public string WarpProtocol { get; set; } = "auto";
    [JsonPropertyName("warp_proxy_port")] public int WarpProxyPort { get; set; } = 40000;

    [JsonPropertyName("tg_host")] public string TelegramHost { get; set; } = "127.0.0.1";
    [JsonPropertyName("tg_port")] public int TelegramPort { get; set; } = 1443;
    [JsonPropertyName("tg_secret")] public string LegacyTelegramSecret { get; set; } = "";
    [JsonPropertyName("tg_secret_protected")] public string TelegramSecretProtected { get; set; } = "";
    [JsonIgnore]
    public string TelegramSecret
    {
        get => VkTokenStore.Unprotect(TelegramSecretProtected);
        set
        {
            var plain = (value ?? string.Empty).Trim();
            TelegramSecretProtected = plain.Length == 0 ? string.Empty : VkTokenStore.Protect(plain);
            LegacyTelegramSecret = string.Empty;
        }
    }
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
    [JsonPropertyName("yandex_token_protected")] public string YandexTokenProtected { get; set; } = "";
    [JsonPropertyName("yandex_user_id")] public long YandexUserId { get; set; }
    [JsonPropertyName("yandex_user_name")] public string YandexUserName { get; set; } = "";
    [JsonPropertyName("yandex_profile_first_name")] public string YandexProfileFirstName { get; set; } = "";
    [JsonPropertyName("yandex_profile_last_name")] public string YandexProfileLastName { get; set; } = "";
    [JsonPropertyName("yandex_profile_avatar")] public string YandexProfileAvatar { get; set; } = "";
    [JsonPropertyName("music_cache_limit_gb")] public int MusicCacheLimitGb { get; set; } = 2;
    [JsonPropertyName("lyrics_font")] public string LyricsFont { get; set; } = "";
    [JsonPropertyName("lyrics_font_size"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public double LyricsFontSize { get; set; } = 30;
    [JsonPropertyName("lyrics_plain_font_size"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public double LyricsPlainFontSize { get; set; } = 24;
    [JsonPropertyName("lyrics_font_weight"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public int LyricsFontWeight { get; set; } = 700;
    [JsonPropertyName("lyrics_alignment")] public string LyricsAlignment { get; set; } = "center";
    [JsonPropertyName("lyrics_max_width"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public double LyricsMaxWidth { get; set; } = 340;
    [JsonPropertyName("lyrics_offset"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public double LyricsOffsetSeconds { get; set; }
    [JsonPropertyName("lyrics_line_spacing"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)] public double LyricsLineSpacing { get; set; } = 1.32;
    [JsonPropertyName("lyrics_visible"), JsonConverter(typeof(LenientBoolConverter))] public bool LyricsVisible { get; set; }
    [JsonPropertyName("minimize_to_tray")] public bool MinimizeToTray { get; set; } = true;
    [JsonPropertyName("autostart_minimized")] public bool AutostartMinimized { get; set; } = true;
    [JsonPropertyName("reduce_animations")] public bool ReduceAnimations { get; set; }

    [JsonPropertyName("discord_rpc_enabled")] public bool DiscordRpcEnabled { get; set; }
    [JsonPropertyName("discord_rpc_app_id")] public string DiscordRpcAppId { get; set; } = "";
    [JsonPropertyName("discord_rpc_show_title")] public bool DiscordRpcShowTitle { get; set; } = true;
    [JsonPropertyName("discord_rpc_show_artist")] public bool DiscordRpcShowArtist { get; set; } = true;
    [JsonPropertyName("discord_rpc_show_source")] public bool DiscordRpcShowSource { get; set; } = true;
    [JsonPropertyName("discord_rpc_show_time")] public bool DiscordRpcShowTime { get; set; } = true;
    [JsonPropertyName("discord_rpc_show_cover")] public bool DiscordRpcShowCover { get; set; } = true;

    [JsonPropertyName("game_strategy")] public string GameStrategy { get; set; } = "";
    [JsonPropertyName("game_mode_detection")] public string GameModeDetection { get; set; } = "ask";
    [JsonPropertyName("game_mode_strategy")] public string GameModeStrategy { get; set; } = "";
    [JsonPropertyName("game_mode_session")] public Dictionary<string, JsonElement> GameModeSession { get; set; } = new();
    [JsonPropertyName("game_library")] public List<JsonElement> GameLibrary { get; set; } = new();
    [JsonPropertyName("nexus_api_key")] public string LegacyNexusApiKey { get; set; } = "";
    [JsonPropertyName("nexus_api_key_protected")] public string NexusApiKeyProtected { get; set; } = "";
    [JsonIgnore]
    public string NexusApiKey
    {
        get => VkTokenStore.Unprotect(NexusApiKeyProtected);
        set
        {
            var plain = (value ?? string.Empty).Trim();
            NexusApiKeyProtected = plain.Length == 0 ? string.Empty : VkTokenStore.Protect(plain);
            LegacyNexusApiKey = string.Empty;
        }
    }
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

    [JsonPropertyName("opt_strategies")] public List<JsonElement> OptStrategies { get; set; } = new();

    [JsonPropertyName("theme")] public string Theme { get; set; } = "sweetch";
    [JsonPropertyName("theme_accent")] public string ThemeAccent { get; set; } = "crimson";
    [JsonPropertyName("ui_scale")] public int UiScale { get; set; } = 100;
    [JsonPropertyName("ui_transparency")] public int UiTransparency { get; set; }
    [JsonPropertyName("compact_mode")] public bool CompactMode { get; set; }

    // Фон главного окна и прозрачность разделов.
    [JsonPropertyName("app_bg_mode")] public string AppBackgroundMode { get; set; } = "plain";
    [JsonPropertyName("app_bg_template")] public string AppBackgroundTemplate { get; set; } = "glow";
    [JsonPropertyName("app_bg_color_source")] public string AppBackgroundColorSource { get; set; } = "theme";
    [JsonPropertyName("app_bg_dim")] public int AppBackgroundDim { get; set; } = 35;
    [JsonPropertyName("app_bg_custom_path")] public string AppBackgroundCustomPath { get; set; } = "";
    [JsonPropertyName("app_bg_custom_files")] public List<string> AppBackgroundCustomFiles { get; set; } = new();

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


    [JsonPropertyName("palette_favorites")] public List<JsonElement> PaletteFavorites { get; set; } = new();
    [JsonPropertyName("palette_history")] public List<JsonElement> PaletteHistory { get; set; } = new();


    [JsonPropertyName("dns_custom_presets")] public List<DnsCustomPreset> DnsCustomPresets { get; set; } = new();
    [JsonPropertyName("hosts_service_overrides")] public Dictionary<string, HostsServiceOverride> HostsServiceOverrides { get; set; } = new();
    [JsonPropertyName("hosts_hidden_services")] public List<string> HostsHiddenServices { get; set; } = new();

    [JsonPropertyName("converter")] public ConverterSettings Converter { get; set; } = new();
    [JsonPropertyName("hotkeys_enabled")] public bool HotkeysEnabled { get; set; } = true;
    [JsonPropertyName("hotkey_warp")] public string HotkeyWarp { get; set; } = "Ctrl+Alt+W";
    [JsonPropertyName("hotkey_maximize")] public string HotkeyMaximize { get; set; } = "Ctrl+Alt+M";
    [JsonPropertyName("hotkey_music_play")] public string HotkeyMusicPlayPause { get; set; } = "Ctrl+Alt+Space";
    [JsonPropertyName("hotkey_music_next")] public string HotkeyMusicNext { get; set; } = "Ctrl+Alt+Right";
    [JsonPropertyName("hotkey_music_prev")] public string HotkeyMusicPrevious { get; set; } = "Ctrl+Alt+Left";
    [JsonPropertyName("hotkey_music_overlay")] public string HotkeyMusicOverlay { get; set; } = "Ctrl+Alt+O";
    [JsonPropertyName("overlay_style")] public string OverlayStyle { get; set; } = "normal";
    [JsonPropertyName("overlay_theme")] public string OverlayTheme { get; set; } = "dark";
    [JsonPropertyName("overlay_accent_from_cover")] public bool OverlayAccentFromCover { get; set; } = true;
    [JsonPropertyName("overlay_show_cover")] public bool OverlayShowCover { get; set; } = true;
    [JsonPropertyName("overlay_show_artist")] public bool OverlayShowArtist { get; set; } = true;
    [JsonPropertyName("overlay_show_actions")] public bool OverlayShowActions { get; set; } = true;
    [JsonPropertyName("overlay_show_volume")] public bool OverlayShowVolume { get; set; } = true;
    [JsonPropertyName("overlay_show_progress")] public bool OverlayShowProgress { get; set; } = true;
    [JsonPropertyName("overlay_always_on_top")] public bool OverlayAlwaysOnTop { get; set; } = true;
    [JsonPropertyName("overlay_pill_expand_on_hover")] public bool OverlayPillExpandOnHover { get; set; } = true;
    [JsonPropertyName("overlay_background_opacity")] public int OverlayBackgroundOpacity { get; set; } = 100;
    [JsonPropertyName("overlay_corner_radius")] public int OverlayCornerRadius { get; set; } = 14;
    [JsonPropertyName("volume_wheel_button")] public string VolumeWheelButton { get; set; } = "XButton1";
    [JsonPropertyName("now_playing_bg_mode")] public string NowPlayingBackgroundMode { get; set; } = "cover";
    [JsonPropertyName("now_playing_bg_quality")] public string NowPlayingBackgroundQuality { get; set; } = "high";
    [JsonPropertyName("now_playing_bg_fps")] public int NowPlayingBackgroundFps { get; set; } = 20;
    [JsonPropertyName("pause_bg_animations_when_inactive")] public bool PauseBackgroundAnimationsWhenInactive { get; set; }
    [JsonPropertyName("now_playing_bg_effects")] public int NowPlayingBackgroundEffects { get; set; } = 100;
    [JsonPropertyName("now_playing_bg_brightness"), JsonNumberHandling(JsonNumberHandling.AllowReadingFromString)]
    public int NowPlayingBackgroundBrightness { get; set; } = 75;
    [JsonPropertyName("now_playing_video_quality")] public string NowPlayingVideoQuality { get; set; } = "hd720";
    [JsonPropertyName("now_playing_bg_scope")] public string NowPlayingBackgroundScope { get; set; } = "all";
    [JsonPropertyName("track_cover_global_path")] public string TrackCoverGlobalPath { get; set; } = "";
    [JsonPropertyName("track_cover_global_scope")] public string TrackCoverGlobalScope { get; set; } = "all";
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
    [JsonPropertyName("output_device_id")] public string OutputDeviceId { get; set; } = "";
    [JsonPropertyName("output_device_name")] public string OutputDeviceName { get; set; } = "";
    [JsonPropertyName("back_button_mode")] public string BackButtonMode { get; set; } = "smart";
    [JsonPropertyName("back_button_threshold")] public int BackButtonThreshold { get; set; } = 3;
    [JsonPropertyName("resume_playback")] public bool ResumePlayback { get; set; } = true;

    /// <summary>
    /// Автоматически скачивать треки в локальный кэш (предзагрузка следующего трека,
    /// подстраховка при обрыве потока). Если выключено — трек скачивается только по
    /// явному нажатию «Скачать» или когда без локального файла воспроизведение невозможно
    /// (например, при изменении скорости/эквалайзере).
    /// </summary>
    [JsonPropertyName("auto_download_track")] public bool AutoDownloadTrack { get; set; } = true;

    [JsonPropertyName("player_style")] public string PlayerStyle { get; set; } = "standard";
    [JsonPropertyName("resume_track")] public string ResumeTrackJson { get; set; } = "";
    [JsonPropertyName("resume_position")] public double ResumePositionSeconds { get; set; }

    [JsonPropertyName("start_tab")] public string StartTab { get; set; } = "";
    [JsonPropertyName("network_expanded")] public bool NetworkExpanded { get; set; } = true;

    // VK Музыка: храним только защищённый токен, пароль не сохраняется.
    [JsonPropertyName("vk_token")] public string VkTokenProtected { get; set; } = "";
    [JsonPropertyName("vk_oauth_link")] public string VkOAuthProtected { get; set; } = "";
    [JsonPropertyName("vk_oauth_saved_at")] public string VkOAuthSavedAt { get; set; } = "";
    [JsonPropertyName("vk_user_id")] public long VkUserId { get; set; }
    [JsonPropertyName("vk_user_name")] public string VkUserName { get; set; } = "";
    [JsonPropertyName("vk_profile_first_name")] public string VkProfileFirstName { get; set; } = "";
    [JsonPropertyName("vk_profile_last_name")] public string VkProfileLastName { get; set; } = "";
    [JsonPropertyName("vk_profile_avatar")] public string VkProfileAvatar { get; set; } = "";
    [JsonPropertyName("vk_client")] public string VkClient { get; set; } = "android";
    [JsonPropertyName("vk_api_mode")] public string VkApiMode { get; set; } = "";

    /// <summary>Ключи, которых нет в модели (новые версии python-клиента), сохраняем как есть.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement> Extra { get; set; } = new();
}

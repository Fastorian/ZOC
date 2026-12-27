using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Zoc.Core;

public static class SettingsStore
{
    private static readonly string[] Themes = ["sweetch", "light", "cream", "creamdark", "dark", "mimose", "auto", "custom"];
    private static readonly string[] Accents = ["crimson", "violet", "blue", "green", "rose", "orange"];
    private static readonly int[] Scales = [75, 90, 100, 110, 125];
    private static readonly HashSet<string> StaticBackgroundTemplates = new(StringComparer.OrdinalIgnoreCase)
    {
        "glow", "waves", "contours", "shards",
    };
    private static readonly HashSet<string> AnimatedBackgroundTemplates = new(StringComparer.OrdinalIgnoreCase)
    {
        "aurora", "particles", "flow", "orbit",
    };

    public static JsonSerializerOptions JsonOptions { get; } = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static AppSettings Load()
    {
        try
        {
            AppPaths.EnsureDirs();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Папка может быть защищена — не мешаем запуску.
        }

        var settings = new AppSettings();

        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var text = File.ReadAllText(AppPaths.SettingsFile, Encoding.UTF8);
                var loaded = JsonSerializer.Deserialize<AppSettings>(text, JsonOptions);
                if (loaded is not null)
                {
                    settings = loaded;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Битый файл — остаёмся на значениях по умолчанию, но
            // сохраняем копию, чтобы не потерять данные молча.
            try
            {
                var backup = AppPaths.SettingsFile + ".bad-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                File.Copy(AppPaths.SettingsFile, backup, overwrite: true);
            }
            catch (Exception)
            {
                // Файл недоступен — копию сделать нельзя.
            }
        }

        var configured = (settings.ZapretDir ?? string.Empty).Trim();
        var configuredValid = configured.Length > 0 && AppPaths.IsZapretDir(configured);
        var installedStrategy = AppPaths.DetectInstalledStrategyName();
        var configuredHasInstalled = configuredValid
                                     && (string.IsNullOrEmpty(installedStrategy)
                                         || AppPaths.HasStrategy(configured, installedStrategy));

        if (configuredHasInstalled)
        {
            settings.ZapretDir = Path.GetFullPath(configured);
        }
        else
        {
            var serviceDir = AppPaths.DetectServiceZapretDir();
            var detected = AppPaths.DetectZapretDir();
            settings.ZapretDir = serviceDir ?? detected ?? configured;
        }

        settings.Timeout = Math.Clamp(settings.Timeout, 3, 30);

        if (Array.IndexOf(Themes, settings.Theme) < 0)
        {
            settings.Theme = "sweetch";
        }

        settings.CustomBase = string.Equals(settings.CustomBase, "light", StringComparison.OrdinalIgnoreCase)
            ? "light"
            : "dark";
        settings.CustomBackground = NormalizeHex(settings.CustomBackground, "#141218");
        settings.CustomSurface = NormalizeHex(settings.CustomSurface, string.Empty);
        settings.CustomAccentColor = NormalizeHex(settings.CustomAccentColor, "#E0705B");
        settings.CustomTextScale = Math.Clamp(settings.CustomTextScale, 75, 150);
        settings.CustomRadius = Math.Clamp(settings.CustomRadius, 0, 24);
        settings.CustomFont ??= string.Empty;
        settings.ThemeFonts ??= new();
        settings.ThemeFontSizes ??= new();

        settings.UiTransparency = Math.Clamp(settings.UiTransparency, 0, 75);
        var backgroundMode = (settings.AppBackgroundMode ?? string.Empty).Trim().ToLowerInvariant();
        if (backgroundMode is not ("plain" or "static" or "animated" or "custom"))
        {
            backgroundMode = "plain";
        }

        var backgroundTemplate = (settings.AppBackgroundTemplate ?? string.Empty).Trim().ToLowerInvariant();
        if (backgroundMode == "static" && !StaticBackgroundTemplates.Contains(backgroundTemplate))
        {
            backgroundTemplate = "glow";
        }
        else if (backgroundMode == "animated" && !AnimatedBackgroundTemplates.Contains(backgroundTemplate))
        {
            backgroundTemplate = "aurora";
        }
        else if (!StaticBackgroundTemplates.Contains(backgroundTemplate)
                 && !AnimatedBackgroundTemplates.Contains(backgroundTemplate))
        {
            backgroundTemplate = "glow";
        }

        settings.AppBackgroundMode = backgroundMode;
        settings.AppBackgroundTemplate = backgroundTemplate;
        settings.AppBackgroundColorSource = string.Equals(
            settings.AppBackgroundColorSource,
            "track",
            StringComparison.OrdinalIgnoreCase)
            ? "track"
            : "theme";
        settings.AppBackgroundDim = Math.Clamp(settings.AppBackgroundDim, 0, 80);
        settings.AppBackgroundCustomPath = settings.AppBackgroundCustomPath ?? string.Empty;
        settings.AppBackgroundCustomFiles ??= new();
        if (backgroundMode == "custom")
        {
            if (string.IsNullOrWhiteSpace(settings.AppBackgroundCustomPath)
                || !File.Exists(settings.AppBackgroundCustomPath))
            {
                var existing = settings.AppBackgroundCustomFiles.FirstOrDefault(File.Exists);
                if (existing is not null)
                {
                    settings.AppBackgroundCustomPath = existing;
                }
                else
                {
                    settings.AppBackgroundMode = "plain";
                    settings.AppBackgroundCustomPath = string.Empty;
                }
            }
        }
        settings.VkOAuthProtected ??= string.Empty;
        settings.VkOAuthSavedAt ??= string.Empty;
        settings.YandexTokenProtected ??= string.Empty;
        if (string.Equals(settings.MusicService, "spotify", StringComparison.OrdinalIgnoreCase))
        {
            settings.MusicService = "vk";
        }
        settings.TelegramSecretProtected ??= string.Empty;
        settings.NexusApiKeyProtected ??= string.Empty;
        var migratedSecrets = false;
        var legacyTelegramSecret = (settings.LegacyTelegramSecret ?? string.Empty).Trim();
        if (legacyTelegramSecret.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(VkTokenStore.Unprotect(settings.TelegramSecretProtected)))
            {
                settings.TelegramSecretProtected = VkTokenStore.Protect(legacyTelegramSecret);
            }

            settings.LegacyTelegramSecret = string.Empty;
            migratedSecrets = true;
        }

        var legacyNexusKey = (settings.LegacyNexusApiKey ?? string.Empty).Trim();
        if (legacyNexusKey.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(VkTokenStore.Unprotect(settings.NexusApiKeyProtected)))
            {
                settings.NexusApiKeyProtected = VkTokenStore.Protect(legacyNexusKey);
            }

            settings.LegacyNexusApiKey = string.Empty;
            migratedSecrets = true;
        }

        var legacyYandexToken = (settings.YandexApiKey ?? string.Empty).Trim();
        if (legacyYandexToken.Length > 0)
        {
            if (string.IsNullOrWhiteSpace(VkTokenStore.Unprotect(settings.YandexTokenProtected)))
            {
                settings.YandexTokenProtected = VkTokenStore.Protect(legacyYandexToken);
            }

            settings.YandexApiKey = string.Empty;
            migratedSecrets = true;
        }


        settings.HiddenNavItems ??= new();
        settings.NavOrder ??= new();
        settings.GameModeSession ??= new();
        settings.GameLibrary ??= new();
        settings.CoopDefaultMods ??= new();
        settings.CustomGames ??= new();
        settings.CustomLauncherGames ??= new();
        settings.CustomServices ??= new();
        settings.HiddenServices ??= new();
        settings.HiddenGames ??= new();
        settings.GameOverrides ??= new();
        settings.GameProfiles ??= new();
        settings.Converter ??= new ConverterSettings();
        settings.Converter.Normalize();

        settings.GameModes ??= new();
        settings.GameCustomServices ??= new();
        settings.GameServiceOverrides ??= new();
        settings.GameHiddenServices ??= new();
        settings.OptStrategies ??= new();
        settings.PaletteFavorites ??= new();
        settings.PaletteHistory ??= new();
        settings.DnsCustomPresets ??= new();
        settings.HostsServiceOverrides ??= new();
        settings.HostsHiddenServices ??= new();
        settings.NowPlayingBackgroundImages ??= new();
        settings.Extra ??= new();
        settings.DiscordRpcAppId ??= string.Empty;

        var quality = (settings.NowPlayingBackgroundQuality ?? string.Empty)
            .Trim()
            .ToLowerInvariant();
        settings.NowPlayingBackgroundQuality =
            quality is "high" or "medium" or "low" ? quality : "high";
        settings.NowPlayingBackgroundFps = Math.Clamp(
            (int)Math.Round(settings.NowPlayingBackgroundFps / 5.0) * 5,
            10,
            60);
        settings.NowPlayingBackgroundEffects = Math.Clamp(
            (int)Math.Round(settings.NowPlayingBackgroundEffects / 10.0) * 10,
            0,
            100);
        settings.NowPlayingBackgroundBrightness = Math.Clamp(
            settings.NowPlayingBackgroundBrightness,
            0,
            100);

        if (Array.IndexOf(Accents, settings.ThemeAccent) < 0)
        {
            settings.ThemeAccent = "crimson";
        }

        if (Array.IndexOf(Scales, settings.UiScale) < 0)
        {
            settings.UiScale = 100;
        }

        if (settings.GameModeDetection is not ("off" or "ask" or "auto"))
        {
            settings.GameModeDetection = "ask";
        }

        settings.GameModeStrategy = (settings.GameModeStrategy ?? string.Empty).Trim();
        settings.GameModeSession ??= new();
        settings.GameLibrary ??= new();
        settings.GameModes ??= new();
        settings.GameProfiles ??= new();

        if (migratedSecrets)
        {
            Save(settings);
        }

        return settings;
    }

    private static string NormalizeHex(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return fallback;
        }

        var text = value.Trim();
        if (!text.StartsWith('#'))
        {
            text = "#" + text;
        }

        if (text.Length != 7)
        {
            return fallback;
        }

        for (var i = 1; i < text.Length; i++)
        {
            if (!Uri.IsHexDigit(text[i]))
            {
                return fallback;
            }
        }

        return text.ToUpperInvariant();
    }

    private static readonly object SaveGate = new();

    public static Exception? LastSaveError { get; private set; }

    public static void Save(AppSettings settings)
    {
        try
        {
            lock (SaveGate)
            {
                AppPaths.EnsureDirs();
                var json = JsonSerializer.Serialize(settings, JsonOptions);
                var temp = AppPaths.SettingsFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, json, new UTF8Encoding(false));
                File.Move(temp, AppPaths.SettingsFile, overwrite: true);
                LastSaveError = null;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Settings are best-effort: a locked/read-only file must not crash the UI.
            LastSaveError = ex;
        }
    }
}

using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zoc.Core;

public sealed class ProfileTransferException : Exception
{
    public ProfileTransferException(string message) : base(message)
    {
    }
}

public sealed record ProfileTransferInfo(
    bool HasSecrets,
    string ExportedAt,
    string AppVersion,
    string SecretSummary);

public sealed record ProfileImportResult(
    AppSettings Settings,
    bool SecretsRestored,
    int SecretsCount,
    string ExportedAt,
    string AppVersion,
    string SecretSummary);

/// <summary>
/// Экспорт и импорт профиля ZOC одним файлом (*.zocprofile).
/// Настройки (темы, хоткеи, стратегии, игры, адреса и т.п.) сохраняются как JSON;
/// аккаунты и ключи по желанию шифруются паролем (AES-256-GCM, ключ из PBKDF2).
/// </summary>
public static class ProfileTransfer
{
    public const string FormatName = "zoc-profile";
    public const int CurrentVersion = 1;
    public const string FileExtension = ".zocprofile";
    public const int MinPasswordLength = 4;
    private const int Pbkdf2Iterations = 150_000;

    private static readonly JsonSerializerOptions EnvelopeOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNameCaseInsensitive = true,
    };

    private sealed class ProfileEnvelope
    {
        public string Format { get; set; } = FormatName;
        public int Version { get; set; } = CurrentVersion;
        public string AppVersion { get; set; } = string.Empty;
        public string ExportedAt { get; set; } = string.Empty;
        public bool HasSecrets { get; set; }
        public string SecretSummary { get; set; } = string.Empty;
        public JsonElement Settings { get; set; }
        public SecretEnvelope? Secrets { get; set; }
    }

    private sealed class SecretEnvelope
    {
        public string Cipher { get; set; } = "aes-256-gcm";
        public int Iterations { get; set; } = Pbkdf2Iterations;
        public string Salt { get; set; } = string.Empty;
        public string Nonce { get; set; } = string.Empty;
        public string Tag { get; set; } = string.Empty;
        public string Data { get; set; } = string.Empty;
    }

    private sealed class SecretPayload
    {
        public string TelegramSecret { get; set; } = string.Empty;
        public string YandexToken { get; set; } = string.Empty;
        public string YandexApiKey { get; set; } = string.Empty;
        public string NexusApiKey { get; set; } = string.Empty;
        public string VkToken { get; set; } = string.Empty;
        public string VkOAuthLink { get; set; } = string.Empty;
    }

    /// <summary>Есть ли в настройках аккаунты или ключи, которые можно перенести.</summary>
    public static bool HasSecrets(AppSettings settings) => BuildSecretSummary(settings).Length > 0;

    /// <summary>
    /// Сохраняет профиль в файл. Возвращает true, если аккаунты/ключи включены в файл (зашифрованы паролем).
    /// </summary>
    public static bool Export(string path, AppSettings settings, string appVersion, string? password)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ProfileTransferException("Не указан путь для сохранения профиля.");
        }

        var clone = JsonSerializer.Deserialize<AppSettings>(
                        JsonSerializer.Serialize(settings, SettingsStore.JsonOptions),
                        SettingsStore.JsonOptions)
                    ?? new AppSettings();

        var payload = new SecretPayload
        {
            TelegramSecret = settings.TelegramSecret ?? string.Empty,
            YandexToken = VkTokenStore.Unprotect(settings.YandexTokenProtected),
            YandexApiKey = settings.YandexApiKey ?? string.Empty,
            NexusApiKey = settings.NexusApiKey ?? string.Empty,
            VkToken = VkTokenStore.Unprotect(settings.VkTokenProtected),
            VkOAuthLink = VkTokenStore.Unprotect(settings.VkOAuthProtected),
        };
        var summary = Summarize(payload);
        var exportSecrets = !string.IsNullOrEmpty(password) && summary.Length > 0;

        // В открытом виде секреты в файл не попадают: либо шифрованный блок, либо пустые поля.
        clone.TelegramSecretProtected = string.Empty;
        clone.LegacyTelegramSecret = string.Empty;
        clone.YandexTokenProtected = string.Empty;
        clone.YandexApiKey = string.Empty;
        clone.NexusApiKeyProtected = string.Empty;
        clone.LegacyNexusApiKey = string.Empty;
        clone.VkTokenProtected = string.Empty;
        clone.VkOAuthProtected = string.Empty;

        var envelope = new ProfileEnvelope
        {
            Format = FormatName,
            Version = CurrentVersion,
            AppVersion = appVersion ?? string.Empty,
            ExportedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            HasSecrets = exportSecrets,
            SecretSummary = exportSecrets ? summary : string.Empty,
            Settings = JsonSerializer.SerializeToElement(clone, SettingsStore.JsonOptions),
        };
        if (exportSecrets)
        {
            envelope.Secrets = Encrypt(payload, password!);
        }

        try
        {
            WriteAtomic(path, JsonSerializer.Serialize(envelope, EnvelopeOptions));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            throw new ProfileTransferException("Не удалось сохранить профиль: " + ex.Message);
        }

        return exportSecrets;
    }

    /// <summary>Краткие сведения о файле профиля (без расшифровки секретов).</summary>
    public static ProfileTransferInfo Inspect(string path)
    {
        var envelope = ReadEnvelope(path);
        return new ProfileTransferInfo(
            envelope.HasSecrets,
            envelope.ExportedAt,
            envelope.AppVersion,
            envelope.SecretSummary);
    }

    /// <summary>
    /// Читает профиль. Если в файле есть аккаунты, нужен пароль (иначе ProfileTransferException).
    /// </summary>
    public static ProfileImportResult Import(string path, string? password)
    {
        var envelope = ReadEnvelope(path);
        if (envelope.Settings.ValueKind != JsonValueKind.Object)
        {
            throw new ProfileTransferException("Файл повреждён: в профиле нет настроек.");
        }

        AppSettings? settings;
        try
        {
            settings = envelope.Settings.Deserialize<AppSettings>(SettingsStore.JsonOptions);
        }
        catch (JsonException)
        {
            throw new ProfileTransferException("Файл повреждён: не удалось прочитать настройки профиля.");
        }

        settings ??= new AppSettings();
        var secretsRestored = false;
        var secretCount = 0;
        if (envelope.HasSecrets)
        {
            if (envelope.Secrets is null)
            {
                throw new ProfileTransferException("Файл повреждён: отсутствует зашифрованный блок аккаунтов.");
            }

            if (string.IsNullOrEmpty(password))
            {
                throw new ProfileTransferException("Файл защищён паролем — введите пароль для импорта аккаунтов.");
            }

            var payload = Decrypt(envelope.Secrets, password);
            secretCount = ApplySecrets(settings, payload);
            secretsRestored = secretCount > 0;
        }

        return new ProfileImportResult(
            settings,
            secretsRestored,
            secretCount,
            envelope.ExportedAt,
            envelope.AppVersion,
            envelope.SecretSummary);
    }

    /// <summary>Переносит значения всех сохраняемых полей из source в существующий объект настроек.</summary>
    public static void CopyInto(AppSettings source, AppSettings target)
    {
        foreach (var property in typeof(AppSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanRead || !property.CanWrite || property.GetIndexParameters().Length > 0)
            {
                continue;
            }

            if (property.GetCustomAttribute<JsonIgnoreAttribute>() is not null)
            {
                continue;
            }

            property.SetValue(target, property.GetValue(source));
        }
    }

    private static string BuildSecretSummary(AppSettings settings)
    {
        var payload = new SecretPayload
        {
            TelegramSecret = settings.TelegramSecret ?? string.Empty,
            YandexToken = VkTokenStore.Unprotect(settings.YandexTokenProtected),
            YandexApiKey = settings.YandexApiKey ?? string.Empty,
            NexusApiKey = settings.NexusApiKey ?? string.Empty,
            VkToken = VkTokenStore.Unprotect(settings.VkTokenProtected),
            VkOAuthLink = VkTokenStore.Unprotect(settings.VkOAuthProtected),
        };
        return Summarize(payload);
    }

    private static string Summarize(SecretPayload payload)
    {
        var parts = new List<string>();
        if (!string.IsNullOrEmpty(payload.VkToken) || !string.IsNullOrEmpty(payload.VkOAuthLink))
        {
            parts.Add("VK");
        }

        if (!string.IsNullOrEmpty(payload.YandexToken) || !string.IsNullOrEmpty(payload.YandexApiKey))
        {
            parts.Add("Яндекс");
        }

        if (!string.IsNullOrEmpty(payload.TelegramSecret))
        {
            parts.Add("Telegram");
        }

        if (!string.IsNullOrEmpty(payload.NexusApiKey))
        {
            parts.Add("Nexus");
        }

        return string.Join(", ", parts);
    }

    private static int ApplySecrets(AppSettings settings, SecretPayload payload)
    {
        var count = 0;
        if (!string.IsNullOrEmpty(payload.TelegramSecret))
        {
            settings.TelegramSecret = payload.TelegramSecret;
            count++;
        }

        if (!string.IsNullOrEmpty(payload.YandexToken))
        {
            settings.YandexTokenProtected = VkTokenStore.Protect(payload.YandexToken);
            count++;
        }

        if (!string.IsNullOrEmpty(payload.YandexApiKey))
        {
            settings.YandexApiKey = payload.YandexApiKey;
            count++;
        }

        if (!string.IsNullOrEmpty(payload.NexusApiKey))
        {
            settings.NexusApiKey = payload.NexusApiKey;
            count++;
        }

        if (!string.IsNullOrEmpty(payload.VkToken))
        {
            settings.VkTokenProtected = VkTokenStore.Protect(payload.VkToken);
            count++;
        }

        if (!string.IsNullOrEmpty(payload.VkOAuthLink))
        {
            settings.VkOAuthProtected = VkTokenStore.Protect(payload.VkOAuthLink);
            count++;
        }

        return count;
    }

    private static ProfileEnvelope ReadEnvelope(string path)
    {
        string text;
        try
        {
            text = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            throw new ProfileTransferException("Не удалось прочитать файл: " + ex.Message);
        }

        ProfileEnvelope? envelope;
        try
        {
            envelope = JsonSerializer.Deserialize<ProfileEnvelope>(text, EnvelopeOptions);
        }
        catch (JsonException)
        {
            throw new ProfileTransferException("Файл не похож на профиль ZOC (некорректный JSON).");
        }

        if (envelope is null || !string.Equals(envelope.Format, FormatName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProfileTransferException("Это не файл профиля ZOC.");
        }

        if (envelope.Version > CurrentVersion)
        {
            throw new ProfileTransferException("Профиль создан более новой версией ZOC — обновите программу.");
        }

        if (envelope.Version < 1)
        {
            throw new ProfileTransferException("Файл профиля повреждён (неизвестная версия формата).");
        }

        return envelope;
    }

    private static SecretEnvelope Encrypt(SecretPayload payload, string password)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload, EnvelopeOptions);
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(nonce, plain, cipher, tag);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plain);
        }

        return new SecretEnvelope
        {
            Cipher = "aes-256-gcm",
            Iterations = Pbkdf2Iterations,
            Salt = Convert.ToBase64String(salt),
            Nonce = Convert.ToBase64String(nonce),
            Tag = Convert.ToBase64String(tag),
            Data = Convert.ToBase64String(cipher),
        };
    }

    private static SecretPayload Decrypt(SecretEnvelope envelope, string password)
    {
        try
        {
            var iterations = envelope.Iterations <= 0
                ? Pbkdf2Iterations
                : Math.Clamp(envelope.Iterations, 10_000, 2_000_000);
            var salt = Convert.FromBase64String(envelope.Salt);
            var nonce = Convert.FromBase64String(envelope.Nonce);
            var tag = Convert.FromBase64String(envelope.Tag);
            var cipher = Convert.FromBase64String(envelope.Data);
            var key = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, 32);
            var plain = new byte[cipher.Length];
            try
            {
                using var aes = new AesGcm(key, 16);
                aes.Decrypt(nonce, cipher, tag, plain);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }

            try
            {
                var json = Encoding.UTF8.GetString(plain);
                return JsonSerializer.Deserialize<SecretPayload>(json, EnvelopeOptions) ?? new SecretPayload();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plain);
            }
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException or ArgumentException)
        {
            throw new ProfileTransferException("Неверный пароль или повреждённый блок аккаунтов в файле профиля.");
        }
    }

    private static void WriteAtomic(string path, string text)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        File.Move(temp, fullPath, overwrite: true);
    }
}

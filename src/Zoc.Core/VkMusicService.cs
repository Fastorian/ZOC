using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Zoc.Core;

public delegate Task<string?> VkChallengeHandler(VkChallenge challenge, CancellationToken cancellationToken);

/// <summary>Повторная отправка кода подтверждения из окна ввода кода.</summary>
public delegate Task<string?> VkChallengeResendHandler(CancellationToken cancellationToken);

/// <summary>Транспорт для запроса токена (в приложении — через WebView2/Chromium).</summary>
public delegate Task<string> VkAuthTokenTransport(string url, CancellationToken cancellationToken);

public sealed class VkApiException : Exception
{
    public VkApiException(int code, string message) : base(message)
    {
        Code = code;
    }

    public int Code { get; }
}

/// <summary>
/// Клиент VK для музыки: вход по логину/паролю, любимые треки, плейлисты,
/// поиск, добавление и удаление треков.
/// </summary>
public sealed class VkMusicService
{
    private const string TokenUrl = "https://oauth.vk.com/token";
    private const string CompatApiUrl = "https://api.vk.com/method/";
    private const string ModernApiUrl = "https://api.vk.ru/method/";
    private const string CompatApiVersion = "5.131";
    private const string ModernApiVersion = "5.207";
    // Официальный Android-клиент (VKAndroidApp 4.13.1) из vkpymusic / vk-audio-token (VkOfficial):
    // именно его токен проходит в VK Audio API без GMS-receipt.
    private const string ClientId = "2274003";
    private const string ClientSecret = "hHbZxrka2uZ6jB1inYsH";
    private const string VkMobileUserAgent =
        "VKAndroidApp/4.13.1-1206 (Android 4.4.3; SDK 19; armeabi; ; ru)";
    private const string WebClientId = "6287487";
    private const string WebClientSecret = "QbYic1K3lEV5kTGiqlq2";
    private const string WebRedirectUri = "https://oauth.vk.com/blank.html";
    private const string KateUserAgent =
        "KateMobileAndroid/56 lite-460 (Android 4.4.2; SDK 19; x86; unknown Android SDK built for x86; en)";
    private const string AuthApiVersion = CompatApiVersion;
    private const string AndroidUserAgent =
        "VKAndroidApp/8.154-99999 (Android 12; SDK 32; arm64-v8a; Pixel 6; ru; 2960x1440)";

    private static readonly HttpClient Http = CreateClient();
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };
    private static readonly object CachePolicyGate = new();
    private static readonly SemaphoreSlim CachePruneGate = new(1, 1);
    private static readonly HashSet<string> ProtectedCacheKeys =
        new(StringComparer.OrdinalIgnoreCase);
    private static long _playbackCacheLimitBytes = 2L * 1024 * 1024 * 1024;
    private static bool _protectedKeysReady;

    /// <summary>Меняет лимит аудиокэша; лимит не применяется к любимым трекам.</summary>
    public static void SetPlaybackCacheLimit(long bytes)
    {
        _playbackCacheLimitBytes = Math.Clamp(
            bytes,
            512L * 1024 * 1024,
            64L * 1024 * 1024 * 1024);
    }

    /// <summary>Ключи треков из «Любимых», которые автоочистка не трогает.</summary>
    public static void SetProtectedPlaybackKeys(IEnumerable<string> keys)
    {
        lock (CachePolicyGate)
        {
            ProtectedCacheKeys.Clear();
            foreach (var key in keys)
            {
                if (!string.IsNullOrWhiteSpace(key))
                {
                    ProtectedCacheKeys.Add(key);
                }
            }
        }
    }

    /// <summary>
    /// Разрешает автоочистку только после того, как любимые треки
    /// действительно загружены и защищённый набор сформирован.
    /// </summary>
    public static void SetProtectedKeysReady(bool ready)
    {
        _protectedKeysReady = ready;
    }

    private static bool IsProtectedCacheFile(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(stem))
        {
            return false;
        }

        lock (CachePolicyGate)
        {
            return ProtectedCacheKeys.Contains(stem);
        }
    }

    private static string CacheStem(VkAudioTrack track) =>
        string.IsNullOrWhiteSpace(track.Key)
            ? $"{track.OwnerId}_{track.Id}"
            : track.Key;

    public const string VkCleanExternalId = "vk-clean";
    public const string FkCensorCleanExternalId = "fkc-clean";

    /// <summary>Чистая версия, найденная в VK (официальная или пользовательская загрузка).</summary>
    public static bool IsVkCleanExternalId(string? externalId) =>
        string.Equals(externalId, VkCleanExternalId, StringComparison.OrdinalIgnoreCase)
        || string.Equals(externalId, "vk-unofficial", StringComparison.OrdinalIgnoreCase);

    /// <summary>Любая подменённая чистая версия: из VK или из базы FkCensorData.</summary>
    public static bool IsCleanExternalId(string? externalId) =>
        IsVkCleanExternalId(externalId)
        || string.Equals(externalId, FkCensorCleanExternalId, StringComparison.OrdinalIgnoreCase);

    public VkMusicService(
        string token,
        VkClientKind client = VkClientKind.Android,
        VkApiMode apiMode = VkApiMode.ComV131Post)
    {
        Token = token ?? string.Empty;
        ClientKind = client;
        ApiMode = apiMode;
    }

    public string Token { get; }

    public VkClientKind ClientKind { get; }

    public VkApiMode ApiMode { get; }

    public static VkApiMode ParseApiMode(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "com_v131_post" => VkApiMode.ComV131Post,
        "com_v131_get" => VkApiMode.ComV131Get,
        "com_v207_post" => VkApiMode.ComV207Post,
        "ru_v131_post" => VkApiMode.RuV131Post,
        "ru_v207_post" => VkApiMode.RuV207Post,
        // Пустое/неизвестное значение — проверенный рабочий вариант по умолчанию.
        _ => VkApiMode.ComV131Post,
    };

    public static string ApiModeToSetting(VkApiMode mode) => mode switch
    {
        VkApiMode.ComV131Get => "com_v131_get",
        VkApiMode.ComV207Post => "com_v207_post",
        VkApiMode.RuV131Post => "ru_v131_post",
        VkApiMode.RuV207Post => "ru_v207_post",
        _ => "com_v131_post",
    };

    /// <summary>Безопасное описание формата токена для диагностики (без самого токена).</summary>
    public static string DescribeToken(string? token)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            return "пустой";
        }

        var trimmed = token.Trim();
        var prefix = trimmed.StartsWith("vk2.a.", StringComparison.Ordinal) ? "vk2.a"
            : trimmed.StartsWith("vk1.a.", StringComparison.Ordinal) ? "vk1.a"
            : trimmed.StartsWith("vk1.", StringComparison.Ordinal) ? "vk1"
            : trimmed.StartsWith("vk2.", StringComparison.Ordinal) ? "vk2"
            : "classic";
        return $"{prefix}, {trimmed.Length} симв.";
    }

    public static async Task<VkAuthResult> ExchangeCodeAsync(
        string code,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return new VkAuthResult(false, null, 0, "Код авторизации VK пуст.");
        }

        using var content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = WebClientId,
            ["client_secret"] = WebClientSecret,
            ["redirect_uri"] = WebRedirectUri,
            ["code"] = code.Trim(),
            ["v"] = CompatApiVersion,
        });
        using var request = new HttpRequestMessage(
            HttpMethod.Post,
            "https://oauth.vk.com/access_token")
        {
            Content = content,
        };
        request.Headers.Accept.ParseAdd("application/json");

        try
        {
            using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;
            if (root.TryGetProperty("access_token", out var tokenElement))
            {
                var token = tokenElement.GetString() ?? string.Empty;
                var userId = root.TryGetProperty("user_id", out var idElement)
                             && idElement.TryGetInt64(out var id)
                    ? id
                    : 0;
                return new VkAuthResult(true, token, userId, null);
            }

            var error = root.TryGetProperty("error_description", out var description)
                ? description.GetString()
                : root.TryGetProperty("error", out var errorElement)
                    ? errorElement.GetString()
                    : null;
            return new VkAuthResult(
                false,
                null,
                0,
                string.IsNullOrWhiteSpace(error)
                    ? "VK не выдал access_token по коду авторизации."
                    : error);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new VkAuthResult(false, null, 0, "Обмен кода VK: " + ex.Message);
        }
    }

    public static async Task<VkAuthResult> LoginAsync(
        string login,
        string password,
        VkChallengeHandler? challengeHandler,
        VkAuthTokenTransport? tokenTransport = null,
        VkAuthTokenTransport? apiTransport = null,
        CancellationToken cancellationToken = default)
    {
        var code = string.Empty;
        var captchaSid = string.Empty;
        var captchaKey = string.Empty;
        var captchaSuccessToken = string.Empty;
        var validationSid = string.Empty;
        string? validationInitialType = null;
        string? validationMask = null;
        string? validationResponseType = null;
        string? validationError = null;
        var validationCodeRequested = false;
        VkChallengeResendHandler resendValidationCode = async resendToken =>
        {
            if (validationSid.Length == 0)
            {
                return "Код уже нельзя отправить повторно — начните вход заново.";
            }

            var state = await RequestValidationCodeAsync(validationSid, apiTransport, resendToken)
                .ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(state.PhoneMask))
            {
                validationMask = state.PhoneMask;
            }

            if (string.IsNullOrWhiteSpace(state.Error))
            {
                validationResponseType = state.ValidationType;
                validationError = null;
            }

            return BuildTwoFactorMessage(
                validationInitialType,
                state.ValidationType,
                validationMask,
                state.Error);
        };

        for (var attempt = 0; attempt < 8; attempt++)
        {
            var form = new Dictionary<string, string>
            {
                ["grant_type"] = "password",
                ["client_id"] = ClientId,
                ["client_secret"] = ClientSecret,
                ["username"] = login,
                ["password"] = password,
                ["scope"] = "audio,offline",
                ["2fa_supported"] = "1",
                ["force_sms"] = "1",
                ["v"] = AuthApiVersion,
            };

            if (code.Length > 0)
            {
                form["code"] = code;
            }

            if (captchaSid.Length > 0 && captchaKey.Length > 0)
            {
                form["captcha_sid"] = captchaSid;
                form["captcha_key"] = captchaKey;
            }

            if (captchaSuccessToken.Length > 0)
            {
                // Новый VK ID captcha: вместо картинки браузер возвращает success_token.
                form["success_token"] = captchaSuccessToken;
            }

            // Запрос идёт GET-ом с query-параметрами (как в vkpymusic/vk-desktop).
            var query = string.Join(
                "&",
                form.Select(pair =>
                    Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
            var url = TokenUrl + "?" + query;

            string body;
            try
            {
                if (tokenTransport is not null)
                {
                    body = await tokenTransport(url, cancellationToken).ConfigureAwait(false);
                }
                else
                {
                    // Запасной путь без WebView2: максимально похожие на Chrome заголовки.
                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.UserAgent.ParseAdd(VkMobileUserAgent);
                    request.Headers.Accept.ParseAdd("*/*");
                    using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                    body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new VkAuthResult(false, null, 0, "Не удалось связаться с VK: " + ex.Message);
            }

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(body);
            }
            catch (JsonException)
            {
                return new VkAuthResult(false, null, 0, "VK вернул неожиданный ответ при входе. Попробуйте ещё раз.");
            }

            using var _ = doc;
            var root = doc.RootElement;
            if (root.TryGetProperty("access_token", out var tokenElement))
            {
                var token = tokenElement.GetString() ?? string.Empty;
                var userId = root.TryGetProperty("user_id", out var idElement)
                             && idElement.TryGetInt64(out var id)
                    ? id
                    : 0;
                long? expiresIn = null;
                if (root.TryGetProperty("expires_in", out var expiresElement))
                {
                    if (expiresElement.ValueKind == JsonValueKind.Number
                        && expiresElement.TryGetInt64(out var expiresNumber))
                    {
                        expiresIn = expiresNumber;
                    }
                    else if (expiresElement.ValueKind == JsonValueKind.String
                             && long.TryParse(
                                 expiresElement.GetString(),
                                 NumberStyles.Integer,
                                 CultureInfo.InvariantCulture,
                                 out var expiresParsed))
                    {
                        expiresIn = expiresParsed;
                    }
                }

                return new VkAuthResult(true, token, userId, null, null, expiresIn);
            }

            var error = root.TryGetProperty("error", out var errorElement)
                ? errorElement.GetString() ?? string.Empty
                : string.Empty;
            var description = root.TryGetProperty("error_description", out var descriptionElement)
                ? descriptionElement.GetString() ?? string.Empty
                : string.Empty;
            var errorType = root.TryGetProperty("error_type", out var typeElement)
                ? typeElement.GetString() ?? string.Empty
                : string.Empty;

            if (string.Equals(error, "need_captcha", StringComparison.OrdinalIgnoreCase))
            {
                captchaSid = root.TryGetProperty("captcha_sid", out var sidElement)
                    ? sidElement.GetString() ?? string.Empty
                    : string.Empty;
                var image = root.TryGetProperty("captcha_img", out var imageElement)
                    ? imageElement.GetString()
                    : null;
                var redirectUri = root.TryGetProperty("redirect_uri", out var redirectElement)
                    ? redirectElement.GetString()
                    : null;
                if (string.IsNullOrWhiteSpace(redirectUri)
                    && root.TryGetProperty("captcha_redirect_uri", out var captchaRedirect)
                    && captchaRedirect.ValueKind == JsonValueKind.String)
                {
                    redirectUri = captchaRedirect.GetString();
                }

                if (string.IsNullOrWhiteSpace(redirectUri)
                    && root.TryGetProperty("captcha_url", out var captchaUrl)
                    && captchaUrl.ValueKind == JsonValueKind.String)
                {
                    redirectUri = captchaUrl.GetString();
                }
                if (challengeHandler is null)
                {
                    return new VkAuthResult(false, null, 0, "VK требует ввод капчи.");
                }

                // VK всё чаще отдаёт старую captcha_img как заглушку «Картинка не
                // поддерживается. Установите новую версию приложения», даже если
                // рядом есть redirect_uri. Поэтому современную браузерную капчу
                // (VK ID / success_token) предпочитаем всегда, когда есть redirect_uri.
                var usesBrowserCaptcha = !string.IsNullOrWhiteSpace(redirectUri);
                var answer = await challengeHandler(
                        usesBrowserCaptcha
                            ? new VkChallenge(
                                VkChallengeKind.Captcha,
                                "Подтвердите, что вы не робот",
                                null,
                                null,
                                redirectUri)
                            : new VkChallenge(
                                VkChallengeKind.Captcha,
                                "Введите код с картинки",
                                image,
                                null,
                                null,
                                captchaSid),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(answer))
                {
                    return new VkAuthResult(false, null, 0, "Вход отменён.");
                }

                if (usesBrowserCaptcha)
                {
                    captchaSuccessToken = answer.Trim();
                    // captcha_sid оставляем: VK ID может проверить пару sid + success_token.
                    captchaKey = string.Empty;
                }
                else
                {
                    captchaKey = answer.Trim();
                    captchaSuccessToken = string.Empty;
                }

                continue;
            }

            if (string.Equals(error, "need_validation", StringComparison.OrdinalIgnoreCase))
            {
                var sid = root.TryGetProperty("validation_sid", out var validationElement)
                    ? validationElement.GetString() ?? string.Empty
                    : string.Empty;
                var mask = ReadJsonString(root, "phone_mask");
                var initialType = ReadJsonString(root, "validation_type");

                if (sid.Length == 0 || challengeHandler is null)
                {
                    return new VkAuthResult(false, null, 0, "VK требует двухфакторную авторизацию.");
                }

                var sameChallenge = validationCodeRequested
                                    && string.Equals(validationSid, sid, StringComparison.Ordinal);
                if (!sameChallenge)
                {
                    validationSid = sid;
                    validationInitialType = initialType;
                    validationMask = mask;
                    validationResponseType = null;
                    validationError = null;

                    // Просим VK отправить код через тот же Chromium-транспорт, что и токен:
                    // прямой .NET-запрос VK часто отклоняет (flood control), и SMS не приходит.
                    var codeState = await RequestValidationCodeAsync(sid, apiTransport, cancellationToken)
                        .ConfigureAwait(false);
                    validationResponseType = codeState.ValidationType;
                    validationError = codeState.Error;
                    if (!string.IsNullOrWhiteSpace(codeState.PhoneMask))
                    {
                        validationMask = codeState.PhoneMask;
                    }

                    validationCodeRequested = true;
                }

                // Повторный need_validation с тем же sid после неверного кода не шлёт новую SMS сам.
                var challengeMessage = code.Length > 0 && sameChallenge
                    ? "Неверный код. Введите код ещё раз."
                    : BuildTwoFactorMessage(
                        validationInitialType,
                        validationResponseType,
                        validationMask,
                        validationError);
                var answer = await challengeHandler(
                        new VkChallenge(
                            VkChallengeKind.TwoFactor,
                            challengeMessage,
                            null,
                            validationMask,
                            Resend: resendValidationCode),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(answer))
                {
                    return new VkAuthResult(false, null, 0, "Вход отменён.");
                }

                code = answer.Trim();
                continue;
            }

            if (string.Equals(error, "invalid_request", StringComparison.OrdinalIgnoreCase)
                && challengeHandler is not null)
            {
                VkChallengeResendHandler? resend = validationSid.Length > 0 ? resendValidationCode : null;
                var answer = await challengeHandler(
                        new VkChallenge(
                            VkChallengeKind.TwoFactor,
                            "Неверный код. Введите код ещё раз."
                            + (resend is not null ? " Если код не пришёл, нажмите «Отправить код ещё раз»." : string.Empty),
                            null,
                            validationMask,
                            Resend: resend),
                        cancellationToken)
                    .ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(answer))
                {
                    return new VkAuthResult(false, null, 0, "Вход отменён.");
                }

                code = answer.Trim();
                continue;
            }

            if (errorType.Contains("password_bruteforce", StringComparison.OrdinalIgnoreCase)
                || error.StartsWith("9;", StringComparison.Ordinal))
            {
                return new VkAuthResult(
                    false,
                    null,
                    0,
                    "VK временно ограничил вход после нескольких попыток. Попробуйте позже.");
            }

            if (string.Equals(error, "invalid_client", StringComparison.OrdinalIgnoreCase))
            {
                return new VkAuthResult(
                    false,
                    null,
                    0,
                    string.IsNullOrWhiteSpace(description)
                        ? "Неверный логин или пароль, либо VK отклонил вход."
                        : description);
            }

            return new VkAuthResult(
                false,
                null,
                0,
                string.IsNullOrWhiteSpace(description) ? "VK отклонил вход." : description);
        }

        return new VkAuthResult(false, null, 0, "Не удалось завершить вход в VK.");
    }

    private readonly record struct ValidationCodeState(
        string? ValidationType,
        string? PhoneMask,
        string? Error);

    private static string? ReadJsonString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object
        && element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static async Task<ValidationCodeState> RequestValidationCodeAsync(
        string sid,
        VkAuthTokenTransport? apiTransport,
        CancellationToken cancellationToken)
    {
        var url = CompatApiUrl + "auth.validatePhone?sid=" + Uri.EscapeDataString(sid)
                  + "&v=" + AuthApiVersion + "&https=1&lang=ru&extended=1";
        try
        {
            string body;
            if (apiTransport is not null)
            {
                body = await apiTransport(url, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd(VkMobileUserAgent);
                using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
                body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }

            return ParseValidationCodeResponse(body);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new ValidationCodeState(null, null, "не удалось связаться с VK: " + ex.Message);
        }
    }

    private static ValidationCodeState ParseValidationCodeResponse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return new ValidationCodeState(null, null, "VK вернул пустой ответ");
        }

        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return new ValidationCodeState(null, null, "VK вернул неожиданный ответ");
            }

            if (root.TryGetProperty("response", out var response) && response.ValueKind == JsonValueKind.Object)
            {
                return new ValidationCodeState(
                    ReadJsonString(response, "validation_type"),
                    ReadJsonString(response, "phone_mask"),
                    null);
            }

            if (root.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var code = error.TryGetProperty("error_code", out var codeElement)
                           && codeElement.TryGetInt32(out var parsedCode)
                    ? parsedCode
                    : 0;
                var message = ReadJsonString(error, "error_msg");
                if (code == 14)
                {
                    return new ValidationCodeState(
                        null,
                        ReadJsonString(error, "phone_mask"),
                        "VK запросил проверку капчей — автоматически отправить SMS не получилось. Войдите по токену или попробуйте позже");
                }

                return new ValidationCodeState(
                    null,
                    ReadJsonString(error, "phone_mask"),
                    string.IsNullOrWhiteSpace(message) ? $"VK вернул ошибку {code}" : message);
            }

            return new ValidationCodeState(null, null, "VK вернул неожиданный ответ");
        }
        catch (JsonException)
        {
            return new ValidationCodeState(null, null, "VK вернул не-JSON ответ");
        }
    }

    private static string BuildTwoFactorMessage(
        string? initialType,
        string? responseType,
        string? phoneMask,
        string? requestError)
    {
        var maskText = string.IsNullOrWhiteSpace(phoneMask) ? string.Empty : " на номер " + phoneMask.Trim();
        var type = (responseType ?? initialType ?? string.Empty).Trim().ToLowerInvariant();
        if (!string.IsNullOrWhiteSpace(requestError))
        {
            return "Не удалось попросить VK отправить код: " + requestError.Trim()
                   + ". Можно ввести код вручную или нажать «Отправить код ещё раз».";
        }

        if (type.Contains("callreset"))
        {
            return "VK сейчас позвонит" + maskText
                   + ". Введите последние 4 цифры входящего номера (код из SMS не отправляется).";
        }

        if (type.Contains("sms"))
        {
            return "Код подтверждения отправлен по SMS" + maskText
                   + ". Введите его ниже. Если SMS не пришло — нажмите «Отправить код ещё раз».";
        }

        if (type.Contains("app") || type.Contains("push"))
        {
            return "VK отправил запрос на подтверждение в приложение VK" + maskText
                   + ". Подтвердите вход в приложении или введите код оттуда. Если уведомление не пришло — нажмите «Отправить код ещё раз».";
        }

        if (type.Contains("email"))
        {
            return "Код подтверждения отправлен на привязанную почту. Введите его ниже.";
        }

        return "VK запросил подтверждение входа" + maskText
               + ". Введите код из SMS или приложения VK. Если код не пришёл — нажмите «Отправить код ещё раз».";
    }

    public static async Task<(VkClientKind? Client, VkApiMode Mode, string? Error)> ProbeAudioAsync(
        string token,
        CancellationToken cancellationToken = default)
    {
        var lastError = "VK не разрешил доступ к музыке для этого токена.";
        // Сначала пробуем официальный Android-клиент (его UA использовался при
        // получении токена), затем остальные. Для каждого клиента перебираем
        // варианты хоста/версии/метода: токены старого Android-приложения VK
        // может отклонять на api.vk.ru или с версией выше 5.131.
        var clients = new[] { VkClientKind.VkMobile, VkClientKind.Android, VkClientKind.Kate };
        var modes = new[]
        {
            VkApiMode.ComV131Post,
            VkApiMode.ComV131Get,
            VkApiMode.ComV207Post,
            VkApiMode.RuV131Post,
            VkApiMode.RuV207Post,
        };
        foreach (var client in clients)
        {
            foreach (var mode in modes)
            {
                var service = new VkMusicService(token, client, mode);
                try
                {
                    await service.CallAsync(
                            "audio.get",
                            new Dictionary<string, string> { ["count"] = "1" },
                            cancellationToken)
                        .ConfigureAwait(false);
                    return (client, mode, null);
                }
                catch (VkApiException ex)
                {
                    lastError = ex.Message;
                    // 5/6/9 — токен или сессия недействительны в любом режиме,
                    // дальнейшие комбинации ничего не изменят.
                    if (ex.Code is 5 or 6 or 9)
                    {
                        return (null, mode, ex.Message);
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                }
            }
        }

        return (null, VkApiMode.ComV131Post, lastError);
    }

    public async Task<VkAudioTrack> EnsurePlayableAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(track.Url))
        {
            return track;
        }

        var audioId = string.IsNullOrWhiteSpace(track.AccessKey)
            ? track.Key
            : $"{track.Key}_{track.AccessKey}";
        var response = await CallAsync(
                "audio.getById",
                new Dictionary<string, string> { ["audios"] = audioId },
                cancellationToken)
            .ConfigureAwait(false);
        var parsed = ParseTracks(response);
        var found = parsed.FirstOrDefault(item =>
            item.Key == track.Key
            && (string.IsNullOrWhiteSpace(track.AccessKey)
                || string.Equals(item.AccessKey, track.AccessKey, StringComparison.Ordinal)));
        if (found is null)
        {
            // VK иногда возвращает тот же трек без access_key. Принимаем
            // только однозначное совпадение по ключу, без случайного выбора.
            var sameKey = parsed.Where(item => item.Key == track.Key).ToList();
            if (sameKey.Count == 1)
            {
                found = sameKey[0];
            }
        }

        if (found is null || string.IsNullOrWhiteSpace(found.Url))
        {
            throw new VkApiException(0, "VK не вернул ссылку для воспроизведения этого трека.");
        }

        track.Url = found.Url;
        track.AccessKey = found.AccessKey;
        track.Album ??= found.Album;
        track.MainArtists ??= found.MainArtists;
        track.HasLyrics |= found.HasLyrics;
        track.IsExplicit |= found.IsExplicit;
        track.IsExplicitLegacy |= found.IsExplicitLegacy;
        track.IsCensored |= found.IsCensored;
        return track;
    }

    public static string? GetCachedPlaybackFile(VkAudioTrack track)
    {
        var directory = Path.Combine(AppPaths.DataDir, "cache", "music");
        var stems = new[]
        {
            CacheStem(track),
            $"{track.OwnerId}_{track.Id}",
        };

        foreach (var stem in stems.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var extension in new[] { ".mp3", ".aac", ".m4a" })
            {
                var path = Path.Combine(directory, stem + extension);
                if (File.Exists(path))
                {
                    return path;
                }
            }
        }

        return null;
    }

    public static string CacheDirectory => Path.Combine(AppPaths.DataDir, "cache", "music");

    public static string CacheMetadataPath(string stem) =>
        Path.Combine(CacheDirectory, stem + ".track.json");

    public static void WriteCacheMetadata(VkAudioTrack track)
    {
        try
        {
            var stem = CacheStem(track);
            if (string.IsNullOrWhiteSpace(stem))
            {
                return;
            }

            var directory = CacheDirectory;
            Directory.CreateDirectory(directory);
            var metadata = new VkAudioTrack
            {
                Id = track.Id,
                OwnerId = track.OwnerId,
                Artist = track.Artist,
                Title = track.Title,
                Duration = track.Duration,
                Service = track.Service,
                Album = track.Album,
                MainArtists = track.MainArtists,
                HasLyrics = track.HasLyrics,
                IsExplicit = track.IsExplicit,
                IsExplicitLegacy = track.IsExplicitLegacy,
            };
            var json = JsonSerializer.Serialize(metadata, JsonOptions);
            var path = CacheMetadataPath(stem);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json);
                File.Move(temp, path, true);
            }
            finally
            {
                try
                {
                    if (File.Exists(temp))
                    {
                        File.Delete(temp);
                    }
                }
                catch (Exception)
                {
                    // Временный файл не критичен.
                }
            }
        }
        catch (Exception)
        {
            // Метаданные нужны только для удобного списка — кэш важнее.
        }
    }

    public static VkAudioTrack? ReadCacheMetadata(string stem)
    {
        try
        {
            var path = CacheMetadataPath(stem);
            if (!File.Exists(path))
            {
                return null;
            }

            var track = JsonSerializer.Deserialize<VkAudioTrack>(
                File.ReadAllText(path),
                JsonOptions);
            if (track is null || track.Id <= 0)
            {
                return null;
            }

            track.Url = string.Empty;
            track.ExternalId = null;
            track.IsLocalDownload = true;
            return track;
        }
        catch (Exception)
        {
            return null;
        }
    }

    public static bool HasCleanCachedPlayback(VkAudioTrack track)
    {
        var file = GetCachedPlaybackFile(track);
        return file is not null && IsCleanCacheFile(file);
    }

    /// <summary>
    /// Проверяет sidecar-метку «чистой» версии. Метка хранит длину файла,
    /// поэтому старые или подложные метки без длины не принимаются.
    /// </summary>
    public static bool IsCleanCacheFile(string path)
    {
        var marker = path + ".clean";
        try
        {
            if (!File.Exists(path) || !File.Exists(marker))
            {
                return false;
            }

            var text = File.ReadAllText(marker).Trim();
            var separator = text.LastIndexOf('|');
            if (separator <= 0
                || !long.TryParse(
                    text[(separator + 1)..],
                    System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture,
                    out var length))
            {
                return false;
            }

            return new FileInfo(path).Length == length;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Держит кэш прослушанных треков в разумных пределах: старые файлы удаляются,
    /// чтобы папка cache/music не росла бесконечно.
    /// </summary>
    public static void PrunePlaybackCache(int maxFiles = 5000, long maxBytes = 0)
    {
        if (!CachePruneGate.Wait(0))
        {
            return;
        }

        try
        {
            var limitBytes = maxBytes > 0 ? maxBytes : _playbackCacheLimitBytes;
            var directory = Path.Combine(AppPaths.DataDir, "cache", "music");
            if (!Directory.Exists(directory))
            {
                return;
            }

            var cutoff = DateTime.UtcNow - TimeSpan.FromMinutes(2);
            var info = new DirectoryInfo(directory);

            // Обрезки неудачных загрузок и осиротевшие .clean-метки.
            foreach (var part in info.EnumerateFiles("*.part", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    if (part.LastWriteTimeUtc < DateTime.UtcNow - TimeSpan.FromMinutes(30))
                    {
                        part.Delete();
                    }
                }
                catch (Exception)
                {
                    // Обрезок занят — пропускаем.
                }
            }

            foreach (var mark in info.EnumerateFiles("*.clean", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var basePath = mark.FullName[..^6];
                    if (!File.Exists(basePath))
                    {
                        mark.Delete();
                    }
                }
                catch (Exception)
                {
                    // Метка занята — пропускаем.
                }
            }

            foreach (var mark in info.EnumerateFiles("*.censored", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    // Метка относится к аудиофайлу с тем же stem.
                    var stem = mark.FullName[..^9];
                    if (!File.Exists(stem + ".mp3")
                        && !File.Exists(stem + ".aac")
                        && !File.Exists(stem + ".m4a"))
                    {
                        mark.Delete();
                    }
                }
                catch (Exception)
                {
                    // Метка занята — пропускаем.
                }
            }

            foreach (var meta in info.EnumerateFiles("*.track.json", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var stem = meta.FullName[..^11];
                    if (!File.Exists(stem + ".mp3")
                        && !File.Exists(stem + ".aac")
                        && !File.Exists(stem + ".m4a"))
                    {
                        meta.Delete();
                    }
                }
                catch (Exception)
                {
                    // Метаданные не критичны.
                }
            }

            if (!_protectedKeysReady)
            {
                // Пока любимые не загружены, аудиофайлы не трогаем.
                return;
            }

            var files = info
                .EnumerateFiles("*", SearchOption.TopDirectoryOnly)
                .Where(file => string.Equals(file.Extension, ".mp3", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(file.Extension, ".aac", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(file.Extension, ".m4a", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .ToList();
            long total = files.Sum(file => file.Length);
            for (var i = files.Count - 1; i >= 0 && (i >= maxFiles || total > limitBytes); i--)
            {
                var file = files[i];
                if (file.LastWriteTimeUtc > cutoff || IsProtectedCacheFile(file.FullName))
                {
                    continue;
                }

                try
                {
                    var size = file.Length;
                    file.Delete();
                    total -= size;
                }
                catch (Exception)
                {
                    // Файл мог использоваться плеером — пропускаем.
                    continue;
                }

                try
                {
                    File.Delete(file.FullName + ".clean");
                    File.Delete(file.FullName + ".censored");
                    File.Delete(CacheMetadataPath(Path.GetFileNameWithoutExtension(file.Name)));
                }
                catch (Exception)
                {
                    // Метка не критична.
                }

            }
        }
        catch (Exception)
        {
            // Чистка кэша не должна мешать запуску музыки.
        }
        finally
        {
            CachePruneGate.Release();
        }
    }

    private static void ScheduleCachePrune()
    {
        _ = Task.Run(() => PrunePlaybackCache());
    }


    /// <summary>Скачивает трек во временный кеш и возвращает локальный файл для проигрывания.</summary>
    public async Task<string> PreparePlaybackFileAsync(
        VkAudioTrack track,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var directory = Path.Combine(AppPaths.DataDir, "cache", "music");
        var stem = CacheStem(track);
        var mp3Path = Path.Combine(directory, stem + ".mp3");
        var aacPath = Path.Combine(directory, stem + ".aac");
        var m4aPath = Path.Combine(directory, stem + ".m4a");
        var cachePaths = new[] { mp3Path, aacPath, m4aPath };
        var knownClean = !track.IsCensored;

        string? FindCachedFile()
        {
            foreach (var candidate in cachePaths)
            {
                if (File.Exists(candidate)
                    && (knownClean || IsCleanCacheFile(candidate)))
                {
                    return candidate;
                }
            }

            return null;
        }

        var cachedFile = FindCachedFile();
        if (cachedFile is not null)
        {
            WriteCacheMetadata(track);
            progress?.Report(100);
            return cachedFile;
        }

        track = await EnsurePlayableAsync(track, cancellationToken).ConfigureAwait(false);
        Directory.CreateDirectory(directory);
        cachedFile = FindCachedFile();
        if (cachedFile is not null)
        {
            WriteCacheMetadata(track);
            progress?.Report(100);
            return cachedFile;
        }

        if (string.IsNullOrWhiteSpace(track.Url))
        {
            throw new InvalidOperationException("Не удалось получить ссылку на трек.");
        }

        if (track.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase))
        {
            var path = await DownloadHlsAsync(
                    track.Url,
                    Path.Combine(directory, stem),
                    progress,
                    cancellationToken)
                .ConfigureAwait(false);
            WriteCacheMetadata(track);
            ScheduleCachePrune();
            return path;
        }

        var bytes = await GetBytesAsync(track.Url, cancellationToken).ConfigureAwait(false);
        // В FkCensorData встречаются не только MP3, но и M4A (MP4-контейнер).
        // Храним такой файл с правильным расширением, чтобы его понимали и
        // WPF MediaPlayer, и NAudio (ускорение/эквалайзер).
        var targetPath = LooksLikeMp4Container(bytes) ? m4aPath : mp3Path;
        await WriteAtomicAsync(targetPath, bytes, cancellationToken).ConfigureAwait(false);
        if (!knownClean)
        {
            // Новый файл скачан из обычного источника: старые метки чистой
            // версии больше не относятся к этим байтам.
            TryDeleteSidecars(targetPath);
        }

        WriteCacheMetadata(track);
        progress?.Report(100);
        ScheduleCachePrune();
        return targetPath;
    }

    private static bool LooksLikeMp4Container(byte[] bytes) =>
        bytes.Length >= 12
        && bytes[4] == (byte)'f'
        && bytes[5] == (byte)'t'
        && bytes[6] == (byte)'y'
        && bytes[7] == (byte)'p';

    private static void TryDeleteSidecars(string path)
    {
        try
        {
            File.Delete(path + ".clean");
        }
        catch (Exception)
        {
            // Метка не критична.
        }
    }

    private static async Task WriteAtomicAsync(
        string path,
        byte[] bytes,
        CancellationToken cancellationToken)
    {
        var part = path + "." + Guid.NewGuid().ToString("N") + ".part";
        try
        {
            await File.WriteAllBytesAsync(part, bytes, cancellationToken).ConfigureAwait(false);
            File.Move(part, path, true);
        }
        finally
        {
            try
            {
                if (File.Exists(part))
                {
                    File.Delete(part);
                }
            }
            catch (Exception)
            {
                // Обрезок удалится при следующей чистке кэша.
            }
        }
    }

    private async Task<string> DownloadHlsAsync(
        string url,
        string outputBasePath,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        var manifestUri = new Uri(url);
        var manifest = await GetStringAsync(manifestUri, cancellationToken).ConfigureAwait(false);

        if (manifest.Contains("#EXT-X-STREAM-INF", StringComparison.Ordinal))
        {
            var variant = manifest
                .Split('\n')
                .Select(line => line.Trim())
                .FirstOrDefault(line => line.Length > 0 && !line.StartsWith('#'))
                ?? throw new InvalidOperationException("VK вернул HLS-манифест без потока.");
            manifestUri = new Uri(manifestUri, variant);
            manifest = await GetStringAsync(manifestUri, cancellationToken).ConfigureAwait(false);
        }

        var segments = new List<HlsSegment>();
        var keyCache = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        byte[]? currentKey = null;
        byte[]? currentIv = null;
        long sequence = 0;

        foreach (var raw in manifest.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            if (line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal))
            {
                _ = long.TryParse(line["#EXT-X-MEDIA-SEQUENCE:".Length..], out sequence);
                continue;
            }

            if (line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal))
            {
                var attributes = ParseHlsAttributes(line["#EXT-X-KEY:".Length..]);
                var method = attributes.TryGetValue("METHOD", out var methodValue)
                    ? methodValue
                    : string.Empty;
                if (method.Equals("NONE", StringComparison.OrdinalIgnoreCase))
                {
                    currentKey = null;
                    currentIv = null;
                    continue;
                }

                if (!method.Equals("AES-128", StringComparison.OrdinalIgnoreCase)
                    || !attributes.TryGetValue("URI", out var keyUri)
                    || string.IsNullOrWhiteSpace(keyUri))
                {
                    throw new InvalidOperationException("HLS использует неподдерживаемое шифрование.");
                }

                var keyUrl = new Uri(manifestUri, keyUri);
                if (!keyCache.TryGetValue(keyUrl.ToString(), out currentKey))
                {
                    var keyBytes = await GetBytesAsync(keyUrl.ToString(), cancellationToken)
                        .ConfigureAwait(false);
                    if (keyBytes.Length != 16)
                    {
                        throw new InvalidOperationException("VK вернул ключ HLS неверного размера.");
                    }

                    currentKey = keyBytes;
                    keyCache[keyUrl.ToString()] = keyBytes;
                }

                currentIv = attributes.TryGetValue("IV", out var ivValue)
                    ? ParseHlsIv(ivValue)
                    : null;
                continue;
            }

            if (line.StartsWith('#'))
            {
                continue;
            }

            segments.Add(new HlsSegment(
                new Uri(manifestUri, line),
                currentKey,
                currentIv,
                sequence++));
        }

        if (segments.Count == 0)
        {
            throw new InvalidOperationException("VK вернул пустой HLS-поток.");
        }

        var segmentData = new byte[segments.Count][];
        using (var gate = new SemaphoreSlim(4))
        {
            var completed = 0;
            var downloads = Enumerable.Range(0, segments.Count).Select(async index =>
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    segmentData[index] = await GetBytesAsync(
                            segments[index].Uri.ToString(),
                            cancellationToken)
                        .ConfigureAwait(false);
                    var done = Interlocked.Increment(ref completed);
                    progress?.Report(done * 70.0 / segments.Count);
                }
                finally
                {
                    gate.Release();
                }
            });
            await Task.WhenAll(downloads).ConfigureAwait(false);
        }

        using var audio = new MemoryStream();
        var demuxer = new TsAudioDemuxer(audio);
        for (var i = 0; i < segments.Count; i++)
        {
            var segment = segments[i];
            var data = segmentData[i];
            if (segment.Key is not null)
            {
                data = DecryptHls(data, segment.Key, segment.Iv ?? SequenceIv(segment.Sequence));
            }

            demuxer.Write(data);
            progress?.Report(70 + (i + 1) * 30.0 / segments.Count);
        }

        if (audio.Length == 0)
        {
            throw new InvalidOperationException("В HLS-потоке VK не найден аудиопоток.");
        }

        var extension = demuxer.AudioStreamType is 0x0F or 0x11 ? ".aac" : ".mp3";
        var path = outputBasePath + extension;
        await WriteAtomicAsync(path, audio.ToArray(), cancellationToken).ConfigureAwait(false);
        return path;
    }

    private async Task<string> GetStringAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        ApplyHeaders(request, ClientKind, ApiMode == VkApiMode.RuV207Post);
        request.Headers.Accept.ParseAdd("*/*");
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<byte[]> GetBytesAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyHeaders(request, ClientKind, ApiMode == VkApiMode.RuV207Post);
        request.Headers.Accept.ParseAdd("*/*");
        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
    }

    private static Dictionary<string, string> ParseHlsAttributes(string value)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var match in Regex.Matches(value, "([A-Z0-9-]+)=(\"[^\"]*\"|[^,]*)")
                     .Cast<Match>())
        {
            var key = match.Groups[1].Value;
            var item = match.Groups[2].Value.Trim();
            if (item.StartsWith('"') && item.EndsWith('"') && item.Length >= 2)
            {
                item = item[1..^1];
            }

            result[key] = item;
        }

        return result;
    }

    private static byte[]? ParseHlsIv(string value)
    {
        var text = value.Trim();
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            text = text[2..];
        }

        if (text.Length != 32)
        {
            return null;
        }

        try
        {
            return Convert.FromHexString(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static byte[] SequenceIv(long sequence)
    {
        var iv = new byte[16];
        var bytes = BitConverter.GetBytes(sequence);
        if (BitConverter.IsLittleEndian)
        {
            Array.Reverse(bytes);
        }

        Buffer.BlockCopy(bytes, 0, iv, iv.Length - bytes.Length, bytes.Length);
        return iv;
    }

    private static byte[] DecryptHls(byte[] data, byte[] key, byte[] iv)
    {
        using var aes = Aes.Create();
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.None;
        aes.Key = key;
        aes.IV = iv;
        using var decryptor = aes.CreateDecryptor();
        var result = decryptor.TransformFinalBlock(data, 0, data.Length);
        if (result.Length > 0)
        {
            var padding = result[^1];
            if (padding is >= 1 and <= 16 && padding <= result.Length)
            {
                var valid = true;
                for (var i = result.Length - padding; i < result.Length; i++)
                {
                    if (result[i] != padding)
                    {
                        valid = false;
                        break;
                    }
                }

                if (valid)
                {
                    return result[..^padding];
                }
            }
        }

        return result;
    }

    private sealed record HlsSegment(Uri Uri, byte[]? Key, byte[]? Iv, long Sequence);

    private sealed class TsAudioDemuxer
    {
        private readonly MemoryStream _output;
        private int _pmtPid = -1;
        private int _audioPid = -1;

        public TsAudioDemuxer(MemoryStream output)
        {
            _output = output;
        }

        public byte? AudioStreamType { get; private set; }

        public void Write(byte[] data)
        {
            const int packetLength = 188;
            var offset = 0;
            while (offset + packetLength <= data.Length)
            {
                var packet = data.AsSpan(offset, packetLength);
                offset += packetLength;
                if (packet[0] != 0x47)
                {
                    continue;
                }

                var payloadStartFlag = (packet[1] & 0x40) != 0;
                var pid = ((packet[1] & 0x1F) << 8) | packet[2];
                var adaptationControl = (packet[3] & 0x30) >> 4;
                if (adaptationControl == 0)
                {
                    continue;
                }

                var payloadStart = 4;
                if (adaptationControl == 3)
                {
                    payloadStart = 5 + packet[4];
                }

                if (payloadStart >= packetLength)
                {
                    continue;
                }

                var payload = packet[payloadStart..];
                if (pid == 0 && payloadStartFlag)
                {
                    ParsePat(payload);
                }
                else if (pid == _pmtPid && payloadStartFlag)
                {
                    ParsePmt(payload);
                }
                else if (pid == _audioPid)
                {
                    AppendAudio(payload, payloadStartFlag);
                }
            }
        }

        private void ParsePat(ReadOnlySpan<byte> payload)
        {
            if (payload.Length < 8)
            {
                return;
            }

            var pointer = payload[0];
            if (pointer + 8 > payload.Length)
            {
                return;
            }

            var section = payload[(1 + pointer)..];
            if (section.Length < 8)
            {
                return;
            }

            var sectionLength = ((section[1] & 0x0F) << 8) | section[2];
            var sectionEnd = Math.Min(section.Length, 3 + sectionLength - 4);
            var p = 8;
            while (p + 4 <= sectionEnd)
            {
                var program = (section[p] << 8) | section[p + 1];
                if (program != 0)
                {
                    _pmtPid = ((section[p + 2] & 0x1F) << 8) | section[p + 3];
                    return;
                }

                p += 4;
            }
        }

        private void ParsePmt(ReadOnlySpan<byte> payload)
        {
            if (payload.Length < 12)
            {
                return;
            }

            var pointer = payload[0];
            if (pointer + 12 > payload.Length)
            {
                return;
            }

            var section = payload[(1 + pointer)..];
            if (section.Length < 12)
            {
                return;
            }

            var sectionLength = ((section[1] & 0x0F) << 8) | section[2];
            var programInfoLength = ((section[10] & 0x0F) << 8) | section[11];
            var p = 12 + programInfoLength;
            var sectionEnd = Math.Min(section.Length, 3 + sectionLength - 4);
            while (p + 5 <= sectionEnd)
            {
                var streamType = section[p];
                var pid = ((section[p + 1] & 0x1F) << 8) | section[p + 2];
                var infoLength = ((section[p + 3] & 0x0F) << 8) | section[p + 4];
                if (streamType is 0x03 or 0x04 or 0x0F or 0x11)
                {
                    _audioPid = pid;
                    AudioStreamType = streamType;
                    return;
                }

                p += 5 + infoLength;
            }
        }

        private void AppendAudio(ReadOnlySpan<byte> payload, bool payloadStartFlag)
        {
            if (payload.Length == 0)
            {
                return;
            }

            if (payloadStartFlag)
            {
                if (payload.Length < 9)
                {
                    return;
                }

                var headerDataLength = payload[8];
                var headerLength = 9 + headerDataLength;
                if (headerLength < payload.Length)
                {
                    _output.Write(payload[headerLength..]);
                }
            }
            else
            {
                _output.Write(payload);
            }
        }
    }

    public async Task<VkUserInfo?> GetUserInfoAsync(long userId, CancellationToken cancellationToken = default)    {
        var response = await CallAsync(
                "users.get",
                new Dictionary<string, string>
                {
                    ["user_ids"] = userId > 0 ? userId.ToString(CultureInfo.InvariantCulture) : string.Empty,
                    ["fields"] = "photo_200",
                },
                cancellationToken)
            .ConfigureAwait(false);

        if (response.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var users = JsonSerializer.Deserialize<List<VkUserInfo>>(response.GetRawText(), JsonOptions);
        return users?.FirstOrDefault();
    }

    public async Task<IReadOnlyList<VkFriend>> GetFriendsAsync(
        long userId,
        int count = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "friends.get",
                new Dictionary<string, string>
                {
                    ["user_id"] = userId > 0 ? userId.ToString(CultureInfo.InvariantCulture) : string.Empty,
                    ["fields"] = "photo_100,can_see_audio",
                    ["order"] = "hints",
                    ["count"] = count.ToString(CultureInfo.InvariantCulture),
                    ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                },
                cancellationToken)
            .ConfigureAwait(false);

        var items = response.ValueKind == JsonValueKind.Object
                    && response.TryGetProperty("items", out var value)
            ? value
            : response;
        if (items.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkFriend>();
        }

        var friends = JsonSerializer.Deserialize<List<VkFriend>>(items.GetRawText(), JsonOptions);
        return friends ?? new List<VkFriend>();
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetFavoritesAsync(
        long userId,
        int count = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "audio.get",
                new Dictionary<string, string>
                {
                    ["owner_id"] = userId.ToString(CultureInfo.InvariantCulture),
                    ["count"] = count.ToString(CultureInfo.InvariantCulture),
                    ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                },
                cancellationToken)
            .ConfigureAwait(false);
        return ParseTracks(response);
    }

    /// <summary>Общее количество любимых треков пользователя (поле count ответа audio.get).</summary>
    public async Task<int> GetFavoritesCountAsync(
        long userId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var response = await CallAsync(
                    "audio.get",
                    new Dictionary<string, string>
                    {
                        ["owner_id"] = userId.ToString(CultureInfo.InvariantCulture),
                        ["count"] = "1",
                        ["offset"] = "0",
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            if (response.ValueKind == JsonValueKind.Object
                && response.TryGetProperty("count", out var countValue)
                && countValue.TryGetInt32(out var count))
            {
                return Math.Max(0, count);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // При сбое счётчик покажет загруженное количество треков.
        }

        return 0;
    }

    public async Task<IReadOnlyList<VkPlaylist>> GetPlaylistsAsync(
        long userId,
        int count = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "audio.getPlaylists",
                new Dictionary<string, string>
                {
                    ["owner_id"] = userId.ToString(CultureInfo.InvariantCulture),
                    ["count"] = count.ToString(CultureInfo.InvariantCulture),
                    ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                    ["extended"] = "1",
                },
                cancellationToken)
            .ConfigureAwait(false);

        var items = response;
        var profileNames = new Dictionary<long, string>();
        var groupNames = new Dictionary<long, string>();

        if (response.ValueKind == JsonValueKind.Object)
        {
            if (response.TryGetProperty("items", out var value))
            {
                items = value;
            }

            if (response.TryGetProperty("profiles", out var profiles)
                && profiles.ValueKind == JsonValueKind.Array)
            {
                var list = JsonSerializer.Deserialize<List<VkUserInfo>>(profiles.GetRawText(), JsonOptions)
                           ?? new List<VkUserInfo>();
                foreach (var profile in list)
                {
                    if (!string.IsNullOrWhiteSpace(profile.DisplayName))
                    {
                        profileNames[profile.Id] = profile.DisplayName;
                    }
                }
            }

            if (response.TryGetProperty("groups", out var groups)
                && groups.ValueKind == JsonValueKind.Array)
            {
                var list = JsonSerializer.Deserialize<List<VkGroupInfo>>(groups.GetRawText(), JsonOptions)
                           ?? new List<VkGroupInfo>();
                foreach (var group in list)
                {
                    if (!string.IsNullOrWhiteSpace(group.Name))
                    {
                        groupNames[group.Id] = group.Name;
                    }
                }
            }
        }

        if (items.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkPlaylist>();
        }

        var playlists = JsonSerializer.Deserialize<List<VkPlaylist>>(items.GetRawText(), JsonOptions)
                        ?? new List<VkPlaylist>();
        foreach (var playlist in playlists)
        {
            // Для сохранённого чужого плейлиста настоящий автор — original.owner_id.
            var authorId = playlist.Original?.OwnerId ?? playlist.OwnerId;
            playlist.AuthorId = authorId;
            if (profileNames.TryGetValue(authorId, out var authorName))
            {
                playlist.AuthorName = authorName;
            }
            else if (authorId < 0 && groupNames.TryGetValue(-authorId, out var groupName))
            {
                playlist.AuthorName = groupName;
            }
        }

        return playlists;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetPlaylistTracksAsync(
        VkPlaylist playlist,
        int count = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, string>
        {
            ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
            ["album_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
            ["count"] = count.ToString(CultureInfo.InvariantCulture),
            ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrWhiteSpace(playlist.AccessKey))
        {
            parameters["access_key"] = playlist.AccessKey!;
        }

        var response = await CallAsync("audio.get", parameters, cancellationToken).ConfigureAwait(false);
        return ParseTracks(response);
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetMixAsync(
        long userId,
        int count = 50,
        CancellationToken cancellationToken = default)
    {
        var requested = Math.Clamp(count, 1, 100);
        VkApiException? authError = null;

        async Task<JsonElement> FetchStreamMixAsync()
        {
            try
            {
                return await CallAsync(
                        "audio.getStreamMixAudios",
                        new Dictionary<string, string>
                        {
                            ["mix_id"] = "common",
                            ["count"] = Math.Min(50, requested).ToString(CultureInfo.InvariantCulture),
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (VkApiException ex) when (ex.Code is 3 or 5)
            {
                authError ??= ex;
                return default;
            }
            catch (VkApiException)
            {
                return default;
            }
        }

        async Task<JsonElement> FetchRecommendationsAsync()
        {
            var parameters = new Dictionary<string, string>
            {
                ["count"] = requested.ToString(CultureInfo.InvariantCulture),
                ["offset"] = "0",
            };
            if (userId > 0)
            {
                parameters["user_id"] = userId.ToString(CultureInfo.InvariantCulture);
            }

            try
            {
                return await CallAsync("audio.getRecommendations", parameters, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (VkApiException ex) when (ex.Code is 3 or 5)
            {
                authError ??= ex;
                return default;
            }
            catch (VkApiException)
            {
                return default;
            }
        }

        // Один запрос микса (3-5 треков) и один запрос рекомендаций (до 100) идут параллельно.
        // Раньше микс собирался десятком последовательных запросов, из-за чего загрузка занимала ~10 секунд.
        var responses = await Task.WhenAll(FetchStreamMixAsync(), FetchRecommendationsAsync())
            .ConfigureAwait(false);

        var result = new List<VkAudioTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var response in responses)
        {
            if (response.ValueKind == JsonValueKind.Undefined)
            {
                continue;
            }

            foreach (var track in ParseTracks(response))
            {
                if (seen.Add(track.Key))
                {
                    result.Add(track);
                    if (result.Count >= requested)
                    {
                        return result;
                    }
                }
            }
        }

        if (result.Count == 0 && authError is not null)
        {
            throw authError;
        }

        return result;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetRecommendationsAsync(
        long userId,
        int count = 20,
        int offset = 0,
        string? target = null,
        string? targetAudio = null,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, string>
        {
            ["count"] = Math.Clamp(count, 1, 100).ToString(CultureInfo.InvariantCulture),
            ["offset"] = Math.Max(0, offset).ToString(CultureInfo.InvariantCulture),
            ["shuffle"] = "1",
        };
        if (userId > 0)
        {
            parameters["user_id"] = userId.ToString(CultureInfo.InvariantCulture);
        }

        if (!string.IsNullOrWhiteSpace(target))
        {
            parameters["target"] = target;
        }

        if (!string.IsNullOrWhiteSpace(targetAudio))
        {
            parameters["target_audio"] = targetAudio;
        }

        var response = await CallAsync("audio.getRecommendations", parameters, cancellationToken)
            .ConfigureAwait(false);
        return ParseTracks(response);
    }

    public async Task<VkArtistInfo?> SearchArtistAsync(
        string query,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "audio.searchArtists",
                new Dictionary<string, string>
                {
                    ["q"] = query.Trim(),
                    ["count"] = "5",
                    ["offset"] = "0",
                },
                cancellationToken)
            .ConfigureAwait(false);

        var items = response.ValueKind == JsonValueKind.Object
                    && response.TryGetProperty("items", out var value)
            ? value
            : response;
        if (items.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        VkArtistInfo? fallback = null;
        foreach (var item in items.EnumerateArray())
        {
            var name = GetString(item, "name") ?? GetString(item, "title");
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var photo = ExtractPhotoUrl(item, "photo")
                        ?? ExtractPhotoUrl(item, "photo_600")
                        ?? ExtractPhotoUrl(item, "photo_300");
            var banner = ExtractPhotoUrl(item, "banner")
                         ?? ExtractPhotoUrl(item, "banner_url")
                         ?? photo;
            var info = new VkArtistInfo
            {
                Id = GetId(item),
                Name = name,
                Domain = GetString(item, "domain"),
                PhotoUrl = photo,
                BannerUrl = banner,
                Description = GetString(item, "description") ?? GetString(item, "about"),
            };

            if (string.Equals(name.Trim(), query.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return info;
            }

            fallback ??= info;
        }

        return fallback;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetArtistTracksAsync(
        string artistId,
        string fallbackName,
        int count = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(artistId))
        {
            try
            {
                var response = await CallAsync(
                        "audio.getAudiosByArtist",
                        new Dictionary<string, string>
                        {
                            ["artist_id"] = artistId,
                            ["count"] = count.ToString(CultureInfo.InvariantCulture),
                            ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                var tracks = ParseTracks(response);
                if (tracks.Count > 0)
                {
                    return tracks;
                }
            }
            catch (VkApiException)
            {
                // Ниже откатываемся на поиск по имени.
            }
        }

        var fallback = await SearchAsync(fallbackName, count, offset, cancellationToken)
            .ConfigureAwait(false);
        return fallback
            .Where(track => track.DisplayArtist.Contains(
                fallbackName,
                StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    public async Task<IReadOnlyList<VkPlaylist>> GetArtistPlaylistsAsync(
        string artistName,
        string artistId = "",
        int count = 20,
        CancellationToken cancellationToken = default)
    {
        List<VkPlaylist>? playlists = null;
        try
        {
            var response = await CallAsync(
                    "audio.searchPlaylists",
                    new Dictionary<string, string>
                    {
                        ["q"] = artistName.Trim(),
                        ["count"] = count.ToString(CultureInfo.InvariantCulture),
                        ["offset"] = "0",
                        ["filters"] = "all",
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            var items = response.ValueKind == JsonValueKind.Object
                        && response.TryGetProperty("items", out var value)
                ? value
                : response;
            if (items.ValueKind == JsonValueKind.Array)
            {
                playlists = JsonSerializer.Deserialize<List<VkPlaylist>>(items.GetRawText(), JsonOptions);
            }
        }
        catch (VkApiException)
        {
            // Ниже попробуем альбомы исполнителя.
        }

        if (playlists is { Count: > 0 })
        {
            return playlists;
        }

        if (string.IsNullOrWhiteSpace(artistId))
        {
            return Array.Empty<VkPlaylist>();
        }

        try
        {
            var albumsResponse = await CallAsync(
                    "audio.getAlbumsByArtist",
                    new Dictionary<string, string>
                    {
                        ["artist_id"] = artistId,
                        ["count"] = count.ToString(CultureInfo.InvariantCulture),
                        ["offset"] = "0",
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            var albums = albumsResponse.ValueKind == JsonValueKind.Object
                         && albumsResponse.TryGetProperty("items", out var albumItems)
                ? albumItems
                : albumsResponse;
            if (albums.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<VkPlaylist>();
            }

            var result = new List<VkPlaylist>();
            foreach (var item in albums.EnumerateArray())
            {
                var album = new VkPlaylist
                {
                    Id = item.TryGetProperty("id", out var id) && id.TryGetInt64(out var albumId)
                        ? albumId
                        : 0,
                    OwnerId = item.TryGetProperty("owner_id", out var owner) && owner.TryGetInt64(out var ownerId)
                        ? ownerId
                        : 0,
                    Title = GetString(item, "title") ?? "Альбом",
                    Count = item.TryGetProperty("count", out var tracks) && tracks.TryGetInt32(out var trackCount)
                        ? trackCount
                        : 0,
                    AccessKey = GetString(item, "access_key"),
                };
                if (item.TryGetProperty("photo", out var photo))
                {
                    album.Photo = photo.Clone();
                }

                if (album.Id != 0)
                {
                    result.Add(album);
                }
            }

            return result;
        }
        catch (VkApiException)
        {
            return Array.Empty<VkPlaylist>();
        }
    }

    private static string GetId(JsonElement element)
    {
        if (element.TryGetProperty("id", out var id))
        {
            return id.ValueKind switch
            {
                JsonValueKind.String => id.GetString() ?? "",
                JsonValueKind.Number => id.GetRawText(),
                _ => "",
            };
        }

        return GetString(element, "domain") ?? "";
    }

    private static string? GetString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? ExtractPhotoUrl(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out var value))
        {
            return null;
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return value.GetString();
            case JsonValueKind.Object:
                foreach (var key in new[] { "photo_600", "photo_300", "photo_270", "photo_135", "photo_68", "photo_34", "url" })
                {
                    if (value.TryGetProperty(key, out var nested)
                        && nested.ValueKind == JsonValueKind.String)
                    {
                        return nested.GetString();
                    }
                }

                return null;
            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    var url = item.ValueKind == JsonValueKind.String
                        ? item.GetString()
                        : ExtractPhotoUrl(item, "url")
                          ?? ExtractPhotoUrl(item, "photo_600")
                          ?? ExtractPhotoUrl(item, "photo_300");
                    if (!string.IsNullOrWhiteSpace(url))
                    {
                        return url;
                    }
                }

                return null;
            default:
                return null;
        }
    }

    public async Task<IReadOnlyList<string>> GetLyricsAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken = default)
    {
        try
        {
            var parameters = new Dictionary<string, string>
            {
                ["audio_id"] = $"{track.OwnerId}_{track.Id}",
            };
            if (!string.IsNullOrWhiteSpace(track.AccessKey))
            {
                parameters["access_key"] = track.AccessKey;
            }

            var response = await CallAsync(
                    "audio.getLyrics",
                    parameters,
                    cancellationToken)
                .ConfigureAwait(false);

            if (!response.TryGetProperty("lyrics", out var lyrics)
                || lyrics.ValueKind != JsonValueKind.Object)
            {
                return Array.Empty<string>();
            }

            if (lyrics.TryGetProperty("text", out var text))
            {
                if (text.ValueKind == JsonValueKind.Array)
                {
                    return text.EnumerateArray()
                        .Where(item => item.ValueKind == JsonValueKind.String)
                        .Select(item => item.GetString() ?? string.Empty)
                        .ToArray();
                }

                if (text.ValueKind == JsonValueKind.String)
                {
                    return (text.GetString() ?? string.Empty)
                        .Replace("\r\n", "\n")
                        .Replace('\r', '\n')
                        .Split('\n');
                }
            }

            // VK всё чаще отдаёт текст только в timestamps: [{ begin: ms, end: ms, line: "..." }]
            // без поля text. Собираем из них обычный LRC, чтобы караоке
            // подсвечивало строки синхронно.
            if (lyrics.TryGetProperty("timestamps", out var timestamps)
                && timestamps.ValueKind == JsonValueKind.Array)
            {
                var timedLines = new List<string>();
                foreach (var item in timestamps.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.Object)
                    {
                        continue;
                    }

                    var line = GetString(item, "line");
                    if (string.IsNullOrWhiteSpace(line))
                    {
                        continue;
                    }

                    if (!item.TryGetProperty("begin", out var beginValue))
                    {
                        continue;
                    }

                    long beginMs;
                    if (beginValue.ValueKind == JsonValueKind.Number)
                    {
                        if (!beginValue.TryGetInt64(out beginMs))
                        {
                            if (!beginValue.TryGetDouble(out var beginDouble))
                            {
                                continue;
                            }

                            beginMs = (long)Math.Round(beginDouble);
                        }
                    }
                    else if (beginValue.ValueKind == JsonValueKind.String
                             && long.TryParse(beginValue.GetString(), out var parsedBegin))
                    {
                        beginMs = parsedBegin;
                    }
                    else
                    {
                        continue;
                    }

                    if (beginMs < 0)
                    {
                        beginMs = 0;
                    }

                    var minutes = beginMs / 60000;
                    var seconds = beginMs % 60000 / 1000;
                    var hundredths = beginMs % 1000 / 10;
                    timedLines.Add($"[{minutes:00}:{seconds:00}.{hundredths:00}] {line.Trim()}");
                }

                if (timedLines.Count > 0)
                {
                    return timedLines;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Lyrics are optional: fall back to Genius.
        }

        return Array.Empty<string>();
    }

    public async Task<VkAudioTrack?> GetTrackByIdAsync(
        long ownerId,
        long audioId,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "audio.getById",
                new Dictionary<string, string>
                {
                    ["audios"] = $"{ownerId}_{audioId}",
                },
                cancellationToken)
            .ConfigureAwait(false);
        return ParseTracks(response).FirstOrDefault();
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetTracksByIdsAsync(
        IReadOnlyList<string> audioIds,
        CancellationToken cancellationToken = default)
    {
        if (audioIds.Count == 0)
        {
            return Array.Empty<VkAudioTrack>();
        }

        var result = new List<VkAudioTrack>();
        var cancelled = false;
        foreach (var chunk in audioIds.Chunk(50))
        {
            if (cancelled)
            {
                break;
            }

            try
            {
                var response = await CallAsync(
                        "audio.getById",
                        new Dictionary<string, string>
                        {
                            ["audios"] = string.Join(",", chunk),
                        },
                        cancellationToken)
                    .ConfigureAwait(false);
                result.AddRange(ParseTracks(response));
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // Одна недоступная запись не должна отменять остальные:
                // повторяем пачку по одному id.
                foreach (var audioId in chunk)
                {
                    try
                    {
                        var single = await CallAsync(
                                "audio.getById",
                                new Dictionary<string, string>
                                {
                                    ["audios"] = audioId,
                                },
                                cancellationToken)
                            .ConfigureAwait(false);
                        result.AddRange(ParseTracks(single));
                    }
                    catch (OperationCanceledException)
                    {
                        cancelled = true;
                        break;
                    }
                    catch (Exception)
                    {
                        // Пропускаем недоступную запись.
                    }
                }
            }
        }

        return result;
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetAlbumTracksAsync(
        long ownerId,
        long albumId,
        string? accessKey = null,
        int count = 100,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var parameters = new Dictionary<string, string>
        {
            ["owner_id"] = ownerId.ToString(CultureInfo.InvariantCulture),
            ["album_id"] = albumId.ToString(CultureInfo.InvariantCulture),
            ["count"] = count.ToString(CultureInfo.InvariantCulture),
            ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrWhiteSpace(accessKey))
        {
            parameters["access_key"] = accessKey;
        }

        var response = await CallAsync("audio.get", parameters, cancellationToken)
            .ConfigureAwait(false);
        return ParseTracks(response);
    }

    public async Task<IReadOnlyList<VkAudioTrack>> SearchAsync(
        string query,
        int count = 50,
        int offset = 0,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "audio.search",
                new Dictionary<string, string>
                {
                    ["q"] = query.Trim(),
                    ["count"] = count.ToString(CultureInfo.InvariantCulture),
                    ["offset"] = offset.ToString(CultureInfo.InvariantCulture),
                    ["sort"] = "0",
                    ["autocomplete"] = "1",
                },
                cancellationToken)
            .ConfigureAwait(false);
        return ParseTracks(response);
    }

    public Task AddAsync(VkAudioTrack track, CancellationToken cancellationToken = default) =>
        CallAsync(
            "audio.add",
            TrackParameters(track),
            cancellationToken);

    public Task DeleteAsync(VkAudioTrack track, CancellationToken cancellationToken = default) =>
        CallAsync(
            "audio.delete",
            TrackParameters(track),
            cancellationToken);

    private static Dictionary<string, string> TrackParameters(VkAudioTrack track)
    {
        var parameters = new Dictionary<string, string>
        {
            ["audio_id"] = track.Id.ToString(CultureInfo.InvariantCulture),
            ["owner_id"] = track.OwnerId.ToString(CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrWhiteSpace(track.AccessKey))
        {
            parameters["access_key"] = track.AccessKey;
        }

        return parameters;
    }

    public Task AddToPlaylistAsync(
        VkPlaylist playlist,
        VkAudioTrack track,
        CancellationToken cancellationToken = default) =>
        CallAsync(
            "audio.addToPlaylist",
            new Dictionary<string, string>
            {
                ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
                ["playlist_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
                ["audio_ids"] = track.Key,
            },
            cancellationToken);

    public async Task AddToPlaylistAsync(
        VkPlaylist playlist,
        IReadOnlyCollection<VkAudioTrack> tracks,
        CancellationToken cancellationToken = default)
    {
        foreach (var chunk in tracks.Chunk(50))
        {
            await CallAsync(
                    "audio.addToPlaylist",
                    new Dictionary<string, string>
                    {
                        ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
                        ["playlist_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
                        ["audio_ids"] = string.Join(",", chunk.Select(track => track.Key)),
                    },
                    cancellationToken)
                .ConfigureAwait(false);

            // Не отправляем сотни треков одним потоком — VK включает
            // flood control и тогда весь перенос откатывается.
            await Task.Delay(120, cancellationToken).ConfigureAwait(false);
        }
    }

    public async Task RemoveFromPlaylistAsync(
        VkPlaylist playlist,
        IReadOnlyCollection<VkAudioTrack> tracks,
        CancellationToken cancellationToken = default)
    {
        foreach (var chunk in tracks.Chunk(50))
        {
            await CallAsync(
                    "audio.removeFromPlaylist",
                    new Dictionary<string, string>
                    {
                        ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
                        ["playlist_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
                        ["audio_ids"] = string.Join(",", chunk.Select(track => track.Key)),
                    },
                    cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Добавляет чужой плейлист (друга, сообщества, артиста) в плейлисты
    /// текущего пользователя (подписка VK). Метод VK переключает подписку,
    /// поэтому вызывать его можно только для плейлиста, которого ещё нет
    /// в библиотеке пользователя.
    /// </summary>
    public async Task<bool> FollowPlaylistAsync(
        VkPlaylist playlist,
        CancellationToken cancellationToken = default)
    {
        if (playlist is null || playlist.Id <= 0 || playlist.OwnerId == 0)
        {
            return false;
        }

        return await ToggleFollowPlaylistAsync(
                playlist.OwnerId,
                playlist.Id,
                playlist.AccessKey,
                playlist.FollowHash,
                cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Отписывает от чужого (сохранённого) плейлиста. Для подписанного
    /// плейлиста VK использует исходные owner_id/playlist_id из original.
    /// </summary>
    public async Task<bool> UnfollowPlaylistAsync(
        VkPlaylist playlist,
        long currentUserId = 0,
        CancellationToken cancellationToken = default)
    {
        if (playlist is null || playlist.Id <= 0)
        {
            return false;
        }

        var original = playlist.Original;
        var followed = playlist.Followed;
        var sourceOwner = original is not null && original.OwnerId != 0
            ? original.OwnerId
            : followed is not null && followed.OwnerId != 0
                ? followed.OwnerId
                : playlist.OwnerId;
        var sourceId = original is not null && original.PlaylistId > 0
            ? original.PlaylistId
            : followed is not null && followed.PlaylistId > 0
                ? followed.PlaylistId
                : playlist.Id;
        var sourceKey = original?.AccessKey ?? playlist.AccessKey;

        async Task<bool?> IsStillPresentAsync()
        {
            if (currentUserId <= 0)
            {
                return null;
            }

            try
            {
                // Даём VK немного времени применить изменение, затем проверяем
                // реальный список плейлистов, а не только ответ метода.
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    await Task.Delay(200, cancellationToken).ConfigureAwait(false);
                    var fresh = await GetPlaylistsAsync(currentUserId, 100, 0, cancellationToken)
                        .ConfigureAwait(false);
                    var present = fresh.Any(item =>
                        (item.OwnerId == playlist.OwnerId && item.Id == playlist.Id)
                        || (sourceOwner != 0 && sourceId > 0
                            && item.OwnerId == sourceOwner && item.Id == sourceId)
                        || (item.Original is not null
                            && item.Original.OwnerId == sourceOwner
                            && item.Original.PlaylistId == sourceId)
                        || (item.Followed is not null
                            && item.Followed.OwnerId == sourceOwner
                            && item.Followed.PlaylistId == sourceId));
                    if (!present)
                    {
                        return false;
                    }

                    if (attempt == 0)
                    {
                        await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                    }
                }

                return true;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Проверить не удалось — доверяем ответу метода.
                return null;
            }
        }

        async Task<bool> TryToggleAsync(long ownerId, long playlistId, string? accessKey)
        {
            if (ownerId == 0 || playlistId <= 0)
            {
                return false;
            }

            try
            {
                return await ToggleFollowPlaylistAsync(
                        ownerId,
                        playlistId,
                        accessKey,
                        playlist.FollowHash,
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (VkApiException ex) when (ex.Code == 5)
            {
                throw;
            }
            catch (Exception)
            {
                return false;
            }
        }

        async Task<bool> TryUnfollowMethodAsync(long ownerId, long playlistId, string? accessKey)
        {
            try
            {
                var parameters = new Dictionary<string, string>
                {
                    ["owner_id"] = ownerId.ToString(CultureInfo.InvariantCulture),
                    ["playlist_id"] = playlistId.ToString(CultureInfo.InvariantCulture),
                };
                if (!string.IsNullOrWhiteSpace(accessKey))
                {
                    parameters["access_key"] = accessKey;
                }

                await CallAsync("audio.unfollowPlaylist", parameters, cancellationToken)
                    .ConfigureAwait(false);
                return true;
            }
            catch (VkApiException ex) when (ex.Code == 5)
            {
                throw;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // 1. Основной путь: audio.followPlaylist по исходному плейлисту (toggle).
        var mutated = await TryToggleAsync(sourceOwner, sourceId, sourceKey).ConfigureAwait(false);
        var still = await IsStillPresentAsync().ConfigureAwait(false);
        if (still == false)
        {
            return true;
        }

        // 2. Если после toggle плейлист всё ещё в списке — пробуем метод отписки
        //    (в новых версиях VK он может называться иначе).
        if (still != false && sourceOwner != 0 && sourceId > 0)
        {
            var unfollowed = await TryUnfollowMethodAsync(sourceOwner, sourceId, sourceKey)
                .ConfigureAwait(false);
            if (unfollowed)
            {
                mutated = true;
                still = await IsStillPresentAsync().ConfigureAwait(false);
                if (still == false)
                {
                    return true;
                }
            }
        }

        // 3. Если это сохранённая копия в собственном аккаунте — удаляем её
        //    через audio.deletePlaylist (исходный чужой плейлист не трогаем).
        if (still != false
            && playlist.OwnerId != 0
            && (currentUserId <= 0 || playlist.OwnerId == currentUserId))
        {
            var deleted = await DeletePlaylistAsync(playlist, cancellationToken)
                .ConfigureAwait(false);
            if (deleted)
            {
                mutated = true;
                still = await IsStillPresentAsync().ConfigureAwait(false);
                if (still == false)
                {
                    return true;
                }
            }
        }

        // 4. Последняя попытка: toggle по собственному ref плейлиста, если он
        //    отличается от исходного (например, VK вернул сохранённую копию).
        if (still != false
            && (playlist.OwnerId != sourceOwner || playlist.Id != sourceId)
            && playlist.Id > 0)
        {
            var toggledOwn = await TryToggleAsync(playlist.OwnerId, playlist.Id, playlist.AccessKey)
                .ConfigureAwait(false);
            if (toggledOwn)
            {
                mutated = true;
                still = await IsStillPresentAsync().ConfigureAwait(false);
                if (still == false)
                {
                    return true;
                }
            }
        }

        // Если VK подтвердил, что плейлист всё ещё в библиотеке, не делаем вид,
        // что он удалён: иначе после перезапуска он «вернётся».
        if (still == true)
        {
            return false;
        }

        return mutated;
    }

    private async Task<bool> ToggleFollowPlaylistAsync(
        long ownerId,
        long playlistId,
        string? accessKey,
        string? followHash,
        CancellationToken cancellationToken)
    {
        var parameters = new Dictionary<string, string>
        {
            ["owner_id"] = ownerId.ToString(CultureInfo.InvariantCulture),
            ["playlist_id"] = playlistId.ToString(CultureInfo.InvariantCulture),
        };
        if (!string.IsNullOrWhiteSpace(accessKey))
        {
            parameters["access_key"] = accessKey;
        }

        if (!string.IsNullOrWhiteSpace(followHash))
        {
            parameters["follow_hash"] = followHash;
        }

        var response = await CallAsync("audio.followPlaylist", parameters, cancellationToken)
            .ConfigureAwait(false);
        if (response.ValueKind == JsonValueKind.False)
        {
            return false;
        }

        if (response.ValueKind == JsonValueKind.Number
            && response.TryGetInt64(out var number))
        {
            return number != 0;
        }

        return true;
    }

    public async Task<VkPlaylist?> CreatePlaylistAsync(
        long ownerId,
        string title,
        CancellationToken cancellationToken = default)
    {
        var response = await CallAsync(
                "audio.createPlaylist",
                new Dictionary<string, string>
                {
                    ["owner_id"] = ownerId.ToString(CultureInfo.InvariantCulture),
                    ["title"] = title.Trim(),
                },
                cancellationToken)
            .ConfigureAwait(false);

        if (response.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var playlist = JsonSerializer.Deserialize<VkPlaylist>(response.GetRawText(), JsonOptions);
        if (playlist is not null && playlist.Id != 0)
        {
            playlist.OwnerId = playlist.OwnerId != 0 ? playlist.OwnerId : ownerId;
            playlist.Title = string.IsNullOrWhiteSpace(playlist.Title) ? title.Trim() : playlist.Title;
            return playlist;
        }

        return null;
    }

    public async Task EditPlaylistTitleAsync(
        VkPlaylist playlist,
        string title,
        CancellationToken cancellationToken = default)
    {
        await CallAsync(
                "audio.editPlaylist",
                new Dictionary<string, string>
                {
                    ["playlist_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
                    ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
                    ["title"] = title.Trim(),
                    ["description"] = playlist.Description ?? string.Empty,
                },
                cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<bool> DeletePlaylistAsync(
        VkPlaylist playlist,
        CancellationToken cancellationToken = default)
    {
        try
        {
            await CallAsync(
                    "audio.deletePlaylist",
                    new Dictionary<string, string>
                    {
                        ["playlist_id"] = playlist.Id.ToString(CultureInfo.InvariantCulture),
                        ["owner_id"] = playlist.OwnerId.ToString(CultureInfo.InvariantCulture),
                    },
                    cancellationToken)
                .ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public async Task<byte[]?> DownloadCaptchaAsync(string url, CancellationToken cancellationToken = default)
    {
        try
        {
            var fullUrl = url.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? url
                : "https://vk.com" + (url.StartsWith('/') ? url : "/" + url);
            using var response = await Http.GetAsync(fullUrl, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task<JsonElement> CallAsync(
        string method,
        Dictionary<string, string> parameters,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(Token))
        {
            throw new VkApiException(5, "Требуется вход в VK.");
        }

        var (baseUrl, version, useGet, legacy) = ResolveApiMode(ApiMode);
        var form = new Dictionary<string, string>(parameters)
        {
            ["access_token"] = Token,
            ["v"] = version,
            // Как в vkpymusic: боевые/браузерные запросы передают https=1, lang=ru,
            // extended=1. Для минимального POST-режима (token-vk/qmix) — только
            // access_token и v, ровно как в проверенном рабочем клиенте.
            ["lang"] = "ru",
            ["https"] = "1",
        };
        if (useGet)
        {
            form["extended"] = "1";
        }
        else if (!legacy)
        {
            // Минимальный POST: только метод, access_token и v (как token-vk/qmix).
            form.Remove("lang");
            form.Remove("https");
        }

        using var request = useGet
            ? new HttpRequestMessage(
                HttpMethod.Get,
                baseUrl + method + "?" + string.Join(
                    "&",
                    form.Select(pair =>
                        Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value))))
            : new HttpRequestMessage(
                HttpMethod.Post,
                baseUrl + method)
            {
                Content = new FormUrlEncodedContent(form),
            };
        ApplyHeaders(request, ClientKind, legacy);
        if (legacy)
        {
            request.Headers.Accept.ParseAdd("application/json");
        }

        using var response = await Http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(body)
            || (body[0] != '{' && body[0] != '['))
        {
            var preview = body.Length > 180 ? body[..180] : body;
            throw new VkApiException(
                0,
                "VK API вернул не JSON. Проверьте интернет/токен. Ответ: " + preview.Trim());
        }

        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        if (root.TryGetProperty("error", out var error))
        {
            var code = error.TryGetProperty("error_code", out var codeElement)
                       && codeElement.TryGetInt32(out var c)
                ? c
                : 0;
            var message = error.TryGetProperty("error_msg", out var messageElement)
                ? messageElement.GetString() ?? "Ошибка VK."
                : "Ошибка VK.";
            if (code == 5)
            {
                throw new VkApiException(code, "Сессия VK истекла. Войдите заново.");
            }

            if (code == 1117)
            {
                throw new VkApiException(code, "VK отклонил токен: " + message + " (код 1117)");
            }

            throw new VkApiException(code, message);
        }

        return root.TryGetProperty("response", out var responseElement)
            ? responseElement.Clone()
            : default;
    }

    private static (string BaseUrl, string Version, bool UseGet, bool Legacy)
        ResolveApiMode(VkApiMode mode) => mode switch
        {
            VkApiMode.ComV131Get => (CompatApiUrl, CompatApiVersion, true, false),
            VkApiMode.ComV207Post => (CompatApiUrl, ModernApiVersion, false, false),
            VkApiMode.RuV131Post => (ModernApiUrl, CompatApiVersion, false, false),
            VkApiMode.RuV207Post => (ModernApiUrl, ModernApiVersion, false, true),
            _ => (CompatApiUrl, CompatApiVersion, false, false),
        };

    private static void ApplyHeaders(HttpRequestMessage request, VkClientKind client, bool legacy)
    {
        if (client == VkClientKind.Kate)
        {
            request.Headers.UserAgent.ParseAdd(KateUserAgent);
            return;
        }

        if (client == VkClientKind.VkMobile)
        {
            request.Headers.UserAgent.ParseAdd(VkMobileUserAgent);
            return;
        }

        request.Headers.UserAgent.ParseAdd(AndroidUserAgent);
        if (!legacy)
        {
            return;
        }


        request.Headers.Referrer = new Uri("https://id.vk.ru/");
        request.Headers.TryAddWithoutValidation("Origin", "https://id.vk.ru");
        request.Headers.TryAddWithoutValidation("X-VK-Android-Client", "new");
        request.Headers.TryAddWithoutValidation("X-Quic", "1");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
        request.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site");
        request.Headers.TryAddWithoutValidation("Sec-Ch-Ua-Platform", "\"Android\"");
        request.Headers.TryAddWithoutValidation("Sec-Ch-Ua-Mobile", "?1");
        request.Headers.TryAddWithoutValidation(
            "Sec-Ch-Ua",
            "\"Google Chrome\";v=\"117\", \"Not;A=Brand\";v=\"8\", \"Chromium\";v=\"117\"");
    }

    private static IReadOnlyList<VkAudioTrack> ParseTracks(JsonElement response)
    {
        var items = response.ValueKind == JsonValueKind.Object
                    && response.TryGetProperty("items", out var value)
            ? value
            : response;
        if (items.ValueKind != JsonValueKind.Array)
        {
            return Array.Empty<VkAudioTrack>();
        }

        return JsonSerializer.Deserialize<List<VkAudioTrack>>(items.GetRawText(), JsonOptions)
               is { } tracks
            ? tracks.Select(track =>
            {
                track.IsCensored = CensorBypassService.LooksCensored(
                    track.Title,
                    track.Album?.Title);
                return track;
            }).ToList()
            : new List<VkAudioTrack>();
    }

    private static HttpClient CreateClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(25),
        };
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        return client;
    }
}

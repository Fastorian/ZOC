using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zoc.Core;

public enum VkChallengeKind
{
    Captcha,
    TwoFactor,
}

public enum VkClientKind
{
    Android,
    Kate,
    /// <summary>Официальный Android-клиент VK (VKAndroidApp 4.13.1) — как в vkpymusic.</summary>
    VkMobile,
}

/// <summary>
/// Вариант вызова методов VK API. Токены, выданные по паролю для старого
/// официального Android-клиента (2274003), VK принимает не на всех хостах и
/// не со всеми версиями API: проверенный рабочий вариант — api.vk.com, v=5.131
/// (как в vkpymusic и token-vk/qmix). Остальные режимы нужны для подбора.
/// </summary>
public enum VkApiMode
{
    /// <summary>api.vk.com, v=5.131, POST form (token-vk/qmix, проверено 2026-09).</summary>
    ComV131Post = 0,
    /// <summary>api.vk.com, v=5.131, GET query (vkpymusic).</summary>
    ComV131Get = 1,
    /// <summary>api.vk.com, v=5.207, POST form — проверка версии API.</summary>
    ComV207Post = 2,
    /// <summary>api.vk.ru, v=5.131, POST form — проверка хоста.</summary>
    RuV131Post = 3,
    /// <summary>api.vk.ru, v=5.207, POST form — прежнее поведение приложения.</summary>
    RuV207Post = 4,
}

public sealed record VkChallenge(
    VkChallengeKind Kind,
    string Message,
    string? ImageUrl = null,
    string? PhoneMask = null,
    string? CaptchaRedirectUrl = null,
    string? CaptchaSid = null,
    VkChallengeResendHandler? Resend = null);

public sealed record VkAuthResult(
    bool Success,
    string? Token,
    long UserId,
    string? Error,
    VkChallenge? Challenge = null,
    long? ExpiresIn = null);

public sealed class VkAudioTrack : INotifyPropertyChanged
{
    private bool _isCurrent;
    private bool _isFavorite;
    private bool _isPinned;
    private bool _hasSyncedLyrics;
    private bool _hasLyrics;
    private string _service = "vk";
    private string? _key;

    public event PropertyChangedEventHandler? PropertyChanged;
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("owner_id")] public long OwnerId { get; set; }
    [JsonPropertyName("artist")] public string Artist { get; set; } = "";
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("duration")] public int Duration { get; set; }
    [JsonPropertyName("url")] public string Url { get; set; } = "";
    [JsonPropertyName("access_key")] public string? AccessKey { get; set; }
    [JsonPropertyName("date")] public long Date { get; set; }
    [JsonPropertyName("has_lyrics")]
    [JsonConverter(typeof(LenientBoolConverter))]
    public bool HasLyrics
    {        get => _hasLyrics;
        set
        {
            if (_hasLyrics == value)
            {
                return;
            }

            _hasLyrics = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasLyrics)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowLyricsBadge)));
        }
    }

    [JsonIgnore]
    public bool HasSyncedLyrics
    {
        get => _hasSyncedLyrics;
        set
        {
            if (_hasSyncedLyrics == value)
            {
                return;
            }

            _hasSyncedLyrics = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasSyncedLyrics)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ShowLyricsBadge)));
        }
    }

    [JsonIgnore]
    public bool ShowLyricsBadge => HasSyncedLyrics || HasLyrics;
    [JsonPropertyName("album")] public VkAudioAlbum? Album { get; set; }
    [JsonPropertyName("main_artists")] public List<VkAudioArtist>? MainArtists { get; set; }

    /// <summary>VK's 18+ / explicit mark.</summary>
    [JsonPropertyName("is_explicit")]
    [JsonConverter(typeof(LenientBoolConverter))]
    public bool IsExplicit { get; set; }

    [JsonPropertyName("explicit")]
    [JsonConverter(typeof(LenientBoolConverter))]
    public bool IsExplicitLegacy { get; set; }

    [JsonIgnore]
    public bool IsAdult => IsExplicit || IsExplicitLegacy;

    /// <summary>Идентификатор во внешнем сервисе.</summary>
    [JsonIgnore]
    public string? ExternalId { get; set; }

    /// <summary>Сервис, из которого получен трек: vk или yandex.</summary>
    [JsonPropertyName("service")]
    public string Service
    {
        get => _service;
        set
        {
            var normalized = value ?? "vk";
            if (string.Equals(_service, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _service = normalized;
            _key = null;
        }
    }

    /// <summary>Трек помечен как цензурированный (по названию/альбому или вручную).</summary>
    [JsonIgnore]
    public bool IsCensored { get; set; }

    /// <summary>Трек проигрывается из локального кэша, без сетевого поиска.</summary>
    [JsonPropertyName("is_local_download")]
    public bool IsLocalDownload { get; set; }

    [JsonIgnore]
    public string Key => _key ??= string.Equals(_service, "yandex", StringComparison.OrdinalIgnoreCase)
        ? $"ym_{Id}"
        : $"{OwnerId}_{Id}";

    [JsonIgnore]
    public bool IsCurrent
    {
        get => _isCurrent;
        set
        {
            if (_isCurrent == value)
            {
                return;
            }

            _isCurrent = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsCurrent)));
        }
    }

    /// <summary>Трек находится в избранном (для окрашивания кнопки-сердечка).</summary>
    [JsonIgnore]
    public bool IsFavorite
    {
        get => _isFavorite;
        set
        {
            if (_isFavorite == value)
            {
                return;
            }

            _isFavorite = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsFavorite)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(FavoriteGlyph)));
        }
    }

    [JsonIgnore]
    public string FavoriteGlyph => _isFavorite ? "\uEB52" : "\uEB51";

    /// <summary>Трек закреплён пользователем (локальная вкладка «Закреплённые»).</summary>
    [JsonIgnore]
    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (_isPinned == value)
            {
                return;
            }

            _isPinned = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPinned)));
        }
    }

    [JsonIgnore]
    public string DisplayArtist => !string.IsNullOrWhiteSpace(Artist)
        ? Artist
        : MainArtists?.FirstOrDefault()?.Name is { Length: > 0 } name
            ? name
            : "Неизвестный исполнитель";

    [JsonIgnore]
    public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? "Без названия" : Title;

    [JsonIgnore]
    public string DurationText => Duration <= 0
        ? ""
        : TimeSpan.FromSeconds(Duration).ToString(Duration >= 3600 ? @"h\:mm\:ss" : @"m\:ss");

    [JsonIgnore]
    public string Initial => DisplayArtist.Length > 0
        ? DisplayArtist[..1].ToUpperInvariant()
        : "♪";

    [JsonIgnore]
    public string? AlbumTitle => Album?.Title;

    /// <summary>Есть ли у трека оригинальная обложка (без учёта пользовательской замены).</summary>
    [JsonIgnore]
    public bool HasOriginalCover => !string.IsNullOrWhiteSpace(Album?.Thumb?.Best);

    private string? ResolveCustomCover() => TrackCoverRegistry.Resolve(Key, HasOriginalCover);

    [JsonIgnore]
    public string? ThumbUrl => ResolveCustomCover() ?? Album?.Thumb?.Best;

    /// <summary>Обложка для карточек 160 px: 300 px достаточно даже на HiDPI.</summary>
    [JsonIgnore]
    public string? CardThumbUrl => ResolveCustomCover() ?? Album?.Thumb?.Medium;

    /// <summary>Обложка для компактных строк списков (34–42 px) — лёгкий файл 135 px.</summary>
    [JsonIgnore]
    public string? ListThumbUrl => ResolveCustomCover() ?? Album?.Thumb?.Small;

    /// <summary>Сообщает интерфейсу, что обложка трека изменилась.</summary>
    public void NotifyCoverChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasOriginalCover)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThumbUrl)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CardThumbUrl)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ListThumbUrl)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayCoverPath)));
    }

    /// <summary>Путь к персональной обложке трека (если задана).</summary>
    [JsonIgnore]
    public string? DisplayCoverPath => TrackCoverRegistry.ResolvePerTrack(Key);
}

public sealed class VkAudioAlbum
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("title")] public string Title { get; set; } = "";
    [JsonPropertyName("owner_id")] public long OwnerId { get; set; }
    [JsonPropertyName("access_key")] public string? AccessKey { get; set; }
    [JsonPropertyName("thumb")] public VkAudioThumb? Thumb { get; set; }

    /// <summary>Исполнители (для Яндекса — из чарта альбомов).</summary>
    [JsonIgnore] public string Artist { get; set; } = "";

    /// <summary>Год выпуска (для Яндекса — из чарта альбомов).</summary>
    [JsonIgnore] public int Year { get; set; }

    [JsonIgnore]
    public string Subtitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Artist))
            {
                return Year > 0 ? $"{Artist} · {Year}" : Artist;
            }

            return Year > 0 ? Year.ToString(CultureInfo.InvariantCulture) : string.Empty;
        }
    }
}

public sealed class VkAudioThumb
{
    [JsonPropertyName("photo_270")] public string? Photo270 { get; set; }
    [JsonPropertyName("photo_300")] public string? Photo300 { get; set; }
    [JsonPropertyName("photo_600")] public string? Photo600 { get; set; }
    [JsonPropertyName("photo_135")] public string? Photo135 { get; set; }
    [JsonPropertyName("photo_68")] public string? Photo68 { get; set; }
    [JsonPropertyName("photo_34")] public string? Photo34 { get; set; }

    [JsonIgnore]
    public string? Best => Photo600 ?? Photo300 ?? Photo270 ?? Photo135 ?? Photo68 ?? Photo34;

    /// <summary>Средний размер для небольших карточек: экономит трафик без потери чёткости.</summary>
    [JsonIgnore]
    public string? Medium => Photo300 ?? Photo270 ?? Photo600 ?? Photo135 ?? Photo68 ?? Photo34;

    /// <summary>Маленький размер для строк списков и превью.</summary>
    [JsonIgnore]
    public string? Small => Photo135 ?? Photo270 ?? Photo68 ?? Photo300 ?? Photo600 ?? Photo34;
}

public sealed class VkAudioArtist
{
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

public sealed class VkArtistInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Domain { get; set; }
    public string? PhotoUrl { get; set; }
    public string? BannerUrl { get; set; }
    public string? Description { get; set; }
    public long MonthlyListeners { get; set; }

    [JsonIgnore]
    public string Initial => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "A";

    [JsonIgnore]
    public bool HasMonthlyListeners => MonthlyListeners > 0;

    [JsonIgnore]
    public string MonthlyListenersText
    {
        get
        {
            if (MonthlyListeners <= 0)
            {
                return string.Empty;
            }

            var mod100 = MonthlyListeners % 100;
            var mod10 = MonthlyListeners % 10;
            var word = mod100 is >= 11 and <= 14
                ? "слушателей"
                : mod10 == 1
                    ? "слушатель"
                    : mod10 is >= 2 and <= 4
                        ? "слушателя"
                        : "слушателей";
            return MonthlyListeners.ToString("N0", CultureInfo.GetCultureInfo("ru-RU"))
                   + " " + word + " в месяц";
        }
    }
}

public sealed class VkPlaylist : INotifyPropertyChanged
{
    private string _title = "";
    private int _count;
    private string? _trackThumbUrl;
    private string? _localPhotoPath;

    public event PropertyChangedEventHandler? PropertyChanged;

    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("owner_id")] public long OwnerId { get; set; }
    [JsonPropertyName("title")]
    public string Title
    {
        get => _title;
        set
        {
            if (_title == value)
            {
                return;
            }

            _title = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Initial)));
        }
    }

    [JsonPropertyName("description")] public string? Description { get; set; }
    [JsonPropertyName("count")]
    public int Count
    {
        get => _count;
        set
        {
            if (_count == value)
            {
                return;
            }

            _count = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Count)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CountText)));
        }
    }

    [JsonPropertyName("photo")] public JsonElement? Photo { get; set; }
    [JsonPropertyName("access_key")] public string? AccessKey { get; set; }
    [JsonPropertyName("update_time")] public long? UpdateTime { get; set; }
    [JsonPropertyName("original")] public VkPlaylistOriginal? Original { get; set; }
    [JsonPropertyName("followed")] public VkPlaylistFollowed? Followed { get; set; }
    [JsonPropertyName("is_following")] public bool? IsFollowing { get; set; }
    [JsonPropertyName("permissions")] public VkPlaylistPermissions? Permissions { get; set; }
    [JsonPropertyName("follow_hash")] public string? FollowHash { get; set; }

    /// <summary>ID автора: для сохранённого чужого плейлиста — original.owner_id.</summary>
    [JsonIgnore]
    public long AuthorId { get; set; }

    /// <summary>Локальная обложка, выбранная пользователем в ZOC.</summary>
    /// <summary>Идентификатор во внешнем сервисе (например, YouTube playlistId).</summary>
    [JsonIgnore]
    public string? ExternalId { get; set; }

    [JsonIgnore]
    public string? LocalPhotoPath
    {
        get => _localPhotoPath;
        set
        {
            if (string.Equals(_localPhotoPath, value, StringComparison.Ordinal))
            {
                return;
            }

            _localPhotoPath = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LocalPhotoPath)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayPhotoUrl)));
            // Своя обложка важнее коллажа из обложек треков: при её наличии
            // плитка показывает именно выбранную картинку, а не сетку 2×2.
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasPreviewCollage)));
        }
    }

    [JsonIgnore]
    public string? TrackThumbUrl
    {
        get => _trackThumbUrl;
        set
        {
            if (string.Equals(_trackThumbUrl, value, StringComparison.Ordinal))
            {
                return;
            }

            _trackThumbUrl = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TrackThumbUrl)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayPhotoUrl)));
        }
    }

    [JsonIgnore]
    public string? DisplayPhotoUrl => !string.IsNullOrWhiteSpace(LocalPhotoPath)
        ? LocalPhotoPath
        : PreviewCoverUrls.Count > 0
            ? PreviewCoverUrls[^1]
            : PhotoUrl ?? TrackThumbUrl;

    private readonly List<string> _previewCoverUrls = new();

    [JsonIgnore]
    public IReadOnlyList<string> PreviewCoverUrls => _previewCoverUrls;

    [JsonIgnore]
    public bool HasPreviewCollage =>
        string.IsNullOrWhiteSpace(LocalPhotoPath) && _previewCoverUrls.Count >= 4;

    [JsonIgnore]
    public string? PreviewCover1 => PreviewCoverUrls.Count > 0 ? PreviewCoverUrls[0] : null;
    [JsonIgnore]
    public string? PreviewCover2 => PreviewCoverUrls.Count > 1 ? PreviewCoverUrls[1] : null;
    [JsonIgnore]
    public string? PreviewCover3 => PreviewCoverUrls.Count > 2 ? PreviewCoverUrls[2] : null;
    [JsonIgnore]
    public string? PreviewCover4 => PreviewCoverUrls.Count > 3 ? PreviewCoverUrls[3] : null;

    public void SetPreviewCovers(IEnumerable<string> urls)
    {
        _previewCoverUrls.Clear();
        foreach (var url in urls.Where(item => !string.IsNullOrWhiteSpace(item)).TakeLast(4))
        {
            _previewCoverUrls.Add(url);
        }

        NotifyPreviewChanged();
    }

    public void AddPreviewCover(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        _previewCoverUrls.RemoveAll(item =>
            string.Equals(item, url, StringComparison.OrdinalIgnoreCase));
        _previewCoverUrls.Add(url);
        while (_previewCoverUrls.Count > 4)
        {
            _previewCoverUrls.RemoveAt(0);
        }

        NotifyPreviewChanged();
    }

    private void NotifyPreviewChanged()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PreviewCoverUrls)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(HasPreviewCollage)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PreviewCover1)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PreviewCover2)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PreviewCover3)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(PreviewCover4)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DisplayPhotoUrl)));
    }

    /// <summary>Имя и фамилия автора, полученные из extended=1.</summary>
    [JsonIgnore]
    public string AuthorName { get; set; } = "";

    /// <summary>Плейлист создан владельцем библиотеки (для подсветки и порядка).</summary>
    [JsonIgnore]
    private bool _isOwn;
    private bool _isPinned;
    private bool _isInUserLibrary;
    private string? _importedFrom;

    /// <summary>Плейлист уже есть в разделе «Плейлисты» текущего пользователя.</summary>
    [JsonIgnore]
    public bool IsInUserLibrary
    {
        get => _isInUserLibrary;
        set
        {
            if (_isInUserLibrary == value)
            {
                return;
            }

            _isInUserLibrary = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsInUserLibrary)));
        }
    }

    [JsonIgnore]
    public bool IsOwn
    {
        get => _isOwn;
        set
        {
            if (_isOwn == value)
            {
                return;
            }

            _isOwn = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsOwn)));
        }
    }

    [JsonIgnore]
    public bool IsPinned
    {
        get => _isPinned;
        set
        {
            if (_isPinned == value)
            {
                return;
            }

            _isPinned = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsPinned)));
        }
    }

    [JsonIgnore]
    public string? ImportedFrom
    {
        get => _importedFrom;
        set
        {
            if (string.Equals(_importedFrom, value, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            _importedFrom = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ImportedFrom)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsImported)));
        }
    }

    [JsonIgnore]
    public bool IsImported => !string.IsNullOrWhiteSpace(ImportedFrom);

    [JsonIgnore]
    public int Revision { get; set; }

    [JsonIgnore]
    public string? PhotoUrl
    {
        get
        {
            if (Photo is not { } photo)
            {
                return null;
            }

            if (photo.ValueKind == JsonValueKind.String)
            {
                return photo.GetString();
            }

            if (photo.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            foreach (var key in new[] { "photo_600", "photo_300", "photo_270", "photo_135", "photo_68", "photo_34" })
            {
                if (photo.TryGetProperty(key, out var value)
                    && value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString();
                }
            }

            return null;
        }
    }

    [JsonIgnore]
    public string CountText => Count <= 0 ? "пусто" : $"{Count} трек(ов)";

    [JsonIgnore]
    public string Initial => Title.Length > 0 ? Title[..1].ToUpperInvariant() : "♫";
}

public sealed class VkPlaylistOriginal
{
    [JsonPropertyName("playlist_id")] public long PlaylistId { get; set; }
    [JsonPropertyName("owner_id")] public long OwnerId { get; set; }
    [JsonPropertyName("access_key")] public string? AccessKey { get; set; }
}

public sealed class VkPlaylistFollowed
{
    [JsonPropertyName("playlist_id")] public long PlaylistId { get; set; }
    [JsonPropertyName("owner_id")] public long OwnerId { get; set; }
}

public sealed class VkPlaylistPermissions
{
    [JsonPropertyName("edit")] public bool Edit { get; set; }
    [JsonPropertyName("delete")] public bool Delete { get; set; }
    [JsonPropertyName("follow")] public bool Follow { get; set; }
}

public sealed class VkGroupInfo
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
}

public sealed class VkFriend
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("first_name")] public string FirstName { get; set; } = "";
    [JsonPropertyName("last_name")] public string LastName { get; set; } = "";
    [JsonPropertyName("photo_100")] public string? Photo100 { get; set; }
    [JsonPropertyName("can_see_audio")] public int CanSeeAudio { get; set; } = 1;

    [JsonIgnore]
    public bool HasAudioAccess => CanSeeAudio != 0;

    [JsonIgnore]
    public bool IsOwn => false;

    [JsonIgnore]
    public string DisplayName => (FirstName + " " + LastName).Trim() is { Length: > 0 } name
        ? name
        : "Друг";

    [JsonIgnore]
    public string Initial => DisplayName.Length > 0
        ? DisplayName[..1].ToUpperInvariant()
        : "Z";
}

public sealed class VkUserInfo
{    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("first_name")] public string FirstName { get; set; } = "";
    [JsonPropertyName("last_name")] public string LastName { get; set; } = "";
    [JsonPropertyName("photo_200")] public string? Photo200 { get; set; }

    [JsonIgnore]
    public string DisplayName => (FirstName + " " + LastName).Trim() is { Length: > 0 } name
        ? name
        : "Пользователь ВКонтакте";

    [JsonIgnore]
    public string Initial => DisplayName.Length > 0 ? DisplayName[..1].ToUpperInvariant() : "V";
}

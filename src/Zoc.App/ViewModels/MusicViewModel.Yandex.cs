using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed partial class MusicViewModel : ObservableObject
{
    private void NotifyServiceVisibility()
    {
        _friendsSection.IsVisible = IsVkService;
        _recommendationsSection.IsVisible = true;
        _top100Section.IsVisible = IsYandexService;
        _pinnedSection.IsVisible = IsVkService || IsYandexService;
        if (!IsDownloadsService && !IsAudioPartyService)
        {
            if (!IsVkService && _activeSection == "friends")
            {
                SetActiveSection("home");
            }
            else if (!IsYandexService && _activeSection == "top100")
            {
                SetActiveSection("home");
            }
        }

        OnPropertyChanged(nameof(IsVkService));
        OnPropertyChanged(nameof(IsYandexService));
        OnPropertyChanged(nameof(IsDownloadsService));
        OnPropertyChanged(nameof(IsAudioPartyService));
        OnPropertyChanged(nameof(IsAudioPartyVisible));
        OnPropertyChanged(nameof(IsAudioPartyHomeVisible));
        OnPropertyChanged(nameof(IsAudioPartyRoomVisible));
        OnPropertyChanged(nameof(IsDownloadsVisible));
        OnPropertyChanged(nameof(HasDownloadedTracks));
        OnPropertyChanged(nameof(ShowDownloadsEmpty));
        NotifyDownloadsFilterChanged();
        OnPropertyChanged(nameof(IsVkLoginVisible));
        OnPropertyChanged(nameof(IsYandexPageVisible));
        OnPropertyChanged(nameof(IsMusicLibraryVisible));
        OnPropertyChanged(nameof(IsLibraryAuthorized));
        OnPropertyChanged(nameof(LibraryServiceTitle));
        OnPropertyChanged(nameof(UserDisplayName));
        OnPropertyChanged(nameof(GreetingText));
        OnPropertyChanged(nameof(UserInitial));
        OnPropertyChanged(nameof(UserPhoto));
        OnPropertyChanged(nameof(LibraryFilterPlaceholder));
        OnPropertyChanged(nameof(ShowArtistPlaylists));
        OnPropertyChanged(nameof(HomeHeroTitle));
        OnPropertyChanged(nameof(HomeHeroSubtitle));
        OnPropertyChanged(nameof(IsHomeVisible));
        OnPropertyChanged(nameof(IsFavoritesVisible));
        OnPropertyChanged(nameof(IsPinnedVisible));
        OnPropertyChanged(nameof(HasPinnedTracks));
        OnPropertyChanged(nameof(IsPlaylistsVisible));
        OnPropertyChanged(nameof(IsFriendsVisible));
        OnPropertyChanged(nameof(IsFriendDetailVisible));
        OnPropertyChanged(nameof(IsFriendPlaylistVisible));
        OnPropertyChanged(nameof(IsMixVisible));
        OnPropertyChanged(nameof(IsQueueVisible));
        OnPropertyChanged(nameof(IsRecommendationsVisible));
        OnPropertyChanged(nameof(IsRecommendationGalleryVisible));
        OnPropertyChanged(nameof(IsRecommendationDetailVisible));
        OnPropertyChanged(nameof(HasRecommendations));
        OnPropertyChanged(nameof(HasSimilarTracks));
        OnPropertyChanged(nameof(IsReleasesVisible));
        OnPropertyChanged(nameof(SimilarTracksSeedText));
        OnPropertyChanged(nameof(HomeFavoritesCount));
        OnPropertyChanged(nameof(IsTop100Visible));
        OnPropertyChanged(nameof(IsPlaylistDetailVisible));
        OnPropertyChanged(nameof(IsLibraryFilterVisible));
        OnPropertyChanged(nameof(IsFavoriteSearchActive));
        OnPropertyChanged(nameof(ShowLibraryLoading));
        OnPropertyChanged(nameof(RowsView));
        OnPropertyChanged(nameof(ShowFavoritesEmpty));
        OnPropertyChanged(nameof(ShowSearchEmpty));
        OnPropertyChanged(nameof(SearchEmptyText));
        UpdateAudioPartyScanning();
    }

    private static void OpenServiceUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception)
        {
            // The link is optional; the user can copy it from the UI.
        }
    }

    private async Task LoginYandexAsync()
    {
        if (IsBusy)
        {
            return;
        }

        var token = YandexApiKeyInput.Trim();
        if (string.IsNullOrWhiteSpace(token) && _yandexService is not null)
        {
            token = _yandexService.Token;
        }

        if (string.IsNullOrWhiteSpace(token))
        {
            YandexAuthStatus = "Вставьте токен Яндекс Музыки.";
            return;
        }

        IsBusy = true;
        try
        {
            await AuthenticateYandexTokenAsync(token).ConfigureAwait(true);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task LoginYandexOAuthAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        YandexAuthStatus = "Открываем окно входа Яндекса…";
        try
        {
            var dialog = new YandexAuthWindow
            {
                Owner = ActiveWindow,
            };
            dialog.ShowDialog();
            if (string.IsNullOrWhiteSpace(dialog.Token))
            {
                YandexAuthStatus = string.IsNullOrWhiteSpace(dialog.ErrorMessage)
                    ? "Вход через Яндекс отменён."
                    : dialog.ErrorMessage;
                return;
            }

            await AuthenticateYandexTokenAsync(dialog.Token).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            YandexAuthStatus = "Не удалось войти через Яндекс: " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task AuthenticateYandexTokenAsync(string token)
    {
        _serviceGeneration++;
        ErrorText = string.Empty;
        YandexAuthStatus = "Проверяем токен Яндекс Музыки…";
        try
        {
            var service = new YandexMusicService(token);
            if (!await service.AuthenticateAsync().ConfigureAwait(true))
            {
                if (string.Equals(token.Trim(), _yandexService?.Token, StringComparison.Ordinal))
                {
                    // Старый токен больше не работает — не оставляем его в настройках.
                    _settings.YandexTokenProtected = string.Empty;
                    _settings.YandexApiKey = string.Empty;
                    _settings.YandexUserId = 0;
                    _settings.YandexUserName = string.Empty;
                    Save();
                }

                _yandexService = null;
                SetYandexAuthorized(false);
                YandexAuthStatus = service.ConsumeAuthError()
                    ? "Токен не подошёл или был отозван. Войдите через Яндекс или вставьте новый токен."
                    : "Не удалось проверить токен. Проверьте подключение к интернету и попробуйте снова.";
                return;
            }

            _yandexService = service;
            _settings.YandexTokenProtected = VkTokenStore.Protect(service.Token);
            _settings.YandexApiKey = string.Empty;
            _settings.YandexUserId = service.UserId;
            _settings.YandexUserName = service.DisplayName;
            Save();
            YandexApiKeyInput = string.Empty;
            IsYandexManualTokenVisible = false;
            ClearFavoriteOverlays();
            _yandexSnapshotReady = false;
            _yandexUserCache = null;
            _yandexFavoritesSnapshot.Clear();
            _yandexPlaylistsSnapshot.Clear();
            Top100.Clear();
            TopGenres.Clear();
            TopAlbums.Clear();
            _mainTop100Tracks.Clear();
            _selectedTopGenre = null;
            _top100Loaded = false;
            _top100GenresLoaded = false;
            _top100AlbumsLoaded = false;
            OnPropertyChanged(nameof(ShowTopAlbumsEmpty));
            OnPropertyChanged(nameof(IsTopGenreSelected));
            OnPropertyChanged(nameof(ShowTop100Empty));
            IsLibraryLoading = true;
            SetYandexAuthorized(true);
            YandexAuthStatus = $"Вошли как {service.DisplayName}.";
            _journal.Ok("Яндекс Музыка: вход выполнен.");
            StatusText = "Загружаем Яндекс Музыку:";
            await RefreshYandexAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            YandexAuthStatus = "Вход в Яндекс Музыку: " + ex.Message;
            StatusText = string.Empty;
        }
    }

    private async Task EnsureYandexAuthorizedAsync()
    {
        if (IsYandexAuthorized)
        {
            // Рекомендации грузим параллельно с библиотекой, чтобы вкладка
            // открывалась уже с готовыми подборками.
            if (!_recommendationsLoaded || Recommendations.Count == 0)
            {
                _ = LoadRecommendationsAsync();
            }

            await RefreshYandexAsync().ConfigureAwait(true);
            return;
        }

        if (_yandexService is null)
        {
            return;
        }

        try
        {
            if (!await _yandexService.AuthenticateAsync().ConfigureAwait(true))
            {
                if (_yandexService.ConsumeAuthError())
                {
                    // Токен истёк или отозван — убираем его из настроек, чтобы не проверять снова.
                    _yandexService = null;
                    _settings.YandexTokenProtected = string.Empty;
                    _settings.YandexApiKey = string.Empty;
                    _settings.YandexUserId = 0;
                    _settings.YandexUserName = string.Empty;
                    Save();
                    YandexAuthStatus = "Срок действия токена истёк или он был отозван. Войдите через Яндекс заново.";
                }
                else
                {
                    YandexAuthStatus = "Не удалось проверить токен. Проверьте подключение к интернету и попробуйте войти ещё раз.";
                }

                return;
            }

            SetYandexAuthorized(true);
            if (!_recommendationsLoaded || Recommendations.Count == 0)
            {
                _ = LoadRecommendationsAsync();
            }

            await RefreshYandexAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            YandexAuthStatus = "Проверка токена: " + ex.Message;
        }
    }

    private void SetYandexAuthorized(bool value)
    {
        if (_yandexAuthorized == value)
        {
            return;
        }

        _yandexAuthorized = value;
        if (value && !_resumeAttempted && Player.Current is null)
        {
            _resumeAttempted = TryRestorePlaybackState();
        }

        OnPropertyChanged(nameof(IsYandexAuthorized));
        OnPropertyChanged(nameof(IsYandexPageVisible));
        OnPropertyChanged(nameof(IsMusicLibraryVisible));
        OnPropertyChanged(nameof(IsLibraryAuthorized));
        OnPropertyChanged(nameof(LibraryServiceTitle));
    }

    private async Task RefreshYandexAsync()
    {
        if (!IsYandexAuthorized || _yandexService is null || _refreshing)
        {
            return;
        }

        var refreshGeneration = _serviceGeneration;
        var updateUi = IsYandexService;
        _refreshing = true;
        if (updateUi)
        {
            IsBusy = true;
            ErrorText = string.Empty;
            StatusText = "Загружаю Яндекс Музыку…";
            if (!_yandexSnapshotReady)
            {
                IsLibraryLoading = true;
            }
        }

        try
        {
            var service = _yandexService;
            service.InvalidateLikesCache();
            _yandexUserCache = new VkUserInfo
            {
                Id = service.UserId,
                FirstName = service.DisplayName,
                Photo200 = service.AvatarUrl,
            };
            if (IsYandexService)
            {
                User = _yandexUserCache;
                _userName = service.DisplayName;
                OnPropertyChanged(nameof(UserDisplayName));
                OnPropertyChanged(nameof(GreetingText));
                OnPropertyChanged(nameof(UserInitial));
                OnPropertyChanged(nameof(UserPhoto));
            }

            service.ResetAuthError();
            var favoritesTask = service.GetLikedTracksAsync(200, 0);
            var playlistsTask = service.GetPlaylistsAsync();
            await Task.WhenAll(favoritesTask, playlistsTask).ConfigureAwait(true);
            var favorites = await favoritesTask.ConfigureAwait(true);
            var playlists = await playlistsTask.ConfigureAwait(true);
            if (service.ConsumeAuthError())
            {
                HandleYandexSessionExpired();
                return;
            }

            if (refreshGeneration != _serviceGeneration || !IsYandexService)
            {
                return;
            }

            _favoritesGeneration++;
            _favoritesOffset = favorites.Count;
            _favoritesSeen.Clear();
            _favoritesCache.Clear();
            _favoritesCacheSeen.Clear();
            foreach (var track in favorites)
            {
                if (IsRecentlyUnfavorited(track.Key))
                {
                    continue;
                }

                _favoritesSeen.Add(track.Key);
                _favoritesCacheSeen.Add(track.Key);
                _favoritesCache.Add(track);
            }

            _favoritesCacheLoaded = true;
            var likedTotal = 0;
            try
            {
                likedTotal = await service
                    .GetLikedCountAsync(CancellationToken.None)
                    .ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Ниже используем консервативную оценку по первой странице.
            }

            _favoritesHasMore = likedTotal > favorites.Count
                                || (likedTotal <= 0 && favorites.Count >= 200);
            _yandexFavoritesTotal = likedTotal > 0
                ? Math.Max(likedTotal, favorites.Count)
                : favorites.Count;
            NotifyHomeCounts();

            favorites = FilterRecentlyUnfavorited(favorites);
            Replace(Favorites, favorites);
            MergeRecentFavorites(true);
            Player.SyncCurrentFlags(Favorites);
            TrackRows.Clear();
            SyncTrackRows();
            NotifyFavoritesChanged();

            _playlistsRaw = playlists.ToList();
            ApplyPlaylistOrder();
            _playlistGeneration++;
            SelectedPlaylist = null;
            PlaylistTracks.Clear();
            IsPlaylistOpen = false;
            OnPropertyChanged(nameof(HasPlaylistTracks));
            OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
            OnPropertyChanged(nameof(PlaylistTracksEmptyText));

            _yandexFavoritesSnapshot.Clear();
            _yandexFavoritesSnapshot.AddRange(Favorites);
            _yandexPlaylistsSnapshot.Clear();
            _yandexPlaylistsSnapshot.AddRange(_playlistsRaw);
            _yandexSnapshotReady = true;
            _ = LoadYandexDiscoverAsync();

            if (updateUi)
            {
                StatusText = $"Яндекс Музыка: {favorites.Count} треков, {playlists.Count} плейлистов.";
            }

            _loaded = true;
            if (!_recommendationsLoaded || Recommendations.Count == 0)
            {
                // Прогреваем рекомендации в фоне, чтобы вкладка открывалась сразу.
                _ = LoadRecommendationsAsync();
            }
        }
        catch (Exception ex)
        {
            if (updateUi)
            {
                ErrorText = "Не удалось загрузить Яндекс Музыку: " + ex.Message;
                StatusText = string.Empty;
            }
        }
        finally
        {
            if (updateUi)
            {
                IsBusy = false;
                IsLibraryLoading = false;
            }

            _refreshing = false;
        }
    }

    private void HandleYandexSessionExpired()
    {
        LogoutYandex();
        YandexAuthStatus = "Срок действия токена истёк или он был отозван. Войдите через Яндекс заново.";
        _journal.Warn("Яндекс Музыка: токен истёк или отозван, требуется повторный вход.");
    }

    private async Task LoadMoreYandexFavoritesAsync()
    {
        if (!IsYandexAuthorized
            || _yandexService is null
            || _favoritesLoading
            || !_favoritesHasMore)
        {
            return;
        }

        _favoritesLoading = true;
        try
        {
            var service = _yandexService;
            var generation = _serviceGeneration;
            var total = await service
                .GetLikedCountAsync(CancellationToken.None)
                .ConfigureAwait(true);
            if (total <= 0 && Favorites.Count > 0)
            {
                service.InvalidateLikesCache();
                total = await service
                    .GetLikedCountAsync(CancellationToken.None)
                    .ConfigureAwait(true);
            }
            if (total <= 0)
            {
                if (Favorites.Count > 0)
                {
                    StatusText = "Не удалось загрузить список любимых треков Яндекса.";
                }
                return;
            }
            var offset = _favoritesOffset;
            var page = await service
                .GetLikedTracksAsync(100, offset, CancellationToken.None)
                .ConfigureAwait(true);
            if (generation != _serviceGeneration
                || !IsYandexService
                || !ReferenceEquals(service, _yandexService)
                || !IsYandexAuthorized)
            {
                return;
            }
            if (page.Count == 0 && offset < total)
            {
                // Отдельный chunk мог не загрузиться — повторяем его один раз.
                await Task.Delay(250).ConfigureAwait(true);
                page = await service
                    .GetLikedTracksAsync(100, offset, CancellationToken.None)
                    .ConfigureAwait(true);
                if (generation != _serviceGeneration
                    || !IsYandexService
                    || !ReferenceEquals(service, _yandexService)
                    || !IsYandexAuthorized)
                {
                    return;
                }
            }

            foreach (var track in page)
            {
                if (IsRecentlyUnfavorited(track.Key))
                {
                    continue;
                }

                if (_favoritesSeen.Add(track.Key))
                {
                    Favorites.Add(track);
                    _favoritesCacheSeen.Add(track.Key);
                    _favoritesCache.Add(track);
                }
            }

            // offset Яндекса — индекс в списке лайков, поэтому двигаем его
            // на размер запрошенного куска, а не на число распарсенных треков.
            var consumed = Math.Max(1, Math.Min(100, Math.Max(0, total - offset)));
            _favoritesOffset = Math.Min(total, offset + consumed);
            _favoritesHasMore = _favoritesOffset < total;
            _yandexFavoritesTotal = Math.Max(total, Favorites.Count);
            NotifyHomeCounts();
            Player.SyncCurrentFlags(Favorites);
            SyncTrackRows();
            NotifyFavoritesChanged();
            StatusText = $"Яндекс Музыка: любимых треков {Favorites.Count}{(_favoritesHasMore ? "+" : string.Empty)}.";
        }
        catch (Exception ex)
        {
            StatusText = "Не удалось догрузить треки: " + ex.Message;
        }
        finally
        {
            _favoritesLoading = false;
        }
    }

    private void OpenAuthLink()
    {
        try
        {
            Process.Start(new ProcessStartInfo(AuthUrl)
            {
                UseShellExecute = true,
            });
            ErrorText = string.Empty;
            StatusText = "VK открыт в браузере. Войдите в нужный аккаунт и вставьте адрес страницы ниже.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось открыть браузер: " + ex.Message;
        }
    }

    private async Task SubmitAuthPasteAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Завершаю вход в VK…";
        try
        {
            var auth = await ResolveAuthInputAsync(AuthPaste);
            var token = auth.Token;
            var userId = auth.UserId;
            if (string.IsNullOrWhiteSpace(token))
            {
                ErrorText = auth.Error ?? "Не удалось получить access_token VK.";
                StatusText = string.Empty;
                return;
            }

            StatusText = "Проверяю доступ к музыке…";
            if (await TryUseTokenAsync(token, userId))
            {
                AuthPaste = string.Empty;
                _journal.Ok("VK Музыка: вход по токену выполнен.");
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            ErrorText = "Вход в VK: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task UseSavedVkSessionAsync()
    {
        if (IsBusy)
        {
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Вхожу с данными прошлой сессии…";
        try
        {
            var saved = VkTokenStore.Unprotect(_settings.VkOAuthProtected);
            var legacyToken = VkTokenStore.Unprotect(_settings.VkTokenProtected);
            var token = string.Empty;
            var userId = 0L;

            if (!string.IsNullOrWhiteSpace(saved))
            {
                var auth = await ResolveAuthInputAsync(saved);
                token = auth.Token;
                userId = auth.UserId;
            }

            if (string.IsNullOrWhiteSpace(token) && !string.IsNullOrWhiteSpace(legacyToken))
            {
                token = legacyToken;
                userId = _settings.VkUserId;
            }

            if (string.IsNullOrWhiteSpace(token))
            {
                ClearSavedVkSession();
                ErrorText = "Сохранённая сессия повреждена или недоступна. Войдите через «Авторизация».";
                StatusText = string.Empty;
                return;
            }

            StatusText = "Проверяю доступ к музыке…";
            if (await TryUseTokenAsync(token, userId))
            {
                _journal.Ok("VK Музыка: вход с данными прошлой сессии выполнен.");
                await RefreshAsync();
            }
        }
        catch (Exception ex)
        {
            ErrorText = "Вход по сохранённой сессии: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static string BuildVkSessionLink(string token, long userId) =>
        "https://oauth.vk.com/blank.html#access_token=" + Uri.EscapeDataString(token)
        + "&user_id=" + userId;

    private void EnsureSavedVkSessionFromToken()
    {
        if (!string.IsNullOrWhiteSpace(_settings.VkOAuthProtected))
        {
            return;
        }

        var token = VkTokenStore.Unprotect(_settings.VkTokenProtected);
        if (string.IsNullOrWhiteSpace(token) || _settings.VkUserId <= 0)
        {
            return;
        }

        var protectedLink = VkTokenStore.Protect(
            BuildVkSessionLink(token, _settings.VkUserId));
        if (string.IsNullOrWhiteSpace(protectedLink))
        {
            return;
        }

        _settings.VkOAuthProtected = protectedLink;
        _settings.VkOAuthSavedAt = DateTime.Now.ToString("dd.MM.yyyy HH:mm");
        Save();
    }

    private void ClearSavedVkSession()
    {
        if (string.IsNullOrEmpty(_settings.VkOAuthProtected)
            && string.IsNullOrEmpty(_settings.VkOAuthSavedAt)
            && string.IsNullOrEmpty(_settings.VkTokenProtected)
            && _settings.VkUserId <= 0)
        {
            return;
        }

        _settings.VkOAuthProtected = string.Empty;
        _settings.VkOAuthSavedAt = string.Empty;
        _settings.VkTokenProtected = string.Empty;
        _settings.VkUserId = 0;
        Save();
        OnPropertyChanged(nameof(HasSavedVkSession));
        OnPropertyChanged(nameof(SavedVkSessionText));
    }

    private async Task<(string Token, long UserId, string? Error)> ResolveAuthInputAsync(string input)
    {
        var text = Uri.UnescapeDataString(input.Trim());
        var codeMatch = Regex.Match(text, @"[?&#]code=([^&\s#]+)", RegexOptions.IgnoreCase);
        if (codeMatch.Success
            && !text.Contains("access_token=", StringComparison.OrdinalIgnoreCase))
        {
            var exchange = await VkMusicService.ExchangeCodeAsync(codeMatch.Groups[1].Value);
            return (exchange.Token ?? string.Empty, exchange.UserId,
                exchange.Success ? null : exchange.Error ?? "VK не принял код авторизации.");
        }

        var (token, userId) = ParseVkToken(text);
        return (token, userId, string.IsNullOrWhiteSpace(token)
            ? "Вставьте ссылку после входа в VK (с code=... или access_token=...) или сам токен."
            : null);
    }

    private async Task<bool> TryUseTokenAsync(string token, long userId, long? expiresIn = null)
    {
        var probe = await VkMusicService.ProbeAudioAsync(token);
        if (probe.Client is null)
        {
            var lifetime = expiresIn is null
                ? "не указан VK"
                : expiresIn.Value == 0
                    ? "0 (бессрочный)"
                    : expiresIn.Value + " c";
            ErrorText = "Вход выполнен, но VK не дал этому токену доступ к музыке. "
                        + "Нажмите «Авторизоваться» ещё раз и подтвердите вход. "
                        + "Ответ VK: " + (probe.Error ?? "нет доступа к audio.*")
                        + " [токен: " + VkMusicService.DescribeToken(token)
                        + "; срок: " + lifetime + "]";
            StatusText = string.Empty;
            _journal.Warn(
                "VK: токен получен, но audio.get недоступен. Режим: "
                + VkMusicService.ApiModeToSetting(probe.Mode)
                + ", ответ: " + (probe.Error ?? "нет"));
            return false;
        }

        _clientKind = probe.Client.Value;
        _apiMode = probe.Mode;
        if (userId <= 0)
        {
            var probeService = new VkMusicService(token, _clientKind, _apiMode);
            var me = await probeService.GetUserInfoAsync(0).ConfigureAwait(true);
            userId = me?.Id ?? 0;
        }

        if (userId <= 0)
        {
            ErrorText = "Токен принят, но VK не вернул пользователя. Скопируйте полную ссылку из адресной строки.";
            StatusText = string.Empty;
            return false;
        }

        var protectedToken = VkTokenStore.Protect(token);
        var tokenPersisted = !string.IsNullOrWhiteSpace(protectedToken);
        if (!tokenPersisted)
        {
            _journal.Warn(
                "VK: Windows не смог защитить токен для сохранения. "
                + "Вход будет действовать только до перезапуска.");
        }

        _settings.VkClient = _clientKind switch
        {
            VkClientKind.Kate => "kate",
            VkClientKind.VkMobile => "vkmobile",
            _ => "android",
        };
        _settings.VkApiMode = VkMusicService.ApiModeToSetting(_apiMode);
        var userChanged = _settings.VkUserId > 0 && _settings.VkUserId != userId;
        if (userChanged)
        {
            // Не восстанавливаем трек предыдущего аккаунта.
            _settings.ResumeTrackJson = string.Empty;
            _settings.ResumePositionSeconds = 0;
            ClearFavoriteOverlays();
        }

        _settings.VkTokenProtected = protectedToken ?? string.Empty;
        _settings.VkUserId = userId;
        _settings.VkUserName = string.Empty;
        var savedLink = VkTokenStore.Protect(BuildVkSessionLink(token, userId));
        if (!string.IsNullOrWhiteSpace(savedLink))
        {
            _settings.VkOAuthProtected = savedLink;
            _settings.VkOAuthSavedAt = DateTime.Now.ToString("dd.MM.yyyy HH:mm");
        }

        _userName = string.Empty;
        Save();
        OnPropertyChanged(nameof(HasSavedVkSession));
        OnPropertyChanged(nameof(SavedVkSessionText));

        _user = null;
        _vkUserCache = null;
        _vkSnapshotReady = false;
        _vkFavoritesSnapshot.Clear();
        _vkPlaylistsSnapshot.Clear();
        IsLibraryLoading = true;
        _friendsLoaded = false;
        _friendsLoading = false;
        _favoritesGeneration++;
        _playlistGeneration++;
        _favoritesHasMore = true;
        _playlistHasMore = true;
        _favoritesSeen.Clear();
        _playlistSeen.Clear();
        _favoritesCache.Clear();
        _favoritesCacheSeen.Clear();
        _favoritesCacheLoaded = false;
        _favoritesCacheTask = null;
        Favorites.Clear();
        Playlists.Clear();
        SearchResults.Clear();
        MixTracks.Clear();
        Recommendations.Clear();
        OnPropertyChanged(nameof(HasRecommendations));
        _vkRecommendationsSnapshot.Clear();
        _yandexRecommendationsSnapshot.Clear();
        _recommendationsLoaded = false;
        IsRecommendationOpen = false;
        SelectedRecommendation = null;
        PlaylistTracks.Clear();
        Friends.Clear();
        ResetFriendData();
        SelectedPlaylist = null;
        SelectedFriend = null;
        SelectedFriendPlaylist = null;
        IsPlaylistOpen = false;
        IsFriendOpen = false;
        IsFriendPlaylistOpen = false;
        if (!userChanged)
        {
            SavePlaybackState();
        }

        Player.Stop();
        _resumeAttempted = false;
        _loginTimer.Stop();
        HasLoginBlock = false;
        _service = new VkMusicService(token, _clientKind, _apiMode);
        _serviceGeneration++;
        IsAuthorized = true;
        if (Player.Current is null)
        {
            _resumeAttempted = TryRestorePlaybackState();
        }

        _loaded = false;
        ErrorText = string.Empty;
        StatusText = "Вход выполнен. Загружаю музыку…";
        return true;
    }

    private static (string Token, long UserId) ParseVkToken(string input)
    {
        var text = input.Trim();

        var errorMatch = Regex.Match(
            text,
            @"[?&#]error=([^&\s#]+)",
            RegexOptions.IgnoreCase);
        if (errorMatch.Success)
        {
            return (string.Empty, 0);
        }

        var tokenMatch = Regex.Match(text, @"access_token=([^&\s#]+)", RegexOptions.IgnoreCase);
        var idMatch = Regex.Match(text, @"user_id=(\d+)", RegexOptions.IgnoreCase);
        if (tokenMatch.Success)
        {
            var token = tokenMatch.Groups[1].Value;
            var userId = idMatch.Success && long.TryParse(idMatch.Groups[1].Value, out var id) ? id : 0;
            return (token, userId);
        }

        // Разрешаем вставить просто токен, но только если он похож на токен VK.
        return Regex.IsMatch(text, "^[A-Za-z0-9._~+/=-]{20,}$")
            ? (text, 0)
            : (string.Empty, 0);
    }

    private static bool LooksLikeFloodControl(string error) =>
        error.Contains("ограничил", StringComparison.OrdinalIgnoreCase)
        || error.Contains("flood", StringComparison.OrdinalIgnoreCase)
        || error.Contains("bruteforce", StringComparison.OrdinalIgnoreCase)
        || error.Contains("попыт", StringComparison.OrdinalIgnoreCase);

    private void StartLoginCooldown(TimeSpan duration)
    {
        _loginBlockedUntil = DateTime.Now + duration;
        HasLoginBlock = true;
        UpdateLoginCooldown();
        _loginTimer.Start();
    }

    private void UpdateLoginCooldown()
    {
        var left = _loginBlockedUntil - DateTime.Now;
        if (left <= TimeSpan.Zero)
        {
            _loginTimer.Stop();
            HasLoginBlock = false;
            return;
        }

    }

    private static string NormalizeLogin(string value)
    {
        var text = value.Trim();
        if (text.Length == 0 || text.Contains('@'))
        {
            return text;
        }

        var digits = new string(text.Where(char.IsDigit).ToArray());
        if (digits.Length == 10)
        {
            return "+7" + digits;
        }

        if (digits.Length == 11 && digits[0] == '8')
        {
            return "+7" + digits[1..];
        }

        if (digits.Length == 11 && digits[0] == '7')
        {
            return "+" + digits;
        }

        return text;
    }

    private async Task<string?> HandleChallengeAsync(VkChallenge challenge, CancellationToken cancellationToken)
    {
        var app = Application.Current;
        if (app?.Dispatcher is null)
        {
            return null;
        }

        if (challenge.Kind == VkChallengeKind.Captcha
            && !string.IsNullOrWhiteSpace(challenge.CaptchaRedirectUrl))
        {
            return await app.Dispatcher.InvokeAsync(() =>
            {
                var window = new VkCaptchaWindow(challenge.CaptchaRedirectUrl!)
                {
                    Owner = app.MainWindow,
                };
                return window.ShowDialog() == true ? window.Result : null;
            });
        }

        byte[]? image = null;
        if (!string.IsNullOrWhiteSpace(challenge.ImageUrl))
        {
            image = await new VkMusicService(string.Empty)
                .DownloadCaptchaAsync(challenge.ImageUrl!, cancellationToken)
                .ConfigureAwait(false);
        }

        return await app.Dispatcher.InvokeAsync(() =>
        {
            var window = new VkChallengeWindow(challenge.Message, image, challenge.Resend)
            {
                Owner = app.MainWindow,
            };
            return window.ShowDialog() == true ? window.Value : null;
        });
    }

    private async Task<IReadOnlyList<VkAudioTrack>> LoadFavoritesPageAsync(long userId)
    {
        var generation = ++_favoritesGeneration;
        _favoritesOffset = 0;
        _favoritesSeen.Clear();
        _favoritesHasMore = true;
        var page = await _service.GetFavoritesAsync(userId, 100, 0).ConfigureAwait(true);
        if (!IsAuthorized || generation != _favoritesGeneration)
        {
            return Array.Empty<VkAudioTrack>();
        }

        _favoritesCache.Clear();
        _favoritesCacheSeen.Clear();
        var loaded = 0;
        foreach (var track in page)
        {
            if (IsRecentlyUnfavorited(track.Key))
            {
                continue;
            }

            loaded++;
            _favoritesSeen.Add(track.Key);
            AddToFavoritesCache(track);
        }

        _favoritesCacheLoaded = page.Count < 100;
        _favoritesCacheTask = null;
        _favoritesOffset = loaded;
        _favoritesHasMore = page.Count >= 100;
        if (!_favoritesCacheLoaded)
        {
            _ = EnsureFavoritesCacheAsync();
        }

        return page;
    }

    private void AddToFavoritesCache(VkAudioTrack track)
    {
        if (IsRecentlyUnfavorited(track.Key))
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(track.Key) && _favoritesCacheSeen.Add(track.Key))
        {
            _favoritesCache.Add(track);
        }
    }

    private void RemoveFromFavoritesCache(string key)
    {
        if (!_favoritesCacheSeen.Remove(key))
        {
            return;
        }

        _favoritesCache.RemoveAll(track =>
            StringComparer.OrdinalIgnoreCase.Equals(track.Key, key));
    }

    private void SyncCurrentTrackHighlight(bool clear = false)
    {
        var key = clear ? null : Player.Current?.Key;

        void Apply(IEnumerable<VkAudioTrack> tracks)
        {
            foreach (var track in tracks)
            {
                track.IsCurrent = key is not null
                                  && string.Equals(track.Key, key, StringComparison.OrdinalIgnoreCase);
            }
        }

        Apply(Favorites);
        Apply(TrackRows.Select(row => row.Track));
        Apply(SearchRows.Select(row => row.Track));
        Apply(SearchResults);
        Apply(PlaylistTracks);
        Apply(MixTracks);
        Apply(FriendFavorites);
        Apply(FriendPlaylistTracks);
        Apply(Top100);
        Apply(ArtistTracks);
        Apply(Player.Queue);
        Apply(_favoritesCache);
        Apply(DownloadedTracks);
        foreach (var recommendationItem in Recommendations)
        {
            Apply(recommendationItem.Tracks);
        }
        if (SelectedRecommendation is { } selectedRecommendation)
        {
            Apply(selectedRecommendation.Tracks);
        }

        SyncFavoriteFlags();
    }

    /// <summary>Обновляет сердечки и метки закрепления у треков после смены очереди/текущего трека.</summary>
    public void RefreshFavoriteFlags()
    {
        SyncFavoriteFlags();
        SyncPinnedFlags();
    }

    private void SyncFavoriteFlags()
    {
        void Apply(IEnumerable<VkAudioTrack>? tracks)
        {
            if (tracks is null)
            {
                return;
            }

            foreach (var track in tracks)
            {
                if (track is not null)
                {
                    track.IsFavorite = IsTrackFavorite(track);
                }
            }
        }

        Apply(Favorites);
        Apply(TrackRows.Select(row => row.Track));
        Apply(SearchRows.Select(row => row.Track));
        Apply(SearchResults);
        Apply(PlaylistTracks);
        Apply(MixTracks);
        Apply(FriendFavorites);
        Apply(FriendPlaylistTracks);
        Apply(Top100);
        Apply(ArtistTracks);
        Apply(Player.Queue);
        Apply(_favoritesCache);
        Apply(DownloadedTracks);
        foreach (var recommendationItem in Recommendations)
        {
            Apply(recommendationItem.Tracks);
        }
        if (SelectedRecommendation is { } selectedRecommendation)
        {
            Apply(selectedRecommendation.Tracks);
        }
    }

    private void SyncTrackRows()
    {
        if (IsFavoriteSearchActive)
        {
            return;
        }

        var desired = new List<VkAudioTrack>();
        var desiredKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in Favorites)
        {
            if (desiredKeys.Add(track.Key))
            {
                desired.Add(track);
            }
        }

        // O(n) вместо O(n²): переиспользуем существующие строки и заменяем
        // коллекцию одним Reset, чтобы не дёргать ListBox на каждом треке.
        var existingRows = new Dictionary<string, MusicTrackRow>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < TrackRows.Count; i++)
        {
            var row = TrackRows[i];
            existingRows.TryAdd(row.Track.Key, row);
        }

        var nextRows = new List<MusicTrackRow>(desired.Count);
        var sameOrder = desired.Count == TrackRows.Count;
        var appendOnly = desired.Count > TrackRows.Count;
        for (var i = 0; i < desired.Count; i++)
        {
            var track = desired[i];
            if (!existingRows.TryGetValue(track.Key, out var row))
            {
                row = new MusicTrackRow(track, "Любимые");
            }

            nextRows.Add(row);
            if (i < TrackRows.Count)
            {
                if (!string.Equals(
                        TrackRows[i].Track.Key,
                        track.Key,
                        StringComparison.OrdinalIgnoreCase))
                {
                    sameOrder = false;
                    appendOnly = false;
                }
            }
            else
            {
                sameOrder = false;
            }
        }

        if (!sameOrder)
        {
            if (appendOnly)
            {
                // Догрузка страницы в конец: добавляем только новые строки,
                // не сбрасывая весь ListBox и его прокрутку.
                for (var i = TrackRows.Count; i < nextRows.Count; i++)
                {
                    TrackRows.Add(nextRows[i]);
                }
            }
            else
            {
                ReplaceAllItems(TrackRows, nextRows);
            }
        }

        OnPropertyChanged(nameof(ShowFavoritesEmpty));
        SyncCurrentTrackHighlight();
    }

    private void NotifyFavoritesChanged()
    {
        UpdateProtectedCacheKeys();
        SyncFavoriteFlags();
        FavoritesView.Refresh();
        Player.NotifyFavoritesChanged();
        OnPropertyChanged(nameof(HasFavorites));
        OnPropertyChanged(nameof(HasVisibleFavorites));
        OnPropertyChanged(nameof(FavoritesEmptyText));
        OnPropertyChanged(nameof(ShowFavoritesEmpty));
        OnPropertyChanged(nameof(HasMixTracks));
    }

    public bool IsTrackFavorite(VkAudioTrack? track)
    {
        if (track is null)
        {
            return false;
        }

        if (IsRecentlyUnfavorited(track.Key))
        {
            return false;
        }

        if (_favoriteKeys.Contains(track.Key))
        {
            return true;
        }

        if (_favoritesCacheSeen.Contains(track.Key))
        {
            return true;
        }

        lock (_recentFavorites)
        {
            if (_recentFavorites.ContainsKey(track.Key))
            {
                return true;
            }
        }

        var snapshot = IsYandexTrack(track) ? _yandexFavoritesSnapshot : _vkFavoritesSnapshot;
        return snapshot.Any(item =>
            string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase));
    }

    private void RememberRecentFavorite(VkAudioTrack track, bool liked)
    {
        if (string.IsNullOrWhiteSpace(track.Key))
        {
            return;
        }

        lock (_recentFavorites)
        {
            if (liked)
            {
                _recentFavorites[track.Key] = (track, DateTime.UtcNow);
            }
            else
            {
                _recentFavorites.Remove(track.Key);
            }
        }
    }

    private void ForgetRecentFavorite(string key)
    {
        lock (_recentFavorites)
        {
            _recentFavorites.Remove(key);
        }
    }

    private void ClearFavoriteOverlays()
    {
        lock (_recentFavorites)
        {
            _recentFavorites.Clear();
        }

        lock (_recentUnfavorites)
        {
            _recentUnfavorites.Clear();
        }
    }

    private void RememberRecentUnfavorite(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return;
        }

        lock (_recentUnfavorites)
        {
            var now = DateTime.UtcNow;
            foreach (var stale in _recentUnfavorites.Keys.ToList())
            {
                if (now - _recentUnfavorites[stale] > RecentUnfavoriteLifetime)
                {
                    _recentUnfavorites.Remove(stale);
                }
            }

            _recentUnfavorites[key] = now;
        }
    }

    private void ForgetRecentUnfavorite(string key)
    {
        lock (_recentUnfavorites)
        {
            _recentUnfavorites.Remove(key);
        }
    }

    private bool IsRecentlyUnfavorited(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        lock (_recentUnfavorites)
        {
            if (!_recentUnfavorites.TryGetValue(key, out var at))
            {
                return false;
            }

            if (DateTime.UtcNow - at <= RecentUnfavoriteLifetime)
            {
                return true;
            }

            _recentUnfavorites.Remove(key);
            return false;
        }
    }

    private List<VkAudioTrack> FilterRecentlyUnfavorited(IEnumerable<VkAudioTrack> tracks) =>
        tracks.Where(track => !IsRecentlyUnfavorited(track.Key)).ToList();

    private void MergeRecentFavorites(bool yandexService)
    {
        List<VkAudioTrack> tracks;
        lock (_recentFavorites)
        {
            var now = DateTime.UtcNow;
            foreach (var key in _recentFavorites.Keys.ToList())
            {
                if (now - _recentFavorites[key].At > RecentFavoriteLifetime)
                {
                    _recentFavorites.Remove(key);
                }
            }

            tracks = _recentFavorites.Values
                .Where(item => IsYandexTrack(item.Track) == yandexService)
                .OrderBy(item => item.At)
                .Select(item => item.Track)
                .ToList();
        }

        foreach (var track in tracks)
        {
            if (IsRecentlyUnfavorited(track.Key))
            {
                continue;
            }

            _favoritesSeen.Add(track.Key);
            AddToFavoritesCache(track);
            if (Favorites.All(item =>
                    !string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase)))
            {
                Favorites.Insert(0, track);
            }
        }
    }

    private bool LoadProtectedCacheKeys(AppSettings settings)
    {
        if (settings.Extra.TryGetValue("favorite_cache_keys", out var value)
            && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String
                    && item.GetString() is { Length: > 0 } key)
                {
                    _knownProtectedCacheKeys.Add(key);
                }
            }
        }

        VkMusicService.SetProtectedPlaybackKeys(_knownProtectedCacheKeys);
        VkMusicService.SetProtectedKeysReady(_knownProtectedCacheKeys.Count > 0);
        return _knownProtectedCacheKeys.Count > 0;
    }

    private void UpdateProtectedCacheKeys(bool persist = true)
    {
        AddProtectedKeys(_knownProtectedCacheKeys, Favorites);
        AddProtectedKeys(_knownProtectedCacheKeys, _favoritesCache);
        AddProtectedKeys(_knownProtectedCacheKeys, _vkFavoritesSnapshot);
        AddProtectedKeys(_knownProtectedCacheKeys, _yandexFavoritesSnapshot);
        AddProtectedKeys(_knownProtectedCacheKeys, DownloadedTracks);
        VkMusicService.SetProtectedPlaybackKeys(_knownProtectedCacheKeys);
        VkMusicService.SetProtectedKeysReady(true);

        if (_lastProtectedCacheKeys is not null
            && _lastProtectedCacheKeys.SetEquals(_knownProtectedCacheKeys))
        {
            return;
        }

        if (!persist)
        {
            // Во время постраничной загрузки избранного не пишем settings.json на каждой странице.
            return;
        }

        _lastProtectedCacheKeys = new HashSet<string>(
            _knownProtectedCacheKeys,
            StringComparer.OrdinalIgnoreCase);
        // Пустой набор тоже сохраняем, иначе старые ключи воскреснут после перезапуска.
        _settings.Extra["favorite_cache_keys"] =
            JsonSerializer.SerializeToElement(_knownProtectedCacheKeys.ToArray());
        Save();
    }

    private static void AddProtectedKeys(
        ISet<string> keys,
        IEnumerable<VkAudioTrack> tracks)
    {
        foreach (var track in tracks)
        {
            if (!string.IsNullOrWhiteSpace(track.Key))
            {
                keys.Add(track.Key);
            }

            keys.Add($"{track.OwnerId}_{track.Id}");
        }
    }

    private void RemoveFromProtectedCacheKeys(VkAudioTrack track)
    {
        var keys = new[]
        {
            track.Key,
            $"{track.OwnerId}_{track.Id}",
        };
        foreach (var key in keys.Where(key => !string.IsNullOrWhiteSpace(key)))
        {
            _knownProtectedCacheKeys.Remove(key);
        }

        RemoveFromSnapshot(_vkFavoritesSnapshot, track.Key);
        RemoveFromSnapshot(_yandexFavoritesSnapshot, track.Key);
    }

    private static void RemoveFromSnapshot(
        List<VkAudioTrack> snapshot,
        string key)
    {
        var index = snapshot.FindIndex(item => string.Equals(
            item.Key,
            key,
            StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            snapshot.RemoveAt(index);
        }
    }

    private Task EnsureFavoritesCacheAsync()
    {
        if (_favoritesCacheLoaded)
        {
            return Task.CompletedTask;
        }

        return _favoritesCacheTask ??= LoadRemainingFavoritesCacheAsync();
    }

    private async Task LoadRemainingFavoritesCacheAsync()
    {
        var generation = _favoritesGeneration;
        var service = _service;
        var userId = _settings.VkUserId;
        try
        {
            var offset = _favoritesCache.Count;
            var pages = 0;
            while (IsAuthorized
                   && generation == _favoritesGeneration
                   && userId > 0
                   && pages++ < 300)
            {
                var page = await service
                    .GetFavoritesAsync(userId, 100, offset)
                    .ConfigureAwait(true);
                if (!IsAuthorized || generation != _favoritesGeneration)
                {
                    return;
                }

                if (page.Count == 0)
                {
                    _favoritesCacheLoaded = true;
                    _favoritesHasMore = false;
                    UpdateProtectedCacheKeys(persist: true);
                    return;
                }

                var before = _favoritesCacheSeen.Count;
                foreach (var track in page)
                {
                    AddToFavoritesCache(track);
                }

                // Догруженные страницы тоже должны попасть под защиту
                // автоочистки, иначе любимые после 100-го трека теряются.
                UpdateProtectedCacheKeys(persist: false);
                offset += page.Count;
                if (_favoritesCacheSeen.Count == before)
                {
                    // Сервер вернул уже известную страницу — не зацикливаемся.
                    return;
                }

                // Небольшая пауза, чтобы не получить flood control VK.
                await Task.Delay(60).ConfigureAwait(true);
            }
        }
        catch (Exception)
        {
            // Поиск всё равно сможет работать по уже загруженной части.
        }
        finally
        {
            if (generation == _favoritesGeneration)
            {
                _favoritesCacheTask = null;
                UpdateProtectedCacheKeys(persist: true);
            }
        }
    }

    public async Task LoadMoreFavoritesAsync()
    {
        if (IsYandexService)
        {
            await LoadMoreYandexFavoritesAsync();
            return;
        }

        if (!IsAuthorized || _favoritesLoading || !_favoritesHasMore || _refreshing
            || IsFavoritesPagingCoolingDown)
        {
            return;
        }

        _favoritesLoading = true;
        _favoritesPageCooldownUntil = DateTime.UtcNow.AddMilliseconds(350);
        var generation = _favoritesGeneration;
        try
        {
            // Если фоновая загрузка уже принесла следующие страницы —
            // показываем их без сетевого запроса.
            var cached = _favoritesCache
                .Where(track => !_favoritesSeen.Contains(track.Key))
                .Take(100)
                .ToList();
            if (cached.Count > 0)
            {
                var cachedAdded = 0;
                foreach (var track in cached)
                {
                    if (_favoritesSeen.Add(track.Key))
                    {
                        Favorites.Add(track);
                        cachedAdded++;
                    }
                }

                _favoritesOffset = Math.Max(_favoritesOffset, Favorites.Count);
                _favoritesHasMore = _favoritesCache.Any(track => !_favoritesSeen.Contains(track.Key))
                                    || !_favoritesCacheLoaded;
                Player.SyncCurrentFlags(Favorites);
                SyncTrackRows();
                NotifyFavoritesChanged();
                StatusText = $"Любимых треков: {Favorites.Count}{(_favoritesHasMore ? "+" : string.Empty)} · плейлистов: {Playlists.Count}.";
                if (cachedAdded > 0 || _favoritesHasMore)
                {
                    return;
                }
            }

            if (_favoritesCacheLoaded)
            {
                _favoritesHasMore = false;
                return;
            }

            var page = await _service
                .GetFavoritesAsync(_settings.VkUserId, 100, _favoritesOffset)
                .ConfigureAwait(true);
            if (!IsAuthorized || generation != _favoritesGeneration)
            {
                return;
            }

            if (page.Count == 0)
            {
                _favoritesHasMore = false;
                return;
            }

            var loaded = 0;
            foreach (var track in page)
            {
                if (IsRecentlyUnfavorited(track.Key))
                {
                    continue;
                }

                loaded++;
                AddToFavoritesCache(track);
                if (_favoritesSeen.Add(track.Key))
                {
                    Favorites.Add(track);
                }
            }

            _favoritesOffset += loaded;
            _favoritesHasMore = page.Count >= 100;

            Player.SyncCurrentFlags(Favorites);
            SyncTrackRows();
            NotifyFavoritesChanged();
            StatusText = $"Любимых треков: {Favorites.Count}{(_favoritesHasMore ? "+" : string.Empty)} · плейлистов: {Playlists.Count}.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось догрузить любимые треки: " + ex.Message;
        }
        finally
        {
            _favoritesLoading = false;
        }
    }

}

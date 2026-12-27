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
    private static bool TryParseDownloadedStem(
        string stem,
        out string service,
        out long ownerId,
        out long id)
    {
        service = "vk";
        ownerId = 0;
        id = 0;
        if (stem.StartsWith("ym_", StringComparison.OrdinalIgnoreCase)
            && long.TryParse(stem[3..], out id))
        {
            service = "yandex";
            return id > 0;
        }

        var separator = stem.IndexOf('_');
        if (separator <= 0
            || !long.TryParse(stem[..separator], out ownerId)
            || !long.TryParse(stem[(separator + 1)..], out id))
        {
            return false;
        }

        return id > 0;
    }

    private void RemoveDownloadedTrack(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        try
        {
            if (string.Equals(Player.Current?.Key, track.Key, StringComparison.OrdinalIgnoreCase))
            {
                Player.Stop();
            }

            var stem = string.IsNullOrWhiteSpace(track.Key) ? string.Empty : track.Key;
            var directory = VkMusicService.CacheDirectory;
            var failed = false;
            foreach (var extension in new[] { ".mp3", ".aac", ".m4a" })
            {
                var path = Path.Combine(directory, stem + extension);
                try
                {
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                    }
                }
                catch (Exception)
                {
                    failed = true;
                }
            }

            if (failed)
            {
                DownloadsStatus = "Файл занят плеером — остановите воспроизведение и повторите.";
                return;
            }

            foreach (var extension in new[] { ".mp3", ".aac", ".m4a" })
            {
                TryDeleteDownloadSidecar(Path.Combine(directory, stem + extension));
            }

            if (stem.Length > 0)
            {
                TryDeleteDownloadSidecar(VkMusicService.CacheMetadataPath(stem));
            }

            Player.RemoveFromQueue(track.Key);

            var item = DownloadedTracks.FirstOrDefault(candidate =>
                string.Equals(candidate.Key, track.Key, StringComparison.OrdinalIgnoreCase));
            if (item is not null)
            {
                DownloadedTracks.Remove(item);
            }

            DownloadsStatus = DownloadedTracks.Count == 0
                ? "Скачанных треков пока нет."
                : $"Скачанных треков: {DownloadedTracks.Count}.";
        }
        catch (Exception ex)
        {
            DownloadsStatus = "Не удалось удалить файл: " + ex.Message;
        }

        OnPropertyChanged(nameof(HasDownloadedTracks));
        OnPropertyChanged(nameof(ShowDownloadsEmpty));
        RefreshDownloadsView();
    }

    private static void TryDeleteDownloadSidecar(string path)
    {
        foreach (var suffix in new[] { string.Empty, ".clean", ".censored" })
        {
            try
            {
                var target = path + suffix;
                if (File.Exists(target))
                {
                    File.Delete(target);
                }
            }
            catch (Exception)
            {
                // Файл может быть занят плеером.
            }
        }
    }

    private async Task LoadFriendsAsync()
    {
        if (!IsAuthorized || _friendsLoading)
        {
            return;
        }

        _friendsLoading = true;
        ErrorText = string.Empty;
        StatusText = "Загружаю друзей…";
        try
        {
            var allFriends = await _service.GetFriendsAsync(_settings.VkUserId, 100, 0);
            if (!IsAuthorized)
            {
                return;
            }

            var friends = allFriends.Where(friend => friend.HasAudioAccess).ToList();
            _friendsLoaded = true;
            Replace(Friends, friends);
            OnPropertyChanged(nameof(HasFriends));
            StatusText = friends.Count == 0
                ? allFriends.Count == 0
                    ? "Друзей не найдено."
                    : "Нет друзей с открытыми аудиозаписями."
                : $"Друзей с открытыми аудио: {friends.Count}.";
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не дал доступ к токену или странице. Войдите заново через <Настройки> и повторите попытку."
                : "Срок VK истёк. Войдите заново.");
        }
        catch (Exception ex)
        {
            ErrorText = "Друзья VK: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            _friendsLoading = false;
        }
    }

    private void ResetFriendData()
    {
        FriendFavorites.Clear();
        FriendPlaylists.Clear();
        FriendPlaylistTracks.Clear();
        OnPropertyChanged(nameof(HasFriendFavorites));
        OnPropertyChanged(nameof(HasFriendPlaylists));
    }

    private void DropUnavailableFriend(VkFriend friend)
    {
        Friends.Remove(friend);
        OnPropertyChanged(nameof(HasFriends));
        IsFriendOpen = false;
        IsFriendPlaylistOpen = false;
        SelectedFriend = null;
        SelectedFriendPlaylist = null;
        ResetFriendData();
        StatusText = "У друга закрыт доступ к аудиозаписям.";
    }

    private async Task OpenFriendAsync(VkFriend? friend)
    {
        if (!IsAuthorized || friend is null || IsBusy)
        {
            return;
        }

        SelectedFriend = friend;
        IsFriendOpen = true;
        IsFriendPlaylistOpen = false;
        IsArtistOpen = false;
        IsPlaylistOpen = false;
        SelectedFriendPlaylist = null;
        ResetFriendData();

        if (!friend.HasAudioAccess)
        {
            DropUnavailableFriend(friend);
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Загружаю музыку друга…";
        try
        {
            var favoritesTask = _service.GetFavoritesAsync(friend.Id, 100, 0);
            var playlistsTask = _service.GetPlaylistsAsync(friend.Id, 100, 0);
            await Task.WhenAll(favoritesTask, playlistsTask).ConfigureAwait(true);
            var favorites = await favoritesTask.ConfigureAwait(true);
            var playlists = await playlistsTask.ConfigureAwait(true);

            if (!IsFriendOpen || SelectedFriend?.Id != friend.Id)
            {
                return;
            }

            Replace(FriendFavorites, favorites);
            var friendFirst = friend.FirstName;
            var friendLast = friend.LastName;
            foreach (var playlist in playlists)
            {
                playlist.IsOwn = IsOwnPlaylist(playlist, friend.Id, friendFirst, friendLast);
                playlist.IsInUserLibrary = IsPlaylistInLibrary(playlist);
            }

            Replace(
                FriendPlaylists,
                playlists
                    .OrderByDescending(playlist => playlist.IsOwn)
                    .ToList());
            Player.SyncCurrentFlags(FriendFavorites);
            OnPropertyChanged(nameof(HasFriendFavorites));
            OnPropertyChanged(nameof(HasFriendPlaylists));
            OnPropertyChanged(nameof(CanAddFriendPlaylist));
            OnPropertyChanged(nameof(IsFriendPlaylistInLibrary));
            StatusText = $"Друг: {friend.DisplayName}. Треков: {favorites.Count}, плейлистов: {playlists.Count}.";
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не дал доступ к токену или странице. Войдите заново через <Настройки> и повторите попытку."
                : "Срок VK истёк. Войдите заново.");
        }
        catch (VkApiException ex) when (ex.Code == 201)
        {
            DropUnavailableFriend(friend);
        }
        catch (Exception ex)
        {
            ResetFriendData();
            ErrorText = "Музыка друга: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task OpenFriendPlaylistAsync(VkPlaylist? playlist)
    {
        if (!IsAuthorized || playlist is null || IsBusy)
        {
            return;
        }

        playlist.IsInUserLibrary = IsPlaylistInLibrary(playlist);
        SelectedFriendPlaylist = playlist;
        IsFriendPlaylistOpen = true;
        IsArtistOpen = false;
        IsPlaylistOpen = false;
        FriendPlaylistTracks.Clear();
        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Загружаю плейлист друга…";
        try
        {
            var tracks = await _service.GetPlaylistTracksAsync(playlist, 100, 0);
            if (!IsFriendPlaylistOpen || SelectedFriendPlaylist?.Id != playlist.Id)
            {
                return;
            }

            Replace(FriendPlaylistTracks, tracks);
            Player.SyncCurrentFlags(FriendPlaylistTracks);
            StatusText = tracks.Count == 0
                ? "В плейлисте друга нет треков."
                : $"Треков: {tracks.Count}.";
        }
        catch (VkApiException ex) when (ex.Code == 201)
        {
            FriendPlaylistTracks.Clear();
            StatusText = "У друга закрыт доступ к аудиозаписям.";
        }
        catch (Exception ex)
        {
            ErrorText = "Плейлист друга: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }


    private async Task StartMixAsync()
    {
        if (!IsAuthorized || IsBusy)
        {
            return;
        }

        IsBusy = true;
        WaveGatherStarted?.Invoke();
        var releaseStarted = false;
        async Task ReleaseWaveAsync()
        {
            if (releaseStarted)
            {
                return;
            }

            releaseStarted = true;
            if (WaveReleaseAnimation is { } release)
            {
                try
                {
                    await release().ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // Анимация не должна ломать запуск микса.
                }
            }
        }

        void ReleaseWaveInBackground()
        {
            if (releaseStarted)
            {
                return;
            }

            releaseStarted = true;
            if (WaveReleaseAnimation is { } release)
            {
                try
                {
                    _ = release();
                }
                catch (Exception)
                {
                    // Анимация не должна ломать запуск микса.
                }
            }
        }

        ErrorText = string.Empty;
        StatusText = "Включаю VK Микс…";
        var generation = _serviceGeneration;
        try
        {
            var tracks = await _service.GetMixAsync(_settings.VkUserId, 50);
            if (generation != _serviceGeneration || !IsVkService)
            {
                return;
            }

            if (tracks.Count == 0)
            {
                ErrorText = "VK Микс не вернул треки. Попробуйте позже.";
                StatusText = string.Empty;
                return;
            }

            Replace(MixTracks, tracks);
            Player.SyncCurrentFlags(MixTracks);
            OnPropertyChanged(nameof(HasMixTracks));
            Player.PlayQueue(MixTracks, MixTracks[0]);
            // Сначала частицы возвращаются из круга в волну, затем открываем миксы.
            await ReleaseWaveAsync().ConfigureAwait(true);
            if (generation != _serviceGeneration || !IsVkService)
            {
                return;
            }

            // Не переносим пользователя во вкладку «Миксы» — он остаётся на главной.
            StatusText = $"VK Микс: {tracks.Count} треков.";
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Войдите заново."
                : "Сессия VK истекла. Войдите заново.");
        }
        catch (Exception ex)
        {
            ErrorText = "VK Микс: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
            ReleaseWaveInBackground();
        }
    }

    private void ShowQueue()
    {
        SetActiveSection("queue");
        OnPropertyChanged(nameof(QueueSummary));
        OnPropertyChanged(nameof(HasQueue));
    }

    private void SetActiveSection(string key)
    {
        if (_activeSection != key)
        {
            LibraryFilter = string.Empty;
            // Статус предыдущего раздела («Треков в плейлисте…», «Миксы готовы.» и т.п.)
            // не должен висеть под содержимым нового.
            StatusText = string.Empty;
        }

        _activeSection = key;
        _suggestionSuppressedFor = null;
        _suggestionsMayOpen = false;
        _suggestionsDirty = false;
        ClearSearchSuggestions();
        if (key == "playlists")
        {
            _ = PopulatePlaylistPreviewsAsync();
        }
        else if (key == "top100")
        {
            _ = LoadTop100Async();
        }
        else if (key == "home")
        {
            _ = PopulatePlaylistPreviewsAsync();
            if ((!_recommendationsLoaded || Recommendations.Count == 0) && !_recommendationsLoading)
            {
                _ = LoadRecommendationsAsync();
            }

            if (IsYandexService && IsYandexAuthorized)
            {
                _ = LoadYandexDiscoverAsync();
            }
            else if (IsVkService && IsAuthorized)
            {
                _ = LoadVkSimilarTracksAsync();
            }
        }

        _artistGeneration++;
        IsArtistOpen = false;
        SelectedArtist = null;
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();
        OnPropertyChanged(nameof(HasArtistTracks));
        OnPropertyChanged(nameof(HasArtistPlaylists));
        OnPropertyChanged(nameof(HasArtistAlbums));
        IsRecommendationOpen = false;
        SelectedRecommendation = null;
        IsPlaylistOpen = false;
        SelectedPlaylist = null;
        if (key != "friends")
        {
            IsFriendOpen = false;
            IsFriendPlaylistOpen = false;
            SelectedFriend = null;
            SelectedFriendPlaylist = null;
        }

        UpdateSectionSelection();
        OnPropertyChanged(nameof(ActiveSection));
        OnPropertyChanged(nameof(IsHomeVisible));
        OnPropertyChanged(nameof(IsFavoritesVisible));
        OnPropertyChanged(nameof(IsPinnedVisible));
        OnPropertyChanged(nameof(IsFavoriteSearchActive));
        OnPropertyChanged(nameof(RowsView));
        OnPropertyChanged(nameof(ShowFavoritesEmpty));
        OnPropertyChanged(nameof(ShowSearchEmpty));
        OnPropertyChanged(nameof(SearchEmptyText));
        OnPropertyChanged(nameof(IsPlaylistsVisible));
        OnPropertyChanged(nameof(IsFriendsVisible));
        OnPropertyChanged(nameof(IsFriendDetailVisible));
        OnPropertyChanged(nameof(IsFriendPlaylistVisible));
        OnPropertyChanged(nameof(IsMixVisible));
        OnPropertyChanged(nameof(IsQueueVisible));
        OnPropertyChanged(nameof(IsRecommendationsVisible));
        OnPropertyChanged(nameof(IsTop100Visible));
        OnPropertyChanged(nameof(IsRecommendationGalleryVisible));
        OnPropertyChanged(nameof(IsRecommendationDetailVisible));
        OnPropertyChanged(nameof(IsLibraryFilterVisible));
        OnPropertyChanged(nameof(LibraryFilterPlaceholder));

        if (key == "friends" && !_friendsLoaded)
        {
            _ = LoadFriendsAsync();
        }

        if (key == "recommendations"
            && (!_recommendationsLoaded || Recommendations.Count == 0))
        {
            _ = LoadRecommendationsAsync();
        }
    }

    private async Task OpenPlaylistAsync(VkPlaylist? playlist)
    {
        if (!IsLibraryAuthorized || playlist is null || IsBusy)
        {
            return;
        }

        playlist.IsInUserLibrary = IsPlaylistInLibrary(playlist);
        SelectedPlaylist = playlist;
        IsArtistOpen = false;
        IsFriendPlaylistOpen = false;
        IsPlaylistOpen = true;
        PlaylistTracks.Clear();
        OnPropertyChanged(nameof(HasPlaylistTracks));
        OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
        OnPropertyChanged(nameof(PlaylistTracksEmptyText));
        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Загружаю плейлист…";
        try
        {
            var tracks = await LoadPlaylistPageAsync(playlist);
            if (!IsPlaylistOpen
                || SelectedPlaylist is not { } selected
                || selected.Id != playlist.Id
                || selected.OwnerId != playlist.OwnerId)
            {
                return;
            }

            SetPlaylistTrackThumb(playlist, tracks.FirstOrDefault()?.ThumbUrl);
            Replace(PlaylistTracks, tracks);
            Player.SyncCurrentFlags(PlaylistTracks);
            OnPropertyChanged(nameof(HasPlaylistTracks));
            OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
            OnPropertyChanged(nameof(PlaylistTracksEmptyText));
            StatusText = tracks.Count == 0
                ? "В плейлисте нет треков."
                : $"Треков в плейлисте: {tracks.Count}.";
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Нажмите «Авторизоваться» и войдите заново."
                : "Сессия VK истекла. Войдите заново.");
        }
        catch (Exception ex)
        {
            ErrorText = "Плейлист VK: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task ToggleTrackFavoriteAsync(VkAudioTrack? track)
    {
        if (track is null || _favoriteTogglesInFlight.Contains(track.Key))
        {
            return;
        }

        var wasFavorite = IsTrackFavorite(track);
        // Мгновенная визуальная реакция: сердечко краснеет/сереет сразу по клику,
        // а после ответа сервера состояние синхронизируется по факту.
        track.IsFavorite = !wasFavorite;
        try
        {
            if (wasFavorite)
            {
                await RemoveTrackAsync(track);
            }
            else
            {
                await AddTrackAsync(track);
            }
        }
        finally
        {
            SyncFavoriteFlags();
            Player.NotifyFavoritesChanged();
        }
    }

    private bool CanWriteTrack(VkAudioTrack track) =>
        IsYandexTrack(track)
            ? IsYandexAuthorized && _yandexService is not null
            : IsAuthorized;

    private long TrackAccountId(VkAudioTrack track) =>
        IsYandexTrack(track) ? _settings.YandexUserId : _settings.VkUserId;

    private void ReportFavoriteAuthRequired(VkAudioTrack track)
    {
        ErrorText = IsYandexTrack(track)
            ? "Войдите в Яндекс Музыку, чтобы менять любимые треки."
            : "Войдите в VK, чтобы менять любимые треки.";
        StatusText = string.Empty;
    }

    private async Task AddTrackAsync(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        if (!CanWriteTrack(track))
        {
            ReportFavoriteAuthRequired(track);
            return;
        }

        var accountId = TrackAccountId(track);
        if (!_favoriteTogglesInFlight.Add(track.Key))
        {
            return;
        }

        try
        {
            await _favoriteGate.WaitAsync().ConfigureAwait(true);
            try
            {
                if (!CanWriteTrack(track) || TrackAccountId(track) != accountId)
                {
                    return;
                }

                ErrorText = string.Empty;
                StatusText = "Добавляю трек…";
                if (IsYandexTrack(track))
                {
                    if (!await _yandexService!.LikeAsync(track).ConfigureAwait(true))
                    {
                        ErrorText = "Яндекс Музыка не приняла трек в любимые.";
                        StatusText = string.Empty;
                        return;
                    }
                }
                else
                {
                    await _service.AddAsync(track);
                }

                if (!CanWriteTrack(track) || TrackAccountId(track) != accountId)
                {
                    ReportFavoriteAuthRequired(track);
                    return;
                }

                ForgetRecentUnfavorite(track.Key);
                RememberRecentFavorite(track, true);
                var trackIsYandex = IsYandexTrack(track);
                var snapshot = trackIsYandex ? _yandexFavoritesSnapshot : _vkFavoritesSnapshot;
                if (snapshot.All(item =>
                        !string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    snapshot.Insert(0, track);
                }

                if (trackIsYandex == IsYandexService)
                {
                    _favoritesSeen.Add(track.Key);
                    if (Favorites.All(item =>
                            !string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase)))
                    {
                        Favorites.Insert(0, track);
                        if (trackIsYandex)
                        {
                            _yandexFavoritesTotal++;
                        }
                        else
                        {
                            _vkFavoritesTotal++;
                        }

                        AddToFavoritesCache(track);
                        SyncTrackRows();
                        NotifyFavoritesChanged();
                        NotifyHomeCounts();
                        RefreshSearchRowsAfterFavoriteChange();
                    }
                }

                StatusText = $"«{track.DisplayArtist} — {track.DisplayTitle}» добавлен.";
                Player.NotifyFavoritesChanged();
                var sourceService = trackIsYandex ? "yandex" : "vk";
                _ = MirrorTrackAddAsync(track, "favorites:" + sourceService);
            }
            finally
            {
                _favoriteGate.Release();
            }
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Нажмите «Авторизоваться» и войдите заново."
                : "Сессия VK истекла. Войдите заново.");
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось добавить трек: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            _favoriteTogglesInFlight.Remove(track.Key);
        }
    }

    private async Task RemoveTrackAsync(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        if (!CanWriteTrack(track))
        {
            ReportFavoriteAuthRequired(track);
            return;
        }

        var accountId = TrackAccountId(track);
        if (!_favoriteTogglesInFlight.Add(track.Key))
        {
            return;
        }

        try
        {
            await _favoriteGate.WaitAsync().ConfigureAwait(true);
            try
            {
                if (!CanWriteTrack(track) || TrackAccountId(track) != accountId)
                {
                    return;
                }

                ErrorText = string.Empty;
                StatusText = "Удаляю трек…";
                if (IsYandexTrack(track))
                {
                    if (!await _yandexService!.UnlikeAsync(track).ConfigureAwait(true))
                    {
                        ErrorText = "Яндекс Музыка не сняла отметку «Мне нравится».";
                        StatusText = string.Empty;
                        return;
                    }
                }
                else
                {
                    await _service.DeleteAsync(track);
                }

                if (!CanWriteTrack(track) || TrackAccountId(track) != accountId)
                {
                    ReportFavoriteAuthRequired(track);
                    return;
                }

                ForgetRecentFavorite(track.Key);
                RememberRecentUnfavorite(track.Key);
                _vkFavoritesSnapshot.RemoveAll(item =>
                    string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase));
                _yandexFavoritesSnapshot.RemoveAll(item =>
                    string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase));

                if (IsYandexTrack(track) == IsYandexService)
                {
                    var favorite = Favorites.FirstOrDefault(item =>
                        string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase));
                    if (favorite is not null)
                    {
                        Favorites.Remove(favorite);
                        if (IsYandexTrack(track))
                        {
                            _yandexFavoritesTotal = Math.Max(0, _yandexFavoritesTotal - 1);
                        }
                        else
                        {
                            _vkFavoritesTotal = Math.Max(0, _vkFavoritesTotal - 1);
                        }

                        NotifyHomeCounts();
                    }

                    _favoritesOffset = Math.Max(0, _favoritesOffset - 1);
                    RemoveFromFavoritesCache(track.Key);
                    RemoveFromProtectedCacheKeys(track);
                    SyncTrackRows();
                    RefreshSearchRowsAfterFavoriteChange();

                    var mixItem = MixTracks.FirstOrDefault(item =>
                        string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase));
                    if (mixItem is not null)
                    {
                        MixTracks.Remove(mixItem);
                    }

                    NotifyFavoritesChanged();
                }
                StatusText = $"«{track.DisplayArtist} — {track.DisplayTitle}» удалён.";
                Player.NotifyFavoritesChanged();
            }
            finally
            {
                _favoriteGate.Release();
            }
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Нажмите «Авторизоваться» и войдите заново."
                : "Сессия VK истекла. Войдите заново.");
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось удалить трек: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            _favoriteTogglesInFlight.Remove(track.Key);
        }
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetTrackMixAsync(VkAudioTrack track)
    {
        if (IsYandexTrack(track) && _yandexService is not null)
        {
            var service = _yandexService;
            var station = track.Id > 0 ? $"track:{track.Id}" : "user:onyourwave";
            var results = await Task.WhenAll(
                    SafeWaveAsync(service, station, 30),
                    SafeWaveAsync(service, "mood:discovery", 15))
                .ConfigureAwait(true);
            var recent = SnapshotRecentlyPlayed();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var fresh = new List<VkAudioTrack>();
            var fallback = new List<VkAudioTrack>();
            foreach (var item in results.SelectMany(result => result))
            {
                if (item is null || item.Id <= 0)
                {
                    continue;
                }

                item.Service = "yandex";
                if (!seen.Add(item.Key))
                {
                    continue;
                }

                if (recent.Contains(item.Key)
                    || string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase))
                {
                    fallback.Add(item);
                }
                else
                {
                    fresh.Add(item);
                }
            }

            if (fresh.Count >= 8)
            {
                return fresh;
            }

            foreach (var item in fallback)
            {
                if (fresh.Count >= 30)
                {
                    break;
                }

                if (fresh.All(existing => !string.Equals(existing.Key, item.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    fresh.Add(item);
                }
            }

            return fresh;
        }

        return !IsYandexTrack(track)
            ? await _service.GetRecommendationsAsync(
                _settings.VkUserId,
                50,
                0,
                targetAudio: track.Key).ConfigureAwait(true)
            : Array.Empty<VkAudioTrack>();
    }

    public async Task<VkAudioTrack> EnsurePlayableAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken = default,
        IProgress<string>? progress = null)
    {
        if (track.IsLocalDownload)
        {
            if (VkMusicService.GetCachedPlaybackFile(track) is not null)
            {
                return track;
            }

            // Файл удалён/вычищен — больше не считаем трек локальным.
            track.IsLocalDownload = false;
        }

        if (!IsYandexTrack(track))
        {
            var censoredInitially = IsCensoredTrack(track);
            if (censoredInitially
                && await TryUncensoredAsync(
                        track,
                        track.Key,
                        progress: progress,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(true))
            {
                return track;
            }

            // VK-треки из поиска иногда приходят без прямой ссылки.
            // Получаем её заранее, чтобы плеер стартовал без полной загрузки.
            if (string.IsNullOrWhiteSpace(track.Url))
            {
                try
                {
                    await _service.EnsurePlayableAsync(track, cancellationToken).ConfigureAwait(true);
                }
                catch (Exception)
                {
                    // Если ссылку получить не удалось, ниже сработает кэш.
                }
            }

            // audio.getById мог впервые вернуть метку 18+ — учитываем её сразу.
            if (!censoredInitially
                && IsCensoredTrack(track)
                && await TryUncensoredAsync(
                        track,
                        track.Key,
                        progress: progress,
                        cancellationToken: cancellationToken)
                    .ConfigureAwait(true))
            {
                return track;
            }

            return track;
        }

        if (_yandexService is null)
        {
            return track;
        }

        // Чистый кэш играем сразу — без сети и без ожидания базы.
        if (VkMusicService.HasCleanCachedPlayback(track))
        {
            track.ExternalId = VkMusicService.VkCleanExternalId;
            return track;
        }

        // База FkCensor нужна для готовой аудио-замены и поиска VK-версии.
        // Обычно она уже грузится в фоне после входа; коротко ждём, чтобы
        // успеть подставить файл без цензуры, но не задерживаем старт трека.
        try
        {
            await CensorBypassService.EnsureLoadedAsync(cancellationToken)
                .WaitAsync(TimeSpan.FromMilliseconds(1200), cancellationToken)
                .ConfigureAwait(true);
        }
        catch (TimeoutException)
        {
            // База догрузится в фоне; пока работает обычный путь через VK/Яндекс.
        }

        var knownCensored = track.IsCensored
                             || File.Exists(CensoredMarkPath(track))
                             || (IsYandexTrack(track)
                                 && CensorBypassService.IsCensored(track.Id));
        var censored = knownCensored || track.IsAdult;
        if (knownCensored)
        {
            // Важно для кэша: он должен знать, что файл может быть цензурным.
            // Метка 18+ сама по себе кэш не портит — она лишь запускает поиск.
            track.IsCensored = true;
        }

        // 1. Готовая аудио-замена из базы FkCensorData. Она точнее VK-поиска:
        //    совпадают длительность, мастеринг и синхронизация с текстом.
        var fkcAudioUrl = !HasRecentFkCensorAudioMiss(track)
            ? CensorBypassService.GetReplacementAudioUrl(track.Id)
            : null;
        if (!string.IsNullOrWhiteSpace(fkcAudioUrl))
        {
            track.Url = fkcAudioUrl;
            track.ExternalId = VkMusicService.FkCensorCleanExternalId;
            track.IsCensored = true;
            progress?.Report("Загружаю трек…");
            return track;
        }

        // Для зацензуренного трека всегда заново ищем чистую версию в VK:
        // старый Url мог быть получен до включения обхода цензуры.
        if (IsAuthorized
            && censored
            && !string.IsNullOrWhiteSpace(track.ExternalId)
            && !string.IsNullOrWhiteSpace(track.Url)
            && VkMusicService.IsVkCleanExternalId(track.ExternalId))
        {
            // Ссылка уже получена от чистой VK-версии — повторный поиск не нужен.
            return track;
        }

        if (censored
            && await TryUncensoredAsync(
                    track,
                    track.Key,
                    progress: progress,
                    cancellationToken: cancellationToken)
                .ConfigureAwait(true))
        {
            return track;
        }

        if (string.IsNullOrWhiteSpace(track.Url))
        {
            var url = await _yandexService.ResolveStreamUrlAsync(track, cancellationToken).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(url))
            {
                track.Url = url;
            }
        }

        return track;
    }

    private async Task<bool> TryUncensoredAsync(
        VkAudioTrack track,
        string? excludeKey = null,
        IProgress<string>? progress = null,
        bool force = false,
        CancellationToken cancellationToken = default)
    {
        if (!string.IsNullOrWhiteSpace(track.Url)
            && VkMusicService.IsCleanExternalId(track.ExternalId))
        {
            return true;
        }

        if (VkMusicService.HasCleanCachedPlayback(track))
        {
            track.ExternalId = VkMusicService.VkCleanExternalId;
            return true;
        }

        // Ручной поиск («Найти без цензуры») тоже сначала проверяет готовый
        // аудиофайл FkCensorData, а уже потом ищет альтернативу в VK.
        // Карта FkCensorData привязана к ID Яндекс Музыки, не к VK.
        var fkcAudioUrl = IsYandexTrack(track)
                          && (force || !HasRecentFkCensorAudioMiss(track))
            ? CensorBypassService.GetReplacementAudioUrl(track.Id)
            : null;
        if (!string.IsNullOrWhiteSpace(fkcAudioUrl))
        {
            InvalidatePlaybackCache(track);
            track.Url = fkcAudioUrl;
            track.ExternalId = VkMusicService.FkCensorCleanExternalId;
            track.IsCensored = true;
            return true;
        }

        // Недавно искали и не нашли — не тормозим старт повторным запросом.
        if (!force && HasRecentVkMiss(track))
        {
            return false;
        }

        if (!IsAuthorized)
        {
            // Без авторизации VK поиск заведомо не сработает — не тратим время.
            return false;
        }

        progress?.Report("Загружаю трек…");
        var result = await FindVkReplacementAsync(
                track,
                excludeKey,
                force ? TimeSpan.FromSeconds(10) : TimeSpan.FromSeconds(3),
                cancellationToken)
            .ConfigureAwait(true);
        if (result.Track is { } vkTrack)
        {
            try
            {
                vkTrack = await _service
                    .EnsurePlayableAsync(vkTrack, cancellationToken)
                    .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken)
                    .ConfigureAwait(true);
                if (!string.IsNullOrWhiteSpace(vkTrack.Url))
                {
                    ClearVkMiss(track);
                    InvalidatePlaybackCache(track);
                    track.Url = vkTrack.Url;
                    track.ExternalId = VkMusicService.VkCleanExternalId;
                    return true;
                }
            }
            catch (Exception)
            {
                // VK unavailable: play the original track.
            }
        }

        // «Не найдено» кэшируем только если поиск реально завершился и
        // ни один кандидат не подошёл. Таймаут/сеть/недоступный URL не
        // должны блокировать повторные попытки.
        if (result.Completed && result.Track is null)
        {
            MarkVkMiss(track);
        }

        return false;
    }

    private bool HasRecentVkMiss(VkAudioTrack track)
    {
        lock (_vkMissUntil)
        {
            return _vkMissUntil.TryGetValue(track.Key, out var until)
                   && DateTime.UtcNow < until;
        }
    }

    private void MarkVkMiss(VkAudioTrack track)
    {
        lock (_vkMissUntil)
        {
            var now = DateTime.UtcNow;
            if (_vkMissUntil.Count > 500)
            {
                foreach (var key in _vkMissUntil
                             .Where(pair => pair.Value <= now)
                             .Select(pair => pair.Key)
                             .ToList())
                {
                    _vkMissUntil.Remove(key);
                }
            }

            _vkMissUntil[track.Key] = now.AddMinutes(5);
        }
    }

    private void ClearVkMiss(VkAudioTrack track)
    {
        lock (_vkMissUntil)
        {
            _vkMissUntil.Remove(track.Key);
        }
    }

    private bool HasRecentFkCensorAudioMiss(VkAudioTrack track)
    {
        lock (_fkcAudioMissUntil)
        {
            return _fkcAudioMissUntil.TryGetValue(track.Key, out var until)
                   && DateTime.UtcNow < until;
        }
    }

    /// <summary>
    /// Файл FkCensorData не скачался (GitHub недоступен, битый файл и т.п.):
    /// на несколько минут переключаем трек на резервный путь — VK-поиск,
    /// затем оригинал из Яндекса.
    /// </summary>
    internal void MarkFkCensorAudioFailed(VkAudioTrack track)
    {
        lock (_fkcAudioMissUntil)
        {
            var now = DateTime.UtcNow;
            if (_fkcAudioMissUntil.Count > 500)
            {
                foreach (var key in _fkcAudioMissUntil
                             .Where(pair => pair.Value <= now)
                             .Select(pair => pair.Key)
                             .ToList())
                {
                    _fkcAudioMissUntil.Remove(key);
                }
            }

            _fkcAudioMissUntil[track.Key] = now.AddMinutes(5);
        }
    }

    private static void InvalidatePlaybackCache(VkAudioTrack track)
    {
        var directory = Path.Combine(AppPaths.DataDir, "cache", "music");
        var stems = new[] { track.Key, $"{track.OwnerId}_{track.Id}" }
            .Where(stem => !string.IsNullOrWhiteSpace(stem))
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var stem in stems)
        {
            foreach (var extension in new[] { ".mp3", ".aac", ".m4a" })
            {
                var path = Path.Combine(directory, stem + extension);
                if (!File.Exists(path) || VkMusicService.IsCleanCacheFile(path))
                {
                    continue;
                }

                try
                {
                    File.Delete(path + ".clean");
                    File.Delete(path);
                }
                catch (Exception)
                {
                    // Файл занят — плеер сам удалит его при следующем запуске.
                }
            }
        }
    }

    private static string CensoredMarkPath(VkAudioTrack track) =>
        Path.Combine(AppPaths.DataDir, "cache", "music", track.Key + ".censored");

    private static bool IsCensoredTrack(VkAudioTrack track) =>
        track.IsCensored || track.IsAdult || File.Exists(CensoredMarkPath(track));

    private static void WriteCensoredMark(VkAudioTrack track)
    {
        try
        {
            var path = CensoredMarkPath(track);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, DateTime.UtcNow.ToString("O"));
        }
        catch (Exception)
        {
            // Метка необязательна.
        }
    }

    private async Task FindUncensoredAsync(VkAudioTrack? track)
    {
        if (track is null || _uncensoredSearchBusy)
        {
            return;
        }

        _uncensoredSearchBusy = true;
        StatusText = "Загружаю трек…";
        var progress = new Progress<string>(text => StatusText = text);
        try
        {
            var found = await TryUncensoredAsync(
                track,
                track.Key,
                progress: progress,
                force: true).ConfigureAwait(true);
            if (!found)
            {
                StatusText = string.Empty;
                return;
            }

            track.IsCensored = true;
            WriteCensoredMark(track);
            StatusText = string.Empty;
            if (Player.Current is { } current
                && string.Equals(current.Key, track.Key, StringComparison.OrdinalIgnoreCase))
            {
                if (!ReferenceEquals(current, track))
                {
                    // Тот же трек мог быть открыт из другого списка —
                    // переносим найденную ссылку на экземпляр в очереди.
                    InvalidatePlaybackCache(current);
                    current.Url = track.Url;
                    current.ExternalId = track.ExternalId;
                    current.IsCensored = true;
                }

                Player.PlayQueueItemCommand.Execute(current);
            }
        }
        catch (Exception)
        {
            StatusText = "Не удалось загрузить трек.";
        }
        finally
        {
            _uncensoredSearchBusy = false;
        }
    }

    private async Task<VkReplacement> FindVkReplacementAsync(
        VkAudioTrack track,
        string? excludeKey = null,
        TimeSpan? budget = null,
        CancellationToken cancellationToken = default)
    {
        var searchTitle = CanonicalTitle(
            Regex.Replace(
                    track.DisplayTitle ?? string.Empty,
                    @"[\(\[]\s*(censored|clean version|tv version|bleep|family friendly)\s*[\)\]]",
                    string.Empty,
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                .Trim());
        var baseQuery = $"{track.DisplayArtist} {searchTitle}".Trim();
        var wantedTitle = NormalizeMatch(searchTitle);
        var wantedArtists = CollectArtists(track);
        if (baseQuery.Length < 3 || wantedTitle.Length < 2)
        {
            return new VkReplacement(null, true);
        }

        var completed = false;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var candidates = new List<VkAudioTrack>();

        async Task LoadAsync(string query, int count)
        {
            IReadOnlyList<VkAudioTrack> found;
            using var searchCts = budget.HasValue
                ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
                : null;
            if (searchCts is not null && budget is { } timeout)
            {
                searchCts.CancelAfter(timeout);
            }

            try
            {
                var search = _service.SearchAsync(
                    query,
                    count,
                    0,
                    searchCts?.Token ?? cancellationToken);
                found = budget is { } waitLimit
                    ? await search.WaitAsync(waitLimit, cancellationToken).ConfigureAwait(true)
                    : await search.ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return;
            }

            completed = true;
            foreach (var item in found)
            {
                if (!string.IsNullOrWhiteSpace(excludeKey)
                    && string.Equals(item.Key, excludeKey, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (seen.Add(item.Key))
                {
                    candidates.Add(item);
                }
            }
        }

        await LoadAsync(baseQuery, 30).ConfigureAwait(true);
        var best = PickReplacement(candidates, wantedTitle, wantedArtists, track.Duration);
        if (best is null && completed)
        {
            // Иногда VK плохо ищет строку с запятыми/амперсандами —
            // пробуем короткий запрос по главному исполнителю.
            var primaryArtist = wantedArtists.Count > 0
                ? wantedArtists[0]
                : track.DisplayArtist.Split(',')[0].Trim();
            var fallbackQuery = $"{primaryArtist} {searchTitle}".Trim();
            if (!string.Equals(fallbackQuery, baseQuery, StringComparison.OrdinalIgnoreCase))
            {
                await LoadAsync(fallbackQuery, 50).ConfigureAwait(true);
                best = PickReplacement(candidates, wantedTitle, wantedArtists, track.Duration);
            }
        }

        if (best is not null)
        {
            // Любая подходящая версия лучше цензурного оригинала. Официальные
            // релизы тоже принимаем: VK часто отдаёт именно их как чистые.
            best.ExternalId = VkMusicService.VkCleanExternalId;
        }

        return new VkReplacement(best, completed);
    }

    private readonly record struct VkReplacement(VkAudioTrack? Track, bool Completed);

    private static VkAudioTrack? PickReplacement(
        IEnumerable<VkAudioTrack> candidates,
        string wantedTitle,
        IReadOnlyList<string> wantedArtists,
        int duration)
    {
        VkAudioTrack? best = null;
        var bestScore = int.MinValue;
        foreach (var candidate in candidates)
        {
            if (candidate.IsCensored)
            {
                continue;
            }

            var title = NormalizeMatch(CanonicalTitle(candidate.DisplayTitle));
            if (title.Length == 0)
            {
                continue;
            }

            var titleScore = TitleMatchScore(title, wantedTitle);
            if (titleScore == 0)
            {
                continue;
            }

            // Для синхронизации текста длительность VK-версии должна
            // совпадать с оригиналом. Точное совпадение приоритетно,
            // допуск 2–3 секунды — запасной вариант из-за округления.
            // Если длительность неизвестна, не отбрасываем кандидата —
            // решают название и исполнитель.
            if (duration > 0 && candidate.Duration > 0
                && Math.Abs(candidate.Duration - duration) > 3)
            {
                continue;
            }

            if (LooksLikeOtherArrangement(candidate.DisplayTitle, candidate.Album?.Title))
            {
                // Это другая аранжировка — тексты и караоке разъедутся.
                continue;
            }

            var artistScore = ArtistMatchScore(wantedArtists, candidate);
            if (artistScore < 40 || titleScore < 50)
            {
                // Слишком слабое совпадение — риск подменить другим треком.
                continue;
            }

            var score = titleScore + artistScore;

            if (!IsOfficialVkRelease(candidate))
            {
                // Неофициальная загрузка чуть предпочтительнее, но не должна
                // перекрывать точное совпадение названия/исполнителя.
                score += 20;
            }

            if (!string.IsNullOrWhiteSpace(candidate.Url))
            {
                score += 10;
            }

            if (duration > 0 && candidate.Duration > 0)
            {
                score += Math.Abs(candidate.Duration - duration) switch
                {
                    0 => 45,
                    1 => 35,
                    2 => 20,
                    _ => 10,
                };
            }

            if (score < 80)
            {
                continue;
            }

            if (score > bestScore)
            {
                bestScore = score;
                best = candidate;
            }
        }

        return best;
    }

    private static bool IsOfficialVkRelease(VkAudioTrack track) =>
        track.MainArtists is { Count: > 0 };

    private static List<string> CollectArtists(VkAudioTrack track)
    {
        var result = new List<string>();
        void AddAll(string? value)
        {
            foreach (var name in SplitArtists(value))
            {
                if (!result.Contains(name, StringComparer.Ordinal))
                {
                    result.Add(name);
                }
            }
        }

        AddAll(track.DisplayArtist);
        if (track.MainArtists is { Count: > 0 })
        {
            foreach (var artist in track.MainArtists)
            {
                AddAll(artist.Name);
            }
        }

        return result;
    }

    private static IEnumerable<string> SplitArtists(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            yield break;
        }

        var parts = Regex.Split(
            value,
            @"\s*(?:,|&|;|/|(?<!\p{L})featuring(?!\p{L})|(?<!\p{L})feat\.?(?!\p{L})|(?<!\p{L})ft\.?(?!\p{L})|при\s+уч(?:астии)?\.?|\s[xх×]\s)\s*",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        foreach (var part in parts)
        {
            var normalized = NormalizeMatch(part);
            if (normalized.Length == 0
                || normalized is "unknown" or "unknownartist" or "неизвестный"
                    or "неизвестныйисполнитель" or "variousartists")
            {
                continue;
            }

            yield return normalized;
        }
    }

    private static int ArtistMatchScore(
        IReadOnlyList<string> wantedArtists,
        VkAudioTrack candidate)
    {
        if (wantedArtists.Count == 0)
        {
            // У оригинала нет исполнителя — полагаемся на название и длительность.
            return 20;
        }

        var candidateArtists = CollectArtists(candidate);
        if (candidateArtists.Count == 0)
        {
            return 0;
        }

        var common = wantedArtists.Count(candidateArtists.Contains);
        if (common == 0)
        {
            // Одна строка может быть записана слитно: "10AGE & Ramil'" и т.п.
            var wantedJoined = string.Concat(wantedArtists);
            var candidateJoined = string.Concat(candidateArtists);
            return candidateJoined.Contains(wantedJoined, StringComparison.Ordinal)
                   || wantedJoined.Contains(candidateJoined, StringComparison.Ordinal)
                ? 15
                : 0;
        }

        // Главный исполнитель кандидата должен быть одним из нужных.
        // Иначе «Чужой feat. 10AGE» с тем же названием прошёл бы как замена.
        var candidatePrimaryPresent = wantedArtists.Contains(candidateArtists[0]);
        var candidateSubset = candidateArtists.All(wantedArtists.Contains);
        if (!candidatePrimaryPresent && !candidateSubset && common < 2)
        {
            return 0;
        }

        var score = 25 + common * 15;
        if (candidatePrimaryPresent)
        {
            score += 10;
        }

        if (common == wantedArtists.Count)
        {
            score += 15;
        }

        return score;
    }

    private static string CanonicalTitle(string? value)
    {
        var text = (value ?? string.Empty).Trim();
        text = Regex.Replace(
            text,
            @"\s*[\(\[]\s*(feat\.?|ft\.?|featuring|с уч\.?|при\s+уч\.?)[^)\]]*[\)\]]",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Regex.Replace(
            text,
            @"\s*[\(\[]\s*(remaster(ed)?|official[^)\]]*|audio|video|lyrics?|single|clean[^)\]]*|censored|explicit|deluxe|bonus|radio edit|version)\s*[\)\]]",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        text = Regex.Replace(
            text,
            @"\s+[-–—]\s+(single|remaster(ed)?|official[^)\]]*|audio|video|lyrics?|radio edit|deluxe|bonus|version)\s*$",
            string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return text.Trim();
    }

    private static bool LooksLikeOtherArrangement(string? title, string? album)
    {
        var text = ((title ?? string.Empty) + " " + (album ?? string.Empty)).ToLowerInvariant();
        if (Regex.IsMatch(
                text,
                @"(\(|\[|\s[-–—]\s)(cover|remix|instrumental|karaoke|nightcore|slowed|reverb|speed ?up|sped up|acoustic|unplugged|demo|a cappella|8d|orchestral|extended|radio edit)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            return true;
        }

        if (Regex.IsMatch(
                text,
                @"\b(cover version|cover by|remix(ed)?|instrumental|karaoke|nightcore|slowed|reverb|speed up|sped up|acoustic version|unplugged|demo version|a cappella|8d audio|orchestral version|extended mix|radio edit)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        {
            return true;
        }

        return text.Contains("(live", StringComparison.Ordinal)
               || text.Contains("- live", StringComparison.Ordinal)
               || text.Contains(" live version", StringComparison.Ordinal);
    }

    private static int TitleMatchScore(string candidateTitle, string wantedTitle)
    {
        if (string.Equals(candidateTitle, wantedTitle, StringComparison.Ordinal))
        {
            return 100;
        }

        var shorter = Math.Min(candidateTitle.Length, wantedTitle.Length);
        if (shorter >= 3
            && (candidateTitle.Contains(wantedTitle, StringComparison.Ordinal)
                || wantedTitle.Contains(candidateTitle, StringComparison.Ordinal)))
        {
            return 75;
        }

        if (shorter >= 5)
        {
            var allowed = Math.Max(1, Math.Max(candidateTitle.Length, wantedTitle.Length) / 10);
            if (LevenshteinDistance(candidateTitle, wantedTitle) <= allowed)
            {
                return 50;
            }
        }

        return 0;
    }

    private static int LevenshteinDistance(string left, string right)
    {
        if (left.Length == 0)
        {
            return right.Length;
        }

        if (right.Length == 0)
        {
            return left.Length;
        }

        var previous = new int[right.Length + 1];
        var current = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= left.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[right.Length];
    }

    private static string NormalizeMatch(string? value) =>
        new string((value ?? string.Empty)
            .ToLowerInvariant()
            .Where(char.IsLetterOrDigit)
            .ToArray());

}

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
    private async Task LoadTop100Async()
    {
        if (_top100Loading || !IsYandexService || _yandexService is null)
        {
            return;
        }

        if (_top100Loaded && _top100GenresLoaded && _top100AlbumsLoaded)
        {
            return;
        }

        var generation = _serviceGeneration;
        var service = _yandexService;
        _top100Loading = true;
        OnPropertyChanged(nameof(IsTop100Loading));
        OnPropertyChanged(nameof(ShowTop100Empty));
        try
        {
            var mainTask = _top100Loaded
                ? Task.FromResult<IReadOnlyList<VkAudioTrack>>(_mainTop100Tracks)
                : service.GetChartAsync();
            var genresTask = LoadTopGenresAsync(service, generation);

            try
            {
                var tracks = await mainTask.ConfigureAwait(false);
                await RunOnUiThreadAsync(() =>
                {
                    if (generation != _serviceGeneration)
                    {
                        return;
                    }

                    if (tracks.Count > 0)
                    {
                        _mainTop100Tracks = tracks.ToList();
                    }

                    if (TopAlbums.Count == 0 && _mainTop100Tracks.Count > 0)
                    {
                        // Быстрый альбомный топ из главного чарта: карточки
                        // появляются сразу, жанровые чарты дополнят список позже.
                        var quickAlbums = BuildAlbumsFromTracks(_mainTop100Tracks);
                        if (quickAlbums.Count >= 10)
                        {
                            Replace(TopAlbums, quickAlbums);
                            _top100AlbumsLoaded = true;
                            _topAlbumsTitle = $"Топ-100 альбомов {DateTime.Now.Year}";
                            _topAlbumsSubtitle = "Альбомы из главных чартов Яндекс Музыки";
                            if (_top100AlbumsView)
                            {
                                SetTop100Header(_topAlbumsTitle, _topAlbumsSubtitle);
                            }

                            OnPropertyChanged(nameof(ShowTopAlbumsEmpty));
                        }
                    }

                    _top100Loaded = tracks.Count > 0 || _mainTop100Tracks.Count > 0;
                    if (_selectedTopGenre is null && !_top100AlbumsView)
                    {
                        Replace(Top100, _mainTop100Tracks);
                        Player.SyncCurrentFlags(Top100);
                        SetTop100Header(
                            $"Топ-100 треков {DateTime.Now.Year}",
                            "Самые прослушиваемые треки года в Яндекс Музыке");
                    }

                    OnPropertyChanged(nameof(ShowTop100Empty));
                    if (_mainTop100Tracks.Count == 0)
                    {
                        _journal.Warn("Топ-100: Яндекс вернул пустой чарт.");
                        StatusText = "Чарт временно недоступен. Нажмите «Топ-100» ещё раз.";
                    }
                });
            }
            catch (Exception ex)
            {
                _journal.Warn("Топ-100: " + ex.Message);
                await RunOnUiThreadAsync(() =>
                {
                    if (generation != _serviceGeneration)
                    {
                        return;
                    }

                    _top100Loaded = false;
                    OnPropertyChanged(nameof(ShowTop100Empty));
                    StatusText = "Чарт временно недоступен. Нажмите «Топ-100» ещё раз.";
                });
            }

            await genresTask.ConfigureAwait(false);
            if (!_top100AlbumsLoaded)
            {
                // Если жанровые чарты недоступны, показываем официальный
                // альбомный чарт Яндекса как запасной вариант.
                await LoadTopAlbumsAsync(service, generation).ConfigureAwait(false);
            }
        }
        finally
        {
            await RunOnUiThreadAsync(() =>
            {
                _top100Loading = false;
                OnPropertyChanged(nameof(IsTop100Loading));
                OnPropertyChanged(nameof(ShowTop100Empty));
                OnPropertyChanged(nameof(ShowTopAlbumsEmpty));
            });
        }
    }

    private async Task LoadTopGenresAsync(YandexMusicService service, int generation)
    {
        if (_top100GenresLoaded)
        {
            return;
        }

        var year = DateTime.Now.Year;
        var definitions = new (string Key, string Genre, string Query)[]
        {
            ("pop", "Поп", $"100 поп-треков {year}"),
            ("rap", "Рэп", $"100 рэп-треков {year}"),
            ("rock", "Рок", $"100 рок-треков {year}"),
            ("indie", "Инди", $"100 инди-треков {year}"),
            ("electronic", "Электроника", $"100 электронных-треков {year}"),
            ("dance", "Танцевальная", $"100 танцевальных-треков {year}"),
            ("metal", "Метал", $"100 метал-треков {year}"),
        };

        var pending = new List<(int Index, Task<MusicChartCard?> Task)>();
        var loadedCards = new List<MusicChartCard>();
        for (var i = 0; i < definitions.Length; i++)
        {
            var index = i;
            var definition = definitions[i];
            pending.Add((index, FindTopGenreCardAsync(service, definition.Key, definition.Genre, definition.Query)));
        }

        while (pending.Count > 0)
        {
            var completed = await Task.WhenAny(pending.Select(item => item.Task)).ConfigureAwait(false);
            var item = pending.First(entry => ReferenceEquals(entry.Task, completed));
            pending.Remove(item);
            var card = await completed.ConfigureAwait(false);
            if (card is null)
            {
                continue;
            }

            await RunOnUiThreadAsync(() =>
            {
                if (generation != _serviceGeneration)
                {
                    return;
                }

                var existing = TopGenres.FirstOrDefault(genre => genre.Key == card.Key);
                if (existing is not null)
                {
                    return;
                }

                var insertAt = 0;
                while (insertAt < TopGenres.Count && TopGenres[insertAt].Order < item.Index)
                {
                    insertAt++;
                }

                card.Order = item.Index;
                TopGenres.Insert(insertAt, card);
                loadedCards.Add(card);
            });
        }

        _top100GenresLoaded = loadedCards.Count > 0;
        if (loadedCards.Count > 0)
        {
            await LoadAlbumsFromGenresAsync(service, loadedCards, generation);
        }
    }

    private static List<VkAudioAlbum> BuildAlbumsFromTracks(
        IEnumerable<VkAudioTrack> tracks,
        int limit = 100)
    {
        var albums = new List<VkAudioAlbum>();
        var seen = new HashSet<long>();
        foreach (var track in tracks)
        {
            if (track.Album is not { Id: > 0 } album || !seen.Add(album.Id))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(album.Artist))
            {
                album.Artist = track.Artist;
            }

            albums.Add(album);
            if (albums.Count >= limit)
            {
                break;
            }
        }

        return albums;
    }

    private async Task LoadAlbumsFromGenresAsync(
        YandexMusicService service,
        IReadOnlyList<MusicChartCard> cards,
        int generation)
    {
        var tasks = new List<Task<IReadOnlyList<VkAudioTrack>>>();
        foreach (var card in cards)
        {
            if (card.Tracks.Count > 0)
            {
                tasks.Add(Task.FromResult(card.Tracks));
                continue;
            }

            var playlist = card.Playlist;
            tasks.Add(playlist is null
                ? Task.FromResult<IReadOnlyList<VkAudioTrack>>(Array.Empty<VkAudioTrack>())
                : LoadPlaylistTracksSafeAsync(service, playlist));
        }

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var albums = BuildAlbumsFromTracks(results.SelectMany(tracks => tracks));

        if (albums.Count < 10)
        {
            return;
        }

        await RunOnUiThreadAsync(() =>
        {
            if (generation != _serviceGeneration)
            {
                return;
            }

            for (var i = 0; i < results.Length && i < cards.Count; i++)
            {
                cards[i].Tracks = results[i];
            }

            Replace(TopAlbums, albums);
            _top100AlbumsLoaded = true;
            _topAlbumsTitle = $"Топ-100 альбомов {DateTime.Now.Year}";
            _topAlbumsSubtitle = "Альбомы из главных чартов Яндекс Музыки";
            if (_top100AlbumsView)
            {
                SetTop100Header(_topAlbumsTitle, _topAlbumsSubtitle);
            }

            OnPropertyChanged(nameof(ShowTopAlbumsEmpty));
        });
    }

    private static async Task<IReadOnlyList<VkAudioTrack>> LoadPlaylistTracksSafeAsync(
        YandexMusicService service,
        VkPlaylist playlist)
    {
        try
        {
            return await service.GetPlaylistTracksAsync(playlist).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return Array.Empty<VkAudioTrack>();
        }
    }

    private static async Task<MusicChartCard?> FindTopGenreCardAsync(
        YandexMusicService service,
        string key,
        string genre,
        string query)
    {
        try
        {
            var playlists = await service.SearchPlaylistsAsync(query, 8).ConfigureAwait(false);
            var playlist = playlists.FirstOrDefault(item =>
                               item.Title.StartsWith("100", StringComparison.Ordinal)
                               && item.Count >= 50
                               && item.AuthorName.Contains("Яндекс", StringComparison.OrdinalIgnoreCase))
                           ?? playlists.FirstOrDefault(item =>
                               item.Title.StartsWith("100", StringComparison.Ordinal)
                               && item.Count >= 50)
                           ?? playlists.FirstOrDefault();
            if (playlist is null)
            {
                return null;
            }

            return new MusicChartCard(key, genre)
            {
                Title = playlist.Title,
                Subtitle = genre,
                CoverUrl = playlist.PhotoUrl,
                Playlist = playlist,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private async Task LoadTopAlbumsAsync(YandexMusicService service, int generation)
    {
        if (_top100AlbumsLoaded)
        {
            return;
        }

        try
        {
            var albums = await service.GetChartAlbumsAsync().ConfigureAwait(false);
            await RunOnUiThreadAsync(() =>
            {
                if (generation != _serviceGeneration)
                {
                    return;
                }

                Replace(TopAlbums, albums.Take(100));
                _top100AlbumsLoaded = TopAlbums.Count > 0;
            OnPropertyChanged(nameof(ShowTopAlbumsEmpty));
            });
        }
        catch (Exception ex)
        {
            _journal.Warn("Топ-100 альбомов: " + ex.Message);
        }
    }

    private async Task OpenTopGenreAsync(MusicChartCard? card)
    {
        if (card is null || !IsYandexService || _yandexService is null)
        {
            return;
        }

        foreach (var genre in TopGenres)
        {
            genre.IsSelected = ReferenceEquals(genre, card);
        }

        SetTop100Header(card.Title, card.Genre);
        _selectedTopGenre = card;
        OnPropertyChanged(nameof(IsTopGenreSelected));

        if (card.Tracks.Count > 0)
        {
            Replace(Top100, card.Tracks);
            Player.SyncCurrentFlags(Top100);
            OnPropertyChanged(nameof(ShowTop100Empty));
            return;
        }

        var service = _yandexService;
        var generation = _serviceGeneration;
        card.IsLoading = true;
        _top100GenreLoading = true;
        OnPropertyChanged(nameof(ShowTop100Empty));
        try
        {
            var playlist = card.Playlist;
            if (playlist is null)
            {
                playlist = (await FindTopGenreCardAsync(
                        service,
                        card.Key,
                        card.Genre,
                        $"100 {card.Genre.ToLowerInvariant()}-треков {DateTime.Now.Year}")
                    .ConfigureAwait(true))?.Playlist;
                card.Playlist = playlist;
            }

            var tracks = playlist is null
                ? Array.Empty<VkAudioTrack>()
                : await service.GetPlaylistTracksAsync(playlist).ConfigureAwait(true);
            card.Tracks = tracks;
            await RunOnUiThreadAsync(() =>
            {
                if (generation != _serviceGeneration || !ReferenceEquals(_selectedTopGenre, card))
                {
                    return;
                }

                Replace(Top100, tracks);
                Player.SyncCurrentFlags(Top100);
                OnPropertyChanged(nameof(ShowTop100Empty));
                if (tracks.Count == 0)
                {
                    StatusText = "Этот жанровый чарт пока недоступен.";
                }
            });
        }
        catch (Exception ex)
        {
            _journal.Warn("Топ-100 жанра: " + ex.Message);
            StatusText = "Не удалось загрузить жанровый чарт.";
        }
        finally
        {
            card.IsLoading = false;
            _top100GenreLoading = false;
            OnPropertyChanged(nameof(ShowTop100Empty));
        }
    }

    private void BackToMainTop100()
    {
        _selectedTopGenre = null;
        foreach (var genre in TopGenres)
        {
            genre.IsSelected = false;
        }

        SetTop100Header(
            $"Топ-100 треков {DateTime.Now.Year}",
            "Самые прослушиваемые треки года в Яндекс Музыке");
        Replace(Top100, _mainTop100Tracks);
        Player.SyncCurrentFlags(Top100);
        OnPropertyChanged(nameof(IsTopGenreSelected));
        OnPropertyChanged(nameof(ShowTop100Empty));
    }

    private void SetTop100Header(string title, string subtitle)
    {
        if (!string.Equals(_top100Title, title, StringComparison.Ordinal))
        {
            _top100Title = title;
            OnPropertyChanged(nameof(Top100Title));
        }

        if (!string.Equals(_top100Subtitle, subtitle, StringComparison.Ordinal))
        {
            _top100Subtitle = subtitle;
            OnPropertyChanged(nameof(Top100Subtitle));
        }
    }

    private void SetTop100AlbumsView(bool albums)
    {
        if (_top100AlbumsView == albums)
        {
            return;
        }

        _top100AlbumsView = albums;
        OnPropertyChanged(nameof(IsTop100AlbumsView));
        OnPropertyChanged(nameof(IsTop100TracksView));
        if (albums)
        {
            SetTop100Header(_topAlbumsTitle, _topAlbumsSubtitle);
            if (!_top100AlbumsLoaded)
            {
                _ = LoadTop100Async();
            }
        }
        else if (_selectedTopGenre is { } genre)
        {
            SetTop100Header(genre.Title, genre.Genre);
        }
        else
        {
            SetTop100Header(
                $"Топ-100 треков {DateTime.Now.Year}",
                "Самые прослушиваемые треки года в Яндекс Музыке");
        }
    }

    public bool ShowTopAlbumsEmpty => !_top100Loading && TopAlbums.Count == 0;
    public bool IsTop100Loading => _top100Loading;
    public bool IsTop100TracksView => !_top100AlbumsView;
    public bool IsTop100AlbumsView => _top100AlbumsView;
    public bool IsTopGenreSelected => _selectedTopGenre is not null;
    public string Top100Title => _top100Title;
    public string Top100Subtitle => _top100Subtitle;
    public bool ShowTop100Empty => !_top100Loading && !_top100GenreLoading && Top100.Count == 0;

    private static Task RunOnUiThreadAsync(Action action)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted)
        {
            return Task.CompletedTask;
        }

        if (dispatcher.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return dispatcher.InvokeAsync(action).Task;
    }

    private async Task<IReadOnlyList<VkAudioTrack>> LoadPlaylistPageAsync(VkPlaylist playlist)
    {
        if (IsYandexService && _yandexService is not null)
        {
            var all = await _yandexService.GetPlaylistTracksAsync(playlist).ConfigureAwait(true);
            _playlistOffset = all.Count;
            _playlistHasMore = false;
            foreach (var track in all)
            {
                _playlistSeen.Add(track.Key);
            }

            SetPlaylistPreviewFromTracks(playlist, all);
            return all;
        }

        var generation = ++_playlistGeneration;
        _playlistOffset = 0;
        _playlistSeen.Clear();
        _playlistHasMore = true;
        var page = await _service.GetPlaylistTracksAsync(playlist, 100, 0).ConfigureAwait(true);
        if (!IsAuthorized || generation != _playlistGeneration)
        {
            return Array.Empty<VkAudioTrack>();
        }

        foreach (var track in page)
        {
            _playlistSeen.Add(track.Key);
        }

        _playlistOffset = page.Count;
        _playlistHasMore = page.Count >= 100;
        SetPlaylistPreviewFromTracks(playlist, page);
        return page;
    }

    private async Task PopulatePlaylistPreviewsAsync()
    {
        if (_previewsLoading || (!IsHomeVisible && !IsPlaylistsVisible))
        {
            return;
        }

        _previewsLoading = true;
        var generation = _serviceGeneration;
        var yandex = IsYandexService;
        var changed = false;
        try
        {
            foreach (var playlist in _playlistsRaw
                         .Where(item => item.Count >= 4 && item.PreviewCoverUrls.Count < 4)
                         .Take(60)
                         .ToList())
            {
                if (generation != _serviceGeneration)
                {
                    break;
                }

                if (playlist.Count < 4)
                {
                    continue;
                }

                try
                {
                    IReadOnlyList<VkAudioTrack> tracks = yandex
                        && _yandexService is not null
                        ? await _yandexService.GetPlaylistTracksAsync(playlist).ConfigureAwait(true)
                        : await _service.GetPlaylistTracksAsync(playlist, 100, 0).ConfigureAwait(true);
                    if (generation != _serviceGeneration)
                    {
                        break;
                    }

                    changed |= SetPlaylistPreviewFromTracks(playlist, tracks, persist: false);
                }
                catch (Exception)
                {
                    // Один плейлист не должен ломать остальные превью.
                }

                await Task.Delay(80).ConfigureAwait(true);
            }
        }
        finally
        {
            if (changed)
            {
                // Один Save на всю пачку превью вместо записи settings.json на каждый плейлист.
                Save();
            }

            _previewsLoading = false;
        }
    }

    private bool SetPlaylistPreviewFromTracks(
        VkPlaylist playlist,
        IEnumerable<VkAudioTrack> tracks,
        bool persist = true)
    {
        var urls = tracks
            .Select(track => track.CardThumbUrl ?? track.ThumbUrl)
            .Where(url => !string.IsNullOrWhiteSpace(url))
            .Select(url => url!)
            .TakeLast(4)
            .ToList();
        if (urls.Count == 0)
        {
            return false;
        }

        playlist.SetPreviewCovers(urls);
        _settings.Extra["playlist_preview_" + playlist.OwnerId + "_" + playlist.Id] =
            JsonSerializer.SerializeToElement(playlist.PreviewCoverUrls.ToList());
        if (persist)
        {
            Save();
        }

        return true;
    }

    public async Task LoadMorePlaylistTracksAsync()
    {
        if (!IsAuthorized || _playlistLoading || !_playlistHasMore
            || SelectedPlaylist is not { } playlist)
        {
            return;
        }

        _playlistLoading = true;
        var generation = _playlistGeneration;
        try
        {
            var page = await _service
                .GetPlaylistTracksAsync(playlist, 100, _playlistOffset)
                .ConfigureAwait(true);
            if (!IsAuthorized
                || generation != _playlistGeneration
                || SelectedPlaylist?.Id != playlist.Id)
            {
                return;
            }

            if (page.Count == 0)
            {
                _playlistHasMore = false;
                return;
            }

            foreach (var track in page)
            {
                if (_playlistSeen.Add(track.Key))
                {
                    PlaylistTracks.Add(track);
                }
            }

            _playlistOffset += page.Count;
            _playlistHasMore = page.Count >= 100;

            Player.SyncCurrentFlags(PlaylistTracks);
            OnPropertyChanged(nameof(HasPlaylistTracks));
            OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
            OnPropertyChanged(nameof(PlaylistTracksEmptyText));
            StatusText = $"Треков в плейлисте: {PlaylistTracks.Count}.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось догрузить плейлист: " + ex.Message;
        }
        finally
        {
            _playlistLoading = false;
        }
    }

    private async Task RefreshCurrentAsync()
    {
        if (IsAudioPartyService)
        {
            return;
        }

        if (IsDownloadsService)
        {
            await LoadDownloadedTracksAsync();
            return;
        }

        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        if (IsYandexService)
        {
            await RefreshYandexAsync();
            _ = LoadYandexDiscoverAsync(force: true);
            if (_activeSection == "top100" && !_top100Loading)
            {
                _top100Loaded = false;
                await LoadTop100Async();
            }

            return;
        }

        if (!IsAuthorized || _refreshing)
        {
            return;
        }

        var refreshGeneration = _serviceGeneration;
        _refreshing = true;
        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Загружаю музыку из VK…";
        if (!_vkSnapshotReady)
        {
            IsLibraryLoading = true;
        }

        try
        {
            var userId = _settings.VkUserId;
            if (_vkUserCache is null || string.IsNullOrWhiteSpace(_vkUserCache.Photo200))
            {
                var vkUser = await _service.GetUserInfoAsync(userId);
                if (vkUser is not null)
                {
                    _vkUserCache = vkUser;
                    if (IsVkService)
                    {
                        User = vkUser;
                        _userName = vkUser.DisplayName;
                        OnPropertyChanged(nameof(UserDisplayName));
                        OnPropertyChanged(nameof(GreetingText));
                        OnPropertyChanged(nameof(UserInitial));
                        OnPropertyChanged(nameof(UserPhoto));
                    }

                    if (userId <= 0)
                    {
                        userId = vkUser.Id;
                        _settings.VkUserId = userId;
                    }

                    _settings.VkUserName = vkUser.DisplayName;
                    Save();
                }
            }

            if (userId <= 0)
            {
                throw new InvalidOperationException("VK не вернул идентификатор пользователя.");
            }

            var favoritesTask = LoadFavoritesPageAsync(userId);
            var playlistsTask = _service.GetPlaylistsAsync(userId);
            var favoritesCountTask = _service.GetFavoritesCountAsync(userId);
            await Task.WhenAll(favoritesTask, playlistsTask, favoritesCountTask).ConfigureAwait(true);
            var favorites = await favoritesTask.ConfigureAwait(true);
            var playlists = await playlistsTask.ConfigureAwait(true);
            var favoritesTotal = await favoritesCountTask.ConfigureAwait(true);
            if (refreshGeneration != _serviceGeneration || !IsVkService)
            {
                return;
            }

            var userFirst = _vkUserCache?.FirstName;
            var userLast = _vkUserCache?.LastName;
            foreach (var playlist in playlists)
            {
                playlist.IsOwn = IsOwnPlaylist(playlist, userId, userFirst, userLast);
                playlist.IsInUserLibrary = true;
            }

            favorites = FilterRecentlyUnfavorited(favorites);
            Replace(Favorites, favorites);
            _vkFavoritesTotal = favoritesTotal > 0
                ? Math.Max(favoritesTotal, favorites.Count)
                : favorites.Count;
            NotifyHomeCounts();
            MergeRecentFavorites(false);
            Player.SyncCurrentFlags(Favorites);
            TrackRows.Clear();
            SyncTrackRows();
            NotifyFavoritesChanged();

            _playlistsRaw = playlists.ToList();
            ApplyPlaylistOrder();
            _vkFavoritesSnapshot.Clear();
            _vkFavoritesSnapshot.AddRange(Favorites);
            _vkPlaylistsSnapshot.Clear();
            _vkPlaylistsSnapshot.AddRange(_playlistsRaw);
            _vkSnapshotReady = true;
            RefreshFriendPlaylistLibraryFlags();
            StatusText = favorites.Count == 0 && playlists.Count == 0
                ? "В VK пока нет любимых треков и плейлистов."
                : $"Любимых треков: {favorites.Count}{(_favoritesHasMore ? "+" : string.Empty)} · плейлистов: {playlists.Count}.";
            if (!_recommendationsLoaded || Recommendations.Count == 0)
            {
                _ = LoadRecommendationsAsync();
            }

            _ = LoadVkSimilarTracksAsync();
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Нажмите «Авторизоваться» и войдите заново."
                : "Сессия VK истекла. Войдите заново.");
        }
        catch (OperationCanceledException)
        {
            StatusText = "Загрузка отменена.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось загрузить музыку: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            if (string.IsNullOrEmpty(ErrorText))
            {
                _loaded = true;
            }

            IsBusy = false;
            _refreshing = false;
            IsLibraryLoading = false;
        }
    }

    private async Task SearchVkAsync(string query)
    {
        var generation = ++_searchGeneration;
        if (SelectedService == MusicServiceKind.YandexMusic)
        {
            await SearchYandexAsync(query, generation);
            return;
        }

        if (!IsAuthorized || !IsFavoriteSearchActive || query.Length == 0)
        {
            if (generation == _searchGeneration)
            {
                IsSearchingTracks = false;
            }

            return;
        }

        IsSearchingTracks = true;
        IReadOnlyList<VkAudioTrack> favorites = Array.Empty<VkAudioTrack>();
        try
        {
            var seed = (_favoritesCache.Count > 0 ? _favoritesCache : Favorites.ToList())
                .Where(track => MatchesQuery(track, query))
                .ToList();
            if (seed.Count > 0)
            {
                RebuildSearchRows(seed, null);
            }

            // Полный кэш избранного может грузиться долго (до сотен страниц VK) —
            // не блокируем им поиск: используем уже загруженное, остальное догрузится в фоне.
            _ = EnsureFavoritesCacheAsync();
            if (generation != _searchGeneration
                || !IsFavoriteSearchActive
                || !string.Equals(LibraryFilter.Trim(), query, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            favorites = (_favoritesCache.Count > 0 ? _favoritesCache : Favorites.ToList())
                .Where(track => MatchesQuery(track, query))
                .ToList();
            RebuildSearchRows(favorites, null);

            if (TryParseTrackLink(query, out var linkOwnerId, out var linkAudioId))
            {
                var exact = await _service
                    .GetTrackByIdAsync(linkOwnerId, linkAudioId)
                    .ConfigureAwait(true);
                if (generation != _searchGeneration || !IsFavoriteSearchActive)
                {
                    return;
                }

                var exactRows = exact is null
                    ? Array.Empty<VkAudioTrack>()
                    : new[] { exact };
                var exactFavoriteKeys = new HashSet<string>(
                    favorites.Select(track => track.Key),
                    StringComparer.OrdinalIgnoreCase);
                var exactExternal = exactRows
                    .Where(track => !exactFavoriteKeys.Contains(track.Key))
                    .ToList();
                Replace(SearchResults, exactRows);
                RebuildSearchRows(favorites, exactExternal);
                Player.SyncCurrentFlags(SearchRows.Select(row => row.Track));
                return;
            }

            var items = await _service.SearchAsync(query).ConfigureAwait(true);
            if (generation != _searchGeneration
                || !IsFavoriteSearchActive
                || !string.Equals(LibraryFilter.Trim(), query, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var favoriteKeys = new HashSet<string>(
                favorites.Select(track => track.Key),
                StringComparer.OrdinalIgnoreCase);
            var external = items
                .Where(track => !favoriteKeys.Contains(track.Key))
                .ToList();
            Replace(SearchResults, items);
            RebuildSearchRows(favorites, external);
            Player.SyncCurrentFlags(SearchRows.Select(row => row.Track));
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK больше не отдаёт токен. Войдите заново."
                : "Токен VK истёк. Войдите заново.");
        }
        catch (Exception)
        {
            if (generation == _searchGeneration)
            {
                RebuildSearchRows(favorites, Array.Empty<VkAudioTrack>());
            }
        }
        finally
        {
            if (generation == _searchGeneration)
            {
                IsSearchingTracks = false;
                OnPropertyChanged(nameof(SearchEmptyText));
                OnPropertyChanged(nameof(ShowSearchEmpty));
            }
        }
    }

    private async Task SearchYandexAsync(string query, int generation)
    {
        if (!IsFavoriteSearchActive || query.Length == 0)
        {
            if (generation == _searchGeneration)
            {
                IsSearchingTracks = false;
            }

            return;
        }

        IsSearchingTracks = true;
        ErrorText = string.Empty;
        var favorites = Favorites.Where(track => MatchesQuery(track, query)).ToList();
        RebuildSearchRows(favorites, null);
        try
        {
            if (_yandexService is null)
            {
                return;
            }

            var items = await _yandexService.SearchAsync(query).ConfigureAwait(true);
            if (generation != _searchGeneration
                || !IsFavoriteSearchActive
                || !string.Equals(LibraryFilter.Trim(), query, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var favoriteKeys = new HashSet<string>(
                favorites.Select(track => track.Key),
                StringComparer.OrdinalIgnoreCase);
            var external = items
                .Where(track => !favoriteKeys.Contains(track.Key))
                .ToList();
            Replace(SearchResults, items);
            RebuildSearchRows(favorites, external);
            Player.SyncCurrentFlags(SearchRows.Select(row => row.Track));
        }
        catch (Exception ex)
        {
            if (generation == _searchGeneration
                && IsFavoriteSearchActive
                && string.Equals(LibraryFilter.Trim(), query, StringComparison.OrdinalIgnoreCase))
            {
                ErrorText = "Поиск в Яндекс Музыке: " + ex.Message;
                RebuildSearchRows(favorites, Array.Empty<VkAudioTrack>());
            }
        }
        finally
        {
            if (generation == _searchGeneration)
            {
                IsSearchingTracks = false;
                OnPropertyChanged(nameof(SearchEmptyText));
                OnPropertyChanged(nameof(ShowSearchEmpty));
            }
        }
    }

    private static bool TryParseTrackLink(string input, out long ownerId, out long audioId)
    {
        ownerId = 0;
        audioId = 0;
        var match = Regex.Match(
            input,
            @"(?:audio|audios)[-_]?(-?\d+)_(\d+)",
            RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return false;
        }

        return long.TryParse(match.Groups[1].Value, out ownerId)
               && long.TryParse(match.Groups[2].Value, out audioId);
    }

    private static bool MatchesQuery(VkAudioTrack track, string query)
    {
        var haystack = (track.DisplayArtist + " " + track.DisplayTitle
                        + " " + (track.AlbumTitle ?? string.Empty)).Trim();
        if (haystack.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var tokens = query.Split(
            QuerySeparators,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length <= 1)
        {
            return false;
        }

        foreach (var token in tokens)
        {
            if (!haystack.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private static bool SuggestionMatches(VkAudioTrack track, string query) =>
        SuggestionTextMatches(track.DisplayArtist + " " + track.DisplayTitle, query);

    private static bool SuggestionTextMatches(string haystack, string query)
    {
        haystack = haystack.Trim();
        if (query.Length <= 2)
        {
            var words = haystack.Split(
                QuerySeparators,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return words.Any(word =>
                word.StartsWith(query, StringComparison.OrdinalIgnoreCase));
        }

        if (haystack.Contains(query, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var tokens = query.Split(
            QuerySeparators,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length <= 1)
        {
            return false;
        }

        foreach (var token in tokens)
        {
            if (!haystack.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        return true;
    }

    private void RefreshSearchRowsAfterFavoriteChange()
    {
        if (!IsFavoriteSearchActive)
        {
            return;
        }

        _suggestionsDirty = false;
        var query = LibraryFilter.Trim();
        var favorites = (_favoritesCache.Count > 0 ? _favoritesCache : Favorites.ToList())
            .Where(track => MatchesQuery(track, query))
            .ToList();
        var favoriteKeys = new HashSet<string>(
            favorites.Select(track => track.Key),
            StringComparer.OrdinalIgnoreCase);
        var external = SearchResults
            .Where(track => !favoriteKeys.Contains(track.Key))
            .ToList();
        RebuildSearchRows(favorites, external);
    }

    private void RebuildSearchRows(
        IReadOnlyList<VkAudioTrack> favorites,
        IReadOnlyList<VkAudioTrack>? external)
    {
        SearchRows.Clear();
        foreach (var track in favorites)
        {
            SearchRows.Add(new MusicTrackRow(track, "Любимые"));
        }

        if (external is not null)
        {
            foreach (var track in external)
            {
                SearchRows.Add(new MusicTrackRow(track, "Все треки"));
            }
        }

        SearchRowsView.Refresh();
        OnPropertyChanged(nameof(HasSearchRows));
        OnPropertyChanged(nameof(ShowSearchEmpty));
        OnPropertyChanged(nameof(SearchEmptyText));
        UpdateSearchSuggestions(favorites, external);
    }

    private void UpdateSearchSuggestions(
        IReadOnlyList<VkAudioTrack> favorites,
        IReadOnlyList<VkAudioTrack>? external)
    {
        var query = LibraryFilter.Trim();
        if (query.Length < 1 || !IsFavoriteSearchActive || !_isPageActive)
        {
            ClearSearchSuggestions();
            return;
        }

        if (string.Equals(_suggestionSuppressedFor, query, StringComparison.OrdinalIgnoreCase))
        {
            // Держим подавление до тех пор, пока пользователь не изменит запрос:
            // поиск перестраивает строки несколько раз, и попап не должен
            // открываться заново после выбора подсказки.
            _searchSuggestions.Clear();
            IsSearchSuggestionsOpen = false;
            _suggestionsQuery = query;
            _suggestionsMayOpen = false;
            _suggestionsDirty = false;
            return;
        }

        var suggestions = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Add(string? value)
        {
            if (suggestions.Count >= 8 || string.IsNullOrWhiteSpace(value))
            {
                return;
            }

            var text = value.Trim();
            if (text.Length < 1
                || string.Equals(text, query, StringComparison.OrdinalIgnoreCase)
                || !seen.Add(text))
            {
                return;
            }

            suggestions.Add(text);
        }

        foreach (var track in favorites.Concat(external ?? Array.Empty<VkAudioTrack>()))
        {
            if (suggestions.Count >= 8)
            {
                break;
            }

            if (!SuggestionMatches(track, query))
            {
                continue;
            }

            var artist = track.DisplayArtist.Trim();
            var title = track.DisplayTitle.Trim();
            if (artist.Length > 0 && SuggestionTextMatches(artist, query))
            {
                Add(artist);
            }

            var combined = (artist + " " + title).Trim();
            if (combined.Length > 0 && SuggestionTextMatches(combined, query))
            {
                Add(combined);
            }

            if (artist.Length > 0 && title.Length > 0)
            {
                var others = track.MainArtists?
                    .Select(item => item.Name?.Trim())
                    .Where(name => !string.IsNullOrWhiteSpace(name)
                                   && !string.Equals(name, artist, StringComparison.OrdinalIgnoreCase))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .Take(2)
                    .ToList();
                if (others is { Count: > 0 })
                {
                    var withOthers = artist + ", " + string.Join(", ", others);
                    if (SuggestionTextMatches(withOthers, query))
                    {
                        Add(withOthers);
                    }
                }
            }

            if (title.Length > 0 && SuggestionTextMatches(title, query))
            {
                Add(title);
            }
        }

        var queryChanged = !string.Equals(_suggestionsQuery, query, StringComparison.OrdinalIgnoreCase);
        var hadSuggestions = _searchSuggestions.Count > 0;
        _suggestionsQuery = query;
        var replace = queryChanged || _searchSuggestions.Count == 0;
        if (replace)
        {
            _searchSuggestions.Clear();
            foreach (var suggestion in suggestions)
            {
                _searchSuggestions.Add(suggestion);
            }
        }
        else
        {
            // Не переставляем уже показанные подсказки под курсором:
            // внешние результаты только дополняют локальный список.
            var existing = new HashSet<string>(_searchSuggestions, StringComparer.OrdinalIgnoreCase);
            foreach (var suggestion in suggestions)
            {
                if (_searchSuggestions.Count >= 8)
                {
                    break;
                }

                if (existing.Add(suggestion))
                {
                    _searchSuggestions.Add(suggestion);
                }
            }
        }

        if (_searchSuggestions.Count == 0)
        {
            IsSearchSuggestionsOpen = false;
        }
        else if (_suggestionsMayOpen
                 && (_suggestionsDirty || queryChanged || !hadSuggestions))
        {
            IsSearchSuggestionsOpen = true;
            _suggestionsDirty = false;
        }
    }

    public void SetPageActive(bool active)
    {
        _isPageActive = active;
        if (!active)
        {
            _suggestionsMayOpen = false;
            _suggestionsDirty = false;
            _searchGeneration++;
            _filterTimer.Stop();
            ClearSearchSuggestions();
            return;
        }

        if (!IsLibraryFilterEmpty)
        {
            RefreshFilters();
            _filterTimer.Start();
        }
    }

    private void ClearSearchSuggestions()
    {
        _searchSuggestions.Clear();
        IsSearchSuggestionsOpen = false;
    }

    private void UseSearchSuggestion(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var query = value.Trim();
        if (string.Equals(LibraryFilter.Trim(), query, StringComparison.OrdinalIgnoreCase))
        {
            _suggestionsMayOpen = false;
            _suggestionsDirty = false;
            IsSearchSuggestionsOpen = false;
            return;
        }

        _suggestionSuppressedFor = query;
        _suggestionsMayOpen = false;
        _suggestionsDirty = false;
        IsSearchSuggestionsOpen = false;
        LibraryFilter = query;
    }


    private async Task LoadDownloadedTracksAsync()
    {
        if (_downloadsLoading)
        {
            return;
        }

        IsDownloadsLoading = true;
        DownloadsStatus = "Сканирую локальный кэш…";
        try
        {
            var directory = VkMusicService.CacheDirectory;
            if (!Directory.Exists(directory))
            {
                DownloadedTracks.Clear();
                DownloadsStatus = "Скачанных треков пока нет.";
                return;
            }

            var files = await Task.Run(() =>
            {
                return Directory
                    .EnumerateFiles(directory)
                    .Where(path =>
                    {
                        var extension = Path.GetExtension(path);
                        return string.Equals(extension, ".mp3", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(extension, ".aac", StringComparison.OrdinalIgnoreCase)
                               || string.Equals(extension, ".m4a", StringComparison.OrdinalIgnoreCase);
                    })
                    .Select(path => new
                    {
                        Stem = Path.GetFileNameWithoutExtension(path),
                        Path = path,
                        LastWrite = File.GetLastWriteTimeUtc(path),
                    })
                    .GroupBy(item => item.Stem, StringComparer.OrdinalIgnoreCase)
                    .Select(group => group.OrderByDescending(item => item.LastWrite).First())
                    .OrderByDescending(item => item.LastWrite)
                    .Select(item => (
                        item.Stem,
                        item.Path,
                        item.LastWrite,
                        Metadata: VkMusicService.ReadCacheMetadata(item.Stem)))
                    .ToList();
            }).ConfigureAwait(true);

            if (files.Count == 0)
            {
                DownloadedTracks.Clear();
                DownloadsStatus = "Скачанных треков пока нет.";
                return;
            }

            var known = new Dictionary<string, VkAudioTrack>(StringComparer.OrdinalIgnoreCase);
            void Remember(IEnumerable<VkAudioTrack> tracks)
            {
                foreach (var track in tracks)
                {
                    if (!string.IsNullOrWhiteSpace(track.Key))
                    {
                        known[track.Key] = track;
                    }
                }
            }

            Remember(Favorites);
            Remember(_favoritesCache);
            Remember(SearchResults);
            Remember(PlaylistTracks);
            Remember(MixTracks);
            Remember(Top100);
            Remember(ArtistTracks);
            Remember(Player.Queue);

            var missingVk = new List<string>();
            var missingYandex = new List<long>();
            foreach (var file in files)
            {
                if (file.Metadata is { } metadata
                    && string.Equals(metadata.Key, file.Stem, StringComparison.OrdinalIgnoreCase))
                {
                    known[file.Stem] = metadata;
                    continue;
                }

                if (known.ContainsKey(file.Stem))
                {
                    continue;
                }

                if (TryParseDownloadedStem(file.Stem, out var service, out var ownerId, out var id))
                {
                    if (service == "yandex")
                    {
                        missingYandex.Add(id);
                    }
                    else
                    {
                        missingVk.Add($"{ownerId}_{id}");
                    }
                }
            }

            List<VkAudioTrack> BuildDownloads()
            {
                var result = new List<VkAudioTrack>();
                foreach (var file in files)
                {
                    if (!File.Exists(file.Path))
                    {
                        continue;
                    }

                    if (known.TryGetValue(file.Stem, out var source) && source is not null)
                    {
                        result.Add(CreateLocalDownload(source));
                    }
                    else if (TryParseDownloadedStem(
                                 file.Stem,
                                 out var service,
                                 out var ownerId,
                                 out var id))
                    {
                        result.Add(new VkAudioTrack
                        {
                            Id = id,
                            OwnerId = ownerId,
                            Service = service,
                            Artist = service == "yandex" ? "Яндекс Музыка" : "VK Музыка",
                            Title = "Скачанный трек " + id,
                            Url = string.Empty,
                            IsLocalDownload = true,
                        });
                    }
                }

                return result;
            }

            void PublishDownloads(IReadOnlyList<VkAudioTrack> downloads)
            {
                ReplaceAllItems(DownloadedTracks, downloads);
                DownloadsStatus = downloads.Count == 0
                    ? "Скачанных треков пока нет."
                    : $"Скачанных треков: {downloads.Count}.";
                OnPropertyChanged(nameof(HasDownloadedTracks));
                OnPropertyChanged(nameof(ShowDownloadsEmpty));
                RefreshDownloadsView();
                UpdateProtectedCacheKeys();
            }

            // Показываем локальные файлы сразу, не дожидаясь сети.
            PublishDownloads(BuildDownloads());

            using var resolveCts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var metadataToWrite = new List<VkAudioTrack>();

            if (missingVk.Count > 0 && IsAuthorized)
            {
                var resolvedCount = 0;
                try
                {
                    var resolved = await _service
                        .GetTracksByIdsAsync(missingVk, resolveCts.Token)
                        .ConfigureAwait(true);
                    foreach (var track in resolved)
                    {
                        known[track.Key] = track;
                        metadataToWrite.Add(track);
                    }

                    resolvedCount = resolved.Count;
                }
                catch (Exception)
                {
                    // Ниже попробуем по одному: одна недоступная запись
                    // не должна ломать всю пачку.
                }

                if (resolvedCount < missingVk.Count)
                {
                    foreach (var audioId in missingVk.Take(12))
                    {
                        if (known.ContainsKey(audioId))
                        {
                            continue;
                        }

                        var separator = audioId.IndexOf('_');
                        if (separator <= 0
                            || !long.TryParse(audioId[..separator], out var ownerId)
                            || !long.TryParse(audioId[(separator + 1)..], out var id))
                        {
                            continue;
                        }

                        try
                        {
                            var track = await _service
                                .GetTrackByIdAsync(ownerId, id, resolveCts.Token)
                                .ConfigureAwait(true);
                            if (track is not null)
                            {
                                known[track.Key] = track;
                                metadataToWrite.Add(track);
                            }
                        }
                        catch (Exception)
                        {
                            // Оставим хотя бы идентификатор файла.
                        }
                    }
                }
            }

            if (missingYandex.Count > 0 && IsYandexAuthorized && _yandexService is not null)
            {
                try
                {
                    var resolved = await _yandexService
                        .GetTracksByIdsAsync(missingYandex, resolveCts.Token)
                        .ConfigureAwait(true);
                    foreach (var track in resolved)
                    {
                        known[track.Key] = track;
                        metadataToWrite.Add(track);
                    }
                }
                catch (Exception)
                {
                    // Без сети покажем хотя бы идентификаторы файлов.
                }
            }

            // Повторно публикуем список только если сеть реально дополнила метаданные:
            // иначе это лишняя перерисовка списка при каждом переключении на «Скачанные».
            if (metadataToWrite.Count > 0)
            {
                PublishDownloads(BuildDownloads());
                await Task.Run(() =>
                {
                    foreach (var track in metadataToWrite)
                    {
                        VkMusicService.WriteCacheMetadata(track);
                    }
                }).ConfigureAwait(true);
            }
        }
        catch (Exception ex)
        {
            DownloadsStatus = "Не удалось прочитать кэш: " + ex.Message;
        }
        finally
        {
            IsDownloadsLoading = false;
            OnPropertyChanged(nameof(HasDownloadedTracks));
            OnPropertyChanged(nameof(ShowDownloadsEmpty));
            RefreshDownloadsView();
        }
    }

    private static VkAudioTrack CreateLocalDownload(VkAudioTrack source) => new()
    {
        Id = source.Id,
        OwnerId = source.OwnerId,
        Artist = source.Artist,
        Title = source.Title,
        Duration = source.Duration,
        Service = source.Service,
        AccessKey = source.AccessKey,
        Album = source.Album,
        MainArtists = source.MainArtists,
        HasLyrics = source.HasLyrics,
        IsExplicit = source.IsExplicit,
        IsExplicitLegacy = source.IsExplicitLegacy,
        Url = string.Empty,
        IsLocalDownload = true,
    };

}

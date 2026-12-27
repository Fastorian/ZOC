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
    public async Task AddToPlaylistAsync(VkAudioTrack? track)
    {
        if (track is null || !IsLibraryAuthorized)
        {
            return;
        }

        if (IsYandexTrack(track) != IsYandexService)
        {
            StatusText = "Переключитесь в сервис, из которого играет трек.";
            return;
        }

        var picker = new MusicPlaylistPickerWindow(
            Playlists,
            IsVkService ? "VK" : "Яндекс Музыки")
        {
            Owner = ActiveWindow,
        };
        if (picker.ShowDialog() != true)
        {
            return;
        }

        if (picker.CreateRequested)
        {
            var editor = new PlaylistEditorWindow(this, null, track)
            {
                Owner = ActiveWindow,
            };
            editor.ShowDialog();
            return;
        }

        if (picker.SelectedPlaylist is not { } playlist)
        {
            return;
        }

        try
        {
            if (IsYandexTrack(track) && _yandexService is not null)
            {
                var ok = await _yandexService
                    .AddToPlaylistAsync(playlist, new[] { track })
                    .ConfigureAwait(true);
                if (!ok)
                {
                    ErrorText = "Яндекс Музыка не приняла трек в плейлист.";
                    return;
                }
            }
            else
            {
                await _service.AddToPlaylistAsync(playlist, track).ConfigureAwait(true);
                playlist.Count++;
            }

            SetPlaylistTrackThumb(playlist, track.ThumbUrl);
            StatusText = "Трек добавлен в плейлист.";
            _ = MirrorTrackAddAsync(track, PlaylistStorageKey(playlist));
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось добавить трек в плейлист: " + ex.Message;
        }
    }

    private async Task OpenAlbumAsync(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        var album = track.Album ?? new VkAudioAlbum { Title = track.DisplayTitle };
        var isYandex = string.Equals(track.Service, "yandex", StringComparison.OrdinalIgnoreCase);
        IReadOnlyList<VkAudioTrack> tracks = Array.Empty<VkAudioTrack>();
        if (album.Id != 0)
        {
            try
            {
                tracks = isYandex && _yandexService is not null
                    ? await _yandexService.GetAlbumTracksAsync(album).ConfigureAwait(true)
                    : await _service
                        .GetAlbumTracksAsync(
                            album.OwnerId != 0 ? album.OwnerId : track.OwnerId,
                            album.Id,
                            album.AccessKey)
                        .ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Покажем хотя бы текущий трек.
            }
        }

        if (tracks.Count == 0)
        {
            tracks = new[] { track };
        }

        var window = new AlbumWindow(album, tracks, Player, isYandex)
        {
            Owner = ActiveWindow,
        };
        window.ShowDialog();
    }

    private async Task OpenAlbumAsync(VkAudioAlbum? album)
    {
        if (album is null || album.Id <= 0)
        {
            return;
        }

        IReadOnlyList<VkAudioTrack> tracks = Array.Empty<VkAudioTrack>();
        try
        {
            if (IsYandexService && _yandexService is not null)
            {
                tracks = await _yandexService.GetAlbumTracksAsync(album).ConfigureAwait(true);
            }
            else
            {
                tracks = await _service
                    .GetAlbumTracksAsync(album.OwnerId, album.Id, album.AccessKey)
                    .ConfigureAwait(true);
            }
        }
        catch (Exception)
        {
            // Если альбом не загрузился, показываем пустое окно.
        }

        new AlbumWindow(album, tracks, Player, IsYandexService)
        {
            Owner = ActiveWindow,
        }.ShowDialog();
    }

    private async Task CreatePlaylistAsync()
    {
        try
        {
            new PlaylistEditorWindow(this, null, null)
            {
                Owner = ActiveWindow,
            }.ShowDialog();
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось открыть редактор плейлиста: " + ex.Message;
        }

        await Task.CompletedTask;
    }

    private async Task EditPlaylistAsync(VkPlaylist? playlist)
    {
        if (playlist is null)
        {
            return;
        }

        try
        {
            new PlaylistEditorWindow(this, playlist, null)
            {
                Owner = ActiveWindow,
            }.ShowDialog();
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось открыть редактор плейлиста: " + ex.Message;
        }

        await Task.CompletedTask;
    }

    public Task AddTrackToFavoritesAsync(VkAudioTrack track) => AddTrackAsync(track);

    public Task RemoveTrackFromFavoritesAsync(VkAudioTrack track) => RemoveTrackAsync(track);

    public async Task AddTrackToPlaylistAsync(VkPlaylist playlist, VkAudioTrack track)
    {
        if (!IsLibraryAuthorized || playlist is null || track is null || IsBusy)
        {
            return;
        }

        if (IsYandexTrack(track) != IsYandexService)
        {
            StatusText = "Переключитесь в сервис, из которого играет трек.";
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = $"Добавляю в «{playlist.Title}»…";
        try
        {
            if (IsYandexTrack(track) && _yandexService is not null)
            {
                var ok = await _yandexService
                    .AddToPlaylistAsync(playlist, new[] { track })
                    .ConfigureAwait(true);
                if (!ok)
                {
                    ErrorText = "Яндекс Музыка не приняла трек в плейлист.";
                    return;
                }
            }
            else
            {
                await _service.AddToPlaylistAsync(playlist, track);
                playlist.Count++;
            }

            SetPlaylistTrackThumb(playlist, track.ThumbUrl);
            StatusText = $"«{track.DisplayArtist} — {track.DisplayTitle}» добавлен в «{playlist.Title}».";
            _ = MirrorTrackAddAsync(track, PlaylistStorageKey(playlist));
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Нажмите «Авторизоваться» и войдите заново."
                : "Сессия VK истекла. Войдите заново.");
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось добавить в плейлист: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task RefreshRecommendationsAsync()
    {
        if (!IsLibraryAuthorized || _recommendationsLoading)
        {
            return;
        }

        _recommendationsLoaded = false;
        await LoadRecommendationsAsync();
    }

    private async Task LoadRecommendationsAsync()
    {
        if (IsYandexService)
        {
            await LoadYandexRecommendationsAsync();
            return;
        }

        if (!IsAuthorized || _recommendationsLoading)
        {
            return;
        }

        var userId = _settings.VkUserId > 0 ? _settings.VkUserId : _vkUserCache?.Id ?? 0;
        if (userId <= 0)
        {
            return;
        }

        _recommendationsLoading = true;
        var recommendationGeneration = _serviceGeneration;
        ErrorText = string.Empty;
        StatusText = "Собираю миксы…";
        try
        {
            async Task<IReadOnlyList<VkAudioTrack>> SafeLoad(
                int offset,
                int count,
                string? target = null)
            {
                try
                {
                    return await _service
                        .GetRecommendationsAsync(userId, count, offset, target)
                        .ConfigureAwait(true);
                }
                catch (VkApiException)
                {
                    return Array.Empty<VkAudioTrack>();
                }
            }

            var poolTask = SafeLoad(0, 100);
            var similarTask = SafeLoad(0, 30, "similar");
            await Task.WhenAll(poolTask, similarTask).ConfigureAwait(true);
            if (recommendationGeneration != _serviceGeneration || !IsVkService)
            {
                return;
            }

            var pool = await poolTask.ConfigureAwait(true);
            var similar = await similarTask.ConfigureAwait(true);
            var categories = BuildVkRecommendations(pool, similar);

            Replace(Recommendations, categories);
            SaveRecommendationsSnapshot();
            OnPropertyChanged(nameof(HasRecommendations));
            _recommendationsLoaded = categories.Count > 0;
            StatusText = categories.Count > 0
                ? "Миксы готовы."
                : "Пока нет миксов.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось загрузить миксы: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            _recommendationsLoading = false;
        }
    }

    private void SaveRecommendationsSnapshot()
    {
        var target = IsYandexService
            ? _yandexRecommendationsSnapshot
            : IsVkService
                ? _vkRecommendationsSnapshot
                : null;
        if (target is null)
        {
            return;
        }

        target.Clear();
        target.AddRange(Recommendations);
    }

    private List<MusicRecommendation> BuildVkRecommendations(
        IReadOnlyList<VkAudioTrack> pool,
        IReadOnlyList<VkAudioTrack> similar)
    {
        var categories = new List<MusicRecommendation>();
        var poolSlices = SplitForRecommendations(pool, 9);

        void AddMix(IReadOnlyList<VkAudioTrack> tracks) =>
            AddRecommendation(categories, $"Микс #{categories.Count + 1}", tracks);

        AddMix(poolSlices[0]);
        AddMix(poolSlices[1]);
        AddMix(FilterNewArtists(poolSlices[2]));
        if (similar.Count > 0)
        {
            AddMix(similar);
        }

        for (var i = 3; i < poolSlices.Count; i++)
        {
            AddMix(poolSlices[i]);
        }

        // Если VK вернул мало треков, добираем до десяти подборок из общего пула.
        if (categories.Count < 10)
        {
            var combined = MergeUniqueTracks(pool, similar);
            var slices = SplitForRecommendations(combined, 10);
            for (var i = 0; i < slices.Count && categories.Count < 10; i++)
            {
                AddMix(slices[i]);
            }
        }

        return categories;
    }

    private static List<VkAudioTrack> MergeUniqueTracks(params IReadOnlyList<VkAudioTrack>[] sources)
    {
        var result = new List<VkAudioTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in sources)
        {
            foreach (var track in source)
            {
                if (!string.IsNullOrWhiteSpace(track.Key) && seen.Add(track.Key))
                {
                    result.Add(track);
                }
            }
        }

        return result;
    }

    private static List<IReadOnlyList<VkAudioTrack>> SplitForRecommendations(
        IReadOnlyList<VkAudioTrack> tracks,
        int parts)
    {
        var count = Math.Max(1, parts);
        var groups = new List<VkAudioTrack>[count];
        for (var i = 0; i < count; i++)
        {
            groups[i] = new List<VkAudioTrack>();
        }

        for (var i = 0; i < tracks.Count; i++)
        {
            groups[i % count].Add(tracks[i]);
        }

        return groups.Select(group => (IReadOnlyList<VkAudioTrack>)group).ToList();
    }

    private IReadOnlyList<VkAudioTrack> FilterNewArtists(IReadOnlyList<VkAudioTrack> tracks)
    {
        if (tracks.Count == 0)
        {
            return tracks;
        }

        var known = new HashSet<string>(
            Favorites
                .Select(track => track.Artist)
                .Where(artist => !string.IsNullOrWhiteSpace(artist)),
            StringComparer.OrdinalIgnoreCase);
        var filtered = tracks
            .Where(track => !known.Contains(track.Artist))
            .ToList();
        return filtered.Count >= 5 ? filtered : tracks;
    }

    private async Task StartYandexWaveAsync(string? key)
    {
        if (!IsYandexAuthorized || _yandexService is null)
        {
            ErrorText = "Войдите в Яндекс Музыку, чтобы запускать волну.";
            StatusText = string.Empty;
            return;
        }

        if (_waveStarting)
        {
            return;
        }

        _waveStarting = true;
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
                    // Анимация не должна ломать запуск волны.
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
                    // Анимация не должна ломать запуск волны.
                }
            }
        }

        var isLikes = string.IsNullOrWhiteSpace(key)
                      || string.Equals(key, "likes", StringComparison.OrdinalIgnoreCase);
        ErrorText = string.Empty;
        StatusText = "Собираем волну…";
        var generation = _serviceGeneration;
        try
        {
            var service = _yandexService;
            IReadOnlyList<VkAudioTrack> tracks;
            if (isLikes)
            {
                var liked = Favorites.Where(IsYandexTrack).ToList();
                if (liked.Count == 0)
                {
                    liked = (await service.GetLikedTracksAsync(200, 0)
                            .ConfigureAwait(true))
                        .ToList();
                }

                var favoriteKeys = new HashSet<string>(
                    liked.Select(track => track.Key),
                    StringComparer.OrdinalIgnoreCase);
                var requests = new List<Task<IReadOnlyList<VkAudioTrack>>>
                {
                    SafeWaveAsync(service, "user:onyourwave", 30),
                    SafeWaveAsync(service, "mood:discovery", 20),
                };
                foreach (var seed in Shuffle(liked).Where(track => track.Id > 0).Take(3))
                {
                    requests.Add(SafeWaveAsync(service, $"track:{seed.Id}", 20));
                }

                var results = await Task.WhenAll(requests).ConfigureAwait(true);
                tracks = BuildFavoriteWaveQueue(liked, favoriteKeys, results);
                if (tracks.Count == 0 && results.Length > 0)
                {
                    tracks = Shuffle(results[0]);
                }
            }
            else
            {
                tracks = Shuffle(await SafeWaveAsync(service, key!, 30).ConfigureAwait(true));
            }

            if (generation != _serviceGeneration || !IsYandexService)
            {
                return;
            }

            if (tracks.Count == 0)
            {
                StatusText = "Волна не вернула треки.";
                return;
            }

            foreach (var track in tracks)
            {
                track.Service = "yandex";
            }

            Player.PlayQueue(tracks, tracks[0]);
            // Даём частицам красиво вернуться из круга в волну и только потом
            // переключаем раздел на очередь.
            await ReleaseWaveAsync().ConfigureAwait(true);
            if (generation != _serviceGeneration || !IsYandexService)
            {
                return;
            }

            // Остаёмся в текущем разделе: пользователь сам решит, когда открыть очередь.
            StatusText = $"Волна: {tracks.Count} треков.";
        }
        catch (Exception ex)
        {
            ErrorText = "Волна: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            _waveStarting = false;
            ReleaseWaveInBackground();
        }
    }

    private IReadOnlyList<VkAudioTrack> BuildFavoriteWaveQueue(
        IReadOnlyList<VkAudioTrack> liked,
        HashSet<string> favoriteKeys,
        IReadOnlyList<IReadOnlyList<VkAudioTrack>> results)
    {
        var recent = SnapshotRecentlyPlayed();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fresh = new List<VkAudioTrack>();
        var favoriteTracks = new List<VkAudioTrack>();
        foreach (var raw in results.SelectMany(result => result))
        {
            if (raw is null || raw.Id <= 0)
            {
                continue;
            }

            if (!seen.Add(raw.Key))
            {
                continue;
            }

            raw.Service = "yandex";
            if (favoriteKeys.Contains(raw.Key))
            {
                favoriteTracks.Add(raw);
            }
            else
            {
                fresh.Add(raw);
            }
        }

        var freshPool = fresh.Where(track => !recent.Contains(track.Key)).ToList();
        if (freshPool.Count < 12)
        {
            freshPool = fresh.ToList();
        }

        freshPool = Shuffle(freshPool).ToList();
        favoriteTracks = Shuffle(favoriteTracks).ToList();

        // Добавляем любимые треки как опорные точки волны, если станции вернули мало знакомых.
        foreach (var likedTrack in Shuffle(liked).ToList())
        {
            if (seen.Contains(likedTrack.Key))
            {
                continue;
            }

            seen.Add(likedTrack.Key);
            likedTrack.Service = "yandex";
            favoriteTracks.Add(likedTrack);
        }

        if (freshPool.Count == 0)
        {
            return favoriteTracks.Take(30).ToList();
        }

        var queue = new List<VkAudioTrack>(30);
        var maxFavorites = Math.Min(5, Math.Max(1, freshPool.Count / 5));
        var anchors = favoriteTracks.Take(maxFavorites).ToList();
        var anchorPositions = new HashSet<int> { 2, 7, 13, 20, 27 };
        var anchorIndex = 0;
        for (var i = 0; i < freshPool.Count && queue.Count < 30; i++)
        {
            if (anchorIndex < anchors.Count && anchorPositions.Contains(i))
            {
                queue.Add(anchors[anchorIndex++]);
                if (queue.Count >= 30)
                {
                    break;
                }
            }

            queue.Add(freshPool[i]);
        }

        while (anchorIndex < anchors.Count && queue.Count < 30)
        {
            queue.Add(anchors[anchorIndex++]);
        }

        return queue.Take(30).ToList();
    }

    private static async Task<IReadOnlyList<VkAudioTrack>> SafeWaveAsync(
        YandexMusicService service,
        string station,
        int count)
    {
        try
        {
            return await service.GetWaveTracksAsync(station, count).ConfigureAwait(false);
        }
        catch (Exception)
        {
            return Array.Empty<VkAudioTrack>();
        }
    }

    /// <summary>Запоминает проигранные треки, чтобы волна не повторяла их подряд.</summary>
    public void NoteTrackPlayed(VkAudioTrack? track)
    {
        if (track is null || string.IsNullOrWhiteSpace(track.Key))
        {
            return;
        }

        lock (_recentlyPlayedGate)
        {
            if (_recentlyPlayedKeys.Add(track.Key))
            {
                _recentlyPlayedOrder.Enqueue(track.Key);
            }

            while (_recentlyPlayedOrder.Count > 180)
            {
                _recentlyPlayedKeys.Remove(_recentlyPlayedOrder.Dequeue());
            }
        }
    }

    private HashSet<string> SnapshotRecentlyPlayed()
    {
        lock (_recentlyPlayedGate)
        {
            return new HashSet<string>(_recentlyPlayedKeys, StringComparer.OrdinalIgnoreCase);
        }
    }


    private static IReadOnlyList<VkAudioTrack> Shuffle(IReadOnlyList<VkAudioTrack> tracks) =>
        tracks.OrderBy(_ => Random.Shared.Next()).ToList();

    private async Task LoadVkSimilarTracksAsync(bool force = false)
    {
        if (!IsAuthorized || _service is null || _vkSimilarLoading)
        {
            return;
        }

        if (!force && _vkSimilarTracksSnapshot.Count > 0)
        {
            ApplyVkSimilarTracks();
            return;
        }

        var userId = _settings.VkUserId > 0 ? _settings.VkUserId : _vkUserCache?.Id ?? 0;
        if (userId <= 0)
        {
            return;
        }

        _vkSimilarLoading = true;
        var generation = _serviceGeneration;
        try
        {
            var similar = await _service
                .GetRecommendationsAsync(userId, 30, 0, "similar")
                .ConfigureAwait(true);
            if (generation != _serviceGeneration || !IsAuthorized)
            {
                return;
            }

            var unique = new List<VkAudioTrack>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var track in similar)
            {
                if (!string.IsNullOrWhiteSpace(track.Key) && seen.Add(track.Key))
                {
                    unique.Add(track);
                    if (unique.Count >= 16)
                    {
                        break;
                    }
                }
            }

            if (unique.Count > 0)
            {
                _vkSimilarTracksSnapshot.Clear();
                _vkSimilarTracksSnapshot.AddRange(unique);
                ApplyVkSimilarTracks();
            }
        }
        catch (Exception)
        {
            // Блок «Похоже на» для VK необязателен.
        }
        finally
        {
            _vkSimilarLoading = false;
        }
    }

    private void ApplyVkSimilarTracks()
    {
        if (!IsVkService || _vkSimilarTracksSnapshot.Count == 0)
        {
            return;
        }

        ReplaceAllItems(SimilarTracks, _vkSimilarTracksSnapshot);
        _similarTracksSeedText = "по вашим любимым";
        OnPropertyChanged(nameof(SimilarTracksSeedText));
        OnPropertyChanged(nameof(HasSimilarTracks));
    }

    private async Task LoadYandexDiscoverAsync(bool force = false)
    {
        if (!IsYandexAuthorized || _yandexService is null || _yandexDiscoverLoading)
        {
            return;
        }

        if (!force && _yandexReleasesLoaded && _yandexSimilarLoaded)
        {
            return;
        }

        _yandexDiscoverLoading = true;
        var generation = _serviceGeneration;
        var service = _yandexService;
        try
        {
            if (force || !_yandexReleasesLoaded)
            {
                var releases = await service.GetNewReleasesAsync(16).ConfigureAwait(true);
                if (generation != _serviceGeneration || !IsYandexAuthorized)
                {
                    return;
                }

                if (releases.Count > 0)
                {
                    ReplaceAllItems(Releases, releases);
                    _yandexReleasesLoaded = true;
                                OnPropertyChanged(nameof(IsReleasesVisible));
                }
            }

            if (force || !_yandexSimilarLoaded)
            {
                var seedNames = BuildSimilarSeedArtistNames(Favorites);
                var seedIds = await ResolveSimilarSeedIdsAsync(service, seedNames).ConfigureAwait(true);
                if (generation != _serviceGeneration || !IsYandexAuthorized)
                {
                    return;
                }

                if (seedIds.Count == 0)
                {
                    var waveTracks = await service.GetWaveTracksAsync("user:onyourwave", 12)
                        .ConfigureAwait(true);
                    if (generation != _serviceGeneration || !IsYandexAuthorized)
                    {
                        return;
                    }

                    seedIds = await ResolveSimilarSeedIdsAsync(
                            service,
                            BuildSimilarSeedArtistNames(waveTracks))
                        .ConfigureAwait(true);
                    if (generation != _serviceGeneration || !IsYandexAuthorized)
                    {
                        return;
                    }
                }

                var result = new List<VkAudioTrack>();
                if (seedIds.Count > 0)
                {
                    var lists = await Task.WhenAll(
                            seedIds.Select(seed => service.GetSimilarArtistsAsync(seed.Id, 12)))
                        .ConfigureAwait(true);
                    if (generation != _serviceGeneration || !IsYandexAuthorized)
                    {
                        return;
                    }

                    var similarArtistIds = new List<long>();
                    var seenArtists = new HashSet<long>();
                    var maxCount = lists.Length == 0 ? 0 : lists.Max(list => list.Count);
                    var seedSet = seedIds.Select(seed => seed.Id).ToHashSet();
                    for (var index = 0; index < maxCount && similarArtistIds.Count < 8; index++)
                    {
                        foreach (var list in lists)
                        {
                            if (index >= list.Count)
                            {
                                continue;
                            }

                            var artist = list[index];
                            if (seedSet.Contains(artist.Id) || !seenArtists.Add(artist.Id))
                            {
                                continue;
                            }

                            similarArtistIds.Add(artist.Id);
                            if (similarArtistIds.Count >= 8)
                            {
                                break;
                            }
                        }
                    }

                    if (similarArtistIds.Count > 0)
                    {
                        var trackLists = await Task.WhenAll(
                                similarArtistIds.Select(LoadSimilarArtistTracksSafeAsync))
                            .ConfigureAwait(true);
                        if (generation != _serviceGeneration || !IsYandexAuthorized)
                        {
                            return;
                        }

                        var seenTracks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var maxTracks = trackLists.Length == 0
                            ? 0
                            : trackLists.Max(list => list.Count);
                        for (var index = 0; index < maxTracks && result.Count < 16; index++)
                        {
                            foreach (var list in trackLists)
                            {
                                if (index >= list.Count)
                                {
                                    continue;
                                }

                                var track = list[index];
                                if (track.Id <= 0)
                                {
                                    continue;
                                }

                                var key = string.IsNullOrWhiteSpace(track.Key)
                                    ? track.Id.ToString(CultureInfo.InvariantCulture)
                                    : track.Key;
                                if (!seenTracks.Add(key))
                                {
                                    continue;
                                }

                                result.Add(track);
                                if (result.Count >= 16)
                                {
                                    break;
                                }
                            }
                        }
                    }
                }

                // Если похожие исполнители не дали треков, показываем волну по вкусу.
                if (result.Count == 0)
                {
                    var fallback = await service.GetWaveTracksAsync("user:onyourwave", 16)
                        .ConfigureAwait(true);
                    if (generation != _serviceGeneration || !IsYandexAuthorized)
                    {
                        return;
                    }

                    var seenFallback = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var track in fallback)
                    {
                        if (track.Id <= 0)
                        {
                            continue;
                        }

                        var key = string.IsNullOrWhiteSpace(track.Key)
                            ? track.Id.ToString(CultureInfo.InvariantCulture)
                            : track.Key;
                        if (seenFallback.Add(key))
                        {
                            result.Add(track);
                            if (result.Count >= 16)
                            {
                                break;
                            }
                        }
                    }
                }

                if (result.Count > 0)
                {
                    _yandexSimilarTracksSnapshot.Clear();
                    _yandexSimilarTracksSnapshot.AddRange(result);
                    _yandexSimilarTracksSeedText = seedIds.Count > 0
                        ? string.Join(", ", seedIds.Select(seed => seed.Name))
                        : "ваши любимые треки";
                    if (IsYandexService)
                    {
                        ReplaceAllItems(SimilarTracks, result);
                        _similarTracksSeedText = _yandexSimilarTracksSeedText;
                        OnPropertyChanged(nameof(SimilarTracksSeedText));
                        OnPropertyChanged(nameof(HasSimilarTracks));
                                    }

                    _yandexSimilarLoaded = true;
                }
            }
        }
        catch (Exception)
        {
            // Блоки «Релизы» и «Похоже на» необязательны: при сбое просто не показываем их.
        }
        finally
        {
            _yandexDiscoverLoading = false;
        }
    }

    private static async Task<List<(long Id, string Name)>> ResolveSimilarSeedIdsAsync(
        YandexMusicService service,
        IEnumerable<string> seedNames)
    {
        var seedIds = new List<(long Id, string Name)>();
        foreach (var seedName in seedNames)
        {
            var artistIdText = await service.FindArtistIdAsync(seedName).ConfigureAwait(false);
            if (long.TryParse(artistIdText, out var seedId)
                && seedId > 0
                && seedIds.All(seed => seed.Id != seedId))
            {
                seedIds.Add((seedId, seedName));
            }
        }

        return seedIds;
    }

    private async Task<IReadOnlyList<VkAudioTrack>> LoadSimilarArtistTracksSafeAsync(long artistId)
    {
        var service = _yandexService;
        if (service is null || artistId <= 0)
        {
            return Array.Empty<VkAudioTrack>();
        }

        try
        {
            return await service.GetArtistTracksAsync(artistId, 4).ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            return Array.Empty<VkAudioTrack>();
        }
    }

    private static List<string> BuildSimilarSeedArtistNames(IEnumerable<VkAudioTrack> tracks)    {
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in tracks)
        {
            var raw = !string.IsNullOrWhiteSpace(track.Artist) ? track.Artist : track.DisplayArtist;
            foreach (var name in raw.Split(
                         ',',
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (name.Length == 0 || name == "Неизвестный исполнитель")
                {
                    continue;
                }

                counts[name] = counts.TryGetValue(name, out var count) ? count + 1 : 1;
            }
        }

        return counts
            .OrderByDescending(pair => pair.Value)
            .ThenBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => pair.Key)
            .Take(3)
            .ToList();
    }

    private async Task LoadYandexRecommendationsAsync()
    {
        if (!IsYandexAuthorized || _yandexService is null || _recommendationsLoading)
        {
            return;
        }

        _recommendationsLoading = true;
        var recommendationGeneration = _serviceGeneration;
        ErrorText = string.Empty;
        StatusText = "Собираем миксы Яндекс Музыки…";
        try
        {
            var service = _yandexService;
            var stations = new[]
            {
                "user:onyourwave",
                "mood:happy",
                "mood:calm",
                "mood:discovery",
                "mood:energetic",
                "mood:sad",
                "mood:romantic",
                "mood:party",
                "genre:pop",
                "genre:rock",
            };

            // Показываем каждую подборку сразу, как только пришла первая
            // страница станции, не дожидаясь остальных.
            var results = new IReadOnlyList<VkAudioTrack>?[stations.Length];

            void Publish()
            {
                var categories = new List<MusicRecommendation>();
                for (var i = 0; i < stations.Length; i++)
                {
                    if (results[i] is { } tracks)
                    {
                        AddRecommendation(categories, $"Микс #{categories.Count + 1}", tracks);
                    }
                }

                // Если часть станций не ответила, всё равно показываем 10 подборок:
                // добираем их из уже полученных треков.
                if (categories.Count < 10)
                {
                    var combined = MergeUniqueTracks(
                        results.Where(item => item is not null).Select(item => item!).ToArray());
                    var slices = SplitForRecommendations(combined, 10);
                    for (var i = 0; i < slices.Count && categories.Count < 10; i++)
                    {
                        AddRecommendation(categories, $"Микс #{categories.Count + 1}", slices[i]);
                    }
                }

                _ = RunOnUiThreadAsync(() =>
                {
                    if (recommendationGeneration != _serviceGeneration || !IsYandexService)
                    {
                        return;
                    }

                    Replace(Recommendations, categories);
                    SaveRecommendationsSnapshot();
                    _recommendationsLoaded = categories.Count > 0;
                    OnPropertyChanged(nameof(HasRecommendations));
                });
            }

            var pending = stations
                .Select((item, index) => (
                    Index: index,
                    Task: service.GetWaveTracksAsync(
                        item,
                        10,
                        partial =>
                        {
                            results[index] = partial;
                            Publish();
                        })))
                .ToList();

            while (pending.Count > 0)
            {
                var completed = await Task
                    .WhenAny(pending.Select(entry => entry.Task))
                    .ConfigureAwait(true);
                var entry = pending.First(item => ReferenceEquals(item.Task, completed));
                pending.Remove(entry);

                try
                {
                    results[entry.Index] = await entry.Task.ConfigureAwait(true);
                }
                catch (Exception)
                {
                    results[entry.Index] = Array.Empty<VkAudioTrack>();
                }

                if (recommendationGeneration != _serviceGeneration || !IsYandexService)
                {
                    return;
                }

                Publish();
            }

            StatusText = Recommendations.Count > 0
                ? "Миксы готовы."
                : "Нет миксов.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось загрузить миксы: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            _recommendationsLoading = false;
        }
    }

    private static void AddRecommendation(
        List<MusicRecommendation> categories,
        string title,
        IReadOnlyList<VkAudioTrack> tracks)
    {
        var unique = new List<VkAudioTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var track in tracks)
        {
            if (!string.IsNullOrWhiteSpace(track.Key) && seen.Add(track.Key))
            {
                unique.Add(track);
                if (unique.Count >= 20)
                {
                    break;
                }
            }
        }

        if (unique.Count == 0)
        {
            return;
        }

        var artists = unique
            .Select(track => track.Artist)
            .Where(artist => !string.IsNullOrWhiteSpace(artist))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var visible = artists.Take(2).ToList();
        var more = Math.Max(0, artists.Count - visible.Count);
        var subtitle = string.Join(", ", visible) + (more > 0 ? $" и ещё {more}" : string.Empty);
        if (subtitle.Length == 0)
        {
            subtitle = $"{unique.Count} треков";
        }

        categories.Add(new MusicRecommendation(
            title,
            subtitle,
            unique[0].CardThumbUrl ?? unique[0].ThumbUrl,
            unique));
    }

    private void OpenRecommendation(MusicRecommendation? recommendation)
    {
        if (recommendation is null || recommendation.Tracks.Count == 0)
        {
            return;
        }

        // Микс можно открыть и с «Главной»: переключаемся на раздел «Миксы»,
        // чтобы детальная страница подборки стала видимой.
        if (_activeSection != "recommendations")
        {
            SetActiveSection("recommendations");
        }

        SelectedRecommendation = recommendation;
        IsRecommendationOpen = true;
        SyncCurrentTrackHighlight();
    }

    private void BackToRecommendations()
    {
        IsRecommendationOpen = false;
        SelectedRecommendation = null;
    }

    private void SelectSection(string? key)
    {
        if (key is not ("home" or "favorites" or "pinned" or "playlists" or "friends" or "recommendations" or "top100"))
        {
            return;
        }

        SetActiveSection(key);
    }

    private void UpdateSectionSelection()
    {
        _homeSection.IsSelected = _activeSection == "home";
        _favoritesSection.IsSelected = _activeSection == "favorites";
        _pinnedSection.IsSelected = _activeSection == "pinned";
        _playlistsSection.IsSelected = _activeSection == "playlists";
        _friendsSection.IsSelected = _activeSection == "friends";
        _recommendationsSection.IsSelected = _activeSection == "recommendations";
        _top100Section.IsSelected = _activeSection == "top100";
    }

    private void Logout()
    {
        if (IsYandexService)
        {
            LogoutYandex();
            return;
        }

        LogoutInternal(string.Empty);
    }

    private void LogoutYandex()
    {
        _serviceGeneration++;
        _favoritesGeneration++;
        _playlistGeneration++;
        _searchGeneration++;
        IsSearchingTracks = false;
        _settings.YandexApiKey = string.Empty;
        _settings.YandexTokenProtected = string.Empty;
        _settings.YandexUserId = 0;
        _settings.YandexUserName = string.Empty;
        _settings.ResumeTrackJson = string.Empty;
        _settings.ResumePositionSeconds = 0;
        Save();

        _yandexService = null;
        _yandexSnapshotReady = false;
        _yandexUserCache = null;
        _yandexFavoritesSnapshot.Clear();
        _yandexPlaylistsSnapshot.Clear();
        IsLibraryLoading = false;
        YandexApiKeyInput = string.Empty;
        IsYandexManualTokenVisible = false;
        _favoritesSeen.Clear();
        _favoritesCache.Clear();
        _favoritesCacheSeen.Clear();
        Favorites.Clear();
        Playlists.Clear();
        SearchResults.Clear();
        PlaylistTracks.Clear();
        TrackRows.Clear();
        SearchRows.Clear();
        _filterTimer.Stop();
        _suggestionSuppressedFor = null;
        _suggestionsMayOpen = false;
        _suggestionsDirty = false;
        LibraryFilter = string.Empty;
        ClearSearchSuggestions();
        ClearFavoriteOverlays();
        _favoriteTogglesInFlight.Clear();
        Top100.Clear();
        TopGenres.Clear();
        TopAlbums.Clear();
        _mainTop100Tracks.Clear();
        _selectedTopGenre = null;
        Recommendations.Clear();
        OnPropertyChanged(nameof(HasRecommendations));
        _yandexRecommendationsSnapshot.Clear();
        Releases.Clear();
        SimilarTracks.Clear();
        _yandexSimilarTracksSnapshot.Clear();
        _yandexSimilarTracksSeedText = string.Empty;
        _yandexReleasesLoaded = false;
        _yandexSimilarLoaded = false;
        _similarTracksSeedText = string.Empty;
        _yandexFavoritesTotal = 0;
        OnPropertyChanged(nameof(HasSimilarTracks));
        OnPropertyChanged(nameof(IsReleasesVisible));
        OnPropertyChanged(nameof(SimilarTracksSeedText));
        MixTracks.Clear();
        _top100Loaded = false;
        _top100GenresLoaded = false;
        _top100AlbumsLoaded = false;
        _recommendationsLoaded = false;
        IsRecommendationOpen = false;
        SelectedRecommendation = null;
        OnPropertyChanged(nameof(ShowTopAlbumsEmpty));
        OnPropertyChanged(nameof(IsTopGenreSelected));
        OnPropertyChanged(nameof(ShowTop100Empty));
        OnPropertyChanged(nameof(HasRecommendations));
        OnPropertyChanged(nameof(HasMixTracks));
        _playlistsRaw.Clear();
        _loaded = false;
        SelectedPlaylist = null;
        IsPlaylistOpen = false;
        SetYandexAuthorized(false);
        User = null;
        Player.Stop();
        StatusText = string.Empty;
        ErrorText = string.Empty;
        YandexAuthStatus = "Вы вышли из Яндекс Музыки.";
    }

    private void LogoutInternal(string message, bool clearSavedSession = false)
    {
        _favoritesGeneration++;
        _playlistGeneration++;
        _searchGeneration++;
        IsSearchingTracks = false;
        _friendsLoaded = false;
        _friendsLoading = false;
        _settings.VkTokenProtected = string.Empty;
        _settings.VkUserId = 0;
        _settings.VkUserName = string.Empty;
        _vkFavoritesTotal = 0;
        _settings.ResumeTrackJson = string.Empty;
        _settings.ResumePositionSeconds = 0;
        if (clearSavedSession)
        {
            _settings.VkOAuthProtected = string.Empty;
            _settings.VkOAuthSavedAt = string.Empty;
        }

        _service = new VkMusicService(string.Empty, _clientKind, _apiMode);
        _serviceGeneration++;
        Save();
        OnPropertyChanged(nameof(HasSavedVkSession));
        OnPropertyChanged(nameof(SavedVkSessionText));

        _favoritesCache.Clear();
        _favoritesCacheSeen.Clear();
        _favoritesCacheLoaded = false;
        _favoritesCacheTask = null;
        Favorites.Clear();
        Playlists.Clear();
        SearchResults.Clear();
        PlaylistTracks.Clear();
        SearchRows.Clear();
        TrackRows.Clear();
        _filterTimer.Stop();
        _suggestionSuppressedFor = null;
        _suggestionsMayOpen = false;
        _suggestionsDirty = false;
        LibraryFilter = string.Empty;
        ClearSearchSuggestions();
        ClearFavoriteOverlays();
        _favoriteTogglesInFlight.Clear();
        MixTracks.Clear();
        Recommendations.Clear();
        OnPropertyChanged(nameof(HasRecommendations));
        _vkRecommendationsSnapshot.Clear();
        _vkSimilarTracksSnapshot.Clear();
        _vkSimilarLoading = false;
        if (IsVkService)
        {
            SimilarTracks.Clear();
            _similarTracksSeedText = string.Empty;
            OnPropertyChanged(nameof(HasSimilarTracks));
            OnPropertyChanged(nameof(SimilarTracksSeedText));
            }
        _recommendationsLoaded = false;
        IsRecommendationOpen = false;
        SelectedRecommendation = null;
        Friends.Clear();
        FriendFavorites.Clear();
        FriendPlaylists.Clear();
        FriendPlaylistTracks.Clear();
        _artistGeneration++;
        IsArtistOpen = false;
        SelectedArtist = null;
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();
        Player.Stop();
        User = null;
        _userName = string.Empty;
        _vkUserCache = null;
        _vkSnapshotReady = false;
        _vkFavoritesSnapshot.Clear();
        _vkPlaylistsSnapshot.Clear();
        IsLibraryLoading = false;
        IsAuthorized = false;
        _loaded = false;
        SelectedPlaylist = null;
        IsPlaylistOpen = false;
        SelectedFriend = null;
        SelectedFriendPlaylist = null;
        IsFriendOpen = false;
        IsFriendPlaylistOpen = false;
        StatusText = string.Empty;
        ErrorText = message;
        OnPropertyChanged(nameof(HasFriends));
        OnPropertyChanged(nameof(HasFriendFavorites));
        OnPropertyChanged(nameof(HasFriendPlaylists));
        OnPropertyChanged(nameof(HasFavorites));
        OnPropertyChanged(nameof(HasPlaylists));
        OnPropertyChanged(nameof(HasMixTracks));
        OnPropertyChanged(nameof(HasVisibleFavorites));
        OnPropertyChanged(nameof(HasVisiblePlaylists));
        OnPropertyChanged(nameof(HasVisiblePlaylistTracks));
        OnPropertyChanged(nameof(FavoritesEmptyText));
        OnPropertyChanged(nameof(PlaylistsEmptyText));
        OnPropertyChanged(nameof(PlaylistTracksEmptyText));
        OnPropertyChanged(nameof(SearchEmptyText));
    }

    public void SaveVolume(double value)
    {
        _settings.MusicVolume = Math.Clamp(value, 0, 100);
        _volumeSaveTimer.Stop();
        _volumeSaveTimer.Start();
    }

    /// <summary>Применяет сохранённую громкость микшера к новым аудиосессиям.</summary>
    public void SyncMixerVolume() => ProcessAudioVolume.Synchronize(_settings);

    public void ClearPlaybackState()
    {
        _settings.ResumeTrackJson = string.Empty;
        _settings.ResumePositionSeconds = 0;
        SaveSettings();
    }

    public void SavePlaybackState()
    {
        if (!_settings.ResumePlayback || Player.Current is not { } current)
        {
            return;
        }

        try
        {
            // Сохраняем идентичность трека и обложку, без тяжёлых
            // служебных данных, которые не нужны для восстановления.
            var snapshot = new VkAudioTrack
            {
                Id = current.Id,
                OwnerId = current.OwnerId,
                Artist = current.Artist,
                Title = current.Title,
                Duration = current.Duration,
                Service = current.Service,
                AccessKey = current.AccessKey,
                Album = current.Album,
                MainArtists = current.MainArtists,
                HasLyrics = current.HasLyrics,
                IsExplicit = current.IsExplicit,
                IsExplicitLegacy = current.IsExplicitLegacy,
                IsLocalDownload = current.IsLocalDownload,
            };
            _settings.ResumeTrackJson = JsonSerializer.Serialize(snapshot);
            var position = Player.SavedPositionSeconds;
            if (!double.IsFinite(position) || position < 0)
            {
                position = 0;
            }

            var duration = Player.DurationSeconds > 0
                ? Player.DurationSeconds
                : current.Duration;
            if (duration > 5)
            {
                position = Math.Min(position, duration - 3);
            }

            _settings.ResumePositionSeconds = Math.Max(0, position);
        }
        catch (Exception)
        {
            // Сохранение позиции не должно мешать выходу.
        }
    }

    public bool TryRestorePlaybackState(bool pause = true)
    {
        if (!_settings.ResumePlayback
            || string.IsNullOrWhiteSpace(_settings.ResumeTrackJson)
            || Player.Current is not null)
        {
            return false;
        }

        try
        {
            var json = _settings.ResumeTrackJson;
            var hasSavedService = json.Contains("\"service\"", StringComparison.OrdinalIgnoreCase);
            var track = JsonSerializer.Deserialize<VkAudioTrack>(json);
            if (track is null || track.Id <= 0)
            {
                _settings.ResumeTrackJson = string.Empty;
                _settings.ResumePositionSeconds = 0;
                return false;
            }

            if (!hasSavedService)
            {
                // Старые сохранения не содержали сервис — берём текущий.
                track.Service = string.Equals(
                    _settings.MusicService,
                    "yandex",
                    StringComparison.OrdinalIgnoreCase)
                    ? "yandex"
                    : "vk";
            }
            // Ссылка из прошлой сессии могла истечь — получаем свежую.
            track.Url = string.Empty;
            track.IsCensored = CensorBypassService.LooksCensored(
                track.Title,
                track.Album?.Title);
            var position = _settings.ResumePositionSeconds;
            if (!double.IsFinite(position) || position < 0)
            {
                position = 0;
            }

            if (track.Duration > 5)
            {
                position = Math.Min(position, track.Duration - 3);
            }

            Player.PlayResumedTrack(track, position, pause);
            return true;
        }
        catch (Exception)
        {
            // Повреждённая запись не должна мешать запуску.
            _settings.ResumeTrackJson = string.Empty;
            _settings.ResumePositionSeconds = 0;
            return false;
        }
    }

    public void SaveSettings() => Save();

    private void Save()
    {
        try
        {
            SettingsStore.Save(_settings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _journal.Warn("Не удалось сохранить настройки VK: " + ex.Message);
        }
    }

    private void Replace<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        var list = items as ICollection<T> ?? items.ToList();
        if (target is RangeObservableCollection<T> range)
        {
            var buffer = new List<T>(list.Count);
            foreach (var item in list)
            {
                if (item is VkAudioTrack track)
                {
                    track.IsFavorite = IsTrackFavorite(track);
                }

                buffer.Add(item);
            }

            range.ReplaceAll(buffer);
            return;
        }

        target.Clear();
        foreach (var item in list)
        {
            if (item is VkAudioTrack track)
            {
                track.IsFavorite = IsTrackFavorite(track);
            }

            target.Add(item);
        }
    }

    private static void ReplaceAllItems<T>(ObservableCollection<T> target, IEnumerable<T> items)
    {
        if (target is RangeObservableCollection<T> range)
        {
            range.ReplaceAll(items);
            return;
        }

        var buffer = items as IReadOnlyList<T> ?? new List<T>(items);
        target.Clear();
        for (var i = 0; i < buffer.Count; i++)
        {
            target.Add(buffer[i]);
        }
    }

    public bool HasFavorites => Favorites.Count > 0;
    public bool HasPlaylists => Playlists.Count > 0;
    public bool HasPlaylistTracks => PlaylistTracks.Count > 0;
}

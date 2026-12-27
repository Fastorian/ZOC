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
    public async Task<string> GetPlaybackFileAsync(
        VkAudioTrack track,
        IProgress<double>? progress,
        CancellationToken cancellationToken)
    {
        if (IsYandexTrack(track))
        {
            // Для Яндекс-трека сначала получаем свежую прямую ссылку,
            // иначе VK-загрузчик может получить пустой URL. Если ссылка уже
            // получена и это чистая VK-версия, повторный поиск не нужен.
            // EnsurePlayable уже вызывался при старте трека. Повторяем только
            // если прямой ссылки нет (например, после восстановления сессии).
            if (string.IsNullOrWhiteSpace(track.Url))
            {
                track = await EnsurePlayableAsync(track, cancellationToken).ConfigureAwait(true);
            }
        }

        return await _service
            .PreparePlaybackFileAsync(track, progress, cancellationToken)
            .ConfigureAwait(true);
    }

    private async Task OpenYandexArtistAsync(
        VkAudioTrack track,
        string? explicitArtistName,
        long knownArtistId = 0)
    {
        if (_yandexService is null)
        {
            return;
        }

        var artistName = string.IsNullOrWhiteSpace(explicitArtistName)
            ? ResolveArtistName(track)
            : explicitArtistName.Trim();
        var generation = ++_artistGeneration;
        SelectedArtist = new VkArtistInfo { Name = artistName };
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();
        OnPropertyChanged(nameof(HasArtistTracks));
        OnPropertyChanged(nameof(HasArtistPlaylists));
        OnPropertyChanged(nameof(HasArtistAlbums));
        IsArtistOpen = true;
        IsArtistLoading = true;
        StatusText = "Ищем исполнителя в Яндекс Музыке…";
        try
        {
            var found = knownArtistId > 0
                ? await _yandexService.GetArtistInfoAsync(knownArtistId).ConfigureAwait(true)
                : null;
            found ??= await _yandexService.SearchArtistAsync(artistName)
                .ConfigureAwait(true);
            if (generation != _artistGeneration)
            {
                return;
            }

            if (found is null)
            {
                StatusText = "Исполнитель не найден.";
                return;
            }

            // Если у Яндекса нет фото, берём его из VK.
            if (string.IsNullOrWhiteSpace(found.PhotoUrl) && IsAuthorized)
            {
                try
                {
                    var vk = await _service.SearchArtistAsync(found.Name).ConfigureAwait(true);
                    if (vk is not null)
                    {
                        found.PhotoUrl ??= vk.PhotoUrl;
                        found.BannerUrl ??= vk.BannerUrl ?? vk.PhotoUrl;
                        found.Description ??= vk.Description;
                    }
                }
                catch (Exception)
                {
                    // Фото необязательно.
                }
            }

            if (generation != _artistGeneration)
            {
                return;
            }

            SelectedArtist = found;
            var artistId = long.TryParse(found.Id, out var parsedId) ? parsedId : 0;
            var albumsTask = _yandexService.GetArtistAlbumsAsync(artistId);
            var tracks = await _yandexService.GetArtistTracksAsync(artistId)
                .ConfigureAwait(true);
            if (generation != _artistGeneration)
            {
                return;
            }

            IReadOnlyList<VkAudioAlbum> albums = Array.Empty<VkAudioAlbum>();
            try
            {
                albums = await albumsTask.ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Альбомы необязательны — треки уже загружены.
            }

            if (generation != _artistGeneration)
            {
                return;
            }

            Replace(ArtistTracks, tracks);
            FillArtistAlbums(albums, tracks);
            Player.SyncCurrentFlags(ArtistTracks);
            OnPropertyChanged(nameof(HasArtistTracks));
            OnPropertyChanged(nameof(HasArtistPlaylists));
            OnPropertyChanged(nameof(HasArtistAlbums));
            StatusText = tracks.Count == 0
                ? "У исполнителя нет треков."
                : $"Треков: {tracks.Count}.";
        }
        catch (Exception ex)
        {
            ErrorText = "Яндекс Музыка: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            if (generation == _artistGeneration)
            {
                IsArtistLoading = false;
            }
        }
    }

    private void FillArtistAlbums(
        IReadOnlyList<VkAudioAlbum>? albums,
        IReadOnlyList<VkAudioTrack> tracks)
    {
        var list = (albums ?? Array.Empty<VkAudioAlbum>())
            .Where(album => album.Id > 0)
            .GroupBy(album => album.Id)
            .Select(group => group.First())
            .ToList();
        if (list.Count == 0)
        {
            list = tracks
                .Select(track => track.Album)
                .Where(album => album is { Id: > 0 })
                .Select(album => album!)
                .GroupBy(album => album.Id)
                .Select(group => group.First())
                .ToList();
        }

        Replace(ArtistAlbums, list);
        OnPropertyChanged(nameof(HasArtistAlbums));
    }

    private void BackFromArtist()
    {
        _artistGeneration++;
        IsArtistOpen = false;
        IsArtistLoading = false;
        SelectedArtist = null;
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();
        OnPropertyChanged(nameof(HasArtistTracks));
        OnPropertyChanged(nameof(HasArtistPlaylists));
        OnPropertyChanged(nameof(HasArtistAlbums));
    }

    public async Task OpenArtistAsync(VkAudioTrack? track, string? explicitArtistName = null)
    {
        if (track is null)
        {
            return;
        }

        // Открываем страницу музыки, даже если клик пришёл из мини-плеера
        // на другой вкладке.
        _showMusicPage?.Invoke();
        IsPlaylistOpen = false;
        IsFriendPlaylistOpen = false;

        if (IsYandexTrack(track))
        {
            await OpenYandexArtistAsync(track, explicitArtistName);
            return;
        }

        var artistName = string.IsNullOrWhiteSpace(explicitArtistName)
            ? ResolveArtistName(track)
            : explicitArtistName.Trim();
        var generation = ++_artistGeneration;
        SelectedArtist = new VkArtistInfo
        {
            Name = artistName,
        };
        ArtistTracks.Clear();
        ArtistPlaylists.Clear();
        ArtistAlbums.Clear();
        OnPropertyChanged(nameof(HasArtistTracks));
        OnPropertyChanged(nameof(HasArtistPlaylists));
        OnPropertyChanged(nameof(HasArtistAlbums));
        IsArtistOpen = true;
        IsArtistLoading = true;

        try
        {
            VkArtistInfo? artist = null;
            try
            {
                artist = await _service.SearchArtistAsync(artistName).ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Поиск треков ниже всё равно попробует найти исполнителя по имени.
            }

            if (generation != _artistGeneration)
            {
                return;
            }

            if (artist is not null)
            {
                // Если VK не отдал фото, ищем его в Яндексе.
                if (string.IsNullOrWhiteSpace(artist.PhotoUrl)
                    && IsYandexAuthorized
                    && _yandexService is not null)
                {
                    try
                    {
                        var yandexArtist = await _yandexService
                            .SearchArtistAsync(artistName)
                            .ConfigureAwait(true);
                        if (yandexArtist is not null)
                        {
                            artist.PhotoUrl ??= yandexArtist.PhotoUrl;
                            artist.BannerUrl ??= yandexArtist.BannerUrl ?? yandexArtist.PhotoUrl;
                            artist.Description ??= yandexArtist.Description;
                        }
                    }
                    catch (Exception)
                    {
                        // Фото необязательно.
                    }
                }

                artist.BannerUrl ??= artist.PhotoUrl ?? SelectedArtist?.BannerUrl;
                artist.PhotoUrl ??= SelectedArtist?.PhotoUrl;
                artist.Name = string.IsNullOrWhiteSpace(artist.Name) ? artistName : artist.Name;
                SelectedArtist = artist;
            }
            else if (IsYandexAuthorized && _yandexService is not null)
            {
                try
                {
                    var yandexArtist = await _yandexService
                        .SearchArtistAsync(artistName)
                        .ConfigureAwait(true);
                    if (yandexArtist is not null)
                    {
                        SelectedArtist = yandexArtist;
                    }
                }
                catch (Exception)
                {
                    // Остаётся буква-заглушка.
                }
            }

            if (generation != _artistGeneration)
            {
                return;
            }

            var tracksTask = _service.GetArtistTracksAsync(artist?.Id ?? "", artistName, 100, 0);
            var playlistsTask = _service.GetArtistPlaylistsAsync(artistName, artist?.Id ?? "");
            IReadOnlyList<VkAudioTrack> tracks = Array.Empty<VkAudioTrack>();
            IReadOnlyList<VkPlaylist> playlists = Array.Empty<VkPlaylist>();
            try
            {
                tracks = await tracksTask.ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Оставляем пустой список треков.
            }

            try
            {
                playlists = await playlistsTask.ConfigureAwait(true);
            }
            catch (Exception)
            {
                // Оставляем пустой список плейлистов.
            }

            if (generation != _artistGeneration)
            {
                return;
            }

            Replace(ArtistTracks, tracks);
            Replace(ArtistPlaylists, playlists);
            FillArtistAlbums(null, tracks);
            Player.SyncCurrentFlags(ArtistTracks);
            OnPropertyChanged(nameof(HasArtistTracks));
            OnPropertyChanged(nameof(HasArtistPlaylists));
            OnPropertyChanged(nameof(HasArtistAlbums));
        }
        catch (Exception)
        {
            if (generation == _artistGeneration)
            {
                ArtistTracks.Clear();
                ArtistPlaylists.Clear();
                ArtistAlbums.Clear();
                OnPropertyChanged(nameof(HasArtistTracks));
                OnPropertyChanged(nameof(HasArtistPlaylists));
                OnPropertyChanged(nameof(HasArtistAlbums));
            }
        }
        finally
        {
            if (generation == _artistGeneration)
            {
                IsArtistLoading = false;
            }
        }
    }

    private static string ResolveArtistName(VkAudioTrack track)
    {
        var main = track.MainArtists?
            .FirstOrDefault(artist => !string.IsNullOrWhiteSpace(artist.Name))?
            .Name;
        var name = !string.IsNullOrWhiteSpace(main) ? main : track.Artist;
        if (string.IsNullOrWhiteSpace(name))
        {
            return "Исполнитель";
        }

        foreach (var separator in new[] { ",", "&", " feat.", " feat ", " при уч." })
        {
            var index = name.IndexOf(separator, StringComparison.OrdinalIgnoreCase);
            if (index > 0)
            {
                name = name[..index];
                break;
            }
        }

        return name.Trim();
    }

    public IReadOnlyList<VkAudioTrack> EditorFavorites => Favorites;

    public async Task<IReadOnlyList<VkAudioTrack>> SearchForEditorAsync(string query)
    {
        if (IsYandexService && _yandexService is not null)
        {
            return await _yandexService.SearchAsync(query).ConfigureAwait(true);
        }

        return await _service.SearchAsync(query, 50).ConfigureAwait(true);
    }

    public async Task<IReadOnlyList<VkAudioTrack>> GetPlaylistTracksForEditorAsync(VkPlaylist playlist)
    {
        if (IsYandexService && _yandexService is not null)
        {
            return await _yandexService.GetPlaylistTracksAsync(playlist).ConfigureAwait(true);
        }

        return await LoadAllVkPlaylistTracksAsync(playlist).ConfigureAwait(true);
    }

    private async Task<IReadOnlyList<VkAudioTrack>> LoadAllVkPlaylistTracksAsync(
        VkPlaylist playlist)
    {
        var all = new List<VkAudioTrack>();
        var offset = 0;
        for (var pageIndex = 0; pageIndex < 100; pageIndex++)
        {
            var page = await _service
                .GetPlaylistTracksAsync(playlist, 100, offset)
                .ConfigureAwait(true);
            if (page.Count == 0)
            {
                break;
            }

            var before = all.Count;
            all.AddRange(page);
            if (all.Count == before)
            {
                break;
            }

            offset += page.Count;
            if (all.Count >= 5000)
            {
                break;
            }

            await Task.Delay(150).ConfigureAwait(true);
        }

        return all;
    }

    private bool IsPlaylistInLibrary(VkPlaylist playlist)
    {
        if (playlist is null)
        {
            return false;
        }

        return _playlistsRaw.Any(item =>
            (item.OwnerId == playlist.OwnerId && item.Id == playlist.Id)
            || (item.Original is not null
                && item.Original.OwnerId == playlist.OwnerId
                && item.Original.PlaylistId == playlist.Id)
            || (!string.IsNullOrWhiteSpace(item.Title)
                && string.Equals(
                    item.Title.Trim(),
                    playlist.Title.Trim(),
                    StringComparison.OrdinalIgnoreCase)
                && (playlist.Count <= 0 || item.Count == playlist.Count)));
    }

    private void RefreshFriendPlaylistLibraryFlags()
    {
        foreach (var playlist in FriendPlaylists)
        {
            playlist.IsInUserLibrary = IsPlaylistInLibrary(playlist);
        }

        if (SelectedFriendPlaylist is not null)
        {
            SelectedFriendPlaylist.IsInUserLibrary = IsPlaylistInLibrary(SelectedFriendPlaylist);
        }

        if (SelectedPlaylist is not null)
        {
            SelectedPlaylist.IsInUserLibrary = IsPlaylistInLibrary(SelectedPlaylist);
        }

        OnPropertyChanged(nameof(CanAddFriendPlaylist));
        OnPropertyChanged(nameof(IsFriendPlaylistInLibrary));
        OnPropertyChanged(nameof(CanAddSelectedPlaylist));
    }

    /// <summary>
    /// Убирает чужой (сохранённый по подписке) плейлист из раздела
    /// «Плейлисты». Свои плейлисты удаляются через редактор.
    /// </summary>
    public async Task<bool> RemovePlaylistFromLibraryAsync(VkPlaylist? playlist)
    {
        if (!IsLibraryAuthorized || playlist is null || playlist.IsOwn || _addingPlaylist)
        {
            return false;
        }

        var answer = MessageBox.Show(
            "Вы действительно хотите удалить плейлист?",
            "Удаление плейлиста",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return false;
        }

        if (!IsVkService)
        {
            ErrorText = "Отписаться можно только от плейлиста VK.";
            return false;
        }

        _addingPlaylist = true;
        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Удаляю плейлист…";
        try
        {
            var removed = await _service
                .UnfollowPlaylistAsync(playlist, _settings.VkUserId)
                .ConfigureAwait(true);
            if (!removed)
            {
                ErrorText = "VK не подтвердил отписку от плейлиста. Попробуйте ещё раз.";
                StatusText = string.Empty;
                return false;
            }

            _playlistsRaw.RemoveAll(item =>
                ReferenceEquals(item, playlist)
                || (item.OwnerId == playlist.OwnerId && item.Id == playlist.Id));
            _vkPlaylistsSnapshot.RemoveAll(item =>
                ReferenceEquals(item, playlist)
                || (item.OwnerId == playlist.OwnerId && item.Id == playlist.Id));
            if (SelectedPlaylist is not null
                && (ReferenceEquals(SelectedPlaylist, playlist)
                    || (SelectedPlaylist.OwnerId == playlist.OwnerId
                        && SelectedPlaylist.Id == playlist.Id)))
            {
                IsPlaylistOpen = false;
                SelectedPlaylist = null;
            }

            ApplyPlaylistOrder();
            _vkPlaylistsSnapshot.Clear();
            _vkPlaylistsSnapshot.AddRange(_playlistsRaw);
            _vkSnapshotReady = true;
            RefreshFriendPlaylistLibraryFlags();
            OnPropertyChanged(nameof(CanAddSelectedPlaylist));
            StatusText = $"Плейлист «{playlist.Title}» удалён из раздела «Плейлисты».";
            Save();
            return true;
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Войдите заново."
                : "Сессия VK истекла. Войдите заново.");
            return false;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось удалить плейлист: " + ex.Message;
            StatusText = string.Empty;
            return false;
        }
        finally
        {
            _addingPlaylist = false;
            IsBusy = false;
        }
    }

    private async Task ReloadVkPlaylistsAsync()
    {
        var userId = _settings.VkUserId;
        var playlists = await _service.GetPlaylistsAsync(userId).ConfigureAwait(true);
        var userFirst = _vkUserCache?.FirstName;
        var userLast = _vkUserCache?.LastName;
        foreach (var playlist in playlists)
        {
            playlist.IsOwn = IsOwnPlaylist(playlist, userId, userFirst, userLast);
            playlist.IsInUserLibrary = true;
        }

        _playlistsRaw = playlists.ToList();
        ApplyPlaylistOrder();
        _vkPlaylistsSnapshot.Clear();
        _vkPlaylistsSnapshot.AddRange(_playlistsRaw);
        _vkSnapshotReady = true;
        RefreshFriendPlaylistLibraryFlags();
        OnPropertyChanged(nameof(CanAddSelectedPlaylist));
    }

    /// <summary>
    /// Добавляет чужой плейлист в раздел «Плейлисты» текущего пользователя.
    /// В VK это подписка (audio.followPlaylist), а если она недоступна —
    /// собственная копия с тем же названием. В Яндекс Музыке — копия.
    /// </summary>
    public async Task<bool> AddPlaylistToSelfAsync(VkPlaylist? playlist)
    {
        if (!IsLibraryAuthorized || playlist is null || _addingPlaylist)
        {
            return false;
        }

        var useYandex = IsYandexService;
        if (useYandex && _yandexService is null)
        {
            return false;
        }

        if (IsPlaylistInLibrary(playlist))
        {
            playlist.IsInUserLibrary = true;
            StatusText = "Плейлист уже есть в разделе «Плейлисты».";
            RefreshFriendPlaylistLibraryFlags();
            return false;
        }

        _addingPlaylist = true;
        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Добавляю плейлист к себе…";
        try
        {
            if (useYandex)
            {
                var tracks = await _yandexService!.GetPlaylistTracksAsync(playlist).ConfigureAwait(true);
                var created = await _yandexService.CreatePlaylistAsync(playlist.Title).ConfigureAwait(true);
                if (created is null)
                {
                    ErrorText = "Не удалось создать плейлист Яндекс Музыки.";
                    StatusText = string.Empty;
                    return false;
                }

                if (tracks.Count > 0
                    && !await _yandexService.AddToPlaylistAsync(created, tracks).ConfigureAwait(true))
                {
                    ErrorText = "Не удалось перенести треки в плейлист Яндекс Музыки.";
                    StatusText = string.Empty;
                    return false;
                }

                created.Count = tracks.Count;
                created.IsOwn = true;
                created.IsInUserLibrary = true;
                created.Photo = playlist.Photo;
                _playlistsRaw.Insert(0, created);
                ApplyPlaylistOrder();
                _yandexPlaylistsSnapshot.Clear();
                _yandexPlaylistsSnapshot.AddRange(_playlistsRaw);
                _yandexSnapshotReady = true;
            }
            else
            {
                var followed = false;
                try
                {
                    followed = await _service.FollowPlaylistAsync(playlist).ConfigureAwait(true);
                }
                catch (VkApiException ex) when (ex.Code is 3 or 5)
                {
                    throw;
                }
                catch (Exception)
                {
                    followed = false;
                }

                if (followed)
                {
                    await ReloadVkPlaylistsAsync().ConfigureAwait(true);
                }
                else
                {
                    // Подписка не сработала — создаём собственную копию с тем же названием.
                    var tracks = await LoadAllVkPlaylistTracksAsync(playlist).ConfigureAwait(true);
                    var created = await _service
                        .CreatePlaylistAsync(_settings.VkUserId, playlist.Title)
                        .ConfigureAwait(true);
                    if (created is null)
                    {
                        ErrorText = "Не удалось создать плейлист VK.";
                        StatusText = string.Empty;
                        return false;
                    }

                    if (tracks.Count > 0)
                    {
                        await _service.AddToPlaylistAsync(created, tracks).ConfigureAwait(true);
                    }

                    created.Count = tracks.Count;
                    created.IsOwn = true;
                    created.IsInUserLibrary = true;
                    created.AuthorId = _settings.VkUserId;
                    created.AuthorName = UserDisplayName;
                    _playlistsRaw.Insert(0, created);
                    ApplyPlaylistOrder();
                    _vkPlaylistsSnapshot.Clear();
                    _vkPlaylistsSnapshot.AddRange(_playlistsRaw);
                    _vkSnapshotReady = true;
                }
            }

            RefreshFriendPlaylistLibraryFlags();
            playlist.IsInUserLibrary = true;
            if (SelectedPlaylist is not null
                && (ReferenceEquals(SelectedPlaylist, playlist)
                    || (SelectedPlaylist.Id == playlist.Id
                        && SelectedPlaylist.OwnerId == playlist.OwnerId)))
            {
                SelectedPlaylist.IsInUserLibrary = true;
            }

            if (SelectedFriendPlaylist is not null
                && (ReferenceEquals(SelectedFriendPlaylist, playlist)
                    || (SelectedFriendPlaylist.Id == playlist.Id
                        && SelectedFriendPlaylist.OwnerId == playlist.OwnerId)))
            {
                SelectedFriendPlaylist.IsInUserLibrary = true;
            }

            OnPropertyChanged(nameof(CanAddSelectedPlaylist));
            OnPropertyChanged(nameof(CanAddFriendPlaylist));
            OnPropertyChanged(nameof(IsFriendPlaylistInLibrary));
            StatusText = $"Плейлист «{playlist.Title}» добавлен в раздел «Плейлисты».";
            Save();
            return true;
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Войдите заново."
                : "Сессия VK истекла. Войдите заново.");
            return false;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось добавить плейлист: " + ex.Message;
            StatusText = string.Empty;
            return false;
        }
        finally
        {
            _addingPlaylist = false;
            IsBusy = false;
        }
    }

    /// <summary>
    /// Добавляет альбом в раздел «Плейлисты» с тем же названием: в VK —
    /// подпиской (audio.followPlaylist), иначе собственной копией треков;
    /// в Яндекс Музыке — собственной копией треков.
    /// </summary>
    public async Task<bool> AddAlbumToSelfAsync(
        VkAudioAlbum? album,
        IReadOnlyList<VkAudioTrack>? tracks,
        bool isYandex)
    {
        if (!IsLibraryAuthorized || album is null || string.IsNullOrWhiteSpace(album.Title) || _addingPlaylist)
        {
            return false;
        }

        if (isYandex)
        {
            if (!IsYandexAuthorized || _yandexService is null)
            {
                ErrorText = "Войдите в Яндекс Музыку, чтобы добавить альбом.";
                return false;
            }
        }
        else if (!IsAuthorized)
        {
            ErrorText = "Войдите в VK, чтобы добавить альбом.";
            return false;
        }

        var title = album.Title.Trim();
        var pseudo = new VkPlaylist
        {
            Id = album.Id,
            OwnerId = album.OwnerId,
            Title = title,
            AccessKey = album.AccessKey,
            Count = tracks?.Count ?? 0,
        };
        var alreadyExists = _playlistsRaw.Any(item =>
            item.IsOwn
            && string.Equals(item.Title.Trim(), title, StringComparison.OrdinalIgnoreCase)
            && (tracks is null || tracks.Count == 0 || item.Count == tracks.Count));
        if (alreadyExists || (!isYandex && IsPlaylistInLibrary(pseudo)))
        {
            StatusText = "Альбом уже есть в разделе «Плейлисты».";
            return false;
        }

        _addingPlaylist = true;
        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Добавляю альбом в «Плейлисты»…";
        try
        {
            var list = tracks?.ToList() ?? new List<VkAudioTrack>();
            if (isYandex)
            {
                var service = _yandexService!;
                if (list.Count == 0)
                {
                    list = (await service.GetAlbumTracksAsync(album).ConfigureAwait(true)).ToList();
                }

                if (list.Count == 0)
                {
                    ErrorText = "В альбоме нет треков для добавления.";
                    StatusText = string.Empty;
                    return false;
                }

                var created = await service.CreatePlaylistAsync(title).ConfigureAwait(true);
                if (created is null)
                {
                    ErrorText = "Не удалось создать плейлист Яндекс Музыки.";
                    StatusText = string.Empty;
                    return false;
                }

                if (!await service.AddToPlaylistAsync(created, list).ConfigureAwait(true))
                {
                    ErrorText = "Не удалось перенести треки альбома в плейлист.";
                    StatusText = string.Empty;
                    return false;
                }

                created.Count = list.Count;
                created.IsOwn = true;
                created.IsInUserLibrary = true;
                var cover = album.Thumb?.Best;
                if (!string.IsNullOrWhiteSpace(cover))
                {
                    created.Photo = JsonSerializer.SerializeToElement(cover);
                }

                _playlistsRaw.Insert(0, created);
                ApplyPlaylistOrder();
                _yandexPlaylistsSnapshot.Clear();
                _yandexPlaylistsSnapshot.AddRange(_playlistsRaw);
                _yandexSnapshotReady = true;
            }
            else
            {
                var followed = false;
                if (album.Id > 0 && album.OwnerId != 0)
                {
                    try
                    {
                        followed = await _service.FollowPlaylistAsync(pseudo).ConfigureAwait(true);
                    }
                    catch (VkApiException ex) when (ex.Code is 3 or 5)
                    {
                        throw;
                    }
                    catch (Exception)
                    {
                        followed = false;
                    }
                }

                if (followed)
                {
                    await ReloadVkPlaylistsAsync().ConfigureAwait(true);
                }
                else
                {
                    if (list.Count == 0 && album.Id > 0)
                    {
                        try
                        {
                            list = (await _service
                                    .GetAlbumTracksAsync(album.OwnerId, album.Id, album.AccessKey)
                                    .ConfigureAwait(true))
                                .ToList();
                        }
                        catch (Exception)
                        {
                            // Ниже проверим, что треков нет.
                        }
                    }

                    if (list.Count == 0)
                    {
                        ErrorText = "В альбоме нет треков для добавления.";
                        StatusText = string.Empty;
                        return false;
                    }

                    var created = await _service
                        .CreatePlaylistAsync(_settings.VkUserId, title)
                        .ConfigureAwait(true);
                    if (created is null)
                    {
                        ErrorText = "Не удалось создать плейлист VK.";
                        StatusText = string.Empty;
                        return false;
                    }

                    await _service.AddToPlaylistAsync(created, list).ConfigureAwait(true);
                    created.Count = list.Count;
                    created.IsOwn = true;
                    created.IsInUserLibrary = true;
                    created.AuthorId = _settings.VkUserId;
                    created.AuthorName = UserDisplayName;
                    var cover = album.Thumb?.Best;
                    if (!string.IsNullOrWhiteSpace(cover))
                    {
                        created.Photo = JsonSerializer.SerializeToElement(cover);
                    }

                    _playlistsRaw.Insert(0, created);
                    ApplyPlaylistOrder();
                    _vkPlaylistsSnapshot.Clear();
                    _vkPlaylistsSnapshot.AddRange(_playlistsRaw);
                    _vkSnapshotReady = true;
                }
            }

            RefreshFriendPlaylistLibraryFlags();
            OnPropertyChanged(nameof(CanAddSelectedPlaylist));
            StatusText = $"Альбом «{title}» добавлен в раздел «Плейлисты».";
            Save();
            return true;
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            LogoutInternal(ex.Code == 3
                ? "VK не даёт этому токену доступ к музыке. Войдите заново."
                : "Сессия VK истекла. Войдите заново.");
            return false;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось добавить альбом: " + ex.Message;
            StatusText = string.Empty;
            return false;
        }
        finally
        {
            _addingPlaylist = false;
            IsBusy = false;
        }
    }

    public async Task<bool> SavePlaylistAsync(
        VkPlaylist? existing,
        string title,
        string? coverPath,
        IReadOnlyList<VkAudioTrack> tracks)
    {
        if (!IsLibraryAuthorized || string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        if (IsYandexService)
        {
            return await SaveYandexPlaylistAsync(existing, title, coverPath, tracks)
                .ConfigureAwait(true);
        }

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            if (existing is null)
            {
                var created = await _service
                    .CreatePlaylistAsync(_settings.VkUserId, title.Trim())
                    .ConfigureAwait(true);
                if (created is null)
                {
                    ErrorText = "Не удалось создать плейлист VK.";
                    return false;
                }

                if (tracks.Count > 0)
                {
                    await _service.AddToPlaylistAsync(created, tracks).ConfigureAwait(true);
                }

                created.Count = tracks.Count;
                created.IsOwn = true;
                created.AuthorId = _settings.VkUserId;
                created.AuthorName = UserDisplayName;
                created.LocalPhotoPath = coverPath;
                Playlists.Insert(0, created);
                _playlistsRaw.Insert(0, created);
                existing = created;
            }
            else
            {
                if (!string.Equals(existing.Title, title.Trim(), StringComparison.Ordinal))
                {
                    await _service
                        .EditPlaylistTitleAsync(existing, title.Trim())
                        .ConfigureAwait(true);
                    existing.Title = title.Trim();
                }

                var current = await LoadAllVkPlaylistTracksAsync(existing)
                    .ConfigureAwait(true);
                var currentKeys = new HashSet<string>(
                    current.Select(track => track.Key),
                    StringComparer.OrdinalIgnoreCase);
                var wantedKeys = new HashSet<string>(
                    tracks.Select(track => track.Key),
                    StringComparer.OrdinalIgnoreCase);
                var missing = tracks.Where(track => !currentKeys.Contains(track.Key)).ToList();
                if (missing.Count > 0)
                {
                    await _service.AddToPlaylistAsync(existing, missing).ConfigureAwait(true);
                }

                var extra = current.Where(track => !wantedKeys.Contains(track.Key)).ToList();
                if (extra.Count > 0)
                {
                    await _service.RemoveFromPlaylistAsync(existing, extra).ConfigureAwait(true);
                }

                existing.Count = tracks.Count;
            }

            existing.LocalPhotoPath = coverPath;
            if (!string.IsNullOrWhiteSpace(coverPath))
            {
                _settings.Extra["playlist_cover_" + existing.OwnerId + "_" + existing.Id] =
                    JsonSerializer.SerializeToElement(coverPath);
            }
            else
            {
                _settings.Extra.Remove("playlist_cover_" + existing.OwnerId + "_" + existing.Id);
            }

            Save();
            PlaylistsView.Refresh();
            OnPropertyChanged(nameof(HasPlaylists));
            OnPropertyChanged(nameof(HasVisiblePlaylists));
            OnPropertyChanged(nameof(PlaylistsEmptyText));
            return true;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось сохранить плейлист: " + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<bool> SaveYandexPlaylistAsync(
        VkPlaylist? existing,
        string title,
        string? coverPath,
        IReadOnlyList<VkAudioTrack> tracks)
    {
        if (_yandexService is null)
        {
            return false;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            if (existing is null)
            {
                var created = await _yandexService.CreatePlaylistAsync(title)
                    .ConfigureAwait(true);
                if (created is null)
                {
                    ErrorText = "Не удалось создать плейлист Яндекса.";
                    return false;
                }

                if (tracks.Count > 0)
                {
                    await _yandexService.AddToPlaylistAsync(created, tracks)
                        .ConfigureAwait(true);
                }

                created.Count = tracks.Count;
                created.LocalPhotoPath = coverPath;
                _playlistsRaw.Insert(0, created);
                ApplyPlaylistOrder();
                existing = created;
            }
            else
            {
                if (!string.Equals(existing.Title, title.Trim(), StringComparison.Ordinal))
                {
                    if (await _yandexService.RenamePlaylistAsync(existing, title.Trim())
                            .ConfigureAwait(true))
                    {
                        existing.Title = title.Trim();
                    }
                }

                var current = await _yandexService.GetPlaylistTracksAsync(existing)
                    .ConfigureAwait(true);
                var currentKeys = new HashSet<string>(
                    current.Select(track => track.Key),
                    StringComparer.OrdinalIgnoreCase);
                var wantedKeys = new HashSet<string>(
                    tracks.Select(track => track.Key),
                    StringComparer.OrdinalIgnoreCase);
                var missing = tracks
                    .Where(track => !currentKeys.Contains(track.Key))
                    .ToList();
                if (missing.Count > 0)
                {
                    await _yandexService.AddToPlaylistAsync(existing, missing)
                        .ConfigureAwait(true);
                }

                var extra = current
                    .Where(track => !wantedKeys.Contains(track.Key))
                    .ToList();
                if (extra.Count > 0)
                {
                    await _yandexService.RemoveFromPlaylistAsync(existing, extra)
                        .ConfigureAwait(true);
                }

                existing.Count = tracks.Count;
            }

            existing.LocalPhotoPath = coverPath;
            if (!string.IsNullOrWhiteSpace(coverPath))
            {
                _settings.Extra["playlist_cover_" + existing.OwnerId + "_" + existing.Id] =
                    JsonSerializer.SerializeToElement(coverPath);
            }
            else
            {
                _settings.Extra.Remove("playlist_cover_" + existing.OwnerId + "_" + existing.Id);
            }

            _yandexPlaylistsSnapshot.Clear();
            _yandexPlaylistsSnapshot.AddRange(_playlistsRaw);
            _yandexSnapshotReady = true;
            Save();
            PlaylistsView.Refresh();
            OnPropertyChanged(nameof(HasPlaylists));
            OnPropertyChanged(nameof(HasVisiblePlaylists));
            OnPropertyChanged(nameof(PlaylistsEmptyText));
            return true;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось сохранить плейлист: " + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<bool> DeletePlaylistAsync(VkPlaylist? playlist)
    {
        if (playlist is null || !IsLibraryAuthorized)
        {
            return false;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        try
        {
            var deleted = IsYandexService
                ? _yandexService is not null
                  && await _yandexService.DeletePlaylistAsync(playlist).ConfigureAwait(true)
                : await _service.DeletePlaylistAsync(playlist).ConfigureAwait(true);
            if (!deleted)
            {
                ErrorText = "Не удалось удалить плейлист.";
                return false;
            }

            RemovePlaylistStorage(playlist);
            _playlistsRaw.Remove(playlist);
            if (IsYandexService)
            {
                _yandexPlaylistsSnapshot.Remove(playlist);
            }
            else
            {
                _vkPlaylistsSnapshot.Remove(playlist);
            }

            ApplyPlaylistOrder();
            Save();
            PlaylistsView.Refresh();
            OnPropertyChanged(nameof(HasPlaylists));
            OnPropertyChanged(nameof(HasVisiblePlaylists));
            OnPropertyChanged(nameof(PlaylistsEmptyText));
            return true;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось удалить плейлист: " + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void CopyTrackLink(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        try
        {
            var artist = track.DisplayArtist.Trim();
            var title = track.DisplayTitle.Trim();
            var text = artist.Length > 0 && !string.Equals(artist, "Неизвестный исполнитель", StringComparison.OrdinalIgnoreCase)
                ? $"{artist} — {title}"
                : title;
            Clipboard.SetText(text);
            StatusText = "Название и исполнитель скопированы.";
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось скопировать название трека: " + ex.Message;
        }
    }

    private static Window? ActiveWindow =>
        Application.Current?.Windows
            .OfType<Window>()
            .FirstOrDefault(window => window.IsActive)
        ?? Application.Current?.MainWindow;

    public async Task<(string? Text, bool Synced)> GetLyricsAsync(
        VkAudioTrack? track,
        CancellationToken cancellationToken = default)
    {
        if (track is null)
        {
            return (null, false);
        }

        // Ранее найденный текст (включая обычный) отдаём мгновенно, без сети.
        if (TryReadLyricsCache(track, out var cachedLyrics))
        {
            return cachedLyrics;
        }

        using var lookupCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        try
        {
            var isYandex = IsYandexTrack(track);
            var token = lookupCts.Token;

            (string? Text, bool Synced) Remember((string? Text, bool Synced) value)
            {
                // На диск кладём только синхронизированный LRC: обычный текст
                // не должен мешать позже получить караоке-версию из LRCLIB/VK.
                if (value.Synced && !string.IsNullOrWhiteSpace(value.Text))
                {
                    SaveLyricsCache(track, value.Text!, true);
                }

                return value;
            }

            // Все источники стартуют одновременно; первый синхронизированный
            // текст сразу отдаётся в плеер, остальные запросы отменяются.
            var pending = new List<Task<(string? Text, bool Synced)>>
            {
                LoadExternalLyricsAsync(track, token),
                isYandex
                    ? LoadYandexPlatformLyricsAsync(track, token)
                    : LoadVkOfficialLyricsAsync(track, token),
                LoadFallbackLyricsAsync(track, token),
            };

            // Кросс-поиск во втором сервисе тоже идёт параллельно, а не после
            // двухсекундного ожидания: для VK-трека — Яндекс, для Яндекс-трека — VK.
            if (!isYandex && IsYandexAuthorized && _yandexService is not null)
            {
                pending.Add(LoadYandexMatchLyricsAsync(track, token));
            }
            else if (isYandex && IsAuthorized)
            {
                pending.Add(LoadVkMatchLyricsAsync(track, token));
            }

            const int SyncedBudgetMs = 1920;
            const int HardBudgetMs = 2200;
            var started = Environment.TickCount64;
            (string? Text, bool Synced)? plain = null;
            var pendingList = new List<Task<(string? Text, bool Synced)>>(pending);
            while (pendingList.Count > 0)
            {
                var elapsed = Environment.TickCount64 - started;
                var remaining = SyncedBudgetMs - elapsed;
                if (remaining <= 0)
                {
                    break;
                }

                var completed = await Task.WhenAny(
                        pendingList.Cast<Task>()
                            .Append(Task.Delay((int)remaining, CancellationToken.None)))
                    .ConfigureAwait(true);
                var match = pendingList.FirstOrDefault(item => ReferenceEquals(item, completed));
                if (match is null)
                {
                    break;
                }

                pendingList.Remove(match);
                if (!TryGetLyricsResult(match, token, out var result))
                {
                    continue;
                }

                if (result.Synced && !string.IsNullOrWhiteSpace(result.Text))
                {
                    return Remember(result);
                }

                if (!string.IsNullOrWhiteSpace(result.Text))
                {
                    plain ??= result;
                }
            }

            if (plain is not null && !string.IsNullOrWhiteSpace(plain.Value.Text))
            {
                return Remember(plain.Value);
            }

            // Если к дедлайну ничего не пришло — коротко ждём первый ответ,
            // но укладываемся в две секунды на весь поиск.
            if (pendingList.Count > 0)
            {
                var remaining = HardBudgetMs - (Environment.TickCount64 - started);
                if (remaining > 0)
                {
                    var completed = await Task.WhenAny(
                            pendingList.Cast<Task>()
                                .Append(Task.Delay((int)remaining, CancellationToken.None)))
                        .ConfigureAwait(true);
                    var match = pendingList.FirstOrDefault(item => ReferenceEquals(item, completed));
                    if (match is not null
                        && TryGetLyricsResult(match, token, out var late)
                        && !string.IsNullOrWhiteSpace(late.Text))
                    {
                        return Remember(late);
                    }
                }
            }

            return (null, false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, false);
        }
        finally
        {
            lookupCts.Cancel();
        }
    }

    private sealed class LyricsDiskEntry
    {
        public string Text { get; set; } = string.Empty;
        public bool Synced { get; set; }
        public DateTime UpdatedUtc { get; set; }
    }

    private static string LyricsCacheFile(VkAudioTrack track)
    {
        var key = track.Key;
        if (string.IsNullOrWhiteSpace(key))
        {
            key = $"{track.Service}_{track.OwnerId}_{track.Id}";
        }

        var invalid = Path.GetInvalidFileNameChars();
        var safe = new string(key.Select(ch => invalid.Contains(ch) ? '_' : ch).ToArray());
        return Path.Combine(AppPaths.DataDir, "cache", "lyrics", safe + ".json");
    }

    private static bool TryReadLyricsCache(
        VkAudioTrack track,
        out (string Text, bool Synced) result)
    {
        result = default;
        try
        {
            var path = LyricsCacheFile(track);
            if (!File.Exists(path))
            {
                return false;
            }

            var entry = JsonSerializer.Deserialize<LyricsDiskEntry>(File.ReadAllText(path));
            if (entry is null || !entry.Synced || string.IsNullOrWhiteSpace(entry.Text))
            {
                return false;
            }

            if (DateTime.UtcNow - entry.UpdatedUtc > TimeSpan.FromDays(30))
            {
                return false;
            }

            result = (entry.Text, true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void SaveLyricsCache(VkAudioTrack track, string text, bool synced)
    {
        var temp = string.Empty;
        try
        {
            var path = LyricsCacheFile(track);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var entry = new LyricsDiskEntry
            {
                Text = text,
                Synced = synced,
                UpdatedUtc = DateTime.UtcNow,
            };
            temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entry));
            File.Move(temp, path, true);
        }
        catch (Exception)
        {
            // Кэш текстов необязателен.
        }
        finally
        {
            try
            {
                if (temp.Length > 0 && File.Exists(temp))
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

    private static Task<(string? Text, bool Synced)> LoadFallbackLyricsAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken)
    {
        // Genius запускает curl.exe; делаем это в фоне, чтобы не подвешивать
        // UI-поток синхронным Process.Start во время старта поиска.
        return Task.Run(
            async () =>
            {
                try
                {
                    var text = await LyricsFallbackService
                        .GetLyricsAsync(track.DisplayArtist, track.DisplayTitle, cancellationToken)
                        .ConfigureAwait(false);
                    return (text, text is not null && IsSyncedLyricText(text));
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    return (null, false);
                }
            },
            cancellationToken);
    }

    private static async Task<(string? Text, bool Synced)> LoadExternalLyricsAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await ExternalLyricsService.GetLyricsAsync(
                    track.DisplayArtist,
                    track.DisplayTitle,
                    track.Duration,
                    cancellationToken)
                .ConfigureAwait(true);
            return (result.Text, result.Synced);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, false);
        }
    }

    private static bool TryGetLyricsResult(
        Task<(string? Text, bool Synced)> task,
        CancellationToken cancellationToken,
        out (string? Text, bool Synced) result)
    {
        result = (null, false);
        if (!task.IsCompleted)
        {
            return false;
        }

        try
        {
            result = task.GetAwaiter().GetResult();
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task<(string? Text, bool Synced)> LoadYandexPlatformLyricsAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken)
    {
        if (_yandexService is null)
        {
            return (null, false);
        }

        try
        {
            var result = await _yandexService
                .GetLyricsAsync(track, cancellationToken)
                .ConfigureAwait(true);
            return (result.Text, result.IsSynced);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, false);
        }
    }

    private async Task<(string? Text, bool Synced)> LoadVkOfficialLyricsAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken)
    {
        try
        {
            var lines = await _service
                .GetLyricsAsync(track, cancellationToken)
                .ConfigureAwait(true);
            var text = string.Join(Environment.NewLine, lines);
            return string.IsNullOrWhiteSpace(text)
                ? (null, false)
                : (text, IsSyncedLyricText(text));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, false);
        }
    }

    private async Task<(string? Text, bool Synced)> LoadYandexMatchLyricsAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken)
    {
        if (_yandexService is null)
        {
            return (null, false);
        }

        try
        {
            var yandex = await FindYandexLyricsMatchAsync(track, cancellationToken)
                .ConfigureAwait(true);
            if (yandex is null)
            {
                return (null, false);
            }

            var result = await _yandexService
                .GetLyricsAsync(yandex, cancellationToken)
                .ConfigureAwait(true);
            return string.IsNullOrWhiteSpace(result.Text)
                ? (null, false)
                : (result.Text, result.IsSynced);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, false);
        }
    }

    private async Task<(string? Text, bool Synced)> LoadVkMatchLyricsAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken)
    {
        if (!IsAuthorized)
        {
            return (null, false);
        }

        try
        {
            var vk = await FindLyricsMatchAsync(track, cancellationToken).ConfigureAwait(true);
            if (vk is null)
            {
                return (null, false);
            }

            var lines = await _service
                .GetLyricsAsync(vk, cancellationToken)
                .ConfigureAwait(true);
            var text = string.Join(Environment.NewLine, lines);
            return string.IsNullOrWhiteSpace(text)
                ? (null, false)
                : (text, IsSyncedLyricText(text));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return (null, false);
        }
    }

    private static readonly Regex SyncedLyricsRegex = new(
        @"\[\d{1,2}:\d{2}(?:[.:]\d{1,3})?\]",
        RegexOptions.Compiled);

    private static bool IsSyncedLyricText(string text) =>
        SyncedLyricsRegex.Matches(text).Count >= 2;

    private async Task<VkAudioTrack?> FindLyricsMatchAsync(
        VkAudioTrack source,
        CancellationToken cancellationToken)
    {
        var results = await _service
            .SearchAsync(
                $"{source.DisplayArtist} {source.DisplayTitle}",
                10,
                0,
                cancellationToken)
            .ConfigureAwait(true);
        return results.FirstOrDefault(candidate => IsLyricsMatch(candidate, source));
    }

    private async Task<VkAudioTrack?> FindYandexLyricsMatchAsync(
        VkAudioTrack source,
        CancellationToken cancellationToken)
    {
        if (_yandexService is null)
        {
            return null;
        }

        var results = await _yandexService
            .SearchAsync(
                $"{source.DisplayArtist} {source.DisplayTitle}",
                10,
                cancellationToken)
            .ConfigureAwait(true);
        return results.FirstOrDefault(candidate => IsLyricsMatch(candidate, source));
    }

    private static bool IsLyricsMatch(VkAudioTrack candidate, VkAudioTrack source)
    {
        var candidateTitle = NormalizeMatch(candidate.DisplayTitle);
        var sourceTitle = NormalizeMatch(source.DisplayTitle);
        if (candidateTitle.Length == 0 || sourceTitle.Length == 0)
        {
            return false;
        }

        var related = candidateTitle == sourceTitle
                      || candidateTitle.Contains(sourceTitle)
                      || sourceTitle.Contains(candidateTitle);
        if (!related)
        {
            return false;
        }

        // Не подменяем оригинал live/remix/кавер-версией с другим текстом и таймингом.
        if (LooksLikeOtherArrangement(candidate.DisplayTitle, candidate.Album?.Title)
            != LooksLikeOtherArrangement(source.DisplayTitle, source.Album?.Title))
        {
            return false;
        }

        var candidateArtist = NormalizeMatch(candidate.DisplayArtist);
        var sourceArtist = NormalizeMatch(source.DisplayArtist);
        if (sourceArtist.Length > 0
            && (candidateArtist.Length == 0
                || (!candidateArtist.Contains(sourceArtist)
                    && !sourceArtist.Contains(candidateArtist))))
        {
            return false;
        }

        return source.Duration <= 0
               || candidate.Duration <= 0
               || Math.Abs(candidate.Duration - source.Duration) <= 3;
    }

}

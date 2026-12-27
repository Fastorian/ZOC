using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed partial class MusicViewModel
{
    private const int DownloadsPageSize = 100;
    private const int DownloadsMaxPages = 100;

    private readonly HashSet<string> _downloadsInFlight = new(StringComparer.OrdinalIgnoreCase);

    public ICommand DownloadTrackCommand { get; private set; } = null!;
    public ICommand DownloadFavoritesTracksCommand { get; private set; } = null!;
    public ICommand DownloadPlaylistTracksCommand { get; private set; } = null!;

    private void InitializeDownloads()
    {
        DownloadTrackCommand = new AsyncRelayCommand(
            async parameter => await DownloadTrackAsync(parameter as VkAudioTrack),
            globalBusyGuard: false);
        DownloadFavoritesTracksCommand = new AsyncRelayCommand(
            OpenFavoriteTracksDownloadPickerAsync,
            globalBusyGuard: false);
        DownloadPlaylistTracksCommand = new AsyncRelayCommand(
            parameter => OpenPlaylistDownloadPickerAsync(parameter as VkPlaylist),
            globalBusyGuard: false);
    }

    private static bool CanDownloadFromService(VkAudioTrack track) =>
        string.Equals(track.Service, "yandex", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Скачивает один трек в локальный кэш («Скачанные»). Возвращает true, если трек
    /// в итоге лежит в кэше. Используется кнопками «Скачать» у треков и плееров.
    /// </summary>
    public async Task<bool> DownloadTrackAsync(VkAudioTrack? track)
    {
        if (track is null)
        {
            return false;
        }

        if (CanDownloadFromService(track))
        {
            if (!IsYandexAuthorized || _yandexService is null)
            {
                ErrorText = "Войдите в Яндекс Музыку, чтобы скачивать треки.";
                StatusText = string.Empty;
                return false;
            }
        }
        else if (!IsAuthorized || _service is null)
        {
            ErrorText = "Войдите в VK, чтобы скачивать треки.";
            StatusText = string.Empty;
            return false;
        }

        var cached = VkMusicService.GetCachedPlaybackFile(track);
        if (cached is not null && File.Exists(cached))
        {
            StatusText = $"Трек «{track.DisplayArtist} — {track.DisplayTitle}» уже скачан (раздел «Скачанные»).";
            ErrorText = string.Empty;
            return true;
        }

        if (!_downloadsInFlight.Add(track.Key))
        {
            return false;
        }

        try
        {
            ErrorText = string.Empty;
            StatusText = $"Скачиваю «{track.DisplayArtist} — {track.DisplayTitle}»…";
            var progress = new Progress<double>(percent =>
            {
                if (percent > 0)
                {
                    StatusText = $"Скачиваю «{track.DisplayTitle}»… {percent:0}%";
                }
            });
            var resolved = await EnsurePlayableAsync(track, CancellationToken.None).ConfigureAwait(true);
            var file = await GetPlaybackFileAsync(resolved, progress, CancellationToken.None).ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(file) && File.Exists(file))
            {
                StatusText = $"Трек «{track.DisplayArtist} — {track.DisplayTitle}» скачан в «Скачанные».";
                _journal.Ok("Скачан трек: " + track.DisplayArtist + " — " + track.DisplayTitle);
                if (IsDownloadsService)
                {
                    _ = LoadDownloadedTracksAsync();
                }

                return true;
            }

            ErrorText = $"Не удалось скачать трек «{track.DisplayTitle}».";
            StatusText = string.Empty;
            return false;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось скачать трек: " + ex.Message;
            StatusText = string.Empty;
            return false;
        }
        finally
        {
            _downloadsInFlight.Remove(track.Key);
        }
    }

    private async Task DownloadTracksSequentiallyAsync(IReadOnlyList<VkAudioTrack> tracks)
    {
        var downloaded = 0;
        var failed = 0;
        for (var i = 0; i < tracks.Count; i++)
        {
            var track = tracks[i];
            StatusText = $"Скачиваю треки: {i + 1} из {tracks.Count} — «{track.DisplayArtist} — {track.DisplayTitle}»…";
            if (await DownloadTrackAsync(track).ConfigureAwait(true))
            {
                downloaded++;
            }
            else
            {
                failed++;
            }

            await Task.Delay(25).ConfigureAwait(true);
        }

        ErrorText = string.Empty;
        StatusText = failed > 0
            ? $"Скачивание завершено: скачано {downloaded}, с ошибкой {failed}."
            : $"Скачивание завершено: треков скачано — {downloaded}.";
        if (IsDownloadsService)
        {
            _ = LoadDownloadedTracksAsync();
        }
    }

    private void ShowDownloadPickerWindow(string title, IReadOnlyList<VkAudioTrack> tracks)
    {
        var window = new MusicDownloadPickerWindow(title, tracks)
        {
            Owner = ActiveWindow,
        };
        if (window.ShowDialog() == true && window.SelectedTracks.Count > 0)
        {
            _ = DownloadTracksSequentiallyAsync(window.SelectedTracks.ToList());
        }
    }

    /// <summary>Кнопка «Скачать» на странице «Любимые треки»: выбор треков в окне.</summary>
    private async Task OpenFavoriteTracksDownloadPickerAsync()
    {
        if (IsBusy)
        {
            return;
        }

        if (IsYandexService)
        {
            if (!IsYandexAuthorized || _yandexService is null)
            {
                ErrorText = "Войдите в Яндекс Музыку, чтобы скачивать любимые треки.";
                StatusText = string.Empty;
                return;
            }
        }
        else if (!IsAuthorized || _service is null)
        {
            ErrorText = "Войдите в VK, чтобы скачивать любимые треки.";
            StatusText = string.Empty;
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = "Загружаю любимые треки…";
        try
        {
            var tracks = IsYandexService
                ? await LoadAllYandexLikedTracksAsync().ConfigureAwait(true)
                : await LoadAllVkFavoritesAsync().ConfigureAwait(true);
            if (tracks.Count == 0)
            {
                StatusText = "Не удалось загрузить любимые треки.";
                return;
            }

            StatusText = string.Empty;
            ShowDownloadPickerWindow("Скачать любимые треки", tracks);
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            ErrorText = "VK не принял токен. Войдите в VK заново.";
            StatusText = string.Empty;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось загрузить любимые треки: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Кнопка «Скачать плейлист»: загружает все треки плейлиста и открывает окно выбора.</summary>
    private async Task OpenPlaylistDownloadPickerAsync(VkPlaylist? playlist)
    {
        if (playlist is null || IsBusy)
        {
            return;
        }

        var useYandex = IsYandexService;
        if (useYandex)
        {
            if (!IsYandexAuthorized || _yandexService is null)
            {
                ErrorText = "Войдите в Яндекс Музыку, чтобы скачивать плейлисты.";
                StatusText = string.Empty;
                return;
            }
        }
        else if (!IsAuthorized || _service is null)
        {
            ErrorText = "Войдите в VK, чтобы скачивать плейлисты.";
            StatusText = string.Empty;
            return;
        }

        IsBusy = true;
        ErrorText = string.Empty;
        StatusText = $"Загружаю плейлист «{playlist.Title}»…";
        try
        {
            IReadOnlyList<VkAudioTrack> tracks;
            if (useYandex)
            {
                tracks = await _yandexService!.GetPlaylistTracksAsync(playlist, CancellationToken.None)
                    .ConfigureAwait(true);
            }
            else
            {
                tracks = await LoadAllVkPlaylistTracksForDownloadAsync(playlist).ConfigureAwait(true);
            }

            if (tracks.Count == 0)
            {
                StatusText = $"В плейлисте «{playlist.Title}» нет треков для скачивания.";
                return;
            }

            StatusText = string.Empty;
            ShowDownloadPickerWindow($"Скачать плейлист «{playlist.Title}»", tracks);
        }
        catch (VkApiException ex) when (ex.Code is 3 or 5)
        {
            ErrorText = "VK не принял токен. Войдите в VK заново.";
            StatusText = string.Empty;
        }
        catch (Exception ex)
        {
            ErrorText = "Не удалось загрузить плейлист: " + ex.Message;
            StatusText = string.Empty;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task<List<VkAudioTrack>> LoadAllVkFavoritesAsync()
    {
        var service = _service;
        var userId = _settings.VkUserId > 0
            ? _settings.VkUserId
            : _vkUserCache?.Id ?? 0;
        var result = new List<VkAudioTrack>();
        if (service is null || userId <= 0)
        {
            return result;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var offset = 0;
        for (var pageIndex = 0; pageIndex < DownloadsMaxPages; pageIndex++)
        {
            var page = await service
                .GetFavoritesAsync(userId, DownloadsPageSize, offset, CancellationToken.None)
                .ConfigureAwait(true);
            if (page.Count == 0)
            {
                break;
            }

            var added = 0;
            foreach (var track in page)
            {
                if (track is not null && seen.Add(track.Key))
                {
                    result.Add(track);
                    added++;
                }
            }

            var next = AudioPartyPaging.ComputeFavoritesNextPage(offset, page.Count, added, 0, DownloadsPageSize);
            offset = next.NextOffset;
            if (!next.HasMore)
            {
                break;
            }

            StatusText = $"Загружаю любимые треки… {result.Count}";
        }

        return result;
    }

    private async Task<List<VkAudioTrack>> LoadAllYandexLikedTracksAsync()
    {
        var service = _yandexService;
        var result = new List<VkAudioTrack>();
        if (service is null || !IsYandexAuthorized)
        {
            return result;
        }

        var total = 0;
        try
        {
            total = await service.GetLikedCountAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception)
        {
            total = 0;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var offset = 0;
        for (var pageIndex = 0; pageIndex < DownloadsMaxPages; pageIndex++)
        {
            var page = await service
                .GetLikedTracksAsync(DownloadsPageSize, offset, CancellationToken.None)
                .ConfigureAwait(true);
            if (page.Count == 0 && total > offset)
            {
                await Task.Delay(200, CancellationToken.None).ConfigureAwait(true);
                page = await service
                    .GetLikedTracksAsync(DownloadsPageSize, offset, CancellationToken.None)
                    .ConfigureAwait(true);
            }

            var added = 0;
            foreach (var track in page)
            {
                if (track is not null && seen.Add(track.Key))
                {
                    result.Add(track);
                    added++;
                }
            }

            var next = AudioPartyPaging.ComputeFavoritesNextPage(offset, page.Count, added, total, DownloadsPageSize);
            offset = next.NextOffset;
            if (!next.HasMore || (total <= 0 && page.Count == 0))
            {
                break;
            }

            StatusText = $"Загружаю любимые треки… {result.Count}";
        }

        return result;
    }

    private async Task<List<VkAudioTrack>> LoadAllVkPlaylistTracksForDownloadAsync(VkPlaylist playlist)
    {
        var service = _service;
        if (service is null)
        {
            return new List<VkAudioTrack>();
        }

        var result = new List<VkAudioTrack>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await AudioPartyPaging.LoadAllPagesAsync(
                0,
                DownloadsPageSize,
                DownloadsMaxPages,
                offset => service.GetPlaylistTracksAsync(playlist, DownloadsPageSize, offset, CancellationToken.None),
                page =>
                {
                    var added = 0;
                    foreach (var track in page)
                    {
                        if (track is not null && seen.Add(track.Key))
                        {
                            result.Add(track);
                            added++;
                        }
                    }

                    return added;
                },
                null,
                () => false,
                expectedTotal: Math.Max(0, playlist.Count))
            .ConfigureAwait(true);
        return result;
    }
}

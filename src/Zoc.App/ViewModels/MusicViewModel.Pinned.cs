using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Windows.Input;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed partial class MusicViewModel
{
    private const string PinnedVkTracksKey = "pinned_tracks_vk";
    private const string PinnedYandexTracksKey = "pinned_tracks_yandex";
    private readonly List<VkAudioTrack> _vkPinnedTracks = new();
    private readonly List<VkAudioTrack> _yandexPinnedTracks = new();

    /// <summary>Закреплённые треки текущего сервиса (вкладка «Закреплённые»).</summary>
    public RangeObservableCollection<VkAudioTrack> PinnedTracks { get; } = new();

    public bool HasPinnedTracks => PinnedTracks.Count > 0;

    public ICommand PlayPinnedCommand { get; private set; } = null!;

    public bool IsTrackPinned(VkAudioTrack? track)
    {
        if (track is null)
        {
            return false;
        }

        var bucket = IsYandexTrack(track) ? _yandexPinnedTracks : _vkPinnedTracks;
        return bucket.Any(item => string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Закрепляет или открепляет трек и сохраняет результат в настройках.</summary>
    public void ToggleTrackPinned(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        var bucket = IsYandexTrack(track) ? _yandexPinnedTracks : _vkPinnedTracks;
        var index = bucket.FindIndex(item =>
            string.Equals(item.Key, track.Key, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
        {
            bucket.RemoveAt(index);
        }
        else
        {
            track.IsPinned = true;
            bucket.Insert(0, track);
        }

        SavePinnedTracks();
        RestorePinnedTracks();
        Player?.NotifyPinnedChanged();
    }

    private void PlayPinnedTracks()
    {
        if (PinnedTracks.Count == 0)
        {
            return;
        }

        Player.PlayQueue(PinnedTracks, PinnedTracks[0]);
    }

    private void LoadPinnedTracks()
    {
        _vkPinnedTracks.Clear();
        _yandexPinnedTracks.Clear();
        LoadPinnedBucket(PinnedVkTracksKey, "vk", _vkPinnedTracks);
        LoadPinnedBucket(PinnedYandexTracksKey, "yandex", _yandexPinnedTracks);
        RestorePinnedTracks();
    }

    private void LoadPinnedBucket(string key, string service, List<VkAudioTrack> bucket)
    {
        if (!_settings.Extra.TryGetValue(key, out var element)
            || element.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        try
        {
            var items = element.Deserialize<List<VkAudioTrack>>();
            if (items is null)
            {
                return;
            }

            foreach (var item in items)
            {
                if (item is null || (item.Id == 0 && string.IsNullOrWhiteSpace(item.Title)))
                {
                    continue;
                }

                item.Service = service;
                // Прямые ссылки на поток живут недолго — при воспроизведении
                // заново получим свежую через сервис.
                item.Url = string.Empty;
                item.IsLocalDownload = false;
                item.IsPinned = true;
                if (bucket.Any(existing =>
                        string.Equals(existing.Key, item.Key, StringComparison.OrdinalIgnoreCase)))
                {
                    continue;
                }

                bucket.Add(item);
            }
        }
        catch (Exception ex)
        {
            _journal.Warn("Не удалось загрузить закреплённые треки: " + ex.Message);
        }
    }

    private void SavePinnedTracks()
    {
        SavePinnedBucket(PinnedVkTracksKey, _vkPinnedTracks);
        SavePinnedBucket(PinnedYandexTracksKey, _yandexPinnedTracks);
        SaveSettings();
    }

    private void SavePinnedBucket(string key, List<VkAudioTrack> bucket)
    {
        if (bucket.Count == 0)
        {
            _settings.Extra.Remove(key);
            return;
        }

        try
        {
            _settings.Extra[key] = JsonSerializer.SerializeToElement(bucket);
        }
        catch (Exception ex)
        {
            _journal.Warn("Не удалось сохранить закреплённые треки: " + ex.Message);
        }
    }

    /// <summary>Показывает закреплённые треки активного сервиса и обновляет флажки.</summary>
    private void RestorePinnedTracks()
    {
        var bucket = IsYandexService ? _yandexPinnedTracks : _vkPinnedTracks;
        ReplaceAllItems(PinnedTracks, bucket);
        foreach (var track in PinnedTracks)
        {
            track.IsPinned = true;
            track.IsFavorite = IsTrackFavorite(track);
        }

        SyncPinnedFlags();
        OnPropertyChanged(nameof(HasPinnedTracks));
    }

    private void SyncPinnedFlags()
    {
        void Apply(IEnumerable<VkAudioTrack>? tracks)
        {
            if (tracks is null)
            {
                return;
            }

            foreach (var track in tracks)
            {
                if (track is null)
                {
                    continue;
                }

                var pinned = IsTrackPinned(track);
                if (track.IsPinned != pinned)
                {
                    track.IsPinned = pinned;
                }
            }
        }

        Apply(_vkPinnedTracks);
        Apply(_yandexPinnedTracks);
        Apply(PinnedTracks);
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
        if (Player is not null)
        {
            Apply(Player.Queue);
        }

        Apply(_favoritesCache);
        Apply(DownloadedTracks);
        foreach (var recommendation in Recommendations)
        {
            Apply(recommendation.Tracks);
        }

        if (SelectedRecommendation is { } selectedRecommendation)
        {
            Apply(selectedRecommendation.Tracks);
        }
    }
}

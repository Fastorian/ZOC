using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed partial class MusicViewModel
{
    private const string TrackCoversExtraKey = "track_covers";

    private readonly Dictionary<string, string> _trackCovers =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Глобальная или персональная обложка трека изменилась.</summary>
    public event Action? TrackCoversChanged;

    public static string TrackCoversDirectory =>
        Path.Combine(AppPaths.DataDir, "track-covers");

    public string GlobalTrackCoverPath =>
        (_settings.TrackCoverGlobalPath ?? string.Empty).Trim();

    public string GlobalTrackCoverScope =>
        string.Equals(_settings.TrackCoverGlobalScope, "missing", StringComparison.OrdinalIgnoreCase)
            ? "missing"
            : "all";

    private void LoadTrackCovers()
    {
        _trackCovers.Clear();
        if (_settings.Extra.TryGetValue(TrackCoversExtraKey, out var element)
            && element.ValueKind == JsonValueKind.Object)
        {
            try
            {
                var stored = element.Deserialize<Dictionary<string, string>>();
                if (stored is not null)
                {
                    foreach (var pair in stored)
                    {
                        if (!string.IsNullOrWhiteSpace(pair.Key)
                            && !string.IsNullOrWhiteSpace(pair.Value))
                        {
                            _trackCovers[pair.Key] = pair.Value;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                _journal.Warn("Не удалось загрузить обложки треков: " + ex.Message);
            }
        }

        ApplyTrackCoverConfig();
    }

    private void ApplyTrackCoverConfig()
    {
        TrackCoverRegistry.Configure(
            _trackCovers,
            _settings.TrackCoverGlobalPath,
            _settings.TrackCoverGlobalScope);
    }

    private void SaveTrackCovers()
    {
        try
        {
            if (_trackCovers.Count == 0)
            {
                _settings.Extra.Remove(TrackCoversExtraKey);
            }
            else
            {
                _settings.Extra[TrackCoversExtraKey] =
                    JsonSerializer.SerializeToElement(_trackCovers);
            }
        }
        catch (Exception ex)
        {
            _journal.Warn("Не удалось сохранить обложки треков: " + ex.Message);
        }

        SaveSettings();
    }

    public bool HasTrackCoverOverride(VkAudioTrack? track)
    {
        if (track is null)
        {
            return false;
        }

        return _trackCovers.TryGetValue(track.Key, out var path)
               && !string.IsNullOrWhiteSpace(path)
               && File.Exists(path);
    }

    /// <summary>Устанавливает персональную обложку (фото, GIF или видео без звука) для трека.</summary>
    public bool SetTrackCover(VkAudioTrack? track, string? sourcePath)
    {
        if (track is null || !TryCopyCoverToStore(sourcePath, out var target))
        {
            return false;
        }

        _trackCovers.TryGetValue(track.Key, out var previous);
        _trackCovers[track.Key] = target;
        ApplyTrackCoverConfig();
        SaveTrackCovers();
        NotifyAllTrackCoversChanged();
        // Старый файл удаляем после обновления привязок: если это было видео,
        // проигрыватель обложки уже остановлен и отпустил файл.
        if (!string.IsNullOrWhiteSpace(previous)
            && !string.Equals(previous, target, StringComparison.OrdinalIgnoreCase))
        {
            DeleteTrackCoverFile(previous);
        }
        _journal.Ok($"Обложка трека «{track.DisplayArtist} — {track.DisplayTitle}» обновлена.");
        return true;
    }

    /// <summary>Возвращает треку изначальную обложку (убирает персональную замену).</summary>
    public bool ResetTrackCover(VkAudioTrack? track)
    {
        if (track is null || !_trackCovers.TryGetValue(track.Key, out var previous))
        {
            return false;
        }

        _trackCovers.Remove(track.Key);
        ApplyTrackCoverConfig();
        SaveTrackCovers();
        NotifyAllTrackCoversChanged();
        DeleteTrackCoverFile(previous);
        _journal.Ok($"Треку «{track.DisplayArtist} — {track.DisplayTitle}» возвращена изначальная обложка.");
        return true;
    }

    /// <summary>Глобальная обложка: для всех треков или только для треков без обложки.</summary>
    public bool SetGlobalTrackCover(string? sourcePath)
    {
        if (!TryCopyCoverToStore(sourcePath, out var target))
        {
            return false;
        }

        var previous = _settings.TrackCoverGlobalPath;
        _settings.TrackCoverGlobalPath = target;
        if (string.IsNullOrWhiteSpace(_settings.TrackCoverGlobalScope))
        {
            _settings.TrackCoverGlobalScope = "all";
        }

        ApplyTrackCoverConfig();
        SaveSettings();
        NotifyAllTrackCoversChanged();
        TrackCoversChanged?.Invoke();
        if (!string.IsNullOrWhiteSpace(previous)
            && !string.Equals(previous, target, StringComparison.OrdinalIgnoreCase))
        {
            DeleteTrackCoverFile(previous);
        }
        _journal.Ok("Глобальная обложка треков обновлена.");
        return true;
    }

    public void ClearGlobalTrackCover()
    {
        var previous = _settings.TrackCoverGlobalPath;
        if (string.IsNullOrWhiteSpace(previous))
        {
            return;
        }

        _settings.TrackCoverGlobalPath = string.Empty;
        ApplyTrackCoverConfig();
        SaveSettings();
        NotifyAllTrackCoversChanged();
        TrackCoversChanged?.Invoke();
        DeleteTrackCoverFile(previous);
    }

    public void SetGlobalTrackCoverScope(string? scope)
    {
        var normalized = string.Equals(scope, "missing", StringComparison.OrdinalIgnoreCase)
            ? "missing"
            : "all";
        if (string.Equals(_settings.TrackCoverGlobalScope, normalized, StringComparison.OrdinalIgnoreCase))
        {
            TrackCoversChanged?.Invoke();
            return;
        }

        _settings.TrackCoverGlobalScope = normalized;
        ApplyTrackCoverConfig();
        SaveSettings();
        NotifyAllTrackCoversChanged();
        TrackCoversChanged?.Invoke();
    }

    private bool TryCopyCoverToStore(string? sourcePath, out string target)
    {
        target = string.Empty;
        var source = (sourcePath ?? string.Empty).Trim();
        if (source.Length == 0 || !File.Exists(source))
        {
            return false;
        }

        if (!TrackCoverFiles.IsSupported(source))
        {
            _journal.Warn("Обложка трека: поддерживаются PNG, JPG, BMP, GIF и видео (MP4, WebM, MOV, M4V, WMV, AVI, MKV).");
            return false;
        }

        try
        {
            if (new FileInfo(source).Length > TrackCoverFiles.MaxFileSizeBytes(source))
            {
                _journal.Warn("Обложка трека: файл слишком большой.");
                return false;
            }

            var directory = TrackCoversDirectory;
            Directory.CreateDirectory(directory);
            var extension = Path.GetExtension(source).ToLowerInvariant();
            target = Path.Combine(directory, Guid.NewGuid().ToString("N") + extension);
            File.Copy(source, target, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            _journal.Warn("Не удалось сохранить обложку трека: " + ex.Message);
            target = string.Empty;
            return false;
        }
    }

    private static void DeleteTrackCoverFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            var root = Path.GetFullPath(TrackCoversDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(path);
            if (full.StartsWith(root, StringComparison.OrdinalIgnoreCase) && File.Exists(full))
            {
                File.Delete(full);
            }
        }
        catch (Exception)
        {
            // Файл может быть занят — очистка не критична.
        }
    }

    private void NotifyAllTrackCoversChanged()
    {
        var seen = new HashSet<VkAudioTrack>();
        void Apply(IEnumerable<VkAudioTrack>? tracks)
        {
            if (tracks is null)
            {
                return;
            }

            foreach (var track in tracks)
            {
                if (track is not null && seen.Add(track))
                {
                    track.NotifyCoverChanged();
                }
            }
        }

        Apply(Favorites);
        Apply(PinnedTracks);
        Apply(TrackRows.Select(row => row.Track));
        Apply(SearchRows.Select(row => row.Track));
        Apply(SearchResults);
        Apply(PlaylistTracks);
        Apply(MixTracks);
        Apply(FriendFavorites);
        Apply(FriendPlaylistTracks);
        Apply(Top100);
        Apply(ArtistTracks);
        Apply(DownloadedTracks);
        Apply(_favoritesCache);
        if (Player is not null)
        {
            Apply(Player.Queue);
            Apply(Player.Current is null ? null : new[] { Player.Current });
        }

        foreach (var recommendation in Recommendations)
        {
            Apply(recommendation.Tracks);
        }

        if (SelectedRecommendation is { } selectedRecommendation)
        {
            Apply(selectedRecommendation.Tracks);
        }

        Player?.NotifyCoverChanged();
    }
}

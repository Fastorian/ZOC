using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed partial class MusicPlayerViewModel : ObservableObject
{
    public void RemoveFromQueue(string key)
    {
        var currentKey = Current?.Key;
        var remaining = _queue
            .Where(track => !string.Equals(track.Key, key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (remaining.Count == _queue.Count)
        {
            return;
        }

        _queue = remaining;
        _index = currentKey is null
            ? -1
            : remaining.FindIndex(track =>
                string.Equals(track.Key, currentKey, StringComparison.OrdinalIgnoreCase));
        RefreshQueue();
    }

    private void RefreshQueue()
    {
        const int maxVisible = 100;
        Queue.Clear();
        for (var i = Math.Max(0, _index); i < _queue.Count && Queue.Count < maxVisible; i++)
        {
            Queue.Add(_queue[i]);
        }

        OnPropertyChanged(nameof(HasQueue));
    }

    private async Task NextAsync(bool manual)
    {
        if (_queue.Count == 0)
        {
            return;
        }

        if (Shuffle && _queue.Count > 1)
        {
            var candidates = new List<int>();
            for (var i = 0; i < _queue.Count; i++)
            {
                if (i != _index && !_shufflePlayed.Contains(i))
                {
                    candidates.Add(i);
                }
            }

            if (candidates.Count == 0)
            {
                if (!manual)
                {
                    // Очередь проиграна до конца — продолжаем волну от текущего трека.
                    _shufflePlayed.Clear();
                    if (await ExtendQueueWithTrackMixAsync().ConfigureAwait(true))
                    {
                        return;
                    }
                }

                for (var i = 0; i < _queue.Count; i++)
                {
                    if (i != _index)
                    {
                        candidates.Add(i);
                    }
                }
            }

            if (candidates.Count == 0)
            {
                return;
            }

            _index = candidates[_random.Next(candidates.Count)];
            _shufflePlayed.Add(_index);
            await PlayCurrentAsync();
            return;
        }

        _index++;
        if (_index >= _queue.Count)
        {
            if (await ExtendQueueWithTrackMixAsync().ConfigureAwait(true))
            {
                return;
            }

            _shufflePlayed.Clear();
            _index = 0;
        }

        await PlayCurrentAsync();
    }

    private async Task StartTrackMixAsync(VkAudioTrack? track)
    {
        if (track is null)
        {
            return;
        }

        try
        {
            var session = _playbackSession;
            var mix = await _owner.GetTrackMixAsync(track).ConfigureAwait(true);
            if (session != _playbackSession
                || Current is null
                || !string.Equals(Current.Key, track.Key, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var queue = new List<VkAudioTrack> { track };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { track.Key };
            foreach (var item in mix)
            {
                if (seen.Add(item.Key))
                {
                    queue.Add(item);
                }
            }

            if (queue.Count > 1)
            {
                PlayQueue(queue, track);
            }
            else
            {
                StatusText = "Не удалось построить волну по треку.";
            }
        }
        catch (Exception ex)
        {
            StatusText = "Волна по треку: " + ex.Message;
        }
    }

    private async Task<bool> ExtendQueueWithTrackMixAsync()
    {
        if (Current is null)
        {
            return false;
        }

        try
        {
            var session = _playbackSession;
            var current = Current;
            var mix = await _owner.GetTrackMixAsync(current).ConfigureAwait(true);
            if (session != _playbackSession
                || Current is null
                || !ReferenceEquals(Current, current))
            {
                return false;
            }

            var existing = new HashSet<string>(
                _queue.Select(track => track.Key),
                StringComparer.OrdinalIgnoreCase);
            var added = mix
                .Where(track => existing.Add(track.Key))
                .ToList();
            if (added.Count == 0)
            {
                return false;
            }

            var nextIndex = _queue.Count;
            _queue = _queue.Concat(added).ToList();
            _index = nextIndex;
            _shufflePlayed.Clear();
            await PlayCurrentAsync().ConfigureAwait(true);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private async Task PreviousAsync()
    {
        if (_queue.Count == 0)
        {
            return;
        }

        var restart = string.Equals(_backButtonMode, "restart", StringComparison.OrdinalIgnoreCase)
                      || (string.Equals(_backButtonMode, "smart", StringComparison.OrdinalIgnoreCase)
                          && PositionSeconds >= _backButtonThreshold);
        if (restart)
        {
            SeekToCore(0);
            return;
        }

        _index--;
        if (_index < 0)
        {
            _index = _queue.Count - 1;
        }

        await PlayCurrentAsync();
    }

    private async Task ToggleFavoriteAsync()
    {
        var track = Current;
        if (track is null)
        {
            return;
        }

        var makeFavorite = !IsFavorite;
        _favoriteOverride = makeFavorite;
        _favoriteOverrideKey = track.Key;
        track.IsFavorite = makeFavorite;
        NotifyFavoritesChanged();
        try
        {
            if (makeFavorite)
            {
                await _owner.AddTrackToFavoritesAsync(track);
            }
            else
            {
                await _owner.RemoveTrackFromFavoritesAsync(track);
            }
        }
        finally
        {
            _favoriteOverride = null;
            _favoriteOverrideKey = null;
            track.IsFavorite = _owner.IsTrackFavorite(track);
            NotifyFavoritesChanged();
        }
    }

    private void TogglePinned()
    {
        var track = Current;
        if (track is null)
        {
            return;
        }

        _owner.ToggleTrackPinned(track);
    }

    public void SyncCurrentFlags(IEnumerable<VkAudioTrack> tracks)
    {
        var key = Current?.Key;
        foreach (var track in tracks)
        {
            track.IsCurrent = key is not null
                              && string.Equals(track.Key, key, StringComparison.OrdinalIgnoreCase);
        }
    }

    public async Task AddToPlaylistAsync(VkPlaylist playlist)
    {
        if (Current is null)
        {
            return;
        }

        await _owner.AddTrackToPlaylistAsync(playlist, Current);
    }

    public void NotifyFavoritesChanged()
    {
        OnPropertyChanged(nameof(IsFavorite));
        OnPropertyChanged(nameof(FavoriteGlyph));
    }


    private void ApplySpeed()
    {
        if (_speedSwitchInProgress)
        {
            return;
        }

        if (_usingPitch)
        {
            _pitch.Speed = (float)Speed;
            return;
        }

        try
        {
            _player.SpeedRatio = 1.0;
        }
        catch (Exception)
        {
            // РќРµРєРѕС‚РѕСЂС‹Рµ С„РѕСЂРјР°С‚С‹/РєРѕРґРµРєРё РЅРµ РїРѕРґРґРµСЂР¶РёРІР°СЋС‚ РёР·РјРµРЅРµРЅРёРµ СЃРєРѕСЂРѕСЃС‚Рё.
        }

        if (Math.Abs(Speed - 1.0) > 0.001 && _hasSource && Current is not null)
        {
            _ = SwitchToPitchAsync();
        }
    }

    private async Task SwitchToPitchAsync()
    {
        if (_speedSwitchInProgress || Current is null)
        {
            return;
        }

        _speedSwitchInProgress = true;
        _pendingRoomSpeed = null;
        var generation = _playGeneration;
        var track = Current;
        var wasPlaying = IsPlaying;
        var position = _usingPitch ? _pitch.PositionSeconds : _player.Position.TotalSeconds;
        try
        {
            var cached = VkMusicService.GetCachedPlaybackFile(track);
            if (cached is null)
            {
                if (!_usingPitch)
                {
                    _player.Pause();
                }

                IsPlaying = false;
                IsLoading = true;
                LoadProgress = 0;
                var progress = new Progress<double>(percent =>
                {
                    if (generation == _playGeneration)
                    {
                        LoadProgress = percent;
                    }
                });
                cached = await _owner
                    .GetPlaybackFileAsync(track, progress, _playCts?.Token ?? CancellationToken.None)
                    .ConfigureAwait(true);
            }

            if (generation != _playGeneration)
            {
                return;
            }

            _currentLocalFile = cached;
            if (position > 0.5)
            {
                StartPitchPlayback(cached, position, Speed, wasPlaying);
            }
            else
            {
                StartPitchPlayback(cached, 0, Speed, wasPlaying);
            }
        }
        catch (OperationCanceledException)
        {
            // РџРµСЂРµРєР»СЋС‡РёР»РёСЃСЊ РЅР° РґСЂСѓРіРѕР№ С‚СЂРµРє.
        }
        catch (Exception ex)
        {
            if (generation == _playGeneration)
            {
                StatusText = "Не удалось изменить скорость: " + ex.Message;
                Speed = 1.0;
                if (!_usingPitch && _hasSource)
                {
                    try
                    {
                        _player.Position = TimeSpan.FromSeconds(Math.Max(0, position));
                        _player.Play();
                        IsPlaying = true;
                        if (_spectrumConsumers > 0)
                        {
                            StartSpectrum();
                        }
                    }
                    catch (Exception)
                    {
                        // РћСЃС‚Р°РІР»СЏРµРј РєР°Рє РµСЃС‚СЊ.
                    }
                }
            }
        }
        finally
        {
            if (generation == _playGeneration)
            {
                _speedSwitchInProgress = false;
                IsLoading = false;
                LoadProgress = 0;
                if (_pendingRoomSpeed is { } pendingSpeed && Math.Abs(pendingSpeed - Speed) > 0.001)
                {
                    // Пока шёл асинхронный перезапуск, хост успел прислать
                    // другую скорость — применяем актуальную.
                    _pendingRoomSpeed = null;
                    Speed = pendingSpeed;
                }
            }
        }
    }

    private void StartPitchPlayback(string path, double position, double speed, bool play = true)
    {
        try
        {
            StopCrossfade();
            _usingPitch = true;
            _currentLocalFile = path;
            _usingRemote = false;
            _player.Stop();
            _player.Close();
            _hasSource = false;

            _pitch.Speed = (float)speed;
            _pitch.Volume = Volume / 100.0;
            ApplyPitchSettings();
            _pitch.Load(path);
            _pitchGeneration = _pitch.Generation;
            _hasSource = true;
            _roomOpeningInFlight = false;

            var duration = _pitch.DurationSeconds;
            if (duration > 0)
            {
                DurationSeconds = duration;
            }

            if (position > 0.5)
            {
                _pitch.Seek(position);
            }

            var shouldPlay = play && !_pauseAfterRestart;
            if (shouldPlay)
            {
                _pitch.Play();
            }

            _owner.SyncMixerVolume();
            IsPlaying = shouldPlay;
            IsLoading = false;
            LoadProgress = 0;
            StatusText = string.Empty;
            if (shouldPlay && _spectrumConsumers > 0)
            {
                StartSpectrum();
            }

            UpdatePitchPosition();
            ApplyPendingResume(clear: true);
            _ = PrefetchNextAsync();

            if (!shouldPlay)
            {
                _pitch.Pause();
                IsPlaying = false;
                _spectrum.Stop();
            }
        }
        catch (Exception ex)
        {
            try
            {
                _pitch.Stop();
            }
            catch (Exception)
            {
                // Р”РІРёР¶РѕРє РјРѕРі РЅРµ СѓСЃРїРµС‚СЊ Р·Р°РіСЂСѓР·РёС‚СЊСЃСЏ.
            }

            _usingPitch = false;
            _hasSource = false;
            _roomOpeningInFlight = false;
            _spectrum.Stop();
            StatusText = "Ошибка воспроизведения: " + ex.Message;
            IsPlaying = false;
        }
    }

    private void BeginVolumeFade()
    {
        StopCrossfade();
        _volumeFadeStarted = DateTime.UtcNow;
        _player.Volume = 0;
        _volumeFadeTimer.Stop();
        _volumeFadeTimer.Start();
    }

    private void StepVolumeFade()
    {
        var elapsed = (DateTime.UtcNow - _volumeFadeStarted).TotalMilliseconds;
        var progress = Math.Clamp(elapsed / 280.0, 0, 1);
        _player.Volume = (Volume / 100.0) * progress;
        if (progress >= 1)
        {
            _volumeFadeTimer.Stop();
            // Рљ СЌС‚РѕРјСѓ РјРѕРјРµРЅС‚Сѓ Р°СѓРґРёРѕСЃРµСЃСЃРёСЏ РЅРѕРІРѕРіРѕ С‚СЂРµРєР° СѓР¶Рµ СЃРѕР·РґР°РЅР° вЂ”
            // РїСЂРёРјРµРЅСЏРµРј СЃРѕС…СЂР°РЅС‘РЅРЅСѓСЋ РіСЂРѕРјРєРѕСЃС‚СЊ РјРёРєС€РµСЂР° РµС‰С‘ СЂР°Р·.
            _owner.SyncMixerVolume();
        }
    }

    private void StopVolumeFade()
    {
        StopCrossfade();
        _volumeFadeTimer.Stop();
        _player.Volume = Volume / 100.0;
        _pitch.Volume = Volume / 100.0;
    }

    private void MaybeStartCrossfade(double position)
    {
        if (_roomControlled)
        {
            return;
        }

        if (_crossfadeSeconds <= 0
            || _crossfadeActive
            || !IsPlaying
            || _volumeFadeTimer.IsEnabled)
        {
            return;
        }

        var duration = DurationSeconds;
        if (duration <= 0)
        {
            return;
        }

        var remaining = duration - position;
        if (remaining <= 0.15 || remaining > _crossfadeSeconds)
        {
            return;
        }

        _crossfadeActive = true;
        var total = Math.Max(0.1, remaining);
        var start = DateTime.UtcNow;
        var baseVolume = Volume / 100.0;
        _crossfadeTimer?.Stop();
        _crossfadeTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(25),
        };
        _crossfadeTimer.Tick += (_, _) =>
        {
            if (!_crossfadeActive)
            {
                _crossfadeTimer?.Stop();
                return;
            }

            var progress = Math.Clamp(
                (DateTime.UtcNow - start).TotalSeconds / total,
                0,
                1);
            var target = baseVolume * (1 - progress);
            _player.Volume = target;
            _pitch.Volume = target;
            if (progress >= 1)
            {
                StopCrossfade();
            }
        };
        _crossfadeTimer.Start();
    }

    private void StopCrossfade()
    {
        _crossfadeActive = false;
        _crossfadeTimer?.Stop();
        _crossfadeTimer = null;
    }

    private void SilenceCurrent()
    {
        _suppressMediaEnded = true;
        _volumeFadeTimer.Stop();
        try
        {
            _player.Stop();
            _player.Close();
        }
        catch (Exception)
        {
            // РџР»РµРµСЂ РјРѕРі Р±С‹С‚СЊ СѓР¶Рµ Р·Р°РєСЂС‹С‚.
        }

        _hasSource = false;
    }

    private void StopPitchEngine()
    {
        if (!_usingPitch)
        {
            return;
        }

        _usingPitch = false;
        try
        {
            _pitch.Stop();
            _pitch.ReleasePlayback();
        }
        catch (Exception)
        {
            // РќРµ РєСЂРёС‚РёС‡РЅРѕ.
        }
    }

    private void OnPitchEnded(int generation)
    {
        // Событие приходит из ThreadPool, где Application.Current недоступен —
        // используем диспетчер UI-потока, запомненный при создании плеера.
        var dispatcher = _uiDispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
        {
            return;
        }

        dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_usingPitch || generation != _pitchGeneration)
            {
                return;
            }

            if (_roomControlled)
            {
                _roomEndedKey = Current?.Key;
                IsPlaying = false;
                _spectrum.Stop();
                RaiseRoomRequest(new RoomPlaybackRequest(RoomPlaybackRequestKind.TrackEnded));
                return;
            }

            if (Repeat)
            {
                StopCrossfade();
                _pitch.Volume = Volume / 100.0;
                _pitch.Seek(0);
                _pitch.Play();
                IsPlaying = true;
                return;
            }

            _ = NextAsync(false);
        }));
    }

    public void StopAndClose()
    {
        Stop();
        _owner.ClearPlaybackState();
    }

    public void Stop()
    {
        _playCts?.Cancel();
        _playCts?.Dispose();
        _playCts = null;
        _playGeneration++;
        _playbackSession++;
        _isSeeking = false;
        _speedSwitchInProgress = false;
        _usingRemote = false;
        _remoteFallbackKey = null;
        _currentLocalFile = null;
        _retriedLocalKey = null;
        StopCrossfade();
        _volumeFadeTimer.Stop();
        _audioSettingsTimer?.Stop();
        _audioSettingsDirty = false;
        _pauseAfterRestart = false;
        _pendingResumeSeconds = 0;
        _pendingResumeKey = null;
        _roomEndedKey = null;
        _roomSeekRequested = false;
        _pendingRoomSpeed = null;
        _roomOpeningInFlight = false;
        _roomRestartNotBefore = 0;
        _prefetchKey = null;
        _prefetchCts?.Cancel();
        _prefetchCts?.Dispose();
        _prefetchCts = null;
        _player.Volume = Volume / 100.0;
        StopPitchEngine();
        SilenceCurrent();
        _spectrum.Stop();
        _pendingBands = null;
        _pendingBass = 0;
        _pendingMid = 0;
        _pendingHigh = 0;
        SpectrumBands = Array.Empty<float>();
        BassLevel = 0;
        MidLevel = 0;
        HighLevel = 0;
        Current = null;
        _queue = Array.Empty<VkAudioTrack>();
        _index = -1;
        _shufflePlayed.Clear();
        Queue.Clear();
        OnPropertyChanged(nameof(HasQueue));
        IsPlaying = false;
        IsLoading = false;
        LoadProgress = 0;
        StatusText = string.Empty;
        PositionSeconds = 0;
        DurationSeconds = 0;
    }

    private void SeekToCore(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return;
        }

        StopCrossfade();
        if (!_volumeFadeTimer.IsEnabled)
        {
            _player.Volume = Volume / 100.0;
            _pitch.Volume = Volume / 100.0;
        }

        // MediaPlayer.Position takes a moment to settle. Hold the old timer
        // Hold the seek value briefly so the slider does not jump back while seeking.
        _seekHoldUntil = Environment.TickCount64 + 700;
        PositionSeconds = seconds;
        _spectrum.UpdatePosition(seconds);

        // Р”Р°Р¶Рµ РµСЃР»Рё РѕС‚РѕР±СЂР°Р¶Р°РµРјР°СЏ РїРѕР·РёС†РёСЏ РЅРµ РёР·РјРµРЅРёР»Р°СЃСЊ (РЅР°РїСЂРёРјРµСЂ, РїРѕРІС‚РѕСЂРЅРѕРµ
        // РѕС‚РєСЂС‹С‚РёРµ С‚РѕРіРѕ Р¶Рµ С‚СЂРµРєР°), С„РёР·РёС‡РµСЃРєРё РїРµСЂРµРјР°С‚С‹РІР°РµРј РїР»РµРµСЂ.
        if (_usingPitch)
        {
            _pitch.Seek(seconds);
        }
        else if (_hasSource)
        {
            _player.Position = TimeSpan.FromSeconds(Math.Max(0, seconds));
        }

        // РћР±РЅРѕРІР»СЏРµРј РєР°СЂР°РѕРєРµ СЃСЂР°Р·Сѓ, РґР°Р¶Рµ РµСЃР»Рё РІРѕСЃРїСЂРѕРёР·РІРµРґРµРЅРёРµ РЅР° РїР°СѓР·Рµ.
        UpdateLyricsHighlight(seconds);
    }

    public void BeginSeek() => _isSeeking = true;

    public void EndSeek()
    {
        var wasSeeking = _isSeeking;
        _isSeeking = false;
        if (wasSeeking && _roomControlled)
        {
            // В комнате перемотка согласуется с хостом: остальные участники
            // переместятся на ту же позицию.
            _roomSeekRequested = true;
            _seekHoldUntil = Environment.TickCount64 + 900;
            RaiseRoomRequest(new RoomPlaybackRequest(RoomPlaybackRequestKind.Seek, Math.Max(0, _positionSeconds)));
            return;
        }

        if (wasSeeking && _hasSource)
        {
            var target = Math.Max(0, _positionSeconds);
            _spectrum.UpdatePosition(target);
            if (_usingPitch)
            {
                _pitch.Seek(target);
            }
            else
            {
                _player.Position = TimeSpan.FromSeconds(target);
            }
        }
        // MediaPlayer.Position РѕР±РЅРѕРІР»СЏРµС‚СЃСЏ РЅРµ РјРіРЅРѕРІРµРЅРЅРѕ вЂ” РЅРµ РґР°С‘Рј С‚Р°Р№РјРµСЂСѓ
        // РѕС‚РєР°С‚РёС‚СЊ РїРѕР»Р·СѓРЅРѕРє РЅР°Р·Р°Рґ СЃСЂР°Р·Сѓ РїРѕСЃР»Рµ РѕС‚РїСѓСЃРєР°РЅРёСЏ.
        _seekHoldUntil = Environment.TickCount64 + 450;
    }

    private void UpdatePosition()
    {
        // РЎС‚СЂР°С…РѕРІРєР° РѕС‚ РїРѕС‚РµСЂСЏРЅРЅРѕРіРѕ MouseUp/ LostMouseCapture: РёРЅР°С‡Рµ РїСЂРѕРіСЂРµСЃСЃ
        // РјРѕРі В«Р·Р°РІРёСЃРЅСѓС‚СЊВ» РЅР°РІСЃРµРіРґР° РїРѕСЃР»Рµ РїРµСЂРµС‚Р°СЃРєРёРІР°РЅРёСЏ РїРѕР»Р·СѓРЅРєР°.
        if (_isSeeking && Mouse.LeftButton == MouseButtonState.Released)
        {
            _isSeeking = false;
        }

        if (Environment.TickCount64 < _seekHoldUntil)
        {
            return;
        }

        if (_usingPitch)
        {
            if (!_isSeeking && _hasSource)
            {
                UpdatePitchPosition();
            }

            return;
        }

        if (_player.NaturalDuration.HasTimeSpan)
        {
            UpdateDuration();
        }

        if (_isSeeking || !_hasSource)
        {
            return;
        }

        var position = _player.Position.TotalSeconds;
        _updatingPosition = true;
        PositionSeconds = position;
        _updatingPosition = false;
        _spectrum.UpdatePosition(position);
        UpdateLyricsHighlight(position);
        MaybeStartCrossfade(position);
        PrefetchNearEnd(position);
    }

    private void UpdatePitchPosition()
    {
        var duration = _pitch.DurationSeconds;
        if (duration > 0)
        {
            DurationSeconds = duration;
        }

        _updatingPosition = true;
        PositionSeconds = _pitch.PositionSeconds;
        _updatingPosition = false;
        _spectrum.UpdatePosition(PositionSeconds);
        UpdateLyricsHighlight(PositionSeconds);
        MaybeStartCrossfade(PositionSeconds);
        PrefetchNearEnd(PositionSeconds);
    }

    private void UpdateDuration()
    {
        if (_player.NaturalDuration.HasTimeSpan)
        {
            DurationSeconds = _player.NaturalDuration.TimeSpan.TotalSeconds;
        }
    }

    private static string FormatTime(double seconds)
    {
        if (seconds <= 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return "0:00";
        }

        var time = TimeSpan.FromSeconds(seconds);
        return time.TotalHours >= 1
            ? time.ToString(@"h\:mm\:ss")
            : time.ToString(@"m\:ss");
    }
}

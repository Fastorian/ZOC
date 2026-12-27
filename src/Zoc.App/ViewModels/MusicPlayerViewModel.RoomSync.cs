using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Threading;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public enum RoomPlaybackRequestKind
{
    Toggle,
    Seek,
    Speed,
    Next,
    Previous,
    SelectTrack,
    PlayTracks,
    TrackEnded,
}

public sealed record RoomPlaybackRequest(
    RoomPlaybackRequestKind Kind,
    double Value = 0,
    VkAudioTrack? Track = null);

/// <summary>
/// Режим «Аудиопати»: пока комната активна, плеер не выполняет действия
/// пользователя локально, а отправляет запрос хосту комнаты и применяет
/// авторитетное состояние, полученное от хоста.
/// </summary>
public sealed partial class MusicPlayerViewModel
{
    private const double RoomDriftThresholdSeconds = 0.7;

    private readonly Dispatcher? _uiDispatcher;
    private bool _roomControlled;
    private bool _roomApplying;
    private bool _roomSeekRequested;
    private string? _roomEndedKey;
    private double? _pendingRoomSpeed;
    private bool _roomOpeningInFlight;
    private long _roomRestartNotBefore;

    public event Action<RoomPlaybackRequest>? RoomRequested;

    public bool IsRoomControlled => _roomControlled;

    public bool IsRoomPlaybackSettled =>
        _roomControlled
        && _hasSource
        && !IsLoading
        && !_speedSwitchInProgress
        && !_isSeeking
        && Current is not null
        && _roomEndedKey is null;

    public IReadOnlyList<VkAudioTrack> QueueTracks => _queue;
    public int QueueIndex => _index;

    public void EnterRoomMode()
    {
        Stop();
        _roomControlled = true;
        _roomApplying = false;
        _roomSeekRequested = false;
        _roomEndedKey = null;
        _pendingRoomSpeed = null;
    }

    public void LeaveRoomMode()
    {
        _roomControlled = false;
        _roomApplying = false;
        _roomSeekRequested = false;
        _roomEndedKey = null;
        _pendingRoomSpeed = null;
        Stop();
    }

    private void RaiseRoomRequest(RoomPlaybackRequest request)
    {
        if (!_roomControlled)
        {
            return;
        }

        try
        {
            RoomRequested?.Invoke(request);
        }
        catch (Exception)
        {
            // Ошибка обработчика не должна ломать плеер.
        }
    }

    /// <summary>
    /// Применяет авторитетное состояние комнаты: очередь, текущий трек,
    /// позицию, скорость и паузу. Вызывать только в UI-потоке.
    /// </summary>
    public void ApplyRoomPlayback(
        IReadOnlyList<VkAudioTrack> tracks,
        int currentIndex,
        bool isPlaying,
        double positionSeconds,
        double speed)
    {
        if (!_roomControlled || _roomApplying)
        {
            return;
        }

        var normalizedSpeed = AudioPartyProtocol.ClampSpeed(speed);
        var targetPosition = double.IsNaN(positionSeconds) || double.IsInfinity(positionSeconds) || positionSeconds < 0
            ? 0
            : positionSeconds;
        if (currentIndex < 0 || currentIndex >= tracks.Count)
        {
            if (tracks.Count == 0 && (Current is not null || _queue.Count > 0))
            {
                _roomApplying = true;
                try
                {
                    Stop();
                }
                finally
                {
                    _roomApplying = false;
                }
            }

            return;
        }

        _roomApplying = true;
        try
        {
            var targetTrack = tracks[currentIndex];
            var sameTrack = Current is not null
                            && string.Equals(Current.Key, targetTrack.Key, StringComparison.OrdinalIgnoreCase);
            if (!sameTrack)
            {
                _roomEndedKey = null;
                _pendingRoomSpeed = null;
                _roomSeekRequested = false;
                if (Math.Abs(_speed - normalizedSpeed) > 0.001)
                {
                    // Меняем скорость «тихо», без перезапуска текущего трека:
                    // новый трек сразу откроется с нужной скоростью.
                    _speed = normalizedSpeed;
                    OnPropertyChanged(nameof(Speed));
                    UpdateSpeedOptions();
                }

                var newQueue = tracks.ToList();
                var track = newQueue[currentIndex];
                _pendingResumeSeconds = targetPosition;
                _pendingResumeKey = track.Key;
                _pauseAfterRestart = !isPlaying;
                PlayQueue(newQueue, track, keepResume: true);
                return;
            }

            // Тот же трек: обновляем очередь, не перезапуская воспроизведение.
            var queue = tracks.ToList();
            queue[currentIndex] = Current!;
            _queue = queue;
            _index = currentIndex;
            RefreshQueue();

            if (string.Equals(_roomEndedKey, Current!.Key, StringComparison.OrdinalIgnoreCase))
            {
                var duration = DurationSeconds > 0 ? DurationSeconds : Current.Duration;
                if (isPlaying && (duration <= 0 || targetPosition < duration - 0.5))
                {
                    // Хост запустил трек заново (повтор или очередь из одного трека).
                    _roomEndedKey = null;
                    _pendingResumeSeconds = targetPosition;
                    _pendingResumeKey = Current.Key;
                    _pauseAfterRestart = false;
                    _ = PlayCurrentAsync();
                }

                return;
            }

            if (Math.Abs(_speed - normalizedSpeed) > 0.001)
            {
                if (_speedSwitchInProgress)
                {
                    _pendingRoomSpeed = normalizedSpeed;
                }
                else
                {
                    Speed = normalizedSpeed;
                }
            }

            if (!_isSeeking)
            {
                if (!_hasSource || IsLoading || _speedSwitchInProgress)
                {
                    _pendingResumeSeconds = targetPosition;
                    _pendingResumeKey = Current!.Key;
                }
                else if (_roomSeekRequested
                         || Math.Abs(PositionSeconds - targetPosition) > RoomDriftThresholdSeconds)
                {
                    _roomSeekRequested = false;
                    SeekToCore(targetPosition);
                }
            }

            if (!_hasSource || IsLoading || _speedSwitchInProgress)
            {
                _pauseAfterRestart = !isPlaying;
                if (isPlaying)
                {
                    // Источник пропал (ошибка загрузки/сети), а хост играет —
                    // повторяем загрузку, иначе гость так и останется на паузе.
                    TryRecoverRoomSourceCore(targetPosition);
                }
            }
            else if (IsPlaying != isPlaying)
            {
                _pauseAfterRestart = false;
                if (isPlaying)
                {
                    ResumePlaybackCore();
                }
                else
                {
                    PausePlaybackCore();
                }
            }
        }
        finally
        {
            _roomApplying = false;
        }
    }

    /// <summary>
    /// Если у комнатного плеера нет источника (загрузка не удалась), а по состоянию
    /// комнаты трек должен играть — запускает повторную загрузку с нужной позиции.
    /// </summary>
    public bool TryRecoverRoomSource(bool isPlaying, double positionSeconds)
    {
        if (!isPlaying)
        {
            return false;
        }

        return TryRecoverRoomSourceCore(Math.Max(0, positionSeconds));
    }

    private bool TryRecoverRoomSourceCore(double targetPosition)
    {
        if (!_roomControlled
            || _roomOpeningInFlight
            || IsLoading
            || _speedSwitchInProgress
            || _hasSource
            || Current is null
            || _roomEndedKey is not null)
        {
            return false;
        }

        if (Environment.TickCount64 < _roomRestartNotBefore)
        {
            return false;
        }

        _roomRestartNotBefore = Environment.TickCount64 + 3000;
        _pendingResumeSeconds = Math.Max(0, targetPosition);
        _pendingResumeKey = Current.Key;
        _pauseAfterRestart = false;
        _ = PlayCurrentAsync();
        return true;
    }

    public void SeekTo(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return;
        }

        if (_roomControlled && !_roomApplying)
        {
            _roomSeekRequested = true;
            _seekHoldUntil = Environment.TickCount64 + 900;
            RaiseRoomRequest(new RoomPlaybackRequest(RoomPlaybackRequestKind.Seek, seconds));
            return;
        }

        SeekToCore(seconds);
    }

    private void PausePlaybackCore()
    {
        if (_usingPitch)
        {
            StopCrossfade();
            _pitch.Volume = Volume / 100.0;
            _pitch.Pause();
            IsPlaying = false;
            _spectrum.Stop();
            SaveResumeState();
            return;
        }

        StopCrossfade();
        _player.Volume = Volume / 100.0;
        _player.Pause();
        IsPlaying = false;
        _spectrum.Stop();
        SaveResumeState();
    }

    private void ResumePlaybackCore()
    {
        if (_usingPitch)
        {
            _pitch.Volume = Volume / 100.0;
            _pitch.Play();
            IsPlaying = true;
            if (_spectrumConsumers > 0)
            {
                StartSpectrum();
            }

            return;
        }

        if (!_volumeFadeTimer.IsEnabled)
        {
            _player.Volume = Volume / 100.0;
            _pitch.Volume = Volume / 100.0;
        }

        _player.Play();
        IsPlaying = true;
        if (_spectrumConsumers > 0)
        {
            StartSpectrum();
        }
    }

    private async Task DownloadCurrentAsync()
    {
        var track = Current;
        if (track is null)
        {
            return;
        }

        await _owner.DownloadTrackAsync(track);
    }
}

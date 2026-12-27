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
    public double Speed
    {
        get => _speed;
        private set
        {
            if (!Set(ref _speed, value))
            {
                return;
            }

            ApplySpeed();
            UpdateSpeedOptions();
        }
    }

    public IReadOnlyList<MusicSpeedOption> SpeedOptions => _speedOptions;

    public void SelectSpeed(double value)
    {
        if (_roomControlled)
        {
            RaiseRoomRequest(new RoomPlaybackRequest(
                RoomPlaybackRequestKind.Speed,
                AudioPartyProtocol.ClampSpeed(value)));
            return;
        }

        Speed = value;
    }

    public double BassLevel
    {
        get => _bassLevel;
        private set => Set(ref _bassLevel, value);
    }

    public double MidLevel
    {
        get => _midLevel;
        private set => Set(ref _midLevel, value);
    }

    public double HighLevel
    {
        get => _highLevel;
        private set => Set(ref _highLevel, value);
    }

    public float[] SpectrumBands
    {
        get => _spectrumBands;
        private set => Set(ref _spectrumBands, value);
    }

    public void EnableSpectrum()
    {
        _spectrumConsumers++;
        if (!_spectrumWatchdog.IsEnabled)
        {
            // Сторож работает только пока есть хотя бы один потребитель спектра.
            _spectrumWatchdog.Start();
        }

        if (_spectrumConsumers == 1 && IsPlaying)
        {
            StartSpectrum();
        }
    }

    /// <summary>Нужен ли анализатор спектра выбранному стилю прогресс-бара (bars/spectrum/wave).</summary>
    private bool SpectrumProgressStyleActive =>
        Background is not { } background
        || background.IsProgressBars
        || background.IsProgressSpectrum
        || background.IsProgressWave
        || background.IsPlayerProgressBars
        || background.IsPlayerProgressSpectrum
        || background.IsPlayerProgressWave;

    private void Background_PropertyChangedForSpectrum(
        object? sender,
        System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MusicBackgroundViewModel.IsProgressBars)
            or nameof(MusicBackgroundViewModel.IsProgressSpectrum)
            or nameof(MusicBackgroundViewModel.IsProgressWave)
            or nameof(MusicBackgroundViewModel.IsPlayerProgressBars)
            or nameof(MusicBackgroundViewModel.IsPlayerProgressSpectrum)
            or nameof(MusicBackgroundViewModel.IsPlayerProgressWave))
        {
            SyncSpectrumWithProgressStyle();
        }
    }

    private void SyncSpectrumWithProgressStyle()
    {
        if (_spectrumConsumers <= 0)
        {
            return;
        }

        if (SpectrumProgressStyleActive && IsPlaying)
        {
            StartSpectrum();
            return;
        }

        if (_spectrum.IsRunning)
        {
            _spectrum.Stop();
        }

        _pendingBands = null;
        BassLevel = 0;
        MidLevel = 0;
        HighLevel = 0;
        if (SpectrumBands.Length > 0)
        {
            SpectrumBands = Array.Empty<float>();
        }
    }

    private void StartSpectrum()
    {
        if (_spectrumConsumers <= 0 || !SpectrumProgressStyleActive)
        {
            if (_spectrum.IsRunning)
            {
                _spectrum.Stop();
            }

            return;
        }

        // Анализируем только локальный файл текущего трека, а не
        // системный аудиовыход: так визуализация реагирует лишь на музыку ZOC.
        var file = _currentLocalFile;
        if (string.IsNullOrWhiteSpace(file)
            || _usingRemote
            || !File.Exists(file))
        {
            if (_spectrum.IsRunning)
            {
                _spectrum.Stop();
            }

            return;
        }

        var position = _usingPitch
            ? _pitch.PositionSeconds
            : _hasSource
                ? _player.Position.TotalSeconds
                : PositionSeconds;
        if (double.IsNaN(position) || double.IsInfinity(position) || position < 0)
        {
            position = Math.Max(0, PositionSeconds);
        }

        _spectrum.Start(file, position);
    }

    public void DisableSpectrum()
    {
        _spectrumConsumers = Math.Max(0, _spectrumConsumers - 1);
        if (_spectrumConsumers > 0)
        {
            return;
        }

        _spectrumWatchdog.Stop();
        _spectrum.Stop();
        _pendingBands = null;
        BassLevel = 0;
        MidLevel = 0;
        HighLevel = 0;
        SpectrumBands = Array.Empty<float>();
    }

    private void OnSpectrumLevels(double bass, double mid, double high)
    {
        _pendingBass = bass;
        _pendingMid = mid;
        _pendingHigh = high;
        DispatchSpectrum();
    }

    private void OnSpectrumBands(float[] bands)
    {
        _pendingBands = bands;
        DispatchSpectrum();
    }

    private void DispatchSpectrum()
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            if (_spectrumDispatchPending)
            {
                return;
            }

            _spectrumDispatchPending = true;
            dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() =>
                {
                    _spectrumDispatchPending = false;
                    BassLevel = _pendingBass;
                    MidLevel = _pendingMid;
                    HighLevel = _pendingHigh;
                    if (_pendingBands is { Length: > 0 } bands)
                    {
                        SpectrumBands = bands;
                    }
                }));
            return;
        }

        BassLevel = _pendingBass;
        MidLevel = _pendingMid;
        HighLevel = _pendingHigh;
        if (_pendingBands is { Length: > 0 } bands)
        {
            SpectrumBands = bands;
        }
    }

    private void UpdateSpeedOptions()
    {
        if (_speedOptions is null)
        {
            return;
        }

        foreach (var option in _speedOptions)
        {
            option.IsSelected = Math.Abs(option.Value - Speed) < 0.001;
        }
    }

    public IReadOnlyList<VkPlaylist> Playlists => _owner.Playlists;

    private void InitializePlayer()
    {
        _player.Volume = Volume / 100.0;
        ApplySpeed();
        _player.MediaEnded += (_, _) =>
        {
            if (_usingPitch || _speedSwitchInProgress || _suppressMediaEnded)
            {
                return;
            }

            if (_roomControlled)
            {
                // В комнате трек завершает хост: он переключает очередь
                // и рассылает новое состояние всем участникам.
                _roomEndedKey = Current?.Key;
                IsPlaying = false;
                _spectrum.Stop();
                RaiseRoomRequest(new RoomPlaybackRequest(RoomPlaybackRequestKind.TrackEnded));
                return;
            }

            if (Repeat)
            {
                StopCrossfade();
                _player.Position = TimeSpan.Zero;
                _player.Volume = Volume / 100.0;
                _pitch.Volume = Volume / 100.0;
                _player.Play();
                IsPlaying = true;
                return;
            }

            _ = NextAsync(false);
        };
        _player.MediaFailed += (_, e) =>
        {
            StopVolumeFade();
            _sourceOpenedGeneration = 0;
            _roomOpeningInFlight = false;
            IsPlaying = false;
            if (_usingRemote && Current is not null && _remoteFallbackKey == Current.Key)
            {
                // CDN VK РјРѕР¶РµС‚ РЅРµ РѕС‚РґР°С‚СЊ РїРѕС‚РѕРє Р±РµР· РЅСѓР¶РЅС‹С… Р·Р°РіРѕР»РѕРІРєРѕРІ вЂ” РєР°С‡Р°РµРј С„Р°Р№Р».
                _usingRemote = false;
                _remoteFallbackKey = null;
                _ = PlayFromLocalCacheAsync(Current, CancellationToken.None);
                return;
            }

            // РџРѕРІСЂРµР¶РґС‘РЅРЅС‹Р№ С„Р°Р№Р» РєСЌС€Р° Р»РµС‡РёРј РѕРґРёРЅ СЂР°Р·: СѓРґР°Р»СЏРµРј Рё РєР°С‡Р°РµРј Р·Р°РЅРѕРІРѕ.
            if (!_usingRemote
                && Current is not null
                && _currentLocalFile is { Length: > 0 } brokenFile
                && File.Exists(brokenFile))
            {
                var deleted = false;
                try
                {
                    File.Delete(brokenFile + ".clean");
                    File.Delete(brokenFile);
                    deleted = true;
                }
                catch (Exception)
                {
                    // Р¤Р°Р№Р» Р·Р°РЅСЏС‚ вЂ” РїРѕРїСЂРѕР±СѓРµРј РІ СЃР»РµРґСѓСЋС‰РёР№ СЂР°Р·.
                }

                _currentLocalFile = null;
                if (deleted
                    && !string.Equals(_retriedLocalKey, Current.Key, StringComparison.OrdinalIgnoreCase))
                {
                    _retriedLocalKey = Current.Key;
                    _ = PlayFromLocalCacheAsync(Current, CancellationToken.None);
                    return;
                }
            }

            // Источник не открылся — в комнате это сигнал повторить загрузку трека.
            _hasSource = false;
            _spectrum.Stop();
            StatusText = "Не удалось воспроизвести трек: " + e.ErrorException?.Message;
        };
        _player.MediaOpened += (_, _) =>
        {
            _sourceOpenedGeneration = _playGeneration;
            _roomOpeningInFlight = false;
            _usingRemote = false;
            _remoteFallbackKey = null;
            _retriedLocalKey = null;
            _suppressMediaEnded = false;
            IsPlaying = true;
            _owner.SyncMixerVolume();
            // РџР»Р°РІРЅРѕ РїРѕРґРЅРёРјР°РµРј РіСЂРѕРјРєРѕСЃС‚СЊ: РїРµСЂРІС‹Рµ Р±СѓС„РµСЂС‹ РїРѕС‚РѕРєР°/РґРµРєРѕРґРµСЂР°
            // РёРЅРѕРіРґР° РґР°СЋС‚ С‰РµР»С‡РѕРє РёР»Рё С€РёРїРµРЅРёРµ РЅР° СЃС‚Р°СЂС‚Рµ С‚СЂРµРєР°.
            BeginVolumeFade();
            ApplySpeed();
            UpdateDuration();
            ApplyPendingResume(clear: true);
            if (IsPlaying && _spectrumConsumers > 0)
            {
                StartSpectrum();
            }
        };
    }

    public void PlayResumedTrack(VkAudioTrack track, double position, bool pause = false)
    {
        _pendingResumeSeconds = Math.Max(0, position);
        _pendingResumeKey = track.Key;
        _pauseAfterRestart = pause;
        PlayQueue(new[] { track }, track, keepResume: true);
    }

    public void RestartForAudioSettings(bool resume)
    {
        if (Current is null)
        {
            return;
        }

        _pendingResumeSeconds = Math.Max(0, PositionSeconds);
        _pendingResumeKey = Current.Key;
        _pauseAfterRestart = !resume;
        _ = PlayCurrentAsync();
    }

    private void ApplyPendingResume(bool clear = false)
    {
        // Р¦РµР»СЊ РІРѕСЃСЃС‚Р°РЅРѕРІР»РµРЅРёСЏ РѕС‚РЅРѕСЃРёС‚СЃСЏ Рє РєРѕРЅРєСЂРµС‚РЅРѕРјСѓ С‚СЂРµРєСѓ. Р•СЃР»Рё РѕС‡РµСЂРµРґСЊ
        // СѓР¶Рµ РїРµСЂРµРєР»СЋС‡РёР»Р°СЃСЊ, РЅРµ РїРµСЂРµРјР°С‚С‹РІР°РµРј РЅРѕРІС‹Р№ С‚СЂРµРє РЅР° СЃС‚Р°СЂСѓСЋ РїРѕР·РёС†РёСЋ.
        if (!string.IsNullOrWhiteSpace(_pendingResumeKey)
            && !string.Equals(Current?.Key, _pendingResumeKey, StringComparison.Ordinal))
        {
            _pendingResumeSeconds = 0;
            _pendingResumeKey = null;
            _pauseAfterRestart = false;
            return;
        }

        if (_pendingResumeSeconds <= 0.5)
        {
            _pendingResumeSeconds = 0;
            if (_pauseAfterRestart)
            {
                PauseAfterResume();
                if (clear)
                {
                    _pauseAfterRestart = false;
                }
            }

            if (clear)
            {
                _pendingResumeKey = null;
            }

            return;
        }

        // РќРµ РѕР±РЅСѓР»СЏРµРј С†РµР»СЊ: MediaOpened РјРѕР¶РµС‚ РїСЂРёР№С‚Рё РїРѕР·Р¶Рµ, Рё С‚РѕРіРґР°
        // РїРѕР·РёС†РёСЋ РЅСѓР¶РЅРѕ РїСЂРёРјРµРЅРёС‚СЊ РµС‰С‘ СЂР°Р·, СѓР¶Рµ Рє РѕС‚РєСЂС‹С‚РѕРјСѓ РјРµРґРёР°.
        var position = _pendingResumeSeconds;
        SeekToCore(position);
        if (clear)
        {
            _pendingResumeSeconds = 0;
            _pendingResumeKey = null;
        }

        if (_pauseAfterRestart)
        {
            PauseAfterResume();
            if (clear)
            {
                _pauseAfterRestart = false;
            }
        }
    }

    private void PauseAfterResume()
    {
        StopVolumeFade();
        if (_usingPitch)
        {
            _pitch.Pause();
        }
        else
        {
            _player.Pause();
        }

        IsPlaying = false;
        _spectrum.Stop();
    }

    public void PlayQueue(
        IEnumerable<VkAudioTrack> tracks,
        VkAudioTrack current,
        bool keepResume = false)
    {
        if (_roomControlled && !_roomApplying)
        {
            // В комнате выбор трека из библиотеки добавляет его в общую
            // очередь и включает у всех участников.
            RaiseRoomRequest(new RoomPlaybackRequest(RoomPlaybackRequestKind.PlayTracks, Track: current));
            return;
        }

        if (!keepResume)
        {
            _pendingResumeSeconds = 0;
            _pendingResumeKey = null;
            _pauseAfterRestart = false;
        }

        _queue = tracks.ToList();
        _index = -1;
        _shufflePlayed.Clear();
        for (var i = 0; i < _queue.Count; i++)
        {
            if (_queue[i].Key == current.Key)
            {
                _index = i;
                break;
            }
        }

        if (_index < 0)
        {
            _queue = _queue.Append(current).ToList();
            _index = _queue.Count - 1;
        }

        _ = PlayCurrentAsync();
    }

    private void TogglePlay()
    {
        if (Current is null)
        {
            return;
        }

        if (_roomControlled)
        {
            RaiseRoomRequest(new RoomPlaybackRequest(RoomPlaybackRequestKind.Toggle));
            return;
        }

        // РЇРІРЅРѕРµ РґРµР№СЃС‚РІРёРµ РїРѕР»СЊР·РѕРІР°С‚РµР»СЏ РІР°Р¶РЅРµРµ РїР°СѓР·С‹ РїРѕСЃР»Рµ РІРѕСЃСЃС‚Р°РЅРѕРІР»РµРЅРёСЏ.
        _pauseAfterRestart = false;

        if (!_hasSource)
        {
            _ = PlayCurrentAsync();
            return;
        }

        if (_usingPitch)
        {
            if (IsPlaying)
            {
                StopCrossfade();
                _pitch.Volume = Volume / 100.0;
                _pitch.Pause();
                IsPlaying = false;
                _spectrum.Stop();
                SaveResumeState();
            }
            else
            {
                _pitch.Volume = Volume / 100.0;
                _pitch.Play();
                IsPlaying = true;
                if (_spectrumConsumers > 0)
                {
                    StartSpectrum();
                }
            }

            return;
        }

        if (IsPlaying)
        {
            StopCrossfade();
            _player.Volume = Volume / 100.0;
            _player.Pause();
            IsPlaying = false;
            _spectrum.Stop();
            SaveResumeState();
        }
        else
        {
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
    }

    private void SaveResumeState()
    {
        _owner.SavePlaybackState();
        _owner.SaveSettings();
    }

    private async Task PlayCurrentAsync()
    {
        if (_index < 0 || _index >= _queue.Count)
        {
            return;
        }

        _playCts?.Cancel();
        _playCts?.Dispose();
        _playCts = new CancellationTokenSource();
        var token = _playCts.Token;
        _prefetchCts?.Cancel();
        var generation = ++_playGeneration;
        _sourceOpenedGeneration = 0;
        _roomOpeningInFlight = true;
        _isSeeking = false;
        _speedSwitchInProgress = false;
        _retriedLocalKey = null;
        _shufflePlayed.Add(_index);
        StopPitchEngine();
        SilenceCurrent();

        var requestedTrack = _queue[_index];
        Current = requestedTrack;
        var mayLookupUncensored = !requestedTrack.IsLocalDownload
                                  && (requestedTrack.IsCensored
                                      || requestedTrack.IsAdult
                                      || (string.Equals(requestedTrack.Service, "yandex", StringComparison.OrdinalIgnoreCase)
                                          && CensorBypassService.IsCensored(requestedTrack.Id)))
                                  && !VkMusicService.HasCleanCachedPlayback(requestedTrack);
        if (mayLookupUncensored)
        {
            IsLoading = true;
            StatusText = "Загружаю трек…";
        }

        try
        {
            var resolveProgress = new Progress<string>(text =>
            {
                if (generation == _playGeneration)
                {
                    StatusText = text;
                }
            });
            var resolvedTrack = await _owner.EnsurePlayableAsync(requestedTrack, token, resolveProgress)
                .ConfigureAwait(true);
            if (generation != _playGeneration)
            {
                // РџРѕРєР° РёСЃРєР°Р»Рё VK-Р·Р°РјРµРЅСѓ, РїРѕР»СЊР·РѕРІР°С‚РµР»СЊ СѓР¶Рµ РІС‹Р±СЂР°Р» РґСЂСѓРіРѕР№ С‚СЂРµРє.
                return;
            }

            Current = resolvedTrack;
        }
        catch (Exception)
        {
            if (generation != _playGeneration)
            {
                return;
            }
            // Р•СЃР»Рё СЃСЃС‹Р»РєСѓ РїРѕР»СѓС‡РёС‚СЊ РЅРµ СѓРґР°Р»РѕСЃСЊ, РЅРёР¶Рµ СЃСЂР°Р±РѕС‚Р°РµС‚ С€С‚Р°С‚РЅР°СЏ РѕР±СЂР°Р±РѕС‚РєР° РѕС€РёР±РєРё.
        }

        RefreshQueue();
        StatusText = string.Empty;
        IsLoading = false;
        LoadProgress = 0;
        OnPropertyChanged(nameof(IsFavorite));
        OnPropertyChanged(nameof(FavoriteGlyph));

        var cached = VkMusicService.GetCachedPlaybackFile(Current);
        // Р”РѕРІРµСЂСЏРµРј С‚РѕР»СЊРєРѕ sidecar-РјРµС‚РєРµ СЂСЏРґРѕРј СЃ С„Р°Р№Р»РѕРј: ExternalId СЃР°Рј РїРѕ
        // СЃРµР±Рµ РЅРµ РґРѕРєР°Р·С‹РІР°РµС‚, С‡С‚Рѕ РЅР° РґРёСЃРєРµ Р»РµР¶РёС‚ С‡РёСЃС‚С‹Р№ РІР°СЂРёР°РЅС‚.
        var cachedIsKnownClean = cached is not null
                                 && VkMusicService.IsCleanCacheFile(cached);
        var wantsCleanReplacement = VkMusicService.IsCleanExternalId(Current.ExternalId);
        if (cached is not null
            && !Current.IsLocalDownload
            && !cachedIsKnownClean
            && (wantsCleanReplacement
                || (string.Equals(Current.Service, "yandex", StringComparison.OrdinalIgnoreCase)
                    && (CensorBypassService.IsCensored(Current.Id) || Current.IsCensored))))
        {
            // РЎС‚Р°СЂС‹Р№ РєСЌС€ РјРѕРі Р±С‹С‚СЊ Р·Р°РїРёСЃР°РЅ РґРѕ РѕР±С…РѕРґР° С†РµРЅР·СѓСЂС‹ вЂ” СѓРґР°Р»СЏРµРј РµРіРѕ
            // РІРјРµСЃС‚Рµ СЃ СѓСЃС‚Р°СЂРµРІС€РµР№ РјРµС‚РєРѕР№, С‡С‚РѕР±С‹ СЃС‹РіСЂР°Р»Р° С‡РёСЃС‚Р°СЏ VK-РІРµСЂСЃРёСЏ.
            try
            {
                File.Delete(cached + ".clean");
                File.Delete(cached);
            }
            catch (Exception)
            {
                // Р¤Р°Р№Р» Р·Р°РЅСЏС‚, РЅРёР¶Рµ РїРѕРїСЂРѕР±СѓРµРј СѓРґР°Р»РёС‚СЊ РїСЂРё СЃР»РµРґСѓСЋС‰РµРј Р·Р°РїСѓСЃРєРµ.
            }

            cached = null;
        }

        if (cached is not null)
        {
            _usingRemote = false;
            _remoteFallbackKey = null;
            _currentLocalFile = cached;
            if (Math.Abs(Speed - 1.0) > 0.001 || AdvancedAudioEnabled)
            {
                StartPitchPlayback(cached, 0, Speed, play: !_pauseAfterRestart);
                ApplyPendingResume(clear: true);
                return;
            }

            _player.Volume = 0;
            _player.Open(new Uri(cached));
            _hasSource = true;
            _player.Play();
            ApplyPendingResume();
            if (_spectrumConsumers > 0 && !_pauseAfterRestart)
            {
                StartSpectrum();
            }

            _owner.SyncMixerVolume();
            _ = PrefetchNextAsync();
            return;
        }

        // MP3 РѕС‚РґР°С‘Рј MediaPlayer РЅР°РїСЂСЏРјСѓСЋ: РІРѕСЃРїСЂРѕРёР·РІРµРґРµРЅРёРµ РЅР°С‡РёРЅР°РµС‚СЃСЏ СЃСЂР°Р·Сѓ,
        // Р±РµР· РѕР¶РёРґР°РЅРёСЏ РїРѕР»РЅРѕР№ Р·Р°РіСЂСѓР·РєРё С„Р°Р№Р»Р°.
        if (Math.Abs(Speed - 1.0) <= 0.001
            && !AdvancedAudioEnabled
            && !string.IsNullOrWhiteSpace(Current.Url)
            && !Current.Url.Contains(".m3u8", StringComparison.OrdinalIgnoreCase)
            && !string.Equals(
                Current.ExternalId,
                VkMusicService.FkCensorCleanExternalId,
                StringComparison.OrdinalIgnoreCase)
            && Uri.TryCreate(Current.Url, UriKind.Absolute, out var remoteUri))
        {
            _usingRemote = true;
            _remoteFallbackKey = Current.Key;
            _currentLocalFile = null;
            _player.Volume = 0;
            _player.Open(remoteUri);
            _hasSource = true;
            _player.Play();
            ApplyPendingResume();
            if (_spectrumConsumers > 0 && !_pauseAfterRestart)
            {
                StartSpectrum();
            }

            _owner.SyncMixerVolume();
            _ = FallbackIfRemoteStallsAsync(
                Current,
                generation,
                _playCts?.Token ?? CancellationToken.None);
            // Р“РѕС‚РѕРІРёРј СЃР»РµРґСѓСЋС‰РёР№ С‚СЂРµРє Р·Р°СЂР°РЅРµРµ, РЅРµ РґРѕР¶РёРґР°СЏСЃСЊ РїРѕСЃР»РµРґРЅРёС… СЃРµРєСѓРЅРґ.
            _ = PrefetchNextAsync();
            return;
        }

        await PlayFromLocalCacheAsync(Current, token, generation).ConfigureAwait(true);
    }

    private async Task PrefetchNextAsync()
    {
        if (!_autoDownloadEnabled || Repeat || _index < 0 || _index + 1 >= _queue.Count)
        {
            return;
        }

        var next = _queue[_index + 1];
        if (VkMusicService.GetCachedPlaybackFile(next) is not null)
        {
            return;
        }

        // РќРµ Р·Р°РїСѓСЃРєР°РµРј РїРѕРІС‚РѕСЂРЅСѓСЋ Р·Р°РіСЂСѓР·РєСѓ С‚РѕРіРѕ Р¶Рµ С‚СЂРµРєР°, РїРѕРєР° РёРґС‘С‚ РїСЂРµРґС‹РґСѓС‰Р°СЏ.
        if (string.Equals(_prefetchKey, next.Key, StringComparison.Ordinal))
        {
            return;
        }

        if (Environment.TickCount64 < _prefetchRetryAt)
        {
            return;
        }

        _prefetchKey = next.Key;
        _prefetchCts?.Cancel();
        _prefetchCts?.Dispose();
        _prefetchCts = new CancellationTokenSource();
        var prefetchToken = _prefetchCts.Token;
        try
        {
            await _owner.EnsurePlayableAsync(next, prefetchToken).ConfigureAwait(true);
            var file = await _owner
                .GetPlaybackFileAsync(next, null, prefetchToken)
                .ConfigureAwait(true);

            // РџРѕРјРµС‡Р°РµРј С‡РёСЃС‚СѓСЋ VK-РІРµСЂСЃРёСЋ СЃСЂР°Р·Сѓ РїСЂРё РїСЂРµРґР·Р°РіСЂСѓР·РєРµ, РёРЅР°С‡Рµ РїСЂРё
            // СЃС‚Р°СЂС‚Рµ С‚СЂРµРєР° РєСЌС€ С†РµРЅР·СѓСЂРёСЂРѕРІР°РЅРЅРѕРіРѕ С‚СЂРµРєР° Р±СѓРґРµС‚ СѓРґР°Р»С‘РЅ.
            if (VkMusicService.IsCleanExternalId(next.ExternalId)
                && !string.IsNullOrWhiteSpace(file))
            {
                try
                {
                    File.WriteAllText(
                        file + ".clean",
                        "vk|" + new FileInfo(file).Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                catch (Exception)
                {
                    // РњРµС‚РєР° РЅРµ РєСЂРёС‚РёС‡РЅР°.
                }
            }
        }
        catch (OperationCanceledException)
        {
            _prefetchKey = null;
        }
        catch (Exception)
        {
            if (string.Equals(
                    next.ExternalId,
                    VkMusicService.FkCensorCleanExternalId,
                    StringComparison.OrdinalIgnoreCase))
            {
                _owner.MarkFkCensorAudioFailed(next);
                next.ExternalId = null;
                next.Url = string.Empty;
            }

            // РџСЂРµРґР·Р°РіСЂСѓР·РєР° РЅРµ РєСЂРёС‚РёС‡РЅР°: РїСЂРё РїРµСЂРµРєР»СЋС‡РµРЅРёРё С‚СЂРµРє РґРѕРєР°С‡Р°РµС‚СЃСЏ.
            _prefetchKey = null;
            _prefetchRetryAt = Environment.TickCount64 + 5000;
        }
    }

    /// <summary>
    /// Р—Р° 5 СЃРµРєСѓРЅРґ РґРѕ РєРѕРЅС†Р° С‚РµРєСѓС‰РµРіРѕ С‚СЂРµРєР° Р·Р°СЂР°РЅРµРµ СЃРєР°С‡РёРІР°РµС‚ СЃР»РµРґСѓСЋС‰РёР№,
    /// С‡С‚РѕР±С‹ РїРµСЂРµРєР»СЋС‡РµРЅРёРµ Р±С‹Р»Рѕ РјРіРЅРѕРІРµРЅРЅС‹Рј.
    /// </summary>
    private void PrefetchNearEnd(double position)
    {
        if (DurationSeconds <= 0 || position <= 0)
        {
            return;
        }

        if (DurationSeconds - position <= 5)
        {
            _ = PrefetchNextAsync();
        }
    }

    private async Task FallbackIfRemoteStallsAsync(
        VkAudioTrack track,
        int generation,
        CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(5000, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception)
        {
            return;
        }

        if (generation != _playGeneration
            || !_usingRemote
            || !string.Equals(_remoteFallbackKey, track.Key, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (!_autoDownloadEnabled)
        {
            // Автоматическое скачивание выключено — не качаем трек в фоне.
            StatusText = "Поток не открылся. Нажмите «Скачать», чтобы загрузить трек.";
            return;
        }

        _usingRemote = false;
        _remoteFallbackKey = null;
        await PlayFromLocalCacheAsync(track, _playCts?.Token ?? CancellationToken.None, generation)
            .ConfigureAwait(true);
    }

    private async Task PlayFromLocalCacheAsync(
        VkAudioTrack track,
        CancellationToken cancellationToken,
        int? generation = null,
        bool retryOriginal = true)
    {
        var expected = generation ?? _playGeneration;
        IsLoading = true;
        LoadProgress = 0;
        StatusText = string.Empty;
        SilenceCurrent();
        try
        {
            var progress = new Progress<double>(percent =>
            {
                if (expected == _playGeneration)
                {
                    LoadProgress = percent;
                }
            });
            var file = await _owner.GetPlaybackFileAsync(track, progress, cancellationToken)
                .ConfigureAwait(true);
            try
            {
                if (VkMusicService.IsCleanExternalId(track.ExternalId))
                {
                    File.WriteAllText(
                        file + ".clean",
                        "vk|" + new FileInfo(file).Length.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
                else if (!VkMusicService.IsCleanCacheFile(file))
                {
                    // РќРµ РѕСЃС‚Р°РІР»СЏРµРј СЃС‚Р°СЂСѓСЋ РјРµС‚РєСѓ РЅР° С„Р°Р№Р»Рµ, СЃРєР°С‡Р°РЅРЅРѕРј РёР·
                    // РїРѕС‚РµРЅС†РёР°Р»СЊРЅРѕ С†РµРЅР·СѓСЂРёСЂРѕРІР°РЅРЅРѕРіРѕ РёСЃС‚РѕС‡РЅРёРєР°. Р’Р°Р»РёРґРЅСѓСЋ
                    // РјРµС‚РєСѓ С‡РёСЃС‚РѕРіРѕ С„Р°Р№Р»Р° РЅРµ С‚СЂРѕРіР°РµРј.
                    File.Delete(file + ".clean");
                }
            }
            catch (Exception)
            {
                // РњРµС‚РєР° РЅРµ РєСЂРёС‚РёС‡РЅР°: РєСЌС€ РїСЂРѕСЃС‚Рѕ Р±СѓРґРµС‚ РїРµСЂРµР·Р°РїРёСЃР°РЅ РµС‰С‘ СЂР°Р·.
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (expected != _playGeneration)
            {
                return;
            }

            // РџРѕРєР° РєР°С‡Р°Р»СЃСЏ С„Р°Р№Р», СѓРґР°Р»С‘РЅРЅС‹Р№ РїРѕС‚РѕРє СѓР¶Рµ РѕС‚РєСЂС‹Р»СЃСЏ Рё РёРіСЂР°РµС‚ вЂ”
            // РЅРµ РїРµСЂРµР·Р°РїСѓСЃРєР°РµРј С‚СЂРµРє СЃ РЅСѓР»СЏ.
            if (_sourceOpenedGeneration == expected && !_usingRemote)
            {
                IsLoading = false;
                LoadProgress = 0;
                return;
            }

            _usingRemote = false;
            _remoteFallbackKey = null;
            _currentLocalFile = file;
            if (Math.Abs(Speed - 1.0) > 0.001 || AdvancedAudioEnabled)
            {
                StartPitchPlayback(file, 0, Speed, play: !_pauseAfterRestart);
                ApplyPendingResume(clear: true);
                return;
            }

            _player.Volume = 0;
            _player.Open(new Uri(file));
            _hasSource = true;
            _player.Play();
            ApplyPendingResume();
            if (_spectrumConsumers > 0 && !_pauseAfterRestart)
            {
                StartSpectrum();
            }

            _owner.SyncMixerVolume();
            IsLoading = false;
            LoadProgress = 0;
            StatusText = string.Empty;
            _ = PrefetchNextAsync();
        }
        catch (OperationCanceledException)
        {
            // РџРµСЂРµРєР»СЋС‡РёР»РёСЃСЊ РЅР° РґСЂСѓРіРѕР№ С‚СЂРµРє.
        }
        catch (Exception ex)
        {
            var isClean = VkMusicService.IsCleanExternalId(track.ExternalId);
            if (retryOriginal && isClean && expected == _playGeneration)
            {
                _journal.Warn("Музыка: чистая версия не загрузилась, играем оригинал. " + ex.Message);
                if (string.Equals(
                        track.ExternalId,
                        VkMusicService.FkCensorCleanExternalId,
                        StringComparison.OrdinalIgnoreCase))
                {
                    _owner.MarkFkCensorAudioFailed(track);
                }

                track.ExternalId = null;
                track.Url = string.Empty;
                // Р Р°Р·СЂРµС€Р°РµРј РїР»РµРµСЂСѓ РІР·СЏС‚СЊ СѓР¶Рµ СЃСѓС‰РµСЃС‚РІСѓСЋС‰РёР№ С„Р°Р№Р» РєР°Рє Р·Р°РїР°СЃРЅРѕР№
                // РІР°СЂРёР°РЅС‚, РґР°Р¶Рµ РµСЃР»Рё РѕРЅ РїРѕРјРµС‡РµРЅ РєР°Рє С†РµРЅР·СѓСЂРёСЂРѕРІР°РЅРЅС‹Р№.
                track.IsCensored = false;
                try
                {
                    var cached = VkMusicService.GetCachedPlaybackFile(track);
                    if (cached is not null)
                    {
                        File.Delete(cached);
                        File.Delete(cached + ".clean");
                    }
                }
                catch (Exception)
                {
                    // Р¤Р°Р№Р» Р·Р°РЅСЏС‚ вЂ” РїРѕРІС‚РѕСЂРЅР°СЏ РїРѕРїС‹С‚РєР° РЅРёР¶Рµ РІСЃС‘ СЂР°РІРЅРѕ РЅР°С‡РЅС‘С‚СЃСЏ.
                }

                await PlayFromLocalCacheAsync(track, cancellationToken, generation, retryOriginal: false)
                    .ConfigureAwait(true);
                return;
            }

            IsLoading = false;
            IsPlaying = false;
            _roomOpeningInFlight = false;
            _spectrum.Stop();
            StatusText = "Ошибка воспроизведения: " + ex.Message;
            _journal.Warn("Музыка: " + ex.Message);
        }
    }

}

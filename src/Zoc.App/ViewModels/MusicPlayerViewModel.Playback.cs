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
    private void SaveLyricsSettings()
    {
        if (!_lyricsSettingsReady)
        {
            return;
        }

        // Сохранение откладываем на 350 мс: перетаскивание ползунков не должно
        // синхронно писать JSON на диск на каждом тике.
        _lyricsSaveDirty = true;
        if (_lyricsSaveTimer is null)
        {
            _lyricsSaveTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(350),
            };
            _lyricsSaveTimer.Tick += (_, _) => FlushLyricsSettings();
        }

        _lyricsSaveTimer.Stop();
        _lyricsSaveTimer.Start();
    }

    /// <summary>Немедленно сохраняет отложенные настройки текста (например, при закрытии плеера).</summary>
    public void FlushLyricsSettings()
    {
        _lyricsSaveTimer?.Stop();
        if (!_lyricsSettingsReady || !_lyricsSaveDirty)
        {
            return;
        }

        _lyricsSaveDirty = false;
        var settings = _owner.Settings;
        settings.LyricsFont = FontKey(LyricsFontFamily);
        settings.LyricsFontSize = LyricsFontSize;
        settings.LyricsPlainFontSize = LyricsPlainFontSize;
        settings.LyricsFontWeight = LyricsFontWeight;
        settings.LyricsAlignment = LyricsAlignmentKey(LyricsTextAlignment);
        settings.LyricsMaxWidth = LyricsMaxWidth;
        settings.LyricsOffsetSeconds = LyricsOffsetSeconds;
        settings.LyricsLineSpacing = LyricsLineSpacing;
        settings.LyricsVisible = IsLyricsVisible;
        _owner.SaveSettings();
    }

    /// <summary>РРјСЏ СЃРµРјРµР№СЃС‚РІР° Р±РµР· pack-URI вЂ” СЃС‚Р°Р±РёР»СЊРЅРѕ РјРµР¶РґСѓ С‚РµРјР°РјРё.</summary>
    private static string FontKey(FontFamily family) => FontKey(family.Source);

    private static string FontKey(string source)
    {
        var hash = source.LastIndexOf('#');
        return hash >= 0 ? source[(hash + 1)..] : source;
    }

    public IReadOnlyList<LyricsFontOption> LyricsFontOptions { get; private set; } =
        Array.Empty<LyricsFontOption>();

    private void BuildLyricsFontOptions()
    {
        var options = new List<LyricsFontOption>();

        static string FamilyName(FontFamily family)
        {
            var source = family.Source;
            var hash = source.LastIndexOf('#');
            return hash >= 0 ? source[(hash + 1)..] : source;
        }

        void Add(string? display, FontFamily family)
        {
            var familyName = FamilyName(family);
            if (string.IsNullOrWhiteSpace(display)
                || options.Any(option => string.Equals(
                    FamilyName(option.Family),
                    familyName,
                    StringComparison.OrdinalIgnoreCase)))
            {
                return;
            }

            options.Add(new LyricsFontOption(display, family));
        }

        if (Application.Current?.TryFindResource("AppFont") is FontFamily currentThemeFont)
        {
            Add($"{FamilyName(currentThemeFont)} · текущая тема", currentThemeFont);
        }

        Add(
            "Google Sans · Rose",
            new FontFamily(new Uri("pack://application:,,,/"), "./Assets/Fonts/#Google Sans"));
        Add("Bahnschrift · Cream", new FontFamily("Bahnschrift"));
        Add(
            "Inter · Contrast",
            new FontFamily(new Uri("pack://application:,,,/"), "./Assets/Fonts/#Inter"));

        if (!string.IsNullOrWhiteSpace(_owner.Settings.CustomFont))
        {
            Add($"{_owner.Settings.CustomFont} · своя тема",
                new FontFamily(_owner.Settings.CustomFont));
        }

        foreach (var name in new[]
                 {
                     "Segoe UI Variable Display",
                     "Segoe UI",
                     "Calibri",
                     "Candara",
                     "Corbel",
                     "Aptos",
                     "Aptos Display",
                     "Trebuchet MS",
                     "Verdana",
                     "Georgia",
                     "Cambria",
                     "Constantia",
                     "Palatino Linotype",
                     "Tahoma",
                     "Franklin Gothic Medium",
                 })
        {
            if (options.Count >= 16)
            {
                break;
            }

            if (Fonts.SystemFontFamilies.Any(font => string.Equals(
                    font.Source,
                    name,
                    StringComparison.OrdinalIgnoreCase)))
            {
                Add(name, new FontFamily(name));
            }
        }

        LyricsFontOptions = options;
        if (options.Count > 0)
        {
            _lyricsFontFamily = options[0].Family;
            OnPropertyChanged(nameof(LyricsFontFamily));
        }
    }

    public bool IsLyricsVisible
    {
        get => _isLyricsVisible;
        private set
        {
            if (Set(ref _isLyricsVisible, value))
            {
                OnPropertyChanged(nameof(CoverRowHeight));
                OnPropertyChanged(nameof(LyricsListMargin));
                OnPropertyChanged(nameof(ShowCoverColumn));
                OnPropertyChanged(nameof(KaraokeAreaWidth));
                OnPropertyChanged(nameof(LyricsTextWidth));
                SaveLyricsSettings();
            }
        }
    }

    public bool IsLyricsLoading
    {
        get => _isLyricsLoading;
        private set => Set(ref _isLyricsLoading, value);
    }

    public bool HasLyrics => Current?.HasLyrics == true;

    public bool HasLyricsLines => LyricsLines.Count > 0;

    /// <summary>Показан обычный (несинхронизированный) текст песни, а не служебная заглушка.</summary>
    public bool HasPlainLyrics
    {
        get => _hasPlainLyrics;
        private set => Set(ref _hasPlainLyrics, value);
    }

    private async Task ToggleLyricsAsync()
    {
        if (IsLyricsVisible)
        {
            _lyricsGeneration++;
            _lyricsCts?.Cancel();
            _lyricsCts = null;
            IsLyricsLoading = false;
            IsLyricsVisible = false;
            return;
        }

        if (Current is null)
        {
            return;
        }

        if (_lyricsLoadedForCurrent)
        {
            IsLyricsVisible = true;
            // Если трек искали/перематывали на паузе с выключенным караоке,
            // подсветка могла отстать — сразу ставим актуальную строку.
            RefreshLyricsHighlight();
            return;
        }

        await LoadLyricsForCurrentAsync();
    }

    private async Task LoadLyricsForCurrentAsync()
    {
        if (Current is null || IsLyricsLoading)
        {
            return;
        }

        IsLyricsLoading = true;
        var requestedTrack = Current;
        var lyricsGeneration = ++_lyricsGeneration;
        var lyricsCts = new CancellationTokenSource(TimeSpan.FromSeconds(18));
        _lyricsCts = lyricsCts;
        // РЎСЂР°Р·Сѓ РїРѕРєР°Р·С‹РІР°РµРј СЃР»РѕР№ Рё СЃС‚Р°С‚СѓСЃ РїРѕРёСЃРєР° вЂ” РєРЅРѕРїРєР° С‚РµРїРµСЂСЊ РґРѕСЃС‚СѓРїРЅР°
        // РґР°Р¶Рµ РґР»СЏ С‚СЂРµРєРѕРІ Р±РµР· Р·Р°СЂР°РЅРµРµ РёР·РІРµСЃС‚РЅС‹С… С‚РµРєСЃС‚РѕРІ.
        IsLyricsVisible = true;
        HasPlainLyrics = false;
        LyricsText = "Ищу текст песни…";
        LyricsLines.Clear();
        var loadSucceeded = false;
        try
        {
            var fkcWasLoaded = CensorBypassService.IsLoaded;
            var result = await _owner.GetLyricsAsync(requestedTrack, lyricsCts.Token);
            if (result.Text is null
                && !fkcWasLoaded
                && string.Equals(requestedTrack.Service, "yandex", StringComparison.OrdinalIgnoreCase)
                && lyricsGeneration == _lyricsGeneration)
            {
                // Первый трек после запуска мог начать поиск текста раньше, чем
                // догрузилась FkCensorData. Если теперь для него есть текст без
                // цензуры — повторяем запрос, не оставляя «текст не найден».
                try
                {
                    await CensorBypassService.EnsureLoadedAsync(lyricsCts.Token)
                        .WaitAsync(TimeSpan.FromSeconds(2), lyricsCts.Token)
                        .ConfigureAwait(true);
                }
                catch (TimeoutException)
                {
                    // База всё ещё грузится — остаётся обычный результат поиска.
                }

                if (CensorBypassService.GetLyricsUrl(requestedTrack.Id) is not null)
                {
                    result = await _owner.GetLyricsAsync(requestedTrack, lyricsCts.Token);
                }
            }
            if (lyricsGeneration != _lyricsGeneration
                || Current is null
                || !string.Equals(Current.Key, requestedTrack.Key, StringComparison.OrdinalIgnoreCase))
            {
                // РџРѕРєР° РіСЂСѓР·РёР»Рё С‚РµРєСЃС‚, С‚СЂРµРє СѓР¶Рµ РїРµСЂРµРєР»СЋС‡РёР»Рё вЂ” РЅРµ РїСЂРёРјРµРЅСЏРµРј
                // СЃС‚Р°СЂС‹Рµ СЃС‚СЂРѕРєРё Рє РЅРѕРІРѕРјСѓ С‚СЂРµРєСѓ.
                return;
            }

            // РЎРЅР°С‡Р°Р»Р° РїРѕРєР°Р·С‹РІР°РµРј СЃР»РѕР№, РёРЅР°С‡Рµ ApplyLyrics РЅРµ РїРѕРґСЃРІРµС‚РёС‚ С‚РµРєСѓС‰СѓСЋ
            // СЃС‚СЂРѕРєСѓ: UpdateLyricsHighlight РІС‹С…РѕРґРёС‚ РїСЂРё СЃРєСЂС‹С‚РѕРј РєР°СЂР°РѕРєРµ.
            IsLyricsVisible = true;
            var foundText = false;
            if (result.Text is null)
            {
                HasPlainLyrics = false;
                LyricsText = "Текст для этого трека не найден.";
                LyricsLines.Clear();
                // Не стираем метаданные HasLyrics/HasSyncedLyrics: пустой ответ
                // может быть таймаутом сети, а не отсутствием текста у трека.
            }
            else
            {
                var repaired = TextEncodingRepair.Repair(result.Text);
                var cleaned = CleanPlainLyrics(repaired);
                foundText = !string.IsNullOrWhiteSpace(cleaned);
                LyricsText = foundText
                    ? cleaned
                    : "Текст для этого трека не найден.";
                if (result.Synced)
                {
                    ApplyLyrics(repaired);
                    if (!LyricsLines.Any(line => line.Time >= 0))
                    {
                        // Синхронизация оказалась ложной — показываем обычный текст.
                        LyricsLines.Clear();
                    }
                }
                else
                {
                    LyricsLines.Clear();
                }

                // Флаги ставим только по реально полученному тексту.
                requestedTrack.HasLyrics = foundText;
                requestedTrack.HasSyncedLyrics =
                    result.Synced && LyricsLines.Any(line => line.Time >= 0);
                HasPlainLyrics = foundText && LyricsLines.Count == 0;
            }

            // «Не найден» не считаем окончательно загруженным: при повторном
            // включении караоке пользователь может повторить поиск.
            loadSucceeded = foundText;
        }
        catch (OperationCanceledException)
        {
            // Р•СЃР»Рё РїРѕР»СЊР·РѕРІР°С‚РµР»СЊ РЅРµ Р·Р°РєСЂС‹РІР°Р» РєР°СЂР°РѕРєРµ, СЌС‚Рѕ С‚Р°Р№РјР°СѓС‚ РїРѕРёСЃРєР°.
            if (lyricsGeneration == _lyricsGeneration && IsLyricsVisible)
            {
                HasPlainLyrics = false;
                LyricsText = "Не удалось загрузить текст песни.";
                LyricsLines.Clear();
            }
        }
        catch (Exception)
        {
            if (lyricsGeneration == _lyricsGeneration)
            {
                HasPlainLyrics = false;
                LyricsText = "Не удалось найти текст песни.";
                LyricsLines.Clear();
            }
        }
        finally
        {
            if (ReferenceEquals(_lyricsCts, lyricsCts))
            {
                _lyricsCts = null;
            }

            lyricsCts.Dispose();

            if (lyricsGeneration == _lyricsGeneration)
            {
                // Ошибку/таймаут не считаем «загруженным»: при повторном включении караоке попробуем ещё раз.
                _lyricsLoadedForCurrent = loadSucceeded;
                IsLyricsLoading = false;
            }
        }
    }

    private static string CleanPlainLyrics(string text) =>
        string.Join(
            Environment.NewLine,
            text.Replace("\r\n", "\n")
                .Replace('\r', '\n')
                .Split('\n')
                .Where(line => !LrcMetadataRegex.IsMatch(line.Trim()))
                .Select(line => LyricsTimestampRegex.Replace(line, string.Empty).TrimEnd()))
            .Trim();

    private void ApplyLyrics(string text)
    {
        LyricsLines.Clear();
        _currentLyricIndex = -1;
        var entries = new List<(double Time, string Text)>();
        var regex = LyricsTimestampRegex;
        foreach (var raw in text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            var matches = regex.Matches(raw);
            var lineText = regex.Replace(raw, string.Empty).Trim();
            if (lineText.Length == 0
                || (lineText.StartsWith('[') && lineText.EndsWith(']')))
            {
                // РЎР»СѓР¶РµР±РЅС‹Рµ LRC-С‚РµРіРё Рё РїРѕРјРµС‚РєРё РІСЂРѕРґРµ [РљСѓРїР»РµС‚] РЅРµ РїРѕРєР°Р·С‹РІР°РµРј.
                continue;
            }

            if (matches.Count == 0)
            {
                entries.Add((-1, lineText));
                continue;
            }

            foreach (System.Text.RegularExpressions.Match match in matches)
            {
                var minutes = int.Parse(match.Groups[1].Value);
                var seconds = int.Parse(match.Groups[2].Value);
                var fraction = match.Groups[3].Success
                    ? int.Parse(match.Groups[3].Value.PadRight(3, '0')[..3]) / 1000.0
                    : 0;
                entries.Add((minutes * 60 + seconds + fraction, lineText));
            }
        }

        // Строки с несколькими метками времени ([00:10][00:50] Припев) должны идти
        // по возрастанию времени, иначе подсветка и прокрутка выбирают не ту строку.
        foreach (var entry in entries
                     .OrderBy(e => e.Time < 0 ? double.PositiveInfinity : e.Time))
        {
            LyricsLines.Add(new LyricsLine(entry.Time, entry.Text));
        }

        if (LyricsLines.Count > 0)
        {
            UpdateLyricsHighlight(PositionSeconds);
        }
    }

    private void SeekLyric(object? parameter)
    {
        if (parameter is LyricsLine { Time: >= 0 } line)
        {
            var target = Math.Max(0, line.Time - LyricsOffsetSeconds);
            SeekTo(target);
            UpdateLyricsHighlight(target);
        }
    }

    private void UpdateLyricsHighlight(double position)
    {
        if (!IsLyricsVisible || LyricsLines.Count == 0)
        {
            return;
        }

        var adjustedPosition = position + LyricsOffsetSeconds;
        var index = -1;
        for (var i = 0; i < LyricsLines.Count; i++)
        {
            if (LyricsLines[i].Time >= 0 && LyricsLines[i].Time <= adjustedPosition + 0.15)
            {
                index = i;
            }
        }

        if (index == _currentLyricIndex)
        {
            return;
        }

        if (_currentLyricIndex >= 0 && _currentLyricIndex < LyricsLines.Count)
        {
            LyricsLines[_currentLyricIndex].IsCurrent = false;
        }

        _currentLyricIndex = index;
        if (index >= 0)
        {
            LyricsLines[index].IsCurrent = true;
            LyricLineChanged?.Invoke(LyricsLines[index]);
        }
    }

    public void RefreshLyricsHighlight() => UpdateLyricsHighlight(PositionSeconds);

    public void CancelLyricsSearch()
    {
        _lyricsGeneration++;
        _lyricsCts?.Cancel();
        _lyricsCts?.Dispose();
        _lyricsCts = null;
        IsLyricsLoading = false;
        // Р—Р°РєСЂС‹С‚РёРµ РѕРєРЅР° РЅРµ РґРѕР»Р¶РЅРѕ РІС‹РєР»СЋС‡Р°С‚СЊ РєР°СЂР°РѕРєРµ: РїРѕР»СЊР·РѕРІР°С‚РµР»СЊ РµРіРѕ
        // РЅРµ РѕС‚РєР»СЋС‡Р°Р». РўРµРєСЃС‚ Рё СЃС‚СЂРѕРєРё РѕСЃС‚Р°РІР»СЏРµРј, С‡С‚РѕР±С‹ РїСЂРё РѕС‚РєСЂС‹С‚РёРё
        // РѕРєРЅРѕ СЃСЂР°Р·Сѓ РїРѕРєР°Р·Р°Р»Рѕ РїРѕСЃР»РµРґРЅРµРµ СЃРѕСЃС‚РѕСЏРЅРёРµ.
    }

    /// <summary>Р”РѕРіСЂСѓР¶Р°РµС‚ С‚РµРєСЃС‚, РµСЃР»Рё РєР°СЂР°РѕРєРµ РІРєР»СЋС‡РµРЅРѕ, РЅРѕ СЃС‚СЂРѕРє РµС‰С‘ РЅРµС‚.</summary>
    public void EnsureLyricsLoaded()
    {
        if (IsLyricsVisible && !_lyricsLoadedForCurrent && !IsLyricsLoading && Current is not null)
        {
            _ = LoadLyricsForCurrentAsync();
        }
    }

    public double Volume
    {
        get => _volume;
        set
        {
            if (!Set(ref _volume, Math.Clamp(value, 0, 100)))
            {
                return;
            }

            OnPropertyChanged(nameof(VolumeFactor));
            if (!_volumeFadeTimer.IsEnabled)
            {
                _player.Volume = _volume / 100.0;
            }

            _pitch.Volume = _volume / 100.0;
            _owner.SaveVolume(_volume);
        }
    }

    public double VolumeFactor => Volume / 100.0;

    public ObservableCollection<EqualizerBand> EqualizerBands { get; } = new();
    public bool IsMinimalPlayer => string.Equals(
        _playerStyle,
        "minimal",
        StringComparison.OrdinalIgnoreCase);
    public bool IsStandardPlayer => !IsMinimalPlayer;
    public bool AdvancedAudioEnabled =>
        _equalizerEnabled || _volumeNormalization || _monoAudio || _outputDevice >= 0;


    public string PlayerStyle
    {
        get => _playerStyle;
        set
        {
            var normalized = string.Equals(value, "minimal", StringComparison.OrdinalIgnoreCase)
                ? "minimal"
                : "standard";
            if (!Set(ref _playerStyle, normalized))
            {
                return;
            }

            OnPropertyChanged(nameof(IsMinimalPlayer));
            OnPropertyChanged(nameof(IsStandardPlayer));
            OnPropertyChanged(nameof(IsCoverSurfaceVisible));
            OnPropertyChanged(nameof(ShowCoverColumn));
            OnPropertyChanged(nameof(CoverRowHeight));
            OnPropertyChanged(nameof(LyricsListMargin));
            PersistPlaybackSettings();
        }
    }

    public int CrossfadeSeconds
    {
        get => _crossfadeSeconds;
        set
        {
            if (!Set(ref _crossfadeSeconds, Math.Clamp(value, 0, 12)))
            {
                return;
            }

            PersistPlaybackSettings();
        }
    }

    public bool VolumeNormalization
    {
        get => _volumeNormalization;
        set
        {
            if (!Set(ref _volumeNormalization, value))
            {
                return;
            }

            MarkAudioSettingsChanged();
            ApplyPitchSettings();
            PersistPlaybackSettings();
        }
    }

    public bool EqualizerEnabled
    {
        get => _equalizerEnabled;
        set
        {
            if (!Set(ref _equalizerEnabled, value))
            {
                return;
            }

            MarkAudioSettingsChanged();
            ApplyPitchSettings();
            PersistPlaybackSettings();
        }
    }

    public string EqualizerPreset
    {
        get => _equalizerPreset;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? "flat" : value.Trim().ToLowerInvariant();
            if (!Set(ref _equalizerPreset, normalized))
            {
                return;
            }

            // РџСЂРµСЃРµС‚ РїСЂРё РІС‹РєР»СЋС‡РµРЅРЅРѕРј СЌРєРІР°Р»Р°Р№Р·РµСЂРµ РјРµРЅСЏРµС‚ С‚РѕР»СЊРєРѕ РїРѕР»Р·СѓРЅРєРё:
            // РїРµСЂРµР·Р°РїСѓСЃРєР°С‚СЊ С‚СЂРµРє РЅРµ РЅСѓР¶РЅРѕ.
            if (_equalizerEnabled)
            {
                MarkAudioSettingsChanged();
            }

            ApplyEqualizerPreset(normalized);
            PersistPlaybackSettings();
        }
    }

    public bool MonoAudio
    {
        get => _monoAudio;
        set
        {
            if (!Set(ref _monoAudio, value))
            {
                return;
            }

            MarkAudioSettingsChanged();
            ApplyPitchSettings();
            PersistPlaybackSettings();
        }
    }

    public int OutputDevice
    {
        get => _outputDevice;
        set
        {
            if (_refreshingOutputDevices)
            {
                return;
            }

            if (value >= 0 && OutputDevices.All(device => device.Number != value))
            {
                return;
            }

            if (!Set(ref _outputDevice, value))
            {
                return;
            }

            MarkAudioSettingsChanged();
            ApplyPitchSettings();
            PersistPlaybackSettings();
            if (_spectrumConsumers > 0)
            {
                _spectrum.Stop();
                if (IsPlaying)
                {
                    StartSpectrum();
                }
            }
        }
    }

    public string BackButtonMode
    {
        get => _backButtonMode;
        set
        {
            var normalized = value is "previous" or "restart" or "smart" ? value : "smart";
            if (!Set(ref _backButtonMode, normalized))
            {
                return;
            }

            PersistPlaybackSettings();
        }
    }

    public int BackButtonThreshold
    {
        get => _backButtonThreshold;
        set
        {
            if (!Set(ref _backButtonThreshold, value is 2 or 5 ? value : 3))
            {
                return;
            }

            PersistPlaybackSettings();
        }
    }

    public bool ResumeEnabled
    {
        get => _resumeEnabled;
        set
        {
            if (!Set(ref _resumeEnabled, value))
            {
                return;
            }

            PersistPlaybackSettings();
        }
    }

    /// <summary>
    /// Автоматически скачивать треки в локальный кэш (предзагрузка следующего трека
    /// и подстраховка при обрыве потока). При выключенном параметре треки качаются
    /// только по кнопке «Скачать» или если без файла трек не воспроизвести.
    /// </summary>
    public bool AutoDownloadEnabled
    {
        get => _autoDownloadEnabled;
        set
        {
            if (!Set(ref _autoDownloadEnabled, value))
            {
                return;
            }

            PersistPlaybackSettings();
        }
    }

    public void ApplyPlaybackSettings()
    {
        var settings = _owner.Settings;
        SetSilently(ref _crossfadeSeconds, Math.Clamp(settings.CrossfadeSeconds, 0, 12));
        SetSilently(ref _volumeNormalization, settings.VolumeNormalization);
        SetSilently(ref _equalizerEnabled, settings.EqualizerEnabled);
        SetSilently(ref _equalizerPreset, string.IsNullOrWhiteSpace(settings.EqualizerPreset)
            ? "flat"
            : settings.EqualizerPreset.Trim().ToLowerInvariant());
        SetSilently(ref _monoAudio, settings.MonoAudio);
        var requestedDevice = -1;
        if (!string.IsNullOrWhiteSpace(settings.OutputDeviceId))
        {
            requestedDevice = OutputDevices
                .FirstOrDefault(device => device.Number >= 0
                    && string.Equals(device.Id, settings.OutputDeviceId, StringComparison.OrdinalIgnoreCase))
                ?.Number ?? -1;
        }

        if (requestedDevice < 0 && !string.IsNullOrWhiteSpace(settings.OutputDeviceName))
        {
            requestedDevice = OutputDevices
                .FirstOrDefault(device => device.Number >= 0
                    && string.Equals(device.Name, settings.OutputDeviceName, StringComparison.OrdinalIgnoreCase))
                ?.Number ?? -1;
        }

        if (requestedDevice < 0
            && settings.OutputDevice >= 0
            && OutputDevices.Any(device => device.Number == settings.OutputDevice))
        {
            requestedDevice = settings.OutputDevice;
        }

        SetSilently(ref _outputDevice, requestedDevice);
        SetSilently(ref _backButtonMode, settings.BackButtonMode is "previous" or "restart" or "smart"
            ? settings.BackButtonMode
            : "smart");
        SetSilently(ref _backButtonThreshold, settings.BackButtonThreshold is 2 or 5
            ? settings.BackButtonThreshold
            : 3);
        SetSilently(ref _resumeEnabled, settings.ResumePlayback);
        SetSilently(ref _autoDownloadEnabled, settings.AutoDownloadTrack);
        SetSilently(ref _playerStyle, string.Equals(
            settings.PlayerStyle,
            "minimal",
            StringComparison.OrdinalIgnoreCase)
            ? "minimal"
            : "standard");
        _equalizerGains = settings.EqualizerBands is { Count: 9 }
            ? settings.EqualizerBands.Select(value => Math.Clamp(value, -12, 12)).ToArray()
            : PresetGains(settings.EqualizerPreset);
        ApplyEqualizerBandsToUi();
        ApplyPitchSettings();
        OnPropertyChanged(string.Empty);
    }

    private void LoadPlaybackSettings()
    {
        ApplyPlaybackSettings();
    }

    private void SetSilently<T>(ref T field, T value, [System.Runtime.CompilerServices.CallerMemberName] string? name = null)
    {
        if (Equals(field, value))
        {
            return;
        }

        field = value;
        OnPropertyChanged(name);
    }

    private void PersistPlaybackSettings()
    {
        var settings = _owner.Settings;
        settings.CrossfadeSeconds = _crossfadeSeconds;
        settings.VolumeNormalization = _volumeNormalization;
        settings.EqualizerEnabled = _equalizerEnabled;
        settings.EqualizerPreset = _equalizerPreset;
        settings.EqualizerBands = _equalizerGains.ToList();
        settings.MonoAudio = _monoAudio;
        settings.OutputDevice = _outputDevice;
        var selectedDevice = OutputDevices.FirstOrDefault(device => device.Number == _outputDevice);
        settings.OutputDeviceId = _outputDevice >= 0 ? selectedDevice?.Id ?? string.Empty : string.Empty;
        settings.OutputDeviceName = _outputDevice >= 0 ? selectedDevice?.Name ?? string.Empty : string.Empty;
        settings.BackButtonMode = _backButtonMode;
        settings.BackButtonThreshold = _backButtonThreshold;
        settings.ResumePlayback = _resumeEnabled;
        settings.AutoDownloadTrack = _autoDownloadEnabled;
        settings.PlayerStyle = _playerStyle;
        _owner.SaveSettings();
    }

    private void ApplyPitchSettings()
    {
        _pitch.EqualizerEnabled = _equalizerEnabled;
        _pitch.EqualizerGains = _equalizerGains;
        _pitch.Normalization = _volumeNormalization;
        _pitch.Mono = _monoAudio;
        var outputDevice = _outputDevice >= 0
            ? OutputDevices.FirstOrDefault(device => device.Number == _outputDevice)
            : null;
        _pitch.OutputDeviceNumber = _outputDevice;
        _pitch.OutputDeviceName = outputDevice?.Name;
        _pitch.OutputDeviceId = outputDevice?.Id;
        _pitch.OutputDeviceWaveOutNumber = outputDevice?.WaveOutNumber ?? -1;
        OnPropertyChanged(nameof(AdvancedAudioEnabled));
    }

    private void ApplyEqualizerPreset(string preset)
    {
        if (_applyingPreset)
        {
            return;
        }

        if (string.Equals(preset, "custom", StringComparison.OrdinalIgnoreCase))
        {
            // Custom РѕР·РЅР°С‡Р°РµС‚ В«РѕСЃС‚Р°РІРёС‚СЊ С‚РµРєСѓС‰РёРµ РїРѕР»Р·СѓРЅРєРё РєР°Рє РµСЃС‚СЊВ».
            ApplyPitchSettings();
            return;
        }

        _applyingPreset = true;
        try
        {
            _equalizerGains = PresetGains(preset);
            ApplyEqualizerBandsToUi();
            ApplyPitchSettings();
        }
        finally
        {
            _applyingPreset = false;
        }
    }

    private void ApplyEqualizerBandsToUi()
    {
        if (EqualizerBands.Count == 0)
        {
            return;
        }

        for (var i = 0; i < EqualizerBands.Count && i < _equalizerGains.Length; i++)
        {
            EqualizerBands[i].SetGainSilently(_equalizerGains[i]);
        }
    }

    private void EqualizerBandChanged(int index, double gain)
    {
        if (index < 0 || index >= _equalizerGains.Length)
        {
            return;
        }

        _equalizerGains[index] = Math.Clamp(gain, -12, 12);

        // Р СѓС‡РЅР°СЏ РїСЂР°РІРєР° РїРѕР»РѕСЃ РѕР·РЅР°С‡Р°РµС‚ РїРѕР»СЊР·РѕРІР°С‚РµР»СЊСЃРєРёР№ РїСЂРµСЃРµС‚.
        if (!string.Equals(_equalizerPreset, "custom", StringComparison.Ordinal))
        {
            _equalizerPreset = "custom";
            OnPropertyChanged(nameof(EqualizerPreset));
        }

        if (_equalizerEnabled)
        {
            // РџРµСЂРµР·Р°РїСѓСЃРє Рё СЃРѕС…СЂР°РЅРµРЅРёРµ РІС‹РїРѕР»РЅРёС‚ debounce-С‚Р°Р№РјРµСЂ.
            MarkAudioSettingsChanged();
        }
        else
        {
            ApplyPitchSettings();
            PersistPlaybackSettings();
        }
    }

    private void MarkAudioSettingsChanged()
    {
        _audioSettingsDirty = true;
        _audioSettingsTimer?.Stop();
        _audioSettingsTimer?.Start();
    }

    /// <summary>
    /// РџСЂРёРјРµРЅСЏРµС‚ РѕС‚Р»РѕР¶РµРЅРЅС‹Рµ РЅР°СЃС‚СЂРѕР№РєРё Р·РІСѓРєР° РЅРµРјРµРґР»РµРЅРЅРѕ (РЅР°РїСЂРёРјРµСЂ, РїСЂРё Р·Р°РєСЂС‹С‚РёРё
    /// РѕРєРЅР° РЅР°СЃС‚СЂРѕРµРє), РЅРµ РґРѕР¶РёРґР°СЏСЃСЊ С‚РёРєР° debounce-С‚Р°Р№РјРµСЂР°.
    /// </summary>
    public void FlushPendingAudioSettings()
    {
        _audioSettingsTimer?.Stop();
        if (!_audioSettingsDirty)
        {
            return;
        }

        _audioSettingsDirty = false;
        if (Current is not null && _hasSource)
        {
            RestartForAudioSettings(IsPlaying);
        }

        PersistPlaybackSettings();
    }

    private static double[] PresetGains(string? preset) =>
        preset?.ToLowerInvariant() switch
        {
            "bass boost" => new double[] { 7, 5, 3, 1, 0, 0, -1, -1, -1 },
            "vocal" => new double[] { -3, -2, 0, 2, 4, 3, 2, 0, -2 },
            "treble" => new double[] { -2, -1, 0, 0, 1, 2, 4, 5, 6 },
            "late night" => new double[] { -4, -3, -2, 0, 1, 2, 3, 4, 4 },
            "custom" => new double[9],
            _ => new double[9],
        };

    public void AdjustVolume(double delta)
    {
        Volume = Math.Clamp(Volume + delta, 0, 100);
    }

}

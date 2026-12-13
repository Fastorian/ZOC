using System;
using System.Windows.Threading;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;

namespace Zoc.App.Services;

/// <summary>Уровни баса/средних/высоких частот из системного аудиовыхода (WASAPI loopback).</summary>
public sealed class AudioSpectrumService : IDisposable
{
    private const int FftSize = 2048;
    private const int FftPower = 11;
    public const int BandCount = 48;
    private readonly float[] _samples = new float[FftSize];
    private readonly Complex[] _complex = new Complex[FftSize];
    private readonly float[] _bands = new float[BandCount];
    private readonly float[] _rawBands = new float[BandCount];
    private WasapiLoopbackCapture? _capture;
    private int _count;
    private bool _running;
    private bool _shouldRun;
    private bool _restartScheduled;
    private int _sampleRate = 48000;
    private long _lastDataAt;
    private string? _preferredDeviceName;
    private double _bass;
    private double _mid;
    private double _high;

    public event Action<double, double, double>? LevelsChanged;
    public event Action<float[]>? BandsChanged;

    /// <summary>Диагностика захвата: формат и причины остановки.</summary>
    public Action<string>? Trace { get; set; }

    public bool IsRunning => _running;

    /// <summary>Захват жив и кадры приходят не позднее 5 секунд назад.</summary>
    public bool HasRecentData =>
        _running && Environment.TickCount64 - _lastDataAt < 5000;

    public void Start(string? preferredDeviceName = null, bool useDefaultDevice = false)
    {
        if (useDefaultDevice)
        {
            _preferredDeviceName = null;
        }
        else if (!string.IsNullOrWhiteSpace(preferredDeviceName))
        {
            _preferredDeviceName = preferredDeviceName;
        }

        _shouldRun = true;
        if (_running)
        {
            return;
        }

        DisposeCapture();
        _count = 0;
        Array.Clear(_samples, 0, _samples.Length);
        Array.Clear(_complex, 0, _complex.Length);
        _lastDataAt = Environment.TickCount64;
        try
        {
            _capture = CreateCapture();
            _sampleRate = _capture.WaveFormat.SampleRate;
            _capture.DataAvailable += OnDataAvailable;
            _capture.RecordingStopped += OnRecordingStopped;
            _capture.StartRecording();
            _running = true;
        }
        catch (Exception ex)
        {
            DisposeCapture();
            _running = false;
            Trace?.Invoke("start failed: " + ex.Message);
        }
    }

    private void DisposeCapture()
    {
        var capture = _capture;
        _capture = null;
        if (capture is null)
        {
            return;
        }

        // Снимаем обработчики до остановки, чтобы не запускать
        // автоперезапуск из OnRecordingStopped во время очистки.
        try
        {
            capture.DataAvailable -= OnDataAvailable;
            capture.RecordingStopped -= OnRecordingStopped;
        }
        catch (Exception)
        {
            // Захват уже освобождён.
        }

        try
        {
            capture.StopRecording();
        }
        catch (Exception)
        {
            // Устройство могло исчезнуть.
        }

        try
        {
            capture.Dispose();
        }
        catch (Exception)
        {
            // Не критично.
        }
    }

    private WasapiLoopbackCapture CreateCapture()
    {
        if (string.IsNullOrWhiteSpace(_preferredDeviceName))
        {
            return new WasapiLoopbackCapture();
        }

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                var name = device.FriendlyName ?? string.Empty;
                if (name.Contains(_preferredDeviceName, StringComparison.OrdinalIgnoreCase)
                    || _preferredDeviceName.Contains(name, StringComparison.OrdinalIgnoreCase))
                {
                    return new WasapiLoopbackCapture(device);
                }
            }
        }
        catch (Exception)
        {
            // Устройство недоступно — слушаем системное.
        }

        Trace?.Invoke("capture device not found: " + _preferredDeviceName);
        return new WasapiLoopbackCapture();
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        // Событие от старого (уже заменённого) захвата не должно
        // сбрасывать состояние живого потока.
        if (!ReferenceEquals(sender, _capture))
        {
            return;
        }

        _running = false;
        if (e.Exception is not null)
        {
            Trace?.Invoke("recording stopped: " + e.Exception.Message);
        }

        if (!_shouldRun || _restartScheduled)
        {
            return;
        }

        _restartScheduled = true;

        // Устройство вывода сменилось/пропало — пробуем поднять захват заново.
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null)
        {
            _restartScheduled = false;
            return;
        }

        try
        {
            dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(() =>
                {
                    if (!_shouldRun || _running)
                    {
                        _restartScheduled = false;
                        return;
                    }

                    var timer = new DispatcherTimer
                    {
                        Interval = TimeSpan.FromSeconds(1.5),
                    };
                    timer.Tick += (_, _) =>
                    {
                        timer.Stop();
                        _restartScheduled = false;
                        if (_shouldRun && !_running)
                        {
                            Start();
                        }
                    };
                    timer.Start();
                }));
        }
        catch (Exception)
        {
            _restartScheduled = false;
        }
    }

    public void Stop()
    {
        _shouldRun = false;
        _running = false;
        DisposeCapture();

        _count = 0;
        _bass = _mid = _high = 0;
        Array.Clear(_bands, 0, _bands.Length);
        Array.Clear(_rawBands, 0, _rawBands.Length);
        LevelsChanged?.Invoke(0, 0, 0);
        BandsChanged?.Invoke(new float[BandCount]);
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        var capture = _capture;
        if (capture is null || e.BytesRecorded <= 0)
        {
            return;
        }

        var format = capture.WaveFormat;
        _lastDataAt = Environment.TickCount64;
        var channels = Math.Max(1, format.Channels);
        var bytesPerSample = Math.Max(1, format.BitsPerSample / 8);
        var frameBytes = bytesPerSample * channels;
        if (frameBytes <= 0)
        {
            return;
        }

        for (var offset = 0; offset + frameBytes <= e.BytesRecorded; offset += frameBytes)
        {
            var mono = 0f;
            for (var channel = 0; channel < channels; channel++)
            {
                var index = offset + channel * bytesPerSample;
                mono += ReadSample(format, e.Buffer, index, bytesPerSample);
            }

            mono /= channels;
            _samples[_count++] = mono;
            if (_count == FftSize)
            {
                Compute();
                _count = 0;
            }
        }
    }

    private static float ReadSample(WaveFormat format, byte[] buffer, int index, int bytesPerSample)
    {
        if (format.Encoding == WaveFormatEncoding.IeeeFloat && bytesPerSample == 4)
        {
            return BitConverter.ToSingle(buffer, index);
        }

        return bytesPerSample switch
        {
            2 => BitConverter.ToInt16(buffer, index) / 32768f,
            3 => ((buffer[index] | (buffer[index + 1] << 8) | ((sbyte)buffer[index + 2] << 16)) / 8388608f),
            4 => BitConverter.ToInt32(buffer, index) / 2147483648f,
            _ => 0f,
        };
    }

    private void Compute()
    {
        for (var i = 0; i < FftSize; i++)
        {
            _complex[i].X = (float)(_samples[i] * FastFourierTransform.HammingWindow(i, FftSize));
            _complex[i].Y = 0;
        }

        FastFourierTransform.FFT(true, FftPower, _complex);

        var sampleRate = _sampleRate;
        var binHz = sampleRate / (double)FftSize;
        // NAudio FFT уже нормирует результат по размеру окна, поэтому
        // дополнительное деление здесь только «гасит» реальную музыку.
        // Оставляем единичный масштаб и калибруем пороги ниже.
        const double fftScale = 1.0;

        // 48 логарифмических полос от 30 Гц до 12 кГц для спектра в плеере.
        var maxHz = Math.Min(12000.0, sampleRate * 0.5 - binHz);
        if (maxHz > 80)
        {
            const double minHz = 30.0;
            var ratio = Math.Pow(maxHz / minHz, 1.0 / BandCount);
            var framePeak = 0f;
            for (var band = 0; band < BandCount; band++)
            {
                var fromHz = minHz * Math.Pow(ratio, band);
                var toHz = minHz * Math.Pow(ratio, band + 1);
                var fromBin = Math.Max(1, (int)Math.Floor(fromHz / binHz));
                var toBin = Math.Min(
                    FftSize / 2 - 1,
                    Math.Max(fromBin + 1, (int)Math.Ceiling(toHz / binHz)));
                double sum = 0;
                double peak = 0;
                var count = 0;
                for (var bin = fromBin; bin <= toBin; bin++)
                {
                    var x = _complex[bin].X;
                    var y = _complex[bin].Y;
                    var magnitude = Math.Sqrt(x * x + y * y) * fftScale;
                    sum += magnitude;
                    peak = Math.Max(peak, magnitude);
                    count++;
                }

                var average = count == 0 ? 0 : sum / count;
                var energy = average * 0.42 + peak * 0.58;
                var tilt = 1.0 + Math.Pow(band / (double)(BandCount - 1), 0.8) * 2.6;
                var raw = (float)NormalizeBand(energy * tilt);
                _rawBands[band] = raw;
                framePeak = Math.Max(framePeak, raw);
            }

            // Отбрасываем почти-тишину, но не «раздуваем» громкие полосы:
            // иначе весь спектр упирается в максимум и кажется статичным.
            var audible = framePeak > 0.01f;
            for (var band = 0; band < BandCount; band++)
            {
                var raw = _rawBands[band];
                var target = audible ? Math.Clamp(raw, 0f, 1f) : 0f;
                _bands[band] = target >= _bands[band]
                    ? target
                    : _bands[band] * 0.80f + target * 0.20f;
            }

            // Bass/Mid/High считаем из тех же 48 полос, чтобы стиль «Bars»
            // использовал ту же калибровку, что и спектр, и не гас на ВЧ.
            double bassSum = 0, midSum = 0, highSum = 0;
            double bassMax = 0, midMax = 0, highMax = 0;
            var bassCount = 0;
            var midCount = 0;
            var highCount = 0;
            for (var band = 0; band < BandCount; band++)
            {
                var value = audible ? _rawBands[band] : 0f;
                if (band < 18)
                {
                    bassSum += value;
                    bassMax = Math.Max(bassMax, value);
                    bassCount++;
                }
                else if (band < 36)
                {
                    midSum += value;
                    midMax = Math.Max(midMax, value);
                    midCount++;
                }
                else
                {
                    highSum += value;
                    highMax = Math.Max(highMax, value);
                    highCount++;
                }
            }

            // Средний уровень по широкой полосе «размывает» редкие ВЧ,
            // поэтому добавляем пик полосы — так бары реагируют на тарелки
            // и вокал, а не только на бас.
            var bassLevel = bassCount == 0
                ? 0
                : bassSum / bassCount * 0.35 + bassMax * 0.65;
            var midLevel = midCount == 0
                ? 0
                : midSum / midCount * 0.35 + midMax * 0.65;
            var highLevel = highCount == 0
                ? 0
                : highSum / highCount * 0.35 + highMax * 0.65;

            // Плавное затухание, чтобы полоски не дёргались случайными рывками.
            _bass = Math.Max(bassLevel, _bass * 0.78);
            _mid = Math.Max(midLevel, _mid * 0.78);
            _high = Math.Max(highLevel, _high * 0.78);
            LevelsChanged?.Invoke(_bass, _mid, _high);

            var snapshot = new float[BandCount];
            Array.Copy(_bands, snapshot, BandCount);
            BandsChanged?.Invoke(snapshot);
        }
    }

    private static double NormalizeBand(double value) => ToLevel(value);

    /// <summary>
    /// Переводит линейную амплитуду в уровень 0..1 по шкале -72..-6 dBFS.
    /// Нижняя граница выбрана так, чтобы тихая музыка (около -55 dBFS)
    /// ещё давала заметный отклик, а громкие полосы не упирались в 1.
    /// </summary>
    private static double ToLevel(double amplitude)
    {
        if (amplitude <= 1e-5)
        {
            return 0;
        }

        var db = 20 * Math.Log10(amplitude);
        return Math.Clamp((db + 72) / 66, 0, 1);
    }

    public void Dispose() => Stop();
}

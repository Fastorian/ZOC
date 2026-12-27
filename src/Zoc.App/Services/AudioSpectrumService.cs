using System;
using System.IO;
using System.Threading;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Zoc.App.Services;

/// <summary>
/// Анализ спектра только той музыки, которую воспроизводит сам ZOC.
/// Файл читается в фоне и синхронизируется с позицией плеера, поэтому
/// посторонние звуки системы (видео, браузер, игры) не влияют на визуализацию.
/// </summary>
public sealed class AudioSpectrumService : IDisposable
{
    private const int FftSize = 1024;
    private const int FftPower = 10;
    public const int BandCount = 48;

    private readonly float[] _samples = new float[FftSize];
    private readonly Complex[] _complex = new Complex[FftSize];
    private readonly float[] _bands = new float[BandCount];
    private readonly float[] _rawBands = new float[BandCount];
    private readonly object _gate = new();

    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private string? _filePath;
    private long _positionMs;
    private int _generation;
    private volatile bool _running;
    private long _lastDataAt;
    private int _sampleRate = 48000;
    private double _bass;
    private double _mid;
    private double _high;
    private bool _disposed;

    public event Action<double, double, double>? LevelsChanged;
    public event Action<float[]>? BandsChanged;

    /// <summary>Диагностика анализатора: ошибки чтения файла.</summary>
    public Action<string>? Trace { get; set; }

    public bool IsRunning => _running;

    /// <summary>Кадры спектра приходят не позднее 5 секунд назад.</summary>
    public bool HasRecentData =>
        _running && Environment.TickCount64 - _lastDataAt < 5000;

    /// <summary>Запускает анализ локального файла с указанной позиции (в секундах).</summary>
    public void Start(string filePath, double positionSeconds = 0)
    {
        if (_disposed)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            Trace?.Invoke("spectrum file not found: " + filePath);
            Stop();
            return;
        }

        CancellationTokenSource cts;
        int generation;
        lock (_gate)
        {
            if (_running
                && string.Equals(_filePath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                Interlocked.Exchange(ref _positionMs, (long)Math.Max(0, positionSeconds * 1000.0));
                return;
            }

            generation = Interlocked.Increment(ref _generation);
            _filePath = filePath;
            Interlocked.Exchange(ref _positionMs, (long)Math.Max(0, positionSeconds * 1000.0));
            _cts?.Cancel();
            cts = new CancellationTokenSource();
            _cts = cts;
            _running = true;
            _lastDataAt = Environment.TickCount64;
            _countReset();
            _thread = new Thread(() => WorkerLoop(filePath, generation, cts))
            {
                IsBackground = true,
                Name = "ZocMusicSpectrum",
                Priority = ThreadPriority.BelowNormal,
            };
            _thread.Start();
        }
    }

    private void _countReset()
    {
        Array.Clear(_samples, 0, _samples.Length);
        Array.Clear(_complex, 0, _complex.Length);
        _bass = _mid = _high = 0;
        Array.Clear(_bands, 0, _bands.Length);
        Array.Clear(_rawBands, 0, _rawBands.Length);
    }

    /// <summary>Сообщает анализатору актуальную позицию воспроизведения.</summary>
    public void UpdatePosition(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds) || double.IsInfinity(seconds))
        {
            return;
        }

        Interlocked.Exchange(ref _positionMs, (long)(seconds * 1000.0));
    }

    public void Stop()
    {
        Interlocked.Increment(ref _generation);
        lock (_gate)
        {
            _filePath = null;
            _cts?.Cancel();
            _cts = null;
            _thread = null;
            _running = false;
        }

        _bass = _mid = _high = 0;
        Array.Clear(_bands, 0, _bands.Length);
        Array.Clear(_rawBands, 0, _rawBands.Length);
        LevelsChanged?.Invoke(0, 0, 0);
        BandsChanged?.Invoke(new float[BandCount]);
    }

    private void WorkerLoop(string filePath, int generation, CancellationTokenSource cts)
    {
        var token = cts.Token;
        WaveStream? stream = null;
        ISampleProvider? provider = null;
        try
        {
            var mediaStream = CreateStream(filePath);
            stream = mediaStream;
            var sampleProvider = new SampleChannel(mediaStream, false);
            provider = sampleProvider;
            var channels = Math.Max(1, sampleProvider.WaveFormat.Channels);
            var sampleRate = Math.Max(8000, sampleProvider.WaveFormat.SampleRate);
            _sampleRate = sampleRate;
            var totalSeconds = Math.Max(0, mediaStream.TotalTime.TotalSeconds);

            var capacity = 1;
            while (capacity < sampleRate * 3)
            {
                capacity <<= 1;
            }

            var mask = capacity - 1;
            var ring = new float[capacity];
            var readBuffer = new float[4096 * channels];
            long absRead = 0;
            long lastFftPositionMs = long.MinValue;
            double readerStart = 0;
            var eof = false;

            void ResetReader(double position)
            {
                var start = position - 0.06;
                if (start < 0)
                {
                    start = 0;
                }

                if (totalSeconds > 0.05 && start > totalSeconds - 0.02)
                {
                    start = Math.Max(0, totalSeconds - 0.02);
                }

                try
                {
                    mediaStream.CurrentTime = TimeSpan.FromSeconds(start);
                }
                catch (Exception)
                {
                    // Поток мог не поддерживать точный seek — читаем с текущего места.
                    start = Math.Max(0, mediaStream.CurrentTime.TotalSeconds);
                }

                readerStart = start;
                absRead = 0;
                eof = false;
            }

            ResetReader(ReadPositionSeconds());

            while (!token.IsCancellationRequested && generation == Volatile.Read(ref _generation))
            {
                var position = ReadPositionSeconds();
                if (totalSeconds > 0.1)
                {
                    if (position > totalSeconds)
                    {
                        position = totalSeconds;
                    }
                }

                var bufferedStart = readerStart;
                var bufferedEnd = readerStart + absRead / (double)sampleRate;

                if (position < bufferedStart - 0.08
                    || position > bufferedEnd + 0.30
                    || position < readerStart - 0.08)
                {
                    ResetReader(position);
                }

                var desiredAbs = (long)Math.Ceiling(
                    Math.Max(0, (position + 0.12 - readerStart) * sampleRate));
                if (desiredAbs > capacity - FftSize)
                {
                    ResetReader(position);
                    desiredAbs = (long)Math.Ceiling(
                        Math.Max(0, (position + 0.12 - readerStart) * sampleRate));
                }

                var guard = 0;
                while (!eof
                       && absRead < desiredAbs
                       && guard++ < 16
                       && !token.IsCancellationRequested)
                {
                    var framesWanted = Math.Min(
                        4096,
                        (int)Math.Max(256, desiredAbs - absRead));
                    var count = framesWanted * channels;
                    int read;
                    try
                    {
                        read = sampleProvider.Read(readBuffer, 0, count);
                    }
                    catch (Exception ex)
                    {
                        Trace?.Invoke("spectrum read failed: " + ex.Message);
                        eof = true;
                        break;
                    }

                    if (read <= 0)
                    {
                        eof = true;
                        break;
                    }

                    var frames = read / channels;
                    for (var frame = 0; frame < frames; frame++)
                    {
                        var mono = 0f;
                        var offset = frame * channels;
                        for (var channel = 0; channel < channels; channel++)
                        {
                            mono += readBuffer[offset + channel];
                        }

                        ring[(int)(absRead & mask)] = mono / channels;
                        absRead++;
                    }

                    if (read < count)
                    {
                        eof = true;
                    }
                }

                if (absRead >= FftSize)
                {
                    var centerAbs = (long)Math.Round((position - readerStart) * sampleRate);
                    var startAbs = centerAbs - FftSize / 2;
                    var maxStart = absRead - FftSize;
                    if (startAbs > maxStart)
                    {
                        startAbs = maxStart;
                    }

                    if (startAbs < 0)
                    {
                        startAbs = 0;
                    }

                    // Окно должно целиком находиться в кольцевом буфере.
                    var oldestAbs = Math.Max(0, absRead - capacity + 1);
                    if (startAbs < oldestAbs)
                    {
                        startAbs = oldestAbs;
                    }

                    var positionKeyMs = (long)Math.Round(position * 1000.0);
                    var positionChanged = lastFftPositionMs == long.MinValue
                                          || Math.Abs(positionKeyMs - lastFftPositionMs) >= 12
                                          || positionKeyMs < lastFftPositionMs - 250;
                    if (absRead - startAbs >= FftSize && positionChanged)
                    {
                        for (var i = 0; i < FftSize; i++)
                        {
                            _samples[i] = ring[(int)((startAbs + i) & mask)];
                        }

                        Compute(generation, token);
                        lastFftPositionMs = positionKeyMs;
                        _lastDataAt = Environment.TickCount64;
                    }
                }

                // ~15 кадров в секунду достаточно для плавной визуализации и
                // заметно снижает нагрузку на CPU (раньше будили поток 50 раз/с).
                if (token.WaitHandle.WaitOne(66))
                {
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            Trace?.Invoke("spectrum worker failed: " + ex.Message);
        }
        finally
        {
            try
            {
                (provider as IDisposable)?.Dispose();
                stream?.Dispose();
            }
            catch (Exception)
            {
                // Поток уже освобождён.
            }

            lock (_gate)
            {
                if (ReferenceEquals(_cts, cts))
                {
                    _cts = null;
                    _running = false;
                }
            }

            cts.Dispose();
        }
    }

    private double ReadPositionSeconds() =>
        Math.Max(0, Interlocked.Read(ref _positionMs) / 1000.0);

    private static WaveStream CreateStream(string path)
    {
        var extension = Path.GetExtension(path);
        if (string.Equals(extension, ".aac", StringComparison.OrdinalIgnoreCase)
            || string.Equals(extension, ".m4a", StringComparison.OrdinalIgnoreCase))
        {
            return new MediaFoundationReader(path);
        }

        try
        {
            return new AudioFileReader(path);
        }
        catch (Exception)
        {
            return new MediaFoundationReader(path);
        }
    }

    private void Compute(int generation, CancellationToken token)
    {
        for (var i = 0; i < FftSize; i++)
        {
            _complex[i].X = (float)(_samples[i] * FastFourierTransform.HammingWindow(i, FftSize));
            _complex[i].Y = 0;
        }

        FastFourierTransform.FFT(true, FftPower, _complex);

        var sampleRate = _sampleRate;
        var binHz = sampleRate / (double)FftSize;
        const double fftScale = 1.0;

        // 48 логарифмических полос от 30 Гц до 12 кГц.
        var maxHz = Math.Min(12000.0, sampleRate * 0.5 - binHz);
        if (maxHz <= 80)
        {
            return;
        }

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

        var audible = framePeak > 0.01f;
        for (var band = 0; band < BandCount; band++)
        {
            var raw = _rawBands[band];
            var target = audible ? Math.Clamp(raw, 0f, 1f) : 0f;
            _bands[band] = target >= _bands[band]
                ? target
                : _bands[band] * 0.78f + target * 0.22f;
        }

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

        var bassLevel = bassCount == 0 ? 0 : bassSum / bassCount * 0.35 + bassMax * 0.65;
        var midLevel = midCount == 0 ? 0 : midSum / midCount * 0.35 + midMax * 0.65;
        var highLevel = highCount == 0 ? 0 : highSum / highCount * 0.35 + highMax * 0.65;

        _bass = Math.Max(bassLevel, _bass * 0.78);
        _mid = Math.Max(midLevel, _mid * 0.78);
        _high = Math.Max(highLevel, _high * 0.78);

        if (token.IsCancellationRequested || generation != Volatile.Read(ref _generation))
        {
            return;
        }

        LevelsChanged?.Invoke(_bass, _mid, _high);

        var snapshot = new float[BandCount];
        Array.Copy(_bands, snapshot, BandCount);
        BandsChanged?.Invoke(snapshot);
    }

    private static double NormalizeBand(double value) => ToLevel(value);

    /// <summary>
    /// Переводит линейную амплитуду в уровень 0..1 по шкале -72..-6 dBFS.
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

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Stop();
    }
}

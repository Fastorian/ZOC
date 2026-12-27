using System;
using System.Linq;
using System.Threading;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Zoc.App.Services;

/// <summary>
/// Воспроизведение локального файла через NAudio с изменением скорости
/// пересэмплированием. Это даёт «эффект плёнки»: меняется и темп, и высота тона,
/// но без рывков и металлического призвука SoundTouch.
/// </summary>
public sealed class PitchAudioPlayer : IDisposable
{
    private readonly object _gate = new();
    private AudioFileReader? _reader;
    private SpeedSampleProvider? _speedProvider;
    private VolumeSampleProvider? _volumeProvider;
    private IWavePlayer? _output;
    private float _speed = 1f;
    private float _volume = 0.7f;
    private volatile bool _manualStop = true;
    private bool _equalizerEnabled;
    private bool _mono;
    private bool _normalization;
    private double[] _equalizerGains = new double[9];
    private int _outputDeviceNumber = -1;
    private string? _outputDeviceName;
    private string? _outputDeviceId;
    private int _outputDeviceWaveOutNumber = -1;
    private bool _disposed;
    private int _generation;

    /// <summary>Трек доиграл до конца (не ручная остановка).</summary>
    public event Action<int>? Ended;

    public int Generation => _generation;

    public double DurationSeconds
    {
        get
        {
            lock (_gate)
            {
                return _reader?.TotalTime.TotalSeconds ?? 0;
            }
        }
    }

    public double PositionSeconds
    {
        get
        {
            lock (_gate)
            {
                return _reader?.CurrentTime.TotalSeconds ?? 0;
            }
        }
    }

    public float Speed
    {
        get => _speed;
        set
        {
            _speed = Math.Clamp(value, 0.5f, 2f);
            lock (_gate)
            {
                if (_speedProvider is not null)
                {
                    _speedProvider.Speed = _speed;
                }
            }
        }
    }

    public double Volume
    {
        set
        {
            _volume = (float)Math.Clamp(value, 0, 1);
            lock (_gate)
            {
                if (_volumeProvider is not null)
                {
                    _volumeProvider.Volume = _volume;
                }
            }
        }
    }

    public bool EqualizerEnabled
    {
        get => _equalizerEnabled;
        set => _equalizerEnabled = value;
    }

    public bool Mono
    {
        get => _mono;
        set => _mono = value;
    }

    public bool Normalization
    {
        get => _normalization;
        set => _normalization = value;
    }

    public int OutputDeviceNumber
    {
        get => _outputDeviceNumber;
        set => _outputDeviceNumber = value;
    }

    public string? OutputDeviceName
    {
        get => _outputDeviceName;
        set => _outputDeviceName = value;
    }

    public string? OutputDeviceId
    {
        get => _outputDeviceId;
        set => _outputDeviceId = value;
    }

    public int OutputDeviceWaveOutNumber
    {
        get => _outputDeviceWaveOutNumber;
        set => _outputDeviceWaveOutNumber = value;
    }

    public double[] EqualizerGains
    {
        get => _equalizerGains;
        set => _equalizerGains = value is { Length: 9 }
            ? value
            : new double[9];
    }

    public void Load(string path)
    {
        DisposePlayback();
        _disposed = false;

        var reader = new AudioFileReader(path);
        var speedProvider = new SpeedSampleProvider(reader)
        {
            Speed = _speed,
        };
        ISampleProvider chain = speedProvider;
        if (_equalizerEnabled)
        {
            chain = new EqualizerSampleProvider(chain, _equalizerGains);
        }

        if (_mono)
        {
            chain = new MonoSampleProvider(chain);
        }

        if (_normalization)
        {
            chain = new NormalizationSampleProvider(chain);
        }

        var volume = new VolumeSampleProvider(chain)
        {
            Volume = _volume,
        };
        WaveOutEvent CreateOutput(int deviceNumber) => new()
        {
            DesiredLatency = 180,
            NumberOfBuffers = 4,
            DeviceNumber = deviceNumber,
        };

        // Всегда отдаём устройству стандартный 16-битный PCM: некоторые MME-драйверы
        // отказываются открывать IEEE Float и тогда звук «сваливался» на системное устройство.
        IWaveProvider CreateWaveProvider() => new SampleToWaveProvider16(new FadeInSampleProvider(volume));

        IWavePlayer? output = null;
        if (_outputDeviceNumber >= 0)
        {
            // Основной путь для выбранного устройства — WASAPI по стабильному
            // идентификатору/имени: он видит все активные устройства, включая
            // только что подключённые колонки.
            try
            {
                var device = FindWasapiDevice(_outputDeviceId, _outputDeviceName);
                if (device is not null)
                {
                    var wasapi = new WasapiOut(device, AudioClientShareMode.Shared, true, 180);
                    wasapi.Init(CreateWaveProvider());
                    output = wasapi;
                }
            }
            catch (Exception)
            {
                output?.Dispose();
                output = null;
            }

            if (output is null)
            {
                // Запасной путь: MME/WaveOut с сопоставленным номером.
                try
                {
                    var waveNumber = _outputDeviceWaveOutNumber >= 0
                        ? _outputDeviceWaveOutNumber
                        : _outputDeviceNumber;
                    var waveOut = CreateOutput(waveNumber);
                    waveOut.Init(CreateWaveProvider());
                    output = waveOut;
                }
                catch (Exception)
                {
                    output?.Dispose();
                    output = null;
                }
            }

            if (output is null)
            {
                // Выбранное устройство недоступно — откатываемся на системное.
                _outputDeviceNumber = -1;
                var fallback = CreateOutput(-1);
                fallback.Init(CreateWaveProvider());
                output = fallback;
            }
        }
        else
        {
            var waveOut = CreateOutput(-1);
            waveOut.Init(CreateWaveProvider());
            output = waveOut;
        }

        var generation = ++_generation;
        output.PlaybackStopped += (_, e) => OnPlaybackStopped(e, generation);

        lock (_gate)
        {
            _reader = reader;
            _speedProvider = speedProvider;
            _volumeProvider = volume;
            _output = output;
            _manualStop = true;
        }
    }

    private static MMDevice? FindWasapiDevice(string? deviceId, string? friendlyName)
    {
        if (string.IsNullOrWhiteSpace(deviceId) && string.IsNullOrWhiteSpace(friendlyName))
        {
            return null;
        }

        using var enumerator = new MMDeviceEnumerator();
        var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        if (!string.IsNullOrWhiteSpace(deviceId))
        {
            var id = deviceId.Trim();
            var byId = devices.FirstOrDefault(device =>
                string.Equals(device.ID, id, StringComparison.OrdinalIgnoreCase));
            if (byId is not null)
            {
                return byId;
            }
        }

        if (string.IsNullOrWhiteSpace(friendlyName))
        {
            return null;
        }

        var normalized = friendlyName.Trim();
        return devices.FirstOrDefault(device =>
        {
            var name = (device.FriendlyName ?? string.Empty).Trim();
            return name.Length > 0
                   && (name.Contains(normalized, StringComparison.OrdinalIgnoreCase)
                       || normalized.Contains(name, StringComparison.OrdinalIgnoreCase)
                       || SharesPrefix(name, normalized));
        });
    }

    private static bool SharesPrefix(string a, string b)
    {
        var length = Math.Min(Math.Min(a.Length, b.Length), 24);
        if (length < 8)
        {
            return false;
        }

        return string.Compare(a, 0, b, 0, length, StringComparison.OrdinalIgnoreCase) == 0;
    }

    public void Play()
    {
        lock (_gate)
        {
            if (_output is null)
            {
                return;
            }

            _manualStop = false;
            _output.Play();
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            _manualStop = true;
            _output?.Pause();
        }
    }

    public void Seek(double seconds)
    {
        lock (_gate)
        {
            if (_reader is null)
            {
                return;
            }

            var wasPlaying = _output?.PlaybackState == PlaybackState.Playing;
            _output?.Pause();
            var target = Math.Clamp(seconds, 0, Math.Max(0, _reader.TotalTime.TotalSeconds - 0.05));
            _reader.CurrentTime = TimeSpan.FromSeconds(target);
            _speedProvider?.Reset();
            if (wasPlaying)
            {
                _manualStop = false;
                _output?.Play();
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _manualStop = true;
            _output?.Stop();
        }
    }

    public void ReleasePlayback() => DisposePlayback();

    public void Dispose()
    {
        _disposed = true;
        DisposePlayback();
    }

    private void DisposePlayback()
    {
        IWavePlayer? output;
        SpeedSampleProvider? speedProvider;
        AudioFileReader? reader;
        lock (_gate)
        {
            _generation++;
            output = _output;
            speedProvider = _speedProvider;
            reader = _reader;
            _output = null;
            _speedProvider = null;
            _volumeProvider = null;
            _reader = null;
            _manualStop = true;
        }

        if (output is not null)
        {
            try
            {
                output.Stop();
                output.Dispose();
            }
            catch (Exception)
            {
                // Устройство могло исчезнуть.
            }
        }

        speedProvider?.Dispose();
        reader?.Dispose();
    }

    private void OnPlaybackStopped(StoppedEventArgs e, int generation)
    {
        if (_disposed || _manualStop || generation != _generation || e.Exception is not null)
        {
            return;
        }

        ThreadPool.QueueUserWorkItem(_ => Ended?.Invoke(generation));
    }
}

/// <summary>
/// Пересэмплирование с кубической интерполяцией (Catmull-Rom).
/// Меняет скорость и высоту тона одновременно, без «рваного» звука.
/// </summary>
internal sealed class SpeedSampleProvider : ISampleProvider, IDisposable
{
    private const int SourceFrames = 16384;
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly object _gate = new();
    private readonly float[] _buffer;
    private int _frameCount;
    private double _position;
    private bool _ended;
    private float _speed = 1f;

    public SpeedSampleProvider(ISampleProvider source)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
        _buffer = new float[SourceFrames * _channels];
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public float Speed
    {
        get => _speed;
        set
        {
            _speed = Math.Clamp(value, 0.5f, 2f);
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _frameCount = 0;
            _position = 0;
            _ended = false;
        }
    }

    public int Read(float[] buffer, int offset, int count)
    {
        lock (_gate)
        {
            var requestedFrames = count / _channels;
            var produced = 0;
            for (var frame = 0; frame < requestedFrames; frame++)
            {
                if (!EnsureFrame())
                {
                    break;
                }

                var index = (int)Math.Floor(_position);
                var t = (float)(_position - index);
                var i0 = Math.Max(0, index - 1);
                var i1 = index;
                var i2 = Math.Min(_frameCount - 1, index + 1);
                var i3 = Math.Min(_frameCount - 1, index + 2);

                for (var channel = 0; channel < _channels; channel++)
                {
                    var p0 = _buffer[i0 * _channels + channel];
                    var p1 = _buffer[i1 * _channels + channel];
                    var p2 = _buffer[i2 * _channels + channel];
                    var p3 = _buffer[i3 * _channels + channel];
                    buffer[offset + produced + channel] = Cubic(p0, p1, p2, p3, t);
                }

                produced += _channels;
                _position += _speed;
            }

            return produced;
        }
    }

    private bool EnsureFrame()
    {
        while (_position >= _frameCount)
        {
            if (_ended)
            {
                return false;
            }

            var oldCount = _frameCount;
            var read = _source.Read(_buffer, 0, _buffer.Length);
            if (read <= 0)
            {
                _ended = true;
                return false;
            }

            _frameCount = read / _channels;
            _position -= oldCount;
            if (_position < 0)
            {
                _position = 0;
            }
        }

        return true;
    }

    private static float Cubic(float p0, float p1, float p2, float p3, float t)
    {
        var t2 = t * t;
        var t3 = t2 * t;
        return 0.5f * ((2f * p1)
                       + (-p0 + p2) * t
                       + (2f * p0 - 5f * p1 + 4f * p2 - p3) * t2
                       + (-p0 + 3f * p1 - 3f * p2 + p3) * t3);
    }

    public void Dispose()
    {
    }
}

/// <summary>
/// Короткое плавное появление звука в начале трека, чтобы первые буферы
/// декодера не давали щелчок или шипение.
/// </summary>
internal sealed class FadeInSampleProvider : ISampleProvider
{
    private const double FadeSeconds = 0.28;

    private readonly ISampleProvider _source;
    private readonly int _fadeFrames;
    private int _position;

    public FadeInSampleProvider(ISampleProvider source)
    {
        _source = source;
        _fadeFrames = Math.Max(1, (int)(source.WaveFormat.SampleRate * FadeSeconds));
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        if (_position >= _fadeFrames || read <= 0)
        {
            return read;
        }

        var channels = Math.Max(1, WaveFormat.Channels);
        var frames = read / channels;
        for (var frame = 0; frame < frames; frame++)
        {
            var gain = Math.Min(1f, (float)_position / _fadeFrames);
            var start = offset + frame * channels;
            for (var channel = 0; channel < channels; channel++)
            {
                buffer[start + channel] *= gain;
            }

            _position++;
        }

        return read;
    }
}

using System;
using System.Collections.Generic;
using System.Linq;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Zoc.App.Services;

internal sealed class EqualizerSampleProvider : ISampleProvider
{
    public static readonly double[] Frequencies =
    {
        62, 125, 250, 500, 1000, 2000, 4000, 8000, 16000,
    };

    private readonly ISampleProvider _source;
    private readonly int _channels;
    private readonly BiQuadFilter[][] _filters;

    public EqualizerSampleProvider(ISampleProvider source, IReadOnlyList<double> gains)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
        _filters = new BiQuadFilter[_channels][];
        var sampleRate = source.WaveFormat.SampleRate;
        for (var channel = 0; channel < _channels; channel++)
        {
            _filters[channel] = new BiQuadFilter[Frequencies.Length];
            for (var band = 0; band < Frequencies.Length; band++)
            {
                var gain = band < gains.Count ? gains[band] : 0;
                _filters[channel][band] = BiQuadFilter.PeakingEQ(
                    sampleRate,
                    (float)Frequencies[band],
                    1.1f,
                    (float)Math.Clamp(gain, -12, 12));
            }
        }
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        for (var index = 0; index < read; index += _channels)
        {
            for (var channel = 0; channel < _channels; channel++)
            {
                var value = buffer[offset + index + channel];
                var filters = _filters[channel];
                for (var band = 0; band < filters.Length; band++)
                {
                    value = filters[band].Transform(value);
                }

                buffer[offset + index + channel] = Math.Clamp(value, -1f, 1f);
            }
        }

        return read;
    }
}

internal sealed class MonoSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;

    public MonoSampleProvider(ISampleProvider source)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        if (_channels <= 1)
        {
            return read;
        }

        for (var index = 0; index < read; index += _channels)
        {
            var sum = 0f;
            for (var channel = 0; channel < _channels; channel++)
            {
                sum += buffer[offset + index + channel];
            }

            var mono = sum / _channels;
            for (var channel = 0; channel < _channels; channel++)
            {
                buffer[offset + index + channel] = mono;
            }
        }

        return read;
    }
}

internal sealed class NormalizationSampleProvider : ISampleProvider
{
    private readonly ISampleProvider _source;
    private readonly int _channels;
    private float _gain = 1f;

    public NormalizationSampleProvider(ISampleProvider source)
    {
        _source = source;
        _channels = Math.Max(1, source.WaveFormat.Channels);
    }

    public WaveFormat WaveFormat => _source.WaveFormat;

    public int Read(float[] buffer, int offset, int count)
    {
        var read = _source.Read(buffer, offset, count);
        if (read <= 0)
        {
            return read;
        }

        double sum = 0;
        var samples = read;
        for (var i = 0; i < samples; i++)
        {
            var value = buffer[offset + i];
            sum += value * value;
        }

        var rms = Math.Sqrt(sum / Math.Max(1, samples));
        if (rms > 0.004)
        {
            var desired = (float)Math.Clamp(0.16 / rms, 0.55, 2.4);
            _gain += (desired - _gain) * 0.06f;
            _gain = Math.Clamp(_gain, 0.55f, 2.4f);
        }

        for (var i = 0; i < samples; i++)
        {
            buffer[offset + i] = Math.Clamp(buffer[offset + i] * _gain, -1f, 1f);
        }

        return read;
    }
}

public sealed record AudioOutputDevice(int Number, string Name);

public static class AudioDeviceCatalog
{
    public static IReadOnlyList<AudioOutputDevice> GetOutputDevices()
    {
        var devices = new List<AudioOutputDevice>
        {
            new(-1, "Системное устройство"),
        };
        try
        {
            var count = WaveOut.DeviceCount;
            for (var i = 0; i < count; i++)
            {
                var capabilities = WaveOut.GetCapabilities(i);
                var name = string.IsNullOrWhiteSpace(capabilities.ProductName)
                    ? "Устройство " + (i + 1)
                    : capabilities.ProductName.Trim();
                devices.Add(new AudioOutputDevice(i, name));
            }
        }
        catch (Exception)
        {
            // Список устройств недоступен — остаётся системное.
        }

        return devices
            .GroupBy(device => device.Name, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }
}

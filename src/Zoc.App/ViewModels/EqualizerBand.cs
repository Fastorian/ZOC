using System;

namespace Zoc.App.ViewModels;

public sealed class EqualizerBand : ObservableObject
{
    private readonly Action<int, double> _changed;
    private double _gain;

    public EqualizerBand(int index, string label, Action<int, double> changed)
    {
        Index = index;
        Label = label;
        _changed = changed;
    }

    public int Index { get; }
    public string Label { get; }

    public double Gain
    {
        get => _gain;
        set
        {
            var clamped = Math.Clamp(Math.Round(value, 1), -12, 12);
            if (Math.Abs(_gain - clamped) < 0.01)
            {
                return;
            }

            _gain = clamped;
            OnPropertyChanged();
            _changed(Index, _gain);
        }
    }

    internal void SetGainSilently(double value)
    {
        var clamped = Math.Clamp(Math.Round(value, 1), -12, 12);
        if (Math.Abs(_gain - clamped) < 0.01)
        {
            return;
        }

        _gain = clamped;
        OnPropertyChanged(nameof(Gain));
    }
}

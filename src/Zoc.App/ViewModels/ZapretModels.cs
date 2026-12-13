using System;
using System.Windows.Media;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class ServiceTile : ObservableObject
{
    private string _value = "—";
    private Brush _valueBrush = ThemeBrushes.Get("MutedBrush");

    public ServiceTile(string key, string title)
    {
        Key = key;
        Title = title;
    }

    public string Key { get; }
    public string Title { get; }

    public string Value
    {
        get => _value;
        set => Set(ref _value, value);
    }

    public Brush ValueBrush
    {
        get => _valueBrush;
        set => Set(ref _valueBrush, value);
    }
}

public sealed class StrategyRow : ObservableObject
{
    private bool _isChecked;
    private bool _isInstalled;

    public StrategyRow(string name, bool isChecked)
    {
        Name = name;
        _isChecked = isChecked;
    }

    public string Name { get; }

    public bool IsChecked
    {
        get => _isChecked;
        set
        {
            if (Set(ref _isChecked, value))
            {
                Changed?.Invoke();
            }
        }
    }

    public bool IsInstalled
    {
        get => _isInstalled;
        set
        {
            if (Set(ref _isInstalled, value))
            {
                OnPropertyChanged(nameof(Status));
                OnPropertyChanged(nameof(StatusBrush));
            }
        }
    }

    public string Status => IsInstalled ? "● установлена" : string.Empty;

    public Brush StatusBrush => ThemeBrushes.Get(IsInstalled ? "SuccessBrush" : "MutedBrush");

    public event Action? Changed;
}

public sealed class SubTabItem
{
    public SubTabItem(string key, string title)
    {
        Key = key;
        Title = title;
    }

    public string Key { get; }
    public string Title { get; }
}

public sealed class ChoiceRow
{
    public ChoiceRow(string key, string label)
    {
        Key = key;
        Label = label;
    }

    public string Key { get; }
    public string Label { get; }
}

public sealed class TestResultRow
{
    public TestResultRow(StrategyTestResult result)
    {
        Result = result;
    }

    public StrategyTestResult Result { get; }
    public string Strategy => Result.Strategy;
    public string Scope => $"{Result.Passed}/{Result.Total}";
    public string Latency => Result.AvgMs > 0 ? $"{Result.AvgMs:F0} мс" : "—";
    public string Verdict => Result.Verdict;
    public string Detail => Result.Detail;
    public int Passed => Result.Passed;
    public int TotalCount => Result.Total;
    public double AvgValue => Result.AvgMs;
    public bool IsBest => Result.Best;
    public string BestMark => Result.Best ? "★" : string.Empty;

    public Brush VerdictBrush => ThemeBrushes.Get(Result.Verdict switch
    {
        "работает" => "SuccessBrush",
        "частично" => "WarningBrush",
        "не работает" => "DangerBrush",
        _ => "MutedBrush",
    });
}

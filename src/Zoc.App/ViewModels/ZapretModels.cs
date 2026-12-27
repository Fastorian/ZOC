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
        var info = StrategyTagging.Describe(name);
        Tag = info.Tag;
        IsAdvanced = info.Advanced;
        SortRank = info.Rank;
        SearchText = name + " " + info.Tag + " " + info.Keywords;
    }

    public string Name { get; }

    /// <summary>Короткий человекочитаемый тег вида стратегии: «Базовая», «Fake TLS», «ALT», «Игры»…</summary>
    public string Tag { get; }

    /// <summary>Экспериментальный вариант (ALT/EXP), который по умолчанию прячется под фильтром.</summary>
    public bool IsAdvanced { get; }

    /// <summary>Порядок в списке: основные варианты выше, ALT/EXP — ниже.</summary>
    public int SortRank { get; }

    public string SearchText { get; }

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

/// <summary>Разбор имени bat-файла стратегии zapret в понятный тег и признак экспериментальности.</summary>
internal static class StrategyTagging
{
    public static (string Tag, bool Advanced, int Rank, string Keywords) Describe(string? name)
    {
        var lower = (name ?? string.Empty).ToLowerInvariant();
        var hasAlt = lower.Contains("alt", StringComparison.Ordinal);
        var hasExp = lower.Contains("exp", StringComparison.Ordinal);
        var advanced = hasAlt || hasExp;

        if (lower.Contains("games", StringComparison.Ordinal))
        {
            return ("Игры", advanced, 3, "games discord youtube twitch игры ютуб твич");
        }

        if (lower.Contains("simple fake", StringComparison.Ordinal))
        {
            return hasAlt
                ? ("Simple Fake · ALT", true, 11, "simple fake простой простая")
                : ("Simple Fake", false, 2, "simple fake простой простая");
        }

        if (lower.Contains("fake tls", StringComparison.Ordinal))
        {
            return hasAlt
                ? ("Fake TLS · ALT", true, 10, "fake tls auto фейк tls")
                : ("Fake TLS", false, 1, "fake tls auto фейк tls");
        }

        if (hasExp)
        {
            return ("EXP", true, 4, "экспериментальная experimental опытная");
        }

        if (hasAlt)
        {
            return ("ALT", true, 12, "альтернативная alt перебор");
        }

        return ("Базовая", false, 0, "general базовая основная стандартная");
    }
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

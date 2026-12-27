using System.Windows;
using System.Windows.Media;
using Zoc.App.Services;
using Zoc.App.ViewModels;

namespace Zoc.App;

/// <summary>Строка редактора адресов: значение, происхождение и результаты проверки.</summary>
public sealed class GameAddressEditItem : ObservableObject
{
    private string _value = string.Empty;
    private bool _isInvalid;
    private bool _isDuplicate;

    public GameAddressEditItem(string value, bool automatic, string source)
    {
        _value = value;
        Automatic = automatic;
        Source = source;
    }

    public string Value
    {
        get => _value;
        set => Set(ref _value, value);
    }

    public bool Automatic { get; }
    public string Source { get; }

    public bool IsInvalid
    {
        get => _isInvalid;
        set
        {
            if (Set(ref _isInvalid, value))
            {
                RaiseVisuals();
            }
        }
    }

    public bool IsDuplicate
    {
        get => _isDuplicate;
        set
        {
            if (Set(ref _isDuplicate, value))
            {
                RaiseVisuals();
            }
        }
    }

    public Brush Background => ThemeBrushes.Get(Automatic ? "WarningBgBrush" : "TileBrush");

    public Brush BorderBrush => IsInvalid
        ? ThemeBrushes.Get("DangerBrush")
        : IsDuplicate
            ? ThemeBrushes.Get("WarningBrush")
            : Automatic
                ? ThemeBrushes.Get("WarningBrush")
                : ThemeBrushes.Get("LineBrush");

    public Thickness BorderThickness => IsInvalid || IsDuplicate
        ? new Thickness(2)
        : new Thickness(1);

    private void RaiseVisuals()
    {
        OnPropertyChanged(nameof(Background));
        OnPropertyChanged(nameof(BorderBrush));
        OnPropertyChanged(nameof(BorderThickness));
    }
}

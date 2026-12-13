using System;
using System.ComponentModel;
using System.Windows.Media;

namespace Zoc.App.ViewModels;

public sealed class LauncherItem : INotifyPropertyChanged
{
    private readonly string _name;
    private readonly string _initial;
    private readonly Brush _background;
    private readonly ImageSource? _image;

    public LauncherItem(
        string name,
        string kind,
        string initial,
        Brush background,
        ImageSource? image = null,
        GameRow? game = null,
        ServiceTileRow? service = null)
    {
        _name = name;
        _initial = initial;
        _background = background;
        _image = image;
        Kind = kind;
        Game = game;
        Service = service;
    }

    public string Name => Game?.Name ?? Service?.Name ?? _name;
    public string Kind { get; }
    public string Initial => Game?.Initial ?? Service?.Icon ?? _initial;
    public Brush Background => Service?.IconBackground ?? _background;
    public ImageSource? Image => Game?.Cover ?? Service?.IconImage ?? _image;
    public GameRow? Game { get; }
    public ServiceTileRow? Service { get; }

    public bool HasImage => Image is not null;
    public bool IsGame => Kind == "game";
    public bool IsApplication => Kind == "app";
    public string ToolTip => Name;

    public Brush Foreground =>
        Background is SolidColorBrush brush
        && (0.299 * brush.Color.R + 0.587 * brush.Color.G + 0.114 * brush.Color.B) > 160
            ? DarkGlyphBrush
            : Brushes.White;

    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>Точечно обновляет плитку после загрузки обложки/иконки или смены имени.</summary>
    public void RefreshSource()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(Initial));
        OnPropertyChanged(nameof(Background));
        OnPropertyChanged(nameof(Image));
        OnPropertyChanged(nameof(HasImage));
        OnPropertyChanged(nameof(ToolTip));
        OnPropertyChanged(nameof(Foreground));
    }

    private void OnPropertyChanged(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    private static readonly Brush DarkGlyphBrush = CreateDarkGlyph();

    private static Brush CreateDarkGlyph()
    {
        var brush = new SolidColorBrush(Color.FromRgb(30, 30, 34));
        brush.Freeze();
        return brush;
    }
}

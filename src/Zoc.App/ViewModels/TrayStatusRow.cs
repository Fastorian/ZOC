using System.Windows.Media;
using Zoc.App.Services;

namespace Zoc.App.ViewModels;

public sealed class TrayStatusRow : ObservableObject
{
    private string _value = "проверка…";
    private Brush _dotBrush = ThemeBrushes.Get("MutedBrush");

    public TrayStatusRow(string label)
    {
        Label = label;
    }

    public string Label { get; }

    public string Value
    {
        get => _value;
        set => Set(ref _value, value);
    }

    public Brush DotBrush
    {
        get => _dotBrush;
        set => Set(ref _dotBrush, value);
    }
}

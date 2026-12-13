using System.Windows.Media;

namespace Zoc.App.ViewModels;

public sealed class NavItem : ObservableObject
{
    private bool _isVisible = true;

    public NavItem(string key, string title, string subtitle, string glyph, string description)
    {
        Key = key;
        Title = title;
        Subtitle = subtitle;
        Glyph = glyph;
        Description = description;
    }

    public string Key { get; }
    public string Title { get; }
    public string Subtitle { get; }
    public string Glyph { get; }
    public string Description { get; }

    public bool IsVisible
    {
        get => _isVisible;
        set => Set(ref _isVisible, value);
    }
}

public sealed class StatusTile : ObservableObject
{
    private string _value;
    private Brush _dotBrush;
    private bool _showInstall;
    private string _installText = "Установить";

    public StatusTile(string key, string label, string value, Brush dotBrush)
    {
        Key = key;
        Label = label;
        _value = value;
        _dotBrush = dotBrush;
    }

    public string Key { get; }
    public string Label { get; }

    public string Hint => Key switch
    {
        "zapret" => "Нажмите, чтобы запустить или остановить службу zapret",
        "warp" => "Нажмите, чтобы подключить или отключить WARP",
        "telegram" => "Нажмите, чтобы запустить или остановить Telegram-прокси",
        "dns" => "Открыть настройки DNS",
        _ => "Обновить статусы",
    };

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

    public bool ShowInstall
    {
        get => _showInstall;
        set => Set(ref _showInstall, value);
    }

    public string InstallText
    {
        get => _installText;
        set => Set(ref _installText, value);
    }
}

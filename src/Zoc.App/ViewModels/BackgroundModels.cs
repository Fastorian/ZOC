using System.IO;

namespace Zoc.App.ViewModels;

public sealed class BackgroundTemplateOption : ObservableObject
{
    private bool _isSelected;

    public BackgroundTemplateOption(string key, string label, string mode)
    {
        Key = key;
        Label = label;
        Mode = mode;
        SelectionKey = $"{mode}:{key}";
    }

    public string Key { get; }
    public string Label { get; }
    public string Mode { get; }
    public string SelectionKey { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

public sealed class BackgroundCustomOption : ObservableObject
{
    private bool _isSelected;

    public BackgroundCustomOption(string path)
    {
        Path = path;
        FileName = System.IO.Path.GetFileName(path);
        var extension = System.IO.Path.GetExtension(path).ToLowerInvariant();
        var displayName = System.IO.Path.GetFileNameWithoutExtension(path);
        DisplayName = System.Guid.TryParseExact(displayName, "N", out _)
            ? "Свой фон" + extension
            : FileName;
        KindLabel = System.IO.Path.GetExtension(path).TrimStart('.').ToUpperInvariant();
    }

    public string Path { get; }
    public string FileName { get; }
    public string DisplayName { get; }
    public string KindLabel { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }
}

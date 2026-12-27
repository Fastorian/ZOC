namespace Zoc.Core;

/// <summary>Похожий исполнитель из блока «Похоже на» Яндекс Музыки.</summary>
public sealed class YandexSimilarArtist
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? PhotoUrl { get; set; }
    public string Subtitle { get; set; } = string.Empty;
}

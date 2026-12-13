using System.Collections.Generic;
using Zoc.Core;

namespace Zoc.App.ViewModels;

/// <summary>Готовая подборка рекомендаций для плитки на вкладке «Рекомендации».</summary>
public sealed class MusicRecommendation
{
    public MusicRecommendation(
        string title,
        string subtitle,
        string? coverUrl,
        IReadOnlyList<VkAudioTrack> tracks)
    {
        Title = title;
        Subtitle = subtitle;
        CoverUrl = coverUrl;
        Tracks = tracks;
    }

    public string Title { get; }
    public string Subtitle { get; }
    public string? CoverUrl { get; }
    public IReadOnlyList<VkAudioTrack> Tracks { get; }

    // Для общего стиля карточки: рекомендации не являются «своими плейлистами».
    public bool IsOwn => false;
}

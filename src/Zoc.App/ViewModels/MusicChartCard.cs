using System.Collections.Generic;
using Zoc.Core;

namespace Zoc.App.ViewModels;

/// <summary>Карточка жанрового топ-100 в разделе «Топ-100».</summary>
public sealed class MusicChartCard : ObservableObject
{
    private string _title = string.Empty;
    private string _subtitle = string.Empty;
    private string? _coverUrl;
    private bool _isSelected;
    private bool _isLoading;
    private IReadOnlyList<VkAudioTrack> _tracks = System.Array.Empty<VkAudioTrack>();

    public MusicChartCard(string key, string genre)
    {
        Key = key;
        Genre = genre;
    }

    public string Key { get; }
    public string Genre { get; }
    public int Order { get; set; }

    public string Title
    {
        get => _title;
        set => Set(ref _title, value);
    }

    public string Subtitle
    {
        get => _subtitle;
        set => Set(ref _subtitle, value);
    }

    public string? CoverUrl
    {
        get => _coverUrl;
        set => Set(ref _coverUrl, value);
    }

    public VkPlaylist? Playlist { get; set; }

    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    public bool IsLoading
    {
        get => _isLoading;
        set => Set(ref _isLoading, value);
    }

    public IReadOnlyList<VkAudioTrack> Tracks
    {
        get => _tracks;
        set => Set(ref _tracks, value);
    }
}

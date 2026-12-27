using Zoc.Core;

namespace Zoc.App.ViewModels;

/// <summary>Один исполнитель в строке трека: имя, исходный трек и признак последнего.</summary>
public sealed class ArtistLink
{
    public ArtistLink(string name, VkAudioTrack track, bool isLast)
    {
        Name = name;
        Track = track;
        IsLast = isLast;
    }

    public string Name { get; }
    public VkAudioTrack Track { get; }
    public bool IsLast { get; }
}

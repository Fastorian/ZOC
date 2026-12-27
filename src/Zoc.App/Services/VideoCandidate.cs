namespace Zoc.App.Services;

/// <summary>Источник музыкального видео.</summary>
public enum VideoSource
{
    YouTube,
    Rutube,
}

/// <summary>
/// Найденный ролик с оценкой релевантности. Оценки YouTube и Rutube
/// считаются по одному набору правил, поэтому их можно сравнивать.
/// </summary>
public sealed record VideoCandidate(
    VideoSource Source,
    string VideoId,
    string Title,
    string Channel,
    int DurationSeconds,
    long ViewCount,
    bool Official,
    int Score);

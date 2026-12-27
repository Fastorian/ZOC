using System;
using System.IO;
using System.Linq;

namespace Zoc.Core;

/// <summary>
/// Форматы пользовательских обложек треков: обычные изображения, анимированный GIF
/// и видео (воспроизводится как обложка без звука).
/// </summary>
public static class TrackCoverFiles
{
    public static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif"];
    public static readonly string[] VideoExtensions = [".mp4", ".m4v", ".mov", ".webm", ".wmv", ".avi", ".mkv"];
    public static readonly string[] SupportedExtensions = [.. ImageExtensions, .. VideoExtensions];

    public const long MaxImageFileSizeBytes = 80L * 1024 * 1024;
    public const long MaxVideoFileSizeBytes = 300L * 1024 * 1024;

    public const string ImageDialogFilter =
        "Изображения и GIF|*.png;*.jpg;*.jpeg;*.bmp;*.gif";
    public const string VideoDialogFilter =
        "Видео (без звука)|*.mp4;*.m4v;*.mov;*.webm;*.wmv;*.avi;*.mkv";
    public const string DialogFilter =
        "Фото, GIF и видео|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.mp4;*.m4v;*.mov;*.webm;*.wmv;*.avi;*.mkv|" +
        "Изображения и GIF|*.png;*.jpg;*.jpeg;*.bmp;*.gif|" +
        "Видео (без звука)|*.mp4;*.m4v;*.mov;*.webm;*.wmv;*.avi;*.mkv|" +
        "Все файлы|*.*";

    public static bool IsSupported(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var extension = Path.GetExtension(path);
        return SupportedExtensions.Any(item => string.Equals(item, extension, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsVideo(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        var extension = Path.GetExtension(path);
        return VideoExtensions.Any(item => string.Equals(item, extension, StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsGif(string? path) =>
        string.Equals(Path.GetExtension(path ?? string.Empty), ".gif", StringComparison.OrdinalIgnoreCase);

    public static long MaxFileSizeBytes(string? path) =>
        IsVideo(path) ? MaxVideoFileSizeBytes : MaxImageFileSizeBytes;
}

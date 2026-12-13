using System;
using System.Collections.Generic;
using System.Linq;

namespace Zoc.App.ViewModels;

/// <summary>
/// The converter's built-in operations and the slices shown on the circular wheels.
/// </summary>
public static class ConverterCatalog
{
    public const string Images = "images";
    public const string Video = "video";
    public const string Audio = "audio";
    public const string Pdf = "pdf";
    public const string Documents = "documents";
    public const string Slides = "slides";
    public const string Spreadsheets = "spreadsheets";
    public const string Subtitles = "subtitles";
    public const string Archives = "archives";
    public const string Anything = "anything";

    public static readonly IReadOnlyList<(string Key, string Name, string Glyph)> Groups =
    [
        (Images, "Изображения", "\uE91B"),
        (Video, "Видео", "\uE714"),
        (Audio, "Аудио", "\uE8D6"),
        (Pdf, "PDF", "\uE7C3"),
        (Documents, "Документы", "\uE8A5"),
        (Slides, "Презентации", "\uE7C3"),
        (Spreadsheets, "Таблицы", "\uE80A"),
        (Subtitles, "Субтитры", "\uE8C1"),
        (Archives, "Архивы", "\uE7B8"),
        (Anything, "Любые файлы", "\uE8B7"),
    ];

    public static IReadOnlyList<ConverterOperationDef> Build()
    {
        var ops = new List<ConverterOperationDef>();

        void Add(string id, string wheel, string group, string label, string? subtitle, string glyph, bool isFormat = false) =>
            ops.Add(new ConverterOperationDef(id, wheel, group, label, subtitle, glyph, isFormat));

        // Conversion wheel.
        foreach (var format in new[] { "jpg", "png", "webp", "avif", "tiff", "ico", "pdf", "mp4", "webm" })
            Add("image.to." + format, "convert", Images, format.ToUpperInvariant(), format is "pdf" ? "документ" : format is "mp4" or "webm" ? "видео" : null, "\uE91B", true);
        foreach (var format in new[] { "mp4", "mov", "mkv", "webm", "gif", "mp3" })
            Add("video.to." + format, "convert", Video, format.ToUpperInvariant(), format == "mp3" ? "только звук" : null, "\uE714", true);
        foreach (var format in new[] { "mp3", "m4a", "wav", "flac", "ogg", "opus", "aiff" })
            Add("audio.to." + format, "convert", Audio, format.ToUpperInvariant(), null, "\uE8D6", true);
        foreach (var format in new[] { "docx", "jpg", "png", "pptx", "txt", "md", "html", "epub" })
            Add("pdf.to." + format, "convert", Pdf, format.ToUpperInvariant(), format is "jpg" or "png" ? "первая страница" : format is "docx" ? "Word" : format is "pptx" ? "PowerPoint" : format is "epub" ? "электронная книга" : null, "\uE7C3", true);
        foreach (var format in new[] { "docx", "pdf", "odt", "md", "html", "txt", "epub", "rtf" })
            Add("doc.to." + format, "convert", Documents, format.ToUpperInvariant(), null, "\uE8A5", true);
        foreach (var format in new[] { "pdf", "png", "jpg", "pptx", "odp" })
            Add("slides.to." + format, "convert", Slides, format.ToUpperInvariant(), format is "png" or "jpg" ? "первый слайд" : null, "\uE7C3", true);
        foreach (var format in new[] { "xlsx", "csv", "tsv", "ods", "pdf" })
            Add("sheet.to." + format, "convert", Spreadsheets, format.ToUpperInvariant(), format is "xlsx" ? "Excel" : null, "\uE80A", true);
        foreach (var format in new[] { "srt", "vtt", "txt" })
            Add("subs.to." + format, "convert", Subtitles, format.ToUpperInvariant(), null, "\uE8C1", true);
        Add("archive.extract", "convert", Archives, "Распаковать", null, "\uE7B8");
        foreach (var format in new[] { "zip", "tar", "tar.gz" })
            Add("archive.to." + format, "convert", Archives, format.ToUpperInvariant(), null, "\uE7B8", true);

        // Tools wheel.
        Add("image.compress", "tools", Images, "Сжать", null, "\uE740");
        Add("image.half", "tools", Images, "Уменьшить", "50 %", "\uE740");
        Add("image.max1920", "tools", Images, "Макс. 1920 px", "для интернета", "\uE740");
        Add("image.rotate.right", "tools", Images, "Повернуть", "вправо", "\uE7AD");
        Add("image.rotate.left", "tools", Images, "Повернуть", "влево", "\uE7AD");
        Add("image.flip", "tools", Images, "Отразить", null, "\uE8AB");
        Add("image.square", "tools", Images, "Квадрат", "обрезка", "\uE7A8");
        Add("image.grayscale", "tools", Images, "Оттенки серого", null, "\uE790");
        Add("image.strip", "tools", Images, "Без метаданных", "GPS, EXIF", "\uE74D");
        Add("image.merge.pdf", "tools", Images, "Объединить в PDF", null, "\uE8A5");
        Add("image.ocr", "tools", Images, "Извлечь текст", "OCR", "\uE8D2");

        Add("video.compress", "tools", Video, "Сжать", null, "\uE740");
        Add("video.720p", "tools", Video, "720p", "уменьшение", "\uE740");
        Add("video.mute", "tools", Video, "Без звука", null, "\uE74F");
        Add("video.trim", "tools", Video, "Обрезать", "начало–конец", "\uE916");
        Add("video.rotate", "tools", Video, "Повернуть", "вправо", "\uE7AD");
        Add("video.speed2", "tools", Video, "Ускорить", "2×", "\uE768");
        Add("video.thumbnail", "tools", Video, "Миниатюра", "кадр PNG", "\uE722");

        Add("audio.compress", "tools", Audio, "Сжать", "MP3 · качество", "\uE740");
        Add("audio.normalize", "tools", Audio, "Нормализовать", "громкость", "\uE9E9");
        Add("audio.trim", "tools", Audio, "Обрезать", "начало–конец", "\uE916");
        Add("audio.concat", "tools", Audio, "Объединить", null, "\uE8A5");

        Add("pdf.merge", "tools", Pdf, "Объединить PDF", null, "\uE8A5");
        Add("pdf.split", "tools", Pdf, "Разделить", "на страницы", "\uE8A5");
        Add("pdf.rotate", "tools", Pdf, "Повернуть", "вправо", "\uE7AD");
        Add("pdf.optimize", "tools", Pdf, "Оптимизировать", null, "\uE740");

        Add("archive.tools.zip", "tools", Anything, "В архив", "ZIP", "\uE7B8");
        Add("archive.tools.tar.gz", "tools", Anything, "В архив", "TAR.GZ", "\uE7B8");

        // Actions wheel.
        Add("file.copy", "actions", Anything, "Копировать", "в папку…", "\uE8C8");
        Add("file.move", "actions", Anything, "Переместить", "в папку…", "\uE8DE");
        Add("file.copyPath", "actions", Anything, "Копировать путь", null, "\uE8C8");
        Add("file.terminal", "actions", Anything, "Терминал", "открыть здесь", "\uE756");
        Add("file.openFolder", "actions", Anything, "Показать в папке", null, "\uE838");
        Add("file.properties", "actions", Anything, "Свойства", null, "\uE713");

        return ops;
    }

    public static string GroupName(string key) =>
        Groups.FirstOrDefault(group => group.Key == key).Name ?? key;

    public static string GroupGlyph(string key) =>
        Groups.FirstOrDefault(group => group.Key == key).Glyph ?? "\uE8B7";
}

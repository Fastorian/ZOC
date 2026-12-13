using System;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Zoc.Core;

/// <summary>
/// Чинит «кракозябры», когда UTF-8 текст был прочитан как Windows-1251
/// или Latin-1 (частый случай у сторонних баз текстов песен).
/// Нормальный русский текст не трогает.
/// </summary>
public static class TextEncodingRepair
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// Пары, которые появляются только при неверном чтении UTF-8:
    /// кириллическая Р/С + «хвост» UTF-8 байта, либо Latin-1 Ð/Ñ.
    /// Обычные «С.», «Р.», «С++» сюда не попадают.
    /// </summary>
    private static readonly Regex StrongSuspicious = new(
        @"[\u0420\u0421][\u0080-\u00BF\u0401\u0402-\u040F\u0451\u0452-\u045F"
        + @"\u0490\u0491\u20AC\u2116\u2122]"
        + @"|[\u00C2-\u00F4][\u0080-\u00BF]",
        RegexOptions.Compiled);

    /// <summary>
    /// Пунктуационные «хвосты» вроде «С…» или «С’» сами по себе ещё не
    /// доказывают битую кодировку — их требует минимум два.
    /// </summary>
    private static readonly Regex WeakSuspicious = new(
        @"[\u0420\u0421][\u2018-\u203A]|[\u00C2-\u00F4][\u2018-\u203A]",
        RegexOptions.Compiled);

    static TextEncodingRepair()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }
        catch (Exception)
        {
            // Провайдер кодировок уже зарегистрирован.
        }
    }

    public static string Repair(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !LooksBroken(value))
        {
            return value ?? string.Empty;
        }

        var best = value;
        var bestScore = SuspiciousCount(value);
        TryCodePage(1251, value, ref best, ref bestScore);
        TryCodePage(1252, value, ref best, ref bestScore);
        TryEncoding(Encoding.Latin1, value, ref best, ref bestScore);
        return best;
    }

    private static bool LooksBroken(string value) =>
        StrongSuspicious.Matches(value).Count > 0
        || WeakSuspicious.Matches(value).Count >= 2;

    private static int SuspiciousCount(string value) =>
        StrongSuspicious.Matches(value).Count + WeakSuspicious.Matches(value).Count;

    private static void TryCodePage(
        int codePage,
        string value,
        ref string best,
        ref int bestScore)
    {
        try
        {
            var encoding = Encoding.GetEncoding(
                codePage,
                EncoderFallback.ExceptionFallback,
                DecoderFallback.ExceptionFallback);
            TryEncoding(encoding, value, ref best, ref bestScore);
        }
        catch (Exception)
        {
            // Кодировка недоступна в этой среде.
        }
    }

    private static void TryEncoding(
        Encoding encoding,
        string value,
        ref string best,
        ref int bestScore)
    {
        try
        {
            var bytes = encoding.GetBytes(value);
            var candidate = StrictUtf8.GetString(bytes);
            if (candidate.Length == 0
                || candidate.Contains('\uFFFD', StringComparison.Ordinal)
                || candidate.Count('?') > value.Count('?'))
            {
                return;
            }

            var score = SuspiciousCount(candidate);
            if (score < bestScore)
            {
                best = candidate;
                bestScore = score;
            }
        }
        catch (Exception)
        {
            // Строгий round-trip не сложился — вариант не подходит.
        }
    }
}

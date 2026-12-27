using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace Zoc.App.Services;

/// <summary>
/// Общие правила нормализации и оценки роликов для YouTube и Rutube.
/// </summary>
internal static class VideoMatching
{
    internal static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);
    internal static readonly Regex FeatProdRegex = new(
        @"\s*[\(\[\{][^\)\]\}]*(?:feat|ft|featuring|prod|при\s+участии)[^\)\]\}]*[\)\]\}]"
        + @"|\s+(?:feat|ft|featuring|prod)\.?\s+.*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    internal static readonly Regex ArtistSeparatorRegex = new(
        @"\s*(?:[,;]|&|/|\+|\bfeaturing\b\.?|\bfeat\b\.?|\bft\b\.?|\bvs\b\.?|\bпри\s+участии\b|\bx\s*)\s*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string NormalizeKey(string value) => Normalize(value);

    internal static string Normalize(string? value)
    {
        var text = (value ?? string.Empty)
            .ToLowerInvariant()
            .Replace('ё', 'е')
            .Normalize(NormalizationForm.FormD);
        var builder = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            if (ch is '$' or '!' or '@')
            {
                var previous = i > 0 ? text[i - 1] : '\0';
                var next = i + 1 < text.Length ? text[i + 1] : '\0';
                if (char.IsAsciiLetterOrDigit(previous) && char.IsAsciiLetterOrDigit(next))
                {
                    // A$AP → asap, Ke$ha → kesha, P!nk → pink.
                    builder.Append(ch switch
                    {
                        '$' => 's',
                        '!' => 'i',
                        _ => 'a',
                    });
                }
                else
                {
                    builder.Append(' ');
                }

                continue;
            }

            if (char.IsLetterOrDigit(ch) || char.IsWhiteSpace(ch))
            {
                builder.Append(ch);
            }
            else if (ch is not ('\'' or '’' or '.'))
            {
                // Пунктуация разделяет слова: «Дико,например» = «Дико например».
                builder.Append(' ');
            }
        }

        return WhitespaceRegex.Replace(builder.ToString(), " ").Trim();
    }

    internal static string Transliterate(string value)
    {
        var builder = new StringBuilder(value.Length + 8);
        foreach (var ch in value)
        {
            builder.Append(ch switch
            {
                'а' => "a",
                'б' => "b",
                'в' => "v",
                'г' => "g",
                'д' => "d",
                'е' => "e",
                'ж' => "zh",
                'з' => "z",
                'и' => "i",
                'й' => "i",
                'к' => "k",
                'л' => "l",
                'м' => "m",
                'н' => "n",
                'о' => "o",
                'п' => "p",
                'р' => "r",
                'с' => "s",
                'т' => "t",
                'у' => "u",
                'ф' => "f",
                'х' => "kh",
                'ц' => "ts",
                'ч' => "ch",
                'ш' => "sh",
                'щ' => "shch",
                'ъ' => string.Empty,
                'ы' => "y",
                'ь' => string.Empty,
                'э' => "e",
                'ю' => "yu",
                'я' => "ya",
                'і' => "i",
                'ї' => "i",
                'є' => "e",
                'ґ' => "g",
                _ => ch.ToString(),
            });
        }

        return builder.ToString();
    }

    internal static string Compact(string value) =>
        value.Replace(" ", string.Empty, StringComparison.Ordinal);

    internal static List<string> Tokenize(string value) =>
        value.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(token => token.Length >= 2)
            .Distinct(StringComparer.Ordinal)
            .ToList();

    internal static bool HasWord(string text, string word) =>
        (" " + text + " ").Contains(" " + word + " ", StringComparison.Ordinal);

    internal static bool MatchesAlias(string text, string alias)
    {
        if (alias.Length == 0)
        {
            return false;
        }

        if (alias.Contains(' '))
        {
            if (text.Contains(alias, StringComparison.Ordinal))
            {
                return true;
            }

            // «A$AP Rocky» → «asap rocky», а канал может быть «asaprockyuptown».
            return Compact(text).Contains(Compact(alias), StringComparison.Ordinal);
        }

        if (HasWord(text, alias))
        {
            return true;
        }

        if (alias.Length < 6)
        {
            return false;
        }

        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Math.Abs(word.Length - alias.Length) <= 1
                && Levenshtein(word, alias) <= 1)
            {
                return true;
            }
        }

        return false;
    }

    internal static int Levenshtein(string left, string right)
    {
        var previous = new int[right.Length + 1];
        for (var j = 0; j <= right.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= left.Length; i++)
        {
            var current = new int[right.Length + 1];
            current[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                var cost = left[i - 1] == right[j - 1] ? 0 : 1;
                current[j] = Math.Min(
                    Math.Min(current[j - 1] + 1, previous[j] + 1),
                    previous[j - 1] + cost);
            }

            previous = current;
        }

        return previous[right.Length];
    }

    /// <summary>
    /// Проверяет, что ролик — именно клип, а не кавер/караоке/лирик-видео/реакция.
    /// Маркеры, которые уже есть в названии самого трека (например, трек «Song (Remix)»),
    /// не считаются мусором.
    /// </summary>
    internal static bool IsCleanClipTitleFor(string title, string? trackTitle)
    {
        var text = Normalize(title);
        var wanted = Normalize(trackTitle);
        bool InWanted(string marker) => wanted.Length > 0 && wanted.Contains(marker, StringComparison.Ordinal);
        bool InWantedWord(string word) => wanted.Length > 0 && HasWord(wanted, word);

        if (HasWord(text, "remix") && !InWantedWord("remix")) return false;
        if (text.Contains("ремикс", StringComparison.Ordinal) && !InWanted("ремикс")) return false;
        if (HasWord(text, "cover") && !InWantedWord("cover")) return false;
        if (text.Contains("кавер", StringComparison.Ordinal) && !InWanted("кавер")) return false;
        if (text.Contains("karaoke", StringComparison.Ordinal) && !InWanted("karaoke")) return false;
        if (text.Contains("караоке", StringComparison.Ordinal) && !InWanted("караоке")) return false;
        if (text.Contains("instrumental", StringComparison.Ordinal) && !InWanted("instrumental")) return false;
        if (text.Contains("nightcore", StringComparison.Ordinal) && !InWanted("nightcore")) return false;
        if (text.Contains("slowed", StringComparison.Ordinal) && !InWanted("slowed")) return false;
        if (text.Contains("reverb", StringComparison.Ordinal) && !InWanted("reverb")) return false;
        if (text.Contains("sped up", StringComparison.Ordinal) && !InWanted("sped up")) return false;
        if (text.Contains("speed up", StringComparison.Ordinal) && !InWanted("speed up")) return false;
        if (text.Contains("mashup", StringComparison.Ordinal) && !InWanted("mashup")) return false;
        if (text.Contains("bass boosted", StringComparison.Ordinal) && !InWanted("bass boosted")) return false;
        if (HasWord(text, "8d") && !InWantedWord("8d")) return false;
        if (HasWord(text, "live") && !InWantedWord("live")) return false;
        if (HasWord(text, "audio") && !InWantedWord("audio")) return false;
        if ((HasWord(text, "lyrics") || HasWord(text, "lyric"))
            && !InWantedWord("lyrics")
            && !InWantedWord("lyric"))
        {
            return false;
        }

        if (text.Contains("текст", StringComparison.Ordinal) && !InWanted("текст")) return false;
        if ((HasWord(text, "text") && !InWantedWord("text"))
            || (HasWord(text, "tekst") && !InWantedWord("tekst")))
        {
            return false;
        }

        if ((HasWord(text, "minus") && !InWantedWord("minus"))
            || (text.Contains("минус", StringComparison.Ordinal) && !InWanted("минус")))
        {
            return false;
        }

        if (text.Contains("backing track", StringComparison.Ordinal) && !InWanted("backing track")) return false;
        if (text.Contains("visualizer", StringComparison.Ordinal) && !InWanted("visualizer")) return false;
        if ((text.Contains("acapella", StringComparison.Ordinal) || text.Contains("акапелла", StringComparison.Ordinal) || text.Contains("а капелла", StringComparison.Ordinal))
            && !InWanted("acapella")
            && !InWanted("акапелла")
            && !InWanted("а капелла"))
        {
            return false;
        }

        if ((text.Contains("dance practice", StringComparison.Ordinal)
             || text.Contains("choreograph", StringComparison.Ordinal)
             || text.Contains("хореограф", StringComparison.Ordinal))
            && !InWanted("dance practice")
            && !InWanted("хореограф"))
        {
            return false;
        }

        if (HasWord(text, "chords")
            || HasWord(text, "tabs")
            || text.Contains("аккорд", StringComparison.Ordinal)
            || text.Contains("табы", StringComparison.Ordinal))
        {
            return false;
        }

        if ((text.Contains("making of", StringComparison.Ordinal)
             || text.Contains("backstage", StringComparison.Ordinal)
             || text.Contains("бэкстейдж", StringComparison.Ordinal)
             || text.Contains("behind the scenes", StringComparison.Ordinal))
            && !InWanted("making of")
            && !InWanted("backstage"))
        {
            return false;
        }

        if (text.Contains("sliv", StringComparison.Ordinal) && !InWanted("sliv")) return false;
        if (text.Contains("слив", StringComparison.Ordinal) && !InWanted("слив")) return false;
        if (HasWord(text, "tutorial") || HasWord(text, "урок") || text.Contains("как играть", StringComparison.Ordinal)) return false;
        if (HasWord(text, "reaction") && !InWantedWord("reaction")) return false;
        if (text.Contains("пародия", StringComparison.Ordinal) || text.Contains("parody", StringComparison.Ordinal)) return false;
        if (text.Contains("tribute", StringComparison.Ordinal) && !InWanted("tribute")) return false;
        return true;
    }

    internal static bool HasClipMarker(string title)
    {
        var text = WhitespaceRegex
            .Replace(Normalize(title).Replace("unofficial", " ", StringComparison.Ordinal), " ")
            .Trim();
        if (text.Length == 0)
        {
            return false;
        }

        var spaced = " " + text + " ";
        return spaced.Contains(" official video ", StringComparison.Ordinal)
               || spaced.Contains(" official music video ", StringComparison.Ordinal)
               || spaced.Contains(" music video ", StringComparison.Ordinal)
               || spaced.Contains(" official clip ", StringComparison.Ordinal)
               || spaced.Contains(" official film ", StringComparison.Ordinal)
               || spaced.Contains(" официальный клип ", StringComparison.Ordinal)
               || spaced.Contains(" официальное видео ", StringComparison.Ordinal)
               || spaced.Contains(" видеоклип ", StringComparison.Ordinal)
               || HasWord(text, "клип")
               || HasWord(text, "klip")
               || HasWord(text, "videoklip")
               || HasWord(text, "premiere")
               || HasWord(text, "premera")
               || HasWord(text, "премьера");
    }

    /// <summary>
    /// Явно не клип: игры, прохождения, влоги, школьники, реакции, нарезки.
    /// Такие ролики не должны выигрывать у настоящего клипа.
    /// </summary>
    internal static bool IsJunkTitle(string title)
    {
        var text = Normalize(title);
        return HasWord(text, "osu")
               || HasWord(text, "gameplay")
               || text.Contains("геймплей", StringComparison.Ordinal)
               || text.Contains("прохожд", StringComparison.Ordinal)
               || text.Contains("летсплей", StringComparison.Ordinal)
               || text.Contains("влог", StringComparison.Ordinal)
               || HasWord(text, "vlog")
               || text.Contains("школьник", StringComparison.Ordinal)
               || text.Contains("прикол", StringComparison.Ordinal)
               || text.Contains("нарезк", StringComparison.Ordinal)
               || text.Contains("сниппет", StringComparison.Ordinal)
               || HasWord(text, "snippet")
               || HasWord(text, "snippets")
               || text.Contains("tiktok", StringComparison.Ordinal)
               || HasWord(text, "shorts")
               || HasWord(text, "reels")
               || text.Contains("реакция", StringComparison.Ordinal)
               || HasWord(text, "reaction")
               || text.Contains("обзор", StringComparison.Ordinal)
               || text.Contains("разбор", StringComparison.Ordinal)
               || text.Contains("подкаст", StringComparison.Ordinal)
               || text.Contains("интервью", StringComparison.Ordinal)
               || text.Contains("live at", StringComparison.Ordinal)
               || text.Contains("live from", StringComparison.Ordinal)
               || text.Contains("concert", StringComparison.Ordinal)
               || text.Contains("концерт", StringComparison.Ordinal)
               || text.Contains("festival", StringComparison.Ordinal)
               || text.Contains("фестивал", StringComparison.Ordinal)
               || text.Contains("performance", StringComparison.Ordinal)
               || text.Contains("выступлен", StringComparison.Ordinal)
               || text.Contains("преми", StringComparison.Ordinal)
               || text.Contains("награжд", StringComparison.Ordinal)
               || text.Contains("церемон", StringComparison.Ordinal)
               || HasWord(text, "award")
               || HasWord(text, "awards")
               || text.Contains("муз тв", StringComparison.Ordinal)
               || text.Contains("муз-тв", StringComparison.Ordinal)
               || text.Contains("телеэфир", StringComparison.Ordinal)
               || text.Contains("эфир", StringComparison.Ordinal)
               || text.Contains("compilation", StringComparison.Ordinal)
               || text.Contains("сборник", StringComparison.Ordinal)
               || text.Contains("playlist", StringComparison.Ordinal)
               || text.Contains("плейлист", StringComparison.Ordinal)
               || text.Contains("10 hours", StringComparison.Ordinal)
               || text.Contains("10 часов", StringComparison.Ordinal)
               || HasWord(text, "tutorial")
               || HasWord(text, "trailer")
               || text.Contains("трейлер", StringComparison.Ordinal)
               || HasWord(text, "teaser")
               || text.Contains("тизер", StringComparison.Ordinal)
               || HasWord(text, "ringtone")
               || text.Contains("рингтон", StringComparison.Ordinal);
    }

    internal static bool HasPhrase(string text, string phrase) =>
        phrase.Length > 0
        && (" " + text + " ").Contains(" " + phrase + " ", StringComparison.Ordinal);

    internal static int TitleScore(string candidateTitle, string wantedTitle)
    {
        if (wantedTitle.Length == 0)
        {
            return 0;
        }

        if (string.Equals(candidateTitle, wantedTitle, StringComparison.Ordinal))
        {
            return 160;
        }

        if (HasPhrase(candidateTitle, wantedTitle))
        {
            return 135;
        }

        if (candidateTitle.Contains(wantedTitle, StringComparison.Ordinal))
        {
            return 120;
        }

        var tokens = Tokenize(wantedTitle);
        if (tokens.Count == 0)
        {
            return HasPhrase(candidateTitle, wantedTitle) ? 120 : 0;
        }

        var matched = tokens.Count(token => HasPhrase(candidateTitle, token));
        var score = matched * 18;
        if (matched == tokens.Count && tokens.Count >= 2)
        {
            score += 30;
        }

        return score;
    }

    internal static List<string> SplitArtistAliases(string artist)
    {
        var aliases = new List<string>();
        var full = Normalize(artist);
        if (full.Length == 0)
        {
            return aliases;
        }

        aliases.Add(full);
        if (string.IsNullOrWhiteSpace(artist))
        {
            return aliases;
        }

        foreach (var part in ArtistSeparatorRegex.Split(artist))
        {
            var alias = Normalize(part);
            if (alias.Length >= 2 && !aliases.Contains(alias, StringComparer.Ordinal))
            {
                aliases.Add(alias);
            }
        }

        return aliases;
    }

    internal static IEnumerable<string> BuildQueries(string artist, string title)
    {
        var full = (artist + " " + title).Trim();
        var rawParts = ArtistSeparatorRegex.Split(artist ?? string.Empty)
            .Select(part => part.Trim())
            .Where(part => part.Length > 0)
            .ToList();
        var primaryArtist = rawParts.Count > 0 ? rawParts[0] : (artist ?? string.Empty).Trim();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        string[] candidates =
        {
            (Normalize(artist) + " " + Normalize(title)).Trim(),
            full,
            (title + " " + primaryArtist).Trim(),
            (primaryArtist + " " + title + " official video").Trim(),
            (primaryArtist + " " + title + " клип").Trim(),
            (primaryArtist + " " + title).Trim(),
            title.Trim(),
        };

        foreach (var candidate in candidates)
        {
            if (candidate.Length >= 2 && seen.Add(Normalize(candidate)))
            {
                yield return candidate;
            }
        }
    }

    /// <summary>Оценка длительности: точное совпадение важнее популярности.</summary>
    internal static int DurationScore(int candidateSeconds, int trackSeconds)
    {
        if (trackSeconds <= 0 || candidateSeconds <= 0)
        {
            return 0;
        }

        var delta = Math.Abs(trackSeconds - candidateSeconds);
        return delta switch
        {
            <= 4 => 45,
            <= 12 => 25,
            <= 30 => 8,
            <= 60 => 0,
            <= 120 => -30,
            _ => -80,
        };
    }

    /// <summary>Бонус за популярность ролика.</summary>
    internal static int PopularityScore(long viewCount)
    {
        if (viewCount <= 0)
        {
            return 0;
        }

        var score = (int)Math.Min(320, Math.Log10(viewCount + 1) * 30);
        score += viewCount switch
        {
            >= 100_000_000 => 120,
            >= 10_000_000 => 80,
            >= 1_000_000 => 50,
            < 1_000 => -80,
            < 10_000 => -40,
            _ => 0,
        };
        return score;
    }

    /// <summary>Штрафы за каверы, ремиксы, реакции и прочие не-клипы.</summary>
    internal static int TitlePenalty(string candidateTitle, bool official)
    {
        var score = 0;

        if (HasWord(candidateTitle, "cover")
            || candidateTitle.Contains("кавер", StringComparison.Ordinal)
            || candidateTitle.Contains("kaver", StringComparison.Ordinal)
            || candidateTitle.Contains("karaoke", StringComparison.Ordinal)
            || candidateTitle.Contains("караоке", StringComparison.Ordinal)
            || candidateTitle.Contains("instrumental", StringComparison.Ordinal)
            || candidateTitle.Contains("nightcore", StringComparison.Ordinal)
            || candidateTitle.Contains("slowed", StringComparison.Ordinal)
            || candidateTitle.Contains("reverb", StringComparison.Ordinal)
            || candidateTitle.Contains("tribute", StringComparison.Ordinal)
            || candidateTitle.Contains("parody", StringComparison.Ordinal))
        {
            score -= 60;
        }

        if (candidateTitle.Contains("remix", StringComparison.Ordinal)
            || candidateTitle.Contains("ремикс", StringComparison.Ordinal)
            || candidateTitle.Contains("remiks", StringComparison.Ordinal)
            || candidateTitle.Contains("mashup", StringComparison.Ordinal)
            || candidateTitle.Contains("speed up", StringComparison.Ordinal)
            || candidateTitle.Contains("sped up", StringComparison.Ordinal))
        {
            score -= 150;
        }

        if (candidateTitle.Contains("sliv", StringComparison.Ordinal)
            || candidateTitle.Contains("слив", StringComparison.Ordinal)
            || candidateTitle.Contains("leak", StringComparison.Ordinal)
            || candidateTitle.Contains("утечка", StringComparison.Ordinal)
            || HasWord(candidateTitle, "demo")
            || candidateTitle.Contains("демо", StringComparison.Ordinal))
        {
            score -= 50;
        }

        if (candidateTitle.Contains("shorts", StringComparison.Ordinal)
            || candidateTitle.Contains("reaction", StringComparison.Ordinal))
        {
            score -= 35;
        }

        if (!official)
        {
            if (HasWord(candidateTitle, "текст")
                || HasWord(candidateTitle, "tekst")
                || HasWord(candidateTitle, "text")
                || HasWord(candidateTitle, "lyrics")
                || HasWord(candidateTitle, "lyric"))
            {
                score -= 250;
            }

            if (HasWord(candidateTitle, "2")
                || HasWord(candidateTitle, "смотрит")
                || HasWord(candidateTitle, "smotrit")
                || HasWord(candidateTitle, "слушает")
                || HasWord(candidateTitle, "slushaet")
                || HasWord(candidateTitle, "реакция")
                || HasWord(candidateTitle, "reaktsiya")
                || HasWord(candidateTitle, "reaction")
                || HasWord(candidateTitle, "review")
                || HasWord(candidateTitle, "пародия")
                || HasWord(candidateTitle, "parodiya"))
            {
                score -= 200;
            }
        }

        if (HasWord(candidateTitle, "interview")
            || candidateTitle.Contains("объясня", StringComparison.Ordinal)
            || HasWord(candidateTitle, "podcast")
            || candidateTitle.Contains("подкаст", StringComparison.Ordinal)
            || HasWord(candidateTitle, "review")
            || candidateTitle.Contains("разбор", StringComparison.Ordinal))
        {
            score -= 100;
        }

        if (HasWord(candidateTitle, "live")
            && !candidateTitle.Contains("official video", StringComparison.Ordinal)
            && !candidateTitle.Contains("music video", StringComparison.Ordinal)
            && !candidateTitle.Contains("клип", StringComparison.Ordinal))
        {
            score -= 25;
        }

        if (HasWord(candidateTitle, "official")
            || HasWord(candidateTitle, "ofitsial")
            || candidateTitle.Contains("klip", StringComparison.Ordinal)
            || candidateTitle.Contains("клип", StringComparison.Ordinal)
            || candidateTitle.Contains("видеоклип", StringComparison.Ordinal))
        {
            score += 30;
        }

        if (candidateTitle.Contains("audio", StringComparison.Ordinal)
            || candidateTitle.Contains("lyrics", StringComparison.Ordinal)
            || candidateTitle.Contains("lyric video", StringComparison.Ordinal))
        {
            score -= 20;
        }

        if (candidateTitle.Contains("official video", StringComparison.Ordinal)
            || candidateTitle.Contains("official music video", StringComparison.Ordinal)
            || candidateTitle.Contains("music video", StringComparison.Ordinal)
            || candidateTitle.Contains("official clip", StringComparison.Ordinal)
            || candidateTitle.Contains("videoklip", StringComparison.Ordinal)
            || candidateTitle.Contains("klip", StringComparison.Ordinal)
            || candidateTitle.Contains("клип", StringComparison.Ordinal)
            || candidateTitle.Contains("premera", StringComparison.Ordinal)
            || candidateTitle.Contains("premiere", StringComparison.Ordinal))
        {
            score += 60;
        }

        return score;
    }
}

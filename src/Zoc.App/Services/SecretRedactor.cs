using System.Text.RegularExpressions;

namespace Zoc.App.Services;

/// <summary>
/// Убирает секреты из журнала, буфера обмена и диагностического пакета.
/// </summary>
public static class SecretRedactor
{
    private static readonly Regex JsonSecret = new(
        "(\"(?:[\\w-]*(?:secret|token|api[_-]?key|oauth|password|passwd)[\\w-]*)\"\\s*:\\s*\")[^\"]*(\")",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex AssignmentSecret = new(
        @"(?i)(\b[\w-]*(?:secret|token|api[_-]?key|password|passwd|authorization)[\w-]*\b\s*[:=]\s*)(""[^""]*""|'[^']*'|[^\s,;]+)",
        RegexOptions.Compiled);

    private static readonly Regex Bearer = new(
        @"(?i)\bBearer\s+[A-Za-z0-9._\-+/=]+",
        RegexOptions.Compiled);

    private static readonly Regex OAuthToken = new(
        @"(?i)\bOAuth\s+[A-Za-z0-9._\-+/=]{16,}",
        RegexOptions.Compiled);

    private static readonly Regex YandexToken = new(
        @"\by0_[A-Za-z0-9_\-]{16,}\b",
        RegexOptions.Compiled);

    private static readonly Regex OpenAIKey = new(
        @"\bsk-[A-Za-z0-9_\-]{8,}\b",
        RegexOptions.Compiled);

    private static readonly Regex GoogleKey = new(
        @"\bAIza[0-9A-Za-z_\-]{20,}\b",
        RegexOptions.Compiled);

    public static string Redact(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value ?? string.Empty;
        }

        var text = JsonSecret.Replace(value, "$1***$2");
        text = AssignmentSecret.Replace(
            text,
            match => match.Groups[1].Value + "***");
        text = Bearer.Replace(text, "Bearer ***");
        text = OAuthToken.Replace(text, "OAuth ***");
        text = YandexToken.Replace(text, "y0_***");
        text = OpenAIKey.Replace(text, "sk-***");
        text = GoogleKey.Replace(text, "AIza***");
        return text;
    }
}

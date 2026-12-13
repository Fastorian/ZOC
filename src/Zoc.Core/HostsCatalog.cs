using System;
using System.Collections.Generic;
using System.Linq;

namespace Zoc.Core;

public sealed record HostsServiceSite(string Key, string Name, IReadOnlyList<string> Domains, string Note);

/// <summary>??????? ???????? ? ?????? ??? ???????????? ????? hosts.</summary>
public static class HostsCatalog
{
    public static readonly IReadOnlyList<HostsServiceSite> Services =
    [
        new("instagram", "Instagram", ["instagram.com", "www.instagram.com", "i.instagram.com", "api.instagram.com", "graph.instagram.com", "cdninstagram.com", "scontent.cdninstagram.com"], "Социальная сеть и CDN изображений."),
        new("gemini", "Gemini", ["gemini.google.com", "bard.google.com", "aistudio.google.com", "generativelanguage.googleapis.com", "makersuite.google.com"], "ИИ-сервис Google. Может требовать также обход DPI."),
        new("grok", "Grok / xAI", ["grok.com", "www.grok.com", "x.ai", "api.x.ai", "accounts.x.ai", "assets.x.ai"], "ИИ-сервис xAI."),
        new("qwen", "Qwen", ["chat.qwen.ai", "qwen.ai", "www.qwen.ai", "qwenlm.ai", "chat.qwenlm.ai"], "ИИ-сервис Qwen от Alibaba."),
        new("claude", "Claude / Claude Code", ["claude.ai", "api.anthropic.com", "console.anthropic.com", "anthropic.com", "www.anthropic.com", "docs.anthropic.com"], "Claude, Claude Code и API Anthropic."),
        new("spotify", "Spotify", ["spotify.com", "www.spotify.com", "open.spotify.com", "api.spotify.com", "accounts.spotify.com", "spclient.wg.spotify.com", "apresolve.spotify.com", "login5.spotify.com", "cdn.spotifycdn.com", "i.scdn.co"], "Музыкальный сервис и CDN обложек."),
        new("deezer", "Deezer", ["deezer.com", "www.deezer.com", "api.deezer.com", "accounts.deezer.com", "media.deezer.com", "cdns-images.dzcdn.net"], "Музыкальный сервис Deezer."),
        new("chatgpt", "ChatGPT / OpenAI", ["chatgpt.com", "chat.openai.com", "api.openai.com", "openai.com", "platform.openai.com", "auth.openai.com", "cdn.oaistatic.com"], "ChatGPT, API и сайт OpenAI."),
        new("twitter", "X (Twitter)", ["x.com", "www.x.com", "api.x.com", "twitter.com", "www.twitter.com", "api.twitter.com", "abs.twimg.com", "pbs.twimg.com", "video.twimg.com", "t.co"], "Социальная сеть X и её CDN."),
        new("facebook", "Facebook", ["facebook.com", "www.facebook.com", "m.facebook.com", "graph.facebook.com", "connect.facebook.net", "static.xx.fbcdn.net"], "Социальная сеть Facebook."),
        new("reddit", "Reddit", ["reddit.com", "www.reddit.com", "old.reddit.com", "api.reddit.com", "oauth.reddit.com", "i.redd.it", "preview.redd.it"], "Форум и новостной сервис Reddit."),
        new("twitch", "Twitch", ["twitch.tv", "www.twitch.tv", "api.twitch.tv", "gql.twitch.tv", "static-cdn.jtvnw.net", "usher.ttvnw.net"], "Стриминговый сервис Twitch."),
        new("notion", "Notion", ["notion.so", "www.notion.so", "api.notion.com", "notion.site", "notion.com", "www.notion.com"], "Заметки и рабочее пространство Notion."),
        new("perplexity", "Perplexity", ["perplexity.ai", "www.perplexity.ai", "api.perplexity.ai"], "ИИ-поисковик Perplexity."),
        new("huggingface", "Hugging Face", ["huggingface.co", "hf.co", "api-inference.huggingface.co", "cdn-lfs.huggingface.co", "cdn-lfs.hf.co"], "Платформа моделей и датасетов."),
        new("copilot", "GitHub / Copilot", ["github.com", "api.github.com", "githubcopilot.com", "api.githubcopilot.com", "copilot-proxy.githubusercontent.com", "objects.githubusercontent.com", "raw.githubusercontent.com"], "GitHub и GitHub Copilot."),
        new("cursor", "Cursor", ["cursor.com", "www.cursor.com", "api.cursor.com", "cursor.sh", "api2.cursor.sh", "repo42.cursor.sh"], "ИИ-редактор кода Cursor."),
        new("medium", "Medium", ["medium.com", "www.medium.com", "api.medium.com", "cdn-images-1.medium.com", "miro.medium.com"], "Блог-платформа Medium."),
        new("telegram", "Telegram Web", ["web.telegram.org", "telegram.org", "t.me", "api.telegram.org"], "Веб-версия Telegram и API."),
        new("netflix", "Netflix", ["netflix.com", "www.netflix.com", "api.netflix.com", "nflxvideo.net", "nflximg.net", "nflxext.com"], "Видеосервис Netflix."),
        new("pinterest", "Pinterest", ["pinterest.com", "www.pinterest.com", "api.pinterest.com", "i.pinimg.com"], "Визуальная соцсеть Pinterest."),
        new("linkedin", "LinkedIn", ["linkedin.com", "www.linkedin.com", "api.linkedin.com", "static.licdn.com", "media.licdn.com"], "Профессиональная сеть LinkedIn."),
        new("quora", "Quora", ["quora.com", "www.quora.com", "api.quora.com"], "Сервис вопросов и ответов."),
        new("tumblr", "Tumblr", ["tumblr.com", "www.tumblr.com", "api.tumblr.com", "assets.tumblr.com"], "Блог-платформа Tumblr."),
        new("disney", "Disney+", ["disneyplus.com", "www.disneyplus.com", "api.disneyplus.com", "disney.api.edge.bamgrid.com"], "Видеосервис Disney+."),
        new("max", "HBO Max", ["max.com", "www.max.com", "api.max.com", "hbomax.com"], "Видеосервис HBO Max."),
        new("hulu", "Hulu", ["hulu.com", "www.hulu.com", "api.hulu.com"], "Видеосервис Hulu."),
        new("primevideo", "Prime Video", ["primevideo.com", "www.primevideo.com", "api.primevideo.com"], "Видеосервис Amazon Prime Video."),
    ];

    public static HostsServiceSite? Find(string key) =>
        Services.FirstOrDefault(service => service.Key.Equals(key, StringComparison.OrdinalIgnoreCase));
}

using System;
using System.IO;

namespace Zoc.Core;

/// <summary>Пользовательская стратегия «игры + Discord + YouTube + Twitch».</summary>
public static class CustomStrategy
{
    public const string CustomStrategyName = "general (GAMES + DC YT Twitch)";
    public const string CustomStrategyFilename = CustomStrategyName + ".bat";
    public const string ManagedMarker = ":: Zapret GUI managed strategy v5";

    private const string TwitchListName = "list-twitch.txt";

    private static readonly string[] TwitchDomains =
    [
        "twitch.tv",
        "ttvnw.net",
        "jtvnw.net",
        "ext-twitch.tv",
        "twitchcdn.net",
    ];

    public static string Template => CustomStrategyText;

    private const string CustomStrategyText =
        """
        @echo off
        chcp 65001 > nul
        :: 65001 - UTF-8
        :: Zapret GUI: игры + Discord + YouTube + Twitch
        :: Zapret GUI managed strategy v5

        cd /d "%~dp0"
        call service.bat status_zapret
        call service.bat check_updates
        call service.bat load_game_filter
        call service.bat load_user_lists
        echo:

        set "BIN=%~dp0bin\"
        set "LISTS=%~dp0lists\"
        cd /d %BIN%

        start "zapret: %~n0" /min "%BIN%winws.exe" --wf-tcp=80,443,2053,2083,2087,2096,8443,%GameFilterTCP% --wf-udp=443,19294-19344,50000-50100,%GameFilterUDP% ^
        --filter-udp=443 --hostlist-domains="%LISTS%list-google.txt" --dpi-desync=fake --dpi-desync-repeats=11 --dpi-desync-fake-quic="%BIN%quic_initial_www_google_com.bin" --new ^
        --filter-udp=443 --hostlist-domains="%LISTS%list-twitch.txt" --dpi-desync=fake --dpi-desync-repeats=8 --dpi-desync-fake-quic="%BIN%quic_initial_www_google_com.bin" --new ^
        --filter-udp=443 --hostlist="%LISTS%list-general.txt" --hostlist="%LISTS%list-general-user.txt" --hostlist-exclude="%LISTS%list-exclude.txt" --hostlist-exclude="%LISTS%list-exclude-user.txt" --ipset-exclude="%LISTS%ipset-exclude.txt" --ipset-exclude="%LISTS%ipset-exclude-user.txt" --dpi-desync=fake --dpi-desync-repeats=11 --dpi-desync-fake-quic="%BIN%quic_initial_www_google_com.bin" --new ^
        --filter-udp=19294-19344,50000-50100 --filter-l7=discord,stun --dpi-desync=fake --dpi-desync-fake-discord="%BIN%ACTIVE_DISCORD_UDP.bin" --dpi-desync-fake-stun="%BIN%ACTIVE_DISCORD_UDP.bin" --dpi-desync-repeats=6 --new ^
        --filter-tcp=2053,2083,2087,2096,8443 --hostlist-domains=discord.media --dpi-desync=fake --dpi-desync-repeats=6 --dpi-desync-fooling=ts --dpi-desync-fake-tls="%BIN%tls_clienthello_www_google_com.bin" --dpi-desync-fake-tls-mod=none --new ^
        --filter-tcp=443 --hostlist-domains="%LISTS%list-twitch.txt" --dpi-desync=fake,multisplit --dpi-desync-split-seqovl=664 --dpi-desync-split-pos=1 --dpi-desync-fooling=ts --dpi-desync-repeats=8 --dpi-desync-split-seqovl-pattern="%BIN%tls_clienthello_www_sferum_ru.bin" --dpi-desync-fake-tls="%BIN%stun2.bin" --dpi-desync-fake-tls="%BIN%tls_clienthello_www_sferum_ru.bin" --dpi-desync-fake-http="%BIN%tls_clienthello_www_sferum_ru.bin" --new ^
        --filter-tcp=443 --hostlist-domains="%LISTS%list-google.txt" --ip-id=zero --dpi-desync=fake,multisplit --dpi-desync-split-seqovl=664 --dpi-desync-split-pos=1 --dpi-desync-fooling=ts --dpi-desync-repeats=8 --dpi-desync-split-seqovl-pattern="%BIN%tls_clienthello_www_sferum_ru.bin" --dpi-desync-fake-tls="%BIN%stun2.bin" --dpi-desync-fake-tls="%BIN%tls_clienthello_www_sferum_ru.bin" --new ^
        --filter-tcp=80,443 --hostlist="%LISTS%list-general.txt" --hostlist="%LISTS%list-general-user.txt" --hostlist-exclude="%LISTS%list-exclude.txt" --hostlist-exclude="%LISTS%list-exclude-user.txt" --ipset-exclude="%LISTS%ipset-exclude.txt" --ipset-exclude="%LISTS%ipset-exclude-user.txt" --dpi-desync=fake --dpi-desync-repeats=6 --dpi-desync-fooling=ts --dpi-desync-fake-tls="%BIN%stun.bin" --dpi-desync-fake-tls="%BIN%tls_clienthello_4pda_to.bin" --dpi-desync-fake-http="%BIN%tls_clienthello_www_sferum_ru.bin" --new ^
        --filter-tcp=%GameFilterTCP% --ipset="%LISTS%ipset-all.txt" --ipset-exclude="%LISTS%ipset-exclude.txt" --ipset-exclude="%LISTS%ipset-exclude-user.txt" --dpi-desync=fake --dpi-desync-repeats=6 --dpi-desync-any-protocol=1 --dpi-desync-cutoff=n3 --dpi-desync-fooling=ts --dpi-desync-fake-tls="%BIN%stun.bin" --dpi-desync-fake-tls="%BIN%tls_clienthello_4pda_to.bin" --dpi-desync-fake-http="%BIN%tls_clienthello_www_sferum_ru.bin" --dpi-desync-fake-unknown="%BIN%stun.bin" --dpi-desync-fake-unknown="%BIN%tls_clienthello_4pda_to.bin" --new ^
        --filter-udp=%GameFilterUDP% --ipset="%LISTS%ipset-all.txt" --ipset-exclude="%LISTS%ipset-exclude.txt" --ipset-exclude="%LISTS%ipset-exclude-user.txt" --dpi-desync=fake --dpi-desync-repeats=12 --dpi-desync-any-protocol=1 --dpi-desync-fake-unknown-udp="%BIN%ACTIVE_GAME_UDP.bin" --dpi-desync-cutoff=n2
        """;

    public static string? Ensure(string zapretRoot)
    {
        var v2 = File.Exists(Path.Combine(zapretRoot, "bin", "winws2.exe"))
                 && !File.Exists(Path.Combine(zapretRoot, "bin", "winws.exe"));
        var template = v2 ? BuildV2Template(zapretRoot) : CustomStrategyText;

        if (template is null)
        {
            // Для 2.0 не оставляем старую managed-стратегию с winws.exe:
            // иначе служба запустит winws2.exe с несовместимыми аргументами.
            RemoveManaged(zapretRoot);
            return null;
        }

        EnsureTwitchList(zapretRoot);

        var path = Path.Combine(zapretRoot, CustomStrategyFilename);
        if (File.Exists(path))
        {
            try
            {
                var current = TextFile.ReadSmart(path);
                if (!current.Contains(ManagedMarker, StringComparison.Ordinal)
                    && !current.Contains("Zapret GUI: игры", StringComparison.Ordinal))
                {
                    return path;
                }

                if (current == template)
                {
                    return path;
                }
            }
            catch (Exception)
            {
                return path;
            }
        }

        try
        {
            TextFile.WriteUtf8(path, template);
            return path;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? BuildV2Template(string zapretRoot)
    {
        foreach (var name in new[] { "general.bat", "general (ALT9).bat", "general (YouTube WS2).bat" })
        {
            var candidate = Path.Combine(zapretRoot, name);
            if (!File.Exists(candidate))
            {
                continue;
            }

            try
            {
                var text = TextFile.ReadSmart(candidate);
                if (text.Contains("winws2.exe", StringComparison.OrdinalIgnoreCase)
                    && text.Contains("--wf-tcp-out", StringComparison.OrdinalIgnoreCase))
                {
                    return ManagedMarker + Environment.NewLine + text;
                }
            }
            catch (Exception)
            {
                // Пробуем следующую стратегию.
            }
        }

        return null;
    }

    private static void RemoveManaged(string zapretRoot)
    {
        var path = Path.Combine(zapretRoot, CustomStrategyFilename);
        try
        {
            if (!File.Exists(path))
            {
                return;
            }

            var text = TextFile.ReadSmart(path);
            if (text.Contains(ManagedMarker, StringComparison.Ordinal)
                || text.Contains("Zapret GUI: игры", StringComparison.Ordinal))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
            // Файл занят — при следующем обновлении списка попробуем снова.
        }
    }

    private static void EnsureTwitchList(string zapretRoot)
    {
        var path = Path.Combine(zapretRoot, "lists", TwitchListName);
        if (File.Exists(path))
        {
            return;
        }

        try
        {
            TextFile.WriteUtf8(path, "# Zapret GUI: Twitch\n" + string.Join("\n", TwitchDomains) + "\n");
        }
        catch (Exception)
        {
            // Список не критичен.
        }
    }
}

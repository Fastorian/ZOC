using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Zoc.Core;

/// <summary>Снимки состояния: списки zapret, Game Filter, стратегии, hosts, настройки.</summary>
public static class SnapshotService
{
    public static string SnapshotDir => Path.Combine(AppPaths.DataDir, "snapshots");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Create(string zapretRoot, string label, out IReadOnlyList<string> failures)
    {
        Directory.CreateDirectory(SnapshotDir);
        var safeLabel = SafeLabel(label);
        var folder = Path.Combine(
            SnapshotDir,
            $"{DateTime.Now:yyyyMMdd-HHmmss}__{safeLabel}");

        var index = 1;
        while (Directory.Exists(folder))
        {
            folder = Path.Combine(
                SnapshotDir,
                $"{DateTime.Now:yyyyMMdd-HHmmss}__{safeLabel}-{index++}");
        }

        Directory.CreateDirectory(folder);
        var copied = new List<string>();
        var failed = new List<string>();

        try
        {
            var zapret = new ZapretService(zapretRoot);
            if (zapret.IsValid)
            {
                var listsTarget = Path.Combine(folder, "zapret-lists");
                Directory.CreateDirectory(listsTarget);
                foreach (var file in Directory.EnumerateFiles(zapret.ListsDir, "*.txt"))
                {
                    try
                    {
                        File.Copy(file, Path.Combine(listsTarget, Path.GetFileName(file)), overwrite: true);
                        copied.Add("lists/" + Path.GetFileName(file));
                    }
                    catch (Exception ex)
                    {
                        failed.Add("lists/" + Path.GetFileName(file) + ": " + ex.Message);
                    }
                }

                var gameFilter = Path.Combine(zapret.UtilsDir, "game_filter.enabled");
                if (File.Exists(gameFilter))
                {
                    try
                    {
                        File.Copy(gameFilter, Path.Combine(folder, "game_filter.enabled"), overwrite: true);
                        copied.Add("game_filter.enabled");
                    }
                    catch (Exception ex)
                    {
                        failed.Add("game_filter: " + ex.Message);
                    }
                }

                var strategiesTarget = Path.Combine(folder, "strategies");
                Directory.CreateDirectory(strategiesTarget);
                foreach (var file in Directory.EnumerateFiles(zapret.Root, "*.bat"))
                {
                    if (Path.GetFileName(file).Equals("service.bat", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    try
                    {
                        File.Copy(file, Path.Combine(strategiesTarget, Path.GetFileName(file)), overwrite: true);
                        copied.Add("strategies/" + Path.GetFileName(file));
                    }
                    catch (Exception ex)
                    {
                        failed.Add("strategies/" + Path.GetFileName(file) + ": " + ex.Message);
                    }
                }
            }
            else
            {
                failed.Add("папка zapret не настроена");
            }
        }
        catch (Exception ex)
        {
            failed.Add(ex.Message);
        }

        // hosts и настройки копируем даже если списки zapret прочитать не удалось.
        TryCopy(HostsService.HostsPath, Path.Combine(folder, "hosts"), "hosts", copied, failed);
        TryCopy(AppPaths.SettingsFile, Path.Combine(folder, "settings.json"), "settings.json", copied, failed);

        var meta = new SnapshotMeta
        {
            Label = string.IsNullOrWhiteSpace(label) ? "Снимок" : label,
            Created = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss"),
            ZapretDir = zapretRoot,
            Copied = copied,
            Failed = failed,
        };

        try
        {
            File.WriteAllText(
                Path.Combine(folder, "snapshot.json"),
                JsonSerializer.Serialize(meta, JsonOptions),
                new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            failed.Add("snapshot.json: " + ex.Message);
        }

        failures = failed;
        return folder;
    }

    private static void TryCopy(
        string source,
        string target,
        string label,
        List<string> copied,
        List<string> failed)
    {
        if (!File.Exists(source))
        {
            return;
        }

        try
        {
            File.Copy(source, target, overwrite: true);
            copied.Add(label);
        }
        catch (Exception ex)
        {
            failed.Add(label + ": " + ex.Message);
        }
    }

    private static string SafeLabel(string label)
    {
        var cleaned = new string((label ?? string.Empty)
            .Trim()
            .Select(character => char.IsLetterOrDigit(character) || character is ' ' or '-' or '_' or '.'
                ? character
                : '_')
            .ToArray());

        cleaned = cleaned.Trim();
        if (cleaned.Length == 0)
        {
            cleaned = "snapshot";
        }

        return cleaned.Length > 48 ? cleaned[..48] : cleaned;
    }

    private sealed class SnapshotMeta
    {
        public string Label { get; set; } = string.Empty;
        public string Created { get; set; } = string.Empty;
        public string ZapretDir { get; set; } = string.Empty;
        public List<string> Copied { get; set; } = new();
        public List<string> Failed { get; set; } = new();
    }
}

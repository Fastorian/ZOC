using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Zoc.Core;

namespace Zoc.App.Services;

/// <summary>
/// Временная игровая сессия: бэкап списков/Game Filter/IPSet и службы,
/// применение адресов игры и полный откат после её закрытия.
/// </summary>
public sealed class GameSessionService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
    };

    private readonly AppSettings _settings;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private SessionState? _state;

    public GameSessionService(AppSettings settings)
    {
        _settings = settings;
    }

    public bool IsActive { get; private set; }
    public string ActiveGameName { get; private set; } = string.Empty;

    public static string CurrentDir => Path.Combine(AppPaths.DataDir, "game-session", "current");
    private static string StateFile => Path.Combine(CurrentDir, "session.json");
    private static string BackupsDir => Path.Combine(AppPaths.DataDir, "backups");

    public async Task<string> BeginAsync(
        GameEntry game,
        IReadOnlyList<string> hosts,
        IReadOnlyList<string> excludeDomains,
        string mode,
        string strategy,
        CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (IsActive)
            {
                throw new ZapretException(
                    $"Уже активна игровая сессия «{ActiveGameName}». Дождитесь закрытия игры или нажмите «Остановить обход».");
            }

            if (File.Exists(StateFile))
            {
                // Незавершённая прошлая сессия: сначала аккуратно откатываем её.
                await RestoreCoreAsync(silent: true).ConfigureAwait(false);
            }

            var zapret = new ZapretService(_settings.ZapretDir);
            if (!zapret.IsValid)
            {
                throw new ZapretException("Папка zapret не настроена.");
            }

            Directory.CreateDirectory(CurrentDir);
            var status = await zapret.GetStatusAsync(cancellationToken).ConfigureAwait(false);

            var state = new SessionState
            {
                GameName = game.Name,
                GamePath = game.InstallPath,
                StartedUtc = DateTime.UtcNow,
                ServiceInstalled = status.Service.Installed,
                ServiceRunning = status.Service.Running,
                WinwsRunning = status.WinwsPids.Count > 0,
            };

            state.GeneralExisted = BackupFile(
                Path.Combine(zapret.Root, "lists", "list-general-user.txt"), "general.txt");
            state.ExcludeExisted = BackupFile(
                Path.Combine(zapret.Root, "lists", "list-exclude-user.txt"), "exclude.txt");
            state.FilterExisted = BackupFile(
                Path.Combine(zapret.Root, "utils", "game_filter.enabled"), "game_filter.enabled");
            state.IpsetExisted = BackupFile(
                Path.Combine(zapret.Root, "lists", "ipset-all.txt"), "ipset-all.txt");
            state.IpsetBackupExisted = BackupFile(
                Path.Combine(zapret.Root, "lists", "ipset-all.txt.backup"), "ipset-all.txt.backup");

            _state = state;
            WriteState(state);

            try
            {
                ApplyLists(zapret.Root, hosts, excludeDomains, mode);
                ApplyGameFilter(zapret.Root);
                Features.SetIpsetMode(zapret.Root, "any");

                if (state.ServiceInstalled)
                {
                    await zapret.StopServiceAsync(ignoreErrors: true, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }

                await zapret.StandaloneStartAsync(strategy, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch
            {
                await RestoreCoreAsync(silent: true).ConfigureAwait(false);
                throw;
            }

            IsActive = true;
            ActiveGameName = game.Name;

            var addressText = hosts.Count > 0
                ? $"добавлено адресов: {hosts.Count} ({mode})"
                : "адресов для этой игры в таблице нет";
            return $"Игровая сессия «{game.Name}»: бэкап создан, Game Filter TCP+UDP и IPSet включены, {addressText}.";
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string> RestoreAsync(bool silent = false)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            return await RestoreCoreAsync(silent).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<string?> RecoverAsync(bool silent = false)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsActive || !File.Exists(StateFile))
            {
                return null;
            }

            var name = ReadState()?.GameName ?? "игра";
            var message = await RestoreCoreAsync(silent).ConfigureAwait(false);
            return silent ? message : $"Незавершённая игровая сессия «{name}»: " + message;
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<string> RestoreCoreAsync(bool silent)
    {
        var state = _state ?? ReadState();
        if (state is null)
        {
            _state = null;
            IsActive = false;
            ActiveGameName = string.Empty;
            return "Активной игровой сессии нет.";
        }

        var zapret = new ZapretService(_settings.ZapretDir);
        var errors = new List<string>();
        var notes = new List<string>();

        try
        {
            if (zapret.IsValid)
            {
                try
                {
                    await zapret.StopServiceAsync(ignoreErrors: true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    errors.Add("остановка службы: " + ex.Message);
                }

                try
                {
                    await zapret.StopWinwsAsync().ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    errors.Add("остановка winws: " + ex.Message);
                }

                if (!RestoreFile(Path.Combine(zapret.Root, "lists", "list-general-user.txt"), "general.txt", state.GeneralExisted))
                {
                    errors.Add("list-general-user.txt");
                }

                if (!RestoreFile(Path.Combine(zapret.Root, "lists", "list-exclude-user.txt"), "exclude.txt", state.ExcludeExisted))
                {
                    errors.Add("list-exclude-user.txt");
                }

                if (!RestoreFile(Path.Combine(zapret.Root, "utils", "game_filter.enabled"), "game_filter.enabled", state.FilterExisted))
                {
                    errors.Add("game_filter.enabled");
                }

                if (!RestoreFile(Path.Combine(zapret.Root, "lists", "ipset-all.txt"), "ipset-all.txt", state.IpsetExisted))
                {
                    errors.Add("ipset-all.txt");
                }

                if (!RestoreFile(
                        Path.Combine(zapret.Root, "lists", "ipset-all.txt.backup"),
                        "ipset-all.txt.backup",
                        state.IpsetBackupExisted))
                {
                    errors.Add("ipset-all.txt.backup");
                }

                if (state.ServiceInstalled && state.ServiceRunning)
                {
                    try
                    {
                        await zapret.StartServiceAsync().ConfigureAwait(false);
                        var after = await zapret.GetStatusAsync().ConfigureAwait(false);
                        if (!after.Service.Running)
                        {
                            errors.Add("служба zapret не вернулась в рабочее состояние");
                        }
                    }
                    catch (Exception ex)
                    {
                        errors.Add("запуск прежней службы: " + ex.Message);
                    }
                }

                if (state.WinwsRunning && !state.ServiceInstalled)
                {
                    notes.Add("прежний отдельный winws был остановлен и не восстановлен");
                }
            }
            else
            {
                errors.Add("папка zapret не найдена");
            }
        }
        finally
        {
            if (errors.Count == 0)
            {
                ArchiveSession();
            }

            _state = null;
            IsActive = false;
            ActiveGameName = string.Empty;
        }

        var summary = errors.Count == 0
            ? "настройки zapret восстановлены."
            : "настройки восстановлены с замечаниями: " + string.Join("; ", errors);
        return notes.Count == 0 ? summary : summary + " " + string.Join("; ", notes) + ".";
    }

    private static void ApplyLists(
        string root,
        IReadOnlyList<string> hosts,
        IReadOnlyList<string> excludeDomains,
        string mode)
    {
        if (hosts.Count == 0 && excludeDomains.Count == 0)
        {
            return;
        }

        var general = AddressService.Remove(
            AddressService.ReadList(root, "list-general-user.txt"), hosts).Text;
        var exclude = AddressService.Remove(
            AddressService.ReadList(root, "list-exclude-user.txt"), hosts).Text;

        if (mode == "исключение")
        {
            var allExcluded = hosts.Concat(excludeDomains).ToList();
            general = AddressService.Remove(general, allExcluded).Text;
            var (excludeText, _) = AddressService.Merge(exclude, allExcluded);
            AddressService.WriteList(root, "list-exclude-user.txt", excludeText);
            AddressService.WriteList(root, "list-general-user.txt", general);
        }
        else
        {
            var (generalText, _) = AddressService.Merge(general, hosts);
            AddressService.WriteList(root, "list-general-user.txt", generalText);
            AddressService.WriteList(root, "list-exclude-user.txt", exclude);
        }
    }

    private static void ApplyGameFilter(string root)
    {
        var current = GameFilterFile.Read(root);
        GameFilterFile.Save(root, new GameFilter
        {
            Mode = "all",
            Tcp = current.Tcp,
            Udp = current.Udp,
        });
    }

    private static bool BackupFile(string source, string name)
    {
        if (!File.Exists(source))
        {
            return false;
        }

        Directory.CreateDirectory(CurrentDir);
        File.Copy(source, Path.Combine(CurrentDir, name), overwrite: true);
        return true;
    }

    private static bool RestoreFile(string destination, string name, bool existed)
    {
        var source = Path.Combine(CurrentDir, name);
        try
        {
            if (existed)
            {
                if (!File.Exists(source))
                {
                    return false;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination) ?? CurrentDir);
                File.Copy(source, destination, overwrite: true);
                if (!FilesEqual(source, destination))
                {
                    File.Copy(source, destination, overwrite: true);
                    if (!FilesEqual(source, destination))
                    {
                        return false;
                    }
                }
            }
            else if (File.Exists(destination))
            {
                File.Delete(destination);
                if (File.Exists(destination))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool FilesEqual(string left, string right)
    {
        try
        {
            var a = new FileInfo(left);
            var b = new FileInfo(right);
            if (!b.Exists || a.Length != b.Length)
            {
                return false;
            }

            return File.ReadAllBytes(left).AsSpan()
                .SequenceEqual(File.ReadAllBytes(right));
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void ArchiveSession()
    {
        try
        {
            if (!Directory.Exists(CurrentDir))
            {
                return;
            }

            Directory.CreateDirectory(BackupsDir);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var target = Path.Combine(BackupsDir, "game-session-" + stamp);
            if (Directory.Exists(target))
            {
                target += "-" + DateTime.Now.ToString("fff");
            }

            Directory.Move(CurrentDir, target);
        }
        catch (Exception)
        {
            try
            {
                Directory.Delete(CurrentDir, recursive: true);
            }
            catch (Exception)
            {
                // Оставим каталог: при следующем запуске он будет обработан.
            }
        }
    }

    private static void WriteState(SessionState state)
    {
        Directory.CreateDirectory(CurrentDir);
        File.WriteAllText(
            StateFile,
            JsonSerializer.Serialize(state, JsonOptions),
            new System.Text.UTF8Encoding(false));
    }

    private static SessionState? ReadState()
    {
        try
        {
            return File.Exists(StateFile)
                ? JsonSerializer.Deserialize<SessionState>(File.ReadAllText(StateFile))
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private sealed class SessionState
    {
        public string GameName { get; set; } = string.Empty;
        public string GamePath { get; set; } = string.Empty;
        public DateTime StartedUtc { get; set; }
        public bool ServiceInstalled { get; set; }
        public bool ServiceRunning { get; set; }
        public bool WinwsRunning { get; set; }
        public bool GeneralExisted { get; set; }
        public bool ExcludeExisted { get; set; }
        public bool FilterExisted { get; set; }
        public bool IpsetExisted { get; set; }
        public bool IpsetBackupExisted { get; set; }
    }
}

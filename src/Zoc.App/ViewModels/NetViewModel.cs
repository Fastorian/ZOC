using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using Zoc.App.Services;
using Zoc.Core;

namespace Zoc.App.ViewModels;

public sealed class NetViewModel : ObservableObject
{
    private readonly Journal _journal;
    private bool _busy;
    private string _adapterName = "поиск адаптера…";
    private bool _ipv6Enabled;
    private bool _ipv6Known;

    public NetViewModel(Journal journal)
    {
        _journal = journal;

        FullResetCommand = new AsyncRelayCommand(FullResetAsync, onError: ReportError);
        PartialResetCommand = new AsyncRelayCommand(PartialResetAsync, onError: ReportError);
        DnsResetCommand = new AsyncRelayCommand(DnsResetAsync, onError: ReportError);
        BackupCommand = new AsyncRelayCommand(BackupAsync, onError: ReportError);
        RestoreCommand = new AsyncRelayCommand(RestoreAsync, onError: ReportError);
        ToggleIpv6Command = new AsyncRelayCommand(ToggleIpv6Async, onError: ReportError);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync, onError: ReportError);
    }

    public string AdapterName
    {
        get => _adapterName;
        private set => Set(ref _adapterName, value);
    }

    public bool Ipv6Enabled
    {
        get => _ipv6Enabled;
        private set
        {
            if (Set(ref _ipv6Enabled, value))
            {
                OnPropertyChanged(nameof(Ipv6Text));
                OnPropertyChanged(nameof(Ipv6ButtonText));
            }
        }
    }

    public string Ipv6Text => !_ipv6Known ? "—" : Ipv6Enabled ? "включён" : "отключён";
    public string Ipv6ButtonText => !_ipv6Known ? "Определить" : Ipv6Enabled ? "Отключить IPv6" : "Включить IPv6";

    public ICommand FullResetCommand { get; }
    public ICommand PartialResetCommand { get; }
    public ICommand DnsResetCommand { get; }
    public ICommand BackupCommand { get; }
    public ICommand RestoreCommand { get; }
    public ICommand ToggleIpv6Command { get; }
    public ICommand RefreshCommand { get; }

    public async Task RefreshAsync()
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        try
        {
            var adapter = await NetService.ActiveAdapterAsync();
            AdapterName = adapter.Length > 0 ? adapter : "не найден";
            _ipv6Known = adapter.Length > 0;
            if (_ipv6Known)
            {
                Ipv6Enabled = await NetService.Ipv6EnabledAsync(adapter);
            }
            else
            {
                OnPropertyChanged(nameof(Ipv6Text));
                OnPropertyChanged(nameof(Ipv6ButtonText));
            }
        }
        finally
        {
            _busy = false;
        }
    }

    private async Task FullResetAsync()
    {
        if (!RequireAdmin("сброса сети"))
        {
            return;
        }

        var answer = MessageBox.Show(
            "Полный сброс сети: Winsock, TCP/IP, IPv4 и IPv6.\n\n"
            + "Интернет временно пропадёт, может потребоваться перезагрузка.\n"
            + "Перед сбросом будет сохранена резервная копия конфигурации.\n\nПродолжить?",
            "Полный сброс сети",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunWithBackupAsync("Полный сброс сети…", NetService.FullReset);
    }

    private async Task PartialResetAsync()
    {
        if (!RequireAdmin("сброса сети"))
        {
            return;
        }

        var answer = MessageBox.Show(
            "Частичный сброс: обновление DHCP, очистка DNS/ARP/NetBIOS.\n\nПродолжить?",
            "Частичный сброс сети",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        await RunWithBackupAsync("Частичный сброс сети…", NetService.PartialReset);
    }

    private async Task DnsResetAsync()
    {
        if (!RequireAdmin("сброса DNS"))
        {
            return;
        }

        await RunWithBackupAsync("Сброс DNS-кэша…", NetService.DnsReset);
    }

    private async Task RunWithBackupAsync(string title, System.Collections.Generic.IReadOnlyList<NetCommand> commands)
    {
        if (_busy)
        {
            return;
        }

        _busy = true;
        _journal.Accent(title);

        try
        {
            try
            {
                var backup = await NetService.BackupAsync();
                _journal.Muted("Резервная копия сети: " + backup);
            }
            catch (Exception ex)
            {
                _journal.Warn("Не удалось сохранить конфигурацию сети: " + ex.Message);
            }

            var warnings = await NetService.RunAsync(
                commands,
                (line, kind) =>
                {
                    switch (kind)
                    {
                        case "ok":
                            _journal.Ok(line);
                            break;
                        case "warn":
                            _journal.Warn(line);
                            break;
                        case "muted":
                            _journal.Muted(line);
                            break;
                        default:
                            _journal.Info(line);
                            break;
                    }
                });

            if (warnings.Count == 0)
            {
                _journal.Ok("Готово. Если интернет не вернулся — перезагрузите компьютер.");
            }
            else
            {
                _journal.Warn("Операция завершена с предупреждениями. Рекомендуется перезагрузка.");
            }
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "Сеть", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _busy = false;
            await RefreshAsync();
        }
    }

    private async Task BackupAsync()
    {
        try
        {
            var path = await NetService.BackupAsync();
            _journal.Ok("Конфигурация сети сохранена: " + path);
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "Сеть", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task RestoreAsync()
    {
        if (!RequireAdmin("восстановления сети"))
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = "Восстановить конфигурацию сети",
            Filter = "Снимок netsh (*.txt)|*.txt|Все файлы (*.*)|*.*",
            InitialDirectory = Path.Combine(AppPaths.DataDir, "network-backups"),
        };

        if (dialog.ShowDialog() != true)
        {
            return;
        }

        var answer = MessageBox.Show(
            $"Применить конфигурацию сети из файла?\n\n{dialog.FileName}",
            "Восстановление сети",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }

        _journal.Accent("Восстанавливаю конфигурацию сети…");
        try
        {
            await NetService.RestoreAsync(dialog.FileName, (line, kind) =>
            {
                if (kind == "ok")
                {
                    _journal.Ok(line);
                }
                else if (kind == "warn")
                {
                    _journal.Warn(line);
                }
                else
                {
                    _journal.Muted(line);
                }
            });

            _journal.Ok("Конфигурация сети восстановлена.");
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
        }
    }

    private async Task ToggleIpv6Async()
    {
        if (!RequireAdmin("изменения IPv6"))
        {
            return;
        }

        var adapter = await NetService.ActiveAdapterAsync();
        if (string.IsNullOrWhiteSpace(adapter))
        {
            _journal.Warn("Активный сетевой адаптер не найден.");
            return;
        }

        _journal.Accent("Меняю состояние IPv6…");
        try
        {
            var message = await NetService.SetIpv6Async(adapter, !Ipv6Enabled);
            _journal.Ok(message);
        }
        catch (Exception ex)
        {
            _journal.Error(ex.Message);
            MessageBox.Show(ex.Message, "IPv6", MessageBoxButton.OK, MessageBoxImage.Error);
        }

        await RefreshAsync();
    }

    private bool RequireAdmin(string action)
    {
        if (WindowsNative.IsAdmin())
        {
            return true;
        }

        _journal.Warn($"Для {action} нужны права администратора.");
        MessageBox.Show(
            $"Для {action} нужны права администратора.\nЗапустите ZOC от имени администратора.",
            "Сеть",
            MessageBoxButton.OK,
            MessageBoxImage.Warning);
        return false;
    }

    private void ReportError(Exception ex) => _journal.Error(ex.Message);
}

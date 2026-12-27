using System;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using Zoc.App.Services;
using Zoc.App.ViewModels;

namespace Zoc.App;

public sealed record ProcessDetailRow(string Label, string Value, bool IsHeader = false);

public partial class ProcessDetailsWindow : Window
{
    private readonly NetworkProcessRow _row;

    public ProcessDetailsWindow(NetworkProcessRow row)
    {
        _row = row;

        InitializeComponent();
        WindowAnimations.Enable(this);
        DataContext = this;

        TitleText.Text = string.IsNullOrWhiteSpace(row.Name) ? "Процесс" : row.Name;
        SubtitleText.Text = string.IsNullOrWhiteSpace(row.Path)
            ? $"PID {row.Pid}"
            : $"PID {row.Pid} · {row.Path}";
        SubtitleText.ToolTip = row.Path;

        LoadDetails();
    }

    public NetworkProcessRow Row => _row;
    public ObservableCollection<ProcessDetailRow> Details { get; } = new();

    private void LoadDetails()
    {
        Details.Clear();

        var version = TryGetVersion();
        var commandLine = ProcessDetailsService.GetCommandLine(_row.Pid);
        var owner = ProcessDetailsService.GetOwner(_row.Pid);

        Process? process = null;
        try
        {
            process = Process.GetProcessById(_row.Pid);
        }
        catch (Exception)
        {
            // Процесс уже завершился.
        }

        try
        {
            AddHeader("ПРОЦЕСС");
            Add("Имя", _row.Name);
            Add("PID", _row.Pid.ToString());
            Add("Пользователь", owner);
            if (process is not null)
            {
                Add("Сессия", process.SessionId.ToString());
            }

            Add("Запущен", Try(() => process!.StartTime.ToString("dd.MM.yyyy HH:mm:ss")));
            Add("Приоритет", GetPriority(process));

            AddHeader("ФАЙЛ");
            Add("Путь", string.IsNullOrWhiteSpace(_row.Path) ? "недоступен" : _row.Path);
            Add("Компания", version?.CompanyName);
            Add("Описание", version?.FileDescription);
            Add("Версия", version?.FileVersion ?? version?.ProductVersion);
            Add("Продукт", version?.ProductName);
            Add("Командная строка", commandLine ?? "недоступна");

            AddHeader("РЕСУРСЫ");
            AddBytes("Рабочий набор", () => process!.WorkingSet64);
            AddBytes("Частная память", () => process!.PrivateMemorySize64);
            Add("Время ЦП", Try(() => ProcessDetailsService.FormatCpuTime(process!.TotalProcessorTime)));
            Add("Потоки", Try(() => process!.Threads.Count.ToString()));
            Add("Дескрипторы", Try(() => process!.HandleCount.ToString()));

            AddHeader("СЕТЬ · ТЕКУЩИЙ ЗАПУСК ZOC");
            Add("Загрузка", _row.DownText);
            Add("Отдача", _row.UpText);
            Add("Пик загрузки", _row.PeakDownText);
            Add("Пик отдачи", _row.PeakUpText);
        }
        finally
        {
            process?.Dispose();
        }

        StatusText.Text = process is null
            ? "Процесс уже завершён — часть данных недоступна."
            : "Снимок на " + DateTime.Now.ToString("HH:mm:ss");
    }

    private void AddHeader(string text) =>
        Details.Add(new ProcessDetailRow(text, string.Empty, IsHeader: true));

    private void Add(string label, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        Details.Add(new ProcessDetailRow(label, value.Trim()));
    }

    private void AddBytes(string label, Func<long> getter)
    {
        try
        {
            Add(label, ProcessDetailsService.FormatBytes(getter()));
        }
        catch (Exception)
        {
            // Значение может быть недоступно.
        }
    }

    private static string? Try(Func<string> getter)
    {
        try
        {
            return getter();
        }
        catch (Exception)
        {
            return null;
        }
    }

    private static string? GetPriority(Process? process)
    {
        if (process is null)
        {
            return null;
        }

        try
        {
            return process.PriorityClass switch
            {
                ProcessPriorityClass.Idle => "Очень низкий",
                ProcessPriorityClass.BelowNormal => "Ниже обычного",
                ProcessPriorityClass.Normal => "Обычный",
                ProcessPriorityClass.AboveNormal => "Выше обычного",
                ProcessPriorityClass.High => "Высокий",
                ProcessPriorityClass.RealTime => "Реального времени",
                _ => null,
            };
        }
        catch (Exception)
        {
            return null;
        }
    }

    private FileVersionInfo? TryGetVersion()
    {
        try
        {
            return !string.IsNullOrWhiteSpace(_row.Path) && File.Exists(_row.Path)
                ? FileVersionInfo.GetVersionInfo(_row.Path)
                : null;
        }
        catch (Exception)
        {
            return null;
        }
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => LoadDetails();

    private void CopyAll_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = new StringBuilder();
            text.AppendLine($"{TitleText.Text} (PID {_row.Pid})");
            foreach (var item in Details)
            {
                if (item.IsHeader)
                {
                    text.AppendLine();
                    text.AppendLine("== " + item.Label + " ==");
                }
                else
                {
                    text.AppendLine($"{item.Label}: {item.Value}");
                }
            }

            Clipboard.SetText(text.ToString());
            StatusText.Text = "Скопировано в буфер обмена.";
        }
        catch (Exception ex)
        {
            StatusText.Text = "Не удалось скопировать: " + ex.Message;
        }
    }

    private void FileProperties_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_row.Path) || !File.Exists(_row.Path))
        {
            StatusText.Text = "Файл процесса недоступен.";
            return;
        }

        try
        {
            var handle = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            if (!SHObjectProperties(handle, 2, _row.Path, null))
            {
                StatusText.Text = "Не удалось открыть свойства файла.";
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = ex.Message;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (Exception)
        {
            // Перетаскивание недоступно.
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SHObjectProperties(
        IntPtr hwnd,
        uint objectType,
        string objectName,
        string? propertyPageName);
}

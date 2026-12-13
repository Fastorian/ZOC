using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Zoc.Core;

namespace Zoc.App.Services;

public enum LogLevel
{
    Info,
    Ok,
    Warn,
    Error,
    Accent,
    Muted,
}

public sealed class JournalEntry
{
    public JournalEntry(DateTime time, LogLevel level, string message)
    {
        Time = time;
        Level = level;
        Message = message;
    }

    public DateTime Time { get; }
    public LogLevel Level { get; }
    public string Message { get; }
    public string TimeText => Time.ToString("HH:mm:ss");
}

/// <summary>Журнал: то, что видно внизу окна, плюс запись в data\logs\app.log.</summary>
public sealed class Journal
{
    private readonly object _gate = new();
    private readonly BlockingCollection<JournalEntry> _writeQueue =
        new(new ConcurrentQueue<JournalEntry>());
    private readonly ConcurrentQueue<JournalEntry> _pendingUi = new();
    private int _uiFlushScheduled;

    public Journal()
    {
        _ = Task.Run(WriteLoop);
    }

    public ObservableCollection<JournalEntry> Entries { get; } = new();

    public void Add(LogLevel level, string message) => Add(new JournalEntry(DateTime.Now, level, message));

    public void AddByKind(string message, string kind)
    {
        Add(kind switch
        {
            "ok" => LogLevel.Ok,
            "warn" => LogLevel.Warn,
            "error" => LogLevel.Error,
            "muted" => LogLevel.Muted,
            "accent" => LogLevel.Accent,
            _ => LogLevel.Info,
        }, message);
    }

    public void Info(string message) => Add(LogLevel.Info, message);
    public void Ok(string message) => Add(LogLevel.Ok, message);
    public void Warn(string message) => Add(LogLevel.Warn, message);
    public void Error(string message) => Add(LogLevel.Error, message);
    public void Accent(string message) => Add(LogLevel.Accent, message);
    public void Muted(string message) => Add(LogLevel.Muted, message);

    public void Add(JournalEntry entry)
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher && !dispatcher.CheckAccess())
        {
            _pendingUi.Enqueue(entry);
            if (Interlocked.Exchange(ref _uiFlushScheduled, 1) == 0)
            {
                dispatcher.BeginInvoke(
                    DispatcherPriority.Background,
                    new Action(FlushPendingUi));
            }

            return;
        }

        AddCore(entry);
    }

    private void FlushPendingUi()
    {
        Interlocked.Exchange(ref _uiFlushScheduled, 0);
        var batch = new List<JournalEntry>(64);
        while (batch.Count < 250 && _pendingUi.TryDequeue(out var entry))
        {
            batch.Add(entry);
        }

        foreach (var entry in batch)
        {
            AddCore(entry);
        }

        if (!_pendingUi.IsEmpty
            && Interlocked.Exchange(ref _uiFlushScheduled, 1) == 0
            && Application.Current?.Dispatcher is { } dispatcher)
        {
            dispatcher.BeginInvoke(
                DispatcherPriority.Background,
                new Action(FlushPendingUi));
        }
    }

    private void AddCore(JournalEntry entry)
    {
        var lines = entry.Message.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        foreach (var line in lines)
        {
            Entries.Add(new JournalEntry(entry.Time, entry.Level, line));
        }

        // Держим не больше 3000 строк, но чистим пачкой (раз в ~100 строк),
        // чтобы не сдвигать всю коллекцию на каждой новой записи.
        const int maxEntries = 3000;
        const int trimChunk = 100;
        if (Entries.Count > maxEntries + trimChunk)
        {
            var overflow = Entries.Count - maxEntries;
            for (var i = 0; i < overflow; i++)
            {
                Entries.RemoveAt(0);
            }
        }

        EnqueueWrite(entry);
    }

    private void EnqueueWrite(JournalEntry entry)
    {
        try
        {
            _writeQueue.Add(entry);
        }
        catch (InvalidOperationException)
        {
            // Очередь закрыта при завершении приложения.
        }
    }

    private void WriteLoop()
    {
        var pending = new StringBuilder();
        var encoding = new UTF8Encoding(false);
        foreach (var entry in _writeQueue.GetConsumingEnumerable())
        {
            AppendEntry(pending, entry);
            while (_writeQueue.TryTake(out var queued))
            {
                AppendEntry(pending, queued);
            }

            try
            {
                lock (_gate)
                {
                    Directory.CreateDirectory(AppPaths.LogsDir);
                    try
                    {
                        var log = new FileInfo(AppPaths.AppLogFile);
                        if (log.Exists && log.Length > 5 * 1024 * 1024)
                        {
                            File.Move(
                                AppPaths.AppLogFile,
                                AppPaths.AppLogFile + ".1",
                                overwrite: true);
                        }
                    }
                    catch (Exception)
                    {
                        // Log rotation is best-effort.
                    }

                    File.AppendAllText(AppPaths.AppLogFile, pending.ToString(), encoding);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Logging must never break the application.
            }
            finally
            {
                pending.Clear();
            }
        }
    }

    private static void AppendEntry(StringBuilder builder, JournalEntry entry)
    {
        var level = entry.Level switch
        {
            LogLevel.Ok => "OK",
            LogLevel.Warn => "WARNING",
            LogLevel.Error => "ERROR",
            LogLevel.Accent => "ACTION",
            LogLevel.Muted => "DEBUG",
            _ => "INFO",
        };

        builder.Append(entry.Time.ToString("yyyy-MM-dd HH:mm:ss,fff"))
            .Append(' ')
            .Append(level.PadRight(7))
            .Append(" zoc: ")
            .Append(SecretRedactor.Redact(entry.Message))
            .Append(Environment.NewLine);
    }

    private void WriteToFile(JournalEntry entry)
    {
        try
        {
            var level = entry.Level switch
            {
                LogLevel.Ok => "OK",
                LogLevel.Warn => "WARNING",
                LogLevel.Error => "ERROR",
                LogLevel.Accent => "ACTION",
                LogLevel.Muted => "DEBUG",
                _ => "INFO",
            };

            lock (_gate)
            {
                Directory.CreateDirectory(AppPaths.LogsDir);
                try
                {
                    var log = new FileInfo(AppPaths.AppLogFile);
                    if (log.Exists && log.Length > 5 * 1024 * 1024)
                    {
                        File.Move(
                            AppPaths.AppLogFile,
                            AppPaths.AppLogFile + ".1",
                            overwrite: true);
                    }
                }
                catch (Exception)
                {
                    // Ротация не должна блокировать запись.
                }

                File.AppendAllText(
                    AppPaths.AppLogFile,
                    $"{entry.Time:yyyy-MM-dd HH:mm:ss,fff} {level,-7} zoc: {SecretRedactor.Redact(entry.Message)}{Environment.NewLine}",
                    new UTF8Encoding(false));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Запись в файл не должна ломать работу программы.
        }
    }
}

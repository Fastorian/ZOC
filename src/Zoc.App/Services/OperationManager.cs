using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using Zoc.App.ViewModels;

namespace Zoc.App.Services;

/// <summary>
/// Одна активная операция: заголовок, прогресс, отмена. Команды AsyncRelayCommand
/// автоматически открывают операцию, поэтому кнопка «Отменить» доступна в журнале.
/// </summary>
public sealed class OperationManager : INotifyPropertyChanged
{
    public static OperationManager Current { get; } = new();

    private readonly object _gate = new();
    private Journal? _journal;
    private CancellationTokenSource? _cts;
    private int _depth;
    private int _cancelLogged;
    private long _generation;
    private bool _isBusy;
    private string _title = string.Empty;
    private string _status = string.Empty;
    private double _percent;
    private bool _isIndeterminate = true;
    private bool _canCancel;

    private OperationManager()
    {
        CancelCommand = new RelayCommand(Cancel, () => CanCancel);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public void Attach(Journal journal) => _journal = journal;

    public bool IsBusy
    {
        get => Volatile.Read(ref _isBusy);
        private set
        {
            if (Volatile.Read(ref _isBusy) == value)
            {
                return;
            }

            Volatile.Write(ref _isBusy, value);
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(PercentText));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public string Title
    {
        get => _title;
        private set => Set(ref _title, value);
    }

    public string Status
    {
        get => _status;
        private set => Set(ref _status, value);
    }

    public double Percent
    {
        get => _percent;
        private set
        {
            if (Set(ref _percent, value))
            {
                OnPropertyChanged(nameof(PercentText));
            }
        }
    }

    public bool IsIndeterminate
    {
        get => _isIndeterminate;
        private set
        {
            if (Set(ref _isIndeterminate, value))
            {
                OnPropertyChanged(nameof(PercentText));
            }
        }
    }

    public bool CanCancel
    {
        get => _canCancel;
        private set
        {
            if (Set(ref _canCancel, value))
            {
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public string PercentText => IsIndeterminate ? string.Empty : $"{Percent:0}%";

    public ICommand CancelCommand { get; }

    public CancellationToken Token
    {
        get
        {
            lock (_gate)
            {
                return _cts?.Token ?? CancellationToken.None;
            }
        }
    }

    public OperationScope Begin(string? title = null)
    {
        var outer = false;
        long generation;
        lock (_gate)
        {
            _depth++;
            if (_depth == 1)
            {
                _cts?.Dispose();
                _cts = new CancellationTokenSource();
                _cancelLogged = 0;
                outer = true;
                _generation++;
                _title = string.IsNullOrWhiteSpace(title) ? "Выполняется операция…" : title!;
                _status = "Подготовка…";
                _percent = 0;
                _isIndeterminate = true;
                _canCancel = true;
                Volatile.Write(ref _isBusy, true);
            }

            generation = _generation;
        }

        if (outer)
        {
            OnUi(() =>
            {
                if (generation != Volatile.Read(ref _generation))
                {
                    return;
                }

                RaiseAll();
                CommandManager.InvalidateRequerySuggested();
            });
        }

        return new OperationScope(this);
    }

    public void SetTitle(string title)
    {
        if (!IsBusy || string.IsNullOrWhiteSpace(title))
        {
            return;
        }

        var generation = Volatile.Read(ref _generation);
        OnUi(() =>
        {
            if (generation != Volatile.Read(ref _generation) || !IsBusy)
            {
                return;
            }

            Title = title;
        });
    }

    public void Report(double percent, string? status = null)
    {
        if (!IsBusy || double.IsNaN(percent))
        {
            return;
        }

        var generation = Volatile.Read(ref _generation);
        OnUi(() =>
        {
            if (generation != Volatile.Read(ref _generation) || !IsBusy)
            {
                return;
            }

            var clamped = Math.Clamp(percent, 0, 100);
            if (clamped < Percent)
            {
                // Запоздавший отчёт не должен откатывать прогресс назад.
                return;
            }

            Percent = clamped;
            IsIndeterminate = false;
            if (!string.IsNullOrWhiteSpace(status))
            {
                Status = status!;
            }
        });
    }

    public void ReportIndeterminate(string? status = null)
    {
        if (!IsBusy)
        {
            return;
        }

        var generation = Volatile.Read(ref _generation);
        OnUi(() =>
        {
            if (generation != Volatile.Read(ref _generation) || !IsBusy)
            {
                return;
            }

            IsIndeterminate = true;
            if (!string.IsNullOrWhiteSpace(status))
            {
                Status = status!;
            }
        });
    }

    public void Cancel()
    {
        CancellationTokenSource? cts;
        long generation;
        lock (_gate)
        {
            if (!_canCancel || _cts is null)
            {
                return;
            }

            cts = _cts;
            generation = _generation;
        }

        OnUi(() =>
        {
            if (generation != Volatile.Read(ref _generation) || !IsBusy)
            {
                return;
            }

            CanCancel = false;
            Status = "Отменяю…";
        });

        if (Interlocked.Exchange(ref _cancelLogged, 1) == 0)
        {
            _journal?.Warn("Отмена операции…");
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Операция уже завершилась.
        }
    }

    internal void Complete(bool success)
    {
        string title;
        long generation;
        var canceled = false;
        lock (_gate)
        {
            if (_depth > 1)
            {
                _depth--;
                return;
            }

            _depth = 0;
            canceled = !success && _cts?.IsCancellationRequested == true;
            _cts?.Dispose();
            _cts = null;
            title = _title;
            generation = _generation;
        }

        OnUi(() =>
        {
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }

            IsBusy = false;
            CanCancel = false;
            IsIndeterminate = true;
            Percent = 0;
            Status = string.Empty;
            Title = string.Empty;

            if (canceled)
            {
                _journal?.Warn((title.Length > 0 ? title : "Операция") + " — отменено.");
            }
            else if (!success && title.Length > 0)
            {
                _journal?.Warn(title + " — не выполнено.");
            }

            CommandManager.InvalidateRequerySuggested();
        });
    }

    private static void OnUi(Action action)
    {
        var app = Application.Current;
        if (app?.Dispatcher is { } dispatcher)
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            {
                return;
            }

            if (!dispatcher.CheckAccess())
            {
                try
                {
                    dispatcher.BeginInvoke(action);
                }
                catch (InvalidOperationException)
                {
                    // The dispatcher is shutting down.
                }

                return;
            }
        }

        action();
    }

    private void RaiseAll()
    {
        OnPropertyChanged(nameof(IsBusy));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Status));
        OnPropertyChanged(nameof(Percent));
        OnPropertyChanged(nameof(IsIndeterminate));
        OnPropertyChanged(nameof(CanCancel));
        OnPropertyChanged(nameof(PercentText));
    }

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    public sealed class OperationScope : IDisposable
    {
        private readonly OperationManager _owner;
        private bool _completed;

        internal OperationScope(OperationManager owner)
        {
            _owner = owner;
        }

        public void Complete(bool success)
        {
            if (_completed)
            {
                return;
            }

            _completed = true;
            _owner.Complete(success);
        }

        public void Dispose() => Complete(false);
    }
}

using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Zoc.App.Services;

namespace Zoc.App.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (Equals(field, value))
        {
            return false;
        }

        field = value;
        OnPropertyChanged(propertyName);
        return true;
    }
}

public sealed class RelayCommand : System.Windows.Input.ICommand
{
    private readonly Action<object?> _execute;
    private readonly Func<object?, bool>? _canExecute;

    public RelayCommand(Action execute, Func<bool>? canExecute = null)
        : this(_ => execute(), canExecute is null ? null : _ => canExecute())
    {
    }

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute;
        _canExecute = canExecute;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => System.Windows.Input.CommandManager.RequerySuggested += value;
        remove => System.Windows.Input.CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public void Execute(object? parameter) => _execute(parameter);
}

public sealed class AsyncRelayCommand : System.Windows.Input.ICommand
{
    private readonly Func<object?, System.Threading.Tasks.Task> _execute;
    private readonly Func<object?, bool>? _canExecute;
    private readonly Action<Exception>? _onError;
    private readonly string? _title;
    private readonly bool _globalBusyGuard;
    private bool _running;

    public AsyncRelayCommand(
        Func<System.Threading.Tasks.Task> execute,
        Func<bool>? canExecute = null,
        Action<Exception>? onError = null,
        string? title = null,
        bool globalBusyGuard = true)
        : this(
            _ => execute(),
            canExecute is null ? null : _ => canExecute(),
            onError,
            title,
            globalBusyGuard)
    {
    }

    public AsyncRelayCommand(
        Func<object?, System.Threading.Tasks.Task> execute,
        Func<object?, bool>? canExecute = null,
        Action<Exception>? onError = null,
        string? title = null,
        bool globalBusyGuard = true)
    {
        _execute = execute;
        _canExecute = canExecute;
        _onError = onError;
        _title = title;
        _globalBusyGuard = globalBusyGuard;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => System.Windows.Input.CommandManager.RequerySuggested += value;
        remove => System.Windows.Input.CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? parameter) =>
        !_running
        && (!_globalBusyGuard || !OperationManager.Current.IsBusy)
        && (_canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object? parameter)
    {
        if (!CanExecute(parameter))
        {
            return;
        }

        _running = true;
        var scope = OperationManager.Current.Begin(_title);
        var success = false;
        try
        {
            await _execute(parameter);
            success = true;
        }
        catch (OperationCanceledException)
        {
            // Отмена — это не ошибка, сообщение уже в журнале.
        }
        catch (Exception ex)
        {
            try
            {
                _onError?.Invoke(ex);
            }
            catch (Exception)
            {
                // Ошибка обработчика не должна ронять программу.
            }
        }
        finally
        {
            _running = false;
            scope.Complete(success);
            System.Windows.Input.CommandManager.InvalidateRequerySuggested();
        }
    }
}

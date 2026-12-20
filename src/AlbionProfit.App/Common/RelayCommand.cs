using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace AlbionProfit.App.Common;

public sealed class RelayCommand : ICommand
{
    private readonly Func<object?, Task> _execute;
    private readonly Func<object?, bool>? _canExecute;
    private readonly Action<Exception>? _onError;
    private int _running;

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
        : this(_ => { execute(_); return Task.CompletedTask; }, canExecute, null) { }

    public RelayCommand(Action execute, Func<object?, bool>? canExecute = null)
        : this(_ => { execute(); return Task.CompletedTask; }, canExecute, null) { }

    public RelayCommand(Func<Task> execute, Func<object?, bool>? canExecute = null)
        : this(_ => execute(), canExecute, null) { }

    public RelayCommand(Func<object?, Task> execute, Func<object?, bool>? canExecute = null)
        : this(execute, canExecute, null) { }

    /// <summary>Command that reports faults to its owner instead of swallowing them.</summary>
    public RelayCommand(Action execute, Action<Exception> onError)
        : this(_ => { execute(); return Task.CompletedTask; }, null, onError) { }

    /// <summary>Command that reports faults to its owner instead of swallowing them.</summary>
    public RelayCommand(Func<Task> execute, Action<Exception> onError)
        : this(_ => execute(), null, onError) { }

    private RelayCommand(Func<object?, Task> execute, Func<object?, bool>? canExecute, Action<Exception>? onError)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
        _onError = onError;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool IsExecuting => Volatile.Read(ref _running) != 0;

    public bool CanExecute(object? parameter) => !IsExecuting && (_canExecute?.Invoke(parameter) ?? true);

    public async void Execute(object? parameter)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) return; // ignore double clicks
        try
        {
            await _execute(parameter);
        }
        catch (Exception exception)
        {
            if (_onError is not null)
                _onError(exception);
            else
                AlbionProfit.App.Capture.CaptureLog.WriteError(typeof(RelayCommand), exception);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public void RaiseCanExecuteChanged() => CommandManager.InvalidateRequerySuggested();
}

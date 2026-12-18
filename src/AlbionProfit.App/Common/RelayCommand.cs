using System.Runtime.CompilerServices;
using System.Windows.Input;

namespace AlbionProfit.App.Common;

public sealed class RelayCommand : ICommand
{
    private readonly Func<object?, Task> _execute;
    private readonly Func<object?, bool>? _canExecute;
    private int _running;

    public RelayCommand(Action<object?> execute, Func<object?, bool>? canExecute = null)
        : this(_ => { execute(_); return Task.CompletedTask; }, canExecute) { }

    public RelayCommand(Action execute, Func<object?, bool>? canExecute = null)
        : this(_ => { execute(); return Task.CompletedTask; }, canExecute) { }

    public RelayCommand(Func<Task> execute, Func<object?, bool>? canExecute = null)
        : this(_ => execute(), canExecute) { }

    public RelayCommand(Func<object?, Task> execute, Func<object?, bool>? canExecute = null)
    {
        _execute = execute ?? throw new ArgumentNullException(nameof(execute));
        _canExecute = canExecute;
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
            // A command fault must never take down the dispatcher.
            System.Diagnostics.Debug.WriteLine($"Command failed: {exception}");
        }
        finally
        {
            Volatile.Write(ref _running, 0);
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public void RaiseCanExecuteChanged() => CommandManager.InvalidateRequerySuggested();
}

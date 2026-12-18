using System.Windows.Input;

namespace AlbionProfit.App.Common;

public sealed class RelayCommand : ICommand
{
    private readonly Func<object?, Task> _execute;
    private readonly Func<object?, bool>? _canExecute;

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

    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => _canExecute?.Invoke(parameter) ?? true;

    public async void Execute(object? parameter)
    {
        await _execute(parameter).ConfigureAwait(true);
        CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

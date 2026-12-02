using System.Windows.Input;

namespace RandomEverywhereInstaller.App.Infrastructure;

public sealed class RelayCommand(Action execute, Func<bool>? canExecute = null,
    Action<Exception>? onError = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canExecute?.Invoke() ?? true;
    public void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        try { execute(); }
        catch (Exception error) when (CommandFailure.IsRecoverable(error)) { CommandFailure.Report(error, onError); }
    }
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class RelayCommand<T>(Action<T?> execute, Func<T?, bool>? canExecute = null,
    Action<Exception>? onError = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => canExecute?.Invoke(Convert(parameter)) ?? true;
    public void Execute(object? parameter)
    {
        if (!CanExecute(parameter)) return;
        try { execute(Convert(parameter)); }
        catch (Exception error) when (CommandFailure.IsRecoverable(error)) { CommandFailure.Report(error, onError); }
    }
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    private static T? Convert(object? parameter) => parameter is T value ? value : default;
}

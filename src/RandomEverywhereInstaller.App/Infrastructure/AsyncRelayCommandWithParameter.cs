using System.Windows.Input;

namespace RandomEverywhereInstaller.App.Infrastructure;

public sealed class AsyncRelayCommandWithParameter<T>(Func<T?, Task> execute, Func<T?, bool>? canExecute = null,
    Action<Exception>? onError = null) : ICommand where T : class
{
    private bool _running;
    public event EventHandler? CanExecuteChanged;
    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    public bool CanExecute(object? parameter) => !_running && (canExecute?.Invoke(parameter as T) ?? true);
    public async void Execute(object? parameter) => await ExecuteAsync(parameter).ConfigureAwait(true);

    public async Task ExecuteAsync(object? parameter = null)
    {
        if (!CanExecute(parameter)) return;
        _running = true; CanExecuteChanged?.Invoke(this, EventArgs.Empty);
        try { await execute(parameter as T).ConfigureAwait(true); }
        catch (Exception error) when (CommandFailure.IsRecoverable(error)) { CommandFailure.Report(error, onError); }
        finally { _running = false; CanExecuteChanged?.Invoke(this, EventArgs.Empty); }
    }
}

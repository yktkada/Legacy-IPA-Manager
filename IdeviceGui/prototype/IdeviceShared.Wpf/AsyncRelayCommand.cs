using System.Windows.Input;

namespace IdeviceShared;

/// <summary>
/// Async WPF command that disables itself while running and forwards <see cref="CanExecuteChanged"/>
/// to <see cref="CommandManager.RequerySuggested"/> without holding static references to ViewModels.
/// </summary>
public sealed class AsyncRelayCommand : ICommand
{
    private readonly Func<Task> _execute;
    private readonly Func<bool>? _canExecute;
    private bool _running;

    public AsyncRelayCommand(Func<Task> execute, Func<bool>? canExecute = null, Action<Exception>? onFailed = null)
    {
        ArgumentNullException.ThrowIfNull(execute);
        _execute = execute;
        _canExecute = canExecute;
        if (onFailed is not null)
            Failed += onFailed;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public event Action<Exception>? Failed;

    public bool CanExecute(object? parameter) => !_running && (_canExecute?.Invoke() ?? true);

    public async void Execute(object? parameter)
    {
        if (_running) return;
        if (_canExecute is not null && !_canExecute()) return;
        _running = true;
        InvalidateRequery();
        try
        {
            await _execute();
        }
        catch (Exception ex)
        {
            if (Failed is null)
                System.Diagnostics.Trace.TraceError($"AsyncRelayCommand unhandled error: {ex}");
            else
                Failed.Invoke(ex);
        }
        finally
        {
            _running = false;
            InvalidateRequery();
        }
    }

    public void RaiseCanExecuteChanged() => InvalidateRequery();

    public static void InvalidateRequery() => CommandManager.InvalidateRequerySuggested();
}

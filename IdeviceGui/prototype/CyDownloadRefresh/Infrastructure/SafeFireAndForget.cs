namespace CyDownloadRefresh.Infrastructure;

internal static class SafeFireAndForget
{
    public static async void Run(
        Func<Task> action,
        string operationName,
        FileLog? log = null,
        Action<string>? onErrorMessage = null)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (OperationCanceledException) { /* best-effort: caller cancellation is expected */ }
        catch (Exception ex)
        {
            Report(operationName, ex, log, onErrorMessage);
        }
    }

    public static void Report(
        string operationName,
        Exception ex,
        FileLog? log = null,
        Action<string>? onErrorMessage = null)
    {
        CrashReporter.Write(operationName, ex);
        log?.Error($"[异常:{operationName}] {ex.GetType().Name}: {ex.Message}");
        onErrorMessage?.Invoke($"{operationName}: {ex.Message}");
    }
}

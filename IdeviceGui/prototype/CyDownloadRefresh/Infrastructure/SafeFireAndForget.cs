using IdeviceShared;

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
            await SafeFireAndForgetCore.RunAsync(
                action,
                operationName,
                onError: (msg, ex) =>
                {
                    log?.Error($"[异常:{operationName}] {ex.GetType().Name}: {ex.Message}");
                    onErrorMessage?.Invoke(msg);
                },
                onCrashLog: CrashReporter.Write,
                messageFormatter: static (op, ex) => $"{op}: {ex.Message}").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { Report(operationName, ex, log, onErrorMessage); } catch { }
        }
    }

    public static void Report(
        string operationName,
        Exception ex,
        FileLog? log = null,
        Action<string>? onErrorMessage = null)
        => SafeFireAndForgetCore.Report(
            operationName,
            ex,
            onError: (msg, exception) =>
            {
                log?.Error($"[异常:{operationName}] {exception.GetType().Name}: {exception.Message}");
                onErrorMessage?.Invoke(msg);
            },
            onCrashLog: CrashReporter.Write,
            messageFormatter: static (op, exception) => $"{op}: {exception.Message}");
}

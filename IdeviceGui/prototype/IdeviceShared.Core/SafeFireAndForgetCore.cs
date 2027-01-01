namespace IdeviceShared;

/// <summary>
/// 无主异步任务异常收口核心：放行 <see cref="OperationCanceledException"/>，
/// 其余异常统一触发崩溃记录与错误上报回调，且上报链路自身失败不会二次冒泡或递归。
/// </summary>
public static class SafeFireAndForgetCore
{
    public static Task RunAsync(
        Func<Task> work,
        string operation,
        Action<string, Exception>? onError = null,
        Action<string, Exception>? onCrashLog = null,
        Func<string, Exception, string>? messageFormatter = null)
    {
        ArgumentNullException.ThrowIfNull(work);
        ArgumentNullException.ThrowIfNull(operation);

        return RunAsyncCore(work, operation, onError, onCrashLog, messageFormatter);
    }

    private static async Task RunAsyncCore(
        Func<Task> work,
        string operation,
        Action<string, Exception>? onError,
        Action<string, Exception>? onCrashLog,
        Func<string, Exception, string>? messageFormatter)
    {
        try
        {
            await work().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // 取消视为正常收尾，不记错
        }
        catch (Exception exception)
        {
            ReportCore(operation, exception, onError, onCrashLog, messageFormatter);
        }
    }

    public static void Report(
        string operation,
        Exception exception,
        Action<string, Exception>? onError = null,
        Action<string, Exception>? onCrashLog = null,
        Func<string, Exception, string>? messageFormatter = null)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(exception);

        ReportCore(operation, exception, onError, onCrashLog, messageFormatter);
    }

    public static string DefaultFormatMessage(string operation, Exception exception)
        => $"{operation}未完成：{exception.GetType().Name}: {exception.Message}";

    private static void ReportCore(
        string operation,
        Exception exception,
        Action<string, Exception>? onError,
        Action<string, Exception>? onCrashLog,
        Func<string, Exception, string>? messageFormatter)
    {
        var message = SafeFormatMessage(operation, exception, messageFormatter);
        if (onCrashLog is not null)
        {
            try { onCrashLog(operation, exception); } catch { /* 崩溃日志失败不能掩盖原异常 */ }
        }

        if (onError is not null)
        {
            try { onError(message, exception); } catch { /* 上报失败同样不能递归 */ }
        }
    }

    private static string SafeFormatMessage(
        string operation,
        Exception exception,
        Func<string, Exception, string>? messageFormatter)
    {
        try
        {
            return (messageFormatter ?? DefaultFormatMessage)(operation, exception);
        }
        catch
        {
            try
            {
                return DefaultFormatMessage(operation, exception);
            }
            catch
            {
                return $"{operation}未完成：{exception.GetType().Name}";
            }
        }
    }
}

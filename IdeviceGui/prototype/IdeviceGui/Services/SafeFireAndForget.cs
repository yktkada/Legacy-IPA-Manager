using IdeviceShared;

namespace IdeviceGui.Services;

/// <summary>
/// 无主异步任务的统一收口（2026-11-03 T3）；异常捕获与安全回调骨架已下沉至 <see cref="SafeFireAndForgetCore"/>：
/// <para>
/// ① 异常不许静默消失；② 失败进状态栏红字 + 日志；③ 操作名写在这里，靠读代码就能知道谁在后台跑。
/// WPF 事件处理器的 `async void` 用 <see cref="RunHandler"/> 包一层。
/// </para>
/// </summary>
internal static class SafeFireAndForget
{
    /// <summary>跑一个无主异步任务；成功静默，失败进日志 + 状态栏（不吞）。</summary>
    internal static Task Run(Func<Task> work, string operation, Action<string, Exception>? onError = null)
        => SafeFireAndForgetCore.RunAsync(
            work,
            operation,
            onError ?? ReportToApp,
            onCrashLog: WriteCrash);

    /// <summary>同步委托版本（内部包成已完成的 Task）。</summary>
    internal static Task Run(Action work, string operation, Action<string, Exception>? onError = null)
    {
        ArgumentNullException.ThrowIfNull(work);
        return Run(() =>
        {
            work();
            return Task.CompletedTask;
        }, operation, onError);
    }

    /// <summary>WPF 事件处理器专用：把 `async void` 收敛到一个入口（异常同样不吞）。</summary>
    internal static void RunHandler(Func<Task> work, string operation, Action<string, Exception>? onError = null)
        => _ = Run(work, operation, onError);

    /// <summary>把异常写成"操作名失败：类型: 消息"进日志 + 状态栏（可直接用于已有 try/catch 的事件）。</summary>
    internal static void Report(string operation, Exception exception)
        => SafeFireAndForgetCore.Report(
            operation,
            exception,
            onError: ReportToApp,
            onCrashLog: WriteCrash);

    private static void WriteCrash(string operation, Exception exception)
        => CrashReporter.Write("FireAndForget." + operation, exception);

    private static void ReportToApp(string message, Exception exception)
        => App.ReportUnhandled(new InvalidOperationException(message, exception));
}

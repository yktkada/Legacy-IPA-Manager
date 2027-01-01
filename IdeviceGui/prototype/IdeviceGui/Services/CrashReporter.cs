using IdeviceShared;

namespace IdeviceGui.Services;

/// <summary>
/// 崩溃日志写入器。路径与语义见 docs/08 §3.2：
/// <b>写 <c>&lt;程序目录&gt;\logs\crash.log</c>，覆盖写、只留最后一次</b>；同样只写程序目录。
/// 核心格式化与原子覆写兜底已下沉至 <see cref="CrashLogWriter"/>（<c>IdeviceShared.Core</c>）。
/// </summary>
internal static class CrashReporter
{
    public static string Path => AppPaths.CrashLogPath;

    /// <summary>把一条崩溃写进 crash.log（覆盖上一次）。任何 IO 异常都被吞掉——记录崩溃时不能再抛。</summary>
    public static void Write(string source, Exception? exception)
        => CrashLogWriter.Write(AppPaths.CrashLogPath, source, exception);

    /// <summary>把一条纯文本诊断写进 crash.log（覆盖上一次）。</summary>
    public static void WriteMessage(string source, string detail)
        => CrashLogWriter.WriteMessage(AppPaths.CrashLogPath, source, detail);

    internal static string BuildText(string source, Exception? exception)
        => CrashLogWriter.BuildText(source, exception);

    internal static string BuildText(string source, string detail)
        => CrashLogWriter.BuildText(source, detail);
}

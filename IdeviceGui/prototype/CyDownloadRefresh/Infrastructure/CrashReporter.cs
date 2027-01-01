using IdeviceShared;

namespace CyDownloadRefresh.Infrastructure;

internal static class CrashReporter
{
    public static void Write(string source, Exception? exception)
        => CrashLogWriter.Write(AppPaths.CrashLogPath, source, exception);
}

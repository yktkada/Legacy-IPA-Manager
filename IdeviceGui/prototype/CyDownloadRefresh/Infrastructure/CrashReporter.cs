using System.IO;
using System.Text;

namespace CyDownloadRefresh.Infrastructure;

internal static class CrashReporter
{
    public static void Write(string source, Exception exception)
    {
        try
        {
            var path = AppPaths.CrashLogPath;
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var sb = new StringBuilder();
            sb.AppendLine($"CyDownloadRefresh Crash Report ({DateTimeOffset.Now:O})");
            sb.AppendLine($"Source: {source}");
            sb.AppendLine($"OS: {Environment.OSVersion}");
            sb.AppendLine($"Runtime: {Environment.Version}");
            sb.AppendLine();
            sb.AppendLine(exception.ToString());
            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        }
        catch
        {
            // 写崩溃日志失败时静默吞掉，避免二次崩溃
        }
    }
}

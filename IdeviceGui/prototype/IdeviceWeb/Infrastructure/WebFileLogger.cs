using System.IO;
using System.Text;
using System.Threading;

namespace IdeviceWeb.Infrastructure;

internal sealed class WebFileLogger
{
    private readonly string _logFilePath;
    private readonly long _maxBytes;
    private readonly Lock _lock = new();
    private static readonly Lock CrashLock = new();

    public WebFileLogger(string logFilePath, long maxBytes = 2 * 1024 * 1024)
    {
        _logFilePath = logFilePath;
        _maxBytes = Math.Max(64 * 1024, maxBytes);
    }

    public void Write(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
            return;

        WriteBatch([line]);
    }

    public void WriteBatch(IReadOnlyList<string> lines)
    {
        if (lines is null || lines.Count == 0)
            return;

        var sb = new StringBuilder(lines.Count * 96);
        foreach (var line in lines)
        {
            if (!string.IsNullOrWhiteSpace(line))
                sb.AppendLine(line);
        }
        if (sb.Length == 0)
            return;

        lock (_lock)
        {
            try
            {
                var dir = Path.GetDirectoryName(_logFilePath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                if (File.Exists(_logFilePath) && new FileInfo(_logFilePath).Length >= _maxBytes)
                {
                    var backupPath = _logFilePath + ".1";
                    File.Move(_logFilePath, backupPath, overwrite: true);
                }

                File.AppendAllText(_logFilePath, sb.ToString(), Encoding.UTF8);
            }
            catch
            {
                // Logging must never crash the host process.
            }
        }
    }

    public static void WriteCrashLog(string crashLogPath, string source, Exception? exception)
    {
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine($"=== [{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}] Source={source} ===");
            if (exception is not null)
                sb.AppendLine(exception.ToString());
            else
                sb.AppendLine("(no exception object)");
            sb.AppendLine();

            lock (CrashLock)
            {
                var dir = Path.GetDirectoryName(crashLogPath);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                if (File.Exists(crashLogPath) && new FileInfo(crashLogPath).Length >= 2 * 1024 * 1024)
                    File.Move(crashLogPath, crashLogPath + ".1", overwrite: true);

                File.AppendAllText(crashLogPath, sb.ToString(), Encoding.UTF8);
            }
        }
        catch
        {
            // Best-effort crash dump.
        }
    }
}

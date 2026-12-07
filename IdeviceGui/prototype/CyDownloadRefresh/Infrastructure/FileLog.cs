using System.IO;
using System.Text;
using CyDownloadRefresh.Core.Diagnostics;

namespace CyDownloadRefresh.Infrastructure;

internal enum LogLevel
{
    Info,
    Success,
    Error,
}

internal sealed record LogEntry(DateTime Timestamp, LogLevel Level, string Text)
{
    public string FormattedLine => $"[{Timestamp:HH:mm:ss}] {Text}";
}

/// <summary>
/// 运行日志写盘与界面分发（写入 `&lt;WritableRoot&gt;\logs\cydownload.log`；日志内容按 docs/11 保持中文）。
/// </summary>
internal sealed class FileLog : ILogSink, IDisposable
{
    private readonly string _logPath;
    private readonly object _gate = new();
    private StreamWriter? _writer;
    private bool _disposed;

    public event Action<LogEntry>? EntryLogged;

    public FileLog(string logPath)
    {
        _logPath = logPath;
        try
        {
            var dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            _writer = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), Encoding.UTF8)
            {
                AutoFlush = true,
            };
        }
        catch
        {
            _writer = null;
        }
    }

    public string LogPath => _logPath;

    public void Write(string line) => Write(LogLevel.Info, line);

    public void Info(string line) => Write(LogLevel.Info, line);

    public void Success(string line) => Write(LogLevel.Success, line);

    public void Error(string line) => Write(LogLevel.Error, line);

    public void Write(LogLevel level, string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        var entry = new LogEntry(DateTime.Now, level, line.TrimEnd('\r', '\n'));
        lock (_gate)
        {
            if (_disposed) return;
            try
            {
                _writer?.WriteLine($"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {entry.Text}");
            }
            catch
            {
                // 日志写盘失败不得拖垮主流程
            }
        }

        EntryLogged?.Invoke(entry);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _writer?.Dispose();
            _writer = null;
        }
    }
}

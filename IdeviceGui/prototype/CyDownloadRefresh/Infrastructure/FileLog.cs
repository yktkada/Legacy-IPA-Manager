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
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly string _logPath;
    private readonly long _maxBytes;
    private readonly object _gate = new();
    private StreamWriter? _writer;
    private long _currentBytes;
    private int _disposed;

    public const long DefaultMaxBytes = 2 * 1024 * 1024;
    private const long MinMaxBytes = 64 * 1024;

    public event Action<LogEntry>? EntryLogged;

    public FileLog(string logPath, long maxBytes = DefaultMaxBytes)
    {
        _logPath = logPath;
        _maxBytes = Math.Max(MinMaxBytes, maxBytes);
        try
        {
            var dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            if (File.Exists(logPath) && new FileInfo(logPath).Length >= _maxBytes)
                File.Move(logPath, logPath + ".1", overwrite: true);
            OpenWriter();
        }
        catch
        {
            _writer = null;
            _currentBytes = 0;
        }
    }

    private void OpenWriter()
    {
        var stream = new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _currentBytes = stream.Length;
        _writer = new StreamWriter(stream, Utf8NoBom)
        {
            AutoFlush = true,
        };
    }

    private void RotateWriter()
    {
        try
        {
            _writer?.Dispose();
            _writer = null;
            _currentBytes = 0;
            if (File.Exists(_logPath))
                File.Move(_logPath, _logPath + ".1", overwrite: true);
            OpenWriter();
        }
        catch
        {
            // 轮转失败时尽力重新打开原文件继续写，不得丢日志或拖垮主流程
            try { OpenWriter(); } catch { _writer = null; _currentBytes = 0; }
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
            if (Volatile.Read(ref _disposed) != 0) return;
            try
            {
                if (_writer is not null)
                {
                    var formatted = $"[{entry.Timestamp:yyyy-MM-dd HH:mm:ss.fff}] [{level}] {entry.Text}";
                    var lineBytes = Utf8NoBom.GetByteCount(formatted) + Utf8NoBom.GetByteCount(Environment.NewLine);
                    if (_currentBytes > 0 && _currentBytes + lineBytes > _maxBytes)
                        RotateWriter();
                    if (_writer is not null)
                    {
                        _writer.WriteLine(formatted);
                        _currentBytes += lineBytes;
                    }
                }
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
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            _writer?.Dispose();
            _writer = null;
        }
    }
}

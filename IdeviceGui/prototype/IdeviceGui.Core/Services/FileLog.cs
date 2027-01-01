using System.IO;
using System.Text;
using System.Threading.Channels;

namespace IdeviceGui.Services;

/// <summary>
/// 文件日志（docs/08 §3.1）：<c>&lt;程序目录&gt;\logs\app.log</c>，5 MB × 3 轮转，**只写程序目录**。
/// <para>
/// <see cref="Write"/> 仅向无界内存通道投递已带时间戳的行（微秒级，无磁盘 IO / 无阻塞锁），
/// 由单后台写线程按「每 64 行或 200 ms」批量 <c>Flush</c> 并执行轮转；<see cref="Dispose"/> 时同步排空落盘。
/// </para>
/// <para>打开失败（目录不可写 / 被杀软锁）不抛异常：记录 <see cref="OpenError"/> 并自动关闭文件日志，不影响程序。</para>
/// </summary>
internal sealed class FileLog : IDisposable
{
    private const long MaxBytes = 5 * 1024 * 1024;
    private const int MaxArchives = 2;   // app.log + app.1.log + app.2.log
    internal const int MaxRetentionDays = 7;
    private const int FlushBatchLines = 64;
    private const int FlushIntervalMs = 200;

    private readonly string _filePath;
    private readonly bool _enabled;
    private readonly Channel<string>? _channel;
    private readonly Task? _writerTask;
    private StreamWriter? _writer;
    private volatile bool _disabled;
    private volatile bool _ioFailed;
    private int _disposed;

    public string FilePath => _filePath;
    public string? OpenError { get; private set; }

    public FileLog(string logDirectory, bool enabled)
    {
        _filePath = Path.Combine(logDirectory, "app.log");
        _enabled = enabled;
        if (!enabled) return;

        try
        {
            Directory.CreateDirectory(logDirectory);
            CleanupExpiredLogs(logDirectory, MaxRetentionDays);
            _writer = Open();
        }
        catch (Exception ex)
        {
            OpenError = ex.GetType().Name + ": " + ex.Message;
            _disabled = true;
            _ioFailed = true;
            return;
        }

        _channel = Channel.CreateUnbounded<string>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false,
        });
        _writerTask = Task.Run(DrainLoopAsync);
    }

    public void Write(string line)
    {
        if (!_enabled || _disabled || _channel is null) return;
        var formatted = DateTime.Now.ToString("HH:mm:ss.fff") + " " + line;
        _channel.Writer.TryWrite(formatted);
    }

    private async Task DrainLoopAsync()
    {
        var reader = _channel!.Reader;
        using var delayCts = new CancellationTokenSource();
        var batchCount = 0;
        long batchStartTick = 0;

        try
        {
            while (true)
            {
                while (reader.TryRead(out var line))
                {
                    if (batchCount == 0)
                        batchStartTick = Environment.TickCount64;

                    WriteEntryCore(line);
                    if (_ioFailed)
                    {
                        while (reader.TryRead(out _)) { }
                        return;
                    }

                    batchCount++;
                    if (batchCount >= FlushBatchLines ||
                        Environment.TickCount64 - batchStartTick >= FlushIntervalMs)
                    {
                        FlushCore();
                        batchCount = 0;
                    }
                }

                if (reader.Completion.IsCompleted)
                    break;

                if (batchCount > 0)
                {
                    var remaining = FlushIntervalMs - (int)(Environment.TickCount64 - batchStartTick);
                    if (remaining <= 0)
                    {
                        FlushCore();
                        batchCount = 0;
                        continue;
                    }

                    if (!delayCts.TryReset())
                    {
                        if (!await WaitOrFlushAsync(reader, remaining).ConfigureAwait(false))
                        {
                            FlushCore();
                            batchCount = 0;
                        }
                        continue;
                    }

                    delayCts.CancelAfter(remaining);
                    bool hasMore;
                    try
                    {
                        hasMore = await reader.WaitToReadAsync(delayCts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        FlushCore();
                        batchCount = 0;
                        continue;
                    }

                    if (!hasMore)
                        break;
                }
                else
                {
                    if (!await reader.WaitToReadAsync().ConfigureAwait(false))
                        break;
                }
            }

            if (batchCount > 0 && !_ioFailed)
                FlushCore();
        }
        finally
        {
            try { _writer?.Flush(); } catch { /* 忽略 */ }
            try { _writer?.Dispose(); } catch { /* 忽略 */ }
            _writer = null;
        }
    }

    internal static int CleanupExpiredLogs(string logDirectory, int retentionDays = MaxRetentionDays, DateTime? utcNow = null)
    {
        if (retentionDays <= 0 || string.IsNullOrWhiteSpace(logDirectory) || !Directory.Exists(logDirectory))
            return 0;

        var cutoff = (utcNow ?? DateTime.UtcNow).AddDays(-retentionDays);
        var removed = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(logDirectory, "app*.log"))
            {
                if (string.Equals(Path.GetFileName(path), "app.log", StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    if (File.GetLastWriteTimeUtc(path) < cutoff)
                    {
                        File.Delete(path);
                        removed++;
                    }
                }
                catch { /* best-effort: skip locked log archive */ }
            }
        }
        catch { /* best-effort */ }
        return removed;
    }

    private static async Task<bool> WaitOrFlushAsync(ChannelReader<string> reader, int remaining)
    {
        using var fallbackCts = new CancellationTokenSource(Math.Max(1, remaining));
        try
        {
            return await reader.WaitToReadAsync(fallbackCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private void WriteEntryCore(string entry)
    {
        try
        {
            _writer ??= Open();
            _writer.WriteLine(entry);
            if (_writer.BaseStream.Length > MaxBytes)
            {
                _writer.Flush();
                Rotate();
            }
        }
        catch (Exception ex)
        {
            // 写入失败：关闭文件日志，不让它影响主流程（docs/08 §3.1）
            OpenError ??= ex.GetType().Name + ": " + ex.Message;
            _disabled = true;
            _ioFailed = true;
            try { _writer?.Dispose(); } catch { /* 忽略 */ }
            _writer = null;
        }
    }

    private void FlushCore()
    {
        try
        {
            _writer?.Flush();
        }
        catch (Exception ex)
        {
            OpenError ??= ex.GetType().Name + ": " + ex.Message;
            _disabled = true;
            _ioFailed = true;
            try { _writer?.Dispose(); } catch { /* 忽略 */ }
            _writer = null;
        }
    }

    private StreamWriter Open()
    {
        var stream = new FileStream(_filePath, FileMode.Append, FileAccess.Write, FileShare.Read);
        return new StreamWriter(stream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)) { AutoFlush = false };
    }

    private string ArchivePath(int index) => index == 0
        ? _filePath
        : Path.Combine(Path.GetDirectoryName(_filePath)!,
            Path.GetFileNameWithoutExtension(_filePath) + "." + index + ".log");

    private void Rotate()
    {
        _writer?.Dispose();
        _writer = null;

        // app.(n-1).log → app.n.log，最老的丢掉
        try { if (File.Exists(ArchivePath(MaxArchives))) File.Delete(ArchivePath(MaxArchives)); }
        catch { /* 忽略 */ }

        for (var index = MaxArchives - 1; index >= 1; index--)
        {
            try
            {
                if (File.Exists(ArchivePath(index))) File.Move(ArchivePath(index), ArchivePath(index + 1), overwrite: true);
            }
            catch { /* 忽略 */ }
        }

        try
        {
            if (File.Exists(ArchivePath(0))) File.Move(ArchivePath(0), ArchivePath(1), overwrite: true);
        }
        catch { /* 忽略 */ }

        _writer = Open();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _disabled = true;
        _channel?.Writer.TryComplete();
        var writerCompleted = true;
        if (_writerTask is { } writerTask)
        {
            try
            {
                writerTask.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            }
            catch (TimeoutException)
            {
                writerCompleted = false;
            }
            catch
            {
                /* 忽略 */
            }
        }

        if (writerCompleted)
        {
            try { _writer?.Dispose(); } catch { /* 忽略 */ }
            _writer = null;
        }
    }

    public async ValueTask DisposeAsync(TimeSpan? timeout = null)
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        _disabled = true;
        _channel?.Writer.TryComplete();
        var writerCompleted = true;
        if (_writerTask is { } writerTask)
        {
            var wait = timeout ?? TimeSpan.FromSeconds(2);
            try
            {
                if (wait <= TimeSpan.Zero)
                {
                    writerCompleted = writerTask.IsCompleted;
                }
                else
                {
                    await writerTask.WaitAsync(wait).ConfigureAwait(false);
                }
            }
            catch (TimeoutException)
            {
                writerCompleted = false;
            }
            catch
            {
                /* 忽略 */
            }
        }

        if (writerCompleted)
        {
            try { _writer?.Dispose(); } catch { /* 忽略 */ }
            _writer = null;
        }
    }
}

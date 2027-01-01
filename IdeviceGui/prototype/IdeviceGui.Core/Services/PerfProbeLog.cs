using System.Diagnostics;
using System.IO;
using System.Text;

namespace IdeviceGui.Services;

/// <summary>
/// 统一性能探针日志（<c>IDEVICEGUI_PERF=1</c> 开启，默认关闭、零文件、零热路径开销）。
/// <para>
/// 写入 <c>&lt;程序目录&gt;\logs\perf.log</c>，超过 <see cref="MaxFileBytes"/>（4 MB）自动轮转为
/// <c>perf.log.1</c>（P3-5），避免长期开启探针时日志无限膨胀。
/// </para>
/// </summary>
internal static class PerfProbeLog
{
    public const long MaxFileBytes = 4 * 1024 * 1024;

    private static readonly object Gate = new();
    private static readonly long StartupTimestamp = Stopwatch.GetTimestamp();

    public static bool IsEnabled { get; } =
        string.Equals(Environment.GetEnvironmentVariable("IDEVICEGUI_PERF"), "1", StringComparison.Ordinal);

    /// <summary>探针初始化时间戳（进程内统一基准，供端到端首屏 200 行真呈现埋点使用）。</summary>
    public static long StartupTimestampValue => StartupTimestamp;

    public static string LogPath => Path.Combine(AppPaths.LogsDirectory, "perf.log");

    public static long ElapsedUs(long startTimestamp, long endTimestamp) =>
        (long)Math.Round(Stopwatch.GetElapsedTime(startTimestamp, endTimestamp).TotalMicroseconds);

    public static long ElapsedUsSinceStartup(long endTimestamp) =>
        ElapsedUs(StartupTimestamp, endTimestamp);

    public static void Write(string line)
    {
        if (!IsEnabled) return;
        WriteToPath(LogPath, line, MaxFileBytes);
    }

    /// <summary>
    /// 以统一的 <c>阶段=微秒</c> 格式记录单条性能埋点（§7.11 C 组 / §11.2）。
    /// </summary>
    public static void WritePhase(string category, string fields)
    {
        if (!IsEnabled) return;
        var ts = DateTime.Now.ToString("HH:mm:ss.fff");
        WriteToPath(LogPath, $"{ts} [{category}] {fields}", MaxFileBytes);
    }

    internal static void WriteToPath(string path, string line, long maxFileBytes)
    {
        try
        {
            lock (Gate)
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                RotateIfNeeded(path, maxFileBytes);
                File.AppendAllText(path, line + Environment.NewLine, Encoding.UTF8);
            }
        }
        catch
        {
            // 探针写入失败绝不影响主流程
        }
    }

    internal static void RotateIfNeeded(string path, long maxFileBytes)
    {
        if (maxFileBytes <= 0) return;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < maxFileBytes) return;

            var backupPath = path + ".1";
            if (File.Exists(backupPath))
                File.Delete(backupPath);
            File.Move(path, backupPath);
        }
        catch
        {
            // best-effort rotation
        }
    }
}

using System.IO;

namespace CyDownloadRefresh.Infrastructure;

/// <summary>
/// 路径规范与数据/日志隔离（AGENTS 硬约束 #7 + MsixRuntime）：
/// - 非打包模式写 `&lt;exe&gt;\cydownload\` 与 `&lt;exe&gt;\logs\`；MSIX 模式自动映射至 Package `LocalState`；
/// - 存档目录与主程序 `data\` / `library\` 隔离，日志文件为 `cydownload.log` / `cydownload-crash.log`，互不覆盖；
/// - 开发期/测试环境仅在允许覆盖时读取 `CYDOWNLOAD_DATA`（Release 默认禁用，须显式 `--allow-test-data-dir`）。
/// </summary>
internal static class AppPaths
{
    public const string DataDirectoryEnvVar = "CYDOWNLOAD_DATA";
    public const string AllowTestDataDirArg = "--allow-test-data-dir";

#if DEBUG
    internal static bool AllowDataDirectoryOverride { get; set; } = true;
#else
    internal static bool AllowDataDirectoryOverride { get; set; }
#endif

    public static string ProgramDirectory => AppContext.BaseDirectory;

    public static string WritableRootDirectory => MsixRuntime.ResolveWritableRoot(ProgramDirectory);

    public static string LogsDirectory => Path.Combine(WritableRootDirectory, "logs");

    public static string LogFilePath => Path.Combine(LogsDirectory, "cydownload.log");

    public static string CrashLogPath => Path.Combine(LogsDirectory, "cydownload-crash.log");

    public static string TempDirectory => Path.Combine(WritableRootDirectory, "data", "tmp");

    public static string ArchiveDirectory => ActiveDataDirectoryOverride ?? Path.Combine(WritableRootDirectory, "cydownload");

    public static string DatabasePath => Path.Combine(ArchiveDirectory, "archive.db");

    public static string PoolDirectory => Path.Combine(ArchiveDirectory, "pool");

    public static string SettingsPath => Path.Combine(ArchiveDirectory, "settings.json");

    public static string GroupsPath => Path.Combine(ArchiveDirectory, "groups.json");

    internal static string? ActiveDataDirectoryOverride
    {
        get
        {
            if (!AllowDataDirectoryOverride) return null;
            return TryNormalizeOverridePath(Environment.GetEnvironmentVariable(DataDirectoryEnvVar));
        }
    }

    internal static string? TryNormalizeOverridePath(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var trimmed = raw.Trim().Trim('"');
            if (!Path.IsPathFullyQualified(trimmed)) return null;
            var full = Path.GetFullPath(trimmed);
            if (full.StartsWith(@"\\", StringComparison.Ordinal)) return null;
            return full;
        }
        catch
        {
            return null;
        }
    }

    public static bool EnsureWritableLayout(out string? errorMessage)
    {
        errorMessage = null;
        try
        {
            Directory.CreateDirectory(LogsDirectory);
            if (!WriteProbe.CanWrite(LogsDirectory))
            {
                errorMessage = $"Logs directory is not writable: {LogsDirectory}";
                return false;
            }

            Directory.CreateDirectory(ArchiveDirectory);
            if (!WriteProbe.CanWrite(ArchiveDirectory))
            {
                errorMessage = $"Archive directory is not writable: {ArchiveDirectory}";
                return false;
            }

            Directory.CreateDirectory(PoolDirectory);
            Directory.CreateDirectory(TempDirectory);
            return true;
        }
        catch (Exception ex)
        {
            errorMessage = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }
}

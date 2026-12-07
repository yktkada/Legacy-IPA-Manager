using System.IO;
using IdeviceGui.Resources;

namespace IdeviceGui.Services;

/// <summary>
/// 程序目录 / 日志 / 数据目录的唯一出口（硬约束 #7：非打包模式只写程序目录，MSIX 下写包专属 LocalState，严禁写常规用户目录）。
/// <para>
/// 非打包便携版：<c>data</c> 与 <c>logs</c> 都在 exe 同级；MSIX 打包版（包目录 <c>WindowsApps</c> 只读）：
/// 自动切到 <c>%LOCALAPPDATA%\Packages\&lt;PackageFamilyName&gt;\LocalState</c>。开发期可用环境变量
/// <c>IDEVICEGUI_DATA</c> 把**数据**目录指到项目内（避免 `dotnet clean` 删库，见 docs/10 §3.3）；
/// <b>日志目录始终跟着可写根目录</b>，不跟随该变量——崩溃日志要能在"刚部署到新机器"时也找到。
/// </para>
/// </summary>
internal static class AppPaths
{
    public const string DataDirectoryEnvVar = "IDEVICEGUI_DATA";
    public const string AllowTestDataDirArg = "--allow-test-data-dir";

#if DEBUG
    internal static bool AllowDataDirectoryOverride { get; set; } = true;
#else
    /// <summary>Release 默认禁用环境变量覆盖数据目录，仅在显式传入 <c>--allow-test-data-dir</c> 或测试宿主中开启。</summary>
    internal static bool AllowDataDirectoryOverride { get; set; }
#endif

    /// <summary>exe 所在目录（带结尾分隔符，AppContext.BaseDirectory 的语义，读取只读工具链与协议文件）。</summary>
    public static string ProgramDirectory => AppContext.BaseDirectory;

    /// <summary>应用可写根目录：非打包模式等于 <see cref="ProgramDirectory"/>；MSIX 包内等于 <c>LocalState</c>。</summary>
    public static string WritableRootDirectory => MsixRuntime.ResolveWritableRoot(ProgramDirectory);

    /// <summary><c>&lt;可写根目录&gt;\logs</c></summary>
    public static string LogsDirectory => Path.Combine(WritableRootDirectory, "logs");

    /// <summary>崩溃日志：<c>&lt;可写根目录&gt;\logs\crash.log</c>（覆盖写，只留最后一次，见 08 §3.2）。</summary>
    public static string CrashLogPath => Path.Combine(LogsDirectory, "crash.log");

    /// <summary>默认扫描根目录：<c>&lt;可写根目录&gt;\library</c>。</summary>
    public static string DefaultLibraryDirectory => Path.Combine(WritableRootDirectory, "library");

    /// <summary>
    /// 数据目录：仅在允许覆盖且为有效本地绝对路径时读 <c>IDEVICEGUI_DATA</c>，否则 <c>&lt;可写根目录&gt;\data</c>。
    /// <b>不回退到任意用户目录</b>（硬约束 #7）。
    /// </summary>
    public static string DataDirectory => ActiveDataDirectoryOverride ?? Path.Combine(WritableRootDirectory, "data");

    internal static string? ActiveDataDirectoryOverride
    {
        get
        {
            if (!AllowDataDirectoryOverride) return null;
            var overridden = Environment.GetEnvironmentVariable(DataDirectoryEnvVar);
            return TryNormalizeOverridePath(overridden);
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
            if (IsDisallowedOverridePath(full)) return null;
            return full;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsDisallowedOverridePath(string fullPath)
    {
        var normalized = Path.TrimEndingDirectorySeparator(fullPath);
        foreach (var special in new[]
        {
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.SystemX86,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
        })
        {
            var folder = Environment.GetFolderPath(special);
            if (string.IsNullOrWhiteSpace(folder)) continue;
            var specialRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (normalized.Equals(specialRoot, StringComparison.OrdinalIgnoreCase)
                || normalized.StartsWith(specialRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            var userRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(userProfile));
            if (normalized.Equals(userRoot, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    /// <summary>
    /// SQLite 的临时文件目录：<c>&lt;data&gt;\tmp</c>。
    /// <para>
    /// **不能留给系统 TEMP**（那是用户目录，违反硬约束 #7）：SQLite 在大事务 / 大结果集时会建临时文件，
    /// 默认落在 <c>%TEMP%</c>；实测 10 000 行扫描时在严格沙箱下直接抛
    /// <c>SQLITE_CANTOPEN(14) unable to open database file</c>（踩坑 C27）。
    /// 启动时把它指到程序目录，并设环境变量 <c>SQLITE_TMPDIR</c>（SQLite 会优先读它）。
    /// </para>
    /// </summary>
    public static string TempDirectory => Path.Combine(DataDirectory, "tmp");

    /// <summary>
    /// 把**本进程**的临时目录指到程序目录（<c>&lt;data&gt;\tmp</c>），供 SQLite 建临时文件用。
    /// <para>
    /// 为什么改 <c>TEMP</c>/<c>TMP</c> 而不是只设 <c>SQLITE_TMPDIR</c>：SQLite 的 Windows 后端用
    /// <c>GetTempPathW</c>，它只认 TMP/TEMP（<c>SQLITE_TMPDIR</c> 是 unix 侧的口径）；
    /// 实测只设 SQLITE_TMPDIR **无效**（10k 行扫描仍 SQLITE_CANTOPEN）。三个一起设最稳。
    /// 调用时机：**打开数据库之前**（启动自检之后）。
    /// </para>
    /// </summary>
    public static bool UseProgramTempDirectory(out string problem)
    {
        problem = "";
        try
        {
            Directory.CreateDirectory(TempDirectory);
        }
        catch (Exception ex)
        {
            problem =
                Strings.Format(nameof(Strings.App_Paths_CreateTempDirFailedFormat), TempDirectory) + Environment.NewLine +
                Strings.Format(nameof(Strings.App_Paths_ReasonFormat), ex.GetType().Name + ": " + ex.Message) +
                Environment.NewLine + Environment.NewLine +
                Strings.App_Paths_CopyRetryHint;
            return false;
        }

        if (!TryWriteProbe(TempDirectory, out var tempError))
        {
            problem =
                Strings.Format(nameof(Strings.App_Paths_WriteTempDirFailedFormat), TempDirectory) + Environment.NewLine +
                Strings.Format(nameof(Strings.App_Paths_ReasonFormat), tempError) +
                Environment.NewLine + Environment.NewLine +
                Strings.App_Paths_CopyRetryHint;
            return false;
        }

        Environment.SetEnvironmentVariable("SQLITE_TMPDIR", TempDirectory);
        Environment.SetEnvironmentVariable("TMP", TempDirectory);
        Environment.SetEnvironmentVariable("TEMP", TempDirectory);
        return true;
    }

    /// <summary>
    /// 启动自检：应用可写根目录（非打包模式为程序目录，MSIX 下为包专属 LocalState）必须可写，
    /// 否则提示用户、<b>不静默回退到常规用户目录</b>（docs/10 §3.3）。
    /// 返回 false 时 <paramref name="problem"/> 是给用户看的提示文本。
    /// </summary>
    public static bool EnsureWritable(out string problem)
    {
        problem = "";
        var writableRoot = WritableRootDirectory;

        try
        {
            Directory.CreateDirectory(writableRoot);
        }
        catch (Exception ex)
        {
            problem =
                Strings.App_Paths_ProgramDirUnwritableHeader + Environment.NewLine + Environment.NewLine +
                Strings.Format(nameof(Strings.App_Paths_DirectoryFormat), writableRoot) + Environment.NewLine +
                Strings.Format(nameof(Strings.App_Paths_ReasonFormat), ex.GetType().Name + ": " + ex.Message) +
                Environment.NewLine + Environment.NewLine +
                Strings.App_Paths_CopyRetryHint +
                Environment.NewLine + Strings.App_Paths_ProgramDirOnlyNote;
            return false;
        }

        if (!TryWriteProbe(writableRoot, out var programError))
        {
            problem =
                Strings.App_Paths_ProgramDirUnwritableHeader + Environment.NewLine + Environment.NewLine +
                Strings.Format(nameof(Strings.App_Paths_DirectoryFormat), writableRoot) + Environment.NewLine +
                Strings.Format(nameof(Strings.App_Paths_ReasonFormat), programError) +
                Environment.NewLine + Environment.NewLine +
                Strings.App_Paths_CopyRetryHint +
                Environment.NewLine + Strings.App_Paths_ProgramDirOnlyNote;
            return false;
        }

        try
        {
            Directory.CreateDirectory(LogsDirectory);
        }
        catch (Exception ex)
        {
            problem =
                Strings.Format(nameof(Strings.App_Paths_CreateLogsDirFailedFormat), LogsDirectory) + Environment.NewLine +
                Strings.Format(nameof(Strings.App_Paths_ReasonFormat), ex.Message) +
                Environment.NewLine + Environment.NewLine +
                Strings.App_Paths_CopyRetryHint;
            return false;
        }

        if (!TryWriteProbe(LogsDirectory, out var logError))
        {
            problem =
                Strings.Format(nameof(Strings.App_Paths_WriteLogsDirFailedFormat), LogsDirectory) + Environment.NewLine +
                Strings.Format(nameof(Strings.App_Paths_ReasonFormat), logError) +
                Environment.NewLine + Environment.NewLine +
                Strings.App_Paths_CopyRetryHint;
            return false;
        }

        // 数据目录（含 --allow-test-data-dir 覆盖目标）也必须可建可写（M8-1 / 硬约束 #7）。
        var dataDir = DataDirectory;
        try
        {
            Directory.CreateDirectory(dataDir);
        }
        catch (Exception ex)
        {
            problem =
                Strings.Format(nameof(Strings.App_Paths_CreateDataDirFailedFormat), dataDir) + Environment.NewLine +
                Strings.Format(nameof(Strings.App_Paths_ReasonFormat), ex.GetType().Name + ": " + ex.Message) +
                Environment.NewLine + Environment.NewLine +
                Strings.App_Paths_CopyRetryHint;
            return false;
        }

        if (!TryWriteProbe(dataDir, out var dataError))
        {
            problem =
                Strings.Format(nameof(Strings.App_Paths_WriteDataDirFailedFormat), dataDir) + Environment.NewLine +
                Strings.Format(nameof(Strings.App_Paths_ReasonFormat), dataError) +
                Environment.NewLine + Environment.NewLine +
                Strings.App_Paths_CopyRetryHint;
            return false;
        }

        return true;
    }

    /// <summary>在目标目录里以创建即删除语义写入 1 字节探针，用真实 IO 判断可写（比读 ACL 可靠，避免删除被静默吞掉导致假阴性）。</summary>
    internal static bool TryWriteProbe(string directory, out string error)
    {
        error = "";
        var probe = Path.Combine(directory, ".write-probe-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            using (var stream = new FileStream(
                probe,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 1,
                FileOptions.DeleteOnClose))
            {
                stream.WriteByte(0x42);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.GetType().Name + ": " + ex.Message;
            try
            {
                if (File.Exists(probe)) File.Delete(probe);
            }
            catch
            {
                // 探针清理失败不影响主流程判断
            }

            return false;
        }
    }
}

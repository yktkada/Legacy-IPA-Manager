using System.IO;
using IdeviceGui.Core;
using IdeviceShared;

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

    private sealed record OverrideCacheEntry(string? RawEnv, string? Resolved);

    private static volatile OverrideCacheEntry? _cachedOverride;

    internal static string? ActiveDataDirectoryOverride
    {
        get
        {
            if (!AllowDataDirectoryOverride) return null;
            var overridden = Environment.GetEnvironmentVariable(DataDirectoryEnvVar);
            var cached = _cachedOverride;
            if (cached is not null && string.Equals(cached.RawEnv, overridden, StringComparison.Ordinal))
                return cached.Resolved;

            var resolved = TryNormalizeOverridePath(overridden);
            _cachedOverride = new OverrideCacheEntry(overridden, resolved);
            return resolved;
        }
    }

    internal static string? TryNormalizeOverridePath(string? raw)
        => LocalPathOverride.NormalizeLocalAbsolutePathOrNull(raw);

    /// <summary>
    /// 安全拼接单级子目录或文件名到受控根目录，防止 <c>..</c>、路径分隔符或重解析点越界。
    /// </summary>
    internal static string CombineWithin(string rootDirectory, string segment)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootDirectory);
        if (string.IsNullOrWhiteSpace(segment))
            throw new ArgumentException("路径段不能为空", nameof(segment));

        if (segment is "." or ".."
            || segment.IndexOfAny(['\\', '/', ':']) >= 0
            || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException($"非法单级路径段：{segment}", nameof(segment));
        }

        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootDirectory));
        var rootWithSep = fullRoot + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(fullRoot, segment));
        if (!candidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"路径越界被拦截：{candidate}");

        var rootState = PathBoundary.TryGetAttributes(fullRoot, out var rootAttrs, out var rootErr);
        if (rootState == PathAttributeProbeState.Present && (rootAttrs & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"根目录为重解析点：{fullRoot}");
        if (rootState == PathAttributeProbeState.Error)
            throw new InvalidOperationException($"无法验证路径重解析点：{rootErr?.Message}", rootErr);

        var targetState = PathBoundary.TryGetAttributes(candidate, out var targetAttrs, out var targetErr);
        if (targetState == PathAttributeProbeState.Present && (targetAttrs & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"目标路径为重解析点：{candidate}");
        if (targetState == PathAttributeProbeState.Error)
            throw new InvalidOperationException($"无法验证路径重解析点：{targetErr?.Message}", targetErr);

        return candidate;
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
    public static bool UseProgramTempDirectory(out string problem, bool runSqliteProbe = true)
    {
        if (!TryEnsureWritableDirectory(
                TempDirectory,
                CoreText.App_Paths_CreateTempDirFailedFormat,
                CoreText.App_Paths_WriteTempDirFailedFormat,
                includeTypeInCreateReason: true,
                directoryLine: null,
                appendProgramDirNote: false,
                out problem))
        {
            return false;
        }

        var prevEnv = TempDirectoryRedirect.Apply(TempDirectory, createDirectory: false);

        if (runSqliteProbe && !TrySqliteRoundtripProbe(TempDirectory, out var sqliteError))
        {
            prevEnv.Restore();
            var header = string.Format(
                CoreText.Culture ?? System.Globalization.CultureInfo.CurrentUICulture,
                CoreText.App_Paths_WriteTempDirFailedFormat,
                TempDirectory);
            problem = BuildWriteProblem(header, directoryLine: null, sqliteError, appendProgramDirNote: false);
            return false;
        }

        return true;
    }

    /// <summary>
    /// 启动自检：应用可写根目录（非打包模式为程序目录，MSIX 下为包专属 LocalState）必须可写，
    /// 否则提示用户、<b>不静默回退到常规用户目录</b>（docs/10 §3.3）。
    /// 返回 false 时 <paramref name="problem"/> 是给用户看的提示文本。
    /// </summary>
    public static bool EnsureWritable(out string problem)
    {
        var writableRoot = WritableRootDirectory;
        if (!TryEnsureWritableDirectory(
                writableRoot,
                CoreText.App_Paths_ProgramDirUnwritableHeader,
                CoreText.App_Paths_ProgramDirUnwritableHeader,
                includeTypeInCreateReason: true,
                directoryLine: CoreText.Format(nameof(CoreText.App_Paths_DirectoryFormat), writableRoot),
                appendProgramDirNote: true,
                out problem))
        {
            return false;
        }

        if (!TryEnsureWritableDirectory(
                LogsDirectory,
                CoreText.App_Paths_CreateLogsDirFailedFormat,
                CoreText.App_Paths_WriteLogsDirFailedFormat,
                includeTypeInCreateReason: false,
                directoryLine: null,
                appendProgramDirNote: false,
                out problem))
        {
            return false;
        }

        // 数据目录（含 --allow-test-data-dir 覆盖目标）也必须可建可写（M8-1 / 硬约束 #7）。
        if (!TryEnsureWritableDirectory(
                DataDirectory,
                CoreText.App_Paths_CreateDataDirFailedFormat,
                CoreText.App_Paths_WriteDataDirFailedFormat,
                includeTypeInCreateReason: true,
                directoryLine: null,
                appendProgramDirNote: false,
                out problem))
        {
            return false;
        }

        problem = "";
        return true;
    }

    private static bool TryEnsureWritableDirectory(
        string directory,
        string createHeaderOrFormat,
        string writeHeaderOrFormat,
        bool includeTypeInCreateReason,
        string? directoryLine,
        bool appendProgramDirNote,
        out string problem)
    {
        try
        {
            Directory.CreateDirectory(directory);
        }
        catch (Exception ex)
        {
            var reason = includeTypeInCreateReason ? ex.GetType().Name + ": " + ex.Message : ex.Message;
            var header = directoryLine is null
                ? string.Format(CoreText.Culture ?? System.Globalization.CultureInfo.CurrentUICulture, createHeaderOrFormat, directory)
                : createHeaderOrFormat;
            problem = BuildWriteProblem(header, directoryLine, reason, appendProgramDirNote);
            return false;
        }

        if (!TryWriteProbe(directory, out var writeError, asyncStaleCleanup: true))
        {
            var header = directoryLine is null
                ? string.Format(CoreText.Culture ?? System.Globalization.CultureInfo.CurrentUICulture, writeHeaderOrFormat, directory)
                : writeHeaderOrFormat;
            problem = BuildWriteProblem(header, directoryLine, writeError, appendProgramDirNote);
            return false;
        }

        problem = "";
        return true;
    }

    private static string BuildWriteProblem(
        string header,
        string? directoryLine,
        string reason,
        bool appendProgramDirNote)
    {
        var nl = Environment.NewLine;
        var text = directoryLine is null
            ? header + nl
            : header + nl + nl + directoryLine + nl;
        text += CoreText.Format(nameof(CoreText.App_Paths_ReasonFormat), reason) + nl + nl + CoreText.App_Paths_CopyRetryHint;
        if (appendProgramDirNote)
            text += nl + CoreText.App_Paths_ProgramDirOnlyNote;
        return text;
    }

    /// <summary>在目标目录里执行共享目录级写后删探测（建临时子目录 → 写/关文件 → 删文件 → 删子目录），覆盖仅继承目录 (CI) 的拒绝删除 ACL。</summary>
    internal static bool TryWriteProbe(string directory, out string error, bool asyncStaleCleanup = false)
    {
        var result = DirectoryWriteProbe.ProbeDirectory(directory, asyncStaleCleanup);
        if (result.Ok)
        {
            error = "";
            return true;
        }

        error = FormatProbeFailure(directory, result);
        return false;
    }

    /// <summary>用共享临时 SQLite WAL 库执行建表、写 user_version=2、提交与清理闭环探测，提前拦截目录禁止删除日志/库文件。</summary>
    internal static bool TrySqliteRoundtripProbe(string directory, out string error)
    {
        var result = SqliteWriteProbe.ProbeWalRoundtrip(directory);
        if (result.Ok)
        {
            error = "";
            return true;
        }

        error = FormatProbeFailure(directory, result);
        return false;
    }

    private static string FormatProbeFailure(string directory, WriteProbeResult result)
    {
        if (result.ErrorKind == WriteProbeErrorKind.DeleteFailed)
        {
            var target = Path.GetFileName(result.ResiduePath ?? directory);
            return CoreText.Format(
                nameof(CoreText.App_Paths_ProbeDeleteFailedFormat),
                string.IsNullOrEmpty(target) ? directory : target,
                result.FormatMessage());
        }

        return result.FormatMessage();
    }
}

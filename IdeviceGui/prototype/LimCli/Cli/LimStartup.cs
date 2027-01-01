using System.IO;
using IdeviceGui.Services;
using IdeviceShared;
using LimCli.Resources;

namespace LimCli.Cli;

/// <summary>
/// 启动环境准备（docs/21 §3/§8）：--data-dir 校验 → 程序目录可写自检 → TempDirectoryRedirect 指向 &lt;data&gt;\tmp。
/// 任何一步失败直接抛 <see cref="LimCliException"/>，绝不回退到用户 %TEMP% / AppData。
/// </summary>
internal static class LimStartup
{
    /// <summary>只读用户素材根（硬约束 #9）：任何写入（含 --data-dir）一律拒绝。</summary>
    internal const string ReadOnlyMediaRoot = @"E:\iOS游戏与程序";

    /// <summary>校验并规范化 --data-dir；空值返回 ""（使用默认 &lt;exe&gt;\data）。</summary>
    public static string ResolveDataDirectoryOverride(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var trimmed = raw.Trim().Trim('"');
        string full;
        try
        {
            full = Path.IsPathFullyQualified(trimmed)
                ? Path.GetFullPath(trimmed)
                : Path.GetFullPath(Path.Combine(Environment.CurrentDirectory, trimmed));
        }
        catch
        {
            throw InvalidDataDir(raw);
        }

        try
        {
            EnsureSafeWritePath(full, trimmed);
        }
        catch (LimCliException ex)
        {
            throw new LimCliException(ExitCodes.UsageError, "InvalidDataDir", ex.Message, ex);
        }

        if (AppPaths.TryNormalizeOverridePath(full) is null)
            throw InvalidDataDir(raw);

        return Path.TrimEndingDirectorySeparator(full);
    }

    public static bool IsUnderReadOnlyMediaRoot(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return false;
        var norm = fullPath.Trim().Replace('/', '\\');
        if (norm.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase))
            norm = @"\\" + norm[8..];
        else if (norm.StartsWith(@"\\?\", StringComparison.Ordinal)
                 || norm.StartsWith(@"\\.\", StringComparison.Ordinal)
                 || norm.StartsWith(@"\??\", StringComparison.Ordinal))
            norm = norm[4..];

        var root = Path.TrimEndingDirectorySeparator(ReadOnlyMediaRoot);
        var normalized = norm.TrimEnd('\\');
        return normalized.Equals(root, StringComparison.OrdinalIgnoreCase)
               || (normalized.Length > root.Length
                   && normalized[root.Length] == '\\'
                   && normalized.StartsWith(root, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Fail-Closed 写路径守卫：拒绝只读素材根、设备命名空间/管理共享与任意重解析点祖先。</summary>
    public static void EnsureSafeWritePath(string fullPath, string? rawForError = null)
    {
        var raw = string.IsNullOrWhiteSpace(rawForError) ? fullPath : rawForError!;
        if (IsUnderReadOnlyMediaRoot(raw)
            || IsUnderReadOnlyMediaRoot(fullPath)
            || PathBoundary.IsDeviceNamespaceOrAdminShare(raw)
            || PathBoundary.IsDeviceNamespaceOrAdminShare(fullPath)
            || PathBoundary.TryFindReparsePoint(fullPath, out _))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "ReadOnlyPath",
                Strings.Format(nameof(Strings.Err_IndexReadOnlyPath), raw));
        }
    }

    /// <summary>准备进程环境（每个命令动作执行前调用一次）。</summary>
    public static void Prepare(string? dataDirOverride)
    {
        var resolved = ResolveDataDirectoryOverride(dataDirOverride);
        AppPaths.AllowDataDirectoryOverride = true;
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, resolved.Length > 0 ? resolved : null);

        if (!AppPaths.EnsureWritable(out var problem))
            throw new LimCliException(ExitCodes.GeneralError, "DataDirectoryUnwritable", problem);

        if (!AppPaths.UseProgramTempDirectory(out problem))
            throw new LimCliException(ExitCodes.GeneralError, "DataDirectoryUnwritable", problem);
    }

    private static LimCliException InvalidDataDir(string? raw)
        => new(ExitCodes.UsageError, "InvalidDataDir", Strings.Format(nameof(Strings.Err_InvalidDataDir), raw ?? ""));
}
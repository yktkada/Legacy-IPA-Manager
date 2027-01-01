using System.IO;
using System.Security;

namespace IdeviceShared;

/// <summary>
/// 跨组件统一的本地覆盖路径校验与归一化助手（复用 <see cref="PathBoundary"/>）：
/// 拒绝空值、相对路径、UNC/设备命名空间路径、系统目录/用户目录根、只读素材盘（<c>E:\iOS游戏与程序</c>）及重解析点。
/// </summary>
public static class LocalPathOverride
{
    private const string ReadOnlyMediaRoot = @"E:\iOS游戏与程序";
    private static readonly string[] DisallowedSpecialRoots = BuildDisallowedSpecialRoots();
    private static readonly string? DisallowedUserProfileRoot = BuildUserProfileRoot();

    public static bool TryNormalizeLocalAbsolutePath(
        string? raw,
        out string normalizedPath,
        out string? errorReason)
    {
        normalizedPath = string.Empty;
        errorReason = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            errorReason = "Path is empty.";
            return false;
        }

        var trimmed = raw.Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            errorReason = "Path is empty.";
            return false;
        }

        if (PathBoundary.IsUncOrDeviceNamespacePath(trimmed))
        {
            errorReason = "UNC or device namespace path is not allowed.";
            return false;
        }

        if (!Path.IsPathFullyQualified(trimmed))
        {
            errorReason = "Relative path is not allowed; an absolute local path is required.";
            return false;
        }

        try
        {
            var full = Path.GetFullPath(trimmed);
            if (PathBoundary.IsUncOrDeviceNamespacePath(full))
            {
                errorReason = "Resolved path is a UNC or device namespace path.";
                return false;
            }

            if (IsDisallowedOverridePath(full))
            {
                errorReason = "Override path targets a disallowed system, user profile, or read-only media directory.";
                return false;
            }

            if (PathBoundary.TryFindReparsePoint(full, out _))
            {
                errorReason = "Override path contains a reparse point or cannot be verified.";
                return false;
            }

            normalizedPath = full;
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException or SecurityException)
        {
            errorReason = $"Invalid path: {ex.Message}";
            return false;
        }
    }

    public static string? NormalizeLocalAbsolutePathOrNull(string? raw)
        => TryNormalizeLocalAbsolutePath(raw, out var normalized, out _) ? normalized : null;

    public static string? GetValidatedEnvDirectory(string envVarName)
    {
        if (string.IsNullOrWhiteSpace(envVarName))
            return null;
        return NormalizeLocalAbsolutePathOrNull(Environment.GetEnvironmentVariable(envVarName));
    }

    private static string[] BuildDisallowedSpecialRoots()
    {
        var list = new List<string>(10);
        foreach (var special in new[]
        {
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
            Environment.SpecialFolder.SystemX86,
            Environment.SpecialFolder.ProgramFiles,
            Environment.SpecialFolder.ProgramFilesX86,
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.DesktopDirectory,
            Environment.SpecialFolder.MyDocuments,
        })
        {
            var folder = Environment.GetFolderPath(special);
            if (!string.IsNullOrWhiteSpace(folder))
                list.Add(Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder)));
        }

        return list.ToArray();
    }

    private static string? BuildUserProfileRoot()
    {
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrWhiteSpace(userProfile)
            ? null
            : Path.TrimEndingDirectorySeparator(Path.GetFullPath(userProfile));
    }

    private static bool IsDisallowedOverridePath(string fullPath)
    {
        var normalized = Path.TrimEndingDirectorySeparator(fullPath);
        foreach (var specialRoot in DisallowedSpecialRoots)
        {
            if (IsSameOrUnderDirectory(normalized, specialRoot))
                return true;
        }

        if (DisallowedUserProfileRoot is { } userRoot
            && IsSameOrUnderDirectory(normalized, userRoot)
            && !IsUnderPortableProgramDirectory(normalized))
        {
            return true;
        }

        if (IsSameOrUnderDirectory(normalized, ReadOnlyMediaRoot))
            return true;

        return false;
    }

    private static bool IsUnderPortableProgramDirectory(string normalizedFullPath)
    {
        var baseDir = AppContext.BaseDirectory;
        if (string.IsNullOrWhiteSpace(baseDir))
            return false;
        try
        {
            var normalizedBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir));
            return IsSameOrUnderDirectory(normalizedFullPath, normalizedBase);
        }
        catch
        {
            return false;
        }
    }

    private static bool IsSameOrUnderDirectory(string normalizedPath, string normalizedRoot)
        => normalizedPath.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase)
           || (normalizedPath.Length > normalizedRoot.Length
               && normalizedPath[normalizedRoot.Length] == Path.DirectorySeparatorChar
               && normalizedPath.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase));
}

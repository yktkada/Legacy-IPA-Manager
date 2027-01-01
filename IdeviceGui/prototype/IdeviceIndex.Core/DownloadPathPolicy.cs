using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using IdeviceShared;

namespace IdeviceIndex;

internal sealed record WriteBoundaryCheckResult(bool Ok, string NormalizedPath, string? ErrorMessage);

internal sealed record PartVerifyResult(bool Ok, string? ErrorMessage);

/// <summary>
/// 下载路径、写盘安全边界（D31）、文件名清洗（D19）、预检/后验（D15/D21）与单文件安全删除（D32）。
/// </summary>
internal static class DownloadPathPolicy
{
    public const int MaxFileNameLength = 180;
    private static readonly byte[] ZipLocalHeaderMagic = [0x50, 0x4B, 0x03, 0x04];

    private static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// 每次执行写操作前现场读取 <c>Security.AllowOutsideProgramDirWrite</c>，严禁缓存到进程生命周期（D31）。
    /// </summary>
    public static WriteBoundaryCheckResult ValidateWriteDirectory(
        string directoryPath,
        string? programDir = null,
        string? settingsPath = null)
        => ValidateWriteDirectoryCore(
            directoryPath,
            programDir,
            IndexerCoreSettings.LoadAllowOutsideProgramDirWrite(settingsPath));

    internal static WriteBoundaryCheckResult ValidateWriteDirectoryCore(
        string directoryPath,
        string? programDir,
        bool allowOutside)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return new WriteBoundaryCheckResult(false, "",
                IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_DirNotWritableFormat), "", "empty path"));
        }

        var trimmedRaw = directoryPath.Trim();
        if (PathBoundary.IsDeviceNamespaceOrAdminShare(trimmedRaw))
        {
            return new WriteBoundaryCheckResult(false, trimmedRaw,
                IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_ForbiddenSystemDirFormat), trimmedRaw));
        }

        string fullTarget;
        string fullProgramDir;
        string fullWritableRoot;
        try
        {
            fullTarget = PathBoundary.TrimTrailingSeparators(Path.GetFullPath(trimmedRaw));
            fullProgramDir = PathBoundary.TrimTrailingSeparators(Path.GetFullPath(string.IsNullOrWhiteSpace(programDir) ? AppContext.BaseDirectory : programDir));
            fullWritableRoot = PathBoundary.TrimTrailingSeparators(Path.GetFullPath(IndexerCoreSettings.GetWritableRoot(programDir)));
        }
        catch (Exception ex)
        {
            return new WriteBoundaryCheckResult(false, directoryPath,
                IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_DirNotWritableFormat), directoryPath, ex.Message));
        }

        if (PathBoundary.IsDeviceNamespaceOrAdminShare(fullTarget))
        {
            return new WriteBoundaryCheckResult(false, fullTarget,
                IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_ForbiddenSystemDirFormat), fullTarget));
        }

        // 拒绝任何目标或现有祖先路径上的 reparse point / symlink
        if (TryFindReparsePoint(fullTarget, out var reparsePath))
        {
            return new WriteBoundaryCheckResult(false, fullTarget,
                IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_ReparsePointFormat), reparsePath));
        }

        var isUnc = IsUncPath(fullTarget);
        var insideProgramDir = !isUnc &&
            (IsUnderDirectory(fullTarget, fullProgramDir) || IsUnderDirectory(fullTarget, fullWritableRoot));
        if (!isUnc && IsForbiddenSystemOrProfileRoot(fullTarget, insideProgramDir))
        {
            return new WriteBoundaryCheckResult(false, fullTarget,
                IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_ForbiddenSystemDirFormat), fullTarget));
        }

        if (!insideProgramDir && !allowOutside)
        {
            return new WriteBoundaryCheckResult(false, fullTarget,
                IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_OutsideProgramDirFormat), fullTarget));
        }

        return new WriteBoundaryCheckResult(true, fullTarget, null);
    }

    public static WriteBoundaryCheckResult EnsureWritableDirectory(
        string directoryPath,
        string? programDir = null,
        string? settingsPath = null)
    {
        var boundary = ValidateWriteDirectory(directoryPath, programDir, settingsPath);
        if (!boundary.Ok) return boundary;

        try
        {
            Directory.CreateDirectory(boundary.NormalizedPath);
            if (TryFindReparsePoint(boundary.NormalizedPath, out var reparsePath))
            {
                return new WriteBoundaryCheckResult(false, boundary.NormalizedPath,
                    IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_ReparsePointFormat), reparsePath));
            }

            var probeResult = DirectoryWriteProbe.ProbeDirectory(boundary.NormalizedPath);
            if (!probeResult.Ok)
            {
                return new WriteBoundaryCheckResult(false, boundary.NormalizedPath,
                    IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_DirNotWritableFormat), boundary.NormalizedPath, probeResult.FormatMessage()));
            }
            return boundary;
        }
        catch (Exception ex)
        {
            return new WriteBoundaryCheckResult(false, boundary.NormalizedPath,
                IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_DirNotWritableFormat), boundary.NormalizedPath, ex.Message));
        }
    }

    public static string BuildSafeFileName(string? title, string? version, string bundleId)
    {
        var safeTitle = SanitizeSegment(string.IsNullOrWhiteSpace(title) ? bundleId : title);
        if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = SanitizeSegment(bundleId);
        if (string.IsNullOrWhiteSpace(safeTitle)) safeTitle = "app";

        var safeVersion = SanitizeSegment(version);
        var safeBundle = SanitizeSegment(bundleId);
        if (string.IsNullOrWhiteSpace(safeBundle)) safeBundle = "unknown";

        var stem = string.IsNullOrWhiteSpace(safeVersion)
            ? $"{safeTitle} ({safeBundle})"
            : $"{safeTitle} {safeVersion} ({safeBundle})";

        return ClampIpaFileName(stem, suffix: "");
    }

    public static string AllocateUniqueTargetPath(
        string targetDir,
        string? title,
        string? version,
        string bundleId,
        ISet<string>? reservedPaths = null)
        => AllocateUniqueTargetPath(targetDir, title, version, bundleId, reservedPaths, isDiskPathTaken: null);

    internal static string AllocateUniqueTargetPath(
        string targetDir,
        string? title,
        string? version,
        string bundleId,
        ISet<string>? reservedPaths,
        Func<string, bool>? isDiskPathTaken)
    {
        var fullDir = Path.GetFullPath(targetDir);
        var baseName = BuildSafeFileName(title, version, bundleId);
        // 去掉 ".ipa"
        var baseStem = baseName[..^4];

        var candidate = Path.Combine(fullDir, baseName);
        if (!IsPathTaken(candidate, reservedPaths, isDiskPathTaken))
            return candidate;

        for (var i = 2; ; i++)
        {
            var suffix = $" ({i})";
            var fileName = ClampIpaFileName(baseStem, suffix);
            candidate = Path.Combine(fullDir, fileName);
            if (!IsPathTaken(candidate, reservedPaths, isDiskPathTaken))
                return candidate;
        }
    }

    public static string ResolveSessionFilePath(
        DownloadSettings settings,
        string? programDir = null,
        string? settingsPath = null)
    {
        var fullProgramDir = Path.GetFullPath(string.IsNullOrWhiteSpace(programDir) ? AppContext.BaseDirectory : programDir);
        var defaultSessionDir = IndexerCoreSettings.GetDataDirectory(fullProgramDir);

        string? candidateDir = settings.SessionDirMode switch
        {
            DownloadSettings.SessionTarget => Path.Combine(DownloadSettings.NormalizeDir(settings.Dir, DownloadSettings.DefaultDir(fullProgramDir)), ".aria2"),
            DownloadSettings.SessionCustom => settings.SessionDirCustom,
            _ => defaultSessionDir,
        };

        if (settings.SessionDirMode is DownloadSettings.SessionTarget or DownloadSettings.SessionCustom)
        {
            if (IsDriveRootOrEmpty(candidateDir))
            {
                candidateDir = defaultSessionDir;
            }
            else
            {
                var check = EnsureWritableDirectory(candidateDir!, fullProgramDir, settingsPath);
                if (!check.Ok)
                {
                    candidateDir = defaultSessionDir;
                }
                else
                {
                    return Path.Combine(check.NormalizedPath, "aria2.session");
                }
            }
        }

        Directory.CreateDirectory(defaultSessionDir);
        return Path.Combine(defaultSessionDir, "aria2.session");
    }

    public static (bool Ok, string? ErrorMessage) CheckPreDownload(
        string targetDir,
        long expectedBytes,
        DownloadSettings settings,
        string? programDir = null,
        string? settingsPath = null)
    {
        var dirCheck = EnsureWritableDirectory(targetDir, programDir, settingsPath);
        if (!dirCheck.Ok) return (false, dirCheck.ErrorMessage);

        return CheckSizeAndSpace(dirCheck.NormalizedPath, expectedBytes, expectedBytes, settings);
    }

    /// <summary>
    /// 下发给 aria2 写入前校验目标 <c>.part</c> 与 <c>.part.aria2</c> 文件本身不为目录或重解析点（防符号链接覆写）。
    /// </summary>
    public static (bool Ok, string? ErrorMessage) EnsurePartPathSafeForWrite(string partPath)
    {
        if (string.IsNullOrWhiteSpace(partPath))
            return (false, IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_NotSingleFileFormat), partPath ?? ""));

        foreach (var candidate in new[] { partPath, partPath + ".aria2" })
        {
            string full;
            try
            {
                full = Path.GetFullPath(candidate);
            }
            catch (Exception ex)
            {
                return (false, IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_DirNotWritableFormat), candidate, ex.Message));
            }

            var state = PathBoundary.TryGetAttributes(full, out var attrs, out var err);
            if (state == PathAttributeProbeState.Absent) continue;
            if (state == PathAttributeProbeState.Error)
                return (false, IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_DirNotWritableFormat), full, err?.Message ?? "stat failed"));

            if ((attrs & FileAttributes.ReparsePoint) != 0)
                return (false, IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_ReparsePointFormat), full));
            if ((attrs & FileAttributes.Directory) != 0)
                return (false, IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_NotSingleFileFormat), full));
        }

        return (true, null);
    }

    internal static (bool Ok, string? ErrorMessage) CheckSizeAndSpace(
        string normalizedTargetDir,
        long remainingBytesToWrite,
        long totalFileBytes,
        DownloadSettings settings)
    {
        if (settings.MaxFileSizeMB > 0 && totalFileBytes > 0)
        {
            var maxBytes = (long)settings.MaxFileSizeMB * 1024L * 1024L;
            if (totalFileBytes > maxBytes)
            {
                var sizeMb = Math.Max(1L, (long)Math.Ceiling(totalFileBytes / (1024.0 * 1024.0)));
                return (false, IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_MaxFileSizeFormat), sizeMb, settings.MaxFileSizeMB));
            }
        }

        var requiredBytes = Math.Max(0L, remainingBytesToWrite) + (long)settings.SpaceMarginMB * 1024L * 1024L;
        if (requiredBytes > 0)
        {
            try
            {
                var root = Path.GetPathRoot(normalizedTargetDir);
                if (!string.IsNullOrWhiteSpace(root) && !IsUncPath(normalizedTargetDir))
                {
                    var drive = new DriveInfo(root);
                    if (drive.IsReady && drive.AvailableFreeSpace < requiredBytes)
                    {
                        var deficit = requiredBytes - drive.AvailableFreeSpace;
                        return (false, IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_InsufficientSpaceFormat), FormatBytes(deficit)));
                    }
                }
            }
            catch
            {
                // 无法获取盘符空间（如虚拟路径）时不阻塞写盘已成功的目录
            }
        }

        return (true, null);
    }

    public static PartVerifyResult VerifyPartFile(
        string partPath,
        long expectedBytes,
        string? expectedSha256)
        => VerifyPartFileWithCancellation(partPath, expectedBytes, expectedSha256, CancellationToken.None);

    internal static PartVerifyResult VerifyPartFileWithCancellation(
        string partPath,
        long expectedBytes,
        string? expectedSha256,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(partPath))
            return new PartVerifyResult(false, IndexCoreText.Policy_Error_EmptyFile);

        var state = PathBoundary.TryGetAttributes(partPath, out var attrs, out _);
        if (state != PathAttributeProbeState.Present)
            return new PartVerifyResult(false, IndexCoreText.Policy_Error_EmptyFile);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
            return new PartVerifyResult(false, IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_ReparsePointFormat), partPath));
        if ((attrs & FileAttributes.Directory) != 0)
            return new PartVerifyResult(false, IndexCoreText.Policy_Error_EmptyFile);

        var info = new FileInfo(partPath);

        if (info.Length <= 0)
            return new PartVerifyResult(false, IndexCoreText.Policy_Error_EmptyFile);

        if (expectedBytes > 0 && info.Length != expectedBytes)
        {
            return new PartVerifyResult(false,
                IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_SizeMismatchFormat), expectedBytes, info.Length));
        }

        using var stream = File.OpenRead(partPath);
        Span<byte> header = stackalloc byte[4];
        var read = stream.Read(header);
        if (read < 4 || !header.SequenceEqual(ZipLocalHeaderMagic))
            return new PartVerifyResult(false, IndexCoreText.Policy_Error_InvalidZipHeader);

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            stream.Position = 0;
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                int n;
                while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    hasher.AppendData(buffer, 0, n);
                }
            }
            finally
            {
                System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }

            ct.ThrowIfCancellationRequested();
            var actual = Convert.ToHexString(hasher.GetHashAndReset());
            if (!string.Equals(actual, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                return new PartVerifyResult(false, IndexCoreText.Policy_Error_Sha256Mismatch);
        }

        return new PartVerifyResult(true, null);
    }

    /// <summary>
    /// 严格只删单个常规文件（D32），永不递归删除目录。
    /// </summary>
    public static (bool Deleted, string? ErrorMessage) TryDeleteSingleFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (false, IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_NotSingleFileFormat), path ?? ""));

        var fullPath = Path.GetFullPath(path);
        var state = PathBoundary.TryGetAttributes(fullPath, out var attrs, out var err);
        if (state == PathAttributeProbeState.Absent)
            return (false, null);
        if (state == PathAttributeProbeState.Error)
            return (false, IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_NotSingleFileFormat), $"{fullPath}: {err?.Message}"));

        if ((attrs & FileAttributes.Directory) != 0 || (attrs & FileAttributes.ReparsePoint) != 0)
            return (false, IndexCoreText.Format(nameof(IndexCoreText.Policy_Error_NotSingleFileFormat), fullPath));

        File.Delete(fullPath);
        return (true, null);
    }

    public static int CleanupExpiredPartFiles(
        string downloadDir,
        int partTtlHours,
        string? programDir = null,
        string? settingsPath = null,
        DateTime? utcNow = null)
    {
        var check = ValidateWriteDirectory(downloadDir, programDir, settingsPath);
        if (!check.Ok) return 0;
        var dirState = PathBoundary.TryGetAttributes(check.NormalizedPath, out var dirAttrs, out _);
        if (dirState != PathAttributeProbeState.Present || (dirAttrs & FileAttributes.Directory) == 0 || (dirAttrs & FileAttributes.ReparsePoint) != 0)
            return 0;

        var cutoff = (utcNow ?? DateTime.UtcNow).AddHours(-Math.Max(1, partTtlHours));
        var removed = 0;
        try
        {
            foreach (var part in Directory.EnumerateFiles(check.NormalizedPath, "*.ipa.part", SearchOption.TopDirectoryOnly))
            {
                try
                {
                    var info = new FileInfo(part);
                    if ((info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (info.LastWriteTimeUtc >= cutoff) continue;

                    var (deleted, _) = TryDeleteSingleFile(part);
                    if (deleted) removed++;
                    TryDeleteSingleFile(part + ".aria2");
                }
                catch
                {
                    // 单文件被占用时跳过，不阻塞启动
                }
            }
        }
        catch
        {
            // 启动清理失败不阻塞 UI
        }
        return removed;
    }

    internal static string FormatBytes(long bytes)
        => IdeviceShared.ByteSizeFormatter.FormatFixed1Gb2(bytes);

    internal static bool IsDiskPathTaken(string candidateIpaPath)
        => File.Exists(candidateIpaPath) || File.Exists(candidateIpaPath + ".part");

    private static bool IsPathTaken(string candidateIpaPath, ISet<string>? reservedPaths, Func<string, bool>? isDiskPathTaken)
    {
        if (reservedPaths is not null && reservedPaths.Contains(candidateIpaPath)) return true;
        return (isDiskPathTaken ?? IsDiskPathTaken)(candidateIpaPath);
    }

    internal static string ClampIpaFileName(string stem, string suffix)
    {
        const string ext = ".ipa";
        var maxStemLen = MaxFileNameLength - ext.Length - suffix.Length;
        if (maxStemLen < 1) maxStemLen = 1;

        var clampedStem = stem.Length > maxStemLen ? stem[..maxStemLen].TrimEnd(' ', '.') : stem;
        if (string.IsNullOrWhiteSpace(clampedStem)) clampedStem = "app";

        var candidateStem = clampedStem + suffix;
        if (IsReservedDeviceName(candidateStem))
        {
            var prefixed = "_" + candidateStem;
            if (prefixed.Length + ext.Length > MaxFileNameLength)
            {
                var availableForStem = Math.Max(1, MaxFileNameLength - ext.Length - suffix.Length - 1);
                var trimmed = clampedStem.Length > availableForStem ? clampedStem[..availableForStem].TrimEnd(' ', '.') : clampedStem;
                prefixed = "_" + trimmed + suffix;
            }
            candidateStem = prefixed;
        }

        return candidateStem + ext;
    }

    private static bool IsReservedDeviceName(string stem)
    {
        var dotIndex = stem.IndexOf('.');
        var root = dotIndex >= 0 ? stem[..dotIndex] : stem;
        return ReservedWindowsNames.Contains(root.Trim());
    }

    private static string SanitizeSegment(string? raw)
        => SafeFileName.SanitizeUnderscoreCollapsedSegment(raw);

    internal static bool TryFindReparsePoint(string fullPath, out string offendingPath)
        => PathBoundary.TryFindReparsePoint(fullPath, out offendingPath);

    private static bool IsDriveRootOrEmpty(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return true;
        try
        {
            var full = PathBoundary.TrimTrailingSeparators(Path.GetFullPath(dir.Trim()));
            var root = PathBoundary.TrimTrailingSeparators(Path.GetPathRoot(full) ?? "");
            return string.IsNullOrEmpty(full) || string.Equals(full, root, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return true;
        }
    }

    private static bool IsUncPath(string fullPath)
        => PathBoundary.IsUncOrDeviceNamespacePath(fullPath);

    internal static bool IsUnderDirectory(string candidate, string root)
        => PathBoundary.IsUnderDirectory(candidate, root);

    private static bool IsForbiddenSystemOrProfileRoot(string fullTarget, bool insideProgramDir)
    {
        foreach (var tempCandidate in new[]
        {
            Path.GetTempPath(),
            Environment.GetEnvironmentVariable("TEMP"),
            Environment.GetEnvironmentVariable("TMP"),
        })
        {
            if (TryNormalizeDir(tempCandidate, out var tempRoot) && IsUnderDirectory(fullTarget, tempRoot))
                return true;
        }

        if (insideProgramDir) return false;

        foreach (var folder in new[]
        {
            Environment.SpecialFolder.ApplicationData,
            Environment.SpecialFolder.LocalApplicationData,
            Environment.SpecialFolder.CommonApplicationData,
            Environment.SpecialFolder.Windows,
            Environment.SpecialFolder.System,
        })
        {
            var raw = Environment.GetFolderPath(folder);
            if (TryNormalizeDir(raw, out var protectedRoot) && IsUnderDirectory(fullTarget, protectedRoot))
                return true;
        }

        var userProfileRaw = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (TryNormalizeDir(userProfileRaw, out var userProfileRoot) &&
            string.Equals(PathBoundary.TrimTrailingSeparators(fullTarget), userProfileRoot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool TryNormalizeDir(string? raw, out string normalized)
    {
        normalized = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        try
        {
            normalized = PathBoundary.TrimTrailingSeparators(Path.GetFullPath(raw.Trim()));
            return !string.IsNullOrEmpty(normalized);
        }
        catch
        {
            return false;
        }
    }
}

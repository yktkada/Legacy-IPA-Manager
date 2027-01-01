using System.Buffers;
using System.Buffers.Binary;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace IdeviceShared;

public readonly record struct AfcRemoteEntryInfo(
    string FileType,
    long Size,
    string? LinkTarget,
    long ModifiedEpochSeconds = 0)
{
    public bool IsDirectory => string.Equals(FileType, "S_IFDIR", StringComparison.OrdinalIgnoreCase);
    public bool IsSymbolicLink => string.Equals(FileType, "S_IFLNK", StringComparison.OrdinalIgnoreCase);
    public bool IsRegularFile => string.Equals(FileType, "S_IFREG", StringComparison.OrdinalIgnoreCase);
}

public readonly record struct AfcRemoteDirResult(
    int ErrorCode,
    IReadOnlyList<string> Entries,
    bool Truncated);

/// <summary>
/// Minimal AFC remote filesystem abstraction used by <see cref="AfcBackupEngine"/>.
/// Real device implementation lives in <c>AfcHelper</c>; unit tests supply an in-memory fake.
/// </summary>
public interface IAfcRemoteFileSystem
{
    const int AfcObjectNotFound = 8;

    string Channel { get; }

    bool TryGetFileInfo(string remotePath, out AfcRemoteEntryInfo info, out int errorCode);

    AfcRemoteDirResult ReadDirectory(string remotePath);

    bool TryReadSpace(out long totalBytes, out long freeBytes, out string error);

    bool TryMakeDirectory(string remotePath, out int errorCode);

    bool TryRemovePath(string remotePath, out int errorCode);

    /// <summary>Streams a remote regular file into <paramref name="onChunk"/> using a 256 KB buffer.</summary>
    /// <remarks>
    /// <paramref name="onChunk"/> 传入的 <c>ReadOnlyMemory&lt;byte&gt;</c> 仅在本次回调同步执行期间有效：
    /// 实现方会在多次回调之间复用同一缓冲，调用方不得保存其引用或跨回调/异步延后读取，必须在回调内同步消费。
    /// </remarks>
    bool TryReadFile(string remotePath, Action<ReadOnlyMemory<byte>> onChunk, out string error);

    /// <summary>Streams data from <paramref name="source"/> into a remote regular file (overwriting if regular).</summary>
    bool TryWriteFile(string remotePath, Stream source, long expectedLength, out string error);
}

public sealed record AfcBackupOptions(
    string RemoteContainerRoot,
    string LocalOutDir,
    bool IncludeCaches,
    string BundleId,
    string AppName,
    string ShortVersion,
    string BundleVersion,
    string SourceDeviceModel,
    string SourceIosVersion,
    string SourceUdid,
    DateTime? UtcNow = null,
    long? LocalFreeBytesOverride = null,
    Action<int, long>? OnProgress = null,
    bool FlushToDisk = true);

public sealed record AfcBackupResult(
    bool Success,
    int Files,
    long Bytes,
    int SkippedLinks,
    string ManifestPath,
    string Error);

public sealed record AfcRestoreOptions(
    string RemoteContainerRoot,
    string LocalBackupDir,
    bool ClearBeforeRestore,
    string? ExpectedBundleId = null,
    Action<int, long>? OnProgress = null);

public sealed record AfcRestoreResult(
    bool Success,
    int Files,
    long Bytes,
    int SkippedLinks,
    int Cleared,
    int Verified,
    string Error);

public sealed record AfcExtractIpaOptions(
    string RemoteAppPath,
    string LocalIpaPath,
    string? RemoteContainerRoot = null,
    long? LocalFreeBytesOverride = null,
    Func<byte[], string?>? ReadBundleExecutable = null,
    Action<int, long>? OnProgress = null);

public sealed record AfcExtractIpaResult(
    bool Success,
    int Files,
    long Bytes,
    int SkippedLinks,
    string IpaPath,
    string Error);

public sealed record AfcListDirResult(
    bool Success,
    string Channel,
    string Path,
    IReadOnlyList<AfcBrowseEntry> Entries,
    bool Truncated,
    string Error);

public sealed record AfcPullPathResult(
    bool Success,
    string Channel,
    int Files,
    long Bytes,
    int SkippedLinks,
    string OutputPath,
    string Error);

/// <summary>
/// Pure backup / restore / extract-ipa workflow engine shared by <c>AfcHelper</c> and unit tests
/// (docs/19 §3–§5). All local boundary checks delegate to <see cref="PathBoundary"/> and manifest
/// persistence delegates to <see cref="AfcBackupManifest"/> (<see cref="JsonSettingsFile"/>).
/// </summary>
public static class AfcBackupEngine
{
    public const long MaxSingleRemoteFileBytes = 32L * 1024 * 1024 * 1024;
    public const long MaxTotalRemoteTransferBytes = 64L * 1024 * 1024 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private sealed record RemoteFileItem(string RelativePath, string RemotePath, long Size);
    private sealed record AppBundleFileItem(string EntryPath, string RemotePath, long Size);
    private sealed record AppBundleLinkItem(string EntryPath, string Target);

    private struct ProgressTracker(Action<int, long>? onProgress)
    {
        private int _lastFiles;
        private long _lastBytes;

        public void Report(int files, long bytes)
        {
            if (onProgress is null)
                return;
            if (files - _lastFiles >= AfcBackupContracts.ProgressFileInterval ||
                bytes - _lastBytes >= AfcBackupContracts.ProgressByteInterval)
            {
                _lastFiles = files;
                _lastBytes = bytes;
                onProgress(files, bytes);
            }
        }
    }

    public static AfcBackupResult BackupData(IAfcRemoteFileSystem fs, AfcBackupOptions options)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(options);

        if (!AfcBackupContracts.TryNormalizeRemoteAbsolutePath(options.RemoteContainerRoot, out var containerRoot))
            return FailBackup($"容器路径非法：{options.RemoteContainerRoot}");

        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(options.LocalOutDir, out var outFull, out var pathError))
            return FailBackup(pathError);

        if (!fs.TryGetFileInfo(containerRoot, out var rootInfo, out var rootErr))
            return FailBackup($"无法读取容器信息：{containerRoot}（AFC 错误码 {rootErr}）");
        if (rootInfo.IsSymbolicLink || !rootInfo.IsDirectory)
            return FailBackup($"容器路径不是有效目录（st_ifmt={rootInfo.FileType}）：{containerRoot}");

        var filesToDownload = new List<RemoteFileItem>();
        var skippedLinks = new List<AfcBackupSkippedLink>();
        long estimatedBytes = 0;

        foreach (var subdir in AfcBackupContracts.GetAllowedSubdirectories(options.IncludeCaches))
        {
            var remoteSub = AfcBackupContracts.CombineRemotePath(containerRoot, subdir);
            if (!fs.TryGetFileInfo(remoteSub, out var subInfo, out var subErr))
            {
                if (subErr == IAfcRemoteFileSystem.AfcObjectNotFound)
                    continue;
                return FailBackup($"读取子目录信息失败：{remoteSub}（AFC 错误码 {subErr}）");
            }

            if (subInfo.IsSymbolicLink)
            {
                skippedLinks.Add(new AfcBackupSkippedLink(subdir, subInfo.LinkTarget ?? ""));
                continue;
            }

            if (!subInfo.IsDirectory)
                continue;

            if (!CollectBackupFiles(
                    fs,
                    remoteSub,
                    subdir,
                    options.IncludeCaches,
                    depth: 0,
                    filesToDownload,
                    skippedLinks,
                    ref estimatedBytes,
                    out var collectError))
            {
                return FailBackup(collectError);
            }
        }

        if (!TryAddSpaceMargin(estimatedBytes, AfcBackupContracts.BackupSpaceMarginBytes, out var requiredBytes, out var marginError))
            return FailBackup(marginError);
        if (!CheckLocalFreeSpace(outFull, requiredBytes, options.LocalFreeBytesOverride, out var spaceError))
            return FailBackup(spaceError);

        var filesRoot = Path.Combine(outFull, AfcBackupContracts.FilesDirectoryName);
        var manifestPath = Path.Combine(outFull, AfcBackupContracts.ManifestFileName);
        if (PathBoundary.TryFindReparsePoint(filesRoot, out var badFilesRoot))
            return FailBackup($"拒绝写入符号链接目录：{badFilesRoot}");
        if (PathBoundary.TryFindReparsePoint(manifestPath, out var badManifest))
            return FailBackup($"拒绝写入符号链接文件：{badManifest}");

        Directory.CreateDirectory(filesRoot);

        var manifestEntries = new List<AfcBackupFileEntry>(filesToDownload.Count);
        var createdParentDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tracker = new ProgressTracker(options.OnProgress);
        var doneFiles = 0;
        long doneBytes = 0;

        foreach (var item in filesToDownload)
        {
            if (!AfcBackupContracts.TryResolveLocalPath(filesRoot, item.RelativePath, out var localPath, out var normRel))
                return FailBackup($"拒绝写入越界本地路径：{item.RelativePath}");

            if (PathBoundary.TryFindReparsePoint(localPath, filesRoot, out var offending))
                return FailBackup($"拒绝写入重解析点路径：{offending}");

            var parentDir = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrWhiteSpace(parentDir) && createdParentDirs.Add(parentDir))
                Directory.CreateDirectory(parentDir);

            var partPath = localPath + AfcBackupContracts.PartSuffix;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long fileBytes = 0;
            string? readFailure = null;
            var committed = AtomicFileWriter.WriteWithStaging(
                localPath,
                partPath,
                outStream =>
                {
                    if (!fs.TryReadFile(item.RemotePath, chunk =>
                        {
                            outStream.Write(chunk.Span);
                            hash.AppendData(chunk.Span);
                            fileBytes += chunk.Length;
                        }, out var readError))
                    {
                        readFailure = readError;
                        return false;
                    }

                    return true;
                },
                access: FileAccess.Write,
                mode: FileMode.Create,
                bufferSize: AfcBackupContracts.StreamBufferSize,
                reparseStopAtRoot: filesRoot,
                flushToDisk: options.FlushToDisk);

            if (!committed)
            {
                // 失败路径复检一次以保留原错误文案与优先级（仅在失败时执行，不在每文件热路径）。
                if (PathBoundary.TryFindReparsePoint(partPath, filesRoot, out var badPart))
                    return FailBackup($"拒绝写入重解析点临时文件：{badPart}");
                return FailBackup($"读取远端文件失败（{item.RelativePath}）：{readFailure}");
            }

            var shaHex = Convert.ToHexStringLower(hash.GetHashAndReset());
            manifestEntries.Add(new AfcBackupFileEntry(normRel, fileBytes, shaHex));
            doneFiles++;
            doneBytes += fileBytes;
            tracker.Report(doneFiles, doneBytes);
        }

        var manifest = new AfcBackupManifest
        {
            BundleId = options.BundleId ?? "",
            AppName = options.AppName ?? "",
            ShortVersion = options.ShortVersion ?? "",
            BundleVersion = options.BundleVersion ?? "",
            SourceDeviceModel = options.SourceDeviceModel ?? "",
            SourceIosVersion = options.SourceIosVersion ?? "",
            SourceUdidShort = AfcBackupNaming.ShortenUdid(options.SourceUdid),
            BackupUtc = (options.UtcNow ?? DateTime.UtcNow).ToUniversalTime().ToString("O"),
            Channel = fs.Channel,
            IncludeCaches = options.IncludeCaches,
            TotalFiles = manifestEntries.Count,
            TotalBytes = doneBytes,
            Files = manifestEntries,
            SkippedLinks = skippedLinks,
        };

        AfcBackupManifest.WriteAtomic(manifestPath, manifest);
        return new AfcBackupResult(true, manifestEntries.Count, doneBytes, skippedLinks.Count, manifestPath, "");
    }

    public static AfcRestoreResult RestoreData(IAfcRemoteFileSystem fs, AfcRestoreOptions options)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(options);

        if (!AfcBackupContracts.TryNormalizeRemoteAbsolutePath(options.RemoteContainerRoot, out var containerRoot))
            return FailRestore($"容器路径非法：{options.RemoteContainerRoot}");

        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(options.LocalBackupDir, out var backupFull, out var pathError))
            return FailRestore(pathError);

        var manifestPath = Path.Combine(backupFull, AfcBackupContracts.ManifestFileName);
        var manifestRead = AfcBackupManifest.Read(manifestPath);
        if (manifestRead.Status != AfcManifestReadStatus.Ok || manifestRead.Manifest is null)
            return FailRestore($"读取 manifest.json 失败（{manifestRead.Status}）：{manifestRead.Error?.Message ?? manifestPath}");

        var manifest = manifestRead.Manifest;
        if (!AfcBackupManifest.ValidateForRestore(manifest, out var validateError, options.ExpectedBundleId))
            return FailRestore(validateError);

        var filesRoot = Path.Combine(backupFull, AfcBackupContracts.FilesDirectoryName);
        if (PathBoundary.TryFindReparsePoint(filesRoot, backupFull, out var badRoot))
            return FailRestore($"拒绝读取重解析点目录：{badRoot}");

        // Pre-write verification of every local file before touching the device.
        var verifiedLocals = new List<(AfcBackupFileEntry Entry, string LocalPath, string NormalizedRel)>(manifest.Files.Count);
        var coveredRoots = new HashSet<string>(StringComparer.Ordinal);
        long totalWriteBytes = 0;

        foreach (var entry in manifest.Files)
        {
            if (!AfcBackupContracts.TryResolveLocalPath(filesRoot, entry.RelativePath, out var localPath, out var normRel))
                return FailRestore($"拒绝读取越界本地路径：{entry.RelativePath}");

            if (PathBoundary.TryFindReparsePoint(localPath, filesRoot, out var offending))
                return FailRestore($"拒绝读取重解析点文件：{offending}");

            if (!PathBoundary.IsPresentNonReparseFile(localPath))
                return FailRestore($"备份文件缺失或不是普通文件：{normRel}");

            var (actualSize, actualSha) = ComputeFileSha256(localPath);
            if (actualSize != entry.Size)
                return FailRestore($"备份文件大小校验失败：{normRel}（期望 {entry.Size}，实际 {actualSize}）");

            if (!string.Equals(actualSha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                return FailRestore($"备份文件 SHA-256 校验失败：{normRel}");

            verifiedLocals.Add((entry, localPath, normRel));
            totalWriteBytes += actualSize;

            var allowRoot = AfcBackupContracts.GetAllowlistRoot(normRel);
            if (allowRoot is not null)
                coveredRoots.Add(allowRoot);
        }

        // Pre-write device free space check (required bytes + 10 MB margin).
        if (!fs.TryReadSpace(out _, out var freeBytes, out var spaceErr))
            return FailRestore($"读取设备剩余空间失败：{spaceErr}");

        var requiredBytes = checked(totalWriteBytes + AfcBackupContracts.RestoreSpaceMarginBytes);
        if (freeBytes < requiredBytes)
            return FailRestore($"设备剩余空间不足：需要 {requiredBytes} 字节，可用 {freeBytes} 字节");

        if (!fs.TryGetFileInfo(containerRoot, out var rootInfo, out var rootErr))
            return FailRestore($"无法读取目标容器信息：{containerRoot}（AFC 错误码 {rootErr}）");
        if (rootInfo.IsSymbolicLink || !rootInfo.IsDirectory)
            return FailRestore($"目标容器路径不是有效目录（st_ifmt={rootInfo.FileType}）：{containerRoot}");

        var skippedLinks = 0;
        var cleared = 0;

        if (options.ClearBeforeRestore)
        {
            foreach (var subdir in AfcBackupContracts.AllAllowedSubdirectories)
            {
                if (!coveredRoots.Contains(subdir))
                    continue;

                var remoteSub = AfcBackupContracts.CombineRemotePath(containerRoot, subdir);
                if (!fs.TryGetFileInfo(remoteSub, out var subInfo, out var subErr))
                {
                    if (subErr == IAfcRemoteFileSystem.AfcObjectNotFound)
                        continue;
                    return FailRestore($"清空前检查目录失败：{remoteSub}（AFC 错误码 {subErr}）");
                }

                if (subInfo.IsSymbolicLink)
                {
                    skippedLinks++;
                    continue;
                }

                if (!subInfo.IsDirectory)
                    continue;

                if (!ClearDirectoryPreserveSymlinks(
                        fs,
                        remoteSub,
                        depth: 0,
                        deleteSelf: false,
                        ref cleared,
                        ref skippedLinks,
                        out _,
                        out var clearError))
                {
                    return FailRestore(clearError);
                }
            }
        }

        var tracker = new ProgressTracker(options.OnProgress);
        var uploadedFiles = 0;
        long uploadedBytes = 0;
        var verifyTargets = new List<(string RemotePath, AfcBackupFileEntry Entry, string NormRel)>();
        // 本次还原会话的父目录校验缓存：键为规范化 parentRel，值为是否遇到符号链接。
        var ensuredParentDirs = new Dictionary<string, bool>(StringComparer.Ordinal);

        foreach (var (entry, localPath, normRel) in verifiedLocals)
        {
            if (!AfcBackupContracts.IsAllowedRelativePath(normRel, includeCaches: true, out _))
                return FailRestore($"拒绝写入白名单外路径：{normRel}");

            var lastSlash = normRel.LastIndexOf('/');
            if (lastSlash > 0)
            {
                var parentRel = normRel[..lastSlash];
                if (!EnsureRemoteDirectorySafe(fs, containerRoot, parentRel, ensuredParentDirs, out var parentWasSymlink, out var mkdirErr))
                    return FailRestore(mkdirErr);

                if (parentWasSymlink)
                {
                    skippedLinks++;
                    continue;
                }
            }

            var remotePath = AfcBackupContracts.CombineRemotePath(containerRoot, normRel);
            if (fs.TryGetFileInfo(remotePath, out var existing, out var statErr))
            {
                if (existing.IsSymbolicLink)
                {
                    skippedLinks++;
                    continue;
                }
            }
            else if (statErr != IAfcRemoteFileSystem.AfcObjectNotFound)
            {
                return FailRestore($"检查远端目标失败：{remotePath}（AFC 错误码 {statErr}）");
            }

            using (var inStream = new FileStream(localPath, FileMode.Open, FileAccess.Read, FileShare.Read, AfcBackupContracts.StreamBufferSize))
            {
                if (!fs.TryWriteFile(remotePath, inStream, entry.Size, out var writeErr))
                    return FailRestore($"写入远端文件失败（{normRel}）：{writeErr}");
            }

            uploadedFiles++;
            uploadedBytes += entry.Size;
            tracker.Report(uploadedFiles, uploadedBytes);

            if (AfcBackupContracts.IsVerifyAfterRestoreTarget(normRel))
                verifyTargets.Add((remotePath, entry, normRel));
        }

        // Post-write readback SHA-256 verification for Preferences/*.plist and Cookies/*.
        var verifiedCount = 0;
        foreach (var (remotePath, entry, normRel) in verifyTargets)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long readBytes = 0;
            if (!fs.TryReadFile(remotePath, chunk =>
                {
                    hash.AppendData(chunk.Span);
                    readBytes += chunk.Length;
                }, out var readErr))
            {
                return FailRestore($"写后回读校验失败（{normRel}）：{readErr}");
            }

            var actualSha = Convert.ToHexStringLower(hash.GetHashAndReset());
            if (readBytes != entry.Size || !string.Equals(actualSha, entry.Sha256, StringComparison.OrdinalIgnoreCase))
                return FailRestore($"写后回读 SHA-256 不一致：{normRel}");

            verifiedCount++;
        }

        return new AfcRestoreResult(true, uploadedFiles, uploadedBytes, skippedLinks, cleared, verifiedCount, "");
    }

    public static AfcExtractIpaResult ExtractIpa(IAfcRemoteFileSystem fs, AfcExtractIpaOptions options)
    {
        ArgumentNullException.ThrowIfNull(fs);
        ArgumentNullException.ThrowIfNull(options);

        if (!AfcBackupContracts.TryNormalizeRemoteAbsolutePath(options.RemoteAppPath, out var appPath))
            return FailExtract($"应用目录路径非法：{options.RemoteAppPath}");

        var appDirName = appPath[(appPath.LastIndexOf('/') + 1)..];
        if (appDirName.Length == 0 || !appDirName.EndsWith(".app", StringComparison.OrdinalIgnoreCase))
            return FailExtract($"应用目录必须指向 .app 包：{appPath}");

        string? containerRoot = null;
        if (!string.IsNullOrWhiteSpace(options.RemoteContainerRoot))
        {
            if (!AfcBackupContracts.TryNormalizeRemoteAbsolutePath(options.RemoteContainerRoot, out var normContainer))
                return FailExtract($"容器路径非法：{options.RemoteContainerRoot}");
            containerRoot = normContainer;
        }

        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(options.LocalIpaPath, out var outIpaFull, out var pathError))
            return FailExtract(pathError);

        if (!fs.TryGetFileInfo(appPath, out var appInfo, out var appErr))
            return FailExtract($"无法读取应用目录信息：{appPath}（AFC 错误码 {appErr}）");
        if (appInfo.IsSymbolicLink)
            return FailExtract($"拒绝读取符号链接应用目录（请传入 Bundle 容器内的真实 .app 路径）：{appPath}");
        if (!appInfo.IsDirectory)
            return FailExtract($"应用路径不是目录（st_ifmt={appInfo.FileType}）：{appPath}");

        var directories = new List<string> { appDirName };
        var files = new List<AppBundleFileItem>();
        var symlinks = new List<AppBundleLinkItem>();
        var infoPlistPaths = new List<(string BundleRelativeDir, string RemotePlistPath)>();
        var skippedLinks = 0;
        long estimatedBytes = 0;

        if (!CollectAppBundleEntries(
                fs,
                appPath,
                appDirName,
                depth: 0,
                directories,
                files,
                symlinks,
                infoPlistPaths,
                ref estimatedBytes,
                out var collectErr))
        {
            return FailExtract(collectErr);
        }

        // Optional container root metadata files (iTunesMetadata.plist, iTunesArtwork).
        var rootExtras = new List<(string EntryName, string RemotePath, long Size)>();
        if (containerRoot is not null)
        {
            if (fs.TryGetFileInfo(containerRoot, out var cInfo, out _))
            {
                if (cInfo.IsSymbolicLink)
                {
                    skippedLinks++;
                }
                else if (cInfo.IsDirectory)
                {
                    foreach (var extraName in new[] { AfcBackupContracts.MetadataPlistName, AfcBackupContracts.ArtworkFileName })
                    {
                        var extraRemote = AfcBackupContracts.CombineRemotePath(containerRoot, extraName);
                        if (!fs.TryGetFileInfo(extraRemote, out var extraInfo, out _))
                            continue;
                        if (extraInfo.IsSymbolicLink)
                        {
                            skippedLinks++;
                            continue;
                        }
                        if (!extraInfo.IsRegularFile)
                            continue;
                        if (!TryAccumulateRemoteSize(extraInfo.Size, ref estimatedBytes, extraName, out var extraSize, out var sizeErr))
                            return FailExtract(sizeErr);
                        rootExtras.Add((extraName, extraRemote, extraSize));
                    }
                }
            }
        }

        if (!TryAddSpaceMargin(estimatedBytes, AfcBackupContracts.ExtractSpaceMarginBytes, out var requiredBytes, out var marginErr))
            return FailExtract(marginErr);
        if (!CheckLocalFreeSpace(outIpaFull, requiredBytes, options.LocalFreeBytesOverride, out var spaceErr))
            return FailExtract(spaceErr);

        // Identify main & extension CFBundleExecutable paths.
        var executablePaths = new HashSet<string>(StringComparer.Ordinal);
        if (options.ReadBundleExecutable is not null)
        {
            foreach (var (bundleRelDir, remotePlistPath) in infoPlistPaths)
            {
                using var ms = new MemoryStream();
                if (!fs.TryReadFile(remotePlistPath, chunk =>
                    {
                        if (ms.Length + chunk.Length <= 4 * 1024 * 1024)
                            ms.Write(chunk.Span);
                    }, out _))
                {
                    continue;
                }

                var exeName = options.ReadBundleExecutable(ms.ToArray());
                if (!string.IsNullOrWhiteSpace(exeName))
                {
                    var exeClean = exeName.Trim().Replace('\\', '/').TrimStart('/');
                    if (AfcBackupContracts.TryNormalizeRelativePath(exeClean, out var exeNorm))
                        executablePaths.Add($"{bundleRelDir}/{exeNorm}");
                }
            }
        }

        var parentDir = Path.GetDirectoryName(outIpaFull);
        if (!string.IsNullOrWhiteSpace(parentDir))
            Directory.CreateDirectory(parentDir);

        var partPath = outIpaFull + AfcBackupContracts.PartSuffix;
        var doneFiles = 0;
        long doneBytes = 0;
        var tracker = new ProgressTracker(options.OnProgress);
        string? extractError = null;

        var committed = AtomicFileWriter.WriteWithStaging(
            outIpaFull,
            partPath,
            fsOut =>
            {
                using (var archive = new ZipArchive(fsOut, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Utf8NoBom))
                {
                    // Directories under Payload/<AppName>.app/
                    foreach (var dir in directories)
                    {
                        var dirEntry = archive.CreateEntry("Payload/" + dir + "/");
                        dirEntry.ExternalAttributes = unchecked((int)AfcUnixPermissions.Directory);
                    }

                    // Symlinks inside .app bundle (if any)
                    foreach (var link in symlinks)
                    {
                        var linkEntry = archive.CreateEntry("Payload/" + link.EntryPath, CompressionLevel.NoCompression);
                        linkEntry.ExternalAttributes = unchecked((int)AfcUnixPermissions.SymbolicLink);
                        using var es = linkEntry.Open();
                        var targetBytes = Utf8NoBom.GetBytes(link.Target);
                        es.Write(targetBytes);
                    }

                    // Regular files inside .app bundle
                    foreach (var file in files)
                    {
                        var entry = archive.CreateEntry("Payload/" + file.EntryPath, CompressionLevel.Optimal);
                        var head = new byte[4];
                        var headLen = 0;
                        long fileBytes = 0;

                        using (var es = entry.Open())
                        {
                            if (!fs.TryReadFile(file.RemotePath, chunk =>
                                {
                                    if (headLen < 4)
                                    {
                                        var copy = Math.Min(4 - headLen, chunk.Length);
                                        chunk.Span[..copy].CopyTo(head.AsSpan(headLen));
                                        headLen += copy;
                                    }

                                    es.Write(chunk.Span);
                                    fileBytes += chunk.Length;
                                }, out var readErr))
                            {
                                extractError = $"读取应用文件失败（{file.EntryPath}）：{readErr}";
                                return false;
                            }
                        }

                        var attr = AfcUnixPermissions.InferFileExternalAttributes(
                            file.EntryPath,
                            executablePaths,
                            head.AsSpan(0, headLen));
                        entry.ExternalAttributes = unchecked((int)attr);

                        doneFiles++;
                        doneBytes += fileBytes;
                        tracker.Report(doneFiles, doneBytes);
                    }

                    // Top-level iTunesMetadata.plist & iTunesArtwork from container root
                    foreach (var extra in rootExtras)
                    {
                        var entry = archive.CreateEntry(extra.EntryName, CompressionLevel.Optimal);
                        entry.ExternalAttributes = unchecked((int)AfcUnixPermissions.RegularFile);
                        long fileBytes = 0;

                        using (var es = entry.Open())
                        {
                            if (!fs.TryReadFile(extra.RemotePath, chunk =>
                                {
                                    es.Write(chunk.Span);
                                    fileBytes += chunk.Length;
                                }, out var readErr))
                            {
                                extractError = $"读取容器附加文件失败（{extra.EntryName}）：{readErr}";
                                return false;
                            }
                        }

                        doneFiles++;
                        doneBytes += fileBytes;
                        tracker.Report(doneFiles, doneBytes);
                    }
                }

                // Patch ZIP Central Directory version_made_by OS byte to 3 (Unix) so Unix st_mode is honored.
                PatchZipCreateSystemToUnix(fsOut);
                return true;
            },
            access: FileAccess.ReadWrite,
            mode: FileMode.Create,
            bufferSize: AfcBackupContracts.StreamBufferSize,
            verifyStagingFile: stagingPath =>
            {
                // Quick structural check of the finished .part archive before atomic rename.
                using var check = ZipFile.OpenRead(stagingPath);
                if (check.Entries.Count == 0)
                {
                    extractError = "生成的 IPA 归档为空";
                    return false;
                }

                return true;
            },
            reparseStopAtRoot: parentDir);

        if (!committed)
        {
            // 失败路径复检一次以保留原错误文案与优先级。
            if (PathBoundary.TryFindReparsePoint(partPath, parentDir, out var badPart))
                return FailExtract($"拒绝写入重解析点临时文件：{badPart}");
            return FailExtract(extractError ?? "生成 IPA 归档失败");
        }

        return new AfcExtractIpaResult(true, doneFiles, doneBytes, skippedLinks, outIpaFull, "");
    }

    /// <summary>
    /// Updates <c>version made by</c> OS byte (offset +5) to <c>3</c> (Unix) on every Central Directory
    /// header in a standard or ZIP64 archive so installers interpret high 16 bits of <c>external_attr</c>
    /// as POSIX <c>st_mode</c>.
    /// </summary>
    public static void PatchZipCreateSystemToUnix(Stream zipStream)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        if (!zipStream.CanSeek || !zipStream.CanRead || !zipStream.CanWrite)
            throw new ArgumentException("ZIP stream must be seekable, readable, and writable.", nameof(zipStream));

        var length = zipStream.Length;
        if (length < 22)
            return;

        var searchLen = (int)Math.Min(length, 65_557);
        var tail = new byte[searchLen];
        zipStream.Position = length - searchLen;
        ReadExactly(zipStream, tail);

        var eocdIndex = -1;
        for (var i = searchLen - 22; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i, 4)) == 0x06054B50u)
            {
                eocdIndex = i;
                break;
            }
        }

        if (eocdIndex < 0)
            return;

        var cdOffset = (long)BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdIndex + 16, 4));
        var cdSize = (long)BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdIndex + 12, 4));

        // Handle ZIP64 End of Central Directory Locator if standard fields are sentinel 0xFFFFFFFF.
        if (cdOffset == uint.MaxValue || cdSize == uint.MaxValue)
        {
            var locatorIndex = eocdIndex - 20;
            if (locatorIndex < 0 ||
                BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(locatorIndex, 4)) != 0x07064B50u)
            {
                return;
            }

            var zip64EocdOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(tail.AsSpan(locatorIndex + 8, 8));
            if (zip64EocdOffset < 0 || zip64EocdOffset + 56 > length)
                return;

            var z64 = new byte[56];
            zipStream.Position = zip64EocdOffset;
            ReadExactly(zipStream, z64);
            if (BinaryPrimitives.ReadUInt32LittleEndian(z64.AsSpan(0, 4)) != 0x06064B50u)
                return;

            cdSize = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64.AsSpan(40, 8));
            cdOffset = (long)BinaryPrimitives.ReadUInt64LittleEndian(z64.AsSpan(48, 8));
        }

        if (cdOffset < 0 || cdSize <= 0 || cdOffset + cdSize > length)
            return;

        var header = new byte[46];
        var pos = cdOffset;
        var end = cdOffset + cdSize;

        while (pos + 46 <= end)
        {
            zipStream.Position = pos;
            ReadExactly(zipStream, header);
            if (BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(0, 4)) != 0x02014B50u)
                break;

            zipStream.Position = pos + 5;
            zipStream.WriteByte(AfcUnixPermissions.CreateSystemUnix);

            var nameLen = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(28, 2));
            var extraLen = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(30, 2));
            var commentLen = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(32, 2));
            pos += 46 + nameLen + extraLen + commentLen;
        }
    }

    private static bool CollectBackupFiles(
        IAfcRemoteFileSystem fs,
        string remoteDir,
        string relativeDir,
        bool includeCaches,
        int depth,
        List<RemoteFileItem> files,
        List<AfcBackupSkippedLink> skippedLinks,
        ref long estimatedBytes,
        out string error)
    {
        error = "";
        if (depth > AfcBackupContracts.MaxRecursionDepth)
        {
            error = $"目录嵌套过深（>{AfcBackupContracts.MaxRecursionDepth}）：{relativeDir}";
            return false;
        }

        var dir = fs.ReadDirectory(remoteDir);
        if (dir.ErrorCode != 0)
        {
            error = $"读取目录失败：{remoteDir}（AFC 错误码 {dir.ErrorCode}）";
            return false;
        }

        if (dir.Truncated)
        {
            error = $"目录条目数超出上限，备份已中止以防数据不完整：{relativeDir}";
            return false;
        }

        foreach (var name in dir.Entries)
        {
            if (name is "." or "..")
                continue;
            if (!AfcBackupContracts.IsSafeRemoteEntryName(name))
            {
                error = $"检测到可疑远端条目名：{name}";
                return false;
            }

            var childRel = $"{relativeDir}/{name}";
            if (!AfcBackupContracts.IsAllowedRelativePath(childRel, includeCaches, out var normRel))
            {
                error = $"远端条目越出白名单：{childRel}";
                return false;
            }

            var childRemote = AfcBackupContracts.CombineRemotePath(remoteDir, name);
            if (!fs.TryGetFileInfo(childRemote, out var info, out var statErr))
            {
                error = $"读取远端条目信息失败：{childRel}（AFC 错误码 {statErr}）";
                return false;
            }

            if (info.IsSymbolicLink)
            {
                skippedLinks.Add(new AfcBackupSkippedLink(normRel, info.LinkTarget ?? ""));
                continue;
            }

            if (info.IsDirectory)
            {
                if (!CollectBackupFiles(fs, childRemote, normRel, includeCaches, depth + 1, files, skippedLinks, ref estimatedBytes, out error))
                    return false;
            }
            else if (info.IsRegularFile)
            {
                if (!TryAccumulateRemoteSize(info.Size, ref estimatedBytes, normRel, out var size, out error))
                    return false;
                files.Add(new RemoteFileItem(normRel, childRemote, size));
            }
        }

        return true;
    }

    private static bool CollectAppBundleEntries(
        IAfcRemoteFileSystem fs,
        string remoteDir,
        string relDir,
        int depth,
        List<string> directories,
        List<AppBundleFileItem> files,
        List<AppBundleLinkItem> symlinks,
        List<(string BundleRelativeDir, string RemotePlistPath)> infoPlistPaths,
        ref long estimatedBytes,
        out string error)
    {
        error = "";
        if (depth > AfcBackupContracts.MaxRecursionDepth)
        {
            error = $"应用包目录嵌套过深（>{AfcBackupContracts.MaxRecursionDepth}）：{relDir}";
            return false;
        }

        var dir = fs.ReadDirectory(remoteDir);
        if (dir.ErrorCode != 0)
        {
            error = $"读取应用目录失败：{remoteDir}（AFC 错误码 {dir.ErrorCode}）";
            return false;
        }

        if (dir.Truncated)
        {
            error = $"应用目录条目数超出上限：{relDir}";
            return false;
        }

        foreach (var name in dir.Entries)
        {
            if (name is "." or "..")
                continue;
            if (!AfcBackupContracts.IsSafeRemoteEntryName(name))
            {
                error = $"检测到可疑应用条目名：{name}";
                return false;
            }

            var childRel = $"{relDir}/{name}";
            var childRemote = AfcBackupContracts.CombineRemotePath(remoteDir, name);
            if (!fs.TryGetFileInfo(childRemote, out var info, out var statErr))
            {
                error = $"读取应用条目信息失败：{childRel}（AFC 错误码 {statErr}）";
                return false;
            }

            if (info.IsSymbolicLink)
            {
                symlinks.Add(new AppBundleLinkItem(childRel, info.LinkTarget ?? ""));
                continue;
            }

            if (info.IsDirectory)
            {
                directories.Add(childRel);
                if (!CollectAppBundleEntries(fs, childRemote, childRel, depth + 1, directories, files, symlinks, infoPlistPaths, ref estimatedBytes, out error))
                    return false;
            }
            else if (info.IsRegularFile)
            {
                if (!TryAccumulateRemoteSize(info.Size, ref estimatedBytes, childRel, out var size, out error))
                    return false;
                files.Add(new AppBundleFileItem(childRel, childRemote, size));

                if (string.Equals(name, "Info.plist", StringComparison.OrdinalIgnoreCase) &&
                    (depth == 0 || relDir.EndsWith(".appex", StringComparison.OrdinalIgnoreCase)))
                {
                    infoPlistPaths.Add((relDir, childRemote));
                }
            }
        }

        return true;
    }

    private static bool ClearDirectoryPreserveSymlinks(
        IAfcRemoteFileSystem fs,
        string remoteDir,
        int depth,
        bool deleteSelf,
        ref int cleared,
        ref int skippedLinks,
        out bool keptSymlink,
        out string error)
    {
        keptSymlink = false;
        error = "";

        if (depth > AfcBackupContracts.MaxRecursionDepth)
        {
            error = $"清空目录嵌套过深：{remoteDir}";
            return false;
        }

        var dir = fs.ReadDirectory(remoteDir);
        if (dir.ErrorCode != 0)
        {
            if (dir.ErrorCode == IAfcRemoteFileSystem.AfcObjectNotFound)
                return true;
            error = $"清空时读取目录失败：{remoteDir}（AFC 错误码 {dir.ErrorCode}）";
            return false;
        }

        if (dir.Truncated)
        {
            error = $"清空时目录条目数超出上限：{remoteDir}";
            return false;
        }

        foreach (var name in dir.Entries)
        {
            if (name is "." or "..")
                continue;
            if (!AfcBackupContracts.IsSafeRemoteEntryName(name))
            {
                error = $"清空时遇到可疑条目名：{name}";
                return false;
            }

            var childRemote = AfcBackupContracts.CombineRemotePath(remoteDir, name);
            if (!fs.TryGetFileInfo(childRemote, out var info, out var statErr))
            {
                if (statErr == IAfcRemoteFileSystem.AfcObjectNotFound)
                    continue;
                error = $"清空时读取条目信息失败：{childRemote}（AFC 错误码 {statErr}）";
                return false;
            }

            if (info.IsSymbolicLink)
            {
                skippedLinks++;
                keptSymlink = true;
                continue;
            }

            if (info.IsDirectory)
            {
                if (!ClearDirectoryPreserveSymlinks(fs, childRemote, depth + 1, deleteSelf: true, ref cleared, ref skippedLinks, out var childKeptLink, out error))
                    return false;
                if (childKeptLink)
                    keptSymlink = true;
            }
            else
            {
                if (!fs.TryRemovePath(childRemote, out var rmErr) && rmErr != IAfcRemoteFileSystem.AfcObjectNotFound)
                {
                    error = $"删除旧文件失败：{childRemote}（AFC 错误码 {rmErr}）";
                    return false;
                }

                cleared++;
            }
        }

        if (deleteSelf && !keptSymlink)
        {
            if (!fs.TryRemovePath(remoteDir, out var rmErr) && rmErr != IAfcRemoteFileSystem.AfcObjectNotFound)
            {
                error = $"删除空目录失败：{remoteDir}（AFC 错误码 {rmErr}）";
                return false;
            }

            cleared++;
        }

        return true;
    }

    private static bool EnsureRemoteDirectorySafe(
        IAfcRemoteFileSystem fs,
        string containerRoot,
        string relativeDir,
        Dictionary<string, bool> ensuredParentDirs,
        out bool encounteredSymlink,
        out string error)
    {
        encounteredSymlink = false;
        error = "";

        // 同一还原会话内按规范化 parentRel 复用目录校验结果，避免按文件重复 AFC stat/mkdir 往返。
        // 命中符号链接缓存时仍按文件计数 skippedLinks（调用方继续 skippedLinks++/continue）。
        if (ensuredParentDirs.TryGetValue(relativeDir, out var cachedWasSymlink))
        {
            encounteredSymlink = cachedWasSymlink;
            return true;
        }

        var segments = relativeDir.Split('/');
        var startIndex = 0;
        var current = containerRoot;
        var prefix = "";

        // 缓存写入保证从根到任意已缓存前缀的链完整：找到最深的已缓存祖先前缀后只处理新增目录段。
        for (var i = 0; i < segments.Length; i++)
        {
            var candidate = prefix.Length == 0 ? segments[i] : prefix + "/" + segments[i];
            if (!ensuredParentDirs.TryGetValue(candidate, out var ancestorWasSymlink))
                break;

            if (ancestorWasSymlink)
            {
                ensuredParentDirs[relativeDir] = true;
                encounteredSymlink = true;
                return true;
            }

            startIndex = i + 1;
            current = AfcBackupContracts.CombineRemotePath(containerRoot, candidate);
            prefix = candidate;
        }

        for (var i = startIndex; i < segments.Length; i++)
        {
            prefix = prefix.Length == 0 ? segments[i] : prefix + "/" + segments[i];
            current = AfcBackupContracts.CombineRemotePath(current, segments[i]);
            if (fs.TryGetFileInfo(current, out var info, out var statErr))
            {
                if (info.IsSymbolicLink)
                {
                    ensuredParentDirs[prefix] = true;
                    if (!string.Equals(prefix, relativeDir, StringComparison.Ordinal))
                        ensuredParentDirs[relativeDir] = true;
                    encounteredSymlink = true;
                    return true;
                }

                if (!info.IsDirectory)
                {
                    error = $"远端父路径不是目录（st_ifmt={info.FileType}）：{current}";
                    return false;
                }

                ensuredParentDirs[prefix] = false;
            }
            else if (statErr == IAfcRemoteFileSystem.AfcObjectNotFound)
            {
                if (!fs.TryMakeDirectory(current, out var mkErr))
                {
                    error = $"创建远端目录失败：{current}（AFC 错误码 {mkErr}）";
                    return false;
                }

                ensuredParentDirs[prefix] = false;
            }
            else
            {
                error = $"检查远端目录失败：{current}（AFC 错误码 {statErr}）";
                return false;
            }
        }

        return true;
    }

    private static bool CheckLocalFreeSpace(
        string localPath,
        long requiredBytes,
        long? freeBytesOverride,
        out string error)
    {
        error = "";
        long freeBytes;
        if (freeBytesOverride.HasValue)
        {
            freeBytes = freeBytesOverride.Value;
        }
        else
        {
            try
            {
                var root = Path.GetPathRoot(localPath);
                if (string.IsNullOrWhiteSpace(root))
                {
                    error = $"无法确定本地磁盘根目录：{localPath}";
                    return false;
                }

                freeBytes = new DriveInfo(root).AvailableFreeSpace;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                error = $"检查本地磁盘剩余空间失败：{ex.Message}";
                return false;
            }
        }

        if (freeBytes < requiredBytes)
        {
            error = $"本地剩余空间不足：需要 {requiredBytes} 字节，可用 {freeBytes} 字节";
            return false;
        }

        return true;
    }

    private static (long Size, string Sha256) ComputeFileSha256(string path)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(AfcBackupContracts.StreamBufferSize);
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, AfcBackupContracts.StreamBufferSize);
            long total = 0;
            int read;
            while ((read = fs.Read(buffer, 0, AfcBackupContracts.StreamBufferSize)) > 0)
            {
                hash.AppendData(buffer, 0, read);
                total += read;
            }

            return (total, Convert.ToHexStringLower(hash.GetHashAndReset()));
        }
        finally
        {
            // 备份内容可能含 Preferences/Cookies 等用户数据，归还前清零，避免池化缓冲残留明文。
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    private static void ReadExactly(Stream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var n = stream.Read(buffer, offset, buffer.Length - offset);
            if (n == 0)
                throw new EndOfStreamException("Unexpected end of ZIP stream.");
            offset += n;
        }
    }

    private static bool TryAccumulateRemoteSize(
        long reportedSize,
        ref long totalBytes,
        string itemLabel,
        out long clampedSize,
        out string error)
    {
        clampedSize = reportedSize <= 0 ? 0 : reportedSize;
        if (clampedSize > MaxSingleRemoteFileBytes)
        {
            error = $"远端文件体积超出安全上限：{itemLabel}（{clampedSize} 字节）";
            return false;
        }

        if (totalBytes > MaxTotalRemoteTransferBytes - clampedSize)
        {
            error = $"远端总传输体积超出安全上限（>{MaxTotalRemoteTransferBytes} 字节）：{itemLabel}";
            return false;
        }

        totalBytes += clampedSize;
        error = "";
        return true;
    }

    private static bool TryAddSpaceMargin(
        long estimatedBytes,
        long marginBytes,
        out long requiredBytes,
        out string error)
    {
        if (estimatedBytes < 0 || marginBytes < 0 || estimatedBytes > long.MaxValue - marginBytes)
        {
            requiredBytes = long.MaxValue;
            error = $"预计所需空间超出有效范围：{estimatedBytes}";
            return false;
        }

        requiredBytes = estimatedBytes + marginBytes;
        error = "";
        return true;
    }

    public static AfcListDirResult ListDirectory(IAfcRemoteFileSystem fs, string remotePath)
    {
        ArgumentNullException.ThrowIfNull(fs);

        if (!AfcBackupContracts.TryNormalizeRemoteBrowsePath(remotePath, out var normalized))
            return new AfcListDirResult(false, fs.Channel, "", [], false, $"非法远端路径：{remotePath}");

        var dir = fs.ReadDirectory(normalized);
        if (dir.ErrorCode != 0)
            return new AfcListDirResult(false, fs.Channel, normalized, [], false, $"读取远端目录失败：{normalized}（AFC 错误码 {dir.ErrorCode}）");

        var entries = new List<AfcBrowseEntry>(dir.Entries.Count);
        foreach (var name in dir.Entries)
        {
            if (name is "." or "..")
                continue;
            if (!AfcBackupContracts.IsSafeRemoteEntryName(name))
                continue;

            var childPath = AfcBackupContracts.CombineRemotePath(normalized, name);
            if (fs.TryGetFileInfo(childPath, out var info, out _))
            {
                entries.Add(new AfcBrowseEntry(
                    Name: name,
                    RemotePath: childPath,
                    IsDirectory: info.IsDirectory,
                    IsSymbolicLink: info.IsSymbolicLink,
                    Size: info.Size > 0 ? info.Size : 0,
                    ModifiedEpochSeconds: info.ModifiedEpochSeconds > 0 ? info.ModifiedEpochSeconds : 0,
                    LinkTarget: info.LinkTarget));
            }
            else
            {
                entries.Add(new AfcBrowseEntry(
                    Name: name,
                    RemotePath: childPath,
                    IsDirectory: false,
                    IsSymbolicLink: false,
                    Size: 0,
                    ModifiedEpochSeconds: 0,
                    LinkTarget: null));
            }
        }

        entries.Sort(static (a, b) =>
        {
            var dirCmp = b.IsDirectory.CompareTo(a.IsDirectory);
            return dirCmp != 0 ? dirCmp : StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
        });

        return new AfcListDirResult(true, fs.Channel, normalized, entries, dir.Truncated, "");
    }

    public static AfcPullPathResult PullPath(
        IAfcRemoteFileSystem fs,
        string remotePath,
        string localOutputPath,
        Action<int, long>? onProgress = null,
        int maxEntries = 65536)
    {
        ArgumentNullException.ThrowIfNull(fs);

        if (maxEntries <= 0)
            return FailPull(fs.Channel, $"maxEntries 必须大于 0：{maxEntries}");

        if (!AfcBackupContracts.TryNormalizeRemoteBrowsePath(remotePath, out var normalized))
            return FailPull(fs.Channel, $"非法远端路径：{remotePath}");

        if (string.IsNullOrWhiteSpace(localOutputPath) || localOutputPath.Any(char.IsControl))
            return FailPull(fs.Channel, $"非法本地输出路径：{localOutputPath}");

        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(localOutputPath, out var outFull, out var pathError))
            return FailPull(fs.Channel, pathError);

        if (!fs.TryGetFileInfo(normalized, out var rootInfo, out var rc))
            return FailPull(fs.Channel, $"无法读取远端路径信息：{normalized}（AFC 错误码 {rc}）");

        if (rootInfo.IsSymbolicLink)
            return FailPull(fs.Channel, $"拒绝导出符号链接（不跟随链接）：{normalized}");

        if (rootInfo.IsRegularFile)
        {
            long estimatedSingle = 0;
            if (!TryAccumulateRemoteSize(rootInfo.Size, ref estimatedSingle, normalized, out _, out var sizeErr))
                return FailPull(fs.Channel, sizeErr);
            if (!TryAddSpaceMargin(estimatedSingle, AfcBackupContracts.BackupSpaceMarginBytes, out var requiredSingle, out var marginErr))
                return FailPull(fs.Channel, marginErr);
            if (!CheckLocalFreeSpace(outFull, requiredSingle, freeBytesOverride: null, out var spaceErr))
                return FailPull(fs.Channel, spaceErr);

            var parentDir = Path.GetDirectoryName(outFull);
            if (!string.IsNullOrWhiteSpace(parentDir))
                Directory.CreateDirectory(parentDir);

            var partPath = outFull + AfcBackupContracts.PartSuffix;
            long fileBytes = 0;
            string? readFailure = null;
            var committed = AtomicFileWriter.WriteWithStaging(
                outFull,
                partPath,
                outStream =>
                {
                    if (!fs.TryReadFile(normalized, chunk =>
                        {
                            outStream.Write(chunk.Span);
                            fileBytes += chunk.Length;
                        }, out var readError))
                    {
                        readFailure = readError;
                        return false;
                    }

                    return true;
                },
                access: FileAccess.Write,
                mode: FileMode.Create,
                bufferSize: AfcBackupContracts.StreamBufferSize,
                reparseStopAtRoot: parentDir);

            if (!committed)
            {
                if (PathBoundary.TryFindReparsePoint(partPath, parentDir, out var badPart))
                    return FailPull(fs.Channel, $"拒绝写入重解析点临时文件：{badPart}");
                return FailPull(fs.Channel, $"读取远端文件失败（{normalized}）：{readFailure}");
            }

            onProgress?.Invoke(1, fileBytes);
            return new AfcPullPathResult(true, fs.Channel, 1, fileBytes, 0, outFull, "");
        }

        if (!rootInfo.IsDirectory)
            return FailPull(fs.Channel, $"不支持的远端条目类型（st_ifmt={rootInfo.FileType}）：{normalized}");

        var files = new List<RemoteFileItem>();
        var dirs = new List<string>();
        var skippedLinks = 0;
        var visitedEntries = 0;
        long estimatedBytes = 0;

        if (!CollectPullEntries(
                fs,
                normalized,
                relativeDir: "",
                depth: 0,
                maxEntries,
                ref visitedEntries,
                dirs,
                files,
                ref skippedLinks,
                ref estimatedBytes,
                out var collectError))
        {
            return FailPull(fs.Channel, collectError);
        }

        if (!TryAddSpaceMargin(estimatedBytes, AfcBackupContracts.BackupSpaceMarginBytes, out var requiredBytes, out var dirMarginErr))
            return FailPull(fs.Channel, dirMarginErr);
        if (!CheckLocalFreeSpace(outFull, requiredBytes, freeBytesOverride: null, out var dirSpaceErr))
            return FailPull(fs.Channel, dirSpaceErr);

        Directory.CreateDirectory(outFull);
        foreach (var relDir in dirs)
        {
            if (!AfcBackupContracts.TryResolveLocalPath(outFull, relDir, out var localDir, out _))
                return FailPull(fs.Channel, $"拒绝创建越界本地目录：{relDir}");
            if (PathBoundary.TryFindReparsePoint(localDir, outFull, out var badDir))
                return FailPull(fs.Channel, $"拒绝写入重解析点目录：{badDir}");
            Directory.CreateDirectory(localDir);
        }

        var createdParentDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var tracker = new ProgressTracker(onProgress);
        var doneFiles = 0;
        long doneBytes = 0;

        foreach (var item in files)
        {
            if (!AfcBackupContracts.TryResolveLocalPath(outFull, item.RelativePath, out var localPath, out _))
                return FailPull(fs.Channel, $"拒绝写入越界本地路径：{item.RelativePath}");
            if (PathBoundary.TryFindReparsePoint(localPath, outFull, out var offending))
                return FailPull(fs.Channel, $"拒绝写入重解析点路径：{offending}");

            var parentDir = Path.GetDirectoryName(localPath);
            if (!string.IsNullOrWhiteSpace(parentDir) && createdParentDirs.Add(parentDir))
                Directory.CreateDirectory(parentDir);

            var partPath = localPath + AfcBackupContracts.PartSuffix;
            long fileBytes = 0;
            string? readFailure = null;
            var committed = AtomicFileWriter.WriteWithStaging(
                localPath,
                partPath,
                outStream =>
                {
                    if (!fs.TryReadFile(item.RemotePath, chunk =>
                        {
                            outStream.Write(chunk.Span);
                            fileBytes += chunk.Length;
                        }, out var readError))
                    {
                        readFailure = readError;
                        return false;
                    }

                    return true;
                },
                access: FileAccess.Write,
                mode: FileMode.Create,
                bufferSize: AfcBackupContracts.StreamBufferSize,
                reparseStopAtRoot: outFull);

            if (!committed)
            {
                if (PathBoundary.TryFindReparsePoint(partPath, outFull, out var badPart))
                    return FailPull(fs.Channel, $"拒绝写入重解析点临时文件：{badPart}");
                return FailPull(fs.Channel, $"读取远端文件失败（{item.RelativePath}）：{readFailure}");
            }

            doneFiles++;
            doneBytes += fileBytes;
            tracker.Report(doneFiles, doneBytes);
        }

        onProgress?.Invoke(doneFiles, doneBytes);
        return new AfcPullPathResult(true, fs.Channel, doneFiles, doneBytes, skippedLinks, outFull, "");
    }

    private static bool CollectPullEntries(
        IAfcRemoteFileSystem fs,
        string remoteDir,
        string relativeDir,
        int depth,
        int maxEntries,
        ref int visitedEntries,
        List<string> dirs,
        List<RemoteFileItem> files,
        ref int skippedLinks,
        ref long estimatedBytes,
        out string error)
    {
        error = "";
        if (depth > AfcBackupContracts.MaxRecursionDepth)
        {
            error = $"目录嵌套过深（>{AfcBackupContracts.MaxRecursionDepth}）：{(relativeDir.Length == 0 ? "/" : relativeDir)}";
            return false;
        }

        var dir = fs.ReadDirectory(remoteDir);
        if (dir.ErrorCode != 0)
        {
            error = $"读取远端目录失败：{remoteDir}（AFC 错误码 {dir.ErrorCode}）";
            return false;
        }

        if (dir.Truncated)
        {
            error = $"目录条目数超出上限，导出已中止以防数据不完整：{remoteDir}";
            return false;
        }

        foreach (var name in dir.Entries)
        {
            if (name is "." or "..")
                continue;
            if (!AfcBackupContracts.IsSafeRemoteEntryName(name))
            {
                error = $"检测到可疑远端条目名：{name}";
                return false;
            }

            if (++visitedEntries > maxEntries)
            {
                error = $"导出条目总数超过上限（>{maxEntries}）：{remoteDir}";
                return false;
            }

            var childRel = relativeDir.Length == 0 ? name : $"{relativeDir}/{name}";
            var childRemote = AfcBackupContracts.CombineRemotePath(remoteDir, name);
            if (!fs.TryGetFileInfo(childRemote, out var info, out var statErr))
            {
                error = $"读取远端条目信息失败：{childRel}（AFC 错误码 {statErr}）";
                return false;
            }

            if (info.IsSymbolicLink)
            {
                skippedLinks++;
                continue;
            }

            if (info.IsDirectory)
            {
                dirs.Add(childRel);
                if (!CollectPullEntries(fs, childRemote, childRel, depth + 1, maxEntries, ref visitedEntries, dirs, files, ref skippedLinks, ref estimatedBytes, out error))
                    return false;
            }
            else if (info.IsRegularFile)
            {
                if (!TryAccumulateRemoteSize(info.Size, ref estimatedBytes, childRel, out var size, out error))
                    return false;
                files.Add(new RemoteFileItem(childRel, childRemote, size));
            }
        }

        return true;
    }

    private static AfcBackupResult FailBackup(string error) => new(false, 0, 0, 0, "", error);
    private static AfcRestoreResult FailRestore(string error) => new(false, 0, 0, 0, 0, 0, error);
    private static AfcExtractIpaResult FailExtract(string error) => new(false, 0, 0, 0, "", error);
    private static AfcPullPathResult FailPull(string channel, string error) => new(false, channel, 0, 0, 0, "", error);
}

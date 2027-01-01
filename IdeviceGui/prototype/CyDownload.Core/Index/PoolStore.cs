using System.Globalization;
using System.Security.Cryptography;
using CyDownloadRefresh.Core.Diagnostics;
using IdeviceShared;
using Microsoft.Data.Sqlite;
using System.IO;

namespace CyDownloadRefresh.Core.Index;

/// <summary>把旧布局 pool 迁到内容寻址布局的结果。</summary>
public sealed record PoolMigrationResult(int Moved, int Deduped, int RowsUpdated, int RowsInserted, int Ignored);

/// <summary>
/// 资料库的**内容寻址存储**（用户口径：真实相同的文件只存一份）。
/// <para>
/// 布局：`pool/objects/&lt;sha256&gt;.deb`。同一个包从两个源下到、或不同包恰好字节相同，
/// 都只落一份文件；`archive_pool` 仍然按 (包名,版本,架构,源) 记行，多行可以指向同一个对象。
/// </para>
/// <para>
/// 旧布局（`pool/&lt;包名&gt;/&lt;版本&gt;_&lt;架构&gt;_&lt;源&gt;.deb`，以及更早的 `&lt;版本&gt;_&lt;源&gt;.deb`）由
/// <see cref="Migrate"/> 一次性搬进对象目录并回写数据库。
/// </para>
/// </summary>
public static class PoolStore
{
    public const string ObjectsFolder = "objects";
    private static readonly Lock[] ObjectWriteLocks = Enumerable.Range(0, 64).Select(_ => new Lock()).ToArray();
    private static readonly Dictionary<string, int>[] ActiveObjectPins =
        Enumerable.Range(0, ObjectWriteLocks.Length)
            .Select(_ => new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase))
            .ToArray();

    private static string NormalizeObjectKey(string fullPath)
        => Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath));

    private static int GetStripe(string normalizedKey)
        => (int)((uint)StringComparer.OrdinalIgnoreCase.GetHashCode(normalizedKey) % (uint)ObjectWriteLocks.Length);

    /// <summary>
    /// 标记对象文件正被在途写入或待落库批次持有，防止并发清理在落库前误删文件。
    /// 调用方须在 DB 落库完成或批次结束时释放返回的租约。
    /// </summary>
    public static IDisposable PinObject(string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        var key = NormalizeObjectKey(fullPath);
        var stripe = GetStripe(key);
        var objectLock = ObjectWriteLocks[stripe];
        var pins = ActiveObjectPins[stripe];
        lock (objectLock)
        {
            return CreatePinLocked(key, objectLock, pins);
        }
    }

    /// <summary>仅当文件当前存在时原子加锁并建立租约（用于缓存复用路径，关闭检查与加锁之间的竞态窗口）。</summary>
    internal static IDisposable? TryPinExistingObject(string fullPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fullPath);
        var key = NormalizeObjectKey(fullPath);
        var stripe = GetStripe(key);
        var objectLock = ObjectWriteLocks[stripe];
        var pins = ActiveObjectPins[stripe];
        lock (objectLock)
        {
            if (!File.Exists(key))
                return null;
            return CreatePinLocked(key, objectLock, pins);
        }
    }

    /// <summary>检查对象是否被在途写入/待落库批次持有；调用方必须已持有 <see cref="GetObjectLock(string)"/>。</summary>
    internal static bool IsObjectPinnedLocked(string fullPath)
    {
        var key = NormalizeObjectKey(fullPath);
        var pins = ActiveObjectPins[GetStripe(key)];
        return pins.TryGetValue(key, out var count) && count > 0;
    }

    private static IDisposable CreatePinLocked(string normalizedKey, Lock objectLock, Dictionary<string, int> pins)
    {
        pins.TryGetValue(normalizedKey, out var count);
        pins[normalizedKey] = count + 1;
        return new ObjectPinLease(normalizedKey, objectLock, pins);
    }

    private sealed class ObjectPinLease(string normalizedKey, Lock objectLock, Dictionary<string, int> pins) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            lock (objectLock)
            {
                if (!pins.TryGetValue(normalizedKey, out var count))
                    return;
                if (count <= 1)
                    pins.Remove(normalizedKey);
                else
                    pins[normalizedKey] = count - 1;
            }
        }
    }

    /// <summary>对象相对路径：`objects/&lt;sha256&gt;.deb`。</summary>
    public static string RelativePathFor(string sha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        return Path.Combine(ObjectsFolder, sha256.Trim().ToLowerInvariant() + ".deb");
    }

    public static string FullPath(string poolDirectory, string sha256)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(poolDirectory);
        return Path.Combine(poolDirectory, RelativePathFor(sha256));
    }

    public static string Sha256OfBytes(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    public static string Sha256OfFile(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    /// <summary>按规范化绝对路径取对象分片锁（供写入、迁移与清理共用，防 TOCTOU）。</summary>
    internal static Lock GetObjectLock(string fullPath)
    {
        var normalized = NormalizeObjectKey(fullPath);
        return ObjectWriteLocks[GetStripe(normalized)];
    }

    /// <summary>
    /// 写入一个对象：同 sha 已存在就不重复写（返回 Created=false）。
    /// 先写 `.part` 再改名，避免中途崩溃留下半个对象。
    /// </summary>
    public static (string RelativePath, string FullPath, bool Created) SaveObject(
        string poolDirectory,
        string sha256,
        byte[] bytes,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(poolDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        ArgumentNullException.ThrowIfNull(bytes);

        var relative = RelativePathFor(sha256);
        var full = Path.Combine(poolDirectory, relative);
        var objectLock = GetObjectLock(full);

        // M6-6：锁内只检查存在性并预留随机 .part 路径；耗时磁盘写入放在分片锁之外
        string part;
        lock (objectLock)
        {
            // 对象名是内容哈希，但"文件存在"不等于"内容正确"：长度不符说明被截断/损坏 → 重写（审查 P2-12）
            if (File.Exists(full) && new FileInfo(full).Length == bytes.Length) return (relative, full, false);
            var directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            part = $"{full}.{Guid.NewGuid():N}.part";
        }

        try
        {
            File.WriteAllBytes(part, bytes);
            cancellationToken.ThrowIfCancellationRequested();

            lock (objectLock)
            {
                if (File.Exists(full) && new FileInfo(full).Length == bytes.Length)
                {
                    TryDeleteQuiet(part);
                    return (relative, full, false);
                }

                File.Move(part, full, overwrite: true);
                return (relative, full, true);
            }
        }
        catch
        {
            TryDeleteQuiet(part);
            throw;
        }
    }

    /// <summary>
    /// M6-2/M6-6：把流式下载完成并已完成哈希/结构校验的 `.part` 文件提交到对象池（不把包体载入内存）。
    /// </summary>
    public static (string RelativePath, string FullPath, bool Created) SaveFile(
        string poolDirectory,
        string sha256,
        string sourcePartPath,
        long expectedBytes,
        CancellationToken cancellationToken = default)
        => SaveFileCore(poolDirectory, sha256, sourcePartPath, expectedBytes, acquirePin: false, out _, cancellationToken);

    /// <summary>
    /// 与 <see cref="SaveFile(string, string, string, long, CancellationToken)"/> 相同，但在释放对象分片锁之前
    /// 原子登记 pin 租约，消除落盘后至批末 <c>UpsertPool</c> 落库前被并发清理误删的窗口。
    /// </summary>
    public static (string RelativePath, string FullPath, bool Created) SaveFilePinned(
        string poolDirectory,
        string sha256,
        string sourcePartPath,
        long expectedBytes,
        out IDisposable pinLease,
        CancellationToken cancellationToken = default)
    {
        var result = SaveFileCore(poolDirectory, sha256, sourcePartPath, expectedBytes, acquirePin: true, out var lease, cancellationToken);
        pinLease = lease!;
        return result;
    }

    private static (string RelativePath, string FullPath, bool Created) SaveFileCore(
        string poolDirectory,
        string sha256,
        string sourcePartPath,
        long expectedBytes,
        bool acquirePin,
        out IDisposable? pinLease,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(poolDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(sha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePartPath);

        pinLease = null;
        var relative = RelativePathFor(sha256);
        var full = Path.Combine(poolDirectory, relative);
        var key = NormalizeObjectKey(full);
        var stripe = GetStripe(key);
        var objectLock = ObjectWriteLocks[stripe];
        var pins = ActiveObjectPins[stripe];

        cancellationToken.ThrowIfCancellationRequested();
        lock (objectLock)
        {
            if (File.Exists(full) && new FileInfo(full).Length == expectedBytes)
            {
                TryDeleteQuiet(sourcePartPath);
                if (acquirePin)
                    pinLease = CreatePinLocked(key, objectLock, pins);
                return (relative, full, false);
            }

            var directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.Move(sourcePartPath, full, overwrite: true);
            if (acquirePin)
                pinLease = CreatePinLocked(key, objectLock, pins);
            return (relative, full, true);
        }
    }

    /// <summary>
    /// M6-5：校验相对路径必须收敛于 <paramref name="rootDirectory"/> 内，且路径链不含任何重解析点。
    /// </summary>
    public static bool TryResolveConfinedUnder(string rootDirectory, string? relativePath, out string fullPath)
    {
        fullPath = "";
        if (string.IsNullOrWhiteSpace(rootDirectory) || string.IsNullOrWhiteSpace(relativePath))
            return false;

        var trimmed = relativePath.Trim();
        if (Path.IsPathRooted(trimmed) || Path.IsPathFullyQualified(trimmed))
            return false;

        try
        {
            var fullRoot = PathBoundary.TrimTrailingSeparators(Path.GetFullPath(rootDirectory));
            var candidate = Path.GetFullPath(Path.Combine(fullRoot, trimmed));
            if (string.Equals(PathBoundary.TrimTrailingSeparators(candidate), fullRoot, StringComparison.OrdinalIgnoreCase)
                || !PathBoundary.IsUnderDirectory(candidate, fullRoot))
                return false;

            // 沿目录链直接调用 GetAttributes 检查重解析点（不做 Exists 短路，防悬空符号链接漏检；R18.4-3）
            if (PathBoundary.TryFindReparsePoint(candidate, fullRoot, out _))
                return false;

            fullPath = candidate;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteQuiet(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 随机后缀 .part 清不掉或被只读/权限限制时不阻断正常路径
        }
    }

    /// <summary>
    /// 把旧布局 pool 迁移到 `objects/`：**相同内容只留一份**，并回写 `archive_pool.rel_path`。
    /// <para>
    /// 顺序很重要：先按旧 rel_path 更新已有行；没有对应行的文件（老版本留下的）再按文件名解析补登。
    /// 无法解析且库里也没有的文件保持原样并计入 <see cref="PoolMigrationResult.Ignored"/>（不删用户文件）。
    /// </para>
    /// </summary>
    public static PoolMigrationResult Migrate(
        ArchiveDatabase database,
        string poolDirectory,
        ILogSink? log = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentException.ThrowIfNullOrWhiteSpace(poolDirectory);

        var sink = log ?? NullLogSink.Instance;
        // 直接检查属性而非 Directory.Exists 短路，防止悬空符号链接/重解析点漏检（R18.4-3）
        var poolState = PathBoundary.TryGetAttributes(poolDirectory, out var attrs, out var poolErr);
        if (poolState == PathAttributeProbeState.Absent)
            return new PoolMigrationResult(0, 0, 0, 0, 0);
        if (poolState == PathAttributeProbeState.Error && poolErr is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(poolErr).Throw();
        if ((attrs & FileAttributes.Directory) == 0)
            return new PoolMigrationResult(0, 0, 0, 0, 0);
        if ((attrs & FileAttributes.ReparsePoint) != 0)
        {
            sink.Write($"[pool] 拒绝迁移符号链接或重解析点目录：{poolDirectory}");
            return new PoolMigrationResult(0, 0, 0, 0, 0);
        }

        var objectsDirectory = Path.Combine(poolDirectory, ObjectsFolder);
        Directory.CreateDirectory(objectsDirectory);

        var legacyFiles = Directory.EnumerateFiles(
                poolDirectory,
                "*.deb",
                new EnumerationOptions
                {
                    RecurseSubdirectories = true,
                    AttributesToSkip = FileAttributes.ReparsePoint,
                })
            .Where(path => !PathBoundary.IsUnderDirectory(path, objectsDirectory))
            .ToList();

        var moved = 0;
        var deduped = 0;
        var rowsUpdated = 0;
        var rowsInserted = 0;
        var ignored = 0;

        // 1. 先按库内已记录 sha256 对账悬空的旧行（上次迁移后落入 objects/ 但库未写入时可自动认领）
        database.Write(conn =>
        {
            var orphans = new List<(string OldRel, string Sha)>();
            using (var query = conn.CreateCommand())
            {
                query.CommandText = """
                    SELECT rel_path, sha256 FROM archive_pool
                    WHERE sha256 IS NOT NULL AND sha256 <> ''
                      AND rel_path NOT LIKE 'objects/%' AND rel_path NOT LIKE 'objects\%';
                    """;
                using var reader = query.ExecuteReader();
                while (reader.Read())
                {
                    orphans.Add((reader.GetString(0), reader.GetString(1)));
                }
            }

            if (orphans.Count == 0) return 0;
            using var transaction = conn.BeginTransaction();
            foreach (var orphan in orphans)
            {
                var target = FullPath(poolDirectory, orphan.Sha);
                if (!File.Exists(target)) continue;
                using var fix = conn.CreateCommand();
                fix.Transaction = transaction;
                fix.CommandText = "UPDATE archive_pool SET rel_path = $new WHERE rel_path = $old;";
                fix.Parameters.AddWithValue("$new", RelativePathFor(orphan.Sha));
                fix.Parameters.AddWithValue("$old", orphan.OldRel);
                rowsUpdated += fix.ExecuteNonQuery();
            }

            transaction.Commit();
            return 0;
        });

        if (legacyFiles.Count == 0) return new PoolMigrationResult(0, 0, rowsUpdated, 0, 0);

        // 2. 逐个旧布局文件迁移：先原子落 objects/<sha>.deb（保留源文件），再单事务写 DB，提交后才删源文件；
        //    任一步失败都可重跑续传，不丢文件也不留悬空行。
        foreach (var path in legacyFiles)
        {
            var oldRelative = Path.GetRelativePath(poolDirectory, path);
            var sha = Sha256OfFile(path);
            var target = FullPath(poolDirectory, sha);
            var relObject = RelativePathFor(sha);
            var sourceLen = new FileInfo(path).Length;

            var objectLock = GetObjectLock(target);
            var stagePart = $"{target}.{Guid.NewGuid():N}.part";
            var copiedNew = false;
            try
            {
                lock (objectLock)
                {
                    if (File.Exists(target) && new FileInfo(target).Length == sourceLen)
                    {
                        copiedNew = false;
                    }
                    else
                    {
                        File.Copy(path, stagePart, overwrite: true);
                        File.Move(stagePart, target, overwrite: true);
                        copiedNew = true;
                    }
                }
            }
            catch
            {
                TryDeleteQuiet(stagePart);
                throw;
            }

            var targetLen = new FileInfo(target).Length;
            var acquiredAt = File.GetLastWriteTimeUtc(target).ToString("O", CultureInfo.InvariantCulture);

            database.Write(conn =>
            {
                using var transaction = conn.BeginTransaction();
                using var update = conn.CreateCommand();
                update.Transaction = transaction;
                update.CommandText =
                    "UPDATE archive_pool SET rel_path = $new, sha256 = $sha WHERE rel_path = $old OR rel_path = $oldAlt;";
                update.Parameters.AddWithValue("$new", relObject);
                update.Parameters.AddWithValue("$sha", sha);
                update.Parameters.AddWithValue("$old", oldRelative);
                update.Parameters.AddWithValue("$oldAlt", oldRelative.Replace('\\', '/'));
                var updated = update.ExecuteNonQuery();
                if (updated > 0)
                {
                    rowsUpdated += updated;
                }
                else if (TryParseLegacyName(oldRelative, out var packageId, out var version, out var architecture, out var repo))
                {
                    using var insert = conn.CreateCommand();
                    insert.Transaction = transaction;
                    insert.CommandText = """
                        INSERT INTO archive_pool(package_id, version, architecture, repo, rel_path, bytes, sha256, acquired_at)
                        VALUES($pkg, $ver, $arch, $repo, $rel, $bytes, $sha, $at)
                        ON CONFLICT(package_id, version, architecture, repo) DO UPDATE SET
                            rel_path = excluded.rel_path,
                            bytes = excluded.bytes,
                            sha256 = excluded.sha256,
                            acquired_at = excluded.acquired_at;
                        """;
                    insert.Parameters.AddWithValue("$pkg", packageId);
                    insert.Parameters.AddWithValue("$ver", version);
                    insert.Parameters.AddWithValue("$arch", architecture);
                    insert.Parameters.AddWithValue("$repo", repo);
                    insert.Parameters.AddWithValue("$rel", relObject);
                    insert.Parameters.AddWithValue("$bytes", targetLen);
                    insert.Parameters.AddWithValue("$sha", sha);
                    insert.Parameters.AddWithValue("$at", acquiredAt);
                    insert.ExecuteNonQuery();
                    rowsInserted++;
                }
                else
                {
                    ignored++;
                }

                transaction.Commit();
                return 0;
            });

            if (copiedNew)
                moved++;
            else
                deduped++;

            // 只有数据库成功提交后才删掉旧路径文件
            TryDeleteQuiet(path);
        }

        // 清理空目录（旧布局的 <包名>/ 目录）
        foreach (var directory in Directory.EnumerateDirectories(poolDirectory))
        {
            if (string.Equals(directory, objectsDirectory, StringComparison.OrdinalIgnoreCase)) continue;
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
        }

        sink.Write(
            $"[pool] 内容寻址迁移：移动 {moved}，去重删除 {deduped}，更新行 {rowsUpdated}，补登 {rowsInserted}，忽略 {ignored}");

        return new PoolMigrationResult(moved, deduped, rowsUpdated, rowsInserted, ignored);
    }

    /// <summary>旧布局的"架构"段判断（审查 P3-6：`1:1.2.1` 的 sanitize 产物会被误当成架构）。</summary>
    private static bool LooksLikeArchitecture(string segment)
        => segment.Equals("all", StringComparison.OrdinalIgnoreCase) ||
           segment.Contains("arm", StringComparison.OrdinalIgnoreCase) ||
           segment.Contains("amd64", StringComparison.OrdinalIgnoreCase) ||
           segment.Contains("i386", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析旧文件名：`&lt;包名&gt;/&lt;版本&gt;_&lt;架构&gt;_&lt;源&gt;.deb`（v3）或
    /// `&lt;包名&gt;/&lt;版本&gt;_&lt;源&gt;.deb`（v2，架构按 iphoneos-arm 处理）。
    /// </summary>
    internal static bool TryParseLegacyName(
        string relativePath,
        out string packageId,
        out string version,
        out string architecture,
        out string repo)
    {
        packageId = "";
        version = "";
        architecture = "";
        repo = "";

        var parts = relativePath.Replace('\\', '/').Split('/');
        if (parts.Length < 2) return false;

        var fileName = Path.GetFileNameWithoutExtension(parts[^1]);
        var segments = fileName.Split('_');
        if (segments.Length < 2) return false;

        packageId = parts[^2];
        if (packageId.Length == 0) return false;

        if (segments.Length >= 3 && LooksLikeArchitecture(segments[^2]))
        {
            repo = segments[^1];
            architecture = segments[^2];
            version = string.Join('_', segments[..^2]);
        }
        else
        {
            // v2：没有架构，文件名里只有 版本_源
            repo = segments[^1];
            architecture = "iphoneos-arm";
            version = segments[0];
        }

        return version.Length > 0 && repo.Length > 0;
    }
}


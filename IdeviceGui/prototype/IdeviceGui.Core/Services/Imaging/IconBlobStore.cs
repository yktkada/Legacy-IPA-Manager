using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using IdeviceShared;
using Microsoft.Data.Sqlite;

namespace IdeviceGui.Services.Imaging;

/// <summary>
/// 独立单文件图标缓存库（<c>&lt;程序目录&gt;\data\icons.db</c>，WAL + <c>auto_vacuum=INCREMENTAL</c>）。
/// <para>
/// 替代原先 <c>data\icons\*.png</c> 巨量散文件：消除 NTFS 簇尾浪费与逐文件 open/杀软拦截开销，
/// 并通过覆盖索引 <c>IX_IconBlobs_Meta</c> 让统计、存在性判断与孤儿/LRU 清理完全不读取 BLOB 页。
/// 与主库 <c>library.db</c> 隔离，损坏或丢失时可直接删除重建，绝不阻塞主程序。
/// </para>
/// </summary>
internal sealed class IconBlobStore : IDisposable
{
    private const int BusyTimeoutMs = SqlitePrimitives.DefaultBusyTimeoutMs;
    private const int SqliteCorrupt = 11;
    private const int SqliteNotADb = 26;
    private static readonly TimeSpan DisposeWaitTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ResetWaitTimeout = TimeSpan.FromSeconds(3);

    private static readonly ConcurrentDictionary<string, IconBlobStore> Instances =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private SqliteConnection? _writer;
    private SqliteConnection? _reader;
    // 读连接专用的已 Prepare 命令复用缓存（仅由 _readGate 保护的读路径创建/使用，生命周期与 _reader 同步释放）
    private SqliteCommand? _existsReaderCommand;
    private SqliteCommand? _readPngReaderCommand;
    private bool _schemaReady;
    private int _disposed;
    private int _useCount = 1;

    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public string DataDirectory { get; }
    public string DatabasePath { get; }

    private IconBlobStore(string dataDirectory)
    {
        DataDirectory = dataDirectory;
        DatabasePath = IconCachePaths.DatabasePath(dataDirectory);
    }

    public static IconBlobStore ForDirectory(string dataDirectory)
    {
        var normalized = NormalizeDirectory(dataDirectory);
        return Instances.GetOrAdd(normalized, static dir => new IconBlobStore(dir));
    }

    public static void CloseDirectory(string? dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory)) return;
        var normalized = NormalizeDirectory(dataDirectory);
        if (Instances.TryRemove(normalized, out var store))
            store.Dispose();
    }

    public static void CloseUnderPrefix(string? rootDirectory)
    {
        if (string.IsNullOrWhiteSpace(rootDirectory)) return;
        var prefix = NormalizeDirectory(rootDirectory);
        var prefixWithSep = prefix + Path.DirectorySeparatorChar;
        foreach (var key in Instances.Keys.ToList())
        {
            if (string.Equals(key, prefix, StringComparison.OrdinalIgnoreCase) ||
                key.StartsWith(prefixWithSep, StringComparison.OrdinalIgnoreCase))
            {
                if (Instances.TryRemove(key, out var store))
                    store.Dispose();
            }
        }
    }

    public static void CloseAll()
    {
        foreach (var key in Instances.Keys.ToList())
        {
            if (Instances.TryRemove(key, out var store))
                store.Dispose();
        }
    }

    public bool DatabaseExists => File.Exists(DatabasePath);

    public bool Exists(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || !DatabaseExists) return false;
        return ExecuteRead(conn =>
        {
            var cmd = EnsureExistsReaderCommandUnlocked(conn);
            cmd.Parameters[0].Value = key;
            return cmd.ExecuteScalar() is not null;
        }, fallback: false);
    }

    public byte[]? TryReadPng(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || !DatabaseExists) return null;
        return ExecuteRead(conn =>
        {
            var cmd = EnsureReadPngReaderCommandUnlocked(conn);
            cmd.Parameters[0].Value = key;
            return cmd.ExecuteScalar() as byte[];
        }, fallback: null);
    }

    /// <summary>
    /// 写入图标（若键已存在则忽略）。返回 <see langword="true"/> 表示新写入，<see langword="false"/> 表示已存在。
    /// </summary>
    public bool PutIfAbsent(string key, byte[] pngBytes, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(key) || pngBytes.Length == 0) return false;
        var nowUnix = new DateTimeOffset(utcNow ?? DateTime.UtcNow).ToUnixTimeSeconds();
        return ExecuteWrite(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "INSERT OR IGNORE INTO IconBlobs (Key, SizeBytes, CreatedUtc, LastUsedUtc, Png) " +
                "VALUES ($k, $sz, $created, $used, $png);";
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$sz", pngBytes.Length);
            cmd.Parameters.AddWithValue("$created", nowUnix);
            cmd.Parameters.AddWithValue("$used", nowUnix);
            cmd.Parameters.Add("$png", SqliteType.Blob).Value = pngBytes;
            return cmd.ExecuteNonQuery() > 0;
        });
    }

    /// <summary>单事务批量写入图标，返回实际新插入的条数。</summary>
    public int PutBatchIfAbsent(IReadOnlyList<(string Key, byte[] PngBytes)> items, DateTime? utcNow = null)
    {
        if (items.Count == 0) return 0;
        var nowUnix = new DateTimeOffset(utcNow ?? DateTime.UtcNow).ToUnixTimeSeconds();
        return ExecuteWrite(conn =>
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "INSERT OR IGNORE INTO IconBlobs (Key, SizeBytes, CreatedUtc, LastUsedUtc, Png) " +
                "VALUES ($k, $sz, $created, $used, $png);";
            var pKey = cmd.Parameters.Add("$k", SqliteType.Text);
            var pSize = cmd.Parameters.Add("$sz", SqliteType.Integer);
            var pCreated = cmd.Parameters.Add("$created", SqliteType.Integer);
            var pUsed = cmd.Parameters.Add("$used", SqliteType.Integer);
            var pPng = cmd.Parameters.Add("$png", SqliteType.Blob);

            var inserted = 0;
            for (var i = 0; i < items.Count; i++)
            {
                var (key, bytes) = items[i];
                if (string.IsNullOrWhiteSpace(key) || bytes.Length == 0) continue;
                pKey.Value = key;
                pSize.Value = bytes.Length;
                pCreated.Value = nowUnix;
                pUsed.Value = nowUnix;
                pPng.Value = bytes;
                inserted += cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return inserted;
        });
    }

    public void TouchIfStale(string key, TimeSpan minInterval, DateTime? utcNow = null)
    {
        if (string.IsNullOrWhiteSpace(key) || !DatabaseExists) return;
        var now = utcNow ?? DateTime.UtcNow;
        var nowUnix = new DateTimeOffset(now).ToUnixTimeSeconds();
        var cutoffUnix = new DateTimeOffset(now - minInterval).ToUnixTimeSeconds();
        ExecuteWrite(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "UPDATE IconBlobs SET LastUsedUtc = $now WHERE Key = $k AND LastUsedUtc <= $cutoff;";
            cmd.Parameters.AddWithValue("$now", nowUnix);
            cmd.Parameters.AddWithValue("$k", key);
            cmd.Parameters.AddWithValue("$cutoff", cutoffUnix);
            return cmd.ExecuteNonQuery();
        });
    }

    /// <summary>单事务批量更新命中图标的 LastUsedUtc，避免解析工作线程逐条抢写锁与逐条提交。</summary>
    public int TouchBatchIfStale(IReadOnlyList<string> keys, TimeSpan minInterval, DateTime? utcNow = null)
    {
        if (keys.Count == 0 || !DatabaseExists) return 0;
        var now = utcNow ?? DateTime.UtcNow;
        var nowUnix = new DateTimeOffset(now).ToUnixTimeSeconds();
        var cutoffUnix = new DateTimeOffset(now - minInterval).ToUnixTimeSeconds();
        return ExecuteWrite(conn =>
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText =
                "UPDATE IconBlobs SET LastUsedUtc = $now WHERE Key = $k AND LastUsedUtc <= $cutoff;";
            cmd.Parameters.AddWithValue("$now", nowUnix);
            cmd.Parameters.AddWithValue("$cutoff", cutoffUnix);
            var pKey = cmd.Parameters.Add("$k", SqliteType.Text);

            var updated = 0;
            for (var i = 0; i < keys.Count; i++)
            {
                var key = keys[i];
                if (string.IsNullOrWhiteSpace(key)) continue;
                pKey.Value = key;
                updated += cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return updated;
        });
    }

    public (int Files, long Bytes) Measure()
    {
        if (!DatabaseExists) return (0, 0);
        return ExecuteRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*), COALESCE(SUM(SizeBytes), 0) FROM IconBlobs;";
            using var reader = cmd.ExecuteReader();
            if (!reader.Read()) return (0, 0L);
            return (reader.GetInt32(0), reader.GetInt64(1));
        }, fallback: (0, 0L));
    }

    /// <summary>A11：仅通过覆盖索引统计总占用与可回收无引用图标，不触碰 PNG BLOB 页、不执行自动淘汰。</summary>
    public IconCachePaths.DiskCacheStats GetDiskStats(IReadOnlySet<string> referencedKeys)
    {
        if (!DatabaseExists) return new IconCachePaths.DiskCacheStats(0, 0, 0, 0);
        return ExecuteRead(conn =>
        {
            var totalCount = 0;
            long totalBytes = 0;
            var unrefCount = 0;
            long unrefBytes = 0;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Key, SizeBytes FROM IconBlobs;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.GetString(0);
                var sz = reader.GetInt64(1);
                totalCount++;
                totalBytes += sz;
                if (!referencedKeys.Contains(key))
                {
                    unrefCount++;
                    unrefBytes += sz;
                }
            }
            return new IconCachePaths.DiskCacheStats(totalCount, totalBytes, unrefCount, unrefBytes);
        }, fallback: new IconCachePaths.DiskCacheStats(0, 0, 0, 0));
    }

    /// <summary>A11：扫描收尾只读覆盖索引收集存活键与总字节，不自动删除任何磁盘图标。</summary>
    public IconCachePaths.CleanupSnapshotSummary MeasureAndCollectSurvivingKeys()
    {
        if (!DatabaseExists)
        {
            return new IconCachePaths.CleanupSnapshotSummary(
                false, 0, 0, 0, 0, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        return ExecuteRead(conn =>
        {
            var surviving = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Key, SizeBytes FROM IconBlobs;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                surviving.Add(reader.GetString(0));
                totalBytes += reader.GetInt64(1);
            }
            return new IconCachePaths.CleanupSnapshotSummary(true, 0, 0, 0, 0, totalBytes, surviving);
        }, fallback: new IconCachePaths.CleanupSnapshotSummary(
            false, 0, 0, 0, 0, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase)));
    }

    /// <summary>
    /// A11 + P3-27：手动淘汰无引用图标（仅删除不在 <paramref name="referencedKeys"/> 且已超过
    /// <paramref name="minAgeMinutes"/> 分钟保护窗口的条目，避免与并发扫描刚写入但尚未回写行引用的图标冲突）。
    /// </summary>
    public IconCachePaths.ManualEvictResult ManualEvictUnreferenced(
        IReadOnlySet<string> referencedKeys,
        int minAgeMinutes = 10,
        DateTime? utcNow = null)
    {
        if (!DatabaseExists) return new IconCachePaths.ManualEvictResult(0, 0, 0, 0);

        var now = utcNow ?? DateTime.UtcNow;
        var cutoffUnix = minAgeMinutes > 0
            ? new DateTimeOffset(now.AddMinutes(-minAgeMinutes)).ToUnixTimeSeconds()
            : long.MaxValue;

        return ExecuteWrite(conn =>
        {
            var toDelete = new List<string>();
            long freedBytes = 0;
            var remainingCount = 0;
            long remainingBytes = 0;

            using (var cmd = conn.CreateCommand())
            {
                // 仅读覆盖索引列，不碰 Png BLOB 页
                cmd.CommandText = "SELECT Key, SizeBytes, CreatedUtc FROM IconBlobs;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    var key = reader.GetString(0);
                    var sz = reader.GetInt64(1);
                    var createdUtc = reader.GetInt64(2);
                    if (!referencedKeys.Contains(key) && createdUtc <= cutoffUnix)
                    {
                        toDelete.Add(key);
                        freedBytes += sz;
                    }
                    else
                    {
                        remainingCount++;
                        remainingBytes += sz;
                    }
                }
            }

            if (toDelete.Count > 0)
            {
                using var tx = conn.BeginTransaction();
                using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM IconBlobs WHERE Key = $k;";
                var pKey = del.Parameters.Add("$k", SqliteType.Text);
                for (var i = 0; i < toDelete.Count; i++)
                {
                    pKey.Value = toDelete[i];
                    del.ExecuteNonQuery();
                }
                tx.Commit();
                SqlitePrimitives.ExecuteNonQuery(conn, "PRAGMA incremental_vacuum(512);");
            }

            return new IconCachePaths.ManualEvictResult(toDelete.Count, freedBytes, remainingCount, remainingBytes);
        });
    }

    public IconCachePaths.CleanupSnapshotSummary CleanupAndMeasure(
        int maxMb,
        IReadOnlySet<string> referencedKeys,
        int minAgeMinutes = 10,
        int orphanBudget = 500,
        DateTime? utcNow = null)
    {
        if (!DatabaseExists)
        {
            return new IconCachePaths.CleanupSnapshotSummary(
                false, 0, 0, 0, 0, 0, new HashSet<string>(StringComparer.OrdinalIgnoreCase));
        }

        var now = utcNow ?? DateTime.UtcNow;
        var cutoffUnix = new DateTimeOffset(now.AddMinutes(-Math.Max(0, minAgeMinutes))).ToUnixTimeSeconds();
        var limitBytes = Math.Max(1, maxMb) * 1024L * 1024L;

        return ExecuteWrite(conn =>
        {
            var entries = new List<BlobMetaEntry>();
            using (var cmd = conn.CreateCommand())
            {
                // 仅读取覆盖索引列，完全不触碰 Png BLOB 页
                cmd.CommandText = "SELECT Key, SizeBytes, CreatedUtc, LastUsedUtc FROM IconBlobs;";
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    entries.Add(new BlobMetaEntry(
                        reader.GetString(0),
                        reader.GetInt64(1),
                        reader.GetInt64(2),
                        reader.GetInt64(3)));
                }
            }

            var span = CollectionsMarshal.AsSpan(entries);
            var toDelete = new List<string>();
            var orphanRemoved = 0;
            long orphanFreed = 0;
            for (var i = 0; i < span.Length && orphanRemoved < orphanBudget; i++)
            {
                ref var entry = ref span[i];
                if (referencedKeys.Contains(entry.Key) || entry.CreatedUtc > cutoffUnix)
                    continue;
                entry.Deleted = true;
                toDelete.Add(entry.Key);
                orphanRemoved++;
                orphanFreed += entry.SizeBytes;
            }

            long totalBytes = 0;
            for (var i = 0; i < span.Length; i++)
            {
                if (!span[i].Deleted) totalBytes += span[i].SizeBytes;
            }

            var trimRemoved = 0;
            long trimFreed = 0;
            if (totalBytes > limitBytes)
            {
                // 原地按 LastUsedUtc → CreatedUtc 排序，遍历时跳过已标记删除的条目（不再复制过滤列表）
                span.Sort(static (a, b) =>
                {
                    var cmp = a.LastUsedUtc.CompareTo(b.LastUsedUtc);
                    return cmp != 0 ? cmp : a.CreatedUtc.CompareTo(b.CreatedUtc);
                });

                for (var i = 0; i < span.Length; i++)
                {
                    if (totalBytes <= limitBytes) break;
                    ref var entry = ref span[i];
                    if (entry.Deleted || referencedKeys.Contains(entry.Key)) continue;
                    entry.Deleted = true;
                    toDelete.Add(entry.Key);
                    totalBytes -= entry.SizeBytes;
                    trimRemoved++;
                    trimFreed += entry.SizeBytes;
                }
            }

            if (toDelete.Count > 0)
            {
                using var tx = conn.BeginTransaction();
                using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM IconBlobs WHERE Key = $k;";
                var pKey = del.Parameters.Add("$k", SqliteType.Text);
                for (var i = 0; i < toDelete.Count; i++)
                {
                    pKey.Value = toDelete[i];
                    del.ExecuteNonQuery();
                }
                tx.Commit();

                // 增量回收空闲页，避免只涨不缩
                SqlitePrimitives.ExecuteNonQuery(conn, "PRAGMA incremental_vacuum(256);");
            }

            var survivingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long remainingBytes = 0;
            for (var i = 0; i < span.Length; i++)
            {
                ref var entry = ref span[i];
                if (entry.Deleted) continue;
                remainingBytes += entry.SizeBytes;
                survivingKeys.Add(entry.Key);
            }

            return new IconCachePaths.CleanupSnapshotSummary(
                true, orphanRemoved, orphanFreed, trimRemoved, trimFreed, remainingBytes, survivingKeys);
        });
    }

    public (int RemovedFiles, long FreedBytes) Trim(
        int maxMb,
        IReadOnlySet<string>? referencedKeys = null)
    {
        if (!DatabaseExists) return (0, 0);
        var refs = referencedKeys ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // minAgeMinutes 设极大 + orphanBudget=0，仅执行超限 LRU 淘汰
        var summary = CleanupAndMeasure(maxMb, refs, minAgeMinutes: 0, orphanBudget: 0);
        return (summary.TrimRemoved, summary.TrimFreedBytes);
    }

    public (int RemovedFiles, long FreedBytes) CollectOrphans(
        IReadOnlySet<string> referencedKeys,
        int minAgeMinutes = 10,
        int budget = 500,
        DateTime? utcNow = null)
    {
        if (!DatabaseExists) return (0, 0);
        var summary = CleanupAndMeasure(int.MaxValue / 2048, referencedKeys, minAgeMinutes, budget, utcNow);
        return (summary.OrphanRemoved, summary.OrphanFreedBytes);
    }

    internal void SetTimestampsForTest(string key, DateTime createdUtc, DateTime lastUsedUtc)
    {
        var createdUnix = new DateTimeOffset(createdUtc).ToUnixTimeSeconds();
        var usedUnix = new DateTimeOffset(lastUsedUtc).ToUnixTimeSeconds();
        ExecuteWrite(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE IconBlobs SET CreatedUtc = $c, LastUsedUtc = $u WHERE Key = $k;";
            cmd.Parameters.AddWithValue("$c", createdUnix);
            cmd.Parameters.AddWithValue("$u", usedUnix);
            cmd.Parameters.AddWithValue("$k", key);
            return cmd.ExecuteNonQuery();
        });
    }

    private bool TryEnterUse()
    {
        while (true)
        {
            if (IsDisposed) return false;
            var current = Volatile.Read(ref _useCount);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref _useCount, current + 1, current) == current)
            {
                if (!IsDisposed)
                    return true;
                ExitUse();
                return false;
            }
        }
    }

    private void ExitUse()
    {
        if (Interlocked.Decrement(ref _useCount) == 0)
        {
            _writer?.Dispose();
            _writer = null;
            _schemaReady = false;
            DisposeReaderCommandsUnlocked();
            _reader?.Dispose();
            _reader = null;
            _writeGate.Dispose();
            _readGate.Dispose();
        }
    }

    private T ExecuteRead<T>(Func<SqliteConnection, T> action, T fallback)
    {
        if (!TryEnterUse()) return fallback;
        try
        {
            var needsReset = false;
            _readGate.Wait();
            try
            {
                if (IsDisposed) return fallback;
                try
                {
                    var conn = EnsureReaderUnlocked();
                    return action(conn);
                }
                catch (SqliteException ex) when (IsCorruption(ex))
                {
                    needsReset = true;
                }
                catch (SqliteException)
                {
                    return fallback;
                }
            }
            finally
            {
                _readGate.Release();
            }

            if (needsReset && !IsDisposed)
                ResetCorruptDatabase();

            return fallback;
        }
        finally
        {
            ExitUse();
        }
    }

    private T ExecuteWrite<T>(Func<SqliteConnection, T> action)
    {
        if (!TryEnterUse())
            throw new ObjectDisposedException(nameof(IconBlobStore));
        try
        {
            _writeGate.Wait();
            try
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                try
                {
                    var conn = EnsureWriterUnlocked();
                    return action(conn);
                }
                catch (SqliteException ex) when (IsCorruption(ex))
                {
                    var readAcquired = _readGate.Wait(ResetWaitTimeout);
                    try
                    {
                        if (readAcquired)
                        {
                            ResetCorruptDatabaseUnlocked();
                        }
                        else
                        {
                            // 读锁未释放时不要删文件（Windows 上主库仍被占用且可能破坏活跃读），也不重开同一损坏库重试
                            _writer?.Dispose();
                            _writer = null;
                            _schemaReady = false;
                            throw;
                        }
                    }
                    finally
                    {
                        if (readAcquired) _readGate.Release();
                    }

                    ObjectDisposedException.ThrowIf(IsDisposed, this);
                    var conn = EnsureWriterUnlocked();
                    return action(conn);
                }
            }
            finally
            {
                _writeGate.Release();
            }
        }
        finally
        {
            ExitUse();
        }
    }

    private SqliteConnection EnsureReaderUnlocked()
    {
        if (_reader is not null) return _reader;
        _reader = SqlitePrimitives.NewConnection(DatabasePath, SqliteOpenMode.ReadOnly, BusyTimeoutMs);
        return _reader;
    }

    private SqliteCommand EnsureExistsReaderCommandUnlocked(SqliteConnection conn)
    {
        if (_existsReaderCommand is null)
            _existsReaderCommand = PrepareReaderCommandUnlocked(conn, "SELECT 1 FROM IconBlobs WHERE Key = $k LIMIT 1;");
        return _existsReaderCommand;
    }

    private SqliteCommand EnsureReadPngReaderCommandUnlocked(SqliteConnection conn)
    {
        if (_readPngReaderCommand is null)
            _readPngReaderCommand = PrepareReaderCommandUnlocked(conn, "SELECT Png FROM IconBlobs WHERE Key = $k LIMIT 1;");
        return _readPngReaderCommand;
    }

    private static SqliteCommand PrepareReaderCommandUnlocked(SqliteConnection conn, string sql)
    {
        var cmd = conn.CreateCommand();
        try
        {
            cmd.CommandText = sql;
            cmd.Parameters.Add("$k", SqliteType.Text);
            cmd.Prepare();
            return cmd;
        }
        catch
        {
            cmd.Dispose();
            throw;
        }
    }

    /// <summary>释放读连接专用已 Prepare 命令；调用方须已持有 _readGate 或确认无活跃使用者。</summary>
    private void DisposeReaderCommandsUnlocked()
    {
        _existsReaderCommand?.Dispose();
        _existsReaderCommand = null;
        _readPngReaderCommand?.Dispose();
        _readPngReaderCommand = null;
    }

    private SqliteConnection EnsureWriterUnlocked()
    {
        if (_writer is not null && _schemaReady) return _writer;

        var dir = Path.GetDirectoryName(DatabasePath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        _writer?.Dispose();
        _writer = SqlitePrimitives.NewConnection(DatabasePath, SqliteOpenMode.ReadWriteCreate, BusyTimeoutMs);
        SqlitePrimitives.ExecuteNonQuery(_writer, "PRAGMA auto_vacuum=INCREMENTAL;");
        SqlitePrimitives.ExecuteNonQuery(_writer, "PRAGMA journal_mode=WAL;");
        SqlitePrimitives.ExecuteNonQuery(_writer, "PRAGMA synchronous=NORMAL;");
        SqlitePrimitives.ExecuteNonQuery(_writer, """
            CREATE TABLE IF NOT EXISTS IconBlobs (
                Key         TEXT PRIMARY KEY NOT NULL,
                SizeBytes   INTEGER NOT NULL,
                CreatedUtc  INTEGER NOT NULL,
                LastUsedUtc INTEGER NOT NULL,
                Png         BLOB NOT NULL
            );
            CREATE INDEX IF NOT EXISTS IX_IconBlobs_Meta
                ON IconBlobs(Key, SizeBytes, CreatedUtc, LastUsedUtc);
            """);
        _schemaReady = true;
        return _writer;
    }

    private void ResetCorruptDatabase()
    {
        if (!TryEnterUse()) return;
        try
        {
            var writeAcquired = _writeGate.Wait(ResetWaitTimeout);
            if (!writeAcquired) return;
            try
            {
                if (IsDisposed) return;
                var readAcquired = _readGate.Wait(ResetWaitTimeout);
                if (!readAcquired) return;
                try
                {
                    if (IsDisposed) return;
                    ResetCorruptDatabaseUnlocked();
                }
                finally
                {
                    _readGate.Release();
                }
            }
            finally
            {
                _writeGate.Release();
            }
        }
        finally
        {
            ExitUse();
        }
    }

    private void ResetCorruptDatabaseUnlocked()
    {
        DisposeReaderCommandsUnlocked();
        _reader?.Dispose();
        _reader = null;
        ResetWriterAndFilesUnlocked();
    }

    private void ResetWriterAndFilesUnlocked()
    {
        _writer?.Dispose();
        _writer = null;
        _schemaReady = false;

        TryDeleteFile(DatabasePath);
        TryDeleteFile(DatabasePath + "-wal");
        TryDeleteFile(DatabasePath + "-shm");
    }

    private static bool IsCorruption(SqliteException ex) =>
        ex.SqliteErrorCode is SqliteCorrupt or SqliteNotADb;

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static string NormalizeDirectory(string dataDirectory) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory));

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;

        try
        {
            // Canonical lock order: _writeGate before _readGate.
            var writeAcquired = _writeGate.Wait(DisposeWaitTimeout);
            try
            {
                if (writeAcquired)
                {
                    _writer?.Dispose();
                    _writer = null;
                    _schemaReady = false;
                }

                var readAcquired = _readGate.Wait(DisposeWaitTimeout);
                try
                {
                    if (readAcquired)
                    {
                        DisposeReaderCommandsUnlocked();
                        _reader?.Dispose();
                        _reader = null;
                    }
                }
                finally
                {
                    if (readAcquired) _readGate.Release();
                }
            }
            finally
            {
                if (writeAcquired) _writeGate.Release();
            }
        }
        finally
        {
            ExitUse();
        }
    }

    private struct BlobMetaEntry(string key, long sizeBytes, long createdUtc, long lastUsedUtc)
    {
        public string Key { get; } = key;
        public long SizeBytes { get; } = sizeBytes;
        public long CreatedUtc { get; } = createdUtc;
        public long LastUsedUtc { get; } = lastUsedUtc;
        public bool Deleted;
    }
}

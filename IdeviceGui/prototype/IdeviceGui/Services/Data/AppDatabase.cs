using System.IO;
using IdeviceShared;
using Microsoft.Data.Sqlite;

namespace IdeviceGui.Services.Data;

internal sealed record DbMaintenanceReport(
    bool Reindexed,
    bool Optimized,
    bool Checkpointed,
    bool Vacuumed,
    long FreelistPages,
    long TotalPages,
    long BytesBefore,
    long BytesAfter);

/// <summary>
/// 单库入口（docs/09 §3.1–§3.3）：<c>&lt;程序目录&gt;\data\library.db</c>，WAL +
/// <c>busy_timeout=15000</c>；**单写连接**用 <see cref="SemaphoreSlim"/> 串行化，读用独立连接。
/// <para>
/// 所有方法都是同步的（SQLite 是本地文件 IO）。调用方在后台线程里用它们，
/// **不要**在 UI 线程直接调用（硬约束 #2）。
/// </para>
/// </summary>
internal sealed class AppDatabase : IDisposable
{
    /// <summary>SQLite 忙等（用户 2026-10-30 拍板：5 s → 15 s）。</summary>
    private const int BusyTimeoutMs = 15000;

    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly SemaphoreSlim _readGate = new(1, 1);
    private SqliteConnection? _writer;
    private SqliteConnection? _reader;
    private bool _disposed;

    /// <summary>
    /// 扫描互斥：同一库同时只允许一轮扫描。两条并发扫描各自"读一遍现有行再写"，会互相看不见对方
    /// 刚插入的行，从而撞 `UX_Packages_FileId` 唯一索引（B7 补充验证实测出来后才加的）。
    /// GUI 目前只在启动时扫一次，但手动重扫（M4）双击就会触发。
    /// </summary>
    internal SemaphoreSlim ScanGate { get; } = new(1, 1);

    public string DatabasePath { get; }
    public int UserVersion { get; }
    public string JournalMode { get; }
    public int BusyTimeout { get; }
    /// <summary>若启动时检测到坏库并已自动重命名备份后重建新库，此处记录备份文件名。</summary>
    public string? RecoveredFromCorruptionBackupPath { get; }

    private AppDatabase(
        string databasePath,
        int userVersion,
        string journalMode,
        int busyTimeout,
        string? recoveredFromCorruptionBackupPath = null)
    {
        DatabasePath = databasePath;
        UserVersion = userVersion;
        JournalMode = journalMode;
        BusyTimeout = busyTimeout;
        RecoveredFromCorruptionBackupPath = recoveredFromCorruptionBackupPath;
    }

    /// <summary>打开（必要时建库）并校验 schema 版本。若检测到坏库，自动重命名备份并重建新库。</summary>
    /// <param name="deferQuickCheck">
    /// 为 true 时跳过启动期同步 <c>PRAGMA quick_check(1)</c>（约 80–110 ms/100k 库），由调用方在首屏后后台调用
    /// <see cref="RunQuickCheck"/> 补做；库头损坏/非数据库/截断仍会在 <c>journal_mode</c>/<c>user_version</c> 阶段立即触发恢复。
    /// </param>
    public static AppDatabase Open(string databasePath, Action<string>? trace = null, bool deferQuickCheck = false)
    {
        var full = Path.GetFullPath(databasePath);
        var directory = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        trace?.Invoke(
            $"AppDatabase.Open path={full} existed={File.Exists(full)} deferQuickCheck={deferQuickCheck} " +
            $"TEMP={Environment.GetEnvironmentVariable("TEMP")} TMP={Environment.GetEnvironmentVariable("TMP")} " +
            $"SQLITE_TMPDIR={Environment.GetEnvironmentVariable("SQLITE_TMPDIR")}");

        try
        {
            return OpenCore(full, recoveredBackupPath: null, trace, deferQuickCheck);
        }
        catch (Exception ex) when (IsCorruptionFailure(ex) && File.Exists(full))
        {
            trace?.Invoke($"AppDatabase.Open corrupt recovery triggered: {ex.GetType().Name}: {ex.Message}");
            SqliteConnection.ClearAllPools();
            var backupPath = BackupCorruptDatabaseFiles(full);
            return OpenCore(full, recoveredBackupPath: backupPath, trace, deferQuickCheck: false);
        }
        catch (Exception ex)
        {
            var code = ex is SqliteException se ? $" sqlite={se.SqliteErrorCode}/{se.SqliteExtendedErrorCode}" : "";
            trace?.Invoke($"AppDatabase.Open failed: {ex.GetType().Name}{code}: {ex.Message}");
            throw;
        }
    }

    /// <summary>后台补做 <c>PRAGMA quick_check(1)</c>（供启动期 <c>deferQuickCheck=true</c> 路径在首屏后调用）。</summary>
    public bool RunQuickCheck(out string detail)
    {
        try
        {
            var quick = Read(conn => Convert.ToString(Scalar(conn, "PRAGMA quick_check(1);"))?.Trim() ?? "");
            if (string.Equals(quick, "ok", StringComparison.OrdinalIgnoreCase))
            {
                detail = "ok";
                return true;
            }
            detail = string.IsNullOrEmpty(quick) ? "quick_check failed" : quick;
            return false;
        }
        catch (Exception ex)
        {
            detail = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }

    /// <summary>
    /// P2-17：延后 <c>quick_check</c> 发现坏库时的自动恢复链——
    /// 与 <see cref="Open"/> 启动期恢复保持一致：关闭原库连接、清空连接池、备份 <c>.corrupt-&lt;时间&gt;</c> 并重建新库。
    /// </summary>
    public static AppDatabase BackupAndRebuildCorrupt(AppDatabase corruptDb, Action<string>? trace = null)
    {
        ArgumentNullException.ThrowIfNull(corruptDb);
        var full = corruptDb.DatabasePath;
        trace?.Invoke($"AppDatabase.BackupAndRebuildCorrupt path={full}");
        corruptDb.Dispose();
        SqliteConnection.ClearAllPools();
        var backupPath = File.Exists(full) ? BackupCorruptDatabaseFiles(full) : null;
        return OpenCore(full, recoveredBackupPath: backupPath, trace, deferQuickCheck: false);
    }

    private static AppDatabase OpenCore(string full, string? recoveredBackupPath, Action<string>? trace = null, bool deferQuickCheck = false)
    {
        using var conn = NewConnection(full, SqliteOpenMode.ReadWriteCreate);
        var journalMode = (Convert.ToString(Scalar(conn, "PRAGMA journal_mode=WAL;")) ?? "").ToLowerInvariant();
        var busyTimeout = Convert.ToInt32(Scalar(conn, "PRAGMA busy_timeout=" + BusyTimeoutMs + ";"));
        var userVersion = Convert.ToInt32(Scalar(conn, "PRAGMA user_version;"));
        trace?.Invoke($"AppDatabase.OpenCore opened journal_mode={journalMode} busy_timeout={busyTimeout} user_version={userVersion}");

        if (userVersion > 0 && !deferQuickCheck)
        {
            var quick = Convert.ToString(Scalar(conn, "PRAGMA quick_check(1);"))?.Trim() ?? "";
            if (!string.Equals(quick, "ok", StringComparison.OrdinalIgnoreCase))
                throw new CorruptDatabaseException(string.IsNullOrEmpty(quick) ? "quick_check failed" : quick);
        }

        if (userVersion == 0)
        {
            SchemaSql.CreateV1Schema(conn);
            userVersion = Convert.ToInt32(Scalar(conn, "PRAGMA user_version;"));
            trace?.Invoke($"AppDatabase.OpenCore created schema user_version={userVersion}");
        }

        if (userVersion == 1)
        {
            // v1 → v2：新增 Packages.OriginKind（IPA 来源，2026-11-05）。只加列，不动已有数据。
            SchemaSql.UpgradeV1ToV2(conn);
            userVersion = Convert.ToInt32(Scalar(conn, "PRAGMA user_version;"));
            trace?.Invoke($"AppDatabase.OpenCore upgraded schema user_version={userVersion}");
        }

        if (userVersion != SchemaSql.CurrentVersion)
        {
            var bytes = File.Exists(full) ? new FileInfo(full).Length : -1;
            throw new InvalidOperationException(
                $"数据库版本 {userVersion} 与目标版本 {SchemaSql.CurrentVersion} 不一致（journal_mode={journalMode}, bytes={bytes}）：" + full +
                "。开发期可删除该文件重建（docs/09 §4）。");
        }

        return new AppDatabase(full, userVersion, journalMode, busyTimeout, recoveredBackupPath);
    }

    private static bool IsCorruptionFailure(Exception ex)
    {
        if (ex is CorruptDatabaseException) return true;
        if (ex is not SqliteException sqlEx) return false;
        // SQLITE_CORRUPT (11), SQLITE_NOTADB (26)
        return sqlEx.SqliteErrorCode is 11 or 26;
    }

    private static string BackupCorruptDatabaseFiles(string fullPath)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var backupPath = $"{fullPath}.corrupt.{stamp}";
        var suffix = 1;
        while (File.Exists(backupPath))
        {
            backupPath = $"{fullPath}.corrupt.{stamp}.{suffix++}";
        }

        File.Move(fullPath, backupPath);

        foreach (var sidecar in new[] { "-wal", "-shm" })
        {
            var src = fullPath + sidecar;
            if (!File.Exists(src)) continue;
            var dst = backupPath + sidecar;
            try
            {
                if (File.Exists(dst)) File.Delete(dst);
                File.Move(src, dst);
            }
            catch
            {
                // 附属 WAL/SHM 重命名失败时尝试删除，避免新库被旧 WAL 污染
                try { File.Delete(src); } catch { /* best-effort: delete leftover WAL/SHM sidecar after corrupt rename */ }
            }
        }

        return backupPath;
    }

    private sealed class CorruptDatabaseException(string message) : Exception(message);

    /// <summary>只读操作：复用长寿命只读连接（无争用路径免重建连接与 PRAGMA），并发/重入时回退独立短连接，不占写锁（docs/09 §3.3、P3-6）。</summary>
    public T Read<T>(Func<SqliteConnection, T> work)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_readGate.Wait(0))
        {
            try
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                _reader ??= NewConnection(DatabasePath, SqliteOpenMode.ReadOnly);
                return work(_reader);
            }
            catch
            {
                try { _reader?.Dispose(); } catch { /* best-effort reset broken pooled reader */ }
                _reader = null;
                throw;
            }
            finally
            {
                _readGate.Release();
            }
        }

        using var conn = NewConnection(DatabasePath, SqliteOpenMode.ReadOnly);
        return work(conn);
    }

    /// <summary>
    /// 写操作：单写连接 + <see cref="SemaphoreSlim"/> 串行化（不阻塞 UI 线程，因为调用方在后台）。
    /// <para>
    /// **不可重入**：同一次调用栈里再次 <see cref="Write{T}"/> / <see cref="Checkpoint"/> / <see cref="Dispose"/>
    /// 会**立即**抛 <see cref="InvalidOperationException"/>（不是静默死锁）；跨线程等待超过
    /// <see cref="WriteWaitMs"/> 抛 <see cref="TimeoutException"/>（R1，体检报告建议 2026-10-30）。
    /// </para>
    /// </summary>
    public T Write<T>(Func<SqliteConnection, T> work) => Write(work, WriteWaitMs);

    /// <summary>
    /// 写操作，自定义等锁上限（<paramref name="waitMs"/>）；<paramref name="busyTimeoutMs"/> &gt; 0 时
    /// 临时把 SQLite 的 `busy_timeout` 调小（用完恢复）——扫描前的写探测、设备快照这类"写不进去就算了"
    /// 的动作不该等满 15 s（审核 P2-3）。
    /// </summary>
    public T Write<T>(Func<SqliteConnection, T> work, int waitMs, int busyTimeoutMs = 0)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnterWrite(waitMs);
        try
        {
            _writer ??= NewConnection(DatabasePath, SqliteOpenMode.ReadWrite);
            if (busyTimeoutMs <= 0) return work(_writer);

            // 注意（2026-10-30 实测）：**只改 `PRAGMA busy_timeout` 不够**——Microsoft.Data.Sqlite
            // 会按 `DefaultTimeout`（默认 30 s）自己重试 BUSY，命令实际能等 30 s。
            // 想要"很快就放弃"必须同时把连接的 DefaultTimeout 调小（秒级，最小 1 s）。
            var previousDefaultTimeout = _writer.DefaultTimeout;
            _writer.DefaultTimeout = Math.Max(1, (busyTimeoutMs + 999) / 1000);
            SetBusyTimeout(_writer, busyTimeoutMs);
            try
            {
                return work(_writer);
            }
            finally
            {
                try
                {
                    _writer.DefaultTimeout = previousDefaultTimeout;
                    SetBusyTimeout(_writer, BusyTimeout);
                }
                catch { /* 恢复失败不该盖掉原始结果 */ }
            }
        }
        finally
        {
            ExitWrite();
        }
    }

    private static void SetBusyTimeout(SqliteConnection conn, int milliseconds)
        => SqlitePrimitives.SetBusyTimeout(conn, milliseconds);

    /// <summary>写锁等待上限；测试可临时改小以验证超时路径。</summary>
    internal static int WriteWaitMs = 15_000;

    /// <summary>当前持有写锁的托管线程号；-1 = 无人持有。</summary>
    private int _writeOwnerThreadId = -1;

    /// <summary>进入写临界区：同线程重入立即抛，跨线程有界等待。</summary>
    private void EnterWrite(int waitMs)
    {
        var tid = Environment.CurrentManagedThreadId;
        if (Volatile.Read(ref _writeOwnerThreadId) == tid)
        {
            throw new InvalidOperationException(
                "数据库写锁不可重入：同一次调用栈里又发起了写（嵌套 Write / Checkpoint / Dispose 都会死锁）。");
        }

        if (!_writeGate.Wait(waitMs))
        {
            throw new TimeoutException(
                $"等待数据库写锁超过 {waitMs} ms：可能有写操作冻结，或存在跨线程锁环。");
        }

        Volatile.Write(ref _writeOwnerThreadId, tid);
    }

    /// <summary>离开写临界区。</summary>
    private void ExitWrite()
    {
        Volatile.Write(ref _writeOwnerThreadId, -1);
        _writeGate.Release();
    }

    /// <summary>把 WAL 合并回主库（关窗 / 测试里需要看 <c>-wal</c> 是否清掉时用）。</summary>
    public void Checkpoint() => Write(SqlitePrimitives.CheckpointTruncate);

    /// <summary>数据库快速完整性体检；失败时可降级补跑 <c>integrity_check</c> 采集细节。</summary>
    public (bool Ok, string Detail) QuickCheck(bool fullIntegrityOnFailure = true) => Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA quick_check(1);";
        var quick = Convert.ToString(cmd.ExecuteScalar())?.Trim() ?? "";
        if (string.Equals(quick, "ok", StringComparison.OrdinalIgnoreCase))
            return (true, "ok");

        if (!fullIntegrityOnFailure)
            return (false, string.IsNullOrEmpty(quick) ? "quick_check failed" : quick);

        using var fullCmd = conn.CreateCommand();
        fullCmd.CommandText = "PRAGMA integrity_check(10);";
        using var reader = fullCmd.ExecuteReader();
        var issues = new List<string>();
        while (reader.Read())
        {
            var line = reader.IsDBNull(0) ? "" : reader.GetString(0).Trim();
            if (!string.IsNullOrEmpty(line)) issues.Add(line);
        }

        var detail = issues.Count > 0 ? string.Join("; ", issues) : quick;
        return (false, string.IsNullOrEmpty(detail) ? "integrity_check failed" : detail);
    });

    /// <summary>
    /// 数据库收尾维护：
    /// <list type="bullet">
    /// <item><paramref name="isFullRepair"/> 为 true（全量重扫）：<c>REINDEX</c> + <c>PRAGMA optimize</c> + WAL 截断 + 必做 <c>VACUUM</c>（B2）。</item>
    /// <item><paramref name="isFullRepair"/> 为 false（增量变动）：<c>PRAGMA optimize</c> + WAL 截断 + 空闲页 &gt; 20% 且磁盘足够时 <c>VACUUM</c>（B1）。</item>
    /// </list>
    /// </summary>
    public DbMaintenanceReport RunMaintenance(bool isFullRepair)
    {
        var bytesBefore = File.Exists(DatabasePath) ? new FileInfo(DatabasePath).Length : 0L;
        var reindexed = false;
        var vacuumed = false;
        var freelistPages = 0L;
        var totalPages = 0L;

        if (_readGate.Wait(0))
        {
            try
            {
                _reader?.Dispose();
                _reader = null;
            }
            finally
            {
                _readGate.Release();
            }
        }

        Write(conn =>
        {
            if (isFullRepair)
            {
                ExecuteNonQuery(conn, "REINDEX;");
                reindexed = true;
            }

            ExecuteNonQuery(conn, "PRAGMA optimize;");
            ExecuteNonQuery(conn, "PRAGMA wal_checkpoint(TRUNCATE);");

            totalPages = Convert.ToInt64(Scalar(conn, "PRAGMA page_count;") ?? 0L);
            freelistPages = Convert.ToInt64(Scalar(conn, "PRAGMA freelist_count;") ?? 0L);

            var shouldVacuum = isFullRepair ||
                (totalPages > 0 && freelistPages * 5L > totalPages && HasEnoughSpaceForVacuum(DatabasePath, bytesBefore));
            if (shouldVacuum)
            {
                ExecuteNonQuery(conn, "VACUUM;");
                ExecuteNonQuery(conn, "PRAGMA wal_checkpoint(TRUNCATE);");
                vacuumed = true;
            }

            return 0;
        });

        var bytesAfter = File.Exists(DatabasePath) ? new FileInfo(DatabasePath).Length : 0L;
        return new DbMaintenanceReport(
            Reindexed: reindexed,
            Optimized: true,
            Checkpointed: true,
            Vacuumed: vacuumed,
            FreelistPages: freelistPages,
            TotalPages: totalPages,
            BytesBefore: bytesBefore,
            BytesAfter: bytesAfter);
    }

    private static void ExecuteNonQuery(SqliteConnection conn, string sql)
        => SqlitePrimitives.ExecuteNonQuery(conn, sql);

    private static bool HasEnoughSpaceForVacuum(string dbPath, long dbBytes)
    {
        try
        {
            var root = Path.GetPathRoot(dbPath);
            if (string.IsNullOrWhiteSpace(root) || dbPath.StartsWith(@"\\", StringComparison.Ordinal))
                return true;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return true;
            var required = Math.Max(4L * 1024L * 1024L, dbBytes * 2L + 4L * 1024L * 1024L);
            return drive.AvailableFreeSpace >= required;
        }
        catch
        {
            return true;
        }
    }

    private static SqliteConnection NewConnection(string path, SqliteOpenMode mode)
        => SqlitePrimitives.NewConnection(path, mode, BusyTimeoutMs);

    internal static object? Scalar(SqliteConnection conn, string sql)
        => SqlitePrimitives.Scalar(conn, sql);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        // 在写回调里 Dispose 会永久挂住（R1）：交给 EnterWrite 立即抛
        EnterWrite(WriteWaitMs);
        try
        {
            _writer?.Dispose();
            _writer = null;
        }
        finally
        {
            ExitWrite();
            _writeGate.Dispose();
        }

        _readGate.Wait();
        try
        {
            _reader?.Dispose();
            _reader = null;
        }
        finally
        {
            _readGate.Release();
            _readGate.Dispose();
        }
    }
}

using System.Collections.Concurrent;
using System.IO;
using IdeviceShared;
using Microsoft.Data.Sqlite;

namespace IdeviceGui.Services.Data;

/// <summary>
/// 独立设备档案主键：严格绑定硬件与系统全部身份字段（兼容 CoolBooter 双系统——
/// 同一物理机切换 iOS 版本或分区后按不同条目算，绝不混用容量）。
/// </summary>
internal readonly record struct DeviceProfileKey(
    string Udid,
    string Ecid,
    string ProductType,
    string SerialNumber,
    string IosVersion)
{
    public static DeviceProfileKey Create(
        string? udid,
        string? ecid,
        string? productType,
        string? serialNumber,
        string? iosVersion)
        => new(
            (udid ?? "").Trim(),
            (ecid ?? "").Trim(),
            (productType ?? "").Trim(),
            (serialNumber ?? "").Trim(),
            (iosVersion ?? "").Trim());

    public bool IsValid =>
        Udid.Length > 0 &&
        Ecid.Length > 0 &&
        ProductType.Length > 0 &&
        SerialNumber.Length > 0 &&
        IosVersion.Length > 0;
}

internal sealed record DeviceProfileRecord(
    DeviceProfileKey Key,
    string? EnclosureColor,
    long? TotalBytes,
    string LastSeenUtc);

/// <summary>
/// 独立设备档案数据库（<c>&lt;程序目录&gt;\data\devices.db</c>，WAL）：
/// 仅持久化稳定属性（外壳色 <c>EnclosureColor</c> 与闪存总容量 <c>TotalBytes</c>），
/// **绝不存储电池健康 / 电量 / 规格**（用户硬要求：电池健康每次重连必查）。
/// <para>
/// 启动时全量读入内存字典（通常不足数十行），UI 线程读取零磁盘 IO；
/// 写入仅在后台线程执行，与 <c>library.db</c> 完全解耦（清空/重建资料库不丢缓存，不抢扫描写锁）。
/// </para>
/// </summary>
internal sealed class DeviceProfileDatabase : IDisposable
{
    private const int BusyTimeoutMs = SqlitePrimitives.DefaultBusyTimeoutMs;
    internal int WriteWaitMs { get; set; } = 5000;

    private readonly string _databasePath;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly ConcurrentDictionary<DeviceProfileKey, DeviceProfileRecord> _cache = new();
    private SqliteConnection? _writer;
    private readonly object _disposeSync = new();
    private int _disposeState; // 0=active, 1=disposing, 2=disposed

    private DeviceProfileDatabase(string databasePath)
    {
        _databasePath = databasePath;
    }

    public string DatabasePath => _databasePath;

    public static DeviceProfileDatabase Open(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        var full = Path.GetFullPath(databasePath);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var db = new DeviceProfileDatabase(full);
        using (var conn = SqlitePrimitives.NewConnection(full, SqliteOpenMode.ReadWriteCreate, BusyTimeoutMs))
        {
            SqlitePrimitives.ExecuteNonQuery(conn, """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS DeviceProfiles (
                    Udid TEXT NOT NULL,
                    Ecid TEXT NOT NULL,
                    ProductType TEXT NOT NULL,
                    SerialNumber TEXT NOT NULL,
                    IosVersion TEXT NOT NULL,
                    EnclosureColor TEXT,
                    TotalBytes INTEGER,
                    LastSeenUtc TEXT NOT NULL,
                    PRIMARY KEY (Udid, Ecid, ProductType, SerialNumber, IosVersion)
                );
                """);

            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT Udid, Ecid, ProductType, SerialNumber, IosVersion, EnclosureColor, TotalBytes, LastSeenUtc
                FROM DeviceProfiles;
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var key = DeviceProfileKey.Create(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4));
                if (!key.IsValid) continue;
                var color = reader.IsDBNull(5) ? null : reader.GetString(5);
                long? totalBytes = reader.IsDBNull(6) ? null : reader.GetInt64(6);
                var seen = reader.IsDBNull(7) ? "" : reader.GetString(7);
                db._cache[key] = new DeviceProfileRecord(key, color, totalBytes is > 0 ? totalBytes : null, seen);
            }
        }

        return db;
    }

    /// <summary>纯内存 O(1) 查询（可在 UI 线程调用，零磁盘 IO）。</summary>
    public DeviceProfileRecord? TryGet(DeviceProfileKey key)
        => key.IsValid && _cache.TryGetValue(key, out var rec) ? rec : null;

    /// <summary>
    /// 写入或增量更新档案（仅非空 <paramref name="enclosureColor"/> / 正数 <paramref name="totalBytes"/> 会覆盖旧值）。
    /// 先同步落盘到 <c>devices.db</c>，成功后再更新内存缓存（请在后台线程调用）。
    /// </summary>
    public bool Upsert(DeviceProfileKey key, string? enclosureColor, long? totalBytes)
    {
        if (!key.IsValid || Volatile.Read(ref _disposeState) != 0) return false;

        var normalizedColor = string.IsNullOrWhiteSpace(enclosureColor) ? null : enclosureColor.Trim();
        long? normalizedBytes = totalBytes is > 0 ? totalBytes : null;
        if (normalizedColor is null && normalizedBytes is null) return false;

        if (_cache.TryGetValue(key, out var existingFast))
        {
            var fastColor = normalizedColor ?? existingFast.EnclosureColor;
            var fastBytes = normalizedBytes ?? existingFast.TotalBytes;
            if (string.Equals(fastColor, existingFast.EnclosureColor, StringComparison.Ordinal) &&
                fastBytes == existingFast.TotalBytes)
            {
                return false;
            }
        }

        bool entered;
        try
        {
            entered = _writeGate.Wait(TimeSpan.FromMilliseconds(WriteWaitMs));
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        if (!entered)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"[DeviceProfileDatabase] Upsert 等待写锁超过 {WriteWaitMs} ms，未更新缓存也未落盘：{_databasePath}");
            return false;
        }
        try
        {
            if (Volatile.Read(ref _disposeState) != 0) return false;

            var existing = _cache.TryGetValue(key, out var current) ? current : null;
            var nextColor = normalizedColor ?? existing?.EnclosureColor;
            var nextBytes = normalizedBytes ?? existing?.TotalBytes;
            if (existing is not null &&
                string.Equals(nextColor, existing.EnclosureColor, StringComparison.Ordinal) &&
                nextBytes == existing.TotalBytes)
            {
                return false;
            }

            var nowUtc = DateTimeOffset.UtcNow.ToString("O");
            var updated = new DeviceProfileRecord(key, nextColor, nextBytes, nowUtc);

            _writer ??= SqlitePrimitives.NewConnection(_databasePath, SqliteOpenMode.ReadWrite, BusyTimeoutMs);
            using var cmd = _writer.CreateCommand();
            cmd.CommandText = """
                INSERT INTO DeviceProfiles (Udid, Ecid, ProductType, SerialNumber, IosVersion, EnclosureColor, TotalBytes, LastSeenUtc)
                VALUES ($udid, $ecid, $product, $serial, $ios, $color, $total, $seen)
                ON CONFLICT(Udid, Ecid, ProductType, SerialNumber, IosVersion) DO UPDATE SET
                    EnclosureColor = COALESCE(excluded.EnclosureColor, DeviceProfiles.EnclosureColor),
                    TotalBytes = COALESCE(excluded.TotalBytes, DeviceProfiles.TotalBytes),
                    LastSeenUtc = excluded.LastSeenUtc;
                """;
            cmd.Parameters.AddWithValue("$udid", updated.Key.Udid);
            cmd.Parameters.AddWithValue("$ecid", updated.Key.Ecid);
            cmd.Parameters.AddWithValue("$product", updated.Key.ProductType);
            cmd.Parameters.AddWithValue("$serial", updated.Key.SerialNumber);
            cmd.Parameters.AddWithValue("$ios", updated.Key.IosVersion);
            cmd.Parameters.AddWithValue("$color", (object?)updated.EnclosureColor ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$total", (object?)updated.TotalBytes ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$seen", updated.LastSeenUtc);
            cmd.ExecuteNonQuery();

            _cache[key] = updated;
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"[DeviceProfileDatabase] Upsert 落盘失败：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
        finally
        {
            try { _writeGate.Release(); } catch (ObjectDisposedException) { /* best-effort */ }
        }
    }

    public void Dispose()
    {
        // 增补-10：用 Monitor.Wait/PulseAll 替代未释放的 ManualResetEventSlim，
        // 失败复位或完成时立即唤醒并发等待者。
        lock (_disposeSync)
        {
            if (_disposeState == 2) return;
            if (_disposeState == 1)
            {
                var deadline = Environment.TickCount64 + 2000;
                while (_disposeState == 1)
                {
                    var remaining = (int)(deadline - Environment.TickCount64);
                    if (remaining <= 0) break;
                    Monitor.Wait(_disposeSync, remaining);
                }
                return;
            }
            Volatile.Write(ref _disposeState, 1);
        }

        bool entered;
        try
        {
            entered = _writeGate.Wait(TimeSpan.FromSeconds(2));
        }
        catch (ObjectDisposedException)
        {
            lock (_disposeSync)
            {
                Volatile.Write(ref _disposeState, 2);
                Monitor.PulseAll(_disposeSync);
            }
            return;
        }

        if (!entered)
        {
            System.Diagnostics.Trace.TraceWarning(
                $"[DeviceProfileDatabase] Dispose 等待写锁超过 2 s，跳过释放：{_databasePath}");
            lock (_disposeSync)
            {
                Volatile.Write(ref _disposeState, 0);
                Monitor.PulseAll(_disposeSync);
            }
            return;
        }

        try
        {
            _writer?.Dispose();
            _writer = null;
            lock (_disposeSync)
            {
                Volatile.Write(ref _disposeState, 2);
                Monitor.PulseAll(_disposeSync);
            }
        }
        finally
        {
            try { _writeGate.Release(); } catch (ObjectDisposedException) { /* best-effort */ }
            _writeGate.Dispose();
            lock (_disposeSync)
            {
                if (_disposeState != 2) Volatile.Write(ref _disposeState, 2);
                Monitor.PulseAll(_disposeSync);
            }
        }
    }
}

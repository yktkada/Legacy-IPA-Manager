using System.IO;
using Microsoft.Data.Sqlite;

namespace IdeviceGui.Services.Data;

/// <summary><c>ScanRoots</c>：只增 / 启停，不删行；**根目录不允许重叠**（docs/03 §3.1、§4）。</summary>
internal static class ScanRootStore
{
    public const string OverlapError = "未能添加扫描根：与本机已添加的扫描根重叠（相同 / 父目录 / 子目录）";

    public static List<ScanRootRow> List(AppDatabase db) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, Path, Enabled, AddedUtc FROM ScanRoots ORDER BY Id;";
        using var reader = cmd.ExecuteReader();
        var list = new List<ScanRootRow>();
        while (reader.Read())
        {
            list.Add(new ScanRootRow
            {
                Id = reader.GetInt64(0),
                Path = reader.GetString(1),
                Enabled = reader.GetInt64(2) != 0,
                AddedUtc = reader.IsDBNull(3) ? null : reader.GetString(3),
            });
        }

        return list;
    });

    /// <summary>添加根目录；重叠时返回错误、不写库。已存在则直接返回（幂等）。</summary>
    public static (ScanRootRow? Row, string? Error) Add(AppDatabase db, string path)
    {
        var full = Normalize(path);
        if (string.IsNullOrWhiteSpace(full)) return (null, "扫描目录不能为空");
        if (!Directory.Exists(full)) return (null, "目录不存在：" + full);

        return db.Write<(ScanRootRow? Row, string? Error)>(conn =>
        {
            using var tx = conn.BeginTransaction(System.Data.IsolationLevel.Serializable, deferred: false);

            var existing = new List<ScanRootRow>();
            using (var listCmd = conn.CreateCommand())
            {
                listCmd.Transaction = tx;
                listCmd.CommandText = "SELECT Id, Path, Enabled, AddedUtc FROM ScanRoots ORDER BY Id;";
                using var reader = listCmd.ExecuteReader();
                while (reader.Read())
                {
                    existing.Add(new ScanRootRow
                    {
                        Id = reader.GetInt64(0),
                        Path = reader.GetString(1),
                        Enabled = reader.GetInt64(2) != 0,
                        AddedUtc = reader.IsDBNull(3) ? null : reader.GetString(3),
                    });
                }
            }

            foreach (var root in existing)
            {
                var other = Normalize(root.Path);
                if (string.Equals(other, full, StringComparison.OrdinalIgnoreCase))
                {
                    if (!root.Enabled)
                    {
                        using var enableCmd = conn.CreateCommand();
                        enableCmd.Transaction = tx;
                        enableCmd.CommandText = "UPDATE ScanRoots SET Enabled = 1 WHERE Id = $id;";
                        enableCmd.Parameters.AddWithValue("$id", root.Id);
                        enableCmd.ExecuteNonQuery();
                        root.Enabled = true;
                        tx.Commit();
                    }

                    return (root, null);
                }

                if (IsAncestorOrSelf(other, full) || IsAncestorOrSelf(full, other))
                    return (null, OverlapError + "：" + other + " 与 " + full);
            }

            var addedUtc = UtcText.Now();
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "INSERT INTO ScanRoots (Path, Enabled, AddedUtc) VALUES ($path, 1, $added);";
                cmd.Parameters.AddWithValue("$path", full);
                cmd.Parameters.AddWithValue("$added", addedUtc);
                cmd.ExecuteNonQuery();
            }

            long id;
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = "SELECT last_insert_rowid();";
                id = Convert.ToInt64(cmd.ExecuteScalar());
            }

            tx.Commit();
            return (new ScanRootRow { Id = id, Path = full, Enabled = true, AddedUtc = addedUtc }, null);
        });
    }

    public static void SetEnabled(AppDatabase db, long id, bool enabled) => db.Write(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE ScanRoots SET Enabled = $enabled WHERE Id = $id;";
        cmd.Parameters.AddWithValue("$enabled", enabled ? 1 : 0);
        cmd.Parameters.AddWithValue("$id", id);
        return cmd.ExecuteNonQuery();
    });

    internal static string Normalize(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    internal static string EnsureTrailingSeparator(string normalizedPath) =>
        Path.EndsInDirectorySeparator(normalizedPath)
            ? normalizedPath
            : normalizedPath + Path.DirectorySeparatorChar;

    internal static bool IsAncestorOrSelf(string ancestor, string candidate) =>
        string.Equals(ancestor, candidate, StringComparison.OrdinalIgnoreCase) ||
        candidate.StartsWith(EnsureTrailingSeparator(ancestor), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 删除扫描根：**连同该根下的包行一起删**（2026-11-02 用户定：避免库膨胀；重新加回同目录 = 重新扫描入库，Id 会变）。
    /// 返回删除的包行数。编号映射由调用方用 <see cref="ScanRootNumbers.Remove"/> 同步删。
    /// </summary>
    public static int Delete(AppDatabase db, long id) => db.Write(conn =>
    {
        using var tx = conn.BeginTransaction();

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = """
                DELETE FROM QueueItems
                WHERE PackageId IN (SELECT Id FROM Packages WHERE ScanRootId = $id);
                """;
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }

        int removedPackages;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM Packages WHERE ScanRootId = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            removedPackages = cmd.ExecuteNonQuery();
        }

        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM ScanRoots WHERE Id = $id;";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return removedPackages;
    });
}

internal sealed record DbCleanupReport(int OrphanQueueItems, int OrphanPackages, int DirtyFailedRows);

/// <summary><c>Packages</c>：整行读写（B7 不需要部分更新——对账结果一次算完再落库）。</summary>
internal static class PackageStore
{
    // 列顺序同时决定 SELECT 的读出顺序与 ReadRows 里的序号，改动必须两处一起改。
    private const string Columns =
        "ScanRootId, FilePath, FileName, NormalizedPath, IdentityKind, VolumeSerial, FileIdHigh, FileIdLow, " +
        "FileSize, FileMtimeUtc, ContentHash, DisplayName, BundleId, Version, Build, MinOs, AppDirName, " +
        "Sdk, DeviceFamily, RequiredCaps, Arch, " +
        "CompressedSize, UncompressedSize, PayloadSize, AppSize, ExecutableSize, FrameworksSize, PlugInsSize, IconKey, LaunchImageJson, OriginKind, CryptState, CryptDetail, " +
        "ParseVersion, ParseState, ParseError, ExistsFlag, FirstSeenUtc, LastSeenUtc, LastInstallUtc, LastInstallUdid";

    private const string SelectSql =
        "SELECT Id, " + Columns + " FROM Packages";

    public static List<PackageRow> LoadByRoot(AppDatabase db, long scanRootId) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectSql + " WHERE ScanRootId = $root ORDER BY FilePath;";
        cmd.Parameters.AddWithValue("$root", scanRootId);
        using var reader = cmd.ExecuteReader();
        return ReadRows(reader);
    });

    private const string LibraryColumns =
        "ScanRootId, FilePath, FileName, NormalizedPath, VolumeSerial, FileIdHigh, FileIdLow, " +
        "FileSize, DisplayName, BundleId, Version, Build, MinOs, AppDirName, " +
        "DeviceFamily, Arch, AppSize, IconKey, LaunchImageJson, OriginKind, CryptState, CryptDetail, " +
        "ParseState, ParseError, ExistsFlag";

    private const string SelectForLibrarySql =
        "SELECT Id, " + LibraryColumns + " FROM Packages";

    public static List<PackageRow> LoadAll(AppDatabase db) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectSql + " ORDER BY ExistsFlag DESC, FilePath;";
        using var reader = cmd.ExecuteReader();
        return ReadRows(reader);
    });

    /// <summary>快速读取资料库总记录数（用于判断是否启用两阶段首屏加载）。</summary>
    public static int CountAll(AppDatabase db) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM Packages;";
        return Convert.ToInt32(cmd.ExecuteScalar());
    });

    /// <summary>统计已启用扫描根中仍处于旧解析版本的在位已成功包数（不含 <c>Failed</c>/<c>Pending</c>、缺失行及停用根）。</summary>
    public static int CountOutdatedParseVersion(AppDatabase db, int minParseVersion) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*)
            FROM Packages p
            INNER JOIN ScanRoots sr ON sr.Id = p.ScanRootId
            WHERE sr.Enabled = 1
              AND p.ExistsFlag = 1
              AND p.ParseState = $ok
              AND p.ParseVersion < $v;
            """;
        cmd.Parameters.AddWithValue("$ok", ParseStates.Ok);
        cmd.Parameters.AddWithValue("$v", minParseVersion);
        return Convert.ToInt32(cmd.ExecuteScalar());
    });

    /// <summary>查询包含旧解析版本在位已成功包的已启用扫描根 ID 集合（不含 <c>Failed</c>/<c>Pending</c>、缺失行及停用根）。</summary>
    public static HashSet<long> GetScanRootIdsWithOutdatedParseVersion(AppDatabase db, int minParseVersion) => db.Read(conn =>
    {
        var ids = new HashSet<long>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT DISTINCT p.ScanRootId
            FROM Packages p
            INNER JOIN ScanRoots sr ON sr.Id = p.ScanRootId
            WHERE sr.Enabled = 1
              AND p.ExistsFlag = 1
              AND p.ParseState = $ok
              AND p.ParseVersion < $v;
            """;
        cmd.Parameters.AddWithValue("$ok", ParseStates.Ok);
        cmd.Parameters.AddWithValue("$v", minParseVersion);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            ids.Add(reader.GetInt64(0));
        return ids;
    });

    /// <summary>
    /// 两阶段首屏加载的阶段 1 轻量查询（A1 轻量版）：按主键顺序直取前 <paramref name="limit"/> 条在位记录，
    /// 避免全表排序；若全库均已缺失则回退为不限 ExistsFlag 的前 <paramref name="limit"/> 条。
    /// </summary>
    public static List<PackageRow> LoadTopForLibrary(AppDatabase db, int limit) => db.Read(conn =>
    {
        var take = Math.Max(1, limit);
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = SelectForLibrarySql + " WHERE ExistsFlag <> 0 LIMIT $limit;";
            cmd.Parameters.AddWithValue("$limit", take);
            using var reader = cmd.ExecuteReader();
            var rows = ReadLibraryRows(reader);
            if (rows.Count > 0) return rows;
        }

        using (var fallback = conn.CreateCommand())
        {
            fallback.CommandText = SelectForLibrarySql + " LIMIT $limit;";
            fallback.Parameters.AddWithValue("$limit", take);
            using var reader = fallback.ExecuteReader();
            return ReadLibraryRows(reader);
        }
    });

    /// <summary>
    /// 面向资料库视图的窄列投影查询（P2-7 轻量）：仅读取 <see cref="ViewModels.Library.LibraryRow.UpdateFrom"/>
    /// 实际使用的 24 列，跳过扫描/统计/安装历史等 16 列，降低 100k 装载耗时与字符串分配。
    /// </summary>
    public static List<PackageRow> LoadAllForLibrary(AppDatabase db) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectForLibrarySql + " ORDER BY ExistsFlag DESC, FilePath;";
        using var reader = cmd.ExecuteReader();
        return ReadLibraryRows(reader);
    });

    /// <summary>A2 增量合并：按 Id 集合批量读取变更行（分块 500 规避 SQLite 参数上限），免全表 100k 重载。</summary>
    public static List<PackageRow> LoadByIdsForLibrary(AppDatabase db, IReadOnlyCollection<long> ids) => db.Read(conn =>
    {
        var result = new List<PackageRow>(ids.Count);
        if (ids.Count == 0) return result;

        var idList = ids as IReadOnlyList<long> ?? ids.ToList();
        const int chunkSize = 500;
        for (var offset = 0; offset < idList.Count; offset += chunkSize)
        {
            var take = Math.Min(chunkSize, idList.Count - offset);
            using var cmd = conn.CreateCommand();
            var placeholders = new string[take];
            for (var i = 0; i < take; i++)
            {
                var name = "$i" + i;
                placeholders[i] = name;
                cmd.Parameters.AddWithValue(name, idList[offset + i]);
            }
            cmd.CommandText = SelectForLibrarySql + " WHERE Id IN (" + string.Join(",", placeholders) + ");";
            using var reader = cmd.ExecuteReader();
            result.AddRange(ReadLibraryRows(reader));
        }
        return result;
    });

    public static PackageRow? LoadById(AppDatabase db, long id) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectSql + " WHERE Id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        return ReadRows(reader).FirstOrDefault();
    });

    internal sealed record OtherRootFileIdRef(
        long Id,
        long ScanRootId,
        ulong VolumeSerial,
        ulong FileIdHigh,
        ulong FileIdLow,
        string FilePath,
        string? NormalizedPath);

    internal sealed record PackageReachabilityRef(long Id, long ScanRootId, string FilePath);

    public static PackageRow? FindByNormalizedPath(AppDatabase db, long scanRootId, string normalizedPath) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = SelectSql + " WHERE ScanRootId = $root AND NormalizedPath = $path LIMIT 1;";
        cmd.Parameters.AddWithValue("$root", scanRootId);
        cmd.Parameters.AddWithValue("$path", normalizedPath);
        using var reader = cmd.ExecuteReader();
        return ReadRows(reader).FirstOrDefault();
    });

    /// <summary>只加载在位包的路径可达性校验字段（Id / ScanRootId / FilePath），避免整表构造 40 列。</summary>
    public static List<PackageReachabilityRef> LoadReachabilityForMissingCheck(AppDatabase db) => db.Read(conn =>
    {
        var list = new List<PackageReachabilityRef>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, ScanRootId, FilePath FROM Packages WHERE ExistsFlag <> 0 AND FilePath IS NOT NULL AND FilePath <> '';";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add(new PackageReachabilityRef(reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2)));
        return list;
    });

    /// <summary>返回所有含路径的包（含已标缺失），供清理缺失记录时按扫描根可达性过滤，避免误删离线外置盘记录。</summary>
    public static List<(long Id, long ScanRootId, string FilePath, bool Exists)> LoadAllForMissingCleanup(AppDatabase db) => db.Read(conn =>
    {
        var list = new List<(long, long, string, bool)>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Id, ScanRootId, FilePath, ExistsFlag FROM Packages WHERE FilePath IS NOT NULL AND FilePath <> '';";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
            list.Add((reader.GetInt64(0), reader.GetInt64(1), reader.GetString(2), reader.GetInt64(3) != 0));
        return list;
    });

    /// <summary>按指定 Id 集合事务删除缺失记录及其关联 <c>QueueItems</c>（不触碰不可达扫描根的记录）。</summary>
    public static int DeleteMissingByIds(AppDatabase db, IReadOnlyList<long> ids)
    {
        if (ids.Count == 0) return 0;
        const int batchSize = 500;
        return db.Write(conn =>
        {
            using var tx = conn.BeginTransaction();
            var removed = 0;
            for (var offset = 0; offset < ids.Count; offset += batchSize)
            {
                var count = Math.Min(batchSize, ids.Count - offset);
                using (var qCmd = conn.CreateCommand())
                {
                    qCmd.Transaction = tx;
                    var sb = new System.Text.StringBuilder("DELETE FROM QueueItems WHERE PackageId IN (");
                    for (var i = 0; i < count; i++)
                    {
                        if (i > 0) sb.Append(", ");
                        var p = "$id" + i;
                        sb.Append(p);
                        qCmd.Parameters.AddWithValue(p, ids[offset + i]);
                    }
                    sb.Append(");");
                    qCmd.CommandText = sb.ToString();
                    qCmd.ExecuteNonQuery();
                }

                using (var cmd = conn.CreateCommand())
                {
                    cmd.Transaction = tx;
                    var sb = new System.Text.StringBuilder("DELETE FROM Packages WHERE Id IN (");
                    for (var i = 0; i < count; i++)
                    {
                        if (i > 0) sb.Append(", ");
                        var p = "$id" + i;
                        sb.Append(p);
                        cmd.Parameters.AddWithValue(p, ids[offset + i]);
                    }
                    sb.Append(");");
                    cmd.CommandText = sb.ToString();
                    removed += cmd.ExecuteNonQuery();
                }
            }

            tx.Commit();
            return removed;
        });
    }

    /// <summary>只加载其他扫描根（排除 <paramref name="excludeScanRootId"/>）带有 FileId 的轻量投影，跨根迁移命中时再 <see cref="LoadById"/> 取整行。</summary>
    public static List<OtherRootFileIdRef> LoadOtherRootsFileIdRefs(AppDatabase db, long excludeScanRootId) => db.Read(conn =>
    {
        var list = new List<OtherRootFileIdRef>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText =
            "SELECT Id, ScanRootId, VolumeSerial, FileIdHigh, FileIdLow, FilePath, NormalizedPath" +
            " FROM Packages" +
            " WHERE ScanRootId <> $root AND IdentityKind = 'FileId'" +
            " AND VolumeSerial IS NOT NULL AND FileIdHigh IS NOT NULL AND FileIdLow IS NOT NULL;";
        cmd.Parameters.AddWithValue("$root", excludeScanRootId);
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            list.Add(new OtherRootFileIdRef(
                reader.GetInt64(0),
                reader.GetInt64(1),
                unchecked((ulong)reader.GetInt64(2)),
                unchecked((ulong)reader.GetInt64(3)),
                unchecked((ulong)reader.GetInt64(4)),
                reader.GetString(5),
                NullableString(reader, 6)));
        }

        return list;
    });

    /// <summary>按全局唯一 FileId 查单行（不限 ExistsFlag / ScanRootId）。</summary>
    public static PackageRow? FindByFileId(AppDatabase db, ulong volumeSerial, ulong fileIdHigh, ulong fileIdLow) =>
        db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = SelectSql +
                " WHERE IdentityKind = 'FileId' AND VolumeSerial = $vol AND FileIdHigh = $high AND FileIdLow = $low LIMIT 1;";
            cmd.Parameters.AddWithValue("$vol", unchecked((long)volumeSerial));
            cmd.Parameters.AddWithValue("$high", unchecked((long)fileIdHigh));
            cmd.Parameters.AddWithValue("$low", unchecked((long)fileIdLow));
            using var reader = cmd.ExecuteReader();
            return ReadRows(reader).FirstOrDefault();
        });

    /// <summary>轻量只查在位行的 <c>IconKey</c> 集合（供扫描收尾回收无人引用图标，避免全表装载）。</summary>
    public static HashSet<string> LoadLiveIconKeys(AppDatabase db) => db.Read(conn =>
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT DISTINCT IconKey FROM Packages WHERE ExistsFlag <> 0 AND IconKey IS NOT NULL AND IconKey <> '';";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            if (!reader.IsDBNull(0)) keys.Add(reader.GetString(0));
        }

        return keys;
    });

    /// <summary>将指向已不存在缓存文件的 <c>IconKey</c> 批量置空（先按 DISTINCT 找失效键，再按批 IN 更新）。</summary>
    public static int ClearMissingIconKeys(AppDatabase db, IReadOnlySet<string> liveIconKeys)
    {
        if (liveIconKeys.Count == 0)
        {
            return db.Write(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "UPDATE Packages SET IconKey = NULL WHERE IconKey IS NOT NULL AND IconKey <> '';";
                return cmd.ExecuteNonQuery();
            });
        }

        var missingKeys = db.Read(conn =>
        {
            var keys = new List<string>();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT DISTINCT IconKey FROM Packages WHERE IconKey IS NOT NULL AND IconKey <> '';";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                var key = reader.IsDBNull(0) ? null : reader.GetString(0);
                if (!string.IsNullOrEmpty(key) && !liveIconKeys.Contains(key))
                    keys.Add(key);
            }

            return keys;
        });

        if (missingKeys.Count == 0) return 0;

        const int batchSize = 500;
        return db.Write(conn =>
        {
            using var tx = conn.BeginTransaction();
            var updated = 0;
            for (var offset = 0; offset < missingKeys.Count; offset += batchSize)
            {
                var count = Math.Min(batchSize, missingKeys.Count - offset);
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                var sb = new System.Text.StringBuilder("UPDATE Packages SET IconKey = NULL WHERE IconKey IN (");
                for (var i = 0; i < count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    var paramName = "$k" + i;
                    sb.Append(paramName);
                    cmd.Parameters.AddWithValue(paramName, missingKeys[offset + i]);
                }

                sb.Append(");");
                cmd.CommandText = sb.ToString();
                updated += cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return updated;
        });
    }

    /// <summary>
    /// 批量将已消失记录标为 <c>ExistsFlag=0</c>（清理缺失记录前补检用）。返回更新行数。
    /// </summary>
    public static int MarkMissingBatch(AppDatabase db, IReadOnlyList<long> ids)
    {
        if (ids.Count == 0) return 0;
        const int batchSize = 500;
        return db.Write(conn =>
        {
            using var tx = conn.BeginTransaction();
            var updated = 0;
            for (var offset = 0; offset < ids.Count; offset += batchSize)
            {
                var count = Math.Min(batchSize, ids.Count - offset);
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                var sb = new System.Text.StringBuilder("UPDATE Packages SET ExistsFlag = 0 WHERE ExistsFlag <> 0 AND Id IN (");
                for (var i = 0; i < count; i++)
                {
                    if (i > 0) sb.Append(", ");
                    var paramName = "$id" + i;
                    sb.Append(paramName);
                    cmd.Parameters.AddWithValue(paramName, ids[offset + i]);
                }

                sb.Append(");");
                cmd.CommandText = sb.ToString();
                updated += cmd.ExecuteNonQuery();
            }

            tx.Commit();
            return updated;
        });
    }

    /// <summary>
    /// 删除所有 <c>ExistsFlag=0</c> 的记录（2026-11-07 用户定：只删库记录，不碰磁盘文件）。
    /// 返回删除行数；文件若之后重新出现，下一轮扫描会重新入库。
    /// </summary>
    public static int DeleteMissing(AppDatabase db) => db.Write(conn =>
    {
        using var tx = conn.BeginTransaction();

        using (var qCmd = conn.CreateCommand())
        {
            qCmd.Transaction = tx;
            qCmd.CommandText = """
                DELETE FROM QueueItems
                WHERE PackageId IN (SELECT Id FROM Packages WHERE ExistsFlag = 0);
                """;
            qCmd.ExecuteNonQuery();
        }

        int removed;
        using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM Packages WHERE ExistsFlag = 0;";
            removed = cmd.ExecuteNonQuery();
        }

        tx.Commit();
        return removed;
    });

    /// <summary>
    /// 逻辑脏数据自愈（全量重扫后执行）：
    /// 1) 清理指向不存在的 <c>Packages.Id</c> 或孤儿扫描根包的残留 <c>QueueItems</c>；
    /// 2) 清理所属 <c>ScanRootId</c> 已不存在的孤儿 <c>Packages</c>（保留合法 <c>ExistsFlag=0</c> 行）；
    /// 3) 清空失败行（<c>ParseState='Failed'</c>）上遗留的非空解析字段。
    /// </summary>
    public static DbCleanupReport CleanupOrphansAndDirtyRows(AppDatabase db) => db.Write(conn =>
    {
        using var tx = conn.BeginTransaction();

        int orphanQueue;
        using (var qCmd = conn.CreateCommand())
        {
            qCmd.Transaction = tx;
            qCmd.CommandText = """
                DELETE FROM QueueItems
                WHERE Kind = 'Install' AND (
                    PackageId IS NULL
                    OR NOT EXISTS (SELECT 1 FROM Packages p WHERE p.Id = QueueItems.PackageId)
                    OR EXISTS (
                        SELECT 1 FROM Packages p
                        WHERE p.Id = QueueItems.PackageId
                          AND p.ScanRootId IS NOT NULL
                          AND NOT EXISTS (SELECT 1 FROM ScanRoots r WHERE r.Id = p.ScanRootId)
                    )
                );
                """;
            orphanQueue = qCmd.ExecuteNonQuery();
        }

        int orphanPackages;
        using (var pCmd = conn.CreateCommand())
        {
            pCmd.Transaction = tx;
            pCmd.CommandText = """
                DELETE FROM Packages
                WHERE ScanRootId IS NOT NULL
                  AND NOT EXISTS (SELECT 1 FROM ScanRoots r WHERE r.Id = Packages.ScanRootId);
                """;
            orphanPackages = pCmd.ExecuteNonQuery();
        }

        int dirtyFailed;
        using (var fCmd = conn.CreateCommand())
        {
            fCmd.Transaction = tx;
            fCmd.CommandText = """
                UPDATE Packages
                SET BundleId = NULL,
                    DisplayName = NULL,
                    Version = NULL,
                    Build = NULL,
                    MinOs = NULL,
                    AppDirName = NULL,
                    Sdk = NULL,
                    DeviceFamily = NULL,
                    RequiredCaps = NULL,
                    Arch = NULL,
                    CompressedSize = 0,
                    UncompressedSize = 0,
                    PayloadSize = 0,
                    AppSize = 0,
                    ExecutableSize = 0,
                    FrameworksSize = 0,
                    PlugInsSize = 0,
                    IconKey = NULL,
                    LaunchImageJson = NULL,
                    OriginKind = NULL,
                    CryptState = NULL,
                    CryptDetail = NULL
                WHERE ParseState = 'Failed'
                  AND (
                    BundleId IS NOT NULL OR DisplayName IS NOT NULL OR Version IS NOT NULL
                    OR Build IS NOT NULL OR MinOs IS NOT NULL OR AppDirName IS NOT NULL
                    OR Sdk IS NOT NULL OR DeviceFamily IS NOT NULL OR RequiredCaps IS NOT NULL
                    OR Arch IS NOT NULL OR CompressedSize <> 0 OR UncompressedSize <> 0
                    OR PayloadSize <> 0 OR AppSize <> 0 OR ExecutableSize <> 0
                    OR FrameworksSize <> 0 OR PlugInsSize <> 0 OR IconKey IS NOT NULL
                    OR LaunchImageJson IS NOT NULL OR OriginKind IS NOT NULL
                    OR CryptState IS NOT NULL OR CryptDetail IS NOT NULL
                  );
                """;
            dirtyFailed = fCmd.ExecuteNonQuery();
        }

        tx.Commit();
        return new DbCleanupReport(orphanQueue, orphanPackages, dirtyFailed);
    });

    private static readonly string[] InsertParamNames = SplitColumns(Columns).Select(c => "$" + c).ToArray();
    private static readonly string[] UpdateParamNames = [.. InsertParamNames, "$id"];
    private static readonly string InsertSql = "INSERT INTO Packages (" + Columns + ") VALUES (" + Values(Columns) + ") RETURNING Id;";
    private static readonly string UpdateSql = "UPDATE Packages SET " + Assignments(Columns) + " WHERE Id = $id;";

    /// <summary>插入（<c>Id == 0</c>）或整行更新；一次事务写完（复用预编译命令）。返回写入行数。</summary>
    public static int Save(AppDatabase db, IReadOnlyList<PackageRow> rows)
    {
        if (rows.Count == 0) return 0;
        return db.Write(conn =>
        {
            using var tx = conn.BeginTransaction();
            SqliteCommand? insertCmd = null;
            SqliteCommand? updateCmd = null;
            try
            {
                var count = 0;
                foreach (var row in rows)
                {
                    if (row.Id == 0)
                    {
                        if (insertCmd is null)
                        {
                            insertCmd = conn.CreateCommand();
                            insertCmd.Transaction = tx;
                            insertCmd.CommandText = InsertSql;
                        }

                        Bind(insertCmd, row, includeId: false);
                        row.Id = Convert.ToInt64(insertCmd.ExecuteScalar());
                    }
                    else
                    {
                        if (updateCmd is null)
                        {
                            updateCmd = conn.CreateCommand();
                            updateCmd.Transaction = tx;
                            updateCmd.CommandText = UpdateSql;
                        }

                        Bind(updateCmd, row, includeId: true);
                        updateCmd.ExecuteNonQuery();
                    }

                    count++;
                }

                tx.Commit();
                return count;
            }
            finally
            {
                insertCmd?.Dispose();
                updateCmd?.Dispose();
            }
        });
    }

    private static List<PackageRow> ReadLibraryRows(SqliteDataReader reader)
    {
        var list = new List<PackageRow>();
        while (reader.Read())
        {
            list.Add(new PackageRow
            {
                Id = reader.GetInt64(0),
                ScanRootId = reader.GetInt64(1),
                FilePath = reader.GetString(2),
                FileName = reader.GetString(3),
                NormalizedPath = NullableString(reader, 4),
                VolumeSerial = NullableULong(reader, 5),
                FileIdHigh = NullableULong(reader, 6),
                FileIdLow = NullableULong(reader, 7),
                FileSize = reader.IsDBNull(8) ? 0 : reader.GetInt64(8),
                DisplayName = NullableString(reader, 9),
                BundleId = NullableString(reader, 10),
                Version = NullableString(reader, 11),
                Build = NullableString(reader, 12),
                MinOs = NullableString(reader, 13),
                AppDirName = NullableString(reader, 14),
                DeviceFamily = NullableString(reader, 15),
                Arch = NullableString(reader, 16),
                AppSize = reader.IsDBNull(17) ? 0 : reader.GetInt64(17),
                IconKey = NullableString(reader, 18),
                LaunchImageJson = NullableString(reader, 19),
                OriginKind = NullableString(reader, 20),
                CryptState = NullableString(reader, 21),
                CryptDetail = NullableString(reader, 22),
                ParseState = NullableString(reader, 23) ?? ParseStates.Pending,
                ParseError = NullableString(reader, 24),
                ExistsFlag = reader.IsDBNull(25) || reader.GetInt64(25) != 0,
            });
        }

        return list;
    }

    private static List<PackageRow> ReadRows(SqliteDataReader reader)
    {
        var list = new List<PackageRow>();
        while (reader.Read())
        {
            var row = new PackageRow
            {
                Id = reader.GetInt64(0),
                ScanRootId = reader.GetInt64(1),
                FilePath = reader.GetString(2),
                FileName = reader.GetString(3),
                NormalizedPath = NullableString(reader, 4),
                IdentityKind = reader.GetString(5) == nameof(IdentityKind.PathFallback)
                    ? IdentityKind.PathFallback
                    : IdentityKind.FileId,
                VolumeSerial = NullableULong(reader, 6),
                FileIdHigh = NullableULong(reader, 7),
                FileIdLow = NullableULong(reader, 8),
                FileSize = reader.IsDBNull(9) ? 0 : reader.GetInt64(9),
                FileMtimeUtc = NullableString(reader, 10) ?? "",
                ContentHash = NullableString(reader, 11),
                DisplayName = NullableString(reader, 12),
                BundleId = NullableString(reader, 13),
                Version = NullableString(reader, 14),
                Build = NullableString(reader, 15),
                MinOs = NullableString(reader, 16),
                AppDirName = NullableString(reader, 17),
                Sdk = NullableString(reader, 18),
                DeviceFamily = NullableString(reader, 19),
                RequiredCaps = NullableString(reader, 20),
                Arch = NullableString(reader, 21),
                CompressedSize = reader.IsDBNull(22) ? 0 : reader.GetInt64(22),
                UncompressedSize = reader.IsDBNull(23) ? 0 : reader.GetInt64(23),
                PayloadSize = reader.IsDBNull(24) ? 0 : reader.GetInt64(24),
                AppSize = reader.IsDBNull(25) ? 0 : reader.GetInt64(25),
                ExecutableSize = reader.IsDBNull(26) ? 0 : reader.GetInt64(26),
                FrameworksSize = reader.IsDBNull(27) ? 0 : reader.GetInt64(27),
                PlugInsSize = reader.IsDBNull(28) ? 0 : reader.GetInt64(28),
                IconKey = NullableString(reader, 29),
                LaunchImageJson = NullableString(reader, 30),
                OriginKind = NullableString(reader, 31),
                CryptState = NullableString(reader, 32),
                CryptDetail = NullableString(reader, 33),
                ParseVersion = reader.IsDBNull(34) ? 0 : reader.GetInt32(34),
                ParseState = NullableString(reader, 35) ?? ParseStates.Pending,
                ParseError = NullableString(reader, 36),
                ExistsFlag = reader.IsDBNull(37) || reader.GetInt64(37) != 0,
                FirstSeenUtc = NullableString(reader, 38),
                LastSeenUtc = NullableString(reader, 39),
                LastInstallUtc = NullableString(reader, 40),
                LastInstallUdid = NullableString(reader, 41),
            };
            list.Add(row);
        }

        return list;
    }

    private static string[] SplitColumns(string columns) => columns.Split(',', StringSplitOptions.TrimEntries);

    private static string Values(string columns) =>
        string.Join(", ", SplitColumns(columns).Select(c => "$" + c));

    private static string Assignments(string columns) =>
        string.Join(", ", SplitColumns(columns).Select(c => c + " = $" + c));

    private static void Bind(SqliteCommand cmd, PackageRow row, bool includeId)
    {
        var idx = 0;
        var reuse = cmd.Parameters.Count > 0;
        void Set(string name, object? value)
        {
            var dbVal = value ?? DBNull.Value;
            if (reuse) cmd.Parameters[idx++].Value = dbVal;
            else cmd.Parameters.AddWithValue(name, dbVal);
        }

        Set("$ScanRootId", row.ScanRootId);
        Set("$FilePath", row.FilePath);
        Set("$FileName", row.FileName);
        Set("$NormalizedPath", row.NormalizedPath);
        Set("$IdentityKind", row.IdentityKind.ToString());
        Set("$VolumeSerial", RowToLong(row.VolumeSerial));
        Set("$FileIdHigh", RowToLong(row.FileIdHigh));
        Set("$FileIdLow", RowToLong(row.FileIdLow));
        Set("$FileSize", row.FileSize);
        Set("$FileMtimeUtc", row.FileMtimeUtc);
        Set("$ContentHash", row.ContentHash);
        Set("$DisplayName", row.DisplayName);
        Set("$BundleId", row.BundleId);
        Set("$Version", row.Version);
        Set("$Build", row.Build);
        Set("$MinOs", row.MinOs);
        Set("$AppDirName", row.AppDirName);
        Set("$Sdk", row.Sdk);
        Set("$DeviceFamily", row.DeviceFamily);
        Set("$RequiredCaps", row.RequiredCaps);
        Set("$Arch", row.Arch);
        Set("$CompressedSize", row.CompressedSize);
        Set("$UncompressedSize", row.UncompressedSize);
        Set("$PayloadSize", row.PayloadSize);
        Set("$AppSize", row.AppSize);
        Set("$ExecutableSize", row.ExecutableSize);
        Set("$FrameworksSize", row.FrameworksSize);
        Set("$PlugInsSize", row.PlugInsSize);
        Set("$IconKey", row.IconKey);
        Set("$LaunchImageJson", row.LaunchImageJson);
        Set("$OriginKind", row.OriginKind);
        Set("$CryptState", row.CryptState);
        Set("$CryptDetail", row.CryptDetail);
        Set("$ParseVersion", row.ParseVersion);
        Set("$ParseState", row.ParseState);
        Set("$ParseError", row.ParseError);
        Set("$ExistsFlag", row.ExistsFlag ? 1 : 0);
        Set("$FirstSeenUtc", row.FirstSeenUtc);
        Set("$LastSeenUtc", row.LastSeenUtc);
        Set("$LastInstallUtc", row.LastInstallUtc);
        Set("$LastInstallUdid", row.LastInstallUdid);
        if (includeId) Set("$id", row.Id);

        if (!reuse)
        {
            var expected = includeId ? UpdateParamNames : InsertParamNames;
            if (cmd.Parameters.Count != expected.Length)
            {
                throw new InvalidOperationException(
                    $"PackageStore.Bind parameter count mismatch: got {cmd.Parameters.Count}, expected {expected.Length}.");
            }

            for (var i = 0; i < expected.Length; i++)
            {
                if (!string.Equals(cmd.Parameters[i].ParameterName, expected[i], StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"PackageStore.Bind parameter order mismatch at index {i}: got '{cmd.Parameters[i].ParameterName}', expected '{expected[i]}'.");
                }
            }
        }
    }

    private static long? RowToLong(ulong? value) => value is null ? null : unchecked((long)value.Value);

    private static ulong? NullableULong(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : unchecked((ulong)reader.GetInt64(ordinal));

    private static string? NullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);
}

/// <summary><c>Devices</c>：设备刷新时写最后快照（M2 只写刷新拿得到的字段）。</summary>
internal static class DeviceStore
{
    private const string UpsertSql = """
        INSERT INTO Devices (Udid, Name, ProductType, IosVersion, CpuArch, TotalBytes, FreeBytes, LastSeenUtc)
        VALUES ($udid, $name, $product, $ios, $cpu, $total, $free, $seen)
        ON CONFLICT(Udid) DO UPDATE SET
          Name = excluded.Name, ProductType = excluded.ProductType, IosVersion = excluded.IosVersion,
          CpuArch = excluded.CpuArch, TotalBytes = excluded.TotalBytes, FreeBytes = excluded.FreeBytes,
          LastSeenUtc = excluded.LastSeenUtc;
        """;

    public static void Upsert(AppDatabase db, DeviceRow row) => db.Write(conn => UpsertCore(conn, null, row));

    private static int UpsertCore(Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction? tx, DeviceRow row)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = UpsertSql;
        cmd.Parameters.AddWithValue("$udid", row.Udid);
        cmd.Parameters.AddWithValue("$name", (object?)row.Name ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$product", (object?)row.ProductType ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$ios", (object?)row.IosVersion ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$cpu", (object?)row.CpuArch ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$total", (object?)row.TotalBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$free", (object?)row.FreeBytes ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$seen", (object?)row.LastSeenUtc ?? DBNull.Value);
        return cmd.ExecuteNonQuery();
    }

    public static DeviceRow? Find(AppDatabase db, string udid) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT Udid, Name, ProductType, IosVersion, CpuArch, TotalBytes, FreeBytes, LastSeenUtc FROM Devices WHERE Udid = $udid;";
        cmd.Parameters.AddWithValue("$udid", udid);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return null;
        return new DeviceRow
        {
            Udid = reader.GetString(0),
            Name = reader.IsDBNull(1) ? null : reader.GetString(1),
            ProductType = reader.IsDBNull(2) ? null : reader.GetString(2),
            IosVersion = reader.IsDBNull(3) ? null : reader.GetString(3),
            CpuArch = reader.IsDBNull(4) ? null : reader.GetString(4),
            TotalBytes = reader.IsDBNull(5) ? null : reader.GetInt64(5),
            FreeBytes = reader.IsDBNull(6) ? null : reader.GetInt64(6),
            LastSeenUtc = reader.IsDBNull(7) ? null : reader.GetString(7),
        };
    });
}

/// <summary><c>Settings</c>：值统一存字符串（JSON），坏值回默认（docs/09 §3.2）。</summary>
internal static class SettingsStore
{
    public const string LogToFile = "Log.ToFile";

    /// <summary>日志面板模式（<c>simple</c> / <c>detail</c>）；b3a 新增，默认简洁（docs/08 §3.1）。</summary>
    public const string LogPanelMode = "Log.PanelMode";

    public static string? GetString(AppDatabase db, string key)
    {
        if (db.SettingsFile is { } sf) return sf.GetString(key);
        return db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Value FROM Settings WHERE Key = $key;";
            cmd.Parameters.AddWithValue("$key", key);
            return cmd.ExecuteScalar() as string;
        });
    }

    public static bool GetBool(AppDatabase db, string key, bool fallback) => ParseBool(GetString(db, key), fallback);

    /// <summary>启动期批量读取全部设置（挂载 <see cref="AppSettingsFile"/> 时直接读内存快照，否则一次 SELECT）。</summary>
    public static IReadOnlyDictionary<string, string?> GetAll(AppDatabase db)
    {
        if (db.SettingsFile is { } sf)
        {
            var snap = sf.Snapshot();
            var result = new Dictionary<string, string?>(snap.Count, StringComparer.Ordinal);
            foreach (var pair in snap)
                result[pair.Key] = pair.Value;
            return result;
        }

        return db.Read(conn =>
        {
            var map = new Dictionary<string, string?>(StringComparer.Ordinal);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT Key, Value FROM Settings;";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0)) continue;
                map[reader.GetString(0)] = reader.IsDBNull(1) ? null : reader.GetString(1);
            }

            return (IReadOnlyDictionary<string, string?>)map;
        });
    }

    /// <summary>与 <see cref="GetBool"/> 相同的布尔解析规则（Trim + 去引号 + bool.TryParse）。</summary>
    public static bool ParseBool(string? raw, bool fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var trimmed = raw.Trim().Trim('"');
        return bool.TryParse(trimmed, out var value) ? value : fallback;
    }

    /// <summary>
    /// Settings 表 upsert 的唯一实现（T7，2026-11-03）：原来 `SetString` / `SetMany` / `LayoutStore` 三处各写一份 SQL，
    /// 改表结构要同步三处。现在只有这里一份，另外两处都调它。
    /// </summary>
    private static int Upsert(SqliteConnection conn, SqliteTransaction? tx, string key, string value)
    {
        using var cmd = conn.CreateCommand();
        if (tx is not null) cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO Settings (Key, Value) VALUES ($key, $value)
            ON CONFLICT(Key) DO UPDATE SET Value = excluded.Value;
            """;
        cmd.Parameters.AddWithValue("$key", key);
        cmd.Parameters.AddWithValue("$value", value);
        return cmd.ExecuteNonQuery();
    }

    /// <summary>
    /// 多键一次事务写入（审查 N7，2026-11-03）：设置窗口「应用」一次写 ~10 个键，
    /// 逐个 fire-and-forget 会丢失败、关程序可能来不及写；这里一次事务 + 调用方可 await。
    /// </summary>
    public static void SetMany(AppDatabase db, IReadOnlyList<KeyValuePair<string, string>> values)
    {
        if (db.SettingsFile is { } sf)
        {
            if (values.Count == 0) return;
            sf.SetBatch(values);
            sf.SaveIfDirty();
            return;
        }

        db.Write(conn =>
        {
            if (values.Count == 0) return 0;

            using var tx = conn.BeginTransaction();
            foreach (var pair in values) Upsert(conn, tx, pair.Key, pair.Value);
            tx.Commit();
            return values.Count;
        });
    }

    public static void SetString(AppDatabase db, string key, string value)
    {
        if (db.SettingsFile is { } sf)
        {
            sf.SetString(key, value);
            sf.SaveIfDirty();
            return;
        }

        db.Write(conn => Upsert(conn, null, key, value));
    }
}

using System.Globalization;
using CyDownloadRefresh.Core.Diagnostics;
using Microsoft.Data.Sqlite;
using System.IO;

namespace CyDownloadRefresh.Core.Index;

/// <summary>`archive_pool` 的一行：pool 里的一个 deb（含它在磁盘上的相对路径）。</summary>
public sealed record LibraryPoolEntry(
    string PackageId,
    string Version,
    string Architecture,
    string Repo,
    string RelativePath,
    long Bytes,
    string? Sha256,
    string? AcquiredAt,
    string? DisplayName = null);

/// <summary>分组里的一个成员（含它是不是根）。</summary>
public sealed record LibraryGroupItem(
    string PackageId,
    string Version,
    string Architecture,
    string Repo,
    bool IsRoot,
    int Position);

/// <summary>一次导出里的一个根插件：组头 + 它的整个依赖闭包。</summary>
public sealed record LibraryGroup(
    long Id,
    long RunId,
    string RootPackage,
    string RootVersion,
    string Target,
    string CreatedAt,
    string? ExportDir,
    IReadOnlyList<LibraryGroupItem> Items,
    string? DisplayName = null,
    IReadOnlyList<long>? GroupIds = null)
{
    public override string ToString() => $"{RootPackage} {RootVersion}（{Items.Count} 个）";
}

/// <summary>落库用的分组草稿（还没拿到 group id）。</summary>
public sealed record LibraryGroupDraft(
    string RootPackage,
    string RootVersion,
    IReadOnlyList<LibraryGroupItem> Items,
    string? DisplayName = null,
    IReadOnlyList<long>? GroupIds = null);

/// <summary>「已移除插件」的统计（清理前预览）。</summary>
public sealed record PoolCleanupStats(int Entries, int Files, long Bytes);

/// <summary>清理结果：删了多少台账行 / 文件 / 字节，多少个文件删失败。</summary>
public sealed record PoolCleanupResult(int DeletedRows, int DeletedFiles, long DeletedBytes, int FailedFiles);

/// <summary>资料库条目唯一键（对应 `archive_pool` 主键）。</summary>
public sealed record PoolEntryKey(string PackageId, string Version, string Architecture, string Repo);

/// <summary>删除选中记录（可选同步删未被引用的物理 .deb）的结果。</summary>
public sealed record LibraryDeleteResult(int DeletedGroups, int DeletedPoolRows, int DeletedFiles, long DeletedBytes, int FailedFiles);

/// <summary>
/// 资料库分组与 pool 台账（schema v2，docs/01 §7.1 / §8.2）。
/// <para>
/// 行为对齐 `iDeviceInstaller` 的资料库：**一次导出 = 一个 run；每个用户选中的插件 = 一个组；
/// 组里是它这一趟的整个依赖闭包**。同一份 deb 可以出现在多个组里（插件各自的闭包有交集），
/// 这是「按插件的闭包」而不是「按文件去重」。
/// </para>
/// <para>故意不做「求解期写入」：求解可能失败/被放弃，只有**导出成功那一刻**的事实才写进来。</para>
/// </summary>
public sealed class LibraryStore
{
    private readonly ArchiveDatabase _database;
    private readonly ILogSink _log;

    public LibraryStore(ArchiveDatabase database, ILogSink? log = null)
    {
        ArgumentNullException.ThrowIfNull(database);
        _database = database;
        _log = log ?? NullLogSink.Instance;
    }

    /// <summary>
    /// 一次导出落库：写完 pool 台账 + 每个根插件一组（同一事务）。
    /// <returns>本次的 run_id（同一次导出的多个组共用一个，便于将来整批删除）。</returns>
    /// </summary>
    public long SaveRun(
        string target,
        string? exportDirectory,
        IReadOnlyList<LibraryGroupDraft> groups,
        IReadOnlyList<LibraryPoolEntry> pool,
        DateTimeOffset now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        ArgumentNullException.ThrowIfNull(groups);
        ArgumentNullException.ThrowIfNull(pool);

        var stamp = now.ToString("O", CultureInfo.InvariantCulture);

        return _database.Write(conn =>
        {
            using var transaction = conn.BeginTransaction();

            var runId = NextRunId(conn, transaction);

            foreach (var entry in pool) UpsertPool(conn, transaction, entry);

            foreach (var group in groups)
            {
                var groupId = InsertGroup(conn, transaction, runId, target, exportDirectory, stamp, group);
                var position = 0;
                foreach (var item in group.Items.OrderBy(item => item.Position))
                {
                    InsertItem(conn, transaction, groupId, item, position++);
                }
            }

            transaction.Commit();
            _log.Write($"[library] 写入 run {runId}：{groups.Count} 组，pool {pool.Count} 条");
            return runId;
        });
    }

    /// <summary>只写 pool 台账（启动时把磁盘上已下载但没登记过的 deb 补进来）。返回写入条数。</summary>
    public int UpsertPool(IReadOnlyList<LibraryPoolEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0) return 0;

        return _database.Write(conn =>
        {
            using var transaction = conn.BeginTransaction();
            foreach (var entry in entries) UpsertPool(conn, transaction, entry);
            transaction.Commit();
            return entries.Count;
        });
    }
    /// <summary>按时间倒序读所有分组（含成员）。</summary>
    public IReadOnlyList<LibraryGroup> LoadGroups() => _database.Read(conn =>
    {
        var groups = new List<LibraryGroup>();

        using (var command = conn.CreateCommand())
        {
            command.CommandText = """
                SELECT id, run_id, root_package, root_version, target, created_at, export_dir, display_name
                FROM library_groups ORDER BY id DESC;
                """;

            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                groups.Add(new LibraryGroup(
                    Id: reader.GetInt64(0),
                    RunId: reader.GetInt64(1),
                    RootPackage: reader.GetString(2),
                    RootVersion: reader.GetString(3),
                    Target: reader.GetString(4),
                    CreatedAt: reader.GetString(5),
                    ExportDir: reader.IsDBNull(6) ? null : reader.GetString(6),
                    Items: [],
                    DisplayName: reader.IsDBNull(7) ? null : reader.GetString(7)));
            }
        }

        if (groups.Count == 0) return groups;

        var byId = groups.ToDictionary(group => group.Id);
        using (var command = conn.CreateCommand())
        {
            command.CommandText = """
                SELECT group_id, package_id, version, architecture, repo, is_root, position
                FROM library_group_items ORDER BY group_id, position;
                """;

            using var reader = command.ExecuteReader();
            var items = new Dictionary<long, List<LibraryGroupItem>>();
            while (reader.Read())
            {
                var groupId = reader.GetInt64(0);
                if (!items.TryGetValue(groupId, out var list))
                {
                    list = [];
                    items[groupId] = list;
                }

                list.Add(new LibraryGroupItem(
                    PackageId: reader.GetString(1),
                    Version: reader.GetString(2),
                    Architecture: reader.GetString(3),
                    Repo: reader.GetString(4),
                    IsRoot: reader.GetInt64(5) != 0,
                    Position: reader.GetInt32(6)));
            }

            return groups
                .Select(group => byId[group.Id] with
                {
                    Items = items.TryGetValue(group.Id, out var list) ? list : [],
                })
                .ToList();
        }
    });

    /// <summary>读 pool 台账（按加入时间倒序）。</summary>
    public IReadOnlyList<LibraryPoolEntry> LoadPool() => _database.Read(conn =>
    {
        using var command = conn.CreateCommand();
        command.CommandText = """
            SELECT package_id, version, architecture, COALESCE(repo, '') , rel_path, bytes, sha256, acquired_at,
                   display_name
            FROM archive_pool ORDER BY acquired_at DESC, package_id;
            """;

        using var reader = command.ExecuteReader();
        var rows = new List<LibraryPoolEntry>();
        while (reader.Read())
        {
            rows.Add(new LibraryPoolEntry(
                PackageId: reader.GetString(0),
                Version: reader.GetString(1),
                Architecture: reader.GetString(2),
                Repo: reader.GetString(3),
                RelativePath: reader.GetString(4),
                Bytes: reader.GetInt64(5),
                Sha256: reader.IsDBNull(6) ? null : reader.GetString(6),
                AcquiredAt: reader.IsDBNull(7) ? null : reader.GetString(7),
                DisplayName: reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return rows;
    });

    public int CountGroups() => _database.Read(conn =>
    {
        using var command = conn.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM library_groups;";
        return Convert.ToInt32(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    });

    /// <summary>整组删除（级联删成员）；返回是否删到了。</summary>
    public bool DeleteGroup(long groupId) => _database.Write(conn =>
    {
        using var command = conn.CreateCommand();
        command.CommandText = "DELETE FROM library_groups WHERE id = $id;";
        command.Parameters.AddWithValue("$id", groupId);
        return command.ExecuteNonQuery() > 0;
    });

    /// <summary>
    /// 引用计数删除选中的分组与/或单独的 pool 行；仅在 <paramref name="deleteDiskFiles"/> 为 true
    /// 且无其它 `archive_pool` 行引用同一 `rel_path` 时删除磁盘 `.deb` 文件（越界/符号链接/在途 pin 均拒绝删除）。
    /// </summary>
    public LibraryDeleteResult DeleteEntries(
        IReadOnlyCollection<long> groupIds,
        IReadOnlyCollection<PoolEntryKey> poolKeys,
        string poolDirectory,
        bool deleteDiskFiles,
        ILogSink? log = null)
    {
        ArgumentNullException.ThrowIfNull(groupIds);
        ArgumentNullException.ThrowIfNull(poolKeys);
        if (deleteDiskFiles)
            ArgumentException.ThrowIfNullOrWhiteSpace(poolDirectory);

        var sink = log ?? _log;
        var distinctGroups = groupIds.Distinct().ToList();
        var distinctPool = poolKeys
            .Where(k => !string.IsNullOrWhiteSpace(k.PackageId))
            .Distinct()
            .ToList();
        if (distinctGroups.Count == 0 && distinctPool.Count == 0)
            return new LibraryDeleteResult(0, 0, 0, 0, 0);

        var deletedGroups = 0;
        var deletedPoolRows = 0;

        var candidateFiles = _database.Write(conn =>
        {
            using var transaction = conn.BeginTransaction();
            var groupMemberKeys = new HashSet<PoolEntryKey>();

            if (deleteDiskFiles && distinctGroups.Count > 0)
            {
                foreach (var chunk in distinctGroups.Chunk(400))
                {
                    using var selectMembers = conn.CreateCommand();
                    selectMembers.Transaction = transaction;
                    var names = new string[chunk.Length];
                    for (var i = 0; i < chunk.Length; i++)
                    {
                        names[i] = "$gid" + i;
                        selectMembers.Parameters.AddWithValue(names[i], chunk[i]);
                    }
                    selectMembers.CommandText =
                        "SELECT DISTINCT package_id, version, architecture, COALESCE(repo, '') " +
                        "FROM library_group_items WHERE group_id IN (" + string.Join(", ", names) + ");";
                    using var reader = selectMembers.ExecuteReader();
                    while (reader.Read())
                    {
                        groupMemberKeys.Add(new PoolEntryKey(
                            reader.GetString(0),
                            reader.GetString(1),
                            reader.GetString(2),
                            reader.GetString(3)));
                    }
                }
            }

            foreach (var chunk in distinctGroups.Chunk(400))
            {
                using var delGroup = conn.CreateCommand();
                delGroup.Transaction = transaction;
                var names = new string[chunk.Length];
                for (var i = 0; i < chunk.Length; i++)
                {
                    names[i] = "$gid" + i;
                    delGroup.Parameters.AddWithValue(names[i], chunk[i]);
                }
                delGroup.CommandText = "DELETE FROM library_groups WHERE id IN (" + string.Join(", ", names) + ");";
                deletedGroups += delGroup.ExecuteNonQuery();
            }

            // 显式选中的 pool 行：先从 library_group_items 移除关联
            foreach (var key in distinctPool)
            {
                using var delItem = conn.CreateCommand();
                delItem.Transaction = transaction;
                delItem.CommandText = """
                    DELETE FROM library_group_items
                    WHERE package_id = $pkg AND version = $ver AND architecture = $arch
                      AND COALESCE(repo, '') = $repo;
                    """;
                delItem.Parameters.AddWithValue("$pkg", key.PackageId);
                delItem.Parameters.AddWithValue("$ver", key.Version);
                delItem.Parameters.AddWithValue("$arch", key.Architecture);
                delItem.Parameters.AddWithValue("$repo", key.Repo);
                delItem.ExecuteNonQuery();
            }

            var poolToDelete = new HashSet<PoolEntryKey>(distinctPool);
            if (deleteDiskFiles && groupMemberKeys.Count > 0)
            {
                foreach (var key in groupMemberKeys)
                {
                    if (poolToDelete.Contains(key)) continue;
                    using var stillInGroup = conn.CreateCommand();
                    stillInGroup.Transaction = transaction;
                    stillInGroup.CommandText = """
                        SELECT 1 FROM library_group_items
                        WHERE package_id = $pkg AND version = $ver AND architecture = $arch
                          AND COALESCE(repo, '') = $repo
                        LIMIT 1;
                        """;
                    stillInGroup.Parameters.AddWithValue("$pkg", key.PackageId);
                    stillInGroup.Parameters.AddWithValue("$ver", key.Version);
                    stillInGroup.Parameters.AddWithValue("$arch", key.Architecture);
                    stillInGroup.Parameters.AddWithValue("$repo", key.Repo);
                    if (stillInGroup.ExecuteScalar() is null)
                        poolToDelete.Add(key);
                }
            }

            var orphanPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var key in poolToDelete)
            {
                if (deleteDiskFiles)
                {
                    using var selPath = conn.CreateCommand();
                    selPath.Transaction = transaction;
                    selPath.CommandText = """
                        SELECT rel_path FROM archive_pool
                        WHERE package_id = $pkg AND version = $ver AND architecture = $arch
                          AND COALESCE(repo, '') = $repo;
                        """;
                    selPath.Parameters.AddWithValue("$pkg", key.PackageId);
                    selPath.Parameters.AddWithValue("$ver", key.Version);
                    selPath.Parameters.AddWithValue("$arch", key.Architecture);
                    selPath.Parameters.AddWithValue("$repo", key.Repo);
                    using var reader = selPath.ExecuteReader();
                    while (reader.Read())
                        orphanPaths.Add(reader.GetString(0));
                }

                using var delPool = conn.CreateCommand();
                delPool.Transaction = transaction;
                delPool.CommandText = """
                    DELETE FROM archive_pool
                    WHERE package_id = $pkg AND version = $ver AND architecture = $arch
                      AND COALESCE(repo, '') = $repo;
                    """;
                delPool.Parameters.AddWithValue("$pkg", key.PackageId);
                delPool.Parameters.AddWithValue("$ver", key.Version);
                delPool.Parameters.AddWithValue("$arch", key.Architecture);
                delPool.Parameters.AddWithValue("$repo", key.Repo);
                deletedPoolRows += delPool.ExecuteNonQuery();
            }

            if (distinctPool.Count > 0)
            {
                using var cleanEmptyGroups = conn.CreateCommand();
                cleanEmptyGroups.Transaction = transaction;
                cleanEmptyGroups.CommandText = """
                    DELETE FROM library_groups
                    WHERE NOT EXISTS (SELECT 1 FROM library_group_items i WHERE i.group_id = library_groups.id);
                    """;
                deletedGroups += cleanEmptyGroups.ExecuteNonQuery();
            }

            var toDeleteFiles = new List<string>();
            if (deleteDiskFiles && orphanPaths.Count > 0)
            {
                var keepPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using var keepCmd = conn.CreateCommand();
                keepCmd.Transaction = transaction;
                keepCmd.CommandText = "SELECT DISTINCT rel_path FROM archive_pool;";
                using var reader = keepCmd.ExecuteReader();
                while (reader.Read())
                {
                    var p = reader.GetString(0);
                    keepPaths.Add(p);
                    keepPaths.Add(p.Replace('\\', '/'));
                }

                foreach (var p in orphanPaths)
                {
                    if (!keepPaths.Contains(p) && !keepPaths.Contains(p.Replace('\\', '/')))
                        toDeleteFiles.Add(p);
                }
            }

            transaction.Commit();
            return toDeleteFiles;
        });

        var deletedFiles = 0;
        var failedFiles = 0;
        var deletedBytes = 0L;

        if (deleteDiskFiles && candidateFiles.Count > 0)
        {
            foreach (var file in candidateFiles)
            {
                if (!PoolStore.TryResolveConfinedUnder(poolDirectory, file, out var full))
                {
                    failedFiles++;
                    sink.Write($"[pool] 拒绝删除越界或符号链接路径：{file}");
                    continue;
                }

                var objectLock = PoolStore.GetObjectLock(full);
                var relAlt = file.Contains('\\') ? file.Replace('\\', '/') : file.Replace('/', '\\');
                lock (objectLock)
                {
                    try
                    {
                        BeforeFileDeleteForTest?.Invoke();
                        if (PoolStore.IsObjectPinnedLocked(full))
                            continue;

                        var stillReferenced = _database.Read(conn =>
                        {
                            using var check = conn.CreateCommand();
                            check.CommandText = "SELECT 1 FROM archive_pool WHERE rel_path = $rel OR rel_path = $relAlt LIMIT 1;";
                            check.Parameters.AddWithValue("$rel", file);
                            check.Parameters.AddWithValue("$relAlt", relAlt);
                            return check.ExecuteScalar() is not null;
                        });
                        if (stillReferenced)
                            continue;

                        if (File.Exists(full))
                        {
                            var length = new FileInfo(full).Length;
                            File.Delete(full);
                            deletedBytes += length;
                            deletedFiles++;
                        }
                    }
                    catch (IOException ex)
                    {
                        failedFiles++;
                        sink.Write($"[pool] 删除 {full} 失败：{ex.Message}");
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        failedFiles++;
                        sink.Write($"[pool] 删除 {full} 被拒绝：{ex.Message}");
                    }
                }
            }
        }

        sink.Write($"[library] 删除完成：组 {deletedGroups} 个，pool {deletedPoolRows} 行，文件 {deletedFiles} 个（{deletedBytes:N0} B），失败 {failedFiles}");
        return new LibraryDeleteResult(deletedGroups, deletedPoolRows, deletedFiles, deletedBytes, failedFiles);
    }

    /// <summary>删除缺失物理文件对应的台账记录及仅含缺失项的空历史分组；返回删除的 pool 行数。</summary>
    public int DeleteMissingEntries(IReadOnlySet<string> missingRelativePaths)
    {
        ArgumentNullException.ThrowIfNull(missingRelativePaths);
        if (missingRelativePaths.Count == 0) return 0;

        return _database.Write(conn =>
        {
            using var transaction = conn.BeginTransaction();
            var deletedPool = 0;

            var candidates = new List<LibraryPoolEntry>();
            using (var select = conn.CreateCommand())
            {
                select.Transaction = transaction;
                select.CommandText = """
                    SELECT package_id, version, architecture, COALESCE(repo, ''), rel_path, bytes, sha256, acquired_at, display_name
                    FROM archive_pool;
                    """;
                using var reader = select.ExecuteReader();
                while (reader.Read())
                {
                    var relPath = reader.GetString(4);
                    if (!missingRelativePaths.Contains(relPath)) continue;
                    candidates.Add(new LibraryPoolEntry(
                        PackageId: reader.GetString(0),
                        Version: reader.GetString(1),
                        Architecture: reader.GetString(2),
                        Repo: reader.GetString(3),
                        RelativePath: relPath,
                        Bytes: reader.GetInt64(5),
                        Sha256: reader.IsDBNull(6) ? null : reader.GetString(6),
                        AcquiredAt: reader.IsDBNull(7) ? null : reader.GetString(7),
                        DisplayName: reader.IsDBNull(8) ? null : reader.GetString(8)));
                }
            }

            foreach (var row in candidates)
            {
                using (var delItem = conn.CreateCommand())
                {
                    delItem.Transaction = transaction;
                    delItem.CommandText = """
                        DELETE FROM library_group_items
                        WHERE package_id = $pkg AND version = $ver AND architecture = $arch
                          AND COALESCE(repo, '') = $repo;
                        """;
                    delItem.Parameters.AddWithValue("$pkg", row.PackageId);
                    delItem.Parameters.AddWithValue("$ver", row.Version);
                    delItem.Parameters.AddWithValue("$arch", row.Architecture);
                    delItem.Parameters.AddWithValue("$repo", row.Repo);
                    delItem.ExecuteNonQuery();
                }

                using (var delPool = conn.CreateCommand())
                {
                    delPool.Transaction = transaction;
                    delPool.CommandText = """
                        DELETE FROM archive_pool
                        WHERE package_id = $pkg AND version = $ver AND architecture = $arch AND COALESCE(repo, '') = $repo;
                        """;
                    delPool.Parameters.AddWithValue("$pkg", row.PackageId);
                    delPool.Parameters.AddWithValue("$ver", row.Version);
                    delPool.Parameters.AddWithValue("$arch", row.Architecture);
                    delPool.Parameters.AddWithValue("$repo", row.Repo);
                    deletedPool += delPool.ExecuteNonQuery();
                }
            }

            if (deletedPool > 0)
            {
                using var cleanEmptyGroups = conn.CreateCommand();
                cleanEmptyGroups.Transaction = transaction;
                cleanEmptyGroups.CommandText = """
                    DELETE FROM library_groups
                    WHERE NOT EXISTS (SELECT 1 FROM library_group_items i WHERE i.group_id = library_groups.id);
                    """;
                cleanEmptyGroups.ExecuteNonQuery();
            }

            transaction.Commit();
            _log.Write($"[library] 已清理缺失文件记录：pool {deletedPool} 条");
            return deletedPool;
        });
    }

    /// <summary>
    /// 「已从资料库移除的插件」统计：`archive_pool` 里没有任何分组引用的记录。
    /// 文件数按**内容寻址**去重：多个包指向同一个 objects 文件时只算一次。
    /// </summary>
    public PoolCleanupStats CountUnreferencedPool(
        IReadOnlyCollection<string>? protectedPackageIds = null,
        bool protectDeviceExports = true)
        => _database.Read(conn =>
        {
            var (rows, files) = LoadUnreferenced(conn, protectedPackageIds, protectDeviceExports, out var bytes);
            return new PoolCleanupStats(rows.Count, files.Count, bytes);
        });

    /// <summary>
    /// 删除「已从资料库移除的插件」的实体文件与台账行。
    /// <para>
    /// 只删**没有被任何分组引用**的 pool 记录；文件按内容寻址共享——同一 objects 文件还被别的记录引用时保留。
    /// 文件删不掉不算失败（记在 <see cref="PoolCleanupResult.FailedFiles"/>），台账照删，下次还能再清。
    /// </para>
    /// </summary>
    internal Action? BeforeFileDeleteForTest { get; set; }

    public PoolCleanupResult DeleteUnreferencedPool(
        string poolDirectory,
        Diagnostics.ILogSink? log = null,
        IReadOnlyCollection<string>? protectedPackageIds = null,
        bool protectDeviceExports = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(poolDirectory);
        var sink = log ?? Diagnostics.NullLogSink.Instance;

        var deletedRows = 0;
        var deletedFiles = 0;
        var failedFiles = 0;
        var deletedBytes = 0L;

        var files = _database.Write(conn =>
        {
            var (rows, unreferencedFiles) = LoadUnreferenced(conn, protectedPackageIds, protectDeviceExports, out _);
            if (rows.Count == 0) return [];

            using var transaction = conn.BeginTransaction();

            foreach (var row in rows)
            {
                using var delete = conn.CreateCommand();
                delete.Transaction = transaction;
                delete.CommandText = """
                    DELETE FROM archive_pool
                    WHERE package_id = $pkg AND version = $ver AND architecture = $arch AND COALESCE(repo, '') = $repo;
                    """;
                delete.Parameters.AddWithValue("$pkg", row.PackageId);
                delete.Parameters.AddWithValue("$ver", row.Version);
                delete.Parameters.AddWithValue("$arch", row.Architecture);
                delete.Parameters.AddWithValue("$repo", row.Repo);
                deletedRows += delete.ExecuteNonQuery();
            }

            transaction.Commit();
            return unreferencedFiles;
        });

        // 文件 IO 放在 DB 写锁之外：避免几百个孤儿文件删得慢时阻塞其它写入（审查 P2-13）
        foreach (var file in files)
        {
            if (!PoolStore.TryResolveConfinedUnder(poolDirectory, file, out var full))
            {
                failedFiles++;
                sink.Write($"[pool] 拒绝删除越界或符号链接路径：{file}");
                continue;
            }

            // 在 PoolStore 分片锁内执行 DB 复查 + 删文件，防止与同 sha 并发复用写入发生 TOCTOU 误删
            var objectLock = PoolStore.GetObjectLock(full);
            var relAlt = file.Contains('\\') ? file.Replace('\\', '/') : file.Replace('/', '\\');
            lock (objectLock)
            {
                try
                {
                    BeforeFileDeleteForTest?.Invoke();

                    // P3-17：跳过仍在途写入/待落库批次持有的对象，关闭 SaveFile 放锁后到批末 UpsertPool 落库前的误删窗口
                    if (PoolStore.IsObjectPinnedLocked(full))
                    {
                        continue;
                    }

                    // M6-2：删文件前现场复查 DB 引用，避免"快照后、删前"同 sha 下载新写入行被误删文件
                    var stillReferenced = _database.Read(conn =>
                    {
                        using var check = conn.CreateCommand();
                        check.CommandText = "SELECT 1 FROM archive_pool WHERE rel_path = $rel OR rel_path = $relAlt LIMIT 1;";
                        check.Parameters.AddWithValue("$rel", file);
                        check.Parameters.AddWithValue("$relAlt", relAlt);
                        return check.ExecuteScalar() is not null;
                    });
                    if (stillReferenced)
                    {
                        continue;
                    }

                    if (File.Exists(full))
                    {
                        var length = new FileInfo(full).Length;
                        File.Delete(full);
                        deletedBytes += length;
                        deletedFiles++;
                    }
                }
                catch (IOException ex)
                {
                    failedFiles++;
                    sink.Write($"[pool] 删除 {full} 失败：{ex.Message}");
                }
                catch (UnauthorizedAccessException ex)
                {
                    failedFiles++;
                    sink.Write($"[pool] 删除 {full} 被拒绝：{ex.Message}");
                }
            }
        }

        // 补充清理磁盘上已无 DB 台账引用的孤儿对象文件（*.deb）与超时残留的临时分片（*.part）
        var objectsDir = Path.Combine(poolDirectory, PoolStore.ObjectsFolder);
        if (Directory.Exists(objectsDir))
        {
            var stalePartCutoffUtc = DateTime.UtcNow.AddMinutes(-5);
            IEnumerable<string> diskCandidates;
            try
            {
                diskCandidates = Directory.EnumerateFiles(objectsDir, "*.deb")
                    .Concat(Directory.EnumerateFiles(objectsDir, "*.part"))
                    .ToList();
            }
            catch (IOException ex)
            {
                failedFiles++;
                sink.Write($"[pool] 枚举 {objectsDir} 失败：{ex.Message}");
                diskCandidates = [];
            }
            catch (UnauthorizedAccessException ex)
            {
                failedFiles++;
                sink.Write($"[pool] 枚举 {objectsDir} 被拒绝：{ex.Message}");
                diskCandidates = [];
            }

            foreach (var candidate in diskCandidates)
            {
                var isPart = candidate.EndsWith(".part", StringComparison.OrdinalIgnoreCase);
                var rel = Path.GetRelativePath(poolDirectory, candidate);
                if (!PoolStore.TryResolveConfinedUnder(poolDirectory, rel, out var full))
                {
                    failedFiles++;
                    sink.Write($"[pool] 拒绝删除越界或符号链接路径：{rel}");
                    continue;
                }

                var objectLock = PoolStore.GetObjectLock(full);
                var relAlt = rel.Contains('\\') ? rel.Replace('\\', '/') : rel.Replace('/', '\\');
                lock (objectLock)
                {
                    try
                    {
                        if (!File.Exists(full))
                            continue;

                        if (PoolStore.IsObjectPinnedLocked(full))
                            continue;

                        if (isPart)
                        {
                            if (File.GetLastWriteTimeUtc(full) >= stalePartCutoffUtc)
                                continue;
                        }
                        else
                        {
                            var stillReferenced = _database.Read(conn =>
                            {
                                using var check = conn.CreateCommand();
                                check.CommandText = "SELECT 1 FROM archive_pool WHERE rel_path = $rel OR rel_path = $relAlt LIMIT 1;";
                                check.Parameters.AddWithValue("$rel", rel);
                                check.Parameters.AddWithValue("$relAlt", relAlt);
                                return check.ExecuteScalar() is not null;
                            });
                            if (stillReferenced)
                                continue;
                        }

                        var length = new FileInfo(full).Length;
                        File.Delete(full);
                        deletedBytes += length;
                        deletedFiles++;
                    }
                    catch (IOException ex)
                    {
                        failedFiles++;
                        sink.Write($"[pool] 删除 {full} 失败：{ex.Message}");
                    }
                    catch (UnauthorizedAccessException ex)
                    {
                        failedFiles++;
                        sink.Write($"[pool] 删除 {full} 被拒绝：{ex.Message}");
                    }
                }
            }
        }

        sink.Write($"[pool] 清理已移除插件：删台账 {deletedRows} 行、文件 {deletedFiles} 个（{deletedBytes:N0} B），失败 {failedFiles}");
        return new PoolCleanupResult(deletedRows, deletedFiles, deletedBytes, failedFiles);
    }

    /// <summary>找出没被任何分组引用的 pool 记录；同时算出要删的文件（按内容去重、排除仍被引用的路径）。</summary>
    private static (List<LibraryPoolEntry> Rows, List<string> Files) LoadUnreferenced(
        SqliteConnection conn,
        IReadOnlyCollection<string>? protectedPackageIds,
        bool protectDeviceExports,
        out long bytes)
    {
        using var command = conn.CreateCommand();
        command.CommandText = """
            SELECT p.package_id, p.version, p.architecture, COALESCE(p.repo, ''), p.rel_path, p.bytes,
                   p.sha256, p.acquired_at, p.display_name
            FROM archive_pool p
            WHERE NOT EXISTS (
                SELECT 1 FROM library_group_items i
                WHERE i.package_id = p.package_id
                  AND i.version = p.version
                  AND i.architecture = p.architecture
                  AND COALESCE(i.repo, '') = COALESCE(p.repo, ''))
              AND ($protectDevice = 0 OR COALESCE(p.repo, '') NOT IN ('device-cache', 'device-repack'))
              AND ($guard = 0 OR p.package_id NOT IN (SELECT value FROM json_each($protected)))
            ORDER BY p.package_id;
            """;

        var guard = protectedPackageIds is { Count: > 0 } ? 1 : 0;
        command.Parameters.AddWithValue("$protectDevice", protectDeviceExports ? 1 : 0);
        command.Parameters.AddWithValue("$guard", guard);
        command.Parameters.AddWithValue("$protected", guard == 0
            ? "[]"
            : System.Text.Json.JsonSerializer.Serialize(protectedPackageIds));

        var rows = new List<LibraryPoolEntry>();
        var orphanPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var entry = new LibraryPoolEntry(
                    PackageId: reader.GetString(0),
                    Version: reader.GetString(1),
                    Architecture: reader.GetString(2),
                    Repo: reader.GetString(3),
                    RelativePath: reader.GetString(4),
                    Bytes: reader.GetInt64(5),
                    Sha256: reader.IsDBNull(6) ? null : reader.GetString(6),
                    AcquiredAt: reader.IsDBNull(7) ? null : reader.GetString(7),
                    DisplayName: reader.IsDBNull(8) ? null : reader.GetString(8));
                rows.Add(entry);
                orphanPaths.Add(entry.RelativePath);
            }
        }

        // 仍被任何未被删除的台账记录引用的路径要保留（内容寻址：一个对象可能被多行共享，包括受 protectedPackageIds 保护的未分组行 —— 审查 B-2）
        var keepPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (orphanPaths.Count > 0)
        {
            var deletingKeys = rows
                .Select(r => $"{r.PackageId}\u0000{r.Version}\u0000{r.Architecture}\u0000{r.Repo}")
                .ToHashSet(StringComparer.Ordinal);
            using var keep = conn.CreateCommand();
            keep.CommandText = """
                SELECT package_id, version, architecture, COALESCE(repo, ''), rel_path
                FROM archive_pool;
                """;
            using var reader = keep.ExecuteReader();
            while (reader.Read())
            {
                var key = $"{reader.GetString(0)}\u0000{reader.GetString(1)}\u0000{reader.GetString(2)}\u0000{reader.GetString(3)}";
                if (!deletingKeys.Contains(key))
                    keepPaths.Add(reader.GetString(4));
            }
        }

        var files = orphanPaths.Where(path => !keepPaths.Contains(path)).ToList();
        bytes = rows.Sum(row => row.Bytes);
        return (rows, files);
    }

    /// <summary>找出台账里有、磁盘上却找不到文件的 pool 行（历史迁移/误删后修复用）。</summary>
    public IReadOnlyList<LibraryPoolEntry> LoadMissingPoolFiles(string poolDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(poolDirectory);

        return LoadPool()
            .Where(entry => !PoolStore.TryResolveConfinedUnder(poolDirectory, entry.RelativePath, out var full) || !File.Exists(full))
            .ToList();
    }

    // ── SQL 细节 ────────────────────────────────────────────────────────────

    private static long NextRunId(SqliteConnection conn, SqliteTransaction transaction)
    {
        using var command = conn.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT COALESCE(MAX(run_id), 0) + 1 FROM library_groups;";
        return Convert.ToInt64(command.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void UpsertPool(SqliteConnection conn, SqliteTransaction transaction, LibraryPoolEntry entry)
    {
        using var command = conn.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO archive_pool(package_id, version, architecture, repo, rel_path, bytes, sha256, acquired_at, display_name)
            VALUES($pkg, $ver, $arch, $repo, $path, $bytes, $sha, $at, $display)
            ON CONFLICT(package_id, version, architecture, repo) DO UPDATE SET
                repo = excluded.repo,
                rel_path = excluded.rel_path,
                bytes = excluded.bytes,
                sha256 = COALESCE(excluded.sha256, archive_pool.sha256),
                acquired_at = excluded.acquired_at,
                display_name = COALESCE(excluded.display_name, archive_pool.display_name);
            """;
        command.Parameters.AddWithValue("$pkg", entry.PackageId);
        command.Parameters.AddWithValue("$ver", entry.Version);
        command.Parameters.AddWithValue("$arch", entry.Architecture);
        command.Parameters.AddWithValue("$repo", entry.Repo);
        command.Parameters.AddWithValue("$path", entry.RelativePath);
        command.Parameters.AddWithValue("$bytes", entry.Bytes);
        command.Parameters.AddWithValue("$sha", (object?)entry.Sha256 ?? DBNull.Value);
        command.Parameters.AddWithValue("$at", (object?)entry.AcquiredAt ?? DBNull.Value);
        command.Parameters.AddWithValue("$display", (object?)entry.DisplayName ?? DBNull.Value);
        command.ExecuteNonQuery();
    }

    private static long InsertGroup(
        SqliteConnection conn,
        SqliteTransaction transaction,
        long runId,
        string target,
        string? exportDirectory,
        string stamp,
        LibraryGroupDraft draft)
    {
        using var command = conn.CreateCommand();
        command.Transaction = transaction;
        // RETURNING id 才能区分「刚插入」与「冲突后什么也没做」；
        // last_insert_rowid() 在 DO NOTHING 时不会归零，会返回本连接上一次的 rowid（审查 P3-4）。
        command.CommandText = """
            INSERT INTO library_groups(run_id, root_package, root_version, target, created_at, export_dir, display_name)
            VALUES($run, $root, $rootVer, $target, $created, $dir, $display)
            ON CONFLICT(run_id, root_package, root_version) DO NOTHING
            RETURNING id;
            """;
        command.Parameters.AddWithValue("$run", runId);
        command.Parameters.AddWithValue("$root", draft.RootPackage);
        command.Parameters.AddWithValue("$rootVer", draft.RootVersion);
        command.Parameters.AddWithValue("$target", target);
        command.Parameters.AddWithValue("$created", stamp);
        command.Parameters.AddWithValue("$dir", (object?)exportDirectory ?? DBNull.Value);
        command.Parameters.AddWithValue("$display", (object?)draft.DisplayName ?? DBNull.Value);

        var scalar = command.ExecuteScalar();
        if (scalar is not null and not DBNull)
        {
            return Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
        }

        // 冲突（同一 run 里重复的根）：取回既有 id
        using var select = conn.CreateCommand();
        select.Transaction = transaction;
        select.CommandText = """
            SELECT id FROM library_groups
            WHERE run_id = $run AND root_package = $root AND root_version = $rootVer;
            """;
        select.Parameters.AddWithValue("$run", runId);
        select.Parameters.AddWithValue("$root", draft.RootPackage);
        select.Parameters.AddWithValue("$rootVer", draft.RootVersion);
        return Convert.ToInt64(select.ExecuteScalar(), CultureInfo.InvariantCulture);
    }

    private static void InsertItem(
        SqliteConnection conn,
        SqliteTransaction transaction,
        long groupId,
        LibraryGroupItem item,
        int position)
    {
        using var command = conn.CreateCommand();
        command.Transaction = transaction;
        // 组是新建的，成员不会重复；REPLACE 只为防御（同包同版本同架构只有一行）
        command.CommandText = """
            INSERT OR REPLACE INTO library_group_items
                (group_id, package_id, version, architecture, repo, is_root, position)
            VALUES($group, $pkg, $ver, $arch, $repo, $root, $pos);
            """;
        command.Parameters.AddWithValue("$group", groupId);
        command.Parameters.AddWithValue("$pkg", item.PackageId);
        command.Parameters.AddWithValue("$ver", item.Version);
        command.Parameters.AddWithValue("$arch", item.Architecture);
        command.Parameters.AddWithValue("$repo", item.Repo);
        command.Parameters.AddWithValue("$root", item.IsRoot ? 1 : 0);
        command.Parameters.AddWithValue("$pos", position);
        command.ExecuteNonQuery();
    }
}







using System.Globalization;
using System.IO;
using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Threading;
using IdeviceGui.Services.Data;
using IdeviceIndex;
using IdeviceWeb.Data;
using Microsoft.Data.Sqlite;
using Xunit;
using IndexStrings = IdeviceIndex.Resources.Strings;

namespace IdeviceGui.Tests;

/// <summary>
/// Batch P1-SAT-B 回归测试：P1-05（RowBucket 紧凑桶 + Reload 后台构建）、
/// P1-06（_rowIndexByRow 增量维护）、P1-07（LibraryReadStore COUNT 缓存 + 索引补齐 + 排序索引化）。
/// </summary>
[Collection("WpfUiSmoke")]
public sealed class P1SatBBatchTests(ITestOutputHelper output)
{
    // ── P1-05: RowBucket ─────────────────────────────────────────────────────

    [Fact]
    public void P105_RowBucket_SingleAddIsZeroList_UpgradeAndDowngradeAndClear()
    {
        var r1 = MakeRow("same-id", "R1");
        var r2 = MakeRow("same-id", "R2");
        var r3 = MakeRow("same-id", "R3");
        var other = MakeRow("same-id", "OtherInstance");

        var bucket = new RowBucket();

        // 单条：零 List 分配
        bucket.Add(r1);
        Assert.NotNull(bucket.Single);
        Assert.Null(bucket.Multiple);
        Assert.False(bucket.IsEmpty);
        Assert.Equal(1, bucket.Count);
        Assert.Equal([r1], Snapshot(bucket));

        // 第 2 条：自动升级为 List
        bucket.Add(r2);
        Assert.Null(bucket.Single);
        Assert.NotNull(bucket.Multiple);
        Assert.Equal(2, bucket.Count);
        Assert.Equal([r1, r2], Snapshot(bucket));

        bucket.Add(r3);
        Assert.Equal(3, bucket.Count);
        Assert.Equal([r1, r2, r3], Snapshot(bucket));

        // 移除不存在的/不同引用的行：不改变桶
        Assert.False(bucket.Remove(other));
        Assert.Equal(3, bucket.Count);

        // 3 → 2 仍保留 List
        Assert.True(bucket.Remove(r2));
        Assert.Equal(2, bucket.Count);
        Assert.NotNull(bucket.Multiple);
        Assert.Equal([r1, r3], Snapshot(bucket));

        // 2 → 1 降级回 Single（边界：删成 1 条）
        Assert.True(bucket.Remove(r3));
        Assert.Equal(1, bucket.Count);
        Assert.NotNull(bucket.Single);
        Assert.Null(bucket.Multiple);
        Assert.Equal([r1], Snapshot(bucket));

        // 1 → 0 清空（边界：删成 0 条）
        Assert.True(bucket.Remove(r1));
        Assert.True(bucket.IsEmpty);
        Assert.Equal(0, bucket.Count);
        Assert.Empty(Snapshot(bucket));
        Assert.False(bucket.Remove(r1));

        // 清空后可重新当单行桶使用
        bucket.Add(r2);
        Assert.Equal([r2], Snapshot(bucket));

        // 多条后整体 Clear
        bucket.Add(r3);
        Assert.NotNull(bucket.Multiple);
        bucket.Clear();
        Assert.True(bucket.IsEmpty);
        Assert.Equal(0, bucket.Count);
        Assert.Empty(Snapshot(bucket));
    }

    // ── P1-05/P1-06: MainWindow 增量索引表 ────────────────────────────────────

    [Fact]
    public void P105_P106_MainWindow_LookupsStayExactAcrossReloadExpandCollapseLoadMore_AndForceRebuildDoesNotDirtyRowIndex()
    {
        using var ws = new TestWorkspace("p1satb-index-lookups");
        var dbPath = CreatePagingGroupDatabase(ws);
        var defaultSettingsPath = IndexerSettings.DefaultPath;
        var hadDefaultSettings = File.Exists(defaultSettingsPath);
        byte[]? prevSettingsBytes = hadDefaultSettings ? File.ReadAllBytes(defaultSettingsPath) : null;

        try
        {
            var pagingDraft = IndexerSettings.LoadDraft(defaultSettingsPath, ws.Root);
            pagingDraft.DisplayLimit = 2;
            pagingDraft.Save(defaultSettingsPath, ws.Root);
            IndexerSettings.SaveBundleDisplayMode(IndexBundleDisplayMode.Collapsed, defaultSettingsPath);

            RunOnSta(() =>
            {
                var window = new IdeviceIndex.MainWindow(dbPath)
                {
                    Left = -32000,
                    Top = -32000,
                    Width = 800,
                    Height = 600,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                };

                try
                {
                    window.Show();
                    PumpUntil(() => window.RowsForTests.Count == 2, TimeSpan.FromSeconds(20));

                    // 1) Reload：后台构建的两张表在 UI 赋值后即精确一致且不带脏标记
                    Assert.Equal(2, window.RowsForTests.Count);
                    Assert.Equal(2, window.LoadedSqlOffsetForTests);
                    Assert.True(window.HasMoreRowsForTests);
                    AssertLookupsConsistent(window);

                    // 2) 展开分组：InsertRange 后后缀下标与 _rowsById 同步增量更新
                    var groupRow = Assert.Single(window.RowsForTests, r => r.IsGroup);
                    var expandTask = window.ToggleGroupExpandAsync(groupRow);
                    PumpUntil(() => expandTask.IsCompleted, TimeSpan.FromSeconds(20));
                    expandTask.GetAwaiter().GetResult();

                    Assert.Equal(4, window.RowsForTests.Count);
                    AssertLookupsConsistent(window);
                    Assert.Contains("a1", window.RowsByIdForTests.Keys);
                    Assert.Contains("a2", window.RowsByIdForTests.Keys);

                    // 展开后读路径（ResolveSelectedRowsForEnqueueAsync 经 _rowsById 桶遍历）仍正常
                    var resolvedTask = window.ResolveSelectedRowsForEnqueueAsync(
                        new IndexDatabase(dbPath),
                        [groupRow.Id, "m1"]);
                    PumpUntil(() => resolvedTask.IsCompleted, TimeSpan.FromSeconds(20));
                    var resolved = resolvedTask.GetAwaiter().GetResult();
                    Assert.Equal(2, resolved.Count);
                    Assert.All(resolved, r => Assert.False(r.IsGroup));

                    // 3) 收起分组：RemoveRange 后删掉的行从 _rowsById/_rowIndexByRow 精确移除，
                    //    且单条桶降级回 Single，后缀行下标重新对齐
                    var collapseTask = window.ToggleGroupExpandAsync(groupRow);
                    PumpUntil(() => collapseTask.IsCompleted, TimeSpan.FromSeconds(20));
                    collapseTask.GetAwaiter().GetResult();

                    Assert.Equal(2, window.RowsForTests.Count);
                    AssertLookupsConsistent(window);
                    Assert.False(window.RowsByIdForTests.ContainsKey("a2")); // 删成 0 条：桶键移除
                    Assert.False(window.RowsByIdForTests.ContainsKey(groupRow.Id)); // 展开成员（代表 Id）也随收起移除
                    Assert.True(window.RowsByIdForTests.TryGetValue("m1", out var soloBucket));
                    Assert.Equal(1, soloBucket.Count);
                    Assert.NotNull(soloBucket.Single);
                    Assert.Null(soloBucket.Multiple); // 单条零 List

                    // 4) LoadMore：AddRange 后新行下标 = 旧 Count + i，_rowsById 增量补齐
                    var moreTask = window.LoadMoreRowsAsync();
                    PumpUntil(() => moreTask.IsCompleted, TimeSpan.FromSeconds(20));
                    moreTask.GetAwaiter().GetResult();

                    Assert.Equal(3, window.RowsForTests.Count);
                    Assert.False(window.HasMoreRowsForTests);
                    Assert.Equal(3, window.LoadedSqlOffsetForTests);
                    AssertLookupsConsistent(window);
                    Assert.Contains("z1", window.RowsByIdForTests.Keys);

                    // 5) 防御兜底 RebuildRowsById：使用紧凑桶重建且不污染 _rowIndexByRow/_rowIndexDirty
                    var rowIndexBefore = window.RowIndexByRowForTests;
                    window.ForceRebuildRowsByIdForTests();
                    Assert.Same(rowIndexBefore, window.RowIndexByRowForTests);
                    Assert.False(window.RowsByIdDirtyForTests);
                    Assert.False(window.RowIndexDirtyForTests);
                    AssertLookupsConsistent(window);
                }
                finally
                {
                    CloseWindowAndPump(window);
                }
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (hadDefaultSettings && prevSettingsBytes is not null)
            {
                File.WriteAllBytes(defaultSettingsPath, prevSettingsBytes);
            }
            else if (!hadDefaultSettings && File.Exists(defaultSettingsPath))
            {
                try { File.Delete(defaultSettingsPath); } catch { }
            }
        }
    }

    // ── P1-07: SchemaSql.EnsureSecondaryIndexes ───────────────────────────────

    [Fact]
    public void P107_EnsureSecondaryIndexes_BackfillsNewIndexesOnLegacyDb_KeepsUserVersion_Idempotent()
    {
        using var ws = new TestWorkspace("p1satb-schema-indexes");
        var dbPath = ws.Full("library.db");

        string SnapshotIndexes(SqliteConnection conn)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name || '=' || COALESCE(sql, '') FROM sqlite_master WHERE type = 'index' AND name IN ('IX_Packages_IconKey', 'IX_Packages_Live_Name', 'IX_Packages_ExistsFlag_Id') ORDER BY name;";
            var lines = new List<string>();
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                lines.Add(reader.GetString(0));
            return string.Join("\n", lines);
        }

        bool IndexExists(SqliteConnection conn, string name)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'index' AND name = @name LIMIT 1;";
            cmd.Parameters.AddWithValue("@name", name);
            return cmd.ExecuteScalar() is not null;
        }

        string createdIndexes;
        using (var db = AppDatabase.Open(dbPath))
        {
            Assert.Equal(SchemaSql.CurrentVersion, db.UserVersion);
            // 新建库（CreateV1Schema）就应带齐三枚辅助索引
            createdIndexes = db.Read(SnapshotIndexes);
            Assert.Contains("IX_Packages_IconKey=", createdIndexes);
            Assert.Contains("IX_Packages_Live_Name=", createdIndexes);
            Assert.Contains("IX_Packages_ExistsFlag_Id=", createdIndexes);
        }

        // 模拟历史库：保留 IX_Packages_IconKey，删掉 P1-07 新增的两枚索引
        using (var db = AppDatabase.Open(dbPath))
        {
            db.Write(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DROP INDEX IF EXISTS IX_Packages_Live_Name; DROP INDEX IF EXISTS IX_Packages_ExistsFlag_Id;";
                return cmd.ExecuteNonQuery();
            });
        }
        SqliteConnection.ClearAllPools();

        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            Assert.True(IndexExists(conn, "IX_Packages_IconKey"));
            Assert.False(IndexExists(conn, "IX_Packages_Live_Name"));
            Assert.False(IndexExists(conn, "IX_Packages_ExistsFlag_Id"));

            // 历史库首次调用：逐索引补建缺失项
            SchemaSql.EnsureSecondaryIndexes(conn);
            Assert.True(IndexExists(conn, "IX_Packages_Live_Name"));
            Assert.True(IndexExists(conn, "IX_Packages_ExistsFlag_Id"));

            // 不升 user_version
            using (var verCmd = conn.CreateCommand())
            {
                verCmd.CommandText = "PRAGMA user_version;";
                Assert.Equal((long)SchemaSql.CurrentVersion, Convert.ToInt64(verCmd.ExecuteScalar(), CultureInfo.InvariantCulture));
            }

            // 补建结果与新库定义完全一致
            Assert.Equal(createdIndexes, SnapshotIndexes(conn));

            // 重复调用幂等
            var ex = Record.Exception(() => SchemaSql.EnsureSecondaryIndexes(conn));
            Assert.Null(ex);
            Assert.Equal(createdIndexes, SnapshotIndexes(conn));
        }
    }

    // ── P1-07: EXPLAIN QUERY PLAN ─────────────────────────────────────────────

    [Fact]
    public void P107_QueryPlan_DefaultSortAndLiveCount_UseNewPartialIndexes()
    {
        using var ws = new TestWorkspace("p1satb-query-plan");
        var dbPath = ws.Full("library.db");

        using (var db = AppDatabase.Open(dbPath))
        {
            db.Write(conn =>
            {
                using var tx = conn.BeginTransaction();
                for (var i = 0; i < 60; i++)
                {
                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO Packages (FilePath, FileName, DisplayName, BundleId, Version, MinOs, FileSize, ParseState, ExistsFlag)
                        VALUES (@p, @f, @d, @b, @v, @m, @s, 'Parsed', @e);
                        """;
                    var displayName = i % 10 == 0 ? string.Empty : $"App {i:D3}";
                    cmd.Parameters.AddWithValue("@p", $@"C:\lib\app{i:D3}.ipa");
                    cmd.Parameters.AddWithValue("@f", $"fallback{i:D3}.ipa");
                    cmd.Parameters.AddWithValue("@d", displayName);
                    cmd.Parameters.AddWithValue("@b", $"com.demo.app{i:D3}");
                    cmd.Parameters.AddWithValue("@v", "1.0");
                    cmd.Parameters.AddWithValue("@m", "6.0");
                    cmd.Parameters.AddWithValue("@s", (long)(1024 * (i + 1)));
                    cmd.Parameters.AddWithValue("@e", i % 7 == 0 ? 0 : 1);
                    cmd.ExecuteNonQuery();
                }
                tx.Commit();
                return 0;
            });
        }

        using var conn = new SqliteConnection($"Data Source={dbPath};Mode=ReadOnly");
        conn.Open();

        static string Plan(SqliteConnection conn, string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
            using var reader = cmd.ExecuteReader();
            var parts = new List<string>();
            while (reader.Read())
                parts.Add($"{reader.GetInt64(0)}|{reader.GetInt64(1)}|{reader.GetInt64(2)}|{reader.GetString(3)}");
            return string.Join(" / ", parts);
        }

        // 与 LibraryReadStore.QueryPage 默认排序同形 SQL
        var sortPlan = Plan(conn, """
            SELECT Id, DisplayName, FileName, BundleId, Version, MinOs, COALESCE(FileSize, 0), IconKey
            FROM Packages
            WHERE ExistsFlag = 1
            ORDER BY COALESCE(NULLIF(DisplayName, ''), FileName) ASC, Id ASC
            LIMIT 30 OFFSET 0;
            """);
        output.WriteLine("SORT_PLAN: " + sortPlan);

        var countPlan = Plan(conn, "SELECT COUNT(*) FROM Packages WHERE ExistsFlag = 1;");
        output.WriteLine("COUNT_PLAN: " + countPlan);

        Assert.True(sortPlan.Contains("IX_Packages_Live_Name", StringComparison.Ordinal), "SORT_PLAN=" + sortPlan);
        Assert.False(sortPlan.Contains("TEMP B-TREE", StringComparison.Ordinal), "SORT_PLAN=" + sortPlan);
        Assert.True(countPlan.Contains("IX_Packages_ExistsFlag_Id", StringComparison.Ordinal), "COUNT_PLAN=" + countPlan);
    }

    // ── P1-07: LibraryReadStore COUNT 缓存 ────────────────────────────────────

    [Fact]
    public void P107_LibraryReadStore_QueryPage_CachesTotalCount_InvalidatesOnWrite_AndBoundsCache()
    {
        using var ws = new TestWorkspace("p1satb-count-cache");
        var dbPath = ws.Full("library.db");
        var iconsDir = ws.Full("icons");
        Directory.CreateDirectory(iconsDir);
        CreateLibraryDb(dbPath);

        var store = new LibraryReadStore(dbPath, iconsDir);
        Assert.True(store.IsAvailable);

        // 首次查询：真正执行 COUNT(*)
        var page1 = store.QueryPage(null, null, desc: false, page: 1, pageSize: 2);
        Assert.Equal(5, page1.TotalCount);
        Assert.Equal(3, page1.TotalPages);
        Assert.Equal(2, page1.Items.Count);
        Assert.Equal(1, store.TotalCountQueryCount);

        // 连续翻页 / 相同查询（含仅空白差异）：命中缓存，不再查 COUNT
        var page2 = store.QueryPage(null, null, desc: false, page: 2, pageSize: 2);
        Assert.Equal(5, page2.TotalCount);
        Assert.Equal(2, page2.Page);
        var pageClamped = store.QueryPage(null, null, desc: false, page: 99, pageSize: 2);
        Assert.Equal(3, pageClamped.Page); // 保持 safePage > totalPages 钳制语义
        Assert.Equal(5, pageClamped.TotalCount);
        var pageWhitespace = store.QueryPage("   ", null, desc: false, page: 1, pageSize: 2);
        Assert.Equal(5, pageWhitespace.TotalCount);
        Assert.Equal(1, store.TotalCountQueryCount);

        // 不同搜索词各自缓存
        var search1 = store.QueryPage("Alpha", null, desc: false, page: 1, pageSize: 2);
        Assert.Equal(1, search1.TotalCount);
        Assert.Equal(2, store.TotalCountQueryCount);
        var search2 = store.QueryPage("Alpha", null, desc: false, page: 1, pageSize: 2);
        Assert.Equal(1, search2.TotalCount);
        Assert.Equal(2, store.TotalCountQueryCount);

        // 写入 DB/WAL 更新文件后：文件指纹变化 → 立即失效并重新查 COUNT
        using (var writer = new SqliteConnection($"Data Source={dbPath}"))
        {
            writer.Open();
            using var tx = writer.BeginTransaction();
            for (var i = 100; i < 140; i++)
            {
                using var cmd = writer.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO Packages (Id, FilePath, FileName, DisplayName, BundleId, Version, MinOs, FileSize, ParseState, ExistsFlag)
                    VALUES (@id, @path, @fname, @dname, @bid, '1.0', '6.0', 1024, 'Parsed', 1);
                    """;
                cmd.Parameters.AddWithValue("@id", i);
                cmd.Parameters.AddWithValue("@path", $@"C:\lib\{new string('p', 128)}\bulk{i}.ipa");
                cmd.Parameters.AddWithValue("@fname", $"bulk{i}.ipa");
                cmd.Parameters.AddWithValue("@dname", $"Bulk {i} {new string('x', 256)}");
                cmd.Parameters.AddWithValue("@bid", $"com.bulk.app{i}");
                cmd.ExecuteNonQuery();
            }
            tx.Commit();
        }
        SqliteConnection.ClearAllPools();

        var afterWrite = store.QueryPage(null, null, desc: false, page: 1, pageSize: 2);
        Assert.Equal(45, afterWrite.TotalCount);
        Assert.Equal(3, store.TotalCountQueryCount);

        // 缓存条目上限：超过 64 个不同查询不会无限增长
        for (var i = 0; i < LibraryReadStore.TotalCountCacheLimit + 20; i++)
        {
            var r = store.QueryPage($"NoSuchApp-{i}", null, desc: false, page: 1, pageSize: 2);
            Assert.Equal(0, r.TotalCount);
            Assert.Empty(r.Items);
        }
        Assert.True(store.TotalCountCacheEntryCount <= LibraryReadStore.TotalCountCacheLimit,
            $"cache entries = {store.TotalCountCacheEntryCount}");
        Assert.Equal(LibraryReadStore.TotalCountCacheLimit, store.TotalCountCacheEntryCount);
    }

    // ── P1-07: 旧库（无新索引）兼容 ────────────────────────────────────────────

    [Fact]
    public void P107_LibraryReadStore_LegacyDbWithoutNewIndexes_StillServesPagesCorrectly()
    {
        using var ws = new TestWorkspace("p1satb-legacy-db");
        var dbPath = ws.Full("library.db");
        var iconsDir = ws.Full("icons");
        Directory.CreateDirectory(iconsDir);
        CreateLibraryDb(dbPath);

        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name IN ('IX_Packages_Live_Name', 'IX_Packages_ExistsFlag_Id');";
            Assert.Equal(0L, Convert.ToInt64(cmd.ExecuteScalar(), CultureInfo.InvariantCulture));
        }
        SqliteConnection.ClearAllPools();

        var store = new LibraryReadStore(dbPath, iconsDir);
        var page = store.QueryPage(null, null, desc: false, page: 1, pageSize: 2);
        Assert.Equal(5, page.TotalCount);
        Assert.Equal(3, page.TotalPages);
        Assert.Equal(2, page.Items.Count);
        Assert.Equal("Alpha App", page.Items[0].DisplayName);
        Assert.Equal("Bravo App", page.Items[1].DisplayName);

        var page2 = store.QueryPage(null, null, desc: false, page: 2, pageSize: 2);
        Assert.Equal(2, page2.Items.Count);
        Assert.Equal("Charlie App", page2.Items[0].DisplayName);
        Assert.Equal("Delta App", page2.Items[1].DisplayName);

        var search = store.QueryPage("Echo", null, desc: false, page: 1, pageSize: 10);
        Assert.Equal(1, search.TotalCount);
        Assert.Equal("Echo App", Assert.Single(search.Items).DisplayName);
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static IndexRow MakeRow(string id, string title) => new()
    {
        Id = id,
        BundleId = "com.test.same",
        Title = title,
    };

    private static List<IndexRow> Snapshot(in RowBucket bucket)
    {
        var list = new List<IndexRow>(bucket.Count);
        foreach (var row in bucket)
            list.Add(row);
        return list;
    }

    private static void AssertLookupsConsistent(IdeviceIndex.MainWindow window)
    {
        var rows = window.RowsForTests;
        Assert.False(window.RowsByIdDirtyForTests);
        Assert.False(window.RowIndexDirtyForTests);

        var indexByRow = window.RowIndexByRowForTests;
        Assert.Equal(rows.Count, indexByRow.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            Assert.True(indexByRow.TryGetValue(rows[i], out var actual), $"row index missing at position {i}");
            Assert.Equal(i, actual);
        }

        var expected = new Dictionary<string, List<IndexRow>>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.IsGroup || string.IsNullOrEmpty(row.Id)) continue;
            if (!expected.TryGetValue(row.Id, out var list))
            {
                list = new List<IndexRow>();
                expected[row.Id] = list;
            }
            list.Add(row);
        }

        var buckets = window.RowsByIdForTests;
        Assert.Equal(expected.Count, buckets.Count);
        foreach (var (id, exp) in expected)
        {
            Assert.True(buckets.TryGetValue(id, out var bucket), $"bucket missing for id '{id}'");
            Assert.Equal(exp.Count, bucket.Count);
            Assert.Equal(exp, Snapshot(bucket));
            if (exp.Count == 1)
            {
                Assert.NotNull(bucket.Single);
                Assert.Null(bucket.Multiple);
            }
            else
            {
                Assert.Null(bucket.Single);
                Assert.NotNull(bucket.Multiple);
            }
        }
    }

    private static void CreateLibraryDb(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                CREATE TABLE Packages (
                  Id INTEGER PRIMARY KEY,
                  FilePath TEXT NOT NULL,
                  FileName TEXT NOT NULL,
                  FileSize INTEGER,
                  DisplayName TEXT,
                  BundleId TEXT,
                  Version TEXT,
                  MinOs TEXT,
                  IconKey TEXT,
                  ParseState TEXT NOT NULL,
                  ExistsFlag INTEGER NOT NULL DEFAULT 1
                );
                CREATE INDEX IX_Packages_IconKey ON Packages(IconKey);
                """;
            cmd.ExecuteNonQuery();
        }

        void Insert(long id, string displayName, string fileName, int existsFlag)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO Packages (Id, FilePath, FileName, FileSize, DisplayName, BundleId, Version, MinOs, ParseState, ExistsFlag)
                VALUES (@id, @path, @fname, 1024, @dname, @bid, '1.0', '6.0', 'Parsed', @exists);
                """;
            cmd.Parameters.AddWithValue("@id", id);
            cmd.Parameters.AddWithValue("@path", $@"C:\lib\{fileName}");
            cmd.Parameters.AddWithValue("@fname", fileName);
            cmd.Parameters.AddWithValue("@dname", displayName);
            cmd.Parameters.AddWithValue("@bid", $"com.test.app{id}");
            cmd.Parameters.AddWithValue("@exists", existsFlag);
            cmd.ExecuteNonQuery();
        }

        Insert(1, "Alpha App", "alpha.ipa", 1);
        Insert(2, "Bravo App", "bravo.ipa", 1);
        Insert(3, "Charlie App", "charlie.ipa", 1);
        Insert(4, "Delta App", "delta.ipa", 1);
        Insert(5, "Echo App", "echo.ipa", 1);
        Insert(6, "Ghost App", "ghost.ipa", 0); // ExistsFlag = 0 不计入
    }

    private static string CreatePagingGroupDatabase(TestWorkspace ws)
    {
        var dbPath = ws.Full("paging.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                CREATE TABLE entries (
                    id TEXT PRIMARY KEY,
                    bundle_id TEXT NOT NULL,
                    bundle_lower TEXT NOT NULL,
                    title TEXT, version TEXT, min_os TEXT, min_os_num INTEGER,
                    size INTEGER, size_exact INTEGER, device_mask INTEGER,
                    icon TEXT, category TEXT, subgenre TEXT, developer TEXT
                );
                CREATE TABLE sources (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    entry_id TEXT NOT NULL,
                    source_id TEXT,
                    url TEXT NOT NULL,
                    page TEXT,
                    size INTEGER,
                    sha256 TEXT
                );
                CREATE TABLE descriptions (
                    entry_id TEXT NOT NULL,
                    lang TEXT NOT NULL,
                    text TEXT NOT NULL
                );
                INSERT INTO meta VALUES ('schema_version', '1');
                INSERT INTO entries VALUES ('a1', 'com.demo.alpha', 'com.demo.alpha', 'Alpha 1', '1.0', '5.0', 50000, 1024, 1, 2, '', 'Games', '', 'Dev');
                INSERT INTO entries VALUES ('a2', 'com.demo.alpha', 'com.demo.alpha', 'Alpha 2', '2.0', '6.0', 60000, 2048, 1, 2, '', 'Games', '', 'Dev');
                INSERT INTO entries VALUES ('m1', 'com.demo.mid', 'com.demo.mid', 'Mid Solo', '1.0', '6.0', 60000, 1024, 1, 2, '', 'Tools', '', 'Dev');
                INSERT INTO entries VALUES ('z1', 'com.demo.zebra', 'com.demo.zebra', 'Zebra Solo', '1.0', '6.0', 60000, 1024, 1, 2, '', 'Tools', '', 'Dev');
                INSERT INTO sources (entry_id, source_id, url, page, size, sha256) VALUES ('a1', 'm1', 'http://127.0.0.1/a1.ipa', '', 1024, NULL);
                INSERT INTO sources (entry_id, source_id, url, page, size, sha256) VALUES ('a2', 'm1', 'http://127.0.0.1/a2.ipa', '', 2048, NULL);
                INSERT INTO sources (entry_id, source_id, url, page, size, sha256) VALUES ('m1', 'm1', 'http://127.0.0.1/m1.ipa', '', 1024, NULL);
                INSERT INTO sources (entry_id, source_id, url, page, size, sha256) VALUES ('z1', 'm1', 'http://127.0.0.1/z1.ipa', '', 1024, NULL);
                """;
            cmd.ExecuteNonQuery();
        }
        SqliteConnection.ClearAllPools();
        return dbPath;
    }

    private static void RunOnSta(Action action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            var prevCulture = Thread.CurrentThread.CurrentCulture;
            var prevUiCulture = Thread.CurrentThread.CurrentUICulture;
            try
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher));
                var culture = CultureInfo.GetCultureInfo("en");
                Thread.CurrentThread.CurrentCulture = culture;
                Thread.CurrentThread.CurrentUICulture = culture;
                using var _ = IndexStrings.UseCultureScope(culture);
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
            finally
            {
                try
                {
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
                catch
                {
                    // Ignore dispatcher shutdown cleanup errors
                }
                Thread.CurrentThread.CurrentCulture = prevCulture;
                Thread.CurrentThread.CurrentUICulture = prevUiCulture;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "P1SatBBatchTests STA thread timed out after 60s.");

        if (caught is not null)
            ExceptionDispatchInfo.Capture(caught).Throw();
    }

    private static void PumpUntil(Func<bool> condition, TimeSpan timeoutDuration)
    {
        if (condition()) return;
        var frame = new DispatcherFrame();
        var deadline = DateTime.UtcNow + timeoutDuration;
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(20),
        };
        timer.Tick += (_, _) =>
        {
            if (condition() || DateTime.UtcNow >= deadline)
            {
                timer.Stop();
                frame.Continue = false;
            }
        };
        timer.Start();
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timer.Stop();
        }
        if (!condition())
            throw new TimeoutException($"PumpUntil timed out after {timeoutDuration.TotalSeconds:F1}s.");
    }

    private static void CloseWindowAndPump(Window window)
    {
        var isClosed = false;
        var frame = new DispatcherFrame();
        window.Closed += (_, _) =>
        {
            isClosed = true;
            frame.Continue = false;
        };
        window.Close();
        if (isClosed) return;

        var timeout = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromSeconds(5),
        };
        timeout.Tick += (_, _) =>
        {
            timeout.Stop();
            frame.Continue = false;
        };
        timeout.Start();
        try
        {
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            timeout.Stop();
        }
    }
}

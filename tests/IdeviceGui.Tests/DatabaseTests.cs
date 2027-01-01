using System.IO;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Scanning;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>schema v1（docs/09 §3.1）与仓储的最基本契约。</summary>
public sealed class DatabaseTests
{
    [Fact]
    public void 建库_userVersion为2_WAL_busyTimeout()
    {
        using var ws = new TestWorkspace("db");
        using var db = AppDatabase.Open(ws.Full("library.db"));

        Assert.Equal(SchemaSql.CurrentVersion, db.UserVersion);
        Assert.Equal("wal", db.JournalMode);
        Assert.Equal(15000, db.BusyTimeout);   // 2026-10-30 用户拍板 5 s → 15 s
        Assert.True(File.Exists(ws.Full("library.db")));
    }

    [Fact]
    public void schema_五张表与两个身份唯一索引()
    {
        using var ws = new TestWorkspace("db");
        using var db = AppDatabase.Open(ws.Full("library.db"));

        var tables = db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
            using var reader = cmd.ExecuteReader();
            var list = new List<string>();
            while (reader.Read()) list.Add(reader.GetString(0));
            return list;
        });

        Assert.Equal(new[] { "Devices", "Packages", "QueueItems", "ScanRoots", "Settings" }, tables);

        var indexes = db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_%' ORDER BY name;";
            using var reader = cmd.ExecuteReader();
            var list = new List<string>();
            while (reader.Read()) list.Add(reader.GetString(0));
            return list;
        });

        Assert.Contains("UX_Packages_FileId", indexes);
        Assert.Contains("UX_Packages_PathFallback", indexes);
        Assert.Contains("UX_QueueItems_Install", indexes);
        Assert.Contains("UX_QueueItems_Uninstall", indexes);
    }

    [Fact]
    public void 重开同一库_不重建_数据保留()
    {
        using var ws = new TestWorkspace("db");
        using (var db = AppDatabase.Open(ws.Full("library.db")))
        {
            SettingsStore.SetString(db, "Log.ToFile", "false");
        }

        using var reopened = AppDatabase.Open(ws.Full("library.db"));
        Assert.Equal(SchemaSql.CurrentVersion, reopened.UserVersion);
        Assert.Equal("false", SettingsStore.GetString(reopened, "Log.ToFile"));
    }

    [Fact]
    public void Settings_读写与坏值回默认()
    {
        using var ws = new TestWorkspace("db");
        using var db = AppDatabase.Open(ws.Full("library.db"));

        Assert.True(SettingsStore.GetBool(db, SettingsStore.LogToFile, fallback: true));   // 没写过 → 默认
        SettingsStore.SetString(db, SettingsStore.LogToFile, "false");
        Assert.False(SettingsStore.GetBool(db, SettingsStore.LogToFile, fallback: true));
        SettingsStore.SetString(db, SettingsStore.LogToFile, "不是布尔值");
        Assert.True(SettingsStore.GetBool(db, SettingsStore.LogToFile, fallback: true));   // 坏值回默认
    }

    [Fact]
    public void Devices_upsert两次只有一行_字段更新()
    {
        using var ws = new TestWorkspace("db");
        using var db = AppDatabase.Open(ws.Full("library.db"));

        DeviceStore.Upsert(db, new DeviceRow { Udid = "udid-1", Name = "iPhone 4", ProductType = "iPhone3,1", IosVersion = "4.1" });
        DeviceStore.Upsert(db, new DeviceRow { Udid = "udid-1", Name = "iPhone 4", ProductType = "iPhone3,1", IosVersion = "4.1", CpuArch = "armv7" });

        var row = DeviceStore.Find(db, "udid-1");
        Assert.NotNull(row);
        Assert.Equal("armv7", row!.CpuArch);
        Assert.Equal("iPhone 4", row.Name);
    }

    [Fact]
    public void ScanRoots_禁用后仍保留行()
    {
        using var ws = new TestWorkspace("db");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var (root, error) = ScanRootStore.Add(db, ws.Root);
        Assert.Null(error);

        ScanRootStore.SetEnabled(db, root!.Id, false);

        var rows = ScanRootStore.List(db);
        Assert.Single(rows);
        Assert.False(rows[0].Enabled);
    }

    [Fact]
    public void Packages_整行往返_null与ulong都不丢()
    {
        using var ws = new TestWorkspace("db");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var (root, _) = ScanRootStore.Add(db, ws.Root);

        var row = new PackageRow
        {
            ScanRootId = root!.Id,
            FilePath = ws.Full("a.ipa"),
            FileName = "a.ipa",
            NormalizedPath = ScanPaths.Normalize(ws.Full("a.ipa")),
            IdentityKind = IdentityKind.FileId,
            VolumeSerial = 0xFFFF_FFFF_FFFF_0001,
            FileIdHigh = 0,
            FileIdLow = 0x1234_5678_9ABC_DEF0,
            FileSize = 4096,
            FileMtimeUtc = UtcText.Now(),
            ContentHash = "0123456789abcdef",
            BundleId = "com.example.alpha",
            Version = "1.0",
            Build = "1",
            DisplayName = "Alpha",
            MinOs = "6.0",
            AppDirName = "App.app",
            ParseVersion = 1,
            ParseState = ParseStates.Ok,
            ExistsFlag = true,
            FirstSeenUtc = UtcText.Now(),
            LastSeenUtc = UtcText.Now(),
        };

        PackageStore.Save(db, new[] { row });
        Assert.True(row.Id > 0);

        var loaded = PackageStore.LoadByRoot(db, root.Id).Single();
        Assert.Equal(row.Id, loaded.Id);
        Assert.Equal(0xFFFF_FFFF_FFFF_0001UL, loaded.VolumeSerial);
        Assert.Equal(0x1234_5678_9ABC_DEF0UL, loaded.FileIdLow);
        Assert.Equal(0UL, loaded.FileIdHigh);
        Assert.Equal("com.example.alpha", loaded.BundleId);
        Assert.Equal(1, loaded.ParseVersion);
        Assert.True(loaded.ExistsFlag);

        loaded.DisplayName = "Alpha 2";
        loaded.ExistsFlag = false;
        PackageStore.Save(db, new[] { loaded });
        var updated = PackageStore.LoadByRoot(db, root.Id).Single();
        Assert.Equal("Alpha 2", updated.DisplayName);
        Assert.False(updated.ExistsFlag);

        // 再加一条在位行：删除缺失记录时不能把在位文件一起删掉
        updated.Id = 0;
        updated.FilePath = ws.Full("b.ipa");
        updated.FileName = "b.ipa";
        updated.NormalizedPath = ScanPaths.Normalize(ws.Full("b.ipa"));
        updated.IdentityKind = IdentityKind.PathFallback;
        updated.VolumeSerial = 0;
        updated.FileIdHigh = 0;
        updated.FileIdLow = 0;
        updated.BundleId = "com.example.beta";
        updated.DisplayName = "Beta";
        updated.ExistsFlag = true;
        PackageStore.Save(db, new[] { updated });

        Assert.Equal(1, PackageStore.DeleteMissing(db));
        var left = PackageStore.LoadAll(db);
        Assert.Single(left);
        Assert.True(left[0].ExistsFlag);
        Assert.Equal("com.example.beta", left[0].BundleId);
        Assert.Equal(0, PackageStore.DeleteMissing(db));
    }

    /// <summary>建一个临时库（目录随调用方 TestWorkspace 一起清理时用；这里用独立临时目录，Dispose 时删）。</summary>
    private static AppDatabase OpenTempDatabase()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "_test-tmp", "db-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return AppDatabase.Open(Path.Combine(dir, "library.db"));
    }

    // ── R1：写锁不可重入 + 有界等待（建议稿 §2.4）──────────────────────────────
    [Fact]
    public void Write_同线程嵌套_立即抛而不是挂死()
    {
        var db = OpenTempDatabase();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ex = Assert.Throws<InvalidOperationException>(() =>
            db.Write(_ => db.Write(_ => 0)));
        sw.Stop();

        Assert.Contains("不可重入", ex.Message);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"应立刻抛（实际 {sw.ElapsedMilliseconds} ms）");
        // 抛完后锁仍然可用
        Assert.NotNull(db.Write(_ => AppDatabase.Scalar(_, "PRAGMA user_version;")));
    }

    [Fact]
    public void Write_多线程并发_串行且不丢()
    {
        var db = OpenTempDatabase();
        var errors = 0;

        Parallel.For(0, 10, i =>
        {
            for (var n = 0; n < 20; n++)
            {
                try
                {
                    SettingsStore.SetString(db, "k" + i, "v" + n);
                }
                catch
                {
                    Interlocked.Increment(ref errors);
                }
            }
        });

        Assert.Equal(0, errors);
        Assert.Equal("v19", SettingsStore.GetString(db, "k7"));
    }

    [Fact]
    public void Dispose_在Write回调里_立即抛()
    {
        var db = OpenTempDatabase();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Assert.Throws<InvalidOperationException>(() => db.Write(_ => { db.Dispose(); return 0; }));
            sw.Stop();
            Assert.True(sw.ElapsedMilliseconds < 1000, $"应立刻抛（实际 {sw.ElapsedMilliseconds} ms）");
        }
        finally
        {
            db.Dispose();   // 真正释放
        }
    }

    [Fact]
    public async Task Write_跨线程锁被占满超时_抛Timeout而不是无限等()
    {
        var db = OpenTempDatabase();
        var original = db.WriteWaitMsOverrideForTests;
        db.WriteWaitMsOverrideForTests = 200;
        try
        {
            using var held = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);

            var holder = Task.Run(() => db.Write(_ => { held.Set(); release.Wait(5000); return 0; }));
            Assert.True(held.Wait(5000, TestContext.Current.CancellationToken), "持锁线程没有拿到锁");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            var ex = Assert.Throws<TimeoutException>(() => db.Write(_ => 0));
            sw.Stop();
            Assert.Contains("等待数据库写锁", ex.Message);
            Assert.True(sw.ElapsedMilliseconds >= 150, $"应等满上限再抛（实际 {sw.ElapsedMilliseconds} ms）");

            release.Set();
            await holder;
        }
        finally
        {
            db.WriteWaitMsOverrideForTests = original;
        }
    }

    [Fact]
    public void 全量重扫维护与增量B1_体检与孤儿清理与Vacuum按契约生效()
    {
        var db = OpenTempDatabase();
        Assert.True(db.QuickCheck().Ok);

        var root = ScanRootStore.Add(db, Path.GetTempPath()).Row!;
        var validMissing = new PackageRow
        {
            ScanRootId = root.Id,
            FilePath = Path.Combine(root.Path, "keep-missing.ipa"),
            FileName = "keep-missing.ipa",
            NormalizedPath = "KEEP-MISSING.IPA",
            IdentityKind = IdentityKind.PathFallback,
            FileSize = 123,
            FileMtimeUtc = "2026-11-28T00:00:00Z",
            ParseState = ParseStates.Ok,
            ExistsFlag = false,
            DisplayName = "KeepMissing",
            BundleId = "com.example.missing",
        };
        var failedDirty = new PackageRow
        {
            ScanRootId = root.Id,
            FilePath = Path.Combine(root.Path, "failed-dirty.ipa"),
            FileName = "failed-dirty.ipa",
            NormalizedPath = "FAILED-DIRTY.IPA",
            IdentityKind = IdentityKind.PathFallback,
            FileSize = 456,
            FileMtimeUtc = "2026-11-28T00:00:00Z",
            ParseState = ParseStates.Failed,
            ParseError = "corrupt zip",
            ExistsFlag = true,
            DisplayName = "StaleName",
            BundleId = "com.example.stale",
            IconKey = "stale-icon",
            AppSize = 9999,
        };
        PackageStore.Save(db, [validMissing, failedDirty]);

        // 模拟外键关闭下历史残留的孤儿包与孤儿安装队列项
        db.Write(conn =>
        {
            using var fkOff = conn.CreateCommand();
            fkOff.CommandText = "PRAGMA foreign_keys = OFF;";
            fkOff.ExecuteNonQuery();

            using var insPkg = conn.CreateCommand();
            insPkg.CommandText = """
                INSERT INTO Packages (ScanRootId, FilePath, FileName, NormalizedPath, IdentityKind, ParseState, ExistsFlag)
                VALUES (99999, 'C:\orphan\ghost.ipa', 'ghost.ipa', 'GHOST.IPA', 'PathFallback', 'Ok', 1);
                """;
            insPkg.ExecuteNonQuery();

            using var insQ = conn.CreateCommand();
            insQ.CommandText = """
                INSERT INTO QueueItems (Udid, PackageId, BundleId, Kind, OrderIndex, Status)
                VALUES ('udid-1', 888888, 'com.example.ghost', 'Install', 0, 'Pending');
                """;
            insQ.ExecuteNonQuery();

            using var fkOn = conn.CreateCommand();
            fkOn.CommandText = "PRAGMA foreign_keys = ON;";
            fkOn.ExecuteNonQuery();
            return 0;
        });

        var cleanup = PackageStore.CleanupOrphansAndDirtyRows(db);
        Assert.Equal(1, cleanup.OrphanPackages);
        Assert.Equal(1, cleanup.OrphanQueueItems);
        Assert.Equal(1, cleanup.DirtyFailedRows);

        var remaining = PackageStore.LoadAll(db);
        Assert.Contains(remaining, r => r.Id == validMissing.Id && !r.ExistsFlag);
        var cleanedFailed = Assert.Single(remaining, r => r.Id == failedDirty.Id);
        Assert.Null(cleanedFailed.DisplayName);
        Assert.Null(cleanedFailed.BundleId);
        Assert.Null(cleanedFailed.IconKey);
        Assert.Equal(0, cleanedFailed.AppSize);
        Assert.Equal("corrupt zip", cleanedFailed.ParseError);

        // 全量重扫 B2 必执行 REINDEX + optimize + Checkpoint + VACUUM
        var fullMaint = db.RunMaintenance(isFullRepair: true);
        Assert.True(fullMaint.Reindexed);
        Assert.True(fullMaint.Optimized);
        Assert.True(fullMaint.Checkpointed);
        Assert.True(fullMaint.Vacuumed);

        // 刚 VACUUM 完的干净库跑增量 B1（空闲页=0 <=20%）应跳过 VACUUM
        var cleanIncMaint = db.RunMaintenance(isFullRepair: false);
        Assert.False(cleanIncMaint.Reindexed);
        Assert.True(cleanIncMaint.Optimized);
        Assert.True(cleanIncMaint.Checkpointed);
        Assert.False(cleanIncMaint.Vacuumed);

        // 插入大文本并删除以产生 >20% freelist 页 → 增量 B1 应自动触发 VACUUM
        var filler = new string('X', 2048);
        db.Write(conn =>
        {
            using var tx = conn.BeginTransaction();
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "INSERT INTO Settings (Key, Value) VALUES ($k, $v);";
            var kp = cmd.Parameters.Add("$k", Microsoft.Data.Sqlite.SqliteType.Text);
            var vp = cmd.Parameters.Add("$v", Microsoft.Data.Sqlite.SqliteType.Text);
            for (var i = 0; i < 120; i++)
            {
                kp.Value = "PerfFiller_" + i;
                vp.Value = filler;
                cmd.ExecuteNonQuery();
            }
            using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = "DELETE FROM Settings WHERE Key LIKE 'PerfFiller_%';";
            del.ExecuteNonQuery();
            tx.Commit();
            return 0;
        });

        var freelistIncMaint = db.RunMaintenance(isFullRepair: false);
        Assert.True(freelistIncMaint.FreelistPages * 5 > freelistIncMaint.TotalPages);
        Assert.True(freelistIncMaint.Vacuumed);
        Assert.True(db.QuickCheck().Ok);
    }

    [Fact]
    public void 批量失效图标置空与单路径查询_超500批且复用只读连接正常释放()
    {
        using var ws = new TestWorkspace("db-batch-clean");
        var dbPath = ws.Full("library.db");
        using (var db = AppDatabase.Open(dbPath))
        {
            var root = ScanRootStore.Add(db, ws.Root).Row!;
            var rows = new List<PackageRow>(620);
            for (var i = 0; i < 620; i++)
            {
                var p = Path.Combine(ws.Root, $"app{i}.ipa");
                rows.Add(new PackageRow
                {
                    ScanRootId = root.Id,
                    FilePath = p,
                    FileName = $"app{i}.ipa",
                    NormalizedPath = ScanPaths.Normalize(p),
                    IdentityKind = IdentityKind.PathFallback,
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                    FirstSeenUtc = "2026-12-12T00:00:00Z",
                    LastSeenUtc = "2026-12-12T00:00:00Z",
                    IconKey = i == 0 ? "alive-64" : $"dead{i}-64",
                });
            }

            Assert.Equal(620, PackageStore.Save(db, rows));
            Assert.All(rows, r => Assert.True(r.Id > 0));

            var found = PackageStore.FindByNormalizedPath(db, root.Id, ScanPaths.Normalize(Path.Combine(ws.Root, "app12.ipa")));
            Assert.NotNull(found);
            Assert.Equal("app12.ipa", found.FileName);

            var cleared = PackageStore.ClearMissingIconKeys(
                db,
                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "alive-64" });
            Assert.Equal(619, cleared);
            Assert.Equal("alive-64", PackageStore.LoadById(db, rows[0].Id)!.IconKey);
            Assert.Null(PackageStore.LoadById(db, rows[619].Id)!.IconKey);

            // Reentrant db.Read falls back to transient connection without deadlock
            var nestedCount = db.Read(_ => db.Read(innerConn =>
            {
                using var c = innerConn.CreateCommand();
                c.CommandText = "SELECT COUNT(*) FROM Packages;";
                return Convert.ToInt64(c.ExecuteScalar());
            }));
            Assert.Equal(620, nestedCount);
        }

        // Dispose 后池/只读连接已完全关闭，可以直接删库文件
        File.Delete(dbPath);
        Assert.False(File.Exists(dbPath));
    }
}

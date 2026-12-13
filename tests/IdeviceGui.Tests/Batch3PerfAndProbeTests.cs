using System.IO;
using IdeviceGui.Services;
using IdeviceIndex;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class Batch3PerfAndProbeTests
{
    [Fact]
    public void IndexTextInvertedIndex_HighFrequencyShortGram_ShortCircuitsToLinearFallback()
    {
        // 所有条目都含 "com.example"，3-gram "com" 命中 100%（> n/2），应短路返回 false 走线性路径
        const int count = 200;
        var entries = new IndexMemorySnapshot.EntryRecord[count];
        for (var i = 0; i < count; i++)
        {
            entries[i] = new IndexMemorySnapshot.EntryRecord(
                id: $"id-{i}",
                bundleId: $"com.example.app{i}",
                bundleLower: $"com.example.app{i}",
                title: i == 77 ? "UniqueTitleXYZ" : $"App {i}",
                baseTitle: i == 77 ? "UniqueTitleXYZ" : $"App {i}",
                version: "1.0",
                versionNum: 10000,
                minOs: "6.0",
                minOsNum: 600,
                size: 1024,
                sizeExact: true,
                deviceMask: 1,
                iconPath: "",
                category: "Games",
                subgenre: "",
                developer: "Dev",
                groupId: i,
                bucket: 0);
        }

        var index = IndexTextInvertedIndex.Build(entries, CancellationToken.None);

        // "com" 覆盖全部 200 条（> 100），应短路返回 false
        Assert.False(index.TryGetCandidates("com", out _));

        // 稀疏词 "UniqueTitleXYZ" 仅命中 1 条，应正常走倒排返回 true 且包含索引 77
        Assert.True(index.TryGetCandidates("UniqueTitleXYZ", out var sparse));
        Assert.Equal(new[] { 77 }, sparse);
    }

    [Fact]
    public async Task IndexMemorySnapshot_StartTextIndexWarmup_BuildsInvertedIndexInBackground()
    {
        using var ws = new TestWorkspace();
        var dbPath = Path.Combine(ws.Root, "index-warmup.db");
        CreateSyntheticIndexDb(dbPath, 2100);

        var ct = TestContext.Current.CancellationToken;
        var db = new IndexDatabase(dbPath);
        var res = db.QueryFullSnapshotWithCancellation(
            new IndexQuery("", 0, 0, IndexSort.Title, false),
            IndexBundleDisplayMode.Adjacent,
            ct);
        Assert.Equal(2100, res.TotalEntries);

        // 等待后台预热完成（最多 5 秒）
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var warmed = false;
        while (DateTime.UtcNow < deadline)
        {
            // 触发一次 3 字符稀疏查询验证结果准确且不抛
            var hit = db.QueryFullSnapshotWithCancellation(
                new IndexQuery("Needle0099", 0, 0, IndexSort.Title, false),
                IndexBundleDisplayMode.Adjacent,
                ct);
            if (hit.TotalEntries == 1)
            {
                warmed = true;
                break;
            }
            await Task.Delay(25, ct);
        }

        Assert.True(warmed);
    }

    [Fact]
    public void PerfProbeLog_RotatesWhenExceedingMaxFileBytes()
    {
        using var ws = new TestWorkspace();
        var logPath = Path.Combine(ws.Root, "perf.log");
        var backupPath = logPath + ".1";

        // 使用极小上限 128 字节触发轮转
        for (var i = 0; i < 6; i++)
        {
            PerfProbeLog.WriteToPath(logPath, $"line-{i}-" + new string('x', 40), maxFileBytes: 128);
        }

        Assert.True(File.Exists(logPath));
        Assert.True(File.Exists(backupPath));
        Assert.True(new FileInfo(logPath).Length < 256);
    }

    [Fact]
    public void DirectoryWriteProbe_CleansUpStaleProbeResidue_OnSuccess()
    {
        using var ws = new TestWorkspace();
        var staleFile = Path.Combine(ws.Root, ".write-probe-deadbeef");
        var staleDir = Path.Combine(ws.Root, ".write-probe-cafebabe");
        var freshFile = Path.Combine(ws.Root, ".write-probe-fresh123");

        File.WriteAllText(staleFile, "x");
        Directory.CreateDirectory(staleDir);
        File.WriteAllText(Path.Combine(staleDir, "probe.tmp"), "x");
        File.WriteAllText(freshFile, "y");

        var oldTime = DateTime.UtcNow.AddMinutes(-15);
        File.SetLastWriteTimeUtc(staleFile, oldTime);
        Directory.SetLastWriteTimeUtc(staleDir, oldTime);

        var ok = AppPaths.TryWriteProbe(ws.Root, out var err);
        Assert.True(ok, err);
        Assert.False(File.Exists(staleFile));
        Assert.False(Directory.Exists(staleDir));
        // 新近创建的探针（可能是并发进程）不得误删
        Assert.True(File.Exists(freshFile));
    }

    private static void CreateSyntheticIndexDb(string dbPath, int count)
    {
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath};Mode=ReadWriteCreate;Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
            CREATE TABLE entries (
                id TEXT PRIMARY KEY,
                bundle_id TEXT NOT NULL,
                bundle_lower TEXT NOT NULL,
                title TEXT NOT NULL,
                version TEXT NOT NULL,
                version_num INTEGER NOT NULL,
                min_os TEXT NOT NULL,
                min_os_num INTEGER NOT NULL,
                size INTEGER NOT NULL,
                size_exact INTEGER NOT NULL,
                device_mask INTEGER NOT NULL,
                icon TEXT NOT NULL,
                category TEXT NOT NULL,
                subgenre TEXT NOT NULL,
                developer TEXT NOT NULL,
                description TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE sources (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                entry_id TEXT NOT NULL,
                source_name TEXT NOT NULL,
                url TEXT NOT NULL
            );
            """;
        cmd.ExecuteNonQuery();

        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO entries (id, bundle_id, bundle_lower, title, version, version_num, min_os, min_os_num, size, size_exact, device_mask, icon, category, subgenre, developer, description)
            VALUES ($id, $bid, $bl, $t, '1.0', 10000, '6.0', 600, 1024, 1, 1, '', 'Games', '', 'Dev', '')
            """;
        var pId = ins.Parameters.Add("$id", Microsoft.Data.Sqlite.SqliteType.Text);
        var pBid = ins.Parameters.Add("$bid", Microsoft.Data.Sqlite.SqliteType.Text);
        var pBl = ins.Parameters.Add("$bl", Microsoft.Data.Sqlite.SqliteType.Text);
        var pT = ins.Parameters.Add("$t", Microsoft.Data.Sqlite.SqliteType.Text);

        for (var i = 0; i < count; i++)
        {
            pId.Value = $"e-{i}";
            pBid.Value = $"com.test.app{i}";
            pBl.Value = $"com.test.app{i}";
            pT.Value = i == 99 ? "Needle0099 Special App" : $"Sample App {i}";
            ins.ExecuteNonQuery();
        }
        tx.Commit();
    }
}

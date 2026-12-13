using System.Diagnostics;
using System.IO;
using System.Xml.Linq;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceIndex;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class Batch2PerfAndIconDbTests
{
    [Fact]
    public void IconBlobStore_单文件读写去重存在性与批量写入()
    {
        using var ws = new TestWorkspace("icon-blob");
        var dataDir = ws.Full("data");
        var store = IconBlobStore.ForDirectory(dataDir);

        // 未写入前不建空库
        Assert.False(store.DatabaseExists);
        Assert.False(store.Exists("abc-64"));
        Assert.Null(store.TryReadPng("abc-64"));
        Assert.Equal((0, 0L), store.Measure());

        var png1 = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3, 4 };
        var png2 = new byte[] { 0x89, 0x50, 0x4E, 0x47, 5, 6, 7, 8, 9 };

        Assert.True(store.PutIfAbsent("k1-64", png1));
        Assert.False(store.PutIfAbsent("k1-64", png2));   // 去重：保留首次写入
        Assert.True(store.DatabaseExists);
        Assert.Equal(png1, store.TryReadPng("k1-64"));

        var inserted = store.PutBatchIfAbsent(new[]
        {
            ("k1-64", png2),
            ("k2-64", png2),
            ("k3-64", png1),
        });
        Assert.Equal(2, inserted);
        Assert.True(store.Exists("k2-64"));
        Assert.Equal(png2, store.TryReadPng("k2-64"));
        Assert.Equal((3, png1.Length * 2L + png2.Length), store.Measure());
        Assert.False(Directory.Exists(Path.Combine(dataDir, "icons")));
    }

    [Fact]
    public void IconBlobStore_坏库自动删除重建不阻断()
    {
        using var ws = new TestWorkspace("icon-corrupt");
        var dataDir = ws.Full("data");
        Directory.CreateDirectory(dataDir);
        File.WriteAllText(IconCachePaths.DatabasePath(dataDir), "not-a-valid-sqlite-database-header");

        var store = IconBlobStore.ForDirectory(dataDir);
        Assert.Null(store.TryReadPng("any-64"));

        var png = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A };
        Assert.True(store.PutIfAbsent("recovered-64", png));
        Assert.Equal(png, store.TryReadPng("recovered-64"));
    }

    [Fact]
    public void PackageStore_LoadAllForLibrary与LoadAll在资料库字段上完全一致()
    {
        using var ws = new TestWorkspace("proj-narrow");
        using var db = AppDatabase.Open(ws.Full("data/library.db"));
        var (root, err) = ScanRootStore.Add(db, ws.Root);
        Assert.Null(err);

        var ipa = ws.AddFile("demo/sample.ipa", 12345);
        var row = new PackageRow
        {
            ScanRootId = root!.Id,
            FilePath = ipa,
            FileName = "sample.ipa",
            NormalizedPath = ipa.ToLowerInvariant(),
            IdentityKind = IdentityKind.FileId,
            VolumeSerial = 11,
            FileIdHigh = 22,
            FileIdLow = 33,
            FileSize = 12345,
            FileMtimeUtc = "2026-12-12T00:00:00Z",
            ContentHash = "hash-unused-in-grid",
            DisplayName = "Demo App",
            BundleId = "com.example.demo",
            Version = "1.2.3",
            Build = "45",
            MinOs = "6.0",
            AppDirName = "Demo.app",
            Sdk = "iphoneos6.1",
            DeviceFamily = "1,2",
            RequiredCaps = "armv7",
            Arch = "armv7,arm64",
            CompressedSize = 10000,
            UncompressedSize = 20000,
            PayloadSize = 19000,
            AppSize = 18000,
            IconKey = "sha1demo-64",
            LaunchImageJson = """{"v":1,"l":[[640,960]],"s":false,"i":[]}""",
            OriginKind = "AppStore",
            ParseVersion = 3,
            ParseState = ParseStates.Ok,
            ExistsFlag = true,
        };
        PackageStore.Save(db, new[] { row });

        var full = Assert.Single(PackageStore.LoadAll(db));
        var narrow = Assert.Single(PackageStore.LoadAllForLibrary(db));

        Assert.Equal(full.Id, narrow.Id);
        Assert.Equal(full.ScanRootId, narrow.ScanRootId);
        Assert.Equal(full.FilePath, narrow.FilePath);
        Assert.Equal(full.FileName, narrow.FileName);
        Assert.Equal(full.NormalizedPath, narrow.NormalizedPath);
        Assert.Equal(full.VolumeSerial, narrow.VolumeSerial);
        Assert.Equal(full.FileIdHigh, narrow.FileIdHigh);
        Assert.Equal(full.FileIdLow, narrow.FileIdLow);
        Assert.Equal(full.FileSize, narrow.FileSize);
        Assert.Equal(full.DisplayName, narrow.DisplayName);
        Assert.Equal(full.BundleId, narrow.BundleId);
        Assert.Equal(full.Version, narrow.Version);
        Assert.Equal(full.Build, narrow.Build);
        Assert.Equal(full.MinOs, narrow.MinOs);
        Assert.Equal(full.AppDirName, narrow.AppDirName);
        Assert.Equal(full.DeviceFamily, narrow.DeviceFamily);
        Assert.Equal(full.Arch, narrow.Arch);
        Assert.Equal(full.AppSize, narrow.AppSize);
        Assert.Equal(full.IconKey, narrow.IconKey);
        Assert.Equal(full.LaunchImageJson, narrow.LaunchImageJson);
        Assert.Equal(full.OriginKind, narrow.OriginKind);
        Assert.Equal(full.ParseState, narrow.ParseState);
        Assert.Equal(full.ParseError, narrow.ParseError);
        Assert.Equal(full.ExistsFlag, narrow.ExistsFlag);
        // 未投影的扫描/历史列保持默认值
        Assert.Null(narrow.ContentHash);
        Assert.Null(narrow.Sdk);
    }

    [Fact]
    public void P2_9护栏_主列表列定义不含WidthAuto且不含IsSharedSizeScope()
    {
        var repoRoot = FindRepoRoot();
        var xamlPath = Path.Combine(repoRoot, "IdeviceGui", "prototype", "IdeviceGui", "Views", "MainWindow.xaml");
        Assert.True(File.Exists(xamlPath), $"找不到 {xamlPath}");

        var doc = XDocument.Load(xamlPath);
        var libraryGrid = doc.Descendants().FirstOrDefault(e =>
            e.Name.LocalName == "DataGrid" &&
            (string?)e.Attribute(XName.Get("Name", "http://schemas.microsoft.com/winfx/2006/xaml")) == "LibraryGrid");
        Assert.NotNull(libraryGrid);

        foreach (var col in libraryGrid!.Descendants().Where(e => e.Name.LocalName.StartsWith("DataGrid", StringComparison.Ordinal) && e.Name.LocalName.EndsWith("Column", StringComparison.Ordinal)))
        {
            var width = (string?)col.Attribute("Width");
            Assert.False(string.Equals(width, "Auto", StringComparison.OrdinalIgnoreCase),
                $"LibraryGrid 列不应使用 Width=\"Auto\"（会触发全行测量）: {col}");
        }

        foreach (var attr in libraryGrid.Descendants().SelectMany(e => e.Attributes()))
        {
            Assert.False(attr.Name.LocalName.Contains("IsSharedSizeScope", StringComparison.OrdinalIgnoreCase),
                $"LibraryGrid 行模板禁止引入 IsSharedSizeScope: {attr}");
        }
    }

    [Fact]
    public void IndexTextInvertedIndex_ASCII与CJK查询结果与全表线性扫描一致()
    {
        var entries = BuildSyntheticEntries(4096);
        var ct = TestContext.Current.CancellationToken;
        var index = IndexTextInvertedIndex.Build(entries, ct);
        Assert.True(index.TermCount > 0);

        // 1. ASCII 3+ 字符命中
        Assert.True(index.TryGetCandidates("angry", out var angryCandidates));
        var expectedAngry = entries
            .Select((e, i) => (e, i))
            .Where(x => x.e.Title.Contains("angry", StringComparison.OrdinalIgnoreCase)
                     || x.e.BundleLower.Contains("angry", StringComparison.OrdinalIgnoreCase)
                     || x.e.Developer.Contains("angry", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.i)
            .ToArray();
        Assert.All(expectedAngry, idx => Assert.Contains(idx, angryCandidates));

        // 2. CJK 2 字命中
        Assert.True(index.TryGetCandidates("三国", out var cjkCandidates));
        var expectedCjk = entries
            .Select((e, i) => (e, i))
            .Where(x => x.e.Title.Contains("三国", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.i)
            .ToArray();
        Assert.NotEmpty(expectedCjk);
        Assert.All(expectedCjk, idx => Assert.Contains(idx, cjkCandidates));

        // 3. 1-2 个纯 ASCII 字符应回退全表扫描
        Assert.False(index.TryGetCandidates("ab", out _));
        Assert.False(index.TryGetCandidates("a", out _));

        // 4. 不存在的词返回 0 候选
        Assert.True(index.TryGetCandidates("zzznomatch999", out var none));
        Assert.Empty(none);
    }

    [Fact]
    public void IndexMemorySnapshot_大规模查询走倒排加速且语义准确()
    {
        using var ws = new TestWorkspace("index-inv");
        var dbPath = ws.Full("index.db");
        CreateSyntheticIndexDb(dbPath, 10000);

        var db = new IndexDatabase(dbPath);
        var ct = TestContext.Current.CancellationToken;
        var stamp = new IndexFileStamp(new FileInfo(dbPath).Length, 0, 0, 0);
        var snapshot = IndexMemorySnapshot.Load(db, stamp, ct);

        // 首次构建倒排并查询
        var query = new IndexQuery(
            Text: "ChronoTrigger",
            DeviceMask: 0,
            MaxMinOs: 0,
            Sort: IndexSort.Title,
            Descending: false);

        var res1 = snapshot.Query(db, query, IndexBundleDisplayMode.Collapsed, ct);
        Assert.Equal(5, res1.TotalEntries);
        Assert.All(res1.Rows, r => Assert.Contains("ChronoTrigger", r.Title, StringComparison.OrdinalIgnoreCase));

        // 暖倒排查询（应显著快于线性扫）
        var sw = Stopwatch.StartNew();
        var res2 = snapshot.Query(db, query with { Text = "三国杀" }, IndexBundleDisplayMode.Off, ct);
        sw.Stop();
        Assert.Equal(5, res2.TotalEntries);
        Assert.True(sw.ElapsedMilliseconds < 500, $"暖倒排查询 10k 条目耗时过长：{sw.ElapsedMilliseconds} ms");

        // Exact 与 Prefix 语义准确
        var exactRes = snapshot.Query(db, query with { Text = "ChronoTrigger 0", MatchMode = IndexSearchMatchMode.Exact }, IndexBundleDisplayMode.Off, ct);
        Assert.Single(exactRes.Rows);
        var prefixRes = snapshot.Query(db, query with { Text = "chronotrigger", MatchMode = IndexSearchMatchMode.Prefix }, IndexBundleDisplayMode.Off, ct);
        Assert.Equal(5, prefixRes.TotalEntries);
    }

    private static IndexMemorySnapshot.EntryRecord[] BuildSyntheticEntries(int count)
    {
        var list = new IndexMemorySnapshot.EntryRecord[count];
        for (var i = 0; i < count; i++)
        {
            var title = (i % 500) switch
            {
                0 => $"Angry Birds Classic {i}",
                1 => $"三国演义高清版 {i}",
                _ => $"Sample Legacy App {i}",
            };
            var bundle = $"com.studio{i % 50}.app{i}";
            list[i] = new IndexMemorySnapshot.EntryRecord(
                id: $"id-{i}",
                bundleId: bundle,
                bundleLower: bundle,
                title: title,
                baseTitle: title,
                version: "1.0",
                versionNum: 10000,
                minOs: "6.0",
                minOsNum: 60000,
                size: 1024 * 1024,
                sizeExact: true,
                deviceMask: 3,
                iconPath: "",
                category: "Games",
                subgenre: "Action",
                developer: $"Dev {i % 100}",
                groupId: i,
                bucket: 0);
        }
        return list;
    }

    private static void CreateSyntheticIndexDb(string dbPath, int count)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE entries (
                id TEXT PRIMARY KEY,
                bundle_id TEXT NOT NULL,
                bundle_lower TEXT NOT NULL,
                title TEXT,
                version TEXT,
                min_os TEXT,
                min_os_num INTEGER,
                size INTEGER,
                size_exact INTEGER,
                device_mask INTEGER,
                icon TEXT,
                category TEXT,
                subgenre TEXT,
                developer TEXT,
                description TEXT
            );
            """;
        cmd.ExecuteNonQuery();

        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = """
            INSERT INTO entries (id, bundle_id, bundle_lower, title, version, min_os, min_os_num, size, size_exact, device_mask, icon, category, subgenre, developer, description)
            VALUES ($id, $b, $bl, $t, $v, '6.0', 60000, 1048576, 1, 3, '', 'Games', 'RPG', 'Studio', '');
            """;
        var pId = ins.Parameters.Add("$id", SqliteType.Text);
        var pB = ins.Parameters.Add("$b", SqliteType.Text);
        var pBl = ins.Parameters.Add("$bl", SqliteType.Text);
        var pT = ins.Parameters.Add("$t", SqliteType.Text);
        var pV = ins.Parameters.Add("$v", SqliteType.Text);

        for (var i = 0; i < count; i++)
        {
            pId.Value = $"e-{i}";
            var bundle = $"com.retro.game{i}";
            pB.Value = bundle;
            pBl.Value = bundle;
            pT.Value = i < 5
                ? $"ChronoTrigger {i}"
                : i is >= 5 and < 10
                    ? $"三国杀经典版 {i}"
                    : $"Retro Application {i}";
            pV.Value = "1.0";
            ins.ExecuteNonQuery();
        }

        tx.Commit();
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")) &&
                Directory.Exists(Path.Combine(dir.FullName, "IdeviceGui")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("未找到包含 Directory.Build.props 与 IdeviceGui 的仓库根目录");
    }
}

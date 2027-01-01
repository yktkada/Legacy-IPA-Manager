using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;
using IdeviceIndex;
using Microsoft.Data.Sqlite;
using Xunit;
using IndexStrings = IdeviceIndex.Resources.Strings;

namespace IdeviceGui.Tests;

/// <summary>
/// 批次 B6-IdeviceIndexAndCore 针对性回归：分页跳转增量计数、缺失图标负缓存、分组定位、
/// 详情合并查询与取消、设置应用无变化跳过、导入单遍哈希/索引/参数缓存、设置单读单写与缓存戳复用。
/// </summary>
public sealed class B6IndexAndCorePerfTests
{
    [Fact]
    public void B6_GetEntryDetails_ReturnsDescriptionsAndSources_AndHonorsCancellation()
    {
        using var ws = new TestWorkspace("b6-get-details");
        var dbPath = ws.Full("details.db");
        CreateDetailsDatabase(dbPath);

        var db = new IndexDatabase(dbPath);
        var (descriptions, sources) = db.GetEntryDetails("com.demo.one@1.0", TestContext.Current.CancellationToken);
        Assert.Equal(2, descriptions.Count);
        Assert.Equal(2, db.GetDescriptions("com.demo.one@1.0").Count);
        Assert.Equal(2, sources.Count);
        Assert.Equal(sources.Count, db.GetSources("com.demo.one@1.0").Count);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
#pragma warning disable xUnit1051 // 故意传入已取消的自定义令牌验证取消链
        Assert.ThrowsAny<OperationCanceledException>(() => db.GetEntryDetails("com.demo.one@1.0", cts.Token));
#pragma warning restore xUnit1051
    }

    [Fact]
    public void B6_RecordLastDownloadDir_SingleReadSingleWrite_AndSkipsWhenRememberDisabled()
    {
        using var ws = new TestWorkspace("b6-record-dir");
        var settingsPath = Path.Combine(ws.Root, "indexer.json");
        new IndexSettingsDraft().Save(settingsPath, ws.Root);
        var chosen = ws.Full("downloads");
        Directory.CreateDirectory(chosen);

        using (IndexerSettings.BeginIoCountScopeForTests(out var counts))
        {
            Assert.True(IndexerSettings.RecordLastDownloadDir(chosen, settingsPath, ws.Root));
            Assert.Equal(1, Interlocked.Read(ref counts[0]));
            Assert.Equal(1, Interlocked.Read(ref counts[1]));
        }
        Assert.Equal(Path.GetFullPath(chosen), IndexerSettings.LoadDownloadSettings(settingsPath, ws.Root).Dir);

        var offDraft = IndexSettingsDraft.Load(settingsPath, ws.Root);
        offDraft.Download = offDraft.Download with { RememberLastDir = false };
        offDraft.Save(settingsPath, ws.Root);

        var other = ws.Full("downloads-other");
        Directory.CreateDirectory(other);
        using (IndexerSettings.BeginIoCountScopeForTests(out var counts))
        {
            Assert.False(IndexerSettings.RecordLastDownloadDir(other, settingsPath, ws.Root));
            Assert.Equal(1, Interlocked.Read(ref counts[0]));
            Assert.Equal(0, Interlocked.Read(ref counts[1]));
        }
        Assert.Equal(Path.GetFullPath(chosen), IndexerSettings.LoadDownloadSettings(settingsPath, ws.Root).Dir);
    }

    [Fact]
    public void B6_SettingsCache_ReusedFileInfo_DetectsExternalStampChange()
    {
        using var ws = new TestWorkspace("b6-settings-stamp");
        var settingsPath = Path.Combine(ws.Root, "indexer.json");
        new IndexSettingsDraft { DisplayLimit = 100 }.Save(settingsPath, ws.Root);
        Assert.Equal(100, IndexerSettings.LoadStartupSnapshot(settingsPath, ws.Root).DisplayLimit);

        var node = JsonNode.Parse(File.ReadAllText(settingsPath))!.AsObject();
        node[IndexerSettings.ListDisplayLimitKey] = 222;
        File.WriteAllText(settingsPath, node.ToJsonString());
        File.SetLastWriteTimeUtc(settingsPath, DateTime.UtcNow.AddSeconds(5));

        Assert.Equal(222, IndexerSettings.LoadStartupSnapshot(settingsPath, ws.Root).DisplayLimit);
    }

    [Fact]
    public void B6_DownloadQueueStore_ApplyColumns_SameSequenceDoesNotBroadcast()
    {
        var store = new DownloadQueueStore();
        var row = new IndexRow
        {
            Id = "com.demo.queue@1.0",
            BundleId = "com.demo.queue",
            Title = "Queue Demo",
            Version = "1.0",
        };
        var (job, added) = store.Enqueue(row);
        Assert.True(added);

        var changes = new List<string?>();
        job.PropertyChanged += (_, e) => changes.Add(e.PropertyName);

        store.ApplyColumns(DownloadQueueColumns.Default);
        Assert.Empty(changes);

        var modified = DownloadQueueColumns.Default.ToList();
        var visibleIndex = modified.FindIndex(s => s.Visible);
        Assert.True(visibleIndex >= 0);
        modified[visibleIndex] = modified[visibleIndex] with { Visible = false };
        store.ApplyColumns(modified);

        Assert.NotEmpty(changes);
        Assert.Contains(nameof(DownloadJobRow.DisplayColumns), changes);
        Assert.Contains(nameof(DownloadJobRow.Display), changes);

        var countAfterChange = changes.Count;
        store.ApplyColumns(modified.ToList());
        Assert.Equal(countAfterChange, changes.Count);

        job.DisplayColumns = job.DisplayColumns.ToList();
        Assert.Equal(countAfterChange, changes.Count);
    }

    [Fact]
    public void B6_SanitizeIconPath_PreservesBehavior_WithNoSeparatorFastPath()
    {
        Assert.Equal("icon.png", IndexImporter.SanitizeIconPath("  icon.png  "));
        Assert.Equal("", IndexImporter.SanitizeIconPath(".."));
        Assert.Equal("", IndexImporter.SanitizeIconPath("icons/../escape.png"));
        Assert.Equal("icons/ab/cd.jpg", IndexImporter.SanitizeIconPath("icons//ab\\cd.jpg"));
        Assert.Equal("", IndexImporter.SanitizeIconPath("/abs/icon.png"));
        Assert.Equal("", IndexImporter.SanitizeIconPath("C:\\icon.png"));
        Assert.Equal("", IndexImporter.SanitizeIconPath("   "));
    }

    [Theory]
    [InlineData(".jsonl")]
    [InlineData(".jsonl.gz")]
    public async Task B6_SingleFileImport_ComputesManifestShaInOnePass(string extension)
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("b6-single-sha-" + extension.Replace('.', '_'));
        var sourcePath = ws.Full("entries" + extension);
        var jsonl = """
            {"id":"com.onepass@1.0","bundle_id":"com.onepass","title":"One Pass","version":"1.0","icon":"icons/onepass.png","description":"单遍描述","description_language":" zh-Hans "}
            """;
        if (extension == ".jsonl.gz")
        {
            using var fs = File.Create(sourcePath);
            using var gz = new GZipStream(fs, CompressionLevel.Optimal);
            using var sw = new StreamWriter(gz, new UTF8Encoding(false));
            await sw.WriteLineAsync(jsonl);
        }
        else
        {
            await File.WriteAllTextAsync(sourcePath, jsonl + "\n", ct);
        }

        var rawBytes = await File.ReadAllBytesAsync(sourcePath, ct);
        var expectedSha = Convert.ToHexString(SHA256.HashData(rawBytes)).ToLowerInvariant();
        var dbPath = ws.Full("index.db");

        var result = await IndexImporter.ImportJsonAsync(
            sourcePath, dbPath, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct);

        Assert.Equal(1, result.TotalEntries);
        Assert.Equal(expectedSha, result.Revision);
        var db = new IndexDatabase(dbPath);
        Assert.Equal(expectedSha, db.GetMeta("manifest_sha256"));
        var entry = db.GetById("com.onepass@1.0");
        Assert.NotNull(entry);
        var descs = db.GetDescriptions("com.onepass@1.0");
        var desc = Assert.Single(descs);
        Assert.Equal("zh-Hans", desc.Language);
        Assert.Equal("单遍描述", desc.Text);
    }

    [Fact]
    public async Task B6_JsonEnvelopePeek_StreamsTopLevelMetadata_AndHashStillCoversWholeFile()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("b6-json-envelope");
        var sourcePath = ws.Full("entries.json");
        var json = """
            {
              "entries": [
                {"id":"com.json.env@1.0","bundle_id":"com.json.env","title":"Json Env","version":"1.0"}
              ],
              "base_revision": "rev-base",
              "revision": "rev-json-2",
              "generated_at": "2026-12-29T00:00:00Z"
            }
            """;
        await File.WriteAllTextAsync(sourcePath, json, ct);
        var expectedSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        var dbPath = ws.Full("json.db");

        var result = await IndexImporter.ImportJsonAsync(
            sourcePath, dbPath, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct);

        Assert.Equal("rev-json-2", result.Revision);
        var db = new IndexDatabase(dbPath);
        Assert.Equal(expectedSha, db.GetMeta("manifest_sha256"));
        Assert.Equal("2026-12-29T00:00:00Z", db.GetMeta("generated_at"));
        Assert.NotNull(db.GetById("com.json.env@1.0"));
    }

    [Fact]
    public async Task B6_JsonEnvelopePeek_HandlesUtf8Bom_AndHashStillCoversWholeFile()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("b6-json-bom");
        var sourcePath = ws.Full("entries-bom.json");
        var json = """
            {
              "base_revision": "rev-bom-base",
              "target_revision": "rev-bom-target",
              "generated_at": "2026-12-29T01:00:00Z",
              "entries": [
                {"id":"com.json.bom@1.0","bundle_id":"com.json.bom","title":"Json BOM","version":"1.0"}
              ]
            }
            """;
        var payload = Encoding.UTF8.GetBytes(json);
        var bytes = new byte[payload.Length + 3];
        bytes[0] = 0xEF; bytes[1] = 0xBB; bytes[2] = 0xBF;
        Buffer.BlockCopy(payload, 0, bytes, 3, payload.Length);
        await File.WriteAllBytesAsync(sourcePath, bytes, ct);
        var expectedSha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        var dbPath = ws.Full("json-bom.db");

        var result = await IndexImporter.ImportJsonAsync(
            sourcePath, dbPath, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct);

        Assert.Equal("rev-bom-target", result.Revision);
        var db = new IndexDatabase(dbPath);
        Assert.Equal(expectedSha, db.GetMeta("manifest_sha256"));
        Assert.Equal("2026-12-29T01:00:00Z", db.GetMeta("generated_at"));
        Assert.NotNull(db.GetById("com.json.bom@1.0"));
    }

    [Fact]
    public async Task B6_IncrementalImport_InvalidRowRollsBackAndKeepsPreviousManifestSha()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("b6-import-rollback");
        var seedPath = ws.Full("seed.jsonl");
        var seedLine = """{"id":"com.roll@1.0","bundle_id":"com.roll","title":"Rollback Seed","version":"1.0"}""";
        await File.WriteAllTextAsync(seedPath, seedLine + "\n", ct);
        var seedSha = Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(seedPath, ct))).ToLowerInvariant();
        var dbPath = ws.Full("index.db");
        await IndexImporter.ImportJsonAsync(seedPath, dbPath, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct);

        var badPath = ws.Full("bad.jsonl");
        await File.WriteAllTextAsync(badPath,
            """{"id":"com.roll@1.0","bundle_id":"com.roll","title":"Should Roll Back","version":"1.0"}""" + "\n" + "{not-json}\n",
            ct);
        await Assert.ThrowsAnyAsync<JsonException>(() => IndexImporter.ImportJsonAsync(
            badPath, dbPath, new IndexImportOptions(IndexImportMode.Incremental, MergeSources: true), ct: ct));

        var db = new IndexDatabase(dbPath);
        Assert.Equal("Rollback Seed", db.GetById("com.roll@1.0")!.Title);
        Assert.Equal(seedSha, db.GetMeta("manifest_sha256"));
    }

    [Fact]
    public async Task B6_IncrementalImport_PreservesSourcesWithoutProperty_AndMergesWhenPresent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("b6-import-sources");
        var seedPath = ws.Full("seed.jsonl");
        var seedLine = """
            {"id":"com.src@1.0","bundle_id":"com.src","title":"Src Seed","version":"1.0","sources":[{"source_id":"s1","url":"https://example.invalid/old.ipa","size":10}]}
            """;
        await File.WriteAllTextAsync(seedPath, seedLine + "\n", ct);
        var dbPath = ws.Full("index.db");
        await IndexImporter.ImportJsonAsync(seedPath, dbPath, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct);

        // 1) 增量条目不带 sources 属性：必须保留旧 sources。
        var noSourcesPath = ws.Full("no-sources.jsonl");
        await File.WriteAllTextAsync(noSourcesPath,
            """{"id":"com.src@1.0","bundle_id":"com.src","title":"Src Updated","version":"1.0"}""" + "\n", ct);
        await IndexImporter.ImportJsonAsync(
            noSourcesPath, dbPath, new IndexImportOptions(IndexImportMode.Incremental, MergeSources: true), ct: ct);

        var db = new IndexDatabase(dbPath);
        Assert.Equal("Src Updated", db.GetById("com.src@1.0")!.Title);
        Assert.Single(db.GetSources("com.src@1.0"));

        // 2) 增量条目带 sources 属性 + MergeSources：旧源保留、同 URL 覆盖、新 URL 追加。
        var mergePath = ws.Full("merge-sources.jsonl");
        await File.WriteAllTextAsync(mergePath,
            """{"id":"com.src@1.0","bundle_id":"com.src","title":"Src Merged","version":"1.0","sources":[{"source_id":"s1","url":"https://example.invalid/old.ipa","size":20},{"source_id":"s2","url":"https://example.invalid/new.ipa","size":30}]}""" + "\n",
            ct);
        await IndexImporter.ImportJsonAsync(
            mergePath, dbPath, new IndexImportOptions(IndexImportMode.Incremental, MergeSources: true), ct: ct);

        var merged = db.GetSources("com.src@1.0");
        Assert.Equal(2, merged.Count);
        Assert.Equal("https://example.invalid/old.ipa", merged[0].Url);
        Assert.Equal(20, merged[0].Size);
        Assert.Equal("https://example.invalid/new.ipa", merged[1].Url);
        Assert.Equal(30, merged[1].Size);
    }

    [Fact]
    public async Task B6_JsonEnvelopePeek_SpansLargeBuffersAndKeepsMetadata()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("b6-json-large-envelope");
        var sourcePath = ws.Full("entries-large.json");
        var longTitle = new string('长', 12000);
        var json = JsonSerializer.Serialize(new
        {
            entries = new[]
            {
                new
                {
                    id = "com.json.large@1.0",
                    bundle_id = "com.json.large",
                    title = longTitle,
                    version = "1.0",
                },
            },
            base_revision = "rev-large-base",
            target_revision = "rev-large-target",
            generated_at = "2026-12-29T02:00:00Z",
        });
        await File.WriteAllTextAsync(sourcePath, json, ct);
        var expectedSha = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        var dbPath = ws.Full("json-large.db");

        var result = await IndexImporter.ImportJsonAsync(
            sourcePath, dbPath, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct);

        Assert.Equal("rev-large-target", result.Revision);
        var db = new IndexDatabase(dbPath);
        Assert.Equal(expectedSha, db.GetMeta("manifest_sha256"));
        Assert.Equal("2026-12-29T02:00:00Z", db.GetMeta("generated_at"));
        Assert.Equal(longTitle, db.GetById("com.json.large@1.0")!.Title);
    }

    [Fact]
    public async Task B6_IncrementalImport_OpCaseAndWhitespace_StillWorks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var ws = new TestWorkspace("b6-import-op");
        var seedPath = ws.Full("seed.jsonl");
        await File.WriteAllTextAsync(seedPath,
            """{"id":"com.op@1.0","bundle_id":"com.op","title":"Op Seed","version":"1.0"}""" + "\n", ct);
        var dbPath = ws.Full("index.db");
        await IndexImporter.ImportJsonAsync(seedPath, dbPath, new IndexImportOptions(IndexImportMode.FullReplace), ct: ct);

        var patchPath = ws.Full("patch.jsonl");
        await File.WriteAllTextAsync(patchPath,
            """{"op":"  DELETE  ","id":"com.op@1.0"}""" + "\n", ct);
        var res = await IndexImporter.ImportJsonAsync(
            patchPath, dbPath, new IndexImportOptions(IndexImportMode.Incremental, MergeSources: true), ct: ct);
        Assert.Equal(1, res.DeletedCount);
        Assert.Null(new IndexDatabase(dbPath).GetById("com.op@1.0"));
    }

    internal static void CreateDetailsDatabase(string dbPath)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath}");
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
            INSERT INTO entries VALUES ('com.demo.one@1.0', 'com.demo.one', 'com.demo.one', 'Demo One', '1.0', '6.0', 60000, 1024, 1, 2, '', 'Games', '', 'Dev');
            INSERT INTO entries VALUES ('com.demo.two@2.0', 'com.demo.two', 'com.demo.two', 'Demo Two', '2.0', '7.0', 70000, 2048, 1, 2, '', 'Tools', '', 'Dev');
            INSERT INTO sources (entry_id, source_id, url, page, size, sha256) VALUES ('com.demo.one@1.0', 's1', 'http://127.0.0.1/one.ipa', '', 1024, NULL);
            INSERT INTO sources (entry_id, source_id, url, page, size, sha256) VALUES ('com.demo.one@1.0', 's2', 'http://127.0.0.1/one-alt.ipa', '', 2048, NULL);
            INSERT INTO descriptions (entry_id, lang, text) VALUES ('com.demo.one@1.0', 'en', 'Desc One EN');
            INSERT INTO descriptions (entry_id, lang, text) VALUES ('com.demo.one@1.0', 'zh-Hans', '描述一');
            INSERT INTO descriptions (entry_id, lang, text) VALUES ('com.demo.two@2.0', 'en', 'Desc Two EN');
            """;
        cmd.ExecuteNonQuery();
        SqliteConnection.ClearAllPools();
    }

    internal static string CreatePagingDatabase(string dbPath, int totalEntries = 520, int groupedEntries = 30)
    {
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
                """;
            cmd.ExecuteNonQuery();

            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = """
                INSERT INTO entries (id, bundle_id, bundle_lower, title, version, min_os, min_os_num, size, size_exact, device_mask, icon, category, subgenre, developer)
                VALUES ($id, $bid, $bidLower, $title, '1.0', '6.0', 60000, 1024, 1, 2, '', 'Games', '', 'Dev')
                """;
            var pId = ins.Parameters.Add("$id", SqliteType.Text);
            var pBid = ins.Parameters.Add("$bid", SqliteType.Text);
            var pBidLower = ins.Parameters.Add("$bidLower", SqliteType.Text);
            var pTitle = ins.Parameters.Add("$title", SqliteType.Text);
            string[] letters = ["A", "B", "C", "D", "E", "F", "G", "H", "I", "J", "K", "L", "M", "N", "O", "P", "Q", "R", "S", "T", "U", "V", "W", "X", "Y", "Z"];
            for (var i = 0; i < totalEntries; i++)
            {
                var isGrouped = i < groupedEntries;
                var bundle = isGrouped ? "com.demo.group" : $"com.demo.app{i:000}";
                var title = isGrouped ? $"Alpha {i:000}" : $"{letters[i % letters.Length]} {i:000}";
                pId.Value = isGrouped ? $"g{i:000}" : $"s{i:000}";
                pBid.Value = bundle;
                pBidLower.Value = bundle;
                pTitle.Value = title;
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }
        SqliteConnection.ClearAllPools();
        return dbPath;
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class B6IndexUiPerfTests
{
    [Fact]
    public void B6_MainWindow_LoadMoreIncrementalJumpBar_AndGroupToggleLookup_StayExact()
    {
        using var ws = new TestWorkspace("b6-jump-loadmore");
        var dbPath = B6IndexAndCorePerfTests.CreatePagingDatabase(ws.Full("paging.db"));
        var defaultSettingsPath = IndexerSettings.DefaultPath;
        var hadDefaultSettings = File.Exists(defaultSettingsPath);
        byte[]? prevSettingsBytes = hadDefaultSettings ? File.ReadAllBytes(defaultSettingsPath) : null;

        try
        {
            var draft = IndexerSettings.LoadDraft(defaultSettingsPath, ws.Root);
            draft.DisplayLimit = 30;
            draft.RightSections = IndexLayoutState.Default.RightSections.ToList();
            draft.QueueColumns = DownloadQueueColumns.Default.ToList();
            draft.Save(defaultSettingsPath, ws.Root);
            IndexerSettings.SaveBundleDisplayMode(IndexBundleDisplayMode.Collapsed, defaultSettingsPath);

            RunOnSta(() =>
            {
                var window = NewOffscreenWindow(dbPath);
                try
                {
                    window.Show();
                    PumpUntil(() => window.RowsForTests.Count >= 30, TimeSpan.FromSeconds(20));
                    Assert.Equal(30, window.RowsForTests.Count);
                    Assert.True(window.HasMoreRowsForTests);
                    AssertJumpBarMatchesRows(window);

                    var groupRow = Assert.Single(window.RowsForTests, r => r.IsGroup);
                    WaitTask(window.ToggleGroupExpandAsync(groupRow));
                    AssertJumpBarMatchesRows(window);
                    Assert.Equal(window.RowsForTests.ToList().IndexOf(groupRow), window.RowIndexByRowForTests[groupRow]);

                    WaitTask(window.ToggleGroupExpandAsync(groupRow));
                    AssertJumpBarMatchesRows(window);
                    Assert.Equal(window.RowsForTests.ToList().IndexOf(groupRow), window.RowIndexByRowForTests[groupRow]);

                    var pages = 0;
                    while (window.HasMoreRowsForTests && pages < 60)
                    {
                        var before = window.RowsForTests.Count;
                        WaitTask(window.LoadMoreRowsAsync());
                        Assert.True(window.RowsForTests.Count > before);
                        AssertJumpBarMatchesRows(window);
                        pages++;
                    }
                    Assert.True(pages > 0);
                    Assert.False(window.HasMoreRowsForTests);
                    Assert.Equal(window.LoadedSqlOffsetForTests, window.RowsForTests.Count);

                    // 分页加载完成后再次展开/收起，验证 O(1) 下标查找仍精确。
                    WaitTask(window.ToggleGroupExpandAsync(groupRow));
                    AssertJumpBarMatchesRows(window);
                    Assert.Equal(window.RowsForTests.ToList().IndexOf(groupRow), window.RowIndexByRowForTests[groupRow]);
                    WaitTask(window.ToggleGroupExpandAsync(groupRow));
                    AssertJumpBarMatchesRows(window);
                    Assert.Equal(window.RowsForTests.ToList().IndexOf(groupRow), window.RowIndexByRowForTests[groupRow]);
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
            RestoreDefaultSettings(defaultSettingsPath, hadDefaultSettings, prevSettingsBytes);
        }
    }

    [Fact]
    public void B6_MainWindow_ReloadKeepsMissingIconNegativeCache_AndClearIconCachesResetsIt()
    {
        using var ws = new TestWorkspace("b6-missing-icon-cache");
        var dbPath = ws.Full("details.db");
        B6IndexAndCorePerfTests.CreateDetailsDatabase(dbPath);
        var defaultSettingsPath = IndexerSettings.DefaultPath;
        var hadDefaultSettings = File.Exists(defaultSettingsPath);
        byte[]? prevSettingsBytes = hadDefaultSettings ? File.ReadAllBytes(defaultSettingsPath) : null;

        try
        {
            var draft = IndexerSettings.LoadDraft(defaultSettingsPath, ws.Root);
            draft.DisplayLimit = 100;
            draft.Save(defaultSettingsPath, ws.Root);
            IndexerSettings.SaveBundleDisplayMode(IndexBundleDisplayMode.Off, defaultSettingsPath);

            RunOnSta(() =>
            {
                var window = NewOffscreenWindow(dbPath);
                try
                {
                    window.Show();
                    PumpUntil(() => window.RowsForTests.Count == 2, TimeSpan.FromSeconds(20));

                    const string iconKey = "icons/missing/none.png";
                    window.MarkIconMissing(iconKey);
                    Assert.True(window.IsKnownMissingIcon(iconKey));

                    WaitTask(window.ReloadAsync());
                    Assert.True(window.IsKnownMissingIcon(iconKey));

                    window.SearchBox.Text = "Demo";
                    WaitTask(window.ReloadAsync());
                    Assert.True(window.IsKnownMissingIcon(iconKey));

                    var clear = typeof(IdeviceIndex.MainWindow).GetMethod(
                        "ClearIconCaches", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    Assert.NotNull(clear);
                    clear!.Invoke(window, null);
                    Assert.False(window.IsKnownMissingIcon(iconKey));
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
            RestoreDefaultSettings(defaultSettingsPath, hadDefaultSettings, prevSettingsBytes);
        }
    }

    [Fact]
    public void B6_MainWindow_RapidSelectionChanges_ShowLatestDetail()
    {
        using var ws = new TestWorkspace("b6-rapid-selection");
        var dbPath = ws.Full("details.db");
        B6IndexAndCorePerfTests.CreateDetailsDatabase(dbPath);
        var defaultSettingsPath = IndexerSettings.DefaultPath;
        var hadDefaultSettings = File.Exists(defaultSettingsPath);
        byte[]? prevSettingsBytes = hadDefaultSettings ? File.ReadAllBytes(defaultSettingsPath) : null;

        try
        {
            RunOnSta(() =>
            {
                var window = NewOffscreenWindow(dbPath);
                try
                {
                    window.Show();
                    PumpUntil(() => window.RowsForTests.Count == 2, TimeSpan.FromSeconds(20));
                    var rows = window.RowsForTests.ToList();

                    window.ResultsGrid.SelectedItem = rows[0];
                    window.ResultsGrid.SelectedItem = rows[1];
                    PumpUntil(() => window.DetailTitle.Text == rows[1].DisplayTitle &&
                                    window.DetailDescription.Text == "Desc Two EN", TimeSpan.FromSeconds(20));
                    Assert.Equal(rows[1].DisplayTitle, window.DetailTitle.Text);
                    Assert.Equal("Desc Two EN", window.DetailDescription.Text);

                    // 等待旧查询若未被取消可能回填的窗口，确认最终仍是最新选中行。
                    PumpFor(TimeSpan.FromMilliseconds(200));
                    Assert.Equal(rows[1].DisplayTitle, window.DetailTitle.Text);
                    Assert.Equal("Desc Two EN", window.DetailDescription.Text);

                    window.ResultsGrid.SelectedItem = null;
                    PumpUntil(() => window.DetailContentPanel.Visibility == Visibility.Collapsed, TimeSpan.FromSeconds(20));
                    PumpFor(TimeSpan.FromMilliseconds(100));
                    Assert.Equal(Visibility.Collapsed, window.DetailContentPanel.Visibility);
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
            RestoreDefaultSettings(defaultSettingsPath, hadDefaultSettings, prevSettingsBytes);
        }
    }

    [Fact]
    public void B6_MainWindow_NewReloadCancelsInFlightLoadMore()
    {
        using var ws = new TestWorkspace("b6-loadmore-cancel");
        var dbPath = B6IndexAndCorePerfTests.CreatePagingDatabase(ws.Full("paging.db"));
        var defaultSettingsPath = IndexerSettings.DefaultPath;
        var hadDefaultSettings = File.Exists(defaultSettingsPath);
        byte[]? prevSettingsBytes = hadDefaultSettings ? File.ReadAllBytes(defaultSettingsPath) : null;

        try
        {
            var draft = IndexerSettings.LoadDraft(defaultSettingsPath, ws.Root);
            draft.DisplayLimit = 30;
            draft.Save(defaultSettingsPath, ws.Root);
            IndexerSettings.SaveBundleDisplayMode(IndexBundleDisplayMode.Off, defaultSettingsPath);

            RunOnSta(() =>
            {
                var window = NewOffscreenWindow(dbPath);
                try
                {
                    window.Show();
                    PumpUntil(() => window.RowsForTests.Count == 30, TimeSpan.FromSeconds(20));
                    Assert.True(window.HasMoreRowsForTests);

                    var inFlightLoadMore = window.LoadMoreRowsAsync();
                    var reload = window.ReloadAsync();
                    WaitTask(reload);
                    WaitTask(inFlightLoadMore);

                    Assert.Equal(30, window.RowsForTests.Count);
                    Assert.Equal(window.LoadedSqlOffsetForTests, window.RowsForTests.Count);
                    Assert.True(window.HasMoreRowsForTests);

                    // 旧分页取消后加载状态已复位，后续翻页仍可正常追加。
                    WaitTask(window.LoadMoreRowsAsync());
                    Assert.Equal(60, window.RowsForTests.Count);
                    Assert.Equal(window.LoadedSqlOffsetForTests, window.RowsForTests.Count);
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
            RestoreDefaultSettings(defaultSettingsPath, hadDefaultSettings, prevSettingsBytes);
        }
    }

    [Fact]
    public void B6_MainWindow_OnSettingsApplied_SkipsUnchangedRightSections()
    {
        using var ws = new TestWorkspace("b6-settings-apply");
        var dbPath = ws.Full("details.db");
        B6IndexAndCorePerfTests.CreateDetailsDatabase(dbPath);
        var defaultSettingsPath = IndexerSettings.DefaultPath;
        var hadDefaultSettings = File.Exists(defaultSettingsPath);
        byte[]? prevSettingsBytes = hadDefaultSettings ? File.ReadAllBytes(defaultSettingsPath) : null;

        try
        {
            var draft = new IndexSettingsDraft();
            draft.Save(defaultSettingsPath, ws.Root);
            IndexerSettings.SaveBundleDisplayMode(IndexBundleDisplayMode.Off, defaultSettingsPath);

            RunOnSta(() =>
            {
                var window = NewOffscreenWindow(dbPath);
                try
                {
                    window.Show();
                    PumpUntil(() => window.RowsForTests.Count == 2, TimeSpan.FromSeconds(20));

                    var applied = IndexSettingsDraft.Load(defaultSettingsPath, ws.Root);
                    window.OnSettingsApplied(applied.Clone());
                    var applyCountBefore = window.RightSectionsApplyCountForTests;

                    window.OnSettingsApplied(applied.Clone());
                    Assert.Equal(applyCountBefore, window.RightSectionsApplyCountForTests);

                    var changed = applied.Clone();
                    var sections = changed.RightSections.ToList();
                    var visibleIdx = sections.FindIndex(s => s.Visible);
                    Assert.True(visibleIdx >= 0);
                    sections[visibleIdx] = sections[visibleIdx] with { Visible = false };
                    changed.RightSections = sections;

                    window.OnSettingsApplied(changed);
                    Assert.Equal(applyCountBefore + 1, window.RightSectionsApplyCountForTests);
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
            RestoreDefaultSettings(defaultSettingsPath, hadDefaultSettings, prevSettingsBytes);
        }
    }

    private static void AssertJumpBarMatchesRows(IdeviceIndex.MainWindow window)
    {
        var rows = window.RowsForTests;
        var expectedCounts = new int[AlphabetBuckets.BucketCount];
        var expectedFirst = new int[AlphabetBuckets.BucketCount];
        AlphabetBuckets.BuildIndex(rows, static r => r.BaseTitle, static r => !r.IsGroupMember, expectedCounts, expectedFirst);
        Assert.Equal(expectedCounts, window.JumpCountsForTests);
        Assert.Equal(expectedFirst, window.JumpFirstIndicesForTests);
    }

    private static IdeviceIndex.MainWindow NewOffscreenWindow(string dbPath) => new(dbPath)
    {
        Left = -32000,
        Top = -32000,
        Width = 800,
        Height = 600,
        ShowActivated = false,
        ShowInTaskbar = false,
    };

    private static void RestoreDefaultSettings(string path, bool hadSettings, byte[]? prevBytes)
    {
        if (hadSettings && prevBytes is not null)
        {
            File.WriteAllBytes(path, prevBytes);
        }
        else if (!hadSettings && File.Exists(path))
        {
            try { File.Delete(path); } catch { /* best-effort cleanup */ }
        }
    }

    private static void WaitTask(Task task)
    {
        PumpUntil(() => task.IsCompleted, TimeSpan.FromSeconds(10));
        Assert.True(task.IsCompleted, "Task did not complete within timeout.");
        task.GetAwaiter().GetResult();
    }

    private static void RunOnSta(Action action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            var prevCulture = Thread.CurrentThread.CurrentCulture;
            var prevUiCulture = Thread.CurrentThread.CurrentUICulture;
            var prevDefaultUiCulture = CultureInfo.DefaultThreadCurrentUICulture;
            var prevIndexCulture = IndexStrings.Culture;
            var prevIndexLang = IdeviceIndex.UiLanguage.CurrentLanguage;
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
                IdeviceIndex.UiLanguage.Apply(null, prevIndexLang);
                IndexStrings.Culture = prevIndexCulture;
                Thread.CurrentThread.CurrentCulture = prevCulture;
                Thread.CurrentThread.CurrentUICulture = prevUiCulture;
                CultureInfo.DefaultThreadCurrentUICulture = prevDefaultUiCulture;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();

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
    }

    private static void PumpFor(TimeSpan duration)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher.CurrentDispatcher)
        {
            Interval = duration,
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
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
            Interval = TimeSpan.FromSeconds(20),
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
        Assert.True(isClosed, "Window did not close within 20s timeout.");
    }
}
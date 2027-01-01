using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using IdeviceIndex;
using LimCli.Cli;
using Microsoft.Data.Sqlite;
using Xunit;
using JsonDocument = System.Text.Json.JsonDocument;

namespace IdeviceGui.Tests;

/// <summary>
/// Phase 2C 回归测试：lim index search / download / import 与 IdeviceIndex.Core 解耦桥接。
/// 全部临时目录位于 D:\Working\probe\_tmp_lim_index_tests_&lt;guid&gt;，Dispose 时清理，绝不写用户 %TEMP%。
/// </summary>
[Collection("LimCli")]
[Trait("Category", "Unit")]
public sealed class LimCliIndexTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Search_EmptyQuery_ReturnsJsonEnvelopeSchemaV1()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();

        var res = await h.RunAsync("index", "search", "--json");

        Assert.Equal(0, res.ExitCode);
        using var doc = JsonDocument.Parse(res.StdOut);
        var root = doc.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.True(root.GetProperty("ok").GetBoolean());
        var data = root.GetProperty("data");
        Assert.Equal(Path.GetFullPath(h.DbPath), data.GetProperty("dbPath").GetString());
        Assert.Equal(3, data.GetProperty("totalCount").GetInt32());
        Assert.True(data.TryGetProperty("totalGroups", out _));
        Assert.Equal(3, data.GetProperty("returned").GetInt32());
        Assert.False(data.GetProperty("grouped").GetBoolean());
        Assert.Equal(3, data.GetProperty("entries").GetArrayLength());
        Assert.Equal("id", data.GetProperty("entries")[0].EnumerateObject().First().Name);
    }

    [Fact]
    public async Task Search_KeywordBundleAndFiltersMatchExpectedRows()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();

        var keyword = await SearchDataAsync(h, "index", "search", "alpha", "--json");
        Assert.Equal(2, keyword.GetProperty("totalCount").GetInt32());

        var bundle = await SearchDataAsync(h, "index", "search", "--bundle", "com.example.alpha", "--json");
        Assert.Equal(2, bundle.GetProperty("totalCount").GetInt32());

        var os = await SearchDataAsync(h, "index", "search", "--os", "6.1", "--json");
        Assert.Equal(1, os.GetProperty("totalCount").GetInt32());
        Assert.Equal("1.0", os.GetProperty("entries")[0].GetProperty("version").GetString());

        var ipad = await SearchDataAsync(h, "index", "search", "--device", "ipad", "--json");
        Assert.True(ipad.GetProperty("totalCount").GetInt32() >= 1);
        foreach (var item in ipad.GetProperty("entries").EnumerateArray())
            Assert.NotEqual(0, item.GetProperty("deviceMask").GetInt32() & 4);

        var arch64 = await SearchDataAsync(h, "index", "search", "--arch", "64", "--json");
        Assert.True(arch64.GetProperty("totalCount").GetInt32() >= 1);
        Assert.DoesNotContain("No Source", arch64.GetRawText(), StringComparison.Ordinal);

        var arch32 = await SearchDataAsync(h, "index", "search", "--arch", "32", "--json");
        Assert.True(arch32.GetProperty("totalCount").GetInt32() >= 1);

        var origin = await SearchDataAsync(h, "index", "search", "--origin", "DECRYPTED", "--json");
        Assert.Equal(1, origin.GetProperty("totalCount").GetInt32());
        Assert.Equal("com.example.beta", origin.GetProperty("entries")[0].GetProperty("bundleId").GetString());
    }

    [Fact]
    public async Task Search_GroupedLimitOffsetAndDefaultLimit()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();

        var grouped = await SearchDataAsync(h, "index", "search", "--grouped", "--limit", "10", "--json");
        Assert.True(grouped.GetProperty("grouped").GetBoolean());
        Assert.True(grouped.GetProperty("totalGroups").GetInt32() >= 2);

        var page1 = await SearchDataAsync(h, "index", "search", "--limit", "1", "--offset", "0", "--json");
        var page2 = await SearchDataAsync(h, "index", "search", "--limit", "1", "--offset", "1", "--json");
        Assert.Equal(1, page1.GetProperty("returned").GetInt32());
        Assert.Equal(1, page2.GetProperty("returned").GetInt32());
        var id1 = page1.GetProperty("entries")[0].GetProperty("id").GetString();
        var id2 = page2.GetProperty("entries")[0].GetProperty("id").GetString();
        Assert.NotEqual(id1, id2);

        // 默认 limit=50、offset=0
        var defaults = await SearchDataAsync(h, "index", "search", "--json");
        Assert.Equal(50, defaults.GetProperty("limit").GetInt32());
        Assert.Equal(0, defaults.GetProperty("offset").GetInt32());
    }

    [Fact]
    public async Task Search_MissingDb_DefaultReturns4ExplicitReturns2()
    {
        using var h = new IndexCliHarness();

        var defMissing = await h.RunAsync("index", "search", "--json");
        Assert.Equal(4, defMissing.ExitCode);
        using (var doc = JsonDocument.Parse(defMissing.StdOut))
        {
            Assert.False(doc.RootElement.GetProperty("ok").GetBoolean());
            Assert.Equal("IndexDatabaseNotFound", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        }

        var explicitMissing = await h.RunAsync("index", "search", "--db", Path.Combine(h.Root, "nope.db"), "--json");
        Assert.Equal(2, explicitMissing.ExitCode);
        using (var doc = JsonDocument.Parse(explicitMissing.StdOut))
        {
            Assert.Equal("InvalidArgument", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
        }
    }

    [Theory]
    [InlineData("--os", "abc")]
    [InlineData("--os", "7..1")]
    [InlineData("--device", "blackberry")]
    [InlineData("--arch", "128")]
    [InlineData("--origin", "pirate")]
    [InlineData("--limit", "0")]
    [InlineData("--limit", "-3")]
    [InlineData("--limit", "10001")]
    [InlineData("--offset", "-1")]
    public async Task Search_InvalidFilterArguments_Return2(string option, string value)
    {
        using var h = await IndexCliHarness.CreateSeededAsync();

        var res = await h.RunAsync("index", "search", option, value, "--json");

        Assert.Equal(2, res.ExitCode);
        using var doc = JsonDocument.Parse(res.StdOut);
        Assert.Equal("InvalidArgument", doc.RootElement.GetProperty("error").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Search_WithoutUdid_NeverTouchesCli()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        h.Cli.ListUdidsHandler = _ => throw new InvalidOperationException("offline violated");

        var res = await h.RunAsync("index", "search", "alpha", "--device", "iphone", "--json");

        Assert.Equal(0, res.ExitCode);
        Assert.Empty(h.Cli.ListUdidsCalls);
        Assert.Equal(0, h.Cli.ProbeCalls);
    }

    [Fact]
    public async Task Search_WithExplicitUdidAndShorthand_AppliesDeviceCompatibility()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        const string udid = "UDID-INDEX-1";
        h.Cli.OnlineUdids.Add(udid);
        h.Cli.Probes[udid] = LimCliFixtures.Probe(productType: "iPhone3,1", version: "6.1.3", cpuArch: "armv7");

        var explicitRes = await h.RunAsync("index", "search", "--udid", udid, "--json");
        Assert.Equal(0, explicitRes.ExitCode);
        using (var doc = JsonDocument.Parse(explicitRes.StdOut))
        {
            var entries = doc.RootElement.GetProperty("data").GetProperty("entries");
            Assert.True(entries.GetArrayLength() >= 1);
            foreach (var e in entries.EnumerateArray())
            {
                Assert.NotEqual(0, e.GetProperty("deviceMask").GetInt32() & 2);
                Assert.Equal("1.0", e.GetProperty("version").GetString()); // 6.1.3 设备只装 min_os<=6.1.3 的条目
            }
        }

        h.Cli.ListUdidsCalls.Clear();
        var shorthandRes = await h.RunAsync("index", "search", "--udid", "c", "--json");
        Assert.Equal(0, shorthandRes.ExitCode);
        Assert.NotEmpty(h.Cli.ListUdidsCalls);
    }

    [Fact]
    public async Task Search_UdidConflictAndDeviceFailures_Return2Or3()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();

        // 冲突退 2（无需任何在线设备）
        Assert.Equal(2, (await h.RunAsync("index", "search", "--udid", "c", "--compat", "a", "--json")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("index", "search", "--compat", "invalid", "--udid", "UDID-X", "--json")).ExitCode);

        // --udid c 0 台退 3
        Assert.Equal(3, (await h.RunAsync("index", "search", "--udid", "c", "--json")).ExitCode);

        // --udid a 属于已适配模式，index search 不支持 -> 2（即使在线设备数 >=2 也先退 2）
        h.Cli.OnlineUdids.Add("U1");
        h.Cli.OnlineUdids.Add("U2");
        Assert.Equal(2, (await h.RunAsync("index", "search", "--udid", "a", "--json")).ExitCode);

        // 显式 UDID 不在线（0 台）退 3
        h.Cli.OnlineUdids.Clear();
        Assert.Equal(3, (await h.RunAsync("index", "search", "--udid", "U-MISSING", "--json")).ExitCode);

        // 身份校验失败（ProductType 为空）退 3
        h.Cli.OnlineUdids.Add("U-BAD");
        h.Cli.Probes["U-BAD"] = LimCliFixtures.Probe(productType: "");
        Assert.Equal(3, (await h.RunAsync("index", "search", "--udid", "U-BAD", "--json")).ExitCode);
    }

    [Fact]
    public async Task Download_MissingDuplicateAndInvalidOptions_Return2()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        var id = FirstEntryId(h);

        Assert.Equal(2, (await h.RunAsync("index", "download", "--out", h.OutDir, "--json")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("index", "download", "com.missing@1.0", "--out", h.OutDir, "--json")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("index", "download", id, id, "--out", h.OutDir, "--json")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("index", "download", id, "--concurrency", "0", "--out", h.OutDir, "--json")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("index", "download", id, "--concurrency", "17", "--out", h.OutDir, "--json")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("index", "download", id, "--timeout", "0", "--out", h.OutDir, "--json")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("index", "download", id, "--timeout", "3601", "--out", h.OutDir, "--json")).ExitCode);
        Assert.False(h.SeamCalled);
    }

    [Theory]
    [InlineData(@"E:\iOS游戏与程序")]
    [InlineData(@"e:\IOS游戏与程序\inner\dir")]
    public async Task Download_ReadOnlyMediaOutDirectory_Returns2(string outDir)
    {
        using var h = await IndexCliHarness.CreateSeededAsync();

        var res = await h.RunAsync("index", "download", FirstEntryId(h), "--out", outDir, "--json");

        Assert.Equal(2, res.ExitCode);
        Assert.False(h.SeamCalled);
        Assert.False(Directory.Exists(outDir));
    }

    [Fact]
    public async Task Download_NoAvailableSource_Returns4()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        var id = FirstEntryId(h);
        using (var conn = new SqliteConnection($"Data Source={h.DbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM sources WHERE entry_id = $id";
            cmd.Parameters.AddWithValue("$id", id);
            cmd.ExecuteNonQuery();
        }

        var res = await h.RunAsync("index", "download", id, "--out", h.OutDir, "--json");

        Assert.Equal(4, res.ExitCode);
        Assert.False(h.SeamCalled);
    }

    [Fact]
    public async Task Download_FakeSeamSuccess_ReturnsStructuredJson()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        var id = FirstEntryId(h);
        h.DownloadHandler = (req, _) =>
        {
            Assert.Equal(3, req.Concurrency);
            Assert.Equal(120, req.TimeoutSeconds);
            Assert.Single(req.Entries);
            return Task.FromResult(new LimIndexDownloadResult(
                LimIndexDownloadOutcome.Success, 1, 1, 0, 0, "",
                [new LimIndexDownloadItemResult(req.Entries[0].Id, "succeeded", Path.Combine(req.OutDirectory, "a.ipa"), null)]));
        };

        var res = await h.RunAsync(
            "index", "download", id, "--out", h.OutDir,
            "--concurrency", "3", "--timeout", "120", "--json");

        Assert.Equal(0, res.ExitCode);
        Assert.True(h.SeamCalled);
        using var doc = JsonDocument.Parse(res.StdOut);
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(1, data.GetProperty("totalCount").GetInt64());
        Assert.Equal(1, data.GetProperty("succeededCount").GetInt64());
        Assert.Equal(id, data.GetProperty("items")[0].GetProperty("id").GetString());
    }

    [Fact]
    public async Task Download_FakeSeamFailures_MapTo567130()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        var id = FirstEntryId(h);

        var outcomes = new (LimIndexDownloadOutcome Outcome, int Expected)[]
        {
            (LimIndexDownloadOutcome.Aria2Unavailable, 5),
            (LimIndexDownloadOutcome.NetworkOrDownloadFailed, 6),
            (LimIndexDownloadOutcome.Cancelled, 130),
            (LimIndexDownloadOutcome.BoundaryError, 5),
        };
        foreach (var (outcome, expected) in outcomes)
        {
            h.DownloadHandler = (req, _) => Task.FromResult(LimIndexDownloadResult.Failed(outcome, req.Entries.Count, "simulated"));
            var res = await h.RunAsync("index", "download", id, "--out", h.OutDir, "--json");
            Assert.True(res.ExitCode == expected, $"outcome {outcome} gave {res.ExitCode} instead of {expected}: {res.StdOut}{res.StdErr}");
        }

        h.DownloadHandler = (_, token) => Task.FromCanceled<LimIndexDownloadResult>(new CancellationToken(canceled: true));
        Assert.Equal(130, (await h.RunAsync("index", "download", id, "--out", h.OutDir, "--json")).ExitCode);
    }

    [Fact]
    public async Task Download_DefaultSeamWithoutAria2_Returns5WithoutLaunchingProcess()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        // h.DownloadHandler 为 null -> 走真实默认 seam；空 ToolkitDir 没有 aria2c.exe -> 立即退 5
        var res = await h.RunAsync("index", "download", FirstEntryId(h), "--out", h.OutDir, "--json");
        Assert.Equal(5, res.ExitCode);
        Assert.False(Directory.EnumerateFiles(h.OutDir, "*.ipa").Any());
    }

    [Fact]
    public async Task Download_MissingDb_MapsDefault4Explicit2()
    {
        using var h = new IndexCliHarness();
        Assert.Equal(4, (await h.RunAsync("index", "download", "x@1", "--out", h.OutDir, "--json")).ExitCode);
        Assert.Equal(2, (await h.RunAsync(
            "index", "download", "x@1", "--db", Path.Combine(h.Root, "missing.db"), "--out", h.OutDir, "--json")).ExitCode);
    }

    [Fact]
    public async Task Import_LocalJsonlFull_AndJsonArrayFull_SucceedWithExpectedFields()
    {
        using var h = new IndexCliHarness();
        var jsonl = h.WriteSeedJsonl("seed.jsonl");
        var targetDb = Path.Combine(h.DataDir, "imported-jsonl.db");

        var r1 = await h.RunAsync("index", "import", jsonl, "--db", targetDb, "--json");
        Assert.True(r1.ExitCode == 0, r1.StdOut + r1.StdErr);
        using (var doc = JsonDocument.Parse(r1.StdOut))
        {
            Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32());
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(Path.GetFullPath(targetDb), data.GetProperty("targetDbPath").GetString());
            Assert.Equal(3, data.GetProperty("totalEntries").GetInt64());
            Assert.Equal(3, data.GetProperty("upsertedCount").GetInt64());
            Assert.False(data.GetProperty("wasIncremental").GetBoolean());
            Assert.True(data.TryGetProperty("deletedCount", out _));
            Assert.True(data.TryGetProperty("revision", out _));
        }

        // search 能直接读到刚导入的目标库
        var searchRes = await h.RunAsync("index", "search", "--db", targetDb, "--bundle", "com.example.alpha", "--json");
        Assert.Equal(0, searchRes.ExitCode);
        using (var doc = JsonDocument.Parse(searchRes.StdOut))
        {
            Assert.True(doc.RootElement.GetProperty("data").GetProperty("totalCount").GetInt32() >= 1);
        }

        // JSON 数组导入
        var jsonPath = Path.Combine(h.SourcesDir, "entries.json");
        File.WriteAllText(jsonPath, "[" + string.Join(",", IndexCliHarness.BuildSeedLines()) + "]");
        var jsonTarget = Path.Combine(h.DataDir, "imported-json.db");
        var r2 = await h.RunAsync("index", "import", jsonPath, "--db", jsonTarget, "--json");
        Assert.True(r2.ExitCode == 0, r2.StdOut + r2.StdErr);
        Assert.True(File.Exists(jsonTarget));
    }

    [Fact]
    public async Task Import_LocalIndexDb_ImportsIntoTargetPath()
    {
        using var h = new IndexCliHarness();
        var jsonl = h.WriteSeedJsonl("seed-for-db.jsonl");
        var sourceDb = Path.Combine(h.SourcesDir, "source.db");
        await IndexImporter.ImportJsonAsync(
            jsonl, sourceDb, new IndexImportOptions(IndexImportMode.FullReplace), ct: Ct);

        var targetDb = Path.Combine(h.DataDir, "copied.db");
        var res = await h.RunAsync("index", "import", sourceDb, "--db", targetDb, "--json");

        Assert.True(res.ExitCode == 0, res.StdOut + res.StdErr);
        using var doc = JsonDocument.Parse(res.StdOut);
        Assert.Equal(3, doc.RootElement.GetProperty("data").GetProperty("totalEntries").GetInt64());
        Assert.True(File.Exists(targetDb));
    }

    [Fact]
    public async Task Import_LocalManifestJson_FullReplace_Succeeds()
    {
        using var h = new IndexCliHarness();
        var pkgDir = Path.Combine(h.SourcesDir, "pkg");
        Directory.CreateDirectory(pkgDir);
        var gzPath = Path.Combine(pkgDir, "entries.jsonl.gz");
        await using (var fs = File.Create(gzPath))
        await using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
        await using (var sw = new StreamWriter(gz, new UTF8Encoding(false)))
        {
            foreach (var line in IndexCliHarness.BuildSeedLines())
                await sw.WriteLineAsync(line);
        }
        var gzBytes = await File.ReadAllBytesAsync(gzPath, Ct);
        var sha = Convert.ToHexString(SHA256.HashData(gzBytes)).ToLowerInvariant();
        var manifestPath = Path.Combine(pkgDir, "manifest.json");
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            revision = "rev-m1",
            entry_count = 3,
            entries = new
            {
                path = "entries.jsonl.gz",
                format = "jsonl",
                compression = "gzip",
                bytes = gzBytes.Length,
                sha256 = sha,
            },
        }), Ct);

        var targetDb = Path.Combine(h.DataDir, "manifest.db");
        var res = await h.RunAsync("index", "import", manifestPath, "--db", targetDb, "--json");

        Assert.True(res.ExitCode == 0, res.StdOut + res.StdErr);
        using var doc = JsonDocument.Parse(res.StdOut);
        var data = doc.RootElement.GetProperty("data");
        Assert.Equal(3, data.GetProperty("totalEntries").GetInt64());
        Assert.Equal("rev-m1", data.GetProperty("revision").GetString());
    }

    [Fact]
    public async Task Import_IncrementalPatchFullThenIncremental_AndInvalidMode()
    {
        using var h = new IndexCliHarness();
        var seedFull = Path.Combine(h.SourcesDir, "inc-seed.json");
        await File.WriteAllTextAsync(seedFull, JsonSerializer.Serialize(new
        {
            target_revision = "rev-1",
            entries = new object[]
            {
                new { id = "com.inc.keep@1.0", bundle_id = "com.inc.keep", title = "Keep", version = "1.0" },
                new { id = "com.inc.del@1.0", bundle_id = "com.inc.del", title = "Del", version = "1.0" },
            },
        }), Ct);

        var targetDb = Path.Combine(h.DataDir, "inc.db");
        var full = await h.RunAsync("index", "import", seedFull, "--db", targetDb, "--mode", "full", "--json");
        Assert.True(full.ExitCode == 0, full.StdOut + full.StdErr);

        var patch = Path.Combine(h.SourcesDir, "inc-patch.json");
        await File.WriteAllTextAsync(patch, JsonSerializer.Serialize(new
        {
            base_revision = "rev-1",
            target_revision = "rev-2",
            operations = new object[]
            {
                new { op = "upsert", id = "com.inc.keep@1.0", bundle_id = "com.inc.keep", title = "Keep Updated", version = "1.0" },
                new { op = "delete", id = "com.inc.del@1.0" },
                new { op = "upsert", id = "com.inc.add@1.0", bundle_id = "com.inc.add", title = "Add", version = "1.0" },
            },
        }), Ct);

        var inc = await h.RunAsync(
            "index", "import", patch, "--db", targetDb, "--mode", "incremental",
            "--no-merge-sources", "--no-verify-base", "--json");
        Assert.True(inc.ExitCode == 0, inc.StdOut + inc.StdErr);
        using (var doc = JsonDocument.Parse(inc.StdOut))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.True(data.GetProperty("wasIncremental").GetBoolean());
            Assert.Equal("rev-2", data.GetProperty("revision").GetString());
        }

        Assert.Equal(2, (await h.RunAsync("index", "import", seedFull, "--db", targetDb, "--mode", "bogus", "--json")).ExitCode);
    }

    [Fact]
    public async Task Import_ReadOnlyDbTargetMissingSourceAndCorruptInputs_FailWithExpectedCodes()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        var jsonl = h.WriteSeedJsonl("valid.jsonl");

        var readOnlyTarget = Path.Combine(LimStartup.ReadOnlyMediaRoot, "sub", "index.db");
        var r1 = await h.RunAsync("index", "import", jsonl, "--db", readOnlyTarget, "--json");
        Assert.Equal(2, r1.ExitCode);
        Assert.False(File.Exists(readOnlyTarget));

        var r2 = await h.RunAsync(
            "index", "import", Path.Combine(h.SourcesDir, "does-not-exist.jsonl"),
            "--db", Path.Combine(h.DataDir, "t.db"), "--json");
        Assert.Equal(2, r2.ExitCode);

        var badJsonl = Path.Combine(h.SourcesDir, "corrupt.jsonl");
        await File.WriteAllTextAsync(badJsonl, "{not-valid-json\n{\"also\":\"broken\"\n", Ct);
        var r3 = await h.RunAsync("index", "import", badJsonl, "--db", Path.Combine(h.DataDir, "bad.db"), "--json");
        Assert.Equal(2, r3.ExitCode);

        var unknown = Path.Combine(h.SourcesDir, "notes.txt");
        await File.WriteAllTextAsync(unknown, "hello", Ct);
        var r4 = await h.RunAsync("index", "import", unknown, "--db", Path.Combine(h.DataDir, "u.db"), "--json");
        Assert.Equal(2, r4.ExitCode);
    }

    [Fact]
    public async Task GuiModuleInitializer_RegistersCoreTextAndRowBrushResolvers()
    {
        IdeviceIndex.IndexCoreTextRegistration.Register();

        Assert.False(string.IsNullOrWhiteSpace(IndexCoreText.Common_Unknown));
        var entry = new IndexRow
        {
            Id = "com.brush@1.0",
            BundleId = "com.brush",
            Title = "Brush Test",
            MinOs = "6.0",
        };
        Assert.NotNull(entry.EffectiveRowBackground);
        Assert.NotNull(entry.EffectiveRowForeground);
        Assert.NotNull(entry.EffectiveRowBorderThickness);
        Assert.NotNull(entry.TitleMargin);
        Assert.NotNull(entry.TitleFontWeight);
        Assert.IsAssignableFrom<Brush>(entry.EffectiveRowBackground);
        Assert.IsAssignableFrom<Thickness>(entry.EffectiveRowBorderThickness);

        var job = new DownloadJobRow(entry, Array.Empty<DownloadQueueColumn>(), sourceSummary: null, targetPath: "", note: null)
        {
            Status = DownloadJobStatus.Pending,
        };
        Assert.NotNull(job.RowBrush);
        Assert.IsAssignableFrom<Brush>(job.RowBrush);
        await Task.CompletedTask;
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Search_AdaptedModeA_ReturnsUsageError2()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();

        var r1 = await h.RunAsync("index", "search", "--udid", "a", "--json");
        Assert.Equal(2, r1.ExitCode);
        Assert.Equal("InvalidArgument", JsonDocument.Parse(r1.StdOut).RootElement.GetProperty("error").GetProperty("type").GetString());

        Assert.Equal(2, (await h.RunAsync("index", "search", "--compat", "a", "--json")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("index", "search", "--compat", "a", "--udid", "UDID-X", "--json")).ExitCode);
        Assert.Empty(h.Cli.ListUdidsCalls);
        Assert.Equal(0, h.Cli.ProbeCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Search_DeviceCompat32BitIPhone_CModeExcludesArm64OnlyAndKeepsUnknowns()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        var compatDb = await WriteCompatDbAsync(h);
        const string udid = "UDID-32BIT";
        h.Cli.OnlineUdids.Add(udid);
        h.Cli.Probes[udid] = LimCliFixtures.Probe(
            productType: "iPhone5,2", version: "8.4", cpuArch: "armv7s", hardwareModel: "N42AP");

        var data = await SearchDataAsync(h, "index", "search", "--db", compatDb, "--udid", udid, "--compat", "c", "--limit", "100", "--json");
        var ids = data.GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("id").GetString()).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("com.compat.armv7@1.0", ids);
        Assert.Contains("com.compat.unkarch@1.0", ids); // 未知架构 arch_mask=0 放行
        Assert.DoesNotContain("com.compat.arm64@1.0", ids); // 纯 arm64 在 32 位设备上排除
        Assert.Contains("com.compat.unkmin@1.0", ids);  // min_os_num=0 保留
        Assert.Contains("com.compat.unkdev@1.0", ids);  // iPhone 上 device_mask=0 保留
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Search_DeviceCompatIPad_CModeIncludesPhoneAndPadExcludesUnknownDeviceMask()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        var compatDb = await WriteCompatDbAsync(h);
        const string udid = "UDID-IPAD";
        h.Cli.OnlineUdids.Add(udid);
        h.Cli.Probes[udid] = LimCliFixtures.Probe(
            productType: "iPad4,1", version: "9.3.5", cpuArch: "arm64", hardwareModel: "J71AP");

        var data = await SearchDataAsync(h, "index", "search", "--db", compatDb, "--udid", udid, "--compat", "c", "--limit", "100", "--json");
        var ids = data.GetProperty("entries").EnumerateArray()
            .Select(e => e.GetProperty("id").GetString()).ToHashSet(StringComparer.Ordinal);

        Assert.Contains("com.compat.armv7@1.0", ids);     // device_mask=2 iPhone
        Assert.Contains("com.compat.ipad@1.0", ids);      // device_mask=4 iPad
        Assert.Contains("com.compat.universal@1.0", ids); // device_mask=6 Universal
        Assert.DoesNotContain("com.compat.unkdev@1.0", ids); // iPad 不放行 device_mask=0
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task WritePathGuards_DeviceNamespaceAdminShareAndJunctions_Return2()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        var jsonl = h.WriteSeedJsonl("guard-seed.jsonl");
        var id = FirstEntryId(h);

        foreach (var bad in new[] { @"\\?\E:\iOS游戏与程序\sub\index.db", @"\\localhost\E$\iOS游戏与程序\x.db" })
        {
            Assert.Equal(2, (await h.RunAsync("index", "import", jsonl, "--db", bad, "--json")).ExitCode);
            Assert.Equal(2, (await h.RunAsync("index", "download", id, "--out", bad, "--json")).ExitCode);
        }

        var realDir = Path.Combine(h.Root, "junction-real-target");
        var junctionDir = Path.Combine(h.Root, "junction-link");
        Directory.CreateDirectory(realDir);
        TestBoundaryHelpers.CreateJunction(junctionDir, realDir);
        h.Junctions.Add(junctionDir);

        var viaJunctionDb = Path.Combine(junctionDir, "sub", "index.db");
        var viaJunctionOut = Path.Combine(junctionDir, "out");
        Assert.Equal(2, (await h.RunAsync("index", "import", jsonl, "--db", viaJunctionDb, "--json")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("index", "download", id, "--out", viaJunctionOut, "--json")).ExitCode);
        Assert.Empty(Directory.EnumerateFileSystemEntries(realDir));
        Assert.False(h.SeamCalled);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Import_RemoteDbWithCustomDbTarget_WritesExactTargetAndSkipsSidecarSettings()
    {
        using var h = new IndexCliHarness();
        var sourceDb = Path.Combine(h.SourcesDir, "remote-source.db");
        await IndexImporter.ImportJsonAsync(
            h.WriteSeedJsonl("remote-db-seed.jsonl"), sourceDb,
            new IndexImportOptions(IndexImportMode.FullReplace), ct: Ct);
        var dbBytes = await File.ReadAllBytesAsync(sourceDb, Ct);
        var shaHex = Convert.ToHexString(SHA256.HashData(dbBytes)).ToLowerInvariant();

        h.HttpHandler = new DelegateHttpHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(shaHex, Encoding.UTF8),
                });
            }
            if (path.EndsWith("/index.db", StringComparison.OrdinalIgnoreCase))
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(dbBytes),
                });
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var targetDir = Path.Combine(h.Root, "remote-db-custom");
        var targetDb = Path.Combine(targetDir, "custom.db");
        var res = await h.RunAsync("index", "import", "https://example.invalid/pkg/index.db", "--db", targetDb, "--json");

        Assert.True(res.ExitCode == 0, res.StdOut + res.StdErr);
        Assert.True(File.Exists(targetDb));
        using (var doc = JsonDocument.Parse(res.StdOut))
        {
            var data = doc.RootElement.GetProperty("data");
            Assert.Equal(Path.GetFullPath(targetDb), data.GetProperty("targetDbPath").GetString());
            Assert.Equal(3, data.GetProperty("totalEntries").GetInt64());
        }
        Assert.False(File.Exists(Path.Combine(targetDir, "index", "index.db")));
        Assert.False(File.Exists(Path.Combine(targetDir, "indexer.json")));
        Assert.False(File.Exists(Path.Combine(h.DataDir, "indexer.json")));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Import_RemoteManifestWithCustomDbTarget_DoesNotCreateIndexerJson()
    {
        using var h = new IndexCliHarness();
        var pkgDir = Path.Combine(h.SourcesDir, "remote-manifest");
        Directory.CreateDirectory(pkgDir);
        var gzPath = Path.Combine(pkgDir, "entries.jsonl.gz");
        await using (var fs = File.Create(gzPath))
        await using (var gz = new GZipStream(fs, CompressionLevel.Optimal))
        await using (var sw = new StreamWriter(gz, new UTF8Encoding(false)))
        {
            foreach (var line in IndexCliHarness.BuildSeedLines())
                await sw.WriteLineAsync(line);
        }
        var gzBytes = await File.ReadAllBytesAsync(gzPath, Ct);
        var sha = Convert.ToHexString(SHA256.HashData(gzBytes)).ToLowerInvariant();
        var manifestJson = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schema = "legacy-ipa-index",
            schema_version = 1,
            revision = "rev-remote-1",
            entry_count = 3,
            entries = new
            {
                path = "entries.jsonl.gz",
                format = "jsonl",
                compression = "gzip",
                bytes = gzBytes.Length,
                sha256 = sha,
            },
        });

        h.HttpHandler = new DelegateHttpHandler((req, _) =>
        {
            var path = req.RequestUri?.AbsolutePath ?? "";
            if (path.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(manifestJson) });
            if (path.EndsWith("/entries.jsonl.gz", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(gzBytes) });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        });

        var targetDir = Path.Combine(h.Root, "remote-manifest-custom");
        var targetDb = Path.Combine(targetDir, "custom.db");
        var res = await h.RunAsync("index", "import", "https://example.invalid/manifest/manifest.json", "--db", targetDb, "--json");

        Assert.True(res.ExitCode == 0, res.StdOut + res.StdErr);
        Assert.True(File.Exists(targetDb));
        Assert.False(File.Exists(Path.Combine(targetDir, "indexer.json")));
        Assert.False(File.Exists(Path.Combine(h.DataDir, "indexer.json")));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DownloadEngine_SessionOverrides_SurviveReload_AndCliRangeBoundsEnforced()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        var settingsPath = Path.Combine(h.DataDir, "indexer.json");
        await File.WriteAllTextAsync(settingsPath, "{\"Download.Concurrency\":7,\"Download.Timeout\":300}", Ct);

        await using var engine = new DownloadEngine(
            _ => Array.Empty<SourceRow>(),
            programDir: h.Root,
            settingsPath: settingsPath,
            dataDir: h.DataDir,
            aria2Dir: h.ToolkitDir);

        var before = InvokeLoadSettings(engine);
        Assert.Equal((7, 300), before);

        engine.SetSessionOverrides(3, 45);
        Assert.Equal((3, 45), InvokeLoadSettings(engine));

        // 磁盘配置改变后重载仍保持会话覆盖
        await File.WriteAllTextAsync(settingsPath, "{\"Download.Concurrency\":2,\"Download.Timeout\":200}", Ct);
        Assert.Equal((3, 45), InvokeLoadSettings(engine));

        var id = FirstEntryId(h);
        Assert.Equal(2, (await h.RunAsync("index", "download", id, "--concurrency", "9", "--out", h.OutDir, "--json")).ExitCode);
        Assert.Equal(2, (await h.RunAsync("index", "download", id, "--timeout", "5", "--out", h.OutDir, "--json")).ExitCode);
        Assert.False(h.SeamCalled);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task DownloadEngine_Aria2ToolkitDir_SeparatedFromProgramAndDataDirs()
    {
        using var h = new IndexCliHarness();
        var progDir = Path.Combine(h.Root, "pc05-prog");
        var toolkitDir = Path.Combine(progDir, "toolkit");
        var dataDir = Path.Combine(progDir, "data-custom");
        var libraryDir = Path.Combine(progDir, "library");
        Directory.CreateDirectory(toolkitDir);
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(libraryDir);
        await File.WriteAllBytesAsync(Path.Combine(toolkitDir, "aria2c.exe"), new byte[] { 0x4D, 0x5A, 0x00 }, Ct);
        var settingsPath = Path.Combine(dataDir, "indexer.json");

        var aria2Dir = LimIndexDefaultDownload.ResolveAria2ProgramDir(toolkitDir, progDir);
        Assert.Equal(Path.GetFullPath(toolkitDir), aria2Dir);

        var boundary = DownloadPathPolicy.ValidateWriteDirectory(libraryDir, progDir, settingsPath);
        Assert.True(boundary.Ok, boundary.ErrorMessage);

        await using var engine = new DownloadEngine(
            _ => Array.Empty<SourceRow>(),
            programDir: progDir,
            settingsPath: settingsPath,
            dataDir: dataDir,
            aria2Dir: aria2Dir);

        Assert.Equal(Path.GetFullPath(toolkitDir), GetPrivateField<string>(engine, "_aria2Dir"));
        Assert.Equal(Path.GetFullPath(progDir), GetPrivateField<string>(engine, "_programDir"));
        Assert.Equal(Path.GetFullPath(dataDir), GetPrivateField<string>(engine, "_dataDir"));
        Assert.Equal(Path.Combine(Path.GetFullPath(dataDir), "dead_links.json"), engine.DeadLinksFilePath);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Search_OfflineWithoutUdid_NeverInvokesToolkitDirectoryResolver()
    {
        using var h = await IndexCliHarness.CreateSeededAsync();
        h.OmitToolkitDirectory = true;
        h.ToolkitDirectoryResolver = _ => throw new InvalidOperationException("must not be called");

        var res = await h.RunAsync("index", "search", "alpha", "--json");

        Assert.Equal(0, res.ExitCode);
        Assert.Empty(h.Cli.ListUdidsCalls);
    }

    [Fact]
    [Trait("Category", "Unit")]
    public async Task Aria2Verifier_VerifyAsync_AlreadyCanceledTokenThrowsOperationCanceled()
    {
        using var h = new IndexCliHarness();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Aria2Verifier.VerifyAsync(h.ToolkitDir, new CancellationToken(canceled: true)));
    }

    [Fact]
    [Trait("Category", "Unit")]
    public void IndexCoreText_ChineseCulture_ResolvesTranslatedCliKeys()
    {
        var prevCulture = LimCli.Resources.Strings.Culture;
        try
        {
            LimCli.Resources.Strings.Culture = CultureInfo.GetCultureInfo("zh-CN");
            CoreTextRegistration.Register();

            var keys = new[]
            {
                "Download_Note_NoSources",
                "Download_Error_FailedFormat",
                "Import_Error_UnverifiedDbRejected",
                "Aria2_Error_FilesMissingFormat",
                "Policy_Error_OutsideProgramDirFormat",
            };
            foreach (var key in keys)
            {
                var text = IndexCoreText.Get(key);
                Assert.Matches(@"[\u4e00-\u9fff]", text);
            }
            Assert.NotEqual("No download source available", IndexCoreText.Get("Download_Note_NoSources"));
            Assert.NotEqual("Write outside program directory is blocked by security policy: {0}",
                IndexCoreText.Get("Policy_Error_OutsideProgramDirFormat"));
            Assert.Contains("pkg.ipa", IndexCoreText.Format("Download_Error_FailedFormat", "pkg.ipa"));
        }
        finally
        {
            LimCli.Resources.Strings.Culture = prevCulture;
            IdeviceGui.Services.CoreBridgeBootstrap.Initialize();
            IdeviceIndex.IndexCoreTextRegistration.Register();
        }
    }

    private static (int Concurrency, int Timeout) InvokeLoadSettings(DownloadEngine engine)
    {
        var method = typeof(DownloadEngine).GetMethod("LoadAndCacheSettings", BindingFlags.Instance | BindingFlags.NonPublic)
                     ?? throw new InvalidOperationException("LoadAndCacheSettings not found");
        var settings = Assert.IsType<DownloadSettings>(method.Invoke(engine, null));
        return (settings.Concurrency, settings.Timeout);
    }

    private static T GetPrivateField<T>(object instance, string fieldName)
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic)
                    ?? throw new InvalidOperationException($"Field {fieldName} not found");
        return Assert.IsType<T>(field.GetValue(instance));
    }

    private static async Task<string> WriteCompatDbAsync(IndexCliHarness h)
    {
        var path = Path.Combine(h.SourcesDir, "compat-seed.jsonl");
        await File.WriteAllLinesAsync(path, new[]
        {
            "{\"id\":\"com.compat.armv7@1.0\",\"bundle_id\":\"com.compat.armv7\",\"title\":\"ArmV7\",\"version\":\"1.0\",\"min_os\":\"6.0\",\"device_family\":[\"iPhone\"],\"arch\":[\"armv7\"]}",
            "{\"id\":\"com.compat.arm64@1.0\",\"bundle_id\":\"com.compat.arm64\",\"title\":\"Arm64\",\"version\":\"1.0\",\"min_os\":\"6.0\",\"device_family\":[\"iPhone\"],\"arch\":[\"arm64\"]}",
            "{\"id\":\"com.compat.unkarch@1.0\",\"bundle_id\":\"com.compat.unkarch\",\"title\":\"Unknown Arch\",\"version\":\"1.0\",\"min_os\":\"6.0\",\"device_family\":[\"iPhone\"],\"arch\":[]}",
            "{\"id\":\"com.compat.unkmin@1.0\",\"bundle_id\":\"com.compat.unkmin\",\"title\":\"Unknown MinOs\",\"version\":\"1.0\",\"device_family\":[\"iPhone\"],\"arch\":[\"armv7\"]}",
            "{\"id\":\"com.compat.unkdev@1.0\",\"bundle_id\":\"com.compat.unkdev\",\"title\":\"Unknown Family\",\"version\":\"1.0\",\"min_os\":\"6.0\",\"device_family\":[],\"arch\":[\"armv7\"]}",
            "{\"id\":\"com.compat.ipad@1.0\",\"bundle_id\":\"com.compat.ipad\",\"title\":\"Pad\",\"version\":\"1.0\",\"min_os\":\"6.0\",\"device_family\":[\"iPad\"],\"arch\":[\"armv7\"]}",
            "{\"id\":\"com.compat.universal@1.0\",\"bundle_id\":\"com.compat.universal\",\"title\":\"Universal\",\"version\":\"1.0\",\"min_os\":\"6.0\",\"device_family\":[\"iPhone\",\"iPad\"],\"arch\":[\"armv7\"]}",
        }, Ct);
        var dbPath = Path.Combine(h.DataDir, "compat.db");
        await IndexImporter.ImportJsonAsync(
            path, dbPath, new IndexImportOptions(IndexImportMode.FullReplace), ct: Ct);
        return dbPath;
    }

    private sealed class DelegateHttpHandler(
        Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request, cancellationToken);
    }

    private static string FirstEntryId(IndexCliHarness h)
    {
        var db = new IndexDatabase(h.DbPath);
        var row = db.GetById("com.example.alpha@1.0") ?? throw new InvalidOperationException("seed entry missing");
        return row.Id;
    }

    private static async Task<JsonElement> SearchDataAsync(IndexCliHarness h, params string[] args)
    {
        var res = await h.RunAsync(args);
        Assert.True(res.ExitCode == 0, $"exit {res.ExitCode}: {res.StdOut}{res.StdErr}");
        using var doc = JsonDocument.Parse(res.StdOut);
        return doc.RootElement.GetProperty("data").Clone();
    }

    private sealed class IndexCliHarness : IDisposable
    {
        public string Root { get; } = Path.Combine(
            DesktopE2ETests.ResolveRepoRoot(), "probe", $"_tmp_lim_index_tests_{Guid.NewGuid():N}");
        public string DataDir { get; }
        public string ToolkitDir { get; }
        public string SourcesDir { get; }
        public string OutDir { get; }
        public string DbPath { get; }
        public LimFakeCliRunner Cli { get; } = new();
        public Func<LimIndexDownloadRequest, CancellationToken, Task<LimIndexDownloadResult>>? DownloadHandler { get; set; }
        public HttpMessageHandler? HttpHandler { get; set; }
        public Func<string, string>? ToolkitDirectoryResolver { get; set; }
        public bool OmitToolkitDirectory { get; set; }
        public List<string> Junctions { get; } = new();

        private bool _seamCalled;
        public bool SeamCalled => _seamCalled;

        public IndexCliHarness()
        {
            DataDir = Path.Combine(Root, "data");
            ToolkitDir = Path.Combine(Root, "toolkit");
            SourcesDir = Path.Combine(Root, "sources");
            OutDir = Path.Combine(Root, "out");
            DbPath = Path.Combine(DataDir, "index.db");
            Directory.CreateDirectory(DataDir);
            Directory.CreateDirectory(ToolkitDir);
            Directory.CreateDirectory(SourcesDir);
            Directory.CreateDirectory(OutDir);
        }

        public static async Task<IndexCliHarness> CreateSeededAsync()
        {
            var h = new IndexCliHarness();
            var jsonl = h.WriteSeedJsonl("seed.jsonl");
            await IndexImporter.ImportJsonAsync(
                jsonl, h.DbPath, new IndexImportOptions(IndexImportMode.FullReplace), ct: Ct);
            return h;
        }

        public string WriteSeedJsonl(string fileName)
        {
            var path = Path.Combine(SourcesDir, fileName);
            File.WriteAllLines(path, BuildSeedLines());
            return path;
        }

        public static string[] BuildSeedLines()
        {
            return
            [
                JsonSerializer.Serialize(new
                {
                    id = "com.example.alpha@1.0",
                    bundle_id = "com.example.alpha",
                    title = "Alpha App",
                    version = "1.0",
                    min_os = "6.0",
                    device_family = new[] { "iPhone" },
                    arch = new[] { "armv7" },
                    origin = "appstore",
                    sources = new[] { new { source_id = "s1", url = "https://example.invalid/alpha-1.ipa", size = 1024 } },
                }),
                JsonSerializer.Serialize(new
                {
                    id = "com.example.alpha@2.0",
                    bundle_id = "com.example.alpha",
                    title = "Alpha App",
                    version = "2.0",
                    min_os = "8.0",
                    device_family = new[] { "iPhone", "iPad" },
                    arch = new[] { "arm64", "armv7" },
                    origin = "appstore",
                    sources = new[] { new { source_id = "s2", url = "https://example.invalid/alpha-2.ipa", size = 2048 } },
                }),
                JsonSerializer.Serialize(new
                {
                    id = "com.example.beta@1.0",
                    bundle_id = "com.example.beta",
                    title = "Beta Tool",
                    version = "1.0",
                    min_os = "7.0",
                    device_family = new[] { "iPad" },
                    arch = new[] { "arm64" },
                    origin = "decrypted",
                    sources = new[] { new { source_id = "s3", url = "https://example.invalid/beta-1.ipa", size = 512 } },
                }),
            ];
        }

        public Task<CliRun> RunAsync(params string[] args) => RunCoreAsync(args, TestContext.Current.CancellationToken);

        private async Task<CliRun> RunCoreAsync(string[] args, CancellationToken token)
        {
            var outWriter = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
            var errWriter = new StringWriter(CultureInfo.InvariantCulture) { NewLine = "\n" };
            var prevUi = Thread.CurrentThread.CurrentUICulture;
            var prevDefaultUi = CultureInfo.DefaultThreadCurrentUICulture;
            var prevLimCulture = LimCli.Resources.Strings.Culture;

            var host = new LimHostOptions
            {
                Out = outWriter,
                Err = errWriter,
                Cli = Cli,
                SkipEnvironmentSetup = true,
                DataDirectory = DataDir,
                ToolkitDirectory = OmitToolkitDirectory ? null : ToolkitDir,
                ToolkitDirectoryResolver = ToolkitDirectoryResolver,
                HttpMessageHandler = HttpHandler,
                IndexDownloadRunner = DownloadHandler is null ? null : WrapSeam(DownloadHandler),
            };

            try
            {
                var code = await LimCliApp.RunAsync(args, host, token).ConfigureAwait(false);
                return new CliRun(code, outWriter.ToString(), errWriter.ToString());
            }
            finally
            {
                LimCli.Resources.Strings.Culture = prevLimCulture;
                IdeviceGui.Services.CoreBridgeBootstrap.Initialize();
                IdeviceIndex.IndexCoreTextRegistration.Register();
                Thread.CurrentThread.CurrentUICulture = prevUi;
                CultureInfo.DefaultThreadCurrentUICulture = prevDefaultUi;
            }
        }

        private Func<LimIndexDownloadRequest, CancellationToken, Task<LimIndexDownloadResult>> WrapSeam(
            Func<LimIndexDownloadRequest, CancellationToken, Task<LimIndexDownloadResult>> inner)
            => (req, token) =>
            {
                _seamCalled = true;
                return inner(req, token);
            };

        public void Dispose()
        {
            try
            {
                SqliteConnection.ClearAllPools();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                foreach (var junction in Junctions)
                {
                    try
                    {
                        if (IdeviceShared.PathBoundary.IsReparsePoint(junction))
                            Directory.Delete(junction);
                    }
                    catch
                    {
                        // best-effort junction removal before deleting root
                    }
                }
                if (Directory.Exists(Root))
                    Directory.Delete(Root, recursive: true);
            }
            catch
            {
                // best-effort cleanup
            }
        }
    }
}


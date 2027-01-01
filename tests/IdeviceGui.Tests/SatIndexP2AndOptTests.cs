using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using IdeviceIndex;
using IdeviceShared;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class SatIndexP2AndOptTests
{
    // ── Deterministic P2 + R18.4-2 + OPT Unit Tests ──────────────────────────

    [Fact]
    public void R18_4_DisposedFields_UseIntNotBool()
    {
        foreach (var type in new[] { typeof(Aria2Daemon), typeof(DownloadEngine), typeof(WebDownloadPipeServer) })
        {
            var field = type.GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(field);
            Assert.Equal(typeof(int), field!.FieldType);
        }

        var daemonField = typeof(DownloadEngine).GetField("_daemon", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(daemonField);
        Assert.Contains(
            typeof(System.Runtime.CompilerServices.IsVolatile),
            daemonField!.GetRequiredCustomModifiers());
    }

    [Fact]
    public void Aria2Daemon_ResolveRpcConfDirectory_AlwaysUnderProgramDataTmp()
    {
        using var ws = new TestWorkspace("aria2-conf-dir");
        var progDir = ws.Full("app");
        var expected = Path.Combine(progDir, "data", "tmp");
        Assert.Equal(expected, Aria2Daemon.ResolveRpcConfDirectory(progDir));

        // Legacy helper still works for existing unit test contract.
        var customDir = ws.Full("user-downloads");
        Assert.Equal(
            Path.Combine(customDir, ".aria2", "tmp"),
            Aria2Daemon.ResolveRpcTmpDirectory(Path.Combine(customDir, ".aria2", "aria2.session"), progDir));
    }

    [Fact]
    public void IndexImporter_ReplaceDatabaseFile_RemovesStaleWalAndShm()
    {
        using var ws = new TestWorkspace("importer-replace-wal");
        var target = ws.Full("index.db");
        var tmp = ws.Full("index.db.tmp");
        File.WriteAllBytes(target, [1, 2, 3]);
        File.WriteAllBytes(target + "-wal", [4, 5, 6]);
        File.WriteAllBytes(target + "-shm", [7, 8, 9]);
        File.WriteAllBytes(tmp, [10, 11, 12, 13]);

        IndexImporter.ReplaceDatabaseFile(tmp, target);

        Assert.True(File.Exists(target));
        Assert.Equal([10, 11, 12, 13], File.ReadAllBytes(target));
        Assert.False(File.Exists(tmp));
        Assert.False(File.Exists(target + "-wal"));
        Assert.False(File.Exists(target + "-shm"));
    }

    [Fact]
    public void IndexImporter_ReadJsonlLinesBounded_BlocksGzipBombAndLongLine()
    {
        // 1. GZip bomb guard (total decompressed bytes limit)
        using var gzStream = new MemoryStream();
        using (var gzip = new GZipStream(gzStream, CompressionLevel.Fastest, leaveOpen: true))
        {
            var payload = Encoding.UTF8.GetBytes("{\"id\":\"1\"}\n" + new string('a', 4096) + "\n");
            gzip.Write(payload);
        }
        gzStream.Position = 0;

        Assert.Throws<InvalidDataException>(() =>
        {
            foreach (var _ in IndexImporter.ReadJsonlLinesBounded(gzStream, isGzip: true, maxDecompressedBytes: 512, maxLineChars: 10_000))
            {
            }
        });

        // 2. Single-line max length guard (no newline)
        using var longLineStream = new MemoryStream(Encoding.UTF8.GetBytes(new string('x', 500)));
        Assert.Throws<InvalidDataException>(() =>
        {
            foreach (var _ in IndexImporter.ReadJsonlLinesBounded(longLineStream, isGzip: false, maxDecompressedBytes: 10_000, maxLineChars: 128))
            {
            }
        });

        // 3. Normal CRLF / LF / EOF without newline works
        using var normalStream = new MemoryStream(Encoding.UTF8.GetBytes("line1\r\nline2\nline3"));
        var lines = IndexImporter.ReadJsonlLinesBounded(normalStream, isGzip: false, maxDecompressedBytes: 1024, maxLineChars: 64).ToList();
        Assert.Equal(["line1", "line2", "line3"], lines);
    }

    [Fact]
    public void IndexDatabase_ResetsSourcesSha256Cache_WhenDbFileChanges()
    {
        using var ws = new TestWorkspace("db-sha256-reset");
        var dbPath = ws.Full("index.db");
        CreateMinimalDb(dbPath, withSha256Column: false);

        var db = new IndexDatabase(dbPath);
        var s1 = db.GetSources("e1");
        Assert.Single(s1);
        Assert.Null(s1[0].Sha256);

        // Replace DB file with one that HAS sources.sha256 and ensure timestamp advances
        SqliteConnection.ClearAllPools();
        var nextDb = ws.Full("index_next.db");
        CreateMinimalDb(nextDb, withSha256Column: true, sha256Value: new string('a', 64));
        File.SetLastWriteTimeUtc(nextDb, DateTime.UtcNow.AddSeconds(5));
        IndexImporter.ReplaceDatabaseFile(nextDb, dbPath);

        var s2 = db.GetSources("e1");
        Assert.Single(s2);
        Assert.Equal(new string('a', 64), s2[0].Sha256);
    }

    [Fact]
    public void DownloadPathPolicy_VerifyPartFile_HonorsCancellationAndReparseFailsClosed()
    {
        using var ws = new TestWorkspace("policy-ct");
        var file = ws.AddFile("sample.ipa.part", 1024, fill: 0x50);
        // Write ZIP magic
        var bytes = File.ReadAllBytes(file);
        bytes[0] = 0x50; bytes[1] = 0x4B; bytes[2] = 0x03; bytes[3] = 0x04;
        File.WriteAllBytes(file, bytes);

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() =>
            DownloadPathPolicy.VerifyPartFileWithCancellation(file, 0, new string('0', 64), cts.Token));

        // Invalid path with illegal characters / NUL fails closed inside TryFindReparsePoint
        Assert.True(DownloadPathPolicy.TryFindReparsePoint("invalid\0path", out var offending));
        Assert.NotEmpty(offending);
    }

    [Fact]
    public void DownloadQueueStore_ToggleSuspendResume_PreservesPausedWithActiveGid()
    {
        var store = new DownloadQueueStore();
        var r1 = new IndexRow { Id = "e1", BundleId = "com.a", Title = "A" };
        var r2 = new IndexRow { Id = "e2", BundleId = "com.b", Title = "B" };
        var (j1, _) = store.Enqueue(r1);
        var (j2, _) = store.Enqueue(r2);
        store.HasActiveGid = id => id == "e1";

        Assert.True(store.ToggleSuspend());
        Assert.Equal(DownloadJobStatus.Paused, j1.Status);
        Assert.Equal(DownloadJobStatus.Paused, j2.Status);

        Assert.False(store.ToggleSuspend());
        // e1 has an active GID so stays Paused until engine UnpauseAsync completes.
        Assert.Equal(DownloadJobStatus.Paused, j1.Status);
        // e2 has no active GID so transitions back to Pending immediately.
        Assert.Equal(DownloadJobStatus.Pending, j2.Status);
    }

    [Fact]
    public void IndexMemorySnapshot_SparseTitleSort_UsesAlphabetBucketsOrder()
    {
        using var ws = new TestWorkspace("sparse-title-buckets");
        var dbPath = ws.Full("index.db");
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var init = conn.CreateCommand();
            init.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                INSERT INTO meta VALUES ('schema_version', '1');
                CREATE TABLE entries (
                    id TEXT PRIMARY KEY, bundle_id TEXT NOT NULL, bundle_lower TEXT NOT NULL,
                    title TEXT NOT NULL, version TEXT NOT NULL, min_os TEXT NOT NULL,
                    min_os_num INTEGER NOT NULL, size INTEGER NOT NULL, size_exact INTEGER NOT NULL,
                    device_mask INTEGER NOT NULL, icon TEXT NOT NULL, category TEXT NOT NULL,
                    subgenre TEXT NOT NULL, developer TEXT NOT NULL
                );
                CREATE TABLE descriptions (entry_id TEXT NOT NULL, lang TEXT NOT NULL, text TEXT NOT NULL);
                CREATE TABLE sources (id INTEGER PRIMARY KEY, entry_id TEXT NOT NULL, source_id TEXT NOT NULL, url TEXT NOT NULL, page TEXT NOT NULL, size INTEGER NOT NULL);
                """;
            init.ExecuteNonQuery();

            using var tx = conn.BeginTransaction();
            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO entries VALUES ($id,$b,$bl,$t,'1.0','5.0',50000,100,1,2,'','Games','Action','Dev')";
            var pId = ins.Parameters.Add("$id", SqliteType.Text);
            var pB = ins.Parameters.Add("$b", SqliteType.Text);
            var pBl = ins.Parameters.Add("$bl", SqliteType.Text);
            var pT = ins.Parameters.Add("$t", SqliteType.Text);

            // Seed > 2048 entries so inverted index activates, with 3 sparse hits matching "kwmatch":
            // '#' bucket ("9 kwmatch"), 'A' bucket ("alpha kwmatch"), CJK 'Z' bucket ("中 kwmatch" -> Pinyin 'Z').
            for (var i = 0; i < 2100; i++)
            {
                pId.Value = $"f{i}";
                pB.Value = $"com.filler.{i}";
                pBl.Value = $"com.filler.{i}";
                pT.Value = $"Filler {i}";
                ins.ExecuteNonQuery();
            }
            var targets = new (string Id, string Title)[]
            {
                ("t_cjk", "中 kwmatch"),
                ("t_num", "9 kwmatch"),
                ("t_alpha", "alpha kwmatch"),
            };
            foreach (var (id, title) in targets)
            {
                pId.Value = id;
                pB.Value = $"com.target.{id}";
                pBl.Value = $"com.target.{id}";
                pT.Value = title;
                ins.ExecuteNonQuery();
            }
            tx.Commit();
        }

        var db = new IndexDatabase(dbPath);
        var asc = db.QueryFullSnapshotWithCancellation(
            new IndexQuery("kwmatch", 0, 0, IndexSort.Title, Descending: false),
            IndexBundleDisplayMode.Off,
            CancellationToken.None);
        Assert.Equal(3, asc.Rows.Count);
        var expectedAsc = asc.Rows
            .OrderBy(r => AlphabetBuckets.ClassifyIndex(r.BaseTitle))
            .ThenBy(r => r.BaseTitle, Comparer<string>.Create(AlphabetBuckets.CompareWithinBucket))
            .Select(r => r.Id)
            .ToArray();
        Assert.Equal(expectedAsc, asc.Rows.Select(r => r.Id).ToArray());

        var desc = db.QueryFullSnapshotWithCancellation(
            new IndexQuery("kwmatch", 0, 0, IndexSort.Title, Descending: true),
            IndexBundleDisplayMode.Off,
            CancellationToken.None);
        Assert.Equal(expectedAsc.Reverse().ToArray(), desc.Rows.Select(r => r.Id).ToArray());
    }

    [Fact]
    public void IosVersionCatalog_SpanParsing_MatchesEdgeCases()
    {
        Assert.True(IosVersionCatalog.TryParseVersionNum("6.1.6", out var v616));
        Assert.Equal(60106, v616);
        Assert.True(IosVersionCatalog.TryParseVersionNum(" 10.3.4 ", out var v1034));
        Assert.Equal(100304, v1034);
        Assert.True(IosVersionCatalog.TryParseVersionNum("4", out var v4));
        Assert.Equal(40000, v4);
        Assert.False(IosVersionCatalog.TryParseVersionNum("0.0.0", out _));
        Assert.False(IosVersionCatalog.TryParseVersionNum("4..1", out _));
        Assert.False(IosVersionCatalog.TryParseVersionNum("4.100.0", out _));
        Assert.False(IosVersionCatalog.TryParseVersionNum("1.2.3.4", out _));
        Assert.False(IosVersionCatalog.TryParseVersionNum("4.1a", out _));
        Assert.False(IosVersionCatalog.TryParseVersionNum("", out _));

        Assert.True(IosVersionCatalog.TryParseAppVersionNum("0.0", out var av0));
        Assert.Equal(0L, av0);
        Assert.True(IosVersionCatalog.TryParseAppVersionNum("1.9", out var av19));
        Assert.True(IosVersionCatalog.TryParseAppVersionNum("1.10", out var av110));
        Assert.True(av110 > av19);
        Assert.True(IosVersionCatalog.TryParseAppVersionNum("65535.1.2.3", out _));
        Assert.False(IosVersionCatalog.TryParseAppVersionNum("65536.0", out _));
        Assert.False(IosVersionCatalog.TryParseAppVersionNum("1.2.3.4.5", out _));
    }

    [Fact]
    public void BulkObservableCollection_InsertRangeAndRemoveRange_FireSingleEvent()
    {
        var col = new BulkObservableCollection<int>([1, 2, 10]);
        var events = 0;
        col.CollectionChanged += (_, _) => events++;

        col.InsertRange(2, [3, 4, 5, 6]);
        Assert.Equal(1, events);
        Assert.Equal([1, 2, 3, 4, 5, 6, 10], col.ToArray());

        events = 0;
        col.RemoveRange(2, 4);
        Assert.Equal(1, events);
        Assert.Equal([1, 2, 10], col.ToArray());
    }

    [Fact]
    public void IndexerSettings_BatchSaveAndStartupSnapshot_CoalesceIo_AndD31AlwaysReadsFresh()
    {
        using var ws = new TestWorkspace("settings-io-coalesce");
        var settingsPath = Path.Combine(ws.Root, "indexer.json");

        var draft = new IndexSettingsDraft { DisplayLimit = 123 };
        using var scope = IndexerSettings.BeginIoCountScopeForTests(out var ioCounts);
        draft.Save(settingsPath, ws.Root);
        var saveReads = Interlocked.Read(ref ioCounts[0]);
        var saveWrites = Interlocked.Read(ref ioCounts[1]);
        Assert.Equal(1, saveReads);
        Assert.Equal(1, saveWrites);

        Interlocked.Exchange(ref ioCounts[0], 0);
        var startup = IndexerSettings.LoadStartupSnapshot(settingsPath, ws.Root);
        var startupReads = Interlocked.Read(ref ioCounts[0]);
        Assert.Equal(0, startupReads); // warm cache hit from Save
        Assert.Equal(123, startup.DisplayLimit);

        // D31: LoadAllowOutsideProgramDirWrite MUST hit disk fresh (never cache).
        Interlocked.Exchange(ref ioCounts[0], 0);
        var allow = IndexerSettings.LoadAllowOutsideProgramDirWrite(settingsPath);
        Assert.False(allow);
        Assert.Equal(1, Interlocked.Read(ref ioCounts[0]));
    }

    [Fact]
    public async Task DownloadEngine_PumpWakeIsCappedAtOne_AndDoesNotReadIndexerJsonWhenShutDown()
    {
        using var ws = new TestWorkspace("engine-pump-cap");
        var settingsPath = Path.Combine(ws.Root, "indexer.json");
        var engine = new DownloadEngine(_ => [], programDir: ws.Root, settingsPath: settingsPath);

        var pumpWake = (SemaphoreSlim)typeof(DownloadEngine)
            .GetField("_pumpWake", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(engine)!;
        Assert.Throws<SemaphoreFullException>(() => pumpWake.Release(2));

        await engine.ShutdownAsync(keepPartFiles: true);
        using var scope = IndexerSettings.BeginIoCountScopeForTests(out var ioCounts);
        await engine.DisposeAsync();
        Assert.Equal(0, Interlocked.Read(ref ioCounts[0]));
    }

    [Fact]
    public void WebDownloadPipeServer_HasConcurrencyCap()
    {
        Assert.True(WebDownloadPipeServer.MaxConcurrentClients >= 1 && WebDownloadPipeServer.MaxConcurrentClients <= 32);
    }

    private static void CreateMinimalDb(string path, bool withSha256Column, string? sha256Value = null)
    {
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = withSha256Column
            ? """
              CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
              INSERT INTO meta VALUES ('schema_version', '1');
              CREATE TABLE entries (id TEXT PRIMARY KEY, size_exact INTEGER NOT NULL DEFAULT 1);
              INSERT INTO entries VALUES ('e1', 1);
              CREATE TABLE sources (id INTEGER PRIMARY KEY, entry_id TEXT NOT NULL, source_id TEXT NOT NULL, url TEXT NOT NULL, page TEXT NOT NULL, size INTEGER NOT NULL, sha256 TEXT);
              """
            : """
              CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
              INSERT INTO meta VALUES ('schema_version', '1');
              CREATE TABLE entries (id TEXT PRIMARY KEY, size_exact INTEGER NOT NULL DEFAULT 1);
              INSERT INTO entries VALUES ('e1', 1);
              CREATE TABLE sources (id INTEGER PRIMARY KEY, entry_id TEXT NOT NULL, source_id TEXT NOT NULL, url TEXT NOT NULL, page TEXT NOT NULL, size INTEGER NOT NULL);
              """;
        cmd.ExecuteNonQuery();

        using var ins = conn.CreateCommand();
        if (withSha256Column)
        {
            ins.CommandText = "INSERT INTO sources (entry_id, source_id, url, page, size, sha256) VALUES ('e1', 's1', 'https://example.com/a.ipa', '', 100, $sha)";
            ins.Parameters.AddWithValue("$sha", (object?)sha256Value ?? DBNull.Value);
        }
        else
        {
            ins.CommandText = "INSERT INTO sources (entry_id, source_id, url, page, size) VALUES ('e1', 's1', 'https://example.com/a.ipa', '', 100)";
        }
        ins.ExecuteNonQuery();
    }
}

[Trait("Category", "Integration")]
public sealed class SatIndexBenchmarksTests
{
    // ── AFTER Benchmark Suite ─────────────────────────────────────────────────

    [Fact]
    public async Task CaptureBenchmarks()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"=== BENCHMARK RUN {DateTime.UtcNow:O} ===");

        // 1. IosVersionCatalog parsing (300k iterations)
        var versionSamples = new[] { "1.0", "2.1.3", "6.1.6", "10.3.4", "1.10.25", "14.2.1.0", "bad", "99.99.99" };
        for (var i = 0; i < 1000; i++)
        {
            IosVersionCatalog.TryParseVersionNum(versionSamples[i & 7], out _);
            IosVersionCatalog.TryParseAppVersionNum(versionSamples[i & 7], out _);
        }
        var allocBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        long verSink = 0;
        for (var i = 0; i < 300_000; i++)
        {
            if (IosVersionCatalog.TryParseVersionNum(versionSamples[i & 7], out var v)) verSink += v;
            if (IosVersionCatalog.TryParseAppVersionNum(versionSamples[i & 7], out var av)) verSink += av;
        }
        sw.Stop();
        var allocAfter = GC.GetAllocatedBytesForCurrentThread();
        sb.AppendLine($"[OPT-12] IosVersionCatalog 300k x2: {sw.Elapsed.TotalMilliseconds:F2} ms, alloc={allocAfter - allocBefore:N0} B (sink={verSink})");

        // 2. IndexMemorySnapshot.Load (100k rows)
        using var ws = new TestWorkspace("sat-index-bench");
        var dbPath = CreateBulkDb(ws.Root, 100_000);
        var db = new IndexDatabase(dbPath);
        _ = db.GetMeta("schema_version");

        allocBefore = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        var snap = IndexMemorySnapshot.Load(db, new IndexFileStamp(1, 1, 0, 0), CancellationToken.None);
        sw.Stop();
        allocAfter = GC.GetAllocatedBytesForCurrentThread();
        sb.AppendLine($"[OPT-12] IndexMemorySnapshot.Load 100k: {sw.Elapsed.TotalMilliseconds:F2} ms, alloc={allocAfter - allocBefore:N0} B (entries={snap.EntryCount})");

        // 3. IndexDatabase.Search (100k db, limit 50000)
        var q = new IndexQuery("", 0, 0, IndexSort.Title, false);
        allocBefore = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        var searchRows = db.Search(q, limit: 50_000, offset: 0, includeSourceCount: false, skipSqlOrder: true);
        sw.Stop();
        allocAfter = GC.GetAllocatedBytesForCurrentThread();
        sb.AppendLine($"[OPT-12] IndexDatabase.Search 50k: {sw.Elapsed.TotalMilliseconds:F2} ms, alloc={allocAfter - allocBefore:N0} B (rows={searchRows.Count})");

        // 4. IndexSettingsDraft Load + Save I/O count
        var settingsPath = Path.Combine(ws.Root, "indexer.json");
        var draft = new IndexSettingsDraft();
        draft.Save(settingsPath, ws.Root);
        using var scope = IndexerSettings.BeginIoCountScopeForTests(out var ioCounts);
        var loadSw = Stopwatch.StartNew();
        for (var i = 0; i < 20; i++)
            _ = IndexSettingsDraft.Load(settingsPath, ws.Root);
        loadSw.Stop();
        var loadReads = Interlocked.Read(ref ioCounts[0]);
        Interlocked.Exchange(ref ioCounts[0], 0);
        Interlocked.Exchange(ref ioCounts[1], 0);
        var saveSw = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
        {
            draft.DisplayLimit = i * 100;
            draft.Save(settingsPath, ws.Root);
        }
        saveSw.Stop();
        var saveReads = Interlocked.Read(ref ioCounts[0]);
        var saveWrites = Interlocked.Read(ref ioCounts[1]);
        sb.AppendLine($"[OPT-13/P3-增-10] IndexSettingsDraft Load x20: {loadSw.Elapsed.TotalMilliseconds:F2} ms (reads={loadReads}); Save x10: {saveSw.Elapsed.TotalMilliseconds:F2} ms (reads={saveReads}, writes={saveWrites})");

        // 5. ClearMultiSelection O(selected) simulation (300k rows, 5 selected)
        var rows300k = new List<IndexRow>(300_000);
        for (var i = 0; i < 300_000; i++)
            rows300k.Add(new IndexRow { Id = $"id-{i}", BundleId = $"com.app.{i}", Title = $"App {i}" });
        var selectedRows = new HashSet<IndexRow>(ReferenceEqualityComparer.Instance);
        for (var i = 0; i < 5; i++)
        {
            rows300k[i * 50_000].IsMultiSelected = true;
            selectedRows.Add(rows300k[i * 50_000]);
        }
        allocBefore = GC.GetAllocatedBytesForCurrentThread();
        sw.Restart();
        foreach (var r in selectedRows) r.IsMultiSelected = false;
        selectedRows.Clear();
        sw.Stop();
        allocAfter = GC.GetAllocatedBytesForCurrentThread();
        sb.AppendLine($"[OPT-13] ClearMultiSelection O(selected=5/300k): {sw.Elapsed.TotalMilliseconds:F4} ms, alloc={allocAfter - allocBefore:N0} B");

        // 6. Group expand/collapse batched (100k rows, 50 members) + O(BucketCount) jump shift
        var bulkCol = new BulkObservableCollection<IndexRow>(rows300k.Take(100_000).ToList());
        var members = Enumerable.Range(0, 50).Select(i => new IndexRow { Id = $"m-{i}", BundleId = "com.grp", Title = $"M {i}", IsGroupMember = true, GroupKey = "com.grp" }).ToList();
        var events = 0;
        bulkCol.CollectionChanged += (_, _) => events++;
        var firstIdx = new int[AlphabetBuckets.BucketCount];
        sw.Restart();
        bulkCol.InsertRange(10, members);
        for (var i = 0; i < firstIdx.Length; i++) if (firstIdx[i] > 9) firstIdx[i] += members.Count;
        var expEvents = events;
        var expMs = sw.Elapsed.TotalMilliseconds;
        events = 0;
        sw.Restart();
        bulkCol.RemoveRange(10, members.Count);
        for (var i = 0; i < firstIdx.Length; i++) if (firstIdx[i] > 9) firstIdx[i] -= members.Count;
        var colEvents = events;
        var colMs = sw.Elapsed.TotalMilliseconds;
        sb.AppendLine($"[OPT-13] GroupExpand(50) batched: {expMs:F2} ms (events={expEvents}); Collapse(50): {colMs:F2} ms (events={colEvents})");

        // 7. DownloadEngine idle RPC polling while paused (8 jobs, 1s)
        using var mockServer = new MockAria2RpcServer();
        var engine = new DownloadEngine(_ => [], programDir: ws.Root, settingsPath: settingsPath);
        await engine.SetSuspendedAsync(true);
        var rpcClient = new Aria2RpcClient(mockServer.Port, "secret");
        var activeJobs = Enumerable.Range(0, 8).Select(i => new DownloadEngine.ActiveJob($"e{i}", $"b{i}", $"t{i}", "1.0", "", 1, CancellationToken.None)).ToList();
        using var pollCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1000));
        var monitorTasks = activeJobs.Select((j, i) => Task.Run(async () =>
        {
            try
            {
                await engine.MonitorDownloadGidAsync(rpcClient, j, $"gid{i}", ws.Root, DownloadSettings.CreateDefault(ws.Root), null, pollCts.Token);
            }
            catch (OperationCanceledException) { }
        })).ToArray();
        await Task.WhenAll(monitorTasks);
        await engine.DisposeAsync();
        sb.AppendLine($"[OPT-13] DownloadEngine paused 8 jobs / 1s RPC calls: total={mockServer.TotalCalls} (tellActive={mockServer.TellActiveCalls}, tellStatus={mockServer.TellStatusCalls})");

        File.WriteAllText(ws.Full("bench_after.txt"), sb.ToString());
        Assert.True(snap.EntryCount == 100_000);
    }

    private static string CreateBulkDb(string root, int count)
    {
        var path = Path.Combine(root, "bench.db");
        using var conn = new SqliteConnection($"Data Source={path};Pooling=False");
        conn.Open();
        using (var init = conn.CreateCommand())
        {
            init.CommandText = """
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                INSERT INTO meta VALUES ('schema_version', '1');
                CREATE TABLE entries (
                    id TEXT PRIMARY KEY, bundle_id TEXT NOT NULL, bundle_lower TEXT NOT NULL,
                    title TEXT NOT NULL, version TEXT NOT NULL, min_os TEXT NOT NULL,
                    min_os_num INTEGER NOT NULL, size INTEGER NOT NULL, size_exact INTEGER NOT NULL,
                    device_mask INTEGER NOT NULL, icon TEXT NOT NULL, category TEXT NOT NULL,
                    subgenre TEXT NOT NULL, developer TEXT NOT NULL
                );
                CREATE TABLE descriptions (entry_id TEXT NOT NULL, lang TEXT NOT NULL, text TEXT NOT NULL);
                CREATE TABLE sources (id INTEGER PRIMARY KEY, entry_id TEXT NOT NULL, source_id TEXT NOT NULL, url TEXT NOT NULL, page TEXT NOT NULL, size INTEGER NOT NULL);
                """;
            init.ExecuteNonQuery();
        }
        using var tx = conn.BeginTransaction();
        using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT INTO entries VALUES ($id,$b,$bl,$t,$v,$m,$mn,$s,1,$dm,'','Games','Action','Dev')";
        var pId = ins.Parameters.Add("$id", SqliteType.Text);
        var pB = ins.Parameters.Add("$b", SqliteType.Text);
        var pBl = ins.Parameters.Add("$bl", SqliteType.Text);
        var pT = ins.Parameters.Add("$t", SqliteType.Text);
        var pV = ins.Parameters.Add("$v", SqliteType.Text);
        var pM = ins.Parameters.Add("$m", SqliteType.Text);
        var pMn = ins.Parameters.Add("$mn", SqliteType.Integer);
        var pS = ins.Parameters.Add("$s", SqliteType.Integer);
        var pDm = ins.Parameters.Add("$dm", SqliteType.Integer);
        for (var i = 0; i < count; i++)
        {
            var bid = $"com.bench.app{i % 30000}";
            pId.Value = $"e{i}";
            pB.Value = bid;
            pBl.Value = bid;
            pT.Value = $"App {(char)('A' + (i % 26))} {i}";
            pV.Value = $"{1 + (i % 5)}.{i % 12}.{i % 4}";
            pM.Value = $"{4 + (i % 7)}.{i % 4}";
            pMn.Value = (4 + (i % 7)) * 10000 + (i % 4) * 100;
            pS.Value = 1_000_000L + (i * 17L);
            pDm.Value = (i % 3 == 0) ? 6 : 2;
            ins.ExecuteNonQuery();
        }
        tx.Commit();
        return path;
    }

    private sealed class MockAria2RpcServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _loop;
        public int Port { get; }
        public int TotalCalls;
        public int TellActiveCalls;
        public int TellStatusCalls;

        public MockAria2RpcServer()
        {
            using (var tcp = new TcpListener(IPAddress.Loopback, 0))
            {
                tcp.Start();
                Port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            }
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var ctx = await _listener.GetContextAsync();
                    using var sr = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var body = await sr.ReadToEndAsync();
                    Interlocked.Increment(ref TotalCalls);
                    string respJson;
                    if (body.Contains("aria2.tellActive", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref TellActiveCalls);
                        respJson = "{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"result\":[]}";
                    }
                    else if (body.Contains("aria2.tellStatus", StringComparison.Ordinal))
                    {
                        Interlocked.Increment(ref TellStatusCalls);
                        respJson = "{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"result\":{\"gid\":\"gid0\",\"status\":\"paused\",\"totalLength\":\"1000\",\"completedLength\":\"100\",\"downloadSpeed\":\"0\"}}";
                    }
                    else
                    {
                        respJson = "{\"id\":\"1\",\"jsonrpc\":\"2.0\",\"result\":\"OK\"}";
                    }
                    var bytes = Encoding.UTF8.GetBytes(respJson);
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = bytes.Length;
                    await ctx.Response.OutputStream.WriteAsync(bytes);
                    ctx.Response.Close();
                }
                catch
                {
                    if (_cts.IsCancellationRequested) break;
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            try { _loop.Wait(500); } catch { }
            _cts.Dispose();
        }
    }
}

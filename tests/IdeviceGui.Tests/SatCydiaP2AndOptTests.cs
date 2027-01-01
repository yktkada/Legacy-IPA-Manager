using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Export;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Orchestration;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.ViewModels;
using IdeviceGui.Tests.CyDownloadTests;
using IdeviceShared;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class SatCydiaP2AndOptTests
{
    private readonly ITestOutputHelper _output;

    public SatCydiaP2AndOptTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private static PackageRow MakePkg(
        string id,
        string version,
        string? depends = null,
        string? provides = null,
        string repo = "bigboss",
        string arch = "iphoneos-arm")
        => new(
            Id: 0,
            PackageId: id,
            Name: id,
            Version: version,
            Architecture: arch,
            Section: "Tweaks",
            Maintainer: null,
            Author: null,
            Website: null,
            Depiction: null,
            Description: null,
            Depends: depends,
            PreDepends: null,
            Provides: provides,
            Tags: null,
            Filename: $"debs/{id}_{version}.deb",
            Size: 1024,
            InstalledSize: null,
            Md5: null,
            Sha256: null,
            Repo: repo);

    private static ControlStanza MakeStanza(
        string id,
        string version,
        string arch = "iphoneos-arm",
        string? provides = null,
        string? depends = null)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Package"] = id,
            ["Name"] = id,
            ["Version"] = version,
            ["Architecture"] = arch,
            ["Section"] = "Tweaks",
            ["Filename"] = $"debs/{id}_{version}.deb",
            ["Size"] = "1024",
        };
        if (provides is not null) dict["Provides"] = provides;
        if (depends is not null) dict["Depends"] = depends;
        return new ControlStanza(dict);
    }

    [Fact]
    public void Bench_Opt14_SqliteIndexes_PlanAndTiming()
    {
        using var ws = new CyTestWorkspace("opt14-sql");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);

        var bigboss = new RepoDescriptor { Name = "bigboss", BaseUrl = "http://bb.invalid", Layout = RepoLayout.Flat, Priority = 10 };
        var saurik = new RepoDescriptor { Name = "saurik", BaseUrl = "http://sk.invalid", Layout = RepoLayout.Flat, Priority = 5 };

        var bbStanzas = Enumerable.Range(0, 6000)
            .Select(i => MakeStanza($"com.bb.pkg{i:D5}", "1.0", provides: i % 2 == 0 ? $"virt-bb-{i}" : null))
            .ToList();
        var skStanzas = Enumerable.Range(0, 2000)
            .Select(i => MakeStanza($"com.sk.pkg{i:D5}", "1.0", provides: i % 2 == 0 ? $"virt-sk-{i}" : null))
            .ToList();

        repo.Import(bigboss, bbStanzas, "iphoneos-arm", DateTimeOffset.UtcNow);
        repo.Import(saurik, skStanzas, "iphoneos-arm", DateTimeOffset.UtcNow);

        var plan1 = ExplainPlan(db, "SELECT id, package_id, version FROM packages WHERE repo = 'bigboss' AND architecture = 'iphoneos-arm';");
        var plan2 = ExplainPlan(db, "SELECT id, package_id, version, architecture FROM packages WHERE repo = 'bigboss' AND LOWER(architecture) = LOWER('iphoneos-arm');");
        var plan3 = ExplainPlan(db, "DELETE FROM provides WHERE package_row IN (SELECT id FROM packages WHERE repo = 'bigboss' AND LOWER(architecture) = LOWER('iphoneos-arm'));");
        var plan4 = ExplainPlan(db, "DELETE FROM provides WHERE package_row = 123;");

        var indexes = db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND sql IS NOT NULL ORDER BY name;";
            using var r = cmd.ExecuteReader();
            var list = new List<string>();
            while (r.Read()) list.Add(r.GetString(0));
            return list;
        });

        // Re-import subset (triggers DeleteMissing + RebuildProvides)
        var bbSubset = bbStanzas.Take(4000).ToList();
        var swImport = Stopwatch.StartNew();
        repo.Import(bigboss, bbSubset, "iphoneos-arm", DateTimeOffset.UtcNow);
        swImport.Stop();

        // Delete remaining repo (triggers DELETE FROM packages + FK cascade on provides)
        var swDelete = Stopwatch.StartNew();
        repo.DeleteRepo("bigboss");
        swDelete.Stop();

        var report =
            $"INDEXES={string.Join(",", indexes)}\n" +
            $"PLAN_DEL_MISSING={plan1}\n" +
            $"PLAN_REBUILD_SEL={plan2}\n" +
            $"PLAN_REBUILD_DEL={plan3}\n" +
            $"PLAN_FK_CASCADE={plan4}\n" +
            $"REIMPORT_MS={swImport.Elapsed.TotalMilliseconds:F2}\n" +
            $"DELETE_REPO_MS={swDelete.Elapsed.TotalMilliseconds:F2}";
        _output.WriteLine(report);

        Assert.NotEmpty(indexes);
        Assert.Contains("INDEX", plan1, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("INDEX", plan4, StringComparison.OrdinalIgnoreCase);
        var remainingBigboss = db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM packages WHERE repo = 'bigboss';";
            return Convert.ToInt32(cmd.ExecuteScalar());
        });
        Assert.Equal(0, remainingBigboss);
    }

    [Fact]
    public void Bench_Opt14_DependencyResolver_FindCache()
    {
        using var ws = new CyTestWorkspace("opt14-resolve");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        var rd = new RepoDescriptor { Name = "r", BaseUrl = "http://r.invalid", Layout = RepoLayout.Flat, Priority = 1 };

        // Build backtracking graph with shared diamond deps so repeated Find(name) happens heavily
        var stanzas = new List<ControlStanza>
        {
            MakeStanza("leaf", "1.0"),
            MakeStanza("m1", "2.0", depends: "leaf, fail-2"),
            MakeStanza("m1", "1.0", depends: "leaf"),
            MakeStanza("m2", "2.0", depends: "leaf, m1"),
            MakeStanza("m2", "1.0", depends: "leaf"),
            MakeStanza("m3", "2.0", depends: "leaf, m2"),
            MakeStanza("m3", "1.0", depends: "leaf"),
            MakeStanza("fail-2", "1.0", depends: "missing-pkg (>= 9.0)"),
        };

        // Branching layer where high versions fail at the end after exploring diamonds
        for (var i = 0; i < 6; i++)
        {
            var prev = i == 0 ? "m3" : $"b{i - 1}";
            stanzas.Add(MakeStanza($"b{i}", "3.0", depends: $"{prev}, m1, m2, missing-branch-{i}"));
            stanzas.Add(MakeStanza($"b{i}", "2.0", depends: $"{prev}, m1, m2, missing-branch-{i}"));
            stanzas.Add(MakeStanza($"b{i}", "1.0", depends: $"{prev}, m1, m2"));
        }
        stanzas.Add(MakeStanza("root", "1.0", depends: "b5"));
        // Pad DB to realistic size
        for (var i = 0; i < 2000; i++)
            stanzas.Add(MakeStanza($"filler.{i:D4}", "1.0", provides: i % 5 == 0 ? $"virt-{i}" : null));

        repo.Import(rd, stanzas, "iphoneos-arm", DateTimeOffset.UtcNow);

        var counting = new CountingSource(new DatabasePackageSource(repo, ["iphoneos-arm"]));
        var resolver = new DependencyResolver(counting, new BasePackageProvider(TargetProfile.IPhone4S613, installed: null, usePreset: false));

        var sw = Stopwatch.StartNew();
        var res = resolver.Resolve(["root"], new ResolveOptions { MaxNodes = 2000, MaxCandidatesPerName = 10 });
        sw.Stop();

        var report =
            $"SUCCESS={res.Success}\n" +
            $"NODES={res.NodesVisited}\n" +
            $"FIND_CALLS={counting.FindCalls}\n" +
            $"UNIQUE_NAMES={counting.UniqueNames}\n" +
            $"RESOLVE_MS={sw.Elapsed.TotalMilliseconds:F2}";
        _output.WriteLine(report);
        Assert.True(res.Success);
    }

    [Fact]
    public void Bench_Opt14_DownloadQueue_RunningCounters()
    {
        using var ws = new CyTestWorkspace("opt14-queue");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        var store = new LibraryStore(db);
        var poolDir = ws.Full("pool");
        Directory.CreateDirectory(poolDir);
        using var log = new FileLog(ws.Full("test.log"));
        using var vm = new DownloadQueueViewModel(repo, store, poolDir, log, () => new AppSettings(), _ => { }, () => Task.CompletedTask);

        const int count = 3000;
        var items = Enumerable.Range(0, count)
            .Select(i => new DownloadQueueItem(new ResolvedPackage(MakePkg($"pkg.{i:D5}", "1.0"), 1, IsTarget: false), 1, isRootTarget: false))
            .ToList();

        // Populate _items directly via reflection to isolate counter maintenance timing from network/IO
        var itemsField = typeof(DownloadQueueViewModel).GetField("_items", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var collection = (BulkObservableCollection<DownloadQueueItem>)itemsField.GetValue(vm)!;
        collection.ReplaceAll(items);

        var sw = Stopwatch.StartNew();
        var summaryLen = 0;
        for (var i = 0; i < count; i++)
        {
            vm.CancelItem(items[i]);
            summaryLen += vm.SummaryText.Length;
        }
        sw.Stop();

        var report =
            $"ITEMS={count}\n" +
            $"FINAL_ACTIVE={vm.ActiveCount}\n" +
            $"FINAL_SUMMARY={vm.SummaryText}\n" +
            $"SUMMARY_LEN_SUM={summaryLen}\n" +
            $"CANCEL_AND_SUMMARY_MS={sw.Elapsed.TotalMilliseconds:F2}";
        _output.WriteLine(report);
        Assert.Equal(0, vm.ActiveCount);
    }

    // ── P2 regressions ──────────────────────────────────────────────────────

    [Fact]
    public async Task P2_LibraryStore_DeleteUnreferencedPool_HoldsPoolStoreShardLockDuringRecheckAndDelete()
    {
        using var ws = new CyTestWorkspace("p2-pool-lock");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var store = new LibraryStore(db);
        var poolDir = ws.Full("pool");
        var sha = new string('b', 64);
        var payload = "payload-bytes"u8.ToArray();
        var (rel, full, _) = PoolStore.SaveObject(poolDir, sha, payload, TestContext.Current.CancellationToken);
        store.UpsertPool([new LibraryPoolEntry("old.pkg", "1.0", "iphoneos-arm", "r", rel, payload.Length, sha, null)]);

        var objectLock = PoolStore.GetObjectLock(full);
        var started = new ManualResetEventSlim(false);
        var finished = new ManualResetEventSlim(false);

        Task<PoolCleanupResult> deleteTask;
        lock (objectLock)
        {
            deleteTask = Task.Run(() =>
            {
                started.Set();
                var res = store.DeleteUnreferencedPool(poolDir);
                finished.Set();
                return res;
            }, TestContext.Current.CancellationToken);

            Assert.True(started.Wait(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            // Give DeleteUnreferencedPool time to delete the DB row and hit PoolStore shard lock before File.Delete
            Assert.False(finished.Wait(TimeSpan.FromMilliseconds(150), TestContext.Current.CancellationToken));
            Assert.True(File.Exists(full));

            // Simulate concurrent reuse writing a new DB row while holding the shard lock
            store.UpsertPool([new LibraryPoolEntry("new.pkg", "2.0", "iphoneos-arm", "r", rel, payload.Length, sha, null)]);
        }

        var cleanup = await deleteTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal(1, cleanup.DeletedRows);
        Assert.Equal(0, cleanup.DeletedFiles);
        Assert.True(File.Exists(full));
    }

    [Fact]
    public void P2_LibraryExporter_SkippedDifferent_NotCountedInCopiedOrTotalBytes()
    {
        using var ws = new CyTestWorkspace("p2-lib-export");
        var srcDir = ws.Full("src");
        var dstDir = ws.Full("dst");
        Directory.CreateDirectory(srcDir);
        var srcFile = Path.Combine(srcDir, "a.deb");
        File.WriteAllBytes(srcFile, new byte[128]);

        var files = new[] { new LibrarySourceFile(srcFile, "com.test.a", "1.0", "iphoneos-arm", 0, "PkgA", "repo") };
        var first = LibraryExporter.Copy(files, dstDir);
        Assert.Single(first.Copied);
        Assert.Equal(128, first.TotalBytes);

        // Identical re-export matches DebExporter semantics (counted in Copied & TotalBytes)
        var identical = LibraryExporter.Copy(files, dstDir);
        Assert.Single(identical.Copied);
        Assert.Equal(1, identical.SkippedIdentical);
        Assert.Equal(0, identical.SkippedDifferent);
        Assert.Equal(128, identical.TotalBytes);

        // Overwrite destination with different content -> SkippedDifferent must NOT enter Copied or TotalBytes
        var targetPath = Path.Combine(dstDir, first.Copied[0]);
        File.WriteAllBytes(targetPath, [1, 2, 3, 4]);

        var diff = LibraryExporter.Copy(files, dstDir);
        Assert.Empty(diff.Copied);
        Assert.Equal(0, diff.SkippedIdentical);
        Assert.Equal(1, diff.SkippedDifferent);
        Assert.Equal(0, diff.TotalBytes);
        Assert.Equal(4, new FileInfo(targetPath).Length);
    }

    [Fact]
    public async Task P2_DownloadQueueItem_And_ViewModel_DisposeCts_OnClearRetryAndDispose()
    {
        // 1. Deferred disposal while in-flight
        var inFlight = new DownloadQueueItem(new ResolvedPackage(MakePkg("inflight", "1.0"), 1, true), 1, true);
        inFlight.BeginExecution();
        inFlight.Dispose();
        Assert.True(inFlight.Cancellation.IsCancellationRequested);
        Assert.False(inFlight.IsCancellationDisposed);
        inFlight.EndExecution();
        Assert.True(inFlight.IsCancellationDisposed);

        // 2. ViewModel lifecycle disposal on ClearFinished, RetryItemAsync, RetryAllFailedAsync, and Dispose
        using var ws = new CyTestWorkspace("p2-cts");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        var store = new LibraryStore(db);
        var poolDir = ws.Full("pool");
        Directory.CreateDirectory(poolDir);
        using var log = new FileLog(ws.Full("test.log"));
        var vm = new DownloadQueueViewModel(repo, store, poolDir, log, () => new AppSettings(), _ => { }, () => Task.CompletedTask);

        var itemsField = typeof(DownloadQueueViewModel).GetField("_items", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var collection = (BulkObservableCollection<DownloadQueueItem>)itemsField.GetValue(vm)!;

        var done = new DownloadQueueItem(new ResolvedPackage(MakePkg("done", "1.0"), 1, false), 1, false) { VisualState = DownloadVisualState.Succeeded };
        var fail1 = new DownloadQueueItem(new ResolvedPackage(MakePkg("fail1", "1.0"), 1, false), 1, false) { VisualState = DownloadVisualState.Failed };
        var fail2 = new DownloadQueueItem(new ResolvedPackage(MakePkg("fail2", "1.0"), 1, false), 1, false) { VisualState = DownloadVisualState.Failed };
        var waiting = new DownloadQueueItem(new ResolvedPackage(MakePkg("wait", "1.0"), 1, false), 1, false);
        collection.ReplaceAll([done, fail1, fail2, waiting]);

        // ClearFinished disposes finished items only (here done, fail1, fail2; waiting stays)
        // First test RetryItemAsync on fail1 (disposes fail1)
        await vm.RetryItemAsync(fail1);
        Assert.True(fail1.IsCancellationDisposed);
        Assert.False(waiting.IsCancellationDisposed);

        // Test RetryAllFailedAsync on fail2 (disposes fail2)
        await vm.RetryAllFailedAsync();
        Assert.True(fail2.IsCancellationDisposed);

        // Test ClearFinished disposes done and keeps waiting
        vm.ClearFinished();
        Assert.True(done.IsCancellationDisposed);
        Assert.False(waiting.IsCancellationDisposed);

        // Test Dispose disposes all remaining items
        var remaining = vm.Items.ToList();
        vm.Dispose();
        Assert.All(remaining, i => Assert.True(i.IsCancellationDisposed));
    }

    [Fact]
    public void P2_LibraryTreeBuilder_SortRows_UsesDebianVersionComparison()
    {
        var builder = new LibraryTreeBuilder();
        var versions = new[] { "1.2", "1.10", "1.0~rc1", "1.0", "1:0.5", "2.0" };
        var pool = versions
            .Select((v, i) => new LibraryPoolEntry($"pkg.{i}", v, "iphoneos-arm", "r", $"objects/{i}.deb", 100 + i, null, null, $"Name {i}"))
            .ToList();

        builder.Load([], pool, new HashSet<string>(StringComparer.Ordinal));

        var asc = builder.Build(null, new LibrarySort(LibrarySortField.Version, Descending: false), LibraryBundleMode.Off);
        Assert.Equal(["1.0~rc1", "1.0", "1.2", "1.10", "2.0", "1:0.5"], asc.Select(r => r.VersionText));

        var desc = builder.Build(null, new LibrarySort(LibrarySortField.Version, Descending: true), LibraryBundleMode.Off);
        Assert.Equal(["1:0.5", "2.0", "1.10", "1.2", "1.0", "1.0~rc1"], desc.Select(r => r.VersionText));
    }

    [Fact]
    public async Task P2_DownloadScheduler_ConcurrentBatches_ShareGlobalAndPerRepoLimits()
    {
        var limiter = new DownloadConcurrencyLimiter(maxParallel: 3, maxPerRepo: 1);
        var activeGlobal = 0;
        var peakGlobal = 0;
        var activeByRepo = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        var peakByRepo = new System.Collections.Concurrent.ConcurrentDictionary<string, int>(StringComparer.Ordinal);

        DownloadJob MakeJob(int idx, string id, string repo) => new(idx, id, repo, async token =>
        {
            var g = Interlocked.Increment(ref activeGlobal);
            while (true)
            {
                var snap = Volatile.Read(ref peakGlobal);
                if (g <= snap || Interlocked.CompareExchange(ref peakGlobal, g, snap) == snap) break;
            }
            var r = activeByRepo.AddOrUpdate(repo, 1, (_, v) => v + 1);
            peakByRepo.AddOrUpdate(repo, r, (_, prev) => Math.Max(prev, r));

            try
            {
                await Task.Delay(35, token);
                return false;
            }
            finally
            {
                activeByRepo.AddOrUpdate(repo, 0, (_, v) => Math.Max(0, v - 1));
                Interlocked.Decrement(ref activeGlobal);
            }
        });

        var batchA = Enumerable.Range(0, 4).Select(i => MakeJob(i, $"a-{i}", i % 2 == 0 ? "repo-a" : "repo-b")).ToList();
        var batchB = Enumerable.Range(0, 4).Select(i => MakeJob(i, $"b-{i}", i % 2 == 0 ? "repo-a" : "repo-c")).ToList();

        var ct = TestContext.Current.CancellationToken;
        var results = await Task.WhenAll(
            DownloadScheduler.RunAsync(batchA, maxParallel: 3, maxPerRepo: 1, ct, limiter: limiter),
            DownloadScheduler.RunAsync(batchB, maxParallel: 3, maxPerRepo: 1, ct, limiter: limiter));

        Assert.All(results.SelectMany(x => x), o => Assert.True(o.Ok));
        Assert.InRange(peakGlobal, 1, 3);
        Assert.All(peakByRepo.Values, p => Assert.Equal(1, p));
    }

    // ── R18.4 & OPT-14 correctness ──────────────────────────────────────────

    [Fact]
    public void R18_4_PoolStore_MigrateNonExistent_And_FileLogConcurrentDispose()
    {
        using var ws = new CyTestWorkspace("r18-4");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var res = PoolStore.Migrate(db, ws.Full("does-not-exist-pool"));
        Assert.Equal(new PoolMigrationResult(0, 0, 0, 0, 0), res);

        using var log = new FileLog(ws.Full("logs/cy.log"));
        Parallel.For(0, 16, i =>
        {
            log.Info($"msg-{i}");
            if (i % 4 == 0) log.Dispose();
        });
        log.Dispose();
    }

    [Fact]
    public void Opt14_ArchiveDatabase_EnsureSecondaryIndexes_RecreatesDroppedIndexesOnOpen()
    {
        using var ws = new CyTestWorkspace("opt14-reopen");
        var dbPath = ws.Full("archive.db");
        using (var db = ArchiveDatabase.Open(dbPath))
        {
            db.Write(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DROP INDEX IF EXISTS IX_packages_repo_arch; DROP INDEX IF EXISTS IX_provides_package_row;";
                cmd.ExecuteNonQuery();
                return 0;
            });
        }

        using (var reopened = ArchiveDatabase.Open(dbPath))
        {
            var indexes = reopened.Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='index' AND sql IS NOT NULL;";
                using var reader = cmd.ExecuteReader();
                var list = new List<string>();
                while (reader.Read()) list.Add(reader.GetString(0));
                return list;
            });
            Assert.Contains("IX_packages_repo_arch", indexes);
            Assert.Contains("IX_provides_package_row", indexes);
            var fkPlan = ExplainPlan(reopened, "DELETE FROM provides WHERE package_row = 123;");
            Assert.Contains("IX_provides_package_row", fkPlan, StringComparison.Ordinal);
            var delPlan = ExplainPlan(reopened, "SELECT id, package_id, version FROM packages WHERE repo = 'r' AND architecture = 'iphoneos-arm';");
            Assert.Contains("IX_packages_repo_arch", delPlan, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Opt14_DependencyResolver_CachesPerSolve_NotAcrossSolves()
    {
        var source = new InMemoryPackageSource(["iphoneos-arm"])
            .Add(MakePkg("leaf", "1.0"))
            .Add(MakePkg("a", "1.0", depends: "leaf"))
            .Add(MakePkg("b", "1.0", depends: "leaf"))
            .Add(MakePkg("root", "1.0", depends: "a, b"));
        var counting = new CountingSource(source);
        var resolver = new DependencyResolver(counting, new BasePackageProvider(TargetProfile.IPhone4S613, null, usePreset: false));

        var first = resolver.Resolve(["root"]);
        Assert.True(first.Success);
        Assert.Equal(counting.UniqueNames, counting.FindCalls);

        // Add newer version; next Resolve must NOT reuse previous solve's cache
        source.Add(MakePkg("leaf", "2.0"));
        var second = resolver.Resolve(["root"]);
        Assert.True(second.Success);
        Assert.Contains(second.ToDownload, p => p.PackageId == "leaf" && p.Version == "2.0");
    }

    [Fact]
    public void Opt14_DownloadQueue_RunningCounters_MatchActualStatesAcrossTransitions()
    {
        using var ws = new CyTestWorkspace("opt14-counters");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        var store = new LibraryStore(db);
        var poolDir = ws.Full("pool");
        Directory.CreateDirectory(poolDir);
        using var log = new FileLog(ws.Full("test.log"));
        using var vm = new DownloadQueueViewModel(repo, store, poolDir, log, () => new AppSettings(), _ => { }, () => Task.CompletedTask);

        var itemsField = typeof(DownloadQueueViewModel).GetField("_items", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var collection = (BulkObservableCollection<DownloadQueueItem>)itemsField.GetValue(vm)!;
        var items = Enumerable.Range(0, 5)
            .Select(i => new DownloadQueueItem(new ResolvedPackage(MakePkg($"p{i}", "1.0"), 1, false), 1, false))
            .ToList();
        collection.ReplaceAll(items);

        items[0].VisualState = DownloadVisualState.Active;
        items[1].VisualState = DownloadVisualState.Succeeded;
        items[2].VisualState = DownloadVisualState.Failed;
        vm.CancelItem(items[3]);

        Assert.Equal(2, vm.ActiveCount);
        Assert.Equal(
            string.Format(System.Globalization.CultureInfo.InvariantCulture, CyDownloadRefresh.Resources.Strings.Queue_SummaryFormat, 5, 2, 1, 1),
            vm.SummaryText);

        vm.ClearFinished();
        Assert.Equal(2, vm.Items.Count);
        Assert.Equal(
            string.Format(System.Globalization.CultureInfo.InvariantCulture, CyDownloadRefresh.Resources.Strings.Queue_SummaryFormat, 2, 2, 0, 0),
            vm.SummaryText);
    }

    private static string ExplainPlan(ArchiveDatabase db, string sql) => db.Read(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "EXPLAIN QUERY PLAN " + sql;
        using var reader = cmd.ExecuteReader();
        var parts = new List<string>();
        while (reader.Read()) parts.Add(reader.GetString(3));
        return string.Join(" | ", parts);
    });

    private sealed class CountingSource(IPackageSource inner) : IPackageSource
    {
        private readonly HashSet<string> _unique = new(StringComparer.Ordinal);
        public int FindCalls { get; private set; }
        public int UniqueNames => _unique.Count;

        public IReadOnlyList<PackageCandidate> Find(string packageName)
        {
            FindCalls++;
            _unique.Add(packageName);
            return inner.Find(packageName);
        }
    }
}

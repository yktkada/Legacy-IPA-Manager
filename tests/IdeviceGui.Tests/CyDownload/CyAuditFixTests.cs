using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Export;
using CyDownloadRefresh.Core.Fetch;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Net;
using CyDownloadRefresh.Core.Orchestration;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.Resources;
using CyDownloadRefresh.ViewModels;
using Xunit;

namespace IdeviceGui.Tests.CyDownloadTests;

/// <summary>
/// 针对 `probe/verify/审查报告-CyDownloadRefresh-2026-12-02.md`（方案 A）的回归测试。
/// </summary>
public sealed class CyAuditFixTests
{
    private static PackageRow Pkg(
        string id,
        string version,
        string? depends = null,
        string? provides = null,
        string repo = "r",
        string arch = "iphoneos-arm")
        => new(
            0, id, id, version, arch, "Tweaks", null, null, null, null, null,
            depends, null, provides, null, $"debs/{id}_{version}.deb", 1024, null, null, null, repo);

    // ── F-1: 多选下载各自闭包互不污染 ─────────────────────────────────────────

    [Fact]
    public void F1_LibraryGroupPlanner_MultiRoot_EachDraftContainsOnlyReachableClosure()
    {
        var source = new InMemoryPackageSource(["iphoneos-arm"])
            .Add(Pkg("virt-impl", "1.0", provides: "virtual-mod"))
            .Add(Pkg("shared", "1.0"))
            .Add(Pkg("dep-a", "1.0", depends: "virtual-mod, shared"))
            .Add(Pkg("dep-b", "1.0", depends: "shared"))
            .Add(Pkg("root-a", "1.0", depends: "dep-a"))
            .Add(Pkg("root-b", "1.0", depends: "dep-b"));

        var resolution = new DependencyResolver(source, new BasePackageProvider(TargetProfile.IPhone4S613))
            .Resolve(["root-a", "root-b"]);

        Assert.True(resolution.Success);
        Assert.Equal(6, resolution.ToDownload.Count);

        var drafts = LibraryGroupPlanner.BuildDrafts(resolution.ToDownload);
        Assert.Equal(2, drafts.Count);

        var draftA = Assert.Single(drafts, d => d.RootPackage == "root-a");
        Assert.Equal(["virt-impl", "shared", "dep-a", "root-a"],
            draftA.Items.Select(i => i.PackageId).OrderBy(x => x, StringComparer.Ordinal).OrderBy(id => id switch
            {
                "virt-impl" => 0,
                "shared" => 1,
                "dep-a" => 2,
                _ => 3,
            }));
        Assert.DoesNotContain(draftA.Items, i => i.PackageId is "root-b" or "dep-b");
        Assert.True(draftA.Items.Single(i => i.PackageId == "root-a").IsRoot);
        Assert.DoesNotContain(draftA.Items, i => i.IsRoot && i.PackageId != "root-a");
        Assert.True(draftA.Items[^1].PackageId == "root-a");

        var draftB = Assert.Single(drafts, d => d.RootPackage == "root-b");
        Assert.Equal(["shared", "dep-b", "root-b"], draftB.Items.Select(i => i.PackageId));
        Assert.DoesNotContain(draftB.Items, i => i.PackageId is "root-a" or "dep-a" or "virt-impl");
        Assert.True(draftB.Items.Single(i => i.PackageId == "root-b").IsRoot);
    }

    // ── F-2: 单项取消不中止整批 ────────────────────────────────────────────────

    [Fact]
    public async Task F2_DownloadScheduler_CancelSingleItem_DoesNotCancelOtherItems()
    {
        using var batchCts = new CancellationTokenSource();
        using var item0Cts = new CancellationTokenSource();
        using var item0Started = new SemaphoreSlim(0, 1);

        var jobs = new List<DownloadJob>
        {
            new(0, "pkg-0", "repo-a", async token =>
            {
                item0Started.Release();
                await Task.Delay(TimeSpan.FromSeconds(10), token);
                return false;
            }, item0Cts.Token),
            new(1, "pkg-1", "repo-a", async token =>
            {
                await Task.Delay(30, token);
                return false;
            }),
            new(2, "pkg-2", "repo-b", async token =>
            {
                await Task.Delay(30, token);
                return true;
            }),
        };

        var runTask = DownloadScheduler.RunAsync(jobs, maxParallel: 2, maxPerRepo: 2, batchCts.Token);
        await item0Started.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        item0Cts.Cancel();

        var outcomes = await runTask;

        Assert.False(outcomes[0].Ok);
        Assert.True(outcomes[0].Canceled);
        Assert.True(outcomes[1].Ok);
        Assert.False(outcomes[1].Canceled);
        Assert.True(outcomes[2].Ok);
        Assert.True(outcomes[2].FromCache);
        Assert.False(outcomes[2].Canceled);
    }

    [Fact]
    public async Task F2_DownloadScheduler_ItemCanceledWhileWaiting_SkipsWithoutAbortingBatch()
    {
        using var batchCts = new CancellationTokenSource();
        using var item1Cts = new CancellationTokenSource();
        using var job0Entered = new SemaphoreSlim(0, 1);
        using var releaseJob0 = new SemaphoreSlim(0, 1);
        var job1Executed = false;

        var jobs = new List<DownloadJob>
        {
            new(0, "pkg-0", "repo", async token =>
            {
                job0Entered.Release();
                await releaseJob0.WaitAsync(token);
                return false;
            }),
            new(1, "pkg-1", "repo", _ =>
            {
                job1Executed = true;
                return Task.FromResult(false);
            }, item1Cts.Token),
            new(2, "pkg-2", "repo", _ => Task.FromResult(false)),
        };

        var runTask = DownloadScheduler.RunAsync(jobs, maxParallel: 1, maxPerRepo: 1, batchCts.Token);
        await job0Entered.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        item1Cts.Cancel();
        releaseJob0.Release();

        var outcomes = await runTask;

        Assert.False(job1Executed);
        Assert.True(outcomes[0].Ok);
        Assert.True(outcomes[1].Canceled);
        Assert.False(outcomes[1].Ok);
        Assert.True(outcomes[2].Ok);
    }

    // ── B-1 & B-4: 多架构 provides 隔离 + GetOrdinal ────────────────────────

    [Fact]
    public void B1_B4_ImportMultiArchitecture_PreservesOtherArchProvidesAndReadsPriority()
    {
        using var workspace = new CyTestWorkspace();
        using var database = ArchiveDatabase.Open(workspace.Full("archive.db"));
        var repository = new PackageRepository(database);
        var repo = new RepoDescriptor
        {
            Name = "multi",
            BaseUrl = "http://example.invalid",
            Layout = RepoLayout.Flat,
            Priority = 7,
        };

        var stanzas = ControlFileParser.Parse("""
            Package: tool-arm
            Version: 1.0
            Architecture: iphoneos-arm
            Provides: virt-arm

            Package: tool-arm64
            Version: 2.0
            Architecture: iphoneos-arm64
            Provides: virt-arm64
            """);

        repository.Import(repo, stanzas, "iphoneos-arm", DateTimeOffset.UtcNow);
        repository.Import(repo, stanzas, "iphoneos-arm64", DateTimeOffset.UtcNow);

        var armCandidates = repository.CandidatesByProvidedName("virt-arm");
        var arm64Candidates = repository.CandidatesByProvidedName("virt-arm64");

        var c1 = Assert.Single(armCandidates);
        var c2 = Assert.Single(arm64Candidates);
        Assert.Equal("tool-arm", c1.Package.PackageId);
        Assert.Equal(7, c1.RepoPriority);
        Assert.Equal("tool-arm64", c2.Package.PackageId);
        Assert.Equal(7, c2.RepoPriority);
    }

    // ── B-2: keepPaths 保留受保护但未分组行共享的 pool 对象 ────────────────────

    [Fact]
    public void B2_DeleteUnreferencedPool_PreservesSharedObjectForProtectedRow()
    {
        using var workspace = new CyTestWorkspace();
        using var database = ArchiveDatabase.Open(workspace.Full("archive.db"));
        var store = new LibraryStore(database);
        var poolDir = workspace.Full("pool");

        var content = "shared-deb-payload"u8.ToArray();
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));
        var (relPath, fullPath, _) = PoolStore.SaveObject(poolDir, sha, content, TestContext.Current.CancellationToken);

        store.UpsertPool([
            new LibraryPoolEntry("pkg-protected", "1.0", "iphoneos-arm", "r", relPath, content.Length, sha, "2026-12-02T00:00:00Z", "Protected"),
            new LibraryPoolEntry("pkg-orphan", "1.0", "iphoneos-arm", "r", relPath, content.Length, sha, "2026-12-02T00:00:00Z", "Orphan"),
        ]);

        var cleanup = store.DeleteUnreferencedPool(poolDir, protectedPackageIds: ["pkg-protected"]);

        Assert.Equal(1, cleanup.DeletedRows);
        Assert.Equal(0, cleanup.DeletedFiles);
        Assert.True(File.Exists(fullPath));
        var remaining = Assert.Single(store.LoadPool());
        Assert.Equal("pkg-protected", remaining.PackageId);
    }

    // ── B-3: 同内容并发 SaveObject 互不破坏 ──────────────────────────────────

    [Fact]
    public async Task B3_PoolStore_ConcurrentSameContent_NoCollisionOrPartLeftover()
    {
        using var workspace = new CyTestWorkspace();
        var poolDir = workspace.Full("pool");
        var payload = Enumerable.Range(0, 64_000).Select(i => (byte)(i * 31)).ToArray();
        var sha = Convert.ToHexStringLower(SHA256.HashData(payload));

        var tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => PoolStore.SaveObject(poolDir, sha, payload), TestContext.Current.CancellationToken))
            .ToArray();

        var results = await Task.WhenAll(tasks);
        var target = results[0].FullPath;

        Assert.All(results, r => Assert.Equal(target, r.FullPath));
        Assert.Equal(payload, await File.ReadAllBytesAsync(target, TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(target)!, "*.part"));
    }

    // ── B-5 & G-1: 重名源本地化异常 + 万级筛选单次通知 ──────────────────────

    [Fact]
    public async Task B5_SaveSourceAsync_DuplicateRename_ThrowsLocalizedMessage()
    {
        using var workspace = new CyTestWorkspace();
        var archiveDir = workspace.Full("archive.db");
        using var database = ArchiveDatabase.Open(archiveDir);
        var repository = new PackageRepository(database);
        repository.SaveRepo(new RepoDescriptor { Name = "src-a", BaseUrl = "http://a.invalid", Layout = RepoLayout.Flat });
        repository.SaveRepo(new RepoDescriptor { Name = "src-b", BaseUrl = "http://b.invalid", Layout = RepoLayout.Flat });

        var logPath = workspace.Full("logs");
        Directory.CreateDirectory(logPath);
        using var log = new FileLog(Path.Combine(logPath, "cy.log"));
        using var browse = new BrowseViewModel(
            database,
            repository,
            new LibraryStore(database),
            log,
            new FakeUiTimer(),
            () => new AppSettings(),
            _ => { });

        using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            browse.SaveSourceAsync(new RepoDescriptor { Name = "src-b", BaseUrl = "http://a.invalid", Layout = RepoLayout.Flat }, "src-a"));

        Assert.Equal(string.Format(CultureInfo.InvariantCulture, Strings.SourceEdit_DuplicateNameFormat, "src-b"), ex.Message);
    }

    [Fact]
    public async Task G1_BrowseViewModel_FilterTwoThousandPackages_RaisesSingleReset()
    {
        using var workspace = new CyTestWorkspace();
        using var database = ArchiveDatabase.Open(workspace.Full("archive.db"));
        var repository = new PackageRepository(database);
        var repo = new RepoDescriptor { Name = "big", BaseUrl = "http://big.invalid", Layout = RepoLayout.Flat };

        var stanzas = Enumerable.Range(0, 2000)
            .Select(i => new ControlStanza(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["Package"] = $"com.test.pkg{i:D4}",
                ["Name"] = i % 10 == 0 ? $"Special Tweak {i}" : $"Normal Package {i}",
                ["Version"] = "1.0",
                ["Architecture"] = "iphoneos-arm",
                ["Section"] = i % 2 == 0 ? "Tweaks" : "Utilities",
            }))
            .ToList();
        repository.Import(repo, stanzas, "iphoneos-arm", DateTimeOffset.UtcNow);

        var logDir = workspace.Full("logs");
        Directory.CreateDirectory(logDir);
        using var log = new FileLog(Path.Combine(logDir, "cy.log"));
        var timer = new FakeUiTimer();
        using var browse = new BrowseViewModel(
            database,
            repository,
            new LibraryStore(database),
            log,
            timer,
            () => new AppSettings(),
            _ => { });

        await browse.LoadSourcesAsync("big");
        await browse.LoadPackagesForSelectedSourceAsync();
        Assert.Equal(2000, browse.VisiblePackages.Count);

        var notifications = new List<NotifyCollectionChangedAction>();
        ((INotifyCollectionChanged)browse.VisiblePackages).CollectionChanged += (_, e) => notifications.Add(e.Action);

        browse.SearchText = "Special";
        timer.FlushAll();

        Assert.Equal(200, browse.VisiblePackages.Count);
        Assert.Single(notifications);
        Assert.Equal(NotifyCollectionChangedAction.Reset, notifications[0]);
    }

    // ── G-2 & G-4: 设置后台防抖保存 + AsyncRelayCommand 错误上报 ──────────────

    [Fact]
    public async Task G2_MainViewModel_UpdateSettings_DebouncesSave_AndFlushesOnDispose()
    {
        using var workspace = new CyTestWorkspace();
        using var database = ArchiveDatabase.Open(workspace.Full("archive.db"));
        var repository = new PackageRepository(database);
        var cydownloadDir = workspace.Full("cydownload");
        Directory.CreateDirectory(cydownloadDir);
        var settingsPath = Path.Combine(cydownloadDir, "settings.json");
        var logDir = workspace.Full("logs");
        Directory.CreateDirectory(logDir);
        using var log = new FileLog(Path.Combine(logDir, "cy.log"));
        var timer = new FakeUiTimer();

        using var vm = new CyDownloadMainViewModel(database, repository, new AppSettings(), log, timer, settingsPath);

        vm.UpdateSettings(vm.Settings with { QueueCollapsed = true });
        vm.UpdateSettings(vm.Settings with { LogHidden = true });

        Assert.False(File.Exists(settingsPath));

        timer.FlushAll();
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!File.Exists(settingsPath) && DateTime.UtcNow < deadline)
            await Task.Delay(20, TestContext.Current.CancellationToken);

        Assert.True(File.Exists(settingsPath));
        var loaded = SettingsStore.Load(settingsPath, out var warning);
        Assert.Null(warning);
        Assert.True(loaded.QueueCollapsed);
        Assert.True(loaded.LogHidden);

        vm.UpdateSettings(vm.Settings with { MaxParallelDownloads = 6 });
        vm.Dispose();

        var afterDispose = SettingsStore.Load(settingsPath, out _);
        Assert.Equal(6, afterDispose.MaxParallelDownloads);
    }

    [Fact]
    public async Task G4_AsyncRelayCommand_Exception_InvokesOnFailedHandler()
    {
        using var workspace = new CyTestWorkspace();
        var logDir = workspace.Full("logs");
        Directory.CreateDirectory(logDir);
        var logPath = Path.Combine(logDir, "cy.log");
        using var log = new FileLog(logPath);
        string? status = null;

        var cmd = new AsyncRelayCommand(
            () => Task.FromException(new InvalidOperationException("simulated failure")),
            onFailed: ex => SafeFireAndForget.Report("UnitCmd", ex, log, msg => status = msg));

        cmd.Execute(null);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (status is null && DateTime.UtcNow < deadline)
            await Task.Delay(10, TestContext.Current.CancellationToken);

        Assert.NotNull(status);
        Assert.Contains("simulated failure", status!, StringComparison.Ordinal);
    }

    // ── G-3: 导出写探测移到后台，不可写路径返回 null 且置本地化状态 ────────────

    [Fact]
    public async Task G3_LibraryViewModel_ExportToUnwritablePath_ReturnsNullWithLocalizedStatus()
    {
        using var workspace = new CyTestWorkspace();
        using var database = ArchiveDatabase.Open(workspace.Full("archive.db"));
        var repository = new PackageRepository(database);
        var libraryStore = new LibraryStore(database);
        var poolDir = workspace.Full("pool");
        var content = "dummy-deb"u8.ToArray();
        var sha = Convert.ToHexStringLower(SHA256.HashData(content));
        var (relPath, _, _) = PoolStore.SaveObject(poolDir, sha, content, TestContext.Current.CancellationToken);
        libraryStore.UpsertPool([
            new LibraryPoolEntry("pkg-a", "1.0", "iphoneos-arm", "r", relPath, content.Length, sha, "2026-12-02T00:00:00Z", "Pkg A"),
        ]);

        var logDir = workspace.Full("logs");
        Directory.CreateDirectory(logDir);
        using var log = new FileLog(Path.Combine(logDir, "cy.log"));
        string? status = null;
        using var vm = new LibraryViewModel(
            repository,
            libraryStore,
            workspace.Full("cydownload"),
            poolDir,
            log,
            new FakeUiTimer(),
            () => new AppSettings(),
            (Action<Func<AppSettings, AppSettings>>)(_ => { }),
            msg => status = msg);

        var ct = TestContext.Current.CancellationToken;
        await vm.ReloadAsync();
        ct.ThrowIfCancellationRequested();
        vm.SelectedRow = Assert.Single(vm.Rows);

        // 传入一个已存在的普通文件路径，模拟不可写/非目录导出目标
        var blockingFile = workspace.Full("blocking-file");
        await File.WriteAllTextAsync(blockingFile, "x", ct);

        var result = await vm.ExportSelectedAsync(blockingFile);
        Assert.Null(result);
        Assert.NotNull(status);
        Assert.Contains(blockingFile, status!, StringComparison.Ordinal);
    }

    // ── E-2: 导出取消时仍写出 manifest.partial.json ───────────────────────────

    [Fact]
    public async Task E2_DebExporter_CanceledDuringExport_WritesPartialManifest()
    {
        using var workspace = new CyTestWorkspace();
        var exportDir = workspace.Full("export");
        using var cts = new CancellationTokenSource();

        var p1 = Pkg("a", "1.0");
        var p2 = Pkg("b", "1.0", depends: "a");
        var resolution = new ResolutionResult(
            true,
            [new ResolvedPackage(p1, 1, false), new ResolvedPackage(p2, 1, true)],
            [],
            [],
            [],
            null,
            2);

        var poolDir = workspace.Full("pool");
        Directory.CreateDirectory(poolDir);
        var deb1 = Path.Combine(poolDir, "a.deb");
        await File.WriteAllBytesAsync(deb1, [1, 2, 3], TestContext.Current.CancellationToken);

        var exporter = new DebExporter(new CancelOnSecondSource(deb1, cts));
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            exporter.ExportAsync(resolution, new ExportOptions { Directory = exportDir }, progress: null, cts.Token));

        var partialPath = Path.Combine(exportDir, "manifest.partial.json");
        Assert.True(File.Exists(partialPath));
        var json = await File.ReadAllTextAsync(partialPath, TestContext.Current.CancellationToken);
        Assert.Contains("\"a\"", json, StringComparison.Ordinal);
    }

    private sealed class FakeUiTimer : IUiTimer
    {
        private readonly List<PendingTimer> _pending = [];

        public IDisposable ScheduleOnce(TimeSpan delay, Action action)
        {
            var entry = new PendingTimer(action);
            _pending.Add(entry);
            return entry;
        }

        public void FlushAll()
        {
            var copy = _pending.ToArray();
            _pending.Clear();
            foreach (var entry in copy)
                entry.FireIfActive();
        }

        private sealed class PendingTimer(Action action) : IDisposable
        {
            private bool _canceled;

            public void FireIfActive()
            {
                if (!_canceled) action();
            }

            public void Dispose() => _canceled = true;
        }
    }

    private sealed class CancelOnSecondSource(string firstFile, CancellationTokenSource cts) : IDebSource
    {
        private int _calls;

        public Task<DebFetchResult> FetchAsync(
            ResolvedPackage package,
            IProgress<DownloadProgress>? progress,
            CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref _calls) == 1)
            {
                return Task.FromResult(new DebFetchResult(
                    package,
                    firstFile,
                    3,
                    "http://example.invalid/a.deb",
                    false,
                    new DebInspection(true, null, "2.0", [], "control.tar.gz", "data.tar.gz")));
            }

            cts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException(cancellationToken);
        }
    }
}

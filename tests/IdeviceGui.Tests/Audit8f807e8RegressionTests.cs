using System.IO;
using System.Reflection;
using System.Text.Json;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Orchestration;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.ViewModels;
using IdeviceGui.Services;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceIndex;
using IdeviceShared;
using IdeviceUpdater;
using IdeviceWeb.Data;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class Audit8f807e8RegressionTests
{
    [Fact]
    public void PathBoundary_IsUncOrDeviceNamespacePath_BlocksExtendedAndPipePaths()
    {
        Assert.True(PathBoundary.IsUncOrDeviceNamespacePath(@"\\server\share\file.db"));
        Assert.True(PathBoundary.IsUncOrDeviceNamespacePath(@"\\?\UNC\server\share\pool"));
        Assert.True(PathBoundary.IsUncOrDeviceNamespacePath(@"//?/UNC/server/share/pool"));
        Assert.True(PathBoundary.IsUncOrDeviceNamespacePath(@"\\?\GLOBALROOT\Device\LanmanRedirector\srv\share\a"));
        Assert.True(PathBoundary.IsUncOrDeviceNamespacePath(@"\\?\Volume{11111111-2222-3333-4444-555555555555}\a"));
        Assert.True(PathBoundary.IsUncOrDeviceNamespacePath(@"\\.\pipe\test"));
        Assert.True(PathBoundary.IsUncOrDeviceNamespacePath(@"\??\C:\foo"));
        Assert.True(PathBoundary.IsUncOrDeviceNamespacePath("file://server/share/app.ipa"));

        Assert.False(PathBoundary.IsUncOrDeviceNamespacePath(@"\\?\C:\local\archive.db"));
        Assert.False(PathBoundary.IsUncOrDeviceNamespacePath(@"C:\local\archive.db"));
        Assert.False(PathBoundary.IsUncOrDeviceNamespacePath(null));
        Assert.False(PathBoundary.IsUncOrDeviceNamespacePath(""));

        // RepoReadStore.IsUncPath delegates directly to PathBoundary
        Assert.True(RepoReadStore.IsUncPath(@"\\?\GLOBALROOT\Device\Harddisk0\DR0"));
        Assert.True(RepoReadStore.IsUncPath(@"\\.\pipe\x"));
        Assert.False(RepoReadStore.IsUncPath(@"\\?\C:\local\archive.db"));
    }

    [Fact]
    public void PathBoundary_IsReparsePointOrError_And_IsUnderDirectory_DriveRoot()
    {
        using var ws = new TestWorkspace("audit-pb-helpers");
        var missing = ws.Full("does-not-exist");
        Assert.False(PathBoundary.IsReparsePointOrError(missing));
        Assert.False(PathBoundary.IsPresentNonReparseFile(missing));

        var file = ws.Full("file.txt");
        File.WriteAllText(file, "ok");
        Assert.False(PathBoundary.IsReparsePointOrError(file));
        Assert.True(PathBoundary.IsPresentNonReparseFile(file));

        Assert.True(PathBoundary.IsUnderDirectory(@"D:\pool\a.deb", @"D:\"));
        Assert.True(PathBoundary.IsUnderDirectory(@"D:\a.deb", @"D:"));
        Assert.False(PathBoundary.IsUnderDirectory(@"C:\a.deb", @"D:\"));
        Assert.False(PathBoundary.IsUnderDirectory(@"D:\pool2\a.deb", @"D:\pool"));

        // Mixed separators normalize properly in TryFindReparsePoint
        var mixed = file.Replace('\\', '/');
        Assert.False(PathBoundary.TryFindReparsePoint(mixed, ws.Root, out _));
    }

    [Fact]
    public void RepoReadStore_IsAvailable_TrueWhenPoolDirectoryDoesNotExistYet()
    {
        using var ws = new TestWorkspace("audit-repo-no-pool");
        var dbPath = ws.Full("archive.db");
        var missingPool = ws.Full("pool-not-created");

        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "CREATE TABLE meta (k TEXT PRIMARY KEY);";
            cmd.ExecuteNonQuery();
        }

        var store = new RepoReadStore(dbPath, missingPool);
        Assert.True(store.IsAvailable);
    }

    [Fact]
    public async Task P1_01_DownloadConcurrencyLimiter_ConcurrentCancelAndRelease_NoDeadlock()
    {
        var limiter = new DownloadConcurrencyLimiter(maxParallel: 1, maxPerRepo: 1);
        var ct = TestContext.Current.CancellationToken;

        for (var iter = 0; iter < 80; iter++)
        {
            var holder = await limiter.AcquireAsync("repo-a", ct).WaitAsync(TimeSpan.FromSeconds(2), ct);
            using var cancelCts = new CancellationTokenSource();
            var waiterTask = limiter.AcquireAsync("repo-a", cancelCts.Token);

            var cancelTask = Task.Run(() => cancelCts.Cancel(), ct);
            var releaseTask = Task.Run(() => holder.Dispose(), ct);
            var updateTask = Task.Run(() => limiter.UpdateLimits(iter % 2 == 0 ? 2 : 1, 1), ct);

            await Task.WhenAll(cancelTask, releaseTask, updateTask).WaitAsync(TimeSpan.FromSeconds(2), ct);
            try
            {
                using var lease = await waiterTask.WaitAsync(TimeSpan.FromSeconds(2), ct);
            }
            catch (OperationCanceledException)
            {
                // Expected when cancellation wins the race.
            }
        }
    }

    [Fact]
    public void P1_02_UpdaterSettings_IoError_DoesNotOverwriteExistingFile()
    {
        using var ws = new TestWorkspace("audit-updater-ioerror");
        var settingsPath = ws.Full("updater.json");
        var originalJson = """
            {"Config":{"AutoCheck":false,"ProxyMode":"manual","ProxyUrl":"http://127.0.0.1:8888"},"StateRevision":7}
            """;
        File.WriteAllText(settingsPath, originalJson);

        using (var exclusiveLock = new FileStream(settingsPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var loaded = UpdaterSettings.LoadOrMigrate(settingsPath);
            Assert.NotNull(loaded);

            Assert.Throws<IOException>(() =>
                UpdaterSettings.SaveConfig(IdeviceUpdater.UpdaterConfig.Default with { Enabled = true }, settingsPath));
            Assert.Throws<IOException>(() =>
                UpdaterSettings.RecordCheckResult(
                    new IdeviceUpdater.UpdaterCheckResult(false, false, "1.0.0", null, null, "err"),
                    DateTimeOffset.UtcNow,
                    settingsPath));
        }

        // Original config must remain completely untouched after lock release.
        var afterText = File.ReadAllText(settingsPath);
        Assert.Equal(originalJson, afterText);
    }

    [Fact]
    public async Task P2_01_DownloadEngine_ForceRemoveWithEmptyGid_DoesNotCacheCompletedTask()
    {
        using var ws = new TestWorkspace("audit-de-empty-gid");
        await using var engine = new DownloadEngine(_ => [], programDir: ws.Root, settingsPath: ws.Full("indexer.json"));
        using var cts = new CancellationTokenSource();
        var active = new DownloadEngine.ActiveJob("e1", "com.test", "Test", "1.0", "", 1, cts.Token);

        var method = typeof(DownloadEngine).GetMethod("ForceRemoveActiveGidAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var firstTask = (Task)method.Invoke(engine, [active])!;
        await firstTask;
        Assert.Null(active.ForceRemoveTask);

        // Once CurrentGid arrives, ForceRemoveActiveGidAsync must actually create & track a ForceRemoveTask.
        active.CurrentGid = "gid-late-123";
        var secondTask = (Task)method.Invoke(engine, [active])!;
        Assert.NotNull(active.ForceRemoveTask);
        Assert.Same(active.ForceRemoveTask, secondTask);
        await secondTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public void P2_03_IndexImporter_ReplaceDatabaseFile_AbortsBeforeMoveWhenWalLocked()
    {
        using var ws = new TestWorkspace("audit-importer-wal-lock");
        var targetDb = ws.Full("index.db");
        var sourceTmp = ws.Full("index.db.tmp");
        var walPath = targetDb + "-wal";

        File.WriteAllText(targetDb, "OLD_DB");
        File.WriteAllText(sourceTmp, "NEW_DB");
        File.WriteAllText(walPath, "OLD_WAL");

        using (var lockWal = new FileStream(walPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<IOException>(() => IndexImporter.ReplaceDatabaseFile(sourceTmp, targetDb));
        }

        // Main DB must still hold OLD_DB and temp file must still exist.
        Assert.Equal("OLD_DB", File.ReadAllText(targetDb));
        Assert.True(File.Exists(sourceTmp));
    }

    [Fact]
    public void P2_04_QueueService_ReEnqueueAfterCancelledInterrupted_PreservesWasInterrupted()
    {
        using var ws = new TestWorkspace("audit-queue-interrupted");
        var ipa = ws.Full("app.ipa");
        File.WriteAllBytes(ipa, new byte[128]);

        var service = new QueueService(
            new FakeCliRunner { Udids = ["u1"] },
            new FakeAfcHelper(),
            new FakeReadbackService(),
            new RecordingProgress<QueueEvent>(),
            new RecordingProgress<LogLine>());

        var first = service.Enqueue("u1", JobKind.Install, "com.test.app", ipa, "k1", "1.0", 128);
        first.Item.Status = QueueStatus.Cancelled;
        first.Item.WasInterrupted = true;

        var retry = service.Enqueue("u1", JobKind.Install, "com.test.app", ipa, "k1", "1.0", 128);
        Assert.Equal(EnqueueDisposition.Reset, retry.Disposition);
        Assert.True(retry.Item.WasInterrupted);
    }

    [Fact]
    public void P2_05_LibraryView_ToggleGroupFast_SyncsCollapsedSetWithGroupRowState()
    {
        var view = new LibraryView();
        var rows = new List<IdeviceGui.Services.Data.PackageRow>
        {
            new() { Id = 1, BundleId = "com.dup", FilePath = @"D:\a.ipa", FileName = "a.ipa", DisplayName = "A", Version = "1.0", ExistsFlag = true },
            new() { Id = 2, BundleId = "com.dup", FilePath = @"D:\b.ipa", FileName = "b.ipa", DisplayName = "B", Version = "2.0", ExistsFlag = true },
        };
        view.ReplaceAll(rows);
        view.BundleMode = LibraryBundleDisplayMode.Collapsed;
        var built = view.Build();
        Assert.Single(built);
        Assert.True(built[0].IsGroup);
        Assert.True(built[0].IsCollapsed);

        // Simulate TrimKnownGroupsIfNeeded clearing _collapsed while groupRow.IsCollapsed is still true.
        var collapsedField = typeof(LibraryView).GetField("_collapsed", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var collapsedSet = (HashSet<string>)collapsedField.GetValue(view)!;
        collapsedSet.Clear();

        var afterExpand = view.ToggleGroupFast("com.dup");
        Assert.Equal(3, afterExpand.Count);
        Assert.False(afterExpand[0].IsCollapsed);
        Assert.DoesNotContain("com.dup", collapsedSet);

        var afterCollapse = view.ToggleGroupFast("com.dup");
        Assert.Single(afterCollapse);
        Assert.True(afterCollapse[0].IsCollapsed);
        Assert.Contains("com.dup", collapsedSet);
    }

    [Fact]
    public async Task P2_09_And_P2_10_DownloadQueueViewModel_ConcurrentClearFinished_NoExceptions()
    {
        using var ws = new TestWorkspace("audit-cydl-queue");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        var store = new LibraryStore(db);
        var poolDir = ws.Full("pool");
        Directory.CreateDirectory(poolDir);
        using var log = new CyDownloadRefresh.Infrastructure.FileLog(ws.Full("test.log"));
        using var vm = new DownloadQueueViewModel(repo, store, poolDir, log, () => new AppSettings(), _ => { }, () => Task.CompletedTask);

        // Populate a finished item and an active batch item; CancelAll + ClearFinished must not throw.
        static PackageRow MakePkg(string id) => new(
            Id: 0, PackageId: id, Name: id, Version: "1.0", Architecture: "iphoneos-arm",
            Section: "Utilities", Maintainer: null, Author: null, Website: null, Depiction: null,
            Description: null, Depends: null, PreDepends: null, Provides: null, Tags: null,
            Filename: $"pool/{id}.deb", Size: 10, InstalledSize: null, Md5: null, Sha256: null, Repo: "BigBoss");

        var item1 = new DownloadQueueItem(new ResolvedPackage(MakePkg("p1"), 1, IsTarget: false), 1, isRootTarget: false);
        var item2 = new DownloadQueueItem(new ResolvedPackage(MakePkg("p2"), 1, IsTarget: false), 1, isRootTarget: false);
        item1.VisualState = DownloadVisualState.Succeeded;

        var itemsField = typeof(DownloadQueueViewModel).GetField("_items", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var collection = (BulkObservableCollection<DownloadQueueItem>)itemsField.GetValue(vm)!;
        collection.ReplaceAll([item1, item2]);

        var insertMethod = typeof(DownloadQueueViewModel).GetMethod("InsertQueueItemsAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var batch = Enumerable.Range(0, 600)
            .Select(i => new DownloadQueueItem(new ResolvedPackage(MakePkg($"b{i}"), 1, IsTarget: false), 2, isRootTarget: false))
            .ToList();

        var insertTask = (Task)insertMethod.Invoke(vm, [batch])!;
        vm.CancelAll();
        vm.ClearFinished();
        await insertTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.DoesNotContain(item1, vm.Items);
    }

    [Fact]
    public void P3_19_JsonSettingsFile_Read_InvalidPathChars_ReturnsIoError()
    {
        var result = JsonSettingsFile.Read("C:\\bad\0path\\settings.json");
        Assert.Equal(JsonSettingsReadStatus.IoError, result.Status);
        Assert.NotNull(result.Error);
    }

    [Fact]
    public void P3_18_PoolStore_TryResolveConfinedUnder_DriveRootWorks()
    {
        Assert.True(PoolStore.TryResolveConfinedUnder(@"D:\", @"pool\a.deb", out var resolved));
        Assert.Equal(@"D:\pool\a.deb", resolved);
    }
}

using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class Batch4And5PerfTests
{
    [Fact]
    public void A2_LibraryView_ApplyDelta_And_LoadByIdsForLibrary_PreservesSelectionAndUpdatesInPlace()
    {
        using var ws = new TestWorkspace("a2-delta-merge");
        var dbPath = Path.Combine(ws.Root, "library.db");
        using var db = AppDatabase.Open(dbPath);
        var rootDir = Path.Combine(ws.Root, "ipas");
        Directory.CreateDirectory(rootDir);
        var root = ScanRootStore.Add(db, rootDir).Row!;

        var initial = new List<PackageRow>
        {
            new() { ScanRootId = root.Id, FilePath = Path.Combine(rootDir, "a.ipa"), FileName = "a.ipa", NormalizedPath = Path.Combine(rootDir, "a.ipa").ToLowerInvariant(), DisplayName = "Alpha", BundleId = "com.test.a", Version = "1.0", ExistsFlag = true },
            new() { ScanRootId = root.Id, FilePath = Path.Combine(rootDir, "b.ipa"), FileName = "b.ipa", NormalizedPath = Path.Combine(rootDir, "b.ipa").ToLowerInvariant(), DisplayName = "Beta", BundleId = "com.test.b", Version = "1.0", ExistsFlag = true },
        };
        PackageStore.Save(db, initial);

        var view = new LibraryView();
        view.ReplaceAll(initial);
        var alphaRow = view.AllFiles.First(r => r.Id == initial[0].Id);
        alphaRow.IsMultiSelected = true;

        // 修改 Alpha 版本 + 新增 Gamma，并删除 Beta
        initial[0].Version = "2.0";
        var gamma = new PackageRow
        {
            ScanRootId = root.Id,
            FilePath = Path.Combine(rootDir, "c.ipa"),
            FileName = "c.ipa",
            NormalizedPath = Path.Combine(rootDir, "c.ipa").ToLowerInvariant(),
            DisplayName = "Gamma",
            BundleId = "com.test.c",
            Version = "1.0",
            ExistsFlag = true,
        };
        PackageStore.Save(db, new List<PackageRow> { initial[0], gamma });

        var loadedDelta = PackageStore.LoadByIdsForLibrary(db, new[] { initial[0].Id, gamma.Id });
        Assert.Equal(2, loadedDelta.Count);

        Assert.True(view.ApplyDelta(loadedDelta, new[] { initial[1].Id }));
        Assert.Equal(2, view.AllFilesCount);
        var updatedAlpha = view.AllFiles.First(r => r.Id == initial[0].Id);
        Assert.Same(alphaRow, updatedAlpha);
        Assert.True(updatedAlpha.IsMultiSelected);
        Assert.Equal("2.0", updatedAlpha.Version);
        Assert.Contains(view.AllFiles, r => r.Id == gamma.Id);
        Assert.DoesNotContain(view.AllFiles, r => r.Id == initial[1].Id);
    }

    [Fact]
    public void A5_ComputeAdaptiveSearchDebounce_ZeroBelow6MsAndClampedAbove()
    {
        var max = TimeSpan.FromMilliseconds(60);
        Assert.Equal(max, MainViewModel.ComputeAdaptiveSearchDebounce(-1d, max));
        Assert.Equal(TimeSpan.Zero, MainViewModel.ComputeAdaptiveSearchDebounce(0.5d, max));
        Assert.Equal(TimeSpan.Zero, MainViewModel.ComputeAdaptiveSearchDebounce(6.0d, max));
        Assert.Equal(TimeSpan.FromMilliseconds(15), MainViewModel.ComputeAdaptiveSearchDebounce(10.0d, max));
        Assert.Equal(max, MainViewModel.ComputeAdaptiveSearchDebounce(80.0d, max));
        Assert.Equal(TimeSpan.Zero, MainViewModel.ComputeAdaptiveSearchDebounce(20.0d, TimeSpan.Zero));
    }

    [Fact]
    public void A11_IconBlobStore_MeasurePreservesAllAndManualEvictRemovesOnlyUnreferenced()
    {
        using var ws = new TestWorkspace("a11-manual-evict");
        var store = IconBlobStore.ForDirectory(ws.Root);
        try
        {
            var pngA = new byte[4096];
            var pngB = new byte[8192];
            var pngC = new byte[2048];
            Assert.True(store.PutIfAbsent("key-keep-1", pngA));
            Assert.True(store.PutIfAbsent("key-keep-2", pngB));
            Assert.True(store.PutIfAbsent("key-orphan-1", pngC));

            // 扫描收尾只统计不裁减
            var snap = store.MeasureAndCollectSurvivingKeys();
            Assert.True(snap.DirectoryExists);
            Assert.Equal(0, snap.TrimRemoved);
            Assert.Equal(3, snap.SurvivingKeys.Count);

            var refs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "key-keep-1", "key-keep-2" };
            var stats = store.GetDiskStats(refs);
            Assert.Equal(3, stats.TotalCount);
            Assert.Equal(4096 + 8192 + 2048, stats.TotalBytes);
            Assert.Equal(1, stats.UnreferencedCount);
            Assert.Equal(2048, stats.UnreferencedBytes);

            var evicted = store.ManualEvictUnreferenced(refs, minAgeMinutes: 0);
            Assert.Equal(1, evicted.RemovedCount);
            Assert.Equal(2048, evicted.FreedBytes);
            Assert.Equal(2, evicted.RemainingCount);
            Assert.True(store.Exists("key-keep-1"));
            Assert.True(store.Exists("key-keep-2"));
            Assert.False(store.Exists("key-orphan-1"));
        }
        finally
        {
            IconBlobStore.CloseDirectory(ws.Root);
        }
    }

    [Fact]
    public void A12_IconMemoryCache_EnforcesByteLruAndDowngradesOnOom()
    {
        Assert.Equal(2048, IconMemoryCache.DefaultMaxMb);
        Assert.Equal(256, IconMemoryCache.ClampMaxMb(64));
        Assert.Equal(8192, IconMemoryCache.ClampMaxMb(16384));

        var cache = new IconMemoryCache();
        cache.SetMaxBytesForTest(10_000); // 10 KB budget for deterministic LRU test

        var bmp1 = CreateFrozenBitmap(16, 16); // 1 KB
        var bmp2 = CreateFrozenBitmap(16, 16);
        var bmp3 = CreateFrozenBitmap(16, 16);

        cache.Put("k1", bmp1, estimatedBytesOverride: 4000);
        cache.Put("k2", bmp2, estimatedBytesOverride: 4000);
        Assert.True(cache.TryGet("k1", out var hit1));
        Assert.Same(bmp1, hit1);
        Assert.Equal(1, cache.Hits);

        // 插入 k3（4000 B）总计 12000 > 10000，应淘汰最久未用的 k2，保留 k1 与 k3
        cache.Put("k3", bmp3, estimatedBytesOverride: 4000);
        Assert.Equal(1, cache.Evictions);
        Assert.True(cache.TryGet("k1", out _));
        Assert.False(cache.TryGet("k2", out _));
        Assert.True(cache.TryGet("k3", out _));

        // OOM 降档：清空缓存并临时降档（不抛异常）
        cache.SetMaxMegabytes(1024);
        cache.Put("k1", bmp1, estimatedBytesOverride: 4000);
        cache.HandleOutOfMemory();
        Assert.Equal(0, cache.Count);
        Assert.Equal(0, cache.CurrentBytes);
        Assert.Equal(512L * 1024 * 1024, cache.EffectiveMaxBytes);
        Assert.Equal(1, cache.OomDowngrades);
    }

    [Fact]
    public void A10_FileLog_CleanupExpiredLogs_DeletesOnlyArchivesOlderThan7Days()
    {
        using var ws = new TestWorkspace("a10-log-retention");
        var active = Path.Combine(ws.Root, "app.log");
        var recentArchive = Path.Combine(ws.Root, "app.1.log");
        var expiredArchive = Path.Combine(ws.Root, "app.2.log");
        File.WriteAllText(active, "active");
        File.WriteAllText(recentArchive, "recent");
        File.WriteAllText(expiredArchive, "expired");

        var now = DateTime.UtcNow;
        File.SetLastWriteTimeUtc(active, now.AddDays(-30));        // 活动日志绝不删除
        File.SetLastWriteTimeUtc(recentArchive, now.AddDays(-3));  // 3 天内保留
        File.SetLastWriteTimeUtc(expiredArchive, now.AddDays(-10)); // 超过 7 天删除

        var removed = FileLog.CleanupExpiredLogs(ws.Root, retentionDays: 7, utcNow: now);
        Assert.Equal(1, removed);
        Assert.True(File.Exists(active));
        Assert.True(File.Exists(recentArchive));
        Assert.False(File.Exists(expiredArchive));
    }

    [Fact]
    public void P2_17_AppDatabase_BackupAndRebuildCorrupt_CreatesBackupAndRestoresHealthyDb()
    {
        using var ws = new TestWorkspace("p2-17-corrupt-recover");
        var dbPath = Path.Combine(ws.Root, "library.db");
        var db = AppDatabase.Open(dbPath, deferQuickCheck: true);
        Assert.True(db.RunQuickCheck(out _));

        // 模拟延后 quick_check 失败后的恢复链：备份原库并重建健康新库
        using var rebuilt = AppDatabase.BackupAndRebuildCorrupt(db);
        Assert.False(string.IsNullOrWhiteSpace(rebuilt.RecoveredFromCorruptionBackupPath));
        Assert.True(File.Exists(rebuilt.RecoveredFromCorruptionBackupPath!));
        Assert.True(rebuilt.RunQuickCheck(out var detail));
        Assert.Equal("ok", detail);
    }

    [Fact]
    public async Task P2_15_VirtualLibraryList_ReplaceProgressivelyAsync_EmitsReplaceAndAddWithoutReset()
    {
        var list = new VirtualLibraryList();
        var initial = Enumerable.Range(1, 50)
            .Select(i => new LibraryRow { Id = i, FilePath = $@"C:\old_{i}.ipa", FileName = $"old_{i}.ipa", Name = $"Old{i}" })
            .ToList();
        Assert.True(list.ReplaceAll(initial));

        var resets = 0;
        var replaces = 0;
        var adds = 0;
        list.CollectionChanged += (_, e) =>
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Reset) resets++;
            else if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Replace) replaces++;
            else if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add) adds++;
        };

        var target = Enumerable.Range(1, 300)
            .Select(i => new LibraryRow { Id = i + 1000, FilePath = $@"C:\new_{i}.ipa", FileName = $"new_{i}.ipa", Name = $"New{i}" })
            .ToList();
        var indexMap = new Dictionary<LibraryRow, int>(target.Count);
        for (var i = 0; i < target.Count; i++) indexMap[target[i]] = i;

        var prevCtx = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new SynchronizationContext());
        try
        {
            var ok = await list.ReplaceProgressivelyAsync(target, indexMap, TestContext.Current.CancellationToken);
            Assert.True(ok);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
        }

        Assert.Equal(0, resets);
        Assert.Equal(50, replaces);
        Assert.Equal(250, adds);
        Assert.Equal(300, list.Count);
        Assert.Same(target[0], list[0]);
        Assert.Same(target[299], list[299]);
        Assert.Equal(299, list.IndexOf(target[299]));
    }

    [Fact]
    public void P3_27_ManualEvictUnreferenced_ProtectsRecentWritesByMinAge()
    {
        using var ws = new TestWorkspace("p3-27-min-age");
        var dataDir = Path.Combine(ws.Root, "data");
        Directory.CreateDirectory(dataDir);
        var store = IconBlobStore.ForDirectory(dataDir);
        try
        {
            var samplePng = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1, 2, 3, 4 };
            Assert.True(store.PutIfAbsent("fresh_unreferenced", samplePng));

            var emptyRefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // 默认 10 分钟保护窗口：刚写入但尚未回写行引用的图标不会被并发淘汰误删
            var protectedRun = store.ManualEvictUnreferenced(emptyRefs);
            Assert.Equal(0, protectedRun.RemovedCount);
            Assert.NotNull(store.TryReadPng("fresh_unreferenced"));

            // 11 分钟后（超过保护窗口）：正常淘汰
            var expiredRun = store.ManualEvictUnreferenced(emptyRefs, minAgeMinutes: 10, utcNow: DateTime.UtcNow.AddMinutes(11));
            Assert.Equal(1, expiredRun.RemovedCount);
            Assert.Null(store.TryReadPng("fresh_unreferenced"));
        }
        finally
        {
            IconBlobStore.CloseDirectory(dataDir);
        }
    }

    [Fact]
    public async Task P3_25_LoadMissingIconsForWindow_ReleasesIconsOutsideActiveWindow()
    {
        using var ws = new TestWorkspace("p3-25-release-icons");
        var prevAllow = AppPaths.AllowDataDirectoryOverride;
        var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        AppPaths.AllowDataDirectoryOverride = true;
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
        try
        {
            var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root, pipeNameOverride: "");
            await vm.InitializeAsync();
            var rows = Enumerable.Range(1, 500)
                .Select(i => new PackageRow
                {
                    Id = i,
                    ScanRootId = 1,
                    FilePath = $@"C:\app_{i:D4}.ipa",
                    FileName = $"app_{i:D4}.ipa",
                    NormalizedPath = $@"c:\app_{i:D4}.ipa",
                    DisplayName = $"App {i:D4}",
                    BundleId = $"com.test.a{i:D4}",
                    IconKey = $"k_{i:D4}",
                    ExistsFlag = true,
                })
                .ToList();
            var syncMethod = typeof(MainViewModel).GetMethod(
                "SyncLibraryAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic,
                new[] { typeof(List<PackageRow>) })!;
            await (Task)syncMethod.Invoke(vm, new object[] { rows })!;

            var bmp = CreateFrozenBitmap(64, 64);
            vm.PutCachedIcon(vm.LibraryRows[0].IconKey!, bmp);
            vm.PutCachedIcon(vm.LibraryRows[450].IconKey!, bmp);

            // 先加载头部窗口：第 0 行命中缓存获得图标
            vm.LoadMissingIconsForWindow(0, 30);
            Assert.Same(bmp, vm.LibraryRows[0].Icon);

            // 滚动到尾部窗口（430..470，距离第 0 行超过 ±120 行缓冲）：第 0 行图标应自动释放，第 450 行命中缓存
            vm.LoadMissingIconsForWindow(430, 470);
            Assert.Null(vm.LibraryRows[0].Icon);
            Assert.Same(bmp, vm.LibraryRows[450].Icon);

            await vm.ShutdownAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevEnv);
            AppPaths.AllowDataDirectoryOverride = prevAllow;
        }
    }

    [Fact]
    public void SatelliteCliArgs_And_SatelliteLauncher_BuildAndParseConsistentContract()
    {
        var args = IdeviceShared.SatelliteCliArgs.BuildCommonArgs(
            language: "zh-CN",
            dataDirectory: @"L:\idg-test\data",
            writableRootDirectory: @"L:\idg-test",
            allowDataDirOverride: true,
            iosVersion: "6.1.3",
            product: "iPhone4,1");

        Assert.Equal("zh-CN", IdeviceShared.SatelliteCliArgs.TryGetOptionValue(args, IdeviceShared.SatelliteCliArgs.LangFlag));
        Assert.Equal(@"L:\idg-test\data", IdeviceShared.SatelliteCliArgs.TryGetOptionValue(args, IdeviceShared.SatelliteCliArgs.DataDirFlag));
        Assert.Equal(@"L:\idg-test", IdeviceShared.SatelliteCliArgs.TryGetOptionValue(args, IdeviceShared.SatelliteCliArgs.WritableRootFlag));
        Assert.Equal("6.1.3", IdeviceShared.SatelliteCliArgs.TryGetOptionValue(args, IdeviceShared.SatelliteCliArgs.IosVersionFlag));
        Assert.Equal("iPhone4,1", IdeviceShared.SatelliteCliArgs.TryGetOptionValue(args, IdeviceShared.SatelliteCliArgs.ProductFlag));
        Assert.True(IdeviceShared.SatelliteCliArgs.HasFlag(args, IdeviceShared.SatelliteCliArgs.AllowDataDirOverrideFlag));

        using var ws = new TestWorkspace("satellite-launcher-missing");
        var psi = IdeviceShared.SatelliteLauncher.BuildStartInfo(ws.Root, "MissingTool.exe", args);
        Assert.Equal(Path.Combine(ws.Root, "MissingTool.exe"), psi.FileName);
        Assert.Equal(ws.Root, psi.WorkingDirectory);
        Assert.False(psi.UseShellExecute);
        Assert.Equal(args.Count, psi.ArgumentList.Count);

        var res = IdeviceShared.SatelliteLauncher.Launch(ws.Root, "MissingTool.exe", args);
        Assert.Equal(IdeviceShared.SatelliteLaunchStatus.MissingExecutable, res.Status);
    }

    private static BitmapSource CreateFrozenBitmap(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bmp.Freeze();
        return bmp;
    }
}

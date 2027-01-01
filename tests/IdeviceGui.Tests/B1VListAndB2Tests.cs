using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows.Threading;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Groups;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// B1-VListAndB2 定向单测：渐进接管分块收紧/通知合流、B2-Preload 子段计时、
/// 无分组/非多选/根显示未变时的冗余 100k 扫描跳过、渐进接管期间预计算 JumpIndex 保留。
/// </summary>
[Trait("Category", "Unit")]
public sealed class B1VListAndB2Tests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T GetField<T>(MainViewModel vm, string name)
        => (T)typeof(MainViewModel).GetField(name, PrivateInstance)!.GetValue(vm)!;

    private static void SetField<T>(MainViewModel vm, string name, T value)
        => typeof(MainViewModel).GetField(name, PrivateInstance)!.SetValue(vm, value);

    private static LibraryRow NewRow(long id, string prefix)
        => new()
        {
            Id = id,
            FilePath = $@"C:\{prefix}_{id}.ipa",
            FileName = $"{prefix}_{id}.ipa",
            Name = $"{prefix}{id}",
        };

    private static PackageRow NewPackage(long id, int scanRootId = 0)
        => new()
        {
            Id = id,
            ScanRootId = scanRootId,
            FilePath = $@"C:\lib\app{id}.ipa",
            FileName = $"app{id}.ipa",
            NormalizedPath = $@"c:\lib\app{id}.ipa",
            DisplayName = $"App{id}",
            BundleId = $"com.test.app{id}",
            ExistsFlag = true,
        };

    private static void RunOnStaDispatcher(Func<Task> body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            var frame = new DispatcherFrame();
            async Task RunAsync()
            {
                try { await body(); }
                catch (Exception ex) { failure = ex; }
                finally { frame.Continue = false; }
            }
            dispatcher.BeginInvoke(new Action(() => _ = RunAsync()));
            Dispatcher.PushFrame(frame);
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    // ── 1. VirtualLibraryList 相位 2：收紧预算/上限、逐项 Add、属性通知合流 ──

    [Fact]
    public void VList_ProgressivePhase2_CoalescesPropertyNotifications_AndKeepsPerItemAddsCapped()
    {
        RunOnStaDispatcher(async () =>
        {
            Assert.InRange(VirtualLibraryList.ProgressiveChunkBudgetUs, 1, 2_000);
            Assert.InRange(VirtualLibraryList.ProgressiveMaxItemsPerChunk, 1, 256);

            var list = new VirtualLibraryList();
            var oldRows = Enumerable.Range(1, 3).Select(i => NewRow(i, "old")).ToList();
            Assert.True(list.ReplaceAll(oldRows));

            var target = Enumerable.Range(1, 300).Select(i => NewRow(1000 + i, "new")).ToList();
            var indexMap = target.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => x.i);

            var propNames = new List<string>();
            var countRaisedAfterAdds = -1;
            var adds = 0;
            var resets = 0;
            var singleItemAddsInOrder = true;
            var nextAddIndex = oldRows.Count;
            list.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is null) return;
                propNames.Add(e.PropertyName);
                if (e.PropertyName == nameof(VirtualLibraryList.Count))
                    countRaisedAfterAdds = adds;
            };
            list.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset)
                {
                    resets++;
                }
                else if (e.Action == NotifyCollectionChangedAction.Add)
                {
                    adds++;
                    if (e.NewItems is null || e.NewItems.Count != 1 || e.NewStartingIndex != nextAddIndex)
                        singleItemAddsInOrder = false;
                    nextAddIndex++;
                }
            };
            var chunkSizes = new List<int>();
            list.ProgressiveChunkCompleted += n => chunkSizes.Add(n);

            var ok = await list.ReplaceProgressivelyAsync(target, indexMap, TestContext.Current.CancellationToken);

            Assert.True(ok);
            Assert.Equal(300, list.Count);
            Assert.Same(target[^1], list[299]);
            Assert.Equal(297, adds);
            Assert.Equal(0, resets);
            Assert.True(singleItemAddsInOrder, "每个 Add 事件必须只带 1 项且起始序号连续（WPF 不支持 range Add）");
            Assert.Single(propNames, nameof(VirtualLibraryList.Count));
            Assert.Equal(297, countRaisedAfterAdds);
            Assert.Equal(2, propNames.Count(n => n == "Item[]")); // 阶段 1 收尾一次 + 阶段 2 全部完成一次
            Assert.NotEmpty(chunkSizes);
            Assert.Equal(297, chunkSizes.Sum());
            Assert.All(chunkSizes, n => Assert.InRange(n, 1, VirtualLibraryList.ProgressiveMaxItemsPerChunk));
        });
    }

    [Fact]
    public void VList_ProgressivePhase2_CancelledMidChunk_PublishesFinalCountOnceForExposedRows()
    {
        RunOnStaDispatcher(async () =>
        {
            var list = new VirtualLibraryList();
            var oldRows = Enumerable.Range(1, 4).Select(i => NewRow(i, "old")).ToList();
            Assert.True(list.ReplaceAll(oldRows));

            var target = Enumerable.Range(1, 400).Select(i => NewRow(2000 + i, "new")).ToList();
            var indexMap = target.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => x.i);

            using var cts = new CancellationTokenSource();
            var adds = 0;
            var countNotifications = 0;
            var countAtNotify = -1;
            list.CollectionChanged += (_, e) =>
            {
                if (e.Action != NotifyCollectionChangedAction.Add) return;
                adds++;
                if (adds == 10) cts.Cancel();
            };
            list.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName != nameof(VirtualLibraryList.Count)) return;
                countNotifications++;
                countAtNotify = list.Count;
            };

            var ok = await list.ReplaceProgressivelyAsync(target, indexMap, cts.Token);

            Assert.False(ok);
            Assert.InRange(list.Count, 10, 399);
            Assert.Equal(oldRows.Count + adds, list.Count);
            Assert.Equal(1, countNotifications);
            Assert.Equal(list.Count, countAtNotify);
        });
    }

    // ── 2. B2-Preload 子段计时返回结构 ──

    [Fact]
    public void SyncLibraryCoreAsync_ReturnsSubPhaseSplitTimings()
    {
        RunOnStaDispatcher(async () =>
        {
            using var ws = new TestWorkspace("b1-sync-split");
            var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
            var prevAllow = AppPaths.AllowDataDirectoryOverride;
            AppPaths.AllowDataDirectoryOverride = true;
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
            var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
            try
            {
                var rows = Enumerable.Range(1, 5).Select(i => NewPackage(i)).ToList();
                var method = typeof(MainViewModel).GetMethod("SyncLibraryCoreAsync", PrivateInstance)!;
                var task = (Task<MainViewModel.SyncCoreSplit>)method.Invoke(vm, new object[] { rows, false, false, false, false, false })!;
                var split = await task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                Assert.True(split.PrepareUs >= 0);
                Assert.True(split.AdoptUs >= 0);
                Assert.True(split.ReloadGroupsUs >= 0);
                Assert.Equal(0, split.CaptureUs); // 小库走同步 RefreshLibraryRows，不进入后台 capture/rebuild 分支
                Assert.True(split.RebuildUs >= 0);
                Assert.Equal(5, vm.LibraryRows.Count);
            }
            finally
            {
                vm.DetachAppEvents();
                Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevEnv);
                AppPaths.AllowDataDirectoryOverride = prevAllow;
            }
        });
    }

    // ── 3. 无分组 / 非多选 / 根显示未变时的冗余扫描跳过 ──

    [Fact]
    public void GroupStore_Resolve_WithNoGroups_ReturnsEmptyResult()
    {
        var file = new GroupFile();
        var rows = Enumerable.Range(1, 50).Select(i => NewRow(i, "r")).ToList();

        var result = GroupStore.Resolve(file, rows);

        Assert.False(result.Changed);
        Assert.Empty(result.RowIds);
    }

    [Fact]
    public void ReloadGroupsAsync_NoGroups_SkipsRowsFactory_AndWithGroupsInvokesIt()
    {
        RunOnStaDispatcher(async () =>
        {
            using var ws = new TestWorkspace("b1-groups-reload");
            var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
            var prevAllow = AppPaths.AllowDataDirectoryOverride;
            AppPaths.AllowDataDirectoryOverride = true;
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
            var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
            try
            {
                var rows = new List<LibraryRow> { NewRow(1, "alpha"), NewRow(2, "beta") };
                var factoryCalls = 0;
                Func<IReadOnlyList<LibraryRow>> factory = () =>
                {
                    factoryCalls++;
                    return rows;
                };
                var method = typeof(MainViewModel).GetMethod("ReloadGroupsAsync", PrivateInstance)!;

                await ((Task)method.Invoke(vm, new object[] { factory, false })!)
                    .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.Equal(0, factoryCalls);
                Assert.Single(vm.GroupFilterOptions);
                Assert.Equal(Strings.Main_Group_All, vm.GroupFilterOptions[0].Name);

                var file = new GroupFile
                {
                    Groups =
                    {
                        new UserGroup
                        {
                            Name = "G",
                            Members = { GroupStore.FromRow(rows[0]) },
                        },
                    },
                };
                Assert.True(GroupStore.Save(file, ws.Root, out var error));
                Assert.Null(error);

                await ((Task)method.Invoke(vm, new object[] { factory, false })!)
                    .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
                Assert.Equal(1, factoryCalls);
                Assert.Contains(vm.GroupFilterOptions, o => o.Name == "G" && o.IsSelectable);
            }
            finally
            {
                vm.DetachAppEvents();
                Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevEnv);
                AppPaths.AllowDataDirectoryOverride = prevAllow;
            }
        });
    }

    [Fact]
    public void RecountMultiSelected_SkipsScanWhenNotInMultiSelectAndCountZero()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var view = GetField<LibraryView>(vm, "_libraryView");
            view.ReplaceAll(new List<PackageRow> { NewPackage(1) });
            var row = view.AllFiles.First();
            row.IsMultiSelected = true; // 模拟非多选模式下的陈旧勾选标记：早退路径不应扫描并计入

            var recount = typeof(MainViewModel).GetMethod("RecountMultiSelected", PrivateInstance)!;
            recount.Invoke(vm, null);
            Assert.Equal(0, vm.MultiSelectedCount);

            SetField(vm, "_isMultiSelectMode", true);
            recount.Invoke(vm, null);
            Assert.Equal(1, vm.MultiSelectedCount);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public void RootDisplay_ApplyAndRebuild_SkipFullRowScanWhenNotDirtyOrUnchanged()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var view = GetField<LibraryView>(vm, "_libraryView");
            view.ReplaceAll(new List<PackageRow> { NewPackage(1, scanRootId: 7) });
            var row = view.AllFiles.First();
            const string rootPath = @"C:\root-one";
            var scanRoots = GetField<List<ScanRootRow>>(vm, "_scanRoots");
            scanRoots.Add(new ScanRootRow { Id = 7, Path = rootPath, Enabled = true });
            SetField(vm, "_rootNumbers", new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                [ScanRootNumbers.Normalize(rootPath)] = 1,
            });
            var rebuild = typeof(MainViewModel).GetMethod("RebuildRootDisplay", PrivateInstance)!;
            var apply = typeof(MainViewModel).GetMethod("ApplyRootDisplayToRows", PrivateInstance)!;

            rebuild.Invoke(vm, null);
            Assert.Equal(rootPath, row.RootPath);
            Assert.Equal(ScanRootNumbers.Label(1), row.RootLabel);
            Assert.False(GetField<bool>(vm, "_rootDisplayDirty"));

            // 根集合/编号未变且 dirty=false：两者均不应遍历改写行
            row.RootPath = "SENTINEL";
            row.RootLabel = "SENTINEL";
            rebuild.Invoke(vm, null);
            Assert.Equal("SENTINEL", row.RootPath);
            apply.Invoke(vm, null);
            Assert.Equal("SENTINEL", row.RootPath);

            // dirty=true 时 ApplyRootDisplayToRows 必须恢复下发
            SetField(vm, "_rootDisplayDirty", true);
            apply.Invoke(vm, null);
            Assert.Equal(rootPath, row.RootPath);
            Assert.Equal(ScanRootNumbers.Label(1), row.RootLabel);

            // 根集合实际变更时 RebuildRootDisplay 必须重建并重新下发
            row.RootPath = "SENTINEL2";
            scanRoots.Add(new ScanRootRow { Id = 8, Path = @"C:\root-two", Enabled = true });
            rebuild.Invoke(vm, null);
            Assert.Equal(rootPath, row.RootPath);

            // 仅编号映射变化（根集合不变）也必须重算 RootN 标签
            SetField(vm, "_rootNumbers", new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                [ScanRootNumbers.Normalize(rootPath)] = 2,
            });
            rebuild.Invoke(vm, null);
            Assert.Equal(ScanRootNumbers.Label(2), row.RootLabel);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── 4. 渐进接管期间 _precomputedJump* 保留至任务真正完成 ──

    [Fact]
    public void ProgressiveTakeover_KeepsPrecomputedJumpIndexUntilTaskCompletes_ThenClears()
    {
        RunOnStaDispatcher(async () =>
        {
            using var ws = new TestWorkspace("b1-progressive-jump");
            var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
            var prevAllow = AppPaths.AllowDataDirectoryOverride;
            AppPaths.AllowDataDirectoryOverride = true;
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
            var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
            try
            {
                var view = GetField<LibraryView>(vm, "_libraryView");
                var list = GetField<VirtualLibraryList>(vm, "_libraryRows");
                var packages = Enumerable.Range(1, 600).Select(i => new PackageRow
                {
                    Id = i,
                    ScanRootId = 1,
                    FilePath = $@"C:\p\{i:D3}.ipa",
                    FileName = $"{i:D3}.ipa",
                    NormalizedPath = $@"c:\p\{i:D3}.ipa",
                    DisplayName = $"AApp {i:D3}",
                    BundleId = $"com.test.unique{i:D3}",
                    AppSize = 10_000 - i,
                    ExistsFlag = true,
                }).ToList();
                view.ReplaceAll(packages);
                var allRows = view.Rows.ToList();
                Assert.Equal(600, allRows.Count);
                var oldRows = allRows.Take(5).ToList();
                var oldMap = oldRows.Select((r, i) => (r, i)).ToDictionary(x => x.r, x => x.i);
                list.ReplaceAll(oldRows, oldMap);

                var buildInput = view.CaptureBackgroundBuildInput();
                var version = GetField<int>(vm, "_libraryOperateVersion") + 1;
                SetField(vm, "_libraryOperateVersion", version);
                var runMethod = typeof(MainViewModel).GetMethod("RunBackgroundLibraryRebuildAsync", PrivateInstance)!;
                var runTask = (Task)runMethod.Invoke(vm, new object?[]
                {
                    version, "test", 0d, Stopwatch.GetTimestamp(), buildInput, false, CancellationToken.None, true, null, (long?)null, false, (Action<long>?)null,
                })!;
                await runTask.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

                // 渐进窗口内：任务尚未完成、只暴露了首批行，但预计算索引仍在
                Assert.InRange(list.Count, 1, 599);
                Assert.NotNull(GetField<int[]?>(vm, "_precomputedJumpCounts"));
                Assert.NotNull(GetField<int[]?>(vm, "_precomputedJumpFirstIndices"));

                // 模拟此刻点字母桶：应走预计算快路径而非 UI 全表扫描
                SetField(vm, "_jumpIndexDirty", true);
                var counts = new int[AlphabetBuckets.BucketCount];
                var firsts = new int[AlphabetBuckets.BucketCount];
                vm.EnsureJumpIndexFreshIfNeeded(counts, firsts);
                Assert.Equal(600, counts.Sum());
                Assert.False(GetField<bool>(vm, "_jumpIndexDirty"));

                var deadline = DateTime.UtcNow.AddSeconds(10);
                while (list.Count < 600 && DateTime.UtcNow < deadline)
                    await Task.Delay(5, TestContext.Current.CancellationToken);
                Assert.Equal(600, list.Count);

                while (GetField<int[]?>(vm, "_precomputedJumpCounts") is not null && DateTime.UtcNow < deadline)
                    await Task.Delay(5, TestContext.Current.CancellationToken);
                Assert.Null(GetField<int[]?>(vm, "_precomputedJumpCounts"));
                Assert.Null(GetField<int[]?>(vm, "_precomputedJumpFirstIndices"));
            }
            finally
            {
                vm.DetachAppEvents();
                Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevEnv);
                AppPaths.AllowDataDirectoryOverride = prevAllow;
            }
        });
    }
}
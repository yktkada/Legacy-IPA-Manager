using System.IO;
using System.Reflection;
using System.Threading;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Xunit;
using IdeviceShared;

namespace IdeviceGui.Tests;

/// <summary>B4-GuiInteractions：多选切换/拖拽复用、大库批次异步上屏与按行根显示回归。</summary>
[Trait("Category", "Unit")]
public sealed class B4GuiInteractionsTests
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T GetField<T>(object target, string name)
        => (T)target.GetType().GetField(name, PrivateInstance)!.GetValue(target)!;

    private static void InvokeRefreshLibraryRows(MainViewModel vm)
        => typeof(MainViewModel).GetMethod("RefreshLibraryRows", PrivateInstance)!.Invoke(vm, new object[] { true });

    private static List<LibraryRow> InvokeGetInstallRows(MainViewModel vm)
        => (List<LibraryRow>)typeof(MainViewModel).GetMethod("GetInstallRows", PrivateInstance)!.Invoke(vm, null)!;

    private static PackageRow MakePackage(int id, string name, string bundleId, int scanRootId = 0, string? filePath = null)
    {
        var path = filePath ?? $@"C:\b4\root\{name}_{id}.ipa";
        return new PackageRow
        {
            Id = id,
            ScanRootId = scanRootId,
            FilePath = path,
            FileName = Path.GetFileName(path),
            NormalizedPath = path.ToLowerInvariant(),
            DisplayName = name,
            BundleId = bundleId,
            Version = "1.0.0",
            MinOs = "6.0",
            DeviceFamily = "1,2",
            Arch = "armv7",
            ParseState = ParseStates.Ok,
            ExistsFlag = true,
        };
    }

    private static List<PackageRow> MakePackages(int count)
    {
        var list = new List<PackageRow>(count);
        for (var i = 0; i < count; i++)
            list.Add(MakePackage(i + 1, $"App {i:D4}", $"com.b4.pkg{i:D4}"));
        return list;
    }

    private sealed class ImmediateUiTimer : IUiTimer
    {
        public IDisposable ScheduleOnce(TimeSpan delay, Action callback) => new NoopDisposable();

        private sealed class NoopDisposable : IDisposable
        {
            public void Dispose() { }
        }
    }

    private sealed class TestSyncContext : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state)
            => ThreadPool.QueueUserWorkItem(_ => d(state));
    }

    [Fact]
    public void ToggleMultiSelectMode_大库进入不重建_仅选中可见行退出也不重建()
    {
        var prevCtx = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new TestSyncContext());
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), uiTimer: new ImmediateUiTimer());
        try
        {
            var lv = GetField<LibraryView>(vm, "_libraryView");
            lv.ReplaceAll(MakePackages(2_500));
            InvokeRefreshLibraryRows(vm);
            var rowsBefore = vm.LibraryRows.Count;
            Assert.True(rowsBefore > MainViewModel.InteractiveOverlayThreshold);

            var rebuildCount = 0;
            vm.LibraryRebuildCompleted += (_, _) => Interlocked.Increment(ref rebuildCount);

            vm.ToggleMultiSelectMode();
            Assert.True(vm.IsMultiSelectMode);
            Assert.False(vm.IsOperatingLibrary);
            Assert.Equal(0, rebuildCount);
            Assert.Equal(rowsBefore, vm.LibraryRows.Count);

            var first = vm.LibraryRows.First(r => !r.IsGroup);
            Assert.True(vm.ToggleLibraryMultiSelect(first));
            Assert.True(first.IsMultiSelected);
            Assert.False(vm.IsOperatingLibrary);
            Assert.Equal(0, rebuildCount);

            vm.ToggleMultiSelectMode();
            Assert.False(vm.IsMultiSelectMode);
            Assert.False(first.IsMultiSelected);
            Assert.Equal(0, vm.MultiSelectedCount);
            Assert.False(vm.IsOperatingLibrary);
            Assert.Equal(0, rebuildCount);
            Assert.Equal(rowsBefore, vm.LibraryRows.Count);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public void ToggleMultiSelectMode_退出时仅有隐藏追加行才触发重建并移除追加行与分隔线()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var lv = GetField<LibraryView>(vm, "_libraryView");
            lv.ReplaceAll(new[]
            {
                MakePackage(1, "Keep App", "com.b4.keep"),
                MakePackage(2, "Hidden App", "com.b4.hidden"),
            });
            InvokeRefreshLibraryRows(vm);

            vm.ToggleMultiSelectMode();
            var hidden = vm.LibraryRows.Single(r => r.BundleId == "com.b4.hidden");
            Assert.True(vm.ToggleLibraryMultiSelect(hidden));

            lv.SearchText = "Keep";
            InvokeRefreshLibraryRows(vm);
            Assert.Contains(vm.LibraryRows, r => r.IsAppendedSeparator);
            Assert.Same(hidden, vm.LibraryRows[^1]);

            // 仍在多选模式：纯清空选择（Ctrl+Z 等）若有隐藏追加行也必须重建移除
            var visible = vm.LibraryRows.Single(r => r.BundleId == "com.b4.keep");
            Assert.True(vm.ToggleLibraryMultiSelect(visible));
            var sources = new List<string>();
            vm.LibraryRebuildCompleted += (src, _) => sources.Add(src);
            vm.ClearMultiSelection();
            Assert.Equal(new[] { "multiselect" }, sources);
            Assert.DoesNotContain(vm.LibraryRows, r => r.IsAppendedSeparator);
            Assert.False(hidden.IsMultiSelected);
            Assert.Equal(0, vm.MultiSelectedCount);

            // 重新构造隐藏追加行后退出多选模式 → 触发一次重建并清理
            Assert.True(vm.ToggleLibraryMultiSelect(hidden));
            // 选中隐藏行本身不重建（下次筛选/刷新时自然追加到末尾）；这里手动立即刷新以构造追加行
            InvokeRefreshLibraryRows(vm);
            Assert.Contains(vm.LibraryRows, r => r.IsAppendedSeparator);
            sources.Clear();
            vm.ToggleMultiSelectMode();
            Assert.False(vm.IsMultiSelectMode);
            Assert.Equal(new[] { "multiselect" }, sources);
            Assert.DoesNotContain(vm.LibraryRows, r => r.IsAppendedSeparator);
            Assert.DoesNotContain(vm.LibraryRows, r => ReferenceEquals(r, hidden));
            Assert.False(hidden.IsMultiSelected);
            Assert.Equal(0, vm.MultiSelectedCount);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public void BeginDragSelection_有分组行时复用可见索引_零选中不扫描基线_组折叠后缓存回退并复用()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var lv = GetField<LibraryView>(vm, "_libraryView");
            lv.BundleMode = LibraryBundleDisplayMode.Collapsed;
            lv.ReplaceAll(new[]
            {
                MakePackage(1, "Alpha One", "com.b4.group"),
                MakePackage(2, "Alpha Two", "com.b4.group"),
                MakePackage(3, "Beta", "com.b4.solo"),
            });
            InvokeRefreshLibraryRows(vm);
            var groupRow = vm.LibraryRows.Single(r => r.IsGroup);
            Assert.True(groupRow.IsCollapsed);
            var visibleCache = GetField<IReadOnlyList<LibraryRow>>(vm, "_visibleFilteredRows");
            var visibleIndexCache = GetField<Dictionary<LibraryRow, int>>(vm, "_visibleRowIndexByRow");
            var solo = vm.LibraryRows.Single(r => r.BundleId == "com.b4.solo");

            vm.ToggleMultiSelectMode();
            Assert.True(vm.BeginDragSelection(solo));
            // 有分组行（LibraryRows 含组行，行数不等于可见缓存）：仍复用可见缓存，不再每次起手全量重建
            Assert.Same(visibleCache, GetField<IReadOnlyList<LibraryRow>>(vm, "_dragScopeRows"));
            Assert.Same(visibleIndexCache, GetField<Dictionary<LibraryRow, int>>(vm, "_dragScopeIndexByRow"));
            Assert.Empty(GetField<HashSet<LibraryRow>>(vm, "_dragBaseSelection"));

            // 已有可见选中行时，基线集合只含已选行；scope 仍复用缓存
            Assert.True(vm.ToggleLibraryMultiSelect(solo));
            Assert.True(vm.BeginDragSelection(solo));
            var baseline = GetField<HashSet<LibraryRow>>(vm, "_dragBaseSelection");
            Assert.Single(baseline);
            Assert.Contains(solo, baseline);
            Assert.Same(visibleCache, GetField<IReadOnlyList<LibraryRow>>(vm, "_dragScopeRows"));

            // 退出多选（无追加行不重建）→ 组折叠快路径改变行序列并使可见缓存失效 → 进入多选（不重建）
            vm.ToggleMultiSelectMode();
            Assert.False(solo.IsMultiSelected);
            vm.ToggleLibraryGroup(groupRow);
            Assert.False(groupRow.IsCollapsed);
            Assert.Contains(vm.LibraryRows, r => r.BundleId == "com.b4.group");
            vm.ToggleMultiSelectMode();

            var expandedMember = vm.LibraryRows.First(r => !r.IsGroup && r.BundleId == "com.b4.group");
            Assert.True(vm.BeginDragSelection(expandedMember));
            var fallbackScope = GetField<IReadOnlyList<LibraryRow>>(vm, "_dragScopeRows");
            var fallbackIndex = GetField<Dictionary<LibraryRow, int>>(vm, "_dragScopeIndexByRow");
            Assert.NotSame(visibleCache, fallbackScope);
            Assert.NotSame(visibleIndexCache, fallbackIndex);
            Assert.DoesNotContain(groupRow, fallbackScope);
            Assert.Contains(vm.LibraryRows.Single(r => r.BundleId == "com.b4.group" && r.Id == 2), fallbackScope);
            Assert.Equal(3, fallbackScope.Count);

            // 第二次起手（组折叠后可见缓存仍脏）复用 fallback 缓存，不重新构建
            Assert.True(vm.BeginDragSelection(solo));
            Assert.Same(fallbackScope, GetField<IReadOnlyList<LibraryRow>>(vm, "_dragScopeRows"));
            Assert.Same(fallbackIndex, GetField<Dictionary<LibraryRow, int>>(vm, "_dragScopeIndexByRow"));

            // 跨组边界拖拽语义与旧实现一致：从展开组首成员拖到 solo 选中三个文件行，跳过组行
            Assert.True(vm.BeginDragSelection(expandedMember));
            vm.SelectDragRange(expandedMember, solo);
            Assert.All(fallbackScope, r => Assert.True(r.IsMultiSelected));
            Assert.False(groupRow.IsMultiSelected);
            Assert.Equal(3, vm.MultiSelectedCount);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public void ToggleLibraryGroup_展开后进入多选_全选与单击回退当前可见行且不误重建()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var lv = GetField<LibraryView>(vm, "_libraryView");
            lv.BundleMode = LibraryBundleDisplayMode.Collapsed;
            lv.ReplaceAll(new[]
            {
                MakePackage(1, "Alpha One", "com.b4.group"),
                MakePackage(2, "Alpha Two", "com.b4.group"),
                MakePackage(3, "Beta", "com.b4.solo"),
            });
            InvokeRefreshLibraryRows(vm);
            var groupRow = vm.LibraryRows.Single(r => r.IsGroup);
            Assert.True(groupRow.IsCollapsed);

            // 双击展开走组折叠快路径（可见缓存失效），随后进入多选不再重建
            vm.ToggleLibraryGroup(groupRow);
            Assert.False(groupRow.IsCollapsed);
            vm.ToggleMultiSelectMode();
            Assert.True(vm.IsMultiSelectMode);

            var sources = new List<string>();
            vm.LibraryRebuildCompleted += (src, _) => sources.Add(src);
            var expandedMember = vm.LibraryRows.Single(r => r.Id == 2);

            // 单击新展开成员选中再取消：属于当前可见行，应原地清色而非误触发全量重建
            Assert.True(vm.ToggleLibraryMultiSelect(expandedMember));
            Assert.True(expandedMember.IsMultiSelected);
            Assert.Equal(1, vm.MultiSelectedCount);
            Assert.True(vm.ToggleLibraryMultiSelect(expandedMember));
            Assert.False(expandedMember.IsMultiSelected);
            Assert.Equal(0, vm.MultiSelectedCount);
            Assert.Empty(sources);

            // 全选必须覆盖刚展开的组成员，不能漏选
            vm.SelectAllVisibleLibraryRows();
            var selectedIds = vm.LibraryRows.Where(r => !r.IsGroup && r.IsMultiSelected).Select(r => r.Id).OrderBy(x => x).ToArray();
            Assert.Equal(new long[] { 1, 2, 3 }, selectedIds);
            Assert.Equal(3, vm.MultiSelectedCount);
            Assert.False(groupRow.IsMultiSelected);
            Assert.Equal(new long[] { 1, 2, 3 }, InvokeGetInstallRows(vm).Select(r => r.Id).OrderBy(x => x).ToArray());
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public void ToggleLibraryGroup_折叠后进入多选_全选与GetInstallRows不包含隐藏成员()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var lv = GetField<LibraryView>(vm, "_libraryView");
            lv.BundleMode = LibraryBundleDisplayMode.Collapsed;
            lv.ReplaceAll(new[]
            {
                MakePackage(1, "Alpha One", "com.b4.group"),
                MakePackage(2, "Alpha Two", "com.b4.group"),
                MakePackage(3, "Beta", "com.b4.solo"),
            });
            InvokeRefreshLibraryRows(vm);
            var groupRow = vm.LibraryRows.Single(r => r.IsGroup);
            Assert.True(groupRow.IsCollapsed);

            // 先展开并完整重建，让可见缓存包含组成员；再折叠走快路径，使缓存保留已隐藏成员（过期）
            vm.ToggleLibraryGroup(groupRow);
            Assert.False(groupRow.IsCollapsed);
            InvokeRefreshLibraryRows(vm);
            vm.ToggleLibraryGroup(groupRow);
            Assert.True(groupRow.IsCollapsed);
            Assert.DoesNotContain(vm.LibraryRows, r => r.Id == 1 || r.Id == 2);

            vm.ToggleMultiSelectMode();
            vm.SelectAllVisibleLibraryRows();

            var selectedIds = vm.LibraryRows.Where(r => !r.IsGroup && r.IsMultiSelected).Select(r => r.Id).OrderBy(x => x).ToArray();
            Assert.Equal(new long[] { 3 }, selectedIds);
            Assert.Equal(1, vm.MultiSelectedCount);
            Assert.False(lv.AllFiles.Single(r => r.Id == 1).IsMultiSelected);
            Assert.False(lv.AllFiles.Single(r => r.Id == 2).IsMultiSelected);
            Assert.Equal(new long[] { 3 }, InvokeGetInstallRows(vm).Select(r => r.Id).OrderBy(x => x).ToArray());
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task ApplyBatchRows_大库走异步重建阈值_仅新增行下发根显示_小库保持同步()
    {
        var prevCtx = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(new TestSyncContext());
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), uiTimer: new ImmediateUiTimer());
        try
        {
            var lv = GetField<LibraryView>(vm, "_libraryView");
            var packages = MakePackages(2_001);
            foreach (var p in packages) p.ScanRootId = 7;
            lv.ReplaceAll(packages);

            const string rootPath = @"C:\b4-root";
            var scanRoots = GetField<List<ScanRootRow>>(vm, "_scanRoots");
            scanRoots.Add(new ScanRootRow { Id = 7, Path = rootPath, Enabled = true });
            typeof(MainViewModel).GetField("_rootNumbers", PrivateInstance)!.SetValue(
                vm, new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                {
                    [ScanRootNumbers.Normalize(rootPath)] = 1,
                });
            typeof(MainViewModel).GetMethod("RebuildRootDisplay", PrivateInstance)!.Invoke(vm, null);
            var existing = lv.AllFiles.First();
            Assert.Equal(rootPath, existing.RootPath);

            // 根映射未变时不得因批次上屏整表重扫：给已有行打哨兵，验证它保持不变而新行单独下发根显示
            existing.RootPath = "SENTINEL";
            existing.RootLabel = "SENTINEL";

            var batchCompleted = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            vm.LibraryRebuildCompleted += (src, count) =>
            {
                if (src == "batch") batchCompleted.TrySetResult(count);
            };

            vm.ApplyBatchRowsForTest(new[] { MakePackage(99_999, "Fresh", "com.b4.fresh", scanRootId: 7) });
            Assert.True(vm.IsOperatingLibrary);
            var completed = await batchCompleted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(completed >= 2_002);
            var deadline = DateTime.UtcNow.AddSeconds(5);
            while (vm.IsOperatingLibrary && DateTime.UtcNow < deadline)
                await Task.Delay(10, TestContext.Current.CancellationToken);
            Assert.False(vm.IsOperatingLibrary);
            var freshRow = vm.LibraryRows.Single(r => r.Id == 99_999);
            Assert.Equal(rootPath, freshRow.RootPath);
            Assert.Equal(ScanRootNumbers.Label(1), freshRow.RootLabel);
            Assert.Equal("SENTINEL", existing.RootPath);
            Assert.Equal("SENTINEL", existing.RootLabel);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(prevCtx);
            vm.DetachAppEvents();
        }
    }
}
using System.IO;
using System.Reflection;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>Dev-2：MainViewModel 拆分回归与 P2-02 / P2-03 / P2-04 / P2-07 / P3-03 修复验证。</summary>
[Collection("ProcessEnv")]
[Trait("Category", "Unit")]
public sealed class Dev2MainViewModelP2FixTests
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T GetField<T>(object target, string name)
        => (T)target.GetType().GetField(name, PrivateInstance)!.GetValue(target)!;

    private static void SetField<T>(object target, string name, T value)
        => target.GetType().GetField(name, PrivateInstance)!.SetValue(target, value);

    private static void InvokeRefreshLibraryRows(MainViewModel vm)
    {
        var method = typeof(MainViewModel).GetMethod("RefreshLibraryRows", PrivateInstance)!;
        method.Invoke(vm, new object[] { true });
    }

    // ── P2-02：实时标记缺失行后显式通知视图，高级筛选（状态列）与计数立即重算 ──

    [Fact]
    public async Task P2_02_MarkRowMissingIfReachable_NotifiesRowStateChangedAndRecountsImmediately()
    {
        using var ws = new TestWorkspace("dev2-p2-02");
        var dir = ws.Full("lib");
        Directory.CreateDirectory(dir);
        var missingPath = Path.Combine(dir, "gone.ipa");
        Assert.False(File.Exists(missingPath));

        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
        try
        {
            vm.LibraryViewForTest.ReplaceAll(
            [
                new PackageRow
                {
                    Id = 1, FilePath = missingPath, FileName = "gone.ipa", DisplayName = "Gone",
                    BundleId = "com.test.gone", Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true,
                },
            ]);
            InvokeRefreshLibraryRows(vm);

            var row = Assert.Single(vm.LibraryRows);
            Assert.True(row.ExistsFlag);
            Assert.Equal(0, vm.LibraryViewForTest.LastCounts.Missing);

            vm.MarkRowMissingIfReachable(row);

            await TestWait.UntilAsync(
                () => !row.ExistsFlag && vm.LibraryViewForTest.LastCounts.Missing == 1,
                () => $"ExistsFlag={row.ExistsFlag} Missing={vm.LibraryViewForTest.LastCounts.Missing}",
                timeoutMs: 15000);

            Assert.False(row.ExistsFlag);
            Assert.Equal(1, vm.LibraryViewForTest.LastCounts.Missing);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── P2-03：完整索引映射与过期索引安全回退（释放图标优先 _fullRowIndexByRow，过期/未命中时回退 _visibleRowIndexByRow 或 IndexOf） ──

    [Fact]
    public void P2_03_ReleaseIconsOutsideWindow_PrefersFullRowIndexAndFallsBackWhenStale()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
        try
        {
            var rows = Enumerable.Range(0, 400)
                .Select(i => new LibraryRow { Id = i + 1, Name = $"Row{i}", Icon = new object() })
                .ToList();
            var indexMap = new Dictionary<LibraryRow, int>(rows.Count);
            for (var i = 0; i < rows.Count; i++) indexMap[rows[i]] = i;

            var backing = GetField<VirtualLibraryList>(vm, "_libraryRows");
            backing.ReplaceAll(rows, indexMap);
            SetField<Dictionary<LibraryRow, int>?>(vm, "_fullRowIndexByRow", indexMap);

            var withIcons = GetField<HashSet<LibraryRow>>(vm, "_rowsWithAssignedIcon");
            var near = rows[5];
            var far = rows[300];
            withIcons.Add(near);
            withIcons.Add(far);

            var release = typeof(MainViewModel).GetMethod("ReleaseIconsOutsideWindow", PrivateInstance)!;
            release.Invoke(vm, new object[] { 0, 10 });

            Assert.NotNull(near.Icon);
            Assert.Null(far.Icon);
            Assert.Contains(near, withIcons);
            Assert.DoesNotContain(far, withIcons);

            // 索引表过期（指向别的行）时必须校验引用并回退真实位置，仍释放窗口外的行
            var far2 = rows[320];
            far2.Icon = new object();
            withIcons.Add(far2);
            var staleMap = new Dictionary<LibraryRow, int>(indexMap) { [far2] = 1 };
            SetField<Dictionary<LibraryRow, int>?>(vm, "_fullRowIndexByRow", staleMap);

            release.Invoke(vm, new object[] { 0, 10 });

            Assert.Null(far2.Icon);
            Assert.DoesNotContain(far2, withIcons);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── P2-04：关窗布局/列保存纳入设置写入串行链；超时后跳过 Flush 且连接不 Dispose ──

    [Fact]
    public async Task P2_04_SaveCloseLayoutAndColumns_SerializesOnSettingsWriteChain()
    {
        using var ws = new TestWorkspace("dev2-p2-04-chain");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            SetField(vm, "_settingsWriteTask", gate.Task);

            var pending = GetField<List<MainViewModel.PendingSettingWrite>>(vm, "_pendingSettingsWrites");
            pending.Add(new("Test.CloseFlush.Key", "flushed", 0));

            var flushTask = vm.FlushSettingsAsync();
            var layout = new LayoutState(new[] { 50d, 25d, 25d }, false, 480d);
            var columns = LibraryColumns.DefaultStates;
            var closeTask = vm.SaveCloseLayoutAndColumnsAsync(layout, columns);

            // 前序写入未放行：设置与布局/列都不能提前写库
            Assert.Null(SettingsStore.GetString(db, "Test.CloseFlush.Key"));
            Assert.Null(SettingsStore.GetString(db, LayoutStore.ColumnsKey));
            Assert.Null(SettingsStore.GetString(db, LibraryColumns.GridColumnsKey));

            gate.SetResult();
            await Task.WhenAll(flushTask, closeTask).WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            Assert.Equal("flushed", SettingsStore.GetString(db, "Test.CloseFlush.Key"));
            Assert.Equal(LayoutStore.FormatColumns(layout.Columns), SettingsStore.GetString(db, LayoutStore.ColumnsKey));
            Assert.Equal("false", SettingsStore.GetString(db, LayoutStore.LogHiddenKey));
            Assert.Equal(LibraryColumns.Serialize(columns), SettingsStore.GetString(db, LibraryColumns.GridColumnsKey));
        }
        finally
        {
            gate.TrySetResult();
            SetField<AppDatabase?>(vm, "_db", null);
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task P2_04_ShutdownAfterIncompleteMark_SkipsPendingFlushAndKeepsConnectionOpen()
    {
        using var ws = new TestWorkspace("dev2-p2-04-incomplete");
        var dbPath = ws.Full("library.db");
        var db = AppDatabase.Open(dbPath);
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            var pending = GetField<List<MainViewModel.PendingSettingWrite>>(vm, "_pendingSettingsWrites");
            pending.Add(new("Test.Close.PendingKey", "must-not-flush", 0));

            vm.MarkSettingsWriteIncompleteForClosing();
            await vm.ShutdownAsync(_ => { }, TimeSpan.FromSeconds(15));

            Assert.True(vm.IsShutdownCompletedForTest);
            Assert.True(vm.HasShutdownIncompleteForTest);
            // 超时后跳过后续 Flush，且连接未 Dispose 仍可使用
            Assert.Null(SettingsStore.GetString(db, "Test.Close.PendingKey"));
            Assert.True(db.RunQuickCheck(out _));
        }
        finally
        {
            SetField<AppDatabase?>(vm, "_db", null);
            vm.DetachAppEvents();
            db.Dispose();
        }
    }

    // ── P2-07：删除扫描根且仍有其它根时，立即从界面同步移除该根的行 ──────────

    [Fact]
    public async Task P2_07_DeleteScanRootAsync_WithOtherRootsRemaining_RemovesDeletedRootRowsImmediately()
    {
        using var ws = new TestWorkspace("dev2-p2-07");
        var prevData = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
        try
        {
            var dirA = Path.Combine(ws.Root, "rootA");
            var dirB = Path.Combine(ws.Root, "rootB");
            Directory.CreateDirectory(dirA);
            Directory.CreateDirectory(dirB);

            var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root, pipeNameOverride: "");
            try
            {
                await vm.OpenDatabaseForTestAsync();
                var db = vm.DatabaseForTest!;
                var rootA = ScanRootStore.Add(db, dirA).Row!;
                var rootB = ScanRootStore.Add(db, dirB).Row!;

                PackageStore.Save(db,
                [
                    new PackageRow
                    {
                        ScanRootId = rootA.Id,
                        FilePath = Path.Combine(dirA, "a.ipa"), FileName = "a.ipa", NormalizedPath = Path.Combine(dirA, "a.ipa"),
                        BundleId = "com.test.a", DisplayName = "App A", Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true,
                    },
                    new PackageRow
                    {
                        ScanRootId = rootB.Id,
                        FilePath = Path.Combine(dirB, "b.ipa"), FileName = "b.ipa", NormalizedPath = Path.Combine(dirB, "b.ipa"),
                        BundleId = "com.test.b", DisplayName = "App B", Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true,
                    },
                ]);

                var seeded = PackageStore.LoadAll(db);
                Assert.Equal(2, seeded.Count);
                vm.LibraryViewForTest.ReplaceAll(seeded);
                InvokeRefreshLibraryRows(vm);
                Assert.Contains(vm.LibraryRows, r => r.ScanRootId == rootA.Id);
                Assert.Contains(vm.LibraryRows, r => r.ScanRootId == rootB.Id);

                var (ok, err) = await vm.DeleteScanRootAsync(rootA);
                Assert.True(ok, err);

                // 删除根 A 后仍有根 B：根 A 的界面行必须立即消失（不等后台扫描）
                Assert.DoesNotContain(vm.LibraryRows, r => r.ScanRootId == rootA.Id);
                Assert.Contains(vm.LibraryRows, r => r.ScanRootId == rootB.Id);
                Assert.Single(PackageStore.LoadAll(db), r => r.ScanRootId == rootB.Id);

                await vm.ShutdownAsync();
            }
            finally
            {
                vm.DetachAppEvents();
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevData);
        }
    }

    // ── P3-03：同步刷新追加隐藏已选行时同步清除 IsGroupStart ────────────────────

    [Fact]
    public void P3_03_SyncRefreshAppendedHiddenSelectedRow_ClearsIsGroupStart()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
        try
        {
            vm.LibraryBundleDisplayMode = LibraryBundleDisplayMode.Adjacent;
            vm.LibraryViewForTest.ReplaceAll(
            [
                new PackageRow
                {
                    Id = 1, FilePath = @"C:\fake\alpha.ipa", FileName = "alpha.ipa", DisplayName = "Alpha",
                    BundleId = "com.test.dup", Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true,
                },
                new PackageRow
                {
                    Id = 2, FilePath = @"C:\fake\beta.ipa", FileName = "beta.ipa", DisplayName = "Beta",
                    BundleId = "com.test.dup", Version = "2.0", ParseState = ParseStates.Ok, ExistsFlag = true,
                },
            ]);
            InvokeRefreshLibraryRows(vm);

            var first = vm.LibraryRows.Single(r => !r.IsGroup && r.Id == 1);
            Assert.True(first.IsGroupMember);
            Assert.True(first.IsGroupStart);

            vm.ToggleMultiSelectMode();
            Assert.True(vm.ToggleLibraryMultiSelect(first));
            vm.LibrarySearchText = "Beta";
            InvokeRefreshLibraryRows(vm);

            var appended = vm.LibraryRows.Single(r => r.Id == 1);
            Assert.Contains(vm.LibraryRows, r => r.IsAppendedSeparator);
            Assert.False(appended.IsGroupMember);
            Assert.False(appended.IsGroupStart);
            Assert.False(appended.IsGroupEnd);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── R1 P3-2 / A-3：完整索引映射与过期索引安全回退（SetLibraryRows 后 _fullRowIndexByRow 包含全部行且与 _libraryRows 一一对应） ──

    [Fact]
    public void P3_02_ReleaseIconsOutsideWindow_UsesFullRowIndexMapAfterNormalRefresh()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
        try
        {
            vm.LibraryBundleDisplayMode = LibraryBundleDisplayMode.Off;
            vm.LibraryViewForTest.ReplaceAll(Enumerable.Range(0, 400)
                .Select(i => new PackageRow
                {
                    Id = i + 1,
                    FilePath = $@"C:\fake\row{i:D3}.ipa",
                    FileName = $"row{i:D3}.ipa",
                    DisplayName = $"Row{i:D3}",
                    BundleId = $"com.test.row{i:D3}",
                    Version = "1.0",
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                })
                .ToArray());
            InvokeRefreshLibraryRows(vm);

            Assert.Equal(400, vm.LibraryRows.Count);
            // 正常重建后 _fullRowIndexByRow 包含全部行且与 _libraryRows 一一对应
            var fullMap = GetField<Dictionary<LibraryRow, int>?>(vm, "_fullRowIndexByRow");
            Assert.NotNull(fullMap);
            Assert.Equal(vm.LibraryRows.Count, fullMap.Count);
            for (var i = 0; i < vm.LibraryRows.Count; i++)
                Assert.Equal(i, fullMap[vm.LibraryRows[i]]);

            var visibleMap = GetField<Dictionary<LibraryRow, int>>(vm, "_visibleRowIndexByRow");
            var near = vm.LibraryRows[5];
            var far = vm.LibraryRows[300];
            Assert.Equal(5, visibleMap[near]);
            Assert.Equal(300, visibleMap[far]);

            var withIcons = GetField<HashSet<LibraryRow>>(vm, "_rowsWithAssignedIcon");
            near.Icon = new object();
            far.Icon = new object();
            withIcons.Add(near);
            withIcons.Add(far);

            var release = typeof(MainViewModel).GetMethod("ReleaseIconsOutsideWindow", PrivateInstance)!;
            release.Invoke(vm, new object[] { 0, 10 });

            Assert.NotNull(near.Icon);
            Assert.Null(far.Icon);
            Assert.Contains(near, withIcons);
            Assert.DoesNotContain(far, withIcons);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── R1 P3-3：后台落库失败也必须先触发界面重排（不因 DB 异常停留旧状态） ──────

    [Fact]
    public async Task P3_03_MarkRowMissingIfReachable_DbWriteFails_StillRebuildsGridImmediately()
    {
        using var ws = new TestWorkspace("dev2-p3-03-db-fail");
        var dir = ws.Full("lib");
        Directory.CreateDirectory(dir);
        var missingPath = Path.Combine(dir, "gone.ipa");
        var db = AppDatabase.Open(ws.Full("library.db"));
        // 破坏 Packages 表：实时标缺失后的后台 MarkMissingBatch 必然抛异常
        db.Write(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "DROP TABLE Packages;";
            cmd.ExecuteNonQuery();
            return 0;
        });

        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            vm.LibraryViewForTest.ReplaceAll(
            [
                new PackageRow
                {
                    Id = 1, FilePath = missingPath, FileName = "gone.ipa", DisplayName = "Gone",
                    BundleId = "com.test.gone", Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true,
                },
            ]);
            InvokeRefreshLibraryRows(vm);
            var row = Assert.Single(vm.LibraryRows);
            Assert.Equal(0, vm.LibraryViewForTest.LastCounts.Missing);

            vm.MarkRowMissingIfReachable(row);

            await TestWait.UntilAsync(
                () => !row.ExistsFlag && vm.LibraryViewForTest.LastCounts.Missing == 1,
                () => $"ExistsFlag={row.ExistsFlag} Missing={vm.LibraryViewForTest.LastCounts.Missing}",
                timeoutMs: 15000);
            // 等后台落库任务失败回调收尾，确认异常不会回滚已完成的界面重排
            await TestWait.UntilAsync(
                () => GetField<int>(vm, "_dbBgTaskCount") == 0,
                () => $"_dbBgTaskCount={GetField<int>(vm, "_dbBgTaskCount")}",
                timeoutMs: 15000);

            Assert.False(row.ExistsFlag);
            Assert.Equal(1, vm.LibraryViewForTest.LastCounts.Missing);
        }
        finally
        {
            SetField<AppDatabase?>(vm, "_db", null);
            vm.DetachAppEvents();
            db.Dispose();
        }
    }

    // ── A-1：IsDbAccessBlocked 时阻断后台 MarkMissingBatch，但仍立即重排 UI ──────

    [Fact]
    public async Task A1_MarkRowMissingIfReachable_WhenDbAccessBlocked_SkipsDbWriteButStillRebuildsGrid()
    {
        using var ws = new TestWorkspace("dev2-a1-blocked");
        var dir = ws.Full("lib");
        Directory.CreateDirectory(dir);
        var missingPath = Path.Combine(dir, "gone.ipa");
        Assert.False(File.Exists(missingPath));

        var db = AppDatabase.Open(ws.Full("library.db"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
        try
        {
            var root = ScanRootStore.Add(db, dir).Row!;
            PackageStore.Save(db,
            [
                new PackageRow
                {
                    ScanRootId = root.Id,
                    FilePath = missingPath, FileName = "gone.ipa", NormalizedPath = missingPath,
                    BundleId = "com.test.gone", DisplayName = "Gone", Version = "1.0",
                    ParseState = ParseStates.Ok, ExistsFlag = true,
                },
            ]);
            var seeded = PackageStore.LoadAll(db);
            var dbRow = Assert.Single(seeded);
            Assert.True(dbRow.ExistsFlag);

            SetField<AppDatabase?>(vm, "_db", db);
            SetField(vm, "_dbRecoveryBarrier", true);
            vm.LibraryViewForTest.ReplaceAll(seeded);
            InvokeRefreshLibraryRows(vm);

            var row = Assert.Single(vm.LibraryRows);
            Assert.True(row.ExistsFlag);
            Assert.Equal(0, vm.LibraryViewForTest.LastCounts.Missing);

            vm.MarkRowMissingIfReachable(row);

            await TestWait.UntilAsync(
                () => !row.ExistsFlag && vm.LibraryViewForTest.LastCounts.Missing == 1,
                () => $"ExistsFlag={row.ExistsFlag} Missing={vm.LibraryViewForTest.LastCounts.Missing}",
                timeoutMs: 15000);
            await TestWait.UntilAsync(
                () => GetField<int>(vm, "_dbBgTaskCount") == 0,
                () => $"_dbBgTaskCount={GetField<int>(vm, "_dbBgTaskCount")}",
                timeoutMs: 15000);

            Assert.False(row.ExistsFlag);
            Assert.Equal(1, vm.LibraryViewForTest.LastCounts.Missing);
            Assert.Equal(0, GetField<int>(vm, "_dbBgTaskCount"));
            Assert.True(Assert.Single(PackageStore.LoadAll(db)).ExistsFlag);
        }
        finally
        {
            SetField(vm, "_dbRecoveryBarrier", false);
            SetField<AppDatabase?>(vm, "_db", null);
            vm.DetachAppEvents();
            db.Dispose();
        }
    }

    // ── A-2：坏库恢复栅栏 / 中止 / 未完成标记阻断 SaveCloseLayoutAndColumnsAsync，且入队任务登记进 _dbBgTasks ──

    [Fact]
    public async Task A2_SaveCloseLayoutAndColumns_BlockedByDbRecoveryAndIncompleteFlags()
    {
        using var ws = new TestWorkspace("dev2-a2-barrier");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            var layout = new LayoutState(new[] { 50d, 25d, 25d }, false, 480d);
            var columns = LibraryColumns.DefaultStates;

            // 1. 栅栏生效时直接返回 Task.CompletedTask，不入队也不写库
            SetField(vm, "_dbRecoveryBarrier", true);
            var barrierTask = vm.SaveCloseLayoutAndColumnsAsync(layout, columns);
            Assert.Same(Task.CompletedTask, barrierTask);
            Assert.Null(SettingsStore.GetString(db, LayoutStore.ColumnsKey));
            Assert.Null(SettingsStore.GetString(db, LibraryColumns.GridColumnsKey));

            // 2. 恢复已中止时同样阻断
            SetField(vm, "_dbRecoveryBarrier", false);
            SetField(vm, "_dbRecoveryAborted", true);
            var abortedTask = vm.SaveCloseLayoutAndColumnsAsync(layout, columns);
            Assert.Same(Task.CompletedTask, abortedTask);
            Assert.Null(SettingsStore.GetString(db, LayoutStore.ColumnsKey));
            Assert.Null(SettingsStore.GetString(db, LibraryColumns.GridColumnsKey));

            // 3. 设置写入已标记未完成时同样阻断
            SetField(vm, "_dbRecoveryAborted", false);
            SetField(vm, "_settingsWriteIncomplete", true);
            var incompleteTask = vm.SaveCloseLayoutAndColumnsAsync(layout, columns);
            Assert.Same(Task.CompletedTask, incompleteTask);
            Assert.Null(SettingsStore.GetString(db, LayoutStore.ColumnsKey));
            Assert.Null(SettingsStore.GetString(db, LibraryColumns.GridColumnsKey));

            // 4. 入队后登记到 _dbBgTasks，且在 Task.Run 前若栅栏被置位则放弃落库
            SetField(vm, "_settingsWriteIncomplete", false);
            SetField(vm, "_settingsWriteTask", gate.Task);
            var queuedTask = vm.SaveCloseLayoutAndColumnsAsync(layout, columns);
            Assert.False(queuedTask.IsCompleted);
            var bgTasksLock = GetField<object>(vm, "_dbBgTasksLock");
            var bgTasks = GetField<HashSet<Task>>(vm, "_dbBgTasks");
            bool tracked;
            lock (bgTasksLock) tracked = bgTasks.Contains(queuedTask);
            Assert.True(tracked);

            SetField(vm, "_dbRecoveryBarrier", true);
            gate.SetResult();
            await queuedTask.WaitAsync(TimeSpan.FromSeconds(15), TestContext.Current.CancellationToken);

            Assert.Null(SettingsStore.GetString(db, LayoutStore.ColumnsKey));
            Assert.Null(SettingsStore.GetString(db, LibraryColumns.GridColumnsKey));
        }
        finally
        {
            gate.TrySetResult();
            SetField(vm, "_dbRecoveryBarrier", false);
            SetField(vm, "_dbRecoveryAborted", false);
            SetField(vm, "_settingsWriteIncomplete", false);
            SetField<AppDatabase?>(vm, "_db", null);
            vm.DetachAppEvents();
        }
    }

    // ── A-3：折叠模式含组行与多选追加行时，完整索引映射覆盖全部行且视口内图标不被误清空 ──

    [Fact]
    public void A3_ReleaseIconsOutsideWindow_CollapsedWithGroupsAndAppendedRows_KeepsVisibleIcons()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
        try
        {
            vm.LibraryBundleDisplayMode = LibraryBundleDisplayMode.Collapsed;
            vm.LibraryViewForTest.Sort = new LibrarySort(LibrarySortField.Name, Descending: false);
            var packages = new List<PackageRow>
            {
                new()
                {
                    Id = 1, FilePath = @"C:\fake\grp1.ipa", FileName = "grp1.ipa", DisplayName = "Keep Group A1",
                    BundleId = "com.test.keepgrp", Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true,
                },
                new()
                {
                    Id = 2, FilePath = @"C:\fake\grp2.ipa", FileName = "grp2.ipa", DisplayName = "Keep Group A2",
                    BundleId = "com.test.keepgrp", Version = "2.0", ParseState = ParseStates.Ok, ExistsFlag = true,
                },
                new()
                {
                    Id = 3, FilePath = @"C:\fake\hidden.ipa", FileName = "hidden.ipa", DisplayName = "HiddenSelected",
                    BundleId = "com.test.hidden", Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true,
                },
            };
            for (var i = 0; i < 300; i++)
            {
                packages.Add(new PackageRow
                {
                    Id = i + 4,
                    FilePath = $@"C:\fake\item{i:D3}.ipa",
                    FileName = $"item{i:D3}.ipa",
                    DisplayName = $"Keep Item {i:D3}",
                    BundleId = $"com.test.item{i:D3}",
                    Version = "1.0",
                    ParseState = ParseStates.Ok,
                    ExistsFlag = true,
                });
            }

            vm.LibraryViewForTest.ReplaceAll(packages);
            InvokeRefreshLibraryRows(vm);

            var hiddenRow = vm.LibraryRows.Single(r => !r.IsGroup && r.Id == 3);
            vm.ToggleMultiSelectMode();
            Assert.True(vm.ToggleLibraryMultiSelect(hiddenRow));

            vm.LibrarySearchText = "Keep";
            InvokeRefreshLibraryRows(vm);

            var fullMap = GetField<Dictionary<LibraryRow, int>?>(vm, "_fullRowIndexByRow");
            var visibleMap = GetField<Dictionary<LibraryRow, int>>(vm, "_visibleRowIndexByRow");
            Assert.NotNull(fullMap);
            Assert.Equal(vm.LibraryRows.Count, fullMap.Count);
            for (var i = 0; i < vm.LibraryRows.Count; i++)
                Assert.Equal(i, fullMap[vm.LibraryRows[i]]);

            var groupRow = vm.LibraryRows.Single(r => r.IsGroup);
            var separatorRow = vm.LibraryRows.Single(r => r.IsAppendedSeparator);
            var appendedRow = vm.LibraryRows.Single(r => !r.IsGroup && r.Id == 3);
            var groupIdx = fullMap[groupRow];
            var appendedIdx = fullMap[appendedRow];
            var visibleAfterGroup = vm.LibraryRows[groupIdx + 1];
            var farRow = vm.LibraryRows[groupIdx + 200];

            // 组行、分隔行、多选追加行不在 _visibleRowIndexByRow 中，且组后可见行在可见映射中下标已错位
            Assert.False(visibleMap.ContainsKey(groupRow));
            Assert.False(visibleMap.ContainsKey(separatorRow));
            Assert.False(visibleMap.ContainsKey(appendedRow));
            Assert.NotEqual(visibleMap[visibleAfterGroup], fullMap[visibleAfterGroup]);

            // 校验后台构建路径 ExecuteBackgroundBuild 同样产出完整 FullRowIndex
            var bgInput = vm.LibraryViewForTest.CaptureBackgroundBuildInput();
            var bgResult = LibraryView.ExecuteBackgroundBuild(bgInput, multiSelectActive: true, TestContext.Current.CancellationToken);
            Assert.Equal(bgResult.FinalRows.Count, bgResult.FullRowIndex.Count);
            for (var i = 0; i < bgResult.FinalRows.Count; i++)
                Assert.Equal(i, bgResult.FullRowIndex[bgResult.FinalRows[i]]);
            Assert.Contains(bgResult.FinalRows, r => r.IsGroup);
            Assert.Contains(bgResult.FinalRows, r => r.IsAppendedSeparator);
            Assert.Contains(bgResult.FinalRows, r => !r.IsGroup && r.Id == 3);

            var withIcons = GetField<HashSet<LibraryRow>>(vm, "_rowsWithAssignedIcon");
            var release = typeof(MainViewModel).GetMethod("ReleaseIconsOutsideWindow", PrivateInstance)!;

            // 视口在顶部：保留组行与组后可见行图标，清空远端行与追加行图标
            groupRow.Icon = new object();
            visibleAfterGroup.Icon = new object();
            farRow.Icon = new object();
            appendedRow.Icon = new object();
            withIcons.Add(groupRow);
            withIcons.Add(visibleAfterGroup);
            withIcons.Add(farRow);
            withIcons.Add(appendedRow);

            release.Invoke(vm, new object[] { groupIdx, groupIdx + 10 });

            Assert.NotNull(groupRow.Icon);
            Assert.NotNull(visibleAfterGroup.Icon);
            Assert.Null(farRow.Icon);
            Assert.Null(appendedRow.Icon);
            Assert.Contains(groupRow, withIcons);
            Assert.Contains(visibleAfterGroup, withIcons);
            Assert.DoesNotContain(farRow, withIcons);
            Assert.DoesNotContain(appendedRow, withIcons);

            // 视口滚到尾部：保留多选追加行图标，清空顶部可见行图标
            appendedRow.Icon = new object();
            withIcons.Add(appendedRow);

            release.Invoke(vm, new object[] { appendedIdx - 5, appendedIdx });

            Assert.NotNull(appendedRow.Icon);
            Assert.Null(visibleAfterGroup.Icon);
            Assert.Contains(appendedRow, withIcons);
            Assert.DoesNotContain(visibleAfterGroup, withIcons);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }
}
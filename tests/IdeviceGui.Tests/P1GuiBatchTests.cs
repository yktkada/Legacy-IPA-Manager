using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Reflection;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Threading;
using IdeviceGui;
using IdeviceGui.Services;
using IdeviceGui.Services.Diagnostics;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>Batch P1-GUI（P1-03 / P1-04）单元测试。</summary>
public sealed class P1GuiBatchTests
{
    private static LibraryRow NewRow(int id, string prefix = "row") => new()
    {
        Id = id,
        FilePath = $@"C:\{prefix}_{id}.ipa",
        FileName = $"{prefix}_{id}.ipa",
        Name = $"{prefix}{id}",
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

    [Fact]
    public void P1_03_ReplaceProgressively_ResetsChunkBudgetAtPhase1ToPhase2Boundary()
    {
        RunOnStaDispatcher(async () =>
        {
            var list = new VirtualLibraryList();
            var oldRows = Enumerable.Range(1, 20).Select(i => NewRow(i, "old")).ToList();
            Assert.True(list.ReplaceAll(oldRows));

            var target = Enumerable.Range(1, 600).Select(i => NewRow(1000 + i, "new")).ToList();
            var indexMap = new Dictionary<LibraryRow, int>(target.Count);
            for (var i = 0; i < target.Count; i++) indexMap[target[i]] = i;

            var addsInChunk = 0;
            var firstChunkAdds = -1;
            list.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Replace)
                {
                    // 阶段 1 最后一次 Replace 模拟耗掉 20 ms（远超预算），旧实现会把这段耗时计入阶段 2 首块。
                    if (e.NewStartingIndex == oldRows.Count - 1)
                        Thread.Sleep(20);
                }
                else if (e.Action == NotifyCollectionChangedAction.Add)
                {
                    addsInChunk++;
                }
            };
            // 阶段 2 不再每块发 Count/Item[] 属性通知；用分块完成钩子观测首块 Add 数。
            list.ProgressiveChunkCompleted += added =>
            {
                if (firstChunkAdds < 0) firstChunkAdds = added;
            };

            var ok = await list.ReplaceProgressivelyAsync(target, indexMap, CancellationToken.None);
            Assert.True(ok);
            Assert.Equal(600, list.Count);
            Assert.Equal(580, addsInChunk);
            Assert.True(firstChunkAdds > 32,
                $"Phase 2 first chunk should start with a fresh time slice, got {firstChunkAdds} adds");
        });
    }

    [Fact]
    public void P1_03_ReplaceProgressively_BudgetCheckedPerItem_NoOvershootBy32()
    {
        RunOnStaDispatcher(async () =>
        {
            var list = new VirtualLibraryList();
            var oldRows = Enumerable.Range(1, 10).Select(i => NewRow(i, "old")).ToList();
            Assert.True(list.ReplaceAll(oldRows));

            var target = Enumerable.Range(1, 60).Select(i => NewRow(500 + i, "new")).ToList();
            var indexMap = new Dictionary<LibraryRow, int>(target.Count);
            for (var i = 0; i < target.Count; i++) indexMap[target[i]] = i;

            var firstChunkClosed = false;
            var addsInFirstChunk = 0;
            var totalAdds = 0;
            list.CollectionChanged += (_, e) =>
            {
                if (e.Action != NotifyCollectionChangedAction.Add) return;
                totalAdds++;
                if (!firstChunkClosed)
                {
                    addsInFirstChunk++;
                    // 模拟昂贵的 DataGrid 行实现：每项 ~1 ms，旧实现每 32 项才检查会超预算很久。
                    Thread.Sleep(1);
                }
            };
            list.ProgressiveChunkCompleted += _ => firstChunkClosed = true;

            var ok = await list.ReplaceProgressivelyAsync(target, indexMap, CancellationToken.None);
            Assert.True(ok);
            Assert.Equal(60, list.Count);
            Assert.Equal(50, totalAdds);
            Assert.True(addsInFirstChunk is > 0 and < 32,
                $"Slow adds must close the chunk right after budget is exceeded, got {addsInFirstChunk}");
        });
    }

    [Fact]
    public void P1_04_RefreshDeviceDetail_ProbesDoNotStartOnCallingThread()
    {
        RunOnStaDispatcher(async () =>
        {
            using var ws = new TestWorkspace("p1-04-detail-probes");
            var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
            var prevAllow = AppPaths.AllowDataDirectoryOverride;
            AppPaths.AllowDataDirectoryOverride = true;
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
            try
            {
                // 固定在一个非线程池的 STA 线程上调用；Task.Run 的探针必然落到线程池的其他线程。
                var callerThread = Environment.CurrentManagedThreadId;
                var probeThreads = new ConcurrentBag<(string Name, int ThreadId)>();
                var cli = new FakeCliRunner
                {
                    QueryDiskUsageFactory = _ =>
                    {
                        probeThreads.Add(("disk", Environment.CurrentManagedThreadId));
                        return new DiskUsage(true, 4L * 1024 * 1024 * 1024, 2L * 1024 * 1024 * 1024);
                    },
                    BatteryUsageFactory = _ =>
                    {
                        probeThreads.Add(("usage", Environment.CurrentManagedThreadId));
                        return BatteryUsage.Unknown;
                    },
                    BatteryHealthFactory = _ =>
                    {
                        probeThreads.Add(("health", Environment.CurrentManagedThreadId));
                        return BatteryHealth.Unknown;
                    },
                    BatterySpecFactory = _ =>
                    {
                        probeThreads.Add(("spec", Environment.CurrentManagedThreadId));
                        return BatterySpec.Unknown;
                    },
                };

                var vm = new MainViewModel(cli, new FakeAfcHelper(), scanRootOverride: ws.Root, pipeNameOverride: "");
                try
                {
                    var method = typeof(MainViewModel).GetMethod(
                        "RefreshDeviceDetailAsync", BindingFlags.Instance | BindingFlags.NonPublic);
                    Assert.NotNull(method);
                    var device = new DeviceInfo { Udid = "p1-04-udid", Online = true, Name = "Test Phone" };
                    var task = Assert.IsAssignableFrom<Task>(method!.Invoke(vm, new object[] { device }));
                    await task;

                    Assert.Equal(4, probeThreads.Count);
                    Assert.Contains(probeThreads, p => p.Name == "disk");
                    Assert.Contains(probeThreads, p => p.Name == "usage");
                    Assert.Contains(probeThreads, p => p.Name == "health");
                    Assert.Contains(probeThreads, p => p.Name == "spec");
                    Assert.All(probeThreads, p => Assert.NotEqual(callerThread, p.ThreadId));
                    Assert.True(device.Space.Ok);
                    Assert.Equal(4L * 1024 * 1024 * 1024, device.Space.TotalBytes);
                }
                finally
                {
                    await vm.ShutdownAsync();
                }
            }
            finally
            {
                Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevEnv);
                AppPaths.AllowDataDirectoryOverride = prevAllow;
            }
        });
    }
}

/// <summary>Batch P1-GUI（P1-01 延迟主题字典 / HD-12 无变化早退）UI 单元测试（STA 串行）。</summary>
[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class P1GuiThemeUiTests
{
    private static void RunOnSta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void P1_01_DeferredTheme_IsNotInCore_AndMergesIdempotently()
    {
        RunOnSta(() =>
        {
            var prev = IdeviceGui.Views.AppTheme.SetActiveConfigForTesting(
                new IdeviceGui.Views.ThemeConfig(
                    IdeviceGui.Views.ThemeConfig.StyleFluent,
                    IdeviceGui.Views.ThemeConfig.ColorLight,
                    MicaEnabled: true,
                    ClickSpringEnabled: false));
            try
            {
                var dict = new ResourceDictionary();
                IdeviceGui.Views.AppTheme.ApplyThemeDictionary(dict, isFluent: true);
                IdeviceGui.Views.AppTheme.ApplySemanticBrushes(dict, isDark: false, isFluent: true);

                // 首屏仍需要的键保留在核心字典
                Assert.NotNull(dict["Theme_SectionCardStyle"]);
                Assert.NotNull(dict["Theme_SettingsCardStyle"]);
                Assert.NotNull(dict["Theme_SecondaryButtonStyle"]);
                Assert.NotNull(dict["Theme_StatusPopupBorderStyle"]);
                Assert.NotNull(dict["Theme_QueueItemTemplate"]);
                Assert.NotNull(dict["Theme_ControlCornerRadius"]);
                Assert.NotNull(dict[typeof(System.Windows.Controls.TabItem)]);
                Assert.NotNull(dict[typeof(System.Windows.Controls.Button)]);

                // 仅设置窗口 / 对话框使用的键不在核心字典中
                Assert.False(dict.Contains("Theme_SettingsTabControlStyle"));
                Assert.False(dict.Contains("Theme_SettingsTabItemStyle"));
                Assert.False(dict.Contains("Theme_DialogCardStyle"));
                Assert.False(dict.Contains("Theme_DialogMargin"));
                Assert.False(dict.Contains("Theme_DialogButtonBarMargin"));
                Assert.False(dict.Contains("Theme_SettingsScrollPadding"));
                Assert.False(dict.Contains("Theme_ListCornerRadius"));
                Assert.False(dict.Contains("Theme_SliderTrackButtonStyle"));
                Assert.False(dict.Contains("Theme_TabIconHeaderTemplate"));
                Assert.Null(dict[typeof(System.Windows.Controls.RadioButton)]);
                Assert.Null(dict[typeof(System.Windows.Controls.Slider)]);
                // PasswordBox 已迁入核心主题，保证弹窗与卫星组件立即可见圆角样式
                Assert.NotNull(dict[typeof(System.Windows.Controls.PasswordBox)]);

                var before = dict.MergedDictionaries.Count;
                IdeviceGui.Views.AppTheme.EnsureDeferredThemeMerged(dict);
                Assert.Equal(before + 1, dict.MergedDictionaries.Count);
                Assert.NotNull(dict["Theme_SettingsTabControlStyle"]);
                Assert.NotNull(dict["Theme_SettingsTabItemStyle"]);
                Assert.NotNull(dict["Theme_DialogCardStyle"]);
                Assert.Equal(new Thickness(16, 14, 16, 14), dict["Theme_DialogMargin"]);
                Assert.Equal(new Thickness(0, 12, 0, 0), dict["Theme_DialogButtonBarMargin"]);
                Assert.Equal(new Thickness(14), dict["Theme_SettingsScrollPadding"]);
                Assert.Equal(new CornerRadius(4), dict["Theme_ListCornerRadius"]);
                Assert.NotNull(dict["Theme_SliderTrackButtonStyle"]);
                Assert.NotNull(dict["Theme_TabIconHeaderTemplate"]);
                Assert.NotNull(dict[typeof(System.Windows.Controls.RadioButton)]);
                Assert.NotNull(dict[typeof(System.Windows.Controls.Slider)]);
                Assert.NotNull(dict[typeof(System.Windows.Controls.PasswordBox)]);

                // 幂等：重复调用不新增字典
                IdeviceGui.Views.AppTheme.EnsureDeferredThemeMerged(dict);
                Assert.Equal(before + 1, dict.MergedDictionaries.Count);
                Assert.Single(dict.MergedDictionaries,
                    d => d.Contains(IdeviceGui.Views.AppTheme.ThemeDeferredMarkerKey));

                // 重新应用 Fluent 主题字典：旧核心+延迟标记字典一并清理，不泄漏重复字典
                IdeviceGui.Views.AppTheme.ApplyThemeDictionary(dict, isFluent: true);
                Assert.Single(dict.MergedDictionaries);
                Assert.DoesNotContain(dict.MergedDictionaries,
                    d => d.Contains(IdeviceGui.Views.AppTheme.ThemeDeferredMarkerKey));

                // 延迟键按需合并后恢复且保持幂等
                IdeviceGui.Views.AppTheme.EnsureDeferredThemeMerged(dict);
                Assert.Equal(2, dict.MergedDictionaries.Count);
                Assert.NotNull(dict["Theme_SettingsTabControlStyle"]);

                // 软兼容：旧配置 "legacy" 归一化为 Fluent，按需合并仍幂等
                IdeviceGui.Views.AppTheme.SetActiveConfigForTesting(
                    new IdeviceGui.Views.ThemeConfig("legacy", IdeviceGui.Views.ThemeConfig.ColorDark, false, false));
                Assert.Equal(IdeviceGui.Views.ThemeConfig.StyleFluent, IdeviceGui.Views.AppTheme.ActiveConfig.Style);
                Assert.Equal(IdeviceGui.Views.ThemeConfig.ColorDark, IdeviceGui.Views.AppTheme.ActiveConfig.ColorMode);
                IdeviceGui.Views.AppTheme.EnsureDeferredThemeMerged(dict);
                Assert.Equal(2, dict.MergedDictionaries.Count);
            }
            finally
            {
                IdeviceGui.Views.AppTheme.SetActiveConfigForTesting(prev);
            }
        });
    }

    [Fact]
    public void HD_12_ApplyLiveCore_EarlyExitsWhenUnchanged_AndAppliesWhenChanged()
    {
        RunOnSta(() =>
        {
            var cfgLight = new IdeviceGui.Views.ThemeConfig(
                IdeviceGui.Views.ThemeConfig.StyleFluent,
                IdeviceGui.Views.ThemeConfig.ColorLight,
                MicaEnabled: true,
                ClickSpringEnabled: false);
            var prev = IdeviceGui.Views.AppTheme.SetActiveConfigForTesting(cfgLight);
            var fired = 0;
            Action handler = () => fired++;
            IdeviceGui.Views.AppTheme.ThemeChanged += handler;
            try
            {
                var dict = new ResourceDictionary();

                // 首次：主题字典尚未挂载 → 必须真正应用（核心 + 延迟各一份）
                var first = IdeviceGui.Views.AppTheme.ApplyLiveCore(dict, Array.Empty<Window>(), cfgLight);
                Assert.True(first);
                Assert.Equal(1, fired);
                Assert.Equal(2, dict.MergedDictionaries.Count);
                var coreRef = dict.MergedDictionaries[0];
                var deferredRef = dict.MergedDictionaries[1];
                var primaryLight = Assert.IsType<SolidColorBrush>(
                    dict[IdeviceGui.Views.AppTheme.TextPrimaryBrushKey]).Color;

                // 无变化（含未归一化写法）→ 早退：不广播、不重挂字典、不重算画刷
                var unchanged = IdeviceGui.Views.AppTheme.ApplyLiveCore(
                    dict,
                    Array.Empty<Window>(),
                    new IdeviceGui.Views.ThemeConfig("FLUENT", " Light ", true, false));
                Assert.False(unchanged);
                Assert.Equal(1, fired);
                Assert.Equal(2, dict.MergedDictionaries.Count);
                Assert.Same(coreRef, dict.MergedDictionaries[0]);
                Assert.Same(deferredRef, dict.MergedDictionaries[1]);

                // 仅 ClickSpring 变化 → 仍需应用并广播
                var springChanged = IdeviceGui.Views.AppTheme.ApplyLiveCore(
                    dict,
                    Array.Empty<Window>(),
                    new IdeviceGui.Views.ThemeConfig(
                        IdeviceGui.Views.ThemeConfig.StyleFluent,
                        IdeviceGui.Views.ThemeConfig.ColorLight,
                        true,
                        true));
                Assert.True(springChanged);
                Assert.Equal(2, fired);
                Assert.Equal(2, dict.MergedDictionaries.Count);

                // 切暗色 → 触发；字典仍只有核心 + 延迟各一份（不泄漏），延迟键仍可解析，画刷更新为暗色
                var darkChanged = IdeviceGui.Views.AppTheme.ApplyLiveCore(
                    dict,
                    Array.Empty<Window>(),
                    new IdeviceGui.Views.ThemeConfig(
                        IdeviceGui.Views.ThemeConfig.StyleFluent,
                        IdeviceGui.Views.ThemeConfig.ColorDark,
                        true,
                        true));
                Assert.True(darkChanged);
                Assert.Equal(3, fired);
                Assert.Equal(2, dict.MergedDictionaries.Count);
                Assert.Single(dict.MergedDictionaries,
                    d => d.Contains(IdeviceGui.Views.AppTheme.ThemeDeferredMarkerKey));
                Assert.NotNull(dict["Theme_SettingsTabItemStyle"]);
                var primaryDark = Assert.IsType<SolidColorBrush>(
                    dict[IdeviceGui.Views.AppTheme.TextPrimaryBrushKey]).Color;
                Assert.NotEqual(primaryLight, primaryDark);
                Assert.True(IdeviceGui.Views.AppTheme.IsDarkMode);

                // 再次同配置 → 早退
                Assert.False(IdeviceGui.Views.AppTheme.ApplyLiveCore(
                    dict,
                    Array.Empty<Window>(),
                    new IdeviceGui.Views.ThemeConfig(
                        IdeviceGui.Views.ThemeConfig.StyleFluent,
                        IdeviceGui.Views.ThemeConfig.ColorDark,
                        true,
                        true)));
                Assert.Equal(3, fired);

                // 旧配置 "legacy" 软兼容归一化为 Fluent：同配置再次应用早退，不重复广播
                Assert.False(IdeviceGui.Views.AppTheme.ApplyLiveCore(
                    dict,
                    Array.Empty<Window>(),
                    new IdeviceGui.Views.ThemeConfig(
                        "legacy",
                        IdeviceGui.Views.ThemeConfig.ColorDark,
                        true,
                        true)));
                Assert.Equal(3, fired);
                Assert.Equal(IdeviceGui.Views.ThemeConfig.StyleFluent, IdeviceGui.Views.AppTheme.ActiveConfig.Style);
                Assert.Equal(2, dict.MergedDictionaries.Count);
            }
            finally
            {
                IdeviceGui.Views.AppTheme.ThemeChanged -= handler;
                IdeviceGui.Views.AppTheme.SetActiveConfigForTesting(prev);
            }
        });
    }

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

    [Fact]
    public void P1_02_LazyDeviceAppsGrid_CreatedOnFirstSwitch_AndBindsRowHeight()
    {
        RunOnStaDispatcher(async () =>
        {
            var prev = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
            using var ws = new TestWorkspace("p1-02-lazy");
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);
            var win = new IdeviceGui.Views.MainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root);
            var vm = Assert.IsType<MainViewModel>(win.DataContext);
            try
            {
                win.ApplyTemplate();
                win.UpdateLayout();
                Assert.Null(win.DeviceAppsGrid);
                Assert.Null(win.FindName("DeviceAppsGrid"));
                Assert.Null(win.BackupsView);
                Assert.Null(win.FindName("BackupsView"));

                var deviceBtn = Assert.IsType<System.Windows.Controls.Button>(win.FindName("DeviceAppsModeButton"));
                deviceBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                win.UpdateLayout();

                var grid = Assert.IsType<System.Windows.Controls.DataGrid>(win.DeviceAppsGrid);
                Assert.Same(grid, win.FindName("DeviceAppsGrid"));
                Assert.Equal(9, grid.Columns.Count);
                Assert.True(ReferenceEquals(grid.DataContext, vm),
                    $"grid.DataContext should be MainViewModel, got {grid.DataContext?.GetType().Name ?? "<null>"}");
                var rowExpr = BindingOperations.GetBindingExpression(grid, System.Windows.Controls.DataGrid.RowHeightProperty);
                Assert.True(rowExpr is not null,
                    $"RowHeight binding missing; dcStatus={BindingOperations.GetBindingExpression(grid, FrameworkElement.DataContextProperty)?.Status}, grid.RowHeight={grid.RowHeight}");
                Assert.True(rowExpr!.Status == BindingStatus.Active && ReferenceEquals(rowExpr.DataItem, vm),
                    $"rowStatus={rowExpr.Status} dataItem={rowExpr.DataItem?.GetType().Name} hasError={rowExpr.HasError}");
                Assert.True(grid.RowHeight == vm.LibraryRowHeight,
                    $"grid.RowHeight={grid.RowHeight}, vm.LibraryRowHeight={vm.LibraryRowHeight}, iconWidth={grid.Columns[1].Width.DisplayValue}");
                Assert.Equal(vm.LibraryRowHeight, grid.Columns[1].Width.DisplayValue);
                Assert.NotNull(grid.ItemsSource);

                // 切回资料库不销毁已创建网格，仅折叠宿主。
                var libBtn = Assert.IsType<System.Windows.Controls.Button>(win.FindName("LibraryModeButton"));
                libBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                win.UpdateLayout();
                Assert.Same(grid, win.DeviceAppsGrid);
                Assert.Equal(Visibility.Collapsed, grid.Visibility);
            }
            finally
            {
                win.Close();
                await vm.ShutdownAsync();
                vm.DetachAppEvents();
                Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prev);
            }
        });
    }
}
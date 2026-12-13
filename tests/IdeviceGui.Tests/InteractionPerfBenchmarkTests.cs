using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// C 组 12 项交互（C1–C12）+ B3 控件预热 + B5 设备 UI 应用的 100k 真实 WPF STA 实测基准。
/// 归入 Integration 层，避免拖慢 unit/ui 门禁；可用 --filter-class 单独复测并输出逐项耗时。
/// </summary>
[Collection("WpfUiSmoke")]
[Trait("Category", "Integration")]
public sealed class InteractionPerfBenchmarkTests
{
    private readonly ITestOutputHelper _output;

    public InteractionPerfBenchmarkTests(ITestOutputHelper output)
    {
        _output = output;
    }

    [Fact]
    public void Measure_100k_C1ToC12_B3_B5_InnerLoopLatencies()
    {
        using var ws = new TestWorkspace("c-group-100k-bench");
        var prevAllow = AppPaths.AllowDataDirectoryOverride;
        var prevEnv = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        AppPaths.AllowDataDirectoryOverride = true;
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, ws.Root);

        try
        {
            RunOnStaAsync(async ct =>
            {
                var cli = new FakeCliRunner { Udids = new[] { "bench-udid-1" } };
                var afc = new FakeAfcHelper();
                var window = new MainWindow(cli, afc, scanRootOverride: ws.Root, pipeNameOverride: "");
                var vm = Assert.IsType<MainViewModel>(window.DataContext);

                try
                {
                    await vm.InitializeAsync((layout, cols) =>
                    {
                        window.ApplyLibraryColumns(cols);
                    });

                    // 1. B3 控件预热（重置标志以测真实首次预热成本）
                    ControlWarmup.ResetForTesting();
                    var b3Us = ControlWarmup.WarmupLibraryControls(window);
                    Assert.True(ControlWarmup.HasWarmedUp);
                    Assert.Equal(0L, ControlWarmup.WarmupLibraryControls(window));

                    // 2. 注入 100,000 行（含同 BundleId 分组，贴近真实语料）
                    const int totalRows = 100_000;
                    var pkgs = new List<PackageRow>(totalRows);
                    for (var i = 0; i < totalRows; i++)
                    {
                        var groupIdx = i / 2;
                        var ch = (char)('A' + (i % 26));
                        pkgs.Add(new PackageRow
                        {
                            Id = i + 1,
                            ScanRootId = 1,
                            FilePath = $@"L:\perf100k\root\app_{i:D6}.ipa",
                            FileName = $"app_{i:D6}.ipa",
                            NormalizedPath = $@"l:\perf100k\root\app_{i:D6}.ipa",
                            FileSize = 1024L * (100 + (i % 500)),
                            AppSize = 2048L * (100 + (i % 500)),
                            DisplayName = $"{ch}App {i:D6}",
                            BundleId = $"com.bench.pkg{groupIdx:D5}",
                            Version = (i % 2 == 0) ? "1.0" : "2.0",
                            MinOs = "6.0",
                            ExistsFlag = true,
                        });
                    }

                    var syncMethod = typeof(MainViewModel).GetMethod(
                        "SyncLibraryAsync",
                        BindingFlags.Instance | BindingFlags.NonPublic,
                        new[] { typeof(List<PackageRow>) })!;
                    await (Task)syncMethod.Invoke(vm, new object[] { pkgs })!;
                    Assert.Equal(totalRows, vm.LibraryRows.Count);

                    window.Width = 1180;
                    window.Height = 760;
                    window.Measure(new Size(1180, 760));
                    window.Arrange(new Rect(0, 0, 1180, 760));
                    window.UpdateLayout();

                    var results = new List<(string Name, double Ms, string Note)>();
                    results.Add(("B3-ControlWarmup", b3Us / 1000.0, "20 rows offscreen Measure/Arrange"));

                    // B5: 模拟拔线 -> 刷新纯 UI 应用耗时（FakeCliRunner 无真实子进程等待）
                    cli.Udids = Array.Empty<string>();
                    vm.NotifyUsbTopologyChanged();
                    var refreshMethod = typeof(MainViewModel).GetMethod(
                        "RefreshDevicesAsync",
                        BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var tB5 = Stopwatch.GetTimestamp();
                    await (Task)refreshMethod.Invoke(vm, new object[] { false })!;
                    results.Add(("B5-DeviceUiApply(offline)", Stopwatch.GetElapsedTime(tB5).TotalMilliseconds, "1->0 device"));

                    // C1: 列宽拖拽逐帧（改列宽 + UpdateLayout）
                    var nameCol = window.LibraryGrid.Columns.First(c => c.Width.Value > 60);
                    var origW = nameCol.Width.Value;
                    var c1Samples = new List<double>();
                    for (var step = 1; step <= 5; step++)
                    {
                        var t0 = Stopwatch.GetTimestamp();
                        nameCol.Width = new DataGridLength(origW + step * 8, DataGridLengthUnitType.Pixel);
                        window.LibraryGrid.UpdateLayout();
                        c1Samples.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                    }
                    results.Add(("C1-ColResize(avg5)", c1Samples.Average(), $"max={c1Samples.Max():F2} ms"));

                    // C2: 行高切换 32 -> 40 -> 24 -> 32
                    var setRowHeight = typeof(MainWindow).GetMethod("SetLibraryRowHeight", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var tC2 = Stopwatch.GetTimestamp();
                    setRowHeight.Invoke(window, new object[] { 40d });
                    window.LibraryGrid.UpdateLayout();
                    results.Add(("C2-RowHeight(32->40)", Stopwatch.GetElapsedTime(tC2).TotalMilliseconds, "100k rows"));
                    setRowHeight.Invoke(window, new object[] { 32d });

                    // C3: 列重排/列配置应用
                    var tC3 = Stopwatch.GetTimestamp();
                    window.ApplyLibraryColumns(LibraryColumns.Load(null));
                    window.LibraryGrid.UpdateLayout();
                    results.Add(("C3-ColLayout", Stopwatch.GetElapsedTime(tC3).TotalMilliseconds, $"{window.LibraryGrid.Columns.Count} cols"));

                    // C4: 右键菜单首次打开（NormalizeMenuSeparators + 首次准备）
                    var onMenuOpened = typeof(MainWindow).GetMethod("OnSingleLibraryContextMenuOpened", BindingFlags.Instance | BindingFlags.NonPublic)!;
                    var tC4 = Stopwatch.GetTimestamp();
                    onMenuOpened.Invoke(window, new object[] { window.SingleLibraryContextMenu, new RoutedEventArgs() });
                    results.Add(("C4-ContextMenu(first)", Stopwatch.GetElapsedTime(tC4).TotalMilliseconds, "SingleLibraryContextMenu"));

                    // C5: 滚动条/字母条远距跳跃到第 75,000 行
                    var tC5 = Stopwatch.GetTimestamp();
                    var targetRow = vm.LibraryRows[75_000];
                    window.LibraryGrid.SelectedItem = targetRow;
                    window.LibraryGrid.ScrollIntoView(targetRow);
                    window.LibraryGrid.UpdateLayout();
                    results.Add(("C5-JumpScroll(75k)", Stopwatch.GetElapsedTime(tC5).TotalMilliseconds, "index=75000"));

                    // C6: 窗口 resize（1180x760 -> 1360x860）
                    var tC6 = Stopwatch.GetTimestamp();
                    window.Measure(new Size(1360, 860));
                    window.Arrange(new Rect(0, 0, 1360, 860));
                    window.UpdateLayout();
                    results.Add(("C6-WindowResize", Stopwatch.GetElapsedTime(tC6).TotalMilliseconds, "1180x760->1360x860"));

                    // C7: 主题切换（浅 <-> 深）
                    var prevTheme = AppTheme.ActiveConfig;
                    var tC7 = Stopwatch.GetTimestamp();
                    if (Application.Current is { } app)
                    {
                        AppTheme.ApplyLive(app, new ThemeConfig(ThemeConfig.StyleFluent, ThemeConfig.ColorDark, true, false));
                        AppTheme.ApplyLive(app, prevTheme);
                    }
                    else
                    {
                        AppTheme.ApplySemanticBrushes(window.Resources, isDark: true, isFluent: true);
                        AppTheme.ApplySemanticBrushes(window.Resources, isDark: false, isFluent: true);
                    }
                    results.Add(("C7-ThemeSwitch(light<->dark/2)", Stopwatch.GetElapsedTime(tC7).TotalMilliseconds / 2.0, "per switch"));

                    // C8: 多选进入 + 单击切换 10 行
                    vm.ToggleMultiSelectMode();
                    var c8Samples = new List<double>();
                    for (var k = 0; k < 10; k++)
                    {
                        var t0 = Stopwatch.GetTimestamp();
                        vm.ToggleLibraryMultiSelect(vm.LibraryRows[k]);
                        c8Samples.Add(Stopwatch.GetElapsedTime(t0).TotalMilliseconds);
                    }
                    results.Add(("C8-MultiSelect(click avg10)", c8Samples.Average(), $"max={c8Samples.Max():F2} ms"));
                    vm.ToggleMultiSelectMode();

                    // C9: 分组模式切到 Collapsed 后展开/收起单个组行
                    vm.LibraryBundleDisplayMode = LibraryBundleDisplayMode.Collapsed;
                    var groupDeadline = DateTime.UtcNow.AddSeconds(3);
                    LibraryRow? groupRow = null;
                    while (DateTime.UtcNow < groupDeadline)
                    {
                        groupRow = vm.LibraryRows.FirstOrDefault(r => r.IsGroup);
                        if (groupRow is not null) break;
                        await Task.Delay(15, ct);
                    }
                    Assert.NotNull(groupRow);
                    var tC9 = Stopwatch.GetTimestamp();
                    vm.ToggleLibraryGroup(groupRow);
                    results.Add(("C9-GroupToggle", Stopwatch.GetElapsedTime(tC9).TotalMilliseconds, $"rows={vm.LibraryRows.Count}"));
                    vm.LibraryBundleDisplayMode = LibraryBundleDisplayMode.Adjacent;

                    // C10: 排序点击（触发 SetLibrarySort 内环分发耗时）
                    var tC10 = Stopwatch.GetTimestamp();
                    vm.SetLibrarySort(LibrarySortField.Name, descending: false);
                    results.Add(("C10-SortClick(dispatch)", Stopwatch.GetElapsedTime(tC10).TotalMilliseconds, "Name asc"));

                    // C11: 搜索输入内环耗时（设置搜索词 + 防抖调度）
                    var tC11 = Stopwatch.GetTimestamp();
                    vm.LibrarySearchText = "AApp 0001";
                    results.Add(("C11-SearchInput(dispatch)", Stopwatch.GetElapsedTime(tC11).TotalMilliseconds, "len=9"));
                    vm.LibrarySearchText = "";

                    // C12: 滚动视口图标加载调度（50 ms 节流后单次窗口扫描）
                    var tC12 = Stopwatch.GetTimestamp();
                    vm.LoadMissingIconsForWindow(74_980, 75_040);
                    results.Add(("C12-ScrollIcons(60 rows)", Stopwatch.GetElapsedTime(tC12).TotalMilliseconds, "window=61"));

                    _output.WriteLine("=== 100k C1-C12 / B3 / B5 Inner-Loop Benchmark (Zen4 / L:\\idg-test / Release) ===");
                    foreach (var (name, ms, note) in results)
                    {
                        _output.WriteLine($"{name,-32} {ms,8:F2} ms   ({note})");
                    }
                }
                finally
                {
                    await vm.ShutdownAsync();
                    window.Close();
                }
            });
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, prevEnv);
            AppPaths.AllowDataDirectoryOverride = prevAllow;
        }
    }

    private static void RunOnStaAsync(Func<CancellationToken, Task> bodyAsync)
    {
        var ct = TestContext.Current.CancellationToken;
        Exception? captured = null;
        using var done = new ManualResetEventSlim(false);

        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            try
            {
                var frame = new DispatcherFrame();
                dispatcher.BeginInvoke(new Action(() => _ = ExecuteAsync()));
                Dispatcher.PushFrame(frame);

                async Task ExecuteAsync()
                {
                    try { await bodyAsync(ct); }
                    catch (Exception ex) { captured = ex; }
                    finally { frame.Continue = false; }
                }
            }
            catch (Exception ex) { captured ??= ex; }
            finally
            {
                try { dispatcher.InvokeShutdown(); } catch { /* best-effort */ }
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();

        Assert.True(done.Wait(TimeSpan.FromSeconds(60), ct), "STA benchmark timed out");
        if (captured is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(captured).Throw();
    }
}

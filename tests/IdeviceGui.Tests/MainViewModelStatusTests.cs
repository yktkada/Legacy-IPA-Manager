using System.Threading;
using IdeviceGui.ViewModels;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// 审核报告 P1-2：全局未处理异常必须"状态红字 + 日志"两处可见，且
/// ①从后台线程进来也不能把日志丢掉 ②不能因为重复订阅而出现两条。
/// 说明：测试进程里没有 WPF Application，<c>RunOnUi</c> 会直接在当前线程执行 ——
/// 这条覆盖的是**事件接线 + 双重订阅**，UI 线程切换由代码里的 Dispatcher 分支保证。
/// </summary>
[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class MainViewModelStatusTests
{
    [Fact]
    public void 全局异常从后台线程上报_状态红字且日志只有一条()
    {
        MainViewModel.RunOnUiOverrideForTest = a => { a(); return true; };
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var thread = new Thread(() => App.ReportUnhandled(new InvalidOperationException("模拟后台崩溃")))
            {
                IsBackground = true,
            };
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(5)), "后台线程应结束");

            Assert.True(vm.StatusIsError);
            Assert.Contains("模拟后台崩溃", vm.StatusMessage);

            // 双重订阅回归（原来 ClearDoneCommand.Failed += 了两次）
            Assert.Equal(1, vm.LogLines.Count(line => line.Text.Contains("模拟后台崩溃")));
            Assert.Contains(vm.LogLines.Select(l => l.Text), line => line.Contains("未处理异常"));
        }
        finally
        {
            MainViewModel.RunOnUiOverrideForTest = null;
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task BeginDragSelection_隐藏已选追加行可作为拖动锚点并切换可见行()
    {
        using var ws = new TestWorkspace("mv-drag-hidden-anchor");
        using var db = IdeviceGui.Services.Data.AppDatabase.Open(ws.Full("library.db"));
        var ipaRootDir = ws.Full("ipa-root");
        System.IO.Directory.CreateDirectory(ipaRootDir);
        var root = IdeviceGui.Services.Data.ScanRootStore.Add(db, ipaRootDir).Row!;
        var hiddenPath = ws.Full("ipa-root/HiddenApp.ipa");
        var visiblePath = ws.Full("ipa-root/VisibleApp.ipa");
        System.IO.File.WriteAllBytes(hiddenPath, [1, 2, 3]);
        System.IO.File.WriteAllBytes(visiblePath, [4, 5, 6]);
        IdeviceGui.Services.Data.PackageStore.Save(db, new[]
        {
            new IdeviceGui.Services.Data.PackageRow
            {
                ScanRootId = root.Id,
                FilePath = hiddenPath,
                FileName = "HiddenApp.ipa",
                NormalizedPath = hiddenPath,
                BundleId = "com.test.hidden",
                DisplayName = "Hidden App",
                Version = "1.0",
                ParseState = "Ok",
                ExistsFlag = true,
            },
            new IdeviceGui.Services.Data.PackageRow
            {
                ScanRootId = root.Id,
                FilePath = visiblePath,
                FileName = "VisibleApp.ipa",
                NormalizedPath = visiblePath,
                BundleId = "com.test.visible",
                DisplayName = "Visible App",
                Version = "1.0",
                ParseState = "Ok",
                ExistsFlag = true,
            },
        });

        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            // 先全量同步两行并开启多选、选中 HiddenApp，然后搜索 VisibleApp 让 HiddenApp 成为隐藏已选追加行
            var loadMethod = typeof(MainViewModel).GetMethod(
                "SyncLibraryAsync",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var allRows = IdeviceGui.Services.Data.PackageStore.LoadAll(db);
            await (System.Threading.Tasks.Task)loadMethod.Invoke(vm, new object[] { allRows })!;

            vm.ToggleMultiSelectMode();
            var hiddenRow = vm.LibraryRows.Single(r => r.BundleId == "com.test.hidden");
            var visibleRow = vm.LibraryRows.Single(r => r.BundleId == "com.test.visible");
            Assert.True(vm.ToggleLibraryMultiSelect(hiddenRow));

            // 使用同步筛选让 VisibleApp 保留在可见主区、HiddenApp 成为追加区行
            vm.LibrarySearchText = "Visible";
            // 手动触发一次立即刷新（跳过测试环境无定时器防抖）
            var refreshMethod = typeof(MainViewModel).GetMethod(
                "RefreshLibraryRows",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            refreshMethod.Invoke(vm, new object[] { true });

            Assert.True(vm.BeginDragSelection(hiddenRow));
            vm.SelectDragRange(hiddenRow, visibleRow);

            Assert.True(visibleRow.IsMultiSelected);
            Assert.False(hiddenRow.IsMultiSelected);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task ProbeFileReachableAsync_阻塞慢盘连点时只保留单一在途探测任务()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        using var gate = new ManualResetEventSlim(false);
        var probeInvocations = 0;
        vm.SingleFileProbeTimeoutForTest = TimeSpan.FromMilliseconds(25);
        vm.FileExistsProbeForTest = _ =>
        {
            Interlocked.Increment(ref probeInvocations);
            gate.Wait(TimeSpan.FromSeconds(5));
            return false;
        };

        try
        {
            for (var i = 0; i < 6; i++)
            {
                var r = await vm.ProbeFileReachableAsync(@"Z:\slow-share\pkg.ipa");
                Assert.Equal(MainViewModel.FileReachability.TimedOut, r);
            }

            Assert.Equal(1, probeInvocations);
            Assert.True(vm.ActiveInFlightProbeCountForTest <= 1);
        }
        finally
        {
            gate.Set();
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task 手动扫描互斥占位时_刷新命令不可执行且直接调用给出等待提示()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var flagField = typeof(MainViewModel).GetField("_manualScanRunning", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            flagField.SetValue(vm, 1);

            Assert.False(vm.RescanCommand.CanExecute(null));
            Assert.False(vm.RescanAllCommand.CanExecute(null));

            await vm.ManualScanAsync();
            Assert.Equal(IdeviceGui.Resources.Strings.Main_Status_ScanBusyWait, vm.StatusMessage);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task FlushSettingsAsync_写入失败时保留待写键值以便后续重试()
    {
        using var ws = new TestWorkspace("mv-settings-retry");
        var dbPath = ws.Full("library.db");
        var db = IdeviceGui.Services.Data.AppDatabase.Open(dbPath);
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        var unhandledReports = new List<string>();
        void CaptureUnhandled(string msg) => unhandledReports.Add(msg);
        App.UnhandledErrorReported += CaptureUnhandled;
        try
        {
            typeof(MainViewModel).GetField("_db", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(vm, db);
            var saveSetting = typeof(MainViewModel).GetMethod("SaveSetting", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

            // 让底层 Write 在释放后抛 ObjectDisposedException，模拟落库失败
            db.Dispose();
            saveSetting.Invoke(vm, new object[] { "Grid.RowHeight", "40" });
            await Assert.ThrowsAsync<ObjectDisposedException>(() => vm.FlushSettingsAsync());

            // 即使后台 SafeFireAndForget 恢复跑完，也不应再通过静态 App.UnhandledErrorReported 二次广播/串台
            await Task.Delay(30, TestContext.Current.CancellationToken);
            Assert.Empty(unhandledReports);

            var pendingField = typeof(MainViewModel).GetField("_pendingSettingsWrites", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
            var pending = (List<MainViewModel.PendingSettingWrite>)pendingField.GetValue(vm)!;
            Assert.Contains(pending, kv => kv.Key == "Grid.RowHeight" && kv.Value == "40");
        }
        finally
        {
            App.UnhandledErrorReported -= CaptureUnhandled;
            vm.DetachAppEvents();
        }
    }
}

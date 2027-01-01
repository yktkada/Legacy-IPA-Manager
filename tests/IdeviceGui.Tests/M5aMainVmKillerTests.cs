using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Diagnostics;
using IdeviceGui.Services.Groups;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class M5aMainVmKillerTests
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void SetField<T>(MainViewModel vm, string name, T value)
        => typeof(MainViewModel).GetField(name, PrivateInstance)!.SetValue(vm, value);

    private static T GetField<T>(MainViewModel vm, string name)
        => (T)typeof(MainViewModel).GetField(name, PrivateInstance)!.GetValue(vm)!;

    private static MethodInfo GetMethod(string name, params Type[] paramTypes)
        => paramTypes.Length > 0
            ? typeof(MainViewModel).GetMethod(name, PrivateInstance, paramTypes)!
            : typeof(MainViewModel).GetMethod(name, PrivateInstance)!;

    private static async Task<T> WithTimeout<T>(Task<T> task, int seconds = 5)
        => await task.WaitAsync(TimeSpan.FromSeconds(seconds), TestContext.Current.CancellationToken);

    private static async Task WithTimeout(Task task, int seconds = 5)
        => await task.WaitAsync(TimeSpan.FromSeconds(seconds), TestContext.Current.CancellationToken);

    private static (DeviceQueueViewModel QueueVm, DeviceInfo Info) AddOnlineDevice(
        MainViewModel vm, string udid = "udid-m5a-1", string version = "8.0", long freeBytes = 1024L * 1024 * 1024)
    {
        var info = new DeviceInfo
        {
            Udid = udid,
            Name = "TestPad",
            Product = "iPad3,1",
            Version = version,
            Online = true,
        };
        info.SetSpace(new DiskUsage(true, freeBytes * 2, freeBytes));
        var qvm = new DeviceQueueViewModel(vm.QueueServiceForTest, info);
        vm.Devices.Add(qvm);
        vm.SelectedDevice = qvm;
        return (qvm, info);
    }

    // ── [P1-09] RecoverCorruptDatabaseAfterQuickCheckAsync ───────────────────

    [Fact]
    public async Task P1_09_坏库恢复超时时_立栅栏停扫并中止重建不替换旧库()
    {
        using var ws = new TestWorkspace("m5a-p109-abort");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        var scanGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            vm.CorruptDbRecoveryDrainTimeoutForTest = TimeSpan.FromMilliseconds(120);
            vm.SetActiveScanTaskForTest(scanGate.Task);

            var stopCts = new CancellationTokenSource();
            SetField<CancellationTokenSource?>(vm, "_scanStopAndSaveCts", stopCts);
            typeof(MainViewModel).GetProperty("IsScanningLibrary")!.SetValue(vm, true);

            await WithTimeout(vm.RecoverCorruptDatabaseAfterQuickCheckAsync(db, "page corrupt"));

            Assert.True(stopCts.IsCancellationRequested, "应先调用 RequestStopAndSaveScan 取消在跑扫描");
            Assert.True(vm.IsDbRecoveryBarrierActiveForTest, "中止自动恢复后应保持恢复栅栏阻止新写库");
            Assert.Same(db, vm.DatabaseForTest);
            Assert.True(vm.StatusIsError);
            // 旧库未被释放/替换，仍可正常查询
            Assert.True(db.RunQuickCheck(out _));
            Assert.False(vm.RescanCommand.CanExecute(null));
        }
        finally
        {
            scanGate.TrySetResult();
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task P1_09_坏库恢复等待在途任务排空后_成功备份并重建新库()
    {
        using var ws = new TestWorkspace("m5a-p109-ok");
        var dbPath = ws.Full("library.db");
        var db = AppDatabase.Open(dbPath);
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        var scanGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dbBgGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            vm.CorruptDbRecoveryDrainTimeoutForTest = TimeSpan.FromSeconds(3);
            vm.SetActiveScanTaskForTest(scanGate.Task);

            var trackMethod = GetMethod("TrackBackgroundDbTask", typeof(Func<Task>));
            _ = (Task)trackMethod.Invoke(vm, new object[] { new Func<Task>(() => dbBgGate.Task) })!;

            var recoverTask = vm.RecoverCorruptDatabaseAfterQuickCheckAsync(db, "simulated corruption");

            // 确认栅栏已立起且尚未换库
            Assert.True(vm.IsDbRecoveryBarrierActiveForTest);
            Assert.Same(db, vm.DatabaseForTest);
            Assert.False(recoverTask.IsCompleted);

            // 依次排空扫描与后台 DB 任务
            scanGate.TrySetResult();
            dbBgGate.TrySetResult();
            await WithTimeout(recoverTask);

            Assert.False(vm.IsDbRecoveryBarrierActiveForTest);
            Assert.NotNull(vm.DatabaseForTest);
            Assert.NotSame(db, vm.DatabaseForTest);
            Assert.NotNull(vm.DatabaseForTest!.RecoveredFromCorruptionBackupPath);
            Assert.True(File.Exists(vm.DatabaseForTest.RecoveredFromCorruptionBackupPath));
        }
        finally
        {
            scanGate.TrySetResult();
            dbBgGate.TrySetResult();
            vm.DatabaseForTest?.Dispose();
            vm.DetachAppEvents();
        }
    }

    // ── [P1-10] 统一扫描互斥 ─────────────────────────────────────────────────

    [Fact]
    public async Task P1_10_在跑扫描占位时_启动扫描与手动扫描和IPC刷新均被互斥拦截()
    {
        using var ws = new TestWorkspace("m5a-p110");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        var activeScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            // 仅设置 _activeScanTask（_manualScanRunning 仍为 0）模拟启动扫描占槽窗口
            vm.SetActiveScanTaskForTest(activeScan.Task);

            Assert.False(vm.RescanCommand.CanExecute(null));
            Assert.False(vm.RescanAllCommand.CanExecute(null));

            var runScanTracked = GetMethod("RunScanTrackedAsync");
            await WithTimeout((Task)runScanTracked.Invoke(vm, new object[] { true, true, false })!);
            Assert.Equal(Strings.Main_Status_ScanBusyWait, vm.StatusMessage);

            await WithTimeout(vm.ManualScanAsync());
            Assert.Equal(Strings.Main_Status_ScanBusyWait, vm.StatusMessage);

            var ipcRes = await WithTimeout(vm.RefreshFromIpcAsync(TestContext.Current.CancellationToken));
            Assert.False(ipcRes.Ok);
            Assert.Equal("busy", ipcRes.Error);

            activeScan.TrySetResult();
            await WithTimeout(activeScan.Task);

            Assert.True(vm.RescanCommand.CanExecute(null));
            Assert.True(vm.RescanAllCommand.CanExecute(null));
        }
        finally
        {
            activeScan.TrySetResult();
            vm.DetachAppEvents();
        }
    }

    // ── [P1-11] 串行设置写入 + 后台 DB 任务跟踪与 ShutdownAsync ──────────────

    [Fact]
    public async Task P1_11_LibraryRowHeight与ToggleLogMode经串行队列落库且最新值生效()
    {
        using var ws = new TestWorkspace("m5a-p111-settings");
        var dbPath = ws.Full("library.db");
        using var db = AppDatabase.Open(dbPath);
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);

            // 连续修改行高与日志模式，交错进入 ShutdownAsync
            vm.LibraryRowHeight = 20;
            vm.LibraryRowHeight = 44;
            await WithTimeout((Task)GetMethod("ToggleLogModeAsync").Invoke(vm, null)!);
            await WithTimeout(vm.ShutdownAsync());

            Assert.True(vm.IsShutdownCompletedForTest);
            Assert.False(vm.HasShutdownIncompleteForTest);

            using var verifyDb = AppDatabase.Open(dbPath);
            Assert.Equal("44", SettingsStore.GetString(verifyDb, LibraryPrefs.RowHeightSettingKey));
            Assert.Equal(LogFilter.ToSettingValue(LogMode.Detail), SettingsStore.GetString(verifyDb, SettingsStore.LogPanelMode));
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task P1_11_ShutdownAsync等待后台DB任务超时时跳过Dispose防ODE()
    {
        using var ws = new TestWorkspace("m5a-p111-timeout");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        var bgGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            var trackMethod = GetMethod("TrackBackgroundDbTask", typeof(Func<Task>));
            _ = (Task)trackMethod.Invoke(vm, new object[] { new Func<Task>(() => bgGate.Task) })!;

            await WithTimeout(vm.ShutdownAsync(totalBudget: TimeSpan.FromMilliseconds(100)));

            Assert.True(vm.IsShutdownCompletedForTest);
            Assert.True(vm.HasShutdownIncompleteForTest);
            // 数据库未被强行 Dispose，仍可安全读取
            Assert.True(db.RunQuickCheck(out _));
        }
        finally
        {
            bgGate.TrySetResult();
            vm.DetachAppEvents();
        }
    }

    // ── [P1-12] DeleteMissingRecordsAsync 与扫描互斥 ─────────────────────────

    [Fact]
    public async Task P1_12_扫描期间DeleteMissingRecordsAsync被互斥拒绝且不删库()
    {
        using var ws = new TestWorkspace("m5a-p112");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var rootDir = ws.Full("ipa-root");
        Directory.CreateDirectory(rootDir);
        var root = ScanRootStore.Add(db, rootDir).Row!;
        var missingPath = ws.Full("ipa-root/gone.ipa");
        PackageStore.Save(db, new[]
        {
            new PackageRow
            {
                ScanRootId = root.Id,
                FilePath = missingPath,
                FileName = "gone.ipa",
                NormalizedPath = missingPath,
                BundleId = "com.test.gone",
                DisplayName = "Gone App",
                Version = "1.0",
                ParseState = "Ok",
                ExistsFlag = false,
            },
        });

        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        var activeScan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            vm.SetActiveScanTaskForTest(activeScan.Task);

            var deletedWhileScanning = await WithTimeout(vm.DeleteMissingRecordsAsync());
            Assert.Equal(0, deletedWhileScanning);
            Assert.Equal(Strings.Main_Status_ScanBusyWait, vm.StatusMessage);
            Assert.Single(PackageStore.LoadAll(db));

            // 扫描结束后应允许删除缺失记录
            activeScan.TrySetResult();
            var deletedAfterScan = await WithTimeout(vm.DeleteMissingRecordsAsync());
            Assert.Equal(1, deletedAfterScan);
            Assert.Empty(PackageStore.LoadAll(db));
        }
        finally
        {
            activeScan.TrySetResult();
            vm.DetachAppEvents();
        }
    }

    // ── [P2] AppendShutdownLog ───────────────────────────────────────────────

    [Fact]
    public async Task P2_关窗期AppendShutdownLog保留程序退出日志而普通AppendLog仍丢弃()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            await WithTimeout(vm.ShutdownAsync());
            vm.AppendLogForTest("迟到普通日志");

            Assert.Contains(vm.AllLogLines, l => l.Text == "程序退出");
            Assert.DoesNotContain(vm.AllLogLines, l => l.Text == "迟到普通日志");
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── [P2] RefreshDeviceAppsAsync & ScheduleReconnectResume CTS 安全释放 ───

    [Fact]
    public async Task P2_CancelReconnectResume与Shutdown并发取消不抛ODE()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var ct = TestContext.Current.CancellationToken;
            var (qvm, _) = AddOnlineDevice(vm, "udid-reconnect-1");
            var schedule = GetMethod("ScheduleReconnectResume");
            var cancel = GetMethod("CancelReconnectResume");

            using var go = new ManualResetEventSlim(false);
            using var stopCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

            var schedulerTask = Task.Run(() =>
            {
                go.Wait(stopCts.Token);
                for (var i = 0; i < 60 && !stopCts.IsCancellationRequested; i++)
                {
                    schedule.Invoke(vm, new object[] { qvm });
                    if ((i & 3) == 0) Thread.Yield();
                }
            }, ct);

            var cancellerTask = Task.Run(() =>
            {
                go.Wait(stopCts.Token);
                for (var i = 0; i < 60 && !stopCts.IsCancellationRequested; i++)
                {
                    cancel.Invoke(vm, new object[] { "udid-reconnect-1" });
                    if ((i & 3) == 0) Thread.Yield();
                }
            }, ct);

            var shutdownTask = Task.Run(async () =>
            {
                go.Wait(stopCts.Token);
                await vm.ShutdownAsync();
            }, ct);

            go.Set();
            await WithTimeout(Task.WhenAll(schedulerTask, cancellerTask, shutdownTask));
            Assert.True(vm.IsShutdownCompletedForTest);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── [P2] ApplySettings(draft, persist: false) 不触发写库 ─────────────────

    [Fact]
    public void P2_ApplySettings预览模式不向设置队列写入MergeSameBundle()
    {
        using var ws = new TestWorkspace("m5a-p2-preview");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            var draft = vm.CaptureSettings();
            draft.BundleDisplayMode = LibraryBundleDisplayMode.Collapsed;

            vm.ApplySettings(draft, persist: false);

            Assert.Equal(LibraryBundleDisplayMode.Collapsed, vm.LibraryBundleDisplayMode);
            var pending = GetField<List<MainViewModel.PendingSettingWrite>>(vm, "_pendingSettingsWrites");
            Assert.Empty(pending);
            Assert.Null(SettingsStore.GetString(db, "Grid.MergeSameBundle"));
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── [P2] RenameGroup / DeleteGroup 单次重建不闪回 ────────────────────────

    [Fact]
    public void P2_RenameGroup与DeleteGroup只触发单次重建且不闪回全部()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var rebuildCount = 0;
            var activeHistory = new List<string>();
            vm.LibraryRebuildCompleted += (_, _) => rebuildCount++;
            vm.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(MainViewModel.ActiveGroupName))
                    activeHistory.Add(vm.ActiveGroupName);
            };

            // 准备一个带成员的分组并设为活跃
            var row = new LibraryRow { Id = 1, BundleId = "com.test.g", Name = "G", FilePath = @"C:\g.ipa", ExistsFlag = true };
            var groupFile = GetField<GroupFile>(vm, "_groupFile");
            groupFile.Groups.Add(new UserGroup { Name = "旧组" });
            var groupIds = GetField<Dictionary<string, HashSet<long>>>(vm, "_groupRowIds");
            groupIds["旧组"] = new HashSet<long> { row.Id };
            GetMethod("RebuildGroupOptions").Invoke(vm, new object[] { false });
            SetField(vm, "_activeGroupName", "旧组");

            rebuildCount = 0;
            activeHistory.Clear();
            Assert.Null(vm.RenameGroup("旧组", "新组"));
            Assert.Equal("新组", vm.ActiveGroupName);
            Assert.Equal(1, rebuildCount);
            Assert.DoesNotContain(Strings.Main_Group_All, activeHistory);

            rebuildCount = 0;
            Assert.Null(vm.DeleteGroup("新组"));
            Assert.Equal(Strings.Main_Group_All, vm.ActiveGroupName);
            Assert.Equal(1, rebuildCount);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── [P2] CheckBatchFilesReachableAsync 按 rootKey 并行独立探测 ───────────

    [Fact]
    public async Task P2_CheckBatchFilesReachableAsync_坏盘超时不阻塞健康盘()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        using var slowGate = new ManualResetEventSlim(false);
        try
        {
            vm.BatchFileProbeTimeoutForTest = TimeSpan.FromMilliseconds(80);
            vm.FileExistsProbeForTest = p =>
            {
                if (p.StartsWith(@"Z:\", StringComparison.OrdinalIgnoreCase))
                {
                    slowGate.Wait(TimeSpan.FromSeconds(5));
                    return false;
                }
                return true;
            };

            var rows = new List<LibraryRow>
            {
                new() { Id = 1, FilePath = @"Z:\stalled\bad.ipa", ExistsFlag = true },
                new() { Id = 2, FilePath = @"C:\ok\good.ipa", ExistsFlag = true },
            };
            var checkBatch = GetMethod("CheckBatchFilesReachableAsync");
            var res = await WithTimeout((Task<(List<LibraryRow> Ready, bool TimedOut, string? TimedOutPath)>)checkBatch.Invoke(vm, new object[] { rows })!);

            Assert.True(res.TimedOut);
            Assert.StartsWith(@"Z:\", res.TimedOutPath);
            Assert.Single(res.Ready);
            Assert.Equal(@"C:\ok\good.ipa", res.Ready[0].FilePath);

            // 健康盘 C:\ 未被熔断
            var singleProbe = await WithTimeout(vm.ProbeFileReachableAsync(@"C:\ok\good2.ipa"));
            Assert.Equal(MainViewModel.FileReachability.Reachable, singleProbe);
        }
        finally
        {
            slowGate.Set();
            vm.DetachAppEvents();
        }
    }

    // ── [P2] ToggleLibraryQueueAsync 前置校验通过后才取消旧任务 ──────────────

    [Fact]
    public async Task P2_ToggleLibraryQueueAsync_新包校验失败时保留同BundleId旧任务()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            vm.FileExistsProbeForTest = _ => true;
            var (qvm, _) = AddOnlineDevice(vm, "udid-toggle-1", version: "6.0");

            var oldRow = new LibraryRow
            {
                Id = 1,
                BundleId = "com.test.same",
                Name = "Old Ok",
                FilePath = @"C:\ipa\old.ipa",
                Version = "1.0",
                MinOs = "5.0",
                ExistsFlag = true,
            };
            var enq = vm.QueueServiceForTest.Enqueue(qvm.Device.Udid, JobKind.Install, oldRow.BundleId, oldRow.FilePath, packageKey: oldRow.FilePath);
            qvm.AddJob(enq.Item);

            // 新包要求 iOS 9.0 > 设备 6.0，校验必失败
            var newRowIncompatible = new LibraryRow
            {
                Id = 2,
                BundleId = "com.test.same",
                Name = "New Too High",
                FilePath = @"C:\ipa\new.ipa",
                Version = "2.0",
                MinOs = "9.0",
                ExistsFlag = true,
            };

            await WithTimeout(vm.ToggleLibraryQueueAsync(newRowIncompatible));

            var liveJob = Assert.Single(vm.QueueServiceForTest.Snapshot(qvm.Device.Udid));
            Assert.Equal(enq.Item.Id, liveJob.Id);
            Assert.False(liveJob.Status.IsFinished());
            Assert.True(vm.StatusIsError);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── [P2] RefreshDevicesForInstallDialogAsync 等待补跑的完整刷新 ──────────

    [Fact]
    public async Task P2_RefreshDevicesForInstallDialogAsync_互斥冲突时等待补跑完整刷新完成()
    {
        var fake = new BlockingListCliRunner();
        var vm = new MainViewModel(fake, new FakeAfcHelper());
        try
        {
            var pollTask = (Task)GetMethod("RefreshDevicesCoreAsync").Invoke(vm, new object[] { true, false, null! })!;
            await WithTimeout(fake.FirstCallStarted.Task);

            var dialogTask = vm.RefreshDevicesForInstallDialogAsync();
            Assert.False(dialogTask.IsCompleted, "互斥冲突时不得立即返回已完成任务");

            fake.FirstCallGate.TrySetResult();
            await WithTimeout(pollTask);
            await WithTimeout(dialogTask);
            Assert.True(fake.CallCount >= 2, "应等待补跑的完整刷新至少完成第 2 次枚举");
        }
        finally
        {
            fake.FirstCallGate.TrySetResult();
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task P2_RefreshDeviceAppsAsync与Shutdown并发取消不抛ODE()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var (qvm, _) = AddOnlineDevice(vm, "udid-apps-cancel");
            qvm.Apply(new InstalledAppsEvent(
                qvm.Device.Udid,
                Enumerable.Range(0, 200)
                    .Select(i => new InstalledApp($"com.test.app{i}", "1.0", true, $"App {i}"))
                    .ToList()));

            var refreshMethod = GetMethod("RefreshDeviceAppsAsync");
            var t1 = (Task)refreshMethod.Invoke(vm, null)!;
            var t2 = (Task)refreshMethod.Invoke(vm, null)!;
            await WithTimeout(vm.ShutdownAsync());
            await WithTimeout(Task.WhenAll(t1, t2));

            Assert.True(vm.IsShutdownCompletedForTest);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── [P2] 3 个批量入队方法不把 AlreadyQueued 计入新增数 ───────────────────

    [Fact]
    public async Task P2_三个批量入队方法不把AlreadyQueued计入已入队数量()
    {
        var cli = new BlockingProbeCliRunner("udid-batch-1");
        var vm = new MainViewModel(cli, new FakeAfcHelper());
        try
        {
            vm.FileExistsProbeForTest = _ => true;
            var (qvm, _) = AddOnlineDevice(vm, "udid-batch-1");

            var existingRow = new LibraryRow
            {
                Id = 1, BundleId = "com.test.a", Name = "App A", FilePath = @"C:\a.ipa", ExistsFlag = true, IsMultiSelected = true,
            };
            var newRow = new LibraryRow
            {
                Id = 2, BundleId = "com.test.b", Name = "App B", FilePath = @"C:\b.ipa", ExistsFlag = true, IsMultiSelected = true,
            };
            var qItem = vm.QueueServiceForTest.Enqueue(qvm.Device.Udid, JobKind.Install, existingRow.BundleId, existingRow.FilePath, packageKey: existingRow.FilePath);
            qItem.Item.Status = QueueStatus.Installing;
            qvm.AddJob(qItem.Item);

            vm.LibraryViewForTest.ReplaceAll(new[]
            {
                new PackageRow { Id = 1, FilePath = existingRow.FilePath, FileName = "a.ipa", NormalizedPath = existingRow.FilePath, BundleId = existingRow.BundleId, DisplayName = "App A", ParseState = "Ok", ExistsFlag = true },
                new PackageRow { Id = 2, FilePath = newRow.FilePath, FileName = "b.ipa", NormalizedPath = newRow.FilePath, BundleId = newRow.BundleId, DisplayName = "App B", ParseState = "Ok", ExistsFlag = true },
            });
            vm.ToggleMultiSelectMode();
            foreach (var r in vm.LibraryViewForTest.AllFiles)
                r.IsMultiSelected = true;

            await WithTimeout(vm.EnqueueSelectionToDeviceAsync(qvm));
            Assert.Equal(Strings.Format(nameof(Strings.Main_Status_BatchQueuedSingleFormat), qvm.Device.ShortName, 1), vm.StatusMessage);

            // 等待队列泵在 ProbeAsync 上稳定挂起（此时新入队项已由 TryTakeNext 持锁切至 VerifyDevice，不再推进到源文件存在检查）
            await WithTimeout(cli.ProbeStarted);
            Assert.All(vm.QueueServiceForTest.Snapshot(qvm.Device.Udid), item => Assert.True(item.Status.IsInFlight()));

            // 全部处于在飞（AlreadyRunning）→ 多设备批量入队应统计为 0 个新增
            await WithTimeout(vm.EnqueueSelectionToUdidsAsync(new[] { qvm.Device.Udid }));
            Assert.Equal(Strings.Format(nameof(Strings.Main_Status_BatchQueuedMultiFormat), 2, 1, 0), vm.StatusMessage);
        }
        finally
        {
            await WithTimeout(vm.ShutdownAsync());
            cli.Release();
            vm.DetachAppEvents();
        }
    }

    // ── [P2] ReleaseIconsOutsideWindow 释放筛选移除行（idx == -1） ───────────

    [Fact]
    public void P2_ReleaseIconsOutsideWindow_顶部窗口仍释放被筛选移除行的图标引用()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var visibleRow = new LibraryRow { Id = 1, Name = "Visible", Icon = new object() };
            var filteredOutRow = new LibraryRow { Id = 2, Name = "Hidden", Icon = new object() };

            var rowsList = GetField<VirtualLibraryList>(vm, "_libraryRows");
            rowsList.ReplaceAll(new[] { visibleRow }, new Dictionary<LibraryRow, int> { [visibleRow] = 0 });

            var withIcons = GetField<HashSet<LibraryRow>>(vm, "_rowsWithAssignedIcon");
            withIcons.Add(visibleRow);
            withIcons.Add(filteredOutRow);

            GetMethod("ReleaseIconsOutsideWindow").Invoke(vm, new object[] { 0, 10 });

            Assert.NotNull(visibleRow.Icon);
            Assert.Null(filteredOutRow.Icon);
            Assert.DoesNotContain(filteredOutRow, withIcons);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    private sealed class BlockingProbeCliRunner(string udid) : ICliRunner
    {
        private readonly TaskCompletionSource _probeStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _probeGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly DeviceProbe _probe = new(true, "TestPad", "iPad3,1", "8.0", "armv7");

        public Task ProbeStarted => _probeStarted.Task;
        public void Release() => _probeGate.TrySetResult();

        public Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(new[] { udid });

        public async Task<DeviceProbe> ProbeAsync(string targetUdid, CancellationToken ct = default)
        {
            _probeStarted.TrySetResult();
            await _probeGate.Task.WaitAsync(ct).ConfigureAwait(false);
            return _probe;
        }

        public Task<DeviceProbe> ProbeKnownPresentAsync(string targetUdid, CancellationToken ct = default)
            => ProbeAsync(targetUdid, ct);

        public Task<DiskUsage> QueryDiskUsageAsync(string targetUdid, CancellationToken ct = default)
            => Task.FromResult(new DiskUsage(true, 2L * 1024 * 1024 * 1024, 1024L * 1024 * 1024));

        public Task<BatteryUsage> ReadBatteryUsageAsync(string targetUdid, CancellationToken ct = default) => Task.FromResult(BatteryUsage.Unknown);
        public Task<BatteryHealth> ReadBatteryHealthAsync(string targetUdid, CancellationToken ct = default) => Task.FromResult(BatteryHealth.Unknown);
        public Task<BatterySpec> ReadBatterySpecAsync(string targetUdid, CancellationToken ct = default) => Task.FromResult(BatterySpec.Unknown);

        public Task<InstallOutcome> InstallAsync(
            string targetUdid, string ipaPath, IProgress<string>? log, IProgress<double>? percent, CancellationToken ct, TimeSpan? idleTimeout = null)
            => Task.FromResult(new InstallOutcome(0, false, null, false));

        public Task<UninstallOutcome> UninstallAsync(string targetUdid, string bundleId, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new UninstallOutcome(0, false, null, false));

        public Task<string?> ListInstalledXmlAsync(string targetUdid, CancellationToken ct)
            => Task.FromResult<string?>(null);
    }

    private sealed class BlockingListCliRunner : ICliRunner
    {
        public TaskCompletionSource FirstCallStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstCallGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int CallCount;

        public async Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct = default)
        {
            var n = Interlocked.Increment(ref CallCount);
            if (n == 1)
            {
                FirstCallStarted.TrySetResult();
                await FirstCallGate.Task.WaitAsync(ct).ConfigureAwait(false);
            }
            return Array.Empty<string>();
        }

        public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct = default) => Task.FromResult(DeviceProbe.Missing);
        public Task<DeviceProbe> ProbeKnownPresentAsync(string udid, CancellationToken ct = default) => Task.FromResult(DeviceProbe.Missing);
        public Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct = default) => Task.FromResult(DiskUsage.Unknown);
        public Task<BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct = default) => Task.FromResult(BatteryUsage.Unknown);
        public Task<BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct = default) => Task.FromResult(BatteryHealth.Unknown);
        public Task<BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct = default) => Task.FromResult(BatterySpec.Unknown);
        public Task<InstallOutcome> InstallAsync(
            string udid, string ipaPath, IProgress<string>? log, IProgress<double>? percent, CancellationToken ct, TimeSpan? idleTimeout = null)
            => Task.FromResult(new InstallOutcome(0, false, null, false));
        public Task<UninstallOutcome> UninstallAsync(string udid, string bundleId, IProgress<string>? log, CancellationToken ct)
            => Task.FromResult(new UninstallOutcome(0, false, null, false));
        public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct)
            => Task.FromResult<string?>(null);
    }
}

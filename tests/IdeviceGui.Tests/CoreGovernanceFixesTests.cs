using System.Reflection;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class CoreGovernanceFixesTests
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static void SetField<T>(MainViewModel vm, string name, T value)
        => typeof(MainViewModel).GetField(name, PrivateInstance)!.SetValue(vm, value);

    private static T GetField<T>(object target, string name)
        => (T)target.GetType().GetField(name, PrivateInstance)!.GetValue(target)!;

    private static async Task WithTimeout(Task task, int seconds = 20)
        => await task.WaitAsync(TimeSpan.FromSeconds(seconds), TestContext.Current.CancellationToken);

    private static async Task<T> WithTimeout<T>(Task<T> task, int seconds = 20)
        => await task.WaitAsync(TimeSpan.FromSeconds(seconds), TestContext.Current.CancellationToken);

    // ── 1(a) MainViewModel bad-DB recovery narrow race & ShutdownAsync ──────

    [Fact]
    public async Task CorruptDbRecovery_AbortedThenShutdown_KeepsBarrierAndSkipsDbDispose()
    {
        using var ws = new TestWorkspace("corefix-recover-abort-shutdown");
        using var db = AppDatabase.Open(ws.Full("library.db"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        var scanGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            vm.CorruptDbRecoveryDrainTimeoutForTest = TimeSpan.FromMilliseconds(100);
            vm.SetActiveScanTaskForTest(scanGate.Task);

            await WithTimeout(vm.RecoverCorruptDatabaseAfterQuickCheckAsync(db, "page corrupt"));
            Assert.True(vm.IsDbRecoveryBarrierActiveForTest);
            Assert.False(db.IsDisposed);

            // Second call after abort must return immediately without clearing barrier
            await WithTimeout(vm.RecoverCorruptDatabaseAfterQuickCheckAsync(db, "page corrupt again"));
            Assert.True(vm.IsDbRecoveryBarrierActiveForTest);

            // Even after scan completes, ShutdownAsync must not dispose DB after aborted recovery
            scanGate.TrySetResult();
            await WithTimeout(vm.ShutdownAsync());
            Assert.True(vm.IsShutdownCompletedForTest);
            Assert.True(vm.IsDbRecoveryBarrierActiveForTest);
            Assert.False(db.IsDisposed);
        }
        finally
        {
            scanGate.TrySetResult();
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task CorruptDbRecovery_DbAlreadyReplacedBeforeRun_DoesNotLatchBarrier()
    {
        using var ws = new TestWorkspace("corefix-recover-replaced");
        using var oldDb = AppDatabase.Open(ws.Full("old.db"));
        using var newDb = AppDatabase.Open(ws.Full("new.db"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            SetField<AppDatabase?>(vm, "_db", newDb);
            await WithTimeout(vm.RecoverCorruptDatabaseAfterQuickCheckAsync(oldDb, "stale db"));

            Assert.False(vm.IsDbRecoveryBarrierActiveForTest);
            Assert.Same(newDb, vm.DatabaseForTest);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── 1(b) AppDatabase.Dispose TimeoutException & IpaScanner IsDisposed ───

    [Fact]
    public async Task AppDatabase_Dispose_CatchesWriteLockTimeoutWithoutThrowing()
    {
        using var ws = new TestWorkspace("corefix-db-dispose-timeout");
        var db = AppDatabase.Open(ws.Full("library.db"));
        var lockAcquired = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var prevWaitMs = db.WriteWaitMsOverrideForTests;
        Task? writerTask = null;
        try
        {
            db.WriteWaitMsOverrideForTests = 100;
            writerTask = Task.Run(() => db.Write(_ =>
            {
                lockAcquired.TrySetResult();
                releaseLock.Task.GetAwaiter().GetResult();
                return 0;
            }), TestContext.Current.CancellationToken);

            await WithTimeout(lockAcquired.Task);

            // Dispose must swallow EnterWrite TimeoutException and not throw
            var disposeEx = Record.Exception(() => db.Dispose());
            Assert.Null(disposeEx);
            Assert.True(db.IsDisposed);

            releaseLock.TrySetResult();
            await WithTimeout(writerTask);
        }
        finally
        {
            releaseLock.TrySetResult();
            if (writerTask is not null)
            {
                try { await WithTimeout(writerTask); } catch { }
            }
            db.WriteWaitMsOverrideForTests = prevWaitMs;
            db.Dispose();
        }
    }

    [Fact]
    public async Task IpaScanner_ImportFileAsync_WhenDatabaseDisposed_ReturnsBusy()
    {
        using var ws = new TestWorkspace("corefix-scanner-disposed");
        var db = AppDatabase.Open(ws.Full("library.db"));
        var scanner = new IpaScanner(db);
        db.Dispose();

        var res = await WithTimeout(scanner.ImportFileAsync(ws.Full("app.ipa"), TestContext.Current.CancellationToken));
        Assert.False(res.Ok);
        Assert.Equal("busy", res.Error);
    }

    // ── 1(c) SettingsWindow.OnOkClick concurrent edit close guard ───────────

    [Fact]
    public void SettingsWindow_ConcurrentEditDuringSave_KeepsDirtyAndBlocksAutoClose()
    {
        // Normal save: editVersion unchanged -> clear _dirty -> close window
        var clearNormal = SettingsWindow.ShouldClearDirtyAfterSave(currentEditVersion: 3, savedEditVersion: 3);
        Assert.True(clearNormal);
        Assert.True(SettingsWindow.ShouldCloseAfterOkSave(isDirty: !clearNormal));

        // Concurrent edit during save: editVersion advanced -> keep _dirty -> keep window open
        var clearConcurrent = SettingsWindow.ShouldClearDirtyAfterSave(currentEditVersion: 4, savedEditVersion: 3);
        Assert.False(clearConcurrent);
        Assert.False(SettingsWindow.ShouldCloseAfterOkSave(isDirty: !clearConcurrent));

        // Localized prompt string must exist and be non-empty
        Assert.False(string.IsNullOrWhiteSpace(Strings.Settings_Status_SavedWithNewEdits));
    }

    // ── 1(d) LibraryView MaxKnownGroups trim semantics ──────────────────────

    [Fact]
    public void LibraryView_MaxKnownGroups_PrunesStaleGroupsAndPreservesExpandedActiveGroup()
    {
        var seed = new List<PackageRow>
        {
            new() { Id = 1, ScanRootId = 1, FilePath = @"C:\lib\a1.ipa", FileName = "a1.ipa", DisplayName = "Alpha", BundleId = "com.a", Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true },
            new() { Id = 2, ScanRootId = 1, FilePath = @"C:\lib\a2.ipa", FileName = "a2.ipa", DisplayName = "Alpha", BundleId = "com.a", Version = "2.0", ParseState = ParseStates.Ok, ExistsFlag = true },
            new() { Id = 3, ScanRootId = 1, FilePath = @"C:\lib\b1.ipa", FileName = "b1.ipa", DisplayName = "Beta", BundleId = "com.b", Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true },
            new() { Id = 4, ScanRootId = 1, FilePath = @"C:\lib\b2.ipa", FileName = "b2.ipa", DisplayName = "Beta", BundleId = "com.b", Version = "2.0", ParseState = ParseStates.Ok, ExistsFlag = true },
        };

        // Test both background commit and sync Build() paths
        foreach (var useBackground in new[] { true, false })
        {
            var view = new LibraryView { BundleMode = LibraryBundleDisplayMode.Collapsed };
            view.ReplaceAll(seed);
            _ = view.Build();

            // Expand com.a (leave com.b collapsed)
            var collapsed = GetField<HashSet<string>>(view, "_collapsed");
            var known = GetField<HashSet<string>>(view, "_knownGroups");
            collapsed.Remove("com.a");

            for (var i = 0; i < 5001; i++)
            {
                var id = $"com.stale.{i}";
                known.Add(id);
                collapsed.Add(id);
            }

            if (useBackground)
            {
                var res = LibraryView.ExecuteBackgroundBuild(
                    view.CaptureBackgroundBuildInput(), multiSelectActive: false, TestContext.Current.CancellationToken);
                view.CommitBackgroundBuild(res);
            }
            else
            {
                _ = view.Build();
            }

            Assert.Equal(2, known.Count);
            Assert.Contains("com.a", known);
            Assert.Contains("com.b", known);
            Assert.DoesNotContain("com.stale.0", known);

            // com.a stayed expanded, com.b stayed collapsed
            Assert.DoesNotContain("com.a", collapsed);
            Assert.Contains("com.b", collapsed);
        }
    }

    [Fact]
    public void LibraryView_MaxKnownGroups_WhenActiveGroupsExceedCap_ClearsDeterministically()
    {
        var rows = new List<PackageRow>(10_002);
        var id = 1L;
        for (var g = 0; g < 5001; g++)
        {
            var bundleId = $"com.active.{g}";
            rows.Add(new PackageRow { Id = id++, ScanRootId = 1, FilePath = $@"C:\lib\{g}_1.ipa", FileName = $"{g}_1.ipa", DisplayName = $"App {g}", BundleId = bundleId, Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true });
            rows.Add(new PackageRow { Id = id++, ScanRootId = 1, FilePath = $@"C:\lib\{g}_2.ipa", FileName = $"{g}_2.ipa", DisplayName = $"App {g}", BundleId = bundleId, Version = "2.0", ParseState = ParseStates.Ok, ExistsFlag = true });
        }

        var view = new LibraryView { BundleMode = LibraryBundleDisplayMode.Collapsed };
        view.ReplaceAll(rows);

        var known = GetField<HashSet<string>>(view, "_knownGroups");
        var collapsed = GetField<HashSet<string>>(view, "_collapsed");

        var bgRes = LibraryView.ExecuteBackgroundBuild(
            view.CaptureBackgroundBuildInput(), multiSelectActive: false, TestContext.Current.CancellationToken);
        view.CommitBackgroundBuild(bgRes);
        Assert.Empty(known);
        Assert.Empty(collapsed);

        _ = view.Build();
        Assert.Empty(known);
        Assert.Empty(collapsed);
    }
}

/// <summary>
/// P3-35: Drives the real <see cref="SettingsWindow"/> async <c>ApplyAllAsync</c> save flow on an STA thread
/// (verifying both clean save and concurrent edit while <c>FlushSettingsAsync</c> is suspended mid-await).
/// </summary>
[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class CoreGovernanceSettingsUiTests
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private static T GetField<T>(object target, string name)
        => (T)target.GetType().GetField(name, PrivateInstance)!.GetValue(target)!;

    private static void SetField<T>(object target, string name, T value)
        => target.GetType().GetField(name, PrivateInstance)!.SetValue(target, value);

    [Fact]
    public void SettingsWindow_ApplyAllAsync_PreservesDirtyOnConcurrentEdit_AndClearsOnCleanSave()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var prevCtx = SynchronizationContext.Current;
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            try
            {
                using var ws = new TestWorkspace("corefix-settings-async");
                using var db = AppDatabase.Open(ws.Full("library.db"));
                var main = new MainWindow(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
                var vm = (MainViewModel)main.DataContext;
                var origWaitMs = db.WriteWaitMsOverrideForTests;
                try
                {
                    SetField<AppDatabase?>(vm, "_db", db);
                    var applyAll = typeof(SettingsWindow).GetMethod("ApplyAllAsync", PrivateInstance)!;
                    var markDirty = typeof(SettingsWindow).GetMethod("MarkDirty", PrivateInstance)!;

                    // Case 1: Concurrent edit while FlushSettingsAsync is blocked on DB write lock
                    var settings = new SettingsWindow(vm, main);
                    try
                    {
                        var lockHeld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var releaseLock = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var holderTask = Task.Run(() => db.Write(_ =>
                        {
                            lockHeld.TrySetResult();
                            releaseLock.Task.GetAwaiter().GetResult();
                            return 0;
                        }));
                        Assert.True(lockHeld.Task.Wait(TimeSpan.FromSeconds(20)));

                        try
                        {
                            markDirty.Invoke(settings, null);
                            Assert.True(GetField<bool>(settings, "_dirty"));
                            var verBefore = GetField<long>(settings, "_editVersion");

                            var applyTask = (Task)applyAll.Invoke(settings, [true])!;
                            // Pump dispatcher briefly so ApplyAllAsync reaches await _vm.FlushSettingsAsync()
                            var pumpFrame = new System.Windows.Threading.DispatcherFrame();
                            var pumpTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
                            pumpTimer.Tick += (_, _) => { pumpTimer.Stop(); pumpFrame.Continue = false; };
                            pumpTimer.Start();
                            System.Windows.Threading.Dispatcher.PushFrame(pumpFrame);

                            Assert.False(applyTask.IsCompleted);

                            // Simulate user edit during async save
                            markDirty.Invoke(settings, null);
                            Assert.True(GetField<long>(settings, "_editVersion") > verBefore);

                            releaseLock.TrySetResult();
                            WaitWithDispatcher(applyTask, TimeSpan.FromSeconds(20));
                            Assert.True(holderTask.Wait(TimeSpan.FromSeconds(20)));

                            Assert.True(GetField<bool>(settings, "_hasAppliedChanges"));
                            Assert.True(GetField<bool>(settings, "_dirty"));
                            Assert.False(SettingsWindow.ShouldCloseAfterOkSave(GetField<bool>(settings, "_dirty")));

                            // Case 2: Clean save (no concurrent edit) clears _dirty and allows close
                            var cleanApplyTask = (Task)applyAll.Invoke(settings, [true])!;
                            WaitWithDispatcher(cleanApplyTask, TimeSpan.FromSeconds(20));
                            Assert.False(GetField<bool>(settings, "_dirty"));
                            Assert.True(SettingsWindow.ShouldCloseAfterOkSave(GetField<bool>(settings, "_dirty")));
                        }
                        finally
                        {
                            releaseLock.TrySetResult();
                            holderTask.Wait(TimeSpan.FromSeconds(20));
                        }
                    }
                    finally
                    {
                        SetField(settings, "_dirty", false);
                        settings.Close();
                    }
                }
                finally
                {
                    db.WriteWaitMsOverrideForTests = origWaitMs;
                    SetField<AppDatabase?>(vm, "_db", null);
                    vm.DetachAppEvents();
                    CloseMainAndPump(main, vm);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
                dispatcher.InvokeShutdown();
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "SettingsWindow async flow STA test timed out.");
        if (failure is not null)
            throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    // P2-05：ApplyAllAsync 整体失败时只撤销本次 Apply 排队的设置键，且不更新列可见性基线
    [Fact]
    public void SettingsWindow_ApplyAllAsync_Failure_KeepsColumnBaseline_AndDiscardIsKeyScoped()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var prevCtx = SynchronizationContext.Current;
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            try
            {
                using var ws = new TestWorkspace("dev1-p205-settings");
                using var db = AppDatabase.Open(ws.Full("library.db"));
                var main = new MainWindow(new FakeCliRunner(), new FakeAfcHelper(), pipeNameOverride: "");
                var vm = (MainViewModel)main.DataContext;
                try
                {
                    SetField<AppDatabase?>(vm, "_db", db);
                    var applyAll = typeof(SettingsWindow).GetMethod("ApplyAllAsync", PrivateInstance)!;
                    var settings = new SettingsWindow(vm, main);
                    try
                    {
                        var columnBoxes = GetField<List<(string Key, System.Windows.Controls.CheckBox Box)>>(settings, "_columnBoxes");
                        Assert.NotEmpty(columnBoxes);
                        var baseline = GetField<Dictionary<string, bool>>(settings, "_initialColumnVisibility");
                        var (key, box) = columnBoxes[0];
                        var original = baseline[key];
                        box.IsChecked = !original;

                        // 其它来源排队的待写设置：失败回退时不得被误清
                        var pending = GetField<List<MainViewModel.PendingSettingWrite>>(vm, "_pendingSettingsWrites");
                        pending.Add(new("Other.Source.Key", "keep-me", 0));

                        // DB 恢复屏障使 FlushSettingsAsync 失败 → 走失败回退分支（ApplyAllAsync 回退后会重新抛出异常）
                        SetField(vm, "_dbRecoveryBarrier", true);
                        var applyTask = (Task)applyAll.Invoke(settings, [true])!;
                        Assert.Throws<InvalidOperationException>(() => WaitWithDispatcher(applyTask, TimeSpan.FromSeconds(20)));

                        Assert.Equal(original, baseline[key]);
                        Assert.Equal(original, box.IsChecked == true);
                        Assert.Contains(pending, kv => kv.Key == "Other.Source.Key");
                        Assert.DoesNotContain(pending, kv => kv.Key == LibraryPrefs.RowHeightSettingKey);
                        Assert.True(GetField<bool>(settings, "_dirty"));
                    }
                    finally
                    {
                        SetField(settings, "_dirty", false);
                        settings.Close();
                    }
                }
                finally
                {
                    SetField<AppDatabase?>(vm, "_db", null);
                    vm.DetachAppEvents();
                    CloseMainAndPump(main, vm);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
                dispatcher.InvokeShutdown();
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "SettingsWindow P2-05 STA test timed out.");
        if (failure is not null)
            throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static void WaitWithDispatcher(Task task, TimeSpan timeout)
    {
        if (task.IsCompleted)
        {
            task.GetAwaiter().GetResult();
            return;
        }
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = timeout };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        _ = task.ContinueWith(_ => frame.Continue = false, TaskScheduler.FromCurrentSynchronizationContext());
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
        timer.Stop();
        Assert.True(task.IsCompleted, "Timed out waiting for SettingsWindow async operation.");
        task.GetAwaiter().GetResult();
    }

    private static void CloseMainAndPump(MainWindow main, MainViewModel vm)
    {
        var closed = false;
        main.Closed += (_, _) => closed = true;
        main.Close();
        if (closed || vm.IsShutdownCompletedForTest)
            return;

        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        var deadline = DateTime.UtcNow.AddSeconds(20);
        timer.Tick += (_, _) =>
        {
            if (closed || vm.IsShutdownCompletedForTest || DateTime.UtcNow >= deadline)
            {
                timer.Stop();
                frame.Continue = false;
            }
        };
        timer.Start();
        try
        {
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
        finally
        {
            timer.Stop();
        }
    }
}

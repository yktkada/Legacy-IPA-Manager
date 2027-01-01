using System.Buffers.Binary;
using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using Xunit;
using IdeviceShared;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class OptMainVmViewsK14Tests
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly ITestOutputHelper _output;

    public OptMainVmViewsK14Tests(ITestOutputHelper output) => _output = output;

    private static void SetField<T>(MainViewModel vm, string name, T value)
        => typeof(MainViewModel).GetField(name, PrivateInstance)!.SetValue(vm, value);

    private static T GetField<T>(MainViewModel vm, string name)
        => (T)typeof(MainViewModel).GetField(name, PrivateInstance)!.GetValue(vm)!;

    private static MethodInfo GetMethod(string name, params Type[] paramTypes)
        => paramTypes.Length > 0
            ? typeof(MainViewModel).GetMethod(name, PrivateInstance, paramTypes)!
            : typeof(MainViewModel).GetMethod(name, PrivateInstance)!;

    private static async Task WithTimeout(Task task, int seconds = 20)
        => await task.WaitAsync(TimeSpan.FromSeconds(seconds), TestContext.Current.CancellationToken);

    private static int CountWalCommitFrames(string dbPath)
    {
        var walPath = dbPath + "-wal";
        if (!File.Exists(walPath)) return 0;

        byte[] bytes;
        using (var fs = new FileStream(walPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            bytes = new byte[fs.Length];
            var read = 0;
            while (read < bytes.Length)
            {
                var n = fs.Read(bytes, read, bytes.Length - read);
                if (n == 0) break;
                read += n;
            }
            if (read < bytes.Length) Array.Resize(ref bytes, read);
        }

        if (bytes.Length < 32) return 0;
        var pageSize = (int)BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(8, 4));
        if (pageSize <= 0) return 0;

        var commitFrames = 0;
        var offset = 32;
        var frameSize = 24 + pageSize;
        while (offset + frameSize <= bytes.Length)
        {
            var dbSizeAfterCommit = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(offset + 4, 4));
            if (dbSizeAfterCommit != 0)
                commitFrames++;
            offset += frameSize;
        }
        return commitFrames;
    }

    private static void TruncateWal(AppDatabase db)
        => db.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
            return 0;
        });

    private static List<PackageRow> Build100kPackages(int count = 100_000, bool pairedGroups = false)
    {
        var list = new List<PackageRow>(count);
        for (var i = 0; i < count; i++)
        {
            var groupIdx = pairedGroups ? i / 2 : i;
            var ch = (char)('A' + (i % 26));
            list.Add(new PackageRow
            {
                Id = i + 1,
                ScanRootId = 1,
                FilePath = $@"L:\opt100k\root\app_{i:D6}.ipa",
                FileName = $"app_{i:D6}.ipa",
                NormalizedPath = $@"l:\opt100k\root\app_{i:D6}.ipa",
                FileSize = 1024L * (100 + (i % 500)),
                AppSize = 2048L * (100 + (i % 500)),
                DisplayName = $"{ch}App {i:D6}",
                BundleId = $"com.opt.pkg{groupIdx:D5}",
                Version = "1.0.0",
                MinOs = "6.0",
                DeviceFamily = "1,2",
                Arch = "armv7",
                IconKey = $"icon_{i:D6}",
                ExistsFlag = true,
            });
        }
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

    // ── [OPT-06] + K-14: Single SQLite write transaction for ApplySettings ───

    [Fact]
    public async Task K14_ApplySettings_PersistTrue_CommitsInSingleSqliteTransaction()
    {
        using var ws = new TestWorkspace("opt-main-k14-opt06");
        var dbPath = ws.Full("library.db");
        using var db = AppDatabase.Open(dbPath);
        TruncateWal(db);
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            var draft = vm.CaptureSettings();
            draft.RowHeight = 36;
            draft.PollSeconds = 3;
            draft.AutoRetryAttempts = 3;
            draft.ScanBatchSize = 50;
            draft.IconCacheMaxMb = 1024;
            draft.LogDetailMode = true;

            var beforeWal = CountWalCommitFrames(dbPath);
            var sw = Stopwatch.StartNew();
            vm.ApplySettings(draft, persist: true);
            await WithTimeout(vm.FlushSettingsAsync());
            await Task.Delay(150, TestContext.Current.CancellationToken);
            await WithTimeout(vm.FlushSettingsAsync());
            sw.Stop();
            var afterWal = CountWalCommitFrames(dbPath);
            var txCount = afterWal - beforeWal;

            _output.WriteLine($"[AFTER OPT-06] walCommitFrames={txCount} elapsedMs={sw.Elapsed.TotalMilliseconds:F2}");
            Assert.Equal(1, txCount);
            Assert.Equal("36", SettingsStore.GetString(db, LibraryPrefs.RowHeightSettingKey));
            Assert.Equal("3", SettingsStore.GetString(db, "Device.PollSeconds"));
            Assert.Equal("3", SettingsStore.GetString(db, "Queue.AutoRetryAttempts"));
            Assert.Equal("50", SettingsStore.GetString(db, ScanOptions.BatchSizeKey));
            Assert.Equal("1024", SettingsStore.GetString(db, IconCacheOptions.CacheMaxMbKey));
            Assert.Equal("detail", SettingsStore.GetString(db, SettingsStore.LogPanelMode));
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task K14_ApplySettings_PersistFalse_WritesZeroSqliteTransactions()
    {
        using var ws = new TestWorkspace("opt-main-k14-opt06-preview");
        var dbPath = ws.Full("library.db");
        using var db = AppDatabase.Open(dbPath);
        TruncateWal(db);
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            SetField<AppDatabase?>(vm, "_db", db);
            var draft = vm.CaptureSettings();
            draft.RowHeight = 40;
            draft.BundleDisplayMode = LibraryBundleDisplayMode.Off;
            draft.LogDetailMode = true;

            var beforeWal = CountWalCommitFrames(dbPath);
            vm.ApplySettings(draft, persist: false);
            await WithTimeout(vm.FlushSettingsAsync());
            await Task.Delay(80, TestContext.Current.CancellationToken);
            var afterWal = CountWalCommitFrames(dbPath);

            Assert.Equal(0, afterWal - beforeWal);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── [OPT-03]: Interactive rebuild routing, debounce, O(1) sel, toggle ────

    [Fact]
    public void Opt03_LibrarySearchText_UsesAllFilesCountForDebounce()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), uiTimer: new ImmediateUiTimer());
        try
        {
            var pkgs = Build100kPackages(2_500, pairedGroups: false);
            var lv = GetField<LibraryView>(vm, "_libraryView");
            lv.ReplaceAll(pkgs);
            // Filtered view has only 1 row (<= 1000 threshold), but total AllFilesCount is 2,500 (> 1000).
            lv.SearchText = "AApp 000000";
            var filtered = lv.Build();
            Assert.True(filtered.Count < vm.SearchDebounceRowsForTest);
            Assert.True(lv.AllFilesCount > vm.SearchDebounceRowsForTest);

            // Simulate backspace / editing search text while filtered count is small
            vm.LibrarySearchText = "AApp 00000";
            Assert.True(vm.HasPendingSearchDebounce, "应按总库规模 AllFilesCount 判定防抖，而不是按筛选后的 Rows.Count");
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public void Opt03_RestoreLibrarySelection_O1VisibleIndexAndGroupIndex()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var pkgs = Build100kPackages(100_000, pairedGroups: true);
            var lv = GetField<LibraryView>(vm, "_libraryView");
            lv.BundleMode = LibraryBundleDisplayMode.Collapsed;
            lv.ReplaceAll(pkgs);
            var rows = lv.Build();
            var keep = rows[^1];
            var group = rows[0];
            Assert.True(group.IsGroup);

            var visIdx = new Dictionary<LibraryRow, int>(rows.Count);
            var grpIdx = new Dictionary<string, int>(StringComparer.Ordinal);
            for (var i = 0; i < rows.Count; i++)
            {
                if (rows[i].IsGroup) grpIdx[rows[i].GroupBundleId] = i;
                else visIdx[rows[i]] = i;
            }

            var alloc0 = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            LibraryRow? restored = null;
            for (var i = 0; i < 10; i++)
                restored = MainViewModel.RestoreLibrarySelection(keep, rows, fallbackGroupBundleId: null, visIdx, grpIdx);
            sw.Stop();
            var alloc1 = GC.GetAllocatedBytesForCurrentThread();

            Assert.Same(keep, restored);
            Assert.Same(group, MainViewModel.RestoreLibrarySelection(group, rows, null, visIdx, grpIdx));
            _output.WriteLine($"[AFTER OPT-03 RestoreSel x10 @100k] elapsedMs={sw.Elapsed.TotalMilliseconds:F4} allocBytes={alloc1 - alloc0}");
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public void Opt03_ToggleLibraryGroup_DefersJumpIndexAndMaintainsO1IndexMap()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var pkgs = Build100kPackages(100_000, pairedGroups: true);
            var lv = GetField<LibraryView>(vm, "_libraryView");
            lv.BundleMode = LibraryBundleDisplayMode.Collapsed;
            lv.ReplaceAll(pkgs);
            var rows = lv.Build();

            var counts = new int[AlphabetBuckets.BucketCount];
            var firsts = new int[AlphabetBuckets.BucketCount];
            var jumpInvocations = 0;
            vm.JumpBucketsChanged += () =>
            {
                jumpInvocations++;
                vm.BuildActiveJumpIndex(counts, firsts);
            };
            var groupRow = rows.First(r => r.IsGroup);
            var setLibRows = GetMethod("SetLibraryRows", typeof(IReadOnlyList<LibraryRow>), typeof(Dictionary<LibraryRow, int>), typeof(bool));
            setLibRows.Invoke(vm, new object?[] { rows, null, true });
            jumpInvocations = 0;

            // Warm-up toggle builds _fullRowIndexByRow once; measure steady-state expand/collapse
            vm.ToggleLibraryGroup(groupRow);
            jumpInvocations = 0;

            var tAlloc0 = GC.GetAllocatedBytesForCurrentThread();
            var tSw = Stopwatch.StartNew();
            vm.ToggleLibraryGroup(groupRow);
            tSw.Stop();
            var tAlloc1 = GC.GetAllocatedBytesForCurrentThread();

            Assert.Equal(0, jumpInvocations);

            var tailRow = vm.LibraryRows[^1];
            // Warm JIT of IList.IndexOf
            _ = ((IList)vm.LibraryRows).IndexOf(tailRow);
            var idxSw = Stopwatch.StartNew();
            var tailIdx = -1;
            for (var i = 0; i < 100; i++)
                tailIdx = ((IList)vm.LibraryRows).IndexOf(tailRow);
            idxSw.Stop();

            Assert.Equal(vm.LibraryRows.Count - 1, tailIdx);
            vm.EnsureJumpIndexFreshIfNeeded(counts, firsts);
            Assert.Equal(vm.LibraryRows.Count, counts.Sum());

            _output.WriteLine($"[AFTER OPT-03 ToggleGroup warm @100k] elapsedMs={tSw.Elapsed.TotalMilliseconds:F2} allocBytes={tAlloc1 - tAlloc0} jumpCalls={jumpInvocations} tailIndexOf={tailIdx} tailIndexOfAvgMs={idxSw.Elapsed.TotalMilliseconds / 100.0:F6}");
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public async Task Opt03_InteractiveCallSites_RouteThroughTriggerInteractiveRebuild()
    {
        var prevCtx = SynchronizationContext.Current;
        MainViewModel? vm = null;
        TaskCompletionSource<string> completedSort;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new TestSyncContext());
            try
            {
                vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), uiTimer: new ImmediateUiTimer());
                var pkgs = Build100kPackages(2_500, pairedGroups: false);
                var lv = GetField<LibraryView>(vm, "_libraryView");
                lv.ReplaceAll(pkgs);

                var rebuildCount = 0;
                vm.LibraryRebuildCompleted += (_, _) => Interlocked.Increment(ref rebuildCount);

                // ToggleMultiSelectMode on >2000 rows must NOT trigger a full rebuild on enter/exit when no appended rows exist (P2)
                vm.ToggleMultiSelectMode();
                Assert.True(vm.IsMultiSelectMode);
                Assert.False(vm.IsOperatingLibrary);
                Assert.Equal(0, rebuildCount);
                vm.ToggleMultiSelectMode();
                Assert.False(vm.IsMultiSelectMode);
                Assert.False(vm.IsOperatingLibrary);
                Assert.Equal(0, rebuildCount);

                // ApplySettings changing Sort must also route through TriggerInteractiveRebuild
                completedSort = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
                vm.LibraryRebuildCompleted += (src, _) =>
                {
                    if (src == "settings") completedSort.TrySetResult(src);
                };
                var draft = vm.CaptureSettings();
                draft.Sort = new LibrarySort(LibrarySortField.Name, Descending: false);
                vm.ApplySettings(draft, persist: false);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
            }

            Assert.Equal("settings", await completedSort.Task.WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken));
        }
        finally
        {
            vm?.DetachAppEvents();
        }
    }

    // ── [OPT-07]: Targeted BundleId icon candidate lookup ────────────────────

    [Fact]
    public void Opt07_CollectLibraryIconCandidates_UsesBundleCache_TargetedLookup()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var pkgs = Build100kPackages(100_000, pairedGroups: false);
            var lv = GetField<LibraryView>(vm, "_libraryView");
            lv.ReplaceAll(pkgs);
            var needRealRows = Enumerable.Range(0, 50).Select(i => new DeviceAppRow
            {
                BundleId = $"com.opt.pkg{i * 1000:D5}",
                Name = $"App {i}",
                VersionText = "1.0.0",
            }).ToList();
            // Warm cache once (same dataVersion) as occurs during marker refresh in real app
            var warmCache = GetMethod("EnsureRowsByBundleCache", typeof(long));
            warmCache.Invoke(vm, new object[] { lv.DataVersion });

            // One app already has an icon and must be skipped
            needRealRows[0].Icon = new object();

            var alloc0 = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            var cands = vm.CollectLibraryIconCandidates(needRealRows, lv.DataVersion);
            sw.Stop();
            var alloc1 = GC.GetAllocatedBytesForCurrentThread();

            Assert.Equal(49, cands.Count);
            Assert.DoesNotContain(cands, c => c.BundleId == "com.opt.pkg00000");
            Assert.Contains(cands, c => c.BundleId == "com.opt.pkg01000" && c.IconKey == "icon_001000");
            _output.WriteLine($"[AFTER OPT-07 DeviceAppsCandidates @100k/50 warm] count={cands.Count} elapsedMs={sw.Elapsed.TotalMilliseconds:F4} allocBytes={alloc1 - alloc0}");
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── [OPT-09]: Hoisted BatchEnqueueSpaceContext ───────────────────────────

    [Fact]
    public void Opt09_BatchEnqueueSpaceContext_MatchesCheckEnqueueSpaceAndScales200()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var captured = DateTimeOffset.UtcNow;
            var freeBytes = 120L * 1024 * 1024;
            var info = new DeviceInfo
            {
                Udid = "udid-equiv-09",
                Name = "EquivPad",
                Product = "iPad3,1",
                Version = "8.0",
                Online = true,
            };
            info.SetSpace(new DiskUsage(true, 16L * 1024 * 1024 * 1024, freeBytes));
            typeof(DeviceInfo).GetProperty("SpaceCapturedUtc")!.SetValue(info, captured);
            var qvm = new DeviceQueueViewModel(vm.QueueServiceForTest, info);
            vm.Devices.Add(qvm);
            vm.SelectedDevice = qvm;

            var tryEnqueue = GetMethod("TryEnqueueRowCore", typeof(DeviceQueueViewModel), typeof(LibraryRow), typeof(bool), typeof(bool),
                typeof(MainViewModel).GetNestedType("BatchEnqueueSpaceContext", PrivateInstance)!,
                typeof(QueueService.EnqueueBatchScope));
            var beginBatch = GetMethod("BeginBatchEnqueueSpace", typeof(DeviceQueueViewModel));
            var ctx = beginBatch.Invoke(vm, new object[] { qvm })!;
            var checkCand = ctx.GetType().GetMethod("CheckCandidate")!;

            // Verify equivalence across mixed sizes (fit, reject large, fit small after reject)
            var candidates = new[]
            {
                new LibraryRow { Id = 1, BundleId = "com.eq.a", FileName = "a.ipa", FilePath = @"L:\eq\a.ipa", Name = "A", FileSize = 20L * 1024 * 1024, AppSize = 30L * 1024 * 1024, MinOs = "6.0", ExistsFlag = true },
                new LibraryRow { Id = 2, BundleId = "com.eq.big", FileName = "b.ipa", FilePath = @"L:\eq\b.ipa", Name = "Big", FileSize = 60L * 1024 * 1024, AppSize = 80L * 1024 * 1024, MinOs = "6.0", ExistsFlag = true },
                new LibraryRow { Id = 3, BundleId = "com.eq.small", FileName = "s.ipa", FilePath = @"L:\eq\s.ipa", Name = "Small", FileSize = 15L * 1024 * 1024, AppSize = 20L * 1024 * 1024, MinOs = "6.0", ExistsFlag = true },
                new LibraryRow { Id = 4, BundleId = "com.eq.tie", FileName = "t.ipa", FilePath = @"L:\eq\t.ipa", Name = "Tie", FileSize = 20L * 1024 * 1024, AppSize = 30L * 1024 * 1024, MinOs = "6.0", ExistsFlag = true },
            };

            foreach (var c in candidates)
            {
                var snap = vm.QueueServiceForTest.Snapshot(qvm.Device.Udid);
                var started = qvm.Jobs.ToDictionary(j => j.Id, j => j.InFlightStartedUtc);
                var completed = qvm.Jobs.ToDictionary(j => j.Id, j => j.CompletedUtc);
                var peak = QueueSpaceProjectionCalculator.PeakBytes(c.FileSize, c.AppSize);

                var expectedFit = MainViewModel.CheckEnqueueSpace(
                    freeBytes, captured, snap, started, c.BundleId, peak, c.AppSize, out var expectedReq, completed);

                var args = new object?[] { c.BundleId, peak, 0L };
                var actualFit = (bool)checkCand.Invoke(ctx, args)!;
                var actualReq = (long)args[2]!;

                Assert.Equal(expectedFit, actualFit);
                Assert.Equal(expectedReq, actualReq);

                if (actualFit)
                    tryEnqueue.Invoke(vm, new object?[] { qvm, c, false, true, ctx, null });
            }

            // Benchmark 200 items with hoisted context
            var benchInfo = new DeviceInfo
            {
                Udid = "udid-bench-09",
                Name = "BenchPad",
                Product = "iPad3,1",
                Version = "8.0",
                Online = true,
            };
            benchInfo.SetSpace(new DiskUsage(true, 64L * 1024 * 1024 * 1024, 50L * 1024 * 1024 * 1024));
            var benchQvm = new DeviceQueueViewModel(vm.QueueServiceForTest, benchInfo);
            vm.Devices.Add(benchQvm);
            var rows = new List<LibraryRow>(200);
            for (var i = 0; i < 200; i++)
            {
                rows.Add(new LibraryRow
                {
                    Id = 100 + i,
                    BundleId = $"com.opt09.app{i:D3}",
                    FileName = $"app{i:D3}.ipa",
                    FilePath = $@"L:\opt09\app{i:D3}.ipa",
                    Name = $"App {i}",
                    FileSize = 10L * 1024 * 1024,
                    AppSize = 20L * 1024 * 1024,
                    MinOs = "6.0",
                    ExistsFlag = true,
                });
            }

            var alloc0 = GC.GetAllocatedBytesForCurrentThread();
            var sw = Stopwatch.StartNew();
            var benchCtx = beginBatch.Invoke(vm, new object[] { benchQvm })!;
            foreach (var row in rows)
                tryEnqueue.Invoke(vm, new object?[] { benchQvm, row, false, true, benchCtx, null });
            sw.Stop();
            var alloc1 = GC.GetAllocatedBytesForCurrentThread();

            Assert.Equal(200, benchQvm.Jobs.Count);
            _output.WriteLine($"[AFTER OPT-09 BatchEnqueueSpace x200] jobs={benchQvm.Jobs.Count} elapsedMs={sw.Elapsed.TotalMilliseconds:F2} allocBytes={alloc1 - alloc0}");
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    // ── Views P3s: C35 bool properties + AdvancedFilterWindow swap ───────────

    [Fact]
    public void C35_DeviceAppRow_VisualBoolPropertiesAndSelectiveNotify()
    {
        var row = new DeviceAppRow { BundleId = "com.c35", Name = "C35", VersionText = "1.0" };
        var changed = new List<string?>();
        row.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        row.Visual = OperationVisual.InstallActive;
        Assert.True(row.IsVisualInstallActive);
        Assert.False(row.IsVisualFailed);
        Assert.Contains(nameof(DeviceAppRow.IsVisualInstallActive), changed);
        Assert.DoesNotContain(nameof(DeviceAppRow.IsVisualFailed), changed);

        changed.Clear();
        row.Visual = OperationVisual.Failed;
        Assert.False(row.IsVisualInstallActive);
        Assert.True(row.IsVisualFailed);
        Assert.Contains(nameof(DeviceAppRow.IsVisualInstallActive), changed);
        Assert.Contains(nameof(DeviceAppRow.IsVisualFailed), changed);
        Assert.Equal(1, changed.Count(p => p == nameof(DeviceAppRow.IsVisualInstallActive)));
        Assert.Equal(1, changed.Count(p => p == nameof(DeviceAppRow.IsVisualFailed)));
    }

    [Fact]
    public void C35_JobViewModel_And_DeviceQueueViewModel_VisualBoolProperties()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var dev = new DeviceInfo { Udid = "c35-dev", Name = "Pad", Product = "iPad3,1", Version = "8.0", Online = true };
            var qvm = new DeviceQueueViewModel(vm.QueueServiceForTest, dev);
            var item = new QueueItem { Udid = dev.Udid, Kind = JobKind.Install, BundleId = "com.c35.job", Status = QueueStatus.Installing };
            var job = qvm.AddJob(item);

            Assert.True(job.IsVisualInstallActive);
            Assert.False(job.IsVisualSucceeded);
            Assert.True(qvm.IsCurrentVisualInstallActive);

            qvm.Apply(new JobStatusEvent(dev.Udid, job.Id, QueueStatus.Failed, "err"));
            Assert.False(job.IsVisualInstallActive);
            Assert.True(job.IsVisualFailed);
            Assert.False(qvm.IsCurrentVisualInstallActive);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    [Fact]
    public void AdvancedFilterWindow_NormalizeSizeRangeSwap_ClearsMaxExclusive()
    {
        var swapped = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.AppSizeMb,
            Min = "10",
            Max = "5",
            MaxExclusive = true,
        };
        AdvancedFilterWindow.NormalizeSizeRangeSwap(swapped, 10, 5);
        Assert.Equal("5", swapped.Min);
        Assert.Equal("10", swapped.Max);
        Assert.False(swapped.MaxExclusive);

        var ordered = new AdvancedFilterCondition
        {
            Column = AdvancedFilterColumn.AppSizeMb,
            Min = "5",
            Max = "10",
            MaxExclusive = true,
        };
        AdvancedFilterWindow.NormalizeSizeRangeSwap(ordered, 5, 10);
        Assert.Equal("5", ordered.Min);
        Assert.Equal("10", ordered.Max);
        Assert.True(ordered.MaxExclusive);
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class OptMainViewsUiSmokeTests
{
    [Fact]
    public void Opt10_SettingsWindow_DefersIconDiskStatsUntilIconsTabSelected()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var cli = new FakeCliRunner();
                var afc = new FakeAfcHelper();
                var main = new MainWindow(cli, afc, pipeNameOverride: "");
                var vm = (MainViewModel)main.DataContext;
                try
                {
                    var settings = new SettingsWindow(vm, main);
                    try
                    {
                        // Opening Settings (default Library tab) must NOT scan icon disk stats
                        Assert.False(settings.IsIconsTabSelectedForTest);
                        Assert.False(settings.HasLoadedIconDiskStatsForTest);
                        Assert.NotNull(settings.IconsTabForTest);

                        // Simulate switching to Icons tab triggers lazy stats load (poll until ready, bounded at 20s)
                        var tabs = (System.Windows.Controls.TabControl)settings.FindName("Tabs")!;
                        tabs.SelectedItem = settings.IconsTabForTest;
                        var frame = new DispatcherFrame();
                        var deadline = Environment.TickCount64 + 20000;
                        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
                        timer.Tick += (_, _) =>
                        {
                            if (settings.HasLoadedIconDiskStatsForTest || Environment.TickCount64 >= deadline)
                            {
                                timer.Stop();
                                frame.Continue = false;
                            }
                        };
                        timer.Start();
                        Dispatcher.PushFrame(frame);

                        Assert.True(settings.IsIconsTabSelectedForTest);
                        Assert.True(settings.HasLoadedIconDiskStatsForTest);
                    }
                    finally
                    {
                        settings.Close();
                    }
                }
                finally
                {
                    vm.DetachAppEvents();
                    main.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "STA UI test timed out");
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }
}

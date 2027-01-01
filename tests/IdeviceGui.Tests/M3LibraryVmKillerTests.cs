using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Reflection;
using System.Windows.Threading;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Parsing;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

/// <summary>
/// M3 targeted killer tests (K-06 / K-07 + P2 correctness fixes):
/// - P1-05: AdvancedFilterCondition parallel read-only preparation &amp; thread-safe caches
/// - P1-06: ExecuteBackgroundBuild never mutates live LibraryRow group flags before CommitBackgroundBuild
/// - P1-07: DeviceOrder.Arrange snapshots desired order before in-place moves
/// - P1-08: VirtualLibraryList.ReplaceProgressivelyAsync rolls back cleanly on mid-phase-1 cancellation
/// - P2: DeviceCompat leading 'v'/'V' parsing &amp; composite "iPhone, iPad" family matching
/// - P2: JobViewModel CanCancel notifications &amp; DeviceQueueViewModel SelectedJob / CanExecute cleanup
/// - P2: LibraryView background commit group snapshot replacement &amp; MaxKnownGroups trimming
/// </summary>
[Trait("Category", "Unit")]
public sealed class M3LibraryVmKillerTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(5);

    private static List<PackageRow> BuildParallelFilterSeed(int count)
    {
        var rows = new List<PackageRow>(count);
        for (var i = 1; i <= count; i++)
        {
            var group = (i % 5 == 0) ? (i % 7) : (10000 + i);
            rows.Add(new PackageRow
            {
                Id = i,
                ScanRootId = 1,
                FilePath = $@"C:\lib\pkg{i}.ipa",
                NormalizedPath = $@"c:\lib\pkg{i}.ipa",
                FileName = $"pkg{i}.ipa",
                DisplayName = (i % 3 == 0 ? "Alpha " : "Beta ") + i,
                BundleId = $"com.m3.app{group}",
                Version = (i % 4) switch { 0 => "1.2.0", 1 => "v2.5.0", 2 => "3.0.1", _ => "0.9" },
                MinOs = (i % 4) switch { 0 => "4.3", 1 => "v6.0", 2 => "7.1.2", _ => "9.0" },
                DeviceFamily = (i % 3) switch { 0 => "iPhone", 1 => "iPad", _ => "iPhone, iPad" },
                Arch = (i % 3) switch { 0 => "armv7", 1 => "armv7,arm64", _ => "arm64" },
                AppSize = ((i % 250) + 1) * 1024L * 1024L,
                FileSize = ((i % 120) + 1) * 1024L * 1024L,
                ParseState = ParseStates.Ok,
                OriginKind = (i % 2 == 0) ? PackageOrigin.Decrypted : PackageOrigin.Original,
                ExistsFlag = true,
            });
        }
        return rows;
    }

    private static AdvancedFilterState BuildRichFilterState() => new()
    {
        Enabled = true,
        Groups =
        {
            new AdvancedFilterGroup
            {
                Join = FilterJoin.And,
                Conditions =
                {
                    new AdvancedFilterCondition
                    {
                        Column = AdvancedFilterColumn.MinOs,
                        Min = "v5.0",
                        Max = "8.0",
                    },
                    new AdvancedFilterCondition
                    {
                        Column = AdvancedFilterColumn.AppSizeMb,
                        Min = "20",
                        Max = "200",
                        MaxExclusive = true,
                    },
                    new AdvancedFilterCondition
                    {
                        Column = AdvancedFilterColumn.FileSizeMb,
                        Min = "5",
                        Max = "100",
                    },
                },
            },
            new AdvancedFilterGroup
            {
                Join = FilterJoin.Or,
                Conditions =
                {
                    new AdvancedFilterCondition
                    {
                        Column = AdvancedFilterColumn.Version,
                        Min = "1.0",
                        Max = "2.9",
                    },
                    new AdvancedFilterCondition
                    {
                        Column = AdvancedFilterColumn.DeviceFamily,
                        PhoneSide = "4\"",
                        PadSide = "iPad Retina",
                        FamilyMatchMode = DeviceFamilyMatchMode.Contains,
                    },
                },
            },
        },
    };

    private static LibraryRow MakeRow(long id, string family, string minOs, string? familyTextOverride = null)
    {
        var row = new LibraryRow
        {
            Id = id,
            FilePath = $@"C:\tmp\app{id}.ipa",
            FileName = $"app{id}.ipa",
        };
        row.UpdateFrom(new PackageRow
        {
            Id = id,
            FilePath = row.FilePath,
            FileName = row.FileName,
            DisplayName = $"App {id}",
            BundleId = $"com.test.app{id}",
            DeviceFamily = family,
            MinOs = minOs,
            ParseState = ParseStates.Ok,
            ExistsFlag = true,
        });
        if (familyTextOverride is not null)
            row.DeviceFamilyText = familyTextOverride;
        return row;
    }

    // ── K-06: Parallel filtering (P1-05) ──────────────────────────────────────

    [Fact]
    public async Task K06_ParallelFiltering_MatchesSingleThreadReference_Over4096Rows()
    {
        var ct = TestContext.Current.CancellationToken;
        const int rowCount = 4096;
        var seed = BuildParallelFilterSeed(rowCount);
        var filter = BuildRichFilterState();

        var syncView = new LibraryView
        {
            BundleMode = LibraryBundleDisplayMode.Off,
            Sort = new LibrarySort(LibrarySortField.AppSize, Descending: true),
            AdvancedFilter = filter.Clone(),
        };
        syncView.ReplaceAll(seed);
        var expected = syncView.Build();
        var expectedIds = expected.Select(r => r.Id).ToArray();

        // Repeatedly execute background builds (>= 2048 rows hits PrepareForParallelRead + Parallel.ForEach)
        for (var round = 0; round < 5; round++)
        {
            var asyncView = new LibraryView
            {
                BundleMode = LibraryBundleDisplayMode.Off,
                Sort = new LibrarySort(LibrarySortField.AppSize, Descending: true),
                AdvancedFilter = filter.Clone(),
            };
            asyncView.ReplaceAll(seed);
            var input = asyncView.CaptureBackgroundBuildInput();
            var result = await Task.Run(
                () => LibraryView.ExecuteBackgroundBuild(input, multiSelectActive: false, ct), ct)
                .WaitAsync(TestTimeout, ct);

            var actualIds = result.FinalRows.Select(r => r.Id).ToArray();
            Assert.Equal(expectedIds, actualIds);
            Assert.Equal(syncView.LastCounts, result.Counts);
        }

        // Also stress concurrent un-warmed Matches() calls directly on a single shared AdvancedFilterState
        var sharedState = filter.Clone();
        var rows = syncView.AllFiles.ToArray();
        var referenceMask = rows.Select(r => filter.Clone().Matches(r, "iPhone5,2", "8.1.2", "N42AP")).ToArray();

        var tasks = Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (var i = 0; i < rows.Length; i++)
            {
                Assert.Equal(referenceMask[i], sharedState.Matches(rows[i], "iPhone5,2", "8.1.2", "N42AP"));
            }
        }, ct)).ToArray();

        await Task.WhenAll(tasks).WaitAsync(TestTimeout, ct);
    }

    // ── K-06: Background build must not mutate live LibraryRow flags (P1-06) ──

    [Fact]
    public async Task K06_BackgroundBuild_DoesNotMutateLiveRowGroupFlags_UntilCommit()
    {
        var seed = new List<PackageRow>
        {
            new()
            {
                Id = 1,
                ScanRootId = 1,
                FilePath = @"C:\lib\g1.ipa",
                FileName = "g1.ipa",
                DisplayName = "SameApp",
                BundleId = "com.demo.same",
                Version = "1.0",
                AppSize = 100,
                ParseState = ParseStates.Ok,
                ExistsFlag = true,
            },
            new()
            {
                Id = 2,
                ScanRootId = 1,
                FilePath = @"C:\lib\g2.ipa",
                FileName = "g2.ipa",
                DisplayName = "SameApp",
                BundleId = "com.demo.same",
                Version = "2.0",
                AppSize = 200,
                ParseState = ParseStates.Ok,
                ExistsFlag = true,
            },
        };

        var view = new LibraryView { BundleMode = LibraryBundleDisplayMode.Adjacent };
        view.ReplaceAll(seed);
        var initial = view.Build();
        Assert.Equal(2, initial.Count);

        var snapshotFlags = initial.ToDictionary(
            r => r.Id,
            r => (r.IsGroupMember, r.IsGroupStart, r.IsGroupEnd));

        Assert.True(snapshotFlags[2].IsGroupMember && snapshotFlags[2].IsGroupStart && !snapshotFlags[2].IsGroupEnd);
        Assert.True(snapshotFlags[1].IsGroupMember && !snapshotFlags[1].IsGroupStart && snapshotFlags[1].IsGroupEnd);

        // No PropertyChanged subscribers are attached to initial rows (the exact path where
        // TrySetGroupFlagsSilent previously mutated live rows on the background thread).

        var ct = TestContext.Current.CancellationToken;
        // Capture a build for BundleMode=Off that will clear all group border flags
        view.BundleMode = LibraryBundleDisplayMode.Off;
        var input = view.CaptureBackgroundBuildInput();
        var result = await Task.Run(
            () => LibraryView.ExecuteBackgroundBuild(input, multiSelectActive: false, ct), ct)
            .WaitAsync(TestTimeout, ct);

        // Stale/uncommitted build MUST leave live row flags untouched
        Assert.NotEmpty(result.ChangedBorderRows);
        foreach (var row in initial)
        {
            Assert.Equal(snapshotFlags[row.Id], (row.IsGroupMember, row.IsGroupStart, row.IsGroupEnd));
        }

        // After CommitBackgroundBuild (simulating passed _libraryOperateVersion guard), flags update cleanly
        view.CommitBackgroundBuild(result);
        foreach (var row in initial)
        {
            Assert.False(row.IsGroupMember);
            Assert.False(row.IsGroupStart);
            Assert.False(row.IsGroupEnd);
        }

        // Verify subscribed row receives PropertyChanged on CommitBackgroundBuild
        view.BundleMode = LibraryBundleDisplayMode.Adjacent;
        var input2 = view.CaptureBackgroundBuildInput();
        var notified = new List<string?>();
        initial[0].PropertyChanged += (_, e) => notified.Add(e.PropertyName);

        var result2 = await Task.Run(
            () => LibraryView.ExecuteBackgroundBuild(input2, multiSelectActive: false, ct), ct)
            .WaitAsync(TestTimeout, ct);

        Assert.Empty(notified);
        Assert.False(initial[0].IsGroupMember);

        view.CommitBackgroundBuild(result2);
        Assert.True(initial[0].IsGroupMember);
        Assert.Contains(nameof(LibraryRow.IsGroupMember), notified);
    }

    // ── K-07: VirtualLibraryList progressive cancellation rollback (P1-08) ────

    [Fact]
    public async Task K07_VirtualLibraryList_CancelMidPhase1_RollsBackAndRestoresConsistency()
    {
        var oldRows = Enumerable.Range(1, 5).Select(i => MakeRow(i, "iPhone", "4.0")).ToList();
        var oldMap = oldRows.Select((r, idx) => (r, idx)).ToDictionary(x => x.r, x => x.idx);
        var newRows = Enumerable.Range(101, 10).Select(i => MakeRow(i, "iPhone", "4.0")).ToList();
        var newMap = newRows.Select((r, idx) => (r, idx)).ToDictionary(x => x.r, x => x.idx);

        await RunOnStaWithDispatcherAsync(async () =>
        {
            var list = new VirtualLibraryList();
            Assert.True(list.ReplaceAll(oldRows, oldMap));

            var viewMirror = oldRows.ToList();
            var resetCount = 0;
            var replaceCount = 0;
            using var cts = new CancellationTokenSource();

            list.CollectionChanged += (_, e) =>
            {
                switch (e.Action)
                {
                    case NotifyCollectionChangedAction.Replace:
                        viewMirror[e.NewStartingIndex] = (LibraryRow)e.NewItems![0]!;
                        replaceCount++;
                        if (replaceCount == 2)
                            cts.Cancel();
                        break;
                    case NotifyCollectionChangedAction.Add:
                        viewMirror.Insert(e.NewStartingIndex, (LibraryRow)e.NewItems![0]!);
                        break;
                    case NotifyCollectionChangedAction.Reset:
                        resetCount++;
                        viewMirror = Enumerable.Range(0, list.Count).Select(i => list[i]).ToList();
                        break;
                }
            };

            var genBefore = list.Generation;
            var completed = await list.ReplaceProgressivelyAsync(newRows, newMap, cts.Token)
                .WaitAsync(TestTimeout);

            Assert.False(completed);
            Assert.Equal(genBefore + 1, list.Generation);
            Assert.Equal(2, replaceCount);
            Assert.Equal(1, resetCount);
            Assert.Equal(oldRows.Count, list.Count);
            Assert.Equal(oldRows.Count, viewMirror.Count);

            for (var i = 0; i < oldRows.Count; i++)
            {
                Assert.Same(oldRows[i], list[i]);
                Assert.Same(oldRows[i], viewMirror[i]);
                Assert.Equal(i, list.IndexOf(oldRows[i]));
            }
            Assert.Equal(-1, list.IndexOf(newRows[0]));
        }, TestTimeout);
    }

    [Fact]
    public async Task K07_VirtualLibraryList_PreCancelledPhase1_NoResetAndOldBackingIntact()
    {
        var oldRows = Enumerable.Range(1, 4).Select(i => MakeRow(i, "iPhone", "4.0")).ToList();
        var oldMap = oldRows.Select((r, idx) => (r, idx)).ToDictionary(x => x.r, x => x.idx);
        var newRows = Enumerable.Range(201, 8).Select(i => MakeRow(i, "iPhone", "4.0")).ToList();

        await RunOnStaWithDispatcherAsync(async () =>
        {
            var list = new VirtualLibraryList();
            list.ReplaceAll(oldRows, oldMap);

            var events = new List<NotifyCollectionChangedAction>();
            list.CollectionChanged += (_, e) => events.Add(e.Action);

            using var cts = new CancellationTokenSource();
            cts.Cancel();

            var completed = await list.ReplaceProgressivelyAsync(newRows, null, cts.Token)
                .WaitAsync(TestTimeout);

            Assert.False(completed);
            Assert.Empty(events);
            Assert.Equal(oldRows.Count, list.Count);
            for (var i = 0; i < oldRows.Count; i++)
            {
                Assert.Same(oldRows[i], list[i]);
                Assert.Equal(i, list.IndexOf(oldRows[i]));
            }
            Assert.Equal(-1, list.IndexOf(newRows[0]));
        }, TestTimeout);
    }

    [Fact]
    public async Task K07_VirtualLibraryList_SupersededByReplaceAll_DoesNotRollbackNewerData()
    {
        var oldRows = Enumerable.Range(1, 4).Select(i => MakeRow(i, "iPhone", "4.0")).ToList();
        var midRows = Enumerable.Range(101, 8).Select(i => MakeRow(i, "iPhone", "4.0")).ToList();
        var newerRows = Enumerable.Range(301, 3).Select(i => MakeRow(i, "iPhone", "4.0")).ToList();

        await RunOnStaWithDispatcherAsync(async () =>
        {
            var list = new VirtualLibraryList();
            list.ReplaceAll(oldRows);

            var resetCount = 0;
            var superseded = false;
            using var cts = new CancellationTokenSource();
            list.CollectionChanged += (_, e) =>
            {
                if (e.Action == NotifyCollectionChangedAction.Reset)
                    resetCount++;
                if (e.Action == NotifyCollectionChangedAction.Replace && !superseded)
                {
                    superseded = true;
                    cts.Cancel();
                    list.ReplaceAll(newerRows);
                }
            };

            var completed = await list.ReplaceProgressivelyAsync(midRows, null, cts.Token)
                .WaitAsync(TestTimeout);

            Assert.False(completed);
            Assert.Equal(1, resetCount); // only from ReplaceAll(newerRows), NOT from rollback
            Assert.Equal(newerRows.Count, list.Count);
            for (var i = 0; i < newerRows.Count; i++)
                Assert.Same(newerRows[i], list[i]);
        }, TestTimeout);
    }

    // ── K-07: DeviceOrder.Arrange snapshot fix (P1-07) ────────────────────────

    public sealed record DeviceEntry(string Name, bool Online);

    [Theory]
    [MemberData(nameof(DeviceOrderCases))]
    public void K07_DeviceOrder_Arrange_PreservesOnlineFirstStableOrder(
        DeviceEntry[] initial,
        string[] expectedNames)
    {
        var items = new ObservableCollection<DeviceEntry>(initial);
        DeviceOrder.Arrange(items, d => d.Online);
        Assert.Equal(expectedNames, items.Select(d => d.Name).ToArray());
    }

    public static TheoryData<DeviceEntry[], string[]> DeviceOrderCases => new()
    {
        {
            new[] { new DeviceEntry("OffA", false), new DeviceEntry("OffB", false), new DeviceEntry("OnC", true) },
            new[] { "OnC", "OffA", "OffB" }
        },
        {
            new[] { new DeviceEntry("OffA", false), new DeviceEntry("OnB", true), new DeviceEntry("OffC", false), new DeviceEntry("OnD", true) },
            new[] { "OnB", "OnD", "OffA", "OffC" }
        },
        {
            new[]
            {
                new DeviceEntry("OffA", false),
                new DeviceEntry("OffB", false),
                new DeviceEntry("OffC", false),
                new DeviceEntry("OnD", true),
                new DeviceEntry("OnE", true),
            },
            new[] { "OnD", "OnE", "OffA", "OffB", "OffC" }
        },
        {
            new[]
            {
                new DeviceEntry("OnA", true),
                new DeviceEntry("OffB", false),
                new DeviceEntry("OffC", false),
                new DeviceEntry("OnD", true),
                new DeviceEntry("OnE", true),
                new DeviceEntry("OffF", false),
            },
            new[] { "OnA", "OnD", "OnE", "OffB", "OffC", "OffF" }
        },
        {
            new[] { new DeviceEntry("Only", false) },
            new[] { "Only" }
        },
        {
            Array.Empty<DeviceEntry>(),
            Array.Empty<string>()
        },
    };

    [Fact]
    public void K07_DeviceOrder_Arrange_AlreadySorted_EmitsNoMoves()
    {
        var items = new ObservableCollection<DeviceEntry>
        {
            new("OnA", true),
            new("OnB", true),
            new("OffC", false),
        };
        var moves = 0;
        items.CollectionChanged += (_, _) => moves++;

        DeviceOrder.Arrange(items, d => d.Online);
        Assert.Equal(0, moves);
        Assert.Equal(new[] { "OnA", "OnB", "OffC" }, items.Select(d => d.Name).ToArray());
    }

    // ── P2: DeviceCompat leading 'v'/'V' and composite family strings ─────────

    [Theory]
    [InlineData("v6.0", new[] { 6, 0 })]
    [InlineData("V6.1.3", new[] { 6, 1, 3 })]
    [InlineData("\"v7.0\"", new[] { 7, 0 })]
    [InlineData("v10", new[] { 10 })]
    public void DeviceCompat_TryParse_StripsLeadingV(string raw, int[] expected)
    {
        Assert.True(DeviceCompat.TryParse(raw, out var parts));
        Assert.Equal(expected, parts);
    }

    [Fact]
    public void DeviceCompat_MinOsWithLeadingV_RejectsOlderDevice()
    {
        Assert.False(DeviceCompat.TryParse("v", out _));
        var row = MakeRow(1, "iPhone", "v6.0", familyTextOverride: "iPhone");
        Assert.False(DeviceCompat.Pass(row, CompatFilterMode.Installable, "iPhone4,1", "5.1.1", "N94AP"));
        Assert.True(DeviceCompat.Pass(row, CompatFilterMode.Installable, "iPhone4,1", "6.0", "N94AP"));
    }

    [Theory]
    [InlineData("iPhone, iPad", "iPhone5,2", true)]
    [InlineData("iPhone, iPad", "iPad2,1", true)]
    [InlineData("iPhone + iPad", "iPhone4,1", true)]
    [InlineData("iPhone + iPad", "iPad3,1", true)]
    [InlineData("iPod touch, iPad", "iPod5,1", true)]
    [InlineData("iPod touch, iPad", "iPad2,1", true)]
    [InlineData("iPhone", "iPad2,1", false)]
    [InlineData("iPad", "iPhone5,2", false)]
    public void DeviceCompat_IsFamilyCompatible_HandlesCompositeFamilies(
        string rawFamily,
        string productType,
        bool expected)
    {
        var row = MakeRow(1, rawFamily, "4.0", familyTextOverride: "3.5\" + iPad");
        Assert.Equal(expected, DeviceCompat.Pass(row, CompatFilterMode.Installable, productType, "8.1.2", null));
    }

    // ── P2: JobViewModel CanCancel & DeviceQueueViewModel SelectedJob cleanup ─

    [Fact]
    public async Task JobViewModel_And_DeviceQueueViewModel_KeepCanCancelAndSelectionInSync()
    {
        await RunOnStaWithDispatcherAsync(async () =>
        {
            var queue = new QueueService(
                new FakeCliRunner(), new FakeAfcHelper(), readback: null,
                new RecordingProgress<QueueEvent>(), new RecordingProgress<LogLine>());
            var qvm = new DeviceQueueViewModel(queue, new DeviceInfo
            {
                Udid = "m3-test",
                Name = "M3 iPhone",
                Product = "iPhone4,1",
                Version = "7.1.1",
                CpuArch = "armv7",
            });

            var item1 = new QueueItem
            {
                Udid = "m3-test",
                Kind = JobKind.Install,
                BundleId = "com.test.one",
                FilePath = @"C:\tmp\one.ipa",
                PackageKey = @"C:\tmp\one.ipa",
                Status = QueueStatus.Pending,
            };
            var item2 = new QueueItem
            {
                Udid = "m3-test",
                Kind = JobKind.Install,
                BundleId = "com.test.two",
                FilePath = @"C:\tmp\two.ipa",
                PackageKey = @"C:\tmp\two.ipa",
                Status = QueueStatus.Done,
            };

            var job1 = qvm.AddJob(item1);
            var job2 = qvm.AddJob(item2);

            var jobCanCancelChanged = 0;
            job1.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(JobViewModel.CanCancel))
                    jobCanCancelChanged++;
            };

            var cmdCanExecuteChanged = 0;
            EventHandler requeryHandler = (_, _) => cmdCanExecuteChanged++;
            qvm.CancelSelectedCommand.CanExecuteChanged += requeryHandler;
            try
            {
                // Selecting pending job enables cancel
                qvm.SelectedJob = job1;
                await Dispatcher.Yield(DispatcherPriority.Background);
                Assert.True(qvm.CancelSelectedCommand.CanExecute(null));
                Assert.True(cmdCanExecuteChanged >= 1);

                // Status transition Pending -> Done notifies CanCancel & raises CanExecuteChanged
                var prevJobEvents = jobCanCancelChanged;
                var prevCmdEvents = cmdCanExecuteChanged;
                qvm.Apply(new JobStatusEvent("m3-test", job1.Id, QueueStatus.Done, null));
                await Dispatcher.Yield(DispatcherPriority.Background);
                Assert.False(job1.CanCancel);
                Assert.False(qvm.CancelSelectedCommand.CanExecute(null));
                Assert.True(jobCanCancelChanged > prevJobEvents);
                Assert.True(cmdCanExecuteChanged > prevCmdEvents);

                // UpdateFrom changing Kind (Install -> Uninstall) notifies CanCancel & CanExecuteChanged even when status becomes Uninstalling
                prevJobEvents = jobCanCancelChanged;
                prevCmdEvents = cmdCanExecuteChanged;
                item1.Kind = JobKind.Uninstall;
                item1.Status = QueueStatus.Uninstalling;
                qvm.AddJob(item1);
                await Dispatcher.Yield(DispatcherPriority.Background);
                Assert.False(job1.CanCancel);
                Assert.False(qvm.CancelSelectedCommand.CanExecute(null));
                Assert.True(jobCanCancelChanged > prevJobEvents);
                Assert.True(cmdCanExecuteChanged > prevCmdEvents);

                // UpdateFrom back to Pending notifies CanCancel -> true
                item1.Kind = JobKind.Install;
                item1.Status = QueueStatus.Pending;
                qvm.AddJob(item1);
                Assert.True(job1.CanCancel);
                Assert.True(qvm.CancelSelectedCommand.CanExecute(null));

                // RemoveJob on non-selected job keeps SelectedJob
                qvm.RemoveJob(job2.Id);
                Assert.Same(job1, qvm.SelectedJob);

                // RemoveJob on selected job clears SelectedJob and disables command
                qvm.RemoveJob(job1.Id);
                Assert.Null(qvm.SelectedJob);
                Assert.False(qvm.CancelSelectedCommand.CanExecute(null));

                // ClearFinished clears stale SelectedJob when finished, keeps when pending
                var pendingItem = new QueueItem
                {
                    Udid = "m3-test",
                    Kind = JobKind.Install,
                    BundleId = "com.test.p",
                    FilePath = @"C:\tmp\p.ipa",
                    Status = QueueStatus.Pending,
                };
                var doneItem = new QueueItem
                {
                    Udid = "m3-test",
                    Kind = JobKind.Install,
                    BundleId = "com.test.d",
                    FilePath = @"C:\tmp\d.ipa",
                    Status = QueueStatus.Done,
                };
                var pendingJob = qvm.AddJob(pendingItem);
                var doneJob = qvm.AddJob(doneItem);

                qvm.SelectedJob = doneJob;
                Assert.Equal(1, qvm.ClearFinished());
                Assert.Null(qvm.SelectedJob);
                Assert.False(qvm.CancelSelectedCommand.CanExecute(null));

                qvm.SelectedJob = pendingJob;
                Assert.Equal(0, qvm.ClearFinished());
                Assert.Same(pendingJob, qvm.SelectedJob);
                Assert.True(qvm.CancelSelectedCommand.CanExecute(null));
            }
            finally
            {
                qvm.CancelSelectedCommand.CanExecuteChanged -= requeryHandler;
                GC.KeepAlive(requeryHandler);
            }
        }, TestTimeout);
    }

    // ── P2: Background commit group snapshot replacement & MaxKnownGroups ─────

    [Fact]
    public void LibraryView_CommitBackgroundBuild_ReplacesSnapshotsAndTrimsKnownGroups()
    {
        var seed = new List<PackageRow>
        {
            new() { Id = 1, ScanRootId = 1, FilePath = @"C:\lib\a1.ipa", FileName = "a1.ipa", DisplayName = "Alpha", BundleId = "com.a", Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true },
            new() { Id = 2, ScanRootId = 1, FilePath = @"C:\lib\a2.ipa", FileName = "a2.ipa", DisplayName = "Alpha", BundleId = "com.a", Version = "2.0", ParseState = ParseStates.Ok, ExistsFlag = true },
            new() { Id = 3, ScanRootId = 1, FilePath = @"C:\lib\b1.ipa", FileName = "b1.ipa", DisplayName = "Beta", BundleId = "com.b", Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true },
            new() { Id = 4, ScanRootId = 1, FilePath = @"C:\lib\b2.ipa", FileName = "b2.ipa", DisplayName = "Beta", BundleId = "com.b", Version = "2.0", ParseState = ParseStates.Ok, ExistsFlag = true },
        };

        var view = new LibraryView { BundleMode = LibraryBundleDisplayMode.Collapsed };
        view.ReplaceAll(seed);

        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var snapshotsField = typeof(LibraryView).GetField("_groupSnapshots", flags)!;
        var knownField = typeof(LibraryView).GetField("_knownGroups", flags)!;
        var collapsedField = typeof(LibraryView).GetField("_collapsed", flags)!;

        // Build 1: both com.a and com.b
        var res1 = LibraryView.ExecuteBackgroundBuild(view.CaptureBackgroundBuildInput(), multiSelectActive: false, CancellationToken.None);
        view.CommitBackgroundBuild(res1);
        var snaps1 = (System.Collections.IDictionary)snapshotsField.GetValue(view)!;
        Assert.Equal(2, snaps1.Count);
        Assert.True(snaps1.Contains("com.a"));
        Assert.True(snaps1.Contains("com.b"));

        // Build 2: filter to Alpha only -> _groupSnapshots must replace (not keep stale com.b)
        view.Scope = new SearchScope { IsName = true, IsBundleId = false, IsFileName = false };
        view.SearchText = "Alpha";
        var res2 = LibraryView.ExecuteBackgroundBuild(view.CaptureBackgroundBuildInput(), multiSelectActive: false, CancellationToken.None);
        view.CommitBackgroundBuild(res2);
        var snaps2 = (System.Collections.IDictionary)snapshotsField.GetValue(view)!;
        Assert.Single(snaps2.Keys);
        Assert.True(snaps2.Contains("com.a"));
        Assert.False(snaps2.Contains("com.b"));

        // Build 3: filter to no matches -> _groupSnapshots must be cleared
        view.SearchText = "NoSuchPackage";
        var res3 = LibraryView.ExecuteBackgroundBuild(view.CaptureBackgroundBuildInput(), multiSelectActive: false, CancellationToken.None);
        view.CommitBackgroundBuild(res3);
        var snaps3 = (System.Collections.IDictionary)snapshotsField.GetValue(view)!;
        Assert.Empty(snaps3.Keys);

        // MaxKnownGroups trimming: seed > 5000 known/collapsed entries, add 1 new group via background commit
        var known = (HashSet<string>)knownField.GetValue(view)!;
        var collapsed = (HashSet<string>)collapsedField.GetValue(view)!;
        for (var i = 0; i < 5001; i++)
        {
            var id = $"com.stale.{i}";
            known.Add(id);
            collapsed.Add(id);
        }

        view.SearchText = "";
        view.ApplyDelta(
        [
            new PackageRow { Id = 5, ScanRootId = 1, FilePath = @"C:\lib\n1.ipa", FileName = "n1.ipa", DisplayName = "New", BundleId = "com.new", Version = "1.0", ParseState = ParseStates.Ok, ExistsFlag = true },
            new PackageRow { Id = 6, ScanRootId = 1, FilePath = @"C:\lib\n2.ipa", FileName = "n2.ipa", DisplayName = "New", BundleId = "com.new", Version = "2.0", ParseState = ParseStates.Ok, ExistsFlag = true },
        ]);

        var res4 = LibraryView.ExecuteBackgroundBuild(view.CaptureBackgroundBuildInput(), multiSelectActive: false, CancellationToken.None);
        view.CommitBackgroundBuild(res4);

        // 活跃组保留原状态，所有 5001 个过期组被裁剪，新组默认收起
        Assert.Equal(3, known.Count);
        Assert.Contains("com.a", known);
        Assert.Contains("com.b", known);
        Assert.Contains("com.new", known);
        Assert.DoesNotContain("com.stale.0", known);
        Assert.Equal(3, collapsed.Count);
        Assert.Contains("com.a", collapsed);
        Assert.Contains("com.b", collapsed);
        Assert.Contains("com.new", collapsed);
    }

    // ── Helper: Run async action with a WPF DispatcherSynchronizationContext ─

    private static async Task RunOnStaWithDispatcherAsync(Func<Task> action, TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var prevCtx = SynchronizationContext.Current;
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

            var timer = new DispatcherTimer { Interval = timeout };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                tcs.TrySetException(new TimeoutException($"STA dispatcher test exceeded {timeout}."));
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
            };
            timer.Start();

            dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(() =>
            {
                Task task;
                try
                {
                    task = action();
                }
                catch (Exception ex)
                {
                    timer.Stop();
                    tcs.TrySetException(ex);
                    dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                    return;
                }

                _ = task.ContinueWith(
                    completed =>
                    {
                        timer.Stop();
                        if (completed.IsFaulted)
                            tcs.TrySetException(completed.Exception!.InnerExceptions);
                        else if (completed.IsCanceled)
                            tcs.TrySetCanceled();
                        else
                            tcs.TrySetResult();
                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.FromCurrentSynchronizationContext());
            }));

            try
            {
                Dispatcher.Run();
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        await tcs.Task.WaitAsync(timeout + TimeSpan.FromSeconds(1));
    }
}

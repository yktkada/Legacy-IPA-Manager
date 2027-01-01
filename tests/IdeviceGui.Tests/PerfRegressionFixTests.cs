using System.Diagnostics;
using System.Reflection;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Microsoft.Data.Sqlite;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class PerfRegressionFixTests
{
    private static readonly BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static T GetField<T>(object target, string name)
        => (T)target.GetType().GetField(name, PrivateInstance)!.GetValue(target)!;

    internal static void SetField<T>(object target, string name, T value)
        => target.GetType().GetField(name, PrivateInstance)!.SetValue(target, value);

    internal static void InvokeRefreshMarkers(MainViewModel vm, bool updateInstalled = true)
    {
        var mi = typeof(MainViewModel).GetMethod("RefreshLibraryMarkers", PrivateInstance)!;
        mi.Invoke(vm, new object[] { updateInstalled });
    }

    internal static void InvokeResetMarkerTracking(MainViewModel vm)
    {
        var mi = typeof(MainViewModel).GetMethod("ResetMarkerTrackingForAdoptedRows", PrivateInstance)!;
        mi.Invoke(vm, Array.Empty<object>());
    }

    internal static Dictionary<string, InstalledApp>? InvokeGetInstalledLookup(
        MainViewModel vm, string udid, long dataVersion, IReadOnlyList<InstalledApp>? installed, int installedCount, string contentSig)
    {
        var mi = typeof(MainViewModel).GetMethod("GetOrBuildInstalledLookup", PrivateInstance)!;
        return (Dictionary<string, InstalledApp>?)mi.Invoke(vm, new object?[] { udid, dataVersion, installed, installedCount, contentSig });
    }

    [Fact]
    public void RefreshMarkers_InstalledLookupCache_ReusesOnSameVersionAndRebuildsOnChange()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var installed = new List<InstalledApp> { new("com.a", "1.0", VersionKnown: true, DisplayName: "Alpha") };
            var first = InvokeGetInstalledLookup(vm, "u1", 3L, installed, installed.Count, "sig-1");
            Assert.NotNull(first);
            Assert.Same(first, InvokeGetInstalledLookup(vm, "u1", 3L, installed, installed.Count, "sig-1"));
            // 内容签名变化 -> 重建
            Assert.NotSame(first, InvokeGetInstalledLookup(vm, "u1", 3L, installed, installed.Count, "sig-2"));
            // 列表引用/版本变化 -> 重建
            var newList = new List<InstalledApp> { new("com.a", "2.0", VersionKnown: true, DisplayName: "Alpha") };
            Assert.NotSame(InvokeGetInstalledLookup(vm, "u1", 3L, installed, installed.Count, "sig-2"),
                InvokeGetInstalledLookup(vm, "u1", 4L, newList, newList.Count, "sig-3"));

            // 重置标记追踪后不得复用旧表（缓存失效）。
            InvokeResetMarkerTracking(vm);
            Assert.Null(GetField<Dictionary<string, InstalledApp>?>(vm, "_cachedInstalledLookup"));
            Assert.False(GetField<bool>(vm, "_cachedInstalledLookupValid"));
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }

    internal static List<PackageRow> Build100kRows(int dupBundles = 2005, int dupRows = 14_500)
    {
        var rows = new List<PackageRow>(100_000);
        for (var i = 0; i < 100_000; i++)
        {
            var isDup = i < dupRows;
            var bundleId = isDup ? $"com.dup.{i % dupBundles}" : $"com.uniq.{i}";
            rows.Add(new PackageRow
            {
                Id = i + 1,
                ScanRootId = 1,
                FilePath = $@"L:\perf100k\root\pkg_{i}.ipa",
                FileName = $"pkg_{i}.ipa",
                NormalizedPath = $@"l:\perf100k\root\pkg_{i}.ipa",
                DisplayName = $"App {i % 500}",
                BundleId = bundleId,
                Version = isDup ? $"1.{i / dupBundles}" : "1.0",
                AppSize = 1_000_000 + i,
                FileSize = 500_000 + i,
                ParseState = ParseStates.Ok,
                ExistsFlag = true,
            });
        }
        return rows;
    }

    // ── Fix 1: PrepareRowsForEmptyView parity ───────────────────────────────

    [Fact]
    public void PrepareRowsForEmptyView_AdjacentWithMissingRows_MatchesSyncBuildExactly()
    {
        var rows = new List<PackageRow>
        {
            new() { Id = 1, ScanRootId = 1, FilePath = @"C:\a1.ipa", FileName = "a1.ipa", DisplayName = "Alpha", BundleId = "com.a", Version = "1.0", AppSize = 100, ExistsFlag = true, ParseState = ParseStates.Ok },
            new() { Id = 2, ScanRootId = 1, FilePath = @"C:\a2.ipa", FileName = "a2.ipa", DisplayName = "Alpha", BundleId = "com.a", Version = "2.0", AppSize = 300, ExistsFlag = true, ParseState = ParseStates.Ok },
            new() { Id = 3, ScanRootId = 1, FilePath = @"C:\a3.ipa", FileName = "a3.ipa", DisplayName = "Alpha", BundleId = "com.a", Version = "3.0", AppSize = 200, ExistsFlag = false, ParseState = ParseStates.Ok },
            new() { Id = 4, ScanRootId = 1, FilePath = @"C:\b1.ipa", FileName = "b1.ipa", DisplayName = "Beta", BundleId = "com.b", Version = "1.0", AppSize = 400, ExistsFlag = true, ParseState = ParseStates.Ok },
            new() { Id = 5, ScanRootId = 1, FilePath = @"C:\b2.ipa", FileName = "b2.ipa", DisplayName = "Beta", BundleId = "com.b", Version = "2.0", AppSize = 500, ExistsFlag = false, ParseState = ParseStates.Ok },
            new() { Id = 6, ScanRootId = 1, FilePath = @"C:\c1.ipa", FileName = "c1.ipa", DisplayName = "Gamma", BundleId = "com.c", Version = "1.0", AppSize = 50, ExistsFlag = true, ParseState = ParseStates.Ok },
        };

        var sorts = new[]
        {
            new LibrarySort(LibrarySortField.AppSize, Descending: true),
            new LibrarySort(LibrarySortField.Name, Descending: false),
            new LibrarySort(LibrarySortField.Version, Descending: true),
        };

        foreach (var sort in sorts)
        {
            var asyncView = new LibraryView { BundleMode = LibraryBundleDisplayMode.Adjacent, Sort = sort };
            var prepared = LibraryView.PrepareRowsForEmptyView(rows, LibraryBundleDisplayMode.Adjacent, sort);
            Assert.True(asyncView.TryAdoptPreparedRows(prepared, rows, allowReplacePreview: true));
            var res = LibraryView.ExecuteBackgroundBuild(asyncView.CaptureBackgroundBuildInput(), false, CancellationToken.None);
            Assert.Empty(res.ChangedBorderRows);
            asyncView.CommitBackgroundBuild(res);

            var syncView = new LibraryView { BundleMode = LibraryBundleDisplayMode.Adjacent, Sort = sort };
            syncView.ReplaceAll(rows);
            var syncRows = syncView.Build();

            Assert.Equal(syncRows.Count, res.FinalRows.Count);
            for (var i = 0; i < syncRows.Count; i++)
            {
                Assert.Equal(syncRows[i].Id, res.FinalRows[i].Id);
                Assert.Equal(syncRows[i].IsGroupMember, res.FinalRows[i].IsGroupMember);
                Assert.Equal(syncRows[i].IsGroupStart, res.FinalRows[i].IsGroupStart);
                Assert.Equal(syncRows[i].IsGroupEnd, res.FinalRows[i].IsGroupEnd);
            }
        }
    }

    // ── Fix 2: SchemaSql.EnsureSecondaryIndexes read-only fast path ─────────

    [Fact]
    public void EnsureSecondaryIndexes_ReadOnlyConnection_SucceedsWhenIndexExists()
    {
        using var ws = new TestWorkspace("perffix-index-ro");
        var dbPath = ws.Full("library.db");
        using (var db = AppDatabase.Open(dbPath))
        {
            Assert.Equal(SchemaSql.CurrentVersion, db.UserVersion);
        }

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = dbPath,
            Mode = SqliteOpenMode.ReadOnly,
        }.ToString();

        using var roConn = new SqliteConnection(connStr);
        roConn.Open();

        // Must NOT attempt DDL write when IX_Packages_IconKey already exists.
        var ex = Record.Exception(() => SchemaSql.EnsureSecondaryIndexes(roConn));
        Assert.Null(ex);
    }

    [Fact]
    public void EnsureSecondaryIndexes_CreatesMissingIndex_OnLegacyDbReopen()
    {
        using var ws = new TestWorkspace("perffix-index-missing");
        var dbPath = ws.Full("library.db");
        using (var db = AppDatabase.Open(dbPath))
        {
            db.Write(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "DROP INDEX IF EXISTS IX_Packages_IconKey;";
                return cmd.ExecuteNonQuery();
            });
        }

        SqliteConnection.ClearAllPools();

        bool IndexExists(AppDatabase database) => database.Read(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type='index' AND name='IX_Packages_IconKey' LIMIT 1;";
            return cmd.ExecuteScalar() is not null;
        });

        using (var reopened = AppDatabase.Open(dbPath))
        {
            // 同步 Open 只读检查并记录缺失索引，不在首屏路径执行建索引 DDL。
            Assert.Contains(reopened.PendingSecondaryIndexes, x => x.Name == "IX_Packages_IconKey");
            Assert.False(reopened.PendingSecondaryIndexesCompleted);
            Assert.False(IndexExists(reopened));
            // 建索引前查询仍合法（缺索引仅影响性能，不影响正确性）。
            var count = reopened.Read(conn =>
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM Packages;";
                return Convert.ToInt64(cmd.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
            });
            Assert.Equal(0L, count);

            // 首屏后后台调用：单事务补建，补建后索引存在且状态标记完成（重复调用幂等）。
            Assert.True(reopened.CompletePendingSecondaryIndexes());
            Assert.True(reopened.PendingSecondaryIndexesCompleted);
            Assert.True(IndexExists(reopened));
            Assert.True(reopened.CompletePendingSecondaryIndexes());
        }
    }

    // ── Fix 3: Incremental RefreshLibraryMarkers equivalence & speed ────────

    internal static void AssertInstalledStatesMatchFullScan(
        LibraryView view,
        IReadOnlyList<InstalledApp>? installed,
        string step)
    {
        var lookup = InstalledAppSet.ToLookup(installed);
        foreach (var row in view.AllFiles)
        {
            var expected = InstalledMatcher.Classify(lookup, row.BundleId, row.PackageVersionForQueue, row.Name) switch
            {
                InstalledMatchKind.SameVersion => LibraryInstalledState.Yes,
                InstalledMatchKind.OtherVersion => LibraryInstalledState.OtherVersion,
                _ => LibraryInstalledState.None,
            };
            Assert.True(expected == row.InstalledState,
                $"[{step}] row id={row.Id} bundle={row.BundleId} ver={row.PackageVersionForQueue}: expected={expected}, actual={row.InstalledState}");
        }
    }

    [Fact]
    public void RefreshLibraryMarkers_Incremental_MatchesFullScan_AcrossAllTransitions()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var queue = GetField<QueueService>(vm, "_queue");
            var view = GetField<LibraryView>(vm, "_libraryView");
            var vlist = GetField<VirtualLibraryList>(vm, "_libraryRows");
            var lastInstalledMarked = GetField<HashSet<LibraryRow>>(vm, "_lastInstalledMarkedRows");

            var pkgRows = new List<PackageRow>
            {
                new() { Id = 1, ScanRootId = 1, FilePath = @"C:\a1.ipa", FileName = "a1.ipa", DisplayName = "Alpha", BundleId = "com.a", Version = "1.0", ExistsFlag = true, ParseState = ParseStates.Ok },
                new() { Id = 2, ScanRootId = 1, FilePath = @"C:\a2.ipa", FileName = "a2.ipa", DisplayName = "Alpha", BundleId = "com.a", Version = "2.0", ExistsFlag = true, ParseState = ParseStates.Ok },
                new() { Id = 3, ScanRootId = 1, FilePath = @"C:\a3.ipa", FileName = "a3.ipa", DisplayName = "alpha", BundleId = "com.a", Version = "1.0", ExistsFlag = true, ParseState = ParseStates.Ok }, // name case mismatch
                new() { Id = 4, ScanRootId = 1, FilePath = @"C:\b1.ipa", FileName = "b1.ipa", DisplayName = "Beta", BundleId = "com.b", Version = "1.0", ExistsFlag = true, ParseState = ParseStates.Ok },
                new() { Id = 5, ScanRootId = 1, FilePath = @"C:\b2.ipa", FileName = "b2.ipa", DisplayName = "Beta", BundleId = "com.b", Version = "2.0", ExistsFlag = true, ParseState = ParseStates.Ok },
                new() { Id = 6, ScanRootId = 1, FilePath = @"C:\c1.ipa", FileName = "c1.ipa", DisplayName = "Gamma", BundleId = "com.c", Version = "3.0", ExistsFlag = true, ParseState = ParseStates.Ok },
                new() { Id = 7, ScanRootId = 1, FilePath = @"C:\no_bid.ipa", FileName = "no_bid.ipa", DisplayName = "NoBid", BundleId = "", Version = "1.0", ExistsFlag = true, ParseState = ParseStates.Ok },
            };

            view.BundleMode = LibraryBundleDisplayMode.Adjacent;
            view.ReplaceAll(pkgRows);
            vlist.ReplaceAll(view.Build());

            var dev1 = new DeviceQueueViewModel(queue, new DeviceInfo { Udid = "u1", Name = "D1", Product = "iPhone4,1", Version = "7.1.1", Online = true });
            var dev2 = new DeviceQueueViewModel(queue, new DeviceInfo { Udid = "u2", Name = "D2", Product = "iPhone3,1", Version = "6.1.3", Online = true });
            vm.Devices.Add(dev1);
            vm.Devices.Add(dev2);
            vm.SelectedDevice = dev1;

            // 1. Null installed -> O(1) skip, zero marked rows.
            InvokeRefreshMarkers(vm);
            Assert.Empty(lastInstalledMarked);
            AssertInstalledStatesMatchFullScan(view, null, "1-null");

            // 2. Lightweight installed list (sizes = 0).
            var installedLight = new List<InstalledApp>
            {
                new("com.a", "1.0", VersionKnown: true, DisplayName: "Alpha"),
                new("com.b", "", VersionKnown: false, DisplayName: "Beta"), // unknown version -> OtherVersion
            };
            dev1.Apply(new InstalledAppsEvent("u1", installedLight));
            InvokeRefreshMarkers(vm);
            AssertInstalledStatesMatchFullScan(view, installedLight, "2-light");
            Assert.Equal(4, lastInstalledMarked.Count); // a1 (Yes), a2 (Other), b1 (Other), b2 (Other)
            var sigAfterLight = GetField<string>(vm, "_lastInstalledMarkerContentSig");

            // 3. Size-enriched list (new List reference, same BundleId/Version/DisplayName).
            var installedSized = new List<InstalledApp>
            {
                new("com.a", "1.0", VersionKnown: true, DisplayName: "Alpha", AppSizeBytes: 1024),
                new("com.b", "", VersionKnown: false, DisplayName: "Beta", AppSizeBytes: 2048),
            };
            dev1.Apply(new InstalledAppsEvent("u1", installedSized));
            InvokeRefreshMarkers(vm);
            Assert.Equal(sigAfterLight, GetField<string>(vm, "_lastInstalledMarkerContentSig"));
            AssertInstalledStatesMatchFullScan(view, installedSized, "3-sized");

            // 4. Version upgrade + uninstall com.b + install com.c.
            var installedChanged = new List<InstalledApp>
            {
                new("com.a", "2.0", VersionKnown: true, DisplayName: "Alpha"),
                new("com.c", "3.0", VersionKnown: true, DisplayName: "Gamma"),
            };
            dev1.Apply(new InstalledAppsEvent("u1", installedChanged));
            InvokeRefreshMarkers(vm);
            AssertInstalledStatesMatchFullScan(view, installedChanged, "4-changed");

            // 5. updateInstalled=false must preserve InstalledState.
            InvokeRefreshMarkers(vm, updateInstalled: false);
            AssertInstalledStatesMatchFullScan(view, installedChanged, "5-preserve-installed");

            // 6. Switch BundleMode to Collapsed without DataVersion change -> group rows must get InstalledState!
            view.BundleMode = LibraryBundleDisplayMode.Collapsed;
            vlist.ReplaceAll(view.Build());
            InvokeRefreshMarkers(vm);
            Assert.True(view.TryGetGroupRow("com.a", out var grpA));
            Assert.Equal(LibraryInstalledState.Yes, grpA.InstalledState);
            Assert.True(view.TryGetGroupRow("com.b", out var grpB));
            Assert.Equal(LibraryInstalledState.None, grpB.InstalledState);

            // 7. Switch to second device with empty installed -> all cleared to None.
            dev2.Apply(new InstalledAppsEvent("u2", Array.Empty<InstalledApp>()));
            vm.SelectedDevice = dev2;
            InvokeRefreshMarkers(vm);
            Assert.Empty(lastInstalledMarked);
            AssertInstalledStatesMatchFullScan(view, Array.Empty<InstalledApp>(), "7-switch-empty");
            Assert.Equal(LibraryInstalledState.None, grpA.InstalledState);

            // 8. DataVersion change (ReplaceAll) resets stale marks and re-evaluates.
            vm.SelectedDevice = dev1;
            InvokeRefreshMarkers(vm);
            AssertInstalledStatesMatchFullScan(view, installedChanged, "8-before-replace");

            var lookupBefore = GetField<Dictionary<string, InstalledApp>?>(vm, "_cachedInstalledLookup");
            Assert.NotNull(lookupBefore);
            // 同一份 installed 列表/版本/内容签名：直接复用缓存的 InstalledAppSet 查找表（不再每次进度刷新 ToLookup）。
            var lookupReused = InvokeGetInstalledLookup(vm, "u1", view.DataVersion, installedChanged, installedChanged.Count,
                GetField<string>(vm, "_lastInstalledMarkerContentSig"));
            Assert.Same(lookupBefore, lookupReused);

            var newPkgRows = new List<PackageRow>
            {
                new() { Id = 1, ScanRootId = 1, FilePath = @"C:\a1.ipa", FileName = "a1.ipa", DisplayName = "Alpha", BundleId = "com.a", Version = "2.0", ExistsFlag = true, ParseState = ParseStates.Ok },
                new() { Id = 2, ScanRootId = 1, FilePath = @"C:\a2.ipa", FileName = "a2.ipa", DisplayName = "Alpha", BundleId = "com.a", Version = "9.0", ExistsFlag = true, ParseState = ParseStates.Ok },
            };
            view.ReplaceAll(newPkgRows);
            vlist.ReplaceAll(view.Build());
            InvokeRefreshMarkers(vm);
            AssertInstalledStatesMatchFullScan(view, installedChanged, "8-after-replace");
            Assert.True(view.TryGetGroupRow("com.a", out var grpAAfter));
            Assert.Equal(LibraryInstalledState.Yes, grpAAfter.InstalledState);
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }
}

/// <summary>
/// Heavy 100k-row wall-clock assertions isolated in Integration tier to prevent parallel CPU jitter in Unit.
/// </summary>
[Trait("Category", "Integration")]
public sealed class PerfRegressionHeavyIntegrationTests
{
    [Fact]
    public void CommitBackgroundBuild_100k_Adjacent_PrecomputedBorders_ZeroChangedAndFast()
    {
        var rows = PerfRegressionFixTests.Build100kRows();

        // Warm up JIT cleanly on a tiny view (same as real app).
        var warmView = new LibraryView { BundleMode = LibraryBundleDisplayMode.Adjacent };
        warmView.ReplaceAll(rows.Take(6).ToList());
        warmView.CommitBackgroundBuild(
            LibraryView.ExecuteBackgroundBuild(warmView.CaptureBackgroundBuildInput(), false, CancellationToken.None));

        var view = new LibraryView { BundleMode = LibraryBundleDisplayMode.Adjacent };
        var prepared = LibraryView.PrepareRowsForEmptyView(rows, LibraryBundleDisplayMode.Adjacent, view.Sort);
        Assert.NotNull(prepared.RowsByBundle);
        Assert.True(view.TryAdoptPreparedRows(prepared, rows, allowReplacePreview: true));

        var result = LibraryView.ExecuteBackgroundBuild(
            view.CaptureBackgroundBuildInput(), multiSelectActive: false, CancellationToken.None);

        // Pre-computing Adjacent borders on detached rows eliminates 14.5k UI-thread cold writes.
        Assert.Empty(result.ChangedBorderRows);

        var sw = Stopwatch.StartNew();
        view.CommitBackgroundBuild(result);
        sw.Stop();

        Assert.True(sw.Elapsed.TotalMilliseconds < 2.0,
            $"Expected CommitBackgroundBuild < 2.0 ms on 100k Adjacent (target ~0.02 ms), actual={sw.Elapsed.TotalMilliseconds:F3} ms");

        // Verify duplicate groups got exact member/start/end flags.
        var dupGroup = result.FinalRows.Where(r => r.BundleId == "com.dup.0").ToList();
        Assert.True(dupGroup.Count >= 2);
        Assert.True(dupGroup[0].IsGroupMember && dupGroup[0].IsGroupStart && !dupGroup[0].IsGroupEnd);
        for (var i = 1; i < dupGroup.Count - 1; i++)
            Assert.True(dupGroup[i].IsGroupMember && !dupGroup[i].IsGroupStart && !dupGroup[i].IsGroupEnd);
        Assert.True(dupGroup[^1].IsGroupMember && !dupGroup[^1].IsGroupStart && dupGroup[^1].IsGroupEnd);

        // Singleton row must not carry group flags.
        var single = result.FinalRows.First(r => r.BundleId == "com.uniq.50000");
        Assert.False(single.IsGroupMember || single.IsGroupStart || single.IsGroupEnd);
    }

    [Fact]
    public void RefreshLibraryMarkers_100k_NullAnd24Installed_FastAndAccurate()
    {
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper());
        try
        {
            var queue = PerfRegressionFixTests.GetField<QueueService>(vm, "_queue");
            var view = PerfRegressionFixTests.GetField<LibraryView>(vm, "_libraryView");
            var vlist = PerfRegressionFixTests.GetField<VirtualLibraryList>(vm, "_libraryRows");
            var lastInstalledMarked = PerfRegressionFixTests.GetField<HashSet<LibraryRow>>(vm, "_lastInstalledMarkedRows");

            var rows = PerfRegressionFixTests.Build100kRows();
            view.BundleMode = LibraryBundleDisplayMode.Adjacent;
            var prepared = LibraryView.PrepareRowsForEmptyView(rows, LibraryBundleDisplayMode.Adjacent, view.Sort);
            Assert.True(view.TryAdoptPreparedRows(prepared, rows, allowReplacePreview: true));
            PerfRegressionFixTests.InvokeResetMarkerTracking(vm);
            PerfRegressionFixTests.SetField(vm, "_rowsByBundleCache", prepared.RowsByBundle);
            PerfRegressionFixTests.SetField(vm, "_rowsByBundleDataVersion", view.DataVersion);
            var bgRes = LibraryView.ExecuteBackgroundBuild(view.CaptureBackgroundBuildInput(), false, CancellationToken.None);
            view.CommitBackgroundBuild(bgRes);
            vlist.ReplaceAll(bgRes.FinalRows, bgRes.VisibleIndex);

            var dev = new DeviceQueueViewModel(queue, new DeviceInfo { Udid = "u100k", Name = "iPhone 4S", Product = "iPhone4,1", Version = "7.1.1", Online = true });
            vm.Devices.Add(dev);
            vm.SelectedDevice = dev;

            // Warm-up reflection + null fast path
            PerfRegressionFixTests.SetField<string?>(vm, "_lastMarkerSignature", null);
            var swNull = Stopwatch.StartNew();
            PerfRegressionFixTests.InvokeRefreshMarkers(vm);
            swNull.Stop();
            Assert.Empty(lastInstalledMarked);
            Assert.True(swNull.Elapsed.TotalMilliseconds < 10.0,
                $"Expected null-installed 100k marker pass < 10 ms, actual={swNull.Elapsed.TotalMilliseconds:F3} ms");

            // 24 installed apps from the duplicate bundles
            var installed = new List<InstalledApp>(24);
            for (var i = 0; i < 24; i++)
                installed.Add(new InstalledApp($"com.dup.{i}", "1.0", VersionKnown: true, DisplayName: $"App {i % 500}"));
            dev.Apply(new InstalledAppsEvent("u100k", installed));

            var sw24 = Stopwatch.StartNew();
            PerfRegressionFixTests.InvokeRefreshMarkers(vm);
            sw24.Stop();

            Assert.True(sw24.Elapsed.TotalMilliseconds < 10.0,
                $"Expected 24-installed 100k incremental marker pass < 10 ms, actual={sw24.Elapsed.TotalMilliseconds:F3} ms");
            Assert.True(lastInstalledMarked.Count > 0);
            PerfRegressionFixTests.AssertInstalledStatesMatchFullScan(view, installed, "100k-24installed");
        }
        finally
        {
            vm.DetachAppEvents();
        }
    }
}

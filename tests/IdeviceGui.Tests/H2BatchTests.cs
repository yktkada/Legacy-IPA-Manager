using System.Collections.Specialized;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.ViewModels;
using IdeviceGui.Tests.CyDownloadTests;
using IdeviceIndex;
using IdeviceShared;
using Xunit;
using IndexStrings = IdeviceIndex.Resources.Strings;
using IndexUpdaterClient = IdeviceIndex.UpdaterClient;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class H2BatchTests
{
    private static string RepoRoot([CallerFilePath] string thisFile = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(thisFile)!, "..", ".."));

    // ── HD-09: BulkObservableCollection<T> ────────────────────────────────────

    [Fact]
    public void HD09_BulkObservableCollection_ReplaceAll_NullDoesNotClearOrNotify()
    {
        var col = new BulkObservableCollection<string>(["a", "b"]);
        var events = 0;
        col.CollectionChanged += (_, _) => events++;

        Assert.Throws<ArgumentNullException>(() => col.ReplaceAll(null!));
        Assert.Equal(["a", "b"], col);
        Assert.Equal(0, events);
    }

    [Fact]
    public void HD09_BulkObservableCollection_ReplaceAll_SkipIfSame_MatchesFlag()
    {
        var col = new BulkObservableCollection<int>([1, 2, 3]);
        var events = new List<NotifyCollectionChangedAction>();
        col.CollectionChanged += (_, e) => events.Add(e.Action);

        col.ReplaceAll([1, 2, 3], skipIfSame: true);
        Assert.Empty(events);
        Assert.Equal([1, 2, 3], col);

        col.ReplaceAll([1, 2, 3], skipIfSame: false);
        Assert.Equal([NotifyCollectionChangedAction.Reset], events);
        Assert.Equal([1, 2, 3], col);

        col.ReplaceAll([3, 2, 1], skipIfSame: true);
        Assert.Equal(2, events.Count);
        Assert.Equal([3, 2, 1], col);
    }

    [Fact]
    public void HD09_BulkObservableCollection_EnsureCapacity_InsertRangeClamp_AddRange_RemoveRange()
    {
        var col = new BulkObservableCollection<int>([10, 20]);
        var events = new List<NotifyCollectionChangedAction>();
        col.CollectionChanged += (_, e) => events.Add(e.Action);

        col.EnsureCapacity(64);
        Assert.Equal([10, 20], col);
        Assert.Empty(events);

        col.InsertRange(-5, [1, 2]);
        Assert.Equal([1, 2, 10, 20], col);

        col.InsertRange(999, [30, 40]);
        Assert.Equal([1, 2, 10, 20, 30, 40], col);

        col.AddRange([50, 60]);
        Assert.Equal([1, 2, 10, 20, 30, 40, 50, 60], col);

        col.RemoveRange(2, 3);
        Assert.Equal([1, 2, 40, 50, 60], col);

        // Empty / non-positive no-ops must not raise events
        col.AddRange([]);
        col.InsertRange(0, []);
        col.RemoveRange(0, 0);

        Assert.Equal(4, events.Count);
        Assert.All(events, action => Assert.Equal(NotifyCollectionChangedAction.Reset, action));
    }

    // ── HD-10: AboutSyncCoordinator ───────────────────────────────────────────

    [Fact]
    public async Task HD10_AboutSyncCoordinator_CoalescesConcurrent_ThrottlesWindow_AndGuardsRevision()
    {
        var nowMs = 1_000L;
        using var coordinator = new AboutSyncCoordinator(TimeSpan.FromSeconds(10), () => nowMs);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCount = 0;

        async Task FakeFetch()
        {
            Interlocked.Increment(ref callCount);
            started.TrySetResult();
            await release.Task;
        }

        // Single-flight coalescing
        var first = coordinator.RunRefreshAsync(FakeFetch, ignoreThrottle: true);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var second = coordinator.RunRefreshAsync(FakeFetch, ignoreThrottle: false);
        Assert.Same(first, second);
        Assert.Equal(1, Volatile.Read(ref callCount));

        release.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        // Throttled within 10 s
        nowMs = 5_000L;
        await coordinator.RunRefreshAsync(() =>
        {
            Interlocked.Increment(ref callCount);
            return Task.CompletedTask;
        }, ignoreThrottle: false);
        Assert.Equal(1, Volatile.Read(ref callCount));

        // Allowed after 10 s elapsed
        nowMs = 11_000L;
        await coordinator.RunRefreshAsync(() =>
        {
            Interlocked.Increment(ref callCount);
            return Task.CompletedTask;
        }, ignoreThrottle: false);
        Assert.Equal(2, Volatile.Read(ref callCount));

        // ignoreThrottle bypasses throttle when idle
        nowMs = 12_000L;
        await coordinator.RunRefreshAsync(() =>
        {
            Interlocked.Increment(ref callCount);
            return Task.CompletedTask;
        }, ignoreThrottle: true);
        Assert.Equal(3, Volatile.Read(ref callCount));

        // StateRevision monotonic guard
        coordinator.SeedRevision(5);
        Assert.False(coordinator.TryAcceptRevision(4));
        Assert.True(coordinator.TryAcceptRevision(5));
        Assert.True(coordinator.TryAcceptRevision(8));
        Assert.False(coordinator.TryAcceptRevision(7));

        // TryConsumeThrottleWindow contract
        nowMs = 50_000L;
        Assert.True(coordinator.TryConsumeThrottleWindow(nowMs));
        Assert.False(coordinator.TryConsumeThrottleWindow(nowMs + 1_000));
        Assert.True(coordinator.TryConsumeThrottleWindow(nowMs + 10_000));

        // Dispose blocks further refreshes and revision updates
        coordinator.Dispose();
        Assert.True(coordinator.IsDisposed);
        Assert.False(coordinator.TryAcceptRevision(99));
        await coordinator.RunRefreshAsync(() =>
        {
            Interlocked.Increment(ref callCount);
            return Task.CompletedTask;
        }, ignoreThrottle: true);
        Assert.Equal(3, Volatile.Read(ref callCount));
    }

    // ── HD-11: CyDownloadRefresh Drag Selection ───────────────────────────────

    [Fact]
    public void HD11_LibraryViewModel_DragSelect_SkipsGroups_TracksDeltaCount_AndFallsBackOnAnchorMismatch()
    {
        using var ws = new CyTestWorkspace("h2-hd11-lib");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        var store = new LibraryStore(db);
        using var log = new FileLog(ws.Full("test.log"));
        var settings = new AppSettings();
        using var vm = new LibraryViewModel(
            repo, store, ws.Root, ws.Full("pool"), log, new NoOpUiTimer(),
            () => settings, update => settings = update(settings), _ => { });

        var header = new LibraryRowItem { Id = 1, IsGroup = true, GroupCount = 2, NameText = "Group" };
        var m1 = new LibraryRowItem { Id = 2, IsGroupMember = true, NameText = "Member 1" };
        var m2 = new LibraryRowItem { Id = 3, IsGroupMember = true, NameText = "Member 2" };
        var s1 = new LibraryRowItem { Id = 4, NameText = "Single 1" };

        var rows = (VirtualRowList<LibraryRowItem>)vm.Rows;
        rows.ReplaceAll([header, m1, m2, s1]);
        vm.IsMultiSelectMode = true;

        Assert.True(vm.BeginDragSelection(header));
        vm.SelectDragRange(s1);
        Assert.False(header.IsMultiSelected);
        Assert.True(m1.IsMultiSelected);
        Assert.True(m2.IsMultiSelected);
        Assert.True(s1.IsMultiSelected);
        Assert.Equal(3, vm.MultiSelectedCount);

        // Shrink range back to m1 -> incremental O(delta) count decrement
        vm.SelectDragRange(m1);
        Assert.False(header.IsMultiSelected);
        Assert.True(m1.IsMultiSelected);
        Assert.False(m2.IsMultiSelected);
        Assert.False(s1.IsMultiSelected);
        Assert.Equal(1, vm.MultiSelectedCount);

        // Simulate collection shift mid-drag so cached anchor index mismatches -> falls back to Apply
        var prepended = new LibraryRowItem { Id = 99, NameText = "Prepended" };
        rows.ReplaceAll([prepended, header, m1, m2, s1]);
        vm.SelectDragRange(m2);
        Assert.False(header.IsMultiSelected);
        Assert.True(m1.IsMultiSelected);
        Assert.True(m2.IsMultiSelected);
        Assert.False(s1.IsMultiSelected);
        Assert.Equal(2, vm.MultiSelectedCount);

        vm.EndDragSelection();
    }

    [Fact]
    public void HD11_BrowseViewModel_DragSelect_TracksDeltaCount_AndFallsBackOnAnchorMismatch()
    {
        using var ws = new CyTestWorkspace("h2-hd11-browse");
        using var db = ArchiveDatabase.Open(ws.Full("archive.db"));
        var repo = new PackageRepository(db);
        var store = new LibraryStore(db);
        using var log = new FileLog(ws.Full("test.log"));
        var settings = new AppSettings();
        using var vm = new BrowseViewModel(
            db, repo, store, log, new NoOpUiTimer(), () => settings, _ => { });

        static PackageItemViewModel MakeItem(string id, string ver) => new(new PackageRow(
            Id: 0, PackageId: id, Name: id, Version: ver, Architecture: "iphoneos-arm",
            Section: "Tweaks", Author: null, Maintainer: null, Website: null, Depiction: null,
            Description: null, Depends: null, PreDepends: null, Provides: null, Tags: null,
            Filename: $"pool/{id}.deb", Size: 10, InstalledSize: null, Md5: null, Sha256: null, Repo: "repo"));

        var p1 = MakeItem("pkg.a", "2.0");
        p1.SetGroupHeaderVisual(groupCount: 2, isCollapsed: true);
        var p2 = MakeItem("pkg.b", "1.0");
        var p3 = MakeItem("pkg.c", "1.0");

        var visible = (VirtualRowList<PackageItemViewModel>)vm.VisiblePackages;
        visible.ReplaceAll([p1, p2, p3]);
        vm.IsMultiSelectMode = true;

        // PackageItemViewModel.IsGroupHeader is the real latest-version package row, so it remains selectable
        Assert.True(vm.BeginDragSelection(p1));
        vm.SelectDragRange(p3);
        Assert.True(p1.IsMultiSelected);
        Assert.True(p2.IsMultiSelected);
        Assert.True(p3.IsMultiSelected);
        Assert.Equal(3, vm.MultiSelectedCount);

        vm.SelectDragRange(p1);
        Assert.True(p1.IsMultiSelected);
        Assert.False(p2.IsMultiSelected);
        Assert.False(p3.IsMultiSelected);
        Assert.Equal(1, vm.MultiSelectedCount);

        // Anchor index mismatch fallback
        var prepended = MakeItem("pkg.0", "1.0");
        visible.ReplaceAll([prepended, p1, p2, p3]);
        vm.SelectDragRange(p2);
        Assert.False(prepended.IsMultiSelected);
        Assert.True(p1.IsMultiSelected);
        Assert.True(p2.IsMultiSelected);
        Assert.False(p3.IsMultiSelected);
        Assert.Equal(2, vm.MultiSelectedCount);

        vm.EndDragSelection();
    }

    // ── HD-13: XAML Virtualization & Theme_CardListBoxStyle ───────────────────

    [Fact]
    public void HD13_TargetListsAndCardListBoxStyle_EnableFullVirtualization()
    {
        var root = RepoRoot();
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";

        // Theme_CardListBoxStyle sets ScrollViewer.CanContentScroll="True"
        var fluentDoc = XDocument.Load(Path.Combine(root, @"IdeviceGui\prototype\IdeviceShared.Wpf\Themes\Theme.Fluent.xaml"));
        var cardStyle = fluentDoc.Descendants()
            .FirstOrDefault(e => e.Name.LocalName == "Style" && (string?)e.Attribute(x + "Key") == "Theme_CardListBoxStyle");
        Assert.NotNull(cardStyle);
        var canContentScrollSetter = cardStyle!.Elements()
            .FirstOrDefault(e => e.Name.LocalName == "Setter" && (string?)e.Attribute("Property") == "ScrollViewer.CanContentScroll");
        Assert.NotNull(canContentScrollSetter);
        Assert.Equal("True", (string?)canContentScrollSetter!.Attribute("Value"));

        void AssertVirtualized(string relPath, string elementName, bool isDataGrid)
        {
            var doc = XDocument.Load(Path.Combine(root, relPath));
            var el = doc.Descendants().FirstOrDefault(e => (string?)e.Attribute(x + "Name") == elementName);
            Assert.NotNull(el);
            Assert.Equal("True", (string?)el!.Attribute("VirtualizingPanel.IsVirtualizing"));
            Assert.Equal("Recycling", (string?)el.Attribute("VirtualizingPanel.VirtualizationMode"));
            Assert.Equal("Item", (string?)el.Attribute("VirtualizingPanel.ScrollUnit"));
            Assert.Equal("2,4", (string?)el.Attribute("VirtualizingPanel.CacheLength"));
            Assert.Equal("Item", (string?)el.Attribute("VirtualizingPanel.CacheLengthUnit"));
            if (isDataGrid)
            {
                Assert.Equal("True", (string?)el.Attribute("EnableRowVirtualization"));
                Assert.Equal("True", (string?)el.Attribute("EnableColumnVirtualization"));
            }
            else
            {
                Assert.Equal("True", (string?)el.Attribute("ScrollViewer.CanContentScroll"));
            }
        }

        AssertVirtualized(@"IdeviceGui\prototype\CyDownloadRefresh\Views\ClosureWindow.xaml", "DownloadGrid", isDataGrid: true);
        AssertVirtualized(@"IdeviceGui\prototype\CyDownloadRefresh\Views\ClosureWindow.xaml", "SatisfiedGrid", isDataGrid: true);
        AssertVirtualized(@"IdeviceGui\prototype\CyDownloadRefresh\Views\ClosureWindow.xaml", "UnresolvedGrid", isDataGrid: true);
        AssertVirtualized(@"IdeviceGui\prototype\CyDownloadRefresh\Views\MainWindow.xaml", "DeviceDebGrid", isDataGrid: true);
        AssertVirtualized(@"IdeviceGui\prototype\CyDownloadRefresh\Views\MainWindow.xaml", "QueueList", isDataGrid: false);
        AssertVirtualized(@"IdeviceGui\prototype\CyDownloadRefresh\Views\MainWindow.xaml", "LogsList", isDataGrid: false);
        AssertVirtualized(@"IdeviceGui\prototype\IdeviceGui\Views\Backups\AppBackupView.xaml", "BackupsGrid", isDataGrid: true);
        AssertVirtualized(@"IdeviceGui\prototype\IdeviceGui\Views\MainWindow.xaml", "QueueList", isDataGrid: false);
        AssertVirtualized(@"IdeviceGui\prototype\IdeviceIndex\MainWindow.xaml", "QueueList", isDataGrid: false);
    }

    // ── HD-14: UpdaterClient.TryOpenReleasePageAsync ──────────────────────────

    [Fact]
    public async Task HD14_TryOpenReleasePageAsync_RejectsUnsafeUrlsAndInvalidOpenProgram()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.False((await IndexUpdaterClient.TryOpenReleasePageAsync(null, ct: ct)).Ok);
        Assert.False((await IndexUpdaterClient.TryOpenReleasePageAsync("", ct: ct)).Ok);
        Assert.False((await IndexUpdaterClient.TryOpenReleasePageAsync("javascript:alert(1)", ct: ct)).Ok);
        Assert.False((await IndexUpdaterClient.TryOpenReleasePageAsync("file:///C:/Windows/notepad.exe", ct: ct)).Ok);
        Assert.False((await IndexUpdaterClient.TryOpenReleasePageAsync("https://example.com/" + new string('a', 2050), ct: ct)).Ok);
        Assert.False((await IndexUpdaterClient.TryOpenReleasePageAsync("https://example.com/a\nb", ct: ct)).Ok);

        // Non-exe existing file must be rejected
        var tempDir = Path.Combine(RepoRoot(), "probe", "test-tmp", $"h2-hd14-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var nonExePath = Path.Combine(tempDir, "not-an-exe.cmd");
            File.WriteAllText(nonExePath, "@echo off");
            var nonExeRes = await IndexUpdaterClient.TryOpenReleasePageAsync("https://example.com/release", nonExePath, ct: ct);
            Assert.False(nonExeRes.Ok);
            Assert.Contains(".exe", nonExeRes.Error ?? "", StringComparison.OrdinalIgnoreCase);

            var missingExe = Path.Combine(tempDir, "missing-browser.exe");
            var missingRes = await IndexUpdaterClient.TryOpenReleasePageAsync("https://example.com/release", missingExe, ct: ct);
            Assert.False(missingRes.Ok);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }

        // Valid URL check
        Assert.True(IndexUpdaterClient.TryCreateSafeHttpUri("https://github.com/yktkada/Legacy-IPA-Manager/releases/latest", out var uri));
        Assert.NotNull(uri);

        // Confirm IdeviceIndex release page callers route through UpdaterClient / UpdaterAboutUiHelper
        var mainCs = File.ReadAllText(Path.Combine(RepoRoot(), @"IdeviceGui\prototype\IdeviceIndex\MainWindow.xaml.cs"));
        Assert.Contains("UpdaterClient.TryOpenReleasePageAsync(targetUrl, openProgram: openProg)", mainCs, StringComparison.Ordinal);

        var settingsCs = File.ReadAllText(Path.Combine(RepoRoot(), @"IdeviceGui\prototype\IdeviceIndex\SettingsWindow.xaml.cs"));
        Assert.Contains("UpdaterAboutUiHelper.OpenReleasePageAsync(", settingsCs, StringComparison.Ordinal);
        Assert.Contains("openProgram: OpenLinkProgramBox.Text", settingsCs, StringComparison.Ordinal);
    }

    // ── HD-15: IndexAdvancedFilterWindow Size Validation & Swap ───────────────

    [Fact]
    public void HD15_SizeValidation_RejectsInvalid_SwapsReversed_AndAllowsDuplicates()
    {
        static IndexAdvancedFilterState MakeState(params IndexAdvancedFilterCondition[] conditions)
            => new()
            {
                Enabled = true,
                Groups = [new IndexAdvancedFilterGroup { Conditions = conditions.ToList() }],
            };

        // Invalid text rejected in both English and Chinese
        using (IndexStrings.UseCultureScope(new CultureInfo("en-US")))
        {
            var bad = MakeState(new IndexAdvancedFilterCondition { Column = IndexFilterColumn.SizeMb, Min = "abc" });
            Assert.False(IndexAdvancedFilterWindow.TryValidateAndNormalizeSizeConditions(bad, out var err));
            Assert.Contains("abc", err ?? "", StringComparison.Ordinal);
        }
        using (IndexStrings.UseCultureScope(new CultureInfo("zh-CN")))
        {
            var neg = MakeState(new IndexAdvancedFilterCondition { Column = IndexFilterColumn.SizeMb, Max = "-5" });
            Assert.False(IndexAdvancedFilterWindow.TryValidateAndNormalizeSizeConditions(neg, out var err));
            Assert.Contains("-5", err ?? "", StringComparison.Ordinal);
        }

        // Reversed range is swapped automatically
        var reversed = new IndexAdvancedFilterCondition { Column = IndexFilterColumn.SizeMb, Min = "100", Max = "10" };
        Assert.True(IndexAdvancedFilterWindow.TryValidateAndNormalizeSizeConditions(MakeState(reversed), out var noErr));
        Assert.Null(noErr);
        Assert.Equal("10", reversed.Min);
        Assert.Equal("100", reversed.Max);

        // Open-ended ranges and duplicate SizeMb columns are allowed
        var dup1 = new IndexAdvancedFilterCondition { Column = IndexFilterColumn.SizeMb, Min = "5", Max = "" };
        var dup2 = new IndexAdvancedFilterCondition { Column = IndexFilterColumn.SizeMb, Min = "", Max = "50" };
        Assert.True(IndexAdvancedFilterWindow.TryValidateAndNormalizeSizeConditions(MakeState(dup1, dup2), out _));

        // Disabled invalid condition does not block apply
        var disabledBad = new IndexAdvancedFilterCondition { Column = IndexFilterColumn.SizeMb, Enabled = false, Min = "bad" };
        Assert.True(IndexAdvancedFilterWindow.TryValidateAndNormalizeSizeConditions(MakeState(disabledBad), out _));
    }

    private sealed class NoOpUiTimer : IUiTimer
    {
        public IDisposable ScheduleOnce(TimeSpan delay, Action action) => NoOpDisposable.Instance;
    }

    private sealed class NoOpDisposable : IDisposable
    {
        public static readonly NoOpDisposable Instance = new();
        public void Dispose() { }
    }
}

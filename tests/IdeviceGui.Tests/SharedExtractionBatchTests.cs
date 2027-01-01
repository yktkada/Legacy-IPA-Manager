using System.Windows;
using System.Windows.Controls;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.ViewModels;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

public sealed class SharedExtractionBatchTests
{
    [Theory]
    [InlineData("Legacy Manager", "manager", TextSearchMatchMode.Contains, true)]
    [InlineData("Legacy Manager", "legacy", TextSearchMatchMode.Prefix, true)]
    [InlineData("Legacy Manager", "manager", TextSearchMatchMode.Prefix, false)]
    [InlineData("Legacy Manager", "legacy manager", TextSearchMatchMode.Exact, true)]
    [InlineData("  Legacy Manager  ", "legacy manager", TextSearchMatchMode.Exact, true)]
    [InlineData("Legacy Manager", "legacy", TextSearchMatchMode.Exact, false)]
    [InlineData(null, "abc", TextSearchMatchMode.Contains, false)]
    [InlineData("abc", "", TextSearchMatchMode.Contains, false)]
    [InlineData("abc", null, TextSearchMatchMode.Exact, false)]
    public void TextSearchMatcher_Matches_AllModes(string? candidate, string? query, TextSearchMatchMode mode, bool expected)
        => Assert.Equal(expected, TextSearchMatcher.Matches(candidate, query, mode));

    [Fact]
    public void TextSearchMatcher_MatchesAny_And_ModeRoundTrip()
    {
        Assert.True(TextSearchMatcher.MatchesAny(TextSearchMatchMode.Contains, "saurik", "Cydia", null, "apt.saurik.com"));
        Assert.False(TextSearchMatcher.MatchesAny(TextSearchMatchMode.Exact, "saurik", "apt.saurik.com", "BigBoss"));
        Assert.False(TextSearchMatcher.MatchesAny(TextSearchMatchMode.Contains, "", "Cydia"));

        Assert.Equal("contains", TextSearchMatcher.ToKey(TextSearchMatchMode.Contains));
        Assert.Equal("prefix", TextSearchMatcher.ToKey(TextSearchMatchMode.Prefix));
        Assert.Equal("exact", TextSearchMatcher.ToKey(TextSearchMatchMode.Exact));

        Assert.Equal(TextSearchMatchMode.Contains, TextSearchMatcher.ParseMode(null));
        Assert.Equal(TextSearchMatchMode.Contains, TextSearchMatcher.ParseMode("unknown"));
        Assert.Equal(TextSearchMatchMode.Prefix, TextSearchMatcher.ParseMode("\"prefix\""));
        Assert.Equal(TextSearchMatchMode.Exact, TextSearchMatcher.ParseMode("EXACT"));
    }

    [Theory]
    [InlineData("v6, v7", new[] { "v7" }, true)]
    [InlineData("v7s, arm64", new[] { "v7" }, false)]
    [InlineData("v7f", new[] { "v7" }, false)]
    [InlineData("ARM64", new[] { "arm64" }, true)]
    [InlineData("", new[] { "v7" }, false)]
    [InlineData(null, new[] { "v7" }, false)]
    [InlineData("v7", new string[0], true)]
    public void ArchFilterMatcher_MatchesContains_ExactTokenBoundary(string? value, string[] selected, bool expected)
        => Assert.Equal(expected, ArchFilterMatcher.MatchesContains(value, selected));

    [Fact]
    public void FirmwareCompatibility_Parses_And_Formats_ExpectedLabels()
    {
        var unbounded = FirmwareCompatibility.Parse(null, null);
        Assert.True(unbounded.IsUnbounded);
        Assert.Equal("", unbounded.Format());

        var bounded = FirmwareCompatibility.Parse("firmware (>= 4.0), firmware (<< 8.0)");
        Assert.True(bounded.Contains("4.0"));
        Assert.True(bounded.Contains("7.1.2"));
        Assert.False(bounded.Contains("8.0"));
        Assert.Equal("4.0–8.0", bounded.Format());

        var minOnly = FirmwareCompatibility.Parse("firmware (>= 5.0)");
        Assert.Equal("5.0+", minOnly.Format());

        var maxOnly = FirmwareCompatibility.Parse("firmware (<= 6.1.6)");
        Assert.Equal("≤6.1.6", maxOnly.Format());

        var empty = minOnly.Intersect(FirmwareCompatibility.Parse("firmware (<= 4.3.5)"));
        Assert.True(empty.IsEmpty);
        Assert.Equal("", empty.Format());
    }

    [Fact]
    public void AutoTargetResolver_SelectsCompatibleDevice_And_BuildsHeaders()
    {
        Assert.NotEmpty(FirmwareCatalog.Entries);

        var arm32Target = AutoTargetResolver.ResolveForPackage("firmware (>= 4.0), firmware (<= 6.1.6)");
        Assert.True(DebianVersion.TryParse(arm32Target.IosVersion, out var ios));
        Assert.True(ios.CompareTo(DebianVersion.Parse("4.0")) >= 0);
        Assert.True(ios.CompareTo(DebianVersion.Parse("6.1.6")) <= 0);
        Assert.False(string.IsNullOrWhiteSpace(arm32Target.ProductType));

        var arm64Target = AutoTargetResolver.ResolveForPackage(
            "firmware (>= 7.0), firmware (<= 9.3.3)",
            architecture: "iphoneos-arm64");
        Assert.Contains(arm64Target.Arches, a => a.Contains("arm64", StringComparison.OrdinalIgnoreCase));

        var headers = AutoTargetResolver.BuildHttpHeaders(arm64Target);
        Assert.Equal(arm64Target.IosVersion, headers["X-Firmware"]);
        Assert.Equal(arm64Target.ProductType, headers["X-Machine"]);

        var fallback = BuiltInTargets.IPhone4S613;
        var unboundedTarget = AutoTargetResolver.ResolveForPackage(null, fallback: fallback);
        Assert.Equal(fallback.ProductType, unboundedTarget.ProductType);
        Assert.Equal(fallback.IosVersion, unboundedTarget.IosVersion);
    }

    [Fact]
    public async Task UsbmuxTcpForwarder_RejectsInvalidArgumentsAndDisposesCleanly()
    {
        var ct = TestContext.Current.CancellationToken;
        Assert.Throws<ArgumentOutOfRangeException>(() => new UsbmuxTcpForwarder(1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new UsbmuxTcpForwarder(1, 70000));
        await Assert.ThrowsAnyAsync<ArgumentException>(() => UsbmuxTcpForwarder.StartAsync("", 22, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => UsbmuxTcpForwarder.StartAsync("0123456789abcdef", 0, ct));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => UsbmuxTcpForwarder.StartAsync("0123456789abcdef", 70000, ct));

        var syncFwd = new UsbmuxTcpForwarder(1, 22);
        syncFwd.Start();
        Assert.True(syncFwd.LocalPort > 0);
        syncFwd.Start(); // 幂等
        syncFwd.Dispose();
        syncFwd.Dispose(); // 幂等
        Assert.Throws<ObjectDisposedException>(() => syncFwd.Start());

        await using var asyncFwd = new UsbmuxTcpForwarder(1, 22);
        asyncFwd.Start();
        Assert.True(asyncFwd.LocalPort > 0);
    }

    [Fact]
    public async Task UsbmuxTcpForwarder_ConcurrentStartAndDispose_DoesNotLeakOrThrowUnexpectedly()
    {
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < 64; i++)
        {
            var fwd = new UsbmuxTcpForwarder(1, 22);
            using var gate = new ManualResetEventSlim(false);
            var startTask = Task.Run(() =>
            {
                gate.Wait(ct);
                try
                {
                    fwd.Start();
                }
                catch (ObjectDisposedException)
                {
                    // Dispose 先于 Start 完成时允许抛出 ObjectDisposedException
                }
            }, ct);
            var disposeTask = Task.Run(() =>
            {
                gate.Wait(ct);
                fwd.Dispose();
            }, ct);
            gate.Set();
            await Task.WhenAll(startTask, disposeTask);
            fwd.Dispose();
            Assert.Throws<ObjectDisposedException>(() => fwd.Start());
        }
    }

    [Fact]
    public void CyDownload_RowIndicator_MatchesSharedTemplateStates()
    {
        var pkg = new PackageItemViewModel(new PackageRow(
            Id: 1,
            PackageId: "com.example.pkg",
            Name: "Example",
            Version: "1.0",
            Architecture: "iphoneos-arm",
            Section: "Tweaks",
            Maintainer: null,
            Author: null,
            Website: null,
            Depiction: null,
            Description: null,
            Depends: null,
            PreDepends: null,
            Provides: null,
            Tags: null,
            Filename: null,
            Size: 1024,
            InstalledSize: null,
            Md5: null,
            Sha256: null,
            Repo: "saurik",
            MinIos: null));

        Assert.Equal("None", pkg.RowIndicator);

        pkg.SetGroupHeaderVisual(3, isCollapsed: true);
        Assert.Equal("Dot", pkg.RowIndicator);

        pkg.SetGroupHeaderVisual(3, isCollapsed: false);
        Assert.Equal("BarTop", pkg.RowIndicator);

        pkg.SetGroupMemberVisual(isStart: true, isEnd: false);
        Assert.Equal("BarMiddle", pkg.RowIndicator);

        pkg.SetGroupMemberVisual(isStart: false, isEnd: true);
        Assert.Equal("BarBottom", pkg.RowIndicator);

        var libHeader = new LibraryRowItem { IsGroup = true, GroupCount = 2, IsCollapsed = true };
        Assert.Equal("Dot", libHeader.RowIndicator);
        var libExpanded = new LibraryRowItem { IsGroup = true, GroupCount = 2, IsCollapsed = false };
        Assert.Equal("BarTop", libExpanded.RowIndicator);
        var libSingleMember = new LibraryRowItem { IsGroupMember = true, IsGroupStart = true, IsGroupEnd = true, HasGroupHeaderAbove = false };
        Assert.Equal("BarSingle", libSingleMember.RowIndicator);
        var libLastMember = new LibraryRowItem { IsGroupMember = true, IsGroupStart = false, IsGroupEnd = true, HasGroupHeaderAbove = true };
        Assert.Equal("BarBottom", libLastMember.RowIndicator);
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class SharedExtractionUiTests
{
    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { failure = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void AdvancedFilterEditorHost_SupportsGroupLifecycle_RoundTrip_And_DuplicateDetection()
    {
        RunOnSta(() =>
        {
            var panel = new StackPanel();
            var columns = new[]
            {
                new FilterColumnDescriptor { Key = "name", Label = "Name", EditorKind = FilterEditorKind.Text },
                new FilterColumnDescriptor { Key = "size", Label = "Size", EditorKind = FilterEditorKind.RangeMb },
                new FilterColumnDescriptor
                {
                    Key = "state",
                    Label = "State",
                    EditorKind = FilterEditorKind.CheckList,
                    Options = [new("ok", "OK"), new("missing", "Missing")],
                },
            };
            var strings = new AdvancedFilterDialogStrings
            {
                GroupHeaderFormat = "Group {0}",
                GroupJoinLabel = " Join: ",
                JoinAnd = "AND",
                JoinOr = "OR",
                AddCondition = "Add Condition",
                RemoveGroup = "Remove Group",
                TextModeExact = "Exact",
                TextModeContains = "Contains",
                ModeRange = "Range",
            };

            var host = new AdvancedFilterEditorHost(panel, columns, strings, SystemColors.ControlBrushKey);
            host.Load([
                new FilterGroupDraft
                {
                    JoinIsOr = true,
                    Conditions =
                    [
                        new FilterConditionDraft { ColumnKey = "name", TextIsExact = true, Text = "Chrono" },
                        new FilterConditionDraft { ColumnKey = "state", SelectedValues = ["missing"] },
                    ],
                },
            ]);

            Assert.Single(host.Groups);
            Assert.Equal(2, host.Groups[0].Rows.Count);

            var collected = host.CollectGroups();
            Assert.True(collected[0].JoinIsOr);
            Assert.True(collected[0].Conditions[0].TextIsExact);
            Assert.Equal("Chrono", collected[0].Conditions[0].Text);
            Assert.Equal(["missing"], collected[0].Conditions[1].SelectedValues);
            Assert.Null(host.FindDuplicateColumn(collected[0].Conditions));

            host.AddGroup(new FilterGroupDraft
            {
                Conditions = [new FilterConditionDraft { ColumnKey = "name", Text = "Dup" }],
            });
            Assert.Equal(2, host.Groups.Count);
            var dup = host.FindDuplicateColumn(host.CollectGroups().SelectMany(g => g.Conditions));
            Assert.NotNull(dup);
            Assert.Equal("name", dup!.Key);

            host.ClearAll();
            Assert.Single(host.Groups);
            Assert.Single(host.Groups[0].Rows);
        });
    }

    [Fact]
    public void WpfTreeHelper_And_DataGridInteractionHelper_WorkOnVisualTree()
    {
        RunOnSta(() =>
        {
            var root = new StackPanel();
            var innerBorder = new Border();
            var leafText = new TextBlock { Text = "hi" };
            innerBorder.Child = leafText;
            root.Children.Add(innerBorder);

            // Force visual tree instantiation
            root.Measure(new Size(100, 100));
            root.Arrange(new Rect(0, 0, 100, 100));

            Assert.Same(leafText, WpfTreeHelper.FindVisualParent<TextBlock>(leafText));
            Assert.Null(WpfTreeHelper.FindVisualAncestor<TextBlock>(leafText));
            Assert.Same(innerBorder, WpfTreeHelper.FindVisualAncestor<Border>(leafText));
            Assert.Same(leafText, WpfTreeHelper.FindVisualChild<TextBlock>(root));

            var found = new List<TextBlock>();
            WpfTreeHelper.CollectVisualChildren(root, found);
            Assert.Single(found);
            Assert.Null(DataGridInteractionHelper.FindRowFromSource(leafText));
        });
    }

    [Fact]
    public void AdvancedFilterEditorHost_RowControls_AreVerticallyCenteredAndNotStretched()
    {
        RunOnSta(() =>
        {
            var panel = new StackPanel();
            var columns = new[]
            {
                new FilterColumnDescriptor
                {
                    Key = "Name",
                    Label = "Name",
                    EditorKind = FilterEditorKind.Text,
                },
            };
            var strings = new AdvancedFilterDialogStrings
            {
                GroupHeaderFormat = "G{0}",
                GroupJoinLabel = "Join",
                JoinAnd = "AND",
                JoinOr = "OR",
                AddCondition = "+",
                RemoveGroup = "-",
                TextModeExact = "Exact",
                TextModeContains = "Contains",
                ModeRange = "Range",
            };
            var host = new AdvancedFilterEditorHost(panel, columns, strings, "SubtleKey");
            host.Load([]);

            var row = host.Groups[0].Rows[0];
            Assert.Equal(VerticalAlignment.Center, row.ColumnBox.VerticalAlignment);
            Assert.Equal(VerticalAlignment.Center, row.RemoveButton.VerticalAlignment);
            var rowPanel = Assert.IsType<StackPanel>(row.Root.Child);
            var editorHost = Assert.IsType<Border>(rowPanel.Children[2]);
            Assert.Equal(VerticalAlignment.Center, editorHost.VerticalAlignment);

            row.RemoveButton.MinHeight = 28;
            row.Root.Measure(new Size(700, 100));
            row.Root.Arrange(new Rect(0, 0, 700, 48));
            Assert.InRange(row.RemoveButton.ActualHeight, 27.5, 28.5);
        });
    }
}

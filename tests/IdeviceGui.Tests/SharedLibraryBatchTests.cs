using System.Collections.Specialized;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using CyDownloadRefresh.Views;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class SharedLibraryBatchTests
{
    private enum TestCol { Name, SizeMb, Category, Repo }

    private sealed class DummyRow(string id)
    {
        public string Id { get; } = id;
    }

    [Fact]
    public void FilterValueMatchers_SizeMb_And_Validation_BehaveConsistently()
    {
        Assert.True(FilterValueMatchers.TryParseNonNegativeFiniteMb("12.5", out var mb));
        Assert.Equal(12.5, mb);
        Assert.False(FilterValueMatchers.TryParseNonNegativeFiniteMb("-1", out _));
        Assert.False(FilterValueMatchers.TryParseNonNegativeFiniteMb("NaN", out _));
        Assert.False(FilterValueMatchers.TryParseNonNegativeFiniteMb("Infinity", out _));

        Assert.True(FilterValueMatchers.TryValidateRangeMb("10", "50", out var nMin, out var nMax, out var minMb, out var maxMb));
        Assert.Equal("10", nMin);
        Assert.Equal("50", nMax);
        Assert.Equal(10, minMb);
        Assert.Equal(50, maxMb);
        Assert.False(FilterValueMatchers.TryValidateRangeMb("100", "20", out _, out _, out _, out _));

        var fiftyMbBytes = 50L * 1024 * 1024;
        Assert.True(FilterValueMatchers.MatchesSizeBytes(fiftyMbBytes, "50", "100", maxExclusive: false));
        Assert.False(FilterValueMatchers.MatchesSizeBytes(fiftyMbBytes, "10", "50", maxExclusive: true));
        Assert.True(FilterValueMatchers.MatchesSizeBytes(fiftyMbBytes, "10", "50", maxExclusive: false));
        Assert.False(FilterValueMatchers.MatchesSizeBytes(-1, "1", "", maxExclusive: false));
    }

    [Fact]
    public void FilterValueMatchers_Version_Text_And_Selected_Work()
    {
        var parsedVer = FilterValueMatchers.ParseVersionParts("v4.3.2-beta");
        Assert.NotNull(parsedVer);
        Assert.Equal([4, 3, 2], parsedVer);
        Assert.Equal(0, FilterValueMatchers.CompareVersionParts([4, 3], [4, 3, 0]));
        Assert.True(FilterValueMatchers.CompareVersionParts([4, 2, 1], [4, 3]) < 0);

        Assert.True(FilterValueMatchers.MatchesVersion("6.1.3", null, SharedTextFilterMode.Contains, "6.0", "6.1.6"));
        Assert.False(FilterValueMatchers.MatchesVersion("7.0", null, SharedTextFilterMode.Contains, "6.0", "6.1.6"));
        Assert.True(FilterValueMatchers.MatchesText(" Angry Birds ", "angry birds", SharedTextFilterMode.Exact));
        Assert.True(FilterValueMatchers.MatchesText("Angry Birds HD", "birds", SharedTextFilterMode.Contains));

        Assert.True(FilterValueMatchers.MatchesAnySelected("Games", []));
        Assert.True(FilterValueMatchers.MatchesAnySelected("Games", ["games", "tools"]));
        Assert.False(FilterValueMatchers.MatchesAnySelected("Music", ["games", "tools"]));
    }

    [Fact]
    public void SharedAdvancedFilterState_QuickOperations_And_CrossGroupLock()
    {
        var state = new SharedAdvancedFilterState<TestCol>();
        Assert.False(state.IsEffective);

        Assert.True(state.ToggleQuickSelected(TestCol.Category, "Games", true));
        Assert.True(state.Enabled);
        Assert.True(state.IsEffective);
        Assert.Contains("Games", state.GetQuickSelected(TestCol.Category));

        Assert.True(state.TrySetQuickSizeRange(TestCol.SizeMb, "50", "200", maxExclusive: true));
        Assert.Equal(("50", "200", true), state.GetQuickSizeRange(TestCol.SizeMb));
        Assert.False(state.TrySetQuickSizeRange(TestCol.SizeMb, "200", "50"));

        // Put Repo in group 1 (second group) -> quick menu cannot edit Repo
        state.Groups.Add(new SharedFilterGroup<TestCol>
        {
            Join = SharedFilterJoin.Or,
            Conditions = [new SharedFilterCondition<TestCol> { Column = TestCol.Repo, Selected = ["saurik"] }],
        });
        Assert.True(state.IsQuickColumnInOtherGroup(TestCol.Repo));
        Assert.False(state.ToggleQuickSelected(TestCol.Repo, "bigboss", true));

        state.ClearQuickFilters();
        Assert.False(state.HasActiveQuickFilters());
        Assert.True(state.HasAnyActiveCondition()); // group 1 Repo still present
    }

    [Fact]
    public void GridColumnLayout_And_GridPrefsCore_RoundTrip_And_PreserveOrder()
    {
        GridColumnSpec[] defaults =
        [
            new("a", () => "A", 100, 40),
            new("b", () => "B", 120, 50),
            new("c", () => "C", 80, 30),
        ];

        var saved = GridColumnLayout.OrderForSave(
        [
            new("c", 1, 95, true),
            new("a", 0, 110, false),
        ]);
        var json = GridColumnLayout.Serialize(saved);
        var parsedSaved = GridColumnLayout.ParseSaved(json, defaults);
        var migrated = GridColumnLayout.EnsureKnownColumns(parsedSaved, defaults);

        // User order a -> c retained; missing b inserted before c at its default relative slot
        Assert.Equal(["a", "b", "c"], migrated.Select(s => s.Key).ToArray());
        Assert.False(migrated[0].Visible);
        Assert.Equal(110, migrated[0].Width);
        Assert.Equal(95, migrated[2].Width);

        Assert.Equal(GridPrefsCore.MinRowHeight, GridPrefsCore.ClampRowHeight(2));
        Assert.Equal(GridPrefsCore.MaxRowHeight, GridPrefsCore.ClampRowHeight(99));
        Assert.Equal("SizeMb:desc", GridPrefsCore.FormatSort(TestCol.SizeMb, true));
        Assert.True(GridPrefsCore.TryParseSort<TestCol>("SizeMb:desc", out var f, out var desc));
        Assert.Equal(TestCol.SizeMb, f);
        Assert.True(desc);
        Assert.False(GridPrefsCore.NextDescending(TestCol.SizeMb, true, TestCol.SizeMb, c => c == TestCol.SizeMb));
        Assert.False(GridPrefsCore.NextDescending(TestCol.SizeMb, true, TestCol.Name, c => c == TestCol.SizeMb));
    }

    [Fact]
    public void GroupTreeBuilder_Modes_And_Indicators_MatchContract()
    {
        (string Key, string Name)[] items =
        [
            ("pkg.a", "Alpha 2"),
            ("pkg.a", "Alpha 1"),
            ("pkg.b", "Beta"),
        ];

        var collapsed = GroupTreeBuilder.Build(
            items,
            x => x.Key,
            GroupDisplayMode.Collapse,
            new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "pkg.a" },
            Comparer<(string Key, string Name)>.Create((x, y) => string.CompareOrdinal(x.Name, y.Name)));
        Assert.Equal(2, collapsed.Count);
        Assert.True(collapsed[0].IsGroup);
        Assert.Equal(GroupIndicatorNames.Dot, collapsed[0].RowIndicator);
        Assert.Equal(GroupIndicatorNames.None, collapsed[1].RowIndicator);

        var expanded = GroupTreeBuilder.Build(
            items,
            x => x.Key,
            GroupDisplayMode.Collapse,
            new HashSet<string>(),
            Comparer<(string Key, string Name)>.Create((x, y) => string.CompareOrdinal(x.Name, y.Name)));
        Assert.Equal(4, expanded.Count);
        Assert.Equal(GroupIndicatorNames.BarTop, expanded[0].RowIndicator);
        Assert.Equal(GroupIndicatorNames.BarMiddle, expanded[1].RowIndicator);
        Assert.Equal(GroupIndicatorNames.BarBottom, expanded[2].RowIndicator);
        Assert.Equal(GroupIndicatorNames.None, expanded[3].RowIndicator);

        var adjacent = GroupTreeBuilder.Build(
            items,
            x => x.Key,
            GroupDisplayMode.Adjacent,
            null,
            Comparer<(string Key, string Name)>.Create((x, y) => string.CompareOrdinal(x.Name, y.Name)));
        Assert.Equal(3, adjacent.Count);
        Assert.Equal(GroupIndicatorNames.BarTop, adjacent[0].RowIndicator);
        Assert.Equal(GroupIndicatorNames.BarBottom, adjacent[1].RowIndicator);
        Assert.Equal(GroupIndicatorNames.None, adjacent[2].RowIndicator);
    }

    [Fact]
    public void VirtualRowList_ReplaceAll_UsesSingleReset_And_O1IndexOf()
    {
        var list = new VirtualRowList<DummyRow>();
        var resets = 0;
        list.CollectionChanged += (_, e) =>
        {
            if (e.Action == NotifyCollectionChangedAction.Reset) resets++;
        };

        var r1 = new DummyRow("1");
        var r2 = new DummyRow("2");
        var r3 = new DummyRow("3");
        var items = new[] { r1, r2, r3 };
        var map = new Dictionary<DummyRow, int> { [r1] = 0, [r2] = 1, [r3] = 2 };

        Assert.True(list.ReplaceAll(items, map));
        Assert.Equal(1, resets);
        Assert.Equal(3, list.Count);
        Assert.Equal(1, list.IndexOf(r2));
        Assert.Equal(-1, list.IndexOf(new DummyRow("x")));
        Assert.False(list.ReplaceAll(items, map));
        Assert.Equal(1, resets);
    }

    [Fact]
    public void QuickFilterMenuHost_Indicator_And_Submenus_WorkOnSta()
    {
        RunOnSta(() =>
        {
            var btn = new Button();
            // 默认 activeTag == null：只改文案圆点，不设置 Tag，并清掉历史遗留的 Active 标记。
            QuickFilterMenuHost.UpdateFilterButtonIndicator(btn, "筛选 ▾", hasActiveFilter: true);
            Assert.Equal("筛选 ● ▾", btn.Content);
            Assert.Null(btn.Tag);

            // 旧残留 Tag="Active" 应被清除；传入已含圆点的 baseLabel 时幂等，不出现双圆点/双箭头。
            btn.Tag = "Active";
            QuickFilterMenuHost.UpdateFilterButtonIndicator(btn, "筛选 ● ▾", hasActiveFilter: true);
            Assert.Equal("筛选 ● ▾", btn.Content);
            Assert.Null(btn.Tag);

            // 显式传 activeTag 时按 hasActiveFilter 设置 Tag。
            QuickFilterMenuHost.UpdateFilterButtonIndicator(btn, "筛选 ▾", hasActiveFilter: true, activeTag: "Active");
            Assert.Equal("筛选 ● ▾", btn.Content);
            Assert.Equal("Active", btn.Tag);

            QuickFilterMenuHost.UpdateFilterButtonIndicator(btn, "筛选 ▾", hasActiveFilter: false, activeTag: null);
            Assert.Equal("筛选 ▾", btn.Content);
            Assert.Null(btn.Tag);

            var menu = new ContextMenu();
            QuickFilterMenuHost.AddSingleChoiceSubmenu(
                menu,
                "Mode",
                null,
                "B",
                [new QuickFilterOption<int>(0, "A"), new QuickFilterOption<int>(1, "B")],
                1,
                _ => { });
            QuickFilterMenuHost.AddMultiChoiceSubmenu(
                menu,
                "Repo",
                "R",
                [("saurik", "Saurik"), ("bigboss", "BigBoss")],
                ["saurik"],
                lockedInOtherGroup: false,
                lockedSuffix: "Locked",
                onToggle: (_, _) => 2);
            QuickFilterMenuHost.AddClearAndAdvancedFooter(menu, "Clear", true, () => { }, "Advanced…", () => { });
            QuickFilterMenuHost.FinalizeMenu(menu);

            Assert.Equal(4, menu.Items.Count);
            var repoSub = Assert.IsType<MenuItem>(menu.Items[1]);
            Assert.Equal("Repo (1)", repoSub.Header);
        });
    }

    [Fact]
    public void CyGridColumns_RoundTrip_And_PreserveBrowseDefaults()
    {
        var raw = GridColumnLayout.Serialize(
            [new GridColumnState("name", 240, true)]);
        Assert.False(string.IsNullOrWhiteSpace(raw));
        var parsed = GridColumnLayout.Parse(raw, CyGridColumns.BrowseDefaults, maxWidth: 1200);
        Assert.Equal(240, parsed.First(s => s.Key == "name").Width);
        Assert.Equal(CyGridColumns.BrowseDefaults.Count, parsed.Count);
    }

    [Fact]
    public void IdeviceIndex_ToggleExpand_Tag_MatchesSharedContextMenuTags()
    {
        var src = File.ReadAllText(Path.Combine(DesktopE2ETests.ResolveRepoRoot(), "IdeviceGui", "prototype", "IdeviceIndex", "MainWindow.xaml.cs"));
        Assert.Contains("Tag = ContextMenuTags.ToggleExpand", src);
    }

    [Fact]
    public void IndexDatabase_CategoryInFilter_UsesLhsCollateNocase()
    {
        var src = File.ReadAllText(Path.Combine(DesktopE2ETests.ResolveRepoRoot(), "IdeviceGui", "prototype", "IdeviceIndex.Core", "IndexDatabase.cs"));
        Assert.Contains("e.category COLLATE NOCASE IN (", src);
        Assert.Contains("e.subgenre COLLATE NOCASE IN (", src);
        Assert.DoesNotContain(")} COLLATE NOCASE\"", src);
    }

    [Fact]
    public void CyDownloadRefresh_Keeps_FourLibraryButtons_And_RowHeight28()
    {
        var xaml = File.ReadAllText(Path.Combine(DesktopE2ETests.ResolveRepoRoot(), "IdeviceGui", "prototype", "CyDownloadRefresh", "Views", "MainWindow.xaml"));
        Assert.Contains("Library_Action_DeleteGroup", xaml);
        Assert.Contains("Library_Action_DeleteFilesAndRecords", xaml);
        Assert.Contains("Library.PruneCommand", xaml);
        Assert.Contains("OnOpenPoolFolderClick", xaml);
        Assert.Equal(3, System.Text.RegularExpressions.Regex.Matches(xaml, @"RowHeight=""28""").Count);
    }

    private static void RunOnSta(Action action)
    {
        Exception? captured = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { captured = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (captured is not null)
            throw new AggregateException(captured);
    }
}

using System.Collections.ObjectModel;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceIndex;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class BatchUiAlignmentTests
{
    private sealed record DeviceItem(string Udid, bool Online);

    [Fact]
    public void DeviceOrder_SerializeAndParseOrder_TrimDedupeFilterBlanksAndRoundTrip()
    {
        Assert.Equal("A,B,C", DeviceOrder.SerializeOrder([" A ", "B", "", "   ", "A", "C", "B "]));
        Assert.Equal(string.Empty, DeviceOrder.SerializeOrder([]));
        Assert.Equal("abc,ABC", DeviceOrder.SerializeOrder(["abc", "ABC", "abc"]));
        Assert.Throws<ArgumentNullException>(() => DeviceOrder.SerializeOrder(null!));

        Assert.Empty(DeviceOrder.ParseOrder(null));
        Assert.Empty(DeviceOrder.ParseOrder(""));
        Assert.Empty(DeviceOrder.ParseOrder("   "));
        Assert.Equal(["A", "B", "C"], DeviceOrder.ParseOrder(" A , B ,, A , C "));
        Assert.Equal(["abc", "ABC"], DeviceOrder.ParseOrder("abc,ABC,abc"));

        var serialized = DeviceOrder.SerializeOrder([" u1 ", "u2", "u1", "", "u3"]);
        Assert.Equal("u1,u2,u3", serialized);
        var parsed = DeviceOrder.ParseOrder(serialized);
        Assert.Equal(["u1", "u2", "u3"], parsed);
        Assert.Equal(serialized, DeviceOrder.SerializeOrder(parsed));
    }

    [Fact]
    public void DeviceOrder_ArrangeByOrder_OnlineFirst_PreferredRank_UnrankedStable_AndIdempotent()
    {
        var items = new ObservableCollection<DeviceItem>
        {
            new("O1", false),
            new("A", true),
            new("O2", false),
            new("B", true),
            new("C", true),
            new("D", true),
        };

        DeviceOrder.ArrangeByOrder(items, d => d.Online, d => d.Udid, new[] { "  C ", "", "C", "B" });

        // 在线组按偏好 C -> B 排前，其余在线设备保持原相对顺序 A -> D；离线组保持原相对顺序。
        Assert.Equal(["C", "B", "A", "D", "O1", "O2"], items.Select(d => d.Udid).ToArray());

        // 重复调用结果稳定。
        DeviceOrder.ArrangeByOrder(items, d => d.Online, d => d.Udid, new[] { "  C ", "", "C", "B" });
        Assert.Equal(["C", "B", "A", "D", "O1", "O2"], items.Select(d => d.Udid).ToArray());
    }

    [Fact]
    public void DeviceOrder_ArrangeByOrder_PrefersWithinOfflineGroup_AndNullPreferenceKeepsRelativeOrder()
    {
        var items = new ObservableCollection<DeviceItem>
        {
            new("O1", false),
            new("A", true),
            new("O2", false),
            new("B", true),
        };

        DeviceOrder.ArrangeByOrder(items, d => d.Online, d => d.Udid, new[] { "O2" });
        Assert.Equal(["A", "B", "O2", "O1"], items.Select(d => d.Udid).ToArray());

        var itemsNoPref = new ObservableCollection<DeviceItem>
        {
            new("O1", false),
            new("A", true),
            new("O2", false),
            new("B", true),
        };

        DeviceOrder.ArrangeByOrder(itemsNoPref, d => d.Online, d => d.Udid, null);
        Assert.Equal(["A", "B", "O1", "O2"], itemsNoPref.Select(d => d.Udid).ToArray());
    }

    [Fact]
    public async Task DevicePowerService_PowerCommands_RejectBlankUdid_AndMissingToolDirectory()
    {
        var ct = TestContext.Current.CancellationToken;
        var missingDir = Path.Combine(Path.GetTempPath(), "idg-missing-power-" + Guid.NewGuid().ToString("N"));

        foreach (var udid in new[] { "", "   " })
        {
            var restart = await DevicePowerService.RestartAsync(missingDir, udid, ct);
            Assert.False(restart.Ok);
            Assert.False(string.IsNullOrWhiteSpace(restart.Message));

            var shutdown = await DevicePowerService.ShutdownAsync(missingDir, udid, ct);
            Assert.False(shutdown.Ok);
            Assert.False(string.IsNullOrWhiteSpace(shutdown.Message));

            var sleep = await DevicePowerService.SleepAsync(missingDir, udid, ct);
            Assert.False(sleep.Ok);
            Assert.False(string.IsNullOrWhiteSpace(sleep.Message));
        }

        foreach (var toolDir in new[] { "", "   ", missingDir })
        {
            var restart = await DevicePowerService.RestartAsync(toolDir, "TEST-UDID", ct);
            Assert.False(restart.Ok);
            Assert.False(string.IsNullOrWhiteSpace(restart.Message));

            var shutdown = await DevicePowerService.ShutdownAsync(toolDir, "TEST-UDID", ct);
            Assert.False(shutdown.Ok);
            Assert.False(string.IsNullOrWhiteSpace(shutdown.Message));

            var sleep = await DevicePowerService.SleepAsync(toolDir, "TEST-UDID", ct);
            Assert.False(sleep.Ok);
            Assert.False(string.IsNullOrWhiteSpace(sleep.Message));
        }
    }

    [Fact]
    public async Task DevicePowerService_Rename_ValidatesNameAndMissingToolDirectory()
    {
        var ct = TestContext.Current.CancellationToken;
        var missingDir = Path.Combine(Path.GetTempPath(), "idg-missing-rename-" + Guid.NewGuid().ToString("N"));

        foreach (var udid in new[] { "", "  " })
        {
            var result = await DevicePowerService.RenameAsync(missingDir, udid, "NewName", ct);
            Assert.False(result.Ok);
            Assert.False(string.IsNullOrWhiteSpace(result.Message));
        }

        foreach (var badName in new[] { "", "   ", new string('a', 129), "Bad\tName", "Bad\nName", "Bad\u0001Name" })
        {
            var result = await DevicePowerService.RenameAsync(missingDir, "TEST-UDID", badName, ct);
            Assert.False(result.Ok);
            Assert.False(string.IsNullOrWhiteSpace(result.Message));
        }

        // 恰好 128 个字符通过名称校验，仅在缺失 idevicename.exe 时失败。
        var atLimit = await DevicePowerService.RenameAsync(missingDir, "TEST-UDID", new string('b', 128), ct);
        Assert.False(atLimit.Ok);
        Assert.Contains("idevicename.exe", atLimit.Message);

        foreach (var toolDir in new[] { "", "   ", missingDir })
        {
            var result = await DevicePowerService.RenameAsync(toolDir, "TEST-UDID", "NewName", ct);
            Assert.False(result.Ok);
            Assert.False(string.IsNullOrWhiteSpace(result.Message));
        }
    }

    [Fact]
    public void CyFilterCondition_MatchCompatibility_RangeIntersectionAndSingleSidedBounds()
    {
        var overlap = new CyFilterCondition { Column = CyFilterColumn.Compatibility, Min = "6.0", Max = "9.0" };
        Assert.True(MatchCompatibility(overlap, Firmware("4.0", "7.0")));

        var disjoint = new CyFilterCondition { Column = CyFilterColumn.Compatibility, Min = "6.0", Max = "7.0" };
        Assert.False(MatchCompatibility(disjoint, Firmware("4.0", "5.0")));

        var minOnly = new CyFilterCondition { Column = CyFilterColumn.Compatibility, Min = "6.0" };
        Assert.True(MatchCompatibility(minOnly, Firmware("4.0", "7.0")));
        Assert.False(MatchCompatibility(
            new CyFilterCondition { Column = CyFilterColumn.Compatibility, Min = "8.0" },
            Firmware("4.0", "7.0")));

        var maxOnly = new CyFilterCondition { Column = CyFilterColumn.Compatibility, Max = "5.0" };
        Assert.True(MatchCompatibility(maxOnly, Firmware("4.0", "7.0")));
        Assert.False(MatchCompatibility(
            new CyFilterCondition { Column = CyFilterColumn.Compatibility, Max = "3.0" },
            Firmware("4.0", "7.0")));

        // 兼容区间自身只有下限或只有上限。
        Assert.True(MatchCompatibility(
            new CyFilterCondition { Column = CyFilterColumn.Compatibility, Min = "7.0" },
            Firmware("6.0", null)));
        Assert.False(MatchCompatibility(
            new CyFilterCondition { Column = CyFilterColumn.Compatibility, Max = "5.0" },
            Firmware("6.0", null)));
        Assert.True(MatchCompatibility(
            new CyFilterCondition { Column = CyFilterColumn.Compatibility, Max = "4.0" },
            Firmware(null, "5.0")));
        Assert.False(MatchCompatibility(
            new CyFilterCondition { Column = CyFilterColumn.Compatibility, Min = "6.0" },
            Firmware(null, "5.0")));
    }

    [Fact]
    public void CyFilterCondition_MatchCompatibility_UndeclaredCompatAndInvalidRangeText()
    {
        var undeclared = Firmware();
        Assert.Equal(string.Empty, undeclared.Format());

        // 未声明兼容性（无约束）：无筛选约束放行，有筛选约束不命中。
        Assert.True(MatchCompatibility(new CyFilterCondition { Column = CyFilterColumn.Compatibility }, undeclared));
        Assert.False(MatchCompatibility(
            new CyFilterCondition { Column = CyFilterColumn.Compatibility, Min = "4.0" },
            undeclared));
        Assert.False(MatchCompatibility(
            new CyFilterCondition { Column = CyFilterColumn.Compatibility, Max = "7.0" },
            undeclared));

        // 非法范围文本 / 下限大于上限返回 false。
        var range = Firmware("4.0", "7.0");
        Assert.False(MatchCompatibility(
            new CyFilterCondition { Column = CyFilterColumn.Compatibility, Min = "not-a-version" },
            range));
        Assert.False(MatchCompatibility(
            new CyFilterCondition { Column = CyFilterColumn.Compatibility, Max = "oops" },
            range));
        Assert.False(MatchCompatibility(
            new CyFilterCondition { Column = CyFilterColumn.Compatibility, Min = "8.0", Max = "5.0" },
            range));
    }

    [Fact]
    public void CyAdvancedFilterState_QuickCompatRange_SetGetValidateAndClear()
    {
        var state = new CyAdvancedFilterState { Enabled = false };
        Assert.Equal(("", ""), state.GetQuickCompatRange());

        Assert.True(state.TrySetQuickCompatRange(" 4.0 ", " 7.0 "));
        Assert.Equal(("4.0", "7.0"), state.GetQuickCompatRange());
        Assert.False(state.Enabled);

        // 非法输入不破坏已有区间。
        Assert.False(state.TrySetQuickCompatRange("bad", "7.0"));
        Assert.False(state.TrySetQuickCompatRange("4.0", "bad"));
        Assert.False(state.TrySetQuickCompatRange("8.0", "5.0"));
        Assert.Equal(("4.0", "7.0"), state.GetQuickCompatRange());

        Assert.True(state.TrySetQuickCompatRange("", ""));
        Assert.Equal(("", ""), state.GetQuickCompatRange());
        Assert.True(state.TrySetQuickCompatRange(null, null));
        Assert.Equal(("", ""), state.GetQuickCompatRange());
        Assert.False(state.Enabled);
    }

    [Fact]
    public void CyAdvancedFilterState_QuickEdits_DoNotFlipMasterSwitch_WhenDisabled()
    {
        var state = new CyAdvancedFilterState { Enabled = false };

        Assert.True(state.ToggleQuickSelected(CyFilterColumn.Repo, "saurik", true));
        Assert.False(state.Enabled);
        Assert.Contains("saurik", state.GetQuickSelected(CyFilterColumn.Repo));

        Assert.True(state.TrySetQuickSizeRange(CyFilterColumn.SizeMb, "5", "20"));
        Assert.False(state.Enabled);
        Assert.Equal(("5", "20", false), state.GetQuickSizeRange(CyFilterColumn.SizeMb));

        Assert.True(state.TrySetQuickCompatRange("4.0", "7.0"));
        Assert.False(state.Enabled);
        Assert.Equal(("4.0", "7.0"), state.GetQuickCompatRange());
        Assert.True(state.HasActiveQuickFilters());

        state.ClearQuickFilters();
        Assert.False(state.Enabled);
        Assert.False(state.HasActiveQuickFilters());
        Assert.Empty(state.GetQuickSelected(CyFilterColumn.Repo));
        Assert.Equal(("", "", false), state.GetQuickSizeRange(CyFilterColumn.SizeMb));
        Assert.Equal(("", ""), state.GetQuickCompatRange());
    }

    [Fact]
    public void QuickFilterMenuHost_FinalizeMenu_WithoutShortcuts_NormalizesSeparators_AndSkipsIcons()
    {
        RunOnSta(() =>
        {
            var menu = new ContextMenu();
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "One" });
            menu.Items.Add(new Separator());
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "Two" });
            menu.Items.Add(new Separator());
            menu.Items.Add(new MenuItem { Header = "Three" });
            menu.Items.Add(new Separator());

            var applyIconsCalls = 0;
            QuickFilterMenuHost.FinalizeMenu(menu, applyIcons: _ => applyIconsCalls++, attachShortcuts: false);

            // attachShortcuts=false 不挂导航/图标回调。
            Assert.Equal(0, applyIconsCalls);
            Assert.Equal(8, menu.Items.Count);

            var separators = menu.Items.OfType<Separator>().ToArray();
            Assert.Equal(5, separators.Length);
            Assert.Equal(Visibility.Collapsed, separators[0].Visibility); // 首部
            Assert.Equal(Visibility.Collapsed, separators[1].Visibility); // 连续分隔线的前一个
            Assert.Equal(Visibility.Visible, separators[2].Visibility);   // 连续分隔线的最后一个保留
            Assert.Equal(Visibility.Visible, separators[3].Visibility);   // 正常组间分隔线
            Assert.Equal(Visibility.Collapsed, separators[4].Visibility); // 尾部
        });
    }

    [Fact]
    public void AdvancedFilters_DotConditionsRemainTrue_WhenMasterSwitchDisabled()
    {
        // IdeviceGui: ConditionCount reflects effective (Enabled) count, HasAnyActiveCondition reflects defined conditions
        var guiFilter = new AdvancedFilterState
        {
            Enabled = false,
            Groups =
            [
                new AdvancedFilterGroup
                {
                    Conditions =
                    [
                        new AdvancedFilterCondition
                        {
                            Column = AdvancedFilterColumn.Origin,
                            Enabled = true,
                            Selected = ["original"],
                        },
                    ],
                },
            ],
        };
        Assert.Equal(0, guiFilter.ConditionCount);
        Assert.True(guiFilter.HasAnyActiveCondition());

        // CyDownloadRefresh: IsEffectivelyActive requires Enabled, HasActiveConditions stays true
        var cyFilter = new CyAdvancedFilterState
        {
            Enabled = false,
            Groups =
            [
                new CyFilterGroup
                {
                    Conditions =
                    [
                        new CyFilterCondition
                        {
                            Column = CyFilterColumn.Repo,
                            Enabled = true,
                            Selected = ["saurik"],
                        },
                    ],
                },
            ],
        };
        Assert.False(cyFilter.IsEffectivelyActive);
        Assert.True(cyFilter.HasActiveConditions);

        // IdeviceIndex: ActiveConditionCount requires Enabled, HasAnyActiveCondition / DefinedConditionCount stay true
        var indexFilter = new IndexAdvancedFilterState
        {
            Enabled = false,
            Groups =
            [
                new IndexAdvancedFilterGroup
                {
                    Conditions =
                    [
                        new IndexAdvancedFilterCondition
                        {
                            Column = IndexFilterColumn.Category,
                            Text = "Games",
                        },
                    ],
                },
            ],
        };
        Assert.Equal(0, indexFilter.ActiveConditionCount);
        Assert.Equal(1, indexFilter.DefinedConditionCount);
        Assert.True(indexFilter.HasAnyActiveCondition);

        // Clearing removes the dot condition across all 3 models
        guiFilter.Groups.Clear();
        cyFilter.Groups.Clear();
        indexFilter.Groups.Clear();
        Assert.False(guiFilter.HasAnyActiveCondition());
        Assert.False(cyFilter.HasActiveConditions);
        Assert.False(indexFilter.HasAnyActiveCondition);
        Assert.Equal(0, indexFilter.DefinedConditionCount);
    }

    private static FirmwareRange Firmware(string? min = null, string? max = null)
    {
        DebianVersion? lo = string.IsNullOrWhiteSpace(min) ? null : DebianVersion.Parse(min);
        DebianVersion? hi = string.IsNullOrWhiteSpace(max) ? null : DebianVersion.Parse(max);
        return new FirmwareRange(lo, true, hi, true);
    }

    private static bool MatchCompatibility(CyFilterCondition condition, FirmwareRange range)
    {
        var method = typeof(CyFilterCondition).GetMethod(
            "MatchCompatibility",
            BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("CyFilterCondition.MatchCompatibility not found.");
        return (bool)method.Invoke(condition, new object?[] { range })!;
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

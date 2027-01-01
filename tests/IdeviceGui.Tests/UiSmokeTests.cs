using System.Diagnostics;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using Xunit;
using IdeviceShared;

namespace IdeviceGui.Tests;

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class UiSmokeTests
{
    private const double SmokeWidth = 1280;
    private const double SmokeHeight = 760;

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en")]
    public void MainWindow_Constructs_Measures_And_Closes_WithoutBindingErrors(string cultureName)
    {
        using var ws = new TestWorkspace("ui-smoke-main");
        RunWithDataDirectory(ws.Root, () => RunOnStaAsync(async ct =>
        {
            using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo(cultureName));
            using var bindingGuard = new DataBindingErrorScope();

            var cli = new FakeCliRunner();
            var afc = new FakeAfcHelper();
            var window = new MainWindow(cli, afc, scanRootOverride: ws.Root);
            var vm = Assert.IsType<MainViewModel>(window.DataContext);

            try
            {
                AddSampleDevices(vm, cli, afc);
                await MeasureAndLayoutAsync(window);

                var settingsBtn = Assert.IsType<Button>(window.FindName("SettingsButton"));
                var addRootBtn = Assert.IsType<Button>(window.FindName("AddRootButton"));
                var incrementalScanBtn = Assert.IsType<Button>(window.FindName("IncrementalScanButton"));
                var libraryModeBtn = Assert.IsType<Button>(window.FindName("LibraryModeButton"));
                var deviceAppsModeBtn = Assert.IsType<Button>(window.FindName("DeviceAppsModeButton"));
                var stopAndSaveBtn = Assert.IsType<Button>(window.FindName("StopAndSaveScanButton"));
                var deviceTabs = Assert.IsType<IdeviceShared.DeviceTabStrip>(window.FindName("DeviceTabs"));

                Assert.Null(window.FindName("LogToggleButton"));
                Assert.Null(window.FindName("InstallToButton"));
                Assert.Null(window.FindName("ManageGroupsButton"));
                Assert.Null(window.FindName("RescanAllButton"));
                Assert.Null(addRootBtn.Content);
                Assert.Equal(Strings.Main_Toolbar_AddRoot, System.Windows.Automation.AutomationProperties.GetName(addRootBtn));
                Assert.Equal(Strings.Main_Toolbar_Settings, settingsBtn.Content);
                Assert.Equal(Strings.Main_Library_IncrementalScan, incrementalScanBtn.Content);
                Assert.Equal(Strings.Main_Library_ModeTitle, libraryModeBtn.Content);
                Assert.Equal(Strings.Main_DeviceApps_ModeTitle, deviceAppsModeBtn.Content);
                Assert.Equal(Strings.Main_Scan_StopAndSave, stopAndSaveBtn.Content);
                Assert.Equal(2, deviceTabs.TabControl.Items.Count);
            }
            finally
            {
                await CloseMainWindowCleanlyAsync(window, vm, ct);
            }

            bindingGuard.AssertNoErrors($"MainWindow ({cultureName})");
        }));
    }

    [Fact]
    public void ContextMenu_SubmenuPopup_HasPositiveSymmetricGap_RightAndFlippedLeft()
    {
        RunOnStaAsync(async _ =>
        {
            var fluentCfg = new ThemeConfig(ThemeConfig.StyleFluent, ThemeConfig.ColorLight, false, false);
            var prevTheme = AppTheme.SetActiveConfigForTesting(fluentCfg);
            var win = new Window
            {
                Width = 360,
                Height = 220,
                Left = 200,
                Top = 200,
                ShowActivated = false,
                ShowInTaskbar = false,
            };
            var anchor = new Button { Content = "Open", Width = 80, Height = 28 };
            win.Content = anchor;

            var menu = new ContextMenu
            {
                PlacementTarget = anchor,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
            };
            var parent = new MenuItem { Header = "Size" };
            parent.Items.Add(new MenuItem { Header = "Any" });
            parent.Items.Add(new MenuItem { Header = "< 50 MB" });
            menu.Items.Add(parent);

            try
            {
                AppTheme.EnsureForWindow(win, fluentCfg);
                win.Show();
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                menu.IsOpen = true;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                parent.IsSubmenuOpen = true;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                var menuBorder = Assert.IsAssignableFrom<FrameworkElement>(menu.Template.FindName("MenuBorder", menu));
                var popup = Assert.IsAssignableFrom<System.Windows.Controls.Primitives.Popup>(parent.Template.FindName("PART_Popup", parent));
                var popupChild = Assert.IsAssignableFrom<Border>(popup.Child);
                var subContainer = Assert.IsAssignableFrom<FrameworkElement>(popupChild.Child);

                var parentRight = menuBorder.PointToScreen(new Point(menuBorder.ActualWidth, 0)).X;
                var subLeft = subContainer.PointToScreen(new Point(0, 0)).X;
                var rightGapPx = subLeft - parentRight;
                Assert.InRange(rightGapPx, -0.5, 2.5);

                // Flip near the screen right edge and verify left-side symmetry.
                parent.IsSubmenuOpen = false;
                menu.IsOpen = false;
                win.Left = Math.Max(0, SystemParameters.WorkArea.Right - 140);
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                menu.IsOpen = true;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                parent.IsSubmenuOpen = true;
                await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

                var parentLeft = menuBorder.PointToScreen(new Point(0, 0)).X;
                var subRight = subContainer.PointToScreen(new Point(subContainer.ActualWidth, 0)).X;
                var leftGapPx = parentLeft - subRight;
                Assert.InRange(leftGapPx, -0.5, 2.5);
                Assert.True(Math.Abs(rightGapPx - leftGapPx) <= 2.5, $"Right gap ({rightGapPx:F1}px) and left gap ({leftGapPx:F1}px) should be symmetric.");
            }
            finally
            {
                parent.IsSubmenuOpen = false;
                menu.IsOpen = false;
                win.Close();
                AppTheme.SetActiveConfigForTesting(prevTheme);
            }
        });
    }

    [Fact]
    public void FilterMenu_RequiredItems_DoNotShowDot_And_AltShortcuts_Work()
    {
        using var ws = new TestWorkspace("ui-smoke-filter-dots-alt");
        RunWithDataDirectory(ws.Root, () => RunOnStaAsync(async ct =>
        {
            using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
            var cli = new FakeCliRunner();
            var afc = new FakeAfcHelper();
            var window = new MainWindow(cli, afc, scanRootOverride: ws.Root);
            var vm = Assert.IsType<MainViewModel>(window.DataContext);

            try
            {
                AddSampleDevices(vm, cli, afc);
                await MeasureAndLayoutAsync(window);

                var filterBtn = Assert.IsType<Button>(window.FindName("AdvancedFilterButton"));
                var buildMenu = typeof(MainWindow).GetMethod("BuildQuickFilterMenu", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                var handleAlt = typeof(MainWindow).GetMethod("HandleTopBarAltShortcut", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

                vm.CompatFilterMode = CompatFilterMode.Installable;
                vm.LibraryBundleDisplayMode = LibraryBundleDisplayMode.Collapsed;
                await Dispatcher.Yield(DispatcherPriority.Loaded);

                Assert.DoesNotContain("●", filterBtn.Content?.ToString() ?? string.Empty);

                var menu = Assert.IsType<ContextMenu>(buildMenu.Invoke(window, null));
                var compatHeader = ((MenuItem)menu.Items[0]).Header?.ToString() ?? string.Empty;
                var bundleHeader = ((MenuItem)menu.Items[1]).Header?.ToString() ?? string.Empty;
                Assert.DoesNotContain("●", compatHeader);
                Assert.DoesNotContain("●", bundleHeader);

                var nextFilter = vm.CaptureAdvancedFilter();
                nextFilter.Enabled = true;
                Assert.True(nextFilter.ToggleQuickSelected(AdvancedFilterColumn.Origin, "Apple", true));
                vm.ApplyAdvancedFilter(nextFilter);
                await Dispatcher.Yield(DispatcherPriority.Loaded);
                Assert.Contains("●", filterBtn.Content?.ToString() ?? string.Empty);

                Assert.Equal(true, handleAlt.Invoke(window, [System.Windows.Input.Key.D2]));
                Assert.True(vm.IsDeviceAppsMode);
                var libraryGrid = Assert.IsType<DataGrid>(window.FindName("LibraryGrid"));
                var deviceAppsGrid = Assert.IsType<DataGrid>(window.FindName("DeviceAppsGrid"));
                var deviceEmptyBorder = Assert.IsType<Border>(window.FindName("DeviceAppsEmptyHintBorder"));
                Assert.Same(window.FindResource("Theme_GroupedRowHeaderStyle"), libraryGrid.RowHeaderStyle);
                Assert.Same(window.FindResource("Theme_BlankRowHeaderStyle"), deviceAppsGrid.RowHeaderStyle);
                Assert.Equal(7.0, deviceAppsGrid.RowHeaderWidth);
                Assert.Equal(9, deviceAppsGrid.Columns.Count);
                Assert.Equal(Visibility.Visible, deviceEmptyBorder.Visibility);
                Assert.Equal(Strings.Main_DeviceApps_EmptyReading, vm.DeviceAppsEmptyHintText);
                Assert.Equal("读取中…", vm.DeviceAppsEmptyHintText);
                Assert.Equal(true, handleAlt.Invoke(window, [System.Windows.Input.Key.D1]));
                Assert.False(vm.IsDeviceAppsMode);
                Assert.Equal(true, handleAlt.Invoke(window, [System.Windows.Input.Key.E]));

                var keyTipLayer = Assert.IsType<Canvas>(window.FindName("AltKeyTipLayer"));
                Assert.Equal(Visibility.Collapsed, keyTipLayer.Visibility);
                // Drive PreviewKeyDown Alt-handling directly (not just ShowAltKeyTips reflection).
                Assert.False(window.ProcessPreviewKeyDownForAlt(System.Windows.Input.Key.System, System.Windows.Input.Key.LeftAlt, System.Windows.Input.ModifierKeys.Alt, isRepeat: false));
                Assert.Equal(Visibility.Visible, keyTipLayer.Visibility);
                var expectedBadges = new[]
                {
                    ("A", "AddRootButton", "AddRootButton"),
                    ("R", "IncrementalScanButton", "IncrementalScanButton"),
                    ("I", "OpenIndexButton", "OpenIndexButton"),
                    ("C", "OpenCyDownloadButton", "OpenCyDownloadButton"),
                    ("H", "OpenShshCheckerButton", "OpenShshCheckerButton"),
                    ("W", "OpenIdeviceWebButton", "OpenIdeviceWebButton"),
                    ("S", "SettingsButton", "SettingsButton"),
                    ("M", "MoreDeviceButton", "MoreDeviceButton"),
                    ("1", "LibraryModeButton", "LibraryModeButton"),
                    ("2", "DeviceAppsModeButton", "DeviceAppsModeButton"),
                    ("3", "BackupsModeButton", "BackupsModeButton"),
                    ("G", "GroupFilterCombo", "GroupFilterCombo"),
                    ("F", "AdvancedFilterButton", "AdvancedFilterButton"),
                    ("E", "LibrarySearchBorder", "SearchBox"),
                };
                // 徽章按需缓存并复用，只统计 Visibility.Visible 的徽章（隐藏控件的缓存徽章为 Collapsed）。
                var badgeTexts = keyTipLayer.Children
                    .OfType<Border>()
                    .Where(b => b.Visibility == Visibility.Visible)
                    .Select(b => (b.Child as TextBlock)?.Text ?? "")
                    .ToHashSet(StringComparer.Ordinal);
                foreach (var (letter, targetName, enableName) in expectedBadges)
                {
                    var targetEl = Assert.IsAssignableFrom<FrameworkElement>(window.FindName(targetName));
                    var enableEl = Assert.IsAssignableFrom<FrameworkElement>(window.FindName(enableName));
                    var visInTree = true;
                    for (DependencyObject? cur = targetEl; cur is not null; cur = System.Windows.Media.VisualTreeHelper.GetParent(cur))
                    {
                        if (cur is UIElement ui && ui.Visibility != Visibility.Visible) { visInTree = false; break; }
                    }
                    var shouldShow = enableEl.IsEnabled && targetEl.ActualWidth > 0 && targetEl.ActualHeight > 0 && visInTree;
                    if (shouldShow) Assert.Contains(letter, badgeTexts);
                    else Assert.DoesNotContain(letter, badgeTexts);
                }
                // "D" KeyTip targets DeviceTabs.RefreshButton after DeviceTabStrip extraction
                var refreshEl = window.DeviceTabs.RefreshButton;
                var refreshVis = true;
                for (DependencyObject? cur = refreshEl; cur is not null; cur = System.Windows.Media.VisualTreeHelper.GetParent(cur))
                {
                    if (cur is UIElement ui && ui.Visibility != Visibility.Visible) { refreshVis = false; break; }
                }
                if (refreshEl.IsEnabled && refreshEl.ActualWidth > 0 && refreshEl.ActualHeight > 0 && refreshVis)
                    Assert.Contains("D", badgeTexts);
                else
                    Assert.DoesNotContain("D", badgeTexts);
                // Key repeat must not crash or hide; non-Alt key dismisses badges.
                Assert.False(window.ProcessPreviewKeyDownForAlt(System.Windows.Input.Key.System, System.Windows.Input.Key.LeftAlt, System.Windows.Input.ModifierKeys.Alt, isRepeat: true));
                Assert.Equal(Visibility.Visible, keyTipLayer.Visibility);
                Assert.False(window.ProcessPreviewKeyDownForAlt(System.Windows.Input.Key.A, System.Windows.Input.Key.None, System.Windows.Input.ModifierKeys.None, isRepeat: false));
                Assert.Equal(Visibility.Collapsed, keyTipLayer.Visibility);
                // 隐藏不再清空子元素：徽章缓存复用，但整层隐藏后不存在有效可见的徽章。
                Assert.NotEmpty(keyTipLayer.Children.OfType<Border>());
                Assert.All(keyTipLayer.Children.OfType<Border>(), b => Assert.False(b.IsVisible));

                // Hidden button must not receive a KeyTip badge.
                var shshBtn = Assert.IsType<Button>(window.FindName("OpenShshCheckerButton"));
                var origVis = shshBtn.Visibility;
                shshBtn.Visibility = Visibility.Collapsed;
                await Dispatcher.Yield(DispatcherPriority.Loaded);
                Assert.False(window.ProcessPreviewKeyDownForAlt(System.Windows.Input.Key.System, System.Windows.Input.Key.LeftAlt, System.Windows.Input.ModifierKeys.Alt, isRepeat: false));
                var badgesWithHidden = keyTipLayer.Children
                    .OfType<Border>()
                    .Where(b => b.Visibility == Visibility.Visible)
                    .Select(b => (b.Child as TextBlock)?.Text ?? "")
                    .ToHashSet(StringComparer.Ordinal);
                Assert.DoesNotContain("H", badgesWithHidden);
                Assert.Contains(keyTipLayer.Children.OfType<Border>(),
                    b => b.Visibility == Visibility.Collapsed && (b.Child as TextBlock)?.Text == "H");
                shshBtn.Visibility = origVis;

                // Pressing Alt+1 hides badges and handles the shortcut via ProcessPreviewKeyDownForAlt.
                Assert.True(window.ProcessPreviewKeyDownForAlt(System.Windows.Input.Key.System, System.Windows.Input.Key.D1, System.Windows.Input.ModifierKeys.Alt, isRepeat: false));
                Assert.Equal(Visibility.Collapsed, keyTipLayer.Visibility);
                Assert.NotEmpty(keyTipLayer.Children.OfType<Border>());
                Assert.All(keyTipLayer.Children.OfType<Border>(), b => Assert.False(b.IsVisible));

                // Quick device family submenu: mode items disabled when no family selected; presets toggle off.
                var freshMenu = Assert.IsType<ContextMenu>(buildMenu.Invoke(window, null));
                var famMenu = freshMenu.Items
                    .OfType<MenuItem>()
                    .Single(m => (m.Header?.ToString() ?? "").StartsWith(Strings.Main_Column_DeviceFamily, StringComparison.Ordinal));
                var presetPhone = (MenuItem)famMenu.Items[0];
                var modeContains = (MenuItem)famMenu.Items[4];
                var modeExact = (MenuItem)famMenu.Items[5];
                Assert.False(modeContains.IsEnabled);
                Assert.False(modeExact.IsEnabled);
                presetPhone.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.True(presetPhone.IsChecked);
                Assert.True(modeContains.IsEnabled);
                Assert.True(modeExact.IsEnabled);
                presetPhone.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                Assert.False(presetPhone.IsChecked);
                Assert.False(modeContains.IsEnabled);
                Assert.False(modeExact.IsEnabled);
            }
            finally
            {
                await CloseMainWindowCleanlyAsync(window, vm, ct);
            }
        }));
    }

    [Fact]
    public void AdvancedFilterWindow_CollectState_PreservesAndResetsHiddenSemantics()
    {
        RunOnStaAsync(async _ =>
        {
            var initial = new AdvancedFilterState
            {
                Enabled = true,
                Groups =
                {
                    new AdvancedFilterGroup
                    {
                        Conditions =
                        {
                            new AdvancedFilterCondition
                            {
                                Column = AdvancedFilterColumn.AppSizeMb,
                                Enabled = true,
                                Min = "50",
                                Max = "200",
                                MaxExclusive = true,
                            },
                            new AdvancedFilterCondition
                            {
                                Column = AdvancedFilterColumn.DeviceFamily,
                                Enabled = true,
                                PhoneSide = "4\"",
                                FamilyMatchMode = DeviceFamilyMatchMode.Contains,
                            },
                        },
                    },
                },
            };

            var win = new AdvancedFilterWindow(initial, _ => { }, null!);
            try
            {
                // 1) Unchanged UI values preserve MaxExclusive and FamilyMatchMode through ConditionUi.Collect().
                var unchanged = win.CollectState();
                Assert.Single(unchanged.Groups);
                var sizeUnchanged = unchanged.Groups[0].Conditions[0];
                var famUnchanged = unchanged.Groups[0].Conditions[1];
                Assert.True(sizeUnchanged.MaxExclusive);
                Assert.Equal(DeviceFamilyMatchMode.Contains, famUnchanged.FamilyMatchMode);

                // 2) Modifying Max in the TextBox resets MaxExclusive to inclusive false.
                var sizeUi = win.GroupsForTest[0].Rows[0];
                Assert.NotNull(sizeUi.MaxBoxForTest);
                sizeUi.MaxBoxForTest!.Text = "250";
                var modifiedMax = win.CollectState();
                Assert.False(modifiedMax.Groups[0].Conditions[0].MaxExclusive);
                Assert.Equal("250", modifiedMax.Groups[0].Conditions[0].Max);

                // 3) Switching column resets hidden semantics.
                var famUi = win.GroupsForTest[0].Rows[1];
                famUi.ColumnBoxForTest.SelectedIndex = 0; // Name column
                var switched = win.CollectState();
                Assert.All(switched.Groups[0].Conditions, c => Assert.NotEqual(DeviceFamilyMatchMode.Contains, c.FamilyMatchMode));

                await Task.CompletedTask;
            }
            finally
            {
                win.Close();
            }
        });
    }

    [Fact]
    public void SettingsWindow_AllowOutsideWrite_ConfirmAllowDenyAndDialogContract()
    {
        using var ws = new TestWorkspace("ui-smoke-outside-write");
        RunWithDataDirectory(ws.Root, () => RunOnStaAsync(async ct =>
        {
            var mainWindow = new MainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root);
            var vm = Assert.IsType<MainViewModel>(mainWindow.DataContext);
            await MeasureAndLayoutAsync(mainWindow);
            var initial = vm.CaptureSettings();
            initial.AllowOutsideProgramDirWrite = false;
            vm.ApplySettings(initial, persist: false);

            var win = new SettingsWindow(vm, mainWindow);
            try
            {
                await MeasureAndLayoutAsync(win);
                // Verify real declaration dialog contract: no checkbox, Cancel is default & cancel.
                var (confirmDialog, cancelBtn, enableBtn) = win.BuildConfirmAllowOutsideWriteDialog();
                Assert.True(cancelBtn.IsCancel);
                Assert.True(cancelBtn.IsDefault);
                Assert.False(enableBtn.IsDefault);
                Assert.DoesNotContain(FindLogicalDescendants<CheckBox>(confirmDialog), _ => true);
                confirmDialog.Close();

                var check = Assert.IsType<CheckBox>(win.FindName("AllowOutsideWriteCheck"));
                var calls = 0;

                // Deny path: checkbox reverts to false and setting remains false.
                win.ConfirmAllowOutsideWriteForTest = () => { calls++; return false; };
                check.IsChecked = true;
                check.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Equal(1, calls);
                Assert.False(check.IsChecked);
                Assert.False(vm.CaptureSettings().AllowOutsideProgramDirWrite);

                // Allow path: checkbox stays true, but closing without Apply leaves vm unchanged.
                win.ConfirmAllowOutsideWriteForTest = () => { calls++; return true; };
                check.IsChecked = true;
                check.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.Equal(2, calls);
                Assert.True(check.IsChecked);
                Assert.False(vm.CaptureSettings().AllowOutsideProgramDirWrite);

                win.Close();
                Assert.False(vm.CaptureSettings().AllowOutsideProgramDirWrite);
            }
            finally
            {
                if (win.IsLoaded) win.Close();
                await CloseMainWindowCleanlyAsync(mainWindow, vm, ct);
            }
        }));
    }

    [Fact]
    public void InstallToWindow_FiltersOnlineDevices_And_TracksAllSelected()
    {
        using var ws = new TestWorkspace("ui-smoke-install-to");
        RunWithDataDirectory(ws.Root, () => RunOnStaAsync(async ct =>
        {
            var cli = new FakeCliRunner();
            var afc = new FakeAfcHelper();
            var vm = new MainViewModel(cli, afc, scanRootOverride: ws.Root, pipeNameOverride: "");
            await vm.OpenDatabaseForTestAsync();
            AddSampleDevices(vm, cli, afc);
            Assert.True(vm.Devices.Count >= 2);
            var win = new InstallToWindow(vm);
            try
            {
                var onlineCount = vm.Devices.Count(d => d.Device.Online);
                Assert.True(onlineCount >= 1);
                Assert.Equal(onlineCount, win.Choices.Count);
                if (vm.SelectedDevice is { Device.Online: true } selected)
                {
                    Assert.Equal([selected.Device.Udid], win.SelectedUdids);
                }
                else
                {
                    Assert.Empty(win.SelectedUdids);
                }
                Assert.Equal(onlineCount == win.SelectedUdids.Count, win.AllSelected);

                win.AllSelected = false;
                Assert.Empty(win.SelectedUdids);
                Assert.False(win.AllSelected);

                win.Choices[0].IsChecked = true;
                Assert.Equal([win.Choices[0].Udid], win.SelectedUdids);

                win.AllSelected = true;
                Assert.Equal(onlineCount, win.SelectedUdids.Count);
                Assert.True(win.AllSelected);

                win.AllSelected = false;
                Assert.Empty(win.SelectedUdids);
                Assert.False(win.AllSelected);
            }
            finally
            {
                win.Close();
                await vm.ShutdownAsync();
            }
        }));
    }

    private static IEnumerable<T> FindLogicalDescendants<T>(DependencyObject root) where T : DependencyObject
    {
        foreach (var child in LogicalTreeHelper.GetChildren(root))
        {
            if (child is not DependencyObject dep) continue;
            if (dep is T match) yield return match;
            foreach (var nested in FindLogicalDescendants<T>(dep))
                yield return nested;
        }
    }

    [Fact]
    public void MainWindow_NoDeviceState_HidesDeviceControls_And_SelectsDefaultGroup()
    {
        using var ws = new TestWorkspace("ui-smoke-no-device");
        RunWithDataDirectory(ws.Root, () => RunOnStaAsync(async ct =>
        {
            using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
            using var bindingGuard = new DataBindingErrorScope();

            var cli = new FakeCliRunner { Udids = Array.Empty<string>() };
            var afc = new FakeAfcHelper();
            var window = new MainWindow(cli, afc, scanRootOverride: ws.Root);
            var vm = Assert.IsType<MainViewModel>(window.DataContext);

            try
            {
                await vm.InitializeAsync();
                await MeasureAndLayoutAsync(window);

                var groupCombo = Assert.IsType<ComboBox>(window.FindName("GroupFilterCombo"));
                var moreDeviceBtn = Assert.IsType<Button>(window.FindName("MoreDeviceButton"));
                var libraryGrid = Assert.IsType<DataGrid>(window.FindName("LibraryGrid"));
                // P3-03 懒构造：首次右键/键盘菜单或显式访问前不创建单个资料库右键菜单
                Assert.Null(libraryGrid.ContextMenu);
                Assert.Null(window.FindName("SingleInstallToMenu"));
                var singleMenu = window.SingleLibraryContextMenu;
                Assert.Same(singleMenu, window.SingleLibraryContextMenu);
                var singleInstallToMenu = Assert.IsType<MenuItem>(window.FindName("SingleInstallToMenu"));
                var singleInstallOptionsMenu = Assert.IsType<MenuItem>(window.FindName("SingleInstallOptionsMenu"));
                var multiSelectBtn = Assert.IsType<Button>(window.FindName("MultiSelectButton"));
                var selectedCountBadge = Assert.IsType<Border>(window.FindName("LibrarySelectedCountBadge"));
                var deviceAppsSelectAllBtn = Assert.IsType<Button>(window.FindName("DeviceAppsSelectAllButton"));
                var deviceAppsClearBtn = Assert.IsType<Button>(window.FindName("DeviceAppsClearSelectionButton"));
                var deviceTabs = Assert.IsType<IdeviceShared.DeviceTabStrip>(window.FindName("DeviceTabs"));
                var deviceAppsModeBtn = Assert.IsType<Button>(window.FindName("DeviceAppsModeButton"));
                var queueSuspendBtn = Assert.IsType<Button>(window.FindName("QueueSuspendButton"));
                var queueCancelBtn = Assert.IsType<Button>(window.FindName("QueueCancelButton"));
                var clearQueueBtn = Assert.IsType<Button>(window.FindName("ClearQueueButton"));
                var queueHintText = Assert.IsType<TextBlock>(window.FindName("QueueEmptyHintText"));

                var selectedGroup = Assert.IsType<MainViewModel.GroupFilterOption>(groupCombo.SelectedItem);
                Assert.Equal(vm.ActiveGroupName, selectedGroup.Name);
                Assert.Contains(vm.GroupComboOptions, o => o.IsManageAction && o.Name == Strings.Main_Menu_ManageGroups);
                Assert.Equal(Strings.Main_Toolbar_InstallTo, singleInstallToMenu.Header);
                Assert.Equal(Strings.Main_Menu_InstallOptions, singleInstallOptionsMenu.Header);
                Assert.Equal(28d, multiSelectBtn.Width);
                Assert.Null(multiSelectBtn.Content);
                Assert.Equal(Visibility.Collapsed, selectedCountBadge.Visibility);
                window.ApplyLibraryColumns(IdeviceGui.ViewModels.Library.LibraryColumns.DefaultStates);
                Assert.Equal("", libraryGrid.Columns[0].Header);
                Assert.Equal("", libraryGrid.Columns[1].Header);
                Assert.Equal(Visibility.Collapsed, deviceAppsSelectAllBtn.Visibility);
                Assert.Equal(Visibility.Collapsed, deviceAppsClearBtn.Visibility);

                Assert.False(deviceAppsModeBtn.IsEnabled);
                Assert.Equal(Visibility.Collapsed, moreDeviceBtn.Visibility);
                Assert.Equal(Visibility.Collapsed, deviceTabs.TabControl.Visibility);
                Assert.False(queueSuspendBtn.IsEnabled);
                Assert.False(queueCancelBtn.IsEnabled);
                Assert.False(clearQueueBtn.IsEnabled);
                Assert.Equal(Strings.Main_Queue_SuspendFallback, queueSuspendBtn.Content);
                Assert.Equal(Visibility.Visible, queueHintText.Visibility);
                Assert.Equal(Strings.Main_Queue_NoDeviceHint, queueHintText.Text);

                AddSampleDevices(vm, cli, afc);
                await MeasureAndLayoutAsync(window);

                Assert.True(deviceAppsModeBtn.IsEnabled);
                Assert.Equal(Visibility.Visible, moreDeviceBtn.Visibility);
                Assert.Equal(Visibility.Visible, deviceTabs.TabControl.Visibility);
                Assert.True(queueSuspendBtn.IsEnabled);
                Assert.True(clearQueueBtn.IsEnabled);
                Assert.Equal(Visibility.Visible, queueHintText.Visibility);
                Assert.Equal(Strings.Main_Queue_EmptyHint, queueHintText.Text);
            }
            finally
            {
                await CloseMainWindowCleanlyAsync(window, vm, ct);
            }

            bindingGuard.AssertNoErrors("MainWindow NoDeviceState");
        }));
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en")]
    public void SettingsWindow_AllTabs_Localize_And_Measure_WithoutBindingErrors(string cultureName)
    {
        using var ws = new TestWorkspace("ui-smoke-settings");
        RunWithDataDirectory(ws.Root, () => RunOnStaAsync(async ct =>
        {
            using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo(cultureName));
            using var bindingGuard = new DataBindingErrorScope();

            var cli = new FakeCliRunner();
            var afc = new FakeAfcHelper();
            var mainWindow = new MainWindow(cli, afc, scanRootOverride: ws.Root);
            var vm = Assert.IsType<MainViewModel>(mainWindow.DataContext);
            SettingsWindow? settingsWindow = null;

            try
            {
                settingsWindow = new SettingsWindow(vm, mainWindow);
                await MeasureAndLayoutAsync(settingsWindow);

                Assert.Equal(Strings.Settings_Title, settingsWindow.Title);
                var tabs = Assert.IsType<TabControl>(settingsWindow.FindName("Tabs"));
                Assert.Equal(11, tabs.Items.Count);

                var headers = tabs.Items.OfType<TabItem>().Select(t => t.Header as string).ToList();
                Assert.Contains(Strings.Settings_Tab_Library, headers);
                Assert.Contains(Strings.Settings_Tab_Scan, headers);
                Assert.Contains(Strings.Settings_Tab_Icons, headers);
                Assert.Contains(Strings.Settings_Tab_LogLayout, headers);
                Assert.Contains(Strings.Settings_Tab_Appearance, headers);
                Assert.Contains(Strings.Settings_Tab_Queue, headers);
                Assert.Contains(Strings.Settings_Tab_Device, headers);
                Assert.Contains(Strings.Settings_Tab_Security, headers);
                Assert.Contains(Strings.Settings_Tab_Stats, headers);
                Assert.Contains(Strings.Settings_Tab_Troubleshooting, headers);
                Assert.Contains(Strings.Settings_Tab_About, headers);

                var fullRescanBtn = Assert.IsType<Button>(settingsWindow.FindName("TroubleshootFullRescanButton"));
                Assert.Equal(Strings.Main_Library_FullRescan, fullRescanBtn.Content);

                var expectedSecurityHeader = cultureName == "zh-CN" ? "安全" : "Security";
                Assert.Equal(expectedSecurityHeader, Strings.Settings_Tab_Security);

                for (var i = 0; i < tabs.Items.Count; i++)
                {
                    tabs.SelectedIndex = i;
                    await MeasureAndLayoutAsync(settingsWindow);
                }

                var allowOutsideCheck = Assert.IsType<CheckBox>(settingsWindow.FindName("AllowOutsideWriteCheck"));
                Assert.Equal(Strings.Settings_Security_AllowOutsideWrite, allowOutsideCheck.Content);
                Assert.False(allowOutsideCheck.IsChecked);

                var skipStartupScanCheck = Assert.IsType<CheckBox>(settingsWindow.FindName("SkipStartupScanCheck"));
                Assert.Equal(Strings.Settings_Scan_SkipStartup, skipStartupScanCheck.Content);
                Assert.False(skipStartupScanCheck.IsChecked);
            }
            finally
            {
                settingsWindow?.Close();
                await CloseMainWindowCleanlyAsync(mainWindow, vm, ct);
            }

            bindingGuard.AssertNoErrors($"SettingsWindow ({cultureName})");
        }));
    }

    [Fact]
    public void SettingsWindow_OkButton_AppliesSavesAndClosesWindow()
    {
        using var ws = new TestWorkspace("ui-smoke-settings-ok");
        RunWithDataDirectory(ws.Root, () => RunOnStaAsync(async ct =>
        {
            using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
            using var bindingGuard = new DataBindingErrorScope();

            var cli = new FakeCliRunner();
            var afc = new FakeAfcHelper();
            var mainWindow = new MainWindow(cli, afc, scanRootOverride: ws.Root);
            var vm = Assert.IsType<MainViewModel>(mainWindow.DataContext);
            SettingsWindow? settingsWindow = null;

            try
            {
                await vm.InitializeAsync();
                await MeasureAndLayoutAsync(mainWindow);

                settingsWindow = new SettingsWindow(vm, mainWindow)
                {
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                };
                var closed = false;
                settingsWindow.Closed += (_, _) => closed = true;
                settingsWindow.Show();
                await MeasureAndLayoutAsync(settingsWindow);

                settingsWindow.ColorModeCombo.SelectedIndex = 2; // dark
                var okPeer = new System.Windows.Automation.Peers.ButtonAutomationPeer(settingsWindow.OkButton);
                ((System.Windows.Automation.Provider.IInvokeProvider)okPeer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)).Invoke();

                for (var i = 0; i < 600 && !closed; i++)
                    await Task.Delay(25, ct);

                Assert.True(closed, "Clicking OK in SettingsWindow must complete ApplyAllAsync and close the window without OnClosing blocking it.");
            }
            finally
            {
                if (settingsWindow is { IsVisible: true })
                    settingsWindow.Close();
                await CloseMainWindowCleanlyAsync(mainWindow, vm, ct);
            }

            bindingGuard.AssertNoErrors("SettingsWindow.OkButton");
        }));
    }

    [Fact]
    public void SettingsWindow_ApplyFeedback_And_CancelOnlyRevertsPostApplyEdits()
    {
        using var ws = new TestWorkspace("ui-smoke-settings-apply-cancel");
        RunWithDataDirectory(ws.Root, () => RunOnStaAsync(async ct =>
        {
            using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
            using var bindingGuard = new DataBindingErrorScope();

            var cli = new FakeCliRunner();
            var afc = new FakeAfcHelper();
            var mainWindow = new MainWindow(cli, afc, scanRootOverride: ws.Root);
            var vm = Assert.IsType<MainViewModel>(mainWindow.DataContext);
            SettingsWindow? settingsWindow = null;

            try
            {
                await vm.InitializeAsync();
                await MeasureAndLayoutAsync(mainWindow);

                settingsWindow = new SettingsWindow(vm, mainWindow)
                {
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                };
                settingsWindow.Show();
                await MeasureAndLayoutAsync(settingsWindow);

                // 初始无改动：应用不可点、无已应用提示、取消显示“取消”
                Assert.False(settingsWindow.ApplyButton.IsEnabled);
                Assert.Equal(Visibility.Collapsed, settingsWindow.ApplyStatusText.Visibility);
                Assert.Equal(Strings.Settings_Button_Cancel, settingsWindow.CancelButton.Content);

                // Fluent 是唯一主题：颜色模式 / 云母 / 回弹控件始终启用
                Assert.True(settingsWindow.ColorModeCombo.IsEnabled);
                Assert.True(settingsWindow.MicaBackdropCheck.IsEnabled);
                Assert.True(settingsWindow.ClickSpringCheck.IsEnabled);

                // P3-7：数值框等价写法（前导空格/前导零/非法回退）不误置 _dirty
                settingsWindow.OverlayWidthBox.Text = $" {settingsWindow.OverlayWidthBox.Text} ";
                settingsWindow.OverlayWidthBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                Assert.False(settingsWindow.ApplyButton.IsEnabled);

                settingsWindow.OverlayWidthBox.Text = "abc";
                settingsWindow.OverlayWidthBox.RaiseEvent(new RoutedEventArgs(UIElement.LostFocusEvent));
                Assert.False(settingsWindow.ApplyButton.IsEnabled);

                // 修改设置 A（行高与颜色模式）并点应用
                settingsWindow.RowHeightBox.Text = "38";
                settingsWindow.ColorModeCombo.SelectedIndex = 2; // dark
                Assert.True(settingsWindow.ApplyButton.IsEnabled);

                var applyPeer = new System.Windows.Automation.Peers.ButtonAutomationPeer(settingsWindow.ApplyButton);
                ((System.Windows.Automation.Provider.IInvokeProvider)applyPeer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)).Invoke();

                for (var i = 0; i < 600 && settingsWindow.ApplyStatusText.Visibility != Visibility.Visible; i++)
                    await Task.Delay(25, ct);

                Assert.Equal(Visibility.Visible, settingsWindow.ApplyStatusText.Visibility);
                Assert.Equal(Strings.Settings_Status_Applied, settingsWindow.ApplyStatusText.Text);
                Assert.False(settingsWindow.ApplyButton.IsEnabled);
                Assert.Equal(Strings.Settings_Button_Close, settingsWindow.CancelButton.Content);

                // 应用后再通过 QueueFieldsList 内双向绑定复选框改动列可见性（P3-1）：恢复 Apply 可用、清空提示
                var foundQueueFieldCheck = false;
                var tabControl = FindDescendant<System.Windows.Controls.TabControl>(settingsWindow);
                if (tabControl is not null)
                {
                    foreach (var tabObj in tabControl.Items)
                    {
                        if (tabObj is System.Windows.Controls.TabItem tab)
                        {
                            tabControl.SelectedItem = tab;
                            await MeasureAndLayoutAsync(settingsWindow);
                            if (FindDescendant<System.Windows.Controls.CheckBox>(settingsWindow.QueueFieldsList) is { } box)
                            {
                                box.IsChecked = !(box.IsChecked == true);
                                box.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                                Assert.True(settingsWindow.ApplyButton.IsEnabled);
                                foundQueueFieldCheck = true;
                                break;
                            }
                        }
                    }
                }
                Assert.True(foundQueueFieldCheck);

                // 应用后再改设置 B（轮询间隔）：清空已应用提示、应用恢复可用、关闭切回取消
                settingsWindow.PollSecondsBox.Text = "5";
                Assert.Equal(Visibility.Collapsed, settingsWindow.ApplyStatusText.Visibility);
                Assert.True(settingsWindow.ApplyButton.IsEnabled);
                Assert.Equal(Strings.Settings_Button_Cancel, settingsWindow.CancelButton.Content);

                // 点取消关闭：应保留已应用的设置 A，仅回滚未应用的设置 B
                var cancelPeer = new System.Windows.Automation.Peers.ButtonAutomationPeer(settingsWindow.CancelButton);
                ((System.Windows.Automation.Provider.IInvokeProvider)cancelPeer.GetPattern(System.Windows.Automation.Peers.PatternInterface.Invoke)).Invoke();
                for (var i = 0; i < 200 && settingsWindow.IsVisible; i++)
                    await Task.Delay(25, ct);

                Assert.False(settingsWindow.IsVisible);
                Assert.Equal(38, vm.LibraryRowHeight);
                Assert.Equal(ThemeConfig.StyleFluent, vm.CaptureSettings().Theme.Style);
                Assert.Equal(ThemeConfig.ColorDark, vm.CaptureSettings().Theme.ColorMode);
                Assert.Equal(2, vm.DevicePollSeconds);
            }
            finally
            {
                if (settingsWindow is { IsVisible: true })
                    settingsWindow.Close();
                await CloseMainWindowCleanlyAsync(mainWindow, vm, ct);
            }

            bindingGuard.AssertNoErrors("SettingsWindow.ApplyCancel");
        }));
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en")]
    public void AdvancedFilterWindow_Constructs_Measures_And_Closes_WithoutBindingErrors(string cultureName)
    {
        using var ws = new TestWorkspace("ui-smoke-filter");
        RunWithDataDirectory(ws.Root, () => RunOnStaAsync(async ct =>
        {
            using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo(cultureName));
            using var bindingGuard = new DataBindingErrorScope();

            var filterWindow = default(AdvancedFilterWindow);

            try
            {
                var sampleState = new AdvancedFilterState
                {
                    Enabled = true,
                    Groups =
                    {
                        new AdvancedFilterGroup
                        {
                            Join = FilterJoin.And,
                            Conditions =
                            {
                                new AdvancedFilterCondition { Column = AdvancedFilterColumn.Name, TextMode = TextFilterMode.Contains, Text = "App" },
                                new AdvancedFilterCondition { Column = AdvancedFilterColumn.Version, Min = "1.0", Max = "2.0" },
                                new AdvancedFilterCondition { Column = AdvancedFilterColumn.AppSizeMb, Min = "1", Max = "100" },
                                new AdvancedFilterCondition { Column = AdvancedFilterColumn.DeviceFamily, PhoneSide = "4\"", PadSide = "iPad" },
                                new AdvancedFilterCondition { Column = AdvancedFilterColumn.Arch, Selected = { "v7" } },
                                new AdvancedFilterCondition { Column = AdvancedFilterColumn.State, Selected = { "正常" } },
                                new AdvancedFilterCondition { Column = AdvancedFilterColumn.Origin, Selected = { "已解密" } },
                                new AdvancedFilterCondition { Column = AdvancedFilterColumn.Compatibility, Compatibility = CompatFilterMode.Installable },
                            },
                        },
                    },
                };

                // WPF rejects setting Window.Owner to an unshown Window; pass null when owner is off-screen.
                filterWindow = new AdvancedFilterWindow(sampleState, _ => { }, null!);
                await MeasureAndLayoutAsync(filterWindow);

                Assert.Equal(Strings.Filter_Title, filterWindow.Title);
                var groupsPanel = Assert.IsType<StackPanel>(filterWindow.FindName("GroupsPanel"));
                Assert.Single(groupsPanel.Children);
            }
            finally
            {
                filterWindow?.Close();
            }

            bindingGuard.AssertNoErrors($"AdvancedFilterWindow ({cultureName})");
            await Task.CompletedTask;
        }));
    }

    [Theory]
    [InlineData("zh-CN")]
    [InlineData("en")]
    public void InstallToWindow_WithSampleDevices_Binds_And_Closes_WithoutBindingErrors(string cultureName)
    {
        using var ws = new TestWorkspace("ui-smoke-install-to");
        RunWithDataDirectory(ws.Root, () => RunOnStaAsync(async ct =>
        {
            using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo(cultureName));
            using var bindingGuard = new DataBindingErrorScope();

            var cli = new FakeCliRunner();
            var afc = new FakeAfcHelper();
            var vm = new MainViewModel(cli, afc, scanRootOverride: ws.Root, uiTimer: new DispatcherUiTimer(), pipeNameOverride: "");
            AddSampleDevices(vm, cli, afc);

            InstallToWindow? installToWindow = null;
            var closedFired = false;

            try
            {
                installToWindow = new InstallToWindow(vm);
                installToWindow.Closed += (_, _) => closedFired = true;
                await MeasureAndLayoutAsync(installToWindow);

                Assert.Equal(Strings.InstallTo_Title, installToWindow.Title);
                var choice = Assert.Single(installToWindow.Choices);
                Assert.Equal("online-udid-01", choice.Udid);
                Assert.True(installToWindow.AllSelected);

                installToWindow.AllSelected = false;
                await MeasureAndLayoutAsync(installToWindow);
                Assert.False(installToWindow.AllSelected);
                Assert.Empty(installToWindow.SelectedUdids);

                installToWindow.AllSelected = true;
                await MeasureAndLayoutAsync(installToWindow);
                Assert.True(installToWindow.AllSelected);
                Assert.Equal(new[] { "online-udid-01" }, installToWindow.SelectedUdids);
            }
            finally
            {
                installToWindow?.Close();
                await vm.ShutdownAsync();
            }

            Assert.True(closedFired);
            bindingGuard.AssertNoErrors($"InstallToWindow ({cultureName})");
        }));
    }

    private static void AddSampleDevices(MainViewModel vm, ICliRunner cli, IAfcHelper afc)
    {
        var queue = new QueueService(
            cli,
            afc,
            new ReadbackService(cli),
            new Progress<QueueEvent>(_ => { }),
            new Progress<LogLine>(_ => { }));

        var online = new DeviceInfo
        {
            Udid = "online-udid-01",
            Name = "iPhone 5",
            Product = "iPhone5,2",
            Version = "8.1.2",
            Online = true,
        };
        var offline = new DeviceInfo
        {
            Udid = "offline-udid-02",
            Name = "iPad 2",
            Product = "iPad2,1",
            Version = "6.1.3",
            Online = false,
        };

        var onlineQueue = new DeviceQueueViewModel(queue, online);
        var offlineQueue = new DeviceQueueViewModel(queue, offline);
        vm.Devices.Add(onlineQueue);
        vm.Devices.Add(offlineQueue);
        vm.SelectedDevice = onlineQueue;
    }

    private static async Task MeasureAndLayoutAsync(Window window)
    {
        window.ApplyTemplate();
        window.Measure(new Size(SmokeWidth, SmokeHeight));
        window.Arrange(new Rect(0, 0, SmokeWidth, SmokeHeight));
        window.UpdateLayout();

        if (window.Content is UIElement content)
        {
            content.Measure(new Size(SmokeWidth, SmokeHeight));
            content.Arrange(new Rect(0, 0, SmokeWidth, SmokeHeight));
            content.UpdateLayout();
        }

        await Dispatcher.Yield(DispatcherPriority.Loaded);
    }

    private static async Task CloseMainWindowCleanlyAsync(MainWindow window, MainViewModel vm, CancellationToken ct)
    {
        window.Close();

        for (var i = 0; i < 500; i++)
        {
            if (vm.AllLogLines.Any(line => string.Equals(line.Text, "程序退出", StringComparison.Ordinal)))
                break;

            await Task.Delay(20, ct);
        }

        await vm.ShutdownAsync();
    }

    private static void RunWithDataDirectory(string dataDir, Action action)
    {
        var previousDataDir = Environment.GetEnvironmentVariable(AppPaths.DataDirectoryEnvVar);
        Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, dataDir);
        try
        {
            action();
        }
        finally
        {
            Environment.SetEnvironmentVariable(AppPaths.DataDirectoryEnvVar, previousDataDir);
        }
    }

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        var count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null)
                return nested;
        }
        return null;
    }

    [Fact]
    public void ControlWarmup_FrameSession_SplitsExecutionAndPreservesIdempotentCompletion()
    {
        RunOnStaAsync(_ =>
        {
            ControlWarmup.ResetForTesting();
            try
            {
                var host = new Grid();
                var session = ControlWarmup.BeginFrameWarmup(host, ControlWarmup.FrameWarmupRows);
                Assert.NotNull(session);
                Assert.True(ControlWarmup.HasWarmedUp);
                Assert.Null(ControlWarmup.BeginFrameWarmup(host, ControlWarmup.FrameWarmupRows));

                var guard = 0;
                while (!session!.Step())
                {
                    guard++;
                    Assert.True(guard < 200, "frame warmup did not converge");
                }

                Assert.True(session.Completed);
                Assert.True(session.FrameCount >= 4, $"frames={session.FrameCount}");
                Assert.True(session.TotalElapsedUs >= session.MaxFrameUs);
                Assert.Equal(0L, ControlWarmup.WarmupLibraryControls(host));
            }
            finally
            {
                ControlWarmup.ResetForTesting();
            }

            return Task.CompletedTask;
        });
    }

    private static void RunOnStaAsync(Func<CancellationToken, Task> bodyAsync)
    {
        var ct = TestContext.Current.CancellationToken;
        Exception? captured = null;
        using var done = new ManualResetEventSlim(false);

        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

            try
            {
                var frame = new DispatcherFrame();
                dispatcher.BeginInvoke(new Action(() => _ = ExecuteAsync()));
                Dispatcher.PushFrame(frame);

                async Task ExecuteAsync()
                {
                    try
                    {
                        await bodyAsync(ct);
                    }
                    catch (Exception ex)
                    {
                        captured = ex;
                    }
                    finally
                    {
                        frame.Continue = false;
                    }
                }
            }
            catch (Exception ex)
            {
                captured ??= ex;
            }
            finally
            {
                try
                {
                    dispatcher.InvokeShutdown();
                }
                catch
                {
                    // Ignore dispatcher shutdown cleanup errors
                }

                done.Set();
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait(ct);

        if (captured is not null)
        {
            ExceptionDispatchInfo.Throw(captured);
        }
    }

    private sealed class DataBindingErrorScope : TraceListener, IDisposable
    {
        private readonly object _gate = new();
        private readonly SourceLevels _previousLevel;
        private readonly List<string> _errors = new();
        private readonly StringBuilder _currentLine = new();

        public DataBindingErrorScope()
        {
            PresentationTraceSources.Refresh();
            var source = PresentationTraceSources.DataBindingSource;
            _previousLevel = source.Switch.Level;
            source.Switch.Level = SourceLevels.Error;
            source.Listeners.Add(this);
        }

        public override void Write(string? message)
        {
            if (message is null) return;
            lock (_gate)
            {
                _currentLine.Append(message);
            }
        }

        public override void WriteLine(string? message)
        {
            lock (_gate)
            {
                if (message is not null) _currentLine.Append(message);
                var text = _currentLine.ToString().Trim();
                _currentLine.Clear();
                if (text.Length > 0) _errors.Add(text);
            }
        }

        public override void Fail(string? message) => WriteLine(message);

        public override void Fail(string? message, string? detailMessage)
            => WriteLine(string.IsNullOrEmpty(detailMessage) ? message : $"{message}: {detailMessage}");

        public void AssertNoErrors(string context)
        {
            string[] snapshot;
            lock (_gate)
            {
                if (_currentLine.Length > 0)
                {
                    _errors.Add(_currentLine.ToString().Trim());
                    _currentLine.Clear();
                }

                snapshot = _errors.ToArray();
            }

            Assert.True(
                snapshot.Length == 0,
                $"WPF DataBinding errors detected in {context}:{Environment.NewLine}{string.Join(Environment.NewLine, snapshot)}");
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                var source = PresentationTraceSources.DataBindingSource;
                source.Listeners.Remove(this);
                source.Switch.Level = _previousLevel;
            }

            base.Dispose(disposing);
        }
    }
}

/// <summary>
/// 这组测试会触摸 WPF Application/Dispatcher、静态 App 事件、全局主题与环境变量，
/// 禁用与其它集合并发，避免跨集合踩环境或抢占线程池引发竞态。
/// </summary>
[CollectionDefinition("WpfUiSmoke", DisableParallelization = true)]
public sealed class WpfUiSmokeCollection
{
}

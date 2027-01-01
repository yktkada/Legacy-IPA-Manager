using System.Globalization;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using IdeviceGui.Resources;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using IdeviceGui.Views;
using Xunit;
using IdeviceShared;

namespace IdeviceGui.Tests;

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class ScanAndUiPolishTests
{
    [Fact]
    public void ScanRootIncrementalPrefs_Parse_Format_And_Remove_RoundTrip()
    {
        var skipped = ScanRootIncrementalPrefs.Parse("""["D:\\Games\\","E:\\Archive"]""");
        Assert.Equal(2, skipped.Count);
        Assert.True(ScanRootIncrementalPrefs.Contains(skipped, @"d:\games"));
        Assert.True(ScanRootIncrementalPrefs.Contains(skipped, @"E:\Archive\"));
        Assert.False(ScanRootIncrementalPrefs.Contains(skipped, @"C:\Other"));

        var roundTrip = ScanRootIncrementalPrefs.Parse(ScanRootIncrementalPrefs.Format(skipped));
        Assert.Equal(2, roundTrip.Count);
        Assert.True(ScanRootIncrementalPrefs.Contains(roundTrip, @"D:\GAMES"));

        Assert.Empty(ScanRootIncrementalPrefs.Parse(null));
        Assert.Empty(ScanRootIncrementalPrefs.Parse("{not-an-array}"));
        Assert.Empty(ScanRootIncrementalPrefs.Parse("bad json"));
    }

    [Fact]
    public void SettingsDraft_RootPrefs_ResetAll_And_LegacyFallback()
    {
        var draft = new SettingsDraft();
        draft.StartupSkippedRoots.Add(@"d:\startup");
        draft.ChangesSkippedRoots.Add(@"d:\changes");
        draft.HiddenLibraryRoots.Add(@"d:\hidden");
        draft.PollSeconds = 7;

        var clone = draft.Clone();
        Assert.Contains(@"d:\startup", clone.StartupSkippedRoots, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(@"d:\changes", clone.ChangesSkippedRoots, StringComparer.OrdinalIgnoreCase);
        Assert.Contains(@"d:\hidden", clone.HiddenLibraryRoots, StringComparer.OrdinalIgnoreCase);

        draft.ResetAll();
        Assert.Empty(draft.StartupSkippedRoots);
        Assert.Empty(draft.ChangesSkippedRoots);
        Assert.Empty(draft.HiddenLibraryRoots);
        Assert.Equal(2, draft.PollSeconds);
        Assert.Single(clone.StartupSkippedRoots);
        Assert.Single(clone.ChangesSkippedRoots);
        Assert.Single(clone.HiddenLibraryRoots);

        using var ws = new TestWorkspace("root-prefs-fallback");
        using var db = AppDatabase.Open(System.IO.Path.Combine(ws.Root, "library.db"));
        SettingsStore.SetString(db, ScanRootIncrementalPrefs.SettingsKey, ScanRootIncrementalPrefs.Format([@"D:\Legacy"]));
        Assert.True(ScanRootIncrementalPrefs.Contains(ScanRootIncrementalPrefs.LoadStartupSkipped(db), @"d:\legacy"));
        Assert.True(ScanRootIncrementalPrefs.Contains(ScanRootIncrementalPrefs.LoadChangesSkipped(db), @"d:\legacy"));

        SettingsStore.SetString(db, ScanRootIncrementalPrefs.StartupSkippedSettingsKey, ScanRootIncrementalPrefs.Format([@"D:\OnlyStartup"]));
        SettingsStore.SetString(db, ScanRootIncrementalPrefs.HiddenLibrarySettingsKey, ScanRootIncrementalPrefs.Format([@"D:\OnlyStartup"]));
        Assert.True(ScanRootIncrementalPrefs.Contains(ScanRootIncrementalPrefs.LoadStartupSkipped(db), @"d:\onlystartup"));
        Assert.False(ScanRootIncrementalPrefs.Contains(ScanRootIncrementalPrefs.LoadStartupSkipped(db), @"d:\legacy"));
        Assert.True(ScanRootIncrementalPrefs.Contains(ScanRootIncrementalPrefs.LoadHiddenLibraryRoots(db), @"d:\onlystartup"));

        ScanRootIncrementalPrefs.Remove(db, @"d:\onlystartup");
        Assert.Empty(ScanRootIncrementalPrefs.LoadStartupSkipped(db));
        Assert.Empty(ScanRootIncrementalPrefs.LoadHiddenLibraryRoots(db));
    }

    [Fact]
    public void LibraryView_HiddenRootIds_FiltersMatchingRowsWithoutDeleting()
    {
        var view = new IdeviceGui.ViewModels.Library.LibraryView { MergeSameBundle = false };
        var r1 = new PackageRow
        {
            Id = 1,
            ScanRootId = 10,
            BundleId = "com.example.a",
            DisplayName = "Alpha",
            FileName = "alpha.ipa",
            FilePath = @"D:\R1\alpha.ipa",
            ParseState = ParseStates.Ok,
            ExistsFlag = true,
        };
        var r2 = new PackageRow
        {
            Id = 2,
            ScanRootId = 20,
            BundleId = "com.example.b",
            DisplayName = "Beta",
            FileName = "beta.ipa",
            FilePath = @"D:\R2\beta.ipa",
            ParseState = ParseStates.Ok,
            ExistsFlag = true,
        };
        view.ReplaceAll([r1, r2]);
        Assert.Equal(2, view.Build().Count);

        view.HiddenRootIds = [10];
        var filtered = view.Build();
        Assert.Single(filtered);
        Assert.Equal(2, filtered[0].Id);

        view.HiddenRootIds = null;
        Assert.Equal(2, view.Build().Count);
    }

    [Fact]
    public void IndexSettingsDraft_ResetAll_RestoresDefaults()
    {
        using var ws = new TestWorkspace("index-reset-all");
        var draft = IdeviceIndex.IndexSettingsDraft.Load(null, ws.Root);
        draft.DisplayLimit = 2500;
        draft.AllowOutsideProgramDirWrite = true;
        draft.Download = draft.Download with { Connections = 12 };

        draft.ResetAll(ws.Root);
        Assert.Equal(IdeviceIndex.IndexerSettings.DefaultDisplayLimit, draft.DisplayLimit);
        Assert.False(draft.AllowOutsideProgramDirWrite);
        Assert.Equal(IdeviceIndex.DownloadSettings.CreateDefault(ws.Root).Connections, draft.Download.Connections);
    }

    [Fact]
    public async Task StopAndSaveCt_DuringParse_FlushesParsedTailAndMarksStoppedAndSaved()
    {
        using var harness = new ScanHarness();
        using var stopCts = new CancellationTokenSource();
        var saves = 0;
        harness.ReplaceScanner(_ =>
        {
            if (Interlocked.Increment(ref saves) == 1)
                stopCts.Cancel();
        }, batchSize: 10);

        for (var i = 0; i < 200; i++)
            harness.Ws.AddIpa($"s{i:000}.ipa", $"com.example.s{i}");

        var root = harness.Root;
        var result = await harness.Scanner.ScanAsync(
            root.Id, root.Path, progress: null, ct: CancellationToken.None,
            forceReparse: false, stopAndSaveCt: stopCts.Token);

        Assert.True(result.StoppedAndSaved);
        var rows = harness.Rows();
        Assert.Equal(200, rows.Count);
        Assert.True(rows.Count(r => r.ParseState == ParseStates.Ok) >= 10);
        Assert.Equal(200, rows.Count(r => r.ParseState == ParseStates.Ok || r.ParseState == ParseStates.Pending));
    }

    [Fact]
    public async Task StopAndSaveCt_PreCancelled_SkipsReconcileAndPreservesExistingRows()
    {
        using var harness = new ScanHarness();
        harness.Ws.AddIpa("keep.ipa", "com.example.keep");
        var initial = harness.Scan();
        Assert.Equal(1, initial.Parsed);

        using var stopCts = new CancellationTokenSource();
        stopCts.Cancel();
        var root = harness.Root;
        var result = await harness.Scanner.ScanAsync(
            root.Id, root.Path, progress: null, ct: CancellationToken.None,
            forceReparse: false, stopAndSaveCt: stopCts.Token);

        Assert.True(result.StoppedAndSaved);
        var rows = harness.Rows();
        Assert.Single(rows);
        Assert.True(rows[0].ExistsFlag);
        Assert.Equal(ParseStates.Ok, rows[0].ParseState);
    }

    [Fact]
    public async Task ActiveGroupName_IgnoresManageActionLabel()
    {
        using var ws = new TestWorkspace("group-combo-guard");
        using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root);
        try
        {
            Assert.Contains(vm.GroupComboOptions, o => o.IsManageAction && o.Name == Strings.Main_Menu_ManageGroups);
            Assert.DoesNotContain(vm.GroupFilterOptions, o => o.IsManageAction);

            vm.ActiveGroupName = Strings.Main_Menu_ManageGroups;
            Assert.Equal(Strings.Main_Group_All, vm.ActiveGroupName);
        }
        finally
        {
            await vm.ShutdownAsync();
        }
    }

    [Fact]
    public async Task RoutineStatus_UpdatesBarWithoutPollutingImportantHistory()
    {
        using var ws = new TestWorkspace("status-history-filter");
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root, pipeNameOverride: "");
        try
        {
            vm.ShowStatus("routine queue notice");
            await FlushUiAsync();
            Assert.Equal("routine queue notice", vm.StatusMessage);
            Assert.Empty(vm.StatusHistory);

            vm.ShowError("critical failure");
            await FlushUiAsync();
            Assert.Single(vm.StatusHistory);
            Assert.True(vm.StatusHistory[0].IsErrorNotice);
        }
        finally
        {
            await vm.ShutdownAsync();
        }
    }

    private static async Task FlushUiAsync()
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is not null)
            await dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.Background);
    }

    [Fact]
    public async Task DeviceApps_SelectAllAndClearSelection_OnlyActiveInMultiSelect()
    {
        using var ws = new TestWorkspace("device-apps-multiselect-vis");
        var vm = new MainViewModel(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root);
        try
        {
            Assert.False(vm.IsDeviceAppsMultiSelectMode);
            vm.ToggleDeviceAppsMultiSelectMode();
            Assert.True(vm.IsDeviceAppsMultiSelectMode);
            vm.ToggleDeviceAppsMultiSelectMode();
            Assert.False(vm.IsDeviceAppsMultiSelectMode);
        }
        finally
        {
            await vm.ShutdownAsync();
        }
    }

    [Fact]
    public void FluentTheme_CheckBoxMinWidthZero_And_CjkOpticalOffset()
    {
        Exception? failure = null;
        var done = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            var previousUiCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("zh-CN");
                using (Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN")))
                {
                    var win = new System.Windows.Window();
                    IdeviceGui.Views.AppTheme.EnsureForWindow(win, new IdeviceGui.Views.ThemeConfig(
                        IdeviceGui.Views.ThemeConfig.StyleFluent,
                        IdeviceGui.Views.ThemeConfig.ColorLight,
                        MicaEnabled: false,
                        ClickSpringEnabled: false));

                    var cbStyle = win.TryFindResource(typeof(System.Windows.Controls.CheckBox)) as System.Windows.Style;
                    Assert.NotNull(cbStyle);

                    var grid = new System.Windows.Controls.Grid();
                    grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(46) });
                    var cb = new System.Windows.Controls.CheckBox
                    {
                        HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                        VerticalAlignment = System.Windows.VerticalAlignment.Center,
                    };
                    grid.Children.Add(cb);
                    win.Width = 200;
                    win.Height = 100;
                    win.ShowInTaskbar = false;
                    win.Left = -10000;
                    win.Content = grid;
                    win.Show();
                    win.UpdateLayout();

                    Assert.Equal(0d, cb.MinWidth);
                    Assert.True(cb.ActualWidth <= 46d, $"CheckBox width {cb.ActualWidth} should fit inside 46px column without clipping BoxBorder");
                    var offsetZh = Assert.IsType<System.Windows.Thickness>(win.FindResource(IdeviceGui.Views.AppTheme.CjkOpticalOffsetKey));
                    Assert.Equal(1d, offsetZh.Bottom);
                    var accentBtnStyle = Assert.IsType<System.Windows.Style>(win.TryFindResource("Theme_AccentButtonStyle"));
                    var minHeightSetter = accentBtnStyle.Setters.OfType<System.Windows.Setter>()
                        .First(s => s.Property == System.Windows.FrameworkElement.MinHeightProperty);
                    Assert.Equal(28d, minHeightSetter.Value);
                    win.Close();
                }

                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en");
                using (Strings.UseCultureScope(CultureInfo.GetCultureInfo("en")))
                {
                    var winEn = new System.Windows.Window();
                    IdeviceGui.Views.AppTheme.EnsureForWindow(winEn, new IdeviceGui.Views.ThemeConfig(
                        IdeviceGui.Views.ThemeConfig.StyleFluent,
                        IdeviceGui.Views.ThemeConfig.ColorLight,
                        MicaEnabled: false,
                        ClickSpringEnabled: false));
                    var offsetEn = Assert.IsType<System.Windows.Thickness>(winEn.FindResource(IdeviceGui.Views.AppTheme.CjkOpticalOffsetKey));
                    Assert.Equal(1d, offsetEn.Bottom);
                    winEn.Close();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                CultureInfo.CurrentUICulture = previousUiCulture;
                System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown();
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait(TestContext.Current.CancellationToken);
        if (failure is not null)
            throw new AggregateException(failure);
    }

    [Fact]
    public void FluentTheme_LightAndDarkPalettes_AreSoftAndDistinct()
    {
        var darkResources = new System.Windows.ResourceDictionary();
        IdeviceGui.Views.AppTheme.ApplySemanticBrushes(darkResources, isDark: true, isFluent: true);

        static string Hex(object? brush) =>
            Assert.IsType<System.Windows.Media.SolidColorBrush>(brush).Color.ToString();

        Assert.Equal("#FF26282E", Hex(darkResources[IdeviceGui.Views.AppTheme.WindowCanvasBrushKey]));
        Assert.Equal("#FF30333A", Hex(darkResources[IdeviceGui.Views.AppTheme.SurfaceCardBrushKey]));
        Assert.Equal("#FFD2D5DC", Hex(darkResources[IdeviceGui.Views.AppTheme.TextPrimaryBrushKey]));
        Assert.Equal("#FF4B4F57", Hex(darkResources[IdeviceGui.Views.AppTheme.SelectedRowBrushKey]));
        Assert.Equal("#28000000", Hex(darkResources[IdeviceGui.Views.AppTheme.ControlPressedBrushKey]));
        Assert.Equal("#10FFFFFF", Hex(darkResources[IdeviceGui.Views.AppTheme.GridRowHoverBrushKey]));
        Assert.Equal("#10FFFFFF", Hex(darkResources[IdeviceGui.Views.AppTheme.MenuItemHoverBrushKey]));
        Assert.True(((System.Windows.Media.SolidColorBrush)darkResources[IdeviceGui.Views.AppTheme.JumpBarHoverBrushKey]).Color.A < 255);
        Assert.True(((System.Windows.Media.SolidColorBrush)darkResources[IdeviceGui.Views.AppTheme.JumpBarPressedBrushKey]).Color.A < 255);
        Assert.Equal("#FF314B66", Hex(darkResources[IdeviceGui.Views.AppTheme.ArmedRowBrushKey]));
        Assert.Equal("#FF3A3C42", Hex(darkResources[IdeviceGui.Views.AppTheme.PausedRowBrushKey]));
        Assert.NotEqual(
            Hex(darkResources[IdeviceGui.Views.AppTheme.SelectedRowBrushKey]),
            Hex(darkResources[IdeviceGui.Views.AppTheme.PausedRowBrushKey]));

        var lightResources = new System.Windows.ResourceDictionary();
        IdeviceGui.Views.AppTheme.ApplySemanticBrushes(lightResources, isDark: false, isFluent: true);
        Assert.Equal("#FFECEFF4", Hex(lightResources[IdeviceGui.Views.AppTheme.WindowCanvasBrushKey]));
        Assert.Equal("#FFF2F4F8", Hex(lightResources[IdeviceGui.Views.AppTheme.SurfaceSubtleBrushKey]));
        Assert.Equal("#FFF8F9FB", Hex(lightResources[IdeviceGui.Views.AppTheme.SurfaceCardBrushKey]));
        Assert.Equal("#FFDDDFE4", Hex(lightResources[IdeviceGui.Views.AppTheme.SelectedRowBrushKey]));
        Assert.Equal("#1C000000", Hex(lightResources[IdeviceGui.Views.AppTheme.ControlPressedBrushKey]));
        Assert.Equal("#0C000000", Hex(lightResources[IdeviceGui.Views.AppTheme.GridRowHoverBrushKey]));
        Assert.Equal("#0C000000", Hex(lightResources[IdeviceGui.Views.AppTheme.MenuItemHoverBrushKey]));
        Assert.True(((System.Windows.Media.SolidColorBrush)lightResources[IdeviceGui.Views.AppTheme.JumpBarHoverBrushKey]).Color.A < 255);
        Assert.True(((System.Windows.Media.SolidColorBrush)lightResources[IdeviceGui.Views.AppTheme.JumpBarPressedBrushKey]).Color.A < 255);
        Assert.Equal("#FF1E2229", Hex(lightResources[IdeviceGui.Views.AppTheme.TextPrimaryBrushKey]));
    }

    [Fact]
    public async Task SettingsAndGrid_LeftRail_LanguageInAppearance_And_OpaqueRowHeader()
    {
        Exception? failure = null;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            var frame = new System.Windows.Threading.DispatcherFrame();
            async Task RunAsync()
            {
                var prevData = Environment.GetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar);
                using var ws = new TestWorkspace("ui-left-rail-and-row-header");
                Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, ws.Root);
                try
                {
                    var guiMain = new IdeviceGui.Views.MainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root);
                    var guiVm = Assert.IsType<MainViewModel>(guiMain.DataContext);
                    try
                    {
                        guiMain.ApplyTemplate();
                        guiMain.ApplyLibraryColumns(IdeviceGui.ViewModels.Library.LibraryColumns.DefaultStates);
                        guiMain.UpdateLayout();
                        var guiRowHeaderStyle = guiMain.LibraryGrid.RowHeaderStyle;
                        Assert.NotNull(guiRowHeaderStyle);
                        var bgSetter = guiRowHeaderStyle.Setters
                            .OfType<System.Windows.Setter>()
                            .FirstOrDefault(s => s.Property == System.Windows.Controls.Control.BackgroundProperty);
                        Assert.NotNull(bgSetter);
                        var dyn = Assert.IsType<System.Windows.DynamicResourceExtension>(bgSetter.Value);
                        Assert.Equal(IdeviceGui.Views.AppTheme.SurfaceCardBrushKey, dyn.ResourceKey);

                        // Locked prefix columns (Installed + Icon): 24px Installed, 1:1 Icon, immune to selection/armed triggers
                        Assert.True(guiMain.LibraryGrid.Columns.Count >= 2);
                        var installedCol = guiMain.LibraryGrid.Columns[0];
                        var iconCol = guiMain.LibraryGrid.Columns[1];
                        Assert.False(installedCol.CanUserResize);
                        Assert.False(installedCol.CanUserReorder);
                        Assert.Equal(24, installedCol.Width.DisplayValue);
                        Assert.NotNull(installedCol.HeaderStyle);
                        Assert.Equal(0, guiMain.LibraryGrid.MinColumnWidth);
                        Assert.False(iconCol.CanUserResize);
                        Assert.False(iconCol.CanUserReorder);
                        Assert.Equal(guiVm.LibraryRowHeight, iconCol.Width.DisplayValue);
                        var minOsCol = guiMain.LibraryGrid.Columns.First(c => Equals(c.Header, "iOS"));
                        Assert.NotNull(minOsCol);
                        // P1-02：DeviceAppsGrid 启动期懒创建，首次切到设备应用模式时才实例化并挂载。
                        Assert.Null(guiMain.DeviceAppsGrid);
                        Assert.Null(guiMain.FindName("DeviceAppsGrid"));
                        var deviceAppsModeBtn = Assert.IsType<System.Windows.Controls.Button>(guiMain.FindName("DeviceAppsModeButton"));
                        deviceAppsModeBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                        guiMain.UpdateLayout();
                        Assert.NotNull(guiMain.DeviceAppsGrid);
                        Assert.Same(guiMain.DeviceAppsGrid, guiMain.FindName("DeviceAppsGrid"));
                        var devIconCol = guiMain.DeviceAppsGrid!.Columns[1];
                        Assert.Equal(guiMain.DeviceAppsGrid.RowHeight, devIconCol.Width.DisplayValue);
                        Assert.Equal(9, guiMain.DeviceAppsGrid.Columns.Count);
                        var libraryModeBtn = Assert.IsType<System.Windows.Controls.Button>(guiMain.FindName("LibraryModeButton"));
                        libraryModeBtn.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));

                        Assert.Equal(new System.Windows.CornerRadius(6), guiMain.TryFindResource("Theme_ControlCornerRadius"));
                        Assert.Equal(new System.Windows.CornerRadius(6), guiMain.TryFindResource(IdeviceGui.Views.AppTheme.JumpBarCornerRadiusKey));
                        Assert.Equal(new System.Windows.Thickness(1), guiMain.TryFindResource(IdeviceGui.Views.AppTheme.JumpBarBorderThicknessKey));
                        Assert.Equal(new System.Windows.CornerRadius(6), guiMain.JumpBar.CornerRadius);
                        Assert.Equal(new System.Windows.Thickness(1), guiMain.JumpBar.BorderThickness);
                        Assert.True(double.IsNaN(guiMain.AdvancedFilterButton.Width));
                        Assert.Null(guiMain.DeviceTabs.RefreshButton.Content);
                        Assert.Equal(System.Windows.Visibility.Collapsed, guiMain.DeviceAppsBatchUninstallButton.Visibility);
                        Assert.Equal(82, guiMain.LibrarySearchBorder.MinWidth);
                        Assert.Equal(160, guiMain.LibrarySearchBorder.MaxWidth);
                        Assert.Null(guiMain.FindName("CompatFilterCombo"));
                        Assert.Null(guiMain.FindName("BundleModeCombo"));
                        Assert.IsType<IdeviceGui.Views.ResponsiveToolbarWrapPanel>(guiMain.LibraryToolbar);
                        Assert.Equal(26, guiMain.AdvancedFilterToggle.Width);
                        Assert.Equal(26, guiMain.AdvancedFilterToggle.Height);

                        Assert.DoesNotContain(installedCol.CellStyle!.Triggers.OfType<System.Windows.DataTrigger>(),
                            t => (t.Binding as System.Windows.Data.Binding)?.Path?.Path is "IsArmed" or "IsMultiSelected");
                        Assert.DoesNotContain(iconCol.CellStyle!.Triggers.OfType<System.Windows.DataTrigger>(),
                            t => (t.Binding as System.Windows.Data.Binding)?.Path?.Path is "IsArmed" or "IsMultiSelected");

                        // ComboBox PopupPassThrough & no IsKeyboardFocused hover trigger on ComboBoxItem
                        var comboStyle = guiMain.TryFindResource(typeof(System.Windows.Controls.ComboBox)) as System.Windows.Style;
                        Assert.NotNull(comboStyle);
                        Assert.Contains(comboStyle.Setters.OfType<System.Windows.Setter>(),
                            s => s.Property.Name == "PopupPassThrough" && Equals(s.Value, true));
                        var comboItemStyle = guiMain.TryFindResource(typeof(System.Windows.Controls.ComboBoxItem)) as System.Windows.Style;
                        Assert.NotNull(comboItemStyle);
                        var comboItemCt = Assert.IsType<System.Windows.Controls.ControlTemplate>(
                            comboItemStyle.Setters.OfType<System.Windows.Setter>()
                                .First(s => s.Property == System.Windows.Controls.Control.TemplateProperty).Value);
                        Assert.DoesNotContain(comboItemCt.Triggers.OfType<System.Windows.Trigger>(),
                            t => t.Property == System.Windows.UIElement.IsKeyboardFocusedProperty);

                        var guiSettings = new IdeviceGui.Views.SettingsWindow(guiVm, guiMain);
                        try
                        {
                            guiSettings.ApplyTemplate();
                            guiSettings.UpdateLayout();
                            var tabs = Assert.IsType<System.Windows.Controls.TabControl>(guiSettings.FindName("Tabs"));
                            tabs.ApplyTemplate();
                            Assert.Equal(System.Windows.Controls.Dock.Left, tabs.TabStripPlacement);
                            Assert.Equal(System.Windows.VerticalAlignment.Stretch, tabs.VerticalContentAlignment);
                            var tabItemStyle = tabs.ItemContainerStyle;
                            Assert.NotNull(tabItemStyle);
                            var tabCt = Assert.IsType<System.Windows.Controls.ControlTemplate>(
                                tabItemStyle.Setters.OfType<System.Windows.Setter>()
                                    .First(s => s.Property == System.Windows.Controls.Control.TemplateProperty).Value);
                            var selectedTrigger = tabCt.Triggers.OfType<System.Windows.Trigger>()
                                .First(t => t.Property == System.Windows.Controls.TabItem.IsSelectedProperty);
                            Assert.DoesNotContain(selectedTrigger.Setters.OfType<System.Windows.Setter>(),
                                s => s.Property == System.Windows.Controls.Control.FontWeightProperty);
                            var rootsList = Assert.IsType<System.Windows.Controls.ListBox>(guiSettings.FindName("RootsList"));
                            Assert.True(double.IsPositiveInfinity(rootsList.MaxHeight));
                            Assert.Equal(260, rootsList.Height);
                            Assert.Equal(240, rootsList.MinHeight);
                            Assert.NotNull(FindAncestor<System.Windows.Controls.ScrollViewer>(rootsList));
                            var appearanceTab = tabs.Items.OfType<System.Windows.Controls.TabItem>()
                                .Single(t => Equals(t.Header, Strings.Settings_Tab_Appearance));
                            var langCombo = Assert.IsType<System.Windows.Controls.ComboBox>(guiSettings.FindName("LanguageCombo"));
                            var ownerTab = FindAncestor<System.Windows.Controls.TabItem>(langCombo);
                            Assert.Same(appearanceTab, ownerTab);
                        }
                        finally
                        {
                            guiSettings.Close();
                        }
                    }
                    finally
                    {
                        guiMain.Close();
                        await guiVm.ShutdownAsync();
                        guiVm.DetachAppEvents();
                    }

                    var idxMain = new IdeviceIndex.MainWindow();
                    try
                    {
                        idxMain.ApplyTemplate();
                        idxMain.UpdateLayout();
                        var idxRowHeaderStyle = idxMain.ResultsGrid.RowHeaderStyle;
                        Assert.NotNull(idxRowHeaderStyle);
                        var bgSetter = idxRowHeaderStyle.Setters
                            .OfType<System.Windows.Setter>()
                            .FirstOrDefault(s => s.Property == System.Windows.Controls.Control.BackgroundProperty);
                        Assert.NotNull(bgSetter);
                        var dyn = Assert.IsType<System.Windows.DynamicResourceExtension>(bgSetter.Value);
                        Assert.Equal(IdeviceIndex.AppTheme.SurfaceCardBrushKey, dyn.ResourceKey);

                        Assert.True(idxMain.ResultsGrid.Columns.Count >= 1);
                        var idxIconCol = idxMain.ResultsGrid.Columns[0];
                        Assert.False(idxIconCol.CanUserResize);
                        Assert.False(idxIconCol.CanUserReorder);
                        Assert.Equal(idxMain.ResultsGrid.RowHeight, idxIconCol.Width.DisplayValue);
                        Assert.Contains(idxMain.ResultsGrid.Columns, c => Equals(c.Header, "iOS"));
                        Assert.True(double.IsNaN(idxMain.AdvancedFilterButton.Width));
                        Assert.Equal(96, idxMain.SearchBorder.MinWidth);
                        Assert.Equal(160, idxMain.SearchBorder.MaxWidth);
                        var idxQuickMenu = idxMain.BuildQuickFilterMenu();
                        var idxBundleSub = idxQuickMenu.Items.OfType<System.Windows.Controls.MenuItem>().First(m => Equals(m.Tag, "B"));
                        Assert.Equal(3, idxBundleSub.Items.OfType<System.Windows.Controls.MenuItem>().Count());
                        Assert.IsType<IdeviceIndex.ResponsiveToolbarWrapPanel>(idxMain.ToolbarWrapPanel);
                        Assert.Equal(26, idxMain.AdvancedFilterToggle.Width);
                        Assert.Equal(26, idxMain.AdvancedFilterToggle.Height);
                        Assert.DoesNotContain(idxIconCol.CellStyle!.Triggers.OfType<System.Windows.DataTrigger>(),
                            t => (t.Binding as System.Windows.Data.Binding)?.Path?.Path is "IsArmed" or "IsMultiSelected");

                        var idxSettings = new IdeviceIndex.SettingsWindow(settingsPath: ws.Full("idx-settings.json"), programDir: ws.Root);
                        try
                        {
                            idxSettings.ApplyTemplate();
                            idxSettings.UpdateLayout();
                            idxSettings.Tabs.ApplyTemplate();
                            Assert.Equal(System.Windows.Controls.Dock.Left, idxSettings.Tabs.TabStripPlacement);
                            var appearanceTab = idxSettings.Tabs.Items.OfType<System.Windows.Controls.TabItem>()
                                .Single(t => Equals(t.Header, IdeviceIndex.Resources.Strings.Settings_Tab_Appearance));
                            var ownerTab = FindAncestor<System.Windows.Controls.TabItem>(idxSettings.LanguageCombo);
                            Assert.Same(appearanceTab, ownerTab);
                        }
                        finally
                        {
                            idxSettings.Close();
                        }
                    }
                    finally
                    {
                        var idxClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        idxMain.Closed += (_, _) => idxClosed.TrySetResult();
                        idxMain.Close();
                        await Task.WhenAny(idxClosed.Task, Task.Delay(2000, TestContext.Current.CancellationToken));
                    }
                }
                finally
                {
                    Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, prevData);
                }
            }

            try
            {
                dispatcher.BeginInvoke(new Action(() => _ = ExecuteAsync()));
                System.Windows.Threading.Dispatcher.PushFrame(frame);

                async Task ExecuteAsync()
                {
                    try { await RunAsync(); }
                    catch (Exception ex) { failure = ex; }
                    finally { frame.Continue = false; }
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                dispatcher.InvokeShutdown();
                tcs.TrySetResult();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        await tcs.Task.WaitAsync(TestContext.Current.CancellationToken);
        if (failure is not null)
            throw new AggregateException(failure);
    }

    private static T? FindAncestor<T>(System.Windows.DependencyObject? current) where T : System.Windows.DependencyObject
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = System.Windows.LogicalTreeHelper.GetParent(current)
                ?? System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    [Fact]
    public void DeviceTabHeader_FormatsModelVersionCapacityWithoutIos_AndEnglishQueueHeaderHasNoChineseLeak()
    {
        var info = new DeviceInfo
        {
            Udid = "00008020-TEST",
            Name = "MyPhone",
            Product = "iPhone3,1",
            HardwareModel = "N90AP",
            Version = "4.0",
            Build = "8A293",
        };
        Assert.Equal("iPhone 4 · 4.0 · --GB", info.TabShortName);
        Assert.Equal("iPhone 4 · MyPhone · 4.0(8A293)", info.QueueDisplayName);

        info.SetCachedTotalBytes(32L * 1024 * 1024 * 1024);
        Assert.Equal("iPhone 4 · 4.0 · 32GB", info.TabShortName);

        info.SetSpace(new IdeviceGui.Services.DiskUsage(Ok: true, TotalBytes: 16L * 1024 * 1024 * 1024, FreeBytes: 4L * 1024 * 1024 * 1024));
        Assert.Equal("iPhone 4 · 4.0 · 16GB", info.TabShortName);

        using var _ = Strings.UseCultureScope(new CultureInfo("en"));
        var events = new ImmediateProgress<IdeviceGui.Services.QueueEvent>();
        var logs = new ImmediateProgress<IdeviceGui.Services.LogLine>();
        var queue = new IdeviceGui.Services.QueueService(new FakeCliRunner(), new FakeAfcHelper(), readback: null, events, logs);
        var qvm = new DeviceQueueViewModel(queue, info);

        queue.Suspend(info.Udid);
        var runEvt = events.Items.OfType<IdeviceGui.Services.DeviceRunStateEvent>().Last();
        qvm.Apply(runEvt);
        Assert.Equal("Suspended", qvm.RunStateText);
        Assert.DoesNotContain("已挂起", qvm.QueueHeader, StringComparison.Ordinal);
        Assert.Equal("iPhone 4 · MyPhone · 4.0(8A293) · Suspended", qvm.QueueHeader);

        // Name identical to ModelName deduplicates cleanly
        info.Name = "iPhone 4";
        Assert.Equal("iPhone 4 · 4.0(8A293)", info.QueueDisplayName);
        Assert.Equal("iPhone 4 · 4.0(8A293) · Suspended", qvm.QueueHeader);

        // Running with active progress does not append "% / Current" suffix
        var runningItem = queue.Enqueue(info.Udid, IdeviceGui.Services.JobKind.Install, "com.test.run", @"C:\fake\run.ipa", @"C:\fake\run.ipa");
        qvm.AddJob(runningItem.Item);
        qvm.Apply(new IdeviceGui.Services.DeviceRunStateEvent(info.Udid, IdeviceGui.Services.QueueRunState.Running, Note: null));
        qvm.Apply(new IdeviceGui.Services.JobProgressEvent(info.Udid, runningItem.Item.Id, 40));
        Assert.Equal("iPhone 4 · 4.0(8A293) · Running", qvm.QueueHeader);
        Assert.DoesNotContain("%", qvm.QueueHeader, StringComparison.Ordinal);

        // Enqueued item while suspended uses localized Note instead of hardcoded Chinese
        var item = queue.Enqueue(info.Udid, IdeviceGui.Services.JobKind.Install, "com.test.app", @"C:\fake\app.ipa", @"C:\fake\app.ipa");
        Assert.Equal(Strings.Queue_Note_Suspended, item.Item.Note);
    }

    [Fact]
    public void ResponsiveToolbarWrapPanel_ComputesSteplessSearchWidthWithinMinMax()
    {
        var wMax = IdeviceGui.Views.ResponsiveToolbarWrapPanel.ComputeTargetSearchWidth(500, 300, 6, 96, 160);
        var wMid = IdeviceGui.Views.ResponsiveToolbarWrapPanel.ComputeTargetSearchWidth(430, 300, 6, 96, 160);
        var wMin = IdeviceGui.Views.ResponsiveToolbarWrapPanel.ComputeTargetSearchWidth(320, 300, 6, 96, 160);
        Assert.Equal(160, wMax);
        Assert.Equal(124, wMid);
        Assert.Equal(96, wMin);

        var idxMax = IdeviceIndex.ResponsiveToolbarWrapPanel.ComputeTargetSearchWidth(500, 300, 6, 96, 160);
        var idxMid = IdeviceIndex.ResponsiveToolbarWrapPanel.ComputeTargetSearchWidth(430, 300, 6, 96, 160);
        var idxMin = IdeviceIndex.ResponsiveToolbarWrapPanel.ComputeTargetSearchWidth(320, 300, 6, 96, 160);
        Assert.Equal(160, idxMax);
        Assert.Equal(124, idxMid);
        Assert.Equal(96, idxMin);
    }

    [Fact]
    public void LibraryView_BundleMode_SupportsCollapsedAdjacentAndOff()
    {
        var view = new IdeviceGui.ViewModels.Library.LibraryView();
        var pkg1 = new IdeviceGui.Services.Data.PackageRow
        {
            Id = 1,
            FilePath = @"C:\tmp\a1.ipa",
            FileName = "a1.ipa",
            BundleId = "com.example.same",
            DisplayName = "SameApp",
            Version = "1.0",
            ParseState = IdeviceGui.Services.Data.ParseStates.Ok,
            ExistsFlag = true,
        };
        var pkg2 = new IdeviceGui.Services.Data.PackageRow
        {
            Id = 2,
            FilePath = @"C:\tmp\a2.ipa",
            FileName = "a2.ipa",
            BundleId = "com.example.same",
            DisplayName = "SameApp",
            Version = "2.0",
            ParseState = IdeviceGui.Services.Data.ParseStates.Ok,
            ExistsFlag = true,
        };
        view.ReplaceAll(new[] { pkg1, pkg2 });

        view.BundleMode = IdeviceGui.ViewModels.Library.LibraryBundleDisplayMode.Collapsed;
        var collapsedBuilt = view.Build();
        var collapsedGroup = Assert.Single(collapsedBuilt);
        Assert.True(collapsedGroup.IsGroup);
        Assert.True(collapsedGroup.IsCollapsed);
        Assert.True(collapsedGroup.IsCollapsible);
        Assert.True(collapsedGroup.ShowCollapseTriangle);
        Assert.True(view.ToggleGroup(collapsedGroup.BundleId));
        var expandedBuilt = view.Build();
        Assert.Equal(3, expandedBuilt.Count);

        view.BundleMode = IdeviceGui.ViewModels.Library.LibraryBundleDisplayMode.Adjacent;
        var adjBuilt = view.Build();
        Assert.Equal(2, adjBuilt.Count);
        Assert.All(adjBuilt, r => Assert.False(r.IsGroup));
        Assert.True(adjBuilt[0].IsGroupMember);
        Assert.True(adjBuilt[0].IsGroupStart);
        Assert.False(adjBuilt[0].IsGroupEnd);
        Assert.Equal("SameApp", adjBuilt[0].NameText);
        Assert.True(adjBuilt[1].IsGroupMember);
        Assert.False(adjBuilt[1].IsGroupStart);
        Assert.True(adjBuilt[1].IsGroupEnd);
        Assert.Equal("SameApp", adjBuilt[1].NameText);
        Assert.False(view.ToggleGroup("com.example.same"));
        Assert.Equal(2, view.Build().Count);

        view.BundleMode = IdeviceGui.ViewModels.Library.LibraryBundleDisplayMode.Off;
        var offBuilt = view.Build();
        Assert.Equal(2, offBuilt.Count);
        Assert.All(offBuilt, r =>
        {
            Assert.False(r.IsGroup);
            Assert.False(r.IsGroupMember);
        });
    }

    [Fact]
    public void IndexBundleDisplayMode_SettingsAndAdjacentExpansionWorkWithoutCollapseTriangle()
    {
        using var ws = new TestWorkspace("idx-bundle-mode");
        var settingsPath = ws.Full("indexer.json");

        // Fresh default is Adjacent in both apps
        Assert.Equal(IdeviceIndex.IndexBundleDisplayMode.Adjacent, IdeviceIndex.IndexerSettings.LoadStartupSnapshot(settingsPath, ws.Root).BundleDisplayMode);
        Assert.Equal(IdeviceGui.ViewModels.Library.LibraryBundleDisplayMode.Adjacent, new IdeviceGui.ViewModels.Library.LibraryView().BundleMode);
        Assert.Equal(IdeviceGui.ViewModels.Library.LibraryBundleDisplayMode.Adjacent, new SettingsDraft().BundleDisplayMode);
        Assert.Equal(IdeviceGui.ViewModels.Library.LibraryBundleDisplayMode.Adjacent, MainViewModel.ParseBundleMode(null));

        // Legacy boolean & string fallback
        System.IO.File.WriteAllText(settingsPath, """{"List.MergeSameBundle": true}""");
        Assert.Equal(IdeviceIndex.IndexBundleDisplayMode.Collapsed, IdeviceIndex.IndexerSettings.LoadStartupSnapshot(settingsPath, ws.Root).BundleDisplayMode);
        System.IO.File.WriteAllText(settingsPath, """{"List.MergeSameBundle": false}""");
        Assert.Equal(IdeviceIndex.IndexBundleDisplayMode.Off, IdeviceIndex.IndexerSettings.LoadStartupSnapshot(settingsPath, ws.Root).BundleDisplayMode);

        // 3-state roundtrip
        IdeviceIndex.IndexerSettings.SaveBundleDisplayMode(IdeviceIndex.IndexBundleDisplayMode.Adjacent, settingsPath);
        Assert.Equal(IdeviceIndex.IndexBundleDisplayMode.Adjacent, IdeviceIndex.IndexerSettings.LoadStartupSnapshot(settingsPath, ws.Root).BundleDisplayMode);

        // Adjacent expansion in IndexDatabase
        var dbPath = ws.Full("idx.db");
        using (var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE entries (
                    id TEXT PRIMARY KEY, bundle_id TEXT, title TEXT, version TEXT,
                    min_os TEXT, min_os_num INTEGER, size INTEGER, size_exact INTEGER,
                    device_mask INTEGER, icon TEXT, category TEXT, subgenre TEXT,
                    developer TEXT, bundle_lower TEXT);
                CREATE TABLE sources (
                    id INTEGER PRIMARY KEY, entry_id TEXT, source_id TEXT, url TEXT,
                    page TEXT, size INTEGER);
                CREATE TABLE descriptions (entry_id TEXT, lang TEXT, text TEXT);
                CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
                INSERT INTO entries VALUES
                    ('1', 'com.same.id', 'Same', '1.0', '4.3', 40300, 1000, 1, 2, '', '', '', '', 'com.same.id'),
                    ('2', 'com.same.id', 'Same', '2.0', '5.0', 50000, 2000, 1, 2, '', '', '', '', 'com.same.id');
                INSERT INTO meta VALUES ('schema_version', '1'), ('fts5', '0');
                """;
            cmd.ExecuteNonQuery();
        }

        var db = new IdeviceIndex.IndexDatabase(dbPath);
        var query = new IdeviceIndex.IndexQuery("", 0, 0, IdeviceIndex.IndexSort.Title, false);
        var headers = db.SearchGroupedWithCancellation(query, 50, 0, includeSourceCount: false, skipSqlOrder: false, CancellationToken.None);
        var expanded = db.ExpandGroupsBatchWithCancellation(query, headers, isCollapsible: false, CancellationToken.None);

        Assert.Equal(2, expanded.Count);
        Assert.All(expanded, r => Assert.False(r.IsGroup));
        Assert.True(expanded[0].IsGroupMember);
        Assert.True(expanded[0].IsGroupStart);
        Assert.False(expanded[0].IsGroupEnd);
        Assert.True(expanded[1].IsGroupMember);
        Assert.False(expanded[1].IsGroupStart);
        Assert.True(expanded[1].IsGroupEnd);
    }

    [Fact]
    public void SettingsRightPane_IsTopAligned_And_FluentCornersAreConcentric()
    {
        Exception? failure = null;
        var done = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            try
            {
                using var ws = new TestWorkspace("settings-top-align-concentric");
                var prevData = Environment.GetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar);
                Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, ws.Root);
                try
                {
                    var guiWin = new IdeviceGui.Views.MainWindow(
                        new FakeCliRunner(),
                        new FakeAfcHelper(),
                        scanRootOverride: ws.Root);
                    var guiVm = Assert.IsType<MainViewModel>(guiWin.DataContext);
                    var settingsWin = new IdeviceGui.Views.SettingsWindow(guiVm, guiWin)
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };
                    try
                    {
                        settingsWin.Show();
                        var tabs = Assert.IsType<System.Windows.Controls.TabControl>(settingsWin.FindName("Tabs"));
                        tabs.SelectedIndex = 3; // LogLayout (short tab page)
                        settingsWin.UpdateLayout();

                        var selectedTab = Assert.IsType<System.Windows.Controls.TabItem>(tabs.SelectedItem);
                        Assert.Equal(System.Windows.VerticalAlignment.Stretch, selectedTab.VerticalContentAlignment);
                        var scroll = Assert.IsType<System.Windows.Controls.ScrollViewer>(selectedTab.Content);
                        var stack = Assert.IsType<System.Windows.Controls.StackPanel>(scroll.Content);
                        var topOffset = stack.TransformToAncestor(tabs).Transform(new System.Windows.Point(0, 0)).Y;
                        Assert.InRange(topOffset, 0d, 20d);

                        var cardStyle = Assert.IsType<System.Windows.Style>(guiWin.FindResource("Theme_SectionCardStyle"));
                        var marginSetter = cardStyle.Setters.OfType<System.Windows.Setter>()
                            .First(s => s.Property == System.Windows.FrameworkElement.MarginProperty);
                        Assert.Equal(new System.Windows.Thickness(0), marginSetter.Value);
                        var paddingSetter = cardStyle.Setters.OfType<System.Windows.Setter>()
                            .First(s => s.Property == System.Windows.Controls.Control.PaddingProperty);
                        Assert.Equal(new System.Windows.Thickness(6), paddingSetter.Value);

                        // 验证主窗 AddRootButton 绑定 IsLibraryInteractive、Settings DeleteRootButton 默认未选禁用
                        var addRootBtn = Assert.IsType<System.Windows.Controls.Button>(guiWin.FindName("AddRootButton"));
                        Assert.NotNull(System.Windows.Data.BindingOperations.GetBindingExpression(
                            addRootBtn, System.Windows.UIElement.IsEnabledProperty));
                        var deleteRootBtn = Assert.IsType<System.Windows.Controls.Button>(settingsWin.FindName("DeleteRootButton"));
                        Assert.False(deleteRootBtn.IsEnabled);

                        // 验证 Fluent 滚动条在 100k 大数据量下保持 >= 36 DIP 圆角滑块且不被布局裁切
                        var scrollBar = new System.Windows.Controls.Primitives.ScrollBar
                        {
                            Orientation = System.Windows.Controls.Orientation.Vertical,
                            Minimum = 0,
                            Maximum = 100_000,
                            ViewportSize = 20,
                            Value = 0,
                            Width = 10,
                            Height = 500,
                        };
                        var host = new System.Windows.Controls.Grid { Width = 10, Height = 500 };
                        host.Resources = guiWin.Resources;
                        host.Children.Add(scrollBar);
                        host.Measure(new System.Windows.Size(10, 500));
                        host.Arrange(new System.Windows.Rect(0, 0, 10, 500));
                        scrollBar.ApplyTemplate();
                        scrollBar.UpdateLayout();

                        var track = Assert.IsAssignableFrom<System.Windows.Controls.Primitives.Track>(
                            scrollBar.Template.FindName("PART_Track", scrollBar));
                        Assert.Equal("FluentScrollTrack", track.GetType().Name);
                        Assert.NotNull(track.Thumb);
                        Assert.True(track.Thumb!.RenderSize.Height >= 36,
                            $"Expected >= 36 DIP thumb height, got {track.Thumb.RenderSize.Height}");
                        var halfTrack = (track.ActualHeight - track.Thumb.ActualHeight) / 2d;
                        Assert.InRange(track.ValueFromDistance(0, halfTrack), 49_900d, 50_100d);

                        // 验证滚动条改回默认高对比颜色、Settings 边距统一 14 且大图标 (>=64px) 加载成功
                        var thumbRect = Assert.IsType<System.Windows.Controls.Border>(
                            track.Thumb.Template.FindName("ThumbRect", track.Thumb));
                        Assert.Equal(1.0, thumbRect.Opacity);
                        var scrollThumbBrush = Assert.IsType<System.Windows.Media.SolidColorBrush>(
                            guiWin.FindResource(IdeviceGui.Views.AppTheme.ScrollThumbBrushKey));
                        Assert.Equal(System.Windows.Media.Color.FromArgb(0x72, 0, 0, 0), scrollThumbBrush.Color);
                        Assert.Equal(new System.Windows.Thickness(14), scroll.Padding);

                        var aboutImg = Assert.IsType<System.Windows.Controls.Image>(settingsWin.FindName("AboutAppIconImage"));
                        var aboutBmp = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(aboutImg.Source);
                        Assert.True(aboutBmp.PixelWidth >= 64, $"Expected >=64px large icon frame, got {aboutBmp.PixelWidth}");

                        // 验证 RadioButton 悬停/选中动画与 ProgressBar Fluent 胶囊风格已补齐
                        // P1-01：RadioButton / DialogCardStyle 已移入延迟主题字典，由设置窗口构造时按需合并到其资源链。
                        var rbStyle = Assert.IsType<System.Windows.Style>(settingsWin.FindResource(typeof(System.Windows.Controls.RadioButton)));
                        var rbTemplate = Assert.IsType<System.Windows.Controls.ControlTemplate>(
                            rbStyle.Setters.OfType<System.Windows.Setter>().First(s => s.Property == System.Windows.Controls.Control.TemplateProperty).Value);
                        Assert.Contains(rbTemplate.Triggers.OfType<System.Windows.Trigger>(),
                            t => t.Property == System.Windows.UIElement.IsMouseOverProperty && t.EnterActions.Count > 0);

                        var pbStyle = Assert.IsType<System.Windows.Style>(guiWin.FindResource(typeof(System.Windows.Controls.ProgressBar)));
                        var pbTemplate = Assert.IsType<System.Windows.Controls.ControlTemplate>(
                            pbStyle.Setters.OfType<System.Windows.Setter>().First(s => s.Property == System.Windows.Controls.Control.TemplateProperty).Value);
                        Assert.NotNull(pbTemplate);
                        Assert.IsType<System.Windows.Style>(settingsWin.FindResource("Theme_DialogCardStyle"));

                        // 验证 IdeviceIndex 设置窗大图标同样从 app.ico 解码 >=64px 帧且边距统一
                        var idxSettings = new IdeviceIndex.SettingsWindow
                        {
                            Left = -32000,
                            Top = -32000,
                            ShowActivated = false,
                            ShowInTaskbar = false,
                        };
                        try
                        {
                            idxSettings.Show();
                            idxSettings.UpdateLayout();
                            var idxAboutImg = Assert.IsType<System.Windows.Controls.Image>(idxSettings.FindName("AboutAppIconImage"));
                            var idxAboutBmp = Assert.IsAssignableFrom<System.Windows.Media.Imaging.BitmapSource>(idxAboutImg.Source);
                            Assert.True(idxAboutBmp.PixelWidth >= 64);
                            var idxTabs = Assert.IsType<System.Windows.Controls.TabControl>(idxSettings.FindName("Tabs"));
                            var idxFirstTab = Assert.IsType<System.Windows.Controls.TabItem>(idxTabs.Items[0]);
                            var idxScroll = Assert.IsType<System.Windows.Controls.ScrollViewer>(idxFirstTab.Content);
                            Assert.Equal(new System.Windows.Thickness(14), idxScroll.Padding);
                        }
                        finally
                        {
                            idxSettings.Close();
                        }
                    }
                    finally
                    {
                        settingsWin.Close();
                        guiWin.Close();
                        PumpUntilCompleted(guiVm.ShutdownAsync());
                        guiVm.DetachAppEvents();
                    }
                }
                finally
                {
                    Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, prevData);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait(TestContext.Current.CancellationToken);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void Batch4_FluentScrollTrack_RestoresVisibleAfterEmpty_And_HasTransparentThumbHitArea()
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            try
            {
                using var ws = new TestWorkspace("batch4-track");
                var prevData = Environment.GetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar);
                Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, ws.Full("data"));
                try
                {
                    var host = new Grid { Width = 10, Height = 400 };
                    IdeviceGui.Views.AppTheme.ApplyThemeDictionary(host.Resources, isFluent: true);
                    IdeviceGui.Views.AppTheme.ApplySemanticBrushes(host.Resources, isDark: false, isFluent: true);

                    var scrollBar = new ScrollBar
                    {
                        Orientation = Orientation.Vertical,
                        Minimum = 0,
                        Maximum = 0,
                        ViewportSize = 0,
                        Value = 0,
                        Width = 10,
                        Height = 400,
                    };
                    host.Children.Add(scrollBar);
                    host.Measure(new Size(10, 400));
                    host.Arrange(new Rect(0, 0, 10, 400));
                    scrollBar.ApplyTemplate();
                    scrollBar.UpdateLayout();

                    var track = Assert.IsAssignableFrom<Track>(scrollBar.Template.FindName("PART_Track", scrollBar));
                    Assert.Equal("FluentScrollTrack", track.GetType().Name);
                    Assert.Equal(Visibility.Hidden, track.Visibility);

                    // 模拟异步加载出 100k 行后从 0 范围切到 minThumb 分支：Visibility 必须恢复 Visible
                    scrollBar.Maximum = 100_000;
                    scrollBar.ViewportSize = 24;
                    host.Measure(new Size(10, 400));
                    host.Arrange(new Rect(0, 0, 10, 400));
                    scrollBar.UpdateLayout();

                    Assert.Equal(Visibility.Visible, track.Visibility);
                    Assert.NotNull(track.Thumb);
                    Assert.Equal(Visibility.Visible, track.Thumb!.Visibility);
                    Assert.True(track.Thumb.RenderSize.Height >= 36);

                    var thumbRoot = VisualTreeHelper.GetChild(track.Thumb, 0) as Grid;
                    Assert.NotNull(thumbRoot);
                    Assert.Equal(Brushes.Transparent, thumbRoot!.Background);
                }
                finally
                {
                    Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, prevData);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait(TestContext.Current.CancellationToken);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void Batch4_SettingsCursor_HiddenHScrollbars_And_SmartWheelForwarding_Hold()
    {
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            try
            {
                using var ws = new TestWorkspace("batch4-lists-wheel");
                var prevData = Environment.GetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar);
                Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, ws.Full("data"));
                try
                {
                    var cli = new FakeCliRunner();
                    var afc = new FakeAfcHelper();
                    var guiWin = new MainWindow(cli, afc, scanRootOverride: ws.Root)
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };
                    var guiVm = (MainViewModel)guiWin.DataContext;
                    guiWin.Show();
                    guiWin.UpdateLayout();
                    // P1-02：DeviceAppsGrid 懒创建——先切到设备应用模式再检查网格属性。
                    var guiDeviceModeBtn = Assert.IsType<Button>(guiWin.FindName("DeviceAppsModeButton"));
                    guiDeviceModeBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.NotNull(guiWin.DeviceAppsGrid);
                    var settingsWin = new SettingsWindow(guiVm, guiWin)
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };
                    var idxMain = new IdeviceIndex.MainWindow()
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };
                    var idxSettings = new IdeviceIndex.SettingsWindow(settingsPath: ws.Full("idx-settings.json"), programDir: ws.Root)
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };
                    try
                    {
                        // 1. 主程序资料库与设备应用网格默认 Auto（受 ShowHorizontalScrollBar 控制），其余列表隐藏横向滚动条，且网格保持 Item 按项滚动与列虚拟化
                        Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetHorizontalScrollBarVisibility(guiWin.LibraryGrid));
                        Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetHorizontalScrollBarVisibility(guiWin.DeviceAppsGrid));
                        var offDraft = guiVm.CaptureSettings();
                        offDraft.ShowHorizontalScrollBar = false;
                        guiVm.ApplySettings(offDraft, persist: false);
                        Assert.Equal(ScrollBarVisibility.Hidden, ScrollViewer.GetHorizontalScrollBarVisibility(guiWin.LibraryGrid));
                        Assert.Equal(ScrollBarVisibility.Hidden, ScrollViewer.GetHorizontalScrollBarVisibility(guiWin.DeviceAppsGrid));
                        var onDraft = guiVm.CaptureSettings();
                        onDraft.ShowHorizontalScrollBar = true;
                        guiVm.ApplySettings(onDraft, persist: false);
                        Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetHorizontalScrollBarVisibility(guiWin.LibraryGrid));
                        Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetHorizontalScrollBarVisibility(guiWin.DeviceAppsGrid));
                        Assert.Equal(ScrollBarVisibility.Hidden, ScrollViewer.GetHorizontalScrollBarVisibility(guiWin.LogList));
                        Assert.Equal(ScrollBarVisibility.Hidden, ScrollViewer.GetHorizontalScrollBarVisibility(guiWin.QueueList));
                        Assert.Equal(ScrollUnit.Item, VirtualizingPanel.GetScrollUnit(guiWin.LibraryGrid));
                        Assert.True(guiWin.LibraryGrid.EnableColumnVirtualization);
                        Assert.Equal(ScrollUnit.Item, VirtualizingPanel.GetScrollUnit(guiWin.DeviceAppsGrid));
                        Assert.True(guiWin.DeviceAppsGrid.EnableColumnVirtualization);
                        var guiLibraryModeBtn = Assert.IsType<Button>(guiWin.FindName("LibraryModeButton"));
                        guiLibraryModeBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                        var guiThemeAsm = typeof(MainWindow).Assembly;
                        var idxThemeAsm = typeof(IdeviceIndex.MainWindow).Assembly;
                        Assert.True(GetAttachedThemeValue<bool>(guiWin.LibraryGrid, guiThemeAsm, "SmartWheelScrollingProperty"));
                        Assert.True(GetAttachedThemeValue<bool>(guiWin.QueueList, guiThemeAsm, "SmartWheelScrollingProperty"));

                        idxMain.ApplyTemplate();
                        idxMain.UpdateLayout();
                        Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetHorizontalScrollBarVisibility(idxMain.ResultsGrid));
                        Assert.Equal(new Thickness(1), idxMain.ResultsGrid.BorderThickness);
                        Assert.Equal(ScrollUnit.Item, VirtualizingPanel.GetScrollUnit(idxMain.ResultsGrid));
                        Assert.True(idxMain.ResultsGrid.EnableColumnVirtualization);
                        Assert.True(GetAttachedThemeValue<bool>(idxMain.ResultsGrid, idxThemeAsm, "SmartWheelScrollingProperty"));
                        Assert.Equal(ScrollBarVisibility.Hidden, ScrollViewer.GetHorizontalScrollBarVisibility(idxMain.QueueList));
                        Assert.Equal(ScrollBarVisibility.Disabled, ScrollViewer.GetVerticalScrollBarVisibility(idxMain.SourcesList));
                        Assert.True(double.IsPositiveInfinity(idxMain.SourcesList.MaxHeight));

                        // 2. 设置窗口 TabItem 本体不泄入手型光标，仅左栏 ItemRoot Border 保留 Cursors.Hand
                        settingsWin.Show();
                        settingsWin.UpdateLayout();
                        var tabs = Assert.IsType<TabControl>(settingsWin.FindName("Tabs"));
                        tabs.ApplyTemplate();
                        tabs.UpdateLayout();
                        var firstTab = Assert.IsType<TabItem>(tabs.Items[0]);
                        firstTab.ApplyTemplate();
                        firstTab.UpdateLayout();
                        Assert.NotEqual(Cursors.Hand, firstTab.Cursor);
                        var itemRoot = Assert.IsType<Border>(firstTab.Template.FindName("ItemRoot", firstTab));
                        Assert.Equal(Cursors.Hand, itemRoot.Cursor);

                        foreach (var name in new[] { "RootsList", "QueueFieldsList", "FieldsList" })
                        {
                            var lb = Assert.IsType<ListBox>(settingsWin.FindName(name));
                            Assert.Equal(ScrollBarVisibility.Hidden, ScrollViewer.GetHorizontalScrollBarVisibility(lb));
                            Assert.True(GetAttachedThemeValue<bool>(lb, guiThemeAsm, "SmartWheelScrollingProperty"));
                        }

                        idxSettings.ApplyTemplate();
                        idxSettings.UpdateLayout();
                        foreach (var name in new[] { "RightSectionsList", "QueueColumnsList" })
                        {
                            var lb = Assert.IsType<ListBox>(idxSettings.FindName(name));
                            Assert.Equal(ScrollBarVisibility.Hidden, ScrollViewer.GetHorizontalScrollBarVisibility(lb));
                            Assert.True(GetAttachedThemeValue<bool>(lb, idxThemeAsm, "SmartWheelScrollingProperty"));
                        }

                        // 3. 验证 Shift+滚轮可横向滚动 & 嵌套 SourcesList 鼠标滚轮转发至外层 DetailScrollViewer
                        var hSv = new ScrollViewer
                        {
                            Width = 100,
                            Height = 80,
                            HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                            Content = new Border { Width = 400, Height = 50 },
                        };
                        SetAttachedThemeValue(hSv, idxThemeAsm, "SmartWheelScrollingProperty", true);
                        hSv.Measure(new Size(100, 80));
                        hSv.Arrange(new Rect(0, 0, 100, 80));
                        hSv.UpdateLayout();
                        Assert.True(hSv.ScrollableWidth > 0);
                        // 直接验证外层 DetailScrollViewer 内嵌套无竖向滚动条 ListBox 时滚轮可向上冒泡滚动外层
                        idxMain.DetailContentPanel.Visibility = Visibility.Visible;
                        idxMain.DetailSourcesSection.Visibility = Visibility.Visible;
                        idxMain.DetailDescriptionSection.Visibility = Visibility.Visible;
                        idxMain.DetailTitle.Text = "Title";
                        idxMain.DetailDescription.Text = string.Join(" ", Enumerable.Repeat("Line description text", 35));
                        idxMain.SourcesList.ItemsSource = Enumerable.Range(1, 15)
                            .Select(i => new IdeviceIndex.SourceRow($"src{i}", $"https://example.com/{i}/app.ipa", "", 1024))
                            .ToList();
                        idxMain.DetailScrollViewer.Width = 260;
                        idxMain.DetailScrollViewer.Height = 200;
                        idxMain.DetailScrollViewer.Measure(new Size(260, 200));
                        idxMain.DetailScrollViewer.Arrange(new Rect(0, 0, 260, 200));
                        idxMain.DetailScrollViewer.UpdateLayout();
                        Assert.True(idxMain.DetailScrollViewer.ScrollableHeight > 0);
                        var wheelArgs = new MouseWheelEventArgs(Mouse.PrimaryDevice, 0, -120)
                        {
                            RoutedEvent = UIElement.PreviewMouseWheelEvent,
                            Source = idxMain.SourcesList,
                        };
                        idxMain.SourcesList.RaiseEvent(wheelArgs);
                        Assert.True(wheelArgs.Handled);
                        idxMain.DetailScrollViewer.UpdateLayout();
                        Assert.True(idxMain.DetailScrollViewer.VerticalOffset > 0);
                    }
                    finally
                    {
                        CloseWindowAndPump(idxSettings);
                        CloseWindowAndPump(idxMain);
                        CloseWindowAndPump(settingsWin);
                        CloseWindowAndPump(guiWin);
                        PumpUntilCompleted(guiVm.ShutdownAsync());
                        guiVm.DetachAppEvents();
                    }
                }
                finally
                {
                    Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, prevData);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait(TestContext.Current.CancellationToken);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void Batch4_IdeviceIndex_UiFixes_And_UnselectedOrEmptyDetailsHidden()
    {
        using var ws = new TestWorkspace("batch4-index-ui");
        var dbPath = CreateTestIndexDbWithAndWithoutDescriptions(ws);

        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            try
            {
                using var zhScope = IdeviceIndex.Resources.Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
                var win = new IdeviceIndex.MainWindow(dbPath)
                {
                    Width = 1280,
                    Height = 760,
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                };
                try
                {
                    win.Show();
                    PumpUntil(() => win.ResultsGrid.Items.OfType<IdeviceIndex.IndexRow>().Any(r => r.Id == "pkg-nodesc"));

                    // 1. 设备/iOS 已收入主程序同款快捷筛选菜单、SearchBox 统一 12pt
                    var quickMenu = win.BuildQuickFilterMenu();
                    var deviceSub = quickMenu.Items.OfType<MenuItem>().First(m => Equals(m.Tag, "D"));
                    var allItem = Assert.IsType<MenuItem>(deviceSub.Items[0]);
                    Assert.Equal(IdeviceIndex.Resources.Strings.Filter_Device_MergedAll, allItem.Header);
                    Assert.Equal("设备: 全部", IdeviceIndex.Resources.Strings.Filter_Device_MergedAll);
                    Assert.Equal(12, win.SearchBox.FontSize);
                    Assert.Equal(12, win.SearchPlaceholder.FontSize);

                    // 2. iOS 比较符 + 输入框已收入快捷筛选菜单（Tag="O"）
                    Assert.Equal("iOS", IdeviceIndex.Resources.Strings.Toolbar_MinIos);
                    var minOsSub = quickMenu.Items.OfType<MenuItem>().First(m => Equals(m.Tag, "O"));
                    Assert.Equal("iOS", minOsSub.Header);
                    var inputItem = Assert.IsType<MenuItem>(minOsSub.Items[0]);
                    var inputRow = Assert.IsType<StackPanel>(inputItem.Header);
                    var opCombo = Assert.IsType<ComboBox>(inputRow.Children[0]);
                    Assert.Equal(5, opCombo.Items.Count);
                    var minOsBox = Assert.IsType<TextBox>(inputRow.Children[1]);
                    minOsBox.Text = "26.7.10";
                    Assert.Equal("26.7.10", minOsBox.Text);

                    // 3. 未选中任何行时右下角详情整体折叠，不留空壳或提示行
                    Assert.Null(win.ResultsGrid.SelectedItem);
                    Assert.Equal(Visibility.Collapsed, win.DetailContentPanel.Visibility);

                    // 4. 选中无描述行：显示详情，但描述块直接折叠不连空两段；同时源按钮使用紧凑图标 IconSize=10
                    var noDescRow = win.ResultsGrid.Items.OfType<IdeviceIndex.IndexRow>().First(r => r.Id == "pkg-nodesc");
                    win.ResultsGrid.SelectedItem = noDescRow;
                    PumpUntil(() => win.DetailContentPanel.Visibility == Visibility.Visible);
                    Assert.Equal(Visibility.Visible, win.DetailContentPanel.Visibility);
                    Assert.Equal(Visibility.Collapsed, win.DetailDescriptionSection.Visibility);
                    Assert.Equal(Visibility.Visible, win.DetailSourcesSection.Visibility);
                    win.SourcesList.UpdateLayout();
                    var lbi = win.SourcesList.ItemContainerGenerator.ContainerFromIndex(0) as ListBoxItem;
                    Assert.NotNull(lbi);
                    var srcBtns = new List<Button>();
                    CollectVisualDescendants(lbi!, srcBtns);
                    Assert.NotEmpty(srcBtns);
                    var idxThemeAsm = typeof(IdeviceIndex.MainWindow).Assembly;
                    Assert.All(srcBtns, b => Assert.Equal(10.0, GetAttachedThemeValue<double>(b, idxThemeAsm, "IconSizeProperty")));

                    // 5. 清空选中后再次隐藏右下角详情内容
                    win.ResultsGrid.SelectedItem = null;
                    PumpUntil(() => win.DetailContentPanel.Visibility == Visibility.Collapsed);
                    Assert.Equal(Visibility.Collapsed, win.DetailContentPanel.Visibility);
                }
                finally
                {
                    CloseWindowAndPump(win);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait(TestContext.Current.CancellationToken);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public async Task Batch4_LibraryRowCaching_LazyToolTip_OperationOverlay_And_EnumRootProgress()
    {
        using var ws = new TestWorkspace("batch4-vm-overlay");
        var cli = new FakeCliRunner();
        var afc = new FakeAfcHelper();

        // 1. LibraryRow 字符串缓存零重复分配 & 状态预解析
        var r = new LibraryRow
        {
            Id = 10,
            IsGroup = false,
            Name = "Game",
            BundleId = "com.test.game",
            Version = "1.2.3",
            MinOs = "6.0",
            AppSize = 2048,
            FileSize = 1024,
            FilePath = @"D:\RootA\Sub\game.ipa",
            RootPath = @"D:\RootA",
            RootLabel = "Root1",
            OriginKind = "decrypted",
            ParseState = ParseStates.Ok,
            IsGroupMember = true,
            IsGroupStart = true,
            IsGroupEnd = false,
        };
        Assert.Same(r.FilePathText, r.FilePathText);
        Assert.Same(r.AppSizeText, r.AppSizeText);
        Assert.Same(r.FileSizeText, r.FileSizeText);
        Assert.Same(r.VersionText, r.VersionText);
        Assert.Same(r.MinOsText, r.MinOsText);
        Assert.Same(r.OriginText, r.OriginText);
        Assert.Same(r.StateText, r.StateText);
        Assert.Equal(Visibility.Visible, r.RowHeaderBarVisibility);
        Assert.Equal(Visibility.Collapsed, r.RowHeaderDotVisibility);

        // 2. STA 上下文验证筛选重建启用"操作中..."遮罩，以及扫描枚举按 Rootx (i/N) 报告
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            try
            {
                using var zhScope = Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
                var vm = new MainViewModel(cli, afc, scanRootOverride: ws.Root, uiTimer: new DispatcherUiTimer(), pipeNameOverride: "");
                try
                {
                    // 小资料库（<= 2000 行）直接同步重建，不闪烁"操作中..."遮罩
                    vm.LibraryViewForTest.ReplaceAll([
                        new PackageRow { Id = 1, DisplayName = "Alpha", BundleId = "com.a", FilePath = ws.Full("a1.ipa"), FileName = "a1.ipa", ParseState = ParseStates.Ok },
                        new PackageRow { Id = 2, DisplayName = "Alpha 2", BundleId = "com.a", FilePath = ws.Full("a2.ipa"), FileName = "a2.ipa", ParseState = ParseStates.Ok },
                    ]);

                    vm.LibraryBundleDisplayMode = LibraryBundleDisplayMode.Collapsed;
                    Assert.False(vm.IsOperatingLibrary);
                    Assert.True(vm.IsLibraryInteractive);
                    Assert.False(vm.IsLibraryScanOverlayVisible);

                    // 大资料库（> InteractiveOverlayThreshold）触发异步"操作中..."遮罩并禁用筛选栏
                    var bigRows = new List<PackageRow>(MainViewModel.InteractiveOverlayThreshold + 5);
                    for (var i = 1; i <= MainViewModel.InteractiveOverlayThreshold + 5; i++)
                    {
                        bigRows.Add(new PackageRow
                        {
                            Id = i,
                            DisplayName = $"App {i}",
                            BundleId = $"com.big.{i}",
                            FilePath = ws.Full($"b{i}.ipa"),
                            FileName = $"b{i}.ipa",
                            ParseState = ParseStates.Ok,
                        });
                    }
                    vm.LibraryViewForTest.ReplaceAll(bigRows);

                    vm.LibraryBundleDisplayMode = LibraryBundleDisplayMode.Adjacent;
                    Assert.True(vm.IsOperatingLibrary);
                    Assert.False(vm.IsLibraryInteractive);
                    Assert.False(vm.IsLibraryFilterInteractive);
                    Assert.True(vm.IsLibraryScanOverlayVisible);
                    Assert.False(vm.IsScanningLibrary);
                    Assert.Equal("操作中...", vm.OverlayProgressText);

                    PumpUntil(() => !vm.IsOperatingLibrary, maxMs: 5000);
                    Assert.False(vm.IsOperatingLibrary);
                    Assert.True(vm.IsLibraryInteractive);
                    Assert.False(vm.IsLibraryScanOverlayVisible);
                }
                finally
                {
                    PumpUntilCompleted(vm.ShutdownAsync());
                }

                // 测试懒加载 ToolTip 列（BuildColumn 不绑 ToolTipProperty 表达式，悬停 ToolTipOpening 时才写值）
                var unhandledErrors = new List<string>();
                void OnUnhandledError(string message) => unhandledErrors.Add(message);
                App.UnhandledErrorReported += OnUnhandledError;
                var guiWin = new MainWindow(cli, afc, scanRootOverride: ws.Root)
                {
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                    ShowInTaskbar = false,
                };
                var guiVm = (MainViewModel)guiWin.DataContext;
                try
                {
                    guiWin.Show();
                    PumpUntil(
                        () => unhandledErrors.Count > 0 ||
                              guiWin.LibraryGrid.Columns.Any(c => Equals(c.SortMemberPath, LibraryColumns.FilePath)),
                        maxMs: 8000);
                    Assert.Empty(unhandledErrors);
                    var pathCol = Assert.IsType<DataGridTextColumn>(
                        guiWin.LibraryGrid.Columns.First(c => Equals(c.SortMemberPath, LibraryColumns.FilePath)));
                    Assert.Null(guiWin.LibraryGrid.ToolTip);
                    var cellStyle = Assert.IsType<Style>(guiWin.FindResource("LibraryCellStyle"));
                    Assert.Contains(cellStyle.Setters.OfType<Setter>(),
                        s => s.Property == FrameworkElement.ToolTipProperty && Equals(s.Value, ""));
                    Assert.Contains(cellStyle.Setters.OfType<EventSetter>(),
                        s => s.Event == FrameworkElement.ToolTipOpeningEvent);
                    var extractorField = typeof(IdeviceGui.Views.MainWindow)
                        .GetField("LazyToolTipExtractorProperty", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
                    Assert.NotNull(extractorField);
                    var extractorProp = Assert.IsType<DependencyProperty>(extractorField!.GetValue(null));
                    var extractor = Assert.IsAssignableFrom<Func<IdeviceGui.ViewModels.Library.LibraryRow, string?>>(pathCol.GetValue(extractorProp));
                    Assert.Equal(@"D:\RootA\Sub\game.ipa", extractor(r));

                    // P2-3: 列重建中途抛出异常时必须保持原有可用列，不能退化成 0 列空表
                    var prevColumns = guiWin.LibraryGrid.Columns.ToArray();
                    Assert.NotEmpty(prevColumns);
                    guiWin.ApplyLibraryColumns(
                        LibraryColumns.DefaultStates,
                        static key => key == LibraryColumns.FilePath
                            ? throw new InvalidOperationException("mock column build failure")
                            : new DataGridTextColumn { Header = key, SortMemberPath = key });
                    Assert.Single(unhandledErrors);
                    Assert.Equal(prevColumns.Length, guiWin.LibraryGrid.Columns.Count);
                    for (var i = 0; i < prevColumns.Length; i++)
                        Assert.Same(prevColumns[i], guiWin.LibraryGrid.Columns[i]);
                }
                finally
                {
                    App.UnhandledErrorReported -= OnUnhandledError;
                    CloseWindowAndPump(guiWin);
                    guiVm.DetachAppEvents();
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait(TestContext.Current.CancellationToken);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();

        // 3. 验证扫描进度："正在枚举 Root1 (1/1)…" 在 Total==0 时也生效
        await Task.Yield();
        using var zhCheck = Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
        Assert.Equal("正在枚举 Root1 (1/3)…", Strings.Format(nameof(Strings.Main_Scan_ProgressEnumeratingFormat), "Root1", 1, 3));
    }

    private static T GetAttachedThemeValue<T>(DependencyObject target, System.Reflection.Assembly themeAsm, string propertyFieldName)
    {
        var type = themeAsm.GetType("IdeviceShared.ThemeEffects") ?? typeof(IdeviceShared.ThemeEffects);
        var dp = (DependencyProperty)type.GetField(propertyFieldName)!.GetValue(null)!;
        return (T)target.GetValue(dp);
    }

    private static void SetAttachedThemeValue(DependencyObject target, System.Reflection.Assembly themeAsm, string propertyFieldName, object value)
    {
        var type = themeAsm.GetType("IdeviceShared.ThemeEffects") ?? typeof(IdeviceShared.ThemeEffects);
        var dp = (DependencyProperty)type.GetField(propertyFieldName)!.GetValue(null)!;
        target.SetValue(dp, value);
    }

    private static bool IsVisualDescendantOf(DependencyObject ancestor, DependencyObject candidate)
    {
        var cur = VisualTreeHelper.GetParent(candidate);
        while (cur is not null)
        {
            if (ReferenceEquals(cur, ancestor)) return true;
            cur = VisualTreeHelper.GetParent(cur);
        }
        return false;
    }

    private static string CreateTestIndexDbWithAndWithoutDescriptions(TestWorkspace ws)
    {
        var dbPath = ws.Full("index.db");
        using var conn = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={dbPath}");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE meta (key TEXT PRIMARY KEY, value TEXT);
            CREATE TABLE entries (
                id TEXT PRIMARY KEY,
                bundle_id TEXT NOT NULL,
                bundle_lower TEXT NOT NULL,
                title TEXT,
                version TEXT,
                min_os TEXT,
                min_os_num INTEGER,
                size INTEGER,
                size_exact INTEGER,
                device_mask INTEGER,
                icon TEXT,
                category TEXT,
                subgenre TEXT,
                developer TEXT
            );
            CREATE TABLE sources (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                entry_id TEXT NOT NULL,
                source_id TEXT,
                url TEXT NOT NULL,
                page TEXT,
                size INTEGER,
                sha256 TEXT
            );
            CREATE TABLE descriptions (
                entry_id TEXT NOT NULL,
                lang TEXT NOT NULL,
                text TEXT NOT NULL
            );
            INSERT INTO meta VALUES ('schema_version', '1');
            INSERT INTO entries (id, bundle_id, bundle_lower, title, version, min_os, min_os_num, size, size_exact, device_mask, icon, category, subgenre, developer)
            VALUES ('pkg-nodesc', 'com.test.nodesc', 'com.test.nodesc', 'NoDescApp', '1.0', '6.0', 60000, 1024, 1, 2, '', 'Games', '', 'Dev');
            INSERT INTO sources (entry_id, source_id, url, page, size, sha256)
            VALUES ('pkg-nodesc', 'src1', 'https://example.com/app.ipa', '', 1024, NULL);
            """;
        cmd.ExecuteNonQuery();
        return dbPath;
    }

    private static void PumpUntil(Func<bool> condition, int maxMs = 15000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.ElapsedMilliseconds < maxMs)
            PumpDispatcher(TimeSpan.FromMilliseconds(30));
    }

    private static void PumpDispatcher(TimeSpan duration)
    {
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
        {
            Interval = duration,
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        System.Windows.Threading.Dispatcher.PushFrame(frame);
    }

    private static void PumpUntilCompleted(Task task, int timeoutMs = 15_000)
    {
        if (task.IsCompleted)
        {
            task.GetAwaiter().GetResult();
            return;
        }

        var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        var frame = new System.Windows.Threading.DispatcherFrame();
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(timeoutMs),
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        _ = task.ContinueWith(
            _ => dispatcher.BeginInvoke(() => frame.Continue = false),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        timer.Start();
        if (!task.IsCompleted)
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        timer.Stop();
        task.GetAwaiter().GetResult();
    }

    private static void CloseWindowAndPump(Window window)
    {
        var isClosed = false;
        var frame = new System.Windows.Threading.DispatcherFrame();
        window.Closed += (_, _) =>
        {
            isClosed = true;
            frame.Continue = false;
        };
        window.Close();
        if (isClosed) return;

        var timeout = new System.Windows.Threading.DispatcherTimer(
            System.Windows.Threading.DispatcherPriority.Background,
            System.Windows.Threading.Dispatcher.CurrentDispatcher)
        {
            Interval = TimeSpan.FromSeconds(15),
        };
        timeout.Tick += (_, _) =>
        {
            timeout.Stop();
            frame.Continue = false;
        };
        timeout.Start();
        try
        {
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }
        finally
        {
            timeout.Stop();
        }
        Assert.True(isClosed, $"Window {window.GetType().Name} did not fire Closed within 15s.");
    }

    private static void CollectVisualDescendants<T>(DependencyObject root, List<T> results) where T : DependencyObject
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) results.Add(match);
            CollectVisualDescendants(child, results);
        }
    }

    [Fact]
    public void Batch5_ScrollPerf_PaginationThreshold_AddRange_And_ThemeRefresh_Hold()
    {
        // 1. BulkObservableCollection.AddRange 单次 Reset 通知
        var bulk = new IdeviceShared.BulkObservableCollection<int>();
        var events = new List<System.Collections.Specialized.NotifyCollectionChangedAction>();
        bulk.CollectionChanged += (_, e) => events.Add(e.Action);
        bulk.AddRange([1, 2, 3, 4]);
        Assert.Equal([1, 2, 3, 4], bulk);
        Assert.Single(events);
        Assert.Equal(System.Collections.Specialized.NotifyCollectionChangedAction.Reset, events[0]);

        // 2. Index 触底分页阈值按 ScrollUnit 正确区分像素与行数
        Assert.Equal(48.0, IdeviceIndex.MainWindow.GetBottomLoadThreshold(ScrollUnit.Pixel));
        Assert.Equal(2.0, IdeviceIndex.MainWindow.GetBottomLoadThreshold(ScrollUnit.Item));

        // 3. P2-主题-1：LibraryRow / IndexRow 主题切换通知与 ScrollBar 亚像素防截断
        var libRow = new LibraryRow { Id = 1, BundleId = "com.test.theme", Name = "ThemeTest" };
        var libProps = new List<string>();
        libRow.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) libProps.Add(e.PropertyName);
        };
        libRow.RefreshThemeAppearance();
        Assert.Contains(nameof(LibraryRow.EffectiveRowForeground), libProps);
        Assert.Contains(nameof(LibraryRow.EffectiveRowBackground), libProps);
        Assert.Contains(nameof(LibraryRow.EffectiveInstalledCellBrush), libProps);

        var idxRow = new IdeviceIndex.IndexRow { Id = "1", BundleId = "com.test.theme", Title = "ThemeTest" };
        var idxProps = new List<string>();
        idxRow.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is not null) idxProps.Add(e.PropertyName);
        };
        idxRow.RefreshThemeAppearance();
        Assert.Contains(nameof(IdeviceIndex.IndexRow.EffectiveRowForeground), idxProps);
        Assert.Contains(nameof(IdeviceIndex.IndexRow.EffectiveRowBackground), idxProps);

        // 4. ScrollBar 模板在 STA 下校验不启用 UseLayoutRounding 且可正常渲染；DataGridRow 前景向下继承生效
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new System.Windows.Threading.DispatcherSynchronizationContext(dispatcher));
            try
            {
                using var ws = new TestWorkspace("batch5-scroll-perf");
                var prevData = Environment.GetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar);
                Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, ws.Full("data"));
                try
                {
                    var cli = new FakeCliRunner();
                    var afc = new FakeAfcHelper();
                    var guiWin = new MainWindow(cli, afc, scanRootOverride: ws.Root)
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };
                    var guiVm = (MainViewModel)guiWin.DataContext;
                    var uncachedRow = new LibraryRow { Id = 99, BundleId = "com.test.icon", Name = "IconTest", IconKey = "k-cached" };
                    Assert.False(guiVm.TryAssignCachedIcon(uncachedRow));
                    Assert.Null(uncachedRow.Icon);
                    var sampleBmp = new System.Windows.Media.Imaging.BitmapImage();
                    guiVm.PutCachedIcon("k-cached", sampleBmp);
                    Assert.True(guiVm.TryAssignCachedIcon(uncachedRow));
                    Assert.Same(sampleBmp, uncachedRow.Icon);
                    Assert.Equal(2048, IdeviceGui.Services.Imaging.IconMemoryCache.DefaultMaxMb);
                    Assert.Null(IdeviceGui.Services.Imaging.IconImageLoader.Load(ws.Full("missing-data"), "nonexistent-key"));

                    // Icons.LoadWhileDragging 默认开启，支持草稿克隆/重置与热更新
                    Assert.True(guiVm.IconLoadWhileDragging);
                    var draft = guiVm.CaptureSettings();
                    Assert.True(draft.IconLoadWhileDragging);
                    draft.IconLoadWhileDragging = false;
                    var clonedDraft = draft.Clone();
                    Assert.False(clonedDraft.IconLoadWhileDragging);
                    guiVm.ApplySettings(draft, persist: false);
                    Assert.False(guiVm.IconLoadWhileDragging);
                    draft.ResetGroup(SettingsGroup.Icons);
                    Assert.True(draft.IconLoadWhileDragging);
                    guiVm.ApplySettings(draft, persist: false);
                    Assert.True(guiVm.IconLoadWhileDragging);

                    var idxCfgPath = ws.Full("idx-drag-settings.json");
                    Assert.True(IdeviceIndex.IndexerSettings.LoadStartupSnapshot(idxCfgPath, ws.Root).LoadIconsWhileDragging);
                    var idxDraft = IdeviceIndex.IndexSettingsDraft.Load(idxCfgPath, ws.Root);
                    idxDraft.LoadIconsWhileDragging = false;
                    idxDraft.Save(idxCfgPath, ws.Root);
                    Assert.False(IdeviceIndex.IndexerSettings.LoadStartupSnapshot(idxCfgPath, ws.Root).LoadIconsWhileDragging);
                    idxDraft = IdeviceIndex.IndexSettingsDraft.Load(idxCfgPath, ws.Root);
                    Assert.False(idxDraft.LoadIconsWhileDragging);
                    idxDraft.ResetGroup(IdeviceIndex.IndexSettingsGroup.General, ws.Root);
                    Assert.True(idxDraft.LoadIconsWhileDragging);
                    idxDraft.Save(idxCfgPath, ws.Root);
                    Assert.True(IdeviceIndex.IndexerSettings.LoadStartupSnapshot(idxCfgPath, ws.Root).LoadIconsWhileDragging);

                    try
                    {
                        guiWin.Show();
                        PumpUntil(
                            () => guiWin.LibraryGrid.Columns.Any(c => Equals(c.SortMemberPath, LibraryColumns.FilePath)),
                            maxMs: 5000);
                        var cacheLen = VirtualizingPanel.GetCacheLength(guiWin.LibraryGrid);
                        Assert.Equal(2.0, cacheLen.CacheBeforeViewport);
                        Assert.Equal(4.0, cacheLen.CacheAfterViewport);
                        Assert.Equal(VirtualizationCacheLengthUnit.Item, VirtualizingPanel.GetCacheLengthUnit(guiWin.LibraryGrid));
                        Assert.True(ScrollViewer.GetIsDeferredScrollingEnabled(guiWin.LibraryGrid));
                        draft.HighPerformanceScrolling = false;
                        guiVm.ApplySettings(draft, persist: false);
                        var fallbackCacheLen = VirtualizingPanel.GetCacheLength(guiWin.LibraryGrid);
                        Assert.Equal(20.0, fallbackCacheLen.CacheBeforeViewport);
                        Assert.Equal(40.0, fallbackCacheLen.CacheAfterViewport);
                        Assert.False(ScrollViewer.GetIsDeferredScrollingEnabled(guiWin.LibraryGrid));
                        draft.HighPerformanceScrolling = true;
                        guiVm.ApplySettings(draft, persist: false);
                        var scrollBars = new List<System.Windows.Controls.Primitives.ScrollBar>();
                        CollectVisualDescendants(guiWin.LibraryGrid, scrollBars);
                        Assert.NotEmpty(scrollBars);
                        var sb = Assert.Single(scrollBars, s => s.Orientation == Orientation.Vertical);
                        sb.ApplyTemplate();
                        var rootGrid = sb.Template.FindName("Root", sb) as Grid;
                        Assert.NotNull(rootGrid);
                        Assert.False(rootGrid!.UseLayoutRounding);

                        var hsb = scrollBars.FirstOrDefault(s => s.Orientation == Orientation.Horizontal);
                        if (hsb is not null)
                        {
                            hsb.ApplyTemplate();
                            var hRoot = hsb.Template.FindName("Root", hsb) as Grid;
                            Assert.NotNull(hRoot);
                            Assert.False(hRoot!.UseLayoutRounding);

                            // 回归：横向拖动在 DragStarted 关闭延迟滚动后不得被 DragDelta 用旧 hsb.Value 回写锁死在起点。
                            var scrollViewers = new List<ScrollViewer>();
                            CollectVisualDescendants(guiWin.LibraryGrid, scrollViewers);
                            Assert.NotEmpty(scrollViewers);
                            var innerSv = scrollViewers[0];
                            Assert.True(innerSv.IsDeferredScrollingEnabled);
                            if (hsb.Template.FindName("PART_Track", hsb) is System.Windows.Controls.Primitives.Track hTrack
                                && hTrack.Thumb is not null
                                && innerSv.ScrollableWidth > 20)
                            {
                                var before = innerSv.HorizontalOffset;
                                hTrack.Thumb.RaiseEvent(new System.Windows.Controls.Primitives.DragStartedEventArgs(0, 0));
                                Assert.False(ScrollViewer.GetIsDeferredScrollingEnabled(guiWin.LibraryGrid));
                                hTrack.Thumb.RaiseEvent(new System.Windows.Controls.Primitives.DragDeltaEventArgs(40, 0));
                                guiWin.LibraryGrid.UpdateLayout();
                                Assert.True(innerSv.HorizontalOffset > before,
                                    $"Expected horizontal drag to advance offset past {before}, got {innerSv.HorizontalOffset}");
                                hTrack.Thumb.RaiseEvent(new System.Windows.Controls.Primitives.DragCompletedEventArgs(40, 0, false));
                                Assert.True(ScrollViewer.GetIsDeferredScrollingEnabled(guiWin.LibraryGrid));
                                innerSv.ScrollToHorizontalOffset(before);
                            }
                        }

                        // 卡片容器外层 DockPanel 不得再挂 RoundedClip 几何裁剪，避免整表滚动画蒙版
                        DependencyObject? cur = VisualTreeHelper.GetParent(guiWin.LibraryGrid);
                        while (cur is not null)
                        {
                            if (cur is UIElement ue)
                                Assert.Null(ue.Clip);
                            cur = VisualTreeHelper.GetParent(cur);
                        }

                        var guiSettingsWin = new SettingsWindow(guiVm, guiWin)
                        {
                            Left = -32000,
                            Top = -32000,
                            ShowActivated = false,
                            ShowInTaskbar = false,
                        };
                        try
                        {
                            guiSettingsWin.Show();
                            var dragIconCheck = Assert.IsType<CheckBox>(guiSettingsWin.FindName("IconLoadWhileDraggingCheck"));
                            Assert.True(dragIconCheck.IsChecked == true);
                            var highPerfCheck = Assert.IsType<CheckBox>(guiSettingsWin.FindName("HighPerformanceScrollingCheck"));
                            Assert.True(highPerfCheck.IsChecked == true);
                            var showLowIntegrityCheck = Assert.IsType<CheckBox>(guiSettingsWin.FindName("ShowLowIntegrityWarningCheck"));
                            Assert.True(showLowIntegrityCheck.IsChecked == true);
                        }
                        finally
                        {
                            CloseWindowAndPump(guiSettingsWin);
                        }

                        // 5. IdeviceIndex 图标路径解析不碰磁盘且拦截越权路径/非法后缀
                        var idxDbPath = CreateTestIndexDbWithAndWithoutDescriptions(ws);
                        var idxWin = new IdeviceIndex.MainWindow(idxDbPath)
                        {
                            Left = -32000,
                            Top = -32000,
                            ShowActivated = false,
                            ShowInTaskbar = false,
                        };
                        var idxSettingsWin = new IdeviceIndex.SettingsWindow(settingsPath: idxCfgPath, programDir: ws.Root)
                        {
                            Left = -32000,
                            Top = -32000,
                            ShowActivated = false,
                            ShowInTaskbar = false,
                        };
                        try
                        {
                            idxWin.Show();
                            idxSettingsWin.Show();
                            var idxDragCheck = Assert.IsType<CheckBox>(idxSettingsWin.FindName("LoadIconsWhileDraggingCheck"));
                            Assert.True(idxDragCheck.IsChecked == true);
                            PumpUntil(() => idxWin.ResolveIconCandidatePath(@"icons\nonexistent-yet.png") is not null, 3000);
                            var resolved = idxWin.ResolveIconCandidatePath(@"icons\nonexistent-yet.png");
                            Assert.NotNull(resolved);
                            Assert.EndsWith("nonexistent-yet.png", resolved, StringComparison.OrdinalIgnoreCase);
                            Assert.Null(idxWin.ResolveIconCandidatePath(@"..\secret.png"));
                            Assert.Null(idxWin.ResolveIconCandidatePath(@"icons\evil.exe"));
                        }
                        finally
                        {
                            CloseWindowAndPump(idxSettingsWin);
                            CloseWindowAndPump(idxWin);
                        }
                    }
                    finally
                    {
                        CloseWindowAndPump(guiWin);
                        guiVm.DetachAppEvents();
                    }
                }
                finally
                {
                    Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, prevData);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait(TestContext.Current.CancellationToken);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void GroupFilterCombo_ManageGroups_OpensDialog_EvenWithEmptyGroupAndPopupFocusReturn()
    {
        using var ws = new TestWorkspace("group-combo-manage");
        var dataDir = ws.Full("data");
        System.IO.Directory.CreateDirectory(dataDir);
        System.IO.File.WriteAllText(
            System.IO.Path.Combine(dataDir, "groups.json"),
            """{"version":1,"groups":[{"name":"1","members":[]}]}""");

        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(
                    System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                using var _ = Strings.UseCultureScope(CultureInfo.GetCultureInfo("zh-CN"));
                var prevData = Environment.GetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar);
                Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, dataDir);
                try
                {
                    var win = new MainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root)
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };
                    var vm = (MainViewModel)win.DataContext;
                    try
                    {
                        win.Show();
                        PumpUntil(() => vm.GroupComboOptions.Any(o => string.Equals(o.Name, "1", StringComparison.Ordinal)), 4000);

                        var combo = Assert.IsType<ComboBox>(win.FindName("GroupFilterCombo"));
                        Assert.True(combo.IsEnabled);

                        combo.IsDropDownOpen = true;
                        PumpUntil(() => combo.ItemContainerGenerator.ContainerFromIndex(1) is ComboBoxItem, 3000);

                        var emptyItem = Assert.IsType<ComboBoxItem>(combo.ItemContainerGenerator.ContainerFromIndex(1));
                        Assert.False(emptyItem.IsEnabled);

                        var manageIndex = vm.GroupComboOptions.Count - 1;
                        var manageItem = Assert.IsType<ComboBoxItem>(combo.ItemContainerGenerator.ContainerFromIndex(manageIndex));
                        Assert.True(manageItem.IsEnabled);

                        // 模拟鼠标在下拉弹窗内点中「管理分组…」：ComboBoxItem 先拿焦点，随后 Close() 把焦点交还 ComboBox 冒泡 LostKeyboardFocus
                        manageItem.Focus();
                        PumpDispatcher(TimeSpan.FromMilliseconds(30));

                        var notifyMouseUp = typeof(ComboBox).GetMethod(
                            "NotifyComboBoxItemMouseUp",
                            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;

                        List<string>? capturedGroups = null;
                        var openedCount = 0;
                        var closeDialogTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.ApplicationIdle)
                        {
                            Interval = TimeSpan.FromMilliseconds(50),
                        };
                        closeDialogTimer.Tick += (_, _) =>
                        {
                            var dlg = win.OwnedWindows.OfType<GroupManagerWindow>().FirstOrDefault();
                            if (dlg is null) return;
                            openedCount++;
                            capturedGroups = dlg.Groups.ToList();
                            dlg.Close();
                        };
                        closeDialogTimer.Start();

                        try
                        {
                            notifyMouseUp.Invoke(combo, new object[] { manageItem });
                            PumpUntil(() => openedCount >= 1, 3000);
                            Assert.Equal(1, openedCount);
                            Assert.NotNull(capturedGroups);
                            Assert.Contains("1", capturedGroups!);
                            Assert.Equal(Strings.Main_Group_All, vm.ActiveGroupName);
                            var selectedOption = Assert.IsType<MainViewModel.GroupFilterOption>(combo.SelectedItem);
                            Assert.Equal(Strings.Main_Group_All, selectedOption.Name);

                            // 验证下拉框展开态按 Escape 取消不触发管理弹窗，且选回原分组
                            combo.IsDropDownOpen = true;
                            PumpDispatcher(TimeSpan.FromMilliseconds(60));
                            var previewKeyDown = typeof(MainWindow).GetMethod(
                                "OnGroupFilterPreviewKeyDown",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                            previewKeyDown.Invoke(win, new object[]
                            {
                                combo,
                                new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(win)!, 0, Key.Down),
                            });
                            combo.SelectedIndex = manageIndex;
                            previewKeyDown.Invoke(win, new object[]
                            {
                                combo,
                                new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(win)!, 0, Key.Escape),
                            });
                            combo.IsDropDownOpen = false;
                            PumpDispatcher(TimeSpan.FromMilliseconds(120));
                            Assert.Equal(1, openedCount);
                            Assert.Equal(Strings.Main_Group_All, Assert.IsType<MainViewModel.GroupFilterOption>(combo.SelectedItem).Name);

                            // 验证下拉框展开态高亮「管理分组…」后按 Enter 可正常打开管理弹窗
                            combo.IsDropDownOpen = true;
                            PumpDispatcher(TimeSpan.FromMilliseconds(60));
                            previewKeyDown.Invoke(win, new object[]
                            {
                                combo,
                                new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(win)!, 0, Key.Down),
                            });
                            combo.SelectedIndex = manageIndex;
                            previewKeyDown.Invoke(win, new object[]
                            {
                                combo,
                                new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(win)!, 0, Key.Enter),
                            });
                            combo.IsDropDownOpen = false;
                            PumpUntil(() => openedCount >= 2, 3000);
                            Assert.Equal(2, openedCount);
                        }
                        finally
                        {
                            closeDialogTimer.Stop();
                        }
                    }
                    finally
                    {
                        CloseWindowAndPump(win);
                        vm.DetachAppEvents();
                    }
                }
                finally
                {
                    Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, prevData);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait(TestContext.Current.CancellationToken);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void SelectedRow_TextForegroundRemainsDarkInFluentLight_AndShellOpenerHelpersRoundTrip()
    {
        var guiShellType = typeof(MainWindow).Assembly.GetType("IdeviceShared.ShellFolderOpener")!;
        var idxShellType = typeof(IdeviceIndex.MainWindow).Assembly.GetType("IdeviceShared.ShellFolderOpener")!;
        Assert.NotNull(guiShellType);
        Assert.NotNull(idxShellType);

        var flags = System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
        var quoteArg = guiShellType.GetMethod("QuoteArg", flags)!;
        var buildArgs = guiShellType.GetMethod("BuildRevealArguments", flags)!;
        var tryExtract = guiShellType.GetMethod("TryExtractPathArg", flags)!;
        Assert.Null(guiShellType.GetMethod("TryRevealElevated", flags));
        Assert.Null(idxShellType.GetMethod("TryRevealElevated", flags));

        Assert.Equal("\"C:\\a b\\\\\"", quoteArg.Invoke(null, new object[] { @"C:\a b\" }));
        Assert.Equal(
            "--reveal-path \"D:\\dir with space\\app.ipa\"",
            buildArgs.Invoke(null, new object[] { "--reveal-path", @"D:\dir with space\app.ipa" }));
        Assert.Equal(
            @"C:\Games\a b\test.ipa",
            tryExtract.Invoke(null, new object[] { new[] { "--other", "x", "--reveal-path", @"C:\Games\a b\test.ipa" }, "--reveal-path" }));
        Assert.Null(tryExtract.Invoke(null, new object[] { new[] { "--reveal-path" }, "--reveal-path" }));

        using var ws = new TestWorkspace("selected-row-foreground");
        ws.AddIpa("iPool_HD_Deluxe.ipa", "com.test.ipool", displayName: "iPool HD Deluxe");
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(
                    System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                var prevData = Environment.GetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar);
                Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, ws.Full("data"));
                try
                {
                    var guiWin = new MainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root)
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };
                    var guiVm = (MainViewModel)guiWin.DataContext;

                    var idxDbPath = CreateTestIndexDbWithAndWithoutDescriptions(ws);
                    var idxWin = new IdeviceIndex.MainWindow(idxDbPath)
                    {
                        Left = -32000,
                        Top = -32000,
                        ShowActivated = false,
                        ShowInTaskbar = false,
                    };

                    try
                    {
                        IdeviceGui.Views.AppTheme.EnsureForWindow(
                            guiWin,
                            new IdeviceGui.Views.ThemeConfig(
                                IdeviceGui.Views.ThemeConfig.StyleFluent,
                                IdeviceGui.Views.ThemeConfig.ColorLight,
                                false,
                                false));
                        guiWin.Show();
                        PumpUntil(() => guiVm.LibraryRows.Any(r => !r.IsGroup && r.Name == "iPool HD Deluxe"), 4000);
                        guiWin.LibraryGrid.SelectedIndex = 0;
                        PumpUntil(() =>
                        {
                            guiWin.LibraryGrid.UpdateLayout();
                            return guiWin.LibraryGrid.ItemContainerGenerator.ContainerFromIndex(0) is DataGridRow;
                        }, 3000);

                        var libRowContainer = Assert.IsType<DataGridRow>(
                            guiWin.LibraryGrid.ItemContainerGenerator.ContainerFromIndex(0));
                        var libTextBlocks = new List<TextBlock>();
                        CollectVisualDescendants(libRowContainer, libTextBlocks);
                        var nameTextBlock = libTextBlocks.First(tb => tb.Text == "iPool HD Deluxe");
                        var libFg = Assert.IsType<SolidColorBrush>(nameTextBlock.Foreground);
                        Assert.NotEqual(Colors.White, libFg.Color);
                        Assert.Equal(Color.FromRgb(0x1E, 0x22, 0x29), libFg.Color);

                        IdeviceIndex.AppTheme.EnsureForWindow(
                            idxWin,
                            new IdeviceIndex.ThemeConfig(
                                IdeviceIndex.ThemeConfig.StyleFluent,
                                IdeviceIndex.ThemeConfig.ColorLight,
                                false,
                                false));
                        idxWin.Show();
                        PumpUntil(() => idxWin.ResultsGrid.Items.Count > 0, 3000);
                        idxWin.ResultsGrid.SelectedIndex = 0;
                        PumpUntil(() =>
                        {
                            idxWin.ResultsGrid.UpdateLayout();
                            return idxWin.ResultsGrid.ItemContainerGenerator.ContainerFromIndex(0) is DataGridRow;
                        }, 3000);

                        var idxRowContainer = Assert.IsType<DataGridRow>(
                            idxWin.ResultsGrid.ItemContainerGenerator.ContainerFromIndex(0));
                        var idxTextBlocks = new List<TextBlock>();
                        CollectVisualDescendants(idxRowContainer, idxTextBlocks);
                        Assert.NotEmpty(idxTextBlocks);
                        var idxNonEmpty = idxTextBlocks.First(tb => !string.IsNullOrWhiteSpace(tb.Text));
                        var idxFg = Assert.IsType<SolidColorBrush>(idxNonEmpty.Foreground);
                        Assert.NotEqual(Colors.White, idxFg.Color);
                        Assert.Equal(Color.FromRgb(0x1E, 0x22, 0x29), idxFg.Color);
                    }
                    finally
                    {
                        CloseWindowAndPump(idxWin);
                        CloseWindowAndPump(guiWin);
                        guiVm.DetachAppEvents();
                    }
                }
                finally
                {
                    Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, prevData);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait(TestContext.Current.CancellationToken);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    [Fact]
    public void QueueItemProgress_SharedHelperAndVisualTemplate_WorkAcrossBothAppsAndThemes()
    {
        // 1. IdeviceGui JobViewModel progress state transitions (transfer vs install vs paused)
        var installItem = new IdeviceGui.Services.QueueItem
        {
            Udid = "0000-test",
            Kind = IdeviceGui.Services.JobKind.Install,
            BundleId = "com.test.demo",
            FilePath = @"C:\fake\demo.ipa",
            ExpectedUncompressedBytes = 1024,
        };
        var guiJob = new IdeviceGui.ViewModels.JobViewModel(installItem, "iPhone 5");
        Assert.False(guiJob.HasQueueProgress);

        guiJob.Status = IdeviceGui.Services.QueueStatus.SpaceCheck;
        Assert.False(guiJob.HasQueueProgress);

        guiJob.Status = IdeviceGui.Services.QueueStatus.Installing;
        Assert.True(guiJob.HasQueueProgress);
        Assert.True(guiJob.IsQueueProgressIndeterminate);
        Assert.False(guiJob.IsQueueProgressPaused);
        Assert.Equal(0d, guiJob.QueueProgressRatio);

        guiJob.Percent = 45d;
        Assert.True(guiJob.HasQueueProgress);
        Assert.False(guiJob.IsQueueProgressIndeterminate);
        Assert.False(guiJob.IsQueueProgressPaused);
        Assert.Equal(0.45d, guiJob.QueueProgressRatio, 3);

        guiJob.Status = IdeviceGui.Services.QueueStatus.Paused;
        Assert.True(guiJob.HasQueueProgress);
        Assert.False(guiJob.IsQueueProgressIndeterminate);
        Assert.True(guiJob.IsQueueProgressPaused);
        Assert.Equal(0.45d, guiJob.QueueProgressRatio, 3);

        guiJob.Status = IdeviceGui.Services.QueueStatus.Installing;
        guiJob.NoteInstallStarted();
        guiJob.InstallPercent = 20d;
        Assert.True(guiJob.HasQueueProgress);
        Assert.True(guiJob.IsQueueProgressIndeterminate);
        Assert.False(guiJob.IsQueueProgressPaused);
        Assert.Equal(0d, guiJob.QueueProgressRatio);

        guiJob.Status = IdeviceGui.Services.QueueStatus.Done;
        Assert.False(guiJob.HasQueueProgress);

        // 2. IdeviceIndex DownloadJobRow progress state transitions
        var idxEntity = new IdeviceIndex.IndexRow
        {
            Id = "e1",
            BundleId = "com.test.demo",
            Title = "Demo",
            Version = "1.0",
        };
        var idxJob = new IdeviceIndex.DownloadJobRow(
            idxEntity,
            IdeviceIndex.DownloadQueueColumns.OrderedVisible(IdeviceIndex.DownloadQueueColumns.Default));
        Assert.False(idxJob.HasQueueProgress);

        idxJob.Status = IdeviceIndex.DownloadJobStatus.Downloading;
        Assert.True(idxJob.HasQueueProgress);
        Assert.True(idxJob.IsQueueProgressIndeterminate);
        Assert.False(idxJob.IsQueueProgressPaused);
        Assert.Equal(0d, idxJob.QueueProgressRatio);

        idxJob.Percent = 62.5d;
        Assert.True(idxJob.HasQueueProgress);
        Assert.False(idxJob.IsQueueProgressIndeterminate);
        Assert.False(idxJob.IsQueueProgressPaused);
        Assert.Equal(0.625d, idxJob.QueueProgressRatio, 3);

        idxJob.Status = IdeviceIndex.DownloadJobStatus.Paused;
        Assert.True(idxJob.HasQueueProgress);
        Assert.False(idxJob.IsQueueProgressIndeterminate);
        Assert.True(idxJob.IsQueueProgressPaused);
        Assert.Equal(0.625d, idxJob.QueueProgressRatio, 3);

        idxJob.Status = IdeviceIndex.DownloadJobStatus.Verifying;
        Assert.False(idxJob.HasQueueProgress);

        idxJob.Status = IdeviceIndex.DownloadJobStatus.Succeeded;
        Assert.False(idxJob.HasQueueProgress);

        // 3. Real STA visual tree & Storyboard verification in Fluent theme
        using var ws = new TestWorkspace("queue-item-progress-ui");
        var idxDbPath = CreateTestIndexDbWithAndWithoutDescriptions(ws);
        Exception? failure = null;
        using var done = new ManualResetEventSlim(false);
        var thread = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new System.Windows.Threading.DispatcherSynchronizationContext(
                    System.Windows.Threading.Dispatcher.CurrentDispatcher));
            try
            {
                var prevData = Environment.GetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar);
                Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, ws.Full("data"));
                try
                {
                    var styleName = IdeviceGui.Views.ThemeConfig.StyleFluent;
                    var guiWin = new MainWindow(new FakeCliRunner(), new FakeAfcHelper(), scanRootOverride: ws.Root)
                        {
                            Left = -32000,
                            Top = -32000,
                            ShowActivated = false,
                            ShowInTaskbar = false,
                        };
                        var guiVm = (MainViewModel)guiWin.DataContext;
                        var idxWin = new IdeviceIndex.MainWindow(idxDbPath)
                        {
                            Left = -32000,
                            Top = -32000,
                            ShowActivated = false,
                            ShowInTaskbar = false,
                        };
                        try
                        {
                            IdeviceGui.Views.AppTheme.EnsureForWindow(
                                guiWin,
                                new IdeviceGui.Views.ThemeConfig(styleName, IdeviceGui.Views.ThemeConfig.ColorLight, false, false));
                            IdeviceIndex.AppTheme.EnsureForWindow(
                                idxWin,
                                new IdeviceIndex.ThemeConfig(styleName, IdeviceIndex.ThemeConfig.ColorLight, false, false));

                            guiWin.Show();
                            idxWin.Show();

                            // Verify IdeviceGui QueueItemStyle with JobViewModel in Installing transfer (pulse -> 40% -> selected -> paused)
                            var transferItem = new IdeviceGui.Services.QueueItem
                            {
                                Udid = "0000-test",
                                Kind = IdeviceGui.Services.JobKind.Install,
                                BundleId = "com.test.transfer",
                                FilePath = @"C:\fake\transfer.ipa",
                                ExpectedUncompressedBytes = 2048,
                            };
                            var transferJob = new IdeviceGui.ViewModels.JobViewModel(transferItem, "iPhone 5")
                            {
                                Status = IdeviceGui.Services.QueueStatus.Installing,
                            };

                            var guiQueueBox = Assert.IsType<ListBox>(guiWin.FindName("QueueList"));
                            System.Windows.Data.BindingOperations.ClearBinding(guiQueueBox, ItemsControl.ItemsSourceProperty);
                            System.Windows.Data.BindingOperations.ClearBinding(guiQueueBox, System.Windows.Controls.Primitives.Selector.SelectedItemProperty);
                            guiQueueBox.ItemsSource = new[] { transferJob };
                            guiQueueBox.SelectedIndex = 0;
                            PumpUntil(() =>
                            {
                                guiQueueBox.UpdateLayout();
                                return guiQueueBox.ItemContainerGenerator.ContainerFromIndex(0) is ListBoxItem;
                            }, 3000);

                            var guiContainer = Assert.IsType<ListBoxItem>(
                                guiQueueBox.ItemContainerGenerator.ContainerFromIndex(0));
                            guiContainer.ApplyTemplate();
                            Assert.True(guiContainer.IsSelected);

                            var track = Assert.IsType<Border>(guiContainer.Template.FindName("ProgressTrack", guiContainer));
                            var fill = Assert.IsType<Border>(guiContainer.Template.FindName("ProgressFill", guiContainer));
                            var pulse = Assert.IsType<Border>(guiContainer.Template.FindName("PulseFill", guiContainer));
                            var selBorder = Assert.IsType<Border>(guiContainer.Template.FindName("SelectionBorder", guiContainer));

                            // Selected + Percent=0 => PulseFill visible + SelectionBorder visible
                            Assert.Equal(Visibility.Visible, track.Visibility);
                            Assert.Equal(Visibility.Collapsed, fill.Visibility);
                            Assert.Equal(Visibility.Visible, pulse.Visibility);
                            Assert.Equal(Visibility.Visible, selBorder.Visibility);

                            // Transfer Percent=40 => ProgressFill visible with ScaleX=0.4 while still Selected
                            transferJob.Percent = 40d;
                            PumpUntil(() => fill.Visibility == Visibility.Visible, 3000);
                            Assert.Equal(Visibility.Visible, fill.Visibility);
                            Assert.Equal(Visibility.Collapsed, pulse.Visibility);
                            var scale = Assert.IsType<ScaleTransform>(fill.RenderTransform);
                            Assert.Equal(0.4d, scale.ScaleX, 3);
                            Assert.Equal(Visibility.Visible, selBorder.Visibility);

                            // Paused mid-transfer keeps 40% scale and swaps to PausedRowBrush
                            transferJob.Status = IdeviceGui.Services.QueueStatus.Paused;
                            PumpDispatcher(TimeSpan.FromMilliseconds(80));
                            Assert.Equal(Visibility.Visible, track.Visibility);
                            Assert.Equal(Visibility.Visible, fill.Visibility);
                            Assert.Equal(0.4d, scale.ScaleX, 3);
                            Assert.Same(guiWin.FindResource(IdeviceGui.Views.AppTheme.SurfaceCardBrushKey), track.Background);
                            Assert.Same(guiWin.FindResource(IdeviceGui.Views.AppTheme.PausedRowBrushKey), fill.Background);

                            // Verify IdeviceIndex QueueList template renders Downloading pulse -> 55% -> Succeeded collapse
                            var dlJob = new IdeviceIndex.DownloadJobRow(
                                idxEntity,
                                IdeviceIndex.DownloadQueueColumns.OrderedVisible(IdeviceIndex.DownloadQueueColumns.Default))
                            {
                                Status = IdeviceIndex.DownloadJobStatus.Downloading,
                            };
                            idxWin.QueueList.ItemsSource = new[] { dlJob };
                            idxWin.QueueList.SelectedIndex = 0;
                            PumpDispatcher(TimeSpan.FromMilliseconds(120));
                            idxWin.QueueList.UpdateLayout();

                            var idxContainer = Assert.IsType<ListBoxItem>(
                                idxWin.QueueList.ItemContainerGenerator.ContainerFromIndex(0));
                            idxContainer.ApplyTemplate();
                            var idxTrack = Assert.IsType<Border>(idxContainer.Template.FindName("ProgressTrack", idxContainer));
                            var idxFill = Assert.IsType<Border>(idxContainer.Template.FindName("ProgressFill", idxContainer));
                            var idxPulse = Assert.IsType<Border>(idxContainer.Template.FindName("PulseFill", idxContainer));
                            var idxSelBorder = Assert.IsType<Border>(idxContainer.Template.FindName("SelectionBorder", idxContainer));

                            Assert.Equal(Visibility.Visible, idxTrack.Visibility);
                            Assert.Equal(Visibility.Visible, idxPulse.Visibility);
                            Assert.Equal(Visibility.Visible, idxSelBorder.Visibility);

                            dlJob.Percent = 55d;
                            PumpDispatcher(TimeSpan.FromMilliseconds(80));
                            Assert.Equal(Visibility.Visible, idxFill.Visibility);
                            Assert.Equal(Visibility.Collapsed, idxPulse.Visibility);
                            Assert.Equal(0.55d, Assert.IsType<ScaleTransform>(idxFill.RenderTransform).ScaleX, 3);

                            dlJob.Status = IdeviceIndex.DownloadJobStatus.Succeeded;
                            PumpDispatcher(TimeSpan.FromMilliseconds(80));
                            Assert.Equal(Visibility.Collapsed, idxTrack.Visibility);
                            // 2026-12-21：选中态仅保留浅描边（不再叠加底色/左竖条），即使任务已完成仍显示描边直至取消选中
                            Assert.Equal(Visibility.Visible, idxSelBorder.Visibility);
                        }
                        finally
                        {
                            CloseWindowAndPump(idxWin);
                            CloseWindowAndPump(guiWin);
                            guiVm.DetachAppEvents();
                        }
                }
                finally
                {
                    Environment.SetEnvironmentVariable(IdeviceGui.Services.AppPaths.DataDirectoryEnvVar, prevData);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                done.Set();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        done.Wait(TestContext.Current.CancellationToken);
        if (failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }

    private sealed class ImmediateProgress<T> : IProgress<T>
    {
        public List<T> Items { get; } = new();
        public void Report(T value) => Items.Add(value);
    }
}

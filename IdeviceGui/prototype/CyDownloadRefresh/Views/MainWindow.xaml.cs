using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CyDownloadRefresh.Core.Export;
using CyDownloadRefresh.Core.Fetch;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Orchestration;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Core.Ssh;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.Resources;
using CyDownloadRefresh.ViewModels;
using IdeviceShared;
using Microsoft.Win32;

namespace CyDownloadRefresh.Views;

public partial class MainWindow : Window
{
    private static readonly string[] BrowseColumnKeys = ["indicator", "name", "id", "version", "section", "minios", "size", "repo"];
    private static readonly string[] LibraryColumnKeys = ["indicator", "name", "version", "members", "repo", "compatibility", "size", "time"];
    private static readonly string[] DeviceDebColumnKeys = ["lib", "name", "id", "version", "size", "section", "state"];

    private static readonly HashSet<CyFilterColumn> BrowseQuickFilterColumns =
    [
        CyFilterColumn.CacheState,
        CyFilterColumn.Repo,
        CyFilterColumn.Compatibility,
        CyFilterColumn.SizeMb,
    ];

    private static readonly HashSet<CyFilterColumn> LibraryQuickFilterColumns =
    [
        CyFilterColumn.GroupState,
        CyFilterColumn.Repo,
        CyFilterColumn.Compatibility,
        CyFilterColumn.SizeMb,
    ];

    private static readonly IReadOnlyList<(string Label, string Value)> IosQuickPresets =
    [
        ("iOS 4.3", "4.3"),
        ("iOS 5.1.1", "5.1.1"),
        ("iOS 6.1.3", "6.1.3"),
        ("iOS 7.1.2", "7.1.2"),
        ("iOS 8.4", "8.4"),
        ("iOS 9.3.5", "9.3.5"),
        ("iOS 10.3.4", "10.3.4"),
    ];

    private CyDownloadMainViewModel? _vm;
    private readonly CancellationTokenSource _windowCts = new();
    private ContextMenu? _singleBrowseContextMenu;
    private ContextMenu? _multiBrowseContextMenu;
    private PackageItemViewModel? _browseContextRow;
    private PackageItemViewModel? _browseDragCandidateRow;
    private PackageItemViewModel? _browseLastDragRow;
    private Point _browseDragStartPoint;
    private bool _browseDragMoved;
    private ContextMenu? _singleLibraryContextMenu;
    private ContextMenu? _multiLibraryContextMenu;
    private LibraryRowItem? _contextRow;
    private LibraryRowItem? _dragCandidateRow;
    private LibraryRowItem? _lastDragRow;
    private Point _dragStartPoint;
    private bool _dragMoved;
    private bool _targetWasCustomOnDropDown;
    private bool _customTargetHandledInSelection;
    private bool _openingCustomTargetDialog;

    public MainWindow()
    {
        AppTheme.EnsureForWindow(this);
        InitializeComponent();
        _singleBrowseContextMenu = BrowseGrid.ContextMenu;
        _singleLibraryContextMenu = LibraryGrid.ContextMenu;
        if (_singleBrowseContextMenu is not null)
            _singleBrowseContextMenu.Closed += (_, _) => _browseContextRow = null;
        if (_singleLibraryContextMenu is not null)
            _singleLibraryContextMenu.Closed += (_, _) => _contextRow = null;
    }

    internal MainWindow(CyDownloadMainViewModel vm)
    {
        _vm = vm;
        AppTheme.EnsureForWindow(this);
        InitializeComponent();
        _singleBrowseContextMenu = BrowseGrid.ContextMenu;
        _singleLibraryContextMenu = LibraryGrid.ContextMenu;
        if (_singleBrowseContextMenu is not null)
            _singleBrowseContextMenu.Closed += (_, _) => _browseContextRow = null;
        if (_singleLibraryContextMenu is not null)
            _singleLibraryContextMenu.Closed += (_, _) => _contextRow = null;
        BindViewModel(vm);
    }

    private void BindViewModel(CyDownloadMainViewModel vm)
    {
        _vm = vm;
        DataContext = vm;

        if (vm.Settings.WindowWidth >= MinWidth) Width = vm.Settings.WindowWidth;
        if (vm.Settings.WindowHeight >= MinHeight) Height = vm.Settings.WindowHeight;

        if (!string.IsNullOrWhiteSpace(vm.Settings.BrowseColumnLayout))
            CyGridColumns.Apply(BrowseGrid, CyGridColumns.BrowseDefaults, vm.Settings.BrowseColumnLayout);
        else
            RestoreColumnWidths(BrowseGrid, BrowseColumnKeys, vm.Settings.BrowseColumnWidths);

        if (!string.IsNullOrWhiteSpace(vm.Settings.LibraryColumnLayout))
            CyGridColumns.Apply(LibraryGrid, CyGridColumns.LibraryDefaults, vm.Settings.LibraryColumnLayout);
        else
            RestoreColumnWidths(LibraryGrid, LibraryColumnKeys, vm.Settings.LibraryColumnWidths);

        RestoreColumnWidths(DeviceDebGrid, DeviceDebColumnKeys, vm.Settings.DeviceDebColumnWidths);
        DevicePasswordBox.Password = vm.Device.Password;
        DeviceTabs.RefreshButton.Click += (_, _) =>
            SafeFireAndForget.Run(() => vm.Device.RefreshDevicesAsync(_windowCts.Token), "RefreshUsbDevices", vm.Log, vm.SetStatus);
        DeviceTabs.TabReordered += (_, args) =>
            vm.Device.HandleDeviceTabReordered(args.Item, args.OldIndex, args.NewIndex);
        DeviceTabs.TabContextMenuFactory = BuildDeviceTabContextMenu;
        vm.Device.TabOrderChanged += order => vm.UpdateSettings(vm.Settings with { DeviceTabOrder = order });
        vm.Device.SetPreferredTabOrder(vm.Settings.DeviceTabOrder);
        SyncBrowseSortIndicators();
        SyncLibrarySortIndicators();
        ApplyAllContextMenuShortcutIcons();

        BrowseJumpBar.UpdateAvailability(vm.Browse.BucketCounts);
        vm.Browse.BucketsChanged += () => BrowseJumpBar.UpdateAvailability(vm.Browse.BucketCounts);
        BrowseJumpBar.BucketClicked += bucket =>
        {
            var idx = vm.Browse.FindFirstIndexForBucket(bucket);
            if (idx >= 0 && idx < BrowseGrid.Items.Count)
                BrowseGrid.ScrollIntoView(BrowseGrid.Items[idx]);
        };

        LibraryJumpBar.UpdateAvailability(vm.Library.BucketCounts);
        vm.Library.BucketsChanged += () => LibraryJumpBar.UpdateAvailability(vm.Library.BucketCounts);
        LibraryJumpBar.BucketClicked += bucket =>
        {
            var idx = vm.Library.FindFirstIndexForBucket(bucket);
            if (idx >= 0 && idx < LibraryGrid.Items.Count)
                LibraryGrid.ScrollIntoView(LibraryGrid.Items[idx]);
        };

        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(CyDownloadMainViewModel.ActiveTab))
                UpdateWorkspaceTabHighlight();
            else if (args.PropertyName == nameof(CyDownloadMainViewModel.LogPanelVisibility))
                UpdateLogRowHeight();
            else if (args.PropertyName is nameof(CyDownloadMainViewModel.RightQueueVisibility) or nameof(CyDownloadMainViewModel.IsQueueCollapsed))
                UpdateQueueColumnWidth();
        };

        vm.CustomTargetRequested += () =>
        {
            _customTargetHandledInSelection = true;
            Dispatcher.BeginInvoke(OpenCustomTargetDialog);
        };

        vm.Browse.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(BrowseViewModel.IsMultiSelectMode))
                SyncBrowseMultiSelectVisual();
            else if (args.PropertyName == nameof(BrowseViewModel.CurrentSort))
                SyncBrowseSortIndicators();
            else if (args.PropertyName is nameof(BrowseViewModel.AdvancedFilter)
                     or nameof(BrowseViewModel.AdvancedFilterEnabled)
                     or nameof(BrowseViewModel.SelectedSection)
                     or nameof(BrowseViewModel.AggregateVersions))
                UpdateBrowseFilterButtonIndicator();
        };

        vm.Library.ManageGroupsRequested += () => Dispatcher.BeginInvoke(() =>
        {
            vm.Library.NotifySelectedUserGroupKeyChanged();
            OpenGroupManagerDialog();
        });

        vm.Library.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LibraryViewModel.IsMultiSelectMode))
                SyncLibraryMultiSelectVisual();
            else if (args.PropertyName == nameof(LibraryViewModel.CurrentSort))
                SyncLibrarySortIndicators();
            else if (args.PropertyName is nameof(LibraryViewModel.AdvancedFilter)
                     or nameof(LibraryViewModel.AdvancedFilterEnabled)
                     or nameof(LibraryViewModel.MissingFilter)
                     or nameof(LibraryViewModel.BundleMode))
                UpdateLibraryFilterButtonIndicator();
        };

        UpdateWorkspaceTabHighlight();
        UpdateLogRowHeight();
        UpdateQueueColumnWidth();
        SyncBrowseMultiSelectVisual();
        SyncLibraryMultiSelectVisual();
        UpdateBrowseFilterButtonIndicator();
        UpdateLibraryFilterButtonIndicator();

        PreviewKeyDown += OnMainWindowPreviewKeyDown;
        Loaded += (_, _) =>
        {
            SafeFireAndForget.Run(vm.InitializeAsync, "InitializeMain", vm.Log, vm.SetStatus);
            _ = RunStartupUpdateCheckAsync();
        };
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            try { _windowCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort */ }
            _windowCts.Dispose();
        };
    }

    private void UpdateWorkspaceTabHighlight()
    {
        if (_vm is null) return;
        BrowseTabButton.Tag = _vm.IsBrowseTab ? "Active" : null;
        LibraryTabButton.Tag = _vm.IsLibraryTab ? "Active" : null;
        DeviceTabButton.Tag = _vm.IsDeviceTab ? "Active" : null;
    }

    private void UpdateLogRowHeight()
    {
        if (_vm is null) return;
        if (_vm.IsLogHidden)
        {
            LogRowDef.MinHeight = 0;
            LogRowDef.Height = new GridLength(0);
        }
        else
        {
            LogRowDef.MinHeight = 80;
            LogRowDef.Height = new GridLength(130);
        }
    }

    private void UpdateQueueColumnWidth()
    {
        if (_vm is null) return;
        if (_vm.IsQueueCollapsed)
        {
            QueueColumnDef.MinWidth = 0;
            QueueColumnDef.Width = GridLength.Auto;
        }
        else
        {
            QueueColumnDef.MinWidth = 200;
            QueueColumnDef.Width = new GridLength(250);
        }
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        try { _windowCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort */ }
        if (_vm is null) return;
        var next = _vm.Settings with
        {
            WindowWidth = ActualWidth,
            WindowHeight = ActualHeight,
            BrowseColumnWidths = CaptureColumnWidths(BrowseGrid, BrowseColumnKeys),
            LibraryColumnWidths = CaptureColumnWidths(LibraryGrid, LibraryColumnKeys),
            DeviceDebColumnWidths = CaptureColumnWidths(DeviceDebGrid, DeviceDebColumnKeys),
            BrowseColumnLayout = CyGridColumns.Capture(BrowseGrid, CyGridColumns.BrowseDefaults),
            LibraryColumnLayout = CyGridColumns.Capture(LibraryGrid, CyGridColumns.LibraryDefaults),
            DeviceTabOrder = _vm.Device.SerializeCurrentTabOrder(),
        };
        _vm.FlushPendingSettingsSave(next);
    }

    private static void RestoreColumnWidths(DataGrid grid, string[] keys, IReadOnlyDictionary<string, double> saved)
    {
        for (var i = 0; i < grid.Columns.Count && i < keys.Length; i++)
        {
            if (i == 0) continue; // 保持左侧固定 24px 指示列
            if (saved.TryGetValue(keys[i], out var w) && double.IsFinite(w) && w >= 40 && w <= 1200)
                grid.Columns[i].Width = new DataGridLength(w, DataGridLengthUnitType.Pixel);
        }
    }

    private static Dictionary<string, double> CaptureColumnWidths(DataGrid grid, string[] keys)
    {
        var dict = new Dictionary<string, double>(StringComparer.Ordinal);
        for (var i = 0; i < grid.Columns.Count && i < keys.Length; i++)
        {
            if (i == 0) continue;
            var actual = grid.Columns[i].ActualWidth;
            if (double.IsFinite(actual) && actual >= 40)
                dict[keys[i]] = Math.Round(actual, 1);
        }
        return dict;
    }

    private void ApplyAllContextMenuShortcutIcons()
    {
        MenuShortcutIcons.ApplyFromTags(SourceButtonContextMenu);
        MenuShortcutIcons.ApplyFromTags(SourcesListContextMenu);
        if (_singleBrowseContextMenu is not null)
            MenuShortcutIcons.ApplyFromTags(_singleBrowseContextMenu);
        MenuShortcutIcons.ApplyFromTags(QueueListContextMenu);
        if (_singleLibraryContextMenu is not null)
            MenuShortcutIcons.ApplyFromTags(_singleLibraryContextMenu);
        MenuShortcutIcons.ApplyFromTags(DeviceDebContextMenu);
    }

    private static IReadOnlyList<QuickFilterSizePreset> BuildSizePresets() =>
    [
        new(Strings.Filter_Quick_SizeAny, "", "", false),
        new(Strings.Filter_Quick_SizeUnderHalf, "", "0.5", true),
        new(Strings.Filter_Quick_SizeHalfToTwo, "0.5", "2", true),
        new(Strings.Filter_Quick_SizeTwoToTen, "2", "10", true),
        new(Strings.Filter_Quick_SizeOverTen, "10", "", false),
    ];

    private void UpdateBrowseFilterButtonIndicator()
    {
        if (_vm is null) return;
        // 用户要求：存在自定义筛选条件时圆点常亮（不随总开关勾选状态隐藏）
        var hasActive = _vm.Browse.HasActiveSectionFilter || _vm.Browse.AdvancedFilter.HasActiveConditions;
        QuickFilterMenuHost.UpdateFilterButtonIndicator(
            BrowseAdvancedFilterButton,
            Strings.Filter_Button,
            hasActive,
            activeTag: null);
    }

    private void UpdateLibraryFilterButtonIndicator()
    {
        if (_vm is null) return;
        // 用户要求：存在自定义筛选条件时圆点常亮（不随总开关勾选状态隐藏）
        var hasActive = _vm.Library.MissingFilter != MissingFilterMode.All || _vm.Library.AdvancedFilter.HasActiveConditions;
        QuickFilterMenuHost.UpdateFilterButtonIndicator(
            LibraryAdvancedFilterButton,
            Strings.Filter_Button,
            hasActive,
            activeTag: null);
    }

    private void OnBrowseAdvancedFilterClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var menu = BuildBrowseQuickFilterMenu();
        QuickFilterMenuHost.OpenAt(BrowseAdvancedFilterButton, menu, UpdateBrowseFilterButtonIndicator);
    }

    private void OnLibraryAdvancedFilterClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var menu = BuildLibraryQuickFilterMenu();
        QuickFilterMenuHost.OpenAt(LibraryAdvancedFilterButton, menu, UpdateLibraryFilterButtonIndicator);
    }

    private void OpenBrowseAdvancedFilterDialog()
    {
        if (_vm is null) return;
        var dlg = new CyAdvancedFilterWindow(
            CyFilterScope.Browse,
            _vm.Browse.AdvancedFilter,
            state => _vm.Browse.ApplyAdvancedFilter(state),
            this);
        dlg.ShowDialog();
        UpdateBrowseFilterButtonIndicator();
    }

    private void OpenLibraryAdvancedFilterDialog()
    {
        if (_vm is null) return;
        var dlg = new CyAdvancedFilterWindow(
            CyFilterScope.Library,
            _vm.Library.AdvancedFilter,
            state => _vm.Library.ApplyAdvancedFilter(state),
            this);
        dlg.ShowDialog();
        UpdateLibraryFilterButtonIndicator();
    }

    private ContextMenu BuildBrowseQuickFilterMenu()
    {
        var vm = _vm!;
        var menu = new ContextMenu();
        var adv = vm.Browse.AdvancedFilter.Clone();

        var aggOptions = vm.Browse.AggregateOptions
            .Select(o => new QuickFilterOption<bool>(o.Aggregate, o.Label))
            .ToList();
        QuickFilterMenuHost.AddSingleChoiceSubmenu(
            menu,
            Strings.Filter_Quick_Aggregate,
            Strings.Browse_AggregateToolTip,
            null,
            aggOptions,
            vm.Browse.AggregateVersions,
            selected =>
            {
                vm.Browse.AggregateVersions = selected;
                UpdateBrowseFilterButtonIndicator();
            });

        var secOptions = vm.Browse.Sections
            .Select(s => new QuickFilterOption<string>(s, s))
            .ToList();
        QuickFilterMenuHost.AddSingleChoiceSubmenu(
            menu,
            Strings.Filter_Quick_Section,
            null,
            null,
            secOptions,
            vm.Browse.SelectedSection,
            selected =>
            {
                vm.Browse.SelectedSection = selected;
                UpdateBrowseFilterButtonIndicator();
            },
            isActive: vm.Browse.HasActiveSectionFilter);

        menu.Items.Add(new Separator());

        if (!adv.Enabled && adv.HasActiveConditions)
            QuickFilterMenuHost.AddMasterSwitchOffNotice(menu, Strings.Filter_Quick_MasterSwitchOff);

        QuickFilterMenuHost.AddMultiChoiceSubmenu(
            menu,
            Strings.Filter_Col_CacheState,
            null,
            [
                ("cached", Strings.Filter_Cache_Cached),
                ("not_cached", Strings.Filter_Cache_NotCached),
            ],
            adv.GetQuickSelected(CyFilterColumn.CacheState, StringComparer.Ordinal),
            adv.IsQuickColumnInOtherGroup(CyFilterColumn.CacheState),
            Strings.Filter_Quick_InOtherGroup,
            (value, isChecked) =>
            {
                var next = vm.Browse.AdvancedFilter.Clone();
                if (!next.ToggleQuickSelected(CyFilterColumn.CacheState, value, isChecked, StringComparer.Ordinal))
                    return null;
                vm.Browse.ApplyAdvancedFilter(next);
                UpdateBrowseFilterButtonIndicator();
                return next.GetQuickSelected(CyFilterColumn.CacheState, StringComparer.Ordinal).Count;
            },
            StringComparer.Ordinal);

        var browseRepos = vm.Browse.Sources
            .Where(s => !s.IsMerged && !s.IsDisabledGroupHeader)
            .Select(s => (s.Name, s.Name))
            .ToList();
        if (browseRepos.Count > 0 || adv.GetQuickSelected(CyFilterColumn.Repo).Count > 0)
        {
            QuickFilterMenuHost.AddMultiChoiceSubmenu(
                menu,
                Strings.Col_Repo,
                null,
                browseRepos,
                adv.GetQuickSelected(CyFilterColumn.Repo),
                adv.IsQuickColumnInOtherGroup(CyFilterColumn.Repo),
                Strings.Filter_Quick_InOtherGroup,
                (value, isChecked) =>
                {
                    var next = vm.Browse.AdvancedFilter.Clone();
                    if (!next.ToggleQuickSelected(CyFilterColumn.Repo, value, isChecked))
                        return null;
                    vm.Browse.ApplyAdvancedFilter(next);
                    UpdateBrowseFilterButtonIndicator();
                    return next.GetQuickSelected(CyFilterColumn.Repo).Count;
                });
        }

        AddCompatibilityQuickSubmenu(menu, adv, state =>
        {
            vm.Browse.ApplyAdvancedFilter(state);
            UpdateBrowseFilterButtonIndicator();
        }, () => vm.Browse.AdvancedFilter.Clone());

        var browseSize = adv.GetQuickSizeRange(CyFilterColumn.SizeMb);
        QuickFilterMenuHost.AddSizeRangeSubmenu(
            menu,
            Strings.Col_Size,
            null,
            BuildSizePresets(),
            browseSize.Min,
            browseSize.Max,
            browseSize.MaxExclusive,
            adv.IsQuickColumnInOtherGroup(CyFilterColumn.SizeMb),
            Strings.Filter_Quick_InOtherGroup,
            Strings.Filter_Quick_MinMbHint,
            Strings.Filter_Quick_MaxMbHint,
            Strings.Filter_Quick_Apply,
            (min, max, maxExcl) =>
            {
                var next = vm.Browse.AdvancedFilter.Clone();
                if (!next.TrySetQuickSizeRange(CyFilterColumn.SizeMb, min, max, maxExcl))
                    return false;
                vm.Browse.ApplyAdvancedFilter(next);
                UpdateBrowseFilterButtonIndicator();
                return true;
            });

        menu.Items.Add(new Separator());

        var canClearBrowse = vm.Browse.HasActiveSectionFilter || adv.HasActiveQuickFilters(BrowseQuickFilterColumns);
        QuickFilterMenuHost.AddClearAndAdvancedFooter(
            menu,
            Strings.Filter_Quick_Clear,
            canClearBrowse,
            () =>
            {
                var next = vm.Browse.AdvancedFilter.Clone();
                next.ClearQuickFilters(BrowseQuickFilterColumns);
                vm.Browse.ApplyAdvancedFilter(next);
                if (vm.Browse.HasActiveSectionFilter && vm.Browse.Sections.Count > 0)
                    vm.Browse.SelectedSection = vm.Browse.Sections[0];
                UpdateBrowseFilterButtonIndicator();
            },
            Strings.Filter_Quick_AdvancedDialog,
            OpenBrowseAdvancedFilterDialog);

        QuickFilterMenuHost.FinalizeMenu(menu, applyIcons: null, attachShortcuts: false);
        return menu;
    }

    private ContextMenu BuildLibraryQuickFilterMenu()
    {
        var vm = _vm!;
        var menu = new ContextMenu();
        var adv = vm.Library.AdvancedFilter.Clone();

        var bundleOptions = vm.Library.BundleModeOptions
            .Select(o => new QuickFilterOption<LibraryBundleMode>(o.Mode, o.Label))
            .ToList();
        QuickFilterMenuHost.AddSingleChoiceSubmenu(
            menu,
            Strings.Filter_Quick_BundleMode,
            Strings.Library_BundleModeToolTip,
            null,
            bundleOptions,
            vm.Library.BundleMode,
            selected =>
            {
                vm.Library.BundleMode = selected;
                UpdateLibraryFilterButtonIndicator();
            });

        QuickFilterMenuHost.AddSingleChoiceSubmenu(
            menu,
            Strings.Filter_Quick_MissingFilter,
            null,
            null,
            [
                new(MissingFilterMode.All, Strings.Filter_Quick_Missing_All),
                new(MissingFilterMode.HideMissing, Strings.Filter_Quick_Missing_Hide),
                new(MissingFilterMode.MissingOnly, Strings.Filter_Quick_Missing_Only),
            ],
            vm.Library.MissingFilter,
            selected =>
            {
                vm.Library.MissingFilter = selected;
                UpdateLibraryFilterButtonIndicator();
            },
            isActive: vm.Library.MissingFilter != MissingFilterMode.All);

        menu.Items.Add(new Separator());

        if (!adv.Enabled && adv.HasActiveConditions)
            QuickFilterMenuHost.AddMasterSwitchOffNotice(menu, Strings.Filter_Quick_MasterSwitchOff);

        QuickFilterMenuHost.AddMultiChoiceSubmenu(
            menu,
            Strings.Filter_Col_GroupState,
            null,
            [
                ("grouped", Strings.Filter_Group_Grouped),
                ("single", Strings.Filter_Group_Single),
            ],
            adv.GetQuickSelected(CyFilterColumn.GroupState, StringComparer.Ordinal),
            adv.IsQuickColumnInOtherGroup(CyFilterColumn.GroupState),
            Strings.Filter_Quick_InOtherGroup,
            (value, isChecked) =>
            {
                var next = vm.Library.AdvancedFilter.Clone();
                if (!next.ToggleQuickSelected(CyFilterColumn.GroupState, value, isChecked, StringComparer.Ordinal))
                    return null;
                vm.Library.ApplyAdvancedFilter(next);
                UpdateLibraryFilterButtonIndicator();
                return next.GetQuickSelected(CyFilterColumn.GroupState, StringComparer.Ordinal).Count;
            },
            StringComparer.Ordinal);

        var libRepoNames = new HashSet<string>(vm.Library.GetKnownRepoNames(), StringComparer.OrdinalIgnoreCase);
        foreach (var src in vm.Browse.Sources)
        {
            if (!src.IsMerged && !src.IsDisabledGroupHeader && !string.IsNullOrWhiteSpace(src.Name))
                libRepoNames.Add(src.Name);
        }
        var libRepos = libRepoNames
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
            .Select(n => (n, n))
            .ToList();
        if (libRepos.Count > 0 || adv.GetQuickSelected(CyFilterColumn.Repo).Count > 0)
        {
            QuickFilterMenuHost.AddMultiChoiceSubmenu(
                menu,
                Strings.Col_Repo,
                null,
                libRepos,
                adv.GetQuickSelected(CyFilterColumn.Repo),
                adv.IsQuickColumnInOtherGroup(CyFilterColumn.Repo),
                Strings.Filter_Quick_InOtherGroup,
                (value, isChecked) =>
                {
                    var next = vm.Library.AdvancedFilter.Clone();
                    if (!next.ToggleQuickSelected(CyFilterColumn.Repo, value, isChecked))
                        return null;
                    vm.Library.ApplyAdvancedFilter(next);
                    UpdateLibraryFilterButtonIndicator();
                    return next.GetQuickSelected(CyFilterColumn.Repo).Count;
                });
        }

        AddCompatibilityQuickSubmenu(menu, adv, state =>
        {
            vm.Library.ApplyAdvancedFilter(state);
            UpdateLibraryFilterButtonIndicator();
        }, () => vm.Library.AdvancedFilter.Clone());

        var libSize = adv.GetQuickSizeRange(CyFilterColumn.SizeMb);
        QuickFilterMenuHost.AddSizeRangeSubmenu(
            menu,
            Strings.Col_Size,
            null,
            BuildSizePresets(),
            libSize.Min,
            libSize.Max,
            libSize.MaxExclusive,
            adv.IsQuickColumnInOtherGroup(CyFilterColumn.SizeMb),
            Strings.Filter_Quick_InOtherGroup,
            Strings.Filter_Quick_MinMbHint,
            Strings.Filter_Quick_MaxMbHint,
            Strings.Filter_Quick_Apply,
            (min, max, maxExcl) =>
            {
                var next = vm.Library.AdvancedFilter.Clone();
                if (!next.TrySetQuickSizeRange(CyFilterColumn.SizeMb, min, max, maxExcl))
                    return false;
                vm.Library.ApplyAdvancedFilter(next);
                UpdateLibraryFilterButtonIndicator();
                return true;
            });

        menu.Items.Add(new Separator());

        var canClearLib = vm.Library.MissingFilter != MissingFilterMode.All || adv.HasActiveQuickFilters(LibraryQuickFilterColumns);
        QuickFilterMenuHost.AddClearAndAdvancedFooter(
            menu,
            Strings.Filter_Quick_Clear,
            canClearLib,
            () =>
            {
                var next = vm.Library.AdvancedFilter.Clone();
                next.ClearQuickFilters(LibraryQuickFilterColumns);
                vm.Library.ApplyAdvancedFilter(next);
                vm.Library.MissingFilter = MissingFilterMode.All;
                UpdateLibraryFilterButtonIndicator();
            },
            Strings.Filter_Quick_AdvancedDialog,
            OpenLibraryAdvancedFilterDialog);

        QuickFilterMenuHost.FinalizeMenu(menu, applyIcons: null, attachShortcuts: false);
        return menu;
    }

    private static void AddCompatibilityQuickSubmenu(
        ContextMenu rootMenu,
        CyAdvancedFilterState snapshot,
        Action<CyAdvancedFilterState> apply,
        Func<CyAdvancedFilterState> cloneCurrent)
    {
        if (snapshot.IsQuickColumnInOtherGroup(CyFilterColumn.Compatibility))
        {
            rootMenu.Items.Add(new MenuItem
            {
                Header = $"{Strings.Col_Compatibility} ({Strings.Filter_Quick_InOtherGroup})",
                IsEnabled = false,
            });
            return;
        }

        var (min, max) = snapshot.GetQuickCompatRange();
        QuickFilterMenuHost.AddVersionRangeSubmenu(
            rootMenu,
            Strings.Col_Compatibility,
            null,
            min,
            max,
            Strings.Filter_Quick_CompatMinHint,
            Strings.Filter_Quick_CompatMaxHint,
            Strings.Filter_Quick_Apply,
            Strings.Filter_Quick_CompatClear,
            IosQuickPresets,
            (newMin, newMax) =>
            {
                var next = cloneCurrent();
                if (!next.TrySetQuickCompatRange(newMin, newMax))
                    return false;
                apply(next);
                return true;
            });
    }

    private void OnMainWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm is null) return;

        // 筛选快捷键：复用 IdeviceShared.FilterShortcutHelper（Ctrl+F / Ctrl+Shift+F / Ctrl+Alt+F / Ctrl+Shift+X）
        if (IdeviceShared.FilterShortcutHelper.TryHandle(
            e,
            focusSearch: () =>
            {
                if (_vm.IsBrowseTab) { BrowseSearchBox.Focus(); BrowseSearchBox.SelectAll(); }
                else if (_vm.IsLibraryTab) { LibrarySearchBox.Focus(); LibrarySearchBox.SelectAll(); }
                else if (_vm.IsDeviceTab) { DeviceSearchBox.Focus(); DeviceSearchBox.SelectAll(); }
            },
            openAdvancedFilter: _vm.IsBrowseTab || _vm.IsLibraryTab
                ? () =>
                {
                    if (_vm.IsBrowseTab) OpenBrowseAdvancedFilterDialog();
                    else if (_vm.IsLibraryTab) OpenLibraryAdvancedFilterDialog();
                }
                : null,
            toggleAdvancedFilter: _vm.IsBrowseTab || _vm.IsLibraryTab
                ? () =>
                {
                    if (_vm.IsBrowseTab) _vm.Browse.AdvancedFilterEnabled = !_vm.Browse.AdvancedFilterEnabled;
                    else if (_vm.IsLibraryTab) _vm.Library.AdvancedFilterEnabled = !_vm.Library.AdvancedFilterEnabled;
                }
                : null,
            clearFilters: () =>
            {
                if (_vm.IsBrowseTab) _vm.Browse.ClearAllFilters();
                else if (_vm.IsLibraryTab) _vm.Library.ClearAllFilters();
                else if (_vm.IsDeviceTab) _vm.Device.ClearSearch();
            }))
        {
            return;
        }

        var mods = Keyboard.Modifiers;
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (_vm.IsBrowseTab && MultiSelectInputHelper.TryHandleSelectionShortcut(
            key,
            mods,
            Keyboard.FocusedElement,
            _vm.Browse.IsMultiSelectMode,
            selectAll: _vm.Browse.VisiblePackages.Count > 0 ? () => _vm.Browse.SelectAllVisibleRows() : null,
            exitMultiSelect: () => _vm.Browse.ToggleMultiSelectMode()))
        {
            e.Handled = true;
            return;
        }
        if (_vm.IsLibraryTab && MultiSelectInputHelper.TryHandleSelectionShortcut(
            key,
            mods,
            Keyboard.FocusedElement,
            _vm.Library.IsMultiSelectMode,
            selectAll: _vm.Library.Rows.Count > 0 ? () => _vm.Library.SelectAllVisibleRows() : null,
            exitMultiSelect: () => _vm.Library.ToggleMultiSelectMode()))
        {
            e.Handled = true;
            return;
        }
        if ((mods & (ModifierKeys.Control | ModifierKeys.Alt)) != (ModifierKeys.Control | ModifierKeys.Alt))
            return;

        if (_vm.IsBrowseTab)
        {
            if (e.Key == Key.L)
            {
                _vm.Browse.ToggleMultiSelectMode();
                e.Handled = true;
            }
            return;
        }

        if (!_vm.IsLibraryTab) return;

        switch (e.Key)
        {
            case Key.L:
                _vm.Library.ToggleMultiSelectMode();
                e.Handled = true;
                break;
            case Key.E:
                OnExportLibraryClick(sender, e);
                e.Handled = true;
                break;
            case Key.W:
                OnNewGroupClick(sender, e);
                e.Handled = true;
                break;
            case Key.M:
                OnManageGroupsClick(sender, e);
                e.Handled = true;
                break;
            case Key.H:
                _vm.Library.CycleMissingFilter();
                e.Handled = true;
                break;
            case Key.O:
                OnOpenPoolFolderClick(sender, e);
                e.Handled = true;
                break;
        }
    }

    private void OnBrowseTabClick(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.ActiveTab = CyWorkspaceTab.Browse;
    }

    private void OnLibraryTabClick(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.ActiveTab = CyWorkspaceTab.Library;
    }

    private void OnDeviceTabClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.ActiveTab = CyWorkspaceTab.Device;
        if (_vm.Device.Devices.Count == 0)
            SafeFireAndForget.Run(() => _vm.Device.RefreshDevicesAsync(_windowCts.Token), "RefreshUsbDevices", _vm.Log, _vm.SetStatus);
    }

    private ContextMenu? BuildDeviceTabContextMenu(object item)
    {
        if (item is not DeviceTabEntry entry || _vm is null) return null;
        var vm = _vm;
        var menu = new ContextMenu();

        var restartItem = new MenuItem { Header = Strings.DeviceTab_Restart, IsEnabled = entry.IsOnline };
        restartItem.Click += (_, _) =>
        {
            if (!entry.IsOnline) return;
            var confirm = AppDialog.Show(
                this,
                Strings.Format(nameof(Strings.DeviceTab_ConfirmRestart), entry.Name),
                Strings.App_Title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
            TriggerDevicePowerAction(entry, "RestartDevice", Strings.DeviceTab_Restart, DevicePowerService.RestartAsync);
        };
        menu.Items.Add(restartItem);

        var shutdownItem = new MenuItem { Header = Strings.DeviceTab_Shutdown, IsEnabled = entry.IsOnline };
        shutdownItem.Click += (_, _) =>
        {
            if (!entry.IsOnline) return;
            var confirm = AppDialog.Show(
                this,
                Strings.Format(nameof(Strings.DeviceTab_ConfirmShutdown), entry.Name),
                Strings.App_Title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes) return;
            TriggerDevicePowerAction(entry, "ShutdownDevice", Strings.DeviceTab_Shutdown, DevicePowerService.ShutdownAsync);
        };
        menu.Items.Add(shutdownItem);

        var sleepItem = new MenuItem { Header = Strings.DeviceTab_Sleep, IsEnabled = entry.IsOnline };
        sleepItem.Click += (_, _) =>
        {
            if (!entry.IsOnline) return;
            TriggerDevicePowerAction(entry, "SleepDevice", Strings.DeviceTab_Sleep, DevicePowerService.SleepAsync);
        };
        menu.Items.Add(sleepItem);

        var renameItem = new MenuItem { Header = Strings.DeviceTab_Rename, IsEnabled = entry.IsOnline };
        renameItem.Click += (_, _) =>
        {
            if (!entry.IsOnline) return;
            var newName = ShowRenameDeviceDialog(entry.Name);
            if (string.IsNullOrWhiteSpace(newName)) return;
            RenameDevice(entry, newName);
        };
        menu.Items.Add(renameItem);

        menu.Items.Add(new Separator());

        var openSshItem = new MenuItem
        {
            Header = Strings.DeviceTab_OpenSshTerminal,
            IsEnabled = entry.IsOnline,
            ToolTip = entry.IsOnline ? null : Strings.Device_Tab_OfflineToolTip,
        };
        openSshItem.Click += (_, _) =>
        {
            if (!entry.IsOnline) return;
            OpenSshTerminal(entry);
        };
        menu.Items.Add(openSshItem);

        menu.Items.Add(new Separator());

        var copyUdidItem = new MenuItem { Header = Strings.DeviceTab_CopyUdid };
        copyUdidItem.Click += (_, _) => CopyToClipboard(entry.Udid);
        menu.Items.Add(copyUdidItem);

        var refreshItem = new MenuItem { Header = Strings.DeviceTab_Refresh };
        refreshItem.Click += (_, _) =>
            SafeFireAndForget.Run(() => vm.Device.RefreshDevicesAsync(_windowCts.Token), "RefreshUsbDevices", vm.Log, vm.SetStatus);
        menu.Items.Add(refreshItem);

        QuickFilterMenuHost.FinalizeMenu(menu, applyIcons: null, attachShortcuts: false);
        return menu;
    }

    private void OpenSshTerminal(DeviceTabEntry entry)
    {
        if (_vm is not { } vm) return;
        if (!entry.IsOnline)
        {
            var offlineMsg = Strings.Format(nameof(Strings.DeviceTab_OpenSshTerminalFailedFormat), Strings.Device_Tab_OfflineToolTip);
            vm.Log.Error($"[device] OpenSshTerminal {entry.TabHeader}: 设备已离线");
            vm.SetStatus(offlineMsg);
            return;
        }

        // ManualHost 在 DeviceDebViewModel 中是全局直连覆盖；仅当右键设备与当前选中设备一致且显式填写时才沿用，否则优先走该右键设备的 USB 隧道。
        var isSelectedDevice = string.Equals(vm.Device.SelectedDevice?.Udid, entry.Udid, StringComparison.OrdinalIgnoreCase);
        var manualHost = isSelectedDevice && !string.IsNullOrWhiteSpace(vm.Device.ManualHost)
            ? vm.Device.ManualHost.Trim()
            : null;
        var portText = vm.Device.PortText.Trim();
        var port = 22;
        if (!string.IsNullOrEmpty(portText) &&
            (!int.TryParse(portText, NumberStyles.Integer, CultureInfo.InvariantCulture, out port) || port is < 1 or > 65535))
        {
            vm.Log.Error($"[device] 打开 SSH 终端失败（{entry.TabHeader}）：端口非法（{portText}）");
            vm.SetStatus(Strings.Format(nameof(Strings.DeviceTab_OpenSshTerminalFailedFormat), Strings.Device_Error_InvalidPort));
            return;
        }
        var username = !string.IsNullOrWhiteSpace(vm.Device.Username)
            ? vm.Device.Username.Trim()
            : "root";
        var windowTitle = !string.IsNullOrWhiteSpace(entry.TabHeader) ? entry.TabHeader : entry.Display;
        var request = new SshTerminalLaunchRequest(entry.Udid, manualHost, port, username, windowTitle);
        var ct = _windowCts.Token;

        SafeFireAndForget.Run(
            async () =>
            {
                SshTerminalLaunchResult result;
                try
                {
                    result = await Task.Run(
                        () => SshTerminalLauncher.LaunchAsync(
                            request,
                            ct,
                            exitCode =>
                            {
                                if (exitCode is not 0)
                                    vm.Log.Error($"[device] SSH 终端异常退出：{windowTitle}（退出码={exitCode?.ToString(CultureInfo.InvariantCulture) ?? "未知"}）");
                                else
                                    vm.Log.Info($"[device] SSH 终端已退出：{windowTitle}");
                            }),
                        ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }

                if (result.Success)
                {
                    var mode = manualHost is not null
                        ? $"直连 {manualHost}:{port}"
                        : $"USB 隧道 127.0.0.1:{result.LocalForwardPort}->{port}";
                    vm.Log.Info($"[device] 已打开 SSH 终端：{windowTitle}（{mode}，user={username}，pid={result.ProcessId}）");
                    vm.SetStatus(Strings.Format(nameof(Strings.DeviceTab_OpenSshTerminalSucceededFormat), windowTitle));
                }
                else
                {
                    var err = result.Error ?? Strings.Common_Unknown;
                    vm.Log.Error($"[device] 打开 SSH 终端失败（{windowTitle}）：{err}");
                    vm.SetStatus(Strings.Format(nameof(Strings.DeviceTab_OpenSshTerminalFailedFormat), err));
                }
            },
            "OpenSshTerminal",
            vm.Log,
            vm.SetStatus);
    }

    private readonly HashSet<string> _devicePowerInFlight = new(StringComparer.Ordinal);

    private void TriggerDevicePowerAction(
        DeviceTabEntry entry,
        string operationName,
        string actionLabel,
        Func<string, string, CancellationToken, Task<DevicePowerResult>> invoker)
    {
        if (_vm is not { } vm) return;
        var key = entry.Udid.Trim();
        var cleanLabel = (actionLabel ?? string.Empty).Trim().TrimEnd('…', '.');
        if (!entry.IsOnline)
        {
            var offlineMsg = Strings.Format(nameof(Strings.DeviceTab_ActionFailed), cleanLabel, entry.Name);
            vm.Log.Error($"[device] {operationName} {key}: offline");
            vm.SetStatus(offlineMsg);
            return;
        }
        if (!_devicePowerInFlight.Add(key)) return;
        var ct = _windowCts.Token;
        SafeFireAndForget.Run(
            async () =>
            {
                try
                {
                    var result = await Task.Run(() => invoker(ResolveDevicePowerToolDir(), key, ct), ct);
                    if (result.Ok)
                    {
                        var msg = Strings.Format(nameof(Strings.DeviceTab_ActionSucceeded), cleanLabel, result.Message);
                        vm.Log.Info($"[device] {operationName} {key}: {msg}");
                        vm.SetStatus(msg);
                    }
                    else
                    {
                        var msg = Strings.Format(nameof(Strings.DeviceTab_ActionFailed), cleanLabel, result.Message);
                        vm.Log.Error($"[device] {operationName} {key}: {msg}");
                        vm.SetStatus(msg);
                    }
                }
                finally
                {
                    _devicePowerInFlight.Remove(key);
                }
            },
            operationName,
            vm.Log,
            vm.SetStatus);
    }

    private void RenameDevice(DeviceTabEntry entry, string newName)
    {
        if (_vm is not { } vm) return;
        var key = entry.Udid.Trim();
        var cleanLabel = Strings.DeviceTab_Rename.Trim().TrimEnd('…', '.');
        if (!entry.IsOnline || !_devicePowerInFlight.Add(key)) return;
        var ct = _windowCts.Token;
        SafeFireAndForget.Run(
            async () =>
            {
                try
                {
                    var result = await Task.Run(
                        () => DevicePowerService.RenameAsync(ResolveDevicePowerToolDir(), key, newName, ct),
                        ct);
                    if (!result.Ok)
                    {
                        var fail = Strings.Format(nameof(Strings.DeviceTab_ActionFailed), cleanLabel, result.Message);
                        vm.Log.Error($"[device] RenameDevice {key}: {fail}");
                        vm.SetStatus(fail);
                        return;
                    }

                    var current = vm.Device.Devices.FirstOrDefault(d => string.Equals(d.Udid, key, StringComparison.Ordinal)) ?? entry;
                    current.UpdateName(newName);
                    var ok = Strings.Format(nameof(Strings.DeviceTab_ActionSucceeded), cleanLabel, result.Message);
                    vm.Log.Info($"[device] RenameDevice {key}: {ok}");
                    vm.SetStatus(ok);
                    await vm.Device.RefreshDevicesAsync(ct);
                }
                finally
                {
                    _devicePowerInFlight.Remove(key);
                }
            },
            "RenameDevice",
            vm.Log,
            vm.SetStatus);
    }

    private static string ResolveDevicePowerToolDir()
    {
        var baseDir = AppContext.BaseDirectory;
        if (HasDevicePowerTool(baseDir)) return baseDir;
        var toolkitDir = Path.Combine(baseDir, "toolkit");
        if (HasDevicePowerTool(toolkitDir)) return toolkitDir;
        return baseDir;
    }

    private static bool HasDevicePowerTool(string dir)
        => File.Exists(Path.Combine(dir, "idevicediagnostics.exe"))
           || File.Exists(Path.Combine(dir, "idevicename.exe"));

    private string? ShowRenameDeviceDialog(string currentName)
    {
        var validOwner = IsLoaded;
        var dialog = new Window
        {
            Title = Strings.DeviceTab_RenameTitle,
            Owner = validOwner ? this : null,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = validOwner ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = !validOwner,
        };
        AppTheme.EnsureForWindow(dialog);

        var prompt = new TextBlock
        {
            Text = Strings.DeviceTab_RenamePrompt,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6),
        };
        var inputBox = new TextBox
        {
            Text = currentName ?? string.Empty,
            MinWidth = 280,
            Height = 26,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 12),
        };
        var okButton = new Button
        {
            Content = Strings.Dialog_OK,
            MinWidth = 78,
            Height = 28,
            IsDefault = true,
            IsEnabled = !string.IsNullOrWhiteSpace(inputBox.Text),
        };
        okButton.SetResourceReference(FrameworkElement.StyleProperty, "Theme_AccentButtonStyle");
        var cancelButton = new Button
        {
            Content = Strings.Dialog_Cancel,
            MinWidth = 78,
            Height = 28,
            Margin = new Thickness(8, 0, 0, 0),
            IsCancel = true,
        };
        inputBox.TextChanged += (_, _) => okButton.IsEnabled = !string.IsNullOrWhiteSpace(inputBox.Text);

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttonPanel.Children.Add(okButton);
        buttonPanel.Children.Add(cancelButton);

        var panel = new StackPanel { Margin = new Thickness(16, 14, 16, 14) };
        panel.Children.Add(prompt);
        panel.Children.Add(inputBox);
        panel.Children.Add(buttonPanel);
        dialog.Content = panel;

        string? result = null;
        okButton.Click += (_, _) =>
        {
            var trimmed = inputBox.Text.Trim();
            if (trimmed.Length == 0) return;
            result = trimmed;
            dialog.DialogResult = true;
        };
        dialog.Loaded += (_, _) =>
        {
            inputBox.Focus();
            inputBox.SelectAll();
        };

        return dialog.ShowDialog() == true ? result : null;
    }

    private void OnDevicePasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.Device.Password = DevicePasswordBox.Password;
    }

    private void OnDeviceSshInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        OnDeviceConnectClick(sender, e);
    }

    private void OnDeviceConnectClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        SafeFireAndForget.Run(() => _vm.Device.ConnectAndLoadPackagesAsync(_windowCts.Token), "LoadDevicePackages", _vm.Log, _vm.SetStatus);
    }

    private void OnClearDeviceSearchClick(object sender, RoutedEventArgs e)
        => _vm?.Device.ClearSearch();

    private void OnDeviceDebSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null) return;
        _vm.Device.SelectedRows.Clear();
        foreach (var item in DeviceDebGrid.SelectedItems.OfType<DeviceDebRowItem>())
            _vm.Device.SelectedRows.Add(item);
    }

    private void OnDeviceDebSorting(object sender, DataGridSortingEventArgs e)
    {
        if (_vm is null) return;
        e.Handled = true;
        var field = e.Column.SortMemberPath switch
        {
            "LibraryStatus" => DeviceDebSortField.LibraryStatus,
            "PackageId" => DeviceDebSortField.PackageId,
            "Version" => DeviceDebSortField.Version,
            "Size" => DeviceDebSortField.Size,
            "Section" => DeviceDebSortField.Section,
            "State" => DeviceDebSortField.State,
            _ => DeviceDebSortField.Name,
        };
        var descending = e.Column.SortDirection != ListSortDirection.Descending;
        if (_vm.Device.SortField != field)
            descending = field == DeviceDebSortField.Size;
        foreach (var col in DeviceDebGrid.Columns)
            col.SortDirection = null;
        e.Column.SortDirection = descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        _vm.Device.SetSort(field, descending);
    }

    private IReadOnlyList<DeviceDebRowItem> GetSelectedDeviceDebTargets()
    {
        if (_vm is null) return [];
        if (_vm.Device.SelectedRows.Count > 0)
            return _vm.Device.SelectedRows.ToList();
        return _vm.Device.SelectedRow is { } row ? [row] : [];
    }

    private void OnDeviceDebPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = DataGridInteractionHelper.SelectRowOnRightClick(DeviceDebGrid, e);
        if (row?.Item is DeviceDebRowItem item && !DeviceDebGrid.SelectedItems.Contains(item))
            DeviceDebGrid.SelectedItem = item;
    }

    private void OnDeviceDebContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_vm is null) return;
        var targets = GetSelectedDeviceDebTargets();
        var ids = targets.Select(t => t.PackageId).Distinct(StringComparer.Ordinal).ToList();
        PopulateAddToGroupSubmenu(DeviceAddToGroupMenu, ids);

        var single = targets.Count == 1 ? targets[0] : null;
        DeviceInstallFromLibMenu.IsEnabled = single is not null && _vm.Device.HasLibraryPackageFor(single.PackageId);
        DeviceUninstallMenu.IsEnabled = single is not null && _vm.Device.CanOperate;
    }

    private void OnDeviceExportToLibraryClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var targets = GetSelectedDeviceDebTargets();
        if (targets.Count == 0) return;
        SafeFireAndForget.Run(() => _vm.Device.ExportToLibraryAsync(targets, _windowCts.Token), "ExportDeviceDebToLibrary", _vm.Log, _vm.SetStatus);
    }

    private void OnDeviceSaveCopyClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var targets = GetSelectedDeviceDebTargets();
        if (targets.Count == 0) return;
        var dlg = new OpenFolderDialog { Title = Strings.Export_SelectFolderTitle };
        if (!string.IsNullOrWhiteSpace(_vm.Settings.LastExportDirectory))
            dlg.InitialDirectory = _vm.Settings.LastExportDirectory;
        if (dlg.ShowDialog(this) != true) return;
        _vm.UpdateSettings(_vm.Settings with { LastExportDirectory = dlg.FolderName });
        SafeFireAndForget.Run(() => _vm.Device.ExportCopyToFolderAsync(targets, dlg.FolderName, _windowCts.Token), "SaveDeviceDebCopy", _vm.Log, _vm.SetStatus);
    }

    private void OnDeviceInstallFromLibraryClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var target = GetSelectedDeviceDebTargets().FirstOrDefault();
        if (target is null) return;
        var pkg = _vm.Device.FindLatestLibraryPackageFor(target.PackageId);
        if (pkg is null)
        {
            _vm.SetStatus(Strings.Device_InstallFromLib_NoMatch);
            return;
        }
        var win = new Afc2BootstrapWindow(
            _vm.Log,
            [pkg],
            isAfc2Preset: false,
            defaultRunUiCache: _vm.Settings.DevicePushRunUiCache,
            defaultAutoRestart: _vm.Settings.DevicePushAutoRestart,
            customTitle: Strings.DevicePush_Title,
            initialContext: CaptureDeviceContext())
        {
            Owner = this,
        };
        win.ShowDialog();
    }

    private void OnDeviceUninstallClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var target = GetSelectedDeviceDebTargets().FirstOrDefault();
        if (target is null) return;

        var msg = Strings.Format(nameof(Strings.Device_Uninstall_ConfirmFormat), target.NameText, target.PackageId);
        var isWarning = false;
        if (target.IsSystemBasePackage)
        {
            msg += Environment.NewLine + Environment.NewLine + Strings.Device_Uninstall_EssentialWarning;
            isWarning = true;
        }

        var revDeps = _vm.Device.FindReverseDependents(target.PackageId);
        if (revDeps.Count > 0)
        {
            var preview = string.Join(", ", revDeps.Take(8));
            if (revDeps.Count > 8) preview += $" (+{revDeps.Count - 8})";
            msg += Environment.NewLine + Environment.NewLine + Strings.Format(nameof(Strings.Device_Uninstall_DependentsWarningFormat), preview);
            isWarning = true;
        }

        var confirm = AppDialog.Show(
            this,
            msg,
            Strings.App_Title,
            MessageBoxButton.YesNo,
            isWarning ? MessageBoxImage.Warning : MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        SafeFireAndForget.Run(() => _vm.Device.UninstallPackageAsync(target, _windowCts.Token), "UninstallDeviceDeb", _vm.Log, _vm.SetStatus);
    }

    private void OnDeviceCopyIdClick(object sender, RoutedEventArgs e)
    {
        if (GetSelectedDeviceDebTargets().FirstOrDefault() is { } target)
            CopyToClipboard(target.PackageId);
    }

    private void OnDeviceDetailClick(object sender, RoutedEventArgs e)
    {
        if (GetSelectedDeviceDebTargets().FirstOrDefault() is { } target)
            new PackageDetailWindow(target.Status) { Owner = this }.ShowDialog();
    }

    private void OnDeviceDebDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject)?.Item is not DeviceDebRowItem target)
            return;
        new PackageDetailWindow(target.Status) { Owner = this }.ShowDialog();
    }

    private void OnToggleQueueClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (!_vm.IsBrowseTab)
        {
            _vm.EnsureQueueVisible();
            return;
        }
        _vm.IsQueueCollapsed = !_vm.IsQueueCollapsed;
    }

    private void OnToggleLogsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is not null) _vm.IsLogHidden = !_vm.IsLogHidden;
    }

    private UpdaterStateSnapshot? _latestUpdateState;

    private async Task RunStartupUpdateCheckAsync()
    {
        if (MsixRuntime.IsStoreMode)
            return;

        try
        {
            var resp = await UpdaterClient.AutoCheckAsync(ct: _windowCts.Token);
            if (!IsLoaded || !resp.Ok || resp.State is null)
                return;

            _latestUpdateState = resp.State;
            var result = resp.State.LastResult;
            if (resp.State.Triggered &&
                result is { Ok: true, IsUpdateAvailable: true } &&
                !string.IsNullOrWhiteSpace(result.LatestVersion))
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (!IsLoaded) return;
                    var msg = Strings.Format(
                        nameof(Strings.Update_Dialog_MessageFormat),
                        result.LatestVersion,
                        result.CurrentVersion);
                    var choice = AppDialog.Show(
                        this,
                        msg,
                        Strings.Update_Dialog_Title,
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Information);
                    if (choice == MessageBoxResult.Yes)
                    {
                        var targetUrl = string.IsNullOrWhiteSpace(result.ReleaseUrl)
                            ? resp.State.Config.Url
                            : result.ReleaseUrl;
                        _ = UpdaterClient.TryOpenReleasePageAsync(targetUrl, openProgram: null);
                    }
                });
            }
        }
        catch
        {
            // 启动自动检查更新异常必须全量兜底
        }
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var win = new SettingsWindow(
            _vm,
            initialUpdateState: _latestUpdateState,
            onUpdateStateChanged: s => _latestUpdateState = s)
        {
            Owner = this,
        };
        win.ShowDialog();
    }

    private Afc2BootstrapInitialContext CaptureDeviceContext()
    {
        if (_vm is null) return new Afc2BootstrapInitialContext();
        return new Afc2BootstrapInitialContext(
            PreferredUdid: _vm.Device.SelectedDevice?.Udid,
            ManualHost: _vm.Device.ManualHost,
            PortText: _vm.Device.PortText,
            Username: _vm.Device.Username,
            Password: _vm.Device.Password);
    }

    private async Task<(IReadOnlyList<Afc2TargetPackage> Packages, string? Error)> ResolveOpenSshClosureAsync(
        string udid,
        CancellationToken cancellationToken)
    {
        if (_vm is null)
            return ([], Strings.Afc2_OpenSsh_MissingFromRepo);

        var settings = _vm.Settings;
        var targetProfile = settings.TargetProfile;

        return await Task.Run(() =>
        {
            var source = new DatabasePackageSource(_vm.Repository, targetProfile.Arches, _vm.Log);
            var baseProvider = new BasePackageProvider(targetProfile, installed: null, usePreset: settings.UsePresetBase);
            var resolver = new DependencyResolver(source, baseProvider, _vm.Log);
            var resolution = resolver.Resolve([OpenSshBootstrapCatalog.PrimaryPackageId], new ResolveOptions
            {
                MaxNodes = settings.MaxNodes,
                MaxCandidatesPerName = settings.MaxCandidatesPerName,
            });

            if (!resolution.Success || resolution.ToDownload.Count == 0)
                return ((IReadOnlyList<Afc2TargetPackage>)[], Strings.Afc2_OpenSsh_MissingFromRepo);

            var sorted = TopologicalSorter.Sort(resolution.ToDownload.Select(c => c.Package).ToList()).Ordered;
            var pool = _vm.LibraryStore.LoadPool();
            var poolMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in pool)
            {
                if (PoolStore.TryResolveConfinedUnder(AppPaths.PoolDirectory, entry.RelativePath, out var full) &&
                    File.Exists(full))
                {
                    poolMap[$"{entry.PackageId}|{entry.Version}|{entry.Architecture}|{entry.Repo}"] = full;
                    poolMap.TryAdd($"{entry.PackageId}|{entry.Version}", full);
                }
            }

            var packages = new List<Afc2TargetPackage>(sorted.Count);
            var missing = new List<string>();
            foreach (var pkg in sorted)
            {
                var exactKey = $"{pkg.PackageId}|{pkg.Version}|{pkg.Architecture}|{pkg.Repo}";
                var fallbackKey = $"{pkg.PackageId}|{pkg.Version}";
                if (!poolMap.TryGetValue(exactKey, out var localPath) &&
                    !poolMap.TryGetValue(fallbackKey, out localPath))
                {
                    missing.Add($"{pkg.PackageId} ({pkg.Version})");
                    continue;
                }

                packages.Add(new Afc2TargetPackage(
                    PackageId: pkg.PackageId,
                    Version: pkg.Version,
                    DownloadUrl: string.Empty,
                    ExpectedSize: pkg.Size ?? 0,
                    ExpectedMd5: pkg.Md5 ?? string.Empty,
                    LocalFilePath: localPath));
            }

            if (missing.Count > 0)
            {
                var preview = string.Join(", ", missing.Take(5));
                if (missing.Count > 5) preview += $" (+{missing.Count - 5})";
                return ((IReadOnlyList<Afc2TargetPackage>)[], Strings.Format(nameof(Strings.Afc2_OpenSsh_MissingLocalDebsFormat), missing.Count, preview));
            }

            return ((IReadOnlyList<Afc2TargetPackage>)packages, (string?)null);
        }, cancellationToken);
    }

    private void OnOpenAfc2BootstrapClick(object sender, RoutedEventArgs e)
    {
        var runUiCache = _vm?.Settings.DevicePushRunUiCache ?? true;
        var autoRestart = _vm?.Settings.DevicePushAutoRestart ?? true;
        var win = new Afc2BootstrapWindow(
            _vm?.Log,
            targetPackages: null,
            isAfc2Preset: true,
            defaultRunUiCache: runUiCache,
            defaultAutoRestart: autoRestart,
            initialContext: CaptureDeviceContext(),
            resolveOpenSshClosure: ResolveOpenSshClosureAsync)
        {
            Owner = this,
        };
        win.ShowDialog();
    }

    private void OnTargetPresetDropDownOpened(object? sender, EventArgs e)
    {
        _targetWasCustomOnDropDown = _vm?.SelectedTargetPreset?.IsCustom == true;
        _customTargetHandledInSelection = false;
    }

    private void OnTargetPresetDropDownClosed(object? sender, EventArgs e)
    {
        if (_vm is null || !_targetWasCustomOnDropDown || _customTargetHandledInSelection)
            return;

        if (TargetPresetCombo.SelectedItem is TargetPresetOption { IsCustom: true } option &&
            TargetPresetCombo.ItemContainerGenerator.ContainerFromItem(option) is ComboBoxItem { IsMouseOver: true })
        {
            Dispatcher.BeginInvoke(OpenCustomTargetDialog);
        }
    }

    private void OpenCustomTargetDialog()
    {
        if (_vm is null || _openingCustomTargetDialog) return;
        _openingCustomTargetDialog = true;
        try
        {
            var win = new SettingsWindow(
                _vm,
                initialTabIndex: 0,
                initialUpdateState: _latestUpdateState,
                onUpdateStateChanged: s => _latestUpdateState = s)
            {
                Owner = this,
            };
            if (win.ShowDialog() != true && !win.HasAppliedChanges)
                _vm.SyncTargetPresetSelection();
        }
        finally
        {
            _openingCustomTargetDialog = false;
        }
    }

    private static void SelectListBoxItemUnderMouse(ListBox listBox, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep &&
            ItemsControl.ContainerFromElement(listBox, dep) is ListBoxItem item)
        {
            if (item.DataContext is SourceTabViewModel { IsDisabledGroupHeader: true })
                return;
            item.IsSelected = true;
        }
    }

    // ── Sources ──────────────────────────────────────────────────────────────
    private void OnSourcesPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null || e.OriginalSource is not DependencyObject dep) return;
        if (ItemsControl.ContainerFromElement(SourcesList, dep) is ListBoxItem
            {
                DataContext: SourceTabViewModel { IsDisabledGroupHeader: true }
            })
        {
            _vm.Browse.ToggleDisabledSourcesCollapsed();
            e.Handled = true;
        }
    }

    private void OnSourcesPreviewRightButtonDown(object sender, MouseButtonEventArgs e)
        => SelectListBoxItemUnderMouse(SourcesList, e);

    private void OnSourceMenuButtonClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || SourceMenuButton.ContextMenu is not { } menu) return;
        ConfigureSourceMenuItems(BtnMenuEditSource, BtnMenuSyncSource, BtnMenuDownloadAllSource, BtnMenuToggleSource, BtnMenuDeleteSource);
        MenuShortcutIcons.ApplyFromTags(menu);
        menu.PlacementTarget = SourceMenuButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnSourcesContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep &&
            ItemsControl.ContainerFromElement(SourcesList, dep) is ListBoxItem
            {
                DataContext: SourceTabViewModel { IsDisabledGroupHeader: true }
            })
        {
            e.Handled = true;
            return;
        }
        ConfigureSourceMenuItems(CtxEditSource, CtxSyncSource, CtxDownloadAllSource, CtxToggleSource, CtxDeleteSource);
        MenuShortcutIcons.ApplyFromTags(SourcesListContextMenu);
    }

    private void ConfigureSourceMenuItems(MenuItem editItem, MenuItem syncItem, MenuItem downloadAllItem, MenuItem toggleItem, MenuItem deleteItem)
    {
        var selected = _vm?.Browse.SelectedSource;
        var isConcrete = selected is { IsMerged: false, IsDisabledGroupHeader: false };

        syncItem.IsEnabled = selected is not null;
        downloadAllItem.IsEnabled = isConcrete;
        editItem.IsEnabled = isConcrete;
        toggleItem.IsEnabled = isConcrete;
        deleteItem.IsEnabled = isConcrete;
        toggleItem.Header = isConcrete && !selected!.Enabled
            ? Strings.Browse_Source_Enable
            : Strings.Browse_Source_Disable;
    }

    private void OnAddSourceClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var dlg = new SourceEditWindow(existing: null, _vm.Browse.GetExistingSourceNames()) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.ResultDescriptor is { } repo)
            SafeFireAndForget.Run(() => _vm.Browse.SaveSourceAsync(repo), "AddSource", _vm.Log, _vm.SetStatus);
    }

    private void OnEditSourceClick(object sender, RoutedEventArgs e)
    {
        if (_vm?.Browse.SelectedSource is not { IsMerged: false } src || src.ToDescriptor() is not { } desc) return;
        var dlg = new SourceEditWindow(desc, _vm.Browse.GetExistingSourceNames()) { Owner = this };
        if (dlg.ShowDialog() == true && dlg.ResultDescriptor is { } updated)
            SafeFireAndForget.Run(() => _vm.Browse.SaveSourceAsync(updated, dlg.OriginalName), "EditSource", _vm.Log, _vm.SetStatus);
    }

    private void OnSyncSelectedSourceClick(object sender, RoutedEventArgs e)
    {
        if (_vm is not null)
            SafeFireAndForget.Run(() => _vm.Browse.SyncSelectedSourceAsync(), "SyncSource", _vm.Log, _vm.SetStatus);
    }

    private void OnDownloadAllSourceClick(object sender, RoutedEventArgs e)
    {
        if (_vm?.Browse.SelectedSource is not { IsMerged: false, IsDisabledGroupHeader: false } src) return;
        SafeFireAndForget.Run(async () =>
        {
            var summary = await _vm.Browse.ComputeRepoArchiveSummaryAsync(src);
            if (summary.AllRows.Count == 0)
            {
                _vm.SetStatus(Strings.Browse_Source_NoPackagesToArchive);
                AppDialog.Show(
                    this,
                    Strings.Browse_Source_NoPackagesToArchive,
                    Strings.App_Title,
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                return;
            }

            var dlg = new RepoArchiveWindow(summary) { Owner = this };
            if (dlg.ShowDialog() != true) return;

            var packages = dlg.DownloadAllVersions ? summary.AllRows : summary.LatestRows;
            if (packages.Count == 0) return;

            _vm.EnsureQueueVisible();
            _vm.Log.Info($"整源存档入队：源「{summary.RepoName}」共 {packages.Count} 个包（全部版本={dlg.DownloadAllVersions}，自动分组={dlg.AutoGroupName ?? "无"}）");
            _vm.SetStatus(string.Format(CultureInfo.InvariantCulture, Strings.RepoArchive_StartedStatusFormat, packages.Count, summary.RepoName));
            SafeFireAndForget.Run(
                () => _vm.Queue.EnqueuePackagesAsync(packages, summary.RepoPriority, dlg.AutoGroupName),
                "DownloadRepoArchive",
                _vm.Log,
                _vm.SetStatus);
        }, "PrepareRepoArchive", _vm.Log, _vm.SetStatus);
    }

    private void OnToggleSourceEnabledClick(object sender, RoutedEventArgs e)
    {
        if (_vm?.Browse.SelectedSource is { IsMerged: false } src)
            SafeFireAndForget.Run(() => _vm.Browse.ToggleSourceEnabledAsync(src), "ToggleSource", _vm.Log, _vm.SetStatus);
    }

    private void OnDeleteSourceClick(object sender, RoutedEventArgs e)
    {
        if (_vm?.Browse.SelectedSource is not { IsMerged: false } src) return;
        SafeFireAndForget.Run(async () =>
        {
            var pkgCount = await _vm.Browse.CountPackagesForSourceAsync(src.Name);
            var confirm = AppDialog.Show(
                this,
                string.Format(CultureInfo.InvariantCulture, Strings.Browse_ConfirmDeleteSourceWithCountFormat, src.Name, pkgCount),
                Strings.App_Title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm == MessageBoxResult.Yes)
                await _vm.Browse.DeleteSourceAsync(src);
        }, "DeleteSource", _vm.Log, _vm.SetStatus);
    }

    private void OnResetSourcesClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var confirm = AppDialog.Show(
            this,
            Strings.Browse_ConfirmResetSources,
            Strings.App_Title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
            SafeFireAndForget.Run(() => _vm.Browse.ResetDefaultSourcesAsync(), "ResetSources", _vm.Log, _vm.SetStatus);
    }

    // ── Browse Packages ──────────────────────────────────────────────────────
    private PackageItemViewModel? ActiveBrowseContextRow => _browseContextRow ?? _vm?.Browse.SelectedPackage;

    private void SyncBrowseMultiSelectVisual()
    {
        if (_vm is null) return;
        BrowseMultiSelectButton.Tag = _vm.Browse.IsMultiSelectMode ? "Active" : null;
        if (_vm.Browse.IsMultiSelectMode)
        {
            _browseDragCandidateRow = null;
            _browseLastDragRow = null;
            _browseDragMoved = false;
            BrowseGrid.SelectedItem = null;
            _multiBrowseContextMenu ??= new ContextMenu();
            BrowseGrid.ContextMenu = _multiBrowseContextMenu;
        }
        else
        {
            BrowseGrid.ContextMenu = _singleBrowseContextMenu;
        }
    }

    private void SyncBrowseSortIndicators()
    {
        if (_vm is null) return;
        var sort = _vm.Browse.CurrentSort;
        foreach (var col in BrowseGrid.Columns)
        {
            var member = col.SortMemberPath;
            if (string.IsNullOrEmpty(member))
            {
                col.SortDirection = null;
                continue;
            }
            var match = (sort.Field, member) switch
            {
                (BrowseSortField.Name, "Name") => true,
                (BrowseSortField.PackageId, "PackageId") => true,
                (BrowseSortField.Version, "Version") => true,
                (BrowseSortField.Versions, "Versions") => true,
                (BrowseSortField.Section, "Section") => true,
                (BrowseSortField.MinIos, "MinIos") => true,
                (BrowseSortField.Size, "Size") => true,
                (BrowseSortField.Repo, "Repo") => true,
                _ => false,
            };
            col.SortDirection = match
                ? (sort.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending)
                : null;
        }
    }

    private void OnBrowseSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (_vm is null || e.Column.SortMemberPath is not { Length: > 0 } path) return;
        var field = path switch
        {
            "Name" => BrowseSortField.Name,
            "PackageId" => BrowseSortField.PackageId,
            "Version" => BrowseSortField.Version,
            "Versions" => BrowseSortField.Versions,
            "Section" => BrowseSortField.Section,
            "MinIos" => BrowseSortField.MinIos,
            "Size" => BrowseSortField.Size,
            "Repo" => BrowseSortField.Repo,
            _ => (BrowseSortField?)null,
        };
        if (field is not { } f) return;
        _vm.Browse.ToggleSort(f);
        SyncBrowseSortIndicators();
    }

    private void OnToggleBrowseMultiSelectClick(object sender, RoutedEventArgs e)
        => _vm?.Browse.ToggleMultiSelectMode();

    private void OnToggleBrowseExpandClick(object sender, RoutedEventArgs e)
    {
        if (ActiveBrowseContextRow is { IsCollapsibleGroup: true } row)
            _vm?.Browse.ToggleGroup(row);
    }

    private void OnExpandAllBrowseGroupsClick(object sender, RoutedEventArgs e)
        => _vm?.Browse.ExpandAllGroups();

    private void OnCollapseAllBrowseGroupsClick(object sender, RoutedEventArgs e)
        => _vm?.Browse.CollapseAllGroups();

    private void OnBrowsePreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _browseContextRow = null;
        if (_vm is null) return;
        var dep = e.OriginalSource as DependencyObject;
        if (FindAncestor<ScrollBar>(dep) is not null || FindAncestor<DataGridColumnHeader>(dep) is not null)
            return;

        if (FindAncestor<DataGridRow>(dep)?.Item is not PackageItemViewModel row) return;

        var cell = FindAncestor<DataGridCell>(dep);
        if (row.IsCollapsibleGroup && cell is not null && cell.Column.DisplayIndex == 0)
        {
            _vm.Browse.ToggleGroup(row);
            e.Handled = true;
            return;
        }

        if (!_vm.Browse.IsMultiSelectMode)
        {
            if (MultiSelectInputHelper.IsCtrlClick(Keyboard.Modifiers))
            {
                var previous = BrowseGrid.SelectedItem as PackageItemViewModel;
                BrowseGrid.SelectedItem = null;
                _vm.Browse.EnterMultiSelectWithPair(previous, row);
                e.Handled = true;
                return;
            }
            if (MultiSelectInputHelper.IsShiftClick(Keyboard.Modifiers))
            {
                var previous = BrowseGrid.SelectedItem as PackageItemViewModel;
                BrowseGrid.SelectedItem = null;
                _vm.Browse.EnterMultiSelectRange(previous, row);
                e.Handled = true;
                return;
            }
            return;
        }

        if (MultiSelectInputHelper.IsShiftClick(Keyboard.Modifiers))
        {
            BrowseGrid.SelectedItem = null;
            _vm.Browse.EnterMultiSelectRange(null, row);
            e.Handled = true;
            return;
        }

        BrowseGrid.SelectedItem = null;
        _browseDragCandidateRow = row;
        _browseLastDragRow = null;
        _browseDragStartPoint = e.GetPosition(BrowseGrid);
        _browseDragMoved = false;
        BrowseGrid.CaptureMouse();
        e.Handled = true;
    }

    private void OnBrowsePreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_browseDragCandidateRow is null || e.LeftButton != MouseButtonState.Pressed || _vm is null) return;
        var pos = e.GetPosition(BrowseGrid);
        if (!_browseDragMoved)
        {
            if (Math.Abs(pos.X - _browseDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pos.Y - _browseDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            if (!_vm.Browse.BeginDragSelection(_browseDragCandidateRow))
            {
                _browseDragCandidateRow = null;
                BrowseGrid.ReleaseMouseCapture();
                return;
            }
            _browseDragMoved = true;
        }

        if (BrowseGrid.InputHitTest(pos) is DependencyObject hit &&
            FindAncestor<DataGridRow>(hit)?.Item is PackageItemViewModel current &&
            !ReferenceEquals(current, _browseLastDragRow))
        {
            _browseLastDragRow = current;
            _vm.Browse.SelectDragRange(current);
        }
        e.Handled = true;
    }

    private void OnBrowsePreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var candidate = _browseDragCandidateRow;
        var moved = _browseDragMoved;
        _browseDragCandidateRow = null;
        _browseLastDragRow = null;
        _browseDragMoved = false;
        if (BrowseGrid.IsMouseCaptured) BrowseGrid.ReleaseMouseCapture();
        _vm?.Browse.EndDragSelection();
        if (candidate is null || _vm is null) return;

        if (!moved)
        {
            var shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            _vm.Browse.ToggleRowMultiSelection(candidate, extendRange: shift);
        }
        BrowseGrid.SelectedItem = null;
        e.Handled = true;
    }

    private void OnBrowseLostMouseCapture(object sender, MouseEventArgs e)
    {
        _browseDragCandidateRow = null;
        _browseLastDragRow = null;
        _browseDragMoved = false;
        _vm?.Browse.EndDragSelection();
    }

    private void OnBrowseSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.Browse.IsMultiSelectMode)
        {
            if (BrowseGrid.SelectedItems.Count > 0)
                BrowseGrid.SelectedItems.Clear();
            return;
        }
        var items = BrowseGrid.SelectedItems.OfType<PackageItemViewModel>().ToList();
        _vm.Browse.UpdateSelection(items);
    }

    private void OnBrowseContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_vm is null) return;
        _browseContextRow = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject)?.Item as PackageItemViewModel;
        if (!_vm.Browse.IsMultiSelectMode && _browseContextRow is not null && !BrowseGrid.SelectedItems.Contains(_browseContextRow))
        {
            BrowseGrid.SelectedItem = _browseContextRow;
            _vm.Browse.SelectedPackage = _browseContextRow;
        }

        if (_vm.Browse.IsMultiSelectMode)
        {
            if (_multiBrowseContextMenu is null)
            {
                _multiBrowseContextMenu = new ContextMenu();
                _multiBrowseContextMenu.Closed += (_, _) => _browseContextRow = null;
            }
            BrowseGrid.ContextMenu = _multiBrowseContextMenu;
            PopulateMultiBrowseContextMenu(BrowseGrid.ContextMenu);
            return;
        }

        var targets = GetBrowseTargets();
        var ids = targets.Select(t => t.PackageId).Distinct(StringComparer.Ordinal).ToList();
        PopulateAddToGroupSubmenu(BrowseAddToGroupMenu, ids);
        BrowseToggleExpandMenuItem.IsEnabled = _browseContextRow is { IsCollapsibleGroup: true };
        if (_singleBrowseContextMenu is not null)
            MenuShortcutIcons.ApplyFromTags(_singleBrowseContextMenu);
    }

    private void PopulateMultiBrowseContextMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        if (_vm is null) return;

        var targets = GetBrowseTargets();
        var ids = targets.Select(t => t.PackageId).Distinct(StringComparer.Ordinal).ToList();

        var dlDeps = new MenuItem { Header = Strings.Browse_Action_DownloadDeps, Tag = "D", IsEnabled = targets.Count > 0 };
        dlDeps.Click += OnDownloadWithDepsClick;
        menu.Items.Add(dlDeps);

        var dlDirect = new MenuItem { Header = Strings.Browse_Action_DownloadDirect, Tag = "E", IsEnabled = targets.Count > 0 };
        dlDirect.Click += OnDownloadDirectClick;
        menu.Items.Add(dlDirect);

        var pushItem = new MenuItem { Header = Strings.Browse_Action_PushToDevice, Tag = "I", IsEnabled = targets.Count > 0 };
        pushItem.Click += OnPushBrowseToDeviceClick;
        menu.Items.Add(pushItem);

        var resolveItem = new MenuItem { Header = Strings.Browse_Action_ResolveClosure, Tag = "S", IsEnabled = targets.Count > 0 };
        resolveItem.Click += OnResolveClosureClick;
        menu.Items.Add(resolveItem);

        menu.Items.Add(new Separator());

        var addGroupMenu = new MenuItem { Header = Strings.Library_AddToGroup, Tag = "G" };
        PopulateAddToGroupSubmenu(addGroupMenu, ids);
        menu.Items.Add(addGroupMenu);

        var newGroup = new MenuItem { Header = Strings.Library_Menu_NewGroup, Tag = "W", IsEnabled = ids.Count > 0 };
        newGroup.Click += OnBrowseNewGroupClick;
        menu.Items.Add(newGroup);

        menu.Items.Add(new Separator());

        var selectAll = new MenuItem { Header = Strings.Library_Menu_SelectAll, Tag = "A" };
        selectAll.Click += (_, _) => _vm.Browse.SelectAllVisibleRows();
        menu.Items.Add(selectAll);

        var clearSel = new MenuItem { Header = Strings.Library_Menu_ClearSelection, Tag = "Z", IsEnabled = _vm.Browse.MultiSelectedCount > 0 };
        clearSel.Click += (_, _) => _vm.Browse.ClearMultiSelection();
        menu.Items.Add(clearSel);

        menu.Items.Add(new Separator());

        var exitMulti = new MenuItem { Header = Strings.Library_Menu_ExitMultiSelect, Tag = "L" };
        exitMulti.Click += OnToggleBrowseMultiSelectClick;
        menu.Items.Add(exitMulti);

        MenuShortcutIcons.ApplyFromTags(menu);
    }

    private void OnBrowseNewGroupClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var ids = GetBrowseTargets().Select(t => t.PackageId).Distinct(StringComparer.Ordinal).ToList();
        var dlg = new GroupNameWindow(_vm.Library.ValidateNewUserGroupName) { Owner = this };
        if (dlg.ShowDialog() == true)
            SafeFireAndForget.Run(() => _vm.Library.CreateUserGroupAsync(dlg.GroupName, ids), "CreateBrowseGroup", _vm.Log, _vm.SetStatus);
    }

    private void OnBrowseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null || _vm.Browse.IsMultiSelectMode) return;
        if (FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject)?.Item is not PackageItemViewModel pkg)
            return;
        BrowseGrid.SelectedItem = pkg;
        _vm.Browse.SelectedPackage = pkg;

        switch (_vm.Settings.BrowseDoubleClickAction)
        {
            case "preview_closure":
                OnResolveClosureClick(sender, e);
                break;
            case "show_detail":
                new PackageDetailWindow(pkg) { Owner = this }.ShowDialog();
                break;
            default:
                OnDownloadWithDepsClick(sender, e);
                break;
        }
    }

    private void OnOpenDetailClick(object sender, RoutedEventArgs e)
    {
        if (_vm?.Browse.SelectedPackage is { } pkg)
            new PackageDetailWindow(pkg) { Owner = this }.ShowDialog();
    }

    private void OnClearBrowseSearchClick(object sender, RoutedEventArgs e)
        => _vm?.Browse.ClearSearch();

    private void OnBrowseSearchOptionsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button btn || btn.ContextMenu is not { } menu) return;
        SyncSearchMatchMenuChecks(BrowseModeContains, BrowseModePrefix, BrowseModeExact, _vm.Browse.SearchOptions.Mode);
        menu.PlacementTarget = btn;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnBrowseSearchModeContains(object sender, RoutedEventArgs e) => SetBrowseSearchMode(SearchMatchMode.Contains);
    private void OnBrowseSearchModePrefix(object sender, RoutedEventArgs e) => SetBrowseSearchMode(SearchMatchMode.Prefix);
    private void OnBrowseSearchModeExact(object sender, RoutedEventArgs e) => SetBrowseSearchMode(SearchMatchMode.Exact);

    private void SetBrowseSearchMode(SearchMatchMode mode)
    {
        if (_vm is null) return;
        _vm.Browse.SearchOptions.Mode = mode;
        SyncSearchMatchMenuChecks(BrowseModeContains, BrowseModePrefix, BrowseModeExact, mode);
    }

    private static void SyncSearchMatchMenuChecks(MenuItem contains, MenuItem prefix, MenuItem exact, SearchMatchMode mode)
    {
        contains.IsChecked = mode == SearchMatchMode.Contains;
        prefix.IsChecked = mode == SearchMatchMode.Prefix;
        exact.IsChecked = mode == SearchMatchMode.Exact;
    }

    private void OnCopyBrowsePackageIdClick(object sender, RoutedEventArgs e)
    {
        if (_vm?.Browse.SelectedPackage is { } pkg)
            CopyToClipboard(pkg.PackageId);
    }

    private static void CopyToClipboard(string? text)
        => SafeClipboard.TrySetText(text);

    private void OnResolveClosureClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var targets = GetBrowseTargets();
        if (targets.Count == 0)
        {
            _vm.SetStatus(Strings.Browse_NoPackageSelected);
            return;
        }

        SafeFireAndForget.Run(async () =>
        {
            var (resolution, effectiveTarget) = await _vm.Browse.ResolveClosureWithTargetAsync(targets);
            var dlg = new ClosureWindow(effectiveTarget, resolution, _vm.Settings.LastExportDirectory)
            {
                Owner = this,
            };
            if (dlg.ShowDialog() != true) return;

            if (dlg.ActionResult == ClosureActionResult.EnqueueOnly)
            {
                _vm.EnsureQueueVisible();
                SafeFireAndForget.Run(() => _vm.Queue.EnqueueResolutionAsync(resolution, effectiveTarget: effectiveTarget), "EnqueueClosure", _vm.Log, _vm.SetStatus);
            }
            else if (dlg.ActionResult == ClosureActionResult.DownloadAndExport && !string.IsNullOrWhiteSpace(dlg.SelectedExportDirectory))
            {
                _vm.UpdateSettings(_vm.Settings with { LastExportDirectory = dlg.SelectedExportDirectory });
                _vm.EnsureQueueVisible();
                SafeFireAndForget.Run(() => _vm.Queue.EnqueueResolutionAsync(resolution, dlg.SelectedExportDirectory, effectiveTarget), "DownloadAndExport", _vm.Log, _vm.SetStatus);
            }
            else if (dlg.ActionResult == ClosureActionResult.DownloadAndPackTar)
            {
                _vm.EnsureQueueVisible();
                SafeFireAndForget.Run(() => _vm.Queue.EnqueueResolutionAsync(resolution, exportDirectory: null, effectiveTarget: effectiveTarget, packAutoInstallTar: true), "DownloadAndPackTar", _vm.Log, _vm.SetStatus);
            }
            else if (dlg.ActionResult == ClosureActionResult.PushToDevice)
            {
                await OpenPushPackagesWindowAsync(resolution.ToDownload.Select(r => r.Package).ToList());
            }
        }, "ResolveClosure", _vm.Log, _vm.SetStatus);
    }

    private void OnDownloadWithDepsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var targets = GetBrowseTargets();
        if (targets.Count == 0)
        {
            _vm.SetStatus(Strings.Browse_NoPackageSelected);
            return;
        }

        SafeFireAndForget.Run(async () =>
        {
            var (resolution, effectiveTarget) = await _vm.Browse.ResolveClosureWithTargetAsync(targets);
            if (!resolution.Success || resolution.ToDownload.Count == 0)
            {
                var dlg = new ClosureWindow(effectiveTarget, resolution, _vm.Settings.LastExportDirectory)
                {
                    Owner = this,
                };
                dlg.ShowDialog();
                return;
            }

            _vm.EnsureQueueVisible();
            SafeFireAndForget.Run(() => _vm.Queue.EnqueueResolutionAsync(resolution, effectiveTarget: effectiveTarget), "DownloadWithDeps", _vm.Log, _vm.SetStatus);
        }, "DownloadWithDepsResolve", _vm.Log, _vm.SetStatus);
    }

    private void OnPushBrowseToDeviceClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var targets = GetBrowseTargets();
        if (targets.Count == 0)
        {
            _vm.SetStatus(Strings.Browse_NoPackageSelected);
            return;
        }

        SafeFireAndForget.Run(async () =>
        {
            var (resolution, effectiveTarget) = await _vm.Browse.ResolveClosureWithTargetAsync(targets);
            if (!resolution.Success || resolution.ToDownload.Count == 0)
            {
                var dlg = new ClosureWindow(effectiveTarget, resolution, _vm.Settings.LastExportDirectory)
                {
                    Owner = this,
                };
                dlg.ShowDialog();
                return;
            }

            await OpenPushPackagesWindowAsync(resolution.ToDownload.Select(r => r.Package).ToList());
        }, "PushBrowseToDevice", _vm.Log, _vm.SetStatus);
    }

    private void OnPushLibraryToDeviceClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var rows = _vm.Library.GetActiveTargetRows();
        if (rows.Count == 0)
        {
            _vm.SetStatus(Strings.Library_NoRowSelected);
            return;
        }

        var rawGroups = _vm.Library.RawGroups;
        var rawPool = _vm.Library.RawPool;

        SafeFireAndForget.Run(async () =>
        {
            var targets = await Task.Run(() =>
            {
                var repos = _vm.Repository.LoadRepos()
                    .ToDictionary(r => r.Name, r => r.BaseUrl, StringComparer.OrdinalIgnoreCase);
                PackageLookup? lookup = rows.Any(r => r.IsGroup)
                    ? PackageLookup.Build(_vm.Repository.LoadAll())
                    : null;
                var result = new List<Afc2TargetPackage>(rows.Count);
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var row in rows)
                {
                    if (row.IsGroup)
                    {
                        var matchingGroup = rawGroups
                            .Where(g => row.GroupIds.Contains(g.Id))
                            .OrderByDescending(g => g.Id)
                            .FirstOrDefault();
                        if (matchingGroup is null || lookup is null)
                            continue;

                        var planned = LibraryExportPlanner.Build(
                            matchingGroup.Items, rawPool, lookup, AppPaths.PoolDirectory, _vm.Log);
                        foreach (var item in planned)
                        {
                            var repoText = item.Repo ?? "";
                            if (string.IsNullOrWhiteSpace(item.PackageId) ||
                                !seen.Add($"{item.PackageId}\u0000{item.Version}\u0000{item.Architecture}\u0000{repoText}"))
                            {
                                continue;
                            }

                            string? localPath = !string.IsNullOrWhiteSpace(item.PoolPath) && File.Exists(item.PoolPath)
                                ? item.PoolPath
                                : null;
                            var pkg = lookup.Find(item.PackageId, item.Version, item.Architecture, repoText)
                                ?? _vm.Repository.Find(item.PackageId, item.Version, item.Architecture, repoText);
                            var url = "";
                            long expectedSize = localPath is not null ? new FileInfo(localPath).Length : 0;
                            var expectedMd5 = "";
                            if (pkg is not null)
                            {
                                expectedSize = pkg.Size ?? expectedSize;
                                expectedMd5 = pkg.Md5 ?? "";
                                if (repos.TryGetValue(pkg.Repo, out var baseUrl) &&
                                    DebFetcher.TryBuildUrl(pkg, baseUrl, out var builtUrl, out _))
                                {
                                    url = builtUrl;
                                }
                            }

                            if (localPath is null && string.IsNullOrWhiteSpace(url))
                                continue;

                            result.Add(new Afc2TargetPackage(
                                PackageId: item.PackageId,
                                Version: item.Version,
                                DownloadUrl: url,
                                ExpectedSize: expectedSize,
                                ExpectedMd5: expectedMd5,
                                LocalFilePath: localPath));
                        }
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(row.PackageId) ||
                        !seen.Add($"{row.PackageId}\u0000{row.VersionText}\u0000{row.Architecture}\u0000{row.RepoText}"))
                    {
                        continue;
                    }

                    string? singleLocalPath = null;
                    if (!string.IsNullOrWhiteSpace(row.RelativePath) &&
                        PoolStore.TryResolveConfinedUnder(AppPaths.PoolDirectory, row.RelativePath, out var full) &&
                        File.Exists(full))
                    {
                        singleLocalPath = full;
                    }

                    var singlePkg = _vm.Repository.Find(row.PackageId, row.VersionText, row.Architecture, row.RepoText);
                    var singleUrl = "";
                    long singleExpectedSize = row.Bytes;
                    var singleExpectedMd5 = "";
                    if (singlePkg is not null)
                    {
                        singleExpectedSize = singlePkg.Size ?? row.Bytes;
                        singleExpectedMd5 = singlePkg.Md5 ?? "";
                        if (repos.TryGetValue(singlePkg.Repo, out var baseUrl) &&
                            DebFetcher.TryBuildUrl(singlePkg, baseUrl, out var builtUrl, out _))
                        {
                            singleUrl = builtUrl;
                        }
                    }

                    if (singleLocalPath is null && string.IsNullOrWhiteSpace(singleUrl))
                        continue;

                    result.Add(new Afc2TargetPackage(
                        PackageId: row.PackageId,
                        Version: row.VersionText,
                        DownloadUrl: singleUrl,
                        ExpectedSize: singleExpectedSize,
                        ExpectedMd5: singleExpectedMd5,
                        LocalFilePath: singleLocalPath));
                }
                return result;
            });

            if (targets.Count == 0)
            {
                _vm.SetStatus(Strings.Library_NoRowSelected);
                return;
            }

            await Dispatcher.InvokeAsync(() =>
            {
                var win = new Afc2BootstrapWindow(
                    _vm.Log,
                    targetPackages: targets,
                    isAfc2Preset: false,
                    defaultRunUiCache: _vm.Settings.DevicePushRunUiCache,
                    defaultAutoRestart: _vm.Settings.DevicePushAutoRestart,
                    initialContext: CaptureDeviceContext())
                {
                    Owner = this,
                };
                win.ShowDialog();
            });
        }, "PushLibraryToDevice", _vm.Log, _vm.SetStatus);
    }

    private async Task OpenPushPackagesWindowAsync(IReadOnlyList<PackageRow> packages)
    {
        if (_vm is null || packages.Count == 0)
            return;

        var targets = await Task.Run(() =>
        {
            var sorted = TopologicalSorter.Sort(packages).Ordered;
            var repos = _vm.Repository.LoadRepos()
                .ToDictionary(r => r.Name, r => r.BaseUrl, StringComparer.OrdinalIgnoreCase);
            var pool = _vm.LibraryStore.LoadPool();
            var poolMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in pool)
            {
                var key = $"{entry.PackageId}|{entry.Version}|{entry.Architecture}|{entry.Repo}";
                if (PoolStore.TryResolveConfinedUnder(AppPaths.PoolDirectory, entry.RelativePath, out var full) &&
                    File.Exists(full))
                {
                    poolMap[key] = full;
                }
            }

            var list = new List<Afc2TargetPackage>(sorted.Count);
            foreach (var pkg in sorted)
            {
                var key = $"{pkg.PackageId}|{pkg.Version}|{pkg.Architecture}|{pkg.Repo}";
                poolMap.TryGetValue(key, out var localPath);

                var url = "";
                string? urlError = null;
                if (repos.TryGetValue(pkg.Repo, out var baseUrl))
                {
                    if (DebFetcher.TryBuildUrl(pkg, baseUrl, out var builtUrl, out var buildErr))
                        url = builtUrl;
                    else
                        urlError = buildErr;
                }
                else
                {
                    urlError = $"未找到源 {pkg.Repo}";
                }

                if (localPath is null && string.IsNullOrWhiteSpace(url))
                {
                    _vm.Log.Write($"[push] 跳过无本地缓存且无法构造下载地址的包：{pkg.PackageId} ({pkg.Version})，原因：{urlError}");
                    continue;
                }

                list.Add(new Afc2TargetPackage(
                    PackageId: pkg.PackageId,
                    Version: pkg.Version,
                    DownloadUrl: url,
                    ExpectedSize: pkg.Size ?? 0,
                    ExpectedMd5: pkg.Md5 ?? "",
                    LocalFilePath: localPath));
            }
            return list;
        });

        if (targets.Count == 0)
        {
            _vm.SetStatus(Strings.Browse_NoPackageSelected);
            return;
        }

        await Dispatcher.InvokeAsync(() =>
        {
            var win = new Afc2BootstrapWindow(
                _vm.Log,
                targetPackages: targets,
                isAfc2Preset: false,
                defaultRunUiCache: _vm.Settings.DevicePushRunUiCache,
                defaultAutoRestart: _vm.Settings.DevicePushAutoRestart,
                initialContext: CaptureDeviceContext())
            {
                Owner = this,
            };
            win.ShowDialog();
        });
    }

    private void OnDownloadDirectClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var targets = GetBrowseTargets();
        if (targets.Count == 0)
        {
            _vm.SetStatus(Strings.Browse_NoPackageSelected);
            return;
        }

        var rows = targets.Select(t => t.Row).ToList();
        _vm.EnsureQueueVisible();
        SafeFireAndForget.Run(
            () => _vm.Queue.EnqueuePackagesAsync(rows, targets[0].RepoPriority),
            "DownloadDirectDebs",
            _vm.Log,
            _vm.SetStatus);
    }

    private List<PackageItemViewModel> GetBrowseTargets()
        => _vm?.Browse.GetActiveTargetPackages().ToList() ?? [];

    // ── Library & Custom Groups ──────────────────────────────────────────────
    private LibraryRowItem? ActiveContextRow => _contextRow ?? _vm?.Library.SelectedRow;

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
        => WpfTreeHelper.FindVisualParent<T>(current);

    private void SyncLibraryMultiSelectVisual()
    {
        if (_vm is null) return;
        LibraryMultiSelectButton.Tag = _vm.Library.IsMultiSelectMode ? "Active" : null;
        if (_vm.Library.IsMultiSelectMode)
        {
            _dragCandidateRow = null;
            _lastDragRow = null;
            _dragMoved = false;
            LibraryGrid.SelectedItem = null;
            _multiLibraryContextMenu ??= BuildMultiLibraryContextMenu();
            LibraryGrid.ContextMenu = _multiLibraryContextMenu;
        }
        else
        {
            LibraryGrid.ContextMenu = _singleLibraryContextMenu;
        }
    }

    private void SyncLibrarySortIndicators()
    {
        if (_vm is null) return;
        var sort = _vm.Library.CurrentSort;
        foreach (var col in LibraryGrid.Columns)
        {
            var member = col.SortMemberPath;
            if (string.IsNullOrEmpty(member))
            {
                col.SortDirection = null;
                continue;
            }
            var match = (sort.Field, member) switch
            {
                (LibrarySortField.Name, "Name") => true,
                (LibrarySortField.Version, "Version") => true,
                (LibrarySortField.Repo, "Repo") => true,
                (LibrarySortField.Compatibility, "Compatibility") => true,
                (LibrarySortField.Size, "Size") => true,
                (LibrarySortField.Time, "Time") => true,
                _ => false,
            };
            col.SortDirection = match
                ? (sort.Descending ? ListSortDirection.Descending : ListSortDirection.Ascending)
                : null;
        }
    }

    private void OnLibrarySorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (_vm is null) return;
        if (e.Column.SortMemberPath is not { Length: > 0 } path) return;
        var field = path switch
        {
            "Name" => LibrarySortField.Name,
            "Version" => LibrarySortField.Version,
            "Repo" => LibrarySortField.Repo,
            "Compatibility" => LibrarySortField.Compatibility,
            "Size" => LibrarySortField.Size,
            "Time" => LibrarySortField.Time,
            _ => (LibrarySortField?)null,
        };
        if (field is not { } f) return;
        _vm.Library.ToggleSort(f);
        SyncLibrarySortIndicators();
    }

    private void OnToggleLibraryMultiSelectClick(object sender, RoutedEventArgs e)
        => _vm?.Library.ToggleMultiSelectMode();

    private void OnClearLibrarySearchClick(object sender, RoutedEventArgs e)
        => _vm?.Library.ClearSearch();

    private void OnLibrarySearchOptionsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || sender is not Button btn || btn.ContextMenu is not { } menu) return;
        SyncSearchMatchMenuChecks(LibraryModeContains, LibraryModePrefix, LibraryModeExact, _vm.Library.SearchOptions.Mode);
        menu.PlacementTarget = btn;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnLibrarySearchModeContains(object sender, RoutedEventArgs e) => SetLibrarySearchMode(SearchMatchMode.Contains);
    private void OnLibrarySearchModePrefix(object sender, RoutedEventArgs e) => SetLibrarySearchMode(SearchMatchMode.Prefix);
    private void OnLibrarySearchModeExact(object sender, RoutedEventArgs e) => SetLibrarySearchMode(SearchMatchMode.Exact);

    private void SetLibrarySearchMode(SearchMatchMode mode)
    {
        if (_vm is null) return;
        _vm.Library.SearchOptions.Mode = mode;
        SyncSearchMatchMenuChecks(LibraryModeContains, LibraryModePrefix, LibraryModeExact, mode);
    }

    private void OnLibraryPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _contextRow = null;
        if (_vm is null) return;
        var dep = e.OriginalSource as DependencyObject;
        if (FindAncestor<ScrollBar>(dep) is not null || FindAncestor<DataGridColumnHeader>(dep) is not null)
            return;

        if (FindAncestor<DataGridRow>(dep)?.Item is not LibraryRowItem row) return;

        // 点击指示列可折叠组行时优先切换折叠状态
        var cell = FindAncestor<DataGridCell>(dep);
        if (row.IsCollapsibleGroup && cell is not null && cell.Column.DisplayIndex == 0)
        {
            _vm.Library.ToggleGroup(row);
            e.Handled = true;
            return;
        }

        if (!_vm.Library.IsMultiSelectMode)
        {
            if (row.IsCollapsibleGroup)
            {
                LibraryGrid.SelectedItem = row;
                _vm.Library.SelectedRow = row;
                _vm.Library.ToggleGroup(row);
                e.Handled = true;
                return;
            }
            if (!row.IsGroup && MultiSelectInputHelper.IsCtrlClick(Keyboard.Modifiers))
            {
                var previous = LibraryGrid.SelectedItem as LibraryRowItem ?? _vm.Library.SelectedRow;
                LibraryGrid.SelectedItem = null;
                _vm.Library.EnterMultiSelectWithPair(previous, row);
                e.Handled = true;
                return;
            }
            if (!row.IsGroup && MultiSelectInputHelper.IsShiftClick(Keyboard.Modifiers))
            {
                var previous = LibraryGrid.SelectedItem as LibraryRowItem ?? _vm.Library.SelectedRow;
                LibraryGrid.SelectedItem = null;
                _vm.Library.EnterMultiSelectRange(previous, row);
                e.Handled = true;
                return;
            }
            return;
        }

        if (!row.IsGroup && MultiSelectInputHelper.IsShiftClick(Keyboard.Modifiers))
        {
            LibraryGrid.SelectedItem = null;
            _vm.Library.EnterMultiSelectRange(null, row);
            e.Handled = true;
            return;
        }

        LibraryGrid.SelectedItem = null;
        _dragCandidateRow = row;
        _lastDragRow = null;
        _dragStartPoint = e.GetPosition(LibraryGrid);
        _dragMoved = false;
        LibraryGrid.CaptureMouse();
        e.Handled = true;
    }

    private void OnLibraryPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCandidateRow is null || e.LeftButton != MouseButtonState.Pressed || _vm is null) return;
        var pos = e.GetPosition(LibraryGrid);
        if (!_dragMoved)
        {
            if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            if (!_vm.Library.BeginDragSelection(_dragCandidateRow))
            {
                _dragCandidateRow = null;
                LibraryGrid.ReleaseMouseCapture();
                return;
            }
            _dragMoved = true;
        }

        if (LibraryGrid.InputHitTest(pos) is DependencyObject hit &&
            FindAncestor<DataGridRow>(hit)?.Item is LibraryRowItem current &&
            !ReferenceEquals(current, _lastDragRow))
        {
            _lastDragRow = current;
            _vm.Library.SelectDragRange(current);
        }
        e.Handled = true;
    }

    private void OnLibraryPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var candidate = _dragCandidateRow;
        var moved = _dragMoved;
        _dragCandidateRow = null;
        _lastDragRow = null;
        _dragMoved = false;
        if (LibraryGrid.IsMouseCaptured) LibraryGrid.ReleaseMouseCapture();
        _vm?.Library.EndDragSelection();
        if (candidate is null || _vm is null) return;

        if (!moved)
        {
            var shift = (Keyboard.Modifiers & ModifierKeys.Shift) == ModifierKeys.Shift;
            _vm.Library.ToggleRowMultiSelection(candidate, extendRange: shift);
        }
        LibraryGrid.SelectedItem = null;
        e.Handled = true;
    }

    private void OnLibraryLostMouseCapture(object sender, MouseEventArgs e)
    {
        _dragCandidateRow = null;
        _lastDragRow = null;
        _dragMoved = false;
        _vm?.Library.EndDragSelection();
    }

    private void OnLibrarySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.Library.IsMultiSelectMode)
        {
            if (LibraryGrid.SelectedItems.Count > 0)
                LibraryGrid.SelectedItems.Clear();
            return;
        }
        _vm.Library.UpdateSelection(LibraryGrid.SelectedItems.OfType<LibraryRowItem>().ToList());
    }

    private void OnLibraryContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_vm is null) return;
        _contextRow = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject)?.Item as LibraryRowItem;
        if (!_vm.Library.IsMultiSelectMode && _contextRow is not null && !LibraryGrid.SelectedItems.Contains(_contextRow))
        {
            LibraryGrid.SelectedItem = _contextRow;
            _vm.Library.SelectedRow = _contextRow;
        }

        if (_vm.Library.IsMultiSelectMode)
        {
            LibraryGrid.ContextMenu = _multiLibraryContextMenu ??= BuildMultiLibraryContextMenu();
            PopulateMultiLibraryContextMenu(LibraryGrid.ContextMenu);
            return;
        }

        var ids = _vm.Library.GetSelectedLibraryPackageIds();
        PopulateAddToGroupSubmenu(LibraryAddToGroupMenu, ids);

        var canRemoveFromCurrent = _vm.Library.IsCustomGroupSelected && ids.Count > 0;
        LibraryRemoveFromGroupMenuItem.IsEnabled = canRemoveFromCurrent;
        LibraryRemoveFromGroupMenuItem.Visibility = _vm.Library.IsCustomGroupSelected ? Visibility.Visible : Visibility.Collapsed;
        if (_singleLibraryContextMenu is not null)
            MenuShortcutIcons.ApplyFromTags(_singleLibraryContextMenu);
    }

    private ContextMenu BuildMultiLibraryContextMenu()
    {
        var menu = new ContextMenu();
        menu.Closed += (_, _) => _contextRow = null;
        return menu;
    }

    private void PopulateMultiLibraryContextMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        if (_vm is null) return;

        var ids = _vm.Library.GetSelectedLibraryPackageIds();
        var pushItem = new MenuItem { Header = Strings.Library_Action_PushToDevice, Tag = "I", IsEnabled = ids.Count > 0 || _vm.Library.GetActiveTargetRows().Count > 0 };
        pushItem.Click += OnPushLibraryToDeviceClick;
        menu.Items.Add(pushItem);

        var exportItem = new MenuItem { Header = Strings.Library_Action_Export, Tag = "E", IsEnabled = ids.Count > 0 || _vm.Library.GetActiveTargetRows().Count > 0 };
        exportItem.Click += OnExportLibraryClick;
        menu.Items.Add(exportItem);

        var packTarItem = new MenuItem { Header = Strings.Library_Action_PackAutoInstallTar, Tag = "T", IsEnabled = ids.Count > 0 || _vm.Library.GetActiveTargetRows().Count > 0 };
        packTarItem.Click += OnPackLibraryAutoInstallTarClick;
        menu.Items.Add(packTarItem);

        var addGroupMenu = new MenuItem { Header = Strings.Library_AddToGroup, Tag = "G" };
        PopulateAddToGroupSubmenu(addGroupMenu, ids);
        menu.Items.Add(addGroupMenu);

        var newGroup = new MenuItem { Header = Strings.Library_Menu_NewGroup, Tag = "W" };
        newGroup.Click += OnNewGroupClick;
        menu.Items.Add(newGroup);

        var manageGroup = new MenuItem { Header = Strings.Library_ManageGroups, Tag = "M" };
        manageGroup.Click += OnManageGroupsClick;
        menu.Items.Add(manageGroup);

        if (_vm.Library.IsCustomGroupSelected)
        {
            var removeGroup = new MenuItem
            {
                Header = Strings.Library_RemoveFromCurrentGroup,
                Tag = "K",
                IsEnabled = ids.Count > 0,
            };
            removeGroup.Click += OnRemoveFromCurrentGroupClick;
            menu.Items.Add(removeGroup);
        }

        menu.Items.Add(new Separator());

        var hasDeletable = _vm.Library.GetSelectedDeleteableGroupIds().Count > 0 ||
                           _vm.Library.GetSelectedDeleteablePoolKeys().Count > 0;
        var deleteRuns = new MenuItem
        {
            Header = Strings.Library_Action_DeleteGroup,
            Tag = "D",
            IsEnabled = hasDeletable,
        };
        deleteRuns.Click += OnDeleteLibraryGroupClick;
        menu.Items.Add(deleteRuns);

        var deleteFiles = new MenuItem
        {
            Header = Strings.Library_Action_DeleteFilesAndRecords,
            Tag = "X",
            IsEnabled = hasDeletable,
        };
        deleteFiles.Click += OnDeleteLibraryFilesAndRecordsClick;
        menu.Items.Add(deleteFiles);

        var deleteMissing = new MenuItem { Header = Strings.Library_Action_DeleteMissing, Tag = "P" };
        deleteMissing.Click += OnDeleteMissingRecordsClick;
        menu.Items.Add(deleteMissing);

        menu.Items.Add(new Separator());

        var selectAll = new MenuItem { Header = Strings.Library_Menu_SelectAll, Tag = "A" };
        selectAll.Click += (_, _) => _vm.Library.SelectAllVisibleRows();
        menu.Items.Add(selectAll);

        var clearSel = new MenuItem { Header = Strings.Library_Menu_ClearSelection, Tag = "Z", IsEnabled = _vm.Library.MultiSelectedCount > 0 };
        clearSel.Click += (_, _) => _vm.Library.ClearMultiSelection();
        menu.Items.Add(clearSel);

        menu.Items.Add(new Separator());

        var exitMulti = new MenuItem { Header = Strings.Library_Menu_ExitMultiSelect, Tag = "L" };
        exitMulti.Click += OnToggleLibraryMultiSelectClick;
        menu.Items.Add(exitMulti);

        MenuShortcutIcons.ApplyFromTags(menu);
    }

    private void OnNewGroupClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var ids = _vm.Library.GetSelectedLibraryPackageIds();
        var dlg = new GroupNameWindow(_vm.Library.ValidateNewUserGroupName) { Owner = this };
        if (dlg.ShowDialog() == true)
            SafeFireAndForget.Run(() => _vm.Library.CreateUserGroupAsync(dlg.GroupName, ids), "CreateGroup", _vm.Log, _vm.SetStatus);
    }

    private void OnExpandAllGroupsClick(object sender, RoutedEventArgs e) => _vm?.Library.ExpandAllGroups();
    private void OnCollapseAllGroupsClick(object sender, RoutedEventArgs e) => _vm?.Library.CollapseAllGroups();
    private void OnCycleMissingFilterClick(object sender, RoutedEventArgs e) => _vm?.Library.CycleMissingFilter();

    private void OnDeleteMissingRecordsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var confirm = AppDialog.Show(
            this,
            Strings.Library_ConfirmDeleteMissing,
            Strings.App_Title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
            SafeFireAndForget.Run(() => _vm.Library.DeleteMissingRecordsAsync(), "DeleteMissingRecords", _vm.Log, _vm.SetStatus);
    }

    private void OnCopyLibraryNameClick(object sender, RoutedEventArgs e) => CopyToClipboard(ActiveContextRow?.NameText);
    private void OnCopyLibraryPackageIdClick(object sender, RoutedEventArgs e) => CopyToClipboard(ActiveContextRow?.PackageId);
    private void OnCopyLibraryVersionClick(object sender, RoutedEventArgs e) => CopyToClipboard(ActiveContextRow?.VersionText);

    private void OnCopyLibraryPathClick(object sender, RoutedEventArgs e)
    {
        if (ActiveContextRow is { RelativePath: { Length: > 0 } rel }
            && PoolStore.TryResolveConfinedUnder(AppPaths.PoolDirectory, rel, out var full))
        {
            CopyToClipboard(full);
        }
    }

    private void OnCopyLibraryRowClick(object sender, RoutedEventArgs e)
    {
        if (ActiveContextRow is not { } row) return;
        CopyToClipboard($"{row.NameText}\t{row.PackageId}\t{row.VersionText}\t{row.RepoText}\t{row.SizeText}\t{row.CreatedAtText}");
    }

    private void PopulateAddToGroupSubmenu(
        MenuItem parentMenu,
        IReadOnlyList<string> packageIds)
    {
        parentMenu.Items.Clear();
        parentMenu.IsEnabled = packageIds.Count > 0;
        if (_vm is null || packageIds.Count == 0) return;

        var groups = _vm.Library.UserGroups.Groups;
        if (groups.Count == 0)
        {
            parentMenu.Items.Add(new MenuItem
            {
                Header = Strings.Library_AddToGroup_NoneYet,
                IsEnabled = false,
            });
        }
        else
        {
            foreach (var g in groups)
            {
                var groupName = g.Name;
                var item = new MenuItem { Header = groupName };
                item.Click += (_, _) =>
                    SafeFireAndForget.Run(() => _vm.Library.AddPackagesToGroupAsync(groupName, packageIds), "AddToGroup", _vm.Log, _vm.SetStatus);
                parentMenu.Items.Add(item);
            }
        }

        parentMenu.Items.Add(new Separator());
        var manageItem = new MenuItem { Header = Strings.Library_AddToGroup_NewOrManage };
        manageItem.Click += (_, _) => OpenGroupManagerDialog();
        parentMenu.Items.Add(manageItem);
    }

    private void OpenGroupManagerDialog()
    {
        if (_vm is null) return;
        var dlg = new GroupManagerWindow(
            _vm.Library.UserGroups,
            _vm.Library.CurrentCustomGroupName)
        {
            Owner = this,
        };
        dlg.ShowDialog();
        if (dlg.ResultFile is { } updated)
        {
            SafeFireAndForget.Run(
                () => _vm.Library.SaveUserGroupsAsync(updated, dlg.SelectedGroup),
                "SaveUserGroups",
                _vm.Log,
                _vm.SetStatus);
        }
    }

    private void OnRemoveFromCurrentGroupClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _vm.Library.CurrentCustomGroupName is not { } groupName) return;
        var ids = _vm.Library.GetSelectedLibraryPackageIds();
        if (ids.Count == 0) return;
        SafeFireAndForget.Run(() => _vm.Library.RemovePackagesFromGroupAsync(groupName, ids), "RemoveFromGroup", _vm.Log, _vm.SetStatus);
    }

    private void RevealPath(string path, string operationName)
        => SafeFireAndForget.Run(() => RevealPathCoreAsync(path), operationName, _vm?.Log, _vm is null ? null : _vm.SetStatus);

    private async Task RevealPathCoreAsync(string path)
    {
        var result = await ShellFolderOpener.RevealAsync(path);
        if (result.Ok || result.SkippedBusy)
            return;

        var message = string.Format(
            CultureInfo.InvariantCulture,
            result.LowIntegrityBlocked
                ? Strings.Main_Status_OpenFilePathLowIntegrityFormat
                : Strings.Main_Status_OpenFilePathFailedFormat,
            path);
        _vm?.Log.Error(message);
        _vm?.SetStatus(message);
    }

    private void OnLibraryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null || _vm.Library.IsMultiSelectMode) return;
        if (FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject)?.Item is not LibraryRowItem row)
            return;
        if (row is { IsGroup: false, RelativePath: { Length: > 0 } rel }
            && PoolStore.TryResolveConfinedUnder(AppPaths.PoolDirectory, rel, out var full))
        {
            RevealPath(full, "RevealLibraryFile");
        }
    }

    private void OnToggleLibraryExpandClick(object sender, RoutedEventArgs e)
    {
        if (ActiveContextRow is { IsCollapsibleGroup: true } row)
            _vm?.Library.ToggleGroup(row);
    }

    private void OnManageGroupsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        OpenGroupManagerDialog();
    }

    private void OnExportLibraryClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.Library.GetActiveTargetRows().Count == 0)
        {
            _vm.SetStatus(Strings.Library_NoRowSelected);
            return;
        }
        var dlg = new OpenFolderDialog { Title = Strings.Export_SelectFolderTitle };
        if (!string.IsNullOrWhiteSpace(_vm.Settings.LastExportDirectory))
            dlg.InitialDirectory = _vm.Settings.LastExportDirectory;
        if (dlg.ShowDialog(this) != true) return;

        _vm.UpdateSettings(_vm.Settings with { LastExportDirectory = dlg.FolderName });
        SafeFireAndForget.Run(() => _vm.Library.ExportSelectedAsync(dlg.FolderName), "ExportLibrary", _vm.Log, _vm.SetStatus);
    }

    private void OnPackLibraryAutoInstallTarClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.Library.GetActiveTargetRows().Count == 0)
        {
            _vm.SetStatus(Strings.Library_NoRowSelected);
            return;
        }
        SafeFireAndForget.Run(() => _vm.Library.PackSelectedToAutoInstallTarAsync(), "PackLibraryAutoInstallTar", _vm.Log, _vm.SetStatus);
    }

    private void OnDeleteLibraryGroupClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var groupIds = _vm.Library.GetSelectedDeleteableGroupIds();
        var poolKeys = _vm.Library.GetSelectedDeleteablePoolKeys();
        if (groupIds.Count == 0 && poolKeys.Count == 0)
        {
            _vm.SetStatus(Strings.Library_NoRowSelected);
            return;
        }

        var confirm = AppDialog.Show(
            this,
            string.Format(CultureInfo.InvariantCulture, Strings.Library_ConfirmDeleteRecordsFormat, groupIds.Count, poolKeys.Count),
            Strings.App_Title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
            SafeFireAndForget.Run(() => _vm.Library.DeleteSelectedGroupsAsync(), "DeleteLibraryRecords", _vm.Log, _vm.SetStatus);
    }

    private void OnDeleteLibraryFilesAndRecordsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var groupIds = _vm.Library.GetSelectedDeleteableGroupIds();
        var poolKeys = _vm.Library.GetSelectedDeleteablePoolKeys();
        if (groupIds.Count == 0 && poolKeys.Count == 0)
        {
            _vm.SetStatus(Strings.Library_NoRowSelected);
            return;
        }

        var confirm = AppDialog.Show(
            this,
            string.Format(CultureInfo.InvariantCulture, Strings.Library_ConfirmDeleteFilesAndRecordsFormat, groupIds.Count, poolKeys.Count),
            Strings.App_Title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
            SafeFireAndForget.Run(() => _vm.Library.DeleteSelectedFilesAndRecordsAsync(), "DeleteLibraryFilesAndRecords", _vm.Log, _vm.SetStatus);
    }

    private void OnOpenPoolFolderClick(object sender, RoutedEventArgs e)
        => RevealPath(AppPaths.PoolDirectory, "OpenPool");

    private void OnRevealLibraryFileClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || ActiveContextRow is not { RelativePath: { Length: > 0 } rel }) return;
        if (PoolStore.TryResolveConfinedUnder(AppPaths.PoolDirectory, rel, out var full))
            RevealPath(full, "RevealLibraryFile");
    }

    // ── Queue & Logs ─────────────────────────────────────────────────────────
    private DownloadQueueItem? SelectedQueueItem => QueueList.SelectedItem as DownloadQueueItem;

    private void OnQueuePreviewRightButtonDown(object sender, MouseButtonEventArgs e)
        => SelectListBoxItemUnderMouse(QueueList, e);

    private void OnQueueContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var item = SelectedQueueItem;
        CtxQueueOpenFolder.IsEnabled = item?.CanOpenFolder == true;
        CtxQueueRetry.IsEnabled = item?.CanRetry == true;
        CtxQueueCancel.IsEnabled = item?.CanCancel == true;
    }

    private void OnQueueMenuOpenFolderClick(object sender, RoutedEventArgs e)
        => OpenQueueItemFolder(SelectedQueueItem);

    private void OnQueueMenuRetryClick(object sender, RoutedEventArgs e)
        => RetryQueueItem(SelectedQueueItem);

    private void OnQueueMenuCancelClick(object sender, RoutedEventArgs e)
    {
        if (SelectedQueueItem is { } item)
            _vm?.Queue.CancelItem(item);
    }

    private void OnOpenQueueItemFolderClick(object sender, RoutedEventArgs e)
        => OpenQueueItemFolder((sender as FrameworkElement)?.DataContext as DownloadQueueItem);

    private void OnRetryQueueItemClick(object sender, RoutedEventArgs e)
        => RetryQueueItem((sender as FrameworkElement)?.DataContext as DownloadQueueItem);

    private void OnCancelQueueItemClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is DownloadQueueItem item)
            _vm?.Queue.CancelItem(item);
    }

    private void OpenQueueItemFolder(DownloadQueueItem? item)
    {
        if (item is not null && !string.IsNullOrWhiteSpace(item.FilePath))
            RevealPath(item.FilePath, "OpenQueueFile");
    }

    private void RetryQueueItem(DownloadQueueItem? item)
    {
        if (_vm is not null && item is not null)
            SafeFireAndForget.Run(() => _vm.Queue.RetryItemAsync(item), "RetryQueueItem", _vm.Log, _vm.SetStatus);
    }

    private void OnClearLogsClick(object sender, RoutedEventArgs e) => _vm?.ClearLogs();

    private void OnOpenLogFileClick(object sender, RoutedEventArgs e)
        => RevealPath(AppPaths.LogFilePath, "OpenLogFile");
}

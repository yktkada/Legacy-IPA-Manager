using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.Resources;
using CyDownloadRefresh.ViewModels;
using IdeviceShared;
using Microsoft.Win32;

namespace CyDownloadRefresh.Views;

public partial class MainWindow : Window
{
    private static readonly string[] BrowseColumnKeys = ["indicator", "name", "id", "version", "versions", "section", "minios", "size", "repo"];
    private static readonly string[] LibraryColumnKeys = ["indicator", "name", "version", "members", "repo", "size", "time"];

    private CyDownloadMainViewModel? _vm;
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
    }

    internal MainWindow(CyDownloadMainViewModel vm)
    {
        _vm = vm;
        AppTheme.EnsureForWindow(this);
        InitializeComponent();
        _singleBrowseContextMenu = BrowseGrid.ContextMenu;
        _singleLibraryContextMenu = LibraryGrid.ContextMenu;
        BindViewModel(vm);
    }

    private void BindViewModel(CyDownloadMainViewModel vm)
    {
        _vm = vm;
        DataContext = vm;

        if (vm.Settings.WindowWidth >= MinWidth) Width = vm.Settings.WindowWidth;
        if (vm.Settings.WindowHeight >= MinHeight) Height = vm.Settings.WindowHeight;

        RestoreColumnWidths(BrowseGrid, BrowseColumnKeys, vm.Settings.BrowseColumnWidths);
        RestoreColumnWidths(LibraryGrid, LibraryColumnKeys, vm.Settings.LibraryColumnWidths);
        SyncBrowseSortIndicators();
        SyncLibrarySortIndicators();
        if (_singleLibraryContextMenu is not null)
            MenuShortcutIcons.ApplyFromTags(_singleLibraryContextMenu);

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
        };

        vm.Library.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(LibraryViewModel.IsMultiSelectMode))
                SyncLibraryMultiSelectVisual();
            else if (args.PropertyName == nameof(LibraryViewModel.CurrentSort))
                SyncLibrarySortIndicators();
        };

        UpdateWorkspaceTabHighlight();
        UpdateLogRowHeight();
        UpdateQueueColumnWidth();
        SyncBrowseMultiSelectVisual();
        SyncLibraryMultiSelectVisual();

        PreviewKeyDown += OnMainWindowPreviewKeyDown;
        Loaded += (_, _) =>
        {
            SafeFireAndForget.Run(vm.InitializeAsync, "InitializeMain", vm.Log, vm.SetStatus);
            _ = RunStartupUpdateCheckAsync();
        };
        Closing += OnWindowClosing;
    }

    private void UpdateWorkspaceTabHighlight()
    {
        if (_vm is null) return;
        BrowseTabButton.Tag = _vm.IsBrowseTab ? "Active" : null;
        LibraryTabButton.Tag = _vm.IsLibraryTab ? "Active" : null;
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
        if (_vm is null) return;
        var next = _vm.Settings with
        {
            WindowWidth = ActualWidth,
            WindowHeight = ActualHeight,
            BrowseColumnWidths = CaptureColumnWidths(BrowseGrid, BrowseColumnKeys),
            LibraryColumnWidths = CaptureColumnWidths(LibraryGrid, LibraryColumnKeys),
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

    private void OnMainWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm is null) return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != (ModifierKeys.Control | ModifierKeys.Alt))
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
            case Key.D:
                OnDeleteMissingRecordsClick(sender, e);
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
            var resp = await UpdaterClient.AutoCheckAsync();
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
            var win = new SettingsWindow(_vm, initialTabIndex: 0) { Owner = this };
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
            return;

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
            BrowseGrid.ContextMenu = _multiBrowseContextMenu ??= new ContextMenu();
            PopulateMultiBrowseContextMenu(BrowseGrid.ContextMenu);
            return;
        }

        var targets = GetBrowseTargets();
        var ids = targets.Select(t => t.PackageId).Distinct(StringComparer.Ordinal).ToList();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in targets)
            names.TryAdd(t.PackageId, t.DisplayName);
        PopulateAddToGroupSubmenu(BrowseAddToGroupMenu, ids, names);
        BrowseToggleExpandMenuItem.IsEnabled = _browseContextRow is { IsCollapsibleGroup: true };
    }

    private void PopulateMultiBrowseContextMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        if (_vm is null) return;

        var targets = GetBrowseTargets();
        var ids = targets.Select(t => t.PackageId).Distinct(StringComparer.Ordinal).ToList();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in targets)
            names.TryAdd(t.PackageId, t.DisplayName);

        var dlDeps = new MenuItem { Header = Strings.Browse_Action_DownloadDeps, IsEnabled = targets.Count > 0 };
        dlDeps.Click += OnDownloadWithDepsClick;
        menu.Items.Add(dlDeps);

        var dlDirect = new MenuItem { Header = Strings.Browse_Action_DownloadDirect, IsEnabled = targets.Count > 0 };
        dlDirect.Click += OnDownloadDirectClick;
        menu.Items.Add(dlDirect);

        var resolveItem = new MenuItem { Header = Strings.Browse_Action_ResolveClosure, IsEnabled = targets.Count > 0 };
        resolveItem.Click += OnResolveClosureClick;
        menu.Items.Add(resolveItem);

        menu.Items.Add(new Separator());

        var addGroupMenu = new MenuItem { Header = Strings.Library_AddToGroup };
        PopulateAddToGroupSubmenu(addGroupMenu, ids, names);
        menu.Items.Add(addGroupMenu);

        var newGroup = new MenuItem { Header = Strings.Library_Menu_NewGroup, IsEnabled = ids.Count > 0 };
        newGroup.Click += OnBrowseNewGroupClick;
        menu.Items.Add(newGroup);

        menu.Items.Add(new Separator());

        var selectAll = new MenuItem { Header = Strings.Library_Menu_SelectAll };
        selectAll.Click += (_, _) => _vm.Browse.SelectAllVisibleRows();
        menu.Items.Add(selectAll);

        var clearSel = new MenuItem { Header = Strings.Library_Menu_ClearSelection, IsEnabled = _vm.Browse.MultiSelectedCount > 0 };
        clearSel.Click += (_, _) => _vm.Browse.ClearMultiSelection();
        menu.Items.Add(clearSel);

        menu.Items.Add(new Separator());

        var exitMulti = new MenuItem { Header = Strings.Library_Menu_ExitMultiSelect };
        exitMulti.Click += OnToggleBrowseMultiSelectClick;
        menu.Items.Add(exitMulti);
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
        if (_vm.Browse.SelectedPackage is { } pkg)
            new PackageDetailWindow(pkg) { Owner = this }.ShowDialog();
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
    {
        if (string.IsNullOrEmpty(text)) return;
        try { Clipboard.SetText(text); } catch { /* best-effort: clipboard may be locked by another process */ }
    }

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
            var resolution = await _vm.Browse.ResolveClosureAsync(targets);
            var dlg = new ClosureWindow(_vm.Settings.TargetProfile, resolution, _vm.Settings.LastExportDirectory)
            {
                Owner = this,
            };
            if (dlg.ShowDialog() != true) return;

            if (dlg.ActionResult == ClosureActionResult.EnqueueOnly)
            {
                _vm.EnsureQueueVisible();
                SafeFireAndForget.Run(() => _vm.Queue.EnqueueResolutionAsync(resolution), "EnqueueClosure", _vm.Log, _vm.SetStatus);
            }
            else if (dlg.ActionResult == ClosureActionResult.DownloadAndExport && !string.IsNullOrWhiteSpace(dlg.SelectedExportDirectory))
            {
                _vm.UpdateSettings(_vm.Settings with { LastExportDirectory = dlg.SelectedExportDirectory });
                _vm.EnsureQueueVisible();
                SafeFireAndForget.Run(() => _vm.Queue.EnqueueResolutionAsync(resolution, dlg.SelectedExportDirectory), "DownloadAndExport", _vm.Log, _vm.SetStatus);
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
            var resolution = await _vm.Browse.ResolveClosureAsync(targets);
            if (!resolution.Success || resolution.ToDownload.Count == 0)
            {
                var dlg = new ClosureWindow(_vm.Settings.TargetProfile, resolution, _vm.Settings.LastExportDirectory)
                {
                    Owner = this,
                };
                dlg.ShowDialog();
                return;
            }

            _vm.EnsureQueueVisible();
            SafeFireAndForget.Run(() => _vm.Queue.EnqueueResolutionAsync(resolution), "DownloadWithDeps", _vm.Log, _vm.SetStatus);
        }, "DownloadWithDepsResolve", _vm.Log, _vm.SetStatus);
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
    {
        while (current is not null)
        {
            if (current is T match) return match;
            current = System.Windows.Media.VisualTreeHelper.GetParent(current);
        }
        return null;
    }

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
            }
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
        PopulateAddToGroupSubmenu(LibraryAddToGroupMenu, ids, _vm.Library.BuildPackageDisplayNameMap());

        var canRemoveFromCurrent = _vm.Library.IsCustomGroupSelected && ids.Count > 0;
        LibraryRemoveFromGroupMenuItem.IsEnabled = canRemoveFromCurrent;
        LibraryRemoveFromGroupMenuItem.Visibility = _vm.Library.IsCustomGroupSelected ? Visibility.Visible : Visibility.Collapsed;
        if (_singleLibraryContextMenu is not null)
            MenuShortcutIcons.ApplyFromTags(_singleLibraryContextMenu);
    }

    private ContextMenu BuildMultiLibraryContextMenu() => new();

    private void PopulateMultiLibraryContextMenu(ContextMenu menu)
    {
        menu.Items.Clear();
        if (_vm is null) return;

        var ids = _vm.Library.GetSelectedLibraryPackageIds();
        var exportItem = new MenuItem { Header = Strings.Library_Action_Export, Tag = "E", IsEnabled = ids.Count > 0 || _vm.Library.GetActiveTargetRows().Count > 0 };
        exportItem.Click += OnExportLibraryClick;
        menu.Items.Add(exportItem);

        var addGroupMenu = new MenuItem { Header = Strings.Library_AddToGroup, Tag = "G" };
        PopulateAddToGroupSubmenu(addGroupMenu, ids, _vm.Library.BuildPackageDisplayNameMap());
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
                Tag = "X",
                IsEnabled = ids.Count > 0,
            };
            removeGroup.Click += OnRemoveFromCurrentGroupClick;
            menu.Items.Add(removeGroup);
        }

        menu.Items.Add(new Separator());

        var deleteRuns = new MenuItem
        {
            Header = Strings.Library_Action_DeleteGroup,
            IsEnabled = _vm.Library.GetSelectedDeleteableGroupIds().Count > 0,
        };
        deleteRuns.Click += OnDeleteLibraryGroupClick;
        menu.Items.Add(deleteRuns);

        var deleteMissing = new MenuItem { Header = Strings.Library_Action_DeleteMissing, Tag = "D" };
        deleteMissing.Click += OnDeleteMissingRecordsClick;
        menu.Items.Add(deleteMissing);

        menu.Items.Add(new Separator());

        var selectAll = new MenuItem { Header = Strings.Library_Menu_SelectAll, Tag = "S" };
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
        IReadOnlyList<string> packageIds,
        IReadOnlyDictionary<string, string> extraDisplayNames)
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
        manageItem.Click += (_, _) => OpenGroupManagerDialog(packageIds, extraDisplayNames);
        parentMenu.Items.Add(manageItem);
    }

    private void OpenGroupManagerDialog(
        IReadOnlyList<string> selectedIds,
        IReadOnlyDictionary<string, string>? extraDisplayNames = null)
    {
        if (_vm is null) return;
        var names = new Dictionary<string, string>(_vm.Library.BuildPackageDisplayNameMap(), StringComparer.Ordinal);
        if (extraDisplayNames is not null)
        {
            foreach (var kv in extraDisplayNames)
                names.TryAdd(kv.Key, kv.Value);
        }

        var dlg = new GroupManagerWindow(
            _vm.Library.UserGroups,
            _vm.Library.CurrentCustomGroupName,
            names,
            selectedIds)
        {
            Owner = this,
        };
        if (dlg.ShowDialog() == true && dlg.ResultFile is { } updated)
        {
            SafeFireAndForget.Run(
                () => _vm.Library.SaveUserGroupsAsync(updated, dlg.SelectedGroupName),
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

    private void OnLibraryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null || _vm.Library.IsMultiSelectMode) return;
        if (ActiveContextRow is { IsGroup: false, RelativePath: { Length: > 0 } rel }
            && PoolStore.TryResolveConfinedUnder(AppPaths.PoolDirectory, rel, out var full))
        {
            SafeFireAndForget.Run(() => ShellFolderOpener.RevealAsync(full, "--open-folder"), "RevealLibraryFile", _vm.Log);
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
        OpenGroupManagerDialog(_vm.Library.GetSelectedLibraryPackageIds());
    }

    private void OnExportLibraryClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var dlg = new OpenFolderDialog { Title = Strings.Export_SelectFolderTitle };
        if (!string.IsNullOrWhiteSpace(_vm.Settings.LastExportDirectory))
            dlg.InitialDirectory = _vm.Settings.LastExportDirectory;
        if (dlg.ShowDialog(this) != true) return;

        _vm.UpdateSettings(_vm.Settings with { LastExportDirectory = dlg.FolderName });
        SafeFireAndForget.Run(() => _vm.Library.ExportSelectedAsync(dlg.FolderName), "ExportLibrary", _vm.Log, _vm.SetStatus);
    }

    private void OnDeleteLibraryGroupClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var ids = _vm.Library.GetSelectedDeleteableGroupIds();
        if (ids.Count == 0)
        {
            _vm.SetStatus(Strings.Library_NoRowSelected);
            return;
        }

        var confirm = AppDialog.Show(
            this,
            string.Format(CultureInfo.InvariantCulture, Strings.Library_ConfirmDeleteRunFormat, ids.Count),
            Strings.App_Title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
            SafeFireAndForget.Run(() => _vm.Library.DeleteSelectedGroupsAsync(), "DeleteLibraryGroup", _vm.Log, _vm.SetStatus);
    }

    private void OnOpenPoolFolderClick(object sender, RoutedEventArgs e)
        => SafeFireAndForget.Run(() => ShellFolderOpener.RevealAsync(AppPaths.PoolDirectory, "--open-folder"), "OpenPool", _vm?.Log);

    private void OnRevealLibraryFileClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || ActiveContextRow is not { RelativePath: { Length: > 0 } rel }) return;
        if (PoolStore.TryResolveConfinedUnder(AppPaths.PoolDirectory, rel, out var full))
            SafeFireAndForget.Run(() => ShellFolderOpener.RevealAsync(full, "--open-folder"), "RevealLibraryFile", _vm.Log);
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
            SafeFireAndForget.Run(() => ShellFolderOpener.RevealAsync(item.FilePath, "--open-folder"), "OpenQueueFile", _vm?.Log);
    }

    private void RetryQueueItem(DownloadQueueItem? item)
    {
        if (_vm is not null && item is not null)
            SafeFireAndForget.Run(() => _vm.Queue.RetryItemAsync(item), "RetryQueueItem", _vm.Log, _vm.SetStatus);
    }

    private void OnClearLogsClick(object sender, RoutedEventArgs e) => _vm?.ClearLogs();

    private void OnOpenLogFileClick(object sender, RoutedEventArgs e)
        => SafeFireAndForget.Run(() => ShellFolderOpener.RevealAsync(AppPaths.LogFilePath, "--open-folder"), "OpenLogFile", _vm?.Log);
}

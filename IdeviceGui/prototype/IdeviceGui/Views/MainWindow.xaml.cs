using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.ViewModels;
using IdeviceGui.ViewModels.Library;
using Microsoft.Win32;

namespace IdeviceGui.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private bool _closing;
    private bool _addingRoot;
    private string? _baseTitle;
    private System.Windows.Interop.HwndSource? _hwndSource;
    private readonly Dictionary<string, double> _libraryScrollOffsetsByUdid = new(StringComparer.Ordinal);
    private string? _lastLibraryScrollUdid;
    private readonly DispatcherTimer _viewportIconTimer;
    private ScrollViewer? _libraryScrollViewer;
    private bool _isDraggingLibraryScroll;
    private long _lastShshLaunchTickMs;

    // 三栏布局（M4-b1）：比例 + 日志栏是否隐藏 + 浮层宽度（浮层本身在 M4-b3 落地）
    private LayoutState _layout = LayoutState.Default;
    private bool _logHidden;

    /// <summary>列对象 → 稳定 key（抓配置时用；顺序按 <see cref="DataGridColumn.DisplayIndex"/>）。</summary>
    private readonly Dictionary<DataGridColumn, string> _columnKeys = new();

    // 多选模式：右键菜单切到专用菜单；关闭时恢复原来的单一模式菜单。
    private ContextMenu? _singleLibraryContextMenu;
    private ContextMenu? _multiLibraryContextMenu;

    /// <summary>
    /// CLI / AFC helper 由 <see cref="App.OnStartup"/> 先构造好再传进来：
    /// 启动失败的处理必须在"建窗口之前"完成，不能靠构造函数 throw + 全局异常兜底
    /// （否则会留下无窗口的 Dispatcher 进程并占住单实例 Mutex，见复核 D0）。
    /// </summary>
    internal MainWindow(ICliRunner cli, IAfcHelper afc, string? scanRootOverride = null)
    {
        AppTheme.EnsureForWindow(this);
        InitializeComponent();
        _singleLibraryContextMenu = SingleLibraryContextMenu;
        MenuShortcutIcons.ApplyFromTags(_singleLibraryContextMenu);

        _vm = new MainViewModel(cli, afc, scanRootOverride, new DispatcherUiTimer());
        _vm.VisibleLibraryWindowProvider = GetVisibleLibraryRowWindow;
        DataContext = _vm;
        // 分组集合重建（扫描/管理）后 ComboBox 可能被清空到 null；按 Name 直接恢复 SelectedItem（避免 SelectedValue 同值不触发重选）。
        SyncGroupFilterSelection();
        _vm.GroupComboOptions.CollectionChanged += (_, _) =>
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, new Action(SyncGroupFilterSelection));

        // 行高可能被设置窗口"预览"改动（不经 SetLibraryRowHeight），这里统一跟一下图标列宽
        _vm.SelectedDeviceChanging += SaveLibraryScrollOffsetForDevice;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.LibraryRowHeight)) ApplyIconColumnWidth();
            else if (e.PropertyName == nameof(MainViewModel.SelectedDevice)) RestoreLibraryScrollOffsetForSelectedDevice();
            else if (e.PropertyName == nameof(MainViewModel.IsMultiSelectMode)) MultiSelectButton.Tag = _vm.IsMultiSelectMode ? "Active" : null;
            else if (e.PropertyName == nameof(MainViewModel.IsDeviceAppsMultiSelectMode)) DeviceAppsMultiSelectButton.Tag = _vm.IsDeviceAppsMultiSelectMode ? "Active" : null;
        };

        _vm.LogLinesFlushed += OnLogFlushed;
        _vm.StatusHistory.CollectionChanged += OnStatusHistoryChanged;
        _vm.JumpBucketsChanged += RefreshJumpBar;
        _vm.ViewportIconsNeeded += OnViewportIconsNeeded;
        _viewportIconTimer = new DispatcherTimer(DispatcherPriority.Loaded, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        _viewportIconTimer.Tick += OnViewportIconTimerTick;
        LibraryGrid.Loaded += (_, _) => AttachLibraryScrollHook();
        LibraryGrid.LoadingRow += OnLibraryLoadingRow;
        LibraryGrid.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnLibraryThumbDragStarted), handledEventsToo: true);
        LibraryGrid.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnLibraryThumbDragCompleted), handledEventsToo: true);
        SearchBox.AddHandler(
            System.Windows.Input.TextCompositionManager.PreviewTextInputStartEvent,
            new System.Windows.Input.TextCompositionEventHandler((_, _) => _isSearchImeComposing = true),
            handledEventsToo: true);
        SearchBox.AddHandler(
            System.Windows.Input.TextCompositionManager.PreviewTextInputUpdateEvent,
            new System.Windows.Input.TextCompositionEventHandler((_, e) =>
                _isSearchImeComposing = !string.IsNullOrEmpty(e.TextComposition?.CompositionText)),
            handledEventsToo: true);
        SearchBox.AddHandler(
            System.Windows.Input.TextCompositionManager.PreviewTextInputEvent,
            new System.Windows.Input.TextCompositionEventHandler((_, _) =>
            {
                _isSearchImeComposing = false;
                if (_vm is not null && !string.Equals(_vm.LibrarySearchText, SearchBox.Text, StringComparison.Ordinal))
                    _vm.LibrarySearchText = SearchBox.Text;
            }),
            handledEventsToo: true);
        SearchBox.LostKeyboardFocus += (_, _) => _isSearchImeComposing = false;
        JumpBar.BucketClicked += OnJumpBarBucketClicked;
        RefreshJumpBar();
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;
        Loaded += (_, _) => SafeFireAndForget.RunHandler(async () =>
        {
            UpdateMinSize();
            // 开库后立刻套用布局与列配置，再让扫描跑（否则冷扫期间先看到默认布局再跳一下）。
            // 列配置存在库里，所以必须等开库完成才能读。
            await _vm.InitializeAsync((layout, columns) =>
            {
                ApplyLayout(layout);
                ApplyLibraryColumns(columns);
            });
            if (!string.IsNullOrWhiteSpace(_vm.DatabaseError) &&
                ReferenceEquals(Application.Current?.MainWindow, this))
            {
                AppDialog.Show(
                    this,
                    Strings.Format(nameof(Strings.Main_Status_DbUnavailableFormat), _vm.DatabaseError, AppPaths.DataDirectory) +
                    Environment.NewLine + Environment.NewLine + Strings.App_Error_Exiting,
                    Strings.App_Error_CannotStartTitle,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                Application.Current?.Shutdown(1);
            }
        }, "初始化主窗口");




    }

    /// <summary>
    /// b3b：一批日志上屏后滚一次到底。**必须异步**（DispatcherPriority.Background）——
    /// 直接在 CollectionChanged / 批量回调里改集合会触发
    /// "Cannot change ObservableCollection during a CollectionChanged event"（进度 §5.1 第 4 条）。
    /// </summary>
    private bool _syncingGroupCombo;

    private void SyncGroupFilterSelection()
    {
        if (_vm is null || _vm.GroupComboOptions.Count == 0) return;
        var match = _vm.GroupComboOptions.FirstOrDefault(o =>
            !o.IsManageAction &&
            string.Equals(o.Name, _vm.ActiveGroupName, StringComparison.Ordinal))
            ?? _vm.GroupComboOptions[0];
        if (!ReferenceEquals(GroupFilterCombo.SelectedItem, match))
        {
            _syncingGroupCombo = true;
            try { GroupFilterCombo.SelectedItem = match; }
            finally { _syncingGroupCombo = false; }
        }
    }

    private bool _groupComboKeyboardBrowsing;
    private bool _groupComboEscaped;
    private bool _manageGroupsPendingFromCombo;
    private bool _manageGroupsDispatchQueued;

    private void OnGroupFilterPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var item = FindAncestor<ComboBoxItem>(e.OriginalSource as DependencyObject);
        if (item is { IsMouseOver: true, DataContext: MainViewModel.GroupFilterOption { IsManageAction: true } })
        {
            _groupComboKeyboardBrowsing = false;
            _groupComboEscaped = false;
            _manageGroupsPendingFromCombo = true;
        }
    }

    private void OnGroupFilterPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key is Key.Up or Key.Down or Key.PageUp or Key.PageDown or Key.Home or Key.End)
        {
            _groupComboKeyboardBrowsing = true;
            _groupComboEscaped = false;
            _manageGroupsPendingFromCombo = false;
            return;
        }

        if (key == Key.Escape)
        {
            _groupComboEscaped = true;
            _groupComboKeyboardBrowsing = false;
            _manageGroupsPendingFromCombo = false;
            if (GroupFilterCombo.SelectedItem is MainViewModel.GroupFilterOption { IsManageAction: true })
                SyncGroupFilterSelection();
            return;
        }

        if (key is Key.Enter or Key.Return or Key.Space)
        {
            _groupComboKeyboardBrowsing = false;
            _groupComboEscaped = false;
            if (GroupFilterCombo.SelectedItem is MainViewModel.GroupFilterOption { IsManageAction: true })
            {
                if (GroupFilterCombo.IsDropDownOpen)
                {
                    _manageGroupsPendingFromCombo = true;
                }
                else
                {
                    e.Handled = true;
                    TriggerManageGroupsFromCombo();
                }
            }
        }
    }

    private void OnGroupFilterDropDownClosed(object? sender, EventArgs e)
    {
        if (_groupComboEscaped)
        {
            _groupComboEscaped = false;
            _groupComboKeyboardBrowsing = false;
            _manageGroupsPendingFromCombo = false;
            SyncGroupFilterSelection();
            return;
        }

        var hadKeyboardBrowsing = _groupComboKeyboardBrowsing;
        var shouldTriggerManage = _manageGroupsPendingFromCombo ||
            (!_syncingGroupCombo &&
             !hadKeyboardBrowsing &&
             GroupFilterCombo.SelectedItem is MainViewModel.GroupFilterOption { IsManageAction: true });
        _groupComboKeyboardBrowsing = false;
        _manageGroupsPendingFromCombo = false;

        if (shouldTriggerManage)
            TriggerManageGroupsFromCombo();
        else if (GroupFilterCombo.SelectedItem is MainViewModel.GroupFilterOption { IsManageAction: true })
            SyncGroupFilterSelection();
    }

    private void OnGroupFilterLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // 弹窗关闭把焦点从 ComboBoxItem 交还给 ComboBox 本身时会冒泡 LostKeyboardFocus，此时不得在 DropDownClosed 前重置选项
        if (GroupFilterCombo.IsKeyboardFocusWithin ||
            GroupFilterCombo.IsDropDownOpen ||
            _manageGroupsPendingFromCombo)
        {
            return;
        }

        _groupComboKeyboardBrowsing = false;
        _groupComboEscaped = false;
        if (GroupFilterCombo.SelectedItem is MainViewModel.GroupFilterOption { IsManageAction: true })
            SyncGroupFilterSelection();
    }

    private void TriggerManageGroupsFromCombo()
    {
        if (_manageGroupsDispatchQueued) return;
        _manageGroupsDispatchQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            _manageGroupsDispatchQueued = false;
            _manageGroupsPendingFromCombo = false;
            SyncGroupFilterSelection();
            OnManageGroupsClick(GroupFilterCombo, new RoutedEventArgs());
        }));
    }

    private void OnGroupFilterSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingGroupCombo || _vm is null) return;
        if (GroupFilterCombo.SelectedItem is MainViewModel.GroupFilterOption { IsManageAction: true })
        {
            if (GroupFilterCombo.IsDropDownOpen)
            {
                if (!_groupComboKeyboardBrowsing)
                    _manageGroupsPendingFromCombo = true;
                return;
            }

            if (_groupComboKeyboardBrowsing)
                return;

            e.Handled = true;
            TriggerManageGroupsFromCombo();
        }
    }

    private void OnStatusHistoryPopupOpened(object? sender, EventArgs e)
    {
        ScrollStatusHistoryToBottom();
    }

    private void OnStatusHistoryChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (StatusHistoryPopup.IsOpen)
            ScrollStatusHistoryToBottom();
    }

    private void ScrollStatusHistoryToBottom()
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            StatusHistoryScrollViewer.ScrollToEnd();
        }));
    }

    private void OnLogFlushed()
    {
        if (_vm is null || _logHidden) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            if (LogList.Items.Count == 0) return;
            try
            {
                LogList.ScrollIntoView(LogList.Items[^1]);
            }
            catch
            {
                // 滚动失败不应影响日志本身
            }
        }));
    }

    // ── 三栏布局（M4-b1，docs/01 §2 / §2.1） ─────────────────────────────────

    /// <summary>套用保存的布局：比例、日志栏隐藏、浮层宽度（浮层 M4-b3 才用）。</summary>
    private void ApplyLayout(LayoutState state)
    {
        _layout = state;
        _logHidden = state.LogHidden;
        ApplyColumns();
        UpdateLogVisibility();
        UpdateMinSize();
    }

    private void ApplyColumns()
    {
        var columns = LayoutStore.Normalize(_layout.Columns);
        LeftColumn.Width = new GridLength(columns[0], GridUnitType.Star);
        MiddleColumn.Width = new GridLength(columns[1], GridUnitType.Star);
        RightColumn.Width = _logHidden ? new GridLength(0) : new GridLength(columns[2], GridUnitType.Star);
    }

    /// <summary>当前比例：日志栏隐藏时沿用上次记住的比例（否则会把 0 存进库）。</summary>
    private double[] CurrentColumns() => _logHidden
        ? _layout.Columns
        : new[] { StarValue(LeftColumn), StarValue(MiddleColumn), StarValue(RightColumn) };

    private static double StarValue(ColumnDefinition column) => column.Width.IsStar
        ? column.Width.Value
        : column.ActualWidth > 0
            ? column.ActualWidth
            : column.Width.Value;

    private void UpdateLogVisibility()
    {
        LogGroup.Visibility = _logHidden ? Visibility.Collapsed : Visibility.Visible;
        RightSplitter.Visibility = _logHidden ? Visibility.Collapsed : Visibility.Visible;
        RightColumn.MinWidth = _logHidden ? 0 : LayoutStore.MinRightWidth;
    }

    /// <summary>显示 / 隐藏日志栏（Ctrl+L 与设置页「隐藏右侧日志面板」共用）。</summary>
    private void ToggleLog()
    {
        var columns = CurrentColumns();          // 先把当前比例抓住，再切隐藏状态
        _logHidden = !_logHidden;
        _layout = _layout with { LogHidden = _logHidden, Columns = columns };
        ApplyColumns();
        UpdateLogVisibility();
        UpdateMinSize();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ToggleLog();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Alt) && HandleGlobalActionShortcut(key))
        {
            e.Handled = true;
        }
    }

    private bool HandleGlobalActionShortcut(Key key)
    {
        if (_vm is null) return false;

        if (_vm.IsDeviceAppsMode)
            return HandleDeviceAppsShortcut(key);

        return HandleLibraryShortcut(key);
    }

    private bool HandleDeviceAppsShortcut(Key key)
    {
        if (_vm is null) return false;
        var row = DeviceAppsGrid.SelectedItem as DeviceAppRow;
        switch (key)
        {
            case Key.U:
                if (row is null) return false;
                _vm.UninstallDeviceApp(row);
                return true;
            case Key.D:
                if (!_vm.IsDeviceAppsMultiSelectMode || _vm.DeviceAppsSelectedCount <= 0) return false;
                _vm.UninstallSelectedDeviceApps();
                return true;
            case Key.L:
                _vm.ToggleDeviceAppsMultiSelectMode();
                RefreshDeviceAppsSelectionBindings();
                return true;
            case Key.S:
                if (!_vm.IsDeviceAppsMultiSelectMode) return false;
                _vm.SelectAllDeviceApps();
                RefreshDeviceAppsSelectionBindings();
                return true;
            case Key.Z:
                if (!_vm.IsDeviceAppsMultiSelectMode) return false;
                _vm.ClearDeviceAppsSelection();
                RefreshDeviceAppsSelectionBindings();
                return true;
            default:
                return false;
        }
    }

    private bool HandleLibraryShortcut(Key key)
    {
        if (_vm is null || !_vm.IsLibraryInteractive) return false;
        var selected = _vm.SelectedLibraryRow ?? LibraryGrid.SelectedItem as LibraryRow;

        if (_vm.IsMultiSelectMode)
        {
            switch (key)
            {
                case Key.A:
                    _ = SafeFireAndForget.Run(() => _vm.EnqueueSelectionToAllOnlineAsync(), "批量入队所有设备");
                    return true;
                case Key.K:
                    OpenInstallToWindow();
                    return true;
                case Key.S:
                    _vm.SelectAllVisibleLibraryRows();
                    return true;
                case Key.Z:
                    _vm.ClearMultiSelection();
                    return true;
                case Key.G:
                    OpenQuickSubmenu(BuildJoinGroupQuickMenu(), LibraryGrid);
                    return true;
                case Key.W:
                    OnNewGroupClick(this, new RoutedEventArgs());
                    return true;
                case Key.M:
                    OnManageGroupsClick(this, new RoutedEventArgs());
                    return true;
                case Key.X:
                    if (!IsAllGroupActive()) _vm.RemoveSelectedFromActiveGroup();
                    return true;
            }
        }

        switch (key)
        {
            case Key.I:
                if (selected is null || selected.IsGroup || selected.IsAppendedSeparator) return false;
                _vm.ForceInstallToCurrentDevice(selected);
                return true;
            case Key.T:
                if (selected is null || selected.IsGroup || selected.IsAppendedSeparator || !_vm.HasSelectedDevice) return false;
                _vm.SelectedLibraryRow = selected;
                OpenQuickSubmenu(BuildInstallToMenu(includeSelectionActions: false), LibraryGrid);
                return true;
            case Key.K:
                if (selected is null || selected.IsGroup || selected.IsAppendedSeparator || !_vm.HasSelectedDevice) return false;
                _vm.SelectedLibraryRow = selected;
                OpenInstallToWindow();
                return true;
            case Key.E:
                OpenFilePathForRow(selected);
                return true;
            case Key.C:
                if (selected is null || selected.IsAppendedSeparator) return false;
                OpenQuickSubmenu(BuildCopyQuickMenu(selected), LibraryGrid);
                return true;
            case Key.B:
                if (selected is null || selected.IsAppendedSeparator) return false;
                CopyToClipboard(LibraryCopy.BundleId(selected), "BundleId");
                return true;
            case Key.N:
                if (selected is null || selected.IsAppendedSeparator) return false;
                CopyToClipboard(LibraryCopy.Name(selected), Strings.Main_Column_Name);
                return true;
            case Key.V:
                if (selected is null || selected.IsAppendedSeparator) return false;
                CopyToClipboard(LibraryCopy.Version(selected), Strings.Main_Column_Version);
                return true;
            case Key.O:
                if (selected is null || selected.IsAppendedSeparator) return false;
                CopyToClipboard(LibraryCopy.MinOs(selected), Strings.Main_Column_MinOs);
                return true;
            case Key.F:
                if (selected is null || selected.IsGroup) return false;
                CopyToClipboard(LibraryCopy.FileName(selected), Strings.Main_Library_SearchFieldFileName);
                return true;
            case Key.P:
                if (selected is null || selected.IsGroup) return false;
                CopyToClipboard(LibraryCopy.FilePath(selected), Strings.Main_Column_FilePath);
                return true;
            case Key.R:
                if (selected is null || selected.IsAppendedSeparator) return false;
                CopyToClipboard(LibraryCopy.Row(selected), Strings.Main_Copy_Field_Row);
                return true;
            case Key.G:
                if (selected is null || selected.IsGroup || selected.IsAppendedSeparator) return false;
                OpenQuickSubmenu(BuildJoinGroupQuickMenu(), LibraryGrid);
                return true;
            case Key.W:
                if (selected is null || selected.IsGroup || selected.IsAppendedSeparator) return false;
                _vm.SelectedLibraryRow = selected;
                OnNewGroupClick(this, new RoutedEventArgs());
                return true;
            case Key.M:
                OnManageGroupsClick(this, new RoutedEventArgs());
                return true;
            case Key.X:
                if (selected is null || selected.IsGroup || selected.IsAppendedSeparator || IsAllGroupActive()) return false;
                _vm.SelectedLibraryRow = selected;
                _vm.RemoveSelectedFromActiveGroup();
                return true;
            case Key.H:
                _vm.ToggleMissingFiles();
                return true;
            case Key.D:
                SafeFireAndForget.RunHandler(() => _vm.DeleteMissingRecordsAsync(), "删除不存在文件的记录");
                return true;
            case Key.L:
                _vm.ToggleMultiSelectMode();
                ApplyMultiSelectMode();
                return true;
            default:
                return false;
        }
    }

    private ContextMenu BuildCopyQuickMenu(LibraryRow row)
    {
        var menu = new ContextMenu();
        menu.PreviewKeyDown += OnContextMenuPreviewKeyDown;
        AddShortcutItem(menu, Strings.Main_Menu_CopyBundleId, "B", (_, _) => CopyToClipboard(LibraryCopy.BundleId(row), "BundleId"));
        AddShortcutItem(menu, Strings.Main_Menu_CopyName, "N", (_, _) => CopyToClipboard(LibraryCopy.Name(row), Strings.Main_Column_Name));
        AddShortcutItem(menu, Strings.Main_Menu_CopyVersion, "V", (_, _) => CopyToClipboard(LibraryCopy.Version(row), Strings.Main_Column_Version));
        AddShortcutItem(menu, Strings.Main_Menu_CopyMinOs, "O", (_, _) => CopyToClipboard(LibraryCopy.MinOs(row), Strings.Main_Column_MinOs));
        if (!row.IsGroup)
        {
            menu.Items.Add(new Separator());
            AddShortcutItem(menu, Strings.Main_Menu_CopyFileName, "F", (_, _) => CopyToClipboard(LibraryCopy.FileName(row), Strings.Main_Library_SearchFieldFileName));
            AddShortcutItem(menu, Strings.Main_Menu_CopyFilePath, "P", (_, _) => CopyToClipboard(LibraryCopy.FilePath(row), Strings.Main_Column_FilePath));
        }
        menu.Items.Add(new Separator());
        AddShortcutItem(menu, Strings.Main_Menu_CopyRow, "R", (_, _) => CopyToClipboard(LibraryCopy.Row(row), Strings.Main_Copy_Field_Row));
        NormalizeMenuSeparators(menu);
        MenuShortcutIcons.ApplyFromTags(menu);
        return menu;
    }

    private ContextMenu BuildJoinGroupQuickMenu()
    {
        var menu = new ContextMenu();
        menu.PreviewKeyDown += OnContextMenuPreviewKeyDown;
        if (_vm is not null)
        {
            foreach (var option in _vm.GroupFilterOptions.Skip(1))
            {
                var name = option.Name;
                var item = new MenuItem { Header = name };
                item.Click += (_, _) => _vm.AddSelectedToGroup(name);
                menu.Items.Add(item);
            }
        }
        if (menu.Items.Count == 0)
            menu.Items.Add(new MenuItem { Header = Strings.Main_Menu_NoGroups, IsEnabled = false });
        return menu;
    }

    private static void OpenQuickSubmenu(ContextMenu menu, UIElement target)
    {
        menu.PlacementTarget = target;
        menu.Placement = PlacementMode.Center;
        menu.IsOpen = true;
    }

    private static void AddShortcutItem(ItemsControl parent, string header, string keyTag, RoutedEventHandler handler)
    {
        var item = new MenuItem
        {
            Header = header,
            Tag = keyTag,
        };
        item.Click += handler;
        parent.Items.Add(item);
    }

    private void OnContextMenuPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        var keyStr = KeyToShortcutTag(key);
        if (keyStr is null) return;

        if (sender is not ContextMenu rootMenu) return;
        var container = FindDeepestOpenMenuItemsControl(rootMenu);
        if (TryTriggerMenuItemByTag(container, keyStr, rootMenu))
            e.Handled = true;
    }

    private static ItemsControl FindDeepestOpenMenuItemsControl(ContextMenu rootMenu)
    {
        ItemsControl current = rootMenu;
        while (true)
        {
            MenuItem? openSub = null;
            foreach (var obj in current.Items)
            {
                if (obj is MenuItem mi && mi.IsSubmenuOpen && mi.HasItems)
                {
                    openSub = mi;
                    break;
                }
            }
            if (openSub is null) return current;
            current = openSub;
        }
    }

    private static bool TryTriggerMenuItemByTag(ItemsControl parent, string tag, ContextMenu rootMenu)
    {
        foreach (var obj in parent.Items)
        {
            if (obj is not MenuItem item || item.Visibility != Visibility.Visible || !item.IsEnabled) continue;
            if (item.Tag is not string itemTag || !string.Equals(itemTag, tag, StringComparison.OrdinalIgnoreCase)) continue;

            if (item.HasItems)
            {
                item.IsSubmenuOpen = true;
                item.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
                {
                    foreach (var child in item.Items)
                    {
                        if (child is MenuItem c && c.Visibility == Visibility.Visible && c.IsEnabled)
                        {
                            c.Focus();
                            break;
                        }
                    }
                });
            }
            else
            {
                rootMenu.IsOpen = false;
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
            }
            return true;
        }
        return false;
    }

    private static string? KeyToShortcutTag(Key key)
        => key is >= Key.A and <= Key.Z ? key.ToString() : null;

    private void OnViewportIconsNeeded()
    {
        if (_closing) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(ScheduleViewportIconLoad));
    }

    private void AttachLibraryScrollHook()
    {
        var sv = FindDescendant<ScrollViewer>(LibraryGrid);
        if (sv is null || ReferenceEquals(sv, _libraryScrollViewer)) return;
        if (_libraryScrollViewer is not null)
            _libraryScrollViewer.ScrollChanged -= OnLibraryScrollChanged;
        _libraryScrollViewer = sv;
        sv.ScrollChanged += OnLibraryScrollChanged;
        ScheduleViewportIconLoad();
    }

    private void OnLibraryLoadingRow(object? sender, DataGridRowEventArgs e)
    {
        if (e.Row.Item is LibraryRow row)
        {
            row.SyncThemeGenerationIfNeeded();
            _vm?.TryAssignCachedIcon(row);
        }
    }

    private (int Start, int End) GetVisibleLibraryRowWindow()
    {
        var count = _vm?.LibraryRows.Count ?? 0;
        if (count == 0) return (0, -1);

        var sv = _libraryScrollViewer ??= FindDescendant<ScrollViewer>(LibraryGrid);
        if (sv is null || sv.ViewportHeight <= 0)
            return (0, Math.Min(count - 1, 56));

        int first;
        int visible;
        if (VirtualizingPanel.GetScrollUnit(LibraryGrid) == ScrollUnit.Item && sv.CanContentScroll)
        {
            first = Math.Max(0, (int)Math.Floor(sv.VerticalOffset));
            visible = Math.Max(20, (int)Math.Ceiling(sv.ViewportHeight));
        }
        else
        {
            var rowH = Math.Max(16.0, _vm?.LibraryRowHeight ?? 32.0);
            first = Math.Max(0, (int)Math.Floor(sv.VerticalOffset / rowH));
            visible = Math.Max(20, (int)Math.Ceiling(sv.ViewportHeight / rowH));
        }

        return (first, Math.Min(count - 1, first + visible));
    }

    private void OnLibraryThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        if (FindAncestor<ScrollBar>(e.OriginalSource as DependencyObject) is null) return;
        _isDraggingLibraryScroll = true;
        if (!(_vm?.IconLoadWhileDragging ?? true))
            _viewportIconTimer.Stop();
    }

    private void OnLibraryThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (FindAncestor<ScrollBar>(e.OriginalSource as DependencyObject) is null) return;
        _isDraggingLibraryScroll = false;
        _viewportIconTimer.Stop();
        LoadVisibleWindowIconsNow();
    }

    private void OnLibraryScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.VerticalChange) <= 0.01 && Math.Abs(e.ViewportHeightChange) <= 0.01 && Math.Abs(e.ExtentHeightChange) <= 0.01)
            return;

        ScheduleViewportIconLoad();
    }

    private void ScheduleViewportIconLoad()
    {
        if (_closing) return;
        if (_isDraggingLibraryScroll && !(_vm?.IconLoadWhileDragging ?? true)) return;
        if (!_viewportIconTimer.IsEnabled) _viewportIconTimer.Start();
    }

    private void OnViewportIconTimerTick(object? sender, EventArgs e)
    {
        _viewportIconTimer.Stop();
        if (_isDraggingLibraryScroll && !(_vm?.IconLoadWhileDragging ?? true)) return;
        LoadVisibleWindowIconsNow();
    }

    private void LoadVisibleWindowIconsNow()
    {
        if (_closing || _vm is null) return;
        var rows = _vm.LibraryRows;
        if (rows.Count == 0) return;

        var sv = _libraryScrollViewer ?? FindDescendant<ScrollViewer>(LibraryGrid);
        int firstIndex;
        int visibleCount;
        if (sv is null || sv.ViewportHeight <= 0)
        {
            firstIndex = 0;
            visibleCount = 40;
        }
        else if (VirtualizingPanel.GetScrollUnit(LibraryGrid) == ScrollUnit.Item && sv.CanContentScroll)
        {
            firstIndex = Math.Max(0, (int)Math.Floor(sv.VerticalOffset));
            visibleCount = Math.Max(20, (int)Math.Ceiling(sv.ViewportHeight));
        }
        else
        {
            var rowH = Math.Max(16.0, _vm.LibraryRowHeight);
            firstIndex = Math.Max(0, (int)Math.Floor(sv.VerticalOffset / rowH));
            visibleCount = Math.Max(20, (int)Math.Ceiling(sv.ViewportHeight / rowH));
        }

        const int bufferRows = 16;
        var start = Math.Max(0, firstIndex - bufferRows);
        var end = Math.Min(rows.Count - 1, firstIndex + visibleCount + bufferRows);
        _vm.LoadMissingIconsForWindow(start, end);
    }

    private readonly int[] _jumpCounts = new int[AlphabetBuckets.BucketCount];
    private readonly int[] _jumpFirstIndices = new int[AlphabetBuckets.BucketCount];
    private bool _isSearchImeComposing;

    private void RefreshJumpBar()
    {
        if (_vm is null) return;
        _vm.BuildActiveJumpIndex(_jumpCounts, _jumpFirstIndices);
        JumpBar.UpdateAvailability(_jumpCounts);
        if (!_vm.IsDeviceAppsMode)
            SyncSortIndicatorsFromViewModel();
    }

    private void OnJumpBarBucketClicked(int bucketIndex)
    {
        if (_vm is null || bucketIndex < 0 || bucketIndex >= AlphabetBuckets.BucketCount) return;

        if (_vm.IsDeviceAppsMode)
        {
            var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_vm.DeviceApps);
            if (view is not null && view.SortDescriptions.Count > 0)
            {
                view.SortDescriptions.Clear();
                foreach (var col in DeviceAppsGrid.Columns) col.SortDirection = null;
                RefreshJumpBar();
            }

            var idx = _jumpFirstIndices[bucketIndex];
            if (idx < 0 || idx >= _vm.DeviceApps.Count) return;
            var target = _vm.DeviceApps[idx];
            DeviceAppsGrid.SelectedItem = target;
            ScrollDataGridToRowTop(DeviceAppsGrid, idx, target);
            return;
        }

        if (_vm.LibrarySort.Field != LibrarySortField.Name || _vm.LibrarySort.Descending)
        {
            _vm.SetLibrarySort(LibrarySortField.Name, descending: false);
            SyncSortIndicatorsFromViewModel();
        }

        var rowIndex = _jumpFirstIndices[bucketIndex];
        if (rowIndex < 0 || rowIndex >= _vm.LibraryRows.Count) return;
        var row = _vm.LibraryRows[rowIndex];
        LibraryGrid.SelectedItem = row;
        _vm.SelectedLibraryRow = row;
        ScrollDataGridToRowTop(LibraryGrid, rowIndex, row);
    }

    private static void ScrollDataGridToRowTop(DataGrid grid, int rowIndex, object item)
    {
        if (FindDescendant<ScrollViewer>(grid) is { CanContentScroll: true } sv)
        {
            var targetOffset = VirtualizingPanel.GetScrollUnit(grid) == ScrollUnit.Item
                ? rowIndex
                : rowIndex * Math.Max(16.0, grid.RowHeight);
            sv.ScrollToVerticalOffset(Math.Clamp(targetOffset, 0d, sv.ScrollableHeight));
        }
        grid.ScrollIntoView(item);
    }

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null) return null;
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T typed) return typed;
            var hit = FindDescendant<T>(child);
            if (hit is not null) return hit;
        }
        return null;
    }

    /// <summary>双击分隔条恢复默认比例 45 / 27 / 28（隐藏状态不动）。</summary>
    private void OnSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _layout = _layout with { Columns = LayoutState.Default.Columns };
        ApplyColumns();
        UpdateMinSize();
        e.Handled = true;
    }

    /// <summary>窗口最小宽度按三栏最小宽度之和 + 分隔条 + 边距算（日志隐藏时不需要右栏）。</summary>
    private void UpdateMinSize()
    {
        var columns = _logHidden
            ? LayoutStore.MinLeftWidth + LayoutStore.MinMiddleWidth
            : LayoutStore.MinLeftWidth + LayoutStore.MinMiddleWidth + LayoutStore.MinRightWidth;
        var splitters = _logHidden ? LayoutStore.SplitterWidth : LayoutStore.SplitterWidth * 2;
        MinWidth = columns + splitters + 20 /* DockPanel Margin */ + 16 /* 边框 / 标题栏余量 */;
    }

    /// <summary>
    /// 关窗前取消所有设备泵并杀子进程，确认没有残留 ideviceinstaller / AfcHelper 再退出。
    /// Closing 是同步签名，所以先取消关闭、await 清理、再真正关一次（_closing 防重入）。
    /// 布局在关窗最前面存（此时库还活着）：用户拖过的比例、隐藏状态要带到下次启动。
    /// </summary>
    private void SetClosingTitleStep(string step)
    {
        _baseTitle ??= Title;
        Title = string.Format(
            System.Globalization.CultureInfo.CurrentUICulture,
            Strings.Main_Closing_TitleFormat,
            _baseTitle,
            step);
    }

    private void SaveLibraryScrollOffsetForDevice(string? udid)
    {
        if (string.IsNullOrEmpty(udid)) return;
        var sv = _libraryScrollViewer ?? FindDescendant<ScrollViewer>(LibraryGrid);
        if (sv is not null)
            _libraryScrollOffsetsByUdid[udid] = sv.VerticalOffset;
    }

    private void RestoreLibraryScrollOffsetForSelectedDevice()
    {
        var udid = _vm.SelectedDevice?.Device.Udid;
        var previousUdid = _lastLibraryScrollUdid;
        _lastLibraryScrollUdid = udid;
        if (string.Equals(previousUdid, udid, StringComparison.Ordinal))
            return;

        double targetOffset;
        if (string.IsNullOrEmpty(udid) || !_libraryScrollOffsetsByUdid.TryGetValue(udid, out targetOffset))
        {
            if (string.IsNullOrEmpty(previousUdid))
                return;
            targetOffset = 0d;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (_closing) return;
            if (!string.Equals(_vm.SelectedDevice?.Device.Udid, udid, StringComparison.Ordinal)) return;
            var sv = _libraryScrollViewer ?? FindDescendant<ScrollViewer>(LibraryGrid);
            if (sv is null) return;
            sv.ScrollToVerticalOffset(Math.Clamp(targetOffset, 0d, sv.ScrollableHeight));
        }));
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (PresentationSource.FromVisual(this) is System.Windows.Interop.HwndSource source)
        {
            _hwndSource = source;
            _hwndSource.AddHook(WndProc);
            _vm.SetUsbEventHookActive(true);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WmDeviceChange = 0x0219;
        const int DbtDevNodesChanged = 0x0007;
        const int DbtDeviceArrival = 0x8000;
        const int DbtDeviceRemoveComplete = 0x8004;

        if (msg == WmDeviceChange)
        {
            var eventCode = unchecked((int)(long)wParam);
            if (eventCode is DbtDevNodesChanged or DbtDeviceArrival or DbtDeviceRemoveComplete)
                _vm.NotifyUsbTopologyChanged();
        }
        return IntPtr.Zero;
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_closing)
        {
            // 二次点 X：清理还没结束，继续取消关闭，避免窗口先关、后台还在用设备/库（体检报告 P1-5）
            e.Cancel = true;
            return;
        }
        _closing = true;
        e.Cancel = true;
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        _vm.SetUsbEventHookActive(false);
        ClearArmedRow();
        ClearDeviceAppArmed();
        SetClosingTitleStep(Strings.Main_Closing_Step_SavingLayout);

        try
        {
            var layout = _layout with { LogHidden = _logHidden, Columns = CurrentColumns() };
            var columns = CaptureLibraryColumns();
            var saveTask = Task.Run(() =>
            {
                _vm.SaveLayout(layout);
                _vm.SaveGridColumns(columns);
            });
            var finished = await Task.WhenAny(saveTask, Task.Delay(TimeSpan.FromSeconds(2)));
            if (ReferenceEquals(finished, saveTask))
            {
                await saveTask;
            }
            else
            {
                _ = saveTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                _vm.MarkSettingsWriteIncompleteForClosing();
                SetClosingTitleStep(Strings.Main_Closing_Step_SaveLayoutTimedOut);
            }
        }
        catch
        {
            // 布局存不下来不影响关窗
        }

        try
        {
            await _vm.ShutdownAsync(SetClosingTitleStep);
        }
        catch
        {
            // 关闭路径不再抛异常
        }

        Application.Current?.Shutdown();
    }

    // ── 资料库网格（M4-b2，docs/06 §3.1） ───────────────────────────────────

    /// <summary>
    /// 按保存的配置（顺序 / 宽度）建列。列**由描述表生成**而不是写死在 XAML：
    /// 用户拖动换序后只需按 `Grid.Columns` 的顺序重建，key 稳定不认"第几列"。
    /// </summary>
    internal void ApplyLibraryColumns(IReadOnlyList<GridColumnState> states)
    {
        LibraryGrid.Columns.Clear();
        _columnKeys.Clear();

        foreach (var state in states)
        {
            var column = BuildColumn(state.Key);
            if (column is null) continue;
            var spec = LibraryColumns.Find(state.Key);
            if (state.Key == LibraryColumns.Installed && spec is not null)
            {
                column.Width = new DataGridLength(spec.DefaultWidth, DataGridLengthUnitType.Pixel);
                column.MinWidth = spec.DefaultWidth;
            }
            else if (state.Key != LibraryColumns.Icon)
            {
                column.Width = new DataGridLength(state.Width, DataGridLengthUnitType.Pixel);
                if (spec is not null) column.MinWidth = spec.MinWidth;   // 拖不窄于设计最小宽度
            }
            column.Visibility = state.Visible ? Visibility.Visible : Visibility.Collapsed;
            _columnKeys[column] = state.Key;
            LibraryGrid.Columns.Add(column);
        }

        EnsureLibraryPrefixOrder();
        ApplyIconColumnWidth();
        SyncSortIndicatorsFromViewModel();
    }

    /// <summary>图标列宽 = 行高（严格 1:1 正方形）。</summary>
    private void ApplyIconColumnWidth()
    {
        if (_vm is null) return;

        foreach (var column in LibraryGrid.Columns)
        {
            if (!_columnKeys.TryGetValue(column, out var key)) continue;
            if (key == LibraryColumns.Icon)
            {
                var width = _vm.LibraryRowHeight;
                column.MinWidth = width;
                column.Width = new DataGridLength(width, DataGridLengthUnitType.Pixel);
            }
            else if (key == LibraryColumns.Installed)
            {
                var spec = LibraryColumns.Find(LibraryColumns.Installed);
                var width = spec?.DefaultWidth ?? 24;
                column.MinWidth = width;
                column.Width = new DataGridLength(width, DataGridLengthUnitType.Pixel);
            }
        }
    }

    private void EnsureLibraryPrefixOrder()
    {
        var installedCol = LibraryGrid.Columns.FirstOrDefault(c => _columnKeys.TryGetValue(c, out var k) && k == LibraryColumns.Installed);
        var iconCol = LibraryGrid.Columns.FirstOrDefault(c => _columnKeys.TryGetValue(c, out var k) && k == LibraryColumns.Icon);
        var targetIndex = 0;
        if (installedCol is not null)
        {
            if (installedCol.DisplayIndex != targetIndex)
                installedCol.DisplayIndex = targetIndex;
            targetIndex++;
        }
        if (iconCol is not null && iconCol.DisplayIndex != targetIndex)
            iconCol.DisplayIndex = targetIndex;
    }

    private void OnLibraryColumnReordering(object? sender, DataGridColumnReorderingEventArgs e)
    {
        if (_columnKeys.TryGetValue(e.Column, out var key) &&
            (key == LibraryColumns.Installed || key == LibraryColumns.Icon))
        {
            e.Cancel = true;
        }
    }

    private void OnLibraryColumnReordered(object? sender, DataGridColumnEventArgs e)
    {
        EnsureLibraryPrefixOrder();
        IdeviceShared.ThemeEffects.UpdateFixedColumnGrippers(LibraryGrid);
    }

    private void OnDeviceAppsColumnReordering(object? sender, DataGridColumnReorderingEventArgs e)
    {
        if (DeviceAppsGrid.Columns.IndexOf(e.Column) == 0)
            e.Cancel = true;
    }

    private void OnDeviceAppsColumnReordered(object? sender, DataGridColumnEventArgs e)
    {
        if (DeviceAppsGrid.Columns.Count > 0 && DeviceAppsGrid.Columns[0].DisplayIndex != 0)
            DeviceAppsGrid.Columns[0].DisplayIndex = 0;
        IdeviceShared.ThemeEffects.UpdateFixedColumnGrippers(DeviceAppsGrid);
    }

    private DataGridColumn? BuildColumn(string key) => key switch
    {
        LibraryColumns.Installed => BuildInstalledColumn(),
        LibraryColumns.Icon => BuildIconColumn(),
        LibraryColumns.Name => TextColumn(key, Strings.Main_Column_Name, nameof(LibraryRow.NameText)),
        LibraryColumns.Origin => TextColumn(key, Strings.Main_Column_Origin, nameof(LibraryRow.OriginText)),
        LibraryColumns.AppSize => TextColumn(key, Strings.Main_Column_AppSize, nameof(LibraryRow.AppSizeText), right: true),
        LibraryColumns.Version => TextColumn(key, Strings.Main_Column_Version, nameof(LibraryRow.VersionText)),
        LibraryColumns.MinOs => TextColumn(key, "iOS", nameof(LibraryRow.MinOsText)),
        LibraryColumns.DeviceFamily => TextColumn(key, Strings.Main_Column_DeviceFamily, nameof(LibraryRow.DeviceFamilyText)),
        LibraryColumns.BundleId => TextColumn(key, "BundleId", nameof(LibraryRow.BundleId)),
        LibraryColumns.Arch => TextColumn(key, Strings.Main_Column_Arch, nameof(LibraryRow.ArchText)),
        LibraryColumns.FileSize => TextColumn(key, Strings.Main_Column_FileSize, nameof(LibraryRow.FileSizeText), right: true),
        LibraryColumns.State => BuildStateColumn(),
        LibraryColumns.FilePath => TextColumn(key, Strings.Main_Column_FilePath, nameof(LibraryRow.FilePathText)),
        _ => null,
    };

    private static readonly DependencyProperty LazyToolTipExtractorProperty =
        DependencyProperty.RegisterAttached(
            "LazyToolTipExtractor",
            typeof(Func<LibraryRow, string?>),
            typeof(MainWindow),
            new PropertyMetadata(null));

    private static DataGridColumn TextColumn(
        string key,
        string header,
        string path,
        bool right = false,
        Func<LibraryRow, string?>? tooltipExtractor = null)
    {
        var column = new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(path) { Mode = BindingMode.OneWay },
            SortMemberPath = key,
            CanUserSort = true,
        };
        {
            var extractor = tooltipExtractor ?? CreateDefaultTextTooltipExtractor(key);
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(right ? 0 : 4, 0, right ? 6 : 4, 0)));
            // 2026-10-31：列窄时**截断显示 `…`** 而不是静默切字（之前组行的体积范围被裁成"9.1GB−1.92GB"看不出原因）
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            // 2026-11-02 用户定：资料库所有文字**上下居中**
            style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
            style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, ""));
            style.Setters.Add(new Setter(LazyToolTipExtractorProperty, extractor));
            style.Setters.Add(new EventSetter(FrameworkElement.ToolTipOpeningEvent, new ToolTipEventHandler(OnLibraryCellToolTipOpening)));
            if (right) style.Setters.Add(new Setter(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Right));
            column.ElementStyle = style;
        }

        return column;
    }

    private static Func<LibraryRow, string?> CreateDefaultTextTooltipExtractor(string key) => key switch
    {
        LibraryColumns.Name => static r => r.NameText,
        LibraryColumns.Origin => static r => r.OriginText,
        LibraryColumns.AppSize => static r => r.AppSizeText,
        LibraryColumns.Version => static r => r.VersionText,
        LibraryColumns.MinOs => static r => r.MinOsText,
        LibraryColumns.DeviceFamily => static r => r.DeviceFamilyText,
        LibraryColumns.BundleId => static r => r.BundleId,
        LibraryColumns.Arch => static r => r.ArchText,
        LibraryColumns.FileSize => static r => r.FileSizeText,
        LibraryColumns.FilePath => static r => r.FilePath,
        LibraryColumns.State => static r => r.StateTooltip,
        _ => static r => r.NameText,
    };

    private static void OnLibraryCellToolTipOpening(object sender, ToolTipEventArgs e)
    {
        if (sender is not FrameworkElement fe || fe.DataContext is not LibraryRow row)
        {
            e.Handled = true;
            return;
        }

        var extractor = (Func<LibraryRow, string?>?)fe.GetValue(LazyToolTipExtractorProperty);
        var tip = extractor?.Invoke(row);
        if (string.IsNullOrEmpty(tip))
        {
            e.Handled = true;
            return;
        }

        fe.ToolTip = tip;
    }

    private DataGridColumn BuildIconColumn()
        => BuildTemplateColumn(LibraryColumns.Icon, "", "IconCellTemplate", cannotResize: true);

    /// <summary>已安装 ✓ 列（2026-11-01）：最前、极窄、只显示 ✓ / ◐ / 空（黑色、居中）。</summary>
    private DataGridColumn BuildInstalledColumn()
        => BuildTemplateColumn(LibraryColumns.Installed, "", "InstalledCellTemplate", cannotResize: true);

    private DataGridTemplateColumn BuildTemplateColumn(string key, string header, string templateKey, bool cannotResize)
    {
        var column = new DataGridTemplateColumn
        {
            Header = header,
            CellTemplate = (DataTemplate)FindResource(templateKey),
            CanUserSort = false,
            CanUserResize = !cannotResize,
            CanUserReorder = !cannotResize,
            SortMemberPath = key,
        };

        // 勾列：打勾 → 整格绿底（2026-11-02 第二轮）；图标列：默认卡片底 + 组行按状态染色；两列都不受选中色影响且不画竖线
        column.CellStyle = key switch
        {
            LibraryColumns.Installed => (Style)FindResource("LibraryInstalledCellStyle"),
            LibraryColumns.Icon => (Style)FindResource("LibraryIconCellStyle"),
            _ => null,
        };
        if (key == LibraryColumns.Installed)
            column.HeaderStyle = (Style)FindResource("Theme_InstalledColumnHeaderStyle");

        if (cannotResize)
        {
            if (key == LibraryColumns.Icon)
            {
                var width = _vm?.LibraryRowHeight ?? 32;
                column.Width = new DataGridLength(width, DataGridLengthUnitType.Pixel);
                column.MinWidth = width;
            }
            else
            {
                var spec = LibraryColumns.Find(key);
                var width = spec?.DefaultWidth ?? 24;
                column.Width = new DataGridLength(width, DataGridLengthUnitType.Pixel);
                column.MinWidth = width;
            }
        }

        return column;
    }

    /// <summary>状态列：正常一行字；**兼容冲突时整格红底**（M5 才可能变红，接口已预留）。</summary>
    private static DataGridColumn BuildStateColumn()
    {
        var border = new FrameworkElementFactory(typeof(Border));
        border.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 4, 2, 4));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));
        border.SetBinding(Border.BackgroundProperty, new Binding(nameof(LibraryRow.StateBorderBackground)) { Mode = BindingMode.OneWay });
        border.SetBinding(Border.BorderBrushProperty, new Binding(nameof(LibraryRow.StateBorderBrush)) { Mode = BindingMode.OneWay });
        border.SetBinding(Border.BorderThicknessProperty, new Binding(nameof(LibraryRow.StateBorderThickness)) { Mode = BindingMode.OneWay });

        var text = new FrameworkElementFactory(typeof(System.Windows.Controls.TextBlock));
        text.SetBinding(System.Windows.Controls.TextBlock.TextProperty, new Binding(nameof(LibraryRow.StateText)) { Mode = BindingMode.OneWay });
        text.SetValue(FrameworkElement.ToolTipProperty, "");
        text.SetValue(LazyToolTipExtractorProperty, (Func<LibraryRow, string?>)(static r => r.StateTooltip));
        text.AddHandler(FrameworkElement.ToolTipOpeningEvent, new ToolTipEventHandler(OnLibraryCellToolTipOpening));
        text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        text.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 4, 0));
        border.AppendChild(text);

        return new DataGridTemplateColumn
        {
            Header = Strings.Main_Column_State,
            CellTemplate = new DataTemplate { VisualTree = border },
            CanUserSort = true,
            SortMemberPath = LibraryColumns.State,
        };
    }

    // ── 资料库右键复制（2026-11-01 用户要求）─────────────────────────────

    /// <summary>右键先选中鼠标下的行（WPF 默认右键不改选中，直接复制会复制上一行）。</summary>
    /// <summary>
    /// 右键时命中的行（2026-11-01）：右键菜单里的复制/打开都优先用它，避免 SelectedItem 滞后导致"打开路径坏"。
    /// 审查 N6：右键空白处必须清空，否则菜单会作用到上一次右键的旧行。
    /// </summary>
    private LibraryRow? _contextRow;

    // 多选拖动选择（Explorer 风格）
    private LibraryRow? _dragCandidateRow;
    private LibraryRow? _lastDragRow;
    private System.Windows.Point _dragStartPoint;
    private bool _dragMoved;

    private void OnLibraryPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
        if (row is null)
        {
            ClearLibraryContextMenu();
            e.Handled = true;
            return;
        }

        _contextRow = row.Item as LibraryRow;
        if (_contextRow is null || _contextRow.IsAppendedSeparator)
        {
            ClearLibraryContextMenu();
            e.Handled = true;
            return;
        }

        // 多选模式：右键未选中的文件行先选中它；组行永远不可选。
        if (_vm?.IsMultiSelectMode == true)
        {
            if (!_contextRow.IsGroup && !_contextRow.IsMultiSelected)
                _vm.ToggleLibraryMultiSelect(_contextRow);
            _multiLibraryContextMenu = BuildInstallToMenu(
                includeSelectionActions: true, isGroupRow: _contextRow.IsGroup);
            LibraryGrid.ContextMenu = _multiLibraryContextMenu;
            return;
        }

        // 单选模式：任意未选中行右键 = 先选中该行，再弹菜单（分组操作依赖 SelectedLibraryRow）。
        if (!row.IsSelected)
        {
            LibraryGrid.SelectedItem = _contextRow;
            if (_contextRow is not null) _vm!.SelectedLibraryRow = _contextRow;
        }
        LibraryGrid.ContextMenu = _singleLibraryContextMenu;
        RefreshSingleGroupMenu();
    }

    private void ClearLibraryContextMenu()
    {
        _contextRow = null;
        if (LibraryGrid.ContextMenu is { } menu) menu.IsOpen = false;
        LibraryGrid.ContextMenu = null;
    }

    private void OnSingleLibraryContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is ContextMenu menu) NormalizeMenuSeparators(menu);
    }

    private static void NormalizeMenuSeparators(ItemsControl menu)
    {
        var visibleItemSeen = false;
        Separator? pendingSeparator = null;

        foreach (var obj in menu.Items)
        {
            if (obj is Separator sep)
            {
                sep.Visibility = Visibility.Collapsed;
                if (visibleItemSeen && pendingSeparator is null)
                    pendingSeparator = sep;
                continue;
            }

            if (obj is UIElement el && el.Visibility == Visibility.Visible)
            {
                if (pendingSeparator is not null)
                {
                    pendingSeparator.Visibility = Visibility.Visible;
                    pendingSeparator = null;
                }
                visibleItemSeen = true;
                if (obj is MenuItem sub && sub.HasItems)
                    NormalizeMenuSeparators(sub);
            }
        }
    }

    private void RefreshSingleGroupMenu()
    {
        if (_vm is null) return;
        var target = _contextRow;
        var isGroupRow = target?.IsGroup == true;
        var hasFileRow = target is { IsGroup: false };
        SingleForceInstallMenu.Visibility = hasFileRow ? Visibility.Visible : Visibility.Collapsed;
        SingleInstallToMenu.Visibility = hasFileRow ? Visibility.Visible : Visibility.Collapsed;
        SingleInstallToMenu.IsEnabled = hasFileRow && _vm.HasSelectedDevice;
        SingleInstallOptionsMenu.Visibility = hasFileRow ? Visibility.Visible : Visibility.Collapsed;
        SingleInstallOptionsMenu.IsEnabled = hasFileRow && _vm.HasSelectedDevice;
        SingleInstallToMenu.Items.Clear();
        if (hasFileRow)
        {
            PopulateInstallToItems(SingleInstallToMenu);
            MenuShortcutIcons.ApplyFromTags(SingleInstallToMenu);
        }
        SingleJoinGroupMenu.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        SingleNewGroupMenu.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        SingleManageGroupsMenu.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        SingleRemoveGroupMenu.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        SingleCopyFileNameMenu.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        SingleCopyFilePathMenu.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        SingleOpenFilePathMenu.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        if (!isGroupRow)
        {
            SingleJoinGroupMenu.Items.Clear();
            foreach (var option in _vm.GroupFilterOptions.Skip(1))
            {
                var name = option.Name;
                var item = new MenuItem { Header = name };
                item.Click += (_, _) => _vm.AddSelectedToGroup(name);
                SingleJoinGroupMenu.Items.Add(item);
            }
            if (SingleJoinGroupMenu.Items.Count == 0)
                SingleJoinGroupMenu.Items.Add(new MenuItem { Header = Strings.Main_Menu_NoGroups, IsEnabled = false });
            SingleRemoveGroupMenu.IsEnabled =
                !IsAllGroupActive() &&
                hasFileRow;
        }
        NormalizeMenuSeparators(SingleLibraryContextMenu);
    }

    private bool IsAllGroupActive()
        => _vm is null ||
           _vm.GroupFilterOptions.Count == 0 ||
           string.Equals(_vm.ActiveGroupName, _vm.GroupFilterOptions[0].Name, StringComparison.Ordinal);

    /// <summary>右键目标行：仅取本次右键命中的行，不回落到选中行。</summary>
    private LibraryRow? ContextRow => _contextRow;

    private void OnForceInstallClick(object sender, RoutedEventArgs e)
    {
        var row = ContextRow;
        if (row is null || row.IsGroup) return;
        _vm?.ForceInstallToCurrentDevice(row);
    }

    private void OnCopyBundleId(object sender, RoutedEventArgs e) => CopyToClipboard(LibraryCopy.BundleId(ContextRow), "BundleId");
    private void OnCopyName(object sender, RoutedEventArgs e) => CopyToClipboard(LibraryCopy.Name(ContextRow), Strings.Main_Column_Name);
    private void OnCopyVersion(object sender, RoutedEventArgs e) => CopyToClipboard(LibraryCopy.Version(ContextRow), Strings.Main_Column_Version);
    private void OnCopyMinOs(object sender, RoutedEventArgs e) => CopyToClipboard(LibraryCopy.MinOs(ContextRow), Strings.Main_Column_MinOs);
    private void OnCopyFileName(object sender, RoutedEventArgs e) => CopyToClipboard(LibraryCopy.FileName(ContextRow), Strings.Main_Library_SearchFieldFileName);
    private void OnCopyFilePath(object sender, RoutedEventArgs e) => CopyToClipboard(LibraryCopy.FilePath(ContextRow), Strings.Main_Column_FilePath);
    private void OnCopyRow(object sender, RoutedEventArgs e) => CopyToClipboard(LibraryCopy.Row(ContextRow), Strings.Main_Copy_Field_Row);

    /// <summary>右键「打开文件路径」：经共享 STA 打开器选中该文件（2026-11-29 改走 STA + 按需提权兜底）。</summary>
    private void OnOpenFilePath(object sender, RoutedEventArgs e)
        => OpenFilePathForRow(ContextRow);

    private void OpenFilePathForRow(LibraryRow? row)
        => SafeFireAndForget.RunHandler(async () =>
        {
            if (_vm is null) return;
            if (row is not null && row.IsGroup) return;

            var path = LibraryCopy.FilePath(row);
            if (string.IsNullOrWhiteSpace(path))
            {
                _vm.ShowError(Strings.Main_Status_NoFilePath);
                return;
            }

            var reachability = await _vm.ProbeFileReachableAsync(path);
            if (reachability == MainViewModel.FileReachability.TimedOut)
            {
                _vm.ShowError(Strings.Format(nameof(Strings.Main_Status_DriveTimedOutFormat), path));
                return;
            }
            if (reachability == MainViewModel.FileReachability.Missing)
            {
                _vm.MarkRowMissingIfReachable(row);
                _vm.ShowError(Strings.Format(nameof(Strings.Main_Status_FileNotFoundFormat), path));
                return;
            }

            try
            {
                var result = await IdeviceShared.ShellFolderOpener.RevealAsync(path, "--reveal-path");
                if (!result.Ok)
                    _vm.ShowError(Strings.Format(nameof(Strings.Main_Status_OpenFilePathFailedFormat), path));
            }
            catch (Exception ex)
            {
                _vm.ShowError(Strings.Format(nameof(Strings.Main_Status_OpenFilePathExceptionFormat), ex.GetType().Name, ex.Message));
            }
        }, "打开文件目录");

    // ── 设备「更多 ▾」菜单（M4-b4：单列「值 + 点击复制」，复制不提示） ─────────────────────

    /// <summary>
    /// 设备页签点击 → 通知 ViewModel 起"停留 800 ms 隐藏终态进度"的计时（2026-11-02 用户定）。
    /// 点已选中的页签不会改 SelectedItem，所以必须在这里直接通知。
    /// </summary>
    private void OnDeviceTabClicked(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null) return;

        var current = e.OriginalSource as DependencyObject;
        while (current is not null and not TabItem) current = VisualTreeHelper.GetParent(current);
        if (current is TabItem { DataContext: DeviceQueueViewModel device }) _vm.NoteDeviceTabClicked(device);
    }

    /// <summary>「更多 ▾」按钮：点一下把按钮的 ContextMenu 弹在它下面。</summary>
    private void OnMoreDeviceInfoClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button) return;
        menu.PlacementTarget = button;
        menu.IsOpen = true;
    }

    /// <summary>静默复制（2026-11-01 用户要求：复制不提示）：空值 / 剪贴板被占用都不打扰界面。</summary>
    private static void CopySilently(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (TryCopySilently(text)) return;

        // 实测「启动后第一次复制」偶尔整段被占用（连续 3 次都失败）→ 150 ms 后再补两次（不阻断 UI、不提示）。
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!TryCopySilently(text)) TryCopySilently(text);
        };
        timer.Start();
    }

    /// <summary>立即尝试写剪贴板并读回比对；成功 true（失败不抛、不提示）。</summary>
    private static bool TryCopySilently(string text)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                Clipboard.SetDataObject(text, copy: true);
                if (Clipboard.GetText() == text) return true;
            }
            catch (Exception)
            {
                // 剪贴板被其他进程占用等：继续尝试
            }
        }

        return false;
    }

    private void OnCopyDeviceEcidHex(object sender, RoutedEventArgs e) =>
        CopySilently(SelectedDevice?.Device.EcidHex);

    private void OnCopyDeviceEcidDecimal(object sender, RoutedEventArgs e) =>
        CopySilently(SelectedDevice?.Device.Ecid);

    private void OnCopyDeviceSerial(object sender, RoutedEventArgs e) =>
        CopySilently(SelectedDevice?.Device.Serial);

    private void OnCopyDeviceUdid(object sender, RoutedEventArgs e) =>
        CopySilently(SelectedDevice?.Device.Udid);

    private void OnCopyDeviceModelNumber(object sender, RoutedEventArgs e) =>
        CopySilently(SelectedDevice?.Device.ModelNumber);

    private void OnCopyDeviceHardwareModel(object sender, RoutedEventArgs e) =>
        CopySilently(SelectedDevice?.Device.HardwareModel);

    private DeviceQueueViewModel? SelectedDevice => _vm?.SelectedDevice;

    private LibraryRow? SelectedLibraryRow => _vm?.SelectedLibraryRow;

    /// <summary>复制到剪贴板：常规成功不占用重要状态栏，失败时走状态红字提示。</summary>
    private void CopyToClipboard(string? text, string what)
    {
        if (_vm is null || string.IsNullOrWhiteSpace(text)) return;

        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            _vm.ShowError(Strings.Format(nameof(Strings.Main_Status_CopyFailedFormat), what, ex.GetType().Name, ex.Message));
        }
    }

    private static T? FindAncestor<T>(DependencyObject? start) where T : DependencyObject
    {
        var current = start;
        while (current is not null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    /// <summary>
    /// 导出日志（2026-11-01 用户要求）：默认目录**程序目录**、默认名 `日志-yyyyMMdd-HHmmss.txt`；
    /// 对话框是用户交互（UI 线程），真正写盘在 <see cref="MainViewModel.ExportLogAsync"/> 里走 Task.Run。
    /// </summary>
    /// <summary>B4 收尾（2026-11-04）：只清空日志面板，不动文件日志。</summary>
    private void OnClearLogClick(object sender, RoutedEventArgs e) => _vm?.ClearLog();

    /// <summary>
    /// 列显示/隐藏接口（M4-b5，2026-11-04）：按稳定 key 改运行时列可见性；
    /// 关窗时 <see cref="CaptureLibraryColumns"/> 会把当前可见性一起写进 `Grid.Columns`。
    /// </summary>
    internal void SetLibraryColumnVisible(string key, bool visible)
    {
        foreach (var column in LibraryGrid.Columns)
        {
            if (_columnKeys.TryGetValue(column, out var columnKey) && string.Equals(columnKey, key, StringComparison.Ordinal))
            {
                column.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                return;
            }
        }
    }

    /// <summary>读运行时列可见性；key 不存在返回 null。</summary>
    internal bool? IsLibraryColumnVisible(string key)
    {
        foreach (var column in LibraryGrid.Columns)
        {
            if (_columnKeys.TryGetValue(column, out var columnKey) && string.Equals(columnKey, key, StringComparison.Ordinal))
                return column.Visibility == Visibility.Visible;
        }

        return null;
    }

    private void OnAdvancedFilterClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var window = new AdvancedFilterWindow(_vm.CaptureAdvancedFilter(), state => _vm.ApplyAdvancedFilter(state), this);
        window.ShowDialog();
    }

    private void OnExportLogClick(object sender, RoutedEventArgs e)
        => SafeFireAndForget.RunHandler(async () =>
        {
            if (_vm is null) return;

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Title = Strings.Main_Dialog_ExportLogTitle,
                Filter = Strings.Main_Dialog_ExportLogFilter,
                DefaultExt = ".txt",
                FileName = LogExport.DefaultFileName(DateTime.Now),
                InitialDirectory = AppPaths.ProgramDirectory,
                AddExtension = true,
                OverwritePrompt = true,
            };

            if (dialog.ShowDialog() != true) return;
            await _vm.ExportLogAsync(dialog.FileName);
        }, "导出日志");

    internal void OpenIdeviceIndex()
        => OnOpenIndexClick(this, new RoutedEventArgs());

    // ── 添加扫描根 / 索引工具（2026-11-22） ───────────────────────────────
    private void OnOpenIndexClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var exe = Path.Combine(AppContext.BaseDirectory, "IdeviceIndex.exe");
        if (!File.Exists(exe))
        {
            var message = Strings.Main_Index_MissingExe;
            _vm.ShowError(message);
            AppDialog.Show(this, message, Strings.Main_Index_DialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("--lang");
            psi.ArgumentList.Add(UiLanguage.CurrentLanguage);
            using var proc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            var message = Strings.Format(nameof(Strings.Main_Index_LaunchFailedFormat), ex.Message);
            _vm.ShowError(message);
            AppDialog.Show(this, message, Strings.Main_Index_DialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnOpenCyDownloadClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var exe = Path.Combine(AppContext.BaseDirectory, "CyDownloadRefresh.exe");
        if (!File.Exists(exe))
        {
            var message = Strings.Main_CyDownload_MissingExe;
            _vm.ShowError(message);
            AppDialog.Show(this, message, Strings.Main_CyDownload_DialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
            };
            psi.ArgumentList.Add("--lang");
            psi.ArgumentList.Add(UiLanguage.CurrentLanguage);

            var dev = _vm.SelectedDevice?.Device;
            if (dev is not null)
            {
                if (!string.IsNullOrWhiteSpace(dev.Version))
                {
                    psi.ArgumentList.Add("--ios");
                    psi.ArgumentList.Add(dev.Version);
                }
                if (!string.IsNullOrWhiteSpace(dev.Product))
                {
                    psi.ArgumentList.Add("--product");
                    psi.ArgumentList.Add(dev.Product);
                }
            }

            using var proc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            var message = Strings.Format(nameof(Strings.Main_CyDownload_LaunchFailedFormat), ex.Message);
            _vm.ShowError(message);
            AppDialog.Show(this, message, Strings.Main_CyDownload_DialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnOpenIdeviceWebClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var exe = Path.Combine(AppContext.BaseDirectory, "IdeviceWeb.exe");
        if (!File.Exists(exe))
        {
            var message = Strings.Main_IdeviceWeb_MissingExe;
            _vm.ShowError(message);
            AppDialog.Show(this, message, Strings.Main_IdeviceWeb_DialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = false,
            };
            foreach (var arg in BuildIdeviceWebArguments(
                         UiLanguage.CurrentLanguage,
                         AppPaths.AllowDataDirectoryOverride,
                         AppPaths.DataDirectory,
                         AppPaths.WritableRootDirectory))
            {
                psi.ArgumentList.Add(arg);
            }

            using var proc = Process.Start(psi);
        }
        catch (Exception ex)
        {
            var message = Strings.Format(nameof(Strings.Main_IdeviceWeb_LaunchFailedFormat), ex.Message);
            _vm.ShowError(message);
            AppDialog.Show(this, message, Strings.Main_IdeviceWeb_DialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    internal static IReadOnlyList<string> BuildIdeviceWebArguments(
        string language,
        bool allowDataDirOverride,
        string dataDirectory,
        string writableRootDirectory)
    {
        var args = new List<string>(10)
        {
            "--lang",
            language
        };
        if (allowDataDirOverride)
            args.Add(AppPaths.AllowTestDataDirArg);

        var libraryDb = Path.Combine(dataDirectory, "library.db");

        string? cyDataOverride = allowDataDirOverride
            ? AppPaths.TryNormalizeOverridePath(Environment.GetEnvironmentVariable("CYDOWNLOAD_DATA"))
            : null;
        var archiveDb = !string.IsNullOrWhiteSpace(cyDataOverride)
            ? Path.Combine(cyDataOverride, "archive.db")
            : Path.Combine(writableRootDirectory, "cydownload", "archive.db");

        string? indexDataOverride = allowDataDirOverride
            ? AppPaths.TryNormalizeOverridePath(Environment.GetEnvironmentVariable("IDEVICEINDEX_DATA"))
            : null;
        var indexerSettingsPath = Path.Combine(
            !string.IsNullOrWhiteSpace(indexDataOverride) ? indexDataOverride : dataDirectory,
            "indexer.json");
        var customIndexDb = TryReadCustomIndexDbPath(indexerSettingsPath);
        var indexDb = !string.IsNullOrWhiteSpace(customIndexDb)
            ? customIndexDb
            : !string.IsNullOrWhiteSpace(indexDataOverride)
                ? Path.Combine(indexDataOverride, "index", "index.db")
                : Path.Combine(writableRootDirectory, "index", "index.db");

        args.Add("--library-db");
        args.Add(libraryDb);
        args.Add("--archive-db");
        args.Add(archiveDb);
        args.Add("--index-db");
        args.Add(indexDb);
        return args;
    }

    private static string? TryReadCustomIndexDbPath(string indexerSettingsPath)
    {
        try
        {
            if (!File.Exists(indexerSettingsPath))
                return null;

            var node = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(indexerSettingsPath))
                as System.Text.Json.Nodes.JsonObject;
            var raw = node?["Index.DbPath"]?.GetValue<string>();
            return AppPaths.TryNormalizeOverridePath(raw);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsShshCheckerRunning()
    {
        try
        {
            if (System.Threading.Mutex.TryOpenExisting(ShshStatusService.GuiSingleInstanceMutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }
        }
        catch (UnauthorizedAccessException)
        {
            return true;
        }
        catch
        {
            return false;
        }

        return false;
    }

    private void OnOpenShshCheckerClick(object sender, RoutedEventArgs e)
        => SafeFireAndForget.RunHandler(async () =>
        {
            if (_vm is null) return;
            var nowTick = Environment.TickCount64;
            if (_lastShshLaunchTickMs != 0 && nowTick - _lastShshLaunchTickMs < 5000 && IsShshCheckerRunning())
            {
                return;
            }

            var exe = Path.Combine(AppContext.BaseDirectory, ShshStatusService.ExecutableFileName);
            var exists = await Task.Run(() => File.Exists(exe)).ConfigureAwait(true);
            if (!exists)
            {
                var message = Strings.Main_Shsh_MissingExe;
                _vm.ShowError(message);
                AppDialog.Show(this, message, Strings.Main_Shsh_DialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }

            try
            {
                var device = _vm.SelectedDevice?.Device;
                var ecidArg = ShshStatusService.TryResolveEcidArgument(device);
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = AppContext.BaseDirectory,
                    UseShellExecute = false,
                    RedirectStandardInput = ecidArg is not null,
                };
                foreach (var arg in ShshStatusService.BuildGuiArguments(device, UiLanguage.CurrentLanguage, ecidViaStdin: true))
                {
                    psi.ArgumentList.Add(arg);
                }

                using var proc = Process.Start(psi);
                if (proc is not null && ecidArg is not null)
                {
                    await proc.StandardInput.WriteLineAsync(ecidArg).ConfigureAwait(true);
                    proc.StandardInput.Close();
                }

                _lastShshLaunchTickMs = Environment.TickCount64;
            }
            catch (Exception ex)
            {
                var message = Strings.Format(nameof(Strings.Main_Shsh_LaunchFailedFormat), ex.Message);
                _vm.ShowError(message);
                AppDialog.Show(this, message, Strings.Main_Shsh_DialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }, "打开 SHSHChecker");

    private void OnAddRootClick(object sender, RoutedEventArgs e)
        => SafeFireAndForget.RunHandler(async () =>
        {
            if (_vm is null || !_vm.IsLibraryInteractive || _addingRoot) return;
            _addingRoot = true;
            try
            {
                var dialog = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = Strings.Main_Dialog_AddScanRootTitle,
                    Multiselect = false,
                };

                if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
                await _vm.AddRootAsync(dialog.FolderName);
            }
            catch (Exception ex)
            {
                _vm.ShowError(Strings.Format(nameof(Strings.Main_Status_AddScanRootFailedFormat), ex.GetType().Name, ex.Message));
            }
            finally
            {
                _addingRoot = false;
            }
        }, "添加扫描根");

    // ── 刷新：清除状态标记（按钮 + 右键菜单共用） ─────────────────────────
    /// <summary>
    /// 刷新（工具栏 ⟳ + 右键菜单共用；2026-11-02 用户定**与「清空已结束」合并**）：
    /// 清当前设备已结束任务 + 清资料库红/黄/绿标记（勾保留）。
    /// </summary>
    private void OnClearMarksClick(object sender, RoutedEventArgs e) => _vm?.RefreshMarksAndClearFinished();

    // ── 多选 / 安装到…（2026-11-07） ──────────────────────────────────────────

    private void OnToggleMultiSelectClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        _vm.ToggleMultiSelectMode();
        ApplyMultiSelectMode();
    }

    private void ApplyMultiSelectMode()
    {
        if (_vm is null) return;
        if (_vm.IsMultiSelectMode)
        {
            LibraryGrid.SelectedItem = null;
            ClearArmedRow();
            _multiLibraryContextMenu = BuildInstallToMenu(includeSelectionActions: true);
            LibraryGrid.ContextMenu = _multiLibraryContextMenu;
        }
        else
        {
            LibraryGrid.ContextMenu = _singleLibraryContextMenu;
        }
    }

    private void OnInstallOptionsClick(object sender, RoutedEventArgs e)
        => OpenInstallToWindow();

    /// <summary>单选/多选右键共用「安装到…」项；仅保留全部设备及各在线设备。</summary>
    private void PopulateInstallToItems(ItemsControl container)
    {
        var all = new MenuItem
        {
            Header = Strings.Main_Menu_AllDevices,
            Tag = "A",
        };
        var allInstall = new MenuItem { Header = Strings.Main_Menu_Install, Tag = "I" };
        allInstall.Click += (_, _) => _ = SafeFireAndForget.Run(
            () => _vm?.EnqueueSelectionToAllOnlineAsync() ?? Task.CompletedTask,
            "批量入队所有设备");
        all.Items.Add(allInstall);
        container.Items.Add(all);
        container.Items.Add(new Separator());

        if (_vm is not null)
        {
            foreach (var device in _vm.Devices.Where(d => d.Device.Online))
            {
                var target = device;
                var deviceItem = new MenuItem { Header = target.Device.ShortName };
                var install = new MenuItem { Header = Strings.Main_Menu_Install, Tag = "I" };
                install.Click += (_, _) => _ = SafeFireAndForget.Run(
                    () => _vm?.EnqueueSelectionToDeviceAsync(target) ?? Task.CompletedTask,
                    "批量入队设备");
                deviceItem.Items.Add(install);
                container.Items.Add(deviceItem);
            }
        }
    }

    private ContextMenu BuildInstallToMenu(bool includeSelectionActions, bool isGroupRow = false)
    {
        var menu = new ContextMenu();
        menu.PreviewKeyDown += OnContextMenuPreviewKeyDown;
        PopulateInstallToItems(menu);
        var optionsItem = new MenuItem
        {
            Header = Strings.Main_Menu_InstallOptions,
            Tag = "K",
        };
        optionsItem.Click += (_, _) => OpenInstallToWindow();
        menu.Items.Insert(1, optionsItem);

        if (includeSelectionActions)
        {
            if (!isGroupRow)
            {
                menu.Items.Add(new Separator());
                var join = new MenuItem
                {
                    Header = Strings.Main_Menu_AddToGroup,
                    Tag = "G",
                };
                if (_vm is not null)
                {
                    foreach (var groupOption in _vm.GroupFilterOptions.Skip(1))
                    {
                        var name = groupOption.Name;
                        var item = new MenuItem { Header = name };
                        item.Click += (_, _) => _vm?.AddSelectedToGroup(name);
                        join.Items.Add(item);
                    }
                }
                if (join.Items.Count == 0)
                    join.Items.Add(new MenuItem { Header = Strings.Main_Menu_NoGroups, IsEnabled = false });
                menu.Items.Add(join);
                AddShortcutItem(menu, Strings.Main_Menu_NewGroup, "W", OnNewGroupClick);
                AddShortcutItem(menu, Strings.Main_Menu_ManageGroups, "M", OnManageGroupsClick);
                var remove = new MenuItem
                {
                    Header = Strings.Main_Menu_RemoveFromGroup,
                    Tag = "X",
                    IsEnabled = !IsAllGroupActive(),
                };
                remove.Click += (_, _) => _vm?.RemoveSelectedFromActiveGroup();
                menu.Items.Add(remove);
            }

            menu.Items.Add(new Separator());
            var selectAll = new MenuItem
            {
                Header = Strings.Main_Menu_SelectAllItems,
                Tag = "S",
            };
            selectAll.Click += (_, _) => _vm?.SelectAllVisibleLibraryRows();
            menu.Items.Add(selectAll);
            var clear = new MenuItem
            {
                Header = Strings.Main_Menu_ClearAllItems,
                Tag = "Z",
            };
            clear.Click += (_, _) => _vm?.ClearMultiSelection();
            menu.Items.Add(clear);
            menu.Items.Add(new Separator());
            AddShortcutItem(menu, Strings.Main_Menu_ExitMultiSelect, "L", OnToggleMultiSelectClick);
        }

        NormalizeMenuSeparators(menu);
        MenuShortcutIcons.ApplyFromTags(menu);
        return menu;
    }

    private void OnNewGroupClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var dialog = new GroupNameWindow(Strings.Main_Dialog_NewGroupTitle, "") { Owner = this };
        if (dialog.ShowDialog() != true) return;
        var error = _vm.CreateGroup(dialog.GroupName);
        if (error is not null)
            AppDialog.Show(this, error, Strings.Main_Dialog_NewGroupTitle, MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    private void OnRemoveFromGroupClick(object sender, RoutedEventArgs e)
        => _vm?.RemoveSelectedFromActiveGroup();

    private void OnManageGroupsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        new GroupManagerWindow(_vm) { Owner = this }.ShowDialog();
    }

    private void OpenInstallToWindow()
    {
        if (_vm is null) return;
        var window = new InstallToWindow(_vm) { Owner = this };
        if (window.ShowDialog() == true)
            _ = SafeFireAndForget.Run(() => _vm.EnqueueSelectionToUdidsAsync(window.SelectedUdids), "批量入队指定设备");
    }

    private void OnDeleteMissingRecordsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        SafeFireAndForget.RunHandler(() => _vm.DeleteMissingRecordsAsync(), "删除不存在文件的记录");
    }

    private void OnToggleMissingClick(object sender, RoutedEventArgs e) => _vm?.ToggleMissingFiles();

    private void OnSearchOptionsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || button.ContextMenu is null) return;

        // 菜单里的勾选状态每次打开时按 VM 同步（模式项不走绑定，避免双向绑定打架）
        ModeContains.IsChecked = _vm.SearchMatchMode == SearchMatchMode.Contains;
        ModePrefix.IsChecked = _vm.SearchMatchMode == SearchMatchMode.Prefix;
        ModeExact.IsChecked = _vm.SearchMatchMode == SearchMatchMode.Exact;

        button.ContextMenu.PlacementTarget = button;
        button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        button.ContextMenu.IsOpen = true;
    }

    private void OnSearchModeContains(object sender, RoutedEventArgs e) => SetSearchMode(SearchMatchMode.Contains);

    private void OnSearchModePrefix(object sender, RoutedEventArgs e) => SetSearchMode(SearchMatchMode.Prefix);

    private void OnSearchModeExact(object sender, RoutedEventArgs e) => SetSearchMode(SearchMatchMode.Exact);

    private void SetSearchMode(SearchMatchMode mode)
    {
        _vm.SetSearchMatchMode(mode);
        ModeContains.IsChecked = mode == SearchMatchMode.Contains;
        ModePrefix.IsChecked = mode == SearchMatchMode.Prefix;
        ModeExact.IsChecked = mode == SearchMatchMode.Exact;

        if (SearchOptionsButton.ContextMenu is { } menu) menu.IsOpen = false;
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        var hasText = !string.IsNullOrEmpty(SearchBox.Text);
        if (SearchPlaceholder is not null)
            SearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        if (SearchClearButton is not null)
            SearchClearButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;

        if (_vm is null) return;      // InitializeComponent 期间可能先触发
        if (string.IsNullOrEmpty(SearchBox.Text))
            _isSearchImeComposing = false;
        if (_isSearchImeComposing) return;
        // 防抖在 ViewModel 里做（>1000 行才默认 60 ms 延迟，日常即时；可单测）
        _vm.LibrarySearchText = SearchBox.Text;
    }

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void OnLibrarySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null) return;
        if (_vm.IsMultiSelectMode)
        {
            // 多选走自定义 IsMultiSelected，不让 DataGrid 的灰色系统选中态盖上来。
            if (LibraryGrid.SelectedItem is not null) LibraryGrid.SelectedItem = null;
            return;
        }
        _vm.SelectedLibraryRow = LibraryGrid.SelectedItem as LibraryRow;
    }

    /// <summary>点列头：把排序交给 <see cref="LibraryView"/>（组行跟着重排，不会散架）。</summary>
    private void OnLibrarySorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (_vm is null) return;
        if (_columnKeys.TryGetValue(e.Column, out var key) is false) return;
        if (!Enum.TryParse<LibrarySortField>(ToSortField(key), out var field)) return;

        // 2026-11-01 用户定：第一次点该列按列默认方向（数值列降序 / 文本列升序），同列再点则反向
        var descending = LibraryPrefs.NextDescending(_vm.LibrarySort, field);

        // 审查 N1：先真正排序（写 _vm.LibrarySort），再同步 ▲/▼，否则箭头读的是旧方向
        _vm.SetLibrarySort(field, descending);
        ApplySortIndicators(e.Column);
    }

    /// <summary>把 ▲/▼ 指示器同步到指定列（其余列清空）。</summary>
    private void ApplySortIndicators(DataGridColumn? sortedColumn)
    {
        if (_vm is null) return;

        var sort = _vm.LibrarySort;
        foreach (var column in LibraryGrid.Columns)
        {
            if (!_columnKeys.TryGetValue(column, out var key)) continue;
            if (!Enum.TryParse<LibrarySortField>(ToSortField(key), out var field)) continue;

            if (sortedColumn is not null && !ReferenceEquals(column, sortedColumn)) continue;

            column.SortDirection = field == sort.Field
                ? (sort.Descending
                    ? System.ComponentModel.ListSortDirection.Descending
                    : System.ComponentModel.ListSortDirection.Ascending)
                : null;
        }
    }

    /// <summary>启动/重建后按当前排序刷新列头箭头。</summary>
    private void SyncSortIndicatorsFromViewModel()
    {
        if (_vm is null) return;
        ApplySortIndicators(sortedColumn: null);
    }

    private static string ToSortField(string key) => key switch
    {
        LibraryColumns.AppSize => nameof(LibrarySortField.AppSize),
        LibraryColumns.Name => nameof(LibrarySortField.Name),
        LibraryColumns.Version => nameof(LibrarySortField.Version),
        LibraryColumns.MinOs => nameof(LibrarySortField.MinOs),
        LibraryColumns.DeviceFamily => nameof(LibrarySortField.DeviceFamily),
        LibraryColumns.BundleId => nameof(LibrarySortField.BundleId),
        LibraryColumns.Arch => nameof(LibrarySortField.Arch),
        LibraryColumns.FileSize => nameof(LibrarySortField.FileSize),
        LibraryColumns.State => nameof(LibrarySortField.State),
        _ => "",
    };

    // ── 行高快捷调节（2026-11-01 用户定：设置键 Grid.RowHeight；设置面板留 M7） ──────────
    private void OnRowHeightSmall(object sender, RoutedEventArgs e) => SetLibraryRowHeight(24);

    private void OnRowHeightMedium(object sender, RoutedEventArgs e) => SetLibraryRowHeight(32);

    private void OnRowHeightLarge(object sender, RoutedEventArgs e) => SetLibraryRowHeight(40);

    private void SetLibraryRowHeight(double value)
    {
        if (_vm is null) return;
        _vm.LibraryRowHeight = value;
        ApplyIconColumnWidth();
    }

    // ── 左侧「资料库 / 设备应用」切换（2026-11-06 最小原型） ────────────────

    private void OnLibraryModeClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || !_vm.IsDeviceAppsMode) return;
        _vm.IsDeviceAppsMode = false;
        ApplyLeftMode();
    }

    private void OnDeviceAppsModeClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _vm.IsDeviceAppsMode) return;
        _vm.IsDeviceAppsMode = true;
        ApplyLeftMode();
    }

    private void OnToggleDeviceAppsMultiSelectClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        ClearDeviceAppArmed();
        _vm.ToggleDeviceAppsMultiSelectMode();
        DeviceAppsGrid.SelectedItem = null;
    }

    private void OnUninstallSelectedDeviceAppsClick(object sender, RoutedEventArgs e)
        => _vm?.UninstallSelectedDeviceApps();

    private void OnSelectAllDeviceAppsClick(object sender, RoutedEventArgs e)
        => _vm?.SelectAllDeviceApps();

    private void OnClearDeviceAppsSelectionClick(object sender, RoutedEventArgs e)
        => _vm?.ClearDeviceAppsSelection();

    private void OnStopAndSaveScanClick(object sender, RoutedEventArgs e)
        => _vm?.RequestStopAndSaveScan();

    private void ApplyLeftMode()
    {
        var deviceMode = _vm?.IsDeviceAppsMode == true;
        LibraryModeButton.Tag = deviceMode ? null : "Active";
        DeviceAppsModeButton.Tag = deviceMode ? "Active" : null;
        var libraryControls = deviceMode ? Visibility.Collapsed : Visibility.Visible;
        BundleModeCombo.Visibility = libraryControls;
        LibrarySearchBorder.Visibility = libraryControls;
        AdvancedFilterGroupBorder.Visibility = libraryControls;
        AdvancedFilterToggle.Visibility = libraryControls;
        AdvancedFilterButton.Visibility = libraryControls;
        CompatFilterCombo.Visibility = libraryControls;
        LibraryCountBadge.Visibility = libraryControls;
        LibraryCount.Visibility = libraryControls;
        MultiSelectButton.Visibility = libraryControls;
        GroupFilterCombo.Visibility = libraryControls;
        var deviceControls = deviceMode ? Visibility.Visible : Visibility.Collapsed;
        DeviceAppsMultiSelectButton.Visibility = deviceControls;
        DeviceAppsCountBadge.Visibility = deviceControls;
        LibraryToolbar.InvalidateMeasure();
        LibraryGrid.Visibility = deviceMode ? Visibility.Collapsed : Visibility.Visible;
        DeviceAppsGrid.Visibility = deviceMode ? Visibility.Visible : Visibility.Collapsed;
        if (!deviceMode)
        {
            ClearDeviceAppArmed();
            _vm?.ExitDeviceAppsMultiSelect();
        }
    }

    private DeviceAppRow? _deviceAppArmed;
    private long _deviceAppArmedAtMs;
    private DispatcherTimer? _deviceAppArmedTimer;

    // 设备应用拖动多选：与资料库共用 VM 的范围选择接口。
    private DeviceAppRow? _deviceAppDragCandidate;
    private DeviceAppRow? _lastDeviceAppDragRow;
    private System.Windows.Point _deviceAppDragStartPoint;
    private bool _deviceAppDragMoved;

    private void OnDeviceAppsPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null) return;
        var row = FindDataContext<DeviceAppRow>(e.OriginalSource);
        if (row is null) return;

        // 设备应用页多选：与资料库同样的拖动范围选择；未拖动时在 MouseUp 才切换选中。
        if (_vm.IsDeviceAppsMultiSelectMode)
        {
            ClearDeviceAppArmed();
            DeviceAppsGrid.SelectedItem = null;
            _deviceAppDragCandidate = row;
            _lastDeviceAppDragRow = null;
            _deviceAppDragStartPoint = e.GetPosition(DeviceAppsGrid);
            _deviceAppDragMoved = false;
            DeviceAppsGrid.CaptureMouse();
            e.Handled = true;
            return;
        }

        var now = Environment.TickCount64;
        if (ReferenceEquals(row, _deviceAppArmed) && DoubleClickState.IsSecondClick(_deviceAppArmedAtMs, now))
        {
            ClearDeviceAppArmed();
            _vm.UninstallDeviceApp(row);
            e.Handled = true;
            return;
        }

        // 复用资料库的单击待确认视觉：第一次单击深蓝，400 ms 后恢复（选中行显示灰）
        ClearDeviceAppArmed();
        _deviceAppArmed = row;
        _deviceAppArmedAtMs = now;
        row.IsArmed = true;
        _deviceAppArmedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DoubleClickState.WindowMs) };
        _deviceAppArmedTimer.Tick += (_, _) => ClearDeviceAppArmed();
        _deviceAppArmedTimer.Start();
    }

    private void OnDeviceAppsPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null) return;
        var row = FindDataContext<DeviceAppRow>(e.OriginalSource);
        if (row is null)
        {
            DeviceAppsGrid.ContextMenu = null;
            return;
        }

        // 右键行本身也参与多选：多选模式下右键未选中项先选中，再给出“卸载选中”。
        if (_vm.IsDeviceAppsMultiSelectMode && !row.IsMultiSelected)
        {
            _vm.ToggleDeviceAppMultiSelect(row);
            RefreshDeviceAppsSelectionBindings();
        }

        DeviceAppsGrid.ContextMenu = BuildDeviceAppsContextMenu(row);
        DeviceAppsGrid.ContextMenu.PlacementTarget = DeviceAppsGrid;
        DeviceAppsGrid.ContextMenu.IsOpen = true;
        e.Handled = true;
    }

    private ContextMenu BuildDeviceAppsContextMenu(DeviceAppRow row)
    {
        var menu = new ContextMenu();
        menu.PreviewKeyDown += OnContextMenuPreviewKeyDown;
        var single = new MenuItem
        {
            Header = Strings.Main_DeviceApps_MenuUninstallThis,
            Tag = "U",
        };
        single.Click += (_, _) => _vm?.UninstallDeviceApp(row);
        menu.Items.Add(single);

        if (_vm?.IsDeviceAppsMultiSelectMode == true)
        {
            var selected = _vm.DeviceAppsSelectedCount;
            var batch = new MenuItem
            {
                Header = Strings.Format(nameof(Strings.Main_DeviceApps_MenuUninstallSelectedFormat), selected),
                Tag = "D",
                IsEnabled = selected > 0,
            };
            batch.Click += (_, _) => _vm?.UninstallSelectedDeviceApps();
            menu.Items.Add(batch);

            menu.Items.Add(new Separator());
            var all = new MenuItem
            {
                Header = Strings.Main_Menu_SelectAllItems,
                Tag = "S",
            };
            all.Click += (_, _) =>
            {
                _vm?.SelectAllDeviceApps();
                RefreshDeviceAppsSelectionBindings();
            };
            menu.Items.Add(all);
            var clear = new MenuItem
            {
                Header = Strings.Main_Menu_ClearAllItems,
                Tag = "Z",
            };
            clear.Click += (_, _) =>
            {
                _vm?.ClearDeviceAppsSelection();
                RefreshDeviceAppsSelectionBindings();
            };
            menu.Items.Add(clear);
            menu.Items.Add(new Separator());
            var exitMulti = new MenuItem
            {
                Header = Strings.Main_Menu_ExitMultiSelect,
                Tag = "L",
            };
            exitMulti.Click += (_, _) =>
            {
                if (_vm is null) return;
                _vm.ToggleDeviceAppsMultiSelectMode();
                RefreshDeviceAppsSelectionBindings();
            };
            menu.Items.Add(exitMulti);
        }
        else
        {
            menu.Items.Add(new Separator());
            var multi = new MenuItem
            {
                Header = Strings.Main_Menu_EnterMultiSelect,
                Tag = "L",
            };
            multi.Click += (_, _) =>
            {
                if (_vm is null) return;
                _vm.ToggleDeviceAppsMultiSelectMode();
                RefreshDeviceAppsSelectionBindings();
            };
            menu.Items.Add(multi);
        }

        NormalizeMenuSeparators(menu);
        MenuShortcutIcons.ApplyFromTags(menu);
        return menu;
    }

    private void RefreshDeviceAppsSelectionBindings()
    {
        // 属性通知由 VM 发出；这里只清掉 DataGrid 的系统选中态，避免蓝底与自绘蓝底叠在一起。
        DeviceAppsGrid.SelectedItem = null;
    }

    private void OnDeviceAppsPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_deviceAppDragCandidate is null || e.LeftButton != MouseButtonState.Pressed || _vm is null) return;
        var pos = e.GetPosition(DeviceAppsGrid);
        if (!_deviceAppDragMoved)
        {
            if (Math.Abs(pos.X - _deviceAppDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pos.Y - _deviceAppDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            if (!_vm.BeginDeviceAppDragSelection(_deviceAppDragCandidate))
            {
                _deviceAppDragCandidate = null;
                DeviceAppsGrid.ReleaseMouseCapture();
                return;
            }
            _deviceAppDragMoved = true;
        }

        var current = FindRowAtPoint(DeviceAppsGrid, pos)?.Item as DeviceAppRow;
        if (current is not null && !ReferenceEquals(current, _lastDeviceAppDragRow))
        {
            _lastDeviceAppDragRow = current;
            _vm.SelectDeviceAppDragRange(_deviceAppDragCandidate, current);
        }
        e.Handled = true;
    }

    private void OnDeviceAppsPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var candidate = _deviceAppDragCandidate;
        var moved = _deviceAppDragMoved;
        _deviceAppDragCandidate = null;
        _lastDeviceAppDragRow = null;
        _deviceAppDragMoved = false;
        if (DeviceAppsGrid.IsMouseCaptured) DeviceAppsGrid.ReleaseMouseCapture();
        if (candidate is null || _vm is null) return;
        if (!moved) _vm.ToggleDeviceAppMultiSelect(candidate);
        DeviceAppsGrid.SelectedItem = null;
        e.Handled = true;
    }

    private void ClearDeviceAppArmed()
    {
        if (_deviceAppArmedTimer is not null)
        {
            _deviceAppArmedTimer.Stop();
            _deviceAppArmedTimer = null;
        }

        if (_deviceAppArmed is not null) _deviceAppArmed.IsArmed = false;
        _deviceAppArmed = null;
    }

    private static T? FindDataContext<T>(object? source) where T : class
    {
        var current = source as DependencyObject;
        while (current is not null and not DataGridRow)
            current = VisualTreeHelper.GetParent(current);
        return (current as DataGridRow)?.Item as T;
    }

    // ── 资料库行交互（2026-11-01 用户定：单击组行展开；同列两次按下 ≤400 ms = 双击入队/取消） ──

    private LibraryRow? _armedRow;
    private DataGridColumn? _armedColumn;
    private long _armedAtMs;
    private DispatcherTimer? _armedTimer;

    private void OnLibraryPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm is null) return;

        var row = FindRowFromSource(e.OriginalSource);
        if (row is null) return;
        if (row.IsAppendedSeparator) { e.Handled = true; return; }

        // 组行：仅「折叠」模式下单击展开 / 收起；「相邻」模式下不可折叠，单选时正常选中
        if (row.IsGroup)
        {
            if (_vm.CanCollapseLibraryGroups)
            {
                ClearArmedRow();
                if (_vm.IsMultiSelectMode)
                {
                    LibraryGrid.SelectedItem = null;
                }
                else
                {
                    LibraryGrid.SelectedItem = row;
                    _vm.SelectedLibraryRow = row;
                }
                _vm.ToggleLibraryGroup(row);
                IdeviceShared.ThemeEffects.SyncHoverAfterLayout(LibraryGrid);
                e.Handled = true;
            }
            else if (_vm.IsMultiSelectMode)
            {
                LibraryGrid.SelectedItem = null;
                e.Handled = true;
            }
            return;
        }

        // 多选模式：单击只切换选中；按下后移动超过阈值则改为拖动范围选择（Explorer 风格）。
        if (_vm.IsMultiSelectMode)
        {
            ClearArmedRow();
            LibraryGrid.SelectedItem = null;
            _dragCandidateRow = row;
            _lastDragRow = null;
            _dragStartPoint = e.GetPosition(LibraryGrid);
            _dragMoved = false;
            LibraryGrid.CaptureMouse();
            e.Handled = true;
            return;
        }

        var column = FindColumnFromSource(e.OriginalSource);

        var now = Environment.TickCount64;
        if (ReferenceEquals(row, _armedRow) && ReferenceEquals(column, _armedColumn) &&
            DoubleClickState.IsSecondClick(_armedAtMs, now))
        {
            ClearArmedRow();
            _ = SafeFireAndForget.Run(() => _vm.ToggleLibraryQueueAsync(row), "资料库双击入队");
            e.Handled = true;
            return;
        }

        ArmRow(row, column, now);
    }

    private void OnLibraryPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCandidateRow is null || e.LeftButton != MouseButtonState.Pressed || _vm is null) return;
        var pos = e.GetPosition(LibraryGrid);
        if (!_dragMoved)
        {
            if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            if (!_vm.BeginDragSelection(_dragCandidateRow))
            {
                _dragCandidateRow = null;
                LibraryGrid.ReleaseMouseCapture();
                return;
            }
            _dragMoved = true;
        }

        var current = FindRowAtPoint(pos)?.Item as LibraryRow;
        if (current is not null && !current.IsGroup && !current.IsAppendedSeparator &&
            !ReferenceEquals(current, _lastDragRow))
        {
            _lastDragRow = current;
            _vm.SelectDragRange(_dragCandidateRow, current);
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
        if (candidate is null || _vm is null) return;
        if (!moved) _vm.ToggleLibraryMultiSelect(candidate);
        LibraryGrid.SelectedItem = null;
        e.Handled = true;
    }

    private void OnLibraryLostMouseCapture(object sender, MouseEventArgs e)
    {
        _dragCandidateRow = null;
        _lastDragRow = null;
        _dragMoved = false;
    }

    private DataGridRow? FindRowAtPoint(System.Windows.Point point)
        => FindRowAtPoint(LibraryGrid, point);

    private DataGridRow? FindRowAtPoint(DataGrid grid, System.Windows.Point point)
    {
        var hit = grid.InputHitTest(point) as DependencyObject;
        return FindAncestor<DataGridRow>(hit);
    }

    private void ArmRow(LibraryRow row, DataGridColumn? column, long now)
    {
        ClearArmedRow();
        _armedRow = row;
        _armedColumn = column;
        _armedAtMs = now;
        row.IsArmed = true;

        _armedTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(DoubleClickState.WindowMs) };
        _armedTimer.Tick += (_, _) => ClearArmedRow();
        _armedTimer.Start();
    }

    private void ClearArmedRow()
    {
        if (_armedTimer is not null)
        {
            _armedTimer.Stop();
            _armedTimer = null;
        }

        if (_armedRow is not null) _armedRow.IsArmed = false;
        _armedRow = null;
        _armedColumn = null;
    }

    /// <summary>取双击位置所在的列（同一行不同列不算双击，审查 N5）。</summary>
    private static DataGridColumn? FindColumnFromSource(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null and not DataGridCell)
            current = VisualTreeHelper.GetParent(current);

        return (current as DataGridCell)?.Column;
    }

    // ── 队列行双击取消（2026-11-01 用户定；复用 DoubleClickState + MainViewModel.CancelJob） ──
    private JobViewModel? _queueArmedJob;
    private long _queueArmedAtMs;

    private void OnQueuePreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm?.SelectedDevice is not { } device) return;

        // 命中 ListBoxItem 的 DataContext（JobViewModel）
        var current = e.OriginalSource as DependencyObject;
        while (current is not null and not ListBoxItem)
            current = VisualTreeHelper.GetParent(current);
        if ((current as ListBoxItem)?.DataContext is not JobViewModel job) return;

        var now = Environment.TickCount64;
        if (ReferenceEquals(job, _queueArmedJob) && DoubleClickState.IsSecondClick(_queueArmedAtMs, now))
        {
            _queueArmedJob = null;
            _vm.HandleQueueItemDoubleClick(device, job);
            e.Handled = true;
            return;
        }

        _queueArmedJob = job;
        _queueArmedAtMs = now;
    }

    private static LibraryRow? FindRowFromSource(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null and not DataGridRow)
            current = VisualTreeHelper.GetParent(current);

        return (current as DataGridRow)?.Item as LibraryRow;
    }

    /// <summary>按当前列顺序 / 宽度/ 显隐抓一份配置（关窗时写库）。</summary>
    internal IReadOnlyList<GridColumnState> CaptureLibraryColumns()
    {
        var entries = new List<GridColumnEntry>(LibraryGrid.Columns.Count);
        foreach (var column in LibraryGrid.Columns)
        {
            if (!_columnKeys.TryGetValue(column, out var key)) continue;
            var width = double.IsNaN(column.ActualWidth) || column.ActualWidth <= 0
                ? column.Width.DisplayValue
                : column.ActualWidth;
            // 顺序按 DisplayIndex 抓：WPF 拖动换序只改 DisplayIndex，不动 Columns 集合（审核 P2-4）
            entries.Add(new GridColumnEntry(key, column.DisplayIndex, Math.Round(width, 1),
                column.Visibility == Visibility.Visible));
        }

        return LibraryColumns.OrderForSave(entries);
    }

    // ── 设置窗口（2026-11-02 用户定；窗口本体在 SettingsWindow）─────────────────

    /// <summary>当前是否隐藏日志栏（设置窗口读）。</summary>
    internal bool SettingsLogHidden => _logHidden;

    /// <summary>当前日志浮层宽度（设置窗口读）。</summary>
    internal double SettingsLogOverlayWidth => _layout.LogOverlayWidth;

    /// <summary>
    /// 设置窗口的布局预览/应用：日志栏显隐 + 浮层宽度（三栏比例只由"恢复默认"按钮动）。
    /// </summary>
    internal void ApplySettingsLayout(bool logHidden, double overlayWidth)
    {
        if (_logHidden != logHidden) ToggleLog();
        _layout = _layout with { LogOverlayWidth = Math.Clamp(overlayWidth, 260, 900) };
    }

    /// <summary>设置窗口「恢复默认三栏比例」。</summary>
    internal void ResetSettingsLayoutColumns()
    {
        _layout = _layout with { Columns = LayoutState.Default.Columns };
        ApplyLayout(_layout);
    }

    internal DataGridColumn? FindLibraryColumnForTests(string key) =>
        _columnKeys.FirstOrDefault(p => string.Equals(p.Value, key, StringComparison.Ordinal)).Key;

    internal void TriggerLibrarySortForTests(DataGridColumn column) =>
        OnLibrarySorting(LibraryGrid, new DataGridSortingEventArgs(column));

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (!_vm.TryBeginOpenSettings()) return;

        try
        {
            var window = new SettingsWindow(_vm, this) { Owner = this };
            window.ShowDialog();
        }
        catch (Exception ex)
        {
            // 设置窗口打不开也不能把程序带崩：写 crash.log 留证据
            Services.CrashReporter.Write("未能打开设置窗口", ex);
            AppDialog.Show(
                this,
                Strings.Format(nameof(Strings.Main_Settings_OpenFailedFormat), ex.Message),
                Strings.Main_Toolbar_Settings,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            _vm.EndOpenSettings();
        }
    }
}

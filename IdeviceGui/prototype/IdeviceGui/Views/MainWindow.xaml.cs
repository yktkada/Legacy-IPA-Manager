using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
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
using IdeviceGui.Views.Backups;
using IdeviceGui.Views.DeviceFiles;
using IdeviceShared;
using GridColumnEntry = IdeviceGui.ViewModels.Library.GridColumnEntry;
using GridColumnState = IdeviceGui.ViewModels.Library.GridColumnState;
using Microsoft.Win32;

namespace IdeviceGui.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly CancellationTokenSource _windowCts = new();
    private readonly TaskCompletionSource _firstRenderTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private volatile bool _closing;
    private bool _allowClose;
    private int _pendingExitCode;
    private bool _skipSaveOnClose;
    private bool _addingRoot;
    private string? _baseTitle;
    private System.Windows.Interop.HwndSource? _hwndSource;
    private readonly Dictionary<string, double> _libraryScrollOffsetsByUdid = new(StringComparer.Ordinal);
    private string? _lastLibraryScrollUdid;
    private readonly DispatcherTimer _viewportIconTimer;
    private readonly DispatcherTimer _libraryPreviewTimer;
    private readonly DeferredScrollPreviewController _libraryScrollPreview = new();
    private readonly ScrollIconThrottleState _libraryIconThrottle = new();
    private readonly ScrollBarPreviewPopup _libraryScrollPopup = new();
    private readonly DispatcherTimer _deviceAppsPreviewTimer;
    private readonly DeferredScrollPreviewController _deviceAppsScrollPreview = new();
    private readonly ScrollBarPreviewPopup _deviceAppsScrollPopup = new();
    private ScrollViewer? _libraryScrollViewer;
    private ScrollViewer? _deviceAppsScrollViewer;
    private ScrollBar? _libraryVerticalScrollBar;
    private Thumb? _libraryVerticalThumb;
    private readonly HorizontalThumbDeferredScrollGuard _libraryHorizontalScrollGuard = new();
    private ScrollBar? _deviceAppsVerticalScrollBar;
    private Thumb? _deviceAppsVerticalThumb;
    private readonly HorizontalThumbDeferredScrollGuard _deviceAppsHorizontalScrollGuard = new();
    private bool _isDraggingLibraryScroll;
    private bool _contextMenuOpenedOnce;
    private long _lastShshLaunchTickMs;
    private long _lastSearchInputTs;
    private long _lastSortClickTs;
    private int _controlWarmupScheduled;
    private ControlWarmupSession? _controlWarmupSession;

    // 三栏布局（M4-b1）：比例 + 日志栏是否隐藏 + 浮层宽度（浮层本身在 M4-b3 落地）
    private LayoutState _layout = LayoutState.Default;
    private bool _logHidden;

    /// <summary>列对象 → 稳定 key（抓配置时用；顺序按 <see cref="DataGridColumn.DisplayIndex"/>）。</summary>
    private readonly Dictionary<DataGridColumn, string> _columnKeys = new();

    // P1-02 懒创建：DeviceAppsGrid、DeviceFilesView 与 BackupsView 在首次切换到对应模式时才实例化（启动期不解析 XAML/模板）。
    private DataGrid? _deviceAppsGrid;
    private DeviceFilesView? _deviceFilesView;
    private AppBackupView? _backupsView;

    internal DataGrid? DeviceAppsGrid => _deviceAppsGrid;
    internal DeviceFilesView? DeviceFilesView => _deviceFilesView;
    internal AppBackupView? BackupsView => _backupsView;

    // 多选模式：右键菜单切到专用菜单；关闭时恢复原来的单一模式菜单。
    // P3-03：单个资料库右键菜单改为首次使用时懒构造（EnsureSingleLibraryContextMenu），启动期不再解析 19 个 MenuItem。
    private ContextMenu? _singleLibraryContextMenu;
    private MenuItem? _singleForceInstallMenu;
    private MenuItem? _singleInstallToMenu;
    private MenuItem? _singleInstallOptionsMenu;
    private MenuItem? _singleCopyFileNameMenu;
    private MenuItem? _singleCopyFilePathMenu;
    private MenuItem? _singleOpenFilePathMenu;
    private MenuItem? _singleJoinGroupMenu;
    private MenuItem? _singleNewGroupMenu;
    private MenuItem? _singleManageGroupsMenu;
    private MenuItem? _singleRemoveGroupMenu;
    private MenuItem? _singleAddAccountToMyVaultMenu;
    private ContextMenu? _multiLibraryContextMenu;
    private MenuItem? _modeContainsMenuItem;
    private MenuItem? _modePrefixMenuItem;
    private MenuItem? _modeExactMenuItem;

    /// <summary>
    /// CLI / AFC helper 由 <see cref="App.OnStartup"/> 先构造好再传进来：
    /// 启动失败的处理必须在"建窗口之前"完成，不能靠构造函数 throw + 全局异常兜底
    /// （否则会留下无窗口的 Dispatcher 进程并占住单实例 Mutex，见复核 D0）。
    /// </summary>
    internal MainWindow(
        ICliRunner cli,
        IAfcHelper afc,
        string? scanRootOverride = null,
        string? pipeNameOverride = null,
        Task<StartupDatabasePrewarmResult>? dbPrewarmTask = null)
    {
        var measure = PerfProbeLog.IsEnabled;
        var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
        AppTheme.EnsureForWindow(this);
        var t1 = measure ? Stopwatch.GetTimestamp() : 0L;
        InitializeComponent();
        var t2 = measure ? Stopwatch.GetTimestamp() : 0L;

        _vm = new MainViewModel(
            cli,
            afc,
            scanRootOverride,
            new DispatcherUiTimer(),
            pipeNameOverride: pipeNameOverride,
            dbPrewarmTask: dbPrewarmTask);
        var t3 = measure ? Stopwatch.GetTimestamp() : 0L;
        _vm.VisibleLibraryWindowProvider = GetVisibleLibraryRowWindow;
        DataContext = _vm;
        DeviceTabs.TabReordered += (_, args) => _vm.HandleDeviceTabReordered(args.Item, args.OldIndex, args.NewIndex);
        DeviceTabs.TabContextMenuFactory = BuildDeviceTabContextMenu;
        var t4 = measure ? Stopwatch.GetTimestamp() : 0L;
        // 分组集合重建（扫描/管理）后 ComboBox 可能被清空到 null；按 Name 直接恢复 SelectedItem（避免 SelectedValue 同值不触发重选）。
        SyncGroupFilterSelection();
        _vm.GroupComboOptions.CollectionChanged += (_, _) =>
            Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.DataBind, new Action(SyncGroupFilterSelection));

        // 行高可能被设置窗口"预览"改动（不经 SetLibraryRowHeight），这里统一跟一下图标列宽
        _vm.SelectedDeviceChanging += SaveLibraryScrollOffsetForDevice;
        _vm.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.LibraryRowHeight)) ApplyIconColumnWidth();
            else if (e.PropertyName == nameof(MainViewModel.SelectedDevice))
            {
                RestoreLibraryScrollOffsetForSelectedDevice();
                if (_vm.IsDeviceAppsMode && !_vm.Backups.IsActive)
                    ApplyLeftMode();
            }
            else if (e.PropertyName == nameof(MainViewModel.IsDeviceFilesSubMode)) ApplyLeftMode();
            else if (e.PropertyName == nameof(MainViewModel.IsMultiSelectMode)) MultiSelectButton.Tag = _vm.IsMultiSelectMode ? "Active" : null;
            else if (e.PropertyName == nameof(MainViewModel.IsDeviceAppsMultiSelectMode)) DeviceAppsMultiSelectButton.Tag = _vm.IsDeviceAppsMultiSelectMode ? "Active" : null;
            else if (e.PropertyName == nameof(MainViewModel.HighPerformanceScrolling) ||
                 e.PropertyName == nameof(MainViewModel.ScrollPreviewThresholdRows) ||
                 e.PropertyName == nameof(MainViewModel.ScrollPreviewIntervalMs))
            ApplyHighPerformanceScrollingPolicy();
            else if (e.PropertyName == nameof(MainViewModel.ShowHorizontalScrollBar)) ApplyHorizontalScrollBarVisibility();
            else if (e.PropertyName is nameof(MainViewModel.CompatFilterMode) or nameof(MainViewModel.LibraryBundleDisplayMode) or nameof(MainViewModel.AdvancedFilterEnabled)) UpdateFilterButtonIndicator();
        };

        _vm.LogLinesFlushed += OnLogFlushed;
        _vm.StatusHistory.CollectionChanged += OnStatusHistoryChanged;
        _vm.JumpBucketsChanged += RefreshJumpBar;
        _vm.LibraryRebuildCompleted += OnLibraryRebuildCompletedForJump;
        _vm.ViewportIconsNeeded += OnViewportIconsNeeded;
        _vm.FirstStageRowsBound += OnFirstStageRowsBound;
        if (measure)
        {
            _vm.LibraryRebuildCompleted += OnLibraryRebuildCompletedPerf;
            _vm.ViewportIconApplied += OnViewportIconAppliedPerf;
        }
        _viewportIconTimer = new DispatcherTimer(DispatcherPriority.Loaded, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ScrollIconThrottleState.NormalDebounceMs),
        };
        _viewportIconTimer.Tick += OnViewportIconTimerTick;
        _libraryPreviewTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(DeferredScrollPreviewController.DefaultPreviewIntervalMs),
        };
        _libraryPreviewTimer.Tick += OnLibraryPreviewTimerTick;
        _deviceAppsPreviewTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(DeferredScrollPreviewController.DefaultPreviewIntervalMs),
        };
        _deviceAppsPreviewTimer.Tick += OnDeviceAppsPreviewTimerTick;
        LibraryGrid.Loaded += (_, _) =>
        {
            AttachLibraryScrollHook();
            ApplyHighPerformanceScrollingPolicy();
            ApplyHorizontalScrollBarVisibility();
        };
        LibraryGrid.LoadingRow += OnLibraryLoadingRow;
        LibraryGrid.IsEnabledChanged += OnLibraryGridIsEnabledChanged;
        Deactivated += OnWindowDeactivatedCancelScrollPreview;
        LibraryGrid.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnLibraryThumbDragStarted), handledEventsToo: true);
        LibraryGrid.AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler(OnLibraryScrollThumbDragDelta), handledEventsToo: true);
        LibraryGrid.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnLibraryThumbDragCompleted), handledEventsToo: true);
        if (measure)
        {
            LibraryGrid.AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler(OnLibraryThumbDragDeltaPerf), handledEventsToo: true);
            SizeChanged += OnWindowSizeChangedPerf;
            AppTheme.ThemeChanged += OnThemeChangedPerf;
        }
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
                {
                    var measureC11 = PerfProbeLog.IsEnabled;
                    var tC11 = measureC11 ? Stopwatch.GetTimestamp() : 0L;
                    if (measureC11) Volatile.Write(ref _lastSearchInputTs, tC11);
                    _vm.LibrarySearchText = SearchBox.Text;
                    if (measureC11)
                    {
                        PerfProbeLog.WritePhase(
                            "C11-SearchInput",
                            $"ime=1 len={SearchBox.Text.Length} rows={_vm.LibraryRows.Count} elapsed_us={PerfProbeLog.ElapsedUs(tC11, Stopwatch.GetTimestamp())}");
                    }
                }
            }),
            handledEventsToo: true);
        SearchBox.LostKeyboardFocus += (_, _) => _isSearchImeComposing = false;
        JumpBar.BucketClicked += OnJumpBarBucketClicked;
        RefreshJumpBar();
        UpdateFilterButtonIndicator();
        Closing += OnClosing;
        PreviewKeyDown += OnPreviewKeyDown;
        PreviewKeyUp += OnPreviewKeyUp;
        Deactivated += (_, _) =>
        {
            _altStandaloneTap = false;
            HideAltKeyTips();
        };
        SizeChanged += (_, _) =>
        {
            if (_altKeyTipsVisible) PositionAltKeyTips();
        };
        ContentRendered += (_, _) =>
        {
            _firstRenderTcs.TrySetResult();
        };
        Closed += (_, _) =>
        {
            _firstRenderTcs.TrySetResult();
            try { _windowCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort */ }
            _windowCts.Dispose();
        };
        Loaded += (_, _) => SafeFireAndForget.RunHandler(async () =>
        {
            UpdateMinSize();
            // 开库后立刻套用布局与列配置（不跳变），再等待 ContentRendered 首帧完成后立刻启动数据加载与设备刷新。
            await _vm.InitializeAsync((layout, columns) =>
            {
                ApplyLayout(layout);
                ApplyLibraryColumns(columns);
            }, waitForFirstRender: _firstRenderTcs.Task);
            // 空库或未触发阶段 1 时兜底预热；非空库已由 FirstStageRowsBound 在首屏 200 行上屏后再安排预热。
            ScheduleControlWarmupOnce();
            if (!string.IsNullOrWhiteSpace(_vm.DatabaseError) &&
                ReferenceEquals(Application.Current?.MainWindow, this))
            {
                RequestFatalExit(exitCode: 1, skipSaveOnClose: true);
                AppDialog.Show(
                    this,
                    Strings.Format(nameof(Strings.Main_Status_DbUnavailableFormat), _vm.DatabaseError, AppPaths.DataDirectory) +
                    Environment.NewLine + Environment.NewLine + Strings.App_Error_Exiting,
                    Strings.App_Error_CannotStartTitle,
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
                Application.Current?.Shutdown(_pendingExitCode);
                return;
            }
            _ = RunStartupUpdateCheckAsync();
        }, "初始化主窗口");

        if (measure)
        {
            var t5 = Stopwatch.GetTimestamp();
            PerfProbeLog.WritePhase(
                "B1-WindowCtor",
                $"ensureTheme_us={PerfProbeLog.ElapsedUs(t0, t1)} initComp_us={PerfProbeLog.ElapsedUs(t1, t2)} " +
                $"vmCtor_us={PerfProbeLog.ElapsedUs(t2, t3)} dataContext_us={PerfProbeLog.ElapsedUs(t3, t4)} " +
                $"wire_us={PerfProbeLog.ElapsedUs(t4, t5)}");
        }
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

    private void EnsureStatusHistoryPopupContentLoaded()
    {
        if (StatusHistoryPopupHost.ContentTemplate is not null) return;
        if (TryFindResource("StatusHistoryPopupContentTemplate") is DataTemplate template)
            StatusHistoryPopupHost.ContentTemplate = template;
    }

    private void OnStatusHistoryPopupOpened(object? sender, EventArgs e)
    {
        EnsureStatusHistoryPopupContentLoaded();
        ScrollStatusHistoryToBottom();
    }

    private void OnClearStatusHistoryClick(object sender, RoutedEventArgs e)
    {
        _vm?.ClearStatusHistory();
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
            FindDescendant<ScrollViewer>(StatusHistoryPopupHost)?.ScrollToEnd();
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

    private bool _altKeyTipsVisible;
    private bool _altStandaloneTap;
    private readonly List<(string KeyText, FrameworkElement Target, FrameworkElement EnableSource, Border Badge)> _altKeyTipCache = new();

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
        {
            HideAltKeyTips();
            ToggleLog();
            e.Handled = true;
            return;
        }
        if (_vm is not null && !_vm.Backups.IsActive)
        {
            var handledSelection = _vm.IsDeviceAppsMode
                ? MultiSelectInputHelper.TryHandleSelectionShortcut(
                    key,
                    Keyboard.Modifiers,
                    Keyboard.FocusedElement,
                    _vm.IsDeviceAppsMultiSelectMode,
                    selectAll: _vm.DeviceApps.Count > 0
                        ? () =>
                        {
                            HideAltKeyTips();
                            _vm.SelectAllDeviceApps();
                            RefreshDeviceAppsSelectionBindings();
                        }
                        : null,
                    exitMultiSelect: () =>
                    {
                        HideAltKeyTips();
                        _vm.ExitDeviceAppsMultiSelect();
                        RefreshDeviceAppsSelectionBindings();
                    })
                : MultiSelectInputHelper.TryHandleSelectionShortcut(
                    key,
                    Keyboard.Modifiers,
                    Keyboard.FocusedElement,
                    _vm.IsMultiSelectMode,
                    selectAll: _vm.IsLibraryGridInteractive && _vm.LibraryRows.Count > 0
                        ? () =>
                        {
                            HideAltKeyTips();
                            _vm.SelectAllVisibleLibraryRows();
                            ApplyMultiSelectMode();
                        }
                        : null,
                    exitMultiSelect: () =>
                    {
                        HideAltKeyTips();
                        if (_vm.IsMultiSelectMode)
                        {
                            _vm.ToggleMultiSelectMode();
                            ApplyMultiSelectMode();
                        }
                    });
            if (handledSelection)
            {
                e.Handled = true;
                return;
            }
        }
        if (IdeviceShared.FilterShortcutHelper.TryHandle(
            e,
            focusSearch: LibrarySearchBorder.Visibility == Visibility.Visible && SearchBox.IsEnabled
                ? () => { HideAltKeyTips(); SearchBox.Focus(); SearchBox.SelectAll(); }
                : null,
            openAdvancedFilter: AdvancedFilterButton.Visibility == Visibility.Visible && AdvancedFilterButton.IsEnabled
                ? () => { HideAltKeyTips(); OpenAdvancedFilterDialog(); }
                : null,
            toggleAdvancedFilter: null,
            clearFilters: _vm is not null && AdvancedFilterButton.Visibility == Visibility.Visible && AdvancedFilterButton.IsEnabled
                ? () =>
                {
                    HideAltKeyTips();
                    var next = _vm.CaptureAdvancedFilter();
                    if (next.HasActiveQuickFilters())
                    {
                        next.ClearQuickFilters();
                        _vm.ApplyAdvancedFilter(next);
                    }
                }
                : null))
        {
            return;
        }

        var sysKey = e.SystemKey == Key.ImeProcessed ? e.ImeProcessedKey : e.SystemKey;
        if (ProcessPreviewKeyDownForAlt(e.Key, sysKey, Keyboard.Modifiers, e.IsRepeat))
        {
            e.Handled = true;
            return;
        }

        if (ShouldInterceptGlobalActionShortcut(Keyboard.Modifiers, Keyboard.FocusedElement) &&
            HandleGlobalActionShortcut(key))
        {
            e.Handled = true;
        }
    }

    internal static bool IsTextInputFocused(IInputElement? focusedElement)
        => MultiSelectInputHelper.IsTextInputFocused(focusedElement);

    internal static bool ShouldInterceptGlobalActionShortcut(ModifierKeys modifiers, IInputElement? focusedElement)
        => modifiers == (ModifierKeys.Control | ModifierKeys.Alt) && !IsTextInputFocused(focusedElement);

    internal bool ProcessPreviewKeyDownForAlt(Key rawKey, Key effectiveSystemKey, ModifierKeys modifiers, bool isRepeat)
    {
        if (rawKey == Key.System && modifiers == ModifierKeys.Alt)
        {
            if (effectiveSystemKey is Key.LeftAlt or Key.RightAlt)
            {
                if (!isRepeat)
                {
                    _altStandaloneTap = true;
                    ShowAltKeyTips();
                }
                return false;
            }
            _altStandaloneTap = false;
            HideAltKeyTips();
            return HandleTopBarAltShortcut(effectiveSystemKey);
        }
        _altStandaloneTap = false;
        if (_altKeyTipsVisible && modifiers != ModifierKeys.Alt)
        {
            HideAltKeyTips();
        }
        return false;
    }

    private void OnPreviewKeyUp(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftAlt or Key.RightAlt && _altStandaloneTap)
        {
            // 独立按下并松开 Alt：吞掉释放事件，阻止 Windows 进入空系统菜单模式（下次按 Alt 延迟的根因）
            _altStandaloneTap = false;
            HideAltKeyTips();
            e.Handled = true;
            return;
        }
        if (_altKeyTipsVisible && (key is Key.LeftAlt or Key.RightAlt || (Keyboard.Modifiers & ModifierKeys.Alt) == 0))
        {
            HideAltKeyTips();
        }
    }

    private IReadOnlyList<(string KeyText, FrameworkElement Target, FrameworkElement EnableSource)> GetAltKeyTipTargets() =>
    [
        ("A", AddRootButton, AddRootButton),
        ("R", IncrementalScanButton, IncrementalScanButton),
        ("I", OpenIndexButton, OpenIndexButton),
        ("C", OpenCyDownloadButton, OpenCyDownloadButton),
        ("H", OpenShshCheckerButton, OpenShshCheckerButton),
        ("W", OpenIdeviceWebButton, OpenIdeviceWebButton),
        ("S", SettingsButton, SettingsButton),
        ("M", MoreDeviceButton, MoreDeviceButton),
        ("D", DeviceTabs.RefreshButton, DeviceTabs.RefreshButton),
        ("1", LibraryModeButton, LibraryModeButton),
        ("2", DeviceAppsModeButton, DeviceAppsModeButton),
        ("3", BackupsModeButton, BackupsModeButton),
        ("G", GroupFilterCombo, GroupFilterCombo),
        ("F", AdvancedFilterButton, AdvancedFilterButton),
        ("E", LibrarySearchBorder, SearchBox),
    ];

    private static bool IsControlAccessibleForKeyTip(FrameworkElement target, FrameworkElement enableSource)
    {
        if (!enableSource.IsEnabled || target.ActualWidth <= 0 || target.ActualHeight <= 0)
            return false;
        if (target.IsVisible) return true;
        for (DependencyObject? cur = target; cur is not null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is UIElement ui && ui.Visibility != Visibility.Visible)
                return false;
        }
        return true;
    }

    private void ShowAltKeyTips()
    {
        if (_altKeyTipCache.Count == 0)
        {
            foreach (var (keyText, target, enableSource) in GetAltKeyTipTargets())
            {
                var badge = new Border
                {
                    CornerRadius = new CornerRadius(4),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(4, 0, 4, 0),
                    MinWidth = 16,
                    Height = 16,
                    IsHitTestVisible = false,
                    Child = new TextBlock
                    {
                        Text = keyText,
                        FontSize = 10,
                        FontWeight = FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        TextAlignment = TextAlignment.Center,
                    },
                };
                badge.SetResourceReference(Border.BackgroundProperty, "Theme_SurfaceCardBrush");
                badge.SetResourceReference(Border.BorderBrushProperty, "Theme_CardBorderBrush");
                ((TextBlock)badge.Child).SetResourceReference(TextBlock.ForegroundProperty, "Theme_TextPrimaryBrush");
                badge.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));

                AltKeyTipLayer.Children.Add(badge);
                _altKeyTipCache.Add((keyText, target, enableSource, badge));
            }
        }

        var anyAccessible = false;
        foreach (var (_, target, enableSource, _) in _altKeyTipCache)
        {
            if (IsControlAccessibleForKeyTip(target, enableSource))
            {
                anyAccessible = true;
                break;
            }
        }
        if (!anyAccessible)
        {
            HideAltKeyTips();
            return;
        }

        _altKeyTipsVisible = true;
        AltKeyTipLayer.Visibility = Visibility.Visible;
        PositionAltKeyTips();
    }

    private void PositionAltKeyTips()
    {
        if (!_altKeyTipsVisible || RootLayoutGrid.ActualWidth <= 0 || RootLayoutGrid.ActualHeight <= 0)
            return;

        foreach (var (_, target, enableSource, badge) in _altKeyTipCache)
        {
            if (!IsControlAccessibleForKeyTip(target, enableSource))
            {
                badge.Visibility = Visibility.Collapsed;
                continue;
            }
            badge.Visibility = Visibility.Visible;
            try
            {
                var topLeft = target.TranslatePoint(new System.Windows.Point(0, 0), RootLayoutGrid);
                var w = badge.DesiredSize.Width;
                var h = badge.DesiredSize.Height;
                var x = topLeft.X + (target.ActualWidth - w) * 0.5;
                var y = topLeft.Y - h + 5;
                if (x < 2) x = 2;
                if (y < 2) y = 2;
                Canvas.SetLeft(badge, Math.Round(x));
                Canvas.SetTop(badge, Math.Round(y));
            }
            catch (InvalidOperationException)
            {
                badge.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void HideAltKeyTips()
    {
        if (!_altKeyTipsVisible && AltKeyTipLayer.Visibility == Visibility.Collapsed)
            return;
        _altKeyTipsVisible = false;
        AltKeyTipLayer.Visibility = Visibility.Collapsed;
    }

    private bool HandleTopBarAltShortcut(Key key)
    {
        if (_vm is null) return false;
        switch (key)
        {
            case Key.A:
                if (AddRootButton.Visibility == Visibility.Visible && AddRootButton.IsEnabled)
                {
                    OnAddRootClick(AddRootButton, new RoutedEventArgs());
                    return true;
                }
                return false;
            case Key.R:
                if (IncrementalScanButton.Visibility == Visibility.Visible && IncrementalScanButton.IsEnabled &&
                    _vm.RescanCommand.CanExecute(null))
                {
                    _vm.RescanCommand.Execute(null);
                    return true;
                }
                return false;
            case Key.I:
                if (OpenIndexButton.Visibility == Visibility.Visible && OpenIndexButton.IsEnabled)
                {
                    OnOpenIndexClick(OpenIndexButton, new RoutedEventArgs());
                    return true;
                }
                return false;
            case Key.C:
                if (OpenCyDownloadButton.Visibility == Visibility.Visible && OpenCyDownloadButton.IsEnabled)
                {
                    OnOpenCyDownloadClick(OpenCyDownloadButton, new RoutedEventArgs());
                    return true;
                }
                return false;
            case Key.H:
                if (OpenShshCheckerButton.Visibility == Visibility.Visible && OpenShshCheckerButton.IsEnabled)
                {
                    OnOpenShshCheckerClick(OpenShshCheckerButton, new RoutedEventArgs());
                    return true;
                }
                return false;
            case Key.W:
                if (OpenIdeviceWebButton.Visibility == Visibility.Visible && OpenIdeviceWebButton.IsEnabled)
                {
                    OnOpenIdeviceWebClick(OpenIdeviceWebButton, new RoutedEventArgs());
                    return true;
                }
                return false;
            case Key.S:
                if (SettingsButton.Visibility == Visibility.Visible && SettingsButton.IsEnabled)
                {
                    OnOpenSettingsClick(SettingsButton, new RoutedEventArgs());
                    return true;
                }
                return false;
            case Key.M:
                if (MoreDeviceButton.Visibility == Visibility.Visible && MoreDeviceButton.IsEnabled)
                {
                    OnMoreDeviceInfoClick(MoreDeviceButton, new RoutedEventArgs());
                    return true;
                }
                return false;
            case Key.D:
                if (DeviceTabs.RefreshButton.Visibility == Visibility.Visible && DeviceTabs.RefreshButton.IsEnabled &&
                    _vm.RefreshDevicesCommand.CanExecute(null))
                {
                    _vm.RefreshDevicesCommand.Execute(null);
                    return true;
                }
                return false;
            case Key.D1:
            case Key.NumPad1:
                if (LibraryModeButton.Visibility == Visibility.Visible && LibraryModeButton.IsEnabled)
                {
                    OnLibraryModeClick(LibraryModeButton, new RoutedEventArgs());
                    return true;
                }
                return false;
            case Key.D2:
            case Key.NumPad2:
                if (DeviceAppsModeButton.Visibility == Visibility.Visible && DeviceAppsModeButton.IsEnabled)
                {
                    OnDeviceAppsModeClick(DeviceAppsModeButton, new RoutedEventArgs());
                    return true;
                }
                return false;
            case Key.D3:
            case Key.NumPad3:
                if (BackupsModeButton.Visibility == Visibility.Visible && BackupsModeButton.IsEnabled)
                {
                    OnBackupsModeClick(BackupsModeButton, new RoutedEventArgs());
                    return true;
                }
                return false;
            case Key.G:
                if (GroupFilterCombo.Visibility == Visibility.Visible && GroupFilterCombo.IsEnabled)
                {
                    GroupFilterCombo.Focus();
                    GroupFilterCombo.IsDropDownOpen = true;
                    return true;
                }
                return false;
            case Key.F:
                if (AdvancedFilterButton.Visibility == Visibility.Visible && AdvancedFilterButton.IsEnabled)
                {
                    OnAdvancedFilterClick(AdvancedFilterButton, new RoutedEventArgs());
                    return true;
                }
                return false;
            case Key.E:
                if (LibrarySearchBorder.Visibility == Visibility.Visible && SearchBox.IsEnabled)
                {
                    SearchBox.Focus();
                    SearchBox.SelectAll();
                    return true;
                }
                return false;
            default:
                return false;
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
        switch (key)
        {
            case Key.L:
                _vm.ToggleDeviceAppsMultiSelectMode();
                RefreshDeviceAppsSelectionBindings();
                return true;
            default:
                return false;
        }
    }

    private bool HandleLibraryShortcut(Key key)
    {
        if (_vm is null || !_vm.IsLibraryGridInteractive) return false;
        var selected = _vm.SelectedLibraryRow ?? LibraryGrid.SelectedItem as LibraryRow;

        if (_vm.IsMultiSelectMode)
        {
            switch (key)
            {
                case Key.K:
                    OpenInstallToWindow();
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
            }
        }

        switch (key)
        {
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
            case Key.H:
                _vm.ToggleMissingFiles();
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
        => IdeviceShared.ContextMenuShortcutHelper.OnContextMenuPreviewKeyDown(sender, e);

    private void OnViewportIconsNeeded()
    {
        if (_closing) return;
        // 非滚动直达场景（Loaded/同步刷新完成）用 Background 优先级直接排首屏，省掉 50 ms 滚动防抖等待（A-4）
        _viewportIconTimer.Stop();
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(LoadVisibleWindowIconsNow));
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
            // 必须在任何提前退出之前同步主题代数，避免回收行沿用旧主题色。
            row.SyncThemeGenerationIfNeeded();
            // TryAssignCachedIcon 为纯内存 O(1) 命中（零磁盘 IO/解码），拖动期间始终保留已缓存图标。
            _vm?.TryAssignCachedIcon(row);
        }
    }

    private (int First, int Visible) ComputeLibraryViewportWindow(int fallbackVisible)
    {
        var sv = _libraryScrollViewer ??= FindDescendant<ScrollViewer>(LibraryGrid);
        if (sv is null || sv.ViewportHeight <= 0)
            return (0, fallbackVisible);

        if (VirtualizingPanel.GetScrollUnit(LibraryGrid) == ScrollUnit.Item && sv.CanContentScroll)
        {
            return (
                Math.Max(0, (int)Math.Floor(sv.VerticalOffset)),
                Math.Max(20, (int)Math.Ceiling(sv.ViewportHeight)));
        }

        var rowH = Math.Max(16.0, _vm?.LibraryRowHeight ?? 32.0);
        return (
            Math.Max(0, (int)Math.Floor(sv.VerticalOffset / rowH)),
            Math.Max(20, (int)Math.Ceiling(sv.ViewportHeight / rowH)));
    }

    private (int Start, int End) GetVisibleLibraryRowWindow()
    {
        var count = _vm?.LibraryRows.Count ?? 0;
        if (count == 0) return (0, -1);

        var (first, visible) = ComputeLibraryViewportWindow(fallbackVisible: 56);
        return (first, Math.Min(count - 1, first + visible));
    }

    private void OnLibraryThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        var sb = FindAncestor<ScrollBar>(e.OriginalSource as DependencyObject);
        if (sb is null) return;
        if (_libraryHorizontalScrollGuard.TryBeginDrag(LibraryGrid, sb, e.OriginalSource))
            return;
        _isDraggingLibraryScroll = true;
        var highPerf = _vm?.HighPerformanceScrolling ?? true;
        _libraryIconThrottle.ResetPolicies(_vm?.IconLoadWhileDragging ?? true, highPerf);
        var iconAction = _libraryIconThrottle.OnThumbDragStarted();
        ApplyLibraryIconTimerAction(iconAction);

        if (highPerf && sb.Orientation == Orientation.Vertical && e.OriginalSource is Thumb thumb)
        {
            _libraryVerticalScrollBar = sb;
            _libraryVerticalThumb = thumb;
            var sv = _libraryScrollViewer ??= FindDescendant<ScrollViewer>(LibraryGrid);
            var isItem = VirtualizingPanel.GetScrollUnit(LibraryGrid) == ScrollUnit.Item && (sv?.CanContentScroll ?? false);
            var rowH = _vm?.LibraryRowHeight ?? 32.0;
            var count = _vm?.LibraryRows.Count ?? 0;
            var currentOffset = sv?.VerticalOffset ?? 0.0;
            var currentRow = DeferredScrollPreviewController.EstimateDisplayRowIndex(currentOffset, count, isItem, rowH);
            _libraryScrollPreview.SpeedThresholdRowsPer100Ms = _vm?.ScrollPreviewThresholdRows ?? DeferredScrollPreviewController.DefaultSpeedThresholdRowsPer100Ms;
            _libraryScrollPreview.BeginDrag(currentOffset, currentRow, Environment.TickCount64);
            _libraryScrollPopup.LockWidthForTotalCount(sb, count);
            UpdateLibraryScrollPreviewPopup(sb, thumb, currentRow);
        }
    }

    private void OnLibraryScrollThumbDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_closing) return;
        // 横向拖动已在 DragStarted 时关闭延迟滚动，交由 WPF 原生 ScrollViewer 处理；
        // 严禁在此用 hsb.Value 回写 ScrollToHorizontalOffset（DragDelta 冒泡期内 hsb.Value 仍为旧值，会反冲锁死在起点）。
        if (_libraryHorizontalScrollGuard.IsDragging(e.OriginalSource))
            return;
        if (!_libraryScrollPreview.IsDragging) return;
        if (_libraryVerticalScrollBar is not { } sb || _libraryVerticalThumb is not { } thumb) return;
        if (!ReferenceEquals(e.OriginalSource, thumb)) return;

        var sv = _libraryScrollViewer ??= FindDescendant<ScrollViewer>(LibraryGrid);
        var isItem = VirtualizingPanel.GetScrollUnit(LibraryGrid) == ScrollUnit.Item && (sv?.CanContentScroll ?? false);
        var rowH = _vm?.LibraryRowHeight ?? 32.0;
        var count = _vm?.LibraryRows.Count ?? 0;
        var exactOffset = sv is not null ? Math.Clamp(sb.Value, 0.0, sv.ScrollableHeight) : Math.Max(0.0, sb.Value);
        var displayRow = DeferredScrollPreviewController.EstimateDisplayRowIndex(exactOffset, count, isItem, rowH);
        UpdateLibraryScrollPreviewPopup(sb, thumb, displayRow);

        var shouldStartTimer = _libraryScrollPreview.UpdateTarget(exactOffset, displayRow, Environment.TickCount64, out var applyImmediately);
        if (applyImmediately)
        {
            ApplyLibraryPreviewOffset(exactOffset);
        }
        else if (shouldStartTimer && !_libraryPreviewTimer.IsEnabled)
        {
            _libraryPreviewTimer.Start();
        }
    }

    private void OnLibraryPreviewTimerTick(object? sender, EventArgs e)
    {
        if (_closing || !_libraryScrollPreview.IsDragging)
        {
            _libraryPreviewTimer.Stop();
            return;
        }

        if (_libraryVerticalScrollBar is { } sb && _libraryVerticalThumb is { } thumb)
        {
            var sv = _libraryScrollViewer ??= FindDescendant<ScrollViewer>(LibraryGrid);
            var isItem = VirtualizingPanel.GetScrollUnit(LibraryGrid) == ScrollUnit.Item && (sv?.CanContentScroll ?? false);
            var rowH = _vm?.LibraryRowHeight ?? 32.0;
            var count = _vm?.LibraryRows.Count ?? 0;
            var latestOffset = sv is not null ? Math.Clamp(sb.Value, 0.0, sv.ScrollableHeight) : Math.Max(0.0, sb.Value);
            var displayRow = DeferredScrollPreviewController.EstimateDisplayRowIndex(latestOffset, count, isItem, rowH);
            _libraryScrollPreview.SetFinalOffset(latestOffset);
            UpdateLibraryScrollPreviewPopup(sb, thumb, displayRow);
        }

        if (_libraryScrollPreview.TryTakePreviewOffset(out var targetOffset))
        {
            ApplyLibraryPreviewOffset(targetOffset);
        }
        else
        {
            _libraryPreviewTimer.Stop();
        }
    }

    private void OnLibraryThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (FindAncestor<ScrollBar>(e.OriginalSource as DependencyObject) is null) return;
        if (_libraryHorizontalScrollGuard.IsDragging(e.OriginalSource))
        {
            _libraryHorizontalScrollGuard.Restore(LibraryGrid, _vm?.HighPerformanceScrolling ?? true);
            return;
        }
        _isDraggingLibraryScroll = false;
        _libraryPreviewTimer.Stop();
        _libraryScrollPopup.Hide();
        if (_libraryVerticalScrollBar is { } sb && _libraryScrollPreview.IsDragging)
        {
            var sv = _libraryScrollViewer ??= FindDescendant<ScrollViewer>(LibraryGrid);
            var latestOffset = sv is not null ? Math.Clamp(sb.Value, 0.0, sv.ScrollableHeight) : Math.Max(0.0, sb.Value);
            _libraryScrollPreview.SetFinalOffset(latestOffset);
        }
        var needsFinalScroll = _libraryScrollPreview.EndDrag(out var finalOffset);
        _libraryVerticalScrollBar = null;
        _libraryVerticalThumb = null;
        if (needsFinalScroll && (_vm?.HighPerformanceScrolling ?? true))
            ApplyLibraryPreviewOffset(finalOffset);

        ApplyLibraryIconTimerAction(_libraryIconThrottle.OnThumbDragCompleted());
    }

    private void ApplyLibraryPreviewOffset(double exactOffset)
    {
        var sv = _libraryScrollViewer ??= FindDescendant<ScrollViewer>(LibraryGrid);
        if (sv is null) return;
        sv.ScrollToVerticalOffset(Math.Clamp(exactOffset, 0.0, sv.ScrollableHeight));
    }

    private void UpdateLibraryScrollPreviewPopup(ScrollBar scrollBar, Thumb thumb, int targetRow)
    {
        var rows = _vm?.LibraryRows;
        var count = rows?.Count ?? 0;
        if (rows is null || count <= 0)
        {
            _libraryScrollPopup.Hide();
            return;
        }

        var idx = Math.Clamp(targetRow, 0, count - 1);
        var title = rows[idx].Name;
        var bucketIdx = AlphabetBuckets.ClassifyIndex(title);
        var bucket = (uint)bucketIdx < (uint)AlphabetBuckets.Labels.Length ? AlphabetBuckets.Labels[bucketIdx] : "#";
        _libraryScrollPopup.ShowOrUpdate(scrollBar, thumb, $"{bucket} · {idx + 1:N0} / {count:N0}", title);
    }

    private void OnWindowDeactivatedCancelScrollPreview(object? sender, EventArgs e)
    {
        if (_libraryScrollPreview.IsDragging || _libraryHorizontalScrollGuard.HasActiveDrag)
            CancelLibraryDeferredScrollPreview();
        if (_deviceAppsScrollPreview.IsDragging || _deviceAppsHorizontalScrollGuard.HasActiveDrag)
            CancelDeviceAppsDeferredScrollPreview();
    }

    private void OnLibraryGridIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!LibraryGrid.IsEnabled && (_libraryScrollPreview.IsDragging || _libraryHorizontalScrollGuard.HasActiveDrag))
            CancelLibraryDeferredScrollPreview();
    }

    private void OnDeviceAppsGridIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_deviceAppsGrid is not null && !_deviceAppsGrid.IsEnabled &&
            (_deviceAppsScrollPreview.IsDragging || _deviceAppsHorizontalScrollGuard.HasActiveDrag))
            CancelDeviceAppsDeferredScrollPreview();
    }

    private void OnDeviceAppsThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        if (_deviceAppsGrid is not { } grid) return;
        var sb = FindAncestor<ScrollBar>(e.OriginalSource as DependencyObject);
        if (sb is null || e.OriginalSource is not Thumb thumb) return;
        if (_deviceAppsHorizontalScrollGuard.TryBeginDrag(grid, sb, e.OriginalSource))
            return;
        if (!(_vm?.HighPerformanceScrolling ?? true)) return;

        _deviceAppsVerticalScrollBar = sb;
        _deviceAppsVerticalThumb = thumb;
        var sv = _deviceAppsScrollViewer ??= FindDescendant<ScrollViewer>(grid);
        var isItem = VirtualizingPanel.GetScrollUnit(grid) == ScrollUnit.Item && (sv?.CanContentScroll ?? false);
        var rowH = _vm?.LibraryRowHeight ?? 32.0;
        var count = _vm?.DeviceApps.Count ?? 0;
        var currentOffset = sv?.VerticalOffset ?? 0.0;
        var currentRow = DeferredScrollPreviewController.EstimateDisplayRowIndex(currentOffset, count, isItem, rowH);
        _deviceAppsScrollPreview.SpeedThresholdRowsPer100Ms = _vm?.ScrollPreviewThresholdRows ?? DeferredScrollPreviewController.DefaultSpeedThresholdRowsPer100Ms;
        _deviceAppsScrollPreview.BeginDrag(currentOffset, currentRow, Environment.TickCount64);
        _deviceAppsScrollPopup.LockWidthForTotalCount(sb, count);
        UpdateDeviceAppsScrollPreviewPopup(sb, thumb, currentRow);
    }

    private void OnDeviceAppsScrollThumbDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_closing || _deviceAppsGrid is not { } grid) return;
        // 横向拖动交由 WPF 原生 ScrollViewer 处理，避免在 DragDelta 冒泡期内用旧 hsb.Value 回写锁死。
        if (_deviceAppsHorizontalScrollGuard.IsDragging(e.OriginalSource))
            return;
        if (!_deviceAppsScrollPreview.IsDragging) return;
        if (_deviceAppsVerticalScrollBar is not { } sb || _deviceAppsVerticalThumb is not { } thumb) return;
        if (!ReferenceEquals(e.OriginalSource, thumb)) return;

        var sv = _deviceAppsScrollViewer ??= FindDescendant<ScrollViewer>(grid);
        var isItem = VirtualizingPanel.GetScrollUnit(grid) == ScrollUnit.Item && (sv?.CanContentScroll ?? false);
        var rowH = _vm?.LibraryRowHeight ?? 32.0;
        var count = _vm?.DeviceApps.Count ?? 0;
        var exactOffset = sv is not null ? Math.Clamp(sb.Value, 0.0, sv.ScrollableHeight) : Math.Max(0.0, sb.Value);
        var displayRow = DeferredScrollPreviewController.EstimateDisplayRowIndex(exactOffset, count, isItem, rowH);
        UpdateDeviceAppsScrollPreviewPopup(sb, thumb, displayRow);

        var shouldStartTimer = _deviceAppsScrollPreview.UpdateTarget(exactOffset, displayRow, Environment.TickCount64, out var applyImmediately);
        if (applyImmediately)
            ApplyDeviceAppsPreviewOffset(exactOffset);
        else if (shouldStartTimer && !_deviceAppsPreviewTimer.IsEnabled)
            _deviceAppsPreviewTimer.Start();
    }

    private void OnDeviceAppsPreviewTimerTick(object? sender, EventArgs e)
    {
        if (_closing || !_deviceAppsScrollPreview.IsDragging || _deviceAppsGrid is not { } grid)
        {
            _deviceAppsPreviewTimer.Stop();
            return;
        }

        if (_deviceAppsVerticalScrollBar is { } sb && _deviceAppsVerticalThumb is { } thumb)
        {
            var sv = _deviceAppsScrollViewer ??= FindDescendant<ScrollViewer>(grid);
            var isItem = VirtualizingPanel.GetScrollUnit(grid) == ScrollUnit.Item && (sv?.CanContentScroll ?? false);
            var rowH = _vm?.LibraryRowHeight ?? 32.0;
            var count = _vm?.DeviceApps.Count ?? 0;
            var latestOffset = sv is not null ? Math.Clamp(sb.Value, 0.0, sv.ScrollableHeight) : Math.Max(0.0, sb.Value);
            var displayRow = DeferredScrollPreviewController.EstimateDisplayRowIndex(latestOffset, count, isItem, rowH);
            _deviceAppsScrollPreview.SetFinalOffset(latestOffset);
            UpdateDeviceAppsScrollPreviewPopup(sb, thumb, displayRow);
        }

        if (_deviceAppsScrollPreview.TryTakePreviewOffset(out var targetOffset))
            ApplyDeviceAppsPreviewOffset(targetOffset);
        else
            _deviceAppsPreviewTimer.Stop();
    }

    private void OnDeviceAppsThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (FindAncestor<ScrollBar>(e.OriginalSource as DependencyObject) is null) return;
        if (_deviceAppsHorizontalScrollGuard.IsDragging(e.OriginalSource))
        {
            _deviceAppsHorizontalScrollGuard.Restore(_deviceAppsGrid, _vm?.HighPerformanceScrolling ?? true);
            return;
        }
        _deviceAppsPreviewTimer.Stop();
        _deviceAppsScrollPopup.Hide();
        if (_deviceAppsGrid is { } grid && _deviceAppsVerticalScrollBar is { } sb && _deviceAppsScrollPreview.IsDragging)
        {
            var sv = _deviceAppsScrollViewer ??= FindDescendant<ScrollViewer>(grid);
            var latestOffset = sv is not null ? Math.Clamp(sb.Value, 0.0, sv.ScrollableHeight) : Math.Max(0.0, sb.Value);
            _deviceAppsScrollPreview.SetFinalOffset(latestOffset);
        }
        var needsFinalScroll = _deviceAppsScrollPreview.EndDrag(out var finalOffset);
        _deviceAppsVerticalScrollBar = null;
        _deviceAppsVerticalThumb = null;
        if (needsFinalScroll && (_vm?.HighPerformanceScrolling ?? true))
            ApplyDeviceAppsPreviewOffset(finalOffset);
    }

    private void ApplyDeviceAppsPreviewOffset(double exactOffset)
    {
        if (_deviceAppsGrid is not { } grid) return;
        var sv = _deviceAppsScrollViewer ??= FindDescendant<ScrollViewer>(grid);
        if (sv is null) return;
        sv.ScrollToVerticalOffset(Math.Clamp(exactOffset, 0.0, sv.ScrollableHeight));
    }

    private void UpdateDeviceAppsScrollPreviewPopup(ScrollBar scrollBar, Thumb thumb, int targetRow)
    {
        var rows = _vm?.DeviceApps;
        var count = rows?.Count ?? 0;
        if (rows is null || count <= 0)
        {
            _deviceAppsScrollPopup.Hide();
            return;
        }

        var idx = Math.Clamp(targetRow, 0, count - 1);
        var title = rows[idx].Name;
        var bucketIdx = AlphabetBuckets.ClassifyIndex(title);
        var bucket = (uint)bucketIdx < (uint)AlphabetBuckets.Labels.Length ? AlphabetBuckets.Labels[bucketIdx] : "#";
        _deviceAppsScrollPopup.ShowOrUpdate(scrollBar, thumb, $"{bucket} · {idx + 1:N0} / {count:N0}", title);
    }

    private void CancelDeviceAppsDeferredScrollPreview()
    {
        _deviceAppsHorizontalScrollGuard.Restore(_deviceAppsGrid, _vm?.HighPerformanceScrolling ?? true);
        _deviceAppsPreviewTimer.Stop();
        _deviceAppsScrollPreview.Cancel();
        _deviceAppsScrollPopup.Hide();
        _deviceAppsVerticalScrollBar = null;
        _deviceAppsVerticalThumb = null;
    }

    private void CancelLibraryDeferredScrollPreview()
    {
        _libraryHorizontalScrollGuard.Restore(LibraryGrid, _vm?.HighPerformanceScrolling ?? true);
        var wasDragging = _libraryScrollPreview.IsDragging || _isDraggingLibraryScroll;
        _libraryPreviewTimer.Stop();
        _libraryScrollPreview.Cancel();
        _libraryScrollPopup.Hide();
        _libraryVerticalScrollBar = null;
        _libraryVerticalThumb = null;
        _isDraggingLibraryScroll = false;
        if (wasDragging)
            ApplyLibraryIconTimerAction(_libraryIconThrottle.OnThumbDragCompleted());
    }

    internal ScrollBarPreviewPopup LibraryScrollPopupForTests => _libraryScrollPopup;
    internal DeferredScrollPreviewController LibraryScrollPreviewForTests => _libraryScrollPreview;

    private void ApplyHorizontalScrollBarVisibility()
    {
        if (_vm is null) return;
        var vis = _vm.ShowHorizontalScrollBar ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
        ScrollViewer.SetHorizontalScrollBarVisibility(LibraryGrid, vis);
        if (_deviceAppsGrid is { } deviceGrid)
            ScrollViewer.SetHorizontalScrollBarVisibility(deviceGrid, vis);
    }

    private void ApplyHighPerformanceScrollingPolicy()
    {
        var enabled = _vm?.HighPerformanceScrolling ?? true;
        // High-performance mode uses deferred thumb scrolling + 100 ms preview refresh + position bubble
        // so the scrollbar thumb stays completely decoupled from per-frame DataGrid row recycling.
        ScrollViewer.SetIsDeferredScrollingEnabled(LibraryGrid, enabled);
        VirtualizingPanel.SetCacheLength(
            LibraryGrid,
            enabled ? new VirtualizationCacheLength(2, 4) : new VirtualizationCacheLength(20, 40));
        if (_deviceAppsGrid is { } deviceGrid)
        {
            ScrollViewer.SetIsDeferredScrollingEnabled(deviceGrid, enabled);
            VirtualizingPanel.SetCacheLength(
                deviceGrid,
                enabled ? new VirtualizationCacheLength(2, 4) : new VirtualizationCacheLength(20, 40));
        }
        _libraryScrollPreview.SpeedThresholdRowsPer100Ms = _vm?.ScrollPreviewThresholdRows ?? DeferredScrollPreviewController.DefaultSpeedThresholdRowsPer100Ms;
        _deviceAppsScrollPreview.SpeedThresholdRowsPer100Ms = _libraryScrollPreview.SpeedThresholdRowsPer100Ms;
        var previewIntervalMs = DeferredScrollPreviewController.NormalizeIntervalMs(
            _vm?.ScrollPreviewIntervalMs ?? DeferredScrollPreviewController.DefaultPreviewIntervalMs);
        _libraryScrollPreview.PreviewIntervalMs = previewIntervalMs;
        _deviceAppsScrollPreview.PreviewIntervalMs = previewIntervalMs;
        _libraryPreviewTimer.Interval = TimeSpan.FromMilliseconds(previewIntervalMs);
        _deviceAppsPreviewTimer.Interval = TimeSpan.FromMilliseconds(previewIntervalMs);
        _libraryIconThrottle.ResetPolicies(_vm?.IconLoadWhileDragging ?? true, enabled);
        if (!enabled)
        {
            CancelLibraryDeferredScrollPreview();
            CancelDeviceAppsDeferredScrollPreview();
        }
    }

    private void ApplyLibraryIconTimerAction(ScrollIconTimerAction action)
    {
        switch (action)
        {
            case ScrollIconTimerAction.Stop:
                _viewportIconTimer.Stop();
                break;
            case ScrollIconTimerAction.EnsureNormal:
                if (_viewportIconTimer.Interval.TotalMilliseconds != ScrollIconThrottleState.NormalDebounceMs)
                    _viewportIconTimer.Interval = TimeSpan.FromMilliseconds(ScrollIconThrottleState.NormalDebounceMs);
                if (!_viewportIconTimer.IsEnabled)
                    _viewportIconTimer.Start();
                break;
            case ScrollIconTimerAction.SwitchToBurst:
                _viewportIconTimer.Stop();
                _viewportIconTimer.Interval = TimeSpan.FromMilliseconds(ScrollIconThrottleState.BurstDebounceMs);
                _viewportIconTimer.Start();
                break;
            case ScrollIconTimerAction.EnsureBurst:
                if (_viewportIconTimer.Interval.TotalMilliseconds != ScrollIconThrottleState.BurstDebounceMs)
                    _viewportIconTimer.Interval = TimeSpan.FromMilliseconds(ScrollIconThrottleState.BurstDebounceMs);
                if (!_viewportIconTimer.IsEnabled)
                    _viewportIconTimer.Start();
                break;
            case ScrollIconTimerAction.DrainNow:
                _viewportIconTimer.Stop();
                LoadVisibleWindowIconsNow();
                break;
        }
    }

    private void OnLibraryScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.VerticalChange) <= 0.01 && Math.Abs(e.ViewportHeightChange) <= 0.01 && Math.Abs(e.ExtentHeightChange) <= 0.01)
            return;

        _libraryIconThrottle.ResetPolicies(_vm?.IconLoadWhileDragging ?? true, _vm?.HighPerformanceScrolling ?? true);
        ApplyLibraryIconTimerAction(_libraryIconThrottle.OnScrollChanged(Environment.TickCount64));
    }

    private void ScheduleViewportIconLoad()
    {
        if (_closing) return;
        if (_libraryIconThrottle.IsThumbDragging && _libraryIconThrottle.ShouldDefer) return;
        if (!_viewportIconTimer.IsEnabled) _viewportIconTimer.Start();
    }

    private void OnViewportIconTimerTick(object? sender, EventArgs e)
    {
        _viewportIconTimer.Stop();
        _libraryIconThrottle.OnTimerTick();
        if (_viewportIconTimer.Interval.TotalMilliseconds != ScrollIconThrottleState.NormalDebounceMs)
            _viewportIconTimer.Interval = TimeSpan.FromMilliseconds(ScrollIconThrottleState.NormalDebounceMs);
        if (_libraryIconThrottle.IsThumbDragging && _libraryIconThrottle.ShouldDefer) return;
        LoadVisibleWindowIconsNow();
    }

    private void OnLibraryThumbDragDeltaPerf(object sender, DragDeltaEventArgs e)
    {
        if (!PerfProbeLog.IsEnabled) return;
        if (FindAncestor<DataGridColumnHeader>(e.OriginalSource as DependencyObject) is null) return;
        var t0 = Stopwatch.GetTimestamp();
        LibraryGrid.UpdateLayout();
        PerfProbeLog.WritePhase(
            "C1-ColResize",
            $"dx={e.HorizontalChange:F1} elapsed_us={PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
    }

    private void OnWindowSizeChangedPerf(object sender, SizeChangedEventArgs e)
    {
        if (!PerfProbeLog.IsEnabled || !IsLoaded) return;
        var t0 = Stopwatch.GetTimestamp();
        UpdateLayout();
        PerfProbeLog.WritePhase(
            "C6-WindowResize",
            $"w={e.NewSize.Width:F0} h={e.NewSize.Height:F0} elapsed_us={PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
    }

    private static void OnThemeChangedPerf()
    {
        if (!PerfProbeLog.IsEnabled) return;
        PerfProbeLog.WritePhase(
            "C7-ThemeSwitch",
            $"isDark={(AppTheme.IsDarkMode ? 1 : 0)} isFluent=1 elapsed_us={AppTheme.LastApplyLiveUs}");
    }

    private void OnFirstStageRowsBound(int rowCount)
    {
        if (PerfProbeLog.IsEnabled)
        {
            PerfFrameProbe.MeasureToNextFrame(
                Dispatcher,
                "startup-stage1-e2e",
                "B2-PreloadStage1-E2E",
                PerfProbeLog.StartupTimestampValue,
                $"rows={rowCount}");
        }
        ScheduleControlWarmupOnce();
    }

    private void ScheduleControlWarmupOnce()
    {
        if (Interlocked.Exchange(ref _controlWarmupScheduled, 1) != 0) return;
        _controlWarmupSession = ControlWarmup.BeginFrameWarmup(this, ControlWarmup.FrameWarmupRows);
        if (_controlWarmupSession is null) return;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(RunControlWarmupFrame));
    }

    private void RunControlWarmupFrame()
    {
        var session = _controlWarmupSession;
        if (session is null || _closing)
        {
            _controlWarmupSession = null;
            return;
        }

        bool completed;
        try
        {
            completed = session.Step();
        }
        catch
        {
            // 预热失败绝不影响主流程
            completed = true;
        }

        if (completed)
        {
            _controlWarmupSession = null;
            return;
        }

        // 每帧只做 ≤8 ms 的有界工作，剩余阶段继续落到后续 ApplicationIdle 帧（不遮挡输入/渲染）。
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(RunControlWarmupFrame));
    }

    private void OnLibraryRebuildCompletedPerf(string source, int rowCount)
    {
        if (string.Equals(source, "search", StringComparison.Ordinal))
        {
            var startTs = Interlocked.Exchange(ref _lastSearchInputTs, 0);
            if (startTs > 0)
            {
                PerfFrameProbe.MeasureToNextFrame(
                    Dispatcher,
                    "search-e2e",
                    "C11-SearchInput-E2E",
                    startTs,
                    $"rows={rowCount}");
            }
        }
        else if (string.Equals(source, "sort", StringComparison.Ordinal))
        {
            var startTs = Interlocked.Exchange(ref _lastSortClickTs, 0);
            if (startTs > 0)
            {
                PerfFrameProbe.MeasureToNextFrame(
                    Dispatcher,
                    "sort-e2e",
                    "C10-SortClick-E2E",
                    startTs,
                    $"rows={rowCount}");
            }
        }
    }

    private void OnViewportIconAppliedPerf(int sampleCount, long requestStartTs)
    {
        PerfFrameProbe.MeasureToNextFrame(
            Dispatcher,
            $"icon-e2e-{sampleCount}",
            "B4-ViewportIcons-E2E",
            requestStartTs,
            $"samples={sampleCount}");
    }

    private void LoadVisibleWindowIconsNow()
    {
        if (_closing || _vm is null) return;
        if (_isDraggingLibraryScroll && !_vm.IconLoadWhileDragging) return;
        var rows = _vm.LibraryRows;
        if (rows.Count == 0) return;

        var measure = PerfProbeLog.IsEnabled;
        var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
        var (firstIndex, visibleCount) = ComputeLibraryViewportWindow(fallbackVisible: 40);
        var bufferRows = Math.Max(16, visibleCount / 2);
        var start = Math.Max(0, firstIndex - bufferRows);
        var end = Math.Min(rows.Count - 1, firstIndex + visibleCount + bufferRows);
        _vm.LoadMissingIconsForWindow(start, end);
        if (measure)
        {
            PerfProbeLog.WritePhase(
                "C12-ScrollIcons",
                $"windowRows={end - start + 1} elapsed_us={PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
        }
    }

    private readonly int[] _jumpCounts = new int[AlphabetBuckets.BucketCount];
    private readonly int[] _jumpFirstIndices = new int[AlphabetBuckets.BucketCount];
    private int _pendingJumpBucketIndex = -1;
    private long _pendingJumpExpectedSortSeq;
    private bool _isSearchImeComposing;

    private void RefreshJumpBar()
    {
        if (_vm is null) return;
        _vm.BuildActiveJumpIndex(_jumpCounts, _jumpFirstIndices);
        JumpBar.UpdateAvailability(_jumpCounts);
        if (!_vm.IsDeviceAppsMode)
            SyncSortIndicatorsFromViewModel();
    }

    private void OnLibraryRebuildCompletedForJump(string source, int rowCount)
    {
        if (_closing || _vm is null || _pendingJumpBucketIndex < 0) return;
        // 绑定请求代际：忽略比目标排序更早完成的旧重建，防止误消费 _pendingJumpBucketIndex
        if (_vm.LastAppliedLibrarySortSeq < _pendingJumpExpectedSortSeq) return;
        if (_vm.IsDeviceAppsMode || _vm.LibrarySort.Field != LibrarySortField.Name || _vm.LibrarySort.Descending)
        {
            if (string.Equals(source, "sort", StringComparison.Ordinal))
            {
                _pendingJumpBucketIndex = -1;
                _pendingJumpExpectedSortSeq = 0;
            }
            return;
        }

        var pending = _pendingJumpBucketIndex;
        _pendingJumpBucketIndex = -1;
        _pendingJumpExpectedSortSeq = 0;
        ExecuteLibraryJumpToBucket(pending);
    }

    private void OnJumpBarBucketClicked(int bucketIndex)
    {
        if (_vm is null || bucketIndex < 0 || bucketIndex >= AlphabetBuckets.BucketCount) return;

        if (_vm.IsDeviceAppsMode)
        {
            if (_deviceAppsGrid is not { } deviceGrid) return;
            var view = System.Windows.Data.CollectionViewSource.GetDefaultView(_vm.DeviceApps);
            if (view is not null && view.SortDescriptions.Count > 0)
            {
                view.SortDescriptions.Clear();
                foreach (var col in deviceGrid.Columns) col.SortDirection = null;
                RefreshJumpBar();
                UpdateFilterButtonIndicator();
            }

            var idx = _jumpFirstIndices[bucketIndex];
            if (idx < 0 || idx >= _vm.DeviceApps.Count) return;
            var target = _vm.DeviceApps[idx];
            deviceGrid.SelectedItem = target;
            ScrollDataGridToRowTop(deviceGrid, idx, target, _deviceAppsScrollViewer ??= FindDescendant<ScrollViewer>(deviceGrid));
            return;
        }

        if (_vm.LibrarySort.Field != LibrarySortField.Name || _vm.LibrarySort.Descending)
        {
            _pendingJumpBucketIndex = bucketIndex;
            _pendingJumpExpectedSortSeq = _vm.LibrarySortRequestSeq + 1;
            _vm.SetLibrarySort(LibrarySortField.Name, descending: false);
            SyncSortIndicatorsFromViewModel();
            // 同步重建场景已由 OnLibraryRebuildCompletedForJump 消费；大库异步重建会在完成后使用最新 _jumpFirstIndices 执行跳转。
            return;
        }

        _pendingJumpBucketIndex = -1;
        _pendingJumpExpectedSortSeq = 0;
        _vm.EnsureJumpIndexFreshIfNeeded(_jumpCounts, _jumpFirstIndices);
        ExecuteLibraryJumpToBucket(bucketIndex);
    }

    private void ExecuteLibraryJumpToBucket(int bucketIndex)
    {
        if (_closing || _vm is null || bucketIndex < 0 || bucketIndex >= AlphabetBuckets.BucketCount) return;
        var measureC5 = PerfProbeLog.IsEnabled;
        var tC5 = measureC5 ? Stopwatch.GetTimestamp() : 0L;
        var rowIndex = _jumpFirstIndices[bucketIndex];
        if (rowIndex < 0 || rowIndex >= _vm.LibraryRows.Count) return;
        var row = _vm.LibraryRows[rowIndex];
        LibraryGrid.SelectedItem = row;
        _vm.SelectedLibraryRow = row;
        ScrollDataGridToRowTop(LibraryGrid, rowIndex, row, _libraryScrollViewer ??= FindDescendant<ScrollViewer>(LibraryGrid));
        if (measureC5)
        {
            PerfProbeLog.WritePhase(
                "C5-JumpScroll",
                $"rowIndex={rowIndex} rows={_vm.LibraryRows.Count} elapsed_us={PerfProbeLog.ElapsedUs(tC5, Stopwatch.GetTimestamp())}");
            PerfFrameProbe.MeasureToNextFrame(
                Dispatcher,
                "jump-e2e",
                "C5-JumpScroll-E2E",
                tC5,
                $"rowIndex={rowIndex} rows={_vm.LibraryRows.Count}");
        }
    }

    private static void ScrollDataGridToRowTop(DataGrid grid, int rowIndex, object item, ScrollViewer? cachedScrollViewer = null)
    {
        // P3-1：复用已缓存的 ScrollViewer（缺省才遍历可视树）；Item 滚动单位下按行号一次定位后无须再 ScrollIntoView 二次滚动。
        var sv = cachedScrollViewer ?? FindDescendant<ScrollViewer>(grid);
        var scrolledByItemOffset = false;
        if (sv is { CanContentScroll: true })
        {
            var isItemScroll = VirtualizingPanel.GetScrollUnit(grid) == ScrollUnit.Item;
            var targetOffset = isItemScroll
                ? rowIndex
                : rowIndex * Math.Max(16.0, grid.RowHeight);
            sv.ScrollToVerticalOffset(Math.Clamp(targetOffset, 0d, sv.ScrollableHeight));
            scrolledByItemOffset = isItemScroll;
        }
        if (!scrolledByItemOffset)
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
        const int WmSysCommand = 0x0112;
        const int ScKeyMenu = 0xF100;
        const int WmDeviceChange = 0x0219;
        const int DbtDevNodesChanged = 0x0007;
        const int DbtDeviceArrival = 0x8000;
        const int DbtDeviceRemoveComplete = 0x8004;

        // 纯空 Alt 抬起触发的 SC_KEYMENU（lParam==0）：兜底吞掉，避免进入系统菜单 modal loop；
        // Alt+Space（lParam=0x20）与 Alt+F4（lParam 非 0）不受影响。
        if (msg == WmSysCommand &&
            (unchecked((int)(long)wParam) & 0xFFF0) == ScKeyMenu &&
            lParam == IntPtr.Zero)
        {
            handled = true;
            return IntPtr.Zero;
        }

        if (msg == WmDeviceChange)
        {
            var eventCode = unchecked((int)(long)wParam);
            if (eventCode is DbtDevNodesChanged or DbtDeviceArrival or DbtDeviceRemoveComplete)
                _vm.NotifyUsbTopologyChanged();
        }
        return IntPtr.Zero;
    }

    internal void RequestFatalExit(int exitCode, bool skipSaveOnClose = true)
    {
        _pendingExitCode = exitCode;
        _skipSaveOnClose = skipSaveOnClose;
    }

    internal int PendingExitCodeForTest => _pendingExitCode;
    internal bool SkipSaveOnCloseForTest => _skipSaveOnClose;
    internal bool ShouldSaveLayoutOnClose => !_skipSaveOnClose;

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_allowClose)
            return;
        if (_closing)
        {
            // 二次点 X：清理还没结束，继续取消关闭，避免窗口先关、后台还在用设备/库（体检报告 P1-5）
            e.Cancel = true;
            return;
        }
        _closing = true;
        e.Cancel = true;
        try { _windowCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort */ }
        _pendingJumpBucketIndex = -1;
        _viewportIconTimer.Stop();
        _viewportIconTimer.Tick -= OnViewportIconTimerTick;
        Deactivated -= OnWindowDeactivatedCancelScrollPreview;
        LibraryGrid.IsEnabledChanged -= OnLibraryGridIsEnabledChanged;
        CancelLibraryDeferredScrollPreview();
        _libraryPreviewTimer.Tick -= OnLibraryPreviewTimerTick;
        _libraryScrollPopup.Dispose();
        if (_deviceAppsGrid is { } devGrid)
            devGrid.IsEnabledChanged -= OnDeviceAppsGridIsEnabledChanged;
        CancelDeviceAppsDeferredScrollPreview();
        _deviceAppsPreviewTimer.Tick -= OnDeviceAppsPreviewTimerTick;
        _deviceAppsScrollPopup.Dispose();
        if (_libraryScrollViewer is not null)
        {
            _libraryScrollViewer.ScrollChanged -= OnLibraryScrollChanged;
            _libraryScrollViewer = null;
        }
        _hwndSource?.RemoveHook(WndProc);
        _hwndSource = null;
        AppTheme.ThemeChanged -= OnThemeChangedPerf;
        _vm.LibraryRebuildCompleted -= OnLibraryRebuildCompletedForJump;
        _vm.LibraryRebuildCompleted -= OnLibraryRebuildCompletedPerf;
        _vm.SetUsbEventHookActive(false);
        PerfFrameProbe.CancelAll();
        ClearArmedRow();
        ClearDeviceAppArmed();
        ResetLibraryDragState();
        ResetDeviceAppDragState();
        ClearLibraryContextMenu();

        // 增-02：布局保存与 VM 关闭共用 6 s 总预算（不再叠加成 2 s + 6 s）
        var closingTotalBudget = TimeSpan.FromSeconds(6);
        var closingWatch = System.Diagnostics.Stopwatch.StartNew();
        if (ShouldSaveLayoutOnClose)
        {
            SetClosingTitleStep(Strings.Main_Closing_Step_SavingLayout);
            try
            {
                var layout = _layout with { LogHidden = _logHidden, Columns = CurrentColumns() };
                var columns = CaptureLibraryColumns();
                // P2-04：纳入 VM 设置写入串行链（不再裸 Task.Run），超时后仍保持串行，避免与 ShutdownAsync 并发写库
                var saveTask = _vm.SaveCloseLayoutAndColumnsAsync(layout, columns);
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
        }

        try
        {
            var remainingBudget = closingTotalBudget - closingWatch.Elapsed;
            await _vm.ShutdownAsync(SetClosingTitleStep, remainingBudget > TimeSpan.Zero ? remainingBudget : TimeSpan.Zero);
        }
        catch
        {
            // 关闭路径不再抛异常
        }

        if (Application.Current is { } app)
        {
            app.Shutdown(_pendingExitCode);
        }
        else
        {
            // 无 Application 的测试宿主下放行二次 Close()，确保 Closed 事件触发、关闭等待不再固定超时空等。
            // 若 OnClosing 在未挂载 DispatcherSynchronizationContext 的路径下 await，续体可能回到线程池线程，必须切回窗口 Dispatcher。
            void CloseNow()
            {
                _allowClose = true;
                try { Close(); } catch (InvalidOperationException) { /* Dispatcher 正在退出或窗口已关闭 */ }
            }

            if (Dispatcher.CheckAccess())
            {
                CloseNow();
            }
            else if (!Dispatcher.HasShutdownStarted && !Dispatcher.HasShutdownFinished)
            {
                _ = Dispatcher.BeginInvoke(CloseNow);
            }
        }
    }

    // ── 资料库网格（M4-b2，docs/06 §3.1） ───────────────────────────────────

    /// <summary>
    /// 按保存的配置（顺序 / 宽度）建列。列**由描述表生成**而不是写死在 XAML：
    /// 用户拖动换序后只需按 `Grid.Columns` 的顺序重建，key 稳定不认"第几列"。
    /// 先完整构建并验证后再替换现网列集合，避免中途异常导致列表退化为 0 列空表（P2-3）。
    /// </summary>
    internal void ApplyLibraryColumns(IReadOnlyList<GridColumnState> states, Func<string, DataGridColumn?>? columnFactory = null)
    {
        var factory = columnFactory ?? BuildColumn;
        var builtColumns = new List<(DataGridColumn Column, string Key)>(states.Count);

        try
        {
            foreach (var state in states)
            {
                var column = factory(state.Key);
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
                builtColumns.Add((column, state.Key));
            }
        }
        catch (Exception ex)
        {
            SafeFireAndForget.Report("重建资料库列", ex);
            if (LibraryGrid.Columns.Count == 0)
                PopulateFallbackLibraryColumns();
            return;
        }

        if (builtColumns.Count == 0)
        {
            if (LibraryGrid.Columns.Count == 0)
                PopulateFallbackLibraryColumns();
            return;
        }

        LibraryGrid.Columns.Clear();
        _columnKeys.Clear();
        foreach (var (column, key) in builtColumns)
        {
            _columnKeys[column] = key;
            LibraryGrid.Columns.Add(column);
        }

        EnsureLibraryPrefixOrder();
        ApplyIconColumnWidth();
        SyncSortIndicatorsFromViewModel();
    }

    private void PopulateFallbackLibraryColumns()
    {
        var fallbacks = new[]
        {
            (Key: LibraryColumns.Name, Column: TextColumn(LibraryColumns.Name, Strings.Main_Column_Name, nameof(LibraryRow.NameText))),
            (Key: LibraryColumns.Version, Column: TextColumn(LibraryColumns.Version, Strings.Main_Column_Version, nameof(LibraryRow.VersionText))),
            (Key: LibraryColumns.BundleId, Column: TextColumn(LibraryColumns.BundleId, "BundleId", nameof(LibraryRow.BundleId))),
        };
        foreach (var (key, col) in fallbacks)
        {
            _columnKeys[col] = key;
            LibraryGrid.Columns.Add(col);
        }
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
        if (_deviceAppsGrid is { } deviceGrid && deviceGrid.Columns.Count > 1)
        {
            var width = _vm.LibraryRowHeight;
            deviceGrid.Columns[1].MinWidth = width;
            deviceGrid.Columns[1].Width = new DataGridLength(width, DataGridLengthUnitType.Pixel);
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
        var measure = PerfProbeLog.IsEnabled;
        var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
        EnsureLibraryPrefixOrder();
        IdeviceShared.ThemeEffects.UpdateFixedColumnGrippers(LibraryGrid);
        if (measure)
        {
            PerfProbeLog.WritePhase(
                "C3-ColLayout",
                $"cols={LibraryGrid.Columns.Count} elapsed_us={PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
        }
    }

    private void OnDeviceAppsColumnReordering(object? sender, DataGridColumnReorderingEventArgs e)
    {
        if (_deviceAppsGrid is { } grid && grid.Columns.IndexOf(e.Column) is 0 or 1)
            e.Cancel = true;
    }

    private void OnDeviceAppsColumnReordered(object? sender, DataGridColumnEventArgs e)
    {
        if (_deviceAppsGrid is not { } grid) return;
        if (grid.Columns.Count > 0 && grid.Columns[0].DisplayIndex != 0)
            grid.Columns[0].DisplayIndex = 0;
        if (grid.Columns.Count > 1 && grid.Columns[1].DisplayIndex != 1)
            grid.Columns[1].DisplayIndex = 1;
        IdeviceShared.ThemeEffects.UpdateFixedColumnGrippers(grid);
    }

    private void OnDeviceAppsSorting(object sender, DataGridSortingEventArgs e)
    {
        if (_vm is null || _deviceAppsGrid is not { } grid) return;
        var member = e.Column.SortMemberPath;
        if (string.IsNullOrWhiteSpace(member)) return;

        e.Handled = true;
        var isSizeColumn = member is nameof(DeviceAppRow.TotalSizeBytes)
            or nameof(DeviceAppRow.AppSizeBytes)
            or nameof(DeviceAppRow.DataSizeBytes);
        var descending = e.Column.SortDirection switch
        {
            ListSortDirection.Ascending => true,
            ListSortDirection.Descending => false,
            _ => isSizeColumn,
        };

        foreach (var col in grid.Columns)
            col.SortDirection = ReferenceEquals(col, e.Column)
                ? (descending ? ListSortDirection.Descending : ListSortDirection.Ascending)
                : null;

        _vm.SortDeviceApps(member, descending);
    }

    private DataGridColumn? BuildColumn(string key) => key switch
    {
        LibraryColumns.Installed => BuildInstalledColumn(),
        LibraryColumns.Icon => BuildIconColumn(),
        LibraryColumns.Name => TextColumn(key, Strings.Main_Column_Name, nameof(LibraryRow.NameText)),
        LibraryColumns.Origin => TextColumn(key, Strings.Main_Column_Origin, nameof(LibraryRow.OriginText), tooltipExtractor: static r => r.BuildOriginToolTip(), foregroundPath: nameof(LibraryRow.OriginForegroundBrush)),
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
        Func<LibraryRow, string?>? tooltipExtractor = null,
        string? foregroundPath = null)
    {
        var column = new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(path) { Mode = BindingMode.OneWay },
            SortMemberPath = key,
            CanUserSort = true,
        };
        {
            var style = new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(right ? 0 : 4, 0, right ? 6 : 4, 0)));
            // 2026-10-31：列窄时**截断显示 `…`** 而不是静默切字（之前组行的体积范围被裁成"9.1GB−1.92GB"看不出原因）
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            // 2026-11-02 用户定：资料库所有文字**上下居中**
            style.Setters.Add(new Setter(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center));
            if (right) style.Setters.Add(new Setter(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Right));
            if (!string.IsNullOrEmpty(foregroundPath))
                style.Setters.Add(new Setter(TextBlock.ForegroundProperty, new Binding(foregroundPath) { Mode = BindingMode.OneWay }));
            column.ElementStyle = style;
            column.SetValue(LazyToolTipExtractorProperty, tooltipExtractor ?? CreateDefaultTextTooltipExtractor(key));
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

    private void OnLibraryCellToolTipOpening(object sender, ToolTipEventArgs e)
    {
        if (sender is not DataGridCell cell || cell.DataContext is not LibraryRow row || cell.Column is null)
        {
            e.Handled = true;
            return;
        }

        var extractor = (Func<LibraryRow, string?>?)cell.Column.GetValue(LazyToolTipExtractorProperty);
        var tip = extractor?.Invoke(row);
        if (string.IsNullOrEmpty(tip))
        {
            cell.ToolTip = "";
            e.Handled = true;
            return;
        }

        cell.ToolTip = tip;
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
        text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        text.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 0, 4, 0));
        border.AppendChild(text);

        var col = new DataGridTemplateColumn
        {
            Header = Strings.Main_Column_State,
            CellTemplate = new DataTemplate { VisualTree = border },
            CanUserSort = true,
            SortMemberPath = LibraryColumns.State,
        };
        col.SetValue(LazyToolTipExtractorProperty, (Func<LibraryRow, string?>)(static r => r.StateTooltip));
        return col;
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
    private LibraryRow? _libraryMultiSelectAnchor;
    private DeviceAppRow? _deviceAppsLastAnchor;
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
            _multiLibraryContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            _multiLibraryContextMenu.PlacementTarget = null;
            LibraryGrid.ContextMenu = _multiLibraryContextMenu;
            return;
        }

        // 单选模式：任意未选中行右键 = 先选中该行，再弹菜单（分组操作依赖 SelectedLibraryRow）。
        if (!row.IsSelected)
        {
            LibraryGrid.SelectedItem = _contextRow;
            if (_contextRow is not null) _vm!.SelectedLibraryRow = _contextRow;
        }
        var singleMenu = EnsureSingleLibraryContextMenu();
        singleMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        singleMenu.PlacementTarget = null;
        LibraryGrid.ContextMenu = singleMenu;
        RefreshSingleGroupMenu();
    }

    private void ClearLibraryContextMenu()
    {
        _contextRow = null;
        if (LibraryGrid.ContextMenu is { } menu) menu.IsOpen = false;
        LibraryGrid.ContextMenu = null;
    }

    internal static bool IsKeyboardContextMenuOpen(ContextMenuEventArgs e)
        => e.CursorLeft < 0 && e.CursorTop < 0;

    private void OnLibraryContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_vm is null)
        {
            ClearLibraryContextMenu();
            e.Handled = true;
            return;
        }

        if (IsKeyboardContextMenuOpen(e))
        {
            var selected = LibraryGrid.SelectedItem as LibraryRow ?? _vm.SelectedLibraryRow;
            if (selected is null || selected.IsAppendedSeparator)
            {
                ClearLibraryContextMenu();
                e.Handled = true;
                return;
            }

            var hadNullMenu = LibraryGrid.ContextMenu is null;
            _contextRow = selected;
            if (_vm.IsMultiSelectMode)
            {
                if (!_contextRow.IsGroup && !_contextRow.IsMultiSelected)
                    _vm.ToggleLibraryMultiSelect(_contextRow);
                _multiLibraryContextMenu = BuildInstallToMenu(
                    includeSelectionActions: true, isGroupRow: _contextRow.IsGroup);
                LibraryGrid.ContextMenu = _multiLibraryContextMenu;
            }
            else
            {
                LibraryGrid.ContextMenu = EnsureSingleLibraryContextMenu();
                RefreshSingleGroupMenu();
            }

            if (hadNullMenu && LibraryGrid.ContextMenu is { } assigned)
            {
                e.Handled = true;
                assigned.PlacementTarget = LibraryGrid;
                assigned.Placement = System.Windows.Controls.Primitives.PlacementMode.Center;
                assigned.IsOpen = true;
            }
            return;
        }

        if (_contextRow is null || _contextRow.IsAppendedSeparator)
            e.Handled = true;
    }

    /// <summary>P3-03：单个资料库右键菜单惰性单例（首次右键/键盘菜单/退出多选时构造并应用快捷键图标）。</summary>
    internal ContextMenu SingleLibraryContextMenu => EnsureSingleLibraryContextMenu();

    private ContextMenu EnsureSingleLibraryContextMenu()
    {
        if (_singleLibraryContextMenu is not null) return _singleLibraryContextMenu;

        var menu = new ContextMenu();
        menu.PreviewKeyDown += OnContextMenuPreviewKeyDown;
        menu.Opened += OnSingleLibraryContextMenuOpened;
        RegisterName("SingleLibraryContextMenu", menu);
        AutomationProperties.SetAutomationId(menu, "SingleLibraryContextMenu");

        MenuItem MakeLeaf(string tag, string header, RoutedEventHandler click)
        {
            var item = new MenuItem { Header = header, Tag = tag };
            item.Click += click;
            return item;
        }

        MenuItem MakeNamed(string name, string header, string tag, RoutedEventHandler? click = null, object? toolTip = null)
        {
            var item = new MenuItem { Header = header, Tag = tag };
            if (toolTip is not null) item.ToolTip = toolTip;
            if (click is not null) item.Click += click;
            RegisterName(name, item);
            AutomationProperties.SetAutomationId(item, name);
            return item;
        }

        _singleForceInstallMenu = MakeNamed("SingleForceInstallMenu", Strings.Main_Menu_ForceInstall, "I", OnForceInstallClick);
        _singleInstallToMenu = MakeNamed("SingleInstallToMenu", Strings.Main_Toolbar_InstallTo, "T");
        _singleInstallOptionsMenu = MakeNamed("SingleInstallOptionsMenu", Strings.Main_Menu_InstallOptions, "K", OnInstallOptionsClick);

        var copyParent = MakeNamed("SingleCopyParentMenu", Strings.Main_Menu_Copy, "C");
        copyParent.Items.Add(MakeLeaf("B", Strings.Main_Menu_CopyBundleId, OnCopyBundleId));
        copyParent.Items.Add(MakeLeaf("N", Strings.Main_Menu_CopyName, OnCopyName));
        copyParent.Items.Add(MakeLeaf("V", Strings.Main_Menu_CopyVersion, OnCopyVersion));
        copyParent.Items.Add(MakeLeaf("O", Strings.Main_Menu_CopyMinOs, OnCopyMinOs));
        copyParent.Items.Add(new Separator());
        _singleCopyFileNameMenu = MakeNamed("SingleCopyFileNameMenu", Strings.Main_Menu_CopyFileName, "F", OnCopyFileName);
        copyParent.Items.Add(_singleCopyFileNameMenu);
        _singleCopyFilePathMenu = MakeNamed("SingleCopyFilePathMenu", Strings.Main_Menu_CopyFilePath, "P", OnCopyFilePath);
        copyParent.Items.Add(_singleCopyFilePathMenu);
        copyParent.Items.Add(new Separator());
        copyParent.Items.Add(MakeLeaf("R", Strings.Main_Menu_CopyRow, OnCopyRow));

        _singleOpenFilePathMenu = MakeNamed("SingleOpenFilePathMenu", Strings.Main_Menu_OpenFilePath, "E", OnOpenFilePath, Strings.Main_Menu_OpenFilePathToolTip);
        _singleAddAccountToMyVaultMenu = MakeNamed("SingleAddAccountToMyVaultMenu", Strings.Main_Menu_AddPackageAccountToMine, "A", OnAddPackageAccountToMyVaultClick);

        _singleJoinGroupMenu = MakeNamed("SingleJoinGroupMenu", Strings.Main_Menu_AddToGroup, "G");
        _singleNewGroupMenu = MakeNamed("SingleNewGroupMenu", Strings.Main_Menu_NewGroup, "W", OnNewGroupClick);
        _singleManageGroupsMenu = MakeNamed("SingleManageGroupsMenu", Strings.Main_Menu_ManageGroups, "M", OnManageGroupsClick);
        _singleRemoveGroupMenu = MakeNamed("SingleRemoveGroupMenu", Strings.Main_Menu_RemoveFromGroup, "X", OnRemoveFromGroupClick);

        var toggleMissing = new MenuItem { Tag = "H" };
        toggleMissing.SetBinding(MenuItem.HeaderProperty, new Binding(nameof(MainViewModel.MissingFilterMenuText)) { Source = _vm });
        toggleMissing.Click += OnToggleMissingClick;
        var deleteMissing = MakeLeaf("D", Strings.Main_Menu_DeleteMissingRecords, OnDeleteMissingRecordsClick);
        var enterMultiSelect = MakeNamed("SingleEnterMultiSelectMenu", Strings.Main_Menu_EnterMultiSelect, "L", OnToggleMultiSelectClick);

        menu.Items.Add(_singleForceInstallMenu);
        menu.Items.Add(_singleInstallToMenu);
        menu.Items.Add(_singleInstallOptionsMenu);
        menu.Items.Add(new Separator());
        menu.Items.Add(copyParent);
        menu.Items.Add(_singleOpenFilePathMenu);
        menu.Items.Add(_singleAddAccountToMyVaultMenu);
        menu.Items.Add(new Separator());
        menu.Items.Add(_singleJoinGroupMenu);
        menu.Items.Add(_singleNewGroupMenu);
        menu.Items.Add(_singleManageGroupsMenu);
        menu.Items.Add(_singleRemoveGroupMenu);
        menu.Items.Add(new Separator());
        menu.Items.Add(toggleMissing);
        menu.Items.Add(deleteMissing);
        menu.Items.Add(new Separator());
        menu.Items.Add(enterMultiSelect);

        MenuShortcutIcons.ApplyFromTags(menu);
        _singleLibraryContextMenu = menu;
        return menu;
    }

    private void OnSingleLibraryContextMenuOpened(object sender, RoutedEventArgs e)
    {
        var measure = PerfProbeLog.IsEnabled;
        var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
        var firstOpen = !_contextMenuOpenedOnce;
        _contextMenuOpenedOnce = true;
        if (sender is ContextMenu menu) NormalizeMenuSeparators(menu);
        if (measure)
        {
            PerfProbeLog.WritePhase(
                "C4-ContextMenu",
                $"firstOpen={(firstOpen ? 1 : 0)} elapsed_us={PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
        }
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
        var menu = EnsureSingleLibraryContextMenu();
        var forceInstall = _singleForceInstallMenu!;
        var installTo = _singleInstallToMenu!;
        var installOptions = _singleInstallOptionsMenu!;
        var copyFileName = _singleCopyFileNameMenu!;
        var copyFilePath = _singleCopyFilePathMenu!;
        var openFilePath = _singleOpenFilePathMenu!;
        var addAccountToMine = _singleAddAccountToMyVaultMenu!;
        var joinGroup = _singleJoinGroupMenu!;
        var newGroup = _singleNewGroupMenu!;
        var manageGroups = _singleManageGroupsMenu!;
        var removeGroup = _singleRemoveGroupMenu!;

        var target = _contextRow;
        var isGroupRow = target?.IsGroup == true;
        var hasFileRow = target is { IsGroup: false };
        forceInstall.Visibility = hasFileRow ? Visibility.Visible : Visibility.Collapsed;
        installTo.Visibility = hasFileRow ? Visibility.Visible : Visibility.Collapsed;
        installTo.Items.Clear();
        if (hasFileRow)
        {
            PopulateInstallToItems(installTo);
            MenuShortcutIcons.ApplyFromTags(installTo);
        }
        installTo.IsEnabled = hasFileRow && installTo.Items.Count > 0;
        installOptions.Visibility = hasFileRow ? Visibility.Visible : Visibility.Collapsed;
        installOptions.IsEnabled = hasFileRow && _vm.HasSelectedDevice;
        joinGroup.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        newGroup.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        manageGroups.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        removeGroup.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        copyFileName.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        copyFilePath.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        openFilePath.Visibility = isGroupRow ? Visibility.Collapsed : Visibility.Visible;
        addAccountToMine.Visibility = hasFileRow ? Visibility.Visible : Visibility.Collapsed;
        if (hasFileRow)
        {
            var preview = _vm.PreviewAddPackageAccount(target);
            switch (preview)
            {
                case IdeviceGui.Services.Security.VaultAddAccountKind.AddedAppleId:
                case IdeviceGui.Services.Security.VaultAddAccountKind.AddedAppleIdAndAutoDsid:
                case IdeviceGui.Services.Security.VaultAddAccountKind.AddedDsid:
                    addAccountToMine.IsEnabled = true;
                    addAccountToMine.ToolTip = Strings.Main_Menu_AddPackageAccountToMineToolTip;
                    break;
                case IdeviceGui.Services.Security.VaultAddAccountKind.AlreadyMine:
                    addAccountToMine.IsEnabled = false;
                    addAccountToMine.ToolTip = Strings.Main_Menu_AddPackageAccountAlreadyMine;
                    break;
                case IdeviceGui.Services.Security.VaultAddAccountKind.DecryptFailed:
                    addAccountToMine.IsEnabled = false;
                    addAccountToMine.ToolTip = Strings.Settings_Security_VaultDecryptWarning;
                    break;
                default:
                    addAccountToMine.IsEnabled = false;
                    addAccountToMine.ToolTip = Strings.Main_Menu_AddPackageAccountNoRecord;
                    break;
            }
        }
        if (!isGroupRow)
        {
            joinGroup.Items.Clear();
            foreach (var option in _vm.GroupFilterOptions.Skip(1))
            {
                var name = option.Name;
                var item = new MenuItem { Header = name };
                item.Click += (_, _) => _vm.AddSelectedToGroup(name);
                joinGroup.Items.Add(item);
            }
            if (joinGroup.Items.Count == 0)
                joinGroup.Items.Add(new MenuItem { Header = Strings.Main_Menu_NoGroups, IsEnabled = false });
            removeGroup.IsEnabled =
                !IsAllGroupActive() &&
                hasFileRow;
        }
        NormalizeMenuSeparators(menu);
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
        if (row is null || row.IsGroup || _vm is null) return;
        ConfirmAndForceInstall(row);
    }

    private void OnAddPackageAccountToMyVaultClick(object sender, RoutedEventArgs e)
    {
        var row = ContextRow;
        if (row is null || row.IsGroup || _vm is null) return;
        _vm.AddPackageAccountToMyVault(row);
    }

    private void ConfirmAndForceInstall(LibraryRow row)
    {
        if (_vm is null || _vm.SelectedDevice is not { } queue) return;
        var confirm = AppDialog.Show(
            this,
            Strings.Format(nameof(Strings.Main_Confirm_ForceInstallFormat), queue.Device.ShortName, row.Name),
            Strings.Main_Confirm_ActionTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
            _vm.ForceInstallToCurrentDevice(row);
    }

    private void ConfirmAndRemoveFromActiveGroup()
    {
        if (_vm is null || IsAllGroupActive()) return;
        var count = _vm.IsMultiSelectMode ? _vm.MultiSelectedCount : (_vm.SelectedLibraryRow is { IsGroup: false } ? 1 : 0);
        if (count <= 0) return;
        var confirm = AppDialog.Show(
            this,
            Strings.Format(nameof(Strings.Main_Confirm_RemoveFromGroupFormat), _vm.ActiveGroupName, count),
            Strings.Main_Confirm_ActionTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
            _vm.RemoveSelectedFromActiveGroup();
    }

    private void ConfirmAndDeleteMissingRecords()
    {
        if (_vm is null) return;
        var confirm = AppDialog.Show(
            this,
            Strings.Main_Confirm_DeleteMissing,
            Strings.Main_Confirm_ActionTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
            SafeFireAndForget.RunHandler(() => _vm.DeleteMissingRecordsAsync(), "删除不存在文件的记录");
    }

    private void ConfirmAndUninstallDeviceApp(DeviceAppRow row)
    {
        if (_vm is null || _vm.SelectedDevice is not { } queue) return;
        var confirm = AppDialog.Show(
            this,
            Strings.Format(nameof(Strings.Main_Confirm_UninstallSingleFormat), queue.Device.ShortName, row.Name),
            Strings.Main_Confirm_ActionTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
            _vm.UninstallDeviceApp(row);
    }

    private void ConfirmAndUninstallSelectedDeviceApps()
    {
        if (_vm is null || _vm.SelectedDevice is not { } queue) return;
        var count = _vm.DeviceAppsSelectedCount;
        if (count <= 0) return;
        var confirm = AppDialog.Show(
            this,
            Strings.Format(nameof(Strings.Main_Confirm_UninstallBatchFormat), queue.Device.ShortName, count),
            Strings.Main_Confirm_ActionTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm == MessageBoxResult.Yes)
            _vm.UninstallSelectedDeviceApps();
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
                var result = await IdeviceShared.ShellFolderOpener.RevealAsync(path);
                if (!result.Ok && !result.SkippedBusy)
                {
                    _vm.ShowError(result.LowIntegrityBlocked
                        ? Strings.Format(nameof(Strings.Main_Status_OpenFilePathLowIntegrityFormat), path)
                        : Strings.Format(nameof(Strings.Main_Status_OpenFilePathFailedFormat), path));
                }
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

    /// <summary>「更多 ▾」按钮：首次点击时懒构建 ContextMenu，避免启动 BAML 实例化 12 个隐藏 MenuItem。</summary>
    private void OnMoreDeviceInfoClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        button.ContextMenu ??= BuildMoreDeviceContextMenu();
        var menu = button.ContextMenu;
        menu.PlacementTarget = button;
        menu.DataContext = DataContext;
        menu.IsOpen = true;
    }

    private ContextMenu BuildMoreDeviceContextMenu()
    {
        var menu = new ContextMenu { Placement = PlacementMode.Bottom };
        menu.PreviewKeyDown += OnContextMenuPreviewKeyDown;
        MenuItem BoundInfoItem(string path, RoutedEventHandler? click = null, string? tag = null)
        {
            var item = new MenuItem { IsEnabled = click is not null, Tag = tag };
            item.SetBinding(HeaderedItemsControl.HeaderProperty, new Binding(path));
            if (click is not null) item.Click += click;
            return item;
        }

        menu.Items.Add(BoundInfoItem("SelectedDevice.Device.UsageMenuText"));
        menu.Items.Add(BoundInfoItem("SelectedDevice.Device.HealthMenuText"));
        menu.Items.Add(BoundInfoItem("SelectedDevice.Device.ManufacturerMenuText"));
        menu.Items.Add(BoundInfoItem("SelectedDevice.Device.BatterySerialMenuText"));
        menu.Items.Add(new Separator());
        menu.Items.Add(BoundInfoItem("SelectedDevice.Device.EcidHexMenuText", OnCopyDeviceEcidHex, "H"));
        menu.Items.Add(BoundInfoItem("SelectedDevice.Device.EcidDecimalMenuText", OnCopyDeviceEcidDecimal, "E"));
        menu.Items.Add(BoundInfoItem("SelectedDevice.Device.SerialMenuText", OnCopyDeviceSerial, "S"));
        menu.Items.Add(BoundInfoItem("SelectedDevice.Device.UdidMenuText", OnCopyDeviceUdid, "U"));
        menu.Items.Add(BoundInfoItem("SelectedDevice.Device.ModelNumberMenuText", OnCopyDeviceModelNumber, "M"));
        menu.Items.Add(BoundInfoItem("SelectedDevice.Device.HardwareModelMenuText", OnCopyDeviceHardwareModel, "W"));
        menu.Items.Add(new Separator());
        var checkEnvItem = new MenuItem
        {
            Header = Strings.DeviceInfo_Menu_CheckEnvironment,
            Tag = "V",
        };
        checkEnvItem.SetBinding(IsEnabledProperty, new Binding("SelectedDevice.CanCheckEnvironment") { FallbackValue = false });
        checkEnvItem.Click += OnCheckDeviceEnvironmentClick;
        menu.Items.Add(checkEnvItem);

        var envStatusItem = new MenuItem { IsEnabled = false };
        envStatusItem.SetBinding(HeaderedItemsControl.HeaderProperty, new Binding("SelectedDevice.EnvironmentStatusMenuText"));
        envStatusItem.SetBinding(VisibilityProperty, new Binding("SelectedDevice.HasEnvironmentStatus")
        {
            Converter = new BooleanToVisibilityConverter(),
            FallbackValue = Visibility.Collapsed,
        });
        menu.Items.Add(envStatusItem);
        MenuShortcutIcons.ApplyFromTags(menu);
        return menu;
    }

    private void OnCheckDeviceEnvironmentClick(object sender, RoutedEventArgs e)
    {
        if (_vm is not { SelectedDevice: { } device } vm) return;
        SafeFireAndForget.RunHandler(() => vm.CheckDeviceEnvironmentAsync(device), "检测设备环境");
    }

    private void OnLibraryModeContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not Button button || button.ContextMenu is not null) return;
        var menu = new ContextMenu();
        menu.PreviewKeyDown += OnContextMenuPreviewKeyDown;
        var small = new MenuItem { Header = Strings.Main_Library_RowHeightSmall, Tag = "S" };
        small.Click += OnRowHeightSmall;
        var medium = new MenuItem { Header = Strings.Main_Library_RowHeightMedium, Tag = "M" };
        medium.Click += OnRowHeightMedium;
        var large = new MenuItem { Header = Strings.Main_Library_RowHeightLarge, Tag = "L" };
        large.Click += OnRowHeightLarge;
        menu.Items.Add(small);
        menu.Items.Add(medium);
        menu.Items.Add(large);
        MenuShortcutIcons.ApplyFromTags(menu);
        button.ContextMenu = menu;
        // P2-16：WPF ContextMenuService 在 ContextMenuOpening 前已读取原 ContextMenu（null），
        // 仅赋值本次右键不会弹出；显式接管并打开，后续右键由已赋值的 ContextMenu 自动接管。
        e.Handled = true;
        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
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
        => SafeClipboard.TrySetText(text, maxAttempts: 2, verifyReadBack: true);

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

        if (!SafeClipboard.TrySetText(text, out var ex) && ex is not null)
            _vm.ShowError(Strings.Format(nameof(Strings.Main_Status_CopyFailedFormat), what, ex.GetType().Name, ex.Message));
    }

    private static T? FindAncestor<T>(DependencyObject? start) where T : DependencyObject
        => WpfTreeHelper.FindVisualParent<T>(start);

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

    private void UpdateFilterButtonIndicator()
    {
        if (_vm is null) return;
        // 用户要求：只要存在自定义筛选条件，圆点常亮（不随总开关勾选状态隐藏）
        var hasActive = _vm.CaptureAdvancedFilter().HasAnyActiveCondition();
        QuickFilterMenuHost.UpdateFilterButtonIndicator(
            AdvancedFilterButton,
            Strings.Main_Library_AdvancedFilterButton,
            hasActive,
            activeTag: null);
    }

    private void OnAdvancedFilterClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        QuickFilterMenuHost.OpenAt(AdvancedFilterButton, BuildQuickFilterMenu(), UpdateFilterButtonIndicator);
    }

    private ContextMenu BuildQuickFilterMenu()
    {
        var menu = new ContextMenu();
        var snapshot = _vm!.CaptureAdvancedFilter();

        // 1. Independently active controls moved from toolbar into the filter menu
        var compatOptions = _vm.CompatFilterOptions
            .Select(opt => new QuickFilterOption<CompatFilterMode>(opt.Mode, opt.Label))
            .ToArray();
        QuickFilterMenuHost.AddSingleChoiceSubmenu(
            menu,
            Strings.Filter_Quick_CompatSection,
            Strings.Main_Library_CompatFilterToolTip,
            "K",
            compatOptions,
            _vm.CompatFilterMode,
            captured =>
            {
                _vm.CompatFilterMode = captured;
                UpdateFilterButtonIndicator();
            });

        var bundleOptions = _vm.BundleDisplayOptions
            .Select(opt => new QuickFilterOption<LibraryBundleDisplayMode>(opt.Mode, opt.Label))
            .ToArray();
        QuickFilterMenuHost.AddSingleChoiceSubmenu(
            menu,
            Strings.Filter_Quick_BundleModeSection,
            Strings.Main_Library_BundleModeToolTip,
            "B",
            bundleOptions,
            _vm.LibraryBundleDisplayMode,
            captured =>
            {
                _vm.LibraryBundleDisplayMode = captured;
                UpdateFilterButtonIndicator();
            });

        menu.Items.Add(new Separator());

        if (!snapshot.Enabled && snapshot.HasAnyActiveCondition())
            QuickFilterMenuHost.AddMasterSwitchOffNotice(menu, Strings.Filter_Quick_MasterSwitchOff);

        int? ToggleMultiSelect(AdvancedFilterColumn column, string value, bool isChecked)
        {
            var next = _vm!.CaptureAdvancedFilter();
            if (!next.ToggleQuickSelected(column, value, isChecked))
                return null;
            _vm.ApplyAdvancedFilter(next);
            return next.GetQuickSelected(column).Count;
        }

        var selectedRoots = snapshot.GetQuickSelected(AdvancedFilterColumn.ScanRoot);
        var rootOptions = _vm.GetScanRootFilterOptions(selectedRoots);
        if (rootOptions.Length > 0 || snapshot.IsQuickColumnInOtherGroup(AdvancedFilterColumn.ScanRoot))
        {
            QuickFilterMenuHost.AddMultiChoiceSubmenu(
                menu,
                Strings.Filter_Col_ScanRoot,
                "R",
                rootOptions,
                selectedRoots,
                snapshot.IsQuickColumnInOtherGroup(AdvancedFilterColumn.ScanRoot),
                Strings.Filter_Quick_ConfiguredInOtherGroup,
                (value, isChecked) => ToggleMultiSelect(AdvancedFilterColumn.ScanRoot, value, isChecked),
                StringComparer.Ordinal);
        }

        QuickFilterMenuHost.AddMultiChoiceSubmenu(
            menu,
            Strings.Main_Column_Origin,
            "O",
            AdvancedFilterWindow.GetOriginOptions(),
            snapshot.GetQuickSelected(AdvancedFilterColumn.Origin),
            snapshot.IsQuickColumnInOtherGroup(AdvancedFilterColumn.Origin),
            Strings.Filter_Quick_ConfiguredInOtherGroup,
            (value, isChecked) => ToggleMultiSelect(AdvancedFilterColumn.Origin, value, isChecked),
            StringComparer.Ordinal);

        QuickFilterMenuHost.AddMultiChoiceSubmenu(
            menu,
            Strings.Main_DeviceApps_ColCryptStatus,
            "E",
            AdvancedFilterWindow.GetCryptStatusOptions(),
            snapshot.GetQuickSelected(AdvancedFilterColumn.CryptStatus),
            snapshot.IsQuickColumnInOtherGroup(AdvancedFilterColumn.CryptStatus),
            Strings.Filter_Quick_ConfiguredInOtherGroup,
            (value, isChecked) => ToggleMultiSelect(AdvancedFilterColumn.CryptStatus, value, isChecked),
            StringComparer.Ordinal);

        QuickFilterMenuHost.AddMultiChoiceSubmenu(
            menu,
            Strings.Filter_Col_PurchaserAccountState,
            "P",
            AdvancedFilterWindow.GetPurchaserAccountStateOptions(),
            snapshot.GetQuickSelected(AdvancedFilterColumn.PurchaserAccountState),
            snapshot.IsQuickColumnInOtherGroup(AdvancedFilterColumn.PurchaserAccountState),
            Strings.Filter_Quick_ConfiguredInOtherGroup,
            (value, isChecked) => ToggleMultiSelect(AdvancedFilterColumn.PurchaserAccountState, value, isChecked),
            StringComparer.Ordinal);

        QuickFilterMenuHost.AddMultiChoiceSubmenu(
            menu,
            Strings.Main_Column_Arch,
            "A",
            AdvancedFilterWindow.GetArchOptions(),
            snapshot.GetQuickSelected(AdvancedFilterColumn.Arch),
            snapshot.IsQuickColumnInOtherGroup(AdvancedFilterColumn.Arch),
            Strings.Filter_Quick_ConfiguredInOtherGroup,
            (value, isChecked) => ToggleMultiSelect(AdvancedFilterColumn.Arch, value, isChecked),
            StringComparer.Ordinal);

        var familySub = BuildDeviceFamilyFilterSubmenu(
            snapshot.GetQuickDeviceFamily(),
            snapshot.IsQuickColumnInOtherGroup(AdvancedFilterColumn.DeviceFamily));
        familySub.Tag = "D";
        menu.Items.Add(familySub);

        QuickFilterMenuHost.AddMultiChoiceSubmenu(
            menu,
            Strings.Main_Column_State,
            "S",
            AdvancedFilterWindow.GetStateOptions(),
            snapshot.GetQuickSelected(AdvancedFilterColumn.State),
            snapshot.IsQuickColumnInOtherGroup(AdvancedFilterColumn.State),
            Strings.Filter_Quick_ConfiguredInOtherGroup,
            (value, isChecked) => ToggleMultiSelect(AdvancedFilterColumn.State, value, isChecked),
            StringComparer.Ordinal);

        menu.Items.Add(new Separator());

        var sizePresets = BuildStandardSizePresets();

        bool ApplySizeRange(AdvancedFilterColumn column, string min, string max, bool maxExclusive)
        {
            var next = _vm!.CaptureAdvancedFilter();
            if (!next.TrySetQuickSizeRange(column, min, max, out _, maxExclusive))
            {
                _vm.ShowError(Strings.Filter_Quick_InvalidSizeRange);
                return false;
            }
            _vm.ApplyAdvancedFilter(next);
            return true;
        }

        var (appMin, appMax) = snapshot.GetQuickSizeRange(AdvancedFilterColumn.AppSizeMb);
        QuickFilterMenuHost.AddSizeRangeSubmenu(
            menu,
            Strings.Main_Column_AppSize,
            "U",
            sizePresets,
            appMin,
            appMax,
            snapshot.GetQuickSizeMaxExclusive(AdvancedFilterColumn.AppSizeMb),
            snapshot.IsQuickColumnInOtherGroup(AdvancedFilterColumn.AppSizeMb),
            Strings.Filter_Quick_ConfiguredInOtherGroup,
            Strings.Filter_Quick_SizeMinHint,
            Strings.Filter_Quick_SizeMaxHint,
            Strings.Filter_Quick_SizeApply,
            (min, max, maxExclusive) => ApplySizeRange(AdvancedFilterColumn.AppSizeMb, min, max, maxExclusive));

        var (fileMin, fileMax) = snapshot.GetQuickSizeRange(AdvancedFilterColumn.FileSizeMb);
        QuickFilterMenuHost.AddSizeRangeSubmenu(
            menu,
            Strings.Main_Column_FileSize,
            "Z",
            sizePresets,
            fileMin,
            fileMax,
            snapshot.GetQuickSizeMaxExclusive(AdvancedFilterColumn.FileSizeMb),
            snapshot.IsQuickColumnInOtherGroup(AdvancedFilterColumn.FileSizeMb),
            Strings.Filter_Quick_ConfiguredInOtherGroup,
            Strings.Filter_Quick_SizeMinHint,
            Strings.Filter_Quick_SizeMaxHint,
            Strings.Filter_Quick_SizeApply,
            (min, max, maxExclusive) => ApplySizeRange(AdvancedFilterColumn.FileSizeMb, min, max, maxExclusive));

        menu.Items.Add(new Separator());

        QuickFilterMenuHost.AddClearAndAdvancedFooter(
            menu,
            Strings.Filter_Quick_Clear,
            snapshot.HasActiveQuickFilters(),
            () =>
            {
                var next = _vm!.CaptureAdvancedFilter();
                next.ClearQuickFilters();
                _vm.ApplyAdvancedFilter(next);
            },
            Strings.Filter_Quick_AdvancedDialog,
            OpenAdvancedFilterDialog);

        QuickFilterMenuHost.FinalizeMenu(menu, MenuShortcutIcons.ApplyFromTags);
        return menu;
    }

    private void OpenAdvancedFilterDialog()
    {
        if (_vm is null) return;
        var current = _vm.CaptureAdvancedFilter();
        var selectedRoots = current.Groups
            .SelectMany(g => g.Conditions)
            .Where(c => c.Column == AdvancedFilterColumn.ScanRoot)
            .SelectMany(c => c.Selected)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var rootOptions = _vm.GetScanRootFilterOptions(selectedRoots);
        var window = new AdvancedFilterWindow(current, state => _vm.ApplyAdvancedFilter(state), this, rootOptions);
        window.ShowDialog();
    }

    private MenuItem BuildDeviceFamilyFilterSubmenu(
        (string PhoneSide, string PadSide, DeviceFamilyMatchMode MatchMode) current,
        bool lockedInOtherGroup)
    {
        if (lockedInOtherGroup)
        {
            return new MenuItem
            {
                Header = $"{Strings.Main_Column_DeviceFamily} ({Strings.Filter_Quick_ConfiguredInOtherGroup})",
                IsEnabled = false,
            };
        }

        var active = !string.IsNullOrEmpty(current.PhoneSide) || !string.IsNullOrEmpty(current.PadSide);
        var parent = new MenuItem { Header = active ? $"{Strings.Main_Column_DeviceFamily} ●" : Strings.Main_Column_DeviceFamily };

        var phoneItems = new List<MenuItem>();
        var padItems = new List<MenuItem>();
        var presetOnlyPhone = new MenuItem { Header = Strings.Filter_Quick_DeviceOnlyPhone, IsCheckable = true };
        var presetOnlyPad = new MenuItem { Header = Strings.Filter_Quick_DeviceOnlyPad, IsCheckable = true };
        var presetUniversal = new MenuItem { Header = Strings.Filter_Quick_DeviceUniversal, IsCheckable = true };
        var modeContainsItem = new MenuItem { Header = Strings.Filter_Quick_DeviceModeContains, IsCheckable = true, StaysOpenOnClick = true };
        var modeExactItem = new MenuItem { Header = Strings.Filter_Quick_DeviceModeExact, IsCheckable = true, StaysOpenOnClick = true };
        var clearItem = new MenuItem { Header = Strings.Filter_Quick_DeviceClear };

        void SyncDeviceFamilyChecks()
        {
            var (phone, pad, mode) = _vm!.CaptureAdvancedFilter().GetQuickDeviceFamily();
            var isOnlyPhone = phone == AdvancedFilterCondition.DeviceFamilyAny && pad.Length == 0;
            var isOnlyPad = phone.Length == 0 && pad == AdvancedFilterCondition.DeviceFamilyAny;
            var isUniversal = phone == AdvancedFilterCondition.DeviceFamilyAny && pad == AdvancedFilterCondition.DeviceFamilyAny;

            presetOnlyPhone.IsChecked = isOnlyPhone;
            presetOnlyPad.IsChecked = isOnlyPad;
            presetUniversal.IsChecked = isUniversal;
            modeContainsItem.IsChecked = mode == DeviceFamilyMatchMode.Contains;
            modeExactItem.IsChecked = mode == DeviceFamilyMatchMode.Exact;

            foreach (var mi in phoneItems)
                mi.IsChecked = string.Equals(phone, mi.Tag as string ?? "", StringComparison.Ordinal);
            foreach (var mi in padItems)
                mi.IsChecked = string.Equals(pad, mi.Tag as string ?? "", StringComparison.Ordinal);

            var hasAny = phone.Length > 0 || pad.Length > 0;
            modeContainsItem.IsEnabled = hasAny;
            modeExactItem.IsEnabled = hasAny;
            parent.Header = hasAny ? $"{Strings.Main_Column_DeviceFamily} ●" : Strings.Main_Column_DeviceFamily;
            clearItem.IsEnabled = hasAny;
        }

        void ApplyFamily(string phone, string pad, DeviceFamilyMatchMode mode)
        {
            var next = _vm!.CaptureAdvancedFilter();
            if (!next.SetQuickDeviceFamily(phone, pad, mode)) return;
            _vm.ApplyAdvancedFilter(next);
            SyncDeviceFamilyChecks();
            UpdateFilterButtonIndicator();
        }

        void TogglePreset(string phone, string pad)
        {
            var cur = _vm!.CaptureAdvancedFilter().GetQuickDeviceFamily();
            if (cur.PhoneSide == phone && cur.PadSide == pad && cur.MatchMode == DeviceFamilyMatchMode.Exact)
                ApplyFamily("", "", DeviceFamilyMatchMode.Contains);
            else
                ApplyFamily(phone, pad, DeviceFamilyMatchMode.Exact);
        }

        presetOnlyPhone.Click += (_, _) => TogglePreset(AdvancedFilterCondition.DeviceFamilyAny, "");
        presetOnlyPad.Click += (_, _) => TogglePreset("", AdvancedFilterCondition.DeviceFamilyAny);
        presetUniversal.Click += (_, _) => TogglePreset(AdvancedFilterCondition.DeviceFamilyAny, AdvancedFilterCondition.DeviceFamilyAny);

        modeContainsItem.Click += (_, _) =>
        {
            var cur = _vm!.CaptureAdvancedFilter().GetQuickDeviceFamily();
            ApplyFamily(cur.PhoneSide, cur.PadSide, DeviceFamilyMatchMode.Contains);
        };
        modeExactItem.Click += (_, _) =>
        {
            var cur = _vm!.CaptureAdvancedFilter().GetQuickDeviceFamily();
            ApplyFamily(cur.PhoneSide, cur.PadSide, DeviceFamilyMatchMode.Exact);
        };

        var phoneMenu = new MenuItem { Header = Strings.Filter_Family_PhoneSide.Trim() };
        var padMenu = new MenuItem { Header = Strings.Filter_Family_PadSide.Trim() };

        foreach (var side in AdvancedFilterWindow.PhoneSides)
        {
            if (string.Equals(side, AdvancedFilterCondition.DeviceFamilyAny, StringComparison.Ordinal))
                continue;
            var captured = side;
            var item = new MenuItem
            {
                Header = string.IsNullOrEmpty(captured) ? Strings.Filter_Quick_DeviceNone : captured,
                Tag = captured,
                IsCheckable = true,
                StaysOpenOnClick = true,
            };
            item.Click += (_, _) =>
            {
                var cur = _vm!.CaptureAdvancedFilter().GetQuickDeviceFamily();
                var curPad = cur.PadSide == AdvancedFilterCondition.DeviceFamilyAny ? "" : cur.PadSide;
                var nextMode = cur.PhoneSide == AdvancedFilterCondition.DeviceFamilyAny || cur.PadSide == AdvancedFilterCondition.DeviceFamilyAny
                    ? DeviceFamilyMatchMode.Contains
                    : cur.MatchMode;
                ApplyFamily(captured, curPad, nextMode);
            };
            phoneItems.Add(item);
            phoneMenu.Items.Add(item);
        }

        foreach (var side in AdvancedFilterWindow.PadSides)
        {
            if (string.Equals(side, AdvancedFilterCondition.DeviceFamilyAny, StringComparison.Ordinal))
                continue;
            var captured = side;
            var item = new MenuItem
            {
                Header = string.IsNullOrEmpty(captured) ? Strings.Filter_Quick_DeviceNone : captured,
                Tag = captured,
                IsCheckable = true,
                StaysOpenOnClick = true,
            };
            item.Click += (_, _) =>
            {
                var cur = _vm!.CaptureAdvancedFilter().GetQuickDeviceFamily();
                var curPhone = cur.PhoneSide == AdvancedFilterCondition.DeviceFamilyAny ? "" : cur.PhoneSide;
                var nextMode = cur.PhoneSide == AdvancedFilterCondition.DeviceFamilyAny || cur.PadSide == AdvancedFilterCondition.DeviceFamilyAny
                    ? DeviceFamilyMatchMode.Contains
                    : cur.MatchMode;
                ApplyFamily(curPhone, captured, nextMode);
            };
            padItems.Add(item);
            padMenu.Items.Add(item);
        }

        clearItem.Click += (_, _) => ApplyFamily("", "", DeviceFamilyMatchMode.Contains);

        parent.Items.Add(presetOnlyPhone);
        parent.Items.Add(presetOnlyPad);
        parent.Items.Add(presetUniversal);
        parent.Items.Add(new Separator());
        parent.Items.Add(modeContainsItem);
        parent.Items.Add(modeExactItem);
        parent.Items.Add(new Separator());
        parent.Items.Add(phoneMenu);
        parent.Items.Add(padMenu);
        parent.Items.Add(new Separator());
        parent.Items.Add(clearItem);

        SyncDeviceFamilyChecks();
        return parent;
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

    // ── 添加扫描根 / 索引工具（2026-11-22，统一走 SatelliteLauncher + SatelliteCliArgs） ──
    private void LaunchSatelliteGui(
        string executableFileName,
        IReadOnlyList<string> arguments,
        string missingMessage,
        string launchFailedFormatKey,
        string dialogTitle)
        => SafeFireAndForget.RunHandler(
            () => LaunchSatelliteGuiAsync(executableFileName, arguments, missingMessage, launchFailedFormatKey, dialogTitle),
            $"启动 {executableFileName}");

    private async Task LaunchSatelliteGuiAsync(
        string executableFileName,
        IReadOnlyList<string> arguments,
        string missingMessage,
        string launchFailedFormatKey,
        string dialogTitle)
    {
        if (_vm is null || _closing) return;
        var result = await IdeviceShared.SatelliteLauncher.LaunchAsync(AppContext.BaseDirectory, executableFileName, arguments)
            .ConfigureAwait(true);
        if (_closing || _vm is null || result.Status == IdeviceShared.SatelliteLaunchStatus.Started) return;

        var message = result.Status == IdeviceShared.SatelliteLaunchStatus.MissingExecutable
            ? missingMessage
            : Strings.Format(launchFailedFormatKey, result.ErrorMessage ?? "Unknown error");
        _vm.ShowError(message);
        AppDialog.Show(this, message, dialogTitle, MessageBoxButton.OK, MessageBoxImage.Error);
    }

    private void OnOpenIndexClick(object sender, RoutedEventArgs e)
    {
        var args = IdeviceShared.SatelliteCliArgs.BuildCommonArgs(language: UiLanguage.CurrentLanguage);
        LaunchSatelliteGui(
            "IdeviceIndex.exe",
            args,
            Strings.Main_Index_MissingExe,
            nameof(Strings.Main_Index_LaunchFailedFormat),
            Strings.Main_Index_DialogTitle);
    }

    private void OnOpenCyDownloadClick(object sender, RoutedEventArgs e)
    {
        var dev = _vm?.SelectedDevice?.Device;
        var args = IdeviceShared.SatelliteCliArgs.BuildCommonArgs(
            language: UiLanguage.CurrentLanguage,
            iosVersion: dev?.Version,
            product: dev?.Product);
        LaunchSatelliteGui(
            "CyDownloadRefresh.exe",
            args,
            Strings.Main_CyDownload_MissingExe,
            nameof(Strings.Main_CyDownload_LaunchFailedFormat),
            Strings.Main_CyDownload_DialogTitle);
    }

    private void OnOpenIdeviceWebClick(object sender, RoutedEventArgs e)
    {
        var language = UiLanguage.CurrentLanguage;
        var allowOverride = AppPaths.AllowDataDirectoryOverride;
        var dataDirectory = AppPaths.DataDirectory;
        var writableRootDirectory = AppPaths.WritableRootDirectory;
        SafeFireAndForget.RunHandler(async () =>
        {
            if (_vm is null || _closing) return;
            var args = await Task.Run(() => BuildIdeviceWebArguments(
                language,
                allowOverride,
                dataDirectory,
                writableRootDirectory)).ConfigureAwait(true);
            if (_closing || _vm is null) return;
            await LaunchSatelliteGuiAsync(
                "IdeviceWeb.exe",
                args,
                Strings.Main_IdeviceWeb_MissingExe,
                nameof(Strings.Main_IdeviceWeb_LaunchFailedFormat),
                Strings.Main_IdeviceWeb_DialogTitle).ConfigureAwait(true);
        }, "启动 IdeviceWeb.exe");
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
                if (ShshStatusService.IsUnsupportedProductType(device?.Product))
                {
                    _vm.ShowStatus(Strings.Format(nameof(Strings.Main_Shsh_UnsupportedDeviceFormat), device!.ShortName), recordHistory: false);
                }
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
        _contextRow = null;
        if (_vm.IsMultiSelectMode)
        {
            LibraryGrid.SelectedItem = null;
            ClearArmedRow();
            _multiLibraryContextMenu = BuildInstallToMenu(includeSelectionActions: true);
            LibraryGrid.ContextMenu = _multiLibraryContextMenu;
        }
        else
        {
            LibraryGrid.ContextMenu = EnsureSingleLibraryContextMenu();
        }
    }

    private void OnInstallOptionsClick(object sender, RoutedEventArgs e)
        => OpenInstallToWindow();

    /// <summary>单选/多选右键共用「安装到…」项；仅保留各在线设备。</summary>
    private void PopulateInstallToItems(ItemsControl container)
    {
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
        menu.Items.Insert(0, optionsItem);
        if (menu.Items.Count > 1)
            menu.Items.Insert(1, new Separator());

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
                remove.Click += (_, _) => ConfirmAndRemoveFromActiveGroup();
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
        => ConfirmAndRemoveFromActiveGroup();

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
        => ConfirmAndDeleteMissingRecords();

    private void OnToggleMissingClick(object sender, RoutedEventArgs e) => _vm?.ToggleMissingFiles();

    private void OnSearchOptionsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button) return;
        button.ContextMenu ??= BuildSearchOptionsContextMenu();
        var menu = button.ContextMenu;
        menu.DataContext = DataContext;

        // 菜单里的勾选状态每次打开时按 VM 同步（模式项不走绑定，避免双向绑定打架）
        if (_modeContainsMenuItem is not null) _modeContainsMenuItem.IsChecked = _vm.SearchMatchMode == SearchMatchMode.Contains;
        if (_modePrefixMenuItem is not null) _modePrefixMenuItem.IsChecked = _vm.SearchMatchMode == SearchMatchMode.Prefix;
        if (_modeExactMenuItem is not null) _modeExactMenuItem.IsChecked = _vm.SearchMatchMode == SearchMatchMode.Exact;

        menu.PlacementTarget = button;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private ContextMenu BuildSearchOptionsContextMenu()
    {
        var menu = new ContextMenu();
        MenuItem ScopeItem(string header, string path)
        {
            var item = new MenuItem { Header = header, IsCheckable = true, StaysOpenOnClick = true };
            item.SetBinding(MenuItem.IsCheckedProperty, new Binding(path) { Mode = BindingMode.TwoWay });
            return item;
        }

        menu.Items.Add(ScopeItem(Strings.Main_Column_Name, "SearchScope.IsName"));
        menu.Items.Add(ScopeItem("BundleId", "SearchScope.IsBundleId"));
        menu.Items.Add(ScopeItem(Strings.Main_Library_SearchFieldFileName, "SearchScope.IsFileName"));
        menu.Items.Add(ScopeItem(Strings.Main_Column_Version, "SearchScope.IsVersion"));
        menu.Items.Add(ScopeItem(Strings.Main_Column_MinOs, "SearchScope.IsMinOs"));
        menu.Items.Add(ScopeItem(Strings.Main_Column_DeviceFamily, "SearchScope.IsDeviceFamily"));
        menu.Items.Add(ScopeItem(Strings.Main_Column_Origin, "SearchScope.IsOrigin"));
        menu.Items.Add(ScopeItem(Strings.Main_Column_Arch, "SearchScope.IsArch"));
        menu.Items.Add(ScopeItem(Strings.Main_Column_State, "SearchScope.IsState"));
        menu.Items.Add(ScopeItem(Strings.Main_Column_AppSize, "SearchScope.IsAppSize"));
        menu.Items.Add(ScopeItem(Strings.Main_Column_FileSize, "SearchScope.IsFileSize"));
        menu.Items.Add(ScopeItem(Strings.Main_Column_FilePath, "SearchScope.IsFilePath"));
        menu.Items.Add(ScopeItem(Strings.Main_Library_SearchFieldPurchaserAccount, "SearchScope.IsPurchaserAccount"));
        menu.Items.Add(new Separator());
        menu.Items.Add(new MenuItem { Header = Strings.Main_Search_MatchMode, IsEnabled = false });

        _modeContainsMenuItem = new MenuItem { Header = Strings.Main_Search_ModeContains, IsCheckable = true, StaysOpenOnClick = true };
        _modeContainsMenuItem.Click += OnSearchModeContains;
        _modePrefixMenuItem = new MenuItem { Header = Strings.Main_Search_ModePrefix, IsCheckable = true, StaysOpenOnClick = true };
        _modePrefixMenuItem.Click += OnSearchModePrefix;
        _modeExactMenuItem = new MenuItem { Header = Strings.Main_Search_ModeExact, IsCheckable = true, StaysOpenOnClick = true };
        _modeExactMenuItem.Click += OnSearchModeExact;

        menu.Items.Add(_modeContainsMenuItem);
        menu.Items.Add(_modePrefixMenuItem);
        menu.Items.Add(_modeExactMenuItem);
        return menu;
    }

    private void OnSearchModeContains(object sender, RoutedEventArgs e) => SetSearchMode(SearchMatchMode.Contains);

    private void OnSearchModePrefix(object sender, RoutedEventArgs e) => SetSearchMode(SearchMatchMode.Prefix);

    private void OnSearchModeExact(object sender, RoutedEventArgs e) => SetSearchMode(SearchMatchMode.Exact);

    private void SetSearchMode(SearchMatchMode mode)
    {
        if (_modeContainsMenuItem is not null && _modePrefixMenuItem is not null && _modeExactMenuItem is not null)
        {
            SearchOptionsMenuHelper.ApplyMatchModeSelection(
                _modeContainsMenuItem,
                _modePrefixMenuItem,
                _modeExactMenuItem,
                (TextSearchMatchMode)_vm.SearchMatchMode,
                (TextSearchMatchMode)mode,
                next => _vm.SetSearchMatchMode((SearchMatchMode)next));
        }
        else if (_vm.SearchMatchMode != mode)
        {
            _vm.SetSearchMatchMode(mode);
        }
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
        var measureC11 = PerfProbeLog.IsEnabled;
        var tC11 = measureC11 ? Stopwatch.GetTimestamp() : 0L;
        if (measureC11) Volatile.Write(ref _lastSearchInputTs, tC11);
        _vm.LibrarySearchText = SearchBox.Text;
        if (measureC11)
        {
            PerfProbeLog.WritePhase(
                "C11-SearchInput",
                $"len={SearchBox.Text.Length} rows={_vm.LibraryRows.Count} elapsed_us={PerfProbeLog.ElapsedUs(tC11, Stopwatch.GetTimestamp())}");
        }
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

        var measure = PerfProbeLog.IsEnabled;
        var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
        if (measure) Volatile.Write(ref _lastSortClickTs, t0);

        // 2026-11-01 用户定：第一次点该列按列默认方向（数值列降序 / 文本列升序），同列再点则反向
        var descending = LibraryPrefs.NextDescending(_vm.LibrarySort, field);

        // 审查 N1：先真正排序（写 _vm.LibrarySort），再同步 ▲/▼，否则箭头读的是旧方向
        _pendingJumpBucketIndex = -1;
        _vm.SetLibrarySort(field, descending);
        ApplySortIndicators();
        if (measure)
        {
            PerfProbeLog.WritePhase(
                "C10-SortClick",
                $"field={field} desc={(descending ? 1 : 0)} rows={_vm.LibraryRows.Count} elapsed_us={PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
        }
    }

    /// <summary>把 ▲/▼ 指示器同步到当前排序列（其余列清空）。</summary>
    private void ApplySortIndicators()
    {
        if (_vm is null) return;

        var sort = _vm.LibrarySort;
        foreach (var column in LibraryGrid.Columns)
        {
            if (!_columnKeys.TryGetValue(column, out var key)) continue;
            if (!Enum.TryParse<LibrarySortField>(ToSortField(key), out var field)) continue;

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
        ApplySortIndicators();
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
        var measure = PerfProbeLog.IsEnabled;
        var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
        _vm.LibraryRowHeight = value;
        ApplyIconColumnWidth();
        if (measure)
        {
            PerfProbeLog.WritePhase(
                "C2-RowHeight",
                $"height={value:F0} rows={_vm.LibraryRows.Count} elapsed_us={PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
        }
    }

    // ── 左侧「资料库 / 设备应用」切换（2026-11-06 最小原型） ────────────────

    private void OnLibraryModeClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || (!_vm.IsDeviceAppsMode && !_vm.Backups.IsActive)) return;
        _vm.Backups.IsActive = false;
        _vm.IsDeviceAppsMode = false;
        ApplyLeftMode();
    }

    private void OnDeviceAppsModeClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || (_vm.IsDeviceAppsMode && !_vm.Backups.IsActive)) return;
        _vm.Backups.IsActive = false;
        _vm.IsDeviceAppsMode = true;
        ApplyLeftMode();
    }

    private void OnBackupsModeClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || _vm.Backups.IsActive) return;
        _vm.IsDeviceAppsMode = false;
        _vm.Backups.IsActive = true;
        ApplyLeftMode();
    }

    private void OnDeviceAppsSubModeClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || !_vm.IsDeviceAppsMode || _vm.Backups.IsActive) return;
        _vm.SetDeviceFilesSubMode(false);
        ApplyLeftMode();
    }

    private void OnDeviceFilesSubModeClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || !_vm.IsDeviceAppsMode || _vm.Backups.IsActive) return;
        _vm.SetDeviceFilesSubMode(true);
        ApplyLeftMode();
    }

    private void OnToggleDeviceAppsMultiSelectClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        ClearDeviceAppArmed();
        _vm.ToggleDeviceAppsMultiSelectMode();
        if (_deviceAppsGrid is { } grid) grid.SelectedItem = null;
    }

    private void OnUninstallSelectedDeviceAppsClick(object sender, RoutedEventArgs e)
        => ConfirmAndUninstallSelectedDeviceApps();

    private void OnSelectAllDeviceAppsClick(object sender, RoutedEventArgs e)
        => _vm?.SelectAllDeviceApps();

    private void OnClearDeviceAppsSelectionClick(object sender, RoutedEventArgs e)
        => _vm?.ClearDeviceAppsSelection();

    private void OnInstallActiveGroupClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null || !_vm.IsCustomGroupSelected) return;
        SafeFireAndForget.RunHandler(() => RunGroupInstallFlowAsync(this, _vm, _vm.ActiveGroupName), "整组安装");
    }

    internal static async Task RunGroupInstallFlowAsync(Window owner, MainViewModel vm, string groupName)
    {
        var device = vm.SelectedDevice?.Device;
        if (device is null)
        {
            AppDialog.Show(owner, Strings.Group_Install_NoDevice, Strings.Main_Group_InstallAll, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var (_, available, missing) = vm.GetGroupInstallPreview(groupName);
        if (available == 0)
        {
            AppDialog.Show(owner, Strings.Group_Install_Empty, Strings.Main_Group_InstallAll, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirmMsg = Strings.Format(nameof(Strings.Group_Install_ConfirmFormat), groupName, available, device.ShortName, missing);
        var answer = AppDialog.ShowWithCheckbox(
            owner,
            confirmMsg,
            Strings.Main_Group_InstallAll,
            Strings.Group_Install_SkipInstalledSameVersion,
            defaultChecked: true,
            out var skipInstalledSameVersion,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.Yes) return;

        var (err, enqueued, skippedMissing, skippedInstalled, failed) = await vm.EnqueueGroupInstallAsync(groupName, skipInstalledSameVersion).ConfigureAwait(true);
        // 增-06：异步探盘期间用户可能关掉了分组管理窗，弹窗前检查 owner 可见/已加载，否则回退 MainWindow
        var dialogOwner = owner is { IsLoaded: true, IsVisible: true } ? owner : Application.Current?.MainWindow;
        if (err is not null)
        {
            if (dialogOwner is not null)
                AppDialog.Show(dialogOwner, err, Strings.Main_Group_InstallAll, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (dialogOwner is not null)
            AppDialog.Show(
                dialogOwner,
                Strings.Format(nameof(Strings.Group_Install_SummaryFormat), groupName, enqueued, skippedMissing, skippedInstalled, failed),
                Strings.Main_Group_InstallAll,
                MessageBoxButton.OK,
                MessageBoxImage.Information);
    }

    private void OnExportDeviceAppsToGroupClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        var device = _vm.SelectedDevice?.Device;
        if (device is null)
        {
            AppDialog.Show(this, Strings.Group_Export_NoDevice, Strings.Group_Export_Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var defaultName = $"{device.ShortName} - {DateTime.Now:yyyy-MM-dd}";
        var nameDialog = new GroupNameWindow(Strings.Group_Export_Title, defaultName) { Owner = this };
        if (nameDialog.ShowDialog() != true) return;

        var (err, exported, missing, missingNames) = _vm.ExportDeviceAppsToGroup(nameDialog.GroupName);
        if (err is not null)
        {
            AppDialog.Show(this, err, Strings.Group_Export_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var summary = Strings.Format(nameof(Strings.Group_Export_SummaryFormat), nameDialog.GroupName.Trim(), exported, missing);
        if (missing > 0)
        {
            summary += Environment.NewLine + Environment.NewLine + Strings.Group_Export_MissingListHeader + Environment.NewLine;
            summary += string.Join(Environment.NewLine, missingNames.Take(10).Select(n => "  • " + n));
            if (missingNames.Count > 10)
                summary += Environment.NewLine + Strings.Format(nameof(Strings.Group_Export_MoreSuffixFormat), missingNames.Count - 10);
        }

        AppDialog.Show(this, summary, Strings.Group_Export_Title, MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void OnStopAndSaveScanClick(object sender, RoutedEventArgs e)
        => _vm?.RequestStopAndSaveScan();

    /// <summary>P1-02：首次切换到设备应用模式时才从 DataTemplate 实例化 DeviceAppsGrid 并挂载到宿主。</summary>
    private DataGrid? EnsureDeviceAppsGridCreated()
    {
        if (_deviceAppsGrid is not null) return _deviceAppsGrid;
        if (TryFindResource("DeviceAppsGridTemplate") is not DataTemplate template) return null;

        var measure = PerfProbeLog.IsEnabled;
        var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
        var grid = (DataGrid)template.LoadContent();
        // DataTemplate.LoadContent 脱离模板上下文时不会立即激活模板内的 DataContext 绑定；
        // 这里显式绑定到 MainViewModel，保证懒创建后 RowHeight / ItemsSource 与原先内联 DataGrid 语义一致。
        if (_vm is { } vm)
        {
            grid.DataContext = vm;
            grid.SetBinding(DataGrid.RowHeightProperty, new Binding(nameof(MainViewModel.LibraryRowHeight)) { Source = vm });
            grid.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(MainViewModel.DeviceApps)) { Source = vm });
        }
        grid.Visibility = Visibility.Collapsed;
        DeviceAppsHost.Content = grid;
        _deviceAppsGrid = grid;
        _deviceAppsScrollViewer = null;
        RegisterName("DeviceAppsGrid", grid);
        if (_vm is not null)
        {
            var vis = _vm.ShowHorizontalScrollBar ? ScrollBarVisibility.Auto : ScrollBarVisibility.Hidden;
            ScrollViewer.SetHorizontalScrollBarVisibility(grid, vis);
        }
        grid.IsEnabledChanged += OnDeviceAppsGridIsEnabledChanged;
        grid.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnDeviceAppsThumbDragStarted), handledEventsToo: true);
        grid.AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler(OnDeviceAppsScrollThumbDragDelta), handledEventsToo: true);
        grid.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnDeviceAppsThumbDragCompleted), handledEventsToo: true);
        ApplyHighPerformanceScrollingPolicy();
        ApplyIconColumnWidth();
        if (measure)
        {
            PerfProbeLog.WritePhase(
                "B2-LazyDeviceAppsGrid",
                $"elapsed_us={PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())} columns={grid.Columns.Count}");
        }
        return grid;
    }

    /// <summary>P1-02：首次切换到备份模式时才实例化 AppBackupView 并挂载到宿主。</summary>
    private AppBackupView? EnsureBackupsViewCreated()
    {
        if (_backupsView is not null) return _backupsView;
        if (_vm is null) return null;

        var measure = PerfProbeLog.IsEnabled;
        var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
        var view = new AppBackupView
        {
            Name = "BackupsView",
            DataContext = _vm.Backups,
            Visibility = Visibility.Collapsed,
        };
        BackupsHost.Content = view;
        _backupsView = view;
        RegisterName("BackupsView", view);
        if (measure)
        {
            PerfProbeLog.WritePhase(
                "B2-LazyBackupsView",
                $"elapsed_us={PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
        }
        return view;
    }

    /// <summary>P1-02：首次切换到「此设备 / 文件」子模式时才实例化 DeviceFilesView 并挂载到宿主。</summary>
    private DeviceFilesView? EnsureDeviceFilesViewCreated()
    {
        if (_deviceFilesView is not null) return _deviceFilesView;
        if (_vm is null) return null;

        var measure = PerfProbeLog.IsEnabled;
        var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
        var view = new DeviceFilesView
        {
            Name = "DeviceFilesView",
            DataContext = _vm.DeviceFiles,
            Visibility = Visibility.Collapsed,
        };
        DeviceFilesHost.Content = view;
        _deviceFilesView = view;
        RegisterName("DeviceFilesView", view);
        if (measure)
        {
            PerfProbeLog.WritePhase(
                "B2-LazyDeviceFilesView",
                $"elapsed_us={PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
        }
        return view;
    }

    private void ApplyLeftMode()
    {
        var backupsMode = _vm?.Backups.IsActive == true;
        var deviceMode = !backupsMode && _vm?.IsDeviceAppsMode == true;
        var deviceFilesMode = deviceMode && _vm?.IsDeviceFilesSubMode == true;
        var deviceAppsMode = deviceMode && !deviceFilesMode;
        var libraryMode = !backupsMode && !deviceMode;
        LibraryModeButton.Tag = libraryMode ? "Active" : null;
        DeviceAppsModeButton.Tag = deviceMode ? "Active" : null;
        BackupsModeButton.Tag = backupsMode ? "Active" : null;
        var libraryControls = libraryMode ? Visibility.Visible : Visibility.Collapsed;
        LibrarySearchBorder.Visibility = libraryControls;
        AdvancedFilterGroupBorder.Visibility = libraryControls;
        AdvancedFilterToggle.Visibility = libraryControls;
        AdvancedFilterButton.Visibility = libraryControls;
        LibraryCountBadge.Visibility = libraryControls;
        LibraryCount.Visibility = libraryControls;
        MultiSelectButton.Visibility = libraryControls;
        GroupFilterCombo.Visibility = libraryControls;
        DeviceSubModeGroupBorder.Visibility = deviceMode ? Visibility.Visible : Visibility.Collapsed;
        DeviceAppsSubModeButton.Tag = deviceAppsMode ? "Active" : null;
        DeviceFilesSubModeButton.Tag = deviceFilesMode ? "Active" : null;
        var deviceAppsControls = deviceAppsMode ? Visibility.Visible : Visibility.Collapsed;
        DeviceAppsMultiSelectButton.Visibility = deviceAppsControls;
        ExportDeviceAppsToGroupButton.Visibility = deviceAppsControls;
        DeviceAppsCountBadge.Visibility = deviceAppsControls;
        var backupControls = backupsMode ? Visibility.Visible : Visibility.Collapsed;
        BackupsAdvancedFilterGroupBorder.Visibility = backupControls;
        BackupsSearchBorder.Visibility = backupControls;
        BackupsCountBadge.Visibility = backupControls;
        if (backupsMode)
            UpdateBackupsFilterButtonIndicator();
        JumpBar.Visibility = (backupsMode || deviceFilesMode) ? Visibility.Collapsed : Visibility.Visible;
        LibraryToolbar.InvalidateMeasure();
        LibraryGrid.Visibility = libraryMode ? Visibility.Visible : Visibility.Collapsed;
        // P1-02：首次进入设备应用 / 设备文件 / 备份模式时才创建并挂载对应视图。
        var deviceGrid = deviceAppsMode ? EnsureDeviceAppsGridCreated() : _deviceAppsGrid;
        var deviceFilesView = deviceFilesMode ? EnsureDeviceFilesViewCreated() : _deviceFilesView;
        var backupsView = backupsMode ? EnsureBackupsViewCreated() : _backupsView;
        DeviceAppsHost.Visibility = deviceAppsMode ? Visibility.Visible : Visibility.Collapsed;
        if (deviceGrid is not null)
            deviceGrid.Visibility = deviceAppsMode ? Visibility.Visible : Visibility.Collapsed;
        DeviceFilesHost.Visibility = deviceFilesMode ? Visibility.Visible : Visibility.Collapsed;
        if (deviceFilesView is not null)
            deviceFilesView.Visibility = deviceFilesMode ? Visibility.Visible : Visibility.Collapsed;
        BackupsHost.Visibility = backupsMode ? Visibility.Visible : Visibility.Collapsed;
        if (backupsView is not null)
            backupsView.Visibility = backupsMode ? Visibility.Visible : Visibility.Collapsed;
        if (deviceFilesMode || _deviceFilesView is not null)
            _vm?.DeviceFiles.SetViewActive(deviceFilesMode);
        ResetLibraryDragState();
        ResetDeviceAppDragState();
        ClearLibraryContextMenu();
        if (!libraryMode)
        {
            _pendingJumpBucketIndex = -1;
        }
        if (!deviceAppsMode)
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
        if (_vm is null || _deviceAppsGrid is not { } grid) return;
        var row = FindDataContext<DeviceAppRow>(e.OriginalSource);
        if (row is null) return;

        // 设备应用页多选：与资料库同样的拖动范围选择；未拖动时在 MouseUp 才切换选中。
        if (_vm.IsDeviceAppsMultiSelectMode)
        {
            if (MultiSelectInputHelper.IsShiftClick(Keyboard.Modifiers))
            {
                ClearDeviceAppArmed();
                grid.SelectedItem = null;
                _vm.EnterDeviceAppsMultiSelectRange(_deviceAppsLastAnchor ?? grid.SelectedItem as DeviceAppRow, row);
                _deviceAppsLastAnchor = row;
                RefreshDeviceAppsSelectionBindings();
                e.Handled = true;
                return;
            }
            ClearDeviceAppArmed();
            grid.SelectedItem = null;
            _deviceAppDragCandidate = row;
            _lastDeviceAppDragRow = null;
            _deviceAppDragStartPoint = e.GetPosition(grid);
            _deviceAppDragMoved = false;
            _deviceAppsLastAnchor = row;
            grid.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (MultiSelectInputHelper.IsCtrlClick(Keyboard.Modifiers))
        {
            ClearDeviceAppArmed();
            var previous = grid.SelectedItem as DeviceAppRow;
            grid.SelectedItem = null;
            _vm.EnterDeviceAppsMultiSelectWithPair(previous, row);
            _deviceAppsLastAnchor = row;
            RefreshDeviceAppsSelectionBindings();
            e.Handled = true;
            return;
        }

        if (MultiSelectInputHelper.IsShiftClick(Keyboard.Modifiers))
        {
            ClearDeviceAppArmed();
            var previous = grid.SelectedItem as DeviceAppRow ?? _deviceAppsLastAnchor;
            grid.SelectedItem = null;
            _vm.EnterDeviceAppsMultiSelectRange(previous, row);
            _deviceAppsLastAnchor = row;
            RefreshDeviceAppsSelectionBindings();
            e.Handled = true;
            return;
        }

        _deviceAppsLastAnchor = row;
        var now = Environment.TickCount64;
        if (ReferenceEquals(row, _deviceAppArmed) && DoubleClickState.IsSecondClick(_deviceAppArmedAtMs, now))
        {
            ClearDeviceAppArmed();
            ConfirmAndUninstallDeviceApp(row);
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
        if (_vm is null || _deviceAppsGrid is not { } grid) return;
        var rowContainer = FindAncestor<DataGridRow>(e.OriginalSource as DependencyObject);
        var row = rowContainer?.Item as DeviceAppRow;
        if (row is null)
        {
            if (grid.ContextMenu is { } openMenu) openMenu.IsOpen = false;
            grid.ContextMenu = null;
            e.Handled = true;
            return;
        }

        // 与资料库右键手感统一：按下仅更新选中态并挂上菜单，由 WPF 在右键抬起时于指针处弹出。
        if (_vm.IsDeviceAppsMultiSelectMode)
        {
            if (!row.IsMultiSelected)
            {
                _vm.ToggleDeviceAppMultiSelect(row);
                RefreshDeviceAppsSelectionBindings();
            }
        }
        else if (rowContainer is not null && !rowContainer.IsSelected)
        {
            grid.SelectedItem = row;
        }

        grid.ContextMenu = BuildDeviceAppsContextMenu(row);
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
        single.Click += (_, _) => ConfirmAndUninstallDeviceApp(row);
        menu.Items.Add(single);

        var backupItem = new MenuItem
        {
            Header = Strings.Main_DeviceApps_MenuBackupData,
            Tag = "B",
        };
        backupItem.Click += (_, _) => OnBackupDeviceAppClick(row);
        menu.Items.Add(backupItem);

        var extractItem = new MenuItem
        {
            Header = Strings.Main_DeviceApps_MenuExtractIpa,
            Tag = "E",
        };
        extractItem.Click += (_, _) => OnExtractDeviceAppIpaClick(row);
        menu.Items.Add(extractItem);

        menu.Items.Add(new Separator());
        var copyParent = new MenuItem
        {
            Header = Strings.Main_Menu_Copy,
            Tag = "C",
        };
        var copyBundleId = new MenuItem { Header = Strings.Main_Menu_CopyBundleId, Tag = "B" };
        copyBundleId.Click += (_, _) => CopySilently(row.BundleId);
        var copyName = new MenuItem { Header = Strings.Main_Menu_CopyName, Tag = "N" };
        copyName.Click += (_, _) => CopySilently(row.Name);
        var copyVersion = new MenuItem { Header = Strings.Main_Menu_CopyVersion, Tag = "V" };
        copyVersion.Click += (_, _) => CopySilently(row.VersionText);
        var copyRow = new MenuItem { Header = Strings.Main_Menu_CopyRow, Tag = "R" };
        copyRow.Click += (_, _) => CopySilently($"{row.Name}\t{row.BundleId}\t{row.VersionText}");
        copyParent.Items.Add(copyBundleId);
        copyParent.Items.Add(copyName);
        copyParent.Items.Add(copyVersion);
        copyParent.Items.Add(new Separator());
        copyParent.Items.Add(copyRow);
        menu.Items.Add(copyParent);

        if (_vm?.IsDeviceAppsMultiSelectMode == true)
        {
            var selected = _vm.DeviceAppsSelectedCount;
            var batch = new MenuItem
            {
                Header = Strings.Format(nameof(Strings.Main_DeviceApps_MenuUninstallSelectedFormat), selected),
                Tag = "D",
                IsEnabled = selected > 0,
            };
            batch.Click += (_, _) => ConfirmAndUninstallSelectedDeviceApps();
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

    private void OnBackupDeviceAppClick(DeviceAppRow row)
    {
        var device = _vm?.SelectedDevice?.Device;
        if (_vm is null || device is null)
        {
            AppDialog.Show(this, Strings.Backups_Error_NoDevice, Strings.Backups_Dialog_BackupTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var message = Strings.Format(nameof(Strings.Backups_Dialog_BackupBodyFormat), row.Name, row.BundleId, device.ShortName);
        var answer = AppDialog.ShowWithCheckbox(
            this,
            message,
            Strings.Backups_Dialog_BackupTitle,
            Strings.Backups_Dialog_IncludeCaches,
            defaultChecked: false,
            out var includeCaches,
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK) return;

        SafeFireAndForget.RunHandler(() => _vm.Backups.BackupAppAsync(device, row, includeCaches), "备份应用数据");
    }

    private void OnExtractDeviceAppIpaClick(DeviceAppRow row)
    {
        var device = _vm?.SelectedDevice?.Device;
        if (_vm is null || device is null)
        {
            AppDialog.Show(this, Strings.Backups_Error_NoDevice, Strings.Main_DeviceApps_MenuExtractIpa, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        SafeFireAndForget.RunHandler(() => _vm.Backups.ExtractIpaAsync(device, row), "提取 IPA");
    }

    private void RefreshDeviceAppsSelectionBindings()
    {
        // 属性通知由 VM 发出；这里只清掉 DataGrid 的系统选中态，避免蓝底与自绘蓝底叠在一起。
        if (_deviceAppsGrid is { } grid) grid.SelectedItem = null;
    }

    private void OnDeviceAppsPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_deviceAppDragCandidate is null || e.LeftButton != MouseButtonState.Pressed || _vm is null) return;
        if (_deviceAppsGrid is not { } grid) return;
        var pos = e.GetPosition(grid);
        if (!_deviceAppDragMoved)
        {
            if (Math.Abs(pos.X - _deviceAppDragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pos.Y - _deviceAppDragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            if (!_vm.BeginDeviceAppDragSelection(_deviceAppDragCandidate))
            {
                ResetDeviceAppDragState();
                return;
            }
            _deviceAppDragMoved = true;
        }

        var current = FindRowAtPoint(grid, pos)?.Item as DeviceAppRow;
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
        ResetDeviceAppDragState();
        if (candidate is null || _vm is null) return;
        if (!moved) _vm.ToggleDeviceAppMultiSelect(candidate);
        if (_deviceAppsGrid is { } grid) grid.SelectedItem = null;
        e.Handled = true;
    }

    private void OnDeviceAppsLostMouseCapture(object sender, MouseEventArgs e)
    {
        _deviceAppDragCandidate = null;
        _lastDeviceAppDragRow = null;
        _deviceAppDragMoved = false;
    }

    private void ResetDeviceAppDragState()
    {
        _deviceAppDragCandidate = null;
        _lastDeviceAppDragRow = null;
        _deviceAppDragMoved = false;
        if (_deviceAppsGrid is { IsMouseCaptured: true } grid) grid.ReleaseMouseCapture();
    }

    private void ResetLibraryDragState()
    {
        _dragCandidateRow = null;
        _lastDragRow = null;
        _dragMoved = false;
        if (LibraryGrid.IsMouseCaptured) LibraryGrid.ReleaseMouseCapture();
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
                var measureC9 = PerfProbeLog.IsEnabled;
                var tC9 = measureC9 ? Stopwatch.GetTimestamp() : 0L;
                _vm.ToggleLibraryGroup(row);
                IdeviceShared.ThemeEffects.SyncHoverAfterLayout(LibraryGrid);
                if (measureC9)
                {
                    PerfFrameProbe.MeasureToNextFrame(
                        Dispatcher,
                        "group-toggle-e2e",
                        "C9-GroupToggle-E2E",
                        tC9,
                        $"rows={_vm.LibraryRows.Count}");
                }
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
            if (MultiSelectInputHelper.IsShiftClick(Keyboard.Modifiers))
            {
                ClearArmedRow();
                LibraryGrid.SelectedItem = null;
                _vm.EnterLibraryMultiSelectRange(_libraryMultiSelectAnchor ?? _vm.SelectedLibraryRow, row);
                _libraryMultiSelectAnchor = row;
                e.Handled = true;
                return;
            }
            ClearArmedRow();
            LibraryGrid.SelectedItem = null;
            _dragCandidateRow = row;
            _lastDragRow = null;
            _dragStartPoint = e.GetPosition(LibraryGrid);
            _dragMoved = false;
            _libraryMultiSelectAnchor = row;
            LibraryGrid.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (MultiSelectInputHelper.IsCtrlClick(Keyboard.Modifiers))
        {
            ClearArmedRow();
            var previous = _vm.SelectedLibraryRow ?? LibraryGrid.SelectedItem as LibraryRow;
            LibraryGrid.SelectedItem = null;
            _vm.EnterLibraryMultiSelectWithPair(previous, row);
            _libraryMultiSelectAnchor = row;
            ApplyMultiSelectMode();
            e.Handled = true;
            return;
        }

        if (MultiSelectInputHelper.IsShiftClick(Keyboard.Modifiers))
        {
            ClearArmedRow();
            var previous = _vm.SelectedLibraryRow ?? LibraryGrid.SelectedItem as LibraryRow ?? _libraryMultiSelectAnchor;
            LibraryGrid.SelectedItem = null;
            _vm.EnterLibraryMultiSelectRange(previous, row);
            _libraryMultiSelectAnchor = row;
            ApplyMultiSelectMode();
            e.Handled = true;
            return;
        }

        _libraryMultiSelectAnchor = row;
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

    private void OnWindowPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm?.SelectedDevice is not { SelectedJob: not null } device) return;
        if (e.OriginalSource is not DependencyObject source) return;
        if (IsDescendantOfElement(source, QueueGroupBox)) return;

        device.SelectedJob = null;
    }

    private static bool IsDescendantOfElement(DependencyObject? source, DependencyObject ancestor)
    {
        var current = source;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor)) return true;
            DependencyObject? parent = null;
            if (current is Visual || current is System.Windows.Media.Media3D.Visual3D)
                parent = VisualTreeHelper.GetParent(current);
            current = parent ?? LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    private void OnQueuePreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_vm?.SelectedDevice is not { } device) return;

        // 命中 ListBoxItem 的 DataContext（JobViewModel）
        var current = e.OriginalSource as DependencyObject;
        while (current is not null and not ListBoxItem)
            current = VisualTreeHelper.GetParent(current);
        if ((current as ListBoxItem)?.DataContext is not JobViewModel job)
        {
            device.SelectedJob = null;
            return;
        }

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

    private UpdaterStateSnapshot? _latestUpdateState;

    internal void UpdateCachedUpdateState(UpdaterStateSnapshot state)
        => _latestUpdateState = state;

    private async Task RunStartupUpdateCheckAsync()
    {
        if (MsixRuntime.IsStoreMode)
            return;

        try
        {
            var resp = await UpdaterClient.AutoCheckAsync(ct: _windowCts.Token);
            if (_closing || !resp.Ok || resp.State is null)
                return;

            _latestUpdateState = resp.State;
            var result = resp.State.LastResult;
            if (resp.State.Triggered &&
                result is { Ok: true, IsUpdateAvailable: true } &&
                !string.IsNullOrWhiteSpace(result.LatestVersion))
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_closing) return;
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
            // 启动自动检查更新异常必须全量兜底，绝不影响主流程
        }
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        if (!_vm.TryBeginOpenSettings()) return;

        try
        {
            var window = new SettingsWindow(_vm, this, _latestUpdateState) { Owner = this };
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

    private ContextMenu? BuildDeviceTabContextMenu(object item)
    {
        if (_vm is null || item is not DeviceQueueViewModel queueVm)
            return null;

        var device = queueVm.Device;
        var udid = device.Udid;
        var displayName = string.IsNullOrWhiteSpace(device.Name) ? udid : device.Name;
        var isOnline = queueVm.IsOnline;
        var menu = new ContextMenu();

        MenuItem AddPowerItem(string header, bool requiresOnline, Action onClick)
        {
            var mi = new MenuItem
            {
                Header = header,
                IsEnabled = !requiresOnline || isOnline,
            };
            if (requiresOnline && !isOnline)
            {
                mi.ToolTip = Strings.DeviceTab_OfflineActionDisabled;
                ToolTipService.SetShowOnDisabled(mi, true);
            }
            mi.Click += (_, _) => onClick();
            menu.Items.Add(mi);
            return mi;
        }

        AddPowerItem(Strings.DeviceTab_Restart, requiresOnline: true, () =>
        {
            var confirm = AppDialog.Show(
                this,
                Strings.Format(nameof(Strings.DeviceTab_ConfirmRestart), displayName),
                Strings.DeviceTab_Restart,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            _ = SafeFireAndForget.Run(
                () => _vm.ExecuteDevicePowerActionAsync(udid, displayName, Strings.DeviceTab_Restart, DevicePowerService.RestartAsync),
                "重启设备");
        });

        AddPowerItem(Strings.DeviceTab_Shutdown, requiresOnline: true, () =>
        {
            var confirm = AppDialog.Show(
                this,
                Strings.Format(nameof(Strings.DeviceTab_ConfirmShutdown), displayName),
                Strings.DeviceTab_Shutdown,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
            _ = SafeFireAndForget.Run(
                () => _vm.ExecuteDevicePowerActionAsync(udid, displayName, Strings.DeviceTab_Shutdown, DevicePowerService.ShutdownAsync),
                "关机设备");
        });

        AddPowerItem(Strings.DeviceTab_Sleep, requiresOnline: true, () =>
        {
            _ = SafeFireAndForget.Run(
                () => _vm.ExecuteDevicePowerActionAsync(udid, displayName, Strings.DeviceTab_Sleep, DevicePowerService.SleepAsync),
                "休眠设备");
        });

        AddPowerItem(Strings.DeviceTab_Rename, requiresOnline: true, () =>
        {
            var newName = ShowRenameDeviceDialog(device.Name);
            if (string.IsNullOrWhiteSpace(newName)) return;
            var trimmed = newName.Trim();
            _ = SafeFireAndForget.Run(
                () => _vm.ExecuteDevicePowerActionAsync(
                    udid,
                    displayName,
                    Strings.DeviceTab_Rename,
                    (toolDir, id, ct) => DevicePowerService.RenameAsync(toolDir, id, trimmed, ct),
                    renameTo: trimmed),
                "重命名设备");
        });

        AddPowerItem(Strings.DeviceTab_OpenSsh, requiresOnline: true, () =>
        {
            _ = SafeFireAndForget.Run(
                () => _vm.OpenSshTerminalAsync(udid, displayName),
                "打开 SSH 终端");
        });

        menu.Items.Add(new Separator());

        var fullBackupItem = new MenuItem
        {
            Header = Strings.Backups_Toolbar_FullBackup,
            IsEnabled = isOnline && !_vm.Backups.IsBusy,
            ToolTip = isOnline ? Strings.Backups_Toolbar_FullBackupToolTip : Strings.DeviceTab_OfflineActionDisabled,
        };
        if (!isOnline) ToolTipService.SetShowOnDisabled(fullBackupItem, true);
        fullBackupItem.Click += (_, _) =>
            SafeFireAndForget.RunHandler(() => AppBackupView.RunFullBackupFlowAsync(this, _vm.Backups, device), "全量备份设备应用");
        menu.Items.Add(fullBackupItem);

        menu.Items.Add(new Separator());

        var copyUdid = new MenuItem { Header = Strings.DeviceTab_CopyUdid };
        copyUdid.Click += (_, _) => CopyToClipboard(udid, "UDID");
        menu.Items.Add(copyUdid);

        var refresh = new MenuItem { Header = Strings.DeviceTab_Refresh };
        refresh.Click += (_, _) =>
        {
            if (_vm.RefreshDevicesCommand.CanExecute(null))
                _vm.RefreshDevicesCommand.Execute(null);
        };
        menu.Items.Add(refresh);

        QuickFilterMenuHost.FinalizeMenu(menu, applyIcons: null, attachShortcuts: false);
        return menu;
    }

    private string? ShowRenameDeviceDialog(string currentName)
    {
        var dialog = new Window
        {
            Title = Strings.DeviceTab_RenameTitle,
            Owner = this,
            Width = 360,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
        };
        AppTheme.EnsureForWindow(dialog);
        dialog.SetResourceReference(ForegroundProperty, "Theme_TextPrimaryBrush");

        var root = new StackPanel { Margin = new Thickness(16) };
        var prompt = new TextBlock
        {
            Text = Strings.DeviceTab_RenamePrompt,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 8),
        };
        prompt.SetResourceReference(TextBlock.ForegroundProperty, "Theme_TextPrimaryBrush");
        root.Children.Add(prompt);

        var input = new TextBox
        {
            Text = currentName ?? string.Empty,
            MaxLength = 128,
            Margin = new Thickness(0, 0, 0, 12),
        };
        root.Children.Add(input);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var okButton = new Button
        {
            Content = Strings.Dialog_OK,
            MinWidth = 72,
            Margin = new Thickness(0, 0, 8, 0),
            IsDefault = true,
            IsEnabled = !string.IsNullOrWhiteSpace(input.Text),
        };
        var cancelButton = new Button
        {
            Content = Strings.Dialog_Cancel,
            MinWidth = 72,
            IsCancel = true,
        };
        input.TextChanged += (_, _) => okButton.IsEnabled = !string.IsNullOrWhiteSpace(input.Text);
        okButton.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(okButton);
        buttons.Children.Add(cancelButton);
        root.Children.Add(buttons);

        dialog.Content = root;
        dialog.Loaded += (_, _) =>
        {
            input.Focus();
            input.SelectAll();
        };

        return dialog.ShowDialog() == true ? input.Text : null;
    }
}

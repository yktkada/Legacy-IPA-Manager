using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using IdeviceIndex.Resources;
using IdeviceShared;
using Microsoft.Win32;

namespace IdeviceIndex;

public partial class MainWindow : Window, IWebDownloadPipeHandler
{
    private IndexDatabase? _db;
    private readonly VirtualRowList<IndexRow> _rows = new();
    private List<IndexRow> _rowList = new();
    private Dictionary<string, RowBucket> _rowsById = new(StringComparer.Ordinal);
    private readonly HashSet<string> _lastQueueVisualIds = new(StringComparer.Ordinal);
    private bool _rowsByIdDirty = true;
    private Dictionary<IndexRow, int> _rowIndexByRow = new(ReferenceEqualityComparer.Instance);
    private bool _rowIndexDirty = true;
    private readonly int[] _jumpCounts = new int[AlphabetBuckets.BucketCount];
    private readonly int[] _jumpFirstIndices = new int[AlphabetBuckets.BucketCount];
    private int? _pendingJumpBucket;
    private readonly DownloadQueueStore _queue = new();
    private readonly DownloadEngine _downloadEngine;
    private readonly MainAppPipeClient _pipeClient = new();
    private readonly WebDownloadPipeServer _webDownloadPipeServer;
    private readonly DispatcherTimer _debounce;
    private readonly SemaphoreSlim _iconGate = new(4, 4);
    private readonly HashSet<IndexRow> _iconPending = new(ReferenceEqualityComparer.Instance);
    private readonly List<IndexRow> _pendingViewportIcons = new();
    private readonly DispatcherTimer _iconDebounceTimer;
    private readonly DispatcherTimer _resultsPreviewTimer;
    private readonly DeferredScrollPreviewController _resultsScrollPreview = new();
    private readonly ScrollBarPreviewPopup _resultsScrollPopup = new();
    private ScrollViewer? _resultsScrollViewer;
    private ScrollBar? _resultsVerticalScrollBar;
    private Thumb? _resultsVerticalThumb;
    private readonly HorizontalThumbDeferredScrollGuard _resultsHorizontalScrollGuard = new();
    private readonly ScrollIconThrottleState _scrollIconThrottle = new();
    private bool _loadIconsWhileDragging = true;
    private bool _highPerformanceScrolling = true;
    private int _scrollPreviewThresholdRows = DeferredScrollPreviewController.DefaultSpeedThresholdRowsPer100Ms;
    private int _scrollPreviewIntervalMs = DeferredScrollPreviewController.DefaultPreviewIntervalMs;
    private string? _cachedIconDbPath;
    private string? _cachedIconDbDir;
    private string? _cachedIconRootPrefix;
    private readonly Dictionary<string, BitmapImage> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly LinkedList<string> _iconLruOrder = new();
    private readonly Dictionary<string, LinkedListNode<string>> _iconLruNodes = new(StringComparer.OrdinalIgnoreCase);
    private const int IconCacheLimit = 512;
    private readonly HashSet<string> _missingIconPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Queue<string> _missingIconOrder = new();
    internal const int MissingIconCacheLimit = 4096;
    private readonly HashSet<string> _expandingGroups = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _windowCts = new();
    private readonly HashSet<string> _selectedIds = new(StringComparer.Ordinal);
    private readonly HashSet<IndexRow> _selectedRows = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<DataGridColumn, string> _columnKeys = new();
    private readonly GridSplitter _rightSectionSplitter;

    private IReadOnlyList<string> _knownScanRoots = [];
    private bool _mainAppConnected;
    private bool _allowOutsideWrite;
    private bool _rememberLastDir = true;
    private string _activeDownloadDir = DownloadSettings.DefaultDir();
    private bool _suppressFilterEvents;
    private IndexLayoutState _layout = IndexLayoutState.Default;
    private double _rowHeight = IndexGridColumns.RowHeightMedium;
    private int _displayLimit = IndexerSettings.DefaultDisplayLimit;
    private IndexBundleDisplayMode _bundleDisplayMode = IndexBundleDisplayMode.Adjacent;
    private int _deviceMask;
    private MinOsOperator _minOsOp = MinOsOperator.LessOrEqual;
    private string _minOsText = "";
    private IReadOnlyList<string> _distinctCategories = [];
    private static readonly IReadOnlySet<IndexFilterColumn> QuickFilterColumns =
        new HashSet<IndexFilterColumn> { IndexFilterColumn.SizeMb, IndexFilterColumn.Category };
    private IndexSort _currentSort = IndexSort.Title;
    private IndexSearchScope _searchScope = new();
    private IndexSearchMatchMode _searchMatchMode = IndexSearchMatchMode.Contains;
    private IndexAdvancedFilterState _advancedFilter = new();
    public static readonly DependencyProperty ExternalDownloaderToolTipProperty =
        DependencyProperty.Register(
            nameof(ExternalDownloaderToolTip),
            typeof(string),
            typeof(MainWindow),
            new PropertyMetadata(""));

    public string ExternalDownloaderToolTip
    {
        get => (string)GetValue(ExternalDownloaderToolTipProperty);
        private set => SetValue(ExternalDownloaderToolTipProperty, value);
    }

    private string _openLinkProgram = "";
    private string _externalDownloaderPath = "";
    private bool _isMultiSelectMode;
    private bool _ready;
    private bool _aria2Ready;
    private string? _aria2Notice;
    private bool _isShuttingDown;
    private bool _shutdownCompleted;
    private bool _descending;
    private int _reloadVersion;
    private int _detailVersion;
    private int _downloadDirWarningVersion;
    private int _iconFailures;
    private int _loadedSqlOffset;
    private long _activeTotal;
    private bool _hasMoreRows;
    private bool _loadingMore;
    private CancellationTokenSource? _reloadCts;
    private CancellationTokenSource? _loadMoreCts;
    private CancellationTokenSource? _detailCts;
    private string? _startupDbProbePath;

    private IndexRow? _armedRow;
    private DataGridColumn? _armedColumn;
    private long _armedAtMs;
    private DispatcherTimer? _armedTimer;

    private IndexRow? _dragCandidateRow;
    private IndexRow? _multiSelectAnchor;
    private IndexRow? _dragLastRow;
    private Point _dragStartPoint;
    private bool _dragMoved;
    private HashSet<IndexRow> _baseDragSelection = new();
    private int _dragAnchorIndex = -1;
    private int _dragPrevFirst = -1;
    private int _dragPrevLast = -1;

    private long _searchInputTimestamp;
    private string _pendingReloadTrigger = "init";
    private string _debounceTrigger = "search";
    private bool _isSearchImeComposing;
    internal const int SearchDebounceMs = 60;
    internal const int MinOsDebounceMs = 150;

    internal sealed record IndexReloadPerfSample(
        string Trigger,
        string QueryText,
        IndexSort Sort,
        bool Descending,
        IndexBundleDisplayMode BundleMode,
        int DisplayLimit,
        int ResultRows,
        double DebounceMs,
        double DbQueryMs,
        double DbCountMs,
        double PinyinSortMs,
        double GroupExpandMs,
        double BucketBuildMs,
        double UiBindAndJumpMs,
        double UiMetaMs,
        double TotalReloadMs);

    internal Action<IndexReloadPerfSample>? ReloadMeasuredForTests { get; set; }

    internal DataGridColumn? FindResultsColumnForTests(string key) =>
        _columnKeys.FirstOrDefault(p => string.Equals(p.Value, key, StringComparison.Ordinal)).Key;

    internal void TriggerResultsSortForTests(DataGridColumn column) =>
        OnResultsGridSorting(ResultsGrid, new DataGridSortingEventArgs(column));

    private DownloadJobRow? _queueArmedJob;
    private long _queueArmedAtMs;

    internal static Action<string> OpenFolderAction { get; set; } = OpenFolderInExplorer;

    public MainWindow(string? dbPath = null, bool probeDbOnLoad = false, string? webDownloadPipeName = null)
        : this(dbPath, probeDbOnLoad, preVerifiedAria2: null, webDownloadPipeName: webDownloadPipeName)
    {
    }

    internal MainWindow(string? dbPath, bool probeDbOnLoad, Aria2VerifyResult? preVerifiedAria2, string? webDownloadPipeName = null)
    {
        if (probeDbOnLoad && !string.IsNullOrWhiteSpace(dbPath))
        {
            _startupDbProbePath = dbPath;
            _db = null;
        }
        else
        {
            _db = string.IsNullOrWhiteSpace(dbPath) ? null : new IndexDatabase(Path.GetFullPath(dbPath));
        }
        AppTheme.EnsureForWindow(this);
        InitializeComponent();

        _rightSectionSplitter = new GridSplitter
        {
            Height = IndexLayoutStore.SplitterSize,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            ResizeDirection = GridResizeDirection.Rows,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
        };
        _rightSectionSplitter.SetResourceReference(FrameworkElement.StyleProperty, "Theme_GridSplitterStyle");
        _rightSectionSplitter.MouseDoubleClick += OnRightSplitterDoubleClick;
        UpdateSearchBoxVisualState();

        var startup = IndexerSettings.LoadStartupSnapshot();
        ResultsGrid.ItemsSource = _rows;
        QueueList.ItemsSource = _queue.Jobs;
        _queue.ApplyColumns(startup.QueueColumns);
        var progress = new Progress<DownloadProgressSnapshot>(OnDownloadProgress);
        _downloadEngine = new DownloadEngine(
            id =>
            {
                var db = Volatile.Read(ref _db);
                return db is null ? [] : db.GetSources(id);
            },
            progress,
            preVerifiedAria2: preVerifiedAria2)
        {
            OnDownloadCompletedAsync = (info, ct) =>
            {
                var settings = IndexerSettings.LoadDownloadSettings();
                var cachedRoots = Volatile.Read(ref _knownScanRoots);
                return ResolvePostDownloadImportNoteAsync(
                    _pipeClient,
                    info,
                    settings,
                    cachedRoots,
                    AppContext.BaseDirectory,
                    ct);
            },
        };
        _downloadEngine.UpdateCachedSettings(startup.Download);
        _queue.OnEnqueued = job => _downloadEngine.EnqueueJob(job);
        _queue.OnCancelled = job => _ = CancelEngineJobSafeAsync(job.Id);
        _queue.OnSuspendChanged = suspended => _ = SetEngineSuspendedSafeAsync(suspended);
        _queue.HasActiveGid = id => _downloadEngine.HasActiveGid(id);
        RefreshQueueSummary();

        _webDownloadPipeServer = new WebDownloadPipeServer(this, pipeName: webDownloadPipeName);
        _webDownloadPipeServer.Start();

        _layout = startup.Layout;
        _rowHeight = startup.RowHeight;
        if (Application.Current is { } appInitFont)
            AppTheme.ApplyFontSizeResources(appInitFont.Resources, AppTheme.ActiveConfig.FontSize, _rowHeight);
        _displayLimit = startup.DisplayLimit;
        _loadIconsWhileDragging = startup.LoadIconsWhileDragging;
        _highPerformanceScrolling = startup.HighPerformanceScrolling;
        _scrollPreviewThresholdRows = startup.ScrollPreviewThresholdRows;
        _scrollPreviewIntervalMs = startup.ScrollPreviewIntervalMs;
        _bundleDisplayMode = startup.BundleDisplayMode;
        _searchScope = startup.SearchScope;
        _searchMatchMode = startup.SearchMatchMode;
        _advancedFilter = startup.AdvancedFilter;
        _openLinkProgram = startup.OpenLinkProgram;
        _externalDownloaderPath = startup.ExternalDownloaderPath;
        UpdateExternalDownloaderUiState();

        _suppressFilterEvents = true;
        try
        {
            AdvancedFilterToggle.IsChecked = _advancedFilter.Enabled;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
        SearchOptionsMenu.DataContext = _searchScope;
        _searchScope.PropertyChanged += OnSearchScopePropertyChanged;
        SyncSearchModeMenuChecks();
        UpdateAdvancedFilterButton();

        ResultsGrid.RowHeight = _rowHeight;
        ApplyIndexColumns(startup.GridColumns);
        ApplyRightSections();
        ApplyLayout();

        var initialDownloadSettings = startup.Download;
        _allowOutsideWrite = startup.AllowOutsideProgramDirWrite;
        _rememberLastDir = initialDownloadSettings.RememberLastDir;
        _activeDownloadDir = initialDownloadSettings.Dir;
        _downloadEngine.SetSessionDownloadDir(_activeDownloadDir);
        UpdateDownloadDirWarning();

        _debounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SearchDebounceMs) };
        _debounce.Tick += async (_, _) =>
        {
            _debounce.Stop();
            _pendingReloadTrigger = _debounceTrigger;
            await ReloadAsync();
        };

        SearchBox.AddHandler(
            TextCompositionManager.PreviewTextInputStartEvent,
            new TextCompositionEventHandler((_, _) => _isSearchImeComposing = true),
            handledEventsToo: true);
        SearchBox.AddHandler(
            TextCompositionManager.PreviewTextInputUpdateEvent,
            new TextCompositionEventHandler((_, e) =>
                _isSearchImeComposing = !string.IsNullOrEmpty(e.TextComposition?.CompositionText)),
            handledEventsToo: true);
        SearchBox.AddHandler(
            TextCompositionManager.PreviewTextInputEvent,
            new TextCompositionEventHandler((_, _) =>
            {
                _isSearchImeComposing = false;
                ScheduleSearchDebounceIfReady();
            }),
            handledEventsToo: true);
        SearchBox.LostKeyboardFocus += (_, _) => _isSearchImeComposing = false;

        _iconDebounceTimer = new DispatcherTimer(DispatcherPriority.Loaded, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(ScrollIconThrottleState.NormalDebounceMs),
        };
        _iconDebounceTimer.Tick += (_, _) =>
        {
            _iconDebounceTimer.Stop();
            _scrollIconThrottle.OnTimerTick();
            DrainPendingViewportIcons();
        };
        _resultsPreviewTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(DeferredScrollPreviewController.NormalizeIntervalMs(_scrollPreviewIntervalMs)),
        };
        _resultsPreviewTimer.Tick += OnResultsPreviewTimerTick;
        ApplyHighPerformanceScrollingPolicy();

        ResultsGrid.Loaded += (_, _) => AttachResultsScrollHook();
        ResultsGrid.IsEnabledChanged += OnResultsGridIsEnabledChanged;
        Deactivated += OnWindowDeactivatedCancelResultsPreview;
        ResultsGrid.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler(OnResultsThumbDragStarted), handledEventsToo: true);
        ResultsGrid.AddHandler(Thumb.DragDeltaEvent, new DragDeltaEventHandler(OnResultsThumbDragDelta), handledEventsToo: true);
        ResultsGrid.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler(OnResultsThumbDragCompleted), handledEventsToo: true);
        AppTheme.ThemeChanged += OnAppThemeChanged;

        Loaded += OnWindowLoaded;
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            AppTheme.ThemeChanged -= OnAppThemeChanged;
            _debounce.Stop();
            _iconDebounceTimer.Stop();
            Deactivated -= OnWindowDeactivatedCancelResultsPreview;
            ResultsGrid.IsEnabledChanged -= OnResultsGridIsEnabledChanged;
            CancelResultsDeferredScrollPreview();
            _resultsPreviewTimer.Tick -= OnResultsPreviewTimerTick;
            _resultsScrollPopup.Dispose();
            ClearPendingIcons();
            ClearArmedRow();
            try { _reloadCts?.Cancel(); } catch (ObjectDisposedException) { /* best-effort: reload/window CTS or icon gate already disposed */ }
            _reloadCts?.Dispose();
            _reloadCts = null;
            try { _loadMoreCts?.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed */ }
            _loadMoreCts = null;
            CancelDetailLoad();
            try { _windowCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: reload/window CTS or icon gate already disposed */ }
            _windowCts.Dispose();
            _iconGate.Dispose();
        };
        PreviewKeyDown += OnPreviewKeyDown;
        JumpBar.BucketClicked += OnJumpBarBucketClicked;
        StateChanged += OnWindowStateChanged;
        UpdateMultiSelectButtons();
    }

    private async void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_windowCts.IsCancellationRequested)
            return;
        _ready = true;
        try
        {
            if (_db is null && !string.IsNullOrWhiteSpace(_startupDbProbePath))
            {
                var candidate = _startupDbProbePath;
                _startupDbProbePath = null;
                var exists = await Task.Run(() => File.Exists(candidate), _windowCts.Token);
                if (_isShuttingDown || _shutdownCompleted || _windowCts.IsCancellationRequested) return;
                if (exists)
                {
                    string? fullPath = null;
                    try
                    {
                        fullPath = Path.GetFullPath(candidate);
                    }
                    catch (Exception ex)
                    {
                        App.LogIndexDiagnostic("OnWindowLoaded", $"Invalid startup db path: {ex.Message}");
                    }

                    if (fullPath is not null)
                        Volatile.Write(ref _db, new IndexDatabase(fullPath));
                }
            }
            await RefreshDatabaseMetadataAsync(Volatile.Read(ref _db));
            if (_isShuttingDown || _shutdownCompleted) return;
            await ReloadAsync();
            if (_isShuttingDown || _shutdownCompleted) return;

            var verify = await Task.Run(() => _downloadEngine.VerifyToolchain());
            if (_isShuttingDown || _shutdownCompleted) return;

            _aria2Ready = verify.Ok;
            if (!_aria2Ready)
            {
                _aria2Notice = Strings.Format(nameof(Strings.Aria2_Disabled_BannerFormat), verify.Message ?? "");
                Aria2NoticeText.Text = _aria2Notice;
                Aria2NoticeBanner.Visibility = Visibility.Visible;
                StatusText.Text = _aria2Notice;
            }
            else
            {
                _aria2Notice = null;
                Aria2NoticeBanner.Visibility = Visibility.Collapsed;
                StatusText.Text = Strings.Format(nameof(Strings.Status_Aria2ReadyFormat), verify.Version ?? "1.37.0");
            }
            UpdateMultiSelectButtons();

            // Run pipe handshake & stale .part cleanup in background without delaying _aria2Ready / double-click enqueue (P2-20).
            _ = RunStartupHelloAsync();
            if (_aria2Ready)
                _ = RunStartupPartCleanupAsync();
            _ = RunStartupUpdateCheckAsync();
        }
        catch (OperationCanceledException)
        {
            // 窗口关闭/启动取消属于预期路径，静默返回。
        }
        catch (Exception ex)
        {
            // A3-04: async void 启动路径不得让异常逃逸到 Dispatcher 崩溃；记录日志并友好降级到状态栏。
            _ = Task.Run(() => App.LogIndexDiagnostic("OnWindowLoaded", ex.ToString()));
            if (_isShuttingDown || _shutdownCompleted || _windowCts.IsCancellationRequested)
                return;
            try
            {
                StatusText.Text = Strings.Format(nameof(Strings.Main_Status_StartupFailedFormat), ex.Message);
                UpdateMultiSelectButtons();
            }
            catch
            {
                // 友好降级展示本身不得再抛出。
            }
        }
    }

    private UpdaterStateSnapshot? _latestUpdateState;

    private async Task RunStartupUpdateCheckAsync()
    {
        if (MsixRuntime.IsStoreMode)
            return;

        try
        {
            var resp = await UpdaterClient.AutoCheckAsync(ct: _windowCts.Token);
            if (_isShuttingDown || _shutdownCompleted || !resp.Ok || resp.State is null)
                return;

            _latestUpdateState = resp.State;
            var result = resp.State.LastResult;
            if (resp.State.Triggered &&
                result is { Ok: true, IsUpdateAvailable: true } &&
                !string.IsNullOrWhiteSpace(result.LatestVersion))
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_isShuttingDown || _shutdownCompleted) return;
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
                        var openProg = _openLinkProgram;
                        _ = UpdaterClient.TryOpenReleasePageAsync(targetUrl, openProgram: openProg);
                    }
                });
            }
        }
        catch
        {
            // 启动自动检查更新异常必须全量兜底，绝不弹出报错或影响主流程
        }
    }

    private async Task RunStartupHelloAsync()
    {
        try
        {
            var hello = await Task.Run(() => _pipeClient.HelloAsync(ct: _windowCts.Token), _windowCts.Token);
            if (_isShuttingDown || _shutdownCompleted) return;
            if (hello.Ok)
            {
                _mainAppConnected = true;
                if (hello.Roots.Count > 0)
                    Volatile.Write(ref _knownScanRoots, hello.Roots);
                UpdateDownloadDirWarning();
            }
        }
        catch
        {
            // Pipe handshake failure or window close must not block UI
        }
    }

    private async Task RunStartupPartCleanupAsync()
    {
        try
        {
            var cleaned = await Task.Run(() =>
            {
                var dl = IndexerSettings.LoadDownloadSettings();
                return DownloadPathPolicy.CleanupExpiredPartFiles(dl.Dir, dl.PartTtlHours);
            }, _windowCts.Token);
            if (_isShuttingDown || _shutdownCompleted) return;
            if (cleaned > 0)
                StatusText.Text = Strings.Format(nameof(Strings.Status_CleanedStalePartsFormat), cleaned);
        }
        catch
        {
            // Stale part cleanup failure must not block UI
        }
    }

    private async void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_shutdownCompleted) return;
        if (_isShuttingDown)
        {
            e.Cancel = true;
            return;
        }

        var activeCount = _queue.Jobs.Count(j => j.CanCancel);
        if (activeCount > 0 || _downloadEngine.HasActiveDownloads)
        {
            var displayCount = Math.Max(1, activeCount);
            var answer = AppDialog.Show(
                this,
                Strings.Format(nameof(Strings.Window_ConfirmExitActiveDownloadsFormat), displayCount),
                Strings.Window_ConfirmExitCaption,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        var layout = CaptureCurrentLayout();
        var columns = CaptureIndexColumns();

        e.Cancel = true;
        _isShuttingDown = true;
        _debounce.Stop();
        _iconDebounceTimer.Stop();
        ClearArmedRow();
        try { _reloadCts?.Cancel(); } catch (ObjectDisposedException) { /* best-effort: already disposed */ }
        try { _windowCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: already disposed */ }
        var baseTitle = Title;
        void SetClosingStep(string step) =>
            Title = Strings.Format(nameof(Strings.Window_Closing_TitleFormat), baseTitle, step);
        try
        {
            SetClosingStep(Strings.Window_Closing_Step_SavingLayout);
            var keepParts = await Task.Run(() =>
            {
                try
                {
                    IndexerSettings.SaveWindowState(layout, _rowHeight, columns);
                }
                catch
                {
                    // 保存布局失败不阻塞关窗
                }
                return IndexerSettings.LoadDownloadSettings().KeepPartFiles;
            });
            SetClosingStep(Strings.Window_Closing_Step_StoppingDownloads);
            await _downloadEngine.ShutdownAsync(keepParts);
            SetClosingStep(Strings.Window_Closing_Step_DisposingEngine);
            await _webDownloadPipeServer.DisposeAsync();
            await _downloadEngine.DisposeAsync();
        }
        catch
        {
            // 关窗清理异常不阻断退出
        }
        finally
        {
            _shutdownCompleted = true;
            Close();
        }
    }

    private void OnWindowStateChanged(object? sender, EventArgs e)
    {
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        var mods = Keyboard.Modifiers;
        if (MultiSelectInputHelper.TryHandleSelectionShortcut(
            key,
            mods,
            Keyboard.FocusedElement,
            _isMultiSelectMode,
            selectAll: _rows.Count > 0 ? SelectAllVisibleRows : null,
            exitMultiSelect: () =>
            {
                if (_isMultiSelectMode)
                    OnToggleMultiSelectClick(this, new RoutedEventArgs());
            }))
        {
            e.Handled = true;
            return;
        }
        if (FilterShortcutHelper.TryHandle(
            e,
            focusSearch: () => { SearchBox.Focus(); SearchBox.SelectAll(); },
            openAdvancedFilter: () => OnAdvancedFilterClick(this, new RoutedEventArgs()),
            toggleAdvancedFilter: () => AdvancedFilterToggle.IsChecked = !(AdvancedFilterToggle.IsChecked == true),
            clearFilters: ClearAllFilters))
        {
            return;
        }
        if (mods == (ModifierKeys.Control | ModifierKeys.Alt) && HandleGlobalShortcut(key))
        {
            e.Handled = true;
        }
    }

    private bool HandleGlobalShortcut(Key key)
    {
        var selected = ResultsGrid.SelectedItem as IndexRow;
        switch (key)
        {
            case Key.T:
                if (selected is null || !selected.IsGroup || !selected.IsGroupCollapsible) return false;
                _ = ToggleGroupExpandAsync(selected);
                return true;
            case Key.D:
                if (selected is null || selected.IsGroup || !_aria2Ready) return false;
                EnqueueSingleRow(selected);
                return true;
            case Key.S:
                if (!_aria2Ready || _selectedIds.Count == 0) return false;
                _ = EnqueueSelectedRowsAsync();
                return true;
            case Key.C:
                if (selected is null) return false;
                OpenQuickMenu(BuildCopySubmenuOnly(selected));
                return true;
            case Key.N:
                if (selected is null) return false;
                CopyFieldValue(selected.BaseTitle);
                return true;
            case Key.B:
                if (selected is null) return false;
                CopyFieldValue(selected.BundleId);
                return true;
            case Key.V:
                if (selected is null) return false;
                CopyFieldValue(selected.VersionText);
                return true;
            case Key.O:
                if (selected is null) return false;
                CopyFieldValue(selected.MinOsText);
                return true;
            case Key.R:
                if (selected is null) return false;
                CopyFieldValue(FormatIndexRowForCopy(selected));
                return true;
            case Key.H:
                OpenQuickMenu(BuildRowHeightMenuOnly());
                return true;
            case Key.L:
                OnToggleMultiSelectClick(this, new RoutedEventArgs());
                return true;
            default:
                return false;
        }
    }

    private ContextMenu BuildCopySubmenuOnly(IndexRow row)
    {
        var menu = new ContextMenu();
        menu.PreviewKeyDown += OnContextMenuPreviewKeyDown;
        menu.Items.Add(MakeCopyMenuItem(Strings.ContextMenu_CopyName, row.BaseTitle, "N"));
        menu.Items.Add(MakeCopyMenuItem(Strings.ContextMenu_CopyBundleId, row.BundleId, "B"));
        menu.Items.Add(MakeCopyMenuItem(Strings.ContextMenu_CopyVersion, row.VersionText, "V"));
        menu.Items.Add(MakeCopyMenuItem(Strings.ContextMenu_CopyMinOs, row.MinOsText, "O"));
        menu.Items.Add(new Separator());
        menu.Items.Add(MakeCopyMenuItem(Strings.ContextMenu_CopyRow, FormatIndexRowForCopy(row), "R"));
        MenuShortcutIcons.ApplyFromTags(menu);
        return menu;
    }

    private static string FormatIndexRowForCopy(IndexRow row)
        => string.Join("\t", new[] { row.BaseTitle, row.BundleId, row.VersionText, row.MinOsText, row.DeviceFamilyText, row.SizeText, row.Category });

    private ContextMenu BuildRowHeightMenuOnly()
    {
        var menu = new ContextMenu();
        menu.PreviewKeyDown += OnContextMenuPreviewKeyDown;
        AddRowHeightItems(menu);
        MenuShortcutIcons.ApplyFromTags(menu);
        return menu;
    }

    private void OpenQuickMenu(ContextMenu menu)
    {
        menu.PlacementTarget = ResultsGrid;
        menu.Placement = PlacementMode.Center;
        menu.IsOpen = true;
    }

    private void CopyFieldValue(string? value)
    {
        var text = value ?? "";
        if (string.IsNullOrWhiteSpace(text)) return;
        if (SafeClipboard.TrySetText(text))
            StatusText.Text = Strings.Format(nameof(Strings.Status_CopiedFormat), text);
    }

    private void OnContextMenuPreviewKeyDown(object sender, KeyEventArgs e)
        => ContextMenuShortcutHelper.OnContextMenuPreviewKeyDown(sender, e);

    private static T? FindAncestor<T>(DependencyObject? start) where T : DependencyObject
        => WpfTreeHelper.FindVisualParent<T>(start);

    private static T? FindDescendant<T>(DependencyObject? root) where T : DependencyObject
        => WpfTreeHelper.FindVisualChild<T>(root);

    private void OnJumpBarBucketClicked(int bucketIndex)
    {
        if (bucketIndex < 0 || bucketIndex >= AlphabetBuckets.BucketCount) return;

        if (_currentSort != IndexSort.Title || _descending)
        {
            _pendingJumpBucket = bucketIndex;
            _currentSort = IndexSort.Title;
            _descending = false;
            SyncSortIndicators();
            _ = ReloadAsync();
            return;
        }

        ScrollToBucket(bucketIndex);
    }

    private void ScrollToBucket(int bucketIndex)
    {
        if (bucketIndex < 0 || bucketIndex >= _jumpFirstIndices.Length) return;
        var rowIndex = _jumpFirstIndices[bucketIndex];
        if (rowIndex < 0 || rowIndex >= _rows.Count) return;

        var target = _rows[rowIndex];
        var sv = _resultsScrollViewer ??= FindDescendant<ScrollViewer>(ResultsGrid);
        var scrolledByItemOffset = false;
        if (sv is { CanContentScroll: true })
        {
            var isItemScroll = VirtualizingPanel.GetScrollUnit(ResultsGrid) == ScrollUnit.Item;
            var offset = isItemScroll
                ? rowIndex
                : rowIndex * Math.Max(16.0, _rowHeight);
            sv.ScrollToVerticalOffset(Math.Clamp(offset, 0d, sv.ScrollableHeight));
            scrolledByItemOffset = isItemScroll;
        }
        if (!scrolledByItemOffset)
            ResultsGrid.ScrollIntoView(target);
        if (!_isMultiSelectMode)
            ResultsGrid.SelectedItem = target;
    }

    private void RefreshJumpCountsFromRows()
    {
        AlphabetBuckets.BuildIndex(
            _rows,
            static r => r.BaseTitle,
            static r => !r.IsGroupMember,
            _jumpCounts,
            _jumpFirstIndices);
        JumpBar.UpdateAvailability(_jumpCounts);
    }

    private static void AccumulateJumpBuckets(IReadOnlyList<IndexRow> rows, int[] counts, int[] firstOffsets)
    {
        Array.Fill(firstOffsets, -1);
        for (var i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (row.IsGroupMember) continue;
            var bucket = AlphabetBuckets.ClassifyIndex(row.BaseTitle);
            counts[bucket]++;
            if (firstOffsets[bucket] < 0)
                firstOffsets[bucket] = i;
        }
    }

    private void AdjustJumpFirstIndicesAfter(int rowIndex, int delta)
    {
        if (delta == 0) return;
        for (var i = 0; i < _jumpFirstIndices.Length; i++)
        {
            if (_jumpFirstIndices[i] > rowIndex)
                _jumpFirstIndices[i] += delta;
        }
    }

    // ── 查询与列表加载 ────────────────────────────────────────────────────────

    internal IReadOnlyList<IndexRow> RowsForTests => _rows;
    internal bool RowsByIdDirtyForTests => _rowsByIdDirty;
    internal bool RowIndexDirtyForTests => _rowIndexDirty;
    internal IReadOnlyDictionary<string, RowBucket> RowsByIdForTests => _rowsById;
    internal IReadOnlyDictionary<IndexRow, int> RowIndexByRowForTests => _rowIndexByRow;
    internal int[] JumpCountsForTests => _jumpCounts;
    internal int[] JumpFirstIndicesForTests => _jumpFirstIndices;

    /// <summary>测试入口：强制走一次防御性 <see cref="RebuildRowsById"/> 兜底重建。</summary>
    internal void ForceRebuildRowsByIdForTests()
    {
        _rowsByIdDirty = true;
        EnsureRowsById();
    }

    internal HashSet<string> SelectedIdsForTests => _selectedIds;
    internal int LoadedSqlOffsetForTests => _loadedSqlOffset;
    internal bool HasMoreRowsForTests => _hasMoreRows;
    internal bool IsAria2ReadyForTests => _aria2Ready;
    internal bool IsShutdownCompletedForTests => _shutdownCompleted;
    internal DownloadQueueStore QueueForTests => _queue;
    internal DownloadEngine DownloadEngineForTests => _downloadEngine;

    internal async Task ReloadAsync()
    {
        if (!_ready) return;
        var version = Interlocked.Increment(ref _reloadVersion);
        CancelPendingLoadMore();
        _loadedSqlOffset = 0;
        _activeTotal = 0;
        _hasMoreRows = false;
        _loadingMore = false;
        var db = Volatile.Read(ref _db);
        if (db is null)
        {
            ClearArmedRow();
            ClearPendingIcons();
            _expandingGroups.Clear();
            _rowList = [];
            _rows.Clear();
            _selectedRows.Clear();
            _rowsById.Clear();
            _rowsByIdDirty = false;
            _rowIndexByRow.Clear();
            _rowIndexDirty = false;
            RefreshJumpCountsFromRows();
            CountText.Text = _bundleDisplayMode != IndexBundleDisplayMode.Off
                ? Strings.Format(nameof(Strings.Toolbar_CountMergedFormat), 0, 0)
                : Strings.Format(nameof(Strings.Toolbar_CountUnmergedFormat), 0);
            StatusText.Text = Strings.Status_NoIndexHint;
            ClearDetails();
            SyncSortIndicators();
            return;
        }

        var prevReloadCts = _reloadCts;
        if (prevReloadCts is not null)
        {
            try { prevReloadCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: reload/window CTS or icon gate already disposed */ }
            prevReloadCts.Dispose();
        }
        CancellationToken reloadToken;
        try
        {
            var nextReloadCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
            _reloadCts = nextReloadCts;
            reloadToken = nextReloadCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        var trigger = _pendingReloadTrigger;
        _pendingReloadTrigger = "other";
        var searchTs = Interlocked.Exchange(ref _searchInputTimestamp, 0);
        var debounceMs = searchTs > 0 && string.Equals(trigger, "search", StringComparison.Ordinal)
            ? Stopwatch.GetElapsedTime(searchTs).TotalMilliseconds
            : 0d;
        var reloadStartTs = Stopwatch.GetTimestamp();

        var query = BuildQuery();
        StatusText.Text = Strings.Status_Querying;
        try
        {
            var limit = _displayLimit;
            var bundleMode = _bundleDisplayMode;
            var merge = bundleMode != IndexBundleDisplayMode.Off;
            var fullLoad = limit <= 0;
            var pinyinSort = fullLoad && query.Sort == IndexSort.Title;
            var selectedIdsSnapshot = _isMultiSelectMode && _selectedIds.Count > 0
                ? _selectedIds.ToHashSet(StringComparer.Ordinal)
                : null;
            var visualsSnapshot = _queue.SnapshotVisuals();

            long totalEntries;
            long totalGroups;
            int sqlGroupCount;
            List<IndexRow> nextRows;
            Dictionary<string, RowBucket> nextRowsById;
            Dictionary<IndexRow, int> nextRowIndexByRow;
            double dbQueryMs = 0, dbCountMs = 0, pinyinSortMs = 0, groupExpandMs = 0, bucketBuildMs = 0;
            var counts = new int[AlphabetBuckets.BucketCount];
            var firstIndices = new int[AlphabetBuckets.BucketCount];
            List<IndexRow>? matchedSelectedRows = null;

            (totalEntries, totalGroups, sqlGroupCount, nextRows, nextRowsById, nextRowIndexByRow, matchedSelectedRows, dbQueryMs, dbCountMs, pinyinSortMs, groupExpandMs, bucketBuildMs) = await Task.Run(() =>
            {
                long entriesCount;
                long groupsCount;
                int loadedGroupCount;
                List<IndexRow> loaded;
                List<IndexRow>? selectedFound = selectedIdsSnapshot is not null ? new List<IndexRow>(selectedIdsSnapshot.Count) : null;
                double qMs;
                double cMs = 0d;
                double pMs = 0d;
                double eMs = 0d;
                double bMs = 0d;

                static (Dictionary<string, RowBucket> RowsById, Dictionary<IndexRow, int> RowIndexByRow) BuildIncrementalIndexLookups(
                    List<IndexRow> rows, CancellationToken ct)
                {
                    var rowsById = new Dictionary<string, RowBucket>(rows.Count, StringComparer.Ordinal);
                    var rowIndexByRow = new Dictionary<IndexRow, int>(rows.Count, ReferenceEqualityComparer.Instance);
                    for (var i = 0; i < rows.Count; i++)
                    {
                        if ((i & 0x3FF) == 0) ct.ThrowIfCancellationRequested();
                        var row = rows[i];
                        rowIndexByRow[row] = i;
                        AddRowToBucketMap(rowsById, row);
                    }
                    return (rowsById, rowIndexByRow);
                }

                if (fullLoad)
                {
                    var snapRes = db.QueryFullSnapshotWithCancellation(query, bundleMode, reloadToken);
                    entriesCount = snapRes.TotalEntries;
                    groupsCount = snapRes.TotalGroups;
                    loadedGroupCount = snapRes.SqlGroupCount;
                    loaded = snapRes.Rows;
                    Array.Copy(snapRes.BucketCounts, counts, counts.Length);
                    Array.Copy(snapRes.BucketFirstIndices, firstIndices, firstIndices.Length);
                    qMs = snapRes.FilterAndGroupMs;
                    pMs = snapRes.SortMs;
                    bMs = snapRes.BucketMs;

                    if (selectedIdsSnapshot is not null || visualsSnapshot is not null)
                    {
                        foreach (var r in loaded)
                        {
                            reloadToken.ThrowIfCancellationRequested();
                            if (r.IsGroup) continue;
                            if (selectedIdsSnapshot is not null && selectedIdsSnapshot.Contains(r.Id))
                            {
                                r.IsMultiSelected = true;
                                selectedFound!.Add(r);
                            }
                            if (visualsSnapshot is not null && visualsSnapshot.TryGetValue(r.Id, out var vis))
                                r.Visual = vis;
                        }
                    }

                    var (fullRowsById, fullRowIndexByRow) = BuildIncrementalIndexLookups(loaded, reloadToken);
                    return (entriesCount, groupsCount, loadedGroupCount, loaded, fullRowsById, fullRowIndexByRow, selectedFound, qMs, cMs, pMs, eMs, bMs);
                }

                var t0 = Stopwatch.GetTimestamp();
                if (merge)
                {
                    (loaded, entriesCount, groupsCount) = db.SearchGroupedWithCountsCancellation(
                        query,
                        limit,
                        offset: 0,
                        includeSourceCount: true,
                        skipSqlOrder: false,
                        ct: reloadToken);
                    var tQueryDone = Stopwatch.GetTimestamp();
                    qMs = Stopwatch.GetElapsedTime(t0, tQueryDone).TotalMilliseconds;
                    loadedGroupCount = loaded.Count;
                    cMs = 0;

                    var tExpandStart = Stopwatch.GetTimestamp();
                    if (bundleMode == IndexBundleDisplayMode.Adjacent && loaded.Count > 0)
                        loaded = db.ExpandGroupsBatchWithCancellation(query, loaded, isCollapsible: false, reloadToken);
                    eMs = Stopwatch.GetElapsedTime(tExpandStart).TotalMilliseconds;
                }
                else
                {
                    long count;
                    (loaded, count) = db.SearchWithCountCancellation(
                        query,
                        limit,
                        offset: 0,
                        includeSourceCount: true,
                        skipSqlOrder: false,
                        ct: reloadToken);
                    var tQueryDone = Stopwatch.GetTimestamp();
                    qMs = Stopwatch.GetElapsedTime(t0, tQueryDone).TotalMilliseconds;
                    loadedGroupCount = loaded.Count;
                    entriesCount = count;
                    groupsCount = count;
                    cMs = 0;
                }

                if (selectedIdsSnapshot is not null || visualsSnapshot is not null)
                {
                    foreach (var r in loaded)
                    {
                        reloadToken.ThrowIfCancellationRequested();
                        if (r.IsGroup) continue;
                        if (selectedIdsSnapshot is not null && selectedIdsSnapshot.Contains(r.Id))
                        {
                            r.IsMultiSelected = true;
                            selectedFound!.Add(r);
                        }
                        if (visualsSnapshot is not null && visualsSnapshot.TryGetValue(r.Id, out var vis))
                            r.Visual = vis;
                    }
                }

                var tBucketStart = Stopwatch.GetTimestamp();
                AlphabetBuckets.BuildIndex(loaded, static r => r.BaseTitle, static r => !r.IsGroupMember, counts, firstIndices);
                bMs = Stopwatch.GetElapsedTime(tBucketStart).TotalMilliseconds;

                var (pagedRowsById, pagedRowIndexByRow) = BuildIncrementalIndexLookups(loaded, reloadToken);
                return (entriesCount, groupsCount, loadedGroupCount, loaded, pagedRowsById, pagedRowIndexByRow, selectedFound, qMs, cMs, pMs, eMs, bMs);
            }, reloadToken);

            if (reloadToken.IsCancellationRequested || version != Volatile.Read(ref _reloadVersion)) return;

            var tUiStart = Stopwatch.GetTimestamp();
            ClearArmedRow();
            ClearPendingIcons();
            _expandingGroups.Clear();
            _rowList = nextRows;
            _rowsById = nextRowsById;
            _rowsByIdDirty = false;
            _selectedRows.Clear();
            if (matchedSelectedRows is not null)
            {
                for (var i = 0; i < matchedSelectedRows.Count; i++)
                    _selectedRows.Add(matchedSelectedRows[i]);
            }
            _rowIndexByRow = nextRowIndexByRow;
            _rowIndexDirty = false;
            _rows.ReplaceAll(nextRows, nextRowIndexByRow);

            _lastQueueVisualIds.Clear();
            if (visualsSnapshot is not null)
            {
                foreach (var id in visualsSnapshot.Keys)
                    _lastQueueVisualIds.Add(id);
            }

            Array.Copy(counts, _jumpCounts, _jumpCounts.Length);
            Array.Copy(firstIndices, _jumpFirstIndices, _jumpFirstIndices.Length);
            JumpBar.UpdateAvailability(_jumpCounts);
            var tUiMetaStart = Stopwatch.GetTimestamp();

            _loadedSqlOffset = sqlGroupCount;
            _activeTotal = merge ? totalGroups : totalEntries;
            _hasMoreRows = limit > 0 && sqlGroupCount > 0 && _loadedSqlOffset < _activeTotal;
            CountText.Text = merge
                ? Strings.Format(nameof(Strings.Toolbar_CountMergedFormat), totalEntries, totalGroups)
                : Strings.Format(nameof(Strings.Toolbar_CountUnmergedFormat), totalEntries);
            StatusText.Text = nextRows.Count == 0 ? Strings.Status_NoMatches : Strings.Status_Ready;
            ClearDetails();
            SyncSortIndicators();

            if (_pendingJumpBucket is int jumpBucket)
            {
                _pendingJumpBucket = null;
                ScrollToBucket(jumpBucket);
            }
            var tUiDone = Stopwatch.GetTimestamp();

            ReloadMeasuredForTests?.Invoke(new IndexReloadPerfSample(
                trigger,
                query.Text,
                query.Sort,
                query.Descending,
                bundleMode,
                limit,
                nextRows.Count,
                debounceMs,
                dbQueryMs,
                dbCountMs,
                pinyinSortMs,
                groupExpandMs,
                bucketBuildMs,
                Stopwatch.GetElapsedTime(tUiStart, tUiMetaStart).TotalMilliseconds,
                Stopwatch.GetElapsedTime(tUiMetaStart, tUiDone).TotalMilliseconds,
                Stopwatch.GetElapsedTime(reloadStartTs, tUiDone).TotalMilliseconds));
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer search/filter or window closing
        }
        catch (Exception ex)
        {
            if (version == Volatile.Read(ref _reloadVersion))
                StatusText.Text = Strings.Format(nameof(Strings.Status_QueryFailedFormat), ex.Message);
        }
    }

    internal static List<IndexRow> SortRowsByPinyinName(List<IndexRow> rows, bool descending) =>
        SortRowsByPinyinNameWithCancellation(rows, descending, CancellationToken.None);

    internal static List<IndexRow> SortRowsByPinyinNameWithCancellation(List<IndexRow> rows, bool descending, CancellationToken ct)
    {
        var buckets = new List<IndexRow>[AlphabetBuckets.BucketCount];
        for (var i = 0; i < buckets.Length; i++) buckets[i] = new List<IndexRow>();

        foreach (var r in rows)
        {
            ct.ThrowIfCancellationRequested();
            var b = AlphabetBuckets.ClassifyIndex(r.BaseTitle);
            buckets[b].Add(r);
        }

        Parallel.For(0, buckets.Length, new ParallelOptions { CancellationToken = ct }, i =>
        {
            var list = buckets[i];
            if (list.Count <= 1) return;
            list.Sort((a, b) =>
            {
                var cmp = AlphabetBuckets.CompareWithinBucket(a.BaseTitle, b.BaseTitle);
                if (cmp != 0) return descending ? -cmp : cmp;
                return string.Compare(a.Id, b.Id, StringComparison.Ordinal);
            });
        });

        var result = new List<IndexRow>(rows.Count);
        if (descending)
        {
            for (var i = buckets.Length - 1; i >= 0; i--) result.AddRange(buckets[i]);
        }
        else
        {
            for (var i = 0; i < buckets.Length; i++) result.AddRange(buckets[i]);
        }
        return result;
    }

    private void AttachResultsScrollHook()
    {
        _resultsScrollViewer ??= FindDescendant<ScrollViewer>(ResultsGrid);
    }

    private void OnAppThemeChanged()
    {
        if (_isShuttingDown || _shutdownCompleted) return;
        IndexRow.AdvanceThemeGeneration();

        var count = _rows.Count;
        if (count == 0) return;

        if (count <= 256)
        {
            for (var i = 0; i < count; i++)
                _rows[i].RefreshThemeAppearance();
            return;
        }

        var (start, end) = GetVisibleRowWindow();
        var from = Math.Max(0, start - 8);
        var to = Math.Min(count - 1, end + 8);
        for (var i = from; i <= to; i++)
            _rows[i].RefreshThemeAppearance();
    }

    private void OnResultsThumbDragStarted(object sender, DragStartedEventArgs e)
    {
        var sb = FindAncestor<ScrollBar>(e.OriginalSource as DependencyObject);
        if (sb is null) return;
        if (_resultsHorizontalScrollGuard.TryBeginDrag(ResultsGrid, sb, e.OriginalSource))
            return;
        var iconAction = _scrollIconThrottle.OnThumbDragStarted();
        ApplyIconTimerAction(iconAction);
        if (_highPerformanceScrolling && sb.Orientation == Orientation.Vertical && e.OriginalSource is Thumb thumb)
        {
            _resultsVerticalScrollBar = sb;
            _resultsVerticalThumb = thumb;
            var sv = _resultsScrollViewer ??= FindDescendant<ScrollViewer>(ResultsGrid);
            var isItem = VirtualizingPanel.GetScrollUnit(ResultsGrid) == ScrollUnit.Item && (sv?.CanContentScroll ?? false);
            var currentOffset = sv?.VerticalOffset ?? 0.0;
            var currentRow = DeferredScrollPreviewController.EstimateDisplayRowIndex(currentOffset, _rows.Count, isItem, _rowHeight);
            _resultsScrollPreview.SpeedThresholdRowsPer100Ms = _scrollPreviewThresholdRows;
            _resultsScrollPreview.BeginDrag(currentOffset, currentRow, Environment.TickCount64);
            _resultsScrollPopup.LockWidthForTotalCount(sb, _rows.Count);
            UpdateResultsScrollPreviewPopup(sb, thumb, currentRow);
        }
    }

    private void OnResultsThumbDragDelta(object sender, DragDeltaEventArgs e)
    {
        if (_isShuttingDown || _shutdownCompleted) return;
        if (_resultsHorizontalScrollGuard.IsDragging(e.OriginalSource))
            return;
        if (!_resultsScrollPreview.IsDragging) return;
        if (_resultsVerticalScrollBar is not { } sb || _resultsVerticalThumb is not { } thumb) return;
        if (!ReferenceEquals(e.OriginalSource, thumb)) return;

        var sv = _resultsScrollViewer ??= FindDescendant<ScrollViewer>(ResultsGrid);
        var isItem = VirtualizingPanel.GetScrollUnit(ResultsGrid) == ScrollUnit.Item && (sv?.CanContentScroll ?? false);
        var exactOffset = sv is not null ? Math.Clamp(sb.Value, 0.0, sv.ScrollableHeight) : Math.Max(0.0, sb.Value);
        var displayRow = DeferredScrollPreviewController.EstimateDisplayRowIndex(exactOffset, _rows.Count, isItem, _rowHeight);
        UpdateResultsScrollPreviewPopup(sb, thumb, displayRow);

        var shouldStartTimer = _resultsScrollPreview.UpdateTarget(exactOffset, displayRow, Environment.TickCount64, out var applyImmediately);
        if (applyImmediately)
        {
            ApplyResultsPreviewOffset(exactOffset);
        }
        else if (shouldStartTimer && !_resultsPreviewTimer.IsEnabled)
        {
            _resultsPreviewTimer.Start();
        }
    }

    private void OnResultsPreviewTimerTick(object? sender, EventArgs e)
    {
        if (_isShuttingDown || _shutdownCompleted || !_resultsScrollPreview.IsDragging)
        {
            _resultsPreviewTimer.Stop();
            return;
        }

        if (_resultsVerticalScrollBar is { } sb && _resultsVerticalThumb is { } thumb)
        {
            var sv = _resultsScrollViewer ??= FindDescendant<ScrollViewer>(ResultsGrid);
            var isItem = VirtualizingPanel.GetScrollUnit(ResultsGrid) == ScrollUnit.Item && (sv?.CanContentScroll ?? false);
            var latestOffset = sv is not null ? Math.Clamp(sb.Value, 0.0, sv.ScrollableHeight) : Math.Max(0.0, sb.Value);
            var displayRow = DeferredScrollPreviewController.EstimateDisplayRowIndex(latestOffset, _rows.Count, isItem, _rowHeight);
            _resultsScrollPreview.SetFinalOffset(latestOffset);
            UpdateResultsScrollPreviewPopup(sb, thumb, displayRow);
        }

        if (_resultsScrollPreview.TryTakePreviewOffset(out var targetOffset))
        {
            ApplyResultsPreviewOffset(targetOffset);
        }
        else
        {
            _resultsPreviewTimer.Stop();
        }
    }

    private void OnResultsThumbDragCompleted(object sender, DragCompletedEventArgs e)
    {
        if (FindAncestor<ScrollBar>(e.OriginalSource as DependencyObject) is null) return;
        if (_resultsHorizontalScrollGuard.IsDragging(e.OriginalSource))
        {
            _resultsHorizontalScrollGuard.Restore(ResultsGrid, _highPerformanceScrolling);
            return;
        }
        _resultsPreviewTimer.Stop();
        _resultsScrollPopup.Hide();
        if (_resultsVerticalScrollBar is { } sb && _resultsScrollPreview.IsDragging)
        {
            var sv = _resultsScrollViewer ??= FindDescendant<ScrollViewer>(ResultsGrid);
            var latestOffset = sv is not null ? Math.Clamp(sb.Value, 0.0, sv.ScrollableHeight) : Math.Max(0.0, sb.Value);
            _resultsScrollPreview.SetFinalOffset(latestOffset);
        }
        var needsFinalScroll = _resultsScrollPreview.EndDrag(out var finalOffset);
        _resultsVerticalScrollBar = null;
        _resultsVerticalThumb = null;
        if (needsFinalScroll && _highPerformanceScrolling)
            ApplyResultsPreviewOffset(finalOffset);
        else
            TryLoadMoreIfNearBottom(_resultsScrollViewer ??= FindDescendant<ScrollViewer>(ResultsGrid));

        ApplyIconTimerAction(_scrollIconThrottle.OnThumbDragCompleted());
    }

    private void ApplyResultsPreviewOffset(double exactOffset)
    {
        var sv = _resultsScrollViewer ??= FindDescendant<ScrollViewer>(ResultsGrid);
        if (sv is null) return;
        sv.ScrollToVerticalOffset(Math.Clamp(exactOffset, 0.0, sv.ScrollableHeight));
    }

    private void UpdateResultsScrollPreviewPopup(ScrollBar scrollBar, Thumb thumb, int targetRow)
    {
        var count = _rows.Count;
        if (count <= 0)
        {
            _resultsScrollPopup.Hide();
            return;
        }

        var idx = Math.Clamp(targetRow, 0, count - 1);
        var title = _rows[idx].BaseTitle;
        var bucketIdx = AlphabetBuckets.ClassifyIndex(title);
        var bucket = (uint)bucketIdx < (uint)AlphabetBuckets.Labels.Length ? AlphabetBuckets.Labels[bucketIdx] : "#";
        _resultsScrollPopup.ShowOrUpdate(scrollBar, thumb, $"{bucket} · {idx + 1:N0} / {count:N0}", title);
    }

    private void OnWindowDeactivatedCancelResultsPreview(object? sender, EventArgs e)
    {
        if (_resultsScrollPreview.IsDragging || _resultsHorizontalScrollGuard.HasActiveDrag)
            CancelResultsDeferredScrollPreview();
    }

    private void OnResultsGridIsEnabledChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!ResultsGrid.IsEnabled &&
            (_resultsScrollPreview.IsDragging || _resultsHorizontalScrollGuard.HasActiveDrag))
            CancelResultsDeferredScrollPreview();
    }

    private void CancelResultsDeferredScrollPreview()
    {
        var wasDragging = _resultsScrollPreview.IsDragging || _scrollIconThrottle.IsThumbDragging;
        _resultsPreviewTimer.Stop();
        _resultsScrollPreview.Cancel();
        _resultsScrollPopup.Hide();
        _resultsVerticalScrollBar = null;
        _resultsVerticalThumb = null;
        _resultsHorizontalScrollGuard.Restore(ResultsGrid, _highPerformanceScrolling);
        if (wasDragging)
            ApplyIconTimerAction(_scrollIconThrottle.OnThumbDragCompleted());
    }

    internal static double GetBottomLoadThreshold(ScrollUnit unit)
        => unit == ScrollUnit.Item ? 2.0 : 48.0;

    private void ApplyHighPerformanceScrollingPolicy()
    {
        // Deferred thumb dragging + 100 ms preview refresh + position bubble keeps the thumb silky smooth
        // without blocking per-frame on DataGrid row recycling.
        ScrollViewer.SetIsDeferredScrollingEnabled(ResultsGrid, _highPerformanceScrolling);
        VirtualizingPanel.SetCacheLength(
            ResultsGrid,
            _highPerformanceScrolling ? new VirtualizationCacheLength(2, 4) : new VirtualizationCacheLength(20, 40));
        _resultsScrollPreview.SpeedThresholdRowsPer100Ms = _scrollPreviewThresholdRows;
        var previewIntervalMs = DeferredScrollPreviewController.NormalizeIntervalMs(_scrollPreviewIntervalMs);
        _resultsScrollPreview.PreviewIntervalMs = previewIntervalMs;
        if (_resultsPreviewTimer is not null)
            _resultsPreviewTimer.Interval = TimeSpan.FromMilliseconds(previewIntervalMs);
        _scrollIconThrottle.ResetPolicies(_loadIconsWhileDragging, _highPerformanceScrolling);
        if (!_highPerformanceScrolling)
            CancelResultsDeferredScrollPreview();
    }

    private void ApplyIconTimerAction(ScrollIconTimerAction action)
    {
        switch (action)
        {
            case ScrollIconTimerAction.Stop:
                _iconDebounceTimer.Stop();
                break;
            case ScrollIconTimerAction.EnsureNormal:
                if (_iconDebounceTimer.Interval.TotalMilliseconds != ScrollIconThrottleState.NormalDebounceMs)
                    _iconDebounceTimer.Interval = TimeSpan.FromMilliseconds(ScrollIconThrottleState.NormalDebounceMs);
                if (!_iconDebounceTimer.IsEnabled)
                    _iconDebounceTimer.Start();
                break;
            case ScrollIconTimerAction.SwitchToBurst:
                _iconDebounceTimer.Stop();
                _iconDebounceTimer.Interval = TimeSpan.FromMilliseconds(ScrollIconThrottleState.BurstDebounceMs);
                _iconDebounceTimer.Start();
                break;
            case ScrollIconTimerAction.EnsureBurst:
                if (_iconDebounceTimer.Interval.TotalMilliseconds != ScrollIconThrottleState.BurstDebounceMs)
                    _iconDebounceTimer.Interval = TimeSpan.FromMilliseconds(ScrollIconThrottleState.BurstDebounceMs);
                if (!_iconDebounceTimer.IsEnabled)
                    _iconDebounceTimer.Start();
                break;
            case ScrollIconTimerAction.DrainNow:
                _iconDebounceTimer.Stop();
                DrainPendingViewportIcons();
                break;
        }
    }

    private void OnResultsScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (Math.Abs(e.VerticalChange) > 0.01 || Math.Abs(e.ViewportHeightChange) > 0.01)
            ApplyIconTimerAction(_scrollIconThrottle.OnScrollChanged(Environment.TickCount64));

        if (_resultsScrollPreview.IsDragging) return;
        if (e.VerticalChange <= 0) return;
        TryLoadMoreIfNearBottom(e.ExtentHeight, e.VerticalOffset, e.ViewportHeight);
    }

    private void TryLoadMoreIfNearBottom(ScrollViewer? sv)
    {
        if (sv is null) return;
        TryLoadMoreIfNearBottom(sv.ExtentHeight, sv.VerticalOffset, sv.ViewportHeight);
    }

    private void TryLoadMoreIfNearBottom(double extentHeight, double verticalOffset, double viewportHeight)
    {
        if (!_ready || _displayLimit <= 0 || !_hasMoreRows || _loadingMore || _isShuttingDown || _shutdownCompleted)
            return;
        var threshold = GetBottomLoadThreshold(VirtualizingPanel.GetScrollUnit(ResultsGrid));
        if (extentHeight <= 0 || verticalOffset + viewportHeight < extentHeight - threshold)
            return;

        _ = LoadMoreRowsAsync();
    }

    private void CancelPendingLoadMore()
    {
        var prev = _loadMoreCts;
        if (prev is null) return;
        try { prev.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed */ }
    }

    private void CancelDetailLoad()
    {
        var prev = _detailCts;
        _detailCts = null;
        if (prev is null) return;
        try { prev.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed */ }
    }

    internal async Task LoadMoreRowsAsync()
    {
        if (!_ready || _displayLimit <= 0 || !_hasMoreRows || _loadingMore || _isShuttingDown || _shutdownCompleted)
            return;

        var db = Volatile.Read(ref _db);
        if (db is null) return;

        CancellationTokenSource loadMoreCts;
        try
        {
            loadMoreCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        _loadMoreCts = loadMoreCts;
        var loadToken = loadMoreCts.Token;
        _loadingMore = true;
        var version = Volatile.Read(ref _reloadVersion);
        var offset = _loadedSqlOffset;
        var limit = _displayLimit;
        var bundleMode = _bundleDisplayMode;
        var merge = bundleMode != IndexBundleDisplayMode.Off;
        var query = BuildQuery();

        try
        {
            var (pageCount, batch, batchCounts, batchFirstOffsets) = await Task.Run(() =>
            {
                var fetched = merge
                    ? db.SearchGroupedWithCancellation(query, limit, offset, includeSourceCount: true, skipSqlOrder: false, ct: loadToken)
                    : db.SearchWithCancellation(query, limit, offset, includeSourceCount: true, skipSqlOrder: false, ct: loadToken);
                var count = fetched.Count;
                if (bundleMode == IndexBundleDisplayMode.Adjacent && fetched.Count > 0)
                    fetched = db.ExpandGroupsBatchWithCancellation(query, fetched, isCollapsible: false, loadToken);

                var counts = new int[AlphabetBuckets.BucketCount];
                var firstOffsets = new int[AlphabetBuckets.BucketCount];
                AccumulateJumpBuckets(fetched, counts, firstOffsets);
                return (count, fetched, counts, firstOffsets);
            }, loadToken);
            if (loadToken.IsCancellationRequested || _isShuttingDown || _shutdownCompleted || version != Volatile.Read(ref _reloadVersion))
                return;

            var startIdx = _rows.Count;
            for (var i = 0; i < batch.Count; i++)
            {
                var row = batch[i];
                row.IsMultiSelected = _isMultiSelectMode && !row.IsGroup && _selectedIds.Contains(row.Id);
                if (row.IsMultiSelected) _selectedRows.Add(row);
                row.Visual = row.IsGroup ? DownloadRowVisual.None : _queue.GetVisual(row.Id);
                if (!_rowsByIdDirty) AddRowToIndex(row);
                if (!_rowIndexDirty) _rowIndexByRow[row] = startIdx + i;
            }
            if (batch.Count > 0)
            {
                var nextList = new List<IndexRow>(_rowList.Count + batch.Count);
                nextList.AddRange(_rowList);
                nextList.AddRange(batch);
                _rowList = nextList;
                _rows.ReplaceAll(_rowList, _rowIndexDirty ? null : _rowIndexByRow);
            }

            for (var b = 0; b < AlphabetBuckets.BucketCount; b++)
            {
                var added = batchCounts[b];
                if (added == 0) continue;
                _jumpCounts[b] += added;
                if (_jumpFirstIndices[b] < 0)
                    _jumpFirstIndices[b] = startIdx + batchFirstOffsets[b];
            }
            JumpBar.UpdateAvailability(_jumpCounts);

            _loadedSqlOffset += pageCount;
            _hasMoreRows = pageCount >= limit && _loadedSqlOffset < _activeTotal;
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer reload or window closing
        }
        catch (Exception ex)
        {
            if (!_isShuttingDown && !_shutdownCompleted && version == Volatile.Read(ref _reloadVersion))
                StatusText.Text = Strings.Format(nameof(Strings.Status_QueryFailedFormat), ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_loadMoreCts, loadMoreCts))
                _loadMoreCts = null;
            loadMoreCts.Dispose();
            if (version == Volatile.Read(ref _reloadVersion))
                _loadingMore = false;
        }
    }

    private IndexQuery BuildQuery()
    {
        var minOsText = _minOsText.Trim();
        var minOsNum = 0;
        if (minOsText.Length > 0 && IosVersionCatalog.TryParseVersionNum(minOsText, out var parsedOs))
            minOsNum = parsedOs;

        return new IndexQuery(
            SearchBox.Text ?? "",
            _deviceMask,
            minOsNum,
            _currentSort,
            _descending,
            _minOsOp,
            _searchScope.Clone(),
            _searchMatchMode,
            _advancedFilter.Clone());
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchBoxVisualState();
        if (string.IsNullOrEmpty(SearchBox.Text))
            _isSearchImeComposing = false;
        if (_isSearchImeComposing) return;
        ScheduleSearchDebounceIfReady();
    }

    private void ScheduleSearchDebounceIfReady()
    {
        if (!_ready) return;
        Volatile.Write(ref _searchInputTimestamp, Stopwatch.GetTimestamp());
        _debounceTrigger = "search";
        _debounce.Interval = TimeSpan.FromMilliseconds(SearchDebounceMs);
        _debounce.Stop();
        _debounce.Start();
    }

    private void OnSearchClearClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void UpdateSearchBoxVisualState()
    {
        var hasText = !string.IsNullOrEmpty(SearchBox.Text);
        SearchPlaceholder.Visibility = !hasText
            ? Visibility.Visible
            : Visibility.Collapsed;
        SearchClearButton.Visibility = hasText
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void OnSearchOptionsClick(object sender, RoutedEventArgs e)
    {
        SearchOptionsMenu.PlacementTarget = SearchOptionsButton;
        SearchOptionsMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        SearchOptionsMenu.IsOpen = true;
    }

    private void OnSearchOptionsMenuOpened(object sender, RoutedEventArgs e)
    {
        // 搜索选项菜单不显示字母助记键徽标（与去 Tag 同步）。
    }

    private void ClearAllFilters()
    {
        _debounce.Stop();
        _isSearchImeComposing = false;
        _suppressFilterEvents = true;
        try
        {
            SearchBox.Text = "";
            _deviceMask = 0;
            _minOsOp = MinOsOperator.LessOrEqual;
            _minOsText = "";
            _advancedFilter = new IndexAdvancedFilterState { Enabled = false };
            AdvancedFilterToggle.IsChecked = false;
        }
        finally
        {
            _suppressFilterEvents = false;
        }

        UpdateSearchBoxVisualState();
        UpdateAdvancedFilterButton();
        var snapshot = _advancedFilter.Clone();
        _ = Task.Run(() =>
        {
            try { IndexerSettings.SaveAdvancedFilter(snapshot); } catch { /* best-effort: background UI preference save */ }
        });
        StatusText.Text = Strings.Status_FiltersCleared;
        if (_ready) _ = ReloadAsync();
    }

    private void OnSearchScopePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressFilterEvents || e.PropertyName is nameof(IndexSearchScope.IsEmpty) or nameof(IndexSearchScope.Fields))
            return;

        var snapshot = _searchScope.Clone();
        _ = Task.Run(() =>
        {
            try { IndexerSettings.SaveSearchScope(snapshot); } catch { /* best-effort: background UI preference save or link launch */ }
        });
        if (_ready) _ = ReloadAsync();
    }

    private void OnSearchModeContains(object sender, RoutedEventArgs e) => SetSearchMatchMode(IndexSearchMatchMode.Contains);
    private void OnSearchModePrefix(object sender, RoutedEventArgs e) => SetSearchMatchMode(IndexSearchMatchMode.Prefix);
    private void OnSearchModeExact(object sender, RoutedEventArgs e) => SetSearchMatchMode(IndexSearchMatchMode.Exact);

    private void SetSearchMatchMode(IndexSearchMatchMode mode)
    {
        SearchOptionsMenuHelper.ApplyMatchModeSelection(
            ModeContains,
            ModePrefix,
            ModeExact,
            (TextSearchMatchMode)_searchMatchMode,
            (TextSearchMatchMode)mode,
            next =>
            {
                _searchMatchMode = (IndexSearchMatchMode)next;
                _ = Task.Run(() =>
                {
                    try { IndexerSettings.SaveSearchMatchMode(_searchMatchMode); } catch { /* best-effort: background UI preference save or link launch */ }
                });
                if (_ready) _ = ReloadAsync();
            });
    }

    private void SyncSearchModeMenuChecks()
        => SearchOptionsMenuHelper.SyncMatchModeItems(ModeContains, ModePrefix, ModeExact, (TextSearchMatchMode)_searchMatchMode);

    private void OnAdvancedFilterToggleChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressFilterEvents) return;
        _advancedFilter.Enabled = AdvancedFilterToggle.IsChecked == true;
        UpdateAdvancedFilterButton();
        var snapshot = _advancedFilter.Clone();
        _ = Task.Run(() =>
        {
            try { IndexerSettings.SaveAdvancedFilter(snapshot); } catch { /* best-effort: background UI preference save or link launch */ }
        });
        if (_ready) _ = ReloadAsync();
    }

    private void OnAdvancedFilterClick(object sender, RoutedEventArgs e)
    {
        var menu = BuildQuickFilterMenu();
        QuickFilterMenuHost.OpenAt(AdvancedFilterButton, menu, UpdateAdvancedFilterButton);
    }

    internal ContextMenu BuildQuickFilterMenu()
    {
        var menu = new ContextMenu();
        var shared = ToSharedFilter(_advancedFilter);

        QuickFilterMenuHost.AddSingleChoiceSubmenu(
            menu,
            Strings.Filter_Quick_DeviceSection,
            toolTip: null,
            tag: "D",
            options:
            [
                new(0, Strings.Filter_Device_MergedAll),
                new(2, "iPhone"),
                new(4, "iPad"),
            ],
            currentValue: _deviceMask,
            onSelected: mask =>
            {
                if (_deviceMask == mask) return;
                _deviceMask = mask;
                UpdateAdvancedFilterButton();
                if (_ready) _ = ReloadAsync();
            },
            isActive: _deviceMask != 0);

        var minOsOpCombo = new ComboBox
        {
            Width = 44,
            Height = 22,
            FontSize = 11,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = Strings.MinOs_OperatorToolTip,
        };
        MinOsOperator[] minOsOps =
        [
            MinOsOperator.LessOrEqual,
            MinOsOperator.Less,
            MinOsOperator.Equal,
            MinOsOperator.GreaterOrEqual,
            MinOsOperator.Greater,
        ];
        foreach (var op in minOsOps)
        {
            var item = new ComboBoxItem { Content = IosVersionCatalog.Symbol(op), Tag = op };
            minOsOpCombo.Items.Add(item);
            if (op == _minOsOp) minOsOpCombo.SelectedItem = item;
        }
        minOsOpCombo.SelectionChanged += (_, _) =>
        {
            if (minOsOpCombo.SelectedItem is ComboBoxItem { Tag: MinOsOperator selectedOp } && _minOsOp != selectedOp)
            {
                _minOsOp = selectedOp;
                if (!string.IsNullOrWhiteSpace(_minOsText) && _ready)
                    _ = ReloadAsync();
            }
        };

        var minOsSub = QuickFilterMenuHost.AddTextInputSubmenu(
            menu,
            Strings.Toolbar_MinIos,
            tag: "O",
            currentValue: _minOsText,
            placeholderToolTip: $"{Strings.Toolbar_VersionPlaceholder} — {Strings.MinOs_InputToolTip}",
            applyText: Strings.Filter_Quick_SizeApply,
            clearText: Strings.MinOs_Any,
            quickPresets:
            [
                ("4.0", "4.0"),
                ("5.0", "5.0"),
                ("6.0", "6.0"),
                ("7.0", "7.0"),
                ("8.0", "8.0"),
                ("9.0", "9.0"),
                ("10.0", "10.0"),
            ],
            onApply: raw =>
            {
                var trimmed = raw.Trim();
                if (trimmed.Length > 0 && !IosVersionCatalog.TryParseVersionNum(trimmed, out _))
                {
                    StatusText.Text = Strings.MinOs_InvalidTooltip;
                    return;
                }
                _minOsText = trimmed;
                UpdateAdvancedFilterButton();
                if (_ready) _ = ReloadAsync();
            },
            leadingControl: minOsOpCombo);
        minOsSub.ToolTip = Strings.MinOs_DropdownToolTip;

        QuickFilterMenuHost.AddSingleChoiceSubmenu(
            menu,
            Strings.Filter_Quick_BundleModeSection,
            toolTip: Strings.Toolbar_BundleModeToolTip,
            tag: "B",
            options:
            [
                new(IndexBundleDisplayMode.Collapsed, Strings.Toolbar_BundleModeCollapsed),
                new(IndexBundleDisplayMode.Adjacent, Strings.Toolbar_BundleModeAdjacent),
                new(IndexBundleDisplayMode.Off, Strings.Toolbar_BundleModeOff),
            ],
            currentValue: _bundleDisplayMode,
            onSelected: SetBundleDisplayMode);

        menu.Items.Add(new Separator());

        if (!shared.Enabled && shared.HasAnyActiveCondition())
            QuickFilterMenuHost.AddMasterSwitchOffNotice(menu, Strings.Filter_Quick_MasterSwitchOff);

        var (sizeMin, sizeMax, sizeMaxExclusive) = shared.GetQuickSizeRange(IndexFilterColumn.SizeMb);
        QuickFilterMenuHost.AddSizeRangeSubmenu(
            menu,
            Strings.Column_Size,
            tag: "Z",
            presets:
            [
                new(Strings.Filter_Quick_SizeAny, "", "", false),
                new(Strings.Filter_Quick_SizeUnder50, "", "50", true),
                new(Strings.Filter_Quick_Size50To200, "50", "200", true),
                new(Strings.Filter_Quick_Size200To1024, "200", "1024", true),
                new(Strings.Filter_Quick_SizeOver1024, "1024", "", false),
            ],
            currentMin: sizeMin,
            currentMax: sizeMax,
            currentMaxExclusive: sizeMaxExclusive,
            lockedInOtherGroup: shared.IsQuickColumnInOtherGroup(IndexFilterColumn.SizeMb),
            lockedSuffix: Strings.Filter_Quick_ConfiguredInOtherGroup,
            minHint: Strings.Filter_Quick_SizeMinHint,
            maxHint: Strings.Filter_Quick_SizeMaxHint,
            applyText: Strings.Filter_Quick_SizeApply,
            onApply: (minRaw, maxRaw, maxExclusive) =>
            {
                if (!shared.TrySetQuickSizeRange(IndexFilterColumn.SizeMb, minRaw, maxRaw, maxExclusive))
                {
                    StatusText.Text = Strings.Filter_Quick_InvalidSizeRange;
                    return false;
                }
                ApplyQuickFilterEdit(shared);
                return true;
            });

        if (_distinctCategories.Count > 0)
        {
            var catOptions = _distinctCategories.Select(c => (c, c)).ToArray();
            QuickFilterMenuHost.AddMultiChoiceSubmenu(
                menu,
                Strings.Column_Category,
                tag: "G",
                options: catOptions,
                selected: shared.GetQuickSelected(IndexFilterColumn.Category),
                lockedInOtherGroup: shared.IsQuickColumnInOtherGroup(IndexFilterColumn.Category),
                lockedSuffix: Strings.Filter_Quick_ConfiguredInOtherGroup,
                onToggle: (value, isChecked) =>
                {
                    if (!shared.ToggleQuickSelected(IndexFilterColumn.Category, value, isChecked))
                        return null;
                    ApplyQuickFilterEdit(shared);
                    return shared.GetQuickSelected(IndexFilterColumn.Category).Count;
                });
        }

        menu.Items.Add(new Separator());

        var canClearQuick = _deviceMask != 0
            || !string.IsNullOrWhiteSpace(_minOsText)
            || shared.HasActiveQuickFilters(QuickFilterColumns);
        QuickFilterMenuHost.AddClearAndAdvancedFooter(
            menu,
            Strings.Filter_Quick_Clear,
            canClearQuick,
            ClearQuickFilters,
            Strings.Filter_Quick_AdvancedDialog,
            OpenAdvancedFilterDialog);

        QuickFilterMenuHost.FinalizeMenu(menu, MenuShortcutIcons.ApplyFromTags);
        return menu;
    }

    private void ClearQuickFilters()
    {
        var shared = ToSharedFilter(_advancedFilter);
        shared.ClearQuickFilters(QuickFilterColumns);
        _deviceMask = 0;
        _minOsOp = MinOsOperator.LessOrEqual;
        _minOsText = "";
        ApplyAdvancedFilterState(FromSharedFilter(shared));
    }

    private void OpenAdvancedFilterDialog()
    {
        var dialog = new IndexAdvancedFilterWindow(_advancedFilter, applied =>
        {
            if (applied.Groups.Count > 0 && !applied.Enabled)
                applied.Enabled = true;
            ApplyAdvancedFilterState(applied);
        }, this);
        dialog.ShowDialog();
    }

    /// <summary>
    /// 快捷筛选菜单回调专用：SharedAdvancedFilterState 的编辑方法会把 Enabled 重置为 HasAnyActiveCondition()，
    /// 这里显式保留当前总开关状态，确保总开关关闭时编辑条件不会把 Enabled 强行改回 true。
    /// </summary>
    private void ApplyQuickFilterEdit(SharedAdvancedFilterState<IndexFilterColumn> shared)
    {
        var next = FromSharedFilter(shared);
        next.Enabled = _advancedFilter.Enabled;
        ApplyAdvancedFilterState(next);
    }

    private void ApplyAdvancedFilterState(IndexAdvancedFilterState next)
    {
        _advancedFilter = next;
        _suppressFilterEvents = true;
        try
        {
            AdvancedFilterToggle.IsChecked = _advancedFilter.Enabled;
        }
        finally
        {
            _suppressFilterEvents = false;
        }
        UpdateAdvancedFilterButton();
        var snapshot = _advancedFilter.Clone();
        _ = Task.Run(() =>
        {
            try { IndexerSettings.SaveAdvancedFilter(snapshot); } catch { /* best-effort: background UI preference save or link launch */ }
        });
        if (_ready) _ = ReloadAsync();
    }

    private static SharedAdvancedFilterState<IndexFilterColumn> ToSharedFilter(IndexAdvancedFilterState source)
    {
        var target = new SharedAdvancedFilterState<IndexFilterColumn>
        {
            Enabled = source.Enabled,
            GroupJoin = SharedFilterJoin.And,
        };
        foreach (var group in source.Groups)
        {
            var sg = new SharedFilterGroup<IndexFilterColumn>
            {
                Join = group.Join == IndexFilterJoin.Or ? SharedFilterJoin.Or : SharedFilterJoin.And,
            };
            foreach (var c in group.Conditions)
            {
                sg.Conditions.Add(new SharedFilterCondition<IndexFilterColumn>
                {
                    Column = c.Column,
                    Enabled = c.Enabled,
                    TextMode = c.TextMode == IndexTextFilterMode.Exact ? SharedTextFilterMode.Exact : SharedTextFilterMode.Contains,
                    Text = c.Text,
                    Min = c.Min,
                    Max = c.Max,
                    MaxExclusive = c.MaxExclusive,
                    Selected = [.. c.Selected],
                });
            }
            target.Groups.Add(sg);
        }
        return target;
    }

    private static IndexAdvancedFilterState FromSharedFilter(SharedAdvancedFilterState<IndexFilterColumn> source)
    {
        var target = new IndexAdvancedFilterState { Enabled = source.Enabled };
        foreach (var sg in source.Groups)
        {
            var group = new IndexAdvancedFilterGroup
            {
                Join = sg.Join == SharedFilterJoin.Or ? IndexFilterJoin.Or : IndexFilterJoin.And,
            };
            foreach (var sc in sg.Conditions)
            {
                group.Conditions.Add(new IndexAdvancedFilterCondition
                {
                    Column = sc.Column,
                    Enabled = sc.Enabled,
                    TextMode = sc.TextMode == SharedTextFilterMode.Exact ? IndexTextFilterMode.Exact : IndexTextFilterMode.Contains,
                    Text = sc.Text,
                    Min = sc.Min,
                    Max = sc.Max,
                    MaxExclusive = sc.MaxExclusive,
                    Selected = [.. sc.Selected],
                });
            }
            if (group.Conditions.Count > 0)
                target.Groups.Add(group);
        }
        return target;
    }

    private void UpdateAdvancedFilterButton()
    {
        // 用户要求：存在自定义筛选条件时圆点常亮（不随总开关勾选状态隐藏）
        var hasActive = _deviceMask != 0
            || !string.IsNullOrWhiteSpace(_minOsText)
            || _advancedFilter.HasAnyActiveCondition;
        QuickFilterMenuHost.UpdateFilterButtonIndicator(AdvancedFilterButton, Strings.Filter_Button, hasActive, activeTag: null);
        var count = _advancedFilter.DefinedConditionCount;
        AdvancedFilterButton.ToolTip = count > 0
            ? $"{Strings.Filter_ButtonToolTip} ({count})"
            : Strings.Filter_ButtonToolTip;
    }

    internal void SetBundleDisplayMode(IndexBundleDisplayMode mode)
    {
        if (_bundleDisplayMode == mode) return;
        _bundleDisplayMode = mode;
        var modeSnapshot = _bundleDisplayMode;
        _ = Task.Run(() =>
        {
            try { IndexerSettings.SaveBundleDisplayMode(modeSnapshot); } catch { /* best-effort: background UI preference save or link launch */ }
        });
        if (_ready) _ = ReloadAsync();
    }

    private async void OnResultsGridSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        if (!_columnKeys.TryGetValue(e.Column, out var key)) return;
        var targetSort = SortFromColumnKey(key);
        if (targetSort is null) return;

        if (_currentSort == targetSort.Value)
        {
            _descending = !_descending;
        }
        else
        {
            _currentSort = targetSort.Value;
            _descending = targetSort.Value == IndexSort.Size;
        }
        SyncSortIndicators();
        _pendingReloadTrigger = "sort";
        await ReloadAsync();
    }

    private static IndexSort? SortFromColumnKey(string key) => key switch
    {
        IndexGridColumns.Title => IndexSort.Title,
        IndexGridColumns.BundleId => IndexSort.BundleId,
        IndexGridColumns.Version => IndexSort.Version,
        IndexGridColumns.MinOs => IndexSort.MinOs,
        IndexGridColumns.DeviceFamily => IndexSort.DeviceFamily,
        IndexGridColumns.Size => IndexSort.Size,
        IndexGridColumns.Category => IndexSort.Category,
        _ => null,
    };

    private void SyncSortIndicators()
    {
        var direction = _descending ? ListSortDirection.Descending : ListSortDirection.Ascending;
        foreach (var column in ResultsGrid.Columns)
        {
            if (!_columnKeys.TryGetValue(column, out var key)) continue;
            var colSort = SortFromColumnKey(key);
            column.SortDirection = colSort == _currentSort ? direction : null;
        }
    }

    // ── 列配置与行高（对齐 LibraryColumns / MainWindow.xaml.cs） ───────────────

    private void ApplyIndexColumns(IReadOnlyList<IndexGridColumnState> states)
    {
        ResultsGrid.Columns.Clear();
        _columnKeys.Clear();

        foreach (var state in states)
        {
            var column = BuildColumn(state.Key);
            if (column is null) continue;
            if (state.Key != IndexGridColumns.Icon)
            {
                column.Width = new DataGridLength(state.Width, DataGridLengthUnitType.Pixel);
                var spec = IndexGridColumns.Find(state.Key);
                if (spec is not null) column.MinWidth = spec.MinWidth;
            }
            column.Visibility = state.Visible ? Visibility.Visible : Visibility.Collapsed;
            _columnKeys[column] = state.Key;
            ResultsGrid.Columns.Add(column);
        }

        EnsureResultsPrefixOrder();
        ApplyIconColumnWidth();
        SyncSortIndicators();
    }

    private DataGridColumn? BuildColumn(string key) => key switch
    {
        IndexGridColumns.Icon => BuildIconColumn(),
        IndexGridColumns.Title => BuildTextColumn(key, Strings.Column_Title, nameof(IndexRow.DisplayTitle), canSort: true),
        IndexGridColumns.BundleId => BuildTextColumn(key, "BundleId", nameof(IndexRow.BundleId), canSort: true),
        IndexGridColumns.Version => BuildTextColumn(key, Strings.Column_Version, nameof(IndexRow.VersionText), canSort: true),
        IndexGridColumns.MinOs => BuildTextColumn(key, "iOS", nameof(IndexRow.MinOsText), canSort: true),
        IndexGridColumns.DeviceFamily => BuildTextColumn(key, Strings.Column_DeviceFamily, nameof(IndexRow.DeviceFamilyText), canSort: true),
        IndexGridColumns.Size => BuildTextColumn(key, Strings.Column_Size, nameof(IndexRow.SizeText), canSort: true, rightAlign: true),
        IndexGridColumns.Category => BuildTextColumn(key, Strings.Column_Category, nameof(IndexRow.CategoryText), canSort: true),
        _ => null,
    };

    private DataGridColumn BuildIconColumn() => new DataGridTemplateColumn
    {
        Header = "",
        CellTemplate = (DataTemplate)FindResource("IconCellTemplate"),
        CellStyle = (Style)FindResource("IndexIconCellStyle"),
        CanUserSort = false,
        CanUserResize = false,
        CanUserReorder = false,
        Width = new DataGridLength(_rowHeight, DataGridLengthUnitType.Pixel),
        MinWidth = _rowHeight,
        SortMemberPath = IndexGridColumns.Icon,
    };

    private void EnsureResultsPrefixOrder()
    {
        var iconCol = ResultsGrid.Columns.FirstOrDefault(c => _columnKeys.TryGetValue(c, out var k) && k == IndexGridColumns.Icon);
        if (iconCol is not null && iconCol.DisplayIndex != 0)
            iconCol.DisplayIndex = 0;
    }

    private void OnResultsColumnReordering(object? sender, DataGridColumnReorderingEventArgs e)
    {
        if (_columnKeys.TryGetValue(e.Column, out var key) && key == IndexGridColumns.Icon)
            e.Cancel = true;
    }

    private void OnResultsColumnReordered(object? sender, DataGridColumnEventArgs e)
    {
        EnsureResultsPrefixOrder();
        IdeviceShared.ThemeEffects.UpdateFixedColumnGrippers(ResultsGrid);
    }

    private static readonly DependencyProperty LazyToolTipExtractorProperty =
        DependencyProperty.RegisterAttached(
            "LazyToolTipExtractor",
            typeof(Func<IndexRow, string?>),
            typeof(MainWindow),
            new PropertyMetadata(null));

    private DataGridTextColumn BuildTextColumn(string key, string header, string path, bool canSort, bool rightAlign = false)
    {
        var baseStyle = (Style)FindResource("IndexTextStyle");
        var style = new Style(typeof(TextBlock), baseStyle);
        if (key == IndexGridColumns.Title)
        {
            style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Binding(nameof(IndexRow.TitleMargin)) { Mode = BindingMode.OneWay }));
            style.Setters.Add(new Setter(TextBlock.FontWeightProperty, new Binding(nameof(IndexRow.TitleFontWeight)) { Mode = BindingMode.OneWay }));
        }
        if (rightAlign)
        {
            style.Setters.Add(new Setter(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Right));
            style.Setters.Add(new Setter(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0)));
        }

        var column = new DataGridTextColumn
        {
            Header = header,
            Binding = new Binding(path) { Mode = BindingMode.OneWay },
            SortMemberPath = key,
            CanUserSort = canSort,
            ElementStyle = style,
        };
        column.SetValue(LazyToolTipExtractorProperty, CreateToolTipExtractor(key));
        return column;
    }

    private static Func<IndexRow, string?> CreateToolTipExtractor(string key) => key switch
    {
        IndexGridColumns.Title => static r => r.DisplayTitle,
        IndexGridColumns.BundleId => static r => r.BundleId,
        IndexGridColumns.Version => static r => r.VersionText,
        IndexGridColumns.MinOs => static r => r.MinOsText,
        IndexGridColumns.DeviceFamily => static r => r.DeviceFamilyText,
        IndexGridColumns.Size => static r => r.SizeText,
        IndexGridColumns.Category => static r => r.CategoryText,
        _ => static r => r.DisplayTitle,
    };

    private void OnResultsGridToolTipOpening(object sender, ToolTipEventArgs e)
    {
        var hit = Mouse.DirectlyOver as DependencyObject;
        var cell = FindAncestor<DataGridCell>(hit);
        if (cell is null || cell.DataContext is not IndexRow row)
        {
            e.Handled = true;
            return;
        }

        var extractor = (Func<IndexRow, string?>?)cell.Column?.GetValue(LazyToolTipExtractorProperty);
        var tip = extractor?.Invoke(row);
        if (string.IsNullOrEmpty(tip))
        {
            e.Handled = true;
            return;
        }

        ResultsGrid.ToolTip = tip;
    }

    private void ApplyIconColumnWidth()
    {
        foreach (var column in ResultsGrid.Columns)
        {
            if (!_columnKeys.TryGetValue(column, out var key) || key != IndexGridColumns.Icon) continue;
            var width = _rowHeight;
            column.MinWidth = width;
            column.Width = new DataGridLength(width, DataGridLengthUnitType.Pixel);
        }
    }

    private void SetRowHeight(double value)
    {
        _rowHeight = IndexGridColumns.ClampRowHeight(value);
        ResultsGrid.RowHeight = _rowHeight;
        if (Application.Current is { } appFont)
            AppTheme.ApplyFontSizeResources(appFont.Resources, AppTheme.ActiveConfig.FontSize, _rowHeight);
        ApplyIconColumnWidth();
    }

    private IReadOnlyList<IndexGridColumnState> CaptureIndexColumns()
    {
        var entries = new List<IndexGridColumnEntry>(ResultsGrid.Columns.Count);
        foreach (var column in ResultsGrid.Columns)
        {
            if (!_columnKeys.TryGetValue(column, out var key)) continue;
            var width = double.IsNaN(column.ActualWidth) || column.ActualWidth <= 0
                ? column.Width.DisplayValue
                : column.ActualWidth;
            entries.Add(new IndexGridColumnEntry(key, column.DisplayIndex, Math.Round(width, 1),
                column.Visibility == Visibility.Visible));
        }
        return IndexGridColumns.OrderForSave(entries);
    }

    // ── 双击入队 / 多选拖动 / 右键菜单（复制自 MainWindow.xaml.cs） ───────────

    private void OnResultsPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = FindRowFromSource(e.OriginalSource);
        if (row is null) return;

        if (_isMultiSelectMode)
        {
            ClearArmedRow();
            ResultsGrid.SelectedItem = null;
            if (row.IsGroup)
            {
                if (row.IsGroupCollapsible)
                    _ = ToggleGroupExpandAsync(row);
                e.Handled = true;
                return;
            }
            if (MultiSelectInputHelper.IsShiftClick(Keyboard.Modifiers))
            {
                SelectIndexRange(_multiSelectAnchor ?? row, row);
                _multiSelectAnchor = row;
                e.Handled = true;
                return;
            }
            _dragCandidateRow = row;
            _dragLastRow = null;
            _dragStartPoint = e.GetPosition(ResultsGrid);
            _dragMoved = false;
            _dragPrevFirst = -1;
            _dragPrevLast = -1;
            _baseDragSelection = BuildDragBaseSelection();
            EnsureRowIndexLookup();
            _dragAnchorIndex = _rowIndexByRow.TryGetValue(row, out var idx) ? idx : -1;
            _multiSelectAnchor = row;
            ResultsGrid.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (row.IsGroup)
        {
            if (row.IsGroupCollapsible)
            {
                ClearArmedRow();
                ResultsGrid.SelectedItem = row;
                _ = ToggleGroupExpandAsync(row);
                e.Handled = true;
            }
            return;
        }

        if (MultiSelectInputHelper.IsCtrlClick(Keyboard.Modifiers))
        {
            ClearArmedRow();
            var previous = ResultsGrid.SelectedItem as IndexRow;
            EnterIndexMultiSelectWithPair(previous, row);
            _multiSelectAnchor = row;
            e.Handled = true;
            return;
        }

        if (MultiSelectInputHelper.IsShiftClick(Keyboard.Modifiers))
        {
            ClearArmedRow();
            var previous = ResultsGrid.SelectedItem as IndexRow ?? _multiSelectAnchor;
            EnterIndexMultiSelectRange(previous, row);
            _multiSelectAnchor = row;
            e.Handled = true;
            return;
        }

        _multiSelectAnchor = row;

        var column = FindColumnFromSource(e.OriginalSource);
        var now = Environment.TickCount64;
        if (ReferenceEquals(row, _armedRow) && ReferenceEquals(column, _armedColumn) &&
            DoubleClickState.IsSecondClick(_armedAtMs, now))
        {
            ClearArmedRow();
            EnqueueSingleRow(row);
            e.Handled = true;
            return;
        }

        ArmRow(row, column, now);
    }

    private void OnResultsPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_dragCandidateRow is null || e.LeftButton != MouseButtonState.Pressed) return;
        var pos = e.GetPosition(ResultsGrid);
        if (!_dragMoved)
        {
            if (Math.Abs(pos.X - _dragStartPoint.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(pos.Y - _dragStartPoint.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;
            _dragMoved = true;
        }

        var current = FindRowAtPoint(pos)?.Item as IndexRow;
        if (current is not null && !ReferenceEquals(current, _dragLastRow))
        {
            _dragLastRow = current;
            if (_dragAnchorIndex >= 0 && _rowIndexByRow.TryGetValue(current, out var currentIndex))
            {
                MultiSelectRange.ApplyIncremental(
                    _rows,
                    _dragAnchorIndex,
                    currentIndex,
                    ref _dragPrevFirst,
                    ref _dragPrevLast,
                    _baseDragSelection,
                    static r => r.IsGroup,
                    (r, isSelected) =>
                    {
                        if (isSelected)
                        {
                            _selectedIds.Add(r.Id);
                            _selectedRows.Add(r);
                        }
                        else
                        {
                            _selectedIds.Remove(r.Id);
                            _selectedRows.Remove(r);
                        }
                    });
                UpdateMultiSelectButtons();
            }
            else if (MultiSelectRange.Apply(_rows, _dragCandidateRow, current, _baseDragSelection, static r => r.IsGroup))
            {
                SyncSelectedIdsFromVisibleRows();
                UpdateMultiSelectButtons();
            }
        }
        e.Handled = true;
    }

    private void OnResultsPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var candidate = _dragCandidateRow;
        var moved = _dragMoved;
        _dragCandidateRow = null;
        _dragLastRow = null;
        _dragMoved = false;
        _dragAnchorIndex = -1;
        _dragPrevFirst = -1;
        _dragPrevLast = -1;
        _baseDragSelection.Clear();
        if (ResultsGrid.IsMouseCaptured) ResultsGrid.ReleaseMouseCapture();
        if (candidate is null) return;
        if (!moved) ToggleRowMultiSelect(candidate);
        ResultsGrid.SelectedItem = null;
        e.Handled = true;
    }

    private void OnResultsLostMouseCapture(object sender, MouseEventArgs e)
    {
        _dragCandidateRow = null;
        _dragLastRow = null;
        _dragMoved = false;
        _dragAnchorIndex = -1;
        _dragPrevFirst = -1;
        _dragPrevLast = -1;
        _baseDragSelection.Clear();
    }

    private void OnResultsPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var row = FindRowFromSource(e.OriginalSource);
        if (row is null)
        {
            if (ResultsGrid.ContextMenu is { } menu) menu.IsOpen = false;
            ResultsGrid.ContextMenu = null;
            e.Handled = true;
            return;
        }

        if (_isMultiSelectMode)
        {
            if (!row.IsGroup && !row.IsMultiSelected) ToggleRowMultiSelect(row);
        }
        else if (!ReferenceEquals(ResultsGrid.SelectedItem, row))
        {
            ResultsGrid.SelectedItem = row;
        }

        ResultsGrid.ContextMenu = BuildRowContextMenu(row);
    }

    private void OnResultsContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.CursorLeft < 0 || e.CursorTop < 0)
        {
            if (ResultsGrid.SelectedItem is IndexRow row)
            {
                ResultsGrid.ContextMenu = BuildRowContextMenu(row);
            }
            else
            {
                ResultsGrid.ContextMenu = null;
                e.Handled = true;
            }
        }
        else if (ResultsGrid.ContextMenu is null)
        {
            e.Handled = true;
        }
    }

    private ContextMenu BuildRowContextMenu(IndexRow row)
    {
        var menu = new ContextMenu();

        if (row.IsGroup)
        {
            if (row.IsGroupCollapsible)
            {
                var toggleGroupItem = new MenuItem
                {
                    Header = row.IsExpanded ? Strings.ContextMenu_CollapseGroup : Strings.ContextMenu_ExpandGroup,
                    Tag = ContextMenuTags.ToggleExpand,
                };
                toggleGroupItem.Click += (_, _) => _ = ToggleGroupExpandAsync(row);
                menu.Items.Add(toggleGroupItem);
            }
        }
        else
        {
            var enqueueItem = new MenuItem
            {
                Header = Strings.ContextMenu_Enqueue,
                Tag = "D",
                IsEnabled = _aria2Ready,
            };
            enqueueItem.Click += (_, _) => EnqueueSingleRow(row);
            menu.Items.Add(enqueueItem);
        }

        if (_isMultiSelectMode || _selectedIds.Count > 0)
        {
            var batchItem = new MenuItem
            {
                Header = Strings.Format(nameof(Strings.ContextMenu_EnqueueSelectedFormat), _selectedIds.Count),
                Tag = "S",
                IsEnabled = _aria2Ready && _selectedIds.Count > 0,
            };
            batchItem.Click += (_, _) => _ = EnqueueSelectedRowsAsync();
            menu.Items.Add(batchItem);
        }

        menu.Items.Add(new Separator());
        QuickFilterMenuHost.AddCopySubmenu(
            menu,
            Strings.ContextMenu_Copy,
            [
                (Strings.ContextMenu_CopyName, ContextMenuTags.CopyName, row.BaseTitle),
                (Strings.ContextMenu_CopyBundleId, ContextMenuTags.CopyBundleId, row.BundleId),
                (Strings.ContextMenu_CopyVersion, ContextMenuTags.CopyVersion, row.VersionText),
                (Strings.ContextMenu_CopyMinOs, "O", row.MinOsText),
                ("-", "", null),
                (Strings.ContextMenu_CopyRow, ContextMenuTags.CopyRow, FormatIndexRowForCopy(row)),
            ],
            copied => StatusText.Text = Strings.Format(nameof(Strings.Status_CopiedFormat), copied));

        menu.Items.Add(new Separator());
        QuickFilterMenuHost.AddRowHeightSubmenu(
            menu,
            Strings.ContextMenu_RowHeight,
            "H",
            _rowHeight,
            GetRowHeightPresets(),
            SetRowHeight);

        if (_selectedIds.Count > 0)
        {
            menu.Items.Add(new Separator());
            var clearItem = new MenuItem
            {
                Header = Strings.ContextMenu_ClearSelection,
                Tag = "Z",
            };
            clearItem.Click += (_, _) => ClearMultiSelection();
            menu.Items.Add(clearItem);
        }

        menu.Items.Add(new Separator());
        var multiSelectItem = new MenuItem
        {
            Header = _isMultiSelectMode ? Strings.ContextMenu_ExitMultiSelect : Strings.ContextMenu_EnterMultiSelect,
            Tag = ContextMenuTags.MultiSelect,
        };
        multiSelectItem.Click += OnToggleMultiSelectClick;
        menu.Items.Add(multiSelectItem);

        QuickFilterMenuHost.FinalizeMenu(menu, MenuShortcutIcons.ApplyFromTags);
        return menu;
    }

    private static (string Label, string Tag, double Height)[] GetRowHeightPresets() =>
    [
        (Strings.RowHeight_Small, "S", IndexGridColumns.RowHeightSmall),
        (Strings.RowHeight_Medium, "M", IndexGridColumns.RowHeightMedium),
        (Strings.RowHeight_Large, "L", IndexGridColumns.RowHeightLarge),
    ];

    private void AddRowHeightItems(ItemsControl parent)
    {
        foreach (var (label, tag, height) in GetRowHeightPresets())
        {
            var captured = height;
            var item = new MenuItem
            {
                Header = label,
                Tag = tag,
                IsCheckable = true,
                IsChecked = Math.Abs(_rowHeight - captured) < 0.5,
            };
            item.Click += (_, _) => SetRowHeight(captured);
            parent.Items.Add(item);
        }
    }

    internal async Task ToggleGroupExpandAsync(IndexRow groupRow)
    {
        if (!groupRow.IsGroup || !groupRow.IsGroupCollapsible || string.IsNullOrWhiteSpace(groupRow.GroupKey)) return;

        var groupIdx = FindRowPosition(groupRow);
        if (groupIdx < 0) return;

        if (groupRow.IsExpanded)
        {
            var removeCount = 0;
            while (groupIdx + 1 + removeCount < _rows.Count &&
                   _rows[groupIdx + 1 + removeCount].IsGroupMember &&
                   string.Equals(_rows[groupIdx + 1 + removeCount].GroupKey, groupRow.GroupKey, StringComparison.OrdinalIgnoreCase))
            {
                _selectedRows.Remove(_rows[groupIdx + 1 + removeCount]);
                removeCount++;
            }
            if (removeCount > 0)
            {
                if (!_rowsByIdDirty)
                {
                    for (var i = 0; i < removeCount; i++)
                        RemoveRowFromIndex(_rows[groupIdx + 1 + i]);
                }
                var nextList = new List<IndexRow>(_rowList.Count - removeCount);
                nextList.AddRange(_rowList.GetRange(0, groupIdx + 1));
                var tailStart = groupIdx + 1 + removeCount;
                nextList.AddRange(_rowList.GetRange(tailStart, _rowList.Count - tailStart));
                _rowList = nextList;
                if (!_rowIndexDirty)
                {
                    for (var i = 0; i < removeCount; i++)
                        _rowIndexByRow.Remove(_rows[groupIdx + 1 + i]);
                    for (var i = groupIdx + 1; i < _rowList.Count; i++)
                        _rowIndexByRow[_rowList[i]] = i;
                }
                _rows.ReplaceAll(_rowList, _rowIndexDirty ? null : _rowIndexByRow);
                AdjustJumpFirstIndicesAfter(groupIdx, -removeCount);
            }
            groupRow.IsExpanded = false;
            groupRow.IsGroupEnd = true;
            IdeviceShared.ThemeEffects.SyncHoverAfterLayout(ResultsGrid);
            return;
        }

        if (!_expandingGroups.Add(groupRow.GroupKey)) return;

        var db = Volatile.Read(ref _db);
        if (db is null)
        {
            _expandingGroups.Remove(groupRow.GroupKey);
            return;
        }

        var version = Volatile.Read(ref _reloadVersion);
        var query = BuildQuery();
        try
        {
            var members = await Task.Run(() => db.GetGroupMembers(query, groupRow.GroupKey), _windowCts.Token);
            if (_isShuttingDown || _shutdownCompleted || version != Volatile.Read(ref _reloadVersion))
                return;

            var insertBase = FindRowPosition(groupRow);
            if (insertBase < 0 || groupRow.IsExpanded) return;

            for (var i = 0; i < members.Count; i++)
            {
                var m = members[i];
                m.IsMultiSelected = _isMultiSelectMode && _selectedIds.Contains(m.Id);
                if (m.IsMultiSelected) _selectedRows.Add(m);
                m.Visual = _queue.GetVisual(m.Id);
                m.IsGroupEnd = i == members.Count - 1;
            }
            if (members.Count > 0)
            {
                var nextList = new List<IndexRow>(_rowList.Count + members.Count);
                nextList.AddRange(_rowList.GetRange(0, insertBase + 1));
                nextList.AddRange(members);
                nextList.AddRange(_rowList.GetRange(insertBase + 1, _rowList.Count - (insertBase + 1)));
                _rowList = nextList;
                AdjustJumpFirstIndicesAfter(insertBase, members.Count);
                if (!_rowsByIdDirty)
                {
                    for (var i = 0; i < members.Count; i++)
                        AddRowToIndex(members[i]);
                }
                if (!_rowIndexDirty)
                {
                    for (var i = insertBase + 1; i < _rowList.Count; i++)
                        _rowIndexByRow[_rowList[i]] = i;
                }
                _rows.ReplaceAll(_rowList, _rowIndexDirty ? null : _rowIndexByRow);
            }
            groupRow.IsExpanded = true;
            groupRow.IsGroupEnd = members.Count == 0;
            IdeviceShared.ThemeEffects.SyncHoverAfterLayout(ResultsGrid);
        }
        catch (OperationCanceledException)
        {
            // Window closing
        }
        catch (Exception ex)
        {
            if (!_isShuttingDown && !_shutdownCompleted)
                StatusText.Text = Strings.Format(nameof(Strings.Status_QueryFailedFormat), ex.Message);
        }
        finally
        {
            _expandingGroups.Remove(groupRow.GroupKey);
        }
    }

    private int FindRowPosition(IndexRow row)
    {
        EnsureRowIndexLookup();
        if (_rowIndexByRow.TryGetValue(row, out var index) &&
            index >= 0 && index < _rows.Count && ReferenceEquals(_rows[index], row))
        {
            return index;
        }
        return _rows.IndexOf(row);
    }

    private MenuItem MakeCopyMenuItem(string header, string? value, string? keyTag = null)
    {
        var text = value ?? "";
        var item = new MenuItem
        {
            Header = header,
            Tag = keyTag,
            IsEnabled = !string.IsNullOrWhiteSpace(text),
        };
        item.Click += (_, _) => CopyFieldValue(text);
        return item;
    }

    private void OnToggleMultiSelectClick(object sender, RoutedEventArgs e)
    {
        ClearArmedRow();
        _isMultiSelectMode = !_isMultiSelectMode;
        if (_isMultiSelectMode)
        {
            ResultsGrid.SelectedItem = null;
        }
        else
        {
            ClearMultiSelection();
        }
        UpdateMultiSelectButtons();
    }

    private void OnDownloadSelectedClick(object sender, RoutedEventArgs e) => _ = EnqueueSelectedRowsAsync();

    private void OnClearSelectionClick(object sender, RoutedEventArgs e) => ClearMultiSelection();

    private void ToggleRowMultiSelect(IndexRow row)
    {
        if (row.IsGroup) return;
        row.IsMultiSelected = !row.IsMultiSelected;
        if (row.IsMultiSelected)
        {
            _selectedIds.Add(row.Id);
            _selectedRows.Add(row);
        }
        else
        {
            _selectedIds.Remove(row.Id);
            _selectedRows.Remove(row);
        }
        UpdateMultiSelectButtons();
    }

    private void RebuildRowsById()
    {
        var map = new Dictionary<string, RowBucket>(StringComparer.Ordinal);
        for (var i = 0; i < _rows.Count; i++)
            AddRowToBucketMap(map, _rows[i]);
        _rowsById = map;
        _rowsByIdDirty = false;
        // 不触碰 _rowIndexDirty：_rowsById 与 _rowIndexByRow 各自独立维护（P1-05/P1-06）。
    }

    private void EnsureRowsById()
    {
        if (!_rowsByIdDirty) return;
        RebuildRowsById();
    }

    private void AddRowToIndex(IndexRow row) => AddRowToBucketMap(_rowsById, row);

    private static void AddRowToBucketMap(Dictionary<string, RowBucket> map, IndexRow row)
    {
        if (row.IsGroup || string.IsNullOrEmpty(row.Id)) return;
        ref var bucket = ref CollectionsMarshal.GetValueRefOrAddDefault(map, row.Id, out var exists);
        if (!exists)
            bucket.Single = row;
        else
            bucket.Add(row);
    }

    private void RemoveRowFromIndex(IndexRow row)
    {
        if (row.IsGroup || string.IsNullOrEmpty(row.Id)) return;
        if (!_rowsById.TryGetValue(row.Id, out var bucket)) return;
        if (!bucket.Remove(row)) return;
        if (bucket.IsEmpty)
            _rowsById.Remove(row.Id);
        else
            _rowsById[row.Id] = bucket;
    }

    private void EnsureRowIndexLookup()
    {
        if (!_rowIndexDirty) return;
        _rowIndexByRow.Clear();
        for (var i = 0; i < _rows.Count; i++)
            _rowIndexByRow[_rows[i]] = i;
        _rowIndexDirty = false;
    }

    private HashSet<IndexRow> BuildDragBaseSelection()
    {
        var result = new HashSet<IndexRow>(ReferenceEqualityComparer.Instance);
        if (_selectedIds.Count == 0) return result;
        EnsureRowsById();
        foreach (var id in _selectedIds)
        {
            if (!_rowsById.TryGetValue(id, out var bucket)) continue;
            foreach (var row in bucket)
            {
                if (row.IsMultiSelected) result.Add(row);
            }
        }
        return result;
    }

    private void SyncSingleEntryVisual(string entryId)
    {
        var visual = _queue.GetVisual(entryId);
        if (visual == DownloadRowVisual.None)
            _lastQueueVisualIds.Remove(entryId);
        else
            _lastQueueVisualIds.Add(entryId);

        EnsureRowsById();
        if (!_rowsById.TryGetValue(entryId, out var bucket)) return;
        foreach (var row in bucket)
            row.Visual = visual;
    }

    private void SyncSelectedIdsFromVisibleRows()
    {
        _selectedRows.Clear();
        foreach (var row in _rows)
        {
            if (row.IsGroup) continue;
            if (row.IsMultiSelected)
            {
                _selectedIds.Add(row.Id);
                _selectedRows.Add(row);
            }
            else
            {
                _selectedIds.Remove(row.Id);
            }
        }
    }

    private void EnterIndexMultiSelectWithPair(IndexRow? previous, IndexRow current)
    {
        if (current.IsGroup) return;
        if (!_isMultiSelectMode)
            _isMultiSelectMode = true;
        ResultsGrid.SelectedItem = null;
        if (previous is not null && !previous.IsGroup && !ReferenceEquals(previous, current))
            SelectIndexRow(previous);
        SelectIndexRow(current);
        UpdateMultiSelectButtons();
    }

    private void EnterIndexMultiSelectRange(IndexRow? anchor, IndexRow current)
    {
        if (current.IsGroup) return;
        if (!_isMultiSelectMode)
            _isMultiSelectMode = true;
        ResultsGrid.SelectedItem = null;
        SelectIndexRange(anchor ?? current, current);
    }

    private void SelectIndexRange(IndexRow? anchor, IndexRow current)
    {
        MultiSelectInputHelper.SelectRange(
            _rows,
            anchor ?? current,
            current,
            static r => r.IsGroup,
            (r, selected) =>
            {
                if (selected)
                {
                    _selectedIds.Add(r.Id);
                    _selectedRows.Add(r);
                }
            });
        UpdateMultiSelectButtons();
    }

    private void SelectIndexRow(IndexRow row)
    {
        if (row.IsGroup || row.IsMultiSelected) return;
        row.IsMultiSelected = true;
        _selectedIds.Add(row.Id);
        _selectedRows.Add(row);
    }

    private void SelectAllVisibleRows()
    {
        if (!_isMultiSelectMode)
            _isMultiSelectMode = true;
        ResultsGrid.SelectedItem = null;
        foreach (var row in _rows)
            SelectIndexRow(row);
        UpdateMultiSelectButtons();
    }

    private void ClearMultiSelection()
    {
        _selectedIds.Clear();
        foreach (var row in _selectedRows) row.IsMultiSelected = false;
        _selectedRows.Clear();
        UpdateMultiSelectButtons();
    }

    private void UpdateMultiSelectButtons()
    {
        var count = _selectedIds.Count;
        MultiSelectButton.Tag = _isMultiSelectMode ? "Active" : null;
        SelectedCountBadge.Visibility = _isMultiSelectMode ? Visibility.Visible : Visibility.Collapsed;
        SelectedCountText.Text = Strings.Format(nameof(Strings.Toolbar_SelectedCountFormat), count);
        DownloadSelectedButton.Content = Strings.Format(nameof(Strings.Toolbar_DownloadSelectedFormat), count);
        DownloadSelectedButton.IsEnabled = _aria2Ready && count > 0;
        ClearSelectionButton.IsEnabled = count > 0;
    }

    private void ArmRow(IndexRow row, DataGridColumn? column, long now)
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

    private static IndexRow? FindRowFromSource(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null and not DataGridRow)
            current = VisualTreeHelper.GetParent(current);
        return (current as DataGridRow)?.Item as IndexRow;
    }

    private static DataGridColumn? FindColumnFromSource(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null and not DataGridCell)
            current = VisualTreeHelper.GetParent(current);
        return (current as DataGridCell)?.Column;
    }

    private DataGridRow? FindRowAtPoint(Point point)
    {
        var current = ResultsGrid.InputHitTest(point) as DependencyObject;
        while (current is not null and not DataGridRow)
            current = VisualTreeHelper.GetParent(current);
        return current as DataGridRow;
    }

    // ── 下载队列操作与右侧布局（两栏 + 可配置队列/详情堆叠 + 最大化浮层） ─────

    private bool EnsureAria2ReadyForEnqueue()
    {
        if (_aria2Ready) return true;
        if (!string.IsNullOrWhiteSpace(_aria2Notice))
            StatusText.Text = _aria2Notice;
        return false;
    }

    private void EnqueueSingleRow(IndexRow row)
    {
        if (row.IsGroup) return;
        if (!EnsureAria2ReadyForEnqueue()) return;
        var (_, enqueued) = _queue.Enqueue(row, sourceSummary: row.SourceCount > 0 ? $"{row.SourceCount}" : null);
        SyncSingleEntryVisual(row.Id);
        RefreshQueueSummary();
        StatusText.Text = enqueued
            ? Strings.Format(nameof(Strings.Status_EnqueuedFormat), row.BaseTitle)
            : Strings.Format(nameof(Strings.Status_AlreadyQueuedFormat), row.BaseTitle);
    }

    bool IWebDownloadPipeHandler.IsAria2Ready => _aria2Ready;

    async Task<WebPipeEnqueueResult> IWebDownloadPipeHandler.EnqueueByIdAsync(string entryId, CancellationToken ct)
    {
        var db = Volatile.Read(ref _db);
        if (db is null)
            return new WebPipeEnqueueResult(false, false, "index_db_not_loaded");

        var rows = await Task.Run(() => db.GetByIds([entryId]), ct).ConfigureAwait(false);
        var target = rows.FirstOrDefault(r => !r.IsGroup);
        if (target is null)
            return new WebPipeEnqueueResult(false, false, "entry_not_found");

        return await Dispatcher.InvokeAsync(() =>
        {
            if (_isShuttingDown || _shutdownCompleted)
                return new WebPipeEnqueueResult(false, false, "index_shutting_down");

            if (!EnsureAria2ReadyForEnqueue())
                return new WebPipeEnqueueResult(false, false, "aria2_not_ready");

            var (_, enqueued) = _queue.Enqueue(target, sourceSummary: target.SourceCount > 0 ? $"{target.SourceCount}" : null);
            SyncSingleEntryVisual(target.Id);
            RefreshQueueSummary();
            StatusText.Text = enqueued
                ? Strings.Format(nameof(Strings.Status_EnqueuedFormat), target.BaseTitle)
                : Strings.Format(nameof(Strings.Status_AlreadyQueuedFormat), target.BaseTitle);
            return new WebPipeEnqueueResult(true, enqueued, null, target.BaseTitle, target.Version);
        }, System.Windows.Threading.DispatcherPriority.Normal, ct).Task.ConfigureAwait(false);
    }

    internal async Task<List<IndexRow>> ResolveSelectedRowsForEnqueueAsync(
        IndexDatabase db,
        IReadOnlyList<string> idsSnapshot)
    {
        // IX-2：复用类内已维护的懒索引 _rowsById，避免每次入队全量遍历 _rows 重建字典
        EnsureRowsById();

        var selectedRows = new List<IndexRow>(idsSnapshot.Count);
        var missingIds = new List<string>();
        foreach (var id in idsSnapshot)
        {
            if (_rowsById.TryGetValue(id, out var bucket) && bucket.Count > 0)
            {
                IndexRow? hit = null;
                foreach (var row in bucket)
                {
                    if (!row.IsGroup) { hit = row; break; }
                }
                if (hit is not null)
                {
                    selectedRows.Add(hit);
                    continue;
                }
            }
            missingIds.Add(id);
        }

        if (missingIds.Count > 0)
        {
            var loaded = await Task.Run(() => db.GetByIds(missingIds), _windowCts.Token);
            if (_isShuttingDown || _shutdownCompleted) return selectedRows;
            selectedRows.AddRange(loaded);
        }
        return selectedRows;
    }

    private async Task EnqueueSelectedRowsAsync()
    {
        var db = Volatile.Read(ref _db);
        if (!EnsureAria2ReadyForEnqueue() || _selectedIds.Count == 0 || db is null) return;

        try
        {
            var idsSnapshot = _selectedIds.ToList();
            var selectedRows = await ResolveSelectedRowsForEnqueueAsync(db, idsSnapshot);
            if (_isShuttingDown || _shutdownCompleted) return;

            var (enqueued, skipped) = _queue.EnqueueMany(selectedRows);
            SyncQueueVisualsDiff();
            RefreshQueueSummary();
            StatusText.Text = Strings.Format(nameof(Strings.Status_BatchEnqueuedFormat), enqueued, skipped);
        }
        catch (OperationCanceledException)
        {
            // Window closing
        }
        catch (Exception ex)
        {
            if (!_isShuttingDown && !_shutdownCompleted)
                StatusText.Text = Strings.Format(nameof(Strings.Status_QueryFailedFormat), ex.Message);
        }
    }

    private void OnDownloadProgress(DownloadProgressSnapshot snapshot)
    {
        if (!_queue.TryGetJob(snapshot.EntryId, out var job) || job is null) return;
        if (snapshot.Generation != 0 && job.Generation != 0 && snapshot.Generation != job.Generation)
            return;

        if (job.Status == DownloadJobStatus.Cancelled &&
            snapshot.Status is DownloadJobStatus.Downloading or DownloadJobStatus.Verifying or DownloadJobStatus.Importing)
        {
            return;
        }

        var prevStatus = job.Status;
        var prevVisual = job.Visual;
        job.ApplySnapshot(snapshot);
        if (job.Visual != prevVisual)
            SyncSingleEntryVisual(snapshot.EntryId);
        if (job.Status != prevStatus)
            RefreshQueueSummary();

        if (snapshot.Status == DownloadJobStatus.Failed && !string.IsNullOrWhiteSpace(snapshot.Note))
        {
            StatusText.Text = snapshot.Note;
        }
        else if (snapshot.Status == DownloadJobStatus.Succeeded)
        {
            StatusText.Text = snapshot.Note ?? Strings.Format(nameof(Strings.Download_Note_SavedToFormat), snapshot.TargetPath ?? "");
            if (snapshot.OpenFolderIfConfigured && !string.IsNullOrWhiteSpace(snapshot.TargetPath))
            {
                try
                {
                    OpenFolderAction(snapshot.TargetPath);
                }
                catch
                {
                    // Folder reveal failure must not crash UI
                }
            }
        }
    }

    private async Task CancelEngineJobSafeAsync(string entryId)
    {
        try
        {
            await _downloadEngine.CancelJobAsync(entryId);
        }
        catch (Exception ex)
        {
            StatusText.Text = Strings.Format(nameof(Strings.Download_Error_FailedFormat), ex.Message);
        }
    }

    private async Task SetEngineSuspendedSafeAsync(bool suspended)
    {
        try
        {
            var result = await _downloadEngine.SetSuspendedAsync(suspended);
            if (!result.Succeeded)
            {
                // A3-18：Pause/Unpause 失败已记录日志，这里把失败明细回传状态栏，避免界面误示“已挂起”。
                StatusText.Text = Strings.Format(
                    nameof(Strings.Download_Error_FailedFormat),
                    result.ErrorMessage ?? "");
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = Strings.Format(nameof(Strings.Download_Error_FailedFormat), ex.Message);
        }
    }

    internal static async Task<string?> ResolvePostDownloadImportNoteAsync(
        MainAppPipeClient pipeClient,
        DownloadCompletedInfo info,
        DownloadSettings settings,
        IReadOnlyList<string> cachedRoots,
        string programDir,
        CancellationToken ct)
    {
        if (!settings.AutoImport) return null;

        var hello = await pipeClient.HelloAsync(ct: ct).ConfigureAwait(false);
        if (string.Equals(hello.Error, "protocol_mismatch", StringComparison.Ordinal))
            return Strings.Ipc_Note_ProtocolMismatch;

        if (!hello.Ok)
        {
            var defaultLib = DownloadSettings.DefaultDir(programDir);
            var standaloneRoots = new List<string>(cachedRoots.Count + 1) { defaultLib };
            standaloneRoots.AddRange(cachedRoots);
            return MainAppPipeClient.IsPathInsideAnyRoot(info.FilePath, standaloneRoots)
                ? Strings.Ipc_Note_StandaloneLibraryFallback
                : Strings.Ipc_Note_NotInScanRoot;
        }

        if (!MainAppPipeClient.IsPathInsideAnyRoot(info.FilePath, hello.Roots))
            return Strings.Ipc_Note_NotInScanRoot;

        var imported = await pipeClient.ImportAsync(info.FilePath, ct).ConfigureAwait(false);
        if (imported.Ok)
        {
            var displayName = string.IsNullOrWhiteSpace(imported.Name) ? info.Title : imported.Name;
            return Strings.Format(nameof(Strings.Ipc_Note_AutoImportedFormat), displayName);
        }

        if (settings.AutoRefreshFallback &&
            !string.Equals(imported.Error, "path_outside_root", StringComparison.Ordinal))
        {
            var refreshed = await pipeClient.RefreshAsync(ct).ConfigureAwait(false);
            if (refreshed.Ok) return Strings.Ipc_Note_RefreshedFallback;
        }

        return Strings.Ipc_Note_NextScanFallback;
    }

    private void CancelQueueJob(DownloadJobRow job)
    {
        if (_queue.Cancel(job.Id))
        {
            SyncSingleEntryVisual(job.Id);
            RefreshQueueSummary();
            StatusText.Text = Strings.Format(nameof(Strings.Status_QueueCancelledFormat), job.DisplayNameText);
        }
        QueueCancelButton.IsEnabled = (QueueList.SelectedItem as DownloadJobRow)?.CanCancel == true;
    }

    private void OnQueueSuspendClick(object sender, RoutedEventArgs e)
    {
        var suspended = _queue.ToggleSuspend();
        SyncQueueVisualsDiff();
        RefreshQueueSummary();
        StatusText.Text = suspended ? Strings.Status_QueueSuspended : Strings.Status_QueueResumed;
    }

    private void OnQueueCancelClick(object sender, RoutedEventArgs e)
    {
        if (QueueList.SelectedItem is DownloadJobRow job) CancelQueueJob(job);
    }

    private void OnQueueClearClick(object sender, RoutedEventArgs e)
    {
        var removed = _queue.ClearFinished();
        SyncQueueVisualsDiff();
        RefreshQueueSummary();
        StatusText.Text = Strings.Format(nameof(Strings.Status_QueueClearedFormat), removed);
    }

    /// <summary>
    /// IX-1：仅刷新「上一轮被染色 ID ∪ 当前队列有状态 ID」，避免全量 30 万行模式每次队列操作全表查字典。
    /// </summary>
    private void SyncQueueVisualsDiff()
    {
        var snapshot = _queue.SnapshotVisuals();
        if (_lastQueueVisualIds.Count == 0 && (snapshot is null || snapshot.Count == 0))
            return;

        EnsureRowsById();
        foreach (var prevId in _lastQueueVisualIds)
        {
            if (snapshot is not null && snapshot.ContainsKey(prevId)) continue;
            if (!_rowsById.TryGetValue(prevId, out var oldBucket)) continue;
            foreach (var row in oldBucket) row.Visual = DownloadRowVisual.None;
        }

        _lastQueueVisualIds.Clear();
        if (snapshot is null) return;
        foreach (var (id, visual) in snapshot)
        {
            _lastQueueVisualIds.Add(id);
            if (!_rowsById.TryGetValue(id, out var bucket)) continue;
            foreach (var row in bucket) row.Visual = visual;
        }
    }

    private void OnQueueSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        QueueCancelButton.IsEnabled = (QueueList.SelectedItem as DownloadJobRow)?.CanCancel == true;
    }

    private void OnQueuePreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var current = e.OriginalSource as DependencyObject;
        while (current is not null and not ListBoxItem)
            current = VisualTreeHelper.GetParent(current);
        if ((current as ListBoxItem)?.DataContext is not DownloadJobRow job) return;

        var now = Environment.TickCount64;
        if (ReferenceEquals(job, _queueArmedJob) && DoubleClickState.IsSecondClick(_queueArmedAtMs, now))
        {
            _queueArmedJob = null;
            CancelQueueJob(job);
            e.Handled = true;
            return;
        }

        _queueArmedJob = job;
        _queueArmedAtMs = now;
    }

    private void OnQueuePreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var current = e.OriginalSource as DependencyObject;
        while (current is not null and not ListBoxItem)
            current = VisualTreeHelper.GetParent(current);
        if (current is not ListBoxItem item || item.DataContext is not DownloadJobRow job)
        {
            if (QueueList.ContextMenu is { } menu) menu.IsOpen = false;
            QueueList.ContextMenu = null;
            e.Handled = true;
            return;
        }

        item.IsSelected = true;
        QueueList.ContextMenu = BuildQueueContextMenu(job);
    }

    private void OnQueueContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (e.CursorLeft < 0 || e.CursorTop < 0)
        {
            if (QueueList.SelectedItem is DownloadJobRow job)
            {
                QueueList.ContextMenu = BuildQueueContextMenu(job);
            }
            else
            {
                QueueList.ContextMenu = null;
                e.Handled = true;
            }
        }
        else if (QueueList.ContextMenu is null)
        {
            e.Handled = true;
        }
    }

    private ContextMenu BuildQueueContextMenu(DownloadJobRow job)
    {
        var menu = new ContextMenu();
        menu.PreviewKeyDown += OnContextMenuPreviewKeyDown;

        var openFolderItem = new MenuItem
        {
            Header = Strings.ContextMenu_OpenFolder,
            Tag = "O",
            IsEnabled = !string.IsNullOrWhiteSpace(job.TargetPath),
        };
        openFolderItem.Click += (_, _) => OpenFolderAction(job.TargetPath);
        menu.Items.Add(openFolderItem);

        var cancelItem = new MenuItem
        {
            Header = Strings.ContextMenu_CancelDownload,
            Tag = "Q",
            IsEnabled = job.CanCancel,
        };
        cancelItem.Click += (_, _) => CancelQueueJob(job);
        menu.Items.Add(cancelItem);

        menu.Items.Add(new Separator());
        var copyMenu = new MenuItem
        {
            Header = Strings.ContextMenu_Copy,
            Tag = "C",
        };
        copyMenu.Items.Add(MakeCopyMenuItem(Strings.ContextMenu_CopyName, job.DisplayNameText, "N"));
        copyMenu.Items.Add(MakeCopyMenuItem(Strings.ContextMenu_CopyBundleId, job.BundleId, "B"));
        copyMenu.Items.Add(MakeCopyMenuItem(Strings.ContextMenu_CopyVersion, job.VersionText, "V"));
        copyMenu.Items.Add(MakeCopyMenuItem(Strings.ContextMenu_CopyPath, job.TargetPath, "P"));
        copyMenu.Items.Add(new Separator());
        copyMenu.Items.Add(MakeCopyMenuItem(Strings.ContextMenu_CopyRow, job.Display, "R"));
        menu.Items.Add(copyMenu);

        var hasFinished = _queue.Jobs.Any(j => j.Status is DownloadJobStatus.Succeeded or DownloadJobStatus.Failed or DownloadJobStatus.Cancelled);
        menu.Items.Add(new Separator());
        var clearItem = new MenuItem
        {
            Header = Strings.ContextMenu_ClearFinished,
            Tag = "X",
            IsEnabled = hasFinished,
        };
        clearItem.Click += OnQueueClearClick;
        menu.Items.Add(clearItem);

        MenuShortcutIcons.ApplyFromTags(menu);
        return menu;
    }

    private void RefreshQueueSummary()
    {
        QueueSuspendButton.Content = _queue.IsSuspended ? Strings.Queue_Resume : Strings.Queue_Suspend;
        QueueSummaryText.Text = _queue.FormatSummary();
        QueueCancelButton.IsEnabled = (QueueList.SelectedItem as DownloadJobRow)?.CanCancel == true;
    }

    private void ApplyRightSections()
    {
        RightSectionsApplyCountForTests++;
        RightSectionsGrid.Children.Clear();
        RightSectionsGrid.RowDefinitions.Clear();

        var visible = IndexLayoutStore.OrderedVisibleSections(_layout.RightSections);
        if (visible.Count == 0)
        {
            DownloadQueuePanel.Visibility = Visibility.Collapsed;
            DetailsPanel.Visibility = Visibility.Collapsed;
            return;
        }

        if (visible.Count == 1)
        {
            RightSectionsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            var panel = PanelFor(visible[0]);
            var other = visible[0] == RightSection.Queue ? DetailsPanel : DownloadQueuePanel;
            other.Visibility = Visibility.Collapsed;
            panel.Visibility = Visibility.Visible;
            Grid.SetRow(panel, 0);
            RightSectionsGrid.Children.Add(panel);
            return;
        }

        var split = IndexLayoutStore.NormalizePair(_layout.RightSplit, IndexLayoutState.Default.RightSplit);
        RightSectionsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(split[0], GridUnitType.Star), MinHeight = 140 });
        RightSectionsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RightSectionsGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(split[1], GridUnitType.Star), MinHeight = 140 });

        var topPanel = PanelFor(visible[0]);
        var bottomPanel = PanelFor(visible[1]);
        topPanel.Visibility = Visibility.Visible;
        bottomPanel.Visibility = Visibility.Visible;

        Grid.SetRow(topPanel, 0);
        Grid.SetRow(_rightSectionSplitter, 1);
        Grid.SetRow(bottomPanel, 2);

        RightSectionsGrid.Children.Add(topPanel);
        RightSectionsGrid.Children.Add(_rightSectionSplitter);
        RightSectionsGrid.Children.Add(bottomPanel);
    }

    private GroupBox PanelFor(RightSection section) => section switch
    {
        RightSection.Queue => DownloadQueuePanel,
        RightSection.Details => DetailsPanel,
        _ => DownloadQueuePanel,
    };

    private void ApplyLayout()
    {
        var visibleCount = IndexLayoutStore.OrderedVisibleSections(_layout.RightSections).Count;
        var hasSections = visibleCount > 0;
        var effectiveHidden = !hasSections;

        var columns = IndexLayoutStore.NormalizePair(_layout.Columns, IndexLayoutState.Default.Columns);
        LeftColumn.Width = new GridLength(columns[0], GridUnitType.Star);
        RightColumn.Width = effectiveHidden ? new GridLength(0) : new GridLength(columns[1], GridUnitType.Star);
        RightColumn.MinWidth = effectiveHidden ? 0 : IndexLayoutStore.MinRightWidth;

        MainSplitter.Visibility = effectiveHidden ? Visibility.Collapsed : Visibility.Visible;

        if (!ReferenceEquals(RightColumnHost.Content, RightSectionsGrid))
        {
            RightColumnHost.Content = RightSectionsGrid;
        }
        RightColumnHost.Visibility = effectiveHidden ? Visibility.Collapsed : Visibility.Visible;

        var minWidth = effectiveHidden
            ? IndexLayoutStore.MinLeftWidth + 36
            : IndexLayoutStore.MinLeftWidth + IndexLayoutStore.MinRightWidth + IndexLayoutStore.SplitterSize + 36;
        MinWidth = minWidth;
    }

    private void OnMainSplitterDoubleClick(object sender, MouseButtonEventArgs e)
    {
        _layout = _layout with { Columns = IndexLayoutState.Default.Columns };
        ApplyLayout();
        e.Handled = true;
    }

    private void OnRightSplitterDoubleClick(object? sender, MouseButtonEventArgs e)
    {
        _layout = _layout with { RightSplit = IndexLayoutState.Default.RightSplit };
        ApplyRightSections();
        e.Handled = true;
    }

    private IndexLayoutState CaptureCurrentLayout()
    {
        var cols = IndexLayoutStore.OrderedVisibleSections(_layout.RightSections).Count == 0
            ? _layout.Columns
            : new[] { StarValue(LeftColumn), StarValue(RightColumn) };

        var split = _layout.RightSplit;
        if (RightSectionsGrid.RowDefinitions.Count == 3)
        {
            var r0 = RowStarValue(RightSectionsGrid.RowDefinitions[0]);
            var r2 = RowStarValue(RightSectionsGrid.RowDefinitions[2]);
            if (r0 > 0 && r2 > 0) split = [r0, r2];
        }

        return _layout with
        {
            RightHidden = false,
            Columns = IndexLayoutStore.NormalizePair(cols, IndexLayoutState.Default.Columns),
            RightSplit = IndexLayoutStore.NormalizePair(split, IndexLayoutState.Default.RightSplit),
        };
    }

    private static double StarValue(ColumnDefinition column) => column.Width.IsStar
        ? column.Width.Value
        : column.ActualWidth > 0 ? column.ActualWidth : column.Width.Value;

    private static double RowStarValue(RowDefinition row) => row.Height.IsStar
        ? row.Height.Value
        : row.ActualHeight > 0 ? row.ActualHeight : row.Height.Value;

    // ── 详情与图标（保留原逻辑） ──────────────────────────────────────────────

    private async void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isMultiSelectMode)
        {
            if (ResultsGrid.SelectedItem is not null) ResultsGrid.SelectedItem = null;
            ClearDetails();
            return;
        }

        if (ResultsGrid.SelectedItem is not IndexRow row)
        {
            ClearDetails();
            return;
        }
        var db = Volatile.Read(ref _db);
        if (db is null)
        {
            CancelDetailLoad();
            return;
        }
        var version = Interlocked.Increment(ref _detailVersion);
        CancelDetailLoad();
        CancellationTokenSource detailCts;
        try
        {
            detailCts = CancellationTokenSource.CreateLinkedTokenSource(_windowCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        _detailCts = detailCts;
        var detailToken = detailCts.Token;
        try
        {
            var (descriptions, sources) = await Task.Run(
                () => db.GetEntryDetails(row.Id, detailToken), detailToken);
            if (detailToken.IsCancellationRequested || version != Volatile.Read(ref _detailVersion) || !ReferenceEquals(ResultsGrid.SelectedItem, row))
                return;

            var sourceCount = row.SourceCount > 0 ? row.SourceCount : sources.Count;
            DetailTitle.Text = row.DisplayTitle;
            DetailTitle.Visibility = string.IsNullOrWhiteSpace(DetailTitle.Text) ? Visibility.Collapsed : Visibility.Visible;

            DetailMeta.Text = row.IsGroup
                ? Strings.Format(
                    nameof(Strings.Detail_GroupMetaFormat),
                    row.BundleId, row.GroupCount, row.VersionText, row.MinOsText, row.DeviceFamilyText, row.SizeText, sourceCount)
                : Strings.Format(
                    nameof(Strings.Detail_MetaFormat),
                    row.BundleId, row.Version, row.MinOsText, row.DeviceFamilyText, row.SizeText, sourceCount);
            DetailMeta.Visibility = string.IsNullOrWhiteSpace(DetailMeta.Text) ? Visibility.Collapsed : Visibility.Visible;

            DetailCategory.Text = string.Join(" · ", new[] { row.CategoryText, row.Developer }
                .Where(s => !string.IsNullOrWhiteSpace(s)));
            DetailCategory.Visibility = string.IsNullOrWhiteSpace(DetailCategory.Text) ? Visibility.Collapsed : Visibility.Visible;

            var hasDesc = descriptions.Count > 0;
            var chosenDesc = hasDesc ? ChooseDescription(descriptions, UiLanguage.IsCurrentChinese) : "";
            if (string.IsNullOrWhiteSpace(chosenDesc))
            {
                DetailDescription.Text = "";
                DetailDescriptionSection.Visibility = Visibility.Collapsed;
            }
            else
            {
                DetailDescription.Text = chosenDesc;
                DetailDescriptionSection.Visibility = Visibility.Visible;
            }

            SourcesList.ItemsSource = sources;
            DetailSourcesSection.Visibility = sources.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            DetailHint.Text = Strings.Detail_ReadOnlyHint;
            DetailHint.Visibility = string.IsNullOrWhiteSpace(DetailHint.Text) ? Visibility.Collapsed : Visibility.Visible;
            DetailContentPanel.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer selection or window closing
        }
        catch (ObjectDisposedException)
        {
            // Window closing
        }
        catch (Exception ex)
        {
            if (version == Volatile.Read(ref _detailVersion))
            {
                DetailTitle.Text = row.DisplayTitle;
                DetailTitle.Visibility = string.IsNullOrWhiteSpace(DetailTitle.Text) ? Visibility.Collapsed : Visibility.Visible;
                DetailMeta.Visibility = Visibility.Collapsed;
                DetailCategory.Visibility = Visibility.Collapsed;
                DetailDescription.Text = Strings.Format(nameof(Strings.Detail_LoadFailedFormat), ex.Message);
                DetailDescriptionSection.Visibility = Visibility.Visible;
                SourcesList.ItemsSource = null;
                DetailSourcesSection.Visibility = Visibility.Collapsed;
                DetailHint.Text = "";
                DetailHint.Visibility = Visibility.Collapsed;
                DetailContentPanel.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (ReferenceEquals(_detailCts, detailCts))
                _detailCts = null;
            detailCts.Dispose();
        }
    }

    internal static string ChooseDescription(IReadOnlyList<DescriptionRow> descriptions, bool preferChinese)
    {
        if (descriptions.Count == 0)
            return Strings.Detail_NoDescription;
        var order = preferChinese
            ? new[] { "zh-Hans", "en", "und" }
            : new[] { "en", "und", "zh-Hans" };
        foreach (var lang in order)
        {
            var hit = descriptions.FirstOrDefault(d => d.Language == lang);
            if (hit is not null) return hit.Text;
        }
        return descriptions[0].Text;
    }

    private void ClearDetails()
    {
        Interlocked.Increment(ref _detailVersion);
        CancelDetailLoad();
        DetailContentPanel.Visibility = Visibility.Collapsed;
        DetailTitle.Text = "";
        DetailMeta.Text = "";
        DetailCategory.Text = "";
        DetailDescription.Text = "";
        DetailDescriptionSection.Visibility = Visibility.Collapsed;
        DetailSourcesSection.Visibility = Visibility.Collapsed;
        DetailHint.Text = "";
        SourcesList.ItemsSource = null;
    }

    private void OnLoadingRow(object sender, DataGridRowEventArgs e)
    {
        if (e.Row.Item is not IndexRow row) return;
        // L-3: 必须在任何快速滚动提前退出之前同步主题代数，避免回收行沿用旧主题色。
        row.SyncThemeGenerationIfNeeded();
        if (row.Icon is not null || string.IsNullOrWhiteSpace(row.IconPath)) return;

        if (IsKnownMissingIcon(row.IconPath)) return;
        // TryGetCachedIcon 为纯内存 O(1) 命中（零磁盘 IO/解码），拖动期间始终保留已缓存图标。
        if (TryGetCachedIcon(row.IconPath, out var cached))
        {
            row.Icon = cached;
            return;
        }

        if (_scrollIconThrottle.ShouldDefer)
        {
            EnqueuePendingViewportIcon(row);
            return;
        }

        EnqueuePendingViewportIcon(row);
        ScheduleViewportIconFlush();
    }

    private void EnqueuePendingViewportIcon(IndexRow row)
    {
        if (_iconPending.Add(row))
            _pendingViewportIcons.Add(row);
    }

    private void ClearPendingIcons()
    {
        _pendingViewportIcons.Clear();
        _iconPending.Clear();
    }

    internal bool IsKnownMissingIcon(string iconKey) => _missingIconPaths.Contains(iconKey);

    internal void MarkIconMissing(string iconKey)
    {
        if (string.IsNullOrWhiteSpace(iconKey) || _missingIconPaths.Contains(iconKey)) return;
        while (_missingIconPaths.Count >= MissingIconCacheLimit && _missingIconOrder.TryDequeue(out var oldest))
            _missingIconPaths.Remove(oldest);
        if (_missingIconPaths.Add(iconKey))
            _missingIconOrder.Enqueue(iconKey);
    }

    internal void ClearMissingIconCache()
    {
        _missingIconPaths.Clear();
        _missingIconOrder.Clear();
    }

    private void ClearIconCaches()
    {
        _iconCache.Clear();
        _iconLruOrder.Clear();
        _iconLruNodes.Clear();
        ClearMissingIconCache();
    }

    private void ScheduleViewportIconFlush()
    {
        if (_isShuttingDown || _shutdownCompleted) return;
        if (_scrollIconThrottle.ShouldDefer) return;
        if (!_iconDebounceTimer.IsEnabled) _iconDebounceTimer.Start();
    }

    private void DrainPendingViewportIcons()
    {
        if (_isShuttingDown || _shutdownCompleted || _pendingViewportIcons.Count == 0) return;
        if (_scrollIconThrottle.ShouldDefer) return;

        var (minVisible, maxVisible) = GetVisibleRowWindow();
        EnsureRowIndexLookup();
        var batch = _pendingViewportIcons.ToArray();
        _pendingViewportIcons.Clear();

        foreach (var row in batch)
        {
            if (row.Icon is not null)
            {
                _iconPending.Remove(row);
                continue;
            }

            if (!_rowIndexByRow.TryGetValue(row, out var idx) || idx < minVisible - 16 || idx > maxVisible + 16)
            {
                _iconPending.Remove(row);
                continue;
            }

            if (IsKnownMissingIcon(row.IconPath))
            {
                _iconPending.Remove(row);
                continue;
            }

            if (TryGetCachedIcon(row.IconPath, out var cached))
            {
                row.Icon = cached;
                _iconPending.Remove(row);
                continue;
            }

            QueueIconLoad(row);
        }
    }

    private (int Start, int End) GetVisibleRowWindow()
    {
        var count = _rows.Count;
        if (count == 0) return (0, -1);

        var sv = _resultsScrollViewer ??= FindDescendant<ScrollViewer>(ResultsGrid);
        if (sv is null || sv.ViewportHeight <= 0)
            return (0, Math.Min(count - 1, 56));

        int first;
        int visible;
        if (VirtualizingPanel.GetScrollUnit(ResultsGrid) == ScrollUnit.Item && sv.CanContentScroll)
        {
            first = Math.Max(0, (int)Math.Floor(sv.VerticalOffset));
            visible = Math.Max(20, (int)Math.Ceiling(sv.ViewportHeight));
        }
        else
        {
            var rowH = Math.Max(16.0, _rowHeight);
            first = Math.Max(0, (int)Math.Floor(sv.VerticalOffset / rowH));
            visible = Math.Max(20, (int)Math.Ceiling(sv.ViewportHeight / rowH));
        }

        return (first, Math.Min(count - 1, first + visible));
    }

    private async void QueueIconLoad(IndexRow row)
    {
        try
        {
            await LoadIconAsync(row);
        }
        catch (OperationCanceledException)
        {
            // Window closed
        }
        catch (ObjectDisposedException)
        {
            // Window closed
        }
        catch (Exception ex)
        {
            _iconFailures++;
            if (_iconFailures == 1 && string.Equals(StatusText.Text, Strings.Status_Ready, StringComparison.Ordinal))
                StatusText.Text = Strings.Format(nameof(Strings.Status_IconLoadFailedFormat), ex.Message);
        }
        finally
        {
            _iconPending.Remove(row);
        }
    }

    private async Task LoadIconAsync(IndexRow row)
    {
        var iconKey = row.IconPath;
        if (string.IsNullOrWhiteSpace(iconKey) || IsKnownMissingIcon(iconKey)) return;

        if (TryGetCachedIcon(iconKey, out var cached))
        {
            row.Icon = cached;
            return;
        }

        var dbSnapshot = Volatile.Read(ref _db);
        var path = ResolveIconCandidatePath(iconKey);
        if (path is null)
        {
            MarkIconMissing(iconKey);
            return;
        }

        CancellationToken ct;
        try
        {
            ct = _windowCts.Token;
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        await _iconGate.WaitAsync(ct);
        try
        {
            if (!ReferenceEquals(Volatile.Read(ref _db), dbSnapshot))
                return;

            var (minVisible, maxVisible) = GetVisibleRowWindow();
            EnsureRowIndexLookup();
            if (!_rowIndexByRow.TryGetValue(row, out var idx) || idx < minVisible - 24 || idx > maxVisible + 24)
                return;

            var image = await Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                if (!File.Exists(path)) return null;
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.CreateOptions = BitmapCreateOptions.IgnoreColorProfile;
                bmp.DecodePixelWidth = 64;
                bmp.StreamSource = stream;
                bmp.EndInit();
                bmp.Freeze();
                return bmp;
            }, ct);
            if (!ReferenceEquals(Volatile.Read(ref _db), dbSnapshot))
                return;
            if (image is null)
            {
                MarkIconMissing(iconKey);
                return;
            }
            PutCachedIcon(iconKey, image);
            row.Icon = image;
        }
        finally
        {
            try { _iconGate.Release(); } catch (ObjectDisposedException) { /* best-effort: reload/window CTS or icon gate already disposed */ }
        }
    }

    private bool TryGetCachedIcon(string path, out BitmapImage image)
    {
        if (_iconCache.TryGetValue(path, out var found))
        {
            if (_iconLruNodes.TryGetValue(path, out var node))
            {
                _iconLruOrder.Remove(node);
                _iconLruOrder.AddFirst(node);
            }
            image = found;
            return true;
        }
        image = null!;
        return false;
    }

    private void PutCachedIcon(string path, BitmapImage image)
    {
        if (_iconCache.ContainsKey(path))
        {
            _iconCache[path] = image;
            if (_iconLruNodes.TryGetValue(path, out var existing))
            {
                _iconLruOrder.Remove(existing);
                _iconLruOrder.AddFirst(existing);
            }
            return;
        }

        while (_iconCache.Count >= IconCacheLimit && _iconLruOrder.Last is { } oldest)
        {
            _iconLruOrder.RemoveLast();
            _iconLruNodes.Remove(oldest.Value);
            _iconCache.Remove(oldest.Value);
        }

        var node = _iconLruOrder.AddFirst(path);
        _iconLruNodes[path] = node;
        _iconCache[path] = image;
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        var dialog = new SettingsWindow(
            OnSettingsApplied,
            Volatile.Read(ref _db)?.Path,
            path => _ = SwitchDatabaseAsync(path),
            initialUpdateState: _latestUpdateState,
            onUpdateStateChanged: state => _latestUpdateState = state,
            knownScanRoots: Volatile.Read(ref _knownScanRoots))
        {
            Owner = this,
        };
        dialog.ShowDialog();
    }

    private void OnImportIndexClick(object sender, RoutedEventArgs e)
    {
        var currentDb = Volatile.Read(ref _db)?.Path;
        var defaultPath = IndexImporter.DefaultDbPath();
        var isExternal = !string.IsNullOrWhiteSpace(currentDb) &&
                         !string.Equals(Path.GetFullPath(currentDb), Path.GetFullPath(defaultPath), StringComparison.OrdinalIgnoreCase);

        var dlg = new IndexImportWindow(
            AppContext.BaseDirectory,
            currentDb,
            isExternal,
            onImported: path => _ = SwitchDatabaseAsync(path),
            owner: this);
        dlg.ShowDialog();
    }

    private async Task SwitchDatabaseAsync(string newDbPath)
    {
        if (_isShuttingDown || _shutdownCompleted || string.IsNullOrWhiteSpace(newDbPath)) return;

        try
        {
            var fullPath = Path.GetFullPath(newDbPath);
            Interlocked.Increment(ref _reloadVersion);
            Interlocked.Increment(ref _detailVersion);
            CancelDetailLoad();
            ClearPendingIcons();
            ClearIconCaches();
            _cachedIconDbPath = null;
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

            var nextDb = new IndexDatabase(fullPath);
            Volatile.Write(ref _db, nextDb);

            await RefreshDatabaseMetadataAsync(nextDb);
            if (_isShuttingDown || _shutdownCompleted) return;
            ClearMultiSelection();
            _lastQueueVisualIds.Clear();
            await ReloadAsync();
            if (!_isShuttingDown && !_shutdownCompleted)
                StatusText.Text = Strings.Format(nameof(Strings.Status_IndexImportedFormat), fullPath);
        }
        catch (OperationCanceledException)
        {
            // Window closing or superseded by a newer reload
        }
        catch (Exception ex)
        {
            if (!_isShuttingDown && !_shutdownCompleted)
                StatusText.Text = Strings.Format(nameof(Strings.Status_QueryFailedFormat), ex.Message);
        }
    }

    private async Task RefreshDatabaseMetadataAsync(IndexDatabase? db)
    {
        if (db is null)
        {
            _distinctCategories = [];
            MissingDbBanner.Visibility = Visibility.Visible;
            PathText.Text = Strings.Status_NoIndexLoaded;
            MetaText.Text = "";
            return;
        }

        MissingDbBanner.Visibility = Visibility.Collapsed;
        PathText.Text = db.Path;
        try
        {
            var (schema, categories) = await Task.Run(() =>
            {
                var ver = db.GetMeta("schema_version") ?? "?";
                IReadOnlyList<string> cats;
                try { cats = db.GetDistinctCategories(); }
                catch { cats = []; }
                return (ver, cats);
            });
            if (!_isShuttingDown && !_shutdownCompleted && ReferenceEquals(Volatile.Read(ref _db), db))
            {
                _distinctCategories = categories;
                MetaText.Text = Strings.Format(nameof(Strings.Status_MetaFormat), schema);
            }
        }
        catch (Exception ex)
        {
            if (!_isShuttingDown && !_shutdownCompleted && ReferenceEquals(Volatile.Read(ref _db), db))
            {
                _distinctCategories = [];
                MetaText.Text = Strings.Status_MetaFailed;
                StatusText.Text = Strings.Format(nameof(Strings.Status_MetaFailedFormat), ex.Message);
            }
        }
    }

    internal int RightSectionsApplyCountForTests { get; private set; }

    private static bool SameVisibleRightSections(IReadOnlyList<RightSectionSetting> left, IReadOnlyList<RightSectionSetting> right)
    {
        var leftVisible = IndexLayoutStore.OrderedVisibleSections(left);
        var rightVisible = IndexLayoutStore.OrderedVisibleSections(right);
        if (leftVisible.Count != rightVisible.Count) return false;
        for (var i = 0; i < leftVisible.Count; i++)
        {
            if (leftVisible[i] != rightVisible[i]) return false;
        }
        return true;
    }

    internal void OnSettingsApplied(IndexSettingsDraft applied)
    {
        if (_isShuttingDown || _shutdownCompleted) return;

        var prevLang = UiLanguage.CurrentLanguage;
        var resolvedLang = UiLanguage.Apply(null, applied.UiLanguageSetting);

        var normalizedTheme = applied.Theme.Normalize();
        if (Application.Current is { } app)
        {
            AppTheme.ApplyLive(app, normalizedTheme);
            AppTheme.ApplyFontSizeResources(app.Resources, normalizedTheme.FontSize, _rowHeight);
        }

        var limitChanged = _displayLimit != applied.DisplayLimit;
        _displayLimit = applied.DisplayLimit;
        _loadIconsWhileDragging = applied.LoadIconsWhileDragging;
        _highPerformanceScrolling = applied.HighPerformanceScrolling;
        _scrollPreviewThresholdRows = applied.ScrollPreviewThresholdRows;
        _scrollPreviewIntervalMs = applied.ScrollPreviewIntervalMs;
        ApplyHighPerformanceScrollingPolicy();
        _openLinkProgram = applied.OpenLinkProgram;
        _externalDownloaderPath = applied.ExternalDownloaderPath;
        UpdateExternalDownloaderUiState();

        var rightSectionsChanged = !SameVisibleRightSections(_layout.RightSections, applied.RightSections);
        _layout = _layout with { RightSections = applied.RightSections };
        if (rightSectionsChanged)
            ApplyRightSections();
        ApplyLayout();

        _queue.ApplyColumns(applied.QueueColumns);
        RefreshQueueSummary();

        _allowOutsideWrite = applied.AllowOutsideProgramDirWrite;
        _rememberLastDir = applied.Download.RememberLastDir;
        _activeDownloadDir = applied.Download.Dir;
        _downloadEngine.UpdateCachedSettings(applied.Download);
        _downloadEngine.SetSessionDownloadDir(_activeDownloadDir);
        UpdateDownloadDirWarning();

        _ = ApplyLiveEngineSettingsSafeAsync(applied.Download);

        if (!string.Equals(prevLang, resolvedLang, StringComparison.OrdinalIgnoreCase))
        {
            UpdateMultiSelectButtons();
            UpdateExternalDownloaderUiState();
            StatusText.Text = Strings.Status_LanguageChangedHint;
        }
        if (limitChanged && _ready)
        {
            _ = ReloadAsync();
        }
    }

    private async Task ApplyLiveEngineSettingsSafeAsync(DownloadSettings settings)
    {
        try
        {
            await _downloadEngine.ApplySettingsToRunningDaemonAsync(settings, _windowCts.Token);
        }
        catch
        {
            // Ignore when daemon isn't started yet or window is closing
        }
    }

    internal sealed record DownloadDirOption(string FullPath, string DisplayText);

    internal static string FormatDownloadDirDisplay(string fullPath, string? programDir = null)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return "";
        try
        {
            var baseDir = string.IsNullOrWhiteSpace(programDir) ? AppContext.BaseDirectory : programDir.Trim();
            var normBase = Path.TrimEndingDirectorySeparator(Path.GetFullPath(baseDir));
            if (normBase.Length == 2 && normBase[1] == ':')
                normBase += Path.DirectorySeparatorChar;

            var normPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(fullPath.Trim()));
            if (normPath.Length == 2 && normPath[1] == ':')
                normPath += Path.DirectorySeparatorChar;

            if (string.Equals(normPath, normBase, StringComparison.OrdinalIgnoreCase))
                return "\\";

            var prefix = Path.EndsInDirectorySeparator(normBase) ? normBase : normBase + Path.DirectorySeparatorChar;
            if (normPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                var rel = normPath[prefix.Length..].TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
                return rel.Length == 0 ? "\\" : "\\" + rel;
            }
            return normPath;
        }
        catch
        {
            return fullPath;
        }
    }

    private void UpdateDownloadDirWarning()
    {
        var version = Interlocked.Increment(ref _downloadDirWarningVersion);
        var targetDir = _activeDownloadDir;
        var roots = Volatile.Read(ref _knownScanRoots);
        var mainAppConnected = _mainAppConnected;
        var allowOutsideWrite = _allowOutsideWrite;
        var dispatcher = Dispatcher;

        _ = Task.Run(() =>
        {
            try
            {
                return EvaluateDownloadDirWarning(
                    targetDir,
                    roots,
                    mainAppConnected,
                    allowOutsideWrite,
                    IndexerSettings.GetWritableRoot());
            }
            catch
            {
                return Strings.DownloadDir_Warning_OutsideBlocked;
            }
        }).ContinueWith(
            t =>
            {
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;
                _ = dispatcher.BeginInvoke(() =>
                {
                    if (_isShuttingDown || _shutdownCompleted || version != Volatile.Read(ref _downloadDirWarningVersion))
                        return;

                    var warning = t.IsCompletedSuccessfully ? t.Result : Strings.DownloadDir_Warning_OutsideBlocked;
                    if (string.IsNullOrWhiteSpace(warning))
                    {
                        DownloadDirWarningBanner.Visibility = Visibility.Collapsed;
                        DownloadDirWarningText.Text = "";
                    }
                    else
                    {
                        DownloadDirWarningText.Text = warning;
                        DownloadDirWarningBanner.Visibility = Visibility.Visible;
                    }
                });
            },
            CancellationToken.None,
            TaskContinuationOptions.NotOnCanceled,
            TaskScheduler.Default);
    }

    internal static IReadOnlyList<string> BuildDownloadDirChoices(
        string activeDir,
        IReadOnlyList<string> knownScanRoots,
        string programDir)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path.Trim()));
                if (full.Length == 2 && full[1] == ':')
                    full += Path.DirectorySeparatorChar;
                if (seen.Add(full)) list.Add(full);
            }
            catch
            {
                // Ignore malformed root paths
            }
        }

        Add(DownloadSettings.DefaultDir(programDir));
        foreach (var root in knownScanRoots)
            Add(root);
        Add(activeDir);
        return list;
    }

    internal static string? EvaluateDownloadDirWarning(
        string targetDir,
        IReadOnlyList<string> knownScanRoots,
        bool mainAppConnected,
        bool allowOutsideWrite,
        string programDir)
    {
        if (string.IsNullOrWhiteSpace(targetDir))
            return Strings.DownloadDir_Warning_OutsideBlocked;

        string fullTarget;
        string fullProgram;
        try
        {
            fullTarget = Path.GetFullPath(targetDir.Trim());
            fullProgram = Path.GetFullPath(string.IsNullOrWhiteSpace(programDir) ? AppContext.BaseDirectory : programDir);
        }
        catch
        {
            return Strings.DownloadDir_Warning_OutsideBlocked;
        }

        var boundaryCheck = DownloadPathPolicy.ValidateWriteDirectoryCore(targetDir, programDir, allowOutside: true);
        if (!boundaryCheck.Ok)
            return boundaryCheck.ErrorMessage ?? Strings.DownloadDir_Warning_OutsideBlocked;

        var isUnc = fullTarget.StartsWith(@"\\", StringComparison.Ordinal) ||
                    (Uri.TryCreate(fullTarget, UriKind.Absolute, out var uri) && uri.IsUnc);
        var writableRoot = Path.GetFullPath(IndexerSettings.GetWritableRoot(fullProgram));
        var insideProgram = !isUnc &&
            (DownloadPathPolicy.IsUnderDirectory(fullTarget, fullProgram) ||
             DownloadPathPolicy.IsUnderDirectory(fullTarget, writableRoot));
        if (!insideProgram && !allowOutsideWrite)
            return Strings.DownloadDir_Warning_OutsideBlocked;

        if ((mainAppConnected || knownScanRoots.Count > 0) &&
            !IsDirectoryInAnyRoot(fullTarget, knownScanRoots))
        {
            return Strings.DownloadDir_Warning_NotInScanRoot;
        }

        return null;
    }

    private static bool IsDirectoryInAnyRoot(string fullTargetDir, IReadOnlyList<string> roots)
    {
        foreach (var root in roots)
        {
            if (string.IsNullOrWhiteSpace(root)) continue;
            try
            {
                var normRoot = Path.GetFullPath(root.Trim());
                if (DownloadPathPolicy.IsUnderDirectory(fullTargetDir, normRoot))
                    return true;
            }
            catch
            {
                // Ignore malformed root path
            }
        }
        return false;
    }

    private void OnSourcesPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var current = e.OriginalSource as DependencyObject;
        while (current is not null and not ListBoxItem)
            current = VisualTreeHelper.GetParent(current);
        if (current is ListBoxItem item)
            item.IsSelected = true;
    }

    private void OnSourcesContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (SourcesList.SelectedItem is not SourceRow)
            e.Handled = true;
    }

    private void OnSourcesContextMenuOpened(object sender, RoutedEventArgs e)
    {
        var source = SourcesList.SelectedItem as SourceRow;
        var hasSafeUrl = TryCreateSafeHttpUri(source?.Url, out _);
        SourceCopyLinkMenuItem.IsEnabled = source is not null && !string.IsNullOrWhiteSpace(source.Url);
        SourceOpenLinkMenuItem.IsEnabled = hasSafeUrl;
        SourceOpenWithMenuItem.IsEnabled = hasSafeUrl;
        SourceOpenWithMenuItem.ToolTip = ExternalDownloaderToolTip;
        SourceOpenPageMenuItem.IsEnabled = TryCreateSafeHttpUri(source?.Page, out _);
        if (sender is ContextMenu menu)
            MenuShortcutIcons.ApplyFromTags(menu);
    }

    private void OnSourceCopyMenuClick(object sender, RoutedEventArgs e)
    {
        if (SourcesList.SelectedItem is SourceRow source)
            CopySourceUrl(source);
    }

    private void OnSourceOpenMenuClick(object sender, RoutedEventArgs e)
    {
        if (SourcesList.SelectedItem is SourceRow source)
            _ = OpenSourceUrlAsync(source.Url, _openLinkProgram);
    }

    private void OnSourceOpenWithMenuClick(object sender, RoutedEventArgs e)
    {
        if (SourcesList.SelectedItem is SourceRow source)
            _ = OpenSourceWithExternalDownloaderAsync(source.Url);
    }

    private void OnSourceOpenPageMenuClick(object sender, RoutedEventArgs e)
    {
        if (SourcesList.SelectedItem is SourceRow source)
            _ = OpenSourceUrlAsync(source.Page, _openLinkProgram);
    }

    private void OnSourceCopyClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SourceRow source)
            CopySourceUrl(source);
    }

    private void OnSourceOpenClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SourceRow source)
            _ = OpenSourceUrlAsync(source.Url, _openLinkProgram);
    }

    private void OnSourceOpenWithClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is SourceRow source)
            _ = OpenSourceWithExternalDownloaderAsync(source.Url);
    }

    private void UpdateExternalDownloaderUiState()
    {
        var configured = (_externalDownloaderPath ?? "").Trim();
        if (configured.Length == 0)
        {
            ExternalDownloaderToolTip = Strings.Sources_ExternalDownloaderUnconfiguredToolTip;
            return;
        }

        string displayName;
        try
        {
            displayName = Path.GetFileName(configured);
            if (string.IsNullOrWhiteSpace(displayName)) displayName = configured;
        }
        catch
        {
            displayName = configured;
        }
        ExternalDownloaderToolTip = Strings.Format(nameof(Strings.Sources_ExternalDownloaderConfiguredToolTipFormat), displayName);
    }

    private void CopySourceUrl(SourceRow source)
    {
        if (string.IsNullOrWhiteSpace(source.Url)) return;
        if (SafeClipboard.TrySetText(source.Url))
            StatusText.Text = Strings.Format(nameof(Strings.Status_CopiedFormat), source.Url);
    }

    private async Task OpenSourceWithExternalDownloaderAsync(string? rawUrl)
    {
        if (!TryCreateSafeHttpUri(rawUrl, out _))
        {
            StatusText.Text = Strings.Status_SourceLinkInvalid;
            return;
        }

        var configured = (_externalDownloaderPath ?? "").Trim();
        if (configured.Length == 0)
        {
            await PromptAndPickExternalDownloaderAsync(rawUrl, Strings.Links_ExternalDownloaderNotConfiguredPrompt);
            return;
        }

        var result = await Task.Run(() =>
        {
            var built = ExternalLinkOpener.TryBuildStartInfo(rawUrl, configured);
            if (!built.Ok || built.StartInfo is null) return (built, (string?)null);
            try
            {
                using var _ = Process.Start(built.StartInfo);
                return (built, (string?)null);
            }
            catch (Exception ex)
            {
                return (built, ex.Message);
            }
        });

        if (_isShuttingDown || _shutdownCompleted) return;
        var (launch, startErr) = result;
        if (!launch.Ok)
        {
            await PromptAndPickExternalDownloaderAsync(
                rawUrl,
                Strings.Format(nameof(Strings.Links_ExternalDownloaderInvalidPromptFormat), configured));
            return;
        }
        if (!string.IsNullOrEmpty(startErr))
        {
            StatusText.Text = Strings.Format(nameof(Strings.Download_Error_FailedFormat), startErr);
            return;
        }

        StatusText.Text = Strings.Format(nameof(Strings.Status_SourceLinkOpenedFormat), launch.SafeUrl ?? "");
    }

    private async Task PromptAndPickExternalDownloaderAsync(string? rawUrl, string promptMessage)
    {
        var answer = AppDialog.Show(
            this,
            promptMessage,
            Strings.Links_ExternalDownloaderPromptTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Information);
        if (answer != MessageBoxResult.Yes || _isShuttingDown || _shutdownCompleted)
            return;

        var initialDir = IndexerSettings.GetWritableRoot();
        var current = (_externalDownloaderPath ?? "").Trim();
        if (current.Length > 0)
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(current));
                if (!string.IsNullOrWhiteSpace(dir)) initialDir = dir;
            }
            catch
            {
                // Ignore invalid path
            }
        }

        var dialog = new OpenFileDialog
        {
            Title = Strings.Links_ChooseExternalDownloaderDialogTitle,
            Filter = Strings.Links_ExecutableFilter,
            CheckFileExists = true,
            InitialDirectory = initialDir,
        };
        if (dialog.ShowDialog(this) != true || string.IsNullOrWhiteSpace(dialog.FileName))
            return;

        string normalizedChosen;
        try { normalizedChosen = Path.GetFullPath(dialog.FileName.Trim()); }
        catch { normalizedChosen = dialog.FileName.Trim(); }

        _externalDownloaderPath = normalizedChosen;
        UpdateExternalDownloaderUiState();
        _ = Task.Run(() =>
        {
            try { IndexerSettings.SaveExternalDownloaderPath(normalizedChosen); } catch { /* best-effort: background UI preference save */ }
        });

        await OpenSourceUrlAsync(rawUrl, normalizedChosen);
    }

    private async Task OpenSourceUrlAsync(string? rawUrl, string? programPath)
    {
        if (!TryCreateSafeHttpUri(rawUrl, out _))
        {
            StatusText.Text = Strings.Status_SourceLinkInvalid;
            return;
        }

        var trimmedProg = (programPath ?? "").Trim();
        var result = await Task.Run(() =>
        {
            var built = ExternalLinkOpener.TryBuildStartInfo(rawUrl, trimmedProg);
            if (!built.Ok || built.StartInfo is null) return (built, (string?)null);
            try
            {
                using var _ = Process.Start(built.StartInfo);
                return (built, (string?)null);
            }
            catch (Exception ex)
            {
                return (built, ex.Message);
            }
        });

        if (_isShuttingDown || _shutdownCompleted) return;
        var (launch, startErr) = result;
        if (!launch.Ok)
        {
            StatusText.Text = launch.ErrorMessage ?? Strings.Status_SourceLinkInvalid;
            return;
        }
        if (!string.IsNullOrEmpty(startErr))
        {
            StatusText.Text = Strings.Format(nameof(Strings.Download_Error_FailedFormat), startErr);
            return;
        }

        StatusText.Text = Strings.Format(nameof(Strings.Status_SourceLinkOpenedFormat), launch.SafeUrl ?? "");
    }

    internal static bool TryCreateSafeHttpUri(string? raw, out Uri? uri)
        => ExternalLinkOpener.TryCreateSafeHttpUri(raw, out uri);

    internal string? ResolveIconCandidatePath(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return null;
        var db = Volatile.Read(ref _db);
        if (db is null) return null;
        try
        {
            var dbPath = db.Path;
            if (!string.Equals(_cachedIconDbPath, dbPath, StringComparison.OrdinalIgnoreCase) ||
                _cachedIconDbDir is null || _cachedIconRootPrefix is null)
            {
                ClearIconCaches();
                var dbDir = Path.GetDirectoryName(Path.GetFullPath(dbPath));
                if (string.IsNullOrWhiteSpace(dbDir)) dbDir = AppContext.BaseDirectory;
                var iconRoot = Path.GetFullPath(Path.Combine(dbDir, "icons"));
                var prefix = Path.EndsInDirectorySeparator(iconRoot) ? iconRoot : iconRoot + Path.DirectorySeparatorChar;
                _cachedIconDbPath = dbPath;
                _cachedIconDbDir = dbDir;
                _cachedIconRootPrefix = prefix;
            }

            var candidate = Path.GetFullPath(Path.Combine(_cachedIconDbDir, relative));
            if (!candidate.StartsWith(_cachedIconRootPrefix, StringComparison.OrdinalIgnoreCase)) return null;
            var extension = Path.GetExtension(candidate);
            if (!string.Equals(extension, ".jpg", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(extension, ".jpeg", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(extension, ".png", StringComparison.OrdinalIgnoreCase))
                return null;
            return candidate;
        }
        catch
        {
            return null;
        }
    }

    private static void OpenFolderInExplorer(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath)) return;
        var app = Application.Current;
        var dispatcher = app?.Dispatcher;
        if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;

        WeakReference<MainWindow>? windowRef = null;
        if (dispatcher.CheckAccess() && app?.MainWindow is MainWindow currentMain)
            windowRef = new WeakReference<MainWindow>(currentMain);

        _ = IdeviceShared.ShellFolderOpener.RevealAsync(filePath).ContinueWith(
            t =>
            {
                if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                    return;

                string? message = null;
                if (t.IsFaulted)
                {
                    var msg = t.Exception?.GetBaseException().Message;
                    if (!string.IsNullOrWhiteSpace(msg))
                        message = Strings.Format(nameof(Strings.Download_Error_FailedFormat), msg);
                }
                else if (t.IsCompletedSuccessfully && !t.Result.Ok && !t.Result.SkippedBusy)
                {
                    message = t.Result.LowIntegrityBlocked
                        ? Strings.Format(nameof(Strings.Main_Status_OpenFilePathLowIntegrityFormat), filePath)
                        : Strings.Format(nameof(Strings.Main_Status_OpenFilePathFailedFormat), filePath);
                }

                if (!string.IsNullOrWhiteSpace(message))
                {
                    _ = dispatcher.BeginInvoke(() =>
                    {
                        if (windowRef is not null)
                        {
                            if (windowRef.TryGetTarget(out var mw) && !mw._isShuttingDown && !mw._shutdownCompleted)
                                mw.StatusText.Text = message;
                        }
                        else if (Application.Current?.MainWindow is MainWindow mw && !mw._isShuttingDown && !mw._shutdownCompleted)
                        {
                            mw.StatusText.Text = message;
                        }
                    });
                }
            },
            CancellationToken.None,
            TaskContinuationOptions.NotOnCanceled,
            TaskScheduler.Default);
    }
}

/// <summary>
/// P1-05：紧凑索引桶——单行 ID 零 <see cref="List{IndexRow}"/> 堆分配，
/// 仅当同一 ID 出现第 2 条非组行时才升级为列表；删回 1 条时降级回单行、删空返回 <see cref="IsEmpty"/>。
/// </summary>
internal struct RowBucket
{
    public IndexRow? Single;
    public List<IndexRow>? Multiple;

    public bool IsEmpty => Count == 0;

    public int Count => Multiple is not null ? Multiple.Count : (Single is not null ? 1 : 0);

    public void Add(IndexRow row)
    {
        if (Multiple is not null)
        {
            Multiple.Add(row);
            return;
        }
        if (Single is null)
        {
            Single = row;
            return;
        }
        Multiple = new List<IndexRow>(2) { Single, row };
        Single = null;
    }

    /// <summary>按引用移除一行；返回是否移除成功。删到 1 条自动降级回 <see cref="Single"/>。</summary>
    public bool Remove(IndexRow row)
    {
        if (Multiple is not null)
        {
            var index = Multiple.IndexOf(row);
            if (index < 0) return false;
            Multiple.RemoveAt(index);
            if (Multiple.Count == 1)
            {
                Single = Multiple[0];
                Multiple = null;
            }
            return true;
        }
        if (ReferenceEquals(Single, row))
        {
            Single = null;
            return true;
        }
        return false;
    }

    public void Clear()
    {
        Single = null;
        Multiple = null;
    }

    public Enumerator GetEnumerator() => new(this);

    public struct Enumerator
    {
        private readonly RowBucket _bucket;
        private int _index;
        private bool _singleYielded;

        public Enumerator(RowBucket bucket)
        {
            _bucket = bucket;
            _index = 0;
            _singleYielded = false;
        }

        public IndexRow Current { get; private set; } = null!;

        public bool MoveNext()
        {
            if (_bucket.Multiple is not null)
            {
                if (_index < _bucket.Multiple.Count)
                {
                    Current = _bucket.Multiple[_index++];
                    return true;
                }
                return false;
            }

            if (!_singleYielded && _bucket.Single is not null)
            {
                _singleYielded = true;
                Current = _bucket.Single;
                return true;
            }
            return false;
        }
    }
}

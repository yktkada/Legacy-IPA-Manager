using System.Threading;
using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Windows.Threading;
using System.IO;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Groups;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Ipc;
using IdeviceGui.Services.Parsing;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels.Library;

namespace IdeviceGui.ViewModels;

internal sealed class MainViewModel : ObservableObject, IImportPipeHandler
{
    private static string DefaultIpaFolder => AppPaths.DefaultLibraryDirectory;
    internal const int MaxLogLines = 2000;

    /// <summary>b3b：日志批量上屏间隔（原逐行 Add + 逐行 ScrollIntoView，扫描时把 UI 拖死）。</summary>
    private static readonly TimeSpan LogBatchInterval = TimeSpan.FromMilliseconds(50);

    /// <summary>b3b：搜索输入防抖（设置键 Grid.SearchDebounceMs，默认 60 ms；可在设置窗口改）。</summary>
    private TimeSpan _searchDebounce = TimeSpan.FromMilliseconds(LibraryPrefs.DefaultSearchDebounceMs);

    /// <summary>b3b：显示行数不超过这个值就**不延迟**搜索（设置键 Grid.SearchDebounceRows，默认 1000）。</summary>
    private int _searchDebounceRowThreshold = LibraryPrefs.DefaultSearchDebounceRows;

    /// <summary>A5 自适应防抖：记录最近一次搜索内环 UI 阻塞耗时（ms）；≤6 ms 时自动归零实现即时搜索。</summary>
    private double _lastSearchInnerMs = -1d;

    /// <summary>设备族文案：true=Retina，false=R（设置键 Grid.DeviceFamilyRetinaText，默认 true）。</summary>
    private bool _deviceFamilyRetinaText = true;

    /// <summary>列表图标显示尺寸（逻辑像素）。M4 定行高后改这里，并调 <see cref="IconCacheOptions.RegisterDisplaySize"/>。</summary>
    private const int IconDisplayPx = 32;

    /// <summary>实际使用的扫描根：命令行 <c>--root</c> 给了就用它，否则用程序目录下的 library。</summary>
    private readonly string _ipaFolder;

    private readonly ICliRunner _cli;
    private readonly ReadbackService _readback;
    private readonly QueueService _queue;
    private IReadOnlyList<QueueColumnSetting> _queueColumnSettings = QueueColumns.Default;
    private readonly IProgress<LogLine> _log;

    /// <summary>b3a：全量日志环（2000 行）。简洁模式下界面不显示的行也存在这里，切到详细立刻可见。</summary>
    private readonly LogRingBuffer<LogLine> _allLines = new(MaxLogLines);

    /// <summary>b3a：日志面板模式（记忆在 Settings 的 <c>Log.PanelMode</c>，默认简洁）。</summary>
    private LogMode _logMode = LogMode.Simple;

    /// <summary>b3b：已判定要显示、还没上屏的日志（攒够 50 ms 或切模式时一次刷出）。</summary>
    private readonly List<LogLine> _pendingLogLines = new();

    private readonly IUiTimer? _uiTimer;
    private IDisposable? _logFlushTimer;
    private string? _pendingSearchText;
    private IDisposable? _searchTimer;
    private readonly IProgress<QueueEvent> _queueEvents;

    // B7 / M2：数据库、扫描器、文件日志（初始化失败不拖垮程序，只记 _dbError 并跳过扫描）
    private AppDatabase? _db;
    private IpaScanner? _scanner;

    /// <summary>扫描 / 图标参数（设置窗口应用后可原地替换，见 <c>CreateScanner</c>）。</summary>
    private ScanOptions? _scanOptions;
    private IconCacheOptions? _iconOptions;
    private IconRequest? _iconRequest;

    /// <summary>扫描根（多根，2026-11-02 用户定：可添加目录）——来自库表 ScanRoots。</summary>
    private readonly List<ScanRootRow> _scanRoots = new();

    /// <summary>扫描根显示编号（`RootN`）：规范化路径 → 编号（设置键 <c>Scan.RootNumbers</c>，2026-11-02）。</summary>
    private Dictionary<string, int> _rootNumbers = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _startupSkippedRoots = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _changesSkippedRoots = new(StringComparer.OrdinalIgnoreCase);
    private HashSet<string> _hiddenLibraryRoots = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>根 Id → (路径, 显示名) 缓存：路径列显示 `RootN\子路径` 用。</summary>
    private readonly Dictionary<long, (string Path, string Label)> _rootDisplay = new();

    /// <summary>设置快照（2026-11-02 设置窗口）：设备轮询秒数 / 断连自动继续 / 图标 / 扫描批大小。</summary>
    private int _devicePollSeconds = 2;
    private bool _autoResume = true;
    private int _autoRetryAttempts = 2;
    private int _reconnectStableSeconds = 3;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _reconnectTimers = new(StringComparer.Ordinal);
    private int _scanBatchSize = ScanOptions.DefaultBatchSize;
    private int _scanParseConcurrency = ScanOptions.DefaultParseConcurrency;
    private bool _skipStartupScan;
    private int _iconCacheMaxMb = IconCacheOptions.DefaultCacheMaxMb;
    private int _iconMemoryCacheMaxMb = IconMemoryCache.DefaultMaxMb;
    private bool _iconMatchDisplayScale = true;
    private bool _iconDownscaleCache = true;
    private bool _iconLoadWhileDragging = true;

    internal bool IconLoadWhileDragging => _iconLoadWhileDragging;

    /// <summary>「设置」窗口是否已打开（防重复开窗）。</summary>
    private bool _settingsWindowOpen;

    /// <summary>点设备页签停留 800 ms 后隐藏终态进度填充（docs/07 §3.10）。</summary>
    private DispatcherTimer? _progressHideTimer;
    private FileLog? _fileLog;
    private string? _dbError;
    internal string? DatabaseError => _dbError;

    /// <summary>文件日志是否开启（设置键 Log.ToFile；2026-11-02 起可在设置窗口改）。</summary>
    private bool _logToFile = true;

    /// <summary>界面语言偏好（设置键 Ui.Language；重启生效）。</summary>
    private string _uiLanguage = UiLanguage.SystemSetting;

    /// <summary>外观主题配置（设置键 Ui.ThemeStyle / Ui.ColorMode / Ui.MicaBackdrop / Ui.ClickSpring；重启生效）。</summary>
    private IdeviceGui.Views.ThemeConfig _themeConfig = IdeviceGui.Views.ThemeConfig.Default;

    /// <summary>允许程序在程序目录外写入（设置键 Security.AllowOutsideProgramDirWrite；默认关）。</summary>
    private bool _allowOutsideProgramDirWrite;

    /// <summary>主程序底栏中英文均显示（2026-11-25 升级：重要提示均已双语化，常规流水不再占底栏）。</summary>
    public bool ShowBottomStatusBar => true;

    /// <summary>
    /// 按当前设置（扫描批大小 + 图标缓存参数）重建扫描器（2026-11-02：设置窗口应用后调用）。
    /// 旧扫描器没有常驻后台任务，直接换引用即可。
    /// </summary>
    private void CreateScanner(AppDatabase db)
    {
        _scanOptions = new ScanOptions
        {
            BatchSize = Math.Max(1, _scanBatchSize),
            ParseConcurrency = _scanParseConcurrency,
        };
        _iconOptions = new IconCacheOptions
        {
            DownscaleCache = _iconDownscaleCache,
            CacheMaxMb = _iconCacheMaxMb,
        };
        _iconOptions.RegisterDisplaySize(IconDisplayPx);
        _iconRequest = new IconRequest(IconDisplayPx, DpiScale(), _iconMatchDisplayScale);

        _scanner = new IpaScanner(
            db,
            _scanOptions,
            message => _log.Report(LogLine.Detail(message)),
            AppPaths.DataDirectory,
            _iconOptions,
            _iconRequest,
            WpfImageDecoder.Decode,
            onRowsParsed: PublishParsedBatch);
    }


    /// <summary>程序生命周期取消源：扫描与设备刷新都挂它，关窗时能真正取消后台工作（体检报告 P1-5）。</summary>
    private readonly CancellationTokenSource _lifetimeCts = new();

    /// <summary>M4-a：把解析批次切回 UI 上下文（Progress 在创建它的同步上下文回调）。</summary>
    private readonly IProgress<IReadOnlyList<PackageRow>> _batchProgress;

    /// <summary>M4-b2：图标后台解码完成后回 UI 赋值（`Freeze()` 过的位图）。</summary>
    private readonly IProgress<(LibraryRow Row, string? Key, object? Image)> _iconProgress;

    /// <summary>I3：IPC 后台线程零阻塞切回 UI 上下文（不用 Dispatcher.Invoke）。</summary>
    private readonly IProgress<Action> _uiMarshaller;
    private readonly string? _pipeNameOverride;
    private ImportPipeServer? _importPipeServer;
    private int _lastScanAdded;
    private string _lastScanSummary = "";

    /// <summary>M4-b2：资料库视图逻辑（过滤 / 合并 / 排序，纯逻辑可单测）。</summary>
    private readonly LibraryView _libraryView = new();

    /// <summary>
    /// 绿色（安装成功）的数据源（2026-11-02 用户定）：只存内存、按设备分开记，**只有刷新能清且只清当前设备**。
    /// </summary>
    private readonly DeviceSuccessMarks _successMarks = new();
    private CancellationTokenSource? _indexPrefetchCts;
    private bool _rootDisplayDirty = true;
    private string? _lastMarkerSignature;
    private bool _lastMarkerUpdateInstalled;

    /// <summary>图标解码并发闸门（4 个；与扫描的解析并发分开，互不抢）。</summary>
    private readonly SemaphoreSlim _iconGate = new(4, 4);

    /// <summary>已排队、还没回来的图标加载（按行 Id 去重，避免重复解码同一张）。</summary>
    private readonly ConcurrentDictionary<long, byte> _pendingIcons = new();

    /// <summary>正在补"慢信息"（容量 / 电池）的设备 UDID（去重，同一台同时只跑一份）。</summary>
    private readonly ConcurrentDictionary<string, byte> _detailRefreshing = new();
    private readonly ConcurrentDictionary<string, byte> _detailRefreshPending = new();

    /// <summary>
    /// 图标"负缓存"（进度 §5.2 第 8 条）：缺失 / 解码失败的 key 记下来，同一 key 不再重试；
    /// 扫描结束（`SyncLibrary`）清空——那时缓存文件可能刚被写出来。
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _missingIcons = new(StringComparer.Ordinal);
    // P3-25：统一走 IconMemoryCache.Shared（2 GB 字节预算 LRU），并追踪已赋 Icon 的行以便视口外自动释放，确保总驻留受控。
    private readonly HashSet<LibraryRow> _rowsWithAssignedIcon = new();
    private readonly List<LibraryRow> _staleIconRowsScratch = new();
    private const int IconRetainMarginRows = 120;
    private volatile int _activeIconWindowStart;
    private volatile int _activeIconWindowEnd = -1;
    internal event Action? ViewportIconsNeeded;

    private LibraryRow? _selectedRow;
    private readonly Stopwatch _libraryUiClock = Stopwatch.StartNew();
    private long _lastLibraryUiRefreshMs;
    private IDisposable? _libraryRefreshThrottleTimer;
    private readonly VirtualLibraryList _libraryRows = new();

    // 多选模式（2026-11-07）：仅本次运行；选中状态在 LibraryRow.IsMultiSelected 上。
    private bool _isMultiSelectMode;
    private int _multiSelectedCount;
    private IReadOnlyList<LibraryRow> _visibleFilteredRows = Array.Empty<LibraryRow>();
    private Dictionary<LibraryRow, int> _visibleRowIndexByRow = new();
    private IReadOnlyList<LibraryRow> _dragScopeRows = Array.Empty<LibraryRow>();
    private Dictionary<LibraryRow, int> _dragScopeIndexByRow = new();
    private HashSet<LibraryRow> _dragBaseSelection = new();
    private int _dragAnchorIndex = -1;
    private int _dragPrevFirst = -1;
    private int _dragPrevLast = -1;

    // 用户分组（N1，2026-11-08）：groups.json 外挂；分组选择仅本次运行。
    private GroupFile _groupFile = new();
    private Dictionary<string, HashSet<long>> _groupRowIds = new(StringComparer.OrdinalIgnoreCase);
    private string _activeGroupName = Strings.Main_Group_All;
    private bool _rebuildingGroupOptions;
    private readonly object _groupSaveLock = new();
    private Task _groupSaveTask = Task.CompletedTask;

    // 默认排序 / 默认搜索范围（只在设置窗口保存；点列头/改搜索范围只改当前视图，不写这两个默认值）
    private LibrarySort _defaultSort = new(LibrarySortField.AppSize, true);
    private SearchScope _defaultScope = new();

    /// <summary>三色/✓ 标记重算合并计时器（审查 P2-3：原先每个进度事件都重算全表，10k 库不可接受）。</summary>
    private DispatcherTimer? _markersTimer;

    /// <summary>设备在线监测：主窗 USB 事件即时触发 + 低频兜底定时器（安装期间自动降频）。</summary>
    private DispatcherTimer? _devicePollTimer;
    private DispatcherTimer? _usbChangeDebounceTimer;
    private bool _usbEventHookActive;
    private int _devicePolling;
    private bool _pollErrorLogged;

    /// <summary>设备刷新互斥（1 = 有一轮在跑）：按钮刷新与轮询刷新不能并发改 `Devices`（踩坑 C35 追加）。</summary>
    private int _deviceRefreshing;

    /// <summary>刷新被互斥丢弃时置 1：本轮结束后补跑一次（审查 A5：丢弃不能没反馈/不补）。</summary>
    private int _deviceRefreshPending;
    private int _pendingFullDeviceRefresh;

    /// <summary>连续"设备在列表里但探测失败"的次数：用于把轮询间隔退避，避免每 2 s 全量刷新 + 刷屏（审查 A5）。</summary>
    private int _deviceProbeFailStreak;

    // 设置写入队列（审查 N7）：SaveSetting 只入队，落库走一次事务；设置窗口「应用」会 await FlushSettingsAsync
    private readonly object _settingsWriteGate = new();
    private readonly List<KeyValuePair<string, string>> _pendingSettingsWrites = new();
    private Task _settingsWriteTask = Task.CompletedTask;
    private bool _settingsWriteIncomplete;

    /// <summary>资料库行高（2026-11-01 用户定：设置键 Grid.RowHeight，默认 32，夹紧 16–48）。</summary>
    private double _libraryRowHeight = 32;
    private string _libraryCountText = "";
    // 「添加 IPA」临时行的 Id：从 -1_000_000_000 递减。
    // 组行 Id 从 -1 递减（LibraryView._groupRowSeq），两段**不重叠**，按 Id 找回选中时才不会串（审核 P3-2）


    /// <summary>「全量重扫」的下一次扫描口径：UI 线程置位、扫描启动时读走并复位（不跨调用残留）。</summary>
    private volatile bool _forceReparseForNextScan;

    // M4-a：分批上屏统计
    private int _parsedBatchCount;
    private int _parsedBatchRows;

    // 手动快速刷新互斥（1 = 正在扫）：连点只跑一轮
    private int _manualScanRunning;

    // 扫描期间资料库视图禁用 + 占位（2026-11-08 用户定）：扫描批次只落库，不再逐批 Build。
    private bool _isScanningLibrary;
    private bool _isBackgroundStartupScan;
    private bool _isOperatingLibrary;
    private int _libraryOperateVersion;
    private string _scanProgressText = Strings.Main_Scan_InProgress;
    private bool _applyingScanResults;
    private bool _libraryRefreshPending;
    private CancellationTokenSource? _scanStopAndSaveCts;
    private bool _isStoppingAndSavingScan;

    public sealed record StatusNotice(DateTime LocalTime, string Message, bool IsError)
    {
        public string DisplayText => $"[{LocalTime:HH:mm:ss}] {Message}";
        public bool IsErrorNotice => IsError;
    }

    internal enum FileReachability
    {
        Reachable,
        Missing,
        TimedOut,
    }

    private const int MaxStatusHistory = 50;
    private static readonly TimeSpan ErrorStickyDuration = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan SingleFileProbeTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan BatchFileProbeTimeout = TimeSpan.FromMilliseconds(3000);
    private static readonly TimeSpan DriveCircuitBreakDuration = TimeSpan.FromSeconds(8);

    private string? _statusMessage;
    private bool _statusIsError;
    private DateTime _errorStickyUntilUtc;
    private readonly ConcurrentDictionary<string, DateTime> _timedOutRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _inFlightRootProbes = new(StringComparer.OrdinalIgnoreCase);
    internal Func<string, bool>? FileExistsProbeForTest { get; set; }
    internal TimeSpan? SingleFileProbeTimeoutForTest { get; set; }
    internal int ActiveInFlightProbeCountForTest => _inFlightRootProbes.Count;

    /// <summary>底部重要提示历史（最新一条在最下方，仅保留最近 50 条）。</summary>
    public ObservableCollection<StatusNotice> StatusHistory { get; } = new();

    public string StatusHistoryButtonText => Strings.Format(nameof(Strings.Main_Status_HistoryButtonFormat), StatusHistory.Count);

    public string StatusHoverSummary => StatusHistory.Count == 0
        ? Strings.Main_Status_NoHistory
        : string.Join(Environment.NewLine, StatusHistory.TakeLast(5).Select(n => n.DisplayText));

    /// <summary>状态栏文字（最近一条重要提示 / 错误）。</summary>
    public string? StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    /// <summary>扫描期间资料库视图禁用（网格 / 搜索 / 多选 / 合并 / 高级筛选 / 分组 / 扫描按钮），显示占位进度。</summary>
    public bool IsScanningLibrary
    {
        get => _isScanningLibrary;
        private set
        {
            if (!SetProperty(ref _isScanningLibrary, value)) return;
            OnPropertyChanged(nameof(IsLibraryInteractive));
            OnPropertyChanged(nameof(IsLibraryGridInteractive));
            OnPropertyChanged(nameof(IsLibraryScanOverlayVisible));
            OnPropertyChanged(nameof(IsLibraryEmptyHintVisible));
            OnPropertyChanged(nameof(CanStopAndSaveScan));
            OnPropertyChanged(nameof(OverlayProgressText));
        }
    }

    /// <summary>筛选/同 ID 模式/分组/排序等重建期间资料库视图禁用并显示「操作中...」占位。</summary>
    public bool IsOperatingLibrary
    {
        get => _isOperatingLibrary;
        private set
        {
            if (!SetProperty(ref _isOperatingLibrary, value)) return;
            OnPropertyChanged(nameof(IsLibraryInteractive));
            OnPropertyChanged(nameof(IsLibraryGridInteractive));
            OnPropertyChanged(nameof(IsLibraryFilterInteractive));
            OnPropertyChanged(nameof(IsLibraryScanOverlayVisible));
            OnPropertyChanged(nameof(IsLibraryEmptyHintVisible));
            OnPropertyChanged(nameof(OverlayProgressText));
        }
    }

    public bool CanStopAndSaveScan => _isScanningLibrary && !_isStoppingAndSavingScan;

    public void RequestStopAndSaveScan()
    {
        if (!_isScanningLibrary || _isStoppingAndSavingScan) return;
        _isStoppingAndSavingScan = true;
        OnPropertyChanged(nameof(CanStopAndSaveScan));
        ScanProgressText = Strings.Main_Scan_StoppingAndSaving;
        try { _scanStopAndSaveCts?.Cancel(); }
        catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
    }

    /// <summary>资料库操作按钮当前是否可交互（扫描中或筛选操作中为 false）。</summary>
    public bool IsLibraryInteractive => !_isScanningLibrary && !_isOperatingLibrary;

    /// <summary>资料库网格是否可交互（启动后台静默增量扫描期间允许浏览/搜索/筛选/选中，仅操作遮罩或前台扫描时禁用）。</summary>
    public bool IsLibraryGridInteractive => (!_isScanningLibrary || _isBackgroundStartupScan) && !_isOperatingLibrary;

    /// <summary>筛选操作栏是否可交互（仅操作遮罩期间禁用，允许扫描期间预先调筛选偏好）。</summary>
    public bool IsLibraryFilterInteractive => !_isOperatingLibrary;

    /// <summary>占位遮罩只盖资料库；设备应用视图及后台静默启动扫描期间不盖遮罩。</summary>
    public bool IsLibraryScanOverlayVisible => ((_isScanningLibrary && !_isBackgroundStartupScan) || _isOperatingLibrary) && !_isDeviceAppsMode;

    /// <summary>资料库为空提示：仅在非设备应用模式、非扫描/操作遮罩且资料库没有任何文件时显示。</summary>
    public bool IsLibraryEmptyHintVisible => !_isDeviceAppsMode && !IsLibraryScanOverlayVisible && _libraryRows.Count == 0 && _libraryView.AllFilesCount == 0;

    /// <summary>占位文字：扫描时显示具体根与解析进度；筛选操作时显示「操作中...」。</summary>
    public string OverlayProgressText => _isScanningLibrary ? _scanProgressText : Strings.Main_Library_OperatingOverlay;

    /// <summary>扫描占位文字：「正在扫描资料库…（解析 123 / 50000）」。</summary>
    public string ScanProgressText
    {
        get => _scanProgressText;
        private set
        {
            if (SetProperty(ref _scanProgressText, value))
                OnPropertyChanged(nameof(OverlayProgressText));
        }
    }

    public bool StatusIsError
    {
        get => _statusIsError;
        private set => SetProperty(ref _statusIsError, value);
    }

    /// <summary>当前正在跑的扫描任务（启动扫描 / 手动刷新都登记，关窗要等它）。</summary>
    private Task? _activeScanTask;

    /// <summary>关窗时扫描没在宽限内收尾：此时不要 Dispose 库，交给进程退出（审核 P1-4）。</summary>
    private bool _scanShutdownIncomplete;

    /// <summary>关窗时 IPC 导入请求没在宽限内收尾：跳过库与文件日志释放。</summary>
    private bool _ipcShutdownIncomplete;

    private DeviceQueueViewModel? _selectedDevice;
    private bool _isDeviceAppsMode;
    private bool _isDeviceAppsMultiSelectMode;
    private HashSet<DeviceAppRow> _deviceAppsDragBaseSelection = new();
    private readonly ConcurrentDictionary<string, byte> _deviceAppsPrefetching = new();
    private CancellationTokenSource? _deviceAppsCts;
    private string _deviceAppsSignature = "";
    private readonly ObservableCollection<DeviceAppRow> _deviceApps = new();
    private bool _initialized;
    private volatile bool _shuttingDown;
    private Task<StartupDatabasePrewarmResult>? _dbPrewarmTask;
    private LayoutState? _prewarmedLayout;
    private IReadOnlyList<GridColumnState>? _prewarmedColumns;
    private bool _quickCheckDeferred;

    /// <summary>两阶段首屏加载阈值（用户拍板 2026-12-13：总记录数 &gt; 500 启用两阶段上屏）。</summary>
    internal const int TwoStagePreloadThreshold = 500;

    /// <summary>两阶段首屏加载阶段 1 预览行数（填满可视区并顺带预热 LibraryGrid 虚拟化模板）。</summary>
    internal const int TwoStageInitialLimit = 200;

    public MainViewModel(ICliRunner cli, IAfcHelper afc,
        string? scanRootOverride = null, IUiTimer? uiTimer = null, string? pipeNameOverride = null,
        Task<StartupDatabasePrewarmResult>? dbPrewarmTask = null)
    {
        _cli = cli;
        _uiTimer = uiTimer;   // null = 立即上屏（单测默认；生产由 MainWindow 注入 DispatcherUiTimer）
        _ipaFolder = string.IsNullOrWhiteSpace(scanRootOverride) ? DefaultIpaFolder : scanRootOverride;
        _pipeNameOverride = pipeNameOverride;
        _dbPrewarmTask = dbPrewarmTask;

        // Progress<T> 在创建线程（UI）捕获同步上下文：后台 Report 异步投递，不阻塞调用方（硬约束 #2）
        _log = new Progress<LogLine>(AppendLog);
        _queueEvents = new Progress<QueueEvent>(OnQueueEvent);
        _batchProgress = new Progress<IReadOnlyList<PackageRow>>(ApplyBatchRows);   // M4-a：分批上屏
        _iconProgress = new Progress<(LibraryRow Row, string? Key, object? Image)>(ApplyIcon);   // M4-b2：图标解码完回 UI
        _uiMarshaller = new Progress<Action>(action => action());

        // B3：回读（ideviceinstaller list --xml）作为成功判定第三条，并提供已安装集合
        _readback = new ReadbackService(cli);
        _queue = new QueueService(cli, afc, _readback, _queueEvents, _log);

        CompatFilterOptions = new[]
        {
            new CompatFilterOption(CompatFilterMode.Off, Strings.Main_CompatFilter_Off),
            new CompatFilterOption(CompatFilterMode.Installable, Strings.Main_CompatFilter_Installable),
            new CompatFilterOption(CompatFilterMode.Adapted, Strings.Main_CompatFilter_Adapted),
        };
        BundleDisplayOptions = new[]
        {
            new BundleModeOption(LibraryBundleDisplayMode.Collapsed, Strings.Main_Library_BundleModeCollapsed),
            new BundleModeOption(LibraryBundleDisplayMode.Adjacent, Strings.Main_Library_BundleModeAdjacent),
            new BundleModeOption(LibraryBundleDisplayMode.Off, Strings.Main_Library_BundleModeOff),
        };
        GroupFilterOptions = new() { new(AllGroupLabel, true) };
        GroupComboOptions = new()
        {
            new(AllGroupLabel, true),
            new(Strings.Main_Menu_ManageGroups, true, isManageAction: true),
        };

        RefreshDevicesCommand = new AsyncRelayCommand(() => RefreshDevicesAsync(incremental: false));
        EnqueueCommand = new AsyncRelayCommand(EnqueueAsync,
            () => SelectedDevice is not null && SelectedLibraryRow is { IsGroup: false });
        ToggleLogModeCommand = new AsyncRelayCommand(ToggleLogModeAsync);   // b3a：日志面板 简洁 ⇄ 详细
        // 命令内部异常：状态红字 + 日志（用户 2026-10-30 拍板）。
        // 注意别单独再订阅一次——下面这个循环已经包含全部命令（审核 P1-2 双重订阅）。

        foreach (var command in new AsyncRelayCommand[]
                 {
                     RefreshDevicesCommand, EnqueueCommand, ToggleLogModeCommand,
                 })
        {
            command.Failed += ReportError;
        }

        RescanCommand = new AsyncRelayCommand(ManualScanAsync,
            () => !_shuttingDown && _activeScanTask is not { IsCompleted: false } && Volatile.Read(ref _manualScanRunning) == 0);   // 手动快速刷新（扫描/调根中禁用，P2-6 / M4-2）
        RescanCommand.Failed += ReportError;

        // 全量重扫（2026-10-31 用户要）：连已成功的行也重新解析，补旧版本入库后为空的深字段
        RescanAllCommand = new AsyncRelayCommand(ManualRescanAllAsync,
            () => !_shuttingDown && _activeScanTask is not { IsCompleted: false } && Volatile.Read(ref _manualScanRunning) == 0);
        RescanAllCommand.Failed += ReportError;

        // 全局未处理异常（App 级）也进状态栏 + 日志。事件可能来自任意线程（AppDomain / 线程池），
        // 所以 ReportError 内部会先切回 UI 线程；用方法引用是为了关窗时能退订（审核 P1-2）。
        App.UnhandledErrorReported += OnUnhandledError;
        Views.AppTheme.ThemeChanged += OnAppThemeChanged;
    }

    public ObservableCollection<DeviceQueueViewModel> Devices { get; } = new();

    /// <summary>
    /// 资料库网格的稳定虚拟数据源（A1 / P2-14）：始终暴露同一个 <see cref="VirtualLibraryList"/> 实例，
    /// O(1) 替换底层只读切片并复用 <c>DataGridRow</c> 容器；<c>IndexOf</c> 借助索引表降为 O(1)。
    /// </summary>
    public IReadOnlyList<LibraryRow> LibraryRows => _libraryRows;

    private void SetLibraryRows(IReadOnlyList<LibraryRow> rows, Dictionary<LibraryRow, int>? indexMap = null)
    {
        if (_libraryRows.ReplaceAll(rows, indexMap))
        {
            OnPropertyChanged(nameof(IsLibraryEmptyHintVisible));
            JumpBucketsChanged?.Invoke();
        }
    }

    internal event Action? JumpBucketsChanged;
    internal event Action? LibraryPrefetchCompleted;
    internal bool HasValidLibraryPrefetchForTest => _libraryView.HasValidPrefetch;

    internal sealed record LibraryRebuildPerfSample(
        string Source,
        string QueryText,
        LibrarySort Sort,
        LibraryBundleDisplayMode BundleMode,
        int InputFiles,
        int OutputRows,
        bool UsedPrefetch,
        double DebounceMs,
        double DispatchWaitMs,
        double RootMs,
        double BuildMs,
        double FilterSortMs,
        double RegroupMs,
        double AssembleMs,
        double IndexMapMs,
        double BindAndJumpMs,
        double JumpIndexMs,
        double SelectMs,
        double CountMs,
        double IconsMs,
        double TotalSyncMs);

    internal Action<LibraryRebuildPerfSample>? LibraryRebuildMeasured { get; set; }

    private long _searchQueuedTimestamp;
    private long _rebuildQueuedTimestamp;
    private double _pendingDebounceMs;
    private string _pendingRebuildSource = "other";
    private double _lastJumpIndexMs;
    private CancellationTokenSource? _libraryBuildCts;
    private int[]? _precomputedJumpCounts;
    private int[]? _precomputedJumpFirstIndices;

    internal void BuildActiveJumpIndex(int[] counts, int[] firstIndices)
    {
        if (!IsDeviceAppsMode && _precomputedJumpCounts is not null && _precomputedJumpFirstIndices is not null)
        {
            Array.Copy(_precomputedJumpCounts, counts, counts.Length);
            Array.Copy(_precomputedJumpFirstIndices, firstIndices, firstIndices.Length);
            return;
        }

        var t0 = Stopwatch.GetTimestamp();
        if (IsDeviceAppsMode)
        {
            AlphabetBuckets.BuildIndex(DeviceApps, static r => r.Name, null, counts, firstIndices);
        }
        else
        {
            AlphabetBuckets.BuildIndex(
                _libraryRows,
                static r => r.NameText,
                static r => !r.IsAppendedSeparator && !r.IsMissing,
                counts,
                firstIndices);
        }
        _lastJumpIndexMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    /// <summary>左侧当前视图：false = 资料库，true = 当前设备的用户 App（系统 App 不展示）。</summary>
    public bool IsDeviceAppsMode
    {
        get => _isDeviceAppsMode;
        set
        {
            if (!SetProperty(ref _isDeviceAppsMode, value)) return;
            OnPropertyChanged(nameof(IsLibraryScanOverlayVisible));
            OnPropertyChanged(nameof(IsLibraryEmptyHintVisible));
            OnPropertyChanged(nameof(ShowLibrarySelectedCount));
            if (value) _ = SafeFireAndForget.Run(RefreshDeviceAppsAsync, "刷新设备应用");
            else
            {
                try { _deviceAppsCts?.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
                ExitDeviceAppsMultiSelect();
            }
            JumpBucketsChanged?.Invoke();
        }
    }

    public ObservableCollection<DeviceAppRow> DeviceApps => _deviceApps;

    public IReadOnlyList<QueueColumnSetting> QueueColumnSettings => _queueColumnSettings;

    private void ApplyQueueColumnsToDevices()
    {
        var visible = QueueColumns.OrderedVisible(_queueColumnSettings);
        foreach (var device in Devices) device.ApplyQueueColumns(visible);
        OnPropertyChanged(nameof(QueueColumnSettings));
    }

    private string _deviceAppsCountText = Strings.Main_DeviceApps_CountNotRead;

    public string DeviceAppsCountText
    {
        get => _deviceAppsCountText;
        private set => SetProperty(ref _deviceAppsCountText, value);
    }

    /// <summary>设备应用页的独立多选（与资料库多选互不影响）。</summary>
    public bool IsDeviceAppsMultiSelectMode
    {
        get => _isDeviceAppsMultiSelectMode;
        private set
        {
            if (!SetProperty(ref _isDeviceAppsMultiSelectMode, value)) return;
            OnPropertyChanged(nameof(DeviceAppsMultiSelectButtonText));
            OnPropertyChanged(nameof(DeviceAppsSelectedCount));
            OnPropertyChanged(nameof(DeviceAppsSelectedCountText));
            OnPropertyChanged(nameof(DeviceAppsBatchUninstallText));
            OnPropertyChanged(nameof(HasSelectedDeviceApps));
        }
    }

    public int DeviceAppsSelectedCount => _deviceAppsSelectedCount;
    private int _deviceAppsSelectedCount;

    private void RecountDeviceAppsSelected()
    {
        var count = 0;
        foreach (var row in DeviceApps)
            if (row.IsMultiSelected) count++;
        _deviceAppsSelectedCount = count;
    }

    public string DeviceAppsMultiSelectButtonText =>
        IsDeviceAppsMultiSelectMode
            ? Strings.Format(nameof(Strings.Main_MultiSelect_OnFormat), DeviceAppsSelectedCount)
            : Strings.Main_MultiSelect_Off;

    public string DeviceAppsSelectedCountText =>
        IsDeviceAppsMultiSelectMode
            ? Strings.Format(nameof(Strings.Main_MultiSelect_SelectedCountFormat), DeviceAppsSelectedCount)
            : "";

    public string DeviceAppsBatchUninstallText =>
        Strings.Format(nameof(Strings.Main_DeviceApps_BatchUninstallFormat), DeviceAppsSelectedCount);

    public bool HasSelectedDeviceApps => DeviceAppsSelectedCount > 0;

    private void NotifyDeviceAppsSelectionChanged()
    {
        OnPropertyChanged(nameof(DeviceAppsSelectedCount));
        OnPropertyChanged(nameof(DeviceAppsSelectedCountText));
        OnPropertyChanged(nameof(DeviceAppsMultiSelectButtonText));
        OnPropertyChanged(nameof(DeviceAppsBatchUninstallText));
        OnPropertyChanged(nameof(HasSelectedDeviceApps));
    }

    /// <summary>资料库行高（DIP）；写入即持久化到 <c>Grid.RowHeight</c>（后台写，不阻塞 UI）。</summary>
    public double LibraryRowHeight
    {
        get => _libraryRowHeight;
        set
        {
            var clamped = Math.Clamp(value, LibraryPrefs.MinRowHeight, LibraryPrefs.MaxRowHeight);
            if (!SetProperty(ref _libraryRowHeight, clamped)) return;
            if (_db is null) return;

            // 审查 N2/N9：设置写入不能在 UI 线程同步做（库被外部锁住最长等 busy_timeout）；
            // 统一用后台 Task + **Task 内部** try/catch（外层 try 抓不到 Task 内异常）。
            var db = _db;
            var text = LibraryPrefs.FormatRowHeight(clamped);
            _ = SafeFireAndForget.Run(() => Task.Run(() =>
            {
                try { SettingsStore.SetString(db, LibraryPrefs.RowHeightSettingKey, text); }
                catch (Exception ex) { _log.Report(LogLine.Detail($"保存行高设置失败：{ex.GetType().Name}: {ex.Message}")); }
            }), "保存行高");
        }
    }

    private readonly SearchScope _searchScope = new();
    private SearchMatchMode _searchMatchMode = SearchMatchMode.Contains;

    /// <summary>搜索范围（多选列字段；2026-11-01 用户定：全部列都能搜）。</summary>
    public SearchScope SearchScope => _searchScope;

    /// <summary>兼容性下拉框（2026-11-05）：关 / 可安装 / 已适配；选择持久化。</summary>
    private CompatFilterMode _compatFilterMode = CompatFilterMode.Off;
    private AdvancedFilterState _advancedFilter = new();

    public sealed record CompatFilterOption(CompatFilterMode Mode, string Label);
    public sealed record BundleModeOption(LibraryBundleDisplayMode Mode, string Label);

    public IReadOnlyList<CompatFilterOption> CompatFilterOptions { get; }
    public IReadOnlyList<BundleModeOption> BundleDisplayOptions { get; }

    public CompatFilterMode CompatFilterMode
    {
        get => _compatFilterMode;
        set
        {
            if (!SetProperty(ref _compatFilterMode, value)) return;
            _libraryView.CompatFilter = value;
            TriggerInteractiveRebuild();
            if (_db is not null) SaveSetting("Grid.CompatMode", FormatCompatMode(value));
        }
    }

    internal static string FormatBundleMode(LibraryBundleDisplayMode mode) => mode switch
    {
        LibraryBundleDisplayMode.Adjacent => "adjacent",
        LibraryBundleDisplayMode.Off => "off",
        _ => "collapsed",
    };

    internal static LibraryBundleDisplayMode ParseBundleMode(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "collapsed" or "true" or "1" => LibraryBundleDisplayMode.Collapsed,
        "off" or "false" or "0" => LibraryBundleDisplayMode.Off,
        _ => LibraryBundleDisplayMode.Adjacent,
    };

    private static string FormatCompatMode(CompatFilterMode mode) => mode switch
    {
        CompatFilterMode.Installable => "installable",
        CompatFilterMode.Adapted => "adapted",
        _ => "off",
    };

    private static CompatFilterMode ParseCompatMode(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "installable" => CompatFilterMode.Installable,
        "adapted" => CompatFilterMode.Adapted,
        _ => CompatFilterMode.Off,
    };

    /// <summary>把当前设备的机型/系统版本喂给资料库（兼容过滤用）。</summary>
    private string? _lastMismatchProduct;

    private void SyncLibraryDeviceContext()
    {
        var device = SelectedDevice?.Device;
        _libraryView.DeviceProductType = device?.Product;
        _libraryView.DeviceVersion = device?.Version;
        _libraryView.DeviceHardwareModel = device?.HardwareModel;

        var (_, mismatch) = DeviceScreen.Resolve(device?.HardwareModel, device?.Product);
        if (mismatch && !string.Equals(_lastMismatchProduct, device?.Product, StringComparison.Ordinal))
        {
            _lastMismatchProduct = device?.Product;
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_DeviceModelMismatchFormat), device?.Product ?? Strings.Main_Status_UnknownValue),
                logMessage: $"机型识别证据冲突（{device?.Product}），已按 HardwareModel 处理");
        }
    }

    // ── 高级筛选（2026-11-05） ────────────────────────────────────────────
    public bool AdvancedFilterEnabled
    {
        get => _advancedFilter.Enabled;
        set
        {
            if (_advancedFilter.Enabled == value) return;
            _advancedFilter.Enabled = value;
            _advancedFilter.Touch();
            _libraryView.AdvancedFilter = _advancedFilter;
            OnPropertyChanged();
            TriggerInteractiveRebuild();
            SaveAdvancedFilter();
        }
    }

    internal AdvancedFilterState CaptureAdvancedFilter() => _advancedFilter.Clone();

    internal void ApplyAdvancedFilter(AdvancedFilterState state)
    {
        _advancedFilter = state;
        _advancedFilter.Enabled = state.Enabled;
        _advancedFilter.Touch();
        _libraryView.AdvancedFilter = _advancedFilter;
        OnPropertyChanged(nameof(AdvancedFilterEnabled));
        TriggerInteractiveRebuild();
        SaveAdvancedFilter();
    }

    private void SaveAdvancedFilter() =>
        SaveSetting("Grid.AdvancedFilter", AdvancedFilterCodec.Serialize(_advancedFilter));

    /// <summary>匹配方式：包含 / 前缀 / 精确。</summary>
    public SearchMatchMode SearchMatchMode => _searchMatchMode;

    /// <summary>计数文案（"N 个包 / M 组"）：重建时算一次，不再每来一行重算全表（审核 P3-7）。</summary>
    public string LibraryCountText
    {
        get => _libraryCountText;
        private set => SetProperty(ref _libraryCountText, value);
    }

    private readonly LogObservableCollection _logLines = new();

    /// <summary>b3b：界面日志行（结构化对象；XAML 用 ToString + IsError/IsEnd 渲染）。</summary>
    public ObservableCollection<LogLine> LogLines => _logLines;

    public AsyncRelayCommand RefreshDevicesCommand { get; }
    public AsyncRelayCommand EnqueueCommand { get; }

    /// <summary>b3a：日志面板模式切换（2026-10-31 用户拍板；选择写进 Settings 记住）。</summary>
    public AsyncRelayCommand ToggleLogModeCommand { get; }

    /// <summary>按钮文字随模式变：简洁 → 「切到详细」，详细 → 「切到简洁」。</summary>
    public string LogModeButtonText => _logMode == LogMode.Simple ? Strings.Main_Log_SwitchToDetail : Strings.Main_Log_SwitchToSimple;

    /// <summary>手动快速刷新：只解析新增/变化的包，没变的复用库里的结果。</summary>
    public AsyncRelayCommand RescanCommand { get; }

    /// <summary>全量重扫：所有在位文件都重新解析一遍（含已成功的行），补深字段 / 图标。</summary>
    public AsyncRelayCommand RescanAllCommand { get; }

    public event Action<string?>? SelectedDeviceChanging;

    public bool HasSelectedDevice => _selectedDevice is not null;

    public DeviceQueueViewModel? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (EqualityComparer<DeviceQueueViewModel?>.Default.Equals(_selectedDevice, value)) return;
            SelectedDeviceChanging?.Invoke(_selectedDevice?.Device.Udid);
            if (!SetProperty(ref _selectedDevice, value)) return;
            OnPropertyChanged(nameof(HasSelectedDevice));
            SyncLibraryDeviceContext();
            if (_compatFilterMode != CompatFilterMode.Off) RefreshLibraryRows(force: true);
            if (_isDeviceAppsMode)
            {
                ExitDeviceAppsMultiSelect();
                _ = SafeFireAndForget.Run(RefreshDeviceAppsAsync, "刷新设备应用");
            }
            EnqueueCommand.RaiseCanExecuteChanged();
            RefreshLibraryMarkers();
            StartProgressHideCountdown(value);
        }
    }

    /// <summary>
    /// 点设备页签（2026-11-02 用户定）：点**当前已选中**的页签不会触发 <see cref="SelectedDevice"/> 变化，
    /// 但"停留 800 ms 隐藏终态进度"仍需生效 → 由 code-behind 在页签 MouseDown 时调这里。
    /// </summary>
    public void NoteDeviceTabClicked(DeviceQueueViewModel device)
    {
        if (ReferenceEquals(SelectedDevice, device)) StartProgressHideCountdown(device);
    }

    /// <summary>
    /// 点设备页签**停留 800 ms** 后隐藏"终态整格填充"（2026-11-02 用户定，docs/07 §3.10）。
    /// 只有终态（全绿/全红）才隐藏；队列再变化时 <see cref="DeviceQueueViewModel.RecomputeProgress"/> 会解除隐藏。
    /// </summary>
    private void StartProgressHideCountdown(DeviceQueueViewModel? device)
    {
        _progressHideTimer?.Stop();
        _progressHideTimer = null;
        if (device is null) return;

        var target = device;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!ReferenceEquals(_progressHideTimer, timer)) return;
            _progressHideTimer = null;
            if (ReferenceEquals(SelectedDevice, target) && target.IsProgressTerminal) target.SuppressProgress();
        };
        _progressHideTimer = timer;
        timer.Start();
    }

    /// <summary>网格里选中的行（组行选中只用于展开/收起，不能入队）。</summary>
    public LibraryRow? SelectedLibraryRow
    {
        get => _selectedRow;
        set
        {
            if (!SetProperty(ref _selectedRow, value)) return;
            EnqueueCommand.RaiseCanExecuteChanged();
        }
    }

    /// <summary>安装到…窗口的刷新按钮：等待一次完整设备刷新。</summary>
    public Task RefreshDevicesForInstallDialogAsync() => RefreshDevicesAsync(incremental: false);

    /// <summary>多选模式（2026-11-07）：仅本次运行，不写 Settings。</summary>
    public bool IsMultiSelectMode
    {
        get => _isMultiSelectMode;
        private set
        {
            if (!SetProperty(ref _isMultiSelectMode, value)) return;
            OnPropertyChanged(nameof(MultiSelectButtonText));
            OnPropertyChanged(nameof(MultiSelectedCount));
            OnPropertyChanged(nameof(MultiSelectedCountText));
            OnPropertyChanged(nameof(ShowLibrarySelectedCount));
        }
    }

    public int MultiSelectedCount => _multiSelectedCount;

    public bool ShowLibrarySelectedCount => !IsDeviceAppsMode && IsMultiSelectMode;

    public string MultiSelectedCountText =>
        IsMultiSelectMode
            ? Strings.Format(nameof(Strings.Main_MultiSelect_SelectedCountFormat), MultiSelectedCount)
            : "";

    private void RecountMultiSelected()
    {
        var count = 0;
        foreach (var row in _libraryView.AllFiles)
            if (!row.IsGroup && row.IsMultiSelected) count++;
        _multiSelectedCount = count;
    }

    public string MultiSelectButtonText =>
        IsMultiSelectMode
            ? Strings.Format(nameof(Strings.Main_MultiSelect_OnFormat), MultiSelectedCount)
            : Strings.Main_MultiSelect_Off;

    private void NotifyMultiSelectionChanged()
    {
        OnPropertyChanged(nameof(MultiSelectedCount));
        OnPropertyChanged(nameof(MultiSelectedCountText));
        OnPropertyChanged(nameof(MultiSelectButtonText));
    }

    public void ToggleMultiSelectMode()
    {
        var measure = Services.PerfProbeLog.IsEnabled;
        var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
        IsMultiSelectMode = !IsMultiSelectMode;
        if (!IsMultiSelectMode) ClearMultiSelection(rebuild: false);
        RefreshLibraryRows(force: true);
        NotifyMultiSelectionChanged();
        if (measure)
        {
            Services.PerfProbeLog.WritePhase(
                "C8-MultiSelect",
                $"action=toggleMode active={(IsMultiSelectMode ? 1 : 0)} rows={_libraryRows.Count} elapsed_us={Services.PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
        }
    }

    /// <summary>多选模式下单击文件行：切换选中（组行 / 非多选模式返回 false）。</summary>
    public bool ToggleLibraryMultiSelect(LibraryRow row)
    {
        if (!IsMultiSelectMode || row.IsGroup) return false;
        var measure = Services.PerfProbeLog.IsEnabled;
        var t0 = measure ? Stopwatch.GetTimestamp() : 0L;

        // 可见行只改属性让 DataTrigger 染色；不要为一次单击重建 50k 行。
        // 被筛选隐藏后追加到末尾的行：取消选中后必须重建，把它移出列表。
        var visibleInFilter = _visibleRowIndexByRow.ContainsKey(row);
        row.IsMultiSelected = !row.IsMultiSelected;
        _multiSelectedCount += row.IsMultiSelected ? 1 : -1;
        NotifyMultiSelectionChanged();
        if (!row.IsMultiSelected && !visibleInFilter)
            RefreshLibraryRows(force: true);
        if (measure)
        {
            Services.PerfProbeLog.WritePhase(
                "C8-MultiSelect",
                $"action=click selected={_multiSelectedCount} elapsed_us={Services.PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
        }
        return true;
    }

    /// <summary>
    /// 多选拖动开始：记录拖拽前基线；拖动范围按“每行切换”计算，而不是只选中。
    /// </summary>
    public bool BeginDragSelection(LibraryRow anchor)
    {
        if (!IsMultiSelectMode || anchor.IsGroup || anchor.IsAppendedSeparator) return false;

        if (_visibleRowIndexByRow.TryGetValue(anchor, out var anchorIndex) &&
            LibraryRows.Count == _visibleFilteredRows.Count)
        {
            _dragScopeRows = _visibleFilteredRows;
            _dragScopeIndexByRow = _visibleRowIndexByRow;
        }
        else
        {
            var scope = new List<LibraryRow>(LibraryRows.Count);
            var scopeIndex = new Dictionary<LibraryRow, int>(LibraryRows.Count);
            for (var i = 0; i < LibraryRows.Count; i++)
            {
                var item = LibraryRows[i];
                if (item.IsGroup || item.IsAppendedSeparator) continue;
                scopeIndex[item] = scope.Count;
                scope.Add(item);
            }
            if (!scopeIndex.TryGetValue(anchor, out anchorIndex)) return false;
            _dragScopeRows = scope;
            _dragScopeIndexByRow = scopeIndex;
        }

        _dragBaseSelection = _libraryView.AllFiles
            .Where(r => !r.IsGroup && r.IsMultiSelected)
            .ToHashSet();
        _dragAnchorIndex = anchorIndex;
        _dragPrevFirst = -1;
        _dragPrevLast = -1;
        return true;
    }

    /// <summary>拖动范围：anchor 与 current 之间的行相对拖拽前状态切换（反选）；组行跳过。</summary>
    public void SelectDragRange(LibraryRow anchor, LibraryRow current)
    {
        if (!IsMultiSelectMode) return;
        var scopeRows = _dragScopeRows.Count > 0 ? _dragScopeRows : _visibleFilteredRows;
        var scopeIndex = _dragScopeRows.Count > 0 ? _dragScopeIndexByRow : _visibleRowIndexByRow;
        if (_dragAnchorIndex >= 0 &&
            _dragAnchorIndex < scopeRows.Count &&
            ReferenceEquals(scopeRows[_dragAnchorIndex], anchor) &&
            scopeIndex.TryGetValue(current, out var currentIndex))
        {
            var beforeCount = _multiSelectedCount;
            MultiSelectRange.ApplyIncremental(
                scopeRows,
                _dragAnchorIndex,
                currentIndex,
                ref _dragPrevFirst,
                ref _dragPrevLast,
                _dragBaseSelection,
                static row => row.IsGroup || row.IsAppendedSeparator,
                (_, isSelected) => _multiSelectedCount += isSelected ? 1 : -1);
            if (_multiSelectedCount != beforeCount)
                NotifyMultiSelectionChanged();
            return;
        }

        if (!MultiSelectRange.Apply(
                scopeRows,
                anchor,
                current,
                _dragBaseSelection,
                row => row.IsGroup || row.IsAppendedSeparator))
            return;
        RecountMultiSelected();
        NotifyMultiSelectionChanged();
    }

    /// <summary>设备应用拖动开始：与资料库同一套范围选择契约。</summary>
    public bool BeginDeviceAppDragSelection(DeviceAppRow anchor)
    {
        if (!IsDeviceAppsMultiSelectMode || !DeviceApps.Contains(anchor)) return false;
        _deviceAppsDragBaseSelection = DeviceApps.Where(r => r.IsMultiSelected).ToHashSet();
        return true;
    }

    /// <summary>设备应用拖动范围：复用 <see cref="MultiSelectRange"/>，不另写一套反选逻辑。</summary>
    public void SelectDeviceAppDragRange(DeviceAppRow anchor, DeviceAppRow current)
    {
        if (!IsDeviceAppsMultiSelectMode) return;
        if (!MultiSelectRange.Apply(
                DeviceApps,
                anchor,
                current,
                _deviceAppsDragBaseSelection,
                static _ => false))
            return;
        RecountDeviceAppsSelected();
        NotifyDeviceAppsSelectionChanged();
    }

    /// <summary>全选：只选当前筛选后可见的文件行，不含被筛选隐藏后追加到末尾的行。</summary>
    public void SelectAllVisibleLibraryRows()
    {
        if (!IsMultiSelectMode) return;
        var visibleCount = 0;
        foreach (var row in _visibleFilteredRows)
        {
            if (row.IsGroup) continue;
            visibleCount++;
            if (!row.IsMultiSelected)
            {
                row.IsMultiSelected = true;
                _multiSelectedCount++;
            }
        }
        NotifyMultiSelectionChanged();

        var hiddenMatching = _libraryView.FilteredFiles.Count(r => !r.IsGroup && !r.IsMissing && !r.IsMultiSelected);
        if (hiddenMatching > 0)
        {
            AppendLog($"全选：已选中可见项 {visibleCount} 个；另有 {hiddenMatching} 个匹配项当前不可见，按「当前可见」口径未选中", LogKind.Detail);
        }
    }

    /// <summary>全部取消选中：清空整个选中集合（包括被筛选隐藏的已选项）。</summary>
    public void ClearMultiSelection() => ClearMultiSelection(rebuild: true);

    private void ClearMultiSelection(bool rebuild)
    {
        foreach (var row in _libraryView.AllFiles)
            if (row.IsMultiSelected) row.IsMultiSelected = false;
        _multiSelectedCount = 0;
        NotifyMultiSelectionChanged();
        if (rebuild) RefreshLibraryRows(force: true);
    }

    // ── 用户分组（N1） ───────────────────────────────────────────────────────

    private static string AllGroupLabel => Strings.Main_Group_All;

    private static bool IsReservedAllGroupName(string name) =>
        string.Equals(name, AllGroupLabel, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(name, "全部", StringComparison.OrdinalIgnoreCase);

    /// <summary>「全部」+ 各分组；仅本次运行，不写 Settings。</summary>
    public ObservableCollection<GroupFilterOption> GroupFilterOptions { get; }

    /// <summary>资料库顶栏分组下拉项：「全部」+ 各分组 +「管理分组…」动作项。</summary>
    public ObservableCollection<GroupFilterOption> GroupComboOptions { get; }

    public string ActiveGroupName
    {
        get => _activeGroupName;
        set
        {
            if (_rebuildingGroupOptions) return;
            if (string.Equals(value, Strings.Main_Menu_ManageGroups, StringComparison.Ordinal)) return;
            var normalized = string.IsNullOrWhiteSpace(value) ? AllGroupLabel : value;
            if (!string.Equals(normalized, AllGroupLabel, StringComparison.Ordinal) &&
                (!_groupRowIds.TryGetValue(normalized, out var members) || members.Count == 0))
                normalized = AllGroupLabel; // 空分组不可选中
            if (string.Equals(normalized, _activeGroupName, StringComparison.Ordinal)) return;
            _activeGroupName = normalized;
            ApplyGroupFilter();
            OnPropertyChanged(nameof(ActiveGroupName));
        }
    }

    /// <summary>把当前分组成员 Id 下发给 LibraryView（全部 = null）。</summary>
    private void ApplyGroupFilter(bool rebuild = true)
    {
        if (string.Equals(_activeGroupName, AllGroupLabel, StringComparison.Ordinal) ||
            !_groupRowIds.TryGetValue(_activeGroupName, out var ids))
            _libraryView.GroupRowIds = null;
        else
            _libraryView.GroupRowIds = ids;
        if (rebuild) TriggerInteractiveRebuild();
    }

    private async Task ReloadGroupsAsync(IReadOnlyList<LibraryRow> rows, bool rebuild = true)
    {
        Task pendingSave;
        lock (_groupSaveLock) pendingSave = _groupSaveTask;
        try { await pendingSave.ConfigureAwait(true); } catch { /* 写盘失败已记录 */ }

        var dataDir = AppPaths.DataDirectory;
        var (groupFile, warning) = await Task.Run(() =>
        {
            var file = GroupStore.Load(dataDir, out var w);
            return (file, w);
        }).ConfigureAwait(true);

        if (_shuttingDown) return;
        _groupFile = groupFile;
        if (warning is not null) AppendLog(warning, LogKind.Error);
        var resolved = GroupStore.Resolve(_groupFile, rows);
        _groupRowIds = resolved.RowIds;
        if (resolved.Changed) SaveGroups();

        RebuildGroupOptions(rebuild);
    }

    /// <summary>重建下拉集合时避免 ComboBox 的瞬时 null 把当前分组重置成「全部」。</summary>
    private void RebuildGroupOptions(bool rebuild = true)
    {
        var active = _activeGroupName;
        _rebuildingGroupOptions = true;
        try
        {
            GroupFilterOptions.Clear();
            GroupFilterOptions.Add(new GroupFilterOption(AllGroupLabel, true));
            GroupComboOptions.Clear();
            GroupComboOptions.Add(new GroupFilterOption(AllGroupLabel, true));
            foreach (var group in _groupFile.Groups)
            {
                var selectable = _groupRowIds.TryGetValue(group.Name, out var members) && members.Count > 0;
                var option = new GroupFilterOption(group.Name, selectable);
                GroupFilterOptions.Add(option);
                GroupComboOptions.Add(option);
            }
            GroupComboOptions.Add(new GroupFilterOption(Strings.Main_Menu_ManageGroups, true, isManageAction: true));
        }
        finally
        {
            _rebuildingGroupOptions = false;
        }
        if (!GroupFilterOptions.Any(o => string.Equals(o.Name, active, StringComparison.Ordinal)) ||
            (!string.Equals(active, AllGroupLabel, StringComparison.Ordinal) &&
             !GroupFilterOptions.Any(o => string.Equals(o.Name, active, StringComparison.Ordinal) && o.IsSelectable)))
            active = AllGroupLabel;
        _activeGroupName = active;
        OnPropertyChanged(nameof(ActiveGroupName));
        ApplyGroupFilter(rebuild);
    }

    private void RefreshGroupOptions()
    {
        RebuildGroupOptions();
    }

    private void SaveGroups()
    {
        var snapshot = SnapshotGroupFile(_groupFile);
        var dataDir = AppPaths.DataDirectory;
        lock (_groupSaveLock)
        {
            var previous = _groupSaveTask;
            _groupSaveTask = SaveGroupsAfterAsync(previous, snapshot, dataDir);
        }
        _ = SafeFireAndForget.Run(() =>
        {
            lock (_groupSaveLock) return _groupSaveTask;
        }, "保存分组");
    }

    private async Task SaveGroupsAfterAsync(Task previous, GroupFile snapshot, string dataDir)
    {
        try { await previous.ConfigureAwait(false); } catch { /* 前序失败已写日志 */ }

        await Task.Run(() =>
        {
            if (!GroupStore.Save(snapshot, dataDir, out var error))
            {
                ReportError(
                    Strings.Format(nameof(Strings.Main_Status_SaveGroupsFailedFormat), error ?? Strings.Main_Status_UnknownValue),
                    logMessage: "未能保存分组：" + error);
            }
        }).ConfigureAwait(false);
    }

    private static GroupFile SnapshotGroupFile(GroupFile source) => new()
    {
        Version = source.Version,
        Groups = source.Groups.Select(g => new UserGroup
        {
            Name = g.Name,
            Members = g.Members.Select(m => new GroupMember
            {
                VolumeSerial = m.VolumeSerial,
                FileIdHigh = m.FileIdHigh,
                FileIdLow = m.FileIdLow,
                Path = m.Path,
                NormalizedPath = m.NormalizedPath,
                BundleId = m.BundleId,
                Version = m.Version,
                Build = m.Build,
                FileSize = m.FileSize,
            }).ToList(),
        }).ToList(),
    };

    public string? CreateGroup(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length == 0) return Strings.Main_Group_ErrorEmptyName;
        if (IsReservedAllGroupName(name)) return Strings.Format(nameof(Strings.Main_Group_ErrorReservedNameFormat), AllGroupLabel);
        if (_groupFile.Groups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
            return Strings.Main_Group_ErrorAlreadyExists;
        _groupFile.Groups.Add(new UserGroup { Name = name });
        SaveGroups();
        RefreshGroupOptions();
        AppendLog($"新建分组：{name}", LogKind.Detail);
        return null;
    }

    public string? RenameGroup(string oldName, string newName)
    {
        newName = (newName ?? "").Trim();
        if (newName.Length == 0) return Strings.Main_Group_ErrorEmptyName;
        if (IsReservedAllGroupName(newName)) return Strings.Format(nameof(Strings.Main_Group_ErrorReservedNameFormat), AllGroupLabel);
        var group = _groupFile.Groups.FirstOrDefault(g => string.Equals(g.Name, oldName, StringComparison.OrdinalIgnoreCase));
        if (group is null) return Strings.Main_Group_ErrorNotFound;
        if (_groupFile.Groups.Any(g => !ReferenceEquals(g, group) && string.Equals(g.Name, newName, StringComparison.OrdinalIgnoreCase)))
            return Strings.Main_Group_ErrorAlreadyExists;
        var wasActive = string.Equals(_activeGroupName, oldName, StringComparison.OrdinalIgnoreCase);
        group.Name = newName;
        if (_groupRowIds.Remove(oldName, out var groupIds)) _groupRowIds[newName] = groupIds;
        SaveGroups();
        RefreshGroupOptions();
        if (wasActive) ActiveGroupName = newName; else ApplyGroupFilter();
        return null;
    }

    public string? DeleteGroup(string name)
    {
        var group = _groupFile.Groups.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
        if (group is null) return Strings.Main_Group_ErrorNotFound;
        _groupFile.Groups.Remove(group);
        _groupRowIds.Remove(name);
        SaveGroups();
        if (string.Equals(_activeGroupName, name, StringComparison.OrdinalIgnoreCase)) _activeGroupName = AllGroupLabel;
        RefreshGroupOptions();
        ApplyGroupFilter();
        AppendLog($"删除分组：{name}", LogKind.Detail);
        return null;
    }

    public int AddSelectedToGroup(string name)
    {
        var group = _groupFile.Groups.FirstOrDefault(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
        if (group is null) return 0;
        var rows = GetSelectedFileRows();
        if (rows.Count == 0) return 0;
        var added = GroupStore.AddMembers(group, rows);
        if (added > 0) SaveGroups();
        ReloadGroupFilterAfterChange();
        AppendLog(added > 0 ? $"已加入分组「{group.Name}」{added} 个文件" : $"选中文件已在分组「{group.Name}」中", LogKind.Detail);
        return added;
    }

    public int RemoveSelectedFromActiveGroup()
    {
        if (string.Equals(_activeGroupName, AllGroupLabel, StringComparison.Ordinal)) return 0;
        var group = _groupFile.Groups.FirstOrDefault(g => string.Equals(g.Name, _activeGroupName, StringComparison.OrdinalIgnoreCase));
        if (group is null) return 0;
        var rows = GetSelectedFileRows();
        if (rows.Count == 0) return 0;
        var removed = GroupStore.RemoveMembers(group, rows);
        if (removed > 0) SaveGroups();
        ReloadGroupFilterAfterChange();
        AppendLog(removed > 0 ? $"已从分组「{group.Name}」移出 {removed} 个文件" : $"选中文件不在分组「{group.Name}」", LogKind.Detail);
        return removed;
    }

    private List<LibraryRow> GetSelectedFileRows()
    {
        if (IsMultiSelectMode)
            return _libraryView.AllFiles.Where(r => !r.IsGroup && r.IsMultiSelected).ToList();
        return SelectedLibraryRow is { IsGroup: false } row
            ? new List<LibraryRow> { row }
            : new List<LibraryRow>();
    }

    private void ReloadGroupFilterAfterChange()
    {
        var snapshot = _libraryView.AllFilesCount == _libraryView.Rows.Count
            ? _libraryView.Rows
            : _libraryView.AllFiles.ToList();
        var resolved = GroupStore.Resolve(_groupFile, snapshot);
        _groupRowIds = resolved.RowIds;
        if (resolved.Changed) SaveGroups();
        RebuildGroupOptions();
    }

    /// <summary>分组下拉项；空分组 IsSelectable=false，由 ComboBoxItem 置灰且不可选。</summary>
    public sealed class GroupFilterOption
    {
        public GroupFilterOption(string name, bool isSelectable, bool isManageAction = false)
        {
            Name = name;
            IsSelectable = isSelectable;
            IsManageAction = isManageAction;
        }

        public string Name { get; }
        public bool IsSelectable { get; }
        public bool IsManageAction { get; }
    }

    /// <param name="onLayoutReady">
    /// 开库后立刻回调一次三栏布局（M4-b1）：窗口要在扫描前把比例/隐藏状态摆好，
    /// 否则冷扫几十秒期间用户会先看到默认布局再"跳"一下。
    /// </param>
    public async Task InitializeAsync(
        Action<LayoutState, IReadOnlyList<GridColumnState>>? onLayoutReady = null,
        Task? waitForFirstRender = null)
    {
        if (_initialized) return;
        _initialized = true;

        // 顺序有讲究：
        // ① 先开库（若 App.OnStartup 已提前后台预热且移出 quick_check 则几乎零等待）+ 一次应用布局与列配置；
        // ② 若调用方传入首帧完成信号（MainWindow.ContentRendered），此处立即让出 UI 线程先完成骨架首帧渲染，
        //    避免首屏 200 行加载与 JIT 热身阻塞 ContentRendered（§1.4/§3.1）；
        // ③ 首帧就绪后立即并行执行设备刷新与资料库两阶段加载，并保证异常路径下 deviceRefreshTask 不成未观察任务（P3-20）。
        await OpenDatabaseAsync();
        var layout = _prewarmedLayout ?? await LoadLayoutAsync();
        var columns = _prewarmedColumns ?? await LoadGridColumnsAsync();
        _prewarmedLayout = null;
        _prewarmedColumns = null;
        onLayoutReady?.Invoke(layout, columns);

        // P3-24：IPC 导入管道不依赖首帧，先于 waitForFirstRender 启动，避免首帧 0.5 s 窗口内外部导入连接被拒。
        if (_db is not null && !string.Equals(_pipeNameOverride, "", StringComparison.Ordinal))
        {
            _importPipeServer = new ImportPipeServer(
                this,
                _pipeNameOverride,
                message => _log.Report(LogLine.Detail(message)));
            _importPipeServer.Start();
            AppendLog($"IPC 管道已启动：{_importPipeServer.PipeName}", LogKind.Detail);
        }

        if (waitForFirstRender is not null)
            await waitForFirstRender.ConfigureAwait(true);
        if (_shuttingDown) return;

        var deviceRefreshTask = RefreshDevicesAsync(incremental: false);
        var deviceRefreshAwaited = false;
        try
        {
            if (_skipStartupScan)
            {
                var loadTask = LoadLibraryFromDatabaseOnlyAsync();
                _activeScanTask = loadTask;
                await loadTask;
                await deviceRefreshTask;
                deviceRefreshAwaited = true;
                StartDevicePolling();
                ScheduleDeferredQuickCheck();
            }
            else
            {
                // P2-8 + A1 轻量版：先加载 DB 既有快照上屏（与设备刷新并行），再后台静默增量扫描，首屏不再被扫盘或真机枚举绑架；
                // 冷启动（库为空）时跳过空同步，直接走前台扫描。
                var preloaded = await PreloadLibrarySnapshotFromDatabaseAsync();
                await deviceRefreshTask;
                deviceRefreshAwaited = true;
                StartDevicePolling();
                ScheduleDeferredQuickCheck();
                if (!_shuttingDown)
                    await RunScanTrackedAsync(isStartupScan: true, isBackgroundStartupScan: preloaded);
            }
        }
        finally
        {
            if (!deviceRefreshAwaited)
                ObserveTaskQuietly(deviceRefreshTask);
        }
    }

    private static void ObserveTaskQuietly(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private void ScheduleDeferredQuickCheck()
    {
        if (!_quickCheckDeferred || _shuttingDown) return;
        _quickCheckDeferred = false;
        var db = _db;
        if (db is null) return;
        var ct = _lifetimeCts.Token;
        _ = Task.Run(() =>
        {
            if (ct.IsCancellationRequested || _shuttingDown) return;
            var measure = Services.PerfProbeLog.IsEnabled;
            var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
            var ok = db.RunQuickCheck(out var detail);
            if (measure)
            {
                Services.PerfProbeLog.WritePhase(
                    "B1-DbQuickCheck",
                    $"ok={(ok ? 1 : 0)} elapsed_us={Services.PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
            }
            if (!ok && !_shuttingDown)
            {
                _log.Report(LogLine.Error($"后台数据库快速自检发现异常：{detail}，开始自动备份并重建新库…"));
                RunOnUi(() => _ = SafeFireAndForget.Run(
                    () => RecoverCorruptDatabaseAfterQuickCheckAsync(db, detail),
                    "后台坏库自动恢复"));
            }
        }, CancellationToken.None);
    }

    private int _recoveringCorruptDb;

    /// <summary>
    /// P2-17：延后 <c>quick_check</c> 发现页级损坏时复用与启动期一致的恢复链（停写 → 备份 .corrupt → 重建 → 刷新列表与状态栏提示）。
    /// </summary>
    private async Task RecoverCorruptDatabaseAfterQuickCheckAsync(AppDatabase corruptDb, string detail)
    {
        if (_shuttingDown || !ReferenceEquals(_db, corruptDb)) return;
        if (Interlocked.CompareExchange(ref _recoveringCorruptDb, 1, 0) != 0) return;

        try
        {
            CancelIndexPrefetch();
            _libraryBuildCts?.Cancel();
            var runningScan = _activeScanTask;
            if (runningScan is { IsCompleted: false })
            {
                try { await runningScan.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(true); }
                catch { /* 等待扫描结束超时或失败，继续接管恢复 */ }
            }

            if (_shuttingDown || !ReferenceEquals(_db, corruptDb)) return;

            var newDb = await Task.Run(() =>
                AppDatabase.BackupAndRebuildCorrupt(corruptDb, msg => _fileLog?.Write("[DB-Recover] " + msg)))
                .ConfigureAwait(true);

            if (_shuttingDown)
            {
                newDb.Dispose();
                return;
            }

            _db = newDb;
            CreateScanner(newDb);
            await SyncLibraryAsync(new List<PackageRow>()).ConfigureAwait(true);

            var backupPath = newDb.RecoveredFromCorruptionBackupPath;
            var backupName = !string.IsNullOrWhiteSpace(backupPath) ? Path.GetFileName(backupPath) : "corrupt";
            AppendLog($"后台自检检测到数据库损坏（{detail}），已自动备份为 {backupPath ?? "(无)"} 并重建新库", LogKind.Detail);
            ReportStatus(Strings.Format(nameof(Strings.Main_Status_DbRecoveredFormat), backupName), recordHistory: true);
        }
        catch (Exception ex)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_DbUnavailableFormat), ex.Message, AppPaths.DataDirectory),
                logMessage: $"后台坏库自动恢复失败（{detail}）：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            Volatile.Write(ref _recoveringCorruptDb, 0);
        }
    }

    // ── 界面布局（M4-b1，docs/01 §2 / §2.1） ─────────────────────────────────

    /// <summary>读三栏布局（比例 / 日志隐藏 / 浮层宽度）；库没打开时回默认。</summary>
    internal Task<LayoutState> LoadLayoutAsync() => Task.Run(() => LayoutStore.Load(_db));

    /// <summary>存三栏布局；失败只写文件日志（布局存不下来不该影响关窗）。</summary>
    internal void SaveLayout(LayoutState state) => LayoutStore.Save(_db, state, line => _fileLog?.Write(line));

    /// <summary>读网格列配置（顺序 / 宽度 / 显隐）；库没打开或没写过 → 默认 10 列（M4-b2）。</summary>
    internal Task<IReadOnlyList<GridColumnState>> LoadGridColumnsAsync() => LibraryColumns.LoadAsync(_db);

    /// <summary>后台存网格列配置：设置页「应用 / 确定」走这里，避免 UI 线程写库。</summary>
    internal Task SaveGridColumnsAsync(IReadOnlyList<GridColumnState> states, bool throwOnError = false) =>
        LibraryColumns.SaveAsync(_db, states, line => _fileLog?.Write(line), throwOnError);

    /// <summary>存网格列配置：关窗时在 Task.Run 内按实际列状态存一次（docs/06 §3.1）。</summary>
    internal void SaveGridColumns(IReadOnlyList<GridColumnState> states) =>
        LibraryColumns.Save(_db, states, line => _fileLog?.Write(line));

    internal void MarkSettingsWriteIncompleteForClosing()
    {
        _settingsWriteIncomplete = true;
    }

    /// <summary>关窗：取消所有泵与子进程，确保不留孤儿进程（B1 判据）；最后关库与文件日志。</summary>
    public async Task ShutdownAsync(Action<string>? reportStep = null)
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        _devicePollTimer?.Stop();
        _devicePollTimer = null;
        _usbChangeDebounceTimer?.Stop();
        _usbChangeDebounceTimer = null;
        _markersTimer?.Stop();
        _markersTimer = null;
        _progressHideTimer?.Stop();
        _progressHideTimer = null;
        _searchTimer?.Dispose();
        _searchTimer = null;
        _libraryRefreshThrottleTimer?.Dispose();
        _libraryRefreshThrottleTimer = null;

        var deviceAppsCts = Interlocked.Exchange(ref _deviceAppsCts, null);
        if (deviceAppsCts is not null)
        {
            try { deviceAppsCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
            try { deviceAppsCts.Dispose(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
        }

        foreach (var udid in _reconnectTimers.Keys.ToList())
            CancelReconnectResume(udid);

        CancelIndexPrefetch();   // 后台预热任务进关窗链（2026-11-04 审查 P2）
        CancelBackgroundLibraryBuild();
        IconMemoryCache.Shared.WritePerfSnapshot();
        StartupDatabasePrewarm.DisposeUnconsumedAsync(Interlocked.Exchange(ref _dbPrewarmTask, null));
        DetachAppEvents();
        try
        {
            if (_importPipeServer is not null)
            {
                reportStep?.Invoke(Strings.Main_Closing_Step_ClosingImportPipe);
                await _importPipeServer.DisposeAsync().ConfigureAwait(true);
                if (_importPipeServer.HasInFlightRequests)
                {
                    _ipcShutdownIncomplete = true;
                    AppendLog("关闭超时：IPC 导入请求仍未完成，跳过库与文件日志的显式释放", LogKind.Detail);
                }
                _importPipeServer = null;
            }

            try { _lifetimeCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }

            var pendingScan = _activeScanTask;
            if (pendingScan is { IsCompleted: false })
            {
                reportStep?.Invoke(Strings.Main_Closing_Step_WaitingScan);
                try
                {
                    var finished = await Task.WhenAny(pendingScan, Task.Delay(TimeSpan.FromSeconds(5)))
                        .ConfigureAwait(true);
                    if (!ReferenceEquals(finished, pendingScan))
                    {
                        _scanShutdownIncomplete = true;
                        AppendLog("关闭超时：扫描仍未完成，跳过库与文件日志的显式释放", LogKind.Detail);
                    }
                }
                catch
                {
                    // 取消导致的异常不阻断关窗
                }
            }

            reportStep?.Invoke(Strings.Main_Closing_Step_StoppingQueues);
            await _queue.ShutdownAsync();

            // 图标解码任务也要收尾（进度 §5.2 第 8 条）：最多等 2 s，超时不阻断关窗
            if (!_pendingIcons.IsEmpty) reportStep?.Invoke(Strings.Main_Closing_Step_WaitingIcons);
            for (var i = 0; i < 20 && !_pendingIcons.IsEmpty; i++)
            {
                await Task.Delay(100).ConfigureAwait(true);
            }

            Task pendingSettings;
            lock (_settingsWriteGate) pendingSettings = _settingsWriteTask;
            Task pendingGroups;
            lock (_groupSaveLock) pendingGroups = _groupSaveTask;
            if (!pendingSettings.IsCompleted || !pendingGroups.IsCompleted)
                reportStep?.Invoke(Strings.Main_Closing_Step_SavingSettings);

            if (!pendingSettings.IsCompleted)
            {
                try { await pendingSettings.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(true); }
                catch (Exception ex)
                {
                    _settingsWriteIncomplete = true;
                    AppendLog($"关窗等待设置写入未完成：{ex.GetType().Name}: {ex.Message}", LogKind.Detail);
                }
            }

            if (!pendingGroups.IsCompleted)
            {
                try { await pendingGroups.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(true); }
                catch (Exception ex)
                {
                    _settingsWriteIncomplete = true;
                    AppendLog($"关窗等待分组写入未完成：{ex.GetType().Name}: {ex.Message}", LogKind.Detail);
                }
            }

            // 最后一道兜底：正常情况下取消已杀干净，这里只补漏网的进程树（07 §3.3）
            reportStep?.Invoke(Strings.Main_Closing_Step_KillingProcesses);
            var killed = ProcessRunner.KillAll();
            AppendLog(killed > 0
                ? $"已取消所有队列与子进程：已结束 {killed} 个残留进程"
                : "已取消所有队列与子进程", LogKind.Detail);
        }
        catch (Exception ex)
        {
            AppendLog("未能关闭队列：" + ex.Message, LogKind.Detail);
        }
        finally
        {
            AppendLog("程序退出", LogKind.Detail);
            FlushLogBatchNow();   // 复审 P2-G：关窗必须把最后一批日志刷上屏（否则"程序退出"停在 pending）
            if (_queue.ShutdownIncomplete || _scanShutdownIncomplete || _ipcShutdownIncomplete || _settingsWriteIncomplete)
            {
                // 泵/扫描/IPC/配置落库还没退出：此时释放库会让它拿到已释放对象，进程马上退出即可（审核 P1-4 / P1-7 / P3-增-3）。
            }
            else
            {
                _fileLog?.Dispose();
                _db?.Dispose();
                Services.Imaging.IconBlobStore.CloseDirectory(AppPaths.DataDirectory);
            }
            IsShutdownCompletedForTest = true;
        }
    }

    /// <summary>测试用：关闭链路（含队列停止与数据库释放）是否已执行完成。</summary>
    internal bool IsShutdownCompletedForTest { get; private set; }

    /// <summary>测试用：关闭期间是否出现任何未能按时收尾的子系统标记。</summary>
    internal bool HasShutdownIncompleteForTest =>
        _queue.ShutdownIncomplete || _scanShutdownIncomplete || _ipcShutdownIncomplete || _settingsWriteIncomplete;

    /// <summary>测试用：暴露队列服务实例以便校验并发终态。</summary>
    internal QueueService QueueServiceForTest => _queue;

    /// <summary>全局未处理异常入口（可能来自任意线程）。</summary>
    private void OnUnhandledError(string message) =>
        ReportError(
            Strings.Format(nameof(Strings.Main_Status_UnhandledErrorFormat), message),
            logMessage: "未处理异常 " + message);

    /// <summary>退订 App 级静态事件（关窗必调；单测里也要调，否则静态事件会留住 VM）。</summary>
    internal void DetachAppEvents()
    {
        App.UnhandledErrorReported -= OnUnhandledError;
        Views.AppTheme.ThemeChanged -= OnAppThemeChanged;
    }

    internal Func<(int Start, int End)>? VisibleLibraryWindowProvider { get; set; }

    internal void OnAppThemeChanged()
    {
        if (_shuttingDown) return;
        LibraryRow.AdvanceThemeGeneration();

        var count = _libraryRows.Count;
        if (count == 0) return;

        if (count <= 256)
        {
            for (var i = 0; i < count; i++)
                _libraryRows[i].RefreshThemeAppearance();
            return;
        }

        var (start, end) = VisibleLibraryWindowProvider?.Invoke() ?? (0, Math.Min(count - 1, 64));
        var from = Math.Max(0, start - 8);
        var to = Math.Min(count - 1, end + 8);
        for (var i = from; i <= to; i++)
            _libraryRows[i].RefreshThemeAppearance();
    }

    /// <summary>异常统一出口：状态红字 + 历史 + 日志（带 6 秒红字粘滞保护，防止常规结果立刻覆盖）。</summary>
    private void ReportError(Exception ex) =>
        ReportError(ex.GetType().Name + ": " + ex.Message);

    private void ReportError(string message, string? logMessage = null)
    {
        var logText = logMessage ?? ("出现问题：" + message);
        // 关窗期第一判据（用户 2026-10-31 提前点出）：关窗时 UI 正在拆、库与文件日志可能已 Dispose，
        // 这时候投递 UI 状态没有意义，落文件日志也只会写进已关闭的 FileLog（内部吞异常 → 记录丢失）。
        // 关窗期只留 crash.log，不碰状态栏与日志集合。
        if (_shuttingDown)
        {
            CrashReporter.Write("MainViewModel.ReportError（关窗期）", new Exception(logText));
            return;
        }

        // 全局异常可能从 AppDomain / 线程池线程进来：ObservableCollection 跨线程必抛，
        // 原来被 try{}catch { /* best-effort: status/log dispatch or cancel teardown */ } 吞掉 → 日志只剩 crash.log。这里统一切回 UI 线程（审核 P1-2）。
        if (!RunOnUi(() =>
            {
                _errorStickyUntilUtc = DateTime.UtcNow + ErrorStickyDuration;
                RecordStatusHistory(message, isError: true);
                StatusMessage = message;
                StatusIsError = true;
                try { AppendLog(logText, LogKind.Error); } catch { /* best-effort: status/log dispatch or cancel teardown */ }
            }))
        {
            // Dispatcher 已异常关闭（没走到上面的 _shuttingDown 分支）：至少把原因留在文件日志里
            try { _fileLog?.Write(logText); } catch { /* best-effort: status/log dispatch or cancel teardown */ }
        }
    }

    internal static Func<Action, bool>? RunOnUiOverrideForTest { get; set; }

    /// <summary>
    /// 在 UI 线程上执行 <paramref name="action"/>（已在 UI 线程则直接执行，后台线程则投递）。
    /// 返回 false = Dispatcher 已关闭，动作没执行。
    /// </summary>
    private static bool RunOnUi(Action action)
    {
        if (RunOnUiOverrideForTest is { } testDispatch)
            return testDispatch(action);

        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null || dispatcher.CheckAccess())
        {
            action();
            return true;
        }

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
            return false;

        try
        {
            var op = dispatcher.BeginInvoke(action);
            return op.Status != System.Windows.Threading.DispatcherOperationStatus.Aborted;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>状态栏提示；仅 <paramref name="recordHistory"/>=true 时写入「重要提示历史」，常规入队/跳过扫盘噪音只刷底栏。</summary>
    private void ReportStatus(string message, bool recordHistory = false)
    {
        if (_shuttingDown) return;
        RunOnUi(() =>
        {
            if (recordHistory)
                RecordStatusHistory(message, isError: false);
            if (StatusIsError && DateTime.UtcNow < _errorStickyUntilUtc) return;
            _errorStickyUntilUtc = default;
            StatusMessage = message;
            StatusIsError = false;
        });
    }

    private void RecordStatusHistory(string message, bool isError)
    {
        StatusHistory.Add(new StatusNotice(DateTime.Now, message, isError));
        while (StatusHistory.Count > MaxStatusHistory)
            StatusHistory.RemoveAt(0);
        OnPropertyChanged(nameof(StatusHistoryButtonText));
        OnPropertyChanged(nameof(StatusHoverSummary));
    }

    /// <summary>b3b：一批日志上屏后触发一次（code-behind 用它滚一次到底，**不再在 CollectionChanged 里滚**）。</summary>
    public event Action? LogLinesFlushed;

    /// <summary>日志入口（b3a/b3b）：**所有**行都进全量缓冲与文件日志（简洁模式"不显示但记录"）；界面按类别过滤并 50 ms 批量上屏。</summary>
    private void AppendLog(LogLine line)
    {
        if (_shuttingDown) return;   // 审查 P2-2：关窗后文件日志/UI 集合可能已释放，迟到的后台日志直接丢弃

        _allLines.Add(line);
        _fileLog?.Write(line.FormatForFile());   // b3b：界面/文件格式单一来源（复审 P3-I）

        if (!LogFilter.ShouldShow(line, _logMode)) return;

        if (_uiTimer is null)
        {
            AppendLogLine(line);        // 单测/未注入：保持同步可见
            LogLinesFlushed?.Invoke();
            return;
        }

        _pendingLogLines.Add(line);
        if (_pendingLogLines.Count > MaxLogLines)
            _pendingLogLines.RemoveRange(0, _pendingLogLines.Count - MaxLogLines);
        _logFlushTimer ??= _uiTimer.ScheduleOnce(LogBatchInterval, FlushLogBatch);
    }

    /// <summary>b3b：把攒着的行一次上屏，并通知视图滚一次。</summary>
    private void FlushLogBatch()
    {
        _logFlushTimer = null;
        if (_pendingLogLines.Count == 0) return;
        _logLines.AppendBatch(_pendingLogLines, MaxLogLines);
        _pendingLogLines.Clear();
        LogLinesFlushed?.Invoke();
    }

    /// <summary>重要非错误状态栏提示。</summary>
    internal void ShowStatus(string message, bool recordHistory = false) => ReportStatus(message, recordHistory);

    /// <summary>UI 层动作失败时的状态红字 + 历史 + 日志入口。</summary>
    internal void ShowError(string message) => ReportError(message);

    /// <summary>
    /// 清空日志面板（B4 收尾，2026-11-04 用户定：**只清界面**，不动 `logs\app.log` 文件日志）。
    /// 同时丢掉尚在 50 ms 批量里的待上屏行，避免"清了又冒出来"。
    /// </summary>
    public void ClearLog()
    {
        _logFlushTimer?.Dispose();
        _logFlushTimer = null;
        _pendingLogLines.Clear();
        _allLines.Clear();
        LogLines.Clear();
        LogLinesFlushed?.Invoke();
    }

    /// <summary>日志导出的数据源：**全量内存缓冲**（不受简洁模式过滤影响）。</summary>
    internal IReadOnlyList<LogLine> AllLogLines => _allLines;

    /// <summary>
    /// 导出全量日志到 txt（2026-11-01 用户要求）：UTF-8 带 BOM，写盘在后台线程。
    /// 成功/失败都记一条日志（失败用 Error 类别，简洁模式也能看到）。
    /// </summary>
    internal async Task ExportLogAsync(string path)
    {
        var lines = _allLines.ToArray();
        var text = LogExport.Build(lines, DateTime.Now);
        try
        {
            await Task.Run(() => File.WriteAllText(path, text, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: true)))
                .ConfigureAwait(true);
            AppendLog($"已导出日志：{path}（{lines.Length} 行）", LogKind.End);
        }
        catch (Exception ex)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_ExportLogFailedFormat), ex.GetType().Name + ": " + ex.Message),
                logMessage: "未能导出日志：" + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>测试用：直接往日志通道塞一行（AppendLog 是私有的）。</summary>
    internal void AppendLogForTest(string text, LogKind kind = LogKind.Detail) => AppendLog(new LogLine(text, kind));

    /// <summary>测试用：网格视图（搜索防抖阈值判断依赖它的行数）。</summary>
    internal LibraryView LibraryViewForTest => _libraryView;

    /// <summary>测试用：直接开库读配置，不触发设备扫描与 IPC。</summary>
    internal Task OpenDatabaseForTestAsync() => OpenDatabaseAsync();

    /// <summary>测试用：直连批处理上屏路径，验证节流与尾随刷新。</summary>
    internal void ApplyBatchRowsForTest(IReadOnlyList<PackageRow> rows) => ApplyBatchRows(rows);

    /// <summary>测试用：注入在跑扫描任务，验证删根同步等待。</summary>
    internal void SetActiveScanTaskForTest(Task task) => _activeScanTask = task;

    /// <summary>测试用：当前打开的数据库实例。</summary>
    internal AppDatabase? DatabaseForTest => _db;

    /// <summary>测试用：当前扫描根列表。</summary>
    internal IReadOnlyList<ScanRootRow> ScanRootsForTest => _scanRoots;

    /// <summary>测试/关窗用：立刻刷掉待上屏的日志（不等 50 ms）。</summary>
    internal void FlushLogBatchNow()
    {
        _logFlushTimer?.Dispose();
        _logFlushTimer = null;
        FlushLogBatch();
    }

    /// <summary>
    /// 简写：不写 kind 就是过程行（Detail）。**分界行必须显式传 Start / End / Error**（b3a 复审 P0-1 口径）。
    /// 设备相关的行请把 <paramref name="device"/> 传进来（复审 P2-F：别一律当全局行，也**不要**再手拼 `[设备名]` 前缀）。
    /// </summary>
    private void AppendLog(string text, LogKind kind = LogKind.Detail, DeviceInfo? device = null)
        => AppendLog(new LogLine(text, kind,
            udid: device?.Udid, deviceName: device?.Name, productType: device?.Product));

    private void AppendLogLine(LogLine line) => _logLines.AppendSingle(line, MaxLogLines);

    /// <summary>切模式：改内存状态 → 重建界面日志 → 记进 Settings（失败只记日志，不影响切换）。</summary>
    private async Task ToggleLogModeAsync()
    {
        _logMode = _logMode == LogMode.Simple ? LogMode.Detail : LogMode.Simple;
        RebuildLogLines();
        OnPropertyChanged(nameof(LogModeButtonText));

        if (_db is null) return;

        var value = LogFilter.ToSettingValue(_logMode);
        try
        {
            await Task.Run(() => SettingsStore.SetString(_db, SettingsStore.LogPanelMode, value));
            var modeName = _logMode == LogMode.Simple ? "简洁" : "详细";
            AppendLog($"日志面板切换：{modeName}（{SettingsStore.LogPanelMode}={value}）", LogKind.Detail);
        }
        catch (Exception ex)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_SaveLogModeFailedFormat), ex.Message),
                logMessage: "未能保存日志模式：" + ex.Message);
        }
    }

    /// <summary>按当前模式从全量缓冲重建界面日志（从简洁切回详细时，之前隐藏的行立刻出现）。</summary>
    private void RebuildLogLines()
    {
        _logFlushTimer?.Dispose();
        _logFlushTimer = null;
        _pendingLogLines.Clear();

        _logLines.ReplaceFiltered(_allLines, _logMode, MaxLogLines);

        LogLinesFlushed?.Invoke();
    }

    /// <summary>当前屏幕缩放（图标按它算目标像素；拿不到时按 1.0）。</summary>
    private static double DpiScale()
    {
        try
        {
            var source = System.Windows.PresentationSource.FromVisual(System.Windows.Application.Current?.MainWindow);
            if (source?.CompositionTarget is { } target) return target.TransformToDevice.M11;
        }
        catch
        {
            // 无窗口 / 单元测试环境：退回 1.0
        }

        return 1.0;
    }

    /// <summary>读非负整数设置（搜索防抖允许 0；坏值回 fallback）。</summary>
    private static int ParseNonNegativeInt(string? raw, int fallback)
        => int.TryParse(raw?.Trim().Trim('"'), out var value) && value >= 0 ? value : fallback;

    private static int ParsePositiveInt(string? raw, int fallback)
        => int.TryParse(raw?.Trim().Trim('"'), out var value) && value > 0 ? value : fallback;

    // ── 数据库与扫描（B7 / M2） ───────────────────────────────────────────────

    private async Task OpenDatabaseAsync()
    {
        List<string> diagLines = new();
        try
        {
            var databasePath = Path.Combine(AppPaths.DataDirectory, "library.db");
            var prewarmTask = Interlocked.Exchange(ref _dbPrewarmTask, null);
            var usedPrewarm = prewarmTask is not null;
            var prewarmAlreadyDone = prewarmTask?.IsCompleted == true;
            var measureWait = Services.PerfProbeLog.IsEnabled;
            var tWait0 = measureWait ? Stopwatch.GetTimestamp() : 0L;
            var init = await (prewarmTask ?? StartupDatabasePrewarm.StartAsync(databasePath, AppPaths.LogsDirectory, prewarmed: false))
                .ConfigureAwait(true);
            if (measureWait)
            {
                Services.PerfProbeLog.WritePhase(
                    "B1-DbPrewarmWait",
                    $"usedPrewarm={(usedPrewarm ? 1 : 0)} alreadyDone={(prewarmAlreadyDone ? 1 : 0)} " +
                    $"wait_us={Services.PerfProbeLog.ElapsedUs(tWait0, Stopwatch.GetTimestamp())}");
            }

            diagLines = init.DiagLines;
            _prewarmedLayout = init.Layout;
            _prewarmedColumns = init.Columns;
            _quickCheckDeferred = init.QuickCheckDeferred;

            var db = init.Db;
            var logToFile = init.LogToFile;
            var modeRaw = init.ModeRaw;
            _uiLanguage = UiLanguage.NormalizeSetting(init.LangRaw);
            _themeConfig = new IdeviceGui.Views.ThemeConfig(
                IdeviceGui.Views.ThemeConfig.NormalizeStyle(init.ThemeStyleRaw),
                IdeviceGui.Views.ThemeConfig.NormalizeColorMode(init.ThemeColorRaw),
                init.ThemeMica,
                init.ThemeSpring).Normalize();
            // P3-26：若启动偏好缓存（startup-prefs.ini）与数据库真实主题不一致，立即重放并回写缓存，防止整场主题错配。
            if (!_themeConfig.Equals(IdeviceGui.Views.AppTheme.ActiveConfig) &&
                System.Windows.Application.Current is { } currentApp)
            {
                IdeviceGui.Views.AppTheme.ApplyLive(currentApp, _themeConfig);
                UiLanguage.TryWriteStartupCache(databasePath, _uiLanguage, _themeConfig);
            }

            // 搜索范围 / 匹配方式（2026-11-01 用户定：全部列 + 包含/前缀/精确）
            var scope = SearchScope.Parse(init.ScopeRaw);
            foreach (var field in Enum.GetValues<SearchField>())
                _searchScope.Set(field, scope.Includes(field));

            _searchMatchMode = LibraryPrefs.ParseSearchMode(init.SearchModeRaw);

            _libraryView.Scope = _searchScope;
            _libraryView.MatchMode = _searchMatchMode;
            _searchScope.PropertyChanged += OnSearchScopeChanged;
            OnPropertyChanged(nameof(SearchScope));
            OnPropertyChanged(nameof(SearchMatchMode));
            OnPropertyChanged(nameof(SearchMatchModeText));

            // 资料库排序偏好（2026-11-01）：坏值回默认 AppSize 降序
            _libraryView.Sort = LibraryPrefs.ParseSort(init.SortRaw, _libraryView.Sort);
            _defaultSort = new LibrarySort(_libraryView.Sort.Field, _libraryView.Sort.Descending);
            _defaultScope = SettingsDraft.CloneScope(_searchScope);
            OnPropertyChanged(nameof(LibrarySort));

            // 搜索防抖（2026-11-04 可配置）：行数阈值 / 延迟 ms；0 也合法
            _searchDebounceRowThreshold = LibraryPrefs.ClampSearchDebounceRows(
                ParseNonNegativeInt(init.DebounceRowsRaw, LibraryPrefs.DefaultSearchDebounceRows));
            _searchDebounce = TimeSpan.FromMilliseconds(LibraryPrefs.ClampSearchDebounceMs(
                ParseNonNegativeInt(init.DebounceMsRaw, LibraryPrefs.DefaultSearchDebounceMs)));
            _deviceFamilyRetinaText = init.DeviceFamilyRetinaText;
            LibraryRow.UseRetinaText = _deviceFamilyRetinaText;

            // 资料库行高（2026-11-01）：坏值回默认 32，范围 16–48 在属性 setter 里夹紧
            if (double.TryParse(init.RowHeightRaw, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var savedRowHeight))
            {
                LibraryRowHeight = savedRowHeight;
            }
            _logMode = LogFilter.ParseMode(modeRaw);
            OnPropertyChanged(nameof(LogModeButtonText));
            _logToFile = logToFile;

            // 资料库行为（2026-11-02 起持久化；2026-11-28 升级同 ID 三态：折叠 / 相邻 / 关）
            _libraryView.BundleMode = ParseBundleMode(init.BundleModeRaw);
            _libraryView.ShowMissingFiles = _showMissingFiles = init.ShowMissingFiles;
            var compatMode = ParseCompatMode(init.CompatRaw);
            if (string.IsNullOrWhiteSpace(init.CompatRaw) && init.LegacyCompat)
                compatMode = CompatFilterMode.Installable;
            _compatFilterMode = compatMode;
            _libraryView.CompatFilter = compatMode;

            _advancedFilter = AdvancedFilterCodec.Parse(init.AdvancedRaw);
            _libraryView.AdvancedFilter = _advancedFilter;
            OnPropertyChanged(nameof(AdvancedFilterEnabled));
            OnPropertyChanged(nameof(LibraryBundleDisplayMode));
            OnPropertyChanged(nameof(LibraryMergeSameBundle));
            OnPropertyChanged(nameof(CanCollapseLibraryGroups));
            OnPropertyChanged(nameof(ShowMissingFiles));
            OnPropertyChanged(nameof(MissingFilterMenuText));
            OnPropertyChanged(nameof(CompatFilterMode));

            // 设备（2026-11-02）：轮询间隔 1–10 s，断连自动继续默认关
            _devicePollSeconds = Math.Clamp(ParsePositiveInt(init.PollSecondsRaw, 2), 1, 10);
            _autoResume = init.AutoResume;
            _autoRetryAttempts = Math.Clamp(ParsePositiveInt(init.AutoRetryRaw, 2), 2, 5);
            _reconnectStableSeconds = Math.Clamp(ParsePositiveInt(init.ReconnectStableRaw, 3), 1, 10);
            _queue.AutoRetryAttempts = _autoRetryAttempts;

            // 图标 / 扫描参数（2026-11-02：设置窗口可改，改完重建扫描器；2026-12-13 新增 A12 内存图标缓冲上限）
            _iconCacheMaxMb = Math.Clamp(ParsePositiveInt(init.IconCacheMaxMbRaw, IconCacheOptions.DefaultCacheMaxMb), 64, 20480);
            _iconMemoryCacheMaxMb = IconMemoryCache.ClampMaxMb(ParsePositiveInt(init.IconMemoryCacheMaxMbRaw, IconCacheOptions.DefaultMemoryCacheMaxMb));
            IconMemoryCache.Shared.SetMaxMegabytes(_iconMemoryCacheMaxMb);
            _iconMatchDisplayScale = init.IconMatchDisplayScale;
            _iconDownscaleCache = init.IconDownscaleCache;
            _iconLoadWhileDragging = init.IconLoadWhileDragging;
            _scanBatchSize = ScanOptions.ResolveBatchSize(init.ScanBatchSizeRaw);
            _scanParseConcurrency = ScanOptions.ResolveParseConcurrency(init.ScanParseConcurrencyRaw);
            _skipStartupScan = init.SkipStartupScan;
            _startupSkippedRoots = init.StartupSkippedRoots;
            _changesSkippedRoots = init.ChangesSkippedRoots;
            _hiddenLibraryRoots = init.HiddenLibraryRoots;
            _allowOutsideProgramDirWrite = init.AllowOutsideWrite;
            _fileLog = init.FileLog;
            if (_fileLog.OpenError is { } fileLogError)
            {
                ReportError(
                    Strings.Format(nameof(Strings.Main_Status_OpenFileLogFailedFormat), fileLogError),
                    logMessage: "未能打开文件日志，已关闭（不影响使用）：" + fileLogError);
            }

            // b3a：模式来源写进日志，便于确认"记忆"是否生效（设置键 Log.PanelMode，默认简洁）
            AppendLog($"日志面板：{(_logMode == LogMode.Simple ? "简洁" : "详细")}（设置键 {SettingsStore.LogPanelMode}={modeRaw ?? "(空)"}）", LogKind.Detail);
            RebuildLogLines();

            _db = db;

            // M4-b4：设备信息行字段配置（坏值回默认）。
            DeviceInfo.Fields = DeviceInfoFields.Parse(init.InfoFieldsRaw);
            _queueColumnSettings = QueueColumns.Parse(init.QueueColumnsRaw);
            ApplyQueueColumnsToDevices();
            AppendLog($"设备信息字段：{string.Join(" · ", DeviceInfoFields.OrderedVisible(DeviceInfo.Fields)
                .Select(DeviceInfoFields.ToId))}（设置键 {DeviceInfoFields.SettingsKey}={(init.InfoFieldsRaw is null ? "(未设置)" : "已设置")}）", LogKind.Detail);

            // M3：图标缓存参数从设置读；显示尺寸等 M4 定 UI 后调一次 RegisterDisplaySize 即可
            // （2026-11-02 起：这些值都在字段里，设置窗口应用时用 CreateScanner 重建，参数读法只有一处）
            CreateScanner(db);

            AppendLog($"数据库就绪：{databasePath}（user_version={db.UserVersion}，journal_mode={db.JournalMode}，" +
                      $"busy_timeout={db.BusyTimeout} ms，文件日志={(logToFile ? "开" : "关")}）", LogKind.Detail);
            if (App.UsedSessionSingleInstanceFallback)
                AppendLog(Strings.App_SingleInstance_SessionFallbackLog, LogKind.Error);
            if (App.SingleInstanceUnknown)
                AppendLog(Strings.App_SingleInstance_UnknownContinue, LogKind.Error);
            if (AppPaths.ActiveDataDirectoryOverride is { } dataOverride)
                AppendLog($"数据目录已被测试参数覆盖：{dataOverride}", LogKind.Detail);
            if (!string.IsNullOrWhiteSpace(db.RecoveredFromCorruptionBackupPath))
            {
                var backupName = Path.GetFileName(db.RecoveredFromCorruptionBackupPath);
                AppendLog($"检测到数据库损坏，已自动备份为 {db.RecoveredFromCorruptionBackupPath} 并重建新库", LogKind.Detail);
                ReportStatus(Strings.Format(nameof(Strings.Main_Status_DbRecoveredFormat), backupName), recordHistory: true);
            }
            var iconReq = _iconRequest ?? default;
            AppendLog($"图标：显示 {IconDisplayPx} px × 缩放 {iconReq.DpiScale:F2}（目标 {iconReq.TargetPx} px），" +
                      $"档位 [{string.Join(",", _iconOptions!.Buckets)}]，缓存上限 {_iconOptions.CacheMaxMb} MB，" +
                      $"按缩放匹配={(_iconMatchDisplayScale ? "开" : "关")}、缩到档位={(_iconDownscaleCache ? "开" : "关")}", LogKind.Detail);
            var parseConcurrencyDesc = _scanParseConcurrency <= 0 ? "自动按介质" : $"{_scanParseConcurrency} 路";
            AppendLog($"扫描分批：每 {_scanBatchSize} 行落库（设置键 {ScanOptions.BatchSizeKey}）、解析并发 {parseConcurrencyDesc}（设置键 {ScanOptions.ParseConcurrencyKey}）；" +
                      $"启动跳过增量扫描={(_skipStartupScan ? "开" : "关")}（设置键 {SettingsDraft.SkipStartupScanKey}）；" +
                      $"设备轮询 {_devicePollSeconds} s；联机自动继续={(_autoResume ? "开" : "关")}、稳定窗口 {_reconnectStableSeconds} s；失败自动重试 {_autoRetryAttempts} 次（设置键 Device.PollSeconds / Device.AutoResumeAfterReconnect / Device.ReconnectStableSeconds / Queue.AutoRetryAttempts）", LogKind.Detail);
        }
        catch (Exception ex)
        {
            _dbError = "数据库不可用（" + ex.GetType().Name + "）：" + ex.Message;
            // 数据目录可能不可写，但 logs 目录是启动自检保证过的：至少把原因与诊断信息留在文件里
            _fileLog ??= new FileLog(AppPaths.LogsDirectory, enabled: true);
            foreach (var diag in diagLines)
                _fileLog.Write("[DB-Diag] " + diag);
            _fileLog.Write(_dbError);
            // 用户 2026-10-31 / M8-1：开库失败必须明确报错并暴露，绝不静默为空
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_DbUnavailableFormat), _dbError, AppPaths.DataDirectory),
                logMessage: _dbError + " —— 资料库扫描与持久化不可用（数据目录：" + AppPaths.DataDirectory + "）");
        }
    }

    /// <summary>
    /// 删除资料库中所有「文件不存在」的记录（2026-11-07 用户定：右键菜单、不弹确认、不动磁盘文件；
    /// 2026-11-25 修复：删除前对可访问扫描根下尚标为存在的记录复核一次磁盘是否存在，删后立即刷新列表并重预热索引，无需再手动增量扫描）。
    /// </summary>
    public async Task<int> DeleteMissingRecordsAsync()
    {
        if (_db is null)
        {
            ReportError(Strings.Main_Status_DeleteMissingDbNotReady, logMessage: "未能删除不存在文件的记录：数据库未就绪");
            return 0;
        }

        var db = _db;
        try
        {
            CancelIndexPrefetch();
            var transientPaths = _libraryView.GetTransientFilePaths();
            var (newlyMarked, deleted, missingTransientPaths) = await Task.Run(() =>
            {
                var roots = ScanRootStore.List(db);
                var reachableByRootId = new Dictionary<long, bool>(roots.Count);
                foreach (var root in roots)
                    reachableByRootId[root.Id] = Directory.Exists(root.Path);

                var current = PackageStore.LoadReachabilityForMissingCheck(db);
                var missingIds = new List<long>();
                foreach (var row in current)
                {
                    if (string.IsNullOrWhiteSpace(row.FilePath)) continue;
                    var rootReachable = row.ScanRootId > 0 && reachableByRootId.TryGetValue(row.ScanRootId, out var ok)
                        ? ok
                        : Directory.Exists(Path.GetDirectoryName(row.FilePath));
                    if (!rootReachable) continue;
                    if (!File.Exists(row.FilePath)) missingIds.Add(row.Id);
                }

                var missingTransients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var tPath in transientPaths)
                {
                    if (!File.Exists(tPath)) missingTransients.Add(tPath);
                }

                var marked = missingIds.Count > 0 ? PackageStore.MarkMissingBatch(db, missingIds) : 0;
                var removed = PackageStore.DeleteMissing(db);
                return (marked, removed, missingTransients);
            });

            var transientRemoved = missingTransientPaths.Count > 0
                ? _libraryView.RemoveMissingTransients(p => !missingTransientPaths.Contains(p))
                : 0;
            var totalRemoved = deleted + transientRemoved;
            if (totalRemoved == 0)
            {
                ReportStatus(Strings.Main_Status_NoMissingRecords);
                AppendLog("删除不存在文件的记录：0 条", LogKind.Detail);
                return 0;
            }

            var rows = await Task.Run(() => PackageStore.LoadAllForLibrary(db));
            await SyncLibraryAsync(rows);
            StartIndexPrefetch();
            AppendLog($"删除不存在文件的记录：{totalRemoved} 条（补检缺失 {newlyMarked} 条）", LogKind.Detail);
            ReportStatus(Strings.Format(nameof(Strings.Main_Status_DeletedMissingFormat), totalRemoved), recordHistory: true);
            return totalRemoved;
        }
        catch (Exception ex)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_DeleteMissingFailedFormat), ex.GetType().Name + ": " + ex.Message),
                logMessage: "未能删除不存在文件的记录：" + ex.GetType().Name + ": " + ex.Message);
            return 0;
        }
    }

    /// <summary>
    /// 操作单行（打开目录/入队）时发现文件在磁盘已不存在：若父目录仍可达（非整盘拔出），
    /// 立即将该行标为缺失（ExistsFlag=0 置灰并后置），并异步落库，无需等下轮扫描。
    /// </summary>
    internal void MarkRowMissingIfReachable(LibraryRow? row)
    {
        if (row is null || row.IsGroup || !row.ExistsFlag || string.IsNullOrWhiteSpace(row.FilePath)) return;
        var path = row.FilePath;
        var rowId = row.Id;
        var db = _db;
        _ = SafeFireAndForget.Run(async () =>
        {
            var confirmedMissing = await Task.Run(() =>
            {
                var dir = Path.GetDirectoryName(path);
                return !string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir) && !File.Exists(path);
            }).ConfigureAwait(true);

            if (!confirmedMissing || _shuttingDown) return;
            row.ExistsFlag = false;
            if (db is not null && rowId > 0)
                await Task.Run(() => PackageStore.MarkMissingBatch(db, new[] { rowId })).ConfigureAwait(true);
            RefreshLibraryRows(force: true);
        }, "实时标记缺失文件");
    }

    /// <summary>启动跳过增量扫描：直接从本地数据库加载已有记录，不自动扫盘。</summary>
    private async Task LoadLibraryFromDatabaseOnlyAsync()
    {
        if (_db is null) return;
        var db = _db;
        try
        {
            var loadedCount = await PreloadLibraryRowsTwoStageAsync(db, syncWhenEmpty: true).ConfigureAwait(true);
            if (_shuttingDown) return;

            ReportStatus(Strings.Format(nameof(Strings.Main_Status_LoadedLocalLibraryFormat), loadedCount));
            AppendLog($"已跳过启动增量扫描，直接加载本地资料库（{loadedCount} 条）", LogKind.Detail);
            if (loadedCount > 0) StartIndexPrefetch();
        }
        catch (OperationCanceledException)
        {
            AppendLog("加载本地资料库已取消（程序关闭）", LogKind.End);
        }
        catch (Exception ex)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_LoadLibraryFailedFormat), ex.GetType().Name + ": " + ex.Message),
                logMessage: "未能加载本地资料库：" + ex.GetType().Name + ": " + ex.Message);
        }
    }

    /// <summary>
    /// 启动首屏预加载（P2-8 + A1 轻量版）：先从本地数据库载入既有快照上屏并允许交互，
    /// 随后再以后台静默模式执行增量扫描。返回是否加载到非空快照。
    /// </summary>
    private async Task<bool> PreloadLibrarySnapshotFromDatabaseAsync()
    {
        if (_db is null || _shuttingDown) return false;
        var db = _db;
        try
        {
            var loadedCount = await PreloadLibraryRowsTwoStageAsync(db, syncWhenEmpty: false).ConfigureAwait(true);
            if (_shuttingDown || loadedCount == 0) return false;
            AppendLog($"启动首屏预加载完成：{loadedCount} 条（后台增量扫描随后执行）", LogKind.Detail);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            AppendLog($"启动首屏预加载跳过：{ex.GetType().Name}: {ex.Message}", LogKind.Detail);
            return false;
        }
    }

    /// <summary>
    /// 两阶段首屏装载（A1 轻量版）：
    /// 总记录数 &gt; <see cref="TwoStagePreloadThreshold"/>（500）时，先直取前 <see cref="TwoStageInitialLimit"/>（200）条秒上屏并预热模板，
    /// 紧接着后台读全量并在无遮罩下无缝替换；≤ 500 条时单阶段直接全量上屏。
    /// </summary>
    private async Task<int> PreloadLibraryRowsTwoStageAsync(AppDatabase db, bool syncWhenEmpty)
    {
        var measure = Services.PerfProbeLog.IsEnabled;
        var tTotal0 = measure ? Stopwatch.GetTimestamp() : 0L;

        var tStage1Db0 = measure ? Stopwatch.GetTimestamp() : 0L;
        var stage1 = await Task.Run(() =>
        {
            var list = ScanRootStore.List(db).Where(r => r.Enabled).ToList();
            var numbers = list.Count > 0
                ? ScanRootNumbers.Ensure(db, list)
                : new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var totalCount = PackageStore.CountAll(db);
            if (totalCount == 0)
                return (list, numbers, totalCount, twoStage: false, rows: new List<PackageRow>());

            var useTwoStage = totalCount > TwoStagePreloadThreshold;
            var rows = useTwoStage
                ? PackageStore.LoadTopForLibrary(db, TwoStageInitialLimit)
                : PackageStore.LoadAllForLibrary(db);
            return (list, numbers, totalCount, twoStage: useTwoStage, rows);
        }, _lifetimeCts.Token).ConfigureAwait(true);
        var stage1DbUs = measure ? Services.PerfProbeLog.ElapsedUs(tStage1Db0, Stopwatch.GetTimestamp()) : 0L;

        if (_shuttingDown) return 0;
        _scanRoots.Clear();
        _scanRoots.AddRange(stage1.list);
        _rootNumbers = stage1.numbers;
        RebuildRootDisplay();

        if (stage1.totalCount == 0)
        {
            if (syncWhenEmpty)
                await SyncLibraryAsync(stage1.rows).ConfigureAwait(true);
            return 0;
        }

        if (!stage1.twoStage)
        {
            var tSync0 = measure ? Stopwatch.GetTimestamp() : 0L;
            await SyncLibraryAsync(stage1.rows).ConfigureAwait(true);
            if (measure)
            {
                var now = Stopwatch.GetTimestamp();
                var syncUs = Services.PerfProbeLog.ElapsedUs(tSync0, now);
                var totalUs = Services.PerfProbeLog.ElapsedUs(tTotal0, now);
                Services.PerfProbeLog.WritePhase(
                    "B2-Preload",
                    $"rows={stage1.rows.Count} twoStage=0 dbLoad_us={stage1DbUs} syncAndBind_us={syncUs} total_us={totalUs}");
            }
            return stage1.rows.Count;
        }

        // 阶段 1：前 200 行立即上屏（后台构建避免首帧后 100 ms UI 阻塞），用户立刻看到真实列表且 LibraryGrid 模板完成预热
        var tStage1Sync0 = measure ? Stopwatch.GetTimestamp() : 0L;
        await SyncLibraryCoreAsync(stage1.rows, showOperatingOverlay: false, allowReplacePreview: false, preferBackgroundBuild: true).ConfigureAwait(true);
        long stage1TotalUs = 0L;
        if (measure)
        {
            var now1 = Stopwatch.GetTimestamp();
            var stage1SyncUs = Services.PerfProbeLog.ElapsedUs(tStage1Sync0, now1);
            stage1TotalUs = Services.PerfProbeLog.ElapsedUs(tTotal0, now1);
            Services.PerfProbeLog.WritePhase(
                "B2-PreloadStage1",
                $"rows={stage1.rows.Count} totalCount={stage1.totalCount} dbLoad_us={stage1DbUs} syncAndBind_us={stage1SyncUs} stage1_total_us={stage1TotalUs}");
        }

        if (_shuttingDown) return stage1.rows.Count;

        // 阶段 2：后台读取全量行并无遮罩无缝接管
        var tStage2Db0 = measure ? Stopwatch.GetTimestamp() : 0L;
        var allRows = await Task.Run(() => PackageStore.LoadAllForLibrary(db), _lifetimeCts.Token).ConfigureAwait(true);
        var stage2DbUs = measure ? Services.PerfProbeLog.ElapsedUs(tStage2Db0, Stopwatch.GetTimestamp()) : 0L;
        if (_shuttingDown) return allRows.Count;

        var tStage2Sync0 = measure ? Stopwatch.GetTimestamp() : 0L;
        await SyncLibraryCoreAsync(allRows, showOperatingOverlay: false, allowReplacePreview: true).ConfigureAwait(true);
        if (measure)
        {
            var now2 = Stopwatch.GetTimestamp();
            var stage2SyncUs = Services.PerfProbeLog.ElapsedUs(tStage2Sync0, now2);
            var totalUs = Services.PerfProbeLog.ElapsedUs(tTotal0, now2);
            Services.PerfProbeLog.WritePhase(
                "B2-Preload",
                $"rows={allRows.Count} twoStage=1 stage1_us={stage1TotalUs} dbLoad_us={stage2DbUs} syncAndBind_us={stage2SyncUs} total_us={totalUs}");
        }

        return allRows.Count;
    }

    /// <summary>扫描 IPA 目录：库中已有内容先上屏，再增量对账 + 解析。</summary>
    private async Task ScanIpasAsync(bool isStartupScan = false, bool isBackgroundStartupScan = false)
    {
        CancelIndexPrefetch();   // 新一轮扫描：旧索引任务立即作废
        if (_db is null || _scanner is null)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_ScanSkippedDbNotReadyFormat), _dbError ?? Strings.Main_Status_DbNotReadyFallback),
                logMessage: "跳过扫描：" + (_dbError ?? "数据库未就绪"));
            return;
        }

        // 每轮清零：否则手动刷新多轮后"解析分批上屏 N 批"是进程累计值（审核 P2-1）。
        Interlocked.Exchange(ref _parsedBatchCount, 0);
        Interlocked.Exchange(ref _parsedBatchRows, 0);
        _lastScanAdded = 0;
        _lastScanSummary = "";

        using var stopAndSaveCts = new CancellationTokenSource();
        try
        {
            _scanStopAndSaveCts = stopAndSaveCts;
            _isStoppingAndSavingScan = false;
            _isBackgroundStartupScan = isBackgroundStartupScan && !_forceReparseForNextScan;
            IsScanningLibrary = true;
            OnPropertyChanged(nameof(IsLibraryGridInteractive));
            OnPropertyChanged(nameof(IsLibraryScanOverlayVisible));
            OnPropertyChanged(nameof(CanStopAndSaveScan));
            ScanProgressText = Strings.Main_Scan_InProgress;
            _libraryRefreshPending = false;

            // 先问"库能不能写"（2 s 内给结论）：否则下面的 ScanRoots 写入会等满 busy_timeout，
            // 用户要等十几秒才看到"数据库不可写"（审核 P2-3 补充实测）。放后台线程，不冻 UI。
            var probeError = await Task.Run(() => _scanner.ProbeDatabase());
            if (probeError is not null)
            {
                ReportError(
                    Strings.Format(nameof(Strings.Main_Status_ScanWriteProbeFailedFormat), probeError),
                    logMessage: "未能写入数据库，跳过本次扫描：" + probeError);
                return;
            }

            var roots = await EnsureScanRootsAsync();
            if (roots.Count == 0)
            {
                ReportError(Strings.Main_Status_NoScanRoots, logMessage: "没有可用的扫描根，请添加扫描根");
                return;
            }

            var forceReparse = _forceReparseForNextScan;
            _forceReparseForNextScan = false;

            if (forceReparse)
            {
                var (checkOk, checkDetail) = await Task.Run(() => _db.QuickCheck());
                if (!checkOk)
                {
                    ReportError(
                        Strings.Format(nameof(Strings.Main_Status_DbIntegrityFailedFormat), checkDetail),
                        logMessage: $"全量重扫：数据库完整性检查异常（{checkDetail}），请修复或重建 library.db");
                    return;
                }
            }

            var skippedSet = isStartupScan ? _startupSkippedRoots : _changesSkippedRoots;
            var targetRoots = forceReparse
                ? roots.ToList()
                : roots.Where(r => !ScanRootIncrementalPrefs.Contains(skippedSet, r.Path)).ToList();
            if (!forceReparse && targetRoots.Count < roots.Count)
            {
                var skipKind = isStartupScan ? "启动扫描" : "扫描改动";
                foreach (var skipped in roots.Where(r => ScanRootIncrementalPrefs.Contains(skippedSet, r.Path)))
                    AppendLog($"{skipKind}已跳过（设置排除）：{skipped.Path}", LogKind.Detail);
            }
            if (targetRoots.Count == 0)
            {
                if (!(_isBackgroundStartupScan && _libraryView.AllFilesCount > 0))
                {
                    var existingRows = await Task.Run(() => PackageStore.LoadAllForLibrary(_db));
                    _applyingScanResults = true;
                    try { await SyncLibraryAsync(existingRows); }
                    finally { _applyingScanResults = false; _libraryRefreshPending = false; }
                }
                ReportStatus(Strings.Main_Status_ScanSkippedAllIncrementalRoots, recordHistory: true);
                return;
            }

            var summaries = new List<string>();
            var addedTotal = 0;
            var saveFailed = 0;
            var saveAborted = 0;
            var rootErrors = new List<string>();
            var dataChanged = false;
            var stoppedAndSaved = false;
            var changedDeltaIds = new HashSet<long>();
            var deltaOverflow = false;
            ScanResult? last = null;
            var totalTargetRoots = targetRoots.Count;
            var rootOrdinal = 0;
            foreach (var root in targetRoots)
            {
                if (stopAndSaveCts.IsCancellationRequested)
                {
                    stoppedAndSaved = true;
                    break;
                }

                rootOrdinal++;
                var rootIndex = rootOrdinal;
                var rootLabel = LabelFor(root);
                if (string.Equals(rootLabel, "Root?", StringComparison.Ordinal))
                    rootLabel = ScanRootNumbers.Label(rootIndex);

                ScanProgressText = Strings.Format(
                    nameof(Strings.Main_Scan_ProgressEnumeratingFormat), rootLabel, rootIndex, totalTargetRoots);

                // 扫描被跳过（扫描根不可访问 / 库不可写）：记下来，**继续扫其它根**（审查 B5）
                var rootExists = await Task.Run(() => Directory.Exists(root.Path), _lifetimeCts.Token);
                if (!rootExists)
                {
                    ReportError(
                        Strings.Format(nameof(Strings.Main_Status_ScanRootInaccessibleFormat), root.Path),
                        logMessage: $"扫描根不可访问，跳过：{root.Path}");
                    rootErrors.Add($"{root.Path}（目录不存在）");
                    continue;
                }

                var capturedLabel = rootLabel;
                var capturedIndex = rootIndex;
                var rootProgress = new Progress<ScanProgress>(p =>
                {
                    if (_isStoppingAndSavingScan) return;
                    if (string.Equals(p.Phase, "枚举", StringComparison.Ordinal))
                    {
                        ScanProgressText = p.Total > 0
                            ? Strings.Format(nameof(Strings.Main_Scan_ProgressEnumeratingDoneFormat),
                                capturedLabel, capturedIndex, totalTargetRoots, p.Done)
                            : Strings.Format(nameof(Strings.Main_Scan_ProgressEnumeratingFormat),
                                capturedLabel, capturedIndex, totalTargetRoots);
                        if (p.Total > 0 && p.Done >= p.Total)
                            AppendLog($"扫描{p.Phase}阶段完成（{capturedLabel} {capturedIndex}/{totalTargetRoots}）：{p.Done} 项", LogKind.Detail);
                        return;
                    }

                    if (p.Total <= 0) return;
                    var phaseLabel = p.Phase switch
                    {
                        "枚举" => Strings.Main_Scan_PhaseEnumerate,
                        "解析" => Strings.Main_Scan_PhaseParse,
                        _ => p.Phase,
                    };
                    ScanProgressText = p.Done >= p.Total
                        ? Strings.Format(nameof(Strings.Main_Scan_ProgressRootPhaseDoneFormat),
                            capturedLabel, capturedIndex, totalTargetRoots, phaseLabel, p.Done)
                        : Strings.Format(nameof(Strings.Main_Scan_ProgressRootPhaseFormat),
                            capturedLabel, capturedIndex, totalTargetRoots, phaseLabel, p.Done, p.Total);
                    if (p.Done >= p.Total)
                        AppendLog($"扫描{p.Phase}阶段完成（{capturedLabel} {capturedIndex}/{totalTargetRoots}）：{p.Done} 项", LogKind.Detail);
                });

                var result = await Task.Run(
                    () => _scanner.ScanAsync(root.Id, root.Path, rootProgress, _lifetimeCts.Token, forceReparse, stopAndSaveCts.Token),
                    _lifetimeCts.Token);

                if (!string.IsNullOrWhiteSpace(result.Error))
                {
                    // 审查 B5：单个根失败不再 return（否则后面的根全不扫）；汇总后统一红字
                    ReportError(
                        Strings.Format(nameof(Strings.Main_Status_ScanRootErrorFormat), root.Path, result.Error),
                        logMessage: $"扫描根出现问题：{root.Path} —— {result.Error}");
                    rootErrors.Add($"{root.Path}：{result.Error}");
                    continue;
                }

                last = result;
                dataChanged |= result.HasLibraryChange;
                if (result.DeltaOverflow)
                {
                    deltaOverflow = true;
                    changedDeltaIds.Clear();
                }
                else if (!deltaOverflow && result.ChangedPackageIds.Count > 0)
                {
                    foreach (var cid in result.ChangedPackageIds)
                    {
                        if (changedDeltaIds.Count >= ScanResult.MaxTrackedDeltaIds && !changedDeltaIds.Contains(cid))
                        {
                            deltaOverflow = true;
                            changedDeltaIds.Clear();
                            break;
                        }
                        changedDeltaIds.Add(cid);
                    }
                }
                addedTotal += result.Added;
                summaries.Add(result.Summary);
                saveFailed += result.SaveFailed;
                saveAborted += result.SaveAborted;
                AppendLog($"扫描根：{root.Path}（ScanRootId={root.Id}）", LogKind.Detail);
                AppendLog(result.Summary, LogKind.End);

                if (result.StoppedAndSaved || stopAndSaveCts.IsCancellationRequested)
                {
                    stoppedAndSaved = true;
                    break;
                }
            }

            if (last is null && !stoppedAndSaved)
            {
                // 审查 B5：所有根都没扫成 → 必须有红字（旧实现静默 return，状态栏什么也不说）
                var detail = rootErrors.Count > 0 ? string.Join("; ", rootErrors) : Strings.Main_Status_UnknownValue;
                ReportError(
                    Strings.Format(nameof(Strings.Main_Status_ScanIncompleteNoRootsFormat), detail),
                    logMessage: "扫描未完成：没有可用的扫描根" + (rootErrors.Count > 0 ? "（" + string.Join("；", rootErrors) + "）" : ""));
                return;
            }

            if (!stoppedAndSaved && rootErrors.Count == 0 && saveFailed == 0 && saveAborted == 0)
            {
                if (forceReparse)
                {
                    var (cleanup, maint) = await Task.Run(() =>
                    {
                        var c = PackageStore.CleanupOrphansAndDirtyRows(_db);
                        var m = _db.RunMaintenance(isFullRepair: true);
                        return (c, m);
                    });
                    AppendLog(
                        $"全量重扫数据库维护：孤儿包 -{cleanup.OrphanPackages} / 孤儿队列 -{cleanup.OrphanQueueItems} / 失败残留 -{cleanup.DirtyFailedRows}，" +
                        $"REINDEX={maint.Reindexed} / VACUUM={maint.Vacuumed}（{maint.BytesBefore / 1024.0 / 1024.0:F2} -> {maint.BytesAfter / 1024.0 / 1024.0:F2} MB）",
                        LogKind.Detail);
                }
                else if (dataChanged)
                {
                    var maint = await Task.Run(() => _db.RunMaintenance(isFullRepair: false));
                    if (maint.Vacuumed)
                    {
                        AppendLog(
                            $"增量扫描库压缩：空闲页 {maint.FreelistPages}/{maint.TotalPages}，VACUUM 完成" +
                            $"（{maint.BytesBefore / 1024.0 / 1024.0:F2} -> {maint.BytesAfter / 1024.0 / 1024.0:F2} MB）",
                            LogKind.Detail);
                    }
                }
            }

            var canSkipReload = _isBackgroundStartupScan
                && !dataChanged
                && !forceReparse
                && addedTotal == 0
                && !stoppedAndSaved
                && _libraryView.AllFilesCount > 0
                && !_libraryRefreshPending;

            var canIncrementalMerge = !canSkipReload
                && !forceReparse
                && !stoppedAndSaved
                && !deltaOverflow
                && changedDeltaIds.Count > 0
                && changedDeltaIds.Count <= ScanResult.MaxTrackedDeltaIds
                && _libraryView.AllFilesCount > 0
                && !_libraryRefreshPending;

            if (canSkipReload)
            {
                AppendLog("启动后台扫描无变化：保持已加载列表，跳过二次重载", LogKind.Detail);
            }
            else if (canIncrementalMerge)
            {
                var tDelta0 = Services.PerfProbeLog.IsEnabled ? Stopwatch.GetTimestamp() : 0L;
                var deltaRows = await Task.Run(() => PackageStore.LoadByIdsForLibrary(_db, changedDeltaIds));
                var returnedIds = new HashSet<long>(deltaRows.Count);
                for (var i = 0; i < deltaRows.Count; i++) returnedIds.Add(deltaRows[i].Id);
                List<long>? deletedIds = null;
                foreach (var cid in changedDeltaIds)
                {
                    if (!returnedIds.Contains(cid))
                    {
                        deletedIds ??= new List<long>();
                        deletedIds.Add(cid);
                    }
                }

                _applyingScanResults = true;
                try { await SyncLibraryDeltaAsync(deltaRows, deletedIds); }
                finally { _applyingScanResults = false; _libraryRefreshPending = false; }

                if (Services.PerfProbeLog.IsEnabled)
                {
                    Services.PerfProbeLog.WritePhase(
                        "A2-DeltaMerge",
                        $"upserted={deltaRows.Count} deleted={deletedIds?.Count ?? 0} totalRows={_libraryView.AllFilesCount} " +
                        $"elapsed_us={Services.PerfProbeLog.ElapsedUs(tDelta0, Stopwatch.GetTimestamp())}");
                }
                AppendLog($"增量合并落库：{deltaRows.Count} 行更新 / {deletedIds?.Count ?? 0} 行移除（跳过全表重载）", LogKind.Detail);
            }
            else
            {
                var rows = await Task.Run(() => PackageStore.LoadAllForLibrary(_db));

                // 扫描期间不上屏，结束时必须构建一次列表（即使数据没变化；启动时列表就是空的）。
                // 无变化时保留已有排序索引，只重建视图。
                _applyingScanResults = true;
                try { await SyncLibraryAsync(rows); }
                finally { _applyingScanResults = false; _libraryRefreshPending = false; }
                AppendLog(!dataChanged && _libraryView.HasValidPrefetch
                    ? "扫描无变化：保留现有排序索引后重建列表"
                    : $"解析落库：{Volatile.Read(ref _parsedBatchCount)} 批 / {Volatile.Read(ref _parsedBatchRows)} 行（{targetRoots.Count} 个扫描根）", LogKind.Detail);
            }
            var resultSummary = string.Join("；", summaries);
            _lastScanAdded = addedTotal;
            _lastScanSummary = string.IsNullOrWhiteSpace(resultSummary)
                ? $"扫描完成：新增 {addedTotal}"
                : resultSummary;

            if (stoppedAndSaved)
            {
                ReportStatus(Strings.Main_Status_ScanStoppedSaved, recordHistory: true);
                AppendLog("扫描已中止并保存当前已解析更改", LogKind.End);
            }

            if (saveFailed > 0 || saveAborted > 0)
            {
                var lost = saveFailed + saveAborted;
                var abortedSuffix = saveAborted > 0
                    ? Strings.Format(nameof(Strings.Main_Status_ScanIncompleteDbAbortedSuffixFormat), saveAborted)
                    : "";
                ReportError(
                    Strings.Format(nameof(Strings.Main_Status_ScanIncompleteDbWritesFormat), lost, abortedSuffix),
                    logMessage: $"扫描未完成：{lost} 批未能写入资料库（库被占用或不可写）" +
                                (saveAborted > 0 ? $"（其中 {saveAborted} 批因连续失败提前放弃）" : "") +
                                "；已提交的批次保留，未写入的行下次扫描重来");
                return;
            }

            if (rootErrors.Count > 0)
            {
                // 部分根失败：界面仍展示已扫到的结果，但红字提醒"不完整"（审查 B5）
                ReportError(
                    Strings.Format(nameof(Strings.Main_Status_ScanIncompleteRootsFormat), rootErrors.Count, string.Join("; ", rootErrors)),
                    logMessage: $"扫描未完整：{rootErrors.Count} 个扫描根失败（已扫到的结果已更新）：" + string.Join("；", rootErrors));
            }

            // 扫描完全成功后才后台预热排序索引（失败/部分失败不建，避免基于不完整结果）
            if (!stoppedAndSaved && rootErrors.Count == 0 && saveFailed == 0 && saveAborted == 0 &&
                (dataChanged || !_libraryView.HasValidPrefetch))
            {
                StartIndexPrefetch();
            }
        }
        catch (OperationCanceledException)
        {
            // 关窗取消：这不是错误，静默收尾（体检报告 P1-5）
            AppendLog("扫描已取消（程序关闭）", LogKind.End);
        }
        catch (Exception ex)
        {
            // 扫描级失败也要红字可见（和库不可写同一口径，审核 P1-1）
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_ScanFailedFormat), ex.GetType().Name + ": " + ex.Message),
                logMessage: "未能扫描 IPA：" + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            // 成功 / 失败 / 取消都要解除资料库禁用，恢复真实网格。
            // 扫描期间用户改过搜索/筛选/合并等设置 → 这里按最新设置补一次刷新。
            _scanStopAndSaveCts = null;
            _isStoppingAndSavingScan = false;
            _isBackgroundStartupScan = false;
            IsScanningLibrary = false;
            OnPropertyChanged(nameof(IsLibraryGridInteractive));
            OnPropertyChanged(nameof(IsLibraryScanOverlayVisible));
            OnPropertyChanged(nameof(CanStopAndSaveScan));
            ScanProgressText = Strings.Main_Scan_InProgress;
            if (_libraryRefreshPending)
            {
                _libraryRefreshPending = false;
                RefreshLibraryRows(force: true);
            }
        }
    }

    internal const string RootsInitializedSettingKey = "Scan.RootsInitialized";

    /// <summary>读（必要时初始化）扫描根列表：仅首次未初始化且库为空时加默认目录；用户主动删光全部根后不再悄悄补回。</summary>
    private async Task<IReadOnlyList<ScanRootRow>> EnsureScanRootsAsync()
    {
        if (_db is null) return Array.Empty<ScanRootRow>();

        if (_scanRoots.Count == 0)
        {
            var (rows, initialized) = await Task.Run(() => (
                ScanRootStore.List(_db),
                SettingsStore.GetBool(_db, RootsInitializedSettingKey, fallback: false)));
            if (rows.Count == 0 && !initialized)
            {
                var defaultFolder = _ipaFolder;
                var (added, error) = await Task.Run(() =>
                {
                    try { Directory.CreateDirectory(defaultFolder); } catch { /* Add will report missing folder */ }
                    var res = ScanRootStore.Add(_db, defaultFolder);
                    if (res.Row is not null) SettingsStore.SetString(_db, RootsInitializedSettingKey, "true");
                    return res;
                });
                if (added is not null) rows.Add(added);
                else AppendLog($"未能添加默认扫描根：{error}", LogKind.Error);
            }
            else if (rows.Count > 0 && !initialized)
            {
                await Task.Run(() => SettingsStore.SetString(_db, RootsInitializedSettingKey, "true"));
            }

            _scanRoots.Clear();
            _scanRoots.AddRange(rows.Where(r => r.Enabled));
        }

        // 2026-11-02：编号映射（RootN）补齐后重算"路径列显示"（老库首次启动也会补编号）
        if (_db is not null)
        {
            var roots = _scanRoots;
            _rootNumbers = await Task.Run(() => ScanRootNumbers.Ensure(_db, roots));
        }
        RebuildRootDisplay();

        return _scanRoots;
    }

    /// <summary>添加一个扫描目录并立刻扫描（2026-11-02 用户定；2026-11-22 起入口为「添加扫描根…」）。</summary>
    public async Task AddRootAsync(string path)
    {
        var (ok, error) = await AddScanRootAsync(path);
        if (!ok)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_AddScanRootFailedFormat), error ?? Strings.Main_Status_UnknownValue),
                logMessage: "未能添加扫描目录：" + (error ?? "未知错误"));
        }
    }

    /// <summary>
    /// 「刷新」（2026-11-02 用户定：`⟳` 与右键同一入口，**与「清空已结束」合并**）：
    /// ① 清空**当前选中设备**队列里已结束的任务（复用 <see cref="DeviceQueueViewModel.ClearFinished"/>）；
    /// ② 清**当前设备**的绿色记录（别的设备不受影响）；③ 清资料库红/黄/绿标记（**勾保留**）；
    /// ④ 按当前队列重算（还在排队/运行 → 仍显示黄）。
    /// </summary>
    public void RefreshMarksAndClearFinished()
    {
        var device = SelectedDevice;
        var cleared = 0;
        if (device is not null)
        {
            // 服务端也清：否则刷新后重算会把失败项又标回红（快照里还有 Failed）
            _queue.RemoveFinished(device.Device.Udid);
            cleared = device.ClearFinished();          // 复用「清空已结束」的判定与实现（清界面行）
            _successMarks.Clear(device.Device.Udid);   // 绿只清当前设备（2026-11-02 用户定）
        }

        // 覆盖**全部文件行**（含组收起后不在网格里的成员），否则展开组时成员还带着旧红/黄/绿
        foreach (var row in _libraryView.AllFiles) row.Marker = LibraryMarker.None;

        // 重算：黄=仍在队列 / 红=已结束任务已清 / 绿=已清。
        // 勾（InstalledState）**不重算**（updateInstalled: false）——本动作的语义是"清标记、勾保留"，
        // 回读还没到（InstalledApps 为 null）时重算会把勾全清掉，违反用户口径。
        RefreshLibraryMarkers(updateInstalled: false);

        // 审查 A2（推荐方案 A，2026-11-03）：⟳ 顺带触发一次回读——否则"在设备上手动删了 App → 点清除 → 勾不掉"会一直陈旧，
        // 直到下一次安装/卸载或「刷新设备」。回读是后台的，不挡 UI；失败会写日志。
        if (device is not null) _ = SafeFireAndForget.Run(() => PrefetchInstalledAsync(device.Device.Udid), "回读已安装集合");

        AppendLog($"已刷新：已清除状态标记与 {cleared} 条结束任务", LogKind.End);
    }

    private bool _showMissingFiles = true;

    /// <summary>是否显示"文件已删除"的行（2026-11-02 用户定：右键隐藏/显示）。</summary>
    public bool ShowMissingFiles
    {
        get => _showMissingFiles;
        set
        {
            if (!SetProperty(ref _showMissingFiles, value)) return;
            _libraryView.ShowMissingFiles = value;
            OnPropertyChanged(nameof(MissingFilterMenuText));
            TriggerInteractiveRebuild();
        }
    }

    public string MissingFilterMenuText => _showMissingFiles ? Strings.Main_Menu_HideMissingFiles : Strings.Main_Menu_ShowMissingFiles;

    public void ToggleMissingFiles()
    {
        ShowMissingFiles = !ShowMissingFiles;
    }

        /// <summary>M4-a：解析批次回调（提交者线程）→ 只搬数据，集合更新投递回 UI（Progress 上下文）。</summary>
    private void PublishParsedBatch(IReadOnlyList<PackageRow> rows)
    {
        if (rows.Count == 0) return;
        Interlocked.Increment(ref _parsedBatchCount);
        Interlocked.Add(ref _parsedBatchRows, rows.Count);
        _batchProgress.Report(rows);      // UI 线程上执行 ApplyBatchRows
    }

    /// <summary>把一批已解析行并进网格（M4-b2，UI 线程）：按 `Packages.Id` 原地更新，新行追加。</summary>
    private void ApplyBatchRows(IReadOnlyList<PackageRow> rows)
    {
        // 扫描期间不上屏（2026-11-08 用户定）：只落库，扫描结束后 SyncLibrary 一次性构建。
        // 避免每批全量 Build 的平方级开销，也避免扫描中用户操作与行替换并发。
        if (_isScanningLibrary) return;
        _libraryView.Upsert(rows);
        _rootDisplayDirty = true;
        ApplyRootDisplayToRows();
        RefreshLibraryRows(force: false);
    }

    // ── IPC 命名管道适配（I3，docs/12 §3.3） ──────────────────────────────────

    PipeHelloInfo IImportPipeHandler.GetHelloInfo() => GetIpcHelloSnapshot();

    Task<PipeRefreshInfo> IImportPipeHandler.RefreshAsync(CancellationToken ct) => RefreshFromIpcAsync(ct);

    Task<ImportFileResult> IImportPipeHandler.ImportFileAsync(string path, CancellationToken ct) =>
        ImportFileFromIpcAsync(path, ct);

    internal PipeHelloInfo GetIpcHelloSnapshot()
    {
        var version = typeof(MainViewModel).Assembly.GetName().Version?.ToString(3) ?? "1.0.1";
        IReadOnlyList<string> roots = _db is null
            ? Array.Empty<string>()
            : ScanRootStore.List(_db).Where(r => r.Enabled).Select(r => r.Path).ToList();
        return new PipeHelloInfo(version, ImportPipeServer.ProtocolVersion, _ipaFolder, roots);
    }

    internal async Task<PipeRefreshInfo> RefreshFromIpcAsync(CancellationToken ct)
    {
        if (_shuttingDown || _lifetimeCts.IsCancellationRequested || _db is null)
            return new PipeRefreshInfo(false, 0, "", "busy");

        if (Volatile.Read(ref _manualScanRunning) != 0 || _activeScanTask is { IsCompleted: false })
            return new PipeRefreshInfo(false, 0, "", "busy");

        var tcs = new TaskCompletionSource<PipeRefreshInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        _uiMarshaller.Report(() => _ = SafeFireAndForget.Run(() => RunRefreshOnUiAsync(tcs), "IPC 刷新"));
        return await tcs.Task.WaitAsync(ct).ConfigureAwait(false);
    }

    private async Task RunRefreshOnUiAsync(TaskCompletionSource<PipeRefreshInfo> tcs)
    {
        try
        {
            if (_shuttingDown || _lifetimeCts.IsCancellationRequested || _db is null ||
                Volatile.Read(ref _manualScanRunning) != 0 || _activeScanTask is { IsCompleted: false })
            {
                tcs.TrySetResult(new PipeRefreshInfo(false, 0, "", "busy"));
                return;
            }

            await RunManualScanAsync(forceReparse: false, label: "IPC 刷新").ConfigureAwait(true);
            tcs.TrySetResult(new PipeRefreshInfo(true, _lastScanAdded, _lastScanSummary));
        }
        catch (Exception ex)
        {
            tcs.TrySetResult(new PipeRefreshInfo(false, 0, "", ex.Message));
        }
    }

    internal async Task<ImportFileResult> ImportFileFromIpcAsync(string path, CancellationToken ct)
    {
        if (_shuttingDown || _lifetimeCts.IsCancellationRequested || _scanner is null)
            return new ImportFileResult(false, "busy");

        var result = await _scanner.ImportFileAsync(path, ct).ConfigureAwait(false);
        if (result.Ok)
        {
            _log.Report(LogLine.End($"IPC 入库：{result.Name} {result.Version} ({result.BundleId})"));
        }
        else
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_IpcImportSkippedFormat), Path.GetFileName(path), result.Error ?? Strings.Main_Status_UnknownValue),
                logMessage: $"IPC 入库跳过：{path}（{result.Error}）");
        }
        return result;
    }

    // ── 资料库网格（M4-b2，docs/06 §3） ───────────────────────────────────────

    /// <summary>搜索词：名称 + BundleId + 文件名子串（大小写不敏感）。</summary>
    public string LibrarySearchText
    {
        // 打字期间 TextBox 立刻回显（_pendingSearchText），真正过滤在 ApplySearchNow 里做
        get => _pendingSearchText ?? _libraryView.SearchText;
        set
        {
            var text = value ?? "";
            if (string.Equals(LibrarySearchText, text, StringComparison.Ordinal)) return;

            _pendingSearchText = text;
            OnPropertyChanged(nameof(LibrarySearchText));

            _searchTimer?.Dispose();
            _searchTimer = null;
            _searchQueuedTimestamp = Stopwatch.GetTimestamp();

            // 日常（≤1000 行）不延迟；大库采用 A5 自适应防抖（上次内环 ≤6 ms 归零，否则 clamp(内环×1.5, 0, 设置上限)）
            if (_uiTimer is null || _libraryView.Rows.Count <= _searchDebounceRowThreshold)
            {
                ApplySearchNow();
                return;
            }

            var effectiveDelay = ComputeAdaptiveSearchDebounce(_lastSearchInnerMs, _searchDebounce);
            if (effectiveDelay <= TimeSpan.Zero)
            {
                ApplySearchNow();
                return;
            }

            _searchTimer = _uiTimer.ScheduleOnce(effectiveDelay, ApplySearchNow);
        }
    }

    /// <summary>A5 自适应搜索防抖计算：内环 ≤6 ms 归零，否则 clamp(lastInnerMs × 1.5, 0, maxDelay)。</summary>
    internal static TimeSpan ComputeAdaptiveSearchDebounce(double lastInnerMs, TimeSpan configuredMax)
    {
        if (configuredMax <= TimeSpan.Zero) return TimeSpan.Zero;
        if (lastInnerMs < 0d) return configuredMax;
        if (lastInnerMs <= 6.0d) return TimeSpan.Zero;
        var ms = Math.Clamp(lastInnerMs * 1.5d, 0d, configuredMax.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(ms);
    }

    /// <summary>是否还有待触发的搜索防抖（测试用；日志 flush 计时器不算）。</summary>
    internal bool HasPendingSearchDebounce => _searchTimer is not null;

    /// <summary>当前搜索防抖行数阈值（测试/设置回读用）。</summary>
    internal int SearchDebounceRowsForTest => _searchDebounceRowThreshold;

    /// <summary>当前搜索防抖延迟（测试/设置回读用）。</summary>
    internal TimeSpan SearchDebounceDelayForTest => _searchDebounce;

    /// <summary>把待定的搜索词真正应用到网格（防抖到期或规模小直接调用）。</summary>
    private void ApplySearchNow()
    {
        _searchTimer?.Dispose();
        _searchTimer = null;

        var debounceMs = _searchQueuedTimestamp > 0
            ? Stopwatch.GetElapsedTime(_searchQueuedTimestamp).TotalMilliseconds
            : 0d;
        _searchQueuedTimestamp = 0;

        var text = _pendingSearchText ?? "";
        _pendingSearchText = null;
        if (string.Equals(_libraryView.SearchText, text, StringComparison.Ordinal)) return;

        _libraryView.SearchText = text;
        OnPropertyChanged(nameof(LibrarySearchText));
        TriggerInteractiveRebuild("search", debounceMs);
    }

    /// <summary>同 BundleId 三态显示（折叠 / 相邻 / 关）。</summary>
    public LibraryBundleDisplayMode LibraryBundleDisplayMode
    {
        get => _libraryView.BundleMode;
        set
        {
            if (_libraryView.BundleMode == value) return;
            _libraryView.BundleMode = value;
            OnPropertyChanged(nameof(LibraryBundleDisplayMode));
            OnPropertyChanged(nameof(LibraryMergeSameBundle));
            OnPropertyChanged(nameof(CanCollapseLibraryGroups));
            TriggerInteractiveRebuild();
            if (_db is not null) SaveSetting("Grid.MergeSameBundle", FormatBundleMode(value));
        }
    }

    public bool CanCollapseLibraryGroups => _libraryView.BundleMode == LibraryBundleDisplayMode.Collapsed;

    /// <summary>同 BundleId 合并显示兼容包装（true=Collapsed，false=Off）。</summary>
    public bool LibraryMergeSameBundle
    {
        get => _libraryView.MergeSameBundle;
        set => LibraryBundleDisplayMode = value ? LibraryBundleDisplayMode.Collapsed : LibraryBundleDisplayMode.Off;
    }

    /// <summary>网格当前排序（默认解压后体积降序）。</summary>
    public LibrarySort LibrarySort => _libraryView.Sort;

    /// <summary>切换搜索匹配方式并立即重排（2026-11-01 用户定）。</summary>
    public void SetSearchMatchMode(SearchMatchMode mode)
    {
        if (_searchMatchMode == mode) return;
        _searchMatchMode = mode;
        _libraryView.MatchMode = mode;
        OnPropertyChanged(nameof(SearchMatchMode));
        OnPropertyChanged(nameof(SearchMatchModeText));
        TriggerInteractiveRebuild();
        SaveSetting(LibraryPrefs.SearchModeSettingKey, LibraryPrefs.FormatSearchMode(mode));
    }

    /// <summary>匹配方式文案（给 ▾ 菜单 ToolTip 用）。</summary>
    public string SearchMatchModeText => _searchMatchMode switch
    {
        SearchMatchMode.Prefix => Strings.Main_Search_ModePrefix,
        SearchMatchMode.Exact => Strings.Main_Search_ModeExact,
        _ => Strings.Main_Search_ModeContains,
    };

    private void OnSearchScopeChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // 当前搜索范围只影响当前视图；默认范围由设置窗口保存（2026-11-08 用户要求）。
        TriggerInteractiveRebuild();
    }

    /// <summary>
    /// 设置写入统一走后台（Task 内 try/catch；审查 N2/N9 的口径）。
    /// **2026-11-03 审查 N7 修复**：不再"每键一个 fire-and-forget"，改为入队 + 一次事务批量写；
    /// 失败会写日志（之前被吞掉），设置窗口「应用」会 await <see cref="FlushSettingsAsync"/> 确保写完。
    /// </summary>
    private void SaveSetting(string key, string value)
    {
        if (_db is null) return;
        lock (_settingsWriteGate) _pendingSettingsWrites.Add(new(key, value));
        _ = SafeFireAndForget.Run(FlushSettingsIgnoreAlreadyReportedAsync, "保存设置");   // 常规路径自动落库（窗口"应用"会再 await 一次确保完成）
    }

    private async Task FlushSettingsIgnoreAlreadyReportedAsync()
    {
        try
        {
            await FlushSettingsAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // WriteSettingsBatchAfterAsync 内部已通过 ReportError 写入状态栏与日志，并在失败时把键值重并回待写队列；
            // 这里不再上抛给 SafeFireAndForget，避免同一失败二次记录或经静态 App.UnhandledErrorReported 跨实例串台。
        }
    }

    internal void DiscardPendingSettingsWrites()
    {
        lock (_settingsWriteGate)
            _pendingSettingsWrites.Clear();
    }

    /// <summary>把排队的设置一次事务写入（可 await）；失败写日志，不再静默吞掉（审查 N7 / P1-6）。</summary>
    internal Task FlushSettingsAsync()
    {
        if (_db is null) return Task.CompletedTask;

        var db = _db;
        lock (_settingsWriteGate)
        {
            if (_pendingSettingsWrites.Count == 0) return _settingsWriteTask;
            var batch = new List<KeyValuePair<string, string>>(_pendingSettingsWrites);
            _pendingSettingsWrites.Clear();

            var previous = _settingsWriteTask;
            _settingsWriteTask = WriteSettingsBatchAfterAsync(previous, db, batch);
            return _settingsWriteTask;
        }
    }

    private async Task WriteSettingsBatchAfterAsync(
        Task previous, AppDatabase db, List<KeyValuePair<string, string>> batch)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // 前序失败已通过 _log 记录
        }

        Exception? writeError = null;
        await Task.Run(() =>
        {
            try
            {
                SettingsStore.SetMany(db, batch);
            }
            catch (Exception ex)
            {
                writeError = ex;
                ReportError(
                    Strings.Format(nameof(Strings.Main_Status_SaveSettingsFailedFormat), ex.GetType().Name + ": " + ex.Message),
                    logMessage: "未能保存设置：" + ex.GetType().Name + ": " + ex.Message);
            }
        }).ConfigureAwait(false);

        if (writeError is not null)
        {
            // M4-4：写库失败时把本批键值重并回待写队列（同键以队列里后写入的新值为准），下一次保存/Flush 仍可重试落库
            lock (_settingsWriteGate)
            {
                var merged = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var kv in batch)
                    merged[kv.Key] = kv.Value;
                foreach (var kv in _pendingSettingsWrites)
                    merged[kv.Key] = kv.Value;
                _pendingSettingsWrites.Clear();
                foreach (var kv in merged)
                    _pendingSettingsWrites.Add(kv);
            }
            ExceptionDispatchInfo.Capture(writeError).Throw();
        }
    }

    /// <summary>点列头：切换排序、持久化到 <c>Grid.Sort</c> 并重排（2026-11-01 用户定：记忆偏好）。</summary>
    public void SetLibrarySort(LibrarySortField field, bool descending)
    {
        _libraryView.Sort = new LibrarySort(field, descending);
        OnPropertyChanged(nameof(LibrarySort));
        TriggerInteractiveRebuild("sort", 0d);
        // 当前排序只影响当前视图；默认排序由设置窗口保存（2026-11-08 用户要求）。
    }

    /// <summary>超过该行数后排序/筛选切换异步让出 UI 帧并显示操作遮罩（实测 2000 行以内同步重建 &lt; 30ms 无感知卡顿）。</summary>
    internal const int InteractiveOverlayThreshold = 2000;

    private void CancelBackgroundLibraryBuild()
    {
        var cts = _libraryBuildCts;
        _libraryBuildCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { /* best-effort: status/log dispatch or cancel teardown */ }
        cts.Dispose();
    }

    private void TriggerInteractiveRebuild(string source = "other", double debounceMs = 0d)
    {
        if ((_isScanningLibrary && !_isBackgroundStartupScan) || _shuttingDown)
        {
            _pendingRebuildSource = source;
            _pendingDebounceMs = debounceMs;
            _rebuildQueuedTimestamp = 0;
            RefreshLibraryRows(force: true);
            return;
        }

        if (_uiTimer is null ||
            SynchronizationContext.Current is null ||
            _libraryView.AllFilesCount <= InteractiveOverlayThreshold)
        {
            _pendingRebuildSource = source;
            _pendingDebounceMs = debounceMs;
            _rebuildQueuedTimestamp = 0;
            RefreshLibraryRows(force: true);
            return;
        }

        CancelBackgroundLibraryBuild();
        CancellationTokenSource nextCts;
        try
        {
            nextCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        _libraryBuildCts = nextCts;
        var token = nextCts.Token;
        var version = Interlocked.Increment(ref _libraryOperateVersion);

        var queuedTs = Stopwatch.GetTimestamp();
        ApplyRootDisplayToRows();
        var buildInput = _libraryView.CaptureBackgroundBuildInput();
        var multiSelectActive = IsMultiSelectMode && _multiSelectedCount > 0;

        IsOperatingLibrary = true;
        _ = SafeFireAndForget.Run(
            () => RunBackgroundLibraryRebuildAsync(version, source, debounceMs, queuedTs, buildInput, multiSelectActive, token),
            "后台重建资料库视图");
    }

    private async Task RunBackgroundLibraryRebuildAsync(
        long version,
        string rebuildSource,
        double debounceMs,
        long queuedTs,
        LibraryView.BackgroundBuildInput buildInput,
        bool multiSelectActive,
        CancellationToken ct,
        bool progressiveTakeover = false)
    {
        try
        {
            var result = await Task.Run(
                () => LibraryView.ExecuteBackgroundBuild(buildInput, multiSelectActive, ct),
                ct).ConfigureAwait(true);

            if (ct.IsCancellationRequested ||
                version != _libraryOperateVersion ||
                _shuttingDown ||
                buildInput.DataVersion != _libraryView.DataVersion)
            {
                return;
            }

            var dispatchWaitMs = Stopwatch.GetElapsedTime(queuedTs).TotalMilliseconds -
                (result.FilterSortMs + result.RegroupMs + result.AssembleMs + result.IndexMapMs + result.JumpIndexMs);
            if (dispatchWaitMs < 0d) dispatchWaitMs = 0d;

            var perfObserver = LibraryRebuildMeasured;
            var measureTiming = PerfProbe || perfObserver is not null;
            var swCommit = measureTiming ? Stopwatch.StartNew() : null;

            _libraryView.CommitBackgroundBuild(result);
            var perfCommit = swCommit?.Elapsed.TotalMilliseconds ?? 0;
            _visibleFilteredRows = result.VisibleFiltered;
            _visibleRowIndexByRow = result.VisibleIndex;
            _lastLibraryUiRefreshMs = _libraryUiClock.ElapsedMilliseconds;

            var keep = _selectedRow;
            _lastJumpIndexMs = result.JumpIndexMs;
            _precomputedJumpCounts = result.JumpCounts;
            _precomputedJumpFirstIndices = result.JumpFirstIndices;
            Task<bool>? progressiveTask = null;
            try
            {
                if (progressiveTakeover && _libraryRows.Count > 0 && result.FinalRows.Count > _libraryRows.Count)
                {
                    // P2-15：阶段 2 分块渐进接管，首片同步 ≤ 4 ms，其余按 Background 时间片补齐，消除 73 ms Reset 冻结。
                    progressiveTask = _libraryRows.ReplaceProgressivelyAsync(result.FinalRows, result.VisibleIndex, ct);
                    OnPropertyChanged(nameof(IsLibraryEmptyHintVisible));
                    JumpBucketsChanged?.Invoke();
                }
                else
                {
                    SetLibraryRows(result.FinalRows, result.VisibleIndex);
                }
            }
            finally
            {
                _precomputedJumpCounts = null;
                _precomputedJumpFirstIndices = null;
            }
            var perfBind = swCommit?.Elapsed.TotalMilliseconds ?? 0;
            swCommit?.Restart();

            var restored = RestoreLibrarySelection(keep, result.FinalRows, fallbackGroupBundleId: null);
            if (!ReferenceEquals(restored, keep)) SelectedLibraryRow = restored;
            var perfSelect = swCommit?.Elapsed.TotalMilliseconds ?? 0;
            swCommit?.Restart();

            var (files, groups, missing) = result.Counts;
            var countText = groups > 0
                ? Strings.Format(nameof(Strings.Main_Library_CountWithGroupsFormat), files, groups)
                : Strings.Format(nameof(Strings.Main_Library_CountFormat), files);
            if (missing > 0) countText += Strings.Format(nameof(Strings.Main_Library_CountMissingSuffixFormat), missing);
            LibraryCountText = countText;
            var perfCount = swCommit?.Elapsed.TotalMilliseconds ?? 0;
            swCommit?.Restart();

            RequestViewportIconsRefresh();
            swCommit?.Stop();
            var perfIcons = swCommit?.Elapsed.TotalMilliseconds ?? 0;
            var perfBuildOnly = result.FilterSortMs + result.RegroupMs + result.AssembleMs;
            var totalSyncMs = perfBind + perfSelect + perfCount + perfIcons;
            if (string.Equals(rebuildSource, "search", StringComparison.Ordinal))
                _lastSearchInnerMs = totalSyncMs;

            PerfProbeLog(
                $"async-refresh rows={result.FinalRows.Count} bgBuild={perfBuildOnly:F2} jumpIdx={result.JumpIndexMs:F2} " +
                $"commit={perfCommit:F2} uiBind={perfBind:F2} uiTotal={totalSyncMs:F2}");

            if (progressiveTask is not null)
                ObserveTaskQuietly(progressiveTask);
            perfObserver?.Invoke(new LibraryRebuildPerfSample(
                rebuildSource,
                buildInput.SearchText,
                buildInput.Sort,
                buildInput.BundleMode,
                buildInput.AllRows.Length,
                result.FinalRows.Count,
                buildInput.PrefetchOrder is not null,
                debounceMs,
                dispatchWaitMs,
                0d,
                perfBuildOnly,
                result.FilterSortMs,
                result.RegroupMs,
                result.AssembleMs,
                result.IndexMapMs,
                perfBind,
                result.JumpIndexMs,
                perfSelect,
                perfCount,
                perfIcons,
                totalSyncMs));
            ScheduleRefreshLibraryMarkers();
        }
        catch (OperationCanceledException)
        {
            // Superseded by newer search/sort/scan
        }
        finally
        {
            if (version == _libraryOperateVersion)
                IsOperatingLibrary = false;
        }
    }

    /// <summary>
    /// 双击组行：展开 / 收起该组（P-50k B1 快路径，2026-11-04）。
    /// 只改上次拼装好的行序列，不跑 filter/sort/group，不重算 count/root；
    /// 展开出的新可见行要补图标，选中被收起的成员行回落到组行。
    /// </summary>
    public void ToggleLibraryGroup(LibraryRow row)
    {
        if (!row.IsGroup || !CanCollapseLibraryGroups) return;
        // 多选模式下还要保持「隐藏但已选」行追加在末尾：走完整刷新，不跑多余快路径拷贝。
        if (IsMultiSelectMode)
        {
            _libraryView.ToggleGroup(row.GroupBundleId);
            RefreshLibraryRows(force: true);
            return;
        }
        var bundleId = row.GroupBundleId;
        var wasCollapsed = row.IsCollapsed;
        var keep = _selectedRow;
        var perfTotal = PerfProbe ? Stopwatch.StartNew() : null;

        var measureC9 = Services.PerfProbeLog.IsEnabled;
        var tC9 = measureC9 ? Stopwatch.GetTimestamp() : 0L;
        var rows = _libraryView.ToggleGroupFast(bundleId);
        var perfFast = perfTotal?.Elapsed.TotalMilliseconds ?? 0;
        perfTotal?.Restart();

        SetLibraryRows(rows);
        if (keep is not null)
        {
            var restored = RestoreLibrarySelection(keep, rows, fallbackGroupBundleId: bundleId);
            if (!ReferenceEquals(restored, keep)) SelectedLibraryRow = restored;
        }

        // 展开后成员行第一次进 LibraryRows：仅请求当前可视窗口图标，避免全表重扫
        if (wasCollapsed)
            RequestViewportIconsRefresh();
        perfTotal?.Stop();
        if (measureC9)
        {
            Services.PerfProbeLog.WritePhase(
                "C9-GroupToggle",
                $"rows={rows.Count} expanded={(wasCollapsed ? 1 : 0)} elapsed_us={Services.PerfProbeLog.ElapsedUs(tC9, Stopwatch.GetTimestamp())}");
        }
        PerfProbeLog(
            $"toggle bundle={bundleId} rows={rows.Count} fast={perfFast:F2} total={perfFast + (perfTotal?.Elapsed.TotalMilliseconds ?? 0):F2}");
    }

    /// <summary>
    /// 重建网格的行序列：过滤 → 合并 → 排序（全部在 <see cref="LibraryView"/> 的纯逻辑里做）。
    /// 批次期间按 150 ms 节流，避免每 30 行就整表刷一次；结束 / 用户操作时强制。
    /// </summary>
    private void RefreshLibraryRows(bool force)
    {
        // 扫描期间顶栏仍可预先设置，但网格不构建；等扫描结果应用时按最新设置一次构建。
        if (_isScanningLibrary && !_isBackgroundStartupScan && !_applyingScanResults)
        {
            _libraryRefreshPending = true;
            return;
        }
        var elapsed = _libraryUiClock.ElapsedMilliseconds - _lastLibraryUiRefreshMs;
        if (!force && _uiTimer is not null && elapsed < LibraryRefreshThrottleMs)
        {
            if (_libraryRefreshThrottleTimer is null && !_shuttingDown)
            {
                var remaining = Math.Max(1, LibraryRefreshThrottleMs - elapsed);
                _libraryRefreshThrottleTimer = _uiTimer.ScheduleOnce(
                    TimeSpan.FromMilliseconds(remaining),
                    () =>
                    {
                        _libraryRefreshThrottleTimer = null;
                        if (!_shuttingDown) RefreshLibraryRows(force: true);
                    });
            }
            return;
        }

        _libraryRefreshThrottleTimer?.Dispose();
        _libraryRefreshThrottleTimer = null;
        CancelBackgroundLibraryBuild();
        Interlocked.Increment(ref _libraryOperateVersion);
        IsOperatingLibrary = false;
        _precomputedJumpCounts = null;
        _precomputedJumpFirstIndices = null;
        _lastLibraryUiRefreshMs = _libraryUiClock.ElapsedMilliseconds;
        var rebuildSource = _pendingRebuildSource;
        var debounceMs = _pendingDebounceMs;
        var dispatchWaitMs = _rebuildQueuedTimestamp > 0
            ? Stopwatch.GetElapsedTime(_rebuildQueuedTimestamp).TotalMilliseconds
            : 0d;
        _pendingRebuildSource = "other";
        _pendingDebounceMs = 0d;
        _rebuildQueuedTimestamp = 0;

        var perfObserver = LibraryRebuildMeasured;
        var measureTiming = PerfProbe || perfObserver is not null;
        var perfTotal = measureTiming ? Stopwatch.StartNew() : null;

        // 路径列显示（RootN\子路径）要先下发到行，再产出视图序列（行对象是复用的）
        ApplyRootDisplayToRows();
        var perfRoot = perfTotal?.Elapsed.TotalMilliseconds ?? 0;
        perfTotal?.Restart();

        var rows = _libraryView.Build();
        var perfBuildOnly = perfTotal?.Elapsed.TotalMilliseconds ?? 0;
        perfTotal?.Restart();

        var visibleFiltered = new List<LibraryRow>(rows.Count);
        var visibleIndex = new Dictionary<LibraryRow, int>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var item = rows[i];
            if (item.IsGroup) continue;
            visibleIndex[item] = visibleFiltered.Count;
            visibleFiltered.Add(item);
        }
        _visibleFilteredRows = visibleFiltered;
        _visibleRowIndexByRow = visibleIndex;

        // 多选模式：被当前搜索/筛选隐藏的已选文件行仍要可见，追加到末尾；
        // 清空搜索/筛选后 Build 会自然把它们放回正常位置。
        if (IsMultiSelectMode && _multiSelectedCount > 0)
        {
            var visibleIds = new HashSet<long>(visibleFiltered.Count);
            foreach (var item in visibleFiltered) visibleIds.Add(item.Id);
            var appended = _libraryView.AllFiles
                .Where(r => !r.IsGroup && r.IsMultiSelected && !visibleIds.Contains(r.Id))
                .ToList();
            if (appended.Count > 0)
            {
                foreach (var item in appended)
                {
                    item.IsGroupMember = false;
                    item.IsGroupEnd = false;
                }
                // 与正常可见行区分：中间插一条窄分隔线（DataGridRowStyle 按 IsAppendedSeparator 画）。
                rows = new List<LibraryRow>(rows);
                if (rows.Count > 0) rows.Add(LibraryRow.CreateAppendedSeparator());
                rows.AddRange(appended);
            }
        }

        var perfIndexMap = perfTotal?.Elapsed.TotalMilliseconds ?? 0;
        var perfBuild = perfBuildOnly + perfIndexMap;
        perfTotal?.Restart();

        // 重建期间保留选中：文件行按 Id 找（对象是复用的）；组行按 BundleId 找
        var keep = _selectedRow;
        _lastJumpIndexMs = 0d;
        SetLibraryRows(rows, _visibleRowIndexByRow);
        var perfBind = perfTotal?.Elapsed.TotalMilliseconds ?? 0;
        perfTotal?.Restart();

        var restored = RestoreLibrarySelection(keep, rows, fallbackGroupBundleId: null);
        if (!ReferenceEquals(restored, keep)) SelectedLibraryRow = restored;
        var perfSelect = perfTotal?.Elapsed.TotalMilliseconds ?? 0;
        perfTotal?.Restart();

        // 2026-11-01 修 bug：计数按"过滤后的文件数 + 会成组的 BundleId 数"，与组展开/收起无关
        // （之前按可见行数算，展开 BundleId 会让"N 个包"变化）
        var (files, groups, missing) = _libraryView.LastCounts;   // C3：Build 时顺带算好，省一趟全表
        var countText = groups > 0
            ? Strings.Format(nameof(Strings.Main_Library_CountWithGroupsFormat), files, groups)
            : Strings.Format(nameof(Strings.Main_Library_CountFormat), files);
        if (missing > 0) countText += Strings.Format(nameof(Strings.Main_Library_CountMissingSuffixFormat), missing);
        LibraryCountText = countText;
        var perfCount = perfTotal?.Elapsed.TotalMilliseconds ?? 0;
        perfTotal?.Restart();

        RequestViewportIconsRefresh();
        perfTotal?.Stop();
        var perfIcons = perfTotal?.Elapsed.TotalMilliseconds ?? 0;
        var totalSyncMs = perfRoot + perfBuild + perfBind + perfSelect + perfCount + perfIcons;
        PerfProbeLog(
            $"refresh rows={rows.Count} root={perfRoot:F2} build={perfBuild:F2} bind={perfBind:F2} select={perfSelect:F2} " +
            $"count={perfCount:F2} icons={perfIcons:F2} total={totalSyncMs:F2}");
        perfObserver?.Invoke(new LibraryRebuildPerfSample(
            rebuildSource,
            _libraryView.SearchText,
            _libraryView.Sort,
            _libraryView.BundleMode,
            _libraryView.AllFilesCount,
            rows.Count,
            _libraryView.HasValidPrefetch,
            debounceMs,
            dispatchWaitMs,
            perfRoot,
            perfBuildOnly,
            _libraryView.LastFilterSortMs,
            _libraryView.LastRegroupMs,
            _libraryView.LastAssembleMs,
            perfIndexMap,
            perfBind,
            _lastJumpIndexMs,
            perfSelect,
            perfCount,
            perfIcons,
            totalSyncMs));
        ScheduleRefreshLibraryMarkers();
    }

    /// <summary>
    /// 重建/快路径之后恢复选中：文件行按 Id、组行按 BundleId。
    /// <paramref name="fallbackGroupBundleId"/> 非空时，若原本选中的成员行已被收起移除，选中回落到该组行。
    /// </summary>
    internal static LibraryRow? RestoreLibrarySelection(
        LibraryRow? keep, IReadOnlyList<LibraryRow> rows, string? fallbackGroupBundleId)
    {
        var restored = keep switch
        {
            null => null,
            { IsGroup: true } group => rows.FirstOrDefault(r => r.IsGroup && r.GroupBundleId == group.GroupBundleId),
            _ => rows.FirstOrDefault(r => !r.IsGroup && r.Id == keep.Id),
        };

        if (restored is null && fallbackGroupBundleId is not null && keep is { IsGroup: false })
        {
            restored = rows.FirstOrDefault(r => r.IsGroup && r.GroupBundleId == fallbackGroupBundleId);
        }

        return restored;
    }

    private const long LibraryRefreshThrottleMs = 150;

    // 性能探针（2026-11-04 入库，默认关闭）：IDEVICEGUI_PERF=1 时把分段写 logs\perf.log（带 4 MB 轮转）。
    private static bool PerfProbe => Services.PerfProbeLog.IsEnabled;

    private static void PerfProbeLog(string line) => Services.PerfProbeLog.Write(line);

    private int _b4IconSamples;
    private long _b4IconDecodeTotalUs;
    private long _b4FirstIconBatchStartTs;

    private void RequestViewportIconsRefresh()
    {
        if (_shuttingDown) return;
        if (ViewportIconsNeeded is { } handler)
        {
            handler.Invoke();
            return;
        }

        // 无窗纯逻辑单元测试兜底：最多只触发首屏前 64 行，不再全表排队 10 万个 Task
        LoadMissingIconsForWindow(0, 63);
    }

    /// <summary>仅对当前可视窗口（含前后缓冲）派发图标解码；已入 LRU 缓存的直接命中零盘访问。</summary>
    internal void LoadMissingIconsForWindow(int startIndex, int endIndex)
    {
        if (_shuttingDown) return;
        var rows = LibraryRows;
        if (rows.Count == 0 || endIndex < 0 || startIndex >= rows.Count) return;

        var clampedStart = Math.Max(0, startIndex);
        var clampedEnd = Math.Min(rows.Count - 1, endIndex);
        _activeIconWindowStart = clampedStart;
        _activeIconWindowEnd = clampedEnd;
        ReleaseIconsOutsideWindow(clampedStart, clampedEnd);

        var dataDirectory = Services.AppPaths.DataDirectory;
        for (var i = clampedStart; i <= clampedEnd; i++)
        {
            var row = rows[i];
            if (row.IsGroup) continue;
            var key = row.IconKey;
            if (key is null || row.Icon is not null) continue;

            if (TryGetCachedIcon(key, out var cached))
            {
                row.Icon = cached;
                _rowsWithAssignedIcon.Add(row);
                continue;
            }

            if (_missingIcons.ContainsKey(key)) continue;
            if (!_pendingIcons.TryAdd(row.Id, 0)) continue;

            var scheduledIndex = i;
            _ = SafeFireAndForget.Run(() => Task.Run(async () =>
            {
                if (_shuttingDown || !IsIndexNearActiveWindow(scheduledIndex))
                {
                    _pendingIcons.TryRemove(row.Id, out _);
                    return;
                }

                await _iconGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (_shuttingDown || !IsIndexNearActiveWindow(scheduledIndex))
                        return;

                    var measureB4 = Services.PerfProbeLog.IsEnabled;
                    if (measureB4 && Volatile.Read(ref _b4FirstIconBatchStartTs) == 0)
                        Interlocked.CompareExchange(ref _b4FirstIconBatchStartTs, Stopwatch.GetTimestamp(), 0);
                    var tIcon0 = measureB4 ? Stopwatch.GetTimestamp() : 0L;
                    var image = Services.Imaging.IconImageLoader.Load(dataDirectory, key);
                    if (measureB4 && image is not null)
                    {
                        var iconUs = Services.PerfProbeLog.ElapsedUs(tIcon0, Stopwatch.GetTimestamp());
                        var count = Interlocked.Increment(ref _b4IconSamples);
                        var sumUs = Interlocked.Add(ref _b4IconDecodeTotalUs, iconUs);
                        if (count == 1 || count == 20)
                        {
                            var wallUs = Services.PerfProbeLog.ElapsedUs(Volatile.Read(ref _b4FirstIconBatchStartTs), Stopwatch.GetTimestamp());
                            Services.PerfProbeLog.WritePhase(
                                "B4-ViewportIcons",
                                $"samples={count} last_us={iconUs} avg_us={sumUs / count} wall_us={wallUs}");
                        }
                    }
                    if (image is null) _missingIcons.TryAdd(key, 0);
                    if (!_shuttingDown) _iconProgress.Report((row, key, image));
                }
                catch (Exception ex)
                {
                    if (_missingIcons.TryAdd(key, 0))
                        _log.Report(LogLine.Detail($"加载图标失败（{key}）：{ex.GetType().Name}: {ex.Message}"));
                    if (!_shuttingDown) _iconProgress.Report((row, key, null));
                }
                finally
                {
                    _iconGate.Release();
                    _pendingIcons.TryRemove(row.Id, out _);
                }
            }), "加载图标");
        }
    }

    private bool IsIndexNearActiveWindow(int index)
        => index >= _activeIconWindowStart - 24 && index <= _activeIconWindowEnd + 24;

    /// <summary>拖动/行实现时纯内存直填已缓存图标，零磁盘 IO（统一走 IconMemoryCache.Shared）。</summary>
    internal bool TryAssignCachedIcon(LibraryRow row)
    {
        if (row.IsGroup || row.Icon is not null) return row.Icon is not null;
        var key = row.IconKey;
        if (string.IsNullOrEmpty(key)) return false;
        if (!TryGetCachedIcon(key, out var cached)) return false;
        row.Icon = cached;
        _rowsWithAssignedIcon.Add(row);
        return true;
    }

    private static bool TryGetCachedIcon(string key, out object image)
    {
        if (Services.Imaging.IconImageLoader.TryGetCached(Services.AppPaths.DataDirectory, key, out var bmp) && bmp is not null)
        {
            image = bmp;
            return true;
        }
        image = null!;
        return false;
    }

    internal void PutCachedIcon(string key, object image)
    {
        if (image is System.Windows.Media.Imaging.BitmapSource bmp)
            Services.Imaging.IconImageLoader.PutCached(Services.AppPaths.DataDirectory, key, bmp);
    }

    /// <summary>P3-25：释放离开可视窗口（含前后缓冲）的行对象 Icon 引用，避免 100k 行滚完后行对象长期锁死位图内存。</summary>
    private void ReleaseIconsOutsideWindow(int windowStart, int windowEnd)
    {
        if (_rowsWithAssignedIcon.Count == 0) return;
        var keepStart = windowStart - IconRetainMarginRows;
        var keepEnd = windowEnd + IconRetainMarginRows;
        _staleIconRowsScratch.Clear();
        foreach (var row in _rowsWithAssignedIcon)
        {
            var idx = _libraryRows.IndexOf(row);
            if (idx < keepStart || idx > keepEnd)
                _staleIconRowsScratch.Add(row);
        }
        for (var i = 0; i < _staleIconRowsScratch.Count; i++)
        {
            var row = _staleIconRowsScratch[i];
            row.Icon = null;
            _rowsWithAssignedIcon.Remove(row);
        }
        _staleIconRowsScratch.Clear();
    }

    private void ApplyIcon((LibraryRow Row, string? Key, object? Image) payload)
    {
        // 等待期间行的图标键可能变了（重解析换了图标）：只有"调度时那版键"仍然有效才赋值，
        // 否则会把旧图写回去、并让新图因去重永远不加载（审核 P2-3）
        if (!payload.Row.HasIconKey(payload.Key)) return;
        payload.Row.Icon = payload.Image;
        if (payload.Image is not null)
            _rowsWithAssignedIcon.Add(payload.Row);
        else
            _rowsWithAssignedIcon.Remove(payload.Row);
    }

    /// <summary>包一层登记：扫描任务存入 <see cref="_activeScanTask"/>，关窗时统一等待（审核 P1-4/P1-5）。</summary>
    private Task RunScanTrackedAsync(bool isStartupScan = false, bool isBackgroundStartupScan = false)
    {
        var task = ScanIpasAsync(isStartupScan, isBackgroundStartupScan);
        _activeScanTask = task;
        return task;
    }

    /// <summary>
    /// 手动"快速刷新"：走同一条增量扫描——按文件身份/路径 + 大小/mtime 对账，
    /// 没变的包直接复用库里的解析结果，只解析新增/变化的包。连点只跑一轮。
    /// </summary>
    internal Task ManualScanAsync() => RunManualScanAsync(forceReparse: false, label: "快速刷新");

    /// <summary>
    /// 全量重扫：与快速刷新走同一条扫描，但解析阶段**连 Ok 行也重解析**（`ScanOptions.ForceReparse`），
    /// 用来补旧版本入库、深字段为空的行。同样受手动扫描互斥约束（连点只跑一轮）。
    /// </summary>
    private Task ManualRescanAllAsync() => RunManualScanAsync(forceReparse: true, label: "全量重扫");

    private async Task RunManualScanAsync(bool forceReparse, string label)
    {
        if (_shuttingDown || _lifetimeCts.IsCancellationRequested) return;
        if (Interlocked.CompareExchange(ref _manualScanRunning, 1, 0) == 1)
        {
            ReportStatus(Strings.Main_Status_ScanBusyWait, recordHistory: false);
            return;
        }
        RunOnUi(System.Windows.Input.CommandManager.InvalidateRequerySuggested);

        try
        {
            _forceReparseForNextScan = forceReparse;   // 只作用于本次扫描，ScanIpasAsync 读完即复位
            AppendLog(forceReparse
                ? "全量重扫：开始（所有在位文件重新解析，耗时较长）…"
                : "手动刷新：开始增量扫描…", LogKind.Start);
            await RunScanTrackedAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            AppendLog(label + "：已取消", LogKind.End);
        }
        catch (Exception ex)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_ScanFailedFormat), ex.GetType().Name + ": " + ex.Message),
                logMessage: label + "未完成：" + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            // 用完立刻复位：下一次自动/快速扫描必须回到"只解析 Pending/Failed"
            _forceReparseForNextScan = false;
            Volatile.Write(ref _manualScanRunning, 0);
            RunOnUi(System.Windows.Input.CommandManager.InvalidateRequerySuggested);
        }
    }

    /// <summary>把库里的全部行并进网格（M4-b2）：按 `Packages.Id` 复用行对象、原地更新，不整表重建（硬约束 #8）。</summary>
    /// <summary>取消正在进行的索引预热（新一轮扫描开始 / 数据要变时调用）。</summary>
    private void CancelIndexPrefetch()
    {
        var cts = _indexPrefetchCts;
        _indexPrefetchCts = null;
        if (cts is null) return;
        try { cts.Cancel(); } catch { /* 取消失败不影响 */ }
        cts.Dispose();
    }

    private sealed record PrefetchResult(
        Dictionary<(LibrarySortField Field, bool Descending), int[]> Indexes, long Version, long ElapsedMs);

    /// <summary>
    /// 后台预热"全字段 × 两方向"的排序索引（不占 UI 线程；扫描完成且数据变化/无有效索引时调用）。
    /// 不新增启动图：主窗口立即显示，索引在后台建，建完点列头即走快路径。
    /// </summary>
    private void StartIndexPrefetch()
    {
        if (_shuttingDown) return;
        CancelIndexPrefetch();
        var (rows, version) = _libraryView.SnapshotForPrefetch();
        if (rows.Count == 0) return;

        var cts = new CancellationTokenSource();
        _indexPrefetchCts = cts;
        var token = cts.Token;
        var progress = new Progress<PrefetchResult>(result =>
        {
            if (token.IsCancellationRequested) return;
            _libraryView.ApplyPrefetch(result.Indexes, result.Version);
            LibraryPrefetchCompleted?.Invoke();
            AppendLog(
                $"排序索引预热完成：{LibraryView.PrefetchFieldCount} 字段 × 2 方向 / {rows.Count} 行，用时 {result.ElapsedMs} ms",
                LogKind.Detail);
        });

        _ = SafeFireAndForget.Run(() => Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            var indexes = LibraryView.BuildPrefetchIndexes(rows, token);
            sw.Stop();
            ((IProgress<PrefetchResult>)progress).Report(
                new PrefetchResult(indexes, version, (long)sw.Elapsed.TotalMilliseconds));
        }, token), "预热排序索引");
    }

    private Task SyncLibraryAsync(List<PackageRow> rows)
        => SyncLibraryCoreAsync(rows, showOperatingOverlay: true, allowReplacePreview: false);

    /// <summary>A2 增量合并同步：仅合并变更行并后台无遮罩刷新，避免 100k 库全表重载。</summary>
    internal async Task SyncLibraryDeltaAsync(IReadOnlyList<PackageRow> upserted, IReadOnlyCollection<long>? deletedIds = null)
    {
        _rootDisplayDirty = true;
        _libraryView.ApplyDelta(upserted, deletedIds);
        RecountMultiSelected();
        _missingIcons.Clear();
        NotifyMultiSelectionChanged();
        await ReloadGroupsAsync(_libraryView.AllFiles.ToList(), rebuild: false).ConfigureAwait(true);

        if (_uiTimer is not null &&
            SynchronizationContext.Current is not null &&
            _libraryView.AllFilesCount > InteractiveOverlayThreshold &&
            !_shuttingDown)
        {
            _libraryRefreshThrottleTimer?.Dispose();
            _libraryRefreshThrottleTimer = null;
            CancelBackgroundLibraryBuild();
            CancellationTokenSource? nextCts = null;
            try { nextCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token); }
            catch (ObjectDisposedException) { return; }
            _libraryBuildCts = nextCts;
            var version = Interlocked.Increment(ref _libraryOperateVersion);
            var queuedTs = Stopwatch.GetTimestamp();
            ApplyRootDisplayToRows();
            var buildInput = _libraryView.CaptureBackgroundBuildInput();
            var multiSelectActive = IsMultiSelectMode && _multiSelectedCount > 0;
            await RunBackgroundLibraryRebuildAsync(
                version, "delta-sync", 0d, queuedTs, buildInput, multiSelectActive, nextCts.Token).ConfigureAwait(true);
            return;
        }

        RefreshLibraryRows(force: true);
    }

    private async Task SyncLibraryCoreAsync(
        List<PackageRow> rows,
        bool showOperatingOverlay,
        bool allowReplacePreview,
        bool preferBackgroundBuild = false)
    {
        _rootDisplayDirty = true;   // 扫描可能带来新行/改路径：根显示要重新下发
        // P1-1 + A1 轻量版：首次大库装载或两阶段全量接管时，把 LibraryRow 批量构造移出 UI 线程，避免 100k 行卡死首屏。
        if ((_libraryView.Rows.Count == 0 || allowReplacePreview) && rows.Count > InteractiveOverlayThreshold)
        {
            var mode = _libraryView.BundleMode;
            var prepared = await Task.Run(
                () => LibraryView.PrepareRowsForEmptyView(rows, mode)).ConfigureAwait(true);
            if (!_libraryView.TryAdoptPreparedRows(prepared, rows, allowReplacePreview))
            {
                _libraryView.ReplaceAll(rows);
            }
        }
        else
        {
            _libraryView.ReplaceAll(rows);
        }

        RecountMultiSelected();
        _missingIcons.Clear();      // 扫描可能刚写出新图标 → 负缓存作废（进度 §5.2 第 8 条）
        NotifyMultiSelectionChanged();
        await ReloadGroupsAsync(_libraryView.AllFiles.ToList(), rebuild: false).ConfigureAwait(true);

        // P2-4：大库首刷（以及阶段 1 首屏加载）走后台构建 + 版本守卫，避免同步 Build 占用主线程 100–300 ms。
        if (_uiTimer is not null &&
            SynchronizationContext.Current is not null &&
            (preferBackgroundBuild || _libraryView.AllFilesCount > InteractiveOverlayThreshold) &&
            !_shuttingDown)
        {
            _libraryRefreshThrottleTimer?.Dispose();
            _libraryRefreshThrottleTimer = null;
            CancelBackgroundLibraryBuild();
            CancellationTokenSource? nextCts = null;
            try
            {
                nextCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            _libraryBuildCts = nextCts;
            var version = Interlocked.Increment(ref _libraryOperateVersion);
            var queuedTs = Stopwatch.GetTimestamp();
            ApplyRootDisplayToRows();
            var buildInput = _libraryView.CaptureBackgroundBuildInput();
            var multiSelectActive = IsMultiSelectMode && _multiSelectedCount > 0;
            if (showOperatingOverlay)
                IsOperatingLibrary = true;
            await RunBackgroundLibraryRebuildAsync(
                version, "sync", 0d, queuedTs, buildInput, multiSelectActive, nextCts.Token,
                progressiveTakeover: allowReplacePreview).ConfigureAwait(true);
            return;
        }

        RefreshLibraryRows(force: true);
    }

    // ── 队列事件 → 界面（UI 线程） ────────────────────────────────────────────

    // 2026-11-07：回读完成后的空间预演日志（只提示、不改队列）。
    private readonly ConcurrentDictionary<string, byte> _spaceProjectionRunning = new();
    private readonly ConcurrentDictionary<string, (long Version, string Key)> _spaceWarnings = new(StringComparer.Ordinal);

    private void OnQueueEvent(QueueEvent e)
    {
        var device = Devices.FirstOrDefault(d =>
            string.Equals(d.Device.Udid, e.Udid, StringComparison.Ordinal));

        switch (e)
        {
            case JobStatusEvent j:
                if (j.Status == QueueStatus.Done)
                {
                    // 2026-11-02 用户定：队列**安装成功** → 记一条绿色（临时，只存内存、按设备分开记，刷新即清）
                    // 2026-11-03 审查 A4/B3 修复：**卸载成功要清掉该包绿**（含"装完自动卸载"的临时条目）
                    if (j.Kind == JobKind.Uninstall) _successMarks.Clear(j.Udid, j.BundleId);
                    else RecordInstallSuccess(j);
                }
                device?.Apply(j);
                // 2026-11-21 用户定：状态变化不重排；完成的任务留在原位置变绿。
                if (j.Status == QueueStatus.Done && device is not null)
                    _ = SafeFireAndForget.Run(() => RefreshDeviceDetailAsync(device.Device), "刷新完成后容量");
                break;
            case JobProgressEvent p:
                device?.Apply(p);
                break;
            case JobInstallProgressEvent ip:
                device?.Apply(ip);
                break;
            case DeviceRunStateEvent r:
                device?.Apply(r);
                UpdatePollTimerInterval();
                break;
            case JobAddedEvent added:
                device?.AddJob(added.Item);
                device?.ReorderJobs();
                break;
            case JobRemovedEvent removed:
                device?.RemoveJob(removed.JobId);
                break;
            case InstalledAppsEvent i:
                device?.Apply(i);
                _ = SafeFireAndForget.Run(() => RunSpaceProjectionAfterReadbackAsync(i.Udid), "空间预检");
                if (device is not null && ReferenceEquals(device, SelectedDevice) && _isDeviceAppsMode)
                    _ = SafeFireAndForget.Run(RefreshDeviceAppsAsync, "刷新设备应用");
                break;
        }

        // 行状态标记跟随队列/回读变化（2026-11-01）
        if (_isDeviceAppsMode && e is not JobProgressEvent and not JobInstallProgressEvent &&
            device is not null && ReferenceEquals(device, SelectedDevice))
            RefreshDeviceAppsMarkers();
        if (device is not null && ReferenceEquals(device, SelectedDevice)) ScheduleRefreshLibraryMarkers();
    }

    /// <summary>
    /// 每次回读完成后做一次队列空间预演（2026-11-07 用户定）：只写日志提示，不改队列。
    /// 用队列版本 + 装不下任务集合去重；完全相同不重复写。
    /// </summary>
    private async Task RunSpaceProjectionAfterReadbackAsync(string udid)
    {
        if (_shuttingDown) return;
        if (!_spaceProjectionRunning.TryAdd(udid, 0)) return;

        try
        {
            // 强制安装明确跳过空间检查：不参与回读后的空间预演，也不产生“装不下”提示。
            var snapshot = _queue.Snapshot(udid).Where(x => !x.ForceInstall).ToList();
            var hasInstall = snapshot.Any(x => x.Kind == JobKind.Install &&
                                               !x.Status.IsFinished() &&
                                               !x.Status.IsInFlight());
            if (!hasInstall)
            {
                _spaceWarnings.TryRemove(udid, out _);
                return;
            }

            DiskUsage usage;
            try
            {
                usage = await _cli.QueryDiskUsageAsync(udid, _lifetimeCts.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException) when (_shuttingDown || _lifetimeCts.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                AppendLog($"空间预演查询失败：{ex.GetType().Name}: {ex.Message}", LogKind.Detail,
                    Devices.FirstOrDefault(d => string.Equals(d.Device.Udid, udid, StringComparison.Ordinal))?.Device);
                return;
            }

            if (_shuttingDown) return;   // await 之后复核，避免关窗后写日志
            if (!usage.Ok)
            {
                _spaceWarnings.TryRemove(udid, out _);
                return;
            }

            // 回读已经拿到一份新鲜容量：顺手回写 Device.Space，别把现成数据丢掉（审查 P2-1）。
            var queueDevice = Devices.FirstOrDefault(d =>
                string.Equals(d.Device.Udid, udid, StringComparison.Ordinal));
            queueDevice?.Device.SetSpace(usage);

            var projection = QueueSpaceProjectionCalculator.Check(usage.FreeBytes, snapshot);
            if (projection.CannotFit.Count == 0)
            {
                _spaceWarnings.TryRemove(udid, out _);
                return;
            }

            var version = _queue.Version;
            var key = string.Join(",", projection.CannotFit
                .Select(x => x.Id.ToString("N"))
                .OrderBy(x => x, StringComparer.Ordinal));
            if (_spaceWarnings.TryGetValue(udid, out var last) && last.Version == version && last.Key == key)
                return;

            if (_shuttingDown) return;   // 关窗后不再写日志
            _spaceWarnings[udid] = (version, key);
            var names = string.Join("、", projection.CannotFit.Select(x =>
                x.Kind == JobKind.Install ? Path.GetFileName(x.FilePath ?? x.BundleId) : x.BundleId));
            AppendLog(
                $"空间预检：当前可用 {QueueService.FormatBytes(usage.FreeBytes)}；按队列顺序以下任务装不下：{names}。" +
                "请腾出空间后继续。队列未做更改。",
                LogKind.Error,
                queueDevice?.Device);
        }
        catch (OperationCanceledException)
        {
            // 关窗/取消：正常收尾。
        }
        finally
        {
            _spaceProjectionRunning.TryRemove(udid, out _);
        }
    }

    /// <summary>
    /// 记一条「这台设备装成功了这个包」（绿色提示的唯一来源，2026-11-02 用户定）：
    /// 身份 = BundleId + 入队版本（与 ✓ 的精确匹配同口径）；只有安装任务算，卸载成功不染绿。
    /// </summary>
    private void RecordInstallSuccess(JobStatusEvent e)
    {
        if (e.Kind == JobKind.Uninstall) return;

        // 审查 A4：自动卸载的临时条目不在队列里，不能只靠队列查；事件里已带 BundleId/Kind
        _queue.TryGetItem(e.Udid, e.JobId, out var item);
        if (item is not null && item.Kind != JobKind.Install) return;

        var bundleId = item?.BundleId ?? e.BundleId;
        var version = item?.PackageVersion;
        _successMarks.Add(e.Udid, bundleId, version);
    }

    /// <summary>
    /// 重算资料库行状态（2026-11-01；2026-11-02 第二轮修订）：
    /// 行色 = 黄（该包在当前设备队列里）/ 红（在这台设备上安装失败）/ **绿（这台设备上安装成功，临时）** / 无；
    /// ✓ 列 = 设备上装着**同 BundleId + 同版本**（<see cref="InstalledMatcher"/>，刷新不清）。
    /// 组行**复用普通行接口**：状态 = 成员聚合（<see cref="LibraryView.ApplyGroupState"/>），
    /// 绿画在组行图标列、勾画在 ✓ 列；成员行无论组收起与否都要参与聚合（踩坑 C34）。
    /// 10k 行只是内存遍历，不做节流。
    /// </summary>
    /// <summary>合并入口：150 ms 内多次事件只算一次（与列表刷新节流同思路）。</summary>
    private void ScheduleRefreshLibraryMarkers()
    {
        if (_markersTimer is null)
        {
            _markersTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _markersTimer.Tick += (_, _) =>
            {
                _markersTimer!.Stop();
                RefreshLibraryMarkers();
            };
        }

        if (!_markersTimer.IsEnabled) _markersTimer.Start();
    }

    /// <param name="updateInstalled">
    /// 是否重算 ✓（默认 true）。「刷新」传 false —— 用户口径是"清标记、**勾保留**"，
    /// 且回读未到时重算会把勾全清掉。
    /// </param>
    private void RefreshLibraryMarkers(bool updateInstalled = true)
    {
        var perfTotal = PerfProbe ? Stopwatch.StartNew() : null;
        var queueVm = SelectedDevice;
        if (queueVm is null || _libraryRows.Count == 0) return;

        var udid = queueVm.Device.Udid;
        var snapshot = _queue.Snapshot(udid);
        var installed = queueVm.InstalledApps;

        // C4（2026-11-04）：输入签名没变就直接跳过（进度事件只改百分比、不改状态 → 不再全表重算）。
        var markerSignature = MarkerSignature(udid, snapshot, installed, updateInstalled);
        if (string.Equals(markerSignature, _lastMarkerSignature, StringComparison.Ordinal) &&
            updateInstalled == _lastMarkerUpdateInstalled)
        {
            PerfProbeLog("markers skip");
            return;
        }

        _lastMarkerSignature = markerSignature;
        _lastMarkerUpdateInstalled = updateInstalled;

        // 同一 BundleId 只有一个队列行；操作状态按 (UDID, BundleId) 解析。
        var jobsByBundle = new Dictionary<string, QueueItem>(StringComparer.OrdinalIgnoreCase);
        var visualByBundle = new Dictionary<string, OperationVisual>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in snapshot)
        {
            if (string.IsNullOrWhiteSpace(item.BundleId)) continue;
            jobsByBundle[item.BundleId] = item;
            visualByBundle[item.BundleId] = OperationVisuals.Resolve(item.Kind, item.Status);
        }

        // 安装任务按“包身份”（名称 + BundleId + 版本 + 大小）合并；用任务路径找到身份后，
        // 把同身份的所有包行一起染色，而不是只染路径命中的那一行。
        var identityVisual = new Dictionary<string, OperationVisual>(StringComparer.Ordinal);
        foreach (var row in _libraryView.AllFiles)
        {
            if (!jobsByBundle.TryGetValue(row.BundleId, out var item) || item.Kind != JobKind.Install) continue;
            if (string.IsNullOrWhiteSpace(item.PackageKey)) continue;
            if (!string.Equals(item.PackageKey, row.FilePath, StringComparison.OrdinalIgnoreCase)) continue;
            identityVisual[PackageIdentity(row)] = visualByBundle[row.BundleId];
        }

        var installedLookup = InstalledAppSet.ToLookup(installed);

        // 普通行：**遍历全部文件行**（含被搜索过滤 / 组收起后不在网格里的成员）。
        foreach (var row in _libraryView.AllFiles)
        {
            InstalledMatchKind? matchKind = null;
            if (updateInstalled)
            {
                matchKind = InstalledMatcher.Classify(
                    installedLookup, row.BundleId, row.PackageVersionForQueue, row.Name);
                row.InstalledState = matchKind.Value switch
                {
                    InstalledMatchKind.SameVersion => LibraryInstalledState.Yes,
                    InstalledMatchKind.OtherVersion => LibraryInstalledState.OtherVersion,
                    _ => LibraryInstalledState.None,
                };
            }

            var visual = OperationVisual.None;
            if (jobsByBundle.TryGetValue(row.BundleId, out var item))
            {
                var candidate = visualByBundle[row.BundleId];
                if (candidate != OperationVisual.None)
                {
                    if (item.Kind == JobKind.Install)
                    {
                        // 安装：优先精确路径；否则按包身份共享颜色
                        if (string.Equals(item.PackageKey, row.FilePath, StringComparison.OrdinalIgnoreCase) ||
                            identityVisual.ContainsKey(PackageIdentity(row)))
                            visual = candidate;
                    }
                    else if (item.Status == QueueStatus.Done)
                    {
                        // 卸载完成：设备回读已没有该 App，按 BundleId 把资料库里的行标成功；
                        // 若回读仍能匹配到实际安装版本，则只标匹配行（下面分支覆盖）。
                        visual = candidate;
                    }
                    else
                    {
                        // 卸载中/失败：只给当前设备实际安装版本的行染色（名称 + BundleId + 版本，大小不参与）。
                        matchKind ??= InstalledMatcher.Classify(
                            installedLookup, row.BundleId, row.PackageVersionForQueue, row.Name);
                        if (matchKind.Value == InstalledMatchKind.SameVersion)
                            visual = candidate;
                    }
                }
            }

            // 本次安装成功（队列已清但内存成功标记还在）仍然整行绿。
            if (visual == OperationVisual.None &&
                _successMarks.Contains(udid, row.BundleId, row.PackageVersionForQueue))
                visual = OperationVisual.Succeeded;

            row.Visual = visual;
            row.Marker = visual switch
            {
                OperationVisual.Failed => LibraryMarker.Failed,
                OperationVisual.Succeeded => LibraryMarker.Installed,
                OperationVisual.None => LibraryMarker.None,
                _ => LibraryMarker.Queued,
            };
        }

        // 组行：勾列 = 任一成员匹配已安装；icon 列只按匹配已安装版本的成员取操作状态。
        foreach (var row in _libraryRows)
        {
            if (!row.IsGroup) continue;
            var members = _libraryView.GroupMembers(row.GroupBundleId);
            LibraryView.ApplyGroupState(row, members);

            row.Visual = OperationVisual.None;
            var hasInstalledMember = members.Any(m => m.InstalledState == LibraryInstalledState.Yes);
            row.GroupVisual = hasInstalledMember &&
                              visualByBundle.TryGetValue(row.GroupBundleId, out var groupVisual)
                ? groupVisual
                : OperationVisual.None;
        }

        perfTotal?.Stop();
        PerfProbeLog($"markers rows={_libraryRows.Count} ms={(perfTotal?.Elapsed.TotalMilliseconds ?? 0):F2}");
    }

    /// <summary>资料库包身份：名称 + BundleId + 版本 + 大小（2026-11-06 用户定）。</summary>
    private static string PackageIdentity(LibraryRow row)
        => row.Name + "\u001F" + row.BundleId + "\u001F" + row.PackageVersionForQueue + "\u001F"
           + row.FileSize.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// 标记重算输入签名（C4）：设备 + 队列状态/Kind/Key + 已装列表引用 + 绿色版本 + 行数据版本 + 是否重算勾。
    /// 只用于"这轮和上轮完全一样就跳过"，不决定具体行状态（状态仍由下面全量重算得出）。
    /// </summary>
    private string MarkerSignature(
        string udid, IReadOnlyList<QueueItem> snapshot, IReadOnlyList<InstalledApp>? installed, bool updateInstalled)
    {
        var sb = new System.Text.StringBuilder(256);
        sb.Append(udid).Append('|').Append(updateInstalled ? '1' : '0').Append('|')
            .Append(_libraryView.DataVersion).Append('|').Append(_successMarks.Version).Append('|');
        foreach (var item in snapshot)
        {
            sb.Append(item.Id).Append(':').Append((int)item.Status).Append(':').Append((int)item.Kind)
                .Append(':').Append(item.PackageKey).Append(':').Append(item.BundleId).Append(';');
        }

        sb.Append('|').Append(installed is null ? "null" : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(installed).ToString(System.Globalization.CultureInfo.InvariantCulture))
            .Append(',').Append(installed?.Count ?? 0);
        return sb.ToString();
    }

    // ── 设置（2026-11-02 用户定：设置窗口，docs/01 §2.4 / docs/09 §3.2）──────────

    /// <summary>设置窗口是否已打开（防重复开窗）。</summary>
    public bool TryBeginOpenSettings()
    {
        if (_settingsWindowOpen) return false;
        _settingsWindowOpen = true;
        return true;
    }

    public void EndOpenSettings() => _settingsWindowOpen = false;

    /// <summary>窗口用的设置快照（布局两项由窗口从 MainWindow 补上）。</summary>
    public SettingsDraft CaptureSettings() => new()
    {
        RowHeight = _libraryRowHeight,
        Sort = new LibrarySort(_libraryView.Sort.Field, _libraryView.Sort.Descending),
        Scope = SettingsDraft.CloneScope(_searchScope),
        MatchMode = _searchMatchMode,
        SearchDebounceRows = _searchDebounceRowThreshold,
        SearchDebounceMs = (int)_searchDebounce.TotalMilliseconds,
        DeviceFamilyRetinaText = _deviceFamilyRetinaText,
        BundleDisplayMode = _libraryView.BundleMode,
        ShowMissingFiles = _showMissingFiles,
        ScanBatchSize = _scanBatchSize,
        SkipStartupScan = _skipStartupScan,
        StartupSkippedRoots = new HashSet<string>(_startupSkippedRoots, StringComparer.OrdinalIgnoreCase),
        ChangesSkippedRoots = new HashSet<string>(_changesSkippedRoots, StringComparer.OrdinalIgnoreCase),
        HiddenLibraryRoots = new HashSet<string>(_hiddenLibraryRoots, StringComparer.OrdinalIgnoreCase),
        IconCacheMaxMb = _iconCacheMaxMb,
        IconMemoryCacheMaxMb = _iconMemoryCacheMaxMb,
        IconMatchDisplayScale = _iconMatchDisplayScale,
        IconDownscaleCache = _iconDownscaleCache,
        IconLoadWhileDragging = _iconLoadWhileDragging,
        IconBucketRound = 16,
        LogToFile = _logToFile,
        LogDetailMode = _logMode == LogMode.Detail,
        LogHidden = false,          // 由设置窗口用 MainWindow 当前值覆盖
        LogOverlayWidth = 420,      // 同上
        UiLanguage = _uiLanguage,
        Theme = _themeConfig.Normalize(),
        PollSeconds = _devicePollSeconds,
        AutoResume = _autoResume,
        ReconnectStableSeconds = _reconnectStableSeconds,
        AutoRetryAttempts = _autoRetryAttempts,
        DeviceFields = DeviceInfo.Fields.ToList(),
        QueueColumns = _queueColumnSettings.ToList(),
        AllowOutsideProgramDirWrite = _allowOutsideProgramDirWrite,
    };

    /// <summary>设置窗口显示用：排序/搜索范围显示“已保存的默认值”，其余仍是当前状态。</summary>
    public SettingsDraft CaptureDefaultSettings()
    {
        var draft = CaptureSettings();
        draft.Sort = new LibrarySort(_defaultSort.Field, _defaultSort.Descending);
        draft.Scope = SettingsDraft.CloneScope(_defaultScope);
        return draft;
    }

    /// <summary>当前设备轮询秒数（设置窗口读）。</summary>
    public int DevicePollSeconds => _devicePollSeconds;

    /// <summary>
    /// 应用设置（2026-11-02 用户定）：`persist=false` 只做**预览**，`true` 同时写库。
    /// 布局两项（日志显示/浮层宽度）由设置窗口直接作用到 MainWindow，不在这里处理。
    /// </summary>
    public void ApplySettings(SettingsDraft draft, bool persist)
    {
        ArgumentNullException.ThrowIfNull(draft);

        // ① 行高（图标尺寸=行高，视图那边跟着变）
        // 注意：设置窗口是"先预览（persist=false）后应用（persist=true）"，预览已经改过内存值；
        // 因此 persist 时必须**无条件写键**，不能只在"和内存不同"时写（否则预览过的值永远落不了库）。
        var rowHeight = LibraryPrefs.ClampRowHeight(draft.RowHeight);
        if (Math.Abs(_libraryRowHeight - rowHeight) > 0.01)
        {
            _libraryRowHeight = rowHeight;
            OnPropertyChanged(nameof(LibraryRowHeight));
        }
        if (persist) SaveSetting(LibraryPrefs.RowHeightSettingKey, LibraryPrefs.FormatRowHeight(rowHeight));

        // ② 排序：persist 时更新“默认排序”，当前视图同步到该值；预览只改当前视图。
        if (persist)
        {
            _defaultSort = new LibrarySort(draft.Sort.Field, draft.Sort.Descending);
            SaveSetting(LibraryPrefs.SortSettingKey, LibraryPrefs.FormatSort(_defaultSort));
        }
        if (draft.Sort != _libraryView.Sort)
        {
            _libraryView.Sort = new LibrarySort(draft.Sort.Field, draft.Sort.Descending);
            OnPropertyChanged(nameof(LibrarySort));
            RefreshLibraryRows(force: true);
        }

        // ③ 搜索范围 / 匹配方式
        _searchScope.CopyFrom(draft.Scope);
        if (persist)
        {
            _defaultScope = SettingsDraft.CloneScope(_searchScope);
            SaveSetting(LibraryPrefs.SearchScopeSettingKey, _defaultScope.Format());
        }
        if (_searchMatchMode != draft.MatchMode)
        {
            _searchMatchMode = draft.MatchMode;
            OnPropertyChanged(nameof(SearchMatchMode));
            OnPropertyChanged(nameof(SearchMatchModeText));
        }
        _libraryView.Scope = _searchScope;
        _libraryView.MatchMode = _searchMatchMode;
        if (persist)
        {
            // 搜索范围默认值已在上面保存；匹配方式沿用原逻辑
            SaveSetting(LibraryPrefs.SearchModeSettingKey, LibraryPrefs.FormatSearchMode(_searchMatchMode));
        }

        // ③b 搜索防抖（2026-11-04）：行数阈值 / 延迟 ms；预览只改内存，persist 才写库
        var debounceRows = LibraryPrefs.ClampSearchDebounceRows(draft.SearchDebounceRows);
        var debounceMs = LibraryPrefs.ClampSearchDebounceMs(draft.SearchDebounceMs);
        if (_searchDebounceRowThreshold != debounceRows)
            _searchDebounceRowThreshold = debounceRows;
        if ((int)_searchDebounce.TotalMilliseconds != debounceMs)
            _searchDebounce = TimeSpan.FromMilliseconds(debounceMs);
        if (persist)
        {
            // 预览已改过内存值 → persist 时无条件写键（同 ① 行高）
            SaveSetting(LibraryPrefs.SearchDebounceRowsSettingKey,
                debounceRows.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SaveSetting(LibraryPrefs.SearchDebounceMsSettingKey,
                debounceMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        // ③c 设备族 Retina/R 文案（2026-11-05）：预览即改内存并重算，persist 才写库
        if (_deviceFamilyRetinaText != draft.DeviceFamilyRetinaText)
        {
            _deviceFamilyRetinaText = draft.DeviceFamilyRetinaText;
            _libraryView.ReloadDeviceFamilyText(_deviceFamilyRetinaText);
            RefreshLibraryRows(force: true);
        }
        if (persist) SaveSetting(LibraryPrefs.DeviceFamilyRetinaSettingKey,
            _deviceFamilyRetinaText ? "true" : "false");

        // ④ 合并 / 显示缺失 / 兼容过滤（2026-11-02 起持久化）
        LibraryBundleDisplayMode = draft.BundleDisplayMode;
        ShowMissingFiles = draft.ShowMissingFiles;
        if (persist)
        {
            SaveSetting("Grid.MergeSameBundle", FormatBundleMode(draft.BundleDisplayMode));
            SaveSetting("Grid.ShowMissingFiles", draft.ShowMissingFiles ? "true" : "false");
        }

        // ⑤ 扫描 / 图标（要重建扫描器；只改实际变化的值，避免预览时反复重建）
        var scanChanged = false;
        var batch = Math.Clamp(draft.ScanBatchSize, 1, ScanOptions.MaxBatchSize);
        if (_scanBatchSize != batch) { _scanBatchSize = batch; scanChanged = true; }
        _skipStartupScan = draft.SkipStartupScan;
        _startupSkippedRoots = new HashSet<string>(draft.StartupSkippedRoots, StringComparer.OrdinalIgnoreCase);
        _changesSkippedRoots = new HashSet<string>(draft.ChangesSkippedRoots, StringComparer.OrdinalIgnoreCase);
        var hiddenChanged = !_hiddenLibraryRoots.SetEquals(draft.HiddenLibraryRoots);
        _hiddenLibraryRoots = new HashSet<string>(draft.HiddenLibraryRoots, StringComparer.OrdinalIgnoreCase);
        if (hiddenChanged)
        {
            SyncHiddenLibraryRootsToView();
            RefreshLibraryRows(force: true);
        }
        if (persist)
        {
            SaveSetting(ScanOptions.BatchSizeKey, batch.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SaveSetting(SettingsDraft.SkipStartupScanKey, _skipStartupScan ? "true" : "false");
            SaveSetting(ScanRootIncrementalPrefs.StartupSkippedSettingsKey, ScanRootIncrementalPrefs.Format(_startupSkippedRoots));
            SaveSetting(ScanRootIncrementalPrefs.ChangesSkippedSettingsKey, ScanRootIncrementalPrefs.Format(_changesSkippedRoots));
            SaveSetting(ScanRootIncrementalPrefs.HiddenLibrarySettingsKey, ScanRootIncrementalPrefs.Format(_hiddenLibraryRoots));
        }

        var iconChanged = false;
        var cacheMax = Math.Clamp(draft.IconCacheMaxMb, 64, 20480);
        if (_iconCacheMaxMb != cacheMax) { _iconCacheMaxMb = cacheMax; iconChanged = true; }
        var memCacheMax = IconMemoryCache.ClampMaxMb(draft.IconMemoryCacheMaxMb);
        if (_iconMemoryCacheMaxMb != memCacheMax)
        {
            _iconMemoryCacheMaxMb = memCacheMax;
            IconMemoryCache.Shared.SetMaxMegabytes(memCacheMax);
        }
        if (_iconMatchDisplayScale != draft.IconMatchDisplayScale) { _iconMatchDisplayScale = draft.IconMatchDisplayScale; iconChanged = true; }
        if (_iconDownscaleCache != draft.IconDownscaleCache) { _iconDownscaleCache = draft.IconDownscaleCache; iconChanged = true; }
        _iconLoadWhileDragging = draft.IconLoadWhileDragging;
        if (persist)
        {
            SaveSetting(IconCacheOptions.CacheMaxMbKey, cacheMax.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SaveSetting(IconCacheOptions.MemoryCacheMaxMbKey, memCacheMax.ToString(System.Globalization.CultureInfo.InvariantCulture));
            SaveSetting(IconCacheOptions.MatchDisplayScaleKey, _iconMatchDisplayScale ? "true" : "false");
            SaveSetting(IconCacheOptions.DownscaleCacheKey, _iconDownscaleCache ? "true" : "false");
            SaveSetting(IconCacheOptions.LoadWhileDraggingKey, _iconLoadWhileDragging ? "true" : "false");
        }
        if ((scanChanged || iconChanged) && _db is not null) CreateScanner(_db);

        // ⑥ 日志
        ApplyLogToFile(draft.LogToFile, persist);
        SetLogPanelMode(draft.LogDetailMode ? LogMode.Detail : LogMode.Simple, persist);

        // ⑦ 设备：轮询间隔 / 断连自动继续
        var pollSeconds = Math.Clamp(draft.PollSeconds, 1, 10);
        if (_devicePollSeconds != pollSeconds)
        {
            _devicePollSeconds = pollSeconds;
            UpdatePollTimerInterval();
        }
        if (persist) SaveSetting("Device.PollSeconds", pollSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));

        if (_autoResume != draft.AutoResume)
        {
            _autoResume = draft.AutoResume;
        }
        if (persist) SaveSetting("Device.AutoResumeAfterReconnect", _autoResume ? "true" : "false");

        var stableSeconds = Math.Clamp(draft.ReconnectStableSeconds, 1, 10);
        if (_reconnectStableSeconds != stableSeconds)
        {
            _reconnectStableSeconds = stableSeconds;
        }
        if (persist) SaveSetting("Device.ReconnectStableSeconds", stableSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));

        var retryAttempts = Math.Clamp(draft.AutoRetryAttempts, 2, 5);
        if (_autoRetryAttempts != retryAttempts)
        {
            _autoRetryAttempts = retryAttempts;
            _queue.AutoRetryAttempts = retryAttempts;
        }
        if (persist) SaveSetting("Queue.AutoRetryAttempts", retryAttempts.ToString(System.Globalization.CultureInfo.InvariantCulture));

        // ⑧ 设备信息字段（顺序 + 可见性）
        if (!DeviceInfo.Fields.SequenceEqual(draft.DeviceFields))
        {
            DeviceInfo.Fields = draft.DeviceFields.ToList();
            foreach (var device in Devices) device.Device.RefreshInfoLine();
        }
        if (persist) SaveSetting(DeviceInfoFields.SettingsKey, DeviceInfoFields.Serialize(DeviceInfo.Fields));

        // ⑨ 队列行字段（顺序 + 可见性；Display 字符串重新拼）
        if (!_queueColumnSettings.SequenceEqual(draft.QueueColumns))
        {
            _queueColumnSettings = draft.QueueColumns.ToList();
            ApplyQueueColumnsToDevices();
        }
        if (persist) SaveSetting(QueueColumns.SettingsKey, QueueColumns.Serialize(_queueColumnSettings));

        // ⑩ 界面语言与外观主题（主题实时生效，仅 Ui.Language 需重启生效）
        var normalizedLang = UiLanguage.NormalizeSetting(draft.UiLanguage);
        _uiLanguage = normalizedLang;
        if (persist) SaveSetting(UiLanguage.SettingKey, normalizedLang);

        var normalizedTheme = draft.Theme.Normalize();
        _themeConfig = normalizedTheme;
        if (System.Windows.Application.Current is { } app && IdeviceGui.Views.AppTheme.ActiveConfig != normalizedTheme)
            IdeviceGui.Views.AppTheme.ApplyLive(app, normalizedTheme);
        if (persist)
        {
            SaveSetting(IdeviceGui.Views.ThemeConfig.StyleKey, normalizedTheme.Style);
            SaveSetting(IdeviceGui.Views.ThemeConfig.ColorModeKey, normalizedTheme.ColorMode);
            SaveSetting(IdeviceGui.Views.ThemeConfig.MicaKey, normalizedTheme.MicaEnabled ? "true" : "false");
            SaveSetting(IdeviceGui.Views.ThemeConfig.ClickSpringKey, normalizedTheme.ClickSpringEnabled ? "true" : "false");
        }

        // ⑪ 安全（docs/12 §3.4.2）：允许程序在程序目录外写入（默认 false）
        _allowOutsideProgramDirWrite = draft.AllowOutsideProgramDirWrite;
        if (persist) SaveSetting(SettingsDraft.AllowOutsideProgramDirWriteKey, _allowOutsideProgramDirWrite ? "true" : "false");
    }

    /// <summary>A11：异步统计磁盘图标库总占用与可回收无引用条目（不阻塞 UI 线程）。</summary>
    internal Task<IconCachePaths.DiskCacheStats> MeasureIconDiskStatsAsync()
    {
        var db = _db;
        var dataDir = AppPaths.DataDirectory;
        return Task.Run(() =>
        {
            var refs = db is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : PackageStore.LoadLiveIconKeys(db);
            return IconCachePaths.GetDiskStats(dataDir, refs);
        });
    }

    /// <summary>A11：手动淘汰全部未引用磁盘图标并写日志，在用 IconKey 保持有效。</summary>
    internal async Task<IconCachePaths.ManualEvictResult> EvictUnreferencedIconsAsync()
    {
        var db = _db;
        var dataDir = AppPaths.DataDirectory;
        var result = await Task.Run(() =>
        {
            var refs = db is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : PackageStore.LoadLiveIconKeys(db);
            return IconCachePaths.ManualEvictUnreferenced(dataDir, refs);
        }).ConfigureAwait(true);

        AppendLog(
            $"手动淘汰未引用图标：删除 {result.RemovedCount} 条，释放 {result.FreedBytes / 1024.0 / 1024.0:F1} MB，" +
            $"保留 {result.RemainingCount} 条（{result.RemainingBytes / 1024.0 / 1024.0:F1} MB）",
            LogKind.End);
        return result;
    }

    private void ApplyLogToFile(bool enabled, bool persist)
    {
        if (_logToFile != enabled)
        {
            _logToFile = enabled;
            try { _fileLog?.Dispose(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
            _fileLog = new FileLog(AppPaths.LogsDirectory, enabled);
            AppendLog(enabled ? "已打开文件日志：logs\\app.log" : "已关闭文件日志（crash.log 仍写）", LogKind.Detail);
        }
        if (persist) SaveSetting(SettingsStore.LogToFile, enabled ? "true" : "false");
    }

    private void SetLogPanelMode(LogMode mode, bool persist)
    {
        if (_logMode != mode)
        {
            _logMode = mode;
            OnPropertyChanged(nameof(LogModeButtonText));
            RebuildLogLines();
        }
        if (persist) SaveSetting(SettingsStore.LogPanelMode, LogFilter.ToSettingValue(mode));
    }

    /// <summary>设置窗口「扫描」分组的根列表：显示名 + 该根当前的包数（只统计库里的行）。</summary>
    public IReadOnlyList<(ScanRootRow Row, string Label, int Packages)> ScanRootEntries()
    {
        var counts = new Dictionary<long, int>();
        foreach (var row in _libraryView.AllFiles)
        {
            if (row.ScanRootId == 0) continue;
            counts[row.ScanRootId] = counts.GetValueOrDefault(row.ScanRootId) + 1;
        }

        var list = new List<(ScanRootRow, string, int)>(_scanRoots.Count);
        foreach (var root in _scanRoots)
            list.Add((root, LabelFor(root), counts.GetValueOrDefault(root.Id)));
        return list;
    }

    /// <summary>获取扫描根变更互斥并安全停稳在跑扫描：真实扫描主动触发「保存更改并中止」，纯测试占位任务只等待完成。</summary>
    private async Task<bool> AcquireScanRootMutationSlotAsync()
    {
        while (Interlocked.CompareExchange(ref _manualScanRunning, 1, 0) == 1)
        {
            if (_shuttingDown || _lifetimeCts.IsCancellationRequested)
                return false;
            if (_isScanningLibrary) RequestStopAndSaveScan();
            await Task.Delay(50).ConfigureAwait(true);
        }

        if (_isScanningLibrary) RequestStopAndSaveScan();
        if (await WaitForActiveScanToFinishAsync().ConfigureAwait(true) &&
            !_shuttingDown && !_lifetimeCts.IsCancellationRequested)
        {
            RunOnUi(System.Windows.Input.CommandManager.InvalidateRequerySuggested);
            return true;
        }

        Volatile.Write(ref _manualScanRunning, 0);
        RunOnUi(System.Windows.Input.CommandManager.InvalidateRequerySuggested);
        return false;
    }

    /// <summary>添加扫描根（设置窗口 / 工具栏共用）：停稳旧扫描 → 写库并立即返回刷新列表 → 后台增量扫描。</summary>
    public async Task<(bool Ok, string? Error)> AddScanRootAsync(string path)
    {
        if (_db is null || _scanner is null) return (false, Strings.Settings_Scan_DbNotReady);
        if (!await AcquireScanRootMutationSlotAsync().ConfigureAwait(true))
            return (false, Strings.Settings_Scan_DbNotReady);

        var triggerBackgroundScan = false;
        try
        {
            var (row, error) = await Task.Run(() =>
            {
                var res = ScanRootStore.Add(_db, path);
                if (res.Row is not null) SettingsStore.SetString(_db, RootsInitializedSettingKey, "true");
                return res;
            });
            if (row is null) return (false, error ?? Strings.Settings_Scan_UnknownError);

            _scanRoots.Clear();
            var rows = await Task.Run(() => ScanRootStore.List(_db));
            _scanRoots.AddRange(rows.Where(r => r.Enabled));
            _rootNumbers = await Task.Run(() => ScanRootNumbers.Ensure(_db, _scanRoots));
            RebuildRootDisplay();

            var label = LabelFor(row);
            AppendLog($"已添加扫描目录 {label}：{row.Path}，后台增量扫描中…", LogKind.End);
            ApplySettingsPreviewRefresh();
            triggerBackgroundScan = true;
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            Volatile.Write(ref _manualScanRunning, 0);
            if (triggerBackgroundScan)
                _ = SafeFireAndForget.Run(ScanAfterRootChangeAsync, "添加扫描根后扫描");
        }
    }

    /// <summary>删除扫描根（设置窗口用）：停稳旧扫描 → 删根 + 删包行并立即刷新列表 → 后台增量刷新。</summary>
    public async Task<(bool Ok, string? Error)> DeleteScanRootAsync(ScanRootRow root)
    {
        if (_db is null || _scanner is null) return (false, Strings.Settings_Scan_DbNotReady);
        if (!await AcquireScanRootMutationSlotAsync().ConfigureAwait(true))
            return (false, Strings.Settings_Scan_DbNotReady);

        var triggerBackgroundRescan = false;
        try
        {
            var removed = await Task.Run(() =>
            {
                var count = ScanRootStore.Delete(_db, root.Id);
                ScanRootNumbers.Remove(_db, root.Path);
                ScanRootIncrementalPrefs.Remove(_db, root.Path);
                SettingsStore.SetString(_db, RootsInitializedSettingKey, "true");
                return count;
            });
            var normalizedRoot = ScanRootNumbers.Normalize(root.Path);
            _startupSkippedRoots.Remove(normalizedRoot);
            _changesSkippedRoots.Remove(normalizedRoot);
            _hiddenLibraryRoots.Remove(normalizedRoot);

            // 重读根列表：**删到 0 个根也不补默认目录**（删完就是没有根）
            _scanRoots.Clear();
            var rows = await Task.Run(() => ScanRootStore.List(_db));
            _scanRoots.AddRange(rows.Where(r => r.Enabled));
            _rootNumbers = await Task.Run(() => ScanRootNumbers.Ensure(_db, _scanRoots));
            RebuildRootDisplay();
            ApplySettingsPreviewRefresh();

            if (_scanRoots.Count > 0)
            {
                AppendLog($"已删除扫描目录 {root.Path}（同时移除该根下 {removed} 个包行），后台增量刷新中…", LogKind.End);
                triggerBackgroundRescan = true;
            }
            else
            {
                var remainingPackages = await Task.Run(() => PackageStore.LoadAllForLibrary(_db));
                await SyncLibraryAsync(remainingPackages);
                AppendLog($"已删除扫描目录 {root.Path}（同时移除该根下 {removed} 个包行；当前无扫描目录）", LogKind.End);
            }
            return (true, null);
        }
        catch (Exception ex)
        {
            return (false, ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            Volatile.Write(ref _manualScanRunning, 0);
            if (triggerBackgroundRescan)
                _ = SafeFireAndForget.Run(ScanAfterRootChangeAsync, "删除扫描根后刷新");
        }
    }

    private async Task<bool> WaitForActiveScanToFinishAsync()
    {
        var deadline = Environment.TickCount64 + 30_000;
        while (!_shuttingDown && !_lifetimeCts.IsCancellationRequested && Environment.TickCount64 < deadline)
        {
            var running = _activeScanTask;
            if (running is null || running.IsCompleted) return true;
            try { await running.ConfigureAwait(true); } catch { /* 旧扫描失败不影响后续动作 */ }
        }
        return _activeScanTask is not { IsCompleted: false };
    }

    /// <summary>
    /// 扫描根增删后的扫描入口（审查 N3，2026-11-03）：先等正在跑的扫描收尾（避免"刚删根、旧扫描还在写该根"→ FK 违约），
    /// 再走与手动刷新同一套互斥 + <see cref="RunScanTrackedAsync"/>（登记关窗链）。
    /// </summary>
    private async Task ScanAfterRootChangeAsync()
    {
        await WaitForActiveScanToFinishAsync().ConfigureAwait(true);

        if (_shuttingDown || _lifetimeCts.IsCancellationRequested) return;

        // 与手动刷新互斥（连点只跑一轮）
        while (Interlocked.CompareExchange(ref _manualScanRunning, 1, 0) == 1)
        {
            if (_shuttingDown) return;
            await Task.Delay(50).ConfigureAwait(true);
        }

        try
        {
            await RunScanTrackedAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            AppendLog("扫描根变化后的扫描已取消", LogKind.End);
        }
        catch (Exception ex)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_ScanFailedFormat), ex.GetType().Name + ": " + ex.Message),
                logMessage: "扫描根变化后的扫描未完成：" + ex.GetType().Name + ": " + ex.Message);
        }
        finally
        {
            Volatile.Write(ref _manualScanRunning, 0);
        }
    }

    /// <summary>扫描根变化后把"路径列显示"与列表刷新一次（根增删是动作、不进设置草稿）。</summary>
    private void ApplySettingsPreviewRefresh()
    {
        RefreshLibraryRows(force: true);
    }

    /// <summary>重算根显示缓存（Id → 路径 + RootN）并下发到行。</summary>
    private void RebuildRootDisplay()
    {
        _rootDisplayDirty = true;
        _rootDisplay.Clear();
        foreach (var root in _scanRoots)
        {
            var label = LabelFor(root);
            _rootDisplay[root.Id] = (root.Path, label);
        }

        ApplyRootDisplayToRows();
        SyncHiddenLibraryRootsToView();
    }

    private void SyncHiddenLibraryRootsToView()
    {
        if (_hiddenLibraryRoots.Count == 0 || _scanRoots.Count == 0)
        {
            _libraryView.HiddenRootIds = null;
            return;
        }

        var hiddenIds = new HashSet<long>();
        foreach (var root in _scanRoots)
        {
            if (ScanRootIncrementalPrefs.Contains(_hiddenLibraryRoots, root.Path))
                hiddenIds.Add(root.Id);
        }

        _libraryView.HiddenRootIds = hiddenIds.Count > 0 ? hiddenIds : null;
    }

    private void ApplyRootDisplayToRows()
    {
        // C2：根映射/扫描数据没变时不再全表重设（50k 每次刷新省 2–5 ms）
        if (!_rootDisplayDirty) return;
        _rootDisplayDirty = false;
        foreach (var row in _libraryView.AllFiles)
        {
            if (row.ScanRootId != 0 && _rootDisplay.TryGetValue(row.ScanRootId, out var info))
            {
                row.RootPath = info.Path;
                row.RootLabel = info.Label;
            }
            else
            {
                row.RootPath = "";
                row.RootLabel = "";
            }
        }
    }

    private string LabelFor(ScanRootRow root)
    {
        var key = ScanRootNumbers.Normalize(root.Path);
        return _rootNumbers.TryGetValue(key, out var number) ? ScanRootNumbers.Label(number) : "Root?";
    }

    // ── IPA ───────────────────────────────────────────────────────────────────

    // ── 设备 ──────────────────────────────────────────────────────────────────

    /// <summary>
    /// 原地更新：同一 UDID 只更新已有对象，绝不 Devices.Clear() 重建。
    /// 旧实现会在刷新时丢掉正在跑的泵，导致后台还在装、界面队列消失、还能再起一个泵双装
    /// （进度 §5 第 5 条）。
    /// <para>
    /// 2026-11-02 修 bug：L3 实测到一次 `刷新设备失败：Collection was modified`——
    /// 按钮刷新与 2 s 轮询会**并发**进入本方法，两个循环跨 `await` 同时改 `Devices`（Add / Move / 置离线）。
    /// 加互斥：同一时刻只允许一轮设备刷新，后进来的直接返回（下一轮轮询会补上）。
    /// </para>
    /// </summary>
    private async Task RefreshDevicesAsync(bool incremental = false)
    {
        if (Interlocked.CompareExchange(ref _deviceRefreshing, 1, 0) != 0)
        {
            // 审查 A5：被丢弃的刷新不能无声无息——记一个待补跑标记，当前这轮结束后补一次
            if (!incremental) Interlocked.Exchange(ref _pendingFullDeviceRefresh, 1);
            Interlocked.Exchange(ref _deviceRefreshPending, 1);
            return;
        }
        try
        {
            var measureB5 = Services.PerfProbeLog.IsEnabled;
            var tDev0 = measureB5 ? Stopwatch.GetTimestamp() : 0L;
            var usbEventTs = Interlocked.Exchange(ref _lastUsbEventTs, 0L);
            long uiApplyUs = 0L;
            var ct = _lifetimeCts.Token;
            var udids = await _cli.ListUdidsAsync(ct);
            var seen = new HashSet<string>(udids, StringComparer.Ordinal);
            var refreshedUdids = new HashSet<string>(StringComparer.Ordinal);

            foreach (var udid in udids)
            {
                ct.ThrowIfCancellationRequested();
                var existing = Devices.FirstOrDefault(d =>
                    string.Equals(d.Device.Udid, udid, StringComparison.Ordinal));

                if (incremental
                    && existing is not null
                    && existing.Device.Online
                    && !string.IsNullOrEmpty(existing.Device.Product)
                    && !string.IsNullOrEmpty(existing.Device.Version))
                {
                    // 增量刷新：本来在线且身份已识别的设备跳过 Probe/详情/回读，避免惊动正在执行队列任务的设备
                    continue;
                }

                var probe = await _cli.ProbeAsync(udid, ct);
                if (!probe.Present)
                {
                    _deviceProbeFailStreak++;   // 在列表里但探测失败 → 计一次（审查 A5 退避用）
                    continue;
                }

                _deviceProbeFailStreak = 0;

                var tApply0 = measureB5 ? Stopwatch.GetTimestamp() : 0L;
                if (existing is null)
                {
                    var device = new DeviceInfo
                    {
                        Udid = udid,
                        Name = string.IsNullOrEmpty(probe.Name) ? Strings.Device_UnknownName : probe.Name,
                        Product = probe.ProductType,
                        Version = probe.Version,
                        CpuArch = probe.CpuArch,
                        Online = true,
                    };
                    var queueVm = new DeviceQueueViewModel(_queue, device);
                    queueVm.ApplyQueueColumns(QueueColumns.OrderedVisible(_queueColumnSettings));
                    queueVm.Device.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(DeviceInfo.Online)) OnDeviceOnlineChanged(queueVm);
                    };
                    Devices.Add(queueVm);
                    _queue.SetDeviceIdentity(udid, probe.ProductType, probe.Version, probe.Name);
                    ApplyProbe(device, probe);
                    _ = SafeFireAndForget.Run(() => RefreshDeviceDetailAsync(device), "读取设备详情");
                }
                else
                {
                    // 原地改属性：正在跑的泵、Jobs 集合、选中项都保留
                    existing.Device.BeginUpdate();
                    try
                    {
                        existing.Device.Name = string.IsNullOrEmpty(probe.Name) ? existing.Device.Name : probe.Name;
                        existing.Device.Product = probe.ProductType;
                        existing.Device.Version = probe.Version;
                        existing.Device.CpuArch = probe.CpuArch;
                        existing.MarkOnline();   // 2026-11-02：插回时把 Offline 复位 Idle（否则一直显示"设备离线"）
                        _queue.SetDeviceIdentity(udid, probe.ProductType, probe.Version, probe.Name);
                        ApplyProbe(existing.Device, probe);
                    }
                    finally
                    {
                        existing.Device.EndUpdate();
                    }
                    _ = SafeFireAndForget.Run(() => RefreshDeviceDetailAsync(existing.Device), "读取设备详情");
                }
                if (measureB5) uiApplyUs += Services.PerfProbeLog.ElapsedUs(tApply0, Stopwatch.GetTimestamp());

                refreshedUdids.Add(udid);
            }

            // 不在本次列表里的设备：整行置离线，保留最后数据（02 §2）
            var tFinalize0 = measureB5 ? Stopwatch.GetTimestamp() : 0L;
            foreach (var stale in Devices.Where(d => !seen.Contains(d.Device.Udid)))
            {
                stale.MarkOffline();
            }

            ArrangeDevices();

            if (SelectedDevice is null || !SelectedDevice.Device.Online)
                SelectedDevice = Devices.FirstOrDefault(d => d.Device.Online) ?? Devices.FirstOrDefault();

            var onlineCount = Devices.Count(d => d.Device.Online);
            if (measureB5)
            {
                var nowTs = Stopwatch.GetTimestamp();
                uiApplyUs += Services.PerfProbeLog.ElapsedUs(tFinalize0, nowTs);
                var devUs = Services.PerfProbeLog.ElapsedUs(tDev0, nowTs);
                var usbEventText = usbEventTs > 0
                    ? Services.PerfProbeLog.ElapsedUs(usbEventTs, nowTs).ToString(System.Globalization.CultureInfo.InvariantCulture)
                    : "none";
                Services.PerfProbeLog.WritePhase(
                    "B5-DeviceUiApply",
                    $"incremental={incremental} online={onlineCount} total={Devices.Count} refreshed={refreshedUdids.Count} " +
                    $"uiApply_us={uiApplyUs} usbEvent_us={usbEventText}");
                Services.PerfProbeLog.WritePhase(
                    "B5-DeviceRefresh",
                    $"incremental={incremental} online={onlineCount} total={Devices.Count} refreshed={refreshedUdids.Count} " +
                    $"uiApply_us={uiApplyUs} elapsed_us={devUs}");
            }
            // 审查 A5：0 台在线常出现在"设备在列表里但探测失败"的抖动期，别用 End 级刷屏（简洁模式可见）
            AppendLog($"设备刷新完成：{onlineCount} 台在线 / 共 {Devices.Count} 台",
                onlineCount == 0 ? LogKind.Detail : LogKind.End);

            // 更新轮询频率（探测失败退避 / 安装期降频 / USB 事件挂钩低频兜底）；正常完成不再占底栏打断重要红字
            UpdatePollTimerInterval();

            // 刷新设备后回读已安装集合：增量模式下只回读新增或离线恢复的设备，不打扰本来在线/安装中的设备
            var prefetchTargets = incremental
                ? Devices.Where(d => d.Device.Online && refreshedUdids.Contains(d.Device.Udid)).ToList()
                : Devices.Where(d => d.Device.Online).ToList();
            foreach (var device in prefetchTargets)
            {
                _ = SafeFireAndForget.Run(() => PrefetchInstalledAsync(device.Device.Udid), "回读已安装集合");
            }
        }
        catch (OperationCanceledException) when (_shuttingDown || _lifetimeCts.IsCancellationRequested)
        {
            // 关窗取消：不记红字错误
        }
        catch (Exception ex)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_RefreshDevicesFailedFormat), ex.Message),
                logMessage: "未能刷新设备：" + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _deviceRefreshing, 0);

            // 被丢弃的那次刷新现在补跑（只补一次；期间可能又有新请求，flag 会再被置起）
            if (Interlocked.Exchange(ref _deviceRefreshPending, 0) == 1 && !_shuttingDown)
            {
                var retryFull = Interlocked.Exchange(ref _pendingFullDeviceRefresh, 0) == 1;
                _ = SafeFireAndForget.Run(() => RefreshDevicesAsync(incremental: !retryFull), "重试设备刷新");
            }
        }
    }

    internal TimeSpan ComputeEffectivePollInterval()
    {
        var baseSec = Math.Clamp(_devicePollSeconds, 1, 10);
        if (_deviceProbeFailStreak > 0)
            return TimeSpan.FromSeconds(Math.Min(baseSec * Math.Max(2, _deviceProbeFailStreak), 30));

        if (Devices.Any(d => d.IsBusy))
            return TimeSpan.FromSeconds(Math.Max(baseSec * 5, 15));

        if (_usbEventHookActive)
            return TimeSpan.FromSeconds(Math.Max(baseSec * 5, 10));

        return TimeSpan.FromSeconds(baseSec);
    }

    internal void SetUsbEventHookActive(bool active)
    {
        if (_usbEventHookActive == active) return;
        _usbEventHookActive = active;
        UpdatePollTimerInterval();
    }

    private void UpdatePollTimerInterval()
    {
        if (_devicePollTimer is null) return;
        var next = ComputeEffectivePollInterval();
        if (_devicePollTimer.Interval != next)
            _devicePollTimer.Interval = next;
    }

    private long _lastUsbEventTs;

    /// <summary>主窗口收到 Windows `WM_DEVICECHANGE` 时调用：记录事件时刻（P3-15），350 ms 防抖后触发一次增量探测。</summary>
    public void NotifyUsbTopologyChanged()
    {
        if (_shuttingDown) return;
        if (Services.PerfProbeLog.IsEnabled)
            Interlocked.Exchange(ref _lastUsbEventTs, Stopwatch.GetTimestamp());
        _usbChangeDebounceTimer ??= CreateUsbChangeDebounceTimer();
        _usbChangeDebounceTimer.Stop();
        _usbChangeDebounceTimer.Start();
    }

    private DispatcherTimer CreateUsbChangeDebounceTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!_shuttingDown)
                _ = SafeFireAndForget.Run(PollDevicesAsync, "USB设备变化探测");
        };
        return timer;
    }

    /// <summary>
    /// 设备在线监测：`MainWindow` 挂接 `WM_DEVICECHANGE` 事件即时探测，并保留低频兜底定时器，
    /// **只在在线集合发生变化时**触发一次增量刷新（仅探测新增/恢复设备，不惊动正在安装的设备）。
    /// </summary>
    private void StartDevicePolling()
    {
        if (_devicePollTimer is not null) return;
        _devicePollTimer = new DispatcherTimer { Interval = ComputeEffectivePollInterval() };
        _devicePollTimer.Tick += (_, _) => _ = SafeFireAndForget.Run(PollDevicesAsync, "轮询设备");
        _devicePollTimer.Start();
    }

    internal async Task PollDevicesAsync()
    {
        if (_shuttingDown) return;
        if (Interlocked.CompareExchange(ref _devicePolling, 1, 0) != 0) return;

        try
        {
            var udids = await _cli.ListUdidsAsync(_lifetimeCts.Token);
            _pollErrorLogged = false;
            var seen = new HashSet<string>(udids, StringComparer.Ordinal);
            var online = Devices.Where(d => d.Device.Online)
                .Select(d => d.Device.Udid)
                .ToHashSet(StringComparer.Ordinal);

            // 插回（seen 有、我们标离线）/ 拔掉（我们标在线、seen 没有）/ 全新设备 → 走增量刷新
            if (!online.SetEquals(seen) || udids.Any(u => Devices.All(d => d.Device.Udid != u)))
            {
                await RefreshDevicesAsync(incremental: true);
            }
            else if (_deviceProbeFailStreak > 0)
            {
                // 名单一致 = 探测抖动恢复：复位退避（审查 A5）
                _deviceProbeFailStreak = 0;
                UpdatePollTimerInterval();
            }
        }
        catch (OperationCanceledException) when (_shuttingDown || _lifetimeCts.IsCancellationRequested)
        {
            // 关窗取消：直接退出轮询
        }
        catch (Exception ex)
        {
            if (!_pollErrorLogged)
            {
                _pollErrorLogged = true;
                AppendLog($"设备在线轮询失败：{ex.GetType().Name}: {ex.Message}", LogKind.Detail);
            }
        }
        finally
        {
            Interlocked.Exchange(ref _devicePolling, 0);
        }
    }

    /// <summary>在线设备排前面、离线的排最后（2026-11-02 用户定：离线 tab 置灰并自动置后）。</summary>
    private void ArrangeDevices() => DeviceOrder.Arrange(Devices);

    /// <summary>
    /// 任何来源的在线状态变化（轮询刷新 / 队列失败判离线）都要重排 + 调焦点：
    /// 之前只在「刷新设备」末尾排一次，队列泵自己判离线时 tab 不会移动（2026-11-02 用户报的截图）。
    /// </summary>
    private void OnDeviceOnlineChanged(DeviceQueueViewModel queueVm)
    {
        ArrangeDevices();

        if (queueVm.Device.Online)
        {
            if (SelectedDevice is null) SelectedDevice = queueVm;
            if (_autoResume) ScheduleReconnectResume(queueVm);
            return;
        }

        CancelReconnectResume(queueVm.Device.Udid);
        if (ReferenceEquals(SelectedDevice, queueVm))
            SelectedDevice = Devices.FirstOrDefault(d => d.Device.Online) ?? Devices.FirstOrDefault();
    }

    /// <summary>
    /// 联机稳定窗口（2026-11-07 用户定）：设备重新在线后等待配置秒数；期间再次断开则重新计时。
    /// 稳定后只恢复「因断开挂起」与中断 Paused；用户手动挂起的保持。
    /// </summary>
    private void ScheduleReconnectResume(DeviceQueueViewModel queueVm)
    {
        if (_shuttingDown || _lifetimeCts.IsCancellationRequested) return;
        var udid = queueVm.Device.Udid;
        CancelReconnectResume(udid);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        _reconnectTimers[udid] = cts;
        var token = cts.Token;

        _ = SafeFireAndForget.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_reconnectStableSeconds), token).ConfigureAwait(true);
                if (_shuttingDown || !queueVm.Device.Online) return;

                var restored = _queue.ResumeAfterReconnect(udid);
                if (restored > 0)
                {
                    AppendLog($"联机稳定 {_reconnectStableSeconds} s，已恢复 {restored} 个因断开挂起的任务：{queueVm.Device.ShortName}",
                        LogKind.End);
                    ReportStatus(Strings.Format(nameof(Strings.Main_Status_AutoResumeRestoredFormat), queueVm.Device.ShortName, restored), recordHistory: true);
                }
            }
            finally
            {
                if (_reconnectTimers.TryRemove(new KeyValuePair<string, CancellationTokenSource>(udid, cts)))
                {
                    try { cts.Dispose(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
                }
            }
        }, "联机恢复");
    }

    private void CancelReconnectResume(string udid)
    {
        if (_reconnectTimers.TryRemove(udid, out var cts))
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
            try { cts.Dispose(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
        }
    }

    /// <summary>M4-b4：把探测到的身份字段贴到设备上（Build / 颜色 / ECID / 序列号 / 部件号 / 板型）。</summary>
    private static void ApplyProbe(DeviceInfo device, DeviceProbe probe)
    {
        device.BeginUpdate();
        try
        {
            device.Build = probe.Build;
            device.Color = probe.Color;
            device.Ecid = probe.Ecid;
            device.Serial = probe.Serial;
            device.ModelNumber = probe.ModelNumber;
            device.HardwareModel = probe.HardwareModel;
        }
        finally
        {
            device.EndUpdate();
        }
    }

    /// <summary>
    /// M4-b4：每台设备的"慢信息"（容量 + 电池三条）后台补，不挡设备列表与扫描；
    /// 同一台设备同时只跑一份（<see cref="_detailRefreshing"/>）。
    /// </summary>
    private async Task RefreshDeviceDetailAsync(DeviceInfo device)
    {
        if (_shuttingDown || !device.Online) return;
        var udid = device.Udid;
        if (!_detailRefreshing.TryAdd(udid, 0))
        {
            // 单飞：正在跑时记一个 pending，跑完补一次；否则一批任务连续 Done 会丢掉后几次刷新。
            _detailRefreshPending.TryAdd(udid, 0);
            return;
        }

        try
        {
            var ct = _lifetimeCts.Token;
            var space = await _cli.QueryDiskUsageAsync(udid, ct);
            var usage = await _cli.ReadBatteryUsageAsync(udid, ct);
            var health = await _cli.ReadBatteryHealthAsync(udid, ct);
            var spec = await _cli.ReadBatterySpecAsync(udid, ct);

            if (!device.Online) return;   // 中途断电：丢弃这次结果，下次刷新再补

            device.BeginUpdate();
            try
            {
                device.SetSpace(space);
                device.SetBattery(usage, health, spec);
            }
            finally
            {
                device.EndUpdate();
            }
            AppendLog(
                $"设备信息：{device.ShortName} 容量 {(space.Ok ? device.SpaceText : "未知")}、" +
                $"电量 {(usage.HasValue ? usage.Display : "未知")}、" +
                $"健康 {(health.HasValue ? device.BatteryHealthText : "未知")}",
                LogKind.Detail);
        }
        catch (OperationCanceledException) when (_shuttingDown || _lifetimeCts.IsCancellationRequested)
        {
            // 关窗取消：不记红字错误
        }
        catch (Exception ex)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_ReadDeviceInfoFailedFormat), device.Name, ex.Message),
                logMessage: $"未能读取设备信息（{device.Name}）：{ex.Message}");
        }
        finally
        {
            _detailRefreshing.TryRemove(udid, out _);
            if (_detailRefreshPending.TryRemove(udid, out _) && !_shuttingDown && device.Online)
                _ = SafeFireAndForget.Run(() => RefreshDeviceDetailAsync(device), "补跑设备信息");
        }
    }

    /// <summary>后台回读某设备已安装集合，结果经 _queueEvents 投递回 UI 线程。</summary>
    private async Task PrefetchInstalledAsync(string udid)
    {
        if (_shuttingDown) return;          // 审查 P2-2
        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            _readback.Invalidate(udid);
            var apps = await _readback.ListInstalledAsync(udid, _lifetimeCts.Token);
            sw.Stop();
            _queueEvents.Report(new InstalledAppsEvent(udid, apps));
            AppendLog($"[{udid[..Math.Min(8, udid.Length)]}] 已回读安装列表：{apps.Count} 个 App，{sw.ElapsedMilliseconds} ms", LogKind.Detail);
        }
        catch (OperationCanceledException) when (_shuttingDown || _lifetimeCts.IsCancellationRequested)
        {
            // 关窗取消：不记红字错误
        }
        catch (Exception ex)
        {
            var shortUdid = udid[..Math.Min(8, udid.Length)];
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_ReadInstalledFailedFormat), shortUdid, ex.Message),
                logMessage: $"[{shortUdid}] 未能回读安装列表：{ex.Message}");
        }
    }

    // ── 入队 & 驱动器无响应软超时探测 ──────────────────────────────────────

    private string ResolveRootCircuitKey(string path)
    {
        try
        {
            var root = Path.GetPathRoot(path);
            return string.IsNullOrWhiteSpace(root) ? path : root;
        }
        catch
        {
            return path;
        }
    }

    private bool CheckFileExistsForProbe(string path) => (FileExistsProbeForTest ?? File.Exists)(path);

    internal async Task<FileReachability> ProbeFileReachableAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return FileReachability.Missing;

        var rootKey = ResolveRootCircuitKey(path);
        if (_timedOutRoots.TryGetValue(rootKey, out var blockedUntilUtc))
        {
            if (DateTime.UtcNow < blockedUntilUtc)
                return FileReachability.TimedOut;
            _timedOutRoots.TryRemove(rootKey, out _);
        }

        if (_inFlightRootProbes.TryGetValue(rootKey, out var activeProbe) && !activeProbe.IsCompleted)
        {
            _timedOutRoots[rootKey] = DateTime.UtcNow + DriveCircuitBreakDuration;
            return FileReachability.TimedOut;
        }

        var probeTask = Task.Run(() => CheckFileExistsForProbe(path));
        if (!_inFlightRootProbes.TryAdd(rootKey, probeTask))
        {
            _ = probeTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            _timedOutRoots[rootKey] = DateTime.UtcNow + DriveCircuitBreakDuration;
            return FileReachability.TimedOut;
        }

        _ = probeTask.ContinueWith(
            t =>
            {
                _ = t.Exception;
                _inFlightRootProbes.TryRemove(new KeyValuePair<string, Task>(rootKey, t));
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        var timeout = SingleFileProbeTimeoutForTest ?? SingleFileProbeTimeout;
        var completed = await Task.WhenAny(probeTask, Task.Delay(timeout)).ConfigureAwait(true);
        if (!ReferenceEquals(completed, probeTask))
        {
            _timedOutRoots[rootKey] = DateTime.UtcNow + DriveCircuitBreakDuration;
            return FileReachability.TimedOut;
        }

        _timedOutRoots.TryRemove(rootKey, out _);
        return await probeTask.ConfigureAwait(true)
            ? FileReachability.Reachable
            : FileReachability.Missing;
    }

    private async Task<(List<LibraryRow> Ready, bool TimedOut)> CheckBatchFilesReachableAsync(List<LibraryRow> rows)
    {
        if (rows.Count == 0) return (rows, false);

        var distinctRoots = rows.Select(r => ResolveRootCircuitKey(r.FilePath)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var blockedRoot = distinctRoots
            .FirstOrDefault(k =>
                (_timedOutRoots.TryGetValue(k, out var until) && DateTime.UtcNow < until)
                || (_inFlightRootProbes.TryGetValue(k, out var active) && !active.IsCompleted));
        if (blockedRoot is not null)
            return (new List<LibraryRow>(), true);

        var probeTask = Task.Run(() => rows.Where(r => CheckFileExistsForProbe(r.FilePath)).ToList());
        var registeredRoots = new List<string>(distinctRoots.Count);
        foreach (var rootKey in distinctRoots)
        {
            if (_inFlightRootProbes.TryAdd(rootKey, probeTask))
                registeredRoots.Add(rootKey);
        }

        if (registeredRoots.Count != distinctRoots.Count)
        {
            foreach (var rootKey in registeredRoots)
                _inFlightRootProbes.TryRemove(new KeyValuePair<string, Task>(rootKey, probeTask));
            _ = probeTask.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return (new List<LibraryRow>(), true);
        }

        _ = probeTask.ContinueWith(
            t =>
            {
                _ = t.Exception;
                foreach (var rootKey in registeredRoots)
                    _inFlightRootProbes.TryRemove(new KeyValuePair<string, Task>(rootKey, t));
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        var completed = await Task.WhenAny(probeTask, Task.Delay(BatchFileProbeTimeout)).ConfigureAwait(true);
        if (!ReferenceEquals(completed, probeTask))
        {
            foreach (var rootKey in distinctRoots)
                _timedOutRoots[rootKey] = DateTime.UtcNow + DriveCircuitBreakDuration;
            return (new List<LibraryRow>(), true);
        }

        return (await probeTask.ConfigureAwait(true), false);
    }

    /// <summary>
    /// 瞬间入队：磁盘存在性先通过 <see cref="ProbeFileReachableAsync"/> 在后台限时探测，不在 UI 线程调 <see cref="File.Exists"/>；
    /// 设备身份、文件可读、空间、覆盖判断仍延后由 QueueService 在安装前执行。
    /// </summary>
    private async Task EnqueueAsync()
    {
        var queue = SelectedDevice;
        var ipa = SelectedLibraryRow;
        if (queue is null || ipa is null || ipa.IsGroup) return;

        var reachability = await ProbeFileReachableAsync(ipa.FilePath).ConfigureAwait(true);
        if (_shuttingDown) return;
        if (reachability == FileReachability.TimedOut)
        {
            ReportError(Strings.Format(nameof(Strings.Main_Status_DriveTimedOutFormat), ipa.FilePath),
                logMessage: $"驱动器或共享响应超时，跳过入队：{ipa.FilePath}");
            return;
        }
        if (reachability == FileReachability.Missing)
        {
            MarkRowMissingIfReachable(ipa);
            ReportError(Strings.Format(nameof(Strings.Main_Status_SourceFileMissingFormat), ipa.FilePath),
                logMessage: "未能入队：源文件已不存在（已删除或移动）：" + ipa.FilePath);
            return;
        }

        TryEnqueueRowAsync(queue, ipa, fileExistsChecked: true);
    }

    /// <summary>右键单行「强制安装到当前设备」：异步探盘后只跳过最低 iOS 与空间检查。</summary>
    internal void ForceInstallToCurrentDevice(LibraryRow? row)
        => _ = SafeFireAndForget.Run(() => ForceInstallToCurrentDeviceAsync(row), "强制安装");

    internal async Task<bool> ForceInstallToCurrentDeviceAsync(LibraryRow? row)
    {
        var queue = SelectedDevice;
        if (queue is null || row is null || row.IsGroup) return false;

        var reachability = await ProbeFileReachableAsync(row.FilePath).ConfigureAwait(true);
        if (_shuttingDown) return false;
        if (reachability == FileReachability.TimedOut)
        {
            ReportError(Strings.Format(nameof(Strings.Main_Status_DriveTimedOutFormat), row.FilePath),
                logMessage: $"驱动器或共享响应超时，跳过强制安装：{row.FilePath}");
            return false;
        }
        if (reachability == FileReachability.Missing)
        {
            MarkRowMissingIfReachable(row);
            ReportError(Strings.Format(nameof(Strings.Main_Status_SourceFileMissingFormat), row.FilePath),
                logMessage: "未能入队：源文件已不存在（已删除或移动）：" + row.FilePath);
            return false;
        }

        return TryEnqueueRowAsync(queue, row, fileExistsChecked: true, forceInstall: true);
    }

    /// <summary>
    /// 统一的"取消排队/在跑任务"入口（2026-11-01 用户要求复用接口）：
    /// 资料库双击、队列双击、工具栏按钮都调这里；具体行为由 <see cref="QueueService.Cancel"/> 决定（07 §9 矩阵）。
    /// </summary>
    internal void CancelQueuedItem(DeviceQueueViewModel queue, Guid jobId, string displayName)
    {
        var outcome = _queue.Cancel(queue.Device.Udid, jobId, out var wasUploading);
        switch (outcome)
        {
            case QueueService.CancelOutcome.CancelledPending:
                AppendLog($"已取消（未开始）：{displayName}", LogKind.End, queue.Device);
                ReportStatus(Strings.Format(nameof(Strings.Main_Status_CancelledPendingFormat), queue.Device.ShortName, displayName));
                break;

            case QueueService.CancelOutcome.CancelledRunning:
                if (wasUploading)
                {
                    AppendLog($"已取消（上传中断）：{displayName}", LogKind.End, queue.Device);
                    ReportStatus(Strings.Format(nameof(Strings.Main_Status_CancelledUploadFormat), queue.Device.ShortName, displayName));
                }
                else
                {
                    AppendLog($"已取消（未开始执行）：{displayName}", LogKind.End, queue.Device);
                    ReportStatus(Strings.Format(nameof(Strings.Main_Status_CancelledBeforeUploadFormat), queue.Device.ShortName, displayName));
                }
                break;

            case QueueService.CancelOutcome.ScheduledAfterInstall:
                AppendLog($"未能中止：{displayName} 已进入安装段，稍后将自动卸载", LogKind.End, queue.Device);
                ReportStatus(Strings.Format(nameof(Strings.Main_Status_CancelAfterInstallFormat), queue.Device.ShortName, displayName));
                break;

            default:
                // AlreadyCancelled / NotCancellable / NotFound：无操作（不弹提示）
                break;
        }
    }

    /// <summary>队列行双击 = 取消该任务（复用 <see cref="CancelQueuedItem"/>，不重写逻辑）。</summary>
    internal void CancelJob(DeviceQueueViewModel queue, JobViewModel job)
        => CancelQueuedItem(queue, job.Id, job.FileName);

    /// <summary>
    /// 队列行双击（2026-11-02 用户定）：**任何时候都"取消/撤销"**——
    /// ① 同 BundleId 还有活任务（排队/上传/安装/卸载/暂停…）→ 取消它（复用统一取消入口）；
    /// ② 该行已安装成功（Done）→ **入队卸载**（而不是无反应）；
    /// ③ Failed / Cancelled → 无动作（已经结束，无可撤销）。
    /// </summary>
    internal void HandleQueueItemDoubleClick(DeviceQueueViewModel queue, JobViewModel job)
    {
        var udid = queue.Device.Udid;
        var live = _queue.FindLiveItem(udid, job.Id, job.BundleId);

        if (live is not null)
        {
            CancelQueuedItem(queue, live.Id, job.FileName);
            return;
        }

        if (job.Status != QueueStatus.Done) return;

        EnqueueUninstall(queue, job.BundleId, job.DisplayNameText);
    }

    /// <summary>
    /// 卸载入队（队列双击 / 设备应用双击共用）：不做 Probe，检查交给 QueueService。
    /// </summary>
    internal bool EnqueueUninstall(DeviceQueueViewModel queue, string bundleId, string displayName)
    {
        var enqueued = _queue.Enqueue(queue.Device.Udid, JobKind.Uninstall, bundleId,
            filePath: null, packageKey: null, packageVersion: null,
            packageDisplayName: string.IsNullOrWhiteSpace(displayName) ? null : displayName);
        if (enqueued.Disposition == EnqueueDisposition.AlreadyRunning)
        {
            ReportStatus(Strings.Format(nameof(Strings.Main_Status_UninstallAlreadyQueuedFormat), queue.Device.ShortName, bundleId));
            return false;
        }

        if (enqueued.Disposition == EnqueueDisposition.KindConflict)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_UninstallConflictFormat), queue.Device.ShortName, enqueued.CurrentStatus.ToText()),
                logMessage: $"已拒绝卸载请求：{bundleId} 在队列中仍有安装任务（{enqueued.CurrentStatus.ToText()}）");
            return false;
        }

        queue.AddJob(enqueued.Item);
        queue.ReorderJobs();
        _queue.StartPump(queue.Device.Udid);
        if (_isDeviceAppsMode) RefreshDeviceAppsMarkers();
        AppendLog($"已加入卸载队列：{displayName}（{bundleId}）", LogKind.End, queue.Device);
        ReportStatus(Strings.Format(nameof(Strings.Main_Status_UninstallQueuedFormat), queue.Device.ShortName, displayName));
        return true;
    }

    /// <summary>设备应用行双击：卸载该 BundleId（与队列双击同一个入队接口）。</summary>
    internal void UninstallDeviceApp(DeviceAppRow row)
    {
        var queue = SelectedDevice;
        if (queue is null) return;
        EnqueueUninstall(queue, row.BundleId, row.Name);
    }

    /// <summary>切换设备应用页多选；只在设备应用视图使用。</summary>
    public void ToggleDeviceAppsMultiSelectMode()
    {
        IsDeviceAppsMultiSelectMode = !IsDeviceAppsMultiSelectMode;
        if (!IsDeviceAppsMultiSelectMode) ClearDeviceAppsSelection();
        NotifyDeviceAppsSelectionChanged();
    }

    /// <summary>设备应用单击：多选模式下切换该行选中，返回 true 表示已处理。</summary>
    public bool ToggleDeviceAppMultiSelect(DeviceAppRow row)
    {
        if (!IsDeviceAppsMultiSelectMode) return false;
        row.IsMultiSelected = !row.IsMultiSelected;
        _deviceAppsSelectedCount += row.IsMultiSelected ? 1 : -1;
        NotifyDeviceAppsSelectionChanged();
        return true;
    }

    public void SelectAllDeviceApps()
    {
        if (!IsDeviceAppsMultiSelectMode) return;
        foreach (var row in DeviceApps) row.IsMultiSelected = true;
        _deviceAppsSelectedCount = DeviceApps.Count;
        NotifyDeviceAppsSelectionChanged();
    }

    public void ClearDeviceAppsSelection()
    {
        foreach (var row in DeviceApps)
            if (row.IsMultiSelected) row.IsMultiSelected = false;
        _deviceAppsSelectedCount = 0;
        NotifyDeviceAppsSelectionChanged();
    }

    /// <summary>退出设备应用多选并清空选择（切走视图 / 换设备时调用）。</summary>
    public void ExitDeviceAppsMultiSelect()
    {
        IsDeviceAppsMultiSelectMode = false;
        ClearDeviceAppsSelection();
    }

    /// <summary>批量卸载：所有选中行复用同一个卸载入队接口，不复制 QueueService 逻辑。</summary>
    public void UninstallSelectedDeviceApps()
    {
        var queue = SelectedDevice;
        if (queue is null) return;
        var selected = DeviceApps
            .Where(r => r.IsMultiSelected)
            .GroupBy(r => r.BundleId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();
        if (selected.Count == 0) return;

        var accepted = selected.Count(row => EnqueueUninstall(queue, row.BundleId, row.Name));
        ClearDeviceAppsSelection();
        IsDeviceAppsMultiSelectMode = false;
        var rejected = selected.Count - accepted;
        AppendLog($"批量卸载：已提交 {accepted} 个 App" +
                  (rejected > 0 ? $"，拒绝 {rejected} 个" : ""), LogKind.End, queue.Device);
        ReportStatus(rejected > 0
            ? Strings.Format(nameof(Strings.Main_Status_UninstallBatchWithRejectedFormat), queue.Device.ShortName, accepted, rejected)
            : Strings.Format(nameof(Strings.Main_Status_UninstallBatchFormat), queue.Device.ShortName, accepted));
    }

    /// <summary>刷新当前设备“设备应用”列表（只取已回读的用户 App，不含系统 App）。</summary>
    /// <summary>复用资料库的队列颜色口径：任一活跃任务→黄；否则任一失败→红；否则无。</summary>
    private void RefreshDeviceAppsMarkers()
    {
        var queue = SelectedDevice;
        if (queue is null) return;
        var snapshot = _queue.Snapshot(queue.Device.Udid);
        var visualByBundle = new Dictionary<string, OperationVisual>(snapshot.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var item in snapshot)
        {
            if (string.IsNullOrWhiteSpace(item.BundleId)) continue;
            var candidate = OperationVisuals.Resolve(item.Kind, item.Status);
            if (!visualByBundle.TryGetValue(item.BundleId, out var existing) ||
                OperationVisuals.Priority(candidate) > OperationVisuals.Priority(existing))
            {
                visualByBundle[item.BundleId] = candidate;
            }
        }

        foreach (var row in DeviceApps)
        {
            var visual = visualByBundle.TryGetValue(row.BundleId, out var found)
                ? found
                : OperationVisual.None;

            row.Visual = visual;
            row.Marker = visual switch
            {
                OperationVisual.Failed => LibraryMarker.Failed,
                OperationVisual.Succeeded => LibraryMarker.Installed,
                OperationVisual.None => LibraryMarker.None,
                _ => LibraryMarker.Queued,
            };
        }
    }

    private async Task RefreshDeviceAppsAsync()
    {
        // 先让切换动作回到消息循环：设备应用页先显示出来，再构建行与取图标，
        // 避免设备 App 较多时切换按钮看起来“卡住”。
        await Task.Yield();

        var queue = SelectedDevice;
        if (queue is null)
        {
            DeviceApps.Clear();
            _deviceAppsSignature = "";
            DeviceAppsCountText = Strings.Main_DeviceApps_CountNoDevice;
            ExitDeviceAppsMultiSelect();
            JumpBucketsChanged?.Invoke();
            return;
        }

        var installed = queue.InstalledApps;
        if (installed is null)
        {
            DeviceApps.Clear();
            _deviceAppsSignature = "";
            DeviceAppsCountText = Strings.Main_DeviceApps_CountReading;
            ExitDeviceAppsMultiSelect();
            JumpBucketsChanged?.Invoke();
            if (_deviceAppsPrefetching.TryAdd(queue.Device.Udid, 0))
            {
                _ = SafeFireAndForget.Run(async () =>
                {
                    try { await PrefetchInstalledAsync(queue.Device.Udid); }
                    finally { _deviceAppsPrefetching.TryRemove(queue.Device.Udid, out _); }
                }, "设备应用回读");
            }
            return;
        }

        // 同一设备、同一已安装集合：直接复用现有行与已解码图标，切走再切回不再重建/重取。
        var signature = queue.Device.Udid + "\u001f" + string.Join("\u001e",
            installed.Select(a => a.BundleId + "\u001d" + a.VersionKnown + "\u001d" + a.Version));
        if (string.Equals(signature, _deviceAppsSignature, StringComparison.Ordinal) && DeviceApps.Count > 0)
            return;

        var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
        var oldCts = Interlocked.Exchange(ref _deviceAppsCts, cts);
        if (oldCts is not null)
        {
            try { oldCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
            try { oldCts.Dispose(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
        }
        var token = cts.Token;

        try
        {
            // 行构建放到后台；同设备变更时复用已有行与已解码图标，只同步差异。
            var versionUnknown = Strings.Main_DeviceApps_VersionUnknown;
            var sameDevice = _deviceAppsSignature.StartsWith(queue.Device.Udid + "\u001f", StringComparison.Ordinal);
            var existingByBundle = sameDevice && DeviceApps.Count > 0
                ? DeviceApps.GroupBy(r => r.BundleId, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase)
                : null;

            var built = await Task.Run(() => installed
                .Select(a => (
                    a.BundleId,
                    Name: string.IsNullOrWhiteSpace(a.DisplayName) ? a.BundleId : a.DisplayName,
                    VersionText: a.VersionKnown ? a.Version : versionUnknown))
                .OrderBy(r => r.Name, Comparer<string>.Create(AlphabetBuckets.CompareNames))
                .ToList(), token).ConfigureAwait(true);
            if (token.IsCancellationRequested || !ReferenceEquals(SelectedDevice, queue)) return;

            var rows = new List<DeviceAppRow>(built.Count);
            if (existingByBundle is null)
            {
                foreach (var item in built)
                {
                    rows.Add(new DeviceAppRow
                    {
                        BundleId = item.BundleId,
                        Name = item.Name,
                        VersionText = item.VersionText,
                    });
                }
                DeviceApps.Clear();
                foreach (var row in rows) DeviceApps.Add(row);
            }
            else
            {
                var targetSet = new HashSet<string>(built.Select(x => x.BundleId), StringComparer.OrdinalIgnoreCase);
                for (var i = DeviceApps.Count - 1; i >= 0; i--)
                {
                    if (!targetSet.Contains(DeviceApps[i].BundleId))
                        DeviceApps.RemoveAt(i);
                }

                for (var i = 0; i < built.Count; i++)
                {
                    var spec = built[i];
                    if (existingByBundle.TryGetValue(spec.BundleId, out var reused) &&
                        string.Equals(reused.Name, spec.Name, StringComparison.Ordinal) &&
                        string.Equals(reused.VersionText, spec.VersionText, StringComparison.Ordinal))
                    {
                        rows.Add(reused);
                        var curIdx = DeviceApps.IndexOf(reused);
                        if (curIdx >= 0 && curIdx != i) DeviceApps.Move(curIdx, i);
                        else if (curIdx < 0) DeviceApps.Insert(i, reused);
                    }
                    else
                    {
                        var created = new DeviceAppRow
                        {
                            BundleId = spec.BundleId,
                            Name = spec.Name,
                            VersionText = spec.VersionText,
                            Icon = existingByBundle.TryGetValue(spec.BundleId, out var prev) ? prev.Icon : null,
                        };
                        rows.Add(created);
                        var oldIdx = existingByBundle.TryGetValue(spec.BundleId, out var old) ? DeviceApps.IndexOf(old) : -1;
                        if (oldIdx >= 0) DeviceApps[oldIdx] = created;
                        if (oldIdx >= 0 && oldIdx != i) DeviceApps.Move(oldIdx, i);
                        else if (oldIdx < 0) DeviceApps.Insert(i, created);
                    }
                }
            }

            _deviceAppsSignature = signature;
            ClearDeviceAppsSelection();
            DeviceAppsCountText = Strings.Format(nameof(Strings.Main_DeviceApps_CountFormat), rows.Count);
            RefreshDeviceAppsMarkers();
            JumpBucketsChanged?.Invoke();

            var needIcons = rows.Where(r => r.Icon is null).Select(r => r.BundleId).ToList();
            if (needIcons.Count == 0) return;

            Action<string> iconLog = msg => _log.Report(LogLine.Detail(msg));
            var paths = await DeviceIconService.EnsureAsync(queue.Device.Udid, needIcons, token, iconLog)
                .ConfigureAwait(true);
            if (token.IsCancellationRequested || !ReferenceEquals(SelectedDevice, queue)) return;

            var iconMap = await Task.Run(() => paths.ToDictionary(
                kv => kv.Key,
                kv => DeviceIconService.Load(kv.Value, iconLog),
                StringComparer.OrdinalIgnoreCase), token).ConfigureAwait(true);
            if (token.IsCancellationRequested || !ReferenceEquals(SelectedDevice, queue)) return;
            foreach (var row in rows)
            {
                if (row.Icon is null && iconMap.TryGetValue(row.BundleId, out var icon)) row.Icon = icon;
            }
        }
        finally
        {
            if (ReferenceEquals(Interlocked.CompareExchange(ref _deviceAppsCts, null, cts), cts))
            {
                try { cts.Dispose(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
            }
        }
    }

    /// <summary>
    /// 资料库行双击（2026-11-01 用户定）：不在当前设备队列 → 入队；已在队列 → 取消（按 07 §9 矩阵）。
    /// 双击判定在 code-behind（400 ms），这里只做动作。
    /// </summary>
    internal async Task ToggleLibraryQueueAsync(LibraryRow row)
    {
        var queue = SelectedDevice;
        if (queue is null || row.IsGroup || string.IsNullOrWhiteSpace(row.BundleId)) return;

        var installs = _queue.Snapshot(queue.Device.Udid)
            .Where(x => x.Kind == JobKind.Install)
            .ToList();

        var existing = installs.FirstOrDefault(x =>
            string.Equals(x.PackageKey, row.FilePath, StringComparison.OrdinalIgnoreCase));

        // 审查 N13：包被移动/改名后 PackageKey 还是旧路径 → 按 BundleId 回退（只在该 BundleId 唯一时）
        existing ??= installs.Count(x =>
            string.Equals(x.BundleId, row.BundleId, StringComparison.OrdinalIgnoreCase)) == 1
            ? installs.First(x => string.Equals(x.BundleId, row.BundleId, StringComparison.OrdinalIgnoreCase))
            : null;

        // 只有"还活着"的条目才算在队列里可取消；已取消/已完成/失败 → 当作未入队，重新入队（2026-11-01 修复）
        var stillLive = existing is not null && !existing.Status.IsFinished();

        if (stillLive)
        {
            CancelQueuedItem(queue, existing!.Id, row.NameText);
            return;
        }

        // 双击入队复用「安装 →」按钮的同一套逻辑（2026-11-01 用户要求）：
        // 先把它设为选中行，再走 EnqueueAsync（含 BundleId/文件存在/设备身份/版本闸门/入队提示）。
        SelectedLibraryRow = row;
        await EnqueueAsync();
    }

    /// <summary>
    /// 入队前用**已知的**设备容量做一次快速空间校验（2026-11-20 用户定）。
    /// 空间未知 / 新包峰值未知时不拦，交给安装前 QueueService 的实时检查。
    /// </summary>
    private bool HasEnoughSpaceForEnqueue(DeviceQueueViewModel queue, LibraryRow ipa, out string error)
    {
        error = "";
        var usage = queue.Device.Space;
        if (!usage.Ok) return true;

        // 旧快照不能当硬拦依据（审查 P2-1）：超过 60 s 就放行，交给安装前实时检查；
        // 每次拒绝后补一次详情刷新，让下一次点击用新数字。
        var captured = queue.Device.SpaceCapturedUtc;
        if (captured != default && DateTimeOffset.UtcNow - captured > TimeSpan.FromSeconds(60))
        {
            AppendLog(
                $"空间数据较旧（采集于 {captured.ToLocalTime():HH:mm:ss}），本次入队不拦；安装前会再检查。",
                LogKind.Detail,
                queue.Device);
            return true;
        }

        var newPeak = QueueSpaceProjectionCalculator.PeakBytes(ipa.FileSize, ipa.AppSize);
        if (newPeak <= 0) return true;

        var startedById = queue.Jobs.ToDictionary(j => j.Id, j => j.InFlightStartedUtc);
        var completedById = queue.Jobs.ToDictionary(j => j.Id, j => j.CompletedUtc);
        var snapshot = _queue.Snapshot(queue.Device.Udid);
        if (CheckEnqueueSpace(
                usage.FreeBytes,
                captured,
                snapshot,
                startedById,
                ipa.BundleId,
                newPeak,
                ipa.AppSize > 0 ? ipa.AppSize : null,
                out var required,
                completedById))
        {
            return true;
        }

        var when = captured == default ? Strings.Main_Status_UnknownValue : captured.ToLocalTime().ToString("HH:mm:ss");
        error = Strings.Format(
            nameof(Strings.Main_Status_SpaceInsufficientFormat),
            ipa.NameText,
            QueueService.FormatBytes(required),
            QueueService.FormatBytes(usage.FreeBytes),
            when);
        _ = SafeFireAndForget.Run(() => RefreshDeviceDetailAsync(queue.Device), "拒绝入队后刷新容量");
        return false;
    }

    /// <summary>
    /// 入队前空间模拟（P2-12）：
    /// ① 仅当在飞任务的开始时间早于等于 <paramref name="spaceCapturedUtc"/> 时才视为已扣减，否则作为首项参与模拟；
    /// ② 按队列实际执行序（Pending 按 PeakBytes 降序 + OrderIndex 升序）调用 <see cref="QueueSpaceProjectionCalculator.Check"/> 模拟。
    /// </summary>
    internal static bool CheckEnqueueSpace(
        long freeBytes,
        DateTimeOffset spaceCapturedUtc,
        IReadOnlyList<QueueItem> snapshot,
        IReadOnlyDictionary<Guid, DateTimeOffset?> inFlightStartedByJobId,
        string candidateBundleId,
        long candidatePeakBytes,
        long? candidateAppSize,
        out long required,
        IReadOnlyDictionary<Guid, DateTimeOffset?>? completedByJobId = null)
    {
        required = 0;
        if (freeBytes <= 0 || candidatePeakBytes <= 0) return true;

        var inFlightUnreflected = new List<QueueItem>();
        var pendingOrWaiting = new List<QueueItem>();
        var deferredOther = new List<QueueItem>();

        foreach (var item in snapshot)
        {
            if (item.Kind != JobKind.Install)
                continue;

            if (item.Status == QueueStatus.Done)
            {
                if (completedByJobId is null ||
                    !completedByJobId.TryGetValue(item.Id, out var completedUtc) ||
                    DeviceQueueViewModel.IsDoneIncludedInSpaceSnapshot(completedUtc, spaceCapturedUtc) ||
                    string.Equals(item.BundleId, candidateBundleId, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                inFlightUnreflected.Add(CloneAsPendingForProjection(item));
                continue;
            }

            if (item.Status.IsFinished())
                continue;

            if (item.Status.IsInFlight())
            {
                inFlightStartedByJobId.TryGetValue(item.Id, out var startedUtc);
                if (DeviceQueueViewModel.IsJobIncludedInSpaceSnapshot(startedUtc, spaceCapturedUtc))
                    continue;

                inFlightUnreflected.Add(CloneAsPendingForProjection(item));
                continue;
            }

            if (string.Equals(item.BundleId, candidateBundleId, StringComparison.OrdinalIgnoreCase))
                continue;

            if (item.Status == QueueStatus.Pending)
                pendingOrWaiting.Add(item);
            else
                deferredOther.Add(item);
        }

        var candidateFinal = candidateAppSize is > 0 ? candidateAppSize.Value : candidatePeakBytes;
        var candidateItem = new QueueItem
        {
            Udid = "",
            Kind = JobKind.Install,
            BundleId = candidateBundleId,
            ExpectedUncompressedBytes = candidateAppSize,
            PeakBytes = candidatePeakBytes,
            FinalBytes = candidateFinal,
            OrderIndex = int.MaxValue,
            Status = QueueStatus.Pending,
        };
        pendingOrWaiting.Add(candidateItem);

        pendingOrWaiting.Sort((left, right) =>
        {
            var byPeak = right.PeakBytes.CompareTo(left.PeakBytes);
            return byPeak != 0 ? byPeak : left.OrderIndex.CompareTo(right.OrderIndex);
        });

        var simulated = new List<QueueItem>(inFlightUnreflected.Count + pendingOrWaiting.Count + deferredOther.Count);
        simulated.AddRange(inFlightUnreflected);
        simulated.AddRange(pendingOrWaiting);
        simulated.AddRange(deferredOther);

        var projection = QueueSpaceProjectionCalculator.Check(freeBytes, simulated);
        if (!projection.CannotFit.Any(x => ReferenceEquals(x, candidateItem)))
            return true;

        var cannotFit = projection.CannotFit.ToHashSet();
        var consumedBeforeCandidate = 0L;
        foreach (var item in simulated)
        {
            if (ReferenceEquals(item, candidateItem)) break;
            if (cannotFit.Contains(item)) continue;
            var peak = item.PeakBytes > 0 ? item.PeakBytes : 0;
            if (peak <= 0) continue;
            var final = item.FinalBytes > 0 ? Math.Min(item.FinalBytes, peak) : peak;
            consumedBeforeCandidate += final;
        }

        required = consumedBeforeCandidate + candidatePeakBytes + QueueSpaceProjectionCalculator.MarginBytes;
        return false;
    }

    private static QueueItem CloneAsPendingForProjection(QueueItem item) => new()
    {
        Udid = item.Udid,
        Kind = JobKind.Install,
        BundleId = item.BundleId,
        FilePath = item.FilePath,
        ExpectedUncompressedBytes = item.ExpectedUncompressedBytes,
        PeakBytes = item.PeakBytes,
        FinalBytes = item.FinalBytes,
        OrderIndex = item.OrderIndex,
        Status = QueueStatus.Pending,
    };

    /// <summary>把一行 IPA 加入指定设备队列（单包入队与双击入队共用；入队检查见 docs/07 §12）。</summary>
    private bool TryEnqueueRowAsync(
        DeviceQueueViewModel queue,
        LibraryRow ipa,
        bool fileExistsChecked = false,
        bool forceInstall = false,
        bool deferReorder = false)
    {
        // 入队前提：包已解析出 BundleId（07 §2）；解析失败不允许入队
        if (string.IsNullOrWhiteSpace(ipa.BundleId))
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_MissingBundleIdFormat), ipa.NameText),
                logMessage: $"拒绝安装请求：{ipa.NameText} 没有 BundleID，请重试");
            return false;
        }

        if (!ipa.ExistsFlag)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_SourceFileMissingFormat), ipa.FilePath),
                logMessage: "未能入队：源文件已不存在（已删除或移动）：" + ipa.FilePath);
            return false;
        }

        // 版本前置校验仍保留（纯内存，用的是刷新时已知的设备版本）。
        if (!forceInstall &&
            VersionRules.CheckMinimumOs(ipa.MinOs, queue.Device.Version) is { } minOsError)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_MinOsRejectedFormat), ipa.NameText, minOsError),
                logMessage: $"拒绝入队：{ipa.NameText} {minOsError}（未上传；可右键该行使用强制安装）");
            return false;
        }
        if (forceInstall)
        {
            AppendLog($"强制安装：{ipa.NameText}（跳过最低 iOS 与空间检查）", LogKind.End, queue.Device);
            ReportStatus(Strings.Format(nameof(Strings.Main_Status_ForceInstallQueuedFormat), queue.Device.ShortName, ipa.NameText));
        }
        else if (!HasEnoughSpaceForEnqueue(queue, ipa, out var spaceError))
        {
            ReportError(spaceError, logMessage: spaceError);
            return false;
        }

        // 覆盖安装：2026-11-01 用户决定不再提示、不弹确认（“老 iOS 没什么重要数据”）。

        var enqueued = _queue.Enqueue(
            queue.Device.Udid,
            JobKind.Install,
            ipa.BundleId,
            ipa.FilePath,
            packageKey: ipa.FilePath,
            packageVersion: ipa.PackageVersionForQueue,   // 版本未知给 null（审核 P2-2）
            expectedUncompressedBytes: ipa.AppSize > 0 ? ipa.AppSize : null,
            packageMinOs: string.IsNullOrWhiteSpace(ipa.MinOs) ? null : ipa.MinOs,
            packageDisplayName: string.IsNullOrWhiteSpace(ipa.Name) ? null : ipa.Name,
            packageOriginText: string.IsNullOrWhiteSpace(ipa.OriginText) ? null : ipa.OriginText,
            packageDeviceFamilyText: string.IsNullOrWhiteSpace(ipa.DeviceFamilyText) ? null : ipa.DeviceFamilyText,
            forceInstall: forceInstall);

        switch (enqueued.Disposition)
        {
            case EnqueueDisposition.KindConflict:
                ReportError(
                    Strings.Format(nameof(Strings.Main_Status_InstallConflictFormat), ipa.NameText, enqueued.CurrentStatus.ToText()),
                    logMessage: $"拒绝入队安装：{ipa.NameText} 在队列里还有卸载任务（{enqueued.CurrentStatus.ToText()}），请先处理它");
                return false;
            case EnqueueDisposition.AlreadyRunning:
                AppendLog($"{ipa.NameText} 已在队列中（当前：{enqueued.CurrentStatus.ToText()}），本次点击忽略", LogKind.End, queue.Device);
                ReportStatus(Strings.Format(nameof(Strings.Main_Status_InstallAlreadyQueuedFormat), ipa.NameText, enqueued.CurrentStatus.ToText()));
                break;
            case EnqueueDisposition.Reset:
                AppendLog($"已重新排入队尾 {ipa.NameText}", LogKind.End, queue.Device);
                ReportStatus(Strings.Format(nameof(Strings.Main_Status_RequeuedFormat), queue.Device.ShortName, ipa.NameText));
                break;
            default:
                AppendLog($"已入队（等待中）{ipa.NameText}", LogKind.End, queue.Device);
                ReportStatus(Strings.Format(nameof(Strings.Main_Status_QueuedFormat), queue.Device.ShortName, ipa.NameText));
                break;
        }

        queue.AddJob(enqueued.Item);
        if (!deferReorder)
        {
            queue.ReorderJobs();   // 2026-11-02：入队后立刻按优先级重排（大包靠上）
            _queue.StartPump(queue.Device.Udid);
        }
        return true;
    }

    /// <summary>多选 / 单选统一的待入队文件集合（多选含被筛选隐藏的已选行）。</summary>
    private List<LibraryRow> GetInstallRows()
    {
        if (IsMultiSelectMode)
        {
            return _libraryView.AllFiles
                .Where(r => r.IsMultiSelected && !r.IsGroup && !string.IsNullOrWhiteSpace(r.BundleId))
                .ToList();
        }

        return SelectedLibraryRow is { IsGroup: false } row && !string.IsNullOrWhiteSpace(row.BundleId)
            ? new List<LibraryRow> { row }
            : new List<LibraryRow>();
    }

    public async Task EnqueueSelectionToDeviceAsync(DeviceQueueViewModel queue)
    {
        var rows = GetInstallRows();
        if (rows.Count == 0)
        {
            ReportStatus(Strings.Main_Status_NoInstallableSelected);
            return;
        }

        var (ready, timedOut) = await CheckBatchFilesReachableAsync(rows);
        if (_shuttingDown) return;
        if (timedOut)
        {
            ReportError(Strings.Format(nameof(Strings.Main_Status_DriveTimedOutFormat), rows[0].FilePath));
            return;
        }
        if (ready.Count == 0)
        {
            ReportError(Strings.Main_Status_NoMissingFreeSelected);
            return;
        }

        var count = 0;
        foreach (var row in ready)
            if (TryEnqueueRowAsync(queue, row, fileExistsChecked: true, deferReorder: true)) count++;
        if (count > 0)
        {
            queue.ReorderJobs();
            _queue.StartPump(queue.Device.Udid);
            ReportStatus(Strings.Format(nameof(Strings.Main_Status_BatchQueuedSingleFormat), queue.Device.ShortName, count));
        }
    }

    public async Task EnqueueSelectionToAllOnlineAsync()
    {
        var targets = Devices.Where(d => d.Device.Online).ToList();
        if (targets.Count == 0)
        {
            ReportStatus(Strings.Main_Status_NoOnlineDevices);
            return;
        }

        var rows = GetInstallRows();
        if (rows.Count == 0)
        {
            ReportStatus(Strings.Main_Status_NoInstallableSelected);
            return;
        }

        var (ready, timedOut) = await CheckBatchFilesReachableAsync(rows);
        if (_shuttingDown) return;
        if (timedOut)
        {
            ReportError(Strings.Format(nameof(Strings.Main_Status_DriveTimedOutFormat), rows[0].FilePath));
            return;
        }
        if (ready.Count == 0)
        {
            ReportError(Strings.Main_Status_NoMissingFreeSelected);
            return;
        }

        var count = 0;
        foreach (var queue in targets)
        {
            var deviceAdded = 0;
            foreach (var row in ready)
                if (TryEnqueueRowAsync(queue, row, fileExistsChecked: true, deferReorder: true)) deviceAdded++;
            if (deviceAdded > 0)
            {
                queue.ReorderJobs();
                _queue.StartPump(queue.Device.Udid);
                count += deviceAdded;
            }
        }
        ReportStatus(Strings.Format(nameof(Strings.Main_Status_BatchQueuedMultiFormat), ready.Count, targets.Count, count));
    }

    public async Task EnqueueSelectionToUdidsAsync(IEnumerable<string> udids)
    {
        var set = new HashSet<string>(udids, StringComparer.OrdinalIgnoreCase);
        if (set.Count == 0)
        {
            ReportStatus(Strings.Main_Status_NoDevicesSelected);
            return;
        }

        var targets = Devices.Where(d => d.Device.Online && set.Contains(d.Device.Udid)).ToList();
        if (targets.Count == 0)
        {
            ReportStatus(Strings.Main_Status_NoOnlineDevices);
            return;
        }

        var rows = GetInstallRows();
        if (rows.Count == 0)
        {
            ReportStatus(Strings.Main_Status_NoInstallableSelected);
            return;
        }

        var (ready, timedOut) = await CheckBatchFilesReachableAsync(rows);
        if (_shuttingDown) return;
        if (timedOut)
        {
            ReportError(Strings.Format(nameof(Strings.Main_Status_DriveTimedOutFormat), rows[0].FilePath));
            return;
        }
        if (ready.Count == 0)
        {
            ReportError(Strings.Main_Status_NoMissingFreeSelected);
            return;
        }

        var count = 0;
        foreach (var queue in targets)
        {
            var deviceAdded = 0;
            foreach (var row in ready)
                if (TryEnqueueRowAsync(queue, row, fileExistsChecked: true, deferReorder: true)) deviceAdded++;
            if (deviceAdded > 0)
            {
                queue.ReorderJobs();
                _queue.StartPump(queue.Device.Udid);
                count += deviceAdded;
            }
        }
        ReportStatus(Strings.Format(nameof(Strings.Main_Status_BatchQueuedMultiFormat), ready.Count, targets.Count, count));
    }
}

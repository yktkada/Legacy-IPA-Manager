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
using IdeviceGui.Services.Security;
using IdeviceGui.ViewModels.Backups;
using IdeviceGui.ViewModels.DeviceFiles;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using GridColumnState = IdeviceGui.ViewModels.Library.GridColumnState;

namespace IdeviceGui.ViewModels;

internal sealed partial class MainViewModel : ObservableObject, IImportPipeHandler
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
    private readonly IAfcHelper _afc;
    private AppBackupViewModel? _backups;
    private DeviceFilesViewModel? _deviceFiles;
    private readonly ReadbackService _readback;
    private readonly QueueService _queue;
    // P2-A3：队列与备份服务共用同一每 UDID 操作闸，保证安装/卸载与备份/恢复/提取双向互斥
    private readonly DeviceOperationGate _deviceOperationGate = new();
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
    /// <summary>设备档案库后台打开任务（由 StartupDatabasePrewarm 并行启动，使用前按需等待，不阻塞首屏）。</summary>
    private Task<DeviceProfileDatabase?>? _deviceProfilesTask;
    /// <summary>zh-CN 拼音排序 ICU 预热任务（首排前 await，已完成为零开销同步返回）。</summary>
    private Task _alphabetWarmupTask = Task.CompletedTask;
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

    /// <summary>点设备页签停留 800 ms 后隐藏终态进度填充（docs/07 §3.10）。</summary>
    private DispatcherTimer? _progressHideTimer;
    private FileLog? _fileLog;
    private string? _dbError;
    private string? _dbErrorLog;
    internal string? DatabaseError => _dbError;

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
    private readonly object _pipeGate = new();
    private bool _pipeShutdown;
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
    private string? _lastInstalledMarkerUdid;
    private long _lastInstalledMarkerDataVersion = -1;
    private IReadOnlyList<InstalledApp>? _lastInstalledMarkerRef;
    private int _lastInstalledMarkerCount = -2;
    private string _lastInstalledMarkerContentSig = "";
    // 已装查找表缓存：版本/内容未变时不再每次 150 ms 进度刷新都重建 ToLookup（键与上次全量标记一致才复用）。
    private Dictionary<string, InstalledApp>? _cachedInstalledLookup;
    private bool _cachedInstalledLookupValid;
    private string? _cachedInstalledLookupUdid;
    private long _cachedInstalledLookupDataVersion = -1;
    private IReadOnlyList<InstalledApp>? _cachedInstalledLookupRef;
    private int _cachedInstalledLookupCount = -2;
    private string _cachedInstalledLookupContentSig = "";
    private int _lastGroupMarkerListGen = -1;
    private long _rowsByBundleDataVersion = -1;
    private Dictionary<string, List<LibraryRow>>? _rowsByBundleCache;
    private readonly HashSet<LibraryRow> _lastMarkedRows = new();
    private readonly HashSet<LibraryRow> _lastInstalledMarkedRows = new();
    private readonly HashSet<string> _lastMarkedGroupBundles = new(StringComparer.OrdinalIgnoreCase);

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

    private AppleIdFilterSnapshot _uiVaultSnapshot = AppleIdFilterSnapshot.Empty;

    private AppleIdFilterSnapshot GetUiVaultSnapshot()
    {
        var ver = _appleIdVault.Version;
        var cur = Volatile.Read(ref _uiVaultSnapshot);
        if (cur.Version == ver)
            return cur;
        var next = _appleIdVault.BuildFilterSnapshot();
        var latest = Volatile.Read(ref _uiVaultSnapshot);
        if (next.Version >= latest.Version)
            Volatile.Write(ref _uiVaultSnapshot, next);
        return next;
    }

    private LibraryRow? _selectedRow;
    private readonly Stopwatch _libraryUiClock = Stopwatch.StartNew();
    private long _lastLibraryUiRefreshMs;
    private IDisposable? _libraryRefreshThrottleTimer;
    private readonly VirtualLibraryList _libraryRows = new();

    // 多选模式（2026-11-07）：仅本次运行；选中状态在 LibraryRow.IsMultiSelected 上。
    private bool _isMultiSelectMode;
    private int _multiSelectedCount;
    // 当前 LibraryRows 末尾是否含“隐藏但已选”追加行（含分隔线）：进入/退出多选与拖拽起手据此决定是否重建或回退全量索引。
    private bool _hasAppendedSelectedRows;
    // _visibleFilteredRows/_visibleRowIndexByRow 是否仍与当前 LibraryRows（忽略组行）一致；组折叠快路径改行序列时置脏。
    private bool _visibleScopeValid;
    // 可见缓存失效（如组折叠快路径/含追加选中行）时，首次拖拽起手构建的完整 scope 索引缓存；SetLibraryRows 换行序列即失效。
    private IReadOnlyList<LibraryRow>? _dragFallbackScopeRows;
    private Dictionary<LibraryRow, int>? _dragFallbackScopeIndexByRow;
    private IReadOnlyList<LibraryRow> _visibleFilteredRows = Array.Empty<LibraryRow>();
    private Dictionary<LibraryRow, int> _visibleRowIndexByRow = new();
    private IReadOnlyList<LibraryRow> _dragScopeRows = Array.Empty<LibraryRow>();
    private Dictionary<LibraryRow, int> _dragScopeIndexByRow = new();
    private HashSet<LibraryRow> _dragBaseSelection = new();
    private int _dragAnchorIndex = -1;
    private int _dragPrevFirst = -1;
    private int _dragPrevLast = -1;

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
    private readonly object _deviceRefreshWaitGate = new();
    private List<TaskCompletionSource>? _pendingFullRefreshWaiters;

    /// <summary>连续"设备在列表里但探测失败"的次数：用于把轮询间隔退避，避免每 2 s 全量刷新 + 刷屏（审查 A5）。</summary>
    private int _deviceProbeFailStreak;

    /// <summary>资料库行高（2026-11-01 用户定：设置键 Grid.RowHeight，默认 32，夹紧 16–48）。</summary>
    private double _libraryRowHeight = 32;
    private string _libraryCountText = "";
    private long _librarySortRequestSeq;
    private long _lastAppliedLibrarySortSeq;
    internal long LibrarySortRequestSeq => Volatile.Read(ref _librarySortRequestSeq);
    internal long LastAppliedLibrarySortSeq => Volatile.Read(ref _lastAppliedLibrarySortSeq);


    /// <summary>「全量重扫」的下一次扫描口径：UI 线程置位、扫描启动时读走并复位（不跨调用残留）。</summary>
    private volatile bool _forceReparseForNextScan;

    // M4-a：分批上屏统计
    private int _parsedBatchCount;
    private int _parsedBatchRows;

    // 扫描互斥（P1-10/P1-12）：统一保护 _manualScanRunning 与 _activeScanTask 状态转移
    private readonly object _scanGate = new();
    // 手动快速刷新互斥（1 = 正在扫/删缺失/改扫描根）：连点只跑一轮
    private int _manualScanRunning;
    private Task? _activeDeleteMissingTask;

    // 后台 DB 任务跟踪与坏库恢复栅栏（P1-09/P1-11）
    private int _dbBgTaskCount;
    private readonly object _dbBgTasksLock = new();
    private readonly HashSet<Task> _dbBgTasks = new();
    private bool _dbBgShutdownIncomplete;
    private bool _backupShutdownIncomplete;
    private volatile bool _dbRecoveryBarrier;
    private volatile bool _dbRecoveryAborted;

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
    private bool _statusIsRoutine;
    private DateTime _errorStickyUntilUtc;
    private readonly ConcurrentDictionary<string, DateTime> _timedOutRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _inFlightRootProbes = new(StringComparer.OrdinalIgnoreCase);
    internal Func<string, bool>? FileExistsProbeForTest { get; set; }
    internal TimeSpan? SingleFileProbeTimeoutForTest { get; set; }
    internal TimeSpan? BatchFileProbeTimeoutForTest { get; set; }
    internal int ActiveInFlightProbeCountForTest => _inFlightRootProbes.Count;

    /// <summary>底部重要提示历史（最新一条在最下方，仅保留最近 50 条）。</summary>
    public ObservableCollection<StatusNotice> StatusHistory { get; } = new();

    public bool HasStatusHistory => StatusHistory.Count > 0;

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

    public bool StatusIsRoutine
    {
        get => _statusIsRoutine;
        private set => SetProperty(ref _statusIsRoutine, value);
    }

    /// <summary>当前正在跑的扫描任务（启动扫描 / 手动刷新都登记，关窗要等它）。</summary>
    private Task? _activeScanTask;

    /// <summary>关窗时扫描没在宽限内收尾：此时不要 Dispose 库，交给进程退出（审核 P1-4）。</summary>
    private bool _scanShutdownIncomplete;

    private DeviceQueueViewModel? _selectedDevice;
    private bool _initialized;
    private volatile bool _shuttingDown;
    private readonly AppleIdVault _appleIdVault;
    private int _appleIdVaultLoaded;
    internal bool AppleIdVaultDecryptFailed => _appleIdVault.DecryptFailed;
    private Task<StartupDatabasePrewarmResult>? _dbPrewarmTask;
    private PrewarmStage1Snapshot? _prewarmedStage1;
    private LayoutState? _prewarmedLayout;
    private IReadOnlyList<GridColumnState>? _prewarmedColumns;
    private bool _quickCheckDeferred;

    /// <summary>两阶段首屏加载阈值（用户拍板 2026-12-13：总记录数 &gt; 500 启用两阶段上屏）。</summary>
    internal const int TwoStagePreloadThreshold = Services.LibraryStage1Loader.TwoStagePreloadThreshold;

    /// <summary>两阶段首屏加载阶段 1 预览行数（填满可视区并顺带预热 LibraryGrid 虚拟化模板）。</summary>
    internal const int TwoStageInitialLimit = Services.LibraryStage1Loader.TwoStageInitialLimit;

    public MainViewModel(ICliRunner cli, IAfcHelper afc,
        string? scanRootOverride = null, IUiTimer? uiTimer = null, string? pipeNameOverride = null,
        Task<StartupDatabasePrewarmResult>? dbPrewarmTask = null)
    {
        _cli = cli;
        _afc = afc;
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
        _queue = new QueueService(cli, afc, _readback, _queueEvents, _log, _deviceOperationGate);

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
            () => !IsDbAccessBlocked && !IsScanBusy());   // 手动快速刷新（扫描/调根中禁用，P2-6 / M4-2）
        RescanCommand.Failed += ReportError;

        // 全量重扫（2026-10-31 用户要）：连已成功的行也重新解析，补旧版本入库后为空的深字段
        RescanAllCommand = new AsyncRelayCommand(ManualRescanAllAsync,
            () => !IsDbAccessBlocked && !IsScanBusy());
        RescanAllCommand.Failed += ReportError;

        // 全局未处理异常（App 级）也进状态栏 + 日志。事件可能来自任意线程（AppDomain / 线程池），
        // 所以 ReportError 内部会先切回 UI 线程；用方法引用是为了关窗时能退订（审核 P1-2）。
        App.UnhandledErrorReported += OnUnhandledError;
        _appleIdVault = new AppleIdVault(AppPaths.DataDirectory, msg => _log.Report(LogLine.Detail(msg)));
        _libraryView.VaultSnapshotProvider = GetUiVaultSnapshot;
        LibraryRow.PackageMetaLookup = packageId =>
        {
            var entry = _appleIdVault.GetPackageMeta(packageId);
            return entry is null ? null : (entry.AppleId, entry.PurchaseDate);
        };
        LibraryRow.HasMyAppleIdsLookup = () => _appleIdVault.HasMyAppleIds;
        LibraryRow.IsMyAppleIdLookup = id => _appleIdVault.IsMyAppleId(id);
        LibraryRow.IsMyPackageAccountLookup = packageId => packageId > 0 && GetUiVaultSnapshot().IsMyPackage(packageId);

        Views.AppTheme.ThemeChanged += OnAppThemeChanged;
    }

    public ObservableCollection<DeviceQueueViewModel> Devices { get; } = new();

    /// <summary>设备页签自定义顺序（设置键 Device.TabOrder，UDID 列表；2026-12-30 支持拖动排序）。</summary>
    private List<string> _deviceTabOrder = [];
    private readonly HashSet<string> _devicePowerInFlight = new(StringComparer.Ordinal);
    /// <summary>当前仍连接但已判定为不支持的早期协议设备（UDID → 显示名；不入页签、不计入探测失败退避）。</summary>
    private readonly Dictionary<string, string> _unsupportedDevices = new(StringComparer.Ordinal);

    /// <summary>设备页签栏空态文案：存在被忽略的早期设备时显式提示数量与名称。</summary>
    public string DeviceStripEmptyText => _unsupportedDevices.Count == 0
        ? Strings.Main_Device_NoOnlineDevices
        : Strings.Format(
            nameof(Strings.Main_Device_NoSupportedDevicesIgnoredFormat),
            _unsupportedDevices.Count,
            string.Join(", ", _unsupportedDevices.Values));

    private bool PruneUnsupportedDevices(IReadOnlySet<string> seen)
    {
        if (_unsupportedDevices.Count == 0)
            return false;

        List<string>? toRemove = null;
        foreach (var udid in _unsupportedDevices.Keys)
        {
            if (!seen.Contains(udid))
                (toRemove ??= []).Add(udid);
        }
        if (toRemove is null)
            return false;

        foreach (var udid in toRemove)
            _unsupportedDevices.Remove(udid);
        return true;
    }

    public AppBackupViewModel Backups => _backups ??= AppBackupViewModel.CreateForMain(
        _cli,
        _afc,
        _queue.IsRunning,
        (p, ct) =>
        {
            if (IsDbAccessBlocked || _scanner is null)
                return Task.FromResult(new ImportFileResult(false, "busy"));
            return TrackBackgroundDbTask(() => _scanner.ImportFileAsync(p, ct));
        },
        (msg, isErr) =>
        {
            if (isErr) ReportError(msg, device: SelectedDevice?.Device);
            else ShowStatus(msg, recordHistory: msg.Contains("完成") || msg.Contains("已备份") || msg.Contains("已恢复") || msg.Contains("已提取") || msg.Contains("已删除") || msg.Contains("Backed up") || msg.Contains("Restored") || msg.Contains("Extracted") || msg.Contains("Deleted"));
        },
        msg => AppendLog(msg, LogKind.Detail, SelectedDevice?.Device),
        () => SelectedDevice?.Device,
        _deviceOperationGate,
        () => _backupFlushToDisk,
        () => string.Equals(_ipaExtractMode, SshTarIpaExtractor.ModeSshTar, StringComparison.OrdinalIgnoreCase),
        SshTarIpaExtractor.ExtractAsync,
        (device, label, bundleId, cancelAction) =>
        {
            var queue = Devices.FirstOrDefault(d => string.Equals(d.Device.Udid, device.Udid, StringComparison.OrdinalIgnoreCase)) ?? SelectedDevice;
            return queue?.AddExternalJob(label, bundleId, cancelAction);
        },
        CaptureLibraryCheckmarkKeys);

    public DeviceFilesViewModel DeviceFiles => _deviceFiles ??= new DeviceFilesViewModel(
        _afc,
        (msg, isErr) =>
        {
            if (isErr) ReportError(msg, device: SelectedDevice?.Device);
            else ShowStatus(msg);
        },
        (msg, isErr) => AppendLog(msg, isErr ? LogKind.Error : LogKind.Detail, SelectedDevice?.Device));

    public bool IsDeviceFilesSubMode => _deviceFiles?.IsCurrentDeviceFilesSubMode == true;

    internal void SetDeviceFilesSubMode(bool isFilesMode)
    {
        var filesVm = DeviceFiles;
        filesVm.NotifySelectedDeviceChanged(_selectedDevice);
        filesVm.SetCurrentDeviceSubMode(isFilesMode);
        if (isFilesMode)
        {
            ClearDeviceAppsSelection();
            ExitDeviceAppsMultiSelect();
        }
        filesVm.SetViewActive(_isDeviceAppsMode && _backups?.IsActive != true && isFilesMode);
        OnPropertyChanged(nameof(IsDeviceFilesSubMode));
        OnPropertyChanged(nameof(IsDeviceAppsEmptyHintVisible));
    }

    private IReadOnlySet<InstalledCheckmarkMatchKey> CaptureLibraryCheckmarkKeys()
    {
        var set = new HashSet<InstalledCheckmarkMatchKey>();
        foreach (var row in _libraryView.AllFiles)
        {
            if (row.IsGroup || !row.ExistsFlag) continue;
            var key = InstalledCheckmarkMatchKey.TryCreate(
                row.Name,
                row.BundleId,
                row.PackageVersionForQueue);
            if (key is { } k) set.Add(k);
        }
        return set;
    }

    /// <summary>
    /// 资料库网格的稳定虚拟数据源（A1 / P2-14）：始终暴露同一个 <see cref="VirtualLibraryList"/> 实例，
    /// O(1) 替换底层只读切片并复用 <c>DataGridRow</c> 容器；<c>IndexOf</c> 借助索引表降为 O(1)。
    /// </summary>
    public IReadOnlyList<LibraryRow> LibraryRows => _libraryRows;

    private bool _jumpIndexDirty;
    private Dictionary<LibraryRow, int>? _fullRowIndexByRow;

    private void SetLibraryRows(
        IReadOnlyList<LibraryRow> rows,
        Dictionary<LibraryRow, int>? indexMap = null,
        bool notifyJumpBuckets = true)
    {
        if (!ReferenceEquals(indexMap, _fullRowIndexByRow))
            _fullRowIndexByRow = null;
        // 行序列变化后旧的拖拽 scope 缓存不再对应当前 LibraryRows，置空并在下次起手按需重建。
        _dragFallbackScopeRows = null;
        _dragFallbackScopeIndexByRow = null;
        if (_libraryRows.ReplaceAll(rows, indexMap))
        {
            // 行序列已变化：可见筛选缓存不再保证与当前 LibraryRows 一致；完整构建方在 SetLibraryRows 后显式置回有效。
            _visibleScopeValid = false;
            OnPropertyChanged(nameof(IsLibraryEmptyHintVisible));
            if (notifyJumpBuckets)
            {
                _jumpIndexDirty = false;
                JumpBucketsChanged?.Invoke();
            }
            else
            {
                _jumpIndexDirty = true;
                // 布局已脱离预计算 JumpIndex 对应的行序列（组折叠快路径）：立即失效，避免后续字母桶使用陈旧桶索引
                _precomputedJumpCounts = null;
                _precomputedJumpFirstIndices = null;
            }
        }
    }

    /// <summary>
    /// P2-MV-P2-02：渐进接管期间保持 _precomputedJump* 直到 Phase 2 Add 任务真正完成（或取消/被接管），
    /// 避免接管窗口内点字母桶落回 UI 线程全表扫描；仅当字段仍指向本次数组时清空，防止误清后续重建的新数组。
    /// </summary>
    private async Task ClearPrecomputedJumpAfterProgressiveAsync(
        Task<bool> progressiveTask,
        int[] counts,
        int[] firstIndices)
    {
        try
        {
            await progressiveTask.ConfigureAwait(true);
        }
        catch
        {
            // 异常由 ObserveTaskQuietly 统一观察；这里只负责收尾清空
        }
        if (ReferenceEquals(_precomputedJumpCounts, counts) &&
            ReferenceEquals(_precomputedJumpFirstIndices, firstIndices))
        {
            _precomputedJumpCounts = null;
            _precomputedJumpFirstIndices = null;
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

    internal void EnsureJumpIndexFreshIfNeeded(int[] counts, int[] firstIndices)
    {
        if (!_jumpIndexDirty) return;
        BuildActiveJumpIndex(counts, firstIndices);
    }

    internal void BuildActiveJumpIndex(int[] counts, int[] firstIndices)
    {
        if (!IsDeviceAppsMode && _precomputedJumpCounts is not null && _precomputedJumpFirstIndices is not null)
        {
            Array.Copy(_precomputedJumpCounts, counts, counts.Length);
            Array.Copy(_precomputedJumpFirstIndices, firstIndices, firstIndices.Length);
            _jumpIndexDirty = false;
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
            _jumpIndexDirty = false;
        }
        _lastJumpIndexMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
    }

    /// <summary>左侧当前视图：false = 资料库，true = 当前设备的用户 App（系统 App 不展示）。</summary>
    public bool IsCustomGroupSelected =>
        !IsDeviceAppsMode && !string.Equals(_activeGroupName, AllGroupLabel, StringComparison.Ordinal);

    public IReadOnlyList<QueueColumnSetting> QueueColumnSettings => _queueColumnSettings;

    private void ApplyQueueColumnsToDevices()
    {
        var visible = QueueColumns.OrderedVisible(_queueColumnSettings);
        foreach (var device in Devices) device.ApplyQueueColumns(visible);
        OnPropertyChanged(nameof(QueueColumnSettings));
    }

    /// <summary>资料库行高（DIP）；写入即持久化到 <c>Grid.RowHeight</c>（经串行设置队列落库，不阻塞 UI）。</summary>
    public double LibraryRowHeight
    {
        get => _libraryRowHeight;
        set
        {
            var clamped = Math.Clamp(value, LibraryPrefs.MinRowHeight, LibraryPrefs.MaxRowHeight);
            if (!SetProperty(ref _libraryRowHeight, clamped)) return;
            if (System.Windows.Application.Current is { } app)
                IdeviceGui.Views.AppTheme.ApplyFontSizeResources(app.Resources, _themeConfig.FontSize, clamped);
            if (_db is null) return;
            SaveSetting(LibraryPrefs.RowHeightSettingKey, LibraryPrefs.FormatRowHeight(clamped));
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
    private string? _lastSpoofedVersionKey;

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

        if (DeviceCompat.IsSuspectedSpoofedIos11OrLater(device?.HardwareModel, device?.Version))
        {
            var spoofKey = $"{device?.Udid}|{device?.HardwareModel}|{device?.Version}";
            if (!string.Equals(_lastSpoofedVersionKey, spoofKey, StringComparison.Ordinal))
            {
                _lastSpoofedVersionKey = spoofKey;
                AppendLog($"检测到 32 位设备 {device?.HardwareModel} 报告 iOS {device?.Version}，疑似修改版本号，已跳过 arm64 限制", LogKind.Detail, device);
            }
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
            if (_isDeviceAppsMode)
            {
                DeviceApps.Clear();
                _deviceAppsSignature = "";
                ClearDeviceAppsSelection();
                ExitDeviceAppsMultiSelect();
            }
            OnPropertyChanged(nameof(HasSelectedDevice));
            _backups?.NotifySelectedDeviceChanged();
            _deviceFiles?.NotifySelectedDeviceChanged(value);
            if (_deviceFiles is not null)
                _deviceFiles.SetViewActive(_isDeviceAppsMode && _backups?.IsActive != true && _deviceFiles.IsCurrentDeviceFilesSubMode);
            OnPropertyChanged(nameof(IsDeviceFilesSubMode));
            OnPropertyChanged(nameof(IsDeviceAppsEmptyHintVisible));
            OnPropertyChanged(nameof(DeviceAppsEmptyHintText));
            SyncLibraryDeviceContext();
            if (_compatFilterMode != CompatFilterMode.Off) TriggerInteractiveRebuild("compat");
            if (_isDeviceAppsMode)
            {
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
    public Task RefreshDevicesForInstallDialogAsync() => RefreshDevicesCoreAsync(incremental: false, waitForFullCompletion: true);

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
        // P3-01：非多选模式且计数已为 0（ClearMultiSelection 已清掉所有行勾选）时无需扫 100k 行
        if (!_isMultiSelectMode && _multiSelectedCount == 0) return;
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
        var rebuild = false;
        if (!IsMultiSelectMode)
        {
            // 退出多选：只有当前确实显示着“隐藏但已选”的追加行/分隔线时，显示行才发生变化需要重建；
            // 仅选中可见行时各行的 IsMultiSelected 绑定已原地清色，无需整库重建（P2）。
            rebuild = _hasAppendedSelectedRows;
            ClearMultiSelection(rebuild: false);
        }
        // 进入多选不改变 LibraryRows 序列（行样式由 LibraryRow.IsMultiSelected 触发），不再无条件 100k 重建。
        if (rebuild) TriggerInteractiveRebuild("multiselect");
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
        var visibleInFilter = IsRowInVisibleFilter(row);
        row.IsMultiSelected = !row.IsMultiSelected;
        _multiSelectedCount += row.IsMultiSelected ? 1 : -1;
        NotifyMultiSelectionChanged();
        if (!row.IsMultiSelected && !visibleInFilter)
            TriggerInteractiveRebuild("multiselect");
        if (measure)
        {
            Services.PerfProbeLog.WritePhase(
                "C8-MultiSelect",
                $"action=click selected={_multiSelectedCount} elapsed_us={Services.PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
        }
        return true;
    }

    /// <summary>
    /// 当前筛选后可见文件行（不含组行与末尾追加的隐藏已选行）。
    /// 可见缓存有效时复用缓存；已失效（组折叠快路径改了行序列）时以当前 LibraryRows 为准，避免使用过期缓存。
    /// </summary>
    private IEnumerable<LibraryRow> EnumerateVisibleFilterRows()
    {
        if (_visibleScopeValid)
        {
            foreach (var row in _visibleFilteredRows)
            {
                if (!row.IsGroup) yield return row;
            }
            yield break;
        }
        for (var i = 0; i < _libraryRows.Count; i++)
        {
            var row = _libraryRows[i];
            if (row.IsAppendedSeparator) break;
            if (row.IsGroup) continue;
            yield return row;
        }
    }

    /// <summary>指定文件行是否属于当前筛选后的可见集（不含组行与追加的隐藏已选行/分隔线）。</summary>
    private bool IsRowInVisibleFilter(LibraryRow row)
    {
        if (_visibleScopeValid) return _visibleRowIndexByRow.ContainsKey(row);
        if (_hasAppendedSelectedRows || row.IsAppendedSeparator) return false;
        if (_fullRowIndexByRow is { } fullIndex &&
            fullIndex.TryGetValue(row, out var fullMapped) &&
            (uint)fullMapped < (uint)_libraryRows.Count &&
            ReferenceEquals(_libraryRows[fullMapped], row))
        {
            return true;
        }
        for (var i = 0; i < _libraryRows.Count; i++)
        {
            var item = _libraryRows[i];
            if (item.IsAppendedSeparator) break;
            if (ReferenceEquals(item, row)) return !item.IsGroup;
        }
        return false;
    }

    /// <summary>
    /// 多选拖动开始：记录拖拽前基线；拖动范围按“每行切换”计算，而不是只选中。
    /// </summary>
    public bool BeginDragSelection(LibraryRow anchor)
    {
        if (!IsMultiSelectMode || anchor.IsGroup || anchor.IsAppendedSeparator) return false;

        // 无追加选中行且可见索引仍与当前行序列一致（含开启分组时）→ 直接复用缓存，避免每次起手重建 100k 索引。
        if (_visibleRowIndexByRow.TryGetValue(anchor, out var anchorIndex) &&
            _visibleScopeValid &&
            !_hasAppendedSelectedRows)
        {
            _dragScopeRows = _visibleFilteredRows;
            _dragScopeIndexByRow = _visibleRowIndexByRow;
        }
        // 可见缓存已脏（组折叠快路径改行序列）或含隐藏追加行：复用上次同序列构建的 scope 缓存，避免每次起手全量重建。
        else if (_dragFallbackScopeRows is not null &&
                 _dragFallbackScopeIndexByRow is not null &&
                 _dragFallbackScopeIndexByRow.TryGetValue(anchor, out anchorIndex))
        {
            _dragScopeRows = _dragFallbackScopeRows;
            _dragScopeIndexByRow = _dragFallbackScopeIndexByRow;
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
            _dragFallbackScopeRows = scope;
            _dragFallbackScopeIndexByRow = scopeIndex;
        }

        // 零选中（常见“直接拖拽框选”起手）直接复用空基线集合，不扫描全库 AllFiles。
        if (_multiSelectedCount == 0)
        {
            _dragBaseSelection.Clear();
        }
        else
        {
            _dragBaseSelection = _libraryView.AllFiles
                .Where(r => !r.IsGroup && r.IsMultiSelected)
                .ToHashSet();
        }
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

    /// <summary>进入资料库多选并选中上一行与当前行（Ctrl+点击自动切换多选）。</summary>
    public void EnterLibraryMultiSelectWithPair(LibraryRow? previous, LibraryRow current)
    {
        if (current.IsGroup || current.IsAppendedSeparator) return;
        if (!IsMultiSelectMode)
        {
            IsMultiSelectMode = true;
        }
        if (previous is not null && !previous.IsGroup && !previous.IsAppendedSeparator && !ReferenceEquals(previous, current))
        {
            if (!previous.IsMultiSelected)
            {
                previous.IsMultiSelected = true;
                _multiSelectedCount++;
            }
        }
        if (!current.IsMultiSelected)
        {
            current.IsMultiSelected = true;
            _multiSelectedCount++;
        }
        NotifyMultiSelectionChanged();
    }

    /// <summary>进入资料库多选并连选 <paramref name="anchor"/> 至 <paramref name="current"/> 区间（Shift+点击）。</summary>
    public void EnterLibraryMultiSelectRange(LibraryRow? anchor, LibraryRow current)
    {
        if (current.IsGroup || current.IsAppendedSeparator) return;
        if (!IsMultiSelectMode)
            IsMultiSelectMode = true;

        var visible = EnumerateVisibleFilterRows().ToList();
        var effectiveAnchor = anchor is not null && !anchor.IsGroup && !anchor.IsAppendedSeparator ? anchor : current;
        MultiSelectInputHelper.SelectRange(
            visible,
            effectiveAnchor,
            current,
            static r => r.IsGroup || r.IsAppendedSeparator,
            (_, selected) => { if (selected) _multiSelectedCount++; });
        NotifyMultiSelectionChanged();
    }

    /// <summary>全选：只选当前筛选后可见的文件行，不含被筛选隐藏后追加到末尾的行。</summary>
    public void SelectAllVisibleLibraryRows()
    {
        if (!IsMultiSelectMode)
            IsMultiSelectMode = true;
        var visibleCount = 0;
        foreach (var row in EnumerateVisibleFilterRows())
        {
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
        if (_multiSelectedCount > 0 || _hasAppendedSelectedRows)
        {
            foreach (var row in _libraryView.AllFiles)
                if (row.IsMultiSelected) row.IsMultiSelected = false;
        }
        _multiSelectedCount = 0;
        NotifyMultiSelectionChanged();
        // 仅当列表末尾还显示着隐藏已选追加行时才重建移除；纯可见行选中只靠属性通知原地清色。
        if (rebuild && _hasAppendedSelectedRows) TriggerInteractiveRebuild("multiselect");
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
        if (_shuttingDown) return;
        var layout = _prewarmedLayout ?? await LoadLayoutAsync();
        if (_shuttingDown) return;
        var columns = _prewarmedColumns ?? await LoadGridColumnsAsync();
        if (_shuttingDown) return;
        _prewarmedLayout = null;
        _prewarmedColumns = null;
        onLayoutReady?.Invoke(layout, columns);

        // P3-24：IPC 导入管道不依赖首帧，先于 waitForFirstRender 启动，避免首帧 0.5 s 窗口内外部导入连接被拒。
        if (!_shuttingDown && !_dbRecoveryBarrier && _db is not null && !string.Equals(_pipeNameOverride, "", StringComparison.Ordinal))
        {
            var candidatePipe = new ImportPipeServer(
                this,
                _pipeNameOverride,
                message => _log.Report(LogLine.Detail(message)));
            if (TryAttachAndStartPipeServer(candidatePipe))
                AppendLog($"IPC 管道已启动：{candidatePipe.PipeName}", LogKind.Detail);
            else
                _ = SafeFireAndForget.Run(() => candidatePipe.DisposeAsync().AsTask(), "释放未启用的IPC管道");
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
                lock (_scanGate) _activeScanTask = loadTask;
                await loadTask;
                if (_shuttingDown) return;
                await deviceRefreshTask;
                deviceRefreshAwaited = true;
                if (_shuttingDown) return;
                StartDevicePolling();
                ScheduleDeferredQuickCheck();
                ScheduleDeferredSecondaryIndexes();
                if (!_shuttingDown && _db is { } dbForOutdated)
                {
                    var outdatedCount = await TrackBackgroundDbTask(
                        () => Task.Run(() => PackageStore.CountOutdatedParseVersion(dbForOutdated, IpaScanner.CurrentParseVersion)));
                    if (outdatedCount > 0 && !_shuttingDown)
                    {
                        AppendLog($"检测到 {outdatedCount} 个安装包解析版本低于 v{IpaScanner.CurrentParseVersion}，已自动触发后台补扫（支持断点续扫）", LogKind.Start);
                        ReportStatus(Strings.Format(nameof(Strings.Main_Status_AutoRescanOutdatedFormat), outdatedCount), recordHistory: true);
                        await RunScanTrackedAsync(isStartupScan: true, isBackgroundStartupScan: true);
                    }
                }
            }
            else
            {
                // P2-8 + A1 轻量版：先加载 DB 既有快照上屏（与设备刷新并行），再后台静默增量扫描，首屏不再被扫盘或真机枚举绑架；
                // 冷启动（库为空）时跳过空同步，直接走前台扫描。
                var preloaded = await PreloadLibrarySnapshotFromDatabaseAsync();
                if (_shuttingDown) return;
                await deviceRefreshTask;
                deviceRefreshAwaited = true;
                if (_shuttingDown) return;
                StartDevicePolling();
                ScheduleDeferredQuickCheck();
                ScheduleDeferredSecondaryIndexes();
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

    private bool IsDbAccessBlocked => _shuttingDown || _dbRecoveryBarrier;

    private bool IsScanBusy()
    {
        lock (_scanGate)
            return Volatile.Read(ref _manualScanRunning) != 0 || _activeScanTask is { IsCompleted: false };
    }

    private bool TryAcquireScanSlot()
    {
        lock (_scanGate)
        {
            if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested)
                return false;
            if (Volatile.Read(ref _manualScanRunning) != 0 || _activeScanTask is { IsCompleted: false })
                return false;
            Volatile.Write(ref _manualScanRunning, 1);
            return true;
        }
    }

    private void ReleaseScanSlot()
    {
        lock (_scanGate)
            Volatile.Write(ref _manualScanRunning, 0);
        RunOnUi(System.Windows.Input.CommandManager.InvalidateRequerySuggested);
    }

    internal int BackgroundDbTaskCountForTest => Volatile.Read(ref _dbBgTaskCount);

    internal Task TrackBackgroundDbTaskForTest(Func<Task> action) => TrackBackgroundDbTask(action);

    private bool TryAttachAndStartPipeServer(ImportPipeServer candidate)
    {
        lock (_pipeGate)
        {
            if (_shuttingDown || _pipeShutdown || _dbRecoveryBarrier || _importPipeServer is not null)
                return false;
            _importPipeServer = candidate;
        }

        candidate.Start();
        if (_shuttingDown || _pipeShutdown || _dbRecoveryBarrier)
        {
            var stolen = DetachPipeServer(markShutdown: false);
            if (stolen is not null)
                _ = SafeFireAndForget.Run(() => stolen.DisposeAsync().AsTask(), "关闭竞态启动的IPC管道");
            return false;
        }

        return true;
    }

    private ImportPipeServer? DetachPipeServer(bool markShutdown)
    {
        lock (_pipeGate)
        {
            if (markShutdown) _pipeShutdown = true;
            var pipe = _importPipeServer;
            _importPipeServer = null;
            return pipe;
        }
    }

    private Task TrackBackgroundDbTask(Func<Task> action)
    {
        var placeholder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Increment(ref _dbBgTaskCount);
        lock (_dbBgTasksLock)
            _dbBgTasks.Add(placeholder.Task);

        Task task;
        try
        {
            task = action();
        }
        catch
        {
            CompleteBackgroundDbPlaceholder(placeholder);
            throw;
        }

        if (task.IsCompleted)
        {
            CompleteBackgroundDbPlaceholder(placeholder);
            return task;
        }

        return AwaitAndCompleteBackgroundDbTaskAsync(task, placeholder);
    }

    private async Task AwaitAndCompleteBackgroundDbTaskAsync(Task task, TaskCompletionSource placeholder)
    {
        try
        {
            await task.ConfigureAwait(false);
        }
        finally
        {
            CompleteBackgroundDbPlaceholder(placeholder);
        }
    }

    private Task<T> TrackBackgroundDbTask<T>(Func<Task<T>> action)
    {
        var placeholder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Increment(ref _dbBgTaskCount);
        lock (_dbBgTasksLock)
            _dbBgTasks.Add(placeholder.Task);

        Task<T> task;
        try
        {
            task = action();
        }
        catch
        {
            CompleteBackgroundDbPlaceholder(placeholder);
            throw;
        }

        if (task.IsCompleted)
        {
            CompleteBackgroundDbPlaceholder(placeholder);
            return task;
        }

        return AwaitAndCompleteBackgroundDbTaskAsync(task, placeholder);
    }

    private async Task<T> AwaitAndCompleteBackgroundDbTaskAsync<T>(Task<T> task, TaskCompletionSource placeholder)
    {
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            CompleteBackgroundDbPlaceholder(placeholder);
        }
    }

    private void CompleteBackgroundDbPlaceholder(TaskCompletionSource placeholder)
    {
        bool removed;
        lock (_dbBgTasksLock)
            removed = _dbBgTasks.Remove(placeholder.Task);
        if (removed)
            Interlocked.Decrement(ref _dbBgTaskCount);
        placeholder.TrySetResult();
    }

    private void RegisterBackgroundDbTask(Task task)
    {
        if (task.IsCompleted) return;
        Interlocked.Increment(ref _dbBgTaskCount);
        lock (_dbBgTasksLock)
            _dbBgTasks.Add(task);
        _ = task.ContinueWith(
            t =>
            {
                _ = t.Exception;
                lock (_dbBgTasksLock)
                    _dbBgTasks.Remove(t);
                Interlocked.Decrement(ref _dbBgTaskCount);
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task<bool> WaitForBackgroundDbTasksAsync(TimeSpan timeout)
    {
        var deadline = Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        while (true)
        {
            Task[] snapshot;
            lock (_dbBgTasksLock)
                snapshot = _dbBgTasks.Count == 0 ? Array.Empty<Task>() : _dbBgTasks.ToArray();
            if (snapshot.Length == 0 && Volatile.Read(ref _dbBgTaskCount) == 0)
                return true;

            var remainingTicks = deadline - Stopwatch.GetTimestamp();
            if (remainingTicks <= 0)
                return false;
            var remaining = TimeSpan.FromSeconds((double)remainingTicks / Stopwatch.Frequency);
            if (snapshot.Length == 0)
            {
                var delay = remaining < TimeSpan.FromMilliseconds(10) ? remaining : TimeSpan.FromMilliseconds(10);
                await Task.Delay(delay).ConfigureAwait(true);
                continue;
            }
            try
            {
                var all = Task.WhenAll(snapshot);
                var finished = await Task.WhenAny(all, Task.Delay(remaining)).ConfigureAwait(true);
                if (!ReferenceEquals(finished, all))
                    return false;
            }
            catch
            {
                // 单个任务异常不阻断等待其余后台 DB 任务收尾
            }
        }
    }

    private void ScheduleDeferredQuickCheck()
    {
        if (!_quickCheckDeferred || IsDbAccessBlocked) return;
        _quickCheckDeferred = false;
        var db = _db;
        if (db is null) return;
        var ct = _lifetimeCts.Token;
        _ = TrackBackgroundDbTask(() => Task.Run(() =>
        {
            if (ct.IsCancellationRequested || IsDbAccessBlocked) return;
            var measure = Services.PerfProbeLog.IsEnabled;
            var t0 = measure ? Stopwatch.GetTimestamp() : 0L;
            var status = db.RunQuickCheckStatus(out var detail);
            if (measure)
        {
            Services.PerfProbeLog.WritePhase(
                "B1-DbQuickCheck",
                $"status={status} ok={(status == QuickCheckStatus.Ok ? 1 : 0)} elapsed_us={Services.PerfProbeLog.ElapsedUs(t0, Stopwatch.GetTimestamp())}");
        }
        if (status == QuickCheckStatus.Corrupt && !IsDbAccessBlocked)
        {
            _log.Report(LogLine.Error($"后台数据库快速自检发现损坏：{detail}，开始自动备份并重建新库…"));
            RunOnUi(() => _ = SafeFireAndForget.Run(
                () => RecoverCorruptDatabaseAfterQuickCheckAsync(db, detail),
                "后台坏库自动恢复"));
        }
        else if (status == QuickCheckStatus.Indeterminate && !IsDbAccessBlocked)
        {
            _log.Report(LogLine.Error($"后台数据库快速自检结果不确定（跳过自动重建）：{detail}"));
        }
    }, CancellationToken.None));
}

private int _deferredSecondaryIndexesScheduled;

/// <summary>首屏后后台单事务补建历史库缺失的辅助索引（不占同步 Open 路径；建索引前查询仍合法）。</summary>
private void ScheduleDeferredSecondaryIndexes()
{
    var db = _db;
    if (db is null || IsDbAccessBlocked || db.PendingSecondaryIndexes.Count == 0) return;
    if (Interlocked.Exchange(ref _deferredSecondaryIndexesScheduled, 1) != 0) return;
    _ = TrackBackgroundDbTask(() => Task.Run(() =>
    {
        if (IsDbAccessBlocked) return;
        try
        {
            db.CompletePendingSecondaryIndexes();
        }
        catch (Exception ex)
        {
            _log.Report(LogLine.Detail($"补建数据库辅助索引失败（不影响查询，下次启动重试）：{ex.GetType().Name}: {ex.Message}"));
        }
    }, CancellationToken.None));
}

    private int _recoveringCorruptDb;
    internal TimeSpan? CorruptDbRecoveryDrainTimeoutForTest { get; set; }
    internal bool IsDbRecoveryBarrierActiveForTest => _dbRecoveryBarrier;

    private async Task<bool> WaitForTaskWithRemainingAsync(Task? task, Func<TimeSpan> remaining)
    {
        if (task is null || task.IsCompleted) return true;
        var wait = remaining();
        if (wait <= TimeSpan.Zero) return false;
        try
        {
            var finished = await Task.WhenAny(task, Task.Delay(wait)).ConfigureAwait(true);
            return ReferenceEquals(finished, task);
        }
        catch
        {
            return task.IsCompleted;
        }
    }

    /// <summary>
    /// P2-17 / P1-09：延后 <c>quick_check</c> 发现页级损坏时，先立恢复栅栏阻止新写库入场，
    /// 再请求停稳扫描并等待扫描 / IPC / 设置 / 分组 / 删除缺失 / 后台 DB 任务全部退出；
    /// 若超时则中止自动重建并提示重启修复，绝不在活跃写入者下方换库。
    /// </summary>
    internal async Task RecoverCorruptDatabaseAfterQuickCheckAsync(AppDatabase corruptDb, string detail)
    {
        if (_shuttingDown || _dbRecoveryBarrier || !ReferenceEquals(_db, corruptDb)) return;
        if (Interlocked.CompareExchange(ref _recoveringCorruptDb, 1, 0) != 0) return;

        // 恢复栅栏：在停稳与换库期间阻止新扫描/写库/IPC 入场
        var clearBarrierOnExit = false;
        ImportPipeServer? stoppedPipe = null;
        try
        {
            if (_dbRecoveryBarrier || _shuttingDown || !ReferenceEquals(_db, corruptDb)) return;
            _dbRecoveryBarrier = true;
            if (_shuttingDown || !ReferenceEquals(_db, corruptDb))
            {
                clearBarrierOnExit = true;
                return;
            }

            var drainTimeout = CorruptDbRecoveryDrainTimeoutForTest ?? TimeSpan.FromSeconds(10);
            var drainWatch = Stopwatch.StartNew();
            TimeSpan RemainingDrain()
            {
                var left = drainTimeout - drainWatch.Elapsed;
                return left > TimeSpan.Zero ? left : TimeSpan.Zero;
            }

            CancelIndexPrefetch();
            CancelBackgroundLibraryBuild();
            RequestStopAndSaveScan();

            stoppedPipe = DetachPipeServer(markShutdown: false);
            if (stoppedPipe is not null)
            {
                var pipeDisposeTask = stoppedPipe.DisposeAsync().AsTask();
                if (!await WaitForTaskWithRemainingAsync(pipeDisposeTask, RemainingDrain).ConfigureAwait(true) ||
                    stoppedPipe.HasInFlightRequests)
                {
                    AbortCorruptDbRecovery(detail, Strings.Main_Error_DbRecoveryIpcImportTimeout, "IPC 导入请求未能按时结束");
                    return;
                }
            }

            if (_backups is { } activeBackups)
            {
                activeBackups.CancelAll();
                if (!await activeBackups.WaitForActiveOperationsAsync(RemainingDrain()).ConfigureAwait(true))
                {
                    AbortCorruptDbRecovery(detail, Strings.Main_Error_DbRecoveryBackupTimeout, "备份/恢复操作未能按时结束");
                    return;
                }
            }

            Task? runningScan;
            lock (_scanGate) runningScan = _activeScanTask;
            if (!await WaitForTaskWithRemainingAsync(runningScan, RemainingDrain).ConfigureAwait(true))
            {
                AbortCorruptDbRecovery(detail, Strings.Main_Error_DbRecoveryScanTimeout, "正在运行的扫描未能按时结束");
                return;
            }

            if (!await WaitForTaskWithRemainingAsync(_activeDeleteMissingTask, RemainingDrain).ConfigureAwait(true))
            {
                AbortCorruptDbRecovery(detail, Strings.Main_Error_DbRecoveryDeleteMissingTimeout, "删除缺失记录任务未能按时结束");
                return;
            }

            Task pendingSettings;
            lock (_settingsWriteGate) pendingSettings = _settingsWriteTask;
            if (!await WaitForTaskWithRemainingAsync(pendingSettings, RemainingDrain).ConfigureAwait(true))
            {
                AbortCorruptDbRecovery(detail, Strings.Main_Error_DbRecoverySettingsWriteTimeout, "设置写入任务未能按时结束");
                return;
            }

            Task pendingGroups;
            lock (_groupSaveLock) pendingGroups = _groupSaveTask;
            if (!await WaitForTaskWithRemainingAsync(pendingGroups, RemainingDrain).ConfigureAwait(true))
            {
                AbortCorruptDbRecovery(detail, Strings.Main_Error_DbRecoveryGroupSaveTimeout, "分组保存任务未能按时结束");
                return;
            }

            while (Volatile.Read(ref _inFlightIpcCount) > 0 || (stoppedPipe?.HasInFlightRequests ?? false))
            {
                var left = RemainingDrain();
                if (left <= TimeSpan.Zero)
                {
                    AbortCorruptDbRecovery(detail, Strings.Main_Error_DbRecoveryInFlightIpcTimeout, "在飞 IPC 请求未能按时结束");
                    return;
                }
                await Task.Delay(left < TimeSpan.FromMilliseconds(20) ? left : TimeSpan.FromMilliseconds(20)).ConfigureAwait(true);
            }

            var bgLeft = RemainingDrain();
            if (bgLeft <= TimeSpan.Zero || !await WaitForBackgroundDbTasksAsync(bgLeft).ConfigureAwait(true))
            {
                AbortCorruptDbRecovery(detail, Strings.Main_Error_DbRecoveryBackgroundDbTimeout, "后台数据库读写任务未能按时结束");
                return;
            }

            if (_shuttingDown || !ReferenceEquals(_db, corruptDb))
            {
                if (!_shuttingDown && !ReferenceEquals(_db, corruptDb))
                    clearBarrierOnExit = true;
                return;
            }

            var newDb = await TrackBackgroundDbTask(() => Task.Run(() =>
                AppDatabase.BackupAndRebuildCorrupt(corruptDb, msg => _fileLog?.Write("[DB-Recover] " + msg))))
                .ConfigureAwait(true);

            if (_shuttingDown)
            {
                _dbRecoveryAborted = true;
                newDb.Dispose();
                return;
            }

            _db = newDb;
            CreateScanner(newDb);
            _dbRecoveryBarrier = false;
            _dbRecoveryAborted = false;
            clearBarrierOnExit = true;

            if (!_shuttingDown && stoppedPipe is not null && !string.Equals(_pipeNameOverride, "", StringComparison.Ordinal))
            {
                var restartedPipe = new ImportPipeServer(this, _pipeNameOverride, message => _log.Report(LogLine.Detail(message)));
                if (!TryAttachAndStartPipeServer(restartedPipe))
                    _ = SafeFireAndForget.Run(() => restartedPipe.DisposeAsync().AsTask(), "关闭竞态重建的IPC管道");
            }

            bool hasPendingSettings;
            lock (_settingsWriteGate) hasPendingSettings = _pendingSettingsWrites.Count > 0;
            if (hasPendingSettings)
                _ = SafeFireAndForget.Run(FlushSettingsIgnoreAlreadyReportedAsync, "恢复后保存设置");

            await SyncLibraryAsync(new List<PackageRow>()).ConfigureAwait(true);

            var backupPath = newDb.RecoveredFromCorruptionBackupPath;
            var backupName = !string.IsNullOrWhiteSpace(backupPath) ? Path.GetFileName(backupPath) : "corrupt";
            AppendLog($"后台自检检测到数据库损坏（{detail}），已自动备份为 {backupPath ?? "(无)"} 并重建新库", LogKind.Detail);
            ReportStatus(Strings.Format(nameof(Strings.Main_Status_DbRecoveredFormat), backupName), recordHistory: true);
        }
        catch (Exception ex)
        {
            _dbRecoveryAborted = true;
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_DbUnavailableFormat), ex.Message, AppPaths.DataDirectory),
                logMessage: $"后台坏库自动恢复失败（{detail}）：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            if (clearBarrierOnExit)
                _dbRecoveryBarrier = false;
            Volatile.Write(ref _recoveringCorruptDb, 0);
        }
    }

    private void AbortCorruptDbRecovery(string detail, string uiReason, string logReason)
    {
        _dbRecoveryAborted = true;
        ReportError(
            Strings.Format(
                nameof(Strings.Main_Status_DbUnavailableFormat),
                Strings.Format(nameof(Strings.Main_Error_DbRecoveryRestartHintFormat), uiReason),
                AppPaths.DataDirectory),
            logMessage: $"后台坏库自动恢复已中止（{detail}）：{logReason}，已阻止新写入并跳过换库，请重启程序后修复");
    }

    // ── 界面布局（M4-b1，docs/01 §2 / §2.1） ─────────────────────────────────

    /// <summary>读三栏布局（比例 / 日志隐藏 / 浮层宽度）；库没打开时回默认。</summary>
    internal Task<LayoutState> LoadLayoutAsync() => TrackBackgroundDbTask(() => Task.Run(() => LayoutStore.Load(_db)));

    /// <summary>存三栏布局；失败只写文件日志（布局存不下来不该影响关窗）。</summary>
    internal void SaveLayout(LayoutState state)
    {
        if (_db is { } db) SaveLayout(db, state);
    }

    internal void SaveLayout(AppDatabase db, LayoutState state) =>
        LayoutStore.Save(db, state, line => _fileLog?.Write(line));

    /// <summary>读网格列配置（顺序 / 宽度 / 显隐）；库没打开或没写过 → 默认 10 列（M4-b2）。</summary>
    internal Task<IReadOnlyList<GridColumnState>> LoadGridColumnsAsync() => TrackBackgroundDbTask(() => LibraryColumns.LoadAsync(_db));

    /// <summary>后台存网格列配置：设置页「应用 / 确定」走这里，避免 UI 线程写库。</summary>
    internal Task SaveGridColumnsAsync(IReadOnlyList<GridColumnState> states, bool throwOnError = false) =>
        TrackBackgroundDbTask(() => LibraryColumns.SaveAsync(_db, states, line => _fileLog?.Write(line), throwOnError));

    /// <summary>存网格列配置：关窗时在 Task.Run 内按实际列状态存一次（docs/06 §3.1）。</summary>
    internal void SaveGridColumns(IReadOnlyList<GridColumnState> states)
    {
        if (_db is { } db) SaveGridColumns(db, states);
    }

    internal void SaveGridColumns(AppDatabase db, IReadOnlyList<GridColumnState> states) =>
        LibraryColumns.Save(db, states, line => _fileLog?.Write(line));

    internal void MarkSettingsWriteIncompleteForClosing()
    {
        _settingsWriteIncomplete = true;
    }

    /// <summary>关窗：取消所有泵与子进程，确保不留孤儿进程（B1 判据）；最后关库与文件日志。</summary>
    public async Task ShutdownAsync(Action<string>? reportStep = null, TimeSpan? totalBudget = null)
    {
        if (_shuttingDown) return;
        _shuttingDown = true;
        _backups?.BeginShutdown();
        _deviceFiles?.BeginShutdown();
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
            // P2：CTS 仅由持有任务在 finally 释放，此处仅取消避免竞态 ODE
            try { deviceAppsCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
        }

        foreach (var udid in _reconnectTimers.Keys.ToList())
            CancelReconnectResume(udid);

        CancelIndexPrefetch();   // 后台预热任务进关窗链（2026-11-04 审查 P2）
        CancelBackgroundLibraryBuild();
        IconMemoryCache.Shared.WritePerfSnapshot();
        StartupDatabasePrewarm.DisposeUnconsumedAsync(Interlocked.Exchange(ref _dbPrewarmTask, null));
        DetachAppEvents();
        // P2-04 / 增-02：与窗口布局保存共用总预算（默认 6 s），避免分项超时叠加
        var shutdownBudget = totalBudget ?? TimeSpan.FromSeconds(6);
        var shutdownWatch = Stopwatch.StartNew();
        TimeSpan RemainingBudget(TimeSpan cap)
        {
            var left = shutdownBudget - shutdownWatch.Elapsed;
            if (left <= TimeSpan.Zero) return TimeSpan.Zero;
            return left < cap ? left : cap;
        }

        try
        {
            // P2：先取消生命周期 CTS 与请求停稳扫描，再释放 IPC 服务端，避免在飞扫盘耗尽关窗预算
            try { _lifetimeCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
            RequestStopAndSaveScan();

            var pipeServer = DetachPipeServer(markShutdown: true);
            if (pipeServer is not null)
            {
                reportStep?.Invoke(Strings.Main_Closing_Step_ClosingImportPipe);
                await pipeServer.DisposeAsync().ConfigureAwait(true);
                if (pipeServer.HasInFlightRequests)
                {
                    _ipcShutdownIncomplete = true;
                    AppendShutdownLog("关闭超时：IPC 导入请求仍未完成，跳过库与文件日志的显式释放", LogKind.Detail);
                }
            }

            Task? pendingScan;
            lock (_scanGate) pendingScan = _activeScanTask;
            if (pendingScan is { IsCompleted: false })
            {
                reportStep?.Invoke(Strings.Main_Closing_Step_WaitingScan);
                try
                {
                    var scanWait = RemainingBudget(TimeSpan.FromSeconds(5));
                    var finished = scanWait > TimeSpan.Zero
                        ? await Task.WhenAny(pendingScan, Task.Delay(scanWait)).ConfigureAwait(true)
                        : null;
                    if (!ReferenceEquals(finished, pendingScan))
                    {
                        _scanShutdownIncomplete = true;
                        AppendShutdownLog("关闭超时：扫描仍未完成，跳过库与文件日志的显式释放", LogKind.Detail);
                    }
                }
                catch
                {
                    // 取消导致的异常不阻断关窗
                }
            }

            var pendingDelete = _activeDeleteMissingTask;
            if (pendingDelete is { IsCompleted: false })
            {
                var delWait = RemainingBudget(TimeSpan.FromSeconds(2));
                try
                {
                    var finished = delWait > TimeSpan.Zero
                        ? await Task.WhenAny(pendingDelete, Task.Delay(delWait)).ConfigureAwait(true)
                        : null;
                    if (!ReferenceEquals(finished, pendingDelete))
                    {
                        _dbBgShutdownIncomplete = true;
                        AppendShutdownLog("关闭超时：删除缺失记录任务仍未完成，跳过库与设备档案的显式释放", LogKind.Detail);
                    }
                }
                catch
                {
                    // 取消/异常不阻断关窗
                }
            }

            reportStep?.Invoke(Strings.Main_Closing_Step_StoppingQueues);
            await _queue.ShutdownAsync(RemainingBudget(TimeSpan.FromSeconds(6)));

            // 图标解码任务也要收尾（进度 §5.2 第 8 条）：最多等 2 s 且受关窗总预算约束
            if (!_pendingIcons.IsEmpty && shutdownWatch.Elapsed < shutdownBudget)
                reportStep?.Invoke(Strings.Main_Closing_Step_WaitingIcons);
            for (var i = 0; i < 20 && !_pendingIcons.IsEmpty && shutdownWatch.Elapsed < shutdownBudget; i++)
            {
                await Task.Delay(100).ConfigureAwait(true);
            }

            Task pendingSettings;
            lock (_settingsWriteGate)
            {
                // P2-04：关窗布局/列保存超时（incomplete）后跳过后续 Flush，避免在悬挂写入未收尾时再并发写库；
                // incomplete 同时让 finally 保持连接不 Dispose。
                if (!_settingsWriteIncomplete && _pendingSettingsWrites.Count > 0 && _db is not null && !_dbRecoveryBarrier)
                {
                    var batch = new List<PendingSettingWrite>(_pendingSettingsWrites);
                    _pendingSettingsWrites.Clear();
                    _settingsWriteTask = WriteSettingsBatchAfterAsync(_settingsWriteTask, _db, batch);
                }
                pendingSettings = _settingsWriteTask;
            }
            Task pendingGroups;
            lock (_groupSaveLock) pendingGroups = _groupSaveTask;
            if (!pendingSettings.IsCompleted || !pendingGroups.IsCompleted)
                reportStep?.Invoke(Strings.Main_Closing_Step_SavingSettings);

            if (!pendingSettings.IsCompleted)
            {
                var settingsWait = RemainingBudget(TimeSpan.FromSeconds(2));
                if (settingsWait <= TimeSpan.Zero)
                {
                    _settingsWriteIncomplete = true;
                    AppendShutdownLog("关窗等待设置写入跳过：总预算已耗尽", LogKind.Detail);
                }
                else
                {
                    try { await pendingSettings.WaitAsync(settingsWait).ConfigureAwait(true); }
                    catch (Exception ex)
                    {
                        _settingsWriteIncomplete = true;
                        AppendShutdownLog($"关窗等待设置写入未完成：{ex.GetType().Name}: {ex.Message}", LogKind.Detail);
                    }
                }
            }

            if (!pendingGroups.IsCompleted)
            {
                var groupsWait = RemainingBudget(TimeSpan.FromSeconds(2));
                if (groupsWait <= TimeSpan.Zero)
                {
                    _settingsWriteIncomplete = true;
                    AppendShutdownLog("关窗等待分组写入跳过：总预算已耗尽", LogKind.Detail);
                }
                else
                {
                    try { await pendingGroups.WaitAsync(groupsWait).ConfigureAwait(true); }
                    catch (Exception ex)
                    {
                        _settingsWriteIncomplete = true;
                        AppendShutdownLog($"关窗等待分组写入未完成：{ex.GetType().Name}: {ex.Message}", LogKind.Detail);
                    }
                }
            }

            // S3-P2-5：等待在飞备份/恢复/提取/删除操作收尾，防止与 _db.Dispose() / _fileLog.DisposeAsync() 并发
            if (_backups is { HasActiveOperations: true } activeBackups)
            {
                var backupWait = RemainingBudget(TimeSpan.FromSeconds(3));
                if (backupWait <= TimeSpan.Zero || !await activeBackups.WaitForActiveOperationsAsync(backupWait).ConfigureAwait(true))
                {
                    _backupShutdownIncomplete = true;
                    AppendShutdownLog("关闭超时：备份/恢复操作仍未完成，跳过库与文件日志的显式释放", LogKind.Detail);
                }
            }

            // P1-11：等待所有已登记的后台 DB / DeviceProfile 读写任务收尾，超时则跳过 Dispose 防 ODE
            if (Volatile.Read(ref _dbBgTaskCount) > 0)
            {
                var dbBgWait = RemainingBudget(TimeSpan.FromSeconds(2));
                if (dbBgWait <= TimeSpan.Zero || !await WaitForBackgroundDbTasksAsync(dbBgWait).ConfigureAwait(true))
                {
                    _dbBgShutdownIncomplete = true;
                    AppendShutdownLog("关闭超时：后台数据库读写任务仍未完成，跳过库与设备档案的显式释放", LogKind.Detail);
                }
            }

            // 最后一道兜底：正常情况下取消已杀干净，这里只补漏网的进程树（07 §3.3）
            reportStep?.Invoke(Strings.Main_Closing_Step_KillingProcesses);
            var killed = await Task.Run(IdeviceShared.ProcessRunner.KillAll).ConfigureAwait(true);
            AppendShutdownLog(killed > 0
                ? $"已取消所有队列与子进程：已结束 {killed} 个残留进程"
                : "已取消所有队列与子进程", LogKind.Detail);
        }
        catch (Exception ex)
        {
            AppendShutdownLog("未能关闭队列：" + ex.Message, LogKind.Detail);
        }
        finally
        {
            AppendShutdownLog("程序退出", LogKind.Detail);
            FlushLogBatchNow();   // 复审 P2-G：关窗必须把最后一批日志刷上屏（否则"程序退出"停在 pending）
            if (_queue.ShutdownIncomplete || _scanShutdownIncomplete || _ipcShutdownIncomplete ||
                _settingsWriteIncomplete || _dbBgShutdownIncomplete || _backupShutdownIncomplete ||
                Volatile.Read(ref _recoveringCorruptDb) != 0 || _dbRecoveryBarrier || _dbRecoveryAborted)
            {
                // 泵/扫描/IPC/配置落库/后台 DB 读写或坏库恢复未完成/已中止：此时释放库会让它拿到已释放对象，进程马上退出即可（审核 P1-4 / P1-7 / P1-11）。
            }
            else
            {
                if (_fileLog is not null)
                    await _fileLog.DisposeAsync(RemainingBudget(TimeSpan.FromSeconds(2))).ConfigureAwait(true);
                // 干净退出且所有 DB 写入/释放完成后回写 startup-prefs.ini：让缓存时间戳重新晚于最后一次 DB 写，
                // 下一次启动可直接命中轻量缓存（只看设置变化；崩溃/超时退出不写，自动回落冷开）。
                var shutdownDbPath = _db?.DatabasePath;
                if (_deviceProfilesTask is not null)
                    StartupDatabasePrewarm.DisposeDeviceProfilesWhenCompleted(_deviceProfilesTask);
                _db?.Dispose();
                Services.Imaging.IconBlobStore.CloseDirectory(AppPaths.DataDirectory);
                if (shutdownDbPath is not null)
                {
                    try
                    {
                        var language = _uiLanguage;
                        var theme = _themeConfig;
                        var suppressLowIntegrity = _suppressLowIntegrityWarning;
                        // static-safety-ignore: R18.4-4 仅回写字符串路径 shutdownDbPath，Task.Run 不访问 _db（库已释放）
                        await Task.Run(() => UiLanguage.TryWriteStartupCache(shutdownDbPath, language, theme, suppressLowIntegrity))
                            .ConfigureAwait(true);
                    }
                    catch
                    {
                        // best-effort 启动缓存回写
                    }
                }
            }
            IsShutdownCompletedForTest = true;
        }
    }

    /// <summary>测试用：关闭链路（含队列停止与数据库释放）是否已执行完成。</summary>
    internal bool IsShutdownCompletedForTest { get; private set; }

    /// <summary>测试用：关闭期间是否出现任何未能按时收尾的子系统标记。</summary>
    internal bool HasShutdownIncompleteForTest =>
        _queue.ShutdownIncomplete || _scanShutdownIncomplete || _ipcShutdownIncomplete ||
        _settingsWriteIncomplete || _dbBgShutdownIncomplete || _backupShutdownIncomplete;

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
        CancelAllDevicePrefetches();
        App.UnhandledErrorReported -= OnUnhandledError;
        Views.AppTheme.ThemeChanged -= OnAppThemeChanged;
        LibraryRow.PackageMetaLookup = null;
        LibraryRow.HasMyAppleIdsLookup = null;
        LibraryRow.IsMyAppleIdLookup = null;
        LibraryRow.IsMyPackageAccountLookup = null;
        _libraryView.VaultSnapshotProvider = null;
    }

    internal Func<(int Start, int End)>? VisibleLibraryWindowProvider { get; set; }

    internal void OnAppThemeChanged()
    {
        if (_shuttingDown) return;
        LibraryRow.AdvanceThemeGeneration();
        RefreshDeviceAppsThemeBrushes();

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

    private void RefreshDeviceAppsThemeBrushes()
    {
        for (var i = 0; i < _deviceApps.Count; i++)
            _deviceApps[i].RefreshThemeBrushes();
    }

    /// <summary>异常统一出口：状态红字 + 历史 + 日志（带 6 秒红字粘滞保护，防止常规结果立刻覆盖）。</summary>
    private void ReportError(Exception ex) =>
        ReportError(
            ex.GetType().Name + ": " + ex.Message,
            logMessage: "出现问题：" + ex.GetType().Name + ": " + ex.Message);

    private void ReportError(string message, string? logMessage = null, DeviceInfo? device = null)
    {
        if (device is not null && !string.IsNullOrWhiteSpace(device.ShortName))
        {
            var prefix = "[" + device.ShortName + "] ";
            if (!message.StartsWith(prefix, StringComparison.Ordinal))
                message = prefix + message;
        }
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
                StatusIsRoutine = false;
                try { AppendLog(logText, LogKind.Error, device); } catch { /* best-effort: status/log dispatch or cancel teardown */ }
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

    /// <summary>状态栏提示；仅 <paramref name="recordHistory"/>=true 时写入「重要提示历史」，常规入队/跳过扫盘噪音只刷底栏（<paramref name="isRoutine"/>=true 用中性常规色）。</summary>
    private void ReportStatus(string message, bool recordHistory = false, bool isRoutine = false)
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
            StatusIsRoutine = isRoutine && !recordHistory;
        });
    }

    private void RecordStatusHistory(string message, bool isError)
    {
        StatusHistory.Add(new StatusNotice(DateTime.Now, message, isError));
        while (StatusHistory.Count > MaxStatusHistory)
            StatusHistory.RemoveAt(0);
        OnPropertyChanged(nameof(HasStatusHistory));
        OnPropertyChanged(nameof(StatusHistoryButtonText));
        OnPropertyChanged(nameof(StatusHoverSummary));
    }

    public void ClearStatusHistory()
    {
        if (StatusHistory.Count == 0) return;
        StatusHistory.Clear();
        OnPropertyChanged(nameof(HasStatusHistory));
        OnPropertyChanged(nameof(StatusHistoryButtonText));
        OnPropertyChanged(nameof(StatusHoverSummary));
    }

    /// <summary>b3b：一批日志上屏后触发一次（code-behind 用它滚一次到底，**不再在 CollectionChanged 里滚**）。</summary>
    public event Action? LogLinesFlushed;

    /// <summary>端到端性能探针事件：首屏 200 行集合绑定完成（参数=行数）。</summary>
    public event Action<int>? FirstStageRowsBound;

    /// <summary>端到端性能探针事件：资料库重建完成（参数=触发源, 行数）。</summary>
    public event Action<string, int>? LibraryRebuildCompleted;

    /// <summary>端到端性能探针事件：后台图标已回填到 UI 行对象（参数=样本序号, 请求发起时间戳）。</summary>
    public event Action<int, long>? ViewportIconApplied;

    /// <summary>日志入口（b3a/b3b）：**所有**行都进全量缓冲与文件日志（简洁模式"不显示但记录"）；界面按类别过滤并 50 ms 批量上屏。</summary>
    private void AppendLog(LogLine line)
        => AppendLogCore(line, allowDuringShutdown: false);

    private void AppendLog(LogLine line, string? fileLogText)
        => AppendLogCore(line, allowDuringShutdown: false, fileLogText);

    /// <summary>关窗诊断专用日志入口：即使已置 <see cref="_shuttingDown"/> 仍写入全量缓冲、文件日志与界面批次。</summary>
    private void AppendShutdownLog(string text, LogKind kind = LogKind.Detail)
        => AppendLogCore(new LogLine(text, kind), allowDuringShutdown: true);

    private void AppendLogCore(LogLine line, bool allowDuringShutdown, string? fileLogText = null)
    {
        if (_shuttingDown && !allowDuringShutdown) return;   // 审查 P2-2：关窗后迟到的普通后台日志直接丢弃

        _allLines.Add(line);
        var fileLine = fileLogText is null
            ? line
            : new LogLine(fileLogText, line.Kind, line.Time, line.Udid, line.DeviceName, line.ProductType);
        _fileLog?.Write(fileLine.FormatForFile());   // b3b：界面/文件格式单一来源（复审 P3-I）；传入 fileLogText 时文件日志保持固定中文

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
    private void AppendLog(string text, LogKind kind = LogKind.Detail, DeviceInfo? device = null, string? fileLogText = null)
        => AppendLog(new LogLine(text, kind,
            udid: device?.Udid, deviceName: device?.Name, productType: device?.Product), fileLogText);

    private void AppendLogLine(LogLine line) => _logLines.AppendSingle(line, MaxLogLines);

    /// <summary>切模式：改内存状态 → 重建界面日志 → 记进 Settings（失败只记日志，不影响切换）。</summary>
    private async Task ToggleLogModeAsync()
    {
        _logMode = _logMode == LogMode.Simple ? LogMode.Detail : LogMode.Simple;
        RebuildLogLines();
        OnPropertyChanged(nameof(LogModeButtonText));

        if (_db is null) return;

        var value = LogFilter.ToSettingValue(_logMode);
        SaveSetting(SettingsStore.LogPanelMode, value);
        try
        {
            await FlushSettingsAsync().ConfigureAwait(true);
            var modeName = _logMode == LogMode.Simple ? "简洁" : "详细";
            AppendLog($"日志面板切换：{modeName}（{SettingsStore.LogPanelMode}={value}）", LogKind.Detail);
        }
        catch
        {
            // WriteSettingsBatchAfterAsync 内部已通过 ReportError 写入状态栏/日志并保留待写键值以便重试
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

            if (_shuttingDown)
            {
                init.Dispose();
                return;
            }

            diagLines = init.DiagLines;
            _prewarmedLayout = init.Layout;
            _prewarmedColumns = init.Columns;
            _prewarmedStage1 = init.Stage1;
            _deviceProfilesTask = init.DeviceProfilesTask;
            _alphabetWarmupTask = init.AlphabetWarmupTask;
            WireDeviceProfileCache();
            _quickCheckDeferred = init.QuickCheckDeferred;

            var db = init.Db;
            var logToFile = init.LogToFile;
            var modeRaw = init.ModeRaw;
            _uiLanguage = UiLanguage.NormalizeSetting(init.LangRaw);
            _themeConfig = new IdeviceGui.Views.ThemeConfig(
                IdeviceGui.Views.ThemeConfig.NormalizeStyle(init.ThemeStyleRaw),
                IdeviceGui.Views.ThemeConfig.NormalizeColorMode(init.ThemeColorRaw),
                init.ThemeMica,
                init.ThemeSpring,
                init.ThemeFontSize).Normalize();
            // P3-26：以 ApplyLive 返回值判定启动偏好缓存（startup-prefs.ini）与数据库真实主题是否一致，不一致时回写缓存。
            if (System.Windows.Application.Current is { } currentApp &&
                IdeviceGui.Views.AppTheme.ApplyLive(currentApp, _themeConfig))
            {
                UiLanguage.TryWriteStartupCache(databasePath, _uiLanguage, _themeConfig, init.SuppressLowIntegrityWarning);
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
            // 设备页签拖动顺序（Device.TabOrder）：预读阶段已挂载内存快照，直接读取无 IO
            _deviceTabOrder = DeviceOrder.ParseOrder(SettingsStore.GetString(db, LibraryPrefs.DeviceTabOrderSettingKey));

            // 资料库行高（2026-11-01）：坏值回默认 32，范围 16–48 在属性 setter 里夹紧
            if (double.TryParse(init.RowHeightRaw, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var savedRowHeight))
            {
                LibraryRowHeight = savedRowHeight;
            }
            if (System.Windows.Application.Current is { } appAfterRowHeight)
                IdeviceGui.Views.AppTheme.ApplyFontSizeResources(appAfterRowHeight.Resources, _themeConfig.FontSize, _libraryRowHeight);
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
            _relaxIphone6To4Inch = init.RelaxIphone6To4Inch;
            _libraryView.RelaxIphone6To4Inch = _relaxIphone6To4Inch;
            ShowHorizontalScrollBar = init.ShowHorizontalScrollBar;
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
            _highPerformanceScrolling = init.HighPerformanceScrolling;
            _scrollPreviewThresholdRows = DeferredScrollPreviewController.NormalizeThreshold(
                int.TryParse(init.ScrollPreviewThresholdRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedThreshold)
                    ? parsedThreshold
                    : DeferredScrollPreviewController.DefaultSpeedThresholdRowsPer100Ms);
            _scrollPreviewIntervalMs = DeferredScrollPreviewController.NormalizeIntervalMs(
                int.TryParse(init.ScrollPreviewIntervalRaw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsedInterval)
                    ? parsedInterval
                    : DeferredScrollPreviewController.DefaultPreviewIntervalMs);
            _suppressLowIntegrityWarning = init.SuppressLowIntegrityWarning;
            OnPropertyChanged(nameof(HighPerformanceScrolling));
            OnPropertyChanged(nameof(ScrollPreviewThresholdRows));
            OnPropertyChanged(nameof(ScrollPreviewIntervalMs));
            _scanBatchSize = ScanOptions.ResolveBatchSize(init.ScanBatchSizeRaw);
            _scanParseConcurrency = ScanOptions.ResolveParseConcurrency(init.ScanParseConcurrencyRaw);
            _skipStartupScan = init.SkipStartupScan;
            _startupSkippedRoots = init.StartupSkippedRoots;
            _changesSkippedRoots = init.ChangesSkippedRoots;
            _hiddenLibraryRoots = init.HiddenLibraryRoots;
            _allowOutsideProgramDirWrite = init.AllowOutsideWrite;
            _backupFlushToDisk = init.BackupFlushToDisk;
            _ipaExtractMode = SshTarIpaExtractor.NormalizeMode(init.IpaExtractMode);
            _simpleCryptDisplay = init.SimpleCryptDisplay;
            LibraryRow.SimpleCryptDisplay = _simpleCryptDisplay;
            _simpleArchDisplay = init.SimpleArchDisplay;
            LibraryRow.SimpleArchDisplay = _simpleArchDisplay;
            LibraryRow.AdvanceSecurityDisplayGeneration();
            if (Interlocked.Exchange(ref _appleIdVaultLoaded, 1) == 0)
            {
                _ = SafeFireAndForget.Run(async () =>
                {
                    await Task.Run(() => _appleIdVault.Load()).ConfigureAwait(false);
                    RunOnUi(OnAppleIdVaultUpdated);
                }, "加载 Apple ID 加密库");
            }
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
                AppendLog(
                    Strings.App_SingleInstance_SessionFallbackLog,
                    LogKind.Error,
                    fileLogText: "全局单实例互斥体创建被拒，已回退到当前会话级锁；若混合提权或跨会话启动，仍可能双开写入同一资料库。");
            if (App.SingleInstanceUnknown)
                AppendLog(
                    Strings.App_SingleInstance_UnknownContinue,
                    LogKind.Error,
                    fileLogText: "未能确认单实例互斥锁状态（详情已写入 crash.log）。程序将继续启动，请避免与已有实例同时操作同一设备或资料库。");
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
            _dbError = Strings.Format(nameof(Strings.Main_Error_DbUnavailableDetailFormat), ex.GetType().Name, ex.Message);
            _dbErrorLog = $"数据库不可用（{ex.GetType().Name}）：{ex.Message}";
            if (_shuttingDown)
            {
                CrashReporter.Write("MainViewModel.OpenDatabaseAsync（关窗期）", ex);
                return;
            }
            // 数据目录可能不可写，但 logs 目录是启动自检保证过的：至少把原因与诊断信息留在文件里
            _fileLog ??= new FileLog(AppPaths.LogsDirectory, enabled: true);
            foreach (var diag in diagLines)
                _fileLog.Write("[DB-Diag] " + diag);
            _fileLog.Write(_dbErrorLog);
            // 用户 2026-10-31 / M8-1：开库失败必须明确报错并暴露，绝不静默为空
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_DbUnavailableFormat), _dbError, AppPaths.DataDirectory),
                logMessage: _dbErrorLog + " —— 资料库扫描与持久化不可用（数据目录：" + AppPaths.DataDirectory + "）");
        }
    }

    /// <summary>
    /// 删除资料库中所有「文件不存在」的记录（2026-11-07 用户定：右键菜单、不弹确认、不动磁盘文件；
    /// 2026-11-25 修复：删除前对可访问扫描根下尚标为存在的记录复核一次磁盘是否存在，删后立即刷新列表并重预热索引，无需再手动增量扫描）。
    /// </summary>
    public async Task<int> DeleteMissingRecordsAsync()
    {
        if (IsDbAccessBlocked) return 0;
        if (_db is null)
        {
            ReportError(Strings.Main_Status_DeleteMissingDbNotReady, logMessage: "未能删除不存在文件的记录：数据库未就绪");
            return 0;
        }
        if (!TryAcquireScanSlot())
        {
            if (IsDbAccessBlocked) return 0;
            ReportStatus(Strings.Main_Status_ScanBusyWait, recordHistory: false);
            AppendLog("跳过删除不存在文件的记录：当前正在扫描或操作资料库，请稍后重试", LogKind.Detail);
            return 0;
        }
        RunOnUi(System.Windows.Input.CommandManager.InvalidateRequerySuggested);

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _activeDeleteMissingTask = tcs.Task;
        var db = _db;
        try
        {
            CancelIndexPrefetch();
            var transientPaths = _libraryView.GetTransientFilePaths();
            var (newlyMarked, deleted, missingTransientPaths) = await TrackBackgroundDbTask(() => Task.Run(() =>
            {
                var roots = ScanRootStore.List(db);
                var reachableByRootId = new Dictionary<long, bool>(roots.Count);
                foreach (var root in roots)
                    reachableByRootId[root.Id] = Directory.Exists(root.Path);

                var current = PackageStore.LoadAllForMissingCleanup(db);
                var missingIdsToMark = new List<long>();
                var missingIdsToDelete = new List<long>();
                foreach (var row in current)
                {
                    if (string.IsNullOrWhiteSpace(row.FilePath)) continue;
                    var rootReachable = row.ScanRootId > 0 && reachableByRootId.TryGetValue(row.ScanRootId, out var ok)
                        ? ok
                        : Directory.Exists(Path.GetDirectoryName(row.FilePath));
                    if (!rootReachable) continue;
                    if (!File.Exists(row.FilePath))
                    {
                        if (row.Exists) missingIdsToMark.Add(row.Id);
                        missingIdsToDelete.Add(row.Id);
                    }
                }

                var missingTransients = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var tPath in transientPaths)
                {
                    if (!File.Exists(tPath)) missingTransients.Add(tPath);
                }

                var marked = missingIdsToMark.Count > 0 ? PackageStore.MarkMissingBatch(db, missingIdsToMark) : 0;
                var removed = missingIdsToDelete.Count > 0 ? PackageStore.DeleteMissingByIds(db, missingIdsToDelete) : 0;
                return (marked, removed, missingTransients);
            }));

            if (IsDbAccessBlocked) return 0;

            var transientRemoved = missingTransientPaths.Count > 0
                ? _libraryView.RemoveMissingTransients(p => !missingTransientPaths.Contains(p))
                : 0;
            var totalRemoved = deleted + transientRemoved;
            if (totalRemoved == 0)
            {
                StartIndexPrefetch();
                ReportStatus(Strings.Main_Status_NoMissingRecords, isRoutine: true);
                AppendLog("删除不存在文件的记录：0 条", LogKind.Detail);
                return 0;
            }

            var rows = await TrackBackgroundDbTask(() => Task.Run(() => PackageStore.LoadAllForLibrary(db)));
            if (IsDbAccessBlocked) return 0;
            await SyncLibraryAsync(rows);
            if (IsDbAccessBlocked) return 0;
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
        finally
        {
            tcs.TrySetResult();
            _activeDeleteMissingTask = null;
            ReleaseScanSlot();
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
            // P2-02：行状态变化不经过数据版本，显式推进筛选版本，高级筛选（状态列）与计数立即重算
            _libraryView.NotifyRowStateChanged();
            // R1 P3-3：界面重排不依赖 DB 状态与落库结果，先触发；避免 IsDbAccessBlocked 或落库失败时网格停留旧状态
            TriggerInteractiveRebuild("missing");
            if (!IsDbAccessBlocked && db is not null && rowId > 0)
                await TrackBackgroundDbTask(() => Task.Run(() =>
                {
                    if (IsDbAccessBlocked) return 0;
                    return PackageStore.MarkMissingBatch(db, new[] { rowId });
                })).ConfigureAwait(true);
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
        var prewarmedStage1 = Interlocked.Exchange(ref _prewarmedStage1, null);
        var stage1 = prewarmedStage1 is not null
            ? (list: prewarmedStage1.ScanRoots, numbers: prewarmedStage1.RootNumbers, totalCount: prewarmedStage1.TotalCount, twoStage: prewarmedStage1.TwoStage, rows: prewarmedStage1.Rows)
            : await TrackBackgroundDbTask(() => Task.Run(() =>
            {
                var snap = Services.LibraryStage1Loader.Load(db);
                return (list: snap.ScanRoots, numbers: snap.RootNumbers, totalCount: snap.TotalCount, twoStage: snap.TwoStage, rows: snap.Rows);
            }, _lifetimeCts.Token)).ConfigureAwait(true);
        var stage1DbUs = measure ? Services.PerfProbeLog.ElapsedUs(tStage1Db0, Stopwatch.GetTimestamp()) : 0L;

        if (_shuttingDown) return 0;
        // zh-CN 拼音排序 ICU 预热已在启动后台任务中并行执行；首次排序前 await（已完成时同步零开销，不阻塞 UI）。
        if (!_alphabetWarmupTask.IsCompleted)
            await _alphabetWarmupTask.ConfigureAwait(true);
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

        // 阶段 1：前 200 行已在启动后台预读完成，直接同步绑定上屏（省掉冷线程池调度与首次后台构建 ~90–125 ms）。
        var tStage1Sync0 = measure ? Stopwatch.GetTimestamp() : 0L;
        await SyncLibraryCoreAsync(stage1.rows, showOperatingOverlay: false, allowReplacePreview: false, preferBackgroundBuild: false).ConfigureAwait(true);
        long stage1TotalUs = 0L;
        FirstStageRowsBound?.Invoke(stage1.rows.Count);
        if (measure)
        {
            var now1 = Stopwatch.GetTimestamp();
            var stage1SyncUs = Services.PerfProbeLog.ElapsedUs(tStage1Sync0, now1);
            stage1TotalUs = Services.PerfProbeLog.ElapsedUs(tTotal0, now1);
            Services.PerfProbeLog.WritePhase(
                "B2-PreloadStage1",
                $"rows={stage1.rows.Count} totalCount={stage1.totalCount} prewarmed={(prewarmedStage1 is not null ? 1 : 0)} dbLoad_us={stage1DbUs} syncAndBind_us={stage1SyncUs} stage1_total_us={stage1TotalUs}");
        }

        if (_shuttingDown) return stage1.rows.Count;

        // 阶段 2：后台读取全量行并无遮罩无缝接管
        var tStage2Db0 = measure ? Stopwatch.GetTimestamp() : 0L;
        var allRows = await TrackBackgroundDbTask(() => Task.Factory.StartNew(
            () => PackageStore.LoadAllForLibrary(db),
            _lifetimeCts.Token,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default)).ConfigureAwait(true);
        var stage2DbUs = measure ? Services.PerfProbeLog.ElapsedUs(tStage2Db0, Stopwatch.GetTimestamp()) : 0L;
        if (_shuttingDown) return allRows.Count;

        // 阶段 1 刚读完 groups.json 且无分组、无挂起保存时，跳过阶段 2 重复磁盘/线程池读取（消除 6–311 ms 抖动）。
        var skipStage2GroupReload = _groupsLoadedFromDisk && _groupFile.Groups.Count == 0 && IsGroupSaveCompleted();
        var tStage2Sync0 = measure ? Stopwatch.GetTimestamp() : 0L;
        var stage2Split = await SyncLibraryCoreAsync(
            allRows,
            showOperatingOverlay: false,
            allowReplacePreview: true,
            skipReloadGroups: skipStage2GroupReload,
            dedicatedWorkerForHeavyWork: true).ConfigureAwait(true);
        if (measure)
        {
            var now2 = Stopwatch.GetTimestamp();
            var stage2SyncUs = Services.PerfProbeLog.ElapsedUs(tStage2Sync0, now2);
            var totalUs = Services.PerfProbeLog.ElapsedUs(tTotal0, now2);
            Services.PerfProbeLog.WritePhase(
                "B2-Preload",
                $"rows={allRows.Count} twoStage=1 stage1_us={stage1TotalUs} dbLoad_us={stage2DbUs} syncAndBind_us={stage2SyncUs} total_us={totalUs} " +
                $"prepare_us={stage2Split.PrepareUs} prepareWait_us={stage2Split.PrepareWaitUs} adopt_us={stage2Split.AdoptUs} " +
                $"reloadGroups_us={stage2Split.ReloadGroupsUs} capture_us={stage2Split.CaptureUs} " +
                $"rebuild_us={stage2Split.RebuildUs} rebuildWait_us={stage2Split.RebuildWaitUs}");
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
                logMessage: "跳过扫描：" + (_dbErrorLog ?? "数据库未就绪"));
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
            if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested)
                return;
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
            if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested)
                return;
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
                var (checkOk, checkDetail) = await TrackBackgroundDbTask(() => Task.Run(() => _db.QuickCheck()));
                if (!checkOk)
                {
                    ReportError(
                        Strings.Format(nameof(Strings.Main_Status_DbIntegrityFailedFormat), checkDetail),
                        logMessage: $"全量重扫：数据库完整性检查异常（{checkDetail}），请修复或重建 library.db");
                    return;
                }
            }

            var skippedSet = isStartupScan ? _startupSkippedRoots : _changesSkippedRoots;
            HashSet<long>? outdatedRootIds = null;
            if (!forceReparse && skippedSet.Count > 0)
            {
                outdatedRootIds = await TrackBackgroundDbTask(
                    () => Task.Run(() => PackageStore.GetScanRootIdsWithOutdatedParseVersion(_db, IpaScanner.CurrentParseVersion)));
            }
            var targetRoots = forceReparse
                ? roots.ToList()
                : roots.Where(r => !ScanRootIncrementalPrefs.Contains(skippedSet, r.Path)
                                   || (outdatedRootIds is not null && outdatedRootIds.Contains(r.Id))).ToList();
            if (!forceReparse && targetRoots.Count < roots.Count)
            {
                var skipKind = isStartupScan ? "启动扫描" : "扫描改动";
                foreach (var skipped in roots.Where(r => ScanRootIncrementalPrefs.Contains(skippedSet, r.Path)
                                                         && (outdatedRootIds is null || !outdatedRootIds.Contains(r.Id))))
                    AppendLog($"{skipKind}已跳过（设置排除）：{skipped.Path}", LogKind.Detail);
            }
            if (targetRoots.Count == 0)
            {
                if (!(_isBackgroundStartupScan && _libraryView.AllFilesCount > 0))
                {
                    var existingRows = await TrackBackgroundDbTask(() => Task.Run(() => PackageStore.LoadAllForLibrary(_db)));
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
                    var (cleanup, maint) = await TrackBackgroundDbTask(() => Task.Run(() =>
                    {
                        var c = PackageStore.CleanupOrphansAndDirtyRows(_db);
                        var m = _db.RunMaintenance(isFullRepair: true);
                        return (c, m);
                    }));
                    AppendLog(
                        $"全量重扫数据库维护：孤儿包 -{cleanup.OrphanPackages} / 孤儿队列 -{cleanup.OrphanQueueItems} / 失败残留 -{cleanup.DirtyFailedRows}，" +
                        $"REINDEX={maint.Reindexed} / VACUUM={maint.Vacuumed}（{maint.BytesBefore / 1024.0 / 1024.0:F2} -> {maint.BytesAfter / 1024.0 / 1024.0:F2} MB）",
                        LogKind.Detail);
                }
                else if (dataChanged)
                {
                    var maint = await TrackBackgroundDbTask(() => Task.Run(() => _db.RunMaintenance(isFullRepair: false)));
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
                var deltaRows = await TrackBackgroundDbTask(() => Task.Run(() => PackageStore.LoadByIdsForLibrary(_db, changedDeltaIds)));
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
                var rows = await TrackBackgroundDbTask(() => Task.Run(() => PackageStore.LoadAllForLibrary(_db)));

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
                TriggerInteractiveRebuild("scan");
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
            var (rows, initialized) = await TrackBackgroundDbTask(() => Task.Run(() => (
                ScanRootStore.List(_db),
                SettingsStore.GetBool(_db, RootsInitializedSettingKey, fallback: false))));
            if (rows.Count == 0 && !initialized)
            {
                var defaultFolder = _ipaFolder;
                var (added, error) = await TrackBackgroundDbTask(() => Task.Run(() =>
                {
                    try { Directory.CreateDirectory(defaultFolder); } catch { /* Add will report missing folder */ }
                    var res = ScanRootStore.Add(_db, defaultFolder);
                    if (res.Row is not null) SettingsStore.SetString(_db, RootsInitializedSettingKey, "true");
                    return res;
                }));
                if (added is not null) rows.Add(added);
                else AppendLog($"未能添加默认扫描根：{error}", LogKind.Error);
            }
            else if (rows.Count > 0 && !initialized)
            {
                await TrackBackgroundDbTask(() => Task.Run(() => SettingsStore.SetString(_db, RootsInitializedSettingKey, "true")));
            }

            _scanRoots.Clear();
            _scanRoots.AddRange(rows.Where(r => r.Enabled));
        }

        // 2026-11-02：编号映射（RootN）补齐后重算"路径列显示"（老库首次启动也会补编号）
        if (_db is not null)
        {
            var roots = _scanRoots;
            _rootNumbers = await TrackBackgroundDbTask(() => Task.Run(() => ScanRootNumbers.Ensure(_db, roots)));
        }
        // P3-MV-P3-04：扫描根集合（以及编号映射）实际未变时不再进入重建/全表下发，避免每轮扫描重复遍历 10 万行。
        if (!RootDisplayMatchesScanRoots())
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
        var touchedVault = false;
        if (!_appleIdVault.DecryptFailed)
        {
            for (var i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.Id <= 0) continue;
                if (!string.IsNullOrWhiteSpace(row.PurchaserAppleId)
                    || !string.IsNullOrWhiteSpace(row.PurchaseDate)
                    || row.SinfUserId is > 0)
                {
                    _appleIdVault.SetPackageMeta(row.Id, row.PurchaserAppleId, row.PurchaseDate, row.SinfUserId);
                    touchedVault = true;
                }
            }
            if (touchedVault)
                _appleIdVault.SaveIfDirty();
        }
        Interlocked.Increment(ref _parsedBatchCount);
        Interlocked.Add(ref _parsedBatchRows, rows.Count);
        _batchProgress.Report(rows);      // UI 线程上执行 ApplyBatchRows
        if (touchedVault)
            RunOnUi(OnAppleIdVaultUpdated);
    }

    internal VaultAddAccountKind PreviewAddPackageAccount(LibraryRow? row)
    {
        if (row is null || row.IsGroup || row.IsTransient || row.Id <= 0)
            return VaultAddAccountKind.None;
        return _appleIdVault.PreviewAddPackageAccount(row.Id);
    }

    internal (bool Added, VaultAddAccountKind Kind) AddPackageAccountToMyVault(LibraryRow? row)
    {
        if (row is null || row.IsGroup || row.IsTransient || row.Id <= 0)
            return (false, VaultAddAccountKind.None);

        if (_appleIdVault.DecryptFailed)
        {
            ReportStatus(Strings.Main_Status_VaultDecryptFailedReadOnly);
            return (false, VaultAddAccountKind.DecryptFailed);
        }

        var added = _appleIdVault.AddPackageAccountToMyVault(row.Id, out var kind);
        if (!added)
            return (false, kind);

        _ = SafeFireAndForget.Run(() => Task.Run(() =>
        {
            if (!_appleIdVault.DecryptFailed)
                _appleIdVault.SaveIfDirty();
        }), "保存 Apple ID 加密库");

        OnAppleIdVaultUpdated();
        var msg = kind switch
        {
            VaultAddAccountKind.AddedAppleIdAndAutoDsid => Strings.Main_Status_AddedPackageAppleIdAndDsid,
            VaultAddAccountKind.AddedAppleId => Strings.Main_Status_AddedPackageAppleId,
            VaultAddAccountKind.AddedDsid => Strings.Main_Status_AddedPackageDsid,
            _ => null,
        };
        if (msg is not null)
            ReportStatus(msg);
        return (true, kind);
    }

    internal IReadOnlyList<uint> GetMyManualDsids() => _appleIdVault.GetMyDsids();

    internal IReadOnlyList<uint> GetMyAutoAssociatedDsids() => _appleIdVault.GetAutoAssociatedDsids();

    private void OnAppleIdVaultUpdated()
    {
        if (_shuttingDown) return;
        RefreshSecurityDisplayVisibleRows();
        var hasMyIds = _appleIdVault.HasMyAppleIds;
        for (var i = 0; i < _deviceApps.Count; i++)
            _deviceApps[i].RefreshSecurityDisplay(_simpleCryptDisplay, hasMyIds, id => _appleIdVault.IsMyAppleId(id));

        if (_advancedFilter.HasActivePurchaserFilter()
            || (!string.IsNullOrWhiteSpace(_libraryView.SearchText) && (_searchScope.IsEmpty || _searchScope.IsPurchaserAccount)))
        {
            TriggerInteractiveRebuild("vault");
        }
    }

    private void RefreshSecurityDisplayVisibleRows()
    {
        LibraryRow.AdvanceSecurityDisplayGeneration();
        var count = _libraryRows.Count;
        if (count <= 512)
        {
            for (var i = 0; i < count; i++)
                _libraryRows[i].RefreshSecurityDisplay();
        }
        else
        {
            var (start, end) = VisibleLibraryWindowProvider?.Invoke() ?? (0, Math.Min(count - 1, 64));
            start = Math.Max(0, start);
            end = Math.Min(count - 1, end);
            for (var i = start; i <= end; i++)
                _libraryRows[i].RefreshSecurityDisplay();
        }
    }

    /// <summary>把一批已解析行并进网格（M4-b2，UI 线程）：按 `Packages.Id` 原地更新，新行追加。</summary>
    private void ApplyBatchRows(IReadOnlyList<PackageRow> rows)
    {
        // 扫描期间不上屏（2026-11-08 用户定）：只落库，扫描结束后 SyncLibrary 一次性构建。
        // 避免每批全量 Build 的平方级开销，也避免扫描中用户操作与行替换并发。
        if (_isScanningLibrary) return;
        var touched = _libraryView.Upsert(rows);
        // P2-MV-P2-01：仅对本次新增/变更行下发根显示（根映射真 dirty 时才走全表），不为每批全表扫描 100k 行。
        if (_rootDisplayDirty)
        {
            ApplyRootDisplayToRows();
        }
        else
        {
            for (var i = 0; i < touched.Count; i++)
                ApplyRootDisplayToRow(touched[i]);
        }

        // 大库批次上屏走与 SyncLibraryDeltaAsync 相同的异步重建阈值（弹操作遮罩 + 后台构建），小库维持现有同步 + 150 ms 节流语义。
        if (_uiTimer is not null &&
            SynchronizationContext.Current is not null &&
            _libraryView.AllFilesCount > InteractiveOverlayThreshold &&
            !_shuttingDown)
        {
            _libraryRefreshThrottleTimer?.Dispose();
            _libraryRefreshThrottleTimer = null;
            TriggerInteractiveRebuild("batch");
            return;
        }
        RefreshLibraryRows(force: false);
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

            // 日常（≤1000 行）不延迟；大库采用 A5 自适应防抖（按总库规模 AllFilesCount 判定，避免筛选后行数变少时退格跳过防抖）
            if (_uiTimer is null || _libraryView.AllFilesCount <= _searchDebounceRowThreshold)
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
        set => SetLibraryBundleDisplayMode(value, persist: true);
    }

    private void SetLibraryBundleDisplayMode(LibraryBundleDisplayMode value, bool persist)
    {
        if (_libraryView.BundleMode == value) return;
        _libraryView.BundleMode = value;
        OnPropertyChanged(nameof(LibraryBundleDisplayMode));
        OnPropertyChanged(nameof(LibraryMergeSameBundle));
        OnPropertyChanged(nameof(CanCollapseLibraryGroups));
        TriggerInteractiveRebuild();
        if (persist && _db is not null) SaveSetting("Grid.MergeSameBundle", FormatBundleMode(value));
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

    /// <summary>点列头：切换排序、持久化到 <c>Grid.Sort</c> 并重排（2026-11-01 用户定：记忆偏好）。</summary>
    public void SetLibrarySort(LibrarySortField field, bool descending)
    {
        Interlocked.Increment(ref _librarySortRequestSeq);
        _libraryView.Sort = new LibrarySort(field, descending);
        OnPropertyChanged(nameof(LibrarySort));
        TriggerInteractiveRebuild("sort", 0d);
        // 当前排序只影响当前视图；默认排序由设置窗口保存（2026-11-08 用户要求）。
    }

    /// <summary>超过该行数后排序/筛选切换异步让出 UI 帧并显示操作遮罩（实测 2000 行以内同步重建 &lt; 30ms 无感知卡顿）。</summary>
    internal const int InteractiveOverlayThreshold = 2000;

    private void CancelBackgroundLibraryBuild()
    {
        var cts = Interlocked.Exchange(ref _libraryBuildCts, null);
        if (cts is null) return;
        // P2：仅取消，由持有任务 RunBackgroundLibraryRebuildAsync 在 finally 释放，避免竞态 ODE
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* best-effort */ }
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
        var sortSeq = Volatile.Read(ref _librarySortRequestSeq);

        var queuedTs = Stopwatch.GetTimestamp();
        ApplyRootDisplayToRows();
        var buildInput = _libraryView.CaptureBackgroundBuildInput();
        var multiSelectActive = IsMultiSelectMode && _multiSelectedCount > 0;

        IsOperatingLibrary = true;
        _ = SafeFireAndForget.Run(
            () => RunBackgroundLibraryRebuildAsync(version, source, debounceMs, queuedTs, buildInput, multiSelectActive, token, ownedCts: nextCts, sortSeq: sortSeq),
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
        bool progressiveTakeover = false,
        CancellationTokenSource? ownedCts = null,
        long? sortSeq = null,
        bool dedicatedWorker = false,
        Action<long>? onWorkerWaitMeasured = null)
    {
        try
        {
            var tDispatch0 = Services.PerfProbeLog.IsEnabled ? Stopwatch.GetTimestamp() : 0L;
            var result = dedicatedWorker
                ? await Task.Factory.StartNew(() =>
                {
                    if (tDispatch0 != 0L)
                        onWorkerWaitMeasured?.Invoke(Services.PerfProbeLog.ElapsedUs(tDispatch0, Stopwatch.GetTimestamp()));
                    return LibraryView.ExecuteBackgroundBuild(buildInput, multiSelectActive, ct);
                }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(true)
                : await Task.Run(() =>
                {
                    if (tDispatch0 != 0L)
                        onWorkerWaitMeasured?.Invoke(Services.PerfProbeLog.ElapsedUs(tDispatch0, Stopwatch.GetTimestamp()));
                    return LibraryView.ExecuteBackgroundBuild(buildInput, multiSelectActive, ct);
                }, ct).ConfigureAwait(true);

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
            _hasAppendedSelectedRows = result.HasAppendedSelectedRows;
            var perfCommit = swCommit?.Elapsed.TotalMilliseconds ?? 0;
            _visibleFilteredRows = result.VisibleFiltered;
            _visibleRowIndexByRow = result.VisibleIndex;
            _fullRowIndexByRow = result.FullRowIndex;
            _lastLibraryUiRefreshMs = _libraryUiClock.ElapsedMilliseconds;

            var keep = _selectedRow;
            _lastJumpIndexMs = result.JumpIndexMs;
            var precomputedJumpCounts = result.JumpCounts;
            var precomputedJumpFirstIndices = result.JumpFirstIndices;
            _precomputedJumpCounts = precomputedJumpCounts;
            _precomputedJumpFirstIndices = precomputedJumpFirstIndices;
            Task<bool>? progressiveTask = null;
            try
            {
                if (progressiveTakeover && _libraryRows.Count > 0 && result.FinalRows.Count > _libraryRows.Count)
                {
                    // P2-15：阶段 2 分块渐进接管，首片同步 ≤ 8 ms，其余按 Background 时间片补齐，消除 73 ms Reset 冻结。
                    progressiveTask = _libraryRows.ReplaceProgressivelyAsync(result.FinalRows, result.FullRowIndex, ct);
                    OnPropertyChanged(nameof(IsLibraryEmptyHintVisible));
                    JumpBucketsChanged?.Invoke();
                }
                else
                {
                    SetLibraryRows(result.FinalRows, result.FullRowIndex);
                }
            }
            finally
            {
                // 非渐进路径在此同步清空（SetLibraryRows/JumpBucketsChanged 已消费预计算索引）；
                // 渐进路径保留到 progressiveTask 完成后再清，避免接管窗口内点击字母桶触发 UI 全表扫描。
                if (progressiveTask is null)
                {
                    _precomputedJumpCounts = null;
                    _precomputedJumpFirstIndices = null;
                }
            }
            _visibleScopeValid = true;
            if (progressiveTask is not null)
            {
                if (_shuttingDown)
                {
                    _precomputedJumpCounts = null;
                    _precomputedJumpFirstIndices = null;
                }
                else
                {
                    _ = ClearPrecomputedJumpAfterProgressiveAsync(progressiveTask, precomputedJumpCounts, precomputedJumpFirstIndices);
                }
            }
            var perfBind = swCommit?.Elapsed.TotalMilliseconds ?? 0;
            swCommit?.Restart();

            var restored = RestoreLibrarySelection(keep, result.FinalRows, fallbackGroupBundleId: null, result.VisibleIndex, result.GroupIndex);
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
                $"async-refresh source={rebuildSource} rows={result.FinalRows.Count} bgBuild={perfBuildOnly:F2} jumpIdx={result.JumpIndexMs:F2} " +
                $"fs={result.FilterSortMs:F2} rg={result.RegroupMs:F2} as={result.AssembleMs:F2} commit={perfCommit:F2} uiBind={perfBind:F2} uiTotal={totalSyncMs:F2}");
            Volatile.Write(ref _lastAppliedLibrarySortSeq, sortSeq ?? Volatile.Read(ref _librarySortRequestSeq));
            LibraryRebuildCompleted?.Invoke(rebuildSource, result.FinalRows.Count);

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
            if (ownedCts is not null)
            {
                Interlocked.CompareExchange(ref _libraryBuildCts, null, ownedCts);
                try { ownedCts.Dispose(); } catch (ObjectDisposedException) { /* best-effort */ }
            }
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
            TriggerInteractiveRebuild("group");
            return;
        }
        var bundleId = row.GroupBundleId;
        var wasCollapsed = row.IsCollapsed;
        var keep = _selectedRow;
        var perfTotal = PerfProbe ? Stopwatch.StartNew() : null;

        var measureC9 = Services.PerfProbeLog.IsEnabled;
        var tC9 = measureC9 ? Stopwatch.GetTimestamp() : 0L;
        var oldCount = _libraryRows.Count;
        var rows = _libraryView.ToggleGroupFast(bundleId);
        var perfFast = perfTotal?.Elapsed.TotalMilliseconds ?? 0;
        perfTotal?.Restart();

        var delta = rows.Count - oldCount;
        var rowIndexMap = _fullRowIndexByRow;
        if (_libraryView.LastToggleUsedFastPath &&
            rowIndexMap is not null &&
            rowIndexMap.TryGetValue(row, out var groupIdx) &&
            groupIdx >= 0 && groupIdx < rows.Count &&
            ReferenceEquals(rows[groupIdx], row))
        {
            if (delta < 0)
            {
                var removeCount = -delta;
                for (var i = 0; i < removeCount && groupIdx + 1 + i < oldCount; i++)
                    rowIndexMap.Remove(_libraryRows[groupIdx + 1 + i]);
            }
            for (var i = groupIdx + 1; i < rows.Count; i++)
                rowIndexMap[rows[i]] = i;
        }
        else
        {
            rowIndexMap = new Dictionary<LibraryRow, int>(rows.Count);
            for (var i = 0; i < rows.Count; i++)
                rowIndexMap[rows[i]] = i;
            _fullRowIndexByRow = rowIndexMap;
        }

        // 快路径直接替换了行序列（组增删成员），SetLibraryRows 会置脏可见缓存，拖拽/全选等消费者回退当前行序列。
        _hasAppendedSelectedRows = false;
        SetLibraryRows(rows, rowIndexMap, notifyJumpBuckets: false);
        if (keep is not null)
        {
            var restored = RestoreLibrarySelection(keep, rows, fallbackGroupBundleId: bundleId, visibleIndex: rowIndexMap, groupIndex: null);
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
        var hasAppendedSelectedRows = false;
        if (IsMultiSelectMode && _multiSelectedCount > 0)
        {
            var visibleIds = new HashSet<long>(visibleFiltered.Count);
            foreach (var item in visibleFiltered) visibleIds.Add(item.Id);
            var appended = _libraryView.AllFiles
                .Where(r => !r.IsGroup && r.IsMultiSelected && !visibleIds.Contains(r.Id))
                .ToList();
            if (appended.Count > 0)
            {
                hasAppendedSelectedRows = true;
                foreach (var item in appended)
                {
                    // P3-03：与后台构建路径对齐，隐藏已选行追加到末尾时三个分组标志全部清零
                    item.IsGroupMember = false;
                    item.IsGroupStart = false;
                    item.IsGroupEnd = false;
                }
                // 与正常可见行区分：中间插一条窄分隔线（DataGridRowStyle 按 IsAppendedSeparator 画）。
                rows = new List<LibraryRow>(rows);
                if (rows.Count > 0) rows.Add(LibraryRow.CreateAppendedSeparator());
                rows.AddRange(appended);
            }
        }
        _hasAppendedSelectedRows = hasAppendedSelectedRows;

        var fullRowIndex = new Dictionary<LibraryRow, int>(rows.Count);
        for (var i = 0; i < rows.Count; i++)
            fullRowIndex[rows[i]] = i;

        var perfIndexMap = perfTotal?.Elapsed.TotalMilliseconds ?? 0;
        var perfBuild = perfBuildOnly + perfIndexMap;
        perfTotal?.Restart();

        // 重建期间保留选中：文件行按 Id 找（对象是复用的）；组行按 BundleId 找
        var keep = _selectedRow;
        _lastJumpIndexMs = 0d;
        _fullRowIndexByRow = fullRowIndex;
        SetLibraryRows(rows, fullRowIndex);
        _visibleScopeValid = true;
        var perfBind = perfTotal?.Elapsed.TotalMilliseconds ?? 0;
        perfTotal?.Restart();

        var restored = RestoreLibrarySelection(keep, rows, fallbackGroupBundleId: null, _visibleRowIndexByRow, groupIndex: null);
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
            $"refresh rows={rows.Count} root={perfRoot:F2} build={perfBuild:F2} " +
            $"(sort={_libraryView.LastMasterSortMs:F2} filt={_libraryView.LastFilterMs:F2} fs={_libraryView.LastFilterSortMs:F2} rg={_libraryView.LastRegroupMs:F2} as={_libraryView.LastAssembleMs:F2}) " +
            $"bind={perfBind:F2} select={perfSelect:F2} count={perfCount:F2} icons={perfIcons:F2} total={totalSyncMs:F2}");
        if (Volatile.Read(ref _libraryBuildCts) is null)
            Volatile.Write(ref _lastAppliedLibrarySortSeq, Volatile.Read(ref _librarySortRequestSeq));
        LibraryRebuildCompleted?.Invoke(rebuildSource, rows.Count);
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
        => RestoreLibrarySelection(keep, rows, fallbackGroupBundleId, visibleIndex: null, groupIndex: null);

    internal static LibraryRow? RestoreLibrarySelection(
        LibraryRow? keep,
        IReadOnlyList<LibraryRow> rows,
        string? fallbackGroupBundleId,
        IReadOnlyDictionary<LibraryRow, int>? visibleIndex,
        IReadOnlyDictionary<string, int>? groupIndex = null)
    {
        if (keep is null) return null;

        LibraryRow? restored = null;
        if (keep.IsGroup)
        {
            if (groupIndex is not null &&
                groupIndex.TryGetValue(keep.GroupBundleId, out var gIdx) &&
                (uint)gIdx < (uint)rows.Count &&
                rows[gIdx].IsGroup &&
                rows[gIdx].GroupBundleId == keep.GroupBundleId)
            {
                restored = rows[gIdx];
            }
            else
            {
                restored = rows.FirstOrDefault(r => r.IsGroup && r.GroupBundleId == keep.GroupBundleId);
            }
        }
        else if (visibleIndex is not null && visibleIndex.ContainsKey(keep))
        {
            restored = keep;
        }
        else
        {
            restored = rows.FirstOrDefault(r => !r.IsGroup && r.Id == keep.Id);
        }

        if (restored is null && fallbackGroupBundleId is not null && !keep.IsGroup)
        {
            if (groupIndex is not null &&
                groupIndex.TryGetValue(fallbackGroupBundleId, out var fbIdx) &&
                (uint)fbIdx < (uint)rows.Count &&
                rows[fbIdx].IsGroup &&
                rows[fbIdx].GroupBundleId == fallbackGroupBundleId)
            {
                restored = rows[fbIdx];
            }
            else
            {
                restored = rows.FirstOrDefault(r => r.IsGroup && r.GroupBundleId == fallbackGroupBundleId);
            }
        }

        return restored;
    }

    private const long LibraryRefreshThrottleMs = 150;

    // 性能探针（2026-11-04 入库，默认关闭）：IDEVICEGUI_PERF=1 时把分段写 logs\perf.log（带 4 MB 轮转）。
    private static bool PerfProbe => Services.PerfProbeLog.IsEnabled;

    private static void PerfProbeLog(string line) => Services.PerfProbeLog.Write(line);

    private int _b4IconSamples;
    private int _b4UiAppliedSamples;
    private long _b4IconDecodeTotalUs;
    private long _b4FirstIconBatchStartTs;
    private long _b4UiRequestStartTs;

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

            if (Services.PerfProbeLog.IsEnabled && Volatile.Read(ref _b4UiRequestStartTs) == 0)
                Interlocked.CompareExchange(ref _b4UiRequestStartTs, Stopwatch.GetTimestamp(), 0);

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
            // A-3 / P2-03：优先用完整行索引（覆盖组行、文件行、分隔行、多选追加行）O(1) 取下标，
            // 其次可见快照索引；两者都校验快照引用一致，均未命中或已过期才回退线性查找。
            var idx = -1;
            if (_fullRowIndexByRow is { } fullIndex &&
                fullIndex.TryGetValue(row, out var mapped) &&
                (uint)mapped < (uint)_libraryRows.Count &&
                ReferenceEquals(_libraryRows[mapped], row))
            {
                idx = mapped;
            }
            else if (_visibleRowIndexByRow.TryGetValue(row, out var visibleMapped) &&
                (uint)visibleMapped < (uint)_libraryRows.Count &&
                ReferenceEquals(_libraryRows[visibleMapped], row))
            {
                idx = visibleMapped;
            }
            else
            {
                idx = _libraryRows.IndexOf(row);
            }
            if (idx < 0 || idx < keepStart || idx > keepEnd)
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
        {
            _rowsWithAssignedIcon.Add(payload.Row);
            if (Services.PerfProbeLog.IsEnabled)
            {
                var reqTs = Volatile.Read(ref _b4UiRequestStartTs);
                if (reqTs > 0)
                {
                    var applied = Interlocked.Increment(ref _b4UiAppliedSamples);
                    if (applied is 1 or 20)
                        ViewportIconApplied?.Invoke(applied, reqTs);
                }
            }
        }
        else
            _rowsWithAssignedIcon.Remove(payload.Row);
    }

    /// <summary>包一层登记：统一在 <see cref="_scanGate"/> 下获取互斥并立即写入 <see cref="_activeScanTask"/>（P1-10）。</summary>
    private Task RunScanTrackedAsync(bool isStartupScan = false, bool isBackgroundStartupScan = false, bool ownsScanSlot = false)
    {
        var acquiredHere = false;
        var busy = false;
        var blocked = false;
        var completionTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_scanGate)
        {
            if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested)
            {
                blocked = true;
            }
            else if (!ownsScanSlot)
            {
                if (Volatile.Read(ref _manualScanRunning) != 0 || _activeScanTask is { IsCompleted: false })
                {
                    busy = true;
                }
                else
                {
                    Volatile.Write(ref _manualScanRunning, 1);
                    acquiredHere = true;
                    _activeScanTask = completionTcs.Task;
                }
            }
            else if (_activeScanTask is { IsCompleted: false })
            {
                busy = true;
            }
            else
            {
                _activeScanTask = completionTcs.Task;
            }
        }

        if (blocked) return Task.CompletedTask;
        if (busy)
        {
            ReportStatus(Strings.Main_Status_ScanBusyWait, recordHistory: false);
            return Task.CompletedTask;
        }

        RunOnUi(System.Windows.Input.CommandManager.InvalidateRequerySuggested);
        _ = RunScanBodyAndCompleteAsync(isStartupScan, isBackgroundStartupScan, acquiredHere, completionTcs);
        return completionTcs.Task;
    }

    private async Task RunScanBodyAndCompleteAsync(
        bool isStartupScan, bool isBackgroundStartupScan, bool releaseSlot, TaskCompletionSource completionTcs)
    {
        Exception? error = null;
        OperationCanceledException? canceled = null;
        try
        {
            await ScanIpasAsync(isStartupScan, isBackgroundStartupScan).ConfigureAwait(true);
        }
        catch (OperationCanceledException oce)
        {
            canceled = oce;
        }
        catch (Exception ex)
        {
            error = ex;
        }
        finally
        {
            if (releaseSlot)
            {
                lock (_scanGate)
                    Volatile.Write(ref _manualScanRunning, 0);
            }
            RunOnUi(System.Windows.Input.CommandManager.InvalidateRequerySuggested);
        }

        if (canceled is not null)
            completionTcs.TrySetCanceled(canceled.CancellationToken);
        else if (error is not null)
            completionTcs.TrySetException(error);
        else
            completionTcs.TrySetResult();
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
        if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested) return;
        if (!TryAcquireScanSlot())
        {
            if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested) return;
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
            await RunScanTrackedAsync(ownsScanSlot: true).ConfigureAwait(true);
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
            ReleaseScanSlot();
        }
    }

    /// <summary>把库里的全部行并进网格（M4-b2）：按 `Packages.Id` 复用行对象、原地更新，不整表重建（硬约束 #8）。</summary>
    /// <summary>取消正在进行的索引预热（新一轮扫描开始 / 数据要变时调用）。</summary>
    private void CancelIndexPrefetch()
    {
        var cts = Interlocked.Exchange(ref _indexPrefetchCts, null);
        if (cts is null) return;
        // P2：仅取消，由预热任务自身在 finally 释放，避免竞态 ODE
        try { cts.Cancel(); } catch (ObjectDisposedException) { /* 取消失败不影响 */ }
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
            try
            {
                var sw = Stopwatch.StartNew();
                var indexes = LibraryView.BuildPrefetchIndexes(rows, token);
                sw.Stop();
                if (!token.IsCancellationRequested)
                {
                    ((IProgress<PrefetchResult>)progress).Report(
                        new PrefetchResult(indexes, version, (long)sw.Elapsed.TotalMilliseconds));
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // 被新一轮预热/扫描/关窗取消
            }
            finally
            {
                Interlocked.CompareExchange(ref _indexPrefetchCts, null, cts);
                try { cts.Dispose(); } catch (ObjectDisposedException) { /* best-effort */ }
            }
        }, token), "预热排序索引");
    }

    private Task SyncLibraryAsync(List<PackageRow> rows)
        => SyncLibraryCoreAsync(rows, showOperatingOverlay: true, allowReplacePreview: false);

    /// <summary>B2-Preload 阶段 2 <c>syncAndBind_us</c> 的各子段耗时（微秒，P3-MV-P3-03）。</summary>
    internal readonly record struct SyncCoreSplit(
        long PrepareUs,
        long PrepareWaitUs,
        long AdoptUs,
        long ReloadGroupsUs,
        long CaptureUs,
        long RebuildUs,
        long RebuildWaitUs);

    /// <summary>A2 增量合并同步：仅合并变更行并后台无遮罩刷新，避免 100k 库全表重载。</summary>
    internal async Task SyncLibraryDeltaAsync(IReadOnlyList<PackageRow> upserted, IReadOnlyCollection<long>? deletedIds = null)
    {
        _rootDisplayDirty = true;
        _libraryView.ApplyDelta(upserted, deletedIds);
        RecountMultiSelected();
        _missingIcons.Clear();
        NotifyMultiSelectionChanged();
        await ReloadGroupsAsync(() => _libraryView.AllFiles.ToList(), rebuild: false).ConfigureAwait(true);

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
                version, "delta-sync", 0d, queuedTs, buildInput, multiSelectActive, nextCts.Token, ownedCts: nextCts).ConfigureAwait(true);
            return;
        }

        RefreshLibraryRows(force: true);
    }

    private async Task<SyncCoreSplit> SyncLibraryCoreAsync(
        List<PackageRow> rows,
        bool showOperatingOverlay,
        bool allowReplacePreview,
        bool preferBackgroundBuild = false,
        bool skipReloadGroups = false,
        bool dedicatedWorkerForHeavyWork = false)
    {
        _rootDisplayDirty = true;   // 扫描可能带来新行/改路径：根显示要重新下发
        var tPhase = Stopwatch.GetTimestamp();
        long prepareUs = 0L, prepareWaitUs = 0L, adoptUs = 0L, reloadGroupsUs = 0L, captureUs = 0L, rebuildUs = 0L, rebuildWaitUs = 0L;
        // P1-1 + A1 轻量版：首次大库装载或两阶段全量接管时，把 LibraryRow 批量构造移出 UI 线程，避免 100k 行卡死首屏。
        if ((_libraryView.Rows.Count == 0 || allowReplacePreview) && rows.Count > InteractiveOverlayThreshold)
        {
            var mode = _libraryView.BundleMode;
            var initialSort = _libraryView.Sort;
            var tPrepareDispatch0 = Services.PerfProbeLog.IsEnabled ? Stopwatch.GetTimestamp() : 0L;
            var prepared = dedicatedWorkerForHeavyWork
                ? await Task.Factory.StartNew(() =>
                {
                    if (tPrepareDispatch0 != 0L)
                        prepareWaitUs = Services.PerfProbeLog.ElapsedUs(tPrepareDispatch0, Stopwatch.GetTimestamp());
                    return LibraryView.PrepareRowsForEmptyView(rows, mode, initialSort);
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(true)
                : await Task.Run(() =>
                {
                    if (tPrepareDispatch0 != 0L)
                        prepareWaitUs = Services.PerfProbeLog.ElapsedUs(tPrepareDispatch0, Stopwatch.GetTimestamp());
                    return LibraryView.PrepareRowsForEmptyView(rows, mode, initialSort);
                }).ConfigureAwait(true);
            var tPrepareEnd = Stopwatch.GetTimestamp();
            prepareUs = Services.PerfProbeLog.ElapsedUs(tPhase, tPrepareEnd);
            tPhase = tPrepareEnd;
            if (!_libraryView.TryAdoptPreparedRows(prepared, rows, allowReplacePreview))
            {
                _libraryView.ReplaceAll(rows);
            }
            else if (prepared.RowsByBundle is not null && _libraryView.AllFilesCount == prepared.Rows.Count)
            {
                // 复用后台构建的 BundleId 索引，避免随后首次设备标记回读时在 UI 线程扫 100k 行。
                ResetMarkerTrackingForAdoptedRows();
                _rowsByBundleCache = prepared.RowsByBundle;
                _rowsByBundleDataVersion = _libraryView.DataVersion;
            }
        }
        else
        {
            _libraryView.ReplaceAll(rows);
        }

        RecountMultiSelected();
        _missingIcons.Clear();      // 扫描可能刚写出新图标 → 负缓存作废（进度 §5.2 第 8 条）
        NotifyMultiSelectionChanged();
        var tAdoptEnd = Stopwatch.GetTimestamp();
        adoptUs = Services.PerfProbeLog.ElapsedUs(tPhase, tAdoptEnd);
        tPhase = tAdoptEnd;

        if (!skipReloadGroups)
        {
            await ReloadGroupsAsync(() => _libraryView.AllFiles.ToList(), rebuild: false).ConfigureAwait(true);
        }
        var tGroupsEnd = Stopwatch.GetTimestamp();
        reloadGroupsUs = Services.PerfProbeLog.ElapsedUs(tPhase, tGroupsEnd);
        tPhase = tGroupsEnd;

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
                return new SyncCoreSplit(prepareUs, prepareWaitUs, adoptUs, reloadGroupsUs, captureUs, rebuildUs, rebuildWaitUs);
            }
            _libraryBuildCts = nextCts;
            var version = Interlocked.Increment(ref _libraryOperateVersion);
            var queuedTs = Stopwatch.GetTimestamp();
            ApplyRootDisplayToRows();
            var buildInput = _libraryView.CaptureBackgroundBuildInput();
            var multiSelectActive = IsMultiSelectMode && _multiSelectedCount > 0;
            if (showOperatingOverlay)
                IsOperatingLibrary = true;
            var tCaptureEnd = Stopwatch.GetTimestamp();
            captureUs = Services.PerfProbeLog.ElapsedUs(tPhase, tCaptureEnd);
            tPhase = tCaptureEnd;
            await RunBackgroundLibraryRebuildAsync(
                version, "sync", 0d, queuedTs, buildInput, multiSelectActive, nextCts.Token,
                progressiveTakeover: allowReplacePreview, ownedCts: nextCts,
                dedicatedWorker: dedicatedWorkerForHeavyWork,
                onWorkerWaitMeasured: waitUs => rebuildWaitUs = waitUs).ConfigureAwait(true);
            if (_isDeviceAppsMode) RefreshDeviceAppsLibraryMatches();
            rebuildUs = Services.PerfProbeLog.ElapsedUs(tPhase, Stopwatch.GetTimestamp());
            return new SyncCoreSplit(prepareUs, prepareWaitUs, adoptUs, reloadGroupsUs, captureUs, rebuildUs, rebuildWaitUs);
        }

        RefreshLibraryRows(force: true);
        if (_isDeviceAppsMode) RefreshDeviceAppsLibraryMatches();
        rebuildUs = Services.PerfProbeLog.ElapsedUs(tPhase, Stopwatch.GetTimestamp());
        return new SyncCoreSplit(prepareUs, prepareWaitUs, adoptUs, reloadGroupsUs, captureUs, rebuildUs, rebuildWaitUs);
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
                // 增补-5：队列轻量回读不带大小字段；若旧列表中有同 BundleId 且同版本的已知大小，则合并保留，避免设备应用页大小短暂闪回"—"。
                var mergedEvent = MergeInstalledSizesIfMissing(device?.InstalledApps, i);
                device?.Apply(mergedEvent);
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
                // P1GUI-P2-01：与 RunDetailProbeSafeAsync 对齐，防止 CLI 在首个 await 前同步 CreateProcessW 阻塞 UI 线程。
                usage = await Task.Run(() => _cli.QueryDiskUsageAsync(udid, _lifetimeCts.Token), _lifetimeCts.Token).ConfigureAwait(true);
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

    private void ResetMarkerTrackingForAdoptedRows()
    {
        foreach (var prevRow in _lastMarkedRows)
        {
            prevRow.Visual = OperationVisual.None;
            prevRow.Marker = LibraryMarker.None;
        }
        if (_lastMarkedGroupBundles.Count > 0)
        {
            foreach (var prevBundle in _lastMarkedGroupBundles)
            {
                if (_libraryView.TryGetGroupRow(prevBundle, out var prevGroup))
                {
                    prevGroup.Visual = OperationVisual.None;
                    prevGroup.GroupVisual = OperationVisual.None;
                    prevGroup.Marker = LibraryMarker.None;
                }
            }
        }
        foreach (var prevInstalledRow in _lastInstalledMarkedRows)
        {
            prevInstalledRow.InstalledState = LibraryInstalledState.None;
        }
        _lastMarkedRows.Clear();
        _lastMarkedGroupBundles.Clear();
        _lastInstalledMarkedRows.Clear();
        _lastMarkerSignature = null;
        _lastInstalledMarkerUdid = null;
        _lastInstalledMarkerDataVersion = -1;
        _lastInstalledMarkerRef = null;
        _lastInstalledMarkerCount = -2;
        _lastInstalledMarkerContentSig = "";
        _cachedInstalledLookup = null;
        _cachedInstalledLookupValid = false;
        _cachedInstalledLookupUdid = null;
        _cachedInstalledLookupDataVersion = -1;
        _cachedInstalledLookupRef = null;
        _cachedInstalledLookupCount = -2;
        _cachedInstalledLookupContentSig = "";
        _lastGroupMarkerListGen = -1;
    }

    private Dictionary<string, InstalledApp>? GetOrBuildInstalledLookup(
        string udid, long dataVersion, IReadOnlyList<InstalledApp>? installed, int installedCount, string contentSig)
    {
        if (_cachedInstalledLookupValid &&
            _cachedInstalledLookupDataVersion == dataVersion &&
            _cachedInstalledLookupCount == installedCount &&
            ReferenceEquals(_cachedInstalledLookupRef, installed) &&
            string.Equals(_cachedInstalledLookupUdid, udid, StringComparison.Ordinal) &&
            string.Equals(_cachedInstalledLookupContentSig, contentSig, StringComparison.Ordinal))
        {
            return _cachedInstalledLookup;
        }

        var lookup = InstalledAppSet.ToLookup(installed);
        _cachedInstalledLookup = lookup;
        _cachedInstalledLookupValid = true;
        _cachedInstalledLookupUdid = udid;
        _cachedInstalledLookupDataVersion = dataVersion;
        _cachedInstalledLookupRef = installed;
        _cachedInstalledLookupCount = installedCount;
        _cachedInstalledLookupContentSig = contentSig;
        return lookup;
    }

    private string GetInstalledContentSignature(IReadOnlyList<InstalledApp>? installed)
    {
        var count = installed?.Count ?? 0;
        if (count == 0) return "";
        if (ReferenceEquals(_lastInstalledMarkerRef, installed) && _lastInstalledMarkerCount == count)
            return _lastInstalledMarkerContentSig;

        var sb = new System.Text.StringBuilder(count * 32);
        for (var i = 0; i < count; i++)
        {
            var app = installed![i];
            sb.Append(app.BundleId).Append('\u001F')
                .Append(app.Version).Append('\u001F')
                .Append(app.VersionKnown ? '1' : '0').Append('\u001F')
                .Append(app.DisplayName).Append('\u001E');
        }
        return sb.ToString();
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
        var installedCount = installed?.Count ?? -1;
        var installedContentSig = GetInstalledContentSignature(installed);
        var isCollapsedMode = _libraryView.BundleMode == LibraryBundleDisplayMode.Collapsed;
        var groupRowsNeedRefresh = isCollapsedMode && _lastGroupMarkerListGen != _libraryRows.Generation;

        // C4（2026-11-04）：输入签名没变就直接跳过（进度事件只改百分比、不改状态；仅大小补全不改名称/版本/BundleId）。
        var markerSignature = MarkerSignature(udid, snapshot, installedContentSig, updateInstalled);
        if (!groupRowsNeedRefresh &&
            string.Equals(markerSignature, _lastMarkerSignature, StringComparison.Ordinal) &&
            updateInstalled == _lastMarkerUpdateInstalled)
        {
            PerfProbeLog("markers skip");
            return;
        }

        _lastMarkerSignature = markerSignature;
        _lastMarkerUpdateInstalled = updateInstalled;

        // P2-05（2026-12-23）+ 2026-12-26 增量 ✓/◐ 优化：
        // ① InstalledState (✓/◐) 仅追踪非 None 行 + 走 BundleId 索引按 O(installed) 更新（无安装时 O(1)）；
        // ② 队列黄/失败红/成功绿仅重置上轮脏行，并按 BundleId 索引只重算受影响行（100k 库 < 1 ms）。
        var dataVersion = _libraryView.DataVersion;
        if (_rowsByBundleDataVersion != dataVersion)
        {
            // 增补-1：清表前先复位上轮被染色的旧行/旧组，避免 DataVersion 变化且队列已清空时旧颜色短暂残留
            foreach (var prevRow in _lastMarkedRows)
            {
                prevRow.Visual = OperationVisual.None;
                prevRow.Marker = LibraryMarker.None;
            }
            if (_lastMarkedGroupBundles.Count > 0)
            {
                foreach (var prevBundle in _lastMarkedGroupBundles)
                {
                    if (_libraryView.TryGetGroupRow(prevBundle, out var prevGroup))
                    {
                        prevGroup.Visual = OperationVisual.None;
                        prevGroup.GroupVisual = OperationVisual.None;
                        prevGroup.Marker = LibraryMarker.None;
                    }
                }
            }
            foreach (var prevInstalledRow in _lastInstalledMarkedRows)
            {
                prevInstalledRow.InstalledState = LibraryInstalledState.None;
            }
            _rowsByBundleCache = null;
            _rowsByBundleDataVersion = dataVersion;
            _lastGroupMarkerListGen = -1;
            _lastMarkedRows.Clear();
            _lastMarkedGroupBundles.Clear();
            _lastInstalledMarkedRows.Clear();
            groupRowsNeedRefresh = isCollapsedMode;
        }

        var needFullInstalled = updateInstalled && (
            !string.Equals(_lastInstalledMarkerUdid, udid, StringComparison.Ordinal) ||
            _lastInstalledMarkerDataVersion != dataVersion ||
            !string.Equals(_lastInstalledMarkerContentSig, installedContentSig, StringComparison.Ordinal));

        // 同一 BundleId 只有一个队列行；操作状态按 (UDID, BundleId) 解析。
        var jobsByBundle = new Dictionary<string, QueueItem>(StringComparer.OrdinalIgnoreCase);
        var visualByBundle = new Dictionary<string, OperationVisual>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in snapshot)
        {
            if (string.IsNullOrWhiteSpace(item.BundleId)) continue;
            jobsByBundle[item.BundleId] = item;
            visualByBundle[item.BundleId] = OperationVisuals.Resolve(item.Kind, item.Status);
        }

        var touchedBundles = new HashSet<string>(jobsByBundle.Keys, StringComparer.OrdinalIgnoreCase);
        _successMarks.CollectBundleIds(udid, touchedBundles);

        var installedLookup = needFullInstalled || touchedBundles.Count > 0
            ? GetOrBuildInstalledLookup(udid, dataVersion, installed, installedCount, installedContentSig)
            : null;

        // 复原上轮被染色的脏行（通常是 0–20 行）
        foreach (var prevRow in _lastMarkedRows)
        {
            prevRow.Visual = OperationVisual.None;
            prevRow.Marker = LibraryMarker.None;
        }
        _lastMarkedRows.Clear();

        HashSet<string>? affectedInstalledBundles = null;
        if (needFullInstalled)
        {
            if (_lastInstalledMarkedRows.Count > 0)
            {
                affectedInstalledBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var prevRow in _lastInstalledMarkedRows)
                {
                    prevRow.InstalledState = LibraryInstalledState.None;
                    if (!string.IsNullOrWhiteSpace(prevRow.BundleId))
                        affectedInstalledBundles.Add(prevRow.BundleId);
                }
                _lastInstalledMarkedRows.Clear();
            }

            var hasInstalled = installedLookup is { Count: > 0 };
            if (hasInstalled || touchedBundles.Count > 0)
            {
                var rowsByBundle = EnsureRowsByBundleCache(dataVersion);
                var identityVisual = BuildInstallIdentityVisuals(jobsByBundle, visualByBundle, useBundleCache: true);

                if (hasInstalled)
                {
                    affectedInstalledBundles ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var bundleId in installedLookup!.Keys)
                    {
                        if (string.IsNullOrWhiteSpace(bundleId)) continue;
                        affectedInstalledBundles.Add(bundleId);
                        if (!rowsByBundle.TryGetValue(bundleId, out var bucket)) continue;
                        var isTouched = touchedBundles.Count > 0 && touchedBundles.Contains(bundleId);
                        for (var i = 0; i < bucket.Count; i++)
                        {
                            var row = bucket[i];
                            var matchKind = InstalledMatcher.Classify(
                                installedLookup, row.BundleId, row.PackageVersionForQueue, row.Name);
                            var nextState = matchKind switch
                            {
                                InstalledMatchKind.SameVersion => LibraryInstalledState.Yes,
                                InstalledMatchKind.OtherVersion => LibraryInstalledState.OtherVersion,
                                _ => LibraryInstalledState.None,
                            };
                            row.InstalledState = nextState;
                            if (nextState != LibraryInstalledState.None)
                                _lastInstalledMarkedRows.Add(row);

                            if (isTouched)
                            {
                                var visual = ResolveRowMarkerVisual(row, udid, jobsByBundle, visualByBundle, identityVisual, installedLookup, matchKind);
                                ApplyRowMarkerVisual(row, visual);
                            }
                        }
                    }
                }

                if (touchedBundles.Count > 0)
                {
                    foreach (var bundleId in touchedBundles)
                    {
                        if (hasInstalled && installedLookup!.ContainsKey(bundleId)) continue;
                        if (!rowsByBundle.TryGetValue(bundleId, out var bucket)) continue;
                        for (var i = 0; i < bucket.Count; i++)
                        {
                            var row = bucket[i];
                            var visual = ResolveRowMarkerVisual(row, udid, jobsByBundle, visualByBundle, identityVisual, installedLookup, precomputedMatch: InstalledMatchKind.None);
                            ApplyRowMarkerVisual(row, visual);
                        }
                    }
                }
            }

            _lastInstalledMarkerUdid = udid;
            _lastInstalledMarkerDataVersion = dataVersion;
            _lastInstalledMarkerRef = installed;
            _lastInstalledMarkerCount = installedCount;
            _lastInstalledMarkerContentSig = installedContentSig;
        }
        else if (touchedBundles.Count > 0)
        {
            // 常见热路径（安装中每 150 ms 一次）：零全表扫描，只按 BundleId 索引重算受影响行！
            var rowsByBundle = EnsureRowsByBundleCache(dataVersion);
            var identityVisual = BuildInstallIdentityVisuals(jobsByBundle, visualByBundle, useBundleCache: true);
            foreach (var bundleId in touchedBundles)
            {
                if (!rowsByBundle.TryGetValue(bundleId, out var bucket)) continue;
                for (var i = 0; i < bucket.Count; i++)
                {
                    var row = bucket[i];
                    var visual = ResolveRowMarkerVisual(row, udid, jobsByBundle, visualByBundle, identityVisual, installedLookup, precomputedMatch: null);
                    ApplyRowMarkerVisual(row, visual);
                }
            }
        }

        // 组行：仅在折叠模式（或需清理上轮残留组染色时）按 O(受影响组) 查 _libraryView.TryGetGroupRow，彻底消除 100k 扫描。
        if (isCollapsedMode && (affectedInstalledBundles is not null || touchedBundles.Count > 0 || _lastMarkedGroupBundles.Count > 0 || groupRowsNeedRefresh))
        {
            var targetGroups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (_lastMarkedGroupBundles.Count > 0)
            {
                foreach (var g in _lastMarkedGroupBundles) targetGroups.Add(g);
            }
            _lastMarkedGroupBundles.Clear();

            if (affectedInstalledBundles is not null)
            {
                foreach (var g in affectedInstalledBundles) targetGroups.Add(g);
            }
            foreach (var g in touchedBundles) targetGroups.Add(g);
            if (groupRowsNeedRefresh)
            {
                foreach (var row in _lastInstalledMarkedRows)
                {
                    if (!string.IsNullOrWhiteSpace(row.BundleId))
                        targetGroups.Add(row.BundleId);
                }
            }

            foreach (var bundleId in targetGroups)
            {
                if (!_libraryView.TryGetGroupRow(bundleId, out var row)) continue;
                UpdateGroupRowMarker(row, bundleId, visualByBundle);
            }
        }
        else if (!isCollapsedMode && _lastMarkedGroupBundles.Count > 0)
        {
            foreach (var prevBundle in _lastMarkedGroupBundles)
            {
                if (_libraryView.TryGetGroupRow(prevBundle, out var prevGroup))
                {
                    prevGroup.Visual = OperationVisual.None;
                    prevGroup.GroupVisual = OperationVisual.None;
                    prevGroup.Marker = LibraryMarker.None;
                }
            }
            _lastMarkedGroupBundles.Clear();
        }

        if (isCollapsedMode)
            _lastGroupMarkerListGen = _libraryRows.Generation;

        perfTotal?.Stop();
        PerfProbeLog($"markers rows={_libraryView.AllFilesCount} uiRows={_libraryRows.Count} full={(needFullInstalled ? 1 : 0)} touched={touchedBundles.Count} ms={(perfTotal?.Elapsed.TotalMilliseconds ?? 0):F2}");
    }

    private void UpdateGroupRowMarker(
        LibraryRow row,
        string bundleId,
        Dictionary<string, OperationVisual> visualByBundle)
    {
        var members = _libraryView.GroupMembers(bundleId);
        LibraryView.ApplyGroupState(row, members);

        row.Visual = OperationVisual.None;
        var hasInstalledMember = members.Any(m => m.InstalledState == LibraryInstalledState.Yes);
        var groupVisual = hasInstalledMember &&
                          visualByBundle.TryGetValue(bundleId, out var resolved)
            ? resolved
            : OperationVisual.None;
        row.GroupVisual = groupVisual;
        if (groupVisual != OperationVisual.None || row.Marker != LibraryMarker.None)
            _lastMarkedGroupBundles.Add(bundleId);
    }

    private static InstalledAppsEvent MergeInstalledSizesIfMissing(
        IReadOnlyList<InstalledApp>? previous,
        InstalledAppsEvent incoming)
    {
        if (previous is null || previous.Count == 0 || incoming.Apps.Count == 0)
            return incoming;

        Dictionary<string, InstalledApp>? prevWithSizes = null;
        foreach (var app in previous)
        {
            if (app.AppSizeBytes is null && app.DataSizeBytes is null) continue;
            if (string.IsNullOrWhiteSpace(app.BundleId)) continue;
            prevWithSizes ??= new Dictionary<string, InstalledApp>(StringComparer.OrdinalIgnoreCase);
            prevWithSizes[app.BundleId] = app;
        }
        if (prevWithSizes is null) return incoming;

        var rebuilt = new List<InstalledApp>(incoming.Apps.Count);
        var anyMerged = false;
        for (var i = 0; i < incoming.Apps.Count; i++)
        {
            var next = incoming.Apps[i];
            if (next.AppSizeBytes is null && next.DataSizeBytes is null &&
                prevWithSizes.TryGetValue(next.BundleId, out var old) &&
                next.VersionKnown == old.VersionKnown &&
                (!next.VersionKnown || string.Equals(next.Version, old.Version, StringComparison.Ordinal)))
            {
                rebuilt.Add(next with { AppSizeBytes = old.AppSizeBytes, DataSizeBytes = old.DataSizeBytes });
                anyMerged = true;
            }
            else
            {
                rebuilt.Add(next);
            }
        }

        return anyMerged ? incoming with { Apps = rebuilt } : incoming;
    }

    private Dictionary<string, List<LibraryRow>> EnsureRowsByBundleCache(long dataVersion)
    {
        if (_rowsByBundleCache is not null && _rowsByBundleDataVersion == dataVersion)
            return _rowsByBundleCache;

        var map = new Dictionary<string, List<LibraryRow>>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in _libraryView.AllFiles)
        {
            if (string.IsNullOrWhiteSpace(row.BundleId)) continue;
            if (!map.TryGetValue(row.BundleId, out var list))
            {
                list = new List<LibraryRow>(1);
                map[row.BundleId] = list;
            }
            list.Add(row);
        }

        _rowsByBundleCache = map;
        _rowsByBundleDataVersion = dataVersion;
        return map;
    }

    private Dictionary<string, OperationVisual> BuildInstallIdentityVisuals(
        Dictionary<string, QueueItem> jobsByBundle,
        Dictionary<string, OperationVisual> visualByBundle,
        bool useBundleCache)
    {
        var identityVisual = new Dictionary<string, OperationVisual>(StringComparer.Ordinal);
        if (jobsByBundle.Count == 0) return identityVisual;

        if (useBundleCache && _rowsByBundleCache is not null)
        {
            foreach (var (bundleId, item) in jobsByBundle)
            {
                if (item.Kind != JobKind.Install || string.IsNullOrWhiteSpace(item.PackageKey)) continue;
                if (!_rowsByBundleCache.TryGetValue(bundleId, out var bucket)) continue;
                for (var i = 0; i < bucket.Count; i++)
                {
                    var row = bucket[i];
                    if (string.Equals(item.PackageKey, row.FilePath, StringComparison.OrdinalIgnoreCase))
                        identityVisual[PackageIdentity(row)] = visualByBundle[bundleId];
                }
            }
            return identityVisual;
        }

        foreach (var row in _libraryView.AllFiles)
        {
            if (!jobsByBundle.TryGetValue(row.BundleId, out var item) || item.Kind != JobKind.Install) continue;
            if (string.IsNullOrWhiteSpace(item.PackageKey)) continue;
            if (!string.Equals(item.PackageKey, row.FilePath, StringComparison.OrdinalIgnoreCase)) continue;
            identityVisual[PackageIdentity(row)] = visualByBundle[row.BundleId];
        }
        return identityVisual;
    }

    private OperationVisual ResolveRowMarkerVisual(
        LibraryRow row,
        string udid,
        Dictionary<string, QueueItem> jobsByBundle,
        Dictionary<string, OperationVisual> visualByBundle,
        Dictionary<string, OperationVisual> identityVisual,
        Dictionary<string, InstalledApp>? installedLookup,
        InstalledMatchKind? precomputedMatch)
    {
        var visual = OperationVisual.None;
        if (jobsByBundle.TryGetValue(row.BundleId, out var item))
        {
            var candidate = visualByBundle[row.BundleId];
            if (candidate != OperationVisual.None)
            {
                if (item.Kind == JobKind.Install)
                {
                    if (string.Equals(item.PackageKey, row.FilePath, StringComparison.OrdinalIgnoreCase) ||
                        identityVisual.ContainsKey(PackageIdentity(row)))
                        visual = candidate;
                }
                else if (item.Status == QueueStatus.Done)
                {
                    visual = candidate;
                }
                else
                {
                    var matchKind = precomputedMatch ?? InstalledMatcher.Classify(
                        installedLookup, row.BundleId, row.PackageVersionForQueue, row.Name);
                    if (matchKind == InstalledMatchKind.SameVersion)
                        visual = candidate;
                }
            }
        }

        if (visual == OperationVisual.None &&
            _successMarks.Contains(udid, row.BundleId, row.PackageVersionForQueue))
            visual = OperationVisual.Succeeded;

        return visual;
    }

    private void ApplyRowMarkerVisual(LibraryRow row, OperationVisual visual)
    {
        row.Visual = visual;
        row.Marker = visual switch
        {
            OperationVisual.Failed => LibraryMarker.Failed,
            OperationVisual.Succeeded => LibraryMarker.Installed,
            OperationVisual.None => LibraryMarker.None,
            _ => LibraryMarker.Queued,
        };
        if (visual != OperationVisual.None)
            _lastMarkedRows.Add(row);
    }

    /// <summary>资料库包身份：名称 + BundleId + 版本 + 大小（2026-11-06 用户定）。</summary>
    private static string PackageIdentity(LibraryRow row)
        => row.Name + "\u001F" + row.BundleId + "\u001F" + row.PackageVersionForQueue + "\u001F"
           + row.FileSize.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// 标记重算输入签名（C4）：设备 + 队列状态/Kind/Key + 已装列表内容（不含大小）+ 绿色版本 + 行数据版本 + 是否重算勾。
    /// 只用于"这轮和上轮完全一样就跳过"，不决定具体行状态（状态仍由下面增量重算得出）。
    /// </summary>
    private string MarkerSignature(
        string udid, IReadOnlyList<QueueItem> snapshot, string installedContentSig, bool updateInstalled)
    {
        var sb = new System.Text.StringBuilder(256 + installedContentSig.Length);
        sb.Append(udid).Append('|').Append(updateInstalled ? '1' : '0').Append('|')
            .Append(_libraryView.DataVersion).Append('|').Append(_successMarks.Version).Append('|');
        foreach (var item in snapshot)
        {
            sb.Append(item.Id).Append(':').Append((int)item.Status).Append(':').Append((int)item.Kind)
                .Append(':').Append(item.PackageKey).Append(':').Append(item.BundleId).Append(';');
        }

        sb.Append('|').Append(installedContentSig);
        return sb.ToString();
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
    private Task RefreshDevicesAsync(bool incremental = false)
        => RefreshDevicesCoreAsync(incremental, waitForFullCompletion: false, ownedFullWaiters: null);

    private async Task RefreshDevicesCoreAsync(
        bool incremental = false,
        bool waitForFullCompletion = false,
        List<TaskCompletionSource>? ownedFullWaiters = null)
    {
        Task? waitTask = null;
        lock (_deviceRefreshWaitGate)
        {
            if (_deviceRefreshing != 0)
            {
                // 审查 A5：被丢弃的刷新不能无声无息——原子记录待补跑标记与等待者
                if (!incremental) _pendingFullDeviceRefresh = 1;
                _deviceRefreshPending = 1;
                if (ownedFullWaiters is { Count: > 0 })
                    (_pendingFullRefreshWaiters ??= new List<TaskCompletionSource>()).AddRange(ownedFullWaiters);
                if (waitForFullCompletion && !incremental && !_shuttingDown)
                {
                    var waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    (_pendingFullRefreshWaiters ??= new List<TaskCompletionSource>()).Add(waiter);
                    waitTask = waiter.Task;
                }
                else
                {
                    return;
                }
            }
            else
            {
                _deviceRefreshing = 1;
            }
        }
        if (waitTask is not null)
        {
            await waitTask.ConfigureAwait(true);
            return;
        }
        try
        {
            var measureB5 = Services.PerfProbeLog.IsEnabled;
            var tDev0 = measureB5 ? Stopwatch.GetTimestamp() : 0L;
            var usbEventTs = Interlocked.Exchange(ref _lastUsbEventTs, 0L);
            long uiApplyUs = 0L;
            var ct = _lifetimeCts.Token;
            var udids = await Task.Run(() => _cli.ListUdidsAsync(ct), ct);
            var seen = new HashSet<string>(udids, StringComparer.Ordinal);
            var refreshedUdids = new HashSet<string>(StringComparer.Ordinal);
            var unsupportedChanged = PruneUnsupportedDevices(seen);

            // B5 优化：刚通过 ListUdidsAsync 确认过在线列表，跳过 Probe 内部冗余 idevice_id -l，
            // 并按不同 UDID 并行探测（限流 4 并发 + 单设备异常隔离，增-05；单设备详情内部另做 4 路只读并行，增补-4）。
            var toProbe = new List<(string Udid, DeviceQueueViewModel? Existing)>(udids.Count);
            foreach (var udid in udids)
            {
                ct.ThrowIfCancellationRequested();
                var existing = Devices.FirstOrDefault(d =>
                    string.Equals(d.Device.Udid, udid, StringComparison.Ordinal));

                if (incremental && _unsupportedDevices.ContainsKey(udid))
                {
                    // 已确认是不支持的早期 Protocol v1 设备：增量刷新跳过重复探测，拔插或手动全量刷新才重测
                    continue;
                }

                if (incremental
                    && existing is not null
                    && existing.Device.Online
                    && !string.IsNullOrEmpty(existing.Device.Product)
                    && !string.IsNullOrEmpty(existing.Device.Version))
                {
                    // 增量刷新：本来在线且身份已识别的设备跳过 Probe/详情/回读，避免惊动正在执行队列任务的设备
                    continue;
                }

                toProbe.Add((udid, existing));
            }

            var probeResults = await ProbeDevicesBoundedAsync(toProbe, ct);
            IReadOnlyList<QueueColumn>? orderedQueueColumns = null;

            foreach (var (udid, existing, probe, cachedTotalBytes) in probeResults)
            {
                ct.ThrowIfCancellationRequested();
                if (probe.IsUnsupportedLegacyProtocol)
                {
                    var displayName = string.IsNullOrWhiteSpace(probe.Name) ? Strings.Device_UnknownName : probe.Name;
                    var isFirst = !_unsupportedDevices.TryGetValue(udid, out var prevName);
                    if (isFirst || !string.Equals(prevName, displayName, StringComparison.Ordinal))
                    {
                        _unsupportedDevices[udid] = displayName;
                        unsupportedChanged = true;
                    }
                    if (isFirst)
                    {
                        var shortUdid = udid.Length > 8 ? udid[..8] : udid;
                        var proto = string.IsNullOrWhiteSpace(probe.ProtocolVersion) ? "1" : probe.ProtocolVersion;
                        AppendLog(
                            $"[{displayName} ({shortUdid})] 检测到早期设备（Protocol v{proto} / iPhone OS 1.x），lockdown SSL 握手失败（-5），无 IPA 安装协议，已忽略",
                            LogKind.Detail);
                        ReportStatus(
                            Strings.Format(nameof(Strings.Main_Status_UnsupportedLegacyDeviceFormat), displayName),
                            recordHistory: false,
                            isRoutine: true);
                    }
                    continue;
                }

                if (!probe.Present)
                {
                    _deviceProbeFailStreak++;   // 在列表里但探测失败 → 计一次（审查 A5 退避用）
                    continue;
                }

                if (_unsupportedDevices.Remove(udid))
                    unsupportedChanged = true;
                _deviceProbeFailStreak = 0;

                var tApply0 = measureB5 ? Stopwatch.GetTimestamp() : 0L;
                if (existing is null)
                {
                    // 先在未挂订阅时一次性填好全部探测字段与缓存容量，避免触发多次 RaiseDerived 与 RefreshSpaceForecast
                    var device = new DeviceInfo { Udid = udid, Online = true };
                    device.BeginUpdate();
                    try
                    {
                        device.Name = string.IsNullOrEmpty(probe.Name) ? Strings.Device_UnknownName : probe.Name;
                        device.Product = probe.ProductType;
                        device.Version = probe.Version;
                        device.CpuArch = probe.CpuArch;
                        ApplyProbe(device, probe);
                        if (cachedTotalBytes is > 0) device.SetCachedTotalBytes(cachedTotalBytes.Value);
                    }
                    finally { device.EndUpdate(); }
                    var queueVm = new DeviceQueueViewModel(_queue, device);
                    orderedQueueColumns ??= QueueColumns.OrderedVisible(_queueColumnSettings);
                    queueVm.ApplyQueueColumns(orderedQueueColumns);
                    queueVm.Device.PropertyChanged += (_, args) =>
                    {
                        if (args.PropertyName == nameof(DeviceInfo.Online)) OnDeviceOnlineChanged(queueVm);
                    };
                    _queue.SetDeviceIdentity(udid, probe.ProductType, probe.Version, probe.Name);
                    Devices.Add(queueVm);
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
                        if (cachedTotalBytes is > 0)
                            existing.Device.SetCachedTotalBytes(cachedTotalBytes.Value);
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

            if (unsupportedChanged)
                OnPropertyChanged(nameof(DeviceStripEmptyText));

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
            if (ownedFullWaiters is not null)
            {
                foreach (var waiter in ownedFullWaiters)
                    waiter.TrySetResult();
            }

            bool retry = false, retryFull = false;
            List<TaskCompletionSource>? orphaned = null, nextWaiters = null;
            lock (_deviceRefreshWaitGate)
            {
                _deviceRefreshing = 0;
                // 被丢弃的那次刷新原子取走并补跑，避免与入口登记 waiter 竞态
                if (_deviceRefreshPending == 1)
                {
                    _deviceRefreshPending = 0;
                    if (_shuttingDown)
                    {
                        orphaned = _pendingFullRefreshWaiters;
                        _pendingFullRefreshWaiters = null;
                    }
                    else
                    {
                        retry = true;
                        retryFull = _pendingFullDeviceRefresh == 1;
                        _pendingFullDeviceRefresh = 0;
                        if (retryFull)
                        {
                            nextWaiters = _pendingFullRefreshWaiters;
                            _pendingFullRefreshWaiters = null;
                        }
                    }
                }
                else if (_shuttingDown)
                {
                    orphaned = _pendingFullRefreshWaiters;
                    _pendingFullRefreshWaiters = null;
                }
            }
            if (orphaned is not null)
            {
                foreach (var waiter in orphaned)
                    waiter.TrySetResult();
            }
            if (retry)
                _ = SafeFireAndForget.Run(() => RefreshDevicesCoreAsync(incremental: !retryFull, ownedFullWaiters: nextWaiters), "重试设备刷新");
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
            var udids = await Task.Run(() => _cli.ListUdidsAsync(_lifetimeCts.Token), _lifetimeCts.Token);
            _pollErrorLogged = false;
            var seen = new HashSet<string>(udids, StringComparer.Ordinal);
            if (PruneUnsupportedDevices(seen))
                OnPropertyChanged(nameof(DeviceStripEmptyText));
            var effectiveSeen = _unsupportedDevices.Count == 0
                ? seen
                : seen.Where(u => !_unsupportedDevices.ContainsKey(u)).ToHashSet(StringComparer.Ordinal);
            var online = Devices.Where(d => d.Device.Online)
                .Select(d => d.Device.Udid)
                .ToHashSet(StringComparer.Ordinal);

            // 插回（effectiveSeen 有、我们标离线）/ 拔掉（我们标在线、effectiveSeen 没有）/ 全新设备 → 走增量刷新
            if (!online.SetEquals(effectiveSeen) || effectiveSeen.Any(u => Devices.All(d => d.Device.Udid != u)))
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

    /// <summary>在线设备排前面、离线的排最后（2026-11-02 用户定：离线 tab 置灰并自动置后）；组内按用户拖动顺序（Device.TabOrder）。</summary>
    private void ArrangeDevices() => DeviceOrder.ArrangeByOrder(Devices, d => d.Device.Udid, _deviceTabOrder);

    /// <summary>
    /// 设备页签拖动排序（DeviceTabStrip.TabReordered 在集合尚未 Move 前触发）：
    /// 按 oldIndex/newIndex 重排 <see cref="Devices"/>（在线组/离线组各自组内），并把当前设备顺序 + 历史未出现的 UDID
    /// 合并保存到设置键 Device.TabOrder（新设备保留在组内末尾，离线设备历史顺序不丢）。
    /// </summary>
    internal void HandleDeviceTabReordered(object item, int oldIndex, int newIndex)
    {
        if (item is not DeviceQueueViewModel moved) return;
        var currentIndex = Devices.IndexOf(moved);
        if (currentIndex < 0) return;
        if (oldIndex < 0 || oldIndex >= Devices.Count || newIndex < 0 || newIndex >= Devices.Count) return;
        if (currentIndex != oldIndex) oldIndex = currentIndex;
        if (oldIndex == newIndex) return;

        // 严格限定同组（在线组 / 离线组）内排序，防止跨组写入混合顺序
        var target = Devices[newIndex];
        if (target.IsOnline != moved.IsOnline) return;

        Devices.Move(oldIndex, newIndex);

        // 仅在旧偏好中同组设备占据的槽位内更新顺序，避免把当前离线设备的历史高位降级到末尾
        var groupUdids = new List<string>();
        var groupSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var queueVm in Devices)
        {
            if (queueVm.IsOnline != moved.IsOnline) continue;
            var udid = queueVm.Device.Udid?.Trim();
            if (!string.IsNullOrEmpty(udid) && groupSet.Add(udid))
                groupUdids.Add(udid);
        }

        var merged = new List<string>(_deviceTabOrder.Count + groupUdids.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var nextGroupIdx = 0;
        foreach (var existing in _deviceTabOrder)
        {
            var key = existing?.Trim();
            if (string.IsNullOrEmpty(key) || !seen.Add(key)) continue;
            if (groupSet.Contains(key))
            {
                if (nextGroupIdx < groupUdids.Count)
                    merged.Add(groupUdids[nextGroupIdx++]);
            }
            else
            {
                merged.Add(key);
            }
        }
        while (nextGroupIdx < groupUdids.Count)
        {
            var udid = groupUdids[nextGroupIdx++];
            if (seen.Add(udid))
                merged.Add(udid);
        }
        // 确保其余在线/离线组的新设备也保留在偏好末尾
        foreach (var queueVm in Devices)
        {
            var udid = queueVm.Device.Udid?.Trim();
            if (!string.IsNullOrEmpty(udid) && seen.Add(udid))
                merged.Add(udid);
        }

        var serialized = DeviceOrder.SerializeOrder(merged);
        _deviceTabOrder = DeviceOrder.ParseOrder(serialized);
        SaveSetting(LibraryPrefs.DeviceTabOrderSettingKey, serialized);
    }

    /// <summary>设备电源/重命名指令所需的工具链目录（后台线程调用，避免 UI 线程同步 File.Exists）。</summary>
    internal string GetToolkitDir()
    {
        if (_cli is CliRunner runner)
            return runner.ToolkitDir;
        var baseDir = AppContext.BaseDirectory;
        return File.Exists(Path.Combine(baseDir, "ideviceinstaller.exe"))
            ? baseDir
            : Path.Combine(baseDir, "toolkit");
    }

    /// <summary>
    /// 设备页签右键菜单统一执行入口：走 DevicePowerService，全程异步不阻塞 UI。
    /// 按 UDID 防并发重入，确认框返回后复检在线状态，await 后按 UDID 重新定位设备再改名。
    /// </summary>
    internal async Task ExecuteDevicePowerActionAsync(
        string udid,
        string deviceName,
        string actionLabel,
        Func<string, string, CancellationToken, Task<DevicePowerResult>> action,
        string? renameTo = null)
    {
        if (_shuttingDown || string.IsNullOrWhiteSpace(udid)) return;
        var key = udid.Trim();
        var cleanLabel = (actionLabel ?? string.Empty).Trim().TrimEnd('…', '.');

        var deviceVm = Devices.FirstOrDefault(d => string.Equals(d.Device.Udid, key, StringComparison.Ordinal));
        if (deviceVm is null || !deviceVm.IsOnline)
        {
            var offlineMsg = Strings.Format(nameof(Strings.DeviceTab_ActionFailed), cleanLabel, Strings.DeviceTab_OfflineActionDisabled);
            ReportError(offlineMsg, logMessage: offlineMsg, device: deviceVm?.Device);
            return;
        }
        if (!_devicePowerInFlight.Add(key))
            return;

        DevicePowerResult result;
        try
        {
            var toolDir = await Task.Run(GetToolkitDir, _lifetimeCts.Token).ConfigureAwait(true);
            result = await action(toolDir, key, _lifetimeCts.Token).ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_shuttingDown || _lifetimeCts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            result = new DevicePowerResult(false, ex.Message);
        }
        finally
        {
            _devicePowerInFlight.Remove(key);
        }

        var currentDevice = Devices.FirstOrDefault(d => string.Equals(d.Device.Udid, key, StringComparison.Ordinal))?.Device;
        if (result.Ok)
        {
            var message = Strings.Format(nameof(Strings.DeviceTab_ActionSucceeded), cleanLabel, result.Message);
            AppendLog(message, LogKind.End, currentDevice);
            ShowStatus(message);
            if (currentDevice is not null && !string.IsNullOrWhiteSpace(renameTo))
            {
                currentDevice.Name = renameTo.Trim();
                if (!_shuttingDown)
                    await RefreshDevicesAsync(incremental: true).ConfigureAwait(true);
            }
            return;
        }

        var failure = Strings.Format(nameof(Strings.DeviceTab_ActionFailed), cleanLabel, result.Message);
        ReportError(failure, logMessage: failure, device: currentDevice);
    }

    internal async Task OpenSshTerminalAsync(string udid, string deviceName)
    {
        if (_shuttingDown || string.IsNullOrWhiteSpace(udid)) return;
        var key = udid.Trim();
        var displayName = string.IsNullOrWhiteSpace(deviceName) ? key : deviceName;
        var actionLabel = Strings.DeviceTab_OpenSsh;

        var deviceVm = Devices.FirstOrDefault(d => string.Equals(d.Device.Udid, key, StringComparison.Ordinal));
        if (deviceVm is null || !deviceVm.IsOnline)
        {
            var offlineMsg = Strings.Format(nameof(Strings.DeviceTab_ActionFailed), actionLabel, Strings.DeviceTab_OfflineActionDisabled);
            ReportError(offlineMsg, logMessage: $"打开 SSH 终端失败：{displayName}（设备离线）", device: deviceVm?.Device);
            return;
        }

        SshTerminalLaunchResult result;
        try
        {
            var request = new SshTerminalLaunchRequest(key, ManualHost: null, Port: 22, Username: "root", WindowTitle: displayName);
            result = await Task.Run(
                    () => SshTerminalLauncher.LaunchAsync(
                        request,
                        _lifetimeCts.Token,
                        exitCode =>
                        {
                            if (_shuttingDown) return;
                            RunOnUi(() =>
                            {
                                var dev = Devices.FirstOrDefault(d => string.Equals(d.Device.Udid, key, StringComparison.Ordinal))?.Device;
                                if (exitCode is not 0)
                                    AppendLog($"SSH 终端异常退出：{displayName}（退出码 {exitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "未知"}）", LogKind.Detail, dev);
                                else
                                    AppendLog($"SSH 终端已退出：{displayName}", LogKind.Detail, dev);
                            });
                        }),
                    _lifetimeCts.Token)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException) when (_shuttingDown || _lifetimeCts.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            result = new SshTerminalLaunchResult(false, null, null, ex.Message);
        }

        var currentDevice = Devices.FirstOrDefault(d => string.Equals(d.Device.Udid, key, StringComparison.Ordinal))?.Device;
        if (result.Success)
        {
            var portText = result.LocalForwardPort?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—";
            var pidText = result.ProcessId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "—";
            var statusMsg = Strings.Format(nameof(Strings.DeviceTab_OpenSshSucceededFormat), displayName, portText, pidText);
            AppendLog($"已启动 SSH 终端：{displayName}（本地端口 {portText}，PID {pidText}）", LogKind.End, currentDevice);
            ShowStatus(statusMsg);
            return;
        }

        var errDetail = string.IsNullOrWhiteSpace(result.Error) ? Strings.Common_Unknown : result.Error;
        var failure = Strings.Format(nameof(Strings.DeviceTab_ActionFailed), actionLabel, $"{displayName}: {errDetail}");
        ReportError(failure, logMessage: $"打开 SSH 终端失败：{displayName}：{errDetail}", device: currentDevice);
    }

    internal async Task CheckDeviceEnvironmentAsync(DeviceQueueViewModel deviceVm)
    {
        ArgumentNullException.ThrowIfNull(deviceVm);
        if (_shuttingDown || deviceVm.IsCheckingEnvironment) return;

        var udid = deviceVm.Device.Udid;
        var displayName = deviceVm.Device.ShortName;
        if (!deviceVm.IsOnline)
        {
            var offlineMsg = Strings.Format(nameof(Strings.DeviceInfo_Env_StatusFailedFormat), Strings.DeviceTab_OfflineActionDisabled);
            ReportError(offlineMsg, logMessage: $"设备环境检测跳过：{displayName}（设备离线）", device: deviceVm.Device);
            return;
        }

        deviceVm.IsCheckingEnvironment = true;
        ShowStatus(Strings.DeviceInfo_Env_Checking);
        AppendLog($"开始检测设备环境：{displayName}", LogKind.Detail, deviceVm.Device);

        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetimeCts.Token);
            probeCts.CancelAfter(TimeSpan.FromSeconds(25));
            var ct = probeCts.Token;

            var result = await DeviceEnvironmentProbe.EvaluateAsync(
                async token =>
                {
                    var afc2Outcome = await Task.Run(() => _afc.ProbeAfc2Async(udid, bundleId: null, log: null, token), token).ConfigureAwait(false);
                    return afc2Outcome.DeviceUnreachable || afc2Outcome.TimedOut
                        ? DeviceEnvState.Unknown
                        : (afc2Outcome.Afc2 ? DeviceEnvState.Installed : DeviceEnvState.NotInstalled);
                },
                token => Task.Run(() => DeviceEnvironmentProbe.ProbeOpenSshAsync(udid, DeviceEnvironmentProbe.DefaultSshPort, TimeSpan.FromSeconds(4), token), token),
                async token =>
                {
                    var listReq = new AfcListDirRequest(udid, DeviceEnvironmentProbe.DynamicLibrariesPath, AfcBackupContracts.ChannelAfc2);
                    var listOutcome = await Task.Run(() => _afc.ListDirectoryAsync(listReq, log: null, token), token).ConfigureAwait(false);
                    return listOutcome.Success
                        ? new DynamicLibrariesListing(true, listOutcome.Entries.Select(e => e.Name).ToArray())
                        : new DynamicLibrariesListing(false, Array.Empty<string>(), listOutcome.Error);
                },
                async token =>
                {
                    var (s, src, n) = await ProbeAppSyncViaSshDpkgAsync(udid, token).ConfigureAwait(false);
                    return new SshDpkgProbeResult(s, src, n);
                },
                ct).ConfigureAwait(true);

            var afc2State = result.Afc2;
            var sshState = result.OpenSsh;
            var appSyncState = result.AppSync;
            var appSyncSource = result.AppSyncSource;
            var note = result.Note;

            if (_shuttingDown) return;

            deviceVm.EnvironmentResult = result;
            deviceVm.IsCheckingEnvironment = false;

            var summary = deviceVm.EnvironmentStatusMenuText;
            var bannerNote = string.IsNullOrWhiteSpace(result.SshBanner) ? "" : $"，banner={result.SshBanner}";
            var extraNote = string.IsNullOrWhiteSpace(note) ? "" : $"（{note}）";
            AppendLog($"环境检测完成：{displayName} — AFC2={afc2State}，OpenSSH={sshState}，AppSync={appSyncState}（{appSyncSource}）{bannerNote}{extraNote}", LogKind.End, deviceVm.Device);
            ShowStatus($"{displayName} · {summary}");
        }
        catch (OperationCanceledException) when (_shuttingDown || _lifetimeCts.IsCancellationRequested)
        {
            deviceVm.IsCheckingEnvironment = false;
        }
        catch (Exception ex)
        {
            if (_shuttingDown) return;
            deviceVm.IsCheckingEnvironment = false;
            var msg = Strings.Format(nameof(Strings.DeviceInfo_Env_StatusFailedFormat), ex.Message);
            ReportError(msg, logMessage: $"设备环境检测失败：{displayName} — {ex.Message}", device: deviceVm.Device);
        }
    }

    private static async Task<(DeviceEnvState State, string Source, string? Note)> ProbeAppSyncViaSshDpkgAsync(
        string udid,
        CancellationToken ct)
    {
        UsbmuxTcpForwarder? forwarder = null;
        try
        {
            forwarder = await UsbmuxTcpForwarder.StartAsync(udid, DeviceEnvironmentProbe.DefaultSshPort, ct)
                .ConfigureAwait(false);
            var connInfo = new Renci.SshNet.ConnectionInfo(
                "127.0.0.1",
                forwarder.LocalPort,
                DeviceEnvironmentProbe.DefaultSshUsername,
                new Renci.SshNet.PasswordAuthenticationMethod(
                    DeviceEnvironmentProbe.DefaultSshUsername,
                    DeviceEnvironmentProbe.DefaultSshPassword))
            {
                Timeout = TimeSpan.FromSeconds(6),
            };

            var ssh = new Renci.SshNet.SshClient(connInfo);
            ssh.HostKeyReceived += (_, e) => e.CanTrust = true;
            using var cancelReg = ct.Register(() =>
            {
                try { ssh.Disconnect(); } catch { }
            });

            var runTask = Task.Run(() =>
            {
                ct.ThrowIfCancellationRequested();
                ssh.Connect();
                using var cmd = ssh.CreateCommand($"cat -- {DeviceEnvironmentProbe.DpkgStatusPath}");
                cmd.CommandTimeout = TimeSpan.FromSeconds(8);
                var stdout = cmd.Execute();
                return (ExitStatus: cmd.ExitStatus, StdOut: stdout, StdErr: cmd.Error);
            });

            try
            {
                var res = await runTask.WaitAsync(ct).ConfigureAwait(false);
                try { if (ssh.IsConnected) ssh.Disconnect(); } catch { }
                try { ssh.Dispose(); } catch { }

                if (res.ExitStatus != 0 || string.IsNullOrWhiteSpace(res.StdOut))
                    return (DeviceEnvState.Unknown, DeviceEnvSources.SshFailed, string.IsNullOrWhiteSpace(res.StdErr) ? $"dpkg 读取失败（退出码 {res.ExitStatus}）" : res.StdErr.Trim());

                var found = DeviceEnvironmentProbe.IsAppSyncInstalledInDpkgStatus(res.StdOut);
                return (found ? DeviceEnvState.Installed : DeviceEnvState.NotInstalled, DeviceEnvSources.SshDpkg, null);
            }
            catch
            {
                _ = runTask.ContinueWith(static (t, state) =>
                {
                    var c = (Renci.SshNet.SshClient)state!;
                    _ = t.Exception;
                    try { if (c.IsConnected) c.Disconnect(); } catch { }
                    try { c.Dispose(); } catch { }
                }, ssh, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                throw;
            }
        }
        catch (Renci.SshNet.Common.SshAuthenticationException)
        {
            return (DeviceEnvState.Unknown, DeviceEnvSources.SshAuthFailed, "SSH 默认密码认证失败");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return (DeviceEnvState.Unknown, DeviceEnvSources.SshFailed, ex.Message);
        }
        finally
        {
            if (forwarder is not null)
                await forwarder.DisposeAsync().ConfigureAwait(false);
        }
    }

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
            catch (OperationCanceledException) when (token.IsCancellationRequested || _shuttingDown || _lifetimeCts.IsCancellationRequested)
            {
                // 断开/重连/关窗取消
            }
            finally
            {
                _reconnectTimers.TryRemove(new KeyValuePair<string, CancellationTokenSource>(udid, cts));
                try { cts.Dispose(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed */ }
            }
        }, "联机恢复");
    }

    private void CancelReconnectResume(string udid)
    {
        if (_reconnectTimers.TryRemove(udid, out var cts))
        {
            // P2：CTS 仅由 ScheduleReconnectResume 任务在 finally 释放，此处仅取消避免竞态 ODE
            try { cts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: CTS already disposed during scan/close */ }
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

    private async Task<(string Udid, DeviceQueueViewModel? Existing, DeviceProbe Probe, long? CachedTotalBytes)[]> ProbeDevicesBoundedAsync(
        List<(string Udid, DeviceQueueViewModel? Existing)> toProbe,
        CancellationToken ct)
    {
        if (toProbe.Count == 0)
            return Array.Empty<(string Udid, DeviceQueueViewModel? Existing, DeviceProbe Probe, long? CachedTotalBytes)>();

        if (toProbe.Count == 1)
        {
            var item = toProbe[0];
            var (probe, cachedBytes) = await ProbeSingleWithProfileAsync(item.Udid, ct);
            return new[] { (item.Udid, item.Existing, probe, cachedBytes) };
        }

        const int maxConcurrency = 4;
        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);
        return await Task.WhenAll(toProbe.Select(async item =>
        {
            await gate.WaitAsync(ct);
            try
            {
                var (probe, cachedBytes) = await ProbeSingleWithProfileAsync(item.Udid, ct);
                return (item.Udid, item.Existing, Probe: probe, CachedTotalBytes: cachedBytes);
            }
            finally
            {
                gate.Release();
            }
        }));
    }

    private async Task<(DeviceProbe Probe, long? CachedTotalBytes)> ProbeSingleWithProfileAsync(string udid, CancellationToken ct)
    {
        var probe = await ProbeSingleSafeAsync(udid, ct).ConfigureAwait(false);
        if (!probe.Present)
            return (probe, null);

        var profiles = await GetDeviceProfilesAsync().ConfigureAwait(false);
        if (profiles is null)
            return (probe, null);

        var profileKey = DeviceProfileKey.Create(udid, probe.Ecid, probe.ProductType, probe.Serial, probe.Version);
        var cached = profiles.TryGet(profileKey);
        return (probe, cached is { TotalBytes: > 0 } ? cached.TotalBytes : null);
    }

    private Task<DeviceProfileDatabase?> GetDeviceProfilesAsync()
        => _deviceProfilesTask ?? Task.FromResult<DeviceProfileDatabase?>(null);

    private async Task<DeviceProbe> ProbeSingleSafeAsync(string udid, CancellationToken ct)
    {
        try
        {
            // P1GUI-P2-01：与 RunDetailProbeSafeAsync 对齐，防止 CLI 在首个 await 前同步 CreateProcessW 阻塞 UI 线程。
            return await Task.Run(() => _cli.ProbeKnownPresentAsync(udid, ct), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppendLog($"探测设备 {udid} 异常，已跳过本轮：{ex.GetType().Name}: {ex.Message}", LogKind.Detail);
            return DeviceProbe.Missing;
        }
    }

    private async Task<T> RunDetailProbeSafeAsync<T>(
        string udid,
        string label,
        Func<Task<T>> action,
        T fallback,
        CancellationToken ct)
    {
        try
        {
            // P1-04：探针 CLI 在首个 await 之前会同步 CreateProcessW；统一调度到线程池，
            // 保证 UI 线程零同步进程启动（取消令牌透传，异常仍在本方法内隔离）。
            return await Task.Run(action, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppendLog($"读取设备 {udid} {label} 异常，已隔离：{ex.GetType().Name}: {ex.Message}", LogKind.Detail);
            return fallback;
        }
    }

    private void WireDeviceProfileCache()
    {
        if (_cli is not CliRunner cliRunner || _deviceProfilesTask is null) return;
        cliRunner.EnclosureColorLookup = key =>
        {
            if (IsDbAccessBlocked) return null;
            var profilesTask = _deviceProfilesTask;
            return profilesTask is { IsCompletedSuccessfully: true }
                ? profilesTask.Result?.TryGet(key)?.EnclosureColor
                : null;
        };
        cliRunner.EnclosureColorStore = (key, color) =>
        {
            if (IsDbAccessBlocked) return;
            _ = SafeFireAndForget.Run(() => TrackBackgroundDbTask(() => Task.Run(() =>
            {
                if (IsDbAccessBlocked) return;
                // 后台线程等待设备档案库打开任务（内部已吞异常并回落 null）。
                var profiles = _deviceProfilesTask is { } task ? task.GetAwaiter().GetResult() : null;
                if (profiles is null || IsDbAccessBlocked) return;
                profiles.Upsert(key, color, totalBytes: null);
            })), "保存设备外壳色缓存");
        };
    }

    /// <summary>
    /// M4-b4 / 性能-4：每台设备的"慢信息"（容量 + 电池三条）后台并行补齐，不挡设备列表与扫描；
    /// 同一台设备同时只跑一份（<see cref="_detailRefreshing"/>）。
    /// **电池健康 / 电量 / 规格每次重连必查，不做任何缓存或负缓存。**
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
            var spaceTask = RunDetailProbeSafeAsync(udid, "磁盘空间", () => _cli.QueryDiskUsageAsync(udid, ct), DiskUsage.Unknown, ct);
            var usageTask = RunDetailProbeSafeAsync(udid, "电量", () => _cli.ReadBatteryUsageAsync(udid, ct), Services.Diagnostics.BatteryUsage.Unknown, ct);
            var healthTask = RunDetailProbeSafeAsync(udid, "电池健康", () => _cli.ReadBatteryHealthAsync(udid, ct), Services.Diagnostics.BatteryHealth.Unknown, ct);
            var specTask = RunDetailProbeSafeAsync(udid, "电池规格", () => _cli.ReadBatterySpecAsync(udid, ct), Services.Diagnostics.BatterySpec.Unknown, ct);
            await Task.WhenAll(spaceTask, usageTask, healthTask, specTask);

            var space = await spaceTask;
            var usage = await usageTask;
            var health = await healthTask;
            var spec = await specTask;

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

            if (!IsDbAccessBlocked && space.Ok && space.TotalBytes > 0)
            {
                var profiles = await GetDeviceProfilesAsync().ConfigureAwait(true);
                if (profiles is not null)
                {
                    var profileKey = DeviceProfileKey.Create(udid, device.Ecid, device.Product, device.Serial, device.Version);
                    if (profileKey.IsValid && profiles.TryGet(profileKey)?.TotalBytes != space.TotalBytes)
                    {
                        var totalBytes = space.TotalBytes;
                        _ = SafeFireAndForget.Run(
                            () => TrackBackgroundDbTask(() => Task.Run(() =>
                            {
                                if (IsDbAccessBlocked) return;
                                profiles.Upsert(profileKey, enclosureColor: null, totalBytes);
                            })),
                            "保存设备容量缓存");
                    }
                }
            }
            static string FormatBatteryUsageLog(Services.Diagnostics.BatteryUsage u)
            {
                if (u.Percent is not { } pct) return "未知";
                if (u.Charging) return $"{pct}%（充电中）";
                if (u.FullyCharged) return $"{pct}%（已充满）";
                return $"{pct}%";
            }
            static string FormatBatteryHealthLog(Services.Diagnostics.BatteryHealth h)
            {
                if (h.Ratio is not { } ratio) return "未知";
                var pct = (ratio * 100).ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
                return h.Unreliable ? $"{pct}%（不可信）" : $"{pct}%";
            }
            var spaceLog = space.Ok
                ? $"可用 {space.FreeBytes / 1073741824.0:F1} / {space.TotalBytes / 1073741824.0:F1} GB"
                : "未知";
            AppendLog(
                $"设备信息：{device.ShortName} 容量 {spaceLog}、" +
                $"电量 {FormatBatteryUsageLog(usage)}、" +
                $"健康 {FormatBatteryHealthLog(health)}",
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

    /// <summary>
    /// 后台两段回读某设备已安装集合：
    /// 第 1 段不请求 StaticDiskUsage/DynamicDiskUsage，秒出名单与资料库「✓ 已装」勾列；
    /// 第 2 段仅在有用户 App 时补拉完整大小（结果经 _queueEvents 投递回 UI 线程原地更新）。
    /// </summary>
    private async Task PrefetchInstalledAsync(string udid)
    {
        if (_shuttingDown) return;          // 审查 P2-2
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var shortUdid = udid[..Math.Min(8, udid.Length)];
        try
        {
            _readback.Invalidate(udid);
            var ct = _lifetimeCts.Token;
            var lightApps = await Task.Run(() => _readback.ListInstalledAsync(udid, ct, includeDiskUsage: false), ct);
            var lightMs = sw.ElapsedMilliseconds;
            _queueEvents.Report(new InstalledAppsEvent(udid, lightApps));
            AppendLog($"[{shortUdid}] 已回读安装列表（轻量）：{lightApps.Count} 个 App，{lightMs} ms", LogKind.Detail);

            if (_shuttingDown || ct.IsCancellationRequested || lightApps.Count == 0) return;

            var swFull = System.Diagnostics.Stopwatch.StartNew();
            var fullApps = await Task.Run(() => _readback.ListInstalledAsync(udid, ct, includeDiskUsage: true), ct);
            swFull.Stop();
            if (_shuttingDown || ct.IsCancellationRequested) return;
            _queueEvents.Report(new InstalledAppsEvent(udid, fullApps));
            AppendLog($"[{shortUdid}] 已补全应用大小：{fullApps.Count} 个 App，{swFull.ElapsedMilliseconds} ms", LogKind.Detail);

            // 设备重连/刷新后后台并行预读设备图标与加密状态（含实时购买者 iTunesMetadata.plist），仅内存缓存。
            _ = SafeFireAndForget.Run(() => PrefetchDeviceExtrasAsync(udid, fullApps, ct), "预读设备图标与加密状态");
        }
        catch (OperationCanceledException) when (_shuttingDown || _lifetimeCts.IsCancellationRequested)
        {
            // 关窗取消：不记红字错误
        }
        catch (Exception ex)
        {
            ReportError(
                Strings.Format(nameof(Strings.Main_Status_ReadInstalledFailedFormat), shortUdid, ex.Message),
                logMessage: $"[{shortUdid}] 未能回读安装列表：{ex.Message}");
        }
    }

}

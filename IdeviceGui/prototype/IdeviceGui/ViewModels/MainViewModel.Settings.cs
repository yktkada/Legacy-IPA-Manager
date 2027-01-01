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
using IdeviceGui.ViewModels.Backups;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using GridColumnState = IdeviceGui.ViewModels.Library.GridColumnState;

namespace IdeviceGui.ViewModels;

internal sealed partial class MainViewModel
{
    /// <summary>设置快照（2026-11-02 设置窗口）：设备轮询秒数 / 断连自动继续 / 图标 / 扫描批大小。</summary>
    private int _devicePollSeconds = 2;
    private bool _autoResume = true;
    private bool _relaxIphone6To4Inch;
    private bool _showHorizontalScrollBar = true;

    public bool ShowHorizontalScrollBar
    {
        get => _showHorizontalScrollBar;
        private set => SetProperty(ref _showHorizontalScrollBar, value);
    }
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
    private bool _highPerformanceScrolling = true;
    private int _scrollPreviewThresholdRows = IdeviceShared.DeferredScrollPreviewController.DefaultSpeedThresholdRowsPer100Ms;
    private int _scrollPreviewIntervalMs = IdeviceShared.DeferredScrollPreviewController.DefaultPreviewIntervalMs;
    private bool _suppressLowIntegrityWarning;

    internal bool IconLoadWhileDragging => _iconLoadWhileDragging;
    public bool HighPerformanceScrolling => _highPerformanceScrolling;
    public int ScrollPreviewThresholdRows => _scrollPreviewThresholdRows;
    public int ScrollPreviewIntervalMs => _scrollPreviewIntervalMs;
    internal bool SuppressLowIntegrityWarning => _suppressLowIntegrityWarning;

    /// <summary>「设置」窗口是否已打开（防重复开窗）。</summary>
    private bool _settingsWindowOpen;

    /// <summary>文件日志是否开启（设置键 Log.ToFile；2026-11-02 起可在设置窗口改）。</summary>
    private bool _logToFile = true;

    /// <summary>界面语言偏好（设置键 Ui.Language；重启生效）。</summary>
    private string _uiLanguage = UiLanguage.SystemSetting;

    /// <summary>外观主题配置（设置键 Ui.ThemeStyle / Ui.ColorMode / Ui.MicaBackdrop / Ui.ClickSpring；重启生效）。</summary>
    private IdeviceGui.Views.ThemeConfig _themeConfig = IdeviceGui.Views.ThemeConfig.Default;

    /// <summary>允许程序在程序目录外写入（设置键 Security.AllowOutsideProgramDirWrite；默认关）。</summary>
    private bool _allowOutsideProgramDirWrite;

    /// <summary>应用备份数据文件写入时是否执行 FlushFileBuffers 强刷落盘（设置键 Security.BackupFlushToDisk；默认开）。</summary>
    private bool _backupFlushToDisk = true;
    private string _ipaExtractMode = SshTarIpaExtractor.ModeAfc;

    /// <summary>加密状态列简洁模式（设置键 Security.SimpleCryptDisplay；默认关）。</summary>
    private bool _simpleCryptDisplay;

    /// <summary>架构列简洁模式（设置键 Library.SimpleArchDisplay；默认关）。</summary>
    private bool _simpleArchDisplay;

    internal readonly record struct PendingSettingWrite(string Key, string Value, long Version);

    // 设置写入队列（审查 N7）：SaveSetting 只入队，落库走一次事务；设置窗口「应用」会 await FlushSettingsAsync
    private readonly object _settingsWriteGate = new();
    private readonly List<PendingSettingWrite> _pendingSettingsWrites = new();
    private readonly Dictionary<string, long> _settingsKeyVersions = new(StringComparer.Ordinal);
    private long _nextSettingVersion;
    private Task _settingsWriteTask = Task.CompletedTask;
    private int _settingsBatchDepth;
    // P2-05：记录当前设置批次排队的键，供设置窗口失败回退时只撤销本次 Apply 的待写项
    private List<string>? _currentSettingsBatchKeys;
    private IReadOnlyList<string> _lastSettingsBatchKeys = Array.Empty<string>();
    private bool _settingsWriteIncomplete;

    /// <summary>
    /// 设置写入统一走后台（Task 内 try/catch；审查 N2/N9 的口径）。
    /// **2026-11-03 审查 N7 修复**：不再"每键一个 fire-and-forget"，改为入队 + 一次事务批量写；
    /// 失败会写日志（之前被吞掉），设置窗口「应用」会 await <see cref="FlushSettingsAsync"/> 确保写完。
    /// </summary>
    private void BeginSettingsBatch()
    {
        lock (_settingsWriteGate)
        {
            _settingsBatchDepth++;
            if (_settingsBatchDepth == 1)
                _currentSettingsBatchKeys = new List<string>();
        }
    }

    private void EndSettingsBatch(bool flush = true)
    {
        bool shouldFlush;
        lock (_settingsWriteGate)
        {
            if (_settingsBatchDepth > 0) _settingsBatchDepth--;
            if (_settingsBatchDepth == 0)
            {
                _lastSettingsBatchKeys = _currentSettingsBatchKeys is { Count: > 0 } batchKeys
                    ? batchKeys.ToArray()
                    : Array.Empty<string>();
                _currentSettingsBatchKeys = null;
            }
            shouldFlush = flush && _settingsBatchDepth == 0 && _pendingSettingsWrites.Count > 0 && !_dbRecoveryBarrier;
        }
        if (shouldFlush)
            _ = SafeFireAndForget.Run(FlushSettingsIgnoreAlreadyReportedAsync, "保存设置");
    }

    private void SaveSetting(string key, string value)
    {
        if (_db is null) return;
        bool shouldFlush;
        lock (_settingsWriteGate)
        {
            EnqueueSettingLocked(key, value);
            if (_settingsBatchDepth > 0) _currentSettingsBatchKeys?.Add(key);
            shouldFlush = _settingsBatchDepth == 0 && !_dbRecoveryBarrier;
        }
        if (shouldFlush)
            _ = SafeFireAndForget.Run(FlushSettingsIgnoreAlreadyReportedAsync, "保存设置");   // 常规路径自动落库（窗口"应用"会再 await 一次确保完成）
    }

    private void EnqueueSettingLocked(string key, string value)
    {
        var version = ++_nextSettingVersion;
        _settingsKeyVersions[key] = version;
        _pendingSettingsWrites.Add(new PendingSettingWrite(key, value, version));
    }

    /// <summary>
    /// S3-P2-2：把列配置（Grid.Columns + Grid.Columns.Version）排入同一设置待写批次，
    /// 供设置窗口在单次 SQLite 事务内与其它设置项原子提交。
    /// </summary>
    internal IReadOnlyList<string> QueueGridColumnsForBatch(IReadOnlyList<GridColumnState> states)
    {
        if (_db is null) return Array.Empty<string>();
        var keys = new[] { LibraryColumns.GridColumnsKey, LibraryColumns.GridColumnsVersionKey };
        var serialized = LibraryColumns.Serialize(states);
        var versionText = LibraryColumns.LayoutVersion.ToString(System.Globalization.CultureInfo.InvariantCulture);
        lock (_settingsWriteGate)
        {
            EnqueueSettingLocked(LibraryColumns.GridColumnsKey, serialized);
            EnqueueSettingLocked(LibraryColumns.GridColumnsVersionKey, versionText);
            if (_settingsBatchDepth > 0)
            {
                _currentSettingsBatchKeys?.Add(LibraryColumns.GridColumnsKey);
                _currentSettingsBatchKeys?.Add(LibraryColumns.GridColumnsVersionKey);
            }
        }
        return keys;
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

    /// <summary>P2-05：最近一次 ApplySettings(persist: true) 批次排队的设置键（副本）。</summary>
    internal IReadOnlyList<string> LastSettingsBatchKeys
    {
        get { lock (_settingsWriteGate) return _lastSettingsBatchKeys.ToArray(); }
    }

    /// <summary>
    /// 撤销待写设置（P2-05）：传 <paramref name="keys"/> 时**只移除这些键**（本次 Apply 排队的），
    /// 保留其它来源（主窗口/后台）排队的待写设置；不传则保持旧语义清空全部。
    /// </summary>
    internal void DiscardPendingSettingsWrites(IReadOnlyCollection<string>? keys = null)
    {
        lock (_settingsWriteGate)
        {
            if (keys is null)
            {
                _pendingSettingsWrites.Clear();
                return;
            }

            if (keys.Count == 0) return;
            var keySet = new HashSet<string>(keys, StringComparer.Ordinal);
            _pendingSettingsWrites.RemoveAll(kv => keySet.Contains(kv.Key));
        }
    }

    /// <summary>把排队的设置一次事务写入（可 await）；失败写日志，不再静默吞掉（审查 N7 / P1-6）。</summary>
    internal Task FlushSettingsAsync()
    {
        if (_db is null) return Task.CompletedTask;

        var db = _db;
        lock (_settingsWriteGate)
        {
            if (_dbRecoveryBarrier)
                return Task.FromException(new InvalidOperationException(Strings.Settings_Error_DbRecovering));
            if (_pendingSettingsWrites.Count == 0) return _settingsWriteTask;
            var batch = new List<PendingSettingWrite>(_pendingSettingsWrites);
            _pendingSettingsWrites.Clear();

            var previous = _settingsWriteTask;
            _settingsWriteTask = WriteSettingsBatchAfterAsync(previous, db, batch);
            return _settingsWriteTask;
        }
    }

    /// <summary>
    /// P2-04：关窗布局 / 列配置保存统一挂到设置写入串行链（_settingsWriteTask），
    /// 与设置刷盘及 ShutdownAsync 共用同一顺序，避免裸 Task.Run 与关窗释库并发写同一 SQLite 连接。
    /// 调用方等待超时只放弃等待、不取消已排队写入，并立即 MarkSettingsWriteIncompleteForClosing()。
    /// </summary>
    internal Task SaveCloseLayoutAndColumnsAsync(LayoutState layout, IReadOnlyList<GridColumnState> columns)
    {
        var db = _db;
        if (db is null) return Task.CompletedTask;

        Task task;
        lock (_settingsWriteGate)
        {
            if (_dbRecoveryBarrier || _dbRecoveryAborted || _settingsWriteIncomplete)
                return Task.CompletedTask;
            var previous = _settingsWriteTask;
            task = SaveCloseLayoutAndColumnsAfterAsync(previous, db, layout, columns);
            _settingsWriteTask = task;
        }
        RegisterBackgroundDbTask(task);
        return task;
    }

    private async Task SaveCloseLayoutAndColumnsAfterAsync(
        Task previous, AppDatabase db, LayoutState layout, IReadOnlyList<GridColumnState> columns)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // 前序失败已记录，布局/列保存仍继续尝试
        }

        await Task.Run(() =>
        {
            if (IsDbAccessBlocked || _dbRecoveryAborted) return;
            SaveLayout(db, layout);
            SaveGridColumns(db, columns);
        }).ConfigureAwait(false);
    }

    private async Task WriteSettingsBatchAfterAsync(
        Task previous, AppDatabase db, List<PendingSettingWrite> batch)
    {
        try
        {
            await previous.ConfigureAwait(false);
        }
        catch
        {
            // 前序失败已通过 _log 记录
        }

        // 同批同键仅写入最高版本值，避免冗余写与旧值覆盖新值
        var effectivePairs = CollapseBatchToLatestPairs(batch);

        Exception? writeError = null;
        // static-safety-ignore: R18.4-4 由 _settingsWriteTask 追踪并在 ShutdownAsync / RecoverCorruptDatabaseAfterQuickCheckAsync 等待
        await Task.Run(() =>
        {
            try
            {
                SettingsStore.SetMany(db, effectivePairs);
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
            // S3-P2-3：写库失败回并时按每键递增版本校验，仅在键尚不存在且版本未前进时回写旧失败值，
            // 防止旧批次 A 失败后覆盖新批次 B 已入队/已成功写入的新值。
            lock (_settingsWriteGate)
                MergeFailedBatchLocked(_pendingSettingsWrites, _settingsKeyVersions, batch);
            ExceptionDispatchInfo.Capture(writeError).Throw();
        }

        // 仅当本批写入涉及启动预读的 6 个键时回写 startup-prefs.ini（写后时间戳严格晚于 DB/-wal），
        // 让下一次启动直接命中缓存，不再被会话内任意其他 DB 写入误判失效。
        if (ContainsStartupPreferenceKey(effectivePairs))
        {
            var language = _uiLanguage;
            var theme = _themeConfig;
            var suppressLowIntegrity = _suppressLowIntegrityWarning;
            try
            {
                await Task.Run(() => UiLanguage.TryWriteStartupCache(db.DatabasePath, language, theme, suppressLowIntegrity))
                    .ConfigureAwait(false);
            }
            catch
            {
                // best-effort 启动缓存回写
            }
        }
    }

    private static bool ContainsStartupPreferenceKey(IReadOnlyList<KeyValuePair<string, string>> pairs)
    {
        foreach (var pair in pairs)
        {
            if (string.Equals(pair.Key, UiLanguage.SettingKey, StringComparison.Ordinal) ||
                string.Equals(pair.Key, IdeviceGui.Views.ThemeConfig.StyleKey, StringComparison.Ordinal) ||
                string.Equals(pair.Key, IdeviceGui.Views.ThemeConfig.ColorModeKey, StringComparison.Ordinal) ||
                string.Equals(pair.Key, IdeviceGui.Views.ThemeConfig.MicaKey, StringComparison.Ordinal) ||
                string.Equals(pair.Key, IdeviceGui.Views.ThemeConfig.ClickSpringKey, StringComparison.Ordinal) ||
                string.Equals(pair.Key, IdeviceGui.Views.ThemeConfig.FontSizeKey, StringComparison.Ordinal) ||
                string.Equals(pair.Key, SettingsDraft.SuppressLowIntegrityWarningKey, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static List<KeyValuePair<string, string>> CollapseBatchToLatestPairs(IReadOnlyList<PendingSettingWrite> batch)
    {
        var latest = new Dictionary<string, PendingSettingWrite>(StringComparer.Ordinal);
        foreach (var item in batch)
        {
            if (!latest.TryGetValue(item.Key, out var current) || item.Version >= current.Version)
                latest[item.Key] = item;
        }

        var pairs = new List<KeyValuePair<string, string>>(latest.Count);
        foreach (var item in latest.Values)
            pairs.Add(new KeyValuePair<string, string>(item.Key, item.Value));
        return pairs;
    }

    internal static void MergeFailedBatchLocked(
        List<PendingSettingWrite> pending,
        IReadOnlyDictionary<string, long> latestVersions,
        IReadOnlyList<PendingSettingWrite> failedBatch)
    {
        if (failedBatch.Count == 0) return;

        var existingKeys = new HashSet<string>(pending.Select(static x => x.Key), StringComparer.Ordinal);
        var batchLatest = new Dictionary<string, PendingSettingWrite>(StringComparer.Ordinal);
        foreach (var item in failedBatch)
        {
            if (!batchLatest.TryGetValue(item.Key, out var current) || item.Version >= current.Version)
                batchLatest[item.Key] = item;
        }

        var toRestore = new List<PendingSettingWrite>();
        foreach (var item in batchLatest.Values)
        {
            if (existingKeys.Contains(item.Key))
                continue;
            if (latestVersions.TryGetValue(item.Key, out var latestVer) && latestVer > item.Version)
                continue;
            toRestore.Add(item);
        }

        if (toRestore.Count > 0)
            pending.InsertRange(0, toRestore);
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
        HighPerformanceScrolling = _highPerformanceScrolling,
        ScrollPreviewThresholdRows = _scrollPreviewThresholdRows,
        ScrollPreviewIntervalMs = _scrollPreviewIntervalMs,
        SuppressLowIntegrityWarning = _suppressLowIntegrityWarning,
        IconBucketRound = 16,
        LogToFile = _logToFile,
        LogDetailMode = _logMode == LogMode.Detail,
        LogHidden = false,          // 由设置窗口用 MainWindow 当前值覆盖
        ShowHorizontalScrollBar = _showHorizontalScrollBar,
        LogOverlayWidth = 420,      // 同上
        UiLanguage = _uiLanguage,
        Theme = _themeConfig.Normalize(),
        PollSeconds = _devicePollSeconds,
        AutoResume = _autoResume,
        RelaxIphone6To4Inch = _relaxIphone6To4Inch,
        ReconnectStableSeconds = _reconnectStableSeconds,
        AutoRetryAttempts = _autoRetryAttempts,
        DeviceFields = DeviceInfo.Fields.ToList(),
        QueueColumns = _queueColumnSettings.ToList(),
        AllowOutsideProgramDirWrite = _allowOutsideProgramDirWrite,
        BackupFlushToDisk = _backupFlushToDisk,
        IpaExtractMode = _ipaExtractMode,
        SimpleCryptDisplay = _simpleCryptDisplay,
        SimpleArchDisplay = _simpleArchDisplay,
        MyAppleIdsText = string.Join(Environment.NewLine, _appleIdVault.GetMyAppleIds()),
        MyDsids = _appleIdVault.GetMyDsids().ToList(),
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
    /// <paramref name="deferFlush"/>（P2-05）：设置窗口"应用"用——本次批次不自动起后台落库，
    /// 由窗口在列可见性也写成功后再显式 <see cref="FlushSettingsAsync"/>，失败时可按批次键精确撤销。
    /// </summary>
    public void ApplySettings(SettingsDraft draft, bool persist, bool deferFlush = false)
    {
        ArgumentNullException.ThrowIfNull(draft);

        var completed = false;
        var needRebuild = false;
        if (persist) BeginSettingsBatch();
        try
        {
            // ① 行高（图标尺寸=行高，视图那边跟着变）
            // 注意：设置窗口是"先预览（persist=false）后应用（persist=true）"，预览已经改过内存值；
            // 因此 persist 时必须**无条件写键**，不能只在"和内存不同"时写（否则预览过的值永远落不了库）。
            var rowHeight = LibraryPrefs.ClampRowHeight(draft.RowHeight);
            if (Math.Abs(_libraryRowHeight - rowHeight) > 0.01)
            {
                _libraryRowHeight = rowHeight;
                OnPropertyChanged(nameof(LibraryRowHeight));
            }
            if (System.Windows.Application.Current is { } appForGridFont)
                IdeviceGui.Views.AppTheme.ApplyFontSizeResources(appForGridFont.Resources, draft.Theme.Normalize().FontSize, rowHeight);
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
                needRebuild = true;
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
                needRebuild = true;
            }
            if (persist) SaveSetting(LibraryPrefs.DeviceFamilyRetinaSettingKey,
                _deviceFamilyRetinaText ? "true" : "false");

            // ④ 合并 / 显示缺失 / 兼容过滤（2026-11-02 起持久化）
            // P2：预览模式不得触发 setter 写库，统一走不落库的私有赋值路径
            SetLibraryBundleDisplayMode(draft.BundleDisplayMode, persist: false);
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
                needRebuild = true;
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
            if (_highPerformanceScrolling != draft.HighPerformanceScrolling)
            {
                _highPerformanceScrolling = draft.HighPerformanceScrolling;
                OnPropertyChanged(nameof(HighPerformanceScrolling));
            }
            var normalizedThreshold = IdeviceShared.DeferredScrollPreviewController.NormalizeThreshold(draft.ScrollPreviewThresholdRows);
            if (_scrollPreviewThresholdRows != normalizedThreshold)
            {
                _scrollPreviewThresholdRows = normalizedThreshold;
                OnPropertyChanged(nameof(ScrollPreviewThresholdRows));
            }
            var normalizedInterval = IdeviceShared.DeferredScrollPreviewController.NormalizeIntervalMs(draft.ScrollPreviewIntervalMs);
            if (_scrollPreviewIntervalMs != normalizedInterval)
            {
                _scrollPreviewIntervalMs = normalizedInterval;
                OnPropertyChanged(nameof(ScrollPreviewIntervalMs));
            }
            _suppressLowIntegrityWarning = draft.SuppressLowIntegrityWarning;
            if (persist)
            {
                SaveSetting(IconCacheOptions.CacheMaxMbKey, cacheMax.ToString(System.Globalization.CultureInfo.InvariantCulture));
                SaveSetting(IconCacheOptions.MemoryCacheMaxMbKey, memCacheMax.ToString(System.Globalization.CultureInfo.InvariantCulture));
                SaveSetting(IconCacheOptions.MatchDisplayScaleKey, _iconMatchDisplayScale ? "true" : "false");
                SaveSetting(IconCacheOptions.DownscaleCacheKey, _iconDownscaleCache ? "true" : "false");
                SaveSetting(IconCacheOptions.LoadWhileDraggingKey, _iconLoadWhileDragging ? "true" : "false");
                SaveSetting(SettingsDraft.HighPerformanceScrollingKey, _highPerformanceScrolling ? "true" : "false");
                SaveSetting(SettingsDraft.ScrollPreviewThresholdKey, _scrollPreviewThresholdRows.ToString(System.Globalization.CultureInfo.InvariantCulture));
                SaveSetting(SettingsDraft.ScrollPreviewIntervalKey, _scrollPreviewIntervalMs.ToString(System.Globalization.CultureInfo.InvariantCulture));
                SaveSetting(SettingsDraft.SuppressLowIntegrityWarningKey, _suppressLowIntegrityWarning ? "true" : "false");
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

            if (_relaxIphone6To4Inch != draft.RelaxIphone6To4Inch)
            {
                _relaxIphone6To4Inch = draft.RelaxIphone6To4Inch;
                _libraryView.RelaxIphone6To4Inch = _relaxIphone6To4Inch;
                needRebuild = true;
            }
            if (persist) SaveSetting(SettingsDraft.RelaxIphone6To4InchKey, _relaxIphone6To4Inch ? "true" : "false");

            if (_showHorizontalScrollBar != draft.ShowHorizontalScrollBar)
                ShowHorizontalScrollBar = draft.ShowHorizontalScrollBar;
            if (persist) SaveSetting(SettingsDraft.ShowHorizontalScrollBarKey, _showHorizontalScrollBar ? "true" : "false");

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
            if (System.Windows.Application.Current is { } app)
            {
                IdeviceGui.Views.AppTheme.ApplyLive(app, normalizedTheme);
                IdeviceGui.Views.AppTheme.ApplyFontSizeResources(app.Resources, normalizedTheme.FontSize, _libraryRowHeight);
            }
            if (persist)
            {
                SaveSetting(IdeviceGui.Views.ThemeConfig.StyleKey, normalizedTheme.Style);
                SaveSetting(IdeviceGui.Views.ThemeConfig.ColorModeKey, normalizedTheme.ColorMode);
                SaveSetting(IdeviceGui.Views.ThemeConfig.MicaKey, normalizedTheme.MicaEnabled ? "true" : "false");
                SaveSetting(IdeviceGui.Views.ThemeConfig.ClickSpringKey, normalizedTheme.ClickSpringEnabled ? "true" : "false");
                SaveSetting(IdeviceGui.Views.ThemeConfig.FontSizeKey, IdeviceGui.Views.ThemeConfig.FormatFontSize(normalizedTheme.FontSize));
            }

            // ⑪ 安全（docs/12 §3.4.2）：允许程序在程序目录外写入（默认 false）
            _allowOutsideProgramDirWrite = draft.AllowOutsideProgramDirWrite;
            if (persist) SaveSetting(SettingsDraft.AllowOutsideProgramDirWriteKey, _allowOutsideProgramDirWrite ? "true" : "false");
            _backupFlushToDisk = draft.BackupFlushToDisk;
            if (persist) SaveSetting(SettingsDraft.BackupFlushToDiskKey, _backupFlushToDisk ? "true" : "false");
            _ipaExtractMode = SshTarIpaExtractor.NormalizeMode(draft.IpaExtractMode);
            if (persist) SaveSetting(SettingsDraft.IpaExtractModeKey, _ipaExtractMode);

            var securityDisplayChanged = _simpleCryptDisplay != draft.SimpleCryptDisplay;
            _simpleCryptDisplay = draft.SimpleCryptDisplay;
            LibraryRow.SimpleCryptDisplay = _simpleCryptDisplay;
            if (persist) SaveSetting(SettingsDraft.SimpleCryptDisplayKey, _simpleCryptDisplay ? "true" : "false");

            var simpleArchChanged = _simpleArchDisplay != draft.SimpleArchDisplay;
            _simpleArchDisplay = draft.SimpleArchDisplay;
            LibraryRow.SimpleArchDisplay = _simpleArchDisplay;
            if (persist) SaveSetting(SettingsDraft.SimpleArchDisplayKey, _simpleArchDisplay ? "true" : "false");

            var appleIdsChanged = false;
            var dsidsChanged = false;
            if (persist)
            {
                var beforeIds = _appleIdVault.GetMyAppleIds();
                var parsedIds = (draft.MyAppleIdsText ?? "")
                    .Split(['\r', '\n', ',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                var beforeDsids = _appleIdVault.GetMyDsids();
                var parsedDsids = (draft.MyDsids ?? [])
                    .Where(static d => d != 0)
                    .Distinct()
                    .ToList();

                var idsWillChange = beforeIds.Count != parsedIds.Count || !beforeIds.SequenceEqual(parsedIds, StringComparer.Ordinal);
                var dsidsWillChange = beforeDsids.Count != parsedDsids.Count || !beforeDsids.SequenceEqual(parsedDsids);

                if (_appleIdVault.DecryptFailed)
                {
                    if (idsWillChange || dsidsWillChange)
                        ReportStatus(Strings.Main_Status_VaultDecryptFailedReadOnly);
                }
                else
                {
                    if (idsWillChange)
                    {
                        _appleIdVault.SetMyAppleIds(parsedIds);
                        var afterIds = _appleIdVault.GetMyAppleIds();
                        appleIdsChanged = beforeIds.Count != afterIds.Count || !beforeIds.SequenceEqual(afterIds, StringComparer.Ordinal);
                    }

                    if (dsidsWillChange)
                    {
                        _appleIdVault.SetMyDsids(parsedDsids);
                        var afterDsids = _appleIdVault.GetMyDsids();
                        dsidsChanged = beforeDsids.Count != afterDsids.Count || !beforeDsids.SequenceEqual(afterDsids);
                    }

                    if (appleIdsChanged || dsidsChanged)
                        _ = SafeFireAndForget.Run(() => Task.Run(() => _appleIdVault.SaveIfDirty()), "保存 Apple ID 加密库");
                }
            }

            if (securityDisplayChanged || appleIdsChanged || dsidsChanged)
            {
                RefreshSecurityDisplayVisibleRows();
                var hasMyIds = _appleIdVault.HasMyAppleIds;
                for (var i = 0; i < _deviceApps.Count; i++)
                    _deviceApps[i].RefreshSecurityDisplay(_simpleCryptDisplay, hasMyIds, id => _appleIdVault.IsMyAppleId(id));
                if (appleIdsChanged || dsidsChanged)
                    needRebuild |= _advancedFilter.HasActivePurchaserFilter()
                                   || (!string.IsNullOrWhiteSpace(_libraryView.SearchText) && (_searchScope.IsEmpty || _searchScope.IsPurchaserAccount));
            }
            if (simpleArchChanged)
            {
                foreach (var row in _libraryView.AllFiles)
                    row.RefreshArchDisplay();
                for (var i = 0; i < _libraryRows.Count; i++)
                    _libraryRows[i].RefreshArchDisplay();
            }
            completed = true;
        }
        finally
        {
            if (persist) EndSettingsBatch(flush: completed && !deferFlush);
        }

        if (needRebuild)
            TriggerInteractiveRebuild("settings");
    }

    /// <summary>A11：异步统计磁盘图标库总占用与可回收无引用条目（不阻塞 UI 线程）。</summary>
    internal Task<IconCachePaths.DiskCacheStats> MeasureIconDiskStatsAsync()
    {
        if (IsDbAccessBlocked || _db is not { } db)
            return Task.FromResult(new IconCachePaths.DiskCacheStats(0, 0, 0, 0));
        var dataDir = AppPaths.DataDirectory;
        return TrackBackgroundDbTask(() => Task.Run(() =>
        {
            var refs = PackageStore.LoadLiveIconKeys(db);
            return IconCachePaths.GetDiskStats(dataDir, refs);
        }));
    }

    /// <summary>A11：手动淘汰全部未引用磁盘图标并写日志，在用 IconKey 保持有效。</summary>
    internal async Task<IconCachePaths.ManualEvictResult> EvictUnreferencedIconsAsync()
    {
        if (IsDbAccessBlocked || _db is not { } db)
        {
            ReportError(Strings.Main_Status_DeleteMissingDbNotReady, logMessage: "跳过淘汰未引用图标：数据库不可用");
            return new IconCachePaths.ManualEvictResult(0, 0, 0, 0);
        }
        var dataDir = AppPaths.DataDirectory;
        var result = await TrackBackgroundDbTask(() => Task.Run(() =>
        {
            var refs = PackageStore.LoadLiveIconKeys(db);
            return IconCachePaths.ManualEvictUnreferenced(dataDir, refs);
        })).ConfigureAwait(true);

        AppendLog(
            $"手动淘汰未引用图标：删除 {result.RemovedCount} 条，释放 {result.FreedBytes / 1024.0 / 1024.0:F1} MB，" +
            $"保留 {result.RemainingCount} 条（{result.RemainingBytes / 1024.0 / 1024.0:F1} MB）",
            LogKind.End);
        return result;
    }

    private void ApplyLogToFile(bool enabled, bool persist)
    {
        if (_shuttingDown) return;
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

    /// <summary>
    /// 筛选菜单与高级筛选弹窗用的扫描根选项（<c>Value</c>=稳定 <c>ScanRootId</c> 十进制字符串）。
    /// 默认仅列出未在「设置 → 扫描」中隐藏的根；若某隐藏根仍处于已选条件中则保留以便取消勾选。
    /// </summary>
    internal (string Value, string Label)[] GetScanRootFilterOptions(IReadOnlyCollection<string>? alwaysIncludeIds = null)
    {
        var hiddenIds = _libraryView.HiddenRootIds;
        var list = new List<(string Value, string Label)>(_scanRoots.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var root in _scanRoots)
        {
            var idText = root.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var isHidden = hiddenIds is not null && hiddenIds.Contains(root.Id);
            var isSelected = alwaysIncludeIds is not null && alwaysIncludeIds.Contains(idText);
            if (isHidden && !isSelected)
                continue;

            var label = FormatScanRootOptionLabel(LabelFor(root), root.Path, isHidden);
            list.Add((idText, label));
            seen.Add(idText);
        }

        if (alwaysIncludeIds is not null)
        {
            foreach (var raw in alwaysIncludeIds)
            {
                if (string.IsNullOrWhiteSpace(raw) || seen.Contains(raw)) continue;
                list.Add((raw, $"#{raw}"));
                seen.Add(raw);
            }
        }

        return [.. list];
    }

    private static string FormatScanRootOptionLabel(string rootLabel, string path, bool isHidden)
    {
        var display = string.IsNullOrWhiteSpace(path) ? rootLabel : $"{rootLabel} — {path}";
        return isHidden ? $"{display} ({Strings.Filter_ScanRoot_HiddenSuffix})" : display;
    }

    /// <summary>在 UI 线程采集不可变统计快照，供「设置 → 统计」后台线程调用 <see cref="LibraryStatsCalculator.Compute"/>。</summary>
    internal (LibraryStatsItem[] Items, (long RootId, string Label, string Path)[] Roots) CaptureLibraryStatsSnapshot()
    {
        var items = new List<LibraryStatsItem>(_libraryView.AllFilesCount);
        var hasUnassigned = false;
        foreach (var row in _libraryView.AllFiles)
        {
            if (row.ScanRootId == 0) hasUnassigned = true;
            items.Add(new LibraryStatsItem(
                ScanRootId: row.ScanRootId,
                ExistsFlag: row.ExistsFlag,
                BundleId: row.BundleId ?? "",
                OriginKey: row.OriginFilterKey,
                CryptStatusKey: row.CryptStatusFilterKey,
                ArchKey: row.ArchFilterKey,
                DeviceFamilyKey: row.DeviceFamilyText ?? "",
                StateKey: row.StateFilterKey,
                FileSize: row.FileSize,
                AppSize: row.AppSize));
        }

        var roots = new List<(long RootId, string Label, string Path)>(_scanRoots.Count + (hasUnassigned ? 1 : 0));
        foreach (var root in _scanRoots)
            roots.Add((root.Id, LabelFor(root), root.Path));
        if (hasUnassigned)
            roots.Add((0L, Strings.Settings_Stats_UnassignedRoot, ""));
        return ([.. items], [.. roots]);
    }

    /// <summary>获取扫描根变更互斥并安全停稳在跑扫描：真实扫描主动触发「保存更改并中止」，纯测试占位任务只等待完成。</summary>
    private async Task<bool> AcquireScanRootMutationSlotAsync()
    {
        while (!TryAcquireScanSlot())
        {
            if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested)
                return false;
            if (_isScanningLibrary) RequestStopAndSaveScan();
            await Task.Delay(50).ConfigureAwait(true);
        }

        if (_isScanningLibrary) RequestStopAndSaveScan();
        if (await WaitForActiveScanToFinishAsync().ConfigureAwait(true) &&
            !IsDbAccessBlocked && !_lifetimeCts.IsCancellationRequested)
        {
            RunOnUi(System.Windows.Input.CommandManager.InvalidateRequerySuggested);
            return true;
        }

        ReleaseScanSlot();
        return false;
    }

    /// <summary>添加扫描根（设置窗口 / 工具栏共用）：停稳旧扫描 → 写库并立即返回刷新列表 → 后台增量扫描。</summary>
    public async Task<(bool Ok, string? Error)> AddScanRootAsync(string path)
    {
        if (_db is null || _scanner is null || IsDbAccessBlocked) return (false, Strings.Settings_Scan_DbNotReady);
        if (!await AcquireScanRootMutationSlotAsync().ConfigureAwait(true))
            return (false, Strings.Settings_Scan_DbNotReady);

        var triggerBackgroundScan = false;
        try
        {
            var (row, error) = await TrackBackgroundDbTask(() => Task.Run(() =>
            {
                var res = ScanRootStore.Add(_db, path);
                if (res.Row is not null) SettingsStore.SetString(_db, RootsInitializedSettingKey, "true");
                return res;
            }));
            if (row is null) return (false, error ?? Strings.Settings_Scan_UnknownError);

            _scanRoots.Clear();
            var rows = await TrackBackgroundDbTask(() => Task.Run(() => ScanRootStore.List(_db)));
            _scanRoots.AddRange(rows.Where(r => r.Enabled));
            _rootNumbers = await TrackBackgroundDbTask(() => Task.Run(() => ScanRootNumbers.Ensure(_db, _scanRoots)));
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
            ReleaseScanSlot();
            if (triggerBackgroundScan)
                _ = SafeFireAndForget.Run(ScanAfterRootChangeAsync, "添加扫描根后扫描");
        }
    }

    /// <summary>删除扫描根（设置窗口用）：停稳旧扫描 → 删根 + 删包行并立即刷新列表 → 后台增量刷新。</summary>
    public async Task<(bool Ok, string? Error)> DeleteScanRootAsync(ScanRootRow root)
    {
        if (_db is null || _scanner is null || IsDbAccessBlocked) return (false, Strings.Settings_Scan_DbNotReady);
        if (!await AcquireScanRootMutationSlotAsync().ConfigureAwait(true))
            return (false, Strings.Settings_Scan_DbNotReady);

        var triggerBackgroundRescan = false;
        try
        {
            var removed = await TrackBackgroundDbTask(() => Task.Run(() =>
            {
                var count = ScanRootStore.Delete(_db, root.Id);
                ScanRootNumbers.Remove(_db, root.Path);
                ScanRootIncrementalPrefs.Remove(_db, root.Path);
                SettingsStore.SetString(_db, RootsInitializedSettingKey, "true");
                return count;
            }));
            var normalizedRoot = ScanRootNumbers.Normalize(root.Path);
            _startupSkippedRoots.Remove(normalizedRoot);
            _changesSkippedRoots.Remove(normalizedRoot);
            _hiddenLibraryRoots.Remove(normalizedRoot);

            // 重读根列表：**删到 0 个根也不补默认目录**（删完就是没有根）
            _scanRoots.Clear();
            var rows = await TrackBackgroundDbTask(() => Task.Run(() => ScanRootStore.List(_db)));
            _scanRoots.AddRange(rows.Where(r => r.Enabled));
            _rootNumbers = await TrackBackgroundDbTask(() => Task.Run(() => ScanRootNumbers.Ensure(_db, _scanRoots)));
            RebuildRootDisplay();

            if (_scanRoots.Count > 0)
            {
                // P2-07：DB 中该根及包行已删除；立即从界面同步移除该 ScanRootId 对应的行，不等后台扫描
                var deletedIds = _libraryView.AllFiles
                    .Where(r => !r.IsGroup && r.ScanRootId == root.Id)
                    .Select(r => r.Id)
                    .ToList();
                if (deletedIds.Count > 0)
                    await SyncLibraryDeltaAsync(Array.Empty<PackageRow>(), deletedIds).ConfigureAwait(true);
                else
                    ApplySettingsPreviewRefresh();

                AppendLog($"已删除扫描目录 {root.Path}（同时移除该根下 {removed} 个包行），后台增量刷新中…", LogKind.End);
                triggerBackgroundRescan = true;
            }
            else
            {
                var remainingPackages = await TrackBackgroundDbTask(() => Task.Run(() => PackageStore.LoadAllForLibrary(_db)));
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
            ReleaseScanSlot();
            if (triggerBackgroundRescan)
                _ = SafeFireAndForget.Run(ScanAfterRootChangeAsync, "删除扫描根后刷新");
        }
    }

    private async Task<bool> WaitForActiveScanToFinishAsync()
    {
        var deadline = Environment.TickCount64 + 30_000;
        while (!IsDbAccessBlocked && !_lifetimeCts.IsCancellationRequested && Environment.TickCount64 < deadline)
        {
            Task? running;
            lock (_scanGate) running = _activeScanTask;
            if (running is null || running.IsCompleted) return true;
            try { await running.ConfigureAwait(true); } catch { /* 旧扫描失败不影响后续动作 */ }
        }
        lock (_scanGate)
            return _activeScanTask is not { IsCompleted: false };
    }

    /// <summary>
    /// 扫描根增删后的扫描入口（审查 N3，2026-11-03）：先等正在跑的扫描收尾（避免"刚删根、旧扫描还在写该根"→ FK 违约），
    /// 再走与手动刷新同一套互斥 + <see cref="RunScanTrackedAsync"/>（登记关窗链）。
    /// </summary>
    private async Task ScanAfterRootChangeAsync()
    {
        await WaitForActiveScanToFinishAsync().ConfigureAwait(true);

        if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested) return;

        // 与手动刷新互斥（连点只跑一轮）
        while (!TryAcquireScanSlot())
        {
            if (IsDbAccessBlocked || _lifetimeCts.IsCancellationRequested) return;
            await Task.Delay(50).ConfigureAwait(true);
        }
        RunOnUi(System.Windows.Input.CommandManager.InvalidateRequerySuggested);

        try
        {
            await RunScanTrackedAsync(ownsScanSlot: true).ConfigureAwait(true);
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
            ReleaseScanSlot();
        }
    }

    /// <summary>扫描根变化后把"路径列显示"与列表刷新一次（根增删是动作、不进设置草稿）。</summary>
    private void ApplySettingsPreviewRefresh()
    {
        TriggerInteractiveRebuild("roots");
    }

    /// <summary>当前扫描根 + 编号映射产出的显示缓存是否与 _rootDisplay 完全一致（P3-MV-P3-04）。</summary>
    private bool RootDisplayMatchesScanRoots()
    {
        if (_rootDisplay.Count != _scanRoots.Count) return false;
        foreach (var root in _scanRoots)
        {
            var label = LabelFor(root);
            if (!_rootDisplay.TryGetValue(root.Id, out var info)) return false;
            if (!string.Equals(info.Path, root.Path, StringComparison.Ordinal) ||
                !string.Equals(info.Label, label, StringComparison.Ordinal))
                return false;
        }
        return true;
    }

    /// <summary>重算根显示缓存（Id → 路径 + RootN）并下发到行。</summary>
    private void RebuildRootDisplay()
    {
        // P3-MV-P3-04：扫描根集合、路径、编号均未变时跳过重建与 SyncHidden（HiddenRootIds 版本不变），
        // 仅在有 dirty 时补一次行下发（ApplyRootDisplayToRows 自带 dirty 守卫，不遍历 100k 行）。
        if (RootDisplayMatchesScanRoots())
        {
            ApplyRootDisplayToRows();
            return;
        }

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
            ApplyRootDisplayToRow(row);
    }

    /// <summary>按当前根映射给单行下发路径列显示（批次上屏新增/变更行按需调用，避免整表扫描）。</summary>
    private void ApplyRootDisplayToRow(LibraryRow row)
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

    private string LabelFor(ScanRootRow root)
    {
        var key = ScanRootNumbers.Normalize(root.Path);
        return _rootNumbers.TryGetValue(key, out var number) ? ScanRootNumbers.Label(number) : "Root?";
    }

}

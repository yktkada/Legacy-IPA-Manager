using System.Collections.ObjectModel;
using System.IO;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;

namespace IdeviceGui.ViewModels.Backups;

/// <summary>
/// 独立「备份」Tab 视图模型（docs/19 §2.2）：隔离备份列表、筛选、探测状态、进度节流（100 ms）与 AFC2 操作，
/// 避免撑大 <see cref="MainViewModel"/>。
/// </summary>
internal sealed class AppBackupViewModel : ObservableObject
{
    private readonly AppBackupService _service;
    private readonly Action<string, bool> _notifyStatus;
    private readonly Action<string> _logDetail;
    private readonly Func<DeviceInfo?> _getSelectedDevice;
    private readonly Func<DeviceInfo, string, string, Action, JobViewModel?>? _registerExternalJob;
    private readonly Func<IReadOnlySet<InstalledCheckmarkMatchKey>> _getLibraryCheckmarkKeys;
    private readonly List<AppBackupEntry> _allEntries = [];

    private CancellationTokenSource? _activeCts;
    // P2-06：操作代际守卫——每次备份/恢复/提取开始都递增；旧代际的完成/异常/进度回调不得覆盖新操作状态或触发刷新
    private long _operationGeneration;
    private readonly object _activeOpsLock = new();
    private readonly HashSet<Task> _activeOpTasks = new();
    private int _activeOpCount;
    private volatile bool _shuttingDown;
    private bool _isActive;
    private bool _isBusy;
    private bool _cacheDirty = true;
    private string? _cachedBackupsRoot;
    private bool _isRefreshing;
    private string _searchText = "";
    private TextSearchMatchMode _searchMatchMode = TextSearchMatchMode.Contains;
    private BackupAdvancedFilterState _advancedFilter = new();
    private AppBackupEntry? _selectedBackup;
    private string _statusText = "";
    private string _progressText = "";
    private int _skippedCount;

    public ObservableCollection<AppBackupEntry> FilteredBackups { get; } = new();
    public BackupSearchScope SearchScope { get; } = new();

    public AppBackupViewModel(
        AppBackupService service,
        Action<string, bool> notifyStatus,
        Action<string> logDetail,
        Func<DeviceInfo?> getSelectedDevice,
        Func<DeviceInfo, string, string, Action, JobViewModel?>? registerExternalJob = null,
        Func<IReadOnlySet<InstalledCheckmarkMatchKey>>? getLibraryCheckmarkKeys = null)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _notifyStatus = notifyStatus ?? throw new ArgumentNullException(nameof(notifyStatus));
        _logDetail = logDetail ?? throw new ArgumentNullException(nameof(logDetail));
        _getSelectedDevice = getSelectedDevice ?? throw new ArgumentNullException(nameof(getSelectedDevice));
        _registerExternalJob = registerExternalJob;
        _getLibraryCheckmarkKeys = getLibraryCheckmarkKeys ?? (static () => EmptyCheckmarkKeys);
        SearchScope.PropertyChanged += (_, _) => ApplyFilter();
    }

    private static readonly IReadOnlySet<InstalledCheckmarkMatchKey> EmptyCheckmarkKeys = new HashSet<InstalledCheckmarkMatchKey>();

    internal static AppBackupViewModel CreateForMain(
        ICliRunner cli,
        IAfcHelper afc,
        Func<string, bool> isDeviceQueueRunning,
        Func<string, CancellationToken, Task<ImportFileResult>> importIpaAsync,
        Action<string, bool> notifyStatus,
        Action<string> logDetail,
        Func<DeviceInfo?> getSelectedDevice,
        DeviceOperationGate? deviceOperationGate = null,
        Func<bool>? backupFlushToDiskProvider = null,
        Func<bool>? preferSshTarExtractProvider = null,
        Func<DeviceIdentitySnapshot, InstalledAppLocation, string, IProgress<string>?, IProgress<AfcProgressSnapshot>?, CancellationToken, Task<AfcExtractIpaOutcome>>? customExtractIpaAsync = null,
        Func<DeviceInfo, string, string, Action, JobViewModel?>? registerExternalJob = null,
        Func<IReadOnlySet<InstalledCheckmarkMatchKey>>? getLibraryCheckmarkKeys = null)
        => new(
            new AppBackupService(
                cli,
                afc,
                importIpaAsync,
                isDeviceQueueRunning,
                deviceOperationGate: deviceOperationGate,
                backupFlushToDiskProvider: backupFlushToDiskProvider,
                preferSshTarExtractProvider: preferSshTarExtractProvider,
                customExtractIpaAsync: customExtractIpaAsync),
            notifyStatus,
            logDetail,
            getSelectedDevice,
            registerExternalJob,
            getLibraryCheckmarkKeys);

    public AppBackupService Service => _service;

    /// <summary>测试注入：替换备份成功后的列表刷新动作，用于验证刷新失败不误报为备份失败（P3-06）。</summary>
    internal Func<Task>? BackupListRefreshForTest { get; set; }

    public bool IsActive
    {
        get => _isActive;
        set
        {
            if (!SetProperty(ref _isActive, value)) return;
            if (value && (_cacheDirty || !string.Equals(_cachedBackupsRoot, _service.BackupsRoot, StringComparison.OrdinalIgnoreCase)))
                _ = SafeFireAndForget.Run(RefreshAsync, "刷新备份列表");
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (!SetProperty(ref _isBusy, value)) return;
            OnPropertyChanged(nameof(CanRestore));
            OnPropertyChanged(nameof(CanDelete));
            OnPropertyChanged(nameof(CanFullBackup));
        }
    }

    public TextSearchMatchMode SearchMatchMode
    {
        get => _searchMatchMode;
        set
        {
            if (!SetProperty(ref _searchMatchMode, value)) return;
            ApplyFilter();
        }
    }

    public bool AdvancedFilterEnabled
    {
        get => _advancedFilter.Enabled;
        set
        {
            if (_advancedFilter.Enabled == value) return;
            _advancedFilter.Enabled = value;
            OnPropertyChanged();
            ApplyFilter();
        }
    }

    public bool HasDefinedAdvancedFilter => _advancedFilter.HasDefinedConditions;
    public bool HasActiveAdvancedFilter => _advancedFilter.HasAnyActiveCondition();

    public BackupAdvancedFilterState CaptureAdvancedFilter() => _advancedFilter.Clone();

    public void ApplyAdvancedFilter(BackupAdvancedFilterState state)
    {
        _advancedFilter = state.Clone();
        if (_advancedFilter.HasDefinedConditions && !_advancedFilter.Enabled)
            _advancedFilter.Enabled = true;
        OnPropertyChanged(nameof(AdvancedFilterEnabled));
        OnPropertyChanged(nameof(HasDefinedAdvancedFilter));
        OnPropertyChanged(nameof(HasActiveAdvancedFilter));
        ApplyFilter();
    }

    public void NotifySelectedDeviceChanged() => OnPropertyChanged(nameof(CanFullBackup));

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (!SetProperty(ref _searchText, value ?? "")) return;
            ApplyFilter();
        }
    }

    public AppBackupEntry? SelectedBackup
    {
        get => _selectedBackup;
        set
        {
            if (!SetProperty(ref _selectedBackup, value)) return;
            OnPropertyChanged(nameof(HasSelectedBackup));
            OnPropertyChanged(nameof(CanRestore));
            OnPropertyChanged(nameof(CanDelete));
        }
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    public int SkippedCount
    {
        get => _skippedCount;
        private set => SetProperty(ref _skippedCount, value);
    }

    public bool HasSelectedBackup => _selectedBackup is not null;
    public bool CanRestore => !_isBusy && _selectedBackup is not null;
    public bool CanDelete => !_isBusy && _selectedBackup is not null;
    public bool CanFullBackup => !_isBusy && _getSelectedDevice() is not null;
    public bool IsEmptyHintVisible => !_isRefreshing && FilteredBackups.Count == 0;

    public string EmptyHintText => _allEntries.Count == 0
        ? Strings.Backups_Empty_None
        : Strings.Backups_Empty_NoMatch;

    public string CountText => Strings.Format(nameof(Strings.Backups_Count_Format), FilteredBackups.Count);

    public async Task RefreshAsync()
    {
        if (BackupListRefreshForTest is { } testRefresh)
        {
            await testRefresh().ConfigureAwait(true);
            return;
        }

        _isRefreshing = true;
        OnPropertyChanged(nameof(IsEmptyHintVisible));
        try
        {
            var result = await Task.Run(_service.ScanBackups).ConfigureAwait(true);
            _cachedBackupsRoot = _service.BackupsRoot;
            _cacheDirty = false;
            ReplaceEntries(result.Entries, result.SkippedCount);
        }
        finally
        {
            _isRefreshing = false;
            OnPropertyChanged(nameof(IsEmptyHintVisible));
        }
    }

    private static string WithDevice(DeviceInfo? device, string message)
    {
        if (device is null || string.IsNullOrWhiteSpace(device.ShortName)) return message;
        var prefix = "[" + device.ShortName + "] ";
        return message.StartsWith(prefix, StringComparison.Ordinal) ? message : prefix + message;
    }

    internal void ReplaceEntries(IReadOnlyList<AppBackupEntry> entries, int skippedCount = 0)
    {
        var prevPath = _selectedBackup?.BackupDirectory;
        _allEntries.Clear();
        _allEntries.AddRange(entries);
        SkippedCount = skippedCount;
        ApplyFilter(prevPath);
    }

    private void ApplyFilter(string? restoreSelectionPath = null)
    {
        var query = _searchText.Trim();
        var useAdv = _advancedFilter.IsActive;
        var filtered = query.Length == 0 && !useAdv
            ? _allEntries
            : _allEntries.Where(e =>
                (query.Length == 0 || SearchScope.Matches(e, query, _searchMatchMode)) &&
                (!useAdv || _advancedFilter.Matches(e))).ToList();

        FilteredBackups.Clear();
        AppBackupEntry? restored = null;
        foreach (var entry in filtered)
        {
            FilteredBackups.Add(entry);
            if (restoreSelectionPath is not null &&
                string.Equals(entry.BackupDirectory, restoreSelectionPath, StringComparison.OrdinalIgnoreCase))
            {
                restored = entry;
            }
        }

        SelectedBackup = restored ?? (FilteredBackups.Count == 1 ? FilteredBackups[0] : null);
        OnPropertyChanged(nameof(CountText));
        OnPropertyChanged(nameof(IsEmptyHintVisible));
        OnPropertyChanged(nameof(EmptyHintText));
    }

    public bool IsShuttingDown => _shuttingDown;

    public bool HasActiveOperations => Volatile.Read(ref _activeOpCount) > 0;

    public int ActiveOperationCount => Volatile.Read(ref _activeOpCount);

    public async Task<bool> WaitForActiveOperationsAsync(TimeSpan timeout)
    {
        var deadline = System.Diagnostics.Stopwatch.GetTimestamp() + (long)(timeout.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        while (true)
        {
            Task[] snapshot;
            lock (_activeOpsLock)
                snapshot = _activeOpTasks.Count == 0 ? Array.Empty<Task>() : _activeOpTasks.ToArray();
            if (snapshot.Length == 0 && Volatile.Read(ref _activeOpCount) == 0)
                return true;

            var remainingTicks = deadline - System.Diagnostics.Stopwatch.GetTimestamp();
            if (remainingTicks <= 0)
                return false;
            var remaining = TimeSpan.FromSeconds((double)remainingTicks / System.Diagnostics.Stopwatch.Frequency);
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
                // 单个操作异常不阻断等待其余在飞备份/恢复操作收尾
            }
        }
    }

    private Task<T> TrackOperationAsync<T>(Func<Task<T>> action)
    {
        var placeholder = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Increment(ref _activeOpCount);
        lock (_activeOpsLock)
            _activeOpTasks.Add(placeholder.Task);

        Task<T> task;
        try
        {
            task = action();
        }
        catch
        {
            CompleteOperationPlaceholder(placeholder);
            throw;
        }

        if (task.IsCompleted)
        {
            CompleteOperationPlaceholder(placeholder);
            return task;
        }

        _ = task.ContinueWith(
            (t, state) =>
            {
                _ = t.Exception;
                CompleteOperationPlaceholder((TaskCompletionSource)state!);
            },
            placeholder,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        return task;
    }

    private void CompleteOperationPlaceholder(TaskCompletionSource placeholder)
    {
        bool removed;
        lock (_activeOpsLock)
            removed = _activeOpTasks.Remove(placeholder.Task);
        if (removed)
            Interlocked.Decrement(ref _activeOpCount);
        placeholder.TrySetResult();
    }

    internal static bool MatchesIdentitySnapshot(DeviceInfo? current, DeviceIdentitySnapshot expected)
    {
        if (current is null)
            return false;
        if (string.IsNullOrWhiteSpace(expected.Udid) ||
            string.IsNullOrWhiteSpace(expected.ProductType) ||
            string.IsNullOrWhiteSpace(expected.ProductVersion) ||
            string.IsNullOrWhiteSpace(current.Udid) ||
            string.IsNullOrWhiteSpace(current.Product) ||
            string.IsNullOrWhiteSpace(current.Version))
        {
            return false;
        }

        return string.Equals(current.Udid, expected.Udid, StringComparison.Ordinal) &&
               string.Equals(current.Product, expected.ProductType, StringComparison.Ordinal) &&
               string.Equals(current.Version, expected.ProductVersion, StringComparison.Ordinal);
    }

    public sealed record FullBackupPreflightPlan(
        bool Ok,
        string? Error,
        DeviceIdentitySnapshot ExpectedDevice,
        IReadOnlyList<InstalledAppLocation> Apps,
        IReadOnlySet<string> MatchedIpaBundleIds,
        long? LocalFreeBytes,
        bool Afc2Available)
    {
        public int MatchedCount => MatchedIpaBundleIds.Count;
        public int NeedExtractCount => Math.Max(0, Apps.Count - MatchedIpaBundleIds.Count);
    }

    public Task<FullBackupPreflightPlan> PrepareFullBackupAsync(DeviceInfo device)
        => TrackOperationAsync(() => PrepareFullBackupCoreAsync(device));

    private async Task<FullBackupPreflightPlan> PrepareFullBackupCoreAsync(DeviceInfo device)
    {
        var snapshot = DeviceIdentitySnapshot.FromDevice(device);
        if (_shuttingDown)
            return new FullBackupPreflightPlan(false, Strings.Backups_Error_Cancelled, snapshot, [], new HashSet<string>(), null, false);

        var op = BeginOperation(WithDevice(device, Strings.Backups_Status_FullBackupProbing));
        var logProgress = new Progress<string>(m => _logDetail(WithDevice(device, m)));
        try
        {
            var libraryKeys = _getLibraryCheckmarkKeys();
            var listResult = await _service.ListUserAppsAsync(snapshot, logProgress, op.Cts.Token).ConfigureAwait(true);
            if (!listResult.Ok)
                return new FullBackupPreflightPlan(false, listResult.Error ?? Strings.Common_Unknown, snapshot, [], new HashSet<string>(), null, false);

            var apps = listResult.Apps;
            if (apps.Count == 0)
            {
                if (!IsCurrentOperation(op) || _shuttingDown)
                    return new FullBackupPreflightPlan(false, Strings.Backups_Error_Cancelled, snapshot, [], new HashSet<string>(), null, false);
                var emptyFreeBytes = await Task.Run(GetLocalFreeBytes, op.Cts.Token).ConfigureAwait(true);
                return new FullBackupPreflightPlan(true, null, snapshot, [], new HashSet<string>(), emptyFreeBytes, false);
            }

            // 复用资料库「✓」打勾的 3 字段匹配（名称区分大小写 + BundleId + 版本），无需预检阶段调用 inspect-apps 读架构。
            var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in apps)
            {
                var key = InstalledCheckmarkMatchKey.TryCreate(app.DisplayName, app.BundleId, app.EffectiveVersion);
                if (key is { } k && libraryKeys.Contains(k))
                    matched.Add(app.BundleId);
            }

            // AFC2 可用性留待实际需要提取 IPA 时按需探测；缺少 AFC2 时 ExtractIpaAsync 返回 MissingAfc2 并自动短路后续未命中项。
            var localFreeBytes = await Task.Run(GetLocalFreeBytes, op.Cts.Token).ConfigureAwait(true);
            if (!IsCurrentOperation(op) || _shuttingDown)
                return new FullBackupPreflightPlan(false, Strings.Backups_Error_Cancelled, snapshot, [], new HashSet<string>(), null, false);
            return new FullBackupPreflightPlan(true, null, snapshot, apps, matched, localFreeBytes, Afc2Available: true);
        }
        catch (OperationCanceledException)
        {
            return new FullBackupPreflightPlan(false, Strings.Backups_Error_Cancelled, snapshot, [], new HashSet<string>(), null, false);
        }
        catch (Exception ex)
        {
            var err = WithDevice(device, Strings.Format(nameof(Strings.Backups_Error_BackupFailedFormat), ex.Message));
            return new FullBackupPreflightPlan(false, err, snapshot, [], new HashSet<string>(), null, false);
        }
        finally
        {
            EndOperation(op);
        }
    }

    public Task<bool> BackupAllAppsAsync(DeviceInfo device, FullBackupPreflightPlan plan, bool includeCaches)
        => TrackOperationAsync(() => BackupAllAppsCoreAsync(device, plan, includeCaches));

    private async Task<bool> BackupAllAppsCoreAsync(DeviceInfo device, FullBackupPreflightPlan plan, bool includeCaches)
    {
        if (_shuttingDown || plan.Apps.Count == 0)
            return false;

        var total = plan.Apps.Count;
        var op = BeginOperation(WithDevice(device, Strings.Format(nameof(Strings.Backups_Status_FullBackupProgressFormat), 0, total, "")));
        var queueJob = _registerExternalJob?.Invoke(
            device,
            Strings.Format(nameof(Strings.Queue_External_FullBackupFormat), total),
            device.ShortName,
            () => op.Cts.Cancel());
        var logProgress = new Progress<string>(m => _logDetail(WithDevice(device, m)));

        int dataOk = 0, dataFailed = 0, ipaMatched = 0, ipaExtracted = 0, ipaSkipped = 0, ipaFailed = 0;
        var completed = 0;
        var afc2Missing = !plan.Afc2Available;
        string? abortError = null;

        try
        {
            for (var i = 0; i < total; i++)
            {
                op.Cts.Token.ThrowIfCancellationRequested();
                var app = plan.Apps[i];
                var stepLabel = Strings.Format(nameof(Strings.Backups_Status_FullBackupProgressFormat), i + 1, total, app.DisplayName);
                if (IsCurrentOperation(op))
                {
                    StatusText = WithDevice(device, stepLabel);
                    queueJob?.UpdateExternalProgress($"{i + 1}/{total} · {app.DisplayName}");
                }

                var xferProgress = CreateUiProgressReporter(op, queueJob);
                var dataResult = await _service.BackupAppAsync(
                    plan.ExpectedDevice,
                    app.BundleId,
                    includeCaches,
                    logProgress,
                    xferProgress,
                    op.Cts.Token).ConfigureAwait(true);

                if (dataResult.Ok)
                {
                    dataOk++;
                    _cacheDirty = true;
                }
                else if (dataResult.DeviceOffline || dataResult.IdentityMismatch)
                {
                    dataFailed++;
                    abortError = dataResult.Error ?? (dataResult.DeviceOffline ? Strings.Backups_Error_DeviceOffline : Strings.Backups_Error_IdentityMismatch);
                    _logDetail(WithDevice(device, $"全量备份已中止（{(dataResult.DeviceOffline ? "设备离线" : "设备身份不一致")}）：{app.DisplayName} ({app.BundleId})：{dataResult.Error}"));
                    break;
                }
                else
                {
                    dataFailed++;
                    _logDetail(WithDevice(device, $"全量备份数据失败：{app.DisplayName} ({app.BundleId})：{dataResult.Error}"));
                }

                op.Cts.Token.ThrowIfCancellationRequested();
                if (plan.MatchedIpaBundleIds.Contains(app.BundleId))
                {
                    ipaMatched++;
                    _logDetail(WithDevice(device, $"全量备份 IPA 命中免提取：{app.DisplayName} ({app.BundleId})"));
                }
                else if (afc2Missing)
                {
                    ipaSkipped++;
                    _logDetail(WithDevice(device, $"全量备份 IPA 跳过（无 AFC2）：{app.DisplayName} ({app.BundleId})"));
                }
                else
                {
                    var ipaResult = await _service.ExtractIpaAsync(
                        plan.ExpectedDevice,
                        app.BundleId,
                        logProgress,
                        xferProgress,
                        op.Cts.Token).ConfigureAwait(true);

                    if (ipaResult.Ok)
                    {
                        ipaExtracted++;
                    }
                    else if (ipaResult.DeviceOffline || ipaResult.IdentityMismatch)
                    {
                        ipaFailed++;
                        abortError = ipaResult.Error ?? (ipaResult.DeviceOffline ? Strings.Backups_Error_DeviceOffline : Strings.Backups_Error_IdentityMismatch);
                        _logDetail(WithDevice(device, $"全量备份 IPA 已中止（{(ipaResult.DeviceOffline ? "设备离线" : "设备身份不一致")}）：{app.DisplayName} ({app.BundleId})：{ipaResult.Error}"));
                        break;
                    }
                    else if (ipaResult.MissingAfc2)
                    {
                        afc2Missing = true;
                        ipaSkipped++;
                        _logDetail(WithDevice(device, $"全量备份 IPA 跳过（无 AFC2）：{app.DisplayName} ({app.BundleId})"));
                    }
                    else
                    {
                        ipaFailed++;
                        _logDetail(WithDevice(device, $"全量备份 IPA 失败：{app.DisplayName} ({app.BundleId})：{ipaResult.Error}"));
                    }
                }

                completed = i + 1;
            }

            if (abortError is not null)
            {
                if (!IsCurrentOperation(op) || _shuttingDown)
                {
                    queueJob?.CompleteExternal(false, true, Strings.Queue_External_Cancelled);
                    return false;
                }

                _logDetail(WithDevice(device, $"全量备份已中止：{abortError}（已完成 {completed}/{total}；数据成功 {dataOk} / 失败 {dataFailed}；IPA 命中 {ipaMatched} / 提取 {ipaExtracted} / 跳过 {ipaSkipped} / 失败 {ipaFailed}）"));
                _notifyStatus(WithDevice(device, abortError), true);
                queueJob?.CompleteExternal(false, false, Strings.Queue_External_Failed);
                try { await RefreshAsync().ConfigureAwait(true); }
                catch (Exception ex) { _logDetail(WithDevice(device, $"全量备份中止后刷新列表失败：{ex.Message}")); }
                return false;
            }

            if (!IsCurrentOperation(op) || _shuttingDown)
            {
                queueJob?.CompleteExternal(false, true, Strings.Queue_External_Cancelled);
                return false;
            }

            var summary = WithDevice(device, Strings.Format(
                nameof(Strings.Backups_Status_FullBackupDoneFormat),
                dataOk, dataFailed, ipaMatched, ipaExtracted, ipaSkipped, ipaFailed));
            _notifyStatus(summary, dataFailed > 0 || ipaFailed > 0);
            queueJob?.CompleteExternal(dataFailed == 0 && ipaFailed == 0, false, Strings.Queue_External_Done);

            try { await RefreshAsync().ConfigureAwait(true); }
            catch (Exception ex) { _logDetail(WithDevice(device, $"全量备份后刷新列表失败：{ex.Message}")); }
            return dataFailed == 0 && ipaFailed == 0;
        }
        catch (OperationCanceledException)
        {
            queueJob?.CompleteExternal(false, true, Strings.Queue_External_Cancelled);
            if (IsCurrentOperation(op) && !_shuttingDown)
            {
                _notifyStatus(WithDevice(device, Strings.Format(nameof(Strings.Backups_Status_FullBackupCancelledFormat), completed, total)), false);
                try { await RefreshAsync().ConfigureAwait(true); } catch { /* best effort */ }
            }
            return false;
        }
        catch (Exception ex)
        {
            queueJob?.CompleteExternal(false, false, Strings.Queue_External_Failed);
            var err = WithDevice(device, Strings.Format(nameof(Strings.Backups_Error_BackupFailedFormat), ex.Message));
            if (IsCurrentOperation(op) && !_shuttingDown) _notifyStatus(err, true);
            return false;
        }
        finally
        {
            EndOperation(op);
        }
    }

    private long? GetLocalFreeBytes()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(_service.BackupsRoot));
            if (string.IsNullOrWhiteSpace(root)) return null;
            return new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    public Task<AppBackupOperationResult> BackupAppAsync(DeviceInfo device, DeviceAppRow app, bool includeCaches)
        => TrackOperationAsync(() => BackupAppCoreAsync(device, app, includeCaches));

    private async Task<AppBackupOperationResult> BackupAppCoreAsync(DeviceInfo device, DeviceAppRow app, bool includeCaches)
    {
        if (_shuttingDown)
            return new AppBackupOperationResult(false, Strings.Backups_Error_Cancelled);

        var op = BeginOperation(WithDevice(device, Strings.Format(nameof(Strings.Backups_Status_BackingUpFormat), app.Name)));
        var queueJob = _registerExternalJob?.Invoke(
            device,
            Strings.Format(nameof(Strings.Queue_External_BackupFormat), app.Name),
            app.BundleId,
            () => op.Cts.Cancel());
        var logProgress = new Progress<string>(m => _logDetail(WithDevice(device, m)));
        var xferProgress = CreateUiProgressReporter(op, queueJob);

        try
        {
            var result = await _service.BackupAppAsync(
                DeviceIdentitySnapshot.FromDevice(device),
                app.BundleId,
                includeCaches,
                logProgress,
                xferProgress,
                op.Cts.Token).ConfigureAwait(true);

            // P2-06：旧代际（已被更新的备份/恢复/提取取代）不得覆盖新操作状态或触发刷新
            if (!IsCurrentOperation(op) || _shuttingDown)
            {
                queueJob?.CompleteExternal(false, true, Strings.Queue_External_Cancelled);
                return result;
            }

            if (result.Ok)
            {
                _cacheDirty = true;
                var msg = WithDevice(device, Strings.Format(
                    nameof(Strings.Backups_Status_BackupDoneFormat),
                    app.Name,
                    result.Files,
                    LibraryRow.FormatBytes(result.Bytes)));
                _notifyStatus(msg, false);
                _logDetail(WithDevice(device, $"备份完成：{app.Name} ({app.BundleId}) → {result.OutputPath}，{result.Files} 文件，跳过符号链接 {result.SkippedLinks}"));
                queueJob?.CompleteExternal(true, false, Strings.Queue_External_Done);
                try
                {
                    await RefreshAsync().ConfigureAwait(true);
                }
                catch (Exception refreshEx)
                {
                    // P3-06：备份本身已成功，刷新备份列表失败只记日志 + 温和提示，不把成功的备份误报为失败
                    _logDetail(WithDevice(device, $"备份已成功，但刷新备份列表失败：{refreshEx.GetType().Name}: {refreshEx.Message}"));
                    if (IsCurrentOperation(op) && !_shuttingDown)
                    {
                        _notifyStatus(
                            WithDevice(device, Strings.Format(nameof(Strings.Backups_Status_RefreshFailedFormat), refreshEx.Message)),
                            false);
                    }
                }
            }
            else
            {
                var err = WithDevice(device, result.Error ?? Strings.Common_Unknown);
                _notifyStatus(err, true);
                queueJob?.CompleteExternal(false, false, Strings.Queue_External_Failed);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            queueJob?.CompleteExternal(false, true, Strings.Queue_External_Cancelled);
            if (IsCurrentOperation(op) && !_shuttingDown) _notifyStatus(WithDevice(device, Strings.Backups_Error_Cancelled), false);
            return new AppBackupOperationResult(false, Strings.Backups_Error_Cancelled);
        }
        catch (Exception ex)
        {
            queueJob?.CompleteExternal(false, false, Strings.Queue_External_Failed);
            var err = WithDevice(device, Strings.Format(nameof(Strings.Backups_Error_BackupFailedFormat), ex.Message));
            if (IsCurrentOperation(op) && !_shuttingDown) _notifyStatus(err, true);
            return new AppBackupOperationResult(false, err);
        }
        finally
        {
            EndOperation(op);
        }
    }

    public Task<AppRestorePreflightResult> PrepareRestoreAsync(AppBackupEntry backup)
    {
        var device = _getSelectedDevice();
        if (device is null)
            return Task.FromResult(new AppRestorePreflightResult(false, Strings.Backups_Error_NoDevice, null, null, default));
        return PrepareRestoreAsync(backup, DeviceIdentitySnapshot.FromDevice(device));
    }

    public Task<AppRestorePreflightResult> PrepareRestoreAsync(AppBackupEntry backup, DeviceIdentitySnapshot expectedDevice)
        => TrackOperationAsync(() => PrepareRestoreCoreAsync(backup, expectedDevice));

    private async Task<AppRestorePreflightResult> PrepareRestoreCoreAsync(AppBackupEntry backup, DeviceIdentitySnapshot expectedDevice)
    {
        if (_shuttingDown)
            return new AppRestorePreflightResult(false, Strings.Backups_Error_Cancelled, null, null, default);

        if (string.IsNullOrWhiteSpace(expectedDevice.Udid))
            return new AppRestorePreflightResult(false, Strings.Backups_Error_NoDevice, null, null, default);

        var currentDevice = _getSelectedDevice();
        if (currentDevice is null)
            return new AppRestorePreflightResult(false, Strings.Backups_Error_NoDevice, null, null, default);

        if (!MatchesIdentitySnapshot(currentDevice, expectedDevice))
        {
            _logDetail($"恢复预检已拒绝：当前选中设备与目标快照不一致（期望 {expectedDevice.Udid}/{expectedDevice.ProductType}/{expectedDevice.ProductVersion}，当前 {currentDevice.Udid}/{currentDevice.Product}/{currentDevice.Version}）");
            return new AppRestorePreflightResult(false, Strings.Backups_Error_IdentityMismatch, null, null, default);
        }

        var op = BeginOperation(Strings.Backups_Status_Probing);
        var logProgress = new Progress<string>(_logDetail);
        try
        {
            var preflight = await _service.PrepareRestoreAsync(
                expectedDevice,
                backup,
                logProgress,
                op.Cts.Token).ConfigureAwait(true);

            if (_shuttingDown)
                return new AppRestorePreflightResult(false, Strings.Backups_Error_Cancelled, null, null, default);
            return preflight;
        }
        catch (OperationCanceledException)
        {
            return new AppRestorePreflightResult(false, Strings.Backups_Error_Cancelled, null, null, default);
        }
        catch (Exception ex)
        {
            var err = Strings.Format(nameof(Strings.Backups_Error_RestoreFailedFormat), ex.Message);
            return new AppRestorePreflightResult(false, err, null, null, default);
        }
        finally
        {
            EndOperation(op);
        }
    }

    public Task<AppBackupOperationResult> RestoreBackupAsync(AppBackupEntry backup, bool clearBeforeRestore)
        => RestoreBackupAsync(backup, clearBeforeRestore, expectedDevice: null);

    public Task<AppBackupOperationResult> RestoreBackupAsync(
        AppBackupEntry backup,
        bool clearBeforeRestore,
        DeviceIdentitySnapshot? expectedDevice)
        => TrackOperationAsync(() => RestoreBackupCoreAsync(backup, clearBeforeRestore, expectedDevice));

    private async Task<AppBackupOperationResult> RestoreBackupCoreAsync(
        AppBackupEntry backup,
        bool clearBeforeRestore,
        DeviceIdentitySnapshot? expectedDevice)
    {
        if (_shuttingDown)
            return new AppBackupOperationResult(false, Strings.Backups_Error_Cancelled);

        var device = _getSelectedDevice();
        if (device is null)
        {
            _notifyStatus(Strings.Backups_Error_NoDevice, true);
            return new AppBackupOperationResult(false, Strings.Backups_Error_NoDevice, DeviceOffline: true);
        }

        DeviceIdentitySnapshot targetSnapshot;
        if (expectedDevice is { } expected)
        {
            if (!MatchesIdentitySnapshot(device, expected))
            {
                _logDetail($"恢复已拒绝：当前选中设备与确认弹窗快照不一致（期望 {expected.Udid}/{expected.ProductType}/{expected.ProductVersion}，当前 {device.Udid}/{device.Product}/{device.Version}）");
                _notifyStatus(Strings.Backups_Error_IdentityMismatch, true);
                return new AppBackupOperationResult(false, Strings.Backups_Error_IdentityMismatch, IdentityMismatch: true);
            }
            targetSnapshot = expected;
        }
        else
        {
            targetSnapshot = DeviceIdentitySnapshot.FromDevice(device);
        }

        var op = BeginOperation(WithDevice(device, Strings.Format(nameof(Strings.Backups_Status_RestoringFormat), backup.AppName)));
        var queueJob = _registerExternalJob?.Invoke(
            device,
            Strings.Format(nameof(Strings.Queue_External_RestoreFormat), backup.AppName),
            backup.BundleId,
            () => op.Cts.Cancel());
        var logProgress = new Progress<string>(m => _logDetail(WithDevice(device, m)));
        var xferProgress = CreateUiProgressReporter(op, queueJob);

        try
        {
            var result = await _service.RestoreAppAsync(
                targetSnapshot,
                backup,
                clearBeforeRestore,
                logProgress,
                xferProgress,
                op.Cts.Token).ConfigureAwait(true);

            if (!IsCurrentOperation(op) || _shuttingDown)
            {
                queueJob?.CompleteExternal(false, true, Strings.Queue_External_Cancelled);
                return result;   // P2-06：旧代际不得覆盖新操作状态
            }

            if (result.Ok)
            {
                var msg = WithDevice(device, Strings.Format(nameof(Strings.Backups_Status_RestoreDoneFormat), backup.AppName, result.Files));
                _notifyStatus(msg, false);
                _logDetail(WithDevice(device, $"恢复完成：{backup.AppName} ({backup.BundleId}) ← {backup.BackupDirectory}，{result.Files} 文件"));
                queueJob?.CompleteExternal(true, false, Strings.Queue_External_Done);
            }
            else
            {
                _notifyStatus(WithDevice(device, result.Error ?? Strings.Common_Unknown), true);
                queueJob?.CompleteExternal(false, false, Strings.Queue_External_Failed);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            queueJob?.CompleteExternal(false, true, Strings.Queue_External_Cancelled);
            if (IsCurrentOperation(op) && !_shuttingDown) _notifyStatus(WithDevice(device, Strings.Backups_Error_Cancelled), false);
            return new AppBackupOperationResult(false, Strings.Backups_Error_Cancelled);
        }
        catch (Exception ex)
        {
            queueJob?.CompleteExternal(false, false, Strings.Queue_External_Failed);
            var err = WithDevice(device, Strings.Format(nameof(Strings.Backups_Error_RestoreFailedFormat), ex.Message));
            if (IsCurrentOperation(op) && !_shuttingDown) _notifyStatus(err, true);
            return new AppBackupOperationResult(false, err);
        }
        finally
        {
            EndOperation(op);
        }
    }

    public Task<AppBackupOperationResult> ExtractIpaAsync(DeviceInfo device, DeviceAppRow app)
        => TrackOperationAsync(() => ExtractIpaCoreAsync(device, app));

    private async Task<AppBackupOperationResult> ExtractIpaCoreAsync(DeviceInfo device, DeviceAppRow app)
    {
        if (_shuttingDown)
            return new AppBackupOperationResult(false, Strings.Backups_Error_Cancelled);

        var op = BeginOperation(WithDevice(device, Strings.Format(nameof(Strings.Backups_Status_ExtractingFormat), app.Name)));
        var queueJob = _registerExternalJob?.Invoke(
            device,
            Strings.Format(nameof(Strings.Queue_External_ExtractIpaFormat), app.Name),
            app.BundleId,
            () => op.Cts.Cancel());
        var logProgress = new Progress<string>(m => _logDetail(WithDevice(device, m)));
        var xferProgress = CreateUiProgressReporter(op, queueJob);

        try
        {
            var result = await _service.ExtractIpaAsync(
                DeviceIdentitySnapshot.FromDevice(device),
                app.BundleId,
                logProgress,
                xferProgress,
                op.Cts.Token).ConfigureAwait(true);

            if (!IsCurrentOperation(op) || _shuttingDown)
            {
                queueJob?.CompleteExternal(false, true, Strings.Queue_External_Cancelled);
                return result;   // P2-06：旧代际不得覆盖新操作状态
            }

            if (result.Ok)
            {
                var fileName = Path.GetFileName(result.OutputPath ?? "");
                var msg = WithDevice(device, result.ImportOutsideRoot
                    ? Strings.Format(nameof(Strings.Backups_Status_ExtractDoneOutsideRootFormat), fileName)
                    : Strings.Format(nameof(Strings.Backups_Status_ExtractDoneFormat), fileName));
                _notifyStatus(msg, false);
                _logDetail(WithDevice(device, $"提取 IPA 完成：{app.Name} ({app.BundleId}) → {result.OutputPath}，{result.Files} 文件"));
                queueJob?.CompleteExternal(true, false, Strings.Queue_External_Done);
            }
            else
            {
                _notifyStatus(WithDevice(device, result.Error ?? Strings.Common_Unknown), true);
                queueJob?.CompleteExternal(false, false, Strings.Queue_External_Failed);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            queueJob?.CompleteExternal(false, true, Strings.Queue_External_Cancelled);
            if (IsCurrentOperation(op) && !_shuttingDown) _notifyStatus(WithDevice(device, Strings.Backups_Error_Cancelled), false);
            return new AppBackupOperationResult(false, Strings.Backups_Error_Cancelled);
        }
        catch (Exception ex)
        {
            queueJob?.CompleteExternal(false, false, Strings.Queue_External_Failed);
            var err = WithDevice(device, Strings.Format(nameof(Strings.Backups_Error_ExtractFailedFormat), ex.Message));
            if (IsCurrentOperation(op) && !_shuttingDown) _notifyStatus(err, true);
            return new AppBackupOperationResult(false, err);
        }
        finally
        {
            EndOperation(op);
        }
    }

    public Task<bool> DeleteBackupAsync(AppBackupEntry entry)
        => TrackOperationAsync(() => DeleteBackupCoreAsync(entry));

    private async Task<bool> DeleteBackupCoreAsync(AppBackupEntry entry)
    {
        if (_shuttingDown)
            return false;

        var op = BeginOperation(entry.AppName);
        try
        {
            var (ok, error) = await Task.Run(() =>
            {
                var deleted = _service.TryDeleteBackup(entry, out var err);
                return (deleted, err);
            }).ConfigureAwait(true);

            if (_shuttingDown)
                return ok;

            if (ok)
            {
                _cacheDirty = true;
                _notifyStatus(Strings.Format(nameof(Strings.Backups_Status_DeletedFormat), entry.AppName), false);
                _logDetail($"已删除本地备份：{entry.BackupDirectory}");
                await RefreshAsync().ConfigureAwait(true);
                return true;
            }

            _notifyStatus(Strings.Format(nameof(Strings.Backups_Status_DeleteFailedFormat), error), true);
            return false;
        }
        finally
        {
            EndOperation(op);
        }
    }

    public async Task<bool> OpenBackupFolderAsync(AppBackupEntry entry)
    {
        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(_service.BackupsRoot, out var rootFull, out var error) ||
            !AfcBackupContracts.TryValidateLocalPathNoReparse(entry.BackupDirectory, out var targetFull, out error) ||
            !PathBoundary.IsUnderDirectory(targetFull, rootFull))
        {
            _notifyStatus(Strings.Format(nameof(Strings.Backups_Status_OpenFolderFailedFormat), error), true);
            return false;
        }

        var result = await ShellFolderOpener.RevealAsync(targetFull).ConfigureAwait(true);
        if (!result.Ok && !result.SkippedBusy)
        {
            var reason = result.LowIntegrityBlocked ? Strings.App_LowIntegrity_Title : Strings.Common_Unknown;
            _notifyStatus(Strings.Format(nameof(Strings.Backups_Status_OpenFolderFailedFormat), reason), true);
            return false;
        }

        return result.Ok;
    }

    public void CancelActive()
    {
        var cts = Volatile.Read(ref _activeCts);
        if (cts is null) return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void BeginShutdown()
    {
        _shuttingDown = true;
        CancelActive();
    }

    public void CancelAll() => CancelActive();

    public DeviceInfo? GetCurrentDevice() => _getSelectedDevice();

    private readonly record struct OperationToken(CancellationTokenSource Cts, long Generation);

    private OperationToken BeginOperation(string status)
    {
        CancelActive();
        var generation = Interlocked.Increment(ref _operationGeneration);
        var cts = new CancellationTokenSource();
        Interlocked.Exchange(ref _activeCts, cts);
        IsBusy = true;
        StatusText = status;
        ProgressText = "";
        return new OperationToken(cts, generation);
    }

    /// <summary>P2-06：仅当该操作仍是当前代际时才允许改 UI 状态 / 提示 / 刷新。</summary>
    private bool IsCurrentOperation(OperationToken op)
        => op.Generation == Volatile.Read(ref _operationGeneration) &&
           ReferenceEquals(Volatile.Read(ref _activeCts), op.Cts);

    private void EndOperation(OperationToken op)
    {
        var cleared = ReferenceEquals(Volatile.Read(ref _activeCts), op.Cts) &&
                      Interlocked.CompareExchange(ref _activeCts, null, op.Cts) == op.Cts;
        try { op.Cts.Dispose(); } catch (ObjectDisposedException) { }
        if (!cleared) return;   // 已被新代际取代：不得清掉新操作的状态
        IsBusy = false;
        StatusText = "";
        ProgressText = "";
    }

    private IProgress<AfcProgressSnapshot> CreateUiProgressReporter(OperationToken op, JobViewModel? queueJob = null)
        => new Progress<AfcProgressSnapshot>(snap =>
        {
            // P2-06：旧代际的 Progress 回调不得覆盖新操作的进度文本
            if (!IsCurrentOperation(op)) return;
            var text = Strings.Format(
                nameof(Strings.Backups_Progress_Format),
                snap.Files,
                LibraryRow.FormatBytes(snap.Bytes));
            ProgressText = text;
            queueJob?.UpdateExternalProgress(text);
        });
}

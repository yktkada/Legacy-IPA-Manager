using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceShared;

namespace IdeviceGui.ViewModels.DeviceFiles;

internal sealed record AfcChannelOption(string Key, string DisplayName);

internal sealed record InstalledAppOption(string BundleId, string DisplayText);

internal sealed class DeviceFileRow
{
    public DeviceFileRow(AfcBrowseEntry entry)
    {
        Entry = entry ?? throw new ArgumentNullException(nameof(entry));
        Name = entry.Name;
        RemotePath = entry.RemotePath;
        IsDirectory = entry.IsDirectory;
        IsSymbolicLink = entry.IsSymbolicLink;
        SizeBytes = entry.Size;
        ModifiedEpochSeconds = entry.ModifiedEpochSeconds;
        LinkTarget = entry.LinkTarget;

        Glyph = entry.IsSymbolicLink ? "↗" : (entry.IsDirectory ? "▸" : "·");
        TypeDisplay = entry.IsSymbolicLink
            ? (string.IsNullOrWhiteSpace(entry.LinkTarget)
                ? Strings.DeviceFiles_Type_Symlink
                : Strings.Format(nameof(Strings.DeviceFiles_Type_SymlinkTargetFormat), entry.LinkTarget))
            : (entry.IsDirectory ? Strings.DeviceFiles_Type_Directory : Strings.DeviceFiles_Type_File);
        SizeDisplay = entry.IsDirectory || entry.IsSymbolicLink || entry.Size < 0
            ? "—"
            : ByteSizeFormatter.FormatAuto(entry.Size);
        ModifiedDisplay = entry.ModifiedEpochSeconds <= 0
            ? "—"
            : FormatEpochLocal(entry.ModifiedEpochSeconds);
        SortKind = entry.IsDirectory && !entry.IsSymbolicLink ? 0 : (entry.IsSymbolicLink ? 1 : 2);
    }

    public AfcBrowseEntry Entry { get; }
    public string Name { get; }
    public string RemotePath { get; }
    public bool IsDirectory { get; }
    public bool IsSymbolicLink { get; }
    public long SizeBytes { get; }
    public long ModifiedEpochSeconds { get; }
    public string? LinkTarget { get; }
    public string Glyph { get; }
    public string TypeDisplay { get; }
    public string SizeDisplay { get; }
    public string ModifiedDisplay { get; }
    public int SortKind { get; }

    public bool CanOpenDirectory => IsDirectory && !IsSymbolicLink;
    public bool CanExport => !IsSymbolicLink;

    private static string FormatEpochLocal(long epochSeconds)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeSeconds(epochSeconds)
                .ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture);
        }
        catch (ArgumentOutOfRangeException)
        {
            return "—";
        }
    }
}

/// <summary>
/// 只读 AFC / AFC2 / house_arrest 文件浏览器视图模型。
/// 每设备独立内存态（按 UDID 索引，不写磁盘、无全局锁），切换设备/通道/路径或刷新时取消旧列表请求并防乱序覆盖。
/// </summary>
internal sealed class DeviceFilesViewModel : ObservableObject
{
    private readonly IAfcHelper _afc;
    private readonly Action<string, bool> _notifyStatus;
    private readonly Action<string, bool> _logDetail;
    private readonly Dictionary<string, DeviceFileBrowserState> _statesByUdid = new(StringComparer.Ordinal);

    private DeviceQueueViewModel? _currentDevice;
    private bool _restoringState;
    private bool _isViewActive;
    private volatile bool _shuttingDown;

    private string _selectedChannel = AfcBackupContracts.ChannelAfc;
    private string? _selectedBundleId;
    private string _currentPath = "/";
    private string _pathText = "/";
    private DeviceFileRow? _selectedRow;
    private bool _isLoading;
    private bool _isExporting;
    private bool _isTruncated;
    private string _noticeText = "";
    private bool _noticeIsError;
    private string _busyText = "";
    private string _progressText = "";

    private CancellationTokenSource? _listCts;
    private long _listGeneration;
    private CancellationTokenSource? _exportCts;
    private long _exportGeneration;

    public DeviceFilesViewModel(
        IAfcHelper afc,
        Action<string, bool> notifyStatus,
        Action<string, bool> logDetail)
    {
        _afc = afc ?? throw new ArgumentNullException(nameof(afc));
        _notifyStatus = notifyStatus ?? throw new ArgumentNullException(nameof(notifyStatus));
        _logDetail = logDetail ?? throw new ArgumentNullException(nameof(logDetail));

        Channels =
        [
            new AfcChannelOption(AfcBackupContracts.ChannelAfc, Strings.DeviceFiles_Channel_Afc),
            new AfcChannelOption(AfcBackupContracts.ChannelAfc2, Strings.DeviceFiles_Channel_Afc2),
            new AfcChannelOption(AfcBackupContracts.ChannelHouseArrest, Strings.DeviceFiles_Channel_HouseArrest),
        ];
    }

    public IReadOnlyList<AfcChannelOption> Channels { get; }
    public ObservableCollection<InstalledAppOption> AvailableApps { get; } = [];
    public ObservableCollection<DeviceFileRow> Entries { get; } = [];

    public bool IsCurrentDeviceFilesSubMode
    {
        get
        {
            var udid = _currentDevice?.Device.Udid;
            if (string.IsNullOrEmpty(udid)) return false;
            return GetOrCreateState(udid).IsFilesSubMode;
        }
    }

    public string SelectedChannel
    {
        get => _selectedChannel;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? AfcBackupContracts.ChannelAfc : value;
            if (!SetProperty(ref _selectedChannel, normalized)) return;
            OnPropertyChanged(nameof(IsHouseArrestChannel));
            if (_restoringState) return;

            var state = GetCurrentState();
            if (state is not null)
            {
                state.Channel = normalized;
                state.CurrentPath = "/";
                state.Entries = null;
                state.Truncated = false;
                state.HasLoaded = false;
                state.NoticeText = null;
                state.NoticeIsError = false;
            }

            CurrentPath = "/";
            PathText = "/";
            ClearEntriesAndFlags();

            if (IsHouseArrestChannel)
                EnsureHouseArrestBundleSelected(state);

            if (_isViewActive)
                _ = SafeFireAndForget.Run(RefreshAsync, "刷新设备文件列表");
        }
    }

    public bool IsHouseArrestChannel =>
        string.Equals(_selectedChannel, AfcBackupContracts.ChannelHouseArrest, StringComparison.OrdinalIgnoreCase);

    public string? SelectedBundleId
    {
        get => _selectedBundleId;
        set
        {
            var normalized = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
            if (!SetProperty(ref _selectedBundleId, normalized)) return;
            if (_restoringState) return;

            var state = GetCurrentState();
            if (state is not null)
            {
                state.SelectedBundleId = normalized;
                if (IsHouseArrestChannel)
                {
                    state.CurrentPath = "/";
                    state.Entries = null;
                    state.Truncated = false;
                    state.HasLoaded = false;
                    state.NoticeText = null;
                    state.NoticeIsError = false;
                }
            }

            if (IsHouseArrestChannel)
            {
                CurrentPath = "/";
                PathText = "/";
                ClearEntriesAndFlags();
                if (_isViewActive)
                    _ = SafeFireAndForget.Run(RefreshAsync, "刷新应用沙盒文件");
            }
        }
    }

    public string CurrentPath
    {
        get => _currentPath;
        private set
        {
            if (!SetProperty(ref _currentPath, value)) return;
            OnPropertyChanged(nameof(CanGoUp));
        }
    }

    public string PathText
    {
        get => _pathText;
        set => SetProperty(ref _pathText, value);
    }

    public DeviceFileRow? SelectedRow
    {
        get => _selectedRow;
        set => SetProperty(ref _selectedRow, value);
    }

    public bool CanGoUp => !string.Equals(_currentPath, "/", StringComparison.Ordinal);

    public bool HasCurrentDevice => _currentDevice is not null;

    public bool IsCurrentDeviceOnline => _currentDevice?.IsOnline == true;

    public bool IsLoading
    {
        get => _isLoading;
        private set
        {
            if (!SetProperty(ref _isLoading, value)) return;
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(IsEmptyHintVisible));
        }
    }

    public bool IsExporting
    {
        get => _isExporting;
        private set
        {
            if (!SetProperty(ref _isExporting, value)) return;
            OnPropertyChanged(nameof(IsBusy));
        }
    }

    public bool IsBusy => _isLoading || _isExporting;

    public bool IsTruncated
    {
        get => _isTruncated;
        private set => SetProperty(ref _isTruncated, value);
    }

    public string NoticeText
    {
        get => _noticeText;
        private set
        {
            if (!SetProperty(ref _noticeText, value)) return;
            OnPropertyChanged(nameof(HasNotice));
        }
    }

    public bool NoticeIsError
    {
        get => _noticeIsError;
        private set => SetProperty(ref _noticeIsError, value);
    }

    public bool HasNotice => !string.IsNullOrEmpty(_noticeText);

    public string BusyText
    {
        get => _busyText;
        private set => SetProperty(ref _busyText, value);
    }

    public string ProgressText
    {
        get => _progressText;
        private set => SetProperty(ref _progressText, value);
    }

    public bool IsEmptyHintVisible => !_isLoading && Entries.Count == 0;

    public string EmptyHintText
    {
        get
        {
            if (_currentDevice is null)
                return Strings.DeviceFiles_Empty_NoDevice;
            if (!_currentDevice.IsOnline)
                return Strings.DeviceFiles_Empty_Offline;
            if (IsHouseArrestChannel && string.IsNullOrWhiteSpace(_selectedBundleId))
                return Strings.DeviceFiles_Empty_NoApps;
            return Strings.DeviceFiles_Empty_Folder;
        }
    }

    public void SetCurrentDeviceSubMode(bool isFilesMode)
    {
        var udid = _currentDevice?.Device.Udid;
        if (string.IsNullOrEmpty(udid)) return;
        var state = GetOrCreateState(udid);
        state.IsFilesSubMode = isFilesMode;
    }

    public void SetViewActive(bool active)
    {
        _isViewActive = active;
        if (!active)
        {
            CancelListing();
            return;
        }

        EnsureLoadedIfNeeded();
    }

    public void NotifySelectedDeviceChanged(DeviceQueueViewModel? nextDevice)
    {
        if (ReferenceEquals(_currentDevice, nextDevice)) return;

        CancelListing();
        UnsubscribeCurrentDevice();
        _currentDevice = nextDevice;
        SubscribeCurrentDevice();

        OnPropertyChanged(nameof(HasCurrentDevice));
        OnPropertyChanged(nameof(IsCurrentDeviceOnline));
        OnPropertyChanged(nameof(IsCurrentDeviceFilesSubMode));
        OnPropertyChanged(nameof(EmptyHintText));

        RestoreStateForCurrentDevice();
    }

    public void BeginShutdown()
    {
        _shuttingDown = true;
        CancelListing();
        CancelExport();
        UnsubscribeCurrentDevice();
    }

    public void CancelActiveOperation()
    {
        if (_isExporting)
        {
            CancelExport();
            SetNotice(Strings.DeviceFiles_Notice_ExportCancelled, isError: false);
            _notifyStatus(Strings.DeviceFiles_Notice_ExportCancelled, false);
            return;
        }

        if (_isLoading)
        {
            CancelListing();
            SetNotice(Strings.DeviceFiles_Notice_LoadCancelled, isError: false);
            _notifyStatus(Strings.DeviceFiles_Notice_LoadCancelled, false);
        }
    }

    public async Task GoUpAsync()
    {
        if (!CanGoUp) return;
        var parent = GetParentPath(_currentPath);
        await NavigateToPathAsync(parent).ConfigureAwait(true);
    }

    public async Task NavigateToPathAsync(string? rawPath)
    {
        if (_shuttingDown) return;

        if (!AfcBackupContracts.TryNormalizeRemoteBrowsePath(rawPath, out var normalized))
        {
            var invalid = Strings.Format(nameof(Strings.DeviceFiles_Notice_InvalidPathFormat), rawPath ?? "");
            SetNotice(invalid, isError: true);
            _notifyStatus(invalid, true);
            _logDetail($"非法远端路径：{rawPath}", true);
            return;
        }

        var state = GetCurrentState();
        if (state is not null)
        {
            state.CurrentPath = normalized;
            state.HasLoaded = false;
            state.Entries = null;
            state.Truncated = false;
        }

        CurrentPath = normalized;
        PathText = normalized;
        await RefreshAsync().ConfigureAwait(true);
    }

    public async Task OpenEntryAsync(DeviceFileRow? row)
    {
        if (row is null) return;

        if (row.IsSymbolicLink)
        {
            var msg = string.IsNullOrWhiteSpace(row.LinkTarget)
                ? Strings.DeviceFiles_Notice_SymlinkUnknownTarget
                : Strings.Format(nameof(Strings.DeviceFiles_Notice_SymlinkNotFollowedFormat), row.LinkTarget);
            SetNotice(msg, isError: false);
            _notifyStatus(msg, false);
            _logDetail($"跳过进入符号链接：{row.RemotePath} -> {row.LinkTarget ?? "(未知)"}", false);
            return;
        }

        if (row.IsDirectory)
            await NavigateToPathAsync(row.RemotePath).ConfigureAwait(true);
    }

    public async Task RefreshAsync()
    {
        if (_shuttingDown) return;

        CancelListing();

        var device = _currentDevice;
        if (device is null)
        {
            ClearEntriesAndFlags();
            OnPropertyChanged(nameof(EmptyHintText));
            return;
        }

        if (!device.IsOnline)
        {
            SetNotice(Strings.DeviceFiles_Empty_Offline, isError: true);
            OnPropertyChanged(nameof(EmptyHintText));
            return;
        }

        var udid = device.Device.Udid;
        var channel = _selectedChannel;
        string? bundleId = null;

        if (string.Equals(channel, AfcBackupContracts.ChannelHouseArrest, StringComparison.OrdinalIgnoreCase))
        {
            bundleId = _selectedBundleId;
            if (string.IsNullOrWhiteSpace(bundleId))
            {
                ClearEntriesAndFlags();
                SetNotice(Strings.DeviceFiles_Notice_NoChannelSelected, isError: false);
                OnPropertyChanged(nameof(EmptyHintText));
                return;
            }
        }

        if (!AfcBackupContracts.TryNormalizeRemoteBrowsePath(_currentPath, out var normalizedPath))
            normalizedPath = "/";

        var state = GetOrCreateState(udid);
        state.Channel = channel;
        state.CurrentPath = normalizedPath;
        state.SelectedBundleId = bundleId;

        var cts = new CancellationTokenSource();
        _listCts = cts;
        var gen = Interlocked.Increment(ref _listGeneration);

        IsLoading = true;
        BusyText = Strings.DeviceFiles_Notice_Loading;
        ProgressText = "";
        SetNotice("", isError: false);

        try
        {
            var request = new AfcListDirRequest(udid, normalizedPath, channel, bundleId);
            var logProgress = new Progress<string>(msg => _logDetail($"[文件浏览] {msg}", false));
            var outcome = await _afc.ListDirectoryAsync(request, logProgress, cts.Token).ConfigureAwait(true);

            if (_shuttingDown || gen != _listGeneration || !string.Equals(_currentDevice?.Device.Udid, udid, StringComparison.Ordinal))
                return;

            if (outcome.DeviceUnreachable)
            {
                HandleListFailure(state, Strings.DeviceFiles_Notice_DeviceUnreachable, $"读取目录失败（设备不可达）：{normalizedPath}");
                return;
            }

            if (outcome.TimedOut)
            {
                HandleListFailure(state, Strings.DeviceFiles_Notice_TimedOut, $"读取目录超时：{normalizedPath}");
                return;
            }

            if (!outcome.Success)
            {
                var detail = string.IsNullOrWhiteSpace(outcome.Error) ? Strings.Common_Unknown : outcome.Error;
                var msg = Strings.Format(nameof(Strings.DeviceFiles_Notice_LoadFailedFormat), detail);
                HandleListFailure(state, msg, $"读取目录失败（{channel}）：{normalizedPath} — {detail}");
                return;
            }

            var sorted = outcome.Entries
                .Select(e => new DeviceFileRow(e))
                .OrderBy(r => r.SortKind)
                .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();

            state.Entries = outcome.Entries;
            state.Truncated = outcome.Truncated;
            state.HasLoaded = true;
            state.NoticeText = null;
            state.NoticeIsError = false;

            Entries.Clear();
            foreach (var row in sorted)
                Entries.Add(row);

            IsTruncated = outcome.Truncated;
            CurrentPath = normalizedPath;
            PathText = normalizedPath;
            OnPropertyChanged(nameof(IsEmptyHintVisible));
            OnPropertyChanged(nameof(EmptyHintText));

            if (outcome.Truncated)
                _logDetail($"目录列表已截断（{channel}）：{normalizedPath}，当前显示 {sorted.Count} 项", false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!_shuttingDown && gen == _listGeneration)
            {
                SetNotice(Strings.DeviceFiles_Notice_LoadCancelled, isError: false);
                _logDetail($"已取消读取目录：{normalizedPath}", false);
            }
        }
        catch (Exception ex)
        {
            if (!_shuttingDown && gen == _listGeneration && string.Equals(_currentDevice?.Device.Udid, udid, StringComparison.Ordinal))
            {
                var msg = Strings.Format(nameof(Strings.DeviceFiles_Notice_LoadFailedFormat), ex.Message);
                HandleListFailure(state, msg, $"读取目录异常（{channel}）：{normalizedPath} — {ex.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(_listCts, cts))
                _listCts = null;
            if (gen == _listGeneration)
            {
                IsLoading = false;
                if (!_isExporting)
                {
                    BusyText = "";
                    ProgressText = "";
                }
            }
            cts.Dispose();
        }
    }

    public async Task ExportEntryAsync(DeviceFileRow row, string localTargetPath)
    {
        ArgumentNullException.ThrowIfNull(row);
        if (_shuttingDown) return;

        if (row.IsSymbolicLink)
        {
            var msg = Strings.Format(nameof(Strings.DeviceFiles_Notice_ExportSymlinkRejectedFormat), row.Name);
            SetNotice(msg, isError: true);
            _notifyStatus(msg, true);
            _logDetail($"拒绝导出符号链接：{row.RemotePath}", true);
            return;
        }

        var device = _currentDevice;
        if (device is null || !device.IsOnline)
        {
            var msg = device is null ? Strings.DeviceFiles_Empty_NoDevice : Strings.DeviceFiles_Empty_Offline;
            SetNotice(msg, isError: true);
            _notifyStatus(msg, true);
            return;
        }

        var udid = device.Device.Udid;
        var channel = _selectedChannel;
        var bundleId = IsHouseArrestChannel ? _selectedBundleId : null;
        if (IsHouseArrestChannel && string.IsNullOrWhiteSpace(bundleId))
        {
            SetNotice(Strings.DeviceFiles_Notice_NoChannelSelected, isError: true);
            _notifyStatus(Strings.DeviceFiles_Notice_NoChannelSelected, true);
            return;
        }

        CancelExport();

        var cts = new CancellationTokenSource();
        _exportCts = cts;
        var gen = Interlocked.Increment(ref _exportGeneration);

        IsExporting = true;
        BusyText = Strings.Format(nameof(Strings.DeviceFiles_Notice_ExportingFormat), row.Name);
        ProgressText = "";
        SetNotice("", isError: false);

        var lastProgressTick = 0L;
        var progress = new Progress<AfcProgressSnapshot>(snap =>
        {
            if (_shuttingDown || gen != _exportGeneration) return;
            var now = Environment.TickCount64;
            if (lastProgressTick != 0 && now - lastProgressTick < 100)
                return;
            lastProgressTick = now;
            ProgressText = Strings.Format(
                nameof(Strings.DeviceFiles_Notice_ExportProgressFormat),
                snap.Files,
                ByteSizeFormatter.FormatAuto(snap.Bytes));
        });

        try
        {
            var request = new AfcPullPathRequest(udid, row.RemotePath, localTargetPath, channel, bundleId);
            var logProgress = new Progress<string>(msg => _logDetail($"[导出文件] {msg}", false));
            var outcome = await _afc.PullPathAsync(request, logProgress, progress, cts.Token).ConfigureAwait(true);

            if (_shuttingDown) return;

            if (outcome.DeviceUnreachable)
            {
                ReportExportFailure(gen, udid, Strings.DeviceFiles_Notice_DeviceUnreachable, $"导出失败（设备不可达）：{row.RemotePath}");
                return;
            }

            if (outcome.TimedOut)
            {
                ReportExportFailure(gen, udid, Strings.DeviceFiles_Notice_TimedOut, $"导出超时：{row.RemotePath}");
                return;
            }

            if (!outcome.Success)
            {
                var detail = string.IsNullOrWhiteSpace(outcome.Error) ? Strings.Common_Unknown : outcome.Error;
                var msg = Strings.Format(nameof(Strings.DeviceFiles_Notice_ExportFailedFormat), detail);
                ReportExportFailure(gen, udid, msg, $"导出失败（{channel}）：{row.RemotePath} -> {localTargetPath} — {detail}");
                return;
            }

            var sizeText = ByteSizeFormatter.FormatAuto(outcome.Bytes);
            var successMsg = outcome.SkippedLinks > 0
                ? Strings.Format(nameof(Strings.DeviceFiles_Notice_ExportSucceededSkippedFormat), row.Name, outcome.Files, sizeText, outcome.SkippedLinks, outcome.LocalOutPath)
                : Strings.Format(nameof(Strings.DeviceFiles_Notice_ExportSucceededFormat), row.Name, outcome.Files, sizeText, outcome.LocalOutPath);

            if (gen == _exportGeneration && IsCurrentDeviceUdid(udid))
                SetNotice(successMsg, isError: false);
            _notifyStatus(successMsg, false);
            _logDetail($"已导出（{channel}）：{row.RemotePath} -> {outcome.LocalOutPath}（{outcome.Files} 个文件，{sizeText}，跳过链接 {outcome.SkippedLinks}）", false);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (!_shuttingDown)
            {
                if (gen == _exportGeneration && IsCurrentDeviceUdid(udid))
                    SetNotice(Strings.DeviceFiles_Notice_ExportCancelled, isError: false);
                _notifyStatus(Strings.DeviceFiles_Notice_ExportCancelled, false);
                _logDetail($"已取消导出：{row.RemotePath}", false);
            }
        }
        catch (Exception ex)
        {
            if (!_shuttingDown)
            {
                var msg = Strings.Format(nameof(Strings.DeviceFiles_Notice_ExportFailedFormat), ex.Message);
                ReportExportFailure(gen, udid, msg, $"导出异常（{channel}）：{row.RemotePath} — {ex.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(_exportCts, cts))
                _exportCts = null;
            if (gen == _exportGeneration)
            {
                IsExporting = false;
                if (!_isLoading)
                {
                    BusyText = "";
                    ProgressText = "";
                }
            }
            cts.Dispose();
        }
    }

    public string? BuildDirectoryExportTarget(string parentFolder, DeviceFileRow row)
    {
        var safeName = AfcBackupNaming.SanitizeFileNameComponent(row.Name, fallback: "", maxLength: 80);
        if (string.IsNullOrWhiteSpace(safeName) || safeName is "." or "..")
        {
            var msg = Strings.Format(nameof(Strings.DeviceFiles_Notice_InvalidExportFolderFormat), row.Name);
            SetNotice(msg, isError: true);
            _notifyStatus(msg, true);
            _logDetail($"导出目录名非法：{row.Name}", true);
            return null;
        }

        return Path.Combine(parentFolder, safeName);
    }

    private void EnsureLoadedIfNeeded()
    {
        if (_currentDevice is null) return;
        var state = GetOrCreateState(_currentDevice.Device.Udid);
        if (state.HasLoaded)
            return;

        if (IsHouseArrestChannel)
            EnsureHouseArrestBundleSelected(state);

        if (_currentDevice.IsOnline && (!IsHouseArrestChannel || !string.IsNullOrWhiteSpace(_selectedBundleId)))
            _ = SafeFireAndForget.Run(RefreshAsync, "刷新设备文件列表");
        else
            OnPropertyChanged(nameof(EmptyHintText));
    }

    private void RestoreStateForCurrentDevice()
    {
        _restoringState = true;
        try
        {
            RebuildAvailableApps();
            var device = _currentDevice;
            if (device is null)
            {
                SelectedChannel = AfcBackupContracts.ChannelAfc;
                SelectedBundleId = null;
                CurrentPath = "/";
                PathText = "/";
                ClearEntriesAndFlags();
                SetNotice("", isError: false);
                return;
            }

            var state = GetOrCreateState(device.Device.Udid);
            SelectedChannel = state.Channel;
            SelectedBundleId = state.SelectedBundleId;
            if (IsHouseArrestChannel)
                EnsureHouseArrestBundleSelected(state);

            CurrentPath = string.IsNullOrWhiteSpace(state.CurrentPath) ? "/" : state.CurrentPath;
            PathText = CurrentPath;

            Entries.Clear();
            if (state.Entries is { Count: > 0 } cached)
            {
                var sorted = cached
                    .Select(e => new DeviceFileRow(e))
                    .OrderBy(r => r.SortKind)
                    .ThenBy(r => r.Name, StringComparer.OrdinalIgnoreCase);
                foreach (var row in sorted)
                    Entries.Add(row);
            }

            IsTruncated = state.Truncated;
            SetNotice(state.NoticeText ?? "", state.NoticeIsError);
            OnPropertyChanged(nameof(IsEmptyHintVisible));
            OnPropertyChanged(nameof(EmptyHintText));
        }
        finally
        {
            _restoringState = false;
        }

        if (_isViewActive && IsCurrentDeviceFilesSubMode)
            EnsureLoadedIfNeeded();
    }

    private void RebuildAvailableApps()
    {
        var previous = _selectedBundleId;
        var prevRestoring = _restoringState;
        _restoringState = true;
        try
        {
            AvailableApps.Clear();
            var installed = _currentDevice?.InstalledApps;
            if (installed is { Count: > 0 })
            {
                var options = installed
                    .Where(a => !string.IsNullOrWhiteSpace(a.BundleId))
                    .GroupBy(a => a.BundleId, StringComparer.OrdinalIgnoreCase)
                    .Select(g =>
                    {
                        var app = g.First();
                        var display = string.IsNullOrWhiteSpace(app.DisplayName) ||
                                      string.Equals(app.DisplayName, app.BundleId, StringComparison.Ordinal)
                            ? app.BundleId
                            : $"{app.DisplayName} ({app.BundleId})";
                        return new InstalledAppOption(app.BundleId, display);
                    })
                    .OrderBy(o => o.DisplayText, StringComparer.OrdinalIgnoreCase);

                foreach (var opt in options)
                    AvailableApps.Add(opt);
            }

            if (previous is not null && AvailableApps.Any(a => string.Equals(a.BundleId, previous, StringComparison.OrdinalIgnoreCase)))
            {
                // Preserve current selection after ItemsSource refresh.
                _selectedBundleId = previous;
                OnPropertyChanged(nameof(SelectedBundleId));
                return;
            }
        }
        finally
        {
            _restoringState = prevRestoring;
        }

        if (IsHouseArrestChannel && !_restoringState)
        {
            var state = GetCurrentState();
            EnsureHouseArrestBundleSelected(state);
        }
        OnPropertyChanged(nameof(EmptyHintText));
    }

    private void EnsureHouseArrestBundleSelected(DeviceFileBrowserState? state)
    {
        if (!IsHouseArrestChannel) return;

        if (!string.IsNullOrWhiteSpace(_selectedBundleId) &&
            AvailableApps.Any(a => string.Equals(a.BundleId, _selectedBundleId, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        var first = AvailableApps.FirstOrDefault()?.BundleId;
        var prevRestoring = _restoringState;
        _restoringState = true;
        try
        {
            SelectedBundleId = first;
            if (state is not null)
                state.SelectedBundleId = first;
        }
        finally
        {
            _restoringState = prevRestoring;
        }
        OnPropertyChanged(nameof(EmptyHintText));
    }

    private void HandleListFailure(DeviceFileBrowserState state, string uiMessage, string logMessage)
    {
        state.Entries = null;
        state.Truncated = false;
        state.HasLoaded = false;
        state.NoticeText = uiMessage;
        state.NoticeIsError = true;
        ClearEntriesAndFlags();
        SetNotice(uiMessage, isError: true);
        _notifyStatus(uiMessage, true);
        _logDetail(logMessage, true);
        OnPropertyChanged(nameof(EmptyHintText));
    }

    private bool IsCurrentDeviceUdid(string udid)
        => string.Equals(_currentDevice?.Device.Udid, udid, StringComparison.Ordinal);

    private void ReportExportFailure(long gen, string udid, string uiMessage, string logMessage)
    {
        if (gen == _exportGeneration && IsCurrentDeviceUdid(udid))
            SetNotice(uiMessage, isError: true);
        _notifyStatus(uiMessage, true);
        _logDetail(logMessage, true);
    }

    private void ClearEntriesAndFlags()
    {
        Entries.Clear();
        SelectedRow = null;
        IsTruncated = false;
        OnPropertyChanged(nameof(IsEmptyHintVisible));
    }

    private void SetNotice(string text, bool isError)
    {
        NoticeText = text;
        NoticeIsError = isError;
    }

    private void SubscribeCurrentDevice()
    {
        if (_currentDevice is not null)
            _currentDevice.PropertyChanged += OnCurrentDevicePropertyChanged;
    }

    private void UnsubscribeCurrentDevice()
    {
        if (_currentDevice is not null)
            _currentDevice.PropertyChanged -= OnCurrentDevicePropertyChanged;
    }

    private void OnCurrentDevicePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DeviceQueueViewModel.InstalledApps))
        {
            RebuildAvailableApps();
            if (_isViewActive && IsHouseArrestChannel && !IsLoading && Entries.Count == 0 && !string.IsNullOrWhiteSpace(_selectedBundleId))
                _ = SafeFireAndForget.Run(RefreshAsync, "刷新应用沙盒文件");
        }
        else if (e.PropertyName == nameof(DeviceQueueViewModel.IsOnline))
        {
            OnPropertyChanged(nameof(IsCurrentDeviceOnline));
            OnPropertyChanged(nameof(EmptyHintText));
        }
    }

    private void CancelListing()
    {
        Interlocked.Increment(ref _listGeneration);
        var cts = Interlocked.Exchange(ref _listCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { /* best-effort */ }
        }
        IsLoading = false;
        if (!_isExporting)
        {
            BusyText = "";
            ProgressText = "";
        }
    }

    private void CancelExport()
    {
        Interlocked.Increment(ref _exportGeneration);
        var cts = Interlocked.Exchange(ref _exportCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { /* best-effort */ }
        }
        IsExporting = false;
        if (!_isLoading)
        {
            BusyText = "";
            ProgressText = "";
        }
    }

    private DeviceFileBrowserState? GetCurrentState()
    {
        var udid = _currentDevice?.Device.Udid;
        return string.IsNullOrEmpty(udid) ? null : GetOrCreateState(udid);
    }

    private DeviceFileBrowserState GetOrCreateState(string udid)
    {
        if (!_statesByUdid.TryGetValue(udid, out var state))
        {
            state = new DeviceFileBrowserState();
            _statesByUdid[udid] = state;
        }
        return state;
    }

    private static string GetParentPath(string normalizedPath)
    {
        if (string.IsNullOrEmpty(normalizedPath) || normalizedPath == "/")
            return "/";
        var idx = normalizedPath.LastIndexOf('/');
        return idx <= 0 ? "/" : normalizedPath[..idx];
    }

    private sealed class DeviceFileBrowserState
    {
        public bool IsFilesSubMode { get; set; }
        public string Channel { get; set; } = AfcBackupContracts.ChannelAfc;
        public string CurrentPath { get; set; } = "/";
        public string? SelectedBundleId { get; set; }
        public IReadOnlyList<AfcBrowseEntry>? Entries { get; set; }
        public bool Truncated { get; set; }
        public bool HasLoaded { get; set; }
        public string? NoticeText { get; set; }
        public bool NoticeIsError { get; set; }
    }
}

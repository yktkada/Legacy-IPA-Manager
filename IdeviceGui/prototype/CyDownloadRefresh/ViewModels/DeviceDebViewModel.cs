using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Ssh;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.Resources;
using IdeviceShared;
using Renci.SshNet.Common;

namespace CyDownloadRefresh.ViewModels;

internal enum DeviceLibraryMatchKind
{
    None = 0,
    SameVersion = 1,
    LibraryNewer = 2,
    DeviceNewer = 3,
}

internal enum DeviceDebSortField
{
    LibraryStatus,
    Name,
    PackageId,
    Version,
    Size,
    Section,
    State,
}

internal sealed class DeviceTabEntry : ObservableObject, IDeviceTabItem
{
    private bool _isOnline = true;
    private string _name = "";
    private string _productType = "";
    private string _productVersion = "";

    public DeviceTabEntry(ConnectedIosDevice device)
    {
        Udid = device.Udid;
        Update(device, isOnline: true);
    }

    public string Udid { get; }
    public string Name => _name;
    public string ProductType => _productType;
    public string ProductVersion => _productVersion;

    public bool IsOnline
    {
        get => _isOnline;
        private set
        {
            if (SetProperty(ref _isOnline, value))
            {
                OnPropertyChanged(nameof(TabHeader));
                OnPropertyChanged(nameof(Display));
            }
        }
    }

    public string TabHeader
    {
        get
        {
            var title = string.IsNullOrWhiteSpace(_name) ? _productType : _name;
            if (string.IsNullOrWhiteSpace(title))
                title = Udid.Length > 8 ? Udid[..8] : Udid;
            return string.IsNullOrWhiteSpace(_productVersion) ? title : $"{title} ({_productVersion})";
        }
    }

    public string Display
    {
        get
        {
            var detail = string.Join(" ", new[] { _productType, _productVersion }.Where(s => !string.IsNullOrWhiteSpace(s)));
            return string.IsNullOrWhiteSpace(detail) ? TabHeader : $"{TabHeader} — {detail}";
        }
    }

    public void Update(ConnectedIosDevice device, bool isOnline)
    {
        _name = device.DeviceName;
        _productType = device.ProductType;
        _productVersion = device.ProductVersion;
        _isOnline = isOnline;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(ProductType));
        OnPropertyChanged(nameof(ProductVersion));
        OnPropertyChanged(nameof(IsOnline));
        OnPropertyChanged(nameof(TabHeader));
        OnPropertyChanged(nameof(Display));
    }

    public void MarkOffline() => IsOnline = false;

    public void UpdateName(string name)
    {
        var normalized = name ?? string.Empty;
        if (string.Equals(_name, normalized, StringComparison.Ordinal)) return;
        _name = normalized;
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(TabHeader));
        OnPropertyChanged(nameof(Display));
    }
}

internal sealed class DeviceDebRowItem : ObservableObject
{
    public DeviceDebRowItem(
        InstalledDebStatus status,
        string? rawStanza,
        DeviceLibraryMatchKind matchKind,
        string? libraryVersion,
        string sourceTargetKey = "")
    {
        Status = status;
        RawStanza = rawStanza;
        LibraryMatch = matchKind;
        LibraryVersion = libraryVersion;
        SourceTargetKey = sourceTargetKey;
        StateCategory = DpkgStatusParser.GetStatusCategory(status);
    }

    public InstalledDebStatus Status { get; }
    public string? RawStanza { get; }
    public string SourceTargetKey { get; }
    public InstalledDebState StateCategory { get; }
    public DeviceLibraryMatchKind LibraryMatch { get; private set; }
    public string? LibraryVersion { get; private set; }

    public string PackageId => Status.PackageId;
    public string NameText => string.IsNullOrWhiteSpace(Status.Name) ? Status.PackageId : Status.Name;
    public string VersionText => Status.Version;
    public string SectionText => Status.Section;
    public string Architecture => Status.Architecture;
    public long SizeKiB => Status.InstalledSizeKiB;
    public string SizeText => Status.InstalledSizeKiB > 0 ? FormatBytes(Status.InstalledSizeKiB * 1024L) : "—";
    public bool IsSystemBasePackage => Status.IsSystemBasePackage;

    public string LibraryMarker => LibraryMatch switch
    {
        DeviceLibraryMatchKind.SameVersion => "✓",
        DeviceLibraryMatchKind.LibraryNewer => "↑",
        DeviceLibraryMatchKind.DeviceNewer => "↓",
        _ => string.Empty,
    };

    public string LibraryTooltip => LibraryMatch switch
    {
        DeviceLibraryMatchKind.SameVersion => Strings.Format(nameof(Strings.Device_Lib_SameVersion), LibraryVersion ?? string.Empty),
        DeviceLibraryMatchKind.LibraryNewer => Strings.Format(nameof(Strings.Device_Lib_LibraryNewer), LibraryVersion ?? string.Empty),
        DeviceLibraryMatchKind.DeviceNewer => Strings.Format(nameof(Strings.Device_Lib_DeviceNewer), LibraryVersion ?? string.Empty),
        _ => string.Empty,
    };

    public string StateText => StateCategory switch
    {
        InstalledDebState.Installed => Strings.Device_State_Installed,
        InstalledDebState.PendingConfig => Strings.Device_State_PendingConfig,
        InstalledDebState.ConfigFilesOnly => Strings.Device_State_ConfigFilesOnly,
        _ => Strings.Device_State_Broken,
    };

    public bool HasLibraryMatch => LibraryMatch != DeviceLibraryMatchKind.None;

    public void UpdateLibraryMatch(DeviceLibraryMatchKind matchKind, string? libraryVersion)
    {
        if (LibraryMatch == matchKind && string.Equals(LibraryVersion, libraryVersion, StringComparison.Ordinal))
            return;
        LibraryMatch = matchKind;
        LibraryVersion = libraryVersion;
        OnPropertyChanged(nameof(LibraryMatch));
        OnPropertyChanged(nameof(LibraryVersion));
        OnPropertyChanged(nameof(LibraryMarker));
        OnPropertyChanged(nameof(LibraryTooltip));
        OnPropertyChanged(nameof(HasLibraryMatch));
    }

    public void RefreshLocalized()
    {
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(LibraryTooltip));
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        var kb = bytes / 1024.0;
        if (kb < 1024) return $"{kb:0.#} KB";
        var mb = kb / 1024.0;
        if (mb < 1024) return $"{mb:0.##} MB";
        return $"{mb / 1024.0:0.##} GB";
    }
}

internal sealed class DeviceDebViewModel : ObservableObject, IDisposable
{
    public const string RepoCacheTag = "device-cache";
    public const string RepoRepackTag = "device-repack";

    private readonly IDeviceToolRunner _deviceTools;
    private readonly ISshBootstrapSessionFactory _sshFactory;
    private readonly InstalledDebExporter _exporter;
    private readonly LibraryStore _libraryStore;
    private readonly string _poolDirectory;
    private readonly FileLog _log;
    private readonly Func<Task> _onLibraryChangedAsync;
    private readonly Action<string> _setStatus;
    private readonly Func<IReadOnlyList<LibraryPoolEntry>> _getLibraryPool;

    private sealed record CachedDevicePackages(
        List<DeviceDebRowItem> Items,
        Dictionary<string, InstalledDebStatus> StatusMap,
        string? ErrorMessage,
        bool HasLoadedOnce);

    // 每 UDID 独立锁与取消源，互不阻塞（AGENTS 硬约束 #3），锁内无 await/IO
    private readonly Lock _gateLock = new();
    private readonly Dictionary<string, SemaphoreSlim> _deviceGates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CancellationTokenSource> _loadCtsByTarget = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _targetLoadGen = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CachedDevicePackages> _packageCache = new(StringComparer.Ordinal);

    private readonly List<DeviceDebRowItem> _allRows = [];
    private readonly Dictionary<string, InstalledDebStatus> _allStatusMap = new(StringComparer.OrdinalIgnoreCase);
    private readonly BulkObservableCollection<DeviceDebRowItem> _rows = [];
    private Dictionary<string, string> _libraryVersionSnapshot = new(StringComparer.OrdinalIgnoreCase);

    private DeviceTabEntry? _selectedDevice;
    private DeviceDebRowItem? _selectedRow;
    private List<string> _preferredTabOrder = [];
    private string _manualHost = string.Empty;
    private string _portText = "22";
    private string _username = "root";
    private string _password = "alpine";
    private string _searchText = string.Empty;
    private bool _hideSystemBase = true;
    private int _activeOps;
    private bool _isBusy;
    private bool _hasLoadedOnce;
    private string? _loadedTargetKey;
    private string? _errorMessage;
    private DeviceDebSortField _sortField = DeviceDebSortField.Name;
    private bool _sortDescending;
    private int _disposed;

    public DeviceDebViewModel(
        LibraryStore libraryStore,
        string poolDirectory,
        FileLog log,
        Func<IReadOnlyList<LibraryPoolEntry>> getLibraryPool,
        Func<Task> onLibraryChangedAsync,
        Action<string> setStatus,
        IDeviceToolRunner? deviceTools = null,
        ISshBootstrapSessionFactory? sshFactory = null,
        InstalledDebExporter? exporter = null)
    {
        _libraryStore = libraryStore;
        _poolDirectory = poolDirectory;
        _log = log;
        _getLibraryPool = getLibraryPool;
        _onLibraryChangedAsync = onLibraryChangedAsync;
        _setStatus = setStatus;
        _deviceTools = deviceTools ?? new ProcessDeviceToolRunner();
        _sshFactory = sshFactory ?? new SshNetBootstrapSessionFactory();
        _exporter = exporter ?? new InstalledDebExporter();
        SelectedRows.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasSelection));
            OnPropertyChanged(nameof(CanExportSelected));
        };
    }

    public ObservableCollection<DeviceTabEntry> Devices { get; } = [];
    public ObservableCollection<DeviceDebRowItem> Rows => _rows;
    public ObservableCollection<DeviceDebRowItem> SelectedRows { get; } = [];

    /// <summary>用户自定义设备页签顺序（UDID 列表，持久化到 <c>AppSettings.DeviceTabOrder</c>）。</summary>
    public IReadOnlyList<string> PreferredTabOrder => _preferredTabOrder;

    /// <summary>页签拖动排序引起顺序变化时触发，参数为序列化后的 UDID 顺序。</summary>
    public event Action<string>? TabOrderChanged;

    /// <summary>用持久化字符串初始化页签顺序；集合已有设备时立即按新顺序重排。</summary>
    public void SetPreferredTabOrder(string? rawOrder)
    {
        _preferredTabOrder = DeviceOrder.ParseOrder(rawOrder);
        if (Devices.Count > 1)
            DeviceOrder.ArrangeByOrder(Devices, d => d.Udid, _preferredTabOrder);
    }

    /// <summary>处理 <c>DeviceTabStrip.TabReordered</c>：限制同组内移动，并在旧偏好同组槽位内更新顺序。</summary>
    public void HandleDeviceTabReordered(object item, int oldIndex, int newIndex)
    {
        if (item is not DeviceTabEntry entry) return;
        if (oldIndex < 0 || oldIndex >= Devices.Count || newIndex < 0 || newIndex >= Devices.Count) return;
        if (newIndex == oldIndex) return;

        // 严格限定在线组 / 离线组各自组内排序，避免跨组写入混合顺序。
        if (Devices[newIndex].IsOnline != entry.IsOnline) return;

        // DeviceTabStrip 在宿主订阅 TabReordered 后不会自行移动集合；仅在集合尚未到位时 Move。
        if (!ReferenceEquals(Devices[newIndex], entry))
        {
            var from = ReferenceEquals(Devices[oldIndex], entry) ? oldIndex : Devices.IndexOf(entry);
            if (from < 0 || from == newIndex) return;
            Devices.Move(from, newIndex);
        }

        // 仅在旧偏好中同组设备占据的槽位内更新顺序，避免把当前离线设备的历史高位降级到末尾。
        var groupUdids = new List<string>();
        var groupSet = new HashSet<string>(StringComparer.Ordinal);
        foreach (var device in Devices)
        {
            if (device.IsOnline != entry.IsOnline) continue;
            var udid = device.Udid.Trim();
            if (udid.Length > 0 && groupSet.Add(udid))
                groupUdids.Add(udid);
        }

        var merged = new List<string>(_preferredTabOrder.Count + groupUdids.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var nextGroupIdx = 0;
        foreach (var existing in _preferredTabOrder)
        {
            if (string.IsNullOrWhiteSpace(existing)) continue;
            var key = existing.Trim();
            if (!seen.Add(key)) continue;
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
        foreach (var device in Devices)
        {
            var udid = device.Udid.Trim();
            if (udid.Length > 0 && seen.Add(udid))
                merged.Add(udid);
        }

        var serialized = DeviceOrder.SerializeOrder(merged);
        _preferredTabOrder = DeviceOrder.ParseOrder(serialized);
        TabOrderChanged?.Invoke(serialized);
    }

    /// <summary>按当前页签列表顺序合并旧偏好中的未显示设备，返回持久化字符串。</summary>
    public string SerializeCurrentTabOrder()
    {
        var merged = new List<string>(Devices.Count + _preferredTabOrder.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var device in Devices)
        {
            var udid = device.Udid.Trim();
            if (udid.Length > 0 && seen.Add(udid))
                merged.Add(udid);
        }
        foreach (var raw in _preferredTabOrder)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            var udid = raw.Trim();
            if (seen.Add(udid))
                merged.Add(udid);
        }
        return DeviceOrder.SerializeOrder(merged);
    }

    public DeviceTabEntry? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            var prevUdid = _selectedDevice?.Udid;
            if (!SetProperty(ref _selectedDevice, value)) return;
            if (!string.Equals(prevUdid, value?.Udid, StringComparison.Ordinal))
                SwitchVisibleTargetFromCache();
            OnPropertyChanged(nameof(HasSelectedDevice));
            OnPropertyChanged(nameof(HasTarget));
            OnPropertyChanged(nameof(EmptyStateVisibility));
            OnPropertyChanged(nameof(EmptyStateTitle));
            OnPropertyChanged(nameof(EmptyStateHint));
            OnPropertyChanged(nameof(ShowBootstrapButton));
            OnPropertyChanged(nameof(GridVisibility));
        }
    }

    public DeviceDebRowItem? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (SetProperty(ref _selectedRow, value))
            {
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(CanExportSelected));
            }
        }
    }

    /// <summary>可选手动 SSH 主机 IP（留空则走 USB usbmuxd 隧道）。仅内存生效，不落盘。</summary>
    public string ManualHost
    {
        get => _manualHost;
        set
        {
            if (SetProperty(ref _manualHost, value))
            {
                OnPropertyChanged(nameof(HasTarget));
                OnPropertyChanged(nameof(EmptyStateTitle));
                OnPropertyChanged(nameof(EmptyStateHint));
                OnPropertyChanged(nameof(ShowBootstrapButton));
            }
        }
    }

    public string PortText
    {
        get => _portText;
        set => SetProperty(ref _portText, value);
    }

    public string Username
    {
        get => _username;
        set => SetProperty(ref _username, value);
    }

    /// <summary>SSH 密码仅保存在内存，严禁写入 settings.json 或日志。</summary>
    public string Password
    {
        get => _password;
        set => _password = value;
    }

    public string SearchText
    {
        get => _searchText;
        set
        {
            if (SetProperty(ref _searchText, value))
            {
                OnPropertyChanged(nameof(HasSearchText));
                RebuildFilteredRows();
            }
        }
    }

    public bool HasSearchText => !string.IsNullOrEmpty(_searchText);

    public bool HideSystemBase
    {
        get => _hideSystemBase;
        set
        {
            if (SetProperty(ref _hideSystemBase, value))
                RebuildFilteredRows();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                OnPropertyChanged(nameof(CanOperate));
                OnPropertyChanged(nameof(CanExportSelected));
                OnPropertyChanged(nameof(ShowBootstrapButton));
            }
        }
    }

    public bool CanOperate => !_isBusy;
    public bool HasSelection => SelectedRows.Count > 0 || _selectedRow is not null;
    public bool CanExportSelected => !_isBusy && HasSelection;
    public bool HasSelectedDevice => _selectedDevice is not null;
    public bool HasTarget => _selectedDevice is not null || !string.IsNullOrWhiteSpace(_manualHost);
    public bool HasError => !string.IsNullOrWhiteSpace(_errorMessage);
    public string? ErrorMessage => _errorMessage;

    public DeviceDebSortField SortField => _sortField;
    public bool SortDescending => _sortDescending;

    public Visibility EmptyStateVisibility => _allRows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    public Visibility GridVisibility => _allRows.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public bool ShowBootstrapButton => !_isBusy && (HasError || (HasTarget && !_hasLoadedOnce));

    public string EmptyStateTitle
    {
        get
        {
            if (HasError) return Strings.Device_Empty_BootstrapFailedTitle;
            if (!HasTarget) return Strings.Device_Empty_NoDeviceTitle;
            return Strings.Device_Empty_NotConnectedTitle;
        }
    }

    public string EmptyStateHint
    {
        get
        {
            if (HasError) return _errorMessage!;
            if (!HasTarget) return Strings.Device_Empty_NoDeviceHint;
            return Strings.Device_Empty_NotConnectedHint;
        }
    }

    public string SummaryText => Strings.Format(nameof(Strings.Device_SummaryFormat), _rows.Count, _allRows.Count);

    public void ClearSearch() => SearchText = string.Empty;

    public void SetSort(DeviceDebSortField field, bool descending)
    {
        _sortField = field;
        _sortDescending = descending;
        RebuildFilteredRows();
    }

    public async Task RefreshDevicesAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        IReadOnlyList<ConnectedIosDevice> connected;
        try
        {
            connected = await _deviceTools.ListDevicesAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _log.Error($"[device] 枚举 USB 设备失败：{ex.Message}");
            SetStatusSafe(ex.Message);
            return;
        }

        await RunOnUiAsync(() =>
        {
            var prevUdid = _selectedDevice?.Udid;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var dev in connected)
            {
                seen.Add(dev.Udid);
                var existing = Devices.FirstOrDefault(d => string.Equals(d.Udid, dev.Udid, StringComparison.Ordinal));
                if (existing is not null)
                    existing.Update(dev, isOnline: true);
                else
                    Devices.Add(new DeviceTabEntry(dev));
            }

            foreach (var d in Devices)
            {
                if (!seen.Contains(d.Udid))
                    d.MarkOffline();
            }

            DeviceOrder.ArrangeByOrder(Devices, d => d.Udid, _preferredTabOrder);
            if (prevUdid is not null)
                SelectedDevice = Devices.FirstOrDefault(d => string.Equals(d.Udid, prevUdid, StringComparison.Ordinal));
            if (SelectedDevice is null)
                SelectedDevice = Devices.FirstOrDefault(d => d.IsOnline) ?? Devices.FirstOrDefault();
            OnPropertyChanged(nameof(HasTarget));
            OnPropertyChanged(nameof(ShowBootstrapButton));
            OnPropertyChanged(nameof(EmptyStateTitle));
            OnPropertyChanged(nameof(EmptyStateHint));
        });
    }

    public async Task ConnectAndLoadPackagesAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var opts = TryBuildSshOptions(out var optionsError);
        if (opts is null)
        {
            SetErrorState(optionsError!);
            return;
        }

        var targetKey = GetTargetKey(opts);
        var gate = GetGate(targetKey);
        if (!gate.Wait(0))
        {
            SetStatusSafe(Strings.Device_Status_Busy);
            return;
        }

        var loadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        CancellationTokenSource? previousCts;
        int loadGen;
        lock (_gateLock)
        {
            _loadCtsByTarget.TryGetValue(targetKey, out previousCts);
            _loadCtsByTarget[targetKey] = loadCts;
            loadGen = _targetLoadGen.TryGetValue(targetKey, out var prevGen) ? prevGen + 1 : 1;
            _targetLoadGen[targetKey] = loadGen;
        }
        CancelCtsOnThreadPool(previousCts);
        var ct = loadCts.Token;

        BeginOperation();
        try
        {
            await RunOnUiAsync(ClearLoadedPackagesCore).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(opts.ManualHost) && !await VerifyDeviceStillMatchesAsync(opts, ct).ConfigureAwait(false))
            {
                SetErrorState(Strings.Device_Status_DeviceMismatch, targetKey, loadGen);
                return;
            }

            await using var session = await _sshFactory.ConnectAsync(opts, ct).ConfigureAwait(false);
            var statusRes = await session.RunCommandAsync($"cat -- {DeviceEnvironmentProbe.DpkgStatusPath}", ct).ConfigureAwait(false);
            if (statusRes.ExitCode != 0)
            {
                SetErrorState(Strings.Format(nameof(Strings.Device_Status_DpkgStatusFailedFormat), statusRes.ExitCode, statusRes.StdErr.Trim()), targetKey, loadGen);
                return;
            }

            var parsed = DpkgStatusParser.Parse(statusRes.StdOut);
            var rawStanzas = DpkgStatusParser.ParseRawStanzas(statusRes.StdOut);
            LibraryPoolEntry[] poolSnapshot = [];
            await RunOnUiAsync(() => poolSnapshot = _getLibraryPool().ToArray()).ConfigureAwait(false);
            var libIndex = BuildLibraryVersionMap(poolSnapshot, verifyFilesOnDisk: true);

            var items = new List<DeviceDebRowItem>(parsed.Count);
            foreach (var st in parsed.Values)
            {
                rawStanzas.TryGetValue(st.PackageId, out var raw);
                var (match, libVer) = CompareWithLibrary(st.PackageId, st.Version, libIndex);
                items.Add(new DeviceDebRowItem(st, raw, match, libVer, targetKey));
            }

            await RunOnUiAsync(() =>
            {
                if (!IsCurrentLoadGen(targetKey, loadGen))
                    return;

                var statusCopy = new Dictionary<string, InstalledDebStatus>(parsed, StringComparer.OrdinalIgnoreCase);
                _packageCache[targetKey] = new CachedDevicePackages(
                    [.. items],
                    statusCopy,
                    ErrorMessage: null,
                    HasLoadedOnce: true);

                // 若等待期间用户已切换目标，只写入缓存，不覆盖新目标视图
                var currentKey = GetCurrentTargetKeyOrNull();
                if (!string.Equals(currentKey, targetKey, StringComparison.Ordinal))
                    return;

                _libraryVersionSnapshot = libIndex;
                _allStatusMap.Clear();
                foreach (var kv in statusCopy)
                    _allStatusMap[kv.Key] = kv.Value;

                _allRows.Clear();
                _allRows.AddRange(items);
                _loadedTargetKey = targetKey;
                _hasLoadedOnce = true;
                _errorMessage = null;
                NotifyStateChanged();
                RebuildFilteredRows();
            }).ConfigureAwait(false);

            _log.Info($"[device] 读取到 {items.Count} 个 dpkg 条目");
            SetStatusSafe(Strings.Format(nameof(Strings.Device_Status_ConnectedFormat), items.Count));
        }
        catch (OperationCanceledException)
        {
            // 用户切换或取消
        }
        catch (Exception ex)
        {
            var msg = ex is UsbmuxConnectException
                ? Strings.Device_Error_SshUnreachable
                : ex is SshAuthenticationException
                    ? Strings.Device_Error_SshAuthFailed
                    : ex.Message;
            _log.Error($"[device] SSH 读取已装包失败：{ex.GetType().Name}: {msg}");
            SetErrorState(Strings.Format(nameof(Strings.Device_Status_NoSshFormat), msg), targetKey, loadGen);
        }
        finally
        {
            lock (_gateLock)
            {
                if (_loadCtsByTarget.TryGetValue(targetKey, out var current) && ReferenceEquals(current, loadCts))
                    _loadCtsByTarget.Remove(targetKey);
            }
            loadCts.Dispose();
            EndOperation();
            gate.Release();
        }
    }

    public async Task ExportToLibraryAsync(
        IReadOnlyList<DeviceDebRowItem> targets,
        CancellationToken cancellationToken = default)
    {
        if (targets.Count == 0 || Volatile.Read(ref _disposed) != 0) return;
        var opts = TryBuildSshOptions(out var optionsError);
        if (opts is null)
        {
            SetStatusSafe(optionsError!);
            return;
        }

        var targetKey = GetTargetKey(opts);
        if (!TargetsMatchLoadedContext(targetKey, targets))
        {
            SetStatusSafe(Strings.Device_Status_DeviceMismatch);
            return;
        }

        var gate = GetGate(targetKey);
        if (!gate.Wait(0))
        {
            SetStatusSafe(Strings.Device_Status_Busy);
            return;
        }

        BeginOperation();
        var tempStageDir = Path.Combine(AppPaths.TempDirectory, $"deb-export-{Guid.NewGuid():N}");
        try
        {
            if (string.IsNullOrWhiteSpace(opts.ManualHost) && !await VerifyDeviceStillMatchesAsync(opts, cancellationToken).ConfigureAwait(false))
            {
                SetStatusSafe(Strings.Device_Status_DeviceMismatch);
                return;
            }

            Directory.CreateDirectory(tempStageDir);
            await using var session = await _sshFactory.ConnectAsync(opts, cancellationToken).ConfigureAwait(false);

            var cacheCount = 0;
            var repackCount = 0;
            var poolEntries = new List<LibraryPoolEntry>(targets.Count);
            var pins = new List<IDisposable>(targets.Count);
            try
            {
                foreach (var row in targets)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var res = await _exporter.ExportAsync(session, row.Status, row.RawStanza, tempStageDir, cancellationToken).ConfigureAwait(false);
                    if (res.Source == DebExportSource.OriginalCache) cacheCount++;
                    else repackCount++;
                    if (!string.IsNullOrWhiteSpace(res.Warning))
                        _log.Info($"[device] 导出警告 {row.PackageId}: {res.Warning}");

                    var (relPath, _, _) = PoolStore.SaveFilePinned(
                        _poolDirectory,
                        res.Sha256,
                        res.OutputPath,
                        res.Bytes,
                        out var pin,
                        cancellationToken);
                    pins.Add(pin);

                    var repoTag = res.Source == DebExportSource.OriginalCache ? RepoCacheTag : RepoRepackTag;
                    poolEntries.Add(new LibraryPoolEntry(
                        PackageId: row.PackageId,
                        Version: row.VersionText,
                        Architecture: string.IsNullOrWhiteSpace(row.Architecture) ? "iphoneos-arm" : row.Architecture,
                        Repo: repoTag,
                        RelativePath: relPath,
                        Bytes: res.Bytes,
                        Sha256: res.Sha256,
                        AcquiredAt: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                        DisplayName: row.NameText));
                }

                if (poolEntries.Count > 0)
                {
                    await Task.Run(() => _libraryStore.UpsertPool(poolEntries), cancellationToken).ConfigureAwait(false);
                    await _onLibraryChangedAsync().ConfigureAwait(false);
                    await RunOnUiAsync(RefreshLibraryMarkers).ConfigureAwait(false);
                }

                var summary = Strings.Format(
                    nameof(Strings.Device_Export_DoneFormat),
                    poolEntries.Count,
                    targets.Count,
                    cacheCount,
                    repackCount);
                _log.Info($"[device] {summary}");
                SetStatusSafe(summary);
            }
            finally
            {
                foreach (var pin in pins) pin.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            // canceled
        }
        catch (Exception ex)
        {
            _log.Error($"[device] 导出到资料库失败：{ex.Message}");
            SetStatusSafe(ex.Message);
        }
        finally
        {
            TryDeleteDirectory(tempStageDir);
            EndOperation();
            gate.Release();
        }
    }

    public async Task ExportCopyToFolderAsync(
        IReadOnlyList<DeviceDebRowItem> targets,
        string destinationFolder,
        CancellationToken cancellationToken = default)
    {
        if (targets.Count == 0 || string.IsNullOrWhiteSpace(destinationFolder) || Volatile.Read(ref _disposed) != 0)
            return;

        var opts = TryBuildSshOptions(out var optionsError);
        if (opts is null)
        {
            _setStatus(optionsError!);
            return;
        }

        var targetKey = GetTargetKey(opts);
        if (!TargetsMatchLoadedContext(targetKey, targets))
        {
            _setStatus(Strings.Device_Status_DeviceMismatch);
            return;
        }

        var gate = GetGate(targetKey);
        if (!gate.Wait(0))
        {
            _setStatus(Strings.Device_Status_Busy);
            return;
        }

        BeginOperation();
        try
        {
            if (string.IsNullOrWhiteSpace(opts.ManualHost) && !await VerifyDeviceStillMatchesAsync(opts, cancellationToken).ConfigureAwait(false))
            {
                _setStatus(Strings.Device_Status_DeviceMismatch);
                return;
            }

            await using var session = await _sshFactory.ConnectAsync(opts, cancellationToken).ConfigureAwait(false);
            var ok = 0;
            foreach (var row in targets)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var res = await _exporter.ExportAsync(session, row.Status, row.RawStanza, destinationFolder, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(res.Warning))
                    _log.Info($"[device] 另存警告 {row.PackageId}: {res.Warning}");
                ok++;
            }

            var msg = Strings.Format(nameof(Strings.Device_Export_SavedCopyFormat), ok, targets.Count, destinationFolder);
            _log.Info($"[device] {msg}");
            _setStatus(msg);
        }
        catch (OperationCanceledException)
        {
            // canceled
        }
        catch (Exception ex)
        {
            _log.Error($"[device] 另存 .deb 副本失败：{ex.Message}");
            _setStatus(ex.Message);
        }
        finally
        {
            EndOperation();
            gate.Release();
        }
    }

    public IReadOnlyList<string> FindReverseDependents(string packageId)
    {
        var deps = new List<string>();
        foreach (var row in _allRows)
        {
            var st = row.Status;
            if (!st.IsInstalled || string.Equals(st.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
                continue;

            var match = false;
            if (!string.IsNullOrWhiteSpace(st.Depends))
            {
                var ids = DpkgStatusParser.ExtractDependencyPackageIds(st.Depends);
                match = ids.Any(id => string.Equals(id, packageId, StringComparison.OrdinalIgnoreCase));
            }
            if (!match && !string.IsNullOrWhiteSpace(row.RawStanza))
            {
                var preDeps = ExtractHeaderValue(row.RawStanza, "Pre-Depends");
                if (!string.IsNullOrWhiteSpace(preDeps))
                    match = DpkgStatusParser.ExtractDependencyPackageIds(preDeps).Any(id => string.Equals(id, packageId, StringComparison.OrdinalIgnoreCase));
            }
            if (match)
                deps.Add(string.IsNullOrWhiteSpace(st.Name) ? st.PackageId : st.Name);
        }
        deps.Sort(StringComparer.OrdinalIgnoreCase);
        return deps;
    }

    public async Task UninstallPackageAsync(DeviceDebRowItem target, CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        var opts = TryBuildSshOptions(out var optionsError);
        if (opts is null)
        {
            _setStatus(optionsError!);
            return;
        }

        var targetKey = GetTargetKey(opts);
        if (!TargetsMatchLoadedContext(targetKey, [target]))
        {
            _setStatus(Strings.Device_Status_DeviceMismatch);
            return;
        }

        var gate = GetGate(targetKey);
        if (!gate.Wait(0))
        {
            _setStatus(Strings.Device_Status_Busy);
            return;
        }

        BeginOperation();
        try
        {
            if (string.IsNullOrWhiteSpace(opts.ManualHost) && !await VerifyDeviceStillMatchesAsync(opts, cancellationToken).ConfigureAwait(false))
            {
                _setStatus(Strings.Device_Status_DeviceMismatch);
                return;
            }

            await using var session = await _sshFactory.ConnectAsync(opts, cancellationToken).ConfigureAwait(false);
            var qPkg = SshNetBootstrapSessionFactory.ShellQuote(target.PackageId);
            var rmRes = await session.RunCommandAsync($"dpkg --remove -- {qPkg}", cancellationToken).ConfigureAwait(false);

            // 卸载后强制 dpkg -s 回读确认；仅明确未安装时判成功，回读异常/断连视为未知失败并保留行
            var verify = await session.RunCommandAsync($"dpkg -s -- {qPkg}", cancellationToken).ConfigureAwait(false);
            bool confirmedRemoved;
            if (verify.ExitCode == 0)
            {
                confirmedRemoved = !DpkgStatusParser.Parse(verify.StdOut).TryGetValue(target.PackageId, out var after)
                    || !after.IsInstalled;
            }
            else if (verify.ExitCode == 1
                && (verify.StdErr.Contains("is not installed", StringComparison.OrdinalIgnoreCase)
                    || verify.StdErr.Contains("no packages found", StringComparison.OrdinalIgnoreCase)))
            {
                confirmedRemoved = true;
            }
            else
            {
                var verifyErr = Strings.Format(nameof(Strings.Device_Uninstall_VerifyFailedFormat), verify.ExitCode, verify.StdErr.Trim());
                _log.Error($"[device] {target.PackageId} 卸载回读失败：{verifyErr}");
                SetStatusSafe(verifyErr);
                return;
            }

            if (!confirmedRemoved)
            {
                var errMsg = Strings.Format(nameof(Strings.Device_Uninstall_StillPresentFormat), target.PackageId, rmRes.ExitCode);
                _log.Error($"[device] {errMsg} {rmRes.StdErr}".Trim());
                SetStatusSafe(errMsg);
                return;
            }

            await RunOnUiAsync(() =>
            {
                if (_packageCache.TryGetValue(targetKey, out var cached))
                {
                    cached.StatusMap.Remove(target.PackageId);
                    cached.Items.RemoveAll(r => string.Equals(r.PackageId, target.PackageId, StringComparison.OrdinalIgnoreCase));
                }
                if (string.Equals(_loadedTargetKey, targetKey, StringComparison.Ordinal))
                {
                    _allStatusMap.Remove(target.PackageId);
                    _allRows.RemoveAll(r => string.Equals(r.PackageId, target.PackageId, StringComparison.OrdinalIgnoreCase));
                    NotifyStateChanged();
                    RebuildFilteredRows();
                }
            }).ConfigureAwait(false);

            var okMsg = Strings.Format(nameof(Strings.Device_Uninstall_DoneFormat), target.PackageId);
            _log.Info($"[device] {okMsg}");
            SetStatusSafe(okMsg);
        }
        catch (OperationCanceledException)
        {
            // canceled
        }
        catch (Exception ex)
        {
            _log.Error($"[device] 卸载失败：{ex.Message}");
            SetStatusSafe(ex.Message);
        }
        finally
        {
            EndOperation();
            gate.Release();
        }
    }

    public Afc2TargetPackage? FindLatestLibraryPackageFor(string packageId)
    {
        LibraryPoolEntry? best = null;
        foreach (var entry in _getLibraryPool())
        {
            if (!string.Equals(entry.PackageId, packageId, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!PoolStore.TryResolveConfinedUnder(_poolDirectory, entry.RelativePath, out var full) || !File.Exists(full))
                continue;
            if (best is null || CompareVersions(entry.Version, best.Version) > 0)
                best = entry;
        }

        if (best is null || !PoolStore.TryResolveConfinedUnder(_poolDirectory, best.RelativePath, out var localPath))
            return null;

        return new Afc2TargetPackage(best.PackageId, best.Version, string.Empty, best.Bytes, string.Empty, localPath);
    }

    /// <summary>纯内存判断资料库中是否有该包记录（供右键菜单零 IO 启用状态）。</summary>
    public bool HasLibraryPackageFor(string packageId)
        => !string.IsNullOrWhiteSpace(packageId) && _libraryVersionSnapshot.ContainsKey(packageId);

    public void RefreshLibraryMarkers()
    {
        var libIndex = BuildLibraryVersionMap(_getLibraryPool().ToArray(), verifyFilesOnDisk: false);
        _libraryVersionSnapshot = libIndex;
        foreach (var row in _allRows)
        {
            var (match, ver) = CompareWithLibrary(row.PackageId, row.VersionText, libIndex);
            row.UpdateLibraryMatch(match, ver);
        }
        foreach (var cached in _packageCache.Values)
        {
            foreach (var row in cached.Items)
            {
                var (match, ver) = CompareWithLibrary(row.PackageId, row.VersionText, libIndex);
                row.UpdateLibraryMatch(match, ver);
            }
        }
    }

    public void RefreshLocalized()
    {
        foreach (var row in _allRows)
            row.RefreshLocalized();
        NotifyStateChanged();
    }

    private void RebuildFilteredRows()
    {
        var query = (_searchText ?? string.Empty).Trim();
        IEnumerable<DeviceDebRowItem> seq = _allRows;
        if (_hideSystemBase)
            seq = seq.Where(r => !r.IsSystemBasePackage);
        if (query.Length > 0)
        {
            seq = seq.Where(r =>
                r.NameText.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.PackageId.Contains(query, StringComparison.OrdinalIgnoreCase)
                || r.SectionText.Contains(query, StringComparison.OrdinalIgnoreCase));
        }

        seq = (_sortField, _sortDescending) switch
        {
            (DeviceDebSortField.LibraryStatus, false) => seq.OrderBy(r => (int)r.LibraryMatch).ThenBy(r => r.NameText, StringComparer.OrdinalIgnoreCase),
            (DeviceDebSortField.LibraryStatus, true) => seq.OrderByDescending(r => (int)r.LibraryMatch).ThenBy(r => r.NameText, StringComparer.OrdinalIgnoreCase),
            (DeviceDebSortField.PackageId, false) => seq.OrderBy(r => r.PackageId, StringComparer.OrdinalIgnoreCase),
            (DeviceDebSortField.PackageId, true) => seq.OrderByDescending(r => r.PackageId, StringComparer.OrdinalIgnoreCase),
            (DeviceDebSortField.Version, false) => seq.OrderBy(r => r.VersionText, StringComparer.OrdinalIgnoreCase),
            (DeviceDebSortField.Version, true) => seq.OrderByDescending(r => r.VersionText, StringComparer.OrdinalIgnoreCase),
            (DeviceDebSortField.Size, false) => seq.OrderBy(r => r.SizeKiB).ThenBy(r => r.NameText, StringComparer.OrdinalIgnoreCase),
            (DeviceDebSortField.Size, true) => seq.OrderByDescending(r => r.SizeKiB).ThenBy(r => r.NameText, StringComparer.OrdinalIgnoreCase),
            (DeviceDebSortField.Section, false) => seq.OrderBy(r => r.SectionText, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.NameText, StringComparer.OrdinalIgnoreCase),
            (DeviceDebSortField.Section, true) => seq.OrderByDescending(r => r.SectionText, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.NameText, StringComparer.OrdinalIgnoreCase),
            (DeviceDebSortField.State, false) => seq.OrderBy(r => (int)r.StateCategory).ThenBy(r => r.NameText, StringComparer.OrdinalIgnoreCase),
            (DeviceDebSortField.State, true) => seq.OrderByDescending(r => (int)r.StateCategory).ThenBy(r => r.NameText, StringComparer.OrdinalIgnoreCase),
            (_, true) => seq.OrderByDescending(r => r.NameText, StringComparer.OrdinalIgnoreCase),
            _ => seq.OrderBy(r => r.NameText, StringComparer.OrdinalIgnoreCase),
        };

        _rows.ReplaceAll(seq.ToList(), skipIfSame: false);
        OnPropertyChanged(nameof(SummaryText));
    }

    private Afc2BootstrapOptions? TryBuildSshOptions(out string? error)
    {
        error = null;
        if (!int.TryParse(_portText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
            || port is <= 0 or > 65535)
        {
            error = Strings.Device_Error_InvalidPort;
            return null;
        }

        var manual = _manualHost.Trim();
        var dev = _selectedDevice;
        if (manual.Length == 0 && dev is null)
        {
            error = Strings.Device_Empty_NoDeviceHint;
            return null;
        }

        return new Afc2BootstrapOptions(
            Udid: manual.Length == 0 ? dev!.Udid : string.Empty,
            ExpectedProductType: manual.Length == 0 ? dev!.ProductType : string.Empty,
            ExpectedProductVersion: manual.Length == 0 ? dev!.ProductVersion : string.Empty,
            Port: port,
            Username: string.IsNullOrWhiteSpace(_username) ? "root" : _username.Trim(),
            Password: _password,
            ManualHost: manual.Length > 0 ? manual : null);
    }

    private async Task<bool> VerifyDeviceStillMatchesAsync(Afc2BootstrapOptions opts, CancellationToken ct)
    {
        var list = await _deviceTools.ListDevicesAsync(ct).ConfigureAwait(false);
        var match = list.FirstOrDefault(d => string.Equals(d.Udid, opts.Udid, StringComparison.Ordinal));
        if (match is null) return false;
        if (!string.IsNullOrEmpty(opts.ExpectedProductType)
            && !string.Equals(match.ProductType, opts.ExpectedProductType, StringComparison.Ordinal))
            return false;
        if (!string.IsNullOrEmpty(opts.ExpectedProductVersion)
            && !string.Equals(match.ProductVersion, opts.ExpectedProductVersion, StringComparison.Ordinal))
            return false;
        return true;
    }

    private SemaphoreSlim GetGate(string key)
    {
        lock (_gateLock)
        {
            if (!_deviceGates.TryGetValue(key, out var gate))
            {
                gate = new SemaphoreSlim(1, 1);
                _deviceGates[key] = gate;
            }
            return gate;
        }
    }

    private static string GetTargetKey(Afc2BootstrapOptions opts)
        => string.IsNullOrWhiteSpace(opts.ManualHost) ? opts.Udid : $"{opts.ManualHost.Trim()}:{opts.Port}";

    private void SetErrorState(string message, string? expectedTargetKey = null, int? expectedLoadGen = null)
    {
        void Apply()
        {
            if (expectedTargetKey is not null && expectedLoadGen is not null && !IsCurrentLoadGen(expectedTargetKey, expectedLoadGen.Value))
                return;
            if (expectedTargetKey is not null)
            {
                var currentKey = GetCurrentTargetKeyOrNull();
                if (!string.Equals(currentKey, expectedTargetKey, StringComparison.Ordinal))
                    return;
            }
            _errorMessage = message;
            NotifyStateChanged();
            _setStatus(message);
        }

        if (Application.Current?.Dispatcher is { } disp && !disp.CheckAccess())
        {
            if (disp.HasShutdownStarted || disp.HasShutdownFinished) return;
            disp.BeginInvoke(Apply);
        }
        else
        {
            Apply();
        }
    }

    private void SetStatusSafe(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        if (Application.Current?.Dispatcher is { } disp && !disp.CheckAccess())
        {
            if (disp.HasShutdownStarted || disp.HasShutdownFinished) return;
            disp.BeginInvoke(() => _setStatus(message));
        }
        else
        {
            _setStatus(message);
        }
    }

    private bool IsCurrentLoadGen(string targetKey, int loadGen)
    {
        lock (_gateLock)
            return _targetLoadGen.TryGetValue(targetKey, out var current) && current == loadGen;
    }

    private void NotifyStateChanged()
    {
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(ErrorMessage));
        OnPropertyChanged(nameof(EmptyStateVisibility));
        OnPropertyChanged(nameof(GridVisibility));
        OnPropertyChanged(nameof(EmptyStateTitle));
        OnPropertyChanged(nameof(EmptyStateHint));
        OnPropertyChanged(nameof(ShowBootstrapButton));
        OnPropertyChanged(nameof(SummaryText));
    }

    private Dictionary<string, string> BuildLibraryVersionMap(IReadOnlyList<LibraryPoolEntry> pool, bool verifyFilesOnDisk)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in pool)
        {
            if (verifyFilesOnDisk &&
                (string.IsNullOrWhiteSpace(entry.RelativePath)
                 || !PoolStore.TryResolveConfinedUnder(_poolDirectory, entry.RelativePath, out var full)
                 || !File.Exists(full)))
            {
                continue;
            }
            if (!map.TryGetValue(entry.PackageId, out var existing) || CompareVersions(entry.Version, existing) > 0)
                map[entry.PackageId] = entry.Version;
        }
        return map;
    }

    private static (DeviceLibraryMatchKind, string?) CompareWithLibrary(
        string packageId,
        string deviceVersion,
        IReadOnlyDictionary<string, string> libraryMap)
    {
        if (!libraryMap.TryGetValue(packageId, out var libVersion))
            return (DeviceLibraryMatchKind.None, null);
        var cmp = CompareVersions(libVersion, deviceVersion);
        if (cmp == 0) return (DeviceLibraryMatchKind.SameVersion, libVersion);
        return cmp > 0
            ? (DeviceLibraryMatchKind.LibraryNewer, libVersion)
            : (DeviceLibraryMatchKind.DeviceNewer, libVersion);
    }

    private static int CompareVersions(string left, string right)
    {
        if (DebianVersion.TryParse(left, out var l) && DebianVersion.TryParse(right, out var r))
            return l.CompareTo(r);
        return string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
    }

    private static Task RunOnUiAsync(Action action)
    {
        if (Application.Current?.Dispatcher is { } disp && !disp.CheckAccess())
            return disp.InvokeAsync(action).Task;
        action();
        return Task.CompletedTask;
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch { }
    }

    private void BeginOperation()
    {
        Interlocked.Increment(ref _activeOps);
        UpdateBusyOnUi();
    }

    private void EndOperation()
    {
        var remain = Interlocked.Decrement(ref _activeOps);
        if (remain < 0)
            Interlocked.Exchange(ref _activeOps, 0);
        UpdateBusyOnUi();
    }

    private void UpdateBusyOnUi()
    {
        var busy = Volatile.Read(ref _activeOps) > 0;
        void Apply() => IsBusy = busy;
        if (Application.Current?.Dispatcher is { } disp && !disp.CheckAccess())
            disp.BeginInvoke(Apply);
        else
            Apply();
    }

    private void SwitchVisibleTargetFromCache()
    {
        SelectedRows.Clear();
        _selectedRow = null;
        OnPropertyChanged(nameof(SelectedRow));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanExportSelected));

        var key = GetCurrentTargetKeyOrNull();
        if (key is not null && _packageCache.TryGetValue(key, out var cached))
        {
            _allStatusMap.Clear();
            foreach (var kv in cached.StatusMap)
                _allStatusMap[kv.Key] = kv.Value;

            _allRows.Clear();
            _allRows.AddRange(cached.Items);
            _loadedTargetKey = key;
            _hasLoadedOnce = cached.HasLoadedOnce;
            _errorMessage = cached.ErrorMessage;
            RefreshLibraryMarkers();
            NotifyStateChanged();
            RebuildFilteredRows();
            return;
        }

        ClearLoadedPackagesCore();
        NotifyStateChanged();
    }

    private void ClearLoadedPackagesCore()
    {
        _allStatusMap.Clear();
        _allRows.Clear();
        _rows.ReplaceAll([], skipIfSame: false);
        SelectedRows.Clear();
        _selectedRow = null;
        _loadedTargetKey = null;
        _hasLoadedOnce = false;
        _errorMessage = null;
        OnPropertyChanged(nameof(SelectedRow));
        OnPropertyChanged(nameof(HasSelection));
        OnPropertyChanged(nameof(CanExportSelected));
        OnPropertyChanged(nameof(SummaryText));
    }

    private string? GetCurrentTargetKeyOrNull()
    {
        var opts = TryBuildSshOptions(out _);
        return opts is null ? null : GetTargetKey(opts);
    }

    private bool TargetsMatchLoadedContext(string currentTargetKey, IReadOnlyList<DeviceDebRowItem> targets)
    {
        if (string.IsNullOrEmpty(_loadedTargetKey) || !string.Equals(_loadedTargetKey, currentTargetKey, StringComparison.Ordinal))
            return false;
        foreach (var row in targets)
        {
            if (!string.IsNullOrEmpty(row.SourceTargetKey)
                && !string.Equals(row.SourceTargetKey, currentTargetKey, StringComparison.Ordinal))
            {
                return false;
            }
        }
        return true;
    }

    private static string? ExtractHeaderValue(string rawStanza, string fieldName)
    {
        var lines = rawStanza.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        string? value = null;
        var capturing = false;
        foreach (var line in lines)
        {
            if (capturing)
            {
                if (line.Length > 0 && line[0] is ' ' or '\t')
                {
                    value = string.IsNullOrEmpty(value) ? line.Trim() : $"{value} {line.Trim()}";
                    continue;
                }
                break;
            }

            if (line.Length == 0 || line[0] is ' ' or '\t')
                continue;
            var colon = line.IndexOf(':');
            if (colon > 0 && string.Equals(line[..colon].Trim(), fieldName, StringComparison.OrdinalIgnoreCase))
            {
                value = line[(colon + 1)..].Trim();
                capturing = true;
            }
        }
        return value;
    }

    private static void CancelCtsOnThreadPool(CancellationTokenSource? cts)
    {
        if (cts is null) return;
        _ = Task.Run(() =>
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
        });
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        List<CancellationTokenSource> toCancel;
        lock (_gateLock)
        {
            toCancel = [.. _loadCtsByTarget.Values];
            _loadCtsByTarget.Clear();
            // 不销毁可能仍被在途任务持有的 SemaphoreSlim，避免 finally 中的 Release() 抛 ObjectDisposedException
        }
        foreach (var cts in toCancel)
            CancelCtsOnThreadPool(cts);
    }
}

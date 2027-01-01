using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Threading;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.Resources;
using IdeviceShared;

namespace CyDownloadRefresh.ViewModels;

internal enum CyWorkspaceTab
{
    Browse,
    Library,
    Device,
}

internal sealed class TargetPresetOption
{
    public TargetPresetOption(string label, TargetProfile? profile, bool isCustom = false, bool isAuto = false)
    {
        Label = label;
        Profile = profile;
        IsCustom = isCustom;
        IsAuto = isAuto;
    }

    public string Label { get; }
    public TargetProfile? Profile { get; }
    public bool IsCustom { get; }
    public bool IsAuto { get; }

    public override string ToString() => Label;
}

internal sealed class CyDownloadMainViewModel : ObservableObject, IDisposable
{
    private const int MaxUiLogEntries = 2000;

    private readonly ArchiveDatabase _database;
    private readonly PackageRepository _repository;
    private readonly LibraryStore _libraryStore;
    private readonly FileLog _log;
    private readonly IUiTimer _timer;
    private readonly string _settingsPath;
    private readonly ConcurrentQueue<LogEntry> _pendingLogs = new();
    private readonly DispatcherTimer _logTimer;

    private AppSettings _settings;
    private IDisposable? _settingsSaveDebounce;
    private bool _settingsDirty;
    private CyWorkspaceTab _activeTab = CyWorkspaceTab.Browse;
    private string _statusText = "";
    private TargetPresetOption? _selectedTargetPreset;
    private int _disposed;

    public CyDownloadMainViewModel(
        ArchiveDatabase database,
        PackageRepository repository,
        AppSettings settings,
        FileLog log,
        IUiTimer? timer = null,
        string? settingsPath = null)
    {
        _database = database;
        _repository = repository;
        _libraryStore = new LibraryStore(database, log);
        _settings = settings;
        _log = log;
        _timer = timer ?? new DispatcherUiTimer();
        _settingsPath = string.IsNullOrWhiteSpace(settingsPath) ? AppPaths.SettingsPath : settingsPath;
        _statusText = Strings.Main_Status_Ready;

        Browse = new BrowseViewModel(_database, _repository, _libraryStore, _log, _timer, () => _settings, SetStatus, update => UpdateSettings(update(_settings)));
        Library = new LibraryViewModel(
            _repository,
            _libraryStore,
            AppPaths.ArchiveDirectory,
            AppPaths.PoolDirectory,
            _log,
            _timer,
            () => _settings,
            update => UpdateSettings(update(_settings)),
            SetStatus,
            BroadcastLibraryMarkersAsync);
        Device = new DeviceDebViewModel(
            _libraryStore,
            AppPaths.PoolDirectory,
            _log,
            () => Library.RawExistingPool,
            async () =>
            {
                await Library.ReloadAsync().ConfigureAwait(false);
                await BroadcastLibraryMarkersAsync().ConfigureAwait(false);
            },
            SetStatus);

        Queue = new DownloadQueueViewModel(
            _repository,
            _libraryStore,
            AppPaths.PoolDirectory,
            _log,
            () => _settings,
            SetStatus,
            async () =>
            {
                await Library.ReloadAsync().ConfigureAwait(false);
                await BroadcastLibraryMarkersAsync().ConfigureAwait(false);
            },
            (groupName, packageIds) => Library.AddPackagesToGroupAsync(groupName, packageIds));

        Queue.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(DownloadQueueViewModel.QueueTabLabel))
                OnPropertyChanged(nameof(QueueTabLabel));
        };

        _log.EntryLogged += entry => _pendingLogs.Enqueue(entry);
        _logTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(50),
        };
        _logTimer.Tick += (_, _) => FlushPendingLogs();
        _logTimer.Start();

        BuildTargetPresets();
    }

    public BrowseViewModel Browse { get; }
    public LibraryViewModel Library { get; }
    public DeviceDebViewModel Device { get; }
    public DownloadQueueViewModel Queue { get; }
    public PackageRepository Repository => _repository;
    public LibraryStore LibraryStore => _libraryStore;
    public FileLog Log => _log;

    public ObservableCollection<LogEntry> Logs { get; } = [];
    public ObservableCollection<TargetPresetOption> TargetPresets { get; } = [];

    public AppSettings Settings => _settings;

    public CyWorkspaceTab ActiveTab
    {
        get => _activeTab;
        set
        {
            if (!SetProperty(ref _activeTab, value)) return;
            OnPropertyChanged(nameof(IsBrowseTab));
            OnPropertyChanged(nameof(IsLibraryTab));
            OnPropertyChanged(nameof(IsDeviceTab));
            OnPropertyChanged(nameof(BrowseVisibility));
            OnPropertyChanged(nameof(LibraryVisibility));
            OnPropertyChanged(nameof(DeviceVisibility));
        }
    }

    public bool IsBrowseTab
    {
        get => _activeTab == CyWorkspaceTab.Browse;
        set { if (value) ActiveTab = CyWorkspaceTab.Browse; }
    }

    public bool IsLibraryTab
    {
        get => _activeTab == CyWorkspaceTab.Library;
        set { if (value) ActiveTab = CyWorkspaceTab.Library; }
    }

    public bool IsDeviceTab
    {
        get => _activeTab == CyWorkspaceTab.Device;
        set { if (value) ActiveTab = CyWorkspaceTab.Device; }
    }

    public Visibility BrowseVisibility => IsBrowseTab ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LibraryVisibility => IsLibraryTab ? Visibility.Visible : Visibility.Collapsed;
    public Visibility DeviceVisibility => IsDeviceTab ? Visibility.Visible : Visibility.Collapsed;

    public bool IsQueueCollapsed
    {
        get => _settings.QueueCollapsed;
        set
        {
            if (_settings.QueueCollapsed == value) return;
            UpdateSettings(_settings with { QueueCollapsed = value });
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsQueueExpanded));
            OnPropertyChanged(nameof(RightQueueVisibility));
            OnPropertyChanged(nameof(CollapsedQueueRailVisibility));
        }
    }

    public bool IsQueueExpanded => !IsQueueCollapsed;
    public Visibility RightQueueVisibility => IsQueueCollapsed ? Visibility.Collapsed : Visibility.Visible;
    public Visibility CollapsedQueueRailVisibility => IsQueueCollapsed ? Visibility.Visible : Visibility.Collapsed;

    public string QueueTabLabel => Queue.QueueTabLabel;

    public void EnsureQueueVisible()
    {
        ActiveTab = CyWorkspaceTab.Browse;
        IsQueueCollapsed = false;
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    public bool IsLogHidden
    {
        get => _settings.LogHidden;
        set
        {
            if (_settings.LogHidden == value) return;
            UpdateSettings(_settings with { LogHidden = value });
            OnPropertyChanged();
            OnPropertyChanged(nameof(LogPanelVisibility));
        }
    }

    public Visibility LogPanelVisibility => IsLogHidden ? Visibility.Collapsed : Visibility.Visible;

    public event Action? CustomTargetRequested;

    public TargetPresetOption? SelectedTargetPreset
    {
        get => _selectedTargetPreset;
        set
        {
            if (!SetProperty(ref _selectedTargetPreset, value) || value is null) return;
            if (value.IsAuto)
            {
                if (!_settings.AutoTargetEnabled)
                {
                    UpdateSettings(_settings with { AutoTargetEnabled = true });
                    _log.Info("切换目标环境：自动（按包兼容性自动拼装）");
                }
                return;
            }
            if (value.IsCustom)
            {
                CustomTargetRequested?.Invoke();
                return;
            }
            if (value.Profile is null) return;
            UpdateSettings(_settings with
            {
                AutoTargetEnabled = false,
                Target = TargetSettings.FromProfile(value.Profile),
            });
            OnPropertyChanged(nameof(TargetSummaryText));
            _log.Info($"切换目标环境：{value.Profile.Describe()}");
        }
    }

    public string TargetSummaryText => _settings.AutoTargetEnabled
        ? Strings.Target_AutoSummary
        : _settings.TargetProfile.Describe();

    public async Task InitializeAsync()
    {
        await Library.ReloadAsync();
        await Browse.LoadSourcesAsync();
    }

    public void UpdateSettings(AppSettings updated, bool reloadSources = false)
    {
        var normalized = updated.Normalize();
        var showDisabledChanged = normalized.ShowDisabledSources != _settings.ShowDisabledSources;
        _settings = normalized;
        ScheduleSettingsSave();
        SyncTargetPresetSelection();
        OnPropertyChanged(nameof(Settings));
        OnPropertyChanged(nameof(TargetSummaryText));
        OnPropertyChanged(nameof(IsLogHidden));
        OnPropertyChanged(nameof(LogPanelVisibility));
        OnPropertyChanged(nameof(IsQueueCollapsed));
        OnPropertyChanged(nameof(IsQueueExpanded));
        OnPropertyChanged(nameof(RightQueueVisibility));
        OnPropertyChanged(nameof(CollapsedQueueRailVisibility));

        if (reloadSources || showDisabledChanged)
            SafeFireAndForget.Run(() => Browse.LoadSourcesAsync(), "ReloadSourcesAfterSettings", _log, SetStatus);
    }

    private void ScheduleSettingsSave()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _settingsDirty = true;
        _settingsSaveDebounce?.Dispose();
        _settingsSaveDebounce = _timer.ScheduleOnce(TimeSpan.FromMilliseconds(350), FlushSettingsSaveAsync);
    }

    private void FlushSettingsSaveAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || !_settingsDirty) return;
        var snapshot = _settings;
        _settingsDirty = false;
        SafeFireAndForget.Run(() => Task.Run(() => SaveSettingsCore(snapshot)), "SaveSettings", _log, SetStatus);
    }

    internal void FlushPendingSettingsSave(AppSettings? overrideSettings = null)
    {
        _settingsSaveDebounce?.Dispose();
        _settingsSaveDebounce = null;
        if (overrideSettings is not null)
        {
            _settings = overrideSettings.Normalize();
            _settingsDirty = true;
        }
        if (!_settingsDirty) return;
        _settingsDirty = false;
        SaveSettingsCore(_settings);
    }

    private void SaveSettingsCore(AppSettings snapshot)
    {
        if (!SettingsStore.Save(snapshot, _settingsPath, out var error) && !string.IsNullOrWhiteSpace(error))
            _log.Error($"保存设置失败：{error}");
    }

    public void RefreshThemeAppearance()
    {
        Browse.RefreshThemeAppearance();
        Library.RefreshThemeAppearance();
    }

    public void RefreshLocalized()
    {
        BuildTargetPresets();
        Browse.RefreshLocalized();
        Library.RefreshLocalized();
        Device.RefreshLocalized();
        Queue.RefreshLocalized();
        OnPropertyChanged(nameof(QueueTabLabel));
    }

    private Task BroadcastLibraryMarkersAsync()
    {
        void Apply()
        {
            Browse.RefreshCachedMarkers(Library.GetCachedPairs());
            Device.RefreshLibraryMarkers();
        }

        if (Application.Current?.Dispatcher is { } d && !d.CheckAccess())
        {
            if (d.HasShutdownStarted || d.HasShutdownFinished)
                return Task.CompletedTask;
            return d.InvokeAsync(Apply).Task;
        }
        Apply();
        return Task.CompletedTask;
    }

    public void ClearLogs() => Logs.Clear();

    public void SetStatus(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        if (Application.Current?.Dispatcher is { } d && !d.CheckAccess())
        {
            if (d.HasShutdownStarted || d.HasShutdownFinished) return;
            try
            {
                d.BeginInvoke(() => StatusText = text);
            }
            catch (OperationCanceledException) { /* best-effort: selection reload canceled */ }
            catch (InvalidOperationException) { /* best-effort: collection snapshot changed concurrently */ }
        }
        else
        {
            StatusText = text;
        }
    }

    private void BuildTargetPresets()
    {
        TargetPresets.Clear();
        TargetPresets.Add(new TargetPresetOption(Strings.Target_AutoLabel, null, isAuto: true));
        foreach (var preset in BuiltInTargets.All())
            TargetPresets.Add(new TargetPresetOption($"{preset.Name}", preset));
        TargetPresets.Add(new TargetPresetOption(Strings.Target_CustomLabel, null, isCustom: true));
        SyncTargetPresetSelection();
    }

    internal void SyncTargetPresetSelection()
    {
        if (_settings.AutoTargetEnabled)
        {
            _selectedTargetPreset = TargetPresets.FirstOrDefault(p => p.IsAuto);
        }
        else
        {
            var matched = BuiltInTargets.Match(_settings.TargetProfile);
            _selectedTargetPreset = matched is not null
                ? TargetPresets.FirstOrDefault(p => p.Profile == matched)
                : TargetPresets.LastOrDefault();
        }
        OnPropertyChanged(nameof(SelectedTargetPreset));
    }

    private void FlushPendingLogs()
    {
        if (_pendingLogs.IsEmpty) return;
        var batch = 0;
        while (batch < 100 && _pendingLogs.TryDequeue(out var entry))
        {
            Logs.Add(entry);
            batch++;
        }

        while (Logs.Count > MaxUiLogEntries)
            Logs.RemoveAt(0);
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        FlushPendingSettingsSave();
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _settingsSaveDebounce?.Dispose();
        _logTimer.Stop();
        Browse.Dispose();
        Library.Dispose();
        Device.Dispose();
        Queue.Dispose();
    }
}

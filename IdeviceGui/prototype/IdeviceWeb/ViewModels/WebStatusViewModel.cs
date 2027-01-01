using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Windows;
using IdeviceWeb.Configuration;
using IdeviceWeb.Infrastructure;
using IdeviceWeb.Resources;
using IdeviceWeb.Security;
using IdeviceWeb.Web;

namespace IdeviceWeb.ViewModels;

internal sealed class WebStatusViewModel : INotifyPropertyChanged
{
    private const int MaxLogEntries = 200;

    private readonly KestrelServerHost _server;
    private readonly LanSecurityService _security;
    private readonly string _settingsPath;
    private readonly Action<string>? _fileLog;
    private readonly Action<IReadOnlyList<string>>? _fileLogBatch;
    private readonly Channel<string> _logChannel = Channel.CreateBounded<string>(
        new BoundedChannelOptions(2048)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropOldest
        });
    private readonly Task _logDrainTask;
    private readonly Lock _persistLock = new();
    private WebSettings? _pendingSettings;
    private bool _isDrainingSettings;
    private Task _persistTask = Task.CompletedTask;
    private CancellationTokenSource? _restartDebounceCts;
    private int _isShuttingDown;
    private bool _restartPending;

    private WebSettings _settings;
    private LanInterfaceInfo? _selectedInterface;
    private bool _suppressInterfacePersist;
    private string _httpPortText;
    private string _httpsPortText;
    private bool _isRunning;
    private bool _isBusy;
    private string _navigationUrl = string.Empty;
    private string _feedbackMessage = string.Empty;
    private bool _needsFirewallRule;
    private bool _isFirewallBusy;
    private string _firewallWarningText = string.Empty;

    public WebStatusViewModel(
        WebSettings initialSettings,
        string settingsPath,
        KestrelServerHost server,
        LanSecurityService security,
        Action<string>? fileLog = null,
        Action<IReadOnlyList<string>>? fileLogBatch = null)
    {
        _settings = initialSettings ?? throw new ArgumentNullException(nameof(initialSettings));
        _settingsPath = settingsPath ?? throw new ArgumentNullException(nameof(settingsPath));
        _server = server ?? throw new ArgumentNullException(nameof(server));
        _security = security ?? throw new ArgumentNullException(nameof(security));
        _fileLog = fileLog;
        _fileLogBatch = fileLogBatch;

        _httpPortText = initialSettings.HttpPort.ToString();
        _httpsPortText = initialSettings.HttpsPort.ToString();
        _logDrainTask = Task.Run(DrainLogsAsync);
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;

        RefreshInterfaces();
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is not null && !dispatcher.CheckAccess())
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished)
                return;
            try { _ = dispatcher.BeginInvoke(RefreshInterfaces); } catch { /* best-effort: dispatcher shutting down during UI notification */ }
            return;
        }
        RefreshInterfaces();
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<LanInterfaceInfo> Interfaces { get; } = [];
    public ObservableCollection<string> Logs { get; } = [];

    public LanInterfaceInfo? SelectedInterface
    {
        get => _selectedInterface;
        set
        {
            if (Equals(_selectedInterface, value)) return;
            _selectedInterface = value;
            OnPropertyChanged();
            UpdateNavigationUrl();
            if (_suppressInterfacePersist)
                return;

            _settings = _settings with { PreferredInterfaceIp = value?.IpAddress };
            PersistSettingsSafe();
        }
    }

    public string HttpPortText
    {
        get => _httpPortText;
        set
        {
            if (string.Equals(_httpPortText, value, StringComparison.Ordinal)) return;
            _httpPortText = value;
            OnPropertyChanged();
        }
    }

    public string HttpsPortText
    {
        get => _httpsPortText;
        set
        {
            if (string.Equals(_httpsPortText, value, StringComparison.Ordinal)) return;
            _httpsPortText = value;
            OnPropertyChanged();
        }
    }

    public bool EnableLibrary
    {
        get => _settings.EnableLibrary;
        set
        {
            if (_settings.EnableLibrary == value) return;
            var otaCleared = !value && _settings.EnableOta;
            _settings = otaCleared
                ? _settings with { EnableLibrary = false, EnableOta = false }
                : _settings with { EnableLibrary = value };
            OnPropertyChanged();
            if (otaCleared)
                OnPropertyChanged(nameof(EnableOta));
            PersistSettingsSafe();
            ScheduleRestartIfRunning();
        }
    }

    public bool EnableRepo
    {
        get => _settings.EnableRepo;
        set
        {
            if (_settings.EnableRepo == value) return;
            _settings = _settings with { EnableRepo = value };
            OnPropertyChanged();
            PersistSettingsSafe();
            ScheduleRestartIfRunning();
        }
    }

    public bool EnableOta
    {
        get => _settings.EnableOta;
        set
        {
            if (_settings.EnableOta == value) return;
            _settings = _settings with { EnableOta = value };
            OnPropertyChanged();
            PersistSettingsSafe();
            ScheduleRestartIfRunning();
        }
    }

    public bool EnableRemote
    {
        get => _settings.EnableRemote;
        set
        {
            if (_settings.EnableRemote == value) return;
            _settings = _settings with { EnableRemote = value };
            OnPropertyChanged();
            PersistSettingsSafe();
            ScheduleRestartIfRunning();
        }
    }

    public bool RequirePinForRead
    {
        get => _settings.RequirePinForRead;
        set
        {
            if (_settings.RequirePinForRead == value) return;
            _settings = _settings with { RequirePinForRead = value };
            OnPropertyChanged();
            PersistSettingsSafe();
            ScheduleRestartIfRunning();
        }
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            if (_isRunning == value) return;
            _isRunning = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(ToggleButtonText));
            UpdateNavigationUrl();
        }
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (_isBusy == value) return;
            _isBusy = value;
            OnPropertyChanged();
        }
    }

    public string StatusText => IsRunning
        ? Strings.Format(nameof(Strings.Main_Status_RunningFormat), NavigationUrl)
        : Strings.Main_Status_Stopped;

    public string ToggleButtonText => IsRunning ? Strings.Main_Action_Stop : Strings.Main_Action_Start;

    public string NavigationUrl
    {
        get => _navigationUrl;
        private set
        {
            if (string.Equals(_navigationUrl, value, StringComparison.Ordinal)) return;
            _navigationUrl = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusText));
        }
    }

    public string PinCode => _security.CurrentPin;

    public string FeedbackMessage
    {
        get => _feedbackMessage;
        private set
        {
            if (string.Equals(_feedbackMessage, value, StringComparison.Ordinal)) return;
            _feedbackMessage = value;
            OnPropertyChanged();
        }
    }

    public bool NeedsFirewallRule
    {
        get => _needsFirewallRule;
        private set
        {
            if (_needsFirewallRule == value) return;
            _needsFirewallRule = value;
            OnPropertyChanged();
        }
    }

    public bool IsFirewallBusy
    {
        get => _isFirewallBusy;
        private set
        {
            if (_isFirewallBusy == value) return;
            _isFirewallBusy = value;
            OnPropertyChanged();
        }
    }

    public string FirewallWarningText
    {
        get => _firewallWarningText;
        private set
        {
            if (string.Equals(_firewallWarningText, value, StringComparison.Ordinal)) return;
            _firewallWarningText = value;
            OnPropertyChanged();
        }
    }

    public void RefreshInterfaces()
    {
        var previousIp = SelectedInterface?.IpAddress ?? _settings.PreferredInterfaceIp;
        // R2 P2-1：WPF ComboBox TwoWay 绑定会在 Reset 时把 SelectedInterface 回写 null；
        // 清理、填充与自动选回必须整体处于抑制窗口内，避免 PreferredInterfaceIp 被清空落盘。
        _suppressInterfacePersist = true;
        try
        {
            Interfaces.Clear();

            foreach (var item in LanNetworkDetector.GetAvailableLanInterfaces())
                Interfaces.Add(item);

            if (Interfaces.Count == 0)
                Interfaces.Add(new LanInterfaceInfo("Loopback", IPAddress.Loopback.ToString(), false));

            // 自动刷新/回退选择网卡只更新界面选中项，不覆盖用户持久化的首选网卡。
            SelectedInterface = Interfaces.FirstOrDefault(i => string.Equals(i.IpAddress, previousIp, StringComparison.Ordinal))
                                ?? Interfaces[0];
        }
        finally
        {
            _suppressInterfacePersist = false;
        }

        if (IsRunning
            && !string.Equals(_server.ActiveLanIp, IPAddress.Loopback.ToString(), StringComparison.Ordinal)
            && !Interfaces.Any(i => string.Equals(i.IpAddress, _server.ActiveLanIp, StringComparison.Ordinal)))
        {
            FeedbackMessage = Strings.Main_InterfaceStaleWarning;
        }
    }

    public async Task<bool> ToggleServerAsync()
    {
        if (IsBusy) return IsRunning;
        IsBusy = true;
        try
        {
            if (IsRunning)
            {
                await _server.StopAsync().ConfigureAwait(true);
                IsRunning = false;
                NeedsFirewallRule = false;
                FirewallWarningText = string.Empty;
                FeedbackMessage = string.Empty;
                return true;
            }

            return await StartServerCoreAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            var errMsg = Strings.Format(nameof(Strings.Main_ServerStartFailedFormat), ex.Message);
            FeedbackMessage = errMsg;
            AppendLog($"[Web] {errMsg}");
            return false;
        }
        finally
        {
            IsBusy = false;
            TriggerPendingRestartIfNeeded();
        }
    }

    private bool TryParsePorts(out int httpPort, out int httpsPort)
    {
        if (!int.TryParse(HttpPortText.Trim(), out httpPort)
            || !int.TryParse(HttpsPortText.Trim(), out httpsPort)
            || !PortConflictResolver.IsValidPort(httpPort)
            || !PortConflictResolver.IsValidPort(httpsPort)
            || httpPort == httpsPort)
        {
            httpPort = 0;
            httpsPort = 0;
            return false;
        }
        return true;
    }

    private async Task<bool> StartServerCoreAsync()
    {
        if (!TryParsePorts(out var httpPort, out var httpsPort))
        {
            FeedbackMessage = Strings.Main_PortInvalid;
            AppendLog($"[Web] {FeedbackMessage}");
            return false;
        }

        var effectiveOta = _settings.EnableLibrary && _settings.EnableOta;
        var targetSettings = _settings with
        {
            HttpPort = httpPort,
            HttpsPort = httpsPort,
            EnableOta = effectiveOta,
            PreferredInterfaceIp = SelectedInterface?.IpAddress
        };

        var lanIp = SelectedInterface?.IpAddress ?? IPAddress.Loopback.ToString();
        var result = await _server.StartAsync(targetSettings, lanIp).ConfigureAwait(true);
        if (!result.Ok)
        {
            var errMsg = Strings.Format(nameof(Strings.Main_ServerStartFailedFormat), result.ErrorMessage ?? "unknown");
            FeedbackMessage = errMsg;
            AppendLog($"[Web] {errMsg}");
            return false;
        }

        _settings = targetSettings with
        {
            HttpPort = result.HttpPort,
            HttpsPort = result.HttpsPort
        };
        HttpPortText = result.HttpPort.ToString();
        HttpsPortText = result.HttpsPort.ToString();
        PersistSettingsSafe();

        IsRunning = true;
        UpdateNavigationUrl();

        if (result.HttpPortChanged)
            FeedbackMessage = Strings.Format(nameof(Strings.Main_PortConflictAutoFormat), httpPort, result.HttpPort);
        else if (result.HttpsPortChanged)
            FeedbackMessage = Strings.Format(nameof(Strings.Main_PortConflictAutoFormat), httpsPort, result.HttpsPort);
        else
            FeedbackMessage = string.Empty;

        _ = RefreshFirewallStatusAsync();
        return true;
    }

    private void ScheduleRestartIfRunning()
    {
        if (Volatile.Read(ref _isShuttingDown) != 0) return;
        if (IsBusy)
        {
            _restartPending = true;
            return;
        }
        if (!IsRunning) return;
        var cts = new CancellationTokenSource();
        var prev = Interlocked.Exchange(ref _restartDebounceCts, cts);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { /* best-effort cancel */ }
            prev.Dispose();
        }
        _ = DebouncedRestartAsync(cts.Token);
    }

    private void CancelAndDisposeRestartDebounce()
    {
        var prev = Interlocked.Exchange(ref _restartDebounceCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { /* best-effort cancel */ }
            prev.Dispose();
        }
    }

    private async Task DebouncedRestartAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(150, ct).ConfigureAwait(true);
            await RestartIfRunningAsync().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer toggle change.
        }
    }

    private async Task RestartIfRunningAsync()
    {
        if (!IsRunning || Volatile.Read(ref _isShuttingDown) != 0) return;
        if (IsBusy)
        {
            _restartPending = true;
            return;
        }

        if (!TryParsePorts(out _, out _))
        {
            FeedbackMessage = Strings.Main_PortInvalid;
            AppendLog($"[Web] {FeedbackMessage}");
            return;
        }

        IsBusy = true;
        try
        {
            if (!IsRunning || Volatile.Read(ref _isShuttingDown) != 0) return;
            await _server.StopAsync().ConfigureAwait(true);
            IsRunning = false;
            await StartServerCoreAsync().ConfigureAwait(true);
            if (IsRunning)
                AppendLog("[Web] Settings updated; server restarted automatically.");
        }
        finally
        {
            IsBusy = false;
            TriggerPendingRestartIfNeeded();
        }
    }

    private void TriggerPendingRestartIfNeeded()
    {
        if (!_restartPending) return;
        _restartPending = false;
        if (IsRunning)
            ScheduleRestartIfRunning();
    }

    public async Task RefreshFirewallStatusAsync()
    {
        if (!IsRunning)
        {
            NeedsFirewallRule = false;
            FirewallWarningText = string.Empty;
            return;
        }

        int? httpsPort = (_settings.EnableLibrary && _settings.EnableOta) ? _server.ActiveHttpsPort : null;
        var check = await FirewallHelper.CheckInboundRuleAsync(
            Environment.ProcessPath,
            _server.ActiveHttpPort,
            httpsPort).ConfigureAwait(true);

        if (!IsRunning)
        {
            NeedsFirewallRule = false;
            FirewallWarningText = string.Empty;
            return;
        }

        if (TryShouldAutoElevateFirewall(check))
        {
            if (FirewallHelper.IsProcessElevated())
            {
                var allowResult = await FirewallHelper.TryAddInboundRuleAsync(
                    Environment.ProcessPath,
                    _server.ActiveHttpPort,
                    httpsPort).ConfigureAwait(true);

                if (allowResult.Ok)
                {
                    NeedsFirewallRule = false;
                    FirewallWarningText = string.Empty;
                    AppendLog("[Firewall] Added Windows Firewall inbound Allow rule automatically (elevated).");
                    return;
                }
            }

            NeedsFirewallRule = true;
            FirewallWarningText = Strings.Main_Firewall_MissingRule;
            AppendLog("[Firewall] No inbound Allow rule found; LAN devices may be blocked by Windows Firewall.");
        }
    }

    internal bool TryShouldAutoElevateFirewall(FirewallCheckResult check)
    {
        if (!check.IsChecked)
        {
            NeedsFirewallRule = true;
            FirewallWarningText = Strings.Main_Firewall_CheckFailed;
            AppendLog($"[Firewall] Unable to inspect Windows Firewall ({check.Detail ?? "unknown"}); please confirm inbound rule manually.");
            return false;
        }

        if (!check.HasInboundRule)
            return true;

        NeedsFirewallRule = false;
        FirewallWarningText = string.Empty;
        return false;
    }

    public async Task AllowFirewallAsync()
    {
        if (IsFirewallBusy) return;
        IsFirewallBusy = true;
        try
        {
            var httpPort = IsRunning ? _server.ActiveHttpPort : _settings.HttpPort;
            int? httpsPort = (_settings.EnableLibrary && _settings.EnableOta)
                ? (IsRunning ? _server.ActiveHttpsPort : _settings.HttpsPort)
                : null;

            var result = await FirewallHelper.TryAddInboundRuleAsync(
                Environment.ProcessPath,
                httpPort,
                httpsPort).ConfigureAwait(true);

            if (result.Ok)
            {
                NeedsFirewallRule = false;
                FirewallWarningText = string.Empty;
                FeedbackMessage = Strings.Main_Firewall_AllowedFeedback;
                AppendLog("[Firewall] Added Windows Firewall inbound Allow rule.");
                return;
            }

            if (result.CancelledByUser)
            {
                FeedbackMessage = Strings.Main_Firewall_CancelledFeedback;
                AppendLog("[Firewall] User cancelled UAC elevation.");
                return;
            }

            var msg = Strings.Format(nameof(Strings.Main_Firewall_FailedFormat), result.ErrorMessage ?? "unknown");
            FeedbackMessage = msg;
            AppendLog($"[Firewall] {msg}");
        }
        finally
        {
            IsFirewallBusy = false;
        }
    }

    public void RefreshPin()
    {
        _security.RefreshPin();
        OnPropertyChanged(nameof(PinCode));
        AppendLog($"[Security] PIN refreshed.");
    }

    public void CopyNavigationUrl()
    {
        if (string.IsNullOrWhiteSpace(NavigationUrl)) return;
        try
        {
            Clipboard.SetText(NavigationUrl);
            FeedbackMessage = Strings.Main_CopiedFeedback;
        }
        catch (Exception ex)
        {
            FeedbackMessage = ex.Message;
        }
    }

    public void OpenNavigationUrl()
    {
        var url = NavigationUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        var dispatcher = Application.Current?.Dispatcher;
        _ = Task.Run(() =>
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                var msg = ex.Message;
                if (dispatcher is not null && !dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                    _ = dispatcher.BeginInvoke(() => FeedbackMessage = msg);
            }
        });
    }

    public void AppendLog(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        var line = $"[{DateTime.Now:HH:mm:ss}] {message}";
        if (!_logChannel.Writer.TryWrite(line))
            _fileLog?.Invoke(line);
    }

    public async Task FlushPendingLogsAsync()
    {
        Volatile.Write(ref _isShuttingDown, 1);
        CancelAndDisposeRestartDebounce();
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        _logChannel.Writer.TryComplete();
        try
        {
            await _logDrainTask.ConfigureAwait(false);
        }
        catch
        {
            // Best-effort log flush during shutdown.
        }
    }

    private async Task DrainLogsAsync()
    {
        var batch = new List<string>(64);
        while (await _logChannel.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (_logChannel.Reader.TryRead(out var line))
            {
                batch.Add(line);
                if (batch.Count >= 128)
                    break;
            }

            if (batch.Count == 0)
                continue;

            var snapshot = batch.ToArray();
            batch.Clear();

            if (_fileLogBatch is not null)
            {
                _fileLogBatch(snapshot);
            }
            else if (_fileLog is not null)
            {
                foreach (var entry in snapshot)
                    _fileLog(entry);
            }

            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher is null || dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished || Volatile.Read(ref _isShuttingDown) != 0)
                continue;

            if (dispatcher.CheckAccess())
            {
                AddLogBatch(snapshot);
            }
            else
            {
                try
                {
                    _ = dispatcher.BeginInvoke(() =>
                    {
                        if (Volatile.Read(ref _isShuttingDown) == 0)
                            AddLogBatch(snapshot);
                    });
                }
                catch
                {
                    // best-effort: dispatcher shutting down during log flush
                }
            }

            if (!_logChannel.Reader.Completion.IsCompleted)
                await Task.Delay(200).ConfigureAwait(false);
        }
    }

    private void AddLogBatch(IReadOnlyList<string> snapshot)
    {
        foreach (var line in snapshot)
            Logs.Add(line);
        while (Logs.Count > MaxLogEntries)
            Logs.RemoveAt(0);
    }

    private void UpdateNavigationUrl()
    {
        var ip = IsRunning && !string.IsNullOrWhiteSpace(_server.ActiveLanIp)
            ? _server.ActiveLanIp
            : SelectedInterface?.IpAddress ?? IPAddress.Loopback.ToString();
        var port = IsRunning ? _server.ActiveHttpPort : _settings.HttpPort;
        NavigationUrl = $"http://{ip}:{port}/";
    }

    public Task FlushPendingSettingsAsync()
    {
        lock (_persistLock)
        {
            return _persistTask;
        }
    }

    private void PersistSettingsSafe()
    {
        var snapshot = _settings;
        lock (_persistLock)
        {
            _pendingSettings = snapshot;
            if (_isDrainingSettings)
                return;

            _isDrainingSettings = true;
            _persistTask = Task.Run(DrainSettingsQueueAsync);
        }
    }

    private async Task DrainSettingsQueueAsync()
    {
        while (true)
        {
            WebSettings? next;
            lock (_persistLock)
            {
                next = _pendingSettings;
                _pendingSettings = null;
                if (next is null)
                {
                    _isDrainingSettings = false;
                    return;
                }
            }

            Exception? lastError = null;
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    WebSettingsStore.Save(_settingsPath, next);
                    lastError = null;
                    break;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    if (attempt < 3)
                        await Task.Delay(150).ConfigureAwait(false);
                }
            }

            if (lastError is not null)
            {
                var shouldStop = false;
                lock (_persistLock)
                {
                    // Preserve unsaved snapshot if no newer change arrived so subsequent saves retry.
                    _pendingSettings ??= next;
                    if (ReferenceEquals(_pendingSettings, next))
                    {
                        _isDrainingSettings = false;
                        shouldStop = true;
                    }
                }

                var msg = Strings.Format(nameof(Strings.Main_SettingsSaveFailedFormat), lastError.Message);
                AppendLog($"[Settings] Save failed: {lastError.Message}");
                var dispatcher = Application.Current?.Dispatcher;
                if (dispatcher is not null && !dispatcher.CheckAccess())
                {
                    if (!dispatcher.HasShutdownStarted && !dispatcher.HasShutdownFinished)
                    {
                        try { _ = dispatcher.BeginInvoke(() => FeedbackMessage = msg); } catch { /* best-effort: dispatcher shutting down during UI notification */ }
                    }
                }
                else
                {
                    FeedbackMessage = msg;
                }

                if (shouldStop)
                    return;
            }
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

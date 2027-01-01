using System.Collections.ObjectModel;
using System.IO;
using CyDownloadRefresh.Core.Diagnostics;
using CyDownloadRefresh.Core.Ssh;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.Resources;
using IdeviceShared;

namespace CyDownloadRefresh.ViewModels;

internal sealed record Afc2BootstrapInitialContext(
    string? PreferredUdid = null,
    string? ManualHost = null,
    string? PortText = null,
    string? Username = null,
    string? Password = null);

internal sealed class Afc2BootstrapViewModel : ObservableObject, IDisposable
{
    private readonly IDeviceToolRunner _deviceTools;
    private readonly Afc2BootstrapService _service;
    private readonly BidirectionalBootstrapService _bidirectionalService;
    private readonly ILogSink _log;
    private readonly IReadOnlyList<Afc2TargetPackage>? _targetPackages;
    private readonly bool _isAfc2Preset;
    private readonly Func<string, CancellationToken, Task<(IReadOnlyList<Afc2TargetPackage> Packages, string? Error)>>? _resolveOpenSshClosure;
    private string? _preferredUdid;
    private CancellationTokenSource? _runCts;
    private CancellationTokenSource? _probeCts;
    private int _probeGeneration;
    private int _isRefreshing;
    private int _disposed;

    private ConnectedIosDevice? _selectedDevice;
    private string _username = "root";
    private string _password = "alpine";
    private bool _useManualHost;
    private string _manualHost = string.Empty;
    private string _portText = "22";
    private Afc2InstallMode _installMode;
    private bool _runUiCache = true;
    private bool _autoRestart = true;
    private bool _isBusy;
    private bool _isProbingChannels;
    private DeviceChannelState? _detectedChannelState;
    private string _channelStatusText = string.Empty;
    private int _progressPercent;
    private bool _showingTrustPrompt;
    private string _statusText = Strings.Afc2_Status_Ready;

    public Afc2BootstrapViewModel(
        ILogSink? log = null,
        IDeviceToolRunner? deviceTools = null,
        ISshBootstrapSessionFactory? sshFactory = null)
        : this(
            log,
            deviceTools,
            sshFactory,
            targetPackages: null,
            isAfc2Preset: true,
            defaultRunUiCache: true,
            defaultAutoRestart: true,
            customTitle: null)
    {
    }

    public Afc2BootstrapViewModel(
        ILogSink? log,
        IDeviceToolRunner? deviceTools,
        ISshBootstrapSessionFactory? sshFactory,
        IReadOnlyList<Afc2TargetPackage>? targetPackages,
        bool isAfc2Preset,
        bool defaultRunUiCache,
        bool defaultAutoRestart,
        string? customTitle = null,
        Afc2BootstrapInitialContext? initialContext = null,
        Func<string, CancellationToken, Task<(IReadOnlyList<Afc2TargetPackage> Packages, string? Error)>>? resolveOpenSshClosure = null)
    {
        _log = log ?? NullLogSink.Instance;
        _deviceTools = deviceTools ?? new ProcessDeviceToolRunner();
        _service = new Afc2BootstrapService(
            _deviceTools,
            sshFactory ?? new SshNetBootstrapSessionFactory(),
            log: _log);
        _bidirectionalService = new BidirectionalBootstrapService(_deviceTools, _service, log: _log);
        _targetPackages = targetPackages is { Count: > 0 } ? targetPackages : null;
        _isAfc2Preset = isAfc2Preset;
        _resolveOpenSshClosure = resolveOpenSshClosure;
        _installMode = isAfc2Preset ? Afc2InstallMode.DpkgImmediate : Afc2InstallMode.AutoSmart;
        _runUiCache = defaultRunUiCache;
        _autoRestart = defaultAutoRestart;

        if (initialContext is not null)
        {
            _preferredUdid = string.IsNullOrWhiteSpace(initialContext.PreferredUdid) ? null : initialContext.PreferredUdid.Trim();
            if (!string.IsNullOrWhiteSpace(initialContext.Username))
                _username = initialContext.Username.Trim();
            if (initialContext.Password is not null)
                _password = initialContext.Password;
            if (!string.IsNullOrWhiteSpace(initialContext.PortText))
                _portText = initialContext.PortText.Trim();
            if (!string.IsNullOrWhiteSpace(initialContext.ManualHost))
            {
                _useManualHost = true;
                _manualHost = initialContext.ManualHost.Trim();
            }
        }

        WindowTitle = string.IsNullOrWhiteSpace(customTitle)
            ? (_isAfc2Preset ? Strings.Afc2_Title : Strings.DevicePush_Title)
            : customTitle;
        StartButtonText = _isAfc2Preset ? Strings.Afc2_Button_Start : Strings.DevicePush_Button_Start;
        if (_isAfc2Preset)
        {
            DescriptionText = Strings.Afc2_Description;
        }
        else
        {
            var effective = _targetPackages ?? [];
            var preview = string.Join(", ", effective.Take(5).Select(p => p.PackageId));
            if (effective.Count > 5)
                preview += $" … (+{effective.Count - 5})";
            DescriptionText = Strings.Format(nameof(Strings.DevicePush_DescriptionFormat), effective.Count, preview);
        }

        RefreshDevicesCommand = new AsyncRelayCommand(() => RefreshDevicesAsync(), () => !IsBusy);
        StartBootstrapCommand = new AsyncRelayCommand(() => StartBootstrapAsync(), CanStart);
        CancelCommand = new AsyncRelayCommand(() =>
        {
            CancelRunning();
            return Task.CompletedTask;
        }, () => IsBusy);
    }

    public string WindowTitle { get; }
    public string DescriptionText { get; }
    public string StartButtonText { get; }
    public bool IsAfc2Preset => _isAfc2Preset;
    public bool IsGenericPushMode => !_isAfc2Preset;

    public ObservableCollection<ConnectedIosDevice> Devices { get; } = [];
    public ObservableCollection<string> LogLines { get; } = [];

    public AsyncRelayCommand RefreshDevicesCommand { get; }
    public AsyncRelayCommand StartBootstrapCommand { get; }
    public AsyncRelayCommand CancelCommand { get; }

    public ConnectedIosDevice? SelectedDevice
    {
        get => _selectedDevice;
        set
        {
            if (SetProperty(ref _selectedDevice, value))
            {
                StartBootstrapCommand.RaiseCanExecuteChanged();
                UpdateTrustPromptStatus();
                TriggerChannelProbe();
            }
        }
    }

    public DeviceChannelState? DetectedChannelState => _detectedChannelState;
    public bool IsProbingChannels
    {
        get => _isProbingChannels;
        private set => SetProperty(ref _isProbingChannels, value);
    }

    public string ChannelStatusText
    {
        get => _channelStatusText;
        private set
        {
            if (SetProperty(ref _channelStatusText, value))
                OnPropertyChanged(nameof(HasChannelStatus));
        }
    }

    public bool HasChannelStatus => _isAfc2Preset && !_useManualHost && !string.IsNullOrWhiteSpace(_channelStatusText);

    public string Username
    {
        get => _username;
        set
        {
            if (SetProperty(ref _username, value))
                StartBootstrapCommand.RaiseCanExecuteChanged();
        }
    }

    public string Password
    {
        get => _password;
        set => SetProperty(ref _password, value);
    }

    public bool UseManualHost
    {
        get => _useManualHost;
        set
        {
            if (SetProperty(ref _useManualHost, value))
            {
                OnPropertyChanged(nameof(IsUsbDeviceMode));
                OnPropertyChanged(nameof(HasChannelStatus));
                StartBootstrapCommand.RaiseCanExecuteChanged();
                UpdateTrustPromptStatus();
                if (value) CancelChannelProbe();
                else TriggerChannelProbe();
            }
        }
    }

    public bool IsUsbDeviceMode => !_useManualHost;

    public string ManualHost
    {
        get => _manualHost;
        set
        {
            if (SetProperty(ref _manualHost, value))
                StartBootstrapCommand.RaiseCanExecuteChanged();
        }
    }

    public string PortText
    {
        get => _portText;
        set
        {
            if (SetProperty(ref _portText, value))
                StartBootstrapCommand.RaiseCanExecuteChanged();
        }
    }

    public Afc2InstallMode InstallMode
    {
        get => _installMode;
        set
        {
            if (SetProperty(ref _installMode, value))
            {
                OnPropertyChanged(nameof(IsAutoSmartMode));
                OnPropertyChanged(nameof(IsDpkgImmediateMode));
                OnPropertyChanged(nameof(IsAutoInstallMode));
                StartBootstrapCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public bool IsAutoSmartMode
    {
        get => _installMode == Afc2InstallMode.AutoSmart;
        set
        {
            if (value)
                InstallMode = Afc2InstallMode.AutoSmart;
        }
    }

    public bool IsDpkgImmediateMode
    {
        get => _installMode == Afc2InstallMode.DpkgImmediate;
        set
        {
            if (value)
                InstallMode = Afc2InstallMode.DpkgImmediate;
        }
    }

    public bool IsAutoInstallMode
    {
        get => _installMode == Afc2InstallMode.AutoInstall;
        set
        {
            if (value)
                InstallMode = Afc2InstallMode.AutoInstall;
        }
    }

    public bool RunUiCache
    {
        get => _runUiCache;
        set => SetProperty(ref _runUiCache, value);
    }

    public bool AutoRestart
    {
        get => _autoRestart;
        set => SetProperty(ref _autoRestart, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (SetProperty(ref _isBusy, value))
            {
                RefreshDevicesCommand.RaiseCanExecuteChanged();
                StartBootstrapCommand.RaiseCanExecuteChanged();
                CancelCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public int ProgressPercent
    {
        get => _progressPercent;
        private set => SetProperty(ref _progressPercent, value);
    }

    public string StatusText
    {
        get => _statusText;
        private set => SetProperty(ref _statusText, value);
    }

    private bool CanStart()
    {
        if (IsBusy)
            return false;
        if (!_isAfc2Preset && (_targetPackages is null || _targetPackages.Count == 0))
            return false;
        if (InstallMode == Afc2InstallMode.AutoInstall && !UseManualHost)
            return SelectedDevice is not null
                   && !string.IsNullOrWhiteSpace(SelectedDevice.ProductType)
                   && !string.IsNullOrWhiteSpace(SelectedDevice.ProductVersion);
        if (string.IsNullOrWhiteSpace(Username))
            return false;
        if (!int.TryParse(PortText, out var p) || p is <= 0 or > 65535)
            return false;
        return UseManualHost
            ? !string.IsNullOrWhiteSpace(ManualHost)
            : SelectedDevice is not null
              && !string.IsNullOrWhiteSpace(SelectedDevice.ProductType)
              && !string.IsNullOrWhiteSpace(SelectedDevice.ProductVersion);
    }

    public async Task RefreshDevicesAsync(CancellationToken cancellationToken = default)
    {
        if (IsBusy || Interlocked.CompareExchange(ref _isRefreshing, 1, 0) != 0)
            return;

        StatusText = Strings.Afc2_Status_RefreshingDevices;
        try
        {
            var prevUdid = SelectedDevice?.Udid;
            var list = await _deviceTools.ListDevicesAsync(cancellationToken).ConfigureAwait(true);
            Devices.Clear();
            foreach (var d in list)
                Devices.Add(d);

            var targetUdid = _preferredUdid ?? prevUdid;
            var matched = !string.IsNullOrWhiteSpace(targetUdid)
                ? Devices.FirstOrDefault(d => string.Equals(d.Udid, targetUdid, StringComparison.OrdinalIgnoreCase))
                : null;
            if (_preferredUdid is not null && matched is not null)
                _preferredUdid = null;
            SelectedDevice = matched ?? Devices.FirstOrDefault();

            if (Devices.Count == 0)
            {
                _showingTrustPrompt = false;
                StatusText = Strings.Afc2_Status_NoDevices;
            }
            else if (!UseManualHost && SelectedDevice is { HasIdentity: false } untrusted)
            {
                _showingTrustPrompt = true;
                StatusText = FormatDeviceDisplayLabel(untrusted);
            }
            else
            {
                _showingTrustPrompt = false;
                StatusText = Strings.Format(nameof(Strings.Afc2_Status_DevicesFoundFormat), Devices.Count);
            }
        }
        catch (Exception ex)
        {
            _showingTrustPrompt = false;
            StatusText = Strings.Format(nameof(Strings.Afc2_Status_RefreshFailedFormat), ex.Message);
            AppendUiLog(StatusText);
        }
        finally
        {
            Volatile.Write(ref _isRefreshing, 0);
        }
    }

    private async Task StartBootstrapAsync()
    {
        if (!CanStart())
            return;

        var port = int.TryParse(PortText, out var parsedPort) && parsedPort is > 0 and <= 65535
            ? parsedPort
            : 22;

        var udid = UseManualHost ? string.Empty : (SelectedDevice?.Udid ?? string.Empty);
        var manualHost = UseManualHost ? ManualHost.Trim() : null;
        var cacheDir = Path.Combine(AppPaths.ArchiveDirectory, _isAfc2Preset ? "afc2-cache" : "push-cache");

        var cts = new CancellationTokenSource();
        var prevCts = Interlocked.Exchange(ref _runCts, cts);
        if (prevCts is not null)
        {
            try { prevCts.Cancel(); } catch { }
            prevCts.Dispose();
        }
        var ct = cts.Token;

        IsBusy = true;
        _showingTrustPrompt = false;
        ProgressPercent = 0;
        LogLines.Clear();
        AppendUiLog(_isAfc2Preset ? Strings.Afc2_Log_Started : WindowTitle);

        var progress = new Progress<Afc2BootstrapProgress>(p =>
        {
            var localized = FormatProgressMessage(p);
            ProgressPercent = p.Percent;
            StatusText = localized;
            AppendUiLog($"[{p.Percent}%] {localized}");
        });

        try
        {
            if (_isAfc2Preset && !UseManualHost && SelectedDevice is { HasIdentity: true } usbDevice)
            {
                IReadOnlyList<Afc2TargetPackage>? openSshPackages = null;
                if (_detectedChannelState == DeviceChannelState.Afc2Only)
                {
                    if (_resolveOpenSshClosure is null)
                    {
                        StatusText = Strings.Afc2_OpenSsh_MissingFromRepo;
                        AppendUiLog(StatusText);
                        return;
                    }

                    var (resolved, resolveError) = await _resolveOpenSshClosure(usbDevice.Udid, ct).ConfigureAwait(true);
                    if (!string.IsNullOrWhiteSpace(resolveError) || resolved.Count == 0)
                    {
                        StatusText = string.IsNullOrWhiteSpace(resolveError)
                            ? Strings.Afc2_OpenSsh_MissingFromRepo
                            : resolveError;
                        AppendUiLog(StatusText);
                        return;
                    }
                    openSshPackages = resolved;
                }

                if (_detectedChannelState is DeviceChannelState.Afc2Only or DeviceChannelState.SshOnly or DeviceChannelState.BothAvailable or DeviceChannelState.Neither)
                {
                    var biOptions = new BidirectionalBootstrapOptions(
                        Udid: usbDevice.Udid,
                        ExpectedProductType: usbDevice.ProductType.Trim(),
                        ExpectedProductVersion: usbDevice.ProductVersion.Trim(),
                        OpenSshPackages: openSshPackages,
                        Username: string.IsNullOrWhiteSpace(Username) ? "root" : Username.Trim(),
                        Password: Password,
                        SshPort: port,
                        AutoRestart: AutoRestart,
                        CacheDirectory: cacheDir,
                        RunUiCache: RunUiCache);

                    var biResult = await _bidirectionalService.RunAsync(biOptions, progress, ct).ConfigureAwait(true);
                    StatusText = FormatBidirectionalResultMessage(biResult);
                    AppendUiLog(StatusText);
                    if (biResult.Succeeded)
                        ProgressPercent = 100;
                    return;
                }
            }

            var options = new Afc2BootstrapOptions(
                Udid: udid,
                Username: string.IsNullOrWhiteSpace(Username) ? "root" : Username.Trim(),
                Password: Password,
                ManualHost: manualHost,
                Port: port,
                InstallMode: InstallMode,
                AutoRestart: !UseManualHost && AutoRestart,
                CacheDirectory: cacheDir,
                TargetPackages: _isAfc2Preset ? null : _targetPackages,
                ConflictPackages: _isAfc2Preset ? null : [],
                RunUiCache: RunUiCache,
                AllowAutoInstallFallback: true,
                IsAfc2BootstrapPreset: _isAfc2Preset,
                ExpectedProductType: UseManualHost || string.IsNullOrWhiteSpace(SelectedDevice?.ProductType) ? null : SelectedDevice!.ProductType.Trim(),
                ExpectedProductVersion: UseManualHost || string.IsNullOrWhiteSpace(SelectedDevice?.ProductVersion) ? null : SelectedDevice!.ProductVersion.Trim());

            var result = await _service.RunAsync(options, progress, ct).ConfigureAwait(true);
            StatusText = FormatResultMessage(result);
            AppendUiLog(StatusText);
            if (result.Succeeded)
                ProgressPercent = 100;
        }
        catch (OperationCanceledException)
        {
            StatusText = Strings.Afc2_Result_Canceled;
            AppendUiLog(StatusText);
        }
        catch (Exception ex)
        {
            StatusText = ex.Message;
            AppendUiLog(ex.Message);
            _log.Write($"设备推送未处理异常：{ex}");
        }
        finally
        {
            IsBusy = false;
            var current = Interlocked.CompareExchange(ref _runCts, null, cts);
            if (ReferenceEquals(current, cts))
                cts.Dispose();
        }
    }

    public void CancelRunning()
    {
        var cts = Volatile.Read(ref _runCts);
        if (cts is null)
            return;
        try
        {
            cts.Cancel();
        }
        catch
        {
            // 忽略已释放取消令牌
        }
    }

    private string FormatResultMessage(Afc2BootstrapResult r)
    {
        if (r.FailureKind == Afc2BootstrapFailureKind.None)
        {
            if (r.FallbackToAutoInstall)
                return Strings.Afc2_Result_FallbackAutoInstall;
            if (!_isAfc2Preset)
            {
                if (string.Equals(r.TransferChannel, "afc2-autoinstall", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(r.TransferChannel, "ssh-autoinstall", StringComparison.OrdinalIgnoreCase))
                {
                    return Strings.Format(nameof(Strings.Afc2_Result_SuccessAutoInstallFormat), r.TransferChannel, r.InstalledPackages.Count);
                }
                return Strings.Format(nameof(Strings.Afc2_Result_SuccessDpkgFormat), r.TransferChannel, r.InstalledPackages.Count);
            }
            if (r.RestartTriggered)
                return Strings.Afc2_Result_SuccessRestartTriggered;
            if (r.PostProbeAfc2Available == true)
                return Strings.Afc2_Result_SuccessVerified;
            return Strings.Afc2_Result_SuccessPendingRestart;
        }

        return r.FailureKind switch
        {
            Afc2BootstrapFailureKind.AlreadyHasAfc2 => Strings.Afc2_Result_AlreadyEnabled,
            Afc2BootstrapFailureKind.DeviceNotFound => Strings.Afc2_Result_DeviceNotFound,
            Afc2BootstrapFailureKind.OpenSshNotRunning => Strings.Afc2_Result_OpenSshNotRunning,
            Afc2BootstrapFailureKind.AuthFailed => Strings.Afc2_Result_AuthFailed,
            Afc2BootstrapFailureKind.ConflictDetected => Strings.Format(nameof(Strings.Afc2_Result_ConflictFormat), string.Join(", ", r.ConflictingPackages)),
            Afc2BootstrapFailureKind.PackageDownloadFailed => Strings.Format(nameof(Strings.Afc2_Result_DownloadFailedFormat), r.Message),
            Afc2BootstrapFailureKind.UploadFailed => Strings.Format(nameof(Strings.Afc2_Result_UploadFailedFormat), r.Message),
            Afc2BootstrapFailureKind.InstallFailed => Strings.Format(nameof(Strings.Afc2_Result_InstallFailedFormat), r.Message),
            Afc2BootstrapFailureKind.VerifyFailed => Strings.Format(nameof(Strings.Afc2_Result_VerifyFailedFormat), r.Message),
            Afc2BootstrapFailureKind.Canceled => Strings.Afc2_Result_Canceled,
            _ => r.Message,
        };
    }

    internal static string FormatDeviceDisplayLabel(ConnectedIosDevice device)
    {
        if (device.HasIdentity)
            return device.DisplayLabel;
        var shortUdid = device.Udid.Length > 8 ? device.Udid[..8] : device.Udid;
        return Strings.Format(nameof(Strings.Afc2_Device_TrustPromptFormat), shortUdid);
    }

    internal static string FormatProgressMessage(Afc2BootstrapProgress p)
        => p.Stage switch
        {
            "verify-device" => Strings.Afc2_Progress_VerifyDevice,
            "probe" => Strings.Afc2_Progress_Probe,
            "download" when !string.IsNullOrWhiteSpace(p.Target) && p.BytesReceived is { } received && p.TotalBytes is { } total =>
                Strings.Format(nameof(Strings.Afc2_Progress_DownloadFileWithTotalFormat), p.Target, received, total),
            "download" when !string.IsNullOrWhiteSpace(p.Target) && p.BytesReceived is { } received =>
                Strings.Format(nameof(Strings.Afc2_Progress_DownloadFileFormat), p.Target, received),
            "download" => Strings.Format(nameof(Strings.Afc2_Progress_DownloadPrepareFormat), p.Count ?? 0),
            "connect" => Strings.Afc2_Progress_Connect,
            "inspect" => Strings.Afc2_Progress_Inspect,
            "upload" when string.Equals(p.Channel, "afc2", StringComparison.OrdinalIgnoreCase) =>
                Strings.Format(nameof(Strings.Afc2_Progress_UploadAfc2Format), p.Count ?? 0),
            "upload" when string.Equals(p.Channel, "sftp", StringComparison.OrdinalIgnoreCase) =>
                Strings.Format(nameof(Strings.Afc2_Progress_UploadSftpFormat), p.Target ?? string.Empty),
            "upload" when string.Equals(p.Channel, "autoinstall-prep", StringComparison.OrdinalIgnoreCase) =>
                Strings.Afc2_Progress_UploadAutoInstallPrep,
            "upload" when string.Equals(p.Channel, "ssh-autoinstall", StringComparison.OrdinalIgnoreCase) =>
                Strings.Format(nameof(Strings.Afc2_Progress_UploadAutoInstallSftpFormat), p.Target ?? string.Empty),
            "upload" when string.Equals(p.Channel, "afc2-autoinstall", StringComparison.OrdinalIgnoreCase) =>
                p.IsFallback ? Strings.Afc2_Progress_UploadAutoInstallFallback : Strings.Afc2_Progress_UploadAutoInstallAfc2,
            "install" => Strings.Afc2_Progress_Install,
            "uicache" => Strings.Afc2_Progress_UiCache,
            "restart" => Strings.Afc2_Progress_Restart,
            "verify" => Strings.Afc2_Progress_Verify,
            "done" when string.Equals(p.Channel, "noop", StringComparison.OrdinalIgnoreCase) =>
                Strings.Afc2_Progress_DoneNoChanges,
            "done" when string.Equals(p.Channel, "afc2-autoinstall", StringComparison.OrdinalIgnoreCase) =>
                p.IsFallback ? Strings.Afc2_Progress_DoneAutoInstallFallback : Strings.Afc2_Progress_DoneAutoInstall,
            "done" => Strings.Afc2_Progress_Done,
            _ => p.Message,
        };

    private void UpdateTrustPromptStatus()
    {
        if (IsBusy)
            return;

        if (!UseManualHost && SelectedDevice is { HasIdentity: false } untrusted)
        {
            _showingTrustPrompt = true;
            StatusText = FormatDeviceDisplayLabel(untrusted);
        }
        else if (_showingTrustPrompt)
        {
            _showingTrustPrompt = false;
            StatusText = UseManualHost
                ? Strings.Afc2_Status_Ready
                : Devices.Count == 0
                    ? Strings.Afc2_Status_NoDevices
                    : Strings.Format(nameof(Strings.Afc2_Status_DevicesFoundFormat), Devices.Count);
        }
    }

    private void AppendUiLog(string line)
    {
        LogLines.Add($"[{DateTime.Now:HH:mm:ss}] {line}");
        while (LogLines.Count > 200)
            LogLines.RemoveAt(0);
    }

    private void CancelChannelProbe()
    {
        Interlocked.Increment(ref _probeGeneration);
        var prev = Interlocked.Exchange(ref _probeCts, null);
        if (prev is not null)
        {
            try { prev.Cancel(); } catch { }
            prev.Dispose();
        }
        IsProbingChannels = false;
        _detectedChannelState = null;
        ChannelStatusText = string.Empty;
    }

    private void TriggerChannelProbe()
    {
        CancelChannelProbe();
        if (!_isAfc2Preset || UseManualHost || IsBusy || SelectedDevice is not { HasIdentity: true } dev)
            return;
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var port = int.TryParse(PortText, out var parsed) && parsed is > 0 and <= 65535
            ? parsed
            : BidirectionalBootstrapService.DefaultSshPort;
        var cts = new CancellationTokenSource();
        _probeCts = cts;
        var gen = Interlocked.Increment(ref _probeGeneration);
        IsProbingChannels = true;
        ChannelStatusText = Strings.Afc2_Channel_Probing;
        _ = ProbeDeviceChannelsCoreAsync(dev.Udid, port, gen, cts);
    }

    private async Task ProbeDeviceChannelsCoreAsync(string udid, int port, int gen, CancellationTokenSource cts)
    {
        try
        {
            var probe = await _bidirectionalService.ProbeDeviceChannelsAsync(udid, port, cts.Token).ConfigureAwait(true);
            if (Volatile.Read(ref _probeGeneration) != gen || Volatile.Read(ref _disposed) != 0)
                return;

            _detectedChannelState = probe.State;
            ChannelStatusText = probe.State switch
            {
                DeviceChannelState.BothAvailable => Strings.Afc2_Channel_BothAvailable,
                DeviceChannelState.SshOnly => Strings.Afc2_Channel_SshOnly,
                DeviceChannelState.Afc2Only => Strings.Afc2_Channel_Afc2Only,
                _ => Strings.Afc2_Channel_Neither,
            };
            if (probe.State == DeviceChannelState.SshOnly)
                InstallMode = Afc2InstallMode.DpkgImmediate;
            else if (probe.State == DeviceChannelState.Afc2Only)
                InstallMode = Afc2InstallMode.AutoInstall;
        }
        catch (OperationCanceledException)
        {
            // superseded or closed
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _probeGeneration) != gen || Volatile.Read(ref _disposed) != 0)
                return;
            _detectedChannelState = null;
            ChannelStatusText = Strings.Format(nameof(Strings.Afc2_Channel_ProbeFailedFormat), ex.Message);
        }
        finally
        {
            if (Volatile.Read(ref _probeGeneration) == gen)
                IsProbingChannels = false;
            var current = Interlocked.CompareExchange(ref _probeCts, null, cts);
            if (ReferenceEquals(current, cts))
                cts.Dispose();
        }
    }

    private string FormatBidirectionalResultMessage(BidirectionalBootstrapResult r)
    {
        if (r.Afc2Result is { } inner)
            return FormatResultMessage(inner);

        return r.Action switch
        {
            BidirectionalBootstrapAction.AlreadyReady => Strings.Afc2_Result_AlreadyEnabled,
            BidirectionalBootstrapAction.BootstrapOpenSshViaAfc2AutoInstall => Strings.Afc2_OpenSsh_StagedReboot,
            BidirectionalBootstrapAction.ManualInstallRequired => Strings.Afc2_Result_ManualInstallRequired,
            BidirectionalBootstrapAction.DeviceNotFound => Strings.Afc2_Result_DeviceNotFound,
            BidirectionalBootstrapAction.Canceled => Strings.Afc2_Result_Canceled,
            BidirectionalBootstrapAction.MissingPackages => Strings.Afc2_OpenSsh_MissingFromRepo,
            _ => r.Message,
        };
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        CancelChannelProbe();
        // 仅通知取消，不在此处 Dispose 运行中的 CTS；由 StartBootstrapAsync finally 统一释放
        CancelRunning();
    }
}

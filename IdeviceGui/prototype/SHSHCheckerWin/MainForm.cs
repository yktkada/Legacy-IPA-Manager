using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Text;
using SHSHCheckerWin.Core;

namespace SHSHCheckerWin;

public sealed partial class MainForm : Form
{
    private readonly TextBox _ecidBox = new();
    private readonly Label _ecidPreview = new();
    private readonly ComboBox _modelCombo = new();
    private readonly ComboBox _productTypeCombo = new();
    private readonly CheckBox _arm64Check = new();
    private readonly CheckBox _arm64eCheck = new();
    private readonly Label _modelHint = new();
    private readonly Button _queryButton = new();
    private readonly Button _cydiaButton = new();
    private readonly Button _downloadButton = new();
    private readonly Button _downloadAllButton = new();
    private readonly Button _aboutButton = new();
    private readonly LinkLabel _shshHostLink = new();
    private readonly LinkLabel _tssSaverLink = new();
    private readonly Label _statusLabel = new();
    private readonly ListView _listView = new();
    private readonly RichTextBox _rawBox = new();
    private readonly TextBox _paramBox = new();
    private readonly ToolTip _toolTip = new();
    private I4Client _client = new();
    private bool _ownsClient = true;
    private CydiaClient _cydiaClient = new();
    private bool _ownsCydiaClient = true;

    // ---- 上传区（支持多选：选一批文件 → 逐个上传）----
    private readonly TextBox _upFileBox = new();
    private readonly Button _upBrowseButton = new();
    private readonly Button _upButton = new();
    private readonly Label _upStatusLabel = new();
    private readonly List<string> _uploadFiles = new();
    private readonly List<ShshFileInfo?> _uploadInfos = new();
    private readonly List<long> _uploadStamps = new();
    private bool _suppressUploadEvents;
    private bool _showingSelectionSummary;
    private readonly System.Windows.Forms.Timer _uploadInputTimer = new() { Interval = 450 };
    private int _uploadResolveToken;
    private int _uploadInspectToken;
    private bool _uploadStampChecking;
    private string _lastResolvedText = string.Empty;
    private static readonly int[] UploadWatchBackoffMs = [2000, 4000, 8000, 15000, 30000];
    private const int UploadWatchBaseIntervalMs = 1000;
    private const int UploadWatchUncMinIntervalMs = 5000;
    private const long UploadWatchSlowThresholdMs = 500;
    private int _uploadWatchFailureCount;
    private readonly System.Windows.Forms.Timer _uploadWatchTimer = new() { Interval = UploadWatchBaseIntervalMs };

    private readonly StartupOptions? _startupOptions;
    private SplitContainer _split = null!;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _downloadCts;
    private CancellationTokenSource? _uploadCts;
    private int _busyDepth;
    private bool _busy => _busyDepth > 0;
    private bool _closing;
    private bool _suppressEvents;
    private bool _suppressArchEvents;
    private bool _autoQueryTriggered;
    private CancellationTokenSource? _activationCts;
    private readonly CancellationTokenSource _windowCts = new();
    private bool _activationListenerStarted;
    private bool _pendingActivationQuery;
    private bool _startupProductUnmatched;
    private UpdaterStateSnapshot? _latestUpdateState;

    internal sealed record StartupPrefillSnapshot(
        string Title,
        string EcidText,
        bool Arm64Checked,
        bool Arm64eChecked,
        string? SelectedProductType,
        string? SelectedGroupName,
        bool CydiaButtonEnabled);

    internal static StartupPrefillSnapshot InspectPrefillForTest(StartupOptions options)
    {
        using var form = new MainForm(options);
        return new StartupPrefillSnapshot(
            form.Text,
            form._ecidBox.Text,
            form._arm64Check.Checked,
            form._arm64eCheck.Checked,
            (form._productTypeCombo.SelectedItem as ProductTypeChoice)?.Variant?.ProductType,
            (form._modelCombo.SelectedItem as DeviceGroup)?.Name,
            form._cydiaButton.Enabled);
    }

    internal static (bool QueryEnabledAfterFirstRelease, bool QueryEnabledAfterSecondRelease, int RemainingFilesAfterLeave, bool SummaryRetained) InspectBusyAndMultiSelectForTest(IReadOnlyList<string> files)
    {
        using var form = new MainForm();
        form.SetBusy(true);
        form.SetBusy(true);
        form.SetBusy(false);
        var enabledAfterFirst = form._queryButton.Enabled;
        form.SetBusy(false);
        var enabledAfterSecond = form._queryButton.Enabled;

        form.SetUploadSelection(files);
        form.OnUploadFileBoxLeave();
        return (enabledAfterFirst, enabledAfterSecond, form._uploadFiles.Count, form._showingSelectionSummary);
    }

    internal void SetTestHooksForTest(
        I4Client? i4Client = null,
        CydiaClient? cydiaClient = null,
        Func<string, Task<byte[]>>? uploadFileReader = null,
        Func<string, string, DialogResult>? uploadConfirmPrompt = null)
    {
        if (i4Client is not null)
        {
            if (_ownsClient) _client.Dispose();
            _client = i4Client;
            _ownsClient = false;
        }
        if (cydiaClient is not null)
        {
            if (_ownsCydiaClient) _cydiaClient.Dispose();
            _cydiaClient = cydiaClient;
            _ownsCydiaClient = false;
        }
        if (uploadFileReader is not null) _uploadFileReader = uploadFileReader;
        if (uploadConfirmPrompt is not null) _uploadConfirmPrompt = uploadConfirmPrompt;
    }

    internal Task RunQueryForTestAsync(bool includeCydia = false)
        => RunQueryCoreAsync(includeCydia);

    internal Task RunCydiaQueryForTestAsync()
        => RunCydiaQueryAsync();

    internal Task UploadFromPanelForTestAsync()
        => UploadFromPanelAsync();

    internal bool IsBusyForTest => _busy;
    internal bool UploadButtonEnabledForTest => _upButton.Enabled;

    internal void SetUploadFilesForTest(IReadOnlyList<(string Path, ShshFileInfo? Info)> items)
    {
        _uploadFiles.Clear();
        _uploadInfos.Clear();
        _uploadStamps.Clear();
        foreach (var (path, info) in items)
        {
            _uploadFiles.Add(path);
            _uploadInfos.Add(info);
            _uploadStamps.Add(0);
        }
        UpdateUploadButton();
    }

    internal void TriggerClosingForTest()
    {
        _closing = true;
        _cts?.Cancel();
        _downloadCts?.Cancel();
        _uploadCts?.Cancel();
    }

    /// <summary>结果行：来源（i4 / cydia）+ 查询时的 ECID + ProductType + 版本；Device 或 Cydia 非空表示可下载。</summary>
    private sealed record ResultRow(
        string Source,
        ulong Ecid,
        string ProductType,
        string Ios,
        DeviceModel? Device,
        CydiaBackup? Cydia)
    {
        public bool CanDownload => Device is not null || Cydia is not null;
    }

    /// <summary>一次单条下载的结果。</summary>
    private sealed record DownloadOutcome(bool Success, string Message, byte[]? Content, TimeSpan Elapsed);

    /// <summary>右边下拉框的一项：「全部 ProductType」或某个具体变体。</summary>
    private sealed record ProductTypeChoice(string Label, DeviceModel? Variant)
    {
        public override string ToString() => Label;
    }

    public MainForm() : this(null)
    {
    }

    internal MainForm(StartupOptions? startupOptions)
    {
        _startupOptions = startupOptions;
        Text = Strings.Get("K173");
        Icon = AppIcon.Load();
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1040, 742);
        MinimumSize = new Size(900, 660);
        Font = new Font("Microsoft YaHei UI", 9F);

        BuildUi();
        AcceptButton = _queryButton;

        _ecidBox.TextChanged += (_, _) => UpdateEcidPreview();
        _modelCombo.SelectedIndexChanged += (_, _) => OnGroupChanged();
        _productTypeCombo.SelectedIndexChanged += (_, _) => UpdateModelHint();
        _arm64Check.CheckedChanged += (_, _) => OnArchFilterChanged();
        _arm64eCheck.CheckedChanged += (_, _) => OnArchFilterChanged();
        _queryButton.Click += async (_, _) => await RunQueryAsync();
        _cydiaButton.Click += async (_, _) => await RunCydiaQueryAsync();
        _downloadButton.Click += async (_, _) => await DownloadSelectedAsync();
        _downloadAllButton.Click += async (_, _) => await DownloadAllAsync();
        _aboutButton.Click += (_, _) => OpenAboutDialog();
        _shshHostLink.LinkClicked += (_, _) => _ = OpenExternalShshSiteAsync(ExternalShshSite.ShshHost);
        _tssSaverLink.LinkClicked += (_, _) => _ = OpenExternalShshSiteAsync(ExternalShshSite.TssSaver);
        _upBrowseButton.Click += (_, _) => BrowseUploadFile();
        _upButton.Click += async (_, _) => await UploadFromPanelAsync();
        _upFileBox.TextChanged += (_, _) => OnUploadFileChanged();
        _upFileBox.Leave += (_, _) => OnUploadFileBoxLeave();
        _uploadInputTimer.Tick += (_, _) =>
        {
            _uploadInputTimer.Stop();
            if (_showingSelectionSummary)
            {
                return;
            }
            _ = ResolveUploadInputAsync(force: false);
        };
        _listView.DoubleClick += async (_, _) =>
        {
            if (_busy)
            {
                return;
            }
            await DownloadSelectedAsync();
        };
        _listView.SelectedIndexChanged += (_, _) => UpdateActionStates();
        Activated += (_, _) =>
        {
            ResetUploadWatchBackoff();
            _ = CheckUploadStampsAndRefreshAsync();
        };
        _uploadWatchTimer.Tick += (_, _) =>
        {
            if (!_busy && _upFileBox.Text.Trim().Length > 0)
            {
                _ = CheckUploadStampsAndRefreshAsync();
            }
        };
        _uploadWatchTimer.Start();
        FormClosed += (_, _) =>
        {
            _closing = true;
            try { _windowCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort */ }
            _windowCts.Dispose();
            _cts?.Cancel();
            _downloadCts?.Cancel();
            _uploadCts?.Cancel();
            _activationCts?.Cancel();
            _activationCts?.Dispose();
            _activationCts = null;
            _uploadInputTimer.Stop();
            _uploadInputTimer.Dispose();
            _uploadWatchTimer.Stop();
            _uploadWatchTimer.Dispose();
            _toolTip.Dispose();
            if (_ownsClient) _client.Dispose();
            if (_ownsCydiaClient) _cydiaClient.Dispose();
        };

        LoadGroups();
        ApplyStartupOptions(_startupOptions);
        UpdateEcidPreview();
        OnUploadFileChanged();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);

        // F-8: 合法区间是 [Panel1MinSize, Height - Panel2MinSize - SplitterWidth]，上下界都要钳
        var maxDistance = _split.Height - _split.Panel2MinSize - _split.SplitterWidth;
        if (maxDistance > _split.Panel1MinSize)
        {
            _split.SplitterDistance = Math.Clamp(_split.Height / 2, _split.Panel1MinSize, maxDistance);
        }

        AdjustResultColumns();
        ActiveControl = _ecidBox;

        if (_startupOptions is { AutoQuery: true }
            && !_autoQueryTriggered
            && !_startupProductUnmatched
            && EcidParser.TryParse(_ecidBox.Text, out _, out _))
        {
            _autoQueryTriggered = true;
            BeginInvoke(new Action(() => _ = RunCombinedAutoQueryAsync()));
        }

        StartActivationListener();
        _ = RunStartupUpdateCheckAsync();
    }

    private void OpenAboutDialog()
    {
        using var dialog = new AboutForm(_latestUpdateState, s => _latestUpdateState = s);
        dialog.ShowDialog(this);
    }

    internal enum ExternalShshSite
    {
        ShshHost,
        TssSaver,
    }

    internal static string BuildExternalShshUrl(ExternalShshSite site, string? ecidText)
    {
        var hasValidEcid = EcidParser.TryParse(ecidText, out var ecid, out _);
        return site switch
        {
            ExternalShshSite.ShshHost => hasValidEcid
                ? $"https://shsh.host/{ecid.ToString(CultureInfo.InvariantCulture)}"
                : "https://shsh.host/",
            ExternalShshSite.TssSaver => hasValidEcid
                ? $"https://stor.tsssaver.1conan.com/tsssaver/shsh/{ecid.ToString(CultureInfo.InvariantCulture)}/"
                : "https://tsssaver.1conan.com/",
            _ => throw new ArgumentOutOfRangeException(nameof(site)),
        };
    }

    internal static bool TryExtractExecutablePathFromCommand(string? commandLine, out string exePath)
    {
        exePath = string.Empty;
        if (string.IsNullOrWhiteSpace(commandLine))
            return false;

        var trimmed = commandLine.Trim();
        string candidate;
        if (trimmed.StartsWith('"'))
        {
            var endQuote = trimmed.IndexOf('"', 1);
            if (endQuote <= 1)
                return false;
            candidate = trimmed[1..endQuote].Trim();
        }
        else
        {
            var exeIndex = trimmed.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (exeIndex < 0)
                return false;
            candidate = trimmed[..(exeIndex + 4)].Trim();
        }

        if (candidate.Length == 0 || !candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return false;

        try
        {
            exePath = Path.GetFullPath(candidate);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string? ResolveDefaultHttpsBrowserExecutable()
    {
        if (!OperatingSystem.IsWindows())
            return null;

        try
        {
            using var userChoice = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            var progId = userChoice?.GetValue("ProgId") as string;
            if (!string.IsNullOrWhiteSpace(progId))
            {
                using var progCmd = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey($@"{progId.Trim()}\shell\open\command");
                if (TryExtractExecutablePathFromCommand(progCmd?.GetValue(null) as string, out var exe) && File.Exists(exe))
                    return exe;
            }
        }
        catch
        {
            // Ignore registry lookup errors and try generic https handler.
        }

        try
        {
            using var httpsCmd = Microsoft.Win32.Registry.ClassesRoot.OpenSubKey(@"https\shell\open\command");
            if (TryExtractExecutablePathFromCommand(httpsCmd?.GetValue(null) as string, out var exe) && File.Exists(exe))
                return exe;
        }
        catch
        {
            // Ignore registry lookup errors.
        }

        return null;
    }

    internal static bool IsLowIntegrityProcess()
        => IdeviceShared.ProcessIntegrity.IsLowIntegrityProcess();

    internal static (bool Ok, string? Error) TryOpenHttpsUrlWithFallback(
        string url,
        Func<bool> isLowIntegrity,
        Func<string> lowIntegrityMessage,
        Func<Uri, (bool Launched, int? ExitCode, string? Error)> shellLauncher,
        Func<Uri, (bool Ok, string? Error)> fallbackLauncher)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(uri.Host)
            || url.Any(char.IsControl))
        {
            return (false, "Invalid HTTPS URL");
        }

        // 实测：Low Integrity 令牌下启动 Chromium（Chrome/Edge）不抛异常但会以 0x80000003 静默崩溃退出。
        // 直接诚实返回受限提示，交由调用方复制链接到剪贴板并弹窗告知。
        if (isLowIntegrity())
            return (false, lowIntegrityMessage());

        var shellResult = shellLauncher(uri);
        if (shellResult.Launched)
        {
            if (shellResult.ExitCode is { } code && code != 0)
                return (false, $"Browser exited immediately (0x{code:X8})");
            return (true, null);
        }

        // 仅在 ShellExecute 抛异常/未成功拉起进程时回退默认 https 浏览器，避免已启动一次却快速非零退出时重复开页。
        var fallback = fallbackLauncher(uri);
        if (fallback.Ok)
            return (true, null);
        return (false, string.IsNullOrWhiteSpace(shellResult.Error)
            ? (fallback.Error ?? "Failed to launch default browser")
            : $"{shellResult.Error}; {fallback.Error}");
    }

    private static (bool Ok, string? Error) TryOpenExternalUrlCore(string url)
        => TryOpenHttpsUrlWithFallback(
            url,
            IsLowIntegrityProcess,
            () => Strings.Get("K215"),
            uri =>
            {
                try
                {
                    using var proc = Process.Start(new ProcessStartInfo(uri.AbsoluteUri)
                    {
                        UseShellExecute = true,
                        WorkingDirectory = Environment.SystemDirectory,
                    });
                    if (proc is not null && proc.WaitForExit(1500))
                        return (true, proc.ExitCode, null);
                    return (true, null, null);
                }
                catch (Exception ex)
                {
                    return (false, null, ex.Message);
                }
            },
            uri =>
            {
                var browserExe = ResolveDefaultHttpsBrowserExecutable();
                if (browserExe is null)
                    return (false, "No default HTTPS browser found");
                try
                {
                    var psi = new ProcessStartInfo(browserExe)
                    {
                        UseShellExecute = false,
                        WorkingDirectory = Environment.SystemDirectory,
                    };
                    psi.ArgumentList.Add(uri.AbsoluteUri);
                    using var proc = Process.Start(psi);
                    if (proc is not null && proc.WaitForExit(1500) && proc.ExitCode != 0)
                        return (false, $"Browser exited immediately (0x{proc.ExitCode:X8})");
                    return (true, null);
                }
                catch (Exception ex)
                {
                    return (false, ex.Message);
                }
            });

    private async Task OpenExternalShshSiteAsync(ExternalShshSite site)
    {
        var url = BuildExternalShshUrl(site, _ecidBox.Text);
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            var (ok, error) = await Task.Run(() => TryOpenExternalUrlCore(url)).ConfigureAwait(true);
            if (ok || _closing || IsDisposed)
                return;

            var copied = false;
            try
            {
                Clipboard.SetText(url);
                copied = true;
            }
            catch
            {
                // Ignore clipboard contention.
            }

            var message = Strings.Format("K213", error ?? "");
            message += Environment.NewLine + Environment.NewLine + (copied
                ? Strings.Format("K212", url)
                : url);
            MessageBox.Show(
                this,
                message,
                Text,
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            if (_closing || IsDisposed)
                return;

            MessageBox.Show(
                this,
                Strings.Format("K213", ex.Message) + Environment.NewLine + Environment.NewLine + url,
                Text,
                MessageBoxButtons.OK,
                MessageBoxIcon.Warning);
        }
    }

    private async Task RunStartupUpdateCheckAsync()
    {
        if (UpdaterClient.IsPackagedStoreMode())
            return;

        try
        {
            var resp = await UpdaterClient.AutoCheckAsync(ct: _windowCts.Token).ConfigureAwait(true);
            if (_closing || IsDisposed || !resp.Ok || resp.State is null)
                return;

            _latestUpdateState = resp.State;
            var result = resp.State.LastResult;
            if (resp.State.Triggered &&
                result is { Ok: true, IsUpdateAvailable: true } &&
                !string.IsNullOrWhiteSpace(result.LatestVersion))
            {
                var msg = Strings.Format("K208", result.LatestVersion, result.CurrentVersion);
                var choice = MessageBox.Show(
                    this,
                    msg,
                    Strings.Get("K207"),
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Information);
                if (choice == DialogResult.Yes)
                {
                    var targetUrl = string.IsNullOrWhiteSpace(result.ReleaseUrl)
                        ? resp.State.Config.Url
                        : result.ReleaseUrl;
                    _ = UpdaterClient.TryOpenReleasePageAsync(targetUrl, openProgram: null);
                }
            }
        }
        catch
        {
            // 启动自动检查更新异常必须全量兜底
        }
    }

    private void StartActivationListener()
    {
        if (_activationListenerStarted)
            return;

        _activationListenerStarted = true;
        _activationCts = new CancellationTokenSource();
        var ct = _activationCts.Token;
        _ = Task.Run(() => RunActivationListenerAsync(ct), ct);
    }

    private async Task RunActivationListenerAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && !_closing)
        {
            try
            {
                await using var server = new NamedPipeServerStream(
                    StartupOptions.ActivatePipeName,
                    PipeDirection.In,
                    1,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);

                using var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
                var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                if (StartupOptions.TryDeserializeActivationPayload(line, out var incoming) && !_closing && IsHandleCreated)
                {
                    BeginInvoke(new Action(() => HandleIncomingActivation(incoming)));
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch
            {
                if (!ct.IsCancellationRequested)
                    await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }

    internal void HandleIncomingActivationForTest(StartupOptions incoming) => HandleIncomingActivation(incoming);

    private void HandleIncomingActivation(StartupOptions incoming)
    {
        if (_closing)
            return;

        if (WindowState == FormWindowState.Minimized)
            WindowState = FormWindowState.Normal;
        Activate();

        var hasNewTarget = !string.IsNullOrWhiteSpace(incoming.Ecid) || !string.IsNullOrWhiteSpace(incoming.Product);
        if (hasNewTarget)
        {
            _cts?.Cancel();
            _listView.Items.Clear();
            if (_uploadCts is null)
                _rawBox.Clear();
            _paramBox.Clear();
            UpdateActionStates();
        }

        ApplyStartupOptions(incoming);
        UpdateEcidPreview();

        var canAutoQuery = incoming.AutoQuery
            && !_startupProductUnmatched
            && EcidParser.TryParse(_ecidBox.Text, out _, out _);
        if (_busy)
            _pendingActivationQuery = canAutoQuery;
        else if (canAutoQuery)
            _ = RunCombinedAutoQueryAsync();
    }

    /// <summary>按启动命令行参数预填 ECID、放开对应 64-bit 开关并定位精确机型变体。</summary>
    private void ApplyStartupOptions(StartupOptions? options)
    {
        if (options is null)
        {
            return;
        }

        _startupProductUnmatched = false;
        DeviceGroup? targetGroup = null;
        DeviceModel? targetVariant = null;
        var hasProduct = !string.IsNullOrWhiteSpace(options.Product);
        var product = hasProduct ? options.Product!.Trim() : string.Empty;
        if (hasProduct && !DeviceCatalog.IsExcludedProductType(product))
        {
            foreach (var group in DeviceCatalog.Groups)
            {
                var match = group.Variants.FirstOrDefault(v =>
                    v.ProductType.Equals(product, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    targetGroup = group;
                    targetVariant = match;
                    break;
                }
            }
        }

        if (hasProduct && targetVariant is null)
        {
            _startupProductUnmatched = true;
            var prevSuppress = _suppressEvents;
            _suppressEvents = true;
            try
            {
                _modelCombo.SelectedIndex = -1;
                RebuildProductTypeChoices();
            }
            finally
            {
                _suppressEvents = prevSuppress;
            }

            _ecidBox.Clear();
            UpdateModelHint();
            UpdateCydiaState();
            SetStatus(Strings.Format("K216", product), Color.Firebrick);
            return;
        }

        var arch = (options.Arch ?? string.Empty).Trim();
        var needArm64e = targetVariant?.Tier == DeviceTier.Arm64e
            || arch.Contains("arm64e", StringComparison.OrdinalIgnoreCase);
        var needArm64 = needArm64e
            || targetVariant?.Tier == DeviceTier.Arm64
            || arch.Contains("arm64", StringComparison.OrdinalIgnoreCase);

        if (needArm64 || needArm64e)
        {
            _suppressArchEvents = true;
            try
            {
                _arm64Check.Checked = true;
                _arm64eCheck.Enabled = true;
                _arm64eCheck.Checked = needArm64e;
            }
            finally
            {
                _suppressArchEvents = false;
            }

            LoadGroups();
            UpdateCydiaState();
        }

        if (targetGroup is not null && targetVariant is not null)
        {
            var prevSuppress = _suppressEvents;
            _suppressEvents = true;
            try
            {
                _modelCombo.SelectedItem = targetGroup;
                RebuildProductTypeChoices();
                foreach (var item in _productTypeCombo.Items)
                {
                    if (item is ProductTypeChoice { Variant: { } variant }
                        && variant.ProductType.Equals(targetVariant.ProductType, StringComparison.OrdinalIgnoreCase))
                    {
                        _productTypeCombo.SelectedItem = item;
                        break;
                    }
                }
            }
            finally
            {
                _suppressEvents = prevSuppress;
            }

            UpdateModelHint();
        }

        if (!string.IsNullOrWhiteSpace(options.Ecid))
        {
            _ecidBox.Text = options.Ecid.Trim();
        }
    }



    /// <summary>构造「标签在上、下拉框在下」的一格；两格宽度相同，保证下拉框始终平分。</summary>




    /// <summary>按当前 32bit/arm64/arm64e 勾选状态填充机型下拉框。</summary>
    private void LoadGroups()
    {
        var current = _modelCombo.SelectedItem as DeviceGroup;
        var visible = DeviceCatalog.VisibleGroups(_arm64Check.Checked, _arm64eCheck.Checked);

        var prev = _suppressEvents;
        _suppressEvents = true;
        try
        {
            _modelCombo.BeginUpdate();
            _modelCombo.Items.Clear();
            foreach (var group in visible)
            {
                _modelCombo.Items.Add(group);
            }

            var index = current is null ? -1 : visible.ToList().IndexOf(current);
            _modelCombo.SelectedIndex = index >= 0 ? index : 0;
        }
        finally
        {
            _modelCombo.EndUpdate();
            _suppressEvents = prev;
        }

        RebuildProductTypeChoices();
        if (_uploadFiles.Count > 0)
            UpdateUploadSummary();
    }

    /// <summary>arm64 / arm64e 勾选变化：arm64e 依赖 arm64；重新加载机型列表。</summary>
    private void OnArchFilterChanged()
    {
        if (_suppressArchEvents)
        {
            return;
        }

        _suppressArchEvents = true;
        try
        {
            if (!_arm64Check.Checked && _arm64eCheck.Checked)
            {
                _arm64eCheck.Checked = false;
            }

            _arm64eCheck.Enabled = _arm64Check.Checked;
        }
        finally
        {
            _suppressArchEvents = false;
        }

        LoadGroups();
        UpdateCydiaState();
    }

    /// <summary>左侧机型变化：右侧下拉框重新填入该机型的全部 ProductType（默认「全部」）。</summary>
    private void OnGroupChanged()
    {
        if (_suppressEvents)
        {
            return;
        }

        RebuildProductTypeChoices();
    }

    private void RebuildProductTypeChoices()
    {
        var prev = _suppressEvents;
        _suppressEvents = true;
        try
        {
            _productTypeCombo.BeginUpdate();
            _productTypeCombo.Items.Clear();

            if (_modelCombo.SelectedItem is DeviceGroup group)
            {
                _productTypeCombo.Items.Add(new ProductTypeChoice(Strings.Get("K120"), null));

                foreach (var variant in group.Variants.Where(v => DeviceCatalog.IsVariantVisible(v, _arm64Check.Checked, _arm64eCheck.Checked)))
                {
                    _productTypeCombo.Items.Add(new ProductTypeChoice(variant.ProductType, variant));
                }
            }

            _productTypeCombo.SelectedIndex = _productTypeCombo.Items.Count > 0 ? 0 : -1;
        }
        finally
        {
            _productTypeCombo.EndUpdate();
            _suppressEvents = prev;
        }

        UpdateModelHint();
    }

    private void UpdateModelHint()
    {
        if (_suppressEvents)
        {
            return;
        }

        if (_modelCombo.SelectedItem is not DeviceGroup group)
        {
            _modelHint.Text = Strings.Get("K121");
            _modelHint.ForeColor = Color.Firebrick;
            _toolTip.SetToolTip(_modelHint, string.Empty);
            UpdateCydiaState();
            if (_uploadFiles.Count > 0)
                UpdateUploadSummary();
            return;
        }

        var choice = _productTypeCombo.SelectedItem as ProductTypeChoice;
        _modelHint.Text = choice?.Variant is { } single
            ? Strings.Format("K122", single.ProductType)
            : Strings.Format("K122", group.ProductTypes);
        _modelHint.ForeColor = Color.DimGray;
        _toolTip.SetToolTip(_modelHint, _modelHint.Text);
        UpdateCydiaState();
        if (_uploadFiles.Count > 0)
            UpdateUploadSummary();
    }

    /// <summary>Cydia 按钮可用性：A7 及以后（含 iPhone 5c）无 Cydia SHSH 缓存。</summary>
    private void UpdateCydiaState()
    {
        var available = !_busy
                        && _modelCombo.SelectedItem is DeviceGroup { CydiaAvailable: true };
        _cydiaButton.Enabled = available;
        _toolTip.SetToolTip(
            _cydiaButton,
            available
                ? Strings.Get("K071")
                : Strings.Get("K123"));
    }

    /// <summary>统一忙闲状态（引用计数）：查询/下载/上传重叠时只在外层全部结束后才恢复可用。</summary>
    private void SetBusy(bool busy)
    {
        _busyDepth = busy ? _busyDepth + 1 : Math.Max(0, _busyDepth - 1);
        if (_closing || IsDisposed)
        {
            return;
        }

        var effectiveBusy = _busy;
        _queryButton.Enabled = !effectiveBusy;
        UpdateCydiaState();
        UpdateActionStates();
        UpdateUploadButton();
        if (!effectiveBusy)
            TryDispatchPendingActivationQuery();
    }

    private void UpdateActionStates()
    {
        var idle = !_busy;
        _downloadButton.Enabled = idle
                                  && _listView.SelectedItems.Count > 0
                                  && _listView.SelectedItems[0].Tag is ResultRow { CanDownload: true };
        _downloadAllButton.Enabled = idle && CollectRows().Count > 0;
    }

    /// <summary>开启新一轮查询：取消上一轮；旧源由它自己的 finally 负责释放。</summary>
    private CancellationTokenSource BeginOperation()
    {
        var previous = _cts;
        _cts = new CancellationTokenSource();
        previous?.Cancel();
        return _cts;
    }

    /// <summary>结束本轮查询：无论是否仍被引用都释放自己持有的源，只在引用相等时清空字段（F-2）。</summary>
    private void EndOperation(CancellationTokenSource source)
    {
        if (ReferenceEquals(_cts, source))
        {
            _cts = null;
        }

        source.Dispose();
    }

    /// <summary>只收集可下载的行（i4 与 cydia 均支持）。</summary>
    private List<ResultRow> CollectRows()
        => _listView.Items.Cast<ListViewItem>()
            .Select(item => item.Tag)
            .OfType<ResultRow>()
            .Where(row => row.CanDownload)
            .ToList();

    /// <summary>当前选择的查询目标：具体某个 ProductType，或该机型当前可见档位的全部变体。</summary>
    private IReadOnlyList<DeviceModel> ResolveTargets(DeviceGroup group)
    {
        var choice = _productTypeCombo.SelectedItem as ProductTypeChoice;
        if (choice?.Variant is { } single)
        {
            return [single];
        }

        var visible = group.Variants
            .Where(v => DeviceCatalog.IsVariantVisible(v, _arm64Check.Checked, _arm64eCheck.Checked))
            .ToList();
        return visible.Count > 0 ? visible : group.Variants;
    }

    private Task RunQueryAsync() => RunQueryCoreAsync(includeCydiaWhenSupported: false);

    private Task RunCombinedAutoQueryAsync() => RunQueryCoreAsync(includeCydiaWhenSupported: true);

    private async Task RunQueryCoreAsync(bool includeCydiaWhenSupported)
    {
        if (_busy)
        {
            return;
        }

        if (!EcidParser.TryParse(_ecidBox.Text, out var ecid, out var error))
        {
            SetStatus(Strings.Get("K124") + error, Color.Firebrick);
            _ecidBox.Focus();
            _ecidBox.SelectAll();
            return;
        }

        if (_modelCombo.SelectedItem is not DeviceGroup group)
        {
            SetStatus(Strings.Get("K125"), Color.Firebrick);
            return;
        }

        var targets = ResolveTargets(group);
        var queryCydia = includeCydiaWhenSupported && group.CydiaAvailable;

        var cts = BeginOperation();
        var ct = cts.Token;

        SetBusy(true);
        SetStatus(
            queryCydia
                ? Strings.Format("K184", group.Name, ecid)
                : Strings.Format("K126", group.Name, ecid, targets.Count),
            Color.FromArgb(0x33, 0x33, 0x33));
        _listView.Items.Clear();
        _rawBox.Clear();
        _paramBox.Clear();

        var results = new List<(DeviceModel Device, I4QueryResult Result)>(targets.Count);
        CancellationTokenSource? queryCts = null;
        Task<CydiaQueryResult>? cydiaTask = null;
        var cydiaAwaited = false;
        var finished = false;
        try
        {
            // SH-1：i4 同组多变体并行查询（并发上限 3 防限流）+ Cydia 与 i4 同时起跑；按 targets 原序重组结果。
            queryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var queryToken = queryCts.Token;
            const int maxI4Concurrency = 3;
            using var gate = new SemaphoreSlim(maxI4Concurrency, maxI4Concurrency);
            var completedCount = 0;
            var uiProgress = new Progress<string>(pt =>
            {
                if (_closing || IsDisposed || ct.IsCancellationRequested || finished) return;
                var done = Interlocked.Increment(ref completedCount);
                SetStatus(Strings.Format("K127", pt, done, targets.Count), Color.FromArgb(0x33, 0x33, 0x33));
            });

            cydiaTask = queryCydia
                ? _cydiaClient.QueryAsync(ecid, queryToken)
                : null;

            var i4Tasks = targets.Select(async target =>
            {
                await gate.WaitAsync(queryToken).ConfigureAwait(false);
                try
                {
                    var res = await _client.QueryBackupsAsync(ecid, target.ProductType, queryToken).ConfigureAwait(false);
                    ((IProgress<string>)uiProgress).Report(target.ProductType);
                    return (Device: target, Result: res);
                }
                finally
                {
                    gate.Release();
                }
            }).ToArray();

            var orderedResults = await Task.WhenAll(i4Tasks);
            finished = true;
            if (_closing || IsDisposed || ct.IsCancellationRequested) return;
            results.AddRange(orderedResults);

            RenderResults(results, ecid, group);

            if (cydiaTask is not null)
            {
                ct.ThrowIfCancellationRequested();
                SetStatus(Strings.Format("K141", ecid), Color.FromArgb(0x33, 0x33, 0x33));
                cydiaAwaited = true;
                var cydiaResult = await cydiaTask;
                if (_closing || IsDisposed || ct.IsCancellationRequested) return;
                AppendCydiaResult(cydiaResult, ecid);

                var i4Items = results.Sum(r => r.Result.Items.Count);
                var i4Failed = results.Count(r => !r.Result.Success);
                var totalMs = (results.Sum(r => r.Result.Elapsed.TotalMilliseconds) + cydiaResult.Elapsed.TotalMilliseconds)
                    .ToString("0", CultureInfo.InvariantCulture);
                var i4Part = i4Failed == results.Count
                    ? Strings.Get("K188")
                    : Strings.Format("K187", i4Items);
                var cydiaPart = cydiaResult.Success
                    ? Strings.Format("K187", cydiaResult.Items.Count)
                    : Strings.Get("K188");

                if (i4Failed == results.Count && !cydiaResult.Success)
                {
                    var errText = results.FirstOrDefault().Result?.Message ?? cydiaResult.Message;
                    SetStatus(Strings.Format("K186", group.Name, errText, totalMs), Color.Firebrick);
                }
                else
                {
                    var hasAny = i4Items > 0 || cydiaResult.Items.Count > 0;
                    SetStatus(
                        Strings.Format("K185", group.Name, i4Part, cydiaPart, totalMs),
                        hasAny ? Color.FromArgb(0x1B, 0x6E, 0x2F) : Color.FromArgb(0x8A, 0x6D, 0x00));
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (!_closing && !IsDisposed) SetStatus(Strings.Get("K128"), Color.Firebrick);
        }
        catch (OperationCanceledException)
        {
            if (!_closing && !IsDisposed) SetStatus(Strings.Get("K129"), Color.DimGray);
        }
        catch (Exception ex)
        {
            if (_closing || IsDisposed) return;
            SetStatus(Strings.Get("K130") + ex.Message, Color.Firebrick);
            _rawBox.Text = ex.ToString();
        }
        finally
        {
            finished = true;
            // 增补-13：i4 抛异常或提前取消时取消并观察未 await 的 cydiaTask，避免未观察异常与资源泄漏
            if (cydiaTask is not null && !cydiaAwaited)
            {
                try { queryCts?.Cancel(); } catch (ObjectDisposedException) { /* best-effort */ }
                _ = cydiaTask.ContinueWith(
                    static (t, state) =>
                    {
                        _ = t.Exception;
                        try { ((CancellationTokenSource?)state)?.Dispose(); } catch (ObjectDisposedException) { /* best-effort */ }
                    },
                    queryCts,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                queryCts?.Dispose();
            }
            SetBusy(false);
            EndOperation(cts);
            TryDispatchPendingActivationQuery();
        }
    }

    private void TryDispatchPendingActivationQuery()
    {
        if (_closing || IsDisposed || _busy || !_pendingActivationQuery)
            return;

        _pendingActivationQuery = false;
        if (EcidParser.TryParse(_ecidBox.Text, out _, out _))
            BeginInvoke(new Action(() => _ = RunCombinedAutoQueryAsync()));
    }

    /// <summary>下载选中行对应的 SHSH：i4 走 JSON 解包，Cydia 走 TSS@Home 代理。</summary>
    private async Task DownloadSelectedAsync()
    {
        if (_busy)
        {
            return;
        }

        if (_listView.SelectedItems.Count == 0 || _listView.SelectedItems[0].Tag is not ResultRow row)
        {
            SetStatus(Strings.Get("K131"), Color.Firebrick);
            return;
        }

        // 用行里记录的 ECID，而不是输入框当前值（避免查询 A 设备后改输入再去下 B 的备份）
        var ecid = row.Ecid;

        using var dialog = new SaveFileDialog
        {
            Title = Strings.Get("K132"),
            FileName = FileNameFor(ecid, row),
            Filter = Strings.Get("K133"),
            DefaultExt = "shsh",
            AddExtension = true,
            OverwritePrompt = true,
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        _downloadCts?.Cancel();
        var downloadCts = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        _downloadCts = downloadCts;
        var token = downloadCts.Token;
        SetBusy(true); // F-1: 单条下载同样置忙，避免与批量下载互相释放 CTS
        try
        {
            var result = await DownloadRowAsync(ecid, row, token);
            if (_closing || IsDisposed) return;
            if (!result.Success || result.Content is null)
            {
                SetStatus(Strings.Get("K134") + result.Message, Color.Firebrick);
                return;
            }

            await ShshDownloader.WriteFileAtomicAsync(dialog.FileName, result.Content, overwrite: true, token);
            if (_closing || IsDisposed) return;
            var size = result.Content.Length.ToString("N0", CultureInfo.InvariantCulture);
            SetStatus(
                Strings.Format("K135", Path.GetFileName(dialog.FileName), size, result.Elapsed.TotalMilliseconds),
                Color.FromArgb(0x1B, 0x6E, 0x2F));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (!_closing && !IsDisposed) SetStatus(Strings.Get("K136"), Color.Firebrick);
        }
        catch (OperationCanceledException)
        {
            if (!_closing && !IsDisposed) SetStatus(Strings.Get("K137"), Color.DimGray);
        }
        catch (Exception ex)
        {
            if (!_closing && !IsDisposed) SetStatus(Strings.Get("K138") + ex.Message, Color.Firebrick);
        }
        finally
        {
            // F-1: 只释放本轮自己的 CTS；字段只在本轮仍是当前值时才清空
            if (ReferenceEquals(_downloadCts, downloadCts))
            {
                _downloadCts = null;
            }

            downloadCts.Dispose();
            SetBusy(false);
        }
    }

    /// <summary>下载文件名：{ProductType}_{版本}_{build}_{ECID}_{来源}.shsh。</summary>
    /// <summary>
    /// 下载文件名：{ProductType}_{版本}_{build}_{ECID}_{来源}。现代设备（A7 及以后）保存为 .shsh2。
    /// </summary>
    private static string FileNameFor(ulong ecid, ResultRow row)
    {
        if (row.Device is { } device)
        {
            return I4Client.BuildShshFileName(ecid, device.ProductType, row.Ios, "i4", device.Tier != DeviceTier.Arm32);
        }

        return I4Client.BuildShshFileName(ecid, row.Cydia!.Model, row.Ios, "cydia");
    }

    /// <summary>按来源分派到对应的下载实现。</summary>
    private async Task<DownloadOutcome> DownloadRowAsync(ulong ecid, ResultRow row, CancellationToken ct)
    {
        if (row.Device is { } device)
        {
            var result = await _client.DownloadShshAsync(ecid, device.ProductType, row.Ios, ct);
            return new DownloadOutcome(result.Success, result.Message, result.Content, result.Elapsed);
        }

        if (row.Cydia is { } cydia)
        {
            var result = await _cydiaClient.DownloadAsync(ecid, cydia, ct);
            return new DownloadOutcome(result.Success, result.Message, result.Content, result.Elapsed);
        }

        return new DownloadOutcome(false, Strings.Get("K139"), null, TimeSpan.Zero);
    }


    /// <summary>查询 Cydia 的备份列表（A7 及以后 / iPhone 5c 已无 Cydia 缓存，按钮会被禁用）。</summary>
    private async Task RunCydiaQueryAsync()
    {
        if (_busy)
        {
            return;
        }

        if (_modelCombo.SelectedItem is not DeviceGroup { CydiaAvailable: true })
        {
            SetStatus(Strings.Get("K140"), Color.Firebrick);
            return;
        }

        if (!EcidParser.TryParse(_ecidBox.Text, out var ecid, out var error))
        {
            SetStatus(Strings.Get("K124") + error, Color.Firebrick);
            _ecidBox.Focus();
            _ecidBox.SelectAll();
            return;
        }

        var cts = BeginOperation();
        var ct = cts.Token;

        SetBusy(true);
        SetStatus(Strings.Format("K141", ecid), Color.FromArgb(0x33, 0x33, 0x33));
        _listView.Items.Clear();
        _rawBox.Clear();
        _paramBox.Clear();

        try
        {
            var result = await _cydiaClient.QueryAsync(ecid, ct);
            if (_closing || IsDisposed || ct.IsCancellationRequested) return;
            RenderCydiaResult(result, ecid);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if (!_closing && !IsDisposed) SetStatus(Strings.Get("K142"), Color.Firebrick);
        }
        catch (OperationCanceledException)
        {
            if (!_closing && !IsDisposed) SetStatus(Strings.Get("K129"), Color.DimGray);
        }
        catch (Exception ex)
        {
            if (_closing || IsDisposed) return;
            SetStatus(Strings.Get("K143") + ex.Message, Color.Firebrick);
            _rawBox.Text = ex.ToString();
        }
        finally
        {
            SetBusy(false);
            EndOperation(cts);
            TryDispatchPendingActivationQuery();
        }
    }

    private void RenderCydiaResult(CydiaQueryResult result, ulong ecid)
    {
        AppendCydiaResult(result, ecid);

        var ms = result.Elapsed.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture);
        if (!result.Success)
        {
            SetStatus(Strings.Format("K146", result.Message, ms), Color.Firebrick);
            return;
        }

        SetStatus(
            result.Items.Count > 0
                ? Strings.Format("K147", result.Items.Count, ms)
                : Strings.Format("K148", ms),
            result.Items.Count > 0 ? Color.FromArgb(0x1B, 0x6E, 0x2F) : Color.FromArgb(0x8A, 0x6D, 0x00));
    }

    private void AppendCydiaResult(CydiaQueryResult result, ulong ecid)
    {
        var cydiaParam = string.Join(
            Environment.NewLine,
            string.Format(Strings.Get("K174"), ecid, ecid),
            Strings.Get("K144"),
            result.RequestUrl);
        _paramBox.Text = string.IsNullOrEmpty(_paramBox.Text)
            ? cydiaParam
            : _paramBox.Text + Environment.NewLine + Environment.NewLine + cydiaParam;

        var cydiaRaw = $"[cydia] success={result.Success} msg={result.Message}{Environment.NewLine}{result.RawResponse}";
        _rawBox.Text = string.IsNullOrEmpty(_rawBox.Text)
            ? result.RawResponse
            : _rawBox.Text + Environment.NewLine + Environment.NewLine + cydiaRaw;
        _rawBox.SelectionStart = 0;

        _listView.BeginUpdate();
        try
        {
            foreach (var item in result.Items)
            {
                _listView.Items.Add(new ListViewItem(
                [
                    "cydia",
                    item.Model,
                    item.Version,
                    item.Extras,
                ])
                {
                    Tag = new ResultRow("cydia", ecid, item.Model, item.Version, null, item),
                });
            }

            if (!result.Success)
            {
                _listView.Items.Add(new ListViewItem([Strings.Get("K145"), "-", "-", result.Message])
                {
                    ForeColor = Color.Firebrick,
                });
            }
        }
        finally
        {
            _listView.EndUpdate();
        }

        UpdateActionStates();
    }

    /// <summary>把结果列表里的所有记录批量下载到指定文件夹。</summary>
    private async Task DownloadAllAsync()
    {
        if (_busy)
        {
            return;
        }

        var rows = CollectRows();
        if (rows.Count == 0)
        {
            SetStatus(Strings.Get("K149"), Color.Firebrick);
            return;
        }

        // 批量按行里记录的 ECID 下载（同一批结果都来自同一次查询）
        var ecid = rows[0].Ecid;

        using var dialog = new FolderBrowserDialog
        {
            Description = Strings.Get("K150"),
            UseDescriptionForTitle = true,
            ShowNewFolderButton = true,
        };

        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        SetBusy(true);
        _downloadCts?.Cancel();
        var batchCts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        _downloadCts = batchCts;
        var token = batchCts.Token;

        try
        {
            var progress = new Progress<(int Index, int Total, string Label)>(p =>
            {
                if (_closing || IsDisposed) return;
                SetStatus(Strings.Format("K151", p.Index + 1, p.Total, p.Label), Color.FromArgb(0x33, 0x33, 0x33));
            });

            var jobs = rows
                .Select(row => new ShshJob(row.ProductType, row.Ios, FileNameFor(ecid, row), row))
                .ToList();

            var batch = await ShshDownloader.RunAsync(
                jobs,
                async (job, downloadToken) =>
                {
                    var outcome = await DownloadRowAsync(ecid, (ResultRow)job.Tag!, downloadToken);
                    return new ShshContent(outcome.Success, outcome.Message, outcome.Content);
                },
                dialog.SelectedPath,
                progress,
                token);
            if (_closing || IsDisposed) return;

            var renamed = batch.Renamed > 0 ? Strings.Format("K152", batch.Renamed) : string.Empty;
            if (batch.Failures.Count == 0)
            {
                SetStatus(
                    Strings.Format("K153", batch.Succeeded, dialog.SelectedPath, renamed),
                    Color.FromArgb(0x1B, 0x6E, 0x2F));
            }
            else
            {
                SetStatus(
                    Strings.Format("K154", batch.Succeeded, batch.Failures.Count, dialog.SelectedPath, renamed),
                    Color.Firebrick);
                MessageBox.Show(
                    this,
                    string.Join(Environment.NewLine, batch.Failures),
                    Strings.Get("K155"),
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            if (!_closing && !IsDisposed) SetStatus(Strings.Get("K156"), Color.Firebrick);
        }
        catch (OperationCanceledException)
        {
            if (!_closing && !IsDisposed) SetStatus(Strings.Get("K157"), Color.DimGray);
        }
        catch (Exception ex)
        {
            if (!_closing && !IsDisposed) SetStatus(Strings.Get("K158") + ex.Message, Color.Firebrick);
        }
        finally
        {
            SetBusy(false);
            if (ReferenceEquals(_downloadCts, batchCts))
            {
                _downloadCts = null;
            }

            batchCts.Dispose();
        }
    }

    private void RenderResults(
        IReadOnlyList<(DeviceModel Device, I4QueryResult Result)> results,
        ulong ecid,
        DeviceGroup group)
    {
        var totalItems = 0;
        var failed = 0;
        var elapsed = TimeSpan.Zero;
        var listRows = new List<ListViewItem>();
        var paramBlocks = new List<string>();
        var rawBlocks = new List<string>();

        foreach (var (device, result) in results)
        {
            elapsed += result.Elapsed;
            totalItems += result.Items.Count;
            if (!result.Success)
            {
                failed++;
            }

            foreach (var item in result.Items)
            {
                listRows.Add(new ListViewItem(
                [
                    "i4",
                    device.ProductType,
                    item.Ios,
                    string.Join("   ", item.Extras),
                ])
                {
                    Tag = new ResultRow("i4", ecid, device.ProductType, item.Ios, device, null),
                });
            }

            if (!result.Success)
            {
                listRows.Add(new ListViewItem([Strings.Get("K159"), device.ProductType, "-", result.Message])
                {
                    ForeColor = Color.Firebrick,
                });
            }

            paramBlocks.Add(string.Join(
                Environment.NewLine,
                $"[{device.ProductType} · {device.MarketingName}]",
                Strings.Get("K175") + result.RequestUrl,
                Strings.Get("K160") + result.PayloadJson,
                Strings.Get("K161") + result.CipherBase64));

            rawBlocks.Add(string.Join(
                Environment.NewLine,
                $"[{device.ProductType} · {device.MarketingName}] success={result.Success} code={result.Code} msg={result.Message}",
                result.RawResponse));
        }

        paramBlocks.Insert(0, Strings.Format("K162", ecid, ecid, group.Name, group.ProductTypes));
        _paramBox.Text = string.Join(Environment.NewLine + Environment.NewLine, paramBlocks);
        _rawBox.Text = string.Join(Environment.NewLine + Environment.NewLine, rawBlocks);
        _rawBox.SelectionStart = 0;

        _listView.BeginUpdate();
        try
        {
            _listView.Items.AddRange(listRows.ToArray());
        }
        finally
        {
            _listView.EndUpdate();
        }

        UpdateActionStates();

        var ms = elapsed.TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture);
        if (failed == 0)
        {
            SetStatus(
                totalItems > 0
                    ? Strings.Format("K163", group.Name, results.Count, totalItems, ms)
                    : Strings.Format("K164", group.Name, results.Count, ms),
                totalItems > 0 ? Color.FromArgb(0x1B, 0x6E, 0x2F) : Color.FromArgb(0x8A, 0x6D, 0x00));
        }
        else
        {
            var firstFailure = results.First(r => !r.Result.Success).Result;
            var headline = failed == results.Count
                ? Strings.Format("K165", results.Count)
                : Strings.Format("K166", results.Count - failed, results.Count, totalItems);
            SetStatus(
                Strings.Format("K167", headline, firstFailure.Message, ms),
                Color.Firebrick);
        }
    }

    private void UpdateEcidPreview()
    {
        if (EcidParser.TryParse(_ecidBox.Text, out var ecid, out _, out var usedDecimal))
        {
            var hex = EcidParser.ToHex16(ecid);
            _ecidPreview.Text = usedDecimal
                ? Strings.Format("K168", ecid, hex)
                : Strings.Format("K169", ecid, hex);
            _ecidPreview.ForeColor = Color.DimGray;
        }
        else if (string.IsNullOrWhiteSpace(_ecidBox.Text))
        {
            _ecidPreview.Text = Strings.Get("K170");
            _ecidPreview.ForeColor = Color.DimGray;
        }
        else
        {
            _ecidPreview.Text = Strings.Get("K171");
            _ecidPreview.ForeColor = Color.Firebrick;
        }
    }

    private void SetStatus(string text, Color color)
    {
        _statusLabel.Text = text;
        _statusLabel.ForeColor = color;
    }

}



















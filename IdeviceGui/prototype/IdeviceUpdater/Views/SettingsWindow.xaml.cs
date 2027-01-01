using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using IdeviceUpdater.Infrastructure;
using IdeviceUpdater.Resources;

namespace IdeviceUpdater.Views;

internal partial class SettingsWindow : Window
{
    private readonly string? _pipeNameOverride;
    private readonly string? _updaterExeOverride;
    private readonly bool _autoStartDaemon;
    private UpdaterConfig _savedConfig = UpdaterConfig.Default;
    private UpdaterCheckResult? _latestResult;
    private bool _loading = true;
    private bool _applying;
    private bool _closed;
    private bool _hasUnsavedChanges;

    internal bool HasUnsavedChangesForTests() => _hasUnsavedChanges;

    public SettingsWindow(
        string? pipeNameOverride = null,
        string? updaterExeOverride = null,
        bool autoStartDaemon = true)
    {
        _pipeNameOverride = pipeNameOverride;
        _updaterExeOverride = updaterExeOverride;
        _autoStartDaemon = autoStartDaemon;

        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();

        AppIconImage.Source = AppTheme.LoadLargeAppIcon(typeof(SettingsWindow).Assembly, minLargePx: 48);
        CurrentVersionText.Text = Strings.Format(
            nameof(Strings.Settings_CurrentVersionFormat),
            UpdaterClient.GetCurrentAppVersion());

        SetControlsBusy(true);
        Loaded += OnLoadedAsync;
    }

    private async void OnLoadedAsync(object sender, RoutedEventArgs e)
    {
        SetControlsBusy(true);
        try
        {
            if (MsixRuntime.IsStoreMode)
            {
                ApplyStoreModeUi();
                _loading = false;
                return;
            }

            await RefreshFromDaemonAsync(overwriteEdits: true);
        }
        catch (Exception ex)
        {
            UpdaterSettings.WriteCrashLog("SettingsWindow.OnLoadedAsync", ex);
            _loading = false;
            if (!_closed)
                SaveStatusText.Text = Strings.Format(nameof(Strings.Settings_CheckFailedFormat), ex.Message);
        }
        finally
        {
            if (!_closed && !_applying)
                SetControlsBusy(false);
        }
    }

    private void ApplyStoreModeUi()
    {
        StoreManagedText.Visibility = Visibility.Visible;
        SettingsCard.Visibility = Visibility.Collapsed;
        ProxyCard.Visibility = Visibility.Collapsed;
        UpdateAvailableBanner.Visibility = Visibility.Collapsed;
        OkButton.Visibility = Visibility.Collapsed;
        ApplyButton.Visibility = Visibility.Collapsed;
        CancelButton.Content = Strings.Settings_Button_Close;
    }

    private async Task RefreshFromDaemonAsync(bool overwriteEdits)
    {
        if (_closed) return;

        var resp = await UpdaterClient.GetStateAsync(
            pipeName: _pipeNameOverride,
            updaterExePath: _updaterExeOverride,
            autoStartDaemon: _autoStartDaemon);

        if (_closed) return;

        if (!resp.Ok || resp.State is null)
        {
            var fallback = await Task.Run(() => UpdaterSettings.LoadSnapshotReadOnly());
            if (_closed) return;
            ApplySnapshotToUi(
                new UpdaterStateSnapshot(
                    UpdaterClient.ProtocolVersion,
                    fallback.Config,
                    fallback.LastResult,
                    fallback.LastCheckedUtc,
                    IsChecking: false,
                    fallback.StateRevision),
                overwriteEdits);
            if (!string.IsNullOrWhiteSpace(resp.Error))
                SaveStatusText.Text = Strings.Format(nameof(Strings.Settings_CheckFailedFormat), resp.Error);
            return;
        }

        ApplySnapshotToUi(resp.State, overwriteEdits);
    }

    private void ApplySnapshotToUi(UpdaterStateSnapshot snapshot, bool overwriteEdits)
    {
        _savedConfig = snapshot.Config.Normalize();
        _latestResult = snapshot.LastResult;

        if (overwriteEdits)
        {
            _loading = true;
            try
            {
                EnabledCheck.IsChecked = _savedConfig.Enabled;
                IntervalDaysBox.Text = _savedConfig.IntervalDays.ToString(CultureInfo.InvariantCulture);
                UpdateUrlBox.Text = _savedConfig.Url;
                SelectProxyMode(_savedConfig.ProxyMode);
                ProxyUrlBox.Text = _savedConfig.ProxyUrl;
                ProxyBypassBox.Text = _savedConfig.ProxyBypass;
                UpdateProxyInputStates();
                _hasUnsavedChanges = false;
            }
            finally
            {
                _loading = false;
            }
        }

        ApplyResultToUi(snapshot.LastResult, snapshot.LastCheckedUtc);
    }

    private void ApplyResultToUi(UpdaterCheckResult? result, DateTimeOffset? lastCheckedUtc)
    {
        LastCheckedText.Text = lastCheckedUtc is null
            ? Strings.Settings_NeverChecked
            : Strings.Format(
                nameof(Strings.Settings_LastCheckedFormat),
                lastCheckedUtc.Value.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));

        if (result is null)
        {
            UpdateAvailableBanner.Visibility = Visibility.Collapsed;
            CheckStatusText.Text = "";
            return;
        }

        if (!result.Ok)
        {
            UpdateAvailableBanner.Visibility = Visibility.Collapsed;
            CheckStatusText.Text = Strings.Format(nameof(Strings.Settings_CheckFailedFormat), result.ErrorMessage ?? "");
            return;
        }

        if (result.IsUpdateAvailable && !string.IsNullOrWhiteSpace(result.LatestVersion))
        {
            UpdateAvailableText.Text = Strings.Format(nameof(Strings.Settings_UpdateAvailableFormat), result.LatestVersion);
            UpdateAvailableBanner.Visibility = Visibility.Visible;
            CheckStatusText.Text = "";
        }
        else
        {
            UpdateAvailableBanner.Visibility = Visibility.Collapsed;
            CheckStatusText.Text = Strings.Format(nameof(Strings.Settings_UpToDateFormat), result.CurrentVersion);
        }
    }

    private void SelectProxyMode(string mode)
    {
        var normalized = UpdaterConfig.NormalizeProxyMode(mode);
        foreach (var item in ProxyModeCombo.Items.OfType<ComboBoxItem>())
        {
            if (string.Equals(item.Tag as string, normalized, StringComparison.OrdinalIgnoreCase))
            {
                ProxyModeCombo.SelectedItem = item;
                return;
            }
        }
        ProxyModeCombo.SelectedIndex = 0;
    }

    private string SelectedProxyMode()
        => (ProxyModeCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? UpdaterConfig.ProxySystem;

    private void UpdateProxyInputStates()
    {
        var manual = string.Equals(SelectedProxyMode(), UpdaterConfig.ProxyManual, StringComparison.Ordinal);
        ProxyUrlBox.IsEnabled = manual;
        ProxyBypassBox.IsEnabled = manual;
    }

    private bool TryBuildConfigFromControls(out UpdaterConfig config, out string? errorMessage)
    {
        if (!int.TryParse(IntervalDaysBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var intervalDays) ||
            intervalDays < UpdaterConfig.MinIntervalDays ||
            intervalDays > UpdaterConfig.MaxIntervalDays)
        {
            config = _savedConfig;
            errorMessage = Strings.Format(
                nameof(Strings.Settings_InvalidIntervalDaysFormat),
                UpdaterConfig.MinIntervalDays,
                UpdaterConfig.MaxIntervalDays);
            return false;
        }

        var mode = SelectedProxyMode();
        var rawProxyUrl = ProxyUrlBox.Text;
        if (string.Equals(mode, UpdaterConfig.ProxyManual, StringComparison.Ordinal) &&
            !UpdaterConfig.TryValidateProxyUrl(rawProxyUrl, out _, out _))
        {
            config = _savedConfig;
            errorMessage = Strings.Settings_InvalidProxyUrl;
            return false;
        }

        config = new UpdaterConfig(
            Enabled: EnabledCheck.IsChecked == true,
            IntervalDays: intervalDays,
            Url: UpdaterConfig.NormalizeUrl(UpdateUrlBox.Text),
            ProxyMode: mode,
            ProxyUrl: UpdaterConfig.NormalizeProxyUrl(rawProxyUrl),
            ProxyBypass: (ProxyBypassBox.Text ?? "").Trim()).Normalize();

        errorMessage = null;
        return true;
    }

    private void UpdateDirtyState()
    {
        if (_loading) return;
        var intervalValid = int.TryParse(IntervalDaysBox.Text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedInterval)
            && parsedInterval >= UpdaterConfig.MinIntervalDays
            && parsedInterval <= UpdaterConfig.MaxIntervalDays;
        var currentRaw = new UpdaterConfig(
            Enabled: EnabledCheck.IsChecked == true,
            IntervalDays: intervalValid ? parsedInterval : -1,
            Url: UpdaterConfig.NormalizeUrl(UpdateUrlBox.Text),
            ProxyMode: SelectedProxyMode(),
            ProxyUrl: (ProxyUrlBox.Text ?? "").Trim(),
            ProxyBypass: (ProxyBypassBox.Text ?? "").Trim());

        var normalizedSaved = _savedConfig.Normalize();
        var dirty = currentRaw.Enabled != normalizedSaved.Enabled ||
                    currentRaw.IntervalDays != normalizedSaved.IntervalDays ||
                    !string.Equals(currentRaw.Url, normalizedSaved.Url, StringComparison.Ordinal) ||
                    !string.Equals(currentRaw.ProxyMode, normalizedSaved.ProxyMode, StringComparison.Ordinal) ||
                    !string.Equals(UpdaterConfig.NormalizeProxyUrl(currentRaw.ProxyUrl), normalizedSaved.ProxyUrl, StringComparison.Ordinal) ||
                    !string.Equals(currentRaw.ProxyBypass, normalizedSaved.ProxyBypass, StringComparison.Ordinal);

        _hasUnsavedChanges = dirty;
        if (dirty)
            SaveStatusText.Text = "";
    }

    private void OnControlEdited(object sender, RoutedEventArgs e)
        => UpdateDirtyState();

    private void OnTextEdited(object sender, TextChangedEventArgs e)
        => UpdateDirtyState();

    private void OnProxyModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        UpdateProxyInputStates();
        UpdateDirtyState();
    }

    private void OnUpdateUrlLostFocus(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _loading = true;
        try
        {
            UpdateUrlBox.Text = UpdaterConfig.NormalizeUrl(UpdateUrlBox.Text);
        }
        finally
        {
            _loading = false;
        }
        UpdateDirtyState();
    }

    private async Task<bool> SaveAsync()
    {
        if (_applying || _closed) return false;
        if (!TryBuildConfigFromControls(out var config, out var validationError))
        {
            SaveStatusText.Text = validationError ?? Strings.Settings_InvalidProxyUrl;
            return false;
        }

        _applying = true;
        SetControlsBusy(true);
        try
        {
            var resp = await UpdaterClient.SaveConfigAsync(
                config,
                pipeName: _pipeNameOverride,
                updaterExePath: _updaterExeOverride,
                autoStartDaemon: _autoStartDaemon);

            if (_closed) return false;

            if (resp.Ok && resp.State is not null)
            {
                ApplySnapshotToUi(resp.State, overwriteEdits: true);
                SaveStatusText.Text = Strings.Settings_SaveOk;
                return true;
            }

            SaveStatusText.Text = Strings.Format(
                nameof(Strings.Settings_SaveFailedFormat),
                resp.Error ?? Strings.Settings_DaemonUnavailable);
            return false;
        }
        catch (Exception ex)
        {
            if (!_closed)
                SaveStatusText.Text = Strings.Format(nameof(Strings.Settings_SaveFailedFormat), ex.Message);
            return false;
        }
        finally
        {
            _applying = false;
            if (!_closed)
            {
                if (Dispatcher.CheckAccess())
                    SetControlsBusy(false);
                else
                    _ = Dispatcher.BeginInvoke(() => { if (!_closed) SetControlsBusy(false); });
            }
        }
    }

    private void SetControlsBusy(bool busy)
    {
        OkButton.IsEnabled = !busy;
        ApplyButton.IsEnabled = !busy;
        CheckNowButton.IsEnabled = !busy;
    }

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        await SaveAsync();
    }

    private async void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (await SaveAsync() && !_closed)
            Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        if (_applying)
        {
            SaveStatusText.Text = Strings.Settings_BusyWaitHint;
            return;
        }
        _hasUnsavedChanges = false;
        Close();
    }

    private async void OnCheckNowClick(object sender, RoutedEventArgs e)
    {
        if (_closed || _applying) return;
        if (!TryBuildConfigFromControls(out var config, out var validationError))
        {
            SaveStatusText.Text = validationError ?? Strings.Settings_InvalidProxyUrl;
            return;
        }

        _applying = true;
        SetControlsBusy(true);
        CheckStatusText.Text = Strings.Settings_Checking;
        SaveStatusText.Text = "";
        try
        {
            var resp = await UpdaterClient.CheckNowAsync(
                config,
                pipeName: _pipeNameOverride,
                updaterExePath: _updaterExeOverride,
                autoStartDaemon: _autoStartDaemon);

            if (_closed) return;
            if (resp.Ok && resp.State is not null)
            {
                ApplySnapshotToUi(resp.State, overwriteEdits: true);
                return;
            }

            CheckStatusText.Text = Strings.Format(
                nameof(Strings.Settings_CheckFailedFormat),
                resp.Error ?? Strings.Settings_DaemonUnavailable);
        }
        catch (Exception ex)
        {
            if (!_closed)
                CheckStatusText.Text = Strings.Format(nameof(Strings.Settings_CheckFailedFormat), ex.Message);
        }
        finally
        {
            _applying = false;
            if (!_closed)
            {
                if (Dispatcher.CheckAccess())
                    SetControlsBusy(false);
                else
                    _ = Dispatcher.BeginInvoke(() => { if (!_closed) SetControlsBusy(false); });
            }
        }
    }

    private async void OnOpenReleasePageClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var url = _latestResult?.ReleaseUrl;
            if (string.IsNullOrWhiteSpace(url))
                url = UpdaterConfig.NormalizeUrl(UpdateUrlBox.Text);

            var (ok, err) = await UpdaterClient.TryOpenReleasePageAsync(url, openProgram: null);
            if (!ok && !_closed)
            {
                SaveStatusText.Text = string.IsNullOrWhiteSpace(err)
                    ? Strings.Settings_LinkInvalid
                    : Strings.Format(nameof(Strings.Settings_OpenLinkFailedFormat), err);
            }
        }
        catch (Exception ex)
        {
            UpdaterSettings.WriteCrashLog("SettingsWindow.OnOpenReleasePageClick", ex);
            if (!_closed)
                SaveStatusText.Text = Strings.Format(nameof(Strings.Settings_OpenLinkFailedFormat), ex.Message);
        }
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (_applying)
        {
            SaveStatusText.Text = Strings.Settings_BusyWaitHint;
            e.Cancel = true;
            return;
        }

        if (_hasUnsavedChanges && !MsixRuntime.IsStoreMode)
        {
            var confirm = AppDialog.Show(
                this,
                Strings.Settings_UnsavedClosePrompt,
                Strings.Settings_Title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }

        _closed = true;
        base.OnClosing(e);
    }
}

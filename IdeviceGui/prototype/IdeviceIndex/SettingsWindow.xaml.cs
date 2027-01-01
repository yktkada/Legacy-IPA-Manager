using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using IdeviceIndex.Resources;
using IdeviceShared;
using Microsoft.Win32;

namespace IdeviceIndex;

public partial class SettingsWindow : Window
{
    private readonly Action<IndexSettingsDraft>? _onApplied;
    private readonly Action<string>? _onIndexImported;
    private readonly Action<UpdaterStateSnapshot>? _onUpdateStateChanged;
    private readonly IReadOnlyList<string> _knownScanRoots;
    private readonly string _programDir;
    private readonly string? _settingsPath;
    private readonly ObservableCollection<SectionItem> _sectionItems = [];
    private readonly ObservableCollection<QueueColumnItem> _queueColumnItems = [];
    private string? _currentDbPath;
    private IndexSettingsDraft _draft;
    private UpdaterStateSnapshot? _latestUpdateState;
    private readonly AboutSyncCoordinator _aboutSync = new();
    private bool _loading;
    private bool _suppressDownloadDirHistoryChanged;
    private bool _applying;
    private bool _dirty;
    private bool _hasAppliedChanges;
    private bool _closed;

    internal SettingsWindow(
        Action<IndexSettingsDraft>? onApplied = null,
        string? currentDbPath = null,
        Action<string>? onIndexImported = null,
        string? settingsPath = null,
        string? programDir = null,
        UpdaterStateSnapshot? initialUpdateState = null,
        Action<UpdaterStateSnapshot>? onUpdateStateChanged = null,
        IReadOnlyList<string>? knownScanRoots = null)
    {
        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();
        _onApplied = onApplied;
        _currentDbPath = string.IsNullOrWhiteSpace(currentDbPath) ? null : currentDbPath;
        _onIndexImported = onIndexImported;
        _onUpdateStateChanged = onUpdateStateChanged;
        _knownScanRoots = knownScanRoots ?? [];
        _settingsPath = settingsPath;
        _programDir = string.IsNullOrWhiteSpace(programDir) ? AppContext.BaseDirectory : programDir;
        _draft = IndexSettingsDraft.Load(_settingsPath, _programDir);
        _latestUpdateState = initialUpdateState;
        _aboutSync.SeedRevision(_latestUpdateState?.StateRevision);

        RightSectionsList.ItemsSource = _sectionItems;
        QueueColumnsList.ItemsSource = _queueColumnItems;
        AboutVersionText.Text = Strings.Format(nameof(Strings.Settings_About_CurrentVersionFormat), UpdaterClient.GetCurrentAppVersion());
        AboutAppIconImage.Source = AppTheme.LoadLargeAppIcon(typeof(SettingsWindow).Assembly);

        var isStore = MsixRuntime.IsStoreMode;
        UpdateSettingsPanel.Visibility = isStore ? Visibility.Collapsed : Visibility.Visible;
        AboutStoreUpdatesText.Visibility = isStore ? Visibility.Visible : Visibility.Collapsed;
        LoadDraftToControls();
        ApplyUpdateStateToUi(_latestUpdateState);
        SettingsFooterHelper.AttachInputDirtyTracking(
            Tabs,
            src => _loading || _closed || ReferenceEquals(src, AllowOutsideWriteCheck) || (src is DependencyObject d && IsInsideListBox(d)),
            MarkDirty);
        UpdateFooterState();
        Loaded += (_, _) => _ = RefreshUpdateStateFromDaemonAsync(ignoreThrottle: true);
        Activated += (_, _) => _ = RefreshUpdateStateFromDaemonAsync(ignoreThrottle: false);
        Closing += OnWindowClosing;
        Closed += (_, _) =>
        {
            _closed = true;
            _aboutSync.Dispose();
        };
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_applying && !_closed) e.Cancel = true;
    }

    private void LoadDraftToControls()
    {
        _loading = true;
        try
        {
            SelectComboTag(LanguageCombo, UiLanguage.NormalizeSetting(_draft.UiLanguageSetting));
            SelectComboTag(ColorModeCombo, ThemeConfig.NormalizeColorMode(_draft.Theme.ColorMode));
            FontSizeBox.Text = ThemeConfig.FormatFontSize(_draft.Theme.FontSize);
            MicaBackdropCheck.IsChecked = _draft.Theme.MicaEnabled;
            ClickSpringCheck.IsChecked = _draft.Theme.ClickSpringEnabled;
            DisplayLimitBox.Text = _draft.DisplayLimit.ToString(CultureInfo.InvariantCulture);
            LoadIconsWhileDraggingCheck.IsChecked = _draft.LoadIconsWhileDragging;
            HighPerformanceScrollingCheck.IsChecked = _draft.HighPerformanceScrolling;
            ScrollPreviewThresholdBox.Text = _draft.ScrollPreviewThresholdRows.ToString(CultureInfo.InvariantCulture);
            ScrollPreviewIntervalBox.Text = _draft.ScrollPreviewIntervalMs.ToString(CultureInfo.InvariantCulture);
            ShowLowIntegrityWarningCheck.IsChecked = !_draft.SuppressLowIntegrityWarning;
            OpenLinkProgramBox.Text = _draft.OpenLinkProgram;
            ExternalDownloaderPathBox.Text = _draft.ExternalDownloaderPath;
            CurrentDbPathBox.Text = string.IsNullOrWhiteSpace(_currentDbPath)
                ? Strings.Status_NoIndexLoaded
                : _currentDbPath;

            _sectionItems.Clear();
            foreach (var sec in _draft.RightSections.OrderBy(s => s.Order))
                _sectionItems.Add(new SectionItem(sec.Section, sec.Visible));

            _queueColumnItems.Clear();
            foreach (var col in _draft.QueueColumns.OrderBy(c => c.Order))
                _queueColumnItems.Add(new QueueColumnItem(col.Column, col.Visible));

            var dl = _draft.Download;
            DownloadDirBox.Text = dl.Dir;
            RefreshDownloadDirHistoryCombo(dl.Dir);
            RememberLastDirCheck.IsChecked = dl.RememberLastDir;
            ConnectionsBox.Text = dl.Connections.ToString(CultureInfo.InvariantCulture);
            SplitsBox.Text = dl.Splits.ToString(CultureInfo.InvariantCulture);
            MinSplitSizeBox.Text = dl.MinSplitSize;
            ConcurrencyBox.Text = dl.Concurrency.ToString(CultureInfo.InvariantCulture);
            SpeedLimitBox.Text = dl.SpeedLimit;
            PerTaskSpeedLimitBox.Text = dl.PerTaskSpeedLimit;
            RetryTimesBox.Text = dl.RetryTimes.ToString(CultureInfo.InvariantCulture);
            RetryWaitBox.Text = dl.RetryWait.ToString(CultureInfo.InvariantCulture);
            TimeoutBox.Text = dl.Timeout.ToString(CultureInfo.InvariantCulture);
            ContinueCheck.IsChecked = dl.Continue;

            SelectComboTag(ProxyModeCombo, dl.ProxyMode);
            ProxyUrlBox.Text = dl.ProxyUrl;
            ProxyBypassBox.Text = dl.ProxyBypass;
            UserAgentBox.Text = dl.UserAgent;

            SelectComboTag(SessionDirModeCombo, dl.SessionDirMode);
            SessionDirCustomBox.Text = dl.SessionDirCustom;
            SelectComboTag(ControlFileModeCombo, dl.ControlFileMode);

            KeepPartFilesCheck.IsChecked = dl.KeepPartFiles;
            PartTtlHoursBox.Text = dl.PartTtlHours.ToString(CultureInfo.InvariantCulture);
            SpaceMarginMbBox.Text = dl.SpaceMarginMB.ToString(CultureInfo.InvariantCulture);
            MaxFileSizeMbBox.Text = dl.MaxFileSizeMB.ToString(CultureInfo.InvariantCulture);

            AutoImportCheck.IsChecked = dl.AutoImport;
            AutoRefreshFallbackCheck.IsChecked = dl.AutoRefreshFallback;
            OpenFolderWhenDoneCheck.IsChecked = dl.OpenFolderWhenDone;

            AllowOutsideWriteCheck.IsChecked = _draft.AllowOutsideProgramDirWrite;
        }
        finally
        {
            _loading = false;
        }

        UpdateDependentControlsState();
    }

    private bool TryValidateNumericInputs(out string? errorMessage)
    {
        static bool ValidateMin(string? raw, string label, int min, out string? error)
        {
            if (int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min)
            {
                error = null;
                return true;
            }
            error = Strings.Format(nameof(Strings.Settings_Validation_IntMinFormat), label, min);
            return false;
        }

        static bool ValidateRange(string? raw, string label, int min, int max, out string? error)
        {
            if (int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max)
            {
                error = null;
                return true;
            }
            error = Strings.Format(nameof(Strings.Settings_Validation_IntRangeFormat), label, min, max);
            return false;
        }

        if (!ValidateMin(DisplayLimitBox.Text, Strings.Settings_General_DisplayLimit, 0, out errorMessage)) return false;
        if (!ThemeConfig.TryParseFontSize(FontSizeBox.Text, out var fontSizeVal))
        {
            errorMessage = Strings.Format(nameof(Strings.Settings_Validation_IntRangeFormat), Strings.Settings_Appearance_FontSize, (int)ThemeConfig.MinFontSize, (int)ThemeConfig.MaxFontSize);
            return false;
        }
        if (!ValidateRange(ScrollPreviewThresholdBox.Text, Strings.Settings_General_ScrollPreviewThreshold, DeferredScrollPreviewController.MinSpeedThreshold, DeferredScrollPreviewController.MaxSpeedThreshold, out errorMessage)) return false;
        if (!ValidateRange(ScrollPreviewIntervalBox.Text, Strings.Settings_General_ScrollPreviewInterval, DeferredScrollPreviewController.MinPreviewIntervalMs, DeferredScrollPreviewController.MaxPreviewIntervalMs, out errorMessage)) return false;
        if (!ValidateRange(ConnectionsBox.Text, Strings.Settings_Download_Connections, 1, 16, out errorMessage)) return false;
        if (!ValidateRange(SplitsBox.Text, Strings.Settings_Download_Splits, 1, 16, out errorMessage)) return false;
        if (!ValidateRange(ConcurrencyBox.Text, Strings.Settings_Download_Concurrency, DownloadSettings.MinConcurrency, DownloadSettings.MaxConcurrency, out errorMessage)) return false;
        if (!ValidateRange(RetryTimesBox.Text, Strings.Settings_Download_RetryTimes, 0, 10, out errorMessage)) return false;
        if (!ValidateRange(RetryWaitBox.Text, Strings.Settings_Download_RetryWait, 1, 120, out errorMessage)) return false;
        if (!ValidateRange(TimeoutBox.Text, Strings.Settings_Download_Timeout, DownloadSettings.MinTimeoutSeconds, DownloadSettings.MaxTimeoutSeconds, out errorMessage)) return false;
        if (!ValidateRange(PartTtlHoursBox.Text, Strings.Settings_Storage_PartTtlHours, 1, 720, out errorMessage)) return false;
        if (!ValidateRange(SpaceMarginMbBox.Text, Strings.Settings_Storage_SpaceMarginMb, 0, 1024, out errorMessage)) return false;
        if (!ValidateMin(MaxFileSizeMbBox.Text, Strings.Settings_Storage_MaxFileSizeMb, 0, out errorMessage)) return false;

        errorMessage = null;
        return true;
    }

    private void ReadControlsToDraft()
    {
        _draft.UiLanguageSetting = UiLanguage.NormalizeSetting(GetSelectedComboTag(LanguageCombo, UiLanguage.SystemSetting));
        _draft.Theme = new ThemeConfig(
            ThemeConfig.StyleFluent,
            ThemeConfig.NormalizeColorMode(GetSelectedComboTag(ColorModeCombo, ThemeConfig.ColorSystem)),
            MicaBackdropCheck.IsChecked == true,
            ClickSpringCheck.IsChecked == true,
            ThemeConfig.ParseFontSize(FontSizeBox.Text, _draft.Theme.FontSize)).Normalize();
        _draft.DisplayLimit = IndexerSettings.ParseDisplayLimit(DisplayLimitBox.Text);
        _draft.LoadIconsWhileDragging = LoadIconsWhileDraggingCheck.IsChecked == true;
        _draft.HighPerformanceScrolling = HighPerformanceScrollingCheck.IsChecked == true;
        _draft.ScrollPreviewThresholdRows = IndexerSettings.ParseScrollPreviewThreshold(ScrollPreviewThresholdBox.Text, _draft.ScrollPreviewThresholdRows);
        _draft.ScrollPreviewIntervalMs = IndexerSettings.ParseScrollPreviewInterval(ScrollPreviewIntervalBox.Text, _draft.ScrollPreviewIntervalMs);
        _draft.SuppressLowIntegrityWarning = ShowLowIntegrityWarningCheck.IsChecked != true;
        _draft.OpenLinkProgram = (OpenLinkProgramBox.Text ?? "").Trim();
        _draft.ExternalDownloaderPath = (ExternalDownloaderPathBox.Text ?? "").Trim();

        var sections = new List<RightSectionSetting>(_sectionItems.Count);
        for (var i = 0; i < _sectionItems.Count; i++)
            sections.Add(new RightSectionSetting(_sectionItems[i].Section, _sectionItems[i].Visible, i));
        _draft.RightSections = sections;

        var cols = new List<DownloadQueueColumnSetting>(_queueColumnItems.Count);
        for (var i = 0; i < _queueColumnItems.Count; i++)
            cols.Add(new DownloadQueueColumnSetting(_queueColumnItems[i].Column, _queueColumnItems[i].Visible, i));
        _draft.QueueColumns = cols;

        _draft.Download = IndexSettingsDraft.NormalizeFromInputs(
            dir: DownloadDirBox.Text,
            rememberLastDir: RememberLastDirCheck.IsChecked == true,
            connectionsText: ConnectionsBox.Text,
            splitsText: SplitsBox.Text,
            minSplitSize: MinSplitSizeBox.Text,
            concurrencyText: ConcurrencyBox.Text,
            speedLimit: SpeedLimitBox.Text,
            perTaskSpeedLimit: PerTaskSpeedLimitBox.Text,
            retryTimesText: RetryTimesBox.Text,
            retryWaitText: RetryWaitBox.Text,
            timeoutText: TimeoutBox.Text,
            continueDownload: ContinueCheck.IsChecked == true,
            proxyMode: GetSelectedComboTag(ProxyModeCombo, DownloadSettings.ProxySystem),
            proxyUrl: ProxyUrlBox.Text,
            proxyBypass: ProxyBypassBox.Text,
            userAgent: UserAgentBox.Text,
            sessionDirMode: GetSelectedComboTag(SessionDirModeCombo, DownloadSettings.SessionProgram),
            sessionDirCustom: SessionDirCustomBox.Text,
            controlFileMode: GetSelectedComboTag(ControlFileModeCombo, DownloadSettings.ControlSameAsPart),
            keepPartFiles: KeepPartFilesCheck.IsChecked == true,
            partTtlHoursText: PartTtlHoursBox.Text,
            spaceMarginMbText: SpaceMarginMbBox.Text,
            maxFileSizeMbText: MaxFileSizeMbBox.Text,
            autoImport: AutoImportCheck.IsChecked == true,
            autoRefreshFallback: AutoRefreshFallbackCheck.IsChecked == true,
            openFolderWhenDone: OpenFolderWhenDoneCheck.IsChecked == true,
            programDir: _programDir);

        _draft.AllowOutsideProgramDirWrite = AllowOutsideWriteCheck.IsChecked == true;
    }

    private void UpdateDependentControlsState()
    {
        var proxyMode = GetSelectedComboTag(ProxyModeCombo, DownloadSettings.ProxySystem);
        ProxyUrlBox.IsEnabled = string.Equals(proxyMode, DownloadSettings.ProxyManual, StringComparison.Ordinal);

        var sessionMode = GetSelectedComboTag(SessionDirModeCombo, DownloadSettings.SessionProgram);
        var isCustomSession = string.Equals(sessionMode, DownloadSettings.SessionCustom, StringComparison.Ordinal);
        SessionDirCustomBox.IsEnabled = isCustomSession;
        BrowseSessionDirButton.IsEnabled = isCustomSession;
    }

    private void OnProxyModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading) UpdateDependentControlsState();
    }

    private void OnSessionDirModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading) UpdateDependentControlsState();
    }

    private void OnAllowOutsideWriteClick(object sender, RoutedEventArgs e)
    {
        if (_loading || _closed) return;
        if (AllowOutsideWriteCheck.IsChecked != true)
        {
            MarkDirty();
            return;
        }

        var dialog = new ConfirmOutsideWriteWindow { Owner = this };
        if (dialog.ShowDialog() != true)
        {
            _loading = true;
            try
            {
                AllowOutsideWriteCheck.IsChecked = false;
            }
            finally
            {
                _loading = false;
            }
            return;
        }

        MarkDirty();
    }

    private void OnBrowseDownloadDirClick(object sender, RoutedEventArgs e)
    {
        var fallbackRoot = IndexerSettings.GetWritableRoot();
        var dialog = new OpenFolderDialog
        {
            InitialDirectory = string.IsNullOrWhiteSpace(DownloadDirBox.Text) ? fallbackRoot : DownloadDirBox.Text,
        };
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
        {
            DownloadDirBox.Text = dialog.FolderName;
            RefreshDownloadDirHistoryCombo(dialog.FolderName);
        }
    }

    private void OnDownloadDirHistorySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _suppressDownloadDirHistoryChanged) return;
        if (DownloadDirHistoryCombo.SelectedItem is not MainWindow.DownloadDirOption chosen || string.IsNullOrWhiteSpace(chosen.FullPath))
            return;
        DownloadDirBox.Text = chosen.FullPath;
        MarkDirty();
    }

    private void RefreshDownloadDirHistoryCombo(string activeDir)
    {
        var choices = MainWindow.BuildDownloadDirChoices(activeDir, _knownScanRoots, _programDir);
        var options = choices
            .Select(c => new MainWindow.DownloadDirOption(c, MainWindow.FormatDownloadDirDisplay(c, _programDir)))
            .ToList();
        _suppressDownloadDirHistoryChanged = true;
        try
        {
            DownloadDirHistoryCombo.ItemsSource = options;
            var match = options.FirstOrDefault(c => string.Equals(c.FullPath, activeDir, StringComparison.OrdinalIgnoreCase));
            DownloadDirHistoryCombo.SelectedItem = match ?? options.FirstOrDefault();
        }
        finally
        {
            _suppressDownloadDirHistoryChanged = false;
        }
    }

    private void OnBrowseSessionDirClick(object sender, RoutedEventArgs e)
    {
        var fallbackRoot = IndexerSettings.GetWritableRoot();
        var dialog = new OpenFolderDialog
        {
            InitialDirectory = string.IsNullOrWhiteSpace(SessionDirCustomBox.Text) ? fallbackRoot : SessionDirCustomBox.Text,
        };
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
            SessionDirCustomBox.Text = dialog.FolderName;
    }

    private void OnBrowseOpenLinkProgramClick(object sender, RoutedEventArgs e)
    {
        var initialDir = AppContext.BaseDirectory;
        var current = (OpenLinkProgramBox.Text ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(current))
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(current));
                if (!string.IsNullOrWhiteSpace(dir)) initialDir = dir;
            }
            catch
            {
                // Keep default directory
            }
        }

        var dialog = new OpenFileDialog
        {
            Title = Strings.Links_ChooseProgramDialogTitle,
            Filter = Strings.Links_ExecutableFilter,
            CheckFileExists = true,
            InitialDirectory = initialDir,
        };
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
            OpenLinkProgramBox.Text = dialog.FileName;
    }

    private void OnClearOpenLinkProgramClick(object sender, RoutedEventArgs e)
    {
        OpenLinkProgramBox.Text = "";
    }

    private void OnBrowseExternalDownloaderClick(object sender, RoutedEventArgs e)
    {
        var initialDir = AppContext.BaseDirectory;
        var current = (ExternalDownloaderPathBox.Text ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(current))
        {
            try
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(current));
                if (!string.IsNullOrWhiteSpace(dir)) initialDir = dir;
            }
            catch
            {
                // Keep default directory
            }
        }

        var dialog = new OpenFileDialog
        {
            Title = Strings.Links_ChooseExternalDownloaderDialogTitle,
            Filter = Strings.Links_ExecutableFilter,
            CheckFileExists = true,
            InitialDirectory = initialDir,
        };
        if (dialog.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dialog.FileName))
            ExternalDownloaderPathBox.Text = dialog.FileName;
    }

    private void OnClearExternalDownloaderClick(object sender, RoutedEventArgs e)
    {
        ExternalDownloaderPathBox.Text = "";
    }

    private void OnImportIndexClick(object sender, RoutedEventArgs e)
    {
        var defaultPath = IndexImporter.DefaultDbPath(_programDir);
        var isExternal = !string.IsNullOrWhiteSpace(_currentDbPath) &&
                         !string.Equals(Path.GetFullPath(_currentDbPath), Path.GetFullPath(defaultPath), StringComparison.OrdinalIgnoreCase);
        var dlg = new IndexImportWindow(
            _programDir,
            _currentDbPath,
            isExternal,
            _settingsPath,
            importedPath =>
            {
                _currentDbPath = importedPath;
                CurrentDbPathBox.Text = importedPath;
                _onIndexImported?.Invoke(importedPath);
            },
            owner: this);
        dlg.ShowDialog();
    }

    private UpdaterAboutUiTargets CreateUpdateTargets() => new(
        AboutUpdateBanner,
        AboutUpdateAvailableText,
        AboutUpdateStatusText,
        AboutLastCheckedText,
        CheckUpdateNowButton);

    private static UpdaterAboutUiLabels CreateUpdateLabels() => new(
        Strings.Settings_About_Checking,
        Strings.Settings_About_CheckFailedFormat,
        Strings.Settings_About_LaunchUpdaterFailedFormat,
        Strings.Settings_About_LastCheckedFormat,
        Strings.Settings_About_UpdateAvailableFormat,
        Strings.Settings_About_UpToDateFormat);

    private void UpdateSyncedState(UpdaterStateSnapshot state)
    {
        _latestUpdateState = state;
        _onUpdateStateChanged?.Invoke(state);
    }

    private Task RefreshUpdateStateFromDaemonAsync(bool ignoreThrottle)
        => UpdaterAboutUiHelper.RefreshStateAsync(
            CreateUpdateTargets(),
            CreateUpdateLabels(),
            () => !_closed,
            UpdateSyncedState,
            coordinator: _aboutSync,
            ignoreThrottle: ignoreThrottle);

    private async void OnCheckUpdateNowClick(object sender, RoutedEventArgs e)
        => await UpdaterAboutUiHelper.CheckNowAsync(
            CreateUpdateTargets(),
            CreateUpdateLabels(),
            () => !_closed,
            UpdateSyncedState,
            coordinator: _aboutSync);

    private async void OnOpenUpdaterSettingsClick(object sender, RoutedEventArgs e)
        => await UpdaterAboutUiHelper.OpenUpdaterSettingsAsync(
            CreateUpdateTargets(),
            CreateUpdateLabels(),
            () => !_closed,
            language: UiLanguage.NormalizeSetting(_draft.UiLanguageSetting),
            themeStyle: _draft.Theme.Style,
            colorMode: _draft.Theme.ColorMode);

    private void ApplyUpdateStateToUi(UpdaterStateSnapshot? state)
        => UpdaterAboutUiHelper.ApplyState(CreateUpdateTargets(), CreateUpdateLabels(), state);

    private async void OnOpenReleasePageClick(object sender, RoutedEventArgs e)
        => await UpdaterAboutUiHelper.OpenReleasePageAsync(
            CreateUpdateTargets(),
            () => !_closed,
            _latestUpdateState,
            openProgram: OpenLinkProgramBox.Text);

    private void OnOpenPrimaryLicenseLinkClick(object sender, RoutedEventArgs e)
        => IdeviceShared.LicenseDialogWindow.ShowPrimaryLicense(
            this,
            Strings.License_PrimaryDialog_Title,
            Strings.License_PrimaryDialog_Header,
            Strings.License_PrimaryDialog_Fallback,
            Strings.License_PrimaryDialog_OpenFile,
            Strings.License_Dialog_Close,
            Strings.License_Dialog_MissingPathFormat,
            Strings.License_Dialog_OpenFileFailedFormat,
            Strings.License_Dialog_CopyAll,
            Strings.License_Dialog_Copied);

    private void OnOpenThirdPartyLicensesLinkClick(object sender, RoutedEventArgs e)
        => IdeviceShared.LicenseDialogWindow.ShowThirdPartyNotices(
            this,
            Strings.License_ThirdPartyDialog_Title,
            Strings.License_ThirdPartyDialog_Header,
            Strings.License_ThirdPartyDialog_Body,
            Strings.License_ThirdPartyDialog_OpenFolder,
            Strings.License_Dialog_Close,
            Strings.License_Dialog_MissingPathFormat,
            Strings.License_Dialog_CopyAll,
            Strings.License_Dialog_Copied,
            Strings.Main_Status_OpenFilePathLowIntegrityFormat,
            Strings.Main_Status_OpenFilePathFailedFormat);

    private void OnListCheckBoxClick(object sender, RoutedEventArgs e)
    {
        MarkDirty();
        var current = sender as DependencyObject;
        while (current is not null)
        {
            if (current is ListBoxItem item)
            {
                item.IsSelected = true;
                return;
            }
            current = VisualTreeHelper.GetParent(current);
        }
    }

    private static bool IsInsideListBox(DependencyObject? node)
    {
        while (node is not null)
        {
            if (node is ListBox) return true;
            node = VisualTreeHelper.GetParent(node);
        }
        return false;
    }

    private void OnSectionMoveUpClick(object sender, RoutedEventArgs e) => MoveListItem(_sectionItems, RightSectionsList, -1);

    private void OnSectionMoveDownClick(object sender, RoutedEventArgs e) => MoveListItem(_sectionItems, RightSectionsList, 1);

    private void OnQueueColumnMoveUpClick(object sender, RoutedEventArgs e) => MoveListItem(_queueColumnItems, QueueColumnsList, -1);

    private void OnQueueColumnMoveDownClick(object sender, RoutedEventArgs e) => MoveListItem(_queueColumnItems, QueueColumnsList, 1);

    private void MoveListItem<T>(ObservableCollection<T> items, ListBox listBox, int delta)
    {
        var index = listBox.SelectedIndex;
        var target = index + delta;
        if (index < 0 || target < 0 || target >= items.Count) return;

        items.Move(index, target);
        listBox.SelectedIndex = target;
        MarkDirty();
    }

    private void OnResetAllSettingsClick(object sender, RoutedEventArgs e)
    {
        var confirm = AppDialog.Show(
            this,
            Strings.Settings_Troubleshoot_ResetAllConfirm,
            Title,
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        ReadControlsToDraft();
        _draft.ResetAll(_programDir);
        LoadDraftToControls();
        MarkDirty();
    }

    private async void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (_closed || _applying) return;
        _applying = true;
        SetButtonsEnabled(false);
        try
        {
            if (!await ApplyAndSaveAsync())
                return;
            _applying = false;
            _closed = true;
            if (IsVisible) Close();
        }
        catch (Exception ex)
        {
            AppDialog.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _applying = false;
            if (!_closed) SetButtonsEnabled(true);
        }
    }

    private async void OnApplyClick(object sender, RoutedEventArgs e)
    {
        if (_closed || _applying) return;
        _applying = true;
        SetButtonsEnabled(false);
        try
        {
            await ApplyAndSaveAsync();
        }
        catch (Exception ex)
        {
            AppDialog.Show(this, ex.Message, Title, MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _applying = false;
            if (!_closed) SetButtonsEnabled(true);
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private async Task<bool> ApplyAndSaveAsync()
    {
        if (_closed) return false;
        if (!TryValidateNumericInputs(out var validationError))
        {
            ApplyStatusText.Text = validationError ?? "";
            ApplyStatusText.SetResourceReference(TextBlock.ForegroundProperty, "Theme_ErrorTextBrush");
            ApplyStatusText.Visibility = Visibility.Visible;
            return false;
        }
        ReadControlsToDraft();
        var snapshot = _draft.Clone();
        await Task.Run(() => snapshot.Save(_settingsPath, _programDir));
        if (_closed) return false;

        _draft = snapshot;
        LoadDraftToControls();
        var wasLoading = _loading;
        _loading = true;
        try
        {
            _onApplied?.Invoke(snapshot.Clone());
        }
        finally
        {
            _loading = wasLoading;
        }
        _dirty = false;
        _hasAppliedChanges = true;
        ApplyStatusText.SetResourceReference(TextBlock.ForegroundProperty, "Theme_TextSecondaryBrush");
        UpdateFooterState();
        return true;
    }

    private void MarkDirty()
    {
        if (_loading || _closed) return;
        _dirty = true;
        ApplyStatusText.SetResourceReference(TextBlock.ForegroundProperty, "Theme_TextSecondaryBrush");
        UpdateFooterState();
    }

    private void UpdateFooterState()
    {
        SettingsFooterHelper.UpdateFooterState(
            OkButton,
            ApplyButton,
            CancelButton,
            ApplyStatusText,
            isBusy: _applying,
            isDirty: _dirty,
            hasApplied: _hasAppliedChanges,
            cancelText: Strings.Settings_Button_Cancel,
            closeText: Strings.Settings_Button_Close,
            appliedText: Strings.Settings_Status_Applied);
    }

    private void SetButtonsEnabled(bool enabled)
    {
        if (!enabled)
        {
            OkButton.IsEnabled = false;
            ApplyButton.IsEnabled = false;
            return;
        }
        UpdateFooterState();
    }

    private static void SelectComboTag(ComboBox combo, string tag)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private static string GetSelectedComboTag(ComboBox combo, string fallback)
        => (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? fallback;

    private sealed class SectionItem(RightSection section, bool visible)
    {
        public RightSection Section { get; } = section;
        public bool Visible { get; set; } = visible;
        public string Label => IndexLayoutStore.Header(Section);
        public string Name => Label;
    }

    private sealed class QueueColumnItem(DownloadQueueColumn column, bool visible)
    {
        public DownloadQueueColumn Column { get; } = column;
        public bool Visible { get; set; } = visible;
        public string Label => DownloadQueueColumns.Header(Column);
        public string Name => Label;
    }
}

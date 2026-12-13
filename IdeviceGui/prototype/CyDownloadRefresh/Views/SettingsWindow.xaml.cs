using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Infrastructure;
using CyDownloadRefresh.Resources;
using CyDownloadRefresh.ViewModels;
using IdeviceShared;

namespace CyDownloadRefresh.Views;

public partial class SettingsWindow : Window
{
    private readonly CyDownloadMainViewModel _vm;
    private readonly Action<UpdaterStateSnapshot>? _onUpdateStateChanged;
    private readonly IReadOnlyList<TargetProfile> _presets = BuiltInTargets.All();
    private string _savedFluentColorMode = ThemeConfig.ColorSystem;
    private UpdaterStateSnapshot? _latestUpdateState;
    private bool _loading;
    private bool _closed;
    private bool _dirty;
    private bool _hasAppliedChanges;

    internal bool HasAppliedChanges => _hasAppliedChanges;

    internal SettingsWindow(
        CyDownloadMainViewModel vm,
        int initialTabIndex = 0,
        UpdaterStateSnapshot? initialUpdateState = null,
        Action<UpdaterStateSnapshot>? onUpdateStateChanged = null)
    {
        _vm = vm;
        _latestUpdateState = initialUpdateState;
        _onUpdateStateChanged = onUpdateStateChanged;
        AppTheme.EnsureForWindow(this);
        InitializeComponent();

        AboutIconImage.Source = AppTheme.LoadLargeAppIcon(typeof(SettingsWindow).Assembly);
        var ver = UpdaterClient.GetCurrentAppVersion();
        AboutVersionText.Text = string.Format(CultureInfo.InvariantCulture, Strings.Settings_About_VersionFormat, ver);

        LoadPresets();
        LoadFromSettings(vm.Settings);
        if (Tabs.Items.Count > 0)
            Tabs.SelectedIndex = Math.Clamp(initialTabIndex, 0, Tabs.Items.Count - 1);
        SettingsFooterHelper.AttachInputDirtyTracking(Tabs, _ => _loading || _closed, MarkDirty);

        var isStore = MsixRuntime.IsStoreMode;
        AboutUpdateActionsPanel.Visibility = isStore ? Visibility.Collapsed : Visibility.Visible;
        AboutStoreUpdatesText.Visibility = isStore ? Visibility.Visible : Visibility.Collapsed;
        ApplyUpdateStateToUi(_latestUpdateState);
        Loaded += (_, _) => _ = RefreshUpdateStateFromDaemonAsync();
        Activated += (_, _) => _ = RefreshUpdateStateFromDaemonAsync();
        UpdateFooterState();
    }

    private void LoadPresets()
    {
        TargetPresetCombo.Items.Clear();
        foreach (var p in _presets)
            TargetPresetCombo.Items.Add(p.Describe());
        TargetPresetCombo.Items.Add(Strings.Target_CustomLabel);
    }

    private void LoadFromSettings(AppSettings s)
    {
        _loading = true;
        try
        {
            var matched = BuiltInTargets.Match(s.TargetProfile);
            if (matched is not null)
            {
                var idx = _presets.ToList().FindIndex(p => p == matched);
                TargetPresetCombo.SelectedIndex = idx >= 0 ? idx : _presets.Count;
            }
            else
            {
                TargetPresetCombo.SelectedIndex = _presets.Count;
            }

            ProductTypeBox.Text = s.Target.ProductType;
            IosVersionBox.Text = s.Target.IosVersion;
            BuildVersionBox.Text = s.Target.BuildVersion ?? "";
            CfVersionBox.Text = s.Target.CfVersion ?? "";
            KernelVersionBox.Text = s.Target.KernelVersion ?? "";
            ArchesBox.Text = string.Join(", ", s.Target.Arches);
            SelectComboTag(BaseModeCombo, s.BaseMode);
            MaxNodesBox.Text = s.MaxNodes.ToString(CultureInfo.InvariantCulture);
            MaxCandidatesBox.Text = s.MaxCandidatesPerName.ToString(CultureInfo.InvariantCulture);

            HttpNoProgressBox.Text = s.HttpNoProgressSeconds.ToString(CultureInfo.InvariantCulture);
            HttpTotalMinutesBox.Text = s.HttpTotalMinutes.ToString(CultureInfo.InvariantCulture);
            MaxParallelBox.Text = s.MaxParallelDownloads.ToString(CultureInfo.InvariantCulture);
            MaxPerRepoBox.Text = s.MaxPerRepoConcurrency.ToString(CultureInfo.InvariantCulture);

            MergeSameGroupsCheck.IsChecked = s.MergeSameGroups;
            ArchiveDirBox.Text = AppPaths.ArchiveDirectory;
            LogsDirBox.Text = AppPaths.LogsDirectory;

            _savedFluentColorMode = ThemeConfig.NormalizeColorMode(s.ColorMode);
            SelectComboTag(ThemeStyleCombo, ThemeConfig.NormalizeStyle(s.ThemeStyle));
            MicaBackdropCheck.IsChecked = s.MicaEnabled;
            ClickSpringCheck.IsChecked = s.ClickSpringEnabled;
            SelectComboTag(LanguageCombo, UiLanguage.NormalizeSetting(s.Language));
            UpdateAppearanceControlsState();
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnTargetPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _closed) return;
        var idx = TargetPresetCombo.SelectedIndex;
        if (idx == _presets.Count)
        {
            ProductTypeBox.Focus();
            ProductTypeBox.SelectAll();
            return;
        }
        if (idx < 0 || idx > _presets.Count) return;

        var p = _presets[idx];
        _loading = true;
        try
        {
            ProductTypeBox.Text = p.ProductType;
            IosVersionBox.Text = p.IosVersion;
            BuildVersionBox.Text = p.BuildVersion ?? "";
            CfVersionBox.Text = p.CfVersion ?? "";
            KernelVersionBox.Text = p.KernelVersion ?? "";
            ArchesBox.Text = string.Join(", ", p.Arches);
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnTargetFieldTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_loading || _closed) return;
        var probe = BuildTargetSettings(_vm.Settings.Target).ToProfile();
        var matched = BuiltInTargets.Match(probe);
        var nextIndex = _presets.Count;
        if (matched is not null)
        {
            var idx = _presets.ToList().FindIndex(p => p == matched);
            if (idx >= 0) nextIndex = idx;
        }

        if (TargetPresetCombo.SelectedIndex == nextIndex) return;
        _loading = true;
        try
        {
            TargetPresetCombo.SelectedIndex = nextIndex;
        }
        finally
        {
            _loading = false;
        }
    }

    private void OnThemeStyleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading && !_closed) UpdateAppearanceControlsState();
    }

    private void OnColorModeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || _closed) return;
        var style = GetSelectedComboTag(ThemeStyleCombo, ThemeConfig.StyleFluent);
        if (string.Equals(style, ThemeConfig.StyleFluent, StringComparison.Ordinal))
            _savedFluentColorMode = ThemeConfig.NormalizeColorMode(GetSelectedComboTag(ColorModeCombo, ThemeConfig.ColorSystem));
    }

    private void UpdateAppearanceControlsState()
    {
        var style = GetSelectedComboTag(ThemeStyleCombo, ThemeConfig.StyleFluent);
        var isFluent = string.Equals(style, ThemeConfig.StyleFluent, StringComparison.Ordinal);

        ColorModeCombo.IsEnabled = isFluent;
        MicaBackdropCheck.IsEnabled = isFluent;
        ClickSpringCheck.IsEnabled = isFluent;
        LegacyHintText.Visibility = isFluent ? Visibility.Collapsed : Visibility.Visible;

        var wasLoading = _loading;
        _loading = true;
        try
        {
            SelectComboTag(ColorModeCombo, isFluent ? _savedFluentColorMode : ThemeConfig.ColorLight);
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    private AppSettings BuildUpdatedSettings()
    {
        var current = _vm.Settings;
        var style = GetSelectedComboTag(ThemeStyleCombo, ThemeConfig.StyleFluent);
        var colorMode = string.Equals(style, ThemeConfig.StyleFluent, StringComparison.Ordinal)
            ? GetSelectedComboTag(ColorModeCombo, ThemeConfig.ColorSystem)
            : _savedFluentColorMode;

        var target = BuildTargetSettings(current.Target);

        return (current with
        {
            Target = target,
            BaseMode = GetSelectedComboTag(BaseModeCombo, "preset"),
            MaxNodes = ParseInt(MaxNodesBox.Text, current.MaxNodes),
            MaxCandidatesPerName = ParseInt(MaxCandidatesBox.Text, current.MaxCandidatesPerName),
            HttpNoProgressSeconds = ParseInt(HttpNoProgressBox.Text, current.HttpNoProgressSeconds),
            HttpTotalMinutes = ParseInt(HttpTotalMinutesBox.Text, current.HttpTotalMinutes),
            MaxParallelDownloads = ParseInt(MaxParallelBox.Text, current.MaxParallelDownloads),
            MaxPerRepoConcurrency = ParseInt(MaxPerRepoBox.Text, current.MaxPerRepoConcurrency),
            MergeSameGroups = MergeSameGroupsCheck.IsChecked != false,
            LibraryBundleMode = MergeSameGroupsCheck.IsChecked != false
                ? (current.LibraryBundleMode == "adjacent" ? "adjacent" : "collapse")
                : "off",
            ShowDisabledSources = true,
            ThemeStyle = style,
            ColorMode = colorMode,
            MicaEnabled = MicaBackdropCheck.IsChecked != false,
            ClickSpringEnabled = ClickSpringCheck.IsChecked == true,
            Language = GetSelectedComboTag(LanguageCombo, UiLanguage.SystemSetting),
        }).Normalize();
    }

    private void ApplyChanges()
    {
        var next = BuildUpdatedSettings();
        var wasLoading = _loading;
        _loading = true;
        try
        {
            _vm.UpdateSettings(next);
            if (Application.Current is { } app)
                AppTheme.ApplyLive(app, next.ToThemeConfig());
            _vm.RefreshThemeAppearance();
            _vm.Library.MergeSameGroups = next.MergeSameGroups;
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    private void MarkDirty()
    {
        if (_loading || _closed) return;
        _dirty = true;
        UpdateFooterState();
    }

    private void UpdateFooterState()
    {
        if (_closed) return;
        SettingsFooterHelper.UpdateFooterState(
            OkButton,
            ApplyButton,
            CancelButton,
            ApplyStatusText,
            isBusy: false,
            isDirty: _dirty,
            hasApplied: _hasAppliedChanges,
            cancelText: Strings.Dialog_Cancel,
            closeText: Strings.Dialog_Close,
            appliedText: Strings.Settings_Status_Applied);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        base.OnClosed(e);
    }

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        ApplyChanges();
        _dirty = false;
        _hasAppliedChanges = true;
        UpdateFooterState();
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        ApplyChanges();
        _dirty = false;
        _hasAppliedChanges = true;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private void OnOpenArchiveDirClick(object sender, RoutedEventArgs e)
        => SafeFireAndForget.Run(() => ShellFolderOpener.RevealAsync(AppPaths.ArchiveDirectory, "--open-folder"), "OpenArchiveDir", _vm.Log);

    private void OnOpenLogsDirClick(object sender, RoutedEventArgs e)
        => SafeFireAndForget.Run(() => ShellFolderOpener.RevealAsync(AppPaths.LogsDirectory, "--open-folder"), "OpenLogsDir", _vm.Log);

    private void OnOpenPrimaryLicenseClick(object sender, RoutedEventArgs e)
        => LicenseDialogWindow.ShowPrimaryLicense(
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

    private void OnOpenThirdPartyLicensesClick(object sender, RoutedEventArgs e)
        => LicenseDialogWindow.ShowThirdPartyNotices(
            this,
            Strings.License_ThirdPartyDialog_Title,
            Strings.License_ThirdPartyDialog_Header,
            Strings.License_ThirdPartyDialog_Body,
            Strings.License_ThirdPartyDialog_OpenFolder,
            Strings.License_Dialog_Close,
            Strings.License_Dialog_MissingPathFormat,
            Strings.License_Dialog_CopyAll,
            Strings.License_Dialog_Copied);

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

    private Task RefreshUpdateStateFromDaemonAsync()
        => UpdaterAboutUiHelper.RefreshStateAsync(
            CreateUpdateTargets(),
            CreateUpdateLabels(),
            () => !_closed,
            UpdateSyncedState);

    private async void OnCheckUpdateNowClick(object sender, RoutedEventArgs e)
        => await UpdaterAboutUiHelper.CheckNowAsync(
            CreateUpdateTargets(),
            CreateUpdateLabels(),
            () => !_closed,
            UpdateSyncedState);

    private async void OnOpenUpdaterSettingsClick(object sender, RoutedEventArgs e)
    {
        var current = _vm.Settings;
        await UpdaterAboutUiHelper.OpenUpdaterSettingsAsync(
            CreateUpdateTargets(),
            CreateUpdateLabels(),
            () => !_closed,
            language: UiLanguage.NormalizeSetting(current.Language),
            themeStyle: current.ThemeStyle,
            colorMode: current.ColorMode);
    }

    private async void OnOpenReleasePageClick(object sender, RoutedEventArgs e)
        => await UpdaterAboutUiHelper.OpenReleasePageAsync(
            CreateUpdateTargets(),
            () => !_closed,
            _latestUpdateState);

    private void ApplyUpdateStateToUi(UpdaterStateSnapshot? state)
        => UpdaterAboutUiHelper.ApplyState(CreateUpdateTargets(), CreateUpdateLabels(), state);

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

    private static int ParseInt(string? raw, int fallback)
        => int.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var val) ? val : fallback;

    private static string? NullIfEmpty(string? raw)
        => string.IsNullOrWhiteSpace(raw) ? null : raw.Trim();

    private TargetSettings BuildTargetSettings(TargetSettings fallback)
    {
        var arches = (ArchesBox.Text ?? "")
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        return fallback with
        {
            ProductType = string.IsNullOrWhiteSpace(ProductTypeBox.Text) ? fallback.ProductType : ProductTypeBox.Text.Trim(),
            IosVersion = string.IsNullOrWhiteSpace(IosVersionBox.Text) ? fallback.IosVersion : IosVersionBox.Text.Trim(),
            BuildVersion = NullIfEmpty(BuildVersionBox.Text),
            CfVersion = NullIfEmpty(CfVersionBox.Text),
            KernelVersion = NullIfEmpty(KernelVersionBox.Text),
            Arches = arches.Length > 0 ? arches : ["iphoneos-arm"],
        };
    }
}

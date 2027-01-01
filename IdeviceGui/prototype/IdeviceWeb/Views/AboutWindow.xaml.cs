using System.Globalization;
using System.Windows;
using IdeviceShared;
using IdeviceWeb.Infrastructure;
using IdeviceWeb.Resources;

namespace IdeviceWeb.Views;

public partial class AboutWindow : Window
{
    internal static readonly TimeSpan ActivatedRefreshThrottle = AboutSyncCoordinator.DefaultThrottle;
    private readonly Action<UpdaterStateSnapshot>? _onUpdateStateChanged;
    private readonly bool _allowAutoSyncOnLoad;
    private readonly AboutSyncCoordinator _aboutSync = new();
    private UpdaterStateSnapshot? _latestUpdateState;
    private bool _closed;

    public AboutWindow()
        : this(initialUpdateState: null, onUpdateStateChanged: null, allowAutoSyncOnLoad: false)
    {
    }

    internal AboutWindow(
        UpdaterStateSnapshot? initialUpdateState,
        Action<UpdaterStateSnapshot>? onUpdateStateChanged,
        bool allowAutoSyncOnLoad = true)
    {
        _latestUpdateState = initialUpdateState;
        _aboutSync.SeedRevision(_latestUpdateState?.StateRevision);
        _onUpdateStateChanged = onUpdateStateChanged;
        _allowAutoSyncOnLoad = allowAutoSyncOnLoad;

        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();
        AboutAppIconImage.Source = AppTheme.LoadLargeAppIcon(typeof(AboutWindow).Assembly, minLargePx: 48);
        VersionText.Text = Strings.Format(
            nameof(Strings.About_VersionFormat),
            UpdaterClient.GetCurrentAppVersion());

        var isStore = MsixRuntime.IsStoreMode;
        UpdateActionsPanel.Visibility = isStore ? Visibility.Collapsed : Visibility.Visible;
        StoreUpdatesText.Visibility = isStore ? Visibility.Visible : Visibility.Collapsed;
        ApplyUpdateStateToUi(_latestUpdateState);

        Loaded += (_, _) =>
        {
            if (_allowAutoSyncOnLoad)
                _ = RefreshUpdateStateFromDaemonAsync(ignoreThrottle: true);
        };
        Activated += (_, _) =>
        {
            if (_allowAutoSyncOnLoad)
                _ = RefreshUpdateStateFromDaemonAsync(ignoreThrottle: false);
        };
        Closed += (_, _) =>
        {
            _closed = true;
            _aboutSync.Dispose();
        };
    }

    internal bool ShouldRefreshOnActivated(long nowTickMs)
        => _aboutSync.TryConsumeThrottleWindow(nowTickMs);

    private UpdaterAboutUiTargets CreateUpdateTargets() => new(
        UpdateBanner,
        UpdateAvailableText,
        UpdateStatusText,
        LastCheckedText,
        CheckNowButton);

    private static UpdaterAboutUiLabels CreateUpdateLabels() => new(
        Strings.About_Checking,
        Strings.About_CheckFailedFormat,
        Strings.About_LaunchUpdaterFailedFormat,
        Strings.About_LastCheckedFormat,
        Strings.About_UpdateAvailableFormat,
        Strings.About_UpToDateFormat);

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

    private async void CheckNow_Click(object sender, RoutedEventArgs e)
        => await UpdaterAboutUiHelper.CheckNowAsync(
            CreateUpdateTargets(),
            CreateUpdateLabels(),
            () => !_closed,
            UpdateSyncedState,
            coordinator: _aboutSync);

    private async void OpenUpdaterSettings_Click(object sender, RoutedEventArgs e)
    {
        var theme = AppTheme.ActiveConfig;
        await UpdaterAboutUiHelper.OpenUpdaterSettingsAsync(
            CreateUpdateTargets(),
            CreateUpdateLabels(),
            () => !_closed,
            language: UiLanguage.CurrentLanguage,
            themeStyle: theme.Style,
            colorMode: theme.ColorMode);
    }

    private async void OpenReleasePage_Click(object sender, RoutedEventArgs e)
        => await UpdaterAboutUiHelper.OpenReleasePageAsync(
            CreateUpdateTargets(),
            () => !_closed,
            _latestUpdateState);

    private void ApplyUpdateStateToUi(UpdaterStateSnapshot? state)
        => UpdaterAboutUiHelper.ApplyState(CreateUpdateTargets(), CreateUpdateLabels(), state);

    private async void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await ShellFolderOpener.RevealAsync(AppContext.BaseDirectory);
        }
        catch
        {
            // Ignore shell open failure on restricted environments.
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}

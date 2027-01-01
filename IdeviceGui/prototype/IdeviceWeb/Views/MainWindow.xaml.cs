using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using IdeviceShared;
using IdeviceWeb.Infrastructure;
using IdeviceWeb.Resources;
using IdeviceWeb.ViewModels;

namespace IdeviceWeb.Views;

public partial class MainWindow : Window
{
    private readonly WebStatusViewModel _viewModel;
    private readonly CancellationTokenSource _windowCts = new();
    private readonly Action? _onExitRequested;
    private UpdaterStateSnapshot? _latestUpdateState;
    private bool _allowExit;
    private bool _exitDispatched;
    private bool _closed;

    internal MainWindow(
        WebStatusViewModel viewModel,
        Action? onExitRequested = null,
        bool autoCheckForUpdates = false)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _onExitRequested = onExitRequested;
        DataContext = _viewModel;
        InitializeComponent();
        Loaded += (_, _) =>
        {
            if (autoCheckForUpdates)
                _ = RunStartupUpdateCheckAsync();
        };
        Closed += (_, _) =>
        {
            _closed = true;
            try { _windowCts.Cancel(); } catch (ObjectDisposedException) { /* best-effort */ }
            _windowCts.Dispose();
        };
    }

    private async Task RunStartupUpdateCheckAsync()
    {
        if (MsixRuntime.IsStoreMode)
            return;

        try
        {
            var resp = await UpdaterClient.AutoCheckAsync(ct: _windowCts.Token);
            if (_closed || _exitDispatched || !resp.Ok || resp.State is null)
                return;

            _latestUpdateState = resp.State;
            var result = resp.State.LastResult;
            if (resp.State.Triggered &&
                result is { Ok: true, IsUpdateAvailable: true } &&
                !string.IsNullOrWhiteSpace(result.LatestVersion))
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_closed || _exitDispatched) return;
                    var msg = Strings.Format(
                        nameof(Strings.Update_Dialog_MessageFormat),
                        result.LatestVersion,
                        result.CurrentVersion);
                    var choice = AppDialog.Show(
                        this,
                        msg,
                        Strings.Update_Dialog_Title,
                        MessageBoxButton.YesNo,
                        MessageBoxImage.Information);
                    if (choice == MessageBoxResult.Yes)
                    {
                        var targetUrl = string.IsNullOrWhiteSpace(result.ReleaseUrl)
                            ? resp.State.Config.Url
                            : result.ReleaseUrl;
                        _ = UpdaterClient.TryOpenReleasePageAsync(targetUrl, openProgram: null);
                    }
                });
            }
        }
        catch
        {
            // 启动自动检查更新异常必须全量兜底
        }
    }

    public void AllowExit() => _allowExit = true;

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowExit && _onExitRequested is not null)
        {
            e.Cancel = true;
            if (_exitDispatched)
                return;
            _exitDispatched = true;
            Hide();
            Dispatcher.BeginInvoke(_onExitRequested);
            return;
        }
        base.OnClosing(e);
    }

    private async void ToggleServer_Click(object sender, RoutedEventArgs e)
        => await _viewModel.ToggleServerAsync().ConfigureAwait(true);

    private void CopyUrl_Click(object sender, RoutedEventArgs e)
        => _viewModel.CopyNavigationUrl();

    private void OpenUrl_Click(object sender, RoutedEventArgs e)
        => _viewModel.OpenNavigationUrl();

    private void RefreshInterfaces_Click(object sender, RoutedEventArgs e)
        => _viewModel.RefreshInterfaces();

    private void RefreshPin_Click(object sender, RoutedEventArgs e)
        => _viewModel.RefreshPin();

    private async void AllowFirewall_Click(object sender, RoutedEventArgs e)
        => await _viewModel.AllowFirewallAsync().ConfigureAwait(true);

    private void About_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AboutWindow(
            _latestUpdateState,
            s => _latestUpdateState = s,
            allowAutoSyncOnLoad: _onExitRequested is not null)
        {
            Owner = this,
        };
        dialog.ShowDialog();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        if (_onExitRequested is not null)
        {
            _onExitRequested();
            return;
        }
        AllowExit();
        Close();
    }
}

internal sealed class InverseBoolConverter : IValueConverter
{
    public static readonly InverseBoolConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is bool b ? !b : false;
}

internal sealed class BoolToVisibilityConverter : IValueConverter
{
    public static readonly BoolToVisibilityConverter Instance = new();

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility.Visible;
}

using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using IdeviceWeb.ViewModels;

namespace IdeviceWeb.Views;

public partial class MainWindow : Window
{
    private readonly WebStatusViewModel _viewModel;
    private readonly Action? _onExitRequested;
    private bool _allowExit;
    private bool _exitDispatched;

    internal MainWindow(
        WebStatusViewModel viewModel,
        Action? onExitRequested = null)
    {
        _viewModel = viewModel ?? throw new ArgumentNullException(nameof(viewModel));
        _onExitRequested = onExitRequested;
        DataContext = _viewModel;
        InitializeComponent();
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
        var dialog = new AboutWindow { Owner = this };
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

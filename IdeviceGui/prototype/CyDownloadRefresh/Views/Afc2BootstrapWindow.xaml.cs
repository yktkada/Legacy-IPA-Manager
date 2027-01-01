using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using CyDownloadRefresh.Core.Diagnostics;
using CyDownloadRefresh.Core.Ssh;
using CyDownloadRefresh.Resources;
using CyDownloadRefresh.ViewModels;
using IdeviceShared;

namespace CyDownloadRefresh.Views;

public partial class Afc2BootstrapWindow : Window
{
    private readonly Afc2BootstrapViewModel _vm;

    internal Afc2BootstrapWindow(
        ILogSink? log = null,
        IReadOnlyList<Afc2TargetPackage>? targetPackages = null,
        bool isAfc2Preset = true,
        bool defaultRunUiCache = true,
        bool defaultAutoRestart = true,
        string? customTitle = null,
        Afc2BootstrapInitialContext? initialContext = null,
        Func<string, CancellationToken, Task<(IReadOnlyList<Afc2TargetPackage> Packages, string? Error)>>? resolveOpenSshClosure = null)
        : this(
            log,
            deviceTools: null,
            sshFactory: null,
            targetPackages: targetPackages,
            isAfc2Preset: isAfc2Preset,
            defaultRunUiCache: defaultRunUiCache,
            defaultAutoRestart: defaultAutoRestart,
            customTitle: customTitle,
            initialContext: initialContext,
            resolveOpenSshClosure: resolveOpenSshClosure)
    {
    }

    internal Afc2BootstrapWindow(
        ILogSink? log,
        IDeviceToolRunner? deviceTools,
        ISshBootstrapSessionFactory? sshFactory,
        IReadOnlyList<Afc2TargetPackage>? targetPackages = null,
        bool isAfc2Preset = true,
        bool defaultRunUiCache = true,
        bool defaultAutoRestart = true,
        string? customTitle = null,
        Afc2BootstrapInitialContext? initialContext = null,
        Func<string, CancellationToken, Task<(IReadOnlyList<Afc2TargetPackage> Packages, string? Error)>>? resolveOpenSshClosure = null)
    {
        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();

        _vm = new Afc2BootstrapViewModel(
            log,
            deviceTools: deviceTools,
            sshFactory: sshFactory,
            targetPackages: targetPackages,
            isAfc2Preset: isAfc2Preset,
            defaultRunUiCache: defaultRunUiCache,
            defaultAutoRestart: defaultAutoRestart,
            customTitle: customTitle,
            initialContext: initialContext,
            resolveOpenSshClosure: resolveOpenSshClosure);
        DataContext = _vm;
        SshPasswordBox.Password = _vm.Password;

        Loaded += async (_, _) => await _vm.RefreshDevicesAsync();
        Closing += OnWindowClosing;
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        _vm.Password = SshPasswordBox.Password;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_vm.IsBusy)
        {
            var confirm = AppDialog.Show(
                this,
                Strings.Afc2_ConfirmCloseWhileBusy,
                _vm.WindowTitle,
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (confirm != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
        }
        _vm.Dispose();
    }
}

internal sealed class ConnectedIosDeviceDisplayConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is ConnectedIosDevice device
            ? Afc2BootstrapViewModel.FormatDeviceDisplayLabel(device)
            : value;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

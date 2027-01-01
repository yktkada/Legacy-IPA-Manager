using System.Globalization;
using System.Windows;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Resources;
using CyDownloadRefresh.ViewModels;
using Microsoft.Win32;

namespace CyDownloadRefresh.Views;

public enum ClosureActionResult
{
    None,
    EnqueueOnly,
    DownloadAndExport,
    DownloadAndPackTar,
    PushToDevice,
}

public partial class ClosureWindow : Window
{
    internal ClosureWindow(TargetProfile target, ResolutionResult resolution, string? defaultExportDir = null)
    {
        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();

        DefaultExportDirectory = defaultExportDir;
        TargetText.Text = string.Format(CultureInfo.InvariantCulture, Strings.Closure_TargetFormat, target.Describe());
        SummaryText.Text = string.Format(
            CultureInfo.InvariantCulture,
            Strings.Closure_SummaryFormat,
            resolution.ToDownload.Count,
            PackageItemViewModel.FormatBytes(resolution.TotalBytes),
            resolution.Satisfied.Count,
            resolution.Unresolved.Count);

        if (resolution.Cycles.Count > 0)
        {
            CyclesText.Text = string.Format(CultureInfo.InvariantCulture, Strings.Closure_CyclesFormat, string.Join("；", resolution.Cycles));
            CyclesText.Visibility = Visibility.Visible;
        }

        if (!resolution.Success && !string.IsNullOrWhiteSpace(resolution.FailureReason))
        {
            FailureText.Text = resolution.FailureReason;
            FailureText.Visibility = Visibility.Visible;
        }

        var canDownload = resolution.Success && resolution.ToDownload.Count > 0;
        PushToDeviceButton.IsEnabled = canDownload;
        EnqueueButton.IsEnabled = canDownload;
        DownloadAndExportButton.IsEnabled = canDownload;
        DownloadAndPackTarButton.IsEnabled = canDownload;

        CdPackageId.Header = Strings.Col_PackageId;
        CdVersion.Header = Strings.Col_Version;
        CdSize.Header = Strings.Col_Size;
        CdRepo.Header = Strings.Col_Repo;
        CdRole.Header = Strings.Closure_Col_Role;

        CsName.Header = Strings.Col_PackageId;
        CsVersion.Header = Strings.Col_Version;
        CsSource.Header = Strings.Closure_Col_SatisfiedBy;
        CsParent.Header = Strings.Closure_Col_RequiredBy;

        CuText.Header = Strings.Closure_Col_Dependency;
        CuReason.Header = Strings.Closure_Col_Reason;
        CuParent.Header = Strings.Closure_Col_RequiredBy;

        DownloadGrid.ItemsSource = resolution.ToDownload
            .Select(r => new DownloadRow(r))
            .ToList();
        SatisfiedGrid.ItemsSource = resolution.Satisfied
            .OrderBy(s => s.Name, StringComparer.Ordinal)
            .Select(s => new SatisfiedRow(s))
            .ToList();
        UnresolvedGrid.ItemsSource = resolution.Unresolved
            .Select(u => new UnresolvedRow(u))
            .ToList();
    }

    public ClosureActionResult ActionResult { get; private set; } = ClosureActionResult.None;
    public string? SelectedExportDirectory { get; private set; }
    private string? DefaultExportDirectory { get; }

    private void OnPushToDeviceClick(object sender, RoutedEventArgs e)
    {
        ActionResult = ClosureActionResult.PushToDevice;
        DialogResult = true;
    }

    private void OnEnqueueClick(object sender, RoutedEventArgs e)
    {
        ActionResult = ClosureActionResult.EnqueueOnly;
        DialogResult = true;
    }

    private void OnDownloadAndExportClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = Strings.Export_SelectFolderTitle,
        };
        if (!string.IsNullOrWhiteSpace(DefaultExportDirectory))
            dlg.InitialDirectory = DefaultExportDirectory;

        if (dlg.ShowDialog(this) != true) return;
        SelectedExportDirectory = dlg.FolderName;
        ActionResult = ClosureActionResult.DownloadAndExport;
        DialogResult = true;
    }

    private void OnDownloadAndPackTarClick(object sender, RoutedEventArgs e)
    {
        ActionResult = ClosureActionResult.DownloadAndPackTar;
        DialogResult = true;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private sealed record DownloadRow(ResolvedPackage Item)
    {
        public string PackageId => Item.PackageId;
        public string Version => Item.Version;
        public string SizeText => PackageItemViewModel.FormatBytes(Item.Package.Size);
        public string Repo => Item.Package.Repo;
        public string RoleText => Item.IsTarget ? Strings.Closure_Role_Target : Strings.Closure_Role_Dependency;
    }

    private sealed record SatisfiedRow(SatisfiedDependency Item)
    {
        public string Name => Item.Name;
        public string Version => Item.Version ?? "";
        public string Source => Item.Source;
        public string Parent => Item.Parent ?? Strings.Closure_Role_Target;
    }

    private sealed record UnresolvedRow(UnresolvedDependency Item)
    {
        public string Text => Item.Text;
        public string Reason => Item.Reason;
        public string Parent => Item.Parent ?? Strings.Closure_Role_Target;
    }
}

using System.Text;
using System.Windows;
using CyDownloadRefresh.Resources;
using CyDownloadRefresh.ViewModels;

namespace CyDownloadRefresh.Views;

public partial class PackageDetailWindow : Window
{
    internal PackageDetailWindow(PackageItemViewModel item)
    {
        AppTheme.EnsureForWindow(this);
        InitializeComponent();

        var sb = new StringBuilder();
        sb.AppendLine($"{Strings.Col_Name}: {item.DisplayName}");
        sb.AppendLine($"{Strings.Col_PackageId}: {item.PackageId}");
        sb.AppendLine($"{Strings.Col_Version}: {item.Version}");
        sb.AppendLine($"{Strings.Detail_Architecture}: {item.Architecture}");
        sb.AppendLine($"{Strings.Col_Repo}: {item.Repo}");
        if (!string.IsNullOrWhiteSpace(item.Section))
            sb.AppendLine($"{Strings.Col_Section}: {item.Section}");
        sb.AppendLine($"{Strings.Col_Size}: {item.SizeText}");
        if (!string.IsNullOrWhiteSpace(item.InstalledSizeText))
            sb.AppendLine($"{Strings.Detail_InstalledSize}: {item.InstalledSizeText}");
        if (!string.IsNullOrWhiteSpace(item.MinIosText))
            sb.AppendLine($"{Strings.Col_MinIos}: {item.MinIosText}");
        if (!string.IsNullOrWhiteSpace(item.Author))
            sb.AppendLine($"{Strings.Detail_Author}: {item.Author}");
        if (!string.IsNullOrWhiteSpace(item.Maintainer))
            sb.AppendLine($"{Strings.Detail_Maintainer}: {item.Maintainer}");
        if (!string.IsNullOrWhiteSpace(item.Filename))
            sb.AppendLine($"{Strings.Detail_Filename}: {item.Filename}");
        if (!string.IsNullOrWhiteSpace(item.Depends))
            sb.AppendLine($"{Strings.Detail_Depends}: {item.Depends}");
        if (!string.IsNullOrWhiteSpace(item.PreDepends))
            sb.AppendLine($"{Strings.Detail_PreDepends}: {item.PreDepends}");
        if (!string.IsNullOrWhiteSpace(item.Provides))
            sb.AppendLine($"{Strings.Detail_Provides}: {item.Provides}");
        if (!string.IsNullOrWhiteSpace(item.Description))
        {
            sb.AppendLine();
            sb.AppendLine(Strings.Detail_Description);
            sb.AppendLine(item.Description);
        }

        DetailTextBox.Text = sb.ToString();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (IdeviceShared.LicenseDialogWindow.TryCopyText(DetailTextBox.Text, out _))
            StatusTextBlock.Text = Strings.License_Dialog_Copied;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}

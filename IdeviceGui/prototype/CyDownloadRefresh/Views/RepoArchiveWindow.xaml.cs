using System.Globalization;
using System.Windows;
using CyDownloadRefresh.Resources;
using CyDownloadRefresh.ViewModels;

namespace CyDownloadRefresh.Views;

public partial class RepoArchiveWindow : Window
{
    internal RepoArchiveWindow(RepoArchiveSummary summary)
    {
        ArgumentNullException.ThrowIfNull(summary);
        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();

        RepoHeaderText.Text = string.Format(CultureInfo.InvariantCulture, Strings.RepoArchive_HeaderFormat, summary.RepoName);
        RepoUrlText.Text = summary.BaseUrl;
        LatestStatsText.Text = FormatStats(summary.LatestRows.Count, summary.LatestKnownBytes, summary.LatestUnknownSizeCount, summary.CachedLatestCount);
        AllStatsText.Text = FormatStats(summary.AllRows.Count, summary.AllKnownBytes, summary.AllUnknownSizeCount, summary.CachedAllCount);
        GroupNameBox.Text = string.Format(CultureInfo.InvariantCulture, Strings.RepoArchive_DefaultGroupNameFormat, summary.RepoName);
        UpdateGroupNameEnabled();
    }

    public bool DownloadAllVersions { get; private set; }
    public string? AutoGroupName { get; private set; }

    private static string FormatStats(int count, long knownBytes, int unknownCount, int cachedCount)
    {
        var sizeText = PackageItemViewModel.FormatBytes(knownBytes);
        return unknownCount > 0
            ? string.Format(CultureInfo.InvariantCulture, Strings.RepoArchive_StatsWithUnknownFormat, count, sizeText, unknownCount, cachedCount)
            : string.Format(CultureInfo.InvariantCulture, Strings.RepoArchive_StatsKnownFormat, count, sizeText, cachedCount);
    }

    private void OnAutoGroupToggled(object sender, RoutedEventArgs e)
        => UpdateGroupNameEnabled();

    private void UpdateGroupNameEnabled()
    {
        if (GroupNameBox is null) return;
        GroupNameBox.IsEnabled = AutoGroupCheckBox.IsChecked == true;
        if (!GroupNameBox.IsEnabled)
            ErrorText.Text = "";
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        DownloadAllVersions = AllVersionsRadio.IsChecked == true;
        if (AutoGroupCheckBox.IsChecked == true)
        {
            var groupName = (GroupNameBox.Text ?? "").Trim();
            if (groupName.Length == 0)
            {
                ErrorText.Text = Strings.GroupMgr_Error_EmptyName;
                GroupNameBox.Focus();
                return;
            }
            if (string.Equals(groupName, "__all__", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(groupName, "__ungrouped__", StringComparison.OrdinalIgnoreCase))
            {
                ErrorText.Text = Strings.GroupMgr_Error_ReservedName;
                GroupNameBox.Focus();
                GroupNameBox.SelectAll();
                return;
            }
            AutoGroupName = groupName;
        }
        else
        {
            AutoGroupName = null;
        }

        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
}

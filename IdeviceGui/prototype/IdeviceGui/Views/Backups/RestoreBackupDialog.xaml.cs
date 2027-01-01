using System.Windows;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceShared;

namespace IdeviceGui.Views.Backups;

internal sealed partial class RestoreBackupDialog : Window
{
    private readonly bool _requiresRiskAck;

    public bool ClearBeforeRestore => ClearBeforeRestoreCheck.IsChecked == true;

    public RestoreBackupDialog(
        AppBackupEntry backup,
        InstalledAppLocation targetApp,
        DeviceInfo targetDevice,
        AfcRestoreCompatibilityResult compatibility)
    {
        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();

        var targetVersion = AppBackupEntry.FormatVersionPair(targetApp.ShortVersion, targetApp.BundleVersion);
        SummaryText.Text = Strings.Format(
            nameof(Strings.Backups_Restore_SummaryFormat),
            backup.AppName,
            backup.BundleId,
            backup.VersionDisplay,
            $"{targetDevice.ShortName} ({targetDevice.Product} · iOS {targetDevice.Version})",
            targetVersion,
            backup.SourceDeviceDisplay,
            backup.BackupTimeLocalDisplay);

        switch (compatibility.Tier)
        {
            case AfcRestoreVersionTier.ExactMatch:
                TierMessageText.Text = Strings.Backups_Restore_TierExact;
                TierMessageText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, AppTheme.SuccessTextBrushKey);
                break;

            case AfcRestoreVersionTier.Upgrade:
                TierMessageText.Text = Strings.Format(
                    nameof(Strings.Backups_Restore_TierUpgradeFormat),
                    compatibility.Reason ?? "");
                TierMessageText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, AppTheme.WarningFgBrushKey);
                break;

            default:
                _requiresRiskAck = true;
                TierMessageText.Text = Strings.Format(
                    nameof(Strings.Backups_Restore_TierDowngradeFormat),
                    compatibility.Reason ?? "");
                TierMessageText.FontWeight = FontWeights.SemiBold;
                TierMessageText.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, AppTheme.ErrorTextBrushKey);
                AcknowledgeRiskCheck.Visibility = Visibility.Visible;
                ConfirmButton.IsEnabled = false;
                break;
        }
    }

    private void OnRiskCheckChanged(object sender, RoutedEventArgs e)
    {
        if (!_requiresRiskAck) return;
        ConfirmButton.IsEnabled = AcknowledgeRiskCheck.IsChecked == true;
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        if (_requiresRiskAck && AcknowledgeRiskCheck.IsChecked != true)
            return;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
}

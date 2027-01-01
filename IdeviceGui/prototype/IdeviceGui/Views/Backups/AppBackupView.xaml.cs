using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.ViewModels.Backups;
using IdeviceShared;

namespace IdeviceGui.Views.Backups;

internal sealed partial class AppBackupView : UserControl
{
    public AppBackupView()
    {
        InitializeComponent();
        // 空表或空白处右键也能弹出「刷新」菜单。
        BackupsGrid.ContextMenu = new ContextMenu();
    }

    private AppBackupViewModel? ViewModel => DataContext as AppBackupViewModel;

    private Window? OwnerWindow => Window.GetWindow(this);

    private void OnBackupsGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        => DataGridInteractionHelper.SelectRowOnRightClick(BackupsGrid, e);

    private void OnBackupsGridContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            e.Handled = true;
            return;
        }

        var hasRow = DataGridInteractionHelper.EnsureRowOrSelectionForContextMenu(BackupsGrid, e) &&
                     vm.SelectedBackup is not null;

        var menu = new ContextMenu();
        ContextMenuShortcutHelper.Attach(menu);

        if (hasRow && vm.SelectedBackup is { } backup)
        {
            var restoreItem = new MenuItem { Header = Strings.Backups_Toolbar_Restore, Tag = "R", IsEnabled = vm.CanRestore };
            restoreItem.Click += OnRestoreClick;
            menu.Items.Add(restoreItem);

            var openFolderItem = new MenuItem { Header = Strings.Backups_Toolbar_OpenFolder, Tag = "E", IsEnabled = vm.HasSelectedBackup };
            openFolderItem.Click += OnOpenFolderClick;
            menu.Items.Add(openFolderItem);

            menu.Items.Add(new Separator());

            var copyParent = new MenuItem { Header = Strings.Main_Menu_Copy, Tag = "C" };
            var copyName = new MenuItem { Header = Strings.Main_Menu_CopyName, Tag = "N" };
            copyName.Click += (_, _) => TryCopyText(backup.AppName);
            var copyBundle = new MenuItem { Header = Strings.Main_Menu_CopyBundleId, Tag = "B" };
            copyBundle.Click += (_, _) => TryCopyText(backup.BundleId);
            var copyVersion = new MenuItem { Header = Strings.Main_Menu_CopyVersion, Tag = "V" };
            copyVersion.Click += (_, _) => TryCopyText(backup.VersionDisplay);
            var copyPath = new MenuItem { Header = Strings.Main_Menu_CopyFilePath, Tag = "P" };
            copyPath.Click += (_, _) => TryCopyText(backup.BackupDirectory);
            copyParent.Items.Add(copyBundle);
            copyParent.Items.Add(copyName);
            copyParent.Items.Add(copyVersion);
            copyParent.Items.Add(new Separator());
            copyParent.Items.Add(copyPath);
            menu.Items.Add(copyParent);

            menu.Items.Add(new Separator());

            var deleteItem = new MenuItem { Header = Strings.Backups_Toolbar_Delete, Tag = "D", IsEnabled = vm.CanDelete };
            deleteItem.Click += OnDeleteClick;
            menu.Items.Add(deleteItem);
        }

        var refreshItem = new MenuItem { Header = Strings.Backups_Toolbar_Refresh, Tag = "F", IsEnabled = !vm.IsBusy };
        refreshItem.Click += OnRefreshClick;
        menu.Items.Add(refreshItem);

        MenuShortcutIcons.ApplyFromTags(menu);
        BackupsGrid.ContextMenu = menu;
    }

    private static void TryCopyText(string? text)
        => SafeClipboard.TrySetText(text);

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        SafeFireAndForget.RunHandler(vm.RefreshAsync, "刷新备份列表");
    }

    internal static async Task RunFullBackupFlowAsync(Window? owner, AppBackupViewModel vm, DeviceInfo device)
    {
        var plan = await vm.PrepareFullBackupAsync(device).ConfigureAwait(true);
        if (vm.IsShuttingDown ||
            owner is { IsLoaded: false } ||
            Application.Current?.Dispatcher.HasShutdownStarted == true)
        {
            return;
        }

        if (!plan.Ok)
        {
            if (string.Equals(plan.Error, Strings.Backups_Error_Cancelled, StringComparison.Ordinal))
                return;
            AppDialog.Show(owner, plan.Error ?? Strings.Common_Unknown, Strings.Backups_Dialog_FullBackupTitle, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        if (plan.Apps.Count == 0)
        {
            AppDialog.Show(owner, Strings.Backups_Dialog_FullBackupNoApps, Strings.Backups_Dialog_FullBackupTitle, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var freeText = plan.LocalFreeBytes is { } free ? QueueService.FormatBytes(free) : Strings.Common_Unknown;
        var body = Strings.Format(
            nameof(Strings.Backups_Dialog_FullBackupBodyFormat),
            device.ShortName,
            plan.Apps.Count,
            plan.MatchedCount,
            plan.NeedExtractCount,
            freeText);
        var answer = AppDialog.ShowWithCheckbox(
            owner,
            body,
            Strings.Backups_Dialog_FullBackupTitle,
            Strings.Backups_Dialog_IncludeCaches,
            defaultChecked: false,
            out var includeCaches,
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK || vm.IsShuttingDown)
            return;

        await vm.BackupAllAppsAsync(device, plan, includeCaches).ConfigureAwait(true);
    }

    private void OnRestoreClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { SelectedBackup: { } backup } vm) return;
        SafeFireAndForget.RunHandler(() => RunRestoreFlowAsync(vm, backup), "恢复应用备份");
    }

    private async Task RunRestoreFlowAsync(AppBackupViewModel vm, AppBackupEntry backup)
    {
        var owner = OwnerWindow;
        var device = vm.GetCurrentDevice();
        if (device is null)
        {
            AppDialog.Show(owner, Strings.Backups_Error_NoDevice, Strings.Backups_Restore_Title, MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var expectedDevice = DeviceIdentitySnapshot.FromDevice(device);
        var preflight = await vm.PrepareRestoreAsync(backup, expectedDevice).ConfigureAwait(true);
        if (vm.IsShuttingDown ||
            owner is { IsLoaded: false } ||
            Application.Current?.Dispatcher.HasShutdownStarted == true)
        {
            return;
        }

        if (!preflight.Ok || preflight.TargetApp is null || preflight.Manifest is null)
        {
            if (string.Equals(preflight.Error, Strings.Backups_Error_Cancelled, StringComparison.Ordinal))
                return;

            AppDialog.Show(
                owner,
                preflight.Error ?? Strings.Common_Unknown,
                Strings.Backups_Restore_Title,
                MessageBoxButton.OK,
                preflight.MissingAfc2 ? MessageBoxImage.Warning : MessageBoxImage.Error);
            return;
        }

        var dialog = new RestoreBackupDialog(backup, preflight.TargetApp, device, preflight.Compatibility)
        {
            Owner = owner,
        };
        if (dialog.ShowDialog() != true || vm.IsShuttingDown)
            return;

        var result = await vm.RestoreBackupAsync(backup, dialog.ClearBeforeRestore, expectedDevice).ConfigureAwait(true);
        if (vm.IsShuttingDown ||
            owner is { IsLoaded: false } ||
            Application.Current?.Dispatcher.HasShutdownStarted == true)
        {
            return;
        }

        if (!result.Ok && result.IdentityMismatch)
        {
            AppDialog.Show(
                owner,
                result.Error ?? Strings.Backups_Error_IdentityMismatch,
                Strings.Backups_Restore_Title,
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { SelectedBackup: { } backup } vm) return;
        SafeFireAndForget.RunHandler(() => vm.OpenBackupFolderAsync(backup), "打开备份目录");
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { SelectedBackup: { } backup } vm) return;
        var owner = OwnerWindow;
        var msg = Strings.Format(
            nameof(Strings.Backups_Dialog_DeleteConfirmFormat),
            backup.AppName,
            backup.VersionDisplay,
            backup.BackupDirectory);
        var confirm = AppDialog.Show(
            owner,
            msg,
            Strings.Backups_Dialog_DeleteTitle,
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.Yes)
            return;

        SafeFireAndForget.RunHandler(() => vm.DeleteBackupAsync(backup), "删除备份");
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => ViewModel?.CancelActive();
}

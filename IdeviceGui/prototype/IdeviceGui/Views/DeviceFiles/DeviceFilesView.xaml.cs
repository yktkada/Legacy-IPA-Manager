using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.ViewModels.DeviceFiles;
using IdeviceShared;
using Microsoft.Win32;

namespace IdeviceGui.Views.DeviceFiles;

internal sealed partial class DeviceFilesView : UserControl
{
    public DeviceFilesView()
    {
        InitializeComponent();
        FilesGrid.ContextMenu = new ContextMenu();
    }

    private DeviceFilesViewModel? ViewModel => DataContext as DeviceFilesViewModel;

    private Window? OwnerWindow => Window.GetWindow(this);

    private void OnGoUpClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        SafeFireAndForget.RunHandler(vm.GoUpAsync, "返回上级目录");
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel is not { } vm) return;
        SafeFireAndForget.RunHandler(vm.RefreshAsync, "刷新设备文件列表");
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
        => ViewModel?.CancelActiveOperation();

    private void OnPathTextBoxKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (ViewModel is not { } vm) return;
        e.Handled = true;
        SafeFireAndForget.RunHandler(() => vm.NavigateToPathAsync(PathTextBox.Text), "跳转远端目录");
    }

    private void OnFilesGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (ViewModel is not { SelectedRow: { } row } vm) return;
        if (!row.IsDirectory && !row.IsSymbolicLink) return;
        SafeFireAndForget.RunHandler(() => vm.OpenEntryAsync(row), "打开远端目录");
    }

    private void OnFilesGridKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        if (ViewModel is not { SelectedRow: { } row } vm) return;
        if (!row.IsDirectory && !row.IsSymbolicLink) return;
        e.Handled = true;
        SafeFireAndForget.RunHandler(() => vm.OpenEntryAsync(row), "打开远端目录");
    }

    private void OnFilesGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
        => DataGridInteractionHelper.SelectRowOnRightClick(FilesGrid, e);

    private void OnFilesGridContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (ViewModel is not { } vm)
        {
            e.Handled = true;
            return;
        }

        var hasRow = DataGridInteractionHelper.EnsureRowOrSelectionForContextMenu(FilesGrid, e) &&
                     vm.SelectedRow is not null;

        var menu = new ContextMenu();
        ContextMenuShortcutHelper.Attach(menu);

        if (hasRow && vm.SelectedRow is { } row)
        {
            if (row.CanOpenDirectory)
            {
                var openItem = new MenuItem { Header = Strings.DeviceFiles_Menu_OpenDir, Tag = "O" };
                openItem.Click += (_, _) => SafeFireAndForget.RunHandler(() => vm.OpenEntryAsync(row), "打开远端目录");
                menu.Items.Add(openItem);
            }

            var exportItem = new MenuItem
            {
                Header = Strings.DeviceFiles_Menu_Export,
                Tag = "E",
                IsEnabled = row.CanExport && vm.IsCurrentDeviceOnline && !vm.IsExporting,
            };
            if (!row.CanExport)
            {
                exportItem.ToolTip = Strings.DeviceFiles_Menu_ExportSymlinkDisabled;
                ToolTipService.SetShowOnDisabled(exportItem, true);
            }
            exportItem.Click += (_, _) => RunExportFlow(vm, row);
            menu.Items.Add(exportItem);

            var copyPathItem = new MenuItem { Header = Strings.DeviceFiles_Menu_CopyPath, Tag = "C" };
            copyPathItem.Click += (_, _) => SafeClipboard.TrySetText(row.RemotePath);
            menu.Items.Add(copyPathItem);

            menu.Items.Add(new Separator());
        }

        var refreshItem = new MenuItem
        {
            Header = Strings.Backups_Toolbar_Refresh,
            Tag = "R",
            IsEnabled = vm.HasCurrentDevice && vm.IsCurrentDeviceOnline,
        };
        refreshItem.Click += OnRefreshClick;
        menu.Items.Add(refreshItem);

        MenuShortcutIcons.ApplyFromTags(menu);
        FilesGrid.ContextMenu = menu;
    }

    private void RunExportFlow(DeviceFilesViewModel vm, DeviceFileRow row)
    {
        if (!row.CanExport)
        {
            SafeFireAndForget.RunHandler(() => vm.ExportEntryAsync(row, ""), "导出远端文件");
            return;
        }

        var owner = OwnerWindow;
        if (row.IsDirectory)
        {
            var folderDialog = new OpenFolderDialog
            {
                Title = Strings.DeviceFiles_Dialog_ExportFolderTitle,
                Multiselect = false,
            };
            if (folderDialog.ShowDialog(owner) != true || string.IsNullOrWhiteSpace(folderDialog.FolderName))
                return;

            var targetDir = vm.BuildDirectoryExportTarget(folderDialog.FolderName, row);
            if (string.IsNullOrWhiteSpace(targetDir))
                return;

            SafeFireAndForget.RunHandler(() => ConfirmAndExportDirectoryAsync(owner, vm, row, targetDir), "导出远端目录");
            return;
        }

        var saveDialog = new SaveFileDialog
        {
            Title = Strings.DeviceFiles_Dialog_ExportFileTitle,
            FileName = row.Name,
            OverwritePrompt = true,
        };
        if (saveDialog.ShowDialog(owner) != true || string.IsNullOrWhiteSpace(saveDialog.FileName))
            return;

        SafeFireAndForget.RunHandler(() => vm.ExportEntryAsync(row, saveDialog.FileName), "导出远端文件");
    }

    private static async Task ConfirmAndExportDirectoryAsync(Window? owner, DeviceFilesViewModel vm, DeviceFileRow row, string targetDir)
    {
        var exists = await Task.Run(() => System.IO.Directory.Exists(targetDir)).ConfigureAwait(true);
        if (exists)
        {
            var msg = Strings.Format(nameof(Strings.DeviceFiles_Dialog_ExportFolderOverwriteFormat), targetDir);
            var answer = owner is { IsLoaded: true }
                ? AppDialog.Show(owner, msg, Strings.DeviceFiles_Dialog_ExportFolderTitle, MessageBoxButton.YesNo, MessageBoxImage.Question)
                : AppDialog.Show(msg, Strings.DeviceFiles_Dialog_ExportFolderTitle, MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes)
                return;
        }

        await vm.ExportEntryAsync(row, targetDir).ConfigureAwait(true);
    }
}

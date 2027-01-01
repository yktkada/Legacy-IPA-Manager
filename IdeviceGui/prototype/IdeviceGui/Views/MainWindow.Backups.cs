using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using IdeviceGui.Resources;
using IdeviceGui.ViewModels.Backups;
using IdeviceGui.Views.Backups;
using IdeviceShared;

namespace IdeviceGui.Views;

public partial class MainWindow
{
    private static QuickFilterSizePreset[] BuildStandardSizePresets() =>
    [
        new(Strings.Filter_Quick_SizeAny, "", "", false),
        new(Strings.Filter_Quick_SizeUnder50, "", "50", true),
        new(Strings.Filter_Quick_Size50To200, "50", "200", true),
        new(Strings.Filter_Quick_Size200To1024, "200", "1024", true),
        new(Strings.Filter_Quick_SizeOver1024, "1024", "", false),
    ];

    private void OnBackupsAdvancedFilterClick(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        QuickFilterMenuHost.OpenAt(BackupsAdvancedFilterButton, BuildBackupsQuickFilterMenu(), UpdateBackupsFilterButtonIndicator);
    }

    private ContextMenu BuildBackupsQuickFilterMenu()
    {
        var menu = new ContextMenu();
        var snapshot = _vm!.Backups.CaptureAdvancedFilter();

        if (!snapshot.Enabled && snapshot.HasDefinedConditions)
            QuickFilterMenuHost.AddMasterSwitchOffNotice(menu, Strings.Filter_Quick_MasterSwitchOff);

        int? ToggleMultiSelect(BackupFilterColumn column, string value, bool isChecked)
        {
            var next = _vm!.Backups.CaptureAdvancedFilter();
            if (!next.ToggleQuickSelected(column, value, isChecked))
                return null;
            _vm.Backups.ApplyAdvancedFilter(next);
            UpdateBackupsFilterButtonIndicator();
            return next.GetQuickSelected(column).Count;
        }

        QuickFilterMenuHost.AddMultiChoiceSubmenu(
            menu,
            Strings.Backups_Col_Channel,
            "H",
            [
                (AfcBackupContracts.ChannelAfc2, AfcBackupContracts.ChannelAfc2),
                (AfcBackupContracts.ChannelHouseArrest, AfcBackupContracts.ChannelHouseArrest),
            ],
            snapshot.GetQuickSelected(BackupFilterColumn.Channel),
            snapshot.IsQuickColumnInOtherGroup(BackupFilterColumn.Channel),
            Strings.Filter_Quick_ConfiguredInOtherGroup,
            (value, isChecked) => ToggleMultiSelect(BackupFilterColumn.Channel, value, isChecked),
            StringComparer.OrdinalIgnoreCase);

        QuickFilterMenuHost.AddMultiChoiceSubmenu(
            menu,
            Strings.Backups_Col_Caches,
            "K",
            [
                ("yes", Strings.Backups_Value_Yes),
                ("no", Strings.Backups_Value_No),
            ],
            snapshot.GetQuickSelected(BackupFilterColumn.IncludeCaches),
            snapshot.IsQuickColumnInOtherGroup(BackupFilterColumn.IncludeCaches),
            Strings.Filter_Quick_ConfiguredInOtherGroup,
            (value, isChecked) => ToggleMultiSelect(BackupFilterColumn.IncludeCaches, value, isChecked),
            StringComparer.OrdinalIgnoreCase);

        menu.Items.Add(new Separator());

        QuickFilterSizePreset[] fileCountPresets =
        [
            new(Strings.Filter_Quick_Any, "", "", false),
            new("1 – 10", "1", "10", false),
            new("11 – 50", "11", "50", false),
            new("51 – 200", "51", "200", false),
            new("> 200", "201", "", false),
        ];

        var (filesMin, filesMax, _) = snapshot.GetQuickRange(BackupFilterColumn.FilesCount);
        QuickFilterMenuHost.AddSizeRangeSubmenu(
            menu,
            Strings.Backups_Col_Files,
            "N",
            fileCountPresets,
            filesMin,
            filesMax,
            false,
            snapshot.IsQuickColumnInOtherGroup(BackupFilterColumn.FilesCount),
            Strings.Filter_Quick_ConfiguredInOtherGroup,
            Strings.Filter_Quick_SizeMinHint,
            Strings.Filter_Quick_SizeMaxHint,
            Strings.Filter_Quick_SizeApply,
            (min, max, _) =>
            {
                var next = _vm!.Backups.CaptureAdvancedFilter();
                if (!next.TrySetQuickIntRange(BackupFilterColumn.FilesCount, min, max))
                {
                    _vm.ShowError(Strings.Filter_Quick_InvalidCountRange);
                    return false;
                }
                _vm.Backups.ApplyAdvancedFilter(next);
                UpdateBackupsFilterButtonIndicator();
                return true;
            });

        var (sizeMin, sizeMax, sizeMaxExclusive) = snapshot.GetQuickRange(BackupFilterColumn.SizeMb);
        QuickFilterMenuHost.AddSizeRangeSubmenu(
            menu,
            Strings.Backups_Col_Size,
            "Z",
            BuildStandardSizePresets(),
            sizeMin,
            sizeMax,
            sizeMaxExclusive,
            snapshot.IsQuickColumnInOtherGroup(BackupFilterColumn.SizeMb),
            Strings.Filter_Quick_ConfiguredInOtherGroup,
            Strings.Filter_Quick_SizeMinHint,
            Strings.Filter_Quick_SizeMaxHint,
            Strings.Filter_Quick_SizeApply,
            (min, max, maxExclusive) =>
            {
                var next = _vm!.Backups.CaptureAdvancedFilter();
                if (!next.TrySetQuickSizeRange(BackupFilterColumn.SizeMb, min, max, maxExclusive))
                {
                    _vm.ShowError(Strings.Filter_Quick_InvalidSizeRange);
                    return false;
                }
                _vm.Backups.ApplyAdvancedFilter(next);
                UpdateBackupsFilterButtonIndicator();
                return true;
            });

        menu.Items.Add(new Separator());

        QuickFilterMenuHost.AddClearAndAdvancedFooter(
            menu,
            Strings.Filter_Quick_Clear,
            snapshot.HasActiveQuickFilters(),
            () =>
            {
                var next = _vm!.Backups.CaptureAdvancedFilter();
                next.ClearQuickFilters();
                _vm.Backups.ApplyAdvancedFilter(next);
                UpdateBackupsFilterButtonIndicator();
            },
            Strings.Filter_Quick_AdvancedDialog,
            OpenBackupsAdvancedFilterDialog);

        QuickFilterMenuHost.FinalizeMenu(menu, MenuShortcutIcons.ApplyFromTags);
        return menu;
    }

    private void OpenBackupsAdvancedFilterDialog()
    {
        if (_vm is null) return;
        BackupAdvancedFilterDialog.Show(this, _vm.Backups.CaptureAdvancedFilter(), next =>
        {
            _vm.Backups.ApplyAdvancedFilter(next);
            UpdateBackupsFilterButtonIndicator();
        });
    }

    private void UpdateBackupsFilterButtonIndicator()
        => QuickFilterMenuHost.UpdateFilterButtonIndicator(
            BackupsAdvancedFilterButton,
            Strings.Main_Library_AdvancedFilterButton,
            _vm?.Backups.HasActiveAdvancedFilter == true,
            activeTag: null);

    private void OnBackupsSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        var hasText = !string.IsNullOrEmpty(BackupsSearchBox.Text);
        BackupsSearchPlaceholder.Visibility = hasText ? Visibility.Collapsed : Visibility.Visible;
        BackupsSearchClearButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnBackupsClearSearchClick(object sender, RoutedEventArgs e)
    {
        BackupsSearchBox.Text = "";
        BackupsSearchBox.Focus();
    }

    private void OnBackupsSearchOptionsClick(object sender, RoutedEventArgs e)
    {
        if (BackupsSearchOptionsButton.ContextMenu is not { } menu) return;
        menu.DataContext = _vm;
        menu.PlacementTarget = BackupsSearchOptionsButton;
        menu.Placement = PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnBackupsSearchOptionsMenuOpened(object sender, RoutedEventArgs e)
    {
        if (_vm is null) return;
        SearchOptionsMenuHelper.SyncMatchModeItems(BackupsModeContains, BackupsModePrefix, BackupsModeExact, _vm.Backups.SearchMatchMode);
    }

    private void OnBackupsSearchModeContains(object sender, RoutedEventArgs e) => SetBackupsSearchMode(TextSearchMatchMode.Contains);
    private void OnBackupsSearchModePrefix(object sender, RoutedEventArgs e) => SetBackupsSearchMode(TextSearchMatchMode.Prefix);
    private void OnBackupsSearchModeExact(object sender, RoutedEventArgs e) => SetBackupsSearchMode(TextSearchMatchMode.Exact);

    private void SetBackupsSearchMode(TextSearchMatchMode mode)
    {
        if (_vm is null) return;
        SearchOptionsMenuHelper.ApplyMatchModeSelection(
            BackupsModeContains, BackupsModePrefix, BackupsModeExact,
            _vm.Backups.SearchMatchMode, mode, next => _vm.Backups.SearchMatchMode = next);
        BackupsSearchOptionsMenu.IsOpen = false;
    }
}

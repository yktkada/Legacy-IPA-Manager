using System.Windows;
using IdeviceGui.Resources;
using IdeviceGui.Services;
using IdeviceGui.ViewModels;
using IdeviceShared;

namespace IdeviceGui.Views;

internal sealed class GroupManagerWindow : GroupManagerDialog
{
    private sealed class MainGroupController(MainViewModel vm) : IGroupManagerController
    {
        public IReadOnlyList<string> GetGroupNames() => vm.GroupFilterOptions.Skip(1).Select(o => o.Name).ToList();
        public string? CreateGroup(string name) => vm.CreateGroup(name);
        public string? RenameGroup(string oldName, string newName) => vm.RenameGroup(oldName, newName);
        public string? DeleteGroup(string name) => vm.DeleteGroup(name);
    }

    public GroupManagerWindow(MainViewModel vm)
        : base(new MainGroupController(vm), new GroupManagerDialogOptions(
            Title: Strings.Group_Manager_Title,
            CreateText: Strings.Group_Manager_Create,
            RenameText: Strings.Group_Manager_Rename,
            DeleteText: Strings.Group_Manager_Delete,
            CloseText: Strings.Group_Manager_Close,
            CreateTitle: Strings.Group_Manager_CreateTitle,
            RenameTitle: Strings.Group_Manager_RenameTitle,
            NamePromptLabel: Strings.Group_Name_Label,
            NameEmptyWarning: Strings.Group_Name_EmptyWarning,
            OkText: Strings.Group_Common_Ok,
            CancelText: Strings.Group_Common_Cancel,
            FormatDeleteConfirm: static name => Strings.Format(nameof(Strings.Group_Manager_DeleteConfirmFormat), name) + Environment.NewLine + Strings.Group_Manager_DeleteConfirmNote,
            SelectFirstMessage: Strings.Group_Manager_SelectFirst,
            PrimaryActionText: Strings.Group_Manager_Install,
            OnPrimaryAction: (win, name) => SafeFireAndForget.RunHandler(() => MainWindow.RunGroupInstallFlowAsync(win, vm, name), "整组安装"),
            ValidateName: name =>
            {
                if (string.Equals(name, vm.GroupFilterOptions.FirstOrDefault()?.Name, StringComparison.OrdinalIgnoreCase))
                    return Strings.Format(nameof(Strings.Main_Group_ErrorReservedNameFormat), name);
                if (vm.GroupFilterOptions.Skip(1).Any(o => string.Equals(o.Name, name, StringComparison.OrdinalIgnoreCase)))
                    return Strings.Main_Group_ErrorAlreadyExists;
                return null;
            },
            PrepareTheme: static win =>
            {
                AppTheme.EnsureForWindow(win);
                AppTheme.EnsureDeferredThemeMerged(win);
            },
            ShowMessage: static (win, msg, img) => AppDialog.Show(win, msg, Strings.Group_Manager_Title, MessageBoxButton.OK, img),
            ConfirmDelete: static (win, name) => AppDialog.Show(
                win,
                Strings.Format(nameof(Strings.Group_Manager_DeleteConfirmFormat), name) + Environment.NewLine + Strings.Group_Manager_DeleteConfirmNote,
                Strings.Group_Manager_Title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes))
    {
    }
}

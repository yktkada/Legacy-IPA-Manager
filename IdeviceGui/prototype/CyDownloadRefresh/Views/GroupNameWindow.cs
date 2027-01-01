using CyDownloadRefresh.Resources;
using IdeviceShared;

namespace CyDownloadRefresh.Views;

internal sealed class GroupNameWindow : GroupNameDialog
{
    public GroupNameWindow(Func<string, string?> validate, string initialName = "")
        : base(new GroupNameDialogOptions(
            Title: Strings.GroupName_Title,
            PromptLabel: Strings.GroupMgr_NewGroupHint,
            OkText: Strings.Dialog_OK,
            CancelText: Strings.Dialog_Cancel,
            InitialName: initialName,
            Validate: validate,
            PrepareTheme: static win =>
            {
                AppTheme.EnsureForWindow(win);
                AppTheme.EnsureDeferredThemeMerged(win);
            }))
    {
    }
}

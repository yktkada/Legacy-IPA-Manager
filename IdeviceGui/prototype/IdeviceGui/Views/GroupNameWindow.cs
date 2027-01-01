using IdeviceGui.Resources;
using IdeviceShared;

namespace IdeviceGui.Views;

internal sealed class GroupNameWindow : GroupNameDialog
{
    public GroupNameWindow(string title, string initial)
        : base(new GroupNameDialogOptions(
            Title: title,
            PromptLabel: Strings.Group_Name_Label,
            OkText: Strings.Group_Common_Ok,
            CancelText: Strings.Group_Common_Cancel,
            InitialName: initial,
            Validate: static name => name.Length == 0 ? Strings.Group_Name_EmptyWarning : null,
            PrepareTheme: static win =>
            {
                AppTheme.EnsureForWindow(win);
                AppTheme.EnsureDeferredThemeMerged(win);
            }))
    {
    }
}

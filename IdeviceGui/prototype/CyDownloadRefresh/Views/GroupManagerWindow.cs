using System.Windows;
using CyDownloadRefresh.Core.Orchestration;
using CyDownloadRefresh.Resources;
using IdeviceShared;

namespace CyDownloadRefresh.Views;

/// <summary>
/// 精简版用户分组管理弹窗（复用 <see cref="GroupManagerDialog"/>，无组内成员编辑器）：
/// 仅提供新建/重命名/删除分组；保留 <see cref="UserGroup.Members"/> 原始列表不丢失。
/// </summary>
internal sealed class GroupManagerWindow : GroupManagerDialog
{
    private readonly WorkingGroupController _controller;

    public GroupManagerWindow(
        UserGroupsFile initial,
        string? activeGroupName = null)
        : this(new WorkingGroupController(initial), activeGroupName)
    {
    }

    private GroupManagerWindow(WorkingGroupController controller, string? activeGroupName)
        : base(controller, new GroupManagerDialogOptions(
            Title: Strings.GroupMgr_Title,
            CreateText: Strings.GroupMgr_AddGroup,
            RenameText: Strings.GroupMgr_RenameGroup,
            DeleteText: Strings.GroupMgr_DeleteGroup,
            CloseText: Strings.Dialog_OK,
            CreateTitle: Strings.GroupName_Title,
            RenameTitle: Strings.GroupMgr_RenameGroup,
            NamePromptLabel: Strings.GroupMgr_NewGroupHint,
            NameEmptyWarning: Strings.GroupMgr_Error_EmptyName,
            OkText: Strings.Dialog_OK,
            CancelText: Strings.Dialog_Cancel,
            FormatDeleteConfirm: static name => Strings.Format(nameof(Strings.GroupMgr_DeleteConfirmFormat), name),
            SelectFirstMessage: Strings.GroupMgr_NewGroupHint,
            PrepareTheme: static win =>
            {
                AppTheme.EnsureForWindow(win);
                AppTheme.EnsureDeferredThemeMerged(win);
            },
            ShowMessage: static (win, msg, img) => AppDialog.Show(win, msg, Strings.GroupMgr_Title, MessageBoxButton.OK, img),
            ConfirmDelete: static (win, name) => AppDialog.Show(
                win,
                Strings.Format(nameof(Strings.GroupMgr_DeleteConfirmFormat), name),
                Strings.GroupMgr_Title,
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) == MessageBoxResult.Yes))
    {
        _controller = controller;
        if (!string.IsNullOrWhiteSpace(activeGroupName))
            Refresh(activeGroupName);

        Closing += (_, _) =>
        {
            if (_controller.HasChanges)
                ResultFile = _controller.Snapshot();
            SelectedGroup = SelectedGroupName;
        };
    }

    internal UserGroupsFile? ResultFile { get; private set; }
    internal string? SelectedGroup { get; private set; }

    private sealed class WorkingGroupController : IGroupManagerController
    {
        private readonly int _version;
        private readonly List<UserGroup> _groups;

        public WorkingGroupController(UserGroupsFile initial)
        {
            _version = initial?.Version is > 0 ? initial.Version : 1;
            _groups = (initial?.Groups ?? [])
                .Select(g => new UserGroup { Name = g.Name, Members = g.Members is null ? [] : [.. g.Members] })
                .ToList();
        }

        public bool HasChanges { get; private set; }

        public IReadOnlyList<string> GetGroupNames()
            => _groups.Select(g => g.Name).ToList();

        public string? CreateGroup(string name)
        {
            var trimmed = (name ?? string.Empty).Trim();
            var err = ValidateName(trimmed, except: null);
            if (err is not null) return err;
            _groups.Add(new UserGroup { Name = trimmed, Members = [] });
            HasChanges = true;
            return null;
        }

        public string? RenameGroup(string oldName, string newName)
        {
            var idx = _groups.FindIndex(g => string.Equals(g.Name, oldName, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return null;
            var trimmed = (newName ?? string.Empty).Trim();
            if (string.Equals(_groups[idx].Name, trimmed, StringComparison.Ordinal))
                return null;
            var err = ValidateName(trimmed, except: _groups[idx].Name);
            if (err is not null) return err;
            _groups[idx].Name = trimmed;
            HasChanges = true;
            return null;
        }

        public string? DeleteGroup(string name)
        {
            var idx = _groups.FindIndex(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return null;
            _groups.RemoveAt(idx);
            HasChanges = true;
            return null;
        }

        public UserGroupsFile Snapshot() => new()
        {
            Version = _version,
            Groups = _groups
                .Where(g => !string.IsNullOrWhiteSpace(g.Name))
                .Select(g => new UserGroup
                {
                    Name = g.Name.Trim(),
                    Members = [.. (g.Members ?? []).Distinct(StringComparer.Ordinal)],
                })
                .ToList(),
        };

        private string? ValidateName(string rawName, string? except)
        {
            var code = UserGroupsStore.ValidateName(Snapshot(), rawName, except);
            return code switch
            {
                "name-empty" => Strings.GroupMgr_Error_EmptyName,
                "name-reserved" => Strings.GroupMgr_Error_ReservedName,
                "name-exists" => Strings.GroupMgr_Error_DuplicateName,
                _ => null,
            };
        }
    }
}

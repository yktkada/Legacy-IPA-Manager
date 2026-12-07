using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using CyDownloadRefresh.Core.Orchestration;
using CyDownloadRefresh.Resources;

namespace CyDownloadRefresh.Views;

public partial class GroupManagerWindow : Window
{
    private readonly ObservableCollection<EditableGroup> _groups = [];
    private readonly ObservableCollection<MemberEntry> _members = [];
    private readonly IReadOnlyDictionary<string, string> _displayNames;
    private readonly IReadOnlyList<string> _selectedPackageIds;

    internal GroupManagerWindow(
        UserGroupsFile initial,
        string? activeGroupName = null,
        IReadOnlyDictionary<string, string>? displayNames = null,
        IReadOnlyList<string>? selectedPackageIds = null)
    {
        AppTheme.EnsureForWindow(this);
        InitializeComponent();

        _displayNames = displayNames ?? new Dictionary<string, string>(StringComparer.Ordinal);
        _selectedPackageIds = selectedPackageIds?.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToList() ?? [];

        foreach (var g in initial.Groups)
        {
            _groups.Add(new EditableGroup
            {
                Name = g.Name,
                Members = [.. g.Members],
            });
        }

        GroupsList.ItemsSource = _groups;
        MembersList.ItemsSource = _members;

        if (_selectedPackageIds.Count > 0)
        {
            AddSelectedBtn.Content = string.Format(CultureInfo.InvariantCulture, Strings.GroupMgr_AddSelectedFormat, _selectedPackageIds.Count);
            AddSelectedBtn.Visibility = Visibility.Visible;
        }

        if (!string.IsNullOrWhiteSpace(activeGroupName))
        {
            var match = _groups.FirstOrDefault(g => string.Equals(g.Name, activeGroupName, StringComparison.OrdinalIgnoreCase));
            if (match is not null) GroupsList.SelectedItem = match;
        }

        if (GroupsList.SelectedItem is null && _groups.Count > 0)
            GroupsList.SelectedIndex = 0;

        RefreshMembers();
        UpdateButtons();
    }

    internal UserGroupsFile? ResultFile { get; private set; }
    internal string? SelectedGroupName { get; private set; }

    private EditableGroup? CurrentGroup => GroupsList.SelectedItem as EditableGroup;

    private UserGroupsFile SnapshotWorkingGroups() => new()
    {
        Version = 1,
        Groups = _groups.Select(g => new UserGroup { Name = g.Name, Members = [.. g.Members] }).ToList(),
    };

    private string? ValidateGroupNameInput(string rawName, EditableGroup? exceptGroup)
    {
        var code = UserGroupsStore.ValidateName(SnapshotWorkingGroups(), rawName, exceptGroup?.Name);
        return code switch
        {
            "name-empty" => Strings.GroupMgr_Error_EmptyName,
            "name-reserved" => Strings.GroupMgr_Error_ReservedName,
            "name-exists" => Strings.GroupMgr_Error_DuplicateName,
            _ => null,
        };
    }

    private void RefreshMembers()
    {
        _members.Clear();
        if (CurrentGroup is not { } g) return;
        foreach (var pkgId in g.Members)
        {
            var display = _displayNames.TryGetValue(pkgId, out var name) &&
                          !string.IsNullOrWhiteSpace(name) &&
                          !string.Equals(name, pkgId, StringComparison.Ordinal)
                ? $"{name} ({pkgId})"
                : pkgId;
            _members.Add(new MemberEntry(pkgId, display));
        }
    }

    private void UpdateButtons()
    {
        var hasGroup = CurrentGroup is not null;
        RenameGroupBtn.IsEnabled = hasGroup;
        DeleteGroupBtn.IsEnabled = hasGroup;
        RemoveMemberBtn.IsEnabled = hasGroup && MembersList.SelectedItems.Count > 0;
        AddSelectedBtn.IsEnabled = hasGroup && _selectedPackageIds.Count > 0;
    }

    private void OnGroupSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ErrorText.Text = "";
        GroupNameBox.Text = CurrentGroup?.Name ?? "";
        RefreshMembers();
        UpdateButtons();
    }

    private void OnMemberSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateButtons();

    private void OnAddGroupClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        var name = GroupNameBox.Text.Trim();
        if (ValidateGroupNameInput(name, exceptGroup: null) is { } err)
        {
            ErrorText.Text = err;
            return;
        }

        var added = new EditableGroup { Name = name };
        _groups.Add(added);
        GroupsList.SelectedItem = added;
        UpdateButtons();
    }

    private void OnRenameGroupClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        if (CurrentGroup is not { } g) return;
        var nextName = GroupNameBox.Text.Trim();
        if (string.Equals(g.Name, nextName, StringComparison.Ordinal)) return;

        if (ValidateGroupNameInput(nextName, exceptGroup: g) is { } err)
        {
            ErrorText.Text = err;
            return;
        }

        var index = _groups.IndexOf(g);
        var updated = new EditableGroup { Name = nextName, Members = [.. g.Members] };
        _groups[index] = updated;
        GroupsList.SelectedItem = updated;
        UpdateButtons();
    }

    private void OnDeleteGroupClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        if (CurrentGroup is not { } g) return;
        _groups.Remove(g);
        _members.Clear();
        if (_groups.Count > 0) GroupsList.SelectedIndex = 0;
        UpdateButtons();
    }

    private void OnAddSelectedPackagesClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        if (CurrentGroup is not { } g || _selectedPackageIds.Count == 0) return;

        var changed = false;
        foreach (var pkgId in _selectedPackageIds)
        {
            if (!g.Members.Contains(pkgId, StringComparer.Ordinal))
            {
                g.Members.Add(pkgId);
                changed = true;
            }
        }

        if (changed)
        {
            RefreshCurrentGroupLabel();
            RefreshMembers();
        }
    }

    private void OnMembersKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Delete)
        {
            OnRemoveMemberClick(sender, e);
            e.Handled = true;
        }
    }

    private void OnRemoveMemberClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = "";
        if (CurrentGroup is not { } g) return;
        var toRemove = MembersList.SelectedItems.OfType<MemberEntry>().Select(m => m.PackageId).ToHashSet(StringComparer.Ordinal);
        if (toRemove.Count == 0) return;

        g.Members.RemoveAll(m => toRemove.Contains(m));
        RefreshCurrentGroupLabel();
        RefreshMembers();
        UpdateButtons();
    }

    private void RefreshCurrentGroupLabel()
    {
        if (CurrentGroup is not { } g) return;
        var idx = _groups.IndexOf(g);
        if (idx >= 0) GroupsList.Items.Refresh();
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        ResultFile = new UserGroupsFile
        {
            Version = 1,
            Groups = _groups
                .Where(g => !string.IsNullOrWhiteSpace(g.Name))
                .Select(g => new UserGroup
                {
                    Name = g.Name.Trim(),
                    Members = [.. g.Members.Distinct(StringComparer.Ordinal)],
                })
                .ToList(),
        };
        SelectedGroupName = CurrentGroup?.Name;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;

    private sealed class EditableGroup
    {
        public string Name { get; set; } = "";
        public List<string> Members { get; set; } = [];
        public string DisplayLabel => $"{Name} ({Members.Count})";
    }

    private sealed record MemberEntry(string PackageId, string DisplayText);
}

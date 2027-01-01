using System.Windows;
using CyDownloadRefresh.Resources;
using CyDownloadRefresh.ViewModels;
using IdeviceShared;

namespace CyDownloadRefresh.Views;

internal partial class CyAdvancedFilterWindow : Window
{
    private readonly CyFilterScope _scope;
    private readonly Action<CyAdvancedFilterState> _onApply;
    private readonly CyAdvancedFilterState _working;
    private readonly AdvancedFilterEditorHost _host;

    private static FilterColumnDescriptor[] BuildColumnDescriptors(CyFilterScope scope)
    {
        if (scope == CyFilterScope.Browse)
        {
            return
            [
                TextCol(CyFilterColumn.Name, Strings.Col_Name),
                TextCol(CyFilterColumn.PackageId, Strings.Col_PackageId),
                VersionCol(CyFilterColumn.Version, Strings.Col_Version),
                TextCol(CyFilterColumn.Repo, Strings.Col_Repo),
                TextCol(CyFilterColumn.Section, Strings.Col_Section),
                VersionCol(CyFilterColumn.Compatibility, Strings.Col_Compatibility, Strings.Filter_Mode_TargetIos),
                SizeCol(CyFilterColumn.SizeMb, Strings.Col_Size),
                CheckCol(CyFilterColumn.CacheState, Strings.Filter_Col_CacheState,
                    [new("cached", Strings.Filter_Cache_Cached), new("not_cached", Strings.Filter_Cache_NotCached)]),
            ];
        }

        return
        [
            TextCol(CyFilterColumn.Name, Strings.Col_Name),
            TextCol(CyFilterColumn.PackageId, Strings.Col_PackageId),
            VersionCol(CyFilterColumn.Version, Strings.Col_Version),
            TextCol(CyFilterColumn.Repo, Strings.Col_Repo),
            VersionCol(CyFilterColumn.Compatibility, Strings.Col_Compatibility, Strings.Filter_Mode_TargetIos),
            SizeCol(CyFilterColumn.SizeMb, Strings.Col_Size),
            CheckCol(CyFilterColumn.MissingState, Strings.Filter_Col_MissingState,
                [new("normal", Strings.Filter_Missing_Normal), new("missing", Strings.Filter_Missing_Missing)]),
            CheckCol(CyFilterColumn.GroupState, Strings.Filter_Col_GroupState,
                [new("grouped", Strings.Filter_Group_Grouped), new("single", Strings.Filter_Group_Single)]),
        ];
    }

    private static FilterColumnDescriptor TextCol(CyFilterColumn col, string label) => new()
    {
        Key = col.ToString(),
        Label = label,
        EditorKind = FilterEditorKind.Text,
        TextWidth = 240,
        TextModeWidth = 86,
    };

    private static FilterColumnDescriptor VersionCol(CyFilterColumn col, string label, string? exactLabel = null) => new()
    {
        Key = col.ToString(),
        Label = label,
        EditorKind = FilterEditorKind.VersionOrRange,
        VersionExactLabel = exactLabel,
        VersionModeWidth = 104,
    };

    private static FilterColumnDescriptor SizeCol(CyFilterColumn col, string label) => new()
    {
        Key = col.ToString(),
        Label = label,
        EditorKind = FilterEditorKind.RangeMb,
        RangeBoxWidth = 86,
    };

    private static FilterColumnDescriptor CheckCol(CyFilterColumn col, string label, FilterOptionItem[] options) => new()
    {
        Key = col.ToString(),
        Label = label,
        EditorKind = FilterEditorKind.CheckList,
        Options = options,
        OptionValueEquals = static (a, b) => string.Equals(a, b, StringComparison.Ordinal),
    };

    public CyAdvancedFilterWindow(
        CyFilterScope scope,
        CyAdvancedFilterState state,
        Action<CyAdvancedFilterState> onApply,
        Window owner)
    {
        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();
        Owner = owner;
        _scope = scope;
        _onApply = onApply;
        Title = scope == CyFilterScope.Browse ? Strings.Filter_Title_Browse : Strings.Filter_Title_Library;
        _working = state.Clone();

        var descriptors = BuildColumnDescriptors(scope);
        _host = new AdvancedFilterEditorHost(
            GroupsPanel,
            descriptors,
            new AdvancedFilterDialogStrings
            {
                GroupHeaderFormat = Strings.Filter_Group_HeaderFormat,
                GroupJoinLabel = Strings.Filter_Group_JoinLabel,
                JoinAnd = Strings.Filter_Join_And,
                JoinOr = Strings.Filter_Join_Or,
                AddCondition = Strings.Filter_AddCondition,
                RemoveGroup = Strings.Filter_RemoveGroup,
                TextModeExact = Strings.Search_ModeExact,
                TextModeContains = Strings.Search_ModeContains,
                ModeRange = Strings.Filter_Mode_Range,
            },
            AppTheme.SurfaceSubtleBrushKey,
            columnComboWidth: 140,
            rowRoundedCorners: true);

        _host.Load(_working.Groups.Select(ToDraft).ToList());
    }

    private static FilterGroupDraft ToDraft(CyFilterGroup group) => new()
    {
        JoinIsOr = group.Join == CyFilterJoin.Or,
        Conditions = group.Conditions.Select(c => new FilterConditionDraft
        {
            ColumnKey = c.Column.ToString(),
            Enabled = c.Enabled,
            TextIsExact = c.TextMode == CyTextFilterMode.Exact,
            Text = c.Text,
            Min = c.Min,
            Max = c.Max,
            SelectedValues = [.. c.Selected],
        }).ToList(),
    };

    private void OnAddGroupClick(object sender, RoutedEventArgs e) => _host.AddGroup();

    private void OnClearAllClick(object sender, RoutedEventArgs e) => _host.ClearAll();

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        var state = CollectState();
        var duplicate = state.Groups
            .SelectMany(g => g.Conditions)
            .GroupBy(c => c.Column)
            .FirstOrDefault(g => g.Count() > 1);
        if (duplicate is not null)
        {
            AppDialog.Show(this,
                Strings.Format(nameof(Strings.Filter_DuplicateColumnFormat), _host.GetColumnLabel(duplicate.Key.ToString())),
                Title,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        foreach (var cond in state.Groups.SelectMany(g => g.Conditions))
        {
            if (cond.Column != CyFilterColumn.SizeMb) continue;
            if (!FilterValueMatchers.TryValidateRangeMb(cond.Min, cond.Max, out var normMin, out var normMax, out _, out _))
            {
                AppDialog.Show(this, Strings.Filter_InvalidSizeRange, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            cond.Min = normMin;
            cond.Max = normMax;
        }

        state.Enabled = state.HasActiveConditions;
        _onApply(state);
        Close();
    }

    private CyAdvancedFilterState CollectState()
    {
        var preservedRepoSelected = _working.Groups.Count > 0
            ? _working.Groups[0].Conditions.FirstOrDefault(c => c.Column == CyFilterColumn.Repo)?.Selected
            : null;

        var state = new CyAdvancedFilterState { Enabled = _working.Enabled };
        foreach (var groupDraft in _host.CollectGroups())
        {
            var fg = new CyFilterGroup
            {
                Join = groupDraft.JoinIsOr ? CyFilterJoin.Or : CyFilterJoin.And,
            };
            foreach (var cd in groupDraft.Conditions)
            {
                var col = Enum.Parse<CyFilterColumn>(cd.ColumnKey);
                var selected = cd.SelectedValues.Count > 0
                    ? new List<string>(cd.SelectedValues)
                    : col == CyFilterColumn.Repo &&
                      state.Groups.Count == 0 &&
                      string.IsNullOrWhiteSpace(cd.Text) &&
                      cd.Enabled &&
                      preservedRepoSelected is { Count: > 0 }
                        ? new List<string>(preservedRepoSelected)
                        : [];
                var cond = new CyFilterCondition
                {
                    Column = col,
                    Enabled = cd.Enabled,
                    TextMode = cd.TextIsExact ? CyTextFilterMode.Exact : CyTextFilterMode.Contains,
                    Text = cd.Text,
                    Min = cd.Min,
                    Max = cd.Max,
                    Selected = selected,
                };
                if (!cond.IsBlank) fg.Conditions.Add(cond);
            }
            if (fg.Conditions.Count > 0) state.Groups.Add(fg);
        }
        return state;
    }
}

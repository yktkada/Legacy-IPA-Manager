using System.Windows;
using IdeviceIndex.Resources;
using IdeviceShared;

namespace IdeviceIndex;

internal partial class IndexAdvancedFilterWindow : Window
{
    private readonly Action<IndexAdvancedFilterState> _onApply;
    private readonly IndexAdvancedFilterState _working;
    private readonly AdvancedFilterEditorHost _host;

    private static FilterColumnDescriptor[] BuildColumnDescriptors() =>
    [
        TextCol(IndexFilterColumn.Title, Strings.Column_Title),
        TextCol(IndexFilterColumn.BundleId, "BundleId"),
        VersionCol(IndexFilterColumn.Version, Strings.Column_Version),
        VersionCol(IndexFilterColumn.MinOs, Strings.Column_MinOs),
        new()
        {
            Key = nameof(IndexFilterColumn.SizeMb),
            Label = Strings.Filter_Col_SizeMb,
            EditorKind = FilterEditorKind.RangeMb,
            RangeBoxWidth = 90,
        },
        new()
        {
            Key = nameof(IndexFilterColumn.DeviceFamily),
            Label = Strings.Column_DeviceFamily,
            EditorKind = FilterEditorKind.CheckList,
            Options = [new("iPhone", "iPhone"), new("iPad", "iPad"), new("AppleTV", "AppleTV")],
            CheckBoxMargin = new Thickness(0, 0, 12, 0),
        },
        TextCol(IndexFilterColumn.Category, Strings.Column_Category),
        TextCol(IndexFilterColumn.Developer, Strings.Filter_Col_Developer),
        TextCol(IndexFilterColumn.Source, Strings.Filter_Col_Source),
        TextCol(IndexFilterColumn.Description, Strings.Filter_Col_Description),
    ];

    private static FilterColumnDescriptor TextCol(IndexFilterColumn col, string label) => new()
    {
        Key = col.ToString(),
        Label = label,
        EditorKind = FilterEditorKind.Text,
        TextWidth = 260,
        TextModeWidth = 96,
    };

    private static FilterColumnDescriptor VersionCol(IndexFilterColumn col, string label) => new()
    {
        Key = col.ToString(),
        Label = label,
        EditorKind = FilterEditorKind.VersionOrRange,
        VersionModeWidth = 96,
    };

    public IndexAdvancedFilterWindow(
        IndexAdvancedFilterState state,
        Action<IndexAdvancedFilterState> onApply,
        Window? owner = null)
    {
        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();
        Owner = owner;
        _onApply = onApply;
        _working = state.Clone();

        _host = new AdvancedFilterEditorHost(
            GroupsPanel,
            BuildColumnDescriptors(),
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
            rowRoundedCorners: false);

        _host.Load(_working.Groups.Select(ToDraft).ToList());
    }

    private static FilterGroupDraft ToDraft(IndexAdvancedFilterGroup group) => new()
    {
        JoinIsOr = group.Join == IndexFilterJoin.Or,
        Conditions = group.Conditions.Select(c => new FilterConditionDraft
        {
            ColumnKey = c.Column.ToString(),
            Enabled = c.Enabled,
            TextIsExact = c.TextMode == IndexTextFilterMode.Exact,
            Text = c.Text,
            Min = c.Min,
            Max = c.Max,
            SelectedValues = [.. c.Selected],
            OriginalSource = c,
        }).ToList(),
    };

    private void OnAddGroupClick(object sender, RoutedEventArgs e) => _host.AddGroup();

    private void OnClearAllClick(object sender, RoutedEventArgs e) => _host.ClearAll();

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        var state = CollectState();
        if (!TryValidateAndNormalizeSizeConditions(state, out var error))
        {
            AppDialog.Show(this, error ?? "", Strings.Filter_Title, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        _onApply(state);
        Close();
    }

    internal static bool TryValidateAndNormalizeSizeConditions(IndexAdvancedFilterState state, out string? errorMessage)
    {
        ArgumentNullException.ThrowIfNull(state);
        errorMessage = null;

        foreach (var group in state.Groups)
        {
            foreach (var cond in group.Conditions)
            {
                if (!cond.Enabled || cond.Column != IndexFilterColumn.SizeMb)
                    continue;

                var hasMin = !string.IsNullOrWhiteSpace(cond.Min);
                var hasMax = !string.IsNullOrWhiteSpace(cond.Max);
                long minBytes = 0;
                long maxBytes = 0;

                if (hasMin && !IndexAdvancedFilterState.TryParseSizeBytes(cond.Min, out minBytes))
                {
                    errorMessage = Strings.Format(nameof(Strings.Filter_Error_InvalidSizeFormat), cond.Min.Trim());
                    return false;
                }

                if (hasMax && !IndexAdvancedFilterState.TryParseSizeBytes(cond.Max, out maxBytes))
                {
                    errorMessage = Strings.Format(nameof(Strings.Filter_Error_InvalidSizeFormat), cond.Max.Trim());
                    return false;
                }

                if (hasMin && hasMax && minBytes > maxBytes)
                {
                    (cond.Min, cond.Max) = (cond.Max, cond.Min);
                    cond.MaxExclusive = false;
                }
            }
        }

        return true;
    }

    private IndexAdvancedFilterState CollectState()
    {
        var state = new IndexAdvancedFilterState { Enabled = _working.Enabled };
        foreach (var groupDraft in _host.CollectGroups())
        {
            var filterGroup = new IndexAdvancedFilterGroup
            {
                Join = groupDraft.JoinIsOr ? IndexFilterJoin.Or : IndexFilterJoin.And,
            };
            foreach (var cd in groupDraft.Conditions)
            {
                var col = Enum.Parse<IndexFilterColumn>(cd.ColumnKey);
                var condition = new IndexAdvancedFilterCondition
                {
                    Column = col,
                    Enabled = cd.Enabled,
                    TextMode = cd.TextIsExact ? IndexTextFilterMode.Exact : IndexTextFilterMode.Contains,
                    Text = cd.Text,
                    Min = cd.Min,
                    Max = cd.Max,
                    Selected = [.. cd.SelectedValues],
                };
                if (cd.OriginalSource is IndexAdvancedFilterCondition original &&
                    condition.Column == original.Column &&
                    condition.Column == IndexFilterColumn.SizeMb)
                {
                    var targetMax = (condition.Max ?? "").Trim();
                    var sourceMax = (original.Max ?? "").Trim();
                    condition.MaxExclusive = original.MaxExclusive
                        && targetMax.Length > 0
                        && string.Equals(targetMax, sourceMax, StringComparison.Ordinal);
                }
                if (!condition.IsBlank) filterGroup.Conditions.Add(condition);
            }
            if (filterGroup.Conditions.Count > 0)
                state.Groups.Add(filterGroup);
        }
        return state;
    }
}

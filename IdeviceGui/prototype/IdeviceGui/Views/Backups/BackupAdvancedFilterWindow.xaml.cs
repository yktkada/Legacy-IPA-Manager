using System.Globalization;
using System.Windows;
using IdeviceGui.Resources;
using IdeviceGui.ViewModels.Backups;
using IdeviceShared;

namespace IdeviceGui.Views.Backups;

internal static class BackupAdvancedFilterDialog
{
    private static FilterColumnDescriptor[] BuildColumnDescriptors() =>
    [
        new() { Key = nameof(BackupFilterColumn.AppName), Label = Strings.Backups_Col_AppName, EditorKind = FilterEditorKind.Text },
        new() { Key = nameof(BackupFilterColumn.BundleId), Label = "BundleId", EditorKind = FilterEditorKind.Text },
        new() { Key = nameof(BackupFilterColumn.Version), Label = Strings.Backups_Col_Version, EditorKind = FilterEditorKind.Text },
        new() { Key = nameof(BackupFilterColumn.SourceDevice), Label = Strings.Backups_Col_SourceDevice, EditorKind = FilterEditorKind.Text },
        new()
        {
            Key = nameof(BackupFilterColumn.Channel),
            Label = Strings.Backups_Col_Channel,
            EditorKind = FilterEditorKind.CheckList,
            Options =
            [
                new(AfcBackupContracts.ChannelAfc2, AfcBackupContracts.ChannelAfc2),
                new(AfcBackupContracts.ChannelHouseArrest, AfcBackupContracts.ChannelHouseArrest),
            ],
        },
        new()
        {
            Key = nameof(BackupFilterColumn.IncludeCaches),
            Label = Strings.Backups_Col_Caches,
            EditorKind = FilterEditorKind.CheckList,
            Options =
            [
                new("yes", Strings.Backups_Value_Yes),
                new("no", Strings.Backups_Value_No),
            ],
        },
        new()
        {
            Key = nameof(BackupFilterColumn.FilesCount),
            Label = Strings.Backups_Col_Files,
            EditorKind = FilterEditorKind.RangeMb,
            RangeUnitPrefix = " ",
            RangeUnitSuffix = "",
        },
        new()
        {
            Key = nameof(BackupFilterColumn.SizeMb),
            Label = Strings.Backups_Col_Size,
            EditorKind = FilterEditorKind.RangeMb,
        },
    ];

    public static void Show(Window? owner, BackupAdvancedFilterState initial, Action<BackupAdvancedFilterState> onApply)
    {
        var drafts = initial.Groups.Select(g => new FilterGroupDraft
        {
            JoinIsOr = g.Join == SharedFilterJoin.Or,
            Conditions = g.Conditions.Select(c => new FilterConditionDraft
            {
                ColumnKey = c.Column.ToString(),
                Enabled = c.Enabled,
                TextIsExact = c.TextMode == SharedTextFilterMode.Exact,
                Text = c.Text,
                Min = c.Min,
                Max = c.Max,
                SelectedValues = [.. c.Selected],
                OriginalSource = c,
            }).ToList(),
        }).ToList();

        var options = new SharedAdvancedFilterDialogOptions
        {
            Title = Strings.Filter_Title,
            Hint = Strings.Filter_Hint,
            ClearAllText = Strings.Filter_ClearAll,
            AddGroupText = Strings.Filter_AddGroup,
            ApplyText = Strings.Filter_Apply,
            CancelText = Strings.Filter_Cancel,
            DuplicateColumnFormat = Strings.Filter_DuplicateColumnFormat,
            Strings = new AdvancedFilterDialogStrings
            {
                GroupHeaderFormat = Strings.Filter_Group_HeaderFormat,
                GroupJoinLabel = Strings.Filter_Group_JoinLabel,
                JoinAnd = Strings.Filter_Join_And,
                JoinOr = Strings.Filter_Join_Or,
                AddCondition = Strings.Filter_AddCondition,
                RemoveGroup = Strings.Filter_RemoveGroup,
                TextModeExact = Strings.Main_Search_ModeExact,
                TextModeContains = Strings.Main_Search_ModeContains,
                ModeRange = Strings.Filter_Mode_Range,
            },
            Columns = BuildColumnDescriptors(),
            SubtleSurfaceBrushKey = AppTheme.SurfaceSubtleBrushKey,
            PrepareTheme = w =>
            {
                AppTheme.EnsureForWindow(w);
                AppTheme.EnsureDeferredThemeMerged(w);
            },
            ShowWarning = (w, msg, title) => AppDialog.Show(w, msg, title, MessageBoxButton.OK, MessageBoxImage.Warning),
            IsBlankCondition = IsBlankDraft,
            ValidateDrafts = ValidateAndNormalizeDrafts,
        };

        SharedAdvancedFilterDialog.Show(owner, options, drafts, collected =>
        {
            var next = new BackupAdvancedFilterState { Enabled = initial.Enabled };
            foreach (var gDraft in collected)
            {
                var group = new BackupFilterGroup { Join = gDraft.JoinIsOr ? SharedFilterJoin.Or : SharedFilterJoin.And };
                foreach (var cDraft in gDraft.Conditions)
                {
                    if (!TryCreateCondition(cDraft, out var cond) || cond.IsBlank) continue;
                    if (cDraft.OriginalSource is BackupFilterCondition original)
                        PreserveHiddenSemantics(cond, original);
                    group.Conditions.Add(cond);
                }
                if (group.Conditions.Count > 0) next.Groups.Add(group);
            }
            onApply(next);
        });
    }

    private static bool TryCreateCondition(FilterConditionDraft cDraft, out BackupFilterCondition condition)
    {
        if (!Enum.TryParse<BackupFilterColumn>(cDraft.ColumnKey, out var col))
        {
            condition = null!;
            return false;
        }
        condition = new BackupFilterCondition
        {
            Column = col,
            Enabled = cDraft.Enabled,
            TextMode = cDraft.TextIsExact ? SharedTextFilterMode.Exact : SharedTextFilterMode.Contains,
            Text = cDraft.Text,
            Min = cDraft.Min,
            Max = cDraft.Max,
            Selected = [.. cDraft.SelectedValues],
        };
        return true;
    }

    private static bool IsBlankDraft(FilterConditionDraft draft)
        => !TryCreateCondition(draft, out var condition) || condition.IsBlank;

    internal static void PreserveHiddenSemantics(BackupFilterCondition target, BackupFilterCondition source)
    {
        if (target.Column != source.Column || target.Column != BackupFilterColumn.SizeMb)
            return;

        var targetMax = (target.Max ?? "").Trim();
        var sourceMax = (source.Max ?? "").Trim();
        target.MaxExclusive = source.MaxExclusive
            && targetMax.Length > 0
            && string.Equals(targetMax, sourceMax, StringComparison.Ordinal);
    }

    private static string? ValidateAndNormalizeDrafts(IReadOnlyList<FilterGroupDraft> groups)
    {
        foreach (var draft in groups.SelectMany(g => g.Conditions))
        {
            if (!Enum.TryParse<BackupFilterColumn>(draft.ColumnKey, out var col))
                continue;

            var hasMin = !string.IsNullOrWhiteSpace(draft.Min);
            var hasMax = !string.IsNullOrWhiteSpace(draft.Max);

            if (col == BackupFilterColumn.FilesCount)
            {
                int minInt = 0, maxInt = 0;
                if (hasMin)
                {
                    if (!int.TryParse(draft.Min.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out minInt))
                        return Strings.Filter_Quick_InvalidCountRange;
                    draft.Min = minInt.ToString(CultureInfo.InvariantCulture);
                }
                if (hasMax)
                {
                    if (!int.TryParse(draft.Max.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out maxInt))
                        return Strings.Filter_Quick_InvalidCountRange;
                    draft.Max = maxInt.ToString(CultureInfo.InvariantCulture);
                }
                if (hasMin && hasMax && minInt > maxInt)
                {
                    (draft.Min, draft.Max) = (draft.Max, draft.Min);
                    draft.OriginalSource = null;
                }
                continue;
            }

            if (col != BackupFilterColumn.SizeMb)
                continue;

            double minVal = 0, maxVal = 0;
            if ((hasMin && !FilterValueMatchers.TryParseNonNegativeFiniteMb(draft.Min, out minVal)) ||
                (hasMax && !FilterValueMatchers.TryParseNonNegativeFiniteMb(draft.Max, out maxVal)))
                return Strings.Filter_Quick_InvalidSizeRange;
            if (hasMin && hasMax && minVal > maxVal)
            {
                (draft.Min, draft.Max) = (draft.Max, draft.Min);
                draft.OriginalSource = null;
            }
        }
        return null;
    }
}

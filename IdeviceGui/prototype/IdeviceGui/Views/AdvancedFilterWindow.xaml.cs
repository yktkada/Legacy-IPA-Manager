using System.Windows;
using System.Windows.Controls;
using IdeviceGui.Resources;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;

namespace IdeviceGui.Views;

/// <summary>
/// 高级筛选窗口（2026-11-05；2026-12-30 复用共享 <see cref="AdvancedFilterEditorHost"/>）：
/// 组内 AND/OR、组间 AND、同一列不能重复；条件持久化由 MainViewModel 负责。
/// </summary>
internal partial class AdvancedFilterWindow : Window
{
    private readonly Action<AdvancedFilterState> _onApply;
    private readonly AdvancedFilterState _working;
    private readonly AdvancedFilterEditorHost _host;

    internal static readonly string[] PhoneSides = { "", AdvancedFilterCondition.DeviceFamilyAny, "4.7\"/5.5\"", "4\"", "3.5\"", "OG 3.5\"" };
    internal static readonly string[] PadSides = { "", AdvancedFilterCondition.DeviceFamilyAny, "iPad Retina", "iPad" };

    internal sealed record FamilyOption(string Value, string Label);

    internal static FamilyOption[] GetPhoneSideOptions() => BuildFamilyOptions(PhoneSides);

    internal static FamilyOption[] GetPadSideOptions() => BuildFamilyOptions(PadSides);

    private static FamilyOption[] BuildFamilyOptions(string[] sides) =>
        sides.Select(side => new FamilyOption(side, FormatFamilySideOptionLabel(side))).ToArray();

    private static string FormatFamilySideOptionLabel(string value) =>
        string.Equals(value, AdvancedFilterCondition.DeviceFamilyAny, StringComparison.Ordinal)
            ? Strings.Filter_Family_Any
            : value;

    private static string NormalizeFamilySide(string? value, string[] allowed)
    {
        var trimmed = value ?? "";
        return allowed.Contains(trimmed, StringComparer.Ordinal) ? trimmed : "";
    }

    // 内部匹配值保持与 AdvancedFilter / LibraryRow 规范键及已保存 JSON 一致；仅本地化展示文本。
    internal static (string Value, string Label)[] GetArchOptions() =>
    [
        ("v6", "v6"),
        ("v7", "v7"),
        ("v7f", "v7f"),
        ("v7s", "v7s"),
        ("arm64", "arm64"),
        ("—", "—"),
    ];

    internal static (string Value, string Label)[] GetOriginOptions() =>
    [
        ("原始 App Store", Strings.Filter_Origin_AppStore),
        ("已重签名", Strings.Filter_Origin_Resigned),
        ("已解密", Strings.Filter_Origin_NoCredential),
    ];

    internal static (string Value, string Label)[] GetCryptStatusOptions() =>
    [
        ("加密", Strings.Main_DeviceApps_Crypt_Encrypted),
        ("仅32位解密", Strings.Main_DeviceApps_Crypt_Decrypted32Only),
        ("仅64位解密", Strings.Main_DeviceApps_Crypt_Decrypted64Only),
        ("部分加密", Strings.Main_DeviceApps_Crypt_PartiallyEncrypted),
        ("已解密", Strings.Filter_Origin_Decrypted),
        ("未加密", Strings.Main_DeviceApps_Crypt_Unencrypted),
    ];

    internal static (string Value, string Label)[] GetStateOptions() =>
    [
        ("正常", Strings.Filter_State_Normal),
        ("文件缺失", Strings.Filter_State_Missing),
        ("解析未完成", Strings.Filter_State_ParseFailed),
        ("未解析", Strings.Filter_State_Pending),
    ];

    internal static (string Value, string Label)[] GetPurchaserAccountStateOptions() =>
    [
        (PurchaserAccountStateCodec.MyAccountKey, Strings.Filter_Purchaser_MyAccount),
        (PurchaserAccountStateCodec.OtherAccountKey, Strings.Filter_Purchaser_OtherAccount),
        (PurchaserAccountStateCodec.NoRecordKey, Strings.Filter_Purchaser_NoRecord),
    ];

    private sealed record FamilyDraftValue(string PhoneSide, string PadSide);

    internal sealed class FamilyEditorControls(ComboBox phone, ComboBox pad, TextBlock preview)
    {
        public ComboBox Phone { get; } = phone;
        public ComboBox Pad { get; } = pad;
        public TextBlock Preview { get; } = preview;
    }

    private static FilterColumnDescriptor[] BuildColumnDescriptors(
        IReadOnlyList<(string Value, string Label)> scanRootOptions) =>
    [
        TextCol(AdvancedFilterColumn.Name, Strings.Main_Column_Name),
        TextCol(AdvancedFilterColumn.BundleId, "BundleId"),
        TextCol(AdvancedFilterColumn.FilePath, Strings.Main_Column_FilePath),
        VersionCol(AdvancedFilterColumn.Version, Strings.Main_Column_Version),
        VersionCol(AdvancedFilterColumn.MinOs, Strings.Main_Column_MinOs),
        SizeCol(AdvancedFilterColumn.AppSizeMb, Strings.Main_Column_AppSize),
        SizeCol(AdvancedFilterColumn.FileSizeMb, Strings.Main_Column_FileSize),
        new()
        {
            Key = nameof(AdvancedFilterColumn.DeviceFamily),
            Label = Strings.Main_Column_DeviceFamily,
            EditorKind = FilterEditorKind.Custom,
            CustomEditorFactory = CreateFamilyEditor,
        },
        CheckCol(AdvancedFilterColumn.ScanRoot, Strings.Filter_Col_ScanRoot, scanRootOptions.ToArray()),
        CheckCol(AdvancedFilterColumn.Origin, Strings.Main_Column_Origin, GetOriginOptions()),
        CheckCol(AdvancedFilterColumn.CryptStatus, Strings.Main_DeviceApps_ColCryptStatus, GetCryptStatusOptions()),
        CheckCol(AdvancedFilterColumn.PurchaserAccountState, Strings.Filter_Col_PurchaserAccountState, GetPurchaserAccountStateOptions()),
        CheckCol(AdvancedFilterColumn.Arch, Strings.Main_Column_Arch, GetArchOptions()),
        CheckCol(
            AdvancedFilterColumn.State,
            Strings.Main_Column_State,
            GetStateOptions(),
            static (a, b) => string.Equals(
                AdvancedFilterState.NormalizeStateKey(a),
                AdvancedFilterState.NormalizeStateKey(b),
                StringComparison.Ordinal)),
        new()
        {
            Key = nameof(AdvancedFilterColumn.Compatibility),
            Label = Strings.Filter_Col_Compatibility,
            EditorKind = FilterEditorKind.Combo,
            ComboWidth = 175,
            Options =
            [
                new(nameof(CompatFilterMode.Off), Strings.Filter_Compat_Off),
                new(nameof(CompatFilterMode.Installable), Strings.Filter_Compat_Installable),
                new(nameof(CompatFilterMode.Adapted), Strings.Filter_Compat_Adapted),
            ],
        },
    ];

    private static FilterColumnDescriptor TextCol(AdvancedFilterColumn col, string label) => new()
    {
        Key = col.ToString(),
        Label = label,
        EditorKind = FilterEditorKind.Text,
        TextWidth = 260,
        TextModeWidth = 90,
    };

    private static FilterColumnDescriptor VersionCol(AdvancedFilterColumn col, string label) => new()
    {
        Key = col.ToString(),
        Label = label,
        EditorKind = FilterEditorKind.VersionOrRange,
        VersionModeWidth = 90,
    };

    private static FilterColumnDescriptor SizeCol(AdvancedFilterColumn col, string label) => new()
    {
        Key = col.ToString(),
        Label = label,
        EditorKind = FilterEditorKind.RangeMb,
        RangeBoxWidth = 90,
    };

    private static readonly Func<string, string, bool> OrdinalEquals =
        static (a, b) => string.Equals(a, b, StringComparison.Ordinal);

    private static FilterColumnDescriptor CheckCol(
        AdvancedFilterColumn col,
        string label,
        (string Value, string Label)[] options,
        Func<string, string, bool>? equals = null) => new()
    {
        Key = col.ToString(),
        Label = label,
        EditorKind = FilterEditorKind.CheckList,
        Options = options.Select(o => new FilterOptionItem(o.Value, o.Label)).ToArray(),
        OptionValueEquals = equals ?? OrdinalEquals,
        CheckBoxMargin = new Thickness(0, 0, 8, 0),
    };

    private static FilterCustomEditorHandle CreateFamilyEditor(FilterConditionDraft draft)
    {
        var initial = draft.CustomData as FamilyDraftValue;
        var phone = new ComboBox
        {
            Width = 120,
            ItemsSource = GetPhoneSideOptions(),
            DisplayMemberPath = nameof(FamilyOption.Label),
            SelectedValuePath = nameof(FamilyOption.Value),
            SelectedValue = NormalizeFamilySide(initial?.PhoneSide, PhoneSides),
        };
        var pad = new ComboBox
        {
            Width = 120,
            ItemsSource = GetPadSideOptions(),
            DisplayMemberPath = nameof(FamilyOption.Label),
            SelectedValuePath = nameof(FamilyOption.Value),
            SelectedValue = NormalizeFamilySide(initial?.PadSide, PadSides),
            Margin = new Thickness(6, 0, 0, 0),
        };
        var preview = new TextBlock { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        preview.SetResourceReference(TextBlock.ForegroundProperty, AppTheme.TextSecondaryBrushKey);

        void UpdatePreview()
        {
            var phoneText = FormatFamilySideOptionLabel(phone.SelectedValue as string ?? "");
            var padText = FormatFamilySideOptionLabel(pad.SelectedValue as string ?? "");
            var text = phoneText.Length > 0 && padText.Length > 0 ? phoneText + " + " + padText
                : phoneText.Length > 0 ? phoneText
                : padText;
            preview.Text = text.Length == 0 ? Strings.Filter_Family_Unselected : "= " + text;
        }

        phone.SelectionChanged += (_, _) => UpdatePreview();
        pad.SelectionChanged += (_, _) => UpdatePreview();
        UpdatePreview();

        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock { Text = Strings.Filter_Family_PhoneSide, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(phone);
        panel.Children.Add(new TextBlock { Text = Strings.Filter_Family_PadSide, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(pad);
        panel.Children.Add(preview);

        return new FilterCustomEditorHandle
        {
            Element = panel,
            Tag = new FamilyEditorControls(phone, pad, preview),
            Collect = () => new FamilyDraftValue(
                phone.SelectedValue as string ?? "",
                pad.SelectedValue as string ?? ""),
        };
    }

    public AdvancedFilterWindow(
        AdvancedFilterState state,
        Action<AdvancedFilterState> onApply,
        Window owner,
        IReadOnlyList<(string Value, string Label)>? scanRootOptions = null)
    {
        AppTheme.EnsureForWindow(this);
        AppTheme.EnsureDeferredThemeMerged(this);
        InitializeComponent();
        Owner = owner;
        _onApply = onApply;
        _working = state.Clone();

        var resolvedRootOptions = scanRootOptions ?? BuildFallbackScanRootOptions(_working);
        _host = new AdvancedFilterEditorHost(
            GroupsPanel,
            BuildColumnDescriptors(resolvedRootOptions),
            new AdvancedFilterDialogStrings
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
            AppTheme.SurfaceSubtleBrushKey,
            columnComboWidth: 150,
            rowRoundedCorners: true);

        _host.Load(_working.Groups.Select(ToDraft).ToList());
    }

    private static (string Value, string Label)[] BuildFallbackScanRootOptions(AdvancedFilterState state)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<(string Value, string Label)>();
        foreach (var value in state.Groups
            .SelectMany(g => g.Conditions)
            .Where(c => c.Column == AdvancedFilterColumn.ScanRoot)
            .SelectMany(c => c.Selected))
        {
            if (seen.Add(value))
                list.Add((value, $"#{value}"));
        }
        return [.. list];
    }

    private static FilterGroupDraft ToDraft(AdvancedFilterGroup group) => new()
    {
        JoinIsOr = group.Join == FilterJoin.Or,
        Conditions = group.Conditions.Select(c => new FilterConditionDraft
        {
            ColumnKey = c.Column.ToString(),
            Enabled = c.Enabled,
            TextIsExact = c.TextMode != TextFilterMode.Contains,
            Text = c.Text,
            Min = c.Min,
            Max = c.Max,
            SelectedValues = [.. c.Selected],
            ComboValue = c.Compatibility.ToString(),
            CustomData = new FamilyDraftValue(c.PhoneSide, c.PadSide),
            OriginalSource = c,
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
                Strings.Filter_Title,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        foreach (var cond in state.Groups.SelectMany(g => g.Conditions))
        {
            if (cond.Column is not (AdvancedFilterColumn.AppSizeMb or AdvancedFilterColumn.FileSizeMb))
                continue;

            var hasMin = !string.IsNullOrWhiteSpace(cond.Min);
            var hasMax = !string.IsNullOrWhiteSpace(cond.Max);
            double minVal = 0, maxVal = 0;
            if ((hasMin && !AdvancedFilterCondition.TryParseNonNegativeFiniteMb(cond.Min, out minVal)) ||
                (hasMax && !AdvancedFilterCondition.TryParseNonNegativeFiniteMb(cond.Max, out maxVal)))
            {
                AppDialog.Show(this,
                    Strings.Filter_Quick_InvalidSizeRange,
                    Strings.Filter_Title,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (hasMin && hasMax)
                NormalizeSizeRangeSwap(cond, minVal, maxVal);
        }

        _onApply(state);
        Close();
    }

    internal static void NormalizeSizeRangeSwap(AdvancedFilterCondition condition, double minVal, double maxVal)
    {
        if (minVal > maxVal)
        {
            (condition.Min, condition.Max) = (condition.Max, condition.Min);
            condition.MaxExclusive = false;
        }
    }

    internal AdvancedFilterState CollectState()
    {
        var state = new AdvancedFilterState { Enabled = _working.Enabled, Version = _working.Version };
        foreach (var groupDraft in _host.CollectGroups())
        {
            var filterGroup = new AdvancedFilterGroup
            {
                Join = groupDraft.JoinIsOr ? FilterJoin.Or : FilterJoin.And,
            };
            foreach (var cd in groupDraft.Conditions)
            {
                var col = Enum.Parse<AdvancedFilterColumn>(cd.ColumnKey);
                var family = cd.CustomData as FamilyDraftValue;
                var compat = Enum.TryParse<CompatFilterMode>(cd.ComboValue, out var parsedCompat)
                    ? parsedCompat
                    : CompatFilterMode.Off;
                var condition = new AdvancedFilterCondition
                {
                    Column = col,
                    Enabled = cd.Enabled,
                    TextMode = cd.TextIsExact ? TextFilterMode.Exact : TextFilterMode.Contains,
                    Text = cd.Text,
                    Min = cd.Min,
                    Max = cd.Max,
                    PhoneSide = family?.PhoneSide ?? "",
                    PadSide = family?.PadSide ?? "",
                    Compatibility = compat,
                    Selected = [.. cd.SelectedValues],
                };
                if (cd.OriginalSource is AdvancedFilterCondition original)
                    PreserveHiddenSemantics(condition, original);
                if (!condition.IsBlank) filterGroup.Conditions.Add(condition);
            }
            if (filterGroup.Conditions.Count > 0) state.Groups.Add(filterGroup);
        }

        return state;
    }

    internal IReadOnlyList<GroupUiAdapter> GroupsForTest =>
        _host.Groups.Select(g => new GroupUiAdapter(g)).ToList();

    internal sealed class GroupUiAdapter(AdvancedFilterEditorHost.GroupUi inner)
    {
        public List<ConditionUiAdapter> Rows { get; } = inner.Rows.Select(r => new ConditionUiAdapter(r)).ToList();
    }

    internal sealed class ConditionUiAdapter(AdvancedFilterEditorHost.ConditionUi inner)
    {
        public ComboBox ColumnBoxForTest => inner.ColumnBox;
        public TextBox? MaxBoxForTest => inner.MaxBox;
        public ComboBox? PhoneBoxForTest => (inner.CustomEditorTag as FamilyEditorControls)?.Phone;
        public ComboBox? PadBoxForTest => (inner.CustomEditorTag as FamilyEditorControls)?.Pad;
        public TextBlock? FamilyPreviewForTest => (inner.CustomEditorTag as FamilyEditorControls)?.Preview;
    }

    /// <summary>
    /// 高级筛选窗口不展示 <see cref="AdvancedFilterCondition.MaxExclusive"/> 与
    /// <see cref="AdvancedFilterCondition.FamilyMatchMode"/>：应用时在列未变的情况下保留快捷筛选语义，
    /// 避免窗口往返后半开区间退回闭区间、设备族 Contains 退回 Exact。
    /// </summary>
    internal static void PreserveHiddenSemantics(AdvancedFilterCondition target, AdvancedFilterCondition source)
    {
        if (target.Column != source.Column)
            return;

        if (target.Column is AdvancedFilterColumn.AppSizeMb or AdvancedFilterColumn.FileSizeMb)
        {
            var targetMax = (target.Max ?? "").Trim();
            var sourceMax = (source.Max ?? "").Trim();
            target.MaxExclusive = source.MaxExclusive
                && targetMax.Length > 0
                && string.Equals(targetMax, sourceMax, StringComparison.Ordinal);
        }
        else if (target.Column == AdvancedFilterColumn.DeviceFamily)
        {
            target.FamilyMatchMode = source.FamilyMatchMode;
        }
    }
}

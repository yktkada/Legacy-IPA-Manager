using System.Windows;
using System.Windows.Controls;

namespace IdeviceShared;

public enum FilterEditorKind
{
    Text,
    VersionOrRange,
    RangeMb,
    CheckList,
    Combo,
    Custom,
}

public sealed record FilterOptionItem(string Value, string Label);

public sealed class FilterCustomEditorHandle
{
    public required FrameworkElement Element { get; init; }
    public required Func<object?> Collect { get; init; }
    public object? Tag { get; init; }
}

public sealed class FilterColumnDescriptor
{
    public required string Key { get; init; }
    public required string Label { get; init; }
    public required FilterEditorKind EditorKind { get; init; }
    public IReadOnlyList<FilterOptionItem> Options { get; init; } = [];
    public string? VersionExactLabel { get; init; }
    public Func<string, string, bool>? OptionValueEquals { get; init; }
    public Func<FilterConditionDraft, FilterCustomEditorHandle>? CustomEditorFactory { get; init; }
    public double TextWidth { get; init; } = 240;
    public double TextModeWidth { get; init; } = 90;
    public double VersionModeWidth { get; init; } = 96;
    public double ComboWidth { get; init; } = 175;
    public double RangeBoxWidth { get; init; } = 86;
    public string RangeUnitPrefix { get; init; } = "MB ";
    public string RangeUnitSuffix { get; init; } = " MB";
    public VerticalAlignment CheckBoxVerticalAlignment { get; init; } = VerticalAlignment.Center;
    public Thickness CheckBoxMargin { get; init; } = new(0, 0, 10, 0);
}

public sealed class FilterConditionDraft
{
    public string ColumnKey { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool TextIsExact { get; set; }
    public string Text { get; set; } = "";
    public string Min { get; set; } = "";
    public string Max { get; set; } = "";
    public List<string> SelectedValues { get; set; } = [];
    public string ComboValue { get; set; } = "";
    public object? CustomData { get; set; }
    public object? OriginalSource { get; set; }
}

public sealed class FilterGroupDraft
{
    public bool JoinIsOr { get; set; }
    public List<FilterConditionDraft> Conditions { get; set; } = [];
}

public sealed class AdvancedFilterDialogStrings
{
    public required string GroupHeaderFormat { get; init; }
    public required string GroupJoinLabel { get; init; }
    public required string JoinAnd { get; init; }
    public required string JoinOr { get; init; }
    public required string AddCondition { get; init; }
    public required string RemoveGroup { get; init; }
    public required string TextModeExact { get; init; }
    public required string TextModeContains { get; init; }
    public required string ModeRange { get; init; }
}

/// <summary>
/// 全仓三端（主程序 / IdeviceIndex / CyDownloadRefresh）共享的声明式高级筛选编辑器宿主。
/// 统一分组卡片、AND/OR 连接下拉（<see cref="FilterUiFactory"/>）、启用/禁用态、动态列编辑器、
/// 增删组重编号与重复列校验，各端仅通过 <see cref="FilterColumnDescriptor"/> 注入业务列与回调。
/// </summary>
public sealed class AdvancedFilterEditorHost
{
    private readonly Panel _groupsPanel;
    private readonly IReadOnlyList<FilterColumnDescriptor> _columns;
    private readonly AdvancedFilterDialogStrings _strings;
    private readonly object _subtleSurfaceBrushKey;
    private readonly double _columnComboWidth;
    private readonly bool _rowRoundedCorners;
    private readonly List<GroupUi> _groups = [];

    public AdvancedFilterEditorHost(
        Panel groupsPanel,
        IReadOnlyList<FilterColumnDescriptor> columns,
        AdvancedFilterDialogStrings strings,
        object subtleSurfaceBrushKey,
        double columnComboWidth = 148,
        bool rowRoundedCorners = true)
    {
        ArgumentNullException.ThrowIfNull(groupsPanel);
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(strings);
        ArgumentNullException.ThrowIfNull(subtleSurfaceBrushKey);
        if (columns.Count == 0)
            throw new ArgumentException("At least one column descriptor is required.", nameof(columns));

        _groupsPanel = groupsPanel;
        _columns = columns;
        _strings = strings;
        _subtleSurfaceBrushKey = subtleSurfaceBrushKey;
        _columnComboWidth = columnComboWidth;
        _rowRoundedCorners = rowRoundedCorners;
    }

    public IReadOnlyList<GroupUi> Groups => _groups;

    public void Load(IReadOnlyList<FilterGroupDraft> groups)
    {
        _groups.Clear();
        _groupsPanel.Children.Clear();

        if (groups.Count == 0)
        {
            AddGroup(new FilterGroupDraft());
            return;
        }

        foreach (var group in groups)
            AddGroup(group);
    }

    public void AddGroup(FilterGroupDraft? group = null)
    {
        group ??= new FilterGroupDraft();
        var box = new GroupBox { Margin = new Thickness(0, 0, 0, 10) };
        box.SetResourceReference(FrameworkElement.StyleProperty, "Theme_DialogCardStyle");

        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new TextBlock
        {
            Text = string.Format(_strings.GroupHeaderFormat, _groups.Count + 1),
            VerticalAlignment = VerticalAlignment.Center,
        });
        header.Children.Add(new TextBlock
        {
            Text = _strings.GroupJoinLabel,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 4, 0),
        });

        var join = FilterUiFactory.CreateJoinComboBox(_strings.JoinAnd, _strings.JoinOr, group.JoinIsOr);
        header.Children.Add(join);

        var add = new Button
        {
            Content = _strings.AddCondition,
            Padding = new Thickness(8, 1, 8, 1),
            Margin = new Thickness(12, 0, 0, 0),
        };
        header.Children.Add(add);

        if (_groups.Count > 0)
        {
            var remove = new Button
            {
                Content = _strings.RemoveGroup,
                Padding = new Thickness(8, 1, 8, 1),
                Margin = new Thickness(8, 0, 0, 0),
            };
            header.Children.Add(remove);
            remove.Click += (_, _) => RemoveGroup(box);
        }

        box.Header = header;
        var rows = new StackPanel();
        box.Content = rows;
        _groupsPanel.Children.Add(box);

        var ui = new GroupUi(box, join, rows);
        _groups.Add(ui);
        add.Click += (_, _) => AddCondition(ui, CreateDefaultDraft());

        var initialConditions = group.Conditions.Count > 0
            ? group.Conditions
            : [CreateDefaultDraft()];
        foreach (var condition in initialConditions)
            AddCondition(ui, condition);
    }

    public void ClearAll()
    {
        _groups.Clear();
        _groupsPanel.Children.Clear();
        AddGroup(new FilterGroupDraft());
    }

    public List<FilterGroupDraft> CollectGroups()
    {
        var result = new List<FilterGroupDraft>(_groups.Count);
        foreach (var group in _groups)
        {
            var conditions = new List<FilterConditionDraft>(group.Rows.Count);
            foreach (var row in group.Rows)
                conditions.Add(row.Collect());
            result.Add(new FilterGroupDraft
            {
                JoinIsOr = group.Join.SelectedIndex == 1,
                Conditions = conditions,
            });
        }

        return result;
    }

    public FilterColumnDescriptor? FindDuplicateColumn(IEnumerable<FilterConditionDraft> conditions)
    {
        var dupKey = conditions
            .GroupBy(c => c.ColumnKey, StringComparer.Ordinal)
            .FirstOrDefault(g => g.Count() > 1)
            ?.Key;
        return dupKey is null
            ? null
            : _columns.FirstOrDefault(c => string.Equals(c.Key, dupKey, StringComparison.Ordinal));
    }

    public string GetColumnLabel(string columnKey)
        => _columns.FirstOrDefault(c => string.Equals(c.Key, columnKey, StringComparison.Ordinal))?.Label ?? columnKey;

    private FilterConditionDraft CreateDefaultDraft() => new() { ColumnKey = _columns[0].Key };

    private void AddCondition(GroupUi group, FilterConditionDraft condition)
    {
        var row = new ConditionUi(group, condition, _columns, _strings, _subtleSurfaceBrushKey, _columnComboWidth, _rowRoundedCorners);
        group.Rows.Add(row);
        group.RowsPanel.Children.Add(row.Root);
    }

    private void RemoveGroup(GroupBox box)
    {
        var index = _groups.FindIndex(g => ReferenceEquals(g.Box, box));
        if (index < 0) return;

        _groups.RemoveAt(index);
        _groupsPanel.Children.Remove(box);
        for (var i = 0; i < _groups.Count; i++)
        {
            if (_groups[i].Box.Header is StackPanel header && header.Children[0] is TextBlock label)
                label.Text = string.Format(_strings.GroupHeaderFormat, i + 1);
        }
    }

    public sealed class GroupUi(GroupBox box, ComboBox join, StackPanel rowsPanel)
    {
        public GroupBox Box { get; } = box;
        public ComboBox Join { get; } = join;
        public StackPanel RowsPanel { get; } = rowsPanel;
        public List<ConditionUi> Rows { get; } = [];
    }

    public sealed class ConditionUi
    {
        private static void ApplyRowControlMetrics(FrameworkElement control)
        {
            control.VerticalAlignment = VerticalAlignment.Center;
            control.SetResourceReference(FrameworkElement.MinHeightProperty, "Theme_ToolbarControlHeight");
        }

        private readonly FilterConditionDraft _source;
        private readonly IReadOnlyList<FilterColumnDescriptor> _columns;
        private readonly AdvancedFilterDialogStrings _strings;
        private readonly ComboBox _column;
        private readonly Button _removeButton;
        private readonly Border _editorHost;
        private readonly CheckBox _enabled;
        private readonly GroupUi _group;

        private ComboBox? _textMode;
        private TextBox? _text;
        private ComboBox? _versionMode;
        private TextBox? _versionExact;
        private StackPanel? _rangePanel;
        private TextBox? _min;
        private TextBox? _max;
        private readonly List<CheckBox> _multi = [];
        private ComboBox? _combo;
        private FilterCustomEditorHandle? _custom;

        internal ConditionUi(
            GroupUi group,
            FilterConditionDraft condition,
            IReadOnlyList<FilterColumnDescriptor> columns,
            AdvancedFilterDialogStrings strings,
            object subtleSurfaceBrushKey,
            double columnComboWidth,
            bool rowRoundedCorners)
        {
            _group = group;
            _source = condition;
            _columns = columns;
            _strings = strings;

            _enabled = new CheckBox
            {
                IsChecked = condition.Enabled,
                VerticalAlignment = VerticalAlignment.Center,
            };
            _enabled.Checked += (_, _) => ApplyEnabled();
            _enabled.Unchecked += (_, _) => ApplyEnabled();

            var selectedIndex = -1;
            for (var i = 0; i < _columns.Count; i++)
            {
                if (string.Equals(_columns[i].Key, condition.ColumnKey, StringComparison.Ordinal))
                {
                    selectedIndex = i;
                    break;
                }
            }

            _column = new ComboBox
            {
                Width = columnComboWidth,
                ItemsSource = _columns.Select(o => o.Label).ToArray(),
                SelectedIndex = Math.Max(0, selectedIndex),
                Margin = new Thickness(6, 0, 6, 0),
            };
            ApplyRowControlMetrics(_column);
            _column.SelectionChanged += (_, _) => BuildEditor();

            _removeButton = new Button
            {
                Content = "×",
                Width = 24,
                Padding = new Thickness(0),
                Margin = new Thickness(6, 0, 0, 0),
            };
            ApplyRowControlMetrics(_removeButton);
            _removeButton.Click += (_, _) => Remove();

            _editorHost = new Border { Padding = new Thickness(2), VerticalAlignment = VerticalAlignment.Center };
            var root = new StackPanel { Orientation = Orientation.Horizontal };
            root.Children.Add(_enabled);
            root.Children.Add(_column);
            root.Children.Add(_editorHost);
            root.Children.Add(_removeButton);

            Root = new Border
            {
                Child = root,
                Margin = new Thickness(0, 2, 0, 2),
                Padding = new Thickness(4),
                CornerRadius = rowRoundedCorners ? new CornerRadius(4) : new CornerRadius(0),
            };
            Root.SetResourceReference(Border.BackgroundProperty, subtleSurfaceBrushKey);
            BuildEditor();
            ApplyEnabled();
        }

        public Border Root { get; }
        public ComboBox ColumnBox => _column;
        public Button RemoveButton => _removeButton;
        public TextBox? MaxBox => _max;
        public object? CustomEditorTag => _custom?.Tag;

        private FilterColumnDescriptor CurrentColumn => _columns[Math.Max(0, _column.SelectedIndex)];

        private void ApplyEnabled()
        {
            var isOn = _enabled.IsChecked == true;
            Root.Opacity = isOn ? 1.0 : 0.45;
            _column.IsEnabled = isOn;
            _editorHost.IsEnabled = isOn;
        }

        private void Remove()
        {
            _group.Rows.Remove(this);
            _group.RowsPanel.Children.Remove(Root);
        }

        private void BuildEditor()
        {
            _editorHost.Child = null;
            _textMode = null;
            _text = null;
            _versionMode = null;
            _versionExact = null;
            _rangePanel = null;
            _min = null;
            _max = null;
            _multi.Clear();
            _combo = null;
            _custom = null;

            var panel = new StackPanel { Orientation = Orientation.Horizontal };
            var col = CurrentColumn;
            switch (col.EditorKind)
            {
                case FilterEditorKind.Text:
                {
                    _textMode = new ComboBox
                    {
                        MinWidth = col.TextModeWidth,
                        ItemsSource = new[] { _strings.TextModeExact, _strings.TextModeContains },
                        SelectedIndex = _source.TextIsExact ? 0 : 1,
                    };
                    ApplyRowControlMetrics(_textMode);
                    _text = new TextBox
                    {
                        Width = col.TextWidth,
                        Text = _source.Text,
                        Margin = new Thickness(6, 0, 0, 0),
                        VerticalContentAlignment = VerticalAlignment.Center,
                    };
                    ApplyRowControlMetrics(_text);
                    panel.Children.Add(_textMode);
                    panel.Children.Add(_text);
                    break;
                }
                case FilterEditorKind.VersionOrRange:
                {
                    var exactLabel = string.IsNullOrEmpty(col.VersionExactLabel)
                        ? _strings.TextModeExact
                        : col.VersionExactLabel;
                    _versionMode = new ComboBox
                    {
                        MinWidth = col.VersionModeWidth,
                        ItemsSource = new[] { exactLabel, _strings.ModeRange },
                        SelectedIndex = string.IsNullOrWhiteSpace(_source.Min) && string.IsNullOrWhiteSpace(_source.Max) ? 0 : 1,
                    };
                    ApplyRowControlMetrics(_versionMode);
                    _versionExact = new TextBox
                    {
                        Width = 120,
                        Text = _source.Text,
                        Margin = new Thickness(6, 0, 0, 0),
                        VerticalContentAlignment = VerticalAlignment.Center,
                    };
                    ApplyRowControlMetrics(_versionExact);
                    _rangePanel = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Margin = new Thickness(6, 0, 0, 0),
                    };
                    _min = new TextBox { Width = 80, Text = _source.Min, VerticalContentAlignment = VerticalAlignment.Center };
                    _max = new TextBox { Width = 80, Text = _source.Max, Margin = new Thickness(6, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
                    ApplyRowControlMetrics(_min);
                    ApplyRowControlMetrics(_max);
                    _rangePanel.Children.Add(_min);
                    _rangePanel.Children.Add(new TextBlock { Text = " – ", VerticalAlignment = VerticalAlignment.Center });
                    _rangePanel.Children.Add(_max);
                    _versionMode.SelectionChanged += (_, _) => ToggleVersionMode();
                    panel.Children.Add(_versionMode);
                    panel.Children.Add(_versionExact);
                    panel.Children.Add(_rangePanel);
                    ToggleVersionMode();
                    break;
                }
                case FilterEditorKind.RangeMb:
                {
                    _min = new TextBox { Width = col.RangeBoxWidth, Text = _source.Min, VerticalContentAlignment = VerticalAlignment.Center };
                    _max = new TextBox { Width = col.RangeBoxWidth, Text = _source.Max, Margin = new Thickness(6, 0, 0, 0), VerticalContentAlignment = VerticalAlignment.Center };
                    ApplyRowControlMetrics(_min);
                    ApplyRowControlMetrics(_max);
                    panel.Children.Add(new TextBlock { Text = col.RangeUnitPrefix, VerticalAlignment = VerticalAlignment.Center });
                    panel.Children.Add(_min);
                    panel.Children.Add(new TextBlock { Text = " – ", VerticalAlignment = VerticalAlignment.Center });
                    panel.Children.Add(_max);
                    panel.Children.Add(new TextBlock { Text = col.RangeUnitSuffix, VerticalAlignment = VerticalAlignment.Center });
                    break;
                }
                case FilterEditorKind.CheckList:
                {
                    var wrap = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
                    var eq = col.OptionValueEquals ?? ((a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase));
                    foreach (var opt in col.Options)
                    {
                        var isChecked = _source.SelectedValues.Any(s => eq(s, opt.Value));
                        var check = new CheckBox
                        {
                            Content = opt.Label,
                            Tag = opt.Value,
                            Margin = col.CheckBoxMargin,
                            VerticalAlignment = col.CheckBoxVerticalAlignment,
                            IsChecked = isChecked,
                        };
                        _multi.Add(check);
                        wrap.Children.Add(check);
                    }
                    panel.Children.Add(wrap);
                    break;
                }
                case FilterEditorKind.Combo:
                {
                    var idx = 0;
                    for (var i = 0; i < col.Options.Count; i++)
                    {
                        if (string.Equals(col.Options[i].Value, _source.ComboValue, StringComparison.Ordinal))
                        {
                            idx = i;
                            break;
                        }
                    }

                    _combo = new ComboBox
                    {
                        Width = col.ComboWidth,
                        ItemsSource = col.Options,
                        DisplayMemberPath = nameof(FilterOptionItem.Label),
                        SelectedValuePath = nameof(FilterOptionItem.Value),
                        SelectedIndex = col.Options.Count > 0 ? idx : -1,
                    };
                    ApplyRowControlMetrics(_combo);
                    panel.Children.Add(_combo);
                    break;
                }
                case FilterEditorKind.Custom:
                {
                    if (col.CustomEditorFactory is not null)
                    {
                        _custom = col.CustomEditorFactory(_source);
                        panel.Children.Add(_custom.Element);
                    }
                    break;
                }
            }

            _editorHost.Child = panel;
        }

        private void ToggleVersionMode()
        {
            if (_versionMode is null || _versionExact is null || _rangePanel is null) return;
            var isRange = _versionMode.SelectedIndex == 1;
            _versionExact.Visibility = isRange ? Visibility.Collapsed : Visibility.Visible;
            _rangePanel.Visibility = isRange ? Visibility.Visible : Visibility.Collapsed;
        }

        public FilterConditionDraft Collect()
        {
            var col = CurrentColumn;
            var draft = new FilterConditionDraft
            {
                ColumnKey = col.Key,
                Enabled = _enabled.IsChecked == true,
                OriginalSource = _source.OriginalSource,
            };

            switch (col.EditorKind)
            {
                case FilterEditorKind.Text:
                    draft.TextIsExact = _textMode?.SelectedIndex == 0;
                    draft.Text = _text?.Text?.Trim() ?? "";
                    break;
                case FilterEditorKind.VersionOrRange:
                    if (_versionMode?.SelectedIndex == 1)
                    {
                        draft.Min = _min?.Text?.Trim() ?? "";
                        draft.Max = _max?.Text?.Trim() ?? "";
                    }
                    else
                    {
                        draft.Text = _versionExact?.Text?.Trim() ?? "";
                    }
                    break;
                case FilterEditorKind.RangeMb:
                    draft.Min = _min?.Text?.Trim() ?? "";
                    draft.Max = _max?.Text?.Trim() ?? "";
                    break;
                case FilterEditorKind.CheckList:
                    draft.SelectedValues = _multi
                        .Where(c => c.IsChecked == true)
                        .Select(c => c.Tag as string ?? "")
                        .Where(s => s.Length > 0)
                        .ToList();
                    break;
                case FilterEditorKind.Combo:
                    draft.ComboValue = _combo?.SelectedValue as string ?? "";
                    break;
                case FilterEditorKind.Custom:
                    draft.CustomData = _custom?.Collect();
                    break;
            }

            return draft;
        }
    }
}

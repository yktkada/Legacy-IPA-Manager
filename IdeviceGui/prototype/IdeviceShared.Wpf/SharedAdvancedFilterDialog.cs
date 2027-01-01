using System.Windows;
using System.Windows.Controls;

namespace IdeviceShared;

public sealed class SharedAdvancedFilterDialogOptions
{
    public required string Title { get; init; }
    public required string Hint { get; init; }
    public required string ClearAllText { get; init; }
    public required string AddGroupText { get; init; }
    public required string ApplyText { get; init; }
    public required string CancelText { get; init; }
    public required string DuplicateColumnFormat { get; init; }
    public required AdvancedFilterDialogStrings Strings { get; init; }
    public required IReadOnlyList<FilterColumnDescriptor> Columns { get; init; }
    public required object SubtleSurfaceBrushKey { get; init; }
    public double Width { get; init; } = 740;
    public double Height { get; init; } = 560;
    public double MinWidth { get; init; } = 580;
    public double MinHeight { get; init; } = 420;
    public double ColumnComboWidth { get; init; } = 148;
    public Action<Window>? PrepareTheme { get; init; }
    public Action<Window, string, string>? ShowWarning { get; init; }
    /// <summary>可选：判断草稿条件是否为空；空条件不参与重复列校验并从应用集合剔除。</summary>
    public Func<FilterConditionDraft, bool>? IsBlankCondition { get; init; }
    /// <summary>可选：重复列校验后的业务校验/规范化回调；返回非 null 消息则警告并中止应用（可原地规范化草稿）。</summary>
    public Func<IReadOnlyList<FilterGroupDraft>, string?>? ValidateDrafts { get; init; }
}

/// <summary>
/// 全仓共享的声明式高级筛选对话框外壳（内置延迟主题合并、边距资源、清/增/应用/取消按钮栏与重复列校验）。
/// </summary>
public static class SharedAdvancedFilterDialog
{
    public static bool Show(
        Window? owner,
        SharedAdvancedFilterDialogOptions options,
        IReadOnlyList<FilterGroupDraft> initialGroups,
        Action<IReadOnlyList<FilterGroupDraft>> onApply)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(onApply);

        var dialog = new Window
        {
            Owner = owner,
            Title = options.Title,
            Width = options.Width,
            Height = options.Height,
            MinWidth = options.MinWidth,
            MinHeight = options.MinHeight,
            WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
        };
        options.PrepareTheme?.Invoke(dialog);

        var root = new DockPanel();
        root.SetResourceReference(FrameworkElement.MarginProperty, "Theme_DialogMargin");

        var hintBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 0, 10),
        };
        var hintText = new TextBlock
        {
            Text = options.Hint,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 18,
        };
        hintText.SetResourceReference(TextBlock.ForegroundProperty, "Theme_TextSecondaryBrush");
        hintBar.Children.Add(hintText);
        DockPanel.SetDock(hintBar, Dock.Top);
        root.Children.Add(hintBar);

        var buttonBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttonBar.SetResourceReference(FrameworkElement.MarginProperty, "Theme_DialogButtonBarMargin");

        var clearBtn = new Button { Content = options.ClearAllText, Padding = new Thickness(12, 0, 12, 0) };
        var addGroupBtn = new Button { Content = options.AddGroupText, Padding = new Thickness(12, 0, 12, 0), Margin = new Thickness(8, 0, 0, 0) };
        var applyBtn = new Button { Content = options.ApplyText, Width = 78, Margin = new Thickness(16, 0, 0, 0), IsDefault = true };
        applyBtn.SetResourceReference(FrameworkElement.StyleProperty, "Theme_AccentButtonStyle");
        var cancelBtn = new Button { Content = options.CancelText, Width = 78, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };

        buttonBar.Children.Add(clearBtn);
        buttonBar.Children.Add(addGroupBtn);
        buttonBar.Children.Add(applyBtn);
        buttonBar.Children.Add(cancelBtn);
        DockPanel.SetDock(buttonBar, Dock.Bottom);
        root.Children.Add(buttonBar);

        var groupsPanel = new StackPanel();
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = groupsPanel,
        };
        root.Children.Add(scroll);
        dialog.Content = root;

        var host = new AdvancedFilterEditorHost(
            groupsPanel,
            options.Columns,
            options.Strings,
            options.SubtleSurfaceBrushKey,
            columnComboWidth: options.ColumnComboWidth,
            rowRoundedCorners: true);
        host.Load(initialGroups);

        void Warn(string message)
        {
            if (options.ShowWarning is not null)
                options.ShowWarning(dialog, message, options.Title);
            else
                MessageBox.Show(dialog, message, options.Title, MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        var applied = false;
        clearBtn.Click += (_, _) => host.ClearAll();
        addGroupBtn.Click += (_, _) => host.AddGroup();
        cancelBtn.Click += (_, _) => dialog.Close();
        applyBtn.Click += (_, _) =>
        {
            var collected = host.CollectGroups();
            if (options.IsBlankCondition is { } isBlank)
            {
                foreach (var group in collected)
                    group.Conditions.RemoveAll(c => isBlank(c));
            }

            var dup = collected
                .SelectMany(g => g.Conditions)
                .GroupBy(c => c.ColumnKey, StringComparer.Ordinal)
                .FirstOrDefault(g => g.Count() > 1);
            if (dup is not null)
            {
                Warn(string.Format(options.DuplicateColumnFormat, host.GetColumnLabel(dup.Key)));
                return;
            }

            var validationMessage = options.ValidateDrafts?.Invoke(collected);
            if (!string.IsNullOrEmpty(validationMessage))
            {
                Warn(validationMessage);
                return;
            }

            applied = true;
            onApply(collected);
            dialog.Close();
        };

        dialog.ShowDialog();
        return applied;
    }
}

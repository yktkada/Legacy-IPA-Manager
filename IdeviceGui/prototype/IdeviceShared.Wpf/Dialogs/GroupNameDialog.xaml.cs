using System.Windows;
using System.Windows.Controls;

namespace IdeviceShared;

/// <summary>通用分组名称输入弹窗配置（无硬编码本地化文案）。</summary>
public sealed record GroupNameDialogOptions(
    string Title,
    string PromptLabel,
    string OkText,
    string CancelText,
    string InitialName = "",
    Func<string, string?>? Validate = null,
    Action<Window>? PrepareTheme = null,
    Action<Window, string>? ShowValidationWarning = null);

/// <summary>
/// 共享分组名称输入弹窗（主程序与 CyDownloadRefresh 共用）。
/// 传入 <see cref="GroupNameDialogOptions.ShowValidationWarning"/> 时用弹窗提示校验失败，否则在输入框下方显示红字。
/// </summary>
public class GroupNameDialog : Window
{
    private readonly GroupNameDialogOptions _options;
    private readonly TextBlock PromptText;
    private readonly TextBox NameBox;
    private readonly TextBlock ErrorText;
    private readonly Button OkButton;
    private readonly Button CancelButton;

    public GroupNameDialog(GroupNameDialogOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        options.PrepareTheme?.Invoke(this);

        // 纯 C# 构建控件树：避免跨程序集子类继承自带 BAML 的 Window 触发 WPF LoadComponent 归属异常
        Width = 360;
        Height = 186;
        MinWidth = 320;
        MinHeight = 168;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;

        var scope = new NameScope();
        NameScope.SetNameScope(this, scope);

        var grid = new Grid { UseLayoutRounding = true };
        grid.SetResourceReference(FrameworkElement.MarginProperty, "Theme_DialogMargin");
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        PromptText = new TextBlock();
        scope.RegisterName(nameof(PromptText), PromptText);
        grid.Children.Add(PromptText);

        NameBox = new TextBox { Margin = new Thickness(0, 6, 0, 0) };
        Grid.SetRow(NameBox, 1);
        scope.RegisterName(nameof(NameBox), NameBox);
        grid.Children.Add(NameBox);

        ErrorText = new TextBlock
        {
            FontSize = 11,
            Margin = new Thickness(0, 4, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed,
        };
        ErrorText.SetResourceReference(TextBlock.ForegroundProperty, "Theme_ErrorTextBrush");
        Grid.SetRow(ErrorText, 2);
        scope.RegisterName(nameof(ErrorText), ErrorText);
        grid.Children.Add(ErrorText);

        var buttonBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttonBar.SetResourceReference(FrameworkElement.MarginProperty, "Theme_DialogButtonBarMargin");
        Grid.SetRow(buttonBar, 4);

        OkButton = new Button { Width = 80, IsDefault = true };
        OkButton.SetResourceReference(FrameworkElement.StyleProperty, "Theme_AccentButtonStyle");
        OkButton.Click += OnOkClick;
        scope.RegisterName(nameof(OkButton), OkButton);

        CancelButton = new Button { Width = 80, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        CancelButton.Click += OnCancelClick;
        scope.RegisterName(nameof(CancelButton), CancelButton);

        buttonBar.Children.Add(OkButton);
        buttonBar.Children.Add(CancelButton);
        grid.Children.Add(buttonBar);

        Content = grid;

        Title = options.Title;
        PromptText.Text = options.PromptLabel;
        OkButton.Content = options.OkText;
        CancelButton.Content = options.CancelText;
        NameBox.Text = options.InitialName ?? string.Empty;
        NameBox.TextChanged += (_, _) =>
        {
            if (ErrorText.Visibility == Visibility.Visible)
                ErrorText.Visibility = Visibility.Collapsed;
        };

        Loaded += (_, _) =>
        {
            NameBox.Focus();
            NameBox.SelectAll();
        };
    }

    public string GroupName { get; private set; } = string.Empty;

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        var error = _options.Validate is not null
            ? _options.Validate(name)
            : (string.IsNullOrWhiteSpace(name) ? _options.PromptLabel : null);
        if (error is not null)
        {
            if (_options.ShowValidationWarning is not null)
            {
                _options.ShowValidationWarning(this, error);
            }
            else
            {
                ErrorText.Text = error;
                ErrorText.Visibility = Visibility.Visible;
            }
            NameBox.Focus();
            NameBox.SelectAll();
            return;
        }

        ErrorText.Visibility = Visibility.Collapsed;
        GroupName = name;
        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => DialogResult = false;
}

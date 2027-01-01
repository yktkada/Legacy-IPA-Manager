using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace IdeviceShared;

/// <summary>精简分组管理窗口操作契约（仅分组 CRUD + 可选整组动作插槽，不含成员编辑框）。</summary>
public interface IGroupManagerController
{
    IReadOnlyList<string> GetGroupNames();
    string? CreateGroup(string name);
    string? RenameGroup(string oldName, string newName);
    string? DeleteGroup(string name);
}

/// <summary>精简分组管理窗口配置与本地化文案。</summary>
public sealed record GroupManagerDialogOptions(
    string Title,
    string CreateText,
    string RenameText,
    string DeleteText,
    string CloseText,
    string CreateTitle,
    string RenameTitle,
    string NamePromptLabel,
    string NameEmptyWarning,
    string OkText,
    string CancelText,
    Func<string, string> FormatDeleteConfirm,
    string SelectFirstMessage,
    string? PrimaryActionText = null,
    Action<Window, string>? OnPrimaryAction = null,
    string? SecondaryActionText = null,
    Action<Window, string>? OnSecondaryAction = null,
    Action<Window>? PrepareTheme = null,
    Action<Window, string, MessageBoxImage>? ShowMessage = null,
    Func<Window, string, bool>? ConfirmDelete = null,
    Func<string, string>? FormatDisplayName = null,
    Func<string, string?>? ValidateName = null);

/// <summary>
/// 共享精简分组管理弹窗（主程序与 CyDownloadRefresh 共用）。
/// 不提供成员列表编辑框，增删成员统一在主表格右键菜单完成。
/// </summary>
public class GroupManagerDialog : Window
{
    private readonly IGroupManagerController _controller;
    private readonly GroupManagerDialogOptions _options;
    private readonly List<string> _rawNames = new();

    private readonly Button PrimaryActionButton;
    private readonly Button SecondaryActionButton;
    private readonly Button CreateButton;
    private readonly Button RenameButton;
    private readonly Button DeleteButton;
    private readonly Button CloseButton;
    private readonly ListBox GroupsList;

    public ObservableCollection<string> Groups { get; } = new();

    public GroupManagerDialog(IGroupManagerController controller, GroupManagerDialogOptions options)
    {
        ArgumentNullException.ThrowIfNull(controller);
        ArgumentNullException.ThrowIfNull(options);
        _controller = controller;
        _options = options;

        options.PrepareTheme?.Invoke(this);

        // 纯 C# 构建控件树：避免跨程序集子类继承自带 BAML 的 Window 触发 WPF LoadComponent 归属异常
        Width = 520;
        Height = 412;
        MinWidth = 440;
        MinHeight = 320;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.CanResize;
        ShowInTaskbar = false;

        var scope = new NameScope();
        NameScope.SetNameScope(this, scope);

        var root = new DockPanel();
        root.SetResourceReference(FrameworkElement.MarginProperty, "Theme_DialogMargin");
        UseLayoutRounding = true;

        var buttonBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        buttonBar.SetResourceReference(FrameworkElement.MarginProperty, "Theme_DialogButtonBarMargin");
        DockPanel.SetDock(buttonBar, Dock.Bottom);

        PrimaryActionButton = new Button { Padding = new Thickness(10, 0, 10, 0), MinWidth = 92, Visibility = Visibility.Collapsed };
        PrimaryActionButton.Click += OnPrimaryActionClick;
        scope.RegisterName(nameof(PrimaryActionButton), PrimaryActionButton);

        SecondaryActionButton = new Button { Padding = new Thickness(10, 0, 10, 0), MinWidth = 82, Margin = new Thickness(8, 0, 0, 0), Visibility = Visibility.Collapsed };
        SecondaryActionButton.Click += OnSecondaryActionClick;
        scope.RegisterName(nameof(SecondaryActionButton), SecondaryActionButton);

        CreateButton = new Button { Width = 82, Margin = new Thickness(8, 0, 0, 0) };
        CreateButton.Click += OnCreateClick;
        scope.RegisterName(nameof(CreateButton), CreateButton);

        RenameButton = new Button { Width = 82, Margin = new Thickness(8, 0, 0, 0) };
        RenameButton.Click += OnRenameClick;
        scope.RegisterName(nameof(RenameButton), RenameButton);

        DeleteButton = new Button { Width = 82, Margin = new Thickness(8, 0, 0, 0) };
        DeleteButton.Click += OnDeleteClick;
        scope.RegisterName(nameof(DeleteButton), DeleteButton);

        CloseButton = new Button { Width = 82, Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        CloseButton.Click += OnCloseClick;
        scope.RegisterName(nameof(CloseButton), CloseButton);

        buttonBar.Children.Add(PrimaryActionButton);
        buttonBar.Children.Add(SecondaryActionButton);
        buttonBar.Children.Add(CreateButton);
        buttonBar.Children.Add(RenameButton);
        buttonBar.Children.Add(DeleteButton);
        buttonBar.Children.Add(CloseButton);
        root.Children.Add(buttonBar);

        GroupsList = new ListBox
        {
            BorderThickness = new Thickness(1),
        };
        GroupsList.SetResourceReference(FrameworkElement.StyleProperty, "Theme_CardListBoxStyle");
        GroupsList.SetResourceReference(Control.BorderBrushProperty, "Theme_BorderBrush");
        GroupsList.SetBinding(ItemsControl.ItemsSourceProperty, new Binding(nameof(Groups)));
        VirtualizingPanel.SetIsVirtualizing(GroupsList, true);
        VirtualizingPanel.SetVirtualizationMode(GroupsList, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(GroupsList, ScrollUnit.Item);
        ScrollViewer.SetCanContentScroll(GroupsList, true);
        GroupsList.SelectionChanged += OnSelectionChanged;
        scope.RegisterName(nameof(GroupsList), GroupsList);
        root.Children.Add(GroupsList);

        Content = root;

        Title = options.Title;
        CreateButton.Content = options.CreateText;
        RenameButton.Content = options.RenameText;
        DeleteButton.Content = options.DeleteText;
        CloseButton.Content = options.CloseText;

        if (!string.IsNullOrEmpty(options.PrimaryActionText) && options.OnPrimaryAction is not null)
        {
            PrimaryActionButton.Content = options.PrimaryActionText;
            PrimaryActionButton.Visibility = Visibility.Visible;
        }
        else
        {
            CreateButton.Margin = new Thickness(0);
        }

        if (!string.IsNullOrEmpty(options.SecondaryActionText) && options.OnSecondaryAction is not null)
        {
            SecondaryActionButton.Content = options.SecondaryActionText;
            if (PrimaryActionButton.Visibility != Visibility.Visible)
                SecondaryActionButton.Margin = new Thickness(0);
            SecondaryActionButton.Visibility = Visibility.Visible;
        }

        DataContext = this;
        Refresh();
        UpdateActionButtons();
    }

    public string? SelectedGroupName
    {
        get
        {
            var idx = GroupsList.SelectedIndex;
            return idx >= 0 && idx < _rawNames.Count ? _rawNames[idx] : null;
        }
    }

    public void Refresh(string? select = null)
    {
        var current = select ?? SelectedGroupName;
        _rawNames.Clear();
        Groups.Clear();

        foreach (var name in _controller.GetGroupNames())
        {
            _rawNames.Add(name);
            Groups.Add(_options.FormatDisplayName is not null ? _options.FormatDisplayName(name) : name);
        }

        if (current is not null)
        {
            var idx = _rawNames.FindIndex(g => string.Equals(g, current, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0) GroupsList.SelectedIndex = idx;
        }

        if (GroupsList.SelectedIndex < 0 && Groups.Count > 0)
            GroupsList.SelectedIndex = 0;

        UpdateActionButtons();
    }

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateActionButtons();

    private void UpdateActionButtons()
    {
        var hasSelection = SelectedGroupName is not null;
        if (PrimaryActionButton.Visibility == Visibility.Visible)
            PrimaryActionButton.IsEnabled = hasSelection;
        if (SecondaryActionButton.Visibility == Visibility.Visible)
            SecondaryActionButton.IsEnabled = hasSelection;
        RenameButton.IsEnabled = hasSelection;
        DeleteButton.IsEnabled = hasSelection;
    }

    private void Notify(string message, MessageBoxImage image)
    {
        if (_options.ShowMessage is not null)
            _options.ShowMessage(this, message, image);
        else
            MessageBox.Show(this, message, _options.Title, MessageBoxButton.OK, image);
    }

    private string? PromptGroupName(string title, string initial)
    {
        var dlg = new GroupNameDialog(new GroupNameDialogOptions(
            Title: title,
            PromptLabel: _options.NamePromptLabel,
            OkText: _options.OkText,
            CancelText: _options.CancelText,
            InitialName: initial,
            Validate: name =>
            {
                if (string.IsNullOrWhiteSpace(name))
                    return _options.NameEmptyWarning;
                return _options.ValidateName?.Invoke(name);
            },
            PrepareTheme: _options.PrepareTheme,
            ShowValidationWarning: _options.ShowMessage is null
                ? null
                : (owner, msg) => _options.ShowMessage(owner, msg, MessageBoxImage.Warning)))
        { Owner = this };

        return dlg.ShowDialog() == true ? dlg.GroupName : null;
    }

    private void OnCreateClick(object sender, RoutedEventArgs e)
    {
        var name = PromptGroupName(_options.CreateTitle, string.Empty);
        if (name is null) return;
        var error = _controller.CreateGroup(name);
        if (error is not null)
        {
            Notify(error, MessageBoxImage.Warning);
            return;
        }
        Refresh(name);
    }

    private void OnRenameClick(object sender, RoutedEventArgs e)
    {
        var oldName = SelectedGroupName;
        if (oldName is null)
        {
            Notify(_options.SelectFirstMessage, MessageBoxImage.Information);
            return;
        }

        var newName = PromptGroupName(_options.RenameTitle, oldName);
        if (newName is null) return;
        var error = _controller.RenameGroup(oldName, newName);
        if (error is not null)
        {
            Notify(error, MessageBoxImage.Warning);
            return;
        }
        Refresh(newName);
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        var name = SelectedGroupName;
        if (name is null)
        {
            Notify(_options.SelectFirstMessage, MessageBoxImage.Information);
            return;
        }

        var confirmed = _options.ConfirmDelete is not null
            ? _options.ConfirmDelete(this, name)
            : MessageBox.Show(this, _options.FormatDeleteConfirm(name), _options.Title,
                MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes;

        if (!confirmed) return;
        var error = _controller.DeleteGroup(name);
        if (error is not null)
        {
            Notify(error, MessageBoxImage.Warning);
            return;
        }
        Refresh();
    }

    private void OnPrimaryActionClick(object sender, RoutedEventArgs e)
    {
        var name = SelectedGroupName;
        if (name is null)
        {
            Notify(_options.SelectFirstMessage, MessageBoxImage.Information);
            return;
        }
        _options.OnPrimaryAction?.Invoke(this, name);
    }

    private void OnSecondaryActionClick(object sender, RoutedEventArgs e)
    {
        var name = SelectedGroupName;
        if (name is null)
        {
            Notify(_options.SelectFirstMessage, MessageBoxImage.Information);
            return;
        }
        _options.OnSecondaryAction?.Invoke(this, name);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}

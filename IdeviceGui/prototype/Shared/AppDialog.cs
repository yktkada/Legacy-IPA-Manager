using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

#if IDEVICEINDEX
namespace IdeviceIndex;
#elif CYDOWNLOADREFRESH
namespace CyDownloadRefresh.Views;
#elif IDEVICEWEB
namespace IdeviceWeb.Views;
#elif IDEVICEUPDATER
namespace IdeviceUpdater.Views;
#else
namespace IdeviceGui.Views;
#endif

/// <summary>
/// Unified theme-aware replacement for Win32 <see cref="MessageBox"/> across IdeviceGui and IdeviceIndex.
/// Follows the active Fluent theme, light / dark palette, and Mica setting automatically.
/// </summary>
internal static class AppDialog
{
    private static string _okLabel = "OK";
    private static string _cancelLabel = "Cancel";
    private static string _yesLabel = "Yes";
    private static string _noLabel = "No";

    public static void ConfigureLabels(string ok, string cancel, string yes, string no)
    {
        if (!string.IsNullOrWhiteSpace(ok)) _okLabel = ok;
        if (!string.IsNullOrWhiteSpace(cancel)) _cancelLabel = cancel;
        if (!string.IsNullOrWhiteSpace(yes)) _yesLabel = yes;
        if (!string.IsNullOrWhiteSpace(no)) _noLabel = no;
    }
    public static MessageBoxResult Show(
        string message,
        string title,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.None)
        => Show(owner: null, message, title, buttons, icon);

    public static MessageBoxResult Show(
        Window? owner,
        string message,
        string title,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.None)
        => ShowCore(owner, message, title, buttons, icon, checkboxLabel: null, defaultChecked: false, out _);

    public static MessageBoxResult ShowWithCheckbox(
        Window? owner,
        string message,
        string title,
        string checkboxLabel,
        bool defaultChecked,
        out bool isChecked,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage icon = MessageBoxImage.None)
        => ShowCore(owner, message, title, buttons, icon, checkboxLabel, defaultChecked, out isChecked);

    internal static MessageBoxResult GetDefaultCloseResult(MessageBoxButton buttons) => buttons switch
    {
        MessageBoxButton.OKCancel or MessageBoxButton.YesNoCancel => MessageBoxResult.Cancel,
        MessageBoxButton.YesNo => MessageBoxResult.No,
        _ => MessageBoxResult.OK,
    };

    private static MessageBoxResult ShowCore(
        Window? owner,
        string message,
        string title,
        MessageBoxButton buttons,
        MessageBoxImage icon,
        string? checkboxLabel,
        bool defaultChecked,
        out bool isChecked)
    {
        isChecked = defaultChecked;
        var result = GetDefaultCloseResult(buttons);

        var bodyGrid = new Grid { Margin = new Thickness(0, 2, 0, 14) };
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bodyGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var badge = CreateIconBadge(icon);
        if (badge is not null)
        {
            Grid.SetColumn(badge, 0);
            bodyGrid.Children.Add(badge);
        }

        var messageBlock = new TextBlock
        {
            Text = message ?? "",
            TextWrapping = TextWrapping.Wrap,
            LineHeight = 20,
            FontSize = 12.5,
            VerticalAlignment = VerticalAlignment.Center,
            MaxWidth = 460,
        };
        messageBlock.SetResourceReference(TextBlock.ForegroundProperty, AppTheme.TextPrimaryBrushKey);
        Grid.SetColumn(messageBlock, 1);
        bodyGrid.Children.Add(messageBlock);

        var buttonPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        CheckBox? optOutCheck = null;
        if (!string.IsNullOrWhiteSpace(checkboxLabel))
        {
            optOutCheck = new CheckBox
            {
                Content = checkboxLabel,
                IsChecked = defaultChecked,
                Margin = new Thickness(0, 0, 0, 12),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        var root = new DockPanel { Margin = new Thickness(16, 14, 16, 14), MinWidth = 340 };
        DockPanel.SetDock(buttonPanel, Dock.Bottom);
        root.Children.Add(buttonPanel);
        if (optOutCheck is not null)
        {
            DockPanel.SetDock(optOutCheck, Dock.Bottom);
            root.Children.Add(optOutCheck);
        }
        root.Children.Add(bodyGrid);

        var validOwner = owner is { IsLoaded: true };
        var dialog = new Window
        {
            Title = title ?? "",
            Owner = validOwner ? owner : null,
            SizeToContent = SizeToContent.WidthAndHeight,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = validOwner ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            ShowInTaskbar = !validOwner,
            Content = root,
        };
        AppTheme.EnsureForWindow(dialog);

        Button AddBtn(string label, MessageBoxResult clickResult, bool accent = false, bool isDefault = false, bool isCancel = false, bool first = false)
        {
            var btn = new Button
            {
                Content = label,
                MinWidth = 78,
                Height = 28,
                Padding = new Thickness(12, 0, 12, 0),
                Margin = first ? new Thickness(0) : new Thickness(8, 0, 0, 0),
                IsDefault = isDefault,
                IsCancel = isCancel,
            };
            if (accent)
                btn.SetResourceReference(FrameworkElement.StyleProperty, "Theme_AccentButtonStyle");
            btn.Click += (_, _) =>
            {
                result = clickResult;
                dialog.DialogResult = clickResult is MessageBoxResult.OK or MessageBoxResult.Yes;
                dialog.Close();
            };
            buttonPanel.Children.Add(btn);
            return btn;
        }

        Button focusTarget;
        switch (buttons)
        {
            case MessageBoxButton.OKCancel:
                focusTarget = AddBtn(_okLabel, MessageBoxResult.OK, accent: true, isDefault: true, first: true);
                AddBtn(_cancelLabel, MessageBoxResult.Cancel, isCancel: true);
                break;
            case MessageBoxButton.YesNo:
                focusTarget = AddBtn(_yesLabel, MessageBoxResult.Yes, accent: true, isDefault: true, first: true);
                AddBtn(_noLabel, MessageBoxResult.No, isCancel: true);
                break;
            case MessageBoxButton.YesNoCancel:
                focusTarget = AddBtn(_yesLabel, MessageBoxResult.Yes, accent: true, isDefault: true, first: true);
                AddBtn(_noLabel, MessageBoxResult.No);
                AddBtn(_cancelLabel, MessageBoxResult.Cancel, isCancel: true);
                break;
            default:
                focusTarget = AddBtn(_okLabel, MessageBoxResult.OK, accent: true, isDefault: true, isCancel: true, first: true);
                break;
        }

        dialog.Loaded += (_, _) => focusTarget.Focus();
        var dialogResult = dialog.ShowDialog();
        if (optOutCheck is not null)
            isChecked = dialogResult == true && optOutCheck.IsChecked == true;
        return result;
    }

    private static FrameworkElement? CreateIconBadge(MessageBoxImage icon)
    {
        string? data;
        string brushKey;
        switch (icon)
        {
            case MessageBoxImage.Error:
                data = "M12,2C6.48,2 2,6.48 2,12C2,17.52 6.48,22 12,22C17.52,22 22,17.52 22,12C22,6.48 17.52,2 12,2ZM13,17H11V15H13V17ZM13,13H11V7H13V13Z";
                brushKey = AppTheme.ErrorTextBrushKey;
                break;
            case MessageBoxImage.Warning:
                data = "M1,21H23L12,2L1,21ZM13,18H11V16H13V18ZM13,14H11V10H13V14Z";
                brushKey = AppTheme.WarningFgBrushKey;
                break;
            case MessageBoxImage.Question:
                data = "M12,2C6.48,2 2,6.48 2,12C2,17.52 6.48,22 12,22C17.52,22 22,17.52 22,12C22,6.48 17.52,2 12,2ZM13,19H11V17H13V19ZM15.07,11.25L14.17,12.17C13.45,12.9 13,13.5 13,15H11V14.5C11,13.4 11.45,12.4 12.17,11.67L13.41,10.41C13.78,10.05 14,9.55 14,9C14,7.9 13.1,7 12,7C10.9,7 10,7.9 10,9H8C8,6.79 9.79,5 12,5C14.21,5 16,6.79 16,9C16,9.88 15.64,10.68 15.07,11.25Z";
                brushKey = AppTheme.AccentBrushKey;
                break;
            case MessageBoxImage.Information:
                data = "M12,2C6.48,2 2,6.48 2,12C2,17.52 6.48,22 12,22C17.52,22 22,17.52 22,12C22,6.48 17.52,2 12,2ZM13,17H11V11H13V17ZM13,9H11V7H13V9Z";
                brushKey = AppTheme.AccentBrushKey;
                break;
            default:
                return null;
        }

        var path = new Path
        {
            Data = Geometry.Parse(data),
            Width = 22,
            Height = 22,
            Stretch = Stretch.Uniform,
            Margin = new Thickness(0, 1, 12, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        path.SetResourceReference(Shape.FillProperty, brushKey);
        return path;
    }
}

/// <summary>
/// Shared bottom-bar feedback and input-dirty tracking helpers for all Settings windows.
/// </summary>
internal static class SettingsFooterHelper
{
    public static void UpdateFooterState(
        Button okButton,
        Button applyButton,
        Button cancelButton,
        TextBlock statusText,
        bool isBusy,
        bool isDirty,
        bool hasApplied,
        string cancelText,
        string closeText,
        string appliedText)
    {
        okButton.IsEnabled = !isBusy;
        applyButton.IsEnabled = !isBusy && isDirty;
        cancelButton.Content = !isDirty && hasApplied ? closeText : cancelText;
        if (!isBusy && !isDirty && hasApplied)
        {
            statusText.Text = appliedText;
            statusText.Visibility = Visibility.Visible;
        }
        else
        {
            statusText.Visibility = Visibility.Collapsed;
        }
    }

    public static void AttachInputDirtyTracking(
        UIElement container,
        Func<object, bool> shouldIgnore,
        Action markDirty)
    {
        container.AddHandler(TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, e) =>
        {
            if (!shouldIgnore(e.OriginalSource)) markDirty();
        }), handledEventsToo: true);
        container.AddHandler(ToggleButton.CheckedEvent, new RoutedEventHandler((_, e) =>
        {
            if (!shouldIgnore(e.OriginalSource)) markDirty();
        }), handledEventsToo: true);
        container.AddHandler(ToggleButton.UncheckedEvent, new RoutedEventHandler((_, e) =>
        {
            if (!shouldIgnore(e.OriginalSource)) markDirty();
        }), handledEventsToo: true);
        container.AddHandler(Selector.SelectionChangedEvent, new SelectionChangedEventHandler((_, e) =>
        {
            if (e.OriginalSource is ComboBox && !shouldIgnore(e.OriginalSource)) markDirty();
        }), handledEventsToo: true);
    }
}

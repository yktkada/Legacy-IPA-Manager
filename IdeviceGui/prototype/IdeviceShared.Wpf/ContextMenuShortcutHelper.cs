using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace IdeviceShared;

/// <summary>
/// 全仓共享的右键菜单单键助记键分发与分隔线规整助手（主程序 / IdeviceIndex / CyDownloadRefresh 共用，消除各端漂移）。
/// </summary>
public static class ContextMenuShortcutHelper
{
    /// <summary>为菜单挂载统一的 A–Z 助记键键盘分发。</summary>
    public static void Attach(ContextMenu menu)
    {
        ArgumentNullException.ThrowIfNull(menu);
        menu.PreviewKeyDown -= OnContextMenuPreviewKeyDown;
        menu.PreviewKeyDown += OnContextMenuPreviewKeyDown;
    }

    /// <summary>直接作为 <see cref="UIElement.PreviewKeyDown"/> 事件处理器使用。</summary>
    public static void OnContextMenuPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not ContextMenu rootMenu) return;
        if (Keyboard.Modifiers != ModifierKeys.None) return;

        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        if (key < Key.A || key > Key.Z) return;

        var tag = key.ToString();
        var activeParent = FindDeepestOpenMenuItemsControl(rootMenu);
        if (TryTriggerMenuItemByTag(activeParent, tag, rootMenu))
            e.Handled = true;
    }

    public static ItemsControl FindDeepestOpenMenuItemsControl(ContextMenu rootMenu)
    {
        ItemsControl current = rootMenu;
        while (true)
        {
            MenuItem? openChild = null;
            foreach (var obj in current.Items)
            {
                if (obj is MenuItem mi && mi.IsSubmenuOpen && mi.HasItems)
                {
                    openChild = mi;
                    break;
                }
            }
            if (openChild is null) return current;
            current = openChild;
        }
    }

    public static bool TryTriggerMenuItemByTag(ItemsControl parent, string tag, ContextMenu rootMenu)
    {
        foreach (var obj in parent.Items)
        {
            if (obj is not MenuItem mi || mi.Visibility != Visibility.Visible || !mi.IsEnabled)
                continue;
            if (!string.Equals(mi.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
                continue;

            if (mi.HasItems)
            {
                mi.IsSubmenuOpen = true;
                mi.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input, () =>
                {
                    foreach (var child in mi.Items)
                    {
                        if (child is MenuItem c && c.Visibility == Visibility.Visible && c.IsEnabled)
                        {
                            c.Focus();
                            break;
                        }
                    }
                });
                return true;
            }

            if (mi.IsCheckable)
                mi.IsChecked = !mi.IsChecked;
            if (!mi.StaysOpenOnClick)
                rootMenu.IsOpen = false;
            mi.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            return true;
        }

        return false;
    }

    /// <summary>折叠首尾多余及连续重复的 <see cref="Separator"/>。</summary>
    public static void NormalizeSeparators(ItemsControl menu)
    {
        ArgumentNullException.ThrowIfNull(menu);
        var sawVisibleItem = false;
        Separator? pendingSep = null;
        foreach (var obj in menu.Items)
        {
            if (obj is Separator sep)
            {
                sep.Visibility = Visibility.Collapsed;
                if (sawVisibleItem)
                    pendingSep = sep;
                continue;
            }

            if (obj is UIElement el && el.Visibility == Visibility.Visible)
            {
                if (pendingSep is not null)
                {
                    pendingSep.Visibility = Visibility.Visible;
                    pendingSep = null;
                }
                sawVisibleItem = true;
            }
        }
    }
}

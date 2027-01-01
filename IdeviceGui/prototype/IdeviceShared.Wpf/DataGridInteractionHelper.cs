using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace IdeviceShared;

/// <summary>
/// 全仓共享的 DataGrid 交互助手（统一右键选中行、空白处阻止弹菜单、双击命中行判断）。
/// </summary>
public static class DataGridInteractionHelper
{
    public static DataGridRow? FindRowFromSource(object? originalSource)
        => originalSource is DependencyObject dep
            ? WpfTreeHelper.FindVisualParent<DataGridRow>(dep)
            : null;

    /// <summary>
    /// 右键按下时同步选中命中的行（若该行已在多选集合中则保留多选）。
    /// 返回命中的 <see cref="DataGridRow"/>（点在空白/表头时返回 <see langword="null"/>）。
    /// </summary>
    public static DataGridRow? SelectRowOnRightClick(DataGrid grid, MouseButtonEventArgs e, bool clearIfBlank = false)
    {
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(e);

        var row = FindRowFromSource(e.OriginalSource);
        if (row is null)
        {
            if (clearIfBlank)
                grid.UnselectAll();
            return null;
        }

        if (!row.IsSelected)
        {
            grid.SelectedItems.Clear();
            row.IsSelected = true;
            grid.CurrentItem = row.Item;
        }

        return row;
    }

    /// <summary>
    /// 判断 ContextMenuOpening 是否应当允许弹出；不支持时自动设置 <c>e.Handled = true</c> 并返回 <see langword="false"/>。
    /// 兼容键盘（Apps/Shift+F10）触发（<c>CursorLeft &lt; 0 &amp;&amp; CursorTop &lt; 0</c>）。
    /// </summary>
    public static bool EnsureRowOrSelectionForContextMenu(
        DataGrid grid,
        ContextMenuEventArgs e,
        bool allowWithoutSelection = false)
    {
        ArgumentNullException.ThrowIfNull(grid);
        ArgumentNullException.ThrowIfNull(e);

        var isKeyboard = e.CursorLeft < 0 && e.CursorTop < 0;
        if (isKeyboard)
        {
            if (allowWithoutSelection || grid.SelectedItems.Count > 0 || grid.SelectedItem is not null)
                return true;
            e.Handled = true;
            return false;
        }

        var row = FindRowFromSource(e.OriginalSource);
        if (row is null)
        {
            if (!allowWithoutSelection)
            {
                e.Handled = true;
                return false;
            }
            return true;
        }

        return true;
    }

    public static bool IsDoubleClickOnRow(MouseButtonEventArgs e, out DataGridRow? row)
    {
        ArgumentNullException.ThrowIfNull(e);
        row = FindRowFromSource(e.OriginalSource);
        return row is not null;
    }
}

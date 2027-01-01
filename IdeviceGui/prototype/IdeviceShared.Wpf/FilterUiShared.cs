using System.Windows.Controls;
using System.Windows.Input;

namespace IdeviceShared;

/// <summary>
/// 全仓共享的搜索/筛选全局快捷键分发器（Ctrl+F / Ctrl+Shift+F / Ctrl+Alt+F / Ctrl+Shift+X）。
/// </summary>
public static class FilterShortcutHelper
{
    public static bool TryHandle(
        KeyEventArgs e,
        Action? focusSearch = null,
        Action? openAdvancedFilter = null,
        Action? toggleAdvancedFilter = null,
        Action? clearFilters = null)
    {
        ArgumentNullException.ThrowIfNull(e);
        var key = e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        var mods = Keyboard.Modifiers;

        if (mods == ModifierKeys.Control && key == Key.F && focusSearch is not null)
        {
            focusSearch();
            e.Handled = true;
            return true;
        }

        if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.F && openAdvancedFilter is not null)
        {
            openAdvancedFilter();
            e.Handled = true;
            return true;
        }

        if (mods == (ModifierKeys.Control | ModifierKeys.Alt) && key == Key.F && toggleAdvancedFilter is not null)
        {
            toggleAdvancedFilter();
            e.Handled = true;
            return true;
        }

        if (mods == (ModifierKeys.Control | ModifierKeys.Shift) && key == Key.X && clearFilters is not null)
        {
            clearFilters();
            e.Handled = true;
            return true;
        }

        return false;
    }
}

/// <summary>
/// 全仓高级筛选窗口共享控件工厂（确保三端条件组「且 (AND)」/「或 (OR)」自动宽度等外观完全一致）。
/// </summary>
public static class FilterUiFactory
{
    public const double JoinComboMinWidth = 88;

    public static ComboBox CreateJoinComboBox(string andLabel, string orLabel, bool isOr)
    {
        return new ComboBox
        {
            MinWidth = JoinComboMinWidth,
            ItemsSource = new[] { andLabel, orLabel },
            SelectedIndex = isOr ? 1 : 0,
        };
    }
}

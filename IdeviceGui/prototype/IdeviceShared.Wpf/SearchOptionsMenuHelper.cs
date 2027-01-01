using System.Windows.Controls;

namespace IdeviceShared;

/// <summary>
/// 全仓共享的搜索选项菜单匹配模式（包含/前缀/精确）勾选同步与防重触发助手。
/// </summary>
public static class SearchOptionsMenuHelper
{
    public static void SyncMatchModeItems(
        MenuItem containsItem,
        MenuItem prefixItem,
        MenuItem exactItem,
        TextSearchMatchMode mode)
    {
        containsItem.IsChecked = mode == TextSearchMatchMode.Contains;
        prefixItem.IsChecked = mode == TextSearchMatchMode.Prefix;
        exactItem.IsChecked = mode == TextSearchMatchMode.Exact;
    }

    public static void ApplyMatchModeSelection(
        MenuItem containsItem,
        MenuItem prefixItem,
        MenuItem exactItem,
        TextSearchMatchMode currentMode,
        TextSearchMatchMode selectedMode,
        Action<TextSearchMatchMode> setMode)
    {
        if (currentMode != selectedMode)
            setMode(selectedMode);
        SyncMatchModeItems(containsItem, prefixItem, exactItem, selectedMode);
    }
}

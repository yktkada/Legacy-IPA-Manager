using System.Windows;
using System.Windows.Media;

namespace IdeviceShared;

/// <summary>
/// 全仓共享的 WPF 可视树遍历助手（取代各端手写 VisualTreeHelper.GetParent 循环）。
/// </summary>
public static class WpfTreeHelper
{
    /// <summary>从 <paramref name="start"/> 自身开始向上查找第一个 <typeparamref name="T"/>。</summary>
    public static T? FindVisualParent<T>(DependencyObject? start) where T : DependencyObject
    {
        var cur = start;
        while (cur is not null)
        {
            if (cur is T match)
                return match;
            cur = VisualTreeHelper.GetParent(cur);
        }

        return null;
    }

    /// <summary>从 <paramref name="child"/> 的父级开始向上查找第一个 <typeparamref name="T"/>。</summary>
    public static T? FindVisualAncestor<T>(DependencyObject? child) where T : DependencyObject
    {
        var cur = child is null ? null : VisualTreeHelper.GetParent(child);
        while (cur is not null)
        {
            if (cur is T match)
                return match;
            cur = VisualTreeHelper.GetParent(cur);
        }

        return null;
    }

    /// <summary>深度优先查找子树中第一个 <typeparamref name="T"/>。</summary>
    public static T? FindVisualChild<T>(DependencyObject? root) where T : DependencyObject
    {
        if (root is null)
            return null;

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    /// <summary>收集子树中所有 <typeparamref name="T"/>。</summary>
    public static void CollectVisualChildren<T>(DependencyObject? root, List<T> results) where T : DependencyObject
    {
        ArgumentNullException.ThrowIfNull(results);
        if (root is null)
            return;

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                results.Add(match);

            CollectVisualChildren(child, results);
        }
    }
}

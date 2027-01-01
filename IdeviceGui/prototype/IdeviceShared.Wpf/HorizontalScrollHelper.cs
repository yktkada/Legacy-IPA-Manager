using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace IdeviceShared;

/// <summary>
/// 横向滚动条拖动时临时关闭 <see cref="ScrollViewer.IsDeferredScrollingEnabled"/>，
/// 松手或取消时按当前策略恢复；消除各端重复维护 <c>_horizontalScrollBar/Thumb/DisabledDeferred</c> 三元组。
/// </summary>
public sealed class HorizontalThumbDeferredScrollGuard
{
    private ScrollBar? _scrollBar;
    private Thumb? _thumb;
    private bool _disabledDeferred;

    public bool HasActiveDrag => _scrollBar is not null;

    public bool IsDragging(object? originalSource)
        => _scrollBar is not null && ReferenceEquals(originalSource, _thumb);

    public bool TryBeginDrag(DependencyObject targetGrid, ScrollBar scrollBar, object? originalSource)
    {
        if (scrollBar.Orientation != Orientation.Horizontal || originalSource is not Thumb thumb)
            return false;

        _scrollBar = scrollBar;
        _thumb = thumb;
        if (ScrollViewer.GetIsDeferredScrollingEnabled(targetGrid))
        {
            _disabledDeferred = true;
            ScrollViewer.SetIsDeferredScrollingEnabled(targetGrid, false);
        }
        return true;
    }

    public void Restore(DependencyObject? targetGrid, bool deferredEnabledPolicy)
    {
        if (_disabledDeferred && targetGrid is not null)
        {
            _disabledDeferred = false;
            ScrollViewer.SetIsDeferredScrollingEnabled(targetGrid, deferredEnabledPolicy);
        }
        else
        {
            _disabledDeferred = false;
        }
        _scrollBar = null;
        _thumb = null;
    }
}

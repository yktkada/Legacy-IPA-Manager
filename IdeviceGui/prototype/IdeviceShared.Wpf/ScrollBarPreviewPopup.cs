using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace IdeviceShared;

/// <summary>
/// 垂直滚动条拖动时的轻量位置预览气泡（零阴影、零动画、复用单个 Popup 实例）：
/// 固定置于垂直滚动条**右侧**；在 <c>DragStarted</c> 时按主行最宽文本实测并锁死宽度（保底 <see cref="MinBubbleWidth"/> DIP），
/// 拖动全程不改宽度，避免名称长短变化引起闪烁；第二行显示省略号截断的应用名称。
/// </summary>
public sealed class ScrollBarPreviewPopup : IDisposable
{
    public const double MinBubbleWidth = 80.0;
    private const double HorizontalGap = 8.0;
    private const double HorizontalPadding = 8.0;
    private const double BorderThicknessPx = 1.0;

    private readonly Popup _popup;
    private readonly Border _border;
    private readonly TextBlock _primaryText;
    private readonly TextBlock _secondaryText;
    private double _lockedWidth = MinBubbleWidth;
    private volatile bool _disposed;

    public ScrollBarPreviewPopup()
    {
        _primaryText = new TextBlock
        {
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        TextOptions.SetTextFormattingMode(_primaryText, TextFormattingMode.Display);
        _primaryText.SetResourceReference(TextBlock.ForegroundProperty, "Theme_TextPrimaryBrush");

        _secondaryText = new TextBlock
        {
            FontSize = 11,
            Margin = new Thickness(0, 1, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Visibility = Visibility.Collapsed,
        };
        TextOptions.SetTextFormattingMode(_secondaryText, TextFormattingMode.Display);
        _secondaryText.SetResourceReference(TextBlock.ForegroundProperty, "Theme_TextMutedBrush");

        var stack = new StackPanel();
        stack.Children.Add(_primaryText);
        stack.Children.Add(_secondaryText);

        _border = new Border
        {
            Width = _lockedWidth,
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(BorderThicknessPx),
            Padding = new Thickness(HorizontalPadding, 4, HorizontalPadding, 4),
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            Child = stack,
        };
        _border.SetResourceReference(Border.BackgroundProperty, "Theme_SurfaceCardBrush");
        _border.SetResourceReference(Border.BorderBrushProperty, "Theme_BorderBrush");

        _popup = new Popup
        {
            AllowsTransparency = true,
            Focusable = false,
            IsHitTestVisible = false,
            StaysOpen = true,
            Placement = PlacementMode.RelativePoint,
            PopupAnimation = PopupAnimation.None,
            Child = _border,
        };
    }

    public bool IsOpen => _popup.IsOpen;
    public string PrimaryText => _primaryText.Text;
    public string SecondaryText => _secondaryText.Text;
    public double LockedWidth => _lockedWidth;

    /// <summary>在开始拖动时按最宽主行文本（如 <c>W · 100,000 / 100,000</c>）实测并锁死气泡宽度。</summary>
    public double LockWidthForTotalCount(Visual? dpiVisual, int totalCount)
    {
        var safeCount = Math.Max(0, totalCount);
        var sample = $"W · {safeCount:N0} / {safeCount:N0}";
        var pixelsPerDip = 1.0;
        if (dpiVisual is not null && PresentationSource.FromVisual(dpiVisual) is not null)
        {
            pixelsPerDip = VisualTreeHelper.GetDpi(dpiVisual).PixelsPerDip;
        }

        var typeface = new Typeface(
            _primaryText.FontFamily,
            _primaryText.FontStyle,
            _primaryText.FontWeight,
            _primaryText.FontStretch);
        var formatted = new FormattedText(
            sample,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            typeface,
            _primaryText.FontSize,
            Brushes.Black,
            null,
            TextFormattingMode.Display,
            pixelsPerDip);

        var chrome = HorizontalPadding * 2 + BorderThicknessPx * 2 + 4.0; // 微留 4 DIP 防截断
        _lockedWidth = Math.Max(MinBubbleWidth, Math.Ceiling(formatted.WidthIncludingTrailingWhitespace) + chrome);
        _border.Width = _lockedWidth;
        return _lockedWidth;
    }

    /// <summary>更新气泡文本并贴合垂直滚动条滑块右侧定位（左边缘与宽度恒定不变，零闪烁）。</summary>
    public void ShowOrUpdate(ScrollBar scrollBar, Thumb thumb, string primaryText, string? secondaryText = null)
    {
        if (_disposed || scrollBar is null || thumb is null) return;

        if (!string.Equals(_primaryText.Text, primaryText, StringComparison.Ordinal))
            _primaryText.Text = primaryText;

        var sec = secondaryText ?? string.Empty;
        if (!string.Equals(_secondaryText.Text, sec, StringComparison.Ordinal))
            _secondaryText.Text = sec;

        var secVis = string.IsNullOrWhiteSpace(sec) ? Visibility.Collapsed : Visibility.Visible;
        if (_secondaryText.Visibility != secVis)
            _secondaryText.Visibility = secVis;

        if (!scrollBar.IsLoaded || !thumb.IsLoaded || PresentationSource.FromVisual(scrollBar) is null)
            return;

        if (!ReferenceEquals(_popup.PlacementTarget, scrollBar))
            _popup.PlacementTarget = scrollBar;

        _border.Measure(new Size(_lockedWidth, 80));
        var bubbleHeight = _border.DesiredSize.Height > 0 ? _border.DesiredSize.Height : 38;

        Point thumbOrigin;
        try
        {
            thumbOrigin = thumb.TranslatePoint(new Point(0, 0), scrollBar);
        }
        catch (InvalidOperationException)
        {
            return;
        }

        var thumbHeight = thumb.ActualHeight > 0 ? thumb.ActualHeight : thumb.DesiredSize.Height;
        var maxTop = Math.Max(0.0, scrollBar.ActualHeight - bubbleHeight);
        var top = Math.Clamp(thumbOrigin.Y + (thumbHeight - bubbleHeight) * 0.5, 0.0, maxTop);
        var left = scrollBar.ActualWidth + HorizontalGap;

        if (Math.Abs(_popup.HorizontalOffset - left) > 0.5)
            _popup.HorizontalOffset = left;
        if (Math.Abs(_popup.VerticalOffset - top) > 0.5)
            _popup.VerticalOffset = top;
        if (!_popup.IsOpen)
            _popup.IsOpen = true;
    }

    /// <summary>隐藏气泡并释放当前目标引用。</summary>
    public void Hide()
    {
        if (_popup.IsOpen)
            _popup.IsOpen = false;
        if (_popup.PlacementTarget is not null)
            _popup.PlacementTarget = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hide();
        _popup.Child = null;
    }
}

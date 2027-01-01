using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace IdeviceShared;

/// <summary>
/// 解决 WPF 默认 <see cref="Track"/> 忽略 <c>Thumb.MinHeight/MinWidth</c>、按 <c>VerticalScrollBarButtonHeight * 0.5</c>
/// (~8.5 DIP) 强制截断并从布局槽裁掉底端圆角的问题，保证超大数据量下滚动条滑块维持圆角胶囊最小长度并精确映射拖拽距离。
/// </summary>
public sealed class FluentScrollTrack : Track
{
    public static readonly DependencyProperty MinThumbLengthProperty = DependencyProperty.Register(
        nameof(MinThumbLength),
        typeof(double),
        typeof(FluentScrollTrack),
        new FrameworkPropertyMetadata(36.0, FrameworkPropertyMetadataOptions.AffectsArrange));

    public double MinThumbLength
    {
        get => (double)GetValue(MinThumbLengthProperty);
        set => SetValue(MinThumbLengthProperty, value);
    }

    private double _customAvailableLength;
    private bool _usingCustomMinThumb;

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        _usingCustomMinThumb = false;
        _customAvailableLength = 0;

        var range = Maximum - Minimum;
        var viewport = ViewportSize;
        var trackLength = Orientation == Orientation.Vertical ? arrangeSize.Height : arrangeSize.Width;
        var minThumb = MinThumbLength;

        if (Thumb is null ||
            double.IsNaN(range) || double.IsInfinity(range) || range <= 0 ||
            double.IsNaN(viewport) || double.IsInfinity(viewport) || viewport <= 0 ||
            double.IsNaN(trackLength) || trackLength <= 0 ||
            double.IsNaN(minThumb) || minThumb <= 0)
        {
            return base.ArrangeOverride(arrangeSize);
        }

        // 若容器极矮，安全夹紧到可用轨道一半，避免反向撑出导致裁剪
        var effectiveMin = Math.Min(minThumb, Math.Max(0.0, trackLength * 0.5));
        if (effectiveMin <= 0)
            return base.ArrangeOverride(arrangeSize);

        var naturalThumb = trackLength * viewport / (range + viewport);
        if (naturalThumb >= effectiveMin)
            return base.ArrangeOverride(arrangeSize);

        // 原生 Track.ArrangeOverride 在初始空列表/无范围时会将 PART_Track.Visibility 写入 Local=Hidden；
        // 进入自定义 minThumb 分支后仅在 Hidden 时恢复 Visible，避免覆盖外部/绑定的 Collapsed 状态并触发二次 Arrange。
        if (Visibility == Visibility.Hidden)
            Visibility = Visibility.Visible;
        if (Thumb.Visibility == Visibility.Hidden)
            Thumb.Visibility = Visibility.Visible;
        if (DecreaseRepeatButton is not null && DecreaseRepeatButton.Visibility == Visibility.Hidden)
            DecreaseRepeatButton.Visibility = Visibility.Visible;
        if (IncreaseRepeatButton is not null && IncreaseRepeatButton.Visibility == Visibility.Hidden)
            IncreaseRepeatButton.Visibility = Visibility.Visible;

        var thumbLength = effectiveMin;
        var availableLength = Math.Max(0.0, trackLength - thumbLength);
        var fraction = Math.Clamp((Value - Minimum) / range, 0.0, 1.0);
        if (Orientation == Orientation.Vertical ? !IsDirectionReversed : IsDirectionReversed)
            fraction = 1.0 - fraction;

        var thumbOffset = availableLength * fraction;
        var decLength = thumbOffset;
        var incOffset = thumbOffset + thumbLength;
        var incLength = Math.Max(0.0, trackLength - incOffset);

        if (Orientation == Orientation.Vertical)
        {
            DecreaseRepeatButton?.Arrange(new Rect(0, 0, arrangeSize.Width, decLength));
            Thumb.Arrange(new Rect(0, thumbOffset, arrangeSize.Width, thumbLength));
            IncreaseRepeatButton?.Arrange(new Rect(0, incOffset, arrangeSize.Width, incLength));
        }
        else
        {
            DecreaseRepeatButton?.Arrange(new Rect(0, 0, decLength, arrangeSize.Height));
            Thumb.Arrange(new Rect(thumbOffset, 0, thumbLength, arrangeSize.Height));
            IncreaseRepeatButton?.Arrange(new Rect(incOffset, 0, incLength, arrangeSize.Height));
        }

        _usingCustomMinThumb = availableLength > 0;
        _customAvailableLength = availableLength;
        return arrangeSize;
    }

    public override double ValueFromDistance(double horizontal, double vertical)
    {
        if (!_usingCustomMinThumb || _customAvailableLength <= 0)
            return base.ValueFromDistance(horizontal, vertical);

        var range = Maximum - Minimum;
        if (double.IsNaN(range) || double.IsInfinity(range) || range <= 0)
            return 0;

        var delta = Orientation == Orientation.Vertical ? vertical : horizontal;
        var sign = (Orientation == Orientation.Vertical ? !IsDirectionReversed : IsDirectionReversed) ? -1.0 : 1.0;
        return sign * (delta / _customAvailableLength) * range;
    }

    public override double ValueFromPoint(Point pt)
    {
        if (!_usingCustomMinThumb || _customAvailableLength <= 0 || Thumb is null)
            return base.ValueFromPoint(pt);

        var range = Maximum - Minimum;
        if (double.IsNaN(range) || double.IsInfinity(range) || range <= 0)
            return Value;

        var pos = Orientation == Orientation.Vertical ? pt.Y : pt.X;
        var thumbSize = Orientation == Orientation.Vertical ? Thumb.RenderSize.Height : Thumb.RenderSize.Width;
        var ratio = Math.Clamp((pos - thumbSize * 0.5) / _customAvailableLength, 0.0, 1.0);
        if (Orientation == Orientation.Vertical ? !IsDirectionReversed : IsDirectionReversed)
            ratio = 1.0 - ratio;
        return Minimum + ratio * range;
    }
}

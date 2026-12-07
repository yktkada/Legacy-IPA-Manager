using System.Windows;
using System.Windows.Controls;

#if IDEVICEINDEX
namespace IdeviceIndex;
#elif CYDOWNLOADREFRESH
namespace CyDownloadRefresh.Views;
#else
namespace IdeviceGui.Views;
#endif

/// <summary>
/// 支持指定搜索框在 [SearchMinWidth, SearchMaxWidth] 区间内按本行剩余空间无极连续伸缩的 WrapPanel；
/// 先以最小搜索框宽确定同行成员，再把同行剩余宽度分配给搜索框，避免折行回弹振荡。
/// </summary>
internal sealed class ResponsiveToolbarWrapPanel : WrapPanel
{
        public static readonly DependencyProperty SearchTargetProperty =
            DependencyProperty.Register(
                nameof(SearchTarget),
                typeof(FrameworkElement),
                typeof(ResponsiveToolbarWrapPanel),
                new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsMeasure));

        public static readonly DependencyProperty SearchMinWidthProperty =
            DependencyProperty.Register(
                nameof(SearchMinWidth),
                typeof(double),
                typeof(ResponsiveToolbarWrapPanel),
                new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

        public static readonly DependencyProperty SearchMaxWidthProperty =
            DependencyProperty.Register(
                nameof(SearchMaxWidth),
                typeof(double),
                typeof(ResponsiveToolbarWrapPanel),
                new FrameworkPropertyMetadata(double.PositiveInfinity, FrameworkPropertyMetadataOptions.AffectsMeasure));

        public FrameworkElement? SearchTarget
        {
            get => (FrameworkElement?)GetValue(SearchTargetProperty);
            set => SetValue(SearchTargetProperty, value);
        }

        public double SearchMinWidth
        {
            get => (double)GetValue(SearchMinWidthProperty);
            set => SetValue(SearchMinWidthProperty, value);
        }

        public double SearchMaxWidth
        {
            get => (double)GetValue(SearchMaxWidthProperty);
            set => SetValue(SearchMaxWidthProperty, value);
        }

        internal static double ComputeTargetSearchWidth(
            double availableLineWidth,
            double otherChildrenWidthOnLine,
            double searchHorizontalMargin,
            double minWidth,
            double maxWidth)
        {
            if (maxWidth <= minWidth || double.IsInfinity(availableLineWidth) || double.IsNaN(availableLineWidth))
                return maxWidth;

            var remaining = availableLineWidth - otherChildrenWidthOnLine - searchHorizontalMargin;
            var clamped = Math.Clamp(remaining, minWidth, maxWidth);
            return Math.Round(clamped, 2);
        }

        protected override Size MeasureOverride(Size constraint)
        {
            var target = SearchTarget;
            var minW = SearchMinWidth;
            var maxW = SearchMaxWidth;
            if (target is not null &&
                target.Visibility != Visibility.Collapsed &&
                !double.IsInfinity(constraint.Width) &&
                !double.IsNaN(constraint.Width) &&
                maxW > minW &&
                minW > 0)
            {
                var unlimited = new Size(double.PositiveInfinity, constraint.Height);
                var searchMarginH = target.Margin.Left + target.Margin.Right;

                double currentLineWidth = 0;
                double otherOnSearchLine = 0;
                var hasItemsOnLine = false;
                var foundSearchLine = false;
                var searchLineOtherSum = 0.0;

                foreach (UIElement child in InternalChildren)
                {
                    if (child.Visibility == Visibility.Collapsed) continue;

                    double itemWidth;
                    if (ReferenceEquals(child, target))
                    {
                        itemWidth = minW + searchMarginH;
                    }
                    else
                    {
                        child.Measure(unlimited);
                        itemWidth = child.DesiredSize.Width;
                    }

                    if (hasItemsOnLine && currentLineWidth + itemWidth > constraint.Width + 0.05)
                    {
                        if (foundSearchLine)
                            break;

                        currentLineWidth = 0;
                        otherOnSearchLine = 0;
                        hasItemsOnLine = false;
                    }

                    hasItemsOnLine = true;
                    currentLineWidth += itemWidth;

                    if (ReferenceEquals(child, target))
                    {
                        foundSearchLine = true;
                        searchLineOtherSum = otherOnSearchLine;
                    }
                    else
                    {
                        otherOnSearchLine += itemWidth;
                        if (foundSearchLine)
                            searchLineOtherSum = otherOnSearchLine;
                    }
                }

                if (foundSearchLine)
                {
                    var desiredBoxWidth = ComputeTargetSearchWidth(
                        constraint.Width,
                        searchLineOtherSum,
                        searchMarginH,
                        minW,
                        maxW);

                    if (target.MinWidth != minW) target.MinWidth = minW;
                    if (target.MaxWidth != maxW) target.MaxWidth = maxW;
                    if (double.IsNaN(target.Width) || Math.Abs(target.Width - desiredBoxWidth) > 0.05)
                        target.Width = desiredBoxWidth;
                }
            }

            return base.MeasureOverride(constraint);
        }
}

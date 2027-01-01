using System.Windows;
using System.Windows.Media;
using Xunit;

namespace IdeviceGui.Tests.Ui;

/// <summary>
/// 共享 UI 同行几何不变量断言（STA 线程使用）：校验尺寸非零、等高、中心线对齐、无越界裁切与无兄弟重叠。
/// </summary>
internal static class LayoutAssertions
{
    public static Rect GetBoundsInContainer(FrameworkElement container, FrameworkElement element)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(element);
        var topLeft = element.TranslatePoint(new Point(0, 0), container);
        return new Rect(topLeft, new Size(element.ActualWidth, element.ActualHeight));
    }

    public static void AssertSameRowGeometry(
        FrameworkElement container,
        IReadOnlyList<(string Name, FrameworkElement Element)> controls,
        double toleranceDip = 1.0,
        double? expectedHeightDip = null,
        bool checkNoOverlap = true,
        bool checkWithinContainer = true)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(controls);
        if (controls.Count == 0)
            throw new ArgumentException("At least one control is required.", nameof(controls));

        var measured = new List<(string Name, Rect Bounds)>(controls.Count);
        foreach (var (name, el) in controls)
        {
            Assert.True(el.Visibility == Visibility.Visible, $"[{name}] expected Visible, actual={el.Visibility}");
            Assert.True(el.ActualWidth > 0 && el.ActualHeight > 0,
                $"[{name}] non-positive size: {el.ActualWidth:0.##}x{el.ActualHeight:0.##}");
            var bounds = GetBoundsInContainer(container, el);
            measured.Add((name, bounds));
        }

        var refHeight = expectedHeightDip ?? measured[0].Bounds.Height;
        var refCenterY = measured[0].Bounds.Top + measured[0].Bounds.Height / 2.0;

        foreach (var (name, b) in measured)
        {
            var heightDiff = Math.Abs(b.Height - refHeight);
            Assert.True(heightDiff <= toleranceDip,
                $"[{name}] height mismatch: actual={b.Height:0.##}, expected={refHeight:0.##}, diff={heightDiff:0.##} > {toleranceDip:0.##}");

            var centerY = b.Top + b.Height / 2.0;
            var centerDiff = Math.Abs(centerY - refCenterY);
            Assert.True(centerDiff <= toleranceDip,
                $"[{name}] vertical center misaligned: actual={centerY:0.##}, ref={refCenterY:0.##}, diff={centerDiff:0.##} > {toleranceDip:0.##}");

            if (checkWithinContainer)
            {
                Assert.True(b.Left >= -toleranceDip && b.Top >= -toleranceDip &&
                            b.Right <= container.ActualWidth + toleranceDip &&
                            b.Bottom <= container.ActualHeight + toleranceDip,
                    $"[{name}] out of container bounds: rect=({b.Left:0.##},{b.Top:0.##},{b.Right:0.##},{b.Bottom:0.##}), container={container.ActualWidth:0.##}x{container.ActualHeight:0.##}");
            }
        }

        if (checkNoOverlap && measured.Count > 1)
        {
            var ordered = measured.OrderBy(m => m.Bounds.Left).ToList();
            for (var i = 1; i < ordered.Count; i++)
            {
                var prev = ordered[i - 1];
                var curr = ordered[i];
                var overlap = prev.Bounds.Right - curr.Bounds.Left;
                Assert.True(overlap <= toleranceDip,
                    $"[{prev.Name}] overlaps [{curr.Name}] horizontally by {overlap:0.##} DIP (prev.Right={prev.Bounds.Right:0.##}, curr.Left={curr.Bounds.Left:0.##})");
            }
        }
    }

    public static void AssertVerticalCentersAligned(
        FrameworkElement container,
        IReadOnlyList<(string Name, FrameworkElement Element)> controls,
        double toleranceDip = 1.0)
    {
        ArgumentNullException.ThrowIfNull(container);
        ArgumentNullException.ThrowIfNull(controls);
        if (controls.Count < 2)
            throw new ArgumentException("At least two controls are required to compare vertical alignment.", nameof(controls));

        var refEl = controls[0].Element;
        Assert.Equal(Visibility.Visible, refEl.Visibility);
        var refBounds = GetBoundsInContainer(container, refEl);
        Assert.True(refBounds.Width > 0 && refBounds.Height > 0, $"[{controls[0].Name}] has non-positive size: {refBounds.Width:0.##}x{refBounds.Height:0.##}");
        var refCenterY = refBounds.Top + refBounds.Height / 2.0;
        for (var i = 1; i < controls.Count; i++)
        {
            var (name, el) = controls[i];
            Assert.Equal(Visibility.Visible, el.Visibility);
            var b = GetBoundsInContainer(container, el);
            Assert.True(b.Width > 0 && b.Height > 0, $"[{name}] has non-positive size: {b.Width:0.##}x{b.Height:0.##}");
            var centerY = b.Top + b.Height / 2.0;
            var diff = Math.Abs(centerY - refCenterY);
            Assert.True(diff <= toleranceDip,
                $"[{name}] vertical center misaligned: actual={centerY:0.##}, ref={refCenterY:0.##}, diff={diff:0.##} > {toleranceDip:0.##}");
        }
    }

    public static FrameworkElement? FindFirstDescendant<T>(DependencyObject root) where T : FrameworkElement
    {
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                return match;
            var nested = FindFirstDescendant<T>(child);
            if (nested is not null)
                return nested;
        }
        return null;
    }
}

using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Unit")]
public sealed class DeferredScrollPreviewTests
{
    [Fact]
    public void Controller_SlowDragAppliesImmediately_FastDragThrottlesWithHysteresis()
    {
        var ctrl = new DeferredScrollPreviewController(previewIntervalMs: 100, speedThresholdRowsPer100Ms: 25, slowdownHoldMs: 180);
        Assert.Equal(100, ctrl.PreviewIntervalMs);
        Assert.Equal(25, ctrl.SpeedThresholdRowsPer100Ms);
        Assert.False(ctrl.IsDragging);
        Assert.False(ctrl.UpdateTarget(50, 50, 1000, out _));
        Assert.False(ctrl.TryTakePreviewOffset(out _));

        ctrl.BeginDrag(currentOffset: 100.5, currentRow: 100.5, nowMs: 1000);
        Assert.True(ctrl.IsDragging);
        Assert.False(ctrl.IsThrottled);

        // Slow drag: 5 rows in 50 ms = 10 rows/100ms (< 25) -> apply immediately with exact double offset
        Assert.False(ctrl.UpdateTarget(105.25, 105.25, 1050, out var applyNow));
        Assert.True(applyNow);
        Assert.False(ctrl.IsThrottled);
        Assert.Equal(105.25, ctrl.LastAppliedOffset);

        // Fast drag: 60 rows in 50 ms = 120 rows/100ms (>= 25) -> switch to 100 ms throttled mode
        Assert.True(ctrl.UpdateTarget(165.75, 165.75, 1100, out var fastApplyNow));
        Assert.False(fastApplyNow);
        Assert.True(ctrl.IsThrottled);
        Assert.Equal(105.25, ctrl.LastAppliedOffset);

        // Timer tick pops exact pending offset (zero lossy rowCount round-trip)
        Assert.True(ctrl.TryTakePreviewOffset(out var previewOffset));
        Assert.Equal(165.75, previewOffset);
        Assert.False(ctrl.TryTakePreviewOffset(out _));

        // Slowing down briefly (< 180 ms hold) stays throttled (hysteresis)
        Assert.True(ctrl.UpdateTarget(168.0, 168.0, 1200, out var duringHold));
        Assert.False(duringHold);
        Assert.True(ctrl.IsThrottled);

        // Staying slow past 180 ms exits throttled mode and applies immediately
        Assert.False(ctrl.UpdateTarget(170.0, 170.0, 1300, out var afterHold));
        Assert.True(afterHold);
        Assert.False(ctrl.IsThrottled);
        Assert.Equal(170.0, ctrl.LastAppliedOffset);

        // End drag with no pending delta -> no extra snap
        Assert.False(ctrl.EndDrag(out var finalNoChange));
        Assert.Equal(170.0, finalNoChange);
        Assert.False(ctrl.IsDragging);
    }

    [Fact]
    public void Controller_ThresholdZero_AlwaysThrottles_AndEndDragSnapsToExactOffset()
    {
        var ctrl = new DeferredScrollPreviewController(speedThresholdRowsPer100Ms: 0);
        ctrl.BeginDrag(10.0, 10.0, 1000);
        Assert.True(ctrl.IsThrottled);
        Assert.True(ctrl.UpdateTarget(11.5, 11.5, 1050, out var applyNow));
        Assert.False(applyNow);

        ctrl.SetFinalOffset(49989.0);
        Assert.True(ctrl.EndDrag(out var finalOffset));
        Assert.Equal(49989.0, finalOffset);
        Assert.False(ctrl.IsDragging);
        Assert.False(ctrl.IsThrottled);

        ctrl.BeginDrag(5.0, 5.0, 2000);
        ctrl.Cancel();
        Assert.False(ctrl.IsDragging);
        Assert.False(ctrl.IsThrottled);
        Assert.False(ctrl.TryTakePreviewOffset(out _));
    }

    [Theory]
    [InlineData(-5, 0)]
    [InlineData(0, 0)]
    [InlineData(25, 25)]
    [InlineData(1000, 1000)]
    [InlineData(5000, 1000)]
    public void NormalizeThreshold_ClampsRange(int input, int expected)
    {
        Assert.Equal(expected, DeferredScrollPreviewController.NormalizeThreshold(input));
    }

    [Theory]
    [InlineData(0, 16)]
    [InlineData(10, 16)]
    [InlineData(16, 16)]
    [InlineData(100, 100)]
    [InlineData(1000, 1000)]
    [InlineData(5000, 1000)]
    public void NormalizeIntervalMs_ClampsRange(int input, int expected)
    {
        Assert.Equal(expected, DeferredScrollPreviewController.NormalizeIntervalMs(input));
        var ctrl = new DeferredScrollPreviewController(previewIntervalMs: input);
        Assert.Equal(expected, ctrl.PreviewIntervalMs);
        ctrl.PreviewIntervalMs = 250;
        Assert.Equal(250, ctrl.PreviewIntervalMs);
    }

    [Fact]
    public void EstimateDisplayRowIndex_IsReadOnlyAndClampsSafely()
    {
        Assert.Equal(0, DeferredScrollPreviewController.EstimateDisplayRowIndex(double.NaN, 1000, true, 32));
        Assert.Equal(0, DeferredScrollPreviewController.EstimateDisplayRowIndex(-10, 1000, true, 32));
        Assert.Equal(49989, DeferredScrollPreviewController.EstimateDisplayRowIndex(49989.4, 100000, true, 32));
        Assert.Equal(999, DeferredScrollPreviewController.EstimateDisplayRowIndex(5000, 1000, true, 32));
        Assert.Equal(10, DeferredScrollPreviewController.EstimateDisplayRowIndex(320, 1000, false, 32));
        Assert.Equal(0, DeferredScrollPreviewController.EstimateDisplayRowIndex(100, 0, true, 32));
    }

    [Fact]
    public void LibraryRow_RowIndicator_MatchesAllSixStates()
    {
        var standalone = new LibraryRow { IsGroup = false, IsGroupMember = false };
        Assert.Equal(LibraryRowIndicator.None, standalone.RowIndicator);

        var collapsedGroup = new LibraryRow { IsGroup = true, IsCollapsed = true };
        Assert.Equal(LibraryRowIndicator.Dot, collapsedGroup.RowIndicator);
        Assert.Equal(Visibility.Visible, collapsedGroup.RowHeaderDotVisibility);

        var expandedGroup = new LibraryRow { IsGroup = true, IsCollapsed = false };
        Assert.Equal(LibraryRowIndicator.BarTop, expandedGroup.RowIndicator);
        Assert.Equal(Visibility.Visible, expandedGroup.RowHeaderBarVisibility);

        var singleMember = new LibraryRow { IsGroupMember = true, IsGroupStart = true, IsGroupEnd = true };
        Assert.Equal(LibraryRowIndicator.BarSingle, singleMember.RowIndicator);

        var startMember = new LibraryRow { IsGroupMember = true, IsGroupStart = true, IsGroupEnd = false };
        Assert.Equal(LibraryRowIndicator.BarTop, startMember.RowIndicator);

        var midMember = new LibraryRow { IsGroupMember = true, IsGroupStart = false, IsGroupEnd = false };
        Assert.Equal(LibraryRowIndicator.BarMiddle, midMember.RowIndicator);

        var endMember = new LibraryRow { IsGroupMember = true, IsGroupStart = false, IsGroupEnd = true };
        Assert.Equal(LibraryRowIndicator.BarBottom, endMember.RowIndicator);
    }

    // ── F16/F6：HorizontalThumbDeferredScrollGuard ────────────────────────────

    [Fact]
    public void HorizontalThumbGuard_BeginsHorizontalDrag_DisablesDeferredAndRestoresPolicy()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var guard = new HorizontalThumbDeferredScrollGuard();
                Assert.False(guard.HasActiveDrag);
                Assert.False(guard.IsDragging(null));

                var grid = new Grid();
                ScrollViewer.SetIsDeferredScrollingEnabled(grid, true);
                var horizontal = new ScrollBar { Orientation = Orientation.Horizontal };
                var vertical = new ScrollBar { Orientation = Orientation.Vertical };
                var thumb = new Thumb();

                // 竖向滚动条 / 原始源不是 Thumb：拒绝且不进入拖拽态、不改延迟滚动开关
                Assert.False(guard.TryBeginDrag(grid, vertical, thumb));
                Assert.False(guard.TryBeginDrag(grid, horizontal, horizontal));
                Assert.False(guard.HasActiveDrag);
                Assert.True(ScrollViewer.GetIsDeferredScrollingEnabled(grid));

                // 横向滚动条 + Thumb：进入拖拽态并临时关闭延迟滚动
                Assert.True(guard.TryBeginDrag(grid, horizontal, thumb));
                Assert.True(guard.HasActiveDrag);
                Assert.True(guard.IsDragging(thumb));
                Assert.False(guard.IsDragging(horizontal));
                Assert.False(guard.IsDragging(new Thumb()));
                Assert.False(ScrollViewer.GetIsDeferredScrollingEnabled(grid));

                // 松手按策略恢复（true → 重新开启）且退出拖拽态
                guard.Restore(grid, deferredEnabledPolicy: true);
                Assert.False(guard.HasActiveDrag);
                Assert.False(guard.IsDragging(thumb));
                Assert.True(ScrollViewer.GetIsDeferredScrollingEnabled(grid));

                // 松手按策略恢复（false → 保持关闭）
                Assert.True(guard.TryBeginDrag(grid, horizontal, thumb));
                Assert.False(ScrollViewer.GetIsDeferredScrollingEnabled(grid));
                guard.Restore(grid, deferredEnabledPolicy: false);
                Assert.False(guard.HasActiveDrag);
                Assert.False(ScrollViewer.GetIsDeferredScrollingEnabled(grid));

                // 拖拽前本来就没开延迟滚动：Restore 不得反向覆盖策略
                var grid2 = new Grid();
                ScrollViewer.SetIsDeferredScrollingEnabled(grid2, false);
                Assert.True(guard.TryBeginDrag(grid2, horizontal, thumb));
                Assert.False(ScrollViewer.GetIsDeferredScrollingEnabled(grid2));
                guard.Restore(grid2, deferredEnabledPolicy: true);
                Assert.False(guard.HasActiveDrag);
                Assert.False(ScrollViewer.GetIsDeferredScrollingEnabled(grid2));
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }
}

[Collection("WpfUiSmoke")]
[Trait("Category", "Ui")]
public sealed class DeferredScrollPreviewUiTests
{
    [Fact]
    public void ScrollBarPreviewPopup_MeasuresTightLockedWidth_AndDisposesSafely()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                using var popup = new ScrollBarPreviewPopup();
                var sb = new ScrollBar { Orientation = Orientation.Vertical, Width = 14, Height = 200 };
                var thumb = new Thumb { Width = 14, Height = 40 };

                var wSmall = popup.LockWidthForTotalCount(null, 5);
                var wLarge = popup.LockWidthForTotalCount(null, 100000);
                Assert.True(wSmall >= ScrollBarPreviewPopup.MinBubbleWidth);
                Assert.True(wLarge >= wSmall);
                Assert.Equal(wLarge, popup.LockedWidth);

                // Detached controls must not throw InvalidOperationException
                popup.ShowOrUpdate(sb, thumb, "M · 500 / 1,000", "MyApp");
                Assert.Equal("M · 500 / 1,000", popup.PrimaryText);
                Assert.Equal("MyApp", popup.SecondaryText);
                Assert.False(popup.IsOpen);

                popup.Hide();
                Assert.False(popup.IsOpen);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        Assert.Null(failure);
    }
}

using System.Diagnostics;
using System.Windows.Threading;
using IdeviceGui.Views;
using Xunit;

namespace IdeviceGui.Tests;

[Trait("Category", "Ui")]
public sealed class PerfFrameProbeTests
{
    [Fact]
    public void ScheduleCore_SupersedesSameSlot_WritesOnceAndDetaches()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var frame = new DispatcherFrame();
                var recorded = new List<(string Category, string Fields)>();
                EventHandler? activeHandler = null;
                var detachCount = 0;

                void Subscribe(EventHandler h) => activeHandler = h;
                void Unsubscribe(EventHandler h)
                {
                    detachCount++;
                    if (ReferenceEquals(activeHandler, h))
                        activeHandler = null;
                }

                var olderTs = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
                var newerTs = Stopwatch.GetTimestamp();

                PerfFrameProbe.ScheduleCore(
                    dispatcher,
                    "test-slot",
                    "C11-SearchInput-E2E",
                    olderTs,
                    "rows=10",
                    (cat, fields) => recorded.Add((cat, fields)),
                    Subscribe,
                    Unsubscribe);

                // 连续触发同一 slot：只应保留最新一次
                PerfFrameProbe.ScheduleCore(
                    dispatcher,
                    "test-slot",
                    "C11-SearchInput-E2E",
                    newerTs,
                    "rows=20",
                    (cat, fields) => recorded.Add((cat, fields)),
                    Subscribe,
                    Unsubscribe);

                dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);

                Assert.NotNull(activeHandler);
                activeHandler!(null, EventArgs.Empty);

                Assert.Single(recorded);
                Assert.Equal("C11-SearchInput-E2E", recorded[0].Category);
                Assert.StartsWith("rows=20 e2e_us=", recorded[0].Fields, StringComparison.Ordinal);
                Assert.Null(activeHandler);
                Assert.Equal(1, detachCount);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                PerfFrameProbe.CancelAll();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new Exception("STA PerfFrameProbe test failed", failure);
    }

    [Fact]
    public void CancelAll_DetachesPendingHandler_AndPreventsWrite()
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                var dispatcher = Dispatcher.CurrentDispatcher;
                var frame = new DispatcherFrame();
                var recorded = new List<string>();
                EventHandler? captured = null;
                var detached = 0;

                PerfFrameProbe.ScheduleCore(
                    dispatcher,
                    "cancel-slot",
                    "C5-JumpScroll-E2E",
                    Stopwatch.GetTimestamp(),
                    "rowIndex=5",
                    (_, fields) => recorded.Add(fields),
                    h => captured = h,
                    _ => detached++);

                dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
                Dispatcher.PushFrame(frame);

                Assert.NotNull(captured);
                PerfFrameProbe.CancelAll(_ => detached++);
                captured!(null, EventArgs.Empty);

                Assert.Empty(recorded);
                Assert.True(detached >= 1);
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                PerfFrameProbe.CancelAll();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new Exception("STA PerfFrameProbe cancel test failed", failure);
    }
}

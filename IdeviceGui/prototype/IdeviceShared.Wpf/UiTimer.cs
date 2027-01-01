using System.Windows.Threading;

namespace IdeviceShared;

/// <summary>
/// Cancelable one-shot UI timer interface (allows manual test clocks without waiting on DispatcherTimer).
/// </summary>
public interface IUiTimer
{
    IDisposable ScheduleOnce(TimeSpan delay, Action action);
}

/// <summary>
/// Production WPF Dispatcher-backed one-shot UI timer (callback runs on the UI thread).
/// </summary>
public sealed class DispatcherUiTimer : IUiTimer
{
    public IDisposable ScheduleOnce(TimeSpan delay, Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = delay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            action();
        };
        timer.Start();
        return new Cancel(timer);
    }

    private sealed class Cancel : IDisposable
    {
        private readonly DispatcherTimer _timer;
        public Cancel(DispatcherTimer timer) => _timer = timer;
        public void Dispose() => _timer.Stop();
    }
}

using System.Windows.Threading;

namespace CyDownloadRefresh.ViewModels;

internal interface IUiTimer
{
    IDisposable ScheduleOnce(TimeSpan delay, Action action);
}

internal sealed class DispatcherUiTimer : IUiTimer
{
    public IDisposable ScheduleOnce(TimeSpan delay, Action action)
    {
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = delay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            action();
        };
        timer.Start();
        return new Cancel(timer);
    }

    private sealed class Cancel(DispatcherTimer timer) : IDisposable
    {
        public void Dispose() => timer.Stop();
    }
}

namespace IdeviceShared;

/// <summary>
/// 关于页/设置页更新状态同步协调器（纯 BCL，供 WPF 与 WinForms 共用）：
/// 提供窗口级单飞合并、默认 10 s 激活刷新节流与 <c>StateRevision</c> 单调不回退守卫。
/// </summary>
public sealed class AboutSyncCoordinator : IDisposable
{
    public static readonly TimeSpan DefaultThrottle = TimeSpan.FromSeconds(10);

    private readonly object _gate = new();
    private readonly long _throttleMs;
    private readonly Func<long> _tickProvider;

    private Task? _activeTask;
    private bool _hasStarted;
    private long _lastStartTickMs;
    private bool _hasRevision;
    private long _latestRevision;
    private volatile bool _disposed;

    public AboutSyncCoordinator(TimeSpan? throttle = null, Func<long>? tickProvider = null)
    {
        var effectiveThrottle = throttle ?? DefaultThrottle;
        _throttleMs = Math.Max(0, (long)effectiveThrottle.TotalMilliseconds);
        _tickProvider = tickProvider ?? (() => Environment.TickCount64);
    }

    public bool IsDisposed
    {
        get
        {
            lock (_gate)
                return _disposed;
        }
    }

    /// <summary>
    /// 使用初始快照种子化最新 <c>StateRevision</c>，防止窗口打开前的旧异步响应回退新状态。
    /// </summary>
    public void SeedRevision(long? stateRevision)
    {
        if (stateRevision is not long rev)
            return;

        lock (_gate)
        {
            if (_disposed)
                return;
            if (!_hasRevision || rev > _latestRevision)
            {
                _hasRevision = true;
                _latestRevision = rev;
            }
        }
    }

    /// <summary>
    /// 判断并记录本次返回的 <c>StateRevision</c>；若低于已接受版本则返回 <see langword="false"/> 丢弃过期响应。
    /// </summary>
    public bool TryAcceptRevision(long stateRevision)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;
            if (_hasRevision && stateRevision < _latestRevision)
                return false;
            _hasRevision = true;
            _latestRevision = stateRevision;
            return true;
        }
    }

    /// <summary>
    /// 检查并消耗一个节流窗口（供兼容旧版 <c>Activated</c> 节流判定调用）。
    /// </summary>
    public bool TryConsumeThrottleWindow(long? nowTickMs = null)
    {
        lock (_gate)
        {
            if (_disposed)
                return false;

            var now = nowTickMs ?? _tickProvider();
            if (_hasStarted && (now - _lastStartTickMs) < _throttleMs)
                return false;

            _hasStarted = true;
            _lastStartTickMs = now;
            return true;
        }
    }

    /// <summary>
    /// 在单飞 + 节流守卫下执行自动刷新：
    /// 若已有在途刷新则直接复用该任务（不重复发 IPC）；
    /// 若未忽略节流且距上次启动未满节流窗则立即返回完成任务。
    /// </summary>
    public Task RunRefreshAsync(Func<Task> operation, bool ignoreThrottle = false, long? nowTickMs = null)
    {
        ArgumentNullException.ThrowIfNull(operation);

        TaskCompletionSource ownerTcs;
        lock (_gate)
        {
            if (_disposed)
                return Task.CompletedTask;

            if (_activeTask is { IsCompleted: false } existing)
                return existing;

            var now = nowTickMs ?? _tickProvider();
            if (!ignoreThrottle && _hasStarted && (now - _lastStartTickMs) < _throttleMs)
                return Task.CompletedTask;

            _hasStarted = true;
            _lastStartTickMs = now;
            ownerTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _activeTask = ownerTcs.Task;
        }

        _ = ExecuteOwnerAsync(operation, ownerTcs);
        return ownerTcs.Task;
    }

    private async Task ExecuteOwnerAsync(Func<Task> operation, TaskCompletionSource tcs)
    {
        try
        {
            await operation().ConfigureAwait(false);
            tcs.TrySetResult();
        }
        catch (Exception ex)
        {
            tcs.TrySetException(ex);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_activeTask, tcs.Task))
                    _activeTask = null;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _activeTask = null;
        }
    }
}

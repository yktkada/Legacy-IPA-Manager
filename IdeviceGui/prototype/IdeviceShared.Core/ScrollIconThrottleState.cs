namespace IdeviceShared;

public enum ScrollIconTimerAction
{
    None,
    Stop,
    EnsureNormal,
    SwitchToBurst,
    EnsureBurst,
    DrainNow,
}

/// <summary>
/// 滚动期间图标加载节流状态机（供 <c>IdeviceGui</c> 与 <c>IdeviceIndex</c> 共用，零 UI 依赖）。
/// </summary>
public sealed class ScrollIconThrottleState
{
    public const long BurstWindowMs = 150;
    public const int BurstThreshold = 3;
    public const int NormalDebounceMs = 60;
    public const int BurstDebounceMs = 90;

    private long _burstWindowStartMs;
    private long _lastScrollMs;
    private int _burstCount;

    public bool IsThumbDragging { get; private set; }
    public bool IsFastBurst { get; private set; }
    public bool LoadIconsWhileDragging { get; set; } = true;
    public bool HighPerformanceScrolling { get; set; } = true;

    public bool ShouldDefer => IsThumbDragging ? !LoadIconsWhileDragging : (HighPerformanceScrolling && IsFastBurst);

    public ScrollIconTimerAction OnThumbDragStarted()
    {
        IsThumbDragging = true;
        IsFastBurst = false;
        _burstCount = 0;
        _burstWindowStartMs = 0;
        _lastScrollMs = 0;
        return LoadIconsWhileDragging ? ScrollIconTimerAction.None : ScrollIconTimerAction.Stop;
    }

    public ScrollIconTimerAction OnThumbDragCompleted()
    {
        IsThumbDragging = false;
        IsFastBurst = false;
        _burstCount = 0;
        _burstWindowStartMs = 0;
        _lastScrollMs = 0;
        return ScrollIconTimerAction.DrainNow;
    }

    public ScrollIconTimerAction OnScrollChanged(long nowMs)
    {
        if (IsThumbDragging)
        {
            return LoadIconsWhileDragging ? ScrollIconTimerAction.EnsureNormal : ScrollIconTimerAction.None;
        }

        if (!HighPerformanceScrolling)
        {
            IsFastBurst = false;
            _burstCount = 0;
            _burstWindowStartMs = 0;
            _lastScrollMs = 0;
            return ScrollIconTimerAction.EnsureNormal;
        }

        if (IsFastBurst)
        {
            if (_lastScrollMs != 0 && nowMs >= _lastScrollMs && nowMs - _lastScrollMs <= BurstWindowMs)
            {
                _lastScrollMs = nowMs;
                _burstWindowStartMs = nowMs;
                return ScrollIconTimerAction.EnsureBurst;
            }

            _burstWindowStartMs = nowMs;
            _lastScrollMs = nowMs;
            _burstCount = 1;
            IsFastBurst = false;
            return ScrollIconTimerAction.EnsureNormal;
        }

        if (_burstWindowStartMs == 0 || nowMs < _burstWindowStartMs || nowMs - _burstWindowStartMs > BurstWindowMs)
        {
            _burstWindowStartMs = nowMs;
            _lastScrollMs = nowMs;
            _burstCount = 1;
            return ScrollIconTimerAction.EnsureNormal;
        }

        _lastScrollMs = nowMs;
        _burstCount++;
        if (_burstCount >= BurstThreshold)
        {
            IsFastBurst = true;
            return ScrollIconTimerAction.SwitchToBurst;
        }

        return ScrollIconTimerAction.EnsureNormal;
    }

    public void OnTimerTick()
    {
        IsFastBurst = false;
        _burstCount = 0;
        _burstWindowStartMs = 0;
        _lastScrollMs = 0;
    }

    public void ResetPolicies(bool loadIconsWhileDragging, bool highPerformanceScrolling)
    {
        LoadIconsWhileDragging = loadIconsWhileDragging;
        HighPerformanceScrolling = highPerformanceScrolling;
        if (!highPerformanceScrolling)
        {
            IsFastBurst = false;
            _burstCount = 0;
            _burstWindowStartMs = 0;
            _lastScrollMs = 0;
        }
    }
}

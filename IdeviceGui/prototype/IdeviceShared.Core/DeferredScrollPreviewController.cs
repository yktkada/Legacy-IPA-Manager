namespace IdeviceShared;

/// <summary>
/// 延迟滚动拖动时的速度阈值 + 预览节流状态机（无 UI 依赖）：
/// - 始终以精确 <see cref="double"/> 垂直偏移（<c>ScrollBar.Value</c>）节流与落位，
///   杜绝 <c>fraction * (rowCount - 1)</c> 有损反算导致的停手滑块自行下滑偏移；
/// - 慢速拖动（速率 &lt; 阈值）实时刷新；高速拖动（速率 ≥ 阈值）切入按 <see cref="PreviewIntervalMs"/> ms 节流的预览，
///   带 <see cref="DefaultSlowdownHoldMs"/> ms 滞回避免在阈值边缘反复切换。
/// </summary>
public sealed class DeferredScrollPreviewController
{
    public const int DefaultPreviewIntervalMs = 100;
    public const int MinPreviewIntervalMs = 16;
    public const int MaxPreviewIntervalMs = 1000;
    public const int DefaultSpeedThresholdRowsPer100Ms = 25;
    public const int DefaultSlowdownHoldMs = 180;
    public const int MinSpeedThreshold = 0;
    public const int MaxSpeedThreshold = 1000;
    private const long MinSampleWindowMs = 10;
    private const double OffsetEpsilon = 0.001;

    private int _previewIntervalMs;
    private long _lastSampleMs;
    private double _lastSampleRow;
    private long _lastFastTickMs;

    public DeferredScrollPreviewController(
        int previewIntervalMs = DefaultPreviewIntervalMs,
        int speedThresholdRowsPer100Ms = DefaultSpeedThresholdRowsPer100Ms,
        int slowdownHoldMs = DefaultSlowdownHoldMs)
    {
        if (slowdownHoldMs < 0)
            throw new ArgumentOutOfRangeException(nameof(slowdownHoldMs));

        _previewIntervalMs = NormalizeIntervalMs(previewIntervalMs);
        SpeedThresholdRowsPer100Ms = NormalizeThreshold(speedThresholdRowsPer100Ms);
        SlowdownHoldMs = slowdownHoldMs;
    }

    public int PreviewIntervalMs
    {
        get => _previewIntervalMs;
        set => _previewIntervalMs = NormalizeIntervalMs(value);
    }
    public int SpeedThresholdRowsPer100Ms { get; set; }
    public int SlowdownHoldMs { get; }
    public bool IsDragging { get; private set; }
    public bool IsThrottled { get; private set; }
    public double PendingOffset { get; private set; }
    public double LastAppliedOffset { get; private set; }

    public static int NormalizeIntervalMs(int value)
        => Math.Clamp(value, MinPreviewIntervalMs, MaxPreviewIntervalMs);

    public static int NormalizeThreshold(int value)
        => Math.Clamp(value, MinSpeedThreshold, MaxSpeedThreshold);

    /// <summary>开始拖动滑块，记录精确起始偏移与估算行号。</summary>
    public void BeginDrag(double currentOffset, double currentRow, long nowMs = 0)
    {
        var safeOffset = SanitizeOffset(currentOffset);
        var safeRow = double.IsFinite(currentRow) ? Math.Max(0.0, currentRow) : 0.0;
        IsDragging = true;
        IsThrottled = SpeedThresholdRowsPer100Ms == 0;
        PendingOffset = safeOffset;
        LastAppliedOffset = safeOffset;
        _lastSampleMs = nowMs;
        _lastSampleRow = safeRow;
        _lastFastTickMs = IsThrottled ? nowMs : 0;
    }

    /// <summary>
    /// 更新拖动目标偏移；返回 <c>true</c> 表示应立即将 <see cref="PendingOffset"/> 应用到 <c>ScrollViewer</c>（慢拖实时），
    /// 返回 <c>false</c> 表示当前处于高速预览节流态或偏移未变化（由定时器接管）。
    /// </summary>
    public bool UpdateTarget(double offset, double estimatedRow, long nowMs, out bool applyImmediately)
    {
        applyImmediately = false;
        if (!IsDragging) return false;

        var safeOffset = SanitizeOffset(offset);
        var safeRow = double.IsFinite(estimatedRow) ? Math.Max(0.0, estimatedRow) : 0.0;
        PendingOffset = safeOffset;
        var hasDelta = Math.Abs(PendingOffset - LastAppliedOffset) > OffsetEpsilon;

        var threshold = NormalizeThreshold(SpeedThresholdRowsPer100Ms);
        if (threshold == 0)
        {
            IsThrottled = true;
            _lastFastTickMs = nowMs;
            _lastSampleMs = nowMs;
            _lastSampleRow = safeRow;
            return hasDelta;
        }

        // 采样窗口 ≥ 10 ms 再计算瞬时速率，避免高回报率鼠标 1 ms delta 除以极小 dt 虚高
        var dt = nowMs - _lastSampleMs;
        var sampled = false;
        var isFastSample = false;
        if (_lastSampleMs == 0 || dt < 0)
        {
            _lastSampleMs = nowMs;
            _lastSampleRow = safeRow;
        }
        else if (dt >= MinSampleWindowMs)
        {
            var rowsPer100Ms = Math.Abs(safeRow - _lastSampleRow) * 100.0 / dt;
            sampled = true;
            isFastSample = rowsPer100Ms >= threshold;
            _lastSampleMs = nowMs;
            _lastSampleRow = safeRow;
        }

        if (sampled)
        {
            if (isFastSample)
            {
                IsThrottled = true;
                _lastFastTickMs = nowMs;
            }
            else if (IsThrottled && nowMs - _lastFastTickMs >= SlowdownHoldMs)
            {
                IsThrottled = false;
            }
        }

        if (!IsThrottled)
        {
            if (hasDelta)
            {
                LastAppliedOffset = PendingOffset;
                applyImmediately = true;
            }
            return false;
        }

        return hasDelta;
    }

    /// <summary>仅更新待落位偏移（如松手瞬间重读最新 <c>sb.Value</c>）。</summary>
    public void SetFinalOffset(double offset)
    {
        if (!IsDragging) return;
        PendingOffset = SanitizeOffset(offset);
    }

    /// <summary>预览定时器回调：若拖动中且目标偏移不同于上次已应用值，取出并标记为已应用。</summary>
    public bool TryTakePreviewOffset(out double targetOffset)
    {
        if (!IsDragging || Math.Abs(PendingOffset - LastAppliedOffset) <= OffsetEpsilon)
        {
            targetOffset = LastAppliedOffset;
            return false;
        }

        LastAppliedOffset = PendingOffset;
        targetOffset = PendingOffset;
        return true;
    }

    /// <summary>结束拖动；若最终偏移尚未应用则返回 <c>true</c> 并输出精确目标偏移。</summary>
    public bool EndDrag(out double finalOffset)
    {
        finalOffset = PendingOffset;
        var needsFinalScroll = IsDragging && Math.Abs(PendingOffset - LastAppliedOffset) > OffsetEpsilon;
        IsDragging = false;
        IsThrottled = false;
        LastAppliedOffset = PendingOffset;
        _lastSampleMs = 0;
        _lastFastTickMs = 0;
        return needsFinalScroll;
    }

    /// <summary>取消/中断当前拖动状态。</summary>
    public void Cancel()
    {
        IsDragging = false;
        IsThrottled = false;
        PendingOffset = 0.0;
        LastAppliedOffset = 0.0;
        _lastSampleMs = 0;
        _lastSampleRow = 0.0;
        _lastFastTickMs = 0;
    }

    /// <summary>仅用于气泡显示的行索引估算（只读显示，严禁反写回 <c>ScrollToVerticalOffset</c>）。</summary>
    public static int EstimateDisplayRowIndex(
        double offset,
        int rowCount,
        bool isItemScroll,
        double rowHeight)
    {
        if (rowCount <= 0 || !double.IsFinite(offset) || offset <= 0) return 0;
        var raw = isItemScroll
            ? offset
            : offset / Math.Max(16.0, rowHeight);
        return Math.Clamp((int)Math.Floor(raw), 0, rowCount - 1);
    }

    private static double SanitizeOffset(double offset)
        => double.IsFinite(offset) ? Math.Max(0.0, offset) : 0.0;
}

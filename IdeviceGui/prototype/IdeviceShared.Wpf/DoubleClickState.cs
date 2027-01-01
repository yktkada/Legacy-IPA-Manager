namespace IdeviceShared;

/// <summary>
/// Unified 400 ms double-click detector (decoupled from OS MouseDoubleClick timing).
/// </summary>
public static class DoubleClickState
{
    public const int WindowMs = 400;

    public static bool IsSecondClick(long? lastClickMs, long nowMs)
        => lastClickMs is { } last && nowMs - last >= 0 && nowMs - last <= WindowMs;
}

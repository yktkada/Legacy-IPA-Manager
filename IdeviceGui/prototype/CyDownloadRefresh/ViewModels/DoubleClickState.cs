namespace CyDownloadRefresh.ViewModels;

internal static class DoubleClickState
{
    public const int WindowMs = 400;

    public static bool IsSecondClick(long? lastClickMs, long nowMs)
        => lastClickMs is { } last && nowMs - last >= 0 && nowMs - last <= WindowMs;
}

namespace IdeviceShared;

internal readonly record struct QueueProgressVisualState(
    bool HasProgress,
    bool IsIndeterminate,
    bool IsPaused,
    double Ratio);

/// <summary>
/// Shared queue row progress state resolver used by both IdeviceGui and IdeviceIndex.
/// </summary>
internal static class QueueProgressHelper
{
    public static QueueProgressVisualState Resolve(
        bool isActiveProgressStage,
        bool isPausedStage,
        double percent)
    {
        if (isActiveProgressStage)
        {
            if (percent <= 0d)
                return new QueueProgressVisualState(true, true, false, 0d);

            return new QueueProgressVisualState(
                true,
                false,
                false,
                Math.Clamp(percent / 100.0, 0.0, 1.0));
        }

        if (isPausedStage && percent > 0d && percent < 100d)
        {
            return new QueueProgressVisualState(
                true,
                false,
                true,
                Math.Clamp(percent / 100.0, 0.0, 1.0));
        }

        return default;
    }
}

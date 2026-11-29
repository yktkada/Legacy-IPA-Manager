using System.Windows.Media;
using IdeviceGui.Services;
using IdeviceGui.Views;

namespace IdeviceGui.ViewModels;

/// <summary>
/// 统一操作颜色状态（2026-11-06 用户定）：队列 / 资料库 / 设备应用 / 设备 Tab 共用。
/// 颜色只由 <see cref="OperationVisuals.Resolve(JobKind, QueueStatus)"/> 决定，界面不再各写一套。
/// </summary>
internal enum OperationVisual
{
    None = 0,
    InstallWaiting = 1,
    InstallActive = 2,
    UninstallWaiting = 3,
    UninstallActive = 4,
    Paused = 5,
    Succeeded = 6,
    Failed = 7,
}

/// <summary>操作状态 → 颜色 / 优先级。所有区域必须走这里。</summary>
internal static class OperationVisuals
{
    // 2026-11-06 用户确认的浅色色板 + 2026-11-26 深色模式配对色板。
    public static readonly SolidColorBrush InstallWaitingBrush = Frozen("#FFB4D2F0");
    public static readonly SolidColorBrush InstallActiveBrush = Frozen("#FF7FA9DC");
    public static readonly SolidColorBrush UninstallWaitingBrush = Frozen("#FFFFDD85");
    public static readonly SolidColorBrush UninstallActiveBrush = Frozen("#FFEDB93F");
    public static readonly SolidColorBrush PausedBrush = Frozen("#FFD0D0D0");
    public static readonly SolidColorBrush SucceededBrush = Frozen("#FFD9F2D9");
    public static readonly SolidColorBrush FailedBrush = Frozen("#FFFFD9D9");
    public static readonly SolidColorBrush NoOperationBrush = Frozen("#FFFFFFFF");

    private static readonly SolidColorBrush FluentInstallWaitingBrush = Frozen("#FFC8DCF0");
    private static readonly SolidColorBrush FluentInstallActiveBrush = Frozen("#FF9CBCE2");
    private static readonly SolidColorBrush FluentUninstallWaitingBrush = Frozen("#FFF5E1A4");
    private static readonly SolidColorBrush FluentUninstallActiveBrush = Frozen("#FFE6C167");
    private static readonly SolidColorBrush FluentPausedBrush = Frozen("#FFD8DBE2");
    private static readonly SolidColorBrush FluentSucceededBrush = Frozen("#FFDCEFE0");
    private static readonly SolidColorBrush FluentFailedBrush = Frozen("#FFF5DCDC");
    private static readonly SolidColorBrush FluentNoOperationBrush = Frozen("#FFF8F9FB");

    private static readonly SolidColorBrush DarkInstallWaitingBrush = Frozen("#FF2F4257");
    private static readonly SolidColorBrush DarkInstallActiveBrush = Frozen("#FF365370");
    private static readonly SolidColorBrush DarkUninstallWaitingBrush = Frozen("#FF4B422D");
    private static readonly SolidColorBrush DarkUninstallActiveBrush = Frozen("#FF5E5030");
    private static readonly SolidColorBrush DarkPausedBrush = Frozen("#FF3A3C42");
    private static readonly SolidColorBrush DarkSucceededBrush = Frozen("#FF2B4535");
    private static readonly SolidColorBrush DarkFailedBrush = Frozen("#FF523338");
    private static readonly SolidColorBrush DarkNoOperationBrush = Frozen("#FF30333A");

    public static OperationVisual Resolve(JobKind kind, QueueStatus status)
    {
        if (status == QueueStatus.Failed) return OperationVisual.Failed;
        if (status == QueueStatus.Done) return OperationVisual.Succeeded;
        if (status is QueueStatus.Paused or QueueStatus.NeedsConfirm or QueueStatus.Suspended) return OperationVisual.Paused;
        if (status == QueueStatus.Cancelled) return OperationVisual.None;

        var active = status is QueueStatus.Installing or QueueStatus.Uninstalling or QueueStatus.Readback;
        if (kind == JobKind.Uninstall)
            return active ? OperationVisual.UninstallActive : OperationVisual.UninstallWaiting;

        return active ? OperationVisual.InstallActive : OperationVisual.InstallWaiting;
    }

    public static SolidColorBrush ToBrush(this OperationVisual visual)
    {
        var dark = AppTheme.IsDarkMode;
        var fluent = AppTheme.IsFluent;
        return visual switch
        {
            OperationVisual.InstallWaiting => dark ? DarkInstallWaitingBrush : (fluent ? FluentInstallWaitingBrush : InstallWaitingBrush),
            OperationVisual.InstallActive => dark ? DarkInstallActiveBrush : (fluent ? FluentInstallActiveBrush : InstallActiveBrush),
            OperationVisual.UninstallWaiting => dark ? DarkUninstallWaitingBrush : (fluent ? FluentUninstallWaitingBrush : UninstallWaitingBrush),
            OperationVisual.UninstallActive => dark ? DarkUninstallActiveBrush : (fluent ? FluentUninstallActiveBrush : UninstallActiveBrush),
            OperationVisual.Paused => dark ? DarkPausedBrush : (fluent ? FluentPausedBrush : PausedBrush),
            OperationVisual.Succeeded => dark ? DarkSucceededBrush : (fluent ? FluentSucceededBrush : SucceededBrush),
            OperationVisual.Failed => dark ? DarkFailedBrush : (fluent ? FluentFailedBrush : FailedBrush),
            _ => dark ? DarkNoOperationBrush : (fluent ? FluentNoOperationBrush : NoOperationBrush),
        };
    }

    /// <summary>聚合优先级：失败 &gt; 卸载中 &gt; 安装中 &gt; 暂停 &gt; 卸载等待 &gt; 安装等待 &gt; 成功 &gt; 无。</summary>
    public static int Priority(OperationVisual visual) => visual switch
    {
        OperationVisual.Failed => 7,
        OperationVisual.UninstallActive => 6,
        OperationVisual.InstallActive => 5,
        OperationVisual.Paused => 4,
        OperationVisual.UninstallWaiting => 3,
        OperationVisual.InstallWaiting => 2,
        OperationVisual.Succeeded => 1,
        _ => 0,
    };

    public static OperationVisual Max(IEnumerable<OperationVisual> visuals)
    {
        var best = OperationVisual.None;
        foreach (var visual in visuals)
            if (Priority(visual) > Priority(best))
                best = visual;
        return best;
    }

    public static bool IsActive(OperationVisual visual)
        => visual is OperationVisual.InstallActive or OperationVisual.UninstallActive;

    private static SolidColorBrush Frozen(string hex)
    {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        brush.Freeze();
        return brush;
    }
}

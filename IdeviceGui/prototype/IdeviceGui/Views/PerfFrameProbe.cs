using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Threading;
using IdeviceGui.Services;

namespace IdeviceGui.Views;

/// <summary>
/// 端到端帧呈现性能探针（仅 <c>IDEVICEGUI_PERF=1</c> 开启，默认零订阅、零开销）。
/// <para>
/// 既有 <c>C*</c> / <c>B*</c> 埋点大多停表在属性/集合修改或后台解码返回处，反映的是内环 CPU/DB 耗时；
/// 本探针通过 <see cref="DispatcherPriority.Loaded"/>（等待本轮绑定与布局提交）+
/// 一次 <see cref="CompositionTarget.Rendering"/>（下一帧开始合成/提交）记录真正的「输入/点击 → 画面上屏」外环耗时（<c>e2e_us</c>）。
/// </para>
/// </summary>
internal static class PerfFrameProbe
{
    private sealed class PendingSlot
    {
        public int Generation;
        public EventHandler? RenderingHandler;
    }

    private static readonly object Gate = new();
    private static readonly Dictionary<string, PendingSlot> Slots = new(StringComparer.Ordinal);

    public static void MeasureToNextFrame(
        Dispatcher dispatcher,
        string slotKey,
        string category,
        long startTimestamp,
        string extraFields = "")
    {
        if (!PerfProbeLog.IsEnabled) return;
        ScheduleCore(
            dispatcher,
            slotKey,
            category,
            startTimestamp,
            extraFields,
            PerfProbeLog.WritePhase);
    }

    /// <summary>
    /// 调度一次「Loaded → 单次 CompositionTarget.Rendering」停表回调。
    /// 同一 <paramref name="slotKey"/> 连续触发时递增代际并移除旧回调，避免快速打字/滚动导致回调泄漏或旧帧串扰。
    /// </summary>
    internal static void ScheduleCore(
        Dispatcher dispatcher,
        string slotKey,
        string category,
        long startTimestamp,
        string extraFields,
        Action<string, string> write,
        Action<EventHandler>? subscribeRendering = null,
        Action<EventHandler>? unsubscribeRendering = null)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentException.ThrowIfNullOrWhiteSpace(slotKey);
        ArgumentException.ThrowIfNullOrWhiteSpace(category);
        ArgumentNullException.ThrowIfNull(write);

        if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished || startTimestamp <= 0)
            return;

        var subscribe = subscribeRendering ?? (static h => CompositionTarget.Rendering += h);
        var unsubscribe = unsubscribeRendering ?? (static h => CompositionTarget.Rendering -= h);

        int generation;
        EventHandler? previousHandler;
        PendingSlot slot;
        lock (Gate)
        {
            if (!Slots.TryGetValue(slotKey, out slot!))
            {
                slot = new PendingSlot();
                Slots[slotKey] = slot;
            }

            generation = ++slot.Generation;
            previousHandler = slot.RenderingHandler;
            slot.RenderingHandler = null;
        }

        if (previousHandler is not null)
            SafeDetach(unsubscribe, previousHandler);

        dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (dispatcher.HasShutdownStarted || dispatcher.HasShutdownFinished) return;

            lock (Gate)
            {
                if (slot.Generation != generation) return;
            }

            EventHandler? handler = null;
            handler = (_, _) =>
            {
                var shouldWrite = false;
                lock (Gate)
                {
                    if (slot.Generation == generation && ReferenceEquals(slot.RenderingHandler, handler))
                    {
                        slot.RenderingHandler = null;
                        shouldWrite = true;
                    }
                }

                SafeDetach(unsubscribe, handler!);
                if (!shouldWrite) return;

                var e2eUs = PerfProbeLog.ElapsedUs(startTimestamp, Stopwatch.GetTimestamp());
                var prefix = string.IsNullOrWhiteSpace(extraFields)
                    ? ""
                    : extraFields.TrimEnd() + " ";
                write(category, $"{prefix}e2e_us={e2eUs}");
            };

            lock (Gate)
            {
                if (slot.Generation != generation) return;
                slot.RenderingHandler = handler;
            }

            subscribe(handler);
        }));
    }

    /// <summary>关窗时清理所有未触发的帧呈现探针订阅，防止泄漏。</summary>
    internal static void CancelAll(Action<EventHandler>? unsubscribeRendering = null)
    {
        var unsubscribe = unsubscribeRendering ?? (static h => CompositionTarget.Rendering -= h);
        List<EventHandler> toDetach = [];
        lock (Gate)
        {
            foreach (var slot in Slots.Values)
            {
                slot.Generation++;
                if (slot.RenderingHandler is { } handler)
                {
                    toDetach.Add(handler);
                    slot.RenderingHandler = null;
                }
            }
            Slots.Clear();
        }

        foreach (var handler in toDetach)
            SafeDetach(unsubscribe, handler);
    }

    private static void SafeDetach(Action<EventHandler> unsubscribe, EventHandler handler)
    {
        try
        {
            unsubscribe(handler);
        }
        catch
        {
            // 关闭/测试替身清理路径不抛异常
        }
    }
}

using System.Collections.Concurrent;

namespace IdeviceGui.Services;

/// <summary>
/// 每台设备一把跨服务操作闸（P2-A3）：AFC2 备份/恢复/提取 与 安装/卸载设备队列共用，
/// 保证同一 UDID 任一时刻只被一类重型操作占用；设备之间互不阻塞（硬约束 #3，无全局锁）。
/// </summary>
internal sealed class DeviceOperationGate
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    /// <summary>取该设备的操作闸（懒创建；同 UDID 始终返回同一实例）。</summary>
    public SemaphoreSlim For(string udid) => _gates.GetOrAdd(udid, static _ => new SemaphoreSlim(1, 1));
}
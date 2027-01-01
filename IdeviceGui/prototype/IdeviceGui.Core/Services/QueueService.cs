using System.Collections.Concurrent;
using System.IO;
using IdeviceGui.Core;

namespace IdeviceGui.Services;

// ─────────────────────────────────────────────────────────────────────────────
// 队列事件：QueueService 在后台线程产生，经 IProgress<T> 投递到 UI 线程。
// UI 侧按 JobId 找 JobViewModel 原地改属性（不重建集合，01 §5 / §6.2）。
// ─────────────────────────────────────────────────────────────────────────────

internal abstract record QueueEvent(string Udid);

internal sealed record JobStatusEvent(
    string Udid,
    Guid JobId,
    QueueStatus Status,
    string? Note,
    string? BundleId = null,
    JobKind? Kind = null)
    : QueueEvent(Udid);

internal sealed record JobProgressEvent(string Udid, Guid JobId, double Percent)
    : QueueEvent(Udid);

/// <summary>
/// 安装段进度（2026-11-03 用户定）：解析 CLI 的 `Install: <阶段> (NN%)` 行，0–100。
/// 与 <see cref="JobProgressEvent"/>（传输段 `Transfer: x%`）分开，界面分别显示 `[上传中 NN%]` / `[安装中 NN%]`。
/// </summary>
internal sealed record JobInstallProgressEvent(string Udid, Guid JobId, double Percent)
    : QueueEvent(Udid);

internal sealed record DeviceRunStateEvent(string Udid, QueueRunState State, string? Note)
    : QueueEvent(Udid);

/// <summary>回读结果快照：设备上已安装的 App（BundleId + 版本）。M4 的已安装列与卸载入口读它。</summary>
internal sealed record InstalledAppsEvent(string Udid, IReadOnlyList<InstalledApp> Apps)
    : QueueEvent(Udid);

/// <summary>队列新增/移除（2026-11-07 自动再入队：删旧行、加新行）。</summary>
internal sealed record JobAddedEvent(string Udid, QueueItem Item) : QueueEvent(Udid);
internal sealed record JobRemovedEvent(string Udid, Guid JobId) : QueueEvent(Udid);

/// <summary>队列项的领域对象。不含 INotifyPropertyChanged——界面用 JobViewModel 镜像，两者靠 Id 对应。</summary>
internal sealed class QueueItem
{
    public Guid Id { get; } = Guid.NewGuid();
    public required string Udid { get; init; }
    public required JobKind Kind { get; set; }   // 2026-11-02：同 bundle 复用一行，Kind 会从 Install 切成 Uninstall
    public required string BundleId { get; init; }

    /// <summary>Kind=Install 时必填；Uninstall 时为空。</summary>
    public string? FilePath { get; set; }   // 2026-11-02：同 bundle 复用一行，卸载时清空/切换

    /// <summary>资料库身份的占位：B1 用文件路径，M2 建表后换成 Packages.Id。</summary>
    public string? PackageKey { get; set; }

    /// <summary>IPA 侧版本，用于回读后比对"装的是不是这个版本"；未知为空。</summary>
    public string? PackageVersion { get; set; }

    /// <summary>
    /// IPA 要求的最低 iOS（`MinimumOSVersion`，docs/04）。**任务开始前**用它和设备版本比对：
    /// 不满足直接判失败、不进入上传（2026-10-31 用户要求：不能等传完才报"版本太低"）。null = 未知，不拦。
    /// </summary>
    public string? PackageMinOs { get; set; }

    /// <summary>入队时的资料库 App 显示名（不是文件名）；卸载任务尽量带设备应用名。</summary>
    public string? PackageDisplayName { get; set; }

    /// <summary>入队时的 IPA 来源/设备族显示文案；卸载任务为 null。</summary>
    public string? PackageOriginText { get; set; }
    public string? PackageDeviceFamilyText { get; set; }

    /// <summary>用户明确要求强制安装：跳过最低 iOS 与空间检查（2026-11-08 用户定）。</summary>
    public bool ForceInstall { get; set; }

    /// <summary>
    /// 预计解压体积：`.app` 未压缩总量（M3 深解析的 `AppSize`，docs/07 §3.4）。
    /// null / 0 = 未知（包没深解析成功）→ 空间检查按压缩包 ×2 保守估算并记警告。
    /// </summary>
    public long? ExpectedUncompressedBytes { get; set; }

    public int OrderIndex { get; set; }
    public QueueStatus Status { get; set; } = QueueStatus.Pending;
    public string? Note { get; set; }

    /// <summary>单任务取消源（M4-e1）：只取消这一条，与设备级暂停（PumpHandle.Cts）区分开。</summary>
    public CancellationTokenSource? ItemCts { get; set; }

    /// <summary>安装中取消：装完后自动卸载（2026-11-01 用户定）。</summary>
    public bool CancelAfterInstall { get; set; }

    /// <summary>是否还处于上传阶段（看到 <c>Installing '…'</c> 后置 false；只有上传阶段能中止）。每次运行开始时重置。</summary>
    public bool Uploading { get; set; } = true;

    /// <summary>取消请求是否发生在上传阶段（用于与 MarkInstallStarted 竞态时留痕）。</summary>
    public bool CancelRequestedDuringUpload { get; set; }

    /// <summary>本次运行是否已出现 <c>Installing</c> 行进入安装段（即使此前已请求取消上传，用于防止误判）。</summary>
    public bool InstallPhaseEntered { get; set; }

    /// <summary>
    /// 安装段进度 0–100（2026-11-03 用户定）：从 CLI 的 `Install: <阶段> (NN%)` 行解析；
    /// 传输阶段为 0。每次运行开始时重置。
    /// </summary>
    public double InstallPercent { get; set; }

    /// <summary>
    /// 入队时该 App 是否已在设备上（null = 未知）。
    /// 覆盖安装取消时**不能自动卸载**——否则会把用户原有的 App（及其被覆盖的数据）一起删掉（审查 P1-2 选项 A）。
    /// </summary>
    public bool? HadInstalledBefore { get; set; }

    /// <summary>
    /// 峰值占用（2026-11-01 实测口径）：压缩包大小 + 解压后 `.app` 占用。
    /// 安装时压缩包（/PublicStaging）与已解压内容会同时存在，峰值 ≈ 两者之和（iPhone 5 / DOOM 实测 173.68 MB）。
    /// 解压体积未知时按压缩包 ×2 估算（2026-11-07）。用于空间检查（+10 MB 余量）与队列排序（降序）。
    /// </summary>
    public long PeakBytes { get; set; }
    /// <summary>
    /// 安装完成后的最终设备占用：优先用已解析的 `.app` 解压体积；未知时退回峰值（保守）。
    /// 队列串行执行，前序任务只需要最终占用；只有当前执行的包才需要完整的 <see cref="PeakBytes"/>。
    /// </summary>
    public long FinalBytes { get; set; }

    public double Percent { get; set; }

    /// <summary>
    /// 该条目曾被中断过（设备离线 / 不可达 / 用户点暂停）。
    /// 恢复执行前要先回读确认"是不是其实已经装好了"，已装且版本一致就不重装（07 §3.5，避免覆盖清数据）。
    /// </summary>
    public bool WasInterrupted { get; set; }

    /// <summary>因设备断开而被批量挂起（2026-11-07）；联机稳定后只恢复这一类，用户手动挂起不动。</summary>
    public bool SuspendedByDisconnect { get; set; }

    /// <summary>自动再入队次数（2026-11-07）：1 = 原始任务；2 = 第二次尝试，依此类推。</summary>
    public int AutoRetryCount { get; set; }

    /// <summary>已确认 App 在设备上但版本不符：禁止自动重装（2026-11-07 审查 P1，防覆盖清数据）。</summary>
    public bool AutoRetrySuppressed { get; set; }

    /// <summary>卸载预检确认设备上未安装该 App（用于与自动卸载结果解耦，不匹配本地化文案）。</summary>
    internal bool TargetNotInstalledOnDevice { get; set; }
}

/// <summary>入队的处置结果（P1-3：让调用方能区分"新增 / 重置 / 正在跑"）。</summary>
internal enum EnqueueDisposition
{
    /// <summary>
    /// 队列里已有同一个包、但**是另一类任务**（安装 ↔ 卸载），且那条任务还没结束。
    /// 2026-11-03 审查 B2 修复：**不再静默改写 Kind / 清空路径**，由调用方提示"先处理现有任务"。
    /// </summary>
    KindConflict,

    /// <summary>队列里本来没有，新增了一条。</summary>
    Added,

    /// <summary>已有可重置的旧条目：状态复位成待执行并排到队尾。</summary>
    Reset,

    /// <summary>已有条目正在执行：本次不重置（不改状态、不挪队列），调用方应提示"已在处理中"。</summary>
    AlreadyRunning,
}

/// <summary>入队结果：条目本体 + 处置 + 处置时看到的当前状态（日志/提示用）。</summary>
internal readonly record struct EnqueueResult(QueueItem Item, EnqueueDisposition Disposition, QueueStatus CurrentStatus);

/// <summary>状态分类：哪些状态算"在飞"（不能被重新入队重置）。</summary>
internal static class QueueStatusKinds
{
    /// <summary>
    /// 在飞 = 泵正在为这条目的干活。新增状态时必须在这里表态（switch 带 default 抛异常，编译不会漏）。
    /// </summary>
    public static bool IsInFlight(this QueueStatus status) => status switch
    {
        QueueStatus.VerifyDevice
            or QueueStatus.Precheck
            or QueueStatus.Cleaning
            or QueueStatus.SpaceCheck
            or QueueStatus.Installing
            or QueueStatus.Uninstalling
            or QueueStatus.Readback => true,

        QueueStatus.Pending
            or QueueStatus.Suspended
            or QueueStatus.Done
            or QueueStatus.Failed
            or QueueStatus.Paused
            or QueueStatus.Cancelled
            or QueueStatus.NeedsConfirm => false,

        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "新增的队列状态未声明（QueueStatusKinds.IsInFlight）"),
    };

    /// <summary>
    /// 能否「取消选中」（2026-11-03 T1 收口）：**与 <see cref="QueueService.Cancel"/> 的 switch 完全一致**。
    /// 注意两处不是纯状态判定：
    /// <list type="bullet">
    /// <item>运行段（Installing / Uninstalling / Readback）只有**安装任务**能取消（装完自动卸载）；卸载任务不可取消；</item>
    /// <item>Paused / NeedsConfirm 不可取消（要取消就先继续；这是设计，不是漏项——见 docs/07 §3.1.1）。</item>
    /// </list>
    /// </summary>
    public static bool IsCancellable(this QueueStatus status, JobKind kind) => status switch
    {
        QueueStatus.Pending
            or QueueStatus.Suspended
            or QueueStatus.VerifyDevice
            or QueueStatus.Precheck
            or QueueStatus.Cleaning
            or QueueStatus.SpaceCheck => true,

        QueueStatus.Installing
            or QueueStatus.Uninstalling
            or QueueStatus.Readback => kind == JobKind.Install,

        QueueStatus.Paused
            or QueueStatus.NeedsConfirm
            or QueueStatus.Done
            or QueueStatus.Failed
            or QueueStatus.Cancelled => false,

        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "新增的队列状态未声明（QueueStatusKinds.IsCancellable）"),
    };

    /// <summary>资料库"黄"= 该包还在当前设备队列里（Pending / 在飞 / Paused / NeedsConfirm）。
    /// 等价于 `!IsFinished()`：Failed 也属已结束，不染黄。</summary>
    public static bool IsQueuedMarker(this QueueStatus status) => !status.IsFinished();

    /// <summary>能否重试/继续（与 JobViewModel.CanRetry 同口径）：Failed / Paused / NeedsConfirm。</summary>
    public static bool IsRetryable(this QueueStatus status) => status switch
    {
        QueueStatus.Failed
            or QueueStatus.Paused
            or QueueStatus.NeedsConfirm => true,

        QueueStatus.Pending
            or QueueStatus.Suspended
            or QueueStatus.VerifyDevice
            or QueueStatus.Precheck
            or QueueStatus.Cleaning
            or QueueStatus.SpaceCheck
            or QueueStatus.Installing
            or QueueStatus.Uninstalling
            or QueueStatus.Readback
            or QueueStatus.Done
            or QueueStatus.Cancelled => false,

        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "新增的队列状态未声明（QueueStatusKinds.IsRetryable）"),
    };

    /// <summary>
    /// 已结束 = 泵不会再执行、可以被「刷新」清掉（Done / Failed / Cancelled）。
    /// 2026-11-02：界面「清空已结束」与服务端队列清理**共用这一个判定**（新增状态必须在这里表态）。
    /// </summary>
    public static bool IsFinished(this QueueStatus status) => status switch
    {
        QueueStatus.Done
            or QueueStatus.Failed
            or QueueStatus.Cancelled => true,

        QueueStatus.Pending
            or QueueStatus.Suspended
            or QueueStatus.VerifyDevice
            or QueueStatus.Precheck
            or QueueStatus.Cleaning
            or QueueStatus.SpaceCheck
            or QueueStatus.Installing
            or QueueStatus.Uninstalling
            or QueueStatus.Readback
            or QueueStatus.Paused
            or QueueStatus.NeedsConfirm => false,

        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "新增的队列状态未声明（QueueStatusKinds.IsFinished）"),
    };
}

/// <summary>
/// 每台设备一条独立队列、一个独立的泵循环（07 §3.1 / §3.8）。
/// 设备之间不共享可变状态、不设全局锁；单设备异常不冒泡到 UI。
/// 本类方法可在任意线程调用；对外只通过 IProgress&lt;QueueEvent&gt; 回报。
/// </summary>
internal sealed class QueueService
{
    private const int InstallIdleTimeoutSeconds = 180;
    private const int MediumInstallIdleTimeoutSeconds = 300;
    private const int LargeInstallIdleTimeoutSeconds = 600;
    private const long MediumInstallSizeBytes = 500L * 1024 * 1024;
    private const long LargeInstallSizeBytes = 1536L * 1024 * 1024;

    /// <summary>按包体积（优先解压体积，缺失时退回 IPA 文件大小）动态决定安装无输出超时秒数。</summary>
    internal static int ComputeInstallIdleTimeoutSeconds(long? expectedUncompressedBytes, string? filePath = null)
    {
        var sizeBytes = expectedUncompressedBytes.GetValueOrDefault();
        if (sizeBytes <= 0 && !string.IsNullOrWhiteSpace(filePath))
        {
            try
            {
                if (File.Exists(filePath))
                    sizeBytes = new FileInfo(filePath).Length;
            }
            catch
            {
                // best-effort size fallback
            }
        }

        if (sizeBytes > LargeInstallSizeBytes) return LargeInstallIdleTimeoutSeconds;
        if (sizeBytes >= MediumInstallSizeBytes) return MediumInstallIdleTimeoutSeconds;
        return InstallIdleTimeoutSeconds;
    }

    /// <summary>空间检查余量（2026-11-01 用户定：按峰值占用 + 10 MB 判断）。</summary>
    private const long SpaceMarginBytes = 10L * 1024 * 1024;

    private readonly ICliRunner _cli;
    private readonly IAfcHelper _afc;
    private readonly IReadbackService? _readback;   // B3 接入；为 null 时跳过 Readback 阶段
    private readonly IProgress<QueueEvent> _events;
    private readonly IProgress<LogLine> _log;

    private readonly ConcurrentDictionary<string, List<QueueItem>> _queues = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, PumpHandle> _pumps = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DeviceIdentity> _identities = new(StringComparer.Ordinal);
    // P2-A3：与 AppBackupService 共用的每 UDID 操作闸（备份/恢复/提取 vs 安装/卸载队列 双向互斥）
    private readonly DeviceOperationGate _deviceGate;

    /// <summary>
    /// 每个 UDID 一把**自己的**锁，只保护该设备的队列 List。
    /// 这里刻意不用单一全局锁：设备之间必须互不阻塞（硬约束 #3、07 §3.8）。
    /// 锁内只做内存操作，不放 await / IO / 子进程。
    /// </summary>
    private readonly ConcurrentDictionary<string, object> _queueLocks = new(StringComparer.Ordinal);

    /// <summary>
    /// "继续"请求暂存：用户点继续时若该设备的旧泵还在收尾（取消展开中），
    /// 把请求挂在这里，由旧泵的 finally 负责把 Paused 条目重新入队并重启泵。
    /// </summary>
    private readonly ConcurrentDictionary<string, byte> _resumeRequests = new(StringComparer.Ordinal);

    private volatile bool _shuttingDown;
    private long _version;
    private long _reorderPendingCallCount;
    private readonly ConcurrentDictionary<string, byte> _suspended = new(StringComparer.Ordinal);

    /// <summary>失败后最多尝试次数（设置键 Queue.AutoRetryAttempts；默认 2，最低 2）。</summary>
    public int AutoRetryAttempts { get; set; } = 2;

    /// <summary>P2-A3：设备被备份/恢复/提取占用时，泵轮询等待操作闸归还的间隔（生产 150 ms；测试可设短）。</summary>
    internal TimeSpan BackupWaitPollInterval { get; set; } = TimeSpan.FromMilliseconds(150);

    /// <summary>回读重试间隔（生产 1 s；测试可设 0）。</summary>
    internal TimeSpan ReadbackRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    private const int ReadbackAttempts = 3;

    /// <summary>
    /// 队列实质版本（2026-11-07）：入队 / 状态变化 / 删除 / 恢复排队时递增；进度百分比变化不递增。
    /// 空间预演日志用它 + 装不下任务集合去重。
    /// </summary>
    public long Version => Interlocked.Read(ref _version);

    /// <summary>P2-ENQ-1：<c>ReorderPending</c> 累计执行次数（只增计数，供单测断言批量化后不再 O(B) 次全量排序）。</summary>
    internal long ReorderPendingCallCount => Interlocked.Read(ref _reorderPendingCallCount);

    /// <summary>关闭时泵是否超时未退出；为 true 时调用方不要再 Dispose 库（体检报告 P1-5）。</summary>
    public bool ShutdownIncomplete { get; private set; }

    private object GateFor(string udid) => _queueLocks.GetOrAdd(udid, _ => new object());

    /// <summary>
    /// 峰值占用 = 压缩包 + 解压后（解压未知则按压缩包 ×2）；未提供压缩包体积时峰值给 0（待后台泵补算，
    /// 避免只用解压体积低估峰值，B-2）。
    /// 最终占用优先用解压体积；解压未知时在已知压缩包体积下退回峰值，否则给 0。
    /// <para>
    /// P2-A2：入队路径（UI 线程）**禁止同步磁盘 IO**——只使用调用方传入的已有大小（资料库行/包记录），
    /// 缺失时按 0 处理；真正的磁盘回退探测只在后台泵（空间检查/超时预估）里做。
    /// </para>
    /// </summary>
    private static (long Peak, long Final) ComputeSizes(long? fileSizeBytes, long? expectedUncompressedBytes)
    {
        var compressed = fileSizeBytes is > 0 ? fileSizeBytes.Value : 0;
        var final = expectedUncompressedBytes is > 0 ? expectedUncompressedBytes.Value : 0;
        if (compressed <= 0)
            return (0, final);

        var peak = QueueSpaceProjectionCalculator.PeakBytes(compressed, expectedUncompressedBytes);
        return (peak, final > 0 ? final : peak);
    }

    /// <summary>
    /// 待执行区重排（2026-11-06 用户定）：**卸载优先**，同类按临时占用（PeakBytes）降序，缺峰值时再按 FinalBytes 降序，同占用保持原先后。
    /// 只动 <see cref="QueueStatus.Pending"/>；运行中/已完成/已取消不动。
    /// </summary>
    private void ReorderPending(List<QueueItem> list)
    {
        Interlocked.Increment(ref _reorderPendingCallCount);
        var pending = list
            .Where(x => x.Status == QueueStatus.Pending)
            .OrderByDescending(x => x.Kind == JobKind.Uninstall)
            .ThenByDescending(x => x.PeakBytes)
            .ThenByDescending(x => x.FinalBytes)
            .ThenBy(x => x.OrderIndex)
            .ToList();

        for (var i = 0; i < pending.Count; i++) pending[i].OrderIndex = i;
    }

    /// <summary>下一个排队序号：同一设备内递增，排除指定条目（upsert 重排时用）。</summary>
    private static int NextOrderIndex(List<QueueItem> list, QueueItem? except = null)
    {
        var max = -1;
        foreach (var item in list)
        {
            if (ReferenceEquals(item, except)) continue;
            if (item.OrderIndex > max) max = item.OrderIndex;
        }
        return max + 1;
    }

    private sealed class PumpHandle
    {
        public CancellationTokenSource Cts { get; init; } = new();
        public Task? Loop { get; set; }
    }

    private readonly record struct DeviceIdentity(string ProductType, string Version, string? Name);

    public QueueService(
        ICliRunner cli,
        IAfcHelper afc,
        IReadbackService? readback,
        IProgress<QueueEvent> events,
        IProgress<LogLine> log,
        DeviceOperationGate? deviceOperationGate = null)
    {
        _cli = cli;
        _afc = afc;
        _readback = readback;
        _events = events;
        _log = log;
        _deviceGate = deviceOperationGate ?? new DeviceOperationGate();
    }

    /// <summary>P2-A3：等待该设备的备份/恢复/提取占用释放后再执行队列任务（取消时抛 OperationCanceledException）。</summary>
    private async Task WaitForDeviceOperationGateAsync(string udid, CancellationToken ct)
    {
        var gate = _deviceGate.For(udid);
        if (gate.Wait(0)) return;

        LogDetail(udid, "设备正在执行备份/恢复/提取，队列等待其完成后再开始安装/卸载");
        RaiseRunState(udid, QueueRunState.Running, CoreText.Queue_Note_WaitingForBackup);
        while (!gate.Wait(0))
            await Task.Delay(BackupWaitPollInterval, ct).ConfigureAwait(false);

        // R1 P3-4：已持闸后任何日志/事件回调抛异常都必须立即归还闸门再抛出，避免该 UDID 闸门永久泄漏
        try
        {
            LogDetail(udid, "备份/恢复/提取已完成，队列继续执行");
            RaiseRunState(udid, QueueRunState.Running, null);
        }
        catch
        {
            ReleaseDeviceOperationGate(udid);
            throw;
        }
    }

    /// <summary>P2-A3：归还本轮任务持有的设备操作闸。</summary>
    private void ReleaseDeviceOperationGate(string udid)
    {
        try
        {
            _deviceGate.For(udid).Release();
        }
        catch (SemaphoreFullException)
        {
            // 防御：重复归还不得让泵异常退出（正常路径不会发生）
        }
    }

    // b3a：日志按"类别"标注（复审 P0-1 采纳：不再用关键词猜）。分界行必须显式用 LogStart / LogEnd / LogError。
    // b3b：设备信息（名称 + ProductType）走 LogLine 字段，**不再手工拼 `[udid缩写]` 前缀**（复审 P2-E）。
    private LogLine DeviceLine(string udid, string text, LogKind kind)
    {
        _identities.TryGetValue(udid, out var identity);
        return new LogLine(text, kind, udid: udid, deviceName: identity.Name, productType: identity.ProductType);
    }

    private void LogDetail(string udid, string text) => _log.Report(DeviceLine(udid, text, LogKind.Detail));
    private void LogStart(string udid, string text) => _log.Report(DeviceLine(udid, text, LogKind.Start));
    private void LogEnd(string udid, string text) => _log.Report(DeviceLine(udid, text, LogKind.End));
    private void LogError(string udid, string text) => _log.Report(DeviceLine(udid, text, LogKind.Error));

    // 服务级（全局）行：没有设备上下文
    private void LogDetail(string text) => _log.Report(LogLine.Detail(text));

    /// <summary>
    /// 给既有 <c>IProgress&lt;string&gt;</c> 通道（CLI 输出、AFC helper）用的桥：统一按过程行记录；
    /// 简洁模式只显示其中带 <c>WARNING:</c> / <c>ERROR:</c> 的原始行（用户拍板"告警与错误都显示"）。
    /// </summary>
    private IProgress<string> CliLog(string udid, Action<string>? onLine = null) =>
        new StringLogBridge(text =>
        {
            onLine?.Invoke(text);
            LogDetail(udid, text);
        });

    /// <summary>刷新设备后登记该设备的身份基线，任务开始前用它比对（硬约束 #1）。</summary>
    public void SetDeviceIdentity(string udid, string productType, string version, string? name = null)
        => _identities[udid] = new DeviceIdentity(productType, version, name);

    /// <summary>该设备是否已有一条在跑的泵（保证单 UDID 单泵）。</summary>
    public bool IsRunning(string udid) => _pumps.ContainsKey(udid);

    public IReadOnlyList<QueueItem> Snapshot(string udid)
    {
        if (!_queues.TryGetValue(udid, out var list)) return Array.Empty<QueueItem>();
        lock (GateFor(udid))
        {
            return list.OrderBy(x => x.OrderIndex).ToList();
        }
    }

    public bool TryGetItem(string udid, Guid jobId, out QueueItem? item)
    {
        item = null;
        if (!_queues.TryGetValue(udid, out var list)) return false;
        lock (GateFor(udid))
        {
            foreach (var candidate in list)
            {
                if (candidate.Id == jobId)
                {
                    item = candidate;
                    return true;
                }
            }
            return false;
        }
    }

    public QueueItem? FindLiveItem(string udid, Guid jobId, string bundleId)
    {
        if (!_queues.TryGetValue(udid, out var list)) return null;
        lock (GateFor(udid))
        {
            foreach (var candidate in list)
            {
                if (!candidate.Status.IsFinished() &&
                    (candidate.Id == jobId || string.Equals(candidate.BundleId, bundleId, StringComparison.OrdinalIgnoreCase)))
                {
                    return candidate;
                }
            }
            return null;
        }
    }

    /// <summary>
    /// 移除该设备队列里**已结束**的条目（2026-11-02 用户定：「刷新」= 清空已结束 + 清状态标记，界面与服务端一起清）。
    /// 只删终态（泵永远不会再取它们），锁内只做内存操作；返回移除条数（幂等）。
    /// </summary>
    public int RemoveFinished(string udid)
    {
        if (!_queues.TryGetValue(udid, out var list)) return 0;
        int removed;
        var clearedSuspend = false;
        lock (GateFor(udid))
        {
            removed = list.RemoveAll(x => x.Status.IsFinished());
            if (removed > 0) Interlocked.Increment(ref _version);
            // 队列清空（无任何任务）→ 在同一锁内解除挂起，防止与并发 Enqueue 竞态（P1-3）
            if (list.Count == 0 && _suspended.TryRemove(udid, out _))
            {
                clearedSuspend = true;
            }
        }

        if (clearedSuspend)
        {
            RaiseRunState(udid, QueueRunState.Idle, null);
            LogDetail(udid, "由于队列清空，挂起状态已解除");
        }

        return removed;
    }

    /// <summary>
    /// 入队（去重 = upsert）：同设备同包（安装）/ 同设备同 BundleId（卸载）只保留一条，不新增行（07 §3.5）。
    /// <para>
    /// **在飞守卫（P1-3）**：已有条目正在执行时不重置它（否则第二次点击会把状态打回"待执行"，
    /// 随后又在飞流程的完成回报把它覆盖掉，用户看到的是"点了没反应"），而是返回
    /// <see cref="EnqueueDisposition.AlreadyRunning"/> 让调用方提示。
    /// </para>
    /// </summary>
    internal sealed record EnqueueRequest(
        JobKind Kind,
        string BundleId,
        string? FilePath,
        string? PackageKey,
        string? PackageVersion = null,
        long? ExpectedUncompressedBytes = null,
        string? PackageMinOs = null,
        bool? HadInstalledBefore = null,
        string? PackageDisplayName = null,
        string? PackageOriginText = null,
        string? PackageDeviceFamilyText = null,
        bool ForceInstall = false,
        long? FileSizeBytes = null);

    public EnqueueResult Enqueue(
        string udid,
        JobKind kind,
        string bundleId,
        string? filePath,
        string? packageKey,
        string? packageVersion = null,
        long? expectedUncompressedBytes = null,
        string? packageMinOs = null,
        bool? hadInstalledBefore = null,
        string? packageDisplayName = null,
        string? packageOriginText = null,
        string? packageDeviceFamilyText = null,
        bool forceInstall = false,
        long? fileSizeBytes = null)
    {
        // P2-A2：尺寸只用传入的已有大小（资料库行/包记录），**入队路径零同步磁盘 IO**（UI 线程不得 FileInfo）；
        // 缺失时按未知（0）处理，磁盘回退探测留给后台泵。峰值占用仍在锁外算（硬约束 #3）。
        var (peakBytes, finalBytes) = ComputeSizes(fileSizeBytes, expectedUncompressedBytes);

        var dummyNextOrder = 0;
        var list = _queues.GetOrAdd(udid, _ => new List<QueueItem>());
        lock (GateFor(udid))
        {
            var isSuspended = _suspended.ContainsKey(udid);
            var result = EnqueueCoreLocked(
                udid, list, isSuspended,
                kind, bundleId, filePath, packageKey, packageVersion,
                expectedUncompressedBytes, peakBytes, finalBytes,
                packageMinOs, hadInstalledBefore, packageDisplayName,
                packageOriginText, packageDeviceFamilyText, forceInstall,
                byBundleId: null, ref dummyNextOrder);
            if (result.Disposition is EnqueueDisposition.Added or EnqueueDisposition.Reset)
                ReorderPending(list);
            return result;
        }
    }

    /// <summary>按请求对象入队（与完整参数重载等价）。</summary>
    public EnqueueResult Enqueue(string udid, EnqueueRequest request) =>
        Enqueue(
            udid,
            request.Kind,
            request.BundleId,
            request.FilePath,
            request.PackageKey,
            request.PackageVersion,
            request.ExpectedUncompressedBytes,
            request.PackageMinOs,
            request.HadInstalledBefore,
            request.PackageDisplayName,
            request.PackageOriginText,
            request.PackageDeviceFamilyText,
            request.ForceInstall,
            request.FileSizeBytes);

    /// <summary>
    /// 开始一个轻量批量入队作用域（P2-ENQ-1）：作用域内逐行 <c>Enqueue</c> 复用 BundleId 索引与单调
    /// OrderIndex，且不逐行重排待执行区；<see cref="EnqueueBatchScope.Commit"/>（或 Dispose 兜底）时只重排一次。
    /// 作用域本身不持有锁，每次入队仅在单次同步调用内持锁（锁内纯内存），绝不跨 await。
    /// </summary>
    public EnqueueBatchScope BeginEnqueueBatch(string udid) => new(this, udid);

    /// <summary>
    /// 批量入队作用域：只在单次同步 <see cref="Enqueue(EnqueueRequest)"/> 内持有该设备锁，
    /// 不跨调用/await 持锁；若期间外部单条入队、删除或重排改变了队列版本，下次调用会自动重建索引。
    /// </summary>
    internal sealed class EnqueueBatchScope : IDisposable
    {
        private readonly QueueService _owner;
        private readonly string _udid;
        private List<QueueItem>? _cachedList;
        private Dictionary<string, QueueItem>? _byBundleId;
        private int _nextOrder;
        private long _expectedVersion = -1;
        private int _cachedCount = -1;
        private bool _anyMutated;
        private int _mutatedCount;
        private int _reorderCalls;
        private bool _committed;
        private volatile bool _disposed;

        internal EnqueueBatchScope(QueueService owner, string udid)
        {
            _owner = owner;
            _udid = udid;
        }

        /// <summary>本次作用域内返回 Added / Reset 的条数（探针日志 rows）。</summary>
        public int MutatedCount => _mutatedCount;

        /// <summary>本次作用域实际执行待执行区重排的次数（正常批量 = 1）。</summary>
        public int ReorderCalls => _reorderCalls;

        public bool IsCommitted => _committed;

        /// <summary>按请求对象批量入队一条：返回语义与单条 <c>QueueService.Enqueue(...)</c> 完全一致。</summary>
        public EnqueueResult Enqueue(EnqueueRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (_disposed) throw new ObjectDisposedException(nameof(EnqueueBatchScope));
            if (_committed) throw new InvalidOperationException("入队批次已提交，不能继续入队");

            // 尺寸仍在锁外算（硬约束 #3）。
            var (peakBytes, finalBytes) = QueueService.ComputeSizes(request.FileSizeBytes, request.ExpectedUncompressedBytes);
            var list = _owner._queues.GetOrAdd(_udid, _ => new List<QueueItem>());
            lock (_owner.GateFor(_udid))
            {
                var currentVersion = Interlocked.Read(ref _owner._version);
                if (_byBundleId is null || !ReferenceEquals(_cachedList, list) || currentVersion != _expectedVersion || _cachedCount != list.Count)
                    RebuildIndexLocked(list);

                var isSuspended = _owner._suspended.ContainsKey(_udid);
                var result = _owner.EnqueueCoreLocked(
                    _udid, list, isSuspended,
                    request.Kind, request.BundleId, request.FilePath, request.PackageKey, request.PackageVersion,
                    request.ExpectedUncompressedBytes, peakBytes, finalBytes,
                    request.PackageMinOs, request.HadInstalledBefore, request.PackageDisplayName,
                    request.PackageOriginText, request.PackageDeviceFamilyText, request.ForceInstall,
                    _byBundleId, ref _nextOrder);

                _expectedVersion = Interlocked.Read(ref _owner._version);
                _cachedCount = list.Count;
                if (result.Disposition is EnqueueDisposition.Added or EnqueueDisposition.Reset)
                {
                    _anyMutated = true;
                    _mutatedCount++;
                }
                return result;
            }
        }

        private void RebuildIndexLocked(List<QueueItem> list)
        {
            var byBundleId = new Dictionary<string, QueueItem>(list.Count + 8, StringComparer.OrdinalIgnoreCase);
            var nextOrder = 0;
            for (var i = 0; i < list.Count; i++)
            {
                var item = list[i];
                byBundleId.TryAdd(item.BundleId, item);
                if (item.OrderIndex >= nextOrder)
                    nextOrder = item.OrderIndex + 1;
            }

            _cachedList = list;
            _byBundleId = byBundleId;
            _nextOrder = nextOrder;
            _cachedCount = list.Count;
            _expectedVersion = Interlocked.Read(ref _owner._version);
        }

        /// <summary>提交：若期间有 Added / Reset，则在锁内只执行一次待执行区重排（幂等）。</summary>
        public bool Commit()
        {
            if (_disposed || _committed) return false;
            _committed = true;
            return CommitCore();
        }

        private bool CommitCore()
        {
            if (!_anyMutated) return false;
            _anyMutated = false;
            var list = _owner._queues.GetOrAdd(_udid, _ => new List<QueueItem>());
            lock (_owner.GateFor(_udid))
            {
                _owner.ReorderPending(list);
                _reorderCalls++;
            }
            return true;
        }

        /// <summary>兜底收尾：调用方异常未显式 <see cref="Commit"/> 时在此补提交，避免队列停留在未重排状态。</summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_committed) return;
            _committed = true;
            CommitCore();
        }
    }

    /// <summary>
    /// 批量入队（6.4 P2-1）：在锁外统一算好文件尺寸，单锁内完成全部 add/upsert 后仅重排一次待执行区，
    /// 避免 N 次入队触发 N 次全量排序（O(N² log N) → O(N log N)）。
    /// </summary>
    internal IReadOnlyList<EnqueueResult> EnqueueMany(string udid, IReadOnlyList<EnqueueRequest> requests)
    {
        if (requests.Count == 0) return Array.Empty<EnqueueResult>();

        var sized = new (long Peak, long Final)[requests.Count];
        for (var i = 0; i < requests.Count; i++)
            sized[i] = ComputeSizes(requests[i].FileSizeBytes, requests[i].ExpectedUncompressedBytes);

        var results = new EnqueueResult[requests.Count];
        var list = _queues.GetOrAdd(udid, _ => new List<QueueItem>());
        lock (GateFor(udid))
        {
            var isSuspended = _suspended.ContainsKey(udid);
            var anyMutated = false;

            // OPT-09：单次预建 BundleId 索引与单调 OrderIndex，避免 O(N²) FirstOrDefault + NextOrderIndex。
            var byBundleId = new Dictionary<string, QueueItem>(
                list.Count + requests.Count, StringComparer.OrdinalIgnoreCase);
            var nextOrder = 0;
            for (var i = 0; i < list.Count; i++)
            {
                var existingItem = list[i];
                byBundleId.TryAdd(existingItem.BundleId, existingItem);
                if (existingItem.OrderIndex >= nextOrder)
                    nextOrder = existingItem.OrderIndex + 1;
            }

            for (var i = 0; i < requests.Count; i++)
            {
                var req = requests[i];
                var (peakBytes, finalBytes) = sized[i];
                var r = EnqueueCoreLocked(
                    udid, list, isSuspended,
                    req.Kind, req.BundleId, req.FilePath, req.PackageKey, req.PackageVersion,
                    req.ExpectedUncompressedBytes, peakBytes, finalBytes,
                    req.PackageMinOs, req.HadInstalledBefore, req.PackageDisplayName,
                    req.PackageOriginText, req.PackageDeviceFamilyText, req.ForceInstall,
                    byBundleId, ref nextOrder);
                results[i] = r;
                if (r.Disposition is EnqueueDisposition.Added or EnqueueDisposition.Reset)
                    anyMutated = true;
            }

            if (anyMutated)
                ReorderPending(list);
        }

        return results;
    }

    private EnqueueResult EnqueueCoreLocked(
        string udid,
        List<QueueItem> list,
        bool isSuspended,
        JobKind kind,
        string bundleId,
        string? filePath,
        string? packageKey,
        string? packageVersion,
        long? expectedUncompressedBytes,
        long peakBytes,
        long finalBytes,
        string? packageMinOs,
        bool? hadInstalledBefore,
        string? packageDisplayName,
        string? packageOriginText,
        string? packageDeviceFamilyText,
        bool forceInstall,
        Dictionary<string, QueueItem>? byBundleId,
        ref int nextOrder)
    {
        Interlocked.Increment(ref _version);
        // 2026-11-02 用户定：**一个包（BundleId）在队列里只有一行**——
        // 同 bundle 的安装/卸载互相复用同一行（卸载会覆盖原来的"安装成功"行，而不是新增）。
        QueueItem? existing;
        if (byBundleId is not null)
        {
            byBundleId.TryGetValue(bundleId, out existing);
        }
        else
        {
            existing = list.FirstOrDefault(x =>
                string.Equals(x.BundleId, bundleId, StringComparison.OrdinalIgnoreCase));
        }

        if (existing is not null)
        {
            if (existing.Status.IsInFlight())
            {
                // 在飞：一律不动（不改状态 / 不挪队列 / 不覆盖 WasInterrupted），交给调用方提示
                return new EnqueueResult(existing, EnqueueDisposition.AlreadyRunning, existing.Status);
            }

            // 审查 B2 修复（2026-11-03）：同一个包安装/卸载**互相覆盖**会造成语义突变
            // （"待安装"被改成"卸载"，路径/版本被清空）。还没结束的异类任务一律不动，让调用方提示。
            if (existing.Kind != kind && !existing.Status.IsFinished())
            {
                return new EnqueueResult(existing, EnqueueDisposition.KindConflict, existing.Status);
            }

            // upsert：重置状态 + 排到队尾，不新增行（07 §3.5）；Kind/路径也一起换成这次要做的任务
            var preserveInterrupted = kind == JobKind.Install
                && existing.Kind == JobKind.Install
                && existing.Status == QueueStatus.Cancelled
                && existing.WasInterrupted;
            existing.Kind = kind;
            existing.FilePath = filePath;
            existing.PackageKey = packageKey;
            existing.AutoRetryCount = 1;
            existing.Status = isSuspended ? QueueStatus.Suspended : QueueStatus.Pending;
            existing.Note = isSuspended ? CoreText.Queue_Note_Suspended : null;
            existing.Percent = 0;
            existing.InstallPercent = 0;
            existing.WasInterrupted = preserveInterrupted;
            existing.SuspendedByDisconnect = false;
            existing.AutoRetrySuppressed = false;
            existing.ExpectedUncompressedBytes = expectedUncompressedBytes;   // 重新解析过就带上新值
            existing.PeakBytes = peakBytes;
            existing.FinalBytes = finalBytes;
            // 审查 P1-1：这些"每次运行"的状态必须重置，否则二次取消上传会被当成"已进入安装段 → 装完再卸载"
            existing.Uploading = true;
            existing.CancelRequestedDuringUpload = false;
            existing.InstallPhaseEntered = false;
            existing.CancelAfterInstall = false;
            existing.TargetNotInstalledOnDevice = false;
            existing.ItemCts = null;
            existing.HadInstalledBefore = hadInstalledBefore;
            // 复审 B2：同路径重入队（比如包被换版本）必须刷新，否则泵内用旧 MinOs / 旧版本比对
            existing.PackageVersion = packageVersion;
            existing.PackageMinOs = packageMinOs;
            existing.PackageDisplayName = packageDisplayName;
            existing.PackageOriginText = packageOriginText;
            existing.PackageDeviceFamilyText = packageDeviceFamilyText;
            existing.ForceInstall = forceInstall;
            existing.OrderIndex = byBundleId is not null
                ? nextOrder++
                : NextOrderIndex(list, except: existing);
            return new EnqueueResult(existing, EnqueueDisposition.Reset, existing.Status);
        }

        var orderIndex = byBundleId is not null ? nextOrder++ : NextOrderIndex(list);
        var item = new QueueItem
        {
            Udid = udid,
            Kind = kind,
            BundleId = bundleId,
            FilePath = filePath,
            PackageKey = packageKey,
            PackageVersion = packageVersion,
            ExpectedUncompressedBytes = expectedUncompressedBytes,
            PackageMinOs = packageMinOs,
            PackageDisplayName = packageDisplayName,
            PackageOriginText = packageOriginText,
            PackageDeviceFamilyText = packageDeviceFamilyText,
            ForceInstall = forceInstall,
            OrderIndex = orderIndex,
            PeakBytes = peakBytes,
            FinalBytes = finalBytes,
            HadInstalledBefore = hadInstalledBefore,
            Status = isSuspended ? QueueStatus.Suspended : QueueStatus.Pending,
            Note = isSuspended ? CoreText.Queue_Note_Suspended : null,
            AutoRetryCount = 1,
        };
        list.Add(item);
        byBundleId?.TryAdd(bundleId, item);
        return new EnqueueResult(item, EnqueueDisposition.Added, item.Status);
    }

    /// <summary>
    /// 启动该设备的泵；已有一条在跑时直接返回（单 UDID 单泵）。
    /// <para>
    /// 竞态处理：暂停后**立刻**点"继续"时，旧泵可能已经跑完但还没走到 <c>finally</c> 把自己从
    /// <see cref="_pumps"/> 里移除；这时直接 <c>TryAdd</c> 会失败，新泵起不来、队列看起来"卡住"。
    /// 所以遇到"Loop 已完成"的旧句柄时先把它清掉再试一次。
    /// </para>
    /// </summary>
    public void StartPump(string udid)
    {
        if (_shuttingDown) return;
        if (_suspended.ContainsKey(udid)) return;
        while (true)
        {
            if (_pumps.TryGetValue(udid, out var existing))
            {
                if (existing.Loop is { IsCompleted: true })
                {
                    // 旧泵已结束（只差 finally 没执行）：原子地移除它再重试
                    if (_pumps.TryRemove(new KeyValuePair<string, PumpHandle>(udid, existing)))
                    {
                        existing.Cts.Dispose();
                        continue;
                    }

                    return;
                }

                return;   // 真的在跑：保持单泵
            }

            var handle = new PumpHandle();
            if (!_pumps.TryAdd(udid, handle))
            {
                handle.Cts.Dispose();
                continue;   // 被别人抢先插入：重来一轮判断
            }

            handle.Loop = Task.Run(() => PumpLoopAsync(udid, handle));
            return;
        }
    }

    /// <summary>
    /// 用户点"继续"：把 Paused 的条目放回 Pending，重新起泵。
    /// <para>
    /// 必须处理一个时序窗口（B6 单元测试抓到的真实缺陷）：用户点了暂停、取消还在展开（真实场景要杀进程树，
    /// 有几十~几百 ms），此时条目还停在 <c>Installing</c> 而不是 <c>Paused</c>，旧泵也还没进 finally。
    /// 如果这时直接 <c>StartPump</c>，会被"单泵保护"挡掉；旧泵收尾后把条目设成 Paused 就再没人管，
    /// 队列永久卡住。做法：记一个"收尾后重启"的请求，由旧泵的 finally 接手重启。
    /// </para>
    /// </summary>
    public void Resume(string udid)
    {
        if (_shuttingDown) return;
        RequeuePausedItems(udid, clearSuspend: true);
        EnsurePump(udid);
    }

    /// <summary>
    /// 旧泵交接（2026-11-07 审查 P1）：旧泵还在收尾时交给它的 finally 重启，
    /// 避免 StartPump 被单泵保护静默 return、Pending 永远没人执行。
    /// </summary>
    private void EnsurePump(string udid)
    {
        if (_shuttingDown) return;
        if (_pumps.ContainsKey(udid))
        {
            _resumeRequests[udid] = 1;
            if (_pumps.ContainsKey(udid)) return;
            _resumeRequests.TryRemove(udid, out _);
        }

        StartPump(udid);
    }

    /// <summary>把该设备所有 Paused 条目放回 Pending（"继续"的公共动作）。返回 false 表示设备仍处于挂起且未要求解除。</summary>
    private bool RequeuePausedItems(string udid, bool clearSuspend = false)
    {
        var list = _queues.GetOrAdd(udid, _ => new List<QueueItem>());
        var transitions = new List<(Guid Id, string? Note, string BundleId, JobKind Kind)>();
        lock (GateFor(udid))
        {
            if (clearSuspend)
            {
                _suspended.TryRemove(udid, out _);
            }
            else if (_suspended.ContainsKey(udid))
            {
                return false;
            }

            foreach (var item in list.Where(x => x.Status is QueueStatus.Paused or QueueStatus.NeedsConfirm or QueueStatus.Suspended))
            {
                item.Status = QueueStatus.Pending;
                item.SuspendedByDisconnect = false;
                item.Note = null;
                item.Percent = 0;
                item.InstallPercent = 0;
                transitions.Add((item.Id, null, item.BundleId, item.Kind));
            }

            // 恢复后必须重新按“卸载优先 + 临时占用降序”排，否则暂停过的卸载会留在安装后面。
            ReorderPending(list);
            Interlocked.Increment(ref _version);
        }

        foreach (var t in transitions)
        {
            _events.Report(new JobStatusEvent(udid, t.Id, QueueStatus.Pending, t.Note, t.BundleId, t.Kind));
        }

        return true;
    }

    /// <summary>
    /// 队列挂起（2026-11-07 用户定）：当前任务不打断；所有 Pending 置 Suspended（灰色）；
    /// 当前任务结束后泵不再取下一个。挂起期间新入队也直接 Suspended。
    /// </summary>
    public void Suspend(string udid)
    {
        var list = _queues.GetOrAdd(udid, _ => new List<QueueItem>());
        var hasInFlight = false;
        var transitions = new List<(Guid Id, string? Note, string BundleId, JobKind Kind)>();
        lock (GateFor(udid))
        {
            _suspended[udid] = 1;
            _resumeRequests.TryRemove(udid, out _);
            hasInFlight = list.Any(x => x.Status.IsInFlight());
            foreach (var item in list.Where(x => x.Status == QueueStatus.Pending))
            {
                item.Status = QueueStatus.Suspended;
                item.SuspendedByDisconnect = false;
                item.Note = CoreText.Queue_Note_Suspended;
                transitions.Add((item.Id, item.Note, item.BundleId, item.Kind));
            }

            Interlocked.Increment(ref _version);
        }

        foreach (var t in transitions)
        {
            _events.Report(new JobStatusEvent(udid, t.Id, QueueStatus.Suspended, t.Note, t.BundleId, t.Kind));
        }

        if (hasInFlight)
        {
            // 当前任务还在跑：保持"运行中"，等它结束后泵再报 Suspended。
            LogEnd(udid, "队列已挂起：当前任务继续，结束后不再取下一个");
        }
        else
        {
            RaiseRunState(udid, QueueRunState.Suspended, null);
            LogEnd(udid, "队列已挂起：下一个任务已冻结");
        }
    }

    /// <summary>
    /// 联机稳定后恢复：只恢复「因断开挂起」与中断 Paused；用户手动挂起的 Suspended 不动。
    /// 用户手动挂起期间不自动恢复。
    /// </summary>
    public int ResumeAfterReconnect(string udid)
    {
        if (_shuttingDown) return 0;
        if (_suspended.ContainsKey(udid)) return 0;
        if (!_queues.TryGetValue(udid, out var list)) return 0;
        var transitions = new List<(Guid Id, string? Note, string BundleId, JobKind Kind)>();
        lock (GateFor(udid))
        {
            if (_suspended.ContainsKey(udid)) return 0;
            foreach (var item in list.Where(x =>
                         x.Status == QueueStatus.Paused ||
                         (x.Status == QueueStatus.Suspended && x.SuspendedByDisconnect)))
            {
                item.Status = QueueStatus.Pending;
                item.SuspendedByDisconnect = false;
                item.Note = null;
                item.Percent = 0;
                item.InstallPercent = 0;
                transitions.Add((item.Id, null, item.BundleId, item.Kind));
            }

            ReorderPending(list);
            Interlocked.Increment(ref _version);
        }

        foreach (var t in transitions)
        {
            _events.Report(new JobStatusEvent(udid, t.Id, QueueStatus.Pending, t.Note, t.BundleId, t.Kind));
        }

        if (transitions.Count > 0) EnsurePump(udid);
        return transitions.Count;
    }

    /// <summary>用户点"暂停"：取消当前泵并停在与该任务上（07 §3.7）。仅为内部/测试保留，UI 不再暴露。</summary>
    public void Pause(string udid)
    {
        if (!_pumps.TryGetValue(udid, out var handle)) return;
        try { handle.Cts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: pump CTS already disposed during shutdown */ }
    }

    /// <summary>
    /// 取消一个**还没开始**的排队任务（2026-11-01 用户定：只有已排队且通过检查的 Pending 能立刻取消）。
    /// 返回 false = 条目不存在或已经不在 Pending（开始跑/已完成），调用方据此提示。
    /// <para>上传中/安装中的取消不走这里：上传中 = 杀进程树，安装中 = 装完自动卸载（M4-e1 后续步骤）。</para>
    /// </summary>
    public bool CancelPending(string udid, Guid itemId)
    {
        if (!_queues.TryGetValue(udid, out var list)) return false;

        QueueItem? target;
        string? note;
        JobKind kind;
        string displayName;
        lock (GateFor(udid))
        {
            if (!TryCancelPendingLocked(list, itemId, out target, out note, out kind)) return false;
            displayName = DisplayName(target!);
        }

        _events.Report(new JobStatusEvent(udid, target!.Id, QueueStatus.Cancelled, note, target.BundleId, kind));
        LogDetail(udid, $"已取消（未开始）：{displayName}");
        return true;
    }

    private bool TryCancelPendingLocked(
        List<QueueItem> list,
        Guid itemId,
        out QueueItem? target,
        out string? note,
        out JobKind kind)
    {
        target = list.FirstOrDefault(x => x.Id == itemId);
        if (target is null || target.Status is not (QueueStatus.Pending or QueueStatus.Suspended))
        {
            note = null;
            kind = default;
            return false;
        }

        note = CoreText.Queue_Note_CancelledByUserPending;
        target.Status = QueueStatus.Cancelled;
        target.Note = note;
        kind = target.Kind;
        Interlocked.Increment(ref _version);
        return true;
    }

    /// <summary>取消的结果（M4-e1）：调用方据此给用户提示。</summary>
    public enum CancelOutcome
    {
        NotFound,
        AlreadyCancelled,
        CancelledPending,
        CancelledRunning,
        ScheduledAfterInstall,
        NotCancellable,
    }

    /// <summary>
    /// 取消一个任务（2026-11-01 用户定稿）：
    /// <list type="bullet">
    /// <item>Pending → 立刻取消；</item>
    /// <item>上传阶段（安装开始前 / 看到 <c>Transfer</c> 但还没 <c>Installing</c>）→ 杀进程树（走单任务 CTS），记已取消；</item>
    /// <item>安装段 / 回读 → 不能中止，标记「装完自动卸载」；</item>
    /// <item>已取消 → 返回 AlreadyCancelled。</item>
    /// </list>
    /// </summary>
    public CancelOutcome Cancel(string udid, Guid itemId) => Cancel(udid, itemId, out _);

    public CancelOutcome Cancel(string udid, Guid itemId, out bool wasUploading)
    {
        wasUploading = false;
        if (!_queues.TryGetValue(udid, out var list)) return CancelOutcome.NotFound;

        CancelOutcome outcome;
        QueueItem? cancelledTarget = null;
        string? cancelledNote = null;
        JobKind cancelledKind = default;
        string? logMessage = null;
        CancellationTokenSource? ctsToCancel = null;

        lock (GateFor(udid))
        {
            var item = list.FirstOrDefault(x => x.Id == itemId);
            if (item is null) return CancelOutcome.NotFound;

            // T1：取消能力只由 QueueStatusKinds.IsCancellable 决定（UI 的「取消选中」同一出口）
            if (!item.Status.IsCancellable(item.Kind))
                return item.Status == QueueStatus.Cancelled ? CancelOutcome.AlreadyCancelled : CancelOutcome.NotCancellable;

            switch (item.Status)
            {
                case QueueStatus.Pending:
                case QueueStatus.Suspended:
                    if (!TryCancelPendingLocked(list, itemId, out cancelledTarget, out cancelledNote, out cancelledKind))
                        return CancelOutcome.NotFound;
                    outcome = CancelOutcome.CancelledPending;
                    logMessage = $"已取消（未开始）：{DisplayName(cancelledTarget!)}";
                    break;

                case QueueStatus.VerifyDevice:
                case QueueStatus.Precheck:
                case QueueStatus.Cleaning:
                case QueueStatus.SpaceCheck:
                case QueueStatus.Installing when item.Uploading:
                    wasUploading = item.Status == QueueStatus.Installing && item.Uploading;
                    if (wasUploading)
                        item.CancelRequestedDuringUpload = true;
                    ctsToCancel = item.ItemCts;
                    outcome = CancelOutcome.CancelledRunning;
                    logMessage = wasUploading
                        ? $"取消请求：{DisplayName(item)}（成功，已结束传输）"
                        : $"取消请求：{DisplayName(item)}（未开始传输，已中止前置检查）";
                    break;

                case QueueStatus.Installing:
                case QueueStatus.Uninstalling:
                case QueueStatus.Readback when item.InstallPhaseEntered:
                    if (item.CancelAfterInstall) return CancelOutcome.ScheduledAfterInstall;
                    item.CancelAfterInstall = true;
                    outcome = CancelOutcome.ScheduledAfterInstall;
                    logMessage = $"取消请求：{DisplayName(item)} 已进入安装段，稍后将自动卸载";
                    break;

                case QueueStatus.Readback:
                    ctsToCancel = item.ItemCts;
                    outcome = CancelOutcome.CancelledRunning;
                    logMessage = $"取消请求：{DisplayName(item)}（前置回读阶段，已中止执行）";
                    break;

                default:
                    // 不改 Kind/status 的形状；走到这里说明 IsCancellable 与 switch 漂移了
                    throw new ArgumentOutOfRangeException(
                        nameof(itemId), item.Status, "取消分支与 QueueStatusKinds.IsCancellable 不一致（T1）");
            }
        }

        if (ctsToCancel is not null)
        {
            try { ctsToCancel.Cancel(); } catch (ObjectDisposedException) { /* best-effort: pump CTS already disposed during shutdown */ }
        }

        if (cancelledTarget is not null)
        {
            _events.Report(new JobStatusEvent(udid, cancelledTarget.Id, QueueStatus.Cancelled, cancelledNote, cancelledTarget.BundleId, cancelledKind));
        }

        if (logMessage is not null)
        {
            LogDetail(udid, logMessage);
        }

        return outcome;
    }

    /// <summary>安装日志里出现 <c>Installing '…'</c> → 进入安装段，之后不可中止。</summary>
    private void MarkInstallStarted(string udid, QueueItem item, string line)
    {
        if (!line.StartsWith("Installing", StringComparison.OrdinalIgnoreCase)) return;
        lock (GateFor(udid))
        {
            item.InstallPhaseEntered = true;
            item.Uploading = false;
        }
    }

    /// <summary>
    /// 安装段的每一行：① 认出 `Installing '…'`（上传结束）；② 认出 `Install: <阶段> (NN%)` → 记进度并投递事件
    /// （2026-11-03 用户定：队列行显示 `[安装中 NN%]`，页签条后 40% 也按它走）。
    /// </summary>
    private void OnInstallLine(string udid, QueueItem item, string line)
    {
        MarkInstallStarted(udid, item, line);
        if (!CliRunner.TryParseInstallPercent(line, out var percent)) return;

        lock (GateFor(udid))
        {
            item.InstallPercent = percent;
        }
        _events.Report(new JobInstallProgressEvent(udid, item.Id, percent));
    }

    /// <summary>安装中取消 → 装完后自动卸载（复用卸载链路：校验设备 + 卸载前回读 + 卸载）。返回 true 表示设备已离线暂停。</summary>
    private async Task<bool> RunAutoUninstallAsync(string udid, QueueItem original, CancellationToken ct)
    {
        bool? hadInstalledBefore;
        string displayName;
        JobKind originalKind;
        var preUninstallStatus = QueueStatus.Done;
        var preUninstallNote = string.Empty;
        lock (GateFor(udid))
        {
            preUninstallStatus = original.Status;
            preUninstallNote = original.Note ?? string.Empty;
            original.CancelAfterInstall = false;
            hadInstalledBefore = original.HadInstalledBefore;
            displayName = DisplayName(original);
            originalKind = original.Kind;
            if (hadInstalledBefore == true)
            {
                original.Note = CoreText.Queue_Note_OverwrittenNoAutoUninstall;
                original.Status = QueueStatus.Cancelled;
                Interlocked.Increment(ref _version);
            }
            else if (hadInstalledBefore is null)
            {
                original.Note = CoreText.Queue_Note_InstalledUnknownBeforeNoAutoUninstall;
                original.Status = QueueStatus.Cancelled;
                Interlocked.Increment(ref _version);
            }
        }

        // 审查 P1-2（选项 A）：装前已经存在同一个 App → 这次是覆盖安装、原有数据已被清，
        // 再自动卸载会把用户的 App 一起删掉（不可逆）。此时不卸载，只如实记 Note。
        if (hadInstalledBefore == true)
        {
            LogDetail(udid, $"装完不自动卸载（装前已存在）：{displayName}");
            _events.Report(new JobStatusEvent(udid, original.Id, QueueStatus.Cancelled, CoreText.Queue_Note_OverwrittenNoAutoUninstall, original.BundleId, originalKind));
            return false;
        }

        // M2-1（保守三态）：装前回读失败/超时（HadInstalledBefore == null）不等于未装，
        // 绝不猜测并自动卸载，避免误删装前已存在的用户 App。
        if (hadInstalledBefore is null)
        {
            LogEnd(udid, $"装完不自动卸载（装前状态未知）：{displayName}");
            _events.Report(new JobStatusEvent(udid, original.Id, QueueStatus.Cancelled, CoreText.Queue_Note_InstalledUnknownBeforeNoAutoUninstall, original.BundleId, originalKind));
            return false;
        }

        // 去重：同设备已有同 BundleId 的卸载任务在排队/在跑 → 不重复卸（审查 P2-1）
        if (_queues.TryGetValue(udid, out var list))
        {
            var hasDuplicate = false;
            lock (GateFor(udid))
            {
                var duplicate = list.FirstOrDefault(x =>
                    x.Kind == JobKind.Uninstall &&
                    string.Equals(x.BundleId, original.BundleId, StringComparison.OrdinalIgnoreCase) &&
                    !x.Status.IsFinished());
                if (duplicate is not null)
                {
                    original.Note = CoreText.Queue_Note_CancelledDuplicateUninstall;
                    original.Status = QueueStatus.Cancelled;
                    Interlocked.Increment(ref _version);
                    hasDuplicate = true;
                }
            }

            if (hasDuplicate)
            {
                _events.Report(new JobStatusEvent(udid, original.Id, QueueStatus.Cancelled, CoreText.Queue_Note_CancelledDuplicateUninstall, original.BundleId, originalKind));
                return false;
            }
        }

        var uninstall = new QueueItem
        {
            Udid = udid,
            Kind = JobKind.Uninstall,
            BundleId = original.BundleId,
        };

        // 自动卸载期间在原行给出可见状态（审查 P2-1：临时条目不在队列里，UI 看不到进度）
        QueueStatus currentStatus;
        lock (GateFor(udid))
        {
            original.Note = CoreText.Queue_Note_AutoUninstalling;
            currentStatus = original.Status;
        }
        _events.Report(new JobStatusEvent(udid, original.Id, currentStatus, CoreText.Queue_Note_AutoUninstalling, original.BundleId, originalKind));
        LogDetail(udid, $"装完自动卸载：{displayName}（取消请求顺延执行）");

        bool paused;
        try
        {
            paused = await RunItemAsync(udid, uninstall, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            var abortedNote = _shuttingDown
                ? CoreText.Queue_Note_AutoUninstallAbortedClosing
                : CoreText.Queue_Note_AutoUninstallAborted;
            var abortedLogText = _shuttingDown
                ? "已装·关闭时自动卸载被中断（未完成）"
                : "已装·自动卸载被中断（未完成）";
            QueueStatus abortedStatus;
            lock (GateFor(udid))
            {
                original.Note = abortedNote;
                abortedStatus = original.Status;
                Interlocked.Increment(ref _version);
            }
            _events.Report(new JobStatusEvent(udid, original.Id, abortedStatus, abortedNote, original.BundleId, originalKind));
            LogDetail(udid, $"自动卸载被中断：{displayName}（{abortedLogText}）");
            throw;
        }
        var notInstalledOnDevice = !paused
            && preUninstallStatus == QueueStatus.Failed
            && uninstall.Status == QueueStatus.Failed
            && uninstall.TargetNotInstalledOnDevice;
        var finalStatus = notInstalledOnDevice ? QueueStatus.Failed : QueueStatus.Cancelled;
        var finalNote = paused
            ? CoreText.Queue_Note_AutoUninstallOffline
            : uninstall.Status == QueueStatus.Done
                ? CoreText.Queue_Note_CancelledAutoUninstalled
                : notInstalledOnDevice
                    ? CoreText.Format(nameof(CoreText.Queue_Note_AutoUninstallNotInstalledFormat), preUninstallNote)
                    : CoreText.Format(nameof(CoreText.Queue_Note_AutoUninstallIncompleteFormat), uninstall.Note ?? uninstall.Status.ToText());
        lock (GateFor(udid))
        {
            original.Note = finalNote;
            original.Status = finalStatus;
            Interlocked.Increment(ref _version);
        }
        _events.Report(new JobStatusEvent(udid, original.Id, finalStatus, finalNote, original.BundleId, originalKind));
        return paused;
    }

    /// <summary>关窗时调用：取消所有循环与子进程，确保没有残留（B1 判据）。</summary>
    public async Task ShutdownAsync(TimeSpan? timeout = null)
    {
        _shuttingDown = true;
        var handles = _pumps.Values.ToArray();

        foreach (var h in handles)
        {
            try { h.Cts.Cancel(); } catch (ObjectDisposedException) { /* best-effort: pump CTS already disposed during shutdown */ }
        }

        var loops = handles.Where(h => h.Loop is not null).Select(h => h.Loop!).ToArray();
        if (loops.Length > 0)
        {
            try
            {
                var effectiveTimeout = timeout ?? TimeSpan.FromSeconds(8);
                if (loops.All(l => l.IsCompleted))
                {
                    // 增补-14：所有泵已退出时即使总预算 <= 0 也不误标未退出
                    var faulted = loops.FirstOrDefault(l => l.IsFaulted);
                    if (faulted is not null)
                    {
                        var inner = faulted.Exception?.Flatten().InnerExceptions.FirstOrDefault();
                        LogDetail("关闭队列时发现泵异常结束：" + (inner is null ? "未知错误" : $"{inner.GetType().Name}: {inner.Message}"));
                    }
                }
                else if (effectiveTimeout <= TimeSpan.Zero)
                {
                    ShutdownIncomplete = true;
                    LogDetail("关闭队列跳过等待：关窗总预算已耗尽，仍有泵未退出，跳过库与日志的显式释放");
                }
                else
                {
                    var all = Task.WhenAll(loops);
                    var finished = await Task.WhenAny(all, Task.Delay(effectiveTimeout)).ConfigureAwait(false);
                    if (!ReferenceEquals(finished, all))
                    {
                        // 有泵没在宽限内退出：库/日志可能还被它用着，调用方不要再 Dispose（进程即将退出）
                        ShutdownIncomplete = true;
                        LogDetail("关闭队列超时：仍有泵未退出，跳过库与日志的显式释放");
                    }
                    else if (all.IsFaulted)
                    {
                        // 泵已完成但带异常退出（M2-4）：不算"未退出超时"，单独记异常日志且允许正常释放库
                        var inner = all.Exception?.Flatten().InnerExceptions.FirstOrDefault();
                        LogDetail("关闭队列时发现泵异常结束：" + (inner is null ? "未知错误" : $"{inner.GetType().Name}: {inner.Message}"));
                    }
                }
            }
            catch
            {
                // 关窗路径不再抛异常
            }
        }

        foreach (var h in handles)
        {
            // M2-4：若关窗超时仍有残留泵在运行，立即 Dispose CTS 会导致泵下次 CreateLinkedTokenSource 抛 ObjectDisposedException；
            // 仅在泵已完成（或未曾超时）时同步 Dispose，未完成则延迟到 Loop 结束后自动释放。
            if (h.Loop is { IsCompleted: false })
            {
                _ = h.Loop.ContinueWith(
                    static (_, state) =>
                    {
                        try { ((CancellationTokenSource)state!).Dispose(); } catch { /* best-effort: delayed CTS disposal must not fail shutdown */ }
                    },
                    h.Cts,
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            else
            {
                h.Cts.Dispose();
            }
        }
        _pumps.Clear();
    }

    // ── 泵循环 ────────────────────────────────────────────────────────────────

    private async Task PumpLoopAsync(string udid, PumpHandle handle)
    {
        var ct = handle.Cts.Token;
        QueueItem? current = null;
        var devicePaused = false;
        var suspended = false;
        try
        {
            RaiseRunState(udid, QueueRunState.Running, null);

            while (!ct.IsCancellationRequested)
            {
                // P2-A3：设备正在备份/恢复/提取时先等待，与 AppBackupService 共用每 UDID 操作闸，绝不并发操作同一设备
                await WaitForDeviceOperationGateAsync(udid, ct).ConfigureAwait(false);
                try
                {
                using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                if (!TryTakeNext(udid, itemCts, out current, out var isSuspended, out var takenNote, out var takenKind) || current is null)
                {
                    if (isSuspended) suspended = true;
                    break;
                }

                _events.Report(new JobStatusEvent(udid, current.Id, QueueStatus.VerifyDevice, takenNote, current.BundleId, takenKind));

                bool paused;
                try
                {
                    paused = await RunItemAsync(udid, current, itemCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (itemCts.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    // 单任务取消（上传阶段被杀 / 安装前检查中止）：不算失败，不触发设备离线判定（M2-3）
                    JobKind cancelKind;
                    string cancelName;
                    bool wasUploading;
                    bool installPhaseEntered;
                    string cancelNote;
                    lock (GateFor(udid))
                    {
                        installPhaseEntered = current.InstallPhaseEntered;
                        wasUploading = !installPhaseEntered && (current.CancelRequestedDuringUpload || (current.Status == QueueStatus.Installing && current.Uploading));
                        if (installPhaseEntered)
                        {
                            cancelNote = CoreText.Queue_Note_CancelledInInstallPhase;
                            current.WasInterrupted = true;
                        }
                        else if (wasUploading)
                        {
                            cancelNote = CoreText.Queue_Note_CancelledUploadInterrupted;
                            current.WasInterrupted = false;
                        }
                        else
                        {
                            cancelNote = CoreText.Queue_Note_CancelledNotStarted;
                            current.WasInterrupted = false;
                        }
                        current.Status = QueueStatus.Cancelled;
                        current.Note = cancelNote;
                        current.ItemCts = null;
                        cancelKind = current.Kind;
                        cancelName = DisplayName(current);
                        Interlocked.Increment(ref _version);
                    }

                    _events.Report(new JobStatusEvent(udid, current.Id, QueueStatus.Cancelled, cancelNote, current.BundleId, cancelKind));
                    LogDetail(udid, installPhaseEntered
                        ? $"已取消（进入安装段时被中止）：{cancelName}；安装结果未知，已标记中断供重试前回读"
                        : wasUploading
                            ? $"已取消（上传中断）：{cancelName}；残留未清理"
                            : $"已取消（未开始执行）：{cancelName}");
                    current = null;
                    continue;
                }
                finally
                {
                    lock (GateFor(udid))
                    {
                        if (current is not null) current.ItemCts = null;
                    }
                }

                bool shouldAutoUninstall;
                bool shouldAutoRetry;
                lock (GateFor(udid))
                {
                    shouldAutoUninstall = current.CancelAfterInstall
                        && current.Kind == JobKind.Install
                        && current.Status is QueueStatus.Done or QueueStatus.Failed
                        && !ct.IsCancellationRequested;
                    shouldAutoRetry = !shouldAutoUninstall
                        && current.Status == QueueStatus.Failed
                        && !ct.IsCancellationRequested
                        && !current.AutoRetrySuppressed
                        && current.AutoRetryCount < Math.Max(2, AutoRetryAttempts);
                }

                if (shouldAutoUninstall)
                {
                    if (await RunAutoUninstallAsync(udid, current, ct).ConfigureAwait(false))
                    {
                        // P2-3：自动卸载阶段设备离线暂停，不能被后续 Idle 覆盖 Paused
                        current = null;
                        devicePaused = true;
                        break;
                    }
                }

                // 2026-11-07：失败后按设置次数自动再入队（删旧行、只留新行）。
                if (shouldAutoRetry && TryAutoRequeueFailed(udid, current))
                {
                    current = null;
                    continue;
                }

                current = null;
                if (paused)
                {
                    // 设备级暂停：泵停住等用户点继续，不能被后面的"空闲"覆盖
                    devicePaused = true;
                    break;
                }
                }
                finally
                {
                    // P2-A3：每轮任务（含 continue/break/异常）结束都归还设备操作闸
                    ReleaseDeviceOperationGate(udid);
                }
            }

            QueueRunState? finalRunState = null;
            string? finalRunNote = null;
            lock (GateFor(udid))
            {
                if (suspended || _suspended.ContainsKey(udid))
                {
                    finalRunState = QueueRunState.Suspended;
                    finalRunNote = CoreText.Queue_Note_SuspendedAfterCurrent;
                }
                else if (devicePaused)
                {
                    // 设备级暂停已有终态；不要用"空闲"覆盖它
                }
                else if (ct.IsCancellationRequested)
                {
                    // 暂停恰好落在泵的空闲窗口（current 为 null）：也要发终态，否则界面永远显示"运行中"、
                    // "继续"永远不可点，Pending 条目也没人泵（体检报告 P1-2）。
                    finalRunState = QueueRunState.Paused;
                    finalRunNote = _shuttingDown ? CoreText.Queue_Note_ClosingCancelled : CoreText.Queue_Note_UserPaused;
                }
                else
                {
                    finalRunState = QueueRunState.Idle;
                }
            }

            if (finalRunState is { } stateToRaise)
            {
                RaiseRunState(udid, stateToRaise, finalRunNote);
            }
        }
        catch (OperationCanceledException)
        {
            // 用户暂停 / 关窗：把当前正在跑的条目停到 Paused，供"继续"恢复（07 §3.7）
            // T1：原来漏了 Cancelled——用户已取消的条目会被暂停异常改回 Paused（语义丢失）
            // P1-01（2026-12-23）：自动卸载等阶段取消时 current 已处于终态，仍必须发 QueueRunState.Paused，
            // 否则界面永久停在"运行中"且剩余 Pending 无人消费。
            var pauseRunStateRaised = false;
            if (current is not null)
            {
                string? note = null;
                JobKind kind = default;
                var transitioned = false;
                lock (GateFor(udid))
                {
                    if (!current.Status.IsFinished())
                    {
                        // 被中断过：用户点"继续"后要先回读确认是否其实已装好，避免覆盖重装清数据（07 §3.5）
                        current.WasInterrupted = true;
                        note = _shuttingDown ? CoreText.Queue_Note_ClosingCancelled : CoreText.Queue_Note_UserPaused;
                        current.Status = QueueStatus.Paused;
                        current.Note = note;
                        current.ItemCts = null;
                        kind = current.Kind;
                        Interlocked.Increment(ref _version);
                        transitioned = true;
                    }
                }

                if (transitioned)
                {
                    _events.Report(new JobStatusEvent(udid, current.Id, QueueStatus.Paused, note, current.BundleId, kind));
                    RaiseRunState(udid, QueueRunState.Paused, note);
                    pauseRunStateRaised = true;
                }
            }

            if (!pauseRunStateRaised)
            {
                var fallbackNote = _shuttingDown ? CoreText.Queue_Note_ClosingCancelled : CoreText.Queue_Note_UserPaused;
                RaiseRunState(udid, QueueRunState.Paused, fallbackNote);
            }
        }
        catch (Exception ex)
        {
            // 单设备异常只影响该设备（硬约束 #3）；若当前条目尚未进入终态，必须落地为 Failed，避免永久卡在执行中状态。
            var errorNote = CoreText.Format(nameof(CoreText.Queue_Note_ErrorFormat), ex.Message);
            if (current is not null)
            {
                JobKind failedKind = default;
                string failedBundleId = "";
                var transitioned = false;
                lock (GateFor(udid))
                {
                    if (!current.Status.IsFinished())
                    {
                        current.Status = QueueStatus.Failed;
                        current.Note = errorNote;
                        current.WasInterrupted = false;
                        current.ItemCts = null;
                        failedKind = current.Kind;
                        failedBundleId = current.BundleId;
                        Interlocked.Increment(ref _version);
                        transitioned = true;
                    }
                }

                if (transitioned)
                {
                    _events.Report(new JobStatusEvent(udid, current.Id, QueueStatus.Failed, errorNote, failedBundleId, failedKind));
                }
            }

            LogError(udid, $"队列出现问题：{ex.Message}");
            RaiseRunState(udid, QueueRunState.Idle, errorNote);
        }
        finally
        {
            // 只移除"自己这一个句柄"：暂停后立刻继续时，新的泵可能已经顶上来了，
            // 无条件 TryRemove(udid) 会把新泵的句柄删掉，造成下一个任务没人泵。
            if (_pumps.TryGetValue(udid, out var registered) && ReferenceEquals(registered, handle))
            {
                _pumps.TryRemove(udid, out _);
            }

            // 暂停后立刻继续：旧泵收尾时若还挂着"继续"请求且当前未被挂起，重新入队并重启
            if (!_shuttingDown && _resumeRequests.TryRemove(udid, out _))
            {
                if (RequeuePausedItems(udid, clearSuspend: false))
                {
                    StartPump(udid);
                }
            }
        }
    }

    private bool TryTakeNext(
        string udid,
        CancellationTokenSource itemCts,
        out QueueItem? next,
        out bool isSuspended,
        out string? note,
        out JobKind kind)
    {
        next = null;
        note = null;
        kind = default;
        if (!_queues.TryGetValue(udid, out var list))
        {
            isSuspended = _suspended.ContainsKey(udid);
            return false;
        }

        lock (GateFor(udid))
        {
            if (_suspended.ContainsKey(udid))
            {
                isSuspended = true;
                return false;
            }

            isSuspended = false;
            next = list
                .Where(x => x.Status == QueueStatus.Pending)
                .MinBy(x => x.OrderIndex);
            if (next is null) return false;

            next.Status = QueueStatus.VerifyDevice;
            next.ItemCts = itemCts;
            next.Uploading = true;
            next.CancelRequestedDuringUpload = false;
            next.InstallPhaseEntered = false;
            if (!next.WasInterrupted)
                next.CancelAfterInstall = false;
            note = next.Note;
            kind = next.Kind;
            Interlocked.Increment(ref _version);
            return true;
        }
    }

    /// <summary>把服务端当前 OrderIndex 快照给界面，保证队列面板与实际待执行顺序一致。</summary>
    internal IReadOnlyDictionary<Guid, int> GetOrderIndexes(string udid)
    {
        if (!_queues.TryGetValue(udid, out var list))
            return new Dictionary<Guid, int>();
        lock (GateFor(udid))
            return list.ToDictionary(x => x.Id, x => x.OrderIndex);
    }

    /// <summary>返回 true = 该设备需要暂停（离线 / 不可达 / 身份不符），泵循环应停住等用户继续。</summary>
    private async Task<bool> RunItemAsync(string udid, QueueItem item, CancellationToken ct)
    {
        // 每次全新执行时重置"本次运行"的取消状态（审查 P1-1），但中断后恢复（WasInterrupted）须保留已排定的装完卸载意图（M2-1）。
        lock (GateFor(udid))
        {
            item.Uploading = true;
            item.CancelRequestedDuringUpload = false;
            item.InstallPhaseEntered = false;
            if (!item.WasInterrupted)
                item.CancelAfterInstall = false;
        }

        // 安装链路按 docs/07 §3.9 的权威步骤 1–10 拆成 6 个私有方法（T2，2026-11-03：纯提取，语义不变）。
        // null = 本步通过、继续；true = 整台设备暂停；false = 该条目结束（完成/失败/需确认）。
        if (await PrepareAsync(udid, item, ct).ConfigureAwait(false) is { } prepared) return prepared;         // 步骤 1–4
        if (await PrecheckAsync(udid, item, ct).ConfigureAwait(false) is { } prechecked) return prechecked;     // 步骤 5
        var (cleaned, prefetchedSpace) = await CleanStagingAsync(udid, item, ct).ConfigureAwait(false);                  // 步骤 6（B-2：支持合并空间查询）
        if (cleaned is { } cleanedResult) return cleanedResult;
        if (await CheckSpaceStepAsync(udid, item, ct, prefetchedSpace).ConfigureAwait(false) is { } space) return space; // 步骤 7
        if (await ExecuteCliAsync(udid, item, ct).ConfigureAwait(false) is { } executed) return executed;       // 步骤 8
        return await VerifyAndCompleteAsync(udid, item, ct).ConfigureAwait(false);                              // 步骤 9–10
    }

    /// <summary>步骤 1–4：设备校验 → 中断恢复回读 → MinOs 版本闸门 → 源文件检查。null = 继续。</summary>
    private async Task<bool?> PrepareAsync(string udid, QueueItem item, CancellationToken ct)
    {
        // 1 任务开始前校验设备（硬约束 #1 的第三处校验点；队列主条目已在 TryTakeNext 设好 VerifyDevice）
        bool alreadyVerifying;
        lock (GateFor(udid))
        {
            alreadyVerifying = item.Status == QueueStatus.VerifyDevice;
        }
        if (!alreadyVerifying)
            SetStatus(udid, item, QueueStatus.VerifyDevice);
        DeviceProbe probe;
        try
        {
            probe = await _cli.ProbeAsync(udid, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return PauseDevice(
                udid,
                item,
                CoreText.Format(nameof(CoreText.Queue_Note_ProbeFailedFormat), ex.Message),
                logNote: "未能探测设备：" + ex.Message);
        }

        if (!probe.Present)
            return PauseDevice(udid, item, CoreText.Queue_Note_DeviceOffline, disconnect: true, logNote: "设备已离线");

        // P2-A5（硬约束 #1）：身份基线缺失（从未登记，或 ProductType/ProductVersion 为空）必须 fail-closed，
        // 拒绝执行并暂停该设备队列，不再静默放行（否则设备热替换/身份读取异常时会操作到非预期设备）。
        if (!_identities.TryGetValue(udid, out var expected) ||
            string.IsNullOrWhiteSpace(expected.ProductType) ||
            string.IsNullOrWhiteSpace(expected.Version))
        {
            const string baselineMissingLog = "缺少设备身份基线（ProductType/ProductVersion），已拒绝执行；请刷新设备列表后点“继续”";
            LogError(udid, baselineMissingLog);
            return PauseDevice(udid, item, CoreText.Queue_Note_BaselineMissing, logNote: baselineMissingLog);
        }

        if (!string.Equals(probe.ProductType, expected.ProductType, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(probe.Version, expected.Version, StringComparison.OrdinalIgnoreCase))
        {
            return PauseDevice(
                udid,
                item,
                CoreText.Format(
                    nameof(CoreText.Queue_Note_IdentityMismatchFormat),
                    expected.ProductType,
                    expected.Version,
                    probe.ProductType,
                    probe.Version),
                logNote: $"设备身份不符（记录 {expected.ProductType}/iOS {expected.Version}，" +
                         $"实际 {probe.ProductType}/iOS {probe.Version}）");
        }

        // 2026-11-05：瞬间入队后，覆盖判断必须在安装前取；复用 ReadbackService 的 30 s 缓存，
        // 缓存未命中才真正回读一次。失败保持 null → M2-1 起取消安装段时保守跳过自动卸载，
        // 仅明确 false（确认装前未装）时才允许装完自动卸载。
        if (item.Kind == JobKind.Install && !item.WasInterrupted &&
            item.HadInstalledBefore is null && _readback is not null)
        {
            SetStatus(udid, item, QueueStatus.Readback);
            try
            {
                var installedBefore = await _readback.ListInstalledAsync(udid, ct, includeDiskUsage: false).ConfigureAwait(false);
                RaiseInstalledApps(udid, installedBefore);
                var found = InstalledAppSet.Find(installedBefore, item.BundleId) is not null;
                lock (GateFor(udid))
                {
                    item.HadInstalledBefore = found;
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                LogDetail(udid, $"安装前回读未完成：{ex.Message}（覆盖判断按未知处理）");
            }
        }

        // 2 恢复条目（曾被中断）：执行前先回读，已装且版本一致就不重装（07 §3.5）
        //     这是"断联/关程序后其实已经装好了"的唯一识别手段，也避免覆盖安装把数据清掉。
        if (item.Kind == JobKind.Install && item.WasInterrupted && _readback is not null)
        {
            SetStatus(udid, item, QueueStatus.Readback);
            var recovery = await TryRecoverAlreadyInstalledAsync(udid, item, ct).ConfigureAwait(false);
            if (recovery == RecoveryOutcome.AlreadyInstalled) return false;

            if (recovery == RecoveryOutcome.Unknown)
            {
                // 回读失败 ≠ 没装：装下去会触发覆盖安装、重建容器清空 App 数据（AGENTS §5.7）。
                // 设备在线 → 标"需确认"等用户决定；离线 → 暂停（保持 WasInterrupted）。
                var after = await SafeProbeAsync(udid, ct).ConfigureAwait(false);
                if (!after.Present)
                    return PauseDevice(
                        udid,
                        item,
                        CoreText.Queue_Note_RecoveryReadbackOffline,
                        disconnect: true,
                        logNote: "恢复前回读未完成，设备已离线（结果未知）");

                return FailItem(
                    udid,
                    item,
                    CoreText.Queue_Note_RecoveryReadbackFailed,
                    logNote: "恢复前回读未完成，未能验证结果");
            }

            // NotInstalled → 继续正常安装流程
        }

        // 3 版本前置校验（2026-10-31 用户要求，复审 B1 采纳挪到这里）：
        //     **先**走恢复回读——"上次中断但已装好"的条目应先记完成（避免覆盖清数据），
        //     确认没装再比 MinOs：不满足直接失败，不进入上传。
        if (item.Kind == JobKind.Install && !item.ForceInstall &&
            VersionRules.CheckMinimumOs(item.PackageMinOs, probe.Version) is { } minOsError)
        {
            return FailItem(
                udid,
                item,
                CoreText.Format(nameof(CoreText.Queue_Note_MinOsNotMetFormat), minOsError),
                suppressAutoRetry: true,
                logNote: "未满足版本要求：" + minOsError + "（未上传，可尝试强制安装）");
        }
        if (item.Kind == JobKind.Install && item.ForceInstall)
            LogDetail(udid, $"强制安装：跳过最低 iOS 检查（{DisplayName(item)}）");

        // 4 执行前检查源文件（用户 2026-10-30 拍板；判据与 MainViewModel 入队检查同步维护）：
        // 存在 + 可读（被占用等 200 ms 重试一次），失败就秒判 Failed，不再拉起 ideviceinstaller 空跑 2–4 秒。
        if (item.Kind == JobKind.Install)
        {
            var (unusableNote, unusableLog) = await CheckPackageFileAsync(item.FilePath, ct).ConfigureAwait(false);
            if (unusableNote is not null)
                return FailItem(udid, item, unusableNote, suppressAutoRetry: true, logNote: unusableLog);
        }

        return null;
    }

    /// <summary>步骤 5：预检（BundleId / 卸载前确认目标存在）。null = 继续。</summary>
    private async Task<bool?> PrecheckAsync(string udid, QueueItem item, CancellationToken ct)
    {
        // 5 预检：文件存在、包已解析出 BundleId（07 §2）；卸载要确认目标确实在设备上
        SetStatus(udid, item, QueueStatus.Precheck);
        if (item.Kind == JobKind.Install)
        {
            if (string.IsNullOrWhiteSpace(item.BundleId))
                return FailItem(
                    udid,
                    item,
                    CoreText.Queue_Note_MissingBundleId,
                    suppressAutoRetry: true,
                    logNote: "未解析出 BundleId，无法入队安装");

            // 文件存在 + 可读已经在 ①.9 检查过（CheckPackageFileAsync），这里不再重复 File.Exists（审核 P2-5）
        }
        else if (item.Kind == JobKind.Uninstall && _readback is not null)
        {
            // iOS 6/7 卸载不存在的 App 会返回 0（假成功，总览 §6.3），只靠退出码判不出来。
            // 判法："开始前确认在装 + 结束后确认消失"，两步都要有。
            try
            {
                _readback.Invalidate(udid);
                var installedBefore = await _readback.ListInstalledAsync(udid, ct, includeDiskUsage: false).ConfigureAwait(false);
                RaiseInstalledApps(udid, installedBefore);
                if (InstalledAppSet.Find(installedBefore, item.BundleId) is null)
                {
                    lock (GateFor(udid))
                    {
                        item.TargetNotInstalledOnDevice = true;
                    }
                    return FailItem(
                        udid,
                        item,
                        CoreText.Format(nameof(CoreText.Queue_Note_NotInstalledNoUninstallFormat), item.BundleId),
                        suppressAutoRetry: true,
                        logNote: $"设备上没有 {item.BundleId}，无需卸载");
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                var logNote = $"卸载前回读失败，无法确认 {item.BundleId} 是否在设备上，已中止卸载：{ex.Message}";
                LogError(udid, logNote);
                return FailItem(
                    udid,
                    item,
                    CoreText.Format(nameof(CoreText.Queue_Note_UninstallPreReadbackFailedFormat), item.BundleId, ex.Message),
                    logNote: logNote);
            }
        }

        return null;
    }

    /// <summary>步骤 6：清理 /PublicStaging（仅安装；失败不阻断；B-2 顺带取回 AFC 空间结果供步骤 7 复用）。Stop=null 表示继续。</summary>
    private async Task<(bool? Stop, AfcSpaceOutcome? Space)> CleanStagingAsync(string udid, QueueItem item, CancellationToken ct)
    {
        AfcSpaceOutcome? prefetchedSpace = null;
        // 6 清理 /PublicStaging（仅安装；清理失败不阻断）
        if (item.Kind == JobKind.Install)
        {
            SetStatus(udid, item, QueueStatus.Cleaning);
            AfcCleanOutcome clean;
            try
            {
                if (item.ForceInstall)
                {
                    clean = await _afc.CleanStagingAsync(udid, CliLog(udid), ct).ConfigureAwait(false);
                }
                else
                {
                    (clean, prefetchedSpace) = await _afc.CleanAndQuerySpaceAsync(udid, CliLog(udid), ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return (PauseDevice(
                    udid,
                    item,
                    CoreText.Format(nameof(CoreText.Queue_Note_AfcCleanErrorFormat), ex.Message),
                    logNote: "AFC 清理出现问题：" + ex.Message), null);
            }

            if (clean.TimedOut)
                return (PauseDevice(
                    udid,
                    item,
                    CoreText.Queue_Note_AfcCleanTimedOut,
                    disconnect: false,
                    logNote: "AFC 清理超时（可能仍有残留），已暂停该设备队列"), null);
            if (clean.DeviceUnreachable)
                return (PauseDevice(
                    udid,
                    item,
                    clean.Warning is null
                        ? CoreText.Queue_Note_AfcUnreachable
                        : CoreText.Format(nameof(CoreText.Queue_Note_AfcUnreachableDetailFormat), clean.Warning),
                    disconnect: true,
                    logNote: "AFC 未能连接到设备" + (clean.Warning is null ? "" : "：" + clean.Warning)), null);
            if (clean.Warning is not null)
            {
                LogEnd(udid, $"警告：{clean.Warning}（继续安装）");
                lock (GateFor(udid))
                {
                    item.Note = CoreText.Format(nameof(CoreText.Queue_Note_WarningFormat), clean.Warning);
                }
            }
            LogEnd(udid, $"已完成清理，删除 {clean.Removed} 项");
        }

        return (null, prefetchedSpace);
    }

    /// <summary>步骤 7：空间检查（清理之后）。null = 继续。</summary>
    private async Task<bool?> CheckSpaceStepAsync(string udid, QueueItem item, CancellationToken ct, AfcSpaceOutcome? prefetchedSpace = null)
    {
        // 7 空间检查（清理之后，07 §3.1）；强制安装跳过本步骤（2026-11-08 用户定）。
        if (item.Kind == JobKind.Install && item.ForceInstall)
            LogDetail(udid, $"强制安装：跳过空间检查（{DisplayName(item)}）");
        else if (item.Kind == JobKind.Install)
        {
            SetStatus(udid, item, QueueStatus.SpaceCheck);
            var (spaceNote, spaceLogNote) = await CheckSpaceAsync(udid, item, ct, prefetchedSpace).ConfigureAwait(false);
            if (spaceNote is not null)
                return SuspendForSpace(
                    udid,
                    item,
                    spaceNote + "\n" + CoreText.Queue_Note_FreeSpaceAndRetry,
                    logNote: (spaceLogNote ?? spaceNote) + "\n请释放空间后重试");
        }

        return null;
    }

    /// <summary>步骤 8：执行 CLI（安装 / 卸载；含超时、断联、失败后回读确认）。null = 继续。</summary>
    private async Task<bool?> ExecuteCliAsync(string udid, QueueItem item, CancellationToken ct)
    {
        // 8 执行
        if (item.Kind == JobKind.Install)
        {
            SetStatus(udid, item, QueueStatus.Installing);
            LogStart(udid, $"开始安装 {Path.GetFileName(item.FilePath)}");

            var idleTimeoutSeconds = ComputeInstallIdleTimeoutSeconds(item.ExpectedUncompressedBytes, item.FilePath);
            InstallOutcome outcome;
            var percent = new ThrottledProgress<double>(p => RaiseProgress(udid, item, p));
            try
            {
                outcome = await _cli
                    .InstallAsync(
                        udid,
                        item.FilePath!,
                        CliLog(udid, line => OnInstallLine(udid, item, line)),
                        percent,
                        ct,
                        TimeSpan.FromSeconds(idleTimeoutSeconds))
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return FailItem(
                    udid,
                    item,
                    CoreText.Format(nameof(CoreText.Queue_Note_InstallErrorFormat), ex.Message),
                    logNote: "安装出现问题：" + ex.Message);
            }

            if (outcome.TimedOut)
            {
                // 杀完再探测：离线 → 暂停；在线 → 补一次 list --xml 回读确认是否已实际装上（装前未装按存在判，装前已装/未知须版本匹配）。
                var after = await SafeProbeAsync(udid, ct).ConfigureAwait(false);
                if (!after.Present)
                    return PauseDevice(
                        udid,
                        item,
                        CoreText.Queue_Note_InstallTimeoutOffline,
                        disconnect: true,
                        logNote: "安装超时，设备随后离线");
                var confirmed = await TryConfirmInstalledAfterFailureAsync(udid, item, ct).ConfigureAwait(false);
                if (confirmed is not null)
                    return CompleteItem(udid, item, $"安装命令无输出超时（{idleTimeoutSeconds} 秒，已结束进程），但回读已确认安装{confirmed}");
                return FailItem(
                    udid,
                    item,
                    CoreText.Format(nameof(CoreText.Queue_Note_InstallTimeoutFormat), idleTimeoutSeconds),
                    logNote: $"安装超时：{idleTimeoutSeconds} 秒无输出，已结束进程");
            }

            if (!outcome.LooksSuccessful)
            {
                // 失败后必须再探测一次：拔线/掉线也会让 install 以 ERROR 退出，
                // 这种"其实设备不在了"要走 Paused 等重连，不能当普通坏包记 Failed（07 §3.1）。
                var after = await SafeProbeAsync(udid, ct).ConfigureAwait(false);
                var reasonUi = outcome.FirstError ?? CoreText.Format(nameof(CoreText.Queue_Note_ExitCodeFormat), outcome.ExitCode);
                var reasonLog = outcome.FirstError ?? ("退出码 " + outcome.ExitCode);
                if (!after.Present)
                    return PauseDevice(
                        udid,
                        item,
                        CoreText.Format(nameof(CoreText.Queue_Note_DeviceOfflineInstallFormat), reasonUi),
                        disconnect: true,
                        logNote: "设备已离线（安装中断）：" + reasonLog);

                // "其实装好了"：上传中断 / 断联 / 假报错都可能让 CLI 报错但 App 已装上（总览 §6.1）
                var confirmed = await TryConfirmInstalledAfterFailureAsync(udid, item, ct).ConfigureAwait(false);
                if (confirmed is not null)
                    return CompleteItem(udid, item, $"安装出现错误（{reasonLog}），但回读已确认安装{confirmed}");

                return FailItem(
                    udid,
                    item,
                    CoreText.Format(nameof(CoreText.Queue_Note_InstallFailedFormat), reasonUi),
                    logNote: "安装未完成：" + reasonLog);
            }
        }
        else
        {
            SetStatus(udid, item, QueueStatus.Uninstalling);
            LogStart(udid, $"开始卸载 {item.BundleId}");

            UninstallOutcome outcome;
            try
            {
                outcome = await _cli.UninstallAsync(udid, item.BundleId, CliLog(udid), ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return FailItem(
                    udid,
                    item,
                    CoreText.Format(nameof(CoreText.Queue_Note_UninstallErrorFormat), ex.Message),
                    logNote: "卸载出现问题：" + ex.Message);
            }

            if (outcome.TimedOut)
            {
                var after = await SafeProbeAsync(udid, ct).ConfigureAwait(false);
                if (!after.Present)
                    return PauseDevice(
                        udid,
                        item,
                        CoreText.Queue_Note_UninstallTimeoutOffline,
                        disconnect: true,
                        logNote: "卸载超时，设备随后离线");
                var gone = await TryConfirmUninstalledAfterFailureAsync(udid, item, ct).ConfigureAwait(false);
                if (gone)
                    return CompleteItem(udid, item, "卸载命令无输出超时（180 秒，已结束进程），但回读确认已消失");
                return FailItem(
                    udid,
                    item,
                    CoreText.Queue_Note_UninstallTimeout,
                    logNote: "卸载超时：180 秒无输出，已结束进程");
            }

            if (!outcome.LooksSuccessful)
            {
                var after = await SafeProbeAsync(udid, ct).ConfigureAwait(false);
                var reasonUi = outcome.FirstError ?? CoreText.Format(nameof(CoreText.Queue_Note_ExitCodeFormat), outcome.ExitCode);
                var reasonLog = outcome.FirstError ?? ("退出码 " + outcome.ExitCode);
                if (!after.Present)
                    return PauseDevice(
                        udid,
                        item,
                        CoreText.Format(nameof(CoreText.Queue_Note_DeviceOfflineUninstallFormat), reasonUi),
                        disconnect: true,
                        logNote: "设备已离线（卸载中断）：" + reasonLog);

                // 卸载报错但回读确认已消失 → 视为成功（不能只看退出码，总览 §6.3）
                var gone = await TryConfirmUninstalledAfterFailureAsync(udid, item, ct).ConfigureAwait(false);
                if (gone)
                    return CompleteItem(udid, item, $"卸载出现问题（{reasonLog}），但回读确认已消失");

                return FailItem(
                    udid,
                    item,
                    CoreText.Format(nameof(CoreText.Queue_Note_UninstallFailedFormat), reasonUi),
                    logNote: "卸载未完成：" + reasonLog);
            }
        }

        return null;
    }

    /// <summary>步骤 9–10：回读确认 + 完成收尾（返回该条目/设备是否要暂停）。</summary>
    private async Task<bool> VerifyAndCompleteAsync(string udid, QueueItem item, CancellationToken ct)
    {
        // 9 回读确认（B3）：成功判定第三条。未接入时必须明说，不留"假装验证过"。
        if (_readback is null)
        {
            LogDetail(udid, $"回读尚未启用，本次仅按退出码 + ERROR 行判定");
        }
        else
        {
            if (item.Kind == JobKind.Install)
            {
                lock (GateFor(udid))
                {
                    item.InstallPhaseEntered = true;
                }
            }
            SetStatus(udid, item, QueueStatus.Readback);
            var (ok, note, logNote, unknown) = await VerifyByReadbackAsync(udid, item, ct).ConfigureAwait(false);
            if (ok) return CompleteItem(udid, item, logNote ?? note);

            if (unknown)
            {
                // 回读异常不能当"设备上没装"：先探测设备，离线走暂停（置 WasInterrupted），
                // 在线但 3 次回读仍异常：无法验证结果 → 判失败（2026-11-07 用户定）。
                var after = await SafeProbeAsync(udid, ct).ConfigureAwait(false);
                if (!after.Present)
                    return PauseDevice(
                        udid,
                        item,
                        CoreText.Queue_Note_ReadbackOfflineUnknown,
                        disconnect: true,
                        logNote: "回读超时或出现问题，设备已离线（结果未知）");

                return FailItem(
                    udid,
                    item,
                    note ?? CoreText.Queue_Note_VerifyFailed,
                    logNote: logNote ?? "未能验证结果");
            }

            return FailItem(
                udid,
                item,
                note ?? CoreText.Queue_Note_ReadbackNotPassed,
                logNote: logNote ?? "回读确认未通过");
        }

        // 10 完成（本次会话保留显示，完成即从队列删除在 M6 接 DB 时实现）
        return CompleteItem(udid, item, null);
    }

    private enum RecoveryOutcome
    {
        AlreadyInstalled,
        NotInstalled,
        Unknown,
    }

    /// <summary>
    /// 恢复条目（曾被中断）的执行前回读：已装且版本一致 → 直接记完成，不重装（07 §3.5）。
    /// 版本未知时只按 BundleId 判定已装，不推测版本。
    /// </summary>
    private async Task<RecoveryOutcome> TryRecoverAlreadyInstalledAsync(
        string udid, QueueItem item, CancellationToken ct)
    {
        IReadOnlyList<InstalledApp> installed = Array.Empty<InstalledApp>();
        for (var attempt = 1; attempt <= ReadbackAttempts; attempt++)
        {
            try
            {
                _readback!.Invalidate(udid);
                installed = await _readback.ListInstalledAsync(udid, ct, includeDiskUsage: false).ConfigureAwait(false);
                break;
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                LogDetail(udid, $"恢复前回读第 {attempt}/{ReadbackAttempts} 次未完成：{ex.Message}");
                if (attempt >= ReadbackAttempts) return RecoveryOutcome.Unknown;
                await Task.Delay(ReadbackRetryDelay, ct).ConfigureAwait(false);
            }
        }

        RaiseInstalledApps(udid, installed);
        var hit = InstalledAppSet.Find(installed, item.BundleId);
        lock (GateFor(udid))
        {
            item.HadInstalledBefore ??= hit is not null;
        }
        if (hit is null)
        {
            LogDetail(udid, $"恢复前回读：设备上没有 {item.BundleId}，继续安装");
            return RecoveryOutcome.NotInstalled;
        }

        var match = InstalledAppSet.VersionsMatch(hit.Value, item.PackageVersion);
        switch (match)
        {
            case true:
                CompleteItem(udid, item, "上次中断，回读已确认安装，已跳过重试");
                return RecoveryOutcome.AlreadyInstalled;
            case null:
                // 版本未知（ShortVersion / Build 都缺）：只按 BundleId 判定，不推测
                CompleteItem(udid, item, "上次中断，回读确认已装，已跳过重试");
                return RecoveryOutcome.AlreadyInstalled;
            default:
                LogDetail(udid, $"恢复前回读：已装 {hit.Value.Version} ≠ 包版本 {item.PackageVersion}，重装");
                return RecoveryOutcome.NotInstalled;
        }
    }

    /// <summary>
    /// 安装报错/超时后再回读：装前明确未装按存在判定；装前已装或未知（null）须回读版本与包版本一致，避免把旧版误报成功。
    /// </summary>
    private async Task<string?> TryConfirmInstalledAfterFailureAsync(
        string udid, QueueItem item, CancellationToken ct)
    {
        if (_readback is null)
        {
            LogDetail(udid, "未接入回读服务，跳过安装报错后回读确认");
            return null;
        }

        try
        {
            _readback.Invalidate(udid);
            var installed = await _readback.ListInstalledAsync(udid, ct, includeDiskUsage: false).ConfigureAwait(false);
            RaiseInstalledApps(udid, installed);
            var hit = InstalledAppSet.Find(installed, item.BundleId);
            if (hit is null) return null;

            if (item.HadInstalledBefore != false)
            {
                var versionMatch = InstalledAppSet.VersionsMatch(hit.Value, item.PackageVersion);
                if (versionMatch != true)
                {
                    if (versionMatch == false)
                    {
                        lock (GateFor(udid))
                        {
                            item.AutoRetrySuppressed = true;
                        }
                    }
                    var foundVer = hit.Value.VersionKnown ? hit.Value.Version : "版本未知";
                    var beforeText = item.HadInstalledBefore == true ? "已安装" : "未知";
                    LogDetail(udid, $"回读找到 {item.BundleId}（{foundVer}），但装前状态为{beforeText}且未确认匹配包版本 {item.PackageVersion ?? "未知"}，按失败处理" + (versionMatch == false ? "（已禁止自动重试）" : ""));
                    return null;
                }
            }

            return hit.Value.VersionKnown ? $"（版本 {hit.Value.Version}）" : "（版本未知）";
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            LogDetail(udid, $"回读重试未成功：{ex.Message}（按失败处理）");
            return null;
        }
    }

    /// <summary>卸载报错后再回读：应用确实消失返回 true。</summary>
    private async Task<bool> TryConfirmUninstalledAfterFailureAsync(
        string udid, QueueItem item, CancellationToken ct)
    {
        if (_readback is null)
        {
            LogDetail(udid, "未接入回读服务，跳过卸载报错后回读确认");
            return false;
        }

        try
        {
            _readback.Invalidate(udid);
            var installed = await _readback.ListInstalledAsync(udid, ct, includeDiskUsage: false).ConfigureAwait(false);
            RaiseInstalledApps(udid, installed);
            return InstalledAppSet.Find(installed, item.BundleId) is null;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            LogDetail(udid, $"回读重试未成功：{ex.Message}（按失败处理）");
            return false;
        }
    }

    /// <summary>
    /// 回读确认（成功判定第三条）。最多 3 次、间隔 1 s；异常 / 没读到 / 版本不匹配都重试。
    /// 返回 ok + 可写进 Note 的说明；Unknown=true 表示"结果未知"（异常且设备在线/离线）。
    /// </summary>
    private async Task<(bool Ok, string? Note, string? LogNote, bool Unknown)> VerifyByReadbackAsync(
        string udid, QueueItem item, CancellationToken ct)
    {
        string? lastFailure = null;
        string? lastFailureLog = null;
        for (var attempt = 1; attempt <= ReadbackAttempts; attempt++)
        {
            IReadOnlyList<InstalledApp> installed;
            try
            {
                _readback!.Invalidate(udid);
                installed = await _readback.ListInstalledAsync(udid, ct, includeDiskUsage: false).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                LogDetail(udid, $"回读第 {attempt}/{ReadbackAttempts} 次出现问题：{ex.Message}");
                var probe = await SafeProbeAsync(udid, ct).ConfigureAwait(false);
                if (!probe.Present)
                    return (false, CoreText.Queue_Note_ReadbackDeviceOffline, "设备已离线，未能验证结果", true);

                lastFailure = CoreText.Queue_Note_VerifyFailed;
                lastFailureLog = "未能验证结果";
                if (attempt < ReadbackAttempts)
                {
                    await Task.Delay(ReadbackRetryDelay, ct).ConfigureAwait(false);
                    continue;
                }

                return (false, lastFailure, lastFailureLog, true);
            }

            RaiseInstalledApps(udid, installed);
            var hit = InstalledAppSet.Find(installed, item.BundleId);

            if (item.Kind == JobKind.Install)
            {
                if (hit is null)
                {
                    lastFailure = CoreText.Format(nameof(CoreText.Queue_Note_ReadbackNotInstalledFormat), item.BundleId);
                    lastFailureLog = $"未能完成回读确认：设备上未安装 {item.BundleId}";
                    LogDetail(udid, $"回读第 {attempt}/{ReadbackAttempts} 次，未读到 {item.BundleId}");
                }
                else
                {
                    var match = InstalledAppSet.VersionsMatch(hit.Value, item.PackageVersion);
                    if (match == true)
                        return (true, null, "完成回读确认", false);
                    if (match is null)
                        return (true, null, "回读确认已装", false);

                    lock (GateFor(udid))
                    {
                        item.AutoRetrySuppressed = true;   // 立刻置位：后续轮次异常也绕不过
                    }
                    lastFailure = CoreText.Format(nameof(CoreText.Queue_Note_ReadbackVersionMismatchFormat), hit.Value.Version, item.PackageVersion);
                    lastFailureLog = $"设备已装版本 {hit.Value.Version}，与包版本 {item.PackageVersion} 不一致";
                    LogDetail(udid, $"回读第 {attempt}/{ReadbackAttempts} 次版本不一致：{lastFailureLog}");
                }
            }
            else
            {
                if (hit is null)
                    return (true, null, "回读确认已卸载", false);

                lastFailure = CoreText.Format(
                    nameof(CoreText.Queue_Note_ReadbackStillInstalledFormat),
                    item.BundleId,
                    hit.Value.VersionKnown ? hit.Value.Version : CoreText.Common_Unknown);
                lastFailureLog = $"回读确认未完成：{item.BundleId} 仍在（版本 {(hit.Value.VersionKnown ? hit.Value.Version : "未知")}）";
                LogDetail(udid, $"回读第 {attempt}/{ReadbackAttempts} 次仍存在 {item.BundleId}");
            }

            if (attempt < ReadbackAttempts)
                await Task.Delay(ReadbackRetryDelay, ct).ConfigureAwait(false);
        }

        // 已检测到 App 存在但版本不符：终判且禁止自动重装（覆盖安装会 CreatingContainer 清数据）。
        return (false, lastFailure ?? CoreText.Queue_Note_ReadbackIncomplete, lastFailureLog ?? "回读确认未完成", false);
    }

    /// <summary>返回非 null = 空间不足（记失败）；返回 null = 通过或按口径跳过。</summary>
    private async Task<(string? Note, string? LogNote)> CheckSpaceAsync(string udid, QueueItem item, CancellationToken ct, AfcSpaceOutcome? prefetchedSpace = null)
    {
        DiskUsage usage;
        if (prefetchedSpace is { Ok: true } pfSpace)
        {
            // B-2：直接复用 clean-space 同次握手取回的 Media 分区空间，免掉额外 ideviceinfo / AfcHelper 进程启动
            usage = new DiskUsage(true, pfSpace.TotalBytes, pfSpace.FreeBytes, DateTimeOffset.UtcNow);
        }
        else
        {
            try
            {
                usage = await _cli.QueryDiskUsageAsync(udid, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                LogDetail(udid, $"空间查询异常，尝试 AFC 兜底：{ex.GetType().Name}: {ex.Message}");
                usage = DiskUsage.Unknown;
            }

            if (!usage.Ok)
            {
                var fallback = await SafeAfcSpaceAsync(udid, ct).ConfigureAwait(false);
                if (fallback.Ok)
                    usage = new DiskUsage(true, fallback.TotalBytes, fallback.FreeBytes, DateTimeOffset.UtcNow);
            }
        }

        if (!usage.Ok)
        {
            LogDetail(udid, $"取不到可用空间，跳过空间检查（安装仍可能未完成）");
            return (null, null);
        }

        long compressed = 0;
        try { compressed = new FileInfo(item.FilePath!).Length; }
        catch (Exception ex)
        {
            LogDetail(udid, $"读取安装包大小失败：{ex.GetType().Name}: {ex.Message}");
        }

        if (compressed <= 0)
        {
            LogDetail(udid, $"包体积未知，跳过空间检查");
            return (null, null);
        }

        // 空间口径（2026-11-01 实测 + 用户拍板）：需要 = 峰值占用（压缩包 + 解压后）+ 10 MB 余量。
        // 实测（iPhone 5 / DOOM 87.5 MB）：安装段峰值下降 173.68 MB ≈ staging 87.57 + 已装 87.57，
        // 卸载归还后可用回到起点；用 zip 的 AppSize（91.58 MB）算峰值是安全上界。
        // B-2：后台已拿到真实磁盘压缩包体积，统一按 PeakBytes(compressed, expected) 计算，
        // 避免入队未提供 fileSizeBytes 时沿用缺少压缩包体积的旧 PeakBytes。
        var expected = item.ExpectedUncompressedBytes is > 0 ? item.ExpectedUncompressedBytes.Value : (long?)null;
        var peak = QueueSpaceProjectionCalculator.PeakBytes(compressed, expected);
        var required = peak + SpaceMarginBytes;

        if (expected is null)
        {
            // 包没深解析成功（解析失败 / 刚添加还没解析）：按压缩 ×2 保守估算，并记一条警告
            LogDetail(udid, $"解压体积未知（该包未深解析成功），按压缩 × 2 保守估算 {FormatBytes(peak)}");
        }
        else
        {
            LogDetail(udid, $"空间检查：峰值 {FormatBytes(peak)}（压缩 {FormatBytes(compressed)} + 解压 {FormatBytes(expected.Value)}）" +
                        $" + 余量 {FormatBytes(SpaceMarginBytes)} = 需要 {FormatBytes(required)}，可用 {FormatBytes(usage.FreeBytes)}");
        }

        if (usage.FreeBytes < required)
        {
            var detailUi = expected is null
                ? CoreText.Queue_Note_SpaceDetailEstimated
                : CoreText.Format(nameof(CoreText.Queue_Note_SpaceDetailExactFormat), FormatBytes(compressed), FormatBytes(expected.Value));
            var detailLog = expected is null
                ? "（解压未知，按压缩 × 2 估算）"
                : $"（压缩 {FormatBytes(compressed)} + 解压 {FormatBytes(expected.Value)}）";
            return (
                CoreText.Format(nameof(CoreText.Queue_Note_SpaceInsufficientFormat), FormatBytes(usage.FreeBytes), FormatBytes(required), detailUi),
                $"空间不足：可用 {FormatBytes(usage.FreeBytes)}，需要 {FormatBytes(required)}" + detailLog);
        }

        return (null, null);
    }

    private async Task<AfcSpaceOutcome> SafeAfcSpaceAsync(string udid, CancellationToken ct)
    {
        try
        {
            var outcome = await _afc.QuerySpaceAsync(udid, ct, CliLog(udid)).ConfigureAwait(false);
            if (!outcome.Ok)
            {
                var reason = outcome.DeviceUnreachable
                    ? "设备不可达"
                    : (outcome.Error ?? (outcome.TimedOut ? "查询超时" : "未知原因"));
                LogDetail(udid, $"AFC 空间查询未返回有效容量：{reason}");
            }
            return outcome;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            LogDetail(udid, $"AFC 空间查询异常：{ex.GetType().Name}: {ex.Message}");
            return new AfcSpaceOutcome(true, false, 0, 0, "AFC 空间查询异常");
        }
    }

    private async Task<DeviceProbe> SafeProbeAsync(string udid, CancellationToken ct)
    {
        try
        {
            return await _cli.ProbeAsync(udid, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            LogDetail(udid, $"设备探测异常，按离线处理：{ex.GetType().Name}: {ex.Message}");
            return DeviceProbe.Missing;
        }
    }

    // ── 结果分支 ──────────────────────────────────────────────────────────────

    /// <summary>
    /// 执行前检查源文件：返回 null = 可用；否则返回失败原因。
    /// 判据是"存在 + 可读"：被占用（IOException）等 200 ms 重试一次——杀软/索引偶发占用不该判死。
    /// 等待可取消（审核 P2-1：原来是不带取消的 Thread.Sleep）。
    /// </summary>
    private async Task<(string? Note, string? LogNote)> CheckPackageFileAsync(string? path, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (CoreText.Queue_Note_NoFilePath, "没有文件路径");
        if (!File.Exists(path))
            return (CoreText.Queue_Note_SourceFileMissing, "源文件已不存在（已删除或移动）");

        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var _ = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                return (null, null);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 0)
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                    continue;
                }

                return (
                    CoreText.Format(nameof(CoreText.Queue_Note_SourceFileUnusableFormat), ex.Message),
                    "源文件不可用（被占用或无读取权限）：" + ex.Message);
            }
        }

        return (null, null);
    }

    /// <summary>失败自动再入队：删旧行，同参数加入新行；返回 false = 无法入队（按终判失败）。</summary>
    private bool TryAutoRequeueFailed(string udid, QueueItem failed)
    {
        if (!_queues.TryGetValue(udid, out var list)) return false;

        QueueItem retry;
        int attempt;
        string displayName;
        lock (GateFor(udid))
        {
            if (!list.Contains(failed) || failed.Status != QueueStatus.Failed) return false;
            attempt = failed.AutoRetryCount + 1;
            var isSuspended = _suspended.ContainsKey(udid);
            retry = new QueueItem
            {
                Udid = failed.Udid,
                Kind = failed.Kind,
                BundleId = failed.BundleId,
                FilePath = failed.FilePath,
                PackageKey = failed.PackageKey,
                PackageVersion = failed.PackageVersion,
                PackageMinOs = failed.PackageMinOs,
                PackageDisplayName = failed.PackageDisplayName,
                PackageOriginText = failed.PackageOriginText,
                PackageDeviceFamilyText = failed.PackageDeviceFamilyText,
                ForceInstall = failed.ForceInstall,
                ExpectedUncompressedBytes = failed.ExpectedUncompressedBytes,
                PeakBytes = failed.PeakBytes,
                FinalBytes = failed.FinalBytes,
                HadInstalledBefore = failed.HadInstalledBefore,
                Status = isSuspended ? QueueStatus.Suspended : QueueStatus.Pending,
                Note = isSuspended
                    ? CoreText.Queue_Note_Suspended
                    : CoreText.Format(nameof(CoreText.Queue_Note_RetryAttemptFormat), attempt),
                AutoRetryCount = attempt,
                OrderIndex = 0,
            };

            list.Remove(failed);
            retry.OrderIndex = NextOrderIndex(list);
            list.Add(retry);
            ReorderPending(list);
            Interlocked.Increment(ref _version);
            displayName = DisplayName(failed);
        }

        LogEnd(udid, $"自动重试：{displayName} 第{attempt}次尝试（原失败行已移除）");
        RaiseJobRemoved(udid, failed.Id);
        RaiseJobAdded(udid, retry);
        return true;
    }

    private bool FailItem(string udid, QueueItem item, string note, bool suppressAutoRetry = false, string? logNote = null)
    {
        JobKind kind;
        string displayName;
        lock (GateFor(udid))
        {
            if (suppressAutoRetry)
                item.AutoRetrySuppressed = true;
            item.Note = note;
            item.Status = QueueStatus.Failed;
            kind = item.Kind;
            displayName = DisplayName(item);
            Interlocked.Increment(ref _version);
        }

        _events.Report(new JobStatusEvent(udid, item.Id, QueueStatus.Failed, note, item.BundleId, kind));
        LogError(udid, $"{displayName} 未完成：{logNote ?? note}（继续下一个）");
        return false;
    }

    /// <summary>
    /// 空间不足：暂停设备队列，等用户腾出空间后点继续（2026-11-07 用户定）。
    /// 不标 WasInterrupted：尚未上传，不是中断恢复场景。
    /// </summary>
    private bool SuspendForSpace(string udid, QueueItem item, string note, string? logNote = null)
    {
        var list = _queues.GetOrAdd(udid, _ => new List<QueueItem>());
        var transitions = new List<(Guid Id, string? Note, string BundleId, JobKind Kind)>();
        JobKind itemKind;
        lock (GateFor(udid))
        {
            // 空间不足属于队列级挂起：所有等待任务转灰色挂起，等用户腾出空间后点继续。
            _suspended[udid] = 1;
            _resumeRequests.TryRemove(udid, out _);
            foreach (var pending in list.Where(x => x.Status == QueueStatus.Pending))
            {
                pending.Status = QueueStatus.Suspended;
                pending.SuspendedByDisconnect = false;
                pending.Note = CoreText.Queue_Note_Suspended;
                transitions.Add((pending.Id, pending.Note, pending.BundleId, pending.Kind));
            }

            item.Note = note;
            item.Status = QueueStatus.Suspended;
            itemKind = item.Kind;
            Interlocked.Increment(ref _version);
        }

        foreach (var t in transitions)
        {
            _events.Report(new JobStatusEvent(udid, t.Id, QueueStatus.Suspended, t.Note, t.BundleId, t.Kind));
        }

        _events.Report(new JobStatusEvent(udid, item.Id, QueueStatus.Suspended, note, item.BundleId, itemKind));
        RaiseRunState(udid, QueueRunState.Suspended, note);
        LogEnd(udid, $"已挂起：{logNote ?? note}");
        return true;
    }

    /// <summary>设备级问题：标 Paused，返回 true 让泵停住等用户点继续。</summary>
    private bool PauseDevice(string udid, QueueItem item, string note, bool disconnect = false, string? logNote = null)
    {
        JobKind itemKind;
        var suspendedItems = new List<(Guid Id, string? Note, string BundleId, JobKind Kind)>();
        lock (GateFor(udid))
        {
            item.Note = note;
            // 标记"被中断过"：用户点继续后要先回读确认是否其实已经装好了（07 §3.5）
            item.WasInterrupted = true;
            item.Status = QueueStatus.Paused;
            itemKind = item.Kind;

            if (disconnect && _queues.TryGetValue(udid, out var list))
            {
                foreach (var pending in list.Where(x => x.Status == QueueStatus.Pending))
                {
                    pending.Status = QueueStatus.Suspended;
                    pending.SuspendedByDisconnect = true;
                    pending.Note = CoreText.Queue_Note_SuspendedByDisconnect;
                    suspendedItems.Add((pending.Id, pending.Note, pending.BundleId, pending.Kind));
                }
            }

            Interlocked.Increment(ref _version);
        }

        _events.Report(new JobStatusEvent(udid, item.Id, QueueStatus.Paused, note, item.BundleId, itemKind));
        foreach (var t in suspendedItems)
        {
            _events.Report(new JobStatusEvent(udid, t.Id, QueueStatus.Suspended, t.Note, t.BundleId, t.Kind));
        }

        RaiseRunState(udid, QueueRunState.Paused, note);
        LogEnd(udid, $"已暂停：{logNote ?? note}（点“继续”重试）");
        return true;
    }

    /// <summary>
    /// 成功收尾：状态 Done + 进度 100%。**成功不再保留备注**（2026-11-08 用户定：
    /// 完成只显示“完成”，版本交给版本列，只有失败才提示）。
    /// </summary>
    private bool CompleteItem(string udid, QueueItem item, string? note)
    {
        JobKind kind;
        string displayName;
        lock (GateFor(udid))
        {
            item.Percent = 100;
            item.Note = null;
            item.Status = QueueStatus.Done;
            kind = item.Kind;
            displayName = DisplayName(item);
            Interlocked.Increment(ref _version);
        }

        _events.Report(new JobProgressEvent(udid, item.Id, 100));
        _events.Report(new JobStatusEvent(udid, item.Id, QueueStatus.Done, null, item.BundleId, kind));
        LogEnd(udid, $"完成 {displayName}" + (note is null ? "" : $"（{note}）"));
        return false;
    }

    private void SetStatus(string udid, QueueItem item, QueueStatus status, string? note = null)
    {
        string? finalNote;
        JobKind kind;
        lock (GateFor(udid))
        {
            Interlocked.Increment(ref _version);
            item.Status = status;
            if (note is not null) item.Note = note;
            finalNote = item.Note;
            kind = item.Kind;
        }

        _events.Report(new JobStatusEvent(udid, item.Id, status, finalNote, item.BundleId, kind));
    }

    private void RaiseInstalledApps(string udid, IReadOnlyList<InstalledApp> apps)
        => _events.Report(new InstalledAppsEvent(udid, apps));

    private void RaiseJobAdded(string udid, QueueItem item)
        => _events.Report(new JobAddedEvent(udid, item));

    private void RaiseJobRemoved(string udid, Guid jobId)
        => _events.Report(new JobRemovedEvent(udid, jobId));

    private void RaiseProgress(string udid, QueueItem item, double percent)
    {
        lock (GateFor(udid))
        {
            item.Percent = percent;
        }
        _events.Report(new JobProgressEvent(udid, item.Id, percent));
    }

    private void RaiseRunState(string udid, QueueRunState state, string? note)
        => _events.Report(new DeviceRunStateEvent(udid, state, note));

    private static string DisplayName(QueueItem item)
        => item.Kind == JobKind.Install
            ? Path.GetFileName(item.FilePath ?? item.BundleId)
            : item.BundleId;

    internal static string FormatBytes(long bytes)
        => IdeviceShared.ByteSizeFormatter.FormatCompact(bytes);
}

/// <summary>进度节流：同一任务合并到 10 次/秒（01 §6.3）；阶段切换不走这里，立即上报。</summary>
internal sealed class ThrottledProgress<T> : IProgress<T>
{
    private readonly Action<T> _sink;
    private readonly long _intervalStopwatchTicks;
    private long _lastTicks = -1;
    private readonly object _gate = new();

    public ThrottledProgress(Action<T> sink, int intervalMs = 100)
    {
        _sink = sink;
        _intervalStopwatchTicks = Math.Max(0L, (long)(intervalMs * (System.Diagnostics.Stopwatch.Frequency / 1000.0)));
    }

    public void Report(T value)
    {
        lock (_gate)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_lastTicks >= 0 && now - _lastTicks < _intervalStopwatchTicks) return;
            _lastTicks = now;
        }
        _sink(value);
    }
}

namespace IdeviceGui.Services;

using IdeviceGui.Core;
using IdeviceGui.Services.Diagnostics;
using IdeviceShared;

// ─────────────────────────────────────────────────────────────────────────────
// 契约层：队列状态机、进程封装、AFC helper、回读 之间只通过这些类型交互。
// 目的：B1+B2 并行开发时各实现方只依赖本文件，互不改对方的文件。
// 定义来源：docs/07 §3.1（状态代号）、§3.3（超时）、§3.4（空间）、
//           docs/10 §3.1（AfcHelper 协议）、docs/02 §3（设备字段）。
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>队列任务种类。与 07 §3.1 的 Kind 列一致。</summary>
internal enum JobKind
{
    Install,
    Uninstall,
}

/// <summary>
/// 队列状态。代号与 07 §3.1 完全一致（将来直接写 DB 的 Status 列），
/// 界面中文文案由 <see cref="QueueStatusText"/> 单独映射，不在枚举里混文案。
/// </summary>
internal enum QueueStatus
{
    Pending,
    VerifyDevice,
    Precheck,
    Cleaning,
    SpaceCheck,
    Installing,
    Uninstalling,
    Readback,
    Paused,
    Failed,

    /// <summary>用户取消（2026-11-01）：未开始 / 上传中断 → 已取消，不算失败；安装中的取消走「装完自动卸载」。</summary>
    Cancelled,

    /// <summary>
    /// 回读结果未知（命令异常/超时，且设备仍在线）。
    /// **2026-11-07 起已不可达**：回读异常 3 次后直接 Failed；枚举保留以稳定状态编号与旧数据兼容。
    /// </summary>
    NeedsConfirm,

    /// <summary>队列级软挂起（2026-11-07）：任务尚未开始，继续时直接回 Pending，不触发中断恢复回读。</summary>
    Suspended,

    /// <summary>仅内存态：本次会话内保留的"完成"显示，完成不写库（07 §3.1）。</summary>
    Done,
}

/// <summary>队列状态的界面文案映射。界面只绑定这里的结果。</summary>
internal static class QueueStatusText
{
    public static string ToText(this QueueStatus status) => status switch
    {
        QueueStatus.Pending => CoreText.Queue_Status_Pending,
        QueueStatus.VerifyDevice => CoreText.Queue_Status_Precheck,
        QueueStatus.Precheck => CoreText.Queue_Status_Precheck,
        QueueStatus.Cleaning => CoreText.Queue_Status_Cleaning,
        QueueStatus.SpaceCheck => CoreText.Queue_Status_Cleaning,
        QueueStatus.Installing => CoreText.Queue_Status_Installing,
        QueueStatus.Uninstalling => CoreText.Queue_Status_Uninstalling,
        QueueStatus.Readback => CoreText.Queue_Status_Readback,
        QueueStatus.Paused => CoreText.Queue_Status_Paused,
        QueueStatus.Failed => CoreText.Queue_Status_Failed,
        QueueStatus.NeedsConfirm => CoreText.Queue_Status_NeedsConfirm,
        QueueStatus.Suspended => CoreText.Queue_Status_Suspended,
        QueueStatus.Done => CoreText.Queue_Status_Done,
        QueueStatus.Cancelled => CoreText.Queue_Status_Cancelled,
        _ => CoreText.Common_Unknown,
    };

    /// <summary>固定中文日志状态名（文件日志不随 UI 语言切换）。</summary>
    public static string ToChineseLogText(this QueueStatus status) => status switch
    {
        QueueStatus.Pending => "等待中",
        QueueStatus.VerifyDevice => "前置检查",
        QueueStatus.Precheck => "前置检查",
        QueueStatus.Cleaning => "清理中",
        QueueStatus.SpaceCheck => "清理中",
        QueueStatus.Installing => "安装中",
        QueueStatus.Uninstalling => "卸载中",
        QueueStatus.Readback => "回读中",
        QueueStatus.Paused => "已暂停",
        QueueStatus.Failed => "失败",
        QueueStatus.NeedsConfirm => "需确认",
        QueueStatus.Suspended => "已挂起",
        QueueStatus.Done => "完成",
        QueueStatus.Cancelled => "已取消",
        _ => "未知",
    };
}

/// <summary>一台设备队列（泵）的整体运行态。与单个任务的 <see cref="QueueStatus"/> 不同层。</summary>
internal enum QueueRunState
{
    Idle,
    Running,
    Paused,
    Suspended,
    Offline,
}

internal static class QueueRunStateText
{
    public static string ToText(this QueueRunState state) => state switch
    {
        QueueRunState.Idle => CoreText.Queue_RunState_Idle,
        QueueRunState.Running => CoreText.Queue_RunState_Running,
        QueueRunState.Paused => CoreText.Queue_RunState_Paused,
        QueueRunState.Suspended => CoreText.Queue_RunState_Suspended,
        QueueRunState.Offline => CoreText.Queue_RunState_Offline,
        _ => CoreText.Common_Unknown,
    };
}

/// <summary>一次设备探测的结果。字段名对齐 ideviceinfo 的键（总览 §6.9）。</summary>
internal readonly record struct DeviceProbe(
    bool Present,
    string Name,
    string ProductType,
    string Version,
    string CpuArch,
    string Build = "",
    string Color = "",
    string Ecid = "",
    string Serial = "",
    string ModelNumber = "",
    string HardwareModel = "",
    bool IsUnsupportedLegacyProtocol = false,
    string ProtocolVersion = "")
{
    public static DeviceProbe Missing => new(false, "", "", "", "");

    /// <summary>
    /// 识别为早期 Protocol v1（如 iPhone OS 1.x）且 lockdown SSL 握手失败的不支持设备。
    /// 保持 <see cref="Present"/> 为 false，确保队列/备份/CLI 既有 fail-closed 逻辑零回归。
    /// </summary>
    public static DeviceProbe UnsupportedLegacy(string name, string protocolVersion = "1")
        => new(false, name ?? "", "", "", "", IsUnsupportedLegacyProtocol: true, ProtocolVersion: protocolVersion ?? "");
}

/// <summary>磁盘容量。<see cref="Ok"/> 为 false 时两个字节数无意义。</summary>
internal readonly record struct DiskUsage(
    bool Ok,
    long TotalBytes,
    long FreeBytes,
    DateTimeOffset CapturedUtc = default)
{
    public static DiskUsage Unknown => new(false, 0, 0);
}

/// <summary>
/// ideviceinstaller install 的结果。超时被杀是独立情况：
/// 杀完必须再探测设备——离线则暂停队列，在线则记失败继续（07 §3.3）。
/// </summary>
internal readonly record struct InstallOutcome(
    int ExitCode,
    bool HasErrorLine,
    string? FirstError,
    bool TimedOut)
{
    /// <summary>B1 阶段为 2/3 条判定（退出码 + 无 ERROR 行）；回读在 B3 接入。</summary>
    public bool LooksSuccessful => !TimedOut && ExitCode == 0 && !HasErrorLine;
}

internal readonly record struct UninstallOutcome(
    int ExitCode,
    bool HasErrorLine,
    string? FirstError,
    bool TimedOut)
{
    /// <summary>
    /// 注意：这只是"CLI 没报错"，不是最终成功判定。iOS 6/7 卸载不存在的 App 会返回 0（假成功），
    /// 真正的判定要靠回读（07 §3.6、总览 §6.3）；B3 之前该缺口明确记录在进度文档里。
    /// </summary>
    public bool LooksSuccessful => !TimedOut && ExitCode == 0 && !HasErrorLine;
}

/// <summary>
/// AFC helper（AfcHelper.exe）执行清理的结果。
/// TimedOut 仅暂停该设备队列（不判设备掉线）；DeviceUnreachable 暂停并标记断开（07 §3.3）。
/// </summary>
internal readonly record struct AfcCleanOutcome(
    int Removed,
    bool DeviceUnreachable,
    bool TimedOut,
    string? Warning);

internal readonly record struct AfcSpaceOutcome(
    bool DeviceUnreachable,
    bool TimedOut,
    long TotalBytes,
    long FreeBytes,
    string? Error)
{
    public bool Ok => !DeviceUnreachable && !TimedOut && Error is null;
}

/// <summary>AFC2 传输进度快照（由 <c>progress=files:bytes</c> 解析并按 100 ms 节流上报）。</summary>
internal readonly record struct AfcProgressSnapshot(int Files, long Bytes);

internal readonly record struct AfcProbeOutcome(
    bool DeviceUnreachable,
    bool TimedOut,
    bool Afc2,
    bool HouseArrest,
    string Channel,
    string? Error)
{
    public bool Ok => !DeviceUnreachable && !TimedOut && Error is null;
}

internal sealed record AfcBackupDataRequest(
    string Udid,
    string RemoteContainerRoot,
    string LocalOutDir,
    bool IncludeCaches,
    string Channel = AfcBackupContracts.ChannelAuto,
    string? BundleId = null,
    string? AppName = null,
    string? ShortVersion = null,
    string? BundleVersion = null,
    string? DeviceModel = null,
    string? IosVersion = null,
    bool FlushToDisk = true);

internal readonly record struct AfcBackupDataOutcome(
    bool DeviceUnreachable,
    bool TimedOut,
    string Channel,
    int Files,
    long Bytes,
    int SkippedLinks,
    string ManifestPath,
    string? Error)
{
    public bool Ok => !DeviceUnreachable && !TimedOut && Error is null;
}

internal sealed record AfcRestoreDataRequest(
    string Udid,
    string RemoteContainerRoot,
    string LocalBackupDir,
    bool ClearBeforeRestore,
    string Channel = AfcBackupContracts.ChannelAuto,
    string? BundleId = null);

internal readonly record struct AfcRestoreDataOutcome(
    bool DeviceUnreachable,
    bool TimedOut,
    string Channel,
    int Files,
    long Bytes,
    int SkippedLinks,
    int Cleared,
    int Verified,
    string? Error)
{
    public bool Ok => !DeviceUnreachable && !TimedOut && Error is null;
}

internal sealed record AfcExtractIpaRequest(
    string Udid,
    string RemoteAppPath,
    string LocalIpaPath,
    string? RemoteContainerRoot = null,
    string Channel = AfcBackupContracts.ChannelAuto,
    string? BundleId = null);

internal readonly record struct AfcExtractIpaOutcome(
    bool DeviceUnreachable,
    bool TimedOut,
    string Channel,
    int Files,
    long Bytes,
    int SkippedLinks,
    string IpaPath,
    string? Error)
{
    public bool Ok => !DeviceUnreachable && !TimedOut && Error is null;
}

internal sealed record AfcListDirRequest(
    string Udid,
    string RemotePath,
    string Channel = AfcBackupContracts.ChannelAfc,
    string? BundleId = null);

internal sealed record AfcListDirOutcome(
    bool Success,
    bool DeviceUnreachable,
    bool TimedOut,
    string Channel,
    string RemotePath,
    IReadOnlyList<AfcBrowseEntry> Entries,
    bool Truncated,
    string Error);

internal sealed record AfcPullPathRequest(
    string Udid,
    string RemotePath,
    string LocalOutPath,
    string Channel = AfcBackupContracts.ChannelAfc,
    string? BundleId = null);

internal sealed record AfcPullPathOutcome(
    bool Success,
    bool DeviceUnreachable,
    bool TimedOut,
    string Channel,
    int Files,
    long Bytes,
    int SkippedLinks,
    string LocalOutPath,
    string Error);

/// <summary>设备上已安装的一个 App。版本"未知"是合法结果（总览 §6.10）；体积单位字节，未知为 null。</summary>
internal readonly record struct InstalledApp(
    string BundleId,
    string Version,
    bool VersionKnown,
    string DisplayName = "",
    long? AppSizeBytes = null,
    long? DataSizeBytes = null,
    string ApplicationType = "",
    string AppPath = "",
    string Executable = "");

/// <summary>
/// CLI 子进程封装。所有方法异步、可取消，内部负责"无输出判卡死 + 超时杀进程树"。
/// 实现：CliRunner（Services/CliRunner 的实现方负责）。
/// </summary>
internal interface ICliRunner
{
    /// <summary>idevice_id -l；超时 5 s，超时视为离线（返回空列表）。</summary>
    Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct);

    /// <summary>ideviceinfo 探测；超时 15 s，超时视为设备无响应。</summary>
    Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct);

    /// <summary>调用方刚通过 <see cref="ListUdidsAsync"/> 确认设备在线时的快速探测（跳过重复 ListUdidsAsync）。</summary>
    Task<DeviceProbe> ProbeKnownPresentAsync(string udid, CancellationToken ct) => ProbeAsync(udid, ct);

    /// <summary>安装。超时判据按包体积动态放宽（默认 180 s 无新输出，大包 300/600 s），不是总时长（07 §3.3）。</summary>
    Task<InstallOutcome> InstallAsync(
        string udid,
        string ipaPath,
        IProgress<string>? log,
        IProgress<double>? percent,
        CancellationToken ct,
        TimeSpan? idleTimeout = null);

    /// <summary>卸载。退出码只作参考（iOS 6/7 假成功），B3 起由回读兜底。</summary>
    Task<UninstallOutcome> UninstallAsync(
        string udid,
        string bundleId,
        IProgress<string>? log,
        CancellationToken ct);

    /// <summary>ideviceinfo -q com.apple.disk_usage 取 TotalDataCapacity / TotalDataAvailable。</summary>
    Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct);

    /// <summary>ideviceinfo -q com.apple.mobile.battery 取实时电量 / 充电状态（99–251 ms）。</summary>
    Task<BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct);

    /// <summary>idevicediagnostics diagnostics GasGauge 取电池健康（161–309 ms）。</summary>
    Task<BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct);

    /// <summary>idevicediagnostics ioregentry AppleARMPMUCharger 取电池生产商 / 序列号（仅 iOS 8+ 有节点）。</summary>
    Task<BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct);

    /// <summary>
    /// `ideviceinstaller -u &lt;udid&gt; list --xml`，返回**原始 XML 文本**（plist 数组），
    /// 解析交给 ReadbackService（保持可测、可脱离进程单测）。
    /// 超时 30 s（07 §3.3：结果未知 → 标"需确认"）；超时 / 启动失败 / 退出码非 0 → 返回 null。
    /// </summary>
    Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct);

    /// <summary>两段回读重载：<paramref name="includeDiskUsage"/> 为 false 时跳过 <c>StaticDiskUsage</c>/<c>DynamicDiskUsage</c>。</summary>
    Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct, bool includeDiskUsage)
        => ListInstalledXmlAsync(udid, ct);
}

/// <summary>
/// AFC 独立进程封装。主程序不直接 P/Invoke AFC（总览 §6.4）。
/// 实现：AfcHelperRunner（clean 180 s 总时长 + 60 s 无输出；space 30 s 总时长 + 15 s 无输出；超时杀进程树）。
/// </summary>
internal interface IAfcHelper
{
    /// <summary>清空设备 /PublicStaging。清理失败不阻断安装，只记警告（07 §3.2）。</summary>
    Task<AfcCleanOutcome> CleanStagingAsync(string udid, IProgress<string>? log, CancellationToken ct);

    /// <summary>读设备可用空间（AFC FSTotalBytes / FSFreeBytes），作为 ideviceinfo 的兜底（02 §3）。</summary>
    Task<AfcSpaceOutcome> QuerySpaceAsync(string udid, CancellationToken ct, IProgress<string>? log = null);

    /// <summary>
    /// B-2 合并操作：单次进程启动 + 单次 lockdown 握手完成清理与空间查询。
    /// 默认实现向后兼容只调 <see cref="CleanStagingAsync"/>（Space 返回 null，调用方回退原查询链路）。
    /// </summary>
    async Task<(AfcCleanOutcome Clean, AfcSpaceOutcome? Space)> CleanAndQuerySpaceAsync(
        string udid,
        IProgress<string>? log,
        CancellationToken ct)
        => (await CleanStagingAsync(udid, log, ct).ConfigureAwait(false), null);

    /// <summary>探测设备 AFC2 / house_arrest 通道可用性（docs/19 §5.1）。</summary>
    Task<AfcProbeOutcome> ProbeAfc2Async(
        string udid,
        string? bundleId,
        IProgress<string>? log,
        CancellationToken ct)
        => Task.FromResult(new AfcProbeOutcome(false, false, false, false, AfcBackupContracts.ChannelNone, "当前 IAfcHelper 实现不支持 probe-afc2"));

    /// <summary>备份单个应用沙盒数据到本地自描述目录（docs/19 §5.2）。</summary>
    Task<AfcBackupDataOutcome> BackupDataAsync(
        AfcBackupDataRequest request,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct)
        => Task.FromResult(new AfcBackupDataOutcome(false, false, "", 0, 0, 0, "", "当前 IAfcHelper 实现不支持 backup-data"));

    /// <summary>从本地备份目录恢复单个应用沙盒数据（docs/19 §5.3）。</summary>
    Task<AfcRestoreDataOutcome> RestoreDataAsync(
        AfcRestoreDataRequest request,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct)
        => Task.FromResult(new AfcRestoreDataOutcome(false, false, "", 0, 0, 0, 0, 0, "当前 IAfcHelper 实现不支持 restore-data"));

    /// <summary>从设备 Bundle 容器提取未解密 IPA（docs/19 §5.4）。</summary>
    Task<AfcExtractIpaOutcome> ExtractIpaAsync(
        AfcExtractIpaRequest request,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct)
        => Task.FromResult(new AfcExtractIpaOutcome(false, false, "", 0, 0, 0, "", "当前 IAfcHelper 实现不支持 extract-ipa"));

    /// <summary>批量探测设备已安装应用的 Mach-O cryptid 与来源文件（embedded.mobileprovision / SC_Info/）。</summary>
    Task<AfcInspectAppsOutcome> InspectAppsAsync(
        string udid,
        IReadOnlyList<AfcInspectAppRequest> apps,
        IProgress<string>? log,
        CancellationToken ct)
        => Task.FromResult(new AfcInspectAppsOutcome(false, false, false, Array.Empty<AfcInspectAppResult>(), null));

    /// <summary>只读列举远端 AFC/AFC2/house_arrest 目录条目。</summary>
    Task<AfcListDirOutcome> ListDirectoryAsync(
        AfcListDirRequest request,
        IProgress<string>? log,
        CancellationToken ct)
        => Task.FromResult(new AfcListDirOutcome(false, false, false, request.Channel, request.RemotePath, Array.Empty<AfcBrowseEntry>(), false, "当前 IAfcHelper 实现不支持 list-dir"));

    /// <summary>只读导出远端 AFC/AFC2/house_arrest 文件或目录到本地。</summary>
    Task<AfcPullPathOutcome> PullPathAsync(
        AfcPullPathRequest request,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct)
        => Task.FromResult(new AfcPullPathOutcome(false, false, false, request.Channel, 0, 0, 0, request.LocalOutPath, "当前 IAfcHelper 实现不支持 pull-path"));
}

internal sealed record AfcInspectAppRequest(string BundleId, string AppPath, string Executable);

internal sealed record AfcInspectAppResult(
    string BundleId,
    MachOCryptState CryptState,
    bool HasEmbeddedProvision,
    bool HasScInfo,
    string Detail,
    string? PurchaserAppleId = null,
    string? PurchaseDate = null,
    string? Archs = null);

internal readonly record struct AfcInspectAppsOutcome(
    bool DeviceUnreachable,
    bool TimedOut,
    bool Afc2Available,
    IReadOnlyList<AfcInspectAppResult> Apps,
    string? Error)
{
    public bool Ok => !DeviceUnreachable && !TimedOut && Error is null;
}

/// <summary>
/// 回读服务：ideviceinstaller list --xml（总览 §6.10）。
/// 负责解析 + 按 UDID 缓存；安装 / 卸载 / 刷新设备之后调用 <see cref="Invalidate"/> 丢弃缓存。
/// </summary>
internal interface IReadbackService
{
    Task<IReadOnlyList<InstalledApp>> ListInstalledAsync(string udid, CancellationToken ct);

    /// <summary>两段回读重载：<paramref name="includeDiskUsage"/> 为 false 时只读包名/显示名/版本（供队列核验与首段列表秒出）。</summary>
    Task<IReadOnlyList<InstalledApp>> ListInstalledAsync(string udid, CancellationToken ct, bool includeDiskUsage)
        => ListInstalledAsync(udid, ct);

    /// <summary>安装 / 卸载 / 刷新设备之后丢弃该设备的回读缓存，下次强制重新读。</summary>
    void Invalidate(string udid);
}

/// <summary>已安装集合的查询辅助（BundleId 不区分大小写）。</summary>
internal static class InstalledAppSet
{
    public static Dictionary<string, InstalledApp>? ToLookup(IReadOnlyList<InstalledApp>? apps)
    {
        if (apps is null || apps.Count == 0) return null;
        var map = new Dictionary<string, InstalledApp>(apps.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
        {
            if (!string.IsNullOrWhiteSpace(app.BundleId))
                map.TryAdd(app.BundleId, app);
        }
        return map;
    }

    public static InstalledApp? Find(IReadOnlyList<InstalledApp>? apps, string bundleId)
    {
        if (apps is null || string.IsNullOrWhiteSpace(bundleId)) return null;
        foreach (var app in apps)
        {
            if (string.Equals(app.BundleId, bundleId, StringComparison.OrdinalIgnoreCase)) return app;
        }
        return null;
    }

    /// <summary>版本比较：任一侧未知则返回 null（调用方按"版本未知"处理，不判不一致）。</summary>
    public static bool? VersionsMatch(InstalledApp installed, string? packageVersion)
    {
        if (!installed.VersionKnown || string.IsNullOrWhiteSpace(packageVersion)) return null;
        return string.Equals(installed.Version.Trim(), packageVersion.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}

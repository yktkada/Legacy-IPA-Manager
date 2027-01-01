namespace IdeviceShared;

/// <summary>
/// 设备探测 / AFC 子进程超时口径的唯一真源（07 §3.3 / docs/19 §2.1）。
/// 主程序 <c>CliRunner</c>、<c>AfcHelperRunner</c>、<c>LimCli</c> 与 <c>CyDownload.Core</c> 的
/// <c>ProcessDeviceToolRunner</c> 统一引用，避免多处硬编码漂移。
/// </summary>
public static class DeviceToolTimeouts
{
    /// <summary><c>idevice_id -l</c> 设备列表超时（07 §3.3：5 s）。</summary>
    public static readonly TimeSpan DeviceListTimeout = TimeSpan.FromSeconds(5);

    /// <summary><c>ideviceinfo</c> 设备信息 / 容量查询超时（07 §3.3：15 s）。</summary>
    public static readonly TimeSpan DeviceInfoTimeout = TimeSpan.FromSeconds(15);

    /// <summary><c>ideviceinfo -k</c> 单键辅助查询超时（5 s，如外壳色补查）。</summary>
    public static readonly TimeSpan DeviceSingleKeyTimeout = TimeSpan.FromSeconds(5);

    /// <summary>AFC 空间 / 通道探测总时长上限（30 s）。</summary>
    public static readonly TimeSpan AfcProbeTotalTimeout = TimeSpan.FromSeconds(30);

    /// <summary>AFC 空间 / 通道探测无输出判卡死（15 s）。</summary>
    public static readonly TimeSpan AfcProbeNoOutputTimeout = TimeSpan.FromSeconds(15);

    /// <summary>AFC2 传输（推送 / 备份 / 恢复 / 提取 IPA）总时长上限（30 min）。</summary>
    public static readonly TimeSpan AfcTransferTotalTimeout = TimeSpan.FromMinutes(30);

    /// <summary>AFC2 传输无输出判卡死（60 s）。</summary>
    public static readonly TimeSpan AfcTransferNoOutputTimeout = TimeSpan.FromSeconds(60);

    /// <summary>硬上限余量：总时长 + 杀树与排空输出的余量（15 s）。</summary>
    public static readonly TimeSpan AfcHardTimeoutMargin = TimeSpan.FromSeconds(15);

    /// <summary>设备重启命令无输出判卡死（30 s）。</summary>
    public static readonly TimeSpan DeviceRestartNoOutputTimeout = TimeSpan.FromSeconds(30);

    /// <summary>设备重启命令总时长上限（45 s）。</summary>
    public static readonly TimeSpan DeviceRestartTotalTimeout = TimeSpan.FromSeconds(45);

    /// <summary>SpringBoard 图标提取 helper 无输出判卡死（30 s）。</summary>
    public static readonly TimeSpan IconHelperNoOutputTimeout = TimeSpan.FromSeconds(30);

    /// <summary>SpringBoard 图标提取 helper 总时长上限（30 s）。</summary>
    public static readonly TimeSpan IconHelperTotalTimeout = TimeSpan.FromSeconds(30);

    /// <summary>SpringBoard 图标提取 helper 硬上限（35 s）。</summary>
    public static readonly TimeSpan IconHelperHardTimeout = TimeSpan.FromSeconds(35);
}
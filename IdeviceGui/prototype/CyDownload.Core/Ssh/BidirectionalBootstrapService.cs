using System.Globalization;
using System.IO;
using System.Text;
using CyDownloadRefresh.Core.Diagnostics;
using CyDownloadRefresh.Core.Export;
using IdeviceShared;

namespace CyDownloadRefresh.Core.Ssh;

/// <summary>设备可用通道状态（AFC2 / USB SSH 端口可达性）。</summary>
public enum DeviceChannelState
{
    BothAvailable = 0,
    Afc2Only = 1,
    SshOnly = 2,
    Neither = 3,
}

/// <summary>双向引导决策与结果分类（供 UI 按本地化文案映射，不在 Core 写死 UI 文案）。</summary>
public enum BidirectionalBootstrapAction
{
    /// <summary>afc2=1 且 ssh=1：已就绪，零变更。</summary>
    AlreadyReady = 0,

    /// <summary>afc2=0 且 ssh=1：经 SSH 委托 <see cref="Afc2BootstrapService"/> 安装 AFC2。</summary>
    BootstrapAfc2ViaSsh = 1,

    /// <summary>afc2=1 且 ssh=0：经 AFC2 将 OpenSSH 依赖闭包投递至 Cydia AutoInstall（需重启生效）。</summary>
    BootstrapOpenSshViaAfc2AutoInstall = 2,

    /// <summary>afc2=0 且 ssh=0：需在 Cydia 手动安装其一，零设备写入。</summary>
    ManualInstallRequired = 3,

    /// <summary>目标设备不在在线列表（或引导中途掉线）。</summary>
    DeviceNotFound = 4,

    /// <summary>在线设备机型 / 系统版本与预期不符。</summary>
    IdentityMismatch = 5,

    /// <summary>OpenSSH 依赖闭包为空、缺少主包或本地 deb 文件缺失。</summary>
    MissingPackages = 6,

    /// <summary>校验失败（重复 PackageId / 非法文件名）或设备操作失败。</summary>
    Failed = 7,

    /// <summary>调用方取消。</summary>
    Canceled = 8,
}

/// <summary>通道探测结果。</summary>
public sealed record DeviceChannelProbeResult(
    DeviceChannelState State,
    bool Afc2Available,
    bool SshReachable,
    string Afc2Channel = "none");

/// <summary>双向引导参数。</summary>
public sealed record BidirectionalBootstrapOptions(
    string Udid,
    string? ExpectedProductType = null,
    string? ExpectedProductVersion = null,
    IReadOnlyList<Afc2TargetPackage>? OpenSshPackages = null,
    IReadOnlyList<Afc2TargetPackage>? Afc2Packages = null,
    string Username = "root",
    string Password = "alpine",
    int SshPort = BidirectionalBootstrapService.DefaultSshPort,
    bool AutoRestart = false,
    string? CacheDirectory = null,
    bool RunUiCache = true)
{
    private bool PrintMembers(StringBuilder builder)
    {
        builder.Append($"Udid = {BidirectionalBootstrapService.ShortUdid(Udid)}, ");
        builder.Append($"ExpectedProductType = {ExpectedProductType}, ");
        builder.Append($"ExpectedProductVersion = {ExpectedProductVersion}, ");
        builder.Append($"OpenSshPackages = {OpenSshPackages?.Count ?? 0}, ");
        builder.Append($"Afc2Packages = {Afc2Packages?.Count ?? 0}, ");
        builder.Append($"Username = {Username}, ");
        builder.Append("Password = ***, ");
        builder.Append($"SshPort = {SshPort}, ");
        builder.Append($"AutoRestart = {AutoRestart}, ");
        builder.Append($"CacheDirectory = {CacheDirectory}, ");
        builder.Append($"RunUiCache = {RunUiCache}");
        return true;
    }
}

/// <summary>双向引导最终结果。</summary>
public sealed record BidirectionalBootstrapResult(
    bool Succeeded,
    BidirectionalBootstrapAction Action,
    string Message,
    DeviceChannelState? ChannelState = null,
    bool RequiresReboot = false,
    IReadOnlyList<string>? Packages = null,
    Afc2BootstrapResult? Afc2Result = null)
{
    /// <summary>涉及/已处理的包列表（无则为空列表）。</summary>
    public IReadOnlyList<string> PackageIds => Packages ?? Array.Empty<string>();
}

/// <summary>Cydia AutoInstall 投递计划中的单个文件（补零拓扑序命名）。</summary>
public sealed record AutoInstallFilePlan(
    string PackageId,
    string Version,
    string SourceLocalPath,
    string RemoteFileName);

/// <summary>
/// OpenSSH 双向引导包名常量与安全文件名排序。
/// <para>
/// **不内置任何第三方 deb 的 URL / 大小 / MD5**：OpenSSH 及其完整依赖闭包必须由调用方
/// （如 CyDownload 的 APT 闭包解析结果）按依赖拓扑序（被依赖者在前）显式传入
/// <see cref="BidirectionalBootstrapOptions.OpenSshPackages"/>。
/// </para>
/// </summary>
public static class OpenSshBootstrapCatalog
{
    /// <summary>主目标包名（闭包中必须包含）。</summary>
    public const string PrimaryPackageId = "openssh";

    /// <summary>旧版 iOS OpenSSH 的核心包名（供调用方发起闭包解析；不在此写死任何版本/哈希）。</summary>
    public static IReadOnlyList<string> CorePackageIds { get; } = ["openssh", "openssl"];

    /// <summary>
    /// 按调用方给定的依赖拓扑序（被依赖者在前）生成 Cydia AutoInstall 补零序号文件名计划：
    /// 复用 <see cref="DebExportNaming.BuildFileName"/> 的 <c>NN-包名_包名_版本_unknown.deb</c> 命名与
    /// <see cref="ExportResult.WidthFor"/> 的位宽规则（至少 2 位：<c>01-</c>…<c>09-</c>，12 个包 → <c>01-</c>…<c>12-</c>），
    /// 使 AutoInstall 的 bash glob 字节序展开与拓扑序一致（避免 <c>10-</c> 排在 <c>2-</c> 前）。
    /// </summary>
    public static IReadOnlyList<AutoInstallFilePlan> BuildAutoInstallPlan(IReadOnlyList<Afc2TargetPackage> packages)
    {
        ArgumentNullException.ThrowIfNull(packages);

        var width = Math.Max(2, ExportResult.WidthFor(packages.Count));
        var plan = new List<AutoInstallFilePlan>(packages.Count);
        for (var index = 0; index < packages.Count; index++)
        {
            var pkg = packages[index] ?? throw new ArgumentException($"Package closure contains a null entry at index {index}.", nameof(packages));
            if (string.IsNullOrWhiteSpace(pkg.PackageId))
                throw new ArgumentException($"Package closure contains an empty PackageId at index {index}.", nameof(packages));
            var number = (index + 1).ToString($"D{width}", CultureInfo.InvariantCulture);
            var fileName = DebExportNaming.BuildFileName(number, null, pkg.PackageId, pkg.Version, null);
            plan.Add(new AutoInstallFilePlan(
                pkg.PackageId,
                pkg.Version,
                pkg.LocalFilePath ?? string.Empty,
                fileName));
        }

        return plan;
    }
}

/// <summary>
/// 双向引导核心协调器（AFC2 ↔ OpenSSH）：
/// <list type="bullet">
/// <item>双有（afc2=1 且 ssh=1）→ <see cref="BidirectionalBootstrapAction.AlreadyReady"/>，零变更；</item>
/// <item>仅 SSH（afc2=0 且 ssh=1）→ 委托 <see cref="Afc2BootstrapService"/> 以
/// <see cref="Afc2InstallMode.DpkgImmediate"/> + <c>IsAfc2BootstrapPreset = true</c> 安装 AFC2；</item>
/// <item>仅 AFC2（afc2=1 且 ssh=0）→ 校验调用方传入的 OpenSSH 依赖闭包，按补零拓扑序暂存后
/// 经 <see cref="IDeviceToolRunner.PushFilesViaAfc2Async"/> 投递至
/// <see cref="Afc2BootstrapService.AutoInstallDirectory"/>，返回 <c>RequiresReboot = true</c>（不强制重启）；</item>
/// <item>双缺（afc2=0 且 ssh=0）→ <see cref="BidirectionalBootstrapAction.ManualInstallRequired"/>，零设备写操作。</item>
/// </list>
/// 全部路径 Fail-Closed：设备在线与身份先核验、重复/非法包闭包不触碰设备、取消映射为
/// <see cref="BidirectionalBootstrapAction.Canceled"/>（不抛出）。日志保持中文且只输出 ShortUdid。
/// </summary>
public sealed class BidirectionalBootstrapService
{
    /// <summary>默认 USB SSH 端口。</summary>
    public const int DefaultSshPort = 22;

    private const string OpLabel = "双向引导";

    private readonly IDeviceToolRunner _deviceTools;
    private readonly Func<Afc2BootstrapOptions, IProgress<Afc2BootstrapProgress>?, CancellationToken, Task<Afc2BootstrapResult>> _afc2BootstrapRunner;
    private readonly Func<string, int, CancellationToken, Task<bool>> _sshPortProbe;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, string, CancellationToken, Task> _copyFileAsync;
    private readonly Action<string> _deleteStageDirectory;
    private readonly ILogSink _log;

    /// <summary>生产接线：复用真实 <see cref="Afc2BootstrapService"/> 实例。</summary>
    public BidirectionalBootstrapService(
        IDeviceToolRunner deviceTools,
        Afc2BootstrapService afc2Bootstrap,
        Func<string, int, CancellationToken, Task<bool>>? sshPortProbe = null,
        Func<string, bool>? fileExists = null,
        Func<string, string, CancellationToken, Task>? copyFileAsync = null,
        Action<string>? deleteStageDirectory = null,
        ILogSink? log = null)
        : this(
            deviceTools,
            (afc2Bootstrap ?? throw new ArgumentNullException(nameof(afc2Bootstrap))).RunAsync,
            sshPortProbe,
            fileExists,
            copyFileAsync,
            deleteStageDirectory,
            log)
    {
    }

    /// <summary>单测注入入口：可替换 AFC2 引导执行器、SSH 端口探测与本地文件操作（零真机/网络/磁盘）。</summary>
    public BidirectionalBootstrapService(
        IDeviceToolRunner deviceTools,
        Func<Afc2BootstrapOptions, IProgress<Afc2BootstrapProgress>?, CancellationToken, Task<Afc2BootstrapResult>> afc2BootstrapRunner,
        Func<string, int, CancellationToken, Task<bool>>? sshPortProbe = null,
        Func<string, bool>? fileExists = null,
        Func<string, string, CancellationToken, Task>? copyFileAsync = null,
        Action<string>? deleteStageDirectory = null,
        ILogSink? log = null)
    {
        _deviceTools = deviceTools ?? throw new ArgumentNullException(nameof(deviceTools));
        _afc2BootstrapRunner = afc2BootstrapRunner ?? throw new ArgumentNullException(nameof(afc2BootstrapRunner));
        _sshPortProbe = sshPortProbe ?? DefaultUsbSshPortProbeAsync;
        _fileExists = fileExists ?? File.Exists;
        _copyFileAsync = copyFileAsync ?? DefaultCopyFileAsync;
        _deleteStageDirectory = deleteStageDirectory ?? DefaultDeleteStageDirectory;
        _log = log ?? NullLogSink.Instance;
    }

    /// <summary>
    /// 探测设备通道：先 <see cref="IDeviceToolRunner.ProbeAfc2Async"/>，再以 <c>22</c> 端口做轻量 USB SSH
    /// 端口可达性探测。SSH 未启动（端口拒连 / usbmuxd 不可达 / 探测异常）一律按不可达处理，不抛异常；
    /// 仅调用方取消会抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public Task<DeviceChannelProbeResult> ProbeDeviceChannelsAsync(string udid, CancellationToken cancellationToken = default)
        => ProbeDeviceChannelsAsync(udid, DefaultSshPort, cancellationToken);

    /// <inheritdoc cref="ProbeDeviceChannelsAsync(string, CancellationToken)"/>
    public async Task<DeviceChannelProbeResult> ProbeDeviceChannelsAsync(string udid, int sshPort, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        if (sshPort is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(sshPort), sshPort, "Port must be 1..65535.");

        var afc2 = await _deviceTools.ProbeAfc2Async(udid, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        var afc2Available = afc2.Available;

        bool sshReachable;
        try
        {
            sshReachable = await _sshPortProbe(udid, sshPort, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"{OpLabel}：设备 {ShortUdid(udid)} SSH 端口探测异常（{ex.GetType().Name}），按不可达处理。");
            sshReachable = false;
        }

        var state = (afc2Available, sshReachable) switch
        {
            (true, true) => DeviceChannelState.BothAvailable,
            (true, false) => DeviceChannelState.Afc2Only,
            (false, true) => DeviceChannelState.SshOnly,
            _ => DeviceChannelState.Neither,
        };
        var channel = string.IsNullOrWhiteSpace(afc2.Channel) ? "none" : afc2.Channel;
        return new DeviceChannelProbeResult(state, afc2Available, sshReachable, channel);
    }

    public async Task<BidirectionalBootstrapResult> RunAsync(
        BidirectionalBootstrapOptions options,
        IProgress<Afc2BootstrapProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.Udid);

        var udid = options.Udid.Trim();
        var shortUdid = ShortUdid(udid);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            Report(progress, 3, "verify-device", "正在确认目标设备在线状态与身份…");
            var verifyFailure = await VerifyTargetDeviceAsync(udid, options, cancellationToken).ConfigureAwait(false);
            if (verifyFailure is not null)
                return verifyFailure;

            Report(progress, 10, "probe", "正在探测设备 AFC2 / SSH 通道…");
            var channel = await ProbeDeviceChannelsAsync(udid, options.SshPort, cancellationToken).ConfigureAwait(false);
            Log($"{OpLabel}：设备 {shortUdid} 通道判定 {channel.State}（afc2={(channel.Afc2Available ? 1 : 0)}，ssh={(channel.SshReachable ? 1 : 0)}，channel={channel.Afc2Channel}）");

            switch (channel.State)
            {
                case DeviceChannelState.BothAvailable:
                    Log($"{OpLabel}：设备 {shortUdid} 已同时具备 AFC2 与 SSH，无需变更。");
                    Report(progress, 100, "done", "设备已就绪（AFC2 与 SSH 均可用），无需操作。", channel: "noop");
                    return new BidirectionalBootstrapResult(
                        true,
                        BidirectionalBootstrapAction.AlreadyReady,
                        "Device already has both AFC2 and SSH available.",
                        channel.State);

                case DeviceChannelState.Neither:
                    Log($"{OpLabel}：设备 {shortUdid} 既无 AFC2 也无 SSH，需在 Cydia 手动安装其一。");
                    Report(progress, 100, "done", "设备既无 AFC2 也无 SSH，请前往 Cydia 手动安装其一。", channel: "noop");
                    return new BidirectionalBootstrapResult(
                        false,
                        BidirectionalBootstrapAction.ManualInstallRequired,
                        "Neither AFC2 nor SSH is available; install one of them manually in Cydia.",
                        channel.State);

                case DeviceChannelState.SshOnly:
                    return await BootstrapAfc2ViaSshAsync(udid, options, channel.State, progress, cancellationToken).ConfigureAwait(false);

                case DeviceChannelState.Afc2Only:
                    return await BootstrapOpenSshViaAfc2Async(udid, options, channel.State, progress, cancellationToken).ConfigureAwait(false);

                default:
                    return new BidirectionalBootstrapResult(
                        false,
                        BidirectionalBootstrapAction.Failed,
                        $"Unexpected channel state: {channel.State}.",
                        channel.State);
            }
        }
        catch (OperationCanceledException)
        {
            Log($"{OpLabel}：操作已取消（设备 {shortUdid}）。");
            return new BidirectionalBootstrapResult(false, BidirectionalBootstrapAction.Canceled, "Canceled");
        }
        catch (Exception ex)
        {
            var detail = RedactUdid(ex.Message, udid);
            Log($"{OpLabel}：执行失败（设备 {shortUdid}，{ex.GetType().Name}）：{detail}");
            return new BidirectionalBootstrapResult(false, BidirectionalBootstrapAction.Failed, detail);
        }
    }

    /// <summary>核验目标设备在线且机型 / 系统版本与预期一致（与 <see cref="Afc2BootstrapService"/> Fail-Closed 口径一致）。</summary>
    private async Task<BidirectionalBootstrapResult?> VerifyTargetDeviceAsync(
        string udid,
        BidirectionalBootstrapOptions options,
        CancellationToken cancellationToken)
    {
        var onlineDevices = await _deviceTools.ListDevicesAsync(cancellationToken).ConfigureAwait(false);
        var matched = onlineDevices.FirstOrDefault(
            d => string.Equals(d.Udid, udid, StringComparison.OrdinalIgnoreCase));
        if (matched is null)
        {
            Log($"{OpLabel}：目标设备 {ShortUdid(udid)} 不在线，已中止操作。");
            return new BidirectionalBootstrapResult(
                false,
                BidirectionalBootstrapAction.DeviceNotFound,
                $"Device '{ShortUdid(udid)}' is not connected.");
        }

        if (!string.IsNullOrWhiteSpace(options.ExpectedProductType)
            && !string.Equals(matched.ProductType?.Trim(), options.ExpectedProductType.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            Log($"{OpLabel}：设备机型不符（预期 {options.ExpectedProductType}，实际 {matched.ProductType}），已中止操作（{ShortUdid(udid)}）。");
            return new BidirectionalBootstrapResult(
                false,
                BidirectionalBootstrapAction.IdentityMismatch,
                $"Device ProductType mismatch: expected '{options.ExpectedProductType}', got '{matched.ProductType}'.");
        }

        if (!string.IsNullOrWhiteSpace(options.ExpectedProductVersion)
            && !string.Equals(matched.ProductVersion?.Trim(), options.ExpectedProductVersion.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            Log($"{OpLabel}：设备系统版本不符（预期 {options.ExpectedProductVersion}，实际 {matched.ProductVersion}），已中止操作（{ShortUdid(udid)}）。");
            return new BidirectionalBootstrapResult(
                false,
                BidirectionalBootstrapAction.IdentityMismatch,
                $"Device ProductVersion mismatch: expected '{options.ExpectedProductVersion}', got '{matched.ProductVersion}'.");
        }

        return null;
    }

    /// <summary>SshOnly：委托 <see cref="Afc2BootstrapService"/> 经 SSH 以 dpkg 立即安装 AFC2（预设模式）。</summary>
    private async Task<BidirectionalBootstrapResult> BootstrapAfc2ViaSshAsync(
        string udid,
        BidirectionalBootstrapOptions options,
        DeviceChannelState state,
        IProgress<Afc2BootstrapProgress>? progress,
        CancellationToken cancellationToken)
    {
        Log($"{OpLabel}：设备 {ShortUdid(udid)} 无 AFC2 但有 SSH，转交 AFC2 引导服务（DpkgImmediate，预设模式）。");
        var innerOptions = new Afc2BootstrapOptions(
            Udid: udid,
            Username: options.Username,
            Password: options.Password,
            ManualHost: null,
            Port: options.SshPort,
            InstallMode: Afc2InstallMode.DpkgImmediate,
            AutoRestart: options.AutoRestart,
            SkipInitialAfc2Probe: false,
            CacheDirectory: options.CacheDirectory,
            TargetPackages: options.Afc2Packages,
            RunUiCache: options.RunUiCache,
            AllowAutoInstallFallback: false,
            IsAfc2BootstrapPreset: true,
            ExpectedProductType: options.ExpectedProductType,
            ExpectedProductVersion: options.ExpectedProductVersion);

        Afc2BootstrapResult inner;
        try
        {
            inner = await _afc2BootstrapRunner(innerOptions, progress, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var detail = RedactUdid(ex.Message, udid);
            Log($"{OpLabel}：AFC2 引导服务异常（设备 {ShortUdid(udid)}，{ex.GetType().Name}）：{detail}");
            return new BidirectionalBootstrapResult(false, BidirectionalBootstrapAction.Failed, detail, state);
        }

        var redactedMessage = RedactUdid(inner.Message, udid);
        var redactedInner = string.Equals(redactedMessage, inner.Message, StringComparison.Ordinal)
            ? inner
            : inner with { Message = redactedMessage };
        if (inner.Succeeded)
        {
            if (inner.FailureKind == Afc2BootstrapFailureKind.AlreadyHasAfc2)
            {
                Log($"{OpLabel}：AFC2 引导服务复核发现设备 {ShortUdid(udid)} 已具备 AFC2，按已就绪处理。");
                return new BidirectionalBootstrapResult(
                    true,
                    BidirectionalBootstrapAction.AlreadyReady,
                    "Device already has AFC2 enabled.",
                    state,
                    Packages: inner.InstalledPackages,
                    Afc2Result: redactedInner);
            }

            Log($"{OpLabel}：经 SSH 引导 AFC2 成功（设备 {ShortUdid(udid)}，通道 {inner.TransferChannel}，已装 {inner.InstalledPackages.Count} 个包）。");
            return new BidirectionalBootstrapResult(
                true,
                BidirectionalBootstrapAction.BootstrapAfc2ViaSsh,
                redactedInner.Message,
                state,
                Packages: inner.InstalledPackages,
                Afc2Result: redactedInner);
        }

        if (inner.FailureKind == Afc2BootstrapFailureKind.Canceled)
            return new BidirectionalBootstrapResult(false, BidirectionalBootstrapAction.Canceled, "Canceled", state, Afc2Result: redactedInner);

        if (inner.FailureKind == Afc2BootstrapFailureKind.DeviceNotFound)
        {
            // 内层对掉线 / 身份不符都归类为 DeviceNotFound；此处不透传可能含完整 UDID 的原文。
            Log($"{OpLabel}：AFC2 引导服务复核发现设备 {ShortUdid(udid)} 不在线或身份不符，已中止。");
            return new BidirectionalBootstrapResult(
                false,
                BidirectionalBootstrapAction.Failed,
                $"Device '{ShortUdid(udid)}' is no longer online or its identity changed.",
                state,
                Afc2Result: redactedInner);
        }

        var failureDetail = redactedInner.Message;
        Log($"{OpLabel}：经 SSH 引导 AFC2 失败（{inner.FailureKind}，设备 {ShortUdid(udid)}）：{failureDetail}");
        return new BidirectionalBootstrapResult(false, BidirectionalBootstrapAction.Failed, failureDetail, state, Afc2Result: redactedInner);
    }

    /// <summary>
    /// Afc2Only：校验 OpenSSH 依赖闭包 → 按补零拓扑序暂存为 <c>NN-*.deb</c> → 经 AFC2 推到
    /// <see cref="Afc2BootstrapService.AutoInstallDirectory"/>。不调用重启，仅返回 <c>RequiresReboot = true</c>。
    /// </summary>
    private async Task<BidirectionalBootstrapResult> BootstrapOpenSshViaAfc2Async(
        string udid,
        BidirectionalBootstrapOptions options,
        DeviceChannelState state,
        IProgress<Afc2BootstrapProgress>? progress,
        CancellationToken cancellationToken)
    {
        Report(progress, 20, "validate-packages", "正在校验 OpenSSH 依赖闭包与本地 deb 文件…");
        if (!TryValidateOpenSshClosure(options.OpenSshPackages, out var plan, out var failureAction, out var failureMessage))
        {
            Log($"{OpLabel}：OpenSSH 依赖闭包校验未通过（设备 {ShortUdid(udid)}，{failureAction}）：{failureMessage}");
            Report(progress, 100, "done", "OpenSSH 依赖闭包校验未通过，未执行任何设备写入。", channel: "noop");
            return new BidirectionalBootstrapResult(false, failureAction, failureMessage, state);
        }

        Log($"{OpLabel}：设备 {ShortUdid(udid)} 有 AFC2 但无 SSH，准备经 AFC2 投递 OpenSSH 闭包（{plan.Count} 个包）至 {Afc2BootstrapService.AutoInstallDirectory}。");

        var cacheRoot = options.CacheDirectory ?? Path.Combine(AppContext.BaseDirectory, "cydownload", "afc2-cache");
        var stageDirectory = Path.Combine(cacheRoot, "autoinstall-stage", Guid.NewGuid().ToString("N"));
        try
        {
            Report(progress, 35, "stage-autoinstall", $"正在按补零拓扑序暂存 {plan.Count} 个 deb…", count: plan.Count, channel: "afc2-autoinstall");
            var stagedPaths = new List<string>(plan.Count);
            foreach (var entry in plan)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var stagedPath = Path.Combine(stageDirectory, entry.RemoteFileName);
                await _copyFileAsync(entry.SourceLocalPath, stagedPath, cancellationToken).ConfigureAwait(false);
                stagedPaths.Add(stagedPath);
            }

            // 本地暂存期间设备可能掉线/换机：进入设备写入前再次复核在线与身份（Fail-Closed）
            var recheckFailure = await VerifyTargetDeviceAsync(udid, options, cancellationToken).ConfigureAwait(false);
            if (recheckFailure is not null)
                return recheckFailure with { ChannelState = state };

            cancellationToken.ThrowIfCancellationRequested();
            Report(progress, 60, "push-autoinstall", $"正在通过 AFC2 投递 {stagedPaths.Count} 个 deb 至 Cydia AutoInstall…", count: stagedPaths.Count, channel: "afc2-autoinstall");
            // PushFilesViaAfc2Async 按传入顺序逐个推送且远端文件名取本地 basename（见 AfcHelper push-files），
            // 因此暂存路径的补零序号名与列表顺序即 AutoInstall 的安装顺序。
            var push = await _deviceTools.PushFilesViaAfc2Async(
                udid,
                Afc2BootstrapService.AutoInstallDirectory,
                stagedPaths,
                cancellationToken).ConfigureAwait(false);
            var packageIds = plan.Select(p => p.PackageId).ToList();
            if (!push.Succeeded)
            {
                var pushDetail = RedactUdid(push.Message, udid);
                Log($"{OpLabel}：AFC2 投递 AutoInstall 失败（设备 {ShortUdid(udid)}）：{pushDetail}");
                return new BidirectionalBootstrapResult(false, BidirectionalBootstrapAction.Failed, pushDetail, state, Packages: packageIds);
            }

            var fileNameList = string.Join(", ", plan.Select(p => p.RemoteFileName));
            Log($"{OpLabel}：已通过 AFC2 投递 OpenSSH 闭包至 {Afc2BootstrapService.AutoInstallDirectory}（设备 {ShortUdid(udid)}，{push.FilesPushed} 个文件）：{fileNameList}");
            Report(progress, 100, "done", "已投递至 Cydia AutoInstall，重启后生效。", channel: "afc2-autoinstall");
            return new BidirectionalBootstrapResult(
                true,
                BidirectionalBootstrapAction.BootstrapOpenSshViaAfc2AutoInstall,
                "OpenSSH packages staged in Cydia AutoInstall; reboot the device to install them.",
                state,
                RequiresReboot: true,
                Packages: packageIds);
        }
        finally
        {
            _deleteStageDirectory(stageDirectory);
        }
    }

    /// <summary>
    /// 校验 OpenSSH 依赖闭包：非空、含 <see cref="OpenSshBootstrapCatalog.PrimaryPackageId"/>、无重复 PackageId、
    /// 每个包本地 deb 存在、生成的补零文件名安全且唯一。校验失败零设备写入。
    /// </summary>
    private bool TryValidateOpenSshClosure(
        IReadOnlyList<Afc2TargetPackage>? packages,
        out IReadOnlyList<AutoInstallFilePlan> plan,
        out BidirectionalBootstrapAction failureAction,
        out string failureMessage)
    {
        plan = [];
        failureAction = BidirectionalBootstrapAction.MissingPackages;
        if (packages is null || packages.Count == 0)
        {
            failureMessage = $"OpenSSH package closure is empty; '{OpenSshBootstrapCatalog.PrimaryPackageId}' is required.";
            return false;
        }

        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hasPrimary = false;
        foreach (var pkg in packages)
        {
            var packageId = pkg.PackageId?.Trim() ?? string.Empty;
            if (packageId.Length == 0)
            {
                failureAction = BidirectionalBootstrapAction.Failed;
                failureMessage = "Package closure contains an entry with an empty PackageId.";
                return false;
            }

            if (!seenIds.Add(packageId))
            {
                failureAction = BidirectionalBootstrapAction.Failed;
                failureMessage = $"Duplicate PackageId '{packageId}' is not supported.";
                return false;
            }

            if (string.Equals(packageId, OpenSshBootstrapCatalog.PrimaryPackageId, StringComparison.OrdinalIgnoreCase))
                hasPrimary = true;
        }

        if (!hasPrimary)
        {
            failureMessage = $"OpenSSH package '{OpenSshBootstrapCatalog.PrimaryPackageId}' is missing from the closure.";
            return false;
        }

        foreach (var pkg in packages)
        {
            if (string.IsNullOrWhiteSpace(pkg.LocalFilePath) || !_fileExists(pkg.LocalFilePath))
            {
                failureMessage = $"Local deb file for package '{pkg.PackageId}' is missing.";
                return false;
            }
        }

        var builtPlan = OpenSshBootstrapCatalog.BuildAutoInstallPlan(packages);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in builtPlan)
        {
            if (!IsSafeAutoInstallFileName(entry.RemoteFileName))
            {
                failureAction = BidirectionalBootstrapAction.Failed;
                failureMessage = $"Unsafe AutoInstall file name for package '{entry.PackageId}': {entry.RemoteFileName}";
                return false;
            }

            if (!seenNames.Add(entry.RemoteFileName))
            {
                failureAction = BidirectionalBootstrapAction.Failed;
                failureMessage = $"Duplicate AutoInstall file name '{entry.RemoteFileName}'.";
                return false;
            }
        }

        plan = builtPlan;
        failureMessage = string.Empty;
        return true;
    }

    private static bool IsSafeAutoInstallFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || !AfcBackupContracts.IsSafeRemoteEntryName(fileName))
            return false;
        if (fileName.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (var ch in fileName)
        {
            if (!char.IsAsciiLetterOrDigit(ch) && ch is not ('.' or '_' or '-' or '+'))
                return false;
        }
        return true;
    }

    /// <summary>轻量 USB SSH 端口可达性探测：仅向 usbmuxd 请求连接设备端口并立即关闭，不做 SSH 握手（内置 3s 超时）。</summary>
    private static async Task<bool> DefaultUsbSshPortProbeAsync(string udid, int port, CancellationToken cancellationToken)
    {
        try
        {
            using var probeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            probeCts.CancelAfter(TimeSpan.FromSeconds(3));
            var deviceId = await UsbmuxClient.FindDeviceIdAsync(udid, probeCts.Token).ConfigureAwait(false);
            if (deviceId is null)
                return false;
            using var probe = await UsbmuxClient.ConnectPortAsync(deviceId.Value, port, probeCts.Token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // 端口拒连（Number=3，未装/未启 OpenSSH）、探测超时或 usbmuxd 不可达：一律按 SSH 不可达处理，不向上抛
            return false;
        }
    }

    private static Task DefaultCopyFileAsync(string source, string destination, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            var directory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.Copy(source, destination, overwrite: true);
        }, cancellationToken);
    }

    private static void DefaultDeleteStageDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // 暂存清理失败不影响已返回结果
        }
    }

    private static string RedactUdid(string? text, string udid)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(udid))
            return text ?? string.Empty;
        return text.Replace(udid, ShortUdid(udid), StringComparison.OrdinalIgnoreCase);
    }

    private void Log(string message) => _log.Write(message);

    private static void Report(
        IProgress<Afc2BootstrapProgress>? progress,
        int percent,
        string stage,
        string message,
        int? count = null,
        string? target = null,
        string? channel = null)
        => progress?.Report(new Afc2BootstrapProgress(percent, stage, message, count, target, Channel: channel));

    internal static string ShortUdid(string udid) => udid.Length > 8 ? udid[..8] : udid;
}
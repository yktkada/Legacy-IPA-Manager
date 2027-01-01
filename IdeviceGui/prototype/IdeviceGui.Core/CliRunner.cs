using System.Globalization;
using System.IO;
using System.Text;
using IdeviceGui.Services;
using IdeviceGui.Services.Diagnostics;
using DeviceToolTimeouts = IdeviceShared.DeviceToolTimeouts;
using ProcessRunner = IdeviceShared.ProcessRunner;
using ProcessRunOptions = IdeviceShared.ProcessRunOptions;
using ProcessRunResult = IdeviceShared.ProcessRunResult;

namespace IdeviceGui;

/// <summary>
/// ideviceinstaller / idevice_id / ideviceinfo 的异步封装（实现 ICliRunner）。
/// <para>
/// 所有子进程都走 <see cref="ProcessRunner"/>：按"无输出"判卡死 + 超时 / 取消杀进程树（07 §3.3）。
/// 本类没有 UI 亲和性：方法全 async、不阻塞调用线程；日志与进度只通过 IProgress 上报，
/// UI 线程由调用方（QueueService / ViewModel）用 Task.Run / await 保证不阻塞（硬约束 #2）。
/// </para>
/// <para>
/// 取消语义：ProcessRunner 杀完进程树返回 Canceled，本类再按 .NET 惯例抛
/// <see cref="OperationCanceledException"/>——QueueService 靠它区分"用户暂停 / 关窗"与"安装失败"。
/// 超时语义：一律返回 TimedOut 结果（InstallOutcome / UninstallOutcome / DeviceProbe.Missing /
/// DiskUsage.Unknown），不抛异常。
/// </para>
/// </summary>
internal sealed class CliRunner : ICliRunner
{
    /// <summary>idevice_id -l 超时（07 §3.3 超时表：5 s；真源见 <see cref="DeviceToolTimeouts"/>）。</summary>
    private static readonly TimeSpan ListTimeout = DeviceToolTimeouts.DeviceListTimeout;

    /// <summary>ideviceinfo 探测 / 容量查询超时（07 §3.3：15 s；真源见 <see cref="DeviceToolTimeouts"/>）。</summary>
    private static readonly TimeSpan InfoTimeout = DeviceToolTimeouts.DeviceInfoTimeout;

    /// <summary>
    /// install / uninstall 的判据：**180 s 无新输出**才判卡死，不是总时长（07 §3.3）。
    /// 2 GB 的包上传十分钟是正常的，只要 Transfer 还在走就不能杀。
    /// </summary>
    private static readonly TimeSpan OperationIdleTimeout = TimeSpan.FromSeconds(180);

    /// <summary>回读 `list --xml` 超时（07 §3.3：30 s；超时 = 结果未知，标"需确认"）。</summary>
    private static readonly TimeSpan ReadbackTimeout = TimeSpan.FromSeconds(30);

    public string ToolkitDir { get; }

    /// <summary>可选：按严格五元组键读取已缓存的出厂外壳色（<c>DeviceEnclosureColor</c>），命中可跳过额外握手。</summary>
    internal Func<Services.Data.DeviceProfileKey, string?>? EnclosureColorLookup { get; set; }

    /// <summary>可选：查询到非空 <c>DeviceEnclosureColor</c> 后写入缓存/独立设备库。</summary>
    internal Action<Services.Data.DeviceProfileKey, string>? EnclosureColorStore { get; set; }

    /// <summary>可选：测试时替换子进程执行器（仅用于 <see cref="ProbeCoreAsync"/> 等离线单测）。</summary>
    internal Func<ProcessRunOptions, CancellationToken, Task<ProcessRunResult>>? ProcessRunnerOverride { get; set; }

    public CliRunner()
    {
        ToolkitDir = ResolveToolkitDir();
    }

    private Task<ProcessRunResult> RunProcessAsync(ProcessRunOptions options, CancellationToken ct)
        => ProcessRunnerOverride is { } testRunner
            ? testRunner(options, ct)
            : ProcessRunner.RunAsync(options, ct);

    public string Tool(string name) => Path.Combine(ToolkitDir, name);

    // ── ICliRunner ────────────────────────────────────────────────────────────

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> ListUdidsAsync(CancellationToken ct)
    {
        var result = await ProcessRunner.RunAsync(new ProcessRunOptions
        {
            FileName = Tool("idevice_id.exe"),
            Arguments = new[] { "-l" },
            WorkingDirectory = ToolkitDir,
            IdleTimeout = ListTimeout,
            TotalTimeout = ListTimeout,
        }, ct).ConfigureAwait(false);

        ThrowIfCanceled(result, ct);

        // 超时 / 启动失败 → 视为没有设备在线（07 §3.3：超时视为设备离线）
        if (!result.Started || result.TimedOut || result.ExitCode != 0)
        {
            return Array.Empty<string>();
        }

        var udids = new List<string>();
        foreach (var line in result.StdOutLines)
        {
            var udid = line.Trim();
            if (udid.Length > 0 && !udids.Contains(udid, StringComparer.Ordinal))
            {
                udids.Add(udid);
            }
        }

        return udids;
    }

    /// <inheritdoc />
    public Task<DeviceProbe> ProbeAsync(string udid, CancellationToken ct)
        => ProbeCoreAsync(udid, skipPresenceCheck: false, ct);

    /// <inheritdoc />
    public Task<DeviceProbe> ProbeKnownPresentAsync(string udid, CancellationToken ct)
        => ProbeCoreAsync(udid, skipPresenceCheck: true, ct);

    private async Task<DeviceProbe> ProbeCoreAsync(string udid, bool skipPresenceCheck, CancellationToken ct)
    {
        if (!skipPresenceCheck)
        {
            // 硬约束 #1：先确认设备在 idevice_id -l 里，再读具体字段
            var udids = await ListUdidsAsync(ct).ConfigureAwait(false);
            if (!udids.Contains(udid, StringComparer.Ordinal))
            {
                return DeviceProbe.Missing;
            }
        }

        var result = await RunProcessAsync(new ProcessRunOptions
        {
            FileName = Tool("ideviceinfo.exe"),
            Arguments = new[] { "-u", udid },
            WorkingDirectory = ToolkitDir,
            IdleTimeout = InfoTimeout,
            TotalTimeout = InfoTimeout,
        }, ct).ConfigureAwait(false);

        ThrowIfCanceled(result, ct);

        if (!result.Started || result.TimedOut || result.ExitCode != 0)
        {
            // 早期 iPhone OS 1.x（ProtocolVersion: 1）会在 lockdown SSL 阶段失败于 -5：
            // 仅在明确命中 SSL 错误时回退一次只读 -s 查询，避免误判普通超时/未信任抖动。
            if (result.Started && !result.TimedOut && result.ExitCode != 0
                && IdeviceShared.IdeviceInfoParser.IsLockdownSslError(result.StdErrLines))
            {
                var simple = await RunProcessAsync(new ProcessRunOptions
                {
                    FileName = Tool("ideviceinfo.exe"),
                    Arguments = new[] { "-u", udid, "-s" },
                    WorkingDirectory = ToolkitDir,
                    IdleTimeout = DeviceToolTimeouts.DeviceSingleKeyTimeout,
                    TotalTimeout = DeviceToolTimeouts.DeviceSingleKeyTimeout,
                }, ct).ConfigureAwait(false);

                ThrowIfCanceled(simple, ct);

                if (simple.Started && !simple.TimedOut && simple.ExitCode == 0
                    && IdeviceShared.IdeviceInfoParser.IsUnsupportedProtocolV1(simple.StdOutLines))
                {
                    return DeviceProbe.UnsupportedLegacy(
                        FindValue(simple.StdOutLines, "DeviceName"),
                        FindValue(simple.StdOutLines, "ProtocolVersion"));
                }
            }

            return DeviceProbe.Missing;   // 15 s 超时 = 设备无响应（07 §3.3）
        }

        var productType = FindValue(result.StdOutLines, "ProductType");
        var version = FindValue(result.StdOutLines, "ProductVersion");
        var ecid = FindValue(result.StdOutLines, "UniqueChipID");
        var serial = FindValue(result.StdOutLines, "SerialNumber");
        var color = FindValue(result.StdOutLines, "DeviceColor");
        // iPhone 7/8/X 及更新机型全量输出通常只带前面板数字码（DeviceColor: 1），需单查外壳颜色 DeviceEnclosureColor。
        if (DeviceInfo.NeedsEnclosureColorLookup(color))
        {
            var profileKey = Services.Data.DeviceProfileKey.Create(udid, ecid, productType, serial, version);
            var cachedEnclosure = profileKey.IsValid ? EnclosureColorLookup?.Invoke(profileKey) : null;
            if (!string.IsNullOrWhiteSpace(cachedEnclosure))
            {
                color = cachedEnclosure;
            }
            else
            {
                var enclosure = await QuerySingleInfoKeyAsync(udid, "DeviceEnclosureColor", ct).ConfigureAwait(false);
                if (enclosure.Length > 0)
                {
                    color = enclosure;
                    if (profileKey.IsValid)
                        EnclosureColorStore?.Invoke(profileKey, enclosure);
                }
            }
        }

        return new DeviceProbe(
            Present: true,
            Name: FindValue(result.StdOutLines, "DeviceName"),
            ProductType: productType,
            Version: version,
            CpuArch: FindValue(result.StdOutLines, "CPUArchitecture"),
            Build: FindValue(result.StdOutLines, "BuildVersion"),
            Color: color,
            Ecid: ecid,
            Serial: serial,
            ModelNumber: FindValue(result.StdOutLines, "ModelNumber"),
            HardwareModel: FindValue(result.StdOutLines, "HardwareModel"));
    }

    private async Task<string> QuerySingleInfoKeyAsync(string udid, string key, CancellationToken ct)
    {
        var timeout = DeviceToolTimeouts.DeviceSingleKeyTimeout;
        var result = await ProcessRunner.RunAsync(new ProcessRunOptions
        {
            FileName = Tool("ideviceinfo.exe"),
            Arguments = new[] { "-u", udid, "-k", key },
            WorkingDirectory = ToolkitDir,
            IdleTimeout = timeout,
            TotalTimeout = timeout,
        }, ct).ConfigureAwait(false);

        ThrowIfCanceled(result, ct);

        if (!result.Started || result.TimedOut || result.ExitCode != 0)
        {
            return "";
        }

        foreach (var line in result.StdOutLines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0) return trimmed;
        }
        return "";
    }

    /// <inheritdoc />
    public async Task<InstallOutcome> InstallAsync(
        string udid,
        string ipaPath,
        IProgress<string>? log,
        IProgress<double>? percent,
        CancellationToken ct,
        TimeSpan? idleTimeout = null)
    {
        percent?.Report(0);
        var (exitCode, hasErrorLine, firstError, timedOut) = await RunInstallerOperationAsync(
            new[] { "-u", udid, "install", ipaPath },
            "安装",
            log,
            percent,
            ct,
            idleTimeout).ConfigureAwait(false);
        return new InstallOutcome(exitCode, hasErrorLine, firstError, timedOut);
    }

    /// <inheritdoc />
    public async Task<UninstallOutcome> UninstallAsync(
        string udid,
        string bundleId,
        IProgress<string>? log,
        CancellationToken ct)
    {
        var (exitCode, hasErrorLine, firstError, timedOut) = await RunInstallerOperationAsync(
            new[] { "-u", udid, "uninstall", bundleId },
            "卸载",
            log,
            percent: null,
            ct).ConfigureAwait(false);
        return new UninstallOutcome(exitCode, hasErrorLine, firstError, timedOut);
    }

    private async Task<(int ExitCode, bool HasErrorLine, string? FirstError, bool TimedOut)> RunInstallerOperationAsync(
        string[] arguments,
        string operationLabel,
        IProgress<string>? log,
        IProgress<double>? percent,
        CancellationToken ct,
        TimeSpan? idleTimeout = null)
    {
        string? firstError = null;
        ProcessRunResult result;
        try
        {
            result = await ProcessRunner.RunAsync(new ProcessRunOptions
            {
                FileName = Tool("ideviceinstaller.exe"),
                Arguments = arguments,
                WorkingDirectory = ToolkitDir,
                // 只按"无新输出"判卡死，不设总时长（07 §3.3）；大包可由 QueueService 按体积放宽
                IdleTimeout = idleTimeout ?? OperationIdleTimeout,
                OnStdOutLine = line =>
                {
                    log?.Report(line);
                    if (percent is not null && TryParseTransferPercent(line, out var value))
                    {
                        percent.Report(value);
                    }
                },
                OnStdErrLine = line =>
                {
                    // 成功判定只用 stderr 的 ERROR 行；WARNING（未签名包缺 SC_Info）是正常输出，照常显示不判失败
                    if (IsErrorLine(line))
                    {
                        Interlocked.CompareExchange(ref firstError, line, null);
                        log?.Report("[err] " + line);
                    }
                    else
                    {
                        log?.Report(line);
                    }
                },
            }, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            // ProcessRunner 本身不抛超时异常；这里只兜真正意外的故障（如磁盘/句柄问题）
            log?.Report($"{operationLabel}进程出现问题：" + ex.Message);
            return (-1, false, null, false);
        }

        ThrowIfCanceled(result, ct);

        if (result.TimedOut)
        {
            log?.Report(result.TimeoutDetail ?? $"{operationLabel}超时，已结束{operationLabel}进程");
            return (-1, false, null, true);
        }

        if (!result.Started)
        {
            log?.Report($"未能启动{operationLabel}进程：" + result.StartError);
            return (-1, false, null, false);
        }

        var capturedError = Volatile.Read(ref firstError);
        return (result.ExitCode, capturedError is not null, capturedError, false);
    }

    /// <inheritdoc />
    public async Task<DiskUsage> QueryDiskUsageAsync(string udid, CancellationToken ct)
    {
        // 在发起命令前采样时间戳：避免队列切到下一个任务后异步返回才取 UtcNow，
        // 把新任务的开始时间误判为已包含在本份快照内。
        var capturedUtc = DateTimeOffset.UtcNow;
        var result = await ProcessRunner.RunAsync(new ProcessRunOptions
        {
            FileName = Tool("ideviceinfo.exe"),
            Arguments = new[] { "-u", udid, "-q", "com.apple.disk_usage" },
            WorkingDirectory = ToolkitDir,
            IdleTimeout = InfoTimeout,
            TotalTimeout = InfoTimeout,
        }, ct).ConfigureAwait(false);

        ThrowIfCanceled(result, ct);

        if (!result.Started || result.TimedOut || result.ExitCode != 0)
        {
            return DiskUsage.Unknown;
        }

        // 实测键名（总览 §6.9）：TotalDataCapacity / TotalDataAvailable，单位是字节。
        // 输出里的 NANDInfo 是超长 base64，必须按键名精确前缀匹配，不能模糊包含匹配。
        var total = FindLongValue(result.StdOutLines, "TotalDataCapacity");
        var free = FindLongValue(result.StdOutLines, "TotalDataAvailable");

        if (total is null || total <= 0 || free is null || free < 0)
        {
            return DiskUsage.Unknown;
        }

        return new DiskUsage(true, total.Value, free.Value, capturedUtc);
    }

    /// <inheritdoc />
    public async Task<BatteryUsage> ReadBatteryUsageAsync(string udid, CancellationToken ct)
    {
        var text = await RunInfoCommandAsync(
            new[] { "-u", udid, "-q", "com.apple.mobile.battery" }, ct).ConfigureAwait(false);
        return BatteryInfoReader.ParseUsage(text);
    }

    /// <inheritdoc />
    public async Task<BatteryHealth> ReadBatteryHealthAsync(string udid, CancellationToken ct)
    {
        var text = await RunInfoCommandAsync(
            new[] { "-u", udid, "diagnostics", "GasGauge" }, ct, "idevicediagnostics.exe").ConfigureAwait(false);
        return BatteryInfoReader.ParseGasGauge(text);
    }

    /// <inheritdoc />
    public async Task<BatterySpec> ReadBatterySpecAsync(string udid, CancellationToken ct)
    {
        var text = await RunInfoCommandAsync(
            new[] { "-u", udid, "ioregentry", "AppleARMPMUCharger" }, ct, "idevicediagnostics.exe").ConfigureAwait(false);
        return BatteryInfoReader.ParseChargerEntry(text);
    }

    /// <summary>跑一次只读 ideviceinfo / idevicediagnostics，返回 stdout 文本（失败给 null，由解析方回退 Unknown）。</summary>
    private async Task<string?> RunInfoCommandAsync(string[] args, CancellationToken ct, string exe = "ideviceinfo.exe")
    {
        var result = await ProcessRunner.RunAsync(new ProcessRunOptions
        {
            FileName = Tool(exe),
            Arguments = args,
            WorkingDirectory = ToolkitDir,
            IdleTimeout = InfoTimeout,
            TotalTimeout = InfoTimeout,
            OutputEncoding = Encoding.UTF8,
        }, ct).ConfigureAwait(false);

        ThrowIfCanceled(result, ct);

        if (!result.Started || result.TimedOut)
        {
            return null;
        }

        // GasGauge / ioregentry 在旧 iOS 上会以非 0 退出（无该节点）：stdout 可能是错误文本，交给解析器判空
        return string.Join("\n", result.StdOutLines);
    }

    /// <inheritdoc />
    public Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct)
        => ListInstalledXmlAsync(udid, ct, includeDiskUsage: true);

    /// <inheritdoc />
    public async Task<string?> ListInstalledXmlAsync(string udid, CancellationToken ct, bool includeDiskUsage)
    {
        // 回读是只读短命令：30 s 无输出 / 总时长 30 s（07 §3.3）。
        // 仅在 includeDiskUsage=true 时显式请求 StaticDiskUsage / DynamicDiskUsage，避免队列核验与首段列表触发老设备全量闪存统计。
        var args = new List<string>(28)
        {
            "-u", udid, "list", "--xml",
            "-a", "CFBundleIdentifier",
            "-a", "CFBundleDisplayName",
            "-a", "CFBundleName",
            "-a", "CFBundleShortVersionString",
            "-a", "CFBundleVersion",
            "-a", "MinimumOSVersion",
            "-a", "UIDeviceFamily",
            "-a", "ApplicationType",
            "-a", "Path",
            "-a", "Container",
            "-a", "CFBundleExecutable",
        };
        if (includeDiskUsage)
        {
            args.Add("-a"); args.Add("StaticDiskUsage");
            args.Add("-a"); args.Add("DynamicDiskUsage");
        }

        var result = await ProcessRunner.RunAsync(new ProcessRunOptions
        {
            FileName = Tool("ideviceinstaller.exe"),
            Arguments = args,
            WorkingDirectory = ToolkitDir,
            IdleTimeout = ReadbackTimeout,
            TotalTimeout = ReadbackTimeout,

            // XML 里可能有非 ASCII 的 App 名，必须按 UTF-8 读（工具链输出为 UTF-8）
            OutputEncoding = Encoding.UTF8,
        }, ct).ConfigureAwait(false);

        ThrowIfCanceled(result, ct);

        // 超时 / 启动失败 / 退出码非 0 → 结果未知，由 ReadbackService 标"需确认"（07 §3.3）
        if (!result.Started || result.TimedOut || result.ExitCode != 0)
        {
            return null;
        }

        // 只做进程侧：返回原始 XML 文本，解析留在 ReadbackService（可脱离进程单测）
        return string.Join("\n", result.StdOutLines);
    }

    // ── 解析（纯函数，便于回归） ──────────────────────────────────────────────

    /// <summary>
    /// 从 ideviceinstaller 输出行解析**安装段**进度：`Install: CreatingStagingDirectory (5%)` → 5（0..100）。
    /// 2026-11-03 用户给出真机样本（11 个阶段：5/15/20/20/30/40/50/60/70/80/90）——传输段只有 `Transfer: x%`，
    /// 安装段只有这种行，所以两段分别解析、分别显示。
    /// </summary>
    internal static bool TryParseInstallPercent(string line, out double percent)
    {
        percent = 0;
        if (string.IsNullOrWhiteSpace(line)) return false;

        var trimmed = line.Trim();
        if (!trimmed.StartsWith("Install:", StringComparison.Ordinal)) return false;

        var close = trimmed.LastIndexOf(')');
        if (close < 0) return false;
        var open = trimmed.LastIndexOf('(', close);
        if (open < 0 || close <= open + 1) return false;

        var inner = trimmed[(open + 1)..close].Trim();
        if (!inner.EndsWith("%", StringComparison.Ordinal)) return false;
        if (!double.TryParse(inner[..^1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)) return false;

        percent = Math.Clamp(value, 0, 100);
        return true;
    }

    /// <summary>从 ideviceinstaller 输出行解析 <c>Transfer: x%</c> 的百分比（0..100）。</summary>
    internal static bool TryParseTransferPercent(string line, out double percent)
    {
        percent = 0;
        const string marker = "Transfer:";
        var index = line.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (index < 0)
        {
            return false;
        }

        var cursor = index + marker.Length;
        while (cursor < line.Length && (line[cursor] == ' ' || line[cursor] == '\t'))
        {
            cursor++;
        }

        var start = cursor;
        while (cursor < line.Length && (char.IsAsciiDigit(line[cursor]) || line[cursor] == '.'))
        {
            cursor++;
        }

        if (cursor == start)
        {
            return false;
        }

        var number = line[start..cursor];
        while (cursor < line.Length && (line[cursor] == ' ' || line[cursor] == '\t'))
        {
            cursor++;
        }

        if (cursor >= line.Length || line[cursor] != '%')
        {
            return false;
        }

        if (!double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            return false;
        }

        if (value is < 0 or > 100)
        {
            return false;
        }

        percent = value;
        return true;
    }

    private static bool IsErrorLine(string line) =>
        line.StartsWith("ERROR", StringComparison.Ordinal);

    internal static void ThrowIfCanceled(ProcessRunResult result, CancellationToken ct)
    {
        if (!result.Canceled)
            return;
        ct.ThrowIfCancellationRequested();
        throw new OperationCanceledException(result.TimeoutDetail ?? "Operation canceled", ct);
    }

    /// <summary>读 <c>Key: value</c> 形式的输出（ideviceinfo），委托共享层 <see cref="IdeviceShared.IdeviceInfoParser.FindValue"/>。</summary>
    internal static string FindValue(IReadOnlyList<string> lines, string key)
        => IdeviceShared.IdeviceInfoParser.FindValue(lines, key);

    /// <summary>读 <c>Key: long</c> 形式的输出（disk_usage）。</summary>
    private static long? FindLongValue(IReadOnlyList<string> lines, string key)
    {
        var text = FindValue(lines, key);
        if (text.Length == 0)
        {
            return null;
        }

        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            ? value
            : null;
    }

    // ── 工具链定位 ────────────────────────────────────────────────────────────

    /// <summary>
    /// 查找顺序（10 §3.1）：程序目录 → 程序目录\toolkit。
    /// </summary>
    private static string ResolveToolkitDir()
    {
        var candidates = new List<string>
        {
            AppContext.BaseDirectory,
            Path.Combine(AppContext.BaseDirectory, "toolkit"),
        };

        foreach (var dir in candidates)
        {
            if (Directory.Exists(dir) && File.Exists(Path.Combine(dir, "ideviceinstaller.exe")))
            {
                return dir;
            }
        }

        throw new DirectoryNotFoundException(
            "未能找到 ideviceinstaller.exe，已查找：" + string.Join(" | ", candidates));
    }

    private static readonly string[] BundledHelperExeNames =
    {
        "AfcHelper.exe",
        "IdeviceIconHelper.exe",
    };

    /// <summary>
    /// 启动自检（10 §3.1）：随包独立 helper 子进程（AfcHelper.exe / IdeviceIconHelper.exe）必须与主程序同目录。
    /// 缺失任意一项直接抛 <see cref="FileNotFoundException"/> 由启动链路提示并退出，避免运行时静默降级。
    /// </summary>
    internal static void EnsureBundledHelpers(string? programDirectory = null)
    {
        var dir = string.IsNullOrWhiteSpace(programDirectory) ? AppContext.BaseDirectory : programDirectory;
        var missing = new List<string>();
        foreach (var name in BundledHelperExeNames)
        {
            if (!File.Exists(Path.Combine(dir, name)))
                missing.Add(name);
        }

        if (missing.Count > 0)
        {
            throw new FileNotFoundException(
                $"未能找到随包辅助组件：{string.Join("、", missing)}（查找目录：{dir}）",
                Path.Combine(dir, missing[0]));
        }
    }
}

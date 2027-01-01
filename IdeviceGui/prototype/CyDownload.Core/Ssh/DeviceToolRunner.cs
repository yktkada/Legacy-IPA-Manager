using System.IO;
using IdeviceShared;

namespace CyDownloadRefresh.Core.Ssh;

/// <summary>AFC2 探针结果。</summary>
public sealed record Afc2ProbeResult(bool Available, string Channel, bool ToolFound, string RawOutput);

/// <summary>AFC2 文件推送结果。</summary>
public sealed record AfcPushResult(bool Succeeded, int FilesPushed, long BytesPushed, string Message);

/// <summary>外部 libimobiledevice / AfcHelper 子进程抽象（便于单测替身）。</summary>
public interface IDeviceToolRunner
{
    Task<IReadOnlyList<ConnectedIosDevice>> ListDevicesAsync(CancellationToken cancellationToken);
    Task<Afc2ProbeResult> ProbeAfc2Async(string udid, CancellationToken cancellationToken);
    Task<AfcPushResult> PushFilesViaAfc2Async(string udid, string remoteDir, IReadOnlyList<string> localFiles, CancellationToken cancellationToken)
        => Task.FromResult(new AfcPushResult(false, 0, 0, "Not implemented"));
    Task<bool> RestartDeviceAsync(string udid, CancellationToken cancellationToken);
}

/// <summary>
/// 异步调用程序目录下的 `idevice_id.exe`、`ideviceinfo.exe`、`AfcHelper.exe`、`idevicediagnostics.exe`。
/// 全部复用 <see cref="ProcessRunner"/>（无输出判卡死 + 输出上限 + 超时/取消杀进程树 + 全局 KillAll 注册）
/// 与 <see cref="DeviceToolTimeouts"/> 具名超时，严禁阻塞 UI 线程。
/// 契约：取消抛 <see cref="OperationCanceledException"/>；超时返回结果不抛异常。
/// </summary>
public sealed class ProcessDeviceToolRunner : IDeviceToolRunner
{
    private readonly string _baseDirectory;
    private readonly Func<ProcessRunOptions, CancellationToken, Task<ProcessRunResult>> _runProcess;

    public ProcessDeviceToolRunner(string? baseDirectory = null)
        : this(baseDirectory, static (options, ct) => ProcessRunner.RunAsync(options, ct))
    {
    }

    /// <summary>单测注入入口：可替换实际子进程执行器以验证参数 / 超时 / 解析与取消契约。</summary>
    internal ProcessDeviceToolRunner(
        string? baseDirectory,
        Func<ProcessRunOptions, CancellationToken, Task<ProcessRunResult>> runProcess)
    {
        _baseDirectory = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        _runProcess = runProcess ?? throw new ArgumentNullException(nameof(runProcess));
    }

    public async Task<IReadOnlyList<ConnectedIosDevice>> ListDevicesAsync(CancellationToken cancellationToken)
    {
        var ideviceId = ResolveTool("idevice_id.exe");
        if (ideviceId is null)
            return [];

        var listRes = await _runProcess(new ProcessRunOptions
        {
            FileName = ideviceId,
            Arguments = ["-l"],
            WorkingDirectory = WorkingDirectoryOf(ideviceId),
            IdleTimeout = DeviceToolTimeouts.DeviceListTimeout,
            TotalTimeout = DeviceToolTimeouts.DeviceListTimeout,
        }, cancellationToken).ConfigureAwait(false);

        ThrowIfCanceled(listRes, cancellationToken);

        if (!listRes.Started || listRes.TimedOut || listRes.ExitCode != 0)
            return [];

        var udids = new List<string>();
        foreach (var line in listRes.StdOutLines)
        {
            var udid = line.Trim();
            if (udid.Length > 0 && !udids.Contains(udid, StringComparer.Ordinal))
                udids.Add(udid);
        }

        var ideviceInfo = ResolveTool("ideviceinfo.exe");
        var result = new List<ConnectedIosDevice>(udids.Count);
        foreach (var udid in udids)
        {
            if (ideviceInfo is null)
            {
                // 保持既有语义：缺少 ideviceinfo.exe 时仍保留 udid 条目（身份字段空白）。
                result.Add(new ConnectedIosDevice(udid, string.Empty, string.Empty, string.Empty));
                continue;
            }

            var info = await QueryDeviceInfoAsync(ideviceInfo, udid, cancellationToken).ConfigureAwait(false);
            if (info.IsUnsupportedLegacy)
                continue;
            result.Add(new ConnectedIosDevice(udid, info.Name, info.ProductType, info.ProductVersion));
        }

        return result;
    }

    public async Task<Afc2ProbeResult> ProbeAfc2Async(string udid, CancellationToken cancellationToken)
    {
        var afcHelper = ResolveTool("AfcHelper.exe");
        if (afcHelper is null)
            return new Afc2ProbeResult(false, "unknown", false, "AfcHelper.exe not found");

        var res = await _runProcess(new ProcessRunOptions
        {
            FileName = afcHelper,
            Arguments = ["probe-afc2", "--udid", udid],
            WorkingDirectory = WorkingDirectoryOf(afcHelper),
            IdleTimeout = DeviceToolTimeouts.AfcProbeNoOutputTimeout,
            TotalTimeout = DeviceToolTimeouts.AfcProbeTotalTimeout,
            HardTimeout = DeviceToolTimeouts.AfcProbeTotalTimeout + DeviceToolTimeouts.AfcHardTimeoutMargin,
        }, cancellationToken).ConfigureAwait(false);

        ThrowIfCanceled(res, cancellationToken);

        var raw = JoinLines(res.StdOutLines, res.StdErrLines);
        if (res.TimedOut)
        {
            var detail = res.TimeoutDetail ?? "AfcHelper probe timed out";
            raw = raw.Length == 0 ? detail : raw + "\n" + detail;
            return new Afc2ProbeResult(false, "none", true, raw);
        }

        if (!res.Started || res.ExitCode != 0)
        {
            if (!res.Started)
            {
                var startDetail = res.StartError ?? "Failed to start AfcHelper.exe";
                raw = raw.Length == 0 ? startDetail : raw + "\n" + startDetail;
            }
            else if (raw.Length == 0)
            {
                raw = $"AfcHelper exited with {res.ExitCode}";
            }
            return new Afc2ProbeResult(false, "none", true, raw);
        }

        var parsed = IdeviceShared.AfcProtocolParser.ParseLines(res.StdOutLines);
        var available = parsed.Afc2 == true;
        var channel = string.IsNullOrWhiteSpace(parsed.Channel) ? "none" : parsed.Channel;
        return new Afc2ProbeResult(available, channel, true, raw);
    }

    public async Task<AfcPushResult> PushFilesViaAfc2Async(
        string udid,
        string remoteDir,
        IReadOnlyList<string> localFiles,
        CancellationToken cancellationToken)
    {
        if (localFiles.Count == 0)
            return new AfcPushResult(true, 0, 0, "OK");

        var afcHelper = ResolveTool("AfcHelper.exe");
        if (afcHelper is null)
            return new AfcPushResult(false, 0, 0, "AfcHelper.exe not found");

        var args = new List<string>(5 + localFiles.Count * 2)
        {
            IdeviceShared.AfcBackupContracts.CommandPushFiles,
            IdeviceShared.AfcBackupContracts.FlagUdid, udid,
            IdeviceShared.AfcBackupContracts.FlagRemoteDir, remoteDir,
        };
        foreach (var file in localFiles)
        {
            args.Add(IdeviceShared.AfcBackupContracts.FlagFile);
            args.Add(file);
        }

        var res = await _runProcess(new ProcessRunOptions
        {
            FileName = afcHelper,
            Arguments = args,
            WorkingDirectory = WorkingDirectoryOf(afcHelper),
            IdleTimeout = DeviceToolTimeouts.AfcTransferNoOutputTimeout,
            TotalTimeout = DeviceToolTimeouts.AfcTransferTotalTimeout,
            HardTimeout = DeviceToolTimeouts.AfcTransferTotalTimeout + DeviceToolTimeouts.AfcHardTimeoutMargin,
        }, cancellationToken).ConfigureAwait(false);

        ThrowIfCanceled(res, cancellationToken);

        var parsed = IdeviceShared.AfcProtocolParser.ParseLines(res.StdOutLines);

        if (res.Started && !res.TimedOut && res.ExitCode == 0)
        {
            return new AfcPushResult(
                true,
                parsed.Files ?? localFiles.Count,
                parsed.Bytes ?? 0,
                "OK");
        }

        var detail = JoinLines(res.StdErrLines);
        if (detail.Length == 0)
            detail = JoinLines(res.StdOutLines);
        if (res.TimedOut)
        {
            var timeoutDetail = res.TimeoutDetail ?? "AfcHelper timed out";
            detail = detail.Length == 0 ? timeoutDetail : detail + "\n" + timeoutDetail;
        }
        else if (detail.Length == 0)
        {
            detail = res.Started
                ? $"AfcHelper exited with {res.ExitCode}"
                : res.StartError ?? "Failed to start AfcHelper.exe";
        }
        return new AfcPushResult(false, 0, 0, detail);
    }

    public async Task<bool> RestartDeviceAsync(string udid, CancellationToken cancellationToken)
    {
        var diag = ResolveTool("idevicediagnostics.exe");
        if (diag is null)
            return false;

        var res = await _runProcess(new ProcessRunOptions
        {
            FileName = diag,
            Arguments = ["-u", udid, "restart"],
            WorkingDirectory = WorkingDirectoryOf(diag),
            IdleTimeout = DeviceToolTimeouts.DeviceRestartNoOutputTimeout,
            TotalTimeout = DeviceToolTimeouts.DeviceRestartTotalTimeout,
        }, cancellationToken).ConfigureAwait(false);

        ThrowIfCanceled(res, cancellationToken);

        return res.Started && !res.TimedOut && res.ExitCode == 0;
    }

    private string? ResolveTool(string exeName)
    {
        var candidates = new[]
        {
            Path.Combine(_baseDirectory, exeName),
            Path.Combine(_baseDirectory, "toolkit", exeName),
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    private static string WorkingDirectoryOf(string exePath)
        => Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

    private async Task<(string Name, string ProductType, string ProductVersion, bool IsUnsupportedLegacy)> QueryDeviceInfoAsync(
        string exePath,
        string udid,
        CancellationToken ct)
    {
        // 单次全量 `ideviceinfo -u <udid>`（对齐 CliRunner：15 s 超时），替代原 3 次串行 `-k`。
        var res = await _runProcess(new ProcessRunOptions
        {
            FileName = exePath,
            Arguments = ["-u", udid],
            WorkingDirectory = WorkingDirectoryOf(exePath),
            IdleTimeout = DeviceToolTimeouts.DeviceInfoTimeout,
            TotalTimeout = DeviceToolTimeouts.DeviceInfoTimeout,
        }, ct).ConfigureAwait(false);

        ThrowIfCanceled(res, ct);

        // 保持既有语义：单次探测失败（超时 / 启动失败 / 非 0）仍保留 udid 条目，身份字段空白。
        // 仅在明确命中 lockdown SSL 错误且只读 `-s` 回退返回 ProtocolVersion: 1 时忽略早期 iPhone OS 1.x 设备（对齐主程序 CliRunner）。
        if (!res.Started || res.TimedOut || res.ExitCode != 0)
        {
            if (res.Started && !res.TimedOut && res.ExitCode != 0
                && IdeviceInfoParser.IsLockdownSslError(res.StdErrLines))
            {
                var simple = await _runProcess(new ProcessRunOptions
                {
                    FileName = exePath,
                    Arguments = ["-u", udid, "-s"],
                    WorkingDirectory = WorkingDirectoryOf(exePath),
                    IdleTimeout = DeviceToolTimeouts.DeviceSingleKeyTimeout,
                    TotalTimeout = DeviceToolTimeouts.DeviceSingleKeyTimeout,
                }, ct).ConfigureAwait(false);

                ThrowIfCanceled(simple, ct);

                if (simple.Started && !simple.TimedOut && simple.ExitCode == 0
                    && IdeviceInfoParser.IsUnsupportedProtocolV1(simple.StdOutLines))
                {
                    return (
                        FindInfoValue(simple.StdOutLines, "DeviceName"),
                        string.Empty,
                        string.Empty,
                        true);
                }
            }

            return (string.Empty, string.Empty, string.Empty, false);
        }

        return (
            FindInfoValue(res.StdOutLines, "DeviceName"),
            FindInfoValue(res.StdOutLines, "ProductType"),
            FindInfoValue(res.StdOutLines, "ProductVersion"),
            false);
    }

    private static void ThrowIfCanceled(ProcessRunResult res, CancellationToken ct)
    {
        if (!res.Canceled)
            return;
        ct.ThrowIfCancellationRequested();
        throw new OperationCanceledException(res.TimeoutDetail ?? "Operation canceled", ct);
    }

    /// <summary>按行首精确键名（如 <c>DeviceName: </c>）解析 ideviceinfo 输出，委托共享层 <see cref="IdeviceInfoParser.FindValue"/>。</summary>
    internal static string FindInfoValue(IReadOnlyList<string> lines, string key)
        => IdeviceInfoParser.FindValue(lines, key);

    private static string JoinLines(params IReadOnlyList<string>[] lineSets)
    {
        var all = new List<string>();
        foreach (var set in lineSets)
        {
            foreach (var line in set)
            {
                if (!string.IsNullOrWhiteSpace(line))
                    all.Add(line);
            }
        }
        return string.Join("\n", all).Trim();
    }
}
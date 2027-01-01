using System.IO;
using System.Text;
using IdeviceShared;

namespace IdeviceGui.Services;

/// <summary>
/// <see cref="IAfcHelper"/> 的进程实现：启动 <c>程序目录\AfcHelper.exe</c>（docs/10 §3.1、docs/19 §5 协议），
/// 按操作区分总时长 + 无输出判卡死（clean 180s/60s；space &amp; probe 30s/15s；backup/restore/extract 30min/60s），
/// 超时 <c>Kill(entireProcessTree: true)</c>。
/// 主程序不直接 P/Invoke AFC；协议键与 stdout 解析统一复用 <see cref="AfcBackupContracts"/> 与 <see cref="AfcProtocolParser"/>。
/// </summary>
internal sealed class AfcHelperRunner : IAfcHelper
{
    private const string HelperFileName = "AfcHelper.exe";

    /// <summary>AFC helper 清理超时判据：180 s 总时长 + 60 s 无输出。</summary>
    private static readonly TimeSpan CleanTotalTimeout = TimeSpan.FromSeconds(180);
    private static readonly TimeSpan CleanNoOutputTimeout = TimeSpan.FromSeconds(60);

    /// <summary>AFC helper 空间与通道探测超时判据：30 s 总时长 + 15 s 无输出（真源见 <see cref="DeviceToolTimeouts"/>）。</summary>
    private static readonly TimeSpan SpaceTotalTimeout = DeviceToolTimeouts.AfcProbeTotalTimeout;
    private static readonly TimeSpan SpaceNoOutputTimeout = DeviceToolTimeouts.AfcProbeNoOutputTimeout;

    /// <summary>AFC2 传输（备份/恢复/提取 IPA）超时判据：30 min 总时长 + 60 s 无输出（docs/19 §2.1；真源见 <see cref="DeviceToolTimeouts"/>）。</summary>
    private static readonly TimeSpan TransferTotalTimeout = DeviceToolTimeouts.AfcTransferTotalTimeout;
    private static readonly TimeSpan TransferNoOutputTimeout = DeviceToolTimeouts.AfcTransferNoOutputTimeout;

    /// <summary>进度上报最小节流间隔（100 ms，硬约束 #8）。</summary>
    internal static readonly TimeSpan ProgressThrottleInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>硬上限余量：总时长 + 杀树与排空输出的余量（真源见 <see cref="DeviceToolTimeouts"/>）。</summary>
    private static readonly TimeSpan HardTimeoutMargin = DeviceToolTimeouts.AfcHardTimeoutMargin;

    private const string TimeoutWarning = "已结束 AfcHelper：超时";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _helperPath;
    private readonly TimeSpan _cleanTotalTimeout;
    private readonly TimeSpan _cleanNoOutputTimeout;
    private readonly TimeSpan _spaceTotalTimeout;
    private readonly TimeSpan _spaceNoOutputTimeout;
    private readonly TimeSpan _transferTotalTimeout;
    private readonly TimeSpan _transferNoOutputTimeout;

    /// <summary>默认在同目录找 AfcHelper.exe；测试可显式指定路径与超时。</summary>
    public AfcHelperRunner(
        string? helperPath = null,
        TimeSpan? cleanTotalTimeout = null,
        TimeSpan? cleanNoOutputTimeout = null,
        TimeSpan? spaceTotalTimeout = null,
        TimeSpan? spaceNoOutputTimeout = null,
        TimeSpan? transferTotalTimeout = null,
        TimeSpan? transferNoOutputTimeout = null)
    {
        _helperPath = helperPath ?? Path.Combine(AppContext.BaseDirectory, HelperFileName);
        _cleanTotalTimeout = cleanTotalTimeout ?? CleanTotalTimeout;
        _cleanNoOutputTimeout = cleanNoOutputTimeout ?? CleanNoOutputTimeout;
        _spaceTotalTimeout = spaceTotalTimeout ?? SpaceTotalTimeout;
        _spaceNoOutputTimeout = spaceNoOutputTimeout ?? SpaceNoOutputTimeout;
        _transferTotalTimeout = transferTotalTimeout ?? TransferTotalTimeout;
        _transferNoOutputTimeout = transferNoOutputTimeout ?? TransferNoOutputTimeout;
    }

    public async Task<AfcCleanOutcome> CleanStagingAsync(string udid, IProgress<string>? log, CancellationToken ct)
    {
        if (!File.Exists(_helperPath))
        {
            log?.Report($"未能找到 AfcHelper：{_helperPath}");
            return MissingHelperCleanOutcome();
        }

        HelperRun run;
        try
        {
            run = await RunAsync(
                [AfcBackupContracts.CommandClean, AfcBackupContracts.FlagUdid, udid],
                log,
                onProgress: null,
                _cleanNoOutputTimeout,
                _cleanTotalTimeout,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Report("未能启动 AfcHelper：" + ex.Message);
            return new AfcCleanOutcome(0, DeviceUnreachable: false, TimedOut: false, Warning: "未能启动 AfcHelper：" + ex.Message);
        }

        return ToCleanOutcome(run);
    }

    public async Task<AfcSpaceOutcome> QuerySpaceAsync(string udid, CancellationToken ct, IProgress<string>? log = null)
    {
        if (!File.Exists(_helperPath))
        {
            log?.Report($"未能找到 AfcHelper.exe（{_helperPath}）");
            return new AfcSpaceOutcome(DeviceUnreachable: false, TimedOut: false, TotalBytes: 0, FreeBytes: 0,
                Error: $"未能找到 AfcHelper.exe（{_helperPath}）");
        }

        HelperRun run;
        try
        {
            run = await RunAsync(
                [AfcBackupContracts.CommandSpace, AfcBackupContracts.FlagUdid, udid],
                log,
                onProgress: null,
                _spaceNoOutputTimeout,
                _spaceTotalTimeout,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Report("未能启动 AfcHelper：" + ex.Message);
            return new AfcSpaceOutcome(false, false, 0, 0, "未能启动 AfcHelper：" + ex.Message);
        }

        return ToSpaceOutcome(run);
    }

    public async Task<(AfcCleanOutcome Clean, AfcSpaceOutcome? Space)> CleanAndQuerySpaceAsync(
        string udid,
        IProgress<string>? log,
        CancellationToken ct)
    {
        if (!File.Exists(_helperPath))
        {
            log?.Report($"未能找到 AfcHelper：{_helperPath}");
            return (MissingHelperCleanOutcome(), null);
        }

        HelperRun run;
        try
        {
            run = await RunAsync(
                [AfcBackupContracts.CommandCleanSpace, AfcBackupContracts.FlagUdid, udid],
                log,
                onProgress: null,
                _cleanNoOutputTimeout,
                _cleanTotalTimeout,
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Report("未能启动 AfcHelper：" + ex.Message);
            return (new AfcCleanOutcome(0, DeviceUnreachable: false, TimedOut: false, Warning: "未能启动 AfcHelper：" + ex.Message), null);
        }

        var clean = ToCleanOutcome(run);
        if (clean.TimedOut || clean.DeviceUnreachable)
            return (clean, null);

        var parsed = ParseStdout(run.Stdout);
        AfcSpaceOutcome? space = null;
        if (parsed.Total is { } total && parsed.Free is { } free && total > 0 && free >= 0 && free <= total)
            space = new AfcSpaceOutcome(DeviceUnreachable: false, TimedOut: false, total, free, Error: null);
        else if (!string.IsNullOrWhiteSpace(parsed.SpaceError))
            space = new AfcSpaceOutcome(DeviceUnreachable: false, TimedOut: false, 0, 0, parsed.SpaceError);
        return (clean, space);
    }

    public async Task<AfcProbeOutcome> ProbeAfc2Async(
        string udid,
        string? bundleId,
        IProgress<string>? log,
        CancellationToken ct)
    {
        if (!File.Exists(_helperPath))
        {
            log?.Report($"未能找到 AfcHelper.exe（{_helperPath}）");
            return new AfcProbeOutcome(false, false, false, false, AfcBackupContracts.ChannelNone,
                $"未能找到 AfcHelper.exe（{_helperPath}）");
        }

        var args = new List<string>
        {
            AfcBackupContracts.CommandProbeAfc2,
            AfcBackupContracts.FlagUdid, udid,
        };
        if (!string.IsNullOrWhiteSpace(bundleId))
        {
            args.Add(AfcBackupContracts.FlagBundleId);
            args.Add(bundleId);
        }

        HelperRun run;
        try
        {
            run = await RunAsync(args, log, onProgress: null, _spaceNoOutputTimeout, _spaceTotalTimeout, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Report("未能启动 AfcHelper：" + ex.Message);
            return new AfcProbeOutcome(false, false, false, false, AfcBackupContracts.ChannelNone, "未能启动 AfcHelper：" + ex.Message);
        }

        return ToProbeOutcome(run);
    }

    public async Task<AfcBackupDataOutcome> BackupDataAsync(
        AfcBackupDataRequest request,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct)
    {
        if (!File.Exists(_helperPath))
        {
            log?.Report($"未能找到 AfcHelper.exe（{_helperPath}）");
            return new AfcBackupDataOutcome(false, false, "", 0, 0, 0, "",
                $"未能找到 AfcHelper.exe（{_helperPath}）");
        }

        var args = new List<string>
        {
            AfcBackupContracts.CommandBackupData,
            AfcBackupContracts.FlagUdid, request.Udid,
            AfcBackupContracts.FlagContainer, request.RemoteContainerRoot,
            AfcBackupContracts.FlagOut, request.LocalOutDir,
            AfcBackupContracts.FlagIncludeCaches, request.IncludeCaches ? "1" : "0",
            AfcBackupContracts.FlagFlushToDisk, request.FlushToDisk ? "1" : "0",
            AfcBackupContracts.FlagChannel, string.IsNullOrWhiteSpace(request.Channel) ? AfcBackupContracts.ChannelAuto : request.Channel,
        };
        AddOptionalArg(args, AfcBackupContracts.FlagBundleId, request.BundleId);
        AddOptionalArg(args, AfcBackupContracts.FlagAppName, request.AppName);
        AddOptionalArg(args, AfcBackupContracts.FlagShortVersion, request.ShortVersion);
        AddOptionalArg(args, AfcBackupContracts.FlagBundleVersion, request.BundleVersion);
        AddOptionalArg(args, AfcBackupContracts.FlagDeviceModel, request.DeviceModel);
        AddOptionalArg(args, AfcBackupContracts.FlagIosVersion, request.IosVersion);

        HelperRun run;
        try
        {
            run = await RunAsync(args, log, progress, _transferNoOutputTimeout, _transferTotalTimeout, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Report("未能启动 AfcHelper：" + ex.Message);
            return new AfcBackupDataOutcome(false, false, "", 0, 0, 0, "", "未能启动 AfcHelper：" + ex.Message);
        }

        return ToBackupDataOutcome(run);
    }

    public async Task<AfcRestoreDataOutcome> RestoreDataAsync(
        AfcRestoreDataRequest request,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct)
    {
        if (!File.Exists(_helperPath))
        {
            log?.Report($"未能找到 AfcHelper.exe（{_helperPath}）");
            return new AfcRestoreDataOutcome(false, false, "", 0, 0, 0, 0, 0,
                $"未能找到 AfcHelper.exe（{_helperPath}）");
        }

        var args = new List<string>
        {
            AfcBackupContracts.CommandRestoreData,
            AfcBackupContracts.FlagUdid, request.Udid,
            AfcBackupContracts.FlagContainer, request.RemoteContainerRoot,
            AfcBackupContracts.FlagIn, request.LocalBackupDir,
            AfcBackupContracts.FlagClearBeforeRestore, request.ClearBeforeRestore ? "1" : "0",
            AfcBackupContracts.FlagChannel, string.IsNullOrWhiteSpace(request.Channel) ? AfcBackupContracts.ChannelAuto : request.Channel,
        };
        AddOptionalArg(args, AfcBackupContracts.FlagBundleId, request.BundleId);

        HelperRun run;
        try
        {
            run = await RunAsync(args, log, progress, _transferNoOutputTimeout, _transferTotalTimeout, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Report("未能启动 AfcHelper：" + ex.Message);
            return new AfcRestoreDataOutcome(false, false, "", 0, 0, 0, 0, 0, "未能启动 AfcHelper：" + ex.Message);
        }

        return ToRestoreDataOutcome(run);
    }

    public async Task<AfcExtractIpaOutcome> ExtractIpaAsync(
        AfcExtractIpaRequest request,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct)
    {
        if (!File.Exists(_helperPath))
        {
            log?.Report($"未能找到 AfcHelper.exe（{_helperPath}）");
            return new AfcExtractIpaOutcome(false, false, "", 0, 0, 0, "",
                $"未能找到 AfcHelper.exe（{_helperPath}）");
        }

        var args = new List<string>
        {
            AfcBackupContracts.CommandExtractIpa,
            AfcBackupContracts.FlagUdid, request.Udid,
            AfcBackupContracts.FlagAppPath, request.RemoteAppPath,
            AfcBackupContracts.FlagOut, request.LocalIpaPath,
            AfcBackupContracts.FlagChannel, string.IsNullOrWhiteSpace(request.Channel) ? AfcBackupContracts.ChannelAuto : request.Channel,
        };
        AddOptionalArg(args, AfcBackupContracts.FlagContainer, request.RemoteContainerRoot);
        AddOptionalArg(args, AfcBackupContracts.FlagBundleId, request.BundleId);

        HelperRun run;
        try
        {
            run = await RunAsync(args, log, progress, _transferNoOutputTimeout, _transferTotalTimeout, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Report("未能启动 AfcHelper：" + ex.Message);
            return new AfcExtractIpaOutcome(false, false, "", 0, 0, 0, "", "未能启动 AfcHelper：" + ex.Message);
        }

        return ToExtractIpaOutcome(run);
    }

    public async Task<AfcListDirOutcome> ListDirectoryAsync(
        AfcListDirRequest request,
        IProgress<string>? log,
        CancellationToken ct)
    {
        var channel = string.IsNullOrWhiteSpace(request.Channel) ? AfcBackupContracts.ChannelAfc : request.Channel;
        if (!await Task.Run(() => File.Exists(_helperPath), ct).ConfigureAwait(false))
        {
            var err = $"未能找到 AfcHelper.exe（{_helperPath}）";
            log?.Report(err);
            return new AfcListDirOutcome(false, false, false, channel, request.RemotePath, Array.Empty<AfcBrowseEntry>(), false, err);
        }

        var args = new List<string>
        {
            AfcBackupContracts.CommandListDir,
            AfcBackupContracts.FlagUdid, request.Udid,
            AfcBackupContracts.FlagPath, string.IsNullOrWhiteSpace(request.RemotePath) ? "/" : request.RemotePath,
            AfcBackupContracts.FlagChannel, channel,
        };
        AddOptionalArg(args, AfcBackupContracts.FlagBundleId, request.BundleId);

        HelperRun run;
        try
        {
            run = await RunAsync(args, log, onProgress: null, _spaceNoOutputTimeout, _spaceTotalTimeout, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var err = "未能启动 AfcHelper：" + ex.Message;
            log?.Report(err);
            return new AfcListDirOutcome(false, false, false, channel, request.RemotePath, Array.Empty<AfcBrowseEntry>(), false, err);
        }

        return ToListDirOutcome(run, channel, request.RemotePath);
    }

    public async Task<AfcPullPathOutcome> PullPathAsync(
        AfcPullPathRequest request,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? progress,
        CancellationToken ct)
    {
        var channel = string.IsNullOrWhiteSpace(request.Channel) ? AfcBackupContracts.ChannelAfc : request.Channel;
        if (!await Task.Run(() => File.Exists(_helperPath), ct).ConfigureAwait(false))
        {
            var err = $"未能找到 AfcHelper.exe（{_helperPath}）";
            log?.Report(err);
            return new AfcPullPathOutcome(false, false, false, channel, 0, 0, 0, request.LocalOutPath, err);
        }

        var args = new List<string>
        {
            AfcBackupContracts.CommandPullPath,
            AfcBackupContracts.FlagUdid, request.Udid,
            AfcBackupContracts.FlagPath, request.RemotePath,
            AfcBackupContracts.FlagOut, request.LocalOutPath,
            AfcBackupContracts.FlagChannel, channel,
        };
        AddOptionalArg(args, AfcBackupContracts.FlagBundleId, request.BundleId);

        HelperRun run;
        try
        {
            run = await RunAsync(args, log, progress, _transferNoOutputTimeout, _transferTotalTimeout, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            var err = "未能启动 AfcHelper：" + ex.Message;
            log?.Report(err);
            return new AfcPullPathOutcome(false, false, false, channel, 0, 0, 0, request.LocalOutPath, err);
        }

        return ToPullPathOutcome(run, channel, request.LocalOutPath);
    }

    public async Task<AfcInspectAppsOutcome> InspectAppsAsync(
        string udid,
        IReadOnlyList<AfcInspectAppRequest> apps,
        IProgress<string>? log,
        CancellationToken ct)
    {
        if (apps.Count == 0)
            return new AfcInspectAppsOutcome(false, false, true, Array.Empty<AfcInspectAppResult>(), null);

        if (!File.Exists(_helperPath))
        {
            log?.Report($"未能找到 AfcHelper.exe（{_helperPath}）");
            return new AfcInspectAppsOutcome(false, false, false, Array.Empty<AfcInspectAppResult>(),
                $"未能找到 AfcHelper.exe（{_helperPath}）");
        }

        // 只写程序目录（硬约束 #7）：优先使用启动期已定向到 <data>\tmp 的目录，绝不回退用户 %TEMP%/AppData。
        var tmpDir = ResolveLocalTempDir();
        string? listPath = null;
        try
        {
            Directory.CreateDirectory(tmpDir);
            listPath = Path.Combine(tmpDir, $"inspect-apps-{Guid.NewGuid():N}.txt");
            var lines = new List<string>(apps.Count);
            foreach (var app in apps)
            {
                if (string.IsNullOrWhiteSpace(app.BundleId) || string.IsNullOrWhiteSpace(app.AppPath))
                    continue;
                lines.Add($"{app.BundleId}\t{app.AppPath}\t{app.Executable}");
            }
            if (lines.Count == 0)
                return new AfcInspectAppsOutcome(false, false, true, Array.Empty<AfcInspectAppResult>(), null);

            await File.WriteAllLinesAsync(listPath, lines, Utf8NoBom, ct).ConfigureAwait(false);
            var run = await RunAsync(
                [
                    AfcBackupContracts.CommandInspectApps,
                    AfcBackupContracts.FlagUdid, udid,
                    AfcBackupContracts.FlagAppsFile, listPath,
                ],
                log,
                onProgress: null,
                _cleanNoOutputTimeout,
                _cleanTotalTimeout,
                ct).ConfigureAwait(false);

            return ToInspectAppsOutcome(run);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            log?.Report("批量探测应用加密状态失败：" + ex.Message);
            return new AfcInspectAppsOutcome(false, false, false, Array.Empty<AfcInspectAppResult>(), ex.Message);
        }
        finally
        {
            if (listPath is not null)
            {
                try { File.Delete(listPath); } catch { /* 临时清单清理失败不影响结果 */ }
            }
        }
    }

    private static string ResolveLocalTempDir()
    {
        var configured = Environment.GetEnvironmentVariable("SQLITE_TMPDIR");
        if (!string.IsNullOrWhiteSpace(configured))
            return configured;
        return Path.Combine(AppContext.BaseDirectory, "data", "tmp");
    }

    internal static AfcInspectAppsOutcome ToInspectAppsOutcome(HelperRun run)
    {
        if (run.TimedOut)
            return new AfcInspectAppsOutcome(false, true, false, Array.Empty<AfcInspectAppResult>(), TimeoutWarning);

        var parsed = ParseStdout(run.Stdout);
        if (parsed.Unreachable)
            return new AfcInspectAppsOutcome(true, false, false, Array.Empty<AfcInspectAppResult>(), FirstLine(run.Stderr) ?? "设备不可达");

        if (run.ExitCode != AfcBackupContracts.ExitOk)
            return new AfcInspectAppsOutcome(false, false, false, Array.Empty<AfcInspectAppResult>(), FirstLine(run.Stderr) ?? $"AfcHelper 退出码 {run.ExitCode}");

        var afc2 = parsed.Afc2 ?? false;
        var results = new List<AfcInspectAppResult>();
        var prefix = AfcBackupContracts.KeyApp + "=";
        foreach (var raw in run.Stdout)
        {
            if (!raw.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            var payload = raw[prefix.Length..];
            var parts = payload.Split('\t');
            if (parts.Length < 4) continue;
            var bundleId = parts[0].Trim();
            if (bundleId.Length == 0) continue;
            var cryptState = MachOCryptInfo.ParseProtocolToken(parts[1]);
            var hasProvision = parts[2].Trim() == "1";
            var hasScInfo = parts[3].Trim() == "1";
            var detail = parts.Length >= 5 ? parts[4].Trim() : "";
            var appleId = parts.Length >= 6 ? DecodeOptionalBase64(parts[5]) : null;
            var purchaseDate = parts.Length >= 7 ? DecodeOptionalBase64(parts[6]) : null;
            var archs = parts.Length >= 8 ? parts[7].Trim() : null;
            if (string.IsNullOrEmpty(archs) || archs == "-") archs = null;
            results.Add(new AfcInspectAppResult(bundleId, cryptState, hasProvision, hasScInfo, detail, appleId, purchaseDate, archs));
        }

        return new AfcInspectAppsOutcome(false, false, afc2, results, null);
    }

    private static string? DecodeOptionalBase64(string raw)
    {
        var text = raw.Trim();
        if (text.Length == 0 || text == "-") return null;
        try
        {
            var bytes = Convert.FromBase64String(text);
            return ITunesMetadataReader.NormalizeAppleId(Encoding.UTF8.GetString(bytes));
        }
        catch
        {
            return null;
        }
    }

    internal static AfcCleanOutcome ToCleanOutcome(HelperRun run)
    {
        if (run.TimedOut)
            return new AfcCleanOutcome(0, DeviceUnreachable: false, TimedOut: true, Warning: TimeoutWarning);

        var parsed = ParseStdout(run.Stdout);
        if (parsed.Unreachable)
            return new AfcCleanOutcome(0, DeviceUnreachable: true, TimedOut: false, Warning: null);

        var warnings = new List<string>(parsed.Warnings);
        if (run.ExitCode != AfcBackupContracts.ExitOk)
        {
            var first = FirstLine(run.Stderr);
            warnings.Add(first is null ? $"AfcHelper 退出码 {run.ExitCode}" : $"AfcHelper 退出码 {run.ExitCode}：{first}");
        }
        else if (parsed.Removed is null)
        {
            warnings.Add("AfcHelper 未返回 removed");
        }

        return new AfcCleanOutcome(
            parsed.Removed ?? 0,
            DeviceUnreachable: false,
            TimedOut: false,
            Warning: warnings.Count == 0 ? null : string.Join("；", warnings));
    }

    internal static AfcSpaceOutcome ToSpaceOutcome(HelperRun run)
    {
        if (run.TimedOut)
            return new AfcSpaceOutcome(DeviceUnreachable: false, TimedOut: true, TotalBytes: 0, FreeBytes: 0, Error: TimeoutWarning);

        var parsed = ParseStdout(run.Stdout);
        if (parsed.Unreachable)
            return new AfcSpaceOutcome(DeviceUnreachable: true, TimedOut: false, TotalBytes: 0, FreeBytes: 0, Error: null);

        if (run.ExitCode != AfcBackupContracts.ExitOk)
        {
            var error = FirstLine(run.Stderr) ?? $"AfcHelper 退出码 {run.ExitCode}";
            return new AfcSpaceOutcome(false, false, 0, 0, error);
        }

        if (parsed.Total is not { } total || parsed.Free is not { } free)
            return new AfcSpaceOutcome(false, false, 0, 0, "AfcHelper 输出缺少 total/free");

        if (total <= 0 || free < 0 || free > total)
            return new AfcSpaceOutcome(false, false, 0, 0, $"AFC 返回的容量数值异常（total={total}，free={free}）");

        return new AfcSpaceOutcome(DeviceUnreachable: false, TimedOut: false, TotalBytes: total, FreeBytes: free, Error: null);
    }

    internal static AfcProbeOutcome ToProbeOutcome(HelperRun run)
    {
        if (run.TimedOut)
            return new AfcProbeOutcome(false, true, false, false, AfcBackupContracts.ChannelNone, TimeoutWarning);

        var parsed = ParseStdout(run.Stdout);
        if (parsed.Unreachable)
            return new AfcProbeOutcome(true, false, false, false, AfcBackupContracts.ChannelNone, FirstLine(run.Stderr));

        if (run.ExitCode != AfcBackupContracts.ExitOk)
            return new AfcProbeOutcome(false, false, false, false, AfcBackupContracts.ChannelNone,
                FirstLine(run.Stderr) ?? $"AfcHelper 退出码 {run.ExitCode}");

        return new AfcProbeOutcome(
            DeviceUnreachable: false,
            TimedOut: false,
            Afc2: parsed.Afc2 == true,
            HouseArrest: parsed.HouseArrest == true,
            Channel: string.IsNullOrWhiteSpace(parsed.Channel) ? AfcBackupContracts.ChannelNone : parsed.Channel,
            Error: null);
    }

    internal static AfcBackupDataOutcome ToBackupDataOutcome(HelperRun run)
    {
        if (run.TimedOut)
            return new AfcBackupDataOutcome(false, true, "", 0, 0, 0, "", TimeoutWarning);

        var parsed = ParseStdout(run.Stdout);
        if (parsed.Unreachable)
            return new AfcBackupDataOutcome(true, false, "", 0, 0, 0, "", FirstLine(run.Stderr));

        if (run.ExitCode != AfcBackupContracts.ExitOk)
            return new AfcBackupDataOutcome(false, false, "", 0, 0, 0, "",
                FirstLine(run.Stderr) ?? $"AfcHelper 退出码 {run.ExitCode}");

        return new AfcBackupDataOutcome(
            DeviceUnreachable: false,
            TimedOut: false,
            Channel: parsed.Channel ?? "",
            Files: parsed.Files ?? 0,
            Bytes: parsed.Bytes ?? 0,
            SkippedLinks: parsed.SkippedLinks ?? 0,
            ManifestPath: parsed.Manifest ?? "",
            Error: null);
    }

    internal static AfcRestoreDataOutcome ToRestoreDataOutcome(HelperRun run)
    {
        if (run.TimedOut)
            return new AfcRestoreDataOutcome(false, true, "", 0, 0, 0, 0, 0, TimeoutWarning);

        var parsed = ParseStdout(run.Stdout);
        if (parsed.Unreachable)
            return new AfcRestoreDataOutcome(true, false, "", 0, 0, 0, 0, 0, FirstLine(run.Stderr));

        if (run.ExitCode != AfcBackupContracts.ExitOk)
            return new AfcRestoreDataOutcome(false, false, "", 0, 0, 0, 0, 0,
                FirstLine(run.Stderr) ?? $"AfcHelper 退出码 {run.ExitCode}");

        return new AfcRestoreDataOutcome(
            DeviceUnreachable: false,
            TimedOut: false,
            Channel: parsed.Channel ?? "",
            Files: parsed.Files ?? 0,
            Bytes: parsed.Bytes ?? 0,
            SkippedLinks: parsed.SkippedLinks ?? 0,
            Cleared: parsed.Cleared ?? 0,
            Verified: parsed.Verified ?? 0,
            Error: null);
    }

    internal static AfcExtractIpaOutcome ToExtractIpaOutcome(HelperRun run)
    {
        if (run.TimedOut)
            return new AfcExtractIpaOutcome(false, true, "", 0, 0, 0, "", TimeoutWarning);

        var parsed = ParseStdout(run.Stdout);
        if (parsed.Unreachable)
            return new AfcExtractIpaOutcome(true, false, "", 0, 0, 0, "", FirstLine(run.Stderr));

        if (run.ExitCode != AfcBackupContracts.ExitOk)
            return new AfcExtractIpaOutcome(false, false, "", 0, 0, 0, "",
                FirstLine(run.Stderr) ?? $"AfcHelper 退出码 {run.ExitCode}");

        return new AfcExtractIpaOutcome(
            DeviceUnreachable: false,
            TimedOut: false,
            Channel: parsed.Channel ?? "",
            Files: parsed.Files ?? 0,
            Bytes: parsed.Bytes ?? 0,
            SkippedLinks: parsed.SkippedLinks ?? 0,
            IpaPath: parsed.Ipa ?? "",
            Error: null);
    }

    internal static AfcListDirOutcome ToListDirOutcome(HelperRun run, string fallbackChannel, string remotePath)
    {
        if (run.TimedOut)
            return new AfcListDirOutcome(false, false, true, fallbackChannel, remotePath, Array.Empty<AfcBrowseEntry>(), false, TimeoutWarning);

        var parsed = ParseStdout(run.Stdout);
        if (parsed.Unreachable)
            return new AfcListDirOutcome(false, true, false, parsed.Channel ?? fallbackChannel, remotePath, Array.Empty<AfcBrowseEntry>(), false, FirstLine(run.Stderr) ?? "设备不可达");

        if (run.ExitCode != AfcBackupContracts.ExitOk)
            return new AfcListDirOutcome(false, false, false, parsed.Channel ?? fallbackChannel, remotePath, Array.Empty<AfcBrowseEntry>(), false,
                FirstLine(run.Stderr) ?? $"AfcHelper 退出码 {run.ExitCode}");

        return new AfcListDirOutcome(
            Success: true,
            DeviceUnreachable: false,
            TimedOut: false,
            Channel: string.IsNullOrWhiteSpace(parsed.Channel) ? fallbackChannel : parsed.Channel,
            RemotePath: remotePath,
            Entries: parsed.Entries,
            Truncated: parsed.Truncated,
            Error: "");
    }

    internal static AfcPullPathOutcome ToPullPathOutcome(HelperRun run, string fallbackChannel, string fallbackOutPath)
    {
        if (run.TimedOut)
            return new AfcPullPathOutcome(false, false, true, fallbackChannel, 0, 0, 0, fallbackOutPath, TimeoutWarning);

        var parsed = ParseStdout(run.Stdout);
        if (parsed.Unreachable)
            return new AfcPullPathOutcome(false, true, false, parsed.Channel ?? fallbackChannel, 0, 0, 0, fallbackOutPath, FirstLine(run.Stderr) ?? "设备不可达");

        if (run.ExitCode != AfcBackupContracts.ExitOk)
            return new AfcPullPathOutcome(false, false, false, parsed.Channel ?? fallbackChannel, 0, 0, 0, fallbackOutPath,
                FirstLine(run.Stderr) ?? $"AfcHelper 退出码 {run.ExitCode}");

        return new AfcPullPathOutcome(
            Success: true,
            DeviceUnreachable: false,
            TimedOut: false,
            Channel: string.IsNullOrWhiteSpace(parsed.Channel) ? fallbackChannel : parsed.Channel,
            Files: parsed.Files ?? 0,
            Bytes: parsed.Bytes ?? 0,
            SkippedLinks: parsed.SkippedLinks ?? 0,
            LocalOutPath: string.IsNullOrWhiteSpace(parsed.OutPath) ? fallbackOutPath : parsed.OutPath,
            Error: "");
    }

    private static void AddOptionalArg(List<string> args, string flag, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            args.Add(flag);
            args.Add(value);
        }
    }

    private static AfcCleanOutcome MissingHelperCleanOutcome() =>
        new(0, DeviceUnreachable: false, TimedOut: false, Warning: "未能找到 AfcHelper.exe，已跳过清理");

    /// <summary>启动 helper 并等它结束。超时/取消都会杀进程树；超时以结果标志返回，取消以异常返回。</summary>
    private async Task<HelperRun> RunAsync(
        IReadOnlyList<string> arguments,
        IProgress<string>? log,
        IProgress<AfcProgressSnapshot>? onProgress,
        TimeSpan noOutputTimeout,
        TimeSpan totalTimeout,
        CancellationToken ct)
    {
        var throttler = onProgress is null ? null : new ProgressThrottler(onProgress, ProgressThrottleInterval);
        var result = await ProcessRunner.RunAsync(new ProcessRunOptions
        {
            FileName = _helperPath,
            Arguments = arguments,
            WorkingDirectory = Path.GetDirectoryName(_helperPath) ?? AppContext.BaseDirectory,
            IdleTimeout = noOutputTimeout,
            TotalTimeout = totalTimeout,
            HardTimeout = totalTimeout + HardTimeoutMargin,
            OnStdOutLine = line =>
            {
                if (throttler is not null &&
                    AfcProtocolParser.TryParseKeyValueLine(line, out var key, out _) &&
                    key.Equals(AfcBackupContracts.KeyProgress, StringComparison.OrdinalIgnoreCase))
                {
                    var snap = AfcProtocolParser.ParseLines([line]);
                    if (snap.LastProgressFiles is { } pf)
                        throttler.Report(new AfcProgressSnapshot(pf, snap.LastProgressBytes ?? 0));
                    return;
                }

                log?.Report(line);
            },
            OnStdErrLine = line => log?.Report(line),
            OutputEncoding = Utf8NoBom,
        }, ct).ConfigureAwait(false);

        throttler?.Flush();

        if (result.Canceled) throw new OperationCanceledException(ct);

        if (!result.Started)
        {
            var reason = result.StartError is null ? "" : "：" + result.StartError;
            return new HelperRun(TimedOut: false, ExitCode: -1, Stdout: Array.Empty<string>(), Stderr: "未能启动 AfcHelper 进程" + reason);
        }

        return new HelperRun(
            TimedOut: result.TimedOut,
            ExitCode: result.ExitCode,
            Stdout: result.StdOutLines,
            Stderr: string.Join(Environment.NewLine, result.StdErrLines).Trim());
    }

    /// <summary>只解析 stdout 的固定 key=value 行，直接委托共享层 <see cref="AfcProtocolParser.ParseLines"/>。</summary>
    internal static AfcProtocolOutput ParseStdout(IReadOnlyList<string> lines)
        => AfcProtocolParser.ParseLines(lines);

    private static string? FirstLine(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        using var reader = new StringReader(text);
        return reader.ReadLine()?.Trim();
    }

    internal readonly record struct HelperRun(bool TimedOut, int ExitCode, IReadOnlyList<string> Stdout, string Stderr);

    /// <summary>按固定间隔节流 <see cref="AfcProgressSnapshot"/>，并在结束时强制冲刷最后一帧。</summary>
    internal sealed class ProgressThrottler
    {
        private readonly IProgress<AfcProgressSnapshot> _target;
        private readonly long _intervalMs;
        private readonly object _gate = new();
        private long _lastReportMs;
        private bool _hasReported;
        private bool _hasPending;
        private AfcProgressSnapshot _pending;

        public ProgressThrottler(IProgress<AfcProgressSnapshot> target, TimeSpan interval)
        {
            _target = target;
            _intervalMs = Math.Max(0, (long)interval.TotalMilliseconds);
        }

        public void Report(AfcProgressSnapshot snapshot)
        {
            bool emit;
            lock (_gate)
            {
                var now = Environment.TickCount64;
                if (!_hasReported || now - _lastReportMs >= _intervalMs)
                {
                    _hasReported = true;
                    _lastReportMs = now;
                    _hasPending = false;
                    emit = true;
                }
                else
                {
                    _pending = snapshot;
                    _hasPending = true;
                    emit = false;
                }
            }

            if (emit)
                _target.Report(snapshot);
        }

        public void Flush()
        {
            AfcProgressSnapshot snapshot;
            bool emit;
            lock (_gate)
            {
                if (!_hasPending) return;
                snapshot = _pending;
                _hasPending = false;
                _lastReportMs = Environment.TickCount64;
                emit = true;
            }

            if (emit)
                _target.Report(snapshot);
        }
    }
}

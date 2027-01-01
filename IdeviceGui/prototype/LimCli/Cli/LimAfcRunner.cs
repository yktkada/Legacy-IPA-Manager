using System.Globalization;
using System.IO;
using IdeviceGui.Services;
using IdeviceShared;
using LimCli.Resources;

namespace LimCli.Cli;

/// <summary>
/// AFC / AFC2 / house_arrest 文件浏览与只读拉取命令执行器（`lim afc ls`、`lim afc pull`）。
/// 复用 <see cref="IAfcHelper"/> 与 <see cref="AfcBackupContracts"/> 路径/渠道校验契约。
/// </summary>
internal sealed class LimAfcRunner(ILimContext ctx)
{
    private readonly ILimContext _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));

    public async Task<LimResult> ListAsync(
        string? remotePath,
        string? modeRaw,
        string? bundleId,
        string? udidArg,
        string? compatArg,
        CancellationToken ct)
    {
        const string cmd = "afc ls";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);

        var (mode, channel, effectiveBundleId) = ResolveMode(modeRaw, bundleId);
        var rawPath = string.IsNullOrWhiteSpace(remotePath) ? "/" : remotePath;
        if (!AfcBackupContracts.TryNormalizeRemoteBrowsePath(rawPath, out var normalizedRemote))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidRemotePath",
                Strings.Format(nameof(Strings.Err_InvalidArguments), $"path '{rawPath}'"));
        }

        var runner = new LimCommandRunner(_ctx);
        var target = await runner.ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false)
            .ConfigureAwait(false);
        var udid = await runner.ResolveSingleDeviceAsync(target, ct, allowCompatHint: false)
            .ConfigureAwait(false);
        await runner.VerifyDeviceIdentityAsync(udid, ct, checkBaseline: false)
            .ConfigureAwait(false);

        var outcome = await _ctx.Afc.ListDirectoryAsync(
            new AfcListDirRequest(udid, normalizedRemote, channel, effectiveBundleId),
            log: null,
            ct).ConfigureAwait(false);

        if (!outcome.Success)
            ThrowAfcFailure(outcome.DeviceUnreachable, outcome.TimedOut, outcome.Error);

        var entries = outcome.Entries
            .Select(e => new AfcListEntryData(
                Name: e.Name,
                RemotePath: e.RemotePath,
                IsDirectory: e.IsDirectory,
                IsSymlink: e.IsSymbolicLink,
                Size: e.Size,
                ModifiedUtc: e.ModifiedEpochSeconds > 0
                    ? DateTimeOffset.FromUnixTimeSeconds(e.ModifiedEpochSeconds).ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                    : null))
            .ToList();

        var data = new AfcListData(
            Udid: udid,
            RemotePath: normalizedRemote,
            Mode: mode,
            Channel: outcome.Channel,
            BundleId: effectiveBundleId,
            Count: entries.Count,
            Entries: entries);

        if (!_ctx.Json)
        {
            if (entries.Count == 0)
            {
                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine("(empty)");
            }
            else
            {
                foreach (var entry in entries)
                {
                    var kind = entry.IsSymlink ? "LNK" : (entry.IsDirectory ? "DIR" : "FILE");
                    var sizeText = entry.IsDirectory ? "-" : QueueService.FormatBytes(entry.Size);
                    _ctx.Out.WriteLine($"[{kind}]  {sizeText,10}  {entry.Name}");
                }

                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine($"{entries.Count} item(s) ({outcome.Channel}: {normalizedRemote})");
            }
        }

        return LimResult.Ok(cmd, data);
    }

    public async Task<LimResult> PullAsync(
        string remotePath,
        string outDir,
        string? modeRaw,
        string? bundleId,
        string? udidArg,
        string? compatArg,
        CancellationToken ct)
    {
        const string cmd = "afc pull";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);

        var (mode, channel, effectiveBundleId) = ResolveMode(modeRaw, bundleId);
        if (!AfcBackupContracts.TryNormalizeRemoteBrowsePath(remotePath, out var normalizedRemote))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidRemotePath",
                Strings.Format(nameof(Strings.Err_InvalidArguments), $"path '{remotePath}'"));
        }

        var validatedOut = ValidateOutputPath(outDir);

        var runner = new LimCommandRunner(_ctx);
        var target = await runner.ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false)
            .ConfigureAwait(false);
        var udid = await runner.ResolveSingleDeviceAsync(target, ct, allowCompatHint: false)
            .ConfigureAwait(false);
        await runner.VerifyDeviceIdentityAsync(udid, ct, checkBaseline: false)
            .ConfigureAwait(false);

        if (_ctx.DryRun)
        {
            var plan = new DryRunPlanData(
                DryRun: true,
                Command: cmd,
                Udid: udid,
                Actions:
                [
                    $"Verify device identity for {udid}",
                    $"Pull '{normalizedRemote}' via {channel} to '{validatedOut}'",
                ],
                Details: new Dictionary<string, object?>
                {
                    ["remotePath"] = normalizedRemote,
                    ["outputDirectory"] = validatedOut,
                    ["mode"] = mode,
                    ["channel"] = channel,
                    ["bundleId"] = effectiveBundleId,
                });

            if (!_ctx.Json && !_ctx.Quiet)
            {
                _ctx.Out.WriteLine($"[dry-run] {cmd} ({udid})");
                foreach (var action in plan.Actions)
                    _ctx.Out.WriteLine($"  - {action}");
            }

            return LimResult.Ok(cmd, plan);
        }

        var outcome = await _ctx.Afc.PullPathAsync(
            new AfcPullPathRequest(udid, normalizedRemote, validatedOut, channel, effectiveBundleId),
            log: null,
            progress: null,
            ct).ConfigureAwait(false);

        if (!outcome.Success)
            ThrowAfcFailure(outcome.DeviceUnreachable, outcome.TimedOut, outcome.Error);

        var data = new AfcPullData(
            Udid: udid,
            RemotePath: normalizedRemote,
            OutputDirectory: string.IsNullOrWhiteSpace(outcome.LocalOutPath) ? validatedOut : outcome.LocalOutPath,
            Mode: mode,
            Channel: outcome.Channel,
            BundleId: effectiveBundleId,
            Files: outcome.Files,
            Bytes: outcome.Bytes,
            SkippedLinks: outcome.SkippedLinks);

        if (!_ctx.Json && !_ctx.Quiet)
        {
            _ctx.Out.WriteLine(
                $"Pulled {data.Files} file(s) ({QueueService.FormatBytes(data.Bytes)}, skipped links {data.SkippedLinks}) -> {data.OutputDirectory}");
        }

        return LimResult.Ok(cmd, data);
    }

    private static (string Mode, string Channel, string? BundleId) ResolveMode(string? modeRaw, string? bundleId)
    {
        var mode = string.IsNullOrWhiteSpace(modeRaw) ? "auto" : modeRaw.Trim().ToLowerInvariant();
        var channel = mode switch
        {
            "auto" => AfcBackupContracts.ChannelAuto,
            "afc" => AfcBackupContracts.ChannelAfc,
            "afc2" => AfcBackupContracts.ChannelAfc2,
            "app" => AfcBackupContracts.ChannelHouseArrest,
            _ => throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidOptionValue",
                Strings.Format(nameof(Strings.Err_InvalidArguments), $"--mode '{modeRaw}'")),
        };

        if (mode == "app")
        {
            if (string.IsNullOrWhiteSpace(bundleId))
            {
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "InvalidArguments",
                    Strings.Format(nameof(Strings.Err_InvalidArguments), "--bundle"));
            }

            return (mode, channel, bundleId.Trim());
        }

        return (mode, channel, null);
    }

    private static string ValidateOutputPath(string? outDir)
    {
        if (string.IsNullOrWhiteSpace(outDir))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Format(nameof(Strings.Err_InvalidArguments), "outDir"));
        }

        var trimmed = outDir.Trim().Trim('"');
        string full;
        try
        {
            full = Path.GetFullPath(trimmed);
        }
        catch (Exception ex)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidOutPath",
                Strings.Format(nameof(Strings.Err_BackupInvalidPath), outDir),
                ex);
        }

        // 红线优先：拒绝只读素材根 E:\iOS游戏与程序、设备命名空间/管理共享及重解析点。
        LimStartup.EnsureSafeWritePath(full, trimmed);

        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(full, out var validated, out var error))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidOutPath",
                error);
        }

        return validated;
    }

    private static void ThrowAfcFailure(bool deviceUnreachable, bool timedOut, string? error)
    {
        if (deviceUnreachable)
        {
            throw new LimCliException(
                ExitCodes.DeviceError,
                "DeviceUnreachable",
                string.IsNullOrWhiteSpace(error) ? Strings.ErrDetail_DeviceUnreachable : error);
        }

        if (timedOut)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "Timeout",
                string.IsNullOrWhiteSpace(error) ? Strings.ErrDetail_Timeout : error);
        }

        throw new LimCliException(
            ExitCodes.ExternalFailure,
            "AfcFailed",
            string.IsNullOrWhiteSpace(error) ? "AFC operation failed." : error);
    }
}

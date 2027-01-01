using System.Globalization;
using CyDownloadRefresh.Core.Ssh;
using IdeviceGui.Services;
using IdeviceShared;
using LimCli.Resources;
using Renci.SshNet.Common;

namespace LimCli.Cli;

/// <summary>
/// 扩展设备命令执行器：`lim device env`、`lim device reboot/shutdown/sleep`、
/// `lim device rename` 与 `lim device ssh`。
/// 只依赖 <see cref="ILimContext"/> 与共享 Core 服务（业务规则零复制）。
/// </summary>
internal sealed class LimDeviceExtraRunner(ILimContext ctx)
{
    private const int MaxDeviceNameLength = 128;

    private static readonly char[] ForbiddenHostChars =
        ['/', '\\', '@', ':', '?', '#', '&', '|', '<', '>', '^', '%', '"', '\'', '!', '(', ')', ';'];

    private static readonly char[] ForbiddenShellMetaChars =
        ['&', '|', '<', '>', '^', '%', '"', '\'', '!', '(', ')', ';'];

    private readonly ILimContext _ctx = ctx ?? throw new ArgumentNullException(nameof(ctx));

    // ── device env ──────────────────────────────────────────────────────────

    public async Task<LimResult> EnvAsync(
        string? udidArg,
        string? compatArg,
        string? host,
        string? portRaw,
        string? user,
        string? password,
        CancellationToken ct)
    {
        const string cmd = "device env";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);

        var port = ParsePort(portRaw);
        var effectiveUser = string.IsNullOrWhiteSpace(user)
            ? DeviceEnvironmentProbe.DefaultSshUsername
            : user.Trim();
        var effectivePassword = string.IsNullOrEmpty(password)
            ? DeviceEnvironmentProbe.DefaultSshPassword
            : password;

        var manualHost = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
        if (manualHost is not null)
        {
            ValidateHost(manualHost);
            var directUdid = string.IsNullOrWhiteSpace(udidArg) ? "" : udidArg.Trim();
            var dpkg = await ProbeDpkgViaSshAsync(
                directUdid,
                manualHost,
                port,
                effectiveUser,
                effectivePassword,
                ct).ConfigureAwait(false);

            var directSshState = dpkg.Source == DeviceEnvSources.SshAuthFailed
                || dpkg.State is DeviceEnvState.Installed or DeviceEnvState.NotInstalled
                ? DeviceEnvState.Installed
                : DeviceEnvState.Unknown;

            var directData = new DeviceEnvData(
                Udid: directUdid,
                Afc2: FormatEnvState(DeviceEnvState.Unknown),
                OpenSsh: FormatEnvState(directSshState),
                AppSync: FormatEnvState(dpkg.State),
                AppSyncSource: dpkg.Source,
                SshBanner: null,
                Note: MaskSecretOrNull(dpkg.Note, effectivePassword));

            WriteEnvText(directData, effectivePassword);
            return LimResult.Ok(cmd, directData);
        }

        var runner = new LimCommandRunner(_ctx);
        var target = await runner.ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false)
            .ConfigureAwait(false);
        var udid = await runner.ResolveSingleDeviceAsync(target, ct, allowCompatHint: false)
            .ConfigureAwait(false);
        await runner.VerifyDeviceIdentityAsync(udid, ct, checkBaseline: false)
            .ConfigureAwait(false);

        var result = await DeviceEnvironmentProbe.EvaluateAsync(
            probeAfc2Async: async token =>
            {
                var probe = await _ctx.Afc.ProbeAfc2Async(udid, bundleId: null, log: null, token)
                    .ConfigureAwait(false);
                if (probe.DeviceUnreachable || probe.TimedOut || probe.Error is not null)
                    return DeviceEnvState.Unknown;
                return probe.Afc2 ? DeviceEnvState.Installed : DeviceEnvState.NotInstalled;
            },
            probeOpenSshAsync: token => _ctx.OpenSshProbeRunner is { } customOpenSsh
                ? customOpenSsh(udid, port, token)
                : DeviceEnvironmentProbe.ProbeOpenSshAsync(udid, port, TimeSpan.FromSeconds(4), token),
            listDynamicLibrariesAsync: async token =>
            {
                var listing = await _ctx.Afc.ListDirectoryAsync(
                    new AfcListDirRequest(udid, DeviceEnvironmentProbe.DynamicLibrariesPath, AfcBackupContracts.ChannelAfc2),
                    log: null,
                    token).ConfigureAwait(false);
                if (!listing.Success)
                    return new DynamicLibrariesListing(false, Array.Empty<string>(), listing.Error);
                return new DynamicLibrariesListing(true, listing.Entries.Select(e => e.Name).ToList());
            },
            readDpkgStatusViaSshAsync: token => ProbeDpkgViaSshAsync(
                udid,
                manualHost: null,
                port,
                effectiveUser,
                effectivePassword,
                token),
            ct: ct).ConfigureAwait(false);

        var data = new DeviceEnvData(
            Udid: udid,
            Afc2: FormatEnvState(result.Afc2),
            OpenSsh: FormatEnvState(result.OpenSsh),
            AppSync: FormatEnvState(result.AppSync),
            AppSyncSource: result.AppSyncSource,
            SshBanner: MaskSecretOrNull(result.SshBanner, effectivePassword),
            Note: MaskSecretOrNull(result.Note, effectivePassword));

        WriteEnvText(data, effectivePassword);
        return LimResult.Ok(cmd, data);
    }

    // ── device reboot / shutdown / sleep ────────────────────────────────────

    public async Task<LimResult> PowerAsync(
        string action,
        string? udidArg,
        string? compatArg,
        CancellationToken ct)
    {
        var normalized = (action ?? "").Trim().ToLowerInvariant();
        if (normalized is not ("reboot" or "shutdown" or "sleep"))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Format(nameof(Strings.Err_InvalidArguments), action ?? ""));
        }

        var cmd = $"device {normalized}";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);

        var runner = new LimCommandRunner(_ctx);
        var target = await runner.ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false)
            .ConfigureAwait(false);
        var udid = await runner.ResolveSingleDeviceAsync(target, ct, allowCompatHint: false)
            .ConfigureAwait(false);
        await runner.VerifyDeviceIdentityAsync(udid, ct).ConfigureAwait(false);

        if (_ctx.DryRun)
        {
            var plan = new DryRunPlanData(
                DryRun: true,
                Command: cmd,
                Udid: udid,
                Actions:
                [
                    $"Verify device identity for {udid}",
                    $"Execute power action '{normalized}' on {udid}",
                ],
                Details: new Dictionary<string, object?>
                {
                    ["action"] = normalized,
                    ["udid"] = udid,
                });

            WriteDryRunText(cmd, plan);
            return LimResult.Ok(cmd, plan);
        }

        DevicePowerResult result;
        if (_ctx.DevicePowerRunner is { } customRunner)
        {
            result = await customRunner(normalized, udid, null, ct).ConfigureAwait(false);
        }
        else
        {
            result = normalized switch
            {
                "reboot" => await DevicePowerService.RestartAsync(_ctx.ToolkitDirectory, udid, ct).ConfigureAwait(false),
                "shutdown" => await DevicePowerService.ShutdownAsync(_ctx.ToolkitDirectory, udid, ct).ConfigureAwait(false),
                "sleep" => await DevicePowerService.SleepAsync(_ctx.ToolkitDirectory, udid, ct).ConfigureAwait(false),
                _ => throw new InvalidOperationException($"Unsupported power action: {normalized}"),
            };
        }

        if (!result.Ok)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "DevicePowerFailed",
                string.IsNullOrWhiteSpace(result.Message) ? $"Device {normalized} failed." : result.Message);
        }

        var data = new DevicePowerData(udid, normalized, true, result.Message);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(result.Message);

        return LimResult.Ok(cmd, data);
    }

    // ── device rename ───────────────────────────────────────────────────────

    public async Task<LimResult> RenameAsync(
        string newName,
        string? udidArg,
        string? compatArg,
        CancellationToken ct)
    {
        const string cmd = "device rename";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);

        var trimmedName = ValidateDeviceName(newName);

        var runner = new LimCommandRunner(_ctx);
        var target = await runner.ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false)
            .ConfigureAwait(false);
        var udid = await runner.ResolveSingleDeviceAsync(target, ct, allowCompatHint: false)
            .ConfigureAwait(false);
        await runner.VerifyDeviceIdentityAsync(udid, ct).ConfigureAwait(false);

        if (_ctx.DryRun)
        {
            var plan = new DryRunPlanData(
                DryRun: true,
                Command: cmd,
                Udid: udid,
                Actions:
                [
                    $"Verify device identity for {udid}",
                    $"Rename device {udid} to '{trimmedName}'",
                ],
                Details: new Dictionary<string, object?>
                {
                    ["udid"] = udid,
                    ["newName"] = trimmedName,
                });

            WriteDryRunText(cmd, plan);
            return LimResult.Ok(cmd, plan);
        }

        var result = _ctx.DevicePowerRunner is { } customRunner
            ? await customRunner("rename", udid, trimmedName, ct).ConfigureAwait(false)
            : await DevicePowerService.RenameAsync(_ctx.ToolkitDirectory, udid, trimmedName, ct).ConfigureAwait(false);

        if (!result.Ok)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "DeviceRenameFailed",
                string.IsNullOrWhiteSpace(result.Message) ? "Device rename failed." : result.Message);
        }

        var data = new DeviceRenameData(udid, trimmedName, true, result.Message);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(result.Message);

        return LimResult.Ok(cmd, data);
    }

    // ── device ssh ──────────────────────────────────────────────────────────

    public async Task<LimResult> SshAsync(
        string? udidArg,
        string? compatArg,
        string? host,
        string? portRaw,
        string? user,
        CancellationToken ct)
    {
        const string cmd = "device ssh";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);

        var port = ParsePort(portRaw);
        var effectiveUser = string.IsNullOrWhiteSpace(user)
            ? DeviceEnvironmentProbe.DefaultSshUsername
            : user.Trim();
        ValidateUsername(effectiveUser);

        var manualHost = string.IsNullOrWhiteSpace(host) ? null : host.Trim();
        string? udid;
        if (manualHost is not null)
        {
            ValidateHost(manualHost);
            udid = string.IsNullOrWhiteSpace(udidArg) ? null : udidArg.Trim();
        }
        else
        {
            var runner = new LimCommandRunner(_ctx);
            var target = await runner.ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false)
                .ConfigureAwait(false);
            udid = await runner.ResolveSingleDeviceAsync(target, ct, allowCompatHint: false)
                .ConfigureAwait(false);
            await runner.VerifyDeviceIdentityAsync(udid, ct, checkBaseline: false)
                .ConfigureAwait(false);
            ValidateUdidForShell(udid);
        }

        var windowTitle = manualHost is not null
            ? $"SSH {manualHost}:{port}"
            : $"SSH {AfcBackupNaming.ShortenUdid(udid)}";

        var request = new SshTerminalLaunchRequest(
            Udid: udid,
            ManualHost: manualHost,
            Port: port,
            Username: effectiveUser,
            WindowTitle: windowTitle);

        var displayHost = manualHost ?? "127.0.0.1";
        if (_ctx.DryRun)
        {
            var actions = manualHost is not null
                ? new[] { $"Launch ssh.exe to {effectiveUser}@{manualHost}:{port}" }
                : new[]
                {
                    $"Verify device identity for {udid}",
                    $"Start usbmuxd tunnel to device {udid}:{port}",
                    $"Launch ssh.exe to {effectiveUser}@127.0.0.1:<local-port>",
                };

            var plan = new DryRunPlanData(
                DryRun: true,
                Command: cmd,
                Udid: udid,
                Actions: actions,
                Details: new Dictionary<string, object?>
                {
                    ["host"] = displayHost,
                    ["port"] = port,
                    ["user"] = effectiveUser,
                    ["mode"] = manualHost is not null ? "direct" : "usb",
                });

            WriteDryRunText(cmd, plan);
            return LimResult.Ok(cmd, plan);
        }

        var launch = _ctx.SshTerminalRunner is { } customLauncher
            ? await customLauncher(request, ct).ConfigureAwait(false)
            : await SshTerminalLauncher.LaunchAsync(request, ct).ConfigureAwait(false);

        if (!launch.Success)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "SshLaunchFailed",
                string.IsNullOrWhiteSpace(launch.Error) ? "Failed to launch SSH terminal." : launch.Error);
        }

        var effectivePort = launch.LocalForwardPort ?? port;
        var data = new DeviceSshData(
            Udid: udid,
            Host: displayHost,
            Port: effectivePort,
            User: effectiveUser,
            Launched: true,
            Executable: "ssh.exe");

        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine($"SSH terminal launched: {effectiveUser}@{displayHost}:{effectivePort}");

        return LimResult.Ok(cmd, data);
    }

    // ── 内部辅助 ────────────────────────────────────────────────────────────

    private async Task<SshDpkgProbeResult> ProbeDpkgViaSshAsync(
        string udid,
        string? manualHost,
        int port,
        string user,
        string password,
        CancellationToken ct)
    {
        if (_ctx.SshDpkgProbeRunner is { } customDpkg)
        {
            var customTarget = manualHost ?? udid;
            var customResult = await customDpkg(customTarget, port, user, password, ct).ConfigureAwait(false);
            return customResult with { Note = MaskSecretOrNull(customResult.Note, password) };
        }

        var options = new Afc2BootstrapOptions(
            Udid: udid,
            Username: user,
            Password: password,
            ManualHost: manualHost,
            Port: port);

        try
        {
            await using var session = await _ctx.SshSessions.ConnectAsync(options, ct).ConfigureAwait(false);
            var output = await session.RunCommandAsync($"cat -- {DeviceEnvironmentProbe.DpkgStatusPath}", ct)
                .ConfigureAwait(false);

            if (output.ExitCode != 0)
            {
                var detail = string.IsNullOrWhiteSpace(output.StdErr)
                    ? $"dpkg status exit code {output.ExitCode}"
                    : output.StdErr.Trim();
                return new SshDpkgProbeResult(
                    DeviceEnvState.Unknown,
                    DeviceEnvSources.SshFailed,
                    MaskSecretOrNull(detail, password));
            }

            var installed = DeviceEnvironmentProbe.IsAppSyncInstalledInDpkgStatus(output.StdOut);
            return new SshDpkgProbeResult(
                installed ? DeviceEnvState.Installed : DeviceEnvState.NotInstalled,
                DeviceEnvSources.SshDpkg,
                Note: null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (SshAuthenticationException ex)
        {
            return new SshDpkgProbeResult(
                DeviceEnvState.Unknown,
                DeviceEnvSources.SshAuthFailed,
                MaskSecretOrNull(ex.Message, password));
        }
        catch (Exception ex)
        {
            return new SshDpkgProbeResult(
                DeviceEnvState.Unknown,
                DeviceEnvSources.SshFailed,
                MaskSecretOrNull(ex.Message, password));
        }
    }

    private void WriteEnvText(DeviceEnvData data, string password)
    {
        if (_ctx.Json)
            return;

        if (!string.IsNullOrEmpty(data.Udid))
            _ctx.Out.WriteLine($"{Strings.Lbl_Udid}: {data.Udid}");
        _ctx.Out.WriteLine($"AFC2: {data.Afc2}");
        _ctx.Out.WriteLine($"OpenSSH: {data.OpenSsh}");
        _ctx.Out.WriteLine($"AppSync: {data.AppSync} ({data.AppSyncSource})");
        if (!string.IsNullOrWhiteSpace(data.SshBanner))
            _ctx.Out.WriteLine($"SSH Banner: {LimDebRunner.MaskSecret(data.SshBanner, password)}");
        if (!string.IsNullOrWhiteSpace(data.Note))
            _ctx.Out.WriteLine($"Note: {LimDebRunner.MaskSecret(data.Note, password)}");
    }

    private void WriteDryRunText(string cmd, DryRunPlanData plan)
    {
        if (_ctx.Json || _ctx.Quiet)
            return;

        _ctx.Out.WriteLine($"[dry-run] {cmd}" + (string.IsNullOrEmpty(plan.Udid) ? "" : $" ({plan.Udid})"));
        foreach (var action in plan.Actions)
            _ctx.Out.WriteLine($"  - {action}");
    }

    private static string FormatEnvState(DeviceEnvState state) => state switch
    {
        DeviceEnvState.Installed => "installed",
        DeviceEnvState.NotInstalled => "not-installed",
        _ => "unknown",
    };

    private static string? MaskSecretOrNull(string? text, string password)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        return LimDebRunner.MaskSecret(text, password);
    }

    private static int ParsePort(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return DeviceEnvironmentProbe.DefaultSshPort;
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidOptionValue",
                Strings.Format(nameof(Strings.Err_InvalidPort), raw));
        }

        return port;
    }

    private static string ValidateDeviceName(string? newName)
    {
        if (string.IsNullOrWhiteSpace(newName))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Format(nameof(Strings.Err_InvalidArguments), "name"));
        }

        var trimmed = newName.Trim();
        if (trimmed.Length > MaxDeviceNameLength || trimmed.StartsWith('-') || trimmed.Any(char.IsControl))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Format(nameof(Strings.Err_InvalidArguments), "name"));
        }

        return trimmed;
    }

    private static void ValidateHost(string host)
    {
        if (host.StartsWith('-') || host.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Format(nameof(Strings.Err_InvalidArguments), $"--host '{host}'"));
        }

        if (System.Net.IPAddress.TryParse(host, out _))
            return;

        if (host.IndexOfAny(ForbiddenHostChars) >= 0)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Format(nameof(Strings.Err_InvalidArguments), $"--host '{host}'"));
        }
    }

    private static void ValidateUsername(string username)
    {
        if (username.StartsWith('-')
            || !username.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-'))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Format(nameof(Strings.Err_InvalidArguments), $"--user '{username}'"));
        }
    }

    private static void ValidateUdidForShell(string udid)
    {
        if (udid.StartsWith('-')
            || udid.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch))
            || udid.IndexOfAny(ForbiddenShellMetaChars) >= 0)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidUdid",
                Strings.Format(nameof(Strings.Err_InvalidUdid), udid));
        }
    }
}

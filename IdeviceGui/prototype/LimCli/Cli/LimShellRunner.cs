using System.Globalization;
using System.IO;
using System.Text;
using IdeviceGui.Services;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using LimCli.Resources;

namespace LimCli.Cli;

/// <summary>
/// diskpart 式每进程独立内存会话状态（严禁落盘、写环境变量或入库）。
/// </summary>
internal sealed class LimShellSession
{
    public string? SelectedUdid { get; private set; }

    public string? ExpectedProductType { get; private set; }

    public string? ExpectedProductVersion { get; private set; }

    public string ShortUdid => string.IsNullOrEmpty(SelectedUdid) ? "" : AfcBackupNaming.ShortenUdid(SelectedUdid);

    public IReadOnlyList<DeviceListEntry> LastDeviceListSnapshot { get; private set; } = [];

    public void SetSnapshot(IReadOnlyList<DeviceListEntry> snapshot)
        => LastDeviceListSnapshot = snapshot.ToArray();

    public void Select(string udid, string productType, string productVersion)
    {
        SelectedUdid = udid;
        ExpectedProductType = productType;
        ExpectedProductVersion = productVersion;
    }

    public void ClearSelection()
    {
        SelectedUdid = null;
        ExpectedProductType = null;
        ExpectedProductVersion = null;
    }
}

/// <summary>
/// `lim shell` 交互式会话编排器（docs/21 §5.5）：
/// 每条命令创建并销毁短生命周期 <see cref="LimContext"/>，绝不在提示符空闲期间持有 SQLite 锁。
/// </summary>
internal static class LimShellRunner
{
    public static async Task<int> RunAsync(
        LimHostOptions host,
        LimCallOptions baseCallOptions,
        string lang,
        TextWriter outWriter,
        TextWriter errWriter,
        CancellationToken ct)
    {
        var session = new LimShellSession();
        var inReader = host.In ?? Console.In;
        var isInteractive = host.In is null && !Console.IsInputRedirected;
        var lastExitCode = ExitCodes.Ok;
        var idleCtrlCPending = false;
        CancellationTokenSource? activeCommandCts = null;
        object stateGate = new();
        var exitRequested = false;

        ConsoleCancelEventHandler? cancelHandler = null;
        if (host.In is null)
        {
            cancelHandler = (_, e) =>
            {
                CancellationTokenSource? cmdCts;
                lock (stateGate)
                {
                    cmdCts = activeCommandCts;
                }

                if (cmdCts is not null)
                {
                    e.Cancel = true;
                    try { cmdCts.Cancel(); }
                    catch (ObjectDisposedException) { }
                    return;
                }

                if (idleCtrlCPending)
                {
                    e.Cancel = false;
                    exitRequested = true;
                    return;
                }

                e.Cancel = true;
                idleCtrlCPending = true;
                errWriter.WriteLine();
                errWriter.WriteLine(Strings.Shell_IdleCtrlCHint);
            };
            Console.CancelKeyPress += cancelHandler;
        }

        try
        {
            if (isInteractive && !baseCallOptions.Quiet)
                outWriter.WriteLine(Strings.Shell_Banner);

            while (!ct.IsCancellationRequested && !exitRequested)
            {
                if (isInteractive)
                {
                    var prompt = session.SelectedUdid is null
                        ? "lim> "
                        : $"lim[{session.ShortUdid}]> ";
                    await outWriter.WriteAsync(prompt).ConfigureAwait(false);
                    await outWriter.FlushAsync().ConfigureAwait(false);
                }

                string? line;
                try
                {
                    line = await inReader.ReadLineAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }

                if (line is null)
                    break;

                idleCtrlCPending = false;
                var trimmed = line.Trim();
                if (trimmed.Length == 0)
                    continue;

                var (tokenOk, tokens, tokenError) = Tokenize(trimmed);
                if (!tokenOk)
                {
                    errWriter.WriteLine(Strings.Format(nameof(Strings.Out_ErrorFormat), tokenError ?? Strings.Err_InvalidArguments));
                    lastExitCode = ExitCodes.UsageError;
                    continue;
                }

                if (tokens.Length == 0)
                    continue;

                var head = tokens[0].ToLowerInvariant();
                if (head is "exit" or "quit")
                    return ExitCodes.Ok;

                if (head is "help" or "?")
                {
                    outWriter.WriteLine(Strings.Shell_Help);
                    lastExitCode = ExitCodes.Ok;
                    continue;
                }

                if (head is "show" or "status")
                {
                    PrintStatus(session, outWriter);
                    lastExitCode = ExitCodes.Ok;
                    continue;
                }

                if (head == "deselect"
                    || (head == "clear" && tokens.Length == 2 && string.Equals(tokens[1], "device", StringComparison.OrdinalIgnoreCase)))
                {
                    session.ClearSelection();
                    if (!baseCallOptions.Quiet)
                        outWriter.WriteLine(Strings.Shell_Deselected);
                    lastExitCode = ExitCodes.Ok;
                    continue;
                }

                using var cmdCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                lock (stateGate)
                {
                    activeCommandCts = cmdCts;
                }

                try
                {
                    if (head == "devices"
                        || (head == "list" && tokens.Length == 2 && string.Equals(tokens[1], "devices", StringComparison.OrdinalIgnoreCase)))
                    {
                        lastExitCode = await ListDevicesAsync(host, baseCallOptions, session, outWriter, errWriter, cmdCts.Token).ConfigureAwait(false);
                        continue;
                    }

                    if (head == "select" && tokens.Length >= 2 && string.Equals(tokens[1], "device", StringComparison.OrdinalIgnoreCase))
                    {
                        var targetToken = tokens.Length >= 3 ? tokens[2] : null;
                        if (string.IsNullOrWhiteSpace(targetToken) || tokens.Length > 3)
                        {
                            errWriter.WriteLine(Strings.Format(nameof(Strings.Out_ErrorFormat), Strings.Shell_SelectUsage));
                            lastExitCode = ExitCodes.UsageError;
                            continue;
                        }

                        lastExitCode = await SelectDeviceAsync(host, baseCallOptions, session, targetToken, outWriter, errWriter, cmdCts.Token).ConfigureAwait(false);
                        continue;
                    }

                    lastExitCode = await DispatchPassthroughAsync(host, baseCallOptions, lang, session, tokens, outWriter, errWriter, cmdCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    errWriter.WriteLine(Strings.Format(nameof(Strings.Out_ErrorFormat), Strings.Err_Cancelled));
                    lastExitCode = ExitCodes.Cancelled;
                }
                finally
                {
                    lock (stateGate)
                    {
                        activeCommandCts = null;
                    }
                }
            }

            return ct.IsCancellationRequested ? ExitCodes.Cancelled : lastExitCode;
        }
        finally
        {
            if (cancelHandler is not null)
                Console.CancelKeyPress -= cancelHandler;
        }
    }

    private static void PrintStatus(LimShellSession session, TextWriter outWriter)
    {
        if (session.SelectedUdid is null)
        {
            outWriter.WriteLine(Strings.Shell_NoDeviceSelected);
            return;
        }

        outWriter.WriteLine(Strings.Format(
            nameof(Strings.Shell_SelectedDevice),
            session.ShortUdid,
            session.ExpectedProductType ?? "",
            session.ExpectedProductVersion ?? "",
            session.SelectedUdid));
    }

    private static async Task<int> ListDevicesAsync(
        LimHostOptions host,
        LimCallOptions baseCallOptions,
        LimShellSession session,
        TextWriter outWriter,
        TextWriter errWriter,
        CancellationToken ct)
    {
        try
        {
            if (!host.SkipEnvironmentSetup)
                (host.PrepareEnvironment ?? LimStartup.Prepare)(baseCallOptions.DataDir);

            using var ctx = new LimContext(host, baseCallOptions, outWriter, errWriter);
            var udids = await ctx.Cli.ListUdidsAsync(ct).ConfigureAwait(false);
            var entries = new List<DeviceListEntry>(udids.Count);
            foreach (var udid in udids)
            {
                ct.ThrowIfCancellationRequested();
                var probe = await ctx.Cli.ProbeKnownPresentAsync(udid, ct).ConfigureAwait(false);
                var usage = probe.Present ? await ctx.Cli.QueryDiskUsageAsync(udid, ct).ConfigureAwait(false) : DiskUsage.Unknown;
                var model = DeviceScreen.ModelLabel(probe.HardwareModel, probe.ProductType, probe.Name);
                entries.Add(new DeviceListEntry(
                    udid,
                    probe.Present,
                    probe.Name,
                    model,
                    probe.ProductType,
                    probe.Version,
                    probe.Build,
                    probe.CpuArch,
                    probe.Color,
                    probe.Ecid,
                    "",
                    probe.Serial,
                    probe.ModelNumber,
                    probe.HardwareModel,
                    usage.Ok ? usage.FreeBytes : null,
                    usage.Ok ? usage.TotalBytes : null,
                    probe.IsUnsupportedLegacyProtocol));
            }

            session.SetSnapshot(entries);
            if (entries.Count == 0)
            {
                outWriter.WriteLine(Strings.Out_NoDevices);
                return ExitCodes.Ok;
            }

            for (var i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                var suffix = e.UnsupportedLegacyProtocol ? $"  [{Strings.Lbl_UnsupportedLegacy}]" : "";
                var versionPart = LimCommandRunner.FormatDeviceVersionSummary(e.ProductVersion, build: null);
                outWriter.WriteLine(Strings.Format(
                    nameof(Strings.Shell_DeviceRow),
                    i + 1,
                    e.ShortUdid,
                    e.Name,
                    e.Model,
                    versionPart,
                    suffix));
            }

            return ExitCodes.Ok;
        }
        catch (LimCliException ex)
        {
            errWriter.WriteLine(Strings.Format(nameof(Strings.Out_ErrorFormat), ex.Message));
            return ex.Code;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errWriter.WriteLine(Strings.Format(nameof(Strings.Out_ErrorFormat), ex.Message));
            return ExitCodes.GeneralError;
        }
    }

    private static async Task<int> SelectDeviceAsync(
        LimHostOptions host,
        LimCallOptions baseCallOptions,
        LimShellSession session,
        string targetToken,
        TextWriter outWriter,
        TextWriter errWriter,
        CancellationToken ct)
    {
        string targetUdid;
        if (int.TryParse(targetToken, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
        {
            var snap = session.LastDeviceListSnapshot;
            if (snap.Count == 0)
            {
                errWriter.WriteLine(Strings.Format(nameof(Strings.Out_ErrorFormat), Strings.Shell_SelectSnapshotEmpty));
                return ExitCodes.UsageError;
            }

            if (index < 1 || index > snap.Count)
            {
                errWriter.WriteLine(Strings.Format(
                    nameof(Strings.Out_ErrorFormat),
                    Strings.Format(nameof(Strings.Shell_SelectIndexOutOfRange), index, snap.Count)));
                return ExitCodes.UsageError;
            }

            var chosen = snap[index - 1];
            if (chosen.UnsupportedLegacyProtocol)
            {
                errWriter.WriteLine(Strings.Format(
                    nameof(Strings.Out_ErrorFormat),
                    Strings.Format(nameof(Strings.Shell_SelectUnsupportedLegacy), chosen.Udid)));
                return ExitCodes.DeviceError;
            }

            targetUdid = chosen.Udid;
        }
        else
        {
            targetUdid = targetToken.Trim();
        }

        try
        {
            if (!host.SkipEnvironmentSetup)
                (host.PrepareEnvironment ?? LimStartup.Prepare)(baseCallOptions.DataDir);

            using var ctx = new LimContext(host, baseCallOptions, outWriter, errWriter);
            var online = await ctx.Cli.ListUdidsAsync(ct).ConfigureAwait(false);
            var matched = online.FirstOrDefault(u => string.Equals(u, targetUdid, StringComparison.OrdinalIgnoreCase));
            if (matched is null)
            {
                errWriter.WriteLine(Strings.Format(
                    nameof(Strings.Out_ErrorFormat),
                    Strings.Format(nameof(Strings.Err_DeviceNotFound), targetUdid)));
                return ExitCodes.DeviceError;
            }

            var probe = await ctx.Cli.ProbeKnownPresentAsync(matched, ct).ConfigureAwait(false);
            if (probe.IsUnsupportedLegacyProtocol)
            {
                errWriter.WriteLine(Strings.Format(
                    nameof(Strings.Out_ErrorFormat),
                    Strings.Format(nameof(Strings.Shell_SelectUnsupportedLegacy), matched)));
                return ExitCodes.DeviceError;
            }

            if (!probe.Present || string.IsNullOrWhiteSpace(probe.ProductType) || string.IsNullOrWhiteSpace(probe.Version))
            {
                errWriter.WriteLine(Strings.Format(
                    nameof(Strings.Out_ErrorFormat),
                    Strings.Format(nameof(Strings.Err_DeviceIdentityMissing), matched)));
                return ExitCodes.DeviceError;
            }

            session.Select(matched, probe.ProductType, probe.Version);
            if (!baseCallOptions.Quiet)
                PrintStatus(session, outWriter);
            return ExitCodes.Ok;
        }
        catch (LimCliException ex)
        {
            errWriter.WriteLine(Strings.Format(nameof(Strings.Out_ErrorFormat), ex.Message));
            return ex.Code;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errWriter.WriteLine(Strings.Format(nameof(Strings.Out_ErrorFormat), ex.Message));
            return ExitCodes.GeneralError;
        }
    }

    private static async Task<int> DispatchPassthroughAsync(
        LimHostOptions host,
        LimCallOptions baseCallOptions,
        string lang,
        LimShellSession session,
        string[] rawTokens,
        TextWriter outWriter,
        TextWriter errWriter,
        CancellationToken ct)
    {
        if (IsNestedShellInvocation(rawTokens))
        {
            errWriter.WriteLine(Strings.Format(nameof(Strings.Out_ErrorFormat), Strings.Shell_NestedNotAllowed));
            return ExitCodes.UsageError;
        }

        var args = rawTokens.ToList();
        var hasExplicitUdid = HasOptionBeforeDoubleDash(args, "--udid");
        var shouldInjectDevice = !hasExplicitUdid
                                 && session.SelectedUdid is not null
                                 && CommandAcceptsSessionDevice(args);

        if (shouldInjectDevice)
        {
            var verifyCode = await VerifySessionIdentityAsync(host, baseCallOptions, session, outWriter, errWriter, ct).ConfigureAwait(false);
            if (verifyCode != ExitCodes.Ok)
                return verifyCode;

            InsertBeforeDoubleDash(args, "--udid", session.SelectedUdid!);
        }

        if (!HasOptionBeforeDoubleDash(args, "--data-dir") && !string.IsNullOrWhiteSpace(baseCallOptions.DataDir))
            InsertBeforeDoubleDash(args, "--data-dir", baseCallOptions.DataDir);
        if (!HasOptionBeforeDoubleDash(args, "--lang") && lang is "en" or "zh")
            InsertBeforeDoubleDash(args, "--lang", lang);
        if (!HasOptionBeforeDoubleDash(args, "--json") && baseCallOptions.Json)
            InsertBeforeDoubleDash(args, "--json");
        if (!HasOptionBeforeDoubleDash(args, "--quiet") && baseCallOptions.Quiet)
            InsertBeforeDoubleDash(args, "--quiet");
        if (!HasOptionBeforeDoubleDash(args, "--dry-run") && baseCallOptions.DryRun)
            InsertBeforeDoubleDash(args, "--dry-run");

        var perCommandHost = new LimHostOptions
        {
            Out = outWriter,
            Err = errWriter,
            Cli = host.Cli,
            Afc = host.Afc,
            Readback = host.Readback,
            Processes = host.Processes,
            DatabaseFactory = host.DatabaseFactory,
            SkipEnvironmentSetup = host.SkipEnvironmentSetup,
            DataDirectory = host.DataDirectory,
            ToolkitDirectory = host.ToolkitDirectory,
            ToolkitDirectoryResolver = host.ToolkitDirectoryResolver,
            UtcNow = host.UtcNow,
            DelayAsync = host.DelayAsync,
            PrepareEnvironment = host.PrepareEnvironment,
            CyDownloadDirectory = host.CyDownloadDirectory,
            DeviceTools = host.DeviceTools,
            SshSessions = host.SshSessions,
            HttpMessageHandler = host.HttpMessageHandler,
            Afc2BootstrapServiceFactory = host.Afc2BootstrapServiceFactory,
            IndexDownloadRunner = host.IndexDownloadRunner,
            DevicePowerRunner = host.DevicePowerRunner,
            OpenSshProbeRunner = host.OpenSshProbeRunner,
            SshDpkgProbeRunner = host.SshDpkgProbeRunner,
            SshTerminalRunner = host.SshTerminalRunner,
        };

        var exitCode = await LimCliApp.RunAsync(args.ToArray(), perCommandHost, ct).ConfigureAwait(false);
        if (exitCode == ExitCodes.UsageError && !HasOptionBeforeDoubleDash(rawTokens, "--help") && !HasOptionBeforeDoubleDash(rawTokens, "-h"))
            errWriter.WriteLine(Strings.Shell_UnknownCommandHint);
        return exitCode;
    }

    private static async Task<int> VerifySessionIdentityAsync(
        LimHostOptions host,
        LimCallOptions baseCallOptions,
        LimShellSession session,
        TextWriter outWriter,
        TextWriter errWriter,
        CancellationToken ct)
    {
        var selectedUdid = session.SelectedUdid!;
        try
        {
            if (!host.SkipEnvironmentSetup)
                (host.PrepareEnvironment ?? LimStartup.Prepare)(baseCallOptions.DataDir);

            using var ctx = new LimContext(host, baseCallOptions, outWriter, errWriter);
            var online = await ctx.Cli.ListUdidsAsync(ct).ConfigureAwait(false);
            var matched = online.FirstOrDefault(u => string.Equals(u, selectedUdid, StringComparison.OrdinalIgnoreCase));
            if (matched is null)
            {
                errWriter.WriteLine(Strings.Format(
                    nameof(Strings.Out_ErrorFormat),
                    Strings.Format(nameof(Strings.Shell_IdentityChanged), selectedUdid, session.ExpectedProductType ?? "", session.ExpectedProductVersion ?? "")));
                return ExitCodes.DeviceError;
            }

            var probe = await ctx.Cli.ProbeKnownPresentAsync(matched, ct).ConfigureAwait(false);
            if (!probe.Present
                || probe.IsUnsupportedLegacyProtocol
                || !string.Equals(probe.ProductType, session.ExpectedProductType, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(probe.Version, session.ExpectedProductVersion, StringComparison.OrdinalIgnoreCase))
            {
                errWriter.WriteLine(Strings.Format(
                    nameof(Strings.Out_ErrorFormat),
                    Strings.Format(nameof(Strings.Shell_IdentityChanged), selectedUdid, session.ExpectedProductType ?? "", session.ExpectedProductVersion ?? "")));
                return ExitCodes.DeviceError;
            }

            return ExitCodes.Ok;
        }
        catch (LimCliException ex)
        {
            errWriter.WriteLine(Strings.Format(nameof(Strings.Out_ErrorFormat), ex.Message));
            return ex.Code;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            errWriter.WriteLine(Strings.Format(nameof(Strings.Out_ErrorFormat), ex.Message));
            return ExitCodes.DeviceError;
        }
    }

    internal static bool IsNestedShellInvocation(IReadOnlyList<string> tokens)
    {
        var verbs = ExtractCommandVerbs(tokens);
        return verbs.Count > 0 && string.Equals(verbs[0], "shell", StringComparison.OrdinalIgnoreCase);
    }

    private static bool CommandAcceptsSessionDevice(IReadOnlyList<string> tokens)
    {
        if (HasOptionBeforeDoubleDash(tokens, "--help")
            || HasOptionBeforeDoubleDash(tokens, "-h")
            || HasOptionBeforeDoubleDash(tokens, "--version"))
            return false;

        if (HasOptionBeforeDoubleDash(tokens, "--host")
            || HasOptionBeforeDoubleDash(tokens, "--target")
            || HasOptionBeforeDoubleDash(tokens, "--ios")
            || HasOptionBeforeDoubleDash(tokens, "--ecid"))
            return false;

        var verbs = ExtractCommandVerbs(tokens);
        if (verbs.Count == 0)
            return false;

        var domain = verbs[0].ToLowerInvariant();
        var sub = verbs.Count > 1 ? verbs[1].ToLowerInvariant() : "";
        return domain switch
        {
            "device" => sub is "info" or "wait" or "reboot" or "staging-clean" or "uicache" or "env" or "shutdown" or "sleep" or "rename" or "ssh",
            "afc" => sub is "ls" or "pull",
            "app" => sub is "list" or "info" or "install" or "uninstall",
            "backup" => sub is "export" or "restore" or "extract-ipa",
            "deb" => sub is "resolve" or "download" or "bootstrap-afc2" or "install" or "installed" or "export-autoinstall",
            "group" => sub is "export-from-device" or "install",
            "lib" => sub is "list",
            "index" => sub is "search",
            "shsh" => sub is "check",
            _ => false,
        };
    }

    private static List<string> ExtractCommandVerbs(IReadOnlyList<string> tokens)
    {
        var verbs = new List<string>(2);
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t == "--")
                break;

            if (t.StartsWith("-", StringComparison.Ordinal))
            {
                if (!t.Contains('=', StringComparison.Ordinal)
                    && (t is "--lang" or "--data-dir" || LimCliApp.s_valueOptions.Contains(t)))
                {
                    if (i + 1 < tokens.Count) i++;
                }
                continue;
            }

            verbs.Add(t);
            if (verbs.Count >= 2)
                break;
        }

        return verbs;
    }

    private static bool HasOptionBeforeDoubleDash(IReadOnlyList<string> tokens, string optionName)
    {
        var prefix = optionName + "=";
        foreach (var t in tokens)
        {
            if (t == "--")
                break;
            if (string.Equals(t, optionName, StringComparison.Ordinal)
                || t.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    private static void InsertBeforeDoubleDash(List<string> args, params string[] items)
    {
        var dashIdx = args.IndexOf("--");
        if (dashIdx >= 0)
            args.InsertRange(dashIdx, items);
        else
            args.AddRange(items);
    }

    /// <summary>
    /// 安全分词器：支持单引号/双引号；双引号内允许 \" 与 \\，其余反斜杠按字面保留以便直接输入 Windows 路径。
    /// </summary>
    internal static (bool Ok, string[] Tokens, string? Error) Tokenize(string input)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inToken = false;
        char quote = '\0';

        for (var i = 0; i < input.Length; i++)
        {
            var ch = input[i];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                    continue;
                }

                if (quote == '"' && ch == '\\' && i + 1 < input.Length && (input[i + 1] == '"' || input[i + 1] == '\\'))
                {
                    current.Append(input[++i]);
                    continue;
                }

                current.Append(ch);
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (inToken)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    inToken = false;
                }
                continue;
            }

            if (ch is '\'' or '"')
            {
                quote = ch;
                inToken = true;
                continue;
            }

            current.Append(ch);
            inToken = true;
        }

        if (quote != '\0')
            return (false, [], Strings.Format(nameof(Strings.Err_InvalidArguments), "unclosed quote"));

        if (inToken)
            tokens.Add(current.ToString());

        return (true, tokens.ToArray(), null);
    }
}

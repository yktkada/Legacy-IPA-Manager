using System.CommandLine;
using System.CommandLine.Invocation;
using System.CommandLine.Parsing;
using System.Globalization;
using System.IO;
using IdeviceGui.Core;
using IdeviceShared;
using LimCli.Resources;

namespace LimCli.Cli;

internal sealed class LimPreParse
{
    public string Lang { get; set; } = "system";

    public bool Json { get; set; }

    public bool Quiet { get; set; }

    public bool DryRun { get; set; }

    public string? DataDir { get; set; }

    public string? Compat { get; set; }
}

internal sealed class LimOptionSet
{
    public Option<bool> Json { get; init; } = null!;

    public Option<string> Lang { get; init; } = null!;

    public Option<string?> Udid { get; init; } = null!;

    public Option<string?> Compat { get; init; } = null!;

    public Option<string?> DataDir { get; init; } = null!;

    public Option<bool> Quiet { get; init; } = null!;

    public Option<bool> DryRun { get; init; } = null!;
}

/// <summary>
/// lim.exe 入口编排（System.CommandLine 2.0 GA）：
/// 预解析 --lang → 文化建设（--help 与错误消息也按 --lang）→ 建命令树 → 解析 → 调用动作。
/// </summary>
internal static class LimCliApp
{
    public static async Task<int> RunAsync(string[] args, LimHostOptions? hostOptions = null, CancellationToken ct = default)
    {
        var host = hostOptions ?? new LimHostOptions();
        var outWriter = host.Out ?? Console.Out;
        var errWriter = host.Err ?? Console.Error;

        // ① 预解析 --lang / --json / --quiet / --data-dir：必须在建命令树之前生效，--help 描述与解析错误才随 --lang。
        if (!TryPreParse(args, out var pre, out var preError))
        {
            WriteFailure(outWriter, errWriter, pre.Json, "", ExitCodes.UsageError, "InvalidLang", preError);
            return ExitCodes.UsageError;
        }

        ApplyLanguage(pre.Lang);

        // ② 建树（描述文本此刻按已设定的文化取值）。
        var options = new LimOptionSet
        {
            Json = new Option<bool>("--json") { Description = Strings.Cli_Opt_Json, Recursive = true },
            Lang = new Option<string>("--lang") { Description = Strings.Cli_Opt_Lang, Recursive = true },
            Udid = new Option<string?>("--udid") { Description = Strings.Cli_Opt_Udid, Recursive = true },
            Compat = new Option<string?>("--compat") { Description = Strings.Cli_Opt_Compat, Recursive = false },
            DataDir = new Option<string?>("--data-dir") { Description = Strings.Cli_Opt_DataDir, Recursive = true },
            Quiet = new Option<bool>("--quiet") { Description = Strings.Cli_Opt_Quiet, Recursive = true },
            DryRun = new Option<bool>("--dry-run") { Description = Strings.Cli_Opt_DryRun, Recursive = true },
        };

        var root = BuildCommandTree(host, outWriter, errWriter, pre, options);

        // ③ 解析
        ParseResult parseResult;
        try
        {
            parseResult = root.Parse(args);
        }
        catch (Exception ex)
        {
            WriteFailure(outWriter, errWriter, pre.Json, "", ExitCodes.GeneralError, "Unexpected",
                Strings.Format(nameof(Strings.Err_Unexpected), ex.Message));
            return ExitCodes.GeneralError;
        }

        var commandPath = ComputeCommandPath(parseResult, root);
        if (!string.IsNullOrWhiteSpace(pre.Compat)
            && commandPath.Length > 0
            && !CompatSupportedCommands.Contains(commandPath))
        {
            WriteFailure(outWriter, errWriter, pre.Json, commandPath, ExitCodes.UsageError, "CompatNotSupported",
                Strings.Format(nameof(Strings.Err_CompatNotSupported), commandPath));
            return ExitCodes.UsageError;
        }

        if (parseResult.Errors.Count > 0)
        {
            var first = FormatParseError(parseResult.Errors[0].Message, commandPath);
            WriteFailure(outWriter, errWriter, pre.Json, commandPath, ExitCodes.UsageError, "InvalidArguments", first);
            return ExitCodes.UsageError;
        }

        // ④ 调用（help/version 由 System.CommandLine 的默认动作处理，输出重定向到出参流）
        var config = new InvocationConfiguration
        {
            Output = outWriter,
            Error = errWriter,
            EnableDefaultExceptionHandler = false,
        };

        try
        {
            return await parseResult.InvokeAsync(config, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            WriteFailure(outWriter, errWriter, pre.Json, commandPath, ExitCodes.Cancelled, "Cancelled", Strings.Err_Cancelled);
            return ExitCodes.Cancelled;
        }
        catch (Exception ex)
        {
            WriteFailure(outWriter, errWriter, pre.Json, commandPath, ExitCodes.GeneralError, "Unexpected",
                Strings.Format(nameof(Strings.Err_Unexpected), ex.Message));
            return ExitCodes.GeneralError;
        }
    }

    /// <summary>按 --lang 设定线程 UI 文化与 LimCli 资源文化，并把 CoreText 接到 LimCli 的双语资源上。</summary>
    internal static void ApplyLanguage(string lang)
    {
        var cliLang = lang is "en" or "zh" ? lang : null;
        var resolved = UiLanguageCore.Resolve(cliLang, setting: null, systemCultureName: CultureInfo.CurrentUICulture.Name);
        var culture = CultureInfo.GetCultureInfo(resolved);
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        Thread.CurrentThread.CurrentUICulture = culture;
        Strings.Culture = culture;
        CoreTextRegistration.Register();
    }

    /// <summary>支持显式 --compat 参数的命令白名单（docs/21 §4.1）。</summary>
    internal static readonly HashSet<string> CompatSupportedCommands = new(StringComparer.Ordinal)
    {
        "app install",
        "lib list",
        "index search",
    };

    /// <summary>
    /// 预解析原始参数（只看 "--" 之前）：--lang（--lang x / --lang=x）、--json、--quiet、--data-dir。
    /// 遇到已知带值选项时跳过其紧跟的值 token，避免 --query --json 等误触发全局开关。
    /// 返回 false 表示 --lang 非法（错误消息仍在当前文化下格式化）。
    /// </summary>
    internal static readonly HashSet<string> s_valueOptions = new(StringComparer.Ordinal)
    {
        "--udid",
        "--compat",
        "--timeout",
        "--root",
        "--query",
        "--limit",
        "--lib-id",
        "--repo",
        "--target",
        "--ios",
        "--arch",
        "--out",
        "--ecid",
        "--model",
        "--source",
        "--host",
        "--port",
        "--user",
        "--password",
        "--mode",
        "--db",
        "--bundle",
        "--os",
        "--device",
        "--origin",
        "--offset",
        "--concurrency",
        "--from-file",
        "--state-file",
        "--suite",
        "--component",
        "--priority",
        "--command",
        "--note",
        "--crypt",
        "--min-os",
        "--sort",
        "--by",
    };

    internal static bool TryPreParse(string[] args, out LimPreParse pre, out string error)
    {
        pre = new LimPreParse();
        error = "";
        string? rawLang = null;

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (arg == "--") break;
            if (arg == "--json")
            {
                pre.Json = true;
            }
            else if (arg == "--quiet")
            {
                pre.Quiet = true;
            }
            else if (arg == "--dry-run")
            {
                pre.DryRun = true;
            }
            else if (arg == "--lang")
            {
                if (i + 1 < args.Length) rawLang = args[++i];
                else rawLang = "";
            }
            else if (arg.StartsWith("--lang=", StringComparison.Ordinal))
            {
                rawLang = arg["--lang=".Length..];
            }
            else if (arg == "--data-dir")
            {
                if (i + 1 < args.Length) pre.DataDir = args[++i];
            }
            else if (arg.StartsWith("--data-dir=", StringComparison.Ordinal))
            {
                pre.DataDir = arg["--data-dir=".Length..];
            }
            else if (arg == "--compat")
            {
                if (i + 1 < args.Length) pre.Compat = args[++i];
            }
            else if (arg.StartsWith("--compat=", StringComparison.Ordinal))
            {
                pre.Compat = arg["--compat=".Length..];
            }
            else if (s_valueOptions.Contains(arg))
            {
                // 跳过非预解析的带值选项的值 token（如 --query --json）
                if (i + 1 < args.Length) i++;
            }
        }

        if (rawLang is null) return true;

        var normalized = rawLang.Trim().ToLowerInvariant();
        if (normalized is not ("en" or "zh" or "system"))
        {
            pre.Lang = normalized;
            error = Strings.Format(nameof(Strings.Err_InvalidLang), rawLang);
            return false;
        }

        pre.Lang = normalized;
        return true;
    }

    internal static RootCommand BuildCommandTree(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var root = new RootCommand(Strings.Cli_Description);
        root.Add(opts.Json);
        root.Add(opts.Lang);
        root.Add(opts.Udid);
        root.Add(opts.DataDir);
        root.Add(opts.Quiet);
        root.Add(opts.DryRun);

        // 无子命令（裸 lim 或只带全局选项）：用法错误 → 退出码 2
        root.SetAction((_, _) =>
        {
            if (pre.Json)
                outWriter.WriteLine(LimJson.Failure("", ExitCodes.UsageError, "NoCommand", Strings.Err_NoCommand));
            else
                errWriter.WriteLine(Strings.Err_NoCommand);
            return Task.FromResult(ExitCodes.UsageError);
        });

        // ── device ──────────────────────────────────────────────────────────
        var device = new Command("device", Strings.Cli_Cmd_Device);

        var deviceList = new Command("list", Strings.Cli_Cmd_Device_List);
        deviceList.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "device list",
            (ctx, _, token) => new LimCommandRunner(ctx).DeviceListAsync(token), ct));

        var deviceInfo = new Command("info", Strings.Cli_Cmd_Device_Info);
        deviceInfo.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "device info",
            (ctx, o, token) => new LimCommandRunner(ctx).DeviceInfoAsync(o.Udid, o.Compat, token), ct));

        var waitTimeoutOpt = new Option<string?>("--timeout") { Description = Strings.Cli_Opt_Timeout };
        var deviceWait = new Command("wait", Strings.Cli_Cmd_Device_Wait);
        deviceWait.Add(waitTimeoutOpt);
        deviceWait.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "device wait",
            (ctx, o, token) => new LimCommandRunner(ctx).DeviceWaitAsync(o.Udid, pr.GetValue(waitTimeoutOpt), token), ct));

        var deviceReboot = new Command("reboot", Strings.Cli_Cmd_Device_Reboot);
        deviceReboot.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "device reboot",
            (ctx, o, token) => new LimCommandRunner(ctx).DeviceRebootAsync(o.Udid, o.Compat, token), ct));

        var deviceStagingClean = new Command("staging-clean", Strings.Cli_Cmd_Device_StagingClean);
        deviceStagingClean.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "device staging-clean",
            (ctx, o, token) => new LimCommandRunner(ctx).DeviceStagingCleanAsync(o.Udid, o.Compat, token), ct));

        var uiCacheHostOpt = new Option<string?>("--host") { Description = Strings.Cli_Opt_Host };
        var uiCachePortOpt = new Option<string?>("--port") { Description = Strings.Cli_Opt_Port };
        var uiCacheUserOpt = new Option<string?>("--user") { Description = Strings.Cli_Opt_User };
        var uiCachePassOpt = new Option<string?>("--password") { Description = Strings.Cli_Opt_Password };
        var deviceUiCache = new Command("uicache", Strings.Cli_Cmd_Device_Uicache);
        deviceUiCache.Add(uiCacheHostOpt);
        deviceUiCache.Add(uiCachePortOpt);
        deviceUiCache.Add(uiCacheUserOpt);
        deviceUiCache.Add(uiCachePassOpt);
        deviceUiCache.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "device uicache",
            (ctx, o, token) => new LimDebRunner(ctx).UicacheAsync(
                o.Udid,
                pr.GetValue(uiCacheHostOpt),
                pr.GetValue(uiCachePortOpt),
                pr.GetValue(uiCacheUserOpt),
                pr.GetValue(uiCachePassOpt),
                token,
                o.Compat), ct));

        device.Add(deviceList);
        device.Add(deviceInfo);
        device.Add(deviceWait);
        device.Add(deviceReboot);
        device.Add(deviceStagingClean);
        device.Add(deviceUiCache);

        var envHostOpt = new Option<string?>("--host") { Description = Strings.Cli_Opt_Host };
        var envPortOpt = new Option<string?>("--port") { Description = Strings.Cli_Opt_Port };
        var envUserOpt = new Option<string?>("--user") { Description = Strings.Cli_Opt_User };
        var envPassOpt = new Option<string?>("--password") { Description = Strings.Cli_Opt_Password };
        var deviceEnv = new Command("env", Strings.Cli_Cmd_Device_Env);
        deviceEnv.Add(envHostOpt);
        deviceEnv.Add(envPortOpt);
        deviceEnv.Add(envUserOpt);
        deviceEnv.Add(envPassOpt);
        deviceEnv.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "device env",
            (ctx, o, token) => new LimDeviceExtraRunner(ctx).EnvAsync(
                o.Udid,
                o.Compat,
                pr.GetValue(envHostOpt),
                pr.GetValue(envPortOpt),
                pr.GetValue(envUserOpt),
                pr.GetValue(envPassOpt),
                token), ct));

        var deviceShutdown = new Command("shutdown", Strings.Cli_Cmd_Device_Shutdown);
        deviceShutdown.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "device shutdown",
            (ctx, o, token) => new LimDeviceExtraRunner(ctx).PowerAsync("shutdown", o.Udid, o.Compat, token), ct));

        var deviceSleep = new Command("sleep", Strings.Cli_Cmd_Device_Sleep);
        deviceSleep.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "device sleep",
            (ctx, o, token) => new LimDeviceExtraRunner(ctx).PowerAsync("sleep", o.Udid, o.Compat, token), ct));

        var renameArg = new Argument<string>("name") { Description = Strings.Cli_Arg_DeviceName };
        var deviceRename = new Command("rename", Strings.Cli_Cmd_Device_Rename);
        deviceRename.Add(renameArg);
        deviceRename.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "device rename",
            (ctx, o, token) => new LimDeviceExtraRunner(ctx).RenameAsync(pr.GetValue(renameArg) ?? "", o.Udid, o.Compat, token), ct));

        var sshHostOpt = new Option<string?>("--host") { Description = Strings.Cli_Opt_Host };
        var sshPortOpt = new Option<string?>("--port") { Description = Strings.Cli_Opt_Port };
        var sshUserOpt = new Option<string?>("--user") { Description = Strings.Cli_Opt_User };
        var deviceSsh = new Command("ssh", Strings.Cli_Cmd_Device_Ssh);
        deviceSsh.Add(sshHostOpt);
        deviceSsh.Add(sshPortOpt);
        deviceSsh.Add(sshUserOpt);
        deviceSsh.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "device ssh",
            (ctx, o, token) => new LimDeviceExtraRunner(ctx).SshAsync(
                o.Udid,
                o.Compat,
                pr.GetValue(sshHostOpt),
                pr.GetValue(sshPortOpt),
                pr.GetValue(sshUserOpt),
                token), ct));

        device.Add(deviceEnv);
        device.Add(deviceShutdown);
        device.Add(deviceSleep);
        device.Add(deviceRename);
        device.Add(deviceSsh);

        // ── app ─────────────────────────────────────────────────────────────
        var app = new Command("app", Strings.Cli_Cmd_App);

        var appListSystemOpt = new Option<bool>("--system") { Description = Strings.Cli_Opt_System };
        var appListInLibOpt = new Option<bool>("--in-library") { Description = Strings.Cli_Opt_InLibrary };
        var appListNotInLibOpt = new Option<bool>("--not-in-library") { Description = Strings.Cli_Opt_NotInLibrary };
        var appListPurchasedOpt = new Option<bool>("--purchased") { Description = Strings.Cli_Opt_Purchased };
        var appListSortOpt = new Option<string?>("--sort") { Description = Strings.Cli_Opt_AppSort };
        var appList = new Command("list", Strings.Cli_Cmd_App_List);
        appList.Add(appListSystemOpt);
        appList.Add(appListInLibOpt);
        appList.Add(appListNotInLibOpt);
        appList.Add(appListPurchasedOpt);
        appList.Add(appListSortOpt);
        appList.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "app list",
            (ctx, o, token) => new LimCommandRunner(ctx).AppListAsync(
                o.Udid,
                o.Compat,
                pr.GetValue(appListSystemOpt),
                token,
                inLibrary: pr.GetValue(appListInLibOpt),
                notInLibrary: pr.GetValue(appListNotInLibOpt),
                purchased: pr.GetValue(appListPurchasedOpt),
                sortRaw: pr.GetValue(appListSortOpt)), ct));

        var appInfoBundleArg = new Argument<string>("bundle-id") { Description = Strings.Cli_Arg_BundleId };
        var appInfo = new Command("info", Strings.Cli_Cmd_App_Info);
        appInfo.Add(appInfoBundleArg);
        appInfo.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "app info",
            (ctx, o, token) => new LimCommandRunner(ctx).AppInfoAsync(pr.GetValue(appInfoBundleArg) ?? "", o.Udid, o.Compat, token), ct));

        var installIpaArgs = new Argument<string[]>("ipa-path")
        {
            Description = Strings.Cli_Arg_IpaPaths,
            Arity = ArgumentArity.ZeroOrMore,
        };
        var installLibIdOpt = new Option<string[]>("--lib-id") { Description = Strings.Cli_Opt_LibId };
        var installFromFileOpt = new Option<string?>("--from-file") { Description = Strings.Cli_Opt_FromFile };
        var installContinueOpt = new Option<bool>("--continue-on-error") { Description = Strings.Cli_Opt_ContinueOnError };
        var installStateFileOpt = new Option<string?>("--state-file") { Description = Strings.Cli_Opt_StateFile };
        var appInstall = new Command("install", Strings.Cli_Cmd_App_Install);
        appInstall.Add(installIpaArgs);
        appInstall.Add(installLibIdOpt);
        appInstall.Add(installFromFileOpt);
        appInstall.Add(installContinueOpt);
        appInstall.Add(installStateFileOpt);
        appInstall.Add(opts.Compat);
        appInstall.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "app install",
            (ctx, o, token) =>
            {
                var paths = pr.GetValue(installIpaArgs) ?? Array.Empty<string>();
                var libIds = pr.GetValue(installLibIdOpt) ?? Array.Empty<string>();
                var fromFile = pr.GetValue(installFromFileOpt);
                var continueOnError = pr.GetValue(installContinueOpt);
                var stateFile = pr.GetValue(installStateFileOpt);
                var isBatch = paths.Length > 1
                              || libIds.Length > 1
                              || !string.IsNullOrWhiteSpace(fromFile)
                              || !string.IsNullOrWhiteSpace(stateFile)
                              || continueOnError;
                var runner = new LimCommandRunner(ctx);
                if (!isBatch)
                {
                    return runner.AppInstallAsync(
                        paths.Length == 1 ? paths[0] : null,
                        libIds.Length == 1 ? libIds[0] : null,
                        o.Udid,
                        o.Compat,
                        token);
                }

                return runner.AppInstallBatchAsync(paths, libIds, o.Udid, o.Compat, continueOnError, token, fromFile, stateFile);
            }, ct));

        var uninstallBundleArgs = new Argument<string[]>("bundle-id")
        {
            Description = Strings.Cli_Arg_BundleIds,
            Arity = ArgumentArity.ZeroOrMore,
        };
        var uninstallFromFileOpt = new Option<string?>("--from-file") { Description = Strings.Cli_Opt_FromFile };
        var uninstallContinueOpt = new Option<bool>("--continue-on-error") { Description = Strings.Cli_Opt_ContinueOnError };
        var uninstallStateFileOpt = new Option<string?>("--state-file") { Description = Strings.Cli_Opt_StateFile };
        var appUninstall = new Command("uninstall", Strings.Cli_Cmd_App_Uninstall);
        appUninstall.Add(uninstallBundleArgs);
        appUninstall.Add(uninstallFromFileOpt);
        appUninstall.Add(uninstallContinueOpt);
        appUninstall.Add(uninstallStateFileOpt);
        appUninstall.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "app uninstall",
            (ctx, o, token) =>
            {
                var ids = pr.GetValue(uninstallBundleArgs) ?? Array.Empty<string>();
                var fromFile = pr.GetValue(uninstallFromFileOpt);
                var continueOnError = pr.GetValue(uninstallContinueOpt);
                var stateFile = pr.GetValue(uninstallStateFileOpt);
                var isBatch = ids.Length > 1
                              || !string.IsNullOrWhiteSpace(fromFile)
                              || !string.IsNullOrWhiteSpace(stateFile)
                              || continueOnError;
                var runner = new LimCommandRunner(ctx);
                if (!isBatch)
                {
                    return runner.AppUninstallAsync(ids.Length == 1 ? ids[0] : "", o.Udid, o.Compat, token);
                }

                return runner.AppUninstallBatchAsync(ids, o.Udid, o.Compat, continueOnError, token, fromFile, stateFile);
            }, ct));

        app.Add(appList);
        app.Add(appInfo);
        app.Add(appInstall);
        app.Add(appUninstall);

        // ── lib ─────────────────────────────────────────────────────────────
        var lib = new Command("lib", Strings.Cli_Cmd_Lib);

        var libRoots = new Command("roots", Strings.Cli_Cmd_Lib_Roots);
        libRoots.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib roots list",
            (ctx, _, token) => new LimCommandRunner(ctx).LibRootsListAsync(token), ct));

        var libRootsList = new Command("list", Strings.Cli_Cmd_Lib_Roots_List);
        libRootsList.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib roots list",
            (ctx, _, token) => new LimCommandRunner(ctx).LibRootsListAsync(token), ct));

        var rootsAddDirArg = new Argument<string>("dir") { Description = Strings.Cli_Arg_Dir };
        var libRootsAdd = new Command("add", Strings.Cli_Cmd_Lib_Roots_Add);
        libRootsAdd.Add(rootsAddDirArg);
        libRootsAdd.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib roots add",
            (ctx, _, token) => new LimCommandRunner(ctx).LibRootsAddAsync(pr.GetValue(rootsAddDirArg) ?? "", token), ct));

        var rootsRemoveDirArg = new Argument<string>("dir") { Description = Strings.Cli_Arg_Dir };
        var libRootsRemove = new Command("remove", Strings.Cli_Cmd_Lib_Roots_Remove);
        libRootsRemove.Add(rootsRemoveDirArg);
        libRootsRemove.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib roots remove",
            (ctx, _, token) => new LimCommandRunner(ctx).LibRootsRemoveAsync(pr.GetValue(rootsRemoveDirArg) ?? "", token), ct));

        var rootsEnableArg = new Argument<string>("dir-or-id") { Description = Strings.Cli_Arg_DirOrId };
        var libRootsEnable = new Command("enable", Strings.Cli_Cmd_Lib_Roots_Enable);
        libRootsEnable.Add(rootsEnableArg);
        libRootsEnable.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib roots enable",
            (ctx, _, token) => new LimCommandRunner(ctx).LibRootsSetEnabledAsync(pr.GetValue(rootsEnableArg) ?? "", true, token), ct));

        var rootsDisableArg = new Argument<string>("dir-or-id") { Description = Strings.Cli_Arg_DirOrId };
        var libRootsDisable = new Command("disable", Strings.Cli_Cmd_Lib_Roots_Disable);
        libRootsDisable.Add(rootsDisableArg);
        libRootsDisable.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib roots disable",
            (ctx, _, token) => new LimCommandRunner(ctx).LibRootsSetEnabledAsync(pr.GetValue(rootsDisableArg) ?? "", false, token), ct));

        libRoots.Add(libRootsList);
        libRoots.Add(libRootsAdd);
        libRoots.Add(libRootsRemove);
        libRoots.Add(libRootsEnable);
        libRoots.Add(libRootsDisable);

        var scanRootOpt = new Option<string?>("--root") { Description = Strings.Cli_Opt_Root };
        var libScan = new Command("scan", Strings.Cli_Cmd_Lib_Scan);
        libScan.Add(scanRootOpt);
        libScan.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib scan",
            (ctx, _, token) => new LimCommandRunner(ctx).LibScanAsync(pr.GetValue(scanRootOpt), token), ct));

        var listQueryOpt = new Option<string?>("--query") { Description = Strings.Cli_Opt_Query };
        var listLimitOpt = new Option<string?>("--limit") { Description = Strings.Cli_Opt_Limit };
        var listRootOpt = new Option<string?>("--root") { Description = Strings.Cli_Opt_LibFilterRoot };
        var listCryptOpt = new Option<string?>("--crypt") { Description = Strings.Cli_Opt_LibFilterCrypt };
        var listOriginOpt = new Option<string?>("--origin") { Description = Strings.Cli_Opt_LibFilterOrigin };
        var listArchOpt = new Option<string?>("--arch") { Description = Strings.Cli_Opt_LibFilterArch };
        var listMinOsOpt = new Option<string?>("--min-os") { Description = Strings.Cli_Opt_LibFilterMinOs };
        var listDeviceOpt = new Option<string?>("--device") { Description = Strings.Cli_Opt_LibFilterDevice };
        var listPurchasedOpt = new Option<bool>("--purchased") { Description = Strings.Cli_Opt_Purchased };
        var listMissingOpt = new Option<bool>("--missing") { Description = Strings.Cli_Opt_LibFilterMissing };
        var listExcludeMissingOpt = new Option<bool>("--exclude-missing") { Description = Strings.Cli_Opt_LibFilterExcludeMissing };
        var libList = new Command("list", Strings.Cli_Cmd_Lib_List);
        libList.Add(listQueryOpt);
        libList.Add(listLimitOpt);
        libList.Add(listRootOpt);
        libList.Add(listCryptOpt);
        libList.Add(listOriginOpt);
        libList.Add(listArchOpt);
        libList.Add(listMinOsOpt);
        libList.Add(listDeviceOpt);
        libList.Add(listPurchasedOpt);
        libList.Add(listMissingOpt);
        libList.Add(listExcludeMissingOpt);
        libList.Add(opts.Compat);
        libList.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib list",
            (ctx, o, token) => new LimCommandRunner(ctx).LibListAsync(
                pr.GetValue(listQueryOpt),
                pr.GetValue(listLimitOpt),
                o.Udid,
                o.Compat,
                token,
                new LimCommandRunner.LibListFilterOptions(
                    Root: pr.GetValue(listRootOpt),
                    Crypt: pr.GetValue(listCryptOpt),
                    Origin: pr.GetValue(listOriginOpt),
                    Arch: pr.GetValue(listArchOpt),
                    MinOs: pr.GetValue(listMinOsOpt),
                    Device: pr.GetValue(listDeviceOpt),
                    Purchased: pr.GetValue(listPurchasedOpt),
                    Missing: pr.GetValue(listMissingOpt),
                    ExcludeMissing: pr.GetValue(listExcludeMissingOpt))), ct));

        var inspectIpaArg = new Argument<string>("ipa-path") { Description = Strings.Cli_Arg_IpaPath };
        var libInspect = new Command("inspect", Strings.Cli_Cmd_Lib_Inspect);
        libInspect.Add(inspectIpaArg);
        libInspect.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib inspect",
            (ctx, _, token) => new LimCommandRunner(ctx).LibInspectAsync(pr.GetValue(inspectIpaArg) ?? "", token), ct));

        var statsRootOpt = new Option<string?>("--root") { Description = Strings.Cli_Opt_LibFilterRoot };
        var libStats = new Command("stats", Strings.Cli_Cmd_Lib_Stats);
        libStats.Add(statsRootOpt);
        libStats.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib stats",
            (ctx, _, token) => new LimLibMaintenanceRunner(ctx).StatsAsync(pr.GetValue(statsRootOpt), token), ct));

        var removeIdsArg = new Argument<string[]>("lib-id") { Description = Strings.Cli_Arg_LibIds, Arity = ArgumentArity.OneOrMore };
        var removeDeleteFileOpt = new Option<bool>("--delete-file") { Description = Strings.Cli_Opt_LibDeleteFile };
        var libRemove = new Command("remove", Strings.Cli_Cmd_Lib_Remove);
        libRemove.Add(removeIdsArg);
        libRemove.Add(removeDeleteFileOpt);
        libRemove.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib remove",
            (ctx, _, token) => new LimLibMaintenanceRunner(ctx).RemoveAsync(
                pr.GetValue(removeIdsArg) ?? Array.Empty<string>(),
                pr.GetValue(removeDeleteFileOpt),
                token), ct));

        var libPruneMissing = new Command("prune-missing", Strings.Cli_Cmd_Lib_PruneMissing);
        libPruneMissing.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib prune-missing",
            (ctx, _, token) => new LimLibMaintenanceRunner(ctx).PruneMissingAsync(token), ct));

        var libCleanIcons = new Command("clean-icons", Strings.Cli_Cmd_Lib_CleanIcons);
        libCleanIcons.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib clean-icons",
            (ctx, _, token) => new LimLibMaintenanceRunner(ctx).CleanIconsAsync(token), ct));

        var dedupByOpt = new Option<string?>("--by") { Description = Strings.Cli_Opt_LibDedupBy };
        var dedupLimitOpt = new Option<string?>("--limit") { Description = Strings.Cli_Opt_Limit };
        var libDedup = new Command("dedup", Strings.Cli_Cmd_Lib_Dedup);
        libDedup.Add(dedupByOpt);
        libDedup.Add(dedupLimitOpt);
        libDedup.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib dedup",
            (ctx, _, token) => new LimLibMaintenanceRunner(ctx).DedupAsync(
                pr.GetValue(dedupByOpt),
                pr.GetValue(dedupLimitOpt),
                token), ct));

        var libCheckDb = new Command("check-db", Strings.Cli_Cmd_Lib_CheckDb);
        libCheckDb.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib check-db",
            (ctx, _, token) => new LimLibMaintenanceRunner(ctx).CheckDbAsync(token), ct));

        lib.Add(libRoots);
        lib.Add(libScan);
        lib.Add(libList);
        lib.Add(libInspect);
        lib.Add(libStats);
        lib.Add(libRemove);
        lib.Add(libPruneMissing);
        lib.Add(libCleanIcons);
        lib.Add(libDedup);
        lib.Add(libCheckDb);
        lib.Add(BuildLibAppleIdCommand(host, outWriter, errWriter, pre, opts));

        // ── tool ────────────────────────────────────────────────────────────
        var toolNameArg = new Argument<string>("name") { Description = Strings.Cli_Arg_ToolName };
        var toolArgsArg = new Argument<string[]>("args")
        {
            Description = Strings.Cli_Arg_ToolArgs,
            Arity = ArgumentArity.ZeroOrMore,
        };
        var tool = new Command("tool", Strings.Cli_Cmd_Tool);
        tool.Add(toolNameArg);
        tool.Add(toolArgsArg);
        tool.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "tool",
            (ctx, _, token) => new LimCommandRunner(ctx).ToolAsync(
                pr.GetValue(toolNameArg) ?? "",
                pr.GetValue(toolArgsArg) ?? Array.Empty<string>(),
                token), ct));

        // ── deb ─────────────────────────────────────────────────────────────
        var deb = new Command("deb", Strings.Cli_Cmd_Deb);

        var syncRepoOpt = new Option<string?>("--repo") { Description = Strings.Cli_Opt_Repo };
        var debSync = new Command("sync", Strings.Cli_Cmd_Deb_Sync);
        debSync.Add(syncRepoOpt);
        debSync.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb sync",
            (ctx, _, token) => new LimDebRunner(ctx).SyncAsync(pr.GetValue(syncRepoOpt), token), ct));

        var searchQueryArg = new Argument<string>("query") { Description = Strings.Cli_Arg_DebQuery };
        var searchRepoOpt = new Option<string?>("--repo") { Description = Strings.Cli_Opt_Repo };
        var searchLimitOpt = new Option<string?>("--limit") { Description = Strings.Cli_Opt_DebLimit };
        var debSearch = new Command("search", Strings.Cli_Cmd_Deb_Search);
        debSearch.Add(searchQueryArg);
        debSearch.Add(searchRepoOpt);
        debSearch.Add(searchLimitOpt);
        debSearch.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb search",
            (ctx, _, token) => new LimDebRunner(ctx).SearchAsync(
                pr.GetValue(searchQueryArg),
                pr.GetValue(searchRepoOpt),
                pr.GetValue(searchLimitOpt),
                token), ct));

        var resolvePackagesArg = new Argument<string[]>("package")
        {
            Description = Strings.Cli_Arg_DebPackages,
            Arity = ArgumentArity.ZeroOrMore,
        };
        var resolveTargetOpt = new Option<string?>("--target") { Description = Strings.Cli_Opt_DebTarget };
        var resolveIosOpt = new Option<string?>("--ios") { Description = Strings.Cli_Opt_DebIos };
        var resolveArchOpt = new Option<string?>("--arch") { Description = Strings.Cli_Opt_DebArch };
        var resolveRepoOpt = new Option<string?>("--repo") { Description = Strings.Cli_Opt_Repo };
        var debResolve = new Command("resolve", Strings.Cli_Cmd_Deb_Resolve);
        debResolve.Add(resolvePackagesArg);
        debResolve.Add(resolveTargetOpt);
        debResolve.Add(resolveIosOpt);
        debResolve.Add(resolveArchOpt);
        debResolve.Add(resolveRepoOpt);
        debResolve.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb resolve",
            (ctx, o, token) => new LimDebRunner(ctx).ResolveAsync(
                pr.GetValue(resolvePackagesArg),
                o.Udid,
                pr.GetValue(resolveTargetOpt),
                pr.GetValue(resolveIosOpt),
                pr.GetValue(resolveArchOpt),
                pr.GetValue(resolveRepoOpt),
                token,
                o.Compat), ct));

        var downloadPackagesArg = new Argument<string[]>("package")
        {
            Description = Strings.Cli_Arg_DebPackages,
            Arity = ArgumentArity.ZeroOrMore,
        };
        var downloadTargetOpt = new Option<string?>("--target") { Description = Strings.Cli_Opt_DebTarget };
        var downloadIosOpt = new Option<string?>("--ios") { Description = Strings.Cli_Opt_DebIos };
        var downloadArchOpt = new Option<string?>("--arch") { Description = Strings.Cli_Opt_DebArch };
        var downloadOutOpt = new Option<string?>("--out") { Description = Strings.Cli_Opt_DebOut };
        var debDownload = new Command("download", Strings.Cli_Cmd_Deb_Download);
        debDownload.Add(downloadPackagesArg);
        debDownload.Add(downloadTargetOpt);
        debDownload.Add(downloadIosOpt);
        debDownload.Add(downloadArchOpt);
        debDownload.Add(downloadOutOpt);
        debDownload.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb download",
            (ctx, o, token) => new LimDebRunner(ctx).DownloadAsync(
                pr.GetValue(downloadPackagesArg),
                o.Udid,
                pr.GetValue(downloadTargetOpt),
                pr.GetValue(downloadIosOpt),
                pr.GetValue(downloadArchOpt),
                pr.GetValue(downloadOutOpt),
                token,
                o.Compat), ct));

        var bootHostOpt = new Option<string?>("--host") { Description = Strings.Cli_Opt_Host };
        var bootPortOpt = new Option<string?>("--port") { Description = Strings.Cli_Opt_Port };
        var bootUserOpt = new Option<string?>("--user") { Description = Strings.Cli_Opt_User };
        var bootPassOpt = new Option<string?>("--password") { Description = Strings.Cli_Opt_Password };
        var bootModeOpt = new Option<string?>("--mode") { Description = Strings.Cli_Opt_Mode };
        var bootNoRebootOpt = new Option<bool>("--no-reboot") { Description = Strings.Cli_Opt_NoReboot };
        var debBootstrap = new Command("bootstrap-afc2", Strings.Cli_Cmd_Deb_BootstrapAfc2);
        debBootstrap.Add(bootHostOpt);
        debBootstrap.Add(bootPortOpt);
        debBootstrap.Add(bootUserOpt);
        debBootstrap.Add(bootPassOpt);
        debBootstrap.Add(bootModeOpt);
        debBootstrap.Add(bootNoRebootOpt);
        debBootstrap.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb bootstrap-afc2",
            (ctx, o, token) => new LimDebRunner(ctx).BootstrapAfc2Async(
                o.Udid,
                pr.GetValue(bootHostOpt),
                pr.GetValue(bootPortOpt),
                pr.GetValue(bootUserOpt),
                pr.GetValue(bootPassOpt),
                pr.GetValue(bootModeOpt),
                pr.GetValue(bootNoRebootOpt),
                token,
                o.Compat), ct));

        var installItemsArg = new Argument<string[]>("package-or-deb")
        {
            Description = Strings.Cli_Arg_DebInstallItems,
            Arity = ArgumentArity.ZeroOrMore,
        };
        var installHostOpt = new Option<string?>("--host") { Description = Strings.Cli_Opt_Host };
        var installPortOpt = new Option<string?>("--port") { Description = Strings.Cli_Opt_Port };
        var installUserOpt = new Option<string?>("--user") { Description = Strings.Cli_Opt_User };
        var installPassOpt = new Option<string?>("--password") { Description = Strings.Cli_Opt_Password };
        var installModeOpt = new Option<string?>("--mode") { Description = Strings.Cli_Opt_Mode };
        var installTargetOpt = new Option<string?>("--target") { Description = Strings.Cli_Opt_DebTarget };
        var installIosOpt = new Option<string?>("--ios") { Description = Strings.Cli_Opt_DebIos };
        var installArchOpt = new Option<string?>("--arch") { Description = Strings.Cli_Opt_DebArch };
        var installUiCacheOpt = new Option<bool>("--uicache") { Description = Strings.Cli_Opt_Uicache };
        var installRebootOpt = new Option<bool>("--reboot") { Description = Strings.Cli_Opt_Reboot };
        var debInstall = new Command("install", Strings.Cli_Cmd_Deb_Install);
        debInstall.Add(installItemsArg);
        debInstall.Add(installHostOpt);
        debInstall.Add(installPortOpt);
        debInstall.Add(installUserOpt);
        debInstall.Add(installPassOpt);
        debInstall.Add(installModeOpt);
        debInstall.Add(installTargetOpt);
        debInstall.Add(installIosOpt);
        debInstall.Add(installArchOpt);
        debInstall.Add(installUiCacheOpt);
        debInstall.Add(installRebootOpt);
        debInstall.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb install",
            (ctx, o, token) => new LimDebRunner(ctx).InstallAsync(
                pr.GetValue(installItemsArg),
                o.Udid,
                pr.GetValue(installHostOpt),
                pr.GetValue(installPortOpt),
                pr.GetValue(installUserOpt),
                pr.GetValue(installPassOpt),
                pr.GetValue(installModeOpt),
                pr.GetValue(installUiCacheOpt),
                pr.GetValue(installRebootOpt),
                token,
                pr.GetValue(installTargetOpt),
                pr.GetValue(installIosOpt),
                pr.GetValue(installArchOpt),
                o.Compat), ct));

        var debPackTar = new Command("pack-tar", Strings.Cli_Cmd_Deb_PackTar);
        var packTarFilesArg = new Argument<string[]>("debs")
        {
            Description = Strings.Cli_Arg_DebPackTarFiles,
            Arity = ArgumentArity.OneOrMore,
        };
        var packTarOutOpt = new Option<string?>("--out")
        {
            Description = Strings.Cli_Opt_DebPackTarOut,
        };
        debPackTar.Add(packTarFilesArg);
        debPackTar.Add(packTarOutOpt);
        debPackTar.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb pack-tar",
            (ctx, _, token) => new LimDebRunner(ctx).PackTarAsync(
                pr.GetValue(packTarFilesArg),
                pr.GetValue(packTarOutOpt),
                token), ct));

        deb.Add(debSync);
        deb.Add(debSearch);
        deb.Add(debResolve);
        deb.Add(debDownload);
        deb.Add(debBootstrap);
        deb.Add(debInstall);
        deb.Add(debPackTar);
        deb.Add(BuildDebRepoCommand(host, outWriter, errWriter, pre, opts));
        deb.Add(BuildDebInstalledCommand(host, outWriter, errWriter, pre, opts));
        deb.Add(BuildDebGroupCommand(host, outWriter, errWriter, pre, opts));
        deb.Add(BuildDebCleanCacheCommand(host, outWriter, errWriter, pre, opts));
        deb.Add(BuildDebExportAutoInstallCommand(host, outWriter, errWriter, pre, opts));

        var shell = new Command("shell", Strings.Cli_Cmd_Shell);
        shell.SetAction((pr, ct) =>
        {
            var callOptions = BuildCallOptions(pr, pre, opts);
            if (!string.IsNullOrWhiteSpace(callOptions.Compat))
            {
                WriteFailure(outWriter, errWriter, callOptions.Json, "shell", ExitCodes.UsageError, "CompatNotSupported",
                    Strings.Format(nameof(Strings.Err_CompatNotSupported), "shell"));
                return Task.FromResult(ExitCodes.UsageError);
            }

            return LimShellRunner.RunAsync(host, callOptions, pre.Lang, outWriter, errWriter, ct);
        });

        root.Add(device);
        root.Add(BuildAfcCommand(host, outWriter, errWriter, pre, opts));
        root.Add(app);
        root.Add(lib);
        root.Add(BuildGroupCommand(host, outWriter, errWriter, pre, opts));
        root.Add(tool);
        root.Add(deb);
        root.Add(BuildIndexCommand(host, outWriter, errWriter, pre, opts));
        root.Add(BuildBackupCommand(host, outWriter, errWriter, pre, opts));
        root.Add(BuildShshCommand(host, outWriter, errWriter, pre, opts));
        root.Add(BuildHistoryCommand(host, outWriter, errWriter, pre, opts));
        root.Add(shell);
        return root;
    }

    private static Command BuildBackupCommand(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var backup = new Command("backup", Strings.Cli_Cmd_Backup);

        var exportBundleArgs = new Argument<string[]>("bundle-id")
        {
            Description = Strings.Cli_Arg_BundleIds,
            Arity = ArgumentArity.ZeroOrMore,
        };
        var exportOutOpt = new Option<string?>("--out") { Description = Strings.Cli_Opt_BackupOut };
        var includeCachesOpt = new Option<bool>("--include-caches") { Description = Strings.Cli_Opt_IncludeCaches };
        var exportAllOpt = new Option<bool>("--all") { Description = Strings.Cli_Opt_BackupAll };
        var exportFromFileOpt = new Option<string?>("--from-file") { Description = Strings.Cli_Opt_FromFile };
        var exportIncludeIpaOpt = new Option<bool>("--include-ipa") { Description = Strings.Cli_Opt_IncludeIpa };
        var exportSkipMatchingIpaOpt = new Option<bool>("--skip-matching-ipa") { Description = Strings.Cli_Opt_SkipMatchingIpa };
        var exportContinueOpt = new Option<bool>("--continue-on-error") { Description = Strings.Cli_Opt_ContinueOnError };
        var exportStateFileOpt = new Option<string?>("--state-file") { Description = Strings.Cli_Opt_StateFile };
        var export = new Command("export", Strings.Cli_Cmd_Backup_Export);
        export.Add(exportBundleArgs);
        export.Add(exportOutOpt);
        export.Add(includeCachesOpt);
        export.Add(exportAllOpt);
        export.Add(exportFromFileOpt);
        export.Add(exportIncludeIpaOpt);
        export.Add(exportSkipMatchingIpaOpt);
        export.Add(exportContinueOpt);
        export.Add(exportStateFileOpt);
        export.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "backup export",
            (ctx, o, token) =>
            {
                var ids = pr.GetValue(exportBundleArgs) ?? Array.Empty<string>();
                var all = pr.GetValue(exportAllOpt);
                var fromFile = pr.GetValue(exportFromFileOpt);
                var includeIpa = pr.GetValue(exportIncludeIpaOpt);
                var skipMatchingIpa = pr.GetValue(exportSkipMatchingIpaOpt);
                var continueOnError = pr.GetValue(exportContinueOpt);
                var stateFile = pr.GetValue(exportStateFileOpt);
                var includeCaches = pr.GetValue(includeCachesOpt);
                var outDir = pr.GetValue(exportOutOpt);
                var isBatch = ids.Length != 1
                              || all
                              || !string.IsNullOrWhiteSpace(fromFile)
                              || includeIpa
                              || skipMatchingIpa
                              || continueOnError
                              || !string.IsNullOrWhiteSpace(stateFile);
                var runner = new LimBackupRunner(ctx);
                if (!isBatch)
                    return runner.BackupExportAsync(ids[0], o.Udid, o.Compat, includeCaches, outDir, token);

                return runner.BackupExportBatchAsync(
                    ids, fromFile, all, includeCaches, includeIpa, skipMatchingIpa, outDir, continueOnError, stateFile, o.Udid, o.Compat, token);
            }, ct));

        var listBundleOpt = new Option<string?>("--bundle") { Description = Strings.Cli_Opt_BackupBundleFilter };
        var list = new Command("list", Strings.Cli_Cmd_Backup_List);
        list.Add(listBundleOpt);
        list.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "backup list",
            (ctx, o, token) => new LimBackupRunner(ctx).BackupListAsync(pr.GetValue(listBundleOpt), o.Compat, token), ct));

        var deleteDirArg = new Argument<string>("backup-dir") { Description = Strings.Cli_Arg_BackupDir };
        var delete = new Command("delete", Strings.Cli_Cmd_Backup_Delete);
        delete.Add(deleteDirArg);
        delete.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "backup delete",
            (ctx, o, token) => new LimBackupRunner(ctx).BackupDeleteAsync(pr.GetValue(deleteDirArg) ?? "", o.Compat, token), ct));

        var restoreDirArg = new Argument<string>("backup-dir") { Description = Strings.Cli_Arg_BackupDir };
        var clearOpt = new Option<bool>("--clear") { Description = Strings.Cli_Opt_Clear };
        var allowDowngradeOpt = new Option<bool>("--allow-downgrade") { Description = Strings.Cli_Opt_AllowDowngrade };
        var restore = new Command("restore", Strings.Cli_Cmd_Backup_Restore);
        restore.Add(restoreDirArg);
        restore.Add(clearOpt);
        restore.Add(allowDowngradeOpt);
        restore.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "backup restore",
            (ctx, o, token) => new LimBackupRunner(ctx).BackupRestoreAsync(
                pr.GetValue(restoreDirArg) ?? "",
                o.Udid,
                o.Compat,
                pr.GetValue(clearOpt),
                pr.GetValue(allowDowngradeOpt),
                token), ct));

        var extractBundleArg = new Argument<string>("bundle-id") { Description = Strings.Cli_Arg_BundleId };
        var extractOutOpt = new Option<string?>("--out") { Description = Strings.Cli_Opt_BackupOut };
        var noImportOpt = new Option<bool>("--no-import") { Description = Strings.Cli_Opt_NoImport };
        var extract = new Command("extract-ipa", Strings.Cli_Cmd_Backup_ExtractIpa);
        extract.Add(extractBundleArg);
        extract.Add(extractOutOpt);
        extract.Add(noImportOpt);
        extract.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "backup extract-ipa",
            (ctx, o, token) => new LimBackupRunner(ctx).BackupExtractIpaAsync(
                pr.GetValue(extractBundleArg) ?? "",
                o.Udid,
                o.Compat,
                pr.GetValue(extractOutOpt),
                pr.GetValue(noImportOpt),
                token), ct));

        backup.Add(list);
        backup.Add(export);
        backup.Add(restore);
        backup.Add(extract);
        backup.Add(delete);
        return backup;
    }

    private static Command BuildShshCommand(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var shsh = new Command("shsh", Strings.Cli_Cmd_Shsh);
        var ecidOpt = new Option<string?>("--ecid") { Description = Strings.Cli_Opt_Ecid };
        var modelOpt = new Option<string?>("--model") { Description = Strings.Cli_Opt_Model };
        var sourceOpt = new Option<string?>("--source") { Description = Strings.Cli_Opt_Source };
        var timeoutOpt = new Option<string?>("--timeout") { Description = Strings.Cli_Opt_ShshTimeout };
        var check = new Command("check", Strings.Cli_Cmd_Shsh_Check);
        check.Add(ecidOpt);
        check.Add(modelOpt);
        check.Add(sourceOpt);
        check.Add(timeoutOpt);
        check.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "shsh check",
            (ctx, o, token) => new LimShshRunner(ctx).ShshCheckAsync(
                pr.GetValue(ecidOpt),
                pr.GetValue(modelOpt),
                o.Udid,
                o.Compat,
                pr.GetValue(sourceOpt),
                pr.GetValue(timeoutOpt),
                token), ct));

        shsh.Add(check);
        return shsh;
    }

    private static Command BuildIndexCommand(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var index = new Command("index", Strings.Cli_Cmd_Index);

        var search = new Command("search", Strings.Cli_Cmd_Index_Search);
        var searchQuery = new Argument<string?>("query") { Description = Strings.Cli_Arg_IndexQuery, Arity = ArgumentArity.ZeroOrOne };
        var searchDb = new Option<string?>("--db") { Description = Strings.Cli_Opt_IndexDb };
        var searchBundle = new Option<string?>("--bundle") { Description = Strings.Cli_Opt_IndexBundle };
        var searchOs = new Option<string?>("--os") { Description = Strings.Cli_Opt_IndexOs };
        var searchDevice = new Option<string?>("--device") { Description = Strings.Cli_Opt_IndexDevice };
        var searchArch = new Option<string?>("--arch") { Description = Strings.Cli_Opt_IndexArch };
        var searchOrigin = new Option<string?>("--origin") { Description = Strings.Cli_Opt_IndexOrigin };
        var searchGrouped = new Option<bool>("--grouped") { Description = Strings.Cli_Opt_IndexGrouped };
        var searchLimit = new Option<string?>("--limit") { Description = Strings.Cli_Opt_IndexLimit };
        var searchOffset = new Option<string?>("--offset") { Description = Strings.Cli_Opt_IndexOffset };
        search.Add(searchQuery);
        search.Add(searchDb);
        search.Add(searchBundle);
        search.Add(searchOs);
        search.Add(searchDevice);
        search.Add(searchArch);
        search.Add(searchOrigin);
        search.Add(searchGrouped);
        search.Add(searchLimit);
        search.Add(searchOffset);
        search.Add(opts.Compat);
        search.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "index search",
            (ctx, o, token) => new LimIndexRunner(ctx).SearchAsync(
                pr.GetValue(searchQuery),
                pr.GetValue(searchDb),
                pr.GetValue(searchBundle),
                o.Udid,
                o.Compat,
                pr.GetValue(searchOs),
                pr.GetValue(searchDevice),
                pr.GetValue(searchArch),
                pr.GetValue(searchOrigin),
                pr.GetValue(searchGrouped),
                pr.GetValue(searchLimit),
                pr.GetValue(searchOffset),
                token), ct));

        var download = new Command("download", Strings.Cli_Cmd_Index_Download);
        var downloadIds = new Argument<string[]>("entry-id") { Description = Strings.Cli_Arg_IndexEntryIds, Arity = ArgumentArity.OneOrMore };
        var downloadDb = new Option<string?>("--db") { Description = Strings.Cli_Opt_IndexDb };
        var downloadOut = new Option<string?>("--out") { Description = Strings.Cli_Opt_IndexOut };
        var downloadConcurrency = new Option<string?>("--concurrency") { Description = Strings.Cli_Opt_IndexConcurrency };
        var downloadTimeout = new Option<string?>("--timeout") { Description = Strings.Cli_Opt_IndexDownloadTimeout };
        download.Add(downloadIds);
        download.Add(downloadDb);
        download.Add(downloadOut);
        download.Add(downloadConcurrency);
        download.Add(downloadTimeout);
        download.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "index download",
            (ctx, o, token) => new LimIndexRunner(ctx).DownloadAsync(
                pr.GetValue(downloadIds),
                pr.GetValue(downloadDb),
                pr.GetValue(downloadOut),
                pr.GetValue(downloadConcurrency),
                pr.GetValue(downloadTimeout),
                token), ct));

        var import = new Command("import", Strings.Cli_Cmd_Index_Import);
        var importSource = new Argument<string?>("source") { Description = Strings.Cli_Arg_IndexSource, Arity = ArgumentArity.ExactlyOne };
        var importDb = new Option<string?>("--db") { Description = Strings.Cli_Opt_IndexDb };
        var importMode = new Option<string?>("--mode") { Description = Strings.Cli_Opt_IndexMode };
        var importNoMerge = new Option<bool>("--no-merge-sources") { Description = Strings.Cli_Opt_IndexNoMergeSources };
        var importNoVerify = new Option<bool>("--no-verify-base") { Description = Strings.Cli_Opt_IndexNoVerifyBase };
        var importAllowInsecureHttp = new Option<bool>("--allow-insecure-http") { Description = Strings.Cli_Opt_IndexAllowInsecureHttp };
        import.Add(importSource);
        import.Add(importDb);
        import.Add(importMode);
        import.Add(importNoMerge);
        import.Add(importNoVerify);
        import.Add(importAllowInsecureHttp);
        import.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "index import",
            (ctx, o, token) => new LimIndexRunner(ctx).ImportAsync(
                pr.GetValue(importSource),
                pr.GetValue(importDb),
                pr.GetValue(importMode),
                pr.GetValue(importNoMerge),
                pr.GetValue(importNoVerify),
                pr.GetValue(importAllowInsecureHttp),
                token), ct));

        var sources = new Command("sources", Strings.Cli_Cmd_Index_Sources);
        var sourcesId = new Argument<string>("entry-id") { Description = Strings.Cli_Arg_IndexEntryId };
        var sourcesDb = new Option<string?>("--db") { Description = Strings.Cli_Opt_IndexDb };
        sources.Add(sourcesId);
        sources.Add(sourcesDb);
        sources.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "index sources",
            (ctx, o, token) => new LimIndexRunner(ctx).SourcesAsync(
                pr.GetValue(sourcesId) ?? "",
                pr.GetValue(sourcesDb),
                o.Compat,
                token), ct));

        index.Add(search);
        index.Add(sources);
        index.Add(download);
        index.Add(import);
        return index;
    }

    private static Command BuildAfcCommand(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var afc = new Command("afc", Strings.Cli_Cmd_Afc);

        var lsPathArg = new Argument<string?>("remote-path") { Description = Strings.Cli_Arg_RemotePath, Arity = ArgumentArity.ZeroOrOne };
        var lsModeOpt = new Option<string?>("--mode") { Description = Strings.Cli_Opt_AfcMode };
        var lsBundleOpt = new Option<string?>("--bundle") { Description = Strings.Cli_Opt_AfcBundle };
        var ls = new Command("ls", Strings.Cli_Cmd_Afc_Ls);
        ls.Add(lsPathArg);
        ls.Add(lsModeOpt);
        ls.Add(lsBundleOpt);
        ls.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "afc ls",
            (ctx, o, token) => new LimAfcRunner(ctx).ListAsync(
                pr.GetValue(lsPathArg),
                pr.GetValue(lsModeOpt),
                pr.GetValue(lsBundleOpt),
                o.Udid,
                o.Compat,
                token), ct));

        var pullPathArg = new Argument<string>("remote-path") { Description = Strings.Cli_Arg_RemotePath };
        var pullOutArg = new Argument<string>("out-dir") { Description = Strings.Cli_Arg_LocalOutDir };
        var pullModeOpt = new Option<string?>("--mode") { Description = Strings.Cli_Opt_AfcMode };
        var pullBundleOpt = new Option<string?>("--bundle") { Description = Strings.Cli_Opt_AfcBundle };
        var pull = new Command("pull", Strings.Cli_Cmd_Afc_Pull);
        pull.Add(pullPathArg);
        pull.Add(pullOutArg);
        pull.Add(pullModeOpt);
        pull.Add(pullBundleOpt);
        pull.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "afc pull",
            (ctx, o, token) => new LimAfcRunner(ctx).PullAsync(
                pr.GetValue(pullPathArg) ?? "",
                pr.GetValue(pullOutArg) ?? "",
                pr.GetValue(pullModeOpt),
                pr.GetValue(pullBundleOpt),
                o.Udid,
                o.Compat,
                token), ct));

        afc.Add(ls);
        afc.Add(pull);
        return afc;
    }

    private static Command BuildDebRepoCommand(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var repo = new Command("repo", Strings.Cli_Cmd_Deb_Repo);

        var list = new Command("list", Strings.Cli_Cmd_Deb_Repo_List);
        list.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb repo list",
            (ctx, _, token) => new LimDebRunner(ctx).RepoListAsync(token), ct));

        var addNameArg = new Argument<string>("name") { Description = Strings.Cli_Arg_RepoName };
        var addUrlArg = new Argument<string>("url") { Description = Strings.Cli_Arg_RepoUrl };
        var addSuiteOpt = new Option<string?>("--suite") { Description = Strings.Cli_Opt_RepoSuite };
        var addComponentOpt = new Option<string?>("--component") { Description = Strings.Cli_Opt_RepoComponent };
        var addFlatOpt = new Option<bool>("--flat") { Description = Strings.Cli_Opt_RepoFlat };
        var addPriorityOpt = new Option<string?>("--priority") { Description = Strings.Cli_Opt_RepoPriority };
        var add = new Command("add", Strings.Cli_Cmd_Deb_Repo_Add);
        add.Add(addNameArg);
        add.Add(addUrlArg);
        add.Add(addSuiteOpt);
        add.Add(addComponentOpt);
        add.Add(addFlatOpt);
        add.Add(addPriorityOpt);
        add.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb repo add",
            (ctx, _, token) =>
            {
                var rawPriority = pr.GetValue(addPriorityOpt);
                var priority = 0;
                if (!string.IsNullOrWhiteSpace(rawPriority)
                    && !int.TryParse(rawPriority.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out priority))
                {
                    throw new LimCliException(
                        ExitCodes.UsageError,
                        "InvalidArguments",
                        Strings.Format(nameof(Strings.Err_InvalidArguments), rawPriority));
                }

                return new LimDebRunner(ctx).RepoAddAsync(
                    pr.GetValue(addNameArg) ?? "",
                    pr.GetValue(addUrlArg) ?? "",
                    pr.GetValue(addSuiteOpt),
                    pr.GetValue(addComponentOpt),
                    pr.GetValue(addFlatOpt),
                    priority,
                    token);
            }, ct));

        var removeNameArg = new Argument<string>("name") { Description = Strings.Cli_Arg_RepoName };
        var remove = new Command("remove", Strings.Cli_Cmd_Deb_Repo_Remove);
        remove.Add(removeNameArg);
        remove.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb repo remove",
            (ctx, _, token) => new LimDebRunner(ctx).RepoRemoveAsync(pr.GetValue(removeNameArg) ?? "", token), ct));

        var enableNameArg = new Argument<string>("name") { Description = Strings.Cli_Arg_RepoName };
        var enable = new Command("enable", Strings.Cli_Cmd_Deb_Repo_Enable);
        enable.Add(enableNameArg);
        enable.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb repo enable",
            (ctx, _, token) => new LimDebRunner(ctx).RepoSetEnabledAsync(pr.GetValue(enableNameArg) ?? "", true, token), ct));

        var disableNameArg = new Argument<string>("name") { Description = Strings.Cli_Arg_RepoName };
        var disable = new Command("disable", Strings.Cli_Cmd_Deb_Repo_Disable);
        disable.Add(disableNameArg);
        disable.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb repo disable",
            (ctx, _, token) => new LimDebRunner(ctx).RepoSetEnabledAsync(pr.GetValue(disableNameArg) ?? "", false, token), ct));

        repo.Add(list);
        repo.Add(add);
        repo.Add(remove);
        repo.Add(enable);
        repo.Add(disable);
        return repo;
    }

    private static Command BuildHistoryCommand(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var history = new Command("history", Strings.Cli_Cmd_History);

        var listLimitOpt = new Option<string?>("--limit") { Description = Strings.Cli_Opt_HistoryLimit };
        var listCommandOpt = new Option<string?>("--command") { Description = Strings.Cli_Opt_HistoryCommand };
        var listOkOpt = new Option<bool>("--ok") { Description = Strings.Cli_Opt_HistoryOk };
        var listFailedOpt = new Option<bool>("--failed") { Description = Strings.Cli_Opt_HistoryFailed };
        var list = new Command("list", Strings.Cli_Cmd_History_List);
        list.Add(listLimitOpt);
        list.Add(listCommandOpt);
        list.Add(listOkOpt);
        list.Add(listFailedOpt);
        list.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "history list",
            (ctx, _, token) => new LimHistoryRunner(ctx).ListAsync(
                pr.GetValue(listLimitOpt),
                pr.GetValue(listCommandOpt),
                pr.GetValue(listOkOpt),
                pr.GetValue(listFailedOpt),
                token), ct));

        var showIdArg = new Argument<string>("id") { Description = Strings.Cli_Arg_HistoryId };
        var show = new Command("show", Strings.Cli_Cmd_History_Show);
        show.Add(showIdArg);
        show.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "history show",
            (ctx, _, token) => new LimHistoryRunner(ctx).ShowAsync(pr.GetValue(showIdArg) ?? "", token), ct));

        var clear = new Command("clear", Strings.Cli_Cmd_History_Clear);
        clear.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "history clear",
            (ctx, _, token) => new LimHistoryRunner(ctx).ClearAsync(token), ct));

        history.Add(list);
        history.Add(show);
        history.Add(clear);
        return history;
    }

    private static Command BuildGroupCommand(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var group = new Command("group", Strings.Cli_Cmd_Group);

        var list = new Command("list", Strings.Cli_Cmd_Group_List);
        list.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "group list",
            (ctx, _, token) => new LimGroupRunner(ctx).ListAsync(token), ct));

        var showArg = new Argument<string>("name-or-id") { Description = Strings.Cli_Arg_GroupNameOrId };
        var show = new Command("show", Strings.Cli_Cmd_Group_Show);
        show.Add(showArg);
        show.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "group show",
            (ctx, _, token) => new LimGroupRunner(ctx).ShowAsync(pr.GetValue(showArg) ?? "", token), ct));

        var createNameArg = new Argument<string>("name") { Description = Strings.Cli_Arg_GroupName };
        var createNoteOpt = new Option<string?>("--note") { Description = Strings.Cli_Opt_GroupNote };
        var create = new Command("create", Strings.Cli_Cmd_Group_Create);
        create.Add(createNameArg);
        create.Add(createNoteOpt);
        create.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "group create",
            (ctx, _, token) => new LimGroupRunner(ctx).CreateAsync(pr.GetValue(createNameArg) ?? "", pr.GetValue(createNoteOpt), token), ct));

        var deleteArg = new Argument<string>("name-or-id") { Description = Strings.Cli_Arg_GroupNameOrId };
        var delete = new Command("delete", Strings.Cli_Cmd_Group_Delete);
        delete.Add(deleteArg);
        delete.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "group delete",
            (ctx, _, token) => new LimGroupRunner(ctx).DeleteAsync(pr.GetValue(deleteArg) ?? "", token), ct));

        var addGroupArg = new Argument<string>("name-or-id") { Description = Strings.Cli_Arg_GroupNameOrId };
        var addIdsArg = new Argument<string[]>("lib-id") { Description = Strings.Cli_Arg_LibIds, Arity = ArgumentArity.OneOrMore };
        var add = new Command("add", Strings.Cli_Cmd_Group_Add);
        add.Add(addGroupArg);
        add.Add(addIdsArg);
        add.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "group add",
            (ctx, _, token) => new LimGroupRunner(ctx).AddAsync(
                pr.GetValue(addGroupArg) ?? "",
                pr.GetValue(addIdsArg) ?? Array.Empty<string>(),
                token), ct));

        var removeGroupArg = new Argument<string>("name-or-id") { Description = Strings.Cli_Arg_GroupNameOrId };
        var removeItemsArg = new Argument<string[]>("item-or-lib-id") { Description = Strings.Cli_Arg_GroupRemoveItems, Arity = ArgumentArity.OneOrMore };
        var remove = new Command("remove", Strings.Cli_Cmd_Group_Remove);
        remove.Add(removeGroupArg);
        remove.Add(removeItemsArg);
        remove.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "group remove",
            (ctx, _, token) => new LimGroupRunner(ctx).RemoveAsync(
                pr.GetValue(removeGroupArg) ?? "",
                pr.GetValue(removeItemsArg) ?? Array.Empty<string>(),
                token), ct));

        var exportNameArg = new Argument<string>("name") { Description = Strings.Cli_Arg_GroupName };
        var exportNoteOpt = new Option<string?>("--note") { Description = Strings.Cli_Opt_GroupNote };
        var exportReplaceOpt = new Option<bool>("--replace") { Description = Strings.Cli_Opt_GroupReplace };
        var exportFromDevice = new Command("export-from-device", Strings.Cli_Cmd_Group_ExportFromDevice);
        exportFromDevice.Add(exportNameArg);
        exportFromDevice.Add(exportNoteOpt);
        exportFromDevice.Add(exportReplaceOpt);
        exportFromDevice.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "group export-from-device",
            (ctx, o, token) => new LimGroupRunner(ctx).ExportFromDeviceAsync(
                pr.GetValue(exportNameArg) ?? "",
                pr.GetValue(exportNoteOpt),
                pr.GetValue(exportReplaceOpt),
                o.Udid,
                o.Compat,
                token), ct));

        var installArg = new Argument<string>("name-or-id") { Description = Strings.Cli_Arg_GroupNameOrId };
        var installContinueOpt = new Option<bool>("--continue-on-error") { Description = Strings.Cli_Opt_ContinueOnError };
        var installStateOpt = new Option<string?>("--state-file") { Description = Strings.Cli_Opt_StateFile };
        var install = new Command("install", Strings.Cli_Cmd_Group_Install);
        install.Add(installArg);
        install.Add(installContinueOpt);
        install.Add(installStateOpt);
        install.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "group install",
            (ctx, o, token) => new LimGroupRunner(ctx).InstallAsync(
                pr.GetValue(installArg) ?? "",
                o.Udid,
                o.Compat,
                pr.GetValue(installContinueOpt),
                pr.GetValue(installStateOpt),
                token), ct));

        group.Add(list);
        group.Add(show);
        group.Add(create);
        group.Add(delete);
        group.Add(add);
        group.Add(remove);
        group.Add(exportFromDevice);
        group.Add(install);
        return group;
    }

    private static Command BuildLibAppleIdCommand(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var appleId = new Command("appleid", Strings.Cli_Cmd_Lib_AppleId);

        var revealOpt = new Option<bool>("--reveal") { Description = Strings.Cli_Opt_AppleIdReveal };
        var list = new Command("list", Strings.Cli_Cmd_Lib_AppleId_List);
        list.Add(revealOpt);
        list.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib appleid list",
            (ctx, _, token) => new LimLibMaintenanceRunner(ctx).AppleIdListAsync(pr.GetValue(revealOpt), token), ct));

        var addArg = new Argument<string>("apple-id") { Description = Strings.Cli_Arg_AppleId };
        var add = new Command("add", Strings.Cli_Cmd_Lib_AppleId_Add);
        add.Add(addArg);
        add.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib appleid add",
            (ctx, _, token) => new LimLibMaintenanceRunner(ctx).AppleIdAddAsync(pr.GetValue(addArg) ?? "", token), ct));

        var removeArg = new Argument<string>("apple-id") { Description = Strings.Cli_Arg_AppleId };
        var remove = new Command("remove", Strings.Cli_Cmd_Lib_AppleId_Remove);
        remove.Add(removeArg);
        remove.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib appleid remove",
            (ctx, _, token) => new LimLibMaintenanceRunner(ctx).AppleIdRemoveAsync(pr.GetValue(removeArg) ?? "", token), ct));

        var clear = new Command("clear", Strings.Cli_Cmd_Lib_AppleId_Clear);
        clear.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "lib appleid clear",
            (ctx, _, token) => new LimLibMaintenanceRunner(ctx).AppleIdClearAsync(token), ct));

        appleId.Add(list);
        appleId.Add(add);
        appleId.Add(remove);
        appleId.Add(clear);
        return appleId;
    }

    private static Command BuildDebInstalledCommand(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var hostOpt = new Option<string?>("--host") { Description = Strings.Cli_Opt_Host };
        var portOpt = new Option<string?>("--port") { Description = Strings.Cli_Opt_Port };
        var userOpt = new Option<string?>("--user") { Description = Strings.Cli_Opt_User };
        var passOpt = new Option<string?>("--password") { Description = Strings.Cli_Opt_Password };
        var installed = new Command("installed", Strings.Cli_Cmd_Deb_Installed);
        installed.Add(hostOpt);
        installed.Add(portOpt);
        installed.Add(userOpt);
        installed.Add(passOpt);
        installed.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb installed",
            (ctx, o, token) => new LimDebRunner(ctx).InstalledAsync(
                o.Udid,
                pr.GetValue(hostOpt),
                pr.GetValue(portOpt),
                pr.GetValue(userOpt),
                pr.GetValue(passOpt),
                token,
                o.Compat), ct));
        return installed;
    }

    private static Command BuildDebGroupCommand(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var group = new Command("group", Strings.Cli_Cmd_Deb_Group);
        group.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb group list",
            (ctx, _, token) => new LimDebRunner(ctx).GroupListAsync(token), ct));

        var list = new Command("list", Strings.Cli_Cmd_Deb_Group_List);
        list.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb group list",
            (ctx, _, token) => new LimDebRunner(ctx).GroupListAsync(token), ct));

        var showArg = new Argument<string>("name") { Description = Strings.Cli_Arg_GroupName };
        var show = new Command("show", Strings.Cli_Cmd_Deb_Group_Show);
        show.Add(showArg);
        show.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb group show",
            (ctx, _, token) => new LimDebRunner(ctx).GroupShowAsync(pr.GetValue(showArg) ?? "", token), ct));

        var createArg = new Argument<string>("name") { Description = Strings.Cli_Arg_GroupName };
        var create = new Command("create", Strings.Cli_Cmd_Deb_Group_Create);
        create.Add(createArg);
        create.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb group create",
            (ctx, _, token) => new LimDebRunner(ctx).GroupCreateAsync(pr.GetValue(createArg) ?? "", token), ct));

        var deleteArg = new Argument<string>("name") { Description = Strings.Cli_Arg_GroupName };
        var delete = new Command("delete", Strings.Cli_Cmd_Deb_Group_Delete);
        delete.Add(deleteArg);
        delete.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb group delete",
            (ctx, _, token) => new LimDebRunner(ctx).GroupDeleteAsync(pr.GetValue(deleteArg) ?? "", token), ct));

        var addNameArg = new Argument<string>("name") { Description = Strings.Cli_Arg_GroupName };
        var addPkgsArg = new Argument<string[]>("pkg") { Description = Strings.Cli_Arg_DebPackages, Arity = ArgumentArity.OneOrMore };
        var add = new Command("add", Strings.Cli_Cmd_Deb_Group_Add);
        add.Add(addNameArg);
        add.Add(addPkgsArg);
        add.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb group add",
            (ctx, _, token) => new LimDebRunner(ctx).GroupAddAsync(
                pr.GetValue(addNameArg) ?? "",
                pr.GetValue(addPkgsArg) ?? Array.Empty<string>(),
                token), ct));

        var removeNameArg = new Argument<string>("name") { Description = Strings.Cli_Arg_GroupName };
        var removePkgsArg = new Argument<string[]>("pkg") { Description = Strings.Cli_Arg_DebPackages, Arity = ArgumentArity.OneOrMore };
        var remove = new Command("remove", Strings.Cli_Cmd_Deb_Group_Remove);
        remove.Add(removeNameArg);
        remove.Add(removePkgsArg);
        remove.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb group remove",
            (ctx, _, token) => new LimDebRunner(ctx).GroupRemoveAsync(
                pr.GetValue(removeNameArg) ?? "",
                pr.GetValue(removePkgsArg) ?? Array.Empty<string>(),
                token), ct));

        group.Add(list);
        group.Add(show);
        group.Add(create);
        group.Add(delete);
        group.Add(add);
        group.Add(remove);
        return group;
    }

    private static Command BuildDebCleanCacheCommand(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var clean = new Command("clean-cache", Strings.Cli_Cmd_Deb_CleanCache);
        clean.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb clean-cache",
            (ctx, _, token) => new LimDebRunner(ctx).CleanCacheAsync(token), ct));
        return clean;
    }

    private static Command BuildDebExportAutoInstallCommand(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts)
    {
        var itemsArg = new Argument<string[]>("pkg-or-group") { Description = Strings.Cli_Arg_DebExportItems, Arity = ArgumentArity.OneOrMore };
        var outOpt = new Option<string?>("--out") { Description = Strings.Cli_Opt_DebOut };
        var targetOpt = new Option<string?>("--target") { Description = Strings.Cli_Opt_DebTarget };
        var iosOpt = new Option<string?>("--ios") { Description = Strings.Cli_Opt_DebIos };
        var archOpt = new Option<string?>("--arch") { Description = Strings.Cli_Opt_DebArch };
        var cmd = new Command("export-autoinstall", Strings.Cli_Cmd_Deb_ExportAutoInstall);
        cmd.Add(itemsArg);
        cmd.Add(outOpt);
        cmd.Add(targetOpt);
        cmd.Add(iosOpt);
        cmd.Add(archOpt);
        cmd.SetAction((pr, ct) => ExecuteAsync(host, outWriter, errWriter, pre, opts, pr, "deb export-autoinstall",
            (ctx, o, token) => new LimDebRunner(ctx).ExportAutoInstallAsync(
                pr.GetValue(itemsArg),
                pr.GetValue(outOpt),
                o.Udid,
                pr.GetValue(targetOpt),
                pr.GetValue(iosOpt),
                pr.GetValue(archOpt),
                token,
                o.Compat), ct));
        return cmd;
    }

    private static async Task<int> ExecuteAsync(
        LimHostOptions host,
        TextWriter outWriter,
        TextWriter errWriter,
        LimPreParse pre,
        LimOptionSet opts,
        ParseResult pr,
        string commandName,
        Func<ILimContext, LimCallOptions, CancellationToken, Task<LimResult>> invoke,
        CancellationToken ct)
    {
        var callOptions = BuildCallOptions(pr, pre, opts);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var recordedExitCode = ExitCodes.GeneralError;
        var recordedOk = false;
        string? recordedErrorType = null;
        string? recordedMessage = null;
        string? historyPath = null;
        try
        {
            if (!string.IsNullOrWhiteSpace(callOptions.Compat) && !CompatSupportedCommands.Contains(commandName))
            {
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "CompatNotSupported",
                    Strings.Format(nameof(Strings.Err_CompatNotSupported), commandName));
            }

            if (!host.SkipEnvironmentSetup)
                (host.PrepareEnvironment ?? LimStartup.Prepare)(callOptions.DataDir);

            using var ctx = new LimContext(host, callOptions, outWriter, errWriter);
            if (LimHistoryStore.ShouldRecord(commandName) && !callOptions.DryRun)
                historyPath = LimHistoryStore.ResolveHistoryPath(ctx);

            var result = await invoke(ctx, callOptions, ct).ConfigureAwait(false);
            if (callOptions.Json)
                await outWriter.WriteLineAsync(LimJson.Success(commandName, result.Data)).ConfigureAwait(false);
            recordedOk = true;
            recordedExitCode = ExitCodes.Ok;
            return ExitCodes.Ok;
        }
        catch (LimCliException ex)
        {
            recordedExitCode = ex.Code;
            recordedErrorType = ex.ErrorType;
            recordedMessage = ex.Message;
            WriteFailure(outWriter, errWriter, callOptions.Json, commandName, ex.Code, ex.ErrorType, ex.Message, ex.Payload);
            return ex.Code;
        }
        catch (OperationCanceledException)
        {
            recordedExitCode = ExitCodes.Cancelled;
            recordedErrorType = "Cancelled";
            recordedMessage = Strings.Err_Cancelled;
            WriteFailure(outWriter, errWriter, callOptions.Json, commandName, ExitCodes.Cancelled, "Cancelled", Strings.Err_Cancelled);
            return ExitCodes.Cancelled;
        }
        catch (Exception ex)
        {
            recordedExitCode = ExitCodes.GeneralError;
            recordedErrorType = "Unexpected";
            recordedMessage = Strings.Format(nameof(Strings.Err_Unexpected), ex.Message);
            WriteFailure(outWriter, errWriter, callOptions.Json, commandName, ExitCodes.GeneralError, "Unexpected", recordedMessage);
            return ExitCodes.GeneralError;
        }
        finally
        {
            sw.Stop();
            if (historyPath is not null && !callOptions.DryRun)
            {
                var rawTokens = pr.Tokens.Select(t => t.Value).ToArray();
                var entry = LimHistoryStore.CreateEntry(
                    commandName,
                    callOptions.Udid,
                    rawTokens,
                    recordedOk,
                    recordedExitCode,
                    sw.ElapsedMilliseconds,
                    recordedErrorType,
                    recordedMessage);
                LimHistoryStore.Append(historyPath, entry);
            }
        }
    }

    private static string FormatParseError(string rawMessage, string commandPath)
    {
        var localized = rawMessage;
        if (string.Equals(rawMessage, "Required command was not provided.", StringComparison.Ordinal))
            localized = Strings.Err_ParseRequiredCommand;
        else if (rawMessage.StartsWith("Required argument missing for command:", StringComparison.Ordinal))
            localized = Strings.Format(nameof(Strings.Err_ParseMissingArgument), rawMessage["Required argument missing for command:".Length..].Trim().Trim('\'', '.'));
        else if (rawMessage.StartsWith("Unrecognized command or argument ", StringComparison.Ordinal))
            localized = Strings.Format(nameof(Strings.Err_ParseUnrecognizedToken), rawMessage["Unrecognized command or argument ".Length..].Trim().Trim('\'', '.'));

        var prefix = commandPath.Length > 0 ? commandPath + " " : "";
        return Strings.Format(nameof(Strings.Err_InvalidArguments), localized)
               + " "
               + Strings.Format(nameof(Strings.Err_ParseHint), prefix);
    }

    private static LimCallOptions BuildCallOptions(ParseResult pr, LimPreParse pre, LimOptionSet opts)
    {
        return new LimCallOptions
        {
            Json = pre.Json || SafeGetBool(pr, opts.Json),
            Quiet = pre.Quiet || SafeGetBool(pr, opts.Quiet),
            DryRun = pre.DryRun || SafeGetBool(pr, opts.DryRun),
            Udid = SafeGetString(pr, opts.Udid),
            Compat = SafeGetString(pr, opts.Compat) ?? pre.Compat,
            DataDir = string.IsNullOrWhiteSpace(pre.DataDir) ? SafeGetString(pr, opts.DataDir) : pre.DataDir,
        };
    }

    private static bool SafeGetBool(ParseResult pr, Option<bool> option)
    {
        try
        {
            return pr.GetValue(option);
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    private static string? SafeGetString(ParseResult pr, Option<string?> option)
    {
        try
        {
            return pr.GetValue(option);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static void WriteFailure(
        TextWriter outWriter,
        TextWriter errWriter,
        bool json,
        string command,
        int code,
        string type,
        string message,
        object? data = null)
    {
        if (json)
        {
            outWriter.WriteLine(LimJson.Failure(command, code, type, message, data));
        }
        else
        {
            errWriter.WriteLine(Strings.Format(nameof(Strings.Out_ErrorFormat), message));
        }
    }

    /// <summary>从最内层 CommandResult 沿父链得到 "device list" 形式的命令路径（跳过根命令名）。</summary>
    private static string ComputeCommandPath(ParseResult pr, RootCommand root)
    {
        var parts = new List<string>();
        SymbolResult? current = pr.CommandResult;
        while (current is CommandResult cr)
        {
            parts.Add(cr.Command.Name);
            current = cr.Parent;
        }

        parts.Reverse();
        if (parts.Count > 0 && string.Equals(parts[0], root.Name, StringComparison.OrdinalIgnoreCase))
            parts.RemoveAt(0);
        return string.Join(" ", parts);
    }
}
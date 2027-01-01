using System.Globalization;
using System.IO;
using System.Text;
using DevicePowerService = IdeviceShared.DevicePowerService;
using DeviceToolTimeouts = IdeviceShared.DeviceToolTimeouts;
using IdeviceGui;
using IdeviceGui.Core;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Diagnostics;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Parsing;
using IdeviceGui.Services.Scanning;
using IdeviceGui.Services.Security;
using IdeviceGui.ViewModels.Library;
using LimCli.Resources;
using MachOCryptInfo = IdeviceShared.MachOCryptInfo;
using ProcessRunOptions = IdeviceShared.ProcessRunOptions;
using ProcessRunResult = IdeviceShared.ProcessRunResult;

namespace LimCli.Cli;

/// <summary>单条命令的执行结果（JSON 模式下 data 进入信封；人类模式已在执行中直接写出）。</summary>
internal sealed record LimResult(string Command, object? Data)
{
    public static LimResult Ok(string command, object? data = null) => new(command, data);
}

/// <summary>
/// Phase 2A 全部子命令的逻辑实现（docs/21 §5.1）。只依赖 <see cref="ILimContext"/>，
/// 业务规则全部调用 IdeviceGui.Core（零漂移）。
/// </summary>
internal sealed class LimCommandRunner
{
    private static readonly string[] AllowedTools =
    {
        "ideviceinstaller",
        "idevice_id",
        "ideviceinfo",
        "idevicediagnostics",
        "aria2c",
    };

    private static readonly TimeSpan WaitPollInterval = TimeSpan.FromMilliseconds(500);

    private readonly ILimContext _ctx;
    private readonly object _outputGate = new();

    public LimCommandRunner(ILimContext ctx) => _ctx = ctx;

    // ── device ──────────────────────────────────────────────────────────────

    public async Task<LimResult> DeviceListAsync(CancellationToken ct)
    {
        const string cmd = "device list";
        var udids = await _ctx.Cli.ListUdidsAsync(ct).ConfigureAwait(false);
        var entries = new List<DeviceListEntry>(udids.Count);
        foreach (var udid in udids)
        {
            ct.ThrowIfCancellationRequested();
            var probe = await _ctx.Cli.ProbeKnownPresentAsync(udid, ct).ConfigureAwait(false);
            var usage = probe.Present ? await _ctx.Cli.QueryDiskUsageAsync(udid, ct).ConfigureAwait(false) : DiskUsage.Unknown;
            var info = CreateDeviceInfo(udid, probe, usage);
            var model = DeviceScreen.ModelLabel(info.HardwareModel, info.Product, info.Name);
            entries.Add(new DeviceListEntry(
                udid,
                probe.Present,
                info.Name,
                model,
                info.Product,
                info.Version,
                info.Build,
                info.CpuArch,
                info.ColorText,
                info.Ecid,
                info.EcidHex,
                info.Serial,
                info.ModelNumber,
                info.HardwareModel,
                usage.Ok ? usage.FreeBytes : null,
                usage.Ok ? usage.TotalBytes : null,
                probe.IsUnsupportedLegacyProtocol));
        }

        var data = new DeviceListData(entries);
        if (!_ctx.Json)
        {
            if (entries.Count == 0)
            {
                if (!_ctx.Quiet) _ctx.Out.WriteLine(Strings.Out_NoDevices);
            }
            else
            {
                foreach (var e in entries)
                {
                    var spaceText = e.FreeBytes is { } free && e.TotalBytes is { } total
                        ? Strings.Format(nameof(Strings.Lbl_SpaceValue), QueueService.FormatBytes(free), QueueService.FormatBytes(total))
                        : "";
                    var versionPart = FormatDeviceVersionSummary(e.ProductVersion, e.Build);
                    var tailPart = string.IsNullOrEmpty(spaceText) ? "" : $"  {spaceText}";
                    var line = Strings.Format(
                        nameof(Strings.Out_DeviceLine), e.ShortUdid, e.Name, e.Model, versionPart, tailPart);
                    if (e.UnsupportedLegacyProtocol)
                        line += $"  [{Strings.Lbl_UnsupportedLegacy}]";
                    _ctx.Out.WriteLine(line);
                }

                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_DevicesCount), entries.Count));
            }
        }

        return LimResult.Ok(cmd, data);
    }

    public async Task<LimResult> DeviceInfoAsync(string? udidArg, string? compatArg, CancellationToken ct)
    {
        const string cmd = "device info";
        EnsureCompatNotPassed(cmd, compatArg);
        var target = await ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false).ConfigureAwait(false);
        var udid = await ResolveSingleDeviceAsync(target, ct, allowCompatHint: false).ConfigureAwait(false);
        var probe = await _ctx.Cli.ProbeAsync(udid, ct).ConfigureAwait(false);
        if (!probe.Present)
        {
            ThrowIfUnsupportedLegacy(probe, udid);
            throw new LimCliException(ExitCodes.DeviceError, "DeviceNotFound", Strings.Format(nameof(Strings.Err_DeviceNotFound), udid));
        }

        var usage = await _ctx.Cli.QueryDiskUsageAsync(udid, ct).ConfigureAwait(false);
        var battery = await _ctx.Cli.ReadBatteryUsageAsync(udid, ct).ConfigureAwait(false);
        var health = await _ctx.Cli.ReadBatteryHealthAsync(udid, ct).ConfigureAwait(false);
        var spec = await _ctx.Cli.ReadBatterySpecAsync(udid, ct).ConfigureAwait(false);

        var info = CreateDeviceInfo(udid, probe, usage, battery, health, spec);
        var model = DeviceScreen.ModelLabel(info.HardwareModel, info.Product, info.Name);
        var data = new DeviceInfoData(
            udid,
            probe.Present,
            info.StatusText,
            info.Name,
            model,
            info.Product,
            info.Version,
            info.Build,
            info.CpuArch,
            info.ColorText,
            info.Ecid,
            info.EcidHex,
            info.Serial,
            info.ModelNumber,
            info.HardwareModel,
            usage.Ok ? usage.FreeBytes : null,
            usage.Ok ? usage.TotalBytes : null,
            battery.Percent,
            battery.Charging,
            battery.FullyCharged,
            health.Ratio is { } ratio ? Math.Round(ratio * 100, 1) : null,
            health.Unreliable,
            health.DesignMah,
            health.FullChargeMah,
            health.CycleCount,
            spec.Manufacturer,
            spec.Serial,
            spec.TemperatureC,
            spec.VoltageV);

        if (!_ctx.Json)
        {
            WriteField(Strings.Lbl_Udid, info.Udid);
            WriteField(Strings.Lbl_Status, info.StatusText);
            WriteField(Strings.Lbl_Name, info.Name);
            WriteField(Strings.Lbl_Model, model);
            WriteField(Strings.Lbl_ProductType, info.Product);
            WriteField(Strings.Lbl_IosVersion, info.Version);
            WriteField(Strings.Lbl_Build, info.Build);
            WriteField(Strings.Lbl_CpuArch, info.CpuArch);
            WriteField(Strings.Lbl_Color, info.ColorText);
            WriteField(Strings.Lbl_Ecid, info.EcidHex.Length > 0 ? info.EcidHex : info.Ecid);
            WriteField(Strings.Lbl_Serial, info.Serial);
            WriteField(Strings.Lbl_ModelNumber, info.ModelNumber);
            WriteField(Strings.Lbl_HardwareModel, info.HardwareModel);
            WriteField(Strings.Lbl_Space, info.SpaceText);
            WriteField(Strings.Lbl_Battery, battery.HasValue ? battery.Display : "—");
            WriteField(Strings.Lbl_BatteryHealth, health.HasValue ? health.Display : "—");
            WriteField(Strings.Lbl_BatterySpec, spec.HasValue
                ? string.Join(" · ", new[]
                {
                    spec.Manufacturer.Length > 0 ? spec.Manufacturer : "—",
                    spec.Serial.Length > 0 ? spec.Serial : "—",
                    spec.TemperatureDisplay,
                    spec.VoltageDisplay,
                })
                : "—");
        }

        return LimResult.Ok(cmd, data);
    }

    public async Task<LimResult> DeviceWaitAsync(string? udidArg, string? timeoutRaw, CancellationToken ct)
    {
        const string cmd = "device wait";
        var timeoutSeconds = ParseBoundedInt(timeoutRaw, 60, 1, int.MaxValue, "InvalidOptionValue", nameof(Strings.Err_InvalidTimeoutPositive));

        string? udid = null;
        if (!string.IsNullOrWhiteSpace(udidArg))
        {
            var trimmed = udidArg.Trim();
            if (IsUdidShorthand(trimmed))
            {
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "InvalidUdid",
                    Strings.Format(nameof(Strings.Err_InvalidUdid), trimmed));
            }

            udid = ValidateExplicitUdid(trimmed);
        }

        if (!_ctx.Json && !_ctx.Quiet)
        {
            _ctx.Out.WriteLine(udid is null
                ? Strings.Format(nameof(Strings.Out_WaitingAnyDevice), timeoutSeconds)
                : Strings.Format(nameof(Strings.Out_WaitingDevice), udid, timeoutSeconds));
        }

        var started = _ctx.UtcNow;
        var deadline = started + TimeSpan.FromSeconds(timeoutSeconds);
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var online = await _ctx.Cli.ListUdidsAsync(ct).ConfigureAwait(false);
            var hit = udid is null
                ? online.FirstOrDefault()
                : online.FirstOrDefault(u => string.Equals(u, udid, StringComparison.OrdinalIgnoreCase));

            if (hit is not null)
            {
                var waited = Math.Round(Math.Max(0, (_ctx.UtcNow - started).TotalSeconds), 3);
                var data = new DeviceWaitData(true, hit, online.ToList(), waited);
                if (!_ctx.Json && !_ctx.Quiet)
                {
                    _ctx.Out.WriteLine(strings_online(udid, hit));
                }

                return LimResult.Ok(cmd, data);
            }

            var remaining = deadline - _ctx.UtcNow;
            if (remaining <= TimeSpan.Zero)
                throw new LimCliException(ExitCodes.ExternalFailure, "Timeout", Strings.Format(nameof(Strings.Err_Timeout), timeoutSeconds));

            await _ctx.DelayAsync(remaining < WaitPollInterval ? remaining : WaitPollInterval, ct).ConfigureAwait(false);
        }

        static string strings_online(string? wanted, string hit)
            => wanted is null
                ? Strings.Format(nameof(Strings.Out_AnyDeviceOnline), hit)
                : Strings.Format(nameof(Strings.Out_DeviceOnline), hit);
    }

    public async Task<LimResult> DeviceRebootAsync(string? udidArg, string? compatArg, CancellationToken ct)
    {
        const string cmd = "device reboot";
        EnsureCompatNotPassed(cmd, compatArg);
        var target = await ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false).ConfigureAwait(false);
        var udid = await ResolveSingleDeviceAsync(target, ct, allowCompatHint: false).ConfigureAwait(false);
        await VerifyDeviceIdentityAsync(udid, ct).ConfigureAwait(false);

        if (_ctx.DryRun)
        {
            return CreateDryRun(
                _ctx,
                cmd,
                udid,
                new[] { "verify-identity", "reboot" },
                new Dictionary<string, object?> { ["action"] = "reboot" });
        }

        if (_ctx.DevicePowerRunner is { } powerRunner)
        {
            var powerResult = await powerRunner("reboot", udid, null, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!powerResult.Ok)
            {
                throw new LimCliException(
                    ExitCodes.ExternalFailure,
                    "RebootFailed",
                    Strings.Format(nameof(Strings.Err_RebootFailed), powerResult.Message));
            }
        }
        else if (_ctx.Processes is not SystemProcessExecutor)
        {
            // 兼容既有基于 fake IProcessExecutor 的单元测试路径
            var exe = ResolveRequiredTool("idevicediagnostics");
            var result = await _ctx.Processes.RunAsync(new ProcessRunOptions
            {
                FileName = exe,
                Arguments = new[] { "-u", udid, "restart" },
                WorkingDirectory = _ctx.ToolkitDirectory,
                IdleTimeout = DeviceToolTimeouts.DeviceRestartNoOutputTimeout,
                TotalTimeout = DeviceToolTimeouts.DeviceRestartTotalTimeout,
            }, ct).ConfigureAwait(false);

            if (result.Canceled) throw new OperationCanceledException(ct);
            if (!result.Succeeded)
            {
                throw new LimCliException(
                    ExitCodes.ExternalFailure,
                    "RebootFailed",
                    Strings.Format(nameof(Strings.Err_RebootFailed), DescribeProcessFailure(result)),
                    DescribeFailureException(result));
            }
        }
        else
        {
            var powerResult = await DevicePowerService.RestartAsync(_ctx.ToolkitDirectory, udid, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (!powerResult.Ok)
            {
                var toolMissing = !File.Exists(Path.Combine(_ctx.ToolkitDirectory, "idevicediagnostics.exe"));
                throw new LimCliException(
                    ExitCodes.ExternalFailure,
                    toolMissing ? "ToolNotFound" : "RebootFailed",
                    toolMissing
                        ? Strings.Format(nameof(Strings.Err_ToolNotFound), "idevicediagnostics.exe")
                        : Strings.Format(nameof(Strings.Err_RebootFailed), powerResult.Message));
            }
        }

        var data = new DeviceRebootData(udid, true);
        if (!_ctx.Json && !_ctx.Quiet) _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_RebootOk), udid));
        return LimResult.Ok(cmd, data);
    }

    public async Task<LimResult> DeviceStagingCleanAsync(string? udidArg, string? compatArg, CancellationToken ct)
    {
        const string cmd = "device staging-clean";
        EnsureCompatNotPassed(cmd, compatArg);
        var target = await ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false).ConfigureAwait(false);
        var udid = await ResolveSingleDeviceAsync(target, ct, allowCompatHint: false).ConfigureAwait(false);
        await VerifyDeviceIdentityAsync(udid, ct).ConfigureAwait(false);

        if (_ctx.DryRun)
        {
            return CreateDryRun(
                _ctx,
                cmd,
                udid,
                new[] { "verify-identity", "clean-public-staging" },
                new Dictionary<string, object?> { ["targetPath"] = "/PublicStaging" });
        }

        AfcCleanOutcome outcome;
        try
        {
            outcome = await _ctx.Afc.CleanStagingAsync(udid, CreateLogProgress(), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "StagingCleanFailed",
                Strings.Format(nameof(Strings.Err_StagingCleanFailed), ex.Message),
                ex);
        }

        if (outcome.Warning is not null)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "StagingCleanFailed",
                Strings.Format(nameof(Strings.Err_StagingCleanFailed), outcome.Warning));
        }

        if (outcome.DeviceUnreachable)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "StagingCleanFailed",
                Strings.Format(nameof(Strings.Err_StagingCleanFailed), Strings.ErrDetail_DeviceUnreachable));
        }

        if (outcome.TimedOut)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "StagingCleanFailed",
                Strings.Format(nameof(Strings.Err_StagingCleanFailed), Strings.ErrDetail_Timeout));
        }

        var data = new DeviceStagingCleanData(udid, outcome.Removed);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_StagingCleaned), outcome.Removed, udid));
        return LimResult.Ok(cmd, data);
    }

    // ── app ─────────────────────────────────────────────────────────────────

    public async Task<LimResult> AppListAsync(
        string? udidArg,
        string? compatArg,
        bool includeSystem,
        CancellationToken ct,
        bool inLibrary = false,
        bool notInLibrary = false,
        bool purchased = false,
        string? sortRaw = null)
    {
        const string cmd = "app list";
        EnsureCompatNotPassed(cmd, compatArg);

        if (inLibrary && notInLibrary)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Err_AppListLibraryFlagsConflict);
        }

        var sortMode = string.IsNullOrWhiteSpace(sortRaw) ? "bundle" : sortRaw.Trim().ToLowerInvariant();
        if (sortMode is not ("name" or "bundle" or "size" or "data-size"))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidOptionValue",
                Strings.Format(nameof(Strings.Err_InvalidArguments), $"--sort '{sortRaw}' (name|bundle|size|data-size)"));
        }

        var target = await ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false).ConfigureAwait(false);
        var udid = await ResolveSingleDeviceAsync(target, ct, allowCompatHint: false).ConfigureAwait(false);
        var probe = await _ctx.Cli.ProbeAsync(udid, ct).ConfigureAwait(false);
        if (!probe.Present)
        {
            ThrowIfUnsupportedLegacy(probe, udid);
            throw new LimCliException(ExitCodes.DeviceError, "DeviceNotFound", Strings.Format(nameof(Strings.Err_DeviceNotFound), udid));
        }

        // 只读加载 AppleIdVault（文件不存在不创建）；--purchased 未配置时清晰报错退出码 4。
        var vault = new AppleIdVault(_ctx.DataDirectory);
        var hasVault = File.Exists(vault.VaultPath);
        if (hasVault) vault.Load();
        if (purchased && !vault.HasMyAppleIds)
            throw new LimCliException(ExitCodes.PreconditionFailed, "AppleIdVaultEmpty", Strings.Err_AppleIdVaultEmpty);

        // 关联 library.db（严禁创建空库！），复用主程序 3 字段精确匹配规则。
        var libraryIndex = LoadLibraryExactMatchIndex();

        var apps = await ListInstalledAsync(udid, includeDiskUsage: true, ct).ConfigureAwait(false);
        var rawEntries = apps
            .Where(a => !string.IsNullOrWhiteSpace(a.BundleId))
            .Where(a => includeSystem || !IsSystemApplication(a))
            .Select(a =>
            {
                var displayName = string.IsNullOrEmpty(a.DisplayName) ? a.BundleId : a.DisplayName;
                var matchVersion = a.VersionKnown ? a.Version : "";
                IReadOnlyList<long>? libIds = null;
                if (libraryIndex is not null)
                {
                    var key = InstalledCheckmarkMatchKey.TryCreate(displayName, a.BundleId, matchVersion);
                    if (key is { } k && libraryIndex.TryGetValue(k, out var matchedIds) && matchedIds.Count > 0)
                        libIds = matchedIds;
                }

                var devMeta = hasVault ? vault.GetDeviceMeta(udid, a.BundleId) : null;
                var purchaserMasked = devMeta?.AppleId is { Length: > 0 } aid ? AppleIdVault.MaskAppleId(aid) : null;
                bool? isPurchased = vault.HasMyAppleIds && devMeta?.AppleId is { Length: > 0 } aid2
                    ? vault.IsMyAppleId(aid2)
                    : null;

                return new AppEntry(
                    a.BundleId,
                    displayName,
                    a.Version,
                    a.VersionKnown,
                    a.ApplicationType,
                    a.AppSizeBytes,
                    a.DataSizeBytes,
                    BundleVersion: null,
                    ContainerPath: null,
                    InLibrary: libIds is not null,
                    LibraryIds: libIds,
                    CryptState: null,
                    PurchaserMasked: purchaserMasked,
                    IsPurchased: isPurchased);
            })
            .Where(e => !inLibrary || e.InLibrary)
            .Where(e => !notInLibrary || !e.InLibrary)
            .Where(e => !purchased || e.IsPurchased == true);

        var sortedEntries = sortMode switch
        {
            "name" => rawEntries.OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ThenBy(e => e.BundleId, StringComparer.OrdinalIgnoreCase),
            "size" => rawEntries.OrderBy(e => e.AppSizeBytes.HasValue ? 0 : 1).ThenByDescending(e => e.AppSizeBytes ?? 0L).ThenBy(e => e.BundleId, StringComparer.OrdinalIgnoreCase),
            "data-size" => rawEntries.OrderBy(e => e.DataSizeBytes.HasValue ? 0 : 1).ThenByDescending(e => e.DataSizeBytes ?? 0L).ThenBy(e => e.BundleId, StringComparer.OrdinalIgnoreCase),
            _ => rawEntries.OrderBy(e => e.BundleId, StringComparer.OrdinalIgnoreCase),
        };

        var entries = sortedEntries.ToList();
        var data = new AppListData(udid, entries.Count, entries);

        if (!_ctx.Json)
        {
            if (entries.Count == 0)
            {
                if (!_ctx.Quiet) _ctx.Out.WriteLine(Strings.Out_AppsEmpty);
            }
            else
            {
                foreach (var app in entries)
                {
                    var libMark = app.InLibrary ? " [lib]" : "";
                    _ctx.Out.WriteLine(Strings.Format(
                        nameof(Strings.Out_AppLine), app.BundleId, app.Name, app.VersionKnown && app.Version.Length > 0 ? app.Version : "?") + libMark);
                }

                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_AppsCount), entries.Count));
            }
        }

        return LimResult.Ok(cmd, data);
    }

    private Dictionary<InstalledCheckmarkMatchKey, List<long>>? LoadLibraryExactMatchIndex()
    {
        var dbPath = Path.Combine(_ctx.DataDirectory, "library.db");
        if (!File.Exists(dbPath))
            return null;

        try
        {
            var db = _ctx.OpenDatabase();
            var rows = PackageStore.LoadAll(db);
            var map = new Dictionary<InstalledCheckmarkMatchKey, List<long>>();
            foreach (var row in rows)
            {
                if (!row.ExistsFlag) continue;
                var key = InstalledCheckmarkMatchKey.TryCreate(row.DisplayName, row.BundleId, row.Version);
                if (key is null) continue;
                if (!map.TryGetValue(key.Value, out var list))
                {
                    list = new List<long>(1);
                    map[key.Value] = list;
                }
                list.Add(row.Id);
            }
            return map;
        }
        catch
        {
            return null;
        }
    }

    public async Task<LimResult> AppInfoAsync(string bundleId, string? udidArg, string? compatArg, CancellationToken ct)
    {
        const string cmd = "app info";
        EnsureCompatNotPassed(cmd, compatArg);
        if (string.IsNullOrWhiteSpace(bundleId))
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "bundle-id"));

        var wanted = bundleId.Trim();
        var target = await ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false).ConfigureAwait(false);
        var udid = await ResolveSingleDeviceAsync(target, ct, allowCompatHint: false).ConfigureAwait(false);
        await VerifyDeviceIdentityAsync(udid, ct, checkBaseline: false).ConfigureAwait(false);

        InstalledAppLocation? xmlLoc = null;
        try
        {
            var xml = await _ctx.Cli.ListInstalledXmlAsync(udid, ct, includeDiskUsage: false).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(xml))
            {
                xmlLoc = AppBackupService.ParseInstalledAppLocations(xml)
                    .FirstOrDefault(a => string.Equals(a.BundleId, wanted, StringComparison.OrdinalIgnoreCase));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            // XML 扩展元数据读取失败时回退到 Readback 快照
        }

        var installedApps = await ListInstalledAsync(udid, includeDiskUsage: true, ct).ConfigureAwait(false);
        var installed = InstalledAppSet.Find(installedApps, wanted);

        if (xmlLoc is null && installed is null)
        {
            throw new LimCliException(
                ExitCodes.PreconditionFailed,
                "AppNotInstalled",
                Strings.Format(nameof(Strings.Err_UninstallNotFound), wanted));
        }

        var libraryMatches = LoadLibraryMatchesSafe(wanted);

        var name = xmlLoc?.DisplayName is { Length: > 0 } locName
            ? locName
            : (installed is { DisplayName.Length: > 0 } instName ? instName.DisplayName : wanted);
        var version = xmlLoc?.ShortVersion is { Length: > 0 } shortVer
            ? shortVer
            : (installed?.Version ?? xmlLoc?.BundleVersion ?? "");
        var appType = xmlLoc?.ApplicationType is { Length: > 0 } locType
            ? locType
            : (installed?.ApplicationType ?? "");
        var appPath = xmlLoc?.AppPath is { Length: > 0 } locAppPath
            ? locAppPath
            : (installed?.AppPath is { Length: > 0 } instAppPath ? instAppPath : null);
        var executable = xmlLoc?.Executable is { Length: > 0 } locExe
            ? locExe
            : (installed?.Executable is { Length: > 0 } instExe ? instExe : null);

        var data = new AppInfoData(
            udid,
            xmlLoc?.BundleId ?? installed!.Value.BundleId,
            name,
            version,
            string.IsNullOrEmpty(xmlLoc?.BundleVersion) ? null : xmlLoc!.BundleVersion,
            appType,
            string.IsNullOrEmpty(xmlLoc?.MinOs) ? null : xmlLoc!.MinOs,
            string.IsNullOrEmpty(xmlLoc?.DeviceFamily) ? null : xmlLoc!.DeviceFamily,
            executable,
            appPath,
            string.IsNullOrEmpty(xmlLoc?.ContainerPath) ? null : xmlLoc!.ContainerPath,
            installed?.AppSizeBytes,
            installed?.DataSizeBytes,
            libraryMatches.Count,
            libraryMatches);

        if (!_ctx.Json)
        {
            WriteField(Strings.Lbl_Udid, data.Udid);
            WriteField(Strings.Lbl_BundleId, data.BundleId);
            WriteField(Strings.Lbl_Name, data.Name);
            WriteField(Strings.Lbl_Version, data.Version);
            if (!string.IsNullOrEmpty(data.BundleVersion)) WriteField(Strings.Lbl_Build, data.BundleVersion!);
            if (!string.IsNullOrEmpty(data.MinOs)) WriteField(Strings.Lbl_MinOs, data.MinOs!);
            if (!string.IsNullOrEmpty(data.DeviceFamily)) WriteField(Strings.Lbl_DeviceFamily, data.DeviceFamily!);
            if (!string.IsNullOrEmpty(data.AppPath)) WriteField(Strings.Lbl_AppDirectory, data.AppPath!);
            if (data.AppSizeBytes is { } appBytes) WriteField(Strings.Lbl_AppSize, QueueService.FormatBytes(appBytes));
        }

        return LimResult.Ok(cmd, data);
    }

    public async Task<LimResult> AppInstallAsync(string? ipaPath, string? libIdRaw, string? udidArg, string? compatArg, CancellationToken ct)
    {
        const string cmd = "app install";
        var hasPath = !string.IsNullOrWhiteSpace(ipaPath);
        var hasLibId = !string.IsNullOrWhiteSpace(libIdRaw);
        if (hasPath == hasLibId)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Err_AppInstallSourceRequired);

        long? parsedLibId = null;
        if (hasLibId && long.TryParse(libIdRaw!.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var tmpId) && tmpId > 0)
            parsedLibId = tmpId;

        var fullPath = hasLibId
            ? ResolveIpaPathFromLibraryId(libIdRaw!)
            : ValidateExistingFile(ipaPath!);
        var target = await ResolveTargetAsync(udidArg, compatArg, ct, allowCompatHint: true).ConfigureAwait(false);
        var udid = await ResolveSingleDeviceAsync(target, ct, allowCompatHint: true).ConfigureAwait(false);

        // ① 身份校验（Fail-Closed：失败立即终止，禁止后续变更操作）
        var probe = await VerifyDeviceIdentityAsync(udid, ct).ConfigureAwait(false);

        // ② IPA 浅解析（回读确认需要 BundleId；兼容预检需要设备族/最低 iOS/架构）
        IpaInfo ipa;
        try
        {
            ipa = IpaReader.Read(fullPath);
        }
        catch (Exception ex)
        {
            throw new LimCliException(ExitCodes.GeneralError, "IpaParseFailed", Strings.Format(nameof(Strings.Err_IpaParseFailed), ex.Message), ex);
        }

        if (ipa.Error is not null || string.IsNullOrWhiteSpace(ipa.BundleId))
        {
            throw new LimCliException(
                ExitCodes.GeneralError,
                "IpaParseFailed",
                Strings.Format(nameof(Strings.Err_IpaParseFailed), ipa.Error ?? Strings.ErrDetail_MissingBundleId));
        }

        // ③ 可选兼容性预检（--compat c|a 或 --udid c|a）：需要设备族/最低 iOS/架构 → 走深解析
        DeepParseResult? deep = null;
        if (target.Compat != CompatFilterMode.Off)
        {
            try
            {
                deep = IpaDeepReader.Read(fullPath);
            }
            catch (Exception ex)
            {
                throw new LimCliException(ExitCodes.GeneralError, "IpaParseFailed",
                    Strings.Format(nameof(Strings.Err_IpaParseFailed), ex.Message), ex);
            }

            if (deep.Error is not null)
            {
                throw new LimCliException(ExitCodes.GeneralError, "IpaParseFailed",
                    Strings.Format(nameof(Strings.Err_IpaParseFailed), deep.Error));
            }

            var compatRow = new CompatRowAdapter
            {
                DeviceFamily = deep.DeviceFamily,
                DeviceFamilyText = DeviceAdaptation.Describe(deep.DeviceFamily, deep.LaunchImageJson, useRetinaText: true),
                MinOs = deep.MinOs,
                Arch = deep.Arch,
                ArchText = ArchTextFormatter.FormatArch(deep.Arch),
            };
            var compat = DeviceCompatContext.Create(target.Compat, probe.ProductType, probe.Version, probe.HardwareModel);
            if (!compat.Pass(compatRow))
            {
                throw new LimCliException(
                    ExitCodes.PreconditionFailed,
                    "Incompatible",
                    Strings.Format(nameof(Strings.Err_Incompatible), $"{ipa.BundleId} / {deep.MinOs} / {deep.Arch}"));
            }
        }

        // ④ 空间预检（不足返回 4）：与队列同一口径（压缩包 + 解压后 + 10 MB 余量），优先复用深解析的 AppSize
        var fileBytes = new FileInfo(fullPath).Length;
        long? appSize = deep?.AppSize > 0
            ? deep.AppSize
            : (ipa.AppSize > 0 ? ipa.AppSize : null);
        var peak = QueueSpaceProjectionCalculator.PeakBytes(fileBytes, appSize);
        var usage = await _ctx.Cli.QueryDiskUsageAsync(udid, ct).ConfigureAwait(false);
        if (usage.Ok && !QueueSpaceProjectionCalculator.TryReserve(usage.FreeBytes, queuedInstallBytes: 0, peak, out var required))
        {
            throw new LimCliException(
                ExitCodes.PreconditionFailed,
                "SpaceInsufficient",
                Strings.Format(
                    nameof(Strings.Err_SpaceInsufficient),
                    QueueService.FormatBytes(required),
                    QueueService.FormatBytes(usage.FreeBytes),
                    QueueService.FormatBytes(QueueSpaceProjectionCalculator.MarginBytes)));
        }

        if (_ctx.DryRun)
        {
            var actions = new List<string> { "verify-identity", "parse-ipa" };
            if (target.Compat != CompatFilterMode.Off) actions.Add("check-compat");
            actions.Add("check-space");
            actions.Add("install-ipa");
            actions.Add("readback-confirm");
            return CreateDryRun(
                _ctx,
                cmd,
                udid,
                actions,
                new Dictionary<string, object?>
                {
                    ["path"] = fullPath,
                    ["libId"] = parsedLibId,
                    ["bundleId"] = ipa.BundleId,
                    ["version"] = ipa.Version,
                    ["displayName"] = ipa.Name,
                    ["fileBytes"] = fileBytes,
                    ["requiredBytes"] = peak,
                    ["freeBytes"] = usage.Ok ? usage.FreeBytes : (long?)null,
                    ["compatMode"] = target.Compat.ToString(),
                });
        }

        // ⑤ 安装
        InstallOutcome outcome;
        try
        {
            outcome = await _ctx.Cli.InstallAsync(udid, fullPath, CreateLogProgress(), null, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "InstallFailed", Strings.Format(nameof(Strings.Err_InstallFailed), ex.Message), ex);
        }

        if (outcome.TimedOut)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "InstallFailed",
                Strings.Format(nameof(Strings.Err_InstallFailed), Strings.ErrDetail_Timeout));
        }

        if (outcome.ExitCode != 0 || outcome.HasErrorLine)
        {
            var detail = !string.IsNullOrWhiteSpace(outcome.FirstError)
                ? outcome.FirstError!
                : Strings.Format(nameof(Strings.ErrDetail_ExitCodeFormat), outcome.ExitCode);
            throw new LimCliException(ExitCodes.ExternalFailure, "InstallFailed", Strings.Format(nameof(Strings.Err_InstallFailed), detail));
        }

        // ⑥ 回读确认（list --xml）
        _ctx.Readback.Invalidate(udid);
        var apps = await ListInstalledAsync(udid, includeDiskUsage: false, ct).ConfigureAwait(false);
        var installed = InstalledAppSet.Find(apps, ipa.BundleId);
        if (installed is null)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "InstallNotConfirmed",
                Strings.Format(nameof(Strings.Err_InstallNotConfirmed), ipa.BundleId));
        }

        TryRecordLastInstall(parsedLibId, fullPath, udid);

        var displayName = string.IsNullOrEmpty(ipa.Name) ? installed.Value.DisplayName : ipa.Name;
        var data = new AppInstallData(udid, ipa.BundleId, ipa.Version, displayName, fullPath, true);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_Installed), ipa.BundleId, ipa.Version, udid));
        return LimResult.Ok(cmd, data);
    }

    public async Task<LimResult> AppInstallBatchAsync(
        IReadOnlyList<string>? ipaPaths,
        IReadOnlyList<string>? libIds,
        string? udidArg,
        string? compatArg,
        bool continueOnError,
        CancellationToken ct,
        string? fromFile = null,
        string? stateFile = null)
    {
        const string cmd = "app install";
        var mergedPaths = LimBatchRunner.MergeTargets(ipaPaths, fromFile);
        var ids = (libIds ?? Array.Empty<string>()).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => p.Trim()).ToList();
        if (mergedPaths.Count == 0 && ids.Count == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Err_AppInstallSourceRequired);

        var sources = new List<string>(mergedPaths.Count + ids.Count);
        var libIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in mergedPaths)
            sources.Add(p);
        foreach (var id in ids)
        {
            var label = $"--lib-id {id}";
            if (libIdMap.TryAdd(label, id))
                sources.Add(label);
        }

        if (_ctx.DryRun)
        {
            return CreateDryRun(
                _ctx,
                cmd,
                udidArg,
                new[] { "verify-identity", "parse-ipa", "check-space", "install-ipa", "readback-confirm" },
                new Dictionary<string, object?>
                {
                    ["count"] = sources.Count,
                    ["targets"] = sources,
                    ["continueOnError"] = continueOnError,
                    ["stateFile"] = stateFile,
                    ["compat"] = compatArg,
                });
        }

        var (summary, exitCode) = await LimBatchRunner.ExecuteBatchAsync(
            cmd,
            udidArg,
            sources,
            continueOnError,
            stateFile,
            dryRun: false,
            (label, token) => libIdMap.TryGetValue(label, out var libId)
                ? AppInstallAsync(null, libId, udidArg, compatArg, token)
                : AppInstallAsync(label, null, udidArg, compatArg, token),
            ct).ConfigureAwait(false);
        return LimBatchRunner.ToResultOrThrow(summary, exitCode);
    }

    public async Task<LimResult> AppUninstallBatchAsync(
        IReadOnlyList<string>? bundleIds,
        string? udidArg,
        string? compatArg,
        bool continueOnError,
        CancellationToken ct,
        string? fromFile = null,
        string? stateFile = null)
    {
        const string cmd = "app uninstall";
        EnsureCompatNotPassed(cmd, compatArg);
        var ids = LimBatchRunner.MergeTargets(bundleIds, fromFile);
        if (ids.Count == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "bundle-id"));

        if (_ctx.DryRun)
        {
            return CreateDryRun(
                _ctx,
                cmd,
                udidArg,
                new[] { "verify-identity", "confirm-installed", "uninstall-app", "readback-confirm-removed" },
                new Dictionary<string, object?>
                {
                    ["count"] = ids.Count,
                    ["targets"] = ids,
                    ["continueOnError"] = continueOnError,
                    ["stateFile"] = stateFile,
                });
        }

        var (summary, exitCode) = await LimBatchRunner.ExecuteBatchAsync(
            cmd,
            udidArg,
            ids,
            continueOnError,
            stateFile,
            dryRun: false,
            (id, token) => AppUninstallAsync(id, udidArg, compatArg: null, token),
            ct).ConfigureAwait(false);
        return LimBatchRunner.ToResultOrThrow(summary, exitCode);
    }

    public async Task<LimResult> AppUninstallAsync(string bundleId, string? udidArg, string? compatArg, CancellationToken ct)
    {
        const string cmd = "app uninstall";
        EnsureCompatNotPassed(cmd, compatArg);
        if (string.IsNullOrWhiteSpace(bundleId))
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "bundle-id"));

        var wanted = bundleId.Trim();
        var target = await ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false).ConfigureAwait(false);
        var udid = await ResolveSingleDeviceAsync(target, ct, allowCompatHint: false).ConfigureAwait(false);

        // ① 身份校验（Fail-Closed）
        await VerifyDeviceIdentityAsync(udid, ct).ConfigureAwait(false);

        // ② 卸载前确认应用存在（iOS 6/7 卸载不存在的包也返回 0 → 必须前置确认）
        _ctx.Readback.Invalidate(udid);
        var before = await ListInstalledAsync(udid, includeDiskUsage: false, ct).ConfigureAwait(false);
        if (InstalledAppSet.Find(before, wanted) is null)
        {
            throw new LimCliException(
                ExitCodes.PreconditionFailed,
                "UninstallNotFound",
                Strings.Format(nameof(Strings.Err_UninstallNotFound), wanted));
        }

        if (_ctx.DryRun)
        {
            return CreateDryRun(
                _ctx,
                cmd,
                udid,
                new[] { "verify-identity", "confirm-installed", "uninstall-app", "readback-confirm-removed" },
                new Dictionary<string, object?> { ["bundleId"] = wanted });
        }

        // ③ 卸载
        UninstallOutcome outcome;
        try
        {
            outcome = await _ctx.Cli.UninstallAsync(udid, wanted, CreateLogProgress(), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "UninstallFailed", Strings.Format(nameof(Strings.Err_UninstallFailed), ex.Message), ex);
        }

        if (outcome.TimedOut)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "UninstallFailed",
                Strings.Format(nameof(Strings.Err_UninstallFailed), Strings.ErrDetail_Timeout));
        }

        if (outcome.ExitCode != 0 || outcome.HasErrorLine)
        {
            var detail = !string.IsNullOrWhiteSpace(outcome.FirstError)
                ? outcome.FirstError!
                : Strings.Format(nameof(Strings.ErrDetail_ExitCodeFormat), outcome.ExitCode);
            throw new LimCliException(ExitCodes.ExternalFailure, "UninstallFailed", Strings.Format(nameof(Strings.Err_UninstallFailed), detail));
        }

        // ④ 回读确认已消失（规避 iOS 6/7 退出码 0 假成功）
        _ctx.Readback.Invalidate(udid);
        var after = await ListInstalledAsync(udid, includeDiskUsage: false, ct).ConfigureAwait(false);
        if (InstalledAppSet.Find(after, wanted) is not null)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "UninstallNotConfirmed",
                Strings.Format(nameof(Strings.Err_UninstallNotConfirmed), wanted));
        }

        var data = new AppUninstallData(udid, wanted, true);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_Uninstalled), wanted, udid));
        return LimResult.Ok(cmd, data);
    }

    // ── lib ─────────────────────────────────────────────────────────────────

    public Task<LimResult> LibRootsListAsync(CancellationToken ct)
    {
        const string cmd = "lib roots list";
        ct.ThrowIfCancellationRequested();
        var db = _ctx.OpenDatabase();
        var roots = ScanRootStore.List(db);
        var entries = roots.Select(r => new LibRootEntry(r.Id, r.Path, r.Enabled, r.AddedUtc)).ToList();
        var data = new LibRootsData(entries);
        if (!_ctx.Json)
        {
            if (entries.Count == 0)
            {
                if (!_ctx.Quiet) _ctx.Out.WriteLine(Strings.Out_RootsEmpty);
            }
            else
            {
                foreach (var root in entries)
                {
                    var line = Strings.Format(nameof(Strings.Out_RootLine), root.Id, root.Path)
                               + (root.Enabled ? "" : Strings.Out_RootDisabledSuffix);
                    _ctx.Out.WriteLine(line);
                }

                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_RootsCount), entries.Count));
            }
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> LibRootsAddAsync(string dir, CancellationToken ct)
    {
        const string cmd = "lib roots add";
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(dir))
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "dir"));

        var full = ResolveDirectoryOrThrow(dir);
        if (_ctx.DryRun)
        {
            if (!Directory.Exists(full))
                throw new LimCliException(ExitCodes.UsageError, "DirectoryNotFound", Strings.Format(nameof(Strings.Err_DirectoryNotFound), dir));

            return Task.FromResult(CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "validate-directory", "add-scan-root" },
                new Dictionary<string, object?> { ["path"] = full }));
        }

        var db = _ctx.OpenDatabase();
        var (row, error) = ScanRootStore.Add(db, full);
        if (row is null)
        {
            var message = string.IsNullOrWhiteSpace(error) ? full : error!;
            if (!Directory.Exists(full))
                throw new LimCliException(ExitCodes.UsageError, "DirectoryNotFound", Strings.Format(nameof(Strings.Err_DirectoryNotFound), dir));
            throw new LimCliException(ExitCodes.UsageError, "ScanRootAddFailed", Strings.Format(nameof(Strings.Err_ScanRootAddFailed), message));
        }

        var entry = new LibRootEntry(row.Id, row.Path, row.Enabled, row.AddedUtc);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_RootAdded), entry.Path, entry.Id));
        return Task.FromResult(LimResult.Ok(cmd, new LibRootAddData(entry)));
    }

    public Task<LimResult> LibRootsRemoveAsync(string dir, CancellationToken ct)
    {
        const string cmd = "lib roots remove";
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(dir))
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "dir"));

        var full = ResolveDirectoryOrThrow(dir);
        var normalized = ScanRootStore.Normalize(full);
        if (_ctx.DryRun && !File.Exists(Path.Combine(_ctx.DataDirectory, "library.db")))
            throw new LimCliException(ExitCodes.UsageError, "ScanRootNotFound", Strings.Format(nameof(Strings.Err_ScanRootNotFound), dir));

        var db = _ctx.OpenDatabase();
        var roots = ScanRootStore.List(db);
        var target = roots.FirstOrDefault(r => string.Equals(ScanRootStore.Normalize(r.Path), normalized, StringComparison.OrdinalIgnoreCase));
        if (target is null)
            throw new LimCliException(ExitCodes.UsageError, "ScanRootNotFound", Strings.Format(nameof(Strings.Err_ScanRootNotFound), dir));

        if (_ctx.DryRun)
        {
            return Task.FromResult(CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "remove-scan-root", "delete-root-packages" },
                new Dictionary<string, object?> { ["id"] = target.Id, ["path"] = target.Path }));
        }

        var removedPackages = ScanRootStore.Delete(db, target.Id);
        ScanRootNumbers.Remove(db, target.Path);

        var data = new LibRootRemoveData(target.Id, target.Path, removedPackages);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_RootRemoved), target.Path, removedPackages));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> LibRootsSetEnabledAsync(string dirOrId, bool enabled, CancellationToken ct)
    {
        var cmd = enabled ? "lib roots enable" : "lib roots disable";
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(dirOrId))
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "dir-or-id"));

        var trimmed = dirOrId.Trim().Trim('"');
        if (_ctx.DryRun && !File.Exists(Path.Combine(_ctx.DataDirectory, "library.db")))
            throw new LimCliException(ExitCodes.UsageError, "ScanRootNotFound", Strings.Format(nameof(Strings.Err_ScanRootNotFound), dirOrId));

        var db = _ctx.OpenDatabase();
        var roots = ScanRootStore.List(db);
        ScanRootRow? target = null;

        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rootId) && rootId > 0)
        {
            target = roots.FirstOrDefault(r => r.Id == rootId);
        }

        if (target is null)
        {
            string? normalized = null;
            try
            {
                normalized = ScanRootStore.Normalize(Path.GetFullPath(trimmed));
            }
            catch
            {
                normalized = null;
            }

            if (normalized is not null)
            {
                target = roots.FirstOrDefault(r =>
                    string.Equals(ScanRootStore.Normalize(r.Path), normalized, StringComparison.OrdinalIgnoreCase));
            }
        }

        if (target is null)
            throw new LimCliException(ExitCodes.UsageError, "ScanRootNotFound", Strings.Format(nameof(Strings.Err_ScanRootNotFound), dirOrId));

        if (_ctx.DryRun)
        {
            return Task.FromResult(CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { enabled ? "enable-scan-root" : "disable-scan-root" },
                new Dictionary<string, object?> { ["id"] = target.Id, ["path"] = target.Path, ["enabled"] = enabled }));
        }

        ScanRootStore.SetEnabled(db, target.Id, enabled);
        var entry = new LibRootEntry(target.Id, target.Path, enabled, target.AddedUtc);
        if (!_ctx.Json && !_ctx.Quiet)
        {
            var line = Strings.Format(nameof(Strings.Out_RootLine), entry.Id, entry.Path)
                       + (entry.Enabled ? "" : Strings.Out_RootDisabledSuffix);
            _ctx.Out.WriteLine(line);
        }

        return Task.FromResult(LimResult.Ok(cmd, new LibRootAddData(entry)));
    }

    public async Task<LimResult> LibScanAsync(string? rootArg, CancellationToken ct)
    {
        const string cmd = "lib scan";

        if (_ctx.DryRun)
        {
            var hasLibraryDb = File.Exists(Path.Combine(_ctx.DataDirectory, "library.db"));
            if (!string.IsNullOrWhiteSpace(rootArg))
            {
                var full = ResolveDirectoryOrThrow(rootArg);
                var normalized = ScanRootStore.Normalize(full);
                var existing = hasLibraryDb
                    ? ScanRootStore.List(_ctx.OpenDatabase())
                        .FirstOrDefault(r => string.Equals(ScanRootStore.Normalize(r.Path), normalized, StringComparison.OrdinalIgnoreCase))
                    : null;
                return CreateDryRun(
                    _ctx,
                    cmd,
                    udid: null,
                    new[] { "validate-scan-root", "scan-library" },
                    new Dictionary<string, object?>
                    {
                        ["roots"] = new[] { full },
                        ["wouldAutoAdd"] = existing is null,
                        ["wouldEnable"] = existing is { Enabled: false },
                    });
            }

            if (!hasLibraryDb)
                throw new LimCliException(ExitCodes.UsageError, "NoScanRoots", Strings.Err_NoScanRoots);

            var enabledRoots = ScanRootStore.List(_ctx.OpenDatabase()).Where(r => r.Enabled).ToList();
            if (enabledRoots.Count == 0)
                throw new LimCliException(ExitCodes.UsageError, "NoScanRoots", Strings.Err_NoScanRoots);

            foreach (var r in enabledRoots)
            {
                if (!Directory.Exists(r.Path))
                {
                    throw new LimCliException(ExitCodes.UsageError, "ScanRootMissing",
                        Strings.Format(nameof(Strings.Err_ScanRootMissing), r.Path));
                }
            }

            return CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "validate-scan-root", "scan-library" },
                new Dictionary<string, object?>
                {
                    ["roots"] = enabledRoots.Select(r => r.Path).ToList(),
                });
        }

        var db = _ctx.OpenDatabase();

        List<ScanRootRow> roots;
        string? requestedRoot = null;
        if (!string.IsNullOrWhiteSpace(rootArg))
        {
            var full = ResolveDirectoryOrThrow(rootArg);
            requestedRoot = full;
            var normalized = ScanRootStore.Normalize(full);
            var existing = ScanRootStore.List(db)
                .FirstOrDefault(r => string.Equals(ScanRootStore.Normalize(r.Path), normalized, StringComparison.OrdinalIgnoreCase));
            if (existing is null)
            {
                var (row, error) = ScanRootStore.Add(db, full);
                if (row is null)
                    throw new LimCliException(ExitCodes.UsageError, "ScanRootAddFailed",
                        Strings.Format(nameof(Strings.Err_ScanRootAddFailed), error ?? full));
                existing = row;
            }
            else if (!existing.Enabled)
            {
                ScanRootStore.SetEnabled(db, existing.Id, true);
                existing.Enabled = true;
            }

            roots = new List<ScanRootRow> { existing };
        }
        else
        {
            roots = ScanRootStore.List(db).Where(r => r.Enabled).ToList();
            if (roots.Count == 0)
                throw new LimCliException(ExitCodes.UsageError, "NoScanRoots", Strings.Err_NoScanRoots);
        }

        var vault = new AppleIdVault(_ctx.DataDirectory);
        if (File.Exists(vault.VaultPath)) vault.Load();
        var vaultDecryptFailed = vault.DecryptFailed;
        var vaultDirty = false;
        object vaultGate = new();

        var scanner = new IpaScanner(
            db,
            new ScanOptions(),
            log: null,
            dataDirectory: _ctx.DataDirectory,
            iconOptions: new IconCacheOptions(),
            iconRequest: new IconRequest(32, 1.0),
            jpegDecoder: null,
            onRowsParsed: parsedRows =>
            {
                if (vaultDecryptFailed) return;
                lock (vaultGate)
                {
                    foreach (var parsed in parsedRows)
                    {
                        if (parsed.Id <= 0) continue;
                        if (!string.IsNullOrWhiteSpace(parsed.PurchaserAppleId)
                            || !string.IsNullOrWhiteSpace(parsed.PurchaseDate)
                            || parsed.SinfUserId is > 0)
                        {
                            vault.SetPackageMeta(parsed.Id, parsed.PurchaserAppleId, parsed.PurchaseDate, parsed.SinfUserId);
                            vaultDirty = true;
                        }
                    }
                }
            });

        var results = new List<LibScanRootResult>(roots.Count);
        foreach (var root in roots)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(root.Path))
            {
                throw new LimCliException(ExitCodes.UsageError, "ScanRootMissing",
                    Strings.Format(nameof(Strings.Err_ScanRootMissing), root.Path));
            }

            ScanResult result;
            try
            {
                result = await scanner.ScanAsync(root.Id, root.Path, progress: null, ct: ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new LimCliException(ExitCodes.ExternalFailure, "ScanFailed",
                    Strings.Format(nameof(Strings.Err_ScanFailed), root.Path, ex.Message), ex);
            }

            if (result.RootMissing)
            {
                throw new LimCliException(ExitCodes.UsageError, "ScanRootMissing",
                    Strings.Format(nameof(Strings.Err_ScanRootMissing), root.Path));
            }

            if (result.Error is not null)
            {
                throw new LimCliException(ExitCodes.ExternalFailure, "ScanFailed",
                    Strings.Format(nameof(Strings.Err_ScanFailed), root.Path, result.Error));
            }

            results.Add(new LibScanRootResult(
                root.Id,
                root.Path,
                result.TotalFiles,
                result.Added + result.Moved,
                result.Replaced + result.Touched,
                result.Missing,
                result.ParseOk,
                result.ParseFailed));
        }

        string? vaultWarning = null;
        if (vaultDecryptFailed)
        {
            vaultWarning = Strings.Err_AppleIdDecryptFailed;
        }
        else
        {
            lock (vaultGate)
            {
                if (vaultDirty && !vault.SaveIfDirty())
                    vaultWarning = Strings.Err_AppleIdSaveFailed;
            }
        }

        if (vaultWarning is not null && !_ctx.Json)
            _ctx.ErrorOut.WriteLine($"WARN: {vaultWarning}");

        var data = new LibScanData(
            requestedRoot,
            results,
            results.Sum(r => r.TotalFiles),
            results.Sum(r => r.Added),
            results.Sum(r => r.Updated),
            results.Sum(r => r.Missing),
            vaultWarning);

        if (!_ctx.Json)
        {
            foreach (var r in results)
            {
                _ctx.Out.WriteLine(Strings.Format(
                    nameof(Strings.Out_ScanRootLine), r.Id?.ToString(CultureInfo.InvariantCulture) ?? "-", r.Path,
                    r.TotalFiles, r.Added, r.Updated, r.Missing, r.ParseOk, r.ParseFailed));
            }

            if (!_ctx.Quiet)
            {
                _ctx.Out.WriteLine(Strings.Format(
                    nameof(Strings.Out_ScanSummary), results.Count, data.Added, data.Updated, data.Missing, data.TotalFiles));
            }
        }

        return LimResult.Ok(cmd, data);
    }

    internal sealed record LibListFilterOptions(
        string? Root = null,
        string? Crypt = null,
        string? Origin = null,
        string? Arch = null,
        string? MinOs = null,
        string? Device = null,
        bool Purchased = false,
        bool Missing = false,
        bool ExcludeMissing = false);

    public async Task<LimResult> LibListAsync(
        string? query,
        string? limitRaw,
        string? udidArg,
        string? compatArg,
        CancellationToken ct,
        LibListFilterOptions? filters = null)
    {
        const string cmd = "lib list";
        var f = filters ?? new LibListFilterOptions();
        if (f.Missing && f.ExcludeMissing)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Err_LibListMissingFlagsConflict);
        }

        string? cryptFilter = null;
        if (!string.IsNullOrWhiteSpace(f.Crypt))
        {
            cryptFilter = f.Crypt.Trim().ToLowerInvariant();
            if (cryptFilter is not ("encrypted" or "decrypted" or "unencrypted" or "mixed" or "unknown"))
            {
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "InvalidOptionValue",
                    Strings.Format(nameof(Strings.Err_InvalidArguments), $"--crypt '{f.Crypt}'"));
            }
        }

        string? originFilter = null;
        if (!string.IsNullOrWhiteSpace(f.Origin))
        {
            originFilter = f.Origin.Trim().ToLowerInvariant();
            if (originFilter is not ("original" or "resigned" or "decrypted" or "unknown"))
            {
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "InvalidOptionValue",
                    Strings.Format(nameof(Strings.Err_InvalidArguments), $"--origin '{f.Origin}'"));
            }
        }

        string? archFilter = null;
        if (!string.IsNullOrWhiteSpace(f.Arch))
        {
            archFilter = NormalizeArchFilterToken(f.Arch);
            if (archFilter is null)
            {
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "InvalidOptionValue",
                    Strings.Format(nameof(Strings.Err_InvalidArguments), $"--arch '{f.Arch}'"));
            }
        }

        int[]? minOsParts = null;
        if (!string.IsNullOrWhiteSpace(f.MinOs))
        {
            if (!DeviceCompat.TryParse(f.MinOs.Trim(), out var parsedMinOs))
            {
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "InvalidOptionValue",
                    Strings.Format(nameof(Strings.Err_InvalidArguments), $"--min-os '{f.MinOs}'"));
            }
            minOsParts = parsedMinOs;
        }

        string? deviceFilter = null;
        if (!string.IsNullOrWhiteSpace(f.Device))
        {
            deviceFilter = f.Device.Trim().ToLowerInvariant();
            if (deviceFilter is not ("iphone" or "ipad" or "universal"))
            {
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "InvalidOptionValue",
                    Strings.Format(nameof(Strings.Err_InvalidArguments), $"--device '{f.Device}'"));
            }
        }

        var limit = ParsePositiveInt(limitRaw, 100, "InvalidOptionValue", nameof(Strings.Err_InvalidLimit));
        var target = await ResolveTargetAsync(udidArg, compatArg, ct).ConfigureAwait(false);

        var compatMode = target.Compat;
        var compat = DeviceCompatContext.Create(CompatFilterMode.Off, null, null, null);
        if (compatMode != CompatFilterMode.Off)
        {
            if (target.Udid is null)
                throw new LimCliException(ExitCodes.UsageError, "CompatRequiresDevice", Strings.Err_CompatRequiresDevice);

            var probe = await _ctx.Cli.ProbeAsync(target.Udid, ct).ConfigureAwait(false);
            if (!probe.Present)
            {
                ThrowIfUnsupportedLegacy(probe, target.Udid);
                throw new LimCliException(ExitCodes.DeviceError, "DeviceNotFound",
                    Strings.Format(nameof(Strings.Err_DeviceNotFound), target.Udid));
            }
            if (string.IsNullOrWhiteSpace(probe.ProductType) || string.IsNullOrWhiteSpace(probe.Version))
                throw new LimCliException(ExitCodes.DeviceError, "DeviceIdentityMissing",
                    Strings.Format(nameof(Strings.Err_DeviceIdentityMissing), target.Udid));

            compat = DeviceCompatContext.Create(compatMode, probe.ProductType, probe.Version, probe.HardwareModel);
        }

        var vault = new AppleIdVault(_ctx.DataDirectory);
        var hasVault = File.Exists(vault.VaultPath);
        if (hasVault) vault.Load();
        if (f.Purchased && !vault.HasMyAppleIds)
            throw new LimCliException(ExitCodes.PreconditionFailed, "AppleIdVaultEmpty", Strings.Err_AppleIdVaultEmpty);

        ct.ThrowIfCancellationRequested();
        var needle = string.IsNullOrWhiteSpace(query) ? null : query.Trim();

        // 只读不建库：library.db 不存在时默认返回空列表（若显式指定 --root 则退 4）。
        var dbPath = Path.Combine(_ctx.DataDirectory, "library.db");
        if (!File.Exists(dbPath))
        {
            if (!string.IsNullOrWhiteSpace(f.Root))
                LimLibMaintenanceRunner.EnsureLibraryDbExists(dbPath);

            var emptyData = new LibListData(0, 0, limit, compatMode != CompatFilterMode.Off, Array.Empty<LibListItem>());
            if (!_ctx.Json && !_ctx.Quiet)
                _ctx.Out.WriteLine(Strings.Out_ListEmpty);
            return LimResult.Ok(cmd, emptyData);
        }

        var db = _ctx.OpenDatabase();

        long? filterRootId = null;
        if (!string.IsNullOrWhiteSpace(f.Root))
            filterRootId = LimLibMaintenanceRunner.ResolveScanRootOrThrow(db, f.Root).Id;

        var rows = PackageStore.LoadAll(db);

        var total = 0;
        var items = new List<LibListItem>();
        foreach (var row in rows)
        {
            if (f.Missing)
            {
                if (row.ExistsFlag) continue;
            }
            else
            {
                if (!row.ExistsFlag) continue;
            }

            if (filterRootId is { } rid && row.ScanRootId != rid) continue;
            if (needle is not null && !MatchesQuery(row, needle)) continue;
            if (cryptFilter is not null && !string.Equals(LimLibMaintenanceRunner.NormalizeCryptKey(row.CryptState), cryptFilter, StringComparison.Ordinal))
                continue;
            if (originFilter is not null && !string.Equals(LimLibMaintenanceRunner.NormalizeOriginKey(row.OriginKind), originFilter, StringComparison.Ordinal))
                continue;
            if (archFilter is not null && !MatchesArchFilter(row.Arch, archFilter))
                continue;
            if (minOsParts is not null)
            {
                if (string.IsNullOrWhiteSpace(row.MinOs)
                    || !DeviceCompat.TryParse(row.MinOs, out var pkgMinParts)
                    || DeviceCompat.Compare(pkgMinParts, minOsParts) > 0)
                    continue;
            }
            if (deviceFilter is not null && !MatchesDeviceFilter(row.DeviceFamily, deviceFilter))
                continue;

            var pkgMeta = hasVault ? vault.GetPackageMeta(row.Id) : null;
            bool? isPurchased = vault.HasMyAppleIds && pkgMeta?.AppleId is { Length: > 0 } aid
                ? vault.IsMyAppleId(aid)
                : null;
            if (f.Purchased && isPurchased != true)
                continue;

            var deviceFamily = row.DeviceFamily ?? "";
            var minOs = row.MinOs ?? "";
            var arch = row.Arch ?? "";

            bool? compatible = null;
            ICompatRow compatRow = new CompatRowAdapter
            {
                DeviceFamily = deviceFamily,
                DeviceFamilyText = DeviceAdaptation.Describe(deviceFamily, row.LaunchImageJson, useRetinaText: true),
                MinOs = minOs,
                Arch = arch,
                ArchText = ArchTextFormatter.FormatArch(arch),
            };
            if (compatMode != CompatFilterMode.Off)
            {
                var pass = compat.Pass(compatRow);
                if (!pass) continue;
                compatible = true;
            }

            total++;
            if (items.Count >= limit) continue;

            items.Add(ToLibListItem(
                row,
                compatible,
                compatRow.DeviceFamilyText,
                compatRow.ArchText,
                pkgMeta?.AppleId is { Length: > 0 } metaId ? AppleIdVault.MaskAppleId(metaId) : null,
                pkgMeta?.PurchaseDate,
                isPurchased));
        }

        var data = new LibListData(total, items.Count, limit, compatMode != CompatFilterMode.Off, items);
        if (!_ctx.Json)
        {
            if (items.Count == 0)
            {
                if (!_ctx.Quiet) _ctx.Out.WriteLine(Strings.Out_ListEmpty);
            }
            else
            {
                foreach (var item in items)
                {
                    var versionText = string.IsNullOrWhiteSpace(item.Version) ? "?" : item.Version;
                    var line = Strings.Format(nameof(Strings.Out_ListItem), item.Id, item.BundleId, item.Name, versionText, item.FilePath);
                    if (item.Compatible is { } compatOk)
                    {
                        line = Strings.Format(
                            nameof(Strings.Out_ListItemCompat), line, compatOk ? Strings.Lbl_Compatible : Strings.Lbl_Incompatible);
                    }

                    _ctx.Out.WriteLine(line);
                }

                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_ListSummary), total, items.Count));
            }
        }

        return LimResult.Ok(cmd, data);
    }

    private static string? NormalizeArchFilterToken(string raw)
    {
        var token = raw.Trim().ToLowerInvariant();
        return token switch
        {
            "v6" or "armv6" => "v6",
            "v7" or "armv7" => "v7",
            "v7f" or "armv7f" => "v7f",
            "v7s" or "armv7s" => "v7s",
            "arm64" => "arm64",
            "unknown" => "unknown",
            _ => null,
        };
    }

    private static bool MatchesArchFilter(string? rawArch, string wantedToken)
    {
        var formatted = ArchTextFormatter.FormatArch(rawArch);
        if (wantedToken == "unknown")
            return string.IsNullOrWhiteSpace(formatted);
        if (string.IsNullOrWhiteSpace(formatted))
            return false;
        foreach (var part in formatted.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(part, wantedToken, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool MatchesDeviceFilter(string? deviceFamily, string wanted)
    {
        var norm = LimLibMaintenanceRunner.NormalizeDeviceFamilyKey(deviceFamily);
        return wanted switch
        {
            "universal" => norm == "universal",
            "ipad" => norm is "ipad" or "universal",
            "iphone" => norm is "iphone" or "universal" or "unknown",
            _ => false,
        };
    }

    public Task<LimResult> LibInspectAsync(string ipaPath, CancellationToken ct)
    {
        const string cmd = "lib inspect";
        ct.ThrowIfCancellationRequested();
        var fullPath = ValidateExistingFile(ipaPath);

        DeepParseResult deep;
        try
        {
            deep = IpaDeepReader.Read(fullPath);
        }
        catch (Exception ex)
        {
            throw new LimCliException(ExitCodes.GeneralError, "IpaParseFailed",
                Strings.Format(nameof(Strings.Err_IpaParseFailed), ex.Message), ex);
        }

        if (deep.Error is not null)
        {
            throw new LimCliException(ExitCodes.GeneralError, "IpaParseFailed",
                Strings.Format(nameof(Strings.Err_IpaParseFailed), deep.Error));
        }

        var fileSize = new FileInfo(fullPath).Length;
        var familyText = DeviceAdaptation.Describe(deep.DeviceFamily, deep.LaunchImageJson, useRetinaText: true);
        var archText = ArchTextFormatter.FormatArch(deep.Arch);
        var originText = PackageOrigin.DisplayText(deep.OriginKind);
        var data = new LibInspectData(
            fullPath,
            Path.GetFileName(fullPath),
            fileSize,
            deep.BundleId,
            deep.DisplayName,
            deep.Version,
            deep.Build,
            deep.MinOs,
            deep.Sdk,
            deep.DeviceFamily,
            familyText,
            deep.Arch,
            archText,
            deep.AppDirectory,
            deep.Executable,
            deep.OriginKind,
            originText,
            deep.CompressedSize,
            deep.UncompressedSize,
            deep.PayloadSize,
            deep.AppSize,
            deep.ExecutableSize,
            deep.FrameworksSize,
            deep.PlugInsSize,
            deep.IconCandidates.Count,
            deep.Warning,
            deep.Error,
            new MachOCryptInfo(deep.CryptState, deep.CryptDetail).ToProtocolToken(),
            string.IsNullOrEmpty(deep.CryptDetail) ? null : deep.CryptDetail,
            string.IsNullOrWhiteSpace(deep.PurchaserAppleId) ? null : AppleIdVault.MaskAppleId(deep.PurchaserAppleId),
            deep.PurchaseDate,
            string.IsNullOrEmpty(deep.RequiredCapsJson) ? null : deep.RequiredCapsJson);

        if (!_ctx.Json)
        {
            WriteField(Strings.Lbl_File, data.FileName);
            WriteField(Strings.Lbl_FileSize, QueueService.FormatBytes(data.Size));
            WriteField(Strings.Lbl_BundleId, data.BundleId);
            WriteField(Strings.Lbl_Name, data.Name);
            WriteField(Strings.Lbl_Version, data.Version);
            WriteField(Strings.Lbl_Build, data.Build);
            WriteField(Strings.Lbl_MinOs, data.MinOs);
            WriteField(Strings.Lbl_Sdk, data.Sdk);
            WriteField(Strings.Lbl_DeviceFamily, data.DeviceFamilyText);
            WriteField(Strings.Lbl_Arch, data.ArchText);
            WriteField(Strings.Lbl_Origin, data.Origin);
            WriteField(Strings.Lbl_AppDirectory, data.AppDirectory);
            WriteField(Strings.Lbl_AppSize, QueueService.FormatBytes(data.AppSize));
            WriteField(Strings.Lbl_PayloadSize, QueueService.FormatBytes(data.PayloadSize));
            WriteField(Strings.Lbl_Icons, data.IconCandidates.ToString(CultureInfo.InvariantCulture));
            if (!string.IsNullOrEmpty(data.Warning)) WriteField(Strings.Lbl_Warning, data.Warning);
            if (!string.IsNullOrEmpty(data.Error)) WriteField(Strings.Lbl_Error, data.Error);
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    // ── tool ────────────────────────────────────────────────────────────────

    internal const int MaxToolCaptureChars = 1 * 1024 * 1024;
    internal const string ToolTruncationSuffix = "\n...[truncated]";

    public async Task<LimResult> ToolAsync(string name, IReadOnlyList<string> args, CancellationToken ct)
    {
        const string cmd = "tool";
        if (!TryCanonicalTool(name, out var canonical))
            throw new LimCliException(ExitCodes.UsageError, "ToolNotAllowed",
                Strings.Format(nameof(Strings.Err_ToolNotAllowed), name ?? ""));

        var exe = ResolveRequiredTool(canonical);
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var stdoutTruncated = false;
        var stderrTruncated = false;
        var hasOutput = false;
        object gate = new();

        static void AppendBounded(StringBuilder target, ref bool truncated, string line)
        {
            if (truncated) return;
            var sepLen = target.Length > 0 ? Environment.NewLine.Length : 0;
            if (target.Length + sepLen + line.Length <= MaxToolCaptureChars)
            {
                if (sepLen > 0) target.Append(Environment.NewLine);
                target.Append(line);
                return;
            }

            var remaining = MaxToolCaptureChars - target.Length - sepLen;
            if (remaining > 0)
            {
                if (sepLen > 0) target.Append(Environment.NewLine);
                target.Append(line, 0, Math.Min(remaining, line.Length));
            }
            target.Append(ToolTruncationSuffix);
            truncated = true;
        }

        var result = await _ctx.Processes.RunAsync(new ProcessRunOptions
        {
            FileName = exe,
            Arguments = args ?? Array.Empty<string>(),
            WorkingDirectory = _ctx.ToolkitDirectory,
            IdleTimeout = TimeSpan.FromSeconds(180),
            OnStdOutLine = line =>
            {
                lock (gate)
                {
                    hasOutput = true;
                    if (_ctx.Json) AppendBounded(stdout, ref stdoutTruncated, line);
                    else _ctx.Out.WriteLine(line);
                }
            },
            OnStdErrLine = line =>
            {
                lock (gate)
                {
                    hasOutput = true;
                    if (_ctx.Json) AppendBounded(stderr, ref stderrTruncated, line);
                    else _ctx.ErrorOut.WriteLine(line);
                }
            },
        }, ct).ConfigureAwait(false);

        if (result.Canceled) throw new OperationCanceledException(ct);
        if (!result.Started || result.TimedOut)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "ToolFailed",
                Strings.Format(nameof(Strings.Err_ToolFailed), DescribeProcessFailure(result)),
                DescribeFailureException(result));
        }

        var data = new ToolData(canonical, result.ExitCode, stdout.ToString(), stderr.ToString());
        if (result.ExitCode != 0)
        {
            throw new LimCliException(
                result.ExitCode,
                "ToolFailed",
                Strings.Format(nameof(Strings.Err_ToolFailed), Strings.Format(nameof(Strings.ErrDetail_ExitCodeFormat), result.ExitCode)),
                payload: data);
        }

        if (!_ctx.Json && !_ctx.Quiet)
        {
            lock (_outputGate)
            {
                // 子进程无输出时也给出退出码便于脚本核对（输出过则不再重复刷屏）。
                if (!hasOutput)
                    _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_ToolExitCode), result.ExitCode));
            }
        }

        return LimResult.Ok(cmd, data);
    }

    // ── 目标解析 / 身份校验 ─────────────────────────────────────────────────

    internal sealed record ResolvedTarget(string? Udid, CompatFilterMode Compat);

    internal static void EnsureCompatNotPassed(string commandName, string? compatArg)
    {
        if (!string.IsNullOrWhiteSpace(compatArg))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "CompatNotSupported",
                Strings.Format(nameof(Strings.Err_CompatNotSupported), commandName));
        }
    }

    internal async Task<ResolvedTarget> ResolveTargetAsync(
        string? udidArg,
        string? compatArg,
        CancellationToken ct,
        bool allowCompatHint = true)
    {
        var udidRaw = string.IsNullOrWhiteSpace(udidArg) ? null : udidArg.Trim();
        var compatRaw = string.IsNullOrWhiteSpace(compatArg) ? null : compatArg.Trim().ToLowerInvariant();

        CompatFilterMode? explicitCompat = null;
        if (compatRaw is not null)
        {
            explicitCompat = compatRaw switch
            {
                "c" => CompatFilterMode.Installable,
                "a" => CompatFilterMode.Adapted,
                _ => throw new LimCliException(ExitCodes.UsageError, "InvalidCompat",
                    Strings.Format(nameof(Strings.Err_InvalidCompat), compatArg)),
            };
        }

        if (udidRaw is not null && IsUdidShorthand(udidRaw))
        {
            var mode = string.Equals(udidRaw, "c", StringComparison.OrdinalIgnoreCase)
                ? CompatFilterMode.Installable
                : CompatFilterMode.Adapted;
            if (explicitCompat is { } wanted && wanted != mode)
            {
                throw new LimCliException(ExitCodes.UsageError, "ConflictUdidCompat",
                    Strings.Format(nameof(Strings.Err_ConflictUdidCompat), udidRaw, compatRaw));
            }

            var online = await _ctx.Cli.ListUdidsAsync(ct).ConfigureAwait(false);
            if (online.Count == 0)
                throw new LimCliException(ExitCodes.DeviceError, "NoOnlineDevice", Strings.Err_NoOnlineDevice);
            if (online.Count > 1)
                throw MultipleOnlineDevicesException(online, allowCompatHint);
            return new ResolvedTarget(online[0], mode);
        }

        return new ResolvedTarget(udidRaw is null ? null : ValidateExplicitUdid(udidRaw), explicitCompat ?? CompatFilterMode.Off);
    }

    private static LimCliException MultipleOnlineDevicesException(IReadOnlyList<string> online, bool allowCompatHint)
        => new(
            ExitCodes.DeviceError,
            "MultipleOnlineDevices",
            Strings.Format(
                allowCompatHint ? nameof(Strings.Err_MultipleOnlineDevicesCompat) : nameof(Strings.Err_MultipleOnlineDevices),
                string.Join(", ", online)));

    private static bool IsUdidShorthand(string value)
        => value is "c" or "a" or "C" or "A";

    private static string ValidateExplicitUdid(string udid)
    {
        if (udid.Length == 0
            || udid.IndexOfAny(new[] { '/', '\\', ':' }) >= 0
            || udid.Any(char.IsWhiteSpace))
        {
            throw new LimCliException(ExitCodes.UsageError, "InvalidUdid", Strings.Format(nameof(Strings.Err_InvalidUdid), udid));
        }

        return udid;
    }

    internal async Task<string> ResolveSingleDeviceAsync(ResolvedTarget target, CancellationToken ct, bool allowCompatHint = true)
    {
        if (target.Udid is { } udid)
        {
            var onlineList = await _ctx.Cli.ListUdidsAsync(ct).ConfigureAwait(false);
            var matched = onlineList.FirstOrDefault(u => string.Equals(u, udid, StringComparison.OrdinalIgnoreCase));
            return matched ?? udid;
        }

        var online = await _ctx.Cli.ListUdidsAsync(ct).ConfigureAwait(false);
        if (online.Count == 0)
            throw new LimCliException(ExitCodes.DeviceError, "NoOnlineDevice", Strings.Err_NoOnlineDevice);
        if (online.Count > 1)
            throw MultipleOnlineDevicesException(online, allowCompatHint);
        return online[0];
    }

    /// <summary>
    /// 变更设备状态前的身份校验（docs/21 §4.2，Fail-Closed）：
    /// ① 目标 UDID 在 <c>idevice_id -l</c>；② ProductType/ProductVersion 非空；③ 与 Devices 表里的预期快照一致（首次见到则登记快照）。
    /// 任何一步失败抛退出码 3，调用方不得继续执行变更操作。
    /// </summary>
    internal async Task<DeviceProbe> VerifyDeviceIdentityAsync(string udid, CancellationToken ct, bool checkBaseline = true)
    {
        var online = await _ctx.Cli.ListUdidsAsync(ct).ConfigureAwait(false);
        var canonicalUdid = online.FirstOrDefault(u => string.Equals(u, udid, StringComparison.OrdinalIgnoreCase));
        if (canonicalUdid is null)
        {
            throw new LimCliException(ExitCodes.DeviceError, "DeviceNotFound",
                Strings.Format(nameof(Strings.Err_DeviceNotFound), udid));
        }

        DeviceProbe probe;
        try
        {
            probe = await _ctx.Cli.ProbeKnownPresentAsync(canonicalUdid, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new LimCliException(ExitCodes.DeviceError, "DeviceIdentityMissing",
                Strings.Format(nameof(Strings.Err_DeviceIdentityMissing), canonicalUdid), ex);
        }

        if (!probe.Present || string.IsNullOrWhiteSpace(probe.ProductType) || string.IsNullOrWhiteSpace(probe.Version))
        {
            ThrowIfUnsupportedLegacy(probe, canonicalUdid);
            throw new LimCliException(ExitCodes.DeviceError, "DeviceIdentityMissing",
                Strings.Format(nameof(Strings.Err_DeviceIdentityMissing), canonicalUdid));
        }

        if (!checkBaseline)
            return probe;

        if (_ctx.DryRun && !File.Exists(Path.Combine(_ctx.DataDirectory, "library.db")))
            return probe;

        DeviceRow? baseline;
        try
        {
            var db = _ctx.OpenDatabase();
            baseline = DeviceStore.Find(db, canonicalUdid);
            if (baseline is not null
                && !string.IsNullOrWhiteSpace(baseline.ProductType)
                && !string.IsNullOrWhiteSpace(baseline.IosVersion))
            {
                if (!string.Equals(baseline.ProductType, probe.ProductType, StringComparison.OrdinalIgnoreCase)
                    || !string.Equals(baseline.IosVersion, probe.Version, StringComparison.OrdinalIgnoreCase))
                {
                    throw new LimCliException(
                        ExitCodes.DeviceError,
                        "DeviceIdentityMismatch",
                        Strings.Format(
                            nameof(Strings.Err_DeviceIdentityMismatch),
                            canonicalUdid,
                            baseline.ProductType,
                            baseline.IosVersion,
                            probe.ProductType,
                            probe.Version));
                }

                return probe;
            }

            // --dry-run 只做只读基线比对，首次见到设备时不写入基线快照。
            if (_ctx.DryRun)
                return probe;

            // 首次见到该设备（或旧快照不完整）：登记本次身份快照作为后续比对的基线，保留已有容量字段。
            DeviceStore.Upsert(db, new DeviceRow
            {
                Udid = canonicalUdid,
                Name = probe.Name,
                ProductType = probe.ProductType,
                IosVersion = probe.Version,
                CpuArch = probe.CpuArch,
                TotalBytes = baseline?.TotalBytes,
                FreeBytes = baseline?.FreeBytes,
                LastSeenUtc = UtcText.Now(),
            });
        }
        catch (LimCliException)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new LimCliException(ExitCodes.DeviceError, "DeviceIdentityCheckFailed",
                Strings.Format(nameof(Strings.Err_DatabaseOpenFailed), ex.Message), ex);
        }

        return probe;
    }

    // ── 内部工具 ────────────────────────────────────────────────────────────

    private sealed class CompatRowAdapter : ICompatRow
    {
        public string DeviceFamily { get; init; } = "";

        public string DeviceFamilyText { get; init; } = "";

        public string MinOs { get; init; } = "";

        public string Arch { get; init; } = "";

        public string ArchText { get; init; } = "";
    }

    private static DeviceInfo CreateDeviceInfo(
        string udid,
        DeviceProbe probe,
        DiskUsage usage,
        BatteryUsage battery = default,
        BatteryHealth health = default,
        BatterySpec spec = default)
    {
        var info = new DeviceInfo
        {
            Udid = udid,
            Online = probe.Present,
            Name = probe.Name,
            Product = probe.ProductType,
            Version = probe.Version,
            Build = probe.Build,
            CpuArch = probe.CpuArch,
            Color = probe.Color,
            Ecid = probe.Ecid,
            Serial = probe.Serial,
            ModelNumber = probe.ModelNumber,
            HardwareModel = probe.HardwareModel,
        };
        info.SetSpace(usage);
        info.SetBattery(battery, health, spec);
        return info;
    }

    private async Task<IReadOnlyList<InstalledApp>> ListInstalledAsync(string udid, bool includeDiskUsage, CancellationToken ct)
    {
        try
        {
            return await _ctx.Readback.ListInstalledAsync(udid, ct, includeDiskUsage).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "ReadbackFailed",
                Strings.Format(nameof(Strings.Err_ReadbackFailed), ex.Message), ex);
        }
    }

    private static bool IsSystemApplication(InstalledApp app)
        => string.Equals(app.ApplicationType, "System", StringComparison.OrdinalIgnoreCase);

    private static bool MatchesQuery(PackageRow row, string needle)
    {
        return Contains(row.BundleId, needle) || Contains(row.DisplayName, needle) || Contains(row.FileName, needle);
        static bool Contains(string? haystack, string value)
            => !string.IsNullOrEmpty(haystack) && haystack.Contains(value, StringComparison.OrdinalIgnoreCase);
    }

    private IProgress<string> CreateLogProgress()
        => new InlineProgress<string>(line =>
        {
            if (_ctx.Json || _ctx.Quiet || string.IsNullOrWhiteSpace(line)) return;
            lock (_outputGate) _ctx.Out.WriteLine(line);
        });

    private string ResolveIpaPathFromLibraryId(string libIdRaw)
    {
        if (!long.TryParse(libIdRaw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var libId) || libId <= 0)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidOptionValue",
                Strings.Format(nameof(Strings.Err_InvalidLibId), libIdRaw));
        }

        var db = _ctx.OpenDatabase();
        var row = PackageStore.LoadById(db, libId);
        if (row is null)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "LibPackageNotFound",
                Strings.Format(nameof(Strings.Err_LibPackageNotFound), libId));
        }

        if (!row.ExistsFlag || string.IsNullOrWhiteSpace(row.FilePath) || !File.Exists(row.FilePath))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "FileNotFound",
                Strings.Format(nameof(Strings.Err_LibPackageFileMissing), libId, row.FilePath ?? ""));
        }

        return Path.GetFullPath(row.FilePath);
    }

    private static string ValidateExistingFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            throw new LimCliException(ExitCodes.UsageError, "FileNotFound", Strings.Format(nameof(Strings.Err_FileNotFound), path ?? ""));
        return Path.GetFullPath(path);
    }

    private static string ResolveDirectoryOrThrow(string dir)
    {
        string full;
        try
        {
            full = Path.GetFullPath(dir.Trim().Trim('"'));
        }
        catch
        {
            throw new LimCliException(ExitCodes.UsageError, "DirectoryNotFound", Strings.Format(nameof(Strings.Err_DirectoryNotFound), dir));
        }

        if (!Directory.Exists(full))
            throw new LimCliException(ExitCodes.UsageError, "DirectoryNotFound", Strings.Format(nameof(Strings.Err_DirectoryNotFound), dir));
        return Path.TrimEndingDirectorySeparator(full);
    }

    private string ResolveRequiredTool(string name)
    {
        var exe = Path.Combine(_ctx.ToolkitDirectory, name + ".exe");
        if (!File.Exists(exe))
            throw new LimCliException(ExitCodes.ExternalFailure, "ToolNotFound",
                Strings.Format(nameof(Strings.Err_ToolNotFound), name + ".exe"));
        return exe;
    }

    private static bool TryCanonicalTool(string? name, out string canonical)
    {
        canonical = "";
        if (string.IsNullOrWhiteSpace(name)) return false;
        var trimmed = name.Trim();
        if (trimmed.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 || trimmed.Contains("..", StringComparison.Ordinal))
            return false;
        foreach (var allowed in AllowedTools)
        {
            if (string.Equals(trimmed, allowed, StringComparison.OrdinalIgnoreCase))
            {
                canonical = allowed;
                return true;
            }
        }

        return false;
    }

    internal static int ParsePositiveInt(string? raw, int fallback, string errorType, string formatKey)
        => ParseBoundedInt(raw, fallback, 1, int.MaxValue, errorType, formatKey);

    internal static bool TryParseBoundedInt(string? raw, int fallback, int min, int max, out int value)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            value = fallback;
            return true;
        }

        return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value)
               && value >= min
               && value <= max;
    }

    internal static int ParseBoundedInt(string? raw, int fallback, int min, int max, string errorType, string formatKey)
    {
        if (!TryParseBoundedInt(raw, fallback, min, max, out var value))
            throw new LimCliException(ExitCodes.UsageError, errorType, Strings.Format(formatKey, raw, min, max));
        return value;
    }

    private static string DescribeProcessFailure(ProcessRunResult result)
    {
        if (!result.Started)
        {
            return Strings.Format(nameof(Strings.ErrDetail_StartFailedFormat), result.StartError ?? "—");
        }

        if (result.TimedOut)
            return Strings.ErrDetail_Timeout;

        return Strings.Format(nameof(Strings.ErrDetail_ExitCodeFormat), result.ExitCode);
    }

    private static Exception? DescribeFailureException(ProcessRunResult result)
    {
        var text = result.StartError ?? result.TimeoutDetail;
        if (!string.IsNullOrWhiteSpace(text)) return new InvalidOperationException(text);
        return null;
    }

    private static void ThrowIfUnsupportedLegacy(DeviceProbe probe, string udid)
    {
        if (probe.IsUnsupportedLegacyProtocol)
        {
            throw new LimCliException(
                ExitCodes.DeviceError,
                "UnsupportedLegacyProtocol",
                Strings.Format(nameof(Strings.Err_UnsupportedLegacyProtocol), udid));
        }
    }

    internal static string FormatDeviceVersionSummary(string? version, string? build)
    {
        var ver = (version ?? "").Trim();
        var bld = (build ?? "").Trim();
        if (ver.Length == 0 && bld.Length == 0) return "";
        if (bld.Length == 0) return $"  iOS {ver}";
        if (ver.Length == 0) return $"  ({bld})";
        return $"  iOS {ver} ({bld})";
    }

    internal static LimResult CreateDryRun(
        ILimContext ctx,
        string command,
        string? udid,
        IReadOnlyList<string> actions,
        IReadOnlyDictionary<string, object?> details)
    {
        var data = new DryRunPlanData(true, command, udid, actions, details);
        if (!ctx.Json && !ctx.Quiet)
        {
            var targetPart = string.IsNullOrWhiteSpace(udid) ? "" : $" [{udid}]";
            ctx.Out.WriteLine($"[dry-run] {command}{targetPart}: {string.Join(" -> ", actions)}");
        }

        return LimResult.Ok(command, data);
    }

    private static LibListItem ToLibListItem(
        PackageRow row,
        bool? compatible,
        string? deviceFamilyText = null,
        string? archText = null,
        string? maskedPurchaserAppleId = null,
        string? purchaseDate = null,
        bool? isPurchased = null)
    {
        var bundleId = row.BundleId ?? "";
        var displayName = string.IsNullOrEmpty(row.DisplayName) ? bundleId : row.DisplayName!;
        var version = row.Version ?? "";
        var build = row.Build ?? "";
        var minOs = row.MinOs ?? "";
        var deviceFamily = row.DeviceFamily ?? "";
        var arch = row.Arch ?? "";
        var originKind = row.OriginKind ?? "";
        return new LibListItem(
            row.Id,
            bundleId,
            displayName,
            version,
            build,
            minOs,
            deviceFamily,
            deviceFamilyText ?? DeviceAdaptation.Describe(deviceFamily, row.LaunchImageJson, useRetinaText: true),
            arch,
            archText ?? ArchTextFormatter.FormatArch(arch),
            originKind,
            PackageOrigin.DisplayText(originKind),
            row.FileName,
            row.FilePath,
            row.FileSize,
            row.AppSize,
            row.ParseState,
            compatible,
            row.CryptState,
            row.CryptDetail,
            maskedPurchaserAppleId,
            purchaseDate,
            row.RequiredCaps,
            row.ContentHash,
            row.FirstSeenUtc,
            row.LastSeenUtc,
            row.LastInstallUtc,
            row.LastInstallUdid,
            row.ParseError,
            isPurchased);
    }

    private List<LibListItem> LoadLibraryMatchesSafe(string bundleId)
    {
        try
        {
            var dbPath = Path.Combine(_ctx.DataDirectory, "library.db");
            if (!File.Exists(dbPath)) return new List<LibListItem>();

            var db = _ctx.OpenDatabase();
            return PackageStore.LoadAll(db)
                .Where(r => r.ExistsFlag && string.Equals(r.BundleId, bundleId, StringComparison.OrdinalIgnoreCase))
                .Select(r => ToLibListItem(r, compatible: null))
                .ToList();
        }
        catch
        {
            return new List<LibListItem>();
        }
    }

    private void TryRecordLastInstall(long? libId, string fullPath, string udid)
    {
        try
        {
            var dbPath = Path.Combine(_ctx.DataDirectory, "library.db");
            if (!File.Exists(dbPath)) return;

            var db = _ctx.OpenDatabase();
            var nowUtc = UtcText.FormatUtc(_ctx.UtcNow.UtcDateTime);
            db.Write(conn =>
            {
                using var cmd = conn.CreateCommand();
                if (libId is { } id)
                {
                    cmd.CommandText = "UPDATE Packages SET LastInstallUtc = $utc, LastInstallUdid = $udid WHERE Id = $id;";
                    cmd.Parameters.AddWithValue("$id", id);
                }
                else
                {
                    cmd.CommandText = "UPDATE Packages SET LastInstallUtc = $utc, LastInstallUdid = $udid WHERE FilePath = $path;";
                    cmd.Parameters.AddWithValue("$path", fullPath);
                }

                cmd.Parameters.AddWithValue("$utc", nowUtc);
                cmd.Parameters.AddWithValue("$udid", udid);
                return cmd.ExecuteNonQuery();
            });
        }
        catch
        {
            // 写回最近安装时间失败不影响安装成功结果
        }
    }

    private void WriteField(string label, string value)
        => _ctx.Out.WriteLine(label + ": " + value);
}
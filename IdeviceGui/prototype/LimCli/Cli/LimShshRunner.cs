using System.Globalization;
using IdeviceGui.Services;
using SHSHCheckerWin.Core;
using LimCli.Resources;

namespace LimCli.Cli;

/// <summary>统一 CLI 的 shsh check 执行器（离线纯 ECID 查询零设备/工具链依赖）。</summary>
internal sealed class LimShshRunner
{
    private readonly ILimContext _ctx;

    public LimShshRunner(ILimContext ctx) => _ctx = ctx;

    public async Task<LimResult> ShshCheckAsync(
        string? ecidArg,
        string? modelArg,
        string? udidArg,
        string? compatArg,
        string? sourceArg,
        string? timeoutRaw,
        CancellationToken ct)
    {
        try
        {
            LimCommandRunner.EnsureCompatNotPassed("shsh check", compatArg);
            var source = string.IsNullOrWhiteSpace(sourceArg) ? "all" : sourceArg.Trim().ToLowerInvariant();
            if (source is not ("all" or "i4" or "cydia"))
                throw UsageError(Strings.Format(nameof(Strings.Err_ShshInvalidSource), sourceArg ?? ""));

            var timeoutSec = LimCommandRunner.ParseBoundedInt(
                timeoutRaw, 20, 5, 120, "InvalidShshArgument", nameof(Strings.Err_ShshInvalidTimeout));

            var model = string.IsNullOrWhiteSpace(modelArg) ? null : modelArg.Trim();
            ulong? deviceEcid = null;

            if (string.IsNullOrWhiteSpace(udidArg))
            {
                // Fail-Closed 离线边界：严禁访问 _ctx.Cli 或 _ctx.ToolkitDirectory。
                if (string.IsNullOrWhiteSpace(ecidArg))
                    throw UsageError(Strings.Err_ShshEcidRequired);
                if (source is "all" or "i4" && string.IsNullOrWhiteSpace(model))
                    throw UsageError(Strings.Err_ShshModelRequired);
            }
            else
            {
                var probe = await ResolveAndProbeAsync(udidArg, compatArg, ct).ConfigureAwait(false);
                if (model is null)
                    model = string.IsNullOrWhiteSpace(probe.ProductType) ? null : probe.ProductType.Trim();
                if (string.IsNullOrWhiteSpace(ecidArg) && ulong.TryParse(probe.Ecid?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var devEcid) && devEcid != 0)
                    deviceEcid = devEcid;
            }

            ulong ecid;
            if (!string.IsNullOrWhiteSpace(ecidArg))
            {
                if (!EcidParser.TryParse(ecidArg, out ecid, out var ecidError))
                    throw UsageError(ecidError);
            }
            else if (deviceEcid is { } devVal)
            {
                ecid = devVal;
            }
            else
            {
                throw UsageError(Strings.Err_ShshEcidRequired);
            }

            if (source is "all" or "i4" && string.IsNullOrWhiteSpace(model))
                throw UsageError(Strings.Err_ShshModelRequired);

            // Fail-Closed 机型校验：在创建任何 HTTP 客户端前拒绝目录外 ProductType，并归一化为目录标准大小写。
            var knownModel = model is null
                ? null
                : DeviceCatalog.All.FirstOrDefault(d => string.Equals(d.ProductType, model, StringComparison.OrdinalIgnoreCase));
            if (model is not null && knownModel is null)
                throw UsageError(Strings.Format(nameof(Strings.Err_ShshInvalidModel), model));
            if (knownModel is not null)
                model = knownModel.ProductType;

            var timeout = TimeSpan.FromSeconds(timeoutSec);
            ShshSourceResultData? i4Data = null;
            ShshSourceResultData? cydiaData = null;
            var failedSources = new List<string>();

            if (source == "i4")
            {
                using var i4Client = CreateI4Client(timeout);
                i4Data = await QueryI4Async(i4Client, ecid, model!, ct).ConfigureAwait(false);
                if (!i4Data.Ok) failedSources.Add($"i4: {i4Data.Message}");
            }
            else if (source == "cydia")
            {
                using var cydiaClient = CreateCydiaClient(timeout);
                cydiaData = await QueryCydiaAsync(cydiaClient, ecid, ct).ConfigureAwait(false);
                if (!cydiaData.Ok) failedSources.Add($"cydia: {cydiaData.Message}");
            }
            else
            {
                using var i4Client = CreateI4Client(timeout);
                CydiaClient? cydiaClient = null;
                Task<ShshSourceResultData>? cydiaTask = null;
                try
                {
                    var i4Task = QueryI4Async(i4Client, ecid, model!, ct);
                    if (knownModel is { CydiaAvailable: true })
                    {
                        cydiaClient = CreateCydiaClient(timeout);
                        cydiaTask = QueryCydiaAsync(cydiaClient, ecid, ct);
                    }

                    i4Data = await i4Task.ConfigureAwait(false);
                    if (!i4Data.Ok) failedSources.Add($"i4: {i4Data.Message}");

                    if (cydiaTask is not null)
                    {
                        cydiaData = await cydiaTask.ConfigureAwait(false);
                        if (!cydiaData.Ok) failedSources.Add($"cydia: {cydiaData.Message}");
                    }
                    else
                    {
                        cydiaData = new ShshSourceResultData(true, true, [], Strings.Shsh_CydiaSkipped, null);
                    }
                }
                finally
                {
                    if (cydiaTask is not null)
                    {
                        try
                        {
                            await cydiaTask.ConfigureAwait(false);
                        }
                        catch
                        {
                            // Wait for in-flight cydiaTask to drain before disposing cydiaClient; preserve primary exception.
                        }
                    }
                    cydiaClient?.Dispose();
                }
            }

            var data = new ShshCheckData(
                ecid.ToString(CultureInfo.InvariantCulture),
                EcidParser.ToHex16(ecid),
                source,
                model,
                i4Data,
                cydiaData);

            if (failedSources.Count > 0)
            {
                throw new LimCliException(
                    ExitCodes.NetworkError,
                    "ShshQueryFailed",
                    Strings.Format(nameof(Strings.Err_ShshQueryFailed), string.Join("; ", failedSources)),
                    payload: data);
            }

            if (!_ctx.Json && !_ctx.Quiet)
            {
                if (i4Data is not null)
                    _ctx.Out.WriteLine($"i4: {i4Data.Items.Count.ToString(CultureInfo.InvariantCulture)}");
                if (cydiaData is not null)
                    _ctx.Out.WriteLine($"cydia: {(cydiaData.Skipped ? Strings.Shsh_SkippedValue : cydiaData.Items.Count.ToString(CultureInfo.InvariantCulture))}");
            }

            return LimResult.Ok("shsh check", data);
        }
        catch (Exception ex)
        {
            throw ex switch
            {
                LimCliException => ex,
                OperationCanceledException oce => new LimCliException(ExitCodes.Cancelled, "Cancelled", Strings.Err_Cancelled, oce),
                _ => ex,
            };
        }
    }

    private async Task<DeviceProbe> ResolveAndProbeAsync(string udidArg, string? compatArg, CancellationToken ct)
    {
        LimCommandRunner.EnsureCompatNotPassed("shsh check", compatArg);
        var runner = new LimCommandRunner(_ctx);
        try
        {
            var target = await runner.ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false).ConfigureAwait(false);
            var udid = await runner.ResolveSingleDeviceAsync(target, ct, allowCompatHint: false).ConfigureAwait(false);
            return await runner.VerifyDeviceIdentityAsync(udid, ct).ConfigureAwait(false);
        }
        catch (LimCliException ex) when (ex.Code != ExitCodes.UsageError)
        {
            throw new LimCliException(ExitCodes.DeviceError, ex.ErrorType, ex.Message, ex);
        }
    }

    private static async Task<ShshSourceResultData> QueryI4Async(I4Client client, ulong ecid, string model, CancellationToken ct)
    {
        try
        {
            var r = await client.QueryBackupsAsync(ecid, model, ct).ConfigureAwait(false);
            var items = r.Items.Select(item =>
            {
                var (version, build) = I4Client.SplitIos(item.Ios);
                return new ShshBackupItemData(version, build, model);
            }).ToList();
            var code = r.Code
                ?? (!r.Success && string.Equals(r.Message, ShshCoreText.Get("K036"), StringComparison.Ordinal) ? "Timeout" : null);
            return new ShshSourceResultData(false, r.Success, items, r.Message, code);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ShshSourceResultData(false, false, [], ShshCoreText.Get("K036"), "Timeout");
        }
        catch (Exception ex)
        {
            return new ShshSourceResultData(false, false, [], ex.Message, "Exception");
        }
    }

    private static async Task<ShshSourceResultData> QueryCydiaAsync(CydiaClient client, ulong ecid, CancellationToken ct)
    {
        try
        {
            var r = await client.QueryAsync(ecid, ct).ConfigureAwait(false);
            var items = r.Items.Select(item => new ShshBackupItemData(item.Firmware, item.Build, item.Model)).ToList();
            var code = !r.Success && string.Equals(r.Message, ShshCoreText.Get("K001"), StringComparison.Ordinal)
                ? "Timeout"
                : null;
            return new ShshSourceResultData(false, r.Success, items, r.Message, code);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return new ShshSourceResultData(false, false, [], ShshCoreText.Get("K001"), "Timeout");
        }
        catch (Exception ex)
        {
            return new ShshSourceResultData(false, false, [], ex.Message, "Exception");
        }
    }

    private I4Client CreateI4Client(TimeSpan timeout)
        => _ctx.HttpMessageHandler is { } h
            ? new I4Client(timeout, handler: h, disposeHandler: false)
            : new I4Client(timeout, disposeHandler: true);

    private CydiaClient CreateCydiaClient(TimeSpan timeout)
        => _ctx.HttpMessageHandler is { } h
            ? new CydiaClient(timeout, handler: h, disposeHandler: false)
            : new CydiaClient(timeout, disposeHandler: true);

    private static LimCliException UsageError(string message)
        => new(ExitCodes.UsageError, "InvalidShshArgument", message);
}

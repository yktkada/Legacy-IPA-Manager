using System.Globalization;
using System.Text;
using System.Text.Json;
using SHSHCheckerWin.Core;

namespace SHSHCheckerWin.Pipe;

/// <summary>
/// 无头 JSON 管道查询模式（stdout 输出单行 UTF-8 无 BOM JSON，零弹窗、零文件写入）。
/// 协议契约见 <c>docs/16-SHSHChecker.md</c>（原 <c>probe/handover/shsh-status-pipe.md</c>）。
/// </summary>
internal static class PipeMode
{
    public const int SchemaVersion = 1;
    public const int ExitOk = 0;
    public const int ExitInvalidArgs = 2;
    public const int ExitUnexpectedError = 3;

    public static string AssemblyVersion =>
        typeof(PipeMode).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private static PipeCapabilities DetectCapabilities()
        => new(
            I4: StartupOptions.SupportedPipeSources.Contains("i4"),
            Cydia: StartupOptions.SupportedPipeSources.Contains("cydia"));

    public static async Task<int> RunAsync(
        IReadOnlyList<string> args,
        I4Client? i4Client = null,
        CydiaClient? cydiaClient = null,
        TextWriter? output = null,
        CancellationToken ct = default)
    {
        var writer = output ?? CreateStdoutWriter();
        try
        {
            if (!StartupOptions.TryParse(args, out var options, out var parseError))
            {
                await SafeWriteErrorAsync(writer, "INVALID_ARGS", parseError ?? "Invalid arguments")
                    .ConfigureAwait(false);
                return ExitInvalidArgs;
            }

            Strings.ApplyLanguage(options.Language);
            return await ExecuteAsync(options, i4Client, cydiaClient, writer, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await SafeWriteErrorAsync(writer, "CANCELED", "Canceled")
                .ConfigureAwait(false);
            return ExitUnexpectedError;
        }
        catch (Exception ex)
        {
            await SafeWriteErrorAsync(writer, "UNEXPECTED_ERROR", ex.Message)
                .ConfigureAwait(false);
            return ExitUnexpectedError;
        }
        finally
        {
            if (output is null)
            {
                await SafeFlushAsync(writer).ConfigureAwait(false);
            }
        }
    }

    private static async Task SafeWriteErrorAsync(TextWriter writer, string code, string message)
    {
        try
        {
            await WriteErrorAsync(writer, code, message).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Parent process already closed stdout pipe.
        }
        catch (ObjectDisposedException) { /* best-effort: pipe stream closed */ }
    }

    private static async Task SafeFlushAsync(TextWriter writer)
    {
        try
        {
            await writer.FlushAsync().ConfigureAwait(false);
        }
        catch (IOException) { /* best-effort: client disconnected broken pipe */ }
        catch (ObjectDisposedException) { /* best-effort: pipe stream closed */ }
    }

    internal static async Task<int> RunParsedAsync(
        StartupOptions options,
        I4Client? i4Client = null,
        CydiaClient? cydiaClient = null,
        TextWriter? output = null,
        CancellationToken ct = default)
    {
        var writer = output ?? CreateStdoutWriter();
        try
        {
            Strings.ApplyLanguage(options.Language);
            return await ExecuteAsync(options, i4Client, cydiaClient, writer, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await SafeWriteErrorAsync(writer, "CANCELED", "Canceled")
                .ConfigureAwait(false);
            return ExitUnexpectedError;
        }
        catch (Exception ex)
        {
            await SafeWriteErrorAsync(writer, "UNEXPECTED_ERROR", ex.Message)
                .ConfigureAwait(false);
            return ExitUnexpectedError;
        }
        finally
        {
            if (output is null)
            {
                await SafeFlushAsync(writer).ConfigureAwait(false);
            }
        }
    }

    private static async Task<int> ExecuteAsync(
        StartupOptions options,
        I4Client? i4Client,
        CydiaClient? cydiaClient,
        TextWriter writer,
        CancellationToken ct)
    {
        if (options.SelfCheck)
        {
            if (!I4Signature.SelfTest())
            {
                await WriteErrorAsync(writer, "SELF_CHECK_FAILED", "I4Signature.SelfTest failed")
                    .ConfigureAwait(false);
                return ExitUnexpectedError;
            }

            string? checkedEcid = null;
            string? checkedEcidHex = null;
            if (!string.IsNullOrWhiteSpace(options.Ecid))
            {
                if (!EcidParser.TryParse(options.Ecid, out var ecidVal, out var ecidErr))
                {
                    await WriteErrorAsync(writer, "INVALID_ECID", ecidErr).ConfigureAwait(false);
                    return ExitInvalidArgs;
                }

                checkedEcid = ecidVal.ToString(CultureInfo.InvariantCulture);
                checkedEcidHex = EcidParser.ToHex16(ecidVal);
            }

            var selfCheckResponse = new PipeQueryResponse
            {
                Schema = SchemaVersion,
                Version = AssemblyVersion,
                Ok = true,
                Capabilities = DetectCapabilities(),
                Ecid = checkedEcid,
                EcidHex = checkedEcidHex,
                Product = string.IsNullOrWhiteSpace(options.Product) ? null : options.Product,
                Sources = new Dictionary<string, PipeSourceResult>(StringComparer.Ordinal),
            };
            await WriteJsonAsync(writer, selfCheckResponse).ConfigureAwait(false);
            return ExitOk;
        }

        var ecidError = string.Empty;
        if (string.IsNullOrWhiteSpace(options.Ecid)
            || !EcidParser.TryParse(options.Ecid, out var ecid, out ecidError))
        {
            await WriteErrorAsync(
                writer,
                "INVALID_ECID",
                string.IsNullOrWhiteSpace(options.Ecid) ? "Missing --ecid" : ecidError)
                .ConfigureAwait(false);
            return ExitInvalidArgs;
        }

        var timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
        using var ownedI4 = i4Client is null ? new I4Client(timeout) : null;
        using var ownedCydia = cydiaClient is null ? new CydiaClient(timeout) : null;
        var activeI4 = i4Client ?? ownedI4!;
        var activeCydia = cydiaClient ?? ownedCydia!;

        var sourceResults = new Dictionary<string, PipeSourceResult>(StringComparer.Ordinal);
        foreach (var source in options.Sources)
        {
            ct.ThrowIfCancellationRequested();
            if (source == "i4")
            {
                if (string.IsNullOrWhiteSpace(options.Product))
                {
                    sourceResults["i4"] = new PipeSourceResult(
                        Ok: false,
                        Code: "MISSING_PRODUCT",
                        Message: Strings.Get("K190"),
                        ElapsedMs: 0,
                        Items: Array.Empty<PipeBackupEntry>());
                }
                else
                {
                    var res = await activeI4.QueryBackupsAsync(ecid, options.Product, ct)
                        .ConfigureAwait(false);
                    var items = res.Items
                        .Select(item =>
                        {
                            var (ver, build) = I4Client.SplitIos(item.Ios);
                            return new PipeBackupEntry(ver, build, options.Product);
                        })
                        .ToList();
                    sourceResults["i4"] = new PipeSourceResult(
                        Ok: res.Success,
                        Code: res.Code ?? string.Empty,
                        Message: res.Message,
                        ElapsedMs: (long)res.Elapsed.TotalMilliseconds,
                        Items: items);
                }
            }
            else if (source == "cydia")
            {
                var res = await activeCydia.QueryAsync(ecid, ct).ConfigureAwait(false);
                var items = res.Items
                    .Select(item => new PipeBackupEntry(item.Firmware, item.Build, item.Model))
                    .ToList();
                sourceResults["cydia"] = new PipeSourceResult(
                    Ok: res.Success,
                    Code: string.Empty,
                    Message: res.Message,
                    ElapsedMs: (long)res.Elapsed.TotalMilliseconds,
                    Items: items);
            }
        }

        var response = new PipeQueryResponse
        {
            Schema = SchemaVersion,
            Version = AssemblyVersion,
            Ok = sourceResults.Values.All(s => s.Ok),
            Capabilities = DetectCapabilities(),
            Ecid = ecid.ToString(CultureInfo.InvariantCulture),
            EcidHex = EcidParser.ToHex16(ecid),
            Product = options.Product ?? string.Empty,
            Sources = sourceResults,
        };
        await WriteJsonAsync(writer, response).ConfigureAwait(false);
        return ExitOk;
    }

    private static StreamWriter CreateStdoutWriter()
        => new(Console.OpenStandardOutput(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };

    private static Task WriteErrorAsync(TextWriter writer, string code, string message)
        => WriteJsonAsync(
            writer,
            new PipeQueryResponse
            {
                Schema = SchemaVersion,
                Version = AssemblyVersion,
                Ok = false,
                Capabilities = DetectCapabilities(),
                Error = new PipeErrorInfo(code, message),
            });

    private static Task WriteJsonAsync(TextWriter writer, PipeQueryResponse response)
    {
        var json = JsonSerializer.Serialize(response, PipeJsonContext.Default.PipeQueryResponse);
        return writer.WriteLineAsync(json);
    }
}

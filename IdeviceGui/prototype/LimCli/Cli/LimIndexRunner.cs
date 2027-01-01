using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using IdeviceGui.ViewModels.Library;
using IdeviceIndex;
using LimCli.Resources;
using Microsoft.Data.Sqlite;

namespace LimCli.Cli;

internal enum LimIndexDownloadOutcome
{
    Success,
    Aria2Unavailable,
    NetworkOrDownloadFailed,
    Cancelled,
    BoundaryError,
}

internal sealed record LimIndexDownloadItemResult(string Id, string Status, string? Path, string? Note);

internal sealed record LimIndexDownloadRequest(
    string DbPath,
    string OutDirectory,
    int Concurrency,
    int TimeoutSeconds,
    string ToolkitDirectory,
    string ProgramDirectory,
    string DataDirectory,
    IReadOnlyList<IndexRow> Entries);

internal sealed record LimIndexDownloadResult(
    LimIndexDownloadOutcome Outcome,
    long TotalCount,
    long SucceededCount,
    long FailedCount,
    long CancelledCount,
    string Message,
    IReadOnlyList<LimIndexDownloadItemResult>? Items = null)
{
    public static LimIndexDownloadResult Succeeded(int total, IReadOnlyList<LimIndexDownloadItemResult>? items = null)
        => new(LimIndexDownloadOutcome.Success, total, total, 0, 0, "", items);

    public static LimIndexDownloadResult Failed(
        LimIndexDownloadOutcome outcome,
        int total,
        string message,
        int failed = 1,
        int cancelled = 0)
        => new(outcome, total, outcome == LimIndexDownloadOutcome.Success ? total : 0, failed, cancelled, message);
}

/// <summary>
/// lim index search/download/import 命令实现：全部业务逻辑复用无头 IdeviceIndex.Core。
/// </summary>
internal sealed class LimIndexRunner
{
    private const int MaxLimit = 10000;
    private const int Arch32Mask = 15; // armv6 | armv7 | armv7s | armv7f
    private const int Arch64Mask = 48; // arm64 | arm64e

    private static readonly Regex OsVersionRegex = new(
        @"^\d+(\.\d+){0,3}$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled,
        TimeSpan.FromSeconds(1));

    private readonly ILimContext _ctx;

    public LimIndexRunner(ILimContext ctx) => _ctx = ctx;

    public async Task<LimResult> SearchAsync(
        string? query,
        string? db,
        string? bundle,
        string? udid,
        string? compat,
        string? os,
        string? device,
        string? arch,
        string? origin,
        bool grouped,
        string? limitRaw,
        string? offsetRaw,
        CancellationToken ct)
    {
        const string cmd = "index search";
        var limit = ParseBoundedInt(limitRaw, defaultValue: 50, min: 1, max: MaxLimit, "--limit");
        var offset = ParseBoundedInt(offsetRaw, defaultValue: 0, min: 0, max: int.MaxValue, "--offset");

        int userDeviceMask = 0;
        var hasExplicitDevice = !string.IsNullOrWhiteSpace(device);
        if (hasExplicitDevice)
        {
            userDeviceMask = device!.Trim().ToLowerInvariant() switch
            {
                "iphone" => 2,
                "ipad" => 4,
                "ipod" => 2,
                _ => throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), $"--device={device}")),
            };
        }

        int archMask = 0;
        var hasExplicitArch = !string.IsNullOrWhiteSpace(arch);
        if (hasExplicitArch)
        {
            archMask = arch!.Trim() switch
            {
                "32" => Arch32Mask,
                "64" => Arch64Mask,
                _ => throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), $"--arch={arch}")),
            };
        }

        string? originFilter = null;
        if (!string.IsNullOrWhiteSpace(origin))
        {
            originFilter = origin.Trim().ToLowerInvariant();
            if (originFilter is not ("appstore" or "decrypted" or "resigned"))
                throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), $"--origin={origin}"));
        }

        int maxMinOs = 0;
        var minOsOp = MinOsOperator.LessOrEqual;
        if (!string.IsNullOrWhiteSpace(os))
        {
            var osRaw = os.Trim();
            if (!OsVersionRegex.IsMatch(osRaw) || !IosVersionCatalog.TryParseVersionNum(osRaw, out var parsedOs))
                throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), $"--os={os}"));
            maxMinOs = parsedOs;
        }

        var hasExplicitOs = !string.IsNullOrWhiteSpace(os);

        // index.db 不含屏幕适配元数据，--udid a 与 --compat a 一律明确拒绝（退出码 2）。
        if (string.Equals(compat?.Trim(), "a", StringComparison.OrdinalIgnoreCase)
            || string.Equals(udid?.Trim(), "a", StringComparison.OrdinalIgnoreCase))
        {
            throw UsageError(Strings.Err_IndexAdaptedUnsupported);
        }

        // 设备筛选仅在显式传入 --udid（或 --compat 搭配 --udid）时执行；未传 --udid 严禁触碰 Cli / ToolkitDirectory / 网络。
        if (!string.IsNullOrWhiteSpace(compat) && string.IsNullOrWhiteSpace(udid))
            throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), "--compat requires --udid"));

        var dbPath = ResolveExistingDbPath(db);

        var includeUnknownMinOs = false;
        var includeUnknownDeviceMask = false;
        var includeUnknownArchMask = false;

        if (!string.IsNullOrWhiteSpace(udid))
        {
            var devRunner = new LimCommandRunner(_ctx);
            try
            {
                var target = await devRunner.ResolveTargetAsync(udid, compat, ct).ConfigureAwait(false);
                if (target.Compat == CompatFilterMode.Adapted)
                    throw UsageError(Strings.Err_IndexAdaptedUnsupported);

                var resolvedUdid = await devRunner.ResolveSingleDeviceAsync(target, ct).ConfigureAwait(false);
                var probe = await devRunner.VerifyDeviceIdentityAsync(resolvedUdid, ct).ConfigureAwait(false);
                var compatCtx = DeviceCompatContext.Create(target.Compat, probe.ProductType, probe.Version, probe.HardwareModel);

                if (!hasExplicitOs
                    && !string.IsNullOrWhiteSpace(probe.Version)
                    && IosVersionCatalog.TryParseVersionNum(probe.Version, out var deviceOs))
                {
                    maxMinOs = deviceOs;
                    includeUnknownMinOs = true;
                }

                if (!hasExplicitDevice)
                {
                    if (compatCtx.IsIpad)
                    {
                        userDeviceMask = 2 | 4;
                        includeUnknownDeviceMask = false;
                    }
                    else
                    {
                        var probeMask = ProductTypeToDeviceMask(probe.ProductType);
                        userDeviceMask = probeMask != 0 ? probeMask : 2;
                        includeUnknownDeviceMask = true;
                    }
                }

                if (!hasExplicitArch)
                {
                    if (compatCtx.IsKnown32BitDevice)
                    {
                        archMask = Arch32Mask;
                        includeUnknownArchMask = true;
                    }
                    else if (compatCtx.RequiresArm64)
                    {
                        archMask = Arch64Mask;
                        includeUnknownArchMask = true;
                    }
                }
            }
            catch (LimCliException ex)
            {
                if (ex.Code == ExitCodes.UsageError) throw;
                if (ex.Code == ExitCodes.DeviceError) throw;
                throw new LimCliException(ExitCodes.DeviceError, ex.ErrorType, ex.Message, ex);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new LimCliException(ExitCodes.DeviceError, "DeviceVerifyFailed", ex.Message, ex);
            }
        }

        var indexQuery = new IndexQuery(
            Text: string.IsNullOrWhiteSpace(query) ? "" : query.Trim(),
            DeviceMask: userDeviceMask,
            MaxMinOs: maxMinOs,
            Sort: IndexSort.Title,
            Descending: false,
            MinOsOp: minOsOp,
            SearchScope: new IndexSearchScope(),
            MatchMode: IndexSearchMatchMode.Contains)
        {
            BundleId = string.IsNullOrWhiteSpace(bundle) ? null : bundle.Trim(),
            ArchMask = archMask,
            Origin = originFilter,
            IncludeUnknownMinOs = includeUnknownMinOs,
            IncludeUnknownDeviceMask = includeUnknownDeviceMask,
            IncludeUnknownArchMask = includeUnknownArchMask,
        };

        try
        {
            var (rows, totalCount, totalGroups) = await Task.Run(() =>
            {
                var database = new IndexDatabase(dbPath);
                if (grouped)
                {
                    var groupedResult = database.SearchGroupedWithCountsCancellation(
                        indexQuery, limit, offset, includeSourceCount: false, skipSqlOrder: false, ct);
                    return (groupedResult.Rows, groupedResult.TotalEntries, groupedResult.TotalGroups);
                }

                var flat = database.SearchWithCountCancellation(
                    indexQuery, limit, offset, includeSourceCount: false, skipSqlOrder: false, ct);
                return (flat.Rows, flat.TotalCount, flat.TotalCount);
            }, ct).ConfigureAwait(false);

            var entries = rows.Select(ToEntryDto).ToList();
            var data = new IndexSearchData(dbPath, totalCount, totalGroups, entries.Count, grouped, limit, offset, entries);

            if (!_ctx.Json)
            {
                if (entries.Count == 0)
                {
                    if (!_ctx.Quiet) _ctx.Out.WriteLine(Strings.Out_IndexSearchEmpty);
                }
                else
                {
                    foreach (var entry in entries)
                    {
                        _ctx.Out.WriteLine(Strings.Format(
                            nameof(Strings.Out_IndexSearchLine),
                            entry.Id,
                            entry.Title,
                            entry.Version,
                            entry.MinOs,
                            entry.BundleId));
                    }
                    if (!_ctx.Quiet)
                        _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_IndexSearchSummary), totalCount, entries.Count, totalGroups));
                }
            }

            return LimResult.Ok(cmd, data);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (LimCliException)
        {
            throw;
        }
        catch (SqliteException ex)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "IndexQueryFailed",
                Strings.Format(nameof(Strings.Err_IndexQueryFailed), ex.Message), ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "IndexQueryFailed",
                Strings.Format(nameof(Strings.Err_IndexQueryFailed), ex.Message), ex);
        }
    }

    public async Task<LimResult> SourcesAsync(
        string entryId,
        string? db,
        string? compatArg,
        CancellationToken ct)
    {
        const string cmd = "index sources";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);
        if (string.IsNullOrWhiteSpace(entryId))
            throw UsageError(Strings.Format(nameof(Strings.Err_InvalidArguments), "entry-id"));

        var id = entryId.Trim();
        var dbPath = ResolveExistingDbPath(db);

        try
        {
            var items = await Task.Run(() =>
            {
                var database = new IndexDatabase(dbPath);
                var row = database.GetById(id);
                if (row is null)
                    throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), id));

                var sources = database.GetSources(id);
                var result = new List<IndexSourceItemDto>(sources.Count);
                for (var i = 0; i < sources.Count; i++)
                {
                    var s = sources[i];
                    result.Add(new IndexSourceItemDto(
                        Id: i + 1,
                        Url: s.Url,
                        Kind: string.IsNullOrWhiteSpace(s.Page) ? "direct" : "page",
                        Provider: string.IsNullOrWhiteSpace(s.SourceId) ? null : s.SourceId,
                        Priority: i,
                        Verified: !string.IsNullOrWhiteSpace(s.Sha256)));
                }
                return result;
            }, ct).ConfigureAwait(false);

            var data = new IndexSourcesData(dbPath, id, items.Count, items);
            if (!_ctx.Json)
            {
                foreach (var src in items)
                {
                    _ctx.Out.WriteLine($"{src.Id}  {src.Url}  [{src.Kind}]  {(src.Verified ? "verified" : "unverified")}");
                }
            }

            return LimResult.Ok(cmd, data);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (LimCliException)
        {
            throw;
        }
        catch (SqliteException ex)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "IndexQueryFailed",
                Strings.Format(nameof(Strings.Err_IndexQueryFailed), ex.Message), ex);
        }
    }

    public async Task<LimResult> DownloadAsync(
        string[]? entryIds,
        string? db,
        string? outDir,
        string? concurrencyRaw,
        string? timeoutRaw,
        CancellationToken ct)
    {
        const string cmd = "index download";
        if (entryIds is null || entryIds.Length == 0)
            throw UsageError(Strings.Err_IndexInvalidArgumentEmptyIds);

        var ids = new List<string>(entryIds.Length);
        foreach (var raw in entryIds)
        {
            if (string.IsNullOrWhiteSpace(raw))
                throw UsageError(Strings.Err_IndexInvalidArgumentEmptyIds);
            ids.Add(raw.Trim());
        }

        if (ids.Distinct(StringComparer.OrdinalIgnoreCase).Count() != ids.Count)
            throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument),
                string.Join(",", ids)));

        var concurrency = ParseBoundedInt(concurrencyRaw, defaultValue: 4,
            min: DownloadSettings.MinConcurrency, max: DownloadSettings.MaxConcurrency, "--concurrency");
        var timeoutSeconds = ParseBoundedInt(timeoutRaw, defaultValue: 60,
            min: DownloadSettings.MinTimeoutSeconds, max: DownloadSettings.MaxTimeoutSeconds, "--timeout");

        var dataDirectory = Path.GetFullPath(_ctx.DataDirectory);
        var settingsPath = Path.Combine(dataDirectory, "indexer.json");
        string resolvedOutDir;
        try
        {
            resolvedOutDir = string.IsNullOrWhiteSpace(outDir)
                ? Path.GetFullPath(IndexerCoreSettings.LoadDownloadSettings(settingsPath, _ctx.ProgramDirectory).Dir)
                : Path.GetFullPath(outDir.Trim().Trim('"'));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), ex.Message));
        }

        LimStartup.EnsureSafeWritePath(resolvedOutDir, outDir);
        if (!string.IsNullOrWhiteSpace(outDir))
            LimStartup.EnsureSafeWritePath(outDir!.Trim().Trim('"'), outDir);
        var dbPath = ResolveExistingDbPath(db);

        List<IndexRow> entries;
        var database = new IndexDatabase(dbPath);
        try
        {
            entries = new List<IndexRow>(ids.Count);
            foreach (var id in ids)
            {
                var row = database.GetById(id);
                if (row is null)
                    throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), id));
                var sources = database.GetSources(id).Where(s => !string.IsNullOrWhiteSpace(s.Url)).ToList();
                if (sources.Count == 0)
                {
                    throw new LimCliException(ExitCodes.PreconditionFailed, "NoDownloadSource",
                        Strings.Format(nameof(Strings.Err_IndexNoDownloadSource), id));
                }
                entries.Add(row);
            }
        }
        catch (LimCliException)
        {
            throw;
        }
        catch (SqliteException ex)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "IndexQueryFailed",
                Strings.Format(nameof(Strings.Err_IndexQueryFailed), ex.Message), ex);
        }

        if (_ctx.DryRun)
        {
            return LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "validate-entries", "check-out-dir", "download-via-aria2" },
                new Dictionary<string, object?>
                {
                    ["dbPath"] = dbPath,
                    ["outDir"] = resolvedOutDir,
                    ["entryIds"] = ids,
                    ["concurrency"] = concurrency,
                    ["timeoutSeconds"] = timeoutSeconds,
                });
        }

        var request = new LimIndexDownloadRequest(
            dbPath,
            resolvedOutDir,
            concurrency,
            timeoutSeconds,
            _ctx.ToolkitDirectory,
            _ctx.ProgramDirectory,
            dataDirectory,
            entries);

        var runner = _ctx.IndexDownloadRunner ?? LimIndexDefaultDownload.RunAsync;
        LimIndexDownloadResult result;
        try
        {
            result = await runner(request, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new LimCliException(ExitCodes.NetworkError, "DownloadFailed",
                Strings.Format(nameof(Strings.Err_IndexDownloadFailed), ex.Message), ex);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "BoundaryRejected",
                Strings.Format(nameof(Strings.Err_IndexBoundaryRejected), ex.Message), ex);
        }

        var items = (result.Items ?? entries.Select(e => new LimIndexDownloadItemResult(
            e.Id,
            result.Outcome == LimIndexDownloadOutcome.Success ? "succeeded" : result.Outcome.ToString().ToLowerInvariant(),
            null,
            null))).ToList();
        var summary = new IndexDownloadData(
            dbPath,
            resolvedOutDir,
            result.TotalCount == 0 ? ids.Count : result.TotalCount,
            result.SucceededCount,
            result.FailedCount,
            result.CancelledCount,
            items);

        switch (result.Outcome)
        {
            case LimIndexDownloadOutcome.Success:
                if (!_ctx.Json && !_ctx.Quiet)
                    _ctx.Out.WriteLine(Strings.Format(
                        nameof(Strings.Out_IndexDownloadSummary),
                        summary.TotalCount,
                        summary.SucceededCount,
                        summary.FailedCount,
                        summary.CancelledCount));
                return LimResult.Ok(cmd, summary);

            case LimIndexDownloadOutcome.Aria2Unavailable:
                throw new LimCliException(ExitCodes.ExternalFailure, "Aria2Unavailable",
                    Strings.Format(nameof(Strings.Err_IndexAria2Unavailable), result.Message), null, summary);

            case LimIndexDownloadOutcome.NetworkOrDownloadFailed:
                throw new LimCliException(ExitCodes.NetworkError, "DownloadFailed",
                    Strings.Format(nameof(Strings.Err_IndexDownloadFailed), result.Message), null, summary);

            case LimIndexDownloadOutcome.Cancelled:
                throw new LimCliException(ExitCodes.Cancelled, "Cancelled", Strings.Err_Cancelled, null, summary);

            default:
                throw new LimCliException(ExitCodes.ExternalFailure, "BoundaryRejected",
                    Strings.Format(nameof(Strings.Err_IndexBoundaryRejected), result.Message), null, summary);
        }
    }

    public async Task<LimResult> ImportAsync(
        string? source,
        string? db,
        string? modeRaw,
        bool noMergeSources,
        bool noVerifyBase,
        bool allowInsecureHttp = false,
        CancellationToken ct = default)
    {
        const string cmd = "index import";
        IndexImportMode mode;
        var modeText = string.IsNullOrWhiteSpace(modeRaw) ? "full" : modeRaw.Trim().ToLowerInvariant();
        switch (modeText)
        {
            case "full":
                mode = IndexImportMode.FullReplace;
                break;
            case "incremental":
                mode = IndexImportMode.Incremental;
                break;
            default:
                throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), $"--mode={modeRaw}"));
        }

        if (string.IsNullOrWhiteSpace(source))
            throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), "source"));

        string targetDbPath;
        try
        {
            targetDbPath = string.IsNullOrWhiteSpace(db)
                ? ResolveDefaultDbPath(_ctx)
                : Path.GetFullPath(db.Trim().Trim('"'));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), ex.Message));
        }

        LimStartup.EnsureSafeWritePath(targetDbPath, db);
        if (!string.IsNullOrWhiteSpace(db))
            LimStartup.EnsureSafeWritePath(db!.Trim().Trim('"'), db);
        var targetDir = Path.GetDirectoryName(targetDbPath)!;
        var settingsPath = Path.Combine(Path.GetFullPath(_ctx.DataDirectory), "indexer.json");
        var options = new IndexImportOptions(mode, MergeSources: !noMergeSources, VerifyBaseRevision: !noVerifyBase);

        try
        {
            IndexImportResult result;
            var trimmedSource = source.Trim();
            var isRemote = trimmedSource.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                           || trimmedSource.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

            if (isRemote)
            {
                if (!Uri.TryCreate(trimmedSource, UriKind.Absolute, out _))
                    throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), $"source={source}"));
                if (_ctx.DryRun)
                {
                    return LimCommandRunner.CreateDryRun(
                        _ctx,
                        cmd,
                        udid: null,
                        new[] { "validate-source", "download-remote-index", "import-database" },
                        new Dictionary<string, object?>
                        {
                            ["source"] = trimmedSource,
                            ["isRemote"] = true,
                            ["targetDbPath"] = targetDbPath,
                            ["mode"] = modeText,
                            ["mergeSources"] = !noMergeSources,
                            ["verifyBase"] = !noVerifyBase,
                            ["allowInsecureHttp"] = allowInsecureHttp,
                        });
                }

                Directory.CreateDirectory(targetDir);
                result = await IndexImporter.DownloadAndApplyUpdateAsync(
                    trimmedSource,
                    programDir: targetDir,
                    currentDbPath: targetDbPath,
                    mode: mode,
                    mergeSources: !noMergeSources,
                    settingsPath: settingsPath,
                    progress: null,
                    ct: ct,
                    httpHandler: _ctx.HttpMessageHandler,
                    verifyBaseRevision: !noVerifyBase,
                    allowInsecureHttp: allowInsecureHttp,
                    allowUnverifiedDb: false,
                    targetDbPathOverride: targetDbPath,
                    targetBaseDirOverride: targetDir).ConfigureAwait(false);
            }
            else
            {
                var fullSource = Path.GetFullPath(trimmedSource.Trim('"'));
                if (!File.Exists(fullSource))
                    throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), $"source={fullSource}"));

                var lowerName = Path.GetFileName(fullSource).ToLowerInvariant();
                var isSqlite = lowerName.EndsWith(".db", StringComparison.Ordinal) || lowerName.EndsWith(".sqlite", StringComparison.Ordinal);
                var isJson = string.Equals(lowerName, "manifest.json", StringComparison.Ordinal)
                             || lowerName.EndsWith(".jsonl.gz", StringComparison.Ordinal)
                             || lowerName.EndsWith(".jsonl", StringComparison.Ordinal)
                             || lowerName.EndsWith(".json", StringComparison.Ordinal);
                if (!isSqlite && !isJson)
                    throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), $"source={fullSource}"));

                if (_ctx.DryRun)
                {
                    return LimCommandRunner.CreateDryRun(
                        _ctx,
                        cmd,
                        udid: null,
                        new[] { "validate-source", "import-database" },
                        new Dictionary<string, object?>
                        {
                            ["source"] = fullSource,
                            ["isRemote"] = false,
                            ["targetDbPath"] = targetDbPath,
                            ["mode"] = modeText,
                            ["mergeSources"] = !noMergeSources,
                            ["verifyBase"] = !noVerifyBase,
                        });
                }

                Directory.CreateDirectory(targetDir);
                if (isSqlite)
                {
                    result = await IndexImporter.ImportDatabaseFileToTargetAsync(fullSource, targetDbPath, ct).ConfigureAwait(false);
                }
                else
                {
                    result = await IndexImporter.ImportJsonAsync(
                        fullSource, targetDbPath, options, currentExternalDbPath: null, progress: null, ct: ct).ConfigureAwait(false);
                }
            }

            var data = new IndexImportData(
                result.TargetDbPath,
                result.TotalEntries,
                result.UpsertedCount,
                result.DeletedCount,
                result.Revision,
                result.WasIncremental);

            if (!_ctx.Json && !_ctx.Quiet)
            {
                var shortRevision = string.IsNullOrEmpty(data.Revision)
                    ? "-"
                    : (data.Revision.Length > 12 ? data.Revision[..12] : data.Revision);
                _ctx.Out.WriteLine(Strings.Format(
                    nameof(Strings.Out_IndexImportSummary),
                    data.TargetDbPath,
                    data.TotalEntries,
                    data.UpsertedCount,
                    data.DeletedCount,
                    shortRevision,
                    data.WasIncremental ? Strings.Lbl_Yes : Strings.Lbl_No));
            }

            return LimResult.Ok(cmd, data);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (LimCliException)
        {
            throw;
        }
        catch (HttpRequestException ex)
        {
            throw new LimCliException(ExitCodes.NetworkError, "NetworkError",
                Strings.Format(nameof(Strings.Err_IndexNetworkFailed), ex.Message), ex);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidDataException or JsonException
                                   or FileNotFoundException or DirectoryNotFoundException)
        {
            throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), ex.Message), ex);
        }
        catch (SqliteException ex)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "ImportFailed",
                Strings.Format(nameof(Strings.Err_IndexImportFailed), ex.Message), ex);
        }
        catch (Exception ex)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "ImportFailed",
                Strings.Format(nameof(Strings.Err_IndexImportFailed), ex.Message), ex);
        }
    }

    internal static string ResolveDefaultDbPath(ILimContext ctx)
    {
        if (ctx.HasDataDirectoryOverride || ctx.SkipEnvironmentSetup)
            return Path.Combine(Path.GetFullPath(ctx.DataDirectory), "index.db");

        var settingsPath = Path.Combine(Path.GetFullPath(ctx.DataDirectory), "indexer.json");
        return IndexImporter.ResolveStartupDbPath(
            cliDbArg: null,
            settingsPath: settingsPath,
            programDir: ctx.WritableRootDirectory);
    }

    private string ResolveExistingDbPath(string? dbArg)
    {
        var explicitDb = !string.IsNullOrWhiteSpace(dbArg);
        string fullPath;
        try
        {
            fullPath = explicitDb
                ? Path.GetFullPath(dbArg!.Trim().Trim('"'))
                : ResolveDefaultDbPath(_ctx);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw UsageError(Strings.Format(nameof(Strings.Err_IndexInvalidArgument), ex.Message));
        }

        if (!File.Exists(fullPath))
        {
            if (explicitDb)
                throw UsageError(Strings.Format(nameof(Strings.Err_IndexDbNotFound), fullPath));
            throw new LimCliException(ExitCodes.PreconditionFailed, "IndexDatabaseNotFound",
                Strings.Format(nameof(Strings.Err_IndexDbNotFound), fullPath));
        }

        return fullPath;
    }

    private static int ParseBoundedInt(string? raw, int defaultValue, int min, int max, string optionName)
    {
        if (!LimCommandRunner.TryParseBoundedInt(raw, defaultValue, min, max, out var value))
        {
            var message = optionName == "--timeout"
                ? Strings.Format(nameof(Strings.Err_InvalidTimeout), raw, min, max)
                : Strings.Format(nameof(Strings.Err_IndexInvalidArgument), $"{optionName}={raw} ({min}-{max})");
            throw UsageError(message);
        }
        return value;
    }

    private static int ProductTypeToDeviceMask(string? productType)
    {
        if (string.IsNullOrWhiteSpace(productType)) return 0;
        if (productType.StartsWith("iPhone", StringComparison.OrdinalIgnoreCase)
            || productType.StartsWith("iPod", StringComparison.OrdinalIgnoreCase))
            return 2;
        if (productType.StartsWith("iPad", StringComparison.OrdinalIgnoreCase)) return 4;
        if (productType.StartsWith("AppleTV", StringComparison.OrdinalIgnoreCase)) return 8;
        return 0;
    }

    private static LimCliException UsageError(string message, Exception? inner = null)
        => new(ExitCodes.UsageError, "InvalidArgument", message, inner);

    private static IndexSearchEntryDto ToEntryDto(IndexRow row) => new(
        row.Id,
        row.BundleId,
        row.Title,
        row.Version,
        row.MinOs,
        row.Size,
        row.SizeExact,
        row.DeviceMask,
        row.Category,
        row.Developer,
        row.IsGroup,
        row.GroupCount,
        row.SourceCount);
}

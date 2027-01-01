using System.Globalization;
using System.IO;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Imaging;
using IdeviceGui.Services.Parsing;
using IdeviceGui.Services.Security;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using LimCli.Resources;
using Microsoft.Data.Sqlite;

namespace LimCli.Cli;

/// <summary>
/// `lim lib` 扩展命令实现：统计（`stats`）、维护（`remove`/`prune-missing`/`clean-icons`/`dedup`/`check-db`）
/// 与加密 Apple ID 库管理（`appleid`）。直接复用 <c>IdeviceGui.Core</c>，严禁创建空库或写入明文账号。
/// </summary>
internal sealed class LimLibMaintenanceRunner
{
    private readonly ILimContext _ctx;

    public LimLibMaintenanceRunner(ILimContext ctx) => _ctx = ctx;

    private string LibraryDbPath => Path.Combine(_ctx.DataDirectory, "library.db");

    internal static void EnsureLibraryDbExists(string dbPath)
    {
        if (!File.Exists(dbPath))
        {
            throw new LimCliException(
                ExitCodes.PreconditionFailed,
                "LibDatabaseNotFound",
                Strings.Format(nameof(Strings.Err_LibDatabaseNotFound), dbPath));
        }
    }

    internal static ScanRootRow ResolveScanRootOrThrow(AppDatabase db, string raw)
    {
        var roots = ScanRootStore.List(db);
        var trimmed = raw.Trim().Trim('"');
        if (long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rootId) && rootId > 0)
        {
            var byId = roots.FirstOrDefault(r => r.Id == rootId);
            if (byId is not null) return byId;
        }

        string? normalized = null;
        try { normalized = ScanRootStore.Normalize(Path.GetFullPath(trimmed)); }
        catch { normalized = null; }

        if (normalized is not null)
        {
            var byPath = roots.FirstOrDefault(r =>
                string.Equals(ScanRootStore.Normalize(r.Path), normalized, StringComparison.OrdinalIgnoreCase));
            if (byPath is not null) return byPath;
        }

        throw new LimCliException(
            ExitCodes.UsageError,
            "ScanRootNotFound",
            Strings.Format(nameof(Strings.Err_ScanRootNotFound), raw));
    }

    // ── lib stats ───────────────────────────────────────────────────────────

    public Task<LimResult> StatsAsync(string? rootArg, CancellationToken ct)
    {
        const string cmd = "lib stats";
        ct.ThrowIfCancellationRequested();

        EnsureLibraryDbExists(LibraryDbPath);
        var db = _ctx.OpenDatabase();
        var scanRoots = ScanRootStore.List(db);
        IReadOnlySet<long>? includedRootIds = null;
        string? filteredRoot = null;
        if (!string.IsNullOrWhiteSpace(rootArg))
        {
            var root = ResolveScanRootOrThrow(db, rootArg);
            includedRootIds = new HashSet<long> { root.Id };
            filteredRoot = root.Path;
        }

        var rows = PackageStore.LoadAll(db);
        var statItems = new List<LibraryStatsItem>(rows.Count);
        var minOsAcc = new Dictionary<string, (int Count, long FileBytes, long AppBytes)>(StringComparer.Ordinal);

        foreach (var row in rows)
        {
            var originKey = NormalizeOriginKey(row.OriginKind);
            var cryptKey = NormalizeCryptKey(row.CryptState);
            var archKey = ArchTextFormatter.FormatArch(row.Arch);
            var familyKey = NormalizeDeviceFamilyKey(row.DeviceFamily);
            statItems.Add(new LibraryStatsItem(
                row.ScanRootId,
                row.ExistsFlag,
                row.BundleId ?? "",
                originKey,
                cryptKey,
                archKey,
                familyKey,
                row.ParseState,
                row.FileSize,
                row.AppSize));

            if (row.ExistsFlag && (includedRootIds is null || includedRootIds.Contains(row.ScanRootId)))
            {
                var bucketKey = FormatMinOsMajorBucket(row.MinOs);
                var prev = minOsAcc.GetValueOrDefault(bucketKey);
                var fileBytes = row.FileSize > 0 ? row.FileSize : 0L;
                var appBytes = row.AppSize > 0 ? row.AppSize : 0L;
                minOsAcc[bucketKey] = (prev.Count + 1, prev.FileBytes + fileBytes, prev.AppBytes + appBytes);
            }
        }

        var report = LibraryStatsCalculator.Compute(statItems, includedRootIds);
        var rootMeta = scanRoots.ToDictionary(r => r.Id);
        var rootSummaries = report.Roots.Select(rs =>
        {
            rootMeta.TryGetValue(rs.ScanRootId, out var meta);
            return new LibStatsRootData(
                rs.ScanRootId,
                meta?.Path ?? "",
                meta?.Enabled ?? false,
                rs.OnlineCount,
                rs.MissingCount,
                rs.FileSizeBytes,
                rs.AppSizeBytes);
        }).ToList();

        var denom = report.OnlineCount > 0 ? (double)report.OnlineCount : 0d;
        var minOsBuckets = minOsAcc
            .OrderBy(kv => kv.Key == LibraryStatsCalculator.EmptyKey ? 1 : 0)
            .ThenBy(kv => ParseMajorSortKey(kv.Key))
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new LibStatsBucketData(
                kv.Key,
                kv.Value.Count,
                denom > 0 ? kv.Value.Count / denom : 0d,
                kv.Value.FileBytes,
                kv.Value.AppBytes))
            .ToList();

        var data = new LibStatsData(
            filteredRoot,
            report.OnlineCount + report.MissingCount,
            report.OnlineCount,
            report.MissingCount,
            report.UniqueBundleCount,
            report.TotalFileSizeBytes,
            report.TotalAppSizeBytes,
            rootSummaries,
            report.Origins.Select(ToBucketData).ToList(),
            report.CryptStatuses.Select(ToBucketData).ToList(),
            report.Arches.Select(ToBucketData).ToList(),
            report.DeviceFamilies.Select(ToBucketData).ToList(),
            minOsBuckets,
            report.States.Select(ToBucketData).ToList(),
            report.FileSizeBuckets.Select(ToBucketData).ToList(),
            report.AppSizeBuckets.Select(ToBucketData).ToList());

        if (!_ctx.Json)
        {
            _ctx.Out.WriteLine(Strings.Format(
                nameof(Strings.Out_LibStatsSummary),
                data.TotalPackages,
                data.OnlineCount,
                data.MissingCount,
                data.UniqueBundleCount,
                LibraryStatsCalculator.FormatBytes(data.TotalFileSizeBytes),
                LibraryStatsCalculator.FormatBytes(data.TotalAppSizeBytes)));
            WriteBuckets(Strings.Lbl_CryptStatus, data.CryptStatuses);
            WriteBuckets(Strings.Lbl_Origin, data.Origins);
            WriteBuckets(Strings.Lbl_Arch, data.Arches);
            WriteBuckets(Strings.Lbl_DeviceFamily, data.DeviceFamilies);
            WriteBuckets(Strings.Lbl_MinOs, data.MinOs);
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    private void WriteBuckets(string title, IReadOnlyList<LibStatsBucketData> buckets)
    {
        if (buckets.Count == 0) return;
        _ctx.Out.WriteLine($"[{title}]");
        foreach (var b in buckets)
            _ctx.Out.WriteLine($"  {b.Key}: {b.Count} ({b.Ratio * 100:0.#}%)  {LibraryStatsCalculator.FormatBytes(b.FileSizeBytes)}");
    }

    private static LibStatsBucketData ToBucketData(LibraryStatsBucket b)
        => new(b.Key, b.Count, b.Ratio, b.FileSizeBytes, b.AppSizeBytes);

    internal static string NormalizeOriginKey(string? kind) => (kind ?? "").Trim().ToLowerInvariant() switch
    {
        PackageOrigin.Original or "appstore" => PackageOrigin.Original,
        PackageOrigin.Resigned => PackageOrigin.Resigned,
        PackageOrigin.Decrypted => PackageOrigin.Decrypted,
        _ => "unknown",
    };

    internal static string NormalizeCryptKey(string? cryptState) => (cryptState ?? "").Trim().ToLowerInvariant() switch
    {
        "encrypted" => "encrypted",
        "decrypted" => "decrypted",
        "unencrypted" => "unencrypted",
        "mixed" => "mixed",
        _ => "unknown",
    };

    internal static string NormalizeDeviceFamilyKey(string? deviceFamily)
    {
        if (string.IsNullOrWhiteSpace(deviceFamily)) return "unknown";
        var hasPhone = deviceFamily.Contains('1')
                       || deviceFamily.Contains("iPhone", StringComparison.OrdinalIgnoreCase)
                       || deviceFamily.Contains("iPod", StringComparison.OrdinalIgnoreCase);
        var hasPad = deviceFamily.Contains('2')
                     || deviceFamily.Contains("iPad", StringComparison.OrdinalIgnoreCase);
        var isUniversal = deviceFamily.Contains("Universal", StringComparison.OrdinalIgnoreCase) || (hasPhone && hasPad);
        if (isUniversal) return "universal";
        if (hasPad) return "ipad";
        if (hasPhone) return "iphone";
        return "unknown";
    }

    private static string FormatMinOsMajorBucket(string? minOs)
    {
        if (string.IsNullOrWhiteSpace(minOs) || !DeviceCompat.TryParse(minOs, out var parts) || parts.Length == 0)
            return LibraryStatsCalculator.EmptyKey;
        return $"iOS {parts[0]}";
    }

    private static int ParseMajorSortKey(string bucketKey)
    {
        if (bucketKey.StartsWith("iOS ", StringComparison.Ordinal)
            && int.TryParse(bucketKey[4..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var major))
            return major;
        return int.MaxValue;
    }

    // ── lib remove ──────────────────────────────────────────────────────────

    public Task<LimResult> RemoveAsync(IReadOnlyList<string> libIdRaws, bool deleteFile, CancellationToken ct)
    {
        const string cmd = "lib remove";
        ct.ThrowIfCancellationRequested();

        if (libIdRaws is null || libIdRaws.Count == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "lib-id"));

        EnsureLibraryDbExists(LibraryDbPath);
        var db = _ctx.OpenDatabase();
        var ids = new List<long>(libIdRaws.Count);
        var rows = new List<PackageRow>(libIdRaws.Count);
        var seen = new HashSet<long>();
        foreach (var raw in libIdRaws)
        {
            if (!long.TryParse((raw ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var libId) || libId <= 0)
                throw new LimCliException(ExitCodes.UsageError, "InvalidOptionValue", Strings.Format(nameof(Strings.Err_InvalidLibId), raw ?? ""));
            if (!seen.Add(libId)) continue;

            var row = PackageStore.LoadById(db, libId);
            if (row is null)
                throw new LimCliException(ExitCodes.UsageError, "LibPackageNotFound", Strings.Format(nameof(Strings.Err_LibPackageNotFound), libId));
            ids.Add(libId);
            rows.Add(row);
        }

        // 安全红线：--delete-file 在删除任何记录或文件前，必须先对所有路径做 EnsureSafeWritePath 校验。
        var validatedPaths = new List<string>();
        if (deleteFile)
        {
            foreach (var row in rows)
            {
                if (string.IsNullOrWhiteSpace(row.FilePath)) continue;
                var full = Path.GetFullPath(row.FilePath);
                LimStartup.EnsureSafeWritePath(full, row.FilePath);
                validatedPaths.Add(full);
            }
        }

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                deleteFile ? new[] { "validate-paths", "delete-db-records", "delete-files" } : new[] { "delete-db-records" },
                new Dictionary<string, object?>
                {
                    ["ids"] = ids,
                    ["deleteFiles"] = deleteFile,
                    ["paths"] = validatedPaths,
                }));
        }

        var removed = PackageStore.DeleteMissingByIds(db, ids);
        var deletedFiles = 0;
        var missingFiles = 0;
        var failedFiles = new List<string>();
        if (deleteFile)
        {
            foreach (var path in validatedPaths)
            {
                if (!File.Exists(path))
                {
                    missingFiles++;
                    continue;
                }
                try
                {
                    File.Delete(path);
                    deletedFiles++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failedFiles.Add($"{path}: {ex.Message}");
                }
            }
        }

        var data = new LibRemoveData(removed, deleteFile, deletedFiles, missingFiles, failedFiles);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_LibRemoved), removed, deletedFiles, failedFiles.Count));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    // ── lib prune-missing ───────────────────────────────────────────────────

    public Task<LimResult> PruneMissingAsync(CancellationToken ct)
    {
        const string cmd = "lib prune-missing";
        ct.ThrowIfCancellationRequested();

        EnsureLibraryDbExists(LibraryDbPath);
        var db = _ctx.OpenDatabase();

        if (_ctx.DryRun)
        {
            var missingCount = PackageStore.LoadAll(db).Count(r => !r.ExistsFlag);
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "delete-missing-records" },
                new Dictionary<string, object?> { ["wouldRemove"] = missingCount }));
        }

        var removed = PackageStore.DeleteMissing(db);
        var data = new LibPruneMissingData(removed);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_LibPruned), removed));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    // ── lib clean-icons ─────────────────────────────────────────────────────

    public Task<LimResult> CleanIconsAsync(CancellationToken ct)
    {
        const string cmd = "lib clean-icons";
        ct.ThrowIfCancellationRequested();

        EnsureLibraryDbExists(LibraryDbPath);
        var db = _ctx.OpenDatabase();
        var liveKeys = PackageStore.LoadLiveIconKeys(db);

        try
        {
            var store = IconBlobStore.ForDirectory(_ctx.DataDirectory);
            if (_ctx.DryRun)
            {
                var stats = store.GetDiskStats(liveKeys);
                return Task.FromResult(LimCommandRunner.CreateDryRun(
                    _ctx,
                    cmd,
                    udid: null,
                    new[] { "scan-icon-blobs", "evict-unreferenced-icons" },
                    new Dictionary<string, object?>
                    {
                        ["unreferencedCount"] = stats.UnreferencedCount,
                        ["unreferencedBytes"] = stats.UnreferencedBytes,
                        ["totalCount"] = stats.TotalCount,
                        ["totalBytes"] = stats.TotalBytes,
                    }));
            }

            var evicted = store.ManualEvictUnreferenced(liveKeys, minAgeMinutes: 0);
            var data = new LibCleanIconsData(
                evicted.RemovedCount,
                evicted.FreedBytes,
                evicted.RemainingCount,
                evicted.RemainingBytes);
            if (!_ctx.Json && !_ctx.Quiet)
            {
                _ctx.Out.WriteLine(Strings.Format(
                    nameof(Strings.Out_LibCleanedIcons),
                    data.RemovedIcons,
                    LibraryStatsCalculator.FormatBytes(data.FreedBytes),
                    data.RemainingIcons));
            }
            return Task.FromResult(LimResult.Ok(cmd, data));
        }
        finally
        {
            IconBlobStore.CloseDirectory(_ctx.DataDirectory);
        }
    }

    // ── lib dedup ───────────────────────────────────────────────────────────

    public Task<LimResult> DedupAsync(string? byRaw, string? limitRaw, CancellationToken ct)
    {
        const string cmd = "lib dedup";
        ct.ThrowIfCancellationRequested();

        var by = string.IsNullOrWhiteSpace(byRaw) ? "bundle-version" : byRaw.Trim().ToLowerInvariant();
        if (by is not ("bundle" or "bundle-version"))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidOptionValue",
                Strings.Format(nameof(Strings.Err_InvalidArguments), $"--by '{byRaw}' (bundle|bundle-version)"));
        }

        var limit = LimCommandRunner.ParsePositiveInt(limitRaw, 100, "InvalidOptionValue", nameof(Strings.Err_InvalidLimit));
        EnsureLibraryDbExists(LibraryDbPath);
        var db = _ctx.OpenDatabase();
        var rows = PackageStore.LoadAll(db)
            .Where(r => r.ExistsFlag && !string.IsNullOrWhiteSpace(r.BundleId))
            .ToList();

        var grouped = rows
            .GroupBy(
                r => by == "bundle"
                    ? (r.BundleId!.Trim().ToUpperInvariant(), "")
                    : (r.BundleId!.Trim().ToUpperInvariant(), (r.Version ?? "").Trim().ToUpperInvariant()))
            .Where(g => g.Count() > 1)
            .Select(g =>
            {
                var items = g
                    .OrderByDescending(r => r.FileSize)
                    .ThenBy(r => r.Id)
                    .Select(r => new LibDedupItemData(
                        r.Id,
                        r.BundleId ?? "",
                        r.DisplayName ?? r.BundleId ?? "",
                        r.Version ?? "",
                        r.FileSize,
                        r.FilePath))
                    .ToList();
                var totalBytes = items.Sum(i => Math.Max(0L, i.FileSize));
                var maxBytes = items.Max(i => Math.Max(0L, i.FileSize));
                var key = by == "bundle" ? items[0].BundleId : $"{items[0].BundleId}@{items[0].Version}";
                return new LibDedupGroupData(
                    key,
                    items[0].BundleId,
                    by == "bundle" ? null : items[0].Version,
                    items.Count,
                    totalBytes,
                    Math.Max(0L, totalBytes - maxBytes),
                    items);
            })
            .OrderByDescending(g => g.ReclaimableBytes)
            .ThenByDescending(g => g.Count)
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var returned = grouped.Take(limit).ToList();
        var data = new LibDedupData(
            by,
            grouped.Count,
            returned.Count,
            grouped.Sum(g => g.Count - 1),
            grouped.Sum(g => g.ReclaimableBytes),
            returned);

        if (!_ctx.Json)
        {
            if (returned.Count == 0)
            {
                if (!_ctx.Quiet) _ctx.Out.WriteLine(Strings.Out_LibDedupEmpty);
            }
            else
            {
                foreach (var g in returned)
                {
                    _ctx.Out.WriteLine($"[{g.Key}] x{g.Count}  reclaimable={LibraryStatsCalculator.FormatBytes(g.ReclaimableBytes)}");
                    foreach (var item in g.Items)
                        _ctx.Out.WriteLine($"  #{item.Id}  {LibraryStatsCalculator.FormatBytes(item.FileSize)}  {item.FilePath}");
                }
                if (!_ctx.Quiet)
                {
                    _ctx.Out.WriteLine(Strings.Format(
                        nameof(Strings.Out_LibDedupSummary),
                        data.TotalGroups,
                        data.DuplicateFiles,
                        LibraryStatsCalculator.FormatBytes(data.ReclaimableBytes)));
                }
            }
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    // ── lib check-db ────────────────────────────────────────────────────────

    public Task<LimResult> CheckDbAsync(CancellationToken ct)
    {
        const string cmd = "lib check-db";
        ct.ThrowIfCancellationRequested();

        EnsureLibraryDbExists(LibraryDbPath);
        string status;
        string detail;
        bool healthy;
        try
        {
            using var conn = SqlitePrimitives.NewConnection(LibraryDbPath, SqliteOpenMode.ReadOnly, SqlitePrimitives.DefaultBusyTimeoutMs);
            using var pragma = conn.CreateCommand();
            pragma.CommandText = "PRAGMA quick_check(10);";
            var lines = new List<string>();
            using var reader = pragma.ExecuteReader();
            while (reader.Read())
            {
                if (!reader.IsDBNull(0))
                    lines.Add(reader.GetString(0));
            }
            detail = lines.Count == 0 ? "quick_check returned no rows" : string.Join("; ", lines);
            healthy = lines.Count == 1 && string.Equals(lines[0].Trim(), "ok", StringComparison.OrdinalIgnoreCase);
            status = healthy ? "ok" : "corrupt";
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26)
        {
            status = "corrupt";
            healthy = false;
            detail = $"{ex.GetType().Name}: {ex.Message}";
        }
        catch (Exception ex)
        {
            status = "indeterminate";
            healthy = false;
            detail = $"{ex.GetType().Name}: {ex.Message}";
        }

        var data = new LibCheckDbData(LibraryDbPath, status, healthy, detail);
        if (!_ctx.Json)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_LibCheckDb), status, detail));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    // ── lib appleid ─────────────────────────────────────────────────────────

    public Task<LimResult> AppleIdListAsync(bool reveal, CancellationToken ct)
    {
        const string cmd = "lib appleid list";
        ct.ThrowIfCancellationRequested();

        var vault = new AppleIdVault(_ctx.DataDirectory);
        var exists = File.Exists(vault.VaultPath);
        if (exists) vault.Load();

        var ids = vault.GetMyAppleIds();
        var items = ids
            .Select(id => new AppleIdListItem(AppleIdVault.MaskAppleId(id), reveal ? id : null))
            .ToList();
        var data = new AppleIdListData(exists, vault.DecryptFailed, items.Count, items);

        if (!_ctx.Json)
        {
            if (vault.DecryptFailed)
                _ctx.ErrorOut.WriteLine(Strings.Err_AppleIdDecryptFailed);
            if (items.Count == 0)
            {
                if (!_ctx.Quiet) _ctx.Out.WriteLine(Strings.Out_AppleIdEmpty);
            }
            else
            {
                foreach (var item in items)
                    _ctx.Out.WriteLine(reveal ? (item.Value ?? item.Masked) : item.Masked);
                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_AppleIdCount), items.Count));
            }
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> AppleIdAddAsync(string appleId, CancellationToken ct)
    {
        const string cmd = "lib appleid add";
        ct.ThrowIfCancellationRequested();

        var normalized = (appleId ?? "").Trim();
        if (normalized.Length == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "apple-id"));

        var masked = AppleIdVault.MaskAppleId(normalized);
        var vault = new AppleIdVault(_ctx.DataDirectory);
        if (File.Exists(vault.VaultPath)) vault.Load();
        if (vault.DecryptFailed)
            throw new LimCliException(ExitCodes.PreconditionFailed, "AppleIdDecryptFailed", Strings.Err_AppleIdDecryptFailed);
        var current = vault.GetMyAppleIds().ToList();
        var exists = current.Any(id => string.Equals(id, normalized, StringComparison.OrdinalIgnoreCase));

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "add-apple-id" },
                new Dictionary<string, object?> { ["masked"] = masked, ["alreadyExists"] = exists }));
        }

        if (!exists)
        {
            current.Add(normalized);
            vault.SetMyAppleIds(current);
            if (!vault.SaveIfDirty())
                throw new LimCliException(ExitCodes.ExternalFailure, "AppleIdSaveFailed", Strings.Err_AppleIdSaveFailed);
        }

        var data = new AppleIdMutateData(masked, !exists, current.Count);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_AppleIdAdded), masked, current.Count));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> AppleIdRemoveAsync(string appleId, CancellationToken ct)
    {
        const string cmd = "lib appleid remove";
        ct.ThrowIfCancellationRequested();

        var normalized = (appleId ?? "").Trim();
        if (normalized.Length == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "apple-id"));

        var masked = AppleIdVault.MaskAppleId(normalized);
        var vault = new AppleIdVault(_ctx.DataDirectory);
        if (File.Exists(vault.VaultPath)) vault.Load();
        if (vault.DecryptFailed)
            throw new LimCliException(ExitCodes.PreconditionFailed, "AppleIdDecryptFailed", Strings.Err_AppleIdDecryptFailed);
        var current = vault.GetMyAppleIds().ToList();
        var removedCount = current.RemoveAll(id => string.Equals(id, normalized, StringComparison.OrdinalIgnoreCase));
        if (removedCount == 0)
            throw new LimCliException(ExitCodes.UsageError, "AppleIdNotFound", Strings.Format(nameof(Strings.Err_AppleIdNotFound), masked));

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "remove-apple-id" },
                new Dictionary<string, object?> { ["masked"] = masked, ["remaining"] = current.Count }));
        }

        vault.SetMyAppleIds(current);
        if (!vault.SaveIfDirty())
            throw new LimCliException(ExitCodes.ExternalFailure, "AppleIdSaveFailed", Strings.Err_AppleIdSaveFailed);

        var data = new AppleIdMutateData(masked, true, current.Count);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_AppleIdRemoved), masked, current.Count));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> AppleIdClearAsync(CancellationToken ct)
    {
        const string cmd = "lib appleid clear";
        ct.ThrowIfCancellationRequested();

        var vault = new AppleIdVault(_ctx.DataDirectory);
        var exists = File.Exists(vault.VaultPath);
        if (exists) vault.Load();
        if (vault.DecryptFailed)
            throw new LimCliException(ExitCodes.PreconditionFailed, "AppleIdDecryptFailed", Strings.Err_AppleIdDecryptFailed);
        var count = vault.GetMyAppleIds().Count;

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "clear-apple-ids" },
                new Dictionary<string, object?> { ["wouldRemove"] = count }));
        }

        if (exists && count > 0)
        {
            vault.SetMyAppleIds([]);
            if (!vault.SaveIfDirty())
                throw new LimCliException(ExitCodes.ExternalFailure, "AppleIdSaveFailed", Strings.Err_AppleIdSaveFailed);
        }

        var data = new AppleIdMutateData("*", count > 0, 0);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_AppleIdCleared), count));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }
}

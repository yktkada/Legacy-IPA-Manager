using System.Globalization;
using System.IO;
using IdeviceGui.Core;
using IdeviceGui.Services;
using IdeviceGui.Services.Data;
using IdeviceGui.Services.Scanning;
using IdeviceGui.ViewModels.Library;
using IdeviceShared;
using LimCli.Resources;

namespace LimCli.Cli;

/// <summary>统一 CLI 的 backup export / restore / extract-ipa / list / delete / export-batch 执行器（复用 IdeviceGui.Core 的 AppBackupService，零业务漂移）。</summary>
internal sealed class LimBackupRunner
{
    private readonly ILimContext _ctx;

    public LimBackupRunner(ILimContext ctx) => _ctx = ctx;

    public async Task<LimResult> BackupExportAsync(
        string bundleId,
        string? udidArg,
        string? compatArg,
        bool includeCaches,
        string? outArg,
        CancellationToken ct)
    {
        try
        {
            LimCommandRunner.EnsureCompatNotPassed("backup export", compatArg);
            var bundle = RequireBundleId(bundleId);
            var explicitOut = ValidateExportOutDir(outArg);
            var snapshot = await ResolveAndVerifyDeviceAsync(udidArg, compatArg, ct).ConfigureAwait(false);

            if (_ctx.DryRun)
            {
                var actions = new List<string>
                {
                    $"Verify device identity ({snapshot.Udid})",
                    $"Locate app container for {bundle}",
                    includeCaches
                        ? $"Backup app data (including Caches) to {explicitOut ?? Path.Combine(_ctx.DataDirectory, AppBackupService.BackupsFolderName, bundle)}"
                        : $"Backup app data (excluding Caches) to {explicitOut ?? Path.Combine(_ctx.DataDirectory, AppBackupService.BackupsFolderName, bundle)}",
                };
                var details = new Dictionary<string, object?>
                {
                    ["bundleId"] = bundle,
                    ["includeCaches"] = includeCaches,
                    ["outputDir"] = explicitOut,
                };
                var plan = new DryRunPlanData(true, "backup export", snapshot.Udid, actions, details);
                if (!_ctx.Json && !_ctx.Quiet)
                    _ctx.Out.WriteLine($"[dry-run] backup export {bundle} -> {explicitOut ?? "default"}");
                return LimResult.Ok("backup export", plan);
            }

            var service = new AppBackupService(
                _ctx.Cli,
                _ctx.Afc,
                importIpaAsync: null,
                dataDirProvider: () => _ctx.DataDirectory);

            var result = await service.BackupAppAsync(
                snapshot,
                bundle,
                includeCaches,
                log: null,
                progress: null,
                ct,
                explicitOutputDir: explicitOut).ConfigureAwait(false);

            if (!result.Ok)
                throw MapOperationFailure(result, "BackupFailed");

            var data = new BackupExportData(
                snapshot.Udid,
                bundle,
                result.OutputPath ?? explicitOut ?? "",
                result.Files,
                result.Bytes,
                result.SkippedLinks,
                result.Channel,
                includeCaches);
            if (!_ctx.Json && !_ctx.Quiet)
                _ctx.Out.WriteLine(data.OutputPath);
            return LimResult.Ok("backup export", data);
        }
        catch (Exception ex)
        {
            throw WrapException(ex);
        }
    }

    public async Task<LimResult> BackupRestoreAsync(
        string backupDirArg,
        string? udidArg,
        string? compatArg,
        bool clearBeforeRestore,
        bool allowDowngrade,
        CancellationToken ct)
    {
        try
        {
            LimCommandRunner.EnsureCompatNotPassed("backup restore", compatArg);
            var (dirFull, manifestPath, manifest) = ValidateRestoreSource(backupDirArg);
            var snapshot = await ResolveAndVerifyDeviceAsync(udidArg, compatArg, ct).ConfigureAwait(false);

            var entry = new AppBackupEntry
            {
                BackupDirectory = dirFull,
                ManifestPath = manifestPath,
                Manifest = manifest,
            };

            var service = new AppBackupService(
                _ctx.Cli,
                _ctx.Afc,
                importIpaAsync: null,
                dataDirProvider: () => _ctx.DataDirectory);

            var preflight = await service.PrepareRestoreAsync(
                snapshot,
                entry,
                log: null,
                ct,
                allowExternalBackupDir: true).ConfigureAwait(false);

            if (!preflight.Ok)
                throw MapPreflightFailure(preflight);

            if (preflight.Compatibility.Tier == AfcRestoreVersionTier.DowngradeOrMissing && !allowDowngrade)
            {
                throw new LimCliException(
                    ExitCodes.PreconditionFailed,
                    "BackupVersionDowngrade",
                    Strings.Err_BackupVersionDowngrade);
            }

            if (_ctx.DryRun)
            {
                var actions = new List<string>
                {
                    $"Verify device identity ({snapshot.Udid})",
                    $"Preflight passed for {manifest.BundleId} (tier: {preflight.Compatibility.Tier})",
                    clearBeforeRestore
                        ? $"Clear target container and restore backup from {dirFull}"
                        : $"Restore backup from {dirFull}",
                };
                var details = new Dictionary<string, object?>
                {
                    ["bundleId"] = manifest.BundleId,
                    ["backupDirectory"] = dirFull,
                    ["versionTier"] = preflight.Compatibility.Tier.ToString(),
                    ["clearBeforeRestore"] = clearBeforeRestore,
                    ["allowDowngrade"] = allowDowngrade,
                    ["channel"] = preflight.Channel,
                };
                var plan = new DryRunPlanData(true, "backup restore", snapshot.Udid, actions, details);
                if (!_ctx.Json && !_ctx.Quiet)
                    _ctx.Out.WriteLine($"[dry-run] backup restore {dirFull} -> {manifest.BundleId} ({preflight.Compatibility.Tier})");
                return LimResult.Ok("backup restore", plan);
            }

            var result = await service.RestoreAppAsync(
                snapshot,
                entry,
                clearBeforeRestore,
                log: null,
                progress: null,
                ct,
                allowExternalBackupDir: true,
                allowDowngrade: allowDowngrade).ConfigureAwait(false);

            if (!result.Ok)
                throw MapOperationFailure(result, "RestoreFailed");

            var data = new BackupRestoreData(
                snapshot.Udid,
                manifest.BundleId,
                result.OutputPath ?? dirFull,
                preflight.Compatibility.Tier.ToString(),
                clearBeforeRestore,
                allowDowngrade,
                result.Files,
                result.Bytes,
                result.Channel);
            if (!_ctx.Json && !_ctx.Quiet)
                _ctx.Out.WriteLine(data.OutputPath);
            return LimResult.Ok("backup restore", data);
        }
        catch (Exception ex)
        {
            throw WrapException(ex);
        }
    }

    public async Task<LimResult> BackupExtractIpaAsync(
        string bundleId,
        string? udidArg,
        string? compatArg,
        string? outArg,
        bool noImport,
        CancellationToken ct)
    {
        try
        {
            LimCommandRunner.EnsureCompatNotPassed("backup extract-ipa", compatArg);
            var bundle = RequireBundleId(bundleId);
            var explicitPath = ValidateExtractOutPath(outArg);
            var snapshot = await ResolveAndVerifyDeviceAsync(udidArg, compatArg, ct, checkBaseline: !noImport).ConfigureAwait(false);

            if (_ctx.DryRun)
            {
                var actions = new List<string>
                {
                    $"Verify device identity ({snapshot.Udid})",
                    $"Locate app bundle for {bundle}",
                    $"Extract unencrypted IPA to {explicitPath ?? Path.Combine(ResolveLibraryDir(), AppBackupService.ExtractedFolderName)}",
                    noImport ? "Skip library import (--no-import)" : "Import extracted IPA into library",
                };
                var details = new Dictionary<string, object?>
                {
                    ["bundleId"] = bundle,
                    ["outputPath"] = explicitPath,
                    ["noImport"] = noImport,
                };
                var plan = new DryRunPlanData(true, "backup extract-ipa", snapshot.Udid, actions, details);
                if (!_ctx.Json && !_ctx.Quiet)
                    _ctx.Out.WriteLine($"[dry-run] backup extract-ipa {bundle} -> {explicitPath ?? "default"}");
                return LimResult.Ok("backup extract-ipa", plan);
            }

            Func<string, CancellationToken, Task<ImportFileResult>>? importCallback = null;
            if (!noImport)
            {
                importCallback = async (path, token) =>
                {
                    var db = _ctx.OpenDatabase();
                    var scanner = new IpaScanner(db, dataDirectory: _ctx.DataDirectory);
                    return await scanner.ImportFileAsync(path, token).ConfigureAwait(false);
                };
            }

            var service = new AppBackupService(
                _ctx.Cli,
                _ctx.Afc,
                importIpaAsync: importCallback,
                dataDirProvider: () => _ctx.DataDirectory,
                libraryDirProvider: ResolveLibraryDir);

            var result = await service.ExtractIpaAsync(
                snapshot,
                bundle,
                log: null,
                progress: null,
                ct,
                explicitOutputPath: explicitPath).ConfigureAwait(false);

            if (!result.Ok)
                throw MapOperationFailure(result, "ExtractFailed");

            var data = new BackupExtractData(
                snapshot.Udid,
                bundle,
                result.OutputPath ?? explicitPath ?? "",
                result.ImportedToLibrary,
                result.ImportOutsideRoot,
                result.ImportError,
                result.Files,
                result.Bytes);
            if (!_ctx.Json && !_ctx.Quiet)
                _ctx.Out.WriteLine(data.OutputPath);
            return LimResult.Ok("backup extract-ipa", data);
        }
        catch (Exception ex)
        {
            throw WrapException(ex);
        }
    }

    public Task<LimResult> BackupListAsync(
        string? bundleFilter,
        string? compatArg,
        CancellationToken ct)
    {
        try
        {
            LimCommandRunner.EnsureCompatNotPassed("backup list", compatArg);
            ct.ThrowIfCancellationRequested();

            var filter = string.IsNullOrWhiteSpace(bundleFilter) ? null : bundleFilter.Trim();
            var service = new AppBackupService(
                _ctx.Cli,
                _ctx.Afc,
                importIpaAsync: null,
                dataDirProvider: () => _ctx.DataDirectory);
            var scan = service.ScanBackups();

            var items = new List<BackupListEntryData>(scan.Entries.Count);
            foreach (var entry in scan.Entries)
            {
                if (filter is not null && !string.Equals(entry.BundleId, filter, StringComparison.OrdinalIgnoreCase))
                    continue;
                items.Add(new BackupListEntryData(
                    entry.BackupDirectory,
                    entry.BundleId,
                    entry.AppName,
                    entry.VersionDisplay,
                    entry.SourceUdidShort,
                    entry.SourceDeviceDisplay,
                    entry.BackupUtc,
                    entry.TotalFiles,
                    entry.TotalBytes,
                    entry.IncludeCaches,
                    entry.Channel));
            }

            var data = new BackupListData(scan.BackupsRoot, filter, items.Count, items);
            if (!_ctx.Json && !_ctx.Quiet)
            {
                if (items.Count == 0)
                {
                    _ctx.Out.WriteLine("No backups found.");
                }
                else
                {
                    _ctx.Out.WriteLine($"{items.Count} backup(s) under {scan.BackupsRoot}.");
                    foreach (var item in items)
                    {
                        _ctx.Out.WriteLine($"{item.BundleId}  {item.AppVersion}  {item.CreatedUtc}  {item.Files} files  {item.Bytes} bytes  {item.BackupDirectory}");
                    }
                }
            }

            return Task.FromResult(LimResult.Ok("backup list", data));
        }
        catch (Exception ex)
        {
            throw WrapException(ex);
        }
    }

    public Task<LimResult> BackupDeleteAsync(
        string backupDirArg,
        string? compatArg,
        CancellationToken ct)
    {
        try
        {
            LimCommandRunner.EnsureCompatNotPassed("backup delete", compatArg);
            ct.ThrowIfCancellationRequested();

            if (string.IsNullOrWhiteSpace(backupDirArg))
                throw new LimCliException(ExitCodes.UsageError, "InvalidBackupArgument", Strings.Err_BackupDirRequired);

            var full = GetFullPathOrUsage(backupDirArg);
            LimStartup.EnsureSafeWritePath(full, backupDirArg);
            if (!AfcBackupContracts.TryValidateLocalPathNoReparse(full, out var dirFull, out var pathErr))
                throw InvalidPath(pathErr.Length > 0 ? pathErr : backupDirArg);

            if (!Directory.Exists(dirFull))
                throw new LimCliException(ExitCodes.UsageError, "BackupNotFound", Strings.Format(nameof(Strings.Err_BackupNotFound), dirFull));

            var manifestPath = Path.Combine(dirFull, AfcBackupContracts.ManifestFileName);
            if (!AfcBackupContracts.TryValidateLocalPathNoReparse(manifestPath, out _, out _)
                || !File.Exists(manifestPath))
            {
                throw InvalidManifest(backupDirArg);
            }

            var read = AfcBackupManifest.Read(manifestPath);
            if (read.Status != AfcManifestReadStatus.Ok || read.Manifest is null || string.IsNullOrWhiteSpace(read.Manifest.BundleId))
                throw InvalidManifest(backupDirArg);

            var service = new AppBackupService(
                _ctx.Cli,
                _ctx.Afc,
                importIpaAsync: null,
                dataDirProvider: () => _ctx.DataDirectory);

            if (!AfcBackupContracts.TryValidateLocalPathNoReparse(service.BackupsRoot, out var rootFull, out var rootErr))
                throw InvalidPath(rootErr);

            if (!PathBoundary.IsUnderDirectory(dirFull, rootFull)
                || string.Equals(
                    PathBoundary.TrimTrailingSeparators(dirFull),
                    PathBoundary.TrimTrailingSeparators(rootFull),
                    StringComparison.OrdinalIgnoreCase))
            {
                throw InvalidPath(dirFull);
            }

            if (_ctx.DryRun)
            {
                var plan = new DryRunPlanData(
                    true,
                    "backup delete",
                    null,
                    [$"Delete backup directory: {dirFull}"],
                    new Dictionary<string, object?>
                    {
                        ["backupDirectory"] = dirFull,
                        ["bundleId"] = read.Manifest.BundleId,
                    });
                if (!_ctx.Json && !_ctx.Quiet)
                    _ctx.Out.WriteLine($"[dry-run] backup delete {dirFull}");
                return Task.FromResult(LimResult.Ok("backup delete", plan));
            }

            var entry = new AppBackupEntry
            {
                BackupDirectory = dirFull,
                ManifestPath = manifestPath,
                Manifest = read.Manifest,
            };

            if (!service.TryDeleteBackup(entry, out var err))
                throw new LimCliException(ExitCodes.ExternalFailure, "BackupDeleteFailed", err);

            var data = new BackupDeleteData(dirFull, true);
            if (!_ctx.Json && !_ctx.Quiet)
                _ctx.Out.WriteLine(dirFull);
            return Task.FromResult(LimResult.Ok("backup delete", data));
        }
        catch (Exception ex)
        {
            throw WrapException(ex);
        }
    }

    public async Task<LimResult> BackupExportBatchAsync(
        IReadOnlyList<string>? bundleIds,
        string? fromFile,
        bool all,
        bool includeCaches,
        bool includeIpa,
        bool skipMatchingIpa,
        string? outArg,
        bool continueOnError,
        string? stateFile,
        string? udidArg,
        string? compatArg,
        CancellationToken ct)
    {
        try
        {
            LimCommandRunner.EnsureCompatNotPassed("backup export-batch", compatArg);

            var hasExplicit = bundleIds is not null && bundleIds.Any(b => !string.IsNullOrWhiteSpace(b));
            var hasFile = !string.IsNullOrWhiteSpace(fromFile);
            if (!hasExplicit && !hasFile && !all)
                throw new LimCliException(ExitCodes.UsageError, "InvalidBackupArgument", Strings.Err_BackupBundleIdRequired);

            if (skipMatchingIpa && !includeIpa)
            {
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "InvalidBackupArgument",
                    Strings.Format(nameof(Strings.Err_InvalidArguments), "--skip-matching-ipa requires --include-ipa"));
            }

            var baseOut = ValidateBatchOutDir(outArg);
            if (!string.IsNullOrWhiteSpace(stateFile))
                LimBatchRunner.ValidateStateFilePath(stateFile);

            var merged = LimBatchRunner.MergeTargets(bundleIds, fromFile).ToList();
            var seen = new HashSet<string>(merged, StringComparer.OrdinalIgnoreCase);

            var snapshot = await ResolveAndVerifyDeviceAsync(udidArg, compatArg, ct).ConfigureAwait(false);

            var service = new AppBackupService(
                _ctx.Cli,
                _ctx.Afc,
                importIpaAsync: null,
                dataDirProvider: () => _ctx.DataDirectory,
                libraryDirProvider: ResolveLibraryDir);

            var appsByBundle = new Dictionary<string, InstalledAppLocation>(StringComparer.OrdinalIgnoreCase);
            if (all || (includeIpa && skipMatchingIpa && !_ctx.DryRun))
            {
                var appsResult = await service.ListUserAppsAsync(snapshot, log: null, ct).ConfigureAwait(false);
                if (!appsResult.Ok)
                {
                    var msg = appsResult.Error ?? CoreText.Common_Unknown;
                    if (appsResult.DeviceOffline)
                        throw new LimCliException(ExitCodes.DeviceError, "DeviceOffline", msg);
                    if (appsResult.IdentityMismatch)
                        throw new LimCliException(ExitCodes.DeviceError, "DeviceIdentityMismatch", msg);
                    throw new LimCliException(ExitCodes.ExternalFailure, "ListAppsFailed", msg);
                }

                foreach (var app in appsResult.Apps)
                {
                    appsByBundle[app.BundleId] = app;
                    if (all && seen.Add(app.BundleId))
                        merged.Add(app.BundleId);
                }
            }

            if (merged.Count == 0 && !all)
                throw new LimCliException(ExitCodes.UsageError, "InvalidBackupArgument", Strings.Err_BackupBundleIdRequired);

            var matchedIpaBundles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (includeIpa && skipMatchingIpa && !_ctx.DryRun && merged.Count > 0)
            {
                var db = _ctx.OpenDatabase();
                var rows = PackageStore.LoadAllForLibrary(db);
                var libraryKeys = BuildLibraryCheckmarkKeys(rows);

                if (libraryKeys.Count > 0)
                {
                    foreach (var bundle in merged)
                    {
                        if (!appsByBundle.TryGetValue(bundle, out var app))
                            continue;
                        var key = InstalledCheckmarkMatchKey.TryCreate(
                            app.DisplayName,
                            app.BundleId,
                            app.EffectiveVersion);
                        if (key is { } k && libraryKeys.Contains(k))
                            matchedIpaBundles.Add(bundle);
                    }
                }
            }

            var (summary, exitCode) = await LimBatchRunner.ExecuteBatchAsync(
                "backup export-batch",
                snapshot.Udid,
                merged,
                continueOnError,
                stateFile,
                _ctx.DryRun,
                async (bundle, token) =>
                {
                    string? targetBackupDir = null;
                    if (baseOut is not null)
                    {
                        var safeBundle = AfcBackupNaming.SanitizeFileNameComponent(bundle, fallback: "unknown.bundle", maxLength: 80);
                        var versionHint = appsByBundle.TryGetValue(bundle, out var appInfo) ? appInfo.EffectiveVersion : null;
                        var leaf = AfcBackupNaming.BuildBackupDirectoryName(versionHint, _ctx.UtcNow.UtcDateTime, snapshot.Udid);
                        var candidate = Path.Combine(baseOut, safeBundle, leaf);
                        if (Directory.Exists(candidate))
                        {
                            for (var i = 2; i < 1000; i++)
                            {
                                var next = candidate + $" ({i})";
                                if (!Directory.Exists(next))
                                {
                                    candidate = next;
                                    break;
                                }
                            }
                        }
                        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(candidate, out targetBackupDir, out var subErr))
                            throw InvalidPath(subErr);
                    }

                    if (_ctx.DryRun)
                    {
                        var actions = new List<string>
                        {
                            $"Backup app data for {bundle} (includeCaches={includeCaches})",
                        };
                        if (includeIpa)
                        {
                            actions.Add(skipMatchingIpa
                                ? $"Check 3-field checkmark library match; extract IPA for {bundle} if unmatched"
                                : $"Extract IPA for {bundle}");
                        }
                        var details = new Dictionary<string, object?>
                        {
                            ["bundleId"] = bundle,
                            ["includeCaches"] = includeCaches,
                            ["includeIpa"] = includeIpa,
                            ["skipMatchingIpa"] = skipMatchingIpa,
                            ["outputDir"] = targetBackupDir,
                            ["ipaOutputDir"] = includeIpa ? baseOut : null,
                        };
                        return LimResult.Ok("backup export-batch", new DryRunPlanData(true, "backup export-batch", snapshot.Udid, actions, details));
                    }

                    var backupResult = await service.BackupAppAsync(
                        snapshot,
                        bundle,
                        includeCaches,
                        log: null,
                        progress: null,
                        token,
                        explicitOutputDir: targetBackupDir).ConfigureAwait(false);

                    if (!backupResult.Ok)
                        throw MapOperationFailure(backupResult, "BackupFailed");

                    var ipaSkipped = false;
                    string? ipaSkipReason = null;
                    string? ipaOutputPath = null;
                    if (includeIpa)
                    {
                        if (skipMatchingIpa && matchedIpaBundles.Contains(bundle))
                        {
                            ipaSkipped = true;
                            ipaSkipReason = "Checkmark 3-field match found in library.";
                        }
                        else
                        {
                            var extractResult = await service.ExtractIpaAsync(
                                snapshot,
                                bundle,
                                log: null,
                                progress: null,
                                token,
                                explicitOutputPath: baseOut).ConfigureAwait(false);
                            if (!extractResult.Ok)
                                throw MapOperationFailure(extractResult, "ExtractFailed");
                            ipaOutputPath = extractResult.OutputPath;
                        }
                    }

                    var itemData = new Dictionary<string, object?>
                    {
                        ["bundleId"] = bundle,
                        ["outputPath"] = backupResult.OutputPath ?? targetBackupDir ?? "",
                        ["files"] = backupResult.Files,
                        ["bytes"] = backupResult.Bytes,
                        ["skippedLinks"] = backupResult.SkippedLinks,
                        ["channel"] = backupResult.Channel,
                        ["includeCaches"] = includeCaches,
                        ["includeIpa"] = includeIpa,
                        ["ipaSkipped"] = ipaSkipped,
                        ["ipaSkipReason"] = ipaSkipReason,
                        ["ipaOutputPath"] = ipaOutputPath,
                    };
                    return LimResult.Ok("backup export-batch", itemData);
                },
                ct).ConfigureAwait(false);

            if (!_ctx.Json && !_ctx.Quiet)
                _ctx.Out.WriteLine($"Batch finished: total={summary.Total} succeeded={summary.Succeeded} skipped={summary.Skipped} failed={summary.Failed}");

            return LimBatchRunner.ToResultOrThrow(summary, exitCode);
        }
        catch (Exception ex)
        {
            throw WrapException(ex);
        }
    }

    internal static IReadOnlySet<InstalledCheckmarkMatchKey> BuildLibraryCheckmarkKeys(IEnumerable<PackageRow> rows)
    {
        var set = new HashSet<InstalledCheckmarkMatchKey>();
        foreach (var row in rows)
        {
            if (!row.ExistsFlag) continue;
            var name = string.IsNullOrEmpty(row.DisplayName) ? (row.FileName ?? "") : row.DisplayName;
            var version = !string.IsNullOrWhiteSpace(row.Version) ? row.Version : row.Build;
            var key = InstalledCheckmarkMatchKey.TryCreate(
                name,
                row.BundleId,
                version);
            if (key is { } k) set.Add(k);
        }
        return set;
    }

    private string ResolveLibraryDir() =>
        !_ctx.HasDataDirectoryOverride && !_ctx.SkipEnvironmentSetup
            ? Path.Combine(_ctx.WritableRootDirectory, "library")
            : _ctx.DataDirectory;

    private string? ValidateBatchOutDir(string? outArg)
    {
        if (outArg is null) return null;
        var full = GetFullPathOrUsage(outArg);
        LimStartup.EnsureSafeWritePath(full, outArg);
        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(full, out var validated, out var pathErr))
            throw InvalidPath(pathErr);
        if (File.Exists(validated))
            throw InvalidPath(outArg);
        return validated;
    }

    private static string RequireBundleId(string? bundleId)
    {
        if (string.IsNullOrWhiteSpace(bundleId))
            throw new LimCliException(ExitCodes.UsageError, "InvalidBackupArgument", Strings.Err_BackupBundleIdRequired);
        return bundleId.Trim();
    }

    private string? ValidateExportOutDir(string? outArg)
    {
        if (outArg is null) return null;
        var full = GetFullPathOrUsage(outArg);
        LimStartup.EnsureSafeWritePath(full, outArg);
        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(full, out var validated, out var pathErr))
            throw InvalidPath(pathErr);
        if (File.Exists(validated)
            || (Directory.Exists(validated) && File.Exists(Path.Combine(validated, AfcBackupContracts.ManifestFileName))))
        {
            throw InvalidPath(outArg);
        }
        return validated;
    }

    private static (string DirFull, string ManifestPath, AfcBackupManifest Manifest) ValidateRestoreSource(string? backupDirArg)
    {
        if (string.IsNullOrWhiteSpace(backupDirArg))
            throw new LimCliException(ExitCodes.UsageError, "InvalidBackupArgument", Strings.Err_BackupDirRequired);

        var full = GetFullPathOrUsage(backupDirArg);
        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(full, out var dirFull, out var pathErr))
            throw InvalidPath(pathErr.Length > 0 ? pathErr : backupDirArg!);
        if (!Directory.Exists(dirFull))
            throw new LimCliException(ExitCodes.UsageError, "BackupNotFound", Strings.Format(nameof(Strings.Err_BackupNotFound), dirFull));

        var manifestPath = Path.Combine(dirFull, AfcBackupContracts.ManifestFileName);
        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(manifestPath, out _, out _)
            || !File.Exists(manifestPath))
        {
            throw InvalidManifest(backupDirArg!);
        }

        var read = AfcBackupManifest.Read(manifestPath);
        if (read.Status != AfcManifestReadStatus.Ok || read.Manifest is null || string.IsNullOrWhiteSpace(read.Manifest.BundleId))
            throw InvalidManifest(backupDirArg!);

        if (!AfcBackupManifest.ValidateForRestore(read.Manifest, out _, expectedBundleId: read.Manifest.BundleId))
            throw InvalidManifest(backupDirArg!);

        return (dirFull, manifestPath, read.Manifest);
    }

    private string? ValidateExtractOutPath(string? outArg)
    {
        if (outArg is null) return null;
        var full = GetFullPathOrUsage(outArg);
        LimStartup.EnsureSafeWritePath(full, outArg);
        if (!AfcBackupContracts.TryValidateLocalPathNoReparse(full, out var validated, out var pathErr))
            throw InvalidPath(pathErr);

        if (string.Equals(Path.GetExtension(validated), ".ipa", StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(validated) || Directory.Exists(validated))
                throw InvalidPath(outArg);
        }
        else if (File.Exists(validated))
        {
            throw InvalidPath(outArg);
        }

        return validated;
    }

    private async Task<DeviceIdentitySnapshot> ResolveAndVerifyDeviceAsync(
        string? udidArg,
        string? compatArg,
        CancellationToken ct,
        bool checkBaseline = true)
    {
        var runner = new LimCommandRunner(_ctx);
        try
        {
            var target = await runner.ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false).ConfigureAwait(false);
            var udid = await runner.ResolveSingleDeviceAsync(target, ct, allowCompatHint: false).ConfigureAwait(false);
            var probe = await runner.VerifyDeviceIdentityAsync(udid, ct, checkBaseline).ConfigureAwait(false);
            return new DeviceIdentitySnapshot(udid, probe.Name, probe.ProductType, probe.Version);
        }
        catch (LimCliException ex) when (ex.Code != ExitCodes.UsageError && ex.Code != ExitCodes.DeviceError)
        {
            throw new LimCliException(ExitCodes.DeviceError, ex.ErrorType, ex.Message, ex);
        }
    }

    internal static LimCliException MapPreflightFailure(AppRestorePreflightResult preflight)
    {
        var message = preflight.Error ?? CoreText.Common_Unknown;
        if (preflight.DeviceOffline)
            return new LimCliException(ExitCodes.DeviceError, "DeviceOffline", message);
        if (preflight.IdentityMismatch)
            return new LimCliException(ExitCodes.DeviceError, "DeviceIdentityMismatch", message);
        if (preflight.BundleMismatch)
            return new LimCliException(ExitCodes.PreconditionFailed, "BundleMismatch", message);
        if (preflight.MissingAfc2)
            return new LimCliException(ExitCodes.PreconditionFailed, "MissingAfc2", message);
        if (preflight.AppNotInstalled)
            return new LimCliException(ExitCodes.PreconditionFailed, "AppNotInstalled", message);
        if (preflight.DeviceBusy)
            return new LimCliException(ExitCodes.PreconditionFailed, "DeviceBusy", message);
        return new LimCliException(ExitCodes.ExternalFailure, "RestoreFailed", message);
    }

    private static LimCliException MapOperationFailure(AppBackupOperationResult result, string fallbackType)
    {
        var message = result.Error ?? CoreText.Common_Unknown;
        if (result.PathConflict)
            return new LimCliException(ExitCodes.UsageError, "InvalidBackupPath", Strings.Format(nameof(Strings.Err_BackupInvalidPath), message));
        if (result.DeviceOffline)
            return new LimCliException(ExitCodes.DeviceError, "DeviceOffline", message);
        if (result.IdentityMismatch)
            return new LimCliException(ExitCodes.DeviceError, "DeviceIdentityMismatch", message);
        if (result.BundleMismatch)
            return new LimCliException(ExitCodes.PreconditionFailed, "BundleMismatch", message);
        if (result.VersionDowngrade)
            return new LimCliException(ExitCodes.PreconditionFailed, "BackupVersionDowngrade", Strings.Err_BackupVersionDowngrade);
        if (result.MissingAfc2)
            return new LimCliException(ExitCodes.PreconditionFailed, "MissingAfc2", message);
        if (result.AppNotInstalled)
            return new LimCliException(ExitCodes.PreconditionFailed, "AppNotInstalled", message);
        if (result.DeviceBusy)
            return new LimCliException(ExitCodes.PreconditionFailed, "DeviceBusy", message);
        return new LimCliException(ExitCodes.ExternalFailure, fallbackType, message);
    }

    private static string GetFullPathOrUsage(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            throw InvalidPath(raw ?? "");
        try
        {
            return Path.GetFullPath(raw.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw InvalidPath(ex.Message);
        }
    }

    private static LimCliException InvalidPath(string message)
        => new(ExitCodes.UsageError, "InvalidBackupPath", Strings.Format(nameof(Strings.Err_BackupInvalidPath), message));

    private static LimCliException InvalidManifest(string message)
        => new(ExitCodes.UsageError, "InvalidBackupManifest", Strings.Format(nameof(Strings.Err_BackupManifestInvalid), message));

    private static Exception WrapException(Exception ex)
    {
        return ex switch
        {
            LimCliException => ex,
            OperationCanceledException => new LimCliException(ExitCodes.Cancelled, "Cancelled", Strings.Err_Cancelled, ex),
            IOException or UnauthorizedAccessException => new LimCliException(ExitCodes.ExternalFailure, "ExternalFailure", ex.Message, ex),
            _ => ex,
        };
    }
}

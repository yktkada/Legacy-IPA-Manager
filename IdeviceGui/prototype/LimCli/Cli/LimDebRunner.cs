using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Diagnostics;
using CyDownloadRefresh.Core.Export;
using CyDownloadRefresh.Core.Fetch;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Net;
using CyDownloadRefresh.Core.Orchestration;
using CyDownloadRefresh.Core.Repos;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Core.Ssh;
using IdeviceGui.Services;
using IdeviceShared;
using LimCli.Resources;

namespace LimCli.Cli;

/// <summary>
/// Phase 2B Slice 2：`lim deb` 与 `lim device uicache` 命令实现。
/// 只依赖 <see cref="ILimContext"/> 与 CyDownload.Core 公共 API（业务规则零复制）；
/// USB 目标解析与 Fail-Closed 身份校验直接复用 <see cref="LimCommandRunner"/>。
/// </summary>
internal sealed class LimDebRunner
{
    private const string DefaultSshUser = "root";
    private const string DefaultSshPassword = "alpine";
    private const int DefaultLimit = 50;

    private readonly ILimContext _ctx;

    public LimDebRunner(ILimContext context) => _ctx = context;

    private string ArchiveDbPath => Path.Combine(_ctx.CyDownloadDirectory, "archive.db");

    private string PoolDirectory => Path.Combine(_ctx.CyDownloadDirectory, "pool");

    private string Afc2CacheDirectory => Path.Combine(_ctx.CyDownloadDirectory, "afc2-cache");

    // ── deb repo CRUD ───────────────────────────────────────────────────────

    public Task<LimResult> RepoListAsync(CancellationToken ct)
        => GuardAsync(password: null, () => RepoListCoreAsync(ct));

    private Task<LimResult> RepoListCoreAsync(CancellationToken ct)
    {
        const string cmd = "deb repo list";
        ct.ThrowIfCancellationRequested();

        using var db = ArchiveDatabase.Open(ArchiveDbPath);
        var repository = OpenRepositoryWithDefaults(db);
        var items = repository.LoadRepos().Select(ToRepoItem).ToList();
        var data = new DebReposData(ArchiveDbPath, items.Count, items);

        if (!_ctx.Json)
        {
            foreach (var r in items)
            {
                var status = r.Enabled ? Strings.Lbl_Yes : Strings.Lbl_No;
                _ctx.Out.WriteLine($"{r.Name}  {r.BaseUrl}  [{(r.Flat ? "flat" : $"{r.Suite}/{r.Component}")}]  p={r.Priority}  enabled={status}");
            }
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> RepoAddAsync(
        string name,
        string baseUrl,
        string? suite,
        string? component,
        bool flat,
        int priority,
        CancellationToken ct)
        => GuardAsync(password: null, () => RepoAddCoreAsync(name, baseUrl, suite, component, flat, priority, ct));

    private Task<LimResult> RepoAddCoreAsync(
        string name,
        string baseUrl,
        string? suite,
        string? component,
        bool flat,
        int priority,
        CancellationToken ct)
    {
        const string cmd = "deb repo add";
        ct.ThrowIfCancellationRequested();

        var trimmedName = (name ?? "").Trim();
        if (trimmedName.Length == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "name"));

        var trimmedUrl = (baseUrl ?? "").Trim().TrimEnd('/');
        if (!Uri.TryCreate(trimmedUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new LimCliException(ExitCodes.UsageError, "InvalidRepoUrl", Strings.Format(nameof(Strings.Err_InvalidArguments), $"url={baseUrl}"));
        }

        var trimmedSuite = string.IsNullOrWhiteSpace(suite) ? null : suite.Trim();
        var trimmedComponent = string.IsNullOrWhiteSpace(component) ? null : component.Trim();
        if (!flat && (trimmedSuite is null || trimmedComponent is null))
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidArguments",
                Strings.Format(nameof(Strings.Err_InvalidArguments), "suite/component (or --flat)"));
        }

        var descriptor = new RepoDescriptor
        {
            Name = trimmedName,
            BaseUrl = trimmedUrl,
            Layout = flat ? RepoLayout.Flat : RepoLayout.Dists,
            Suite = flat ? null : trimmedSuite,
            Component = flat ? null : trimmedComponent,
            Priority = priority,
            Architecture = "iphoneos-arm",
            Enabled = true,
        };

        var item = new DebRepoItem(
            descriptor.Name,
            descriptor.BaseUrl,
            descriptor.Suite ?? "",
            descriptor.Component ?? "",
            descriptor.Enabled,
            descriptor.Priority,
            flat);

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "validate-repo", "save-repo" },
                new Dictionary<string, object?>
                {
                    ["name"] = item.Name,
                    ["baseUrl"] = item.BaseUrl,
                    ["suite"] = item.Suite,
                    ["component"] = item.Component,
                    ["flat"] = item.Flat,
                    ["priority"] = item.Priority,
                }));
        }

        using var db = ArchiveDatabase.Open(ArchiveDbPath);
        var repository = OpenRepositoryWithDefaults(db);
        repository.SaveRepo(descriptor);

        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine($"{item.Name}  {item.BaseUrl}");

        return Task.FromResult(LimResult.Ok(cmd, item));
    }

    public Task<LimResult> RepoRemoveAsync(string name, CancellationToken ct)
        => GuardAsync(password: null, () => RepoRemoveCoreAsync(name, ct));

    private Task<LimResult> RepoRemoveCoreAsync(string name, CancellationToken ct)
    {
        const string cmd = "deb repo remove";
        ct.ThrowIfCancellationRequested();

        var wanted = (name ?? "").Trim();
        if (wanted.Length == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "name"));

        if (_ctx.DryRun && !File.Exists(ArchiveDbPath))
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "delete-repo-packages", "delete-repo" },
                new Dictionary<string, object?>
                {
                    ["name"] = wanted,
                    ["databaseExists"] = false,
                }));
        }

        using var db = ArchiveDatabase.Open(ArchiveDbPath);
        var repository = OpenRepositoryWithDefaults(db, seedDefaults: !_ctx.DryRun);
        var matched = FindRepoOrThrow(repository, wanted);
        var pkgCount = repository.CountPackages(matched.Name);

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "delete-repo-packages", "delete-repo" },
                new Dictionary<string, object?>
                {
                    ["name"] = matched.Name,
                    ["removedPackages"] = pkgCount,
                }));
        }

        var removedPackages = repository.DeleteRepo(matched.Name);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine($"{matched.Name} ({removedPackages})");

        return Task.FromResult(LimResult.Ok(cmd, new { Name = matched.Name, Deleted = true, RemovedPackages = removedPackages }));
    }

    public Task<LimResult> RepoSetEnabledAsync(string name, bool enabled, CancellationToken ct)
        => GuardAsync(password: null, () => RepoSetEnabledCoreAsync(name, enabled, ct));

    private Task<LimResult> RepoSetEnabledCoreAsync(string name, bool enabled, CancellationToken ct)
    {
        var cmd = enabled ? "deb repo enable" : "deb repo disable";
        ct.ThrowIfCancellationRequested();

        var wanted = (name ?? "").Trim();
        if (wanted.Length == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "name"));

        if (_ctx.DryRun && !File.Exists(ArchiveDbPath))
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { enabled ? "enable-repo" : "disable-repo" },
                new Dictionary<string, object?>
                {
                    ["name"] = wanted,
                    ["enabled"] = enabled,
                    ["databaseExists"] = false,
                }));
        }

        using var db = ArchiveDatabase.Open(ArchiveDbPath);
        var repository = OpenRepositoryWithDefaults(db, seedDefaults: !_ctx.DryRun);
        var matched = FindRepoOrThrow(repository, wanted);

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { enabled ? "enable-repo" : "disable-repo" },
                new Dictionary<string, object?>
                {
                    ["name"] = matched.Name,
                    ["enabled"] = enabled,
                }));
        }

        repository.SaveRepo(matched.ToDescriptor() with { Enabled = enabled });
        var item = ToRepoItem(matched with { Enabled = enabled });
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine($"{item.Name}  enabled={(item.Enabled ? Strings.Lbl_Yes : Strings.Lbl_No)}");

        return Task.FromResult(LimResult.Ok(cmd, item));
    }

    private static PackageRepository OpenRepositoryWithDefaults(ArchiveDatabase db, bool seedDefaults = true)
    {
        var repository = new PackageRepository(db, NullLogSink.Instance);
        if (seedDefaults && !repository.HasAnyRepo())
        {
            foreach (var source in DefaultSources.All())
                repository.SaveRepo(source);
        }
        return repository;
    }

    private static RepoRow FindRepoOrThrow(PackageRepository repository, string wanted)
    {
        var allRepos = repository.LoadRepos();
        var matched = allRepos.FirstOrDefault(r => string.Equals(r.Name, wanted, StringComparison.OrdinalIgnoreCase));
        if (matched is not null) return matched;
        var available = allRepos.Count == 0 ? "-" : string.Join(", ", allRepos.Select(r => r.Name));
        throw new LimCliException(
            ExitCodes.UsageError,
            "RepoNotFound",
            Strings.Format(nameof(Strings.Err_DebRepoNotFound), wanted, available));
    }

    private static DebRepoItem ToRepoItem(RepoRow row) => new(
        row.Name,
        row.BaseUrl,
        row.Suite ?? "",
        row.Component ?? "",
        row.Enabled,
        row.Priority,
        row.LayoutKind == RepoLayout.Flat);

    // ── deb sync ────────────────────────────────────────────────────────────

    public Task<LimResult> SyncAsync(string? repo, CancellationToken ct)
        => GuardAsync(password: null, () => SyncCoreAsync(repo, ct));

    private async Task<LimResult> SyncCoreAsync(string? repoArg, CancellationToken ct)
    {
        const string cmd = "deb sync";
        ct.ThrowIfCancellationRequested();

        using var db = ArchiveDatabase.Open(ArchiveDbPath);
        var repository = new PackageRepository(db, NullLogSink.Instance);
        if (!repository.HasAnyRepo())
        {
            foreach (var source in DefaultSources.All())
            {
                repository.SaveRepo(source);
            }
        }

        var allRepos = repository.LoadRepos();
        List<RepoRow> targets;
        if (!string.IsNullOrWhiteSpace(repoArg))
        {
            var wanted = repoArg.Trim();
            var matched = allRepos.FirstOrDefault(r => string.Equals(r.Name, wanted, StringComparison.OrdinalIgnoreCase));
            if (matched is null)
            {
                var available = allRepos.Count == 0
                    ? "-"
                    : string.Join(", ", allRepos.Select(r => r.Name));
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "RepoNotFound",
                    Strings.Format(nameof(Strings.Err_DebRepoNotFound), wanted, available));
            }
            targets = [matched];
        }
        else
        {
            targets = allRepos.Where(r => r.Enabled).ToList();
        }

        var log = CreateLogSink(password: null);
        var fetcher = new IndexFetcher(new HttpDownloader(_ctx.HttpClient), log);
        var httpOptions = new HttpDownloadOptions();
        var items = new List<DebRepoSyncItem>(targets.Count);

        foreach (var row in targets)
        {
            ct.ThrowIfCancellationRequested();
            RepoDescriptor descriptor;
            try
            {
                descriptor = row.ToDescriptor();
            }
            catch (Exception ex)
            {
                items.Add(new DebRepoSyncItem(row.Name, row.BaseUrl, false, 0, 0, 0, 0, 0, 0, MaskSecret(ex.Message, null)));
                continue;
            }

            IndexFetchOutcome outcome;
            try
            {
                outcome = await fetcher.FetchAsync(descriptor, httpOptions, progress: null, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                items.Add(new DebRepoSyncItem(row.Name, row.BaseUrl, false, 0, 0, 0, 0, 0, 0, ex.Message));
                continue;
            }

            if (!outcome.Success)
            {
                items.Add(new DebRepoSyncItem(row.Name, row.BaseUrl, false, 0, 0, 0, 0, 0, 0, outcome.Error ?? outcome.Verification.ToString()));
                continue;
            }

            try
            {
                var import = repository.Import(descriptor, outcome.Stanzas, descriptor.Architecture, _ctx.UtcNow);
                items.Add(new DebRepoSyncItem(
                    row.Name,
                    row.BaseUrl,
                    true,
                    outcome.StanzaCount,
                    import.TotalAfterImport,
                    import.Inserted,
                    import.Updated,
                    import.Removed,
                    import.Skipped,
                    null));
            }
            catch (Exception ex)
            {
                items.Add(new DebRepoSyncItem(row.Name, row.BaseUrl, false, outcome.StanzaCount, 0, 0, 0, 0, 0, ex.Message));
            }
        }

        var synced = items.Count(i => i.Ok);
        var failed = items.Count(i => !i.Ok);
        var data = new DebSyncData(ArchiveDbPath, synced, failed, items);

        if (failed > 0)
        {
            var firstError = items.FirstOrDefault(i => !i.Ok)?.Error ?? "";
            throw new LimCliException(
                ExitCodes.NetworkError,
                "SyncFailed",
                Strings.Format(nameof(Strings.Err_DebSyncFailed), firstError),
                payload: data);
        }

        if (!_ctx.Json && !_ctx.Quiet)
        {
            foreach (var item in items)
            {
                _ctx.Out.WriteLine(item.Ok
                    ? Strings.Format(nameof(Strings.Out_DebSyncRepoLine), item.Name, Strings.Out_DebSyncOkLabel, item.Total, item.Inserted, item.Updated, item.Removed)
                    : Strings.Format(nameof(Strings.Out_DebSyncRepoFailed), item.Name, item.Error ?? ""));
            }
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_DebSyncSummary), synced, failed));
        }

        return LimResult.Ok(cmd, data);
    }

    // ── deb search ──────────────────────────────────────────────────────────

    public Task<LimResult> SearchAsync(string? query, string? repo, string? limitRaw, CancellationToken ct)
        => GuardAsync(password: null, () => SearchCoreAsync(query, repo, limitRaw, ct));

    private Task<LimResult> SearchCoreAsync(string? query, string? repo, string? limitRaw, CancellationToken ct)
    {
        const string cmd = "deb search";
        ct.ThrowIfCancellationRequested();
        var limit = LimCommandRunner.ParsePositiveInt(limitRaw, DefaultLimit, "InvalidOptionValue", nameof(Strings.Err_InvalidLimit));
        var text = (query ?? "").Trim();
        if (text.Length == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "query"));

        // 纯离线：archive.db 不存在时返回空列表，不创建目录/库文件，不构造 CliRunner，不联网。
        List<PackageRow> matched = [];
        var dbExists = File.Exists(ArchiveDbPath);
        if (dbExists)
        {
            using var db = ArchiveDatabase.Open(ArchiveDbPath);
            var repository = new PackageRepository(db, NullLogSink.Instance);
            if (!string.IsNullOrWhiteSpace(repo))
            {
                var repoName = repo.Trim();
                var repos = repository.LoadRepos();
                if (!repos.Any(r => string.Equals(r.Name, repoName, StringComparison.OrdinalIgnoreCase)))
                {
                    var available = repos.Count == 0 ? "-" : string.Join(", ", repos.Select(r => r.Name));
                    throw new LimCliException(
                        ExitCodes.UsageError,
                        "RepoNotFound",
                        Strings.Format(nameof(Strings.Err_DebRepoNotFound), repoName, available));
                }

                matched = repository.LoadAll(repoName)
                    .Where(r => MatchesQuery(r, text))
                    .Take(limit)
                    .ToList();
            }
            else
            {
                matched = repository.LoadAll()
                    .Where(r => MatchesQuery(r, text))
                    .Take(limit)
                    .ToList();
            }
        }

        var packages = matched.Select(ToPackageItem).ToList();
        var data = new DebSearchData(text, packages.Count, packages);
        if (!_ctx.Json)
        {
            if (!dbExists)
            {
                if (!_ctx.Quiet) _ctx.Out.WriteLine(Strings.Out_DebSearchIndexMissing);
            }
            else if (packages.Count == 0)
            {
                if (!_ctx.Quiet) _ctx.Out.WriteLine(Strings.Out_DebSearchEmpty);
            }
            else
            {
                foreach (var p in packages)
                    _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_DebSearchLine), p.PackageId, p.Version, p.Repo, p.Name));
                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_DebSearchSummary), packages.Count, limit));
            }
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    private static bool MatchesQuery(PackageRow row, string query)
        => row.PackageId.Contains(query, StringComparison.OrdinalIgnoreCase)
           || (row.Name?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
           || (row.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false);

    // ── deb resolve / download ──────────────────────────────────────────────

    public Task<LimResult> ResolveAsync(
        IReadOnlyList<string>? packages,
        string? udidArg,
        string? targetName,
        string? ios,
        string? arch,
        string? repo,
        CancellationToken ct,
        string? compatArg = null)
        => GuardAsync(password: null, () => ResolveCoreAsync(packages, udidArg, compatArg, targetName, ios, arch, repo, ct));

    private async Task<LimResult> ResolveCoreAsync(
        IReadOnlyList<string>? packages,
        string? udidArg,
        string? compatArg,
        string? targetName,
        string? ios,
        string? arch,
        string? repo,
        CancellationToken ct)
    {
        const string cmd = "deb resolve";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);
        var names = NormalizeNames(packages);
        var outcome = await ResolveClosureAsync(names, udidArg, compatArg, targetName, ios, arch, repo, prebuiltProfile: null, password: null, CreateLogSink(null), ct).ConfigureAwait(false);
        var data = ToResolveData(outcome.Profile, outcome.Resolution);

        if (!_ctx.Json && !_ctx.Quiet)
        {
            _ctx.Out.WriteLine(Strings.Format(
                nameof(Strings.Out_DebResolveSummary),
                outcome.Profile.Describe(),
                data.ToDownload.Count,
                data.TotalBytes.ToString(CultureInfo.InvariantCulture),
                data.SatisfiedByBase.Count,
                data.Missing.Count));
        }

        return LimResult.Ok(cmd, data);
    }

    public Task<LimResult> DownloadAsync(
        IReadOnlyList<string>? packages,
        string? udidArg,
        string? targetName,
        string? ios,
        string? arch,
        string? outDir,
        CancellationToken ct,
        string? compatArg = null)
        => GuardAsync(password: null, () => DownloadCoreAsync(packages, udidArg, compatArg, targetName, ios, arch, outDir, ct));

    private async Task<LimResult> DownloadCoreAsync(
        IReadOnlyList<string>? packages,
        string? udidArg,
        string? compatArg,
        string? targetName,
        string? ios,
        string? arch,
        string? outDir,
        CancellationToken ct)
    {
        const string cmd = "deb download";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);

        // 红线优先：在任何建目录 / 开库 / 设备探测 / 网络下载之前完成只读素材目录校验。
        string? exportDir = null;
        if (!string.IsNullOrWhiteSpace(outDir))
        {
            var trimmed = outDir.Trim().Trim('"');
            try
            {
                exportDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmed));
            }
            catch (Exception ex)
            {
                throw new LimCliException(ExitCodes.UsageError, "InvalidOutPath", Strings.Format(nameof(Strings.Err_InvalidDataDir), outDir), ex);
            }

            try
            {
                LimStartup.EnsureSafeWritePath(exportDir, trimmed);
            }
            catch (LimCliException ex)
            {
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "ReadOnlyOutPath",
                    ex.Message,
                    ex);
            }
        }

        var names = NormalizeNames(packages);
        var log = CreateLogSink(null);
        var outcome = await ResolveClosureAsync(names, udidArg, compatArg, targetName, ios, arch, repoFilter: null, prebuiltProfile: null, password: null, log, ct).ConfigureAwait(false);
        if (!outcome.Resolution.Success)
        {
            throw new LimCliException(
                ExitCodes.PreconditionFailed,
                "ResolveFailed",
                Strings.Format(nameof(Strings.Err_DebResolveFailed), outcome.Resolution.FailureReason ?? ""));
        }

        var sorted = TopologicalSorter.Sort(outcome.Resolution.ToDownload.Select(r => r.Package).ToList()).Ordered;
        var orderedPackages = sorted
            .Select(row => outcome.Resolution.ToDownload.First(r => ReferenceEquals(r.Package, row) || SamePackage(r.Package, row)))
            .DistinctBy(r => $"{r.PackageId}\u0000{r.Version}\u0000{r.Package.Architecture}\u0000{r.Package.Repo}", StringComparer.Ordinal)
            .ToList();

        var fetched = await FetchPackagesAsync(orderedPackages, outcome.RepoUrls, log, ct).ConfigureAwait(false);

        var files = new List<DebDownloadedFile>(fetched.Count);
        var sources = new List<LibrarySourceFile>(fetched.Count);
        int fromCache = 0, exported = 0, order = 0;
        string? manifestPath = null;
        IReadOnlyList<string> warnings = [];

        foreach (var r in fetched)
        {
            if (r.FromCache) fromCache++;
            files.Add(new DebDownloadedFile(r.Package.PackageId, r.Package.Version, r.FilePath, r.FromCache, r.Bytes));
            sources.Add(new LibrarySourceFile(
                r.FilePath,
                r.Package.PackageId,
                r.Package.Version,
                r.Package.Package.Architecture,
                order++,
                r.Package.Package.Name,
                r.Package.Package.Repo));
        }

        if (exportDir is not null && sources.Count > 0)
        {
            var exportedResult = LibraryExporter.Copy(sources, exportDir, log);
            exported = exportedResult.Copied.Count;
            var warningList = new List<string>();
            if (exportedResult.Missing is { Count: > 0 })
            {
                foreach (var missing in exportedResult.Missing)
                    warningList.Add($"missing: {missing}");
            }
            if (exportedResult.SkippedDifferent > 0)
                warningList.Add($"skippedDifferent: {exportedResult.SkippedDifferent}");
            if (exportedResult.Failed is { Count: > 0 })
            {
                foreach (var fail in exportedResult.Failed)
                    warningList.Add($"failed: {fail}");
            }
            warnings = warningList;
            if (exportedResult.Failed is { Count: > 0 })
            {
                throw new LimCliException(
                    ExitCodes.ExternalFailure,
                    "ExportFailed",
                    Strings.Format(nameof(Strings.Err_DebDownloadFailed), string.Join("; ", exportedResult.Failed)),
                    payload: new DebDownloadData(PoolDirectory, exportDir, fetched.Count - fromCache, fromCache, exported, outcome.Resolution.TotalBytes, manifestPath, warnings, files));
            }
        }

        var data = new DebDownloadData(
            PoolDirectory,
            exportDir,
            fetched.Count - fromCache,
            fromCache,
            exported,
            outcome.Resolution.TotalBytes,
            manifestPath,
            warnings,
            files);

        if (!_ctx.Json && !_ctx.Quiet)
        {
            _ctx.Out.WriteLine(Strings.Format(
                nameof(Strings.Out_DebDownloadSummary),
                data.Downloaded,
                data.FromCache,
                data.Exported,
                exportDir ?? PoolDirectory));
        }

        return LimResult.Ok(cmd, data);
    }

    private static bool SamePackage(PackageRow a, PackageRow b)
        => string.Equals(a.PackageId, b.PackageId, StringComparison.Ordinal)
           && string.Equals(a.Version, b.Version, StringComparison.Ordinal)
           && string.Equals(a.Architecture, b.Architecture, StringComparison.Ordinal)
           && string.Equals(a.Repo, b.Repo, StringComparison.Ordinal);

    // ── deb bootstrap-afc2 ──────────────────────────────────────────────────

    public Task<LimResult> BootstrapAfc2Async(
        string? udidArg,
        string? host,
        string? portRaw,
        string? user,
        string? password,
        string? modeRaw,
        bool noReboot,
        CancellationToken ct,
        string? compatArg = null)
    {
        var effectivePassword = string.IsNullOrEmpty(password) ? DefaultSshPassword : password;
        return GuardAsync(effectivePassword, () => BootstrapAfc2CoreAsync(udidArg, compatArg, host, portRaw, user, effectivePassword, modeRaw, noReboot, ct));
    }

    private async Task<LimResult> BootstrapAfc2CoreAsync(
        string? udidArg,
        string? compatArg,
        string? host,
        string? portRaw,
        string? user,
        string? password,
        string? modeRaw,
        bool noReboot,
        CancellationToken ct)
    {
        const string cmd = "deb bootstrap-afc2";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);
        var port = ParsePort(portRaw);
        var mode = ParseInstallMode(modeRaw);
        var (effectiveUdid, manualHost, probe) = await ResolveConnectionTargetAsync(cmd, udidArg, compatArg, host, password, ct).ConfigureAwait(false);

        if (_ctx.DryRun)
        {
            return LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                string.IsNullOrWhiteSpace(effectiveUdid) ? null : effectiveUdid,
                new[] { "verify-device", "download-afc2-packages", "push-and-install", noReboot ? "skip-reboot" : "reboot" },
                new Dictionary<string, object?>
                {
                    ["host"] = manualHost,
                    ["port"] = port,
                    ["user"] = string.IsNullOrWhiteSpace(user) ? DefaultSshUser : user.Trim(),
                    ["mode"] = mode.ToString(),
                    ["autoRestart"] = !noReboot,
                });
        }

        var options = new Afc2BootstrapOptions(
            Udid: effectiveUdid,
            Username: string.IsNullOrWhiteSpace(user) ? DefaultSshUser : user.Trim(),
            Password: password ?? DefaultSshPassword,
            ManualHost: manualHost,
            Port: port,
            InstallMode: mode,
            AutoRestart: !noReboot,
            CacheDirectory: Afc2CacheDirectory,
            IsAfc2BootstrapPreset: true,
            ExpectedProductType: probe?.ProductType,
            ExpectedProductVersion: probe?.Version);

        Directory.CreateDirectory(Afc2CacheDirectory);
        var log = CreateLogSink(password);
        log.Write($"[bootstrap] 开始 AFC2 引导：目标 {(manualHost ?? effectiveUdid)}，模式 {mode}，端口 {port}");
        var service = _ctx.CreateAfc2BootstrapService(log);
        var result = await service.RunAsync(options, progress: null, ct).ConfigureAwait(false);
        return MapBootstrapResult(cmd, result, password);
    }

    // ── deb install ─────────────────────────────────────────────────────────

    public Task<LimResult> InstallAsync(
        IReadOnlyList<string>? items,
        string? udidArg,
        string? host,
        string? portRaw,
        string? user,
        string? password,
        string? modeRaw,
        bool uicache,
        bool reboot,
        CancellationToken ct,
        string? targetName = null,
        string? ios = null,
        string? arch = null,
        string? compatArg = null)
    {
        var effectivePassword = string.IsNullOrEmpty(password) ? DefaultSshPassword : password;
        return GuardAsync(effectivePassword, () => InstallCoreAsync(items, udidArg, compatArg, host, portRaw, user, effectivePassword, modeRaw, uicache, reboot, targetName, ios, arch, ct));
    }

    private async Task<LimResult> InstallCoreAsync(
        IReadOnlyList<string>? rawItems,
        string? udidArg,
        string? compatArg,
        string? host,
        string? portRaw,
        string? user,
        string? password,
        string? modeRaw,
        bool uicache,
        bool reboot,
        string? targetName,
        string? ios,
        string? arch,
        CancellationToken ct)
    {
        const string cmd = "deb install";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);
        if (rawItems is null || rawItems.Count == 0 || rawItems.All(string.IsNullOrWhiteSpace))
        {
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "package"));
        }

        var port = ParsePort(portRaw);
        var mode = ParseInstallMode(modeRaw);

        // 参数分类：本地 .deb（扩展名或路径分隔符）与源包名分离；本地文件不存在立即退 2。
        var localFiles = new List<string>();
        var sourceNames = new List<string>();
        foreach (var item in rawItems)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            var trimmed = item.Trim();
            if (trimmed.EndsWith(".deb", StringComparison.OrdinalIgnoreCase)
                || trimmed.Contains('\\')
                || trimmed.Contains('/'))
            {
                string full;
                try
                {
                    full = Path.GetFullPath(trimmed.Trim('"'));
                }
                catch
                {
                    throw new LimCliException(ExitCodes.UsageError, "FileNotFound", Strings.Format(nameof(Strings.Err_FileNotFound), trimmed));
                }
                if (LimStartup.IsUnderReadOnlyMediaRoot(full))
                    throw new LimCliException(ExitCodes.UsageError, "ReadOnlyOutPath", Strings.Format(nameof(Strings.Err_DebReadOnlyOut), full));
                if (!File.Exists(full))
                    throw new LimCliException(ExitCodes.UsageError, "FileNotFound", Strings.Format(nameof(Strings.Err_FileNotFound), full));
                localFiles.Add(full);
            }
            else
            {
                sourceNames.Add(trimmed);
            }
        }

        // USB 模式 Fail-Closed 身份校验必须在任何下载 / SSH / AFC 操作之前完成。
        string effectiveUdid;
        string? manualHost;
        TargetProfile? deviceProfile = null;
        string? expectedProductType = null;
        string? expectedProductVersion = null;
        if (string.IsNullOrWhiteSpace(host))
        {
            var (verifiedUdid, probe) = await VerifyUsbDeviceAsync(cmd, udidArg, compatArg, password, ct).ConfigureAwait(false);
            effectiveUdid = verifiedUdid;
            manualHost = null;
            deviceProfile = ProfileFromProbe(probe);
            expectedProductType = probe.ProductType;
            expectedProductVersion = probe.Version;
        }
        else
        {
            effectiveUdid = udidArg?.Trim() ?? "";
            manualHost = host.Trim();
        }

        if (localFiles.Count == 0 && sourceNames.Count == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "package"));

        if (sourceNames.Count > 0)
        {
            var hasExplicitTarget = !string.IsNullOrWhiteSpace(targetName) || !string.IsNullOrWhiteSpace(ios);
            if (deviceProfile is null && !hasExplicitTarget)
            {
                throw new LimCliException(ExitCodes.UsageError, "MissingTarget", Strings.Err_DebTargetRequired);
            }
        }

        // R-01：--dry-run 必须在解析闭包、打开 archive.db 与下载 .deb 之前返回，确保零写盘/零联网。
        if (_ctx.DryRun)
        {
            return LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                string.IsNullOrWhiteSpace(effectiveUdid) ? null : effectiveUdid,
                new[] { "verify-device", "resolve-packages", "push-and-install", uicache ? "uicache" : "skip-uicache", reboot ? "reboot" : "skip-reboot" },
                new Dictionary<string, object?>
                {
                    ["host"] = manualHost,
                    ["port"] = port,
                    ["user"] = string.IsNullOrWhiteSpace(user) ? DefaultSshUser : user.Trim(),
                    ["mode"] = mode.ToString(),
                    ["uicache"] = uicache,
                    ["reboot"] = reboot,
                    ["localFiles"] = localFiles,
                    ["sourcePackages"] = sourceNames,
                });
        }

        var targets = new List<Afc2TargetPackage>();
        var seenPackageIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in localFiles)
        {
            var localPkg = await BuildLocalTargetPackageAsync(file, ct).ConfigureAwait(false);
            if (!seenPackageIds.Add(localPkg.PackageId))
            {
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "DuplicatePackageId",
                    Strings.Format(nameof(Strings.Err_DebDuplicatePackageId), localPkg.PackageId));
            }
            targets.Add(localPkg);
        }

        if (sourceNames.Count > 0)
        {
            var hasExplicitTarget = !string.IsNullOrWhiteSpace(targetName) || !string.IsNullOrWhiteSpace(ios);
            var log = CreateLogSink(password);
            var closure = await ResolveClosureAsync(
                sourceNames, udidArg: null, compatArg: null, targetName, ios, arch, repoFilter: null,
                prebuiltProfile: hasExplicitTarget ? null : deviceProfile,
                password: password, log, ct).ConfigureAwait(false);

            if (!closure.Resolution.Success)
            {
                throw new LimCliException(
                    ExitCodes.PreconditionFailed,
                    "ResolveFailed",
                    Strings.Format(nameof(Strings.Err_DebResolveFailed), closure.Resolution.FailureReason ?? ""));
            }

            var sorted = TopologicalSorter.Sort(closure.Resolution.ToDownload.Select(r => r.Package).ToList()).Ordered;
            var ordered = sorted
                .Select(row => closure.Resolution.ToDownload.First(r => ReferenceEquals(r.Package, row) || SamePackage(r.Package, row)))
                .DistinctBy(r => $"{r.PackageId}\u0000{r.Version}\u0000{r.Package.Architecture}\u0000{r.Package.Repo}", StringComparer.Ordinal)
                .ToList();

            foreach (var pkg in ordered)
            {
                if (!seenPackageIds.Add(pkg.PackageId))
                {
                    throw new LimCliException(
                        ExitCodes.UsageError,
                        "DuplicatePackageId",
                        Strings.Format(nameof(Strings.Err_DebDuplicatePackageId), pkg.PackageId));
                }
            }

            var fetched = await FetchPackagesAsync(ordered, closure.RepoUrls, log, ct).ConfigureAwait(false);
            foreach (var f in fetched)
            {
                targets.Add(new Afc2TargetPackage(
                    f.Package.PackageId,
                    f.Package.Version,
                    f.SourceUrl,
                    f.Package.Package.Size ?? f.Bytes,
                    f.Package.Package.Md5 ?? "",
                    f.FilePath));
            }
        }

        if (targets.Count == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "package"));

        var options = new Afc2BootstrapOptions(
            Udid: effectiveUdid,
            Username: string.IsNullOrWhiteSpace(user) ? DefaultSshUser : user.Trim(),
            Password: password ?? DefaultSshPassword,
            ManualHost: manualHost,
            Port: port,
            InstallMode: mode,
            AutoRestart: reboot,
            CacheDirectory: Afc2CacheDirectory,
            TargetPackages: targets,
            RunUiCache: uicache,
            IsAfc2BootstrapPreset: false,
            ExpectedProductType: expectedProductType,
            ExpectedProductVersion: expectedProductVersion);

        Directory.CreateDirectory(Afc2CacheDirectory);
        var runLog = CreateLogSink(password);
        runLog.Write($"[install] 开始推送 {targets.Count} 个 DEB 包到 {(manualHost ?? effectiveUdid)}，模式 {mode}");
        var service = _ctx.CreateAfc2BootstrapService(runLog);
        var result = await service.RunAsync(options, progress: null, ct).ConfigureAwait(false);
        return MapBootstrapResult(cmd, result, password);
    }

    // ── device uicache ──────────────────────────────────────────────────────

    public Task<LimResult> UicacheAsync(
        string? udidArg,
        string? host,
        string? portRaw,
        string? user,
        string? password,
        CancellationToken ct,
        string? compatArg = null)
    {
        var effectivePassword = string.IsNullOrEmpty(password) ? DefaultSshPassword : password;
        return GuardAsync(effectivePassword, () => UicacheCoreAsync(udidArg, compatArg, host, portRaw, user, effectivePassword, ct));
    }

    private async Task<LimResult> UicacheCoreAsync(
        string? udidArg,
        string? compatArg,
        string? host,
        string? portRaw,
        string? user,
        string? password,
        CancellationToken ct)
    {
        const string cmd = "device uicache";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);
        var port = ParsePort(portRaw);
        var (effectiveUdid, manualHost, _) = await ResolveConnectionTargetAsync(cmd, udidArg, compatArg, host, password, ct).ConfigureAwait(false);

        if (_ctx.DryRun)
        {
            return LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                string.IsNullOrWhiteSpace(effectiveUdid) ? null : effectiveUdid,
                new[] { "verify-device", "ssh-uicache" },
                new Dictionary<string, object?>
                {
                    ["host"] = manualHost,
                    ["port"] = port,
                    ["user"] = string.IsNullOrWhiteSpace(user) ? DefaultSshUser : user.Trim(),
                });
        }

        var options = new Afc2UicacheOptions(
            Udid: effectiveUdid,
            Username: string.IsNullOrWhiteSpace(user) ? DefaultSshUser : user.Trim(),
            Password: password ?? DefaultSshPassword,
            ManualHost: manualHost,
            Port: port);

        var log = CreateLogSink(password);
        log.Write($"[uicache] 开始执行 uicache：目标 {(manualHost ?? effectiveUdid)}，端口 {port}");
        var service = _ctx.CreateAfc2BootstrapService(log);
        var result = await service.RunUicacheAsync(options, ct).ConfigureAwait(false);
        var maskedOutput = MaskSecret(result.Output, password);
        var data = new DeviceUicacheData(effectiveUdid, manualHost ?? "", port, result.Channel, result.ExitCode ?? -1, maskedOutput);

        if (result.Succeeded)
        {
            if (!_ctx.Json && !_ctx.Quiet)
                _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_DebUicacheOk), result.Channel, data.ExitCode));
            return LimResult.Ok(cmd, data);
        }

        var code = result.FailureKind switch
        {
            Afc2BootstrapFailureKind.DeviceNotFound => ExitCodes.DeviceError,
            Afc2BootstrapFailureKind.OpenSshNotRunning or Afc2BootstrapFailureKind.AuthFailed => ExitCodes.PreconditionFailed,
            Afc2BootstrapFailureKind.Canceled => ExitCodes.Cancelled,
            _ => ExitCodes.ExternalFailure,
        };
        throw new LimCliException(
            code,
            result.FailureKind.ToString(),
            Strings.Format(nameof(Strings.Err_DebUicacheFailed), result.FailureKind, maskedOutput),
            payload: data);
    }

    // ── 内部复用辅助 ────────────────────────────────────────────────────────

    private async Task<LimResult> GuardAsync(string? password, Func<Task<LimResult>> body)
    {
        try
        {
            return await body().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (LimCliException ex)
        {
            var masked = MaskSecret(ex.Message, password);
            if (!string.Equals(masked, ex.Message, StringComparison.Ordinal))
                throw new LimCliException(ex.Code, ex.ErrorType, masked, ex, ex.Payload);
            throw;
        }
        catch (Exception ex) when (ex is DebFetchException or HttpDownloadException or HttpRequestException)
        {
            throw new LimCliException(
                ExitCodes.NetworkError,
                "NetworkError",
                Strings.Format(nameof(Strings.Err_DebDownloadFailed), MaskSecret(ex.Message, password)),
                ex);
        }
        catch (Exception ex)
        {
            throw new LimCliException(
                ExitCodes.GeneralError,
                "Unexpected",
                Strings.Format(nameof(Strings.Err_Unexpected), MaskSecret(ex.Message, password)),
                ex);
        }
    }

    internal static string MaskSecret(string? text, string? password)
    {
        var value = text ?? "";
        if (string.IsNullOrEmpty(password))
            return value;

        value = value.Replace(password, "***", StringComparison.Ordinal);

        var urlEncoded = Uri.EscapeDataString(password);
        if (!string.Equals(urlEncoded, password, StringComparison.Ordinal))
            value = value.Replace(urlEncoded, "***", StringComparison.Ordinal);

        var formEncoded = urlEncoded.Replace("%20", "+", StringComparison.Ordinal);
        if (!string.Equals(formEncoded, urlEncoded, StringComparison.Ordinal)
            && !string.Equals(formEncoded, password, StringComparison.Ordinal))
            value = value.Replace(formEncoded, "***", StringComparison.Ordinal);

        return value;
    }

    private static List<string> NormalizeNames(IReadOnlyList<string>? packages)
    {
        var list = (packages ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p.Trim())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (list.Count == 0)
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "package"));
        return list;
    }

    private static int ParsePort(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return 22;
        if (!int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
            throw new LimCliException(ExitCodes.UsageError, "InvalidOptionValue", Strings.Format(nameof(Strings.Err_InvalidPort), raw));
        return port;
    }

    private static Afc2InstallMode ParseInstallMode(string? raw)
    {
        var mode = string.IsNullOrWhiteSpace(raw) ? "smart" : raw.Trim().ToLowerInvariant();
        return mode switch
        {
            "smart" => Afc2InstallMode.AutoSmart,
            "dpkg" => Afc2InstallMode.DpkgImmediate,
            "autoinstall" => Afc2InstallMode.AutoInstall,
            _ => throw new LimCliException(ExitCodes.UsageError, "InvalidOptionValue", Strings.Format(nameof(Strings.Err_InvalidMode), raw)),
        };
    }

    private async Task<(string Udid, string? ManualHost, DeviceProbe? Probe)> ResolveConnectionTargetAsync(
        string commandName,
        string? udidArg,
        string? compatArg,
        string? host,
        string? password,
        CancellationToken ct)
    {
        LimCommandRunner.EnsureCompatNotPassed(commandName, compatArg);
        if (!string.IsNullOrWhiteSpace(host))
            return (udidArg?.Trim() ?? "", host.Trim(), null);

        var (udid, probe) = await VerifyUsbDeviceAsync(commandName, udidArg, compatArg, password, ct).ConfigureAwait(false);
        return (udid, null, probe);
    }

    private async Task<(string Udid, DeviceProbe Probe)> VerifyUsbDeviceAsync(
        string commandName,
        string? udidArg,
        string? compatArg,
        string? password,
        CancellationToken ct)
    {
        LimCommandRunner.EnsureCompatNotPassed(commandName, compatArg);
        try
        {
            var runner = new LimCommandRunner(_ctx);
            var target = await runner.ResolveTargetAsync(udidArg, compatArg: null, ct, allowCompatHint: false).ConfigureAwait(false);
            var udid = await runner.ResolveSingleDeviceAsync(target, ct, allowCompatHint: false).ConfigureAwait(false);
            var probe = await runner.VerifyDeviceIdentityAsync(udid, ct).ConfigureAwait(false);
            return (udid, probe);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (LimCliException ex) when (ex.Code is ExitCodes.DeviceError or ExitCodes.UsageError)
        {
            throw new LimCliException(ex.Code, ex.ErrorType, MaskSecret(ex.Message, password), ex);
        }
        catch (LimCliException ex)
        {
            throw new LimCliException(ExitCodes.DeviceError, "DeviceIdentityCheckFailed", MaskSecret(ex.Message, password), ex);
        }
        catch (Exception ex)
        {
            throw new LimCliException(ExitCodes.DeviceError, "DeviceIdentityCheckFailed", MaskSecret(ex.Message, password), ex);
        }
    }

    private static TargetProfile ProfileFromProbe(DeviceProbe probe)
    {
        var arches = (probe.CpuArch ?? "").Contains("arm64", StringComparison.OrdinalIgnoreCase)
            ? new[] { "iphoneos-arm", "iphoneos-arm64" }
            : new[] { "iphoneos-arm" };
        return new TargetProfile
        {
            Name = $"{probe.ProductType} ({probe.Version})",
            ProductType = string.IsNullOrWhiteSpace(probe.ProductType) ? "iPhone" : probe.ProductType,
            IosVersion = probe.Version,
            BuildVersion = probe.Build,
            Arches = arches,
        };
    }

    private async Task<TargetProfile> BuildTargetProfileAsync(
        string commandName,
        string? udidArg,
        string? compatArg,
        string? targetName,
        string? ios,
        string? arch,
        string? password,
        CancellationToken ct)
    {
        LimCommandRunner.EnsureCompatNotPassed(commandName, compatArg);
        string? validatedIos = null;
        if (!string.IsNullOrWhiteSpace(ios))
        {
            var trimmedIos = ios.Trim();
            if (!IsValidIosVersion(trimmedIos))
            {
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "InvalidOptionValue",
                    Strings.Format(nameof(Strings.Err_InvalidArguments), $"--ios '{trimmedIos}'"));
            }
            validatedIos = trimmedIos;
        }

        if (!string.IsNullOrWhiteSpace(targetName))
        {
            var key = targetName.Trim();
            var compact = CompactTargetKey(key);
            var preset = BuiltInTargets.All().FirstOrDefault(t =>
                string.Equals(t.Name, key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(t.ProductType, key, StringComparison.OrdinalIgnoreCase)
                || string.Equals(CompactTargetKey(t.Name), compact, StringComparison.OrdinalIgnoreCase));
            if (preset is null)
            {
                var available = string.Join(", ", BuiltInTargets.All().Select(t => $"{t.ProductType} ({t.Name})"));
                throw new LimCliException(
                    ExitCodes.UsageError,
                    "InvalidTarget",
                    Strings.Format(nameof(Strings.Err_DebTargetNotFound), targetName, available));
            }

            var profile = preset;
            if (validatedIos is not null) profile = profile with { IosVersion = validatedIos };
            if (!string.IsNullOrWhiteSpace(arch)) profile = profile with { Arches = [arch.Trim()] };
            return profile;
        }

        if (validatedIos is not null)
        {
            return new TargetProfile
            {
                Name = $"iOS {validatedIos} ({arch ?? "iphoneos-arm"})",
                ProductType = "iPhone",
                IosVersion = validatedIos,
                Arches = string.IsNullOrWhiteSpace(arch) ? ["iphoneos-arm"] : [arch.Trim()],
            };
        }

        if (!string.IsNullOrWhiteSpace(udidArg))
        {
            var (_, probe) = await VerifyUsbDeviceAsync(commandName, udidArg, compatArg, password, ct).ConfigureAwait(false);
            return ProfileFromProbe(probe);
        }

        throw new LimCliException(ExitCodes.UsageError, "MissingTarget", Strings.Err_DebTargetRequired);
    }

    private static bool IsValidIosVersion(string text)
    {
        var parts = text.Split('.');
        if (parts.Length is < 1 or > 3) return false;
        foreach (var part in parts)
        {
            if (part.Length == 0 || !part.All(char.IsAsciiDigit))
                return false;
        }
        return DebianVersion.TryParse(text, out _);
    }

    private static string CompactTargetKey(string text)
    {
        var chars = text.Where(c => char.IsLetterOrDigit(c)).Select(char.ToLowerInvariant).ToArray();
        return new string(chars);
    }

    private async Task<ResolveOutcome> ResolveClosureAsync(
        List<string> packageNames,
        string? udidArg,
        string? compatArg,
        string? targetName,
        string? ios,
        string? arch,
        string? repoFilter,
        TargetProfile? prebuiltProfile,
        string? password,
        ILogSink log,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // 先校验目标参数（非法/缺失一律 UsageError 2），再检查本地索引是否存在。
        var profile = prebuiltProfile ?? await BuildTargetProfileAsync("deb resolve", udidArg, compatArg, targetName, ios, arch, password, ct).ConfigureAwait(false);

        if (!File.Exists(ArchiveDbPath))
        {
            throw new LimCliException(
                ExitCodes.PreconditionFailed,
                "IndexNotFound",
                Strings.Format(nameof(Strings.Err_DebIndexMissing), ArchiveDbPath));
        }

        using var db = ArchiveDatabase.Open(ArchiveDbPath);
        var repository = new PackageRepository(db, NullLogSink.Instance);
        IPackageSource source = new DatabasePackageSource(repository, profile.Arches, log);
        if (!string.IsNullOrWhiteSpace(repoFilter))
            source = new RepoFilteredPackageSource(source, repoFilter.Trim());

        foreach (var name in packageNames)
        {
            if (source.Find(name).Count == 0)
            {
                throw new LimCliException(
                    ExitCodes.PreconditionFailed,
                    "PackageNotFound",
                    Strings.Format(nameof(Strings.Err_DebPackageNotFound), name));
            }
        }

        var resolver = new DependencyResolver(source, new BasePackageProvider(profile), log);
        var resolution = resolver.Resolve(packageNames, new ResolveOptions());
        var repoUrls = repository.LoadRepos().ToDictionary(r => r.Name, r => r.BaseUrl, StringComparer.Ordinal);
        return new ResolveOutcome(profile, resolution, repoUrls);
    }

    private sealed record ResolveOutcome(TargetProfile Profile, ResolutionResult Resolution, IReadOnlyDictionary<string, string> RepoUrls);

    private async Task<List<DebFetchResult>> FetchPackagesAsync(
        List<ResolvedPackage> orderedPackages,
        IReadOnlyDictionary<string, string> repoUrls,
        ILogSink log,
        CancellationToken ct)
    {
        var poolDir = PoolDirectory;
        var cachedPathLookup = new Dictionary<string, string>(StringComparer.Ordinal);

        if (File.Exists(ArchiveDbPath))
        {
            using (var lookupDb = ArchiveDatabase.Open(ArchiveDbPath))
            {
                var libraryStore = new LibraryStore(lookupDb);
                foreach (var entry in libraryStore.LoadPool())
                {
                    if (PoolStore.TryResolveConfinedUnder(poolDir, entry.RelativePath, out var confinedPath))
                    {
                        cachedPathLookup[$"{entry.PackageId}\u0000{entry.Version}\u0000{entry.Architecture}\u0000{entry.Repo}"] = confinedPath;
                    }
                    else
                    {
                        log.Write($"跳过越界或无效的缓存相对路径：{entry.PackageId} ({entry.RelativePath})");
                    }
                }
            }
        }

        var pins = new List<IDisposable>();
        try
        {
            var fetcher = new DebFetcher(
                new HttpDownloader(_ctx.HttpClient),
                new HttpDownloadOptions(),
                repoUrls,
                poolDir,
                log,
                pkg => cachedPathLookup.TryGetValue($"{pkg.PackageId}\u0000{pkg.Version}\u0000{pkg.Architecture}\u0000{pkg.Repo}", out var p) ? p : null,
                pins.Add);

            var results = new List<DebFetchResult>(orderedPackages.Count);
            foreach (var pkg in orderedPackages)
            {
                results.Add(await fetcher.FetchAsync(pkg, progress: null, ct).ConfigureAwait(false));
            }

            if (results.Count > 0)
            {
                using var writeDb = ArchiveDatabase.Open(ArchiveDbPath);
                var store = new LibraryStore(writeDb);
                var entries = results.Select(r => new LibraryPoolEntry(
                    r.Package.PackageId,
                    r.Package.Version,
                    r.Package.Package.Architecture,
                    r.Package.Package.Repo,
                    Path.GetRelativePath(poolDir, r.FilePath),
                    r.Bytes,
                    r.Package.Package.Sha256,
                    _ctx.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    r.Package.Package.Name)).ToList();
                store.UpsertPool(entries);
            }

            return results;
        }
        finally
        {
            foreach (var pin in pins)
            {
                try { pin.Dispose(); }
                catch { /* best-effort */ }
            }
        }
    }

    private static async Task<Afc2TargetPackage> BuildLocalTargetPackageAsync(string fullPath, CancellationToken ct)
    {
        DebControlMetadata meta;
        try
        {
            meta = await DebControlReader.ReadMetadataAsync(fullPath, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidDataException ex)
        {
            throw new LimCliException(ExitCodes.UsageError, "InvalidDebFile", Strings.Format(nameof(Strings.Err_DebInvalidFile), $"{fullPath} ({ex.Message})"), ex);
        }

        var info = new FileInfo(fullPath);
        string md5Hex;
        await using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true))
        {
            var hash = await MD5.HashDataAsync(fs, ct).ConfigureAwait(false);
            md5Hex = Convert.ToHexString(hash).ToLowerInvariant();
        }

        return new Afc2TargetPackage(meta.PackageId, meta.Version, string.Empty, info.Length, md5Hex, fullPath);
    }

    private static DebPackageItem ToPackageItem(PackageRow row)
        => new(
            row.PackageId,
            row.Name ?? "",
            row.Version,
            row.Architecture,
            row.Section ?? "",
            row.Description ?? "",
            row.Size ?? 0,
            row.Repo,
            row.Md5 ?? "",
            row.Filename ?? "");

    private static DebResolveData ToResolveData(TargetProfile profile, ResolutionResult resolution)
        => new(
            new DebTargetData(profile.ProductType, profile.IosVersion, profile.BuildVersion ?? "", profile.CpuName, profile.Arches),
            resolution.Success,
            resolution.TotalBytes,
            resolution.ToDownload.Select(r => ToPackageItem(r.Package)).ToList(),
            resolution.Satisfied.Select(s => new DebSatisfiedItem(s.Parent, s.Name, s.Source, s.Version)).ToList(),
            resolution.Unresolved.Select(u => new DebMissingItem(u.Parent, u.Text, u.Reason)).ToList(),
            resolution.Cycles,
            resolution.FailureReason);

    private LimResult MapBootstrapResult(string command, Afc2BootstrapResult result, string? password)
    {
        var alreadyHasAfc2 = result.FailureKind == Afc2BootstrapFailureKind.AlreadyHasAfc2;
        var data = new DebBootstrapData(
            AlreadyHasAfc2: alreadyHasAfc2,
            Channel: string.IsNullOrWhiteSpace(result.TransferChannel) ? "ssh" : result.TransferChannel,
            InstalledPackages: result.InstalledPackages,
            SkippedPackages: result.SkippedPackages,
            RestartTriggered: result.RestartTriggered,
            UiCacheTriggered: result.UiCacheTriggered,
            FallbackToAutoInstall: result.FallbackToAutoInstall,
            PostProbeAfc2Available: result.PostProbeAfc2Available,
            FailureKind: result.FailureKind.ToString(),
            Detail: MaskSecret(result.Message, password));

        var code = result.FailureKind switch
        {
            Afc2BootstrapFailureKind.None or Afc2BootstrapFailureKind.AlreadyHasAfc2 => ExitCodes.Ok,
            Afc2BootstrapFailureKind.DeviceNotFound => ExitCodes.DeviceError,
            Afc2BootstrapFailureKind.OpenSshNotRunning or Afc2BootstrapFailureKind.AuthFailed or Afc2BootstrapFailureKind.ConflictDetected => ExitCodes.PreconditionFailed,
            Afc2BootstrapFailureKind.PackageDownloadFailed => ExitCodes.NetworkError,
            Afc2BootstrapFailureKind.Canceled => ExitCodes.Cancelled,
            Afc2BootstrapFailureKind.UploadFailed or Afc2BootstrapFailureKind.InstallFailed or Afc2BootstrapFailureKind.VerifyFailed => ExitCodes.ExternalFailure,
            _ => ExitCodes.ExternalFailure,
        };

        if (code == ExitCodes.Ok)
        {
            if (!_ctx.Json && !_ctx.Quiet)
            {
                _ctx.Out.WriteLine(alreadyHasAfc2
                    ? Strings.Out_DebAlreadyHasAfc2
                    : Strings.Format(nameof(Strings.Out_DebBootstrapOk), data.Channel, data.InstalledPackages.Count, data.SkippedPackages.Count));
            }
            return LimResult.Ok(command, data);
        }

        var formatKey = command == "deb install" ? nameof(Strings.Err_DebInstallFailed) : nameof(Strings.Err_DebBootstrapFailed);
        var message = Strings.Format(formatKey, result.FailureKind, data.Detail ?? "");
        throw new LimCliException(code, result.FailureKind.ToString(), message, payload: data);
    }

    public async Task<LimResult> PackTarAsync(
        string[]? debPaths,
        string? outputPath,
        CancellationToken ct)
    {
        const string cmd = "deb pack-tar";
        ct.ThrowIfCancellationRequested();

        if (debPaths is null || debPaths.Length == 0 || debPaths.All(string.IsNullOrWhiteSpace))
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "deb paths"));

        var targetPath = string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(_ctx.CyDownloadDirectory, AutoInstallTarBuilder.DefaultOutputFileName)
            : Path.GetFullPath(outputPath.Trim());

        var log = CreateLogSink(password: null);
        AutoInstallTarResult result;
        try
        {
            result = await AutoInstallTarBuilder.BuildAsync(debPaths, targetPath, log, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException ex)
        {
            throw new LimCliException(ExitCodes.UsageError, "FileNotFound", ex.Message, ex);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or InvalidDataException)
        {
            throw new LimCliException(ExitCodes.UsageError, "PackTarFailed", ex.Message, ex);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new LimCliException(ExitCodes.ExternalFailure, "PackTarIoError", ex.Message, ex);
        }

        var entries = result.Entries
            .Select(e => new DebPackTarEntryItem(e.Order, e.SourcePath, e.TarEntryPath, e.PackageId, e.Version, e.SizeBytes))
            .ToArray();
        var data = new DebPackTarData(result.OutputPath, result.TotalBytes, result.EntryCount, entries, result.Warnings);

        if (!_ctx.Json)
        {
            _ctx.Out.WriteLine($"{result.OutputPath} ({result.EntryCount} deb, {result.TotalBytes} B)");
            foreach (var e in entries)
                _ctx.Out.WriteLine($"  {e.Order:D2}. {e.TarEntryPath} ({e.PackageId ?? "?"} {e.Version ?? ""})");
            foreach (var w in result.Warnings)
                _ctx.ErrorOut.WriteLine($"WARN: {w}");
        }

        return LimResult.Ok(cmd, data);
    }

    // ── deb installed ───────────────────────────────────────────────────────

    public Task<LimResult> InstalledAsync(
        string? udidArg,
        string? host,
        string? portRaw,
        string? user,
        string? password,
        CancellationToken ct,
        string? compatArg = null)
    {
        var effectivePassword = string.IsNullOrEmpty(password) ? DefaultSshPassword : password;
        return GuardAsync(effectivePassword, () => InstalledCoreAsync(udidArg, compatArg, host, portRaw, user, effectivePassword, ct));
    }

    private async Task<LimResult> InstalledCoreAsync(
        string? udidArg,
        string? compatArg,
        string? host,
        string? portRaw,
        string? user,
        string? password,
        CancellationToken ct)
    {
        const string cmd = "deb installed";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);
        var port = ParsePort(portRaw);
        var (effectiveUdid, manualHost, probe) = await ResolveConnectionTargetAsync(cmd, udidArg, compatArg, host, password, ct).ConfigureAwait(false);

        var options = new Afc2BootstrapOptions(
            Udid: effectiveUdid,
            Username: string.IsNullOrWhiteSpace(user) ? DefaultSshUser : user.Trim(),
            Password: password ?? DefaultSshPassword,
            ManualHost: manualHost,
            Port: port,
            ExpectedProductType: probe?.ProductType,
            ExpectedProductVersion: probe?.Version);

        var channel = string.IsNullOrWhiteSpace(manualHost) ? "usb-ssh" : "ssh";
        SshCommandOutput statusRes;
        try
        {
            await using var session = await _ctx.SshSessions.ConnectAsync(options, ct).ConfigureAwait(false);
            statusRes = await session.RunCommandAsync($"cat -- {DeviceEnvironmentProbe.DpkgStatusPath}", ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (LimCliException)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw new LimCliException(
                ExitCodes.PreconditionFailed,
                "SshFailed",
                Strings.Format(nameof(Strings.Err_DebInstalledFailed), MaskSecret(ex.Message, password)),
                ex);
        }

        if (statusRes.ExitCode != 0)
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "DpkgStatusFailed",
                Strings.Format(nameof(Strings.Err_DebInstalledFailed), $"rc={statusRes.ExitCode} {MaskSecret(statusRes.StdErr.Trim(), password)}"));
        }

        var parsed = DpkgStatusParser.Parse(statusRes.StdOut);
        var items = parsed.Values
            .OrderBy(p => p.PackageId, StringComparer.OrdinalIgnoreCase)
            .Select(p => new DebInstalledItem(
                p.PackageId,
                string.IsNullOrWhiteSpace(p.Name) ? p.PackageId : p.Name,
                p.Version,
                p.Architecture,
                p.Section,
                p.Status,
                p.IsInstalled,
                p.IsSystemBasePackage,
                p.InstalledSizeKiB))
            .ToList();

        var data = new DebInstalledData(effectiveUdid, manualHost ?? "", port, channel, items.Count, items);
        if (!_ctx.Json)
        {
            if (items.Count == 0)
            {
                if (!_ctx.Quiet) _ctx.Out.WriteLine(Strings.Out_DebInstalledEmpty);
            }
            else
            {
                foreach (var pkg in items)
                    _ctx.Out.WriteLine($"{pkg.PackageId}  {pkg.Version}  [{pkg.Architecture}]  {pkg.Name}");
                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_DebInstalledCount), items.Count));
            }
        }

        return LimResult.Ok(cmd, data);
    }

    // ── deb group ───────────────────────────────────────────────────────────

    public Task<LimResult> GroupListAsync(CancellationToken ct)
    {
        const string cmd = "deb group list";
        ct.ThrowIfCancellationRequested();

        var file = LoadDebGroupsOrWarn();
        var entries = file.Groups
            .Select(g => new DebGroupEntry(g.Name, g.Members.Count, g.Members.ToList()))
            .ToList();
        var data = new DebGroupListData(entries.Count, entries);

        if (!_ctx.Json)
        {
            if (entries.Count == 0)
            {
                if (!_ctx.Quiet) _ctx.Out.WriteLine(Strings.Out_DebGroupsEmpty);
            }
            else
            {
                foreach (var e in entries)
                    _ctx.Out.WriteLine($"{e.Name}  ({e.MemberCount})");
                if (!_ctx.Quiet)
                    _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_DebGroupsCount), entries.Count));
            }
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> GroupShowAsync(string name, CancellationToken ct)
    {
        const string cmd = "deb group show";
        ct.ThrowIfCancellationRequested();

        var file = LoadDebGroupsOrWarn();
        var group = FindDebGroupOrThrow(file, name);

        var knownRoots = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (File.Exists(ArchiveDbPath))
        {
            using var db = ArchiveDatabase.Open(ArchiveDbPath);
            var store = new LibraryStore(db);
            foreach (var lg in store.LoadGroups())
                knownRoots.Add(lg.RootPackage);
            foreach (var entry in store.LoadPool())
                knownRoots.Add(entry.PackageId);
        }

        var members = group.Members
            .Select(pkg => new DebGroupMemberEntry(pkg, knownRoots.Contains(pkg)))
            .ToList();
        var data = new DebGroupShowData(group.Name, members.Count, members);

        if (!_ctx.Json)
        {
            _ctx.Out.WriteLine($"{group.Name} ({members.Count})");
            foreach (var m in members)
                _ctx.Out.WriteLine($"  [{(m.InLibrary ? "pool" : "-")}] {m.PackageId}");
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> GroupCreateAsync(string name, CancellationToken ct)
    {
        const string cmd = "deb group create";
        ct.ThrowIfCancellationRequested();

        var file = LoadDebGroupsOrWarn();
        var trimmed = (name ?? "").Trim();
        var err = UserGroupsStore.ValidateName(file, trimmed);
        if (err is not null)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "InvalidGroupName",
                Strings.Format(nameof(Strings.Err_DebGroupInvalidName), trimmed, err));
        }

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "create-deb-group" },
                new Dictionary<string, object?> { ["name"] = trimmed }));
        }

        file.Groups.Add(new UserGroup { Name = trimmed });
        SaveDebGroupsOrThrow(file);

        var data = new DebGroupMutateData(trimmed, 1, 0);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_DebGroupCreated), trimmed));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> GroupDeleteAsync(string name, CancellationToken ct)
    {
        const string cmd = "deb group delete";
        ct.ThrowIfCancellationRequested();

        var file = LoadDebGroupsOrWarn();
        var group = FindDebGroupOrThrow(file, name);

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "delete-deb-group" },
                new Dictionary<string, object?> { ["name"] = group.Name, ["memberCount"] = group.Members.Count }));
        }

        file.Groups.Remove(group);
        SaveDebGroupsOrThrow(file);

        var data = new DebGroupMutateData(group.Name, 1, 0);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_DebGroupDeleted), group.Name));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> GroupAddAsync(string name, IReadOnlyList<string> packages, CancellationToken ct)
    {
        const string cmd = "deb group add";
        ct.ThrowIfCancellationRequested();

        var items = NormalizeNames(packages);
        var file = LoadDebGroupsOrWarn();
        var group = FindDebGroupOrThrow(file, name);

        var toAdd = items
            .Where(pkg => !group.Members.Contains(pkg, StringComparer.OrdinalIgnoreCase))
            .ToList();

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "add-deb-group-members" },
                new Dictionary<string, object?> { ["name"] = group.Name, ["wouldAdd"] = toAdd }));
        }

        group.Members.AddRange(toAdd);
        if (toAdd.Count > 0) SaveDebGroupsOrThrow(file);

        var data = new DebGroupMutateData(group.Name, toAdd.Count, group.Members.Count);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_DebGroupAdded), group.Name, toAdd.Count, group.Members.Count));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    public Task<LimResult> GroupRemoveAsync(string name, IReadOnlyList<string> packages, CancellationToken ct)
    {
        const string cmd = "deb group remove";
        ct.ThrowIfCancellationRequested();

        var items = NormalizeNames(packages);
        var file = LoadDebGroupsOrWarn();
        var group = FindDebGroupOrThrow(file, name);

        var itemSet = new HashSet<string>(items, StringComparer.OrdinalIgnoreCase);
        var wouldRemove = group.Members.Count(m => itemSet.Contains(m));

        if (_ctx.DryRun)
        {
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "remove-deb-group-members" },
                new Dictionary<string, object?> { ["name"] = group.Name, ["wouldRemove"] = wouldRemove, ["requested"] = items }));
        }

        var removed = group.Members.RemoveAll(m => itemSet.Contains(m));
        if (removed > 0) SaveDebGroupsOrThrow(file);

        var data = new DebGroupMutateData(group.Name, removed, group.Members.Count);
        if (!_ctx.Json && !_ctx.Quiet)
            _ctx.Out.WriteLine(Strings.Format(nameof(Strings.Out_DebGroupRemoved), group.Name, removed, group.Members.Count));
        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    // ── deb clean-cache ─────────────────────────────────────────────────────

    public Task<LimResult> CleanCacheAsync(CancellationToken ct)
    {
        const string cmd = "deb clean-cache";
        ct.ThrowIfCancellationRequested();

        if (!File.Exists(ArchiveDbPath))
        {
            var emptyData = new DebCleanCacheData(false, 0, 0, 0, 0);
            if (!_ctx.Json && !_ctx.Quiet)
                _ctx.Out.WriteLine(Strings.Out_DebSearchIndexMissing);
            return Task.FromResult(LimResult.Ok(cmd, emptyData));
        }

        using var db = ArchiveDatabase.Open(ArchiveDbPath);
        var store = new LibraryStore(db);

        if (_ctx.DryRun)
        {
            var stats = store.CountUnreferencedPool();
            return Task.FromResult(LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udid: null,
                new[] { "scan-unreferenced-pool", "delete-unreferenced-pool" },
                new Dictionary<string, object?>
                {
                    ["unreferencedEntries"] = stats.Entries,
                    ["unreferencedFiles"] = stats.Files,
                    ["unreferencedBytes"] = stats.Bytes,
                }));
        }

        var log = CreateLogSink(password: null);
        var result = store.DeleteUnreferencedPool(PoolDirectory, log);
        var data = new DebCleanCacheData(true, result.DeletedRows, result.DeletedFiles, result.DeletedBytes, result.FailedFiles);

        if (!_ctx.Json && !_ctx.Quiet)
        {
            _ctx.Out.WriteLine(Strings.Format(
                nameof(Strings.Out_DebCleanedCache),
                data.DeletedRows,
                data.DeletedFiles,
                IdeviceGui.Services.LibraryStatsCalculator.FormatBytes(data.DeletedBytes),
                data.FailedFiles));
        }

        return Task.FromResult(LimResult.Ok(cmd, data));
    }

    // ── deb export-autoinstall ──────────────────────────────────────────────

    public Task<LimResult> ExportAutoInstallAsync(
        IReadOnlyList<string>? items,
        string? outDir,
        string? udidArg,
        string? targetName,
        string? ios,
        string? arch,
        CancellationToken ct,
        string? compatArg = null)
        => GuardAsync(password: null, () => ExportAutoInstallCoreAsync(items, outDir, udidArg, compatArg, targetName, ios, arch, ct));

    private async Task<LimResult> ExportAutoInstallCoreAsync(
        IReadOnlyList<string>? rawItems,
        string? outDir,
        string? udidArg,
        string? compatArg,
        string? targetName,
        string? ios,
        string? arch,
        CancellationToken ct)
    {
        const string cmd = "deb export-autoinstall";
        LimCommandRunner.EnsureCompatNotPassed(cmd, compatArg);

        if (string.IsNullOrWhiteSpace(outDir))
            throw new LimCliException(ExitCodes.UsageError, "InvalidArguments", Strings.Format(nameof(Strings.Err_InvalidArguments), "--out"));

        var trimmedOut = outDir.Trim().Trim('"');
        string exportDir;
        try
        {
            exportDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(trimmedOut));
        }
        catch (Exception ex)
        {
            throw new LimCliException(ExitCodes.UsageError, "InvalidOutPath", Strings.Format(nameof(Strings.Err_InvalidDataDir), outDir), ex);
        }

        try
        {
            LimStartup.EnsureSafeWritePath(exportDir, trimmedOut);
        }
        catch (LimCliException ex)
        {
            throw new LimCliException(ExitCodes.UsageError, "ReadOnlyOutPath", ex.Message, ex);
        }

        var requested = NormalizeNames(rawItems);
        var groupFile = LoadDebGroupsOrWarn();
        var expanded = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var token in requested)
        {
            var group = UserGroupsStore.Find(groupFile, token);
            if (group is not null && group.Members.Count > 0)
            {
                foreach (var member in group.Members)
                {
                    if (seen.Add(member))
                        expanded.Add(member);
                }
            }
            else if (seen.Add(token))
            {
                expanded.Add(token);
            }
        }

        if (_ctx.DryRun)
        {
            return LimCommandRunner.CreateDryRun(
                _ctx,
                cmd,
                udidArg,
                new[] { "expand-groups", "resolve-closure", "topological-sort", "export-autoinstall" },
                new Dictionary<string, object?>
                {
                    ["outputDirectory"] = exportDir,
                    ["requested"] = requested,
                    ["expandedPackages"] = expanded,
                });
        }

        var log = CreateLogSink(password: null);
        var outcome = await ResolveClosureAsync(expanded, udidArg, compatArg, targetName, ios, arch, repoFilter: null, prebuiltProfile: null, password: null, log, ct).ConfigureAwait(false);
        if (!outcome.Resolution.Success)
        {
            throw new LimCliException(
                ExitCodes.PreconditionFailed,
                "ResolveFailed",
                Strings.Format(nameof(Strings.Err_DebResolveFailed), outcome.Resolution.FailureReason ?? ""));
        }

        var sorted = TopologicalSorter.Sort(outcome.Resolution.ToDownload.Select(r => r.Package).ToList()).Ordered;
        var orderedPackages = sorted
            .Select(row => outcome.Resolution.ToDownload.First(r => ReferenceEquals(r.Package, row) || SamePackage(r.Package, row)))
            .DistinctBy(r => $"{r.PackageId}\u0000{r.Version}\u0000{r.Package.Architecture}\u0000{r.Package.Repo}", StringComparer.Ordinal)
            .ToList();

        var fetched = await FetchPackagesAsync(orderedPackages, outcome.RepoUrls, log, ct).ConfigureAwait(false);
        var sources = new List<LibrarySourceFile>(fetched.Count);
        var fromCache = 0;
        var order = 0;
        foreach (var r in fetched)
        {
            if (r.FromCache) fromCache++;
            sources.Add(new LibrarySourceFile(
                r.FilePath,
                r.Package.PackageId,
                r.Package.Version,
                r.Package.Package.Architecture,
                order++,
                r.Package.Package.Name,
                r.Package.Package.Repo));
        }

        var exportedResult = LibraryExporter.Copy(sources, exportDir, log);
        var warningList = new List<string>();
        foreach (var m in exportedResult.Missing) warningList.Add($"missing: {m}");
        if (exportedResult.SkippedDifferent > 0) warningList.Add($"skippedDifferent: {exportedResult.SkippedDifferent}");
        if (exportedResult.Failed is { Count: > 0 })
        {
            foreach (var f in exportedResult.Failed) warningList.Add($"failed: {f}");
        }

        var data = new DebExportAutoInstallData(
            exportDir,
            requested,
            expanded,
            fetched.Count - fromCache,
            fromCache,
            exportedResult.Copied.Count,
            exportedResult.TotalBytes,
            warningList,
            exportedResult.Copied);

        if (exportedResult.Failed is { Count: > 0 })
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "ExportFailed",
                Strings.Format(nameof(Strings.Err_DebDownloadFailed), string.Join("; ", exportedResult.Failed)),
                payload: data);
        }

        if (!_ctx.Json && !_ctx.Quiet)
        {
            _ctx.Out.WriteLine(Strings.Format(
                nameof(Strings.Out_DebExportedAutoInstall),
                data.Exported,
                exportDir));
        }

        return LimResult.Ok(cmd, data);
    }

    private UserGroupsFile LoadDebGroupsOrWarn()
    {
        var file = UserGroupsStore.Load(_ctx.CyDownloadDirectory, out var warning);
        if (warning is not null && !_ctx.Json)
            _ctx.ErrorOut.WriteLine(warning);
        return file;
    }

    private void SaveDebGroupsOrThrow(UserGroupsFile file)
    {
        LimStartup.EnsureSafeWritePath(UserGroupsStore.PathFor(_ctx.CyDownloadDirectory));
        if (!UserGroupsStore.Save(file, _ctx.CyDownloadDirectory, out var error))
        {
            throw new LimCliException(
                ExitCodes.ExternalFailure,
                "DebGroupSaveFailed",
                Strings.Format(nameof(Strings.Err_GroupSaveFailed), error ?? "unknown"));
        }
    }

    private static UserGroup FindDebGroupOrThrow(UserGroupsFile file, string? name)
    {
        var group = UserGroupsStore.Find(file, (name ?? "").Trim());
        if (group is null)
        {
            throw new LimCliException(
                ExitCodes.UsageError,
                "DebGroupNotFound",
                Strings.Format(nameof(Strings.Err_DebGroupNotFound), name ?? ""));
        }
        return group;
    }

    private ILogSink CreateLogSink(string? password)
        => new LimFileLogSink(Path.Combine(_ctx.CyDownloadDirectory, "logs", "lim-deb.log"), password);

    private sealed class RepoFilteredPackageSource : IPackageSource
    {
        private readonly IPackageSource _inner;
        private readonly string _repo;

        public RepoFilteredPackageSource(IPackageSource inner, string repo)
        {
            _inner = inner;
            _repo = repo;
        }

        public IReadOnlyList<PackageCandidate> Find(string packageName)
            => _inner.Find(packageName)
                .Where(c => string.Equals(c.Package.Repo, _repo, StringComparison.OrdinalIgnoreCase))
                .ToList();
    }

    /// <summary>中文文件日志（写 &lt;cydownload&gt;\logs\lim-deb.log），线程安全且不抛异常，密码一律脱敏。</summary>
    private sealed class LimFileLogSink : ILogSink
    {
        private static readonly object Gate = new();
        private readonly string _path;
        private readonly string? _password;

        public LimFileLogSink(string path, string? password)
        {
            _path = path;
            _password = password;
        }

        public void Write(string line)
        {
            try
            {
                var dir = Path.GetDirectoryName(_path);
                if (dir is not null) Directory.CreateDirectory(dir);
                var safeLine = MaskSecret(line, _password);
                lock (Gate)
                {
                    File.AppendAllText(
                        _path,
                        DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) + " " + safeLine + Environment.NewLine,
                        Encoding.UTF8);
                }
            }
            catch
            {
                // 日志失败不影响主流程。
            }
        }
    }
}

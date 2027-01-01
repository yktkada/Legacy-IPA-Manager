using System.Buffers;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdeviceShared;
using Microsoft.Data.Sqlite;

namespace IdeviceIndex;

public enum IndexImportMode
{
    FullReplace,
    Incremental,
}

public sealed record IndexDbValidationResult(
    bool IsValid,
    long EntryCount,
    string? Revision,
    string? SchemaVersion,
    string? ErrorMessage);

public sealed record IndexImportProgress(
    string Stage,
    long ProcessedCount,
    long? TotalCount,
    string? Message);

public sealed record IndexImportOptions(
    IndexImportMode Mode,
    bool MergeSources = true,
    bool VerifyBaseRevision = true);

public sealed record IndexImportResult(
    string TargetDbPath,
    long TotalEntries,
    long UpsertedCount,
    long DeletedCount,
    string? Revision,
    bool WasIncremental);

/// <summary>
/// Pure background importer for local `index.db` files and `manifest.json` / `.jsonl.gz` / `.jsonl` / `.json`
/// index packages (full rebuild + single-transaction incremental upsert/delete). Zero UI references.
/// </summary>
internal static class IndexImporter
{
    public const string ExpectedManifestSchema = "legacy-ipa-index";
    public const int ExpectedSchemaVersion = 1;
    internal const long MaxJsonlDecompressedBytes = 2L * 1024L * 1024L * 1024L;
    internal const int MaxJsonlLineChars = 4 * 1024 * 1024;
    internal const long MaxManifestJsonBytes = 16L * 1024L * 1024L;
    internal const long MaxJsonFileBytes = 128L * 1024L * 1024L;
    internal const int MaxManifestDeltas = 256;
    internal const long MaxManifestTotalDownloadBytes = 2L * 1024L * 1024L * 1024L;

    private static readonly string[] RequiredTables = ["meta", "entries", "descriptions", "sources"];

    private static readonly Dictionary<string, string[]> RequiredColumns = new(StringComparer.Ordinal)
    {
        ["meta"] = ["key", "value"],
        ["entries"] =
        [
            "id", "bundle_id", "bundle_lower", "title", "version", "build", "min_os", "min_os_num",
            "device_mask", "arch_mask", "origin", "size", "size_exact", "icon",
            "category", "subgenre", "developer", "distribution", "updated_at",
        ],
        ["descriptions"] = ["entry_id", "lang", "text"],
        // 旧版 schema v1 外部库可能不带 sources.sha256（IndexDatabase.GetSources 已兼容读取），因此不列为必需列。
        ["sources"] = ["id", "entry_id", "source_id", "url", "page", "size", "status", "last_checked"],
    };

    private static readonly Dictionary<string, int> DeviceBits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["iPhone"] = 2,
        ["iPad"] = 4,
        ["AppleTV"] = 8,
    };

    private static readonly Dictionary<string, int> ArchBits = new(StringComparer.OrdinalIgnoreCase)
    {
        ["armv6"] = 1,
        ["armv7"] = 2,
        ["armv7s"] = 4,
        ["armv7f"] = 8,
        ["arm64"] = 16,
        ["arm64e"] = 32,
        ["x86_64"] = 64,
    };

    public static string DefaultDbPath(string? programDir = null)
    {
        var baseDir = IndexerCoreSettings.GetWritableRoot(programDir);
        return Path.Combine(baseDir, "index", "index.db");
    }

    public static string ResolveStartupDbPath(string? cliDbArg, string? settingsPath = null, string? programDir = null)
    {
        if (!string.IsNullOrWhiteSpace(cliDbArg))
            return Path.GetFullPath(cliDbArg.Trim());

        var custom = IndexerCoreSettings.LoadCustomDbPath(settingsPath);
        if (!string.IsNullOrWhiteSpace(custom))
        {
            try
            {
                return Path.GetFullPath(custom);
            }
            catch
            {
                // Fall back to default location if stored custom path is malformed.
            }
        }

        var writableDefault = DefaultDbPath(programDir);
        if (!File.Exists(writableDefault) && MsixRuntime.IsPackaged)
        {
            var installFallback = Path.Combine(
                string.IsNullOrWhiteSpace(programDir) ? AppContext.BaseDirectory : programDir,
                "index",
                "index.db");
            if (File.Exists(installFallback))
                return installFallback;
        }

        return writableDefault;
    }

    public static IndexDbValidationResult ValidateDatabase(string dbPath)
    {
        if (string.IsNullOrWhiteSpace(dbPath))
            return new IndexDbValidationResult(false, 0, null, null, IndexCoreText.Import_Error_DbMissing);

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(dbPath.Trim());
        }
        catch (Exception ex)
        {
            return new IndexDbValidationResult(false, 0, null, null, ex.Message);
        }

        if (!File.Exists(fullPath))
            return new IndexDbValidationResult(false, 0, null, null, IndexCoreText.Import_Error_DbMissing);

        try
        {
            using var conn = SqlitePrimitives.NewConnection(fullPath, SqliteOpenMode.ReadOnly);

            var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using (var tableCmd = conn.CreateCommand())
            {
                tableCmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
                using var reader = tableCmd.ExecuteReader();
                while (reader.Read())
                {
                    if (!reader.IsDBNull(0))
                        tables.Add(reader.GetString(0));
                }
            }

            foreach (var required in RequiredTables)
            {
                if (!tables.Contains(required))
                {
                    return new IndexDbValidationResult(
                        false, 0, null, null,
                        IndexCoreText.Format(nameof(IndexCoreText.Import_Error_DbMissingTableFormat), required));
                }
            }

            foreach (var (table, requiredColumns) in RequiredColumns)
            {
                var existingColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var infoCmd = conn.CreateCommand())
                {
                    infoCmd.CommandText = $"PRAGMA table_info({table})";
                    using var reader = infoCmd.ExecuteReader();
                    while (reader.Read())
                    {
                        if (!reader.IsDBNull(1))
                            existingColumns.Add(reader.GetString(1));
                    }
                }

                foreach (var column in requiredColumns)
                {
                    if (!existingColumns.Contains(column))
                    {
                        return new IndexDbValidationResult(
                            false, 0, null, null,
                            IndexCoreText.Format(nameof(IndexCoreText.Import_Error_DbMissingColumnFormat), table, column));
                    }
                }
            }

            string? schemaVer = null;
            string? revision = null;
            using (var metaCmd = conn.CreateCommand())
            {
                metaCmd.CommandText = "SELECT key, value FROM meta WHERE key IN ('schema_version', 'revision')";
                using var reader = metaCmd.ExecuteReader();
                while (reader.Read())
                {
                    var key = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    var val = reader.IsDBNull(1) ? null : reader.GetString(1);
                    if (string.Equals(key, "schema_version", StringComparison.Ordinal))
                        schemaVer = val;
                    else if (string.Equals(key, "revision", StringComparison.Ordinal))
                        revision = val;
                }
            }

            if (!string.Equals(schemaVer, ExpectedSchemaVersion.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal))
            {
                return new IndexDbValidationResult(
                    false, 0, revision, schemaVer,
                    IndexCoreText.Format(nameof(IndexCoreText.Import_Error_SchemaMismatchFormat), schemaVer ?? "?"));
            }

            using var countCmd = conn.CreateCommand();
            countCmd.CommandText = "SELECT COUNT(*) FROM entries";
            var count = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);

            return new IndexDbValidationResult(true, count, revision, schemaVer, null);
        }
        catch (Exception ex)
        {
            return new IndexDbValidationResult(false, 0, null, null, ex.Message);
        }
    }

    public static async Task<IndexDbValidationResult> ImportDatabaseFileAsync(
        string sourceDbPath,
        string programDir,
        bool copyToProgramDir,
        string? settingsPath = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var fullSource = Path.GetFullPath(sourceDbPath.Trim());
            var validation = ValidateDatabase(fullSource);
            if (!validation.IsValid)
                throw new InvalidDataException(validation.ErrorMessage ?? IndexCoreText.Import_Error_DbInvalid);

            if (!copyToProgramDir)
            {
                IndexerCoreSettings.SaveCustomDbPath(fullSource, settingsPath);
                return validation;
            }

            var targetPath = DefaultDbPath(programDir);
            var targetDir = Path.GetDirectoryName(targetPath)!;
            Directory.CreateDirectory(targetDir);

            if (!string.Equals(fullSource, targetPath, StringComparison.OrdinalIgnoreCase))
            {
                var tmpPath = Path.Combine(targetDir, $"index.db.{Guid.NewGuid():N}.tmp");
                try
                {
                    // A3-01: 使用 SQLite Backup API 从只读源连接生成完整一致副本，保留 -wal 中已提交但未 checkpoint 的数据。
                    CopyDatabaseWithSqliteBackup(fullSource, tmpPath, validation.EntryCount, ct);
                    ct.ThrowIfCancellationRequested();
                    ReplaceDatabaseFile(tmpPath, targetPath);
                }
                catch
                {
                    TryDeleteFile(tmpPath);
                    throw;
                }
            }

            // A3-08: 数据库已成功落盘后，自定义路径清理只是 best-effort，失败不得把成功导入误报为失败。
            TrySaveCustomDbPath("", settingsPath);
            return validation;
        }, ct).ConfigureAwait(false);
    }

    private static void TrySaveCustomDbPath(string dbPath, string? settingsPath)
    {
        try
        {
            IndexerCoreSettings.SaveCustomDbPath(dbPath, settingsPath);
        }
        catch (Exception ex)
        {
            IndexCoreDiagnostics.Log("IndexImporter", $"SaveCustomDbPath failed: {ex.Message}");
        }
    }

    /// <summary>
    /// 从只读源连接通过 SQLite Online Backup API 生成目标库，并校验副本结构、EntryCount 与完整性。
    /// 源库处于 WAL 模式时，Backup API 会读取 -wal 中已提交的数据，避免直接复制主文件造成静默丢数据。
    /// </summary>
    internal static void CopyDatabaseWithSqliteBackup(string sourceDbPath, string destDbPath, long expectedEntryCount, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        TryDeleteFile(destDbPath);
        try
        {
            using (var src = SqlitePrimitives.NewConnection(sourceDbPath, SqliteOpenMode.ReadOnly))
            using (var dst = SqlitePrimitives.NewConnection(destDbPath, SqliteOpenMode.ReadWriteCreate))
            {
                ct.ThrowIfCancellationRequested();
                src.BackupDatabase(dst);
                ct.ThrowIfCancellationRequested();

                // 统一副本日志模式，避免 WAL 源库让副本头部仍带 WAL 标记而留下隐式 sidecar 依赖。
                using var journalCmd = dst.CreateCommand();
                journalCmd.CommandText = "PRAGMA journal_mode=DELETE";
                journalCmd.ExecuteScalar();
            }

            ct.ThrowIfCancellationRequested();
            ClearReadOnlyAttribute(destDbPath);

            var copyCheck = ValidateDatabase(destDbPath);
            if (!copyCheck.IsValid)
                throw new InvalidDataException(copyCheck.ErrorMessage ?? IndexCoreText.Import_Error_DbInvalid);
            if (copyCheck.EntryCount != expectedEntryCount)
            {
                throw new InvalidDataException(
                    IndexCoreText.Format(nameof(IndexCoreText.Import_Error_DbCopyMismatchFormat), expectedEntryCount, copyCheck.EntryCount));
            }

            var integrityError = CheckDatabaseIntegrity(destDbPath);
            if (integrityError is not null)
            {
                throw new InvalidDataException(
                    IndexCoreText.Format(nameof(IndexCoreText.Import_Error_DbIntegrityFormat), integrityError));
            }
        }
        catch
        {
            TryDeleteFile(destDbPath);
            throw;
        }
    }

    private static string? CheckDatabaseIntegrity(string dbPath)
    {
        try
        {
            using var conn = SqlitePrimitives.NewConnection(dbPath, SqliteOpenMode.ReadOnly);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA quick_check";
            var result = cmd.ExecuteScalar() as string;
            return string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase) ? null : (result ?? "unknown");
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    public static async Task<IndexImportResult> ImportJsonAsync(
        string sourceFilePath,
        string targetDbPath,
        IndexImportOptions options,
        string? currentExternalDbPath = null,
        IProgress<IndexImportProgress>? progress = null,
        CancellationToken ct = default)
    {
        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            var fullSource = Path.GetFullPath(sourceFilePath.Trim());
            if (!File.Exists(fullSource))
                throw new FileNotFoundException(IndexCoreText.Import_Error_FileNotFound, fullSource);

            var fullTarget = Path.GetFullPath(targetDbPath.Trim());
            var targetDir = Path.GetDirectoryName(fullTarget)!;
            Directory.CreateDirectory(targetDir);

            var package = LoadPackageDescriptors(fullSource, ct);
            var effectiveMode = options.Mode;
            if (effectiveMode == IndexImportMode.Incremental &&
                !File.Exists(fullTarget) &&
                string.IsNullOrWhiteSpace(currentExternalDbPath))
            {
                // No base DB exists yet; build cleanly via atomic temp file so cancellation never leaves a broken DB.
                effectiveMode = IndexImportMode.FullReplace;
            }

            if (effectiveMode == IndexImportMode.FullReplace)
                return ExecuteFullReplace(package, fullTarget, options.MergeSources, progress, ct);

            return ExecuteIncremental(package, fullTarget, options, currentExternalDbPath, progress, ct);
        }, ct).ConfigureAwait(false);
    }


    internal static async Task<IndexImportResult> ImportDatabaseFileToTargetAsync(
        string sourceDbPath,
        string targetDbPath,
        CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDbPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetDbPath);
        var fullSource = Path.GetFullPath(sourceDbPath);
        var fullTarget = Path.GetFullPath(targetDbPath);
        var check = ValidateDatabase(fullSource);
        if (!check.IsValid)
            throw new InvalidDataException(check.ErrorMessage ?? IndexCoreText.Import_Error_DbInvalid);

        return await Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            if (string.Equals(fullSource, fullTarget, StringComparison.OrdinalIgnoreCase))
            {
                return new IndexImportResult(fullTarget, check.EntryCount, check.EntryCount, 0, check.Revision, WasIncremental: false);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(fullTarget)!);
            var tmpPath = Path.Combine(Path.GetDirectoryName(fullTarget)!, $"index-{Guid.NewGuid():N}.tmp");
            try
            {
                CopyDatabaseWithSqliteBackup(fullSource, tmpPath, check.EntryCount, ct);
                ct.ThrowIfCancellationRequested();
                ReplaceDatabaseFile(tmpPath, fullTarget);
            }
            catch
            {
                TryDeleteFile(tmpPath);
                throw;
            }

            return new IndexImportResult(fullTarget, check.EntryCount, check.EntryCount, 0, check.Revision, WasIncremental: false);
        }, ct).ConfigureAwait(false);
    }

    public static async Task<IndexImportResult> DownloadAndApplyUpdateAsync(
        string updateUrl,
        string programDir,
        string? currentDbPath,
        IndexImportMode mode,
        bool mergeSources = true,
        string? settingsPath = null,
        IProgress<IndexImportProgress>? progress = null,
        CancellationToken ct = default,
        HttpMessageHandler? httpHandler = null,
        bool verifyBaseRevision = true,
        bool allowInsecureHttp = false,
        bool allowUnverifiedDb = false,
        string? targetDbPathOverride = null,
        string? targetBaseDirOverride = null)
    {
        if (!ExternalLinkOpener.TryCreateSafeHttpUri(updateUrl, out var rootUri) || rootUri is null)
            throw new InvalidDataException(IndexCoreText.Import_Error_UpdateUrlInvalid);

        if (!allowInsecureHttp && !string.Equals(rootUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(IndexCoreText.Import_Error_InsecureHttpRejected);

        var baseDir = string.IsNullOrWhiteSpace(targetBaseDirOverride)
            ? (string.IsNullOrWhiteSpace(programDir) ? AppContext.BaseDirectory : Path.GetFullPath(programDir))
            : Path.GetFullPath(targetBaseDirOverride);
        var tempDir = CreateWritableUpdateTempDir(baseDir);

        var ownsHandler = httpHandler is null;
        var handler = httpHandler ?? new SocketsHttpHandler
        {
            AutomaticDecompression = DecompressionMethods.None,
            AllowAutoRedirect = false,
        };
        using var http = new HttpClient(handler, disposeHandler: ownsHandler)
        {
            Timeout = TimeSpan.FromSeconds(120),
        };

        try
        {
            ct.ThrowIfCancellationRequested();
            progress?.Report(new IndexImportProgress("download", 0, null, IndexCoreText.Import_Stage_Downloading));

            var targetDbPath = string.IsNullOrWhiteSpace(targetDbPathOverride) ? DefaultDbPath(baseDir) : Path.GetFullPath(targetDbPathOverride);
            var externalSeed = !string.IsNullOrWhiteSpace(currentDbPath) &&
                               !string.Equals(Path.GetFullPath(currentDbPath), Path.GetFullPath(targetDbPath), StringComparison.OrdinalIgnoreCase)
                ? currentDbPath
                : null;

            var urlFileName = Path.GetFileName(rootUri.AbsolutePath);
            if (urlFileName.EndsWith(".db", StringComparison.OrdinalIgnoreCase))
            {
                var downloadedDb = Path.Combine(tempDir, "downloaded.db");
                await DownloadFileAsync(http, rootUri, downloadedDb, allowInsecureHttp, ct).ConfigureAwait(false);

                var expectedSha = await TryDownloadSha256SidecarAsync(http, rootUri, allowInsecureHttp, ct).ConfigureAwait(false);
                if (expectedSha is not null)
                {
                    VerifyFileBytesAndSha256(downloadedDb, expectedBytes: null, expectedSha, ct);
                }
                else if (!allowUnverifiedDb)
                {
                    throw new InvalidDataException(IndexCoreText.Import_Error_UnverifiedDbRejected);
                }

                var imported = await ImportDatabaseFileToTargetAsync(downloadedDb, targetDbPath, ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(targetDbPathOverride))
                    TrySaveCustomDbPath("", settingsPath);
                return imported;
            }

            if (string.Equals(urlFileName, "manifest.json", StringComparison.OrdinalIgnoreCase))
            {
                var localManifest = Path.Combine(tempDir, "manifest.json");
                await DownloadFileAsync(http, rootUri, localManifest, allowInsecureHttp, ct).ConfigureAwait(false);
                await DownloadManifestArtifactsAsync(http, rootUri, localManifest, tempDir, baseDir, allowInsecureHttp, ct).ConfigureAwait(false);
                var manifestRes = await ImportJsonAsync(
                    localManifest,
                    targetDbPath,
                    new IndexImportOptions(mode, mergeSources, VerifyBaseRevision: verifyBaseRevision),
                    externalSeed,
                    progress,
                    ct).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(targetDbPathOverride))
                    TrySaveCustomDbPath("", settingsPath);
                return manifestRes;
            }

            var safeLocalName = urlFileName.EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase)
                ? "patch.jsonl.gz"
                : urlFileName.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase)
                    ? "patch.jsonl"
                    : "patch.json";
            var localPatch = Path.Combine(tempDir, safeLocalName);
            await DownloadFileAsync(http, rootUri, localPatch, allowInsecureHttp, ct).ConfigureAwait(false);

            var result = await ImportJsonAsync(
                localPatch,
                targetDbPath,
                new IndexImportOptions(mode, mergeSources, VerifyBaseRevision: verifyBaseRevision),
                externalSeed,
                progress,
                ct).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(targetDbPathOverride))
                TrySaveCustomDbPath("", settingsPath);
            return result;
        }
        finally
        {
            TryDeleteDirectory(tempDir);
        }
    }

    private static async Task DownloadManifestArtifactsAsync(
        HttpClient http,
        Uri manifestUri,
        string localManifestPath,
        string tempDir,
        string baseDir,
        bool allowInsecureHttp,
        CancellationToken ct)
    {
        EnsureJsonFileSizeWithinLimit(localManifestPath, MaxManifestJsonBytes, ct);

        var relPaths = new List<string>();
        await using (var fs = File.OpenRead(localManifestPath))
        using (var doc = await JsonDocument.ParseAsync(fs, cancellationToken: ct).ConfigureAwait(false))
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(IndexCoreText.Import_Error_ManifestInvalid);

            var schema = ReadOptionalString(root, "schema");
            var schemaVer = ReadOptionalInt(root, "schema_version");
            if (!string.Equals(schema, ExpectedManifestSchema, StringComparison.Ordinal) ||
                schemaVer != ExpectedSchemaVersion)
            {
                throw new InvalidDataException(
                    IndexCoreText.Format(
                        nameof(IndexCoreText.Import_Error_SchemaMismatchFormat),
                        $"{schema ?? "?"} v{schemaVer?.ToString(CultureInfo.InvariantCulture) ?? "?"}"));
            }

            if (!root.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException(IndexCoreText.Import_Error_ManifestInvalid);

            var entriesRel = ReadOptionalString(entriesEl, "path");
            if (string.IsNullOrWhiteSpace(entriesRel))
                throw new InvalidDataException(IndexCoreText.Import_Error_ManifestInvalid);
            relPaths.Add(entriesRel);

            long declaredBytes = Math.Max(0L, ReadOptionalLong(entriesEl, "bytes") ?? 0L);
            if (declaredBytes > MaxManifestTotalDownloadBytes)
            {
                throw new InvalidDataException(
                    IndexCoreText.Format(
                        nameof(IndexCoreText.Import_Error_DownloadTooLargeFormat),
                        MaxManifestTotalDownloadBytes / (1024L * 1024L)));
            }
            if (root.TryGetProperty("deltas", out var deltasEl) && deltasEl.ValueKind == JsonValueKind.Array)
            {
                var deltaCount = 0;
                foreach (var deltaEl in deltasEl.EnumerateArray())
                {
                    if (deltaEl.ValueKind != JsonValueKind.Object) continue;
                    var deltaRel = ReadOptionalString(deltaEl, "path");
                    if (string.IsNullOrWhiteSpace(deltaRel))
                        throw new InvalidDataException(IndexCoreText.Import_Error_ManifestInvalid);

                    deltaCount++;
                    if (deltaCount > MaxManifestDeltas)
                    {
                        throw new InvalidDataException(
                            IndexCoreText.Format(nameof(IndexCoreText.Import_Error_TooManyDeltasFormat), deltaCount, MaxManifestDeltas));
                    }

                    var d = Math.Max(0L, ReadOptionalLong(deltaEl, "bytes") ?? 0L);
                    if (d > MaxManifestTotalDownloadBytes - declaredBytes)
                    {
                        throw new InvalidDataException(
                            IndexCoreText.Format(
                                nameof(IndexCoreText.Import_Error_DownloadTooLargeFormat),
                                MaxManifestTotalDownloadBytes / (1024L * 1024L)));
                    }
                    declaredBytes += d;

                    relPaths.Add(deltaRel);
                }
            }
        }

        // 保留本地 manifest.json 自身，任何 manifest 条目都不得覆盖它或彼此重复。
        // 先对全部目标路径做一次性预校验（越界/冲突/协议），确认无误后才开始下载任何子文件。
        var reservedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            Path.GetFullPath(localManifestPath),
        };
        var plannedDownloads = new List<(Uri ChildUri, string LocalChild)>(relPaths.Count);
        foreach (var relPath in relPaths)
        {
            var localChild = ResolveConfinedManifestChild(tempDir, relPath);
            if (!reservedTargets.Add(localChild))
            {
                throw new InvalidDataException(
                    IndexCoreText.Format(nameof(IndexCoreText.Import_Error_ManifestPathConflictFormat), relPath));
            }

            var normalizedRel = relPath.Trim().Replace('\\', '/');
            if (!Uri.TryCreate(manifestUri, normalizedRel, out var childUri) ||
                !ExternalLinkOpener.TryCreateSafeHttpUri(childUri.AbsoluteUri, out _))
            {
                throw new InvalidDataException(IndexCoreText.Import_Error_UnsafePath);
            }
            if (!allowInsecureHttp && !string.Equals(childUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(IndexCoreText.Import_Error_InsecureHttpRejected);
            }

            plannedDownloads.Add((childUri, localChild));
        }

        long totalDownloadedBytes = 0;
        foreach (var (childUri, localChild) in plannedDownloads)
        {
            // A3-06: 子目录创建统一走 DownloadPathPolicy（边界 + 祖先/目标 reparse point 校验 + 写探测）。
            var childDir = Path.GetDirectoryName(localChild);
            if (!string.IsNullOrWhiteSpace(childDir))
            {
                var dirCheck = DownloadPathPolicy.EnsureWritableDirectory(childDir, baseDir);
                if (!dirCheck.Ok)
                    throw new InvalidDataException(dirCheck.ErrorMessage ?? IndexCoreText.Import_Error_UnsafePath);
            }

            totalDownloadedBytes += await DownloadFileAsync(http, childUri, localChild, allowInsecureHttp, ct).ConfigureAwait(false);
            if (totalDownloadedBytes > MaxManifestTotalDownloadBytes)
            {
                throw new InvalidDataException(
                    IndexCoreText.Format(
                        nameof(IndexCoreText.Import_Error_DownloadTooLargeFormat),
                        MaxManifestTotalDownloadBytes / (1024L * 1024L)));
            }
        }
    }

    internal const long MaxUpdateDownloadBytes = 512L * 1024L * 1024L;

    internal static string CreateWritableUpdateTempDir(string baseDir)
    {
        var preferredRoot = Path.Combine(IndexerCoreSettings.GetDataDirectory(baseDir), "tmp");
        if (TryPrepareUpdateTempDir(preferredRoot, baseDir, out var created))
            return created;

        throw new InvalidDataException(IndexCoreText.Format(nameof(IndexCoreText.Import_Error_TempDirUnwritableFormat), preferredRoot));
    }

    private static bool TryPrepareUpdateTempDir(string root, string baseDir, out string sessionDir)
    {
        sessionDir = "";
        try
        {
            var rootCheck = DownloadPathPolicy.EnsureWritableDirectory(root, baseDir);
            if (!rootCheck.Ok)
            {
                IndexCoreDiagnostics.Log("IndexImporter", $"Update temp root rejected: {rootCheck.ErrorMessage}");
                return false;
            }

            var candidate = Path.Combine(rootCheck.NormalizedPath, $"index-update-{Guid.NewGuid():N}");
            var sessionCheck = DownloadPathPolicy.EnsureWritableDirectory(candidate, baseDir);
            if (!sessionCheck.Ok)
            {
                IndexCoreDiagnostics.Log("IndexImporter", $"Update temp session directory rejected: {sessionCheck.ErrorMessage}");
                return false;
            }

            sessionDir = sessionCheck.NormalizedPath;
            return true;
        }
        catch
        {
            TryDeleteDirectory(sessionDir);
            sessionDir = "";
            return false;
        }
    }

    private static async Task<string?> TryDownloadSha256SidecarAsync(
        HttpClient http,
        Uri dbUri,
        bool allowInsecureHttp,
        CancellationToken ct)
    {
        var sidecarUri = new UriBuilder(dbUri) { Path = dbUri.AbsolutePath + ".sha256" }.Uri;
        try
        {
            using var response = await GetWithBoundedRedirectAsync(http, sidecarUri, allowInsecureHttp, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                return null;

            if (!allowInsecureHttp &&
                response.RequestMessage?.RequestUri is { } finalUri &&
                !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(IndexCoreText.Import_Error_InsecureHttpRejected);
            }

            const int maxSidecarBytes = 4096;
            if (response.Content.Headers.ContentLength is { } cl && cl > maxSidecarBytes)
                throw new InvalidDataException(IndexCoreText.Import_Error_UnverifiedDbRejected);

            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var ms = new MemoryStream();
            var buf = new byte[1024];
            int n;
            while ((n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false)) > 0)
            {
                if (ms.Length + n > maxSidecarBytes)
                    throw new InvalidDataException(IndexCoreText.Import_Error_UnverifiedDbRejected);
                ms.Write(buf, 0, n);
            }

            var text = Encoding.UTF8.GetString(ms.ToArray());
            return TryExtractSha256Hex(text) ?? throw new InvalidDataException(IndexCoreText.Import_Error_UnverifiedDbRejected);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (HttpRequestException)
        {
            return null;
        }
    }

    internal static string? TryExtractSha256Hex(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        foreach (var rawLine in text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = rawLine.Trim();
            if (trimmed.Length == 0 || trimmed.StartsWith('#')) continue;
            var token = trimmed.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            if (token is null || token.Length != 64) continue;
            var allHex = true;
            foreach (var ch in token)
            {
                if (!Uri.IsHexDigit(ch))
                {
                    allHex = false;
                    break;
                }
            }
            if (allHex)
                return token.ToLowerInvariant();
        }
        return null;
    }

    internal const int MaxUpdateRedirects = 5;

    private static bool IsRedirectStatusCode(HttpStatusCode statusCode)
        => (int)statusCode is 301 or 302 or 303 or 307 or 308;

    private static async Task<HttpResponseMessage> GetWithBoundedRedirectAsync(
        HttpClient http,
        Uri initialUri,
        bool allowInsecureHttp,
        CancellationToken ct,
        int maxRedirects = MaxUpdateRedirects)
    {
        var currentUri = initialUri;
        for (var hop = 0; ; hop++)
        {
            if (!ExternalLinkOpener.TryCreateSafeHttpUri(currentUri.AbsoluteUri, out _))
                throw new InvalidDataException(IndexCoreText.Import_Error_UpdateUrlInvalid);

            if (!allowInsecureHttp && !string.Equals(currentUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(IndexCoreText.Import_Error_InsecureHttpRejected);

            var response = await http.GetAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!IsRedirectStatusCode(response.StatusCode))
                return response;

            var location = response.Headers.Location;
            response.Dispose();

            if (hop >= maxRedirects)
                throw new InvalidDataException($"Too many redirects (>{maxRedirects}) while downloading update.");

            if (location is null || !Uri.TryCreate(currentUri, location, out var nextUri))
                throw new InvalidDataException(IndexCoreText.Import_Error_UpdateUrlInvalid);

            if (!ExternalLinkOpener.TryCreateSafeHttpUri(nextUri.AbsoluteUri, out _))
                throw new InvalidDataException(IndexCoreText.Import_Error_UpdateUrlInvalid);

            if (!allowInsecureHttp && !string.Equals(nextUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException(IndexCoreText.Import_Error_InsecureHttpRejected);

            currentUri = nextUri;
        }
    }

    private static async Task<long> DownloadFileAsync(HttpClient http, Uri uri, string destinationPath, bool allowInsecureHttp, CancellationToken ct)
    {
        // 写入前确认目标文件不是目录或符号链接/重解析点，防越界覆写。
        var destCheck = DownloadPathPolicy.EnsurePartPathSafeForWrite(destinationPath);
        if (!destCheck.Ok)
            throw new InvalidDataException(destCheck.ErrorMessage ?? IndexCoreText.Import_Error_UnsafePath);

        using var response = await GetWithBoundedRedirectAsync(http, uri, allowInsecureHttp, ct).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (!allowInsecureHttp &&
            response.RequestMessage?.RequestUri is { } finalUri &&
            !string.Equals(finalUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(IndexCoreText.Import_Error_InsecureHttpRejected);
        }
        const int maxMb = (int)(MaxUpdateDownloadBytes / (1024L * 1024L));
        if (response.Content.Headers.ContentLength is { } contentLength && contentLength > MaxUpdateDownloadBytes)
            throw new InvalidDataException(IndexCoreText.Format(nameof(IndexCoreText.Import_Error_DownloadTooLargeFormat), maxMb));

        await using var src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var dst = File.Create(destinationPath);
        var buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(65536);
        long totalRead = 0;
        try
        {
            while (true)
            {
                var read = await src.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0) break;
                totalRead += read;
                if (totalRead > MaxUpdateDownloadBytes)
                    throw new InvalidDataException(IndexCoreText.Format(nameof(IndexCoreText.Import_Error_DownloadTooLargeFormat), maxMb));
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
        }
        return totalRead;
    }

    private static void EnsureJsonStreamSizeWithinLimit(FileStream fs, long maxBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (fs.Length > maxBytes)
        {
            throw new InvalidDataException(
                IndexCoreText.Format(nameof(IndexCoreText.Import_Error_JsonTooLargeFormat), fs.Length, maxBytes / (1024L * 1024L)));
        }
    }

    private static void EnsureJsonFileSizeWithinLimit(string path, long maxBytes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        EnsureJsonStreamSizeWithinLimit(fs, maxBytes, ct);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Best-effort cleanup of temp directory.
        }
    }

    private static IndexImportResult ExecuteFullReplace(
        ImportPackage package,
        string targetDbPath,
        bool mergeSources,
        IProgress<IndexImportProgress>? progress,
        CancellationToken ct)
    {
        var targetDir = Path.GetDirectoryName(targetDbPath)!;
        var tmpPath = Path.Combine(targetDir, $"index.db.{Guid.NewGuid():N}.tmp");
        try
        {
            long upserted = 0;
            long deleted = 0;
            long totalCount;
            string? finalRevision;
            string? computedManifestSha = null;

            using (var conn = SqlitePrimitives.NewConnection(tmpPath, SqliteOpenMode.ReadWriteCreate))
            {
                ExecuteNonQuery(conn, "PRAGMA page_size=4096");
                ExecuteNonQuery(conn, "PRAGMA journal_mode=OFF");
                ExecuteNonQuery(conn, "PRAGMA synchronous=OFF");
                ExecuteNonQuery(conn, "PRAGMA temp_store=MEMORY");

                CreateSchema(conn);

                using (var tx = conn.BeginTransaction())
                {
                    var writers = new SqliteStatementWriters(conn, tx);
                    try
                    {
                        foreach (var chunk in package.Inputs)
                        {
                            var (u, d, chunkSha) = ProcessJsonInputStream(
                                chunk,
                                writers,
                                incremental: false,
                                mergeSources,
                                progress,
                                upserted + deleted,
                                package.ExpectedEntryCount,
                                ct);
                            upserted += u;
                            deleted += d;
                            if (chunkSha is not null) computedManifestSha = chunkSha;
                        }
                    }
                    finally
                    {
                        writers.Dispose();
                    }

                    var manifestSha = package.ManifestSha256 ?? computedManifestSha;
                    finalRevision = package.TargetRevision ?? manifestSha;
                    totalCount = WriteMetadata(
                        conn,
                        tx,
                        manifestSha,
                        package.GeneratedAt,
                        finalRevision);
                    tx.Commit();
                }

                CreateIndexes(conn);
                ExecuteNonQuery(conn, "PRAGMA user_version=1");
                ExecuteNonQuery(conn, "PRAGMA journal_mode=DELETE");
            }

            ct.ThrowIfCancellationRequested();
            progress?.Report(new IndexImportProgress("swap", totalCount, totalCount, IndexCoreText.Import_Stage_Finalizing));
            ReplaceDatabaseFile(tmpPath, targetDbPath);

            return new IndexImportResult(
                targetDbPath,
                totalCount,
                upserted,
                deleted,
                finalRevision,
                WasIncremental: false);
        }
        catch
        {
            TryDeleteFile(tmpPath);
            throw;
        }
    }

    private static IndexImportResult ExecuteIncremental(
        ImportPackage package,
        string targetDbPath,
        IndexImportOptions options,
        string? currentExternalDbPath,
        IProgress<IndexImportProgress>? progress,
        CancellationToken ct)
    {
        var externalFull = string.IsNullOrWhiteSpace(currentExternalDbPath)
            ? null
            : Path.GetFullPath(currentExternalDbPath.Trim());
        var copyFromExternal = externalFull is not null &&
                               !string.Equals(externalFull, targetDbPath, StringComparison.OrdinalIgnoreCase) &&
                               File.Exists(externalFull);

        var targetDir = Path.GetDirectoryName(targetDbPath)!;
        var workingDbPath = copyFromExternal
            ? Path.Combine(targetDir, $"index.db.{Guid.NewGuid():N}.tmp")
            : targetDbPath;

        if (copyFromExternal)
        {
            var extCheck = ValidateDatabase(externalFull!);
            if (!extCheck.IsValid)
                throw new InvalidDataException(extCheck.ErrorMessage ?? IndexCoreText.Import_Error_DbInvalid);
            // A3-01: 外部种子库可能带未 checkpoint 的 -wal，必须用 Backup API 复制完整一致副本。
            CopyDatabaseWithSqliteBackup(externalFull!, workingDbPath, extCheck.EntryCount, ct);
        }
        else
        {
            var existingCheck = ValidateDatabase(targetDbPath);
            if (!existingCheck.IsValid)
                throw new InvalidDataException(existingCheck.ErrorMessage ?? IndexCoreText.Import_Error_DbInvalid);
        }

        try
        {
            long upserted = 0;
            long deleted = 0;
            long totalCount;
            string? finalRevision;
            string? computedManifestSha = null;

            // Clear pools so existing read-only handles don't hold locks during transactional update.
            SqliteConnection.ClearAllPools();

            // Incremental 保持 3 s 快速失败语义（共享原语默认 15 s）；busy_timeout 与 foreign_keys 由原语统一设置。
            using (var conn = SqlitePrimitives.NewConnection(workingDbPath, SqliteOpenMode.ReadWrite, busyTimeoutMs: 3000))
            {
                if (options.VerifyBaseRevision && !string.IsNullOrWhiteSpace(package.BaseRevision))
                {
                    var currentRev = ReadMetaValue(conn, "revision");
                    if (!string.Equals(currentRev, package.BaseRevision, StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException(
                            IndexCoreText.Format(
                                nameof(IndexCoreText.Import_Error_RevisionMismatchFormat),
                                package.BaseRevision,
                                currentRev ?? "(none)"));
                    }
                }

                using var tx = conn.BeginTransaction();
                var writers = new SqliteStatementWriters(conn, tx);
                try
                {
                    foreach (var chunk in package.Inputs)
                    {
                        var (u, d, chunkSha) = ProcessJsonInputStream(
                            chunk,
                            writers,
                            incremental: true,
                            options.MergeSources,
                            progress,
                            upserted + deleted,
                            package.ExpectedEntryCount,
                            ct);
                        upserted += u;
                        deleted += d;
                        if (chunkSha is not null) computedManifestSha = chunkSha;
                    }
                }
                finally
                {
                    writers.Dispose();
                }

                finalRevision = package.TargetRevision ?? package.ManifestSha256 ?? computedManifestSha ?? ReadMetaValue(conn, "revision", tx);
                totalCount = WriteMetadata(
                    conn,
                    tx,
                    package.ManifestSha256 ?? computedManifestSha ?? ReadMetaValue(conn, "manifest_sha256", tx),
                    package.GeneratedAt,
                    finalRevision);

                ct.ThrowIfCancellationRequested();
                tx.Commit();
            }

            if (copyFromExternal)
            {
                ReplaceDatabaseFile(workingDbPath, targetDbPath);
            }

            return new IndexImportResult(
                targetDbPath,
                totalCount,
                upserted,
                deleted,
                finalRevision,
                WasIncremental: true);
        }
        catch
        {
            if (copyFromExternal)
                TryDeleteFile(workingDbPath);
            throw;
        }
    }

    private sealed record InputSourceDescriptor(
        string Path,
        bool IsGzip,
        bool IsJsonl,
        string? BaseRevision = null,
        string? TargetRevision = null,
        bool ComputeSha256 = false);

    private sealed record ImportPackage(
        IReadOnlyList<InputSourceDescriptor> Inputs,
        string? ManifestSha256,
        string? GeneratedAt,
        string? BaseRevision,
        string? TargetRevision,
        long? ExpectedEntryCount);

    private static ImportPackage LoadPackageDescriptors(string fullSourcePath, CancellationToken ct)
    {
        var fileName = Path.GetFileName(fullSourcePath);
        if (string.Equals(fileName, "manifest.json", StringComparison.OrdinalIgnoreCase))
            return LoadManifestPackage(fullSourcePath, ct);

        if (fullSourcePath.EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase))
        {
            return new ImportPackage(
                [new InputSourceDescriptor(fullSourcePath, IsGzip: true, IsJsonl: true, ComputeSha256: true)],
                null,
                null,
                null,
                null,
                null);
        }

        if (fullSourcePath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase))
        {
            return new ImportPackage(
                [new InputSourceDescriptor(fullSourcePath, IsGzip: false, IsJsonl: true, ComputeSha256: true)],
                null,
                null,
                null,
                null,
                null);
        }

        if (fullSourcePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
        {
            // A3-10: 先校验普通 .json 大小上限，避免超大文件在 JsonDocument.Parse 时 OOM。
            EnsureJsonFileSizeWithinLimit(fullSourcePath, MaxJsonFileBytes, ct);

            // 仅流式扫描顶层信封元数据（不建完整 DOM、不预读哈希；SHA-256 在导入单遍读取时计算）。
            var (baseRev, targetRev, generatedAt) = PeekJsonEnvelopeMetadata(fullSourcePath, ct);

            return new ImportPackage(
                [new InputSourceDescriptor(fullSourcePath, IsGzip: false, IsJsonl: false, BaseRevision: baseRev, TargetRevision: targetRev, ComputeSha256: true)],
                null,
                generatedAt,
                baseRev,
                targetRev,
                null);
        }

        throw new InvalidDataException(IndexCoreText.Import_Error_UnsupportedFormat);
    }

    private static (string? BaseRevision, string? TargetRevision, string? GeneratedAt) PeekJsonEnvelopeMetadata(
        string path, CancellationToken ct)
    {
        using var fs = File.OpenRead(path);
        var buffer = new byte[16 * 1024];
        var buffered = 0;
        var bomChecked = false;
        var state = new JsonReaderState();
        string? baseRev = null;
        string? targetRevision = null;
        string? revision = null;
        string? generatedAt = null;
        string? pendingName = null;

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (buffered == buffer.Length)
                Array.Resize(ref buffer, checked(buffer.Length * 2));
            var read = fs.Read(buffer, buffered, buffer.Length - buffered);
            var isFinalBlock = read == 0;
            var total = buffered + read;
            if (total == 0) break;

            if (!bomChecked)
            {
                // JsonDocument.Parse(Stream) 会跳过 UTF-8 BOM；流式 Utf8JsonReader 不会，这里对齐旧行为。
                if (total < 3 && !isFinalBlock)
                {
                    buffered = total;
                    continue;
                }
                if (total >= 3 && buffer[0] == 0xEF && buffer[1] == 0xBB && buffer[2] == 0xBF)
                {
                    Buffer.BlockCopy(buffer, 3, buffer, 0, total - 3);
                    total -= 3;
                }
                bomChecked = true;
                if (total == 0)
                {
                    if (isFinalBlock) break;
                    buffered = 0;
                    continue;
                }
            }

            var reader = new Utf8JsonReader(buffer.AsSpan(0, total), isFinalBlock, state);
            while (reader.Read())
            {
                if (reader.CurrentDepth != 1)
                {
                    pendingName = null;
                    continue;
                }

                if (reader.TokenType == JsonTokenType.PropertyName)
                {
                    pendingName = reader.GetString();
                }
                else if (reader.TokenType == JsonTokenType.String)
                {
                    var value = reader.GetString();
                    switch (pendingName)
                    {
                        case "base_revision": baseRev = value; break;
                        case "target_revision": targetRevision = value; break;
                        case "revision": revision = value; break;
                        case "generated_at": generatedAt = value; break;
                    }
                    pendingName = null;
                }
                else
                {
                    pendingName = null;
                }
            }

            state = reader.CurrentState;
            var consumed = (int)reader.BytesConsumed;
            buffered = total - consumed;
            if (buffered > 0)
                Buffer.BlockCopy(buffer, consumed, buffer, 0, buffered);
            if (isFinalBlock)
                break;
        }

        return (baseRev, targetRevision ?? revision, generatedAt);
    }

    private static ImportPackage LoadManifestPackage(string manifestPath, CancellationToken ct)
    {
        var manifestDir = Path.GetDirectoryName(manifestPath)!;
        // A3-10: manifest 解析前校验大小上限，防超大 JSON 触发 OOM。
        EnsureJsonFileSizeWithinLimit(manifestPath, MaxManifestJsonBytes, ct);
        using var fs = File.OpenRead(manifestPath);
        using var doc = JsonDocument.Parse(fs);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(IndexCoreText.Import_Error_ManifestInvalid);

        var schema = ReadOptionalString(root, "schema");
        var schemaVer = ReadOptionalInt(root, "schema_version");
        if (!string.Equals(schema, ExpectedManifestSchema, StringComparison.Ordinal) ||
            schemaVer != ExpectedSchemaVersion)
        {
            throw new InvalidDataException(
                IndexCoreText.Format(
                    nameof(IndexCoreText.Import_Error_SchemaMismatchFormat),
                    $"{schema ?? "?"} v{schemaVer?.ToString(CultureInfo.InvariantCulture) ?? "?"}"));
        }

        if (!root.TryGetProperty("entries", out var entriesEl) || entriesEl.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException(IndexCoreText.Import_Error_ManifestInvalid);

        var relEntriesPath = ReadOptionalString(entriesEl, "path");
        if (string.IsNullOrWhiteSpace(relEntriesPath))
            throw new InvalidDataException(IndexCoreText.Import_Error_ManifestInvalid);

        var fullEntriesPath = ResolveConfinedManifestChild(manifestDir, relEntriesPath);
        if (string.Equals(fullEntriesPath, Path.GetFullPath(manifestPath), StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                IndexCoreText.Format(nameof(IndexCoreText.Import_Error_ManifestPathConflictFormat), relEntriesPath));
        }

        var expectedBytes = ReadOptionalLong(entriesEl, "bytes");
        var expectedSha = ReadOptionalString(entriesEl, "sha256");

        // A3-09: 先校验 deltas 数量、目标路径冲突与声明总字节数，再逐个校验文件，超限直接拒绝。
        var deltaSpecs = new List<(string FullPath, string RelPath, long? Bytes, string? Sha, string Compression, string? Format)>();
        // R2 P3-4：delta 同样不得指向 manifest 自身（与 entries 路径同级拦截）
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { fullEntriesPath, Path.GetFullPath(manifestPath) };
        long declaredTotalBytes = Math.Max(0L, expectedBytes ?? 0L);
        if (declaredTotalBytes > MaxManifestTotalDownloadBytes)
        {
            throw new InvalidDataException(
                IndexCoreText.Format(
                    nameof(IndexCoreText.Import_Error_DownloadTooLargeFormat),
                    MaxManifestTotalDownloadBytes / (1024L * 1024L)));
        }

        if (root.TryGetProperty("deltas", out var deltasEl) && deltasEl.ValueKind == JsonValueKind.Array)
        {
            var deltaCount = 0;
            foreach (var deltaEl in deltasEl.EnumerateArray())
            {
                if (deltaEl.ValueKind != JsonValueKind.Object) continue;
                var dRel = ReadOptionalString(deltaEl, "path");
                if (string.IsNullOrWhiteSpace(dRel))
                    throw new InvalidDataException(IndexCoreText.Import_Error_ManifestInvalid);

                deltaCount++;
                if (deltaCount > MaxManifestDeltas)
                {
                    throw new InvalidDataException(
                        IndexCoreText.Format(nameof(IndexCoreText.Import_Error_TooManyDeltasFormat), deltaCount, MaxManifestDeltas));
                }

                var dFull = ResolveConfinedManifestChild(manifestDir, dRel);
                if (!seenPaths.Add(dFull))
                {
                    throw new InvalidDataException(
                        IndexCoreText.Format(nameof(IndexCoreText.Import_Error_ManifestPathConflictFormat), dRel));
                }

                var dBytes = ReadOptionalLong(deltaEl, "bytes");
                var d = Math.Max(0L, dBytes ?? 0L);
                if (d > MaxManifestTotalDownloadBytes - declaredTotalBytes)
                {
                    throw new InvalidDataException(
                        IndexCoreText.Format(
                            nameof(IndexCoreText.Import_Error_DownloadTooLargeFormat),
                            MaxManifestTotalDownloadBytes / (1024L * 1024L)));
                }
                declaredTotalBytes += d;

                deltaSpecs.Add((
                    dFull,
                    dRel,
                    dBytes,
                    ReadOptionalString(deltaEl, "sha256"),
                    ReadOptionalString(deltaEl, "compression") ?? "",
                    ReadOptionalString(deltaEl, "format")));
            }
        }

        VerifyFileBytesAndSha256(fullEntriesPath, expectedBytes, expectedSha, ct);

        var compression = ReadOptionalString(entriesEl, "compression") ?? "";
        var isGzip = string.Equals(compression, "gzip", StringComparison.OrdinalIgnoreCase) ||
                     fullEntriesPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);

        var inputs = new List<InputSourceDescriptor>
        {
            new(fullEntriesPath, isGzip, IsJsonl: true),
        };

        foreach (var delta in deltaSpecs)
        {
            VerifyFileBytesAndSha256(delta.FullPath, delta.Bytes, delta.Sha, ct);

            var dGzip = string.Equals(delta.Compression, "gzip", StringComparison.OrdinalIgnoreCase) ||
                        delta.FullPath.EndsWith(".gz", StringComparison.OrdinalIgnoreCase);
            var dJsonl = string.Equals(delta.Format, "jsonl", StringComparison.OrdinalIgnoreCase) ||
                         delta.FullPath.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) ||
                         delta.FullPath.EndsWith(".jsonl.gz", StringComparison.OrdinalIgnoreCase);
            inputs.Add(new InputSourceDescriptor(delta.FullPath, dGzip, dJsonl));
        }

        var generatedAt = ReadOptionalString(root, "generated_at");
        var revision = ReadOptionalString(root, "revision") ?? ReadOptionalString(root, "target_revision");
        var baseRevision = ReadOptionalString(root, "base_revision");
        var entryCount = ReadOptionalLong(root, "entry_count");

        return new ImportPackage(inputs, expectedSha, generatedAt, baseRevision, revision, entryCount);
    }

    internal static string ResolveConfinedManifestChild(string manifestDir, string relativePath)
    {
        var trimmed = relativePath.Trim();
        if (trimmed.Length == 0 || Path.IsPathRooted(trimmed) || trimmed.Contains(':'))
            throw new InvalidDataException(IndexCoreText.Import_Error_UnsafePath);

        var segments = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg == "..")
                throw new InvalidDataException(IndexCoreText.Import_Error_UnsafePath);
        }

        var baseDir = Path.GetFullPath(manifestDir);
        var prefix = Path.EndsInDirectorySeparator(baseDir) ? baseDir : baseDir + Path.DirectorySeparatorChar;
        var candidate = Path.GetFullPath(Path.Combine(baseDir, trimmed));
        if (!candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(IndexCoreText.Import_Error_UnsafePath);

        return candidate;
    }

    private static void VerifyFileBytesAndSha256(string path, long? expectedBytes, string? expectedSha256, CancellationToken ct)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException(IndexCoreText.Import_Error_FileNotFound, path);

        var fi = new FileInfo(path);
        if (expectedBytes.HasValue && fi.Length != expectedBytes.Value)
        {
            throw new InvalidDataException(
                IndexCoreText.Format(nameof(IndexCoreText.Import_Error_BytesMismatchFormat), expectedBytes.Value, fi.Length));
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            var actualSha = ComputeFileSha256Hex(path, ct);
            if (!string.Equals(actualSha, expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException(
                    IndexCoreText.Format(nameof(IndexCoreText.Import_Error_Sha256MismatchFormat), expectedSha256.Trim(), actualSha));
            }
        }
    }

    private static string ComputeFileSha256Hex(string path, CancellationToken ct)
    {
        using var fs = File.OpenRead(path);
        using var sha = SHA256.Create();
        var buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            int read;
            while ((read = fs.Read(buffer, 0, 65536)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                sha.TransformBlock(buffer, 0, read, null, 0);
            }
            sha.TransformFinalBlock([], 0, 0);
            return Convert.ToHexString(sha.Hash!).ToLowerInvariant();
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private sealed class Sha256TrackingStream : Stream
    {
        private readonly Stream _inner;
        private readonly IncrementalHash _hash;

        public Sha256TrackingStream(Stream inner, IncrementalHash hash)
        {
            _inner = inner;
            _hash = hash;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = _inner.Read(buffer, offset, count);
            if (read > 0) _hash.AppendData(buffer, offset, read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            var read = _inner.Read(buffer);
            if (read > 0) _hash.AppendData(buffer.Slice(0, read));
            return read;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public string FinishHex()
        {
            var buffer = ArrayPool<byte>.Shared.Rent(8192);
            try
            {
                while (Read(buffer, 0, 8192) > 0) { }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return Convert.ToHexString(_hash.GetHashAndReset()).ToLowerInvariant();
        }
    }

    private static (long Upserted, long Deleted, string? Sha256) ProcessJsonInputStream(
        InputSourceDescriptor input,
        SqliteStatementWriters writers,
        bool incremental,
        bool mergeSources,
        IProgress<IndexImportProgress>? progress,
        long initialCount,
        long? expectedTotal,
        CancellationToken ct)
    {
        using var rawStream = File.OpenRead(input.Path);
        if (!input.IsJsonl)
        {
            // A3-10: 非 JSONL 的整文件 JsonDocument.Parse 前先校验大小上限。
            EnsureJsonStreamSizeWithinLimit(rawStream, MaxJsonFileBytes, ct);
        }

        if (!input.ComputeSha256)
        {
            var plain = ProcessInputStreamCore(input, rawStream, writers, incremental, mergeSources, progress, initialCount, expectedTotal, ct);
            return (plain.Upserted, plain.Deleted, null);
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var tracking = new Sha256TrackingStream(rawStream, hash);
        var result = ProcessInputStreamCore(input, tracking, writers, incremental, mergeSources, progress, initialCount, expectedTotal, ct);
        return (result.Upserted, result.Deleted, tracking.FinishHex());
    }

    private static (long Upserted, long Deleted) ProcessInputStreamCore(
        InputSourceDescriptor input,
        Stream inputStream,
        SqliteStatementWriters writers,
        bool incremental,
        bool mergeSources,
        IProgress<IndexImportProgress>? progress,
        long initialCount,
        long? expectedTotal,
        CancellationToken ct)
    {
        long upserted = 0;
        long deleted = 0;
        long processed = initialCount;

        if (input.IsJsonl)
        {
            foreach (var line in ReadJsonlLinesBounded(inputStream, input.IsGzip))
            {
                ct.ThrowIfCancellationRequested();
                if (string.IsNullOrWhiteSpace(line)) continue;

                using var doc = JsonDocument.Parse(line);
                if (doc.RootElement.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException(IndexCoreText.Import_Error_InvalidRow);

                var (u, d) = ApplyRecord(doc.RootElement, writers, incremental, mergeSources);
                upserted += u;
                deleted += d;
                processed++;
                if ((processed & 0x3FF) == 0)
                    progress?.Report(new IndexImportProgress("import", processed, expectedTotal, null));
            }
        }
        else
        {
            using var doc = JsonDocument.Parse(inputStream);
            JsonElement items;
            if (doc.RootElement.ValueKind == JsonValueKind.Array)
            {
                items = doc.RootElement;
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                if (doc.RootElement.TryGetProperty("operations", out var opsEl) && opsEl.ValueKind == JsonValueKind.Array)
                    items = opsEl;
                else if (doc.RootElement.TryGetProperty("entries", out var entEl) && entEl.ValueKind == JsonValueKind.Array)
                    items = entEl;
                else
                    throw new InvalidDataException(IndexCoreText.Import_Error_UnsupportedFormat);
            }
            else
            {
                throw new InvalidDataException(IndexCoreText.Import_Error_UnsupportedFormat);
            }

            foreach (var el in items.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (el.ValueKind != JsonValueKind.Object)
                    throw new InvalidDataException(IndexCoreText.Import_Error_InvalidRow);

                var (u, d) = ApplyRecord(el, writers, incremental, mergeSources);
                upserted += u;
                deleted += d;
                processed++;
                if ((processed & 0x3FF) == 0)
                    progress?.Report(new IndexImportProgress("import", processed, expectedTotal, null));
            }
        }

        progress?.Report(new IndexImportProgress("import", processed, expectedTotal, null));
        return (upserted, deleted);
    }

    private static string ReadOperation(JsonElement el)
    {
        if (!el.TryGetProperty("op", out var opEl) || opEl.ValueKind != JsonValueKind.String)
            return "upsert";
        var raw = opEl.GetString();
        if (string.IsNullOrWhiteSpace(raw)) return "upsert";
        var trimmed = raw.AsSpan().Trim();
        if (trimmed.Equals("upsert", StringComparison.OrdinalIgnoreCase)) return "upsert";
        if (trimmed.Equals("delete", StringComparison.OrdinalIgnoreCase)) return "delete";
        return trimmed.ToString().ToLowerInvariant();
    }

    private static (long Upserted, long Deleted) ApplyRecord(
        JsonElement el,
        SqliteStatementWriters writers,
        bool incremental,
        bool mergeSources)
    {
        var op = ReadOperation(el);

        if (op == "delete")
        {
            var delId = ReadEntryIdForDelete(el);
            if (string.IsNullOrWhiteSpace(delId))
                throw new InvalidDataException(IndexCoreText.Import_Error_InvalidRow);

            writers.DeleteEntry(delId);
            return (0, 1);
        }

        if (op != "upsert")
            throw new InvalidDataException(IndexCoreText.Format(nameof(IndexCoreText.Import_Error_UnknownOpFormat), op));

        var bundleId = (ReadOptionalString(el, "bundle_id") ?? "").Trim();
        if (bundleId.Length == 0)
            throw new InvalidDataException(IndexCoreText.Import_Error_MissingBundleId);

        var bundleLower = bundleId.ToLowerInvariant();
        var version = (ReadOptionalString(el, "version") ?? "").Trim();
        var rawId = (ReadOptionalString(el, "id") ?? "").Trim();
        var id = rawId.Length > 0
            ? rawId
            : $"{bundleLower}@{(version.Length > 0 ? version : "unknown")}";

        var title = ReadOptionalString(el, "title") ?? "";
        var build = ReadOptionalString(el, "build") ?? "";
        var minOs = ReadOptionalString(el, "min_os") ?? "";
        var minOsNum = IosVersionCatalog.TryParseVersionNum(minOs, out var parsedMinOs) ? parsedMinOs : 0;
        var deviceMask = ReadBitmask(el, "device_family", DeviceBits);
        var archMask = ReadBitmask(el, "arch", ArchBits);
        var origin = ReadOptionalString(el, "origin") ?? "unknown";
        var size = Math.Max(0L, ReadOptionalLong(el, "size") ?? 0L);
        var sizeExact = ReadOptionalBool(el, "size_exact") ? 1 : 0;
        var icon = SanitizeIconPath(ReadOptionalString(el, "icon"));
        var category = ReadOptionalString(el, "category") ?? "";
        var subgenre = ReadOptionalString(el, "subgenre") ?? "";
        var developer = ReadOptionalString(el, "developer") ?? "";
        var distribution = ReadOptionalString(el, "distribution");
        if (string.IsNullOrWhiteSpace(distribution)) distribution = "private";
        var updatedAt = ReadOptionalString(el, "updated_at") ?? "";

        var hasSourcesProp = el.TryGetProperty("sources", out _);
        List<SourceRecord>? existingSources = null;
        if (hasSourcesProp && incremental && mergeSources)
            existingSources = writers.ReadExistingSources(id);

        writers.UpsertEntry(
            id, bundleId, bundleLower, title, version, build,
            minOs, minOsNum, deviceMask, archMask, origin, size, sizeExact, icon,
            category, subgenre, developer, distribution, updatedAt);

        // Descriptions
        var descriptions = ReadDescriptions(el);
        if (descriptions.Count > 0 || el.TryGetProperty("descriptions", out _))
        {
            writers.DeleteDescriptionsForEntry(id);
            foreach (var (lang, text) in descriptions)
                writers.InsertDescription(id, lang, text);
        }

        // Sources (strict http/https filter; optional URL-deduped merge with existing sources)
        var incomingSources = ReadSafeSources(el);
        if (hasSourcesProp || !incremental)
        {
            var merged = MergeSourceLists(existingSources, incomingSources, incremental && mergeSources);
            writers.DeleteSourcesForEntry(id);
            foreach (var src in merged)
                writers.InsertSource(id, src);
        }

        return (1, 0);
    }

    private static string? ReadEntryIdForDelete(JsonElement el)
    {
        var id = ReadOptionalString(el, "id")?.Trim();
        if (!string.IsNullOrWhiteSpace(id)) return id;

        var bundle = ReadOptionalString(el, "bundle_id")?.Trim();
        if (string.IsNullOrWhiteSpace(bundle)) return null;
        var version = (ReadOptionalString(el, "version") ?? "").Trim();
        return $"{bundle.ToLowerInvariant()}@{(version.Length > 0 ? version : "unknown")}";
    }

    internal static string SanitizeIconPath(string? rawIcon)
    {
        if (string.IsNullOrWhiteSpace(rawIcon)) return "";
        var trimmed = rawIcon.Trim();
        if (Path.IsPathRooted(trimmed) || trimmed.StartsWith('/') || trimmed.StartsWith('\\') || trimmed.Contains(':'))
            return "";
        if (trimmed.IndexOfAny(['/', '\\']) < 0)
            return trimmed == ".." ? "" : trimmed;

        var segments = trimmed.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        foreach (var seg in segments)
        {
            if (seg == "..") return "";
        }
        return string.Join('/', segments);
    }

    private static readonly List<(string Lang, string Text)> EmptyDescriptions = [];
    private static readonly List<SourceRecord> EmptySources = [];

    private static List<(string Lang, string Text)> ReadDescriptions(JsonElement el)
    {
        if (el.TryGetProperty("descriptions", out var descsEl) && descsEl.ValueKind == JsonValueKind.Object)
        {
            List<(string Lang, string Text)>? result = null;
            foreach (var prop in descsEl.EnumerateObject())
            {
                if (prop.Value.ValueKind != JsonValueKind.String) continue;
                var text = prop.Value.GetString();
                if (!string.IsNullOrWhiteSpace(prop.Name) && !string.IsNullOrWhiteSpace(text))
                    (result ??= new List<(string Lang, string Text)>()).Add((prop.Name.Trim(), text));
            }
            return result ?? EmptyDescriptions;
        }

        var single = ReadOptionalString(el, "description");
        if (string.IsNullOrWhiteSpace(single))
            return EmptyDescriptions;

        var lang = ReadOptionalString(el, "description_language");
        if (string.IsNullOrWhiteSpace(lang)) lang = "und";
        return [(lang.Trim(), single)];
    }

    private sealed record SourceRecord(
        string SourceId,
        string Url,
        string Page,
        long Size,
        string Sha256,
        string Status,
        string LastChecked);

    private static List<SourceRecord> ReadSafeSources(JsonElement el)
    {
        if (!el.TryGetProperty("sources", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return EmptySources;

        List<SourceRecord>? result = null;
        foreach (var sEl in arr.EnumerateArray())
        {
            if (sEl.ValueKind != JsonValueKind.Object) continue;
            var rawUrl = ReadOptionalString(sEl, "url");
            if (!ExternalLinkOpener.TryCreateSafeHttpUri(rawUrl, out var safeUri) || safeUri is null)
                continue;

            var rawPage = ReadOptionalString(sEl, "page");
            var safePage = ExternalLinkOpener.TryCreateSafeHttpUri(rawPage, out var pageUri) && pageUri is not null
                ? pageUri.AbsoluteUri
                : "";

            var sourceId = ReadOptionalString(sEl, "source_id") ?? "";
            var size = Math.Max(0L, ReadOptionalLong(sEl, "size") ?? 0L);
            var sha256 = (ReadOptionalString(sEl, "sha256") ?? "").Trim().ToLowerInvariant();
            var status = ReadOptionalString(sEl, "status");
            if (string.IsNullOrWhiteSpace(status)) status = "ok";
            var lastChecked = ReadOptionalString(sEl, "last_checked") ?? "";

            (result ??= new List<SourceRecord>()).Add(new SourceRecord(sourceId, safeUri.AbsoluteUri, safePage, size, sha256, status, lastChecked));
        }
        return result ?? EmptySources;
    }

    private static List<SourceRecord> MergeSourceLists(
        List<SourceRecord>? existing,
        List<SourceRecord> incoming,
        bool mergeExisting)
    {
        if ((!mergeExisting || existing is null || existing.Count == 0) && incoming.Count == 0)
            return EmptySources;

        var byUrl = new Dictionary<string, SourceRecord>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();

        if (mergeExisting && existing is not null)
        {
            foreach (var old in existing)
            {
                if (!byUrl.ContainsKey(old.Url))
                    order.Add(old.Url);
                byUrl[old.Url] = old;
            }
        }
        foreach (var inc in incoming)
        {
            if (!byUrl.ContainsKey(inc.Url))
                order.Add(inc.Url);
            byUrl[inc.Url] = inc;
        }

        var result = new List<SourceRecord>(order.Count);
        foreach (var url in order)
            result.Add(byUrl[url]);
        return result;
    }

    private static int ReadBitmask(JsonElement el, string propName, Dictionary<string, int> bits)
    {
        if (!el.TryGetProperty(propName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return 0;

        var mask = 0;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.String) continue;
            var key = item.GetString();
            if (!string.IsNullOrWhiteSpace(key) && bits.TryGetValue(key.Trim(), out var bit))
                mask |= bit;
        }
        return mask;
    }

    private static string? ReadOptionalString(JsonElement el, string propName)
    {
        if (!el.TryGetProperty(propName, out var prop)) return null;
        return prop.ValueKind == JsonValueKind.String ? prop.GetString() : null;
    }

    private static int? ReadOptionalInt(JsonElement el, string propName)
    {
        if (!el.TryGetProperty(propName, out var prop)) return null;
        return prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out var v) ? v : null;
    }

    private static long? ReadOptionalLong(JsonElement el, string propName)
    {
        if (!el.TryGetProperty(propName, out var prop)) return null;
        return prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var v) ? v : null;
    }

    private static bool ReadOptionalBool(JsonElement el, string propName)
    {
        if (!el.TryGetProperty(propName, out var prop)) return false;
        return prop.ValueKind == JsonValueKind.True;
    }

    private static void CreateSchema(SqliteConnection conn)
    {
        ExecuteNonQuery(conn, """
            CREATE TABLE meta (
                key TEXT PRIMARY KEY,
                value TEXT NOT NULL
            );
            CREATE TABLE entries (
                id           TEXT PRIMARY KEY,
                bundle_id    TEXT NOT NULL,
                bundle_lower TEXT NOT NULL,
                title        TEXT,
                version      TEXT NOT NULL,
                build        TEXT,
                min_os       TEXT,
                min_os_num   INTEGER NOT NULL DEFAULT 0,
                device_mask  INTEGER NOT NULL DEFAULT 0,
                arch_mask    INTEGER NOT NULL DEFAULT 0,
                origin       TEXT,
                size         INTEGER NOT NULL DEFAULT 0,
                size_exact   INTEGER NOT NULL DEFAULT 0,
                icon         TEXT,
                category     TEXT,
                subgenre     TEXT,
                developer    TEXT,
                distribution TEXT NOT NULL DEFAULT 'private',
                updated_at   TEXT
            );
            CREATE TABLE descriptions (
                entry_id TEXT NOT NULL REFERENCES entries(id) ON DELETE CASCADE,
                lang     TEXT NOT NULL,
                text     TEXT NOT NULL,
                PRIMARY KEY (entry_id, lang)
            );
            CREATE TABLE sources (
                id           INTEGER PRIMARY KEY AUTOINCREMENT,
                entry_id     TEXT NOT NULL REFERENCES entries(id) ON DELETE CASCADE,
                source_id    TEXT NOT NULL,
                url          TEXT NOT NULL,
                page         TEXT,
                size         INTEGER NOT NULL DEFAULT 0,
                sha256       TEXT,
                status       TEXT NOT NULL DEFAULT 'ok',
                last_checked TEXT
            );
            """);
    }

    private static void CreateIndexes(SqliteConnection conn)
    {
        ExecuteNonQuery(conn, """
            CREATE INDEX ix_entries_bundle ON entries(bundle_lower);
            CREATE INDEX ix_entries_minos  ON entries(min_os_num);
            CREATE INDEX ix_entries_device ON entries(device_mask);
            CREATE INDEX ix_entries_arch   ON entries(arch_mask);
            CREATE INDEX ix_entries_size   ON entries(size);
            CREATE INDEX ix_entries_title  ON entries(title COLLATE NOCASE);
            CREATE INDEX ix_sources_entry  ON sources(entry_id);
            CREATE INDEX ix_sources_host   ON sources(url);
            """);
    }

    private static long WriteMetadata(
        SqliteConnection conn,
        SqliteTransaction tx,
        string? manifestSha256,
        string? generatedAt,
        string? revision)
    {
        long totalEntries;
        using (var countCmd = conn.CreateCommand())
        {
            countCmd.Transaction = tx;
            countCmd.CommandText = "SELECT COUNT(*) FROM entries";
            totalEntries = Convert.ToInt64(countCmd.ExecuteScalar(), CultureInfo.InvariantCulture);
        }

        using var upsertMeta = conn.CreateCommand();
        upsertMeta.Transaction = tx;
        upsertMeta.CommandText = """
            INSERT INTO meta (key, value) VALUES ($k, $v)
            ON CONFLICT(key) DO UPDATE SET value = excluded.value
            """;
        var pK = upsertMeta.Parameters.Add("$k", SqliteType.Text);
        var pV = upsertMeta.Parameters.Add("$v", SqliteType.Text);

        void Put(string key, string value)
        {
            pK.Value = key;
            pV.Value = value;
            upsertMeta.ExecuteNonQuery();
        }

        Put("schema_version", ExpectedSchemaVersion.ToString(CultureInfo.InvariantCulture));
        Put("entry_count", totalEntries.ToString(CultureInfo.InvariantCulture));
        Put("generated_at", string.IsNullOrWhiteSpace(generatedAt)
            ? DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)
            : generatedAt);
        Put("builder", "IdeviceIndex-Importer/1.0");
        Put("fts5", "0");
        if (!string.IsNullOrWhiteSpace(manifestSha256))
            Put("manifest_sha256", manifestSha256);
        if (!string.IsNullOrWhiteSpace(revision))
            Put("revision", revision);

        return totalEntries;
    }

    private static string? ReadMetaValue(SqliteConnection conn, string key, SqliteTransaction? tx = null)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT value FROM meta WHERE key = $key";
        cmd.Parameters.AddWithValue("$key", key);
        return cmd.ExecuteScalar() as string;
    }

    private static void ExecuteNonQuery(SqliteConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    private static void ClearReadOnlyAttribute(string path)
    {
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
    }

    internal static void ReplaceDatabaseFile(string sourceTmpPath, string targetDbPath)
    {
        SqliteConnection.ClearAllPools();

        // A3-07: 可回滚替换——先把旧主库与 -wal/-shm 成组重命名备份，再移入新库；任一步失败完整还原旧文件。
        var backupToken = Guid.NewGuid().ToString("N");
        var backupDbPath = $"{targetDbPath}.bak-{backupToken}";
        var backupWalPath = $"{targetDbPath}-wal.bak-{backupToken}";
        var backupShmPath = $"{targetDbPath}-shm.bak-{backupToken}";

        var movedOldDb = false;
        var movedOldWal = false;
        var movedOldShm = false;

        try
        {
            movedOldDb = TryMoveExistingStrict(targetDbPath, backupDbPath);
            movedOldWal = TryMoveExistingStrict(targetDbPath + "-wal", backupWalPath);
            movedOldShm = TryMoveExistingStrict(targetDbPath + "-shm", backupShmPath);

            File.Move(sourceTmpPath, targetDbPath, overwrite: true);
        }
        catch
        {
            // 回滚顺序：先清理可能已写入的新主库，再还原旧主库与 sidecar。
            TryRestoreDatabaseBackup(backupDbPath, targetDbPath, movedOldDb, "db");
            TryRestoreDatabaseBackup(backupWalPath, targetDbPath + "-wal", movedOldWal, "wal");
            TryRestoreDatabaseBackup(backupShmPath, targetDbPath + "-shm", movedOldShm, "shm");
            throw;
        }

        // 新库已就位，成功后才清理旧备份与可能残留的 sidecar。
        // R2 P3-6：旧库可能带只读属性，删除备份前先清除属性，避免 TryDeleteFile 静默失败残留 .bak-*。
        TryClearReadOnlyAttribute(backupDbPath);
        TryClearReadOnlyAttribute(backupWalPath);
        TryClearReadOnlyAttribute(backupShmPath);
        TryDeleteFile(backupDbPath);
        TryDeleteFile(backupWalPath);
        TryDeleteFile(backupShmPath);
        TryDeleteFile(targetDbPath + "-wal");
        TryDeleteFile(targetDbPath + "-shm");
    }

    private static void TryClearReadOnlyAttribute(string path)
    {
        try
        {
            if (File.Exists(path))
                ClearReadOnlyAttribute(path);
        }
        catch
        {
            // Best-effort: 清除只读失败时交由后续 TryDeleteFile 记录结果，不得中断替换成功路径。
        }
    }

    private static bool TryMoveExistingStrict(string sourcePath, string backupPath)
    {
        var state = IdeviceShared.PathBoundary.TryGetAttributes(sourcePath, out _, out var err);
        if (state == IdeviceShared.PathAttributeProbeState.Absent)
            return false;
        if (state == IdeviceShared.PathAttributeProbeState.Error && err is not null)
            throw err;
        File.Move(sourcePath, backupPath, overwrite: false);
        return true;
    }

    private static void TryRestoreDatabaseBackup(string backupPath, string originalPath, bool wasMoved, string label)
    {
        if (!wasMoved)
            return;
        try
        {
            if (!File.Exists(backupPath))
                return;

            // 仅当新库已部分落到目标位置时才先移除它，保证旧主库可原样还原。
            var targetState = IdeviceShared.PathBoundary.TryGetAttributes(originalPath, out _, out _);
            if (targetState == IdeviceShared.PathAttributeProbeState.Present)
                File.Delete(originalPath);

            File.Move(backupPath, originalPath, overwrite: false);
        }
        catch (Exception ex)
        {
            IndexCoreDiagnostics.Log("ReplaceDatabaseFile", $"Failed to restore {label} backup '{backupPath}': {ex.Message}");
        }
    }

    internal static IEnumerable<string> ReadJsonlLinesBounded(
        Stream sourceStream,
        bool isGzip,
        long maxDecompressedBytes = MaxJsonlDecompressedBytes,
        int maxLineChars = MaxJsonlLineChars)
    {
        using Stream? gzip = isGzip ? new GZipStream(sourceStream, CompressionMode.Decompress, leaveOpen: true) : null;
        using Stream bounded = new BoundedReadStream(gzip ?? sourceStream, maxDecompressedBytes, leaveOpen: !isGzip);
        using var reader = new StreamReader(bounded, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 16384, leaveOpen: true);

        var lineBuffer = new StringBuilder(1024);
        var chunk = new char[8192];
        var chunkPos = 0;
        var chunkLen = 0;
        var pendingCr = false;

        while (true)
        {
            if (chunkPos >= chunkLen)
            {
                chunkLen = reader.Read(chunk, 0, chunk.Length);
                chunkPos = 0;
                if (chunkLen == 0)
                {
                    if (lineBuffer.Length > 0)
                    {
                        var last = lineBuffer.ToString();
                        lineBuffer.Clear();
                        yield return last;
                    }
                    yield break;
                }
            }

            if (pendingCr)
            {
                pendingCr = false;
                if (chunk[chunkPos] == '\n')
                {
                    chunkPos++;
                    continue;
                }
            }

            var start = chunkPos;
            var foundEnd = false;
            while (chunkPos < chunkLen)
            {
                var ch = chunk[chunkPos];
                if (ch is '\n' or '\r')
                {
                    var sliceLen = chunkPos - start;
                    if (lineBuffer.Length + sliceLen > maxLineChars)
                        throw new InvalidDataException(IndexCoreText.Import_Error_InvalidRow);
                    if (sliceLen > 0) lineBuffer.Append(chunk, start, sliceLen);

                    chunkPos++;
                    pendingCr = ch == '\r';
                    foundEnd = true;
                    break;
                }
                chunkPos++;
            }

            if (foundEnd)
            {
                var line = lineBuffer.ToString();
                lineBuffer.Clear();
                yield return line;
            }
            else
            {
                var sliceLen = chunkPos - start;
                if (lineBuffer.Length + sliceLen > maxLineChars)
                    throw new InvalidDataException(IndexCoreText.Import_Error_InvalidRow);
                lineBuffer.Append(chunk, start, sliceLen);
            }
        }
    }

    private sealed class BoundedReadStream(Stream inner, long maxBytes, bool leaveOpen) : Stream
    {
        private long _totalRead;

        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _totalRead;
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = inner.Read(buffer, offset, count);
            if (n > 0)
            {
                _totalRead += n;
                if (_totalRead > maxBytes)
                {
                    var maxMb = Math.Max(1, (int)Math.Ceiling(maxBytes / (1024.0 * 1024.0)));
                    throw new InvalidDataException(IndexCoreText.Format(nameof(IndexCoreText.Import_Error_DownloadTooLargeFormat), maxMb));
                }
            }
            return n;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !leaveOpen)
                inner.Dispose();
            base.Dispose(disposing);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup of temp import files.
        }
    }

    private sealed class SqliteStatementWriters : IDisposable
    {
        private readonly SqliteCommand _upsertEntry;
        private readonly SqliteCommand _deleteEntry;
        private readonly SqliteCommand _deleteDescs;
        private readonly SqliteCommand _insertDesc;
        private readonly SqliteCommand _selectSources;
        private readonly SqliteCommand _deleteSources;
        private readonly SqliteCommand _insertSource;
        private readonly SqliteParameter _upId, _upBundleId, _upBundleLower, _upTitle, _upVersion, _upBuild,
            _upMinOs, _upMinOsNum, _upDeviceMask, _upArchMask, _upOrigin, _upSize, _upSizeExact, _upIcon,
            _upCategory, _upSubgenre, _upDeveloper, _upDistribution, _upUpdatedAt;
        private readonly SqliteParameter _deleteEntryId, _deleteDescsId, _descId, _descLang, _descText,
            _selectSourcesId, _deleteSourcesId, _srcId, _srcSourceId, _srcUrl, _srcPage, _srcSize,
            _srcSha256, _srcStatus, _srcLastChecked;

        public SqliteStatementWriters(SqliteConnection conn, SqliteTransaction tx)
        {
            _upsertEntry = conn.CreateCommand();
            _upsertEntry.Transaction = tx;
            _upsertEntry.CommandText = """
                INSERT INTO entries (
                    id, bundle_id, bundle_lower, title, version, build, min_os, min_os_num,
                    device_mask, arch_mask, origin, size, size_exact, icon,
                    category, subgenre, developer, distribution, updated_at
                ) VALUES (
                    $id, $bundle_id, $bundle_lower, $title, $version, $build, $min_os, $min_os_num,
                    $device_mask, $arch_mask, $origin, $size, $size_exact, $icon,
                    $category, $subgenre, $developer, $distribution, $updated_at
                )
                ON CONFLICT(id) DO UPDATE SET
                    bundle_id = excluded.bundle_id,
                    bundle_lower = excluded.bundle_lower,
                    title = excluded.title,
                    version = excluded.version,
                    build = excluded.build,
                    min_os = excluded.min_os,
                    min_os_num = excluded.min_os_num,
                    device_mask = excluded.device_mask,
                    arch_mask = excluded.arch_mask,
                    origin = excluded.origin,
                    size = excluded.size,
                    size_exact = excluded.size_exact,
                    icon = excluded.icon,
                    category = excluded.category,
                    subgenre = excluded.subgenre,
                    developer = excluded.developer,
                    distribution = excluded.distribution,
                    updated_at = excluded.updated_at
                """;
            SqliteParameter AddUpsertParameter(string name)
            {
                var p = new SqliteParameter(name, "");
                _upsertEntry.Parameters.Add(p);
                return p;
            }
            _upId = AddUpsertParameter("$id");
            _upBundleId = AddUpsertParameter("$bundle_id");
            _upBundleLower = AddUpsertParameter("$bundle_lower");
            _upTitle = AddUpsertParameter("$title");
            _upVersion = AddUpsertParameter("$version");
            _upBuild = AddUpsertParameter("$build");
            _upMinOs = AddUpsertParameter("$min_os");
            _upMinOsNum = AddUpsertParameter("$min_os_num");
            _upDeviceMask = AddUpsertParameter("$device_mask");
            _upArchMask = AddUpsertParameter("$arch_mask");
            _upOrigin = AddUpsertParameter("$origin");
            _upSize = AddUpsertParameter("$size");
            _upSizeExact = AddUpsertParameter("$size_exact");
            _upIcon = AddUpsertParameter("$icon");
            _upCategory = AddUpsertParameter("$category");
            _upSubgenre = AddUpsertParameter("$subgenre");
            _upDeveloper = AddUpsertParameter("$developer");
            _upDistribution = AddUpsertParameter("$distribution");
            _upUpdatedAt = AddUpsertParameter("$updated_at");

            _deleteEntry = conn.CreateCommand();
            _deleteEntry.Transaction = tx;
            _deleteEntry.CommandText = "DELETE FROM entries WHERE id = $id";
            _deleteEntryId = _deleteEntry.Parameters.Add("$id", SqliteType.Text);

            _deleteDescs = conn.CreateCommand();
            _deleteDescs.Transaction = tx;
            _deleteDescs.CommandText = "DELETE FROM descriptions WHERE entry_id = $id";
            _deleteDescsId = _deleteDescs.Parameters.Add("$id", SqliteType.Text);

            _insertDesc = conn.CreateCommand();
            _insertDesc.Transaction = tx;
            _insertDesc.CommandText = """
                INSERT INTO descriptions (entry_id, lang, text) VALUES ($id, $lang, $text)
                ON CONFLICT(entry_id, lang) DO UPDATE SET text = excluded.text
                """;
            _descId = _insertDesc.Parameters.Add("$id", SqliteType.Text);
            _descLang = _insertDesc.Parameters.Add("$lang", SqliteType.Text);
            _descText = _insertDesc.Parameters.Add("$text", SqliteType.Text);

            _selectSources = conn.CreateCommand();
            _selectSources.Transaction = tx;
            _selectSources.CommandText = """
                SELECT source_id, url, page, size, sha256, status, last_checked
                FROM sources WHERE entry_id = $id ORDER BY id
                """;
            _selectSourcesId = _selectSources.Parameters.Add("$id", SqliteType.Text);

            _deleteSources = conn.CreateCommand();
            _deleteSources.Transaction = tx;
            _deleteSources.CommandText = "DELETE FROM sources WHERE entry_id = $id";
            _deleteSourcesId = _deleteSources.Parameters.Add("$id", SqliteType.Text);

            _insertSource = conn.CreateCommand();
            _insertSource.Transaction = tx;
            _insertSource.CommandText = """
                INSERT INTO sources (entry_id, source_id, url, page, size, sha256, status, last_checked)
                VALUES ($id, $source_id, $url, $page, $size, $sha256, $status, $last_checked)
                """;
            _srcId = _insertSource.Parameters.Add("$id", SqliteType.Text);
            _srcSourceId = _insertSource.Parameters.Add("$source_id", SqliteType.Text);
            _srcUrl = _insertSource.Parameters.Add("$url", SqliteType.Text);
            _srcPage = _insertSource.Parameters.Add("$page", SqliteType.Text);
            _srcSize = _insertSource.Parameters.Add("$size", SqliteType.Integer);
            _srcSha256 = _insertSource.Parameters.Add("$sha256", SqliteType.Text);
            _srcStatus = _insertSource.Parameters.Add("$status", SqliteType.Text);
            _srcLastChecked = _insertSource.Parameters.Add("$last_checked", SqliteType.Text);
        }

        public void DeleteEntry(string id)
        {
            _deleteEntryId.Value = id;
            _deleteEntry.ExecuteNonQuery();
        }

        public void UpsertEntry(
            string id, string bundleId, string bundleLower, string title, string version, string build,
            string minOs, int minOsNum, int deviceMask, int archMask, string origin, long size, int sizeExact,
            string icon, string category, string subgenre, string developer, string distribution, string updatedAt)
        {
            _upId.Value = id;
            _upBundleId.Value = bundleId;
            _upBundleLower.Value = bundleLower;
            _upTitle.Value = title;
            _upVersion.Value = version;
            _upBuild.Value = build;
            _upMinOs.Value = minOs;
            _upMinOsNum.Value = minOsNum;
            _upDeviceMask.Value = deviceMask;
            _upArchMask.Value = archMask;
            _upOrigin.Value = origin;
            _upSize.Value = size;
            _upSizeExact.Value = sizeExact;
            _upIcon.Value = icon;
            _upCategory.Value = category;
            _upSubgenre.Value = subgenre;
            _upDeveloper.Value = developer;
            _upDistribution.Value = distribution;
            _upUpdatedAt.Value = updatedAt;
            _upsertEntry.ExecuteNonQuery();
        }

        public void DeleteDescriptionsForEntry(string id)
        {
            _deleteDescsId.Value = id;
            _deleteDescs.ExecuteNonQuery();
        }

        public void InsertDescription(string id, string lang, string text)
        {
            _descId.Value = id;
            _descLang.Value = lang;
            _descText.Value = text;
            _insertDesc.ExecuteNonQuery();
        }

        public List<SourceRecord> ReadExistingSources(string id)
        {
            _selectSourcesId.Value = id;
            var list = new List<SourceRecord>();
            using var reader = _selectSources.ExecuteReader();
            while (reader.Read())
            {
                list.Add(new SourceRecord(
                    reader.IsDBNull(0) ? "" : reader.GetString(0),
                    reader.GetString(1),
                    reader.IsDBNull(2) ? "" : reader.GetString(2),
                    reader.IsDBNull(3) ? 0L : reader.GetInt64(3),
                    reader.IsDBNull(4) ? "" : reader.GetString(4),
                    reader.IsDBNull(5) ? "ok" : reader.GetString(5),
                    reader.IsDBNull(6) ? "" : reader.GetString(6)));
            }
            return list;
        }

        public void DeleteSourcesForEntry(string id)
        {
            _deleteSourcesId.Value = id;
            _deleteSources.ExecuteNonQuery();
        }

        public void InsertSource(string id, SourceRecord src)
        {
            _srcId.Value = id;
            _srcSourceId.Value = src.SourceId;
            _srcUrl.Value = src.Url;
            _srcPage.Value = src.Page;
            _srcSize.Value = src.Size;
            _srcSha256.Value = src.Sha256;
            _srcStatus.Value = src.Status;
            _srcLastChecked.Value = src.LastChecked;
            _insertSource.ExecuteNonQuery();
        }

        public void Dispose()
        {
            _upsertEntry.Dispose();
            _deleteEntry.Dispose();
            _deleteDescs.Dispose();
            _insertDesc.Dispose();
            _selectSources.Dispose();
            _deleteSources.Dispose();
            _insertSource.Dispose();
        }
    }
}

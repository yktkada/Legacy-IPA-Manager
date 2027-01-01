using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using IdeviceShared;
using IdeviceUpdater.Infrastructure;

namespace IdeviceUpdater;

internal sealed record UpdaterPersistedDocument(
    UpdaterConfig Config,
    UpdaterCheckResult? LastResult,
    DateTimeOffset? LastCheckedUtc,
    long StateRevision);

internal static class UpdaterSettings
{
    public const string DataDirectoryEnvVar = "IDEVICEUPDATER_DATA";
    public const string AllowTestDataDirArg = "--allow-test-data-dir";

    private const long MaxCrashLogBytes = 2L * 1024 * 1024;
    private static readonly object FileLock = new();
    private static readonly object CrashLogLock = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

#if DEBUG
    internal static bool AllowDataDirectoryOverride { get; set; } = true;
#else
    internal static bool AllowDataDirectoryOverride { get; set; }
#endif

    public static string GetWritableRoot(string? programDir = null)
        => MsixRuntime.ResolveWritableRoot(programDir);

    public static string GetDataDirectory(string? programDir = null)
    {
        var baseDir = Path.GetFullPath(string.IsNullOrWhiteSpace(programDir) ? AppContext.BaseDirectory : programDir);
        var defaultBase = Path.GetFullPath(AppContext.BaseDirectory);
        if (PathsEqual(baseDir, defaultBase))
        {
            var overridden = ActiveDataDirectoryOverride;
            if (!string.IsNullOrWhiteSpace(overridden))
                return overridden;
        }

        return Path.Combine(Path.GetFullPath(GetWritableRoot(programDir)), "data");
    }

    public static string GetLogsDirectory(string? programDir = null)
        => Path.Combine(Path.GetFullPath(GetWritableRoot(programDir)), "logs");

    public static string DefaultPath => Path.Combine(GetDataDirectory(), "updater.json");

    public static string CrashLogPath => Path.Combine(GetLogsDirectory(), "updater-crash.log");

    internal static string? ActiveDataDirectoryOverride
    {
        get
        {
            if (!AllowDataDirectoryOverride) return null;
            return LocalPathOverride.GetValidatedEnvDirectory(DataDirectoryEnvVar);
        }
    }

    public static bool EnsureWritableLayout(string? programDir, out string? error)
    {
        error = null;
        var dataDir = GetDataDirectory(programDir);
        var logsDir = GetLogsDirectory(programDir);
        var tmpDir = Path.Combine(dataDir, "tmp");
        try
        {
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(tmpDir);
            Directory.CreateDirectory(logsDir);

            foreach (var dir in new[] { dataDir, tmpDir, logsDir })
            {
                var probeResult = DirectoryWriteProbe.ProbeDirectory(dir);
                if (!probeResult.Ok)
                {
                    error = probeResult.FormatMessage();
                    return false;
                }
            }

            _ = TempDirectoryRedirect.Apply(tmpDir, createDirectory: false);
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>只读快照读取，不创建或修改 updater.json（供 UI 在守护不可用时只读展示）。</summary>
    public static UpdaterPersistedDocument LoadSnapshotReadOnly(string? path = null)
    {
        var targetPath = ResolvePath(path);
        lock (FileLock)
        {
            var read = JsonSettingsFile.Read(targetPath);
            if (read.Status == JsonSettingsReadStatus.Ok)
            {
                try
                {
                    var loaded = read.Object!.Deserialize<UpdaterPersistedDocument>(JsonOptions);
                    if (loaded is not null)
                    {
                        var normalizedConfig = (loaded.Config ?? UpdaterConfig.Default).Normalize();
                        return loaded with
                        {
                            Config = normalizedConfig,
                            StateRevision = Math.Max(0, loaded.StateRevision),
                        };
                    }
                }
                catch
                {
                    // 只读回退：不备份/写盘，交由守护进程处理损坏恢复
                }
            }

            return TryMigrateFromIndexerJson(targetPath)
                   ?? new UpdaterPersistedDocument(UpdaterConfig.Default, null, null, 0);
        }
    }

    public static UpdaterPersistedDocument LoadOrMigrate(string? path = null)
    {
        var targetPath = ResolvePath(path);
        lock (FileLock)
        {
            return LoadOrMigrateCoreLocked(targetPath, out _);
        }
    }

    private static UpdaterPersistedDocument LoadOrMigrateCoreLocked(string targetPath, out bool ioError)
    {
        ioError = false;
        var hadCorrupt = false;
        var read = JsonSettingsFile.Read(targetPath);
        switch (read.Status)
        {
            case JsonSettingsReadStatus.Ok:
                try
                {
                    var loaded = read.Object!.Deserialize<UpdaterPersistedDocument>(JsonOptions);
                    if (loaded is not null)
                    {
                        var normalizedConfig = (loaded.Config ?? UpdaterConfig.Default).Normalize();
                        return loaded with
                        {
                            Config = normalizedConfig,
                            StateRevision = Math.Max(0, loaded.StateRevision),
                        };
                    }
                    hadCorrupt = true;
                    JsonSettingsFile.BackupCorrupt(targetPath, move: true);
                }
                catch (Exception ex)
                {
                    hadCorrupt = true;
                    WriteCrashLog("UpdaterSettings.Load", ex);
                    JsonSettingsFile.BackupCorrupt(targetPath, move: true);
                }
                break;
            case JsonSettingsReadStatus.Corrupt:
                hadCorrupt = true;
                if (read.Error is not null)
                    WriteCrashLog("UpdaterSettings.Load", read.Error);
                JsonSettingsFile.BackupCorrupt(targetPath, move: true);
                break;
            case JsonSettingsReadStatus.IoError:
                ioError = true;
                if (read.Error is not null)
                    WriteCrashLog("UpdaterSettings.Load", read.Error);
                return new UpdaterPersistedDocument(UpdaterConfig.Default, null, null, 0);
        }

        if (!hadCorrupt)
        {
            var migrated = TryMigrateFromIndexerJson(targetPath);
            if (migrated is not null)
            {
                WriteDocumentLocked(targetPath, migrated);
                return migrated;
            }
        }

        var initial = new UpdaterPersistedDocument(UpdaterConfig.Default, null, null, 0);
        TryWriteInitialDocument(targetPath, initial);
        return initial;
    }

    public static UpdaterPersistedDocument SaveConfig(UpdaterConfig config, string? path = null)
    {
        var targetPath = ResolvePath(path);
        var normalized = (config ?? UpdaterConfig.Default).Normalize();
        lock (FileLock)
        {
            var current = LoadOrMigrateCoreLocked(targetPath, out var ioError);
            if (ioError)
                throw new IOException($"Cannot read existing updater settings at '{targetPath}' due to I/O error; refusing to overwrite.");
            var updated = current with
            {
                Config = normalized,
                StateRevision = current.StateRevision + 1,
            };
            WriteDocumentLocked(targetPath, updated);
            return updated;
        }
    }

    public static UpdaterPersistedDocument RecordCheckResult(
        UpdaterCheckResult result,
        DateTimeOffset checkedAtUtc,
        string? path = null)
    {
        var targetPath = ResolvePath(path);
        lock (FileLock)
        {
            var current = LoadOrMigrateCoreLocked(targetPath, out var ioError);
            if (ioError)
                throw new IOException($"Cannot read existing updater settings at '{targetPath}' due to I/O error; refusing to overwrite.");
            var nextLastChecked = result.Ok ? checkedAtUtc : current.LastCheckedUtc;
            var updated = current with
            {
                LastResult = result with { CheckedAtUtc = result.CheckedAtUtc ?? checkedAtUtc },
                LastCheckedUtc = nextLastChecked,
                StateRevision = current.StateRevision + 1,
            };
            WriteDocumentLocked(targetPath, updated);
            return updated;
        }
    }

    public static void WriteCrashLog(string context, Exception ex)
        => WriteCrashLog(context, ex.ToString());

    public static void WriteCrashLog(string context, string detail)
    {
        try
        {
            var logPath = CrashLogPath;
            var dir = Path.GetDirectoryName(logPath);
            if (!string.IsNullOrWhiteSpace(dir))
                Directory.CreateDirectory(dir);

            lock (CrashLogLock)
            {
                if (File.Exists(logPath) && new FileInfo(logPath).Length > MaxCrashLogBytes)
                {
                    var rotated = logPath + ".1";
                    if (File.Exists(rotated))
                        File.Delete(rotated);
                    File.Move(logPath, rotated);
                }

                var line = $"[{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff}] [{context}] {detail}{Environment.NewLine}";
                File.AppendAllText(logPath, line);
            }
        }
        catch
        {
            // best-effort crash log
        }
    }

    private static UpdaterPersistedDocument? TryMigrateFromIndexerJson(string updaterJsonPath)
    {
        try
        {
            var dataDir = Path.GetDirectoryName(updaterJsonPath);
            if (string.IsNullOrWhiteSpace(dataDir))
                return null;

            var indexerPath = Path.Combine(dataDir, "indexer.json");
            if (!File.Exists(indexerPath))
                return null;

            var raw = File.ReadAllText(indexerPath);
            if (JsonNode.Parse(raw) is not JsonObject obj)
                return null;

            var hasAny = obj.ContainsKey("Update.Enabled") ||
                         obj.ContainsKey("Update.IntervalDays") ||
                         obj.ContainsKey("Update.Url") ||
                         obj.ContainsKey("Update.LastCheckedUtc");
            if (!hasAny)
                return null;

            var enabled = ReadBool(obj["Update.Enabled"], UpdaterConfig.Default.Enabled);
            var interval = ReadInt(obj["Update.IntervalDays"], UpdaterConfig.DefaultIntervalDays);
            var url = ReadString(obj["Update.Url"], UpdaterConfig.DefaultUrl);
            DateTimeOffset? lastChecked = null;
            var lastRaw = ReadString(obj["Update.LastCheckedUtc"], "");
            if (!string.IsNullOrWhiteSpace(lastRaw) &&
                DateTimeOffset.TryParse(lastRaw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsedUtc))
            {
                lastChecked = parsedUtc.ToUniversalTime();
            }

            var config = new UpdaterConfig(
                Enabled: enabled,
                IntervalDays: interval,
                Url: url,
                ProxyMode: UpdaterConfig.ProxySystem,
                ProxyUrl: "",
                ProxyBypass: "").Normalize();

            return new UpdaterPersistedDocument(config, null, lastChecked, 1);
        }
        catch
        {
            return null;
        }
    }

    private static void TryWriteInitialDocument(string path, UpdaterPersistedDocument doc)
    {
        try
        {
            WriteDocumentLocked(path, doc);
        }
        catch
        {
            // best-effort initial file creation; callers may pass read-only test paths
        }
    }

    private static void WriteDocumentLocked(string path, UpdaterPersistedDocument doc)
    {
        var obj = JsonSerializer.SerializeToNode(doc, JsonOptions) as JsonObject ?? new JsonObject();
        JsonSettingsFile.WriteAtomic(path, obj, JsonOptions);
    }

    private static string ResolvePath(string? path)
        => string.IsNullOrWhiteSpace(path) ? DefaultPath : Path.GetFullPath(path.Trim());

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            left.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            right.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

    private static bool ReadBool(JsonNode? node, bool fallback)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<bool>(out var b)) return b;
            if (jv.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed)) return parsed;
        }
        return fallback;
    }

    private static int ReadInt(JsonNode? node, int fallback)
    {
        if (node is JsonValue jv)
        {
            if (jv.TryGetValue<int>(out var n)) return n;
            if (jv.TryGetValue<string>(out var s) &&
                int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                return parsed;
        }
        return fallback;
    }

    private static string ReadString(JsonNode? node, string fallback)
    {
        if (node is JsonValue jv && jv.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
            return s.Trim();
        return fallback;
    }
}

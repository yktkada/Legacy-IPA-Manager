using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdeviceShared;

namespace IdeviceIndex;

/// <summary>
/// `IdeviceIndex.exe` 本地设置（`&lt;程序目录&gt;\data\indexer.json`，docs/12 §3.4.1 / §5.4）。
/// 只读写自身设置，不写用户目录，不碰主程序 `library.db`。
/// </summary>
internal static class IndexerCoreSettings
{
    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true };
    private static readonly object FileLock = new();
    private const int MaxCacheEntries = 64;
    private readonly record struct CacheEntry(bool Existed, long Length, long WriteTicks, JsonObject? Object, LinkedListNode<string> OrderNode, FileInfo Info);
    private static readonly Dictionary<string, CacheEntry> ObjectCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly LinkedList<string> ObjectCacheOrder = new();
    internal static long ReadIoCountForTests;
    internal static long WriteIoCountForTests;
    private static readonly AsyncLocal<long[]?> ScopedIoCountsForTests = new();

    internal static IDisposable BeginIoCountScopeForTests(out long[] counts)
    {
        var arr = new long[2];
        var prev = ScopedIoCountsForTests.Value;
        ScopedIoCountsForTests.Value = arr;
        counts = arr;
        return new IoCountScopeRestore(prev);
    }

    private sealed class IoCountScopeRestore(long[]? prev) : IDisposable
    {
        public void Dispose() => ScopedIoCountsForTests.Value = prev;
    }

    private static void RecordReadIoForTests()
    {
        Interlocked.Increment(ref ReadIoCountForTests);
        if (ScopedIoCountsForTests.Value is { } scoped)
            Interlocked.Increment(ref scoped[0]);
    }

    private static void RecordWriteIoForTests()
    {
        Interlocked.Increment(ref WriteIoCountForTests);
        if (ScopedIoCountsForTests.Value is { } scoped)
            Interlocked.Increment(ref scoped[1]);
    }

    public const int DefaultDisplayLimit = 0;
    public const string IndexDbPathKey = "Index.DbPath";
    public const string IndexUpdateUrlKey = "Index.UpdateUrl";
    public const string ListDisplayLimitKey = "List.DisplayLimit";
    public const string ListMergeSameBundleKey = "List.MergeSameBundle";
    public const string IconsLoadWhileDraggingKey = "Icons.LoadWhileDragging";
    public const string HighPerformanceScrollingKey = "Ui.HighPerformanceScrolling";
    public const string ScrollPreviewThresholdKey = "List.ScrollPreviewRowsPer100Ms";
    public const string ScrollPreviewIntervalKey = "List.ScrollPreviewIntervalMs";
    public const string SuppressLowIntegrityWarningKey = "Ui.SuppressLowIntegrityWarning";
    public const string SearchScopeKey = "Search.Scope";
    public const string SearchMatchModeKey = "Search.MatchMode";
    public const string SearchAdvancedFilterKey = "Search.AdvancedFilter";
    public const string LinksOpenProgramKey = "Links.OpenProgram";
    public const string DataDirectoryEnvVar = "IDEVICEINDEX_DATA";
    public const string AllowTestDataDirArg = "--allow-test-data-dir";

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

    internal static string? ActiveDataDirectoryOverride
    {
        get
        {
            if (!AllowDataDirectoryOverride) return null;
            return LocalPathOverride.GetValidatedEnvDirectory(DataDirectoryEnvVar);
        }
    }

    public static string DefaultPath => Path.Combine(GetDataDirectory(), "indexer.json");

    private static bool PathsEqual(string left, string right) =>
        string.Equals(
            left.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            right.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
            StringComparison.OrdinalIgnoreCase);

            public static bool LoadAllowOutsideProgramDirWrite(string? path = null)
    {
        // D31: always read Security.AllowOutsideProgramDirWrite directly from disk (no cache).
        var obj = TryReadObject(path, bypassCache: true);
        return obj is not null && ReadBool(obj[DownloadSettings.AllowOutsideProgramDirWriteKey], false);
    }

    public static int NormalizeDisplayLimit(int value)
        => value >= 0 ? value : DefaultDisplayLimit;

    public static int ParseDisplayLimit(string? raw, int fallback = DefaultDisplayLimit)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        if (int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0)
            return parsed;
        return fallback;
    }

    public static bool LoadSuppressLowIntegrityWarning(string? path = null)
    {
        var obj = TryReadObject(path);
        return obj is not null && ReadBool(obj[SuppressLowIntegrityWarningKey], fallback: false);
    }

    public static IndexBundleDisplayMode ParseBundleDisplayMode(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "collapsed" or "true" or "1" => IndexBundleDisplayMode.Collapsed,
        "off" or "false" or "0" => IndexBundleDisplayMode.Off,
        _ => IndexBundleDisplayMode.Adjacent,
    };

    public static string FormatBundleDisplayMode(IndexBundleDisplayMode mode) => mode switch
    {
        IndexBundleDisplayMode.Collapsed => "collapsed",
        IndexBundleDisplayMode.Off => "off",
        _ => "adjacent",
    };

    public static void SaveBundleDisplayMode(IndexBundleDisplayMode mode, string? path = null) =>
        UpdateObject(path, obj => obj[ListMergeSameBundleKey] = FormatBundleDisplayMode(mode));

    public static void SaveSearchScope(IndexSearchScope scope, string? path = null) =>
        UpdateObject(path, obj => obj[SearchScopeKey] = scope.ToJsonArray());

    public static void SaveSearchMatchMode(IndexSearchMatchMode mode, string? path = null) =>
        UpdateObject(path, obj => obj[SearchMatchModeKey] = IndexSearchScope.MatchModeKey(mode));

    public static void SaveAdvancedFilter(IndexAdvancedFilterState state, string? path = null) =>
        UpdateObject(path, obj => obj[SearchAdvancedFilterKey] = state.ToJsonObject());

    public static string LoadCustomDbPath(string? path = null)
    {
        var obj = TryReadObject(path);
        return obj is null ? "" : ReadStringAllowEmpty(obj[IndexDbPathKey], "").Trim();
    }

    public static void SaveCustomDbPath(string? dbPath, string? path = null) =>
        UpdateObject(path, obj => obj[IndexDbPathKey] = (dbPath ?? "").Trim());

    public static string LoadUpdateUrl(string? path = null)
    {
        var obj = TryReadObject(path);
        return obj is null ? "" : ReadStringAllowEmpty(obj[IndexUpdateUrlKey], "").Trim();
    }

    public static void SaveUpdateUrl(string? url, string? path = null) =>
        UpdateObject(path, obj => obj[IndexUpdateUrlKey] = (url ?? "").Trim());

    public static void SaveOpenLinkProgram(string? programPath, string? path = null) =>
        UpdateObject(path, obj => obj[LinksOpenProgramKey] = (programPath ?? "").Trim());

    public static DownloadSettings LoadDownloadSettings(string? path = null, string? programDir = null)
        => ParseDownloadSettings(TryReadObject(path), programDir);

    public static bool RecordLastDownloadDir(string chosenDir, string? path = null, string? programDir = null)
    {
        if (string.IsNullOrWhiteSpace(chosenDir)) return false;
        var target = Path.GetFullPath(path ?? DefaultPath);
        lock (FileLock)
        {
            var read = ReadObjectCore(target);
            var current = ParseDownloadSettings(read.Object, programDir);
            if (!current.RememberLastDir) return false;

            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var obj = ResolveWritableObject(target, read);
            obj[DownloadSettings.DirKey] = DownloadSettings.NormalizeDir(chosenDir, DownloadSettings.DefaultDir(programDir));

            RecordWriteIoForTests();
            JsonSettingsFile.WriteAtomic(target, obj, WriteOptions);
            UpdateCacheLocked(target, obj);
            return true;
        }
    }

                                        internal static DownloadSettings ParseDownloadSettings(JsonObject? obj, string? programDir)
    {
        var defaults = DownloadSettings.CreateDefault(programDir);
        if (obj is null) return defaults;

        var raw = new DownloadSettings
        {
            Dir = ReadString(obj[DownloadSettings.DirKey], defaults.Dir),
            RememberLastDir = ReadBool(obj[DownloadSettings.RememberLastDirKey], defaults.RememberLastDir),
            Connections = ReadInt(obj[DownloadSettings.ConnectionsKey], defaults.Connections),
            Splits = ReadInt(obj[DownloadSettings.SplitsKey], defaults.Splits),
            MinSplitSize = ReadString(obj[DownloadSettings.MinSplitSizeKey], defaults.MinSplitSize),
            Concurrency = ReadInt(obj[DownloadSettings.ConcurrencyKey], defaults.Concurrency),
            SpeedLimit = ReadString(obj[DownloadSettings.SpeedLimitKey], defaults.SpeedLimit),
            PerTaskSpeedLimit = ReadString(obj[DownloadSettings.PerTaskSpeedLimitKey], defaults.PerTaskSpeedLimit),
            RetryTimes = ReadInt(obj[DownloadSettings.RetryTimesKey], defaults.RetryTimes),
            RetryWait = ReadInt(obj[DownloadSettings.RetryWaitKey], defaults.RetryWait),
            Timeout = ReadInt(obj[DownloadSettings.TimeoutKey], defaults.Timeout),
            Continue = ReadBool(obj[DownloadSettings.ContinueKey], defaults.Continue),
            ProxyMode = ReadString(obj[DownloadSettings.ProxyModeKey], defaults.ProxyMode),
            ProxyUrl = ReadString(obj[DownloadSettings.ProxyUrlKey], defaults.ProxyUrl),
            ProxyBypass = ReadStringAllowEmpty(obj[DownloadSettings.ProxyBypassKey], defaults.ProxyBypass),
            UserAgent = ReadString(obj[DownloadSettings.UserAgentKey], defaults.UserAgent),
            SessionDirMode = ReadString(obj[DownloadSettings.SessionDirModeKey], defaults.SessionDirMode),
            SessionDirCustom = ReadStringAllowEmpty(obj[DownloadSettings.SessionDirCustomKey], defaults.SessionDirCustom),
            ControlFileMode = ReadString(obj[DownloadSettings.ControlFileModeKey], defaults.ControlFileMode),
            KeepPartFiles = ReadBool(obj[DownloadSettings.KeepPartFilesKey], defaults.KeepPartFiles),
            PartTtlHours = ReadInt(obj[DownloadSettings.PartTtlHoursKey], defaults.PartTtlHours),
            SpaceMarginMB = ReadInt(obj[DownloadSettings.SpaceMarginMbKey], defaults.SpaceMarginMB),
            AutoImport = ReadBool(obj[DownloadSettings.AutoImportKey], defaults.AutoImport),
            AutoRefreshFallback = ReadBool(obj[DownloadSettings.AutoRefreshFallbackKey], defaults.AutoRefreshFallback),
            OpenFolderWhenDone = ReadBool(obj[DownloadSettings.OpenFolderWhenDoneKey], defaults.OpenFolderWhenDone),
            MaxFileSizeMB = ReadInt(obj[DownloadSettings.MaxFileSizeMbKey], defaults.MaxFileSizeMB),
        };
        return raw.Normalize(programDir);
    }

    internal static void WriteDownloadProperties(JsonObject obj, DownloadSettings normalized)
    {
        obj[DownloadSettings.DirKey] = normalized.Dir;
        obj[DownloadSettings.RememberLastDirKey] = normalized.RememberLastDir;
        obj[DownloadSettings.ConnectionsKey] = normalized.Connections;
        obj[DownloadSettings.SplitsKey] = normalized.Splits;
        obj[DownloadSettings.MinSplitSizeKey] = normalized.MinSplitSize;
        obj[DownloadSettings.ConcurrencyKey] = normalized.Concurrency;
        obj[DownloadSettings.SpeedLimitKey] = normalized.SpeedLimit;
        obj[DownloadSettings.PerTaskSpeedLimitKey] = normalized.PerTaskSpeedLimit;
        obj[DownloadSettings.RetryTimesKey] = normalized.RetryTimes;
        obj[DownloadSettings.RetryWaitKey] = normalized.RetryWait;
        obj[DownloadSettings.TimeoutKey] = normalized.Timeout;
        obj[DownloadSettings.ContinueKey] = normalized.Continue;
        obj[DownloadSettings.ProxyModeKey] = normalized.ProxyMode;
        obj[DownloadSettings.ProxyUrlKey] = normalized.ProxyUrl;
        obj[DownloadSettings.ProxyBypassKey] = normalized.ProxyBypass;
        obj[DownloadSettings.UserAgentKey] = normalized.UserAgent;
        obj[DownloadSettings.SessionDirModeKey] = normalized.SessionDirMode;
        obj[DownloadSettings.SessionDirCustomKey] = normalized.SessionDirCustom;
        obj[DownloadSettings.ControlFileModeKey] = normalized.ControlFileMode;
        obj[DownloadSettings.KeepPartFilesKey] = normalized.KeepPartFiles;
        obj[DownloadSettings.PartTtlHoursKey] = normalized.PartTtlHours;
        obj[DownloadSettings.SpaceMarginMbKey] = normalized.SpaceMarginMB;
        obj[DownloadSettings.AutoImportKey] = normalized.AutoImport;
        obj[DownloadSettings.AutoRefreshFallbackKey] = normalized.AutoRefreshFallback;
        obj[DownloadSettings.OpenFolderWhenDoneKey] = normalized.OpenFolderWhenDone;
        obj[DownloadSettings.MaxFileSizeMbKey] = normalized.MaxFileSizeMB;
    }

        private static JsonSettingsReadResult ReadObjectCore(string target)
    {
        RecordReadIoForTests();
        return JsonSettingsFile.Read(target);
    }

    private static void RefreshFileStamp(FileInfo info, out bool existed, out long length, out long writeTicks)
    {
        info.Refresh();
        existed = info.Exists;
        length = existed ? info.Length : -1;
        writeTicks = existed ? info.LastWriteTimeUtc.Ticks : -1;
    }

    internal static JsonObject? ReadObjectCachedLocked(string target, bool bypassCache)
    {
        if (!bypassCache && ObjectCache.TryGetValue(target, out var entry))
        {
            try
            {
                RefreshFileStamp(entry.Info, out var exists, out var len, out var ticks);
                if (exists == entry.Existed && len == entry.Length && ticks == entry.WriteTicks)
                    return entry.Object;
            }
            catch
            {
                // Fall through to full read on stat failure.
            }
        }

        var read = ReadObjectCore(target);
        if (!bypassCache && read.Status is JsonSettingsReadStatus.Ok or JsonSettingsReadStatus.NotFound)
        {
            UpdateCacheLocked(target, read.Object);
        }
        return read.Object;
    }

    private static void UpdateCacheLocked(string target, JsonObject? obj)
    {
        try
        {
            if (ObjectCache.TryGetValue(target, out var existing))
            {
                RefreshFileStamp(existing.Info, out var existed, out var length, out var writeTicks);
                ObjectCache[target] = new CacheEntry(existed, length, writeTicks, obj, existing.OrderNode, existing.Info);
            }
            else
            {
                while (ObjectCache.Count >= MaxCacheEntries && ObjectCacheOrder.First is { } oldest)
                {
                    ObjectCacheOrder.RemoveFirst();
                    ObjectCache.Remove(oldest.Value);
                }

                var info = new FileInfo(target);
                RefreshFileStamp(info, out var existed, out var length, out var writeTicks);
                var node = ObjectCacheOrder.AddLast(target);
                ObjectCache[target] = new CacheEntry(existed, length, writeTicks, obj, node, info);
            }
        }
        catch
        {
            RemoveFromCacheLocked(target);
        }
    }

    private static void RemoveFromCacheLocked(string target)
    {
        if (ObjectCache.Remove(target, out var removed))
            ObjectCacheOrder.Remove(removed.OrderNode);
    }

    internal static void UpdateCacheForTests(string target, JsonObject? obj)
    {
        lock (FileLock)
        {
            UpdateCacheLocked(target, obj);
        }
    }

    internal static (int CacheCount, int OrderCount) GetCacheCountsForTests()
    {
        lock (FileLock)
        {
            return (ObjectCache.Count, ObjectCacheOrder.Count);
        }
    }

    /// <summary>
    /// 读取并缓存 JSON 配置对象。
    /// <para><b>只读契约：</b>返回的是进程内缓存的可变 <see cref="JsonObject"/> 共享视图，调用方<b>不得修改</b>其内容；如需写回请使用 <see cref="UpdateObject"/>。</para>
    /// </summary>
    internal static JsonObject? TryReadObject(string? path, bool bypassCache = false)
    {
        var target = Path.GetFullPath(path ?? DefaultPath);
        lock (FileLock)
        {
            return ReadObjectCachedLocked(target, bypassCache);
        }
    }

    private static JsonObject ResolveWritableObject(string target, JsonSettingsReadResult read)
    {
        switch (read.Status)
        {
            case JsonSettingsReadStatus.Ok:
                return read.Object!;
            case JsonSettingsReadStatus.NotFound:
                return new JsonObject();
            case JsonSettingsReadStatus.Corrupt:
                if (JsonSettingsFile.BackupCorrupt(target) is null)
                    throw new IOException($"Failed to back up corrupt settings file for '{target}'.");
                return new JsonObject();
            case JsonSettingsReadStatus.IoError:
                throw read.Error ?? new IOException($"Failed to read settings file: {target}");
            default:
                throw new IOException($"Unexpected settings read state for: {target}");
        }
    }

    internal static void UpdateObject(string? path, Action<JsonObject> mutate)
    {
        var target = Path.GetFullPath(path ?? DefaultPath);
        lock (FileLock)
        {
            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var read = ReadObjectCore(target);
            var obj = ResolveWritableObject(target, read);
            mutate(obj);

            RecordWriteIoForTests();
            JsonSettingsFile.WriteAtomic(target, obj, WriteOptions);
            UpdateCacheLocked(target, obj);
        }
    }

    internal static string? ReadRawText(JsonNode? node) => node switch
    {
        null => null,
        JsonValue jv when jv.TryGetValue<string>(out var s) => s,
        _ => node.ToJsonString(),
    };

    internal static bool ReadBool(JsonNode? node, bool fallback)
    {
        if (node is not JsonValue jv) return fallback;
        if (jv.TryGetValue<bool>(out var b)) return b;
        if (jv.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed)) return parsed;
        return fallback;
    }

    internal static int ReadInt(JsonNode? node, int fallback)
    {
        if (node is not JsonValue jv) return fallback;
        if (jv.TryGetValue<int>(out var i)) return i;
        if (jv.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) return (int)l;
        if (jv.TryGetValue<string>(out var s) && int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
            return parsed;
        return fallback;
    }

    internal static string ReadString(JsonNode? node, string fallback)
    {
        if (node is not JsonValue jv) return fallback;
        if (jv.TryGetValue<string>(out var s))
            return string.IsNullOrWhiteSpace(s) ? fallback : s;
        return fallback;
    }

    internal static string ReadStringAllowEmpty(JsonNode? node, string fallback)
    {
        if (node is not JsonValue jv) return fallback;
        if (jv.TryGetValue<string>(out var s))
            return s;
        return fallback;
    }

    internal static object SyncLock => FileLock;

    public static string ResolveDefaultDbPath(string? programDir = null, string? settingsPath = null)
        => IndexImporter.ResolveStartupDbPath(null, settingsPath, programDir);
}

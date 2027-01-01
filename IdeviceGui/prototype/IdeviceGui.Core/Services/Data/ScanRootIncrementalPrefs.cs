using System.Text.Json;

namespace IdeviceGui.Services.Data;

/// <summary>
/// Per-scan-root preference for participating in startup scan and "Scan Changes" incremental scans.
/// <para>
/// - Default: every enabled scan root participates (only excluded paths are stored).<br/>
/// - Persisted under Settings key <see cref="SettingsKey"/> as a JSON array of normalized paths
///   so <c>ScanRoots</c> schema does not change.<br/>
/// - Excluded roots still participate in Settings → Troubleshooting → Full Rescan.
/// </para>
/// </summary>
internal static class ScanRootIncrementalPrefs
{
    public const string SettingsKey = "Scan.IncrementalSkippedRoots";
    public const string StartupSkippedSettingsKey = "Scan.StartupSkippedRoots";
    public const string ChangesSkippedSettingsKey = "Scan.ChangesSkippedRoots";
    public const string HiddenLibrarySettingsKey = "Library.HiddenRoots";

    public static HashSet<string> LoadSkipped(AppDatabase db)
        => Parse(SettingsStore.GetString(db, SettingsKey));

    public static HashSet<string> LoadStartupSkipped(AppDatabase db)
    {
        var raw = SettingsStore.GetString(db, StartupSkippedSettingsKey);
        return raw is null ? LoadSkipped(db) : Parse(raw);
    }

    public static HashSet<string> LoadChangesSkipped(AppDatabase db)
    {
        var raw = SettingsStore.GetString(db, ChangesSkippedSettingsKey);
        return raw is null ? LoadSkipped(db) : Parse(raw);
    }

    public static HashSet<string> LoadHiddenLibraryRoots(AppDatabase db)
        => Parse(SettingsStore.GetString(db, HiddenLibrarySettingsKey));

    /// <summary>批量快照重载：语义与 <see cref="LoadStartupSkipped(AppDatabase)"/> 一致，零额外 SQLite 查询。</summary>
    public static HashSet<string> LoadStartupSkipped(IReadOnlyDictionary<string, string?> settings)
    {
        var raw = GetRaw(settings, StartupSkippedSettingsKey);
        return raw is null ? Parse(GetRaw(settings, SettingsKey)) : Parse(raw);
    }

    /// <summary>批量快照重载：语义与 <see cref="LoadChangesSkipped(AppDatabase)"/> 一致，零额外 SQLite 查询。</summary>
    public static HashSet<string> LoadChangesSkipped(IReadOnlyDictionary<string, string?> settings)
    {
        var raw = GetRaw(settings, ChangesSkippedSettingsKey);
        return raw is null ? Parse(GetRaw(settings, SettingsKey)) : Parse(raw);
    }

    /// <summary>批量快照重载：语义与 <see cref="LoadHiddenLibraryRoots(AppDatabase)"/> 一致，零额外 SQLite 查询。</summary>
    public static HashSet<string> LoadHiddenLibraryRoots(IReadOnlyDictionary<string, string?> settings)
        => Parse(GetRaw(settings, HiddenLibrarySettingsKey));

    private static string? GetRaw(IReadOnlyDictionary<string, string?> settings, string key)
        => settings.TryGetValue(key, out var value) ? value : null;

    public static HashSet<string> Parse(string? json)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return set;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return set;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String) continue;
                var key = Normalize(item.GetString());
                if (key.Length > 0) set.Add(key);
            }
        }
        catch (JsonException)
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        return set;
    }

    public static string Format(IEnumerable<string> paths)
    {
        var normalized = paths
            .Select(Normalize)
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return JsonSerializer.Serialize(normalized);
    }

    public static bool Contains(IReadOnlySet<string> skipped, string path)
    {
        var key = Normalize(path);
        return key.Length > 0 && skipped.Contains(key);
    }

    public static void Remove(AppDatabase db, string path)
    {
        var key = Normalize(path);
        if (key.Length == 0) return;

        foreach (var settingKey in new[]
        {
            SettingsKey,
            StartupSkippedSettingsKey,
            ChangesSkippedSettingsKey,
            HiddenLibrarySettingsKey,
        })
        {
            var raw = SettingsStore.GetString(db, settingKey);
            if (raw is null) continue;
            var set = Parse(raw);
            if (!set.Remove(key)) continue;
            SettingsStore.SetString(db, settingKey, Format(set));
        }
    }

    private static string Normalize(string? path)
        => string.IsNullOrWhiteSpace(path) ? "" : ScanRootNumbers.Normalize(path);
}

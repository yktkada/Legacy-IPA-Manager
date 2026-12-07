using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using CyDownloadRefresh.Core.Resolve;
using CyDownloadRefresh.Views;

namespace CyDownloadRefresh.Infrastructure;

public sealed record TargetSettings
{
    public string ProductType { get; init; } = "iPhone4,1";
    public string IosVersion { get; init; } = "6.1.3";
    public string? BuildVersion { get; init; } = "10B329";
    public string? CfVersion { get; init; } = "793.00";
    public string? KernelVersion { get; init; } = "13.0.0";
    public IReadOnlyList<string> Arches { get; init; } = ["iphoneos-arm"];

    public TargetProfile ToProfile()
    {
        var arches = (Arches ?? [])
            .Where(arch => !string.IsNullOrWhiteSpace(arch))
            .Select(arch => arch.Trim())
            .ToArray();
        return new()
        {
            Name = $"{ProductType.Split(',')[0]} / {IosVersion}",
            ProductType = ProductType,
            IosVersion = IosVersion,
            BuildVersion = BuildVersion,
            CfVersion = CfVersion,
            KernelVersion = KernelVersion,
            Arches = arches.Length > 0 ? arches : ["iphoneos-arm"],
        };
    }

    public static TargetSettings FromProfile(TargetProfile profile) => new()
    {
        ProductType = profile.ProductType,
        IosVersion = profile.IosVersion,
        BuildVersion = profile.BuildVersion,
        CfVersion = profile.CfVersion,
        KernelVersion = profile.KernelVersion,
        Arches = profile.Arches.Count == 0 ? ["iphoneos-arm"] : profile.Arches,
    };
}

public sealed record AppSettings
{
    public string Language { get; init; } = "system";
    public string ThemeStyle { get; init; } = ThemeConfig.StyleFluent;
    public string ColorMode { get; init; } = ThemeConfig.ColorSystem;
    public bool MicaEnabled { get; init; } = true;
    public bool ClickSpringEnabled { get; init; }

    public string BaseMode { get; init; } = "preset";
    public TargetSettings Target { get; init; } = new();
    public int MaxNodes { get; init; } = 500;
    public int MaxCandidatesPerName { get; init; } = 3;
    public int HttpNoProgressSeconds { get; init; } = 30;
    public int HttpTotalMinutes { get; init; } = 10;
    public int MaxParallelDownloads { get; init; } = 4;
    public int MaxPerRepoConcurrency { get; init; } = 2;
    public bool MergeSameGroups { get; init; } = true;
    public string LibraryBundleMode { get; init; } = "collapse";
    public string LibrarySortField { get; init; } = "time";
    public bool LibrarySortDescending { get; init; } = true;
    public bool BrowseAggregateVersions { get; init; } = true;
    public string BrowseSortField { get; init; } = "name";
    public bool BrowseSortDescending { get; init; }
    public Dictionary<string, double> BrowseColumnWidths { get; init; } = new(StringComparer.Ordinal);
    public Dictionary<string, double> LibraryColumnWidths { get; init; } = new(StringComparer.Ordinal);
    public bool ShowDisabledSources { get; init; } = true;
    public bool DisabledSourcesCollapsed { get; init; }
    public bool SourcesSeeded { get; init; }
    public int BuiltInSourcesVersion { get; init; }
    public bool LogHidden { get; init; }
    public bool QueueCollapsed { get; init; }
    public double WindowWidth { get; init; } = 1220;
    public double WindowHeight { get; init; } = 780;
    public string? LastExportDirectory { get; init; }

    [JsonIgnore]
    public bool UsePresetBase => !string.Equals(BaseMode, "none", StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public TargetProfile TargetProfile => Target.ToProfile();

    internal ThemeConfig ToThemeConfig()
        => new ThemeConfig(ThemeStyle, ColorMode, MicaEnabled, ClickSpringEnabled).Normalize();

    public AppSettings Normalize()
    {
        var theme = ToThemeConfig();
        return this with
        {
            Language = UiLanguage.NormalizeSetting(Language),
            ThemeStyle = theme.Style,
            ColorMode = theme.ColorMode,
            MicaEnabled = theme.MicaEnabled,
            ClickSpringEnabled = theme.ClickSpringEnabled,
            BaseMode = string.Equals(BaseMode, "none", StringComparison.OrdinalIgnoreCase) ? "none" : "preset",
            MaxNodes = Math.Clamp(MaxNodes, 50, 5000),
            MaxCandidatesPerName = Math.Clamp(MaxCandidatesPerName, 1, 10),
            HttpNoProgressSeconds = Math.Clamp(HttpNoProgressSeconds, 5, 300),
            HttpTotalMinutes = Math.Clamp(HttpTotalMinutes, 1, 60),
            MaxParallelDownloads = Math.Clamp(MaxParallelDownloads, 1, 16),
            MaxPerRepoConcurrency = Math.Clamp(MaxPerRepoConcurrency, 1, Math.Clamp(MaxParallelDownloads, 1, 16)),
            WindowWidth = double.IsFinite(WindowWidth) ? Math.Clamp(WindowWidth, 880, 3840) : 1220,
            WindowHeight = double.IsFinite(WindowHeight) ? Math.Clamp(WindowHeight, 620, 2160) : 780,
            LibraryBundleMode = NormalizeBundleMode(LibraryBundleMode, MergeSameGroups),
            LibrarySortField = NormalizeSortField(LibrarySortField),
            BrowseSortField = NormalizeBrowseSortField(BrowseSortField),
            BrowseColumnWidths = NormalizeColumnWidths(BrowseColumnWidths),
            LibraryColumnWidths = NormalizeColumnWidths(LibraryColumnWidths),
            Target = Target ?? new TargetSettings(),
        };
    }

    private static string NormalizeBundleMode(string? mode, bool mergeSameGroups)
    {
        var lower = (mode ?? "").Trim().ToLowerInvariant();
        if (lower is "collapse" or "adjacent" or "off")
            return lower;
        return mergeSameGroups ? "collapse" : "off";
    }

    private static string NormalizeSortField(string? field)
    {
        var lower = (field ?? "").Trim().ToLowerInvariant();
        return lower is "name" or "version" or "repo" or "size" or "time" ? lower : "time";
    }

    private static string NormalizeBrowseSortField(string? field)
    {
        var lower = (field ?? "").Trim().ToLowerInvariant();
        return lower is "name" or "id" or "version" or "versions" or "section" or "minios" or "size" or "repo"
            ? lower
            : "name";
    }

    private static Dictionary<string, double> NormalizeColumnWidths(Dictionary<string, double>? widths)
    {
        var clean = new Dictionary<string, double>(StringComparer.Ordinal);
        if (widths is null) return clean;
        foreach (var (k, v) in widths)
        {
            if (string.IsNullOrWhiteSpace(k) || !double.IsFinite(v) || v < 20 || v > 1200) continue;
            clean[k.Trim()] = Math.Round(v, 1);
        }
        return clean;
    }
}

internal static class SettingsStore
{
    private static readonly Lock SaveGate = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static AppSettings Load(string settingsPath, out string? warning)
    {
        warning = null;
        if (!File.Exists(settingsPath)) return new AppSettings();

        try
        {
            var json = File.ReadAllText(settingsPath);
            var parsed = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
            return (parsed ?? new AppSettings()).Normalize();
        }
        catch (Exception ex)
        {
            var backup = Path.Combine(
                Path.GetDirectoryName(settingsPath) ?? "",
                $"settings.bad-{DateTime.Now:yyyyMMdd-HHmmss-fff}.json");
            warning = $"{ex.GetType().Name}: {ex.Message}";
            try
            {
                if (!string.IsNullOrEmpty(backup))
                    File.Copy(settingsPath, backup, overwrite: false);
            }
            catch (IOException) { /* best-effort: ignore transient backup deletion error */ }

            return new AppSettings();
        }
    }

    public static bool Save(AppSettings settings, string settingsPath, out string? error)
    {
        error = null;
        string? temp = null;
        try
        {
            var normalized = settings.Normalize();
            var json = JsonSerializer.Serialize(normalized, JsonOptions);
            lock (SaveGate)
            {
                var dir = Path.GetDirectoryName(settingsPath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                temp = $"{settingsPath}.{Guid.NewGuid():N}.tmp";
                File.WriteAllText(temp, json);
                File.Move(temp, settingsPath, overwrite: true);
                temp = null;
            }
            return true;
        }
        catch (Exception ex)
        {
            if (temp is not null)
            {
                try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best-effort: temp settings cleanup must not mask write outcome */ }
            }
            error = $"{ex.GetType().Name}: {ex.Message}";
            return false;
        }
    }
}

using System.Globalization;

namespace IdeviceShared;

/// <summary>
/// Shared binary (1024-base) byte-size formatting helpers used across all components.
/// </summary>
public static class ByteSizeFormatter
{
    private const long Kb = 1024L;
    private const long Mb = 1024L * 1024L;
    private const long Gb = 1024L * 1024L * 1024L;

    private static readonly string[] CompactUnits = ["B", "KB", "MB", "GB", "TB"];

    /// <summary>
    /// Formats bytes as value + unit parts (B integer, KB/MB <c>0.0</c>, GB <c>0.00</c>), using invariant culture.
    /// </summary>
    public static (string Value, string Unit) FormatParts(long bytes) => bytes switch
    {
        >= Gb => ((bytes / (double)Gb).ToString("0.00", CultureInfo.InvariantCulture), "GB"),
        >= Mb => ((bytes / (double)Mb).ToString("0.0", CultureInfo.InvariantCulture), "MB"),
        >= Kb => ((bytes / (double)Kb).ToString("0.0", CultureInfo.InvariantCulture), "KB"),
        _ => (bytes.ToString(CultureInfo.InvariantCulture), "B"),
    };

    /// <summary>B integer, KB/MB <c>0.0</c>, GB <c>0.00</c>.</summary>
    public static string FormatFixed1Gb2(long bytes)
    {
        var (value, unit) = FormatParts(bytes);
        return $"{value} {unit}";
    }

    /// <summary>B integer, KB <c>0.#</c>, MB/GB <c>0.##</c>.</summary>
    public static string FormatAuto(long bytes)
    {
        if (bytes < Kb) return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        if (bytes < Mb) return string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)Kb:0.#} KB");
        if (bytes < Gb) return string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)Mb:0.##} MB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)Gb:0.##} GB");
    }

    /// <summary>Scales through B / KB / MB / GB / TB with <c>0.#</c>.</summary>
    public static string FormatCompact(long bytes)
    {
        double value = bytes;
        var unit = 0;
        while (value >= Kb && unit < CompactUnits.Length - 1)
        {
            value /= Kb;
            unit++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{value:0.#} {CompactUnits[unit]}");
    }

    /// <summary>B integer, KB/MB <c>F1</c> (caps at MB).</summary>
    public static string FormatUpToMb(long bytes)
    {
        if (bytes < Kb) return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        if (bytes < Mb) return string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)Kb:F1} KB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)Mb:F1} MB");
    }

    /// <summary>Index display helper: KB <c>F0</c>, MB <c>F1</c>, GB <c>F2</c>.</summary>
    public static string FormatIndexSize(long bytes, bool exact)
    {
        var prefix = exact ? "" : "≈";
        if (bytes >= Gb) return string.Create(CultureInfo.InvariantCulture, $"{prefix}{bytes / (double)Gb:F2} GB");
        if (bytes >= Mb) return string.Create(CultureInfo.InvariantCulture, $"{prefix}{bytes / (double)Mb:F1} MB");
        return string.Create(CultureInfo.InvariantCulture, $"{prefix}{bytes / (double)Kb:F0} KB");
    }
}

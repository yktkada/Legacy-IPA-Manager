namespace IdeviceGui.ViewModels.Library;

/// <summary>
/// 架构列的显示格式化（M5-lite）：固定顺序 <c>v6 → v7 → v7f → v7s → arm64 → 未知</c>，去重。
/// GUI 的 <c>LibraryRow.FormatArch</c> 与无头 CLI 的 <c>lib list / lib inspect</c> 共用同一实现（零漂移）。
/// </summary>
internal static class ArchTextFormatter
{
    private const int CacheMaxEntries = 256;
    private static readonly char[] ArchSeparators = { ',', ';', '，', '；', ' ' };
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> ArchFormatCache = new(StringComparer.Ordinal);

    internal static string FormatArch(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (ArchFormatCache.TryGetValue(raw, out var cached)) return cached;

        var tokens = raw
            .Split(ArchSeparators, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim())
            .Where(t => t.Length > 0)
            .Select(t => t.Equals("arm64", StringComparison.OrdinalIgnoreCase)
                ? "arm64"
                : t.StartsWith("arm", StringComparison.OrdinalIgnoreCase) ? t[3..] : t)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        static int Rank(string token) => token.ToLowerInvariant() switch
        {
            "v6" => 0,
            "v7" => 1,
            "v7f" => 2,
            "v7s" => 3,
            "arm64" => 4,
            _ => 5,
        };

        tokens.Sort((left, right) =>
        {
            var rank = Rank(left).CompareTo(Rank(right));
            return rank != 0 ? rank : string.Compare(left, right, StringComparison.OrdinalIgnoreCase);
        });

        var formatted = string.Join(", ", tokens);
        if (ArchFormatCache.Count >= CacheMaxEntries) ArchFormatCache.Clear();
        ArchFormatCache.TryAdd(raw, formatted);
        return formatted;
    }

    /// <summary>
    /// 简洁模式架构显示：仅将 <c>v7 / v7f / v7s</c> 折叠去重为单个 <c>v7</c>，保留 <c>v6</c> 与 <c>arm64</c> 等其余架构。
    /// 仅用于 UI 显示，不影响筛选键、统计或兼容判定。
    /// </summary>
    internal static string SimplifyArch(string? formattedOrRaw)
    {
        var formatted = FormatArch(formattedOrRaw);
        if (formatted.Length == 0) return "";

        var parts = formatted.Split(ArchSeparators, StringSplitOptions.RemoveEmptyEntries);
        var tokens = new List<string>(parts.Length);
        var hasV7 = false;
        foreach (var part in parts)
        {
            var token = part.Trim();
            if (token.Length == 0) continue;
            if (token.Equals("v7", StringComparison.OrdinalIgnoreCase)
                || token.Equals("v7f", StringComparison.OrdinalIgnoreCase)
                || token.Equals("v7s", StringComparison.OrdinalIgnoreCase))
            {
                if (!hasV7)
                {
                    hasV7 = true;
                    tokens.Add("v7");
                }
            }
            else if (!tokens.Contains(token, StringComparer.OrdinalIgnoreCase))
            {
                tokens.Add(token);
            }
        }

        return tokens.Count == 0 ? "" : string.Join(", ", tokens);
    }
}
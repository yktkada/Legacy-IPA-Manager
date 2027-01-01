namespace IdeviceShared;

/// <summary>
/// 全仓跨组件共享的文本搜索匹配模式（单一数据源，避免各端各自维护枚举与边界语义）。
/// </summary>
public enum TextSearchMatchMode
{
    Contains,
    Prefix,
    Exact,
}

/// <summary>
/// 全仓跨组件共享的文本搜索匹配器（OrdinalIgnoreCase）。
/// 统一约定：未勾选任何搜索字段（空范围）时，由调用方按「搜全部字段」语义调用 <see cref="MatchesAny"/>。
/// </summary>
public static class TextSearchMatcher
{
    public static bool Matches(string? candidate, string? query, TextSearchMatchMode mode)
    {
        if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(query))
            return false;

        return mode switch
        {
            TextSearchMatchMode.Prefix => candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase),
            TextSearchMatchMode.Exact => string.Equals(candidate.Trim(), query.Trim(), StringComparison.OrdinalIgnoreCase),
            _ => candidate.Contains(query, StringComparison.OrdinalIgnoreCase),
        };
    }

    public static bool MatchesAny(TextSearchMatchMode mode, string? query, params string?[] candidates)
    {
        if (string.IsNullOrEmpty(query) || candidates is null || candidates.Length == 0)
            return false;

        foreach (var candidate in candidates)
        {
            if (Matches(candidate, query, mode))
                return true;
        }

        return false;
    }

    public static string ToKey(TextSearchMatchMode mode) => mode switch
    {
        TextSearchMatchMode.Exact => "exact",
        TextSearchMatchMode.Prefix => "prefix",
        _ => "contains",
    };

    public static TextSearchMatchMode ParseMode(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return TextSearchMatchMode.Contains;

        return raw.Trim().Trim('"').ToLowerInvariant() switch
        {
            "exact" => TextSearchMatchMode.Exact,
            "prefix" => TextSearchMatchMode.Prefix,
            _ => TextSearchMatchMode.Contains,
        };
    }
}

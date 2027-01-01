namespace IdeviceShared;

/// <summary>
/// 全仓跨组件共享的架构筛选包含匹配逻辑（单一数据源，防止各端漂移）。
/// </summary>
public static class ArchFilterMatcher
{
    /// <summary>
    /// 将逗号分隔的架构字符串拆分为 token，只要命中任一选中架构即返回 <see langword="true"/>。
    /// 例：<c>"v6, v7"</c> 匹配 <c>"v7"</c>，但不误匹配 <c>"v7s"</c> / <c>"v7f"</c>。
    /// </summary>
    public static bool MatchesContains(string? value, IReadOnlyCollection<string> selectedTokens)
    {
        if (selectedTokens is null || selectedTokens.Count == 0)
            return true;
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var span = value.AsSpan();
        while (span.Length > 0)
        {
            var comma = span.IndexOf(',');
            ReadOnlySpan<char> part;
            if (comma < 0)
            {
                part = span;
                span = ReadOnlySpan<char>.Empty;
            }
            else
            {
                part = span[..comma];
                span = span[(comma + 1)..];
            }

            part = part.Trim();
            if (part.IsEmpty) continue;

            foreach (var selected in selectedTokens)
            {
                if (part.Equals(selected.AsSpan(), StringComparison.OrdinalIgnoreCase))
                    return true;
            }
        }

        return false;
    }
}

/// <summary>
/// 全仓三端（主程序 / IdeviceIndex / CyDownloadRefresh）统一的右键菜单助记键（Tag）常量。
/// </summary>
public static class ContextMenuTags
{
    public const string Install = "I";
    public const string Export = "E";
    public const string ToggleExpand = "T";
    public const string OpenFolder = "O";
    public const string Copy = "C";
    public const string CopyName = "N";
    public const string CopyBundleId = "B";
    public const string CopyVersion = "V";
    public const string CopyPath = "P";
    public const string CopyRow = "R";
    public const string CopyLink = "U";
    public const string AddToGroup = "G";
    public const string NewGroup = "W";
    public const string ManageGroups = "M";
    public const string RemoveFromGroup = "K";
    public const string Refresh = "F";
    public const string MultiSelect = "L";
    public const string HideMissing = "H";
    public const string Delete = "D";
    public const string DeleteFilesAndRecords = "X";
    public const string Uninstall = "U";
    public const string Detail = "A";
    public const string Retry = "Y";
    public const string Cancel = "Q";
    public const string ResolveClosure = "S";
    public const string OpenExternalDownloader = "P";
}

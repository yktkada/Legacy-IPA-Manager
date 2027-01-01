namespace SHSHCheckerWin.Core;

/// <summary>
/// 共享 SHSH plist 数据节点探测：Cydia 与 i4 两套客户端统一使用同一实现，避免逻辑漂移。
/// </summary>
internal static class PlistDataProbe
{
    /// <summary>
    /// 校验 plist 里某个 key 后面紧跟的 &lt;data&gt; 是否有实际内容（Base64 非空），
    /// 避免只凭「出现 APTicket 字样」或空 &lt;data&gt;&lt;/data&gt; / &lt;data/&gt; 就判定成功。
    /// </summary>
    internal static bool HasNonEmptyData(string plist, string keyName)
    {
        var keyTag = "<key>" + keyName + "</key>";
        var keyIndex = plist.IndexOf(keyTag, StringComparison.Ordinal);
        if (keyIndex < 0)
            return false;

        var afterKey = keyIndex + keyTag.Length;
        while (afterKey < plist.Length && char.IsWhiteSpace(plist[afterKey]))
        {
            afterKey++;
        }

        // 严格要求紧跟 <key>...</key> 的节点以 <data> 开头，拒绝空 <data/> 或跳过其他节点误命中后文其他键的 <data>
        const string dataOpen = "<data>";
        if (afterKey + dataOpen.Length > plist.Length
            || !plist.AsSpan(afterKey, dataOpen.Length).SequenceEqual(dataOpen.AsSpan()))
        {
            return false;
        }

        var contentStart = afterKey + dataOpen.Length;
        var dataEnd = plist.IndexOf("</data>", contentStart, StringComparison.Ordinal);
        if (dataEnd < 0)
            return false;

        // Span 零拷贝扫描非空白字符，省去大段 <data> 的 Substring 分配
        var span = plist.AsSpan(contentStart, dataEnd - contentStart);
        for (var i = 0; i < span.Length; i++)
        {
            if (!char.IsWhiteSpace(span[i]))
                return true;
        }

        return false;
    }
}
namespace IdeviceShared;

/// <summary>
/// <c>ideviceinfo</c> 文本输出解析辅助（行首精确 <c>Key: </c> 前缀匹配，避免 <c>NANDInfo</c> base64 或键名包含关系误匹配）。
/// 主程序 <c>CliRunner</c> 与 <c>CyDownload.Core</c> 的 <c>ProcessDeviceToolRunner</c> 统一复用。
/// </summary>
public static class IdeviceInfoParser
{
    /// <summary>读取首个匹配 <c>Key: value</c> 行的去除首尾空白后的值；未匹配返回空串。</summary>
    public static string FindValue(IReadOnlyList<string> lines, string key)
    {
        ArgumentNullException.ThrowIfNull(lines);
        if (string.IsNullOrEmpty(key))
            return string.Empty;

        var prefix = key + ": ";
        foreach (var line in lines)
        {
            if (line is not null && line.StartsWith(prefix, StringComparison.Ordinal))
                return line[prefix.Length..].Trim();
        }
        return string.Empty;
    }

    /// <summary>
    /// 判断 <c>ideviceinfo</c> 等工具的标准错误输出是否为 lockdown SSL 握手失败（如 <c>SSL error (-5)</c>）。
    /// </summary>
    public static bool IsLockdownSslError(IReadOnlyList<string> errorLines)
    {
        ArgumentNullException.ThrowIfNull(errorLines);
        foreach (var line in errorLines)
        {
            if (string.IsNullOrEmpty(line))
                continue;
            if (line.Contains("Could not connect to lockdownd: SSL error", StringComparison.OrdinalIgnoreCase)
                || line.Contains("LOCKDOWN_E_SSL_ERROR", StringComparison.OrdinalIgnoreCase)
                || (line.Contains("lockdownd", StringComparison.OrdinalIgnoreCase)
                    && line.Contains("SSL error (-5)", StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 判断 <c>ideviceinfo -s</c> 输出是否为早期 iPhone OS 1.x 使用的 <c>ProtocolVersion: 1</c>。
    /// </summary>
    public static bool IsUnsupportedProtocolV1(IReadOnlyList<string> simpleInfoLines)
    {
        ArgumentNullException.ThrowIfNull(simpleInfoLines);
        return string.Equals(FindValue(simpleInfoLines, "ProtocolVersion"), "1", StringComparison.Ordinal);
    }
}

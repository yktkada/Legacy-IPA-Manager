using System.Security.Cryptography;
using System.Text;

namespace IdeviceShared;

/// <summary>
/// 图标缓存文件名白名单清洗单一来源（6.9 P2-1）：
/// <c>DeviceIconService</c> 读写期望路径与 <c>IdeviceIconHelper</c> 落盘命名必须逐字一致。
/// </summary>
public static class SafeIconFileName
{
    public static string Build(string? bundleId)
    {
        var raw = bundleId ?? string.Empty;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..8];
        const int maxTotalLength = 120;
        const int maxPrefixLength = maxTotalLength - 1 - 8;
        var cleaned = "icon";
        if (!string.IsNullOrWhiteSpace(raw))
        {
            Span<char> buf = stackalloc char[Math.Min(raw.Length, maxPrefixLength)];
            var len = 0;
            foreach (var ch in raw)
            {
                if (len >= maxPrefixLength) break;
                buf[len++] = (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '.' or '_' or '-')
                    ? ch
                    : '_';
            }

            var trimmed = new string(buf[..len]).Trim('.');
            if (trimmed.Length > 0) cleaned = trimmed;
        }

        return $"{cleaned}-{hash}";
    }
}

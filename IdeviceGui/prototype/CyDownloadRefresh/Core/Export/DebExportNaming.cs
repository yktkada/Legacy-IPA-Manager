using System.IO;
using System.Text;

namespace CyDownloadRefresh.Core.Export;

/// <summary>
/// 导出目录里的 `.deb` 文件命名规则：
/// <c>NN-名称_bundleid_版本_源.deb</c>（`NN` 为按依赖拓扑序补零序号，便于拖入 `Cydia/AutoInstall` 按序安装）。
/// </summary>
public static class DebExportNaming
{
    private const int MaxDisplayNameLength = 48;
    private const int MaxPackageIdLength = 64;
    private const int MaxVersionLength = 40;
    private const int MaxRepoLength = 32;

    /// <summary>构造合法且防超长路径的导出文件名。</summary>
    public static string BuildFileName(
        string orderPrefix,
        string? displayName,
        string packageId,
        string version,
        string? repo)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderPrefix);
        ArgumentException.ThrowIfNullOrWhiteSpace(packageId);

        var safeId = SanitizeSegment(packageId, MaxPackageIdLength, "pkg");
        var rawName = string.IsNullOrWhiteSpace(displayName) ? packageId : displayName;
        var safeName = SanitizeSegment(rawName, MaxDisplayNameLength, safeId);
        var safeVersion = SanitizeSegment(version, MaxVersionLength, "0");
        var safeRepo = SanitizeSegment(repo, MaxRepoLength, "unknown");

        return $"{orderPrefix}-{safeName}_{safeId}_{safeVersion}_{safeRepo}.deb";
    }

    internal static string SanitizeSegment(string? raw, int maxLength, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;

        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(Math.Min(raw.Length, maxLength));
        var lastWasSpaceOrDash = false;

        foreach (var ch in raw.Trim())
        {
            if (sb.Length >= maxLength) break;

            if (char.IsControl(ch) || Array.IndexOf(invalid, ch) >= 0)
            {
                if (!lastWasSpaceOrDash)
                {
                    sb.Append('-');
                    lastWasSpaceOrDash = true;
                }
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpaceOrDash)
                {
                    sb.Append(' ');
                    lastWasSpaceOrDash = true;
                }
                continue;
            }

            sb.Append(ch);
            lastWasSpaceOrDash = ch == '-';
        }

        var cleaned = sb.ToString().Trim().TrimEnd('.');
        return cleaned.Length == 0 ? fallback : cleaned;
    }
}

using System.Globalization;
using System.IO;
using System.Text;
using CyDownloadRefresh.Core.Deb;

namespace CyDownloadRefresh.Core.Ssh;

/// <summary>dpkg -s 解析出的单个包状态（前 4 个构造参数保持向后兼容，其余字段为可选 init 属性）。</summary>
public sealed record InstalledDebStatus(
    string PackageId,
    string Status,
    string Version,
    bool IsInstalled)
{
    public string Name { get; init; } = string.Empty;
    public string Section { get; init; } = string.Empty;
    public string Priority { get; init; } = string.Empty;
    public bool Essential { get; init; }
    public string Depends { get; init; } = string.Empty;
    public long InstalledSizeKiB { get; init; }
    public string Description { get; init; } = string.Empty;
    public string Architecture { get; init; } = string.Empty;

    /// <summary>系统基础包：Essential: yes 或 Priority: required。</summary>
    public bool IsSystemBasePackage =>
        Essential || string.Equals(Priority, "required", StringComparison.OrdinalIgnoreCase);
}

/// <summary>dpkg 包状态分类（零本地化耦合，供 UI 映射文案）。</summary>
public enum InstalledDebState
{
    Installed = 0,
    PendingConfig = 1,
    ConfigFilesOnly = 2,
    Broken = 3,
}

/// <summary>基于当前设备已装包计算出的安全安装计划（防降级、拦冲突）。</summary>
public sealed record Afc2InstallPlan(
    IReadOnlyList<Afc2TargetPackage> ToInstall,
    IReadOnlyList<string> SkippedAlreadyInstalled,
    IReadOnlyList<string> ConflictingPackages);

/// <summary>多段 `dpkg -s` 输出解析与防降级/冲突规划。</summary>
public static class DpkgStatusParser
{
    public static IReadOnlyDictionary<string, InstalledDebStatus> Parse(string dpkgOutput)
    {
        var result = new Dictionary<string, InstalledDebStatus>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(dpkgOutput))
            return result;

        var lines = new List<string>();
        var hasPackageField = false;

        void Commit()
        {
            if (lines.Count == 0)
                return;

            var fields = ParseFields(lines);
            lines.Clear();
            hasPackageField = false;

            var pkg = GetSingleLine(fields, "Package");
            if (pkg.Length == 0)
                return;

            var status = GetSingleLine(fields, "Status");
            var version = GetSingleLine(fields, "Version");
            var essentialValue = GetSingleLine(fields, "Essential");
            result[pkg] = new InstalledDebStatus(pkg, status, version, IsInstalledStatus(status))
            {
                Name = GetSingleLine(fields, "Name"),
                Section = GetSingleLine(fields, "Section"),
                Priority = GetSingleLine(fields, "Priority"),
                Essential = string.Equals(essentialValue, "yes", StringComparison.OrdinalIgnoreCase),
                Depends = GetJoinedLines(fields, "Depends"),
                InstalledSizeKiB = ParseInstalledSize(GetSingleLine(fields, "Installed-Size")),
                Description = GetDescription(fields),
                Architecture = GetSingleLine(fields, "Architecture"),
            };
        }

        using var reader = new StringReader(dpkgOutput);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0)
            {
                Commit();
                continue;
            }

            var isPackageField = IsFieldLine(line, "Package");
            if (isPackageField && hasPackageField)
                Commit();
            if (isPackageField)
                hasPackageField = true;
            lines.Add(line);
        }
        Commit();
        return result;
    }

    /// <summary>
    /// 保留每个 stanza 的原始 Debian 字段行（以 `\n` 连接、不含末尾换行），
    /// 供 PC 端重打包生成 `control` 文件时复用；键为 `Package` 字段（大小写不敏感）。
    /// </summary>
    public static IReadOnlyDictionary<string, string> ParseRawStanzas(string dpkgOutput)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(dpkgOutput))
            return result;

        var lines = new List<string>();
        var hasPackageField = false;

        void Commit()
        {
            if (lines.Count == 0)
                return;

            var fields = ParseFields(lines);
            var pkg = GetSingleLine(fields, "Package");
            if (pkg.Length > 0)
                result[pkg] = string.Join('\n', lines);
            lines.Clear();
            hasPackageField = false;
        }

        using var reader = new StringReader(dpkgOutput);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (line.Length == 0)
            {
                Commit();
                continue;
            }

            var isPackageField = IsFieldLine(line, "Package");
            if (isPackageField && hasPackageField)
                Commit();
            if (isPackageField)
                hasPackageField = true;
            lines.Add(line);
        }
        Commit();
        return result;
    }

    /// <summary>
    /// 去除 stanza 中的 `Status:` 字段（含其续行），保留其他字段原始行顺序，
    /// 输出统一以 `\n` 结尾；空 stanza 返回空字符串。
    /// </summary>
    public static string StripStatusForControl(string rawStanza)
    {
        if (string.IsNullOrWhiteSpace(rawStanza))
            return string.Empty;

        var kept = new List<string>();
        var skippingStatus = false;
        foreach (var rawLine in rawStanza.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0)
            {
                skippingStatus = false;
                continue;
            }

            if (line[0] is ' ' or '\t')
            {
                if (!skippingStatus)
                    kept.Add(line);
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon > 0 && string.Equals(line[..colon].Trim(), "Status", StringComparison.OrdinalIgnoreCase))
            {
                skippingStatus = true;
                continue;
            }

            skippingStatus = false;
            kept.Add(line);
        }

        if (kept.Count == 0)
            return string.Empty;
        return string.Join('\n', kept) + "\n";
    }

    /// <summary>
    /// 从 `Depends` 字段解析基础包 ID：去除括号版本约束、`[...]`/`&lt;...&gt;` 约束与 `:arch` 后缀，
    /// `a | b` 备选分支两侧均保留，按出现顺序去重（大小写不敏感）。
    /// </summary>
    public static IReadOnlyList<string> ExtractDependencyPackageIds(string depends)
    {
        if (string.IsNullOrWhiteSpace(depends))
            return [];

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var clause in depends.Split(','))
        {
            foreach (var alternative in clause.Split('|'))
            {
                var id = ExtractBasePackageId(alternative);
                if (id.Length > 0 && seen.Add(id))
                    result.Add(id);
            }
        }
        return result;
    }

    /// <summary>将 dpkg 状态归类；仅完整的 `install ok installed` 视为 Installed。</summary>
    public static InstalledDebState GetStatusCategory(InstalledDebStatus st)
    {
        ArgumentNullException.ThrowIfNull(st);

        var status = st.Status;
        if (IsInstalledStatus(status))
            return InstalledDebState.Installed;
        if (ContainsAny(status, "half-installed", "reinstreq"))
            return InstalledDebState.Broken;
        if (ContainsAny(status, "half-configured", "unpacked", "triggers-awaited", "triggers-pending"))
            return InstalledDebState.PendingConfig;
        if (ContainsAny(status, "config-files", "not-installed"))
            return InstalledDebState.ConfigFilesOnly;
        return InstalledDebState.Broken;
    }

    /// <summary>非正常状态判断：未安装，或处于 half-configured / half-installed / unpacked / config-files 等。</summary>
    public static bool IsHalfConfiguredOrBroken(InstalledDebStatus st)
    {
        ArgumentNullException.ThrowIfNull(st);
        return !st.IsInstalled || GetStatusCategory(st) != InstalledDebState.Installed;
    }

    public static Afc2InstallPlan BuildInstallPlan(
        IReadOnlyList<Afc2TargetPackage> targets,
        IReadOnlyDictionary<string, InstalledDebStatus> installed,
        IReadOnlyList<string> conflictIds)
    {
        var conflicts = new List<string>();
        foreach (var id in conflictIds)
        {
            if (installed.TryGetValue(id, out var st) && st.IsInstalled)
                conflicts.Add(string.IsNullOrWhiteSpace(st.Version) ? st.PackageId : $"{st.PackageId} ({st.Version})");
        }

        var toInstall = new List<Afc2TargetPackage>();
        var skipped = new List<string>();
        foreach (var target in targets)
        {
            if (installed.TryGetValue(target.PackageId, out var st) && st.IsInstalled && IsAtLeast(st.Version, target.Version))
            {
                skipped.Add($"{target.PackageId} ({st.Version})");
                continue;
            }
            toInstall.Add(target);
        }

        return new Afc2InstallPlan(toInstall, skipped, conflicts);
    }

    private static bool IsInstalledStatus(string status) =>
        string.Equals(status.Trim(), "install ok installed", StringComparison.OrdinalIgnoreCase)
        || string.Equals(status.Trim(), "hold ok installed", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsAny(string text, params string[] needles)
    {
        foreach (var needle in needles)
        {
            if (text.Contains(needle, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsFieldLine(string line, string fieldName)
    {
        if (line.Length == 0 || line[0] is ' ' or '\t')
            return false;
        var colon = line.IndexOf(':');
        return colon > 0 && string.Equals(line[..colon].Trim(), fieldName, StringComparison.OrdinalIgnoreCase);
    }

    private static Dictionary<string, List<string>> ParseFields(IReadOnlyList<string> lines)
    {
        var fields = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        string? currentKey = null;

        foreach (var line in lines)
        {
            if (line.Length == 0)
            {
                currentKey = null;
                continue;
            }

            if (line[0] is ' ' or '\t')
            {
                if (currentKey is not null && fields.TryGetValue(currentKey, out var continued))
                    continued.Add(line.Trim());
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                currentKey = null;
                continue;
            }

            var key = line[..colon].Trim();
            if (key.Length == 0)
            {
                currentKey = null;
                continue;
            }

            if (fields.ContainsKey(key))
            {
                // 重复字段：保留第一次出现的值。
                currentKey = null;
                continue;
            }

            fields[key] = [line[(colon + 1)..].Trim()];
            currentKey = key;
        }

        return fields;
    }

    private static string GetSingleLine(Dictionary<string, List<string>> fields, string key) =>
        fields.TryGetValue(key, out var values) && values.Count > 0 ? values[0] : string.Empty;

    private static string GetJoinedLines(Dictionary<string, List<string>> fields, string key)
    {
        if (!fields.TryGetValue(key, out var values) || values.Count == 0)
            return string.Empty;
        return values.Count == 1 ? values[0] : string.Join('\n', values).TrimEnd();
    }

    private static string GetDescription(Dictionary<string, List<string>> fields)
    {
        if (!fields.TryGetValue("Description", out var values) || values.Count == 0)
            return string.Empty;

        var sb = new StringBuilder();
        for (var i = 0; i < values.Count; i++)
        {
            if (i > 0)
                sb.Append('\n');
            var segment = values[i];
            if (segment == ".")
                segment = string.Empty;
            sb.Append(segment);
        }
        return sb.ToString().TrimEnd();
    }

    private static long ParseInstalledSize(string value)
    {
        if (value.Length == 0 || value[0] == '-')
            return 0;
        return long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : 0;
    }

    private static string ExtractBasePackageId(string alternative)
    {
        var span = alternative.AsSpan().TrimStart();
        var end = 0;
        while (end < span.Length)
        {
            var c = span[end];
            if (c is '(' or '[' or '<' or ':' || char.IsWhiteSpace(c))
                break;
            end++;
        }
        return span[..end].ToString();
    }

    private static bool IsAtLeast(string installedVersion, string targetVersion)
    {
        if (string.IsNullOrWhiteSpace(installedVersion))
            return false;
        if (DebianVersion.TryParse(installedVersion, out var cur) && DebianVersion.TryParse(targetVersion, out var tgt))
            return cur.CompareTo(tgt) >= 0;
        return string.Equals(installedVersion.Trim(), targetVersion.Trim(), StringComparison.OrdinalIgnoreCase);
    }
}

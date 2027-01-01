using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.Text;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Diagnostics;
using CyDownloadRefresh.Core.Fetch;

namespace CyDownloadRefresh.Core.Export;

/// <summary>打包进 <c>sshdeb.tar</c>（Cydia AutoInstall）的单条成员记录。</summary>
public sealed record AutoInstallTarEntryInfo(
    int Order,
    string SourcePath,
    string TarEntryPath,
    string? PackageId,
    string? Version,
    long SizeBytes);

/// <summary><see cref="AutoInstallTarBuilder.BuildAsync"/> 的产出结果。</summary>
public sealed record AutoInstallTarResult(
    string OutputPath,
    long TotalBytes,
    int EntryCount,
    IReadOnlyList<AutoInstallTarEntryInfo> Entries,
    IReadOnlyList<string> Warnings);

/// <summary>
/// 现场构建 Legacy iOS Kit 兼容的 <c>sshdeb.tar</c>（Cydia <c>AutoInstall</c> 集成包）：
/// <list type="bullet">
/// <item>GNU tar 格式（<c>ustar  \0</c>），根目录 <c>private/var/root/Media/Cydia/AutoInstall</c>（<c>0755</c>、<c>root:wheel</c>）；</item>
/// <item>每个 <c>.deb</c> 写入 <c>private/var/root/Media/Cydia/AutoInstall/&lt;NN&gt;-&lt;name&gt;.deb</c>（<c>0644</c>、<c>root:wheel</c>）；</item>
/// <item>自动读取 <c>control</c> 的 <c>Depends</c>/<c>Pre-Depends</c> 做拓扑排序并补零编号（防 ≥10 个时字典序乱序）；</item>
/// <item>同目录写临时文件后原子覆盖目标文件（已存在直接覆盖）。</item>
/// </list>
/// </summary>
public static class AutoInstallTarBuilder
{
    public const string DefaultOutputFileName = "sshdeb.tar";
    public const string AutoInstallDirectoryEntry = "private/var/root/Media/Cydia/AutoInstall";

    private const int MaxFileNameSegmentLength = 90;
    private const UnixFileMode Mode0755 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    private const UnixFileMode Mode0644 =
        UnixFileMode.UserRead | UnixFileMode.UserWrite |
        UnixFileMode.GroupRead |
        UnixFileMode.OtherRead;

    private static readonly DateTimeOffset FixedTimestamp = DateTimeOffset.UnixEpoch;

    private sealed class Candidate
    {
        public required int OriginalIndex { get; init; }
        public required string FullPath { get; init; }
        public required string BaseFileName { get; init; }
        public required long SizeBytes { get; init; }
        public string? PackageId { get; init; }
        public string? Version { get; init; }
        public string? Depends { get; init; }
        public string? PreDepends { get; init; }
    }

    public static async Task<AutoInstallTarResult> BuildAsync(
        IReadOnlyList<string> debPaths,
        string outputPath,
        ILogSink? log = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(debPaths);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);

        if (debPaths.Count == 0)
            throw new ArgumentException("At least one .deb file path is required.", nameof(debPaths));

        var fullOutputPath = Path.GetFullPath(outputPath);
        var outputDir = Path.GetDirectoryName(fullOutputPath);
        if (string.IsNullOrWhiteSpace(outputDir))
            throw new ArgumentException("Output path must include a directory.", nameof(outputPath));
        Directory.CreateDirectory(outputDir);

        var warnings = new List<string>();
        var candidates = new List<Candidate>(debPaths.Count);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < debPaths.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var rawPath = debPaths[i];
            if (string.IsNullOrWhiteSpace(rawPath))
                continue;

            var fullPath = Path.GetFullPath(rawPath);
            if (!seenPaths.Add(fullPath))
                continue;

            if (!File.Exists(fullPath))
                throw new FileNotFoundException($"DEB file not found: {fullPath}", fullPath);

            var fi = new FileInfo(fullPath);
            string? pkgId = null;
            string? version = null;
            try
            {
                var meta = await DebControlReader.ReadMetadataAsync(fullPath, cancellationToken).ConfigureAwait(false);
                pkgId = meta.PackageId;
                version = meta.Version;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add($"{Path.GetFileName(fullPath)}: failed to read control metadata ({ex.Message})");
            }

            DebControlReader.TryReadDepends(fullPath, out var depends, out var preDepends);

            candidates.Add(new Candidate
            {
                OriginalIndex = candidates.Count,
                FullPath = fullPath,
                BaseFileName = SanitizeDebFileName(Path.GetFileName(fullPath)),
                SizeBytes = fi.Length,
                PackageId = pkgId,
                Version = version,
                Depends = depends,
                PreDepends = preDepends,
            });
        }

        if (candidates.Count == 0)
            throw new InvalidOperationException("No valid .deb files to pack.");

        var ordered = TopologicalSort(candidates, warnings);
        var padWidth = Math.Max(2, ordered.Count.ToString(CultureInfo.InvariantCulture).Length);
        var entryInfos = new List<AutoInstallTarEntryInfo>(ordered.Count);

        var tempPath = Path.Combine(outputDir, $".sshdeb_{Guid.NewGuid():N}.tar.tmp");
        try
        {
            await using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 80 * 1024, useAsync: true))
            using (var writer = new TarWriter(fs, TarEntryFormat.Gnu, leaveOpen: true))
            {
                var dirEntry = new GnuTarEntry(TarEntryType.Directory, AutoInstallDirectoryEntry)
                {
                    Mode = Mode0755,
                    Uid = 0,
                    Gid = 0,
                    UserName = "root",
                    GroupName = "wheel",
                    ModificationTime = FixedTimestamp,
                };
                await writer.WriteEntryAsync(dirEntry, cancellationToken).ConfigureAwait(false);

                for (var i = 0; i < ordered.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var c = ordered[i];
                    var order = i + 1;
                    var prefix = order.ToString($"D{padWidth}", CultureInfo.InvariantCulture) + "-";
                    var maxNameLen = Math.Max(16, MaxFileNameSegmentLength - prefix.Length);
                    var trimmedBase = TrimBaseName(c.BaseFileName, maxNameLen);
                    var tarName = $"{AutoInstallDirectoryEntry}/{prefix}{trimmedBase}";

                    await using var src = new FileStream(c.FullPath, FileMode.Open, FileAccess.Read, FileShare.Read, 80 * 1024, useAsync: true);
                    var fileEntry = new GnuTarEntry(TarEntryType.RegularFile, tarName)
                    {
                        Mode = Mode0644,
                        Uid = 0,
                        Gid = 0,
                        UserName = "root",
                        GroupName = "wheel",
                        ModificationTime = FixedTimestamp,
                        DataStream = src,
                    };
                    await writer.WriteEntryAsync(fileEntry, cancellationToken).ConfigureAwait(false);

                    entryInfos.Add(new AutoInstallTarEntryInfo(order, c.FullPath, tarName, c.PackageId, c.Version, c.SizeBytes));
                }
            }

            File.Move(tempPath, fullOutputPath, overwrite: true);
            var outLen = new FileInfo(fullOutputPath).Length;
            log?.Write($"已打包 {entryInfos.Count} 个 deb → {fullOutputPath}（{outLen} B）");
            return new AutoInstallTarResult(fullOutputPath, outLen, entryInfos.Count, entryInfos, warnings);
        }
        catch
        {
            TryDeleteTemp(tempPath);
            throw;
        }
    }

    private static List<Candidate> TopologicalSort(List<Candidate> candidates, List<string> warnings)
    {
        if (candidates.Count <= 1)
            return candidates;

        var byPackage = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < candidates.Count; i++)
        {
            var pkg = candidates[i].PackageId;
            if (string.IsNullOrWhiteSpace(pkg)) continue;
            if (!byPackage.TryGetValue(pkg, out var list))
            {
                list = new List<int>();
                byPackage[pkg] = list;
            }
            list.Add(i);
        }

        // Edge: depIndex -> dependentIndex (dep installed before dependent)
        var dependents = new List<int>[candidates.Count];
        var indegree = new int[candidates.Count];
        for (var i = 0; i < candidates.Count; i++)
            dependents[i] = new List<int>();

        var edgeSet = new HashSet<(int Dep, int Dependent)>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            foreach (var rawField in new[] { c.PreDepends, c.Depends })
            {
                if (string.IsNullOrWhiteSpace(rawField)) continue;
                var expr = DependencyExpr.Parse(rawField);
                foreach (var clause in expr.Clauses)
                {
                    // Pick first alternative present in bundle.
                    foreach (var alt in clause.Alternatives)
                    {
                        var depPkg = alt.Name;
                        if (string.IsNullOrWhiteSpace(depPkg)) continue;
                        if (!byPackage.TryGetValue(depPkg, out var providers)) continue;
                        foreach (var depIdx in providers)
                        {
                            if (depIdx == i) continue;
                            if (edgeSet.Add((depIdx, i)))
                            {
                                dependents[depIdx].Add(i);
                                indegree[i]++;
                            }
                        }
                        break;
                    }
                }
            }
        }

        var ready = new PriorityQueue<int, int>();
        for (var i = 0; i < candidates.Count; i++)
        {
            if (indegree[i] == 0)
                ready.Enqueue(i, candidates[i].OriginalIndex);
        }

        var result = new List<Candidate>(candidates.Count);
        var placed = new bool[candidates.Count];
        while (ready.Count > 0)
        {
            var idx = ready.Dequeue();
            if (placed[idx]) continue;
            placed[idx] = true;
            result.Add(candidates[idx]);
            foreach (var next in dependents[idx])
            {
                indegree[next]--;
                if (indegree[next] == 0)
                    ready.Enqueue(next, candidates[next].OriginalIndex);
            }
        }

        if (result.Count < candidates.Count)
        {
            warnings.Add("Dependency cycle detected; remaining packages appended in original order.");
            for (var i = 0; i < candidates.Count; i++)
            {
                if (!placed[i])
                    result.Add(candidates[i]);
            }
        }

        return result;
    }

    internal static string SanitizeDebFileName(string fileName)
    {
        var name = (fileName ?? "").Trim();
        // Strip leading numeric ordering prefix (e.g. "01-", "2-") so re-packing won't produce "01-01-foo.deb".
        var start = 0;
        while (start < name.Length && char.IsAsciiDigit(name[start])) start++;
        if (start > 0 && start < name.Length && name[start] == '-')
            name = name[(start + 1)..];

        var sb = new StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '+' or '-')
                sb.Append(ch);
            else
                sb.Append('_');
        }

        var sanitized = sb.ToString().Trim('_', '.');
        if (sanitized.Length == 0)
            sanitized = "package.deb";
        else if (!sanitized.EndsWith(".deb", StringComparison.OrdinalIgnoreCase))
            sanitized += ".deb";
        return sanitized;
    }

    private static string TrimBaseName(string debFileName, int maxLength)
    {
        if (debFileName.Length <= maxLength)
            return debFileName;

        const string ext = ".deb";
        var keep = Math.Max(4, maxLength - ext.Length);
        return debFileName[..keep].TrimEnd('_', '.') + ext;
    }

    private static void TryDeleteTemp(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // ignore cleanup error
        }
    }
}

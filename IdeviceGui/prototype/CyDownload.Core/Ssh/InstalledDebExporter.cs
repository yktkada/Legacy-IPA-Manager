using System.IO;
using System.Security.Cryptography;
using System.Text;
using CyDownloadRefresh.Core.Deb;
using CyDownloadRefresh.Core.Fetch;

namespace CyDownloadRefresh.Core.Ssh;

/// <summary>已装 .deb 的导出/重打包来源。</summary>
public enum DebExportSource
{
    /// <summary>从设备 APT 缓存 `/var/cache/apt/archives/` 直接拉取的原始 .deb。</summary>
    OriginalCache = 0,

    /// <summary>PC 端通过 SSH 流式读取 control/info/tar 重新封装的 .deb。</summary>
    Repacked = 1,
}

/// <summary>单包导出结果。</summary>
public sealed record DebExportResult(
    string OutputPath,
    string FileName,
    DebExportSource Source,
    long Bytes,
    string Sha256,
    int FileCount,
    string? Warning = null);

/// <summary>导出进度快照。</summary>
public sealed record DebExportProgress(string Stage, string Message, double? Percent = null);

/// <summary>
/// PC 端已装 `.deb` 导出器（零 `redeb` / 零 `dpkg-repack` / 零设备端 `.deb` 拷贝）：
/// <list type="number">
/// <item>优先探测 `/var/cache/apt/archives/` 中的原始缓存 `.deb`，经 SFTP/`cat` 拉取并做 ar 结构校验；</item>
/// <item>未命中或损坏时回退至 PC 端流式重打包：读取 `status` 段落（去除 `Status:`）、`/var/lib/dpkg/info/&lt;pkg&gt;.list`
/// 与维护脚本/控制文件，流式 `tar -cf - -C / --no-recursion` 到 PC 端临时文件后交给 <see cref="DebPackageBuilder.BuildToFileAsync"/>；</item>
/// <item>所有临时文件落于 <c>outputDirectory</c>（严禁写 <c>%TEMP%</c>），异常/取消时清理且不覆盖已有目标文件。</item>
/// </list>
/// </summary>
public sealed class InstalledDebExporter
{
    private const int MaxControlEntryBytes = 8 * 1024 * 1024;
    private const int MaxInlineTarCommandChars = 24 * 1024;
    private const string AptArchivesDir = "/var/cache/apt/archives";

    private static readonly string[] ExtraControlFileNames =
    [
        "preinst",
        "postinst",
        "prerm",
        "postrm",
        "extrainst_",
        "config",
        "conffiles",
        "triggers",
        "shlibs",
        "templates",
        "md5sums",
    ];

    public async Task<DebExportResult> ExportAsync(
        ISshBootstrapSession session,
        InstalledDebStatus package,
        string? rawStanza,
        string outputDirectory,
        CancellationToken cancellationToken = default,
        IProgress<DebExportProgress>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(package);
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        ValidatePackageId(package.PackageId);
        if (string.IsNullOrWhiteSpace(package.Version))
            throw new ArgumentException("Package version must not be empty.", nameof(package));

        var fullOutputDir = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(fullOutputDir);

        var fileName = DebPackageBuilder.BuildControlFileName(package.PackageId, package.Version, package.Architecture);
        var outputPath = Path.Combine(fullOutputDir, fileName);

        // 1. 优先尝试 APT 缓存直拉
        progress?.Report(new DebExportProgress("cache", $"Checking APT cache for {package.PackageId}...", 10));
        var cachedResult = await TryPullFromAptCacheAsync(session, package, fileName, outputPath, fullOutputDir, cancellationToken)
            .ConfigureAwait(false);
        if (cachedResult is not null)
        {
            progress?.Report(new DebExportProgress("done", $"Exported {fileName} (original cache).", 100));
            return cachedResult;
        }

        // 2. 回退至 PC 端流式重打包
        progress?.Report(new DebExportProgress("control", $"Reading dpkg metadata for {package.PackageId}...", 25));
        var controlContent = await ResolveControlContentAsync(session, package.PackageId, rawStanza, cancellationToken)
            .ConfigureAwait(false);

        var listRes = await session.RunCommandAsync(
            $"cat -- {ShellQuote($"/var/lib/dpkg/info/{package.PackageId}.list")}",
            cancellationToken).ConfigureAwait(false);
        if (listRes.ExitCode != 0)
            throw new InvalidDataException($"Failed to read dpkg file list for {package.PackageId}: rc={listRes.ExitCode} {listRes.StdErr}".Trim());

        var relPaths = DebPackageBuilder.ParseDpkgListFile(listRes.StdOut);
        if (relPaths.Count == 0)
            throw new InvalidDataException($"Package {package.PackageId} has an empty dpkg file list; cannot repack.");

        var extraEntries = await ReadExtraControlEntriesAsync(session, package.PackageId, cancellationToken)
            .ConfigureAwait(false);

        var token = Guid.NewGuid().ToString("N");
        var dataTarTempPath = Path.Combine(fullOutputDir, $".idg_data_{token}.tar.tmp");
        var buildTempPath = Path.Combine(fullOutputDir, $".idg_deb_{token}.tmp");
        string? warning = null;

        try
        {
            progress?.Report(new DebExportProgress("tar", $"Streaming {relPaths.Count} entries for {package.PackageId}...", 50));
            var tarRes = await StreamDataTarAsync(session, relPaths, dataTarTempPath, cancellationToken)
                .ConfigureAwait(false);

            var tarInfo = new FileInfo(dataTarTempPath);
            if (!tarInfo.Exists || tarInfo.Length == 0)
                throw new InvalidDataException($"Device tar produced no data for {package.PackageId}: rc={tarRes.ExitCode} {tarRes.StdErr}".Trim());

            if (tarRes.ExitCode != 0)
            {
                if (tarRes.ExitCode == 1)
                {
                    warning = string.IsNullOrWhiteSpace(tarRes.StdErr)
                        ? "tar reported warnings (exit code 1); some files may have been missing or modified."
                        : tarRes.StdErr.Trim();
                }
                else
                {
                    throw new IOException($"Device tar failed for {package.PackageId}: rc={tarRes.ExitCode} {tarRes.StdErr}".Trim());
                }
            }

            progress?.Report(new DebExportProgress("build", $"Building {fileName}...", 80));
            await using (var tarStream = new FileStream(
                dataTarTempPath, FileMode.Open, FileAccess.Read, FileShare.Read, 80 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                var request = new DebPackageBuildRequest(
                    controlContent,
                    extraEntries,
                    tarStream,
                    DataTarIsGzipCompressed: false);
                await DebPackageBuilder.BuildToFileAsync(request, buildTempPath, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(buildTempPath, outputPath, overwrite: true);

            var fi = new FileInfo(outputPath);
            var sha256 = await ComputeSha256Async(outputPath, cancellationToken).ConfigureAwait(false);
            progress?.Report(new DebExportProgress("done", $"Exported {fileName} (repacked).", 100));
            return new DebExportResult(outputPath, fileName, DebExportSource.Repacked, fi.Length, sha256, relPaths.Count, warning);
        }
        finally
        {
            TryDeleteFile(dataTarTempPath);
            TryDeleteFile(buildTempPath);
        }
    }

    private static async Task<DebExportResult?> TryPullFromAptCacheAsync(
        ISshBootstrapSession session,
        InstalledDebStatus package,
        string fileName,
        string outputPath,
        string fullOutputDir,
        CancellationToken cancellationToken)
    {
        var candidates = BuildAptCacheCandidates(package.PackageId, package.Version, package.Architecture);
        var checkCmd = string.Join(" || ", candidates.Select(p => $"([ -f {ShellQuote(p)} ] && printf '%s\\n' {ShellQuote(p)})"));
        var probe = await session.RunCommandAsync($"sh -c {ShellQuote(checkCmd)}", cancellationToken).ConfigureAwait(false);
        if (probe.ExitCode != 0 || string.IsNullOrWhiteSpace(probe.StdOut))
            return null;

        var remotePath = probe.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        if (string.IsNullOrEmpty(remotePath)
            || !remotePath.StartsWith(AptArchivesDir + "/", StringComparison.Ordinal)
            || !remotePath.EndsWith(".deb", StringComparison.Ordinal)
            || remotePath.Contains("..", StringComparison.Ordinal))
        {
            return null;
        }

        var pullTempPath = Path.Combine(fullOutputDir, $".idg_pull_{Guid.NewGuid():N}.tmp");
        try
        {
            await session.DownloadFileAsync(remotePath, pullTempPath, cancellationToken).ConfigureAwait(false);
            var fi = new FileInfo(pullTempPath);
            if (!fi.Exists || fi.Length < 68)
                return null;

            // 使用基于可定位 FileStream 的全成员 ar 结构校验（不读入整包内容，覆盖 >256KB 截断/损坏包）
            var inspection = DebFileInspector.InspectFile(pullTempPath);
            if (!inspection.IsValid)
                return null;

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(pullTempPath, outputPath, overwrite: true);
            var sha256 = await ComputeSha256Async(outputPath, cancellationToken).ConfigureAwait(false);
            return new DebExportResult(outputPath, fileName, DebExportSource.OriginalCache, fi.Length, sha256, FileCount: 0);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
        finally
        {
            TryDeleteFile(pullTempPath);
            // 兜底清理 DownloadFileAsync 取消/异常时可能尚未退出的临时 .part
            TryDeleteMatchingPartFiles(pullTempPath);
        }
    }

    private static IReadOnlyList<string> BuildAptCacheCandidates(string packageId, string version, string architecture)
    {
        var arch = string.IsNullOrWhiteSpace(architecture) ? "iphoneos-arm" : architecture.Trim();
        var rawVer = version.Trim();
        var encodedVer = rawVer.Replace(":", "%3a", StringComparison.Ordinal);

        var list = new List<string>(4);
        void Add(string v, string a)
        {
            if (v.Any(char.IsControl) || v.Contains('/') || v.Contains('\\') || v.Contains("..", StringComparison.Ordinal))
                return;
            if (a.Any(char.IsControl) || a.Contains('/') || a.Contains('\\') || a.Contains("..", StringComparison.Ordinal))
                return;
            var path = $"{AptArchivesDir}/{packageId}_{v}_{a}.deb";
            if (!list.Contains(path, StringComparer.Ordinal))
                list.Add(path);
        }

        Add(encodedVer, arch);
        Add(rawVer, arch);
        if (!string.Equals(arch, "all", StringComparison.OrdinalIgnoreCase))
        {
            Add(encodedVer, "all");
            Add(rawVer, "all");
        }
        return list;
    }

    private static async Task<string> ResolveControlContentAsync(
        ISshBootstrapSession session,
        string packageId,
        string? rawStanza,
        CancellationToken cancellationToken)
    {
        var source = rawStanza;
        if (string.IsNullOrWhiteSpace(source))
        {
            var res = await session.RunCommandAsync($"dpkg -s -- {ShellQuote(packageId)}", cancellationToken).ConfigureAwait(false);
            if (res.ExitCode != 0 || string.IsNullOrWhiteSpace(res.StdOut))
                throw new InvalidDataException($"Failed to query dpkg status for {packageId}: rc={res.ExitCode} {res.StdErr}".Trim());
            var stanzas = DpkgStatusParser.ParseRawStanzas(res.StdOut);
            if (!stanzas.TryGetValue(packageId, out source) || string.IsNullOrWhiteSpace(source))
                throw new InvalidDataException($"Package {packageId} not found in dpkg status output.");
        }

        var control = DpkgStatusParser.StripStatusForControl(source);
        if (string.IsNullOrWhiteSpace(control))
            throw new InvalidDataException($"Control stanza for {packageId} is empty after stripping Status.");
        return control;
    }

    private static async Task<IReadOnlyList<DebBuildControlEntry>> ReadExtraControlEntriesAsync(
        ISshBootstrapSession session,
        string packageId,
        CancellationToken cancellationToken)
    {
        var probes = string.Join("; ", ExtraControlFileNames.Select(name =>
        {
            var path = $"/var/lib/dpkg/info/{packageId}.{name}";
            return $"[ -f {ShellQuote(path)} ] && printf '%s\\n' {ShellQuote(name)}";
        }));
        var existsRes = await session.RunCommandAsync($"sh -c {ShellQuote(probes + "; true")}", cancellationToken).ConfigureAwait(false);
        if (existsRes.ExitCode != 0 || string.IsNullOrWhiteSpace(existsRes.StdOut))
            return [];

        var existingNames = existsRes.StdOut
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(name => ExtraControlFileNames.Contains(name, StringComparer.Ordinal))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var entries = new List<DebBuildControlEntry>(existingNames.Count);
        foreach (var name in existingNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var remotePath = $"/var/lib/dpkg/info/{packageId}.{name}";
            using var ms = new BoundedMemoryStream(MaxControlEntryBytes);
            var res = await session.RunCommandStreamAsync($"cat -- {ShellQuote(remotePath)}", ms, cancellationToken).ConfigureAwait(false);
            if (res.ExitCode != 0)
                throw new IOException($"Failed to read control entry {name} for {packageId}: rc={res.ExitCode} {res.StdErr}".Trim());
            entries.Add(new DebBuildControlEntry(name, ms.ToArray()));
        }

        return entries;
    }

    private static async Task<SshCommandOutput> StreamDataTarAsync(
        ISshBootstrapSession session,
        IReadOnlyList<string> relPaths,
        string localTarPath,
        CancellationToken cancellationToken)
    {
        var quotedArgs = string.Join(' ', relPaths.Select(ShellQuote));
        var inlineCmd = $"tar -cf - -C / --no-recursion -- {quotedArgs}";

        await using var tarFile = new FileStream(
            localTarPath, FileMode.Create, FileAccess.Write, FileShare.None, 80 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        if (inlineCmd.Length <= MaxInlineTarCommandChars)
        {
            var res = await session.RunCommandStreamAsync(inlineCmd, tarFile, cancellationToken).ConfigureAwait(false);
            await tarFile.FlushAsync(cancellationToken).ConfigureAwait(false);
            return res;
        }

        // 超长文件列表（极少见的大主题包）：将路径清单分段写入临时文件并经 trap 删除，零 .deb 副本落设备闪存
        var remoteList = $"/tmp/idg_lst_{Guid.NewGuid():N}";
        var qList = ShellQuote(remoteList);
        try
        {
            var initRes = await session.RunCommandAsync($": > {qList}", cancellationToken).ConfigureAwait(false);
            if (initRes.ExitCode != 0)
                throw new IOException($"Failed to create remote file list: rc={initRes.ExitCode} {initRes.StdErr}".Trim());

            var chunk = new StringBuilder(16 * 1024);
            foreach (var p in relPaths)
            {
                if (chunk.Length > 0 && chunk.Length + p.Length + 4 > 16 * 1024)
                {
                    await AppendRemoteLinesAsync(session, qList, chunk.ToString(), cancellationToken).ConfigureAwait(false);
                    chunk.Clear();
                }
                chunk.Append(p).Append('\n');
            }
            if (chunk.Length > 0)
                await AppendRemoteLinesAsync(session, qList, chunk.ToString(), cancellationToken).ConfigureAwait(false);

            var tarCmd = $"tar -cf - -C / --no-recursion -T {qList}; rc=$?; rm -f {qList}; exit $rc";
            var res = await session.RunCommandStreamAsync($"sh -c {ShellQuote(tarCmd)}", tarFile, cancellationToken).ConfigureAwait(false);
            await tarFile.FlushAsync(cancellationToken).ConfigureAwait(false);
            return res;
        }
        finally
        {
            try
            {
                using var cleanupCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                await session.RunCommandAsync($"rm -f {qList}", cleanupCts.Token).ConfigureAwait(false);
            }
            catch { }
        }
    }

    private static async Task AppendRemoteLinesAsync(ISshBootstrapSession session, string quotedRemoteList, string content, CancellationToken ct)
    {
        var res = await session.RunCommandAsync($"printf '%s' {ShellQuote(content)} >> {quotedRemoteList}", ct).ConfigureAwait(false);
        if (res.ExitCode != 0)
            throw new IOException($"Failed to append remote file list: rc={res.ExitCode} {res.StdErr}".Trim());
    }

    private static void ValidatePackageId(string packageId)
    {
        if (string.IsNullOrWhiteSpace(packageId))
            throw new ArgumentException("PackageId must not be empty.", nameof(packageId));
        if (packageId.Contains("..", StringComparison.Ordinal) || packageId.StartsWith('-') || packageId.StartsWith('.'))
            throw new ArgumentException($"Unsafe PackageId '{packageId}'.", nameof(packageId));
        foreach (var ch in packageId)
        {
            var ok = (ch is >= 'a' and <= 'z')
                || (ch is >= 'A' and <= 'Z')
                || (ch is >= '0' and <= '9')
                || ch is '.' or '+' or '-';
            if (!ok)
                throw new ArgumentException($"PackageId '{packageId}' contains illegal character '{ch}'.", nameof(packageId));
        }
    }

    private static string ShellQuote(string value)
        => SshNetBootstrapSessionFactory.ShellQuote(value);

    private static async Task<string> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        await using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read, 80 * 1024, useAsync: true);
        var hash = await SHA256.HashDataAsync(fs, ct).ConfigureAwait(false);
        return Convert.ToHexStringLower(hash);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
    }

    private static void TryDeleteMatchingPartFiles(string baseTempPath)
    {
        try
        {
            var dir = Path.GetDirectoryName(baseTempPath);
            var name = Path.GetFileName(baseTempPath);
            if (string.IsNullOrEmpty(dir) || string.IsNullOrEmpty(name) || !Directory.Exists(dir))
                return;
            foreach (var part in Directory.EnumerateFiles(dir, $"{name}.*.part"))
                TryDeleteFile(part);
        }
        catch { }
    }

    /// <summary>写入即校验上限的内存流，防止异常巨大的远端控制文件撑爆内存。</summary>
    private sealed class BoundedMemoryStream(int maxBytes) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (Length + count > maxBytes)
                throw new InvalidDataException($"Stream exceeded limit of {maxBytes} bytes.");
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Length + buffer.Length > maxBytes)
                throw new InvalidDataException($"Stream exceeded limit of {maxBytes} bytes.");
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            if (Length + 1 > maxBytes)
                throw new InvalidDataException($"Stream exceeded limit of {maxBytes} bytes.");
            base.WriteByte(value);
        }
    }
}

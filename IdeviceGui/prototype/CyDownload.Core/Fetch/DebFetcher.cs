using CyDownloadRefresh.Core.Diagnostics;
using CyDownloadRefresh.Core.Index;
using CyDownloadRefresh.Core.Net;
using CyDownloadRefresh.Core.Resolve;
using System.IO;

namespace CyDownloadRefresh.Core.Fetch;

/// <summary>一次 deb 取回的结果（可能来自 pool 缓存）。</summary>
public sealed record DebFetchResult(
    ResolvedPackage Package,
    string FilePath,
    long Bytes,
    string SourceUrl,
    bool FromCache,
    DebInspection Inspection,
    string? Sha256 = null);

/// <summary>deb 取回失败（下不到 / 校验不过 / 结构不对）。**消息面向日志（英文）**，界面层按错误码本地化。</summary>
public sealed class DebFetchException : Exception
{
    public DebFetchException(string message, string url)
        : base(message) => Url = url;

    public DebFetchException(string message, string url, Exception inner)
        : base(message, inner) => Url = url;

    public string Url { get; }
}

/// <summary>取 deb 的抽象：导出器只依赖它，单测可以喂夹具。</summary>
public interface IDebSource
{
    Task<DebFetchResult> FetchAsync(
        ResolvedPackage package,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken);
}

/// <summary>
/// 把 deb 落到**内容寻址**的 pool：`pool/objects/&lt;sha256&gt;.deb`（用户口径：真实相同的文件只存一份）。
/// <para>
/// 同一份 deb 从两个源下到、或不同包字节相同，都只落一份文件；`archive_pool` 仍按
/// (包名,版本,架构,源) 记行，多行指向同一个对象。
/// </para>
/// <para>
/// 流程：先问缓存（<c>cachedFilePath</c>，由调用方用数据库里的 rel_path 给出）→ 校验通过就直接用；
/// 否则下载 → 字节数/MD5/SHA256/**deb 结构**三重校验 → 算内容 sha256 → 已存在对象就复用（不重复写）→
/// 写 `.part` 再原子改名。
/// </para>
/// </summary>
public sealed class DebFetcher : IDebSource
{
    private readonly HttpDownloader _downloader;
    private readonly HttpDownloadOptions _options;
    private readonly IReadOnlyDictionary<string, string> _repoBaseUrls;
    private readonly Func<PackageRow, string?>? _cachedFilePath;
    private readonly Action<IDisposable>? _onObjectPinned;
    private readonly ILogSink _log;

    public DebFetcher(
        HttpDownloader downloader,
        HttpDownloadOptions options,
        IReadOnlyDictionary<string, string> repoBaseUrls,
        string poolDirectory,
        ILogSink? log = null,
        Func<PackageRow, string?>? cachedFilePath = null,
        Action<IDisposable>? onObjectPinned = null)
    {
        ArgumentNullException.ThrowIfNull(downloader);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(repoBaseUrls);
        ArgumentException.ThrowIfNullOrWhiteSpace(poolDirectory);

        _downloader = downloader;
        _options = options;
        _repoBaseUrls = repoBaseUrls;
        _cachedFilePath = cachedFilePath;
        _onObjectPinned = onObjectPinned;
        PoolDirectory = Path.GetFullPath(poolDirectory);
        _log = log ?? NullLogSink.Instance;
    }

    public string PoolDirectory { get; }

    public async Task<DebFetchResult> FetchAsync(
        ResolvedPackage package,
        IProgress<DownloadProgress>? progress,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(package);

        var url = BuildUrl(package.Package);

        // ① 数据库里有记录的对象：流式校验通过就直接复用（不把整包载入内存，M6-2）
        if (_cachedFilePath?.Invoke(package.Package) is { } cachedPath)
        {
            var cachePin = _onObjectPinned is not null ? PoolStore.TryPinExistingObject(cachedPath) : null;
            var keepCachePin = false;
            try
            {
                if (cachePin is not null || (_onObjectPinned is null && File.Exists(cachedPath)))
                {
                    var cachedSize = new FileInfo(cachedPath).Length;
                    if (VerifyFile(package.Package, cachedPath, cachedSize, actualMd5: null, actualSha256: null, out var cachedInspection, out var cachedSha256) is null)
                    {
                        cachedSha256 ??= ComputeFileHashHex(cachedPath, System.Security.Cryptography.HashAlgorithmName.SHA256);
                        if (cachePin is not null)
                        {
                            _onObjectPinned!(cachePin);
                            keepCachePin = true;
                        }
                        _log.Write($"[fetch] 复用 pool：{package.PackageId} {package.Version}（{cachedSize:N0} B）");
                        return new DebFetchResult(package, cachedPath, cachedSize, url, FromCache: true, cachedInspection, Sha256: cachedSha256);
                    }

                    _log.Write($"[fetch] pool 里的 {cachedPath} 校验不过，重新下载");
                }
            }
            finally
            {
                if (!keepCachePin)
                    cachePin?.Dispose();
            }
        }

        var stageDir = Path.Combine(PoolDirectory, PoolStore.ObjectsFolder);
        Directory.CreateDirectory(stageDir);
        var stagePart = Path.Combine(stageDir, $".fetch.{Guid.NewGuid():N}.part");
        HttpDownloadResult meta;
        long totalBytes;
        string md5Hex;
        string sha256Hex;

        try
        {
            try
            {
                await using var fileStream = new FileStream(
                    stagePart, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, _options.BufferSize, useAsync: true);
                using var md5Hasher = System.Security.Cryptography.IncrementalHash.CreateHash(
                    System.Security.Cryptography.HashAlgorithmName.MD5);
                using var shaHasher = System.Security.Cryptography.IncrementalHash.CreateHash(
                    System.Security.Cryptography.HashAlgorithmName.SHA256);
                await using var sink = new HashingSinkStream(fileStream, md5Hasher, shaHasher);

                meta = await _downloader
                    .DownloadToStreamAsync(url, sink, _options, progress, cancellationToken)
                    .ConfigureAwait(false);
                await sink.FlushAsync(cancellationToken).ConfigureAwait(false);

                totalBytes = sink.BytesWritten;
                md5Hex = Convert.ToHexStringLower(md5Hasher.GetHashAndReset());
                sha256Hex = Convert.ToHexStringLower(shaHasher.GetHashAndReset());
            }
            catch (HttpDownloadException ex)
            {
                throw new DebFetchException($"download failed: {ex.Message}", url, ex);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                // totalCts 超时但调用方未取消：不要当成用户取消（审查 P2-8）
                throw new DebFetchException(
                    $"download timeout after {_options.TotalTimeout.TotalMinutes:0.#} min", url, ex);
            }

            var failure = VerifyFile(package.Package, stagePart, totalBytes, md5Hex, sha256Hex, out var inspection, out _);
            if (failure is not null)
            {
                throw new DebFetchException($"verification failed: {failure}", meta.FinalUrl);
            }

            // ② 内容寻址落盘：直接原子移动已落盘 .part 到 objects/<sha256>.deb（M6-2 / M6-6）
            string relativePath;
            string fullPath;
            bool created;
            if (_onObjectPinned is not null)
            {
                (relativePath, fullPath, created) = PoolStore.SaveFilePinned(
                    PoolDirectory, sha256Hex, stagePart, totalBytes, out var pinLease, cancellationToken);
                try
                {
                    _onObjectPinned(pinLease);
                }
                catch
                {
                    pinLease.Dispose();
                    throw;
                }
            }
            else
            {
                (relativePath, fullPath, created) = PoolStore.SaveFile(
                    PoolDirectory, sha256Hex, stagePart, totalBytes, cancellationToken);
            }

            _log.Write(
                $"[fetch] 下载完成 {package.PackageId} {package.Version}：{totalBytes:N0} B " +
                $"（{meta.Elapsed.TotalSeconds:0.0} s，控制段 {inspection.ControlCompression}，" +
                $"sha256 {sha256Hex[..12]}…，{(created ? "新对象" : "已有对象复用")}，{relativePath}）");

            return new DebFetchResult(package, fullPath, totalBytes, meta.FinalUrl, FromCache: false, inspection, Sha256: sha256Hex);
        }
        finally
        {
            try
            {
                if (File.Exists(stagePart)) File.Delete(stagePart);
            }
            catch
            {
                // 临时分片清理失败不掩盖主流程结果
            }
        }
    }

    private string BuildUrl(PackageRow package)
    {
        if (!_repoBaseUrls.TryGetValue(package.Repo, out var baseUrl))
        {
            throw new DebFetchException($"unknown repo '{package.Repo}' for {package.PackageId}", "(none)");
        }

        if (!TryBuildUrl(package, baseUrl, out var url, out var error))
        {
            throw new DebFetchException(error, "(none)");
        }

        return url;
    }

    public static bool TryBuildUrl(PackageRow package, string baseUrl, out string url, out string error)
    {
        url = "";
        error = "";
        if (string.IsNullOrWhiteSpace(package.Filename))
        {
            error = $"package {package.PackageId} has no Filename in index";
            return false;
        }

        var raw = package.Filename.Trim();
        if (raw.Contains("://", StringComparison.Ordinal)
            || raw.Contains('?', StringComparison.Ordinal)
            || raw.Contains('#', StringComparison.Ordinal)
            || raw.StartsWith('/')
            || raw.StartsWith('\\')
            || raw.Any(char.IsControl))
        {
            error = $"unsafe deb Filename '{package.Filename}'";
            return false;
        }

        var relative = raw.Replace('\\', '/');
        if (relative.StartsWith("./", StringComparison.Ordinal)) relative = relative[2..];
        if (relative.Length == 0
            || relative.StartsWith('/')
            || relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(seg => seg is "." or ".."))
        {
            error = $"unsafe relative deb Filename '{package.Filename}'";
            return false;
        }

        var combined = baseUrl.TrimEnd('/') + "/" + relative;
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var baseUri)
            || !Uri.TryCreate(combined, UriKind.Absolute, out var finalUri)
            || !string.Equals(baseUri.Host, finalUri.Host, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(baseUri.Scheme, finalUri.Scheme, StringComparison.OrdinalIgnoreCase))
        {
            error = $"invalid deb download url host/scheme for '{package.Filename}'";
            return false;
        }

        url = combined;
        return true;
    }

    /// <summary>流式校验：字节数 → MD5/SHA256 → deb 结构。返回 null 表示通过。</summary>
    private static string? VerifyFile(
        PackageRow package,
        string filePath,
        long actualLength,
        string? actualMd5,
        string? actualSha256,
        out DebInspection inspection,
        out string? computedSha256)
    {
        inspection = DebFileInspector.InspectFile(filePath);
        computedSha256 = actualSha256;

        if (package.Size is { } expectedSize && expectedSize != actualLength)
        {
            return $"size {actualLength} != index {expectedSize}";
        }

        // CY-3：池命中校验改为单趟只算一个哈希（有 SHA256 优先 SHA256，缺省才算 MD5），避免同文件读盘两遍。
        var hasSha256 = !string.IsNullOrWhiteSpace(package.Sha256);
        var hasMd5 = !string.IsNullOrWhiteSpace(package.Md5);

        if (actualSha256 is not null || actualMd5 is not null)
        {
            if (hasSha256 && actualSha256 is not null &&
                !string.Equals(actualSha256, package.Sha256!.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return $"sha256 {actualSha256} != index {package.Sha256}";
            }
            if (hasMd5 && actualMd5 is not null &&
                !string.Equals(actualMd5, package.Md5!.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return $"md5 {actualMd5} != index {package.Md5}";
            }
        }
        else if (hasSha256)
        {
            var sha = ComputeFileHashHex(filePath, System.Security.Cryptography.HashAlgorithmName.SHA256);
            computedSha256 = sha;
            if (!string.Equals(sha, package.Sha256!.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return $"sha256 {sha} != index {package.Sha256}";
            }
        }
        else if (hasMd5)
        {
            var md5 = ComputeFileHashHex(filePath, System.Security.Cryptography.HashAlgorithmName.MD5);
            if (!string.Equals(md5, package.Md5!.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return $"md5 {md5} != index {package.Md5}";
            }
        }

        if (!inspection.IsValid)
        {
            return "not a valid deb: " + inspection.Error;
        }

        return null;
    }

    private static string ComputeFileHashHex(string path, System.Security.Cryptography.HashAlgorithmName algorithm)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var hasher = System.Security.Cryptography.IncrementalHash.CreateHash(algorithm);
        var buffer = new byte[64 * 1024];
        while (true)
        {
            var read = stream.Read(buffer, 0, buffer.Length);
            if (read <= 0) break;
            hasher.AppendData(buffer, 0, read);
        }
        return Convert.ToHexStringLower(hasher.GetHashAndReset());
    }

    private sealed class HashingSinkStream(
        Stream inner,
        System.Security.Cryptography.IncrementalHash md5,
        System.Security.Cryptography.IncrementalHash sha256) : Stream
    {
        public long BytesWritten { get; private set; }
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => BytesWritten;
        public override long Position { get => BytesWritten; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            inner.Write(buffer, offset, count);
            if (count > 0)
            {
                md5.AppendData(buffer, offset, count);
                sha256.AppendData(buffer, offset, count);
                BytesWritten += count;
            }
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (!buffer.IsEmpty)
            {
                md5.AppendData(buffer.Span);
                sha256.AppendData(buffer.Span);
                BytesWritten += buffer.Length;
            }
        }
    }
}

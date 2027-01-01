namespace SHSHCheckerWin.Core;

/// <summary>一条待下载任务：显示标签 + 落盘文件名（+ 可选关联对象，如界面结果行）。</summary>
public sealed record ShshJob(string ProductType, string Ios, string FileName, object? Tag = null);

/// <summary>下载到的内容或失败原因。</summary>
public sealed record ShshContent(bool Success, string Message, byte[]? Content);

/// <summary>批量下载后保存下来的一个文件。</summary>
public sealed record ShshSaveItem(string FilePath, string ProductType, string Ios);

/// <summary>批量下载结果；<paramref name="Renamed"/> 为重名后自动加序号的个数。</summary>
public sealed record ShshBatchResult(int Succeeded, IReadOnlyList<string> Failures, IReadOnlyList<ShshSaveItem> Saved, int Renamed = 0);

/// <summary>通用批量下载器：把一组任务交给调用方提供的下载函数，逐个落盘。</summary>
public static class ShshDownloader
{
    public static async Task<ShshBatchResult> RunAsync(
        IReadOnlyList<ShshJob> jobs,
        Func<ShshJob, CancellationToken, Task<ShshContent>> download,
        string folder,
        IProgress<(int Index, int Total, string Label)>? progress = null,
        CancellationToken ct = default)
    {
        await Task.Run(() => Directory.CreateDirectory(folder), ct).ConfigureAwait(false);

        // SH-2：并发 4 下载；同名检查/预留与落盘路径加锁保证并发下不重名覆盖；结果按原任务索引排序输出。
        const int maxConcurrency = 4;
        var savedSlots = new ShshSaveItem?[jobs.Count];
        var failureSlots = new string?[jobs.Count];
        var reservedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pathLock = new object();
        var renamed = 0;
        var completed = 0;

        var indices = Enumerable.Range(0, jobs.Count);
        await Parallel.ForEachAsync(
            indices,
            new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = ct },
            async (i, token) =>
            {
                var job = jobs[i];
                ShshContent content;
                try
                {
                    content = await download(job, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failureSlots[i] = string.Format(ShshCoreText.Get("K181"), job.ProductType, job.Ios, ex.Message);
                    var done = Interlocked.Increment(ref completed);
                    progress?.Report((Math.Min(done, jobs.Count - 1), jobs.Count, $"{job.ProductType} {job.Ios}"));
                    return;
                }

                if (!content.Success || content.Content is null)
                {
                    failureSlots[i] = string.Format(ShshCoreText.Get("K182"), job.ProductType, job.Ios, content.Message);
                    var done = Interlocked.Increment(ref completed);
                    progress?.Report((Math.Min(done, jobs.Count - 1), jobs.Count, $"{job.ProductType} {job.Ios}"));
                    return;
                }

                try
                {
                    string path;
                    bool wasRenamed;
                    lock (pathLock)
                    {
                        var intended = Path.Combine(folder, job.FileName);
                        path = EnsureUniquePathLocked(intended, reservedPaths);
                        reservedPaths.Add(path);
                        wasRenamed = !string.Equals(path, intended, StringComparison.OrdinalIgnoreCase);
                    }
                    if (wasRenamed)
                        Interlocked.Increment(ref renamed);

                    await WriteFileAtomicAsync(path, content.Content, overwrite: false, token).ConfigureAwait(false);
                    savedSlots[i] = new ShshSaveItem(path, job.ProductType, job.Ios);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failureSlots[i] = ShshCoreText.Format("K052", job.ProductType, job.Ios, ex.Message);
                }

                var finished = Interlocked.Increment(ref completed);
                progress?.Report((Math.Min(finished, jobs.Count - 1), jobs.Count, $"{job.ProductType} {job.Ios}"));
            }).ConfigureAwait(false);

        var saved = new List<ShshSaveItem>(jobs.Count);
        var failures = new List<string>();
        for (var i = 0; i < jobs.Count; i++)
        {
            if (savedSlots[i] is { } s) saved.Add(s);
            if (failureSlots[i] is { } f) failures.Add(f);
        }

        return new ShshBatchResult(saved.Count, failures, saved, renamed);
    }

    private static string EnsureUniquePathLocked(string path, HashSet<string> reservedPaths)
    {
        if (!File.Exists(path) && !reservedPaths.Contains(path))
            return path;

        var directory = Path.GetDirectoryName(path) ?? ".";
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var index = 1; ; index++)
        {
            var candidate = Path.Combine(directory, $"{name} ({index}){extension}");
            if (!File.Exists(candidate) && !reservedPaths.Contains(candidate))
                return candidate;
        }
    }

    /// <summary>原子写入目标 SHSH：先落随机 `.part` 再改名，取消/失败时不留半截目标文件。</summary>
    public static async Task WriteFileAtomicAsync(
        string path,
        byte[] content,
        bool overwrite,
        CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        var partPath = $"{path}.{Guid.NewGuid():N}.part";
        try
        {
            await File.WriteAllBytesAsync(partPath, content, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            File.Move(partPath, path, overwrite);
        }
        catch
        {
            try
            {
                if (File.Exists(partPath))
                    File.Delete(partPath);
            }
            catch
            {
                // 临时分片清理失败不影响异常传递
            }

            throw;
        }
    }

    /// <summary>爱思来源的便捷入口（探针与旧调用方使用）。</summary>
    public static Task<ShshBatchResult> DownloadAllAsync(
        I4Client client,
        ulong ecid,
        IReadOnlyList<(string ProductType, string Ios)> items,
        string folder,
        string source = "i4",
        IProgress<(int Index, int Total, string Label)>? progress = null,
        CancellationToken ct = default)
    {
        var jobs = items
            .Select(item => new ShshJob(
                item.ProductType,
                item.Ios,
                I4Client.BuildShshFileName(ecid, item.ProductType, item.Ios, source)))
            .ToList();

        return RunAsync(
            jobs,
            async (job, token) =>
            {
                var result = await client.DownloadShshAsync(ecid, job.ProductType, job.Ios, token).ConfigureAwait(false);
                return new ShshContent(result.Success, result.Message, result.Content);
            },
            folder,
            progress,
            ct);
    }

    /// <summary>同名文件已存在时追加 (1)、(2)… 避免覆盖。</summary>
    public static string EnsureUniquePath(string path)
    {
        if (!File.Exists(path))
        {
            return path;
        }

        var directory = Path.GetDirectoryName(path) ?? ".";
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var index = 1; ; index++)
        {
            var candidate = Path.Combine(directory, $"{name} ({index}){extension}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
        }
    }
}

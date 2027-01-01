using System.Collections.Concurrent;
using System.IO;
using IdeviceIndex;
using LimCli.Resources;

namespace LimCli.Cli;

/// <summary>
/// 默认 index download seam：Aria2Verifier 预检 + DownloadEngine 执行，等待全部任务终态后由 await using 释放。
/// </summary>
internal static class LimIndexDefaultDownload
{
    public static async Task<LimIndexDownloadResult> RunAsync(LimIndexDownloadRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        var aria2Dir = ResolveAria2ProgramDir(request.ToolkitDirectory, request.ProgramDirectory);
        var settingsPath = Path.Combine(request.DataDirectory, "indexer.json");

        var loaded = IndexerCoreSettings.LoadDownloadSettings(settingsPath, request.ProgramDirectory);
        var settings = loaded.Normalize(request.ProgramDirectory) with
        {
            Dir = request.OutDirectory,
            Concurrency = request.Concurrency,
            Timeout = request.TimeoutSeconds,
        };

        var verify = await Aria2Verifier.VerifyAsync(aria2Dir, ct).ConfigureAwait(false);
        if (!verify.Ok)
        {
            return LimIndexDownloadResult.Failed(
                LimIndexDownloadOutcome.Aria2Unavailable,
                request.Entries.Count,
                verify.Message ?? "aria2c verification failed",
                failed: 0);
        }

        var boundary = DownloadPathPolicy.ValidateWriteDirectory(request.OutDirectory, request.ProgramDirectory, settingsPath);
        if (!boundary.Ok)
        {
            return LimIndexDownloadResult.Failed(
                LimIndexDownloadOutcome.BoundaryError,
                request.Entries.Count,
                boundary.ErrorMessage ?? request.OutDirectory,
                failed: 0);
        }

        var completions = new Dictionary<string, TaskCompletionSource<DownloadProgressSnapshot>>(StringComparer.Ordinal);
        foreach (var entry in request.Entries)
        {
            completions[entry.Id] = new TaskCompletionSource<DownloadProgressSnapshot>(
                TaskCreationOptions.RunContinuationsAsynchronously);
        }

        var progress = new InlineProgress<DownloadProgressSnapshot>(snapshot =>
        {
            if (snapshot.Status is DownloadJobStatus.Succeeded or DownloadJobStatus.Failed or DownloadJobStatus.Cancelled
                && completions.TryGetValue(snapshot.EntryId, out var tcs))
            {
                tcs.TrySetResult(snapshot);
            }
        });

        var database = new IndexDatabase(request.DbPath);
        await using var engine = new DownloadEngine(
            loadSources: id => database.GetSources(id),
            progress: progress,
            programDir: request.ProgramDirectory,
            settingsPath: settingsPath,
            preVerifiedAria2: verify,
            dataDir: request.DataDirectory,
            aria2Dir: aria2Dir);

        engine.UpdateCachedSettings(settings);
        engine.SetSessionDownloadDir(request.OutDirectory);
        engine.SetSessionOverrides(request.Concurrency, request.TimeoutSeconds);

        try
        {
            foreach (var entry in request.Entries)
            {
                ct.ThrowIfCancellationRequested();
                var row = new DownloadJobRow(entry, Array.Empty<DownloadQueueColumn>(), sourceSummary: null, targetPath: "", note: null)
                {
                    Status = DownloadJobStatus.Pending,
                };
                row.BumpGeneration();
                engine.EnqueueJob(row);
            }

            var allCompleted = Task.WhenAll(completions.Values.Select(static t => t.Task));
            var cancelSignal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = ct.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), cancelSignal);
            var finished = await Task.WhenAny(allCompleted, cancelSignal.Task).ConfigureAwait(false);
            if (finished != allCompleted || ct.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                throw new OperationCanceledException(ct);
            }

            var snapshots = await allCompleted.ConfigureAwait(false);
            var items = new List<LimIndexDownloadItemResult>(snapshots.Length);
            var failed = 0;
            var cancelled = 0;
            var firstError = "";
            foreach (var snap in snapshots)
            {
                var statusText = snap.Status.ToString().ToLowerInvariant();
                items.Add(new LimIndexDownloadItemResult(snap.EntryId, statusText, snap.TargetPath, snap.Note));
                if (snap.Status == DownloadJobStatus.Failed)
                {
                    failed++;
                    firstError = string.IsNullOrWhiteSpace(firstError) ? (snap.Note ?? "") : firstError;
                }
                else if (snap.Status == DownloadJobStatus.Cancelled)
                {
                    cancelled++;
                }
            }

            if (failed == 0 && cancelled == 0)
            {
                return new LimIndexDownloadResult(
                    LimIndexDownloadOutcome.Success,
                    snapshots.Length,
                    snapshots.Length,
                    0,
                    0,
                    "",
                    items);
            }

            if (cancelled > 0 && ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);

            var daemonFailure = snapshots.Any(s => s.Status == DownloadJobStatus.Failed
                && IsDaemonFailureNote(s.Note));
            return new LimIndexDownloadResult(
                daemonFailure ? LimIndexDownloadOutcome.Aria2Unavailable : LimIndexDownloadOutcome.NetworkOrDownloadFailed,
                snapshots.Length,
                snapshots.Count(static s => s.Status == DownloadJobStatus.Succeeded),
                failed,
                cancelled,
                string.IsNullOrWhiteSpace(firstError) ? "download failed" : firstError,
                items);
        }
        catch (OperationCanceledException)
        {
            try
            {
                await engine.ShutdownAsync(keepPartFiles: true).ConfigureAwait(false);
            }
            catch
            {
                // best-effort cleanup before propagating cancellation
            }
            throw;
        }
        catch (ArgumentException ex)
        {
            return LimIndexDownloadResult.Failed(LimIndexDownloadOutcome.BoundaryError, request.Entries.Count, ex.Message, failed: 0);
        }
        catch (InvalidOperationException ex) when (ex.Message.Contains("aria2", StringComparison.OrdinalIgnoreCase))
        {
            return LimIndexDownloadResult.Failed(LimIndexDownloadOutcome.Aria2Unavailable, request.Entries.Count, ex.Message, failed: 0);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or TimeoutException)
        {
            return LimIndexDownloadResult.Failed(LimIndexDownloadOutcome.NetworkOrDownloadFailed, request.Entries.Count, ex.Message);
        }
    }

    internal static bool IsDaemonFailureNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note))
            return false;

        if (note.Contains("aria2 RPC", StringComparison.OrdinalIgnoreCase)
            || note.Contains("aria2c", StringComparison.OrdinalIgnoreCase)
            || note.Contains("daemon", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        // 兼容本地化模板前缀匹配（如 Download_Error_DaemonFailedFormat = "aria2 RPC 启动失败：{0}"）
        var template = Strings.Download_Error_DaemonFailedFormat;
        var placeholderIndex = template.IndexOf("{0}", StringComparison.Ordinal);
        var prefix = placeholderIndex >= 0 ? template[..placeholderIndex].Trim() : template.Trim();
        return prefix.Length > 0 && note.Contains(prefix, StringComparison.OrdinalIgnoreCase);
    }

    internal static string ResolveAria2ProgramDir(string toolkitDirectory, string programDirectory)
    {
        if (!string.IsNullOrWhiteSpace(toolkitDirectory)
            && File.Exists(Path.Combine(toolkitDirectory, "aria2c.exe")))
            return toolkitDirectory;
        if (!string.IsNullOrWhiteSpace(programDirectory)
            && File.Exists(Path.Combine(programDirectory, "aria2c.exe")))
            return programDirectory;
        return string.IsNullOrWhiteSpace(toolkitDirectory) ? programDirectory : toolkitDirectory;
    }
}


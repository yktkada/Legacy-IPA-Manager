using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdeviceShared;

namespace IdeviceWeb.Pipe;

internal sealed record IndexEnqueueResult(
    bool Ok,
    bool Enqueued,
    string? Error,
    string? Title = null,
    string? Version = null);

internal sealed class IndexPipeClient
{
    public const string DefaultPipeName = "IdeviceIndex.WebDownload.v1";
    public const int ProtocolVersion = 1;
    public const int MaxFrameBytes = 65536;

    private readonly string _pipeName;
    private readonly Action<string>? _log;

    public IndexPipeClient(string? pipeName = null, Action<string>? log = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName;
        _log = log;
    }

    public async Task<IndexEnqueueResult> EnqueueAsync(string entryId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(entryId))
            return new IndexEnqueueResult(false, false, "invalid_entry_id");

        var req = new JsonObject
        {
            ["v"] = ProtocolVersion,
            ["op"] = "enqueue",
            ["entryId"] = entryId.Trim(),
        };

        try
        {
            using var client = new NamedPipeClientStream(
                ".",
                _pipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(TimeSpan.FromMilliseconds(1500));
            await client.ConnectAsync(connectCts.Token).ConfigureAwait(false);

            using var ioCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            ioCts.CancelAfter(TimeSpan.FromSeconds(10));

            var reqBytes = Encoding.UTF8.GetBytes(req.ToJsonString());
            if (reqBytes.Length > MaxFrameBytes)
                throw new InvalidOperationException("Request exceeds max frame size.");

            await PipeFrameIO.WriteBytesFrameAsync(client, reqBytes, flush: true, ioCts.Token).ConfigureAwait(false);
            var responseBytes = await PipeFrameIO.ReadFrameAsync(client, MaxFrameBytes, ioCts.Token).ConfigureAwait(false);
            if (responseBytes is null)
                return new IndexEnqueueResult(false, false, "empty_response");

            using var doc = JsonDocument.Parse(responseBytes);
            var root = doc.RootElement;
            if (!root.TryGetProperty("ok", out var okEl) || okEl.ValueKind != JsonValueKind.True)
            {
                var err = root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String
                    ? errEl.GetString()
                    : "enqueue_failed";
                return new IndexEnqueueResult(false, false, err);
            }

            var enqueued = root.TryGetProperty("enqueued", out var enqEl) && enqEl.ValueKind == JsonValueKind.True;
            var title = root.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() : null;
            var version = root.TryGetProperty("version", out var vEl) && vEl.ValueKind == JsonValueKind.String ? vEl.GetString() : null;
            return new IndexEnqueueResult(true, enqueued, null, title, version);
        }
        catch (TimeoutException)
        {
            return new IndexEnqueueResult(false, false, "index_not_running");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new IndexEnqueueResult(false, false, "index_not_running");
        }
        catch (UnauthorizedAccessException ex)
        {
            _log?.Invoke($"[Pipe] Access denied connecting to {_pipeName}: {ex.Message}");
            return new IndexEnqueueResult(false, false, "pipe_access_denied");
        }
        catch (IOException ex)
        {
            _log?.Invoke($"[Pipe] IO error on {_pipeName}: {ex.Message}");
            return new IndexEnqueueResult(false, false, "pipe_io_error");
        }
        catch (JsonException ex)
        {
            _log?.Invoke($"[Pipe] Invalid JSON from {_pipeName}: {ex.Message}");
            return new IndexEnqueueResult(false, false, "pipe_io_error");
        }
    }
}

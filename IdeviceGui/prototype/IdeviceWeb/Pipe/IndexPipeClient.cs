using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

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

            await WriteFrameAsync(client, req, ioCts.Token).ConfigureAwait(false);
            var responseBytes = await ReadFrameAsync(client, ioCts.Token).ConfigureAwait(false);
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

    private static async Task WriteFrameAsync(Stream stream, JsonObject obj, CancellationToken ct)
    {
        var jsonBytes = Encoding.UTF8.GetBytes(obj.ToJsonString());
        if (jsonBytes.Length > MaxFrameBytes)
            throw new InvalidOperationException("Request exceeds max frame size.");

        var frame = new byte[4 + jsonBytes.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), jsonBytes.Length);
        Buffer.BlockCopy(jsonBytes, 0, frame, 4, jsonBytes.Length);
        await stream.WriteAsync(frame, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<byte[]?> ReadFrameAsync(Stream stream, CancellationToken ct)
    {
        var header = new byte[4];
        if (!await TryReadExactAsync(stream, header, ct).ConfigureAwait(false))
            return null;

        var length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length <= 0 || length > MaxFrameBytes)
            return null;

        var buffer = new byte[length];
        if (!await TryReadExactAsync(stream, buffer, ct).ConfigureAwait(false))
            return null;

        return buffer;
    }

    private static async Task<bool> TryReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0) return false;
            offset += read;
        }
        return true;
    }
}

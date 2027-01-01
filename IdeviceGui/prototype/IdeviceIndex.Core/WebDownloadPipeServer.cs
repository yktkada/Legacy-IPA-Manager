using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdeviceShared;

namespace IdeviceIndex;

internal sealed record WebPipeEnqueueResult(
    bool Ok,
    bool Enqueued,
    string? Error,
    string? Title = null,
    string? Version = null);

internal interface IWebDownloadPipeHandler
{
    bool IsAria2Ready { get; }
    Task<WebPipeEnqueueResult> EnqueueByIdAsync(string entryId, CancellationToken ct);
}

/// <summary>
/// 供 IdeviceWeb 调用的同用户命名管道服务端（<c>IdeviceIndex.WebDownload.v1</c>）：
/// 仅开放 hello 与按 index.db entryId 触发下载，不接受任意 URL 或本地路径。
/// </summary>
internal sealed class WebDownloadPipeServer : IAsyncDisposable
{
    public const string DefaultPipeName = WebDownloadPipeContracts.DefaultPipeName;
    public const int ProtocolVersion = WebDownloadPipeContracts.ProtocolVersion;
    public const int MaxFrameBytes = WebDownloadPipeContracts.MaxFrameBytes;
    internal const int MaxConcurrentClients = 8;

    private readonly IWebDownloadPipeHandler _handler;
    private readonly string _pipeName;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _clientGate = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly ConcurrentDictionary<int, Task> _inFlight = new();
    private int _nextClientId;
    private Task? _acceptTask;
    private int _disposed;
    internal bool HasInFlightOnDispose { get; private set; }

    public WebDownloadPipeServer(IWebDownloadPipeHandler handler, string? pipeName = null)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName;
    }

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || _acceptTask is not null) return;
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? stream = null;
            var gateAcquired = false;
            try
            {
                await _clientGate.WaitAsync(_cts.Token).ConfigureAwait(false);
                gateAcquired = true;

                stream = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await stream.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                var connected = stream;
                stream = null;
                gateAcquired = false;

                var clientId = Interlocked.Increment(ref _nextClientId);
                var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var task = Task.Run(() => HandleClientTrackedAsync(clientId, connected, registered.Task));
                _inFlight[clientId] = task;
                registered.SetResult();
            }
            catch (OperationCanceledException)
            {
                stream?.Dispose();
                if (gateAcquired) _clientGate.Release();
                break;
            }
            catch
            {
                stream?.Dispose();
                if (gateAcquired) _clientGate.Release();
                try
                {
                    await Task.Delay(200, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    private async Task HandleClientTrackedAsync(int clientId, NamedPipeServerStream stream, Task registered)
    {
        try
        {
            await registered.ConfigureAwait(false);
            await HandleClientAsync(stream).ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(clientId, out _);
            await stream.DisposeAsync().ConfigureAwait(false);
            try { _clientGate.Release(); } catch (ObjectDisposedException) { /* best-effort: disposing */ }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream stream)
    {
        using var reqCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        reqCts.CancelAfter(WebDownloadPipeContracts.ServerRequestIoTimeout);

        try
        {
            var payload = await PipeFrameIO.ReadFrameAsync(stream, MaxFrameBytes, reqCts.Token).ConfigureAwait(false);
            if (payload is null) return;

            var response = await ProcessRequestAsync(payload, reqCts.Token).ConfigureAwait(false);
            await PipeFrameIO.WriteJsonFrameAsync(
                stream,
                response,
                MaxFrameBytes,
                static () => ErrorObject("response_too_large"),
                flush: true,
                reqCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Short-lived pipe client error must not escape.
        }
    }

    private async Task<JsonObject> ProcessRequestAsync(byte[] payload, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(payload, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException)
        {
            return ErrorObject("invalid_json");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ErrorObject("invalid_request");

            var version = root.TryGetProperty("v", out var vEl) && vEl.TryGetInt32(out var v) ? v : 0;
            if (version != ProtocolVersion)
                return ErrorObject("protocol_mismatch");

            var op = root.TryGetProperty("op", out var opEl) && opEl.ValueKind == JsonValueKind.String
                ? opEl.GetString()
                : null;

            switch (op)
            {
                case "hello":
                    return new JsonObject
                    {
                        ["v"] = ProtocolVersion,
                        ["ok"] = true,
                        ["protocol"] = ProtocolVersion,
                        ["aria2Ready"] = _handler.IsAria2Ready,
                    };

                case "enqueue":
                {
                    if (!root.TryGetProperty("entryId", out var idEl) || idEl.ValueKind != JsonValueKind.String)
                        return ErrorObject("invalid_request");

                    var entryId = idEl.GetString();
                    if (string.IsNullOrWhiteSpace(entryId))
                        return ErrorObject("invalid_request");

                    var res = await _handler.EnqueueByIdAsync(entryId.Trim(), ct).ConfigureAwait(false);
                    if (!res.Ok)
                        return ErrorObject(res.Error ?? "enqueue_failed");

                    return new JsonObject
                    {
                        ["v"] = ProtocolVersion,
                        ["ok"] = true,
                        ["enqueued"] = res.Enqueued,
                        ["title"] = res.Title ?? "",
                        ["version"] = res.Version ?? "",
                    };
                }

                default:
                    return ErrorObject("unsupported_op");
            }
        }
    }

    private static JsonObject ErrorObject(string error) => new()
    {
        ["v"] = ProtocolVersion,
        ["ok"] = false,
        ["error"] = error,
    };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();

        if (_acceptTask is not null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { /* best-effort: pipe accept loop or delayed CTS cleanup */ }
        }

        var pending = _inFlight.Values.ToArray();
        if (pending.Length > 0)
        {
            try
            {
                var all = Task.WhenAll(pending);
                var finished = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(2))).ConfigureAwait(false);
                if (!ReferenceEquals(finished, all))
                {
                    HasInFlightOnDispose = true;
                    _ = all.ContinueWith(
                        static (t, state) =>
                        {
                            _ = t.Exception;
                            var (cts, gate) = ((CancellationTokenSource, SemaphoreSlim))state!;
                            try { cts.Dispose(); } catch { /* best-effort: pipe accept loop or delayed CTS cleanup */ }
                            try { gate.Dispose(); } catch { /* best-effort: pipe accept loop or delayed gate cleanup */ }
                        },
                        (_cts, _clientGate),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    return;
                }
            }
            catch { /* best-effort: pipe accept loop or delayed CTS cleanup */ }
        }

        _cts.Dispose();
        _clientGate.Dispose();
    }
}

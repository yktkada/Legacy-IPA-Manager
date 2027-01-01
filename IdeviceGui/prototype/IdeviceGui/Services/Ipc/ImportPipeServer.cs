using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using IdeviceGui.Services.Scanning;
using IdeviceShared;

namespace IdeviceGui.Services.Ipc;

internal sealed record PipeHelloInfo(
    string AppVersion,
    int Protocol,
    string LibraryPath,
    IReadOnlyList<string> Roots);

internal sealed record PipeRefreshInfo(
    bool Ok,
    int Added,
    string Summary,
    string? Error = null);

internal interface IImportPipeHandler
{
    PipeHelloInfo GetHelloInfo();
    Task<PipeRefreshInfo> RefreshAsync(CancellationToken ct);
    Task<ImportFileResult> ImportFileAsync(string path, CancellationToken ct);
}

/// <summary>
/// 主程序本地命名管道服务端（<c>IdeviceGui.Import.v1</c>，docs/12 §3.2 / §3.3 / §3.5）：
/// 仅接受同用户本地连接，one-shot 短连接，只开放 hello / refresh / import 三个操作。
/// </summary>
internal sealed class ImportPipeServer : IAsyncDisposable
{
    public const string DefaultPipeName = "IdeviceGui.Import.v1";
    public const int ProtocolVersion = 1;
    public const int MaxFrameBytes = 65536;
    public const int MaxConcurrentClients = 16;
    private static readonly TimeSpan RequestIoTimeout = TimeSpan.FromSeconds(120);
    // P2-A1：超时错误帧必须用独立短超时写回（请求令牌此时已被 CancelAfter 取消，复用必然写不出去）
    private static readonly TimeSpan TimeoutResponseWriteBudget = TimeSpan.FromSeconds(2);
    // P2-A1：权限受限等临时异常不永久杀死监听循环，退避后重试
    private static readonly TimeSpan AcceptRetryBackoff = TimeSpan.FromMilliseconds(500);

    private readonly IImportPipeHandler _handler;
    private readonly string _pipeName;
    private readonly Action<string>? _log;
    private readonly TimeSpan _requestIoTimeout;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _clientSlots = new(MaxConcurrentClients, MaxConcurrentClients);
    private readonly ConcurrentDictionary<int, Task> _inFlight = new();
    private int _nextClientId;
    private Task? _acceptTask;
    private int _disposed;

    public ImportPipeServer(
        IImportPipeHandler handler,
        string? pipeName = null,
        Action<string>? log = null,
        TimeSpan? requestIoTimeout = null)
    {
        _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? DefaultPipeName : pipeName;
        _log = log;
        _requestIoTimeout = requestIoTimeout is { } t && t > TimeSpan.Zero ? t : RequestIoTimeout;
    }

    public string PipeName => _pipeName;

    public bool HasInFlightRequests => !_inFlight.IsEmpty;

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || _acceptTask is not null) return;
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            var slotAcquired = false;
            NamedPipeServerStream? stream = null;
            try
            {
                await _clientSlots.WaitAsync(_cts.Token).ConfigureAwait(false);
                slotAcquired = true;

                stream = CreateServerStream();
                await stream.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);

                var connected = stream;
                stream = null; // 移交给客户端任务释放
                var clientId = Interlocked.Increment(ref _nextClientId);
                // 先登记 _inFlight 再放行任务移除，消除短请求提前结束导致 _inFlight 残留的竞态
                var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var clientTask = Task.Run(() => HandleClientTrackedAsync(clientId, connected, registered.Task));
                slotAcquired = false; // 槽位所有权已随 connected 移交给 HandleClientTrackedAsync
                _inFlight[clientId] = clientTask;
                registered.SetResult();
            }
            catch (OperationCanceledException)
            {
                stream?.Dispose();
                if (slotAcquired) _clientSlots.Release();
                break;
            }
            catch (UnauthorizedAccessException ex)
            {
                stream?.Dispose();
                if (slotAcquired) _clientSlots.Release();
                _log?.Invoke($"IPC 管道权限受限（同用户不同完整性级别或 ACL 拒绝）：{ex.Message}");
                // P2-A1：权限类临时异常退避重试，避免一次瞬时失败就永久停掉整个监听循环
                try
                {
                    await Task.Delay(AcceptRetryBackoff, _cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
            catch (Exception ex)
            {
                stream?.Dispose();
                if (slotAcquired) _clientSlots.Release();
                _log?.Invoke($"IPC 管道监听异常：{ex.GetType().Name}: {ex.Message}");
                try
                {
                    await Task.Delay(100, _cts.Token).ConfigureAwait(false);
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
            // P2-A1：槽位归还必须放进可靠 finally——即使 DisposeAsync 抛异常也不泄漏信号量；
            // 顺序上先归还槽位再从 _inFlight 移除，避免 DisposeAsync 看到空表后抢先 Dispose 信号量。
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"IPC 客户端管道释放异常：{ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                try
                {
                    _clientSlots.Release();
                }
                catch (ObjectDisposedException)
                {
                    // 服务整体关闭时信号量可能已释放
                }

                _inFlight.TryRemove(clientId, out _);
            }
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream stream)
    {
        if (Volatile.Read(ref _disposed) != 0 || _cts.IsCancellationRequested) return;
        CancellationTokenSource reqCts;
        try
        {
            reqCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        }
        catch (ObjectDisposedException)
        {
            return;
        }
        using var _ = reqCts;
        reqCts.CancelAfter(_requestIoTimeout);
        var ct = reqCts.Token;

        JsonObject response;
        var timedOut = false;
        try
        {
            var payload = await PipeFrameIO.ReadFrameAsync(stream, MaxFrameBytes, ct).ConfigureAwait(false);
            if (payload is null)
            {
                response = ErrorObject("invalid_request");
            }
            else
            {
                response = await DispatchAsync(payload, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
        {
            timedOut = true;
            response = ErrorObject("timeout");
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _log?.Invoke($"IPC 请求处理异常：{ex.GetType().Name}: {ex.Message}");
            response = ErrorObject("invalid_request");
        }

        try
        {
            if (timedOut)
            {
                // P2-A1：请求令牌已被超时取消，timeout 错误帧改用独立短超时写回，确保客户端能收到响应
                using var timeoutWriteCts = new CancellationTokenSource(TimeoutResponseWriteBudget);
                await PipeFrameIO.WriteJsonFrameAsync(
                    stream,
                    response,
                    MaxFrameBytes,
                    static () => ErrorObject("invalid_request"),
                    flush: true,
                    timeoutWriteCts.Token).ConfigureAwait(false);
            }
            else
            {
                await PipeFrameIO.WriteJsonFrameAsync(
                    stream,
                    response,
                    MaxFrameBytes,
                    static () => ErrorObject("invalid_request"),
                    flush: true,
                    ct).ConfigureAwait(false);
            }
        }
        catch
        {
            // 客户端提前断开或独立写回超时时忽略写回异常
        }
    }

    private async Task<JsonObject> DispatchAsync(byte[] utf8Json, CancellationToken ct)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(utf8Json, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch
        {
            return ErrorObject("invalid_request");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ErrorObject("invalid_request");

            if (!root.TryGetProperty("v", out var versionEl) ||
                versionEl.ValueKind != JsonValueKind.Number ||
                !versionEl.TryGetInt32(out var version) ||
                version != ProtocolVersion)
            {
                return ErrorObject("protocol_mismatch");
            }

            if (!root.TryGetProperty("op", out var opEl) || opEl.ValueKind != JsonValueKind.String)
                return ErrorObject("invalid_request");

            var op = opEl.GetString()?.Trim();
            switch (op)
            {
                case "hello":
                {
                    var info = _handler.GetHelloInfo();
                    var rootsArray = new JsonArray();
                    foreach (var r in info.Roots)
                        rootsArray.Add(r);

                    return new JsonObject
                    {
                        ["v"] = ProtocolVersion,
                        ["ok"] = true,
                        ["app"] = info.AppVersion,
                        ["protocol"] = info.Protocol,
                        ["library"] = info.LibraryPath,
                        ["roots"] = rootsArray,
                    };
                }

                case "refresh":
                {
                    var res = await _handler.RefreshAsync(ct).ConfigureAwait(false);
                    if (!res.Ok)
                        return ErrorObject(res.Error ?? "busy");

                    return new JsonObject
                    {
                        ["v"] = ProtocolVersion,
                        ["ok"] = true,
                        ["added"] = res.Added,
                        ["summary"] = res.Summary,
                    };
                }

                case "import":
                {
                    if (!root.TryGetProperty("path", out var pathEl) || pathEl.ValueKind != JsonValueKind.String)
                        return ErrorObject("invalid_request");

                    var path = pathEl.GetString();
                    if (string.IsNullOrWhiteSpace(path))
                        return ErrorObject("invalid_request");

                    var res = await _handler.ImportFileAsync(path, ct).ConfigureAwait(false);
                    if (!res.Ok)
                        return ErrorObject(res.Error ?? "parse_failed");

                    return new JsonObject
                    {
                        ["v"] = ProtocolVersion,
                        ["ok"] = true,
                        ["packageId"] = res.PackageId,
                        ["bundleId"] = res.BundleId ?? "",
                        ["name"] = res.Name ?? "",
                        ["version"] = res.Version ?? "",
                    };
                }

                default:
                    return ErrorObject("invalid_request");
            }
        }
    }

    /// <summary>
    /// 创建本地命名管道实例。保持 <see cref="PipeOptions.CurrentUserOnly"/> 以强制同用户隔离；
    /// 若主程序以管理员提权启动而客户端未提权，Windows 默认完整性级别会拒绝跨级别连接（客户端需匹配权限）。
    /// </summary>
    private NamedPipeServerStream CreateServerStream() => new(
        _pipeName,
        PipeDirection.InOut,
        MaxConcurrentClients,
        PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private static JsonObject ErrorObject(string errorCode) => new()
    {
        ["v"] = ProtocolVersion,
        ["ok"] = false,
        ["error"] = errorCode,
    };

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _cts.Cancel();

        if (_acceptTask is not null)
        {
            try
            {
                await _acceptTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // 关闭管道接受循环不抛异常
            }
        }

        var remaining = _inFlight.Values.ToArray();
        if (remaining.Length > 0)
        {
            try
            {
                await Task.WhenAll(remaining).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
                // 关闭在途请求不抛异常
            }
        }

        if (_inFlight.IsEmpty && (_acceptTask is null || _acceptTask.IsCompleted))
        {
            _clientSlots.Dispose();
            _cts.Dispose();
        }
    }
}

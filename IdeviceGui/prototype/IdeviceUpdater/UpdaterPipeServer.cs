using System.Collections.Concurrent;
using System.IO;
using System.IO.Pipes;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace IdeviceUpdater;

/// <summary>
/// 独立更新器命名管道服务端（<c>IdeviceGui.Updater.v1</c>，docs/18 §3）：
/// 仅同用户可连接，负责序列化读写 <c>updater.json</c>、单飞执行 HTTP 版本检查、空闲自动退出。
/// </summary>
internal sealed class UpdaterPipeServer : IAsyncDisposable
{
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(3);
    public static readonly TimeSpan DefaultClientReadTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _pipeName;
    private readonly string? _settingsPath;
    private readonly TimeSpan _idleTimeout;
    private readonly TimeSpan _clientReadTimeout;
    private readonly Func<UpdaterConfig, CancellationToken, Task<UpdaterCheckResult>> _checkFunc;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Action? _onIdleTimeout;
    private readonly Action? _onAcceptFatal;
    private const int MaxConsecutiveAcceptFailures = 5;
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<int, Task> _inFlight = new();
    private readonly SemaphoreSlim _checkGate = new(1, 1);
    private Task<UpdaterPersistedDocument>? _inFlightCheckTask;
    private Task? _acceptTask;
    private Task? _idleWatchTask;
    private int _nextClientId;
    private long _lastActivityTick;
    private int _disposed;

    public UpdaterPipeServer(
        string? pipeName = null,
        string? settingsPath = null,
        TimeSpan? idleTimeout = null,
        Func<UpdaterConfig, CancellationToken, Task<UpdaterCheckResult>>? checkFunc = null,
        Func<DateTimeOffset>? utcNow = null,
        Action? onIdleTimeout = null,
        Action? onAcceptFatal = null,
        TimeSpan? clientReadTimeout = null)
    {
        _pipeName = string.IsNullOrWhiteSpace(pipeName) ? UpdaterClient.DefaultPipeName : pipeName.Trim();
        _settingsPath = settingsPath;
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
        _clientReadTimeout = clientReadTimeout.HasValue && clientReadTimeout.Value > TimeSpan.Zero
            ? clientReadTimeout.Value
            : DefaultClientReadTimeout;
        _checkFunc = checkFunc ?? ((cfg, ct) => AppUpdateChecker.CheckForUpdatesAsync(cfg, ct: ct));
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _onIdleTimeout = onIdleTimeout;
        _onAcceptFatal = onAcceptFatal;
        _lastActivityTick = Environment.TickCount64;
    }

    public string PipeName => _pipeName;

    public void Start()
    {
        if (Volatile.Read(ref _disposed) != 0 || _acceptTask is not null)
            return;
        TouchActivity();
        _acceptTask = Task.Run(AcceptLoopAsync);
        if (_idleTimeout > TimeSpan.Zero && _idleTimeout != Timeout.InfiniteTimeSpan)
            _idleWatchTask = Task.Run(IdleWatchLoopAsync);
    }

    private void TouchActivity()
        => Interlocked.Exchange(ref _lastActivityTick, Environment.TickCount64);

    private async Task IdleWatchLoopAsync()
    {
        var checkInterval = TimeSpan.FromMilliseconds(
            Math.Clamp((long)_idleTimeout.TotalMilliseconds / 4, 50, 5000));

        while (!_cts.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(checkInterval, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (!_inFlight.IsEmpty || Volatile.Read(ref _inFlightCheckTask) is { IsCompleted: false })
            {
                TouchActivity();
                continue;
            }

            var elapsedMs = Environment.TickCount64 - Interlocked.Read(ref _lastActivityTick);
            if (elapsedMs >= _idleTimeout.TotalMilliseconds)
            {
                _cts.Cancel();
                _onIdleTimeout?.Invoke();
                break;
            }
        }
    }

    private async Task AcceptLoopAsync()
    {
        var consecutiveFailures = 0;
        while (!_cts.IsCancellationRequested)
        {
            NamedPipeServerStream? stream = null;
            try
            {
                stream = new NamedPipeServerStream(
                    _pipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

                await stream.WaitForConnectionAsync(_cts.Token).ConfigureAwait(false);
                consecutiveFailures = 0;
                TouchActivity();

                var connected = stream;
                stream = null;
                var clientId = Interlocked.Increment(ref _nextClientId);
                var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var clientTask = Task.Run(() => HandleClientTrackedAsync(clientId, connected, registered.Task));
                _inFlight[clientId] = clientTask;
                registered.SetResult();
            }
            catch (OperationCanceledException)
            {
                stream?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                stream?.Dispose();
                consecutiveFailures++;
                UpdaterSettings.WriteCrashLog("UpdaterPipeServer.Accept", ex);
                if (consecutiveFailures >= MaxConsecutiveAcceptFailures)
                {
                    _cts.Cancel();
                    _onAcceptFatal?.Invoke();
                    break;
                }

                try
                {
                    await Task.Delay(Math.Min(2000, 200 * consecutiveFailures), _cts.Token).ConfigureAwait(false);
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
            TouchActivity();
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task HandleClientAsync(NamedPipeServerStream stream)
    {
        try
        {
            byte[]? reqBytes;
            using (var readCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token))
            {
                readCts.CancelAfter(_clientReadTimeout);
                try
                {
                    reqBytes = await UpdaterClient.ReadFrameAsync(stream, readCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_cts.IsCancellationRequested)
                {
                    return;
                }
                catch (InvalidDataException)
                {
                    await TryWriteErrorResponseAsync(stream, "invalid_frame").ConfigureAwait(false);
                    return;
                }
                catch (EndOfStreamException)
                {
                    return;
                }
            }

            if (reqBytes is null)
                return;

            UpdaterPipeRequest? request;
            try
            {
                request = JsonSerializer.Deserialize<UpdaterPipeRequest>(reqBytes, JsonOptions);
            }
            catch (JsonException)
            {
                await TryWriteErrorResponseAsync(stream, "invalid_json").ConfigureAwait(false);
                return;
            }

            UpdaterPipeResponse response;
            if (request is null || request.Version != UpdaterClient.ProtocolVersion)
            {
                response = new UpdaterPipeResponse(UpdaterClient.ProtocolVersion, false, "protocol_mismatch");
            }
            else
            {
                response = await HandleRequestAsync(request, _cts.Token).ConfigureAwait(false);
            }

            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            writeCts.CancelAfter(_clientReadTimeout);
            var respBytes = JsonSerializer.SerializeToUtf8Bytes(response, JsonOptions);
            await UpdaterClient.WriteFrameAsync(stream, respBytes, writeCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // server stopping or client write timed out
        }
        catch (IOException)
        {
            // client disconnected mid-exchange
        }
        catch (Exception ex)
        {
            UpdaterSettings.WriteCrashLog("UpdaterPipeServer.Client", ex);
        }
    }

    private async Task TryWriteErrorResponseAsync(NamedPipeServerStream stream, string error)
    {
        try
        {
            using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            writeCts.CancelAfter(_clientReadTimeout);
            var respBytes = JsonSerializer.SerializeToUtf8Bytes(ErrorResponse(error), JsonOptions);
            await UpdaterClient.WriteFrameAsync(stream, respBytes, writeCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // best-effort error reply before closing pipe
        }
    }

    internal async Task<UpdaterPipeResponse> HandleRequestAsync(UpdaterPipeRequest request, CancellationToken ct)
    {
        TouchActivity();
        var op = (request.Op ?? "").Trim().ToLowerInvariant();
        switch (op)
        {
            case "hello":
            case "get_state":
            {
                var doc = UpdaterSettings.LoadOrMigrate(_settingsPath);
                return SuccessResponse(doc, triggered: false);
            }

            case "set_config":
            {
                if (request.Config is null)
                    return ErrorResponse("missing_config");

                if (string.Equals(
                        UpdaterConfig.NormalizeProxyMode(request.Config.ProxyMode),
                        UpdaterConfig.ProxyManual,
                        StringComparison.Ordinal) &&
                    !UpdaterConfig.TryValidateProxyUrl(request.Config.ProxyUrl, out _, out var proxyErr))
                {
                    return ErrorResponse(proxyErr ?? "invalid_proxy_url");
                }

                try
                {
                    var doc = UpdaterSettings.SaveConfig(request.Config, _settingsPath);
                    return SuccessResponse(doc, triggered: false);
                }
                catch (IOException ex)
                {
                    UpdaterSettings.WriteCrashLog("UpdaterPipeServer.SetConfig", ex);
                    return ErrorResponse("settings_io_error");
                }
            }

            case "auto_check":
            {
                var doc = UpdaterSettings.LoadOrMigrate(_settingsPath);
                var now = _utcNow();
                if (!AppUpdateChecker.ShouldAutoCheck(doc.Config, doc.LastCheckedUtc, now))
                    return SuccessResponse(doc, triggered: false);

                var (updated, triggered) = await RunSingleFlightCheckAsync(doc.Config, ct).ConfigureAwait(false);
                return SuccessResponse(updated, triggered);
            }

            case "check_now":
            {
                if (request.Config is not null)
                {
                    if (string.Equals(
                            UpdaterConfig.NormalizeProxyMode(request.Config.ProxyMode),
                            UpdaterConfig.ProxyManual,
                            StringComparison.Ordinal) &&
                        !UpdaterConfig.TryValidateProxyUrl(request.Config.ProxyUrl, out _, out var proxyErr))
                    {
                        return ErrorResponse(proxyErr ?? "invalid_proxy_url");
                    }

                    try
                    {
                        UpdaterSettings.SaveConfig(request.Config, _settingsPath);
                    }
                    catch (IOException ex)
                    {
                        UpdaterSettings.WriteCrashLog("UpdaterPipeServer.CheckNow", ex);
                        return ErrorResponse("settings_io_error");
                    }
                }

                var current = UpdaterSettings.LoadOrMigrate(_settingsPath);
                var (updated, _) = await RunSingleFlightCheckAsync(current.Config, ct).ConfigureAwait(false);
                return SuccessResponse(updated, triggered: true);
            }

            default:
                return ErrorResponse("unsupported_op");
        }
    }

    private async Task<(UpdaterPersistedDocument Document, bool Triggered)> RunSingleFlightCheckAsync(
        UpdaterConfig config,
        CancellationToken ct)
    {
        Task<UpdaterPersistedDocument> task;
        var startedNew = false;

        await _checkGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var currentCheck = Volatile.Read(ref _inFlightCheckTask);
            if (currentCheck is { IsCompleted: false })
            {
                task = currentCheck;
            }
            else
            {
                startedNew = true;
                task = ExecuteAndPersistCheckAsync(config, _cts.Token);
                Volatile.Write(ref _inFlightCheckTask, task);
            }
        }
        finally
        {
            _checkGate.Release();
        }

        var doc = await task.WaitAsync(ct).ConfigureAwait(false);
        return (doc, startedNew);
    }

    private async Task<UpdaterPersistedDocument> ExecuteAndPersistCheckAsync(UpdaterConfig config, CancellationToken ct)
    {
        try
        {
            var result = await _checkFunc(config, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested)
                throw new OperationCanceledException(ct);
            var now = _utcNow();
            return UpdaterSettings.RecordCheckResult(result, now, _settingsPath);
        }
        finally
        {
            await _checkGate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                Volatile.Write(ref _inFlightCheckTask, null);
            }
            finally
            {
                _checkGate.Release();
            }
            TouchActivity();
        }
    }

    private UpdaterPipeResponse SuccessResponse(UpdaterPersistedDocument doc, bool triggered)
    {
        var isChecking = Volatile.Read(ref _inFlightCheckTask) is { IsCompleted: false };
        var snap = new UpdaterStateSnapshot(
            UpdaterClient.ProtocolVersion,
            doc.Config,
            doc.LastResult,
            doc.LastCheckedUtc,
            isChecking,
            doc.StateRevision,
            triggered);
        return new UpdaterPipeResponse(UpdaterClient.ProtocolVersion, true, null, snap);
    }

    private static UpdaterPipeResponse ErrorResponse(string error)
        => new(UpdaterClient.ProtocolVersion, false, error);

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _cts.Cancel();

        if (_acceptTask is not null)
        {
            try { await _acceptTask.ConfigureAwait(false); } catch { /* shutting down */ }
        }
        if (_idleWatchTask is not null)
        {
            try { await _idleWatchTask.ConfigureAwait(false); } catch { /* shutting down */ }
        }

        var pending = _inFlight.Values.ToArray();
        if (pending.Length > 0)
        {
            try { await Task.WhenAll(pending).ConfigureAwait(false); } catch { /* shutting down */ }
        }

        var remainingCheck = Volatile.Read(ref _inFlightCheckTask);
        if (remainingCheck is not null)
        {
            try { await remainingCheck.ConfigureAwait(false); } catch { /* shutting down */ }
        }

        _checkGate.Dispose();
        _cts.Dispose();
    }
}

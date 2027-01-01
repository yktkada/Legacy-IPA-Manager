using System.Net;
using System.Net.Sockets;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace IdeviceShared;

/// <summary>usbmuxd ListDevices 返回的单台设备项。</summary>
public sealed record UsbmuxDeviceInfo(int DeviceId, string Udid, string ConnectionType);

/// <summary>usbmuxd 返回非 0 Result 错误码时抛出（Number=3 表示目标端口拒连）。</summary>
public sealed class UsbmuxConnectException : IOException
{
    public UsbmuxConnectException(int resultNumber, string message)
        : base(message) => ResultNumber = resultNumber;

    public int ResultNumber { get; }

    /// <summary>usbmuxd 错误码 3 对应 ConnectionRefused（设备上目标端口未监听，如未装/未启 OpenSSH）。</summary>
    public bool IsConnectionRefused => ResultNumber == 3;
}

/// <summary>
/// 纯托管 usbmuxd plist 客户端（直连本机 127.0.0.1:27015，零 `iproxy.exe` 依赖）。
/// </summary>
public static class UsbmuxClient
{
    public const int DefaultDaemonPort = 27015;
    private const uint ProtocolVersionPlist = 1;
    private const uint MessageTypePlist = 8;
    private const int HeaderSize = 16;
    private const int MaxPacketBodyBytes = 1024 * 1024;

    public static async Task<IReadOnlyList<UsbmuxDeviceInfo>> ListDevicesAsync(
        CancellationToken cancellationToken = default)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, DefaultDaemonPort, cancellationToken).ConfigureAwait(false);
        await using var stream = tcp.GetStream();
        var reqXml = BuildPlistXml(new Dictionary<string, object>
        {
            ["MessageType"] = "ListDevices",
            ["ClientVersionString"] = "IdeviceShared",
            ["ProgName"] = "LegacyIPAManager",
        });
        await SendPacketAsync(stream, reqXml, 1, cancellationToken).ConfigureAwait(false);
        var respXml = await ReceivePacketAsync(stream, cancellationToken).ConfigureAwait(false);
        return ParseDeviceListXml(respXml);
    }

    public static async Task<int?> FindDeviceIdAsync(
        string udid,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        var devices = await ListDevicesAsync(cancellationToken).ConfigureAwait(false);
        foreach (var d in devices)
        {
            if (string.Equals(d.Udid, udid, StringComparison.OrdinalIgnoreCase))
                return d.DeviceId;
        }
        return null;
    }

    public static async Task<TcpClient> ConnectPortAsync(
        int deviceId,
        int remotePort,
        CancellationToken cancellationToken = default)
    {
        if (remotePort is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(remotePort), remotePort, "Port must be 1..65535.");

        var tcp = new TcpClient();
        try
        {
            await tcp.ConnectAsync(IPAddress.Loopback, DefaultDaemonPort, cancellationToken).ConfigureAwait(false);
            var stream = tcp.GetStream();
            var reqXml = BuildPlistXml(new Dictionary<string, object>
            {
                ["MessageType"] = "Connect",
                ["DeviceID"] = deviceId,
                ["PortNumber"] = ToNetworkPort(remotePort),
                ["ClientVersionString"] = "IdeviceShared",
                ["ProgName"] = "LegacyIPAManager",
            });
            await SendPacketAsync(stream, reqXml, 2, cancellationToken).ConfigureAwait(false);
            var respXml = await ReceivePacketAsync(stream, cancellationToken).ConfigureAwait(false);
            var resultNumber = ParseResultNumber(respXml);
            if (resultNumber != 0)
                throw new UsbmuxConnectException(resultNumber, $"usbmuxd Connect(device={deviceId}, port={remotePort}) failed with Number={resultNumber}.");
            return tcp;
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    /// <summary>usbmuxd 协议要求 PortNumber 使用网络字节序（大端 uint16）。</summary>
    internal static int ToNetworkPort(int port)
        => IPAddress.HostToNetworkOrder((short)port) & 0xFFFF;

    internal static string BuildPlistXml(IReadOnlyDictionary<string, object> entries)
    {
        var sb = new StringBuilder();
        sb.Append("""<?xml version="1.0" encoding="UTF-8"?>""");
        sb.Append("""<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">""");
        sb.Append("""<plist version="1.0"><dict>""");
        foreach (var (key, value) in entries)
        {
            sb.Append($"<key>{SecurityElement.Escape(key)}</key>");
            if (value is int intVal)
                sb.Append($"<integer>{intVal}</integer>");
            else
                sb.Append($"<string>{SecurityElement.Escape(value?.ToString() ?? string.Empty)}</string>");
        }
        sb.Append("</dict></plist>");
        return sb.ToString();
    }

    internal static IReadOnlyList<UsbmuxDeviceInfo> ParseDeviceListXml(string xml)
    {
        var doc = XDocument.Parse(xml);
        var rootDict = doc.Root?.Element("dict");
        var list = rootDict is null ? null : GetPlistArray(rootDict, "DeviceList");
        if (list is null)
            return [];

        var result = new List<UsbmuxDeviceInfo>();
        foreach (var item in list.Elements("dict"))
        {
            var deviceId = GetPlistInt(item, "DeviceID");
            var props = GetPlistDict(item, "Properties");
            var udid = props is null ? null : GetPlistString(props, "SerialNumber");
            var connType = props is null ? null : GetPlistString(props, "ConnectionType");
            if (deviceId is not null && !string.IsNullOrWhiteSpace(udid))
            {
                result.Add(new UsbmuxDeviceInfo(deviceId.Value, udid, connType ?? string.Empty));
            }
        }
        return result;
    }

    internal static int ParseResultNumber(string xml)
    {
        var doc = XDocument.Parse(xml);
        var rootDict = doc.Root?.Element("dict")
            ?? throw new IOException("Invalid usbmuxd plist response: missing root dict.");
        return GetPlistInt(rootDict, "Number")
            ?? throw new IOException("Invalid usbmuxd plist response: missing Number.");
    }

    private static async Task SendPacketAsync(NetworkStream stream, string xml, uint tag, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(xml);
        var header = new byte[HeaderSize];
        BitConverter.TryWriteBytes(header.AsSpan(0, 4), HeaderSize + body.Length);
        BitConverter.TryWriteBytes(header.AsSpan(4, 4), ProtocolVersionPlist);
        BitConverter.TryWriteBytes(header.AsSpan(8, 4), MessageTypePlist);
        BitConverter.TryWriteBytes(header.AsSpan(12, 4), tag);
        await stream.WriteAsync(header, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static async Task<string> ReceivePacketAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[HeaderSize];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var totalLength = BitConverter.ToInt32(header, 0);
        var bodyLength = totalLength - HeaderSize;
        if (bodyLength <= 0 || bodyLength > MaxPacketBodyBytes)
            throw new IOException($"Invalid usbmuxd packet length: {totalLength}");

        var body = new byte[bodyLength];
        await stream.ReadExactlyAsync(body, ct).ConfigureAwait(false);
        return Encoding.UTF8.GetString(body);
    }

    private static XElement? GetPlistValue(XElement dict, string key)
    {
        XElement? pendingKey = null;
        foreach (var el in dict.Elements())
        {
            if (pendingKey is not null)
            {
                if (pendingKey.Value == key)
                    return el;
                pendingKey = null;
            }
            else if (el.Name.LocalName == "key")
            {
                pendingKey = el;
            }
        }
        return null;
    }

    private static XElement? GetPlistDict(XElement dict, string key)
        => GetPlistValue(dict, key) is { Name.LocalName: "dict" } el ? el : null;

    private static XElement? GetPlistArray(XElement dict, string key)
        => GetPlistValue(dict, key) is { Name.LocalName: "array" } el ? el : null;

    private static string? GetPlistString(XElement dict, string key)
        => GetPlistValue(dict, key) is { Name.LocalName: "string" } el ? el.Value : null;

    private static int? GetPlistInt(XElement dict, string key)
        => GetPlistValue(dict, key) is { Name.LocalName: "integer" } el && int.TryParse(el.Value, out var v) ? v : null;
}

/// <summary>
/// 纯托管本地回环 → usbmuxd 设备端口 TCP 转发器（127.0.0.1:0 → usbmuxd 指定设备端口，零 <c>iproxy.exe</c> 依赖）。
/// </summary>
public sealed class UsbmuxTcpForwarder : IAsyncDisposable, IDisposable
{
    private const int RelayBufferBytes = 65536;
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);

    private readonly int _deviceId;
    private readonly int _remotePort;
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _lifecycleLock = new();
    private Task? _acceptLoop;
    private bool _started;
    private volatile bool _disposed;
    private int _ctsDisposed;

    public UsbmuxTcpForwarder(int deviceId, int remotePort)
    {
        if (remotePort is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(remotePort), remotePort, "Port must be 1..65535.");
        _deviceId = deviceId;
        _remotePort = remotePort;
    }

    public int LocalPort { get; private set; }

    /// <summary>解析 UDID 对应的 usbmuxd DeviceID 并启动本地转发监听。</summary>
    public static async Task<UsbmuxTcpForwarder> StartAsync(
        string udid,
        int remotePort,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(udid);
        if (remotePort is <= 0 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(remotePort), remotePort, "Port must be 1..65535.");

        var deviceId = await UsbmuxClient.FindDeviceIdAsync(udid, cancellationToken).ConfigureAwait(false);
        if (deviceId is null)
            throw new IOException($"usbmuxd did not find connected USB device '{udid}'.");

        var forwarder = new UsbmuxTcpForwarder(deviceId.Value, remotePort);
        try
        {
            forwarder.Start();
            return forwarder;
        }
        catch
        {
            forwarder.Dispose();
            throw;
        }
    }

    public void Start()
    {
        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_started)
                return;

            _listener.Start();
            LocalPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _started = true;
            _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (ct.IsCancellationRequested)
                        break;
                    continue;
                }

                _ = Task.Run(() => BridgeAsync(client, ct), CancellationToken.None);
            }
        }
        catch
        {
            // Tunnel shutdown path; ignore background loop termination noise.
        }
    }

    private async Task BridgeAsync(TcpClient client, CancellationToken ct)
    {
        TcpClient? remote = null;
        try
        {
            client.NoDelay = true;
            remote = await UsbmuxClient.ConnectPortAsync(_deviceId, _remotePort, ct).ConfigureAwait(false);
            remote.NoDelay = true;

            await using var cs = client.GetStream();
            await using var rs = remote.GetStream();
            var t1 = cs.CopyToAsync(rs, RelayBufferBytes, ct);
            var t2 = rs.CopyToAsync(cs, RelayBufferBytes, ct);
            var first = await Task.WhenAny(t1, t2).ConfigureAwait(false);
            var other = ReferenceEquals(first, t1) ? t2 : t1;
            var targetSocket = ReferenceEquals(first, t1) ? remote.Client : client.Client;
            try { targetSocket.Shutdown(SocketShutdown.Send); } catch { }
            try { await first.ConfigureAwait(false); } catch { }
            try
            {
                await other.WaitAsync(DrainTimeout, ct).ConfigureAwait(false);
            }
            catch
            {
                ObserveFault(other);
            }
        }
        catch
        {
            // 桥接断开属正常生命周期行为，交由上层 SSH 会话报错处理
        }
        finally
        {
            remote?.Dispose();
            client.Dispose();
        }
    }

    public void Dispose()
    {
        Task? acceptLoop;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            acceptLoop = _acceptLoop;
        }

        try { _cts.Cancel(); } catch { }
        try { _listener.Stop(); } catch { }

        if (acceptLoop is null || acceptLoop.IsCompleted)
            DisposeCtsOnce();
        else
            _ = acceptLoop.ContinueWith(_ => DisposeCtsOnce(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    public async ValueTask DisposeAsync()
    {
        Task? acceptLoop;
        lock (_lifecycleLock)
        {
            if (_disposed)
                return;
            _disposed = true;
            acceptLoop = _acceptLoop;
        }

        try { await _cts.CancelAsync().ConfigureAwait(false); } catch { }
        try { _listener.Stop(); } catch { }
        if (acceptLoop is not null)
        {
            try { await acceptLoop.WaitAsync(DrainTimeout).ConfigureAwait(false); } catch { }
        }

        if (acceptLoop is null || acceptLoop.IsCompleted)
            DisposeCtsOnce();
        else
            _ = acceptLoop.ContinueWith(_ => DisposeCtsOnce(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
    }

    private static void ObserveFault(Task task)
    {
        if (task.IsCompleted)
        {
            _ = task.Exception;
            return;
        }

        _ = task.ContinueWith(
            static t => _ = t.Exception,
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void DisposeCtsOnce()
    {
        if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0)
            _cts.Dispose();
    }
}

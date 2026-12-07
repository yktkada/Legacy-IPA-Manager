using System.Net;
using System.Net.Sockets;

namespace IdeviceWeb.Configuration;

internal sealed record PortResolutionResult(
    bool Ok,
    int HttpPort,
    int HttpsPort,
    bool HttpPortChanged,
    bool HttpsPortChanged,
    string? Error);

internal static class PortConflictResolver
{
    public const int MinUserPort = 1024;
    public const int MaxUserPort = 65535;
    public const int MaxProbeSpan = 50;

    public static bool IsValidPort(int port) => port is >= MinUserPort and <= MaxUserPort;

    public static bool IsTcpPortFree(int port, IPAddress? bindAddress = null)
    {
        if (!IsValidPort(port)) return false;

        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.ExclusiveAddressUse = true;
            socket.Bind(new IPEndPoint(bindAddress ?? IPAddress.Any, port));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
        catch
        {
            return false;
        }
    }

    public static PortResolutionResult ResolvePorts(
        int desiredHttpPort,
        bool needHttps,
        int desiredHttpsPort,
        IPAddress? bindAddress = null,
        Func<int, bool>? isPortFreeOverride = null)
    {
        if (!IsValidPort(desiredHttpPort))
        {
            return new PortResolutionResult(false, desiredHttpPort, desiredHttpsPort, false, false, "invalid_http_port");
        }

        if (needHttps && (!IsValidPort(desiredHttpsPort) || desiredHttpsPort == desiredHttpPort))
        {
            return new PortResolutionResult(false, desiredHttpPort, desiredHttpsPort, false, false, "invalid_https_port");
        }

        var check = isPortFreeOverride ?? (port => IsTcpPortFree(port, bindAddress));

        if (!TryFindFreePort(desiredHttpPort, excludedPort: null, check, out var resolvedHttp))
        {
            return new PortResolutionResult(false, desiredHttpPort, desiredHttpsPort, false, false, "http_port_exhausted");
        }

        var resolvedHttps = desiredHttpsPort;
        var httpsChanged = false;
        if (needHttps)
        {
            if (!TryFindFreePort(desiredHttpsPort, resolvedHttp, check, out resolvedHttps))
            {
                return new PortResolutionResult(false, resolvedHttp, desiredHttpsPort, resolvedHttp != desiredHttpPort, false, "https_port_exhausted");
            }
            httpsChanged = resolvedHttps != desiredHttpsPort;
        }

        return new PortResolutionResult(
            true,
            resolvedHttp,
            resolvedHttps,
            resolvedHttp != desiredHttpPort,
            httpsChanged,
            null);
    }

    private static bool TryFindFreePort(int startPort, int? excludedPort, Func<int, bool> isFree, out int resolvedPort)
    {
        for (var offset = 0; offset <= MaxProbeSpan; offset++)
        {
            var candidate = startPort + offset;
            if (candidate > MaxUserPort)
                candidate = MinUserPort + (candidate - MaxUserPort - 1);

            if (excludedPort.HasValue && candidate == excludedPort.Value)
                continue;

            if (isFree(candidate))
            {
                resolvedPort = candidate;
                return true;
            }
        }

        resolvedPort = startPort;
        return false;
    }
}

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace IdeviceWeb.Configuration;

internal sealed record LanInterfaceInfo(string Name, string IpAddress, bool IsPreferredVirtual)
{
    public string DisplayLabel => $"{IpAddress} ({Name})";
}

internal static class LanNetworkDetector
{
    private static readonly string[] VirtualKeywords =
    [
        "vethernet", "hyper-v", "wsl", "vmware", "virtualbox", "vbox", "docker", "tailscale", "zerotier", "loopback", "tunnel", "teredo",
        "meta", "clash", "mihomo", "wintun", "sing-box", "tap-windows", "wireguard", "openvpn"
    ];

    public static IReadOnlyList<LanInterfaceInfo> GetAvailableLanInterfaces()
    {
        var list = new List<LanInterfaceInfo>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                    continue;

                var isVirtual = IsLikelyVirtualAdapter(nic.Name, nic.Description);
                var props = nic.GetIPProperties();
                foreach (var uni in props.UnicastAddresses)
                {
                    if (uni.Address.AddressFamily != AddressFamily.InterNetwork)
                        continue;
                    if (!IsPrivateLanIpv4(uni.Address))
                        continue;

                    list.Add(new LanInterfaceInfo(nic.Name, uni.Address.ToString(), isVirtual));
                }
            }
        }
        catch
        {
            // Fall back to loopback if interface enumeration fails.
        }

        return list
            .OrderBy(item => item.IsPreferredVirtual)
            .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool IsPrivateLanIpv4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        var bytes = address.GetAddressBytes();
        return bytes[0] == 10
               || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
               || (bytes[0] == 192 && bytes[1] == 168)
               || (bytes[0] == 169 && bytes[1] == 254);
    }

    public static bool IsAllowedClientIp(IPAddress? remoteIp)
    {
        if (remoteIp is null)
            return false;

        if (remoteIp.IsIPv4MappedToIPv6)
            remoteIp = remoteIp.MapToIPv4();

        if (IPAddress.IsLoopback(remoteIp))
            return true;

        if (remoteIp.AddressFamily == AddressFamily.InterNetwork)
            return IsPrivateLanIpv4(remoteIp);

        if (remoteIp.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (remoteIp.IsIPv6LinkLocal)
                return true;

            var bytes = remoteIp.GetAddressBytes();
            // Unique Local Address fc00::/7
            return (bytes[0] & 0xFE) == 0xFC;
        }

        return false;
    }

    private static bool IsLikelyVirtualAdapter(string name, string description)
    {
        var combined = $"{name} {description}".ToLowerInvariant();
        foreach (var keyword in VirtualKeywords)
        {
            if (combined.Contains(keyword, StringComparison.Ordinal))
                return true;
        }
        return false;
    }
}

using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace ZnakScanBridge.Core;

public sealed record LanAddress(string Address, string InterfaceName, int Score)
{
    public string Display => string.IsNullOrWhiteSpace(InterfaceName) ? Address : $"{Address} · {InterfaceName}";
}

public static class LanAddresses
{
    public static bool IsAllowedRemote(IPAddress? address, bool allowCgnat = true)
    {
        if (address is null)
            return false;

        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();

        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            if (IPAddress.IPv6Loopback.Equals(address) || IPAddress.IPv6Any.Equals(address))
                return address.Equals(IPAddress.IPv6Loopback);

            var bytes = address.GetAddressBytes();
            // fc00::/7 unique local
            if ((bytes[0] & 0xFE) == 0xFC)
                return true;
            // fe80::/10 link local
            if (bytes[0] == 0xFE && (bytes[1] & 0xC0) == 0x80)
                return true;
            return false;
        }

        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;

        if (IPAddress.IsLoopback(address))
            return true;

        var b = address.GetAddressBytes();
        if (b[0] == 10) return true;                                   // 10.0.0.0/8
        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;      // 172.16.0.0/12
        if (b[0] == 192 && b[1] == 168) return true;                   // 192.168.0.0/16
        if (b[0] == 169 && b[1] == 254) return true;                   // link-local
        if (allowCgnat && b[0] == 100 && b[1] >= 64 && b[1] <= 127) return true; // 100.64.0.0/10 (Tailscale и др.)
        return false;
    }

    /// <summary>
    /// Returns LAN IPv4 addresses, best candidate first. IPv4 is used deliberately:
    /// phones handle http://IPv4:port reliably, and it keeps QR payloads short.
    /// </summary>
    public static IReadOnlyList<LanAddress> GetLanAddresses()
    {
        var result = new List<LanAddress>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                    continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); }
                catch { continue; }

                var hasGateway = false;
                try
                {
                    hasGateway = props.GatewayAddresses.Any(g =>
                        g.Address is not null &&
                        g.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !g.Address.Equals(IPAddress.Any));
                }
                catch { /* ignore */ }

                var name = nic.Name;
                var desc = (nic.Description ?? "").ToLowerInvariant();
                var virtualPenalty = desc.Contains("virtual") || desc.Contains("hyper-v") ||
                                     desc.Contains("vmware") || desc.Contains("vethernet") ||
                                     desc.Contains("loopback") || desc.Contains("tap-") ||
                                     desc.Contains("wireguard") || desc.Contains("openvpn") ||
                                     desc.Contains("tailscale")
                    ? 40
                    : 0;

                foreach (var uni in props.UnicastAddresses)
                {
                    var ip = uni.Address;
                    if (ip.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(ip))
                        continue;
                    if (ip.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                        continue;

                    var score = 0;
                    if (hasGateway) score += 50;
                    if (nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet)
                        score += 25;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211)
                        score += 20;
                    if (IsPrivateV4(ip)) score += 20;
                    score -= virtualPenalty;

                    result.Add(new LanAddress(ip.ToString(), name, score));
                }
            }
        }
        catch
        {
            // Network information can fail on unusual adapters; fall through.
        }

        return result
            .GroupBy(a => a.Address, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Score).First())
            .OrderByDescending(a => a.Score)
            .ThenBy(a => a.Address, StringComparer.Ordinal)
            .ToArray();
    }

    public static string PrimaryHost() => GetLanAddresses().FirstOrDefault()?.Address ?? "127.0.0.1";

    public static string BuildPairUrl(string host, int port, string token)
    {
        var h = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        return $"http://{h}:{port}/pair?token={Uri.EscapeDataString(token)}";
    }

    /// <summary>
    /// QR link for the one-time pairing ticket. The master token never appears here:
    /// <c>?c=</c> is a short-lived single-use secret (<see cref="PairingTicket"/>).
    /// </summary>
    public static string BuildTicketUrl(string host, int port, string ticket)
    {
        var h = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        return $"http://{h}:{port}/pair?{PairingTicket.QueryKey}={Uri.EscapeDataString(ticket)}";
    }

    public static string BaseUrl(string host, int port)
    {
        var h = host.Contains(':') && !host.StartsWith('[') ? $"[{host}]" : host;
        return $"http://{h}:{port}";
    }

    private static bool IsPrivateV4(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        if (b.Length != 4) return false;
        return b[0] == 10 ||
               (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
               (b[0] == 192 && b[1] == 168) ||
               (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
    }
}

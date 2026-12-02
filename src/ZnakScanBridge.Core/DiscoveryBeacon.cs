using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ZnakScanBridge.Core;

/// <summary>
/// UDP broadcast for phone auto-discovery. Sent only to private IPv4 networks:
/// limited broadcast (255.255.255.255) and each subnet's directed broadcast.
/// While the HTTP server is localhost-only the beacon slows down (10 s instead of 2 s)
/// but keeps announcing, so the phone can find the PC and offer to enable LAN access.
/// </summary>
public sealed class DiscoveryBeacon : IDisposable
{
    public const int DefaultPort = 8738;

    private readonly Func<int> _bridgePort;
    private readonly Func<bool> _lanActive;
    private readonly string _name;
    private readonly string _version;
    private readonly BridgeLog? _log;
    private readonly TimeSpan _activeInterval;
    private readonly TimeSpan _idleInterval;
    private readonly object _gate = new();
    private Timer? _timer;
    private DateTimeOffset _nextSend;
    private bool _started;
    private bool _disposed;
    private bool _errorLogged;

    public DiscoveryBeacon(
        Func<int> bridgePort,
        Func<bool> lanActive,
        string name,
        string version,
        BridgeLog? log = null,
        TimeSpan? activeInterval = null,
        TimeSpan? idleInterval = null)
    {
        _bridgePort = bridgePort;
        _lanActive = lanActive;
        _name = string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name.Trim();
        _version = version;
        _log = log;
        _activeInterval = activeInterval ?? TimeSpan.FromSeconds(2);
        _idleInterval = idleInterval ?? TimeSpan.FromSeconds(10);
    }

    public int Port { get; init; } = DefaultPort;

    public bool IsRunning { get { lock (_gate) return _started; } }

    public void Start()
    {
        lock (_gate)
        {
            if (_started || _disposed)
                return;
            _started = true;
            _nextSend = DateTimeOffset.MinValue;
            _timer = new Timer(_ => SafeTick(), null, TimeSpan.Zero, TimeSpan.FromSeconds(1));
        }

        _log?.Info($"Discovery: UDP {Port}, интервал {_activeInterval.TotalSeconds:0}/{_idleInterval.TotalSeconds:0} с.");
    }

    public void Stop()
    {
        lock (_gate)
        {
            _started = false;
            _timer?.Dispose();
            _timer = null;
        }
    }

    /// <summary>One scheduler tick; exposed for tests with a controlled clock.</summary>
    public void Tick(DateTimeOffset? now = null)
    {
        DateTimeOffset current = now ?? DateTimeOffset.UtcNow;
        TimeSpan interval;
        lock (_gate)
        {
            if (!_started || _disposed || current < _nextSend)
                return;

            interval = _lanActive() ? _activeInterval : _idleInterval;
            _nextSend = current + interval;
        }

        BroadcastOnce();
    }

    public void BroadcastOnce()
    {
        try
        {
            var packet = Encoding.UTF8.GetBytes(CreatePacket(_name, _bridgePort(), _version));
            var targets = GetBroadcastTargets().Select(ip => new IPEndPoint(ip, Port)).ToArray();
            Send(packet, targets);
        }
        catch (Exception ex)
        {
            if (!_errorLogged)
            {
                _errorLogged = true;
                _log?.Warn($"Discovery: UDP-анонс не отправлен — {ex.Message}");
            }
        }
    }

    /// <summary>JSON packet understood by the phone: exactly name, port, version.</summary>
    public static string CreatePacket(string name, int port, string version) =>
        JsonSerializer.Serialize(new
        {
            name = string.IsNullOrWhiteSpace(name) ? Environment.MachineName : name,
            port,
            version,
        });

    /// <summary>
    /// Limited broadcast plus the directed broadcast of every private IPv4 subnet.
    /// Public addresses and loopback are never used.
    /// </summary>
    public static IReadOnlyList<IPAddress> ComputeBroadcasts(
        IEnumerable<(IPAddress Address, IPAddress Mask)> interfaces)
    {
        var result = new List<IPAddress>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var hasPrivate = false;

        foreach (var (address, mask) in interfaces)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork ||
                mask.AddressFamily != AddressFamily.InterNetwork ||
                IPAddress.IsLoopback(address) ||
                !LanAddresses.IsAllowedRemote(address))
                continue;

            var bytes = address.GetAddressBytes();
            var maskBytes = mask.GetAddressBytes();
            if (bytes.Length != 4 || maskBytes.Length != 4)
                continue;

            hasPrivate = true;
            var broadcast = new byte[4];
            for (var i = 0; i < 4; i++)
                broadcast[i] = (byte)((bytes[i] & maskBytes[i]) | ~maskBytes[i]);

            var ip = new IPAddress(broadcast);
            if (ip.Equals(IPAddress.Any) || ip.Equals(address))
                continue;
            if (seen.Add(ip.ToString()))
                result.Add(ip);
        }

        // No private LAN -> nothing to announce (never broadcast on a public-only link).
        if (!hasPrivate)
            return Array.Empty<IPAddress>();

        result.Insert(0, IPAddress.Broadcast);
        return result;
    }

    /// <summary>Sends the same datagram to every target; returns the number sent.</summary>
    public static int Send(byte[] packet, IEnumerable<IPEndPoint> targets)
    {
        using var udp = new UdpClient { EnableBroadcast = true };
        var sent = 0;
        foreach (var target in targets)
        {
            try
            {
                udp.Send(packet, packet.Length, target);
                sent++;
            }
            catch (SocketException)
            {
                // One adapter may reject broadcast; the others still work.
            }
        }

        return sent;
    }

    private static IReadOnlyList<IPAddress> GetBroadcastTargets()
    {
        var interfaces = new List<(IPAddress Address, IPAddress Mask)>();
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                IPInterfaceProperties props;
                try { props = nic.GetIPProperties(); }
                catch { continue; }

                foreach (var unicast in props.UnicastAddresses)
                {
                    var address = unicast.Address;
                    var mask = unicast.IPv4Mask;
                    if (address.AddressFamily == AddressFamily.InterNetwork && mask is not null)
                        interfaces.Add((address, mask));
                }
            }
        }
        catch
        {
            // Unusual adapters: fall back to the limited broadcast.
        }

        return ComputeBroadcasts(interfaces);
    }

    private void SafeTick()
    {
        try
        {
            Tick();
        }
        catch
        {
            // The beacon must never affect the HTTP server.
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            _started = false;
            _timer?.Dispose();
            _timer = null;
        }
    }
}

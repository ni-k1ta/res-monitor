using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace ResMonitor.Monitoring;

/// <summary>A local IPv4 interface that probes can be pinned to.</summary>
public sealed record LocalInterface(
    string Name,
    string Description,
    int Index,
    IPAddress Address,
    IPAddress Mask,
    bool HasGateway,
    bool IsPhysicalType,
    bool LooksLikeVpn)
{
    public bool Contains(IPAddress ip)
    {
        var a = Address.GetAddressBytes();
        var m = Mask.GetAddressBytes();
        var t = ip.GetAddressBytes();
        if (t.Length != 4 || a.Length != 4 || m.Length != 4) return false;
        for (var i = 0; i < 4; i++)
            if ((a[i] & m[i]) != (t[i] & m[i])) return false;
        return true;
    }
}

public enum ProbeKind
{
    Icmp,
    Tcp,
    Arp,

    /// <summary>Data-flow check (TLS + HTTP GET). Not part of the liveness chain; see <see cref="FlowCheck"/>.</summary>
    Flow
}

public readonly record struct Probe(ProbeKind Kind, int Port)
{
    public override string ToString() => Kind switch
    {
        ProbeKind.Tcp => $"tcp:{Port}",
        ProbeKind.Flow => $"flow:{Port}",
        ProbeKind.Arp => "arp",
        _ => "icmp"
    };

    /// <summary>
    /// Parses "icmp, tcp:22, arp, flow:443". The liveness chain (first success wins) is returned;
    /// a <c>flow</c> item is pulled out into <paramref name="flow"/> because it is an extra check,
    /// not a fallback. Unknown items are ignored.
    /// </summary>
    public static List<Probe> ParseChain(string? text, Probe fallback, out Probe? flow)
    {
        flow = null;
        var list = new List<Probe>();
        if (!string.IsNullOrWhiteSpace(text))
        {
            foreach (var raw in text.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var item = raw.Trim().ToLowerInvariant();
                if (item is "icmp" or "ping")
                    list.Add(new Probe(ProbeKind.Icmp, 0));
                else if (item == "arp")
                    list.Add(new Probe(ProbeKind.Arp, 0));
                else if (TryPort(item, "tcp", null, out var port))
                    list.Add(new Probe(ProbeKind.Tcp, port));
                else if (flow is null && TryPort(item, "flow", 443, out var flowPort))
                    flow = new Probe(ProbeKind.Flow, flowPort);
            }
        }

        if (list.Count == 0) list.Add(fallback);
        return list;
    }

    /// <summary>"tcp:22" / "tcp22"; with a default port also the bare name ("flow").</summary>
    private static bool TryPort(string item, string name, int? defaultPort, out int port)
    {
        port = 0;
        if (!item.StartsWith(name, StringComparison.Ordinal)) return false;

        var rest = item[name.Length..].TrimStart(':');
        if (rest.Length == 0)
        {
            port = defaultPort ?? 0;
            return defaultPort.HasValue;
        }

        return int.TryParse(rest, out port) && port is > 0 and < 65536;
    }
}

public readonly record struct ProbeResult(bool Ok, double Ms, string Note);

/// <summary>
/// Picks the network path for probes. Binding the source address (and IP_UNICAST_IF for TCP) to the
/// physical adapter makes Windows send the packet through that adapter regardless of the routes a
/// VPN / TUN client installs — the same thing <c>ping -S &lt;local-ip&gt;</c> does.
/// </summary>
public static class NetPath
{
    private static readonly string[] VpnHints =
    {
        "wintun", "wireguard", "tap-", "tap ", "tun", "vpn", "sing-box", "singbox", "xray", "v2ray",
        "hiddify", "nekoray", "nekobox", "clash", "mihomo", "amnezia", "outline", "openvpn",
        "zerotier", "tailscale", "radmin", "hamachi", "warp"
    };

    private static readonly object Gate = new();
    private static List<LocalInterface> _cache = new();
    private static long _cacheAt;

    private static readonly object DnsGate = new();
    private static readonly Dictionary<string, (IPAddress Ip, long At)> DnsCache = new(StringComparer.OrdinalIgnoreCase);

    public static bool IsSystem(string? via)
        => string.IsNullOrWhiteSpace(via) || via.Trim().Equals("system", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns null for system routing. Throws with a readable message when the adapter is missing.</summary>
    public static LocalInterface? Resolve(string? via, IPAddress target)
    {
        if (IsSystem(via)) return null;

        var interfaces = Snapshot();
        var wanted = via!.Trim();

        if (wanted.ToLowerInvariant() is "physical" or "auto" or "bypass" or "direct")
        {
            var usable = interfaces.Where(i => !i.LooksLikeVpn).ToList();

            // 1) An adapter whose subnet contains the target (LAN host, Hyper-V switch, ...).
            var onLink = usable.FirstOrDefault(i => i.Contains(target));
            if (onLink is not null) return onLink;

            // 2) A real adapter with a default gateway: Ethernet first, then Wi-Fi.
            var best = usable
                .Where(i => i.HasGateway && i.IsPhysicalType)
                .OrderBy(i => i.Description.Contains("Wi", StringComparison.OrdinalIgnoreCase)
                              || i.Name.Contains("Wi", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .FirstOrDefault()
                ?? usable.FirstOrDefault(i => i.HasGateway);

            return best ?? throw new InvalidOperationException("no physical adapter");
        }

        return interfaces.FirstOrDefault(i => i.Name.Equals(wanted, StringComparison.OrdinalIgnoreCase))
               ?? interfaces.FirstOrDefault(i => i.Description.Contains(wanted, StringComparison.OrdinalIgnoreCase)
                                                 || i.Name.Contains(wanted, StringComparison.OrdinalIgnoreCase))
               ?? throw new InvalidOperationException($"adapter '{wanted}' not found");
    }

    private static List<LocalInterface> Snapshot()
    {
        lock (Gate)
        {
            if (_cacheAt != 0 && Stopwatch.GetElapsedTime(_cacheAt).TotalSeconds < 4)
                return _cache;

            var list = new List<LocalInterface>();
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                try
                {
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    var props = nic.GetIPProperties();
                    var v4 = props.GetIPv4Properties();
                    if (v4 is null) continue;

                    var unicast = props.UnicastAddresses.FirstOrDefault(u =>
                        u.Address.AddressFamily == AddressFamily.InterNetwork &&
                        !u.Address.ToString().StartsWith("169.254."));
                    if (unicast is null) continue;

                    var hasGateway = props.GatewayAddresses.Any(g =>
                        g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));

                    var physicalType = nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet
                        or NetworkInterfaceType.Wireless80211 or NetworkInterfaceType.GigabitEthernet
                        or NetworkInterfaceType.FastEthernetT or NetworkInterfaceType.FastEthernetFx
                        or NetworkInterfaceType.Ethernet3Megabit;

                    var text = (nic.Name + " " + nic.Description).ToLowerInvariant();
                    var vpn = nic.NetworkInterfaceType is NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp
                              || VpnHints.Any(text.Contains);

                    list.Add(new LocalInterface(nic.Name, nic.Description, v4.Index, unicast.Address,
                        unicast.IPv4Mask ?? IPAddress.Parse("255.255.255.0"), hasGateway, physicalType, vpn));
                }
                catch
                {
                    // Some virtual adapters throw on property access; skip them.
                }
            }

            _cache = list;
            _cacheAt = Stopwatch.GetTimestamp();
            return list;
        }
    }

    /// <summary>Resolves a host to IPv4 with a small cache. IP literals are returned as-is.</summary>
    public static IPAddress ResolveHost(string host)
    {
        if (IPAddress.TryParse(host, out var literal)) return literal;

        lock (DnsGate)
        {
            if (DnsCache.TryGetValue(host, out var hit) && Stopwatch.GetElapsedTime(hit.At).TotalMinutes < 2)
                return hit.Ip;
        }

        var ip = Dns.GetHostAddresses(host).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                 ?? throw new InvalidOperationException("no IPv4 address");

        lock (DnsGate)
            DnsCache[host] = (ip, Stopwatch.GetTimestamp());
        return ip;
    }

    /// <summary>198.18.0.0/15 — the range Xray / sing-box / Clash hand out in fake-ip DNS mode.</summary>
    public static bool IsFakeIp(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b.Length == 4 && b[0] == 198 && b[1] is 18 or 19;
    }
}

public static class Probes
{
    private const int IP_UNICAST_IF = 31;

    public static ProbeResult Run(Probe probe, IPAddress target, LocalInterface? via, int timeoutMs, CancellationToken ct)
        => probe.Kind switch
        {
            ProbeKind.Tcp => Tcp(target, probe.Port, via, timeoutMs, ct),
            ProbeKind.Arp => Arp(target, via),
            ProbeKind.Flow => new ProbeResult(false, 0, "flow is not a liveness probe"),
            _ => Icmp(target, via, timeoutMs)
        };

    // ------------------------------------------------------------------ ICMP

    public static ProbeResult Icmp(IPAddress target, LocalInterface? via, int timeoutMs)
    {
        if (via is null)
        {
            using var ping = new Ping();
            var reply = ping.Send(target, timeoutMs);
            return reply.Status == IPStatus.Success
                ? new ProbeResult(true, reply.RoundtripTime, "icmp")
                : new ProbeResult(false, 0, reply.Status == IPStatus.TimedOut ? "timeout" : reply.Status.ToString());
        }

        var handle = IcmpCreateFile();
        if (handle == IntPtr.Zero || handle == new IntPtr(-1))
            return new ProbeResult(false, 0, "icmp unavailable");

        const int dataSize = 32;
        const int replySize = 256;
        var data = Marshal.AllocHGlobal(dataSize);
        var reply2 = Marshal.AllocHGlobal(replySize);
        try
        {
            for (var i = 0; i < dataSize; i++) Marshal.WriteByte(data, i, (byte)('a' + i % 23));

            var count = IcmpSendEcho2Ex(handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                ToUInt(via.Address), ToUInt(target), data, dataSize, IntPtr.Zero,
                reply2, replySize, (uint)timeoutMs);

            if (count == 0)
            {
                var error = Marshal.GetLastWin32Error();
                return new ProbeResult(false, 0, IcmpStatusText((uint)error));
            }

            // ICMP_ECHO_REPLY: Address(4) Status(4) RoundTripTime(4) ...
            var status = (uint)Marshal.ReadInt32(reply2, 4);
            var rtt = (uint)Marshal.ReadInt32(reply2, 8);
            return status == 0
                ? new ProbeResult(true, rtt, "icmp")
                : new ProbeResult(false, 0, IcmpStatusText(status));
        }
        finally
        {
            Marshal.FreeHGlobal(data);
            Marshal.FreeHGlobal(reply2);
            IcmpCloseHandle(handle);
        }
    }

    private static string IcmpStatusText(uint status) => status switch
    {
        11010 => "timeout",
        11002 => "net unreachable",
        11003 => "host unreachable",
        11005 => "port unreachable",
        11013 => "ttl expired",
        11050 => "icmp failure",
        1231 => "network unreachable",
        _ => $"icmp error {status}"
    };

    // ------------------------------------------------------------------- TCP

    /// <summary>
    /// A TCP socket that leaves through <paramref name="via"/> (source bind + IP_UNICAST_IF),
    /// or through default routing when it is null. Shared by the tcp probe and the flow check.
    /// </summary>
    public static Socket CreateTcpSocket(LocalInterface? via)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        if (via is null) return socket;

        try
        {
            try
            {
                // Interface index in network byte order for IPv4.
                socket.SetSocketOption(SocketOptionLevel.IP, (SocketOptionName)IP_UNICAST_IF,
                    IPAddress.HostToNetworkOrder(via.Index));
            }
            catch
            {
                // Binding the source address below is usually enough on its own.
            }

            socket.Bind(new IPEndPoint(via.Address, 0));
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public static ProbeResult Tcp(IPAddress target, int port, LocalInterface? via, int timeoutMs, CancellationToken ct)
    {
        using var socket = CreateTcpSocket(via);
        socket.LingerState = new LingerOption(true, 0);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeoutMs);
        var sw = Stopwatch.StartNew();
        try
        {
            socket.ConnectAsync(new IPEndPoint(target, port), cts.Token).AsTask().GetAwaiter().GetResult();
            return new ProbeResult(true, sw.Elapsed.TotalMilliseconds, $"tcp:{port}");
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            // The host answered with RST: it is up, only the port is closed.
            return new ProbeResult(true, sw.Elapsed.TotalMilliseconds, $"tcp:{port} refused");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return new ProbeResult(false, 0, $"tcp:{port} timeout");
        }
        catch (SocketException ex)
        {
            return new ProbeResult(false, 0, $"tcp:{port} {ex.SocketErrorCode}");
        }
    }

    // ------------------------------------------------------------------- ARP

    /// <summary>
    /// L2 check for hosts on the same subnet; never touches routing, so VPNs cannot affect it.
    /// Note: Windows may answer from the ARP cache for a short while after a host goes down.
    /// </summary>
    public static ProbeResult Arp(IPAddress target, LocalInterface? via)
    {
        var mac = new byte[8];
        var length = (uint)mac.Length;
        var sw = Stopwatch.StartNew();
        var result = SendARP(ToUInt(target), via is null ? 0 : ToUInt(via.Address), mac, ref length);
        return result == 0 && length > 0
            ? new ProbeResult(true, sw.Elapsed.TotalMilliseconds, "arp")
            : new ProbeResult(false, 0, result == 67 ? "arp: no answer" : $"arp error {result}");
    }

    private static uint ToUInt(IPAddress ip) => BitConverter.ToUInt32(ip.GetAddressBytes(), 0);

    // --------------------------------------------------------------- interop

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern IntPtr IcmpCreateFile();

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern bool IcmpCloseHandle(IntPtr handle);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint IcmpSendEcho2Ex(IntPtr icmpHandle, IntPtr evt, IntPtr apcRoutine, IntPtr apcContext,
        uint sourceAddress, uint destinationAddress, IntPtr requestData, ushort requestSize,
        IntPtr requestOptions, IntPtr replyBuffer, uint replySize, uint timeout);

    [DllImport("iphlpapi.dll")]
    private static extern int SendARP(uint destIp, uint srcIp, byte[] macAddr, ref uint phyAddrLen);
}

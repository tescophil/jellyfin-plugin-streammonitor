using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Cast;

/// <summary>A Google Cast device on the network.</summary>
public sealed class CastDevice
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 8009;

    /// <summary>What it is doing now (from its last status), e.g. "Jellyfin" or "Ready to cast".</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>True for a device typed in on the Settings tab rather than found on the network.</summary>
    public bool Manual { get; set; }
}

/// <summary>
/// Finds Google Cast devices (Chromecast, Google TV, Nest speakers and displays, TVs with Cast built in) with an
/// mDNS query for _googlecast._tcp, the same way phones find them. The query is sent from an ordinary port, so the
/// devices answer straight back to it (no need to share port 5353 with Avahi or Bonjour on the server).
/// </summary>
public class CastDiscovery
{
    private const string Service = "_googlecast._tcp.local";
    private static readonly IPEndPoint MdnsGroup = new(IPAddress.Parse("224.0.0.251"), 5353);

    private readonly ILogger<CastDiscovery> _logger;

    public CastDiscovery(ILogger<CastDiscovery> logger)
    {
        _logger = logger;
    }

    /// <summary>Asks the network for Cast devices and collects the answers for the given time.</summary>
    public async Task<List<CastDevice>> FindAsync(TimeSpan listen, CancellationToken ct)
    {
        var query = BuildQuery();
        var sockets = new List<UdpClient>();
        foreach (var address in LocalAddresses())
        {
            try
            {
                var udp = new UdpClient(new IPEndPoint(address, 0));
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                sockets.Add(udp);
            }
            catch (SocketException ex)
            {
                _logger.LogDebug(ex, "Cast discovery: can't use {Address}", address);
            }
        }

        if (sockets.Count == 0)
        {
            // No usable interface found: let the system pick one.
            sockets.Add(new UdpClient(new IPEndPoint(IPAddress.Any, 0)));
        }

        var found = new Dictionary<string, CastDevice>(StringComparer.OrdinalIgnoreCase);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(listen);
        try
        {
            var tasks = sockets.Select(s => ListenAsync(s, query, found, cts.Token)).ToList();
            await Task.WhenAll(tasks).ConfigureAwait(false);
        }
        finally
        {
            foreach (var s in sockets)
            {
                s.Dispose();
            }
        }

        lock (found)
        {
            return found.Values.Where(d => !string.IsNullOrEmpty(d.Host)).OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }
    }

    private async Task ListenAsync(UdpClient udp, byte[] query, Dictionary<string, CastDevice> found, CancellationToken ct)
    {
        try
        {
            // Ask three times: mDNS is UDP and the odd packet gets lost on busy Wi-Fi.
            var sender = Task.Run(
                async () =>
                {
                    for (var i = 0; i < 3 && !ct.IsCancellationRequested; i++)
                    {
                        await udp.SendAsync(query, MdnsGroup, ct).ConfigureAwait(false);
                        await Task.Delay(700, ct).ConfigureAwait(false);
                    }
                },
                ct);

            while (!ct.IsCancellationRequested)
            {
                var r = await udp.ReceiveAsync(ct).ConfigureAwait(false);
                try
                {
                    Parse(r.Buffer, r.RemoteEndPoint.Address, found);
                }
                catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or InvalidDataException)
                {
                    _logger.LogDebug(ex, "Cast discovery: unreadable answer from {Address}", r.RemoteEndPoint.Address);
                }
            }

            await sender.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
        {
            // Time is up, or this interface can't send multicast.
        }
    }

    private static IEnumerable<IPAddress> LocalAddresses()
    {
        NetworkInterface[] nics;
        try
        {
            nics = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch (NetworkInformationException)
        {
            yield break;
        }

        foreach (var nic in nics)
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
            {
                continue;
            }

            IPInterfaceProperties props;
            try
            {
                props = nic.GetIPProperties();
            }
            catch (NetworkInformationException)
            {
                continue;
            }

            foreach (var a in props.UnicastAddresses)
            {
                if (a.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a.Address))
                {
                    yield return a.Address;
                }
            }
        }
    }

    /// <summary>A DNS query for PTR _googlecast._tcp.local, asking for a unicast answer (QU bit).</summary>
    internal static byte[] BuildQuery()
    {
        var b = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        WriteName(b, Service);
        b.AddRange(new byte[] { 0, 12, 0x80, 1 });
        return b.ToArray();
    }

    private static void WriteName(List<byte> b, string name)
    {
        foreach (var label in name.Split('.'))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            b.Add((byte)bytes.Length);
            b.AddRange(bytes);
        }

        b.Add(0);
    }

    /// <summary>Reads one mDNS answer and adds or completes the devices it describes.</summary>
    internal static void Parse(byte[] p, IPAddress from, Dictionary<string, CastDevice> found)
    {
        if (p.Length < 12)
        {
            return;
        }

        var qd = (p[4] << 8) | p[5];
        var total = ((p[6] << 8) | p[7]) + ((p[8] << 8) | p[9]) + ((p[10] << 8) | p[11]);
        var pos = 12;
        for (var i = 0; i < qd; i++)
        {
            ReadName(p, ref pos);
            pos += 4;
        }

        var instances = new List<string>();
        var srv = new Dictionary<string, (string Target, int Port)>(StringComparer.OrdinalIgnoreCase);
        var txt = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        var addr = new Dictionary<string, IPAddress>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < total && pos < p.Length; i++)
        {
            var name = ReadName(p, ref pos);
            var type = (p[pos] << 8) | p[pos + 1];
            var len = (p[pos + 8] << 8) | p[pos + 9];
            pos += 10;
            var start = pos;
            if (start + len > p.Length)
            {
                throw new InvalidDataException("Record runs past the end");
            }

            switch (type)
            {
                case 12 when name.Equals(Service, StringComparison.OrdinalIgnoreCase):
                    var ptr = start;
                    instances.Add(ReadName(p, ref ptr));
                    break;
                case 33:
                    var t = start + 6;
                    srv[name] = (ReadName(p, ref t), (p[start + 4] << 8) | p[start + 5]);
                    break;
                case 16:
                    var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    for (var x = start; x < start + len;)
                    {
                        var l = p[x++];
                        var s = Encoding.UTF8.GetString(p, x, Math.Min(l, start + len - x));
                        x += l;
                        var eq = s.IndexOf('=', StringComparison.Ordinal);
                        if (eq > 0)
                        {
                            kv[s[..eq]] = s[(eq + 1)..];
                        }
                    }

                    txt[name] = kv;
                    break;
                case 1 when len == 4:
                    addr[name] = new IPAddress(p.AsSpan(start, 4));
                    break;
            }

            pos = start + len;
        }

        foreach (var name in instances.Concat(srv.Keys).Concat(txt.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!name.EndsWith("." + Service, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            lock (found)
            {
                if (!found.TryGetValue(name, out var d))
                {
                    d = new CastDevice { Name = name[..name.IndexOf('.', StringComparison.Ordinal)] };
                    found[name] = d;
                }

                if (txt.TryGetValue(name, out var kv))
                {
                    if (kv.TryGetValue("fn", out var fn) && fn.Length > 0)
                    {
                        d.Name = fn;
                    }

                    if (kv.TryGetValue("md", out var md))
                    {
                        d.Model = md;
                    }

                    if (kv.TryGetValue("id", out var id))
                    {
                        d.Id = id;
                    }

                    if (kv.TryGetValue("rs", out var rs))
                    {
                        d.Status = rs;
                    }
                }

                if (srv.TryGetValue(name, out var s))
                {
                    d.Port = s.Port;
                    if (addr.TryGetValue(s.Target, out var ip))
                    {
                        d.Host = ip.ToString();
                    }
                }

                // The answer came from the device itself, so its address will do when no A record came with it.
                if (string.IsNullOrEmpty(d.Host))
                {
                    d.Host = from.ToString();
                }

                if (string.IsNullOrEmpty(d.Id))
                {
                    d.Id = name;
                }
            }
        }
    }

    private static string ReadName(byte[] p, ref int pos)
    {
        var sb = new StringBuilder();
        var jumped = false;
        var at = pos;
        for (var guard = 0; guard < 128; guard++)
        {
            var len = p[at];
            if (len == 0)
            {
                at++;
                break;
            }

            if ((len & 0xC0) == 0xC0)
            {
                var target = ((len & 0x3F) << 8) | p[at + 1];
                if (!jumped)
                {
                    pos = at + 2;
                }

                jumped = true;
                at = target;
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append('.');
            }

            sb.Append(Encoding.UTF8.GetString(p, at + 1, len));
            at += len + 1;
        }

        if (!jumped)
        {
            pos = at;
        }

        return sb.ToString();
    }
}

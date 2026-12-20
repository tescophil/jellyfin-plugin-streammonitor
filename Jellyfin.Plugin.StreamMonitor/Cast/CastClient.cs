using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jellyfin.Plugin.StreamMonitor.Cast;

/// <summary>
/// A minimal Google Cast sender (the "CASTV2" protocol): a TLS connection to the device on port 8009 carrying
/// small protobuf messages with JSON inside. Enough to start a receiver app, send it a message and stop it.
/// </summary>
public sealed class CastClient : IAsyncDisposable
{
    public const string NsConnection = "urn:x-cast:com.google.cast.tp.connection";
    public const string NsHeartbeat = "urn:x-cast:com.google.cast.tp.heartbeat";
    public const string NsReceiver = "urn:x-cast:com.google.cast.receiver";
    private const string Sender = "sender-0";
    private const string Receiver = "receiver-0";

    private readonly TcpClient _tcp;
    private readonly SslStream _ssl;
    private readonly SemaphoreSlim _write = new(1, 1);
    private int _requestId;

    private CastClient(TcpClient tcp, SslStream ssl)
    {
        _tcp = tcp;
        _ssl = ssl;
    }

    public static async Task<CastClient> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var tcp = new TcpClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            await tcp.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);

            // Cast devices use self-signed certificates; there is nothing to check them against.
            var ssl = new SslStream(tcp.GetStream(), false, (_, _, _, _) => true);
            await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, timeout.Token).ConfigureAwait(false);
            var c = new CastClient(tcp, ssl);
            await c.SendAsync(Receiver, NsConnection, new JsonObject { ["type"] = "CONNECT" }, ct).ConfigureAwait(false);
            return c;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            tcp.Dispose();
            throw new CastException($"Couldn't reach the device at {host}:{port} from the server.");
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public int NextRequestId() => Interlocked.Increment(ref _requestId);

    public Task SendAsync(string destination, string ns, JsonObject payload, CancellationToken ct)
        => SendRawAsync(destination, ns, payload.ToJsonString(), ct);

    public async Task SendRawAsync(string destination, string ns, string payload, CancellationToken ct)
    {
        var body = Encode(Sender, destination, ns, payload);
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame, 4);
        await _write.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await _ssl.WriteAsync(frame, ct).ConfigureAwait(false);
            await _ssl.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _write.Release();
        }
    }

    /// <summary>Reads the next message, answering the device's heartbeat pings on the way.</summary>
    public async Task<CastMessage> ReadAsync(CancellationToken ct)
    {
        while (true)
        {
            var head = new byte[4];
            await _ssl.ReadExactlyAsync(head, ct).ConfigureAwait(false);
            var len = BinaryPrimitives.ReadInt32BigEndian(head);
            if (len <= 0 || len > 1 << 20)
            {
                throw new InvalidDataException("Bad Cast message length " + len);
            }

            var body = new byte[len];
            await _ssl.ReadExactlyAsync(body, ct).ConfigureAwait(false);
            var msg = Decode(body);
            if (msg.Namespace == NsHeartbeat && msg.Type == "PING")
            {
                await SendAsync(msg.Source, NsHeartbeat, new JsonObject { ["type"] = "PONG" }, ct).ConfigureAwait(false);
                continue;
            }

            return msg;
        }
    }

    /// <summary>Reads messages until one matches, or the time runs out.</summary>
    public async Task<CastMessage> WaitForAsync(Func<CastMessage, bool> match, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        while (true)
        {
            var m = await ReadAsync(cts.Token).ConfigureAwait(false);
            if (match(m))
            {
                return m;
            }
        }
    }

    /// <summary>
    /// Closes the connection without saying goodbye. A receiver app closes itself when its last sender leaves
    /// politely, but keeps playing when the connection just drops, which is what we want once it has started.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        try
        {
            _ssl.Dispose();
        }
        catch (IOException)
        {
        }

        _tcp.Dispose();
        _write.Dispose();
        return ValueTask.CompletedTask;
    }

    // ---------- protobuf (CastMessage from cast_channel.proto) ----------

    internal static byte[] Encode(string source, string destination, string ns, string payload)
    {
        var ms = new MemoryStream();
        ms.WriteByte(0x08); // protocol_version = CASTV2_1_0
        ms.WriteByte(0x00);
        WriteString(ms, 0x12, source);
        WriteString(ms, 0x1a, destination);
        WriteString(ms, 0x22, ns);
        ms.WriteByte(0x28); // payload_type = STRING
        ms.WriteByte(0x00);
        WriteString(ms, 0x32, payload);
        return ms.ToArray();
    }

    private static void WriteString(MemoryStream ms, byte tag, string s)
    {
        var bytes = Encoding.UTF8.GetBytes(s);
        ms.WriteByte(tag);
        WriteVarint(ms, (ulong)bytes.Length);
        ms.Write(bytes);
    }

    private static void WriteVarint(MemoryStream ms, ulong v)
    {
        while (v >= 0x80)
        {
            ms.WriteByte((byte)(v | 0x80));
            v >>= 7;
        }

        ms.WriteByte((byte)v);
    }

    private static ulong ReadVarint(byte[] b, ref int pos)
    {
        ulong v = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            var x = b[pos++];
            v |= (ulong)(x & 0x7F) << shift;
            if ((x & 0x80) == 0)
            {
                return v;
            }
        }

        throw new InvalidDataException("Bad varint");
    }

    internal static CastMessage Decode(byte[] b)
    {
        var m = new CastMessage();
        var pos = 0;
        while (pos < b.Length)
        {
            var key = ReadVarint(b, ref pos);
            var field = (int)(key >> 3);
            switch ((int)(key & 7))
            {
                case 0:
                    ReadVarint(b, ref pos);
                    break;
                case 2:
                    var len = (int)ReadVarint(b, ref pos);
                    if (pos + len > b.Length)
                    {
                        throw new InvalidDataException("Field runs past the end");
                    }

                    var s = field is 2 or 3 or 4 or 6 ? Encoding.UTF8.GetString(b, pos, len) : null;
                    pos += len;
                    switch (field)
                    {
                        case 2: m.Source = s!; break;
                        case 3: m.Destination = s!; break;
                        case 4: m.Namespace = s!; break;
                        case 6: m.Payload = s!; break;
                    }

                    break;
                case 1:
                    pos += 8;
                    break;
                case 5:
                    pos += 4;
                    break;
                default:
                    throw new InvalidDataException("Unknown wire type");
            }
        }

        return m;
    }
}

/// <summary>One message from a Cast device.</summary>
public sealed class CastMessage
{
    private JsonNode? _json;
    private bool _parsed;

    public string Source { get; set; } = string.Empty;

    public string Destination { get; set; } = string.Empty;

    public string Namespace { get; set; } = string.Empty;

    public string Payload { get; set; } = string.Empty;

    public JsonNode? Json
    {
        get
        {
            if (!_parsed)
            {
                _parsed = true;
                try
                {
                    _json = string.IsNullOrEmpty(Payload) ? null : JsonNode.Parse(Payload);
                }
                catch (JsonException)
                {
                    _json = null;
                }
            }

            return _json;
        }
    }

    public string? Type => Get("type") is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    /// <summary>
    /// A field of the payload by path, or null when any step is missing or not an object. Devices send the same
    /// field name with different shapes (RECEIVER_STATUS has a "status" object, LAUNCH_STATUS a "status" string,
    /// MEDIA_STATUS a "status" array), so never index the JSON directly.
    /// </summary>
    public JsonNode? Get(params string[] path)
    {
        var node = Json;
        foreach (var key in path)
        {
            node = node is JsonObject o ? o[key] : null;
        }

        return node;
    }
}

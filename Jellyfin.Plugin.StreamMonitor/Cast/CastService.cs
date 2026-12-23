using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Cast;

/// <summary>
/// Casts the monitor from the server: starts Google's Default Media Receiver on a Cast device and has it play the
/// monitor's MP4 stream from the plugin. After that the device plays on its own, straight from the server, so no
/// browser or phone has to stay open.
/// </summary>
public class CastService
{
    /// <summary>Google's Default Media Receiver: plays a media URL, no app of our own needed.</summary>
    public const string MediaReceiverId = "CC1AD845";
    public const string NsMedia = "urn:x-cast:com.google.cast.media";

    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(2);

    private readonly CastDiscovery _discovery;
    private readonly Tv.ChannelRegistrar _registrar;
    private readonly ILogger<CastService> _logger;
    private readonly SemaphoreSlim _findLock = new(1, 1);
    private readonly object _activeLock = new();
    private List<CastDevice> _found = new();
    private CastDevice? _active;
    private DateTime _foundAt = DateTime.MinValue;

    public CastService(CastDiscovery discovery, Tv.ChannelRegistrar registrar, ILogger<CastService> logger)
    {
        _discovery = discovery;
        _registrar = registrar;
        _logger = logger;
    }

    /// <summary>Devices found on the network (looked for again after two minutes, or when asked) and any typed in.</summary>
    public async Task<List<CastDevice>> DevicesAsync(bool refresh, CancellationToken ct)
    {
        await _findLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (refresh || DateTime.UtcNow - _foundAt > CacheFor)
            {
                _found = await _discovery.FindAsync(TimeSpan.FromSeconds(3), ct).ConfigureAwait(false);
                _foundAt = DateTime.UtcNow;
                Services.Activity.Add(Services.ActivityKind.Cast, $"Found {_found.Count} Cast device{(_found.Count == 1 ? string.Empty : "s")} on the network");
                _logger.LogInformation("Cast: found {Count} device(s) on the network", _found.Count);
            }
        }
        finally
        {
            _findLock.Release();
        }

        var list = new List<CastDevice>(_found);
        foreach (var d in ManualDevices())
        {
            if (!list.Any(x => x.Host == d.Host && x.Port == d.Port))
            {
                list.Add(d);
            }
        }

        return list;
    }

    /// <summary>Devices typed in on the Cast tab: one per line, "address", "address:port" or "Name = address".</summary>
    public static IEnumerable<CastDevice> ManualDevices()
    {
        var text = Plugin.Instance?.Configuration.CastDevices ?? string.Empty;
        foreach (var raw in text.Split(new[] { '\n', ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var name = string.Empty;
            var addr = raw;
            var eq = raw.IndexOf('=', StringComparison.Ordinal);
            if (eq >= 0)
            {
                name = raw[..eq].Trim();
                addr = raw[(eq + 1)..].Trim();
            }

            var port = 8009;
            var colon = addr.LastIndexOf(':');
            if (colon > 0 && addr.IndexOf(':', StringComparison.Ordinal) == colon && int.TryParse(addr[(colon + 1)..], out var p))
            {
                port = p;
                addr = addr[..colon];
            }

            if (addr.Length == 0)
            {
                continue;
            }

            yield return new CastDevice
            {
                Id = "manual:" + addr + ":" + port,
                Name = name.Length > 0 ? name : addr,
                Host = addr,
                Port = port,
                Manual = true
            };
        }
    }

    /// <summary>Finds a device by name, id or address (as typed in a URL). Looks on the network again if it isn't known.</summary>
    public async Task<CastDevice?> FindDeviceAsync(string nameOrAddress, CancellationToken ct)
    {
        var want = nameOrAddress.Trim();
        CastDevice? Match(List<CastDevice> list) =>
            list.FirstOrDefault(d => d.Name.Equals(want, StringComparison.OrdinalIgnoreCase) || d.Id.Equals(want, StringComparison.OrdinalIgnoreCase)
                || d.Host == want || $"{d.Host}:{d.Port}" == want);
        var found = Match(await DevicesAsync(false, ct).ConfigureAwait(false)) ?? Match(await DevicesAsync(true, ct).ConfigureAwait(false));
        if (found == null && System.Net.IPAddress.TryParse(want, out _))
        {
            // An address that wasn't found on the network: try it anyway.
            found = new CastDevice { Id = want, Name = want, Host = want, Port = 8009 };
        }

        return found;
    }

    /// <summary>The address a Cast device plays the monitor from (the server's local address, or the override in Settings).</summary>
    public string MonitorUrl()
    {
        var key = Plugin.Instance!.Configuration.AccessKey;
        if (string.IsNullOrEmpty(key))
        {
            throw new CastException("The plugin has no access key yet; restart Jellyfin once.");
        }

        return _registrar.BaseUrl() + "/StreamMonitor/tv/live.mp4?key=" + Uri.EscapeDataString(key);
    }

    /// <summary>Has the device play the Stream Monitor, and remembers it as the device being cast to.</summary>
    public async Task CastMonitorAsync(string host, int port, string? name, CancellationToken ct)
    {
        await PlayUrlAsync(host, port, MonitorUrl(), "video/mp4", "Stream Monitor", ct).ConfigureAwait(false);
        lock (_activeLock)
        {
            _active = new CastDevice { Id = $"{host}:{port}", Name = string.IsNullOrEmpty(name) ? host : name, Host = host, Port = port };
        }
    }

    /// <summary>The device the monitor was last cast to (without checking it is still showing it).</summary>
    public CastDevice? LastCast
    {
        get
        {
            lock (_activeLock)
            {
                return _active;
            }
        }
    }

    /// <summary>
    /// The device the monitor was last cast to, if it is still showing it (its media player still running). Forgets
    /// it once the device has moved on to something else or can't be reached.
    /// </summary>
    public async Task<CastDevice?> CurrentAsync(CancellationToken ct)
    {
        CastDevice? d;
        lock (_activeLock)
        {
            d = _active;
        }

        if (d == null)
        {
            return null;
        }

        bool still;
        try
        {
            await using var c = await CastClient.ConnectAsync(d.Host, d.Port, ct).ConfigureAwait(false);
            var app = await GetRunningAppAsync(c, ct).ConfigureAwait(false);
            still = string.Equals(app?["appId"]?.ToString(), MediaReceiverId, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is CastException or System.Net.Sockets.SocketException or IOException or System.Security.Authentication.AuthenticationException or InvalidDataException)
        {
            still = false;
        }

        if (!still)
        {
            lock (_activeLock)
            {
                if (ReferenceEquals(_active, d))
                {
                    _active = null;
                }
            }

            return null;
        }

        return d;
    }

    /// <summary>Starts the Default Media Receiver on the device and has it play the given live video URL.</summary>
    public async Task PlayUrlAsync(string host, int port, string url, string contentType, string title, CancellationToken ct)
    {
        await using var c = await CastClient.ConnectAsync(host, port, ct).ConfigureAwait(false);
        await c.SendAsync("receiver-0", CastClient.NsReceiver, new JsonObject
        {
            ["type"] = "LAUNCH",
            ["appId"] = MediaReceiverId,
            ["requestId"] = c.NextRequestId()
        }, ct).ConfigureAwait(false);

        string? transportId = null;
        string? error = null;
        try
        {
            await c.WaitForAsync(
                m =>
                {
                    if (m.Namespace != CastClient.NsReceiver)
                    {
                        return false;
                    }

                    if (m.Type is "LAUNCH_ERROR" or "INVALID_REQUEST")
                    {
                        error = m.Get("reason")?.ToString() ?? m.Type;
                        return true;
                    }

                    var app = (m.Get("status", "applications") as JsonArray)?
                        .OfType<JsonObject>()
                        .FirstOrDefault(a => string.Equals(a["appId"]?.ToString(), MediaReceiverId, StringComparison.OrdinalIgnoreCase));
                    // Only once the player is ready to take media: a device that was idle reports the app starting
                    // (with a transportId) before its media channel is listening, and a LOAD sent then fails.
                    var ready = app?["namespaces"] is not JsonArray ns || ns.OfType<JsonObject>().Any(n => n["name"]?.ToString() == NsMedia);
                    transportId = ready ? app?["transportId"]?.ToString() : null;
                    return transportId != null;
                },
                TimeSpan.FromSeconds(20),
                ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CastException("The device didn't start its media player within 20 seconds.");
        }

        if (error != null || transportId == null)
        {
            throw new CastException("The device wouldn't start its media player (" + (error ?? "no answer") + ").");
        }

        await c.SendAsync(transportId, CastClient.NsConnection, new JsonObject { ["type"] = "CONNECT" }, ct).ConfigureAwait(false);

        // A player that has only just started lists its media channel before it actually listens on it, and drops
        // what arrives too early (the device then sits on its cast icon). Ask for its media status until it answers.
        if (!await WaitForPlayerAsync(c, transportId, ct).ConfigureAwait(false))
        {
            _logger.LogDebug("Cast: {Host}'s player didn't answer a status request; sending the stream anyway", host);
        }

        // Then send the stream. A just-started player can still turn it down or ignore it; give it a few tries.
        for (var attempt = 1; ; attempt++)
        {
            var result = await LoadAsync(c, transportId, url, contentType, title, ct).ConfigureAwait(false);
            if (result == null)
            {
                break;
            }

            if (attempt >= (result == NoAnswer ? 2 : 4))
            {
                throw new CastException(result == NoAnswer
                    ? "The device started its player but didn't respond to the stream. Try again, or check it can reach " + url.Split('?')[0] + "."
                    : "The device couldn't play the stream (" + result + "). Check it can reach " + url.Split('?')[0] + ".");
            }

            _logger.LogDebug("Cast: {Host} answered the LOAD with {Result}; trying again", host, result);
            await Task.Delay(TimeSpan.FromSeconds(result == NoAnswer ? 0.5 : 2), ct).ConfigureAwait(false);
        }

        Services.Activity.Add(Services.ActivityKind.Cast, $"Casting to {host}", title);
        _logger.LogInformation("Cast: {Title} sent to {Host}:{Port}", title, host, port);
    }

    private const string NoAnswer = "no answer";

    /// <summary>Asks the player for its media status until it answers (up to 15 seconds). True once it does.</summary>
    private static async Task<bool> WaitForPlayerAsync(CastClient c, string transportId, CancellationToken ct)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < until)
        {
            await c.SendAsync(transportId, NsMedia, new JsonObject { ["type"] = "GET_STATUS", ["requestId"] = c.NextRequestId() }, ct).ConfigureAwait(false);
            try
            {
                await c.WaitForAsync(m => m.Namespace == NsMedia && m.Source == transportId, TimeSpan.FromSeconds(1.5), ct).ConfigureAwait(false);
                return true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                // Not listening yet: ask again.
            }
        }

        return false;
    }

    /// <summary>
    /// Sends one LOAD and waits for the answer. Returns null when it plays (or is busy loading), NoAnswer when the
    /// player ignored it, or the failure it reported.
    /// </summary>
    private static async Task<string?> LoadAsync(CastClient c, string transportId, string url, string contentType, string title, CancellationToken ct)
    {
        var loadId = c.NextRequestId();
        await c.SendAsync(transportId, NsMedia, new JsonObject
        {
            ["type"] = "LOAD",
            ["requestId"] = loadId,
            ["autoplay"] = true,
            ["media"] = new JsonObject
            {
                ["contentId"] = url,
                ["contentUrl"] = url,
                ["contentType"] = contentType,
                ["streamType"] = "LIVE",
                ["metadata"] = new JsonObject { ["metadataType"] = 0, ["title"] = title }
            }
        }, ct).ConfigureAwait(false);

        // The player answers the LOAD with its status once the video starts, or with LOAD_FAILED. Any media status
        // from it on the way shows it took the LOAD and is busy loading.
        var id = loadId.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var heard = false;
        try
        {
            var reply = await c.WaitForAsync(
                m =>
                {
                    if (m.Namespace != NsMedia || m.Source != transportId)
                    {
                        return false;
                    }

                    if (m.Get("requestId")?.ToString() == id || m.Type is "LOAD_FAILED" or "LOAD_CANCELLED" or "INVALID_REQUEST")
                    {
                        return true;
                    }

                    // A status naming our stream: it took the LOAD.
                    heard |= m.Payload.Contains(url.Split('?')[0], StringComparison.Ordinal);
                    return false;
                },
                TimeSpan.FromSeconds(12),
                ct).ConfigureAwait(false);
            return reply.Type is "LOAD_FAILED" or "LOAD_CANCELLED" or "INVALID_REQUEST"
                ? reply.Type + (reply.Get("reason") is JsonNode r ? ": " + r : string.Empty)
                : null;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return heard ? null : NoAnswer;
        }
    }

    /// <summary>Stops whatever app the device is running (as "Stop casting" does in Google Home).</summary>
    public async Task<bool> StopAsync(string host, int port, CancellationToken ct)
    {
        lock (_activeLock)
        {
            if (_active != null && _active.Host == host && _active.Port == port)
            {
                _active = null;
            }
        }

        await using var c = await CastClient.ConnectAsync(host, port, ct).ConfigureAwait(false);
        var app = await GetRunningAppAsync(c, ct).ConfigureAwait(false);
        var sessionId = app?["sessionId"]?.ToString();
        if (string.IsNullOrEmpty(sessionId))
        {
            return false;
        }

        Services.Activity.Add(Services.ActivityKind.Cast, $"Stopping the cast to {host}");
        await c.SendAsync("receiver-0", CastClient.NsReceiver, new JsonObject
        {
            ["type"] = "STOP",
            ["sessionId"] = sessionId,
            ["requestId"] = c.NextRequestId()
        }, ct).ConfigureAwait(false);
        try
        {
            await c.WaitForAsync(m => m.Namespace == CastClient.NsReceiver && m.Type == "RECEIVER_STATUS", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }

        return true;
    }

    /// <summary>The name of the app the device is running now, or empty when it is idle.</summary>
    public async Task<string> StatusAsync(string host, int port, CancellationToken ct)
    {
        await using var c = await CastClient.ConnectAsync(host, port, ct).ConfigureAwait(false);
        var app = await GetRunningAppAsync(c, ct).ConfigureAwait(false);
        if (app == null)
        {
            return string.Empty;
        }

        var name = app["displayName"]?.ToString() ?? string.Empty;
        var text = app["statusText"]?.ToString() ?? string.Empty;
        return text.Length > 0 && !text.Equals(name, StringComparison.OrdinalIgnoreCase) ? $"{name}: {text}" : name;
    }

    private static async Task<JsonObject?> GetRunningAppAsync(CastClient c, CancellationToken ct)
    {
        await c.SendAsync("receiver-0", CastClient.NsReceiver, new JsonObject { ["type"] = "GET_STATUS", ["requestId"] = c.NextRequestId() }, ct).ConfigureAwait(false);
        CastMessage status;
        try
        {
            status = await c.WaitForAsync(m => m.Namespace == CastClient.NsReceiver && m.Type == "RECEIVER_STATUS", TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CastException("The device didn't answer.");
        }

        // The idle screen (Backdrop) counts as nothing running.
        return (status.Get("status", "applications") as JsonArray)?
            .OfType<JsonObject>()
            .FirstOrDefault(a => a["isIdleScreen"]?.ToString() != "true" && a["appId"]?.ToString() != "E8C28D3C");
    }
}

/// <summary>A Cast failure with a message fit to show on the page.</summary>
public class CastException : Exception
{
    public CastException(string message)
        : base(message)
    {
    }

    public CastException()
    {
    }

    public CastException(string message, Exception inner)
        : base(message, inner)
    {
    }
}

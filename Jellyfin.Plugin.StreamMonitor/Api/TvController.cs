using System.Globalization;
using System.Text;
using System.Xml;
using Jellyfin.Plugin.StreamMonitor.Cast;
using Jellyfin.Plugin.StreamMonitor.Tv;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Api;

/// <summary>
/// The Stream Monitor Live TV channel: playlist, guide, logo and the stream itself. Jellyfin's Live TV fetches these
/// without signing in, so they are protected by the plugin's access key instead.
/// </summary>
[ApiController]
[Route("StreamMonitor/tv")]
public class TvController : ControllerBase
{
    public const string ChannelId = "streammonitor";
    public const string ChannelName = "Stream Monitor";

    private readonly ChannelRegistrar _registrar;
    private readonly ChannelStreamer _streamer;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly CastService _cast;
    private readonly ILogger<TvController> _logger;
    private readonly Services.MonitorViewers _viewers;

    public TvController(ChannelRegistrar registrar, ChannelStreamer streamer, IHostApplicationLifetime lifetime, CastService cast, Services.MonitorViewers viewers, ILogger<TvController> logger)
    {
        _viewers = viewers;
        _logger = logger;
        _registrar = registrar;
        _streamer = streamer;
        _lifetime = lifetime;
        _cast = cast;
    }

    private string BaseUrl()
    {
        var configured = Plugin.Instance!.Configuration.ServerBaseUrl?.Trim().TrimEnd('/');
        return !string.IsNullOrEmpty(configured) ? configured : $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
    }

    [HttpGet("playlist.m3u")]
    [AllowAnonymous]
    public IActionResult Playlist([FromQuery] string? key)
    {
        if (!_registrar.KeyOk(key) || !Plugin.Instance!.Configuration.ChannelEnabled)
        {
            return Unauthorized();
        }

        var k = Uri.EscapeDataString(key!);
        var b = BaseUrl();
        var number = Plugin.Instance.Configuration.ChannelNumber?.Trim();
        var sb = new StringBuilder();
        sb.Append("#EXTM3U x-tvg-url=\"").Append(b).Append("/StreamMonitor/tv/guide.xml?key=").Append(k).Append("\"\n");
        sb.Append("#EXTINF:-1 tvg-id=\"").Append(ChannelId).Append('"');
        if (!string.IsNullOrEmpty(number))
        {
            sb.Append(" tvg-chno=\"").Append(number.Replace("\"", string.Empty, StringComparison.Ordinal)).Append('"');
        }

        sb.Append(" tvg-name=\"").Append(ChannelName).Append("\" tvg-logo=\"").Append(b).Append("/StreamMonitor/tv/logo.png?v=3\" group-title=\"Jellyfin\",")
            .Append(ChannelName).Append('\n');
        sb.Append(b).Append("/StreamMonitor/tv/live.ts?key=").Append(k).Append('\n');
        return Content(sb.ToString(), "audio/x-mpegurl", Encoding.UTF8);
    }

    /// <summary>A guide with one "Stream Monitor" programme per hour for three days, so the channel shows in the guide.</summary>
    [HttpGet("guide.xml")]
    [AllowAnonymous]
    public IActionResult Guide([FromQuery] string? key)
    {
        if (!_registrar.KeyOk(key))
        {
            return Unauthorized();
        }

        var sb = new StringBuilder();
        using (var w = XmlWriter.Create(sb, new XmlWriterSettings { Indent = true, OmitXmlDeclaration = false }))
        {
            w.WriteStartElement("tv");
            w.WriteAttributeString("generator-info-name", "Jellyfin Stream Monitor");
            w.WriteStartElement("channel");
            w.WriteAttributeString("id", ChannelId);
            w.WriteElementString("display-name", ChannelName);
            w.WriteStartElement("icon");
            w.WriteAttributeString("src", BaseUrl() + "/StreamMonitor/tv/logo.png?v=3");
            w.WriteEndElement();
            w.WriteEndElement();
            var start = DateTime.UtcNow.Date.AddDays(-1);
            for (var t = start; t < start.AddDays(4); t = t.AddHours(1))
            {
                w.WriteStartElement("programme");
                w.WriteAttributeString("start", t.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000");
                w.WriteAttributeString("stop", t.AddHours(1).ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture) + " +0000");
                w.WriteAttributeString("channel", ChannelId);
                w.WriteElementString("title", ChannelName);
                w.WriteElementString("desc", "Live view of everything streaming from this Jellyfin server: Live TV, recordings and local media, with the latest history.");

                // The cover for "On Now" and the programme details. The ?v= changes with the picture, as Jellyfin only
                // fetches a programme picture again when its address changes.
                w.WriteStartElement("icon");
                w.WriteAttributeString("src", BaseUrl() + "/StreamMonitor/tv/cover.png?v=1");
                w.WriteEndElement();
                w.WriteEndElement();
            }

            w.WriteEndElement();
        }

        return Content(sb.ToString().Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"", StringComparison.Ordinal), "application/xml", Encoding.UTF8);
    }

    /// <summary>
    /// The channel logo: the full Stream Monitor logo on a transparent background, 16:9 with the name, so it shows
    /// whole in wide cards and the guide; square cards crop it to the centre, where the logo is. The ?v= in its address changes with the picture,
    /// as Jellyfin only fetches a channel logo again when its address changes.
    /// </summary>
    [HttpGet("logo.png")]
    [AllowAnonymous]
    public IActionResult Logo() => Picture("logo.png");

    /// <summary>
    /// The programme cover: the logo centred on a plain dark grey 16:9 card, with the same border as other channels'
    /// covers. Also answers at snapshot.png, the cover's address up to 1.2.3, for guide entries not refreshed yet.
    /// </summary>
    [HttpGet("cover.png")]
    [HttpGet("snapshot.png")]
    [AllowAnonymous]
    public IActionResult Cover() => Picture("cover.png");

    private IActionResult Picture(string file)
    {
        var asm = typeof(TvController).Assembly;
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(".Tv." + file, StringComparison.Ordinal));
        return name == null ? NotFound() : File(asm.GetManifestResourceStream(name)!, "image/png");
    }

    /// <summary>One picture of the channel as it looks now (for the settings page preview). Admins only.</summary>
    [HttpGet("preview.png")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult Preview()
    {
        var c = _streamer.Draw(1280, 720);
        return File(PngWriter.Encode(c), "image/png");
    }

    [HttpGet("live.ts")]
    [AllowAnonymous]
    public Task Live([FromQuery] string? key)
        => Stream(key, false, Plugin.Instance!.Configuration.ChannelEnabled);

    /// <summary>
    /// The monitor as fragmented MP4, which Cast devices (and most other players) can play from a URL. Unlike the
    /// Live TV stream it works with the channel turned off.
    /// </summary>
    [HttpGet("live.mp4")]
    [AllowAnonymous]
    public Task LiveMp4([FromQuery] string? key) => Stream(key, true, true);

    private async Task Stream(string? key, bool mp4, bool enabled)
    {
        if (!_registrar.KeyOk(key) || !enabled)
        {
            Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!_streamer.Available)
        {
            Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        Response.StatusCode = StatusCodes.Status200OK;
        Response.ContentType = mp4 ? "video/mp4" : "video/mp2t";
        Response.Headers.CacheControl = "no-store";
        await Response.StartAsync(HttpContext.RequestAborted).ConfigureAwait(false);

        // Also stop when Jellyfin shuts down: an open live stream would otherwise hold up the shutdown.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted, _lifetime.ApplicationStopping);
        if (!mp4)
        {
            // Viewers of the Live TV channel already show up through their Jellyfin session.
            await _streamer.RunAsync(Response.Body, cts.Token, false).ConfigureAwait(false);
            return;
        }

        // An MP4 viewer (a Cast device, Home Assistant...) comes straight here, so list it on the monitor ourselves.
        var address = HttpContext.Connection.RemoteIpAddress?.MapToIPv4().ToString() ?? "unknown";
        var cast = _cast.LastCast;
        var isCast = cast != null && cast.Host == address;
        var viewer = _viewers.Started(address, isCast ? cast!.Name : null, isCast ? cast!.Host : null, isCast ? cast!.Port : null, ChannelStreamer.Size().H);
        try
        {
            await _streamer.RunAsync(Response.Body, cts.Token, true, viewer).ConfigureAwait(false);
        }
        finally
        {
            _viewers.Stopped(viewer);
        }
    }

    /// <summary>
    /// Casts the monitor to a Cast device, for Home Assistant and the like (GET or POST, no sign-in, needs the access
    /// key). device = the device's name (as on the Cast tab) or its IP address.
    /// e.g. /StreamMonitor/tv/cast?key=...&amp;device=Living%20Room%20TV
    /// </summary>
    [HttpGet("cast")]
    [HttpPost("cast")]
    [AllowAnonymous]
    public Task<IActionResult> Cast([FromQuery] string? key, [FromQuery] string? device, CancellationToken ct)
        => OnDevice(key, device, async d => { await _cast.CastMonitorAsync(d.Host, d.Port, d.Name, ct).ConfigureAwait(false); return new { Cast = true, Device = d.Name }; }, ct);

    /// <summary>Stops casting on a device (whatever it is playing). Same parameters as cast.</summary>
    [HttpGet("cast/stop")]
    [HttpPost("cast/stop")]
    [AllowAnonymous]
    public Task<IActionResult> CastStop([FromQuery] string? key, [FromQuery] string? device, CancellationToken ct)
        => OnDevice(key, device, async d => new { Stopped = await _cast.StopAsync(d.Host, d.Port, ct).ConfigureAwait(false), Device = d.Name }, ct);

    private async Task<IActionResult> OnDevice(string? key, string? device, Func<CastDevice, Task<object>> action, CancellationToken ct)
    {
        if (!_registrar.KeyOk(key))
        {
            return Unauthorized();
        }

        if (string.IsNullOrWhiteSpace(device))
        {
            return BadRequest(new { Error = "Say which device: device=<name or IP address>." });
        }

        try
        {
            var d = await _cast.FindDeviceAsync(device, ct).ConfigureAwait(false);
            if (d == null)
            {
                return NotFound(new { Error = $"No Cast device called \"{device}\" found. Use its name as shown on the Cast tab, or its IP address." });
            }

            return Ok(await action(d).ConfigureAwait(false));
        }
        catch (Exception ex) when (CastController.IsDeviceError(ex))
        {
            Services.Activity.Add(Services.ActivityKind.Error, $"Casting to {device} failed: {CastController.Describe(ex)}");
            _logger.LogWarning(ex, "Cast to {Device} failed", device);
            return Conflict(new { Error = CastController.Describe(ex) });
        }
    }
}

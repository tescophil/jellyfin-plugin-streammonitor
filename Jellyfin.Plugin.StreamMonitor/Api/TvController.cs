using System.Globalization;
using System.Text;
using System.Xml;
using Jellyfin.Plugin.StreamMonitor.Tv;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;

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

    public TvController(ChannelRegistrar registrar, ChannelStreamer streamer, IHostApplicationLifetime lifetime)
    {
        _registrar = registrar;
        _streamer = streamer;
        _lifetime = lifetime;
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

        sb.Append(" tvg-name=\"").Append(ChannelName).Append("\" tvg-logo=\"").Append(b).Append("/StreamMonitor/tv/logo.png?v=2\" group-title=\"Jellyfin\",")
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
            w.WriteAttributeString("src", BaseUrl() + "/StreamMonitor/tv/logo.png?v=2");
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

                // A picture for "On Now" and the programme details: a snapshot of the monitor. Each hour has its own
                // address, as Jellyfin fetches a programme picture once (when first shown) and keeps it.
                w.WriteStartElement("icon");
                w.WriteAttributeString("src", $"{BaseUrl()}/StreamMonitor/tv/snapshot.png?key={Uri.EscapeDataString(key!)}&hour={t.ToString("yyyyMMddHH", CultureInfo.InvariantCulture)}");
                w.WriteEndElement();
                w.WriteEndElement();
            }

            w.WriteEndElement();
        }

        return Content(sb.ToString().Replace("encoding=\"utf-16\"", "encoding=\"utf-8\"", StringComparison.Ordinal), "application/xml", Encoding.UTF8);
    }

    /// <summary>
    /// The channel logo: the full Stream Monitor logo, 16:9 with the name, so it shows whole in wide cards and the
    /// guide; square cards crop it to the centre, where the logo is. The ?v= in its address changes with the picture,
    /// as Jellyfin only fetches a channel logo again when its address changes.
    /// </summary>
    [HttpGet("logo.png")]
    [AllowAnonymous]
    public IActionResult Logo()
    {
        var asm = typeof(TvController).Assembly;
        var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith(".Tv.logo.png", StringComparison.Ordinal));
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

    /// <summary>A snapshot of the monitor as it is now, for the guide's programme pictures (Jellyfin fetches it).</summary>
    [HttpGet("snapshot.png")]
    [AllowAnonymous]
    public IActionResult Snapshot([FromQuery] string? key)
    {
        if (!_registrar.KeyOk(key))
        {
            return Unauthorized();
        }

        Response.Headers.CacheControl = "no-store";
        return File(PngWriter.Encode(_streamer.Draw(1280, 720)), "image/png");
    }

    [HttpGet("live.ts")]
    [AllowAnonymous]
    public async Task Live([FromQuery] string? key)
    {
        if (!_registrar.KeyOk(key) || !Plugin.Instance!.Configuration.ChannelEnabled)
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
        Response.ContentType = "video/mp2t";
        Response.Headers.CacheControl = "no-store";
        await Response.StartAsync(HttpContext.RequestAborted).ConfigureAwait(false);

        // Also stop when Jellyfin shuts down: an open live stream would otherwise hold up the shutdown.
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted, _lifetime.ApplicationStopping);
        await _streamer.RunAsync(Response.Body, cts.Token).ConfigureAwait(false);
    }
}

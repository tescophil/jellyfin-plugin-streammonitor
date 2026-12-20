using System.Net.Sockets;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Jellyfin.Plugin.StreamMonitor.Cast;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Api;

/// <summary>The Cast tab: find Cast devices and start a channel (or anything else) playing on one from the server.</summary>
[ApiController]
[Route("StreamMonitor/Cast")]
[Authorize(Policy = "RequiresElevation")]
public partial class CastController : ControllerBase
{
    private readonly CastService _cast;
    private readonly IServerConfigurationManager _serverConfig;
    private readonly IUserManager _users;
    private readonly IServerApplicationHost _host;
    private readonly ILogger<CastController> _logger;

    public CastController(CastService cast, IServerConfigurationManager serverConfig, IUserManager users, IServerApplicationHost host, ILogger<CastController> logger)
    {
        _cast = cast;
        _serverConfig = serverConfig;
        _users = users;
        _host = host;
        _logger = logger;
    }

    /// <summary>Cast devices on the network plus any typed in on the Cast tab. refresh=true looks again now.</summary>
    [HttpGet("Devices")]
    public async Task<IActionResult> Devices([FromQuery] bool refresh, CancellationToken ct)
    {
        var list = await _cast.DevicesAsync(refresh, ct).ConfigureAwait(false);
        return Ok(new { Devices = list, ServerAddress = Plugin.Instance!.Configuration.CastServerAddress ?? string.Empty });
    }

    /// <summary>What a device is doing now (the name of the app it is running, or empty when idle).</summary>
    [HttpGet("Status")]
    public async Task<IActionResult> Status([FromQuery] string host, [FromQuery] int port = 8009, CancellationToken ct = default)
    {
        try
        {
            return Ok(new { Status = await _cast.StatusAsync(host, port, ct).ConfigureAwait(false) });
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return Ok(new { Status = (string?)null, Error = Describe(ex) });
        }
    }

    public class PlayRequest
    {
        public string Host { get; set; } = string.Empty;

        public int Port { get; set; } = 8009;

        public CastItem Item { get; set; } = new();

        /// <summary>Address the device plays from; blank = the saved one, or the address the page is open on.</summary>
        public string? ServerAddress { get; set; }

        public string? ServerId { get; set; }

        /// <summary>The device's name, which Jellyfin shows for the cast session.</summary>
        public string? DeviceName { get; set; }

        /// <summary>Keep ServerAddress for next time.</summary>
        public bool Remember { get; set; }
    }

    /// <summary>
    /// Starts Jellyfin's Cast receiver on the device and has it play the item, signed in as the admin who pressed
    /// Cast (as when casting from the Jellyfin app). The device then plays on its own; nothing needs to stay open.
    /// </summary>
    [HttpPost("Play")]
    public async Task<IActionResult> Play([FromBody] PlayRequest req, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(req.Host) || string.IsNullOrWhiteSpace(req.Item?.Id))
        {
            return BadRequest(new { Error = "Pick a device and something to play." });
        }

        var token = AccessToken();
        var userId = User.FindFirst("Jellyfin-UserId")?.Value;
        if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(userId))
        {
            return BadRequest(new { Error = "Couldn't read your sign-in to hand to the Cast device. Sign out and in again, then retry." });
        }

        var cfg = Plugin.Instance!.Configuration;
        var address = (req.ServerAddress ?? string.Empty).Trim().TrimEnd('/');
        if (req.Remember && address != (cfg.CastServerAddress ?? string.Empty))
        {
            cfg.CastServerAddress = address;
            Plugin.Instance.SaveConfiguration();
        }

        if (address.Length == 0)
        {
            address = (cfg.CastServerAddress ?? string.Empty).Trim().TrimEnd('/');
        }

        if (address.Length == 0)
        {
            address = $"{Request.Scheme}://{Request.Host}{Request.PathBase}";
        }

        var login = new CastLogin
        {
            ServerAddress = address,
            AccessToken = token,
            UserId = userId.Replace("-", string.Empty, StringComparison.Ordinal),
            ServerId = req.ServerId,
            ServerVersion = _host.ApplicationVersionString
        };

        var appId = ReceiverAppId(userId);
        try
        {
            await _cast.PlayAsync(req.Host.Trim(), req.Port > 0 ? req.Port : 8009, appId, req.Item!, login, req.DeviceName, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            _logger.LogWarning(ex, "Cast to {Host} failed", req.Host);
            return StatusCode(502, new { Error = Describe(ex) });
        }

        return Ok(new { ServerAddress = address, ReceiverId = appId });
    }

    public class StopRequest
    {
        public string Host { get; set; } = string.Empty;

        public int Port { get; set; } = 8009;
    }

    /// <summary>Stops whatever the device is playing and closes the app on it.</summary>
    [HttpPost("Stop")]
    public async Task<IActionResult> Stop([FromBody] StopRequest req, CancellationToken ct)
    {
        try
        {
            return Ok(new { Stopped = await _cast.StopAsync(req.Host.Trim(), req.Port > 0 ? req.Port : 8009, ct).ConfigureAwait(false) });
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            return StatusCode(502, new { Error = Describe(ex) });
        }
    }

    /// <summary>The Cast receiver this user picked in their playback settings, else the server's first (Jellyfin stable).</summary>
    private string ReceiverAppId(string userId)
    {
        var apps = _serverConfig.Configuration.CastReceiverApplications ?? Array.Empty<MediaBrowser.Model.System.CastReceiverApplication>();
        try
        {
            if (Guid.TryParse(userId, out var id))
            {
                var mine = _users.GetUserById(id)?.CastReceiverId;
                if (!string.IsNullOrEmpty(mine) && apps.Any(a => a.Id == mine))
                {
                    return mine;
                }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Cast: couldn't read the user's Cast receiver setting");
        }

        return apps.FirstOrDefault(a => !string.IsNullOrEmpty(a.Id))?.Id ?? CastService.DefaultReceiverId;
    }

    /// <summary>The caller's Jellyfin access token, from Jellyfin's sign-in claims or the request itself.</summary>
    private string? AccessToken()
    {
        var token = User.FindFirst("Jellyfin-Token")?.Value;
        if (!string.IsNullOrEmpty(token))
        {
            return token;
        }

        foreach (var header in new[] { "Authorization", "X-Emby-Authorization" })
        {
            var m = TokenInHeader().Match(Request.Headers[header].ToString());
            if (m.Success)
            {
                return m.Groups[1].Value;
            }
        }

        var direct = Request.Headers["X-Emby-Token"].ToString();
        if (!string.IsNullOrEmpty(direct))
        {
            return direct;
        }

        var q = Request.Query["api_key"].ToString();
        return string.IsNullOrEmpty(q) ? Request.Query["ApiKey"].ToString() : q;
    }

    [GeneratedRegex("Token=\"([^\"]+)\"", RegexOptions.IgnoreCase)]
    private static partial Regex TokenInHeader();

    private static bool IsDeviceError(Exception ex) => ex is CastException or SocketException or IOException
        or System.Security.Authentication.AuthenticationException or InvalidDataException;

    private static string Describe(Exception ex) => ex switch
    {
        CastException => ex.Message,
        SocketException se when se.SocketErrorCode is SocketError.ConnectionRefused => "The device refused the connection (is it a Cast device?).",
        SocketException se when se.SocketErrorCode is SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable
            => "Couldn't reach the device from the server.",
        _ => "Couldn't talk to the device: " + ex.Message
    };
}

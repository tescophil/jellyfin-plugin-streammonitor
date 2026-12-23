using System.Net.Sockets;
using Jellyfin.Plugin.StreamMonitor.Cast;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Api;

/// <summary>Casting the monitor to a Google Cast device, for the Cast tab (admins). See TvController for the key-protected URLs.</summary>
[ApiController]
[Route("StreamMonitor/Cast")]
[Authorize(Policy = "RequiresElevation")]
public class CastController : ControllerBase
{
    private readonly CastService _cast;
    private readonly ILogger<CastController> _logger;

    public CastController(CastService cast, ILogger<CastController> logger)
    {
        _cast = cast;
        _logger = logger;
    }

    /// <summary>Cast devices on the network plus any typed in on the Cast tab. refresh=true looks again now.</summary>
    [HttpGet("Devices")]
    public async Task<IActionResult> Devices([FromQuery] bool refresh, CancellationToken ct)
        => Ok(new { Devices = await _cast.DevicesAsync(refresh, ct).ConfigureAwait(false) });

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

    /// <summary>The device the monitor is being cast to now, or null.</summary>
    [HttpGet("Current")]
    public async Task<IActionResult> Current(CancellationToken ct) => Ok(new { Device = await _cast.CurrentAsync(ct).ConfigureAwait(false) });

    public class DeviceRequest
    {
        public string Host { get; set; } = string.Empty;

        public int Port { get; set; } = 8009;

        public string? Name { get; set; }
    }

    /// <summary>Plays the monitor on the device.</summary>
    [HttpPost("Play")]
    public Task<IActionResult> Play([FromBody] DeviceRequest req, CancellationToken ct)
        => Run(req.Host, req.Port, async (h, p) => { await _cast.CastMonitorAsync(h, p, req.Name, ct).ConfigureAwait(false); return new { Ok = true }; });

    /// <summary>Stops whatever the device is playing and closes the app on it.</summary>
    [HttpPost("Stop")]
    public Task<IActionResult> Stop([FromBody] DeviceRequest req, CancellationToken ct)
        => Run(req.Host, req.Port, async (h, p) => new { Stopped = await _cast.StopAsync(h, p, ct).ConfigureAwait(false) });

    private async Task<IActionResult> Run(string host, int port, Func<string, int, Task<object>> action)
    {
        if (string.IsNullOrWhiteSpace(host))
        {
            return BadRequest(new { Error = "Pick a device." });
        }

        try
        {
            return Ok(await action(host.Trim(), port > 0 ? port : 8009).ConfigureAwait(false));
        }
        catch (Exception ex) when (IsDeviceError(ex))
        {
            Services.Activity.Add(Services.ActivityKind.Error, $"Casting to {host} failed: {Describe(ex)}");
            _logger.LogWarning(ex, "Cast to {Host} failed", host);
            return Conflict(new { Error = Describe(ex) });
        }
    }

    /// <summary>Anything but a cancelled request or running out of memory: shown on the page rather than as a bare 500.</summary>
    internal static bool IsDeviceError(Exception ex) => ex is not OperationCanceledException and not OutOfMemoryException;

    internal static string Describe(Exception ex) => ex switch
    {
        CastException => ex.Message,
        SocketException se when se.SocketErrorCode is SocketError.ConnectionRefused => "The device refused the connection (is it a Cast device?).",
        SocketException se when se.SocketErrorCode is SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable
            => "Couldn't reach the device from the server.",
        SocketException or IOException or System.Security.Authentication.AuthenticationException or InvalidDataException
            => "Couldn't talk to the device: " + ex.Message,
        _ => "Casting failed: " + ex.GetType().Name + ": " + ex.Message
    };
}

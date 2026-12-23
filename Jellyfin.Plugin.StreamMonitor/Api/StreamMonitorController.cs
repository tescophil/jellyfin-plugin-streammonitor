using Jellyfin.Plugin.StreamMonitor.Services;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Api;

/// <summary>Admin endpoints for the Stream Monitor dashboard page.</summary>
[ApiController]
[Route("StreamMonitor")]
[Authorize(Policy = "RequiresElevation")]
public class StreamMonitorController : ControllerBase
{
    private readonly ISessionManager _sessions;
    private readonly ILiveTvManager _liveTv;
    private readonly NowService _now;
    private readonly Tv.ChannelRegistrar _registrar;
    private readonly HistoryStore _history;
    private readonly PlaybackStopper _stopper;
    private readonly ILogger<StreamMonitorController> _logger;

    public StreamMonitorController(
        ISessionManager sessions,
        ILiveTvManager liveTv,
        NowService now,
        Tv.ChannelRegistrar registrar,
        HistoryStore history,
        PlaybackStopper stopper,
        ILogger<StreamMonitorController> logger)
    {
        _sessions = sessions;
        _liveTv = liveTv;
        _now = now;
        _registrar = registrar;
        _history = history;
        _stopper = stopper;
        _logger = logger;
    }

    /// <summary>Everything streaming now (one row per stream), recordings in progress, and CPU use.</summary>
    [HttpGet("Now")]
    public IActionResult GetNow()
    {
        var snap = _now.Snapshot();
        return Ok(new
        {
            snap.Now,
            snap.Streams,
            snap.Counts,
            snap.Cpu,
            snap.RefreshSeconds,
            Channel = new { Enabled = Plugin.Instance!.Configuration.ChannelEnabled, Registered = _registrar.IsRegistered() }
        });
    }

    /// <summary>A page of the history, newest first. group: livetv, recordings or local.</summary>
    [HttpGet("History")]
    public IActionResult GetHistory([FromQuery] string? group, [FromQuery] string? user, [FromQuery] string? search, [FromQuery] int page = 0, [FromQuery] int size = 10)
    {
        var (items, total, users) = _history.Query(group, user, search, page, size);
        return Ok(new { Items = items, Total = total, Users = users });
    }

    [HttpPost("History/Clear")]
    public IActionResult ClearHistory()
    {
        _history.Clear();
        return Ok();
    }

    [HttpDelete("History/{id}")]
    public IActionResult DeleteHistory([FromRoute] string id) => Ok(new { Deleted = _history.Delete(id) });

    /// <summary>What the plugin did (last 1000 entries), newer than <paramref name="after"/>.</summary>
    [HttpGet("Activity")]
    public IActionResult GetActivity([FromQuery] long after = 0) =>
        Ok(Activity.Since(after).Select(e => new { e.Id, e.Time, Kind = e.Kind.ToString(), e.Channel, e.Message }));

    [HttpPost("Activity/Clear")]
    public IActionResult ClearActivity()
    {
        Activity.Clear();
        return Ok();
    }

    public class CommandRequest
    {
        public string SessionId { get; set; } = string.Empty;

        /// <summary>Stop, PlayPause, or Message.</summary>
        public string Command { get; set; } = string.Empty;

        public string? Text { get; set; }
    }

    /// <summary>Sends a playback command or a message to a session.</summary>
    [HttpPost("Command")]
    public async Task<IActionResult> Command([FromBody] CommandRequest req, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(req.SessionId))
        {
            return BadRequest("No session");
        }

        try
        {
            switch (req.Command)
            {
                case "Stop":
                    var stopping = _sessions.Sessions.FirstOrDefault(s => s.Id == req.SessionId);
                    Activity.Add(ActivityKind.Stream, $"Stop pressed on the dashboard for {stopping?.UserName} on {stopping?.DeviceName}", stopping?.FullNowPlayingItem?.Name);
                    return Ok(new { Forced = await _stopper.StopAsync(req.SessionId, ct).ConfigureAwait(false) });
                case "PlayPause":
                    await _sessions.SendPlaystateCommand(null, req.SessionId, new PlaystateRequest { Command = PlaystateCommand.PlayPause }, ct).ConfigureAwait(false);
                    break;
                case "Message":
                    if (string.IsNullOrWhiteSpace(req.Text))
                    {
                        return BadRequest("No message");
                    }

                    await _sessions.SendMessageCommand(null, req.SessionId, new MessageCommand { Header = "Message from the server", Text = req.Text.Trim(), TimeoutMs = 10000 }, ct).ConfigureAwait(false);
                    break;
                default:
                    return BadRequest("Unknown command");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            Activity.Add(ActivityKind.Error, $"Could not send {req.Command}: {ex.Message}");
            _logger.LogWarning(ex, "Stream Monitor could not send {Command} to session {Session}", req.Command, req.SessionId);
            return StatusCode(500, ex.Message);
        }

        return Ok();
    }

    public class StopRecordingRequest
    {
        public string TimerId { get; set; } = string.Empty;
    }

    /// <summary>Stops a recording in progress (cancels its Live TV timer; what was recorded so far is kept).</summary>
    [HttpPost("StopRecording")]
    public async Task<IActionResult> StopRecording([FromBody] StopRecordingRequest req)
    {
        if (string.IsNullOrEmpty(req.TimerId))
        {
            return BadRequest("No recording");
        }

        try
        {
            await _liveTv.CancelTimer(req.TimerId).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Activity.Add(ActivityKind.Error, $"Could not stop the recording: {ex.Message}");
            _logger.LogWarning(ex, "Stream Monitor could not stop recording {Timer}", req.TimerId);
            return StatusCode(500, ex.Message);
        }

        return Ok();
    }
}

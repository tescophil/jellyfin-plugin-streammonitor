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
    private readonly ILogger<StreamMonitorController> _logger;

    public StreamMonitorController(
        ISessionManager sessions,
        ILiveTvManager liveTv,
        NowService now,
        Tv.ChannelRegistrar registrar,
        HistoryStore history,
        ILogger<StreamMonitorController> logger)
    {
        _sessions = sessions;
        _liveTv = liveTv;
        _now = now;
        _registrar = registrar;
        _history = history;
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
                    return Ok(new { Forced = await StopAsync(req.SessionId, ct).ConfigureAwait(false) });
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
            _logger.LogWarning(ex, "Stream Monitor could not send {Command} to session {Session}", req.Command, req.SessionId);
            return StatusCode(500, ex.Message);
        }

        return Ok();
    }

    /// <summary>
    /// Asks the app to stop. If it doesn't within a few seconds (it crashed or lost its connection, so Jellyfin still
    /// lists a "ghost" stream), ends the playback on the server instead, which also closes any Live TV tuner stream.
    /// Returns true when it had to do that.
    /// </summary>
    private async Task<bool> StopAsync(string sessionId, CancellationToken ct)
    {
        var session = _sessions.Sessions.FirstOrDefault(s => s.Id == sessionId);
        var item = session?.FullNowPlayingItem;
        if (session == null || item == null)
        {
            return false;
        }

        // Always ask the app first (even one that looks gone), so a quiet but working app stops normally.
        if (session.SupportsRemoteControl)
        {
            try
            {
                await _sessions.SendPlaystateCommand(null, sessionId, new PlaystateRequest { Command = PlaystateCommand.Stop }, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Stop command to session {Session} failed; ending it on the server", sessionId);
            }

            for (var i = 0; i < 10; i++)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
                var now = _sessions.Sessions.FirstOrDefault(s => s.Id == sessionId);
                if (now?.FullNowPlayingItem == null || now.FullNowPlayingItem.Id != item.Id)
                {
                    return false;
                }
            }
        }

        var ps = session.PlayState;
        _logger.LogInformation(
            "Stream Monitor: {App} on {Device} ({User}) did not stop {Item}; ending the playback on the server",
            session.Client, session.DeviceName, session.UserName, item.Name);
        await _sessions.OnPlaybackStopped(new PlaybackStopInfo
        {
            SessionId = sessionId,
            ItemId = item.Id,
            PositionTicks = ps?.PositionTicks,
            MediaSourceId = ps?.MediaSourceId,
            LiveStreamId = ps?.LiveStreamId
        }).ConfigureAwait(false);
        return true;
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
            _logger.LogWarning(ex, "Stream Monitor could not stop recording {Timer}", req.TimerId);
            return StatusCode(500, ex.Message);
        }

        return Ok();
    }
}

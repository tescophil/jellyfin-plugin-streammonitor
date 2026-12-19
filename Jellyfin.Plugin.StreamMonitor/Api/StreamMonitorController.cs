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
    private readonly StreamDescriber _describer;
    private readonly PlaybackTracker _tracker;
    private readonly HistoryStore _history;
    private readonly ILogger<StreamMonitorController> _logger;

    public StreamMonitorController(
        ISessionManager sessions,
        ILiveTvManager liveTv,
        StreamDescriber describer,
        PlaybackTracker tracker,
        HistoryStore history,
        ILogger<StreamMonitorController> logger)
    {
        _sessions = sessions;
        _liveTv = liveTv;
        _describer = describer;
        _tracker = tracker;
        _history = history;
        _logger = logger;
    }

    /// <summary>Everything streaming now (one row per stream), recordings in progress, and CPU use.</summary>
    [HttpGet("Now")]
    public IActionResult GetNow()
    {
        var now = DateTime.UtcNow;
        var rows = new List<StreamRecord>();
        foreach (var s in _sessions.Sessions.Where(s => s.FullNowPlayingItem != null))
        {
            try
            {
                if (_describer.Describe(s) is { } r)
                {
                    r.Start = _tracker.StartOf(r.Id) ?? now;
                    rows.Add(r);
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                _logger.LogDebug(ex, "Could not describe session {Session}", s.Id);
            }
        }

        rows.AddRange(_tracker.Recordings());
        rows = rows.OrderBy(r => r.Start).ToList();
        var (ffmpeg, ffmpegCount) = CpuMonitor.Ffmpeg();
        return Ok(new
        {
            Now = now,
            Streams = rows,
            Counts = new
            {
                Streams = rows.Count,
                LiveTv = rows.Count(r => r.Kind == StreamKinds.LiveTv),
                Recording = rows.Count(r => r.Kind == StreamKinds.Recording),
                Local = rows.Count(r => r.Group == "local"),
                Recordings = rows.Count(r => r.Group == "recordings"),
                Transcoding = rows.Count(r => r.Method == "Transcode"),
                Bandwidth = rows.Where(r => r.Kind != StreamKinds.Recording).Sum(r => (long)(r.Bitrate ?? 0))
            },
            Cpu = new
            {
                Machine = CpuMonitor.Machine(),
                Jellyfin = CpuMonitor.Jellyfin(),
                Ffmpeg = ffmpeg,
                FfmpegCount = ffmpegCount,
                Cores = Environment.ProcessorCount
            },
            RefreshSeconds = Math.Clamp(Plugin.Instance!.Configuration.RefreshSeconds, 2, 60)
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
                    await _sessions.SendPlaystateCommand(null, req.SessionId, new PlaystateRequest { Command = PlaystateCommand.Stop }, ct).ConfigureAwait(false);
                    break;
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

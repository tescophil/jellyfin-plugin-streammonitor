using MediaBrowser.Controller.Session;
using MediaBrowser.Model.Session;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>Stops a playback, for the dashboard page and for <see cref="LiveBufferTrimmer"/>.</summary>
public class PlaybackStopper
{
    private readonly ISessionManager _sessions;
    private readonly ILogger<PlaybackStopper> _logger;

    public PlaybackStopper(ISessionManager sessions, ILogger<PlaybackStopper> logger)
    {
        _sessions = sessions;
        _logger = logger;
    }

    /// <summary>
    /// Asks the app to stop. If it doesn't within a few seconds (it crashed or lost its connection, so Jellyfin still
    /// lists a "ghost" stream), ends the playback on the server instead, which also closes any Live TV tuner stream.
    /// Returns true when it had to do that.
    /// </summary>
    public async Task<bool> StopAsync(string sessionId, CancellationToken ct)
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
        Activity.Add(ActivityKind.Stream, $"{session.UserName} on {session.DeviceName} {(session.SupportsRemoteControl ? "didn't stop when asked" : "can't be told to stop")}; ended on the server", item.Name);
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
}

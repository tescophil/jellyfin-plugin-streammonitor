using System.Diagnostics;
using Jellyfin.Plugin.StreamMonitor.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Tv;

/// <summary>
/// Makes the Stream Monitor channel's video: draws the monitor once a second and has Jellyfin's ffmpeg turn the
/// pictures into an H.264 MPEG-TS stream with a silent audio track (some TV apps won't play video with no sound).
/// It only runs while someone is watching the channel.
/// </summary>
public class ChannelStreamer
{
    /// <summary>Pictures drawn per second; ffmpeg repeats each one to make a normal frame rate.</summary>
    private const int DrawRate = 1;

    /// <summary>Frame rate sent to the TV.</summary>
    private const int OutputRate = 5;

    /// <summary>
    /// Frame rate of the Live TV channel's head start. Some TVs seem to wait for a number of pictures, not seconds,
    /// before they start; at 5 per second that takes about 15 seconds. Sending the head start at a normal TV rate
    /// gives them enough pictures at once, and the rest stays at OutputRate, which is lighter on the server.
    /// </summary>
    private const int BurstRate = 25;

    /// <summary>
    /// Seconds of picture sent straight away to a viewer of the MP4 stream (a Cast device, Home Assistant), so it
    /// has something to buffer. The Live TV channel has its own, see <see cref="TvHeadStartSeconds"/>.
    /// </summary>
    private const int Mp4HeadStartSeconds = 8;

    /// <summary>
    /// Seconds of picture sent straight away when a viewer tunes in to the Live TV channel. The viewer plays through
    /// it at normal speed, so every second here is a second of delay for as long as the channel is watched. With the
    /// burst at <see cref="BurstRate"/>, an LG TV started just as quickly with 1 second as with 3, 4 or 6.
    /// </summary>
    private const int TvHeadStartSeconds = 1;

    /// <summary>
    /// The Live TV stream is padded to this bitrate with empty packets, which players throw away. A mostly still
    /// picture is under 1 Mbps, and a player that waits for an amount of data (not of time) before it starts waits
    /// several times longer for that than for an ordinary channel. Padding adds data without adding delay.
    /// </summary>
    private const string TvMuxRate = "4000k";

    private readonly IMediaEncoder _encoder;
    private readonly NowService _now;
    private readonly HistoryStore _history;
    private readonly MonitorCpu _cpu;
    private readonly IServerApplicationHost _host;
    private readonly ILogger<ChannelStreamer> _logger;

    public ChannelStreamer(IMediaEncoder encoder, NowService now, HistoryStore history, IServerApplicationHost host, MonitorCpu cpu, ILogger<ChannelStreamer> logger)
    {
        _encoder = encoder;
        _now = now;
        _history = history;
        _host = host;
        _cpu = cpu;
        _logger = logger;
    }

    public bool Available => !string.IsNullOrWhiteSpace(_encoder.EncoderPath);

    public static (int W, int H) Size() => Plugin.Instance!.Configuration.ChannelHeight >= 1080 ? (1920, 1080) : (1280, 720);

    /// <summary>Draws one picture of the monitor as it is now.</summary>
    public Canvas Draw(int w, int h)
    {
        var canvas = new Canvas(w, h);
        var snap = _now.Snapshot();
        var recent = _history.Query(null, null, null, 0, 4).Items;
        string name;
        try
        {
            name = _host.FriendlyName;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            name = string.Empty;
        }

        DashboardRenderer.Draw(canvas, snap, recent, DateTime.Now, name);
        return canvas;
    }

    /// <summary>
    /// Streams the channel into output until the viewer goes away (ct) or something fails. mp4 = fragmented MP4
    /// (what a Cast device plays from a URL) instead of MPEG-TS (what Jellyfin's Live TV tuner reads).
    /// viewer = the row that shows this viewer; the Live TV stream is known by the name in it instead.
    /// </summary>
    public async Task RunAsync(Stream output, CancellationToken ct, bool mp4 = false, string? viewer = null)
    {
        var (w, h) = Size();
        var headStart = mp4 ? Mp4HeadStartSeconds : TvHeadStartSeconds;
        var psi = new ProcessStartInfo
        {
            FileName = _encoder.EncoderPath,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var a in new[]
        {
            "-hide_banner", "-nostats", "-loglevel", "error",
            "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", $"{w}x{h}", "-framerate", DrawRate.ToString(System.Globalization.CultureInfo.InvariantCulture), "-i", "pipe:0",
            "-f", "lavfi", "-i", "anullsrc=channel_layout=stereo:sample_rate=48000",
            "-map", "0:v", "-map", "1:a",
            "-vf", mp4
                ? $"fps={OutputRate},format=yuv420p"
                : $"fps={BurstRate},select='lt(t,{headStart})+not(mod(n,{BurstRate / OutputRate}))',format=yuv420p",
            "-fps_mode", mp4 ? "cfr" : "vfr",
            "-c:v", "libx264", "-preset", "ultrafast", "-tune", "stillimage,zerolatency", "-crf", "23",
            // A keyframe every second, so Jellyfin can start and cut its chunks quickly.
            // The encoder counts pictures and the Live TV stream changes rate, so set them by time as well.
            "-g", (mp4 ? OutputRate : BurstRate).ToString(System.Globalization.CultureInfo.InvariantCulture), "-force_key_frames", "expr:gte(t,n_forced)", "-sc_threshold", "0",
            "-c:a", "aac", "-b:a", "64k",
            "-shortest"
        })
        {
            psi.ArgumentList.Add(a);
        }

        var name = "livetv-streammonitor-" + Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
        var container = mp4
            ? new[] { "-f", "mp4", "-movflags", "frag_keyframe+empty_moov+default_base_moof", "-frag_duration", "1000000", "-flush_packets", "1", "pipe:1" }
            : new[] { "-metadata", "service_name=" + name, "-f", "mpegts", "-mpegts_flags", "+resend_headers", "-muxrate", TvMuxRate, "-flush_packets", "1", "pipe:1" };
        foreach (var a in container)
        {
            psi.ArgumentList.Add(a);
        }

        using var proc = new Process { StartInfo = psi };
        proc.Start();
        using var run = _cpu.Started(viewer ?? name, proc.Id);
        Services.Activity.Add(Services.ActivityKind.Stream, $"The monitor's own channel started ({w}x{h})", "Stream Monitor");
        _logger.LogInformation("Stream Monitor channel started ({W}x{H}, {Format}, {HeadStart}s head start, ffmpeg pid {Pid})", w, h, mp4 ? "MP4" : "MPEG-TS", headStart, proc.Id);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var stderr = Task.Run(async () =>
        {
            string? line;
            var n = 0;
            while ((line = await proc.StandardError.ReadLineAsync(CancellationToken.None).ConfigureAwait(false)) != null)
            {
                if (line.Length > 0 && ++n <= 20)
                {
                    Services.Activity.Add(Services.ActivityKind.Warning, "ffmpeg: " + line, "Stream Monitor");
                    _logger.LogWarning("Stream Monitor channel ffmpeg: {Line}", line);
                }
            }
        });

        var feed = Task.Run(async () =>
        {
            var stdin = proc.StandardInput.BaseStream;
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1.0 / DrawRate));
                var first = true;
                do
                {
                    byte[] frame;
                    try
                    {
                        frame = run.Draw(() => Draw(w, h).Pixels);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException and not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "Stream Monitor channel: drawing a picture failed");
                        frame = new byte[w * h * 3];
                    }

                    // The first picture is repeated to give the player a head start; after that, one picture per tick.
                    for (var i = first ? headStart * DrawRate : 0; i >= 0; i--)
                    {
                        await stdin.WriteAsync(frame, cts.Token).ConfigureAwait(false);
                    }

                    first = false;
                    await stdin.FlushAsync(cts.Token).ConfigureAwait(false);
                }
                while (await timer.WaitForNextTickAsync(cts.Token).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
            {
                // The viewer went away or ffmpeg stopped.
            }
            finally
            {
                try
                {
                    stdin.Close();
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                {
                }
            }
        });

        try
        {
            await proc.StandardOutput.BaseStream.CopyToAsync(output, 64 * 1024, cts.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException)
        {
            // The viewer went away.
        }
        finally
        {
            await cts.CancelAsync().ConfigureAwait(false);
            await feed.ConfigureAwait(false);
            try
            {
                if (!proc.WaitForExit(3000))
                {
                    proc.Kill(true);
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }

            await stderr.ConfigureAwait(false);
            Services.Activity.Add(Services.ActivityKind.Stream, "The monitor's own channel stopped", "Stream Monitor");
            _logger.LogInformation("Stream Monitor channel stopped");
        }
    }
}

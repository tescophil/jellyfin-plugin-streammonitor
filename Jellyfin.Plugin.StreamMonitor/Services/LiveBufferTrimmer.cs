using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Controller.Session;
using MediaBrowser.Model.LiveTv;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>
/// Stops Live TV filling the disk. Jellyfin saves every live stream in full until it is closed: once as it arrives
/// (one growing .ts file) and, for players that need it repackaged or re-encoded, again as HLS segments. This frees
/// everything older than a few minutes while the stream plays.
/// <list type="bullet">
/// <item>The growing file can't be cut short at the front, as everything reads it by position. The old part is turned
/// into a hole instead: the positions stay the same, but it no longer takes up space. Linux only.</item>
/// <item>Old HLS segments are deleted, only those of ffmpegs that are reading a live stream.</item>
/// <item>A viewer who pauses falls behind by as long as the pause, and stays behind. The time kept grows by that much,
/// so they carry on where they stopped, for up to two hours.</item>
/// </list>
/// Pausing (or opening) many streams must not be a way to fill the disk and take the server down, so there is also a
/// floor on free space. Getting near it, pauses stop holding on to more; at it, only two minutes are kept; and if that
/// isn't enough, streams are stopped one at a time, the longest paused first. Recordings are never stopped. A paused
/// viewer whose place has been freed is stopped too, as pressing play would only give them a broken picture.
/// </summary>
public sealed partial class LiveBufferTrimmer : BackgroundService
{
    private const long Block = 4096;
    private const long SmallestTrim = 1024 * 1024;

    private const long Gigabyte = 1024L * 1024 * 1024;

    /// <summary>With less Live TV data than this, something else is filling the disk and stopping streams won't help.</summary>
    private const long WorthStopping = Gigabyte;

    private static readonly TimeSpan Every = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan EveryWhenLow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LongestPause = TimeSpan.FromHours(2);
    private static readonly TimeSpan Everything = TimeSpan.FromDays(3650);
    private static readonly TimeSpan NearFloor = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan AtFloor = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ReportEvery = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan QuietFor = TimeSpan.FromHours(1);
    private static readonly TimeSpan ForgetViewer = TimeSpan.FromMinutes(5);

    private readonly IServerConfigurationManager _config;
    private readonly IMediaSourceManager _sources;
    private readonly ISessionManager _sessions;
    private readonly ILiveTvManager _liveTv;
    private readonly ITranscodeManager _transcodes;
    private readonly PlaybackStopper _stopper;
    private readonly ILogger<LiveBufferTrimmer> _logger;
    private readonly Dictionary<string, Buffer> _buffers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Viewer> _viewers = new(StringComparer.Ordinal);
    private long _lastPass;
    private bool _cannotTrim;
    private long _quietUntil;
    private long _freed;
    private long _lastReport;
    private Space _space;

    public LiveBufferTrimmer(IServerConfigurationManager config, IMediaSourceManager sources, ISessionManager sessions, ILiveTvManager liveTv, ITranscodeManager transcodes, PlaybackStopper stopper, ILogger<LiveBufferTrimmer> logger)
    {
        _config = config;
        _sources = sources;
        _sessions = sessions;
        _liveTv = liveTv;
        _transcodes = transcodes;
        _stopper = stopper;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess)
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_space == Space.Plenty ? Every : EveryWhenLow, stoppingToken).ConfigureAwait(false);
                await PassAsync(stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                Activity.Add(ActivityKind.Error, "Could not free old Live TV data: " + ex.Message);
                _logger.LogWarning(ex, "Could not free old Live TV data; trying again shortly");
            }
        }
    }

    private async Task PassAsync(CancellationToken ct)
    {
        var now = Environment.TickCount64;
        NotePauses(now);
        var minutes = Plugin.Instance?.Configuration.LiveKeepMinutes ?? 0;
        var folder = Path.GetFullPath(_config.GetTranscodePath());
        if (!Directory.Exists(folder))
        {
            return;
        }

        var drive = new DriveInfo(folder);

        // No more than a tenth of the disk, so a small one isn't always "full".
        var floor = Math.Min(Math.Max(0, Plugin.Instance!.Configuration.MinFreeGb) * Gigabyte, drive.TotalSize / 10);
        var free = drive.AvailableFreeSpace;
        var space = free < floor ? Space.AtFloor : free < 2 * floor ? Space.NearFloor : Space.Plenty;
        if (space > _space && now >= _quietUntil)
        {
            _quietUntil = now + (long)QuietFor.TotalMilliseconds;
            Activity.Add(ActivityKind.Warning, $"Only {Size(free)} free; keeping {Kept(string.Empty, space, minutes).TotalMinutes:0} minutes of each live stream, even for paused viewers");
            _logger.LogWarning(
                "Only {Free:0.0} GB free where Live TV is kept; keeping the last {Minutes:0} minutes of each stream, even for paused viewers",
                free / (double)Gigabyte,
                Kept(string.Empty, space, minutes).TotalMinutes);
        }

        _space = space;
        TimeSpan Keep(string streamId) => Kept(streamId, space, minutes);

        var data = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        var open = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in new DirectoryInfo(folder).EnumerateFiles("*.ts"))
        {
            var id = Path.GetFileNameWithoutExtension(file.Name);
            if (StreamId().IsMatch(id) && _sources.GetLiveStreamInfoByUniqueId(id) != null)
            {
                open.Add(id);
                TrimFile(id, file.FullName, now, Keep(id));
                if (_buffers.TryGetValue(id, out var b) && b.Sizes.Count > 0)
                {
                    data[id] = b.Sizes[^1].Length - b.Freed;
                }
            }
        }

        foreach (var gone in _buffers.Keys.Where(k => !open.Contains(k)).ToList())
        {
            _buffers.Remove(gone);
        }

        foreach (var (id, prefix, extension) in Repackagers(folder))
        {
            data[id] = data.GetValueOrDefault(id) + DeleteSegments(folder, prefix, extension, Keep(id));
        }

        Report(now, data.Count, data.Values.Sum(), free);

        // The minute allows for a pause being counted a little long.
        var lost = _viewers.Where(p => p.Value is var v && v.Paused && v.StreamId != null && open.Contains(v.StreamId)
            && v.Behind > Keep(v.StreamId) + TimeSpan.FromMinutes(1)).ToList();
        foreach (var (key, v) in lost)
        {
            _viewers.Remove(key);
            Activity.Add(ActivityKind.Disk, $"{v.Name} paused for longer than Live TV can be kept; stopping", v.Channel);
            _logger.LogInformation("{Who} paused Live TV for longer than it can be kept; stopping it", v.Name);
        }

        await Task.WhenAll(lost.Select(p => _stopper.StopAsync(p.Value.SessionId, ct))).ConfigureAwait(false);

        if (space == Space.AtFloor && drive.AvailableFreeSpace < floor && data.Values.Sum() > WorthStopping)
        {
            await StopOneAsync(data, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Adds up what was freed in the Log tab now and then, rather than a line for every pass.</summary>
    private void Report(long now, int streams, long held, long free)
    {
        if (_lastReport == 0)
        {
            _lastReport = now;
        }

        if (now - _lastReport < ReportEvery.TotalMilliseconds)
        {
            return;
        }

        if (_freed > 0)
        {
            Activity.Add(ActivityKind.Disk, $"Freed {Size(_freed)} in the last {TimeSpan.FromMilliseconds(now - _lastReport).TotalMinutes:0} minutes; {(streams == 0 ? string.Empty : $"{streams} live stream{(streams == 1 ? " uses" : "s use")} {Size(held)}, ")}{Size(free)} free");
        }

        _freed = 0;
        _lastReport = now;
    }

    private static string Size(long bytes) => bytes >= Gigabyte
        ? (bytes / (double)Gigabyte).ToString("0.0", CultureInfo.InvariantCulture) + " GB"
        : (bytes / (1024 * 1024)).ToString(CultureInfo.InvariantCulture) + " MB";

    /// <summary>The channel a live stream is showing, when a known viewer says so.</summary>
    private string? Name(string streamId) => _viewers.Values
        .FirstOrDefault(v => string.Equals(v.StreamId, streamId, StringComparison.OrdinalIgnoreCase))?.Channel;

    private TimeSpan Kept(string streamId, Space space, int minutes)
    {

        // 0 keeps everything, but the floor on free space still holds.
        var usual = minutes > 0 ? TimeSpan.FromMinutes(minutes) : Everything;
        return space switch
        {
            Space.AtFloor => usual < AtFloor ? usual : AtFloor,
            Space.NearFloor => usual < NearFloor ? usual : NearFloor,
            _ => usual + Behind(streamId)
        };
    }

    /// <summary>
    /// The last resort: ends one live stream. First those everyone has paused (longest first), then those nobody is
    /// known to watch, then those of the user with the most open, the biggest first. Recordings share a stream with its viewers, so it never lets go of more
    /// users of a stream than there can be viewers.
    /// </summary>
    private async Task StopOneAsync(Dictionary<string, long> data, CancellationToken ct)
    {
        var timers = await _liveTv.GetTimers(new TimerQuery(), ct).ConfigureAwait(false);
        var recording = timers.Items.Where(t => t.Status == RecordingStatus.InProgress).ToList();
        var openByUser = _viewers.Values.GroupBy(v => v.UserId).ToDictionary(g => g.Key, g => g.Count());

        // Recordings using the stream: those of its channel, or possibly any when no viewer says which channel it is.
        int Recordings(List<Viewer> viewers) => viewers.Count == 0
            ? recording.Count
            : recording.Count(t => viewers.Any(v => v.ChannelId == t.ChannelId));

        var pick = data
            .Select(d => (Stream: _sources.GetLiveStreamInfoByUniqueId(d.Key), Size: d.Value, Viewers: _viewers.Values.Where(v => string.Equals(v.StreamId, d.Key, StringComparison.OrdinalIgnoreCase)).ToList()))
            .Where(d => d.Stream != null && !string.IsNullOrEmpty(d.Stream.MediaSource?.LiveStreamId) && d.Stream.ConsumerCount > Recordings(d.Viewers))
            .OrderBy(d => d.Viewers.Count == 0 ? 1 : d.Viewers.All(v => v.Paused) ? 0 : 2)
            .ThenByDescending(d => d.Viewers.Count > 0 && d.Viewers.All(v => v.Paused) ? d.Viewers.Max(v => v.Behind) : TimeSpan.Zero)
            .ThenByDescending(d => d.Viewers.Select(v => openByUser[v.UserId]).DefaultIfEmpty(0).Min())
            .ThenByDescending(d => d.Size)
            .FirstOrDefault();
        if (pick.Stream == null)
        {
            return;
        }

        Activity.Add(
            ActivityKind.Warning,
            $"The disk is still nearly full; stopping this stream ({(pick.Viewers.Count == 0 ? "nobody known to be watching" : string.Join(", ", pick.Viewers.Select(v => v.Name)))})",
            Name(pick.Stream.UniqueId));
        _logger.LogWarning(
            "The disk is still nearly full; stopping live stream {Name} ({Who})",
            pick.Stream.MediaSource.Name ?? pick.Stream.UniqueId,
            pick.Viewers.Count == 0 ? "nobody known to be watching" : string.Join(", ", pick.Viewers.Select(v => v.Name)));
        await Task.WhenAll(pick.Viewers.Select(v => _stopper.StopAsync(v.SessionId, ct))).ConfigureAwait(false);
        foreach (var device in pick.Viewers.Select(v => v.DeviceId).Where(d => !string.IsNullOrEmpty(d)).Distinct())
        {
            await _transcodes.KillTranscodingJobs(device!, null, _ => true).ConfigureAwait(false);
        }

        foreach (var key in _viewers.Where(p => pick.Viewers.Contains(p.Value)).Select(p => p.Key).ToList())
        {
            _viewers.Remove(key);
        }

        // Whatever still holds it open without being a known viewer.
        for (var i = pick.Stream.ConsumerCount; i > Recordings(pick.Viewers) && _sources.GetLiveStreamInfoByUniqueId(pick.Stream.UniqueId) != null; i--)
        {
            await _sources.CloseLiveStream(pick.Stream.MediaSource.LiveStreamId).ConfigureAwait(false);
        }
    }

    private void TrimFile(string id, string path, long now, TimeSpan keep)
    {
        if (!_buffers.TryGetValue(id, out var b))
        {
            _buffers[id] = b = new Buffer();
        }

        // How big the file was at each pass says where in it any moment is.
        long length;
        try
        {
            length = new FileInfo(path).Length;
        }
        catch (IOException)
        {
            return;
        }

        b.Sizes.Add((now, length));
        var cut = b.Sizes.FindLastIndex(s => now - s.At >= keep.TotalMilliseconds);
        if (cut < 0 || _cannotTrim)
        {
            return;
        }

        var end = b.Sizes[cut].Length / Block * Block;
        if (end - b.Freed < SmallestTrim)
        {
            return;
        }

        var error = PunchHole(path, b.Freed, end - b.Freed);
        if (error != 0)
        {
            if (error is Eopnotsupp or Enosys)
            {
                _cannotTrim = true;
                Activity.Add(ActivityKind.Warning, "This disk can't free part of a file, so live streams keep growing until they are closed");
                _logger.LogWarning("The disk holding {Folder} can't free part of a file, so Live TV streams keep growing there until they are closed", Path.GetDirectoryName(path));
            }
            else if (error != Enoent)
            {
                Activity.Add(ActivityKind.Warning, $"Could not free the old part of this stream (error {error})", Name(id));
                _logger.LogWarning("Could not free the old part of {Path} (error {Error})", path, error);
            }

            return;
        }

        if (b.Freed == 0)
        {
            Activity.Add(ActivityKind.Disk, $"Freeing the old part as it plays, keeping {Math.Round(keep.TotalMinutes)} minutes", Name(id));
            _logger.LogInformation("Freeing the old part of live stream {Id} as it plays, keeping {Minutes} minutes", id, Math.Round(keep.TotalMinutes));
        }

        _freed += end - b.Freed;
        b.Freed = end;

        // Never before the last cut: a later pause may need the moments in between.
        b.Sizes.RemoveRange(0, cut);
    }

    /// <summary>Deletes old segments, and returns the size of those left.</summary>
    private long DeleteSegments(string folder, string prefix, string extension, TimeSpan keep)
    {
        var before = DateTime.UtcNow - keep;
        long left = 0;
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles(prefix + "*." + extension))
        {
            // Digits only: an fMP4 stream's header (…-1.mp4) is needed to the end.
            var number = f.Name.AsSpan(prefix.Length, f.Name.Length - prefix.Length - extension.Length - 1);
            if (number.Length == 0 || number.ContainsAnyExceptInRange('0', '9'))
            {
                continue;
            }

            if (f.LastWriteTimeUtc >= before)
            {
                left += f.Length;
                continue;
            }

            try
            {
                var size = f.Length;
                f.Delete();
                _freed += size;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogDebug(ex, "Could not delete {File}", f.FullName);
            }
        }

        return left;
    }

    /// <summary>The ffmpegs making HLS segments from a live stream: its id, and how their segments are named.</summary>
    private static List<(string Id, string Prefix, string Extension)> Repackagers(string folder)
    {
        var found = new List<(string, string, string)>();
        foreach (var p in Process.GetProcessesByName("ffmpeg"))
        {
            using (p)
            {
                string[] args;
                try
                {
                    args = Encoding.UTF8.GetString(File.ReadAllBytes($"/proc/{p.Id.ToString(CultureInfo.InvariantCulture)}/cmdline")).Split('\0');
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
                {
                    continue;
                }

                var input = Array.IndexOf(args, "-i");
                var output = Array.IndexOf(args, "-hls_segment_filename");
                if (input < 0 || output < 0 || output + 1 >= args.Length)
                {
                    continue;
                }

                var id = LiveInput().Match(args[input + 1]);
                var name = SegmentName().Match(Path.GetFileName(args[output + 1]));
                if (id.Success && name.Success && string.Equals(Path.GetDirectoryName(Path.GetFullPath(args[output + 1])), folder.TrimEnd('/'), StringComparison.Ordinal))
                {
                    found.Add((id.Groups[1].Value, name.Groups[1].Value, name.Groups[2].Value));
                }
            }
        }

        return found;
    }

    /// <summary>Adds up how long each viewer has been paused: how far behind the live stream they now are.</summary>
    private void NotePauses(long now)
    {
        var passed = _lastPass == 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(now - _lastPass);
        _lastPass = now;
        foreach (var s in _sessions.Sessions)
        {
            if (s.NowPlayingItem is not { } item || (item.ChannelType == null && item.Type != Jellyfin.Data.Enums.BaseItemKind.LiveTvChannel))
            {
                continue;
            }

            var liveStreamId = s.PlayState?.LiveStreamId;
            var key = s.Id + "|" + item.Id.ToString("N") + "|" + liveStreamId;
            if (!_viewers.TryGetValue(key, out var v))
            {
                _viewers[key] = v = new Viewer();
            }

            v.StreamId = string.IsNullOrEmpty(liveStreamId) ? null : _sources.GetLiveStreamInfo(liveStreamId)?.UniqueId;
            var paused = s.PlayState?.IsPaused == true;
            if (paused || v.Paused)
            {
                // A pause that began or ended between two looks counts in full.
                v.Behind += passed;
            }

            v.Paused = paused;
            v.SessionId = s.Id;
            v.DeviceId = s.DeviceId;
            v.UserId = s.UserId;
            v.ChannelId = item.Id;
            v.Channel = item.Name;
            v.Name = $"{s.UserName} on {s.DeviceName}";
            v.Seen = now;
        }

        foreach (var k in _viewers.Where(p => now - p.Value.Seen > ForgetViewer.TotalMilliseconds).Select(p => p.Key).ToList())
        {
            _viewers.Remove(k);
        }
    }

    /// <summary>How far behind the slowest viewer of a stream is. A viewer whose stream isn't known counts for all.</summary>
    private TimeSpan Behind(string streamId) => _viewers.Values
        .Where(v => v.StreamId == null || string.Equals(v.StreamId, streamId, StringComparison.OrdinalIgnoreCase))
        .Select(v => v.Behind < LongestPause ? v.Behind : LongestPause).DefaultIfEmpty(TimeSpan.Zero).Max();

    private const int Enoent = 2;
    private const int Enosys = 38;
    private const int Eopnotsupp = 95;

    private static int PunchHole(string path, long offset, long length)
    {
        const int WriteOnlyCloseOnExec = 0x80001;
        const int KeepSizePunchHole = 0x3;

        // Not a FileStream: its locking could get in the way of Jellyfin's own use of the file.
        var fd = Open(path, WriteOnlyCloseOnExec);
        if (fd < 0)
        {
            return Marshal.GetLastPInvokeError();
        }

        try
        {
            return Fallocate(fd, KeepSizePunchHole, offset, length) == 0 ? 0 : Marshal.GetLastPInvokeError();
        }
        finally
        {
            _ = Close(fd);
        }
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fallocate", SetLastError = true)]
    private static extern int Fallocate(int fd, int mode, long offset, long length);

    [DllImport("libc", EntryPoint = "close")]
    private static extern int Close(int fd);

    [GeneratedRegex("^[0-9a-fA-F]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex StreamId();

    [GeneratedRegex("/LiveTv/LiveStreamFiles/([0-9a-fA-F]{32})/", RegexOptions.CultureInvariant)]
    private static partial Regex LiveInput();

    [GeneratedRegex("^([0-9a-fA-F]{32})%d\\.([a-z0-9]+)$", RegexOptions.CultureInvariant)]
    private static partial Regex SegmentName();

    private enum Space
    {
        Plenty,
        NearFloor,
        AtFloor
    }

    private sealed class Buffer
    {
        public List<(long At, long Length)> Sizes { get; } = new();

        /// <summary>Everything before this position has been freed.</summary>
        public long Freed { get; set; }
    }

    private sealed class Viewer
    {
        public string? StreamId { get; set; }

        public string SessionId { get; set; } = string.Empty;

        public string? DeviceId { get; set; }

        public Guid UserId { get; set; }

        public Guid ChannelId { get; set; }

        public string? Channel { get; set; }

        public string Name { get; set; } = string.Empty;

        public bool Paused { get; set; }

        public TimeSpan Behind { get; set; }

        public long Seen { get; set; }
    }
}

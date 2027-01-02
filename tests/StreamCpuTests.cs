using Jellyfin.Plugin.Shared.Cpu;
using Jellyfin.Plugin.StreamMonitor.Services;
using Xunit;

namespace Jellyfin.Plugin.StreamMonitor.Tests;

public class StreamCpuTests
{
    private const string Feed = "livetv-pluto-0123456789ab";

    private static readonly CpuReading Reading = new(true, 90, 5,
    [
        new FfmpegUse(1, 2, $"ffmpeg -i pipe:0 -metadata service_name={Feed} -f mpegts pipe:1"),
        new FfmpegUse(2, 50, "ffmpeg -i http://x/LiveTv/LiveStreamFiles/abc/stream.ts -codec:v:0 libx264"),
        new FfmpegUse(3, 3, "ffmpeg -i http://x/LiveTv/LiveStreamFiles/abc/stream.ts -codec:v:0 copy"),
        new FfmpegUse(4, 20, "ffmpeg -i file:/films/a.mkv")
    ]);

    [Fact]
    public void EachViewerGetsTheFeedAndItsOwnPlayback()
    {
        var web = Live("Transcode", "p2");
        var phone = Live("Transcode", "p3");
        var tv = Live("DirectPlay", "p9");
        var recording = new StreamRecord { Kind = StreamKinds.Recording, FeedName = Feed };
        Fill(web, phone, tv, recording);
        Assert.Equal((2, 50, 52), (web.FeedCpu, web.PlaybackCpu, web.Cpu));
        Assert.Equal((2, 3, 5), (phone.FeedCpu, phone.PlaybackCpu, phone.Cpu));
        Assert.Equal((2, null, 2), (tv.FeedCpu, tv.PlaybackCpu, tv.Cpu));
        Assert.Equal(2, recording.Cpu);
    }

    [Fact]
    public void AFilmHasOnlyItsTranscode_AndDirectPlayNone()
    {
        var film = new StreamRecord { Kind = StreamKinds.Movie, Method = "Transcode", PlaySessionId = "p4" };
        var direct = new StreamRecord { Kind = StreamKinds.Movie, Method = "DirectPlay", PlaySessionId = "p8" };
        Fill(film, direct);
        Assert.Equal((null, 20, 20), (film.FeedCpu, film.PlaybackCpu, film.Cpu));
        Assert.Null(direct.Cpu);
        Assert.True(direct.NoFfmpeg);
        Assert.False(film.NoFfmpeg);
    }

    [Fact]
    public void WhenThePlayerDoesntSayWhichPlaybackItIs_ItIsOnlyGuessedForOne()
    {
        var one = Live("Transcode", null);
        Fill(one);
        Assert.Equal(53, one.PlaybackCpu); // all that reads this stream
        var (a, b) = (Live("Transcode", null), Live("Transcode", null));
        Fill(a, b);
        Assert.Null(a.PlaybackCpu);
        Assert.Equal(2, b.Cpu);
    }

    [Fact]
    public void NothingIsShownUntilThereIsAReading()
    {
        var r = Live("Transcode", "p2");
        StreamCpu.Fill([r], Reading with { Ready = false }, _ => 2, _ => null);
        Assert.Null(r.Cpu);
    }

    [Fact]
    public void TheMonitorsOwnStreamHasItsDrawingAndItsVideo()
    {
        var cast = new StreamRecord { Id = "monitor|10.0.0.2", Kind = StreamKinds.LiveTv, Method = "DirectPlay" };
        var tv = Live("DirectPlay", null);
        var other = new StreamRecord { Id = "x", Kind = StreamKinds.LiveTv, Method = "DirectPlay" };
        Fill(Reading, key => key == cast.Id ? new MonitorUse([4], 1.5) : key == Feed ? new MonitorUse([1], 1) : null, cast, tv, other);
        Assert.Equal((1.5, 20, 21.5), (cast.DrawingCpu, cast.FeedCpu, cast.Cpu));
        Assert.Equal((1, 2, 3), (tv.DrawingCpu, tv.FeedCpu, tv.Cpu));
        Assert.Null(other.Cpu);
    }

    [Fact]
    public void ALiveStreamIsOnlySaidToHaveNoFfmpegWhenEveryFfmpegIsAccountedFor()
    {
        StreamRecord Plain() => new() { Kind = StreamKinds.LiveTv, Method = "DirectPlay" };
        var (unsure, sure) = (Plain(), Plain());
        Fill(unsure);
        Assert.False(unsure.NoFfmpeg);
        Fill(Reading with { Ffmpegs = [Reading.Ffmpegs[0]] }, _ => null, sure, Live("DirectPlay", null));
        Assert.True(sure.NoFfmpeg);
    }

    [Fact]
    public void ARecordingHasTheFfmpegThatSavesIt_NotThatOfSomebodyWatchingIt()
    {
        var recording = new StreamRecord { Kind = StreamKinds.Recording, RecordingPath = "/tv/a.ts" };
        var watching = new StreamRecord { Kind = StreamKinds.RecordedTv, Method = "Transcode", PlaySessionId = "p6" };
        Fill(Reading with { Ffmpegs = [new FfmpegUse(5, 1, "ffmpeg -i http://x /tv/a.ts"), new FfmpegUse(6, 30, "ffmpeg -i file:/tv/a.ts")] }, _ => null, recording, watching);
        Assert.Equal((1, 30), (recording.Cpu, watching.Cpu));
    }

    [Fact]
    public void DrawingIsCountedOverTheLastTenSeconds()
    {
        var cpu = new MonitorCpu();
        using (var run = cpu.Started("a", 7))
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            long At(int s) => start + (s * System.Diagnostics.Stopwatch.Frequency);
            for (var s = 1; s <= 30; s++)
            {
                run.Drew(At(s), TimeSpan.FromMilliseconds(40));
            }

            Assert.Equal(1, run.Drawing(At(30), 4), 0.11); // 40 ms a second on one of 4 cores
            Assert.Equal(0, run.Drawing(At(60), 4));
            Assert.Equal([7], cpu.Of("a")!.Pids);
        }

        Assert.Null(cpu.Of("a"));
    }

    [Fact]
    public void OnlyTheThreadsOwnWorkCounts()
    {
        var before = MonitorCpu.ThreadTime();
        Thread.Sleep(300);
        var slept = MonitorCpu.ThreadTime() - before;
        for (var w = System.Diagnostics.Stopwatch.StartNew(); w.ElapsedMilliseconds < 200;)
        {
        }

        Assert.True(!OperatingSystem.IsLinux() || slept < TimeSpan.FromMilliseconds(100));
        Assert.True(MonitorCpu.ThreadTime() - before > TimeSpan.FromMilliseconds(20));
    }

    private static StreamRecord Live(string method, string? id) => new() { Kind = StreamKinds.LiveTv, Method = method, PlaySessionId = id, LiveId = "ABC", FeedName = Feed };

    private static void Fill(params StreamRecord[] rows) =>
        Fill(Reading, _ => null, rows);

    private static void Fill(CpuReading reading, Func<string, MonitorUse?> monitor, params StreamRecord[] rows) =>
        StreamCpu.Fill(rows, reading, id => int.Parse(id[1..], System.Globalization.CultureInfo.InvariantCulture) is var pid and < 8 ? pid : null, monitor);
}

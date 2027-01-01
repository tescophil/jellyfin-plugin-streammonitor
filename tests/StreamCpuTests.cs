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
        StreamCpu.Fill([r], Reading with { Ready = false }, _ => 2);
        Assert.Null(r.Cpu);
    }

    private static StreamRecord Live(string method, string? id) => new() { Kind = StreamKinds.LiveTv, Method = method, PlaySessionId = id, LiveId = "ABC", FeedName = Feed };

    private static void Fill(params StreamRecord[] rows) =>
        StreamCpu.Fill(rows, Reading, id => int.Parse(id[1..], System.Globalization.CultureInfo.InvariantCulture) is var pid and < 8 ? pid : null);
}

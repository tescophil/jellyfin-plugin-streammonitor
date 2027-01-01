using Jellyfin.Plugin.StreamMonitor.Services;
using Xunit;

namespace Jellyfin.Plugin.StreamMonitor.Tests;

public class RepackagedTests
{
    [Theory]
    [InlineData("Transcode", true, true, false)]
    [InlineData("Transcode", false, false, true)]
    [InlineData("Transcode", null, false, true)]
    [InlineData("DirectPlay", true, false, false)]
    public void TellsACopyFromAReencode(string method, bool? copied, bool repackaged, bool transcoded)
    {
        var r = new StreamRecord { Method = method, VideoDirect = copied };
        Assert.Equal((repackaged, transcoded), (r.Repackaged, r.Transcoded));
    }

    [Theory]
    [InlineData("-i x -map 0:0 -codec:v:0 copy -start_at_zero -codec:a:0 copy", true)]
    [InlineData("-i x -codec:v:0 libx264 -codec:a:0 copy", false)]
    [InlineData("-i x -vn -codec:a:0 aac", null)]
    [InlineData(null, null)]
    public void ReadsFfmpegsArguments(string? arguments, bool? copied) => Assert.Equal(copied, StreamRecord.VideoCopiedBy(arguments));

    [Fact]
    public void AnEndedTranscodeDoesNotBecomeDirectPlay()
    {
        var r = new StreamRecord { PlaySessionId = "1" };
        r.SetMethod("DirectPlay"); // before its transcode has started
        r.SetMethod("Transcode");
        r.SetMethod("DirectPlay");
        r.SetMethod(null);
        Assert.Equal("Transcode", r.Method);
        r.PlaySessionId = "2";
        r.SetMethod("DirectPlay");
        Assert.Equal("DirectPlay", r.Method);
    }
}

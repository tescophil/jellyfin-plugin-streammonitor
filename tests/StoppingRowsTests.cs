using Jellyfin.Plugin.StreamMonitor.Services;
using Xunit;

namespace Jellyfin.Plugin.StreamMonitor.Tests;

public class StoppingRowsTests
{
    private static readonly DateTime T0 = new(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);

    private readonly StoppingRows _rows = new();
    private readonly HashSet<string> _started = new();

    private static StreamRecord Row(string title, string session = "s1") => new() { Id = session + "|" + title, SessionId = session, Title = title };

    private string Show(double seconds, params StreamRecord[] live) =>
        string.Join(",", _rows.Apply(live, _started.Contains, T0.AddSeconds(seconds)).Select(r => r.Title + (r.Stopping ? "*" : string.Empty)));

    [Fact]
    public void Channel_change_goes_straight_from_old_to_new()
    {
        _started.Add("s1|BBC One");
        Assert.Equal("BBC One", Show(0, Row("BBC One")));
        Assert.Equal("BBC One*", Show(1));
        Assert.Equal("BBC One*", Show(7));
        _started.Add("s1|GB News");
        Assert.Equal("GB News", Show(7.5, Row("GB News")));
        Assert.Equal("GB News", Show(20, Row("GB News")));
    }

    [Fact]
    public void New_channel_that_flashes_up_before_it_starts_is_not_shown()
    {
        _started.Add("s1|BBC One");
        Assert.Equal("BBC One", Show(0, Row("BBC One")));
        Assert.Equal("BBC One*", Show(1, Row("BBC Two")));
        Assert.Equal("BBC One*", Show(2));
        _started.Add("s1|BBC Two");
        Assert.Equal("BBC Two", Show(5, Row("BBC Two")));
    }

    [Fact]
    public void Stopping_for_good_goes_after_eight_seconds()
    {
        Assert.Equal("Film", Show(0, Row("Film")));
        Assert.Equal("Film*", Show(7.9));
        Assert.Equal(string.Empty, Show(8));
    }

    [Fact]
    public void An_app_that_never_reports_a_start_still_shows_in_the_end()
    {
        Assert.Equal("One", Show(0, Row("One")));
        Assert.Equal("One*", Show(4, Row("Two")));
        Assert.Equal("Two", Show(8, Row("Two")));
    }

    [Fact]
    public void Devices_do_not_affect_each_other()
    {
        Assert.Equal("One,Two", Show(0, Row("One"), Row("Two", "s2")));
        Assert.Equal("Two,One*", Show(1, Row("Two", "s2")));
        Assert.Equal("One,Two", Show(2, Row("One"), Row("Two", "s2")));
    }
}

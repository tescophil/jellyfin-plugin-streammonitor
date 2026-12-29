using Jellyfin.Plugin.StreamMonitor.ScheduledTasks;
using Xunit;

namespace Jellyfin.Plugin.StreamMonitor.Tests;

public class RefreshOrderTests
{
    [Theory]
    [InlineData("BBC,Pluto,Plex", "BBC,Pluto,Plex")]
    [InlineData("BBC,Plex,Pluto", "BBC,Plex,Pluto")]
    [InlineData("Pluto,Plex,BBC", "Pluto,Plex,BBC")]
    [InlineData("pluto tv,*", "Pluto,BBC,Plex")] // a tuner's name, and a line for the rest
    [InlineData("BBC,Pluto", "Plex,BBC,Pluto")] // unlisted: above everything, as in the check itself
    [InlineData(null, "BBC,Pluto,Plex")] // nothing shared yet
    public void Follows_the_list_all_plugins_share(string? list, string expected)
    {
        Assert.Equal(expected, Order(out var conflict, list, list, list));
        Assert.False(conflict);
    }

    [Fact]
    public void A_plugin_goes_after_the_ones_its_own_list_puts_higher()
    {
        // Only Pluto was changed to be the lowest. Plex still has the old list, so each waits for the other.
        Assert.Equal("BBC,Pluto,Plex", Order(out var conflict, "BBC,Pluto,Plex", "BBC,Plex,Pluto", "BBC,Pluto,Plex"));
        Assert.True(conflict);
    }

    [Fact]
    public void A_list_whose_check_is_off_does_not_hold_a_plugin_back()
    {
        var order = RefreshOrder.Of([Source("Pluto", "BBC,Plex,Pluto"), Source("Plex", "BBC,Pluto,Plex", false)], out var conflict);
        Assert.Equal(["Plex", "Pluto"], order.Select(s => s.Name));
        Assert.False(conflict);
    }

    [Theory]
    [InlineData("BBC,Plex,Pluto", "BBC,Plex,Pluto,Samsung")] // saved before Samsung existed
    [InlineData("BBC,Plex,Pluto,Samsung", "BBC,Plex,Pluto,Samsung")]
    [InlineData("Samsung,BBC,Plex,Pluto", "Samsung,BBC,Plex,Pluto", "Samsung,BBC,Plex,Pluto")]
    public void A_plugin_newer_than_the_others_lists_goes_where_its_own_list_says(string others, string expected, string samsung = "BBC,Pluto,Plex,Samsung")
    {
        var order = RefreshOrder.Of(
            [Source("BBC", others), Source("Pluto", others), Source("Plex", others), Source("Samsung", samsung)], out var conflict);
        Assert.Equal(expected, string.Join(",", order.Select(s => s.Name)));
        Assert.False(conflict);
    }

    private static string Order(out bool conflict, string? bbc, string? pluto, string? plex) =>
        string.Join(",", RefreshOrder.Of([Source("BBC", bbc), Source("Pluto", pluto), Source("Plex", plex)], out conflict).Select(s => s.Name));

    private static RefreshSource Source(string name, string? list, bool on = true) =>
        new(name, $"{name} {name} TV (plugin) http://server:8096/{name}TV/playlist.m3u", list?.Split(','), on);
}

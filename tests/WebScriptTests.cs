using Jellyfin.Plugin.StreamMonitor;
using Xunit;

public class WebScriptTests
{
    private const string Page = "<html><body><p>hi</p><script data-nownext defer src=\"../NowNext/client.js?v=1\"></script></body></html>";

    [Fact]
    public void Adds_one_tag_before_the_end_of_the_page() =>
        Assert.Contains("dashboard.js?v=1.2\"></script></body>", WebScript.Update(Page, "1.2"));

    [Fact]
    public void Replaces_an_older_versions_tag() =>
        Assert.Equal(WebScript.Update(Page, "2"), WebScript.Update(WebScript.Update(Page, "1"), "2"));

    [Fact]
    public void Taking_it_out_leaves_the_page_as_it_was() =>
        Assert.Equal(Page, WebScript.Update(WebScript.Update(Page, "1"), null));
}

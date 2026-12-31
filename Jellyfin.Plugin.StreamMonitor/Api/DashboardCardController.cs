using Jellyfin.Data.Enums;
using Jellyfin.Plugin.StreamMonitor.Services;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Jellyfin.Plugin.StreamMonitor.Api;

/// <summary>The Live TV card on Jellyfin's own dashboard page: its script, and its numbers.</summary>
[ApiController]
[Route("StreamMonitor")]
public class DashboardCardController : ControllerBase
{
    private readonly ILibraryManager _library;
    private readonly NowService _now;

    public DashboardCardController(ILibraryManager library, NowService now)
    {
        _library = library;
        _now = now;
    }

    /// <summary>The script. A browser loads it without signing in; it holds no data.</summary>
    [HttpGet("dashboard.js")]
    [AllowAnonymous]
    public IActionResult GetScript()
    {
        var stream = typeof(Plugin).Assembly.GetManifestResourceStream(typeof(Plugin).Namespace + ".Web.dashboard.js");
        if (stream is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "no-cache";
        return File(stream, "application/javascript; charset=utf-8");
    }

    [HttpGet("DashboardCard")]
    [Authorize(Policy = "RequiresElevation")]
    public IActionResult GetNumbers() => Ok(new
    {
        Enabled = Plugin.Instance!.Configuration.DashboardCard,
        Channels = _library.GetCount(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.LiveTvChannel] }),
        Watching = _now.Snapshot().Counts.LiveTv
    });
}

using Jellyfin.Data.Enums;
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

    public DashboardCardController(ILibraryManager library)
    {
        _library = library;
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

        // Only what is on now or still to come: ended programmes stay in the database until the next clear-out.
        Programmes = _library.GetCount(new InternalItemsQuery { IncludeItemTypes = [BaseItemKind.LiveTvProgram], MinEndDate = DateTime.UtcNow })
    });
}

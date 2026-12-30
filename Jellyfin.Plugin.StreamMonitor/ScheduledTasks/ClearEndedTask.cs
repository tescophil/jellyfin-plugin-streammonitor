// Jellyfin 12 only, see EndedProgrammes.
#if !JELLYFIN_10_11
using System.Globalization;
using Jellyfin.Plugin.StreamMonitor.Services;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.ScheduledTasks;

/// <summary>
/// Clears ended programmes out of Jellyfin's guide every hour, a few hundred at a time, so there is no big clear-out at
/// night that keeps the database busy for minutes.
/// </summary>
public class ClearEndedTask : IScheduledTask
{
    private readonly ITaskManager _tasks;
    private readonly ILibraryManager _library;
    private readonly ILogger<ClearEndedTask> _logger;

    public ClearEndedTask(ITaskManager tasks, ILibraryManager library, ILogger<ClearEndedTask> logger)
    {
        _tasks = tasks;
        _library = library;
        _logger = logger;
    }

    public string Name => "Clear ended programmes out of the guide";

    /// <summary>The task's key. The Guide Management tab looks for it too.</summary>
    internal const string TaskKey = "LiveTvClearEnded";

    /// <summary>Jellyfin's own "Optimize database" task. It rewrites the whole database file, and nothing else can write until it is done.</summary>
    private const string OptimizeTaskKey = "OptimizeDatabaseTask";

    public string Key => TaskKey;

    public string Description =>
        "Deletes programmes that ended over an hour ago from Jellyfin's guide, in bulk, so that Refresh Guide doesn't have to delete them one by one. Skipped while Live TV is refreshing or Jellyfin is optimizing its database.";

    public string Category => "Live TV";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() =>
        [new TaskTriggerInfo { Type = TaskTriggerInfoType.IntervalTrigger, IntervalTicks = TimeSpan.FromHours(1).Ticks }];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var busy = _tasks.ScheduledTasks.FirstOrDefault(
            t => t.State != TaskState.Idle && (t.ScheduledTask.Key == OptimizeTaskKey || RefreshAllTask.WritesGuide(t.ScheduledTask.Key)));
        if (busy is not null)
        {
            _logger.LogInformation("Not clearing ended programmes out of the guide now: \"{Task}\" is running", busy.Name);
            return;
        }

        await RunAsync(_library, _logger, progress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Clears them, and logs what was done.</summary>
    internal static async Task RunAsync(ILibraryManager library, ILogger logger, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var (removed, took, longest) = await EndedProgrammes.ClearAsync(library, progress, cancellationToken).ConfigureAwait(false);
        if (removed > 0)
        {
            var message = string.Create(
                CultureInfo.InvariantCulture,
                $"Cleared {removed} ended programmes out of the guide in {took.TotalSeconds:0.0} seconds (database busy for at most {longest.TotalSeconds:0.0} seconds at a time)");
            logger.LogInformation("{Message}", message);
            Activity.Add(ActivityKind.Info, message);
        }
    }
}
#endif

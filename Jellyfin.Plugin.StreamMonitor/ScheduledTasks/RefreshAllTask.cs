using System.Text.Json;
using Jellyfin.Plugin.StreamMonitor.Services;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.LiveTv;
using MediaBrowser.Model.Tasks;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.StreamMonitor.ScheduledTasks;

/// <summary>
/// Runs the refresh tasks of the BBC TV, Pluto TV, Plex TV and Samsung TV plugins one after another, in the order of their
/// duplicate check's priority lists, and then Jellyfin's Refresh Guide. Has no trigger of its own to begin with: with
/// the plugins' own daily triggers still there, everything would run twice.
/// </summary>
public class RefreshAllTask : IScheduledTask
{
    private const string TaskKey = "LiveTvRefreshAll";
    private const string GuideTaskKey = "RefreshGuide";

    /// <summary>The plugins it knows, in the default priority order. Name: as in the priority lists.</summary>
    private static readonly (string TaskKey, string Name, string Marker)[] Known =
    [
        ("BbcLiveTvRefresh", "BBC", "/BbcLiveTv/"),
        ("PlutoTvRefresh", "Pluto", "/PlutoTV/"),
        ("PlexTvRefresh", "Plex", "/PlexTV/"),
        ("SamsungTvRefresh", "Samsung", "/SamsungTV/")
    ];

    private readonly ITaskManager _tasks;
    private readonly IConfigurationManager _config;
    private readonly IApplicationPaths _paths;
    private readonly ILibraryManager _library;
    private readonly ILogger<RefreshAllTask> _logger;

    public RefreshAllTask(ITaskManager tasks, IConfigurationManager config, IApplicationPaths paths, ILibraryManager library, ILogger<RefreshAllTask> logger)
    {
        _tasks = tasks;
        _config = config;
        _paths = paths;
        _library = library;
        _logger = logger;
    }

    public string Name => "Refresh all Live TV, one at a time";

    public string Key => TaskKey;

    public string Description =>
        "Refreshes the BBC TV, Pluto TV, Plex TV and Samsung TV plugins one after another, highest in the duplicate check's priority list first, and then Jellyfin's guide.";

    public string Category => "Live TV";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        var tuners = ((LiveTvOptions)_config.GetConfiguration("livetv")).TunerHosts ?? [];
        var workers = new Dictionary<string, IScheduledTaskWorker>(StringComparer.Ordinal);
        var sources = new List<RefreshSource>();
        foreach (var (key, name, marker) in Known)
        {
            if (Find(key) is { } worker)
            {
                workers[name] = worker;
                var tuner = tuners.FirstOrDefault(t => (t.Url ?? string.Empty).Contains(marker, StringComparison.OrdinalIgnoreCase));
                var (priority, checkOn) = ReadBoard(name);
                sources.Add(new RefreshSource(name, $"{name} {tuner?.FriendlyName} {tuner?.Url}", priority, checkOn));
            }
        }

        var order = RefreshOrder.Of(sources, out var conflict);
        if (conflict)
        {
            Say(ActivityKind.Warning, "The plugins' duplicate check priority lists contradict each other. Set the same order in each of them");
        }

        var guide = Find(GuideTaskKey);
        Say(ActivityKind.Info, "Refreshing Live TV in this order: " + string.Join(", ", order.Select(s => s.Name).Append("Jellyfin's guide")));

        // The guide refresh is about as long as the rest together, so it gets half of the bar.
        var share = order.Count == 0 ? 0 : 50.0 / order.Count;
        for (var i = 0; i < order.Count; i++)
        {
            await RunAsync(workers[order[i].Name], order[i].Name, progress, i * share, share, cancellationToken).ConfigureAwait(false);

            // A plugin set to refresh Jellyfin's guide after its own refresh has just started that. It runs at the end instead.
            if (guide is not null && guide.State == TaskState.Running)
            {
                _tasks.Cancel(guide);
            }
        }

        if (guide is null)
        {
            Say(ActivityKind.Warning, "Jellyfin's Refresh Guide task was not found");
            return;
        }

        await IdleAsync(guide, cancellationToken).ConfigureAwait(false);
        await ClearEndedAsync(cancellationToken).ConfigureAwait(false);
        DropSavedGuides();
        var result = await RunAsync(guide, "Jellyfin's guide", progress, 50, 50, cancellationToken).ConfigureAwait(false);
        progress.Report(100);
        if (result != TaskCompletionStatus.Completed)
        {
            throw new InvalidOperationException("Jellyfin's guide refresh did not finish: " + result);
        }
    }

    /// <summary>Whether a task is one of those that change the guide: this one, a plugin's, or Jellyfin's own.</summary>
    internal static bool WritesGuide(string key) => key is TaskKey or GuideTaskKey || Known.Any(k => k.TaskKey == key);

    /// <summary>The programmes that ended since the last hourly clear-out, before Jellyfin deletes them one at a time.</summary>
    private async Task ClearEndedAsync(CancellationToken cancellationToken)
    {
#if JELLYFIN_10_11
        await Task.CompletedTask.ConfigureAwait(false);
#else
        // Without a trigger it is turned off.
        if (Find(ClearEndedTask.TaskKey) is not { Triggers.Count: > 0 })
        {
            return;
        }

        try
        {
            await ClearEndedTask.RunAsync(_library, _logger, null, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not clear the ended programmes out of the guide; Jellyfin's guide refresh will do it");
        }
#endif
    }

    private IScheduledTaskWorker? Find(string key) =>
        _tasks.ScheduledTasks.FirstOrDefault(t => string.Equals(t.ScheduledTask.Key, key, StringComparison.Ordinal));

    /// <summary>Runs a task to its end. One that is already running is waited for, not run again. A failure is logged, and
    /// the next task still gets its turn.</summary>
    private async Task<TaskCompletionStatus> RunAsync(
        IScheduledTaskWorker worker, string name, IProgress<double> progress, double start, double share, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        progress.Report(start);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        using var stop = cancellationToken.Register(() => _tasks.Cancel(worker));
        Task run = Task.CompletedTask;
        if (worker.State == TaskState.Idle)
        {
            run = _tasks.Execute(worker, new TaskOptions());
        }
        else
        {
            Say(ActivityKind.Info, $"{name}: already refreshing, waiting for it to finish");
        }

        while (!run.IsCompleted || worker.State != TaskState.Idle)
        {
            // Not cancelled here: the running task is told to stop, and this waits until it has.
            await Task.Delay(500, CancellationToken.None).ConfigureAwait(false);
            progress.Report(start + (share * Math.Clamp(worker.CurrentProgress ?? 0, 0, 100) / 100));
        }

        try
        {
            await run.ConfigureAwait(false);
        }
        catch (InvalidOperationException)
        {
            // It was started from somewhere else in the same moment.
            await IdleAsync(worker, cancellationToken).ConfigureAwait(false);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var status = worker.LastExecutionResult?.Status ?? TaskCompletionStatus.Failed;
        var took = $"{(int)clock.Elapsed.TotalMinutes}m {clock.Elapsed.Seconds}s";
        if (status == TaskCompletionStatus.Completed)
        {
            Say(ActivityKind.Info, $"{name}: refreshed in {took}");
        }
        else
        {
            Say(ActivityKind.Warning, $"{name}: refresh {(status == TaskCompletionStatus.Cancelled ? "was cancelled" : "failed")} after {took}");
        }

        return status;
    }

    private static async Task IdleAsync(IScheduledTaskWorker worker, CancellationToken cancellationToken)
    {
        while (worker.State != TaskState.Idle)
        {
            await Task.Delay(500, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>The priority list a plugin shares with the others, in Jellyfin's data folder.</summary>
    private (IReadOnlyList<string>? Priority, bool CheckOn) ReadBoard(string name)
    {
        var file = Path.Join(_paths.DataPath, "livetv-dedupe", name.ToLowerInvariant() + ".json");
        try
        {
            if (File.Exists(file) && JsonSerializer.Deserialize<Board>(File.ReadAllText(file)) is { Priority: not null } board)
            {
                return (board.Priority.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), board.CheckOn);
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not read the priority list in {File}", file);
        }

        return (null, true);
    }

    /// <summary>Jellyfin uses a downloaded guide again for up to an hour, so the plugins' saved copies go first.</summary>
    private void DropSavedGuides()
    {
        var providers = ((LiveTvOptions)_config.GetConfiguration("livetv")).ListingProviders ?? [];
        foreach (var provider in providers.Where(p => Known.Any(k => (p.Path ?? string.Empty).Contains(k.Marker, StringComparison.OrdinalIgnoreCase))))
        {
            try
            {
                File.Delete(Path.Join(_paths.CachePath, "xmltv", provider.Id + ".xml"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not delete Jellyfin's saved guide {Id}", provider.Id);
            }
        }
    }

    private void Say(ActivityKind kind, string message)
    {
        _logger.Log(kind == ActivityKind.Warning ? LogLevel.Warning : LogLevel.Information, "{Message}", message);
        Activity.Add(kind, message);
    }

    private sealed class Board
    {
        public string? Priority { get; set; }

        public bool CheckOn { get; set; } = true;
    }
}

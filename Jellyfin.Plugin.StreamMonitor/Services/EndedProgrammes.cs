// Jellyfin 12 only: on 10.11 the bulk delete also deletes the items' files, so there it is left to Jellyfin.
#if !JELLYFIN_10_11
using System.Diagnostics;
using Jellyfin.Data.Enums;
using MediaBrowser.Controller.Dto;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;

namespace Jellyfin.Plugin.StreamMonitor.Services;

/// <summary>
/// Clears ended programmes out of Jellyfin's guide in bulk. Jellyfin's guide refresh deletes them one at a time, each in a
/// database transaction of its own, which takes over an hour for a big guide on a small server.
/// It removes the programmes of every tuner that ended over an hour ago: the same ones the guide refresh would delete, as
/// that asks for the guide from an hour ago onwards. Recordings are separate items and are not touched.
/// </summary>
public static class EndedProgrammes
{
    /// <summary>How many programmes are deleted at a time. Everything else that wants to write to the database waits for one
    /// batch at most.</summary>
    public const int BatchSize = 100;

    /// <summary>How long after its end a programme is kept, the same as in Jellyfin's guide refresh.</summary>
    public static readonly TimeSpan Keep = TimeSpan.FromHours(1);

    /// <summary>The gap between batches, which lets whatever is waiting for the database in.</summary>
    private static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(250);

    /// <summary>Deletes the programmes that ended over an hour ago.</summary>
    /// <param name="library">Jellyfin's library manager.</param>
    /// <param name="progress">Told the percentage done.</param>
    /// <param name="cancellationToken">Stops it between batches.</param>
    /// <returns>How many were deleted, how long it took, and the longest the database was busy in one go.</returns>
    public static async Task<(int Removed, TimeSpan Took, TimeSpan LongestBatch)> ClearAsync(
        ILibraryManager library, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var clock = Stopwatch.StartNew();
        var before = DateTime.UtcNow - Keep;

        // Found once, not once per batch: finding them reads the whole guide.
        var ended = library.GetItemList(new InternalItemsQuery
            {
                IncludeItemTypes = [BaseItemKind.LiveTvProgram],
                MaxEndDate = before,
                GroupByPresentationUniqueKey = false,
                DtoOptions = new DtoOptions(false) { EnableImages = false }
            })
            .OfType<LiveTvProgram>()
            .Where(p => p.EndDate <= before)
            .ToList<BaseItem>();
        var removed = 0;
        var longest = TimeSpan.Zero;
        foreach (var batch in ended.Chunk(BatchSize))
        {
            if (removed > 0)
            {
                await Task.Delay(Gap, cancellationToken).ConfigureAwait(false);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var started = clock.Elapsed;
            library.DeleteItemsUnsafeFast(batch);
            var took = clock.Elapsed - started;
            longest = took > longest ? took : longest;
            removed += batch.Length;
            progress?.Report(100.0 * removed / ended.Count);
        }

        return (removed, clock.Elapsed, longest);
    }
}
#endif

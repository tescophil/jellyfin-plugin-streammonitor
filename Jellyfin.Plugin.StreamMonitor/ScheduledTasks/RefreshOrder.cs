namespace Jellyfin.Plugin.StreamMonitor.ScheduledTasks;

/// <summary>A Live TV plugin in the chain.</summary>
/// <param name="Name">Its name, such as Pluto.</param>
/// <param name="Description">What the lines of a priority list are looked for in: its name, and its tuner's name and address.</param>
/// <param name="Priority">Its own priority list for the duplicate check, highest first. Null when it hasn't shared one yet.</param>
/// <param name="CheckOn">Whether its duplicate check is on.</param>
public sealed record RefreshSource(string Name, string Description, IReadOnlyList<string>? Priority, bool CheckOn);

/// <summary>
/// The order to refresh the Live TV plugins in. A plugin leaves out channels that a source higher in its own priority
/// list has, and wants to know which of those work now, so it goes after them.
/// </summary>
public static class RefreshOrder
{
    /// <summary>Works out the order.</summary>
    /// <param name="sources">The plugins, in the order to use when the lists don't say.</param>
    /// <param name="conflict">True when the lists contradict each other, such as two plugins that each put the other first.</param>
    /// <returns>The plugins, first to refresh first.</returns>
    public static List<RefreshSource> Of(IReadOnlyList<RefreshSource> sources, out bool conflict)
    {
        conflict = false;

        // Average position over all the lists: decides between plugins that don't depend on each other.
        var lists = sources.Where(s => s.Priority is { Count: > 0 }).Select(s => s.Priority!).ToList();
        var left = sources
            .OrderBy(s => lists.Count == 0 ? 0 : lists.Average(l => Rank(l, s.Description)))
            .ToList();
        var order = new List<RefreshSource>();
        while (left.Count > 0)
        {
            var next = left.FirstOrDefault(s => !left.Any(o => o != s && Needs(s, o)));
            conflict |= next is null;
            next ??= left[0];
            left.Remove(next);
            order.Add(next);
        }

        return order;
    }

    /// <summary>Whether a plugin's duplicate check looks at another plugin's channels.</summary>
    private static bool Needs(RefreshSource plugin, RefreshSource other) =>
        plugin.CheckOn && plugin.Priority is { Count: > 0 } list
        && Rank(list, other.Description) < Rank(list, plugin.Description)
        && !(Rank(list, other.Description) < 0 && GivesWay(other, plugin));

    /// <summary>
    /// Whether a plugin's list names both and puts the other one higher. When the other's list doesn't name this one at all,
    /// because it was saved before this one existed, that settles it: the plugins' own check has the same rule.
    /// </summary>
    private static bool GivesWay(RefreshSource plugin, RefreshSource other) =>
        plugin.CheckOn && plugin.Priority is { Count: > 0 } list
        && Rank(list, other.Description) is >= 0 and var rank && rank < Rank(list, plugin.Description);

    /// <summary>The same rule as the plugins' own check: position in the list, unlisted ones take the "*" line, or come
    /// above everything without one.</summary>
    private static int Rank(IReadOnlyList<string> lines, string description)
    {
        var star = -1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i] == "*")
            {
                star = star < 0 ? i : star;
            }
            else if (description.Contains(lines[i], StringComparison.OrdinalIgnoreCase))
            {
                return i;
            }
        }

        return star;
    }
}

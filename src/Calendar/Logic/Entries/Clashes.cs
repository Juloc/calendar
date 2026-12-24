namespace Calendar.Entries;

/// <summary>
/// Which planned block lies on another timed entry (pure). Only an entry the person may change (a routine or To-Do block, an entry of their own) can carry the sign; the other one must count as busy; both are neither done, skipped
/// nor cancelled. Of two such blocks only one carries it: the planner's, else the one that starts later. An entry of the family with a hidden title is never named.
/// </summary>
public static class Clashes
{
    /// <summary>For each block that carries the sign the entry it lies on (the earliest one).</summary>
    public static Dictionary<(Guid Id, DateOnly? On), EntryDto> Find(IEnumerable<EntryDto> entries)
    {
        var timed = entries.Where(e => !e.AllDay && e.State is not ("cancelled" or "done" or "skipped") && (e.Mine || !string.IsNullOrEmpty(e.Title)))
            .OrderBy(e => e.Start).ThenBy(e => e.Id).ToList();
        var found = new Dictionary<(Guid, DateOnly?), EntryDto>();
        for (var i = 0; i < timed.Count; i++)
            for (var j = i + 1; j < timed.Count && timed[j].Start < timed[i].End; j++)
            {
                var (first, later) = (timed[i], timed[j]);
                if (later.End <= first.Start) continue;
                var onFirst = Carries(first) && later.Busy;
                var onLater = Carries(later) && first.Busy;
                if (!onFirst && !onLater) continue;
                var carrier = onFirst && onLater ? Planned(first) && !Planned(later) ? first : later : onFirst ? first : later;
                found.TryAdd((carrier.Id, carrier.OccurrenceDate), ReferenceEquals(carrier, first) ? later : first);
            }
        return found;
    }

    private static bool Carries(EntryDto e) => e.Mine && !e.Readonly && e.Origin != "fixed";

    private static bool Planned(EntryDto e) => e.Origin is "routine" or "task";
}

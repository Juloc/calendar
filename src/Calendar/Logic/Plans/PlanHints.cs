namespace Calendar.Planner;

/// <summary>A block the planner made (or the person moved), as the hints need it.</summary>
public sealed record HintBlock(string Title, DateTimeOffset Start, DateTimeOffset End);
/// <summary>A date that takes time: the person's own or one the family shares. <c>Title</c> is null for a busy time shared without a title.</summary>
public sealed record HintDate(string? Title, DateTimeOffset Start, DateTimeOffset End, string Kind);
/// <summary>Something the planner could not place, as <c>plan_state</c> keeps it (reason is the planner's code).</summary>
public sealed record HintUnplaced(string Title, DateOnly Day, string Reason);

/// <summary>
/// One hint. <c>Kind</c>: "overlap" (a block lies on a date), "buffer" (a block is closer to a date than the buffer: <c>Minutes</c> is the real gap, <c>Buffer</c> the set one),
/// "unplaced" (<c>Other</c> holds the planner's reason code). A hint is a sentence about the plan, never a change (ARCHITECTURE.md 6.4).
/// </summary>
public sealed record PlanWarning(string Kind, DateOnly Day, string? Title, string? Other, int Minutes = 0, int Buffer = 0);

/// <summary>The planner's warnings, found in what is stored: so a block the person moved onto a date shows up too. Pure: no database, no clock.</summary>
public static class PlanHints
{
    public static IReadOnlyList<PlanWarning> Compute(IReadOnlyList<HintBlock> blocks, IReadOnlyList<HintDate> dates, PlanRules rules, TimeZoneInfo zone, IReadOnlyList<HintUnplaced> unplaced)
    {
        var found = new List<PlanWarning>();
        foreach (var b in blocks.Where(b => b.End > b.Start))
        {
            var day = DayPlanner.LocalDate(b.Start, zone);
            foreach (var d in dates.Where(d => d.End > d.Start))
            {
                if (b.Start < d.End && b.End > d.Start) { found.Add(new("overlap", day, b.Title, d.Title)); continue; }
                var (before, after) = d.Kind == "appointment" ? (rules.BufferAppointmentBefore, rules.BufferAppointmentAfter) : (rules.BufferEventBefore, rules.BufferEventAfter);
                if (b.End <= d.Start && (d.Start - b.End).TotalMinutes is var g1 && g1 < before) found.Add(new("buffer", day, b.Title, d.Title, (int)g1, before));
                else if (b.Start >= d.End && (b.Start - d.End).TotalMinutes is var g2 && g2 < after) found.Add(new("buffer", day, b.Title, d.Title, (int)g2, after));
            }
        }
        found.AddRange(unplaced.Select(u => new PlanWarning("unplaced", u.Day, u.Title, u.Reason)));
        return found.OrderBy(w => w.Day).ThenBy(w => w.Kind == "overlap" ? 0 : w.Kind == "buffer" ? 1 : 2).ThenBy(w => w.Title, StringComparer.Ordinal).ThenBy(w => w.Other, StringComparer.Ordinal).ToList();
    }
}

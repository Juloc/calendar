namespace Calendar.Plans;

/// <summary>A block of a routine as the week reads it (cancelled and deleted ones are never read).</summary>
public sealed record WeekBlock(Guid EntryId, Guid RoutineId, DateTimeOffset Start, DateTimeOffset End, string State, bool Lapsed, string? Key);

/// <summary>
/// One day of one routine. <c>State</c>: done, planned, missed, skipped or none. <c>Time</c> (local, HH:mm) and <c>EntryId</c> are of the block a tick acts on; <c>Done</c> of <c>Of</c> counts the day's blocks (shown instead of the time
/// when there is more than one).
/// </summary>
public sealed record RoutineDay(DateOnly Day, string State, string? Time, Guid? EntryId, int Done, int Of);

/// <summary>The state of a day and what a tick does to it, from its blocks. Pure (ARCHITECTURE.md 4.9).</summary>
public static class RoutineWeeks
{
    public const string Done = "done", Planned = "planned", Missed = "missed", Skipped = "skipped", None = "none";

    /// <summary>What one block is now: done, planned (still open and not behind now), missed (open and over, or lapsed) or skipped (left out by somebody).</summary>
    public static string Of(WeekBlock b, DateTimeOffset now) => b.State switch
    {
        "done" => Done,
        "skipped" => b.Lapsed ? Missed : Skipped,
        _ => b.End > now ? Planned : Missed,
    };

    /// <summary>The block a tick of the day acts on: the first still open (also one that is over), else the first left out, else the last done one (the tick is taken back). Null without blocks.</summary>
    public static WeekBlock? Target(IReadOnlyList<WeekBlock> day, DateTimeOffset now)
    {
        var sorted = day.OrderBy(b => b.Start).ThenBy(b => b.EntryId).ToList();
        return sorted.FirstOrDefault(b => Of(b, now) is Planned or Missed) ?? sorted.FirstOrDefault(b => Of(b, now) == Skipped) ?? sorted.LastOrDefault();
    }

    /// <summary>Done when all are done; planned while something is open ahead; else missed when something is over and open; else skipped (also a day partly done and partly left out).</summary>
    public static RoutineDay Day(DateOnly date, IReadOnlyList<WeekBlock> blocks, TimeZoneInfo zone, DateTimeOffset now)
    {
        if (blocks.Count == 0) return new(date, None, null, null, 0, 0);
        var states = blocks.Select(b => Of(b, now)).ToList();
        var done = states.Count(s => s == Done);
        var state = done == blocks.Count ? Done : states.Contains(Planned) ? Planned : states.Contains(Missed) ? Missed : Skipped;
        var at = Target(blocks, now)!;
        return new(date, state, TimeZoneInfo.ConvertTime(at.Start, zone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture), at.EntryId, done, blocks.Count);
    }
}

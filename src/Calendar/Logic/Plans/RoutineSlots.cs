using Calendar.Ai;
using Calendar.Planner;

namespace Calendar.Plans;

/// <summary>A time where a routine could go.</summary>
public sealed record FreeRange(DateTimeOffset Start, DateTimeOffset End);

/// <summary>A date that is in the way of a routine; only an own date has a title to name.</summary>
public sealed record Blocker(DateTimeOffset Start, DateTimeOffset End, string Kind, bool Own, string? Title);

/// <summary>Where a routine could go and what stands in its way (ARCHITECTURE.md 4.9). Pure.</summary>
public static class RoutineSlots
{
    /// <summary>
    /// The free ranges of at least <paramref name="minutes"/> in the local days from..to: <see cref="AiFreeTime.Slots"/> over the dates (day window, buffers, nothing before now), less the blocks that are there already
    /// (a block has no buffer). Starts are on the planner's five minutes.
    /// </summary>
    public static List<FreeRange> Free(DateOnly from, DateOnly to, TimeZoneInfo zone, PlanRules rules, IReadOnlyList<Blocker> dates, IReadOnlyList<FreeRange> blocks, int minutes, DateTimeOffset now)
    {
        var spans = dates.Select(d => new BusySpan(d.Start, d.End, d.Kind, !d.Own)).ToList();
        var slots = AiFreeTime.Slots(from, to, zone, rules.DayStart, rules.DayEnd, spans, rules.BufferEventBefore, rules.BufferEventAfter, rules.BufferAppointmentBefore, rules.BufferAppointmentAfter, minutes, now);
        var free = new List<FreeRange>();
        foreach (var (start, end) in slots)
            foreach (var (s, e) in AiFreeTime.Gaps(start, end, blocks.Select(b => (b.Start, b.End)), minutes))
            {
                var at = RoundUp(s);
                if (e - at >= TimeSpan.FromMinutes(minutes)) free.Add(new(at, e));
            }
        return free;
    }

    private static DateTimeOffset RoundUp(DateTimeOffset t)
    {
        var step = TimeSpan.FromMinutes(DayPlanner.RoundMinutes).Ticks;
        return new DateTimeOffset((t.UtcTicks + step - 1) / step * step, TimeSpan.Zero);
    }

    /// <summary>
    /// The one date of the day that leaves no room for the routine in its window (also with the buffers), or null when none or more than one does: then no date alone is to blame.
    /// </summary>
    public static Blocker? Culprit(DateOnly day, TimeZoneInfo zone, TimeOnly from, TimeOnly to, int minutes, PlanRules rules, IReadOnlyList<Blocker> dates)
    {
        var (open, close) = (DayPlanner.ToInstant(day, from, zone), DayPlanner.ToInstant(day, to, zone));
        var alone = dates.Where(d =>
        {
            var (before, after) = d.Kind == "appointment" ? (rules.BufferAppointmentBefore, rules.BufferAppointmentAfter) : (rules.BufferEventBefore, rules.BufferEventAfter);
            var (s, e) = (d.Start.AddMinutes(-before), d.End.AddMinutes(after));
            return s < close && e > open && AiFreeTime.Gaps(open, close, [(s, e)], minutes).Count == 0;
        }).Take(2).ToList();
        return alone.Count == 1 ? alone[0] : null;
    }
}

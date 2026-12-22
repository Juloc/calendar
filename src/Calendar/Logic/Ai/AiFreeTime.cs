namespace Calendar.Ai;

/// <summary>The free gaps of a day window, from the busy blocks of every list. Pure.</summary>
public static class AiFreeTime
{
    /// <summary>The gaps of at least <paramref name="minMinutes"/> inside [open, close]: each busy block is clipped to the window, blocks that overlap count once, and the last gap up to close is kept.</summary>
    public static List<(DateTimeOffset Start, DateTimeOffset End)> Gaps(DateTimeOffset open, DateTimeOffset close, IEnumerable<(DateTimeOffset Start, DateTimeOffset End)> busy, int minMinutes)
    {
        var gaps = new List<(DateTimeOffset, DateTimeOffset)>();
        var at = open;
        foreach (var (s, e) in busy.OrderBy(b => b.Start))
        {
            var bs = s < open ? open : s; var be = e > close ? close : e;
            if (be <= bs) continue;                                                                         // outside the window
            if (bs > at && (bs - at).TotalMinutes >= minMinutes) gaps.Add((at, bs));
            if (be > at) at = be;
        }
        if (close > at && (close - at).TotalMinutes >= minMinutes) gaps.Add((at, close));
        return gaps;
    }

    /// <summary>
    /// The free slots of the local days <paramref name="firstDay"/> to <paramref name="lastDay"/> (both included): inside the day window of each day, with every busy block made longer by the buffer of its kind (an appointment has its own),
    /// nothing before <paramref name="now"/>, and only slots of at least <paramref name="minMinutes"/>. Pure: the busy blocks are the planner's own (<c>BusySpan</c>), so the answer agrees with where the planner would put a block.
    /// </summary>
    public static List<(DateTimeOffset Start, DateTimeOffset End)> Slots(DateOnly firstDay, DateOnly lastDay, TimeZoneInfo zone, TimeOnly dayStart, TimeOnly dayEnd, IReadOnlyList<Calendar.Planner.BusySpan> busy,
        int bufferEventBefore, int bufferEventAfter, int bufferAppointmentBefore, int bufferAppointmentAfter, int minMinutes, DateTimeOffset now)
    {
        var widened = busy.Select(b =>
        {
            var (before, after) = b.Kind == "appointment" ? (bufferAppointmentBefore, bufferAppointmentAfter) : (bufferEventBefore, bufferEventAfter);
            return (Start: b.Start.AddMinutes(-before), End: b.End.AddMinutes(after));
        }).ToList();
        var slots = new List<(DateTimeOffset, DateTimeOffset)>();
        if (dayEnd <= dayStart) return slots;
        for (var day = firstDay; day <= lastDay; day = day.AddDays(1))
        {
            var open = Calendar.Planner.DayPlanner.ToInstant(day, dayStart, zone);
            var close = Calendar.Planner.DayPlanner.ToInstant(day, dayEnd, zone);
            if (open < now) open = now;
            if (close <= open) continue;
            slots.AddRange(Gaps(open, close, widened, minMinutes));
        }
        return slots;
    }
}

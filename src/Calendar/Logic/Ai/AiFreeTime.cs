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
}

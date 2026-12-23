using System.Globalization;
using Base.Core.Ics;
using IcsEvent = Base.Core.Ics.IcsEvent;

namespace Calendar.Fixed;

/// <summary>One event of a feed, not yet expanded. Times are wall-clock times in <see cref="Zone"/> (so a daily event stays at the same local time over a change of summer time). <see cref="ExDates"/> are wall-clock times in <see cref="Zone"/> too (converted when read); <see cref="RecurrenceId"/> is a wall-clock time in <see cref="RecurrenceZone"/> (the zone it was written in; <see cref="Zone"/> when null).</summary>
public sealed record FeedEvent(string Uid, string Title, DateTime Start, TimeZoneInfo Zone, bool AllDay, TimeSpan Duration, IReadOnlyDictionary<string, string>? Rule, HashSet<DateTime> ExDates, DateTime? RecurrenceId, bool Cancelled, TimeZoneInfo? RecurrenceZone = null);

/// <summary>The feed needs more work than a calendar feed should (see <see cref="ParseBudget"/>).</summary>
public sealed class IcsTooComplexException() : Exception("too_complex");

/// <summary>
/// One budget of steps for a whole feed, shared by all its events: every candidate and every step of a rule spends from it, and the time is checked now and then.
/// A feed that spends it all is refused as too complex (a hostile feed cannot tie up the processor, whatever its rules are).
/// </summary>
public sealed class ParseBudget(int steps, CancellationToken ct)
{
    public const int DefaultSteps = 200_000;
    private int _left = steps;
    public ParseBudget() : this(DefaultSteps, CancellationToken.None) { }
    public void Spend(int n = 1)
    {
        if ((_left -= n) < 0) throw new IcsTooComplexException();
        if ((_left & 255) == 0) ct.ThrowIfCancellationRequested();
    }
}

public sealed record Occurrence(string Uid, string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay);

/// <summary>
/// A subscription feed: the events as the base's reader of calendar files gives them (<see cref="IcsReader"/>), narrowed to what is expanded here, then expanded inside a window, and the birthdays. Pure: it never throws for bad input
/// (a bad event is skipped) and keeps to its bounds.
/// </summary>
public static class IcsParser
{
    public const int MaxEvents = 5000, MaxOccurrencesPerEvent = 1000, MaxIterations = 50_000, MaxCountedIterations = 20_000, MaxTitle = 200;

    /// <summary>The limits of base's reader for a feed: nothing a feed of the allowed size (FeedFetcher.MaxBytes) holds is cut before the old bounds.</summary>
    private static readonly IcsLimits Limits = new() { MaxBytes = 4 * FeedFetcher.MaxBytes, MaxLineBytes = 4 * FeedFetcher.MaxBytes, MaxEvents = MaxEvents, MaxTitleLength = MaxTitle, MaxPropertiesPerEvent = 5000, MaxDates = 25_000 };

    /// <summary>
    /// The events of a feed, read by the base (<see cref="IcsReader"/>) and narrowed to what is expanded here: an event without a UID and a rule this code does not
    /// apply are skipped (and counted), an event is at most 31 days long.
    /// </summary>
    public static List<FeedEvent> Read(string text, TimeZoneInfo personZone, out int skipped)
    {
        var file = IcsReader.Read(text, personZone, Limits);
        skipped = file.Skipped;
        var events = new List<FeedEvent>();
        foreach (var e in file.Events)
        {
            if (ToEvent(e, personZone) is { } ev) events.Add(ev); else skipped++;
        }
        return events;
    }

    private static FeedEvent? ToEvent(IcsEvent e, TimeZoneInfo personZone)
    {
        if (e.Uid.Length == 0) return null;
        DateTime? recId = e.RecurrenceId?.Local;
        var recZone = e.RecurrenceId?.Zone;
        // a cancelled instance of a series names the instance it removes
        if (e.Status == IcsStatus.Cancelled) return new(e.Uid, "", default, personZone, false, TimeSpan.Zero, null, [], recId, true, recZone);
        var zone = e.Start.Zone;
        try
        {
            var duration = InZone(e.End.Local, e.End.Zone, zone) - e.Start.Local;
            if (duration <= TimeSpan.Zero) duration = e.AllDay ? TimeSpan.FromDays(1) : TimeSpan.FromMinutes(1);
            if (duration > TimeSpan.FromDays(31)) duration = TimeSpan.FromDays(31);
            // a rule this code does not apply is refused, not half-applied (the event is skipped): other frequencies than day to year and parts it does not know
            var rule = e.Rule?.Parts;
            if (rule is not null && (e.Rule!.Text.Length > 500 || rule["FREQ"] is not ("DAILY" or "WEEKLY" or "MONTHLY" or "YEARLY") || !RuleUnderstood(rule, rule["FREQ"]))) return null;
            var ex = new HashSet<DateTime>();
            foreach (var t in e.ExDates)
            {
                try { ex.Add(t.Kind == IcsTimeKind.Date ? t.Local : InZone(t.Local, t.Zone, zone)); }      // the same instant, written as the start's wall time (a UTC EXDATE for a start with a TZID)
                catch (ArgumentOutOfRangeException) { }
            }
            return new(e.Uid, e.Summary, e.Start.Local, zone, e.AllDay, duration, rule, ex, recId, false, recZone);
        }
        catch (ArgumentException) { return null; }              // a date at the edge of what an instant can hold
    }

    /// <summary>The wall-clock time in <paramref name="to"/> of a wall-clock time in <paramref name="from"/> (the same instant).</summary>
    private static DateTime InZone(DateTime local, TimeZoneInfo from, TimeZoneInfo to) => from == to ? local : TimeZoneInfo.ConvertTime(ToInstant(local, from), to).DateTime;

    private static readonly string[] NotSupported = ["BYSETPOS", "BYYEARDAY", "BYWEEKNO", "BYHOUR", "BYMINUTE", "BYSECOND"];

    /// <summary>False when the rule has a part this reader does not apply, a part the frequency does not allow (RFC 5545 3.3.10), or a list it cannot read in full: such a rule would show wrong dates.</summary>
    private static bool RuleUnderstood(IReadOnlyDictionary<string, string> rule, string freq)
    {
        if (NotSupported.Any(rule.ContainsKey)) return false;
        if (rule.TryGetValue("BYDAY", out var bd))
        {
            var days = ByDay(bd);
            if (days.Count == 0 || days.Count != bd.Split(',').Length) return false;
            if (freq is "DAILY" or "WEEKLY" && days.Any(d => d.Ordinal != 0)) return false;           // an ordinal means the nth weekday of a month or year
        }
        if (rule.TryGetValue("BYMONTHDAY", out var bm))
        {
            if (freq == "WEEKLY") return false;                                                          // not allowed with WEEKLY
            if (bm.Split(',').Any(x => !int.TryParse(x, out var d) || d is < -31 or > 31 or 0)) return false;
        }
        if (rule.TryGetValue("BYMONTH", out var bmo) && bmo.Split(',').Any(x => !int.TryParse(x, out var d) || d is < 1 or > 12)) return false;
        return true;
    }

    // ---------- expansion inside a window ----------

    /// <summary>
    /// The occurrences of the events that touch [from, to). Recurrences are expanded only inside the window (a daily event since years is jumped to the window),
    /// at most <see cref="MaxOccurrencesPerEvent"/> per event and <see cref="MaxIterations"/> steps per rule.
    /// </summary>
    public static List<Occurrence> Expand(IReadOnlyList<FeedEvent> events, DateTimeOffset from, DateTimeOffset to) => Expand(events, from, to, new ParseBudget());

    public static List<Occurrence> Expand(IReadOnlyList<FeedEvent> events, DateTimeOffset from, DateTimeOffset to, ParseBudget budget)
    {
        // the instances an override or a cancellation names, as instants (the series may be written in another zone than the instance)
        var overridden = events.Where(e => e.RecurrenceId is not null && !e.Cancelled).GroupBy(e => e.Uid).ToDictionary(g => g.Key, g => g.Select(Named).OfType<DateTimeOffset>().ToHashSet());
        var cancelled = events.Where(e => e.RecurrenceId is not null && e.Cancelled).GroupBy(e => e.Uid).ToDictionary(g => g.Key, g => g.Select(Named).OfType<DateTimeOffset>().ToHashSet());
        var result = new List<Occurrence>();
        foreach (var ev in events.Where(e => !e.Cancelled))
        {
            budget.Spend();
            var skip = ev.ExDates.Select(d => Instant(d, ev.Zone)).OfType<DateTimeOffset>().ToHashSet();
            if (ev.RecurrenceId is null)
            {
                if (overridden.TryGetValue(ev.Uid, out var o)) skip.UnionWith(o);
                if (cancelled.TryGetValue(ev.Uid, out var c)) skip.UnionWith(c);
            }
            var emitted = 0;
            try
            {
                foreach (var start in Starts(ev, from, to, budget))
                {
                    budget.Spend();
                    var a = ToInstant(start, ev.Zone);
                    if (skip.Contains(a)) continue;
                    var b = ev.AllDay ? ToInstant(start.Date.AddDays(Math.Max(1, (int)Math.Round(ev.Duration.TotalDays))), ev.Zone) : a + ev.Duration;
                    if (b <= from || a >= to) continue;
                    result.Add(new(ev.Uid, ev.Title, a, b, ev.AllDay));
                    if (++emitted >= MaxOccurrencesPerEvent) break;
                }
            }
            catch (ArgumentOutOfRangeException) { /* a date outside what an instant can hold: this event gives what it gave so far, nothing stops */ }
        }
        return result;
    }

    private static DateTimeOffset? Named(FeedEvent e) => Instant(e.RecurrenceId!.Value, e.RecurrenceZone ?? e.Zone);

    private static DateTimeOffset? Instant(DateTime local, TimeZoneInfo zone) { try { return ToInstant(local, zone); } catch (ArgumentOutOfRangeException) { return null; } }

    private static DateTimeOffset ToInstant(DateTime local, TimeZoneInfo zone)
    {
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);                           // a time that does not exist (summer-time gap) moves forward
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();          // the database takes UTC only
    }

    /// <summary>The local start times of an event: the one start, or the rule's candidates, in order.</summary>
    private static IEnumerable<DateTime> Starts(FeedEvent ev, DateTimeOffset from, DateTimeOffset to, ParseBudget budget)
    {
        if (ev.Rule is null || !ev.Rule.TryGetValue("FREQ", out var freq)) { yield return ev.Start; yield break; }
        var rule = ev.Rule;
        var interval = rule.TryGetValue("INTERVAL", out var iv) && int.TryParse(iv, out var n) ? Math.Clamp(n, 1, 1000) : 1;
        int? count = rule.TryGetValue("COUNT", out var cv) && int.TryParse(cv, out var c) ? Math.Clamp(c, 1, 100_000) : null;
        DateTime? until = rule.TryGetValue("UNTIL", out var uv) ? TryUntil(uv, ev.Zone) : null;
        var days = rule.TryGetValue("BYDAY", out var bd) ? ByDay(bd) : [];
        var monthDays = rule.TryGetValue("BYMONTHDAY", out var bm) ? bm.Split(',').Select(x => int.TryParse(x, out var d) ? d : 0).Where(d => d is >= -31 and <= 31 and not 0).ToList() : [];
        var months = rule.TryGetValue("BYMONTH", out var bmo) ? bmo.Split(',').Select(x => int.TryParse(x, out var d) ? d : 0).Where(d => d is >= 1 and <= 12).ToList() : [];
        var tod = ev.Start.TimeOfDay;
        var windowStart = TimeZoneInfo.ConvertTime(from, ev.Zone).DateTime.Date;
        var windowEnd = TimeZoneInfo.ConvertTime(to, ev.Zone).DateTime;
        var first = ev.Start.Date;

        // where to begin: a rule without COUNT can be jumped to the window (kept aligned to its interval), one with COUNT must be counted from the start
        long k0 = 0;
        if (count is null && windowStart > first)
        {
            var span = windowStart - first;
            k0 = freq switch
            {
                "DAILY" => (long)span.TotalDays / interval,
                "WEEKLY" => (long)span.TotalDays / 7 / interval,
                "MONTHLY" => ((windowStart.Year - first.Year) * 12L + windowStart.Month - first.Month) / interval,
                "YEARLY" => (windowStart.Year - first.Year) / (long)interval,
                _ => 0,
            };
            k0 = Math.Max(0, k0 - 1);
        }

        var produced = 0; var iterations = 0;
        for (var k = k0; ; k++)
        {
            budget.Spend();
            if (++iterations > (count is null ? MaxIterations : MaxCountedIterations)) yield break;       // a rule counted from long ago is cut off, not followed for ever
            if (PeriodStart(freq, first, k, interval) is not { } periodStart || periodStart > windowEnd) yield break;       // the period starts after the window: nothing more, candidate or not
            var candidates = Candidates(freq, first, k, interval, days, monthDays, months);
            if (candidates is null) yield break;                        // beyond the calendar: nothing more
            budget.Spend(candidates.Count * (freq is "MONTHLY" or "YEARLY" ? 4 : 1));      // the rules that build whole months cost more per candidate
            foreach (var day in candidates)
            {
                if (day < first) continue;
                var start = day + tod;
                if (until is { } u && start > u) yield break;
                if (start > windowEnd) yield break;
                produced++;
                if (count is { } cnt && produced > cnt) yield break;
                yield return start;
            }
        }
    }

    /// <summary>The first day of the period k of a rule (null beyond the calendar).</summary>
    private static DateTime? PeriodStart(string freq, DateTime first, long k, int interval)
    {
        try
        {
            return freq switch
            {
                "DAILY" => first.AddDays(k * interval),
                "WEEKLY" => first.AddDays(-(((int)first.DayOfWeek + 6) % 7)).AddDays(k * interval * 7),
                "MONTHLY" => new DateTime(first.Year, first.Month, 1).AddMonths((int)(k * interval)),
                "YEARLY" => new DateTime(first.Year + (int)(k * interval), 1, 1),
                _ => null,
            };
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static List<DateTime>? Candidates(string freq, DateTime first, long k, int interval, List<(int Ordinal, DayOfWeek Dow)> days, List<int> monthDays, List<int> months)
    {
        try
        {
            switch (freq)
            {
                case "DAILY":
                {
                    var d = first.AddDays(k * interval);
                    return Limited(d, days, monthDays, months) ? [d] : [];
                }
                case "WEEKLY":
                {
                    var monday = first.AddDays(-(((int)first.DayOfWeek + 6) % 7)).AddDays(k * interval * 7);
                    var set = days.Count > 0 ? days.Select(d => d.Dow).Distinct().OrderBy(d => ((int)d + 6) % 7).ToList() : [first.DayOfWeek];
                    return set.Select(d => monday.AddDays(((int)d + 6) % 7)).Where(d => months.Count == 0 || months.Contains(d.Month)).ToList();
                }
                case "MONTHLY": { var m = first.AddMonths((int)(k * interval)); return months.Count > 0 && !months.Contains(m.Month) ? [] : MonthCandidates(m.Year, m.Month, first.Day, days, monthDays).ToList(); }
                case "YEARLY":
                {
                    var y = first.Year + (int)(k * interval);
                    var ms = months.Count > 0 ? months : [first.Month];
                    return ms.SelectMany(mo => MonthCandidates(y, mo, first.Day, days, monthDays)).OrderBy(d => d).ToList();
                }
                default: return null;
            }
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>Whether a day passes the limiting parts of a DAILY rule (BYMONTH, BYMONTHDAY, BYDAY; RFC 5545 3.3.10).</summary>
    private static bool Limited(DateTime d, List<(int Ordinal, DayOfWeek Dow)> days, List<int> monthDays, List<int> months)
    {
        if (months.Count > 0 && !months.Contains(d.Month)) return false;
        if (days.Count > 0 && !days.Any(x => x.Dow == d.DayOfWeek)) return false;
        var dim = DateTime.DaysInMonth(d.Year, d.Month);
        return monthDays.Count == 0 || monthDays.Any(x => (x > 0 ? x : dim + x + 1) == d.Day);
    }

    private static DateTime? TryUntil(string v, TimeZoneInfo zone)
    {
        try
        {
            if (v.Length == 8) return DateTime.ParseExact(v, "yyyyMMdd", CultureInfo.InvariantCulture).AddDays(1).AddTicks(-1);
            var t = DateTime.ParseExact(v.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture);
            return v.EndsWith('Z') ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(t, DateTimeKind.Utc), zone) : t;
        }
        catch (FormatException) { return null; }
    }

    private static List<(int Ordinal, DayOfWeek Dow)> ByDay(string v)
    {
        var map = new Dictionary<string, DayOfWeek> { ["MO"] = DayOfWeek.Monday, ["TU"] = DayOfWeek.Tuesday, ["WE"] = DayOfWeek.Wednesday, ["TH"] = DayOfWeek.Thursday, ["FR"] = DayOfWeek.Friday, ["SA"] = DayOfWeek.Saturday, ["SU"] = DayOfWeek.Sunday };
        var list = new List<(int, DayOfWeek)>();
        foreach (var part in v.Split(',').Take(14))
        {
            if (part.Length < 2 || !map.TryGetValue(part[^2..], out var dow)) continue;
            var ord = part.Length > 2 && int.TryParse(part[..^2], out var o) ? o : 0;
            list.Add((ord, dow));
        }
        return list;
    }

    private static IEnumerable<DateTime> MonthCandidates(int year, int month, int defaultDay, List<(int Ordinal, DayOfWeek Dow)> days, List<int> monthDays)
    {
        if (year is < 1 or > 9998) yield break;
        var dim = DateTime.DaysInMonth(year, month);
        var byDay = new SortedSet<DateTime>();
        foreach (var (ord, dow) in days)
        {
            var all = Enumerable.Range(1, dim).Select(d => new DateTime(year, month, d)).Where(d => d.DayOfWeek == dow).ToList();
            if (ord == 0) foreach (var d in all) byDay.Add(d);
            else if (ord > 0 && ord <= all.Count) byDay.Add(all[ord - 1]);
            else if (ord < 0 && -ord <= all.Count) byDay.Add(all[^(-ord)]);
        }
        var byMonthDay = new SortedSet<DateTime>();
        foreach (var d in monthDays) { var day = d > 0 ? d : dim + d + 1; if (day >= 1 && day <= dim) byMonthDay.Add(new DateTime(year, month, day)); }
        IEnumerable<DateTime> found;
        if (days.Count > 0 && monthDays.Count > 0) found = byDay.Intersect(byMonthDay).OrderBy(d => d);        // both given: the days that fit both
        else if (days.Count > 0) found = byDay;
        else if (monthDays.Count > 0) found = byMonthDay;
        else found = defaultDay <= dim ? [new DateTime(year, month, defaultDay)] : [];
        foreach (var d in found) yield return d;
    }

    // ---------- birthdays ----------

    /// <summary>The birthdays that fall into the window: one all-day entry per year, 29 February on 28 February in years without it. With a birth year the age is part of the title.</summary>
    public static List<Occurrence> BirthdayOccurrences(string name, int month, int day, int? year, DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone)
    {
        var result = new List<Occurrence>();
        var fromDate = TimeZoneInfo.ConvertTime(from, zone).Date; var toDate = TimeZoneInfo.ConvertTime(to, zone).Date;
        for (var y = fromDate.Year; y <= toDate.Year; y++)
        {
            var d = month == 2 && day == 29 && !DateTime.IsLeapYear(y) ? 28 : day;
            if (d > DateTime.DaysInMonth(y, month)) continue;
            var date = new DateTime(y, month, d);
            if (date < fromDate || date >= toDate) continue;
            var title = IcsText.Clean(name, MaxTitle) + (year is { } by && y > by ? $" ({y - by})" : "");
            var a = ToInstant(date, zone);
            result.Add(new($"birthday:{y}", title, a, ToInstant(date.AddDays(1), zone), true));
        }
        return result;
    }
}

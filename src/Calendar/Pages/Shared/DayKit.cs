using System.Globalization;
using System.Net;
using System.Text;
using Base.Ui;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Planner;

namespace Calendar.Pages;

// What the Day and Week pages share: local days in the person's plan zone, the words of a date, and how an entry becomes a block of the time rail. Pure code, no database (PAGE-02: a page loads, then renders).

/// <summary>Local days. A day is a calendar date in the zone of the person's plan settings (ARCHITECTURE.md 1.4); the instants of its start and end are the database's.</summary>
internal static class Days
{
    public static TimeZoneInfo Zone(string id) => GoogleWriter.Zone(id);

    public static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>A day of the address (<c>2026-12-07</c>); null for anything else and for a year outside 2001 to 2099 (the services take 2000 to 2100).</summary>
    public static DateOnly? Parse(string? text) =>
        DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 2001 and <= 2099 ? d : null;

    public static DateOnly Today(TimeProvider clock, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), zone).DateTime);

    public static DateOnly Monday(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

    /// <summary>1 Monday to 7 Sunday, as <see cref="DayHead"/> wants it.</summary>
    public static int Weekday(DateOnly day) => day.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)day.DayOfWeek;

    public static DateTimeOffset Start(DateOnly day, TimeZoneInfo zone) => DayPlanner.ToInstant(day, TimeOnly.MinValue, zone);

    /// <summary>The minute of the day to mark as now, when <paramref name="day"/> is today; else null.</summary>
    public static int? Now(DateOnly day, DateOnly today, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (day != today) return null;
        var local = TimeZoneInfo.ConvertTime(now, zone);
        return local.Hour * 60 + local.Minute;
    }
}

/// <summary>The words of a date in the language of the page (the texts of <c>date.*</c> and the base's <c>fmt.*</c>).</summary>
internal static class DateWords
{
    public static string Plain(TextSet set, string key) => WebUtility.HtmlDecode(Encoding.UTF8.GetString(set.Get(key)));

    /// <summary>The key of a text with a number: <c>.one</c> for exactly one, else <c>.other</c> (base's plural forms).</summary>
    public static string Form(string key, int n) => key + (n == 1 ? ".one" : ".other");

    /// <summary>A text with its places filled in, as plain words (the page's heading and the title of the tab are encoded by the base).</summary>
    public static string Say(TextSet set, string key, params (string Name, string Value)[] values)
    {
        var text = Plain(set, key);
        foreach (var (name, value) in values) text = text.Replace("{" + name + "}", value, StringComparison.Ordinal);
        return text;
    }

    /// <summary>"Montag, 7. Dezember" / "Monday, December 7".</summary>
    public static string Long(TextSet set, DateOnly d) =>
        Say(set, "date.long", ("wd", Plain(set, "date.wd." + Days.Weekday(d))), ("d", d.Day.ToString(CultureInfo.InvariantCulture)), ("month", Plain(set, "date.month." + d.Month)));

    /// <summary>"7. Dez." / "Dec 7".</summary>
    public static string Short(TextSet set, DateOnly d) =>
        Say(set, "date.short", ("d", d.Day.ToString(CultureInfo.InvariantCulture)), ("mon", Plain(set, "fmt.month." + d.Month)));

    /// <summary>"Mo. 7. Dez." / "Mon Dec 7": the weekday and the short date, for a line that names a day among others.</summary>
    public static string WeekdayShort(TextSet set, DateOnly d) => Plain(set, "fmt.weekday." + Days.Weekday(d)) + " " + Short(set, d);

    public static int WeekNumber(DateOnly monday) => ISOWeek.GetWeekOfYear(monday.ToDateTime(TimeOnly.MinValue));
}

/// <summary>An entry placed on one local day: minutes after local midnight and how long, clipped to the day.</summary>
internal readonly record struct Placed(EntryDto Entry, int Start, int Minutes);

/// <summary>How an entry becomes a block: its colour, its words and its place on the rail of a day.</summary>
internal static class Rail
{
    public static bool IsBlock(EntryDto e) => e.Origin is "routine" or "task";

    public static int Cat(EntryDto e) => Calendar.Views.CalendarColours.OfEntry(e);

    public static int? Edge(EntryDto e) => Calendar.Views.CalendarColours.Edge(e);

    /// <summary>The title of an entry; a busy time of the family has none.</summary>
    public static string Plain(TextSet set, EntryDto e) => string.IsNullOrEmpty(e.Title) ? DateWords.Plain(set, "entry.busy.short") : e.Title;

    /// <summary>The words on the sheet: the title (a busy time of the family has none), marked when a block is done or skipped.</summary>
    public static string Title(TextSet set, EntryDto e)
    {
        var title = Plain(set, e);
        if (!IsBlock(e)) return title;
        return e.State switch
        {
            "done" => DateWords.Say(set, "block.title_done", ("title", title)),
            "skipped" => DateWords.Say(set, "block.title_skipped", ("title", title)),
            _ => title,
        };
    }

    /// <summary>The entries of one local day, timed ones only, in time order. An entry that began before the day (or ends after it) is cut to the day.</summary>
    public static List<Placed> Timed(IReadOnlyList<EntryDto> entries, DateOnly day, TimeZoneInfo zone)
    {
        var from = Days.Start(day, zone);
        var to = Days.Start(day.AddDays(1), zone);
        var list = new List<Placed>();
        foreach (var e in entries)
        {
            if (e.AllDay || e.State == "cancelled" || e.Start >= to || e.End <= from) continue;
            var start = e.Start < from ? 0 : Minute(e.Start, zone);
            var end = e.End > to ? 24 * 60 : Math.Max(start + 1, Minute(e.End, zone));
            list.Add(new Placed(e, start, end - start));
        }
        list.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.Minutes.CompareTo(a.Minutes));
        return list;
    }

    /// <summary>The all-day entries of one local day (a fixed date, a birthday, a day-long date of Google).</summary>
    public static List<EntryDto> AllDay(IReadOnlyList<EntryDto> entries, DateOnly day, TimeZoneInfo zone)
    {
        var from = Days.Start(day, zone);
        var to = Days.Start(day.AddDays(1), zone);
        var list = new List<EntryDto>();
        foreach (var e in entries) if (e.AllDay && e.State != "cancelled" && e.Start < to && e.End > from) list.Add(e);
        return list;
    }

    /// <summary>The first and the last local day of an entry (an end at midnight belongs to the day before).</summary>
    public static (DateOnly First, DateOnly Last) DayRange(EntryDto e, TimeZoneInfo zone) =>
        (EntryForm.LocalDay(e.Start, zone), EntryForm.LocalDay(e.End > e.Start ? e.End.AddTicks(-1) : e.Start, zone));

    /// <summary>The key of an entry over several days: the same on each of its days (an occurrence of a repeat has its own first day).</summary>
    public static string SpanKey(EntryDto e, DateOnly first) => e.Id.ToString("N") + "-" + Days.Iso(first);

    private static int Minute(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return local.Hour * 60 + local.Minute;
    }

    public static string Href(EntryDto e, string? from = null) => FromView.Add("/entries/" + e.Id.ToString("D") + (e.OccurrenceDate is { } on ? "?on=" + on.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) : ""), from);          // an occurrence of a repeat names its date

    /// <summary>
    /// The block of the grid for a placed entry. One the person may open links to its page; what the family shares is busy time (striped). A block of a routine or task carries the spark of the planner and its state (done, skipped);
    /// after the time stands what it is, or the place of a date.
    /// </summary>
    public static TimeBlock Block(TextSet set, Placed p, string? from = null, IReadOnlyDictionary<(Guid, DateOnly?), EntryDto>? clashes = null)
    {
        var e = p.Entry;
        var state = !e.Mine ? BlockState.Busy : e.State switch { "done" => BlockState.Done, "skipped" => BlockState.Skipped, _ => BlockState.Normal };
        var sub = !e.Mine ? string.IsNullOrEmpty(e.Title) ? null : DateWords.Plain(set, "entry.busy.short")
            : IsBlock(e) ? DateWords.Plain(set, e.Origin == "task" ? "cal.todo" : "cal.routine")
            : string.IsNullOrEmpty(e.Location) ? null : e.Location;
        return new TimeBlock(Plain(set, e), p.Start, p.Minutes, Cat(e), e.Mine ? Href(e, from) : null, state, IsBlock(e) ? Ic.Spark : null, sub) {
            Dialog = true, Edge = Edge(e), Alert = clashes is not null && clashes.TryGetValue((e.Id, e.OccurrenceDate), out var other) ? new BlockAlert("block.on_top", ("other", Plain(set, other))) : null,
        };
    }

    /// <summary>How far before the person's day the rail still begins for an early entry; what is earlier belongs to the night (<see cref="Night"/>).</summary>
    private const int EarlyHours = 2;

    /// <summary>
    /// The window of the rail in whole hours: it opens at the person's day (as at Google), a little earlier when an entry starts up to two hours before it, and is widened at its end to hold every block. A night shift does not
    /// open it at midnight: its part before the window is said above the hours.
    /// </summary>
    public static (int From, int To) Window(string dayStart, string dayEnd, IEnumerable<Placed> placed)
    {
        var from = TimeOnly.TryParse(dayStart, CultureInfo.InvariantCulture, out var s) ? s.Hour : 7;
        var to = TimeOnly.TryParse(dayEnd, CultureInfo.InvariantCulture, out var e) ? e.Hour + (e.Minute > 0 ? 1 : 0) : 21;
        var day = from;
        foreach (var p in placed)
        {
            if (p.Start / 60 is var hour && hour < from && hour >= day - EarlyHours && p.Start > 0) from = hour;
            to = Math.Max(to, (p.Start + p.Minutes + 59) / 60);
        }
        return (Math.Clamp(from, 0, 23), Math.Clamp(to, from + 1, 24));
    }

    /// <summary>Whether a block lies wholly before the window of the rail, so no hour of it is drawn.</summary>
    public static bool Night(Placed p, int from) => p.Start + p.Minutes <= from * 60;

    /// <summary>The words of such a block above the hours: "Night drive until 06:00" when it began the day before, else "03:00 Taxi".</summary>
    public static string NightText(TextSet set, Placed p) => p.Start == 0
        ? DateWords.Say(set, "entry.night_until", ("title", Plain(set, p.Entry)), ("time", TimeGrid.Clock(p.Minutes)))
        : DateWords.Say(set, "entry.night_at", ("title", Plain(set, p.Entry)), ("time", TimeGrid.Clock(p.Start)));
}

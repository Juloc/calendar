using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Entries;
using Calendar.Services;
using Calendar.TodoLine;
using Calendar.Views;

namespace Calendar.Pages;

/// <summary>
/// The list of the overview view, one stretch of days after the other: the page draws the first stretch, base's <see cref="Pager"/> loads the next one by itself when the end comes near (<see cref="SchedulePart"/>); without script its link
/// leads on as a page. A stretch with nothing on it ends the loading by itself and keeps the plain link, so an empty calendar is not asked for year after year.
/// </summary>
public static class Schedule
{
    public const string PartRoute = "/schedule/rows";

    public const string ListId = "schedule", PaneListId = "schedule-pane";

    /// <summary>What the list beside the chosen entry does otherwise: an own entry leads to <see cref="Href"/> (no dialog), its time and place stand apart, and the chosen one is marked.</summary>
    public sealed record Pane(Func<EntryDto, string> Href, Guid? Chosen, DateOnly? On);

    /// <summary>The list of one stretch: its days (without the entries that are bands) and its bands (base's <c>Agenda.Runs</c>).</summary>
    public sealed record Stretch(List<AgendaDay> Days, List<AgendaRun> Runs)
    {
        public bool IsEmpty => Days.Count == 0 && Runs.Count == 0;
    }

    /// <summary>Whether an entry is a band of the list, as it is a bar of the month: all day or from 24 hours on, over two days at least.</summary>
    public static bool IsRun(EntryDto e, TimeZoneInfo zone) =>
        e.State != "cancelled" && (e.AllDay || e.End - e.Start >= TimeSpan.FromHours(24)) && Rail.DayRange(e, zone) is var (first, last) && last > first;

    /// <summary>The bands of the entries that reach into <paramref name="from"/> and the <paramref name="count"/> days after it, and the days with what else there is. Today keeps a row of its own while a band runs on it.</summary>
    public static Stretch Read(TextSet set, IReadOnlyList<EntryDto> entries, IReadOnlyList<TodoDue> todo, DateOnly from, int count, DateOnly today, TimeZoneInfo zone, string back, Func<DateOnly, string> dayHref, Pane? pane = null)
    {
        var to = from.AddDays(count);
        var runs = new List<AgendaRun>();
        var rest = new List<EntryDto>(entries.Count);
        foreach (var e in entries)
        {
            if (!IsRun(e, zone)) { rest.Add(e); continue; }
            var (first, last) = Rail.DayRange(e, zone);
            if (first >= to || last < from) continue;
            var block = Rail.Block(set, new Placed(e, 0, 0), back);
            var when = first <= today ? DateWords.Say(set, "schedule.until", ("day", DateWords.Short(set, last)))
                : DateWords.Say(set, "schedule.from_to", ("from", DateWords.Short(set, first)), ("to", DateWords.Short(set, last)));
            runs.Add(new AgendaRun(Rail.SpanKey(e, first), block.Title, when, block.Cat, first, last, pane is null ? block.Href : e.Mine ? pane.Href(e) : null)
            {
                Dialog = pane is null && block.Dialog, Edge = block.Edge, Selected = pane is not null && e.Mine && pane.Chosen == e.Id && pane.On == e.OccurrenceDate,
            });
        }
        var days = Days(set, rest, todo, from, count, zone, back, dayHref, pane);
        if (today >= from && today < to && !days.Any(d => d.Day == today) && runs.Any(r => r.From <= today && r.To >= today))
        {
            days.Add(new AgendaDay(today, [], dayHref(today)));
            days.Sort(static (a, b) => a.Day.CompareTo(b.Day));
        }
        return new Stretch(days, runs);
    }

    /// <summary>The list's part of <see cref="Read"/>; <paramref name="id"/> is what the pager adds the next pieces to.</summary>
    public static Agenda List(Stretch stretch, DateOnly from, int count, DateOnly today, string id, bool narrow, DateOnly? after = null, IReadOnlyDictionary<string, int>? lanes = null) =>
        new("schedule.label", today, stretch.Days) { Runs = stretch.Runs, RunsFrom = from, RunsTo = from.AddDays(count - 1), Id = id, Narrow = narrow, After = after, Lanes = lanes };

    /// <summary>The lanes of the bands that go on after <paramref name="to"/> (the first day that is not shown), for the address of the next piece; it holds keys and numbers only.</summary>
    public static string LanesParam(IReadOnlyList<AgendaRun> runs, IReadOnlyDictionary<string, int>? before, DateOnly to)
    {
        var lanes = Agenda.LanesOf(runs, before);
        var text = string.Join(",", runs.Where(r => r.To >= to).Take(MaxLanes).Select(r => r.Key + ":" + lanes[r.Key].ToString(CultureInfo.InvariantCulture)));
        return text.Length == 0 ? "" : "&lanes=" + Uri.EscapeDataString(text);
    }

    private const int MaxLanes = 12;

    /// <summary>The lanes of an address; what is not a key and a number is left out.</summary>
    public static Dictionary<string, int> ParseLanes(string? text)
    {
        var lanes = new Dictionary<string, int>(StringComparer.Ordinal);
        if (text is null || text.Length > 1000) return lanes;
        foreach (var part in text.Split(',').Take(MaxLanes))
        {
            var colon = part.LastIndexOf(':');
            if (colon > 0 && int.TryParse(part.AsSpan(colon + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var lane) && lane is >= -1 and <= 1) lanes[part[..colon]] = lane;
        }
        return lanes;
    }

    public static List<AgendaDay> Days(TextSet set, IReadOnlyList<EntryDto> entries, IReadOnlyList<TodoDue> todo, DateOnly from, int count, TimeZoneInfo zone, string back, Func<DateOnly, string> dayHref, Pane? pane = null)
    {
        var days = new List<AgendaDay>();
        foreach (var d in ScheduleDays.Group(entries, from, count, zone, todo))
        {
            var rows = new List<AgendaEntry>();
            foreach (var due in d.Todo ?? [])
                rows.Add(new AgendaEntry("☐ " + due.Title, due.Time is { } t ? ScheduleDays.Clock(t.Hour * 60 + t.Minute) + " · " + DateWords.Plain(set, "cal.todo") : DateWords.Plain(set, "cal.todo"), 9, due.Href));
            foreach (var item in d.Items)
            {
                var block = Rail.Block(set, new Placed(item.Entry, item.Start, item.AllDay ? 0 : (int)(item.Entry.End - item.Entry.Start).TotalMinutes), back);
                var when = item.AllDay ? DateWords.Plain(set, "day.all_day") : EntryForm.Clock(item.Entry.Start, zone) + "–" + EntryForm.Clock(item.Entry.End, zone);
                rows.Add(pane is null
                    ? new AgendaEntry(block.Title, block.Sub is null ? when : when + " · " + block.Sub, block.Cat, block.Href, block.Mark, block.State) { Dialog = block.Dialog, Edge = block.Edge }
                    : new AgendaEntry(block.Title, when, block.Cat, item.Entry.Mine ? pane.Href(item.Entry) : null, block.Mark, block.State)
                    {
                        Edge = block.Edge, Place = block.Sub, Selected = item.Entry.Mine && pane.Chosen == item.Entry.Id && pane.On == item.Entry.OccurrenceDate,
                    });
            }
            days.Add(new AgendaDay(d.Day, rows, dayHref(d.Day)));
        }
        return days;
    }

    public static string Address(DateOnly from, bool family) => PartRoute + "?date=" + Pages.Days.Iso(from) + (family ? "&family=1" : "");

    /// <summary>The same for the list beside the chosen entry: it carries the day of the page and what is chosen, so the next rows lead and mark like the first.</summary>
    public static string PaneAddress(DateOnly from, bool family, DateOnly shown, Guid? chosen, DateOnly? on) =>
        Address(from, family) + "&pane=" + Pages.Days.Iso(shown) + (chosen is { } id ? "&sel=" + id.ToString("D") + (on is { } d ? "&on=" + Pages.Days.Iso(d) : "") : "");

    /// <summary>The first day after the month of <paramref name="day"/>: the list ends its stretches there, so a month is named once.</summary>
    public static DateOnly NextMonth(DateOnly day) => new DateOnly(day.Year, day.Month, 1).AddMonths(1);

    /// <summary>The entries the views draw: the person's own that are not hidden and the family's, without done and skipped blocks when the person chose so.</summary>
    public static IReadOnlyList<EntryDto> Drawn(EntriesView view, ViewSettings choices)
    {
        IReadOnlyList<EntryDto> entries = [.. view.Mine.Where(e => !e.Hidden), .. view.Family];
        return choices.Done ? entries : [.. entries.Where(e => !(e.Mine && Rail.IsBlock(e) && e.State is "done" or "skipped"))];
    }
}

/// <summary>The next stretch of the overview, as the pager asks for it: the new days and the pager after them, in one wrapper (base's <c>Pager.js</c> takes the wrapper's children). Read as the person, like the page.</summary>
// BUDGET (PERF-02): as the calendar page's own read of a range (the setup in one trip, the entries in one; the entries read marks the Google connection as in use through the store's connection).
[Part(Schedule.PartRoute, "entries.read")]
[Budget(Calls = 2, Trips = 10)]
public sealed class SchedulePart(ReadViewSetup readSetup, ReadEntries readEntries, TextCatalog texts, TimeProvider clock) : Part
{
    private IComponent _rows = new El(Tag.Ul);

    public override async ValueTask Load(PageContext c)
    {
        var set = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        var setup = await c.Run(readSetup, new None());
        if (!setup.Ok) { c.Fail(setup.Error!); return; }
        var zone = Days.Zone(setup.Value.Plan.Zone);
        var today = Days.Today(clock, zone);
        var from = Days.Parse(c.Query("date")) ?? today;
        var asked = c.QueryFlag("family") == true;
        var family = asked || setup.Value.View.Family;
        var to = Schedule.NextMonth(from);
        var view = await c.Run(readEntries, new EntryRange(Days.Start(from, zone).ToString("o"), Days.Start(to, zone).ToString("o"), family ? "family" : null) { Todo = new TodoSpan(from, to) });
        if (!view.Ok) { c.Fail(view.Error!); return; }
        // pane: the list beside the chosen entry
        var shown = Days.Parse(c.Query("pane"));
        var (chosen, on) = (c.QueryGuid("sel"), Days.Parse(c.Query("on")));
        var pane = shown is { } page ? new Schedule.Pane(e => CalendarViews.Url(CalView.Agenda, page, asked, chosen: e.Id, on: e.OccurrenceDate), chosen, on) : null;
        var count = to.DayNumber - from.DayNumber;
        var stretch = Schedule.Read(set, Schedule.Drawn(view.Value, setup.Value.View), view.Value.Todo, from, count, today, zone, CalendarViews.Url(CalView.Agenda, from, asked),
            d => CalendarViews.Url(CalView.Day, d, asked), pane);
        var lanes = Schedule.ParseLanes(c.Query("lanes"));
        var next = to.Year <= 2099 ? CalendarViews.Url(CalView.Agenda, to, asked) : null;
        var parts = new List<IComponent>(2);
        // the rows go into the card that stands (no second card, no month named twice)
        // the id is the list's that stands: the list beside the chosen entry has its own
        var id = pane is null ? Schedule.ListId : Schedule.PaneListId;
        if (!stretch.IsEmpty) parts.Add(Schedule.List(stretch, from, count, today, id, pane is not null, from.AddDays(-1), lanes));
        var carried = Schedule.LanesParam(stretch.Runs, lanes, to);
        parts.Add(new Pager(next) { Into = stretch.IsEmpty ? null : id, Part = stretch.IsEmpty ? null : (shown is { } at ? Schedule.PaneAddress(to, asked, at, chosen, on) : Schedule.Address(to, asked)) + carried,
            Keep = shown is not null, Back = shown is { } day ? "agenda:" + Days.Iso(day) + (asked ? ":family" : "") : null });
        _rows = new El(Tag.Ul, [.. parts]);
    }

    public override IComponent Define() => _rows;
}

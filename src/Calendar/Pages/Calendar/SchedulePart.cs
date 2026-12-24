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
internal static class Schedule
{
    public const string ListId = "sched-list", PartRoute = "/schedule/rows";

    public static List<AgendaDay> Days(TextSet set, IReadOnlyList<EntryDto> entries, IReadOnlyList<TodoDue> todo, DateOnly from, int count, TimeZoneInfo zone, string back, Func<DateOnly, string> dayHref)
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
                rows.Add(new AgendaEntry(block.Title, block.Sub is null ? when : when + " · " + block.Sub, block.Cat, block.Href, block.Mark, block.State) { Dialog = block.Dialog });
            }
            days.Add(new AgendaDay(d.Day, rows, dayHref(d.Day)));
        }
        return days;
    }

    /// <param name="last">The last day shown so far: a next stretch that goes on in its month does not name the month again.</param>
    public static string Address(DateOnly from, bool family, DateOnly last) => PartRoute + "?date=" + Pages.Days.Iso(from) + (family ? "&family=1" : "") + "&last=" + Pages.Days.Iso(last);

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
        var to = from.AddDays(CalendarViews.Step);
        var view = await c.Run(readEntries, new EntryRange(Days.Start(from, zone).ToString("o"), Days.Start(to, zone).ToString("o"), family ? "family" : null) { Todo = new TodoSpan(from, to) });
        if (!view.Ok) { c.Fail(view.Error!); return; }
        var days = Schedule.Days(set, Schedule.Drawn(view.Value, setup.Value.View), view.Value.Todo, from, CalendarViews.Step, zone, CalendarViews.Url(CalView.Agenda, from, asked),
            d => CalendarViews.Url(CalView.Day, d, asked));
        var next = to.Year <= 2099 ? CalendarViews.Url(CalView.Agenda, to, asked) : null;
        var parts = new List<IComponent>(2);
        // base's Agenda draws a card with its month's name: the app's stylesheet joins it to the one before and leaves the name out in the same month
        if (days.Count > 0)
        {
            var same = Days.Parse(c.Query("last")) is { } last && (last.Year, last.Month) == (days[0].Day.Year, days[0].Day.Month);
            parts.Add(new El(Tag.Div, new Agenda("schedule.label", today, days)).Class(same ? "sched-on sched-same" : "sched-on"));
        }
        parts.Add(new Pager(next) { Part = days.Count > 0 ? Schedule.Address(to, asked, days[^1].Day) : null, Into = Schedule.ListId });
        _rows = new El(Tag.Ul, [.. parts]);
    }

    public override IComponent Define() => _rows;
}

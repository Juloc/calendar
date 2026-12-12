using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Components;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;
using Calendar.TodoLine;

namespace Calendar.Pages;

/// <summary>
/// The schedule, the app's start page (the approved mockup of 2026-12-11, after the agenda of Google Calendar): the days from today onward, each day a row with its weekday and date number and its entries as coloured chips ("Title · 9:00", the all-day
/// ones first; To-Do's open items with this due day stand before them as neutral "☐ Title" chips that lead to the item in To-Do), a light line for each new week, days without entries left out. "Load more" is a plain link (<c>?from=</c>, <c>?n=</c>), so it works without script (PAGE-01). It reads through the same service as the day and the week, so what
/// those show is here too. The person is the caller (DATA-03).
/// </summary>
// BUDGET (PERF-02): two reads (the person's day window, the entries of the days shown); the entries read marks the Google connection as in use through the store's connection, so the page declares what it asks for (the same reason as the Day page).
[Page("/", "entries.read")]
[Budget(Calls = 2, Trips = 6)]
public sealed class SchedulePage(ReadPlanSettings readSettings, ReadEntries readEntries, TextCatalog texts, TimeProvider clock) : Page
{
    /// <summary>The days a first look holds, and the step of "load more" up to <see cref="MaxDays"/> (the entries service reads at most 42 days).</summary>
    private const int Step = 14, MaxDays = 42;

    private TextSet _texts = TextSet.Empty;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private DateOnly _today, _from;
    private int _days = Step;
    private bool _canAdd, _family, _noFamily;
    private Func<string, bool> _allows = static _ => false;
    private List<ScheduleDay> _shown = [];

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canAdd = c.Allows("entries.write");
        _allows = c.Allows;
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _zone = Days.Zone(settings.Value.Zone);
        _today = Days.Today(clock, _zone);
        // "day" is what the pages that lead back here (an entry saved for a day) give; it is the same as "from"
        _from = Days.Parse(c.Query("from")) ?? Days.Parse(c.Query("day")) ?? _today;
        if (int.TryParse(c.Query("n"), NumberStyles.None, CultureInfo.InvariantCulture, out var n)) _days = Math.Clamp(n / Step * Step, Step, MaxDays);

        _family = c.QueryFlag("family") == true;
        var view = await c.Run(readEntries, new EntryRange(Days.Start(_from, _zone).ToString("o"), Days.Start(_from.AddDays(_days), _zone).ToString("o"), _family ? "family" : null) { Todo = new TodoSpan(_from, _from.AddDays(_days)) });
        if (!view.Ok) { c.Fail(view.Error!); return; }
        _noFamily = _family && view.Value.Family.Count == 0;
        _shown = ScheduleDays.Group([.. view.Value.Mine, .. view.Value.Family], _from, _days, _zone, view.Value.Todo);
    }

    private string From => "/?day=" + Days.Iso(_from) + ViewKit.FamilyQuery(_family, false);

    private string Address(DateOnly from, int days, bool? family = null) => "/?from=" + Days.Iso(from) + (days > Step ? "&n=" + days.ToString(CultureInfo.InvariantCulture) : "") + ViewKit.FamilyQuery(family ?? _family, false);

    public override void Define(PageBody page)
    {
        page.TitleOf(DateWords.Plain(_texts, "nav.schedule"));
        page.TopBarSlot(new MenuDrawer(_allows, "/"));
        if (_from != _today) page.Action(new LinkButton("/" + ViewKit.FamilyQuery(_family, true), "day.today", ButtonKind.Outline));
        ViewKit.AddFamily(page, Address(_from, _days, !_family), _family, _noFamily);
        if (_from > _today) page.Add(new Muted(new El(Tag.A, new T("schedule.earlier")).Set(Attr.Href, Address(_from.AddDays(-Step), Step))));

        var rows = new List<ScheduleRow>(_shown.Count);
        DateOnly? previousMonday = null;
        foreach (var d in _shown)
        {
            var monday = Days.Monday(d.Day);
            string? line = previousMonday is { } p && p != monday ? DateWords.Short(_texts, monday) + " – " + DateWords.Short(_texts, monday.AddDays(6)) : null;
            previousMonday = monday;
            var chips = new List<ChipItem>(d.Items.Count + (d.Todo?.Count ?? 0));
            foreach (var due in d.Todo ?? []) chips.Add(ViewKit.TodoChip(due, true));         // To-Do's items stand first on their day
            foreach (var item in d.Items) chips.Add(ViewKit.Chip(_texts, item, true, From));
            rows.Add(new ScheduleRow(DateWords.Plain(_texts, "fmt.weekday." + Days.Weekday(d.Day)), d.Day.Day, d.Day == _today, "/day?day=" + Days.Iso(d.Day) + ViewKit.FamilyQuery(_family, false), line, chips));
        }
        if (rows.Count == 0) page.Add(new Muted("schedule.empty"));
        else page.Add(new ScheduleList("schedule.label", rows));

        // more days: first the same start with more days, at the end of what one read holds the next days
        var more = _days < MaxDays ? Address(_from, _days + Step) : Address(_from.AddDays(_days), Step);
        page.Add(new El(Tag.P, new El(Tag.A, new T("schedule.more")).Set(Attr.Href, more).Class("btn").Class("outline")).Class("sch-more"));
        if (_canAdd) page.Add(new AddFab(FromView.Add("/entries/new?day=" + Days.Iso(_from), From)));
    }
}

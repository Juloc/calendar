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
using Calendar.Views;

namespace Calendar.Pages;

/// <summary>
/// The calendar (the app's start page, after Google Calendar; the mockup approved on 22 Dec): one page with the views day, three days, week, month, year and overview, chosen by the address (<see cref="CalendarViews"/>), so it works without
/// script (PAGE-01). A bar holds Today, back and forward, the date (it opens the date picker, <see cref="CalendarDatePage"/>) and the view menu with "Show the family". All views are base parts: <see cref="WeekGrid"/>,
/// <see cref="MonthGrid"/>, <see cref="YearMonths"/>, <see cref="Agenda"/>. The large date of the bar is the heading one sees (as in Google; the page's name is the unseen h1), and the actions are the page's <see cref="ActionBar"/> (the dock). The person is the caller; every service reads only their
/// own rows (DATA-03). PAGE-02: everything is loaded before the first byte is written.
/// </summary>
// BUDGET (PERF-02): the person's day window and view choices (one statement), one read of the view's range (in one round; the year reads only the days), what is wrong with the sync (one statement) and for the views of days the hints and the notices of edits that Google replaced. The hints read through the planner's
// own connections and the entries read marks the Google connection as in use through the store's connection, so the page declares what it asks for, with the numbers the budget test holds.
[Page("/", "entries.read")]
[Budget(Calls = 5, Trips = 15)]
public sealed class ViewsPage(ReadViewSetup readSetup, ReadEntries readEntries, ReadYearDays readYear, ReadHints readHints, ReadNotices readNotices, ReadSyncHealth readSync, TextCatalog texts, TimeProvider clock) : Page
{
    private const int MaxNotices = 5, MaxHints = 4, MaxMonthChips = 3;
    private const string PlanForm = "plan-now";

    private TextSet _texts = TextSet.Empty;
    private PlanSettings _settings = PlanSettingsStore.Defaults;
    private ViewSettings _choices = ViewSettings.Defaults;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private CalView _view;
    private DateOnly _today, _date, _from, _to;
    private int _days = CalendarViews.Step;
    private bool _family, _nobody, _canAdd, _canPlan;
    private string _here = "/";
    private int? _now;
    private SyncHealth _sync = SyncHealth.Fine;
    private IReadOnlyList<EntryDto> _entries = [];
    private IReadOnlyList<TodoDue> _todo = [];
    private IReadOnlySet<DateOnly> _busy = new HashSet<DateOnly>();
    private IReadOnlyList<HintDto> _hints = [];
    private readonly List<(Guid Id, string Kind, string Title)> _notices = [];

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canAdd = c.Allows("entries.write");
        _canPlan = c.Allows("plans.write");
        _here = c.Here;
        var setup = await c.Run(readSetup, new None());
        if (!setup.Ok) { c.Fail(setup.Error!); return; }
        (_settings, _choices) = (setup.Value.Plan, setup.Value.View);
        _zone = Days.Zone(_settings.Zone);
        _today = Days.Today(clock, _zone);
        _view = CalendarViews.Parse(c.Query("view"));
        // "day" is what a reminder that was sent earlier carries
        _date = Days.Parse(c.Query("date")) ?? Days.Parse(c.Query("day")) ?? _today;
        _family = c.QueryFlag("family") == true;
        _days = CalendarViews.Days(c.Query("n"));
        (_from, _to) = CalendarViews.Range(_view, _date, _days);
        _now = _today >= _from && _today < _to ? Days.Now(_today, _today, clock.GetUtcNow(), _zone) : null;
        if ((await c.Run(readSync, new None())) is { Ok: true } sync) _sync = sync.Value;          // a help too: the page shows without it

        if (_view == CalView.Year)
        {
            var year = await c.Run(readYear, new YearInput(_date.Year, _settings.Zone, _family));
            if (!year.Ok) { c.Fail(year.Error!); return; }
            _busy = year.Value.Busy;
            return;
        }

        var range = new EntryRange(Days.Start(_from, _zone).ToString("o"), Days.Start(_to, _zone).ToString("o"), _family ? "family" : null) { Todo = new TodoSpan(_from, _to) };
        var view = await c.Run(readEntries, range);
        if (!view.Ok) { c.Fail(view.Error!); return; }
        _entries = [.. view.Value.Mine.Where(e => !e.Hidden), .. view.Value.Family];
        _nobody = _family && view.Value.Family.Count == 0;
        _todo = view.Value.Todo;
        if (_view is CalView.Month or CalView.Agenda) return;

        // the hints and the notices are a help: when one fails the page shows the days without it
        if (_view == CalView.Day && (await c.Run(readHints, new HintRange(Days.Iso(_date), Days.Iso(_date)))) is { Ok: true } hints) _hints = hints.Value.Warnings;
        if ((await c.Run(readNotices, new None())) is { Ok: true } notices)
            foreach (var n in notices.Value)
                if (_texts.Has("notice." + n.Kind)) _notices.Add((n.Id, n.Kind, n.Lost.ValueKind == System.Text.Json.JsonValueKind.Object && n.Lost.TryGetProperty("title", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString()! : ""));
    }

    private string Url(CalView view, DateOnly date, bool? family = null, int days = CalendarViews.Step) => CalendarViews.Url(view, date, family ?? _family, days);

    /// <summary>This view with its date: what an entry link carries as <c>from</c>, so the sheet brings the person back here.</summary>
    private string From => Url(_view, _date, days: _days);

    public override void Define(PageBody page)
    {
        page.Title("nav.calendar").HeadUnseen();
        AddActions(page);
        page.Add(Bar());
        if (_sync.Any) page.Add(SyncWords.Notice(_texts, _sync, _today, _zone, _here, _canPlan));

        foreach (var (id, kind, title) in _notices.Take(MaxNotices))
            page.Add(new Notice("warn", new Say("notice." + kind, ("title", title)),
                new El(Tag.Div, new PostButton("/notices/" + id.ToString("D") + "/seen", "notice.ok") { Mini = true, Fields = [("next", _here)] }).Class("cluster")));
        if (_notices.Count > MaxNotices) page.Add(new Muted(new Say("notice.more", ("n", (_notices.Count - MaxNotices).ToString(CultureInfo.InvariantCulture)))));
        if (_hints.Count > 0) page.Add(Hints());
        if (_nobody) page.Add(new Muted("week.family_none"));          // F29: choosing "show family" must say something when nothing comes

        switch (_view)
        {
            case CalView.Month: page.Add(new Card(null, Month())); break;
            case CalView.Year: page.Add(new YearMonths("cal.year", _date.Year, _today, _busy, d => Url(CalView.Day, d))); break;
            case CalView.Agenda: Overview(page); break;
            default: page.Add(new Card(null, Grid())); break;
        }
    }

    private void AddActions(PageBody page)
    {
        if (!_canAdd && !_canPlan) return;
        // the day a new entry starts with: today when the view shows it, else the first day of the view
        var day = _view == CalView.Day ? _date : _today >= _from && _today < _to ? _today : _from;
        var actions = new List<IComponent>();
        if (_canAdd)
        {
            actions.Add(new LinkButton(FromView.Add("/entries/quick?day=" + Days.Iso(day), From), "cal.new", ButtonKind.Primary) { IconName = Ic.Plus, Dialog = true });
            actions.Add(new LinkButton("/words?day=" + Days.Iso(day), "cal.quick", ButtonKind.Quiet) { IconName = Ic.Keyboard, Dialog = true });
        }
        if (_canPlan)
        {
            actions.Add(new Button("cal.replan", ButtonKind.Quiet) { FormId = PlanForm, IconName = Ic.Refresh });
            page.Add(new Form("/plan/now", new HiddenField("next", _here)) { Id = PlanForm, Layout = "" });
        }
        // the search on a phone: behind the ⋮ of the top bar (base's calendar bar shows its button from 900 px only, and the top bar's search icon needs a list search on the page)
        actions.Add(new LinkButton("/search", "search.title", ButtonKind.Quiet) { IconName = Ic.Search, InMenu = true });
        page.Add(new ActionBar(null, null, [.. actions]));
    }

    private IComponent Bar()
    {
        var views = new List<MenuItem>();
        foreach (var v in Enum.GetValues<CalView>()) views.Add(MenuItem.Link("cal.view." + CalendarViews.Name(v), Url(v, _date), current: v == _view));
        views.Add(MenuItem.Separator());
        views.Add(MenuItem.Link("week.family", Url(_view, _date, !_family, _days), Ic.User, current: _family));
        return new CalendarBar(Url(_view, _today), Url(_view, CalendarViews.Move(_view, _date, -1), days: _days), Url(_view, CalendarViews.Move(_view, _date, 1), days: _days),
            CalendarViews.Label(_texts, _view, _date, false), CalendarViews.Label(_texts, _view, _date, true), "/date?view=" + CalendarViews.Name(_view) + "&date=" + Days.Iso(_date) + (_family ? "&family=1" : ""),
            "cal.view." + CalendarViews.Name(_view), [.. views])
        { DateDialog = true, Trailing = new LinkButton("/search", "search.title", ButtonKind.Quiet) { IconName = Ic.Search, IconOnly = true } };
    }

    /// <summary>The hints of the day as small chips; what did not fit and what is too close lead to the routines.</summary>
    private IComponent Hints()
    {
        var chips = new List<Chip>();
        foreach (var hint in _hints.Take(MaxHints))
            chips.Add(new Chip("/plan", null, Text: HintWords.Of(_texts, hint), IconName: hint.Kind == "unplaced" ? Ic.Info : Ic.Alert, Tone: hint.Kind == "unplaced" ? null : "warn"));
        if (_hints.Count > MaxHints) chips.Add(new Chip("/plan", null, Text: DateWords.Say(_texts, "hint.more", ("n", (_hints.Count - MaxHints).ToString(CultureInfo.InvariantCulture)))));
        return new Chips("hint.title", [.. chips]) { Wrap = true };
    }

    /// <summary>Day, three days and week: the heads, the all-day row (To-Do's items first, then fixed dates, birthdays and all-day entries) and the blocks.</summary>
    private IComponent Grid()
    {
        var days = new List<DateOnly>();
        for (var d = _from; d < _to; d = d.AddDays(1)) days.Add(d);
        var placed = days.ConvertAll(d => Rail.Timed(_entries, d, _zone));
        var (from, to) = Rail.Window(_settings.DayStart, _settings.DayEnd, placed.SelectMany(p => p));
        var heads = new List<DayHead>(days.Count);
        var blocks = new List<(int Day, TimeBlock Block)>();
        var allDay = new List<IReadOnlyList<AllDayItem>>(days.Count);
        for (var i = 0; i < days.Count; i++)
        {
            heads.Add(new DayHead(Days.Weekday(days[i]), days[i].Day, days[i] == _today, Url(CalView.Day, days[i])));
            foreach (var p in placed[i]) blocks.Add((i, Rail.Block(_texts, p, From)));
            var items = new List<AllDayItem>();
            foreach (var due in _todo.Where(t => t.Day == days[i])) items.Add(new AllDayItem("☐ " + due.Title, 9, due.Href));          // no tick yet: a link to the item in To-Do
            foreach (var e in Rail.AllDay(_entries, days[i], _zone))
                items.Add(new AllDayItem(Rail.Plain(_texts, e), Rail.Cat(e), e.Mine ? Rail.Href(e, From) : null));
            allDay.Add(items);
        }
        return new WeekGrid("week.grid", heads, blocks) { FromHour = from, ToHour = to, Now = _now, AllDay = allDay };
    }

    private IComponent Month()
    {
        var shown = ScheduleDays.Group(_entries, _from, _to.DayNumber - _from.DayNumber, _zone, _todo);
        var days = new Dictionary<DateOnly, MonthDay>(shown.Count);
        foreach (var d in shown)
        {
            var chips = new List<MonthChip>();
            foreach (var due in d.Todo ?? []) chips.Add(new MonthChip("☐ " + due.Title, false, 9));
            foreach (var item in d.Items) chips.Add(new MonthChip(Rail.Plain(_texts, item.Entry), d.Day < _today, Rail.Cat(item.Entry)));
            days[d.Day] = new MonthDay(chips.Count, chips, Url(CalView.Day, d.Day));
        }
        return new MonthGrid("month.label", Period.Of(PeriodKind.Month, _date), _today, days) { MaxChips = MaxMonthChips, Add = d => Url(CalView.Day, d) };
    }

    private void Overview(PageBody page)
    {
        var days = new List<AgendaDay>();
        foreach (var d in ScheduleDays.Group(_entries, _from, _days, _zone, _todo))
        {
            var entries = new List<AgendaEntry>();
            foreach (var due in d.Todo ?? [])
                entries.Add(new AgendaEntry("☐ " + due.Title, due.Time is { } t ? ScheduleDays.Clock(t.Hour * 60 + t.Minute) + " · " + DateWords.Plain(_texts, "cal.todo") : DateWords.Plain(_texts, "cal.todo"), 9, due.Href));
            foreach (var item in d.Items)
            {
                var block = Rail.Block(_texts, new Placed(item.Entry, item.Start, item.AllDay ? 0 : (int)(item.Entry.End - item.Entry.Start).TotalMinutes), From);
                var when = item.AllDay ? DateWords.Plain(_texts, "day.all_day") : EntryForm.Clock(item.Entry.Start, _zone) + "–" + EntryForm.Clock(item.Entry.End, _zone);
                entries.Add(new AgendaEntry(block.Title, block.Sub is null ? when : when + " · " + block.Sub, block.Cat, block.Href, block.Mark, block.State));
            }
            days.Add(new AgendaDay(d.Day, entries, Url(CalView.Day, d.Day)));
        }
        if (days.Count == 0) page.Add(new Muted("schedule.empty"));
        else page.Add(new Agenda("schedule.label", _today, days));
        // first the same start with more days, at the end of what one read holds the next days
        var more = _days < CalendarViews.MaxDays ? Url(CalView.Agenda, _date, days: _days + CalendarViews.Step) : Url(CalView.Agenda, _date.AddDays(_days));
        page.Add(new El(Tag.Div, new LinkButton(more, "schedule.more", ButtonKind.Outline)).Class("cluster").Class("center"));
    }
}

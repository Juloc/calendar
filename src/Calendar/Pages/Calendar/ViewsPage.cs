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
/// The calendar (the app's start page, after Google Calendar; the mockup approved on 22 Dec): one page with the views day, days (2 to 7), week, month, year and overview, chosen by the address (<see cref="CalendarViews"/>), so it works without
/// script (PAGE-01). A bar holds Today, back and forward, the date (it opens the date picker, <see cref="CalendarDatePage"/>) and the view menu with "Show the family" and the person's switches (weekend, done blocks, number of days; <see cref="ReadViewSetup"/>). All views are base parts: <see cref="WeekGrid"/>,
/// <see cref="MonthGrid"/>, <see cref="YearMonths"/>, <see cref="Agenda"/>. The large date of the bar is the heading one sees (as in Google; the page's name is the unseen h1), and the actions are the page's <see cref="ActionBar"/> (the dock). The person is the caller; every service reads only their
/// own rows (DATA-03). PAGE-02: everything is loaded before the first byte is written.
/// </summary>
// BUDGET (PERF-02): the person's day window and view choices (one statement), one read of the view's range (in one round; the year reads only the days), what is wrong with the sync (one statement) and for the views of days the hints and the notices of edits that Google replaced. The hints read through the planner's
// own connections and the entries read marks the Google connection as in use through the store's connection, so the page declares what it asks for, with the numbers the budget test holds.
[Page("/", "entries.read")]
// SIZE: the calendar list stands twice (the side menu, and the view sheet of a phone), about 2.5 kB a row in each for its small form and its menu; the budget test holds it with 200 calendars and 20 links, a person has a handful.
[Budget(Calls = 6, Trips = 17, Kb = 1400)]          // the overview also reads the chosen entry and its files
public sealed class ViewsPage(ReadViewSetup readSetup, ReadEntries readEntries, ReadEntry readChosen, ReadEntryFiles readFiles, ReadYearDays readYear, ReadSyncHealth readSync, SetViewSettings saveChoices, TextCatalog texts, TimeProvider clock) : Page
{
    private const int MaxMonthChips = 3;
    private const string PlanForm = "plan-now";

    private TextSet _texts = TextSet.Empty;
    private PlanSettings _settings = PlanSettingsStore.Defaults;
    private ViewSettings _choices = ViewSettings.Defaults;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private CalView _view;
    private DateOnly _today, _date, _from, _to;
    private int _days = CalendarViews.Step;
    private bool _family, _familyAsked, _canAdd, _canPlan, _canTick;
    private ViewSetup _setup = new(PlanSettingsStore.Defaults, ViewSettings.Defaults);
    private DateOnly _sideMonth;          // the month the small month shows (m=yyyy-MM), else that of the date
    private IReadOnlyDictionary<DateOnly, IReadOnlyList<int>> _dots = new Dictionary<DateOnly, IReadOnlyList<int>>();          // the small month's days and their colours
    private int _hidden;                  // done and skipped blocks the person chose not to see
    private string _here = "/";
    private int? _now;
    private SyncHealth _sync = SyncHealth.Fine;
    private IReadOnlyList<EntryDto> _entries = [];
    private EntryDto? _chosen;          // what the overview shows beside its list
    private bool _chosenByPerson;
    private IReadOnlyList<EntryFile> _chosenFiles = [];
    private Dictionary<(Guid, DateOnly?), EntryDto> _clashes = [];
    private IReadOnlyList<TodoDue> _todo = [];
    private IReadOnlyDictionary<DateOnly, IReadOnlyList<int>> _busy = new Dictionary<DateOnly, IReadOnlyList<int>>();         // the year's

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canAdd = c.Allows("entries.write");
        _canPlan = c.Allows("plans.write");
        _canTick = _canPlan;
        _here = c.Here;
        var setup = await c.Run(readSetup, new None());
        if (!setup.Ok) { c.Fail(setup.Error!); return; }
        _setup = setup.Value;
        (_settings, _choices) = (setup.Value.Plan, setup.Value.View);
        _zone = Days.Zone(_settings.Zone);
        _today = Days.Today(clock, _zone);
        _view = CalendarViews.Parse(c.Query("view"));
        // "day" is what a reminder that was sent earlier carries
        _date = Days.Parse(c.Query("date")) ?? Days.Parse(c.Query("day")) ?? _today;
        _familyAsked = c.QueryFlag("family") == true;
        _family = _familyAsked || _choices.Family;
        _days = CalendarViews.Days(c.Query("n"));
        (_from, _to) = CalendarViews.Range(_view, _date, _days, _choices.Days, _choices.Weekend);
        // the overview's first look ends where a month ends (at least two weeks, at most what one read holds), so the pieces it loads on are whole months
        if (_view == CalView.Agenda && c.Query("n") is null)
        {
            var end = Schedule.NextMonth(_to.AddDays(-1));
            _to = end < _from.AddDays(CalendarViews.MaxDays) ? end : _from.AddDays(CalendarViews.MaxDays);
        }
        _sideMonth = Days.Parse(c.Query("m") + "-01") ?? new DateOnly(_date.Year, _date.Month, 1);
        var dots = DotsOf(_sideMonth);
        _now = _today >= _from && _today < _to ? Days.Now(_today, _today, clock.GetUtcNow(), _zone) : null;
        if ((await c.Run(readSync, new None())) is { Ok: true } sync) _sync = sync.Value;          // a help too: the page shows without it

        if (_view == CalView.Year)
        {
            var year = await c.Run(readYear, new YearInput(_date.Year, _settings.Zone, _family));
            if (!year.Ok) { c.Fail(year.Error!); return; }
            _busy = _dots = year.Value.Colours;
            // the small month was turned into another year: its dots are that year's
            if (_sideMonth.Year != _date.Year && (await c.Run(readYear, new YearInput(_sideMonth.Year, _settings.Zone, _family))) is { Ok: true } other) _dots = other.Value.Colours;
            return;
        }

        var range = new EntryRange(Days.Start(_from, _zone).ToString("o"), Days.Start(_to, _zone).ToString("o"), _family ? "family" : null) { Todo = new TodoSpan(_from, _to), Dots = dots };
        var view = await c.Run(readEntries, range);
        if (!view.Ok) { c.Fail(view.Error!); return; }
        _entries = [.. view.Value.Mine.Where(e => !e.Hidden), .. view.Value.Family];
        _dots = view.Value.Dots;
        _clashes = Clashes.Find(_entries);
        if (!_choices.Done)
        {
            var shown = _entries.Where(e => !(e.Mine && Rail.IsBlock(e) && e.State is "done" or "skipped")).ToList();
            _hidden = _entries.Count - shown.Count;
            _entries = shown;
        }
        _todo = view.Value.Todo;
        if (_view == CalView.Agenda) await Choose(c);
    }

    /// <summary>The entry beside the list: the one of <c>sel</c> (and <c>on</c>), else the next one from now that the range holds (one with a time before an all-day one).</summary>
    private async ValueTask Choose(PageContext c)
    {
        if (c.QueryGuid("sel") is { } id)
        {
            var on = Days.Parse(c.Query("on"));
            _chosen = _entries.FirstOrDefault(e => e.Mine && e.Id == id && e.OccurrenceDate == on);
            if (_chosen is null && await c.Run(readChosen, id) is { Ok: true, Value.Hidden: false } read) _chosen = EntryForm.Occurrence(read.Value, c.Query("on"), _zone);
            _chosenByPerson = _chosen is not null;
        }
        var now = clock.GetUtcNow();
        _chosen ??= _entries.Where(e => e.Mine && e.State != "cancelled" && e.End > now).OrderBy(e => e.AllDay).ThenBy(e => e.Start).FirstOrDefault();
        if (_chosen is { Origin: not "fixed" } own && c.Allows("entries.write") && await c.Run(readFiles, own.Id) is { Ok: true } files) _chosenFiles = files.Value;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        static bool? Flag(string text) => text switch { "1" => true, "0" => false, _ => null };
        var next = RequestChecks.LocalOrNull(form.Get("next")) ?? "/";
        int? days = int.TryParse(form.Get("days"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        var saved = await c.Run(saveChoices, new ViewChoiceInput(Flag(form.Get("weekend")), days, Flag(form.Get("done")), Family: Flag(form.Get("family"))));
        return saved.Ok ? PageResult.Redirect(next) : PageResult.From(saved.Error!);
    }

    private DotSpan DotsOf(DateOnly month) => new(Days.Monday(month), Days.Monday(month.AddMonths(1).AddDays(-1)).AddDays(7), _zone);

    private static bool IsWeekend(DateOnly day) => day.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    private string Url(CalView view, DateOnly date, bool? family = null, int days = CalendarViews.Step) => CalendarViews.Url(view, date, family ?? _familyAsked, days);

    /// <summary>This view with its date: what an entry link carries as <c>from</c>, so the sheet brings the person back here.</summary>
    private string From => Url(_view, _date, days: _days);

    public override void Define(PageBody page)
    {
        // the unseen heading names what the person chose in the overview (its visible heading beside the list is not read out)
        if (_view == CalView.Agenda && _chosenByPerson && _chosen is { } picked) page.TitleOf(Rail.Title(_texts, picked)).HeadUnseen();
        else page.Title("nav.calendar").HeadUnseen();
        AddActions(page);
        page.Add(Bar());
        // nothing ever stands between the bar and the calendar: the layout must not jump (the owner, 24 Dec). What is wrong is told by the mark in the calendar list, the bell and the page "Changes"
        if (_view == CalView.Agenda) page.Add(Overview());          // a direct part of the page: base's SplitView takes the window's height then
        else
        {
            IComponent view = _view switch
            {
                CalView.Month => new Card(null, Month()),
                CalView.Year => new YearMonths("cal.year", _date.Year, _today, _busy.Keys.ToHashSet(), d => Url(CalView.Day, d)) { Colours = _busy },
                CalView.Day => new Card(null, Day()),
                _ => new Card(null, Grid()),
            };
            page.Add(new SwapPart(ViewPart, view));
        }
        page.SideSlot(new SidePanel(new SwapPart(MonthPart, SmallMonth()), List("cs")));
    }

    private const string ViewPart = "cal-view", MonthPart = "cal-mini", ListPart = "cal-list", ChosenPart = "cal-side", HeadPart = "cal-head";

    /// <summary>This page as it is, without the family of the address (a tick of the list says that itself).</summary>
    private string Back => Url(_view, _date, false, _days) + (_sideMonth == new DateOnly(_date.Year, _date.Month, 1) ? "" : "&m=" + _sideMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture));

    private CalendarList List(string id) => SideCalendars.List(id, _texts, _setup, _sync, _family, _canTick, Back, _view == CalView.Agenda ? [ViewPart, ListPart, ChosenPart, HeadPart, MonthPart] : [ViewPart, MonthPart]);

    /// <summary>The small month: a day leads to that day in this view, the arrows turn only the month.</summary>
    private MiniMonth SmallMonth()
    {
        string Turn(int by)
        {
            var month = _sideMonth.AddMonths(by);
            return month.Year is >= 2001 and <= 2099 ? Url(_view, _date, days: _days) + "&m=" + month.ToString("yyyy-MM", CultureInfo.InvariantCulture) : Url(_view, _date, days: _days);
        }
        return new MiniMonth(_sideMonth, _today, d => Url(_view, d, days: _days), Turn(-1), Turn(1))
        {
            Shown = _view is CalView.Day or CalView.ThreeDay or CalView.Week ? (_from, _to.AddDays(-1)) : null,
            Colours = _dots,
        };
    }

    private void AddActions(PageBody page)
    {
        // the day a new entry starts with: today when the view shows it, else the first day of the view
        var day = _view == CalView.Day ? _date : _today >= _from && _today < _to ? _today : _view == CalView.Month ? new DateOnly(_date.Year, _date.Month, 1) : _from;
        var actions = new List<IComponent>();
        // Google's letters; "?" lists them, and the person can turn them off there
        var keys = new List<Shortcut>
        {
            Shortcut.Go("t", "calbar.today", TodayUrl), Shortcut.Go("left", "calbar.previous", Step(-1)), Shortcut.Go("right", "calbar.next", Step(1)), Shortcut.Go("s", "search.title", "/search"),
        };
        foreach (var v in Enum.GetValues<CalView>()) keys.Add(Shortcut.Go(KeyOf(v), ViewKey(v), Url(v, _date)));
        if (_canAdd)
        {
            var add = FromView.Add("/entries/quick?day=" + Days.Iso(day), From);
            keys.Add(Shortcut.Go("c", "cal.new", add) with { Dialog = true });
            actions.Add(new LinkButton(add, "cal.new", ButtonKind.Primary) { IconName = Ic.Plus, Dialog = true });
            actions.Add(new LinkButton("/words?day=" + Days.Iso(day), "cal.quick", ButtonKind.Quiet) { IconName = Ic.Keyboard, Dialog = true });
        }
        if (_canPlan)
        {
            actions.Add(new Button("cal.replan", ButtonKind.Quiet) { FormId = PlanForm, IconName = Ic.Refresh });
            page.Add(new Form("/plan/now", new HiddenField("next", _here)) { Id = PlanForm, Layout = "" });
        }
        // the phone's way to the search: behind the "⋮", so the date keeps its one line (the wide bar has its own key)
        actions.Add(new LinkButton("/search", "search.title", ButtonKind.Quiet) { IconName = Ic.Search, InMenu = true });
        actions.Add(new PrintButton());          // a rare action: behind the "⋮"
        page.Add(new ActionBar(null, null, [.. actions])).Add(new PageKeys([.. keys]));
    }

    /// <summary>The words of a view in the menu and on its button: the days view is named after its number.</summary>
    private string ViewKey(CalView view) => view == CalView.ThreeDay ? "cal.view.days." + _choices.Days.ToString(CultureInfo.InvariantCulture) : "cal.view." + CalendarViews.Name(view);

    /// <summary>The key of a view (as in the owner's draft of 22 Dec).</summary>
    private static string KeyOf(CalView view) => view switch { CalView.Day => "d", CalView.ThreeDay => "x", CalView.Week => "w", CalView.Month => "m", CalView.Year => "y", _ => "a" };

    private string TodayUrl => _view == CalView.Week && !_choices.Weekend && IsWeekend(_today) ? Url(_view, Days.Monday(_today).AddDays(7)) : Url(_view, _today);

    private string Step(int by) => Url(_view, CalendarViews.Move(_view, _date, by, _choices.Days), days: _days);

    private IComponent Bar()
    {
        var views = new List<MenuItem>();
        foreach (var v in Enum.GetValues<CalView>()) views.Add(MenuItem.Link(ViewKey(v), Url(v, _date), current: v == _view) with { Key = KeyOf(v) });
        views.Add(MenuItem.Separator());
        views.Add(MenuItem.Post("week.family", "/", Ic.User, fields: [("family", _family ? "0" : "1"), ("next", Back)]) with { Current = _family });
        views.Add(Choice("view.weekend", "weekend", _choices.Weekend ? "0" : "1", _choices.Weekend));
        var done = Choice("view.done", "done", _choices.Done ? "0" : "1", _choices.Done);
        // hidden blocks are said where they are switched on again
        views.Add(_choices.Done ? done : done with { TextKey = null, IconName = Ic.EyeOff, Text = _hidden > 0 ? DateWords.Say(_texts, "view.done_hidden_n", ("n", _hidden.ToString(CultureInfo.InvariantCulture))) : DateWords.Plain(_texts, "view.done_hidden") });
        if (_view == CalView.ThreeDay)
        {
            views.Add(MenuItem.Separator());
            for (var n = ViewSettings.MinDays; n <= ViewSettings.MaxDays; n++)
                views.Add(Choice("cal.view.days." + n.ToString(CultureInfo.InvariantCulture), "days", n.ToString(CultureInfo.InvariantCulture), n == _choices.Days));
        }
        return new CalendarBar(TodayUrl, Step(-1), Step(1),
            CalendarViews.Label(_texts, _view, _date, false, _choices.Days, _choices.Weekend), CalendarViews.Label(_texts, _view, _date, true, _choices.Days, _choices.Weekend),
            "/date?view=" + CalendarViews.Name(_view) + "&date=" + Days.Iso(_date) + (_familyAsked ? "&family=1" : ""), ViewKey(_view), [.. views])
        {
            DateDialog = true, Trailing = new LinkButton("/search", "search.title", ButtonKind.Quiet) { IconName = Ic.Search, IconOnly = true },
            // below 900 px the bar stands in the phone's top bar: the date opens the small month with "Today", the view opens the views, the switches and the calendar list
            InTopBar = true, Month = SmallMonth(), MenuExtra = List("cm"),
        };
    }

    /// <summary>A switch of the menu: a post that saves it and comes back to where the person is (so it works without script).</summary>
    private MenuItem Choice(string textKey, string name, string value, bool current) => MenuItem.Post(textKey, "/", fields: [(name, value), ("next", _here)]) with { Current = current };

    /// <summary>
    /// The day: the all-day row and the blocks on the hours, without a head of the day (the bar names it, and a phone has no room to say it twice).
    /// </summary>
    private IComponent Day()
    {
        var placed = Rail.Timed(_entries, _date, _zone);
        var (from, to) = Rail.Window(_settings.DayStart, _settings.DayEnd, placed);
        return new DayRail("week.grid", [.. placed.Where(p => !Rail.Night(p, from)).Select(p => Block(p))]) { FromHour = from, ToHour = to, Now = _now, AllDay = [.. NightOf(placed, from), .. AllDayOf(_date)], Date = _date, SlotHref = Slot };
    }

    // what the person may change is dragged and stretched with a mouse (base's BlockMove)
    private TimeBlock Block(Placed p)
    {
        var block = Rail.Block(_texts, p, From, _clashes);
        return _canAdd && Moves.May(p.Entry, _zone) ? block with { Move = Moves.Of(p.Entry, From) } : block;
    }

    /// <summary>A tap on an empty time opens the small dialog of a new entry with that day and time; only where the person may add.</summary>
    private SlotHref? Slot => _canAdd ? new SlotHref(FromView.Add("/entries/quick?day={date}&at={time}", From)) : null;

    /// <summary>What lies before the first hour of the rail, said in the row above it.</summary>
    private IEnumerable<AllDayItem> NightOf(List<Placed> placed, int from) => placed.Where(p => Rail.Night(p, from))
        .Select(p => new AllDayItem(Rail.NightText(_texts, p), Rail.Cat(p.Entry), p.Entry.Mine ? Rail.Href(p.Entry, From) : null) { Dialog = true, Early = true, Edge = Rail.Edge(p.Entry) });

    private List<AllDayItem> AllDayOf(DateOnly day)
    {
        var items = new List<AllDayItem>();
        // a To-Do item: the tick counts in To-Do, the title opens it there
        foreach (var due in _todo.Where(t => t.Day == day && (!t.Done || _choices.Done)))
            items.Add(_canAdd
                ? new AllDayItem(due.Title, 9, due.Href) { TickAction = "/todo/tick", TickFields = [("id", due.Id.ToString("D")), ("occurrence", due.Occurrence), ("next", _here)], Done = due.Done }
                : new AllDayItem((due.Done ? "☑ " : "☐ ") + due.Title, 9, due.Href));
        foreach (var e in Rail.AllDay(_entries, day, _zone))
            {
            var (first, last) = Rail.DayRange(e, _zone);
            items.Add(new AllDayItem(Rail.Plain(_texts, e), Rail.Cat(e), e.Mine ? Rail.Href(e, From) : null)
            {
                Dialog = true, Edge = Rail.Edge(e), Span = last > first ? Rail.SpanKey(e, first) : null, Before = first < _from, After = last >= _to,
            });
        }
        return items;
    }

    /// <summary>The days view and week: the heads, the all-day row (To-Do's items first, then fixed dates, birthdays and all-day entries) and the blocks.</summary>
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
            heads.Add(new DayHead(Days.Weekday(days[i]), days[i].Day, days[i] == _today, Url(CalView.Day, days[i])) { Date = days[i] });
            foreach (var p in placed[i]) if (!Rail.Night(p, from)) blocks.Add((i, Block(p)));
            allDay.Add([.. NightOf(placed[i], from), .. AllDayOf(days[i])]);
        }
        return new WeekGrid("week.grid", heads, blocks) { FromHour = from, ToHour = to, Now = _now, AllDay = allDay, AllDayMoreHref = i => Url(CalView.Day, days[i]), SlotHref = Slot };
    }

    private IComponent Month()
    {
        // one day more on each side, not drawn: the grid sees there that a bar of its first or last week goes on
        var shown = ScheduleDays.Group(_entries, _from.AddDays(-1), _to.DayNumber - _from.DayNumber + 2, _zone, [.. _todo.Where(t => !t.Done)]);
        var days = new Dictionary<DateOnly, MonthDay>(shown.Count);
        foreach (var d in shown)
        {
            var chips = new List<MonthChip>();
            // a To-Do item with a time is an entry with a time; one without is a bar of its day
            foreach (var due in d.Todo ?? [])
                chips.Add(due.Time is { } t
                    ? new MonthChip("☐ " + due.Title, false, 9) { Time = t.ToString("HH:mm", CultureInfo.InvariantCulture) }
                    : new MonthChip("☐ " + due.Title, false, 9));
            foreach (var item in d.Items)
                if (Chip(item.Entry, d.Day) is { } chip) chips.Add(chip);
            if (chips.Count == 0) continue;
            days[d.Day] = new MonthDay(chips.Count, chips, Url(CalView.Day, d.Day));
        }
        return new MonthGrid("month.label", Period.Of(PeriodKind.Month, _date), _today, days) { MaxChips = MaxMonthChips, Neighbours = true, Add = d => Url(CalView.Day, d) };
    }

    /// <summary>
    /// One entry of one day of the month: all day or from 24 hours on, the piece of a bar that the grid draws over the days of the same key; anything shorter has its time and stands on its first day only, also when it passes midnight
    /// (null on the next day).
    /// </summary>
    private MonthChip? Chip(EntryDto e, DateOnly day)
    {
        var (first, last) = Rail.DayRange(e, _zone);
        var bar = e.AllDay || e.End - e.Start >= TimeSpan.FromHours(24);
        if (!bar && day != first) return null;
        // a bar is as quiet as a whole: past when its last day is
        var chip = new MonthChip(Rail.Plain(_texts, e), (bar ? last : day) < _today, Rail.Cat(e)) { Edge = Rail.Edge(e) };
        return bar ? chip with { Span = Rail.SpanKey(e, first) } : chip with { Time = EntryForm.Clock(e.Start, _zone) };
    }

    /// <summary>The overview: from 1280 px a narrow list with the chosen entry beside it (base's <c>SplitView</c>), below that the list alone; both are written, the style shows one.</summary>
    private IComponent Overview()
    {
        var chosen = _chosenByPerson ? _chosen : null;
        var pane = new Schedule.Pane(e => CalendarViews.Url(CalView.Agenda, _date, _familyAsked, _days, e.Id, e.OccurrenceDate), _chosen?.Id, _chosen?.OccurrenceDate);
        return new SplitView(new SplitPane(new SwapPart(ListPart, AgendaList(pane, chosen))), new SplitPane(new SwapPart(ChosenPart, Chosen())) { Title = _chosen is { } e ? Rail.Title(_texts, e) : null, TitlePart = HeadPart }) { Divider = SplitDivider.Side, Narrow = new SwapPart(ViewPart, AgendaList(null, null)) };
    }

    /// <summary>The list and its pager; with <paramref name="pane"/> the form beside the chosen entry.</summary>
    private IComponent AgendaList(Schedule.Pane? pane, EntryDto? chosen)
    {
        var shown = _to.DayNumber - _from.DayNumber;
        var stretch = Schedule.Read(_texts, _entries, [.. _todo.Where(t => !t.Done)], _from, shown, _today, _zone, From, d => Url(CalView.Day, d), pane);
        var id = pane is null ? Schedule.ListId : Schedule.PaneListId;
        IComponent list = stretch.IsEmpty ? new Muted("schedule.empty") : Schedule.List(stretch, _from, shown, _today, id, pane is not null);
        // the next stretch loads by itself near the end (the part); without script the link leads to the same start with more days, at the end of what one read holds to the next days
        var next = _to;
        var more = _days < CalendarViews.MaxDays ? Url(CalView.Agenda, _date, days: CalendarViews.Days((shown + CalendarViews.Step).ToString(CultureInfo.InvariantCulture))) : Url(CalView.Agenda, next);
        var address = (pane is null ? Schedule.Address(next, _familyAsked) : Schedule.PaneAddress(next, _familyAsked, _date, pane.Chosen, pane.On)) + Schedule.LanesParam(stretch.Runs, null, next);
        // the pager stands right after the list's card: the next rows go into it. Beside the chosen entry the list keeps its place through choosing, editing and deleting (its own name, as the chosen entry is in the address)
        var keep = pane is not null;
        return new Stack(list, new Pager(more) { Into = stretch.IsEmpty ? null : id, Part = stretch.IsEmpty ? null : address, Keep = keep, Back = keep ? "agenda:" + Days.Iso(_date) + (_familyAsked ? ":family" : "") : null });
    }

    /// <summary>The chosen entry under its heading: the rows of its window as they are read, "Edit" (the window) and "Delete".</summary>
    private IComponent Chosen()
    {
        if (_chosen is not { } e) return new Card(null, new Muted("schedule.empty"));
        var day = EntryForm.LocalDay(e.Start, _zone);
        var calendar = _setup.Sources.Calendars.FirstOrDefault(x => x.Id == e.CalendarId) is { } own ? (own.Name, own.Colour) : ((string, int)?)null;
        var sheet = EntryForm.SheetOf(_texts, e, day, _zone, e.Foreign ? null : e.Recur, "");
        var back = CalendarViews.Url(CalView.Agenda, _date, _familyAsked, _days, e.Id, e.OccurrenceDate);
        var attached = _chosenFiles.Count > 0 ? EntryFileParts.FoldedRow(_chosenFiles, EntryFileParts.Page(e.Id, EntryForm.OnQuery(e), back)) : null;
        var parts = new List<IComponent>(3);
        if (_clashes.TryGetValue((e.Id, e.OccurrenceDate), out var under)) parts.Add(new Muted(new Say("block.on_top", ("other", Rail.Plain(_texts, under)))));
        parts.Add(EntryRead.Rows(_texts, e, sheet, day, _zone, calendar, EntryRead.IsSeries(e), attached));
        if (_canAdd)
        {
            var keys = new List<IComponent>(2);
            if (EntryRead.Editable(e)) keys.Add(EntryRead.Delete(e, From));
            keys.Add(new LinkButton(Rail.Href(e, back), "common.edit", ButtonKind.Primary) { IconName = Ic.Edit, Dialog = true });
            parts.Add(new El(Tag.Div, [.. keys]).Class("cluster"));
        }
        return new Card(null, new El(Tag.Div, [.. parts]).Class("stack"));
    }

    private sealed class Stack(params IComponent[] parts) : IComponent
    {
        public void Write(ref Html h)
        {
            foreach (var part in parts) part.Write(ref h);
        }
    }
}

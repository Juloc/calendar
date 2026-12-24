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
// SIZE: the calendar list stands twice (the side menu, and the view sheet of a phone), about 1.3 kB a row in each for its small form; the budget test holds it with 200 calendars and 20 links (512 kB at most), a person has a handful.
[Budget(Calls = 5, Trips = 15, Kb = 600)]
public sealed class ViewsPage(ReadViewSetup readSetup, ReadEntries readEntries, ReadYearDays readYear, ReadHints readHints, ReadNotices readNotices, ReadSyncHealth readSync, SetViewSettings saveChoices, TextCatalog texts, TimeProvider clock) : Page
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
    private bool _family, _familyAsked, _nobody, _canAdd, _canPlan, _canTick, _ahead;
    private ViewSetup _setup = new(PlanSettingsStore.Defaults, ViewSettings.Defaults);
    private DateOnly _sideMonth;          // the month the small month shows (m=yyyy-MM), else that of the date
    private IReadOnlySet<DateOnly> _dots = new HashSet<DateOnly>();
    private int _hidden;                  // done and skipped blocks the person chose not to see
    private string _here = "/";
    private int? _now;
    private SyncHealth _sync = SyncHealth.Fine;
    private IReadOnlyList<EntryDto> _entries = [];
    private IReadOnlyList<TodoDue> _todo = [];
    private IReadOnlySet<DateOnly> _busy = new HashSet<DateOnly>();
    private IReadOnlyList<HintDto> _hints = [];
    private readonly List<(Guid Id, string Kind, string Title, string? Account)> _notices = [];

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
        // the note of "Today" on a weekend without weekends: only when it really led to the coming week
        _ahead = _view == CalView.Week && !_choices.Weekend && c.QueryFlag("ahead") == true && IsWeekend(_today) && Days.Monday(_date) == Days.Monday(_today).AddDays(7);
        _sideMonth = Days.Parse(c.Query("m") + "-01") ?? new DateOnly(_date.Year, _date.Month, 1);
        var dots = DotsOf(_sideMonth);
        _now = _today >= _from && _today < _to ? Days.Now(_today, _today, clock.GetUtcNow(), _zone) : null;
        if ((await c.Run(readSync, new None())) is { Ok: true } sync) _sync = sync.Value;          // a help too: the page shows without it

        if (_view == CalView.Year)
        {
            var year = await c.Run(readYear, new YearInput(_date.Year, _settings.Zone, _family));
            if (!year.Ok) { c.Fail(year.Error!); return; }
            _busy = _dots = year.Value.Busy;
            // the small month was turned into another year: its dots are that year's
            if (_sideMonth.Year != _date.Year && (await c.Run(readYear, new YearInput(_sideMonth.Year, _settings.Zone, _family))) is { Ok: true } other) _dots = other.Value.Busy;
            return;
        }

        var range = new EntryRange(Days.Start(_from, _zone).ToString("o"), Days.Start(_to, _zone).ToString("o"), _family ? "family" : null) { Todo = new TodoSpan(_from, _to), Dots = dots };
        var view = await c.Run(readEntries, range);
        if (!view.Ok) { c.Fail(view.Error!); return; }
        _entries = [.. view.Value.Mine.Where(e => !e.Hidden), .. view.Value.Family];
        _dots = view.Value.Dots;
        _nobody = _family && view.Value.Family.Count == 0;
        if (!_choices.Done)
        {
            var shown = _entries.Where(e => !(e.Mine && Rail.IsBlock(e) && e.State is "done" or "skipped")).ToList();
            _hidden = _entries.Count - shown.Count;
            _entries = shown;
        }
        _todo = view.Value.Todo;
        if (_view is CalView.Month or CalView.Agenda) return;

        // the hints and the notices are a help: when one fails the page shows the days without it
        if (_view == CalView.Day && (await c.Run(readHints, new HintRange(Days.Iso(_date), Days.Iso(_date)))) is { Ok: true } hints) _hints = hints.Value.Warnings;
        if ((await c.Run(readNotices, new None())) is { Ok: true } notices)
            foreach (var n in notices.Value)
                if (_texts.Has("notice." + n.Kind)) _notices.Add((n.Id, n.Kind, n.Lost.ValueKind == System.Text.Json.JsonValueKind.Object && n.Lost.TryGetProperty("title", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString()! : "", n.Account));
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
        page.Title("nav.calendar").HeadUnseen();
        AddActions(page);
        page.Add(Bar());
        if (_sync.Any) page.Add(SyncWords.Notice(_texts, _sync, _today, _zone, _here, _canPlan));
        if (_ahead) page.Add(new Notice("info", new T("week.ahead_note")));

        foreach (var (id, kind, title, account) in _notices.Take(MaxNotices))
        {
            List<IComponent> said = [new Say("notice." + kind, ("title", title))];
            if (account is not null) said.Add(new El(Tag.P, new Say("notice.account", ("account", account))));          // only with several accounts
            said.Add(new El(Tag.Div, new PostButton("/notices/" + id.ToString("D") + "/seen", "notice.ok") { Mini = true, Fields = [("next", _here)] }).Class("cluster"));
            page.Add(new Notice("warn", [.. said]));
        }
        if (_notices.Count > MaxNotices) page.Add(new Muted(new Say(DateWords.Form("notice.more", _notices.Count - MaxNotices), ("n", (_notices.Count - MaxNotices).ToString(CultureInfo.InvariantCulture)))));
        if (_hints.Count > 0) page.Add(Hints());
        if (_nobody) page.Add(new Muted("week.family_none"));          // F29: choosing "show family" must say something when nothing comes

        IComponent[] view = _view switch
        {
            CalView.Month => [new Card(null, Month())],
            CalView.Year => [new YearMonths("cal.year", _date.Year, _today, _busy, d => Url(CalView.Day, d))],
            CalView.Agenda => Overview(),
            CalView.Day => [new Card(null, Day())],
            _ => [new Card(null, Grid())],
        };
        page.Add(new SwapPart(ViewPart, view));
        page.SideSlot(new SidePanel(new SwapPart(MonthPart, SmallMonth()), List("cs")));
    }

    private const string ViewPart = "cal-view", MonthPart = "cal-mini";

    /// <summary>This page as it is, without the family of the address (a tick of the list says that itself).</summary>
    private string Back => Url(_view, _date, false, _days) + (_sideMonth == new DateOnly(_date.Year, _date.Month, 1) ? "" : "&m=" + _sideMonth.ToString("yyyy-MM", CultureInfo.InvariantCulture));

    private CalendarList List(string id) => SideCalendars.List(id, _texts, _setup, _sync, _family, _canTick, Back, [ViewPart, MonthPart]);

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
            Dots = _dots,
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

    private string TodayUrl => _view == CalView.Week && !_choices.Weekend && IsWeekend(_today) ? Url(_view, Days.Monday(_today).AddDays(7)) + "&ahead=1" : Url(_view, _today);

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

    /// <summary>The hints of the day as small chips; what did not fit and what is too close lead to the routines.</summary>
    private IComponent Hints()
    {
        var chips = new List<Chip>();
        foreach (var hint in _hints.Take(MaxHints))
            chips.Add(new Chip("/plan", null, Text: HintWords.Of(_texts, hint), IconName: hint.Kind == "unplaced" ? Ic.Info : Ic.Alert, Tone: hint.Kind == "unplaced" ? null : "warn"));
        if (_hints.Count > MaxHints) chips.Add(new Chip("/plan", null, Text: DateWords.Say(_texts, DateWords.Form("hint.more", _hints.Count - MaxHints), ("n", (_hints.Count - MaxHints).ToString(CultureInfo.InvariantCulture)))));
        return new Chips("hint.title", [.. chips]) { Wrap = true };
    }

    /// <summary>
    /// The day: the all-day row and the blocks on the hours, without a head of the day (the bar names it, and a phone has no room to say it twice).
    /// </summary>
    private IComponent Day()
    {
        var placed = Rail.Timed(_entries, _date, _zone);
        var (from, to) = Rail.Window(_settings.DayStart, _settings.DayEnd, placed);
        return new DayRail("week.grid", [.. placed.Select(p => Block(p))]) { FromHour = from, ToHour = to, Now = _now, AllDay = AllDayOf(_date), Date = _date, SlotHref = Slot };
    }

    // what the person may change is dragged and stretched with a mouse (base's BlockMove)
    private TimeBlock Block(Placed p) => _canAdd && Moves.May(p.Entry, _zone) ? Rail.Block(_texts, p, From) with { Move = Moves.Of(p.Entry, From) } : Rail.Block(_texts, p, From);

    /// <summary>A tap on an empty time opens the small dialog of a new entry with that day and time; only where the person may add.</summary>
    private SlotHref? Slot => _canAdd ? new SlotHref(FromView.Add("/entries/quick?day={date}&at={time}", From)) : null;

    private List<AllDayItem> AllDayOf(DateOnly day)
    {
        var items = new List<AllDayItem>();
        // a To-Do item: the tick counts in To-Do, the title opens it there
        foreach (var due in _todo.Where(t => t.Day == day && (!t.Done || _choices.Done)))
            items.Add(_canAdd
                ? new AllDayItem(due.Title, 9, due.Href) { TickAction = "/todo/tick", TickFields = [("id", due.Id.ToString("D")), ("occurrence", due.Occurrence), ("next", _here)], Done = due.Done }
                : new AllDayItem((due.Done ? "☑ " : "☐ ") + due.Title, 9, due.Href));
        foreach (var e in Rail.AllDay(_entries, day, _zone))
            items.Add(new AllDayItem(Rail.Plain(_texts, e), Rail.Cat(e), e.Mine ? Rail.Href(e, From) : null) { Dialog = true });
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
            foreach (var p in placed[i]) blocks.Add((i, Block(p)));
            allDay.Add(AllDayOf(days[i]));
        }
        return new WeekGrid("week.grid", heads, blocks) { FromHour = from, ToHour = to, Now = _now, AllDay = allDay, SlotHref = Slot };
    }

    private IComponent Month()
    {
        var shown = ScheduleDays.Group(_entries, _from, _to.DayNumber - _from.DayNumber, _zone, [.. _todo.Where(t => !t.Done)]);
        var days = new Dictionary<DateOnly, MonthDay>(shown.Count);
        foreach (var d in shown)
        {
            var chips = new List<MonthChip>();
            foreach (var due in d.Todo ?? []) chips.Add(new MonthChip("☐ " + due.Title, false, 9));
            foreach (var item in d.Items) chips.Add(new MonthChip(Rail.Plain(_texts, item.Entry), d.Day < _today, Rail.Cat(item.Entry)));
            days[d.Day] = new MonthDay(chips.Count, chips, Url(CalView.Day, d.Day));
        }
        return new MonthGrid("month.label", Period.Of(PeriodKind.Month, _date), _today, days) { MaxChips = MaxMonthChips, Neighbours = true, Add = d => Url(CalView.Day, d) };
    }

    private IComponent[] Overview()
    {
        var shown = _to.DayNumber - _from.DayNumber;
        var days = Schedule.Days(_texts, _entries, [.. _todo.Where(t => !t.Done)], _from, shown, _zone, From, d => Url(CalView.Day, d));
        IComponent list = days.Count == 0 ? new Muted("schedule.empty") : new Agenda("schedule.label", _today, days);
        // the next stretch loads by itself near the end (the part); without script the link leads to the same start with more days, at the end of what one read holds to the next days
        var next = _to;
        var more = _days < CalendarViews.MaxDays ? Url(CalView.Agenda, _date, days: CalendarViews.Days((shown + CalendarViews.Step).ToString(CultureInfo.InvariantCulture))) : Url(CalView.Agenda, next);
        return [new El(Tag.Div, list).Class("stack").Set(Attr.Id, Schedule.ListId), new Pager(more) { Part = days.Count > 0 ? Schedule.Address(next, _familyAsked) : null, Into = Schedule.ListId }];
    }
}

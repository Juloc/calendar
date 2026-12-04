using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Components;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The Day page, the app's start page (the approved mock <c>live/calendar/day.html</c>): the days of the week as a strip, the morning overview (the numbers and the plain lines of the day), the hints about the plan, the notices of edits that
/// Google replaced, the all-day things as chips, and the day as a time rail. A block opens its page, where it is ticked off or skipped (<see cref="EntryPage"/>); "New entry" and "Plan now" are the actions of the page (<see cref="PlanNowPage"/>
/// brings the toast with its undo). The person is the caller; every service reads only their own rows (DATA-03). PAGE-02: everything is loaded before the first byte is written.
/// </summary>
// BUDGET (PERF-02): the day needs five reads (the person's day window, the week's entries, the overview, the hints, the notices). The overview and the hints are Execute-style services over the planner's own connections, and the entries read marks
// the Google connection as in use through the store's connection; so the page declares what it asks for, with the numbers the budget test holds. Moves into one read service when the planner's logic runs on the request's connection (docs/migration-1.0.md).
[Page("/", "entries.read")]
[Budget(Calls = 5, Trips = 18)]      // 18 once the plan has things that did not fit: the overview and the hints then read the routines and the plan's state (a fixed four trips, not one per row)
public sealed class DayPage(ReadPlanSettings readSettings, ReadEntries readEntries, ReadOverview readOverview, ReadHints readHints, ReadNotices readNotices, TextCatalog texts, TimeProvider clock) : Page
{
    private const int MaxNotices = 5, MaxHints = 4;

    private TextSet _texts = TextSet.Empty;
    private PlanSettings _settings = PlanSettingsStore.Defaults;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private DateOnly _today, _day;
    private bool _family, _canAdd, _canPlan, _canPlanRead;
    private string _here = "/";
    private IReadOnlyList<EntryDto> _entries = [];
    private OverviewView? _overview;
    private IReadOnlyList<HintDto> _hints = [];
    private readonly List<(Guid Id, string Kind, string Title)> _notices = [];
    private int? _now;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canAdd = c.Allows("entries.write");
        _canPlan = c.Allows("plans.write");
        _canPlanRead = c.Allows("plans.read");
        _here = c.Here;
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _settings = settings.Value;
        _zone = Days.Zone(_settings.Zone);
        _today = Days.Today(clock, _zone);
        _day = Days.Parse(c.Query("day")) ?? _today;
        _family = c.QueryFlag("family") == true;
        _now = Days.Now(_day, _today, clock.GetUtcNow(), _zone);

        // the whole week in one read: the day's entries and the strip's dots come from it
        var monday = Days.Monday(_day);
        var range = new EntryRange(Days.Start(monday, _zone).ToString("o"), Days.Start(monday.AddDays(7), _zone).ToString("o"), _family ? "family" : null);
        var view = await c.Run(readEntries, range);
        if (!view.Ok) { c.Fail(view.Error!); return; }
        _entries = [.. view.Value.Mine, .. view.Value.Family];

        // the overview, the hints and the notices are a help: when one fails the page shows the day without it
        var iso = Days.Iso(_day);
        if ((await c.Run(readOverview, new DayInput(iso))) is { Ok: true } overview) _overview = overview.Value;
        if ((await c.Run(readHints, new HintRange(iso, iso))) is { Ok: true } hints) _hints = hints.Value.Warnings;
        if ((await c.Run(readNotices, new None())) is { Ok: true } notices)
            foreach (var n in notices.Value)
                if (_texts.Has("notice." + n.Kind)) _notices.Add((n.Id, n.Kind, n.Lost.ValueKind == System.Text.Json.JsonValueKind.Object && n.Lost.TryGetProperty("title", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString()! : ""));
    }

    /// <summary>The address of a day of this page (the family choice travels with it).</summary>
    private string Address(DateOnly day) => "/?day=" + Days.Iso(day) + (_family ? "&family=1" : "");

    public override void Define(PageBody page)
    {
        page.TitleOf(DateWords.Long(_texts, _day));
        page.Action(new LinkButton(Address(_day.AddDays(-1)), "day.prev", ButtonKind.Quiet) { IconName = Ic.Left, IconOnly = true })
            .Action(new LinkButton(_family ? "/?family=1" : "/", "day.today", ButtonKind.Outline))
            .Action(new LinkButton(Address(_day.AddDays(1)), "day.next", ButtonKind.Quiet) { IconName = Ic.Right, IconOnly = true });

        if (_canAdd) page.Add(WordsField());
        page.Add(Strip());

        var timed = Rail.Timed(_entries, _day, _zone);
        var allDay = Rail.AllDay(_entries, _day, _zone);
        page.Add(Hero(timed));
        if (Overview() is { } overview) page.Add(overview);
        foreach (var hint in _hints.Take(MaxHints))
            // what did not fit leads to the Plan page, where it is listed and the routine can be changed (the mock's "Zum Plan")
            page.Add(hint.Kind == "unplaced" && _canPlanRead
                ? new Notice("warn", new HintLine(hint), new El(Tag.Div, new LinkButton("/plan", "day.to_plan", ButtonKind.Outline)).Class("cluster"))
                : new Notice("warn", new HintLine(hint)));
        if (_hints.Count > MaxHints) page.Add(new Muted(new Say("hint.more", ("n", (_hints.Count - MaxHints).ToString(System.Globalization.CultureInfo.InvariantCulture)))));
        foreach (var (id, kind, title) in _notices.Take(MaxNotices))
            page.Add(new Notice("warn", new Say("notice." + kind, ("title", title)),
                new El(Tag.Div, new PostButton("/notices/" + id.ToString("D") + "/seen", "notice.ok") { Mini = true, Fields = [("next", _here)] }).Class("cluster")));
        if (_notices.Count > MaxNotices) page.Add(new Muted(new Say("notice.more", ("n", (_notices.Count - MaxNotices).ToString(System.Globalization.CultureInfo.InvariantCulture)))));

        // STOPGAP until base fixes: no all-day row in DayRail (see Components/Stopgaps.cs)
        var chips = new List<AllDayItem>();
        foreach (var e in allDay) chips.Add(new AllDayItem(Rail.Title(_texts, e), Rail.Cat(e), e.Mine ? Rail.Href(e) : null));
        page.Add(new AllDayChips(chips));

        if (timed.Count == 0 && allDay.Count == 0)
            page.Add(new EmptyState(Ic.Clock, "day.nothing_title", "day.nothing", _canAdd ? "/entries/new?day=" + Days.Iso(_day) : null, "day.add"));
        else
        {
            var (from, to) = Rail.Window(_settings.DayStart, _settings.DayEnd, timed);
            var blocks = new List<TimeBlock>(timed.Count);
            foreach (var p in timed) blocks.Add(Rail.Block(_texts, p));
            page.Add(new El(Tag.Section,
                new El(Tag.H2, new Text(DateWords.Long(_texts, _day))).Class("ct"),
                new DayRail("day.rail", blocks) { FromHour = from, ToHour = to, Now = _now }).Class("card").Class("pad").Class("stack"));
        }

        // the actions: "New entry" is the "+" of the phone; "Plan now" stands in its menu
        var actions = new List<IComponent>(2);
        if (_canAdd) actions.Add(new LinkButton("/entries/new?day=" + Days.Iso(_day), "day.add", ButtonKind.Primary) { IconName = Ic.Plus });
        if (_canPlan) actions.Add(new PostButton("/plan/now", "day.plan_now") { Kind = ButtonKind.Outline, Mini = false, IconName = Ic.Refresh, Fields = [("next", _here)] });
        if (actions.Count > 0) page.Add(new ActionBar(null, null, [.. actions]));
    }

    /// <summary>
    /// "Say what you plan": one field above the week strip (the mock's words field). It posts to the Words sheet, which shows the AI's proposal beside the person's own sentence and makes nothing until the person confirms. The field is
    /// always there: without the hub's AI the sheet says why and leads to the form for an entry by hand.
    /// </summary>
    private IComponent WordsField() =>
        new Form("/words", new El(Tag.Div,
            new FormControl("text", "ai.parse.label", Form, maxLength: 500).LabelHidden("ai.parse.label").Hints("off"),
            new Button("ai.parse.go", ButtonKind.Primary) { IconName = Ic.Bolt, IconOnly = true }).Class("input-group"), new HiddenField("day", Days.Iso(_day)));

    private IComponent Strip()
    {
        var monday = Days.Monday(_day);
        var days = new StripDay[7];
        for (var i = 0; i < 7; i++)
        {
            var d = monday.AddDays(i);
            var due = 0;
            foreach (var p in Rail.Timed(_entries, d, _zone)) if (p.Entry.Origin == "task" && p.Entry.State != "skipped") due++;
            days[i] = new StripDay(new DayHead(Days.Weekday(d), d.Day, d == _today), due, d == _day, Address(d));
        }
        return new WeekStrip("day.strip", days);
    }

    /// <summary>The big card: whether the day is planned, how much time is planned of the day's limit, and the numbers of dates, routines and tasks.</summary>
    private IComponent Hero(List<Placed> timed)
    {
        int dates = 0, routines = 0, tasks = 0, planned = 0;
        foreach (var p in timed)
        {
            var e = p.Entry;
            if (!e.Mine) continue;
            if (!Rail.IsBlock(e)) { dates++; continue; }
            if (e.State == "skipped") continue;
            planned += p.Minutes;
            if (e.Origin == "routine") routines++; else tasks++;
        }
        var limit = Math.Max(_settings.MaxPlannedMinutes, 1);
        return new HeroCard(new PlannedLine(planned, limit),
            new NumberTrio(new TrioItem(new Num(dates), new T("day.count.dates")), new TrioItem(new Num(routines), new T("day.count.routines")), new TrioItem(new Num(tasks), new T("day.count.tasks"))))
        {
            Mark = planned > 0 ? new Badge("day.plan_ok", "ok") : new Badge("day.plan_none", "no"),
            Foot = new Meter(planned, limit) { Bare = true, LabelKey = "day.meter" },
        };
    }

    /// <summary>The overview of the day as a box of values (the plain lines, or the lines of the AI's wording); nothing for a free day. The warning line is not here: the hints below say it.</summary>
    private IComponent? Overview()
    {
        if (_overview is not { } o) return null;
        var lines = new List<ValueLine>();
        if (o.MadeBy == "plain")
        {
            foreach (var line in o.Lines ?? [])
                if (line.Key is "dates" or "routines" or "tasks" or "unplaced") lines.Add(new ValueLine(new T("day.ov." + line.Key), new ItemList(line.Items, line.More)));
        }
        else
            foreach (var text in (o.Text ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Take(6)) lines.Add(new ValueLine(new Text(""), new Text(text)));
        return lines.Count == 0 ? null : new ValuesBox([.. lines]) { Title = new T("overview.title") };
    }
}

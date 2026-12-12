using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web;
using Calendar.Components;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;
using Calendar.TodoLine;

namespace Calendar.Pages;

/// <summary>
/// The Day page (the approved mockup of 2026-12-11, screen 3): a compact heading (the date, previous and next day, Today), the notices of edits that Google replaced, the all-day things as chips, the day as a time rail with a red line for now on
/// today, and below it, folded (a <c>details</c>), the overview, the hints about the plan and the words field. A block opens its page, where it is ticked off or skipped (<see cref="EntryPage"/>); "+" at the bottom right makes a new entry,
/// "Plan now" stands on the Plan page only (the fold here leads there); its toast with the undo comes back to the page it was pressed on (<see cref="PlanNowPage"/>). The person is the caller; every service reads only their own rows (DATA-03). PAGE-02: everything is loaded before the first byte is written.
/// </summary>
// BUDGET (PERF-02): the day needs five reads (the person's day window, the week's entries, the overview, the hints, the notices). The overview and the hints are Execute-style services over the planner's own connections, and the entries read marks
// the Google connection as in use through the store's connection; so the page declares what it asks for, with the numbers the budget test holds. Moves into one read service when the planner's logic runs on the request's connection (docs/migration-1.0.md).
[Page("/day", "entries.read")]
[Budget(Calls = 5, Trips = 19)]      // 19 (one is the AI switch of the words field) once the plan has things that did not fit: the overview and the hints then read the routines and the plan's state (a fixed four trips, not one per row)
public sealed class DayPage(ReadPlanSettings readSettings, ReadEntries readEntries, ReadOverview readOverview, ReadHints readHints, ReadNotices readNotices, HubAi hubAi, TextCatalog texts, TimeProvider clock) : Page
{
    private const int MaxNotices = 5, MaxHints = 4;

    private TextSet _texts = TextSet.Empty;
    private PlanSettings _settings = PlanSettingsStore.Defaults;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private DateOnly _today, _day;
    private bool _ai, _family, _noFamily, _canAdd, _canPlanRead;
    private string _here = "/day";
    private Func<string, bool> _allows = static _ => false;
    private IReadOnlyList<EntryDto> _entries = [];
    private IReadOnlyList<TodoDue> _todo = [];
    private OverviewView? _overview;
    private IReadOnlyList<HintDto> _hints = [];
    private readonly List<(Guid Id, string Kind, string Title)> _notices = [];
    private int? _now;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canAdd = c.Allows("entries.write");
        _allows = c.Allows;
        _canPlanRead = c.Allows("plans.read");
        _ai = c.Caller is { } me && await hubAi.AvailableAsync(me.UserId, c.Ct);          // one way to make an entry (C1): the words field only with the AI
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
        var range = new EntryRange(Days.Start(monday, _zone).ToString("o"), Days.Start(monday.AddDays(7), _zone).ToString("o"), _family ? "family" : null) { Todo = new TodoSpan(_day, _day.AddDays(1)) };
        var view = await c.Run(readEntries, range);
        if (!view.Ok) { c.Fail(view.Error!); return; }
        _entries = [.. view.Value.Mine, .. view.Value.Family];
        _noFamily = _family && view.Value.Family.Count == 0;
        _todo = view.Value.Todo;

        // the overview, the hints and the notices are a help: when one fails the page shows the day without it
        var iso = Days.Iso(_day);
        if ((await c.Run(readOverview, new DayInput(iso))) is { Ok: true } overview) _overview = overview.Value;
        if ((await c.Run(readHints, new HintRange(iso, iso))) is { Ok: true } hints) _hints = hints.Value.Warnings;
        if ((await c.Run(readNotices, new None())) is { Ok: true } notices)
            foreach (var n in notices.Value)
                if (_texts.Has("notice." + n.Kind)) _notices.Add((n.Id, n.Kind, n.Lost.ValueKind == System.Text.Json.JsonValueKind.Object && n.Lost.TryGetProperty("title", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString()! : ""));
    }

    /// <summary>An item of To-Do in the all-day row: "☐ Title", neutral, read only, leading to the item in To-Do.</summary>
    internal static AllDayItem ToAllDay(TodoDue due, string prefix)
    {
        var chip = ViewKit.TodoChip(due, true);
        return new AllDayItem(prefix + chip.Text, 0, chip.Href, Todo: true, OpenTitle: due.Title);
    }

    /// <summary>The address of a day of this page (the family choice travels with it).</summary>
    /// <summary>This view with its day: what an entry link carries as <c>from</c>, so the sheet brings the person back here.</summary>
    private string From => "/day?day=" + Days.Iso(_day) + ViewKit.FamilyQuery(_family, false);

    private string Address(DateOnly day) => Address(day, _family);

    private static string Address(DateOnly day, bool family) => "/day?day=" + Days.Iso(day) + ViewKit.FamilyQuery(family, false);

    public override void Define(PageBody page)
    {
        page.TitleOf(DateWords.Long(_texts, _day));
        page.TopBarSlot(new MenuDrawer(_allows, "/day"));
        page.Action(new LinkButton(Address(_day.AddDays(-1)), "day.prev", ButtonKind.Quiet) { IconName = Ic.Left, IconOnly = true })
            .Action(new LinkButton(_family ? "/day?family=1" : "/day", "day.today", ButtonKind.Outline))
            .Action(new LinkButton(Address(_day.AddDays(1)), "day.next", ButtonKind.Quiet) { IconName = Ic.Right, IconOnly = true });

        ViewKit.AddFamily(page, Address(_day, !_family), _family, _noFamily);

        // the notices of edits that Google replaced stay on top: each has its button
        foreach (var (id, kind, title) in _notices.Take(MaxNotices))
            page.Add(new Notice("warn", new Say("notice." + kind, ("title", title)),
                new El(Tag.Div, new PostButton("/notices/" + id.ToString("D") + "/seen", "notice.ok") { Mini = true, Fields = [("next", _here)] }).Class("cluster")));
        if (_notices.Count > MaxNotices) page.Add(new Muted(new Say("notice.more", ("n", (_notices.Count - MaxNotices).ToString(System.Globalization.CultureInfo.InvariantCulture)))));

        var timed = Rail.Timed(_entries, _day, _zone);
        var allDay = Rail.AllDay(_entries, _day, _zone);

        // STOPGAP until base fixes: no all-day row in DayRail (see Components/Stopgaps.cs)
        var chips = new List<AllDayItem>();
        foreach (var due in _todo.Where(t => t.Day == _day)) chips.Add(ToAllDay(due, ""));         // To-Do's items with this due day, first
        foreach (var e in allDay) chips.Add(new AllDayItem(Rail.Title(_texts, e), Rail.Cat(e), e.Mine ? Rail.Href(e, From) : null));
        page.Add(new AllDayChips(chips));

        // the timeline is always there (an empty day is an empty timeline, with the line of now on today)
        var (from, to) = Rail.Window(_settings.DayStart, _settings.DayEnd, timed);
        var blocks = new List<TimeBlock>(timed.Count);
        foreach (var p in timed) blocks.Add(Rail.Block(_texts, p, From));
        page.Add(new El(Tag.Section, new DayRail("day.rail", blocks) { FromHour = from, ToHour = to, Now = _now }).Class("card").Class("pad").Class("stack").Class("day-rail"));

        // the overview, the hints and the words field are folded below the timeline
        var folded = new List<IComponent>();
        if (_canAdd && _ai) folded.Add(WordsField());
        folded.Add(Hero(timed));
        if (_canPlanRead) folded.Add(new El(Tag.Div, new LinkButton("/plan", "day.open_plan", ButtonKind.Quiet) { IconName = Ic.Right }).Class("cluster"));
        if (Overview() is { } overview) folded.Add(overview);
        foreach (var hint in _hints.Take(MaxHints))
            // what did not fit leads to the Plan page, where it is listed and the routine can be changed (the mock's "Zum Plan")
            folded.Add(hint.Kind == "unplaced" && _canPlanRead
                ? new Notice("warn", new HintLine(hint), new El(Tag.Div, new LinkButton("/plan", "day.to_plan", ButtonKind.Outline)).Class("cluster"))
                : new Notice("warn", new HintLine(hint)));
        if (_hints.Count > MaxHints) folded.Add(new Muted(new Say("hint.more", ("n", (_hints.Count - MaxHints).ToString(System.Globalization.CultureInfo.InvariantCulture)))));
        page.Add(new FoldCard("day.more", [.. folded]));

        // "Plan now" stands once, on the Plan page (C2); here the fold shows the state of the plan and leads there. The "+" is the round button at the bottom right
        if (_canAdd) page.Add(new AddFab(FromView.Add("/entries/new?day=" + Days.Iso(_day), From)));
    }

    /// <summary>
    /// "Say what you plan": one field in the folded part below the timeline. It posts to the Words sheet, which shows the AI's proposal beside the person's own sentence and makes nothing until the person confirms. The field is
    /// always there: without the hub's AI the sheet says why and leads to the form for an entry by hand.
    /// </summary>
    private IComponent WordsField() =>
        new Form("/words", new El(Tag.Div,
            new FormControl("text", "ai.parse.label", Form, maxLength: 500).LabelHidden("ai.parse.label").Hints("off"),
            new Button("ai.parse.go", ButtonKind.Primary) { IconName = Ic.Bolt, IconOnly = true }).Class("words-row"), new HiddenField("day", Days.Iso(_day)));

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

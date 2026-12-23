using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The routines (place "Routines"; the mockup approved on 22 Dec): each routine with how it went this week and its state, as a list or as tiles (<c>?view=tiles</c>), narrowed by <c>?filter=</c> (all, active, does not fit, paused). The list is a table (rule, this week, state). A
/// row or tile leads to the routine's page, where it is changed or paused; there is no button per row. What did not fit and is not a routine (a to-do item) stands above. "New routine" and "Plan again" are the page's actions (the toast
/// with the undo comes from <see cref="PlanNowPage"/>). The person is the caller; every service reads only their own rows (DATA-03). PAGE-02: everything is loaded before the first byte is written.
/// </summary>
// BUDGET (PERF-02): two reads (routines with their numbers, the plan's state); each is a service of its own with its own trip.
[Page("/plan", "plans.read")]
[Budget(Calls = 2, Trips = 4)]
public sealed class PlanPage(ReadRoutines readRoutines, ReadPlanState readState, TextCatalog texts) : Page
{
    private const string PlanForm = "plan-now";
    private static readonly string[] Filters = ["all", "active", "nofit", "paused"];

    private TextSet _texts = TextSet.Empty;
    private IReadOnlyList<RoutineView> _routines = [];
    private PlanStateView _state = new([], null, false);
    private bool _canWrite, _tiles;
    private string _filter = "all", _here = "/plan";

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("plans.write");
        _here = c.Here;
        _tiles = c.Query("view") == "tiles";
        _filter = c.Query("filter") is { } f && Filters.Contains(f) ? f : "all";
        var routines = await c.Run(readRoutines, new None());
        if (!routines.Ok) { c.Fail(routines.Error!); return; }
        _routines = routines.Value;
        var state = await c.Run(readState, new None());
        if (!state.Ok) { c.Fail(state.Error!); return; }
        _state = state.Value;
    }

    private static string Url(string filter, bool tiles)
    {
        var query = new List<string>(2);
        if (tiles) query.Add("view=tiles");
        if (filter != "all") query.Add("filter=" + filter);
        return query.Count == 0 ? "/plan" : "/plan?" + string.Join('&', query);
    }

    private bool NoFit(RoutineRow r) => r.Active && _state.Unplaced.Any(u => u.RoutineId == r.Id);

    private bool In(string filter, RoutineRow r) => filter switch { "active" => r.Active, "nofit" => NoFit(r), "paused" => !r.Active, _ => true };

    public override void Define(PageBody page)
    {
        page.Title("nav.routines");
        if (_canWrite)
        {
            page.Add(new Form("/plan/now", new HiddenField("next", _here)) { Id = PlanForm, Layout = "" });
            page.Add(new ActionBar(null, null,
                new LinkButton("/routines/new", "routine.new", ButtonKind.Primary) { IconName = Ic.Plus, Dialog = true },
                new Button("cal.replan", ButtonKind.Quiet) { FormId = PlanForm, IconName = Ic.Refresh }));
        }

        if (_state.Waiting) page.Add(new Notice("info", new T("plan.waiting")));
        if (_routines.Count > 0) page.Add(Head());
        var others = _state.Unplaced.Where(u => _routines.All(v => v.Routine.Id != u.RoutineId)).ToList();
        if (others.Count > 0) page.Add(Unplaced(others));
        page.Add(Routines());
    }

    /// <summary>The filters with their counts, and the switch between list and tiles.</summary>
    private IComponent Head()
    {
        var chips = new List<Chip>(Filters.Length);
        foreach (var filter in Filters)
            chips.Add(new Chip(Url(filter, _tiles), "routine.filter." + filter, On: filter == _filter, Count: _routines.Count(v => In(filter, v.Routine))));
        return new El(Tag.Div,
            new Chips("routine.filter", [.. chips]),
            new Capsule("routine.view", new NavLink(Url(_filter, false), "routine.view.list", !_tiles, Ic.List), new NavLink(Url(_filter, true), "routine.view.tiles", _tiles, Ic.Grid))).Class("cluster").Class("between");
    }

    private IComponent Unplaced(List<UnplacedLine> lines)
    {
        var rows = new List<IComponent>(lines.Count);
        foreach (var u in lines)
        {
            var when = Days.Parse(u.Day) is { } day ? (u.Week ? DateWords.Say(_texts, "plan.week_of", ("d", DateWords.Short(_texts, day))) : DateWords.WeekdayShort(_texts, day)) : u.Day;
            var why = _texts.Has("plan.why." + u.Reason) ? DateWords.Plain(_texts, "plan.why." + u.Reason) : u.Reason;
            rows.Add(new ListRow(new Lead(Ic.Alert, "d"), new Text(u.Title), new Text(when + " · " + why), new Badge("plan.not_placed", "warn")));
        }
        return new Card("plan.unplaced", new Muted("plan.unplaced_hint"), new RowList(rows));
    }

    /// <summary>One word for how a routine does: paused, does not fit, often skipped, going well (everything due this week is done) or running.</summary>
    private Badge State(RoutineView view)
    {
        var s = view.Stats;
        if (!view.Routine.Active) return Badge.Neutral("routine.paused");
        if (NoFit(view.Routine)) return Badge.Danger("routine.nofit");
        if (RoutineLines.OftenSkipped(s)) return Badge.OfText(DateWords.Say(_texts, "routine.skipped_n", ("n", s.MonthSkipped.ToString(CultureInfo.InvariantCulture))), BadgeKind.Wait);
        return s.WeekTotal > 0 && s.WeekDone >= s.WeekTotal ? Badge.Ok("routine.good") : Badge.Neutral("routine.running");
    }

    private IComponent Routines()
    {
        var shown = _routines.Where(v => In(_filter, v.Routine)).ToList();
        if (_routines.Count == 0)
            return new Card(null, new EmptyState(Ic.Clock, "routine.empty_title", "routine.empty_text"), new RowList(_canWrite ? [new AddRow("/routines/new", "routine.new")] : []));
        if (shown.Count == 0) return new Muted("routine.none_here");
        return _tiles ? Tiles(shown) : RoutineTable(shown);
    }

    private IComponent Tiles(List<RoutineView> shown)
    {
        var rows = new List<IComponent>(shown.Count + 1);
        foreach (var view in shown)
        {
            var (r, s) = (view.Routine, view.Stats);
            var sub = RoutineLines.Details(_texts, r) + (s.WeekTotal > 0 ? " · " + Week(s) : "");
            List<IComponent> extra = [];
            if (s.WeekTotal > 0) extra.Add(Progress(s, bare: true));
            rows.Add(new ListRow(Mark(r), new Text(r.Title), new Text(sub), State(view)) { Href = _canWrite ? "/routines/" + r.Id.ToString("D") : null, Extra = extra.Count == 0 ? null : extra });
        }
        if (_canWrite) rows.Add(new AddRow("/routines/new", "routine.new"));
        return new RowList(rows) { Variant = ListVariant.Tiles };
    }

    /// <summary>The list as base's table: the rule, this week as progress and the state in columns of their own on a wide screen, two lines on a phone.</summary>
    private IComponent RoutineTable(List<RoutineView> shown) =>
        new Table<RoutineView>(shown,
            [
                new Column<RoutineView>("routine.col.name", (ref Html h, RoutineView v) => { Mark(v.Routine).Write(ref h); h.Gap(); h.Text(v.Routine.Title); })
                    { Link = _canWrite ? static (ref Html h, RoutineView v) => h.SetUrl(Attr.Href, "/routines/", v.Routine.Id) : null },
                new Column<RoutineView>("routine.col.rule", (ref Html h, RoutineView v) => h.Text(RoutineLines.Details(_texts, v.Routine))),
                new Column<RoutineView>("routine.col.week", (ref Html h, RoutineView v) => { if (v.Stats.WeekTotal > 0) Progress(v.Stats, bare: false).Write(ref h); })
                    { Width = ColumnWidth.Medium, PhoneText = v => v.Stats.WeekTotal > 0 ? Week(v.Stats) : "" },
                new Column<RoutineView>("routine.col.state", (ref Html h, RoutineView v) => State(v).Write(ref h)) { Width = ColumnWidth.Medium },
            ], "routine.none_here") { Explorer = true, LabelKey = "nav.routines" };

    private static Lead Mark(RoutineRow r) => new(r.Kind == "break" ? Ic.Pause : Ic.Clock, r.Active ? "c" : null);

    private string Week(RoutineStats s) => DateWords.Say(_texts, "routine.week_done", ("d", s.WeekDone.ToString(CultureInfo.InvariantCulture)), ("t", s.WeekTotal.ToString(CultureInfo.InvariantCulture)));

    private Meter Progress(RoutineStats s, bool bare) =>
        new(s.WeekDone, s.WeekTotal) { Bare = bare, LabelKey = bare ? "routine.week" : null, Text = bare ? null : Week(s), Tone = s.WeekDone >= s.WeekTotal ? "ok" : "" };
}

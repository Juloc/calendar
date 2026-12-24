using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The routines as a week (place "Routines"; the draft "B Woche" approved on 24 Dec): a row for each routine with one sign for each day of the week (<c>?w=</c> a date of it, else this week), how far it is, and under a routine that
/// does not fit the reason, the free place to take and its time window. A tap on a sign ticks the day; paused routines stand last and are resumed there. A row's name opens its window. Nothing of it loads the page again: the taps swap
/// their row or the grid (decision 731), and without script every one is a plain form. Old addresses (<c>?view=</c>, <c>?filter=</c>) lead here. The person is the caller; every service reads only their own rows (DATA-03).
/// </summary>
// BUDGET (PERF-02): the week (its own batch, and for a routine that does not fit the dates and blocks) and the plan's state for what else did not fit. Bytes: a person may have 50 routines, each with a form for every day of the week.
[Page("/plan", "plans.read")]
[Budget(Calls = 4, Trips = 12, Kb = 600)]
public sealed class PlanPage(ReadRoutineWeek readWeek, ReadPlanState readState, ReadRoutines readRoutines, ReadRoutinePast readPast, TextCatalog texts) : Page
{
    private const string PlanForm = "plan-now", GridPart = "rt-grid", SidePart = "rt-side";
    private static readonly string[] Parts = [GridPart, SidePart];

    private TextSet _texts = TextSet.Empty;
    private RoutineWeekView _week = default!;
    private PlanStateView _state = new([], null, false);
    private RoutineView? _picked;
    private IReadOnlyList<RoutinePastWeek> _past = [];
    private bool _canWrite, _canTick;
    // the week that is shown, and where a tap leads back to (the same, with the routine the panel shows)
    private string _here = "/plan", _next = "/plan";

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("plans.write");
        _canTick = _canWrite && c.Allows("entries.write");
        _here = RoutineLinks.Week(c.Query("w"));
        _next = Guid.TryParse(c.Query("r"), out var shown) ? RoutineLinks.Selected(_here, shown) : _here;
        var week = await c.Run(readWeek, new RoutineWeekInput(_here == "/plan" ? "" : _here["/plan?w=".Length..]));
        if (!week.Ok) { c.Fail(week.Error!); return; }
        _week = week.Value;
        var state = await c.Run(readState, new None());
        if (!state.Ok) { c.Fail(state.Error!); return; }
        _state = state.Value;
        if (!_canWrite || _week.Routines.Count == 0) return;
        // the routine beside the week on a very wide screen: the asked one, else the first
        var all = await c.Run(readRoutines, new None());
        if (!all.Ok) { c.Fail(all.Error!); return; }
        var id = Guid.TryParse(c.Query("r"), out var asked) && all.Value.Any(v => v.Routine.Id == asked) ? asked : _week.Routines[0].Routine.Id;
        _picked = all.Value.FirstOrDefault(v => v.Routine.Id == id);
        if (_picked is null) return;
        var past = await c.Run(readPast, id);
        if (!past.Ok) { c.Fail(past.Error!); return; }
        _past = past.Value;
    }

    public override void Define(PageBody page)
    {
        page.Title("nav.routines");
        if (_canWrite)
        {
            page.Add(new Form("/plan/now", new HiddenField("next", _next)) { Id = PlanForm, Layout = "", SwapParts = Parts });
            page.Add(new ActionBar(null, null,
                new LinkButton(RoutineLinks.Keep("/routines/new", _here), "routine.new", ButtonKind.Primary) { IconName = Ic.Plus, Dialog = true },
                new Button("cal.replan", ButtonKind.Tonal) { FormId = PlanForm, IconName = Ic.Refresh }) { Pill = true });
        }

        var end = _week.Monday.AddDays(6);
        page.Add(new CalendarBar("/plan", "/plan?w=" + Days.Iso(_week.Monday.AddDays(-7)), "/plan?w=" + Days.Iso(_week.Monday.AddDays(7)),
            CalendarViews.Label(_texts, CalView.ThreeDay, _week.Monday, false, 7), CalendarViews.Label(_texts, CalView.ThreeDay, _week.Monday, true, 7), null, "nav.routines")
        { Keys = true });
        var grid = new SwapPart(GridPart, Grid()) { AfterDialog = true };
        page.Add(_picked is null ? grid : new MainSide([grid], [new SwapPart(SidePart, RoutineForm.Panel(Form, _texts, _picked, _past, _here, Parts)) { AfterDialog = true }]) { WideOnly = true });

        var others = _state.Unplaced.Where(u => _week.Routines.All(v => v.Routine.Id != u.RoutineId)).ToList();
        if (others.Count > 0) page.Add(Unplaced(others));
    }

    private IComponent Grid()
    {
        if (_week.Routines.Count == 0)
            return new Card(null, new EmptyState(Ic.Clock, "routine.empty_title", "routine.empty_text"), new RowList(_canWrite ? [new AddRow(RoutineLinks.Keep("/routines/new", _here), "routine.new")] : []));
        var days = Enumerable.Range(0, 7).Select(i => _week.Monday.AddDays(i)).Select(d => new DayHead(Days.Weekday(d), d.Day, d == _week.Today)).ToList();
        return new DayMarks("nav.routines", days, [.. _week.Routines.Select(Row)]);
    }

    private MarkRow Row(RoutineWeekRow row)
    {
        var r = row.Routine;
        var id = r.Id.ToString("D");
        var window = RoutineLinks.Keep("/routines/" + id, _here);
        var noFit = row.NoFit;
        // the day the planner could not fill: the one a date is to blame for, else (a daily routine) the day it looked for
        var conflict = noFit is null ? null : noFit.Day ?? (r.PerPeriod == "day" ? noFit.For : (DateOnly?)null);
        var cells = row.Days.Select(d => Cell(row, d, d.Day == conflict, window)).ToList();
        var of = row.Of == 0 && noFit is not null && r.PerPeriod == "week" ? r.Times : row.Of;
        MarkEnd? end = null;
        if (row.Paused) end = _canWrite ? new MarkEnd(Tap("resume", [("id", id)], "routine.resume_key", Ic.Refresh, ButtonKind.Tonal)) : null;
        else if (of > 0) end = new MarkEnd(DateWords.Say(_texts, "routine.past.done", ("d", N(row.Done)), ("t", N(of))), row.Done, of);
        return new MarkRow("r" + r.Id.ToString("N"), r.Title)
        {
            Sub = row.Paused ? DateWords.Plain(_texts, "routine.paused") : RoutineLines.Row(_texts, r),
            Href = _canWrite ? window : null,
            Dialog = true,
            WideHref = _picked is null ? null : RoutineLinks.Selected(_here, r.Id),
            Selected = _picked?.Routine.Id == r.Id,
            Icon = r.Icon,
            Cat = r.Colour ?? 0,
            Pale = row.Paused,
            Cells = cells,
            End = end,
            Under = noFit is null ? null : Why(id, noFit, window),
        };
    }

    private DayMark Cell(RoutineWeekRow row, RoutineDay d, bool conflict, string window)
    {
        if (row.Paused) return new DayMark(MarkState.None);
        if (conflict && d.Of == 0) return new DayMark(MarkState.Conflict) { Href = _canWrite ? window : null, Dialog = true };
        if (d.Of == 0) return new DayMark(MarkState.None);
        var state = RoutineLines.Mark(d.State);
        var note = state is MarkState.Done or MarkState.Planned ? d.Of > 1 ? N(d.Done) + "/" + N(d.Of) : d.Time : null;
        return new DayMark(state)
        {
            Note = note,
            Words = note is not null && d.Of > 1 ? DateWords.Say(_texts, "routine.past.done", ("d", N(d.Done)), ("t", N(d.Of))) : null,
            Action = _canTick ? "/plan/act" : null,
            Fields = _canTick ? [("do", "tick"), ("id", row.Routine.Id.ToString("D")), ("day", Days.Iso(d.Day)), ("next", _next)] : [],
        };
    }

    private IComponent Why(string id, RoutineNoFit noFit, string window)
    {
        var parts = new List<IComponent> { new LateText(null, noFit.Sentence) };
        if (!_canWrite) return new El(Tag.Div, [.. parts]).Class("cluster");
        if (noFit.Suggestion is { } s)
        {
            var words = DateWords.Plain(_texts, "dow." + s.Day.DayOfWeek.ToString()[..3].ToLowerInvariant());
            parts.Add(Tap("take", [("id", id), ("start", s.Start.ToString("o", CultureInfo.InvariantCulture)), ("for", Days.Iso(noFit.For))], "routine.take", Ic.Calendar, ButtonKind.Primary, [("day", words), ("time", s.Time)]));
        }
        parts.Add(new LinkButton(window + (window.Contains('?') ? "&" : "?") + "open=window", "routine.row.window", ButtonKind.Tonal) { IconName = Ic.Timer, Dialog = true });
        return new El(Tag.Div, [.. parts]).Class("cluster");
    }

    /// <summary>A key of the grid that posts to <c>/plan/act</c> and swaps the grid (a row moves or goes).</summary>
    private IComponent Tap(string what, (string Name, string Value)[] fields, string labelKey, string icon, ButtonKind kind, (string Name, string Value)[]? words = null) =>
        new Form("/plan/act",
        [
            new HiddenField("do", what), new HiddenField("next", _next), .. fields.Select(f => (IComponent)new HiddenField(f.Name, f.Value)),
            new Button(labelKey, kind) { IconName = icon, Size = what == "resume" ? ButtonSize.Small : ButtonSize.Normal, Words = words },
        ]) { Layout = "", SwapParts = Parts };

    private IComponent Unplaced(List<UnplacedLine> lines)
    {
        var rows = new List<IComponent>(lines.Count);
        foreach (var u in lines)
        {
            var when = Days.Parse(u.Day) is { } day ? (u.Week ? DateWords.Say(_texts, "plan.week_of", ("d", DateWords.Short(_texts, day))) : DateWords.WeekdayShort(_texts, day)) : u.Day;
            var why = _texts.Has("plan.why." + u.Reason) ? DateWords.Plain(_texts, "plan.why." + u.Reason) : u.Reason;
            rows.Add(new ListRow(new Lead(Ic.Alert, "d"), new Text(u.Title), new Text(when + " · " + why), new Badge("plan.not_placed", "warn")));
        }
        return new Card("plan.unplaced", new RowList(rows));
    }

    private static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
}

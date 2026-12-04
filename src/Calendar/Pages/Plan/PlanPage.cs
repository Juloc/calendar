using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Components;
using Calendar.Entries;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The Plan page (the approved mock <c>live/calendar/plan.html</c>): what did not fit in the last plan, the routines with how each did lately (pause or resume, open to change, add one), and the plan settings (time zone, the day, the limit,
/// the buffers around dates, how far ahead). "Plan now" is the action of the page (<see cref="PlanNowPage"/> brings the toast with its undo). Tasks are not here: they come from the todo app (docs/DECISIONS.md), so the mock's tabs for tasks
/// and Google Tasks are left out. The person is the caller; every service reads only their own rows (DATA-03). PAGE-02: everything is loaded before the first byte is written.
/// </summary>
// BUDGET (PERF-02): three reads (routines with their numbers, the plan's state, the settings); each is a service of its own with its own trip.
[Page("/plan", "plans.read")]
[Budget(Calls = 3, Trips = 5)]
public sealed class PlanPage(ReadRoutines readRoutines, ReadPlanState readState, ReadPlanSettings readSettings, UpdatePlanSettings update, TextCatalog texts) : Page
{
    private const string SettingsForm = "plan-settings";

    private TextSet _texts = TextSet.Empty;
    private IReadOnlyList<RoutineView> _routines = [];
    private PlanStateView _state = new([], null, false);
    private PlanSettings _settings = PlanSettingsStore.Defaults;
    private bool _canWrite;
    private string _here = "/plan";

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("plans.write");
        _here = c.Here;
        var routines = await c.Run(readRoutines, new None());
        if (!routines.Ok) { c.Fail(routines.Error!); return; }
        _routines = routines.Value;
        var state = await c.Run(readState, new None());
        if (!state.Ok) { c.Fail(state.Error!); return; }
        _state = state.Value;
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _settings = settings.Value;
    }

    /// <summary>
    /// The plan settings from the form. A number that is not one is named at its field here; the bounds, the zone and the order of the day are the service's to say (FORM-02: every wrong field at once, at its own field). The
    /// answer is this page again with what was typed.
    /// </summary>
    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var v = new Validator();
        int? limit = Int(v, form, "maxPlannedMinutes"), eb = Int(v, form, "bufferEventBefore"), ea = Int(v, form, "bufferEventAfter"), ab = Int(v, form, "bufferAppointmentBefore"), aa = Int(v, form, "bufferAppointmentAfter"), horizon = Int(v, form, "horizonDays");
        if (v.Error is { } bad) return PageResult.From(bad);
        var result = await c.Run(update, new PlanSettingsInput(form.Get("zone"), form.Get("dayStart"), form.Get("dayEnd"), limit, eb, ea, ab, aa, horizon));
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(result.Error!) : PageResult.Again(result.Error!);
        return PageResult.Redirect("/plan", "plan.saved");
    }

    private static int? Int(Validator v, FormData form, string field)
    {
        var text = form.Get(field).Trim();
        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return n;
        v.Fail(field, text.Length == 0 ? Validator.Required : Validator.NotValid);
        return null;
    }

    public override void Define(PageBody page)
    {
        page.Title("plan.title").Layout("columns");
        if (_canWrite) page.Action(new PostButton("/plan/now", "plan.run") { Kind = ButtonKind.Primary, Mini = false, IconName = Ic.Refresh, Fields = [("next", _here)] });

        if (_state.Waiting) page.Add(new Notice("info", new T("plan.waiting")));
        if (_state.Unplaced.Count > 0) page.Add(Unplaced());
        page.Add(Routines());
        page.Add(Settings());
    }

    private IComponent Unplaced()
    {
        var rows = new List<IComponent>(_state.Unplaced.Count);
        foreach (var u in _state.Unplaced)
        {
            var when = Days.Parse(u.Day) is { } day ? (u.Week ? DateWords.Say(_texts, "plan.week_of", ("d", DateWords.Short(_texts, day))) : DateWords.WeekdayShort(_texts, day)) : u.Day;
            var why = _texts.Has("plan.why." + u.Reason) ? DateWords.Plain(_texts, "plan.why." + u.Reason) : u.Reason;
            rows.Add(new ListRow(new Lead(Ic.Alert, "d"), new Text(u.Title), new Text(when + " · " + why), new Badge("plan.not_placed", "warn")));
        }
        return new Card("plan.unplaced", new Muted("plan.unplaced_hint"), new RowList(rows));
    }

    private IComponent Routines()
    {
        var rows = new List<IComponent>(_routines.Count + 1);
        foreach (var view in _routines)
        {
            var r = view.Routine;
            var title = r.Active ? r.Title : DateWords.Say(_texts, "routine.paused_title", ("title", r.Title));
            var notes = new List<IComponent> { new RowNote(new Text(RoutineLines.Stats(_texts, view.Stats))) };
            if (RoutineLines.OftenSkipped(view.Stats)) notes.Add(new RowNote(new T("routine.often_skipped")));
            IComponent[] end = _canWrite
                ? [new PostButton("/routines/" + r.Id.ToString("D") + "/active", r.Active ? "routine.pause" : "routine.resume") { Kind = ButtonKind.Quiet, IconOnly = true, IconName = r.Active ? "power" : Ic.CheckCircle, Fields = [("next", _here)] }]
                : [];
            rows.Add(new ListRow(new Lead(Ic.Clock), _canWrite ? new TitleLink("/routines/" + r.Id.ToString("D"), title) : new Text(title), new Text(RoutineLines.Details(_texts, r)), end) { Extra = notes });
        }
        if (_canWrite) rows.Add(new AddRow("/routines/new", "routine.add"));
        return new Card("routine.title", new Muted("routine.intro"), rows.Count == 0 ? new EmptyState(Ic.Clock, "routine.empty_title", "routine.empty_text") : new RowList(rows));
    }

    private IComponent Settings()
    {
        var s = _settings;
        IComponent Number(string name, string label, int value, string min, string max) =>
            new FormControl(name, label, Form, ControlKind.Number, start: value.ToString(CultureInfo.InvariantCulture)).Required().Range(min, max).Hints(null, "numeric");
        var fields = new List<IComponent>
        {
            new FormControl("zone", "plan.zone", Form, maxLength: 64, start: s.Zone).Required().Hint("plan.zone_hint").Hints("off"),
            new FieldPair(new FormControl("dayStart", "plan.day_start", Form, ControlKind.Time, start: s.DayStart).Required(), new FormControl("dayEnd", "plan.day_end", Form, ControlKind.Time, start: s.DayEnd).Required()),
            Number("maxPlannedMinutes", "plan.limit", s.MaxPlannedMinutes, "30", "960"),
            new FieldPair(Number("bufferEventBefore", "plan.buf_event_before", s.BufferEventBefore, "0", "240"), Number("bufferEventAfter", "plan.buf_event_after", s.BufferEventAfter, "0", "240")),
            new FieldPair(Number("bufferAppointmentBefore", "plan.buf_appt_before", s.BufferAppointmentBefore, "0", "240"), Number("bufferAppointmentAfter", "plan.buf_appt_after", s.BufferAppointmentAfter, "0", "240")),
            Number("horizonDays", "plan.horizon", s.HorizonDays, "1", "42"),
        };
        if (_canWrite) fields.Add(new Button("common.save", ButtonKind.Primary) { IconName = Ic.Check, Wide = true });
        return new Card("plan.settings_title", new Form("/plan", [.. fields]) { Id = SettingsForm });
    }
}

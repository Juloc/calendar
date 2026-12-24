using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

// The window of a routine: a new one and an existing one (dialog pages, DIALOG-01, in the frame of the routine page). The name, then one foldable row each for length, how often, days, time window, importance, colour and symbol, and
// everything else ("Genauer"); under it the last four weeks. The foot: delete, pause or resume, cancel, save. The person is the caller and the services name the owner in every statement (DATA-03), so another person's routine is "not found".

/// <summary>The form of a routine, shared by both windows. A field that shows an error is named at the row that holds it, which then opens (FORM-02).</summary>
internal static class RoutineForm
{
    public const string Id = EntryForm.Id;
    private static readonly Choice[] Counts = [.. Enumerable.Range(1, 14).Select(n => new Choice(N(n), "", Text: N(n)))];
    private static readonly Choice[] Kinds = [new("routine", "routine.kind.routine"), new("break", "routine.kind.break")];
    private static readonly Choice[] Periods = [new("day", "routine.per.day"), new("week", "routine.per.week")];
    private static readonly Choice[] Priorities = [new("3", "routine.priority.3"), new("2", "routine.priority.2"), new("1", "routine.priority.1")];

    /// <summary>The values a new routine starts with: one 30-minute block a day, any day, between 12:00 and 18:00.</summary>
    public static RoutineRequest Starting() => new("", "routine", 30, "day", 1, 127, "12:00", "18:00", true, 0, null, 2, true);

    public static RoutineRequest Of(RoutineRow r, StoredMark? own) =>
        new(r.Title, r.Kind, r.Minutes, r.PerPeriod, r.Times, r.DaysOfWeek, r.WindowFrom, r.WindowTo, r.Flexible, r.MinGapMinutes, r.AfterWorkMinutes, r.Priority, r.Active,
            r.StartsOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), r.EndsOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), own?.Colour, own?.Icon, SetMark: true);

    /// <summary>The rows. <paramref name="cat"/> is the colour the routine shows now (null: a new one), <paramref name="openWindow"/> opens the row of the time window.</summary>
    public static IComponent[] Fields(FormState state, TextSet set, RoutineRequest r, int? cat, bool openWindow)
    {
        var minutes = r.Minutes ?? 30;
        var times = r.Times ?? 1;
        var title = new FormControl("title", "routine.field.title", state, maxLength: 100, start: r.Title ?? "").Required().Hints("off");
        var rows = new FoldRows(
            new FoldRow("routine.row.minutes",
                new FormSegmented("minutes", "routine.field.minutes", state, [.. Lengths(minutes).Select(m => new Choice(N(m), "", Text: RoutineLines.Minutes(set, m)))], N(minutes)),
                new FormControl("minutesOther", "routine.field.other_minutes", state, ControlKind.Number).Range("5", "480").Hints(null, "numeric"))
            { Icon = Ic.Clock, Value = RoutineLines.Minutes(set, minutes), Live = true, State = state, Names = ["minutes", "minutesOther"] },
            new FoldRow("routine.field.per",
                new FormSegmented("perPeriod", "routine.field.per", state, Periods, r.PerPeriod ?? "day"),
                new FormSelect("times", "routine.field.times", state, Counts, N(times)))
            { Icon = Ic.Refresh, Value = RoutineLines.Often(set, r), State = state, Names = ["perPeriod", "times"] },
            new FoldRow("routine.row.days", new WeekdayChips("days", "routine.field.days", Mask(r.DaysOfWeek ?? 127)) { Plain = true, State = state })
            { Icon = Ic.Calendar, Value = (r.DaysOfWeek ?? 127) == 127 ? DateWords.Plain(set, "routine.days.every") : RoutineLines.Days(set, r.DaysOfWeek ?? 127), State = state, Names = ["days"] },
            new FoldRow("routine.row.window",
                new FieldPair(
                    new FormControl("windowFrom", "routine.field.from", state, ControlKind.Time, start: r.WindowFrom ?? "12:00").Required(),
                    new FormControl("windowTo", "routine.field.to", state, ControlKind.Time, start: r.WindowTo ?? "18:00").Hint("routine.field.to_hint").Required()))
            { Icon = Ic.Timer, Value = RoutineLines.Window(set, r.WindowFrom ?? "12:00", r.WindowTo ?? "18:00"), Open = openWindow, State = state, Names = ["windowFrom", "windowTo"] },
            new FoldRow("routine.field.priority", new FormSegmented("priority", "routine.field.priority", state, Priorities, N(r.Priority ?? 2)))
            { Icon = Ic.Star, Value = DateWords.Plain(set, "routine.priority." + N(r.Priority ?? 2)), Live = true, State = state, Names = ["priority"] },
            new FoldRow("routine.row.look", new MarkChoice(state, RoutineMarks.Icons, r.Colour is { } own ? N(own) : "", r.Icon ?? ""))
            { Cat = r.Colour ?? cat, Icon = Ic.Heart, Value = DateWords.Plain(set, r.Colour is null && r.Icon is null ? "routine.look.auto" : "routine.look.own"), State = state, Names = ["color", "icon"] },
            new FoldRow("routine.row.more",
                new FormSelect("kind", "routine.field.kind", state, Kinds, r.Kind ?? "routine"),
                new FormControl("afterWorkMinutes", "routine.field.after_work", state, ControlKind.Number, start: N(r.AfterWorkMinutes)).Hint("routine.field.after_work_hint").Range("15", "480").Hints(null, "numeric"),
                new FormSwitch("flexible", "routine.field.flexible", state, r.Flexible ?? true, "routine.field.flexible_hint"),
                new FormControl("minGapMinutes", "routine.field.gap", state, ControlKind.Number, start: N(r.MinGapMinutes)).Range("0", "240").Hints(null, "numeric"),
                new FieldPair(
                    new FormControl("startsOn", "routine.field.starts", state, ControlKind.Date, start: IsoOrEmpty(r.StartsOn)),
                    new FormControl("endsOn", "routine.field.ends", state, ControlKind.Date, start: IsoOrEmpty(r.EndsOn))))
            { Icon = Ic.Sliders, Value = RoutineLines.More(set, r), EmptyKey = "routine.more.none", State = state, Names = ["kind", "afterWorkMinutes", "flexible", "minGapMinutes", "startsOn", "endsOn"] });
        return [title, rows, new HiddenField("active", (r.Active ?? true) ? "1" : "0")];
    }

    /// <summary>What the form says, as the request of the service; null with the error when a number or a date is not one (named at its field; the bounds are the service's to say).</summary>
    public static (RoutineRequest? Request, Error? Error) Read(FormData form)
    {
        var v = new Validator();
        var kind = form.Get("kind");
        int? minutes = Int(v, form, "minutesOther") ?? Int(v, form, "minutes"), times = Int(v, form, "times");
        int? after = Int(v, form, "afterWorkMinutes"), gap = Int(v, form, "minGapMinutes"), priority = Int(v, form, "priority");
        var starts = Date(v, form, "startsOn");
        var ends = Date(v, form, "endsOn");
        var (colour, icon, valid) = MarkChoice.Read(form, RoutineMarks.Icons);
        if (!valid) v.Fail("color", Validator.NotValid);
        var mask = 0;
        foreach (var d in form.GetAll("days")) if (int.TryParse(d, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 7) mask |= 1 << (n - 1);
        if (mask == 0) v.Fail("days", Validator.Required);
        if (v.Error is { } error) return (null, error);
        return (new RoutineRequest(form.Get("title"), kind, minutes, form.Get("perPeriod"), times, mask, form.Get("windowFrom"), form.Get("windowTo"), form.Get("flexible") == "1", gap ?? 0,
            kind == "break" ? after : null, priority, form.Get("active") != "0", starts, ends, colour, icon, SetMark: true), null);
    }

    /// <summary>The service names its fields; the form's are these.</summary>
    public static Error AtFields(Error e)
    {
        if (e.Fields is not { Count: > 0 } fields) return e;
        var named = new Dictionary<string, string>(fields.Count);
        foreach (var (name, code) in fields) named[name switch { "minutes" => "minutesOther", "daysOfWeek" => "days", "colour" => "color", _ => name }] = code;
        return new Error(e.Kind, e.Code, e.Message, named);
    }

    /// <summary>The keys that do something to the whole routine: delete, and pause or resume.</summary>
    public static IComponent[] Acts(RoutineRow r, string formId) =>
    [
        new Button("common.delete", ButtonKind.Danger) { IconName = Ic.Trash, IconOnly = true, FormId = formId, Name = "act", Value = "delete", NoValidate = true },
        new Button(r.Active ? "routine.pause_key" : "routine.resume_key", ButtonKind.Tonal) { IconName = r.Active ? Ic.Pause : Ic.Refresh, FormId = formId, Name = "act", Value = r.Active ? "pause" : "resume", NoValidate = true },
    ];

    /// <summary>The last four weeks as small signs, a row for each week.</summary>
    public static IComponent Past(TextSet set, RoutineRow r, IReadOnlyList<RoutinePastWeek> weeks) => new Card("routine.past",
        new DayMarks("routine.past", [.. Enumerable.Range(1, 7).Select(i => new DayHead(i, i))], [.. weeks.Select(w => new MarkRow("w" + Days.Iso(w.Monday), DateWords.Say(set, "cal.kw", ("n", N(DateWords.WeekNumber(w.Monday)))))
        {
            Cat = r.Colour ?? 0,
            Cells = [.. w.States.Select(s => new DayMark(RoutineLines.Mark(s)))],
        })]) { Small = true });

    /// <summary>The routine beside the week on a very wide screen: the same form as in the window, saved in place.</summary>
    public static IComponent Panel(FormState state, TextSet set, RoutineView view, IReadOnlyList<RoutinePastWeek> past, string week, IReadOnlyList<string> parts)
    {
        const string id = "routine-panel";
        var r = view.Routine;
        var action = RoutineLinks.Keep("/routines/" + r.Id.ToString("D"), week);
        return new Card(null,
            new El(Tag.H2, new Text(r.Title)),
            new Form(action + (action.Contains('?') ? "&" : "?") + "panel=1", [EntryForm.EnterSaves(), .. Fields(state, set, Of(r, view.Own), r.Colour, openWindow: false), Past(set, r, past),
                new El(Tag.Div, [.. Acts(r, id), new Button("common.save", ButtonKind.Primary) { FormId = id, IconName = Ic.Check }]).Class("cluster").Class("between")]) { Id = id, SwapParts = parts });
    }

    /// <summary>The window: the form, under it what a window of an existing routine says of the past, and the foot with its keys.</summary>
    public static DialogCard Card(string titleKey, (string, string)[]? values, string close, string action, FormState state, IComponent[] fields, IComponent[] after, IComponent[] keys) =>
        new(titleKey, close,
            [new Form(action, [EntryForm.EnterSaves(), .. fields]) { Id = Id, Guard = true }, .. after],
            keys,
            [new LinkButton(close, "common.cancel", ButtonKind.Tonal) { IconName = Ic.X }, new Button("common.save", ButtonKind.Primary) { FormId = Id, IconName = Ic.Check }])
        { TitleValues = values };

    /// <summary>At most five (base's segmented choice draws no more): the draft's lengths, or with another value of the routine that one in place of 20.</summary>
    private static int[] Lengths(int value) => value is 15 or 20 or 30 or 60 or 90 ? [15, 20, 30, 60, 90] : [.. new[] { 15, 30, 60, 90, value }.Order()];

    private static int? Int(Validator v, FormData form, string field)
    {
        var text = form.Get(field).Trim();
        if (text.Length == 0) return null;
        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return n;
        v.Fail(field, Validator.NotValid);
        return null;
    }

    private static string? Date(Validator v, FormData form, string field)
    {
        var text = form.Get(field).Trim();
        if (text.Length == 0) return null;
        if (Days.Parse(text) is { } d) return Days.Iso(d);
        v.Fail(field, Validator.NotValid);
        return null;
    }

    private static string IsoOrEmpty(string? iso) => Days.Parse(iso) is { } d ? Days.Iso(d) : "";

    private static string N(int? n) => n?.ToString(CultureInfo.InvariantCulture) ?? "";

    private static List<int> Mask(int mask) => [.. Enumerable.Range(1, 7).Where(i => (mask & (1 << (i - 1))) != 0)];
}

/// <summary>"New routine" as a dialog page.</summary>
[Page("/routines/new", "plans.write")]
public sealed class RoutineNewPage(AddRoutine add, TextCatalog texts) : Page
{
    private TextSet _texts = TextSet.Empty;
    private string _back = "/plan";
    private RoutineRequest? _entered;

    public override ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _back = RoutineLinks.Week(c.Query("w"));
        return ValueTask.CompletedTask;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var (request, error) = RoutineForm.Read(form);
        if (request is null) return PageResult.From(error!);
        _entered = request;
        var result = await c.Run(add, request);
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(RoutineForm.AtFields(result.Error)) : PageResult.Again(result.Error);
        var back = RoutineLinks.Week(c.Query("w"));
        return PageResult.Redirect(back, "routine.added", null, RoutineLinks.Undo("add", result.Value.Id, result.Value.Revision, back));
    }

    public override void Define(PageBody page)
    {
        var fields = RoutineForm.Fields(Form, _texts, _entered ?? RoutineForm.Starting(), null, openWindow: false);
        page.Title("routine.new").AddDialog(RoutineForm.Card("routine.new", null, _back, RoutineLinks.Keep("/routines/new", _back), Form, fields, [], []));
    }
}

/// <summary>A routine opened. A routine of another person is not found.</summary>
[Page("/routines/{id:guid}", "plans.write")]
[Budget(Calls = 2, Trips = 5)]
public sealed class RoutinePage(ReadRoutines read, ReadRoutinePast readPast, UpdateRoutine update, DeleteRoutine delete, PauseRoutine pause, ResumeRoutine resume, TextCatalog texts) : Page
{
    private TextSet _texts = TextSet.Empty;
    private RoutineView _view = default!;
    private IReadOnlyList<RoutinePastWeek> _past = [];
    private string _back = "/plan";
    private bool _openWindow;
    private RoutineRequest? _entered;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _back = RoutineLinks.Week(c.Query("w"));
        _openWindow = c.Query("open") == "window";
        var routines = await c.Run(read, new None());
        if (!routines.Ok) { c.Fail(routines.Error!); return; }
        var id = c.RouteGuid("id") ?? Guid.Empty;
        if (routines.Value.FirstOrDefault(r => r.Routine.Id == id) is not { } found) { c.Fail(Error.NotFound()); return; }
        _view = found;
        var past = await c.Run(readPast, id);
        if (!past.Ok) { c.Fail(past.Error!); return; }
        _past = past.Value;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        // a post runs without Load: a routine of another person is not found by the services themselves
        var id = c.RouteGuid("id") ?? Guid.Empty;
        var back = RoutineLinks.Week(c.Query("w"));
        if (c.Query("panel") == "1" && form.Get("act") != "delete") back = RoutineLinks.Selected(back, id);          // the panel of a wide screen stays at its routine
        switch (form.Get("act"))
        {
            case "delete":
                // no question first: the Undo brings the routine back whole (with its blocks) for 30 days
                var before = await c.Run(read, new None());
                if (!before.Ok) return PageResult.From(before.Error!);
                if (before.Value.FirstOrDefault(r => r.Routine.Id == id) is not { } now) return PageResult.Fail(Error.NotFound());
                var gone = await c.Run(delete, id);
                return gone.Ok ? PageResult.Redirect(back, "routine.deleted", null, RoutineLinks.Undo("delete", id, now.Routine.Revision + 1, back)) : PageResult.From(gone.Error!);
            case "pause":
                var paused = await c.Run(pause, id);
                return paused.Ok ? PageResult.Redirect(back, "routine.was_paused", null, RoutineLinks.Undo("pause", id, paused.Value, back)) : PageResult.From(paused.Error!);
            case "resume":
                var resumed = await c.Run(resume, id);
                return resumed.Ok ? PageResult.Redirect(back, "routine.was_resumed", null, RoutineLinks.Undo("resume", id, resumed.Value, back)) : PageResult.From(resumed.Error!);
        }
        var (request, error) = RoutineForm.Read(form);
        if (request is null) return PageResult.From(error!);
        _entered = request;
        var result = await c.Run(update, new UpdateRoutineInput(id, request));
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(RoutineForm.AtFields(result.Error)) : PageResult.Again(result.Error);
        return PageResult.Redirect(back, "routine.saved", null, RoutineLinks.Undo("change", id, result.Value.Revision, back));
    }

    public override void Define(PageBody page)
    {
        var r = _view.Routine;
        var here = "/routines/" + r.Id.ToString("D");
        var fields = RoutineForm.Fields(Form, _texts, _entered ?? RoutineForm.Of(r, _view.Own), r.Colour, _openWindow);
        page.Title("routine.edit").AddDialog(RoutineForm.Card("routine.dlg", [("name", r.Title)], _back, RoutineLinks.Keep(here, _back), Form, fields, [RoutineForm.Past(_texts, r, _past)],
            [
                .. RoutineForm.Acts(r, RoutineForm.Id),
            ]));
    }
}

/// <summary>The addresses the routine page and its windows share: the week that is shown, the post of a tap and of an Undo.</summary>
internal static class RoutineLinks
{
    /// <summary>The routine page at the week of <paramref name="w"/> (a date of it), else at this week.</summary>
    public static string Week(string? w) => Days.Parse(w) is { } d && d.Year is >= 2000 and <= 2100 ? "/plan?w=" + Days.Iso(Days.Monday(d)) : "/plan";

    /// <summary>The routine page with this routine in the panel beside the week.</summary>
    public static string Selected(string week, Guid id) => week + (week.Contains('?') ? "&" : "?") + "r=" + id.ToString("D");

    /// <summary>A link or form of a window that keeps the week the page shows.</summary>
    public static string Keep(string path, string back) => back.StartsWith("/plan?w=", StringComparison.Ordinal) ? path + "?w=" + back["/plan?w=".Length..] : path;

    public static HintAction? Undo(string what, Guid id, int mark, string back) =>
        mark > 0 ? new("/plan/act?do=undo-" + what + "&id=" + id.ToString("D") + "&mark=" + mark.ToString(CultureInfo.InvariantCulture) + "&next=" + Uri.EscapeDataString(back), "common.undo", Post: true) : null;
}

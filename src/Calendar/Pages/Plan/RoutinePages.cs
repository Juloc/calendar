using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

// The pages of one routine: add one, open one (and change it), pause or resume it, delete it (the question first, like the entry). Dialog pages (DIALOG-01) in the frame of the Plan page. The person is the caller and the services name the
// owner in every statement (DATA-03), so another person's routine is "not found" (a page never says that it exists).

/// <summary>The form of a routine, shared by the page of a new one and the page of an existing one. The fields are named as the service names them, so an error of the service lands at its field (FORM-02).</summary>
internal static class RoutineForm
{
    private static readonly Choice[] Kinds = [new("routine", "routine.kind.routine"), new("break", "routine.kind.break")];
    private static readonly Choice[] Periods = [new("day", "routine.per.day"), new("week", "routine.per.week")];
    private static readonly Choice[] Priorities = [new("1", "routine.priority.1"), new("2", "routine.priority.2"), new("3", "routine.priority.3")];

    /// <summary>The values a form starts with: a new routine (one 45-minute block a day, any day, between 12:00 and 18:00) or the values of the one that is changed.</summary>
    public static RoutineRequest Starting() => new("", "routine", 45, "day", 1, 127, "12:00", "18:00", true, 0, null, 2, true);

    public static RoutineRequest Of(RoutineRow r, bool? active = null) =>
        new(r.Title, r.Kind, r.Minutes, r.PerPeriod, r.Times, r.DaysOfWeek, r.WindowFrom, r.WindowTo, r.Flexible, r.MinGapMinutes, r.AfterWorkMinutes, r.Priority, active ?? r.Active,
            r.StartsOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), r.EndsOn?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));

    public static IComponent[] Fields(FormState state, TextSet set, RoutineRequest r) =>
    [
        new FormControl("title", "routine.field.title", state, maxLength: 100, start: r.Title ?? "").Required().Hints("off"),
        new FormSelect("kind", "routine.field.kind", state, Kinds, r.Kind ?? "routine"),
        new FieldPair(
            new FormControl("minutes", "routine.field.minutes", state, ControlKind.Number, start: N(r.Minutes)).Required().Range("5", "480").Hints(null, "numeric"),
            new FormControl("afterWorkMinutes", "routine.field.after_work", state, ControlKind.Number, start: N(r.AfterWorkMinutes)).Hint("routine.field.after_work_hint").Range("15", "480").Hints(null, "numeric")),
        new FieldPair(
            new FormSelect("perPeriod", "routine.field.per", state, Periods, r.PerPeriod ?? "day"),
            new FormControl("times", "routine.field.times", state, ControlKind.Number, start: N(r.Times)).Required().Range("1", "14").Hints(null, "numeric")),
        new El(Tag.Div, new El(Tag.Span, new T("routine.field.days")).Class("field-label"), new WeekdayChips("days", "routine.field.days", Mask(r.DaysOfWeek ?? 127))).Class("field"),
        new FieldPair(
            new FormControl("windowFrom", "routine.field.from", state, ControlKind.Time, start: r.WindowFrom ?? "12:00").Required(),
            new FormControl("windowTo", "routine.field.to", state, ControlKind.Time, start: r.WindowTo ?? "18:00").Hint("routine.field.to_hint").Required()),
        new FormSwitch("flexible", "routine.field.flexible", state, r.Flexible ?? true, "routine.field.flexible_hint"),
        new FieldPair(
            new FormControl("minGapMinutes", "routine.field.gap", state, ControlKind.Number, start: N(r.MinGapMinutes)).Range("0", "240").Hints(null, "numeric"),
            new FormSelect("priority", "routine.field.priority", state, Priorities, N(r.Priority ?? 2))),
        // STOPGAP until base fixes: the date field follows the browser's language (see Pages/Shared/DateText.cs)
        new FieldPair(
            new FormControl("startsOn", "routine.field.starts", state, ControlKind.Text, 10, Date(set, r.StartsOn)).Placeholder("date.placeholder").Hints("off", "numeric"),
            new FormControl("endsOn", "routine.field.ends", state, ControlKind.Text, 10, Date(set, r.EndsOn)).Placeholder("date.placeholder").Hints("off", "numeric")),
        new FormSwitch("active", "routine.field.active", state, r.Active ?? true),
    ];

    /// <summary>
    /// What the form says, as the request of the service. A number or a date that is not one is named at its field here; the bounds are the service's to say (the same message at the same field). No day chosen cannot be shown at a field of
    /// chips, so it is an error of the form (<c>err.routine.days</c>).
    /// </summary>
    public static (RoutineRequest? Request, Error? Error) Read(FormData form)
    {
        var v = new Validator();
        var kind = form.Get("kind");
        int? minutes = Int(v, form, "minutes"), after = Int(v, form, "afterWorkMinutes"), times = Int(v, form, "times"), gap = Int(v, form, "minGapMinutes"), priority = Int(v, form, "priority");
        var starts = Date(v, form, "startsOn");
        var ends = Date(v, form, "endsOn");
        if (v.Error is { } error) return (null, error);
        var mask = 0;
        foreach (var d in form.GetAll("days")) if (int.TryParse(d, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 7) mask |= 1 << (n - 1);
        if (mask == 0) return (null, Error.Invalid("routine.days", "Choose at least one day."));
        return (new RoutineRequest(form.Get("title"), kind, minutes, form.Get("perPeriod"), times, mask, form.Get("windowFrom"), form.Get("windowTo"), form.Get("flexible") == "1", gap ?? 0,
            kind == "break" ? after : null, priority, form.Get("active") == "1", starts, ends), null);
    }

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
        if (DateText.Parse(text) is { } d) return Days.Iso(d);
        v.Fail(field, Validator.NotValid);
        return null;
    }

    private static string Date(TextSet set, string? iso) => Days.Parse(iso) is { } d ? DateText.Format(set, d) : "";

    private static string N(int? n) => n?.ToString(CultureInfo.InvariantCulture) ?? "";

    private static List<int> Mask(int mask)
    {
        var days = new List<int>(7);
        for (var i = 0; i < 7; i++) if ((mask & (1 << i)) != 0) days.Add(i + 1);
        return days;
    }
}

/// <summary>"Add a routine" as a dialog page: what, how long, how often, on which days, when it fits.</summary>
[Page("/routines/new", "plans.write")]
public sealed class RoutineNewPage(AddRoutine add, TextCatalog texts) : Page
{
    private TextSet _texts = TextSet.Empty;

    public override ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        return ValueTask.CompletedTask;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var (request, error) = RoutineForm.Read(form);
        if (request is null) return error!.Fields is { Count: > 0 } ? PageResult.From(error) : PageResult.Again(error);
        var result = await c.Run(add, request);
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(result.Error!) : PageResult.Again(result.Error!);
        return PageResult.Redirect("/plan", "routine.saved");
    }

    public override void Define(PageBody page) =>
        page.Title("routine.add").AddDialog(EntryForm.Dialog("routine.add", "/plan", "/routines/new", Form, "common.save", RoutineForm.Fields(Form, _texts, RoutineForm.Starting()), [], []));
}

/// <summary>A routine opened: the form with its values, and the way to delete it. A routine of another person is not found.</summary>
[Page("/routines/{id:guid}", "plans.write")]
public sealed class RoutinePage(ReadRoutines read, UpdateRoutine update, TextCatalog texts) : Page
{
    private TextSet _texts = TextSet.Empty;
    private RoutineRow _routine = default!;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        var routines = await c.Run(read, new None());
        if (!routines.Ok) { c.Fail(routines.Error!); return; }
        var id = c.RouteGuid("id") ?? Guid.Empty;
        var found = routines.Value.FirstOrDefault(r => r.Routine.Id == id);
        if (found is null) { c.Fail(Error.NotFound()); return; }
        _routine = found.Routine;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var (request, error) = RoutineForm.Read(form);
        if (request is null) return error!.Fields is { Count: > 0 } ? PageResult.From(error) : PageResult.Again(error);
        var result = await c.Run(update, new UpdateRoutineInput(c.RouteGuid("id") ?? Guid.Empty, request));
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(result.Error!) : PageResult.Again(result.Error!);
        return PageResult.Redirect("/plan", "routine.saved");
    }

    public override void Define(PageBody page)
    {
        var here = "/routines/" + _routine.Id.ToString("D");
        page.Title("routine.edit").AddDialog(EntryForm.Dialog("routine.edit", "/plan", here, Form, "common.save", RoutineForm.Fields(Form, _texts, RoutineForm.Of(_routine)), [],
            [new LinkButton(here + "/delete", "common.delete", ButtonKind.QuietDanger) { IconName = Ic.Trash, IconOnly = true }]));
    }
}

/// <summary>The question before a routine is deleted (its blocks that are still ahead go with it, as a run that can be taken back). "Cancel" leads back to the routine.</summary>
[Page("/routines/{id:guid}/delete", "plans.write")]
public sealed class RoutineDeletePage(ReadRoutines read, DeleteRoutine delete) : Page
{
    private RoutineRow _routine = default!;

    public override async ValueTask Load(PageContext c)
    {
        var routines = await c.Run(read, new None());
        if (!routines.Ok) { c.Fail(routines.Error!); return; }
        var id = c.RouteGuid("id") ?? Guid.Empty;
        var found = routines.Value.FirstOrDefault(r => r.Routine.Id == id);
        if (found is null) { c.Fail(Error.NotFound()); return; }
        _routine = found.Routine;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(delete, c.RouteGuid("id") ?? Guid.Empty);
        return result.Ok ? PageResult.Redirect("/plan", "routine.deleted") : PageResult.From(result.Error!);
    }

    public override void Define(PageBody page)
    {
        var here = "/routines/" + _routine.Id.ToString("D");
        page.Title("routine.delete_title").AddDialog(new Confirm("routine.delete_named", "routine.delete_text", "title", _routine.Title, "common.delete", here + "/delete", here) { IconName = Ic.Trash, TitleValues = [("title", _routine.Title)] });
    }
}

/// <summary>Pauses a routine or takes it up again (the button in its row): the routine's other values stay as they are. Goes back to the Plan page.</summary>
[Page("/routines/{id:guid}/active", "plans.write", PostOnly = true, MaxBody = 4096)]
public sealed class RoutineActivePage(ReadRoutines read, UpdateRoutine update) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var routines = await c.Run(read, new None());
        if (!routines.Ok) return PageResult.Fail(routines.Error!);
        var id = c.RouteGuid("id") ?? Guid.Empty;
        var found = routines.Value.FirstOrDefault(r => r.Routine.Id == id);
        if (found is null) return PageResult.Fail(Error.NotFound());
        var result = await c.Run(update, new UpdateRoutineInput(id, RoutineForm.Of(found.Routine, active: !found.Routine.Active)));
        return result.Ok ? PageResult.Redirect("/plan", "routine.saved") : PageResult.From(result.Error!);
    }
}

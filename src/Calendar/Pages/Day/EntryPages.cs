using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

// The pages of one entry of the person's own calendar: add one, open one (and change it, tick a block off), delete one. Dialog pages (DIALOG-01) in the frame of the Day. The person is the caller and the services name the owner
// in every statement (DATA-03), so another person's id is "not found".

/// <summary>The form of an entry, shared by the page of a new one and the page of an existing one.</summary>
internal static class EntryForm
{
    public const string Id = "dialog-form";
    private static readonly Choice[] Kinds = [new("event", "entry.kind.event"), new("appointment", "entry.kind.appointment"), new("other", "entry.kind.other")];

    public static IComponent[] Fields(FormState state, TextSet set, string title, DateOnly day, string start, string end, bool allDay, bool busy, string kind, bool kindChoice) =>
    [
        new FormControl("title", "entry.title", state, maxLength: 200, start: title).Required().Hints("off"),
        // STOPGAP until base fixes: the date field follows the browser's language (see Pages/Shared/DateText.cs)
        new FormControl("date", "entry.date", state, ControlKind.Text, 10, DateText.Format(set, day)).Required().Placeholder("date.placeholder").Hint("date.hint").Hints("off", "numeric"),
        new El(Tag.Div,
            new FormControl("start", "entry.start", state, ControlKind.Time, start: start),
            new FormControl("end", "entry.end", state, ControlKind.Time, start: end)).Class("cluster"),
        new FormSwitch("allDay", "entry.all_day", state, allDay),
        new FormSwitch("busy", "entry.busy", state, busy),
        .. kindChoice ? [new FormSelect("kind", "entry.kind", state, Kinds, kind)] : Array.Empty<IComponent>(),
    ];

    /// <summary>
    /// What the form says, as the input of the service: the date and the times are the person's, in their plan zone; an all-day entry is the whole local day. A date or a time that is not one is named at its field (FORM-02); whether
    /// the end is after the start is the service's to say.
    /// </summary>
    public static (EntryInput? Input, Error? Error) Read(FormData form, TimeZoneInfo zone, bool kindChoice)
    {
        var v = new Validator();
        var title = form.Get("title");
        var allDay = form.Get("allDay") == "1";
        var date = DateText.Parse(form.Get("date"));
        if (date is null) v.Fail("date", string.IsNullOrWhiteSpace(form.Get("date")) ? Validator.Required : Validator.NotValid);
        DateTimeOffset start = default, end = default;
        if (date is { } d)
        {
            if (allDay) { start = Days.Start(d, zone); end = Days.Start(d.AddDays(1), zone); }
            else
            {
                var s = Time(v, "start", form.Get("start"));
                var e = Time(v, "end", form.Get("end"));
                if (s is { } a && e is { } b) { start = DayPlannerInstant(d, a, zone); end = DayPlannerInstant(d, b, zone); }
            }
        }
        if (v.Error is { } error) return (null, error);
        return (new EntryInput(title, start.ToString("o", CultureInfo.InvariantCulture), end.ToString("o", CultureInfo.InvariantCulture), allDay, form.Get("busy") == "1", kindChoice ? form.Get("kind") : null), null);
    }

    private static TimeOnly? Time(Validator v, string field, string text)
    {
        if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out var t)) return t;
        v.Fail(field, string.IsNullOrWhiteSpace(text) ? Validator.Required : Validator.NotValid);
        return null;
    }

    private static DateTimeOffset DayPlannerInstant(DateOnly day, TimeOnly time, TimeZoneInfo zone) => DayPlanner.ToInstant(day, time, zone);

    /// <summary>"HH:mm" of an instant in the person's zone, for a time field.</summary>
    public static string Clock(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    public static DialogCard Dialog(string titleKey, string closeHref, string action, FormState state, string saveKey, IComponent[] fields, IComponent[] before, IComponent[] start) =>
        new(titleKey, closeHref,
            [.. before, new Form(action, fields) { Id = Id }],
            start,
            [new LinkButton(closeHref, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, new Button(saveKey, ButtonKind.Primary) { FormId = Id, IconName = Ic.Check }]);
}

/// <summary>"New entry" as a dialog page: title, date, times, all-day, shown as busy, kind. It is written into the own calendar (a person without Google gets the error "Connect Google first" at the top of the form).</summary>
[Page("/entries/new", "entries.write")]
public sealed class EntryNewPage(ReadPlanSettings readSettings, AddEntry add, TextCatalog texts, TimeProvider clock) : Page
{
    private TextSet _texts = TextSet.Empty;
    private DateOnly _day;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _day = Days.Parse(c.Query("day")) ?? Days.Today(clock, Days.Zone(settings.Value.Zone));
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) return PageResult.Fail(settings.Error!);
        var (input, error) = EntryForm.Read(form, Days.Zone(settings.Value.Zone), kindChoice: true);
        if (input is null) return PageResult.From(error!);
        var result = await c.Run(add, input);
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(result.Error!) : PageResult.Again(result.Error!);
        return PageResult.Redirect("/?day=" + Days.Iso(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(result.Value.Start, Days.Zone(settings.Value.Zone)).DateTime)), "entry.added");
    }

    public override void Define(PageBody page)
    {
        var close = "/?day=" + Days.Iso(_day);
        page.Title("entry.new").AddDialog(EntryForm.Dialog("entry.new", close, "/entries/new?day=" + Days.Iso(_day), Form, "entry.add",
            EntryForm.Fields(Form, _texts, "", _day, "09:00", "10:00", false, true, "event", kindChoice: true), [], []));
    }
}

/// <summary>
/// An entry opened: what it is and when, for a block of a routine or task the buttons "Done", "Skip" and "Open again", and, for what the person may change (an entry of their own calendar, a block), the form to change it and the way to delete it.
/// What is only read (a calendar that is read, a fixed date, what the family shares) is shown and never changed (rule 3 of CLAUDE.md).
/// </summary>
[Page("/entries/{id:guid}", "entries.read")]
public sealed class EntryPage(ReadEntry read, ReadPlanSettings readSettings, MoveEntry move, TextCatalog texts) : Page
{
    private TextSet _texts = TextSet.Empty;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private EntryDto _entry = default!;
    private DateOnly _day;
    private bool _canWrite;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("entries.write");
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _zone = Days.Zone(settings.Value.Zone);
        var entry = await c.Run(read, c.RouteGuid("id") ?? Guid.Empty);
        if (!entry.Ok) { c.Fail(entry.Error!); return; }
        _entry = entry.Value;
        _day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_entry.Start, _zone).DateTime);
    }

    private bool Editable => _canWrite && _entry.Mine && !_entry.Readonly;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) return PageResult.Fail(settings.Error!);
        var zone = Days.Zone(settings.Value.Zone);
        var id = c.RouteGuid("id") ?? Guid.Empty;
        var current = await c.Run(read, id);                                              // a block keeps its kind (the service says so); a plain entry has the kind field
        if (!current.Ok) return PageResult.Fail(current.Error!);
        var (input, error) = EntryForm.Read(form, zone, kindChoice: !Rail.IsBlock(current.Value));
        if (input is null) return PageResult.From(error!);
        var result = await c.Run(move, new MoveEntryInput(id, input.Title, input.Start, input.End, input.AllDay, input.Busy, input.Kind));
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(result.Error!) : PageResult.Again(result.Error!);
        return PageResult.Redirect("/?day=" + Days.Iso(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(result.Value.Start, zone).DateTime)), "entry.saved");
    }

    public override void Define(PageBody page)
    {
        var e = _entry;
        var close = "/?day=" + Days.Iso(_day);
        var here = "/entries/" + e.Id.ToString("D");
        var before = new List<IComponent>();
        before.Add(new El(Tag.P, new Say("entry.when", ("date", DateWords.Long(_texts, _day)), ("from", e.AllDay ? DateWords.Plain(_texts, "day.all_day") : EntryForm.Clock(e.Start, _zone)), ("to", e.AllDay ? DateWords.Plain(_texts, "day.all_day") : EntryForm.Clock(e.End, _zone)))).Class("muted"));
        if (Rail.IsBlock(e))
        {
            before.Add(new Muted("block.hint"));
            if (e.State != "planned") before.Add(new El(Tag.P, new Badge("block.state." + e.State, e.State == "done" ? "ok" : "warn")));
            if (_canWrite) before.Add(new El(Tag.Div, StateButtons(e, close)).Class("cluster"));
        }
        if (e.Origin == "fixed") before.Add(new Muted("entry.fixed"));
        else if (e.Origin == "family") before.Add(new Muted("entry.family"));
        else if (e.Readonly) before.Add(new Muted("entry.read_only"));
        if (e.Pinned && Editable) before.Add(new Muted("entry.pinned"));
        if (e.Pending) before.Add(new Muted("entry.waiting"));

        if (!Editable)
        {
            page.Title("entry.details").AddDialog(new DialogCard("entry.details", close,
                [new El(Tag.H2, new Text(Rail.Title(_texts, e))).Class("ct"), .. before], [], [new LinkButton(close, "entry.close", ButtonKind.Primary)]));
            return;
        }
        var isBlock = Rail.IsBlock(e);
        page.Title("entry.edit").AddDialog(EntryForm.Dialog("entry.edit", close, here, Form, "common.save",
            EntryForm.Fields(Form, _texts, e.Title ?? "", _day, EntryForm.Clock(e.Start, _zone), EntryForm.Clock(e.End, _zone), e.AllDay, e.Busy, e.Kind, kindChoice: !isBlock),
            [.. before], [new LinkButton(here + "/delete", "common.delete", ButtonKind.QuietDanger) { IconName = Ic.Trash }]));
    }

    private static IComponent[] StateButtons(EntryDto e, string next) => e.State == "planned"
        ? [new PostButton("/entries/" + e.Id.ToString("D") + "/state", "block.done") { Kind = ButtonKind.Primary, Mini = false, IconName = Ic.Check, Name = "state", Value = "done", Fields = [("next", next)] },
           new PostButton("/entries/" + e.Id.ToString("D") + "/state", "block.skip") { Kind = ButtonKind.Outline, Mini = false, Name = "state", Value = "skipped", Fields = [("next", next)] }]
        : [new PostButton("/entries/" + e.Id.ToString("D") + "/state", "block.reopen") { Kind = ButtonKind.Outline, Mini = false, IconName = Ic.Refresh, Name = "state", Value = "planned", Fields = [("next", next)] }];
}

/// <summary>The question before an entry is deleted (it is removed from the calendar here and at Google). "Cancel" leads back to the entry.</summary>
[Page("/entries/{id:guid}/delete", "entries.write")]
public sealed class EntryDeletePage(ReadEntry read, ReadPlanSettings readSettings, DeleteEntry delete) : Page
{
    private EntryDto _entry = default!;
    private DateOnly _day;

    public override async ValueTask Load(PageContext c)
    {
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        var entry = await c.Run(read, c.RouteGuid("id") ?? Guid.Empty);
        if (!entry.Ok) { c.Fail(entry.Error!); return; }
        _entry = entry.Value;
        _day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(_entry.Start, Days.Zone(settings.Value.Zone)).DateTime);
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) return PageResult.Fail(settings.Error!);
        var entry = await c.Run(read, c.RouteGuid("id") ?? Guid.Empty);
        if (!entry.Ok) return PageResult.Fail(entry.Error!);
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(entry.Value.Start, Days.Zone(settings.Value.Zone)).DateTime);
        var result = await c.Run(delete, entry.Value.Id);
        return result.Ok ? PageResult.Redirect("/?day=" + Days.Iso(day), "entry.deleted") : PageResult.From(result.Error!);
    }

    public override void Define(PageBody page)
    {
        var here = "/entries/" + _entry.Id.ToString("D");
        page.Title("entry.delete_title").AddDialog(new Confirm("entry.delete_title", "entry.delete_text", "title", _entry.Title ?? "", "common.delete", here + "/delete", here) { IconName = Ic.Trash });
    }
}

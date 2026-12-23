using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Microsoft.AspNetCore.WebUtilities;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

// The pages of one entry of the person's own calendar: add one, open one (and change it, tick a block off), delete one. Dialog pages (DIALOG-01) in the frame of the calendar. The person is the caller and the services name the owner
// in every statement (DATA-03), so another person's id is "not found". The sheet is the one of screen 4 of the mockup of 2026-12-11: title (also the quick entry), time, repeat, place, reminder, colour, note; all of it works without script.

/// <summary>What the sheet holds, as text the way the fields have it (so a wrong value comes back as it was typed).</summary>
internal sealed record Sheet(string Title, string Date, string EndDate, string Start, string End, bool AllDay, bool Busy, string Kind, string Repeat, string Every, string Unit, string Until, string Place, string Remind, string Color, string Notes, string Scope, string Calendar = "", int RemindRows = 1, int Span = 0)
{
    public static Sheet FromForm(FormData f) => new(f.Get("title"), f.Get("date"), f.Get("endDate"), f.Get("start"), f.Get("end"), f.Get("allDay") == "1", f.Get("busy") == "1", f.Get("kind"), f.Get("repeat"), f.Get("every"), f.Get("unit"), f.Get("until"),
        f.Get("place"), string.Join(',', Enumerable.Range(0, EntryRules.MaxReminders).Select(i => f.Get("remind" + i)).Where(x => x.Length > 0)), f.Get("color"), f.Get("notes"), f.Get("scope"), f.Get("calendar"),
        int.TryParse(f.Get("remindRows"), NumberStyles.None, CultureInfo.InvariantCulture, out var rows) ? Math.Clamp(rows, 1, EntryRules.MaxReminders) : 1,
        int.TryParse(f.Get("span"), NumberStyles.None, CultureInfo.InvariantCulture, out var span) ? Math.Clamp(span, 0, EntryRules.MaxEntryDays) : 0);
}

/// <summary>
/// The view a sheet was opened from, so a save, an add or a delete goes back to it: the calendar (<c>/</c>, or <c>/?view=week&amp;date=yyyy-MM-dd</c> as <see cref="CalendarViews.Url"/> writes it, with the family choice). Nothing else is accepted
/// (no open redirect, no other page, no other query); what is not one of these is null and the caller falls back to the calendar. It comes as <c>from</c> (a query value or a hidden form field) or, when the view did not say, from the Referer
/// of the request (only its path and query are looked at).
/// </summary>
public static class FromView
{
    public static string? Parse(string? raw)
    {
        if (raw == "/") return raw;
        if (string.IsNullOrEmpty(raw) || raw.Length > 60 || !raw.StartsWith("/?", StringComparison.Ordinal)) return null;
        var q = QueryHelpers.ParseQuery(raw[1..]);
        if (Days.Parse(q.TryGetValue("date", out var d) ? d.ToString() : null) is not { } date) return null;
        var url = CalendarViews.Url(CalendarViews.Parse(q.TryGetValue("view", out var v) ? v.ToString() : null), date, q.ContainsKey("family"), CalendarViews.Days(q.TryGetValue("n", out var n) ? n.ToString() : null));
        return url == raw ? url : null;          // only the address the app itself writes
    }

    /// <summary>The view of a request: <c>from</c> of the form, else of the address, else the page the person came from.</summary>
    public static string? Of(PageContext c, FormData? form = null)
    {
        if ((Parse(form?.Get("from")) ?? Parse(c.Query("from"))) is { } given) return given;
        return Uri.TryCreate(c.Request.Headers.Referer.ToString(), UriKind.Absolute, out var u) && string.Equals(u.Authority, c.Request.Host.Value, StringComparison.OrdinalIgnoreCase) ? Parse(u.AbsolutePath + u.Query) : null;
    }

    /// <summary>The address with <c>from</c> added (when there is one).</summary>
    public static string Add(string url, string? from) => from is null ? url : url + (url.Contains('?') ? "&" : "?") + "from=" + Uri.EscapeDataString(from);

    public static IComponent[] Hidden(string? from) => from is null ? [] : [new HiddenField("from", from)];
}

/// <summary>The form of an entry, shared by the page of a new one and the page of an existing one.</summary>
internal static class EntryForm
{
    public const string Id = "dialog-form";
    public static readonly string[] Reminders = ["", "0", "10", "30", "60", "1440"];          // the choices of one reminder; another value of an entry is offered beside them
    private static readonly Choice[] Kinds = [new("event", "entry.kind.event"), new("appointment", "entry.kind.appointment"), new("other", "entry.kind.other")];
    private static readonly Choice[] Repeats = [new("none", "entry.repeat.none"), new("daily", "entry.repeat.daily"), new("weekly", "entry.repeat.weekly"), new("monthly", "entry.repeat.monthly"), new("yearly", "entry.repeat.yearly"), new("custom", "entry.repeat.custom")];
    private static readonly Choice[] Units = [new("day", "entry.repeat.unit.day"), new("week", "entry.repeat.unit.week"), new("month", "entry.repeat.unit.month"), new("year", "entry.repeat.unit.year")];
    private static readonly Choice[] Colours = [new("", "entry.color.none"), .. EntryRules.Colors.Select(c => new Choice(c, "entry.color." + c))];
    /// <summary>The dates a change or a delete of a series reaches, as the sheet offers them.</summary>
    public static Choice Scope(string scope) => new(scope, "entry.scope." + scope);

    /// <summary>
    /// The calendars a sheet can write into: THE own one first, then the ones the person made, and the one the entry is in already (also the AI's); a new entry (<paramref name="theirs"/>) also the person's own Google calendars that may
    /// be edited. The choice is shown when there is more than one.
    /// </summary>
    public static List<CalendarDto> Writable(IReadOnlyList<CalendarDto> calendars, Guid? current = null, bool theirs = false) => [.. calendars.Where(c => c.IsOwn && !c.IsAi || c.Id == current || theirs && c.Editable)];

    /// <summary>The choice a sheet starts with: the calendar the entry is in, else THE own one (the last one used is not remembered).</summary>
    public static string StartCalendar(IReadOnlyList<CalendarDto> writable, Guid? current = null) =>
        (writable.FirstOrDefault(c => c.Id == current) ?? writable.FirstOrDefault(c => c.IsOwn && !c.IsExtra && !c.IsAi))?.Id.ToString("D") ?? "";

    public static IComponent[] CalendarChoice(FormState state, IReadOnlyList<CalendarDto> writable, string chosen) =>
        writable.Count < 2 ? [] : [new FormSelect("calendar", "entry.calendar", state, [.. writable.Select(c => new Choice(c.Id.ToString("D"), "", Text: c.Summary))], chosen)];

    /// <summary>A new entry: the day asked for, 09:00 to 10:00, not repeating.</summary>
    public static Sheet New(TextSet set, DateOnly day) => new("", Days.Iso(day), "", "09:00", "10:00", false, true, "event", "none", "2", "week", "", "", "", "", "", "this");

    public static IComponent[] Fields(FormState state, TextSet set, Sheet s, bool kindChoice, bool keepRepeat, IReadOnlyList<string>? scopes, bool isNew, string? recognised, string? sendRef = null, IReadOnlyList<CalendarDto>? calendars = null, bool focusDate = false)
    {
        var repeats = keepRepeat ? [.. Repeats, new Choice("keep", "entry.repeat.keep")] : Repeats;
        var list = new List<IComponent>();
        if (scopes is { Count: > 1 }) list.Add(new FormSelect("scope", "entry.scope", state, [.. scopes.Select(Scope)], s.Scope));
        else if (scopes is [var only]) list.Add(new HiddenField("scope", only));
        var title = new FormControl("title", "entry.title", state, maxLength: 200, start: s.Title).Required().Hints("off");
        list.Add(isNew ? title.Hint("entry.quick.hint") : title);
        if (isNew)
        {
            list.Add(new Button("entry.quick.read", ButtonKind.Quiet) { FormId = Id, Name = "act", Value = "read", IconName = Ic.Check });
            if (recognised is not null) list.Add(new El(Tag.P, new Say("entry.quick.recognised", ("what", recognised))).Class("muted"));
        }
        list.AddRange(
        [
            .. CalendarChoice(state, calendars ?? [], s.Calendar),
            focusDate ? new FormControl("date", "entry.date", state, ControlKind.Date, start: s.Date).Required().Autofocus() : new FormControl("date", "entry.date", state, ControlKind.Date, start: s.Date).Required(),
            new FormControl("endDate", "entry.end_date", state, ControlKind.Date, start: s.EndDate),          // empty = the day of the date
            new FieldPair(
                new FormControl("start", "entry.start", state, ControlKind.Time, start: s.Start),
                new FormControl("end", "entry.end", state, ControlKind.Time, start: s.End)),
            new FormSwitch("allDay", "entry.all_day", state, s.AllDay),
            new FormSelect("repeat", "entry.repeat", state, repeats, s.Repeat),
            new FieldPair(
                new FormControl("every", "entry.repeat.every", state, ControlKind.Number, 2, s.Every),
                new FormSelect("unit", "entry.repeat.unit", state, Units, s.Unit)),
            new FormControl("until", "entry.repeat.until", state, ControlKind.Date, start: s.Until),
            new FormControl("place", "entry.location", state, maxLength: EntryRules.MaxLocation, start: s.Place).Hints("off"),
            .. ReminderRows(state, set, s),
            new FormSelect("color", "entry.color", state, Colours, s.Color),
            new FormControl("notes", "entry.notes", state, ControlKind.Multiline, EntryRules.MaxNotes, s.Notes),
            new FormSwitch("busy", "entry.busy", state, s.Busy),
            .. kindChoice ? [new FormSelect("kind", "entry.kind", state, Kinds, s.Kind)] : Array.Empty<IComponent>(),
            .. sendRef is null ? Array.Empty<IComponent>() : [new HiddenField("ref", sendRef), new Button("entry.todo.send", ButtonKind.Quiet) { FormId = Id, Name = "act", Value = "todo", IconName = Ic.Check }],
        ]);
        return [.. list];
    }

    /// <summary>
    /// The reminders as rows, one select each (up to five); "add" asks the server for one more row, so it works without script. A row set to "none" is left out on saving.
    /// </summary>
    private static IComponent[] ReminderRows(FormState state, TextSet set, Sheet s)
    {
        var values = s.Remind.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var rows = Math.Clamp(Math.Max(values.Length, s.RemindRows), 1, EntryRules.MaxReminders);
        var list = new List<IComponent>(rows + 2);
        for (var i = 0; i < rows; i++)
        {
            var value = i < values.Length ? values[i] : "";
            var choices = new List<Choice> { new("", "entry.remind.none"), new("0", "entry.remind.0"), new("10", "entry.remind.10"), new("30", "entry.remind.30"), new("60", "entry.remind.60"), new("1440", "entry.remind.1440") };
            if (!Reminders.Contains(value)) choices.Add(new Choice(value, "", Text: DateWords.Say(set, "entry.remind.minutes", ("n", value))));
            list.Add(new FormSelect("remind" + i.ToString(CultureInfo.InvariantCulture), i == 0 ? "entry.remind" : "entry.remind.more", state, [.. choices], value));
        }
        list.Add(new HiddenField("remindRows", rows.ToString(CultureInfo.InvariantCulture)));
        if (rows < EntryRules.MaxReminders) list.Add(new Button("entry.remind.add", ButtonKind.Quiet) { FormId = Id, Name = "act", Value = "remind", IconName = Ic.Plus, NoValidate = true });
        return [.. list];
    }

    /// <summary>The sheet with one more reminder row.</summary>
    public static Sheet MoreReminders(Sheet s) => s with { RemindRows = Math.Min(Math.Max(s.RemindRows, s.Remind.Split(',', StringSplitOptions.RemoveEmptyEntries).Length) + 1, EntryRules.MaxReminders) };

    /// <summary>
    /// What the sheet says, as the input of the service: the date and the times are the person's, in their plan zone; an all-day entry is the whole local day. A date or a time that is not one is named at its field (FORM-02); whether
    /// the end is after the start is the service's to say. <paramref name="oneOnly"/>: the values of a single occurrence, which does not repeat. <paramref name="keepRule"/>: the rule the entry has stays as it is.
    /// </summary>
    public static (EntryInput? Input, Error? Error) Read(Sheet s, TimeZoneInfo zone, bool kindChoice, bool oneOnly = false)
    {
        var v = new Validator();
        var date = Days.Parse(s.Date);
        if (date is null) v.Fail("date", string.IsNullOrWhiteSpace(s.Date) ? Validator.Required : Validator.NotValid);
        var last = string.IsNullOrWhiteSpace(s.EndDate) ? date?.AddDays(s.Span) : Days.Parse(s.EndDate);          // the last day; empty is the day of the date (of a copy: as many days as the original)
        if (last is null) { if (date is not null || !string.IsNullOrWhiteSpace(s.EndDate)) v.Fail("endDate", Validator.NotValid); }
        else if (date is { } first && last < first) v.Fail("endDate", EntryRules.EndBeforeStart);
        DateTimeOffset start = default, end = default;
        if (date is { } d && last is { } e)
        {
            if (s.AllDay) { start = Days.Start(d, zone); end = Days.Start(e.AddDays(1), zone); }
            else
            {
                var a = Time(v, "start", s.Start);
                var b = Time(v, "end", s.End);
                if (a is { } x && b is { } y) { start = DayPlanner.ToInstant(d, x, zone); end = DayPlanner.ToInstant(e, y, zone); }
            }
        }
        var reminders = new List<int>();
        foreach (var text in s.Remind.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var m)) reminders.Add(m);
            else v.Fail("remind0", Validator.NotValid);
        var recur = oneOnly || date is null ? null : Repeat(v, s, date.Value);
        if (v.Error is { } error) return (null, error);
        return (new EntryInput(s.Title, start.ToString("o", CultureInfo.InvariantCulture), end.ToString("o", CultureInfo.InvariantCulture), s.AllDay, s.Busy, kindChoice ? s.Kind : null, s.Place, s.Notes, s.Color, recur, null, [.. reminders])
        {
            CalendarId = Guid.TryParse(s.Calendar, out var calendar) ? calendar : null,
        }, null);
    }

    /// <summary>The rule the repeat fields say: "weekly" is on the weekday of the date, "monthly" on its day of the month; "custom" is every N days, weeks, months or years. "keep" gives null here (the service keeps the rule the entry has).</summary>
    private static string? Repeat(Validator v, Sheet s, DateOnly date)
    {
        var until = (DateOnly?)null;
        if (s.Repeat is not ("none" or "" or "keep") && !string.IsNullOrWhiteSpace(s.Until))
        {
            until = Days.Parse(s.Until);
            if (until is null) v.Fail("until", Validator.NotValid);
            else if (until < date) v.Fail("until", Validator.OutOfRange);
        }
        string freq; var interval = 1;
        switch (s.Repeat)
        {
            case "daily": freq = "DAILY"; break;
            case "weekly": freq = "WEEKLY"; break;
            case "monthly": freq = "MONTHLY"; break;
            case "yearly": freq = "YEARLY"; break;
            case "custom":
                if (!int.TryParse(s.Every, NumberStyles.None, CultureInfo.InvariantCulture, out interval) || interval is < 1 or > Recurrence.MaxInterval) { v.Fail("every", string.IsNullOrWhiteSpace(s.Every) ? Validator.Required : Validator.OutOfRange); return null; }
                freq = s.Unit switch { "day" => "DAILY", "week" => "WEEKLY", "month" => "MONTHLY", "year" => "YEARLY", _ => "" };
                if (freq.Length == 0) { v.Fail("unit", Validator.NotValid); return null; }
                break;
            default: return null;
        }
        return Recurrence.Format(new RecurRule(freq, interval, freq == "WEEKLY" ? [date.DayOfWeek] : [], until, null));
    }

    /// <summary>The repeat fields of an entry that has a rule: a preset when the rule is one, else "custom"; a rule the sheet cannot show (Google's own, a count, several weekdays) is "keep".</summary>
    public static (string Repeat, string Every, string Unit, string Until) Describe(TextSet set, string? recur, DateOnly day)
    {
        if (recur is null) return ("none", "2", "week", "");
        if (Recurrence.Parse(recur) is not { Count: null } r || r.Days.Count > 1) return ("keep", "2", "week", "");
        var until = r.Until is { } u ? Days.Iso(u) : "";
        if (r.Interval == 1 && (r.Freq != "WEEKLY" || r.Days.Count == 0 || r.Days[0] == day.DayOfWeek)) return (r.Freq.ToLowerInvariant(), "2", "week", until);
        return ("custom", r.Interval.ToString(CultureInfo.InvariantCulture), r.Freq switch { "DAILY" => "day", "WEEKLY" => "week", "MONTHLY" => "month", _ => "year" }, until);
    }

    /// <summary>The rule in words, for the line "recognised: ...".</summary>
    public static string RepeatWords(TextSet set, string recur)
    {
        if (Recurrence.Parse(recur) is not { } r) return DateWords.Plain(set, "entry.repeat.keep");
        if (r.Interval == 1) return DateWords.Plain(set, "entry.repeat." + r.Freq.ToLowerInvariant());
        return DateWords.Say(set, "entry.repeat.every_n", ("n", r.Interval.ToString(CultureInfo.InvariantCulture)), ("unit", DateWords.Plain(set, "entry.repeat.unit." + r.Freq switch { "DAILY" => "day", "WEEKLY" => "week", "MONTHLY" => "month", _ => "year" })));
    }

    /// <summary>The sheet with what a quick line said put in: title, day, times, all day, repeat. What the line does not name stays as it is.</summary>
    public static Sheet Apply(Sheet s, QuickResult q, TextSet set, DateOnly today)
    {
        var next = s with { Title = q.Title.Length > 0 ? q.Title : s.Title };
        if (q.Day is { } d) next = next with { Date = Days.Iso(d) };
        if (q.AllDay) next = next with { AllDay = true };
        else if (q.Start is { } a && q.End is { } b) next = next with { AllDay = false, Start = a.ToString("HH:mm", CultureInfo.InvariantCulture), End = b.ToString("HH:mm", CultureInfo.InvariantCulture) };
        if (q.Recur is not null)
        {
            var (repeat, every, unit, until) = Describe(set, q.Recur, q.Day ?? Days.Parse(s.Date) ?? today);
            next = next with { Repeat = repeat, Every = every, Unit = unit, Until = until };
        }
        return next;
    }

    /// <summary>"Fri Dec 11, 15:00-16:00, every week" for the line under the title.</summary>
    public static string Recognised(TextSet set, QuickResult q)
    {
        var parts = new List<string>();
        if (q.Day is { } d) parts.Add(DateWords.WeekdayShort(set, d));
        if (q.AllDay) parts.Add(DateWords.Plain(set, "day.all_day"));
        else if (q.Start is { } a && q.End is { } b) parts.Add(a.ToString("HH:mm", CultureInfo.InvariantCulture) + "–" + b.ToString("HH:mm", CultureInfo.InvariantCulture));
        if (q.Recur is not null) parts.Add(RepeatWords(set, q.Recur));
        return string.Join(", ", parts);
    }

    private static TimeOnly? Time(Validator v, string field, string text)
    {
        if (TimeOnly.TryParse(text, CultureInfo.InvariantCulture, out var t)) return t;
        v.Fail(field, string.IsNullOrWhiteSpace(text) ? Validator.Required : Validator.NotValid);
        return null;
    }

    /// <summary>"HH:mm" of an instant in the person's zone, for a time field.</summary>
    public static string Clock(DateTimeOffset instant, TimeZoneInfo zone) => TimeZoneInfo.ConvertTime(instant, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    public static DateOnly LocalDay(DateTimeOffset instant, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    /// <summary>
    /// The occurrence of a series that a link means: the one on the date <c>on</c>, else the first the series has. Null when there is none (a date that is no occurrence, a series that is over): the page is not found. A single entry is itself.
    /// </summary>
    public static EntryDto? Occurrence(EntryDto e, string? on, TimeZoneInfo zone)
    {
        if (e.Recur is null || e.Zone is null) return e;
        var date = Days.Parse(on) ?? LocalDay(e.Start, zone);
        var first = Recurrence.On(e.Start, e.End, e.AllDay, e.Zone, e.Recur, e.Exdates ?? [], date);
        if (first is null && on is null)
            first = Recurrence.Expand(e.Start, e.End, e.AllDay, e.Zone, e.Recur, e.Exdates ?? [], e.Start.AddDays(-1), e.Start.AddYears(5), 1).FirstOrDefault();
        return first is null ? null : e with { Start = first.Start, End = first.End, SeriesId = e.Id, OccurrenceDate = first.Date };
    }

    public static string OnQuery(EntryDto e) => e.OccurrenceDate is { } d ? "?on=" + Days.Iso(d) : "";

    public static DialogCard Dialog(string titleKey, string closeHref, string action, FormState state, string saveKey, IComponent[] fields, IComponent[] before, IComponent[] start, bool askGuests = false) =>
        new(titleKey, closeHref,
            [.. before, .. askGuests ? new IComponent[] { new Notice("warn", new T("entry.guests_ask")) } : [], new Form(action, fields) { Id = Id }],
            start,
            [new LinkButton(closeHref, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, .. askGuests ? GuestButtons(ButtonKind.Primary) : [new Button(saveKey, ButtonKind.Primary) { FormId = Id, IconName = Ic.Check }]]);

    /// <summary>The two answers for an entry with guests (rule E): inform them, or change without telling them. Neither is chosen for the person.</summary>
    public static IComponent[] GuestButtons(ButtonKind kind) =>
        [new Button("entry.guests_silent", ButtonKind.Outline) { FormId = Id, Name = "notify", Value = "none" },
         new Button("entry.guests_tell", kind) { FormId = Id, Name = "notify", Value = "all", IconName = Ic.Check }];

    /// <summary>The answer of a form to the guests' question, or none.</summary>
    public static string? Notify(FormData form) => form.Get("notify") is "all" or "none" ? form.Get("notify") : null;
}

/// <summary>
/// The small dialog of a new entry (pattern sheet P2, UI-22): title, day, from/to and all day, nothing else. "More options" leads to the full page <see cref="EntryNewPage"/> (repeat, place, reminder, colour, note, kind) with the same view
/// (<c>from</c>) and the day. It reads the title as a quick line the same way the full page does. A dialog with script, a page without.
/// </summary>
[Page("/entries/quick", "entries.write")]
[Budget(Calls = 3, Trips = 6)]          // the plan settings, then the calendars (the store of the Google package opens a connection of its own)
public sealed class EntryQuickPage(ReadPlanSettings readSettings, ReadCalendars readCalendars, AddEntry add, TextCatalog texts, TimeProvider clock) : Page
{
    private List<CalendarDto> _calendars = [];
    private TextSet _texts = TextSet.Empty;
    private DateOnly _day;
    private string? _from;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _from = FromView.Of(c);
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _day = Days.Parse(c.Query("day")) ?? Days.Today(clock, Days.Zone(settings.Value.Zone));
        if ((await c.Run(readCalendars, new None())) is { Ok: true } calendars) _calendars = EntryForm.Writable(calendars.Value);
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) return PageResult.Fail(settings.Error!);
        var zone = Days.Zone(settings.Value.Zone);
        var today = Days.Today(clock, zone);
        _from = FromView.Of(c, form);
        var typed = Sheet.FromForm(form);
        var quick = QuickEntry.Parse(typed.Title, Days.Parse(typed.Date) ?? today);
        var fresh = EntryForm.New(_texts, Days.Parse(typed.Date) ?? today);
        var sheet = fresh with { Title = typed.Title, Date = typed.Date, EndDate = typed.EndDate, Start = typed.Start, End = typed.End, AllDay = typed.AllDay, Calendar = typed.Calendar };
        // the line is read now when the fields were not touched ("Dentist Fri 3 pm" and Save is enough)
        if (quick.Recognised && sheet with { Title = "" } == fresh with { Title = "", Date = sheet.Date, Calendar = sheet.Calendar }) sheet = EntryForm.Apply(sheet, quick, _texts, today);
        var (input, error) = EntryForm.Read(sheet, zone, kindChoice: true);
        if (input is null) return PageResult.From(error!);
        var result = await c.Run(add, AddEntryInput.From(input));
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(result.Error!) : PageResult.Again(result.Error!);
        return PageResult.Redirect(_from ?? "/", "entry.added");
    }

    public override void Define(PageBody page)
    {
        var close = _from ?? CalendarViews.Url(CalView.Day, _day);
        var s = EntryForm.New(_texts, _day);
        var full = FromView.Add("/entries/new?day=" + Days.Iso(_day), _from);
        // "More options" is a quiet button at the start of the foot: base dev.74 keeps a foot with start buttons in one row at 375 (decision 527); on a phone it shows as its icon.
        IComponent[] fields =
        [
            new FormControl("title", "entry.title", Form, maxLength: 200, start: s.Title).Required().Hints("off"),
            new FormControl("date", "entry.date", Form, ControlKind.Date, start: s.Date).Required(),
            new FieldPair(new FormControl("start", "entry.start", Form, ControlKind.Time, start: s.Start), new FormControl("end", "entry.end", Form, ControlKind.Time, start: s.End)),
            new FormSwitch("allDay", "entry.all_day", Form, s.AllDay),
            .. EntryForm.CalendarChoice(Form, _calendars, EntryForm.StartCalendar(_calendars)),
            .. FromView.Hidden(_from),
        ];
        page.Title("entry.new").AddDialog(new DialogCard("entry.new", close, [new Form("/entries/quick?day=" + Days.Iso(_day), fields) { Id = EntryForm.Id }],
            [new LinkButton(full, "entry.more_options", ButtonKind.Quiet) { IconName = Ic.Sliders }],
            [new LinkButton(close, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, new Button("entry.add", ButtonKind.Primary) { FormId = EntryForm.Id, IconName = Ic.Check }], 's'));
    }
}

/// <summary>
/// "New entry" as a dialog page, also the copy of an entry (<c>?copy={id}</c>, the sheet's "Duplicate"): filled with the same values, only the date is to be chosen, and nothing is saved before the person says so. A repeat is copied, guests never
/// (the app keeps none). The title line (it can be read as a quick entry), time, repeat, place, reminder, colour, note. It is written into the own calendar (a person without Google gets the error "Connect Google first" at the top of the form).</summary>
[Page("/entries/new", "entries.write")]
[Budget(Calls = 5, Trips = 10)]          // can a task be sent, the plan settings, the entry to copy, the calendars (the store of the Google package opens a connection of its own)
public sealed class EntryNewPage(ReadPlanSettings readSettings, ReadEntry read, ReadCalendars readCalendars, AddEntry add, SendAsTask sendTask, CanSendTask canSend, TextCatalog texts, TimeProvider clock) : Page
{
    private List<CalendarDto> _calendars = [];
    private TextSet _texts = TextSet.Empty;
    private DateOnly _day;
    private IReadOnlyList<CalendarDto> _all = [];
    private Sheet? _sheet;                  // set by "Read the line": the form shows the values the line gave
    private string? _recognised;
    private string? _from;                  // the view the sheet was opened from (FromView)
    private Guid? _copy;                    // the entry this sheet is a copy of
    private int _span;                      // of a copy: how many days it goes on after its first
    private string? _sendRef;               // the sheet's own id for "As a task to To-Do" (null: the button is not offered); a repeat of the same press answers the same item

    private async ValueTask OfferTaskAsync(PageContext c, string? keep = null)
    {
        if (c.Allows("entries.write") && (await c.Run(canSend, new None())) is { Ok: true, Value: true }) _sendRef = keep is { Length: > 0 } && Guid.TryParseExact(keep, "D", out _) ? keep : Guid.NewGuid().ToString("D");
    }

    /// <summary>The sheet of a new entry with the values of one of the person's own (another person's is not found): all but the date.</summary>
    private async ValueTask LoadCopyAsync(PageContext c, Guid id, TimeZoneInfo zone)
    {
        var read_ = await c.Run(read, id);
        if (!read_.Ok) { c.Fail(read_.Error!); return; }
        if (read_.Value.Readonly || EntryForm.Occurrence(read_.Value, c.Query("on"), zone) is not { } e) { c.Fail(Error.NotFound()); return; }
        var first = EntryForm.LocalDay(e.Start, zone);
        var last = EntryForm.LocalDay(e.AllDay ? e.End.AddDays(-1) : e.End, zone);
        var (repeat, every, unit, until) = EntryForm.Describe(_texts, e.Recur, first);
        var writable = e.CalendarId is { } current ? [.. _calendars.Concat(_all.Where(x => x.Id == current && x.IsOwn)).DistinctBy(x => x.Id)] : _calendars;          // the calendar of the original, when it can be written
        _calendars = writable;
        _copy = id;
        _span = Math.Clamp(last.DayNumber - first.DayNumber, 0, EntryRules.MaxEntryDays);
        _sheet = new Sheet(e.Title ?? "", "", "", EntryForm.Clock(e.Start, zone), EntryForm.Clock(e.End, zone), e.AllDay, e.Busy, Rail.IsBlock(e) ? "event" : e.Kind, repeat, every, unit, until, e.Location ?? "",
            string.Join(',', e.Reminders ?? []), e.Color ?? "", e.Notes ?? "", "this", EntryForm.StartCalendar(writable, e.CalendarId), Span: _span);
    }

    private async ValueTask LoadCalendarsAsync(PageContext c)
    {
        if ((await c.Run(readCalendars, new None())) is { Ok: true } calendars) (_all, _calendars) = (calendars.Value, EntryForm.Writable(calendars.Value, theirs: true));
    }

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        await OfferTaskAsync(c);
        _from = FromView.Of(c);
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _day = Days.Parse(c.Query("day")) ?? Days.Today(clock, Days.Zone(settings.Value.Zone));
        await LoadCalendarsAsync(c);
        if (Guid.TryParse(c.Query("copy"), out var of)) { await LoadCopyAsync(c, of, Days.Zone(settings.Value.Zone)); return; }
        if (c.Query("title") is { Length: > 0 } typed) _sheet = EntryForm.New(_texts, _day) with { Title = typed.Length > 200 ? typed[..200] : typed };          // what was typed in the words field, when there is no AI
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);          // a post does not run Load, and the date field is written in the page's language
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) return PageResult.Fail(settings.Error!);
        var zone = Days.Zone(settings.Value.Zone);
        var today = Days.Today(clock, zone);
        _from = FromView.Of(c, form);
        var sheet = Sheet.FromForm(form);
        var quick = QuickEntry.Parse(sheet.Title, Days.Parse(sheet.Date) ?? today);
        var fresh = EntryForm.New(_texts, Days.Parse(sheet.Date) ?? today);
        await OfferTaskAsync(c, form.Get("ref"));
        await LoadCalendarsAsync(c);
        if (Guid.TryParse(form.Get("copy"), out var of)) { _copy = of; _span = sheet.Span; }
        if (form.Get("act") == "remind")
        {
            _sheet = EntryForm.MoreReminders(sheet);
            _day = Days.Parse(sheet.Date) ?? today;
            return PageResult.Render();
        }
        if (form.Get("act") == "read")
        {
            // the line is read and the fields are filled; nothing is saved
            _sheet = quick.Recognised ? EntryForm.Apply(sheet, quick, _texts, today) : sheet;
            _recognised = quick.Recognised ? EntryForm.Recognised(_texts, quick) : null;
            _day = Days.Parse(_sheet.Date) ?? today;
            return PageResult.Render();
        }
        // saved straight from the line: when the fields were not touched, the line is read now (so "Dentist Fri 3 pm" and Save is enough)
        if (_copy is null && quick.Recognised && sheet with { Title = "", Scope = "", Calendar = "", RemindRows = 1 } == fresh with { Title = "", Scope = "", Date = sheet.Date }) sheet = EntryForm.Apply(sheet, quick, _texts, today);
        if (form.Get("act") == "todo")
        {
            // no time: the line goes to To-Do as a task on the day of the sheet, never with a time, whatever the time fields hold; nothing is made here
            var day = Days.Parse(sheet.Date);
            var due = new Validator();
            if (day is null) due.Fail("date", string.IsNullOrWhiteSpace(sheet.Date) ? Validator.Required : Validator.NotValid);
            if (due.Error is { } wrong) return PageResult.From(wrong);
            var sent = await c.Run(sendTask, new TaskSendInput(sheet.Title, Days.Iso(day!.Value), null, sheet.Notes, form.Get("ref")));
            if (!sent.Ok) return sent.Error!.Fields is { Count: > 0 } ? PageResult.From(sent.Error!) : PageResult.Again(sent.Error!);
            return PageResult.Redirect(_from ?? "/", "entry.todo.sent");
        }
        var (input, error) = EntryForm.Read(sheet, zone, kindChoice: true);
        if (input is null) return PageResult.From(error!);
        if (_copy is { } source && sheet.Repeat == "keep")
        {
            // a rule the sheet cannot show is read from the original again; an end that is before the new date is left out
            var original = await c.Run(read, source);
            if (!original.Ok) return PageResult.Fail(original.Error!);
            input = input with { Recur = CopyRule(original.Value.Recur, Days.Parse(sheet.Date)!.Value) };
        }
        var result = await c.Run(add, AddEntryInput.From(input));
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(result.Error!) : PageResult.Again(result.Error!);
        return PageResult.Redirect(_from ?? "/", "entry.added");
    }

    private static string? CopyRule(string? rule, DateOnly date) => rule is null ? null : string.Join(';', rule.Split(';')
        .Where(p => !(p.StartsWith("UNTIL=", StringComparison.Ordinal) && DateOnly.TryParseExact(p[6..Math.Min(p.Length, 14)], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var u) && u < date)));

    public override void Define(PageBody page)
    {
        var close = _from ?? CalendarViews.Url(CalView.Day, _day);
        var sheet = _sheet ?? EntryForm.New(_texts, _day);
        if (sheet.Calendar.Length == 0) sheet = sheet with { Calendar = EntryForm.StartCalendar(_calendars) };
        IComponent[] copy = _copy is { } of ? [new HiddenField("copy", of.ToString("D")), new HiddenField("span", _span.ToString(CultureInfo.InvariantCulture))] : [];
        page.Title("entry.new").AddDialog(EntryForm.Dialog("entry.new", close, "/entries/new?day=" + Days.Iso(_day), Form, _copy is null ? "entry.add" : "common.save",
            [.. EntryForm.Fields(Form, _texts, sheet, kindChoice: true, keepRepeat: sheet.Repeat == "keep", scopes: null, isNew: true, _recognised, sendRef: _copy is null ? _sendRef : null, calendars: _calendars, focusDate: _copy is not null), .. copy, .. FromView.Hidden(_from)], [], []));
    }
}

/// <summary>
/// An entry opened: what it is and when, for a block of a routine or task the buttons "Done", "Skip" and "Open again", and, for what the person may change (an entry of their own calendars, a block), the form to change it and the way to delete it.
/// What is only read is shown and never changed, with the reason. An entry that repeats is opened on one date: the sheet changes this one, this and all following, or all. An entry with guests asks what they are told before anything is sent.
/// </summary>
[Page("/entries/{id:guid}", "entries.read")]
[Budget(Calls = 6, Trips = 16)]          // the plan settings, the entry, the calendars (a connection of the Google store), its series (a read of the series at Google), whether writing keeps failing
public sealed class EntryPage(ReadEntry read, ReadEntryFailing readFailing, ReadPlanSettings readSettings, ReadCalendars readCalendars, ReadSeries readSeries, MoveEntry move, MoveOccurrence moveOne, ChangeSeries changeSeries, TextCatalog texts) : Page
{
    private List<CalendarDto> _calendars = [];
    private CalendarDto? _calendar;
    private SeriesFacts? _facts;
    private Sheet? _sheet;                  // set when the person asked for another reminder row, or is asked about the guests
    private TextSet _texts = TextSet.Empty;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private EntryDto _entry = default!;
    private DateOnly _day;
    private bool _canWrite, _failing, _askGuests;
    private string? _from;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("entries.write");
        _from = FromView.Of(c);
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _zone = Days.Zone(settings.Value.Zone);
        var entry = await c.Run(read, c.RouteGuid("id") ?? Guid.Empty);
        if (!entry.Ok) { c.Fail(entry.Error!); return; }
        if (EntryForm.Occurrence(entry.Value, c.Query("on"), _zone) is not { } occurrence) { c.Fail(Error.NotFound()); return; }
        _entry = occurrence;
        _day = EntryForm.LocalDay(_entry.Start, _zone);
        if (_entry.Mine && !Rail.IsBlock(_entry) && _entry.CalendarId is { } current && (await c.Run(readCalendars, new None())) is { Ok: true } calendars)
        {
            _calendar = calendars.Value.FirstOrDefault(x => x.Id == current);
            if (Editable && !_entry.Foreign) _calendars = EntryForm.Writable(calendars.Value, current);          // an entry of a Google calendar is not moved to another one here
        }
        if (Editable && IsSeries && await c.Run(readSeries, _entry.Id) is { Ok: true } facts) _facts = facts.Value;
        if (_entry.Pending && _entry.Mine) _failing = (await c.Run(readFailing, _entry.Id)) is { Ok: true, Value: true };          // F37: written to Google has failed again and again
    }

    private bool Editable => _canWrite && _entry.Mine && !_entry.Readonly && !(_entry.Foreign && _entry.Recur is not null);
    /// <summary>A date of a series: of the app's own (expanded here) or of a Google calendar of the person's own (Google's dates).</summary>
    private bool IsSeries => _entry.SeriesId is not null || _entry.Foreign && _entry.GoogleSeries is not null;

    /// <summary>What the sheet offers for a series. A rule the app cannot read exactly, or a series it could not read now: only this date.</summary>
    private string[]? Scopes() => !IsSeries ? null
        : _facts is not { Exact: true } facts ? ["this"]
        : !_entry.Foreign && facts.Guests > 0 ? ["all"]          // one date of the app's series with guests would lose them
        : facts.NoFollowing is null ? ["this", "following", "all"] : ["this", "all"];

    /// <summary>The repeat fields as the sheet starts with them: what "unchanged" means when the form comes back.</summary>
    private (string Repeat, string Every, string Unit, string Until) Repeating(string? rule, DateOnly day) => EntryForm.Describe(_texts, rule, day);

    private static bool SameRepeat(Sheet s, (string Repeat, string Every, string Unit, string Until) start) =>
        s.Repeat == start.Repeat && (s.Repeat is "none" or "keep" || s.Until == start.Until && (s.Repeat != "custom" || s.Every == start.Every && s.Unit == start.Unit));

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        await Load(c);          // a post does not run it: the entry, its calendar and its series are read again
        if (_entry is null) return PageResult.Fail(Error.NotFound());
        var id = _entry.Id;
        var sheet = Sheet.FromForm(form);
        if (form.Get("act") == "remind")
        {
            _sheet = EntryForm.MoreReminders(sheet);
            return PageResult.Render();
        }
        if (!Editable) return PageResult.Fail(Error.Conflict("entry.read_only", "This entry cannot be changed here."));
        var notify = EntryForm.Notify(form);
        var scope = Scopes() is { } offered ? offered.Contains(sheet.Scope) ? sheet.Scope : offered[0] : "this";
        var oneOnly = IsSeries && scope == "this";
        var rule = _entry.Foreign ? _facts?.Rule : _entry.Recur;
        var unchanged = SameRepeat(sheet, Repeating(rule, _day));
        if (oneOnly && !unchanged) { var v = new Validator(); v.Fail("repeat", "series"); return PageResult.From(v.Error!); }          // a repeat is the series', not one date's
        var occurrence = _entry.OccurrenceDate;
        if (!_entry.Foreign && IsSeries && scope == "all" && Days.Parse(sheet.Date) is { } shown)
        {
            // all of the series: the date field moves the whole series by as many days as it moved this occurrence
            var shift = shown.DayNumber - occurrence!.Value.DayNumber;
            var span = Days.Parse(sheet.EndDate) is { } shownEnd ? shownEnd.DayNumber - shown.DayNumber : 0;          // the end date moves with it: the entry keeps its length in days
            var current = await c.Run(read, id);
            if (!current.Ok) return PageResult.Fail(current.Error!);
            var moved = EntryForm.LocalDay(current.Value.Start, _zone).AddDays(shift);
            sheet = sheet with { Date = Days.Iso(moved), EndDate = string.IsNullOrWhiteSpace(sheet.EndDate) ? "" : Days.Iso(moved.AddDays(span)) };
        }
        var (input, error) = EntryForm.Read(sheet, _zone, kindChoice: !Rail.IsBlock(_entry), oneOnly || _entry.Foreign && unchanged);
        if (input is null) return PageResult.From(error!);
        var change = new MoveEntryInput(id, input.Title, input.Start, input.End, input.AllDay, input.Busy, input.Kind, input.Location, input.Notes, input.Color, input.Recur, null, input.Reminders) { CalendarId = input.CalendarId, Notify = notify };
        Error? failed;
        if (_entry.Foreign)
            failed = IsSeries && !oneOnly || !IsSeries && !unchanged && input.Recur is not null
                ? (await c.Run(changeSeries, new SeriesChangeInput(id, IsSeries ? scope : "all", input, KeepRepeat: unchanged, Notify: notify))).Error
                : (await c.Run(move, change with { Recur = null, CalendarId = null })).Error;
        else if (oneOnly) failed = (await c.Run(moveOne, new MoveOccurrenceInput(new OccurrenceRef(id, Days.Iso(occurrence!.Value)), input))).Error;
        else if (IsSeries && scope == "following") failed = (await c.Run(changeSeries, new SeriesChangeInput(id, "following", input, KeepRepeat: unchanged, Days.Iso(occurrence!.Value), notify))).Error;
        else failed = (await c.Run(move, change with { KeepRepeat = sheet.Repeat == "keep" })).Error;
        if (failed is { Code: "entry.ask_guests" })
        {
            _askGuests = true;
            _sheet = Sheet.FromForm(form);          // as it was typed; the two answers post it again
            return PageResult.Render();
        }
        if (failed is not null) return failed.Fields is { Count: > 0 } ? PageResult.From(failed) : PageResult.Again(failed);
        return PageResult.Redirect(FromView.Of(c, form) ?? "/", "entry.saved");
    }

    /// <summary>Why the entry is only shown: one sentence, and for a connection without the right to write, the way to give it.</summary>
    private IEnumerable<IComponent> Why(EntryDto e)
    {
        if (e.Origin == "fixed") yield return new Muted("entry.fixed");
        else if (e.Origin == "family") yield return new Muted("entry.family");
        else if (e.Foreign && e.Fixed is { } why) yield return new Muted("entry.why_" + why);
        else if (e.Foreign && e.Recur is not null) yield return new Muted("entry.waiting");
        else if (e.Readonly && _calendar is { Owned: true, MayWrite: false }) { yield return new Muted("entry.reconnect"); if (_canWrite) yield return SyncWords.Connect("google.again_go", _calendar.AccountId); }
        else if (e.Readonly && _calendar is { Owned: true, AppEdit: false }) yield return new Muted("entry.edit_off");
        else if (e.Readonly) yield return new Muted("entry.read_only");
    }

    public override void Define(PageBody page)
    {
        var e = _entry;
        var close = _from ?? CalendarViews.Url(CalView.Day, _day);
        var here = "/entries/" + e.Id.ToString("D");
        var query = EntryForm.OnQuery(e);
        var before = new List<IComponent>();
        before.Add(new El(Tag.P, new Say("entry.when", ("date", DateWords.Long(_texts, _day)), ("from", e.AllDay ? DateWords.Plain(_texts, "day.all_day") : EntryForm.Clock(e.Start, _zone)), ("to", e.AllDay ? DateWords.Plain(_texts, "day.all_day") : EntryForm.Clock(e.End, _zone)))).Class("muted"));
        if (Rail.IsBlock(e))
        {
            before.Add(new Muted("block.hint"));
            if (e.State != "planned") before.Add(new El(Tag.P, new Badge("block.state." + e.State, e.State == "done" ? "ok" : "warn")));
            if (_canWrite) before.Add(new El(Tag.Div, StateButtons(e, close)).Class("cluster"));
        }
        if (!Editable) before.AddRange(Why(e));
        if (e.Guests > 0) before.Add(new Muted(new Say("entry.guests", ("n", e.Guests.ToString(CultureInfo.InvariantCulture)))));
        if (e.Pinned && Editable && !e.Foreign) before.Add(new Muted("entry.pinned"));
        if (e.Pending) before.Add(_failing ? new Notice("warn", new T("entry.send_failed")) : new Muted("entry.waiting"));

        if (!Editable)
        {
            if (e.Location is { Length: > 0 } place) before.Add(new El(Tag.P, new Text(place)).Class("muted"));
            if (e.Notes is { Length: > 0 } note) before.Add(new El(Tag.P, new Text(note)).Class("muted"));
            page.Title("entry.details").AddDialog(new DialogCard("entry.details", close,
                [new El(Tag.H2, new Text(Rail.Title(_texts, e))).Class("ct"), .. before], [], [new LinkButton(close, "entry.close", ButtonKind.Primary)]));
            return;
        }
        var isBlock = Rail.IsBlock(e);
        var scopes = Scopes();
        if (IsSeries)
        {
            if (_facts is null) before.Add(new Muted("entry.series_unread"));
            else if (!_facts.Exact) before.Add(new Muted("entry.series_inexact"));
            else if (!e.Foreign && _facts.Guests > 0) before.Add(new Muted("entry.series_guests"));
            else if (_facts.NoFollowing is { } no) before.Add(new Muted("entry.series_no_following_" + no));
            if (_facts is { Changed: true, Exact: true }) before.Add(new Muted("entry.series_lost"));
        }
        var (repeat, every, unit, until) = Repeating(e.Foreign ? _facts?.Rule : e.Recur, _day);
        // the entry's own first and last day: a single entry over several days opened from its second day keeps its start; an occurrence of a series is the shown day
        var series = e.SeriesId is not null;
        var sheet = new Sheet(e.Title ?? "", Days.Iso(series ? _day : EntryForm.LocalDay(e.Start, _zone)), Days.Iso(series ? _day.AddDays(EntryForm.LocalDay(e.AllDay ? e.End.AddDays(-1) : e.End, _zone).DayNumber - EntryForm.LocalDay(e.Start, _zone).DayNumber) : EntryForm.LocalDay(e.AllDay ? e.End.AddDays(-1) : e.End, _zone)), EntryForm.Clock(e.Start, _zone), EntryForm.Clock(e.End, _zone), e.AllDay, e.Busy, e.Kind, repeat, every, unit, until, e.Location ?? "",
            string.Join(',', e.Reminders ?? []), e.Color ?? "", e.Notes ?? "", scopes?[0] ?? "this", EntryForm.StartCalendar(_calendars, e.CalendarId));
        sheet = _sheet ?? sheet;
        page.Title("entry.edit").AddDialog(EntryForm.Dialog("entry.edit", close, here + query, Form, "common.save",
            [.. EntryForm.Fields(Form, _texts, sheet, kindChoice: !isBlock, keepRepeat: repeat == "keep", scopes, isNew: false, null, calendars: _calendars), .. FromView.Hidden(_from)],
            [new El(Tag.Div, [.. before]).Class("stack")], [DeleteButton(here, query, _from), .. isBlock ? Array.Empty<IComponent>() : [DuplicateButton(e, _from)]], _askGuests));
    }

    /// <summary>Opens the sheet of a new entry with these values; nothing is made here.</summary>
    private static IComponent DuplicateButton(EntryDto e, string? from) => new LinkButton(
        FromView.Add("/entries/new?copy=" + e.Id.ToString("D") + (e.OccurrenceDate is { } on ? "&on=" + Days.Iso(on) : ""), from), "entry.duplicate", ButtonKind.Quiet) { IconName = Ic.Copy, IconOnly = true, Dialog = true };

    /// <summary>A single entry without guests is deleted at once (a post, the toast has Undo, the bin keeps it 30 days: P4); one that repeats or has guests opens the small question as a dialog.</summary>
    private IComponent DeleteButton(string here, string query, string? from) => IsSeries || _entry.Guests > 0
        ? new LinkButton(FromView.Add(here + "/delete" + query, from), "common.delete", ButtonKind.QuietDanger) { IconName = Ic.Trash, IconOnly = true, Dialog = true }
        : new PostButton(here + "/delete", "common.delete") { Kind = ButtonKind.QuietDanger, Mini = false, IconName = Ic.Trash, IconOnly = true, Fields = from is null ? [] : [("from", from)] };

    private static IComponent[] StateButtons(EntryDto e, string next) => e.State == "planned"
        ? [new PostButton("/entries/" + e.Id.ToString("D") + "/state", "block.done") { Kind = ButtonKind.Primary, Mini = false, IconName = Ic.Check, Name = "state", Value = "done", Fields = [("next", next)] },
           new PostButton("/entries/" + e.Id.ToString("D") + "/state", "block.skip") { Kind = ButtonKind.Outline, Mini = false, Name = "state", Value = "skipped", Fields = [("next", next)] }]
        : [new PostButton("/entries/" + e.Id.ToString("D") + "/state", "block.reopen") { Kind = ButtonKind.Outline, Mini = false, IconName = Ic.Refresh, Name = "state", Value = "planned", Fields = [("next", next)] }];
}

/// <summary>
/// Deleting an entry (here and, through the outbox, at Google): a post deletes a single entry without guests at once (toast with Undo). For one that repeats this page is the small question "this one, this and all following, or all";
/// for one with guests it asks what they are told. "Cancel" leads back to the entry.
/// </summary>
[Page("/entries/{id:guid}/delete", "entries.write")]
[Budget(Calls = 4, Trips = 12)]
public sealed class EntryDeletePage(ReadEntry read, ReadPlanSettings readSettings, ReadSeries readSeries, DeleteEntry delete, DeleteOccurrence deleteOne, DeleteAsked deleteAsked, DeleteSeries deleteSeries) : Page
{
    private EntryDto _entry = default!;
    private SeriesFacts? _facts;
    private DateOnly _day;
    private string? _from;

    public override async ValueTask Load(PageContext c)
    {
        _from = FromView.Of(c);
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        var zone = Days.Zone(settings.Value.Zone);
        var entry = await c.Run(read, c.RouteGuid("id") ?? Guid.Empty);
        if (!entry.Ok) { c.Fail(entry.Error!); return; }
        if (EntryForm.Occurrence(entry.Value, c.Query("on"), zone) is not { } occurrence) { c.Fail(Error.NotFound()); return; }
        _entry = occurrence;
        _day = EntryForm.LocalDay(_entry.Start, zone);
        if (!IsSeries && _entry.Guests == 0) { c.Redirect(FromView.Add("/entries/" + _entry.Id.ToString("D"), _from)); return; }          // a single entry is deleted at once by a post; no question page
        if (IsSeries && await c.Run(readSeries, _entry.Id) is { Ok: true } facts) _facts = facts.Value;
    }

    private bool IsSeries => _entry.SeriesId is not null || _entry.Foreign && _entry.GoogleSeries is not null;
    private string[] Scopes() => _facts is { Exact: true } ? ["this", "following", "all"] : _entry.Foreign ? ["this"] : ["this", "all"];

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) return PageResult.Fail(settings.Error!);
        var zone = Days.Zone(settings.Value.Zone);
        var entry = await c.Run(read, c.RouteGuid("id") ?? Guid.Empty);
        if (!entry.Ok) return PageResult.Fail(entry.Error!);
        var occurrence = EntryForm.Occurrence(entry.Value, c.Query("on"), zone);
        if (occurrence is null) return PageResult.Fail(Error.NotFound());
        var id = entry.Value.Id;
        var series = occurrence.SeriesId is not null || occurrence.Foreign && occurrence.GoogleSeries is not null;
        var scope = series && form.Get("scope") is "following" or "all" ? form.Get("scope") : "this";
        var date = !occurrence.Foreign && occurrence.OccurrenceDate is { } on ? Days.Iso(on) : null;
        var notify = EntryForm.Notify(form);
        Error? error;
        if (series && scope != "this" && (occurrence.Foreign || scope == "following")) error = (await c.Run(deleteSeries, new SeriesDeleteInput(id, scope, date, notify))).Error;
        else if (series && scope == "this" && !occurrence.Foreign) error = occurrence.Guests > 0 && notify is not null ? (await c.Run(deleteAsked, new DeleteAskedInput(id, notify, date))).Error : (await c.Run(deleteOne, new OccurrenceRef(id, date!))).Error;
        else error = occurrence.Guests > 0 && notify is not null ? (await c.Run(deleteAsked, new DeleteAskedInput(id, notify))).Error : (await c.Run(delete, id)).Error;
        if (error is { Code: "entry.ask_guests" }) return PageResult.Redirect(FromView.Add("/entries/" + id.ToString("D") + "/delete" + EntryForm.OnQuery(occurrence), _from ?? FromView.Of(c, form)));          // no answer, no delete
        if (error is not null) return error.Fields is { Count: > 0 } ? PageResult.From(error) : PageResult.Again(error);
        var back = FromView.Of(c, form);
        var undo = FromView.Add("/entries/" + id.ToString("D") + "/undo" + (scope == "this" && date is not null ? "?on=" + date : ""), back);
        return PageResult.Redirect(back ?? "/", "entry.deleted", null, new HintAction(undo, "common.undo", Post: true));
    }

    public override void Define(PageBody page)
    {
        var here = "/entries/" + _entry.Id.ToString("D");
        var query = EntryForm.OnQuery(_entry);
        var back = FromView.Add(here + query, _from);
        var guests = _entry.Guests > 0 || _facts is { Guests: > 0 };
        var fields = new List<IComponent>(FromView.Hidden(_from));
        var body = new List<IComponent>(4);
        body.Add(new El(Tag.P, IsSeries ? new Say("entry.delete_series_text", ("title", _entry.Title ?? "")) : new Say("entry.delete_guests_text", ("title", _entry.Title ?? ""))));
        if (guests) body.Add(new Notice("warn", new T("entry.guests_ask")));
        if (IsSeries && _facts is null && _entry.Foreign) body.Add(new Muted("entry.series_unread"));
        else if (IsSeries && _facts is { Exact: false }) body.Add(new Muted("entry.series_inexact"));
        var buttons = new List<IComponent> { new LinkButton(back, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X } };
        if (guests)
        {
            if (IsSeries) fields.Add(new FormSelect("scope", "entry.scope", Form, [.. Scopes().Select(EntryForm.Scope)], "this"));
            buttons.AddRange(EntryForm.GuestButtons(ButtonKind.Danger));
        }
        else buttons.AddRange(Scopes().Select(s => (IComponent)new Button("entry.delete_" + s, ButtonKind.Danger) { FormId = EntryForm.Id, Name = "scope", Value = s, IconName = Ic.Trash }));
        body.Add(new Form(here + "/delete" + query, [.. fields]) { Id = EntryForm.Id });
        page.Title("entry.delete_title").AddDialog(new DialogCard("entry.delete_title", back, [.. body], [], [.. buttons]));
    }
}

/// <summary>"Undo" of the toast after a delete: the entry (or the date of "delete this one", or the series step) comes back, and the person goes back to the view (<c>from</c>). With guests it asks what they are told. A post with the form token; the service names the owner (DATA-03).</summary>
[Page("/entries/{id:guid}/undo", "entries.write", PostOnly = true, MaxBody = 4096)]
public sealed class UndoDeletePage(UndoDelete undo) : Page
{
    private bool _ask;
    private string _here = "/";

    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page)
    {
        if (!_ask) return;
        page.Title("entry.restore_title").AddDialog(new DialogCard("entry.restore_title", "/",
            [new Notice("warn", new T("entry.guests_ask")), new Form(_here, []) { Id = EntryForm.Id }], [],
            [new LinkButton("/", "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, .. EntryForm.GuestButtons(ButtonKind.Primary)]));
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(undo, new UndoDeleteInput(c.RouteGuid("id") ?? Guid.Empty, c.Query("on")) { Notify = EntryForm.Notify(form) });
        if (result.Error is { Code: "entry.ask_guests" }) { (_ask, _here) = (true, c.Here); return PageResult.Render(); }
        return result.Ok ? PageResult.Redirect(FromView.Parse(c.Query("from")) ?? "/", "entry.undone") : PageResult.From(result.Error!);
    }
}

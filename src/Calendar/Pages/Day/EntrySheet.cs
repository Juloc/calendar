using System.Globalization;
using Base.Core;
using Base.Ui;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

// The window of one entry (draft A the owner chose on 22 Dec): title, day and times, then one foldable row each for the calendar, the reminders, the repeat, the place, the note, colour and availability, and the kind (base's FoldRow;
// two columns from 900 px). Its fields, what they say to the services and the words of the closed rows. All of it works without script.

/// <summary>What the sheet holds, as text the way the fields have it (so a wrong value comes back as it was typed).</summary>
internal sealed record Sheet(string Title, string Date, string EndDate, string Start, string End, bool AllDay, bool Busy, string Kind, string Repeat, string Every, string Unit, string Until, string Place, string Remind, string Color, string Notes, string Scope, string Calendar = "", int RemindRows = 1, int Span = 0, bool ManyDays = false)
{
    /// <summary>The fields as posted. An end date and a span count only while "several days" is ticked (a hidden field is posted too).</summary>
    public static Sheet FromForm(FormData f) => new(f.Get("title"), f.Get("date"), f.Get("days") == "1" ? f.Get("endDate") : "", EntryForm.Written(f.Get("start")), EntryForm.Written(f.Get("end")), f.Get("allDay") == "1", f.Get("busy") == "1", f.Get("kind"), f.Get("repeat"), f.Get("every"), f.Get("unit"), f.Get("until"),
        f.Get("place"), string.Join(',', Enumerable.Range(0, EntryRules.MaxReminders).Select(i => f.Get("remind" + i)).Where(x => x.Length > 0)), f.Get("color"), f.Get("notes"), f.Get("scope"), f.Get("calendar"),
        int.TryParse(f.Get("remindRows"), NumberStyles.None, CultureInfo.InvariantCulture, out var rows) ? Math.Clamp(rows, 1, EntryRules.MaxReminders) : 1,
        f.Get("days") == "1" && int.TryParse(f.Get("span"), NumberStyles.None, CultureInfo.InvariantCulture, out var span) ? Math.Clamp(span, 0, EntryRules.MaxEntryDays) : 0, f.Get("days") == "1");

    /// <summary>The fields to post again, for a question in between.</summary>
    public IEnumerable<(string Name, string Value)> ToFields()
    {
        (string, string)[] plain =
        [
            ("title", Title), ("date", Date), ("endDate", EndDate), ("start", Start), ("end", End), ("kind", Kind), ("repeat", Repeat), ("every", Every), ("unit", Unit), ("until", Until), ("place", Place), ("color", Color), ("notes", Notes),
            ("calendar", Calendar), ("remindRows", RemindRows.ToString(CultureInfo.InvariantCulture)),
        ];
        foreach (var field in plain) yield return field;
        if (AllDay) yield return ("allDay", "1");
        if (Busy) yield return ("busy", "1");
        if (ManyDays) yield return ("days", "1");
        var i = 0;
        foreach (var minutes in Remind.Split(',', StringSplitOptions.RemoveEmptyEntries)) yield return ("remind" + i++.ToString(CultureInfo.InvariantCulture), minutes);
    }

    /// <summary>What a saved value would be: the same entry written twice compares equal.</summary>
    private (string, string, string, string, bool) When() =>
        (Date, ManyDays && EndDate.Length > 0 ? EndDate : Date, AllDay ? "" : Start, AllDay ? "" : End, AllDay);

    private string Reminded() => string.Join(',', Remind.Split(',', StringSplitOptions.RemoveEmptyEntries).Distinct().Order(StringComparer.Ordinal));

    private static string Words(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();

    /// <summary>Another calendar was chosen (no choice posted: none was offered).</summary>
    public bool OtherCalendar(Sheet was) => Calendar.Length > 0 && was.Calendar.Length > 0 && Calendar != was.Calendar;

    /// <summary>Guests would hear of it: the title, the time, the place or the repeat differ (rule E).</summary>
    public bool Tells(Sheet was, bool sameRepeat) => Words(Title) != Words(was.Title) || When() != was.When() || Words(Place) != Words(was.Place) || !sameRepeat;

    /// <summary>Anything of the entry differs from how the window was opened.</summary>
    public bool Changed(Sheet was, bool sameRepeat, bool kindChoice) =>
        Tells(was, sameRepeat) || Busy != was.Busy || kindChoice && Kind != was.Kind || Reminded() != was.Reminded() || Color != was.Color || Words(Notes) != Words(was.Notes) || OtherCalendar(was);
}

/// <summary>The form of an entry, shared by the page of a new one and the page of an existing one.</summary>
internal static class EntryForm
{
    public const string Id = "dialog-form";
    public static readonly string[] Reminders = ["", "0", "10", "30", "60", "1440"];          // the choices of one reminder; another value of an entry is offered beside them
    private static readonly Choice[] Kinds = [new("event", "entry.kind.event"), new("appointment", "entry.kind.appointment"), new("other", "entry.kind.other")];
    private static readonly Choice[] Repeats = [new("none", "entry.repeat.none"), new("daily", "entry.repeat.daily"), new("weekly", "entry.repeat.weekly"), new("monthly", "entry.repeat.monthly"), new("yearly", "entry.repeat.yearly"), new("custom", "entry.repeat.custom")];
    private static readonly Choice[] Units = [new("", "entry.repeat.unit.week"), new("day", "entry.repeat.unit.day"), new("month", "entry.repeat.unit.month"), new("year", "entry.repeat.unit.year")];
    private static readonly Choice[] Colours = [new("", "entry.color.none"), .. EntryRules.Colors.Select(c => new Choice(c, "entry.color." + c))];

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
    public static Sheet New(TextSet set, DateOnly day) => new("", Days.Iso(day), "", "09:00", "10:00", false, true, "event", "none", "", "", "", "", "", "", "", "this");

    /// <summary>What a window shows besides the values: the calendars it can choose from, the one it shows when it cannot, whether the title may be a line to read, and what stands open.</summary>
    public sealed record Shape(bool KindChoice, bool KeepRepeat, IReadOnlyList<CalendarDto> Calendars)
    {
        public CalendarDto? Held { get; init; }          // the calendar of an entry that cannot be moved
        public bool Reader { get; init; }          // a new entry: the title may be a whole line
        public string? Recognised { get; init; }
        public bool OpenReminders { get; init; }
        public bool FocusTitle { get; init; }
        public bool FocusDate { get; init; }
    }

    public static IComponent[] Fields(FormState state, TextSet set, Sheet s, Shape o)
    {
        var first = new List<IComponent>(8);
        var title = new FormControl("title", "entry.title", state, maxLength: 200, start: s.Title).Required().Hints("off").LabelHidden(o.Reader ? "entry.quick.placeholder" : null);
        if (o.FocusTitle) title.Autofocus();
        first.Add(title);
        if (o.Recognised is not null) first.Add(new Muted(new Say("entry.quick.recognised", ("what", o.Recognised))));
        first.Add(When(state, s, o.FocusDate));
        first.Add(new FieldPair(new FormSwitch("allDay", "entry.all_day", state, s.AllDay), new FormCheck("days", "entry.days", state, s.ManyDays)));
        first.Add(new ShownWhen(state, "days", ["1"], new FormControl("endDate", "entry.end_date", state, ControlKind.Date, start: s.EndDate)));
        var upper = new List<IComponent>(2);
        if (CalendarRow(state, s, o) is { } calendar) upper.Add(calendar);
        upper.Add(ReminderRow(state, set, s, o.OpenReminders));
        first.Add(new FoldRows([.. upper]));
        var lower = new List<IComponent>(5) { RepeatRow(state, set, s, o.KeepRepeat), PlaceRow(state, s), NotesRow(state, s), LookRow(state, set, s) };
        if (o.KindChoice)
            lower.Add(new FoldRow("entry.kind", new FormSelect("kind", "entry.kind", state, Kinds, s.Kind)) { Icon = Ic.Bookmark, Value = DateWords.Plain(set, "entry.kind." + (s.Kind.Length > 0 ? s.Kind : "event")), Live = true, State = state, Names = ["kind"] });
        return [new DialogCols([.. first], [new FoldRows([.. lower])]) { LateColumns = true }];
    }

    /// <summary>The day, from and to in one line; the times go away for a whole day.</summary>
    public static IComponent When(FormState state, Sheet s, bool focusDate = false)
    {
        var date = new FormControl("date", "entry.date", state, ControlKind.Date, start: s.Date).Required().LabelHidden();
        if (focusDate) date.Autofocus();
        // one line, as in the draft: the day as wide as it needs, the two times share the rest (a pair's equal halves are too narrow for "18:00" at 375 px)
        IComponent Half(string name, string label, string value) => new El(Tag.Div, Clock(state, name, label, value)).Class("grow");
        var times = new El(Tag.Div, Half("start", "entry.start", s.Start), Half("end", "entry.end", s.End)).Class("line");
        return new El(Tag.Div, new El(Tag.Div, date), new El(Tag.Div, new ShownWhen(state, "allDay", ["1"], times) { Not = true }).Class("grow")).Class("line");
    }

    /// <summary>A typed time: the browser's time control does not fit beside the date on a phone. The numeric keyboard has no colon, so "1830" is read too (<see cref="Written"/>).</summary>
    private static FormControl Clock(FormState state, string name, string label, string value) =>
        new FormControl(name, label, state, maxLength: 5, start: value).Hints("off", "numeric").LabelHidden();

    /// <summary>A typed time as the sheet writes it: "9", "930", "18.30" and "18:30" become "HH:mm"; anything else stays as typed and is refused at its field.</summary>
    public static string Written(string text)
    {
        var t = text.Trim().Replace('.', ':');
        var at = t.IndexOf(':', StringComparison.Ordinal);
        var (hours, minutes) = at >= 0 ? (t[..at], t[(at + 1)..]) : t.Length > 2 ? (t[..^2], t[^2..]) : (t, "00");
        return hours.Length is 1 or 2 && minutes.Length == 2 && int.TryParse(hours, NumberStyles.None, CultureInfo.InvariantCulture, out var h) && h < 24 && int.TryParse(minutes, NumberStyles.None, CultureInfo.InvariantCulture, out var m) && m < 60
            ? new TimeOnly(h, m).ToString("HH:mm", CultureInfo.InvariantCulture) : text;
    }

    private static IComponent? CalendarRow(FormState state, Sheet s, Shape o)
    {
        if (o.Calendars.Count > 1)
        {
            var chosen = o.Calendars.FirstOrDefault(c => c.Id.ToString("D") == s.Calendar) ?? o.Calendars[0];
            return new FoldRow("entry.calendar", CalendarChoice(state, o.Calendars, s.Calendar)) { Cat = chosen.Colour ?? 0, Value = chosen.Summary, Live = true, State = state, Names = ["calendar"] };
        }
        return o.Held is { } held ? new FoldRow("entry.calendar", new Muted("entry.calendar_stays")) { Cat = held.Colour ?? 0, Value = held.Summary } : null;
    }

    /// <summary>The reminders, one select each (up to five); "add" asks the server for one more, so it works without script. A select set to "none" is left out on saving.</summary>
    private static IComponent ReminderRow(FormState state, TextSet set, Sheet s, bool open)
    {
        var values = s.Remind.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var rows = Math.Clamp(Math.Max(values.Length, s.RemindRows), 1, EntryRules.MaxReminders);
        var list = new List<IComponent>(rows + 2);
        var names = new string[rows];
        for (var i = 0; i < rows; i++)
        {
            var value = i < values.Length ? values[i] : "";
            var choices = new List<Choice> { new("", "entry.remind.none"), new("0", "entry.remind.0"), new("10", "entry.remind.10"), new("30", "entry.remind.30"), new("60", "entry.remind.60"), new("1440", "entry.remind.1440") };
            if (!Reminders.Contains(value)) choices.Add(new Choice(value, "", Text: DateWords.Say(set, "entry.remind.minutes", ("n", value))));
            names[i] = "remind" + i.ToString(CultureInfo.InvariantCulture);
            list.Add(new FormSelect(names[i], i == 0 ? "entry.remind" : "entry.remind.more", state, [.. choices], value));
        }
        list.Add(new HiddenField("remindRows", rows.ToString(CultureInfo.InvariantCulture)));
        if (rows < EntryRules.MaxReminders) list.Add(new Button("entry.remind.add", ButtonKind.Quiet) { FormId = Id, Name = "act", Value = "remind", IconName = Ic.Plus, NoValidate = true });
        return new FoldRow("entry.remind", [.. list]) { Icon = Ic.Bell, Value = EntryWords.Reminders(set, values), Live = true, Open = open, State = state, Names = names };
    }

    private static IComponent RepeatRow(FormState state, TextSet set, Sheet s, bool keepRepeat) =>
        new FoldRow("entry.repeat",
            new FormSelect("repeat", "entry.repeat", state, keepRepeat ? [.. Repeats, new Choice("keep", "entry.repeat.keep")] : Repeats, s.Repeat),
            new FieldPair(new FormControl("every", "entry.repeat.every", state, ControlKind.Number, 2, s.Every), new FormSelect("unit", "entry.repeat.unit", state, Units, s.Unit)),
            new FormControl("until", "entry.repeat.until", state, ControlKind.Date, start: s.Until))
        { Icon = Ic.Refresh, Value = EntryWords.Repeat(set, s), EmptyKey = "entry.repeat.none", Live = true, State = state, Names = ["repeat", "every", "unit", "until"] };

    private static IComponent PlaceRow(FormState state, Sheet s)
    {
        var field = new FormControl("place", "entry.location", state, maxLength: EntryRules.MaxLocation, start: s.Place).Hints("off");
        return new FoldRow("entry.location", s.Place.Trim().Length > 0 ? [field, RouteButton(s.Place)] : [field]) { Icon = Ic.Globe, Value = s.Place, Live = true, State = state, Names = ["place"] };
    }

    /// <summary>"Route": the person's map app with the way to the place (Google Maps' general address, which a phone hands to its app). The place leaves the app only on this tap, in a new tab without a referrer; nothing of it is loaded in the page.</summary>
    public static IComponent RouteButton(string place) =>
        new LinkButton("https://www.google.com/maps/dir/?api=1&destination=" + Uri.EscapeDataString(place.Trim()), "entry.route", ButtonKind.Neutral) { IconName = Ic.External, NewTab = true };

    private static IComponent NotesRow(FormState state, Sheet s) =>
        new FoldRow("entry.notes", new FormControl("notes", "entry.notes", state, ControlKind.Multiline, EntryRules.MaxNotes, s.Notes))
        { Icon = Ic.Draft, Value = s.Notes, Live = true, State = state, Names = ["notes"] };

    private static IComponent LookRow(FormState state, TextSet set, Sheet s) =>
        new FoldRow("entry.look", new FormSelect("color", "entry.color", state, Colours, s.Color), new FormSwitch("busy", "entry.busy", state, s.Busy))
        { Icon = Ic.Sliders, Value = EntryWords.Look(set, s), Live = true, State = state, Names = ["color", "busy"] };

    /// <summary>The sheet with one more reminder row.</summary>
    public static Sheet MoreReminders(Sheet s) => s with { RemindRows = Math.Min(Math.Max(s.RemindRows, s.Remind.Split(',', StringSplitOptions.RemoveEmptyEntries).Length) + 1, EntryRules.MaxReminders) };

    /// <summary>The fields a refused value was named at are the service's names; the sheet's are these. A sentence about the whole time stands under the date: a time's own column is too narrow for it.</summary>
    public static Error AtFields(Error e)
    {
        if (e.Fields is not { Count: > 0 } fields) return e;
        var named = new Dictionary<string, string>(fields.Count);
        foreach (var (name, code) in fields)
            named[name switch { "location" => "place", "remind" => "remind0", "recur" => "repeat", "end" when code == EntryRules.EndBeforeStart || code == Validator.OutOfRange => "date", _ => name }] = code;
        return new Error(e.Kind, e.Code, e.Message, named);
    }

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
                freq = s.Unit switch { "day" => "DAILY", "" or "week" => "WEEKLY", "month" => "MONTHLY", "year" => "YEARLY", _ => "" };
                if (freq.Length == 0) { v.Fail("unit", Validator.NotValid); return null; }
                break;
            default: return null;
        }
        return Recurrence.Format(new RecurRule(freq, interval, freq == "WEEKLY" ? [date.DayOfWeek] : [], until, null));
    }

    /// <summary>The repeat fields of an entry that has a rule: a preset when the rule is one, else "custom"; a rule the sheet cannot show (Google's own, a count, several weekdays) is "keep". Only "custom" has a number and a unit (a week is the empty unit).</summary>
    public static (string Repeat, string Every, string Unit, string Until) Describe(TextSet set, string? recur, DateOnly day)
    {
        if (recur is null) return ("none", "", "", "");
        if (Recurrence.Parse(recur) is not { Count: null } r || r.Days.Count > 1) return ("keep", "", "", "");
        var until = r.Until is { } u ? Days.Iso(u) : "";
        if (r.Interval == 1 && (r.Freq != "WEEKLY" || r.Days.Count == 0 || r.Days[0] == day.DayOfWeek)) return (r.Freq.ToLowerInvariant(), "", "", until);
        return ("custom", r.Interval.ToString(CultureInfo.InvariantCulture), r.Freq switch { "DAILY" => "day", "WEEKLY" => "", "MONTHLY" => "month", _ => "year" }, until);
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

    public static DialogCard Dialog(string titleKey, string closeHref, string action, FormState state, string saveKey, IComponent[] fields, IComponent[] before, IComponent[] start) =>
        new(titleKey, closeHref,
            [.. before, new Form(action, [EnterSaves(), .. fields]) { Id = Id }],
            start,
            [new LinkButton(closeHref, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, new Button(saveKey, ButtonKind.Primary) { FormId = Id, IconName = Ic.Check }],
            'l');

    /// <summary>The first submit button of a form is what Enter presses, hidden or not: without it Enter would press "add a reminder" or "read the line".</summary>
    public static IComponent EnterSaves() => new El(Tag.Button).Set(Attr.Type, "submit").Flag(Attr.Hidden);

    /// <summary>The two answers for an entry with guests (rule E): inform them, or change without telling them. Neither is chosen for the person.</summary>
    public static IComponent[] GuestButtons(ButtonKind kind) =>
        [new Button("entry.guests_silent", ButtonKind.Outline) { FormId = Id, Name = "notify", Value = "none" },
         new Button("entry.guests_tell", kind) { FormId = Id, Name = "notify", Value = "all", IconName = Ic.Check }];

    /// <summary>The answer of a form to the guests' question, or none.</summary>
    public static string? Notify(FormData form) => form.Get("notify") is "all" or "none" ? form.Get("notify") : null;
}

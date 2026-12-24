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
// in every statement (DATA-03), so another person's id is "not found". The window and its fields are in EntrySheet.cs; all of it works without script.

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
        if (string.IsNullOrEmpty(raw) || raw.Length > 140 || !raw.StartsWith("/?", StringComparison.Ordinal)) return null;
        var q = QueryHelpers.ParseQuery(raw[1..]);
        if (Days.Parse(q.TryGetValue("date", out var d) ? d.ToString() : null) is not { } date) return null;
        var url = CalendarViews.Url(CalendarViews.Parse(q.TryGetValue("view", out var v) ? v.ToString() : null), date, q.ContainsKey("family"), CalendarViews.Days(q.TryGetValue("n", out var n) ? n.ToString() : null),
            q.TryGetValue("sel", out var sel) && Guid.TryParseExact(sel.ToString(), "D", out var chosen) ? chosen : null, Days.Parse(q.TryGetValue("on", out var on) ? on.ToString() : null));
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

/// <summary>
/// "New entry" as a dialog page, also the copy of an entry (<c>?copy={id}</c>, the sheet's "Duplicate"): filled with the same values, its date too (the person changes it), and nothing is saved before the person says so. A repeat is copied, guests never
/// (the app keeps none). The title line (it can be read as a quick entry), time, repeat, place, reminder, colour, note. It is written into the own calendar (a person without Google gets the error "Connect Google first" at the top of the form).</summary>
[Page("/entries/new", "entries.write")]
[Budget(Calls = 5, Trips = 10)]          // can a task be sent, the plan settings, the entry to copy, the calendars (the store of the Google package opens a connection of its own)
public sealed class EntryNewPage(ReadPlanSettings readSettings, ReadEntry read, ReadCalendars readCalendars, AddEntry add, SendAsTask sendTask, CanSendTask canSend, TextCatalog texts, TimeProvider clock) : Page
{
    private List<CalendarDto> _calendars = [];
    private TextSet _texts = TextSet.Empty;
    private DateOnly _day;
    private TimeOnly? _start;               // where a new entry of that day starts when nothing said a time
    private IReadOnlyList<CalendarDto> _all = [];
    private Sheet? _sheet;                  // set by "Read the line": the form shows the values the line gave
    private string? _recognised;
    private bool _openReminders;
    private string? _from;                  // the view the sheet was opened from (FromView)
    private Guid? _copy;                    // the entry this sheet is a copy of
    private int _span;                      // of a copy: how many days it goes on after its first
    private string? _sendRef;               // the sheet's own id for "As a task to To-Do" (null: the button is not offered); a repeat of the same press answers the same item

    private async ValueTask OfferTaskAsync(PageContext c, string? keep = null)
    {
        if (c.Allows("entries.write") && (await c.Run(canSend, new None())) is { Ok: true, Value: true }) _sendRef = keep is { Length: > 0 } && Guid.TryParseExact(keep, "D", out _) ? keep : Guid.NewGuid().ToString("D");
    }

    /// <summary>The sheet of a new entry with the values of one of the person's own (another person's is not found): all but the date.</summary>
    private async ValueTask LoadCopyAsync(PageContext c, Guid id, TimeZoneInfo zone, DateOnly? on)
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
        _day = on ?? first;          // a day in the address is the one asked for, else the original's
        _sheet = new Sheet(e.Title ?? "", Days.Iso(_day), "", EntryForm.Clock(e.Start, zone), EntryForm.Clock(e.End, zone), e.AllDay, e.Busy, Rail.IsBlock(e) ? "event" : e.Kind, repeat, every, unit, until, e.Location ?? "",
            string.Join(',', e.Reminders ?? []), e.Color ?? "", e.Notes ?? "", "this", EntryForm.StartCalendar(writable, e.CalendarId), Span: _span, ManyDays: _span > 0);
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
        var here = Days.Zone(settings.Value.Zone);
        _day = Days.Parse(c.Query("day")) ?? Days.Today(clock, here);
        _start = NewEntryTimes.Start(_day, clock.GetUtcNow(), here);
        await LoadCalendarsAsync(c);
        if (Guid.TryParse(c.Query("copy"), out var of)) { await LoadCopyAsync(c, of, Days.Zone(settings.Value.Zone), Days.Parse(c.Query("day"))); return; }
        if (c.Query("title") is { Length: > 0 } typed) _sheet = EntryForm.New(_texts, _day, _start) with { Title = typed.Length > 200 ? typed[..200] : typed };          // what was typed in the words field, when there is no AI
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
        _start = NewEntryTimes.Start(Days.Parse(sheet.Date) ?? today, clock.GetUtcNow(), zone);
        var fresh = EntryForm.New(_texts, Days.Parse(sheet.Date) ?? today, _start);
        await OfferTaskAsync(c, form.Get("ref"));
        await LoadCalendarsAsync(c);
        if (form.Get("act") == "more")
        {
            // "More" of the small window: the whole window with what was typed there; what it does not show starts as for a new entry
            var carried = fresh with { Title = sheet.Title, Date = sheet.Date, EndDate = sheet.EndDate, Start = sheet.Start, End = sheet.End, AllDay = sheet.AllDay, ManyDays = sheet.ManyDays, Calendar = sheet.Calendar };
            if (quick.Recognised && EntryQuickPage.Untouched(form)) carried = EntryForm.OtherDay(EntryForm.Apply(carried, quick, _texts, today), quick, carried, today);
            (_sheet, _day) = (carried, Days.Parse(carried.Date) ?? today);
            return PageResult.Render();
        }
        if (Guid.TryParse(form.Get("copy"), out var of)) { _copy = of; _span = sheet.Span; }
        if (form.Get("act") == "remind")
        {
            _sheet = EntryForm.MoreReminders(sheet);
            _openReminders = true;
            _day = Days.Parse(sheet.Date) ?? today;
            return PageResult.Render();
        }
        if (form.Get("act") == "read")
        {
            // the line is read and the fields are filled; nothing is saved
            _sheet = quick.Recognised ? EntryForm.OtherDay(EntryForm.Apply(sheet, quick, _texts, today), quick, sheet with { Start = fresh.Start, End = fresh.End }, today) : sheet;
            _recognised = quick.Recognised ? EntryForm.Recognised(_texts, quick) : null;
            _day = Days.Parse(_sheet.Date) ?? today;
            return PageResult.Render();
        }
        // saved straight from the line: when the fields were not touched, the line is read now (so "Dentist Fri 3 pm" and Save is enough)
        if (_copy is null && quick.Recognised && sheet with { Title = "", Scope = "", Calendar = "", RemindRows = 1 } == fresh with { Title = "", Scope = "", Date = sheet.Date }) sheet = EntryForm.OtherDay(EntryForm.Apply(sheet, quick, _texts, today), quick, sheet, today);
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
        if (input is null) return PageResult.From(EntryForm.AtFields(error!));
        if (_copy is { } source && sheet.Repeat == "keep")
        {
            // a rule the sheet cannot show is read from the original again; an end that is before the new date is left out
            var original = await c.Run(read, source);
            if (!original.Ok) return PageResult.Fail(original.Error!);
            input = input with { Recur = CopyRule(original.Value.Recur, Days.Parse(sheet.Date)!.Value) };
        }
        var result = await c.Run(add, AddEntryInput.From(input));
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(EntryForm.AtFields(result.Error!)) : PageResult.Again(result.Error!);
        return PageResult.Redirect(_from ?? "/", "entry.added");
    }

    private static string? CopyRule(string? rule, DateOnly date) => rule is null ? null : string.Join(';', rule.Split(';')
        .Where(p => !(p.StartsWith("UNTIL=", StringComparison.Ordinal) && DateOnly.TryParseExact(p[6..Math.Min(p.Length, 14)], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var u) && u < date)));

    public override void Define(PageBody page)
    {
        var close = _from ?? CalendarViews.Url(CalView.Day, _day);
        var sheet = _sheet ?? EntryForm.New(_texts, _day, _start);
        if (sheet.Calendar.Length == 0) sheet = sheet with { Calendar = EntryForm.StartCalendar(_calendars) };
        IComponent[] copy = _copy is { } of ? [new HiddenField("copy", of.ToString("D")), new HiddenField("span", _span.ToString(CultureInfo.InvariantCulture))] : [];
        var shape = new EntryForm.Shape(true, sheet.Repeat == "keep", _calendars) { Reader = _copy is null, Recognised = _recognised, OpenReminders = _openReminders, FocusTitle = _copy is null, FocusDate = _copy is not null };
        // "As a task to To-Do" (no time): it goes with the form, from the foot
        var todo = _copy is null && _sendRef is not null;
        page.Title("entry.new").HeadInBar().AddDialog(EntryForm.Dialog("entry.new", close, "/entries/new?day=" + Days.Iso(_day), Form, _copy is null ? "entry.add" : "common.save",
            [.. EntryForm.Fields(Form, _texts, sheet, shape), .. copy, .. todo ? new IComponent[] { new HiddenField("ref", _sendRef!) } : [], .. FromView.Hidden(_from)], [],
            _copy is not null ? [] :
            [
                // "Read the line" and "As a task to To-Do" stand at the start of the foot: on a phone as their icons
                new Button("entry.quick.read", ButtonKind.Quiet) { FormId = EntryForm.Id, Name = "act", Value = "read", IconName = Ic.Spark },
                .. todo ? [new Button("entry.todo.send", ButtonKind.Quiet) { FormId = EntryForm.Id, Name = "act", Value = "todo", IconName = Ic.Send }] : Array.Empty<IComponent>(),
            ],
            guard: true));          // what was typed is not dropped without asking (base's LeaveGuard)
    }
}

/// <summary>
/// An entry opened: what it is and when, for a block of a routine or task the buttons "Done", "Skip" and "Open again", and, for what the person may change (an entry of their own calendars, a block), the form to change it and the way to delete it.
/// What is only read is shown and never changed, with the reason. An entry that repeats is opened on one date: the sheet changes this one, this and all following, or all. An entry with guests asks what they are told before anything is sent.
/// </summary>
[Page("/entries/{id:guid}", "entries.read")]
[Budget(Calls = 9, Trips = 21)]          // the plan and view settings, the entry, what it lies on, the entry, its files, where a To-Do block opens, the calendars (a connection of the Google store), its series (a read of the series at Google), whether writing keeps failing
public sealed class EntryPage(ReadEntry read, ReadEntries readEntries, ReadEntryFiles readFiles, ReadEntryFailing readFailing, ReadViewSetup readSetup, ReadCalendars readCalendars, ReadSeries readSeries, MoveEntry move, MoveOccurrence moveOne, ChangeSeries changeSeries, ReadBlockTodo readTodo, TextCatalog texts) : Page
{
    private bool _todoBlock;                 // a To-Do block: the task is To-Do's, only its day and times change here
    private string? _todoHref;               // and where it opens there
    private List<CalendarDto> _calendars = [];
    private CalendarDto? _calendar;
    private SeriesFacts? _facts;
    private Sheet? _sheet;                  // set when the person asked for another reminder row, or is asked about the guests
    private TextSet _texts = TextSet.Empty;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private EntryDto _entry = default!;
    private DateOnly _day;
    private bool _canWrite, _failing, _openReminders;
    private ChangeQuestion? _question;       // what has to be answered before the save
    private string? _from;
    private IReadOnlyList<EntryFile>? _files;          // null: this entry has no attachments (a subscription's date)
    private string? _onTopOf;                          // the title of what this block lies on

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("entries.write");
        _from = FromView.Of(c);
        var setup = await c.Run(readSetup, new None());
        if (!setup.Ok) { c.Fail(setup.Error!); return; }
        _zone = Days.Zone(setup.Value.Plan.Zone);
        var entry = await c.Run(read, c.RouteGuid("id") ?? Guid.Empty);
        if (!entry.Ok) { c.Fail(entry.Error!); return; }
        if (EntryForm.Occurrence(entry.Value, c.Query("on"), _zone) is not { } occurrence) { c.Fail(Error.NotFound()); return; }
        _entry = occurrence;
        _day = EntryForm.LocalDay(_entry.Start, _zone);
        if (_entry.Origin == "task" && await c.Run(readTodo, _entry.Id) is { Ok: true } todo) (_todoBlock, _todoHref) = (todo.Value.Block, todo.Value.Href);
        if (_entry.Mine && _entry.Origin != "fixed" && !_todoBlock && await c.Run(readFiles, _entry.Id) is { Ok: true } files) _files = files.Value;
        if (_entry.Mine && !Rail.IsBlock(_entry) && _entry.CalendarId is { } current && (await c.Run(readCalendars, new None())) is { Ok: true } calendars)
        {
            _calendar = calendars.Value.FirstOrDefault(x => x.Id == current);
            if (Editable && !_entry.Foreign) _calendars = EntryForm.Writable(calendars.Value, current);          // an entry of a Google calendar is not moved to another one here
        }
        if (Editable && IsSeries && await c.Run(readSeries, _entry.Id) is { Ok: true } facts) _facts = facts.Value;
        // the same words as the sign of the block in the views, with the family's entries when the person draws them
        if (_entry is { Mine: true, AllDay: false, Readonly: false, State: "planned" })
        {
            var family = setup.Value.View.Family || _from?.Contains("family=1", StringComparison.Ordinal) == true;
            var range = new EntryRange(_entry.Start.ToString("o", CultureInfo.InvariantCulture), _entry.End.ToString("o", CultureInfo.InvariantCulture), family ? "family" : null);
            if (await c.Run(readEntries, range) is { Ok: true } around
                && Clashes.Find([.. around.Value.Mine.Where(e => !e.Hidden), .. around.Value.Family]).TryGetValue((_entry.Id, _entry.OccurrenceDate), out var other))
                _onTopOf = Rail.Plain(_texts, other);
        }
        if (_entry.Pending && _entry.Mine) _failing = (await c.Run(readFailing, _entry.Id)) is { Ok: true, Value: true };          // F37: written to Google has failed again and again
    }

    private bool Editable => _canWrite && _entry.Mine && !_entry.Readonly && !(_entry.Foreign && _entry.Recur is not null);
    /// <summary>A date of a series: of the app's own (expanded here) or of a Google calendar of the person's own (Google's dates).</summary>
    private bool IsSeries => _entry.SeriesId is not null || _entry.Foreign && _entry.GoogleSeries is not null;

    /// <summary>What a series offers. A rule the app cannot read exactly, or a series it could not read now: only this date.</summary>
    private string[] Offered() => _facts is not { Exact: true } facts ? ["this"]
        : !_entry.Foreign && facts.Guests > 0 ? ["all"]          // one date of the app's series with guests would lose them
        : facts.NoFollowing is null ? ["this", "following", "all"] : ["this", "all"];

    /// <summary>The window as it is opened: what "unchanged" means when the form comes back.</summary>
    private Sheet Opened() => EntryForm.SheetOf(_texts, _entry, _day, _zone, _entry.Foreign ? _facts?.Rule : _entry.Recur, EntryForm.StartCalendar(_calendars, _entry.CalendarId));

    /// <summary>What a post of a To-Do block says: its day and times, and for the rest what it has unless the post names something else.</summary>
    private static Sheet OnlyWhen(Sheet posted, Sheet was)
    {
        static string Or(string value, string kept) => value.Length > 0 ? value : kept;
        return was with
        {
            Date = posted.Date, EndDate = posted.EndDate, Start = posted.Start, End = posted.End, AllDay = posted.AllDay, ManyDays = posted.ManyDays,
            Title = Or(posted.Title, was.Title), Place = Or(posted.Place, was.Place), Notes = Or(posted.Notes, was.Notes), Color = Or(posted.Color, was.Color), Remind = Or(posted.Remind, was.Remind),
            Repeat = Or(posted.Repeat, was.Repeat), Calendar = Or(posted.Calendar, was.Calendar), Busy = was.Busy,
        };
    }

    private static bool SameRepeat(Sheet s, Sheet was) =>
        s.Repeat == was.Repeat && (s.Repeat is "none" or "keep" || s.Until == was.Until && (s.Repeat != "custom" || s.Every == was.Every && s.Unit == was.Unit));

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        await Load(c);          // a post does not run it: the entry, its calendar and its series are read again
        if (_entry is null) return PageResult.Fail(Error.NotFound());
        var id = _entry.Id;
        var sheet = Sheet.FromForm(form);
        // the window of a To-Do block posts day and times; anything else that comes with them is refused by the service
        if (_todoBlock) sheet = OnlyWhen(sheet, Opened());
        if (form.Get("act") is "remind" or "back")
        {
            _openReminders = form.Get("act") == "remind";
            _sheet = _openReminders ? EntryForm.MoreReminders(sheet) : sheet;
            return PageResult.Render();
        }
        if (!Editable) return PageResult.Fail(Error.Conflict("entry.read_only", "This entry cannot be changed here."));
        var was = Opened();
        var kindChoice = !Rail.IsBlock(_entry);
        var unchanged = SameRepeat(sheet, was);
        var changed = sheet.Changed(was, unchanged, kindChoice);
        var notify = EntryForm.Notify(form);
        // a refused value is named before anything is asked
        var (checkedInput, refused) = EntryForm.Read(sheet, _zone, kindChoice);
        if (checkedInput is not null) refused = EntryRules.Check(checkedInput).V.Error;
        if (refused is not null) return PageResult.From(EntryForm.AtFields(refused));
        // a date of a series nobody changed is not taken out of it
        if (IsSeries && !changed) return PageResult.Redirect(FromView.Of(c, form) ?? "/", "entry.saved");

        var offered = IsSeries ? Offered() : [];
        var lines = new List<IComponent>();
        if (offered.Length > 1 && !unchanged)
        {
            offered = [.. offered.Where(x => x != "this")];          // a repeat is the series', not one date's
            lines.Add(new Muted("entry.ask.repeat_series"));
        }
        if (offered.Contains("following") && !_entry.Foreign && sheet.OtherCalendar(was))
        {
            offered = [.. offered.Where(x => x != "following")];
            lines.Add(new Muted("entry.ask.calendar_following"));
        }
        var guests = (_entry.Guests > 0 || _facts is { Guests: > 0 }) && sheet.Tells(was, unchanged);
        var answer = form.Get("scope");
        var askScope = offered.Length > 0 && offered is not ["this"] && !offered.Contains(answer);
        if (askScope || guests && notify is null)
        {
            Ask(c, sheet, askScope ? offered : [], lines, guests && notify is null, offered.Contains(answer) ? answer : null);
            return PageResult.Render();
        }
        var scope = offered.Contains(answer) ? answer : offered.Length > 0 ? offered[0] : "this";
        var oneOnly = IsSeries && scope == "this";
        if (oneOnly && !unchanged) { var v = new Validator(); v.Fail("repeat", "series"); return PageResult.From(v.Error!); }          // the series cannot be read now, or gives only this date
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
        var (input, error) = EntryForm.Read(sheet, _zone, kindChoice, oneOnly || _entry.Foreign && unchanged);
        if (input is null) return PageResult.From(EntryForm.AtFields(error!));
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
            // the service knows of guests this window did not: asked now, with the dates already chosen
            Ask(c, Sheet.FromForm(form), [], [], true, IsSeries ? scope : null);
            return PageResult.Render();
        }
        if (failed is not null) return failed.Fields is { Count: > 0 } ? PageResult.From(EntryForm.AtFields(failed)) : PageResult.Again(failed);
        return PageResult.Redirect(FromView.Of(c, form) ?? "/", "entry.saved");
    }

    private void Ask(PageContext c, Sheet sheet, IReadOnlyList<string> scopes, List<IComponent> lines, bool guests, string? chosen)
    {
        _sheet = sheet;
        // with one possible answer the sentence says all of it: why the others are missing stands in the window already
        if (scopes.Count == 1) lines.Clear();
        if (scopes.Count > 1)
        {
            if (_facts is { NoFollowing: { } no } && !scopes.Contains("following")) lines.Add(new Muted("entry.series_no_following_" + no));
            else if (_facts is { Guests: > 0 } && !_entry.Foreign) lines.Add(new Muted("entry.series_guests"));
        }
        if (scopes.Count > 0 && _facts is { Changed: true }) lines.Add(new Muted("entry.series_lost"));
        List<(string, string)> keep = [.. sheet.ToFields()];
        if (chosen is not null) keep.Add(("scope", chosen));
        if (_from is not null) keep.Add(("from", _from));
        _question = new ChangeQuestion(scopes.Count > 0 ? "entry.ask.series_title" : "entry.ask.guests_title", "/entries/" + _entry.Id.ToString("D") + EntryForm.OnQuery(_entry),
            _from ?? CalendarViews.Url(CalView.Day, _day), keep) { Scopes = scopes, Lines = lines, Guests = guests };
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

    /// <summary>What an entry that cannot be changed says (<see cref="EntryRead"/>).</summary>
    private IComponent ReadOnlyRows() => EntryRead.Rows(_texts, _entry, Opened(), _day, _zone, _calendar is { } c ? (c.Summary, c.Colour ?? 0) : null, IsSeries, Attached());

    /// <summary>"Anhang": also on an entry that is only read, the files are the person's own and stay here. Without the right to write there is no way to the page.</summary>
    private IComponent? Attached() => _files is null || !_canWrite ? null : EntryFileParts.FoldedRow(_files, EntryFileParts.Page(_entry.Id, EntryForm.OnQuery(_entry), _from));

    public override void Define(PageBody page)
    {
        if (_question is { } question)
        {
            page.Title("entry.edit").HeadInBar().AddDialog(question);
            return;
        }
        var e = _entry;
        var close = _from ?? CalendarViews.Url(CalView.Day, _day);
        var here = "/entries/" + e.Id.ToString("D");
        var query = EntryForm.OnQuery(e);
        var before = new List<IComponent>();
        if (Rail.IsBlock(e))
        {
            if (e.State != "planned") before.Add(new El(Tag.P, new Badge("block.state." + e.State, e.State == "done" ? "ok" : "warn")));
            if (_canWrite) before.Add(new El(Tag.Div, StateButtons(e, close)).Class("cluster"));
        }
        if (_onTopOf is { } under) before.Add(new Muted(new Say("block.on_top", ("other", under))));
        if (_todoBlock && Editable)
        {
            TodoWindow(page, close, here, query, before);
            return;
        }
        if (!Editable) before.AddRange(Why(e));
        if (e.Guests > 0) before.Add(new Muted(new Say("entry.guests", ("n", e.Guests.ToString(CultureInfo.InvariantCulture)))));
        if (e.Pending) before.Add(_failing ? new Notice("warn", new T("entry.send_failed")) : new Muted("entry.waiting"));

        if (!Editable)
        {
            // the entry's own name is the big title of the card, and of a phone's bar when the page stands alone
            page.TitleOf(Rail.Title(_texts, e)).HeadInBar().AddDialog(new DialogCard("entry.named", close,
                [new El(Tag.Div, [.. before, ReadOnlyRows()]).Class("stack")], [], [new LinkButton(close, "entry.close", ButtonKind.Primary) { IconName = Ic.X }]) { TitleValues = [("title", Rail.Title(_texts, e))] });
            return;
        }
        var isBlock = Rail.IsBlock(e);
        if (IsSeries)
        {
            if (_facts is null) before.Add(new Muted("entry.series_unread"));
            else if (!_facts.Exact) before.Add(new Muted("entry.series_inexact"));
        }
        var was = Opened();
        var sheet = _sheet ?? was;
        var shape = new EntryForm.Shape(!isBlock, was.Repeat == "keep", _calendars) { Held = _calendar, OpenReminders = _openReminders, Files = Attached() };
        page.Title("entry.edit").HeadInBar().AddDialog(EntryForm.Dialog("entry.edit", close, here + query, Form, "common.save",
            [.. EntryForm.Fields(Form, _texts, sheet, shape), .. FromView.Hidden(_from)],
            before.Count == 0 ? [] : [new El(Tag.Div, [.. before]).Class("stack")], [DeleteButton(here, query, _from), .. isBlock ? Array.Empty<IComponent>() : [DuplicateButton(e, _from)]],
            guard: true));          // leaving for the files (or anywhere) with something typed asks first (base's LeaveGuard)
    }

    /// <summary>The window of a To-Do block: the task's name as its title, Done and Skip, day and times, the way to the task, delete and save. No other field and no file: the task belongs to To-Do.</summary>
    private void TodoWindow(PageBody page, string close, string here, string query, List<IComponent> before)
    {
        var e = _entry;
        var sheet = _sheet ?? Opened();
        List<IComponent> content = [.. before, new Form(here + query, [EntryForm.EnterSaves(), EntryForm.When(Form, sheet, timed: true), .. FromView.Hidden(_from)]) { Id = EntryForm.Id }];
        if (_todoHref is { } todo) content.Add(new El(Tag.Div, new LinkButton(todo, "todo.open", ButtonKind.Neutral) { IconName = Ic.External }).Class("cluster"));
        if (e.Pending) content.Add(_failing ? new Notice("warn", new T("entry.send_failed")) : new Muted("entry.waiting"));
        page.TitleOf(Rail.Title(_texts, e)).HeadInBar().AddDialog(new DialogCard("entry.named", close, [new El(Tag.Div, [.. content]).Class("stack")], [DeleteButton(here, query, _from)],
            [new LinkButton(close, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, new Button("common.save", ButtonKind.Primary) { FormId = EntryForm.Id, IconName = Ic.Check }]) { TitleValues = [("title", Rail.Title(_texts, e))] });
    }

    /// <summary>Opens the sheet of a new entry with these values; nothing is made here.</summary>
    private static IComponent DuplicateButton(EntryDto e, string? from) => new LinkButton(
        FromView.Add("/entries/new?copy=" + e.Id.ToString("D") + (e.OccurrenceDate is { } on ? "&on=" + Days.Iso(on) : ""), from), "entry.duplicate", ButtonKind.Quiet) { IconName = Ic.Copy, IconOnly = true, Dialog = true };

    private IComponent DeleteButton(string here, string query, string? from) => EntryRead.Delete(_entry, from);

    private static IComponent[] StateButtons(EntryDto e, string next) => e.State == "planned"
        ? [new PostButton("/entries/" + e.Id.ToString("D") + "/state", "block.done") { Kind = ButtonKind.Primary, Mini = false, IconName = Ic.Check, Name = "state", Value = "done", Fields = [("next", next)] },
           new PostButton("/entries/" + e.Id.ToString("D") + "/state", "block.skip") { Kind = ButtonKind.Outline, Mini = false, Name = "state", Value = "skipped", Fields = [("next", next)] }]
        : [new PostButton("/entries/" + e.Id.ToString("D") + "/state", "block.reopen") { Kind = ButtonKind.Outline, Mini = false, IconName = Ic.Refresh, Name = "state", Value = "planned", Fields = [("next", next)] }];
}

/// <summary>What shows of an entry without changing it, for its window (when it cannot be changed) and beside the overview's list.</summary>
internal static class EntryRead
{
    /// <summary>Whether the person may change it (and so delete it) with the right to write.</summary>
    public static bool Editable(EntryDto e) => e.Mine && !e.Readonly && !(e.Foreign && e.Recur is not null);

    /// <summary>A date of a series: of the app's own (expanded here) or of a Google calendar of the person's own (Google's dates).</summary>
    public static bool IsSeries(EntryDto e) => e.SeriesId is not null || e.Foreign && e.GoogleSeries is not null;

    /// <summary>The rows of the window, fixed (nothing opens), only those that hold something. The place has its "Route".</summary>
    public static IComponent Rows(TextSet texts, EntryDto e, Sheet sheet, DateOnly day, TimeZoneInfo zone, (string Name, int Colour)? calendar, bool isSeries, IComponent? attached)
    {
        var rows = new List<IComponent>(7);
        void Row(string label, string? value, string? icon = null, int? cat = null, params IComponent[] end)
        {
            if (!string.IsNullOrWhiteSpace(value)) rows.Add(new FoldRow(label) { Fixed = true, Icon = icon, Cat = cat, Value = value, End = end });
        }
        var first = EntryForm.LocalDay(e.Start, zone);
        var last = EntryForm.LocalDay(e.AllDay ? e.End.AddDays(-1) : e.End, zone);
        var from = DateWords.Long(texts, day) + (e.AllDay ? "" : ", " + EntryForm.Clock(e.Start, zone));
        var to = first == last ? (e.AllDay ? "" : "–" + EntryForm.Clock(e.End, zone)) : " – " + DateWords.Long(texts, day.AddDays(last.DayNumber - first.DayNumber)) + (e.AllDay ? "" : ", " + EntryForm.Clock(e.End, zone));
        Row("entry.when_label", from + to, Ic.Clock);
        Row("entry.calendar", calendar?.Name, cat: calendar?.Colour ?? 0);
        Row("entry.remind", EntryWords.Reminders(texts, sheet.Remind.Split(',', StringSplitOptions.RemoveEmptyEntries)), Ic.Bell);
        Row("entry.repeat", EntryWords.Repeat(texts, sheet) ?? (isSeries ? DateWords.Plain(texts, "entry.repeats") : null), Ic.Refresh);
        Row("entry.location", e.Location, Ic.Globe, end: e.Location is { Length: > 0 } place ? [EntryForm.RouteButton(place)] : []);
        Row("entry.notes", e.Notes, Ic.Draft);
        if (attached is not null) rows.Add(attached);
        Row("entry.look", EntryWords.Look(texts, sheet), Ic.Sliders);
        return new FoldRows([.. rows]);
    }

    /// <summary>A single entry without guests is deleted at once (a post, the toast has Undo, the bin keeps it 30 days: P4); one that repeats or has guests opens the small question as a dialog.</summary>
    public static IComponent Delete(EntryDto e, string? from)
    {
        var here = "/entries/" + e.Id.ToString("D") + "/delete";
        return IsSeries(e) || e.Guests > 0
            ? new LinkButton(FromView.Add(here + EntryForm.OnQuery(e), from), "common.delete", ButtonKind.Danger) { IconName = Ic.Trash, IconOnly = true, Dialog = true }
            : new PostButton(here, "common.delete") { Kind = ButtonKind.QuietDanger, Mini = false, IconName = Ic.Trash, IconOnly = true, Fields = from is null ? [] : [("from", from)] };
    }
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
    private string[] Offered() => _facts is { Exact: true } ? ["this", "following", "all"] : _entry.Foreign ? ["this"] : ["this", "all"];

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
        string[] offered = IsSeries ? Offered() : [];
        var lines = new List<IComponent>(2);
        if (offered.Length != 1) lines.Add(new El(Tag.P, new Say(IsSeries ? "entry.delete_series_text" : "entry.delete_guests_text", ("title", _entry.Title ?? ""))));
        if (IsSeries && _facts is null && _entry.Foreign) lines.Add(new Muted("entry.series_unread"));
        else if (IsSeries && _facts is { Exact: false }) lines.Add(new Muted("entry.series_inexact"));
        page.Title("entry.delete_title").HeadInBar().AddDialog(new ChangeQuestion("entry.delete_title", here + "/delete" + query, back, _from is null ? [] : [("from", _from)])
        {
            Scopes = offered, Guests = _entry.Guests > 0 || _facts is { Guests: > 0 }, Delete = true, Lines = lines, Back = back,
        });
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
        page.Title("entry.restore_title").HeadInBar().AddDialog(new ChangeQuestion("entry.restore_title", _here, "/", []) { Guests = true, Back = "/" });
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(undo, new UndoDeleteInput(c.RouteGuid("id") ?? Guid.Empty, c.Query("on")) { Notify = EntryForm.Notify(form) });
        if (result.Error is { Code: "entry.ask_guests" }) { (_ask, _here) = (true, c.Here); return PageResult.Render(); }
        return result.Ok ? PageResult.Redirect(FromView.Parse(c.Query("from")) ?? "/", "entry.undone") : PageResult.From(result.Error!);
    }
}

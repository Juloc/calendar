using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The small window of a new entry, what a tap on an empty time opens (<c>?day=yyyy-MM-dd&amp;at=HH:mm</c>): the title with the cursor in it, the day and the times in one line with "all day" and "several days", the calendar when there is more than one. Save is enough;
/// "More" carries everything over into the whole window (<see cref="EntryNewPage"/>). It is one hour long, or ends where the next entry of the day begins. The title is read as a quick line while day and times are untouched. A dialog with script, a page without.
/// </summary>
[Page("/entries/quick", "entries.write")]
[Budget(Calls = 4, Trips = 9)]          // the plan settings, the day's entries (for the length), the calendars (the store of the Google package opens a connection of its own)
public sealed class EntryQuickPage(ReadPlanSettings readSettings, ReadCalendars readCalendars, ReadEntries readEntries, AddEntry add, TextCatalog texts, TimeProvider clock) : Page
{
    private const string FormId = "quick-form";          // not the whole window's form: what this one posted must not count as entered there
    private List<CalendarDto> _calendars = [];
    private TextSet _texts = TextSet.Empty;
    private DateOnly _day;
    private TimeOnly? _at;
    private string _start = "09:00", _end = "10:00";
    private string? _from;

    /// <summary>Day and times are as the window showed them: then "Dentist Fri 3 pm" in the title says more than they do.</summary>
    public static bool Untouched(FormData form) => form.Get("was") == form.Get("date") + "|" + form.Get("start") + "|" + form.Get("end");

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _from = FromView.Of(c);
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        var zone = Days.Zone(settings.Value.Zone);
        _day = Days.Parse(c.Query("day")) ?? Days.Today(clock, zone);
        _at = TimeOnly.TryParseExact(c.Query("at"), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) ? at : null;
        await TimesAsync(c, zone);
        if ((await c.Run(readCalendars, new None())) is { Ok: true } calendars) _calendars = EntryForm.Writable(calendars.Value);
    }

    /// <summary>The times the window starts with: the hour tapped (else <see cref="NewEntryTimes"/>), one hour long, ending where the next timed entry of the day begins; never past midnight.</summary>
    private async ValueTask TimesAsync(PageContext c, TimeZoneInfo zone)
    {
        var from = _at ?? NewEntryTimes.Start(_day, clock.GetUtcNow(), zone);
        var start = DayPlanner.ToInstant(_day, from, zone);
        var end = start.AddHours(1);
        var view = await c.Run(readEntries, new EntryRange(Days.Start(_day, zone).ToString("o", CultureInfo.InvariantCulture), Days.Start(_day.AddDays(1), zone).ToString("o", CultureInfo.InvariantCulture)));
        if (view.Ok)
            foreach (var e in view.Value.Mine)
                if (!e.AllDay && !e.Hidden && e.State != "cancelled" && e.Start > start && e.Start < end) end = e.Start;
        _start = from.ToString("HH:mm", CultureInfo.InvariantCulture);
        _end = EntryForm.LocalDay(end, zone) > _day ? "23:59" : EntryForm.Clock(end, zone);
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
        _day = Days.Parse(typed.Date) ?? today;
        (_start, _end) = (typed.Start, typed.End);
        if ((await c.Run(readCalendars, new None())) is { Ok: true } calendars) _calendars = EntryForm.Writable(calendars.Value);
        var quick = QuickEntry.Parse(typed.Title, _day);
        var sheet = EntryForm.New(_texts, _day) with { Title = typed.Title, Date = typed.Date, EndDate = typed.EndDate, Start = typed.Start, End = typed.End, AllDay = typed.AllDay, ManyDays = typed.ManyDays, Calendar = typed.Calendar };
        if (quick.Recognised && Untouched(form)) sheet = EntryForm.OtherDay(EntryForm.Apply(sheet, quick, _texts, today), quick, sheet, today);
        var (input, error) = EntryForm.Read(sheet, zone, kindChoice: true);
        if (input is null) return PageResult.From(EntryForm.AtFields(error!));
        var result = await c.Run(add, AddEntryInput.From(input));
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(EntryForm.AtFields(result.Error!)) : PageResult.Again(result.Error!);
        return PageResult.Redirect(_from ?? "/", "entry.added");
    }

    public override void Define(PageBody page)
    {
        var close = _from ?? CalendarViews.Url(CalView.Day, _day);
        var s = EntryForm.New(_texts, _day) with { Start = _start, End = _end, Calendar = EntryForm.StartCalendar(_calendars) };
        IComponent[] fields =
        [
            EntryForm.EnterSaves(),
            new FormControl("title", "entry.title", Form, maxLength: 200, start: s.Title).Required().Hints("off").LabelHidden().Autofocus(),
            EntryForm.When(Form, s),
            .. EntryForm.CalendarChoice(Form, _calendars, s.Calendar),
            new HiddenField("was", Days.Iso(_day) + "|" + s.Start + "|" + s.End),
            .. FromView.Hidden(_from),
        ];
        page.Title("entry.new").HeadInBar().AddDialog(new DialogCard("entry.new", close,
            [new Form("/entries/quick?day=" + Days.Iso(_day) + (_at is { } at ? "&at=" + at.ToString("HH:mm", CultureInfo.InvariantCulture) : ""), fields) { Id = FormId }],
            [],
            [new Button("entry.more", ButtonKind.Quiet) { FormId = FormId, Name = "act", Value = "more", FormAction = "/entries/new", IconName = Ic.Sliders, NoValidate = true }, new Button("common.save", ButtonKind.Primary) { FormId = FormId, IconName = Ic.Check }], 's'));
    }
}

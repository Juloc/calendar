using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web.Files;
using Base.Web.Pages;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The person's calendars as files (ARCHITECTURE.md 3.12): one row for everything and one per calendar, each a download. The two switches above (birthdays, the planner's blocks) travel in the address, so it works without script.
/// </summary>
[Page("/settings/calendar-export", "entries.read")]
[Budget(Calls = 1, Trips = 4)]          // the calendars, through the store of the Google package
public sealed class CalendarExportPage(ReadCalendars read, TextCatalog texts) : Page
{
    private TextSet _texts = TextSet.Empty;
    private IReadOnlyList<CalendarDto> _calendars = [];
    private ToggleChip _birthdays = default!, _plan = default!;
    private string _with = "";

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        var calendars = await c.Run(read, new None());
        if (!calendars.Ok) { c.Fail(calendars.Error!); return; }
        _calendars = calendars.Value;
        _birthdays = ToggleChip.For(c, "birthdays", "files.with_birthdays");
        _plan = ToggleChip.For(c, "plan", "files.with_plan");
        _with = (c.QueryFlag("birthdays") == true ? "&birthdays=1" : "") + (c.QueryFlag("plan") == true ? "&plan=1" : "");
    }

    public override void Define(PageBody page)
    {
        page.Title("files.export_page").Back("/settings/google").Layout("narrow stack");
        page.Add(new Muted("files.export_intro"));
        page.Add(new El(Tag.Div, _birthdays, _plan).Class("cluster"));
        page.Add(new Card("files.export_card", new RowList(Row(new Lead(Ic.Calendar), new T("files.all"), new T("files.all_sub"), "all"))));
        var rows = new List<IComponent>(_calendars.Count);
        foreach (var cal in _calendars)
            rows.Add(Row(new TintDot(CalendarWords.Dot(cal)), new Text(cal.Summary), new Text(CalendarWords.Role(_texts, cal)), cal.Id.ToString("D")));
        if (rows.Count > 0) page.Add(new Card("files.export_each", new RowList(rows)));
        page.Add(new Muted("files.export_note"));
    }

    private ListRow Row(IComponent lead, IComponent title, IComponent sub, string which) =>
        new(lead, title, sub, [new Icon(Ic.Download, "chev")]) { Href = "/settings/calendar-export/file?cal=" + which + _with };
}

/// <summary>The download itself: the file, behind the session and the right to read entries; never kept by a browser's or a proxy's cache (<c>no-store</c>, base's one writer of file answers).</summary>
[Page("/settings/calendar-export/file", "entries.read")]
public sealed class CalendarExportFilePage(ExportCalendar export, TextCatalog texts) : Page
{
    public override async ValueTask Load(PageContext c)
    {
        var which = c.Query("cal");
        Guid? calendar = null;
        if (which != "all")
        {
            if (!Guid.TryParse(which, out var id)) { c.Fail(Error.NotFound()); return; }
            calendar = id;
        }
        var set = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        var made = await c.Run(export, new ExportInput(calendar, c.QueryFlag("birthdays") == true, c.QueryFlag("plan") == true, DateWords.Plain(set, "files.fallback_name")));
        if (!made.Ok) { c.Fail(made.Error!); return; }
        c.File(FileAnswer.Bytes(made.Value.Data, "text/calendar", made.Value.Name));
    }

    public override void Define(PageBody page) { }
}

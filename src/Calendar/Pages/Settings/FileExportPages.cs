using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web.Files;
using Base.Web.Pages;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The person's calendars as files (ARCHITECTURE.md 3.12): which calendar (or all together) and the two switches (birthdays, the planner's blocks), then the download. A form that only asks, so it works without script.
/// </summary>
[Page("/settings/calendar-export", "entries.read")]
[Budget(Calls = 1, Trips = 4)]          // the calendars, through the store of the Google package
public sealed class CalendarExportPage(ReadCalendars read) : Page
{
    private IReadOnlyList<CalendarDto> _calendars = [];

    public override async ValueTask Load(PageContext c)
    {
        var calendars = await c.Run(read, new None());
        if (!calendars.Ok) { c.Fail(calendars.Error!); return; }
        _calendars = calendars.Value;
    }

    public override void Define(PageBody page)
    {
        // "columns": one below the other on a phone, half the width on a wide screen (a single form over the whole width is stretched)
        page.Title("files.export_page").Back("/settings/google").Layout("columns");
        Choice[] which = [new("all", "files.all"), .. _calendars.Select(x => new Choice(x.Id.ToString("D"), "", Text: x.Summary))];
        page.Add(new Card("files.export_card", new El(Tag.Div, new Muted("files.export_intro"), new Form("/settings/calendar-export/file",
            new FormSelect("cal", "files.which", Form, which, "all"),
            new FormSwitch("birthdays", "files.with_birthdays", Form),
            new FormSwitch("plan", "files.with_plan", Form),
            new Button("files.download", ButtonKind.Primary) { IconName = Ic.Download, Wide = true }) { Get = true }, new Muted("files.export_note")).Class("stack")));
    }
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

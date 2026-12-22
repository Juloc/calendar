using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// "Choose a date" (the date in the calendar's bar): base's date picker in a small dialog (a page without script); "Show" opens the same view on that day. A form with method get, so the choice lands in the address.
/// </summary>
[Page("/date", "entries.read")]
public sealed class CalendarDatePage(ReadPlanSettings readSettings, TimeProvider clock) : Page
{
    private const string FormId = "date-form";
    private CalView _view;
    private DateOnly _date;
    private bool _family;

    public override async ValueTask Load(PageContext c)
    {
        _view = CalendarViews.Parse(c.Query("view"));
        _family = c.QueryFlag("family") == true;
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _date = Days.Parse(c.Query("date")) ?? Days.Today(clock, Days.Zone(settings.Value.Zone));
    }

    public override void Define(PageBody page)
    {
        var close = CalendarViews.Url(_view, _date, _family);
        var fields = new List<IComponent> { new HiddenField("view", CalendarViews.Name(_view)), new FormControl("date", "cal.date_field", Form, ControlKind.Date, start: Days.Iso(_date)).Required() };
        if (_family) fields.Add(new HiddenField("family", "1"));
        page.Title("cal.pick").AddDialog(new DialogCard("cal.pick", close, [new Form("/", [.. fields]) { Get = true, Id = FormId }], [],
            [new LinkButton(close, "common.cancel", ButtonKind.Quiet) { IconName = Ic.X }, new Button("cal.show", ButtonKind.Primary) { FormId = FormId, IconName = Ic.Check }], 's'));
    }
}

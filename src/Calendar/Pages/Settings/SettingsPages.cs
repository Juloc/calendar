using System.Globalization;
using Base.Accounts;
using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web;
using Base.Web.Pages;
using Calendar.Components;
using Calendar.Entries;
using Calendar.Fixed;
using Calendar.Google;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>What a calendar's choices say in words, for the list and for the detail page. Which share choice a calendar has is stored as two columns (shared or not, and what the family sees); the page has one choice of three.</summary>
internal static class CalendarWords
{
    /// <summary>The colour a calendar has on the pages: its own, else what the views use without one (the app's calendars blue, a read one purple).</summary>
    public static int Dot(CalendarDto c) => Calendar.Views.CalendarColours.OfCalendar(c.Colour, c.IsOwn);

    /// <summary>The choices of a colour: as in Google, then the ten category colours.</summary>
    public static readonly Choice[] Colours = [new("", "cal.colour.google"), .. Enumerable.Range(0, Calendar.Views.CalendarColours.Count).Select(i => new Choice(i.ToString(CultureInfo.InvariantCulture), "cal.colour." + i))];

    /// <summary>A choice of <see cref="Colours"/> from the form; false for anything else.</summary>
    public static bool TryColour(string text, out int? colour)
    {
        colour = null;
        if (text.Length == 0) return true;
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var i) || i >= Calendar.Views.CalendarColours.Count) return false;
        colour = i;
        return true;
    }

    /// <summary>"off", "busy" or "all": what the family sees of the calendar. Not shared, or shared with nothing, is "off".</summary>
    public static string Share(CalendarDto c) => !c.SharedWithFamily ? "off" : c.FamilyVisibility is "busy" or "all" ? c.FamilyVisibility : "off";

    public static string Role(TextSet set, CalendarDto c)
    {
        var key = "cal.role." + c.Role.ToLowerInvariant();
        return set.Has(key) ? DateWords.Plain(set, key) : c.Role;
    }

    /// <summary>"Owner · AI: only busy · Family: not shared" (the own calendar says what it is instead of the role).</summary>
    public static string Line(TextSet set, CalendarDto c) =>
        DateWords.Say(set, c.IsAi ? "cal.ai_line" : c.IsExtra ? "cal.extra_line" : c.IsOwn ? "cal.own_line" : "cal.line", ("role", Role(set, c)), ("ai", DateWords.Plain(set, "cal.ai." + c.AiVisibility)), ("family", DateWords.Plain(set, "cal.share." + Share(c))));
}

/// <summary>
/// The list of the settings areas (decision 859): a phone shows it, a wide screen goes on to the first area. The areas are places of the app (<c>Program.cs</c>) beside the base's own. Google sent the person back here before the areas were
/// there, so that address leads on to "Google and calendars".
/// </summary>
[Page("/settings", "plans.read")]
public sealed class SettingsPage : Page
{
    public override ValueTask Load(PageContext c)
    {
        if (c.Query("outside") == GoogleProvider.Name && c.Query("result") is "ready" or "denied" or "failed" or "noclient")
            c.Redirect(GoogleProvider.ReturnPath + "?outside=" + GoogleProvider.Name + "&result=" + c.Query("result"));
        return ValueTask.CompletedTask;
    }

    public override void Define(PageBody page)
    {
        page.Title("settings.title");
        page.Add(new SettingsAreas());
    }
}

/// <summary>
/// The area "Google and calendars": the connection and the person's calendars (each opens its own page for what is read, what the AI may see and what the family sees). Google is connected on the base's Connections page; where no calendar is there yet,
/// the card says so. The person is the caller; every service reads only their own rows (DATA-03). PAGE-02: everything is loaded before the first byte is written.
/// </summary>
// BUDGET (PERF-02): five reads (the Google connection, the calendars, the time zone, what is wrong with the sync, what did not reach Google). The calendar reads go through the store of the Google package, which opens a connection of its own
// (docs/migration-1.0.md, package 7); so the page declares what it asks for, with the numbers the budget test holds.
[Page("/settings/google", "plans.read")]
[Budget(Calls = 5, Trips = 8)]
public sealed class GoogleSettingsPage(ReadOutsideAccount readGoogle, ReadCalendars readCalendars, ReadSendFailures readFailures, ReadPlanSettings readSettings, ReadSyncHealth readSync, TextCatalog texts, TimeProvider clock) : Page
{
    private TextSet _texts = TextSet.Empty;
    private OutsideAccountView _google = OutsideStore.NoView(GoogleProvider.Name);
    private string? _outcome;
    private IReadOnlyList<CalendarDto> _calendars = [];
    private SendFailures _failures = new(0, false);
    private SyncHealth _sync = SyncHealth.Fine;
    private PlanSettings _plan = PlanSettingsStore.Defaults;
    private bool _canWrite, _canOutside, _canImport;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("plans.write");
        _canImport = c.Allows("entries.write");
        _canOutside = c.Allows(BasePermissions.Settings);      // the base's page for the keys of outside accounts asks for this one
        // the base's callback sends the person back here with one of four words (a fixed set, never a word of Google's)
        _outcome = c.Query("outside") == GoogleProvider.Name && c.Query("result") is "ready" or "denied" or "failed" or "noclient" ? c.Query("result") : null;
        var google = await c.Run(readGoogle, new OutsideProviderInput(GoogleProvider.Name));
        if (!google.Ok) { c.Fail(google.Error!); return; }
        _google = google.Value;
        var calendars = await c.Run(readCalendars, new None());
        if (!calendars.Ok) { c.Fail(calendars.Error!); return; }
        _calendars = calendars.Value;
        var plan = await c.Run(readSettings, new None());
        if (!plan.Ok) { c.Fail(plan.Error!); return; }
        _plan = plan.Value;
        if ((await c.Run(readSync, new None())) is { Ok: true } sync) _sync = sync.Value;
        if ((await c.Run(readFailures, new None())) is { Ok: true } failures) _failures = failures.Value;          // F37: a write to Google that keeps failing is said here
    }

    public override void Define(PageBody page)
    {
        page.Title("set.google").Layout("narrow stack");
        page.Add(Google());
        page.Add(Calendars());
        page.Add(Files());
    }

    /// <summary>
    /// The Google row: not connected (connect), one step left after Google sent the person back (finish), connected (the account and disconnect behind a confirm page), or must connect again (a notice and connect again). The connect is the
    /// base's door, a form of its own (the session's token and the own origin are checked there). The account label is the person's own and shown only here. The administrator enters the client of the installation with the base's service
    /// (<c>SaveOutsideClient</c>); until then the connect answers "not set up".
    /// </summary>
    private IComponent Google()
    {
        var body = new List<IComponent>(4);
        body.Add(new Muted("google.intro"));
        if (_outcome == "ready") body.Add(new Notice("ok", new El(Tag.B, new T("google.finish_title")), new Text(" "), new T("google.finish_text"), new El(Tag.Div, new PostButton("/settings/google/finish", "google.finish_go") { Kind = ButtonKind.Primary, Mini = false, IconName = Ic.Check }).Class("cluster")));
        else if (_outcome is "denied" or "failed" or "noclient") body.Add(new Notice("warn", new T(_outcome switch { "denied" => "google.denied", "noclient" => "google.not_set", _ => "google.failed" })));
        if (_outcome == "noclient" && _canOutside) body.Add(new RowList(new ListRow(new Lead(Ic.External), new T("google.open_outside"), new T("google.open_outside_sub"), []) { Href = "/settings/outside" }));
        switch (_google.State)
        {
            case "connected":
                body.Add(new RowList(new ListRow(new Lead(Ic.Calendar), new T("google.connected"), new Say("google.account_line", ("account", _google.Label ?? "")), [new Badge("google.status_connected", "ok")])));
                if (_failures.Count > 0)
                {
                    var lines = new List<IComponent> { new Say("google.send_failed", ("n", _failures.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))) };
                    if (_failures.OwnCalendarMissing)
                    {
                        lines.Add(new El(Tag.P, new T("google.own_missing")));
                        if (_canWrite) lines.Add(new El(Tag.Div, new PostButton("/settings/google/own", "google.own_remake") { Mini = false, IconName = Ic.Refresh }).Class("cluster"));
                    }
                    body.Add(new Notice("warn", [.. lines]));
                }
                // a connection made before the right to write the own calendars keeps reading; connecting again gives it
                if (_calendars.Any(x => x.Owned && !x.MayWrite)) { body.Add(new Notice("info", new T("google.edit_again"))); if (_canWrite) body.Add(SyncWords.Connect("google.again_go")); }
                if (_canWrite) body.Add(new El(Tag.Div, new PostButton("/settings/google/sync", "google.sync_now") { Mini = false, IconName = Ic.Refresh }, new PostButton("/settings/google/calendars", "google.refresh_calendars") { Mini = false, IconName = Ic.Refresh }).Class("cluster"));
                if (_canWrite) body.Add(new El(Tag.Div, new PostButton("/settings/google/disconnect", "google.disconnect") { Kind = ButtonKind.QuietDanger, Mini = false, IconName = Ic.Logout, ConfirmHref = "/settings/google/disconnect" }).Class("cluster"));
                break;
            case "needs_reconnect":
                var again = new List<IComponent> { new El(Tag.B, new T("google.again_title")), new Text(" "), new T("google.again_text") };
                if (_sync.ConnectionLost) again.Add(new El(Tag.P, new Text(SyncWords.Lost(_texts, _sync.LostSince, Today, Zone))));
                body.Add(new Notice("warn", [.. again]));
                if (_canWrite) body.Add(SyncWords.Connect("google.again_go"));
                break;
            default:
                if (_outcome != "ready" && _canWrite) body.Add(SyncWords.Connect("google.connect"));
                break;
        }
        return new Card("google.card_title", [.. body]);
    }

    private TimeZoneInfo Zone => Days.Zone(_plan.Zone);
    private DateOnly Today => Days.Today(clock, Zone);

    /// <summary>The calendars as files (ARCHITECTURE.md 3.12): out for everybody who may read, in only for who may write.</summary>
    private IComponent Files()
    {
        var rows = new List<IComponent>(2)
        {
            new ListRow(new Lead(Ic.Download), new T("files.export_title"), new T("files.export_sub"), [new Icon(Ic.Right, "chev")]) { Href = "/settings/calendar-export" },
        };
        if (_canImport) rows.Add(new ListRow(new Lead(Ic.Plus), new T("files.import_title"), new T("files.import_sub"), [new Icon(Ic.Right, "chev")]) { Href = "/settings/calendar-import" });
        return new Card("files.card", new RowList(rows));
    }

    private IComponent Calendars()
    {
        var rows = new List<IComponent>(_calendars.Count);
        for (var i = 0; i < _calendars.Count; i++)
        {
            var cal = _calendars[i];
            var tags = new List<IComponent>(2);
            if (cal.IsAi) tags.Add(new Badge("cal.badge_ai", "ok"));
            else if (cal.IsOwn) tags.Add(new Badge("cal.badge_own", "ok"));
            else if (!cal.Chosen) tags.Add(new Badge("cal.badge_off", "no"));
            if (!cal.Shown) tags.Add(new Badge("cal.badge_hidden", "no"));
            var line = CalendarWords.Line(_texts, cal);
            if (_sync.Calendars.FirstOrDefault(x => x.Id == cal.Id) is { } problem)          // the same words as the notice on the calendar; first, a phone cuts the end of the line
            {
                tags.Add(new Badge("cal.badge_unread", "danger"));
                line = (problem.Since is { } at ? DateWords.Say(_texts, "cal.unread_since", ("since", SyncWords.Since(_texts, at, Today, Zone))) : DateWords.Plain(_texts, "cal.unread_never")) + " · " + line;
            }
            rows.Add(new ListRow(new TintDot(CalendarWords.Dot(cal)), new Text(cal.Summary), new Text(line), [.. tags]) { Href = "/settings/calendars/" + cal.Id.ToString("D") });
        }
        var body = new List<IComponent>(4) { new Muted("settings.calendars_intro"), rows.Count == 0 ? new EmptyState(Ic.Calendar, "settings.calendars_empty_title", "settings.calendars_empty_text") : new RowList(rows) };
        if (_canWrite && _google.State == "connected" && _calendars.Count(x => x.IsExtra) < GoogleStore.MaxExtraCalendars)
            body.Add(new RowList(new ListRow(new Lead(Ic.Plus), new T("cal.new_title"), new T("cal.new_text"), [new Icon(Ic.Right, "chev")]) { Href = "/settings/calendars/new" }));
        return new Card("settings.calendars_title", [.. body]);
    }

}

/// <summary>
/// The area "Time and day": the plan settings (time zone, the day, the limit, the buffers, how far ahead) in four groups. They save at once (<c>Form.Autosave</c>); without script the form has a Save button.
/// </summary>
[Page("/settings/day", "plans.read")]
public sealed class DaySettingsPage(ReadPlanSettings readSettings, UpdatePlanSettings update) : Page
{
    private PlanSettings _plan = PlanSettingsStore.Defaults;
    private bool _canWrite;

    public override async ValueTask Load(PageContext c)
    {
        _canWrite = c.Allows("plans.write");
        var plan = await c.Run(readSettings, new None());
        if (!plan.Ok) { c.Fail(plan.Error!); return; }
        _plan = plan.Value;
    }

    /// <summary>The plan settings from the form; a wrong value is named at its field with what was typed.</summary>
    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var (input, bad) = PlanSettingsForm.Read(form);
        if (input is null) return PageResult.From(bad!);
        // a group's form sends only its own fields; the service wants zone and day window with every change, so what was not sent is taken from what is stored
        var now = await c.Run(readSettings, new None());
        if (!now.Ok) return PageResult.From(now.Error!);
        var result = await c.Run(update, input with { Zone = input.Zone ?? now.Value.Zone, DayStart = input.DayStart ?? now.Value.DayStart, DayEnd = input.DayEnd ?? now.Value.DayEnd });
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(result.Error!) : PageResult.Again(result.Error!);
        return PageResult.Redirect("/settings/day", "plan.saved");
    }

    public override void Define(PageBody page)
    {
        // two by two on a wide screen, one below the other on a phone
        page.Title("set.day").Layout("columns");
        foreach (var (key, id) in PlanSettingsForm.Groups)
            page.Add(new Card(key, new Muted(key + "_text"), new Form("/settings/day", PlanSettingsForm.Fields(Form, _plan, id)) { Id = id, Autosave = _canWrite }));
    }
}

/// <summary>
/// The app's tab of the person's AI area (<c>BaseAppOptions.AiTab</c>): the calendar the AI may write into. Giving the AI one is the person's act: offered until it is made, then the row leads to its choices. What the AI may see of the other
/// calendars is chosen on each calendar.
/// </summary>
[Page(AiCalendarPage.Address, "plans.read")]
[Budget(Calls = 2, Trips = 5)]          // the connection and the calendars (a connection of the Google store)
public sealed class AiCalendarPage(ReadOutsideAccount readGoogle, ReadCalendars readCalendars, BaseAppOptions options, TextCatalog texts) : Page
{
    public const string Address = "/settings/ai-calendar";

    private TextSet _texts = TextSet.Empty;
    private bool _connected, _canWrite;
    private CalendarDto? _ai;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("plans.write");
        var google = await c.Run(readGoogle, new OutsideProviderInput(GoogleProvider.Name));
        if (!google.Ok) { c.Fail(google.Error!); return; }
        _connected = google.Value.State == "connected";
        var calendars = await c.Run(readCalendars, new None());
        if (!calendars.Ok) { c.Fail(calendars.Error!); return; }
        _ai = calendars.Value.FirstOrDefault(x => x.IsAi);
    }

    public override void Define(PageBody page)
    {
        page.Title("aimenu.title").Layout("narrow stack");
        page.Add(AiTabs.Bar(options, Address));
        var rows = new List<IComponent>(2);
        if (_ai is { } ai)
            rows.Add(new ListRow(new TintDot(CalendarWords.Dot(ai)), new Text(ai.Summary), new Text(CalendarWords.Line(_texts, ai)), [new Icon(Ic.Right, "chev")]) { Href = "/settings/calendars/" + ai.Id.ToString("D") });
        else if (_canWrite && _connected)
            rows.Add(new ListRow(new Lead(Ic.Calendar), new T("cal.ai_make_title"), new T("cal.ai_make_text"), new PostButton("/settings/google/ai-calendar", "cal.ai_make") { IconName = Ic.Plus }));
        rows.Add(new ListRow(new Lead(Ic.Eye), new T("set.ai_sight"), new T("set.ai_sight_sub"), [new Icon(Ic.Right, "chev")]) { Href = "/settings/google" });
        page.Add(new Card("set.ai_tab", new RowList(rows)));
    }
}

/// <summary>
/// One calendar of the person (the approved mock <c>live/calendar/calendar.html</c>): read it or not (the own calendar and the AI's are always read and the app writes into them), what the AI may see of it and what the family sees. Another person's calendar, or one
/// that does not exist, is "not found". Nothing here changes a calendar at Google: the choices are the app's own.
/// </summary>
// BUDGET (PERF-02): one read (the person's calendars, from which this one is taken) through the store of the Google package, which opens a connection of its own (package 7).
[Page("/settings/calendars/{id:guid}", "plans.read")]
[Budget(Calls = 1, Trips = 4)]
public sealed class CalendarPage(ReadCalendars read, UpdateCalendar update, SetCalendarColour colour, SetCalendarShown show, RenameCalendar rename, TextCatalog texts) : Page
{
    private const string FormId = "calendar-choices";
    private static readonly Choice[] Ai = [new("none", "cal.ai.none"), new("busy", "cal.ai.busy"), new("all", "cal.ai.all")];
    private static readonly Choice[] Share = [new("off", "cal.share.off"), new("busy", "cal.share.busy"), new("all", "cal.share.all")];

    private TextSet _texts = TextSet.Empty;
    private CalendarDto _calendar = default!;
    private bool _canWrite;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("plans.write");
        var calendars = await c.Run(read, new None());
        if (!calendars.Ok) { c.Fail(calendars.Error!); return; }
        var id = c.RouteGuid("id") ?? Guid.Empty;
        if (calendars.Value.FirstOrDefault(x => x.Id == id) is not { } found) { c.Fail(Error.NotFound()); return; }       // a calendar of another person is not in this list
        _calendar = found;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var id = c.RouteGuid("id") ?? Guid.Empty;
        var calendars = await c.Run(read, new None());
        if (!calendars.Ok) return PageResult.Fail(calendars.Error!);
        if (calendars.Value.FirstOrDefault(x => x.Id == id) is not { } cal) return PageResult.Fail(Error.NotFound());
        var v = new Validator();
        var share = form.Get("share");
        if (share is not ("off" or "busy" or "all")) v.Fail("share", Validator.NotValid);
        if (!CalendarWords.TryColour(form.Get("colour"), out var picked)) v.Fail("colour", Validator.NotValid);
        if (v.Error is { } bad) return PageResult.From(bad);
        if (cal.IsExtra)
        {
            var named = await c.Run(rename, new RenameCalendarInput(id, form.Get("name")));
            if (!named.Ok) return named.Error!.Fields is { Count: > 0 } ? PageResult.From(named.Error!) : PageResult.Again(named.Error!);
        }
        var painted = await c.Run(colour, new CalendarColourInput(id, picked));
        if (!painted.Ok) return PageResult.From(painted.Error!);
        var seen = await c.Run(show, new CalendarShownInput(id, form.Get("shown") == "1"));
        if (!seen.Ok) return PageResult.From(seen.Error!);
        // never what the AI may see or change: that has a form of its own (CalendarAiPage), so that no other choice carries it along
        var input = new CalendarChoiceInput(id, cal.IsOwn ? null : form.Get("read") == "1", null, share != "off", share == "off" ? null : share,
            cal.Owned && cal.MayWrite ? form.Get("appEdit") == "1" : null);          // a switch the page did not show is left as it is
        var result = await c.Run(update, input);
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(result.Error!) : PageResult.Again(result.Error!);
        return PageResult.Redirect("/settings/google", "cal.saved");
    }

    /// <summary>The AI's two choices, in a form of their own (<see cref="CalendarAiPage"/>): it carries what it shows, and the page is written again after each change.</summary>
    private Card AiChoices(CalendarDto cal)
    {
        var fields = new List<IComponent>(6) { new HiddenField("seenVisibility", cal.AiVisibility), new HiddenField("seenEdit", OffersAiEdit(cal) ? cal.AiMayEdit ? "1" : "0" : "") };
        fields.Add(new FormSegmented("aiVisibility", "cal.ai", Form, Ai, cal.AiVisibility));
        // only the person gives this right, and only while the AI may see everything of the calendar
        if (OffersAiEdit(cal)) { fields.Add(new FormSwitch("aiEdit", "cal.ai_edit", Form, cal.AiMayEdit)); fields.Add(new Muted("cal.ai_edit_hint")); }
        else if (cal.IsExtra || cal.Owned && cal.MayWrite) fields.Add(new Muted("cal.ai_edit_needs_all"));
        return new Card("cal.ai_card", new Form("/settings/calendars/" + cal.Id.ToString("D") + "/ai", [.. fields]) { Autosave = _canWrite, Reload = "aiVisibility aiEdit" });
    }

    /// <summary>The switch "the AI may change entries here": for calendars the person made and their own Google ones, once the AI may see everything of them.</summary>
    internal static bool OffersAiEdit(CalendarDto c) => (c.IsExtra || c.Editable) && c.AiVisibility == "all";

    public override void Define(PageBody page)
    {
        var cal = _calendar;
        page.TitleOf(cal.Summary).SubOf(cal.IsOwn ? DateWords.Plain(_texts, cal.IsAi ? "cal.ai_own" : cal.IsExtra ? "cal.extra" : "cal.own") : CalendarWords.Role(_texts, cal)).Back("/settings/google").Layout("narrow stack");
        var fields = new List<IComponent>(9);
        if (cal.IsExtra) fields.Add(new FormControl("name", "cal.name", Form, maxLength: CalendarNames.Max, start: cal.Summary).Required());
        if (!cal.IsOwn) { fields.Add(new FormSwitch("read", "cal.read", Form, cal.Chosen)); fields.Add(new Muted("cal.read_hint")); }       // the hint under the switch is cut to one line on a phone
        fields.Add(new FormSwitch("shown", "cal.shown", Form, cal.Shown));
        fields.Add(new Muted("cal.shown_hint"));
        fields.Add(new FormSelect("colour", "cal.colour", Form, CalendarWords.Colours, cal.ColourChoice?.ToString(CultureInfo.InvariantCulture) ?? ""));
        if (cal.Owned)
        {
            if (cal.MayWrite) { fields.Add(new FormSwitch("appEdit", "cal.app_edit", Form, cal.AppEdit)); fields.Add(new Muted("cal.app_edit_hint")); }
            else fields.Add(new Muted("cal.reconnect_to_edit"));
        }
        fields.Add(new FormSegmented("share", "cal.share", Form, Share, CalendarWords.Share(cal)));
        // plain choices save at once; a calendar of the person's own also has a name, which is renamed at Google, so it keeps its button
        var saves = _canWrite && !cal.IsExtra;
        if (_canWrite && !saves) fields.Add(new Button("common.save", ButtonKind.Primary) { IconName = Ic.Check, Wide = true });
        // the page is written again when whether the calendar is read or edited here changes: the AI's choices below follow
        page.Add(new Card("settings.calendars_title", new Form("/settings/calendars/" + cal.Id.ToString("D"), [.. fields]) { Id = FormId, Autosave = saves, Reload = "read appEdit" }));
        if (!cal.IsAi) page.Add(AiChoices(cal));          // its own calendar is always open to the AI
        if (cal.IsExtra && _canWrite)
            page.Add(new Card(null, new RowList([new ListRow(new Lead(Ic.Trash), new T("cal.delete_title"), new T("cal.delete_sub"), [new Icon(Ic.Right, "chev")]) { Href = "/settings/calendars/" + cal.Id.ToString("D") + "/delete" }])));
    }
}

/// <summary>
/// What the AI may see of one calendar and whether it may change entries there. A form of its own that says what it showed (<c>seen…</c>): the right goes on only by an act on exactly that switch, on the page as things are. A page that is
/// old (another tab, the back button, two taps before the first was answered) changes nothing and is shown as things are now.
/// </summary>
[Page("/settings/calendars/{id:guid}/ai", "plans.write", PostOnly = true, MaxBody = 4096)]
[Budget(Calls = 2, Trips = 8)]
public sealed class CalendarAiPage(ReadCalendars read, UpdateCalendar update) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var id = c.RouteGuid("id") ?? Guid.Empty;
        var calendars = await c.Run(read, new None());
        if (!calendars.Ok) return PageResult.Fail(calendars.Error!);
        if (calendars.Value.FirstOrDefault(x => x.Id == id && !x.IsAi) is not { } cal) return PageResult.Fail(Error.NotFound());
        var here = "/settings/calendars/" + id.ToString("D");
        var sight = form.Get("aiVisibility");
        if (sight is not ("none" or "busy" or "all")) { var v = new Validator(); v.Fail("aiVisibility", Validator.NotValid); return PageResult.From(v.Error!); }
        var seenSight = form.Get("seenVisibility");
        var seenEdit = form.Get("seenEdit") is { Length: > 0 } shown ? shown : null;          // null: the page showed no switch
        var offered = CalendarPage.OffersAiEdit(cal);
        if (seenSight != cal.AiVisibility || (seenEdit is not null) != offered || offered && seenEdit != (cal.AiMayEdit ? "1" : "0"))
            return PageResult.Redirect(here, "cal.changed_meanwhile");
        var edit = form.Get("aiEdit") == "1";
        // only what the person changed on this page is written
        var input = new CalendarChoiceInput(id, null, sight != seenSight ? sight : null, null, null, null, offered && edit != (seenEdit == "1") ? edit : null);
        if (input.AiVisibility is null && input.AiEdit is null) return PageResult.Redirect(here);
        var result = await c.Run(update, input);
        if (!result.Ok) return result.Error!.Fields is { Count: > 0 } ? PageResult.From(result.Error!) : PageResult.Again(result.Error!);
        return PageResult.Redirect(here, "cal.saved");
    }
}

/// <summary>Another calendar of the person's own: its name and colour. It is made at Google and the app writes into it like into the own one.</summary>
[Page("/settings/calendars/new", "plans.write")]
public sealed class CalendarNewPage(MakeCalendar make) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        if (!CalendarWords.TryColour(form.Get("colour"), out var colour)) { var v = new Validator(); v.Fail("colour", Validator.NotValid); return PageResult.From(v.Error!); }
        var made = await c.Run(make, new NewCalendarInput(form.Get("name"), colour));
        if (made.Ok) return PageResult.Redirect("/settings/google", "cal.made");
        if (made.Error!.Kind == ErrorKind.TooMany) return PageResult.Redirect("/settings/google", "google.hint.wait");
        return made.Error.Fields is { Count: > 0 } ? PageResult.From(made.Error) : PageResult.Again(made.Error);
    }

    public override void Define(PageBody page)
    {
        page.Title("cal.new_title").Back("/settings/google").Layout("narrow stack");
        page.Add(new Card("settings.calendars_title", new Form("/settings/calendars/new",
            new FormControl("name", "cal.name", Form, maxLength: CalendarNames.Max).Required(),
            new FormSelect("colour", "cal.colour", Form, CalendarWords.Colours),
            new Button("cal.make", ButtonKind.Primary) { IconName = Ic.Plus, Wide = true })));
    }
}

/// <summary>The question before a calendar the person made is deleted: how many entries go, and that Google cannot take it back.</summary>
[Page("/settings/calendars/{id:guid}/delete", "plans.write")]
[Budget(Calls = 2, Trips = 6)]          // the calendars (a connection of the Google store), then the count
public sealed class CalendarDeletePage(ReadCalendars read, CountCalendarEntries count, DeleteCalendar delete) : Page
{
    private CalendarDto _calendar = default!;
    private int _entries;

    public override async ValueTask Load(PageContext c)
    {
        var calendars = await c.Run(read, new None());
        if (!calendars.Ok) { c.Fail(calendars.Error!); return; }
        if (calendars.Value.FirstOrDefault(x => x.Id == c.RouteGuid("id") && x.IsExtra) is not { } found) { c.Fail(Error.NotFound()); return; }
        _calendar = found;
        var n = await c.Run(count, found.Id);
        if (!n.Ok) { c.Fail(n.Error!); return; }
        _entries = n.Value;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var done = await c.Run(delete, c.RouteGuid("id") ?? Guid.Empty);
        return done.Ok ? PageResult.Redirect("/settings/google", "cal.deleted") : PageResult.Fail(done.Error!);
    }

    public override void Define(PageBody page)
    {
        var here = "/settings/calendars/" + _calendar.Id.ToString("D");
        page.Title("cal.delete_title").AddDialog(new ConfirmDialog("cal.delete_title",
            [new El(Tag.P, new Say("cal.delete_text", ("name", _calendar.Summary), ("n", _entries.ToString(CultureInfo.InvariantCulture)))), new Muted("cal.delete_keep")],
            "common.delete", here + "/delete", here, danger: true, icon: Ic.Trash));
    }
}

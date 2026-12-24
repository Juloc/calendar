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

    /// <summary>"Owner · AI: only busy · Family: as busy" (the own calendar says what it is instead of the role). What the AI or the family does not get is not said.</summary>
    public static string Line(TextSet set, CalendarDto c) =>
        string.Join(" · ", new[]
        {
            c.IsAi ? DateWords.Plain(set, "cal.line.ai") : c.IsExtra ? DateWords.Plain(set, "cal.line.extra") : c.IsOwn ? DateWords.Plain(set, "cal.line.own") : Role(set, c),
            c.AiVisibility == "none" ? null : DateWords.Say(set, "cal.line.sight", ("ai", DateWords.Plain(set, "cal.ai." + c.AiVisibility))),
            Share(c) == "off" ? null : DateWords.Say(set, "cal.line.family", ("family", DateWords.Plain(set, "cal.share." + Share(c)))),
        }.Where(x => x is not null));
}

/// <summary>The accounts a new calendar can be made in, as the choices of a field: the address, the default one chosen at first.</summary>
internal static class AccountChoices
{
    public static Choice[] Of(IReadOnlyList<AccountRow> accounts) => [.. accounts.Select(a => new Choice(a.Id.ToString("D"), "", Text: a.Label))];

    public static string Start(IReadOnlyList<AccountRow> accounts) => (accounts.FirstOrDefault(a => a.IsDefault) ?? accounts[0]).Id.ToString("D");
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
        if (c.Query("outside") == GoogleProvider.Name && c.Query("result") is "ready" or "denied" or "failed" or "noclient" or "allowed")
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
/// The area "Google and calendars": the Google accounts and the person's calendars (each opens its own page for what is read, what the AI may see and what the family sees). With one account the page is one card for the connection and one for the
/// calendars; with several, one card for each account with its address, its state in words and its calendars, and "Trennen" apart at its end. The person is the caller; every service reads only their own rows (DATA-03). PAGE-02: everything is loaded
/// before the first byte is written.
/// </summary>
// BUDGET (PERF-02): five reads (the accounts, the calendars, the time zone, what is wrong with the sync, what did not reach Google). The accounts and calendar reads open connections of the Google store (docs/migration-1.0.md, package 7); so the page
// declares what it asks for, with the numbers the budget test holds.
[Page("/settings/google", "plans.read")]
[Budget(Calls = 6, Trips = 16, Kb = 200)]          // the size: a row for each of up to 200 calendars in up to five cards
public sealed class GoogleSettingsPage(ReadGoogleAccounts readAccounts, ReadCalendars readCalendars, ReadSendFailures readFailures, ReadPlanSettings readSettings, ReadSyncHealth readSync, ReadOutsideWay readWay, TextCatalog texts, TimeProvider clock) : Page
{
    private TextSet _texts = TextSet.Empty;
    private OutsideWay? _way;
    private GoogleAccountsView _view = new([], new Dictionary<Guid, int>(), [], null);
    private string? _outcome;
    private IReadOnlyList<CalendarDto> _calendars = [];
    private SendFailures _failures = new(0, false);
    private SyncHealth _sync = SyncHealth.Fine;
    private PlanSettings _plan = PlanSettingsStore.Defaults;
    private bool _canWrite, _canImport;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("plans.write");
        _canImport = c.Allows("entries.write");
        // the base's callback sends the person back here with one of five words (a fixed set, never a word of Google's)
        _outcome = c.Query("outside") == GoogleProvider.Name && c.Query("result") is "ready" or "denied" or "failed" or "noclient" or "allowed" ? c.Query("result") : null;
        var accounts = await c.Run(readAccounts, new None());
        if (!accounts.Ok) { c.Fail(accounts.Error!); return; }
        _view = accounts.Value;
        // no account yet: what stands before the connect is said at once, with the key that settles it, not only after a press that leads nowhere
        if ((_view.Accounts.Count == 0 || _outcome == "noclient") && (await c.Run(readWay, new OutsideProviderInput(GoogleProvider.Name))) is { Ok: true } way) _way = way.Value;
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
        if (_view.Accounts.Count <= 1)
        {
            page.Add(Single(_view.Accounts.Count == 0 ? null : _view.Accounts[0]));
            page.Add(Calendars());
            page.Add(Files());
            return;
        }
        page.Add(Overview());
        foreach (var account in _view.Accounts) page.Add(AccountCard(account));
        page.Add(More());
        page.Add(Files());
    }

    /// <summary>Calendars as .ics files, also with no account connected: giving out, and (with the right to write) reading in.</summary>
    private IComponent Files()
    {
        var rows = new List<IComponent>(2) { new ListRow(new Lead(Ic.Download), new T("files.export_title"), null, [new Icon(Ic.Right, "chev")]) { Href = "/settings/calendar-export" } };
        if (_canImport) rows.Add(new ListRow(new Lead(Ic.Plus), new T("files.import_title"), null, [new Icon(Ic.Right, "chev")]) { Href = "/settings/calendar-import" });
        return new Card("files.card", new RowList(rows));
    }

    /// <summary>A press of "connect" can work: nothing is missing, or only the hub's answer of a moment ago (the press asks it again).</summary>
    private bool Connectable => _way is null or { Kind: OutsideWayKind.Ready or OutsideWayKind.HubHasNone };

    private bool AnyConnected => _view.Accounts.Any(a => a.Connected);

    /// <summary>What the base's callback said, one step left after Google sent the person back, and where the own calendar is to be made.</summary>
    private IEnumerable<IComponent> Said()
    {
        if (_outcome == "ready") { yield return new OutsideFinish("/settings/google/finish"); yield break; }          // the last step presses itself; without script it is one button
        if (_outcome is "denied" or "failed") yield return new Notice("warn", new T(_outcome == "denied" ? "google.denied" : "google.failed"));
        if (_outcome == "allowed" && Connectable) yield return new Notice("ok", new T("google.allowed"));
        if (_way is { Kind: not OutsideWayKind.Ready } way) yield return new OutsideMissing(way, GoogleProvider.Name);
        // connected and nothing ticked: the one thing to do next
        if (_canWrite && AnyConnected && GoogleChoosePage.Open(_calendars) is { Count: > 0 } open && !open.Any(x => x.Chosen))
            yield return new Notice("info", new T("google.none_chosen"), new El(Tag.Div, new LinkButton(GoogleChoosePage.Address, "google.choose_title", ButtonKind.Primary) { IconName = Ic.Calendar }).Class("cluster"));
        // the own calendar left with an account: nothing is made a second time by itself, the person says where
        if (_view.OwnWas is { } was && (_view.Accounts.FirstOrDefault(a => a.Connected && a.IsDefault) ?? _view.Accounts.FirstOrDefault(a => a.Connected)) is { } here)
        {
            var lines = new List<IComponent> { new Say("google.own_ask", ("was", was), ("here", here.Label)) };
            if (_canWrite) lines.Add(new El(Tag.Div, new PostButton("/settings/google/own-here?account=" + here.Id.ToString("D"), "google.own_here") { Mini = false, IconName = Ic.Plus }).Class("cluster"));
            yield return new Notice("warn", [.. lines]);
        }
    }

    /// <summary>F37: writes that keep failing, and the button that makes a calendar of the app again when Google lost it.</summary>
    private IComponent? Failures()
    {
        if (_failures.Count == 0) return null;
        var lines = new List<IComponent> { new Say(DateWords.Form("google.send_failed", _failures.Count), ("n", _failures.Count.ToString(System.Globalization.CultureInfo.InvariantCulture))) };
        if (_failures.OwnCalendarMissing)
        {
            lines.Add(new El(Tag.P, new T("google.own_missing")));
            if (_canWrite) lines.Add(new El(Tag.Div, new PostButton("/settings/google/own", "google.own_remake") { Mini = false, IconName = Ic.Refresh }).Class("cluster"));
        }
        return new Notice("warn", [.. lines]);
    }

    private static IComponent Syncing() => new El(Tag.Div, new PostButton("/settings/google/sync", "google.sync_now") { Mini = false, IconName = Ic.Refresh }, new PostButton("/settings/google/calendars", "google.refresh_calendars") { Mini = false, IconName = Ic.Refresh }).Class("cluster");

    /// <summary>One more account, at the base's door (<c>add=1</c>: the provider shows its account chooser).</summary>
    private static IComponent AddAccount() => new El(Tag.Div, new OutsideConnectForm(GoogleProvider.Name, "google.add_account") { Add = true, Kind = ButtonKind.Tonal, IconName = Ic.Plus }).Class("cluster");

    private IComponent Disconnect(AccountRow account)
    {
        var at = "/settings/google/disconnect?account=" + account.Id.ToString("D");
        return new El(Tag.Div, new LinkButton(at, "google.disconnect", ButtonKind.QuietDanger) { IconName = Ic.Logout, Dialog = true }).Class("cluster");
    }

    /// <summary>A connection made before the right to write the own calendars keeps reading; connecting that account again gives it.</summary>
    private IEnumerable<IComponent> EditAgain(AccountRow account)
    {
        if (!_calendars.Any(x => x.AccountId == account.Id && x.Owned && !x.MayWrite)) yield break;
        yield return new Notice("info", new T("google.edit_again"));
        if (_canWrite) yield return SyncWords.Connect("google.again_go", account.Id);
    }

    /// <summary>
    /// The Google card with one account or none: not connected (connect), one step left after Google sent the person back (finish), connected (the account and disconnect behind a confirm page), or must connect again (a notice and connect again). The
    /// connect is the base's door, a form of its own (the session's token and the own origin are checked there). The account label is the person's own and shown only here. The administrator enters the client of the installation with the base's service
    /// (<c>SaveOutsideClient</c>); until then the connect answers "not set up".
    /// </summary>
    private IComponent Single(AccountRow? account)
    {
        var body = new List<IComponent>(8);
        body.AddRange(Said());
        if (account is null)
        {
            if (_outcome != "ready" && _canWrite && Connectable) body.Add(SyncWords.Connect("google.connect"));
        }
        else if (account.Connected)
        {
            body.Add(new RowList(new ListRow(new Lead(Ic.Calendar), new T("google.connected"), new Say("google.account_line", ("account", account.Label)), [new Badge("google.status_connected", "ok")])));
            if (Failures() is { } failed) body.Add(failed);
            body.AddRange(EditAgain(account));
            if (_canWrite)
            {
                body.Add(Syncing());
                body.Add(AddAccount());
                body.Add(Disconnect(account));
            }
        }
        else
        {
            var again = new List<IComponent> { new El(Tag.B, new T("google.again_title")), new Text(" "), new T("google.again_text") };
            if (_sync.ConnectionLost) again.Add(new El(Tag.P, new Text(SyncWords.Lost(_texts, _sync.LostSince, Today, Zone))));
            body.Add(new Notice("warn", [.. again]));
            if (_canWrite)
            {
                body.Add(SyncWords.Connect("google.again_go", account.Id));
                body.Add(AddAccount());
            }
        }
        return new Card("google.card_title", [.. body]);
    }

    /// <summary>What is said for all accounts together: the steps after a connect, the writes that fail and "read now".</summary>
    private IComponent Overview()
    {
        var body = new List<IComponent>(6);
        body.AddRange(Said());
        if (Failures() is { } failed) body.Add(failed);
        if (_canWrite && AnyConnected) body.Add(Syncing());
        return new Card("google.card_title", [.. body]);
    }

    /// <summary>One account: its address, its state in one line, what waits, its calendars (also those it sees that are read through another one) and, apart and red, "Trennen".</summary>
    private IComponent AccountCard(AccountRow account)
    {
        var since = _sync.Lost.FirstOrDefault(l => l.Id == account.Id)?.Since;
        IComponent state = account.Connected ? new T("google.state_connected")
            : since is { } at ? new Say("google.state_broken_since", ("since", SyncWords.Since(_texts, at, Today, Zone))) : new T("google.state_broken");
        var body = new List<IComponent>(6)
        {
            new RowList(new ListRow(new Lead(Ic.Calendar), new Text(account.Label), state, account.Connected ? [] : [new Badge("google.status.needs_reconnect", "danger")])),
        };
        if (!account.Connected)
        {
            // one line per state; a hint only where something is wrong and the person has to act
            if (_view.Waiting.GetValueOrDefault(account.Id) is > 0 and var waiting) body.Add(new Notice("warn", new Say(DateWords.Form("google.waiting_here", waiting), ("n", waiting.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
            if (_canWrite) body.Add(SyncWords.Connect("google.again_go", account.Id));
        }
        else body.AddRange(EditAgain(account));
        var rows = new List<IComponent>(_calendars.Count);
        rows.AddRange(_calendars.Where(x => x.AccountId == account.Id).Select(x => CalendarRow(x, account)));
        rows.AddRange(_view.Twins.Where(t => t.Calendar.AccountId == account.Id).Select(TwinRow));
        if (rows.Count > 0) body.Add(new RowList(rows));
        if (_canWrite) body.Add(Disconnect(account));
        return new Card("google.account_card", [.. body]) { Id = "account-" + account.Id.ToString("N") };
    }

    /// <summary>A calendar this account sees that is read through another one: said, and (but for a calendar the app made) this one can be chosen instead.</summary>
    private IComponent TwinRow(TwinCalendar twin) =>
        new ListRow(new TintDot(CalendarWords.Dot(twin.Calendar)), new Text(twin.Calendar.Summary), new Say("cal.twin_line", ("account", twin.Through)),
            _canWrite && !twin.Kept ? [new PostButton("/settings/google/use?calendar=" + twin.Calendar.Id.ToString("D"), "cal.use_here")] : []);

    private IComponent CalendarRow(CalendarDto cal, AccountRow? account)
    {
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
        return new ListRow(new TintDot(CalendarWords.Dot(cal)), new Text(cal.Summary), new Text(line), [.. tags]) { Href = "/settings/calendars/" + cal.Id.ToString("D") };
    }

    private TimeZoneInfo Zone => Days.Zone(_plan.Zone);
    private DateOnly Today => Days.Today(clock, Zone);

    private bool MayMakeCalendar => _canWrite && AnyConnected && _calendars.Count(x => x.IsExtra) < GoogleStore.MaxExtraCalendars;

    private static IComponent NewCalendar() => new RowList(new ListRow(new Lead(Ic.Plus), new T("cal.new_title"), null, [new Icon(Ic.Right, "chev")]) { Href = "/settings/calendars/new" });

    private IComponent Calendars()
    {
        var account = _view.Accounts.Count == 0 ? null : _view.Accounts[0];
        var rows = _calendars.Select(cal => CalendarRow(cal, account)).ToList();
        var body = new List<IComponent>(3) { rows.Count == 0 ? new EmptyState(Ic.Calendar, "settings.calendars_empty_title", "settings.calendars_empty_text") : new RowList(rows) };
        if (MayMakeCalendar) body.Add(NewCalendar());
        return new Card("settings.calendars_title", [.. body]);
    }

    /// <summary>Below the accounts: another calendar, and another account while there are fewer than five.</summary>
    private IComponent More()
    {
        var body = new List<IComponent>(2);
        if (MayMakeCalendar) body.Add(NewCalendar());
        if (_view.Accounts.Count >= GoogleStore.MaxAccounts) body.Add(new Muted("google.five_accounts"));
        else if (_canWrite) body.Add(AddAccount());
        return new Card("google.more_card", [.. body]);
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
[Budget(Calls = 2, Trips = 5)]          // the accounts and the calendars (a connection of the Google store)
public sealed class AiCalendarPage(ReadGoogleAccounts readAccounts, ReadCalendars readCalendars, BaseAppOptions options, TextCatalog texts) : Page
{
    public const string Address = "/settings/ai-calendar";

    private TextSet _texts = TextSet.Empty;
    private bool _canWrite;
    private IReadOnlyList<AccountRow> _connected = [];
    private CalendarDto? _ai;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("plans.write");
        var accounts = await c.Run(readAccounts, new None());
        if (!accounts.Ok) { c.Fail(accounts.Error!); return; }
        _connected = [.. accounts.Value.Accounts.Where(a => a.Connected)];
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
        else if (_canWrite && _connected.Count == 1)
            rows.Add(new ListRow(new Lead(Ic.Calendar), new T("cal.ai_make_title"), new T("cal.ai_make_text"), new PostButton("/settings/google/ai-calendar", "cal.ai_make") { IconName = Ic.Plus }));
        rows.Add(new ListRow(new Lead(Ic.Eye), new T("set.ai_sight"), new T("set.ai_sight_sub"), [new Icon(Ic.Right, "chev")]) { Href = "/settings/google" });
        page.Add(new Card("set.ai_tab", new RowList(rows)));
        // with several accounts the person says in which one the AI's calendar is made
        if (_ai is null && _canWrite && _connected.Count > 1)
            page.Add(new Card("cal.ai_make_title", new Form("/settings/google/ai-calendar",
                new FormSelect("account", "cal.account", Form, AccountChoices.Of(_connected), AccountChoices.Start(_connected)),
                new Button("cal.ai_make", ButtonKind.Primary) { IconName = Ic.Plus, Wide = true })));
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
        if (OffersAiEdit(cal)) { fields.Add(new FormSwitch("aiEdit", "cal.ai_edit", Form, cal.AiMayEdit)); }
        else if (cal.IsOwn || cal.Owned && cal.MayWrite) fields.Add(new Muted("cal.ai_edit_needs_all"));
        return new Card("cal.ai_card", new Form("/settings/calendars/" + cal.Id.ToString("D") + "/ai", [.. fields]) { Autosave = _canWrite, Reload = "aiVisibility aiEdit" });
    }

    /// <summary>The switch "the AI may change entries here": for "Plan", the calendars the person made and their own Google ones, once the AI may see everything of them.</summary>
    internal static bool OffersAiEdit(CalendarDto c) => !c.IsAi && (c.IsOwn || c.Editable) && c.AiVisibility == "all";

    public override void Define(PageBody page)
    {
        var cal = _calendar;
        page.TitleOf(cal.Summary).SubOf(cal.IsOwn ? DateWords.Plain(_texts, cal.IsAi ? "cal.ai_own" : cal.IsExtra ? "cal.extra" : "cal.own") : CalendarWords.Role(_texts, cal)).Back("/settings/google").Layout("narrow stack");
        var fields = new List<IComponent>(9);
        if (cal.IsExtra) fields.Add(new FormControl("name", "cal.name", Form, maxLength: CalendarNames.Max, start: cal.Summary).Required());
        if (!cal.IsOwn) { fields.Add(new FormSwitch("read", "cal.read", Form, cal.Chosen)); }
        fields.Add(new FormSwitch("shown", "cal.shown", Form, cal.Shown));
        if (!cal.Shown) fields.Add(new Muted("cal.shown_hint"));          // only what one could not know: it still counts
        fields.Add(new FormSelect("colour", "cal.colour", Form, CalendarWords.Colours, cal.ColourChoice?.ToString(CultureInfo.InvariantCulture) ?? ""));
        if (cal.Owned)
        {
            if (cal.MayWrite) { fields.Add(new FormSwitch("appEdit", "cal.app_edit", Form, cal.AppEdit)); }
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
            // delete stands apart and is red; its question is a window over this page
            page.Add(new El(Tag.Div, new LinkButton("/settings/calendars/" + cal.Id.ToString("D") + "/delete", "cal.delete_title", ButtonKind.QuietDanger) { IconName = Ic.Trash, Dialog = true }).Class("cluster"));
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
[Budget(Calls = 1, Trips = 5)]          // the accounts to choose from (and, with several, their second views: connections of the Google store)
public sealed class CalendarNewPage(MakeCalendar make, ReadGoogleAccounts readAccounts) : Page
{
    private IReadOnlyList<AccountRow> _connected = [];

    public override async ValueTask Load(PageContext c)
    {
        if ((await c.Run(readAccounts, new None())) is { Ok: true } accounts) _connected = [.. accounts.Value.Accounts.Where(a => a.Connected)];
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        if (!CalendarWords.TryColour(form.Get("colour"), out var colour)) { var v = new Validator(); v.Fail("colour", Validator.NotValid); return PageResult.From(v.Error!); }
        var made = await c.Run(make, new NewCalendarInput(form.Get("name"), colour, Guid.TryParse(form.Get("account"), out var account) ? account : null));
        if (made.Ok) return PageResult.Redirect("/settings/google", "cal.made");
        if (made.Error!.Kind == ErrorKind.TooMany) return PageResult.Redirect("/settings/google", "google.hint.wait");
        return made.Error.Fields is { Count: > 0 } ? PageResult.From(made.Error) : PageResult.Again(made.Error);
    }

    public override void Define(PageBody page)
    {
        page.Title("cal.new_title").Back("/settings/google").Layout("narrow stack");
        var fields = new List<IComponent>(4) { new FormControl("name", "cal.name", Form, maxLength: CalendarNames.Max).Required() };
        if (_connected.Count > 1) fields.Add(new FormSelect("account", "cal.account", Form, AccountChoices.Of(_connected), AccountChoices.Start(_connected)));
        fields.Add(new FormSelect("colour", "cal.colour", Form, CalendarWords.Colours));
        fields.Add(new Button("cal.make", ButtonKind.Primary) { IconName = Ic.Plus, Wide = true });
        page.Add(new Card("settings.calendars_title", new Form("/settings/calendars/new", [.. fields])));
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
            [new El(Tag.P, new Say(DateWords.Form("cal.delete_text", _entries), ("name", _calendar.Summary), ("n", _entries.ToString(CultureInfo.InvariantCulture)))), new Muted("cal.delete_keep")],
            "common.delete", here + "/delete", here, danger: true, icon: Ic.Trash));
    }
}

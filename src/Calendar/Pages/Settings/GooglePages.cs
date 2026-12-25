using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Google;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The last step of connecting Google: Google sent the person back to "Google and calendars" (<c>?outside=google&amp;result=ready</c>), where the base's part presses this post by itself (<c>OutsideFinish</c>); only the person's own session finishes the
/// connect (the base keeps the code in THEIR flow for THIS session). A good end leads on to the choice of the calendars, or back when some are read already. A flow is good for one try, so an error stands here with its text and the way to begin again.
/// </summary>
[Page("/settings/google/finish", "plans.write")]
[Budget(Calls = 4, Trips = 20)]          // the finish talks to Google; the accounts before it, the calendars after it, and the suggested ones are ticked
public sealed class GoogleFinishPage(FinishGoogle finish, ReadGoogleAccounts readAccounts, ReadCalendars readCalendars, ChooseGoogleCalendars choose) : Page
{
    // no way on from here: an error of the post is shown on this page, which is loaded again for it
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var before = await c.Run(readAccounts, new None());
        if (!before.Ok) return PageResult.Fail(before.Error!);
        var result = await c.Run(finish, new None());
        // the page of the connection says which part of Google is still off, with the key that turns it on
        if (result is { Ok: false, Error.Code: "outside.api_off" }) return PageResult.Redirect("/settings/google");
        if (!result.Ok)
            // "back" in the browser presses a finish that is done a second time (or one that ran out): with an account there the person goes back to it and is told that nothing new came
            return result.Error!.Code == "outside.flow" && before.Value.Accounts.Count > 0 ? PageResult.Redirect("/settings/google", "google.nothing_new") : PageResult.Again(result.Error);
        // a NEW account: the person's own calendars of it are ticked at once, so they are there also when the next page is closed; that page is where to change it. An account that is connected again keeps its ticks
        if (before.Value.Accounts.Any(a => a.Id == result.Value)) return PageResult.Redirect("/settings/google", "google.connected_ok");
        var read = await c.Run(readCalendars, new None());
        var open = read.Ok ? GoogleChoosePage.Open(read.Value) : [];
        if (!open.Any(x => x.AccountId == result.Value)) return PageResult.Redirect("/settings/google", "google.connected_ok");
        await c.Run(choose, new ChooseCalendarsInput([.. open.Where(x => x.Chosen || (x.AccountId == result.Value && GoogleChoosePage.Mine(x))).Select(x => x.Id)]));          // a failure leaves the ticks to the page
        return PageResult.Redirect(GoogleChoosePage.Address, "google.connected_ok");
    }

    public override void Define(PageBody page)
    {
        page.Title("google.finish_title").Back("/settings/google").Layout("narrow stack");
        page.Add(new Card("google.card_title", new ProblemNotice(Form.Problem), SyncWords.Connect("google.again_go")));
    }
}

/// <summary>
/// "Which calendars to show?", the page right after a connect (and from the Google card while none is ticked): one tick per calendar of the person's accounts and one button. The person's own calendars are ticked by the connect already;
/// for an account where nothing is ticked they are suggested. The calendars the app made are always read and stand not here. With nothing to choose it goes on to the Google page.
/// </summary>
[Page(GoogleChoosePage.Address, "plans.write", MaxBody = 32768)]
[Budget(Calls = 2, Trips = 6, Kb = 200)]          // a tick for each of up to 200 calendars
public sealed class GoogleChoosePage(ReadCalendars read, ChooseGoogleCalendars choose) : Page
{
    public const string Address = "/settings/google/choose";

    private IReadOnlyList<CalendarDto> _all = [];

    /// <summary>The calendars there is something to choose about.</summary>
    internal static List<CalendarDto> Open(IEnumerable<CalendarDto> all) => [.. all.Where(x => !x.IsOwn && !x.IsAi)];

    public override async ValueTask Load(PageContext c)
    {
        var all = await c.Run(read, new None());
        if (!all.Ok) { c.Fail(all.Error!); return; }
        _all = Open(all.Value);
        if (_all.Count == 0) c.Redirect("/settings/google");
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var all = await c.Run(read, new None());
        if (!all.Ok) return PageResult.Fail(all.Error!);
        _all = Open(all.Value);
        var done = await c.Run(choose, new ChooseCalendarsInput([.. _all.Where(x => form.Get(Name(x)) == "1").Select(x => x.Id)]));
        if (!done.Ok) return PageResult.Again(done.Error!);
        return PageResult.Redirect(GoogleReadPage.Address);
    }

    /// <summary>What Google lists under "My calendars".</summary>
    internal static bool Mine(CalendarDto cal) => cal.Role == "owner";

    private static string Name(CalendarDto cal) => "c" + cal.Id.ToString("N");

    public override void Define(PageBody page)
    {
        page.Title("google.choose_title").Back("/settings/google").Layout("narrow stack");
        var fresh = _all.GroupBy(x => x.AccountId).Where(g => !g.Any(x => x.Chosen)).Select(g => g.Key).ToHashSet();
        var several = _all.Select(x => x.AccountId).Distinct().Count() > 1;
        var body = new List<IComponent> { new Muted("google.choose_text"), new ProblemNotice(Form.Problem) };
        foreach (var account in _all.GroupBy(x => x.AccountId))
        {
            if (several) body.Add(new El(Tag.H3, new Text(account.First().Account ?? "")));
            foreach (var (title, group) in new[] { ("google.choose_mine", account.Where(Mine)), ("google.choose_others", account.Where(x => !Mine(x))) })
            {
                var rows = group.Select(cal => (IComponent)new FormCheck(Name(cal), "", Form, cal.Chosen || (Mine(cal) && fresh.Contains(cal.AccountId))) { PlainLabel = cal.Summary }).ToArray();
                if (rows.Length > 0) body.Add(new El(Tag.Div, [new Muted(title), .. rows]).Class("stack"));
            }
        }
        body.Add(new Button("google.choose_go", ButtonKind.Primary) { IconName = Ic.Check, Wide = true });
        page.Add(new Card("google.choose_card", new Form(Address, [.. body])));
    }
}

/// <summary>The moment between the ticks and the calendar: it says that the entries are being read and presses its own button (<c>AutoStart</c>; without script the person does), so nobody looks at a page that seems to do nothing.</summary>
[Page(GoogleReadPage.Address, "plans.write")]
public sealed class GoogleReadPage(ReadChosenCalendars read) : Page
{
    public const string Address = "/settings/google/read";

    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var done = await c.Run(read, new None());
        return PageResult.Onward("/", done is { Ok: true, Value.Read: true } ? "google.chosen_ok" : "google.chosen_soon");          // on to the calendar, not back into the steps of the connect
    }

    public override void Define(PageBody page)
    {
        page.Title("google.choose_title").Back(GoogleChoosePage.Address).Layout("narrow stack");
        page.Add(new Card("google.choose_card", new Muted("google.reading"), new AutoStart(new Form(Address, new Button("google.to_calendar", ButtonKind.Primary) { IconName = Ic.Calendar, Wide = true }))));
    }
}

/// <summary>
/// Asks before the person disconnects one Google account (the confirm page names it: what goes here, what stays at Google, and that only this app signs off). The main button keeps the app's calendars in it at Google (a reconnect of the same account
/// finds them again); a second, dangerous button also deletes them at Google (<c>delete=1</c>).
/// </summary>
[Page("/settings/google/disconnect", "plans.write")]
[Budget(Calls = 2, Trips = 6)]          // the accounts (connections of the Google store) and what waits
public sealed class GoogleDisconnectPage(DisconnectGoogle disconnect, ReadGoogleAccounts readAccounts, ReadWaitingWrites readWaiting) : Page
{
    private int _waiting;
    private AccountRow _account = default!;

    public override async ValueTask Load(PageContext c)
    {
        var accounts = await c.Run(readAccounts, new None());
        if (!accounts.Ok) { c.Fail(accounts.Error!); return; }
        var all = accounts.Value.Accounts;
        var found = Guid.TryParse(c.Query("account"), out var id) ? all.FirstOrDefault(a => a.Id == id) : all.Count == 1 ? all[0] : null;
        if (found is null) { c.Fail(Error.NotFound()); return; }          // no account of this person with that number
        _account = found;
        _waiting = (await c.Run(readWaiting, found.Id)) is { Ok: true } read ? read.Value.Count : 0;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        if (!Guid.TryParse(c.Query("account"), out var id)) return PageResult.Fail(Error.NotFound());
        var result = await c.Run(disconnect, new DisconnectGoogleInput(form.Get("delete") == "1") { AccountId = id });
        return result.Ok ? PageResult.Redirect("/settings/google", "google.disconnected") : PageResult.Fail(result.Error!);
    }

    public override void Define(PageBody page)
    {
        var here = "/settings/google/disconnect?account=" + _account.Id.ToString("D");
        List<IComponent> body = [new El(Tag.P, new Say("google.disconnect_account", ("account", _account.Label))), new Muted("google.disconnect_text")];
        // what has not arrived at Google yet is said before the person decides
        if (_waiting > 0) body.Add(new Notice("warn", new Say("google.disconnect_waiting", ("n", _waiting.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
        body.Add(new PostButton(here, "google.disconnect_delete") { Kind = ButtonKind.QuietDanger, Mini = false, IconName = Ic.Trash, Fields = [("delete", "1")] });
        page.Title("google.disconnect_title").AddDialog(new ConfirmDialog("google.disconnect_title", [.. body], "google.disconnect", here, "/settings/google", danger: true, icon: Ic.Logout));
    }
}

/// <summary>"Hier lesen" on an account's card: a calendar two accounts see is read through this one from now on.</summary>
[Page("/settings/google/use", "plans.write", PostOnly = true, MaxBody = 4096)]
public sealed class GoogleUseAccountPage(UseAccountForCalendar use) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        if (!Guid.TryParse(c.Query("calendar"), out var id)) return PageResult.From(Error.NotFound());
        var result = await c.Run(use, id);
        return result.Ok ? PageResult.Redirect("/settings/google", "cal.saved") : PageResult.From(result.Error!);
    }
}

/// <summary>"Dort anlegen": the own calendar is made in this account, after the account it was in was disconnected while others stayed.</summary>
[Page("/settings/google/own-here", "plans.write", PostOnly = true, MaxBody = 4096)]
public sealed class GoogleOwnHerePage(MakeOwnCalendarHere make) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        if (!Guid.TryParse(c.Query("account"), out var id)) return PageResult.From(Error.NotFound());
        var result = await c.Run(make, id);
        if (!result.Ok) return result.Error!.Kind == ErrorKind.TooMany ? PageResult.Redirect("/settings/google", "google.hint.wait") : PageResult.From(result.Error);
        return PageResult.Redirect("/settings/google", "google.own_made");
    }
}

/// <summary>"Sync now" on "Google and calendars" and "Try again" on the calendar's notice (which sends <c>next</c> to come back): the person's round once, and whether it worked; a second press within ten seconds is told to wait.</summary>
[Page("/settings/google/sync", "plans.write", PostOnly = true, MaxBody = 4096)]
public sealed class GoogleSyncPage(SyncGoogleNow sync) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var next = RequestChecks.LocalOrNull(form.Get("next")) ?? "/settings/google";
        var result = await c.Run(sync, new None());
        if (result.Ok) return PageResult.Redirect(next, result.Value.Worked ? "google.synced" : "sync.failed_again");
        return result.Error!.Kind == ErrorKind.TooMany ? PageResult.Redirect(next, "google.hint.wait")
            : result.Error.Code is "google.not_connected" or "google.unreachable" ? PageResult.Redirect(next, "sync.failed_again") : PageResult.From(result.Error);
    }
}

/// <summary>"Refresh calendars" on "Google and calendars": the calendar list is read again; a second press within ten seconds is told to wait.</summary>
[Page("/settings/google/calendars", "plans.write", PostOnly = true, MaxBody = 4096)]
public sealed class GoogleCalendarsPage(RefreshGoogleCalendars refresh) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(refresh, new None());
        if (!result.Ok) return result.Error!.Kind == ErrorKind.TooMany ? PageResult.Redirect("/settings/google", "google.hint.wait") : PageResult.From(result.Error);
        return PageResult.Redirect("/settings/google", "google.refreshed");
    }
}

/// <summary>F37: "Make the own calendar again" on "Google and calendars"; the own calendar is made at Google again and the waiting entries are written into it.</summary>
[Page("/settings/google/own", "plans.write", PostOnly = true, MaxBody = 4096)]
public sealed class GoogleOwnCalendarPage(RecreateOwnCalendar recreate) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(recreate, new None());
        if (!result.Ok) return result.Error!.Kind == ErrorKind.TooMany ? PageResult.Redirect("/settings/google", "google.hint.wait") : PageResult.From(result.Error);
        return PageResult.Redirect("/settings/google", "google.own_made");
    }
}

/// <summary>"Calendar for the AI" in the AI area: the person gives the AI a calendar of its own, made at Google.</summary>
[Page("/settings/google/ai-calendar", "plans.write", PostOnly = true, MaxBody = 4096)]
public sealed class GoogleAiCalendarPage(MakeAiCalendar make) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(make, new MakeAiCalendarInput(Guid.TryParse(form.Get("account"), out var account) ? account : null));
        if (!result.Ok) return result.Error!.Kind == ErrorKind.TooMany ? PageResult.Redirect(AiCalendarPage.Address, "google.hint.wait") : PageResult.From(result.Error);
        return PageResult.Redirect(AiCalendarPage.Address, "cal.ai_made");
    }
}

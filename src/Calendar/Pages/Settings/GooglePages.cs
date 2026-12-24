using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Google;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The last step of connecting Google, on a page of its own: Google sent the person back to "Google and calendars" (<c>?outside=google&amp;result=ready</c>), where a button leads here; the button posts, and only the person's own session finishes the connect
/// (the base keeps the code in THEIR flow for THIS session). The sign-in itself is the base's door (<c>POST /outside/google/connect</c>, <c>GET /outside/google/callback</c>). An error stays on this page with its text; a good end leads back there.
/// </summary>
[Page("/settings/google/finish", "plans.write")]
public sealed class GoogleFinishPage(FinishGoogle finish) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(finish, new None());
        return result.Ok ? PageResult.Redirect(GoogleChoosePage.Address, "google.connected_ok") : PageResult.Again(result.Error!);
    }

    public override void Define(PageBody page)
    {
        page.Title("google.finish_title").Back("/settings/google").Layout("narrow stack");
        page.Add(new Card("google.card_title", new Muted("google.finish_text"),
            new Form("/settings/google/finish", new Button("google.finish_go", ButtonKind.Primary) { IconName = Ic.Check, Wide = true })));
    }
}

/// <summary>
/// "Which calendars to show?", the page right after a connect (and from the Google card while none is ticked): one tick per calendar of the person's accounts and one button. The person's own calendars are suggested for an account where nothing is
/// ticked yet; for the others the ticks say what is read now. The calendars the app made are always read and stand not here. With nothing to choose it goes on to the Google page.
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
        return PageResult.Redirect("/", done.Value.Read ? "google.chosen_ok" : "google.chosen_soon");
    }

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
            foreach (var (title, group) in new[] { ("google.choose_mine", account.Where(x => x.Owned)), ("google.choose_others", account.Where(x => !x.Owned)) })
            {
                var rows = group.Select(cal => (IComponent)new FormCheck(Name(cal), "", Form, cal.Chosen || (cal.Owned && fresh.Contains(cal.AccountId))) { PlainLabel = cal.Summary }).ToArray();
                if (rows.Length > 0) body.Add(new El(Tag.Div, [new El(Tag.P, new T(title)).Class("muted"), .. rows]).Class("stack"));
            }
        }
        body.Add(new Button("google.choose_go", ButtonKind.Primary) { IconName = Ic.Check, Wide = true });
        page.Add(new Card("google.choose_card", new Form(Address, [.. body])));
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

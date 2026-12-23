using Base.Core;
using Base.Service;
using Base.Ui;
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
        return result.Ok ? PageResult.Redirect("/settings/google", "google.connected_ok") : PageResult.Again(result.Error!);
    }

    public override void Define(PageBody page)
    {
        page.Title("google.finish_title").Back("/settings/google").Layout("narrow stack");
        page.Add(new Card("google.card_title", new Muted("google.finish_text"),
            new Form("/settings/google/finish", new Button("google.finish_go", ButtonKind.Primary) { IconName = Ic.Check, Wide = true })));
    }
}

/// <summary>
/// Asks before the person disconnects Google (the confirm page: what goes, what stays). The main button keeps the own calendar at Google (a reconnect to the same account finds it again); a second, dangerous button
/// also deletes that calendar at Google (<c>delete=1</c>).
/// </summary>
[Page("/settings/google/disconnect", "plans.write")]
public sealed class GoogleDisconnectPage(DisconnectGoogle disconnect, ReadWaitingWrites readWaiting) : Page
{
    private int _waiting;

    public override async ValueTask Load(PageContext c) => _waiting = (await c.Run(readWaiting, new None())) is { Ok: true } read ? read.Value.Count : 0;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(disconnect, new DisconnectGoogleInput(form.Get("delete") == "1"));
        return result.Ok ? PageResult.Redirect("/settings/google", "google.disconnected") : PageResult.Fail(result.Error!);
    }

    public override void Define(PageBody page)
    {
        List<IComponent> body = [new Muted("google.disconnect_text"), new Muted("google.delete_own_hint")];
        // what has not arrived at Google yet is said before the person decides
        if (_waiting > 0) body.Add(new Notice("warn", new Say("google.disconnect_waiting", ("n", _waiting.ToString(System.Globalization.CultureInfo.InvariantCulture)))));
        body.Add(new PostButton("/settings/google/disconnect", "google.disconnect_delete") { Kind = ButtonKind.QuietDanger, Mini = false, IconName = Ic.Trash, Fields = [("delete", "1")] });
        page.Title("google.disconnect_title").AddDialog(new ConfirmDialog("google.disconnect_title", [.. body], "google.disconnect", "/settings/google/disconnect", "/settings/google", danger: true, icon: Ic.Logout));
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
        var result = await c.Run(make, new None());
        if (!result.Ok) return result.Error!.Kind == ErrorKind.TooMany ? PageResult.Redirect(AiCalendarPage.Address, "google.hint.wait") : PageResult.From(result.Error);
        return PageResult.Redirect(AiCalendarPage.Address, "cal.ai_made");
    }
}

using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The last step of connecting Google, on a page of its own: Google sent the person back to Settings (<c>?outside=google&amp;result=ready</c>), where a button leads here; the button posts, and only the person's own session finishes the connect
/// (the base keeps the code in THEIR flow for THIS session). The sign-in itself is the base's door (<c>POST /outside/google/connect</c>, <c>GET /outside/google/callback</c>). An error stays on this page with its text; a good end leads back to Settings.
/// </summary>
[Page("/settings/google/finish", "plans.write")]
public sealed class GoogleFinishPage(FinishGoogle finish) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(finish, new None());
        return result.Ok ? PageResult.Redirect("/settings", "google.connected_ok") : PageResult.Again(result.Error!);
    }

    public override void Define(PageBody page)
    {
        page.Title("google.finish_title").Back("/settings").Layout("narrow stack");
        page.Add(new Card("google.card_title", new Muted("google.finish_text"),
            new Form("/settings/google/finish", new Button("google.finish_go", ButtonKind.Primary) { IconName = Ic.Check, Wide = true })));
    }
}

/// <summary>Asks before the person disconnects Google (the confirm page: what goes, what stays). The own calendar stays at Google; a reconnect to the same account finds it again.</summary>
[Page("/settings/google/disconnect", "plans.write")]
public sealed class GoogleDisconnectPage(DisconnectGoogle disconnect) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(disconnect, new DisconnectGoogleInput());
        return result.Ok ? PageResult.Redirect("/settings", "google.disconnected") : PageResult.Fail(result.Error!);
    }

    public override void Define(PageBody page) =>
        page.Title("google.disconnect_title").AddDialog(new Confirm("google.disconnect_title", "google.disconnect_text", null, null, "google.disconnect", "/settings/google/disconnect", "/settings") { IconName = Ic.Logout });
}

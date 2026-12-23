using Base.Core;
using Base.Ui;
using Calendar.Pages;
using Base.Service;
using Base.Web;
using Calendar.Google;
using Calendar.Entries;
using Calendar.Sync;

namespace Calendar.Services;

// The person's Google connection (docs/ARCHITECTURE.md): the sign-in itself is the base's door (POST /outside/google/connect and the callback); these two wrap the base's finish and disconnect and add what the app keeps. Never a token in an input or an answer.

/// <summary>
/// Finishes a connect under the person's own session: the base takes the code that came back to its callback (it waits in THEIR flow for THIS session), exchanges it, asks the hook which account it is, checks the scopes and keeps the sealed tokens
/// (<see cref="OutsideConnect.FinishAsync"/>); then the app forgets what belonged to a previous account when the person connected another one, reads the calendar list and makes the own calendar. A failed read of the list leaves the person connected
/// (the sync reads it again); the answer is then its error.
/// </summary>
[NoTool("Connecting an account needs the person's own browser session.")]
public sealed class FinishGoogle(OutsideConnect connect, OutsideRegistry registry, GoogleService google) : Service<None, None>
{
    // Execute: a call to Google must not sit inside an open transaction
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { Secret = true };

    protected override async ValueTask<Result<None>> Run(Call<None> c)
    {
        var done = await connect.FinishAsync(c.Caller, registry.Find(GoogleProvider.Name)!, c.Client, c.Ct);
        if (!done.Ok) return done.Error!;
        var listed = await google.AfterConnectAsync(c.UserId, done.Value.Switched, c.Ct);
        return listed.Ok ? new None() : listed.Error!;
    }
}

/// <summary>How many changes of the person have not arrived at Google yet.</summary>
public sealed record WaitingWrites(int Count);

/// <summary>The question before a disconnect: what of the person's changes has not arrived at Google (only their rows).</summary>
[NoTool("the disconnect page's own read")]
public sealed class ReadWaitingWrites : Service<None, WaitingWrites>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read");

    protected override async ValueTask<Result<WaitingWrites>> Run(Call<None> c) =>
        new WaitingWrites((int)(await c.Sql.QueryAsync("select count(*) from outbox where user_id = $1", r => r.GetInt64(0), c.Ct, c.UserId))[0]);
}

/// <summary>Whether the own calendar at Google is deleted too (the person's choice); by default it stays, and a reconnect to the same account finds it again.</summary>
public sealed record DisconnectGoogleInput(bool DeleteOwnCalendar = false);

/// <summary>
/// Disconnects: what the app kept for the person goes (the read calendars' events, the queue, the notices; the own calendar's entries stay as plain entries unless it is deleted), then the base takes the connection back (the token is queued for revoking and
/// worked at once, retried until Google answers). The entries and the fixed dates stay as they are.
/// </summary>
[Tool]
public sealed class DisconnectGoogle(OutsideConnect connect, OutsideRegistry registry, GoogleService google) : Service<DisconnectGoogleInput, None>
{
    // Execute: a call to Google must not sit inside an open transaction
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { Danger = Danger.Dangerous, NoUndo = true };

    protected override async ValueTask<Result<None>> Run(Call<DisconnectGoogleInput> c)
    {
        // two commits (the base's disconnect audits and works the revoke): a stop between them leaves a connection without calendars, which the sync reads again
        await google.ForgetAsync(c.UserId, c.In.DeleteOwnCalendar, c.Ct);
        await connect.DisconnectAsync(c.Caller, registry.Find(GoogleProvider.Name)!, c.Client, c.Ct);
        return new None();
    }
}

/// <summary>Whether the round worked: every ticked calendar was read and no write is still failing.</summary>
public sealed record SyncNowResult(bool Worked);

/// <summary>
/// "Sync now": the person's own round once, at once (the outbox is sent, every ticked calendar is read, also one in error without its wait, the list when it is old). At most one call per ten seconds (<c>too_many</c>); not connected is <c>google.not_connected</c>.
/// </summary>
[Tool(Main = true)]
public sealed class SyncGoogleNow(GoogleStore store, GoogleSyncWorker worker, Throttle throttle, TimeProvider clock) : Service<None, SyncNowResult>
{
    // Execute: the round calls Google and writes through connections of its own
    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override async ValueTask<Result<SyncNowResult>> Run(Call<None> c)
    {
        if (await store.GetConnectionAsync(c.UserId, c.Ct) is not { Status: "connected" }) return Error.Conflict("google.not_connected", "Google is not connected.");
        if (throttle.Check(c.UserId, "google-sync", TimeSpan.FromSeconds(10)) is > 0 and var wait) return Error.TooMany(wait);
        var start = clock.GetUtcNow();
        await store.SyncNowAsync(c.UserId, c.Ct);
        try { if (!await worker.SyncPersonAsync(c.UserId, c.Ct, wait: true)) return Error.TooMany(10); }          // another round of hers runs: waited for it (half a minute), then told to try again
        catch (Exception e) when (e is not OperationCanceledException) { return Error.Conflict("google.unreachable", "Google is not reachable."); }
        c.Wrote();
        return new SyncNowResult(await store.RoundWorkedAsync(c.UserId, start, c.Ct));
    }
}

/// <summary>"Refresh calendars": reads the person's calendar list at Google again (new calendars show up, gone ones are hidden). At most one call per ten seconds.</summary>
[Tool]
public sealed class RefreshGoogleCalendars(GoogleService google, PlanSettingsStore plan, Throttle throttle) : Service<None, None>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override async ValueTask<Result<None>> Run(Call<None> c)
    {
        if (throttle.Check(c.UserId, "google-calendars", TimeSpan.FromSeconds(10)) is > 0 and var wait) return Error.TooMany(wait);
        var done = await google.RefreshCalendarsAsync(c.UserId, (await plan.GetAsync(c.UserId, c.Ct)).Zone, c.Ct);
        if (!done.Ok) return done.Error!;
        c.Wrote();
        return new None();
    }
}

/// <summary>F37: "Make the own calendar again" on the Google card: only for the person whose own writes keep failing with NotFound (her own rows, DATA-03). At most one call per ten seconds.</summary>
[Tool]
public sealed class RecreateOwnCalendar(GoogleService google, PlanSettingsStore plan, Throttle throttle) : Service<None, None>
{
    // Execute: a call to Google must not sit inside an open transaction
    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override async ValueTask<Result<None>> Run(Call<None> c)
    {
        if (throttle.Check(c.UserId, "google-own", TimeSpan.FromSeconds(10)) is > 0 and var wait) return Error.TooMany(wait);
        var done = await google.RecreateOwnCalendarAsync(c.UserId, (await plan.GetAsync(c.UserId, c.Ct)).Zone, !c.Caller.SeesAsAi(), c.Ct);
        if (!done.Ok) return done.Error!;
        c.Wrote();
        return new None();
    }
}

/// <summary>
/// "Calendar for the AI" in the settings: makes a calendar of the AI's own at Google, in which the AI may add, move and delete (and nowhere else). Once: a person who has one gets success and nothing changes. At most one try per ten seconds.
/// </summary>
[NoTool("giving the AI a calendar is a right; the person does it")]
public sealed class MakeAiCalendar(GoogleService google, GoogleStore store, PlanSettingsStore plan, Throttle throttle, TextCatalog texts) : Service<None, None>
{
    // Execute: a call to Google must not sit inside an open transaction
    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override async ValueTask<Result<None>> Run(Call<None> c)
    {
        if (await store.AiCalendarAsync(c.UserId, c.Ct) is not null) return new None();
        if (throttle.Check(c.UserId, "google-ai-calendar", TimeSpan.FromSeconds(10)) is > 0 and var wait) return Error.TooMany(wait);
        var name = DateWords.Plain(texts.For(c.Caller.Language, null), "cal.ai_calendar_name");
        var done = await google.MakeAiCalendarAsync(c.UserId, name, (await plan.GetAsync(c.UserId, c.Ct)).Zone, c.Ct);
        if (!done.Ok) return done.Error!;
        c.Wrote();
        return new None();
    }
}

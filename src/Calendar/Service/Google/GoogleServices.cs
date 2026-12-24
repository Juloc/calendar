using Base.Core;
using Base.Data;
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
/// (<see cref="OutsideConnect.FinishAsync"/>), as one more account or as one of theirs connected again; then the app reads that account's calendar list and makes the own calendar when this is the account it belongs in. A failed read of the list
/// leaves the account connected (the sync reads it again); the answer is then its error.
/// </summary>
[NoTool("Connecting an account needs the person's own browser session.")]
public sealed class FinishGoogle(OutsideConnect connect, OutsideRegistry registry, GoogleService google) : Service<None, Guid>
{
    // Execute: a call to Google must not sit inside an open transaction
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { Secret = true };

    protected override async ValueTask<Result<Guid>> Run(Call<None> c)
    {
        var done = await connect.FinishAsync(c.Caller, registry.Find(GoogleProvider.Name)!, c.Client, c.Ct);
        if (!done.Ok) return done.Error!;
        var listed = await google.AfterConnectAsync(c.UserId, done.Value.Account, c.Ct);
        return listed.Ok ? done.Value.Account : listed.Error!;
    }
}

/// <summary>Which account is meant: the one with this number (the pages), else the one with exactly this address (a tool), else the only one there is. Never a guess between several.</summary>
internal static class GoogleAccounts
{
    public static readonly Error Which = Error.Conflict("google.which_account", "There are several Google accounts: give the address of the one you mean, exactly.");
    public static readonly Error Unknown = Error.NotFound("google.no_account", "This account is not connected.");
    public static readonly Error NotConnected = Error.Conflict("google.not_connected", "Google is not connected.");

    public static async ValueTask<Result<AccountRow>> NamedAsync(GoogleStore store, Guid userId, Guid? number, string? address, CancellationToken ct)
    {
        var accounts = await store.AccountsAsync(userId, ct);
        if (accounts.Count == 0) return NotConnected;
        if (number is { } id) return accounts.FirstOrDefault(a => a.Id == id) is { } one ? one : Unknown;
        if (!string.IsNullOrWhiteSpace(address)) return accounts.FirstOrDefault(a => string.Equals(a.Label, address.Trim(), StringComparison.OrdinalIgnoreCase)) is { } named ? named : Unknown;
        return accounts.Count == 1 ? accounts[0] : Which;
    }
}

/// <summary>How many changes of the person have not arrived at Google yet.</summary>
public sealed record WaitingWrites(int Count);

/// <summary>The question before a disconnect: what of the person's changes for this account has not arrived at Google (only their rows).</summary>
[NoTool("the disconnect page's own read")]
public sealed class ReadWaitingWrites : Service<Guid, WaitingWrites>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read");

    protected override async ValueTask<Result<WaitingWrites>> Run(Call<Guid> c) =>
        new WaitingWrites((int)(await c.Sql.QueryAsync("""
            select (select count(*) from outbox o join entry e on e.id = o.entry_id and e.user_id = o.user_id join google_calendar g on g.id = e.calendar_id and g.user_id = e.user_id where o.user_id = $1 and g.account_id = $2)
                 + (select count(*) from google_removal r join google_calendar g on g.id = r.calendar_id and g.user_id = r.user_id where r.user_id = $1 and g.account_id = $2)
            """, r => r.GetInt64(0), c.Ct, c.UserId, c.In))[0]);
}

/// <summary>
/// Which account is disconnected (its address, exactly; it may be left out while there is only one) and whether the app's calendars in it are deleted at Google too (the person's choice); by default they stay, and a reconnect of the same account
/// finds them again.
/// </summary>
public sealed record DisconnectGoogleInput(bool DeleteOwnCalendar = false, string? Account = null)
{
    /// <summary>The account's number, as the page names it. Never part of a tool's input.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public Guid? AccountId { get; init; }
}

/// <summary>
/// Disconnects ONE account: what the app kept of it goes (the events of the calendars read through it, their notices; the app's calendars in it stay as plain entries unless they are deleted), then the base takes that connection back (only this app
/// signs off: other apps' connections are not touched). Every other account goes on as before.
/// </summary>
[Tool]
public sealed class DisconnectGoogle(OutsideConnect connect, OutsideRegistry registry, GoogleService google, GoogleStore store) : Service<DisconnectGoogleInput, None>
{
    // Execute: a call to Google must not sit inside an open transaction
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { Danger = Danger.Dangerous, NoUndo = true, GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<DisconnectGoogleInput> c)
    {
        var named = await GoogleAccounts.NamedAsync(store, c.UserId, c.In.AccountId, c.In.Account, c.Ct);
        if (!named.Ok) return named.Error!;
        // two commits (the base's disconnect audits and works the revoke): a stop between them leaves a connection without calendars, which the sync reads again
        var forgot = await google.ForgetAsync(named.Value.Key, c.In.DeleteOwnCalendar, () => connect.DisconnectAsync(c.Caller, registry.Find(GoogleProvider.Name)!, named.Value.Id, c.Client, c.Ct), c.Ct);
        return forgot.Ok ? new None() : forgot.Error!;
    }
}

/// <summary>"Use this account for it": a calendar two accounts see is read through the one the person picks.</summary>
[NoTool("which of the person's accounts a shared calendar is read through is the person's choice")]
public sealed class UseAccountForCalendar(GoogleStore store) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (!await store.PickAsync(c.UserId, c.In, c.Ct)) return Error.NotFound();
        c.Wrote();
        return new None();
    }
}

/// <summary>"Make the own calendar here": after the account it was in was disconnected while others stayed. Nothing is made a second time by itself; this is the person's button.</summary>
[NoTool("making the own calendar in another account is the person's decision")]
public sealed class MakeOwnCalendarHere(GoogleService google, PlanSettingsStore plan, Throttle throttle) : Service<Guid, None>
{
    // Execute: a call to Google must not sit inside an open transaction
    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (throttle.Check(c.UserId, "google-own-here", TimeSpan.FromSeconds(10)) is > 0 and var wait) return Error.TooMany(wait);
        var done = await google.MakeOwnCalendarAsync(c.UserId, c.In, (await plan.GetAsync(c.UserId, c.Ct)).Zone, c.Ct);
        if (!done.Ok) return done.Error!;
        c.Wrote();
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
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { GoesOut = false };

    protected override async ValueTask<Result<SyncNowResult>> Run(Call<None> c)
    {
        if (!(await store.AccountsAsync(c.UserId, c.Ct)).Any(a => a.Connected)) return GoogleAccounts.NotConnected;
        if (throttle.Check(c.UserId, "google-sync", TimeSpan.FromSeconds(10)) is > 0 and var wait) return Error.TooMany(wait);
        var start = clock.GetUtcNow();
        await store.SyncNowAsync(c.UserId, c.Ct);
        try { if (!await worker.SyncPersonAsync(c.UserId, c.Ct, wait: true)) return Error.TooMany(10); }          // another round of hers runs: waited for it (half a minute), then told to try again
        catch (Exception e) when (e is not OperationCanceledException) { return Error.Conflict("google.unreachable", "Google is not reachable."); }
        c.Wrote();
        return new SyncNowResult(await store.RoundWorkedAsync(c.UserId, start, c.Ct));
    }
}

/// <summary>The calendars to read; every other one that can be chosen is not read any more.</summary>
public sealed record ChooseCalendarsInput(IReadOnlyList<Guid> Chosen);

/// <summary>
/// The ticks of "Which calendars to show?" in one go: only what changed is written (un-ticking forgets what was read, as <see cref="UpdateCalendar"/> does); the ticked ones are due at once.
/// An id that is not one of the person's calendars is refused before anything changes.
/// </summary>
[NoTool("the page right after a connect; the AI has choose_calendar for one")]
public sealed class ChooseGoogleCalendars(GoogleStore store) : Service<ChooseCalendarsInput, None>
{
    // Execute: the store of the Google connection works on its own connections
    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override async ValueTask<Result<None>> Run(Call<ChooseCalendarsInput> c)
    {
        var me = c.UserId;
        var open = (await store.ListCalendarsAsync(me, c.Ct)).Where(x => !x.IsOwn && !x.IsAi).ToList();
        var wanted = c.In.Chosen.ToHashSet();
        if (wanted.Any(id => open.All(x => x.Id != id))) return Error.NotFound();
        var off = open.Where(x => x.Chosen && !wanted.Contains(x.Id)).ToList();
        foreach (var cal in off) if (await store.WritesWaitAsync(me, cal.Id, c.Ct)) return CalendarNames.WritesPending;
        foreach (var cal in off)
        {
            await store.SetCalendarFlagsAsync(me, cal.Id, false, "none", false, null, c.Ct);
            await store.ForgetCalendarContentAsync(me, cal.Id, c.Ct);
        }
        var on = open.Where(x => !x.Chosen && wanted.Contains(x.Id)).ToList();
        foreach (var cal in on) await store.SetCalendarFlagsAsync(me, cal.Id, true, null, null, null, c.Ct);
        if (off.Count + on.Count > 0) c.Wrote();
        return new None();
    }
}

/// <summary>Whether what was ticked is read already, or comes with the next round.</summary>
public sealed record ChosenCalendars(bool Read);

/// <summary>Reads what is due for the person now. The page does not wait longer than <see cref="Patience"/>: a large calendar goes on being read behind it.</summary>
[NoTool("the page right after the ticks; the AI has sync_google_now")]
public sealed class ReadChosenCalendars(GoogleSyncWorker worker) : Service<None, ChosenCalendars>
{
    internal static readonly TimeSpan Patience = TimeSpan.FromSeconds(12);

    // Execute: the round calls Google and writes through connections of its own
    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override async ValueTask<Result<ChosenCalendars>> Run(Call<None> c)
    {
        var round = ReadAsync(c.UserId);          // not the request's own end: the round goes on when the person has moved on
        var read = await Task.WhenAny(round, Task.Delay(Patience, c.Ct)) == round && await round;
        c.Wrote();
        return new ChosenCalendars(read);
    }

    private async Task<bool> ReadAsync(Guid me)
    {
        try { return await worker.SyncPersonAsync(me, CancellationToken.None, wait: true); }
        catch (Exception) { return false; }          // the calendars are ticked and due: the worker reads them with its next round and says what is wrong
    }
}

/// <summary>"Refresh calendars": reads the person's calendar list at Google again (new calendars show up, gone ones are hidden). At most one call per ten seconds.</summary>
[Tool]
public sealed class RefreshGoogleCalendars(GoogleService google, PlanSettingsStore plan, Throttle throttle) : Service<None, None>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { GoesOut = false };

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
public sealed class RecreateOwnCalendar(GoogleService google, GoogleStore store, PlanSettingsStore plan, Throttle throttle) : Service<None, None>
{
    // Execute: a call to Google must not sit inside an open transaction
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<None> c)
    {
        if (await AiFreed.RefusalAsync(c, store) is { } closed) return closed;
        if (throttle.Check(c.UserId, "google-own", TimeSpan.FromSeconds(10)) is > 0 and var wait) return Error.TooMany(wait);
        var done = await google.RecreateOwnCalendarAsync(c.UserId, (await plan.GetAsync(c.UserId, c.Ct)).Zone, !c.Caller.SeesAsAi(), c.Ct);
        if (!done.Ok) return done.Error!;
        c.Wrote();
        return new None();
    }
}

/// <summary>The account the AI's calendar is made in; none: the default one.</summary>
public sealed record MakeAiCalendarInput(Guid? AccountId = null);

/// <summary>
/// "Calendar for the AI" in the settings: makes a calendar of the AI's own at Google, in which the AI may add, move and delete (and nowhere else). Once: a person who has one gets success and nothing changes. At most one try per ten seconds.
/// </summary>
[NoTool("giving the AI a calendar is a right; the person does it")]
public sealed class MakeAiCalendar(GoogleService google, GoogleStore store, PlanSettingsStore plan, Throttle throttle, TextCatalog texts) : Service<MakeAiCalendarInput, None>
{
    // Execute: a call to Google must not sit inside an open transaction
    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override async ValueTask<Result<None>> Run(Call<MakeAiCalendarInput> c)
    {
        if (await store.AiCalendarAsync(c.UserId, c.Ct) is not null) return new None();
        if (throttle.Check(c.UserId, "google-ai-calendar", TimeSpan.FromSeconds(10)) is > 0 and var wait) return Error.TooMany(wait);
        var name = DateWords.Plain(texts.For(c.Caller.Language, null), "cal.ai_calendar_name");
        var done = await google.MakeAiCalendarAsync(c.UserId, c.In.AccountId, name, (await plan.GetAsync(c.UserId, c.Ct)).Zone, c.Ct);
        if (!done.Ok) return done.Error!;
        c.Wrote();
        return new None();
    }
}

/// <summary>A calendar an account sees that is read through another one: the row of this account's view and the address of the account it is read through. <c>Kept</c>: the app made it, so it stays with that account.</summary>
public sealed record TwinCalendar(CalendarDto Calendar, string Through, bool Kept);

/// <summary>
/// The person's Google accounts as the settings show them: each account, how many of its changes still wait, the calendars it sees that are read through another, and the account the own calendar was in when it was disconnected while others stayed
/// (<c>OwnWas</c>, only while there is no own calendar: the person is then asked where to make it).
/// </summary>
public sealed record GoogleAccountsView(IReadOnlyList<AccountRow> Accounts, IReadOnlyDictionary<Guid, int> Waiting, IReadOnlyList<TwinCalendar> Twins, string? OwnWas);

/// <summary>Reads the accounts for the pages (never a token; only the person's own rows, DATA-03).</summary>
[NoTool("the accounts' addresses are the person's own; each calendar is in read_calendars")]
public sealed class ReadGoogleAccounts(GoogleStore store) : Service<None, GoogleAccountsView>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read");

    protected override async ValueTask<Result<GoogleAccountsView>> Run(Call<None> c)
    {
        var batch = c.Sql.Batch();
        var accounts = batch.Add(GoogleStore.AccountsSql, GoogleStore.ReadAccount, c.UserId);
        var waiting = batch.Add("""
            select account_id, sum(n)::int from (
              select g.account_id, count(*) as n from outbox o join entry e on e.id = o.entry_id and e.user_id = o.user_id join google_calendar g on g.id = e.calendar_id and g.user_id = e.user_id where o.user_id = $1 and g.account_id is not null group by g.account_id
              union all
              select g.account_id, count(*) from google_removal r join google_calendar g on g.id = r.calendar_id and g.user_id = r.user_id where r.user_id = $1 and g.account_id is not null group by g.account_id
            ) x group by account_id
            """, r => (Account: r.GetGuid(0), Count: r.GetInt32(1)), c.UserId);
        var own = batch.Add("select s.own_left from google_state s where s.user_id = $1 and not exists (select 1 from google_calendar g where g.user_id = $1 and g.is_own and not g.is_ai and not g.is_extra)", r => r.TextOrNull(0), c.UserId);
        await batch.RunAsync(c.Ct);
        IReadOnlyList<TwinCalendar> twins = [];
        // only several accounts can see one calendar twice
        if (accounts.Items.Count > 1)
        {
            var carried = (await store.ListCalendarsAsync(c.UserId, c.Ct)).GroupBy(x => x.GoogleId).ToDictionary(g => g.Key, g => g.First());
            var aiEyes = c.Caller.SeesAsAi();
            twins = [.. (await store.ListTwinsAsync(c.UserId, c.Ct)).Where(t => carried.ContainsKey(t.GoogleId))
                .Select(t => new TwinCalendar(CalendarDto.From(t, aiEyes), carried[t.GoogleId].Account ?? "", carried[t.GoogleId].IsOwn))];
        }
        return new GoogleAccountsView(accounts.Items, waiting.Items.ToDictionary(x => x.Account, x => x.Count), twins, own.Items.Count == 0 ? null : own.Items[0]);
    }
}

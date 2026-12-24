using System.Collections.Concurrent;
using Base.Web;
using Calendar.Entries;
using Calendar.Google;

namespace Calendar.Sync;

/// <summary>
/// The background work (ARCHITECTURE.md 3.2 to 3.4, 13): every ten seconds (or at once after a write) it sends what waits and reads the calendars that are due, each Google account in a round of its own, so an account that is broken or slow
/// stops and delays no other. State lives in the tables, not in memory, so a restart loses nothing. Only fixed codes are logged, never a title, a token, an account or Google's text.
/// </summary>
public sealed class GoogleSyncWorker(GoogleStore store, EntryStore entries, GoogleWriter writer, GoogleSync sync, GoogleService service, PlanSettingsStore plan, HealthState health, TimeProvider clock, ILogger<GoogleSyncWorker> log) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(10);

    /// <summary>How many account rounds run at once.</summary>
    private const int AtOnce = 8;

    private readonly SemaphoreSlim _nudge = new(0, 1), _slots = new(AtOnce, AtOnce);
    private readonly ConcurrentDictionary<AccountKey, Task> _running = new();

    /// <summary>Wakes the worker now (after a write by the person).</summary>
    public void Nudge() { try { _nudge.Release(); } catch (SemaphoreFullException) { } }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await TickAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogError("Sync round failed: {Type}", e.GetType().Name); }
            try { await _nudge.WaitAsync(Tick, stop); } catch (OperationCanceledException) { break; }
        }
        await Task.WhenAll(_running.Values);          // each of them ends at the stop and catches its own failures
    }

    /// <summary>Starts a round for every connected account that has none running; never waits for one, so a slow account holds up only itself. Public for the test of exactly that.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        await HouseAsync(ct);
        foreach (var account in await store.ConnectedAccountsAsync(ct))
            if (!_running.TryGetValue(account, out var last) || last.IsCompleted)
                _running[account] = Task.Run(async () =>
                {
                    try
                    {
                        await _slots.WaitAsync(ct);
                        try
                        {
                            await DrainAsync(account, TimeSpan.Zero, ct);
                            await ReadAsync(account, TimeSpan.Zero, ct);
                        }
                        finally { _slots.Release(); }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                    catch (Exception e) { log.LogError("Sync of one account failed: {Type}", e.GetType().Name); }
                }, CancellationToken.None);
    }

    private async Task HouseAsync(CancellationToken ct)
    {
        if (await entries.DropStaleOutboxAsync(ct) is > 0 and var dropped) log.LogWarning("Writes given up after seven days: {Count}", dropped);     // each one is a notice for its person
        // named signals (CONTRACT-01): never made from a call to Google, only from what this app knows about itself
        health.Set("outbox_stuck", await entries.HasOldOutboxAsync(ct));
        health.Set("needs_reconnect", await store.AnyNeedsReconnectAsync(ct));
        // a calendar two accounts see is read through one that works
        foreach (var userId in await store.UnsettledAsync(ct))
        {
            await using var held = await store.LockPersonAsync(userId, TimeSpan.Zero, ct);
            if (held is not null) await store.SettleAsync(userId, ct);
        }
        // the tokens of people who were deleted are revoked by the base's worker (outside_revoke_queue)
    }

    /// <summary>One round for every connected account, one after the other, and done when it returns. Public so tests drive it without waiting: first every account's writes, then what follows from them and the reads.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        await HouseAsync(ct);
        var accounts = await store.ConnectedAccountsAsync(ct);
        foreach (var account in accounts) await GuardAsync(() => DrainAsync(account, TimeSpan.Zero, ct), ct);
        foreach (var account in accounts) await GuardAsync(() => ReadAsync(account, TimeSpan.Zero, ct), ct);
    }

    private async Task GuardAsync(Func<Task> work, CancellationToken ct)
    {
        try { await work(); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception e) { log.LogError("Sync of one account failed: {Type}", e.GetType().Name); }
    }

    /// <summary>
    /// One person's accounts now, side by side: "sync now" (the service makes the calendars due first). One round per account at a time (F2): while another runs (the worker's or a button's, in this or another instance) a call with
    /// <paramref name="wait"/> false leaves that account to it, one with true waits its turn for up to half a minute. <paramref name="inOrder"/>: one account after the other, the default one first (the seeded tests, which must repeat).
    /// </summary>
    /// <returns>false when a round of one of the accounts did not run because another one still held its turn.</returns>
    public async Task<bool> SyncPersonAsync(Guid userId, CancellationToken ct, bool wait = false, bool inOrder = false)
    {
        var accounts = (await store.AccountsAsync(userId, ct)).Where(a => a.Connected).OrderByDescending(a => a.IsDefault).Select(a => a.Key).ToList();
        var patience = wait ? TimeSpan.FromSeconds(30) : TimeSpan.Zero;
        async Task<bool> EachAsync(Func<AccountKey, Task<bool>> work)
        {
            if (!inOrder) return (await Task.WhenAll(accounts.Select(work))).All(x => x);
            var all = true;
            foreach (var account in accounts) all &= await work(account);
            return all;
        }
        var drained = await EachAsync(a => DrainAsync(a, patience, ct));
        var read = await EachAsync(a => ReadAsync(a, patience, ct));
        return drained && read;
    }

    /// <summary>The writes of one account: what waits for entries of its calendars.</summary>
    private async Task<bool> DrainAsync(AccountKey account, TimeSpan patience, CancellationToken ct)
    {
        await using var held = await store.LockAccountAsync(account, patience, ct);
        if (held is null) return false;
        // R3-6: without a connection there is no token; the rows wait (no try, no count) until it is connected, then they are due at once
        if (await store.FindAccountAsync(account.UserId, account.Id, ct) is not { Connected: true }) return true;
        var gone = new HashSet<Guid>();          // calendars found gone in this round: their other rows wait, those of the other calendars go on
        var userId = account.UserId;
        foreach (var row in await entries.DueOutboxAsync(account, 25, ct))
        {
            if (gone.Count > 0 && (await entries.FindAsync(userId, row.EntryId, ct))?.CalendarId is { } of && gone.Contains(of)) continue;
            var (result, code) = await writer.SendAsync(row, ct);
            // nothing is forced and nothing is lost in silence: what was not taken is said, and the entry is Google's again (rule I)
            if (result is WriteResult.Conflict or WriteResult.Refused && code != "entry_gone")
            {
                var notice = result == WriteResult.Conflict ? code == "NotFound" ? "deleted_in_google" : "google_won" : code is "ask_guests" or "has_guests" ? "guests" : "refused";
                // false: a newer change was merged into the row meanwhile; it is tried as it is then
                if (await entries.GiveUpAsync(row, notice, ct) && result == WriteResult.Refused) log.LogWarning("A write was refused: {Code}", code);
                continue;
            }
            switch (result)
            {
                case WriteResult.Done or WriteResult.Refused:
                    await entries.CompleteOutboxAsync(row, ct);          // only the version that was sent: a change made meanwhile stays queued
                    break;
                case WriteResult.OwnGone:
                    // the calendar itself is gone: every other row of it would fail the same way, and the read of the calendar has its own (longer) wait, which must stay (F6). The person's button makes the calendar again.
                    await entries.FailOutboxAsync(row, code ?? "NotFound", GoogleWriter.Backoff(row.Attempts), ct);
                    if ((await entries.FindAsync(userId, row.EntryId, ct))?.CalendarId is not { } lost) return true;
                    gone.Add(lost);
                    break;
                case WriteResult.Retry when code == GoogleWriter.Waits:
                    await entries.DeferOutboxAsync(row, code, TimeSpan.Zero, ct);          // not tried: it changed since it was read, or another write goes first
                    break;
                case WriteResult.Retry when code == "no_token":
                    await entries.DeferOutboxAsync(row, code, TimeSpan.FromMinutes(1), ct);          // no token is not a failed try: it is not counted
                    return true;
                default:
                    await entries.FailOutboxAsync(row, code ?? "retry", GoogleWriter.Backoff(row.Attempts), ct);
                    if (code is "Unavailable" or "RateLimited") return true;      // do not hammer a calendar that is failing; the next round tries again
                    break;
            }
        }
        return true;
    }

    /// <summary>What one account reads: first the events that moved to another account are removed here, then the calendar list when it is old, then the calendars that are due.</summary>
    private async Task<bool> ReadAsync(AccountKey account, TimeSpan patience, CancellationToken ct)
    {
        await using var held = await store.LockAccountAsync(account, patience, ct);
        if (held is null) return false;
        if (await store.FindAccountAsync(account.UserId, account.Id, ct) is not { Connected: true } row) return true;
        await RemoveAsync(account, ct);
        await FollowAsync(account, ct);
        if (row.CalendarsSyncedAt is null || row.CalendarsSyncedAt < clock.GetUtcNow().AddHours(-6))
        {
            try { if (!(await service.RefreshAccountAsync(account, (await plan.GetAsync(account.UserId, ct)).Zone, ct)).Ok) await store.DelayCalendarListAsync(account, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError("The calendar list failed: {Type}", e.GetType().Name); await store.DelayCalendarListAsync(account, ct); }
        }
        foreach (var cal in await store.DueCalendarsAsync(account, ct)) await sync.SyncCalendarAsync(cal, ct);     // each calendar catches its own failures
        return true;
    }

    /// <summary>While the account an entry moved to cannot take it, its event in this account is kept current.</summary>
    private async Task FollowAsync(AccountKey account, CancellationToken ct)
    {
        foreach (var entry in (await entries.DueFollowsAsync(account, 25, ct)).GroupBy(d => d.EntryId).ToList())
        {
            var failed = false;
            foreach (var due in entry) failed |= await writer.FollowAsync(account, due, ct) is not null;
            if (!failed) await entries.FollowedAsync(account.UserId, entry.Key, entry.First().Version, ct);
        }
    }

    /// <summary>The second half of a move between two accounts: the entry stands in its new calendar, so its event in this account is removed (by the writer, the one path that writes). What fails is tried again later.</summary>
    private async Task RemoveAsync(AccountKey account, CancellationToken ct)
    {
        foreach (var gone in await entries.DueRemovalsAsync(account, 25, ct))
        {
            var failed = await writer.RemoveAsync(account, gone, ct);
            if (failed is null) { await entries.RemovedAsync(account.UserId, gone.Calendar, gone.Event, ct); continue; }
            if (failed == GoogleFailure.NotConnected) return;
            await entries.FailRemovalAsync(account.UserId, gone.Calendar, gone.Event, GoogleWriter.Backoff(gone.Attempts), ct);
            if (failed is GoogleFailure.Unavailable or GoogleFailure.RateLimited) return;
        }
    }
}

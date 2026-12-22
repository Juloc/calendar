using Base.Web;
using Calendar.Entries;
using Calendar.Google;

namespace Calendar.Sync;

/// <summary>
/// The background work (ARCHITECTURE.md 3.2 to 3.4): every ten seconds (or at once after a write) it sends what waits in the outbox and reads the calendars that are due.
/// State lives in the tables, not in memory, so a restart loses nothing. Only fixed codes are logged, never a title, a token or Google's text.
/// </summary>
public sealed class GoogleSyncWorker(GoogleStore store, EntryStore entries, GoogleWriter writer, GoogleSync sync, GoogleService service, PlanSettingsStore plan, HealthState health, TimeProvider clock, ILogger<GoogleSyncWorker> log) : BackgroundService
{
    public static readonly TimeSpan Tick = TimeSpan.FromSeconds(10);
    private readonly SemaphoreSlim _nudge = new(0, 1);

    /// <summary>Wakes the worker now (after a write by the person).</summary>
    public void Nudge() { try { _nudge.Release(); } catch (SemaphoreFullException) { } }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnceAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogError("Sync round failed: {Type}", e.GetType().Name); }
            try { await _nudge.WaitAsync(Tick, stop); } catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>One round for every connected person. Public so tests drive it without waiting.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        if (await entries.DropStaleOutboxAsync(ct) is > 0 and var dropped) log.LogWarning("Writes given up after seven days: {Count}", dropped);     // each one is a notice for its person
        // named signals (CONTRACT-01): never made from a call to Google, only from what this app knows about itself
        health.Set("outbox_stuck", await entries.HasOldOutboxAsync(ct));
        health.Set("needs_reconnect", await store.AnyNeedsReconnectAsync(ct));
        // the tokens of people who were deleted are revoked by the base's worker (outside_revoke_queue)
        foreach (var userId in await store.ConnectedUsersAsync(ct))
        {
            try { await SyncPersonAsync(userId, ct); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) { log.LogError("Sync of one person failed: {Type}", e.GetType().Name); }
        }
    }

    /// <summary>
    /// One person's round: the outbox, the calendar list when it is old, and the calendars that are due. Public for "sync now" (the service makes the calendars due first). One round per person at a time (F2): while another runs
    /// (the worker's or a button's, in this or another instance) a call with <paramref name="wait"/> false returns false at once (that round does the work), one with true waits its turn for up to half a minute.
    /// </summary>
    /// <returns>false when the round did not run because another one still held the person's turn.</returns>
    public async Task<bool> SyncPersonAsync(Guid userId, CancellationToken ct, bool wait = false)
    {
        await using var held = await service.LockPersonAsync(userId, wait, ct);
        if (held is null) return false;
        await DrainOutboxAsync(userId, ct);
        var conn = await store.GetConnectionAsync(userId, ct);
        if (conn is { Status: "connected" } && (conn.CalendarsSyncedAt is null || conn.CalendarsSyncedAt < clock.GetUtcNow().AddHours(-6)))
        {
            try { if (!(await service.RefreshCalendarsLockedAsync(userId, (await plan.GetAsync(userId, ct)).Zone, ct)).Ok) await store.DelayCalendarListAsync(userId, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError("The calendar list failed: {Type}", e.GetType().Name); await store.DelayCalendarListAsync(userId, ct); }
        }
        foreach (var cal in await store.DueCalendarsAsync(userId, ct)) await sync.SyncCalendarAsync(cal, ct);     // each calendar catches its own failures
        return true;
    }

    private async Task DrainOutboxAsync(Guid userId, CancellationToken ct)
    {
        // R3-6: without a connection there is no token; the rows wait (no try, no count) until she is connected, then they are due at once
        if (await store.GetConnectionAsync(userId, ct) is not { Status: "connected" }) return;
        var gone = new HashSet<Guid>();          // calendars found gone in this round: their other rows wait, those of the other calendar go on
        foreach (var row in await entries.DueOutboxAsync(userId, 25, ct))
        {
            if (gone.Count > 0 && (await entries.FindAsync(userId, row.EntryId, ct))?.CalendarId is { } of && gone.Contains(of)) continue;
            var (result, code) = await writer.SendAsync(row, ct);
            // into a calendar of the person's own nothing is forced and nothing is lost in silence: what was not taken is said, and the entry is Google's again (rule I)
            if (result is WriteResult.Conflict or WriteResult.Refused && row.Google is not null && (await entries.FindAsync(userId, row.EntryId, ct)) is { Readonly: true })
            {
                var notice = result == WriteResult.Conflict ? "google_won" : code is "ask_guests" or "has_guests" ? "guests" : "refused";
                await entries.GiveUpAsync(row, notice, ct);
                if (result == WriteResult.Refused) log.LogWarning("A write was refused: {Code}", code);
                continue;
            }
            switch (result)
            {
                case WriteResult.Done or WriteResult.Refused:
                    await entries.CompleteOutboxAsync(row, ct);          // only the version that was sent: a change made meanwhile stays queued
                    if (result == WriteResult.Refused) log.LogWarning("A write was refused: {Code}", code);
                    break;
                case WriteResult.OwnGone:
                    // the calendar itself is gone: every other row of it would fail the same way, and the read of the calendar has its own (longer) wait, which must stay (F6). The person's button makes the calendar again.
                    await entries.FailOutboxAsync(row, code ?? "NotFound", GoogleWriter.Backoff(row.Attempts), ct);
                    if ((await entries.FindAsync(userId, row.EntryId, ct))?.CalendarId is not { } lost) return;
                    gone.Add(lost);
                    break;
                case WriteResult.Conflict:
                    // Google's version changed or one event is gone: read the calendar now; the sync decides (Google wins) and drops this row
                    await entries.FailOutboxAsync(row, code ?? "conflict", TimeSpan.FromSeconds(30), ct);
                    if ((await entries.FindAsync(userId, row.EntryId, ct))?.CalendarId is { } changed) await store.RescheduleAsync(changed, clock.GetUtcNow(), ct);
                    break;
                case WriteResult.Retry when code == "no_token":
                    await entries.DeferOutboxAsync(row, code, TimeSpan.FromMinutes(1), ct);          // no token is not a failed try: it is not counted
                    return;
                default:
                    await entries.FailOutboxAsync(row, code ?? "retry", GoogleWriter.Backoff(row.Attempts), ct);
                    if (code is "Unavailable" or "RateLimited") return;      // do not hammer a calendar that is failing; the next round tries again
                    break;
            }
        }
    }
}

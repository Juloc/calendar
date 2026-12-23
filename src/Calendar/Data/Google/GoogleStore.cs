using Base.Core;
using Base.Data;
using Npgsql;

namespace Calendar.Google;

/// <summary>
/// What the app knows of a person's Google connection: the base's account row (<c>outside_accounts</c>: the label, the scopes, the state) joined with what the sync keeps for the person (<c>google_state</c>).
/// No token is in it: tokens are the base's and reach a worker only through <c>OutsideTokens</c>. The label is personal: never in a log or an address.
/// </summary>
public sealed record ConnectionRow(Guid UserId, string AccountLabel, string Scopes, string Status, string? StatusReason, DateTimeOffset? CalendarsSyncedAt, DateTimeOffset? ActiveUntil);

public sealed record CalendarRow(Guid Id, Guid UserId, string GoogleId, string Summary, string AccessRole, bool IsOwn, bool Chosen, string AiVisibility,
    bool SharedWithFamily, string FamilyVisibility, string? SyncToken, DateTimeOffset? SyncedAt, DateTimeOffset NextSyncAt, int IdleStreak, string SyncState, int[]? DefaultReminders = null, bool IsAi = false, string? ColorHex = null, int? ColorChoice = null, bool Shown = true, bool IsExtra = false, bool Owned = false, bool AppEdit = true, bool AiEdit = false, bool MayWrite = false)
{
    /// <summary>A Google calendar of the person's own that the app did not make and may write: theirs, the right was given at the connect (<c>MayWrite</c>) and the person's switch is on.</summary>
    public bool Editable => !IsOwn && Owned && AppEdit && MayWrite && Chosen;

    /// <summary>The colour the calendar has in the views (0 to 9); null when neither the person nor Google gave one.</summary>
    public int? Colour => Calendar.Views.CalendarColours.Of(ColorChoice, ColorHex);
}

/// <summary>
/// A person's Google lock (a session-level advisory lock on a connection of its own, kept until it is disposed). It lives with the connection, so it also holds across instances and is let go when the process dies.
/// </summary>
public sealed class PersonLock : IAsyncDisposable
{
    private readonly NpgsqlConnection _conn;
    private readonly string _key;
    internal PersonLock(NpgsqlConnection conn, string key) { _conn = conn; _key = key; }

    public async ValueTask DisposeAsync()
    {
        try { await _conn.ExecAsync(null, GoogleStore.UnlockSql, CancellationToken.None, _key); }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException) { /* a broken connection lost the lock with it */ }
        await _conn.DisposeAsync();
    }
}

/// <summary>
/// Everything the Google part keeps in the database besides the connection itself (the base's outside accounts keep the connection): the person's calendars, when the list was read, whether the app is open and the own
/// calendar kept at a disconnect. Every statement names the owner (DATA-03). The stores open connections of their own (the sync runs without a request).
/// </summary>
public sealed class GoogleStore(NpgsqlDataSource db, TimeProvider clock)
{
    /// <summary>The provider's name in the base's outside accounts.</summary>
    public const string Provider = "google";

    /// <summary>Whether a calendar the person reads is one the AI may see nothing of ($1 owner): its busy times are then missing from what the AI is told.</summary>
    internal const string HiddenFromAiSql = "select exists (select 1 from google_calendar where user_id = $1 and chosen and hidden_at is null and not is_ai and ai_visibility = 'none')";

    /// <summary>The one rule of what the AI may see of a calendar <c>g</c> (ARCHITECTURE.md 6.6): the person's choice, on every calendar, also on those the app made; only the AI's own calendar is always open to it.</summary>
    internal const string AiAll = "coalesce(g.is_ai or g.ai_visibility = 'all', false)", AiAny = "coalesce(g.is_ai or g.ai_visibility <> 'none', false)";          // never null: an entry without a calendar joins none

    /// <summary>An entry <c>e</c> that is in no calendar: the person's own here. One that waits for a calendar of their own kept at a disconnect stays closed, as that calendar may have been.</summary>
    internal const string AiLoose = "(g.id is null and e.kept_calendar is distinct from 'extra')";

    private const string CalColumns = "id, user_id, google_id, summary, access_role, is_own, chosen, ai_visibility, shared_with_family, family_visibility, sync_token, synced_at, next_sync_at, idle_streak, sync_state, default_reminders, is_ai, google_color_hex, color_choice, shown, is_extra, owned, app_edit, ai_edit, " + MayWriteSql;

    /// <summary>Whether the person's grant holds the right to write their own calendars (a connection made before that right keeps reading).</summary>
    internal const string MayWriteSql = "exists (select 1 from outside_accounts a where a.user_id = google_calendar.user_id and a.provider = 'google' and '" + GoogleScopes.EventsOwned + "' = any (string_to_array(a.scopes, ' ')))";

    // ---------- the person's lock ----------

    // The key space of the app's advisory locks: hashtextextended(text, seed). Seeds in use: 7 (the plan), 8 (routines), 9 (the app door), 11 (fixed dates); this lock is seed 21 with its own text, a session lock (the others are per transaction).
    private const string TryLockSql = "select pg_try_advisory_lock(hashtextextended('google:' || $1::text, 21))";
    internal const string UnlockSql = "select pg_advisory_unlock(hashtextextended('google:' || $1::text, 21))";

    /// <summary>
    /// Takes the person's lock: at once when it is free, else it is tried again every 50 ms for up to <paramref name="wait"/> (zero: once). Null when somebody else still holds it. The holder keeps one pooled connection until it disposes the lock.
    /// </summary>
    public async Task<PersonLock?> LockPersonAsync(Guid userId, TimeSpan wait, CancellationToken ct = default)
    {
        var conn = await db.OpenConnectionAsync(ct);
        try
        {
            var key = userId.ToString();
            for (var tries = 0; ; tries++)
            {
                await using (var cmd = conn.Cmd(null, TryLockSql, key))
                    if (await cmd.ExecuteScalarAsync(ct) is true) return new PersonLock(conn, key);
                if (tries * 50 >= wait.TotalMilliseconds) break;
                await Task.Delay(50, ct);
            }
        }
        catch { await conn.DisposeAsync(); throw; }
        await conn.DisposeAsync();
        return null;
    }

    // ---------- the connection of a person ----------

    private static ConnectionRow ReadConn(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), r.TextOrNull(4), r.IsDBNull(5) ? null : r.Time(5), r.IsDBNull(6) ? null : r.Time(6));

    /// <summary>The person's Google connection, or null when there is none (not connected, or disconnected).</summary>
    public Task<ConnectionRow?> GetConnectionAsync(Guid userId, CancellationToken ct = default) =>
        db.FirstAsync("""
            select a.user_id, a.account_label, a.scopes, a.state, a.state_reason, s.calendars_synced_at, s.active_until
            from outside_accounts a left join google_state s on s.user_id = a.user_id
            where a.user_id = $1 and a.provider = 'google'
            """, ReadConn, ct, userId);

    public Task<bool> AnyNeedsReconnectAsync(CancellationToken ct = default) =>
        db.ScalarAsync<bool>("select exists (select 1 from outside_accounts where provider = 'google' and state = 'needs_reconnect')", ct);

    /// <summary>The people the sync works for: connected (not "needs_reconnect") and active.</summary>
    public Task<List<Guid>> ConnectedUsersAsync(CancellationToken ct = default) =>
        db.QueryAsync("select a.user_id from outside_accounts a join users u on u.id = a.user_id where a.provider = 'google' and a.state = 'connected' and u.state = 'active'", r => r.GetGuid(0), ct);

    public Task TouchActiveAsync(Guid userId, TimeSpan span, CancellationToken ct = default) =>
        db.ExecAsync("""
            insert into google_state (user_id, active_until) select $1, $2 where exists (select 1 from outside_accounts where user_id = $1 and provider = 'google')
            on conflict (user_id) do update set active_until = $2
            """, ct, userId, clock.GetUtcNow() + span);

    public Task MarkCalendarsSyncedAsync(Guid userId, CancellationToken ct = default) => SetListReadAsync(userId, clock.GetUtcNow(), ct);

    /// <summary>After a failed read of the list the next try is in ten minutes, not at the next tick.</summary>
    public Task DelayCalendarListAsync(Guid userId, CancellationToken ct = default) => SetListReadAsync(userId, clock.GetUtcNow().AddHours(-6).AddMinutes(10), ct);

    private Task SetListReadAsync(Guid userId, DateTimeOffset at, CancellationToken ct) =>
        db.ExecAsync("insert into google_state (user_id, calendars_synced_at) values ($1, $2) on conflict (user_id) do update set calendars_synced_at = $2", ct, userId, at);

    // ---------- the kept own calendar ----------

    public Task<string?> KeptOwnCalendarAsync(Guid userId, CancellationToken ct = default) =>
        db.ScalarAsync<string>("select kept_own_calendar_id from google_state where user_id = $1", ct, userId);

    public Task SetKeptOwnCalendarAsync(Guid userId, string? id, CancellationToken ct = default) =>
        db.ExecAsync("insert into google_state (user_id, kept_own_calendar_id) values ($1, $2) on conflict (user_id) do update set kept_own_calendar_id = $2", ct, userId, id);

    public Task<string?> KeptAiCalendarAsync(Guid userId, CancellationToken ct = default) =>
        db.ScalarAsync<string>("select kept_ai_calendar_id from google_state where user_id = $1", ct, userId);

    public Task SetKeptAiCalendarAsync(Guid userId, string? id, CancellationToken ct = default) =>
        db.ExecAsync("insert into google_state (user_id, kept_ai_calendar_id) values ($1, $2) on conflict (user_id) do update set kept_ai_calendar_id = $2", ct, userId, id);

    // ---------- calendars ----------

    private static CalendarRow ReadCal(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5), r.GetBoolean(6), r.GetString(7),
        r.GetBoolean(8), r.GetString(9), r.TextOrNull(10), r.IsDBNull(11) ? null : r.Time(11), r.Time(12), r.GetInt32(13), r.GetString(14), Calendar.Entries.EntryStore.Minutes(r, 15), r.GetBoolean(16), r.TextOrNull(17), r.IsDBNull(18) ? null : r.GetInt16(18), r.GetBoolean(19), r.GetBoolean(20), r.GetBoolean(21), r.GetBoolean(22), r.GetBoolean(23), r.GetBoolean(24));

    public Task<List<CalendarRow>> ListCalendarsAsync(Guid userId, CancellationToken ct = default) =>
        db.QueryAsync($"select {CalColumns} from google_calendar where user_id = $1 and hidden_at is null order by is_own desc, is_ai, is_extra, lower(summary)", ReadCal, ct, userId);

    public Task<CalendarRow?> FindCalendarAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        db.FirstAsync($"select {CalColumns} from google_calendar where user_id = $1 and id = $2", ReadCal, ct, userId, id);

    /// <summary>THE person's own calendar (the planner, add_entry): neither the AI's calendar nor one the person made besides it.</summary>
    public Task<CalendarRow?> OwnCalendarAsync(Guid userId, CancellationToken ct = default) =>
        db.FirstAsync($"select {CalColumns} from google_calendar where user_id = $1 and is_own and not is_ai and not is_extra", ReadCal, ct, userId);

    /// <summary>The calendar the person gave the AI, or null.</summary>
    public Task<CalendarRow?> AiCalendarAsync(Guid userId, CancellationToken ct = default) =>
        db.FirstAsync($"select {CalColumns} from google_calendar where user_id = $1 and is_ai", ReadCal, ct, userId);

    public Task<List<CalendarRow>> DueCalendarsAsync(Guid userId, CancellationToken ct = default) =>
        db.QueryAsync($"select {CalColumns} from google_calendar where user_id = $1 and chosen and hidden_at is null and next_sync_at <= $2 order by is_own desc", ReadCal, ct, userId, clock.GetUtcNow());

    /// <summary>Adds the calendars Google lists, updates names and roles, hides those that are gone. The own calendar is never touched by the list.</summary>
    public async Task UpsertCalendarsAsync(Guid userId, IReadOnlyList<GoogleCalendarInfo> listed, CancellationToken ct = default)
    {
        // the account is told by the id of its primary calendar (GoogleProvider)
        var account = listed.FirstOrDefault(c => c.Primary)?.Id;
        await db.InTransactionAsync(async (conn, tx) =>
        {
            foreach (var c in listed)
            {
                var owned = c.OwnedBy(account);
                // a calendar that became (or stopped being) the person's own is read whole again: what is kept of its events differs
                await conn.ExecAsync(tx, "update entry set google_etag = null where user_id = $1 and calendar_id in (select id from google_calendar where user_id = $1 and google_id = $2 and not is_own and owned <> $3)", ct, userId, c.Id, owned);
                await conn.ExecAsync(tx, "update google_calendar set sync_token = null, sync_state = 'needs_full', next_sync_at = now() where user_id = $1 and google_id = $2 and not is_own and owned <> $3", ct, userId, c.Id, owned);
                // a calendar of the app that was kept at a disconnect gets the id it had: what waits for it still names it
                await conn.ExecAsync(tx, """
                    insert into google_calendar (id, user_id, google_id, summary, access_role, default_reminders, google_color_hex, owned)
                    values (coalesce((select (kept_ids->>$3::text)::uuid from google_state where user_id = $2), $1), $2, $3, $4, $5, $6, $7, $8)
                    on conflict (user_id, google_id) do update set summary = $4, access_role = $5, default_reminders = $6, google_color_hex = coalesce($7, google_calendar.google_color_hex), hidden_at = null, owned = $8
                    """, ct, Ids.New(), userId, c.Id, c.Summary, c.AccessRole, Calendar.Entries.EntryStore.Smallints(c.DefaultReminders), c.BackgroundColor, owned);
            }
            var ids = listed.Select(c => c.Id).ToArray();
            // a change that still waits for a calendar that left the list cannot be sent any more: it is told, never dropped in silence
            await Calendar.Entries.EntryStore.DroppedAsync(conn, tx, userId, "e.readonly and e.calendar_id in (select id from google_calendar where user_id = $1 and not (google_id = any($2)) and hidden_at is null and not is_own)", [ids], ct);
            await conn.ExecAsync(tx, "delete from entry where user_id = $1 and readonly and calendar_id in (select id from google_calendar where user_id = $1 and not (google_id = any($2)) and hidden_at is null and not is_own)", ct, userId, ids);
            await conn.ExecAsync(tx, "update google_calendar set hidden_at = $3, sync_token = null, sync_state = 'needs_full', owned = false where user_id = $1 and not (google_id = any($2)) and hidden_at is null and not is_own", ct, userId, ids, clock.GetUtcNow());
        }, ct);
    }

    /// <summary>After the kept calendars were taken back: their old ids are not handed out again.</summary>
    public Task ForgetKeptIdsAsync(Guid userId, CancellationToken ct = default) => db.ExecAsync("update google_state set kept_ids = null where user_id = $1", ct, userId);

    public Task AddOwnCalendarAsync(Guid userId, string googleId, string summary, CancellationToken ct = default) =>
        db.ExecAsync("""
            insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, ai_visibility) values ($1, $2, $3, $4, 'owner', true, true, 'all')
            on conflict (user_id, google_id) do update set is_own = true, chosen = true, hidden_at = null
            """, ct, Ids.New(), userId, googleId, summary);

    /// <summary>The AI's calendar as the app made it: an own one (the app writes into it) marked as the AI's, which sees all of it.</summary>
    public Task AddAiCalendarAsync(Guid userId, string googleId, string summary, CancellationToken ct = default) =>
        db.ExecAsync("""
            insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, is_ai, chosen, ai_visibility) values ($1, $2, $3, $4, 'owner', true, true, true, 'all')
            on conflict (user_id, google_id) do update set is_own = true, is_ai = true, chosen = true, ai_visibility = 'all', hidden_at = null
            """, ct, Ids.New(), userId, googleId, summary);

    public const int MaxExtraCalendars = 20;

    public async Task<int> ExtraCountAsync(Guid userId, CancellationToken ct = default) =>
        (int)await db.ScalarAsync<long>("select count(*) from google_calendar where user_id = $1 and is_extra", ct, userId);

    /// <summary>A calendar the person made besides the own one, as the app made it at Google: the app writes into it.</summary>
    public async Task<Guid> AddExtraCalendarAsync(Guid userId, string googleId, string summary, int? colour, bool shown = true, CancellationToken ct = default)
    {
        await db.ExecAsync("""
            insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, is_extra, chosen, ai_visibility, color_choice, shown) values ($1, $2, $3, $4, 'owner', true, true, true, 'none', $5, $6)
            on conflict (user_id, google_id) do update set is_own = true, is_extra = true, chosen = true, color_choice = $5, shown = $6, hidden_at = null
            """, ct, Ids.New(), userId, googleId, summary, (short?)colour, shown);
        return await db.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and google_id = $2", ct, userId, googleId);
    }

    public Task SetSummaryAsync(Guid userId, Guid id, string summary, CancellationToken ct = default) =>
        db.ExecAsync("update google_calendar set summary = $3 where user_id = $1 and id = $2", ct, userId, id, summary);

    public Task<string?> KeptExtraCalendarsAsync(Guid userId, CancellationToken ct = default) =>
        db.ScalarAsync<string>("select kept_extra_calendars from google_state where user_id = $1", ct, userId);

    public Task SetKeptExtraCalendarsAsync(Guid userId, string? json, CancellationToken ct = default) =>
        db.ExecAsync("insert into google_state (user_id, kept_extra_calendars) values ($1, $2) on conflict (user_id) do update set kept_extra_calendars = $2", ct, userId, json);

    /// <summary>
    /// F37: a calendar the app made (the own one or the AI's) is gone at Google and a new one was made. Its local row (and so every entry that points to it) now stands for the new Google calendar; the events that were in the old one are gone, so every live entry of it is queued
    /// to be written again from the start (insert) with its attempts reset, and a queued delete is dropped (there is nothing left to delete). Only this person's rows (DATA-03); false when she has no such row.
    /// </summary>
    public Task<bool> RepointCalendarAsync(Guid userId, Guid calendarId, string newGoogleId, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            Guid? ownId = null;
            await using (var cmd = conn.Cmd(tx, "select id from google_calendar where user_id = $1 and id = $2 and is_own for update", userId, calendarId))
                if (await cmd.ExecuteScalarAsync(ct) is Guid id) ownId = id;
            if (ownId is null) return false;
            await conn.ExecAsync(tx, "update google_calendar set google_id = $3, hidden_at = null, sync_token = null, sync_state = 'needs_full', synced_at = null, next_sync_at = now() where user_id = $1 and id = $2", ct, userId, ownId, newGoogleId);
            await conn.ExecAsync(tx, "delete from outbox where user_id = $1 and op = 'delete' and entry_id in (select id from entry where user_id = $1 and calendar_id = $2)", ct, userId, ownId);
            await conn.ExecAsync(tx, "update entry set google_event_id = null, google_etag = null, google_updated = null where user_id = $1 and calendar_id = $2 and not readonly", ct, userId, ownId);
            await conn.ExecAsync(tx, """
                insert into outbox (entry_id, user_id, op)
                select e.id, e.user_id, 'insert' from entry e where e.user_id = $1 and e.calendar_id = $2 and not e.readonly and e.deleted_at is null
                on conflict (entry_id) do update set op = 'insert', sent = null, attempts = 0, next_try_at = now(), last_error = null, version = nextval('outbox_version')
                """, ct, userId, ownId);
            return true;
        }, ct);

    /// <remarks>
    /// The AI's right to write a calendar goes with what it may see: it stays only while that is "everything", and only on a calendar of the person's own that is not THE own one or the AI's (those have their own rules). On a Google
    /// calendar of the person's own it also goes with "edit in the app": taken back there, it does not come back with that switch.
    /// </remarks>
    public Task<int> SetCalendarFlagsAsync(Guid userId, Guid id, bool? chosen, string? aiVisibility, bool? shared, string? familyVisibility, CancellationToken ct = default, bool? appEdit = null, bool? aiEdit = null) =>
        db.ExecAsync("""
            update google_calendar set
              chosen = case when is_own then true else coalesce($3, chosen) end,
              ai_visibility = coalesce($4, ai_visibility),
              shared_with_family = coalesce($5, shared_with_family),
              family_visibility = coalesce($6, family_visibility),
              next_sync_at = case when coalesce($3, chosen) and not chosen then now() else next_sync_at end,
              app_edit = case when owned and not is_own then coalesce($7, app_edit) else app_edit end,
              ai_edit = coalesce($8, ai_edit) and coalesce($4, ai_visibility) = 'all' and (is_extra or (owned and not is_own and coalesce($7, app_edit)))
            where user_id = $1 and id = $2
            """, ct, userId, id, chosen, aiVisibility, shared, familyVisibility, appEdit, aiEdit);

    /// <summary>The person's own colour for one calendar (0 to 9), null: as in Google. Returns 0 for a calendar that is not theirs.</summary>
    public Task<int> SetColourAsync(Guid userId, Guid id, int? choice, CancellationToken ct = default) =>
        db.ExecAsync("update google_calendar set color_choice = $3 where user_id = $1 and id = $2", ct, userId, id, (short?)choice);

    /// <summary>Whether a change of an entry of this calendar (one the app did not make) still waits to be sent: forgetting the calendar now would lose it in silence.</summary>
    public async Task<bool> WritesWaitAsync(Guid userId, Guid calendarId, CancellationToken ct = default) =>
        await db.ScalarAsync<bool>("select exists (select 1 from outbox o join entry e on e.id = o.entry_id and e.user_id = o.user_id where o.user_id = $1 and e.calendar_id = $2 and e.readonly)", ct, userId, calendarId);

    /// <summary>Un-ticking a calendar deletes what was read from it (ARCHITECTURE.md 11, point 6).</summary>
    public Task ForgetCalendarContentAsync(Guid userId, Guid calendarId, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecAsync(tx, "delete from entry where user_id = $1 and calendar_id = $2 and readonly", ct, userId, calendarId);
            await conn.ExecAsync(tx, "update google_calendar set sync_token = null, sync_state = 'needs_full', synced_at = null where user_id = $1 and id = $2", ct, userId, calendarId);
        }, ct);

    /// <summary>
    /// What the app keeps of a person's Google data goes, in one transaction: the cached events of read calendars, the own calendar's entries when the person does not keep the calendar, the queue, the notices and the calendars themselves. The connection
    /// itself is the base's (<c>OutsideConnect.DisconnectAsync</c>), which the caller runs after this. <paramref name="keepOwnCalendarId"/> and <paramref name="keepAiCalendarId"/> are remembered for a reconnect to the same account.
    /// </summary>
    public Task ForgetAllAsync(Guid userId, bool dropOwnEntries, string? keepOwnCalendarId, string? keepAiCalendarId = null, CancellationToken ct = default, string? keepExtras = null) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecAsync(tx, "insert into google_state (user_id, kept_own_calendar_id, kept_ai_calendar_id, calendars_synced_at, kept_extra_calendars) values ($1, $2, $3, null, $4) on conflict (user_id) do update set kept_own_calendar_id = $2, kept_ai_calendar_id = $3, calendars_synced_at = null, kept_extra_calendars = $4", ct, userId, keepOwnCalendarId, keepAiCalendarId, keepExtras);
            await conn.ExecAsync(tx, "delete from sync_notice where user_id = $1", ct, userId);
            // what still waits and will not be sent is told: the writes into the person's own Google calendars, and of a calendar that is kept a move that was not finished
            // of the app's calendars that are kept, the waiting writes stay with their entries (author, moves, tries); what belongs to none that is kept is told
            await Calendar.Entries.EntryStore.DroppedAsync(conn, tx, userId, """
                (e.readonly or not $2 and e.calendar_id in (select g.id from google_calendar g where g.user_id = $1 and (g.is_ai and not $3 or g.is_extra and not $4 or g.is_own and not g.is_ai and not g.is_extra and not $5)))
                """, [dropOwnEntries, keepAiCalendarId is not null, keepExtras is not null, keepOwnCalendarId is not null], ct);
            await conn.ExecAsync(tx, "update google_state set kept_ids = (select jsonb_object_agg(google_id, id) from google_calendar where user_id = $1 and is_own and not $2) where user_id = $1", ct, userId, dropOwnEntries);
            await conn.ExecAsync(tx, "delete from entry where user_id = $1 and readonly and fixed_source_id is null", ct, userId);     // fixed dates do not belong to Google
            if (dropOwnEntries) await conn.ExecAsync(tx, "delete from entry where user_id = $1 and calendar_id is not null", ct, userId);
            // kept: the event ids stay, with the mark which calendar they belong to; EntryStore.AdoptKeptAsync takes them back (or ForgetKeptAsync forgets them)
            else await conn.ExecAsync(tx, """
                update entry e set kept_calendar = case when g.is_ai then 'ai' when g.is_extra then 'extra' else 'own' end, kept_google_calendar = case when g.is_extra then g.google_id end, kept_at = now(), calendar_id = null
                from google_calendar g where g.id = e.calendar_id and g.user_id = e.user_id and e.user_id = $1
                """, ct, userId);
            await conn.ExecAsync(tx, "delete from outbox where user_id = $1 and entry_id not in (select id from entry where user_id = $1 and kept_calendar is not null)", ct, userId);
            await conn.ExecAsync(tx, "delete from google_calendar where user_id = $1", ct, userId);
        }, ct);

    /// <param name="read">The calendar was read: only then "last good read" (<c>synced_at</c>) moves.</param>
    public Task SaveSyncAsync(Guid calendarId, string? syncToken, string state, DateTimeOffset next, int idleStreak, bool read, CancellationToken ct = default) =>
        db.ExecAsync("update google_calendar set sync_token = $2, sync_state = $3, next_sync_at = $4, idle_streak = $5, synced_at = case when $7 then $6 else synced_at end where id = $1", ct,
            calendarId, syncToken, state, next, idleStreak, clock.GetUtcNow(), read);

    public Task RescheduleAsync(Guid calendarId, DateTimeOffset next, CancellationToken ct = default) =>
        db.ExecAsync("update google_calendar set next_sync_at = $2 where id = $1", ct, calendarId, next);

    /// <summary>After a round that began at <paramref name="since"/>: whether the person is still connected, every ticked calendar was read in it and no write is still failing (DATA-03: only her rows).</summary>
    public Task<bool> RoundWorkedAsync(Guid userId, DateTimeOffset since, CancellationToken ct = default) =>
        db.ScalarAsync<bool>("""
            select exists (select 1 from outside_accounts where user_id = $1 and provider = 'google' and state = 'connected')
              and not exists (select 1 from google_calendar where user_id = $1 and chosen and hidden_at is null and (sync_state = 'error' or synced_at is null or synced_at < $2))
              and not exists (select 1 from outbox where user_id = $1 and attempts > 0)
            """, ct, userId, since.AddMilliseconds(-1));

    /// <summary>"Sync now": the person's calendars are due at once and her waiting outbox rows are tried at once (R3-6; DATA-03: only her rows).</summary>
    public async Task SyncNowAsync(Guid userId, CancellationToken ct = default)
    {
        await db.ExecAsync("update google_calendar set next_sync_at = now(), idle_streak = 0 where user_id = $1 and chosen", ct, userId);
        await db.ExecAsync("update outbox set next_try_at = now() where user_id = $1 and next_try_at > now()", ct, userId);
    }
}

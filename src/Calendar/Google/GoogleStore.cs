using Base.Accounts;
using Base.Core;
using Base.Data;
using Npgsql;

namespace Calendar.Google;

public sealed record FlowRow(Guid UserId, string Verifier, string SessionHash, string? Code, string Purpose = "connect");

public sealed record GoogleClientRow(string ClientId, string ClientSecret);

public sealed record ConnectionRow(Guid UserId, string? AccountLabel, string? RefreshToken, string? AccessToken, DateTimeOffset? AccessExpiresAt, string Scopes,
    string Status, string? StatusReason, DateTimeOffset? ConnectedAt, DateTimeOffset? LastOkAt, DateTimeOffset? CalendarsSyncedAt, DateTimeOffset? ActiveUntil);

public sealed record CalendarRow(Guid Id, Guid UserId, string GoogleId, string Summary, string AccessRole, bool IsOwn, bool Chosen, string AiVisibility,
    bool SharedWithFamily, string FamilyVisibility, string? SyncToken, DateTimeOffset? SyncedAt, DateTimeOffset NextSyncAt, int IdleStreak, string SyncState);

/// <summary>
/// Everything the Google part keeps in the database. Tokens and the client secret go through <see cref="SecretBox"/> (bound to an owner id, so a copied
/// value of one person cannot be read as another's) and are only ever handed to server code, never to a response.
/// </summary>
public sealed class GoogleStore(NpgsqlDataSource db, SecretBox box, TimeProvider clock)
{
    /// <summary>The owner id the installation's client secret is encrypted for.</summary>
    private static readonly Guid ClientOwner = new("00000000-0000-7000-8000-00000000c11e");

    private const string ConnColumns = "user_id, account_label, refresh_token_enc, access_token_enc, access_expires_at, scopes, status, status_reason, connected_at, last_ok_at, calendars_synced_at, active_until";
    private const string CalColumns = "id, user_id, google_id, summary, access_role, is_own, chosen, ai_visibility, shared_with_family, family_visibility, sync_token, synced_at, next_sync_at, idle_streak, sync_state";

    private string Seal(string plain, Guid owner) => Convert.ToBase64String(box.Encrypt(plain, owner));

    /// <summary>A value that cannot be read (another key) gives "": the connection then fails as a lost token instead of the server.</summary>
    private string Open(string stored, Guid owner)
    {
        try { return box.Decrypt(Convert.FromBase64String(stored), owner) ?? ""; }
        catch (FormatException) { return ""; }
    }

    // ---------- the installation's client ----------

    public async Task<GoogleClientRow?> GetClientAsync(CancellationToken ct = default) =>
        await db.FirstAsync("select client_id, client_secret_enc from google_client where id = 1",
            r => new GoogleClientRow(r.GetString(0), Open(r.GetString(1), ClientOwner)), ct);

    public async Task<string?> GetClientIdAsync(CancellationToken ct = default) => await db.ScalarAsync<string>("select client_id from google_client where id = 1", ct);

    public Task SetClientAsync(string clientId, string clientSecret, CancellationToken ct = default) =>
        db.ExecAsync("""
            insert into google_client (id, client_id, client_secret_enc) values (1, $1, $2)
            on conflict (id) do update set client_id = $1, client_secret_enc = $2, updated_at = now()
            """, ct, clientId, Seal(clientSecret, ClientOwner));

    // ---------- the connection of a person ----------

    private ConnectionRow ReadConn(NpgsqlDataReader r)
    {
        var id = r.GetGuid(0);
        return new(id, r.TextOrNull(1), r.TextOrNull(2) is { } rt ? Open(rt, id) : null, r.TextOrNull(3) is { } at ? Open(at, id) : null,
            r.IsDBNull(4) ? null : r.Time(4), r.GetString(5), r.GetString(6), r.TextOrNull(7),
            r.IsDBNull(8) ? null : r.Time(8), r.IsDBNull(9) ? null : r.Time(9), r.IsDBNull(10) ? null : r.Time(10), r.IsDBNull(11) ? null : r.Time(11));
    }

    public Task<ConnectionRow?> GetConnectionAsync(Guid userId, CancellationToken ct = default) =>
        db.FirstAsync($"select {ConnColumns} from google_connection where user_id = $1", ReadConn, ct, userId);

    public Task<bool> AnyNeedsReconnectAsync(CancellationToken ct = default) =>
        db.ScalarAsync<bool>("select exists (select 1 from google_connection where status = 'needs_reconnect')", ct);

    public Task<List<Guid>> ConnectedUsersAsync(CancellationToken ct = default) =>
        db.QueryAsync("select c.user_id from google_connection c join users u on u.id = c.user_id where c.status = 'connected' and u.state = 'active'", r => r.GetGuid(0), ct);

    public Task SaveTokensAsync(Guid userId, string? refreshToken, string accessToken, DateTimeOffset expiresAt, string scopes, string? accountLabel, CancellationToken ct = default) =>
        db.ExecAsync("""
            insert into google_connection (user_id, refresh_token_enc, access_token_enc, access_expires_at, scopes, account_label, status, status_reason, connected_at, last_ok_at)
            values ($1, $2, $3, $4, $5, $6, 'connected', null, $7, $7)
            on conflict (user_id) do update set
              refresh_token_enc = coalesce($2, google_connection.refresh_token_enc), access_token_enc = $3, access_expires_at = $4,
              scopes = case when $5 = '' then google_connection.scopes else $5 end,
              account_label = coalesce($6, google_connection.account_label),
              status = 'connected', status_reason = null,
              connected_at = coalesce(google_connection.connected_at, $7), last_ok_at = $7
            """, ct, userId, refreshToken is null ? null : Seal(refreshToken, userId), Seal(accessToken, userId), expiresAt, scopes, accountLabel, clock.GetUtcNow());

    public Task SaveAccessTokenAsync(Guid userId, string accessToken, DateTimeOffset expiresAt, CancellationToken ct = default) =>
        db.ExecAsync("update google_connection set access_token_enc = $2, access_expires_at = $3, last_ok_at = $4 where user_id = $1 and status = 'connected' and refresh_token_enc is not null", ct, userId, Seal(accessToken, userId), expiresAt, clock.GetUtcNow());

    public Task SetAccountLabelAsync(Guid userId, string label, CancellationToken ct = default) =>
        db.ExecAsync("update google_connection set account_label = $2 where user_id = $1", ct, userId, label);

    public Task SetStatusAsync(Guid userId, string status, string? reason, CancellationToken ct = default) =>
        db.ExecAsync("update google_connection set status = $2, status_reason = $3 where user_id = $1", ct, userId, status, reason);

    public Task TouchActiveAsync(Guid userId, TimeSpan span, CancellationToken ct = default) =>
        db.ExecAsync("update google_connection set active_until = $2 where user_id = $1", ct, userId, clock.GetUtcNow() + span);

    public Task MarkCalendarsSyncedAsync(Guid userId, CancellationToken ct = default) =>
        db.ExecAsync("update google_connection set calendars_synced_at = $2 where user_id = $1", ct, userId, clock.GetUtcNow());

    // ---------- the sign-in flow at Google ----------

    public Task SaveFlowAsync(string stateHash, Guid userId, string verifier, string sessionHash, string purpose = "connect", CancellationToken ct = default) =>
        db.ExecAsync("insert into google_oauth_flow (state_hash, user_id, verifier_enc, session_hash, purpose) values ($1, $2, $3, $4, $5)", ct, stateHash, userId, Seal(verifier, userId), sessionHash, purpose);

    /// <summary>Takes the flow once (it is deleted by the read) and only while it is younger than 10 minutes.</summary>
    public Task<FlowRow?> TakeFlowAsync(string stateHash, CancellationToken ct = default) =>
        db.FirstAsync("delete from google_oauth_flow where state_hash = $1 and created_at > now() - interval '10 minutes' returning user_id, verifier_enc, session_hash, code_enc, purpose",
            r => { var id = r.GetGuid(0); return new FlowRow(id, r.TextOrNull(1) is { } v ? Open(v, id) : "", r.TextOrNull(2) ?? "", r.TextOrNull(3) is { } c ? Open(c, id) : null, r.GetString(4)); }, ct, stateHash);

    /// <summary>The code that came back from Google waits in the flow until the person's own session finishes it.</summary>
    public Task<int> SetFlowCodeAsync(string stateHash, Guid userId, string code, CancellationToken ct = default) =>
        db.ExecAsync("update google_oauth_flow set code_enc = $3 where state_hash = $1 and user_id = $2 and code_enc is null and created_at > now() - interval '10 minutes'", ct, stateHash, userId, Seal(code, userId));

    public Task<Guid?> FlowUserAsync(string stateHash, CancellationToken ct = default) =>
        db.ScalarAsync<Guid?>("select user_id from google_oauth_flow where state_hash = $1 and created_at > now() - interval '10 minutes'", ct, stateHash);

    public Task PurgeFlowsAsync(CancellationToken ct = default) =>
        db.ExecAsync("delete from google_oauth_flow where created_at < now() - interval '10 minutes'", ct);

    // ---------- one account, one person; the kept own calendar; tokens of deleted people ----------

    public Task<Guid?> AccountHolderAsync(string label, CancellationToken ct = default) =>
        db.ScalarAsync<Guid?>("select user_id from google_connection where lower(account_label) = lower($1)", ct, label);

    public Task<string?> KeptOwnCalendarAsync(Guid userId, CancellationToken ct = default) =>
        db.ScalarAsync<string>("select kept_own_calendar_id from google_connection where user_id = $1", ct, userId);

    public Task SetKeptOwnCalendarAsync(Guid userId, string? id, CancellationToken ct = default) =>
        db.ExecAsync("update google_connection set kept_own_calendar_id = $2 where user_id = $1", ct, userId, id);

    /// <summary>Takes what the trigger left of deleted people's tokens, ready to be revoked.</summary>
    public async Task<List<(Guid User, string Token)>> TakeRevokeQueueAsync(CancellationToken ct = default)
    {
        var rows = await db.QueryAsync("delete from google_revoke_queue where id in (select id from google_revoke_queue order by id limit 20) returning user_id, token_enc", r => (r.GetGuid(0), r.GetString(1)), ct);
        return rows.Select(r => (r.Item1, Open(r.Item2, r.Item1))).Where(r => r.Item2.Length > 0).ToList();
    }

    public Task PurgeRevokeQueueAsync(CancellationToken ct = default) =>
        db.ExecAsync("delete from google_revoke_queue where created_at < now() - interval '7 days'", ct);

    /// <summary>After a failed read of the list the next try is in ten minutes, not at the next tick.</summary>
    public Task DelayCalendarListAsync(Guid userId, CancellationToken ct = default) =>
        db.ExecAsync("update google_connection set calendars_synced_at = $2 where user_id = $1", ct, userId, clock.GetUtcNow().AddHours(-6).AddMinutes(10));

    // ---------- calendars ----------

    private static CalendarRow ReadCal(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5), r.GetBoolean(6), r.GetString(7),
        r.GetBoolean(8), r.GetString(9), r.TextOrNull(10), r.IsDBNull(11) ? null : r.Time(11), r.Time(12), r.GetInt32(13), r.GetString(14));

    public Task<List<CalendarRow>> ListCalendarsAsync(Guid userId, CancellationToken ct = default) =>
        db.QueryAsync($"select {CalColumns} from google_calendar where user_id = $1 and hidden_at is null order by is_own desc, lower(summary)", ReadCal, ct, userId);

    public Task<CalendarRow?> FindCalendarAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        db.FirstAsync($"select {CalColumns} from google_calendar where user_id = $1 and id = $2", ReadCal, ct, userId, id);

    public Task<CalendarRow?> OwnCalendarAsync(Guid userId, CancellationToken ct = default) =>
        db.FirstAsync($"select {CalColumns} from google_calendar where user_id = $1 and is_own", ReadCal, ct, userId);

    public Task<List<CalendarRow>> DueCalendarsAsync(Guid userId, CancellationToken ct = default) =>
        db.QueryAsync($"select {CalColumns} from google_calendar where user_id = $1 and chosen and hidden_at is null and next_sync_at <= $2 order by is_own desc", ReadCal, ct, userId, clock.GetUtcNow());

    /// <summary>Adds the calendars Google lists, updates names and roles, hides those that are gone. The own calendar is never touched by the list.</summary>
    public async Task UpsertCalendarsAsync(Guid userId, IReadOnlyList<GoogleCalendarInfo> listed, CancellationToken ct = default)
    {
        await db.InTransactionAsync(async (conn, tx) =>
        {
            foreach (var c in listed)
                await conn.ExecAsync(tx, """
                    insert into google_calendar (id, user_id, google_id, summary, access_role) values ($1, $2, $3, $4, $5)
                    on conflict (user_id, google_id) do update set summary = $4, access_role = $5, hidden_at = null
                    """, ct, Ids.New(), userId, c.Id, c.Summary, c.AccessRole);
            var ids = listed.Select(c => c.Id).ToArray();
            await conn.ExecAsync(tx, "delete from entry where user_id = $1 and readonly and calendar_id in (select id from google_calendar where user_id = $1 and not (google_id = any($2)) and hidden_at is null and not is_own)", ct, userId, ids);
            await conn.ExecAsync(tx, "update google_calendar set hidden_at = $3, sync_token = null, sync_state = 'needs_full' where user_id = $1 and not (google_id = any($2)) and hidden_at is null and not is_own", ct, userId, ids, clock.GetUtcNow());
        }, ct);
    }

    public Task AddOwnCalendarAsync(Guid userId, string googleId, string summary, CancellationToken ct = default) =>
        db.ExecAsync("""
            insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen) values ($1, $2, $3, $4, 'owner', true, true)
            on conflict (user_id, google_id) do update set is_own = true, chosen = true, hidden_at = null
            """, ct, Ids.New(), userId, googleId, summary);

    public Task<int> SetCalendarFlagsAsync(Guid userId, Guid id, bool? chosen, string? aiVisibility, bool? shared, string? familyVisibility, CancellationToken ct = default) =>
        db.ExecAsync("""
            update google_calendar set
              chosen = case when is_own then true else coalesce($3, chosen) end,
              ai_visibility = coalesce($4, ai_visibility),
              shared_with_family = coalesce($5, shared_with_family),
              family_visibility = coalesce($6, family_visibility),
              next_sync_at = case when coalesce($3, chosen) and not chosen then now() else next_sync_at end
            where user_id = $1 and id = $2
            """, ct, userId, id, chosen, aiVisibility, shared, familyVisibility);

    /// <summary>Un-ticking a calendar deletes what was read from it (ARCHITECTURE.md 11, point 6).</summary>
    public Task ForgetCalendarContentAsync(Guid userId, Guid calendarId, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecAsync(tx, "delete from entry where user_id = $1 and calendar_id = $2 and readonly", ct, userId, calendarId);
            await conn.ExecAsync(tx, "update google_calendar set sync_token = null, sync_state = 'needs_full', synced_at = null where user_id = $1 and id = $2", ct, userId, calendarId);
        }, ct);

    /// <summary>
    /// Disconnect, in one transaction (so an in-flight refresh cannot write a token back): the cached events of read calendars go, the own calendar's entries stay when the
    /// person keeps the calendar, the notices, the account label and the tokens go. <paramref name="keepOwnCalendarId"/> is remembered for a reconnect to the same account.
    /// </summary>
    public Task ForgetAllAsync(Guid userId, bool dropOwnEntries, string? keepOwnCalendarId, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecAsync(tx, "update google_connection set refresh_token_enc = null, access_token_enc = null, access_expires_at = null, status = 'revoked', status_reason = null, scopes = '', calendars_synced_at = null, account_label = null, kept_own_calendar_id = $2 where user_id = $1", ct, userId, keepOwnCalendarId);
            await conn.ExecAsync(tx, "delete from entry where user_id = $1 and readonly and fixed_source_id is null", ct, userId);     // fixed dates do not belong to Google
            if (dropOwnEntries) await conn.ExecAsync(tx, "delete from entry where user_id = $1 and calendar_id is not null", ct, userId);
            else await conn.ExecAsync(tx, "update entry set google_event_id = null, google_etag = null, google_updated = null, calendar_id = null where user_id = $1 and calendar_id is not null", ct, userId);
            await conn.ExecAsync(tx, "delete from outbox where user_id = $1", ct, userId);
            await conn.ExecAsync(tx, "delete from sync_notice where user_id = $1", ct, userId);
            await conn.ExecAsync(tx, "delete from google_calendar where user_id = $1", ct, userId);
        }, ct);

    public Task SaveSyncAsync(Guid calendarId, string? syncToken, string state, DateTimeOffset next, int idleStreak, CancellationToken ct = default) =>
        db.ExecAsync("update google_calendar set sync_token = $2, sync_state = $3, next_sync_at = $4, idle_streak = $5, synced_at = case when $3 = 'error' then synced_at else $6 end where id = $1", ct,
            calendarId, syncToken, state, next, idleStreak, clock.GetUtcNow());

    public Task RescheduleAsync(Guid calendarId, DateTimeOffset next, CancellationToken ct = default) =>
        db.ExecAsync("update google_calendar set next_sync_at = $2 where id = $1", ct, calendarId, next);

    public Task SyncNowAsync(Guid userId, CancellationToken ct = default) =>
        db.ExecAsync("update google_calendar set next_sync_at = now(), idle_streak = 0 where user_id = $1 and chosen", ct, userId);
}

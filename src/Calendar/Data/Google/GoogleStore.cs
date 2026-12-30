using Base.Core;
using Base.Data;
using Npgsql;

namespace Calendar.Google;

/// <summary>The number of one Google account of one person. A token is only ever asked for one of these, and they come from the person's own rows: a calendar's row, or the list of their accounts.</summary>
public readonly record struct AccountKey(Guid UserId, Guid Id);

/// <summary>
/// What the app knows of one Google account of a person: the base's row (<c>outside_accounts</c>: the label, the scopes, the state) joined with what the sync keeps for the account (<c>google_account</c>) and for the person (<c>google_state</c>).
/// No token is in it: tokens are the base's and reach a worker only through <c>OutsideTokens</c>. The label is personal: never in a log or an address.
/// </summary>
public sealed record AccountRow(Guid UserId, Guid Id, string Label, string Scopes, string Status, bool IsDefault, DateTimeOffset ConnectedAt, DateTimeOffset? CalendarsSyncedAt, DateTimeOffset? ActiveUntil)
{
    public AccountKey Key => new(UserId, Id);
    public bool Connected => Status == "connected";
}

/// <summary>A calendar as a write of the AI sees it (<see cref="GoogleStore.AiTargetSql"/>).</summary>
public sealed record AiTarget(Guid Id, string Summary, bool Freed, bool Seen, bool IsPlan);

/// <summary>
/// One calendar as one account of the person sees it. <c>Twin</c>: the same Google calendar is read through another account of the person; this row is never read, never shown and holds nothing. <c>AccountId</c> is null only for a row
/// whose connection ended without the app being told (before several accounts).
/// </summary>
public sealed record CalendarRow(Guid Id, Guid UserId, string GoogleId, string Summary, string AccessRole, bool IsOwn, bool Chosen, string AiVisibility,
    bool SharedWithFamily, string FamilyVisibility, string? SyncToken, DateTimeOffset? SyncedAt, DateTimeOffset NextSyncAt, int IdleStreak, string SyncState, int[]? DefaultReminders = null, bool IsAi = false, string? ColorHex = null, int? ColorChoice = null, bool Shown = true, bool IsExtra = false, bool Owned = false, bool AppEdit = true, bool AiEdit = false, bool MayWrite = false,
    Guid? AccountId = null, bool Twin = false, bool Picked = false, string? Account = null)
{
    /// <summary>A Google calendar of the person's own that the app did not make and may write: theirs, the right was given at the connect (<c>MayWrite</c>) and the person's switch is on.</summary>
    public bool Editable => !IsOwn && Owned && AppEdit && MayWrite && Chosen;

    /// <summary>The colour the calendar has in the views (0 to 9); null when neither the person nor Google gave one.</summary>
    public int? Colour => Calendar.Views.CalendarColours.Of(ColorChoice, ColorHex);
}

/// <summary>What a disconnect kept of the app's calendars of one account: their ids at Google (the extra ones as a list with name, colour and whether shown).</summary>
public sealed record KeptCalendars(string? Own, string? Ai, string? Extras);

/// <summary>
/// A lock of a person's Google work (a session-level advisory lock on a connection of its own, kept until it is disposed). It lives with the connection, so it also holds across instances and is let go when the process dies.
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
/// Everything the Google part keeps in the database besides the connections themselves (the base's outside accounts keep those): the person's calendars by account, when each list was read, whether the app is open and the app's calendars
/// kept at a disconnect. Every statement names the owner (DATA-03). The stores open connections of their own (the sync runs without a request).
/// </summary>
public sealed partial class GoogleStore(NpgsqlDataSource db, TimeProvider clock)
{
    /// <summary>The provider's name in the base's outside accounts.</summary>
    public const string Provider = "google";

    /// <summary>How many Google accounts one person connects (the base's limit for this app).</summary>
    public const int MaxAccounts = 5;

    /// <summary>Whether a calendar the person reads is one the AI may see nothing of ($1 owner): its busy times are then missing from what the AI is told.</summary>
    internal const string HiddenFromAiSql = "select exists (select 1 from google_calendar where user_id = $1 and chosen and hidden_at is null and not is_ai and ai_visibility = 'none')";

    /// <summary>The one rule of what the AI may see of a calendar <c>g</c> (ARCHITECTURE.md 6.6): the person's choice, on every calendar, also on those the app made; only the AI's own calendar is always open to it.</summary>
    internal const string AiAll = "coalesce(g.is_ai or g.ai_visibility = 'all', false)", AiAny = "coalesce(g.is_ai or g.ai_visibility <> 'none', false)";          // never null: an entry without a calendar joins none

    /// <summary>An entry <c>e</c> that is in no calendar: the person's own here. One that waits for a calendar of their own kept at a disconnect stays closed, as that calendar may have been.</summary>
    internal const string AiLoose = "(g.id is null and e.kept_calendar is distinct from 'extra')";

    /// <summary>Whether the grant of the calendar's account holds the right to write the person's own calendars (a connection made before that right keeps reading).</summary>
    internal const string MayWriteSql = "exists (select 1 from outside_accounts a where a.id = google_calendar.account_id and a.user_id = google_calendar.user_id and a.provider = 'google' and '" + GoogleScopes.EventsOwned + "' = any (string_to_array(a.scopes, ' ')))";

    private const string LabelSql = "(select a.account_label from outside_accounts a where a.id = google_calendar.account_id and a.user_id = google_calendar.user_id and a.provider = 'google')";

    private const string CalColumns = "id, user_id, google_id, summary, access_role, is_own, chosen, ai_visibility, shared_with_family, family_visibility, sync_token, synced_at, next_sync_at, idle_streak, sync_state, default_reminders, is_ai, google_color_hex, color_choice, shown, is_extra, owned, app_edit, ai_edit, "
        + MayWriteSql + ", account_id, twin, picked, " + LabelSql;

    // ---------- the locks ----------

    // The key space of the app's advisory locks: hashtextextended(text, seed). Seeds in use: 7 (the plan), 8 (routines), 9 (the app door), 11 (fixed dates); these locks are seed 21 with their own text, session locks (the others are per transaction).
    private const string TryLockSql = "select pg_try_advisory_lock(hashtextextended('google:' || $1::text, 21))";
    internal const string UnlockSql = "select pg_advisory_unlock(hashtextextended('google:' || $1::text, 21))";

    /// <summary>
    /// The lock over the person's calendar rows (the list, making, renaming and deleting a calendar, a disconnect): at once when it is free, else it is tried again every 50 ms for up to <paramref name="wait"/> (zero: once). Null when
    /// somebody else still holds it. The holder keeps one pooled connection until it disposes the lock. Whoever needs the lock of an account too takes that one first.
    /// </summary>
    public Task<PersonLock?> LockPersonAsync(Guid userId, TimeSpan wait, CancellationToken ct = default) => LockAsync(userId.ToString(), wait, ct);

    /// <summary>The lock over the reading and writing of ONE account: its round never runs twice at once, and no other account waits for it.</summary>
    public Task<PersonLock?> LockAccountAsync(AccountKey account, TimeSpan wait, CancellationToken ct = default) => LockAsync(account.UserId.ToString() + ":" + account.Id.ToString(), wait, ct);

    private async Task<PersonLock?> LockAsync(string key, TimeSpan wait, CancellationToken ct)
    {
        var conn = await db.OpenConnectionAsync(ct);
        try
        {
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

    // ---------- the accounts of a person ----------

    /// <summary>Every connected account of a person ($1), the longest connected first. The one statement behind the pages that list accounts.</summary>
    internal const string AccountsSql = """
        select a.user_id, a.id, a.account_label, a.scopes, a.state, a.is_default, a.connected_at, x.calendars_synced_at, s.active_until
        from outside_accounts a
        left join google_account x on x.user_id = a.user_id and x.label = lower(a.account_label)
        left join google_state s on s.user_id = a.user_id
        where a.user_id = $1 and a.provider = 'google' order by a.connected_at, a.id
        """;

    internal static AccountRow ReadAccount(NpgsqlDataReader r) =>
        new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5), r.Time(6), r.IsDBNull(7) ? null : r.Time(7), r.IsDBNull(8) ? null : r.Time(8));

    public Task<List<AccountRow>> AccountsAsync(Guid userId, CancellationToken ct = default) => db.QueryAsync(AccountsSql, ReadAccount, ct, userId);

    /// <summary>The person's account with this number, or null: a number of somebody else, or of nothing, is nothing.</summary>
    public async Task<AccountRow?> FindAccountAsync(Guid userId, Guid accountId, CancellationToken ct = default) => (await AccountsAsync(userId, ct)).FirstOrDefault(a => a.Id == accountId);

    /// <summary>The account that is meant when none is named (the base's default), or null when the person has none.</summary>
    public async Task<AccountRow?> DefaultAccountAsync(Guid userId, CancellationToken ct = default) => (await AccountsAsync(userId, ct)).FirstOrDefault(a => a.IsDefault);

    public Task<bool> AnyNeedsReconnectAsync(CancellationToken ct = default) =>
        db.ScalarAsync<bool>("select exists (select 1 from outside_accounts where provider = 'google' and state = 'needs_reconnect')", ct);

    /// <summary>The accounts the sync works for: connected (not "needs_reconnect") and of an active person; each person's default one first.</summary>
    public Task<List<AccountKey>> ConnectedAccountsAsync(CancellationToken ct = default) =>
        db.QueryAsync("select a.user_id, a.id from outside_accounts a join users u on u.id = a.user_id where a.provider = 'google' and a.state = 'connected' and u.state = 'active' and u.hub_ended_at is null order by a.user_id, a.is_default desc, a.connected_at, a.id",
            r => new AccountKey(r.GetGuid(0), r.GetGuid(1)), ct);

    public Task TouchActiveAsync(Guid userId, TimeSpan span, CancellationToken ct = default) =>
        db.ExecAsync("""
            insert into google_state (user_id, active_until) select $1, $2 where exists (select 1 from outside_accounts where user_id = $1 and provider = 'google')
            on conflict (user_id) do update set active_until = $2
            """, ct, userId, clock.GetUtcNow() + span);

    /// <summary>The account's row of the app, made at its first list read; a row of an earlier connection of the same address is taken on again.</summary>
    public Task EnsureAccountAsync(AccountKey account, string label, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecAsync(tx, "update google_account set account_id = null where user_id = $1 and account_id = $2 and label <> lower($3)", ct, account.UserId, account.Id, label);
            await conn.ExecAsync(tx, "insert into google_account (user_id, label, account_id) values ($1, lower($3), $2) on conflict (user_id, label) do update set account_id = $2", ct, account.UserId, account.Id, label);
        }, ct);

    public Task MarkCalendarsSyncedAsync(AccountKey account, CancellationToken ct = default) => SetListReadAsync(account, clock.GetUtcNow(), ct);

    /// <summary>After a failed read of the list the next try is in ten minutes, not at the next tick.</summary>
    public Task DelayCalendarListAsync(AccountKey account, CancellationToken ct = default) => SetListReadAsync(account, clock.GetUtcNow().AddHours(-6).AddMinutes(10), ct);

    // the row is made here too: an account whose first list read fails must wait like any other, not be asked again every round
    private Task SetListReadAsync(AccountKey account, DateTimeOffset at, CancellationToken ct) =>
        db.ExecAsync("""
            insert into google_account (user_id, label, account_id, calendars_synced_at) select user_id, lower(account_label), id, $3 from outside_accounts where user_id = $1 and id = $2
            on conflict (user_id, label) do update set account_id = $2, calendars_synced_at = $3
            """, ct, account.UserId, account.Id, at);

    // ---------- the app's calendars kept at a disconnect ----------

    public Task<KeptCalendars?> KeptAsync(Guid userId, string label, CancellationToken ct = default) =>
        db.FirstAsync("select kept_own_calendar_id, kept_ai_calendar_id, kept_extra_calendars::text from google_account where user_id = $1 and label = lower($2)",
            r => new KeptCalendars(r.TextOrNull(0), r.TextOrNull(1), r.TextOrNull(2)), ct, userId, label);

    public Task ClearKeptAiAsync(Guid userId, string label, CancellationToken ct = default) => db.ExecAsync("update google_account set kept_ai_calendar_id = null where user_id = $1 and label = lower($2)", ct, userId, label);

    public Task ClearKeptExtrasAsync(Guid userId, string label, CancellationToken ct = default) => db.ExecAsync("update google_account set kept_extra_calendars = null where user_id = $1 and label = lower($2)", ct, userId, label);

    /// <summary>The own calendar exists (found again or made anew): no kept one is waited for any more, of any account.</summary>
    public Task ClearKeptOwnAsync(Guid userId, CancellationToken ct = default) =>
        db.ExecAsync("update google_account set kept_own_calendar_id = null where user_id = $1", ct, userId);

    /// <summary>The account the own calendar was in when it was disconnected while other accounts stayed; null: nothing is asked.</summary>
    public Task<string?> OwnLeftAsync(Guid userId, CancellationToken ct = default) => db.ScalarAsync<string>("select own_left from google_state where user_id = $1", ct, userId);

    public Task SetOwnLeftAsync(Guid userId, string? label, CancellationToken ct = default) =>
        db.ExecAsync("insert into google_state (user_id, own_left) values ($1, lower($2)) on conflict (user_id) do update set own_left = lower($2)", ct, userId, label);

    // ---------- calendars ----------

    private static CalendarRow ReadCal(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetString(4), r.GetBoolean(5), r.GetBoolean(6), r.GetString(7),
        r.GetBoolean(8), r.GetString(9), r.TextOrNull(10), r.IsDBNull(11) ? null : r.Time(11), r.Time(12), r.GetInt32(13), r.GetString(14), Calendar.Entries.EntryStore.Minutes(r, 15), r.GetBoolean(16), r.TextOrNull(17), r.IsDBNull(18) ? null : r.GetInt16(18), r.GetBoolean(19), r.GetBoolean(20), r.GetBoolean(21), r.GetBoolean(22), r.GetBoolean(23), r.GetBoolean(24),
        r.IsDBNull(25) ? null : r.GetGuid(25), r.GetBoolean(26), r.GetBoolean(27), r.TextOrNull(28));

    /// <summary>The person's calendars, each Google calendar once.</summary>
    public Task<List<CalendarRow>> ListCalendarsAsync(Guid userId, CancellationToken ct = default) =>
        db.QueryAsync($"select {CalColumns} from google_calendar where user_id = $1 and hidden_at is null and not twin order by is_own desc, is_ai, is_extra, lower(summary), id", ReadCal, ct, userId);

    /// <summary>The calendars an account sees that are read through another one (only for the settings page, which says so).</summary>
    public Task<List<CalendarRow>> ListTwinsAsync(Guid userId, CancellationToken ct = default) =>
        db.QueryAsync($"select {CalColumns} from google_calendar where user_id = $1 and hidden_at is null and twin order by lower(summary), id", ReadCal, ct, userId);

    public Task<CalendarRow?> FindCalendarAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        db.FirstAsync($"select {CalColumns} from google_calendar where user_id = $1 and id = $2 and not twin", ReadCal, ct, userId, id);

    /// <summary>THE person's own calendar (the planner, add_entry): neither the AI's calendar nor one the person made besides it.</summary>
    public Task<CalendarRow?> OwnCalendarAsync(Guid userId, CancellationToken ct = default) =>
        db.FirstAsync($"select {CalColumns} from google_calendar where user_id = $1 and is_own and not is_ai and not is_extra", ReadCal, ct, userId);

    /// <summary>The calendar the person gave the AI, or null.</summary>
    public Task<CalendarRow?> AiCalendarAsync(Guid userId, CancellationToken ct = default) =>
        db.FirstAsync($"select {CalColumns} from google_calendar where user_id = $1 and is_ai", ReadCal, ct, userId);

    public Task<List<CalendarRow>> DueCalendarsAsync(AccountKey account, CancellationToken ct = default) =>
        db.QueryAsync($"select {CalColumns} from google_calendar where user_id = $1 and account_id = $3 and not twin and chosen and hidden_at is null and next_sync_at <= $2 order by is_own desc", ReadCal, ct, account.UserId, clock.GetUtcNow(), account.Id);

    /// <summary>Adds the calendars Google lists for one account, updates names and roles, hides those that are gone, and settles which account each shared calendar is read through. The app's calendars are never removed by the list.</summary>
    public async Task UpsertCalendarsAsync(AccountKey account, IReadOnlyList<GoogleCalendarInfo> listed, CancellationToken ct = default)
    {
        var userId = account.UserId;
        // the account is told by the id of its primary calendar (GoogleProvider)
        var primary = listed.FirstOrDefault(c => c.Primary)?.Id;
        var ids = listed.Select(c => c.Id).ToArray();
        await using var tx = await SqlTx.BeginAsync(db, ct);
        // rows left without an account (a connection the base ended before there were several) are taken over by the account that lists them
        await tx.ExecAsync("""
            update google_calendar g set account_id = $2, ai_edit = false, ai_visibility = case when g.is_ai then g.ai_visibility else 'none' end where g.user_id = $1 and g.account_id is null and g.google_id = any($3)
              and not exists (select 1 from google_calendar x where x.user_id = $1 and x.account_id = $2 and x.google_id = g.google_id)
            """, ct, userId, account.Id, ids);
        foreach (var c in listed)
        {
            var owned = c.OwnedBy(primary);
            // a calendar that became (or stopped being) the person's own is read whole again: what is kept of its events differs
            const string Changed = "select id from google_calendar where user_id = $1 and account_id = $2 and google_id = $3 and not is_own and not twin and owned <> $4";
            await tx.ExecAsync($"update entry set google_etag = null where user_id = $1 and calendar_id in ({Changed})", ct, userId, account.Id, c.Id, owned);
            await tx.ExecAsync($"update google_calendar set sync_token = null, sync_state = 'needs_full', next_sync_at = now() where id in ({Changed})", ct, userId, account.Id, c.Id, owned);
            // a calendar of the app that was kept at a disconnect gets the id it had: what waits for it still names it
            await tx.ExecAsync("""
                insert into google_calendar (id, user_id, account_id, google_id, summary, access_role, default_reminders, google_color_hex, owned)
                values (coalesce((select (x.kept_ids ->> $4::text)::uuid from google_account x where x.user_id = $2 and x.account_id = $3 and not exists (select 1 from google_calendar g where g.id = (x.kept_ids ->> $4::text)::uuid)), $1), $2, $3, $4, $5, $6, $7, $8, $9)
                on conflict (user_id, account_id, google_id) do update set summary = $5, access_role = $6, default_reminders = $7, google_color_hex = coalesce($8, google_calendar.google_color_hex), hidden_at = null, owned = $9
                """, ct, Ids.New(), userId, account.Id, c.Id, c.Summary, c.AccessRole, Calendar.Entries.EntryStore.Smallints(c.DefaultReminders), c.BackgroundColor, owned);
        }
        // what this account does not list any more: a calendar another account sees too goes on through that one
        const string Unlisted = "select id from google_calendar where user_id = $1 and account_id = $2 and not (google_id = any($3)) and hidden_at is null and not is_own";
        var gone = await tx.QueryAsync(Unlisted, r => r.GetGuid(0), ct, userId, account.Id, ids);
        await SettleAsync(tx, userId, gone, ct);
        await tx.ExecAsync("delete from google_calendar where user_id = $1 and account_id = $2 and twin and not (google_id = any($3))", ct, userId, account.Id, ids);
        // a change that still waits for a calendar that left the list cannot be sent any more: it is told, never dropped in silence
        await Calendar.Entries.EntryStore.DroppedAsync(tx, userId, $"e.readonly and e.calendar_id in ({Unlisted})", [account.Id, ids], ct);
        await tx.ExecAsync($"delete from entry where user_id = $1 and readonly and calendar_id in ({Unlisted})", ct, userId, account.Id, ids);
        await tx.ExecAsync("update google_calendar set hidden_at = $4, sync_token = null, sync_state = 'needs_full', owned = false where user_id = $1 and account_id = $2 and not (google_id = any($3)) and hidden_at is null and not is_own", ct, userId, account.Id, ids, clock.GetUtcNow());
        await tx.CommitAsync(ct);
    }

    /// <summary>After the kept calendars were taken back: their old row ids are not handed out again.</summary>
    public Task ForgetKeptIdsAsync(AccountKey account, CancellationToken ct = default) => db.ExecAsync("update google_account set kept_ids = null where user_id = $1 and account_id = $2", ct, account.UserId, account.Id);

    public Task AddOwnCalendarAsync(AccountKey account, string googleId, string summary, CancellationToken ct = default) =>
        AddAsync(account.UserId, """
            insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, ai_visibility, account_id) values ($1, $2, $3, $4, 'owner', true, true, 'none', $5)
            on conflict (user_id, account_id, google_id) do update set is_own = true, chosen = true, hidden_at = null, twin = false
            """, ct, Ids.New(), account.UserId, googleId, summary, account.Id);

    /// <summary>The AI's calendar as the app made it: an own one (the app writes into it) marked as the AI's, which sees all of it.</summary>
    public Task AddAiCalendarAsync(AccountKey account, string googleId, string summary, CancellationToken ct = default) =>
        AddAsync(account.UserId, """
            insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, is_ai, chosen, ai_visibility, account_id) values ($1, $2, $3, $4, 'owner', true, true, true, 'all', $5)
            on conflict (user_id, account_id, google_id) do update set is_own = true, is_ai = true, chosen = true, ai_visibility = 'all', hidden_at = null, twin = false
            """, ct, Ids.New(), account.UserId, googleId, summary, account.Id);

    /// <summary>
    /// The calendar a write of the AI goes into ($1 the person, $2 its id, null: "Plan"): whether the person freed it (<c>ai_edit</c> on top of "everything"; the AI's own is free by its making), whether the AI may see it all, and whether it is "Plan".
    /// </summary>
    internal const string AiTargetSql = """
        select g.id, g.summary, coalesce(g.is_ai or (g.ai_edit and g.ai_visibility = 'all'), false), coalesce(g.is_ai or g.ai_visibility = 'all', false), g.is_own and not g.is_ai and not g.is_extra
        from google_calendar g where g.user_id = $1 and case when $2::uuid is null then g.is_own and not g.is_ai and not g.is_extra else g.id = $2 end
        """;

    internal static AiTarget ReadAiTarget(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetBoolean(2), r.GetBoolean(3), r.GetBoolean(4));

    public Task<AiTarget?> AiTargetAsync(Guid userId, Guid? calendarId, CancellationToken ct = default) => db.FirstAsync(AiTargetSql, ReadAiTarget, ct, userId, calendarId);

    public const int MaxExtraCalendars = 20;

    public async Task<int> ExtraCountAsync(Guid userId, CancellationToken ct = default) =>
        (int)await db.ScalarAsync<long>("select count(*) from google_calendar where user_id = $1 and is_extra", ct, userId);

    /// <summary>A calendar the person made besides the own one, as the app made it at Google: the app writes into it.</summary>
    public async Task<Guid> AddExtraCalendarAsync(AccountKey account, string googleId, string summary, int? colour, bool shown = true, CancellationToken ct = default)
    {
        await AddAsync(account.UserId, """
            insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, is_extra, chosen, ai_visibility, color_choice, shown, account_id) values ($1, $2, $3, $4, 'owner', true, true, true, 'none', $5, $6, $7)
            on conflict (user_id, account_id, google_id) do update set is_own = true, is_extra = true, chosen = true, color_choice = $5, shown = $6, hidden_at = null, twin = false
            """, ct, Ids.New(), account.UserId, googleId, summary, (short?)colour, shown, account.Id);
        return await db.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and account_id = $2 and google_id = $3", ct, account.UserId, account.Id, googleId);
    }

    // one statement that adds a calendar of the app, then the sightings of it through other accounts give way
    private async Task AddAsync(Guid userId, string sql, CancellationToken ct, params object?[] args)
    {
        await using var tx = await SqlTx.BeginAsync(db, ct);
        await tx.ExecAsync(sql, ct, args);
        await SettleAsync(tx, userId, [], ct);
        await tx.CommitAsync(ct);
    }

    public Task SetSummaryAsync(Guid userId, Guid id, string summary, CancellationToken ct = default) =>
        db.ExecAsync("update google_calendar set summary = $3 where user_id = $1 and id = $2", ct, userId, id, summary);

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
            await conn.ExecAsync(tx, "delete from google_removal where user_id = $1 and calendar_id = $2", ct, userId, ownId);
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
    /// The AI's right to write a calendar goes with what it may see: it stays only while that is "everything", and only on a calendar the app made (not the AI's, which is free by its making) or a Google one of the person's own. On a Google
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
              ai_edit = coalesce($8, ai_edit) and coalesce($4, ai_visibility) = 'all' and not is_ai and (is_own or (owned and coalesce($7, app_edit)))
            where user_id = $1 and id = $2 and not twin
            """, ct, userId, id, chosen, aiVisibility, shared, familyVisibility, appEdit, aiEdit);

    /// <summary>The person's own colour for one calendar (0 to 9), null: as in Google. Returns 0 for a calendar that is not theirs.</summary>
    public Task<int> SetColourAsync(Guid userId, Guid id, int? choice, CancellationToken ct = default) =>
        db.ExecAsync("update google_calendar set color_choice = $3 where user_id = $1 and id = $2 and not twin", ct, userId, id, (short?)choice);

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
    /// What a round of a calendar found, kept only while the row is still read through the account the round used (<paramref name="of"/> as it was read): a change of account in between starts over, and nothing of the other account is written over it.
    /// </summary>
    /// <param name="read">The calendar was read: only then "last good read" (<c>synced_at</c>) moves.</param>
    public Task SaveSyncAsync(CalendarRow of, string? syncToken, string state, DateTimeOffset next, int idleStreak, bool read, CancellationToken ct = default) =>
        db.ExecAsync("update google_calendar set sync_token = $2, sync_state = $3, next_sync_at = $4, idle_streak = $5, synced_at = case when $7 then $6 else synced_at end where id = $1 and account_id is not distinct from $8", ct,
            of.Id, syncToken, state, next, idleStreak, clock.GetUtcNow(), read, of.AccountId);

    public Task RescheduleAsync(CalendarRow of, DateTimeOffset next, CancellationToken ct = default) =>
        db.ExecAsync("update google_calendar set next_sync_at = $2 where id = $1 and account_id is not distinct from $3", ct, of.Id, next, of.AccountId);

    /// <summary>After a round that began at <paramref name="since"/>: whether the person has a connected account, every ticked calendar of the connected ones was read in it and no write is still failing (DATA-03: only her rows).</summary>
    public Task<bool> RoundWorkedAsync(Guid userId, DateTimeOffset since, CancellationToken ct = default) =>
        db.ScalarAsync<bool>("""
            select exists (select 1 from outside_accounts where user_id = $1 and provider = 'google' and state = 'connected')
              and not exists (select 1 from google_calendar g join outside_accounts a on a.id = g.account_id and a.user_id = g.user_id and a.state = 'connected'
                              where g.user_id = $1 and g.chosen and g.hidden_at is null and (g.sync_state = 'error' or g.synced_at is null or g.synced_at < $2))
              and not exists (select 1 from outbox where user_id = $1 and attempts > 0)
            """, ct, userId, since.AddMilliseconds(-1));

    /// <summary>"Sync now": the person's calendars are due at once and her waiting writes are tried at once (R3-6; DATA-03: only her rows).</summary>
    public async Task SyncNowAsync(Guid userId, CancellationToken ct = default)
    {
        await db.ExecAsync("update google_calendar set next_sync_at = now(), idle_streak = 0 where user_id = $1 and chosen", ct, userId);
        await db.ExecAsync("update outbox set next_try_at = now() where user_id = $1 and next_try_at > now()", ct, userId);
        await db.ExecAsync("update google_removal set next_try_at = now() where user_id = $1 and next_try_at > now()", ct, userId);
    }
}

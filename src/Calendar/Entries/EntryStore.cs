using System.Text.Json;
using Base.Core;
using Base.Data;
using Npgsql;

namespace Calendar.Entries;

public sealed record EntryRow(Guid Id, Guid UserId, Guid? CalendarId, string? GoogleEventId, string? GoogleEtag, DateTimeOffset? GoogleUpdated, string Origin, string Kind, string Title,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, bool AllDay, string Zone, bool Busy, bool Pinned, bool Readonly, string State, DateTimeOffset? DeletedAt, bool Pending);

/// <summary>What a page gets. <c>Title</c> is null for somebody else's entry that is shared as "busy" only.</summary>
public sealed record EntryDto(Guid Id, string? Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay, bool Busy, string Origin, string Kind, bool Readonly, bool Own, bool Mine, bool Pending, bool Pinned, string State, Guid? CalendarId);

public static class EntryDtos
{
    /// <summary>The row of the person's own entry as a page gets it (no Google ids, no user id).</summary>
    public static EntryDto Own(EntryRow e, bool own = true) => new(e.Id, e.Title, e.StartsAt, e.EndsAt, e.AllDay, e.Busy, e.Origin, e.Kind, e.Readonly, own, true, e.Pending, e.Pinned, e.State, e.CalendarId);
}

public sealed record OutboxRow(Guid EntryId, Guid UserId, string Op, int Attempts);

public sealed record NoticeRow(Guid Id, Guid EntryId, string Kind, JsonElement Lost, DateTimeOffset CreatedAt);

/// <summary>
/// The entries of a person and the queue of writes to Google. Every statement names the owner (DATA-03); the one query that reaches another person's rows
/// is <see cref="ListFamilyAsync"/>, which goes through the sharing flags of the calendar and never returns a title the owner did not open.
/// </summary>
public sealed class EntryStore(NpgsqlDataSource db, TimeProvider clock)
{
    private const string Cols = """
        e.id, e.user_id, e.calendar_id, e.google_event_id, e.google_etag, e.google_updated, e.origin, e.kind, e.title, e.starts_at, e.ends_at, e.all_day, e.zone, e.busy, e.pinned,
        e.readonly, e.state, e.deleted_at, exists (select 1 from outbox o where o.entry_id = e.id)
        """;

    private static EntryRow Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.TextOrNull(3), r.TextOrNull(4), r.IsDBNull(5) ? null : r.Time(5),
        r.GetString(6), r.GetString(7), r.GetString(8), r.Time(9), r.Time(10), r.GetBoolean(11), r.GetString(12), r.GetBoolean(13), r.GetBoolean(14), r.GetBoolean(15), r.GetString(16),
        r.IsDBNull(17) ? null : r.Time(17), r.GetBoolean(18));

    public Task<EntryRow?> FindAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        db.FirstAsync($"select {Cols} from entry e where e.user_id = $1 and e.id = $2", Read, ct, userId, id);

    public Task<EntryRow?> FindByGoogleAsync(Guid userId, Guid calendarId, string googleEventId, CancellationToken ct = default) =>
        db.FirstAsync($"select {Cols} from entry e where e.user_id = $1 and e.calendar_id = $2 and e.google_event_id = $3", Read, ct, userId, calendarId, googleEventId);

    // ---------- the views ----------

    public Task<List<EntryDto>> ListMineAsync(Guid userId, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken ct = default) =>
        db.QueryAsync($"""
            select {Cols}, coalesce(g.is_own, false) from entry e left join google_calendar g on g.id = e.calendar_id
            where e.user_id = $1 and e.deleted_at is null and e.state <> 'cancelled' and e.starts_at < $3 and e.ends_at > $2 and (g.id is null or g.hidden_at is null)
            order by e.starts_at, e.id limit $4
            """, r => { var e = Read(r); return new EntryDto(e.Id, e.Title, e.StartsAt, e.EndsAt, e.AllDay, e.Busy, e.Origin, e.Kind, e.Readonly, r.GetBoolean(19), true, e.Pending, e.Pinned, e.State, e.CalendarId); },
            ct, userId, from, to, limit);

    /// <summary>
    /// What the other people share with the viewer: only busy entries of calendars their owner shared, and the title only where the owner chose "everything".
    /// This is the one query across people; it selects the title through a CASE, so a hidden title never leaves the database.
    /// </summary>
    public Task<List<EntryDto>> ListFamilyAsync(Guid viewerId, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken ct = default) =>
        db.QueryAsync("""
            select e.id, case when g.family_visibility = 'all' then e.title else null end, e.starts_at, e.ends_at, e.all_day, e.state
            from entry e join google_calendar g on g.id = e.calendar_id
            where e.user_id <> $1 and g.shared_with_family and g.family_visibility <> 'none' and g.chosen and g.hidden_at is null
              and e.busy and e.deleted_at is null and e.state <> 'cancelled' and e.starts_at < $3 and e.ends_at > $2
            order by e.starts_at, e.id limit $4
            """, r => new EntryDto(r.GetGuid(0), r.TextOrNull(1), r.Time(2), r.Time(3), r.GetBoolean(4), true, "family", "event", true, false, false, false, false, r.GetString(5), null),
            ct, viewerId, from, to, limit);

    // ---------- changes by the person ----------

    public Task<EntryRow> CreateHandAsync(Guid userId, Guid ownCalendarId, string title, DateTimeOffset start, DateTimeOffset end, bool allDay, bool busy, string kind, string zone, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            var id = Ids.New();
            await conn.ExecAsync(tx, """
                insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, pinned) values ($1, $2, $3, 'hand', $4, $5, $6, $7, $8, $9, $10, true)
                """, ct, id, userId, ownCalendarId, kind, title, start, end, allDay, zone, busy);
            await EnqueueAsync(conn, tx, id, userId, "insert", ct);
            return (await FirstAsync(conn, tx, id, ct))!;
        }, ct);

    /// <summary>Edits an entry of the own calendar. Pins it (the person has placed it) and queues the write.</summary>
    public Task<EntryRow?> UpdateAsync(Guid userId, Guid id, string title, DateTimeOffset start, DateTimeOffset end, bool allDay, bool busy, string kind, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            var n = await conn.ExecAsync(tx, """
                update entry set title = $3, starts_at = $4, ends_at = $5, all_day = $6, busy = $7, kind = $8, pinned = true, updated_at = now()
                where user_id = $1 and id = $2 and not readonly and deleted_at is null
                """, ct, userId, id, title, start, end, allDay, busy, kind);
            if (n == 0) return null;
            var row = await FirstAsync(conn, tx, id, ct);
            if (row!.CalendarId is not null) await EnqueueAsync(conn, tx, id, userId, "update", ct);
            return row;
        }, ct);

    public Task<bool> DeleteAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            // a block the planner made is not laid again that day when the person deletes it: it becomes "cancelled" (the planner counts it)
            var n = await conn.ExecAsync(tx, "update entry set deleted_at = $3, updated_at = $3, state = case when origin in ('routine', 'task') then 'cancelled' else state end where user_id = $1 and id = $2 and not readonly and deleted_at is null", ct, userId, id, clock.GetUtcNow());
            if (n == 0) return false;
            if ((await FirstAsync(conn, tx, id, ct))!.CalendarId is not null) await EnqueueAsync(conn, tx, id, userId, "delete", ct);
            return true;
        }, ct);

    private static async Task<EntryRow?> FirstAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, CancellationToken ct)
    {
        await using var cmd = conn.Cmd(tx, $"select {Cols} from entry e where e.id = $1", id);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        return await r.ReadAsync(ct) ? Read(r) : null;
    }

    // ---------- the outbox: one row per entry, merged (ARCHITECTURE.md 3.2) ----------

    /// <summary>The merge rule as a pure function: what is queued after <paramref name="wanted"/> arrives on top of <paramref name="existing"/> (null = nothing queued, "none" = nothing to send).</summary>
    public static string MergeOp(string? existing, string wanted) => (existing, wanted) switch
    {
        (null, _) => wanted,
        ("insert", "update") => "insert",
        ("insert", "delete") => "none",            // never sent: the entry never existed at Google
        (_, "delete") => "delete",
        ("delete", _) => "delete",
        (_, "update") => "update",
        _ => wanted,
    };

    internal static async Task EnqueueAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid entryId, Guid userId, string wanted, CancellationToken ct)
    {
        await using var cmd = conn.Cmd(tx, "select op from outbox where entry_id = $1 for update", entryId);
        var existing = await cmd.ExecuteScalarAsync(ct) as string;
        var op = MergeOp(existing, wanted);
        if (op == "none") { await conn.ExecAsync(tx, "delete from outbox where entry_id = $1", ct, entryId); return; }
        await conn.ExecAsync(tx, """
            insert into outbox (entry_id, user_id, op) values ($1, $2, $3)
            on conflict (entry_id) do update set op = $3, attempts = 0, next_try_at = now(), last_error = null
            """, ct, entryId, userId, op);
    }

    public Task<List<OutboxRow>> DueOutboxAsync(Guid userId, int limit, CancellationToken ct = default) =>
        db.QueryAsync("select entry_id, user_id, op, attempts from outbox where user_id = $1 and next_try_at <= $2 order by created_at limit $3",
            r => new OutboxRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt32(3)), ct, userId, clock.GetUtcNow(), limit);

    public Task CompleteOutboxAsync(Guid entryId, CancellationToken ct = default) => db.ExecAsync("delete from outbox where entry_id = $1", ct, entryId);

    public Task FailOutboxAsync(Guid entryId, string code, TimeSpan wait, CancellationToken ct = default) =>
        db.ExecAsync("update outbox set attempts = attempts + 1, last_error = $2, next_try_at = $3 where entry_id = $1", ct, entryId, code, clock.GetUtcNow() + wait);

    /// <summary>Rows that never got through for a week are dropped; the entries stay (ARCHITECTURE.md 2.5).</summary>
    public Task<int> DropStaleOutboxAsync(CancellationToken ct = default) =>
        db.ExecAsync("delete from outbox where created_at < now() - interval '7 days'", ct);

    public Task<int> OutboxCountAsync(Guid userId, CancellationToken ct = default) => db.ScalarAsync<long>("select count(*) from outbox where user_id = $1", ct, userId).ContinueWith(t => (int)t.Result);

    public Task<bool> HasOldOutboxAsync(CancellationToken ct = default) =>
        db.ScalarAsync<bool>("select exists (select 1 from outbox where created_at < now() - interval '1 hour')", ct);

    // ---------- applying what came from Google (no outbox) ----------

    public Task SetSentAsync(Guid entryId, string googleEventId, string? etag, DateTimeOffset? updated, CancellationToken ct = default) =>
        db.ExecAsync("update entry set google_event_id = $2, google_etag = $3, google_updated = $4 where id = $1", ct, entryId, googleEventId, etag, updated);

    public Task InsertFromGoogleAsync(Guid userId, Guid calendarId, bool own, string zone, string googleEventId, string title, DateTimeOffset start, DateTimeOffset end, bool allDay, bool busy,
        string? etag, DateTimeOffset? updated, CancellationToken ct = default) =>
        db.ExecAsync("""
            insert into entry (id, user_id, calendar_id, google_event_id, google_etag, google_updated, origin, title, starts_at, ends_at, all_day, zone, busy, pinned, readonly)
            values ($1, $2, $3, $4, $5, $6, 'google', $7, $8, $9, $10, $11, $12, $13, $14)
            on conflict (calendar_id, google_event_id) where google_event_id is not null do nothing
            """, ct, Ids.New(), userId, calendarId, googleEventId, etag, updated, title, start, end, allDay, zone, busy, own, !own);

    public Task UpdateFromGoogleAsync(Guid id, string title, DateTimeOffset start, DateTimeOffset end, bool allDay, bool busy, string? etag, DateTimeOffset? updated, bool pin, CancellationToken ct = default) =>
        db.ExecAsync("""
            update entry set title = $2, starts_at = $3, ends_at = $4, all_day = $5, busy = $6, google_etag = $7, google_updated = $8, pinned = pinned or $9, deleted_at = null, updated_at = now() where id = $1
            """, ct, id, title, start, end, allDay, busy, etag, updated, pin);

    public Task SoftDeleteFromGoogleAsync(Guid id, CancellationToken ct = default) =>
        db.ExecAsync("update entry set deleted_at = coalesce(deleted_at, now()), updated_at = now(), state = case when origin in ('routine', 'task') then 'cancelled' else state end where id = $1", ct, id);

    public Task DropPendingAsync(Guid entryId, CancellationToken ct = default) => CompleteOutboxAsync(entryId, ct);

    /// <summary>Entries of a calendar that Google did not list in a full read: gone at Google.</summary>
    public Task<List<EntryRow>> LiveOfCalendarAsync(Guid userId, Guid calendarId, CancellationToken ct = default) =>
        db.QueryAsync($"select {Cols} from entry e where e.user_id = $1 and e.calendar_id = $2 and e.google_event_id is not null and e.deleted_at is null", Read, ct, userId, calendarId);

    public Task PurgeOldAsync(CancellationToken ct = default) =>
        db.ExecAsync("delete from entry where deleted_at < now() - interval '30 days' and not exists (select 1 from outbox o where o.entry_id = entry.id)", ct);

    // ---------- notices of edits Google replaced ----------

    public Task AddNoticeAsync(Guid userId, Guid entryId, string kind, object lost, CancellationToken ct = default) =>
        db.ExecAsync("insert into sync_notice (id, user_id, entry_id, kind, lost) values ($1, $2, $3, $4, $5::jsonb)", ct, Ids.New(), userId, entryId, kind, JsonSerializer.Serialize(lost, JsonSerializerOptions.Web));

    public Task<List<NoticeRow>> UnseenNoticesAsync(Guid userId, CancellationToken ct = default) =>
        db.QueryAsync("select id, entry_id, kind, lost::text, created_at from sync_notice where user_id = $1 and seen_at is null order by created_at limit 50",
            r => new NoticeRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), JsonDocument.Parse(r.GetString(3)).RootElement.Clone(), r.Time(4)), ct, userId);

    public async Task<bool> MarkNoticeSeenAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        await db.ExecAsync("update sync_notice set seen_at = now() where user_id = $1 and id = $2 and seen_at is null", ct, userId, id) == 1;

    public Task<Guid?> TaskOfAsync(Guid userId, Guid entryId, CancellationToken ct = default) => db.ScalarAsync<Guid?>("select task_id from entry where user_id = $1 and id = $2", ct, userId, entryId);

    // ---------- blocks of routines ----------

    /// <summary>Done, skipped or open again. Only for the blocks of routines; nothing changes at Google (the state is the app's).</summary>
    public async Task<bool> SetStateAsync(Guid userId, Guid id, string state, CancellationToken ct = default) =>
        await db.ExecAsync("update entry set state = $3, updated_at = now() where user_id = $1 and id = $2 and origin in ('routine', 'task') and deleted_at is null and state <> 'cancelled'", ct, userId, id, state) == 1;

    /// <summary>Blocks that were never decided and whose day is over become "skipped": counted, not dropped (ARCHITECTURE.md 4.6).</summary>
    public async Task<int> SkipPastBlocksAsync(Guid userId, DateTimeOffset before, CancellationToken ct = default)
    {
        // a task that was skipped moves up in the order (skip_count), so it does not sink for ever
        await db.ExecAsync("update task set skip_count = skip_count + 1 where user_id = $1 and id in (select task_id from entry where user_id = $1 and origin = 'task' and state = 'planned' and deleted_at is null and ends_at < $2)", ct, userId, before);
        return await db.ExecAsync("update entry set state = 'skipped', updated_at = now() where user_id = $1 and origin in ('routine', 'task') and state = 'planned' and deleted_at is null and ends_at < $2", ct, userId, before);
    }

    /// <summary>
    /// After Google was connected: the blocks made while there was no own calendar are attached to it, but not sent yet. A calendar that was kept at a disconnect may still
    /// hold their events: the first full read of the calendar finds them again (by the private mark of each event) and only what is still missing is sent, see
    /// <see cref="EnqueueUnsentAsync"/>.
    /// </summary>
    public Task AdoptLocalPlanAsync(Guid userId, Guid ownCalendarId, CancellationToken ct = default) =>
        db.ExecAsync("update entry set calendar_id = $2 where user_id = $1 and origin in ('routine', 'task') and calendar_id is null and deleted_at is null and state in ('planned', 'done')", ct, userId, ownCalendarId);

    /// <summary>Entries of the own calendar that Google does not have (no event id after the first full read) are queued for sending, once.</summary>
    public Task EnqueueUnsentAsync(Guid userId, Guid calendarId, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            var ids = new List<Guid>();
            await using (var cmd = conn.Cmd(tx, "select id from entry e where e.user_id = $1 and e.calendar_id = $2 and e.google_event_id is null and e.origin in ('routine', 'task') and e.deleted_at is null and e.state in ('planned', 'done') and not exists (select 1 from outbox o where o.entry_id = e.id)", userId, calendarId))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) ids.Add(r.GetGuid(0));
            foreach (var id in ids) await EnqueueAsync(conn, tx, id, userId, "insert", ct);
        }, ct);
}

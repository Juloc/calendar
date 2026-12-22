using Base.Core;
using Base.Data;

namespace Calendar.Entries;

/// <summary>
/// What a person changes in their own entries, in the transaction of the service that calls it (SVC-01: a method takes the transaction and never opens one). The statements are those of the 0.x store; where a statement
/// named the entry only, the owner is named now too (DATA-03). Every change that reaches the own calendar queues a write to Google in the same transaction (ARCHITECTURE.md 3.2).
/// </summary>
public static class EntryWrites
{
    public static async ValueTask<EntryRow> CreateHandAsync(SqlTx tx, Guid userId, Guid calendarId, CheckedEntry e, string zone, CancellationToken ct, string origin = "hand")
    {
        var id = Ids.New();
        await tx.ExecAsync("""
            insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, pinned, location, notes, color, recur, remind_minutes)
            values ($1, $2, $3, $16, $4, $5, $6, $7, $8, $9, $10, true, $11, $12, $13, $14, $15)
            """, ct, id, userId, calendarId, e.Kind, e.Title, e.Start, e.End, e.AllDay, zone, e.Busy, e.Location, e.Notes, e.Color, e.Recur, (short?)e.RemindMinutes, origin);
        await EnqueueAsync(tx, id, userId, "insert", ct);
        return (await FirstAsync(tx, userId, id, ct))!;
    }

    /// <summary>Edits an entry that is not read only. Pins it (the person has placed it) and queues the write. Null when no row changed.</summary>
    public static async ValueTask<EntryRow?> UpdateAsync(SqlTx tx, Guid userId, Guid id, CheckedEntry e, CancellationToken ct)
    {
        var n = await tx.ExecAsync("""
            update entry set title = $3, starts_at = $4, ends_at = $5, all_day = $6, busy = $7, kind = $8, pinned = true, updated_at = now(),
              location = $9, notes = $10, color = $11, recur = $12, remind_minutes = $13,
              google_color = case when $11 is not distinct from color then google_color end,
              remind_default = remind_default and $13 is not distinct from remind_minutes
            where user_id = $1 and id = $2 and not readonly and deleted_at is null
            """, ct, userId, id, e.Title, e.Start, e.End, e.AllDay, e.Busy, e.Kind, e.Location, e.Notes, e.Color, e.Recur, (short?)e.RemindMinutes);
        if (n == 0) return null;
        var row = await FirstAsync(tx, userId, id, ct);
        if (row!.CalendarId is not null) await EnqueueAsync(tx, id, userId, "update", ct);
        return row;
    }

    /// <summary>The new values of an existing entry, for move_entry and move_plan_entry: a block of a routine or task keeps its kind, and a kept repeat stays the entry's own rule.</summary>
    public static ValueTask<EntryRow?> MoveAsync(SqlTx tx, Guid userId, EntryRow existing, CheckedEntry e, bool keepRepeat, CancellationToken ct) =>
        UpdateAsync(tx, userId, existing.Id, e with { Kind = existing.Origin is "routine" or "task" ? existing.Kind : e.Kind, Recur = keepRepeat ? existing.Recur : e.Recur }, ct);

    public static async ValueTask<bool> DeleteAsync(SqlTx tx, Guid userId, Guid id, DateTimeOffset now, CancellationToken ct)
    {
        // a block the planner made is not laid again that day when the person deletes it: it becomes "cancelled" (the planner counts it)
        var n = await tx.ExecAsync("update entry set deleted_at = $3, updated_at = $3, state = case when origin in ('routine', 'task') then 'cancelled' else state end where user_id = $1 and id = $2 and not readonly and deleted_at is null", ct, userId, id, now);
        if (n == 0) return false;
        if ((await FirstAsync(tx, userId, id, ct))!.CalendarId is not null) await EnqueueAsync(tx, id, userId, "delete", ct);
        return true;
    }

    /// <summary>Takes one local date out of a series and queues the write (an EXDATE at Google). False when the series already has the most dates (500) taken out.</summary>
    public static async ValueTask<bool> AddExdateAsync(SqlTx tx, Guid userId, Guid id, DateOnly date, CancellationToken ct)
    {
        var n = await tx.ExecAsync("""
            update entry set exdates = (select array_agg(distinct d order by d) from unnest(exdates || $3::date) d), pinned = true, updated_at = now()
            where user_id = $1 and id = $2 and not readonly and deleted_at is null and recur is not null and cardinality(exdates) < 500
            """, ct, userId, id, date);
        if (n == 0) return false;
        await EnqueueAsync(tx, id, userId, "update", ct);
        return true;
    }

    /// <summary>Takes a deleted entry back (the toast's Undo): not deleted any more, a block the planner made is planned again, and Google hears of it (<see cref="RequeueRestoredAsync"/>). False when it is not the person's, not deleted, or read only.</summary>
    public static async ValueTask<bool> RestoreAsync(SqlTx tx, Guid userId, Guid id, CancellationToken ct)
    {
        var n = await tx.ExecAsync("update entry set deleted_at = null, updated_at = now(), state = case when origin in ('routine', 'task') and state = 'cancelled' then 'planned' else state end where user_id = $1 and id = $2 and not readonly and deleted_at is not null", ct, userId, id);
        if (n == 0) return false;
        if ((await FirstAsync(tx, userId, id, ct))!.CalendarId is null) return true;
        await RequeueRestoredAsync(tx, userId, id, ct);
        return true;
    }

    /// <summary>
    /// Google's side of an entry that is alive again. A delete that was not sent yet is withdrawn, and as it may have swallowed a change that waited before it, an event Google has is written once more as the entry is now.
    /// A delete that was sent is answered by a new event.
    /// </summary>
    public static async ValueTask RequeueRestoredAsync(SqlTx tx, Guid userId, Guid id, CancellationToken ct)
    {
        var pending = (await tx.QueryAsync("select op from outbox where user_id = $1 and entry_id = $2 for update", r => r.GetString(0), ct, userId, id)).FirstOrDefault();
        if (pending == "delete")
        {
            await tx.ExecAsync("delete from outbox where user_id = $1 and entry_id = $2", ct, userId, id);
            if ((await FirstAsync(tx, userId, id, ct))!.GoogleEventId is not null) await EnqueueAsync(tx, id, userId, "update", ct);
        }
        else
        {
            await tx.ExecAsync("update entry set google_event_id = null, google_etag = null where user_id = $1 and id = $2", ct, userId, id);          // sent already: the event is gone, a new one is made
            await EnqueueAsync(tx, id, userId, "insert", ct);
        }
    }

    /// <summary>Puts a date back into a series ("delete this one only" taken back) and queues the write. False when it is not the person's series, is deleted, read only, or the date was not taken out.</summary>
    public static async ValueTask<bool> RemoveExdateAsync(SqlTx tx, Guid userId, Guid id, DateOnly date, CancellationToken ct)
    {
        var n = await tx.ExecAsync("update entry set exdates = array_remove(exdates, $3::date), updated_at = now() where user_id = $1 and id = $2 and not readonly and deleted_at is null and recur is not null and $3::date = any(exdates)", ct, userId, id, date);
        if (n == 0) return false;
        await EnqueueAsync(tx, id, userId, "update", ct);
        return true;
    }

    public static async ValueTask<EntryRow?> FirstAsync(SqlTx tx, Guid userId, Guid id, CancellationToken ct) =>
        (await tx.QueryAsync($"select {EntryStore.Cols} from entry e where e.user_id = $1 and e.id = $2", EntryStore.Read, ct, userId, id)).FirstOrDefault();

    /// <summary>One queue row per entry, merged by <see cref="EntryStore.MergeOp"/>.</summary>
    public static async ValueTask EnqueueAsync(SqlTx tx, Guid entryId, Guid userId, string wanted, CancellationToken ct)
    {
        var existing = (await tx.QueryAsync("select op from outbox where user_id = $1 and entry_id = $2 for update", r => r.GetString(0), ct, userId, entryId)).FirstOrDefault();
        var op = EntryStore.MergeOp(existing, wanted);
        // "none" holds only while Google has never answered: an insert that is on its way (or done, not yet acknowledged) has given the entry an id, and then the event must be deleted there
        if (op == "none" && (await tx.QueryAsync("select google_event_id is not null from entry where user_id = $1 and id = $2", r => r.GetBoolean(0), ct, userId, entryId)).FirstOrDefault()) op = "delete";
        if (op == "none") { await tx.ExecAsync("delete from outbox where user_id = $1 and entry_id = $2", ct, userId, entryId); return; }
        await tx.ExecAsync("""
            insert into outbox (entry_id, user_id, op) values ($1, $2, $3)
            on conflict (entry_id) do update set op = $3, attempts = 0, next_try_at = now(), last_error = null, version = nextval('outbox_version')
            """, ct, entryId, userId, op);
    }
}

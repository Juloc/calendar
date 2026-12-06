using Base.Core;
using Base.Data;

namespace Calendar.Entries;

/// <summary>
/// What a person changes in their own entries, in the transaction of the service that calls it (SVC-01: a method takes the transaction and never opens one). The statements are those of the 0.x store; where a statement
/// named the entry only, the owner is named now too (DATA-03). Every change that reaches the own calendar queues a write to Google in the same transaction (ARCHITECTURE.md 3.2).
/// </summary>
public static class EntryWrites
{
    public static async ValueTask<EntryRow> CreateHandAsync(SqlTx tx, Guid userId, Guid ownCalendarId, CheckedEntry e, string zone, CancellationToken ct)
    {
        var id = Ids.New();
        await tx.ExecAsync("""
            insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, pinned) values ($1, $2, $3, 'hand', $4, $5, $6, $7, $8, $9, $10, true)
            """, ct, id, userId, ownCalendarId, e.Kind, e.Title, e.Start, e.End, e.AllDay, zone, e.Busy);
        await EnqueueAsync(tx, id, userId, "insert", ct);
        return (await FirstAsync(tx, userId, id, ct))!;
    }

    /// <summary>Edits an entry that is not read only. Pins it (the person has placed it) and queues the write. Null when no row changed.</summary>
    public static async ValueTask<EntryRow?> UpdateAsync(SqlTx tx, Guid userId, Guid id, CheckedEntry e, CancellationToken ct)
    {
        var n = await tx.ExecAsync("""
            update entry set title = $3, starts_at = $4, ends_at = $5, all_day = $6, busy = $7, kind = $8, pinned = true, updated_at = now()
            where user_id = $1 and id = $2 and not readonly and deleted_at is null
            """, ct, userId, id, e.Title, e.Start, e.End, e.AllDay, e.Busy, e.Kind);
        if (n == 0) return null;
        var row = await FirstAsync(tx, userId, id, ct);
        if (row!.CalendarId is not null) await EnqueueAsync(tx, id, userId, "update", ct);
        return row;
    }

    public static async ValueTask<bool> DeleteAsync(SqlTx tx, Guid userId, Guid id, DateTimeOffset now, CancellationToken ct)
    {
        // a block the planner made is not laid again that day when the person deletes it: it becomes "cancelled" (the planner counts it)
        var n = await tx.ExecAsync("update entry set deleted_at = $3, updated_at = $3, state = case when origin in ('routine', 'task') then 'cancelled' else state end where user_id = $1 and id = $2 and not readonly and deleted_at is null", ct, userId, id, now);
        if (n == 0) return false;
        if ((await FirstAsync(tx, userId, id, ct))!.CalendarId is not null) await EnqueueAsync(tx, id, userId, "delete", ct);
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

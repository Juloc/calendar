using Base.Core;
using Base.Data;
using Npgsql;

namespace Calendar.TodoLine;

/// <summary>
/// A tick made here counts in To-Do (<c>done</c>) and can be taken back (<c>undone</c>). To-Do is asked first: when it cannot be reached nothing is ticked, and there is no queue. Every statement names the person (DATA-03): an item that is
/// not in their copy is not found.
/// </summary>
public sealed class TodoTicks(NpgsqlDataSource db, TodoLink link, TodoClient client, TodoSyncWorker sync, TimeProvider clock)
{
    public static readonly Error NotConnected = Error.Conflict("todo.not_connected", "Calendar is not connected to To-Do.");
    public static readonly Error Off = Error.Conflict("todo.off", "To-Do does not take this from Calendar for the person.");
    public static readonly Error Unreachable = Error.Conflict("todo.unreachable", "To-Do cannot be reached now.");
    public static readonly Error Changed = Error.Conflict("todo.changed", "The item changed in To-Do meanwhile.");

    public static readonly Error BlockFixed = Error.Conflict("todo.block_fixed", "This block is a task of To-Do: here only its day and times change.");

    /// <summary>Whether the person's entry is the block of a To-Do item. Such a block has no words, place, colour, repeat or files of its own: the task belongs to To-Do.</summary>
    public static async ValueTask<bool> IsBlockAsync(SqlTx tx, Guid userId, Guid entryId, CancellationToken ct) =>
        (await tx.QueryAsync("select 1 from entry where user_id = $1 and id = $2 and todo_item_id is not null", r => r.GetInt32(0), ct, userId, entryId)).Count > 0;

    private const string Item = "item_id, occurrence, title, due_on, due_time, version, minutes, min_part, splittable, not_before, priority";

    /// <summary>
    /// What marking a block means for To-Do, asked before the block is marked. A block that is not a To-Do item's asks nothing. A part of an item that may be split ticks the item only when the done parts cover its length.
    /// </summary>
    public async Task<Error?> BlockAsync(Guid userId, Guid entryId, string state, CancellationToken ct)
    {
        var block = (await db.QueryAsync("""
            select todo_item_id, todo_occurrence, state, (extract(epoch from ends_at - starts_at) / 60)::int from entry
            where user_id = $1 and id = $2 and origin = 'task' and todo_item_id is not null and deleted_at is null and state <> 'cancelled'
            """, r => (Item: r.GetGuid(0), Occurrence: r.GetString(1), Old: r.GetString(2), Minutes: r.GetInt32(3)), ct, userId, entryId)).FirstOrDefault();
        if (block.Occurrence is null || (block.Old == "done") == (state == "done")) return null;
        if (state != "done") return await UndoneAsync(userId, block.Item, block.Occurrence, ct);
        var item = (await db.QueryAsync("""
            select t.splittable, coalesce(t.minutes, $4), coalesce((select sum(extract(epoch from e.ends_at - e.starts_at) / 60) from entry e
              where e.user_id = t.user_id and e.todo_item_id = t.item_id and e.todo_occurrence = t.occurrence and e.state = 'done' and e.deleted_at is null and e.id <> $5), 0)::int
            from todo_item t where t.user_id = $1 and t.item_id = $2 and t.occurrence = $3
            """, r => (Splittable: r.GetBoolean(0), Minutes: r.GetInt32(1), Done: r.GetInt32(2)), ct, userId, block.Item, block.Occurrence, TodoStore.DefaultMinutes, entryId)).FirstOrDefault();
        if (item.Splittable && item.Done + block.Minutes < item.Minutes) return null;
        return await DoneAsync(userId, block.Item, block.Occurrence, ct);
    }

    /// <summary>Whether the item is in the person's copy or among what they ticked here.</summary>
    public async Task<bool> KnownAsync(Guid userId, Guid item, string occurrence, CancellationToken ct) =>
        await db.ScalarAsync<bool>("select exists (select 1 from todo_item where user_id = $1 and item_id = $2 and occurrence = $3) or exists (select 1 from todo_tick where user_id = $1 and item_id = $2 and occurrence = $3)", ct, userId, item, occurrence);

    public async Task<Error?> DoneAsync(Guid userId, Guid item, string occurrence, CancellationToken ct)
    {
        var (said, error) = await AskAsync(userId, item, occurrence, "done", ct);
        if (error is not null) return error;
        // already done there: nothing of ours to take back
        if (said!.Changed)
            await db.ExecAsync($"insert into todo_tick (user_id, {Item}) select user_id, {Item} from todo_item where user_id = $1 and item_id = $2 and occurrence = $3 on conflict (user_id, item_id, occurrence) do nothing", ct, userId, item, occurrence);
        await ForgetSlotAsync(userId, item, occurrence, ct);
        sync.Nudge();
        return null;
    }

    /// <summary>Takes a tick back. Without a tick of ours there is nothing to take back.</summary>
    public async Task<Error?> UndoneAsync(Guid userId, Guid item, string occurrence, CancellationToken ct)
    {
        if (!await db.ScalarAsync<bool>("select exists (select 1 from todo_tick where user_id = $1 and item_id = $2 and occurrence = $3)", ct, userId, item, occurrence)) return null;
        var (said, error) = await AskAsync(userId, item, occurrence, "undone", ct);
        if (error is not null) return error;
        if (!said!.Changed && said.State == "done") { sync.Nudge(); return Changed; }
        await db.ExecAsync($"insert into todo_item (user_id, {Item}) select user_id, {Item} from todo_tick where user_id = $1 and item_id = $2 and occurrence = $3 on conflict (user_id, item_id, occurrence) do nothing", ct, userId, item, occurrence);
        await db.ExecAsync("delete from todo_tick where user_id = $1 and item_id = $2 and occurrence = $3", ct, userId, item, occurrence);
        await ForgetSlotAsync(userId, item, occurrence, ct);
        sync.Nudge();
        return null;
    }

    /// <summary>The done blocks of an item are planned again (the tick of the chip was taken back).</summary>
    public Task ReopenAsync(Guid userId, Guid item, string occurrence, CancellationToken ct) => db.ExecAsync(Calendar.Tasks.TaskBlocks.ReopenSql, ct, userId, item, occurrence);

    // To-Do drops its slot with a completion: what was told is told again
    private Task ForgetSlotAsync(Guid userId, Guid item, string occurrence, CancellationToken ct) =>
        db.ExecAsync("delete from todo_slot where user_id = $1 and item_id = $2 and occurrence = $3", ct, userId, item, occurrence);

    private async Task<(TodoProgress? Said, Error? Error)> AskAsync(Guid userId, Guid item, string occurrence, string state, CancellationToken ct)
    {
        if (await link.FindAsync(ct) is not { } connection) return (null, NotConnected);
        if (await db.ScalarAsync<string>("select hub_sub from users where id = $1", ct, userId) is not { } sub) return (null, Off);
        var said = await client.ReportAsync(connection, item, occurrence, sub, state, ct, at: state == "done" ? clock.GetUtcNow() : null);
        var error = said.Result switch
        {
            TodoReport.Ok => null,
            TodoReport.Off => Off,
            TodoReport.Changed or TodoReport.Gone or TodoReport.Invalid => Changed,
            _ => Unreachable,
        };
        if (error == Changed) sync.Nudge();          // read again
        return (said, error);
    }
}

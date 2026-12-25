using Base.Data;

namespace Calendar.Tasks;

/// <summary>What a person does to the blocks the planner laid, in the transaction of the service that calls it (SVC-01: a method takes the transaction and never opens one).</summary>
public static class TaskBlocks
{
    /// <summary>The done blocks of a To-Do item are planned again (its tick was taken back).</summary>
    public const string ReopenSql = "update entry set state = 'planned', updated_at = now() where user_id = $1 and todo_item_id = $2 and todo_occurrence = $3 and state = 'done' and deleted_at is null";

    /// <summary>Marks a skipped block as one the app skipped (nobody's decision), for the undo of a tick of a missed day.</summary>
    public static ValueTask<int> LapsedAsync(SqlTx tx, Guid userId, Guid entryId, CancellationToken ct) =>
        tx.ExecAsync("update entry set lapsed = true where user_id = $1 and id = $2 and state = 'skipped'", ct, userId, entryId);

    /// <summary>
    /// Sets the state of a routine or task block under the person's lock (the one of a run and of the changes). What a tick means for To-Do is asked before (<see cref="Calendar.TodoLine.TodoTicks.BlockAsync"/>).
    /// </summary>
    /// <returns>false when there is no such block (or it is cancelled).</returns>
    public static async ValueTask<bool> SetStateAsync(SqlTx tx, Guid userId, Guid entryId, string state, CancellationToken ct)
    {
        await tx.ExecAsync("select pg_advisory_xact_lock(hashtextextended($1::text, 7))", ct, userId.ToString());
        return await tx.ExecAsync("update entry set state = $3, lapsed = lapsed and $3 = 'done', updated_at = now() where user_id = $1 and id = $2 and origin in ('routine', 'task') and deleted_at is null and state <> 'cancelled'", ct, userId, entryId, state) == 1;
    }
}

using Base.Data;

namespace Calendar.Tasks;

/// <summary>What a person does to the blocks the planner laid for their routines and tasks, in the transaction of the service that calls it (SVC-01: a method takes the transaction and never opens one).</summary>
public static class TaskBlocks
{
    /// <summary>
    /// Sets the state of a routine or task block and, for a task block, moves its minutes in the same transaction under the person's lock (the one of a run and of the changes), with the old state read in the same step:
    /// marking done twice, or two requests at once, count the minutes once. When all the minutes are done the task is done; when they fall short again it is open.
    /// </summary>
    /// <returns>false when there is no such block (or it is cancelled).</returns>
    public static async ValueTask<bool> SetStateAsync(SqlTx tx, Guid userId, Guid entryId, string state, CancellationToken ct)
    {
        await tx.ExecAsync("select pg_advisory_xact_lock(hashtextextended($1::text, 7))", ct, userId.ToString());
        var found = await tx.QueryAsync("select state, task_id, (extract(epoch from ends_at - starts_at) / 60)::int from entry where user_id = $1 and id = $2 and origin in ('routine', 'task') and deleted_at is null and state <> 'cancelled' for update",
            r => (Old: r.GetString(0), TaskId: r.IsDBNull(1) ? (Guid?)null : r.GetGuid(1), Minutes: r.GetInt32(2)), ct, userId, entryId);
        if (found.Count == 0) return false;
        var (old, taskId, minutes) = found[0];
        await tx.ExecAsync("update entry set state = $3, updated_at = now() where user_id = $1 and id = $2", ct, userId, entryId, state);
        if (taskId is { } t && (state == "done") != (old == "done"))
            await tx.ExecAsync("""
                update task set minutes_done = greatest(0, minutes_done + $3),
                  state = case when state = 'open' and minutes_done + $3 >= minutes then 'done' when state = 'done' and minutes_done + $3 < minutes then 'open' else state end,
                  done_at = case when minutes_done + $3 >= minutes then coalesce(done_at, now()) else null end, updated_at = now()
                where user_id = $1 and id = $2
                """, ct, userId, t, state == "done" ? minutes : -minutes);
        return true;
    }
}

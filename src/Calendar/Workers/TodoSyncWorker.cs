using Base.Accounts;
using Base.Data;
using Calendar.Plans;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Calendar.TodoLine;

/// <summary>
/// Every five minutes and after a change (<see cref="Nudge"/>), while this app is connected to a To-Do (the administrator's "Another app" connect at <c>/settings/connect</c> with the scope <c>plan</c>): reads To-Do's open items through its
/// door and keeps them as a copy (for the planner and the all-day row), takes away the blocks of items that are done, dropped, deleted or moved there, and tells To-Do the slot of each planned block. The first read, and a read after the
/// cursor is too old or the origin changed, is a full one and replaces the copy; later reads bring only what changed. The key is the base's (<see cref="AppConnections"/>) and goes only to the connection's own address. A person is matched
/// by <c>users.hub_sub</c>; people who do not sign in through the hub get nothing. Without such a connection (or when it lost the scope) the copy is removed. Nothing but a fixed code is logged: never the other side's words, a title or the key.
/// </summary>
public sealed class TodoSyncWorker(TodoLink todo, TodoClient client, TodoStore store, PlanStore plans, NpgsqlDataSource db, TimeProvider clock, ILogger<TodoSyncWorker> log) : BackgroundService
{
    public const string Scope = TodoLink.Scope;
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _wake = new(0, 1);

    /// <summary>Something changed (a block, a tick): the next round comes now.</summary>
    public void Nudge() { try { if (_wake.CurrentCount == 0) _wake.Release(); } catch (SemaphoreFullException) { } }

    /// <summary>A round is asked for and has not run yet.</summary>
    public bool Nudged => _wake.CurrentCount > 0;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(20), stop); } catch (OperationCanceledException) { return; }
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnceAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogError("To-Do sync round failed: {Type}", e.GetType().Name); }
            try { await _wake.WaitAsync(Every, stop); } catch (OperationCanceledException) { return; }
        }
    }

    /// <returns><c>none</c> (no connection with the scope), <c>ok</c>, or the fixed code of the failure.</returns>
    public async Task<string> RunOnceAsync(CancellationToken ct)
    {
        var link = await todo.FindAsync(ct);
        var saved = await store.CursorAsync(ct);
        if (link is null)
        {
            if (saved is not null) foreach (var user in await store.ClearAsync(ct)) await plans.MarkDirtyAsync(user, ct);
            return "none";
        }
        if (saved is { } other && !string.Equals(other.Origin, link.Origin, StringComparison.OrdinalIgnoreCase)) { await store.ClearAsync(ct); saved = null; }
        var since = saved?.Cursor is { Length: > 0 } cursor ? cursor : null;
        var started = await db.ScalarAsync<DateTime>("select now()", ct);
        var (batch, failure) = await client.ReadAsync(link, since, ct);
        if (failure == TodoFailure.Expired && since is not null) (batch, failure) = await client.ReadAsync(link, null, ct);       // "read all again"
        var result = "ok";
        if (batch is null)
        {
            log.LogWarning("To-Do read failed: {Code}", failure.ToString());
            result = failure.ToString();
        }
        else
        {
            var people = await store.PeopleAsync(batch.Touched.Select(t => t.Sub).Concat(batch.Open.Select(i => i.Sub)), ct);
            var applied = await store.ApplyAsync(link.Origin, batch, people, ct);
            if (batch.Skipped > 0 || batch.Cut) log.LogInformation("To-Do read: {Skipped} rows skipped, cut {Cut}", batch.Skipped, batch.Cut);
            await ReopenAsync(batch, people, started, ct);
            var dirty = applied.Changed.ToHashSet();
            // a cut read does not say what is missing
            if (!batch.Cut) dirty.UnionWith(await DropBlocksAsync(applied.Moved, ct));
            foreach (var user in dirty) await plans.MarkDirtyAsync(user, ct);
            await db.ExecAsync("delete from todo_tick where done_at < now() - interval '35 days'", ct);
        }
        await TellAsync(link, ct);
        return result;
    }

    /// <summary>What was ticked here and is open again in To-Do: the tick goes and its blocks are planned again. Only for ticks older than the read.</summary>
    private async Task ReopenAsync(TodoBatch batch, IReadOnlyDictionary<string, Guid> people, DateTime started, CancellationToken ct)
    {
        foreach (var item in batch.Open)
        {
            if (!people.TryGetValue(item.Sub, out var user)) continue;
            if (await db.ExecAsync("delete from todo_tick where user_id = $1 and item_id = $2 and occurrence = $3 and done_at < $4", ct, user, item.Id, item.Occurrence, started) == 0) continue;
            await db.ExecAsync(Calendar.Tasks.TaskBlocks.ReopenSql, ct, user, item.Id, item.Occurrence);
            await db.ExecAsync("delete from todo_slot where user_id = $1 and item_id = $2 and occurrence = $3", ct, user, item.Id, item.Occurrence);
        }
    }

    /// <summary>
    /// Takes away the planned blocks of items that are not open any more (done, dropped, deleted, another occurrence, ticked here), also the ones the person placed, and of items moved to other days the ones the planner placed.
    /// One run of the planner for each person, so it shows under Changes. Answers whose plan changed.
    /// </summary>
    private async Task<List<Guid>> DropBlocksAsync(IReadOnlyCollection<(Guid User, Guid Item, string Occurrence)> moved, CancellationToken ct)
    {
        var rows = await db.QueryAsync("""
            select e.user_id, e.id, e.plan_key, e.todo_item_id, e.starts_at, e.ends_at, e.state, e.pinned, e.calendar_id, e.title, e.todo_occurrence,
              not exists (select 1 from todo_item t where t.user_id = e.user_id and t.item_id = e.todo_item_id and t.occurrence = e.todo_occurrence)
              or exists (select 1 from todo_tick k where k.user_id = e.user_id and k.item_id = e.todo_item_id and k.occurrence = e.todo_occurrence)
            from entry e where e.origin = 'task' and e.todo_item_id is not null and e.state = 'planned' and e.deleted_at is null and e.plan_key is not null
            """, r => (User: r.GetGuid(0), Row: new ExistingRow(r.GetGuid(1), r.GetString(2), r.GetGuid(3), r.Time(4), r.Time(5), r.GetString(6), r.GetBoolean(7), r.IsDBNull(8) ? null : r.GetGuid(8), r.GetString(9)),
                Occurrence: r.GetString(10), Closed: r.GetBoolean(11)), ct);
        var users = new List<Guid>();
        var now = clock.GetUtcNow();
        foreach (var group in rows.Where(x => x.Closed || !x.Row.Pinned && moved.Contains((x.User, x.Row.RoutineId, x.Occurrence))).GroupBy(x => x.User))
        {
            await plans.ApplyAsync(group.Key, "event", "UTC", null, [], [], group.Select(x => new PlanStore.Removed(x.Row, "todo_gone", Force: x.Closed)).ToList(), null, now, ct);
            users.Add(group.Key);
        }
        return users;
    }

    /// <summary>
    /// Tells To-Do the slot of the next planned block of each item (<c>planned</c> with start and end), and takes back (<c>planned</c> without times) what it was told for a block that is gone. The same slot is not told twice; what could
    /// not be told is told in the next round.
    /// </summary>
    private async Task TellAsync(AppConnection link, CancellationToken ct)
    {
        var rows = await db.QueryAsync("""
            with want as (
              select distinct on (user_id, todo_item_id, todo_occurrence) user_id, todo_item_id as item_id, todo_occurrence as occurrence, starts_at, ends_at from entry
              where origin = 'task' and todo_item_id is not null and state = 'planned' and deleted_at is null and ends_at > now()
              order by user_id, todo_item_id, todo_occurrence, starts_at)
            select u.hub_sub, coalesce(w.user_id, s.user_id), coalesce(w.item_id, s.item_id), coalesce(w.occurrence, s.occurrence), w.starts_at, w.ends_at
            from want w full join todo_slot s on s.user_id = w.user_id and s.item_id = w.item_id and s.occurrence = w.occurrence
            join users u on u.id = coalesce(w.user_id, s.user_id)
            where u.hub_sub is not null and (w.starts_at, w.ends_at) is distinct from (s.start_at, s.end_at)
            limit 500
            """, r => (Sub: r.GetString(0), User: r.GetGuid(1), Item: r.GetGuid(2), Occurrence: r.GetString(3), Start: r.IsDBNull(4) ? (DateTimeOffset?)null : r.Time(4), End: r.IsDBNull(5) ? (DateTimeOffset?)null : r.Time(5)), ct);
        foreach (var x in rows)
        {
            var said = await client.ReportAsync(link, x.Item, x.Occurrence, x.Sub, "planned", ct, start: x.Start, end: x.End);
            if (said.Result is TodoReport.Unreachable or TodoReport.Refused) { log.LogWarning("To-Do was not told a slot: {Code}", said.Result.ToString()); return; }
            if (x.Start is null)
            {
                // nothing to show there any more (also when the item is gone); a switch that is off is asked again
                if (said.Result != TodoReport.Off) await db.ExecAsync("delete from todo_slot where user_id = $1 and item_id = $2 and occurrence = $3", ct, x.User, x.Item, x.Occurrence);
            }
            else if (said.Result == TodoReport.Ok)
                await db.ExecAsync("insert into todo_slot (user_id, item_id, occurrence, start_at, end_at) values ($1, $2, $3, $4, $5) on conflict (user_id, item_id, occurrence) do update set start_at = $4, end_at = $5", ct, x.User, x.Item, x.Occurrence, x.Start, x.End);
        }
    }
}

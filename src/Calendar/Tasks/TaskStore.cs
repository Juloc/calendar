using Base.Core;
using Base.Data;
using Npgsql;

namespace Calendar.Tasks;

public sealed record AreaRow(Guid Id, string Name, int Hue);

public sealed record TaskRow(Guid Id, Guid? AreaId, string Title, string Note, int Minutes, int MinPartMinutes, bool Splittable, DateOnly? DueOn, DateOnly? NotBefore, int Priority,
    string State, string Source, string? SourceApp, int MinutesDone, int SkipCount, DateTimeOffset CreatedAt);

public sealed record TaskInput(Guid? AreaId, string Title, string Note, int Minutes, int MinPartMinutes, bool Splittable, DateOnly? DueOn, DateOnly? NotBefore, int Priority);

/// <summary>Areas and tasks of a person. Every statement names the owner (DATA-03); an area id of another person is never accepted for a task.</summary>
public sealed class TaskStore(NpgsqlDataSource db)
{
    public const int MaxAreas = 20, MaxOpenTasks = 2000;
    private const string Cols = "id, area_id, title, note, minutes, min_part_minutes, splittable, due_on, not_before, priority, state, source, source_app, minutes_done, skip_count, created_at";

    private static TaskRow Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetInt32(5), r.GetBoolean(6),
        r.IsDBNull(7) ? null : DateOnly.FromDateTime(r.GetDateTime(7)), r.IsDBNull(8) ? null : DateOnly.FromDateTime(r.GetDateTime(8)), r.GetInt32(9), r.GetString(10), r.GetString(11), r.TextOrNull(12), r.GetInt32(13), r.GetInt32(14), r.Time(15));

    // ---------- areas ----------

    public Task<List<AreaRow>> AreasAsync(Guid userId, CancellationToken ct = default) =>
        db.QueryAsync("select id, name, hue from area where user_id = $1 order by lower(name)", r => new AreaRow(r.GetGuid(0), r.GetString(1), r.GetInt32(2)), ct, userId);

    public async Task<long> AreaCountAsync(Guid userId, CancellationToken ct = default) => await db.ScalarAsync<long>("select count(*) from area where user_id = $1", ct, userId);

    public async Task<Guid?> AddAreaAsync(Guid userId, string name, int hue, CancellationToken ct = default)
    {
        var id = Ids.New();
        return await db.ExecAsync("insert into area (id, user_id, name, hue) values ($1, $2, $3, $4) on conflict do nothing", ct, id, userId, name, hue) == 1 ? id : null;
    }

    public async Task<bool> UpdateAreaAsync(Guid userId, Guid id, string name, int hue, CancellationToken ct = default)
    {
        try { return await db.ExecAsync("update area set name = $3, hue = $4 where user_id = $1 and id = $2", ct, userId, id, name, hue) == 1; }
        catch (PostgresException e) when (e.SqlState == "23505") { return false; }
    }

    public async Task<bool> DeleteAreaAsync(Guid userId, Guid id, CancellationToken ct = default) => await db.ExecAsync("delete from area where user_id = $1 and id = $2", ct, userId, id) == 1;

    public Task<Guid?> AreaByNameAsync(Guid userId, string name, CancellationToken ct = default) =>
        db.ScalarAsync<Guid?>("select id from area where user_id = $1 and lower(name) = lower($2)", ct, userId, name);

    public async Task<bool> OwnsAreaAsync(Guid userId, Guid areaId, CancellationToken ct = default) => await db.ScalarAsync<bool>("select exists (select 1 from area where user_id = $1 and id = $2)", ct, userId, areaId);

    // ---------- tasks ----------

    public async Task<Page<TaskRow>> ListAsync(Guid userId, PageRequest page, string? state, Guid? area, bool noArea, DateOnly? dueBefore, bool noDue, CancellationToken ct = default)
    {
        Guid? after = Cursor.TryDecode(page.Cursor, out var id) ? id : null;
        var rows = await db.QueryAsync($"""
            select {Cols} from task where user_id = $1 and ($2::uuid is null or id < $2) and ($3::text is null or state = $3) and ($4::uuid is null or area_id = $4) and (not $5 or area_id is null)
              and ($6::date is null or due_on <= $6) and (not $7 or due_on is null)
            order by id desc limit $8
            """, Read, ct, userId, after, state, area, noArea, dueBefore, noDue, page.Limit + 1);
        return Page<TaskRow>.From(rows, page.Limit, t => Cursor.Encode(t.Id));
    }

    public Task<TaskRow?> FindAsync(Guid userId, Guid id, CancellationToken ct = default) => db.FirstAsync($"select {Cols} from task where user_id = $1 and id = $2", Read, ct, userId, id);

    public Task<List<TaskRow>> OpenAsync(Guid userId, CancellationToken ct = default) =>
        db.QueryAsync($"select {Cols} from task where user_id = $1 and state = 'open' order by due_on nulls last, priority, skip_count desc, created_at, id", Read, ct, userId);

    public async Task<long> OpenCountAsync(Guid userId, CancellationToken ct = default) => await db.ScalarAsync<long>("select count(*) from task where user_id = $1 and state = 'open'", ct, userId);

    public async Task<Guid> AddAsync(Guid userId, TaskInput i, string source = "hand", string? sourceApp = null, string? sourceRef = null, CancellationToken ct = default)
    {
        var id = Ids.New();
        await db.ExecAsync("""
            insert into task (id, user_id, area_id, title, note, minutes, min_part_minutes, splittable, due_on, not_before, priority, source, source_app, source_ref)
            values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
            """, ct, id, userId, i.AreaId, i.Title, i.Note, i.Minutes, i.MinPartMinutes, i.Splittable, i.DueOn, i.NotBefore, i.Priority, source, sourceApp, sourceRef);
        return id;
    }

    public Task<int> UpdateAsync(Guid userId, Guid id, TaskInput i, CancellationToken ct = default) =>
        db.ExecAsync("""
            update task set area_id = $3, title = $4, note = $5, minutes = $6, min_part_minutes = $7, splittable = $8, due_on = $9, not_before = $10, priority = $11, updated_at = now()
            where user_id = $1 and id = $2
            """, ct, userId, id, i.AreaId, i.Title, i.Note, i.Minutes, i.MinPartMinutes, i.Splittable, i.DueOn, i.NotBefore, i.Priority);

    public async Task<bool> SetStateAsync(Guid userId, Guid id, string state, CancellationToken ct = default) =>
        await db.ExecAsync("update task set state = $3, done_at = case when $3 = 'done' then now() else null end, updated_at = now() where user_id = $1 and id = $2", ct, userId, id, state) == 1;

    public Task<List<Guid>> AppTaskIdsAsync(Guid userId, string app, CancellationToken ct = default) =>
        db.QueryAsync("select id from task where user_id = $1 and source_app = $2", r => r.GetGuid(0), ct, userId, app);

    /// <summary>
    /// What an app sends, in one locked step: two first calls with the same reference make one task, the limits (500 open tasks for the app, 2000 for the person) are counted
    /// with the insert, an update keeps the area the person chose and the part size fits the new size.
    /// </summary>
    /// <returns>null when a limit is reached; otherwise the id of the task.</returns>
    public Task<Guid?> UpsertAppTaskAsync(Guid userId, string app, string reference, TaskInput i, Guid? areaFromName, Guid? defaultArea, int appLimit, CancellationToken ct = default) =>
        db.InTransactionAsync<Guid?>(async (conn, tx) =>
        {
            await using (var lockCmd = conn.Cmd(tx, "select pg_advisory_xact_lock(hashtextextended($1::text, 9))", userId.ToString())) await lockCmd.ExecuteNonQueryAsync(ct);
            await using (var exists = conn.Cmd(tx, "select exists (select 1 from task where user_id = $1 and source_app = $2 and source_ref = $3)", userId, app, reference))
            if (!(bool)(await exists.ExecuteScalarAsync(ct))!)
            {
                await using var counts = conn.Cmd(tx, "select count(*) filter (where state = 'open'), count(*) filter (where state = 'open' and source_app = $2) from task where user_id = $1", userId, app);
                await using var r = await counts.ExecuteReaderAsync(ct);
                await r.ReadAsync(ct);
                if (r.GetInt64(0) >= MaxOpenTasks || r.GetInt64(1) >= appLimit) return null;
            }
            await using var cmd = conn.Cmd(tx, """
                insert into task (id, user_id, area_id, title, note, minutes, min_part_minutes, splittable, due_on, not_before, priority, source, source_app, source_ref)
                values ($1, $2, $3, $4, $5, $6, $7, false, $8, $9, 2, 'app', $10, $11)
                on conflict (user_id, source_app, source_ref) where source_app is not null do update set
                  title = $4, note = $5, minutes = $6, min_part_minutes = least(task.min_part_minutes, $6), due_on = $8, not_before = $9,
                  area_id = case when $12 then $3 else task.area_id end, updated_at = now()
                returning id
                """, Ids.New(), userId, areaFromName ?? defaultArea, i.Title, i.Note, i.Minutes, Math.Min(i.MinPartMinutes, i.Minutes), i.DueOn, i.NotBefore, app, reference, areaFromName is not null);
            return (Guid?)await cmd.ExecuteScalarAsync(ct);
        }, ct);

    /// <summary>
    /// Sets the state of a routine or task block and, for a task block, moves its minutes in the same transaction under the person's lock (the one of a run and of the changes),
    /// with the old state read in the same step: marking done twice, or two requests at once, count the minutes once.
    /// </summary>
    /// <returns>false when there is no such block (or it is cancelled).</returns>
    public Task<bool> SetBlockStateAsync(Guid userId, Guid entryId, string state, CancellationToken ct = default) =>
        db.InTransactionAsync<bool>(async (conn, tx) =>
        {
            await using (var lockCmd = conn.Cmd(tx, "select pg_advisory_xact_lock(hashtextextended($1::text, 7))", userId.ToString())) await lockCmd.ExecuteNonQueryAsync(ct);
            Guid? taskId; string old; int minutes;
            await using (var sel = conn.Cmd(tx, "select state, task_id, (extract(epoch from ends_at - starts_at) / 60)::int from entry where user_id = $1 and id = $2 and origin in ('routine', 'task') and deleted_at is null and state <> 'cancelled' for update", userId, entryId))
            await using (var r = await sel.ExecuteReaderAsync(ct))
            {
                if (!await r.ReadAsync(ct)) return false;
                old = r.GetString(0); taskId = r.IsDBNull(1) ? null : r.GetGuid(1); minutes = r.GetInt32(2);
            }
            await using (var upd = conn.Cmd(tx, "update entry set state = $3, updated_at = now() where user_id = $1 and id = $2", userId, entryId, state)) await upd.ExecuteNonQueryAsync(ct);
            if (taskId is { } t && (state == "done") != (old == "done"))
            {
                await using var apply = conn.Cmd(tx, """
                    update task set minutes_done = greatest(0, minutes_done + $3),
                      state = case when state = 'open' and minutes_done + $3 >= minutes then 'done' when state = 'done' and minutes_done + $3 < minutes then 'open' else state end,
                      done_at = case when minutes_done + $3 >= minutes then coalesce(done_at, now()) else null end, updated_at = now()
                    where user_id = $1 and id = $2
                    """, userId, t, state == "done" ? minutes : -minutes);
                await apply.ExecuteNonQueryAsync(ct);
            }
            return true;
        }, ct);

    /// <summary>A block of a task was marked done (or open again): its minutes count toward the task; when all are done the task is done.</summary>
    public Task ApplyBlockAsync(Guid userId, Guid taskId, int minutes, bool nowDone, CancellationToken ct = default) =>
        db.ExecAsync("""
            update task set minutes_done = greatest(0, minutes_done + $3),
              state = case when state = 'open' and minutes_done + $3 >= minutes then 'done' when state = 'done' and minutes_done + $3 < minutes then 'open' else state end,
              done_at = case when minutes_done + $3 >= minutes then coalesce(done_at, now()) else null end, updated_at = now()
            where user_id = $1 and id = $2
            """, ct, userId, taskId, nowDone ? minutes : -minutes);

    public async Task<bool> DeleteAsync(Guid userId, Guid id, CancellationToken ct = default) => await db.ExecAsync("delete from task where user_id = $1 and id = $2", ct, userId, id) == 1;
}

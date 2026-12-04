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
    public const string Cols = "id, area_id, title, note, minutes, min_part_minutes, splittable, due_on, not_before, priority, state, source, source_app, minutes_done, skip_count, created_at";

    // The statements, for the services (a read service runs them on c.Sql, a write service on c.Tx) and for the methods below. Every one names the owner (DATA-03).
    public const string AreasSql = "select id, name, hue from area where user_id = $1 order by lower(name)";
    public const string AreaCountSql = "select count(*) from area where user_id = $1";
    public const string AreaInsertSql = "insert into area (id, user_id, name, hue) values ($1, $2, $3, $4) on conflict do nothing";
    public const string AreaUpdateSql = "update area set name = $3, hue = $4 where user_id = $1 and id = $2";
    public const string AreaDeleteSql = "delete from area where user_id = $1 and id = $2";
    public const string AreaByNameSql = "select id from area where user_id = $1 and lower(name) = lower($2)";
    public const string OwnsAreaSql = "select exists (select 1 from area where user_id = $1 and id = $2)";
    public const string ListSql = $"""
        select {Cols} from task where user_id = $1 and ($2::uuid is null or id < $2) and ($3::text is null or state = $3) and ($4::uuid is null or area_id = $4) and (not $5 or area_id is null)
          and ($6::date is null or due_on <= $6) and (not $7 or due_on is null)
        order by id desc limit $8
        """;
    public const string FindSql = $"select {Cols} from task where user_id = $1 and id = $2";
    public const string OpenSql = $"select {Cols} from task where user_id = $1 and state = 'open' order by due_on nulls last, priority, skip_count desc, created_at, id";
    public const string OpenCountSql = "select count(*) from task where user_id = $1 and state = 'open'";
    public const string InsertSql = """
        insert into task (id, user_id, area_id, title, note, minutes, min_part_minutes, splittable, due_on, not_before, priority, source, source_app, source_ref)
        values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14)
        """;
    public const string UpdateSql = """
        update task set area_id = $3, title = $4, note = $5, minutes = $6, min_part_minutes = $7, splittable = $8, due_on = $9, not_before = $10, priority = $11, updated_at = now()
        where user_id = $1 and id = $2
        """;
    public const string SetStateSql = "update task set state = $3, done_at = case when $3 = 'done' then now() else null end, updated_at = now() where user_id = $1 and id = $2";
    public const string DeleteSql = "delete from task where user_id = $1 and id = $2";
    public const string AppTaskIdsSql = "select id from task where user_id = $1 and source_app = $2";

    public static TaskRow Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.IsDBNull(1) ? null : r.GetGuid(1), r.GetString(2), r.GetString(3), r.GetInt32(4), r.GetInt32(5), r.GetBoolean(6),
        r.IsDBNull(7) ? null : DateOnly.FromDateTime(r.GetDateTime(7)), r.IsDBNull(8) ? null : DateOnly.FromDateTime(r.GetDateTime(8)), r.GetInt32(9), r.GetString(10), r.GetString(11), r.TextOrNull(12), r.GetInt32(13), r.GetInt32(14), r.Time(15));

    // ---------- areas ----------

    public Task<List<AreaRow>> AreasAsync(Guid userId, CancellationToken ct = default) => db.QueryAsync(AreasSql, ReadArea, ct, userId);

    public static AreaRow ReadArea(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetInt32(2));

    public async Task<long> AreaCountAsync(Guid userId, CancellationToken ct = default) => await db.ScalarAsync<long>(AreaCountSql, ct, userId);

    public async Task<Guid?> AddAreaAsync(Guid userId, string name, int hue, CancellationToken ct = default)
    {
        var id = Ids.New();
        return await db.ExecAsync(AreaInsertSql, ct, id, userId, name, hue) == 1 ? id : null;
    }

    public Task<Guid?> AreaByNameAsync(Guid userId, string name, CancellationToken ct = default) => db.ScalarAsync<Guid?>(AreaByNameSql, ct, userId, name);

    public async Task<bool> OwnsAreaAsync(Guid userId, Guid areaId, CancellationToken ct = default) => await db.ScalarAsync<bool>(OwnsAreaSql, ct, userId, areaId);

    // ---------- tasks ----------

    public Task<TaskRow?> FindAsync(Guid userId, Guid id, CancellationToken ct = default) => db.FirstAsync(FindSql, Read, ct, userId, id);

    public Task<List<TaskRow>> OpenAsync(Guid userId, CancellationToken ct = default) => db.QueryAsync(OpenSql, Read, ct, userId);

    public async Task<long> OpenCountAsync(Guid userId, CancellationToken ct = default) => await db.ScalarAsync<long>(OpenCountSql, ct, userId);

    public async Task<Guid> AddAsync(Guid userId, TaskInput i, string source = "hand", string? sourceApp = null, string? sourceRef = null, CancellationToken ct = default)
    {
        var id = Ids.New();
        await db.ExecAsync(InsertSql, ct, id, userId, i.AreaId, i.Title, i.Note, i.Minutes, i.MinPartMinutes, i.Splittable, i.DueOn, i.NotBefore, i.Priority, source, sourceApp, sourceRef);
        return id;
    }

    public async Task<bool> DeleteAsync(Guid userId, Guid id, CancellationToken ct = default) => await db.ExecAsync(DeleteSql, ct, userId, id) == 1;

    public Task<List<Guid>> AppTaskIdsAsync(Guid userId, string app, CancellationToken ct = default) => db.QueryAsync(AppTaskIdsSql, r => r.GetGuid(0), ct, userId, app);
}

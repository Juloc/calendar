using Base.Core;
using Base.Data;
using Npgsql;

namespace Calendar.Plans;

public sealed record RoutineRow(Guid Id, string Title, string Kind, int Minutes, string PerPeriod, int Times, int DaysOfWeek, string WindowFrom, string WindowTo, bool Flexible,
    int MinGapMinutes, int? AfterWorkMinutes, int Priority, bool Active, DateOnly? StartsOn, DateOnly? EndsOn);

public sealed record RoutineStats(int WeekTotal, int WeekDone, int WeekSkipped, int MonthTotal, int MonthDone, int MonthSkipped);

public sealed record RoutineInput(string Title, string Kind, int Minutes, string PerPeriod, int Times, int DaysOfWeek, string WindowFrom, string WindowTo, bool Flexible, int MinGapMinutes,
    int? AfterWorkMinutes, int Priority, bool Active, DateOnly? StartsOn, DateOnly? EndsOn);

/// <summary>The routines of a person (what to do, how long, how often, when it fits). Every statement names the owner (DATA-03).</summary>
public sealed class RoutineStore(NpgsqlDataSource db)
{
    public const int MaxRoutines = 50;
    private const string Cols = "id, title, kind, minutes, per_period, times, days_of_week, to_char(window_from, 'HH24:MI'), to_char(window_to, 'HH24:MI'), flexible, min_gap_minutes, after_work_minutes, priority, active, starts_on, ends_on";

    /// <summary>The routines of a person, in the order the page shows them (for a read service: <c>c.Sql</c>).</summary>
    public const string ListSql = $"select {Cols} from routine where user_id = $1 order by priority, lower(title), id";
    public const string FindSql = $"select {Cols} from routine where user_id = $1 and id = $2";
    public const string CountSql = "select count(*) from routine where user_id = $1";
    public const string LockSql = "select pg_advisory_xact_lock(hashtextextended($1::text, 8))";
    public const string InsertSql = """
        insert into routine (id, user_id, title, kind, minutes, per_period, times, days_of_week, window_from, window_to, flexible, min_gap_minutes, after_work_minutes, priority, active, starts_on, ends_on)
        values ($1, $2, $3, $4, $5, $6, $7, $8, $9::time, $10::time, $11, $12, $13, $14, $15, $16, $17)
        """;
    public const string UpdateSql = """
        update routine set title = $3, kind = $4, minutes = $5, per_period = $6, times = $7, days_of_week = $8, window_from = $9::time, window_to = $10::time, flexible = $11, min_gap_minutes = $12,
          after_work_minutes = $13, priority = $14, active = $15, starts_on = $16, ends_on = $17 where user_id = $1 and id = $2
        """;
    public const string StatsSql = """
        select routine_id,
          count(*) filter (where starts_at >= $2), count(*) filter (where starts_at >= $2 and state = 'done'), count(*) filter (where starts_at >= $2 and state = 'skipped'),
          count(*), count(*) filter (where state = 'done'), count(*) filter (where state = 'skipped')
        from entry where user_id = $1 and origin = 'routine' and routine_id is not null and starts_at >= $3 and starts_at <= $4 and (deleted_at is null or state = 'cancelled') and state <> 'cancelled'
        group by routine_id
        """;

    public static (Guid, RoutineStats) ReadStats(NpgsqlDataReader r) => (r.GetGuid(0), new RoutineStats((int)r.GetInt64(1), (int)r.GetInt64(2), (int)r.GetInt64(3), (int)r.GetInt64(4), (int)r.GetInt64(5), (int)r.GetInt64(6)));

    /// <summary>The values of an insert or update, in the order of <see cref="InsertSql"/> after the id and the owner (and of <see cref="UpdateSql"/> after the owner and the id).</summary>
    public static object?[] Values(RoutineInput i) => [i.Title, i.Kind, i.Minutes, i.PerPeriod, i.Times, (short)i.DaysOfWeek, i.WindowFrom, i.WindowTo, i.Flexible, i.MinGapMinutes, i.AfterWorkMinutes, i.Priority, i.Active, i.StartsOn, i.EndsOn];

    public static RoutineRow Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetInt32(5), r.GetInt16(6), r.GetString(7), r.GetString(8), r.GetBoolean(9),
        r.GetInt32(10), r.IsDBNull(11) ? null : r.GetInt32(11), r.GetInt32(12), r.GetBoolean(13), r.IsDBNull(14) ? null : DateOnly.FromDateTime(r.GetDateTime(14)), r.IsDBNull(15) ? null : DateOnly.FromDateTime(r.GetDateTime(15)));

    public Task<List<RoutineRow>> ListAsync(Guid userId, bool activeOnly = false, CancellationToken ct = default) =>
        db.QueryAsync($"select {Cols} from routine where user_id = $1 and (not $2 or active) order by priority, lower(title), id", Read, ct, userId, activeOnly);

    public Task<RoutineRow?> FindAsync(Guid userId, Guid id, CancellationToken ct = default) => db.FirstAsync($"select {Cols} from routine where user_id = $1 and id = $2", Read, ct, userId, id);

    public async Task<long> CountAsync(Guid userId, CancellationToken ct = default) => await db.ScalarAsync<long>("select count(*) from routine where user_id = $1", ct, userId);

    /// <returns>null when the person has the most routines allowed already. Counting and inserting are one step (parallel requests cannot pass the limit).</returns>
    public Task<Guid?> AddAsync(Guid userId, RoutineInput i, CancellationToken ct = default) =>
        db.InTransactionAsync<Guid?>(async (conn, tx) =>
        {
            await using (var lockCmd = conn.Cmd(tx, "select pg_advisory_xact_lock(hashtextextended($1::text, 8))", userId.ToString())) await lockCmd.ExecuteNonQueryAsync(ct);
            await using (var count = conn.Cmd(tx, "select count(*) from routine where user_id = $1", userId))
                if ((long)(await count.ExecuteScalarAsync(ct))! >= MaxRoutines) return null;
            var id = Ids.New();
            await conn.ExecAsync(tx, InsertSql, ct, [id, userId, .. Values(i)]);
            return id;
        }, ct);

    public Task<int> UpdateAsync(Guid userId, Guid id, RoutineInput i, CancellationToken ct = default) => db.ExecAsync(UpdateSql, ct, [userId, id, .. Values(i)]);

    public async Task<bool> DeleteAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        await db.ExecAsync("delete from routine where user_id = $1 and id = $2", ct, userId, id) == 1;

    public Task<List<Guid>> UsersWithActiveRoutinesAsync(CancellationToken ct = default) =>
        db.QueryAsync("select distinct r.user_id from routine r join users u on u.id = r.user_id where r.active and u.state = 'active'", r => r.GetGuid(0), ct);

    /// <summary>How the routine did lately: blocks that have started in the last seven and twenty-eight days, how many were done and how many skipped (skipped is counted, not dropped).</summary>
    public async Task<Dictionary<Guid, RoutineStats>> StatsAsync(Guid userId, DateTimeOffset now, CancellationToken ct = default)
    {
        var rows = await db.QueryAsync(StatsSql, ReadStats, ct, userId, now.AddDays(-7), now.AddDays(-28), now);
        return rows.ToDictionary(r => r.Item1, r => r.Item2);
    }
}

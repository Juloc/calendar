using System.Text.Json.Serialization;
using Base.Core;
using Base.Data;
using Npgsql;

namespace Calendar.Plans;

public sealed record RoutineRow(Guid Id, string Title, string Kind, int Minutes, string PerPeriod, int Times, int DaysOfWeek, string WindowFrom, string WindowTo, bool Flexible,
    int MinGapMinutes, int? AfterWorkMinutes, int Priority, bool Active, DateOnly? StartsOn, DateOnly? EndsOn,
    [property: JsonIgnore] int? Colour = null, [property: JsonIgnore] string? Icon = null, [property: JsonIgnore] int Revision = 1);

public sealed record RoutineStats(int WeekTotal, int WeekDone, int WeekSkipped, int MonthTotal, int MonthDone, int MonthSkipped);

public sealed record RoutineInput(string Title, string Kind, int Minutes, string PerPeriod, int Times, int DaysOfWeek, string WindowFrom, string WindowTo, bool Flexible, int MinGapMinutes,
    int? AfterWorkMinutes, int Priority, bool Active, DateOnly? StartsOn, DateOnly? EndsOn,
    int? Colour = null, string? Icon = null, bool SetMark = false);

/// <summary>The routines of a person (what to do, how long, how often, when it fits). Every statement names the owner (DATA-03).</summary>
public sealed class RoutineStore(NpgsqlDataSource db)
{
    public const int MaxRoutines = 50;
    private const string Cols = "id, title, kind, minutes, per_period, times, days_of_week, to_char(window_from, 'HH24:MI'), to_char(window_to, 'HH24:MI'), flexible, min_gap_minutes, after_work_minutes, priority, active, starts_on, ends_on, colour, icon, revision";

    /// <summary>The routines of a person, in the order the page shows them (for a read service: <c>c.Sql</c>).</summary>
    public const string ListSql = $"select {Cols} from routine where user_id = $1 and deleted_at is null order by priority, lower(title), id";
    public const string FindSql = $"select {Cols} from routine where user_id = $1 and id = $2 and deleted_at is null";
    public const string CountSql = "select count(*) from routine where user_id = $1 and deleted_at is null";
    public const string LockSql = "select pg_advisory_xact_lock(hashtextextended($1::text, 8))";
    public const string InsertSql = """
        insert into routine (id, user_id, title, kind, minutes, per_period, times, days_of_week, window_from, window_to, flexible, min_gap_minutes, after_work_minutes, priority, active, starts_on, ends_on, colour, icon)
        values ($1, $2, $3, $4, $5, $6, $7, $8, $9::time, $10::time, $11, $12, $13, $14, $15, $16, $17, $18, $19)
        """;
    public const string UpdateSql = """
        update routine set title = $3, kind = $4, minutes = $5, per_period = $6, times = $7, days_of_week = $8, window_from = $9::time, window_to = $10::time, flexible = $11, min_gap_minutes = $12,
          after_work_minutes = $13, priority = $14, active = $15, starts_on = $16, ends_on = $17,
          colour = case when $18 then $19::smallint else colour end, icon = case when $18 then $20 else icon end,
          changed_from = to_jsonb(routine) - 'changed_from' - 'ai_made', revision = revision + 1
        where user_id = $1 and id = $2 and deleted_at is null
        """;
    /// <summary>The values before the last change, back: only while the routine is at the revision ($3) that change left it at (a change is taken back once).</summary>
    public const string UndoUpdateSql = """
        update routine r set title = x.title, kind = x.kind, minutes = x.minutes, per_period = x.per_period, times = x.times, days_of_week = x.days_of_week, window_from = x.window_from, window_to = x.window_to,
          flexible = x.flexible, min_gap_minutes = x.min_gap_minutes, after_work_minutes = x.after_work_minutes, priority = x.priority, active = x.active, starts_on = x.starts_on, ends_on = x.ends_on,
          colour = x.colour, icon = x.icon, changed_from = null, revision = r.revision + 1
        from (select (jsonb_populate_record(null::routine, changed_from)).* from routine where user_id = $1 and id = $2) x
        where r.user_id = $1 and r.id = $2 and r.deleted_at is null and r.changed_from is not null and r.revision = $3
        """;

    /// <summary>What <see cref="RoutineMarks.Effective"/> needs: every routine of a person in the order of creation.</summary>
    public const string MarksSql = "select id, title, colour, icon from routine where user_id = $1 order by created_at, id";
    public static StoredMark ReadMark(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetInt16(2), r.IsDBNull(3) ? null : r.GetString(3));

    public const string StatsSql = """
        select routine_id,
          count(*) filter (where starts_at >= $2), count(*) filter (where starts_at >= $2 and state = 'done'), count(*) filter (where starts_at >= $2 and state = 'skipped'),
          count(*), count(*) filter (where state = 'done'), count(*) filter (where state = 'skipped')
        from entry where user_id = $1 and origin = 'routine' and routine_id is not null and starts_at >= $3 and starts_at <= $4 and (deleted_at is null or state = 'cancelled') and state <> 'cancelled'
        group by routine_id
        """;

    public static (Guid, RoutineStats) ReadStats(NpgsqlDataReader r) => (r.GetGuid(0), new RoutineStats((int)r.GetInt64(1), (int)r.GetInt64(2), (int)r.GetInt64(3), (int)r.GetInt64(4), (int)r.GetInt64(5), (int)r.GetInt64(6)));

    /// <summary>The values of an insert, in the order of <see cref="InsertSql"/> after the id and the owner.</summary>
    public static object?[] InsertValues(RoutineInput i) => [.. Values(i), (short?)i.Colour, i.Icon];

    /// <summary>The values of an update, in the order of <see cref="UpdateSql"/> after the owner and the id.</summary>
    public static object?[] UpdateValues(RoutineInput i) => [.. Values(i), i.SetMark, (short?)i.Colour, i.Icon];

    private static object?[] Values(RoutineInput i) => [i.Title, i.Kind, i.Minutes, i.PerPeriod, i.Times, (short)i.DaysOfWeek, i.WindowFrom, i.WindowTo, i.Flexible, i.MinGapMinutes, i.AfterWorkMinutes, i.Priority, i.Active, i.StartsOn, i.EndsOn];

    public static RoutineRow Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetString(4), r.GetInt32(5), r.GetInt16(6), r.GetString(7), r.GetString(8), r.GetBoolean(9),
        r.GetInt32(10), r.IsDBNull(11) ? null : r.GetInt32(11), r.GetInt32(12), r.GetBoolean(13), r.IsDBNull(14) ? null : DateOnly.FromDateTime(r.GetDateTime(14)), r.IsDBNull(15) ? null : DateOnly.FromDateTime(r.GetDateTime(15)),
        r.IsDBNull(16) ? null : r.GetInt16(16), r.IsDBNull(17) ? null : r.GetString(17), r.GetInt32(18));

    public Task<List<RoutineRow>> ListAsync(Guid userId, bool activeOnly = false, CancellationToken ct = default) =>
        db.QueryAsync($"select {Cols} from routine where user_id = $1 and deleted_at is null and (not $2 or active) order by priority, lower(title), id", Read, ct, userId, activeOnly);

    public Task<RoutineRow?> FindAsync(Guid userId, Guid id, CancellationToken ct = default) => db.FirstAsync($"select {Cols} from routine where user_id = $1 and id = $2 and deleted_at is null", Read, ct, userId, id);
    public async Task<bool> DeleteAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        await db.ExecAsync("delete from routine where user_id = $1 and id = $2", ct, userId, id) == 1;

    /// <summary>Deleted by the person or the AI: set aside for 30 days with the run that took its blocks (<c>removed_run</c>).</summary>
    public async Task<bool> SetAsideAsync(Guid userId, Guid id, DateTimeOffset now, CancellationToken ct = default) =>
        await db.ExecAsync("update routine set deleted_at = $3, removed_run = null, revision = revision + 1 where user_id = $1 and id = $2 and deleted_at is null", ct, userId, id, now) == 1;

    /// <summary>A set aside routine is back, only while it is at revision <paramref name="mark"/>. Answers the run that took its blocks.</summary>
    public async Task<(bool Found, Guid? Run)> TakeOutAsync(Guid userId, Guid id, int mark, DateTimeOffset now, CancellationToken ct = default)
    {
        var rows = await db.QueryAsync("""
            update routine r set deleted_at = null, removed_run = null, revision = r.revision + 1 from (select removed_run from routine where user_id = $1 and id = $2) old
            where r.user_id = $1 and r.id = $2 and r.deleted_at is not null and r.deleted_at > $3 and r.revision = $4 returning old.removed_run
            """, x => x.IsDBNull(0) ? (Guid?)null : x.GetGuid(0), ct, userId, id, now - Base.Data.Bin.Keep, mark);
        return (rows.Count == 1, rows.FirstOrDefault());
    }

    /// <summary>Is a set aside routine there to be taken out (so a refused undo says "changed again", not "not found")?</summary>
    public async Task<bool> IsSetAsideAsync(Guid userId, Guid id, DateTimeOffset now, CancellationToken ct = default) =>
        await db.ScalarAsync<bool>("select exists (select 1 from routine where user_id = $1 and id = $2 and deleted_at > $3)", ct, userId, id, now - Base.Data.Bin.Keep);

    /// <summary>
    /// Paused or running again, with the run that took its blocks; answers the run of before and the new revision. Not changed when it was in that state already (or is not there), or, with <paramref name="mark"/>, when it is not at that revision.
    /// </summary>
    public async Task<(bool Changed, Guid? Run, int Revision)> SetActiveAsync(Guid userId, Guid id, bool active, CancellationToken ct = default, int? mark = null)
    {
        var rows = await db.QueryAsync("""
            update routine r set active = $3, removed_run = null, revision = r.revision + 1 from (select removed_run from routine where user_id = $1 and id = $2) old
            where r.user_id = $1 and r.id = $2 and r.deleted_at is null and r.active <> $3 and ($4::int is null or r.revision = $4) returning old.removed_run, r.revision
            """, x => (Run: x.IsDBNull(0) ? (Guid?)null : x.GetGuid(0), Revision: x.GetInt32(1)), ct, userId, id, active, mark);
        return rows.Count == 1 ? (true, rows[0].Run, rows[0].Revision) : (false, null, 0);
    }

    public Task SetRemovedRunAsync(Guid userId, Guid id, Guid? run, CancellationToken ct = default) =>
        db.ExecAsync("update routine set removed_run = $3 where user_id = $1 and id = $2", ct, userId, id, run);

    public Task<List<Guid>> UsersWithActiveRoutinesAsync(CancellationToken ct = default) =>
        db.QueryAsync("select distinct r.user_id from routine r join users u on u.id = r.user_id where r.active and r.deleted_at is null and u.state = 'active' and u.hub_ended_at is null", r => r.GetGuid(0), ct);
}

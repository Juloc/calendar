using Base.Data;
using Npgsql;

namespace Calendar.Entries;

public sealed record PlanSettings(string Zone, string DayStart, string DayEnd, int MaxPlannedMinutes, int BufferEventBefore, int BufferEventAfter, int BufferAppointmentBefore, int BufferAppointmentAfter, int HorizonDays);

/// <summary>The person's time zone, day window, daily limit of planned time, buffers around dates and how far ahead the planner lays blocks (ARCHITECTURE.md 1.4).</summary>
public sealed class PlanSettingsStore(NpgsqlDataSource db)
{
    public const string DefaultZone = "Europe/Berlin";
    public static readonly PlanSettings Defaults = new(DefaultZone, "07:00", "21:00", 240, 10, 10, 30, 15, 14);

    /// <summary>The person's time zone (no row: the default), for a read service: <c>c.Sql</c>.</summary>
    public const string ZoneSql = "select zone from plan_settings where user_id = $1";

    public const string GetSql = """
        select zone, to_char(day_start, 'HH24:MI'), to_char(day_end, 'HH24:MI'), max_planned_minutes, buffer_event_before, buffer_event_after, buffer_appointment_before, buffer_appointment_after, horizon_days
        from plan_settings where user_id = $1
        """;

    public static PlanSettings Read(Npgsql.NpgsqlDataReader r) => new(r.GetString(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetInt32(6), r.GetInt32(7), r.GetInt32(8));

    public const string SetSql = """
        insert into plan_settings (user_id, zone, day_start, day_end, max_planned_minutes, buffer_event_before, buffer_event_after, buffer_appointment_before, buffer_appointment_after, horizon_days)
        values ($1, $2, $3::time, $4::time, $5, $6, $7, $8, $9, $10)
        on conflict (user_id) do update set zone = $2, day_start = $3::time, day_end = $4::time, max_planned_minutes = $5, buffer_event_before = $6, buffer_event_after = $7,
          buffer_appointment_before = $8, buffer_appointment_after = $9, horizon_days = $10
        """;

    public static object?[] Values(Guid userId, PlanSettings s) => [userId, s.Zone, s.DayStart, s.DayEnd, s.MaxPlannedMinutes, s.BufferEventBefore, s.BufferEventAfter, s.BufferAppointmentBefore, s.BufferAppointmentAfter, s.HorizonDays];

    public async Task<PlanSettings> GetAsync(Guid userId, CancellationToken ct = default) => await db.FirstAsync(GetSql, Read, ct, userId) ?? Defaults;

    public Task SetAsync(Guid userId, PlanSettings s, CancellationToken ct = default) => db.ExecAsync(SetSql, ct, Values(userId, s));
}

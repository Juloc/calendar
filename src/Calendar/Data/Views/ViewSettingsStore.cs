using Calendar.Entries;
using Npgsql;

namespace Calendar.Views;

/// <summary>The person's own view choices: the week with its weekend, how many days the days view shows (2 to 7), and whether done and skipped blocks are drawn.</summary>
public sealed record ViewSettings(bool Weekend, int Days, bool Done)
{
    public const int MinDays = 2, MaxDays = 7;
    public static readonly ViewSettings Defaults = new(true, 3, true);
}

/// <summary>The SQL of the view choices. One person's row only (DATA-03).</summary>
public static class ViewSettingsStore
{
    /// <summary>The plan settings and the view choices in one trip: the columns of <see cref="PlanSettingsStore.Read"/> first (null when the person has no plan row), then the three choices (their defaults without a row).</summary>
    public const string ReadSql = """
        select p.zone, to_char(p.day_start, 'HH24:MI'), to_char(p.day_end, 'HH24:MI'), p.max_planned_minutes, p.buffer_event_before, p.buffer_event_after, p.buffer_appointment_before,
               p.buffer_appointment_after, p.horizon_days, coalesce(v.weekend, true), coalesce(v.days, 3), coalesce(v.done, true)
        from (select $1::uuid as id) me
        left join plan_settings p on p.user_id = me.id
        left join view_settings v on v.user_id = me.id
        """;

    public static (PlanSettings Plan, ViewSettings View) Read(NpgsqlDataReader r) =>
        (r.IsDBNull(0) ? PlanSettingsStore.Defaults : PlanSettingsStore.Read(r), new ViewSettings(r.GetBoolean(9), r.GetInt32(10), r.GetBoolean(11)));

    /// <summary>Writes what is given and leaves the rest: a choice that is null stays.</summary>
    public const string SetSql = """
        insert into view_settings (user_id, weekend, days, done) values ($1, coalesce($2::boolean, true), coalesce($3::int, 3), coalesce($4::boolean, true))
        on conflict (user_id) do update set weekend = coalesce($2::boolean, view_settings.weekend), days = coalesce($3::int, view_settings.days), done = coalesce($4::boolean, view_settings.done)
        """;
}

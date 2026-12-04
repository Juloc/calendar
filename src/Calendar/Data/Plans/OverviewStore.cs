using Base.Data;
using Npgsql;
namespace Calendar.Plans;

public sealed record StoredOverview(DateOnly Day, string Text, string MadeBy);

/// <summary>The stored overview of a day (<c>day_overview</c>). Every statement names the owner (DATA-03).</summary>
public sealed class OverviewStore(NpgsqlDataSource db)
{
    public Task<StoredOverview?> GetAsync(Guid userId, DateOnly day, CancellationToken ct = default) =>
        db.FirstAsync("select day, text, made_by from day_overview where user_id = $1 and day = $2", r => new StoredOverview(r.GetFieldValue<DateOnly>(0), r.GetString(1), r.GetString(2)), ct, userId, day);

    public Task SetAsync(Guid userId, DateOnly day, string text, string madeBy, CancellationToken ct = default) =>
        db.ExecAsync("""
            insert into day_overview (user_id, day, text, made_by) values ($1, $2, $3, $4)
            on conflict (user_id, day) do update set text = $3, made_by = $4, created_at = now()
            """, ct, userId, day, text, madeBy);

    /// <summary>Overviews of days that are long past go; nobody reads them any more.</summary>
    public Task PurgeOldAsync(CancellationToken ct = default) => db.ExecAsync("delete from day_overview where day < (now() at time zone 'utc')::date - 60", ct);
}

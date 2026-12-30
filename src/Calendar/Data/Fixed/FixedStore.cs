using Base.Accounts;
using Base.Core;
using Base.Data;
using Npgsql;

namespace Calendar.Fixed;

public sealed record SourceRow(Guid Id, Guid UserId, string Title, string Url, DateTimeOffset? FetchedAt, string? Error, int FailStreak, int Entries);
public sealed record BirthdayRow(Guid Id, string Name, int Month, int Day, int? Year);

/// <summary>
/// Fixed dates: subscription links (the link is encrypted and bound to its person) and birthdays. Every statement names the owner (DATA-03).
/// The entries they make are rows of <c>entry</c> with origin "fixed", read only, without a Google calendar.
/// </summary>
public sealed class FixedStore(NpgsqlDataSource db, SecretBox box, TimeProvider clock)
{
    public const int MaxSources = 20, MaxBirthdays = 500, MaxEntriesPerSource = 5000;

    private string Seal(string plain, Guid owner) => Convert.ToBase64String(box.Encrypt(plain, owner));
    private string Open(string stored, Guid owner)
    {
        try { return box.Decrypt(Convert.FromBase64String(stored), owner) ?? ""; }
        catch (FormatException) { return ""; }
    }

    /// <summary>Reads a row of <see cref="ListSql"/> (the link is opened for its person; only the services show its host).</summary>
    public SourceRow ReadSource(NpgsqlDataReader r)
    {
        var user = r.GetGuid(1);
        return new(r.GetGuid(0), user, r.GetString(2), r.TextOrNull(3) is { } u ? Open(u, user) : "", r.IsDBNull(4) ? null : r.Time(4), r.TextOrNull(5), r.GetInt32(6), (int)r.GetInt64(7));
    }

    public const string SourceCols = "s.id, s.user_id, s.title, s.url_enc, s.fetched_at, s.fetch_error, s.fail_streak, (select count(*) from entry e where e.fixed_source_id = s.id and e.deleted_at is null)";

    /// <summary>The person's links (for a read service: <c>c.Sql</c> with <see cref="ReadSource"/>).</summary>
    public const string ListSql = $"select {SourceCols} from fixed_source s where s.user_id = $1 and s.kind = 'ics' order by lower(s.title), s.id";
    public const string DeleteSourceSql = "delete from fixed_source where user_id = $1 and id = $2 and kind = 'ics'";
    public const string BirthdaysSql = "select id, name, month, day, year from birthday where user_id = $1 order by month, day, lower(name)";

    public Task<List<SourceRow>> ListAsync(Guid userId, CancellationToken ct = default) => db.QueryAsync(ListSql, ReadSource, ct, userId);

    public Task<SourceRow?> FindAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        db.FirstAsync($"select {SourceCols} from fixed_source s where s.user_id = $1 and s.id = $2 and s.kind = 'ics'", ReadSource, ct, userId, id);

    public async Task<long> CountAsync(Guid userId, CancellationToken ct = default) =>
        await db.ScalarAsync<long>("select count(*) from fixed_source where user_id = $1 and kind = 'ics'", ct, userId);

    public async Task<Guid> AddAsync(Guid userId, string title, string url, CancellationToken ct = default)
    {
        var id = Ids.New();
        await db.ExecAsync("insert into fixed_source (id, user_id, kind, title, url_enc) values ($1, $2, 'ics', $3, $4)", ct, id, userId, title, Seal(url, userId));
        return id;
    }

    public Task<int> UpdateAsync(Guid userId, Guid id, string title, string? url, CancellationToken ct = default) =>
        db.ExecAsync("update fixed_source set title = $3, url_enc = coalesce($4, url_enc), next_fetch_at = case when $4 is null then next_fetch_at else now() end, fetch_error = case when $4 is null then fetch_error else null end, fail_streak = case when $4 is null then fail_streak else 0 end where user_id = $1 and id = $2 and kind = 'ics'",
            ct, userId, id, title, url is null ? null : Seal(url, userId));

    public async Task<bool> DeleteAsync(Guid userId, Guid id, CancellationToken ct = default) => await db.ExecAsync(DeleteSourceSql, ct, userId, id) == 1;

    /// <summary>Links that are due, for people who are active (a blocked person's links are not fetched).</summary>
    public Task<List<SourceRow>> DueAsync(int limit, CancellationToken ct = default) =>
        db.QueryAsync($"select {SourceCols} from fixed_source s join users u on u.id = s.user_id where s.kind = 'ics' and s.next_fetch_at <= $1 and u.state = 'active' and u.hub_ended_at is null order by s.next_fetch_at limit $2", ReadSource, ct, clock.GetUtcNow(), limit);

    public Task<List<Guid>> DueBirthdayUsersAsync(CancellationToken ct = default) =>
        db.QueryAsync("select s.user_id from fixed_source s join users u on u.id = s.user_id where s.kind = 'birthdays' and s.next_fetch_at <= $1 and u.state = 'active' and u.hub_ended_at is null", r => r.GetGuid(0), ct, clock.GetUtcNow());

    public Task SaveResultAsync(Guid userId, Guid id, string? error, DateTimeOffset next, int streak, CancellationToken ct = default) =>
        db.ExecAsync("update fixed_source set fetch_error = $2::text, next_fetch_at = $3, fail_streak = $4, fetched_at = case when $2::text is null then $5 else fetched_at end where id = $1 and user_id = $6", ct, id, error, next, streak, clock.GetUtcNow(), userId);

    /// <summary>Replaces what a source shows, in one transaction. Nothing here is ever queued for Google.</summary>
    public Task ReplaceEntriesAsync(Guid userId, Guid sourceId, string zone, string kind, IReadOnlyList<Occurrence> items, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            await using var sql = SqlTx.Over(conn, tx);
            await ReplaceEntriesAsync(sql, userId, sourceId, zone, kind, items, ct);
        }, ct);

    /// <summary>The same in the transaction of the caller.</summary>
    public static async ValueTask ReplaceEntriesAsync(SqlTx tx, Guid userId, Guid sourceId, string zone, string kind, IReadOnlyList<Occurrence> items, CancellationToken ct)
    {
        // two refreshes of one source at once take turns (the second waits here), so they cannot both insert and double the dates
        await LockSourceAsync(tx, userId, sourceId, ct);
        await tx.ExecAsync("delete from entry where user_id = $1 and fixed_source_id = $2", ct, userId, sourceId);
        foreach (var o in items.Take(MaxEntriesPerSource))
            await tx.ExecAsync("""
                insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, pinned, readonly, fixed_source_id)
                values ($1, $2, 'fixed', $3, $4, $5, $6, $7, $8, false, false, true, $9)
                """, ct, Ids.New(), userId, kind, o.Title, o.Start, o.End, o.AllDay, zone, sourceId);
    }

    public static async ValueTask LockSourceAsync(SqlTx tx, Guid userId, Guid sourceId, CancellationToken ct) =>
        await tx.QueryAsync("select 1 from fixed_source where id = $1 and user_id = $2 for update", r => r.GetInt32(0), ct, sourceId, userId);

    /// <summary>The hidden "birthdays" source, in the transaction of the caller and locked until it ends.</summary>
    public static async ValueTask<Guid> BirthdaySourceAsync(SqlTx tx, Guid userId, CancellationToken ct)
    {
        await tx.ExecAsync("insert into fixed_source (id, user_id, kind, title) values ($1, $2, 'birthdays', 'Birthdays') on conflict (user_id) where kind = 'birthdays' do nothing", ct, Ids.New(), userId);
        var id = (await tx.QueryAsync("select id from fixed_source where user_id = $1 and kind = 'birthdays'", r => r.GetGuid(0), ct, userId))[0];
        await LockSourceAsync(tx, userId, id, ct);
        return id;
    }

    // ---------- birthdays ----------

    public Task<List<BirthdayRow>> BirthdaysAsync(Guid userId, CancellationToken ct = default) =>
        db.QueryAsync(BirthdaysSql, ReadBirthday, ct, userId);

    public static BirthdayRow ReadBirthday(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetInt16(2), r.GetInt16(3), r.IsDBNull(4) ? null : r.GetInt16(4));

    public async Task<long> BirthdayCountAsync(Guid userId, CancellationToken ct = default) => await db.ScalarAsync<long>("select count(*) from birthday where user_id = $1", ct, userId);

    public async Task<Guid> AddBirthdayAsync(Guid userId, string name, int month, int day, int? year, CancellationToken ct = default)
    {
        var id = Ids.New();
        await db.ExecAsync("insert into birthday (id, user_id, name, month, day, year) values ($1, $2, $3, $4, $5, $6)", ct, id, userId, name, (short)month, (short)day, year is null ? null : (short)year);
        return id;
    }

    public Task<int> UpdateBirthdayAsync(Guid userId, Guid id, string name, int month, int day, int? year, CancellationToken ct = default) =>
        db.ExecAsync("update birthday set name = $3, month = $4, day = $5, year = $6 where user_id = $1 and id = $2", ct, userId, id, name, (short)month, (short)day, year is null ? null : (short)year);

    public async Task<bool> DeleteBirthdayAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        await db.ExecAsync("delete from birthday where user_id = $1 and id = $2", ct, userId, id) == 1;

    /// <summary>The person's hidden "birthdays" source: the entries of all their birthdays hang on it.</summary>
    public async Task<Guid> BirthdaySourceAsync(Guid userId, CancellationToken ct = default)
    {
        var id = Ids.New();
        await db.ExecAsync("insert into fixed_source (id, user_id, kind, title) values ($1, $2, 'birthdays', 'Birthdays') on conflict (user_id) where kind = 'birthdays' do nothing", ct, id, userId);
        return await db.ScalarAsync<Guid>("select id from fixed_source where user_id = $1 and kind = 'birthdays'", ct, userId);
    }

    public Task ScheduleBirthdaysAsync(Guid userId, DateTimeOffset next, CancellationToken ct = default) =>
        db.ExecAsync("update fixed_source set next_fetch_at = $2 where user_id = $1 and kind = 'birthdays'", ct, userId, next);
}

/// <summary>
/// The dates other apps deliver: entries of a hidden fixed source of kind "app", one per person and app (read only, never written to Google). In the transaction of the service that calls it (SVC-01); every statement names the
/// owner (DATA-03).
/// </summary>
public static class AppDates
{
    public const int MaxPerApp = 500;

    public static async ValueTask<Guid> SourceAsync(SqlTx tx, Guid userId, string app, CancellationToken ct)
    {
        await tx.ExecAsync("insert into fixed_source (id, user_id, kind, title) values ($1, $2, 'app', $3) on conflict do nothing", ct, Ids.New(), userId, app);      // one per person and app (unique index): parallel first calls make one
        return (await tx.QueryAsync("select id from fixed_source where user_id = $1 and kind = 'app' and title = $2", r => r.GetGuid(0), ct, userId, app))[0];
    }

    /// <returns>false when the app already holds <see cref="MaxPerApp"/> other dates.</returns>
    public static async ValueTask<bool> UpsertAsync(SqlTx tx, Guid userId, Guid source, string zone, string reference, string title, DateTimeOffset start, DateTimeOffset end, bool allDay, CancellationToken ct)
    {
        await tx.ExecAsync("select pg_advisory_xact_lock(hashtextextended($1::text, 11))", ct, source.ToString());      // two calls with the same reference follow each other
        var others = (await tx.QueryAsync("select count(*) from entry where user_id = $3 and fixed_source_id = $1 and source_ref <> $2", r => r.GetInt64(0), ct, source, reference, userId))[0];
        if (others >= MaxPerApp) return false;
        await tx.ExecAsync("delete from entry where user_id = $3 and fixed_source_id = $1 and source_ref = $2", ct, source, reference, userId);
        await tx.ExecAsync("""
            insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, pinned, readonly, fixed_source_id, source_ref)
            values ($1, $2, 'fixed', 'other', $3, $4, $5, $6, $7, false, false, true, $8, $9)
            """, ct, Ids.New(), userId, title, start.ToUniversalTime(), end.ToUniversalTime(), allDay, zone, source, reference);
        return true;
    }

    public static async ValueTask<bool> DeleteAsync(SqlTx tx, Guid userId, string app, string reference, CancellationToken ct) =>
        await tx.ExecAsync("delete from entry where user_id = $1 and source_ref = $3 and fixed_source_id in (select id from fixed_source where user_id = $1 and kind = 'app' and title = $2)", ct, userId, app, reference) > 0;
}

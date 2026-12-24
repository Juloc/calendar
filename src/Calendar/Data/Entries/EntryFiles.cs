using Base.Data;
using Npgsql;

namespace Calendar.Entries;

/// <summary>A file an entry shows. <c>MediaType</c> is what the first bytes say (FILE-02).</summary>
public sealed record EntryFile(Guid Id, string Name, long Size, string MediaType);

/// <summary>
/// The rows that say which entry shows which file (ARCHITECTURE 3.13; the bytes are base's). Nothing here reads or writes without the owner (DATA-03): a file id alone opens nothing.
/// </summary>
public static class EntryFiles
{
    /// <summary>At most this many files on one entry.</summary>
    public const int Max = 10;

    /// <summary>The entry that may show files: the person's own ($1, $2), alive, not one of a subscription or a fixed date (those rows are made anew at each read, files on them would be lost).</summary>
    public const string HolderSql = "select g_series from entry where user_id = $1 and id = $2 and deleted_at is null and state <> 'cancelled' and fixed_source_id is null and origin <> 'fixed'";

    // $1 the owner, $2 the entry: its own rows, and for a date of a Google series those of the other dates of it in the same calendar
    private const string Seen = """
        from entry e
        join entry_file f on f.user_id = e.user_id and (f.entry_id = e.id or f.series = e.g_series)
        join entry h on h.id = f.entry_id and h.user_id = e.user_id and (h.id = e.id or h.calendar_id = e.calendar_id)
        join files s on s.id = f.file_id and s.user_id = e.user_id and s.deleted_at is null
        where e.user_id = $1 and e.id = $2 and e.deleted_at is null and e.state <> 'cancelled'
        """;

    public const string ListSql = "select id, name, size, media_type from (select distinct on (f.file_id) f.file_id as id, f.name, f.size, s.media_type, f.position, f.added_at " + Seen + " order by f.file_id, f.position) x order by position, added_at, id";

    public static EntryFile Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetInt64(2), r.GetString(3));

    /// <summary>Takes files off the entry $2 of $1 ($3: their ids); for a date of a Google series off all of it.</summary>
    public const string RemoveSql = """
        delete from entry_file d where d.ctid in (
          select f.ctid from entry e
          join entry_file f on f.user_id = e.user_id and (f.entry_id = e.id or f.series = e.g_series)
          join entry h on h.id = f.entry_id and h.user_id = e.user_id and (h.id = e.id or h.calendar_id = e.calendar_id)
          where e.user_id = $1 and e.id = $2 and f.file_id = any($3))
        """;

    public const string AddSql = "insert into entry_file (user_id, entry_id, file_id, series, name, size, position) values ($1, $2, $3, $4, $5, $6, (select coalesce(max(position), 0) + 1 from entry_file where user_id = $1 and entry_id = $2))";

    private const string Columns = "insert into entry_file (user_id, entry_id, file_id, series, name, size, position) ";

    /// <summary>A date taken out of a series, or the new series of "this and all following" ($2 the old entry, $3 the new): it shows what the series shows.</summary>
    public static async ValueTask CopyAsync(SqlTx tx, Guid userId, Guid from, Guid to, CancellationToken ct) =>
        await tx.ExecAsync(Columns + "select user_id, $3, file_id, null, name, size, position from entry_file where user_id = $1 and entry_id = $2 on conflict do nothing", ct, userId, from, to);

    /// <summary>One date of a series of the app's own calendar was changed at Google and read as an entry of its own.</summary>
    public static Task CopyByEventAsync(NpgsqlDataSource db, Guid userId, Guid calendarId, string seriesEvent, string dateEvent, CancellationToken ct) => db.ExecAsync(Columns + """
        select f.user_id, n.id, f.file_id, null, f.name, f.size, f.position from entry_file f
        join entry s on s.id = f.entry_id and s.user_id = f.user_id
        join entry n on n.user_id = s.user_id and n.calendar_id = s.calendar_id and n.google_event_id = $4
        where f.user_id = $1 and s.calendar_id = $2 and s.google_event_id = $3
        on conflict do nothing
        """, ct, userId, calendarId, seriesEvent, dateEvent);

    /// <summary>"This and all following" of a series of a Google calendar: the new series (Google's id <paramref name="newSeries"/>, its dates are read later) shows what the old one shows.</summary>
    public static Task SplitSeriesAsync(NpgsqlDataSource db, Guid userId, Guid anchor, Guid calendarId, string series, string newSeries, CancellationToken ct) => db.ExecAsync(Columns + """
        select distinct on (f.file_id) f.user_id, $2::uuid, f.file_id, $5::text, f.name, f.size, f.position from entry_file f
        join entry h on h.id = f.entry_id and h.user_id = f.user_id
        where f.user_id = $1 and h.calendar_id = $3 and f.series = $4
        on conflict do nothing
        """, ct, userId, anchor, calendarId, series, newSeries);

    /// <summary>A single event of a Google calendar gets a repeat: its files are the series' from now on.</summary>
    public static Task BecameSeriesAsync(NpgsqlDataSource db, Guid userId, Guid entry, string series, CancellationToken ct) =>
        db.ExecAsync("update entry_file set series = $3 where user_id = $1 and entry_id = $2 and series is null", ct, userId, entry, series);
}

using Base.Data;
using Npgsql;

namespace Calendar.TodoLine;

/// <summary>
/// The copy of To-Do's due items (tables <c>todo_item</c> and <c>todo_cursor</c>). A page reads only the caller's own rows (<see cref="DueSql"/>, DATA-03); the sync worker writes per person and, for what only it may do (a full read replaces every person's
/// rows, an id that is gone leaves every person's), names each person's id in its statements too.
/// </summary>
public sealed class TodoStore(NpgsqlDataSource db)
{
    /// <summary>The person's items of the days $2 up to, not including, $3: by day, the ones with a time after the ones without, then by title. Used in the entries read's batch (<c>ReadEntries</c>) and by <see cref="DueOnAsync"/>.</summary>
    public const string DueSql = "select item_id, title, due_on, due_time from todo_item where user_id = $1 and due_on >= $2 and due_on < $3 order by due_on, due_time nulls first, title, item_id limit 500";

    /// <summary>Whose door the copy comes from (the links are built on it). One row for the app.</summary>
    public const string OriginSql = "select origin from todo_cursor where only_row";

    public static (Guid Id, string Title, DateOnly Day, TimeOnly? Time) ReadDue(NpgsqlDataReader r) =>
        (r.GetGuid(0), r.GetString(1), DateOnly.FromDateTime(r.GetDateTime(2)), r.IsDBNull(3) ? null : TimeOnly.FromTimeSpan(r.GetTimeSpan(3)));

    /// <summary>The person's items on the days from <paramref name="from"/> up to, not including, <paramref name="to"/>, with their links; none when the copy has no origin.</summary>
    public async Task<List<TodoDue>> DueOnAsync(Guid userId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var origin = await db.ScalarAsync<string>(OriginSql, ct);
        if (origin is null) return [];
        return [.. (await db.QueryAsync(DueSql, ReadDue, ct, userId, from, to)).Select(d => new TodoDue(d.Id, d.Title, d.Day, d.Time, TodoRules.Href(origin, d.Id)))];
    }

    public async Task<(string Origin, string Cursor)?> CursorAsync(CancellationToken ct) =>
        (await db.QueryAsync("select origin, cursor from todo_cursor where only_row", r => (r.GetString(0), r.GetString(1)), ct)) is [var one] ? one : null;

    /// <summary>The local people of these hub subjects (a person who does not sign in through the hub has none).</summary>
    public async Task<Dictionary<string, Guid>> PeopleAsync(IEnumerable<string> subs, CancellationToken ct)
    {
        var list = subs.Distinct().ToArray();
        var rows = await db.QueryAsync("select hub_sub, id from users where hub_sub = any($1)", r => (r.GetString(0), r.GetGuid(1)), ct, (object)list);
        return rows.ToDictionary(x => x.Item1, x => x.Item2);
    }

    /// <summary>
    /// Writes one read in one transaction. A full read replaces everything (every person's rows go first, then the open items come in). A read since a cursor first drops what the answer names (so a done item, a changed occurrence or an item that
    /// lost its day goes) and the ids that are gone, then upserts the open ones. The cursor and the origin are kept in the same step.
    /// </summary>
    public Task ApplyAsync(string origin, TodoBatch batch, IReadOnlyDictionary<string, Guid> people, CancellationToken ct) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            var holders = await HoldersAsync(conn, tx, ct);
            if (batch.Full) foreach (var user in holders) await conn.ExecAsync(tx, "delete from todo_item where user_id = $1", ct, user);
            else
            {
                var gone = batch.Gone.ToArray();
                if (gone.Length > 0) foreach (var user in holders) await conn.ExecAsync(tx, "delete from todo_item where user_id = $1 and item_id = any($2)", ct, user, gone);
                foreach (var group in batch.Touched.Where(t => people.ContainsKey(t.Sub)).GroupBy(t => people[t.Sub]))
                    await conn.ExecAsync(tx, "delete from todo_item where user_id = $1 and item_id = any($2)", ct, group.Key, group.Select(t => t.Id).Distinct().ToArray());
            }
            foreach (var group in batch.Open.Where(i => people.ContainsKey(i.Sub)).GroupBy(i => people[i.Sub]))
            {
                var rows = group.ToArray();
                await conn.ExecAsync(tx, """
                    insert into todo_item (user_id, item_id, occurrence, title, due_on, due_time, version)
                    select $1, a, b, c, d, e, f from unnest($2::uuid[], $3::text[], $4::text[], $5::date[], $6::time[], $7::int[]) as t (a, b, c, d, e, f)
                    on conflict (user_id, item_id, occurrence) do update set title = excluded.title, due_on = excluded.due_on, due_time = excluded.due_time, version = excluded.version, synced_at = now()
                    """, ct, group.Key, rows.Select(i => i.Id).ToArray(), rows.Select(i => i.Occurrence).ToArray(), rows.Select(i => i.Title).ToArray(),
                    rows.Select(i => i.DueOn).ToArray(), rows.Select(i => i.DueTime).ToArray(), rows.Select(i => i.Version).ToArray());
            }
            await conn.ExecAsync(tx, "insert into todo_cursor (only_row, origin, cursor) values (true, $1, $2) on conflict (only_row) do update set origin = $1, cursor = $2, synced_at = now()", ct, origin, batch.Cursor);
        }, ct);

    private static async Task<List<Guid>> HoldersAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        var list = new List<Guid>();
        await using var cmd = conn.Cmd(tx, "select distinct user_id from todo_item");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(r.GetGuid(0));
        return list;
    }

    /// <summary>Takes the copy away (the connection has gone or has lost its right): the rows and the cursor.</summary>
    public Task ClearAsync(CancellationToken ct) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            foreach (var user in await HoldersAsync(conn, tx, ct)) await conn.ExecAsync(tx, "delete from todo_item where user_id = $1", ct, user);
            await conn.ExecAsync(tx, "delete from todo_cursor where only_row", ct);
        }, ct);
}

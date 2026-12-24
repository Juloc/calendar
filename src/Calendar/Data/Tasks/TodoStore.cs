using Base.Data;
using Npgsql;

namespace Calendar.TodoLine;

/// <summary>An item the planner lays: open in To-Do, not ticked here, with the minutes its done blocks cover and how often a block of it was skipped.</summary>
public sealed record Plannable(Guid Id, string Occurrence, string Title, int Minutes, int MinPart, bool Splittable, DateOnly? DueOn, DateOnly? NotBefore, int Priority, int DoneMinutes, int Skips);

/// <summary>What a read changed: the people whose items are different, and the items (still open) whose days were moved.</summary>
public sealed record TodoApplied(IReadOnlyCollection<Guid> Changed, IReadOnlyCollection<(Guid User, Guid Item, string Occurrence)> Moved);

/// <summary>
/// The copy of To-Do's open items (tables <c>todo_item</c> and <c>todo_cursor</c>), what was ticked here (<c>todo_tick</c>) and what was told about slots (<c>todo_slot</c>). A page reads only the caller's own rows (DATA-03); the sync
/// worker writes per person and, for what only it may do (a full read replaces every person's rows, an id that is gone leaves every person's), names each person's id in its statements too.
/// </summary>
public sealed class TodoStore(NpgsqlDataSource db)
{
    public const int DefaultMinutes = 30;

    /// <summary>The person's items of the days $2 up to, not including, $3, the ones ticked here too: by day, the ones with a time after the ones without, then by title. Used in the entries read's batch (<c>ReadEntries</c>).</summary>
    public const string DueSql = """
        select item_id, title, due_on, due_time, occurrence, false from todo_item t where user_id = $1 and due_on >= $2 and due_on < $3
          and not exists (select 1 from todo_tick k where k.user_id = t.user_id and k.item_id = t.item_id and k.occurrence = t.occurrence)
        union all select item_id, title, due_on, due_time, occurrence, true from todo_tick where user_id = $1 and due_on >= $2 and due_on < $3
        order by due_on, due_time nulls first, title, item_id limit 500
        """;

    /// <summary>Whose door the copy comes from (the links are built on it). One row for the app.</summary>
    public const string OriginSql = "select origin from todo_cursor where only_row";

    /// <summary>The titles of the person's items ($1), for what did not fit.</summary>
    public const string TitlesSql = "select item_id, title from todo_item where user_id = $1";

    public static (Guid Id, string Title, DateOnly Day, TimeOnly? Time, string Occurrence, bool Done) ReadDue(NpgsqlDataReader r) =>
        (r.GetGuid(0), r.GetString(1), DateOnly.FromDateTime(r.GetDateTime(2)), r.IsDBNull(3) ? null : TimeOnly.FromTimeSpan(r.GetTimeSpan(3)), r.GetString(4), r.GetBoolean(5));

    public static (Guid Id, string Title) ReadTitle(NpgsqlDataReader r) => (r.GetGuid(0), r.GetString(1));

    /// <summary>What the planner lays of To-Do for this person.</summary>
    public Task<List<Plannable>> PlannableAsync(Guid userId, CancellationToken ct) =>
        db.QueryAsync("""
            select t.item_id, t.occurrence, t.title, t.minutes, t.min_part, t.splittable, t.due_on, t.not_before, t.priority::int,
              coalesce((select sum(extract(epoch from e.ends_at - e.starts_at) / 60) from entry e where e.user_id = t.user_id and e.todo_item_id = t.item_id and e.todo_occurrence = t.occurrence and e.state = 'done' and e.deleted_at is null), 0)::int,
              (select count(*) from entry e where e.user_id = t.user_id and e.todo_item_id = t.item_id and e.todo_occurrence = t.occurrence and e.state = 'skipped' and e.deleted_at is null)::int
            from todo_item t where t.user_id = $1 and not exists (select 1 from todo_tick k where k.user_id = t.user_id and k.item_id = t.item_id and k.occurrence = t.occurrence)
            order by t.item_id
            """, r =>
        {
            var minutes = Math.Max(5, r.IsDBNull(3) ? DefaultMinutes : r.GetInt32(3));
            return new Plannable(r.GetGuid(0), r.GetString(1), r.GetString(2), minutes, Math.Min(minutes, Math.Max(5, r.IsDBNull(4) ? DefaultMinutes : r.GetInt32(4))), r.GetBoolean(5),
                r.IsDBNull(6) ? null : r.GetFieldValue<DateOnly>(6), r.IsDBNull(7) ? null : r.GetFieldValue<DateOnly>(7), r.GetInt32(8), r.GetInt32(9), r.GetInt32(10));
        }, ct, userId);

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
    /// Writes one read in one transaction. A full read replaces everything (every person's rows go first, then the open items come in). A read since a cursor first drops what the answer names (so a done item or a changed occurrence goes)
    /// and the ids that are gone, then writes the open ones. The cursor and the origin are kept in the same step.
    /// </summary>
    public async Task<TodoApplied> ApplyAsync(string origin, TodoBatch batch, IReadOnlyDictionary<string, Guid> people, CancellationToken ct)
    {
        TodoApplied applied = new([], []);
        await db.InTransactionAsync(async (conn, tx) =>
        {
            var before = await SnapshotAsync(conn, tx, ct);
            var holders = before.Keys.Select(k => k.User).Distinct().ToList();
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
                    insert into todo_item (user_id, item_id, occurrence, title, due_on, due_time, version, minutes, min_part, splittable, not_before, priority)
                    select $1, a, b, c, d, e, f, g, h, i, j, k from unnest($2::uuid[], $3::text[], $4::text[], $5::date[], $6::time[], $7::int[], $8::int[], $9::int[], $10::boolean[], $11::date[], $12::int[]) as t (a, b, c, d, e, f, g, h, i, j, k)
                    on conflict (user_id, item_id, occurrence) do update set title = excluded.title, due_on = excluded.due_on, due_time = excluded.due_time, version = excluded.version, minutes = excluded.minutes,
                      min_part = excluded.min_part, splittable = excluded.splittable, not_before = excluded.not_before, priority = excluded.priority, synced_at = now()
                    """, ct, group.Key, rows.Select(i => i.Id).ToArray(), rows.Select(i => i.Occurrence).ToArray(), rows.Select(i => i.Title).ToArray(),
                    rows.Select(i => i.DueOn).ToArray(), rows.Select(i => i.DueTime).ToArray(), rows.Select(i => i.Version).ToArray(), rows.Select(i => i.Minutes).ToArray(), rows.Select(i => i.MinPart).ToArray(),
                    rows.Select(i => i.Splittable).ToArray(), rows.Select(i => i.NotBefore).ToArray(), rows.Select(i => i.Priority).ToArray());
            }
            await conn.ExecAsync(tx, "insert into todo_cursor (only_row, origin, cursor) values (true, $1, $2) on conflict (only_row) do update set origin = $1, cursor = $2, synced_at = now()", ct, origin, batch.Cursor);

            var after = await SnapshotAsync(conn, tx, ct);
            var changed = before.Where(b => !after.TryGetValue(b.Key, out var a) || a != b.Value).Select(b => b.Key.User).Concat(after.Keys.Where(k => !before.ContainsKey(k)).Select(k => k.User)).ToHashSet();
            var moved = before.Where(b => after.TryGetValue(b.Key, out var a) && a.Days != b.Value.Days).Select(b => b.Key).ToList();
            // To-Do drops a slot when the day is moved: what was told of it is told again
            foreach (var m in moved) await conn.ExecAsync(tx, "delete from todo_slot where user_id = $1 and item_id = $2 and occurrence = $3", ct, m.User, m.Item, m.Occurrence);
            applied = new(changed, moved);
        }, ct);
        return applied;
    }

    private static async Task<Dictionary<(Guid User, Guid Item, string Occurrence), (string Days, string Other)>> SnapshotAsync(NpgsqlConnection conn, NpgsqlTransaction tx, CancellationToken ct)
    {
        var map = new Dictionary<(Guid, Guid, string), (string, string)>();
        await using var cmd = conn.Cmd(tx, "select user_id, item_id, occurrence, concat_ws('|', due_on, not_before), concat_ws('|', title, minutes, min_part, splittable, priority) from todo_item");
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) map[(r.GetGuid(0), r.GetGuid(1), r.GetString(2))] = (r.GetString(3), r.GetString(4));
        return map;
    }

    /// <summary>Takes the copy away (the connection has gone or has lost its right): the rows, the cursor, the ticks and what was told. Answers whose items went.</summary>
    public async Task<List<Guid>> ClearAsync(CancellationToken ct)
    {
        List<Guid> users = [];
        await db.InTransactionAsync(async (conn, tx) =>
        {
            users = (await SnapshotAsync(conn, tx, ct)).Keys.Select(k => k.User).Distinct().ToList();
            await conn.ExecAsync(tx, "delete from todo_item", ct);
            await conn.ExecAsync(tx, "delete from todo_tick", ct);
            await conn.ExecAsync(tx, "delete from todo_slot", ct);
            await conn.ExecAsync(tx, "delete from todo_cursor where only_row", ct);
        }, ct);
        return users;
    }
}

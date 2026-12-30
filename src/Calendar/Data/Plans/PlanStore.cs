using System.Text.Json;
using Base.Core;
using Base.Data;
using Calendar.Entries;
using Calendar.Planner;
using Npgsql;

namespace Calendar.Plans;

public sealed record ExistingRow(Guid EntryId, string Key, Guid RoutineId, DateTimeOffset Start, DateTimeOffset End, string State, bool Pinned, Guid? CalendarId, string Title);
public sealed record ChangeRow(long Id, Guid EntryId, string Action, JsonElement? Before, JsonElement? After, string Reason, bool Undone);
public sealed record RunRow(Guid Id, string By, JsonElement Summary, DateTimeOffset CreatedAt, DateTimeOffset? UndoneAt);
public sealed record StateRow(JsonElement Unplaced, DateTimeOffset? PlannedAt, DateTimeOffset? DirtyAt)
{
    /// <summary>A re-plan is really pending: something changed after the last plan was made (a change that came before it is part of it). The notice on the Plan page asks this, not only whether the mark is set.</summary>
    public bool Pending => PlanPending.Is(DirtyAt, PlannedAt);
}

/// <summary>The pure rule of the notice "something changed, a new plan follows".</summary>
public static class PlanPending
{
    public static bool Is(DateTimeOffset? dirtyAt, DateTimeOffset? plannedAt) => dirtyAt is { } d && (plannedAt is not { } p || d > p);
}

/// <summary>What the planning needs from the database and what it leaves there: the blocks that exist, the dates in the way, the runs and their changes. Every statement names the owner (DATA-03).</summary>
public sealed class PlanStore(NpgsqlDataSource db, TimeProvider clock)
{
    public static readonly TimeSpan Debounce = TimeSpan.FromSeconds(60);

    // ---------- input of a run ----------

    /// <summary><paramref name="standsFrom"/>: also a routine block the person placed that lies earlier but stands for this day or a later one (<see cref="DayPlanner.StandsFor"/>).</summary>
    public Task<List<ExistingRow>> ExistingAsync(Guid userId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default, DateOnly? standsFrom = null) =>
        db.QueryAsync("""
            select id, plan_key, coalesce(routine_id, todo_item_id, task_id), starts_at, ends_at, state, pinned, calendar_id, title from entry
            where user_id = $1 and origin in ('routine', 'task') and coalesce(routine_id, todo_item_id, task_id) is not null and plan_key is not null and starts_at < $3 and (ends_at > $2 or (origin = 'routine' and pinned and split_part(plan_key, '|', 2) >= $4)) and (deleted_at is null or state = 'cancelled')
            """, r => new ExistingRow(r.GetGuid(0), r.GetString(1), r.GetGuid(2), r.Time(3), r.Time(4), r.GetString(5), r.GetBoolean(6), r.IsDBNull(7) ? null : r.GetGuid(7), r.GetString(8)), ct, userId, from, to, standsFrom?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "9999");

    /// <summary>Blocks whose routine or former own task is gone (the foreign key was set to null): they have no owner and are swept away by the next run (owner id: empty).</summary>
    public Task<List<ExistingRow>> OrphansAsync(Guid userId, DateTimeOffset from, CancellationToken ct = default) =>
        db.QueryAsync("""
            select id, plan_key, starts_at, ends_at, state, pinned, calendar_id, title from entry
            where user_id = $1 and origin in ('routine', 'task') and routine_id is null and task_id is null and todo_item_id is null and plan_key is not null and deleted_at is null and starts_at >= $2
            """, r => new ExistingRow(r.GetGuid(0), r.GetString(1), Guid.Empty, r.Time(2), r.Time(3), r.GetString(4), r.GetBoolean(5), r.IsDBNull(6) ? null : r.GetGuid(6), r.GetString(7)), ct, userId, from);

    /// <summary>The people the morning run is for: active, with an active routine or an open To-Do item.</summary>
    public Task<List<Guid>> MorningUsersAsync(CancellationToken ct = default) =>
        db.QueryAsync("select u.id from users u where u.state = 'active' and u.hub_ended_at is null and (exists (select 1 from routine r where r.user_id = u.id and r.active and r.deleted_at is null) or exists (select 1 from todo_item t where t.user_id = u.id))", r => r.GetGuid(0), ct);

    /// <summary>Runs and their changes, and the journal's rows, older than ninety days go (the entries stay).</summary>
    public async Task PurgeOldRunsAsync(CancellationToken ct = default)
    {
        await db.ExecAsync("delete from plan_run where created_at < now() - interval '90 days'", ct);
        await db.ExecAsync(EntryJournal.PurgeSql, ct);          // the journal of the person's and the AI's changes is kept as long
    }

    /// <summary>The dates of the person that block time ($1 person, $2 from, $3 to, $4 through the AI's eyes): busy, with a time of day, not made by the planner. Read with <see cref="ReadBusy"/>, spread with <see cref="Expand"/>.</summary>
    public static readonly string BusySql = $"""
        select e.starts_at, e.ends_at, e.kind, e.all_day, e.recur, e.exdates, e.zone, e.title from entry e left join google_calendar g on g.id = e.calendar_id
        where e.user_id = $1 and e.origin not in ('routine', 'task') and e.busy and not e.all_day and e.deleted_at is null and e.state in ('planned', 'done') and e.starts_at < $3 and (e.ends_at > $2 or e.recur is not null)
          and (not $4 or {Calendar.Google.GoogleStore.AiLoose} or {Calendar.Google.GoogleStore.AiAny})
        """;

    public sealed record BusyRow(DateTimeOffset Start, DateTimeOffset End, string Kind, string? Recur, DateOnly[] Exdates, string Zone, string? Title);

    public static BusyRow ReadBusy(NpgsqlDataReader r) => new(r.Time(0), r.Time(1), r.GetString(2) == "appointment" ? "appointment" : "event", r.TextOrNull(4), r.GetFieldValue<DateOnly[]>(5), r.GetString(6), r.TextOrNull(7));

    /// <summary>The times a row blocks: a repeat blocks time on every one of its days.</summary>
    public static IEnumerable<(BusySpan Span, string? Title)> Expand(BusyRow e, DateTimeOffset from, DateTimeOffset to) =>
        e.Recur is null
            ? [(new BusySpan(e.Start, e.End, e.Kind), e.Title)]
            : Calendar.Entries.Recurrence.Expand(e.Start, e.End, false, e.Zone, e.Recur, e.Exdates, from, to).Select(o => (new BusySpan(o.Start, o.End, e.Kind), e.Title));

    /// <summary>The person's own dates in the range that block time: busy, with a time of day, not made by the planner (those are the "existing" blocks). With <paramref name="aiEyes"/> a calendar the AI may see nothing of does not count.</summary>
    public async Task<List<BusySpan>> BusyAsync(Guid userId, DateTimeOffset from, DateTimeOffset to, CancellationToken ct = default, bool aiEyes = false) =>
        [.. (await db.QueryAsync(BusySql, ReadBusy, ct, userId, from, to, aiEyes)).SelectMany(r => Expand(r, from, to)).Select(x => x.Span)];

    // ---------- applying a run ----------

    public sealed record Created(Guid EntryId, string Key, Guid RoutineId, string Title, string Kind, DateTimeOffset Start, DateTimeOffset End, string Reason, string Origin = "routine")
    {
        /// <summary>For a To-Do block (origin task, <see cref="RoutineId"/> is the item): the occurrence.</summary>
        public string? Occurrence { get; init; }
    }
    public sealed record Moved(ExistingRow Old, DateTimeOffset Start, DateTimeOffset End, string Reason);
    /// <summary><c>Force</c>: also a block the person placed (its To-Do item is closed).</summary>
    public sealed record Removed(ExistingRow Old, string Reason, bool Force = false);
    public sealed record Renamed(ExistingRow Old, string Title);

    /// <summary>Writes a run: the entries, the queue of writes to Google, the run and every change, and what did not fit, in one transaction (DATA-01).</summary>
    public Task<Guid?> ApplyAsync(Guid userId, string by, string zone, Guid? ownCalendar, IReadOnlyList<Created> created, IReadOnlyList<Moved> moved, IReadOnlyList<Removed> removed,
        JsonElement? unplaced, DateTimeOffset startedAt, CancellationToken ct = default, IReadOnlyList<Renamed>? renamed = null) =>
        db.InTransactionAsync<Guid?>(async (conn, tx) =>
        {
            Guid? runId = null; var applied = 0;
            await LockAsync(conn, tx, userId, ct);          // one run or change of this person at a time: a run cannot undo what the person does in between
            renamed ??= [];
            if (created.Count + moved.Count + removed.Count + renamed.Count > 0)
            {
                runId = Ids.New();
                var summary = JsonSerializer.Serialize(new { created = created.Count, moved = moved.Count, removed = removed.Count, renamed = renamed.Count }, JsonSerializerOptions.Web);
                await conn.ExecAsync(tx, "insert into plan_run (id, user_id, by, summary) values ($1, $2, $3, $4::jsonb)", ct, runId, userId, by, summary);
                foreach (var c in created)
                {
                    // what it is made for must still be there: a routine deleted or switched off, a task deleted or done meanwhile, makes no block (and no failing insert)
                    if (c.RoutineId is { } owner)
                    {
                        await using var alive = conn.Cmd(tx, c.Origin == "task"
                            ? "select exists (select 1 from todo_item where user_id = $1 and item_id = $2)"
                            : "select exists (select 1 from routine where user_id = $1 and id = $2 and active and deleted_at is null)", userId, owner);
                        if (!(bool)(await alive.ExecuteScalarAsync(ct))!) continue;
                    }
                    // a name that is taken already (by a block that is still active) is not made twice
                    if (await conn.ExecAsync(tx, """
                        insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, zone, busy, pinned, readonly, routine_id, todo_item_id, plan_key, plan_run_id, todo_occurrence)
                        values ($1, $2, $3, $12, $4, $5, $6, $7, $8, true, false, false, $9, $13, $10, $11, $14)
                        on conflict (user_id, plan_key) where plan_key is not null and deleted_at is null do nothing
                        """, ct, c.EntryId, userId, ownCalendar, c.Kind, c.Title, c.Start, c.End, zone, c.Origin == "routine" ? c.RoutineId : null, c.Key, runId, c.Origin, c.Origin == "task" ? c.RoutineId : null, c.Occurrence) == 0) continue;
                    applied++;
                    if (ownCalendar is not null) await EntryStore.EnqueueAsync(conn, tx, c.EntryId, userId, "insert", ct);
                    await Change(conn, tx, runId.Value, userId, c.EntryId, "create", null, Json(c.Title, c.Start, c.End, "planned"), c.Reason, ct);
                }
                foreach (var m in moved)
                {
                    // only if the block is still as the planner saw it (the person may have moved, finished or deleted it meanwhile)
                    if (await conn.ExecAsync(tx, "update entry set starts_at = $3, ends_at = $4, plan_run_id = $5, updated_at = now() where user_id = $1 and id = $2 and state = 'planned' and not pinned and deleted_at is null and starts_at = $6 and ends_at = $7", ct, userId, m.Old.EntryId, m.Start, m.End, runId, m.Old.Start, m.Old.End) == 0) continue;
                    applied++;
                    if (m.Old.CalendarId is not null) await EntryStore.EnqueueAsync(conn, tx, m.Old.EntryId, userId, "update", ct);
                    await Change(conn, tx, runId.Value, userId, m.Old.EntryId, "move", Json(m.Old.Title, m.Old.Start, m.Old.End, "planned"), Json(m.Old.Title, m.Start, m.End, "planned"), m.Reason, ct);
                }
                foreach (var n in renamed)
                {
                    // a changed title of the routine or task reaches its block: only if the block still has the title the planner saw and is not decided by the person
                    if (await conn.ExecAsync(tx, "update entry set title = $3, plan_run_id = $4, updated_at = now() where user_id = $1 and id = $2 and state = 'planned' and not pinned and deleted_at is null and title = $5", ct, userId, n.Old.EntryId, n.Title, runId, n.Old.Title) == 0) continue;
                    applied++;
                    if (n.Old.CalendarId is not null) await EntryStore.EnqueueAsync(conn, tx, n.Old.EntryId, userId, "update", ct);
                    await Change(conn, tx, runId.Value, userId, n.Old.EntryId, "rename", Json(n.Old.Title, n.Old.Start, n.Old.End, "planned"), Json(n.Title, n.Old.Start, n.Old.End, "planned"), "renamed", ct);
                }
                foreach (var r in removed)
                {
                    if (await conn.ExecAsync(tx, "update entry set deleted_at = now(), plan_run_id = $3, updated_at = now() where user_id = $1 and id = $2 and state = 'planned' and (not pinned or $5) and deleted_at is null and starts_at = $4", ct, userId, r.Old.EntryId, runId, r.Old.Start, r.Force) == 0) continue;
                    applied++;
                    if (r.Old.CalendarId is not null) await EntryStore.EnqueueAsync(conn, tx, r.Old.EntryId, userId, "delete", ct);
                    await Change(conn, tx, runId.Value, userId, r.Old.EntryId, "remove", Json(r.Old.Title, r.Old.Start, r.Old.End, "planned"), null, r.Reason, ct);
                }
            }
            if (runId is { } rid && applied == 0) { await conn.ExecAsync(tx, "delete from plan_run where id = $1 and user_id = $2", ct, rid, userId); runId = null; }      // everything was skipped: no run
            if (unplaced is { } u)          // a run of the planner says what did not fit; the removal of a routine's blocks does not
                await conn.ExecAsync(tx, """
                    insert into plan_state (user_id, unplaced, planned_at) values ($1, $2::jsonb, now())
                    on conflict (user_id) do update set unplaced = $2::jsonb, planned_at = now(), dirty_at = case when plan_state.dirty_at <= $3 then null else plan_state.dirty_at end
                    """, ct, userId, u.GetRawText(), startedAt);
            return runId;
        }, ct);

    private static string Json(string title, DateTimeOffset start, DateTimeOffset end, string state) => JsonSerializer.Serialize(new { title, start, end, state }, JsonSerializerOptions.Web);

    private static Task Change(NpgsqlConnection conn, NpgsqlTransaction tx, Guid run, Guid user, Guid entry, string action, string? before, string? after, string reason, CancellationToken ct) =>
        conn.ExecAsync(tx, "insert into plan_change (run_id, user_id, entry_id, action, before_json, after_json, reason) values ($1, $2, $3, $4, $5::jsonb, $6::jsonb, $7)", ct, run, user, entry, action, before, after, reason);

    // ---------- the state and the runs ----------

    public const string MarkDirtySql = "insert into plan_state (user_id, dirty_at) values ($1, now()) on conflict (user_id) do update set dirty_at = now()";
    public const string StateSql = "select unplaced::text, planned_at, dirty_at from plan_state where user_id = $1";
    public const string RunsSql = "select id, by, summary::text, created_at, undone_at from plan_run where user_id = $1 order by created_at desc, id desc limit $2";
    public const string RunSql = "select id, by, summary::text, created_at, undone_at from plan_run where user_id = $1 and id = $2";
    public const string ChangesSql = "select id, entry_id, action, before_json::text, after_json::text, reason, undone from plan_change where user_id = $1 and run_id = $2 order by id";

    public static StateRow ReadState(NpgsqlDataReader r) => new(JsonDocument.Parse(r.GetString(0)).RootElement.Clone(), r.IsDBNull(1) ? null : r.Time(1), r.IsDBNull(2) ? null : r.Time(2));
    public static RunRow ReadRun(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), JsonDocument.Parse(r.GetString(2)).RootElement.Clone(), r.Time(3), r.IsDBNull(4) ? null : r.Time(4));
    public static ChangeRow ReadChange(NpgsqlDataReader r) => new(r.GetInt64(0), r.GetGuid(1), r.GetString(2), r.IsDBNull(3) ? null : JsonDocument.Parse(r.GetString(3)).RootElement.Clone(), r.IsDBNull(4) ? null : JsonDocument.Parse(r.GetString(4)).RootElement.Clone(), r.GetString(5), r.GetBoolean(6));

    public Task MarkDirtyAsync(Guid userId, CancellationToken ct = default) =>
        db.ExecAsync(MarkDirtySql, ct, userId);

    /// <summary>A change waits for its run (the plan is dirty): the morning run leaves it to the run of that change, so each run is labelled by what started it.</summary>
    public async Task<bool> IsDirtyAsync(Guid userId, CancellationToken ct = default) =>
        await db.ScalarAsync<bool?>("select dirty_at is not null from plan_state where user_id = $1", ct, userId) == true;

    public Task<List<Guid>> DueUsersAsync(CancellationToken ct = default) =>
        db.QueryAsync("select s.user_id from plan_state s join users u on u.id = s.user_id where s.dirty_at is not null and s.dirty_at <= $1 and u.state = 'active' and u.hub_ended_at is null order by s.dirty_at limit 10", r => r.GetGuid(0), ct, clock.GetUtcNow() - Debounce);

    /// <summary>The column is a <c>date</c>: Npgsql gives a DateOnly (reading it as DateTime threw every round).</summary>
    public async Task<DateOnly?> LastMorningAsync(Guid userId, CancellationToken ct = default) =>
        await db.ScalarAsync<DateOnly?>("select last_morning_on from plan_state where user_id = $1", ct, userId);

    public Task SetMorningAsync(Guid userId, DateOnly day, CancellationToken ct = default) =>
        db.ExecAsync("insert into plan_state (user_id, last_morning_on) values ($1, $2) on conflict (user_id) do update set last_morning_on = $2", ct, userId, day);

    public Task<StateRow?> StateAsync(Guid userId, CancellationToken ct = default) => db.FirstAsync(StateSql, ReadState, ct, userId);

    public Task<List<RunRow>> RunsAsync(Guid userId, int limit, CancellationToken ct = default) => db.QueryAsync(RunsSql, ReadRun, ct, userId, limit);

    public Task<RunRow?> RunAsync(Guid userId, Guid id, CancellationToken ct = default) => db.FirstAsync(RunSql, ReadRun, ct, userId, id);

    public Task<List<ChangeRow>> ChangesAsync(Guid userId, Guid runId, CancellationToken ct = default) => db.QueryAsync(ChangesSql, ReadChange, ct, userId, runId);

    // ---------- taking a run back ----------

    /// <summary>
    /// Puts back what a run changed, newest first, in one transaction. A change is taken back only if the entry is still as the run left it; anything the person
    /// edited since is left alone. What the person takes back is their decision: moved or restored blocks are pinned, and a block that is taken back is "cancelled",
    /// so the planner does not lay it again that day.
    /// </summary>
    public Task<(int Undone, int Kept)?> UndoAsync(Author by, Guid runId, CancellationToken ct = default, bool pin = true) =>
        db.InTransactionAsync<(int, int)?>(async (conn, tx) =>
        {
            var userId = by.UserId;
            await using var sql = SqlTx.Over(conn, tx);
            await LockAsync(conn, tx, userId, ct);
            // a run is taken back once: the first to mark it wins, a second one (or a double click) gets nothing
            if (await conn.ExecAsync(tx, "update plan_run set undone_at = now() where user_id = $1 and id = $2 and undone_at is null", ct, userId, runId) == 0) return null;
            int undone = 0, kept = 0;
            var changes = new List<PlanUndo>();
            await using (var cmd = conn.Cmd(tx, "select id, entry_id, action, before_json::text, after_json::text from plan_change where user_id = $1 and run_id = $2 and not undone order by id desc", userId, runId))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) changes.Add(PlanUndo.Read(r));
            foreach (var c in changes)
                if (await TakeBackAsync(sql, by, c, ct, pin)) undone++; else kept++;
            return (undone, kept);
        }, ct);

    /// <summary>A change of a run as taking it back needs it.</summary>
    public sealed record PlanUndo(long Id, Guid Entry, string Action, JsonElement? Before, JsonElement? After)
    {
        public static PlanUndo Read(NpgsqlDataReader r) => new(r.GetInt64(0), r.GetGuid(1), r.GetString(2),
            r.IsDBNull(3) ? null : JsonDocument.Parse(r.GetString(3)).RootElement.Clone(), r.IsDBNull(4) ? null : JsonDocument.Parse(r.GetString(4)).RootElement.Clone());
    }

    /// <summary>
    /// Takes one change of a run back, only while the entry is still as the run left it, marks it (<c>undone</c>) and journals what the taking back did. False when the entry was changed since: nothing is touched. The caller holds the person's lock.
    /// </summary>
    public static async ValueTask<bool> TakeBackAsync(SqlTx tx, Author by, PlanUndo c, CancellationToken ct, bool pin = true)
    {
        var userId = by.UserId;
        var before = await EntryWrites.LockedAsync(tx, userId, c.Entry, ct);
        static DateTimeOffset At(JsonElement? j, string name) => j!.Value.GetProperty(name).GetDateTimeOffset().ToUniversalTime();
        var done = false;
        string? op = null;
        switch (c.Action)
        {
            case "create":
                done = await tx.ExecAsync("update entry set state = 'cancelled', deleted_at = now(), updated_at = now() where user_id = $1 and id = $2 and state = 'planned' and not pinned and deleted_at is null and starts_at = $3 and ends_at = $4", ct,
                    userId, c.Entry, At(c.After, "start"), At(c.After, "end")) == 1;
                op = "delete";
                break;
            case "move":
                done = await tx.ExecAsync("update entry set starts_at = $5, ends_at = $6, pinned = true, updated_at = now() where user_id = $1 and id = $2 and state = 'planned' and not pinned and deleted_at is null and starts_at = $3 and ends_at = $4", ct,
                    userId, c.Entry, At(c.After, "start"), At(c.After, "end"), At(c.Before, "start"), At(c.Before, "end")) == 1;
                op = "update";
                break;
            case "rename":
                done = await tx.ExecAsync("update entry set title = $3, updated_at = now() where user_id = $1 and id = $2 and state = 'planned' and not pinned and deleted_at is null and title = $4", ct,
                    userId, c.Entry, c.Before!.Value.GetProperty("title").GetString(), c.After!.Value.GetProperty("title").GetString()) == 1;
                op = "update";
                break;
            case "remove":
                // not when a later run has made the same name again (then the block is already there: this change counts as kept)
                done = await tx.ExecAsync("update entry set deleted_at = null, pinned = pinned or $3, updated_at = now() where user_id = $1 and id = $2 and state = 'planned' and deleted_at is not null and not exists (select 1 from routine x where x.user_id = entry.user_id and x.id = entry.routine_id and x.deleted_at is not null) and (origin not in ('routine', 'task') or routine_id is not null or todo_item_id is not null) and (todo_item_id is null or exists (select 1 from todo_item t where t.user_id = entry.user_id and t.item_id = entry.todo_item_id and t.occurrence = entry.todo_occurrence)) and not exists (select 1 from entry e2 where e2.user_id = entry.user_id and e2.plan_key = entry.plan_key and e2.deleted_at is null and e2.id <> entry.id)", ct, userId, c.Entry, pin) == 1;
                break;
        }
        await tx.ExecAsync("update plan_change set undone = $3 where user_id = $1 and id = $2", ct, userId, c.Id, done);
        if (!done) return false;
        var after = (await EntryWrites.FirstAsync(tx, userId, c.Entry, ct))!;
        if (after.CalendarId is not null)
        {
            if (op is not null) await EntryWrites.EnqueueAsync(tx, c.Entry, userId, op, ct);
            else await EntryWrites.RequeueRestoredAsync(tx, userId, c.Entry, ct);          // the delete may not have left yet: then it is withdrawn; otherwise the event is made again
        }
        var action = c.Action switch { "create" => EntryJournal.Delete, "remove" => EntryJournal.Restore, _ => EntryJournal.Change };
        await EntryJournal.WriteAsync(tx, by, action, c.Entry, before, after, ct);
        return true;
    }

    /// <summary>One run or change of a person at a time (released with the transaction).</summary>
    internal static async Task LockAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid userId, CancellationToken ct)
    {
        await using var cmd = conn.Cmd(tx, "select pg_advisory_xact_lock(hashtextextended($1::text, 7))", userId.ToString());
        await cmd.ExecuteNonQueryAsync(ct);
    }
}

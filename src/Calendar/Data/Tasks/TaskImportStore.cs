using Base.Core;
using Base.Data;
using Calendar.Google;
using Npgsql;

namespace Calendar.Tasks;

public sealed record ImportRow(Guid Id, string ListTitle, string Title, string Note, DateOnly? DueOn, bool Completed, string State, Guid? TaskId, string? PAreaName, int? PMinutes, DateOnly? PDueOn, int? PPriority, string? PMadeBy, string? PReason);

/// <summary>The one-time read-in of Google Tasks (read only) and what the person does with it. Every statement names the owner (DATA-03).</summary>
public sealed class TaskImportStore(NpgsqlDataSource db)
{
    public const int MaxPerImport = 500;
    private const string Cols = "i.id, i.list_title, i.title, i.note, i.due_on, i.completed, i.state, i.task_id, p.area_name, p.minutes, p.due_on, p.priority, p.made_by, p.reason";
    private const string From = "from task_import i left join task_proposal p on p.import_id = i.id";

    // The statements, for the services (c.Sql or c.Tx) and for the methods below. Every one names the owner (DATA-03).
    public const string CountsSql = "select state, count(*) from task_import where user_id = $1 group by state";
    public const string ListSql = $"select {Cols} {From} where i.user_id = $1 and ($2::uuid is null or i.id > $2) and ($3::text is null or i.state = $3) order by i.id limit $4";
    public const string FindSql = $"select {Cols} {From} where i.user_id = $1 and i.id = $2";
    public const string OfStateSql = $"select {Cols} {From} where i.user_id = $1 and i.state = $2 order by i.id limit $3";
    public const string PendingSql = $"select {Cols} {From} where i.user_id = $1 and i.state in ('new', 'proposed') order by i.id limit $2";
    public const string ClaimSql = "update task_import set state = 'accepted' where user_id = $1 and id = $2 and state in ('new', 'proposed')";
    public const string LinkSql = "update task_import set task_id = $3 where user_id = $1 and id = $2";
    public const string SetStateSql = "update task_import set state = $3, task_id = coalesce($4, task_id) where user_id = $1 and id = $2 and state in ('new', 'proposed')";

    private static DateOnly? D(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : DateOnly.FromDateTime(r.GetDateTime(i));
    public static ImportRow Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), D(r, 4), r.GetBoolean(5), r.GetString(6), r.IsDBNull(7) ? null : r.GetGuid(7),
        r.TextOrNull(8), r.IsDBNull(9) ? null : r.GetInt32(9), D(r, 10), r.IsDBNull(11) ? null : r.GetInt32(11), r.TextOrNull(12), r.TextOrNull(13));

    /// <returns>how many rows are new (a second read-in shows only what is new).</returns>
    public async Task<int> AddAsync(Guid userId, string listId, string listTitle, IEnumerable<GoogleClient.GoogleTask> tasks, CancellationToken ct)
    {
        var added = 0;
        foreach (var t in tasks)
            added += await db.ExecAsync("""
                insert into task_import (id, user_id, google_list, google_task, list_title, title, note, due_on, completed) values ($1, $2, $3, $4, $5, $6, $7, $8, $9)
                on conflict (user_id, google_list, google_task) do nothing
                """, ct, Ids.New(), userId, listId, t.Id, listTitle, t.Title, t.Notes, t.Due, t.Completed);
        return added;
    }

    /// <summary>What is still to be decided: new rows and rows with a proposal the person has not accepted or refused (a new proposal replaces the old one).</summary>
    public Task<List<ImportRow>> PendingAsync(Guid userId, int limit, CancellationToken ct) => db.QueryAsync(PendingSql, Read, ct, userId, limit);

    public Task SaveProposalAsync(Guid userId, Guid importId, string? area, int? minutes, DateOnly? due, int? priority, string madeBy, string reason, CancellationToken ct) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            await conn.ExecAsync(tx, """
                insert into task_proposal (import_id, user_id, area_name, minutes, due_on, priority, made_by, reason) values ($1, $2, $3, $4, $5, $6, $7, $8)
                on conflict (import_id) do update set area_name = $3, minutes = $4, due_on = $5, priority = $6, made_by = $7, reason = $8, created_at = now()
                """, ct, importId, userId, area, minutes, due, priority, madeBy, reason);
            await conn.ExecAsync(tx, "update task_import set state = 'proposed' where user_id = $1 and id = $2 and state = 'new'", ct, userId, importId);
        }, ct);
}

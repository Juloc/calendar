using System.Globalization;
using Base.Core;
using Base.Data;
using Base.Web;
using Base.Web.Auth;
using Calendar.Google;
using Calendar.Plans;
using Npgsql;

namespace Calendar.Tasks;

public sealed record ImportRow(Guid Id, string ListTitle, string Title, string Note, DateOnly? DueOn, bool Completed, string State, Guid? TaskId, string? PAreaName, int? PMinutes, DateOnly? PDueOn, int? PPriority, string? PMadeBy, string? PReason);

public sealed record ImportRequest(bool? IncludeCompleted);
public sealed record AcceptRequest(string? Title, int? Minutes, string? AreaId, string? AreaName, string? DueOn, int? Priority);

/// <summary>The one-time read-in of Google Tasks (read only) and what the person does with it. Every statement names the owner (DATA-03).</summary>
public sealed class TaskImportStore(NpgsqlDataSource db)
{
    public const int MaxPerImport = 500;
    private const string Cols = "i.id, i.list_title, i.title, i.note, i.due_on, i.completed, i.state, i.task_id, p.area_name, p.minutes, p.due_on, p.priority, p.made_by, p.reason";

    private static DateOnly? D(NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : DateOnly.FromDateTime(r.GetDateTime(i));
    private static ImportRow Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetString(3), D(r, 4), r.GetBoolean(5), r.GetString(6), r.IsDBNull(7) ? null : r.GetGuid(7),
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

    public async Task<Dictionary<string, int>> CountsAsync(Guid userId, CancellationToken ct) =>
        (await db.QueryAsync("select state, count(*) from task_import where user_id = $1 group by state", r => (r.GetString(0), (int)r.GetInt64(1)), ct, userId)).ToDictionary(x => x.Item1, x => x.Item2);

    public async Task<Page<ImportRow>> ListAsync(Guid userId, PageRequest page, string? state, CancellationToken ct)
    {
        Guid? after = Cursor.TryDecode(page.Cursor, out var id) ? id : null;
        var rows = await db.QueryAsync($"select {Cols} from task_import i left join task_proposal p on p.import_id = i.id where i.user_id = $1 and ($2::uuid is null or i.id > $2) and ($3::text is null or i.state = $3) order by i.id limit $4", Read, ct, userId, after, state, page.Limit + 1);
        return Page<ImportRow>.From(rows, page.Limit, r => Cursor.Encode(r.Id));
    }

    public Task<ImportRow?> FindAsync(Guid userId, Guid id, CancellationToken ct) =>
        db.FirstAsync($"select {Cols} from task_import i left join task_proposal p on p.import_id = i.id where i.user_id = $1 and i.id = $2", Read, ct, userId, id);

    public Task<List<ImportRow>> OfStateAsync(Guid userId, string state, int limit, CancellationToken ct) =>
        db.QueryAsync($"select {Cols} from task_import i left join task_proposal p on p.import_id = i.id where i.user_id = $1 and i.state = $2 order by i.id limit $3", Read, ct, userId, state, limit);

    /// <summary>What is still to be decided: new rows and rows with a proposal the person has not accepted or refused (a new proposal replaces the old one).</summary>
    public Task<List<ImportRow>> PendingAsync(Guid userId, int limit, CancellationToken ct) =>
        db.QueryAsync($"select {Cols} from task_import i left join task_proposal p on p.import_id = i.id where i.user_id = $1 and i.state in ('new', 'proposed') order by i.id limit $2", Read, ct, userId, limit);

    /// <summary>The one step that claims a row for accepting: whoever gets 1 makes the task (a double click or two requests make one).</summary>
    public async Task<bool> ClaimAsync(Guid userId, Guid id, CancellationToken ct) =>
        await db.ExecAsync("update task_import set state = 'accepted' where user_id = $1 and id = $2 and state in ('new', 'proposed')", ct, userId, id) == 1;

    public Task ReleaseAsync(Guid userId, Guid id, string state, CancellationToken ct) => db.ExecAsync("update task_import set state = $3, task_id = null where user_id = $1 and id = $2 and state = 'accepted' and task_id is null", ct, userId, id, state);

    public Task LinkAsync(Guid userId, Guid id, Guid taskId, CancellationToken ct) => db.ExecAsync("update task_import set task_id = $3 where user_id = $1 and id = $2", ct, userId, id, taskId);

    public async Task<bool> SetStateAsync(Guid userId, Guid id, string state, Guid? taskId, CancellationToken ct) =>
        await db.ExecAsync("update task_import set state = $3, task_id = coalesce($4, task_id) where user_id = $1 and id = $2 and state in ('new', 'proposed')", ct, userId, id, state, taskId) == 1;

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

public sealed class TaskImportService(GoogleStore store, GoogleTokens tokens, GoogleClient client, TaskImportStore imports)
{
    /// <summary>Reads the lists and tasks (GET only). Needs the tasks scope on the stored grant.</summary>
    public async Task<Result<(int Read, int New)>> RunAsync(Guid userId, bool includeCompleted, CancellationToken ct)
    {
        var conn = await store.GetConnectionAsync(userId, ct);
        if (conn is not { Status: "connected" } || !GoogleScopes.HasTasks(conn.Scopes)) return Error.Conflict("tasks.no_permission", "The permission to read tasks has not been given.");
        var token = await tokens.AccessAsync(userId, ct);
        if (token is null) return Error.Conflict("google.not_connected", "Google is not connected.");
        try
        {
            int read = 0, added = 0;
            foreach (var (id, title) in await client.ListTaskListsAsync(token, ct))
            {
                if (read >= TaskImportStore.MaxPerImport) break;
                var tasks = await client.ListTasksAsync(token, id, includeCompleted, TaskImportStore.MaxPerImport - read, ct);
                read += tasks.Count;
                added += await imports.AddAsync(userId, id, title, tasks.Where(t => includeCompleted || !t.Completed), ct);
            }
            return (read, added);
        }
        catch (GoogleException e) { return e.Failure is GoogleFailure.RateLimited ? Error.TooMany(60) : e.Failure is GoogleFailure.Forbidden ? Error.Forbidden("google.refused", "Google refused the request.") : Error.Conflict("google.unreachable", "Google is not reachable."); }
    }
}

internal static class TaskImportApi
{
    public static void MapTaskImport(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/tasks/import/state", async (HttpContext ctx, GoogleStore store, TaskImportStore imports, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var c = await store.GetConnectionAsync(me, ct);
            return Results.Ok(new { connected = c is { Status: "connected" }, hasPermission = c is not null && GoogleScopes.HasTasks(c.Scopes), counts = await imports.CountsAsync(me, ct) });
        });

        app.MapPost("/api/tasks/import/start", async (HttpContext ctx, GoogleService google, CancellationToken ct) =>
        {
            var r = await google.StartAsync(ctx.Person().UserId, ctx.Person().Hash, GoogleApi.RedirectUri(ctx.Request), ct, forTasks: true);
            if (!r.Ok) return r.Error!.ToHttp();
            ctx.Response.Cookies.Append(GoogleApi.FlowCookieName(ctx.Request), r.Value.State, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = ctx.Request.IsHttps, MaxAge = TimeSpan.FromMinutes(10), Path = "/" });
            return Results.Ok(new { url = r.Value.Url });
        });

        app.MapPost("/api/tasks/import/run", async (ImportRequest body, HttpContext ctx, TaskImportService service, Throttle throttle, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (throttle.Check(me, "tasks-import", TimeSpan.FromSeconds(30)) is > 0 and var wait) return Error.TooMany(wait).ToHttp();
            var r = await service.RunAsync(me, body.IncludeCompleted ?? false, ct);
            return r.Ok ? Results.Ok(new { read = r.Value.Read, added = r.Value.New }) : r.Error!.ToHttp();
        });

        app.MapGet("/api/tasks/import", async (string? state, int? limit, string? cursor, HttpContext ctx, TaskImportStore imports, CancellationToken ct) =>
        {
            var v = new Validator();
            if (state is not null) v.OneOf("state", state, ["new", "proposed", "accepted", "skipped"]);
            if (v.Error is { } e) return e.ToHttp();
            return Results.Ok(await imports.ListAsync(ctx.Person().UserId, PageRequest.From(limit, cursor), state, ct));
        });

        app.MapPost("/api/tasks/import/{id:guid}/skip", async (Guid id, HttpContext ctx, TaskImportStore imports, CancellationToken ct) =>
            await imports.SetStateAsync(ctx.Person().UserId, id, "skipped", null, ct) ? Results.NoContent() : Error.NotFound().ToHttp());

        app.MapPost("/api/tasks/import/{id:guid}/accept", async (Guid id, AcceptRequest body, HttpContext ctx, TaskImportStore imports, TaskStore tasks, PlanStore plans, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (await imports.FindAsync(me, id, ct) is not { State: "new" or "proposed" } row) return Error.NotFound().ToHttp();
            var result = await MakeTaskAsync(me, row, body, tasks, imports, createAreas: true, ct);
            if (!result.Ok) return result.Error!.ToHttp();
            await plans.MarkDirtyAsync(me, ct);
            return Results.Ok(await tasks.FindAsync(me, result.Value, ct));
        });

        // accepts every proposal the person has seen (state "proposed"), exactly as proposed, in one step
        app.MapPost("/api/tasks/import/accept-all", async (HttpContext ctx, TaskImportStore imports, TaskStore tasks, PlanStore plans, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            int made = 0, failed = 0;
            foreach (var row in await imports.OfStateAsync(me, "proposed", 200, ct))
            {
                if (await tasks.OpenCountAsync(me, ct) >= TaskStore.MaxOpenTasks) break;
                var r = await MakeTaskAsync(me, row, new AcceptRequest(null, row.PMinutes, null, row.PAreaName, row.PDueOn?.ToString("yyyy-MM-dd"), row.PPriority), tasks, imports, createAreas: false, ct);     // an area the AI proposed is made only when the person accepts that one task
                if (r.Ok) made++; else failed++;
            }
            if (made > 0) await plans.MarkDirtyAsync(me, ct);
            return Results.Ok(new { made, failed });
        });
    }

    /// <summary>The one path from an imported row to a task: only here, only when the person accepts (one by one or all they have seen).</summary>
    public static async Task<Result<Guid>> MakeTaskAsync(Guid me, ImportRow row, AcceptRequest b, TaskStore tasks, TaskImportStore imports, bool createAreas, CancellationToken ct)
    {
        if (await tasks.OpenCountAsync(me, ct) >= TaskStore.MaxOpenTasks) return Error.Conflict("task.too_many", "That is enough open tasks.");
        var v = new Validator();
        var title = Calendar.Fixed.TextClean.Clean(v.Text("title", b.Title ?? row.Title, 200), 200);
        var minutes = v.Int("minutes", b.Minutes ?? 30, 5, 600);
        var priority = v.Int("priority", b.Priority ?? 2, 1, 3);
        DateOnly? due = row.DueOn;
        if (!string.IsNullOrEmpty(b.DueOn)) { if (DateOnly.TryParseExact(b.DueOn, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) due = d; else v.Fail("dueOn", Validator.NotValid); }
        Guid? area = null;
        if (!string.IsNullOrEmpty(b.AreaId)) { if (Guid.TryParse(b.AreaId, out var g) && await tasks.OwnsAreaAsync(me, g, ct)) area = g; else v.Fail("areaId", Validator.NotValid); }
        else if (!string.IsNullOrWhiteSpace(b.AreaName))
        {
            var name = Calendar.Fixed.TextClean.Clean(b.AreaName, 50);
            area = await tasks.AreaByNameAsync(me, name, ct);
            if (createAreas && area is null && name.Length > 0 && await tasks.AreaCountAsync(me, ct) < TaskStore.MaxAreas) area = await tasks.AddAreaAsync(me, name, 200, ct);   // the person accepted a new area
        }
        if (v.Error is { } error) return error;
        if (!await imports.ClaimAsync(me, row.Id, ct)) return Error.NotFound();          // somebody else was faster: one row, one task
        try
        {
            var id = await tasks.AddAsync(me, new TaskInput(area, title, row.Note, minutes, Math.Min(30, minutes), false, due, null, priority), "google_tasks", ct: ct);
            await imports.LinkAsync(me, row.Id, id, ct);
            return id;
        }
        catch { await imports.ReleaseAsync(me, row.Id, row.State, ct); throw; }
    }
}

using System.Globalization;
using System.Text.RegularExpressions;
using Base.Core;
using Base.Data;
using Base.Web;
using Base.Web.Auth;
using Calendar.Entries;
using Calendar.Fixed;
using Calendar.Plans;
using Npgsql;

namespace Calendar.Tasks;

public sealed record AppTaskRequest(string? Title, int? Minutes, string? DueOn, string? NotBefore, string? AreaName, string? Note);
public sealed record AppDateRequest(string? Title, string? Start, string? End, bool? AllDay);
public sealed record AppKeyRequest(string? App, string? AreaId);

/// <summary>
/// The small interface other apps deliver through (docs/MILESTONE-4.md 5) and the page where a person makes the keys. An app can send tasks and dates of its own person and ask for the
/// state of a task it sent; it can never read anything of the plan, the calendars, other tasks or the other person, never write to Google and never create areas.
/// </summary>
internal static class AppApi
{
    private sealed record TaskRef(Guid Id, string State);

    public static readonly Regex RefRule = new("^[A-Za-z0-9._:-]{1,100}$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));

    public static void MapAppApi(this IEndpointRouteBuilder app)
    {
        // ---------- the keys, for the signed-in person ----------
        app.MapGet("/api/app-keys", async (HttpContext ctx, AppKeys keys, TaskStore tasks, CancellationToken ct) =>
            Results.Ok((await keys.ListAsync(ctx.Person().UserId, ct)).Select(k => new { k.Id, k.App, k.Enabled, k.AreaId, k.LastUsedAt, k.CreatedAt, callsToday = k.Calls })));

        app.MapPost("/api/app-keys", async (AppKeyRequest body, HttpContext ctx, AppKeys keys, TaskStore tasks, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var v = new Validator();
            var name = v.Text("app", body.App, 31, 2);
            if (v.Ok && !AppKeys.AppOk(name)) v.Fail("app", Validator.NotValid);
            Guid? area = null;
            if (!string.IsNullOrEmpty(body.AreaId)) { if (Guid.TryParse(body.AreaId, out var g) && await tasks.OwnsAreaAsync(me, g, ct)) area = g; else v.Fail("areaId", Validator.NotValid); }
            if (v.Error is { } error) return error.ToHttp();
            if (await keys.CountAsync(me, ct) >= AppKeys.MaxKeysPerPerson) return Error.Conflict("appkey.too_many", "That is enough keys.").ToHttp();
            return await keys.CreateAsync(me, name, area, ct) is { } k ? Results.Ok(new { id = k.Id, app = name, key = k.Key }) : Error.Conflict("appkey.exists", "This app has a key already.").ToHttp();   // the key is shown only now
        });

        app.MapDelete("/api/app-keys/{id:guid}", async (Guid id, bool? withData, HttpContext ctx, AppKeys keys, TaskStore tasks, PlanService service, PlanStore plans, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if ((await keys.ListAsync(me, ct)).FirstOrDefault(k => k.Id == id) is not { } key) return Error.NotFound().ToHttp();
            // what the app sent goes with it, and so do the blocks of those tasks (they would stay for ever at Google otherwise)
            if (withData == true) foreach (var taskId in await tasks.AppTaskIdsAsync(me, key.App, ct)) await service.RemoveRoutineAsync(me, taskId, ct);
            await keys.DeleteAsync(me, id, withData ?? false, ct);
            if (withData == true) await plans.MarkDirtyAsync(me, ct);
            return Results.NoContent();
        });

        // ---------- the door ----------
        var v1 = app.MapGroup("/api/v1");
        v1.AddEndpointFilter(async (ctx, next) =>
        {
            if (ctx.HttpContext.Items.ContainsKey("limited")) { ctx.HttpContext.Response.Headers.RetryAfter = "60"; return Error.TooMany(60).ToHttp(); }
            return await next(ctx);
        });

        v1.MapPut("/tasks/{reference}", async (string reference, AppTaskRequest body, HttpContext ctx, TaskStore tasks, AppKeys keys, PlanStore plans, NpgsqlDataSource db, CancellationToken ct) =>
        {
            var c = (AppCaller)ctx.Items["caller"]!;
            if (!RefRule.IsMatch(reference)) return Error.Invalid("bad_request", "The reference is not valid.").ToHttp();
            var v = new Validator();
            var title = v.Text("title", body.Title, 200);
            var note = v.OptionalText("note", body.Note, 4000, multiline: true);
            var minutes = v.Int("minutes", body.Minutes ?? 30, 5, 600);
            var due = Date(v, "dueOn", body.DueOn); var nb = Date(v, "notBefore", body.NotBefore);
            if (v.Error is { } error) return error.ToHttp();
            if (keys.ChangeLimited(c.KeyId)) return Error.TooMany(3600).ToHttp();
            // an area is only taken when it exists already (an app cannot create areas); else the key's default area, else none
            // an area is only taken when it exists already (an app cannot create areas); else the key's default area for a new task; an update keeps the person's choice
            var byName = body.AreaName is { Length: > 0 } an ? await tasks.AreaByNameAsync(c.UserId, an, ct) : null;
            var input = new TaskInput(null, TextClean.Clean(title, 200), note, minutes, Math.Min(30, minutes), false, due, nb, 2);
            if (input.Title.Length == 0) return Error.Invalid("validation_failed", "The title is empty.").ToHttp();
            if (due is { } dd && nb is { } nn && dd < nn) return Error.Invalid("validation_failed", "The due date is before the earliest date.").ToHttp();
            if (await tasks.UpsertAppTaskAsync(c.UserId, c.App, reference, input, byName, c.AreaId, AppKeys.MaxOpenTasksPerApp, ct) is not { } id) return Error.Conflict("task.too_many", "That is enough open tasks.").ToHttp();
            await plans.MarkDirtyAsync(c.UserId, ct);
            return Results.Ok(new { reference, state = (await tasks.FindAsync(c.UserId, id, ct))!.State });
        });

        v1.MapDelete("/tasks/{reference}", async (string reference, HttpContext ctx, AppKeys keys, PlanStore plans, NpgsqlDataSource db, CancellationToken ct) =>
        {
            var c = (AppCaller)ctx.Items["caller"]!;
            if (keys.ChangeLimited(c.KeyId)) return Error.TooMany(3600).ToHttp();
            // only a task of this app (never one the person made or another app sent)
            var n = await db.ExecAsync("update task set state = 'dropped', updated_at = now() where user_id = $1 and source_app = $2 and source_ref = $3 and state = 'open'", ct, c.UserId, c.App, reference);
            if (n == 0) return Error.NotFound().ToHttp();
            await plans.MarkDirtyAsync(c.UserId, ct);
            return Results.NoContent();
        });

        v1.MapGet("/tasks/{reference}", async (string reference, HttpContext ctx, NpgsqlDataSource db, CancellationToken ct) =>
        {
            var c = (AppCaller)ctx.Items["caller"]!;
            var row = await db.FirstAsync("select id, state from task where user_id = $1 and source_app = $2 and source_ref = $3", r => new TaskRef(r.GetGuid(0), r.GetString(1)), ct, c.UserId, c.App, reference);
            if (row is not { } t) return Error.NotFound().ToHttp();
            var planned = await db.ScalarAsync<DateTime?>("select min(starts_at) from entry where user_id = $1 and task_id = $2 and state = 'planned' and deleted_at is null and starts_at > now()", ct, c.UserId, t.Id);
            return Results.Ok(new { state = t.State, plannedAt = planned is { } p ? new DateTimeOffset(DateTime.SpecifyKind(p, DateTimeKind.Utc)) : (DateTimeOffset?)null });
        });

        v1.MapPut("/dates/{reference}", async (string reference, AppDateRequest body, HttpContext ctx, AppKeys keys, PlanSettingsStore plan, NpgsqlDataSource db, CancellationToken ct) =>
        {
            var c = (AppCaller)ctx.Items["caller"]!;
            if (!RefRule.IsMatch(reference)) return Error.Invalid("bad_request", "The reference is not valid.").ToHttp();
            var v = new Validator();
            var title = TextClean.Clean(v.Text("title", body.Title, 200), 200);
            var start = Instant(v, "start", body.Start);
            var allDay = body.AllDay ?? false;
            var end = body.End is null ? start + (allDay ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1)) : Instant(v, "end", body.End);
            if (v.Ok && (end <= start || end - start > TimeSpan.FromDays(31))) v.Fail("end", Validator.OutOfRange);
            if (v.Ok && title.Length == 0) v.Fail("title", Validator.Required);
            if (v.Error is { } error) return error.ToHttp();
            if (keys.ChangeLimited(c.KeyId)) return Error.TooMany(3600).ToHttp();
            var source = await AppDates.SourceAsync(db, c.UserId, c.App, ct);
            if (!await AppDates.UpsertAsync(db, c.UserId, source, (await plan.GetAsync(c.UserId, ct)).Zone, reference, title, start, end, allDay, ct)) return Error.Conflict("date.too_many", "That is enough dates.").ToHttp();
            return Results.Ok(new { reference });
        });

        v1.MapDelete("/dates/{reference}", async (string reference, HttpContext ctx, AppKeys keys, NpgsqlDataSource db, CancellationToken ct) =>
        {
            var c = (AppCaller)ctx.Items["caller"]!;
            if (keys.ChangeLimited(c.KeyId)) return Error.TooMany(3600).ToHttp();
            return await AppDates.DeleteAsync(db, c.UserId, c.App, reference, ct) ? Results.NoContent() : Error.NotFound().ToHttp();
        });
    }

    private static DateTimeOffset Instant(Validator v, string field, string? value)
    {
        if (value is not null && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) && t.Year is >= 2000 and <= 2100) return t.ToUniversalTime();
        v.Fail(field, value is null ? Validator.Required : Validator.NotValid);
        return default;
    }

    private static DateOnly? Date(Validator v, string field, string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 2000 and <= 2100) return d;
        v.Fail(field, Validator.NotValid);
        return null;
    }
}

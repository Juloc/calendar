using System.Globalization;
using Base.Core;
using Base.Web;
using Base.Web.Auth;
using Calendar.Plans;

namespace Calendar.Tasks;

public sealed record AreaRequest(string? Name, int? Hue);
public sealed record TaskRequest(string? Title, string? Note, int? Minutes, int? MinPartMinutes, bool? Splittable, string? DueOn, string? NotBefore, int? Priority, string? AreaId);
public sealed record TaskStateRequest(string? State);

/// <summary>The inbox: areas and tasks. Every statement names the signed-in person (DATA-03).</summary>
internal static class TaskApi
{
    private static readonly string[] States = ["open", "done", "dropped"];

    public static void MapTasks(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/areas", async (HttpContext ctx, TaskStore tasks, CancellationToken ct) => Results.Ok(await tasks.AreasAsync(ctx.Person().UserId, ct)));

        app.MapPost("/api/areas", async (AreaRequest body, HttpContext ctx, TaskStore tasks, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var v = new Validator();
            var name = TextCheck(v, "name", body.Name, 50);
            var hue = v.Int("hue", body.Hue ?? 200, 0, 359);
            if (v.Error is { } error) return error.ToHttp();
            if (await tasks.AreaCountAsync(me, ct) >= TaskStore.MaxAreas) return Error.Conflict("area.too_many", "That is enough areas.").ToHttp();
            return await tasks.AddAreaAsync(me, name, hue, ct) is { } id ? Results.Ok(new AreaRow(id, name, hue)) : Error.Conflict("area.exists", "An area with this name exists.").ToHttp();
        });

        app.MapPut("/api/areas/{id:guid}", async (Guid id, AreaRequest body, HttpContext ctx, TaskStore tasks, CancellationToken ct) =>
        {
            var v = new Validator();
            var name = TextCheck(v, "name", body.Name, 50);
            var hue = v.Int("hue", body.Hue ?? 200, 0, 359);
            if (v.Error is { } error) return error.ToHttp();
            if (await tasks.OwnsAreaAsync(ctx.Person().UserId, id, ct) is false) return Error.NotFound().ToHttp();
            return await tasks.UpdateAreaAsync(ctx.Person().UserId, id, name, hue, ct) ? Results.Ok(new AreaRow(id, name, hue)) : Error.Conflict("area.exists", "An area with this name exists.").ToHttp();
        });

        app.MapDelete("/api/areas/{id:guid}", async (Guid id, HttpContext ctx, TaskStore tasks, CancellationToken ct) =>
            await tasks.DeleteAreaAsync(ctx.Person().UserId, id, ct) ? Results.NoContent() : Error.NotFound().ToHttp());

        app.MapGet("/api/tasks", async (string? state, string? area, string? due, int? limit, string? cursor, HttpContext ctx, TaskStore tasks, Calendar.Entries.PlanSettingsStore plan, TimeProvider clock, CancellationToken ct) =>
        {
            var v = new Validator();
            if (state is not null) v.OneOf("state", state, States);
            Guid? areaId = null; var noArea = area == "none";
            if (area is not null && !noArea) { if (Guid.TryParse(area, out var g)) areaId = g; else v.Fail("area", Validator.NotValid); }
            DateOnly? dueBefore = null; var noDue = due == "none";
            if (due == "soon") dueBefore = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), Calendar.Google.GoogleWriter.Zone((await plan.GetAsync(ctx.Person().UserId, ct)).Zone)).DateTime).AddDays(7);      // a week from today in the person's own day
            else if (due is not null && !noDue) v.Fail("due", Validator.NotValid);
            if (v.Error is { } error) return error.ToHttp();
            return Results.Ok(await tasks.ListAsync(ctx.Person().UserId, PageRequest.From(limit, cursor), state, areaId, noArea, dueBefore, noDue, ct));
        });

        app.MapGet("/api/tasks/{id:guid}", async (Guid id, HttpContext ctx, TaskStore tasks, CancellationToken ct) =>
            await tasks.FindAsync(ctx.Person().UserId, id, ct) is { } t ? Results.Ok(t) : Error.NotFound().ToHttp());

        app.MapPost("/api/tasks", async (TaskRequest body, HttpContext ctx, TaskStore tasks, PlanStore plans, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var (v, input) = await CheckAsync(body, me, tasks, ct);
            if (v.Error is { } error) return error.ToHttp();
            if (await tasks.OpenCountAsync(me, ct) >= TaskStore.MaxOpenTasks) return Error.Conflict("task.too_many", "That is enough open tasks.").ToHttp();
            var id = await tasks.AddAsync(me, input!, ct: ct);
            await plans.MarkDirtyAsync(me, ct);
            return Results.Ok(await tasks.FindAsync(me, id, ct));
        });

        app.MapPut("/api/tasks/{id:guid}", async (Guid id, TaskRequest body, HttpContext ctx, TaskStore tasks, PlanStore plans, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var (v, input) = await CheckAsync(body, me, tasks, ct);
            if (v.Error is { } error) return error.ToHttp();
            if (await tasks.UpdateAsync(me, id, input!, ct) == 0) return Error.NotFound().ToHttp();
            await plans.MarkDirtyAsync(me, ct);
            return Results.Ok(await tasks.FindAsync(me, id, ct));
        });

        app.MapDelete("/api/tasks/{id:guid}", async (Guid id, HttpContext ctx, TaskStore tasks, PlanStore plans, PlanService service, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (await tasks.FindAsync(me, id, ct) is null) return Error.NotFound().ToHttp();
            await service.RemoveRoutineAsync(me, id, ct);                  // its blocks that are still ahead go, as a run that can be taken back
            if (!await tasks.DeleteAsync(me, id, ct)) return Error.NotFound().ToHttp();
            await plans.MarkDirtyAsync(me, ct);
            return Results.NoContent();
        });

        app.MapPost("/api/tasks/{id:guid}/state", async (Guid id, TaskStateRequest body, HttpContext ctx, TaskStore tasks, PlanStore plans, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var v = new Validator();
            var state = v.OneOf("state", body.State, States);
            if (v.Error is { } error) return error.ToHttp();
            if (!await tasks.SetStateAsync(me, id, state, ct)) return Error.NotFound().ToHttp();
            await plans.MarkDirtyAsync(me, ct);
            return Results.Ok(await tasks.FindAsync(me, id, ct));
        });
    }

    private static string TextCheck(Validator v, string field, string? value, int max)
    {
        var t = v.Text(field, value, max);
        if (v.Ok && Calendar.Fixed.IcsParser.Clean(t).Length == 0) v.Fail(field, Validator.Required);
        return v.Ok ? Calendar.Fixed.TextClean.Clean(t, max) : t;
    }

    public static async Task<(Validator V, TaskInput? Input)> CheckAsync(TaskRequest b, Guid me, TaskStore tasks, CancellationToken ct)
    {
        var v = new Validator();
        var title = TextCheck(v, "title", b.Title, 200);
        var note = v.OptionalText("note", b.Note, 4000, multiline: true);
        var minutes = v.Int("minutes", b.Minutes ?? 30, 5, 600);
        var part = v.Int("minPartMinutes", Math.Min(b.MinPartMinutes ?? 30, Math.Max(5, b.Minutes ?? 30)), 5, 240);
        var priority = v.Int("priority", b.Priority ?? 2, 1, 3);
        var due = Date(v, "dueOn", b.DueOn);
        var notBefore = Date(v, "notBefore", b.NotBefore);
        if (v.Ok && due is { } d && notBefore is { } n && d < n) v.Fail("dueOn", Validator.OutOfRange);
        Guid? area = null;
        if (!string.IsNullOrEmpty(b.AreaId))
        {
            if (!Guid.TryParse(b.AreaId, out var g) || !await tasks.OwnsAreaAsync(me, g, ct)) v.Fail("areaId", Validator.NotValid);     // an area of another person is never accepted
            else area = g;
        }
        return v.Ok ? (v, new TaskInput(area, title, note, minutes, part, b.Splittable ?? false, due, notBefore, priority)) : (v, null);
    }

    private static DateOnly? Date(Validator v, string field, string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 2000 and <= 2100) return d;
        v.Fail(field, Validator.NotValid);
        return null;
    }
}

using System.Globalization;
using Base.Core;
using Base.Web;
using Base.Web.Auth;
using Calendar.Entries;
using Calendar.Google;

namespace Calendar.Plans;

public sealed record RoutineRequest(string? Title, string? Kind, int? Minutes, string? PerPeriod, int? Times, int? DaysOfWeek, string? WindowFrom, string? WindowTo, bool? Flexible, int? MinGapMinutes,
    int? AfterWorkMinutes, int? Priority, bool? Active, string? StartsOn, string? EndsOn);
public sealed record StateRequest(string? State);

/// <summary>Routines, planning, the changes of a run and taking a run back. Every statement names the signed-in person (DATA-03).</summary>
internal static class PlanApi
{
    private static readonly string[] Kinds = ["routine", "break"], Periods = ["day", "week"], States = ["done", "skipped", "planned"];

    public static void MapPlans(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/routines", async (HttpContext ctx, RoutineStore routines, TimeProvider clock, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var stats = await routines.StatsAsync(me, clock.GetUtcNow(), ct);
            return Results.Ok((await routines.ListAsync(me, false, ct)).Select(r => new { routine = r, stats = stats.GetValueOrDefault(r.Id, new RoutineStats(0, 0, 0, 0, 0, 0)) }));
        });

        app.MapPost("/api/routines", async (RoutineRequest body, HttpContext ctx, RoutineStore routines, PlanStore plans, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var (v, input) = Check(body);
            if (v.Error is { } error) return error.ToHttp();
            if (await routines.AddAsync(me, input!, ct) is not { } id) return Error.Conflict("routine.too_many", "That is enough routines.").ToHttp();
            await plans.MarkDirtyAsync(me, ct);
            return Results.Ok(await routines.FindAsync(me, id, ct));
        });

        app.MapPut("/api/routines/{id:guid}", async (Guid id, RoutineRequest body, HttpContext ctx, RoutineStore routines, PlanStore plans, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var (v, input) = Check(body);
            if (v.Error is { } error) return error.ToHttp();
            if (await routines.UpdateAsync(me, id, input!, ct) == 0) return Error.NotFound().ToHttp();
            await plans.MarkDirtyAsync(me, ct);
            return Results.Ok(await routines.FindAsync(me, id, ct));
        });

        app.MapDelete("/api/routines/{id:guid}", async (Guid id, HttpContext ctx, RoutineStore routines, PlanStore plans, PlanService service, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (await routines.FindAsync(me, id, ct) is null) return Error.NotFound().ToHttp();
            await service.RemoveRoutineAsync(me, id, ct);
            if (!await routines.DeleteAsync(me, id, ct)) return Error.NotFound().ToHttp();
            await plans.MarkDirtyAsync(me, ct);
            return Results.NoContent();
        });

        // ---------- planning ----------
        app.MapPost("/api/plan/run", async (HttpContext ctx, PlanService service, Throttle throttle, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (throttle.Check(me, "plan", TimeSpan.FromSeconds(5)) is > 0 and var wait) return Error.TooMany(wait).ToHttp();
            return Results.Ok(await service.RunAsync(me, "person", ct));
        });

        app.MapGet("/api/plan/state", async (HttpContext ctx, PlanStore plans, RoutineStore routines, Calendar.Tasks.TaskStore tasks, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var state = await plans.StateAsync(me, ct);
            var titles = (await routines.ListAsync(me, false, ct)).ToDictionary(r => r.Id, r => r.Title);
            foreach (var task in await tasks.OpenAsync(me, ct)) titles[task.Id] = task.Title;
            var unplaced = new List<object>();
            if (state is not null)
                foreach (var u in state.Unplaced.EnumerateArray().Take(200))
                {
                    var rid = u.GetProperty("routineId").GetGuid();
                    if (titles.TryGetValue(rid, out var title)) unplaced.Add(new { routineId = rid, title, day = u.GetProperty("day").GetString(), reason = u.GetProperty("reason").GetString(), week = u.GetProperty("week").GetBoolean() });
                }
            return Results.Ok(new { unplaced, plannedAt = state?.PlannedAt, waiting = state?.Dirty ?? false });
        });

        // ---------- hints and the overview of a day: plain code, nothing is changed ----------
        app.MapGet("/api/hints", async (string? from, string? to, HttpContext ctx, OverviewService overview, CancellationToken ct) =>
        {
            var v = new Validator();
            var f = RequiredDate(v, "from", from);
            var t = RequiredDate(v, "to", to);
            if (v.Ok && (t < f || t.DayNumber - f.DayNumber >= MaxHintDays)) v.Fail("to", Validator.OutOfRange);
            if (v.Error is { } error) return error.ToHttp();
            return Results.Ok(new { warnings = (await overview.HintsAsync(ctx.Person().UserId, f, t, ct)).Select(w => new { kind = w.Kind, day = w.Day.ToString("yyyy-MM-dd"), title = w.Title, other = w.Other, minutes = w.Minutes, buffer = w.Buffer }) });
        });

        app.MapGet("/api/overview", async (string? day, HttpContext ctx, OverviewService overview, CancellationToken ct) =>
        {
            var v = new Validator();
            var d = RequiredDate(v, "day", day);
            if (v.Error is { } error) return error.ToHttp();
            var (madeBy, lines, text, stored) = await overview.GetAsync(ctx.Person().UserId, d, ct);
            return Results.Ok(new { day = d.ToString("yyyy-MM-dd"), madeBy, stored, lines, text });
        });

        app.MapGet("/api/plan/runs", async (HttpContext ctx, PlanStore plans, CancellationToken ct) => Results.Ok(await plans.RunsAsync(ctx.Person().UserId, 30, ct)));

        app.MapGet("/api/plan/runs/{id:guid}", async (Guid id, HttpContext ctx, PlanStore plans, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (await plans.RunAsync(me, id, ct) is not { } run) return Error.NotFound().ToHttp();
            return Results.Ok(new { run, changes = await plans.ChangesAsync(me, id, ct) });
        });

        app.MapPost("/api/plan/runs/{id:guid}/undo", async (Guid id, HttpContext ctx, PlanStore plans, PlanService service, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (await plans.RunAsync(me, id, ct) is not { } run) return Error.NotFound().ToHttp();
            if (run.UndoneAt is not null) return Error.Conflict("plan.already_undone", "This run was taken back already.").ToHttp();
            if (await service.UndoAsync(me, id, ct) is not var (undone, kept)) return Error.Conflict("plan.already_undone", "This run was taken back already.").ToHttp();
            return Results.Ok(new { undone, kept });
        });

        // ---------- done, skipped ----------
        app.MapPost("/api/entries/{id:guid}/state", async (Guid id, StateRequest body, HttpContext ctx, EntryStore entries, PlanStore plans, Calendar.Tasks.TaskStore tasks, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            var v = new Validator();
            var state = v.OneOf("state", body.State, States);
            if (v.Error is { } error) return error.ToHttp();
            if (!await tasks.SetBlockStateAsync(me, id, state, ct)) return Error.NotFound().ToHttp();          // state and done minutes in one step
            if (state != "done") await plans.MarkDirtyAsync(me, ct);       // time came free (or was taken back): the plan is made again
            var row = await entries.FindAsync(me, id, ct);
            return Results.Ok(EntryDtos.Own(row!));
        });
    }

    internal static (Validator V, RoutineInput? Input) Check(RoutineRequest b)
    {
        var v = new Validator();
        var title = v.Text("title", b.Title, 100);
        var kind = v.OneOf("kind", b.Kind ?? "routine", Kinds);
        var minutes = v.Int("minutes", b.Minutes, 5, 480);
        var per = v.OneOf("perPeriod", b.PerPeriod ?? "day", Periods);
        var times = kind == "break" ? 1 : v.Int("times", b.Times ?? 1, 1, 14);
        var days = v.Int("daysOfWeek", b.DaysOfWeek ?? 127, 1, 127);
        var from = Time(v, "windowFrom", b.WindowFrom);
        var to = Time(v, "windowTo", b.WindowTo);
        var gap = v.Int("minGapMinutes", b.MinGapMinutes ?? 0, 0, 240);
        int? after = null;
        if (kind == "break") after = v.Int("afterWorkMinutes", b.AfterWorkMinutes, 15, 480);
        var priority = v.Int("priority", b.Priority ?? 2, 1, 3);
        var starts = Date(v, "startsOn", b.StartsOn);
        var ends = Date(v, "endsOn", b.EndsOn);
        if (v.Ok && (to.CompareTo(from) <= 0 || (TimeOnly.Parse(to) - TimeOnly.Parse(from)).TotalMinutes < minutes)) v.Fail("windowTo", Validator.OutOfRange);      // the window must hold the block
        if (v.Ok && starts is { } s && ends is { } e && e < s) v.Fail("endsOn", Validator.OutOfRange);
        if (v.Ok && per == "week" && times > BitCount(days)) v.Fail("times", Validator.OutOfRange);
        return v.Ok ? (v, new RoutineInput(title, kind, minutes, per, times, days, from, to, b.Flexible ?? true, gap, after, priority, b.Active ?? true, starts, ends)) : (v, null);
    }

    private static int BitCount(int mask) => Convert.ToString(mask, 2).Count(c => c == '1');

    private static string Time(Validator v, string field, string? value)
    {
        if (value is { Length: 5 } && TimeOnly.TryParseExact(value, "HH:mm", out _)) return value;
        v.Fail(field, value is null ? Validator.Required : Validator.NotValid);
        return "00:00";
    }

    private const int MaxHintDays = 14;

    private static DateOnly RequiredDate(Validator v, string field, string? value)
    {
        if (string.IsNullOrEmpty(value)) { v.Fail(field, Validator.Required); return default; }
        return Date(v, field, value) ?? default;
    }

    private static DateOnly? Date(Validator v, string field, string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 2000 and <= 2100) return d;
        v.Fail(field, Validator.NotValid);
        return null;
    }
}

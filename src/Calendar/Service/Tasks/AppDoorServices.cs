using Base.Core.Ics;
using Base.Core;
using Base.Service;
using Calendar.Entries;
using Calendar.Fixed;
using Calendar.Plans;
using Microsoft.AspNetCore.Http;

namespace Calendar.Tasks;

// The door for other apps, /api/v1 (docs/MILESTONE-4.md 5, work package 4 of docs/migration-1.0.md): tasks and dates of the person behind the key. The door itself (the key, the limits of 120 calls a minute for a key and 10 wrong keys a
// minute for an address, 64 KiB) is the ApiDoor of Program.cs with the check of AppKeys; these are the five services of the area Door behind it, with the paths, bodies and codes of 0.x. A Door service gets no caller of the framework, so the
// person and the app come from the check (HttpContext.Items): AppDoor. An app can send tasks and dates of its own person and ask for the state of a task it sent; it can never read anything of the plan, the calendars, other tasks or the
// other person, never write to Google and never create areas. None of them is a tool: a door for other apps, not for the AI (TOOL-04).

/// <summary>Who stands behind the key of this request (set by the check of the door, <see cref="AppKeys.CheckAsync"/>) and whether it is over its calls of the minute.</summary>
public sealed class AppDoor(IHttpContextAccessor http)
{
    /// <summary>The caller the check identified; null when there is none (a service of the area Door runs only behind the check, so this does not happen).</summary>
    public AppCaller? Caller => http.HttpContext?.Items["caller"] as AppCaller;

    /// <summary>The key is over its calls of the minute (the check passed it on): the answer is 429 with <c>Retry-After: 60</c>, before anything of the body is looked at.</summary>
    public Error? Limited => http.HttpContext?.Items.ContainsKey("limited") == true ? Error.TooMany(60) : null;
}

/// <summary>What an app asks of a task it sent: its state and when its next block is planned. Only a task of this app (never one the person made or another app sent) is found.</summary>
[NoTool("a door for other apps, not a tool")]
[ServiceEndpoint("GET", "/api/v1/tasks/{reference}")]
public sealed class ReadTaskV1(AppDoor door) : Service<AppRefInput, AppTaskState>
{
    public override ServiceInfo Info => ServiceInfo.Door(Op.Read);

    protected override Error? Validate(AppRefInput input) => door.Limited;

    protected override async ValueTask<Result<AppTaskState>> Run(Call<AppRefInput> c)
    {
        if (door.Caller is not { } who) return Error.Unauthorized();
        var found = await c.Sql.QueryAsync("select id, state from task where user_id = $1 and source_app = $2 and source_ref = $3", r => (Id: r.GetGuid(0), State: r.GetString(1)), c.Ct, who.UserId, who.App, c.In.Reference);
        if (found.Count == 0) return Error.NotFound();
        var planned = (await c.Sql.QueryAsync("select min(starts_at) from entry where user_id = $1 and task_id = $2 and state = 'planned' and deleted_at is null and starts_at > now()",
            r => r.IsDBNull(0) ? (DateTime?)null : r.GetDateTime(0), c.Ct, who.UserId, found[0].Id))[0];
        return new AppTaskState(found[0].State, planned is { } p ? new DateTimeOffset(DateTime.SpecifyKind(p, DateTimeKind.Utc)) : null);
    }
}

/// <summary>
/// An app sends a task (the reference is its own name for it): made the first time, updated after (one reference, one task, also when two calls come at once). An area is taken only when it exists already, by name; else the key's default area
/// for a new task, and an update keeps the area the person chose. At most 500 open tasks for the app, 2000 for the person, 200 changes an hour for the key (<c>429</c>).
/// </summary>
[NoTool("a door for other apps, not a tool")]
[ServiceEndpoint("PUT", "/api/v1/tasks/{reference}")]
public sealed class UpdateTaskV1(AppKeys keys, AppDoor door) : Service<PutTaskV1Input, AppTaskAck>
{
    public override ServiceInfo Info => ServiceInfo.Door(Op.Write);

    protected override Error? Validate(PutTaskV1Input input) => door.Limited ?? AppDoorRules.Reference(input.Reference) ?? AppDoorRules.TaskCheck(input).V.Error;

    protected override async ValueTask<Result<AppTaskAck>> Run(Call<PutTaskV1Input> c)
    {
        if (door.Caller is not { } who) return Error.Unauthorized();
        var (_, title, note, minutes, due, notBefore) = AppDoorRules.TaskCheck(c.In);
        if (keys.ChangeLimited(who.KeyId)) return Error.TooMany(3600);
        // an area is only taken when it exists already (an app cannot create areas); else the key's default area for a new task; an update keeps the person's choice
        Guid? byName = null;
        if (c.In.AreaName is { Length: > 0 } areaName && await c.Tx.QueryAsync(TaskStore.AreaByNameSql, r => r.GetGuid(0), c.Ct, who.UserId, areaName) is { Count: > 0 } found) byName = found[0];
        var input = new TaskInput(null, IcsText.Clean(title, 200), note, minutes, Math.Min(30, minutes), false, due, notBefore, 2);
        if (input.Title.Length == 0) return Error.Invalid("validation_failed", "The title is empty.");
        if (due is { } dd && notBefore is { } nn && dd < nn) return Error.Invalid("validation_failed", "The due date is before the earliest date.");
        if (await AppTaskWrites.UpsertAsync(c.Tx, who.UserId, who.App, c.In.Reference!, input, byName, who.AreaId, AppKeys.MaxOpenTasksPerApp, c.Ct) is not { } id) return Error.Conflict("task.too_many", "That is enough open tasks.");
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, who.UserId);
        return new AppTaskAck(c.In.Reference!, (await c.Tx.QueryAsync("select state from task where user_id = $1 and id = $2", r => r.GetString(0), c.Ct, who.UserId, id))[0]);
    }
}

/// <summary>An app takes a task it sent back: it is set to <c>dropped</c> (only an open task of this app; never one the person made or another app sent). 200 changes an hour for the key.</summary>
[NoTool("a door for other apps, not a tool")]
[ServiceEndpoint("DELETE", "/api/v1/tasks/{reference}")]
public sealed class DeleteTaskV1(AppKeys keys, AppDoor door) : Service<AppRefInput, None>
{
    public override ServiceInfo Info => ServiceInfo.Door(Op.Write) with { Danger = Danger.Dangerous };

    protected override Error? Validate(AppRefInput input) => door.Limited;

    protected override async ValueTask<Result<None>> Run(Call<AppRefInput> c)
    {
        if (door.Caller is not { } who) return Error.Unauthorized();
        if (keys.ChangeLimited(who.KeyId)) return Error.TooMany(3600);
        var n = await c.Tx.ExecAsync("update task set state = 'dropped', updated_at = now() where user_id = $1 and source_app = $2 and source_ref = $3 and state = 'open'", c.Ct, who.UserId, who.App, c.In.Reference);
        if (n == 0) return Error.NotFound();
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, who.UserId);
        return new None();
    }
}

/// <summary>An app sends a date (an exam, a trip), made the first time and updated after. It becomes a read-only entry of its person and never goes to Google. At most 500 dates for the app, a date at most 31 days long, 200 changes an hour for the key.</summary>
[NoTool("a door for other apps, not a tool")]
[ServiceEndpoint("PUT", "/api/v1/dates/{reference}")]
public sealed class UpdateDateV1(AppKeys keys, AppDoor door) : Service<PutDateV1Input, AppDateAck>
{
    public override ServiceInfo Info => ServiceInfo.Door(Op.Write);

    protected override Error? Validate(PutDateV1Input input) => door.Limited ?? AppDoorRules.Reference(input.Reference) ?? AppDoorRules.DateCheck(input).V.Error;

    protected override async ValueTask<Result<AppDateAck>> Run(Call<PutDateV1Input> c)
    {
        if (door.Caller is not { } who) return Error.Unauthorized();
        var (_, title, start, end, allDay) = AppDoorRules.DateCheck(c.In);
        if (keys.ChangeLimited(who.KeyId)) return Error.TooMany(3600);
        var source = await AppDates.SourceAsync(c.Tx, who.UserId, who.App, c.Ct);
        var zone = (await c.Tx.QueryAsync(PlanSettingsStore.ZoneSql, r => r.GetString(0), c.Ct, who.UserId)).FirstOrDefault() ?? PlanSettingsStore.DefaultZone;
        if (!await AppDates.UpsertAsync(c.Tx, who.UserId, source, zone, c.In.Reference!, title, start, end, allDay, c.Ct)) return Error.Conflict("date.too_many", "That is enough dates.");
        return new AppDateAck(c.In.Reference!);
    }
}

/// <summary>An app takes a date it sent back. 200 changes an hour for the key.</summary>
[NoTool("a door for other apps, not a tool")]
[ServiceEndpoint("DELETE", "/api/v1/dates/{reference}")]
public sealed class DeleteDateV1(AppKeys keys, AppDoor door) : Service<AppRefInput, None>
{
    public override ServiceInfo Info => ServiceInfo.Door(Op.Write) with { Danger = Danger.Dangerous };

    protected override Error? Validate(AppRefInput input) => door.Limited;

    protected override async ValueTask<Result<None>> Run(Call<AppRefInput> c)
    {
        if (door.Caller is not { } who) return Error.Unauthorized();
        if (keys.ChangeLimited(who.KeyId)) return Error.TooMany(3600);
        return await AppDates.DeleteAsync(c.Tx, who.UserId, who.App, c.In.Reference!, c.Ct) ? new None() : Error.NotFound();
    }
}

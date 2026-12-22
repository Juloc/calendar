using Calendar.Services;
using Base.Core;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Plans;
using Npgsql;

namespace Calendar.Tasks;

// Areas of life and the inbox of tasks as services (work package 4 of docs/migration-1.0.md). The person is c.UserId, never an input; every statement names the owner (DATA-03); an area of another person is never accepted for a task.
// Tasks move to the todo app later (SCOPE decision 1), so none of them is a tool: the ai app will use todo's tools (the owner, 2026-12-04).

/// <summary>The person's areas of life (house, health, work ...) with their hue, in the order of their names. Tasks are sorted into them.</summary>
[NoTool("tasks belong to todo; the AI uses todo's tools")]
public sealed class ReadAreas : Service<None, IReadOnlyList<AreaRow>>
{
    public override ServiceInfo Info => new(Op.Read, "tasks.read");

    protected override async ValueTask<Result<IReadOnlyList<AreaRow>>> Run(Call<None> c) => await c.Sql.QueryAsync(TaskStore.AreasSql, TaskStore.ReadArea, c.Ct, c.UserId);
}

/// <summary>Adds an area (at most <see cref="TaskStore.MaxAreas"/> per person; a name is used once, in any case).</summary>
[NoTool("areas are set up on the page")]
public sealed class AddArea : Service<AreaInput, AreaRow>
{
    public override ServiceInfo Info => new(Op.Write, "tasks.write");

    protected override Error? Validate(AreaInput input) => TaskRules.Area(input.Name, input.Hue).V.Error;

    protected override async ValueTask<Result<AreaRow>> Run(Call<AreaInput> c)
    {
        var (_, name, hue) = TaskRules.Area(c.In.Name, c.In.Hue);
        if ((await c.Tx.QueryAsync(TaskStore.AreaCountSql, r => r.GetInt64(0), c.Ct, c.UserId))[0] >= TaskStore.MaxAreas) return Error.Conflict("area.too_many", "That is enough areas.");
        var id = Ids.New();
        return await c.Tx.ExecAsync(TaskStore.AreaInsertSql, c.Ct, id, c.UserId, name, hue) == 1 ? new AreaRow(id, name, hue) : Error.Conflict("area.exists", "An area with this name exists.");
    }
}

/// <summary>Changes the name and hue of an area. One of another person, or one that does not exist, is not found; a name that another area of the person has is <c>area.exists</c>.</summary>
[NoTool("areas are set up on the page")]
public sealed class UpdateArea : Service<UpdateAreaInput, AreaRow>
{
    public override ServiceInfo Info => new(Op.Write, "tasks.write");

    protected override Error? Validate(UpdateAreaInput input) => TaskRules.Area(input.Name, input.Hue).V.Error;

    protected override async ValueTask<Result<AreaRow>> Run(Call<UpdateAreaInput> c)
    {
        var (_, name, hue) = TaskRules.Area(c.In.Name, c.In.Hue);
        if (!(await c.Tx.QueryAsync(TaskStore.OwnsAreaSql, r => r.GetBoolean(0), c.Ct, c.UserId, c.In.Id))[0]) return Error.NotFound();
        try { return await c.Tx.ExecAsync(TaskStore.AreaUpdateSql, c.Ct, c.UserId, c.In.Id, name, hue) == 1 ? new AreaRow(c.In.Id, name, hue) : Error.Conflict("area.exists", "An area with this name exists."); }
        catch (PostgresException e) when (e.SqlState == "23505") { return Error.Conflict("area.exists", "An area with this name exists."); }
    }
}

/// <summary>Deletes an area; its tasks stay, without an area. One of another person, or one that does not exist, is not found.</summary>
[NoTool("delete")]
public sealed class DeleteArea : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "tasks.write") { Danger = Danger.Dangerous };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c) =>
        await c.Tx.ExecAsync(TaskStore.AreaDeleteSql, c.Ct, c.UserId, c.In) == 1 ? new None() : Error.NotFound();
}

/// <summary>
/// The person's tasks, newest first, a page at a time (<c>limit</c>, <c>cursor</c>): by <c>state</c> (open, done, dropped), by <c>area</c> (an id, or "none") and by <c>due</c> ("soon": in the next seven days, "none": without a date).
/// The next page is asked with the <c>next</c> of the last.
/// </summary>
[NoTool("tasks belong to todo; the AI uses todo's tools")]
public sealed class ReadTasks(TimeProvider clock) : Service<TaskQuery, Page<TaskRow>>
{
    public override ServiceInfo Info => new(Op.Read, "tasks.read");

    protected override Error? Validate(TaskQuery input) => TaskRules.Query(input).V.Error;

    protected override async ValueTask<Result<Page<TaskRow>>> Run(Call<TaskQuery> c)
    {
        var (_, area, noArea, soon, noDue) = TaskRules.Query(c.In);
        DateOnly? dueBefore = null;
        if (soon)
        {
            var zone = (await c.Sql.QueryAsync(PlanSettingsStore.ZoneSql, r => r.GetString(0), c.Ct, c.UserId)).FirstOrDefault() ?? PlanSettingsStore.DefaultZone;
            dueBefore = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(clock.GetUtcNow(), GoogleWriter.Zone(zone)).DateTime).AddDays(7);      // a week from today in the person's own day
        }
        var page = PageRequest.From(c.In.Limit, c.In.Cursor);
        Guid? after = Cursor.TryDecode(page.Cursor, out var id) ? id : null;
        var rows = await c.Sql.QueryAsync(TaskStore.ListSql, TaskStore.Read, c.Ct, c.UserId, after, c.In.State, area, noArea, dueBefore, noDue, page.Limit + 1);
        return Page<TaskRow>.From(rows, page.Limit, t => Cursor.Encode(t.Id));
    }
}

/// <summary>One of the person's tasks by its id, with how many minutes are done. One of another person, or one that does not exist, is not found.</summary>
[NoTool("tasks belong to todo; the AI uses todo's tools")]
public sealed class ReadTask : Service<Guid, TaskRow>
{
    public override ServiceInfo Info => new(Op.Read, "tasks.read");

    protected override async ValueTask<Result<TaskRow>> Run(Call<Guid> c) =>
        (await c.Sql.QueryAsync(TaskStore.FindSql, TaskStore.Read, c.Ct, c.UserId, c.In)).FirstOrDefault() is { } t ? t : Error.NotFound();
}

/// <summary>Adds a task to the inbox (at most <see cref="TaskStore.MaxOpenTasks"/> open ones per person). The plan is made again after the change.</summary>
[NoTool("tasks move to todo; the AI uses todo's tools")]
public sealed class AddTask : Service<TaskRequest, TaskRow>
{
    public override ServiceInfo Info => new(Op.Write, "tasks.write");

    protected override Error? Validate(TaskRequest input) => TaskRules.Check(input).V.Error;

    protected override async ValueTask<Result<TaskRow>> Run(Call<TaskRequest> c)
    {
        var (_, input) = TaskRules.Check(c.In);
        if (input!.AreaId is { } area && !(await c.Tx.QueryAsync(TaskStore.OwnsAreaSql, r => r.GetBoolean(0), c.Ct, c.UserId, area))[0]) return TaskRules.NotYourArea();     // an area of another person is never accepted
        if ((await c.Tx.QueryAsync(TaskStore.OpenCountSql, r => r.GetInt64(0), c.Ct, c.UserId))[0] >= TaskStore.MaxOpenTasks) return Error.Conflict("task.too_many", "That is enough open tasks.");
        var id = Ids.New();
        await c.Tx.ExecAsync(TaskStore.InsertSql, c.Ct, id, c.UserId, input.AreaId, input.Title, input.Note, input.Minutes, input.MinPartMinutes, input.Splittable, input.DueOn, input.NotBefore, input.Priority, "hand", null, null);
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);
        return (await c.Tx.QueryAsync(TaskStore.FindSql, TaskStore.Read, c.Ct, c.UserId, id))[0];
    }
}

/// <summary>Changes a task: all the values it has afterwards. One of another person, or one that does not exist, is not found. The plan is made again.</summary>
[NoTool("tasks move to todo; the AI uses todo's tools")]
public sealed class UpdateTask : Service<UpdateTaskInput, TaskRow>
{
    public override ServiceInfo Info => new(Op.Write, "tasks.write");

    protected override Error? Validate(UpdateTaskInput input) => TaskRules.Check(input.Task).V.Error;

    protected override async ValueTask<Result<TaskRow>> Run(Call<UpdateTaskInput> c)
    {
        var (_, input) = TaskRules.Check(c.In.Task);
        if (input!.AreaId is { } area && !(await c.Tx.QueryAsync(TaskStore.OwnsAreaSql, r => r.GetBoolean(0), c.Ct, c.UserId, area))[0]) return TaskRules.NotYourArea();
        if (await c.Tx.ExecAsync(TaskStore.UpdateSql, c.Ct, c.UserId, c.In.Id, input.AreaId, input.Title, input.Note, input.Minutes, input.MinPartMinutes, input.Splittable, input.DueOn, input.NotBefore, input.Priority) == 0) return Error.NotFound();
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);
        return (await c.Tx.QueryAsync(TaskStore.FindSql, TaskStore.Read, c.Ct, c.UserId, c.In.Id))[0];
    }
}

/// <summary>Sets a task <c>open</c>, <c>done</c> or <c>dropped</c> by hand. One of another person, or one that does not exist, is not found. The plan is made again.</summary>
[NoTool("tasks move to todo; the AI uses todo's tools")]
public sealed class SetTaskState : Service<TaskStateInput, TaskRow>
{
    public override ServiceInfo Info => new(Op.Write, "tasks.write");

    protected override Error? Validate(TaskStateInput input) => TaskRules.State(input.State, out _);

    protected override async ValueTask<Result<TaskRow>> Run(Call<TaskStateInput> c)
    {
        TaskRules.State(c.In.State, out var state);
        if (await c.Tx.ExecAsync(TaskStore.SetStateSql, c.Ct, c.UserId, c.In.Id, state) != 1) return Error.NotFound();
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);
        return (await c.Tx.QueryAsync(TaskStore.FindSql, TaskStore.Read, c.Ct, c.UserId, c.In.Id))[0];
    }
}

/// <summary>
/// Deletes a task. Its blocks that are still ahead and were not placed or decided by the person are removed first, as a run that can be taken back. stopgap: Execute, because that run is written by
/// <see cref="PlanService.RemoveRoutineAsync"/> in a transaction of its own (see the note at the top of Service/Plans/PlanServices.cs).
/// </summary>
[NoTool("tasks move to todo; the AI uses todo's tools")]
public sealed class DeleteTask(TaskStore tasks, PlanStore plans, PlanService service) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Execute, "tasks.write") { Danger = Danger.Dangerous };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (await tasks.FindAsync(c.UserId, c.In, c.Ct) is null) return Error.NotFound();
        await service.RemoveRoutineAsync(c.UserId, c.In, c.Ct, c.Caller.SeesAsAi() ? "ai" : "person");                  // its blocks that are still ahead go, as a run that can be taken back
        if (!await tasks.DeleteAsync(c.UserId, c.In, c.Ct)) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Wrote();
        return new None();
    }
}

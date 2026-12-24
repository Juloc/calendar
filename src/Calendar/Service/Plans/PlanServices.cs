using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Google;
using Calendar.Planner;
using Calendar.Plans;
using Npgsql;

namespace Calendar.Services;

// Routines, planning, the hints and the overview of a day, the runs and taking one back, as services (work package 2 of docs/migration-1.0.md). The person is c.UserId, never an input; every statement names the owner (DATA-03).
// stopgap (the same as in the entry services): the planner's logic (PlanService, OverviewService) works on the stores' own connections and holds the person's lock in transactions of its own, so what runs it is an Execute service (or a read
// that takes its own connection); the Tasks and Google packages move those statements into Logic over a transaction handed in.

/// <summary>A routine with how it went lately: the blocks of the last seven and twenty-eight days, how many were done and how many skipped.</summary>
public sealed record RoutineView(RoutineRow Routine, RoutineStats Stats)
{
    /// <summary>The colour and symbol the person chose, null where the app gives one (the page's window shows the choice; no tool takes or says it).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public StoredMark? Own { get; init; }
}

/// <summary>The person's routines (what to do, how long, how often, when it fits), with how each did lately. Use it to see what is planned regularly.</summary>
[Tool]
public sealed class ReadRoutines(TimeProvider clock) : Service<None, IReadOnlyList<RoutineView>>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read") { ForeignText = true };

    protected override async ValueTask<Result<IReadOnlyList<RoutineView>>> Run(Call<None> c)
    {
        var now = clock.GetUtcNow();
        var batch = c.Sql.Batch();
        var routines = batch.Add(RoutineStore.ListSql, RoutineStore.Read, c.UserId);
        var stored = batch.Add(RoutineStore.MarksSql, RoutineStore.ReadMark, c.UserId);
        var stats = batch.Add(RoutineStore.StatsSql, RoutineStore.ReadStats, c.UserId, now.AddDays(-7), now.AddDays(-28), now);
        await batch.RunAsync(c.Ct);
        var byRoutine = stats.Items.ToDictionary(s => s.Item1, s => s.Item2);
        var marks = RoutineMarks.Effective(stored.Items);
        var own = stored.Items.ToDictionary(m => m.Id);
        return routines.Items.Select(r => new RoutineView(r with { Colour = marks[r.Id].Colour, Icon = marks[r.Id].Icon }, byRoutine.GetValueOrDefault(r.Id, new RoutineStats(0, 0, 0, 0, 0, 0))) { Own = own.GetValueOrDefault(r.Id) }).ToList();
    }
}

/// <summary>Adds a routine (at most <see cref="RoutineStore.MaxRoutines"/> per person: counting and adding are one step). The plan is made again after the change.</summary>
[Tool]
public sealed class AddRoutine : Service<RoutineRequest, RoutineRow>
{
    public override ServiceInfo Info => new(Op.Write, "plans.write") { Undo = typeof(UndoAddRoutine), GoesOut = false, ForeignText = true };

    protected override Error? Validate(RoutineRequest input) => RoutineRules.Check(input).V.Error;

    protected override async ValueTask<Result<RoutineRow>> Run(Call<RoutineRequest> c)
    {
        var (_, input) = RoutineRules.Check(c.In);
        if (await AiFreed.RefusalAsync(c, calendar: null) is { } closed) return closed;
        await c.Tx.ExecAsync(RoutineStore.LockSql, c.Ct, c.UserId.ToString());                               // parallel requests cannot pass the limit
        var count = (await c.Tx.QueryAsync(RoutineStore.CountSql, r => r.GetInt64(0), c.Ct, c.UserId))[0];
        if (count >= RoutineStore.MaxRoutines) return Error.Conflict("routine.too_many", "That is enough routines.");
        var id = Ids.New();
        await c.Tx.ExecAsync(RoutineStore.InsertSql, c.Ct, [id, c.UserId, .. RoutineStore.InsertValues(input!)]);
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);
        var made = (await c.Tx.QueryAsync(RoutineStore.FindSql, RoutineStore.Read, c.Ct, c.UserId, id))[0];
        if (c.Caller.SeesAsAi()) await c.Tx.ExecAsync("update routine set ai_made = $3::jsonb where user_id = $1 and id = $2", c.Ct, c.UserId, id, AiRecords.Shown(made).ToJsonString());          // what its undo may take back
        if (c.Recording) c.Changed("create", AiRecords.RoutineEntity, id.ToString("D"), null, AiRecords.Shown(made));          // TOOL-06; its undo is UndoAddRoutine
        return made;
    }
}

/// <summary>
/// The undo of <see cref="AddRoutine"/> (TOOL-03): takes the routine the AI made back, by its id, the way a delete of the routine does (its blocks that are still ahead and not decided by the person are removed first, as a run that can be taken back).
/// One of another person, or one that is gone, is not found. stopgap: Execute, as <see cref="DeleteRoutine"/> (the note at the top of this file).
/// </summary>
[Tool]
public sealed class UndoAddRoutine(RoutineStore routines, PlanStore plans, PlanService service, GoogleStore google, NpgsqlDataSource db) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (await routines.FindAsync(c.UserId, c.In, c.Ct) is not { } routine) return Error.NotFound();
        if (await AiFreed.RefusalAsync(c, google) is { } closed) return closed;
        if (c.Caller.SeesAsAi())
        {
            var made = await db.ScalarAsync<string?>("select ai_made::text from routine where user_id = $1 and id = $2", c.Ct, c.UserId, c.In);
            if (made is null || !JsonNode.DeepEquals(JsonNode.Parse(made), AiRecords.Shown(routine)))
                return Error.Conflict("routine.not_your_change", "You did not add this routine, or it was changed since, so nothing was undone. delete_routine asks the person.");
        }
        await service.RemoveOwnersAsync(c.UserId, [c.In], c.Ct, c.Caller.SeesAsAi() ? "ai" : "person");
        if (!await routines.DeleteAsync(c.UserId, c.In, c.Ct)) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Wrote();
        return new None();
    }
}

/// <summary>Changes a routine: all the values it has afterwards. One of another person, or one that does not exist, is not found. The plan is made again.</summary>
[Tool]
public sealed class UpdateRoutine : Service<UpdateRoutineInput, RoutineRow>
{
    public override ServiceInfo Info => new(Op.Write, "plans.write") { GoesOut = false, ForeignText = true };

    protected override Error? Validate(UpdateRoutineInput input) => RoutineRules.Check(input.Routine).V.Error;

    protected override async ValueTask<Result<RoutineRow>> Run(Call<UpdateRoutineInput> c)
    {
        var (_, input) = RoutineRules.Check(c.In.Routine);
        if (await AiFreed.RefusalAsync(c, calendar: null) is { } closed) return closed;
        if (await c.Tx.ExecAsync(RoutineStore.UpdateSql, c.Ct, [c.UserId, c.In.Id, .. RoutineStore.UpdateValues(input!)]) == 0) return Error.NotFound();
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);
        return (await c.Tx.QueryAsync(RoutineStore.FindSql, RoutineStore.Read, c.Ct, c.UserId, c.In.Id))[0];
    }
}

/// <summary>
/// Deletes a routine: its blocks that are still ahead and were not placed or decided by the person are removed, as a run that can be taken back; what is done, skipped or placed by hand stays. The routine is set aside for 30 days, so
/// the person's page can bring it back whole (<see cref="UndoDeleteRoutine"/>); a tool cannot. stopgap: Execute, because that run is written by <see cref="PlanService.RemoveOwnersAsync"/> in a transaction of its own (see the note at the
/// top of this file).
/// </summary>
[Tool]
public sealed class DeleteRoutine(RoutineStore routines, PlanStore plans, PlanService service, GoogleStore google, TimeProvider clock) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { Danger = Danger.Dangerous, NoUndo = true, GoesOut = false };          // the tool door always asks and shows no undo (a tool cannot bring a routine back)

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (await routines.FindAsync(c.UserId, c.In, c.Ct) is null) return Error.NotFound();
        if (await AiFreed.RefusalAsync(c, google) is { } closed) return closed;
        if (!await routines.SetAsideAsync(c.UserId, c.In, clock.GetUtcNow(), c.Ct)) return Error.NotFound();
        await routines.SetRemovedRunAsync(c.UserId, c.In, await service.RemoveOwnersAsync(c.UserId, [c.In], c.Ct, c.Caller.SeesAsAi() ? "ai" : "person"), c.Ct);
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Wrote();
        return new None();
    }
}

/// <summary>
/// What an undo of the routine page takes back: the routine and its revision (<see cref="RoutineRow.Revision"/>) right after the change it offers to take back. A delete leaves the revision one above what it was before.
/// </summary>
public sealed record RoutineChange(Guid Id, int Mark);

internal static class RoutineUndo
{
    public static readonly Error ChangedSince = Error.Conflict("routine.changed_since", "The routine was changed again in the meantime, so nothing was undone.");
    public static readonly Error AlreadyUndone = Error.Conflict("calendar.already_undone", "This change was taken back already.");
}

/// <summary>Brings a deleted routine back with the blocks the delete took, as they were. Within 30 days.</summary>
[NoTool("the undo of a delete on the person's page")]
public sealed class UndoDeleteRoutine(RoutineStore routines, PlanStore plans, PlanService service, TimeProvider clock) : Service<RoutineChange, None>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<RoutineChange> c)
    {
        var (found, run) = await routines.TakeOutAsync(c.UserId, c.In.Id, c.In.Mark, clock.GetUtcNow(), c.Ct);
        if (!found) return await routines.IsSetAsideAsync(c.UserId, c.In.Id, clock.GetUtcNow(), c.Ct) ? RoutineUndo.ChangedSince : Error.NotFound();
        if (run is { } r) await service.RestoreRemovedAsync(Writers.By(c), r, c.Ct);
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Wrote();
        return new None();
    }
}

/// <summary>
/// Pauses a routine: its blocks that are still ahead and not placed or decided go at once, as a run. Its undo is <see cref="UndoPauseRoutine"/> with the mark it answers. A paused one stays as it is (mark 0: nothing to take back).
/// </summary>
[NoTool("the pause of the routine page; the AI changes a routine with update_routine")]
public sealed class PauseRoutine(RoutineStore routines, PlanStore plans, PlanService service) : Service<Guid, int>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { GoesOut = false };

    protected override async ValueTask<Result<int>> Run(Call<Guid> c)
    {
        if (await routines.FindAsync(c.UserId, c.In, c.Ct) is null) return Error.NotFound();
        var (changed, _, revision) = await routines.SetActiveAsync(c.UserId, c.In, false, c.Ct);
        if (changed)
        {
            await routines.SetRemovedRunAsync(c.UserId, c.In, await service.RemoveOwnersAsync(c.UserId, [c.In], c.Ct), c.Ct);
            await plans.MarkDirtyAsync(c.UserId, c.Ct);
            c.Wrote();
        }
        return revision;
    }
}

/// <summary>Takes a pause back: running again, with the blocks the pause took.</summary>
[NoTool("the undo of a pause on the routine page")]
public sealed class UndoPauseRoutine(RoutineStore routines, PlanStore plans, PlanService service) : Service<RoutineChange, None>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<RoutineChange> c)
    {
        var (changed, run, _) = await routines.SetActiveAsync(c.UserId, c.In.Id, true, c.Ct, c.In.Mark);
        if (!changed)
            return await routines.FindAsync(c.UserId, c.In.Id, c.Ct) is not { } now ? Error.NotFound() : now.Active && now.Revision == c.In.Mark + 1 ? RoutineUndo.AlreadyUndone : RoutineUndo.ChangedSince;
        if (run is { } r) await service.RestoreRemovedAsync(Writers.By(c), r, c.Ct);
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Wrote();
        return new None();
    }
}

/// <summary>Resumes a paused routine: the next plan run lays it again. Its undo is <see cref="UndoResumeRoutine"/> with the mark it answers (0: it ran already).</summary>
[NoTool("the resume of the routine page; the AI changes a routine with update_routine")]
public sealed class ResumeRoutine(RoutineStore routines, PlanStore plans) : Service<Guid, int>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { GoesOut = false };

    protected override async ValueTask<Result<int>> Run(Call<Guid> c)
    {
        if (await routines.FindAsync(c.UserId, c.In, c.Ct) is null) return Error.NotFound();
        var (changed, _, revision) = await routines.SetActiveAsync(c.UserId, c.In, true, c.Ct);
        if (changed)
        {
            await plans.MarkDirtyAsync(c.UserId, c.Ct);
            c.Wrote();
        }
        return revision;
    }
}

/// <summary>Takes a resume back: paused again, without the blocks a run laid since.</summary>
[NoTool("the undo of a resume on the routine page")]
public sealed class UndoResumeRoutine(RoutineStore routines, PlanStore plans, PlanService service) : Service<RoutineChange, None>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<RoutineChange> c)
    {
        var (changed, _, _) = await routines.SetActiveAsync(c.UserId, c.In.Id, false, c.Ct, c.In.Mark);
        if (!changed)
            return await routines.FindAsync(c.UserId, c.In.Id, c.Ct) is not { } now ? Error.NotFound() : !now.Active && now.Revision == c.In.Mark + 1 ? RoutineUndo.AlreadyUndone : RoutineUndo.ChangedSince;
        await routines.SetRemovedRunAsync(c.UserId, c.In.Id, await service.RemoveOwnersAsync(c.UserId, [c.In.Id], c.Ct), c.Ct);
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Wrote();
        return new None();
    }
}

/// <summary>Takes a change of a routine back: every value as before it (also the mark, also active when the change set it). Only that change, and once: a routine changed since (also paused or deleted) is left as it is.</summary>
[NoTool("the undo of a change on the routine page")]
public sealed class UndoUpdateRoutine : Service<RoutineChange, RoutineRow>
{
    public override ServiceInfo Info => new(Op.Write, "plans.write") { GoesOut = false, ForeignText = true };

    protected override async ValueTask<Result<RoutineRow>> Run(Call<RoutineChange> c)
    {
        if (await c.Tx.ExecAsync(RoutineStore.UndoUpdateSql, c.Ct, c.UserId, c.In.Id, c.In.Mark) == 0)
        {
            var now = (await c.Tx.QueryAsync(RoutineStore.FindSql, RoutineStore.Read, c.Ct, c.UserId, c.In.Id)).FirstOrDefault();
            var taken = (await c.Tx.QueryAsync("select changed_from is null from routine where user_id = $1 and id = $2", r => r.GetBoolean(0), c.Ct, c.UserId, c.In.Id)).FirstOrDefault();
            return now is null ? Error.NotFound() : taken && now.Revision == c.In.Mark + 1 ? RoutineUndo.AlreadyUndone : RoutineUndo.ChangedSince;
        }
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);
        return (await c.Tx.QueryAsync(RoutineStore.FindSql, RoutineStore.Read, c.Ct, c.UserId, c.In.Id))[0];
    }
}

/// <summary>
/// Makes the plan now: lays the person's routines and open tasks into free time as blocks in the own calendar, moves only what the planner made itself and what is not placed or decided by the person, and writes it as one run that can be taken
/// back (<c>undo_run</c>). Answers how many blocks were made, moved and removed, and how many did not fit. A second call within five seconds is refused (<c>too_many</c>).
/// </summary>
[Tool(Main = true)]
public sealed class PlanNow(PlanService service, Throttle throttle, GoogleStore google) : Service<None, RunResult>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { GoesOut = false };          // no Undo: an Execute service gets no journal from the tool door, so no change would be recorded and the history could not offer undo_run; the planner loads its input and writes the run through connections of its own (the note at the top of this file)

    protected override async ValueTask<Result<RunResult>> Run(Call<None> c)
    {
        if (await AiFreed.RefusalAsync(c, google) is { } closed) return closed;
        if (throttle.Check(c.UserId, "plan", TimeSpan.FromSeconds(5)) is > 0 and var wait) return Error.TooMany(wait);
        var result = await service.RunAsync(c.UserId, c.Caller.SeesAsAi() ? "ai" : "person", c.Ct);
        c.Wrote();
        return result;
    }
}

/// <summary>What did not fit in the last plan, with the routine's or To-Do item's title and the planner's reason; <c>Waiting</c> is true when a change waits for the next run.</summary>
public sealed record UnplacedLine(Guid RoutineId, string Title, string Day, string Reason, bool Week);
public sealed record PlanStateView(IReadOnlyList<UnplacedLine> Unplaced, DateTimeOffset? PlannedAt, bool Waiting);

/// <summary>The progress of the plan for the page: what did not fit (at most 200 lines) and whether a run is due.</summary>
[Tool]
public sealed class ReadPlanState : Service<None, PlanStateView>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read") { ForeignText = true };

    protected override async ValueTask<Result<PlanStateView>> Run(Call<None> c)
    {
        var batch = c.Sql.Batch();
        var state = batch.Add(PlanStore.StateSql, PlanStore.ReadState, c.UserId);
        var routines = batch.Add(RoutineStore.ListSql, RoutineStore.Read, c.UserId);
        var tasks = batch.Add(Calendar.TodoLine.TodoStore.TitlesSql, Calendar.TodoLine.TodoStore.ReadTitle, c.UserId);
        await batch.RunAsync(c.Ct);
        var titles = routines.Items.ToDictionary(r => r.Id, r => r.Title);
        foreach (var task in tasks.Items) titles[task.Id] = task.Title;          // To-Do items
        var unplaced = new List<UnplacedLine>();
        if (state.Items.Count > 0)
            foreach (var u in state.Items[0].Unplaced.EnumerateArray().Take(200))
            {
                var rid = u.GetProperty("routineId").GetGuid();
                if (titles.TryGetValue(rid, out var title)) unplaced.Add(new(rid, title, u.GetProperty("day").GetString()!, u.GetProperty("reason").GetString()!, u.GetProperty("week").GetBoolean()));
            }
        return new PlanStateView(unplaced, state.Items.Count > 0 ? state.Items[0].PlannedAt : null, state.Items.Count > 0 && state.Items[0].Pending);
    }
}

/// <summary>One hint about the plan. <c>Kind</c>: "overlap", "buffer" or "unplaced"; <c>Other</c> is the date it hits (null for a busy time without a title) or the planner's reason.</summary>
public sealed record HintDto(string Kind, string Day, string? Title, string? Other, int Minutes, int Buffer);
public sealed record HintsView(IReadOnlyList<HintDto> Warnings);

/// <summary>
/// The hints about the plan for the local days from..to (both included, at most 14 days, in the form 2026-12-31): a block that lies on a date, one closer to a date than the buffer, what did not fit. A hint is a sentence about the plan, never a change.
/// Use it to tell the person what is tight.
/// </summary>
[Tool]
public sealed class ReadHints(OverviewService overview) : Service<HintRange, HintsView>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read") { ForeignText = true };          // stopgap: the overview logic reads through the stores' own connections (the note at the top of this file)

    protected override Error? Validate(HintRange input) => RoutineRules.Hints(input).V.Error;

    protected override async ValueTask<Result<HintsView>> Run(Call<HintRange> c)
    {
        var (_, from, to) = RoutineRules.Hints(c.In);
        var warnings = await overview.HintsAsync(c.UserId, from, to, c.Ct, c.Caller.SeesAsAi());
        return new HintsView(warnings.Select(w => new HintDto(w.Kind, w.Day.ToString("yyyy-MM-dd"), w.Title, w.Other, w.Minutes, w.Buffer)).ToList());
    }
}

/// <summary>What a day looks like: the AI's wording when one is stored (<c>Text</c>), else the plain lines made now from the entries (<c>Lines</c>); <c>Stored</c> says whether the morning run kept one.</summary>
public sealed record OverviewView(string Day, string MadeBy, bool Stored, IReadOnlyList<OverviewLine>? Lines, string? Text);

/// <summary>The overview of one local day (in the form 2026-12-31): dates, routines, tasks, what did not fit and the one hint that matters. Use it to tell the person about their day.</summary>
[Tool]
public sealed class ReadOverview(OverviewService overview) : Service<DayInput, OverviewView>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read") { ForeignText = true };          // stopgap: as ReadHints

    protected override Error? Validate(DayInput input) => RoutineRules.Day(input).V.Error;

    protected override async ValueTask<Result<OverviewView>> Run(Call<DayInput> c)
    {
        var (_, day) = RoutineRules.Day(c.In);
        var (madeBy, lines, text, stored) = await overview.GetAsync(c.UserId, day, c.Ct, c.Caller.SeesAsAi());
        return new OverviewView(day.ToString("yyyy-MM-dd"), madeBy, stored, lines, text);
    }
}

/// <summary>The last thirty runs of the planner (who started each, what it made, moved and removed, whether it was taken back), newest first.</summary>
[Tool]
public sealed class ReadPlanRuns : Service<None, IReadOnlyList<RunRow>>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read") { ForeignText = true };

    protected override async ValueTask<Result<IReadOnlyList<RunRow>>> Run(Call<None> c) =>
        await c.Sql.QueryAsync(PlanStore.RunsSql, PlanStore.ReadRun, c.Ct, c.UserId, 30);
}

public sealed record PlanRunView(RunRow Run, IReadOnlyList<ChangeRow> Changes);

/// <summary>One run with every change it made. One of another person, or one that does not exist, is not found.</summary>
[Tool]
public sealed class ReadPlanRun : Service<Guid, PlanRunView>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read") { ForeignText = true };

    protected override async ValueTask<Result<PlanRunView>> Run(Call<Guid> c)
    {
        var batch = c.Sql.Batch();
        var run = batch.Add(PlanStore.RunSql, PlanStore.ReadRun, c.UserId, c.In);
        var changes = batch.Add(PlanStore.ChangesSql, PlanStore.ReadChange, c.UserId, c.In);
        await batch.RunAsync(c.Ct);
        return run.Items.Count == 0 ? Error.NotFound() : new PlanRunView(run.Items[0], changes.Items);
    }
}

/// <summary>How many changes of a run were taken back and how many were left because the person edited the entry since.</summary>
public sealed record UndoResult(int Undone, int Kept);

/// <summary>
/// Takes a run of the planner back, newest change first: blocks it made are removed (and not laid again that day), blocks it moved or removed are put back and fixed in place. A change is taken back only when the entry is still as the run left it;
/// what the person edited since stays. The AI takes back only a run it started itself. A run is taken back once. stopgap: Execute, the undo is one transaction of <see cref="PlanStore.UndoAsync"/> (the note at the top of this file).
/// </summary>
[Tool(Main = true)]
public sealed class UndoRun(PlanStore plans, PlanService service, GoogleStore google) : Service<Guid, UndoResult>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { GoesOut = false };

    protected override async ValueTask<Result<UndoResult>> Run(Call<Guid> c)
    {
        if (await plans.RunAsync(c.UserId, c.In, c.Ct) is not { } run) return Error.NotFound();
        if (await AiFreed.RefusalAsync(c, google) is { } closed) return closed;
        if (c.Caller.SeesAsAi() && run.By != "ai") return Error.Conflict("plan.not_your_run", "You did not start this run, so nothing was undone. The person takes it back on the Changes page of this app.");
        if (run.UndoneAt is not null || await service.UndoAsync(Writers.By(c), c.In, c.Ct) is not var (undone, kept)) return Error.Conflict("plan.already_undone", "This run was taken back already.");
        c.Wrote();
        return new UndoResult(undone, kept);
    }
}

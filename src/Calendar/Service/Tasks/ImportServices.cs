using Base.Core;
using Base.Service;
using Base.Web;
using Calendar.Ai;
using Calendar.Google;
using Calendar.Plans;

namespace Calendar.Tasks;

// What the person does with the tasks read from Google Tasks (work package 4 of docs/migration-1.0.md): look at them, skip one, accept one or all they have seen, have them sorted. Only the person's accept makes a task, and an area the AI
// proposed is made only when the person accepts that one task. The read-in itself (start the second consent, read the lists) needs the person's Google token and waits for work package 7 (base 1.5); the old code for it is gone (docs/DECISIONS.md, the Google Tasks read-in).

/// <summary>
/// How the read-in stands: whether Google is connected, whether the permission to read Google Tasks was given, and the number of rows of each state. stopgap: the connection is read through <see cref="GoogleStore"/> on its own connection
/// (package 7 moves it to the base's connection).
/// </summary>
[NoTool("page state")]
public sealed class ReadTaskImportState(GoogleStore google) : Service<None, ImportStateView>
{
    public override ServiceInfo Info => new(Op.Read, "tasks.read");

    protected override async ValueTask<Result<ImportStateView>> Run(Call<None> c)
    {
        var conn = await google.GetConnectionAsync(c.UserId, c.Ct);
        var counts = await c.Sql.QueryAsync(TaskImportStore.CountsSql, r => (r.GetString(0), (int)r.GetInt64(1)), c.Ct, c.UserId);
        return new ImportStateView(conn is { Status: "connected" }, conn is not null && GoogleScopes.HasTasks(conn.Scopes), counts.ToDictionary(x => x.Item1, x => x.Item2));
    }
}

/// <summary>The rows read from Google Tasks, a page at a time (by id), optionally of one state. The proposal of a row (area, size, date, priority, who made it and why) is part of it.</summary>
[NoTool("page list")]
public sealed class ReadTaskImport : Service<ImportQuery, Page<ImportRow>>
{
    public override ServiceInfo Info => new(Op.Read, "tasks.read");

    protected override Error? Validate(ImportQuery input)
    {
        var v = new Validator();
        if (input.State is not null) v.OneOf("state", input.State, TaskImports.States);
        return v.Error;
    }

    protected override async ValueTask<Result<Page<ImportRow>>> Run(Call<ImportQuery> c)
    {
        var page = PageRequest.From(c.In.Limit, c.In.Cursor);
        Guid? after = Cursor.TryDecode(page.Cursor, out var id) ? id : null;
        var rows = await c.Sql.QueryAsync(TaskImportStore.ListSql, TaskImportStore.Read, c.Ct, c.UserId, after, c.In.State, page.Limit + 1);
        return Page<ImportRow>.From(rows, page.Limit, r => Cursor.Encode(r.Id));
    }
}

/// <summary>The person does not want this row as a task: it is not shown for deciding again. One that is decided already, one of another person, or one that does not exist, is not found.</summary>
[NoTool("page action")]
public sealed class SkipTaskImport : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "tasks.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c) =>
        await c.Tx.ExecAsync(TaskImportStore.SetStateSql, c.Ct, c.UserId, c.In, "skipped", null) == 1 ? new None() : Error.NotFound();
}

/// <summary>
/// The person accepts a row as a task, as it is or with their own values (title, minutes, area by id or by name, date, priority). An area named that does not exist is made now, because the person accepted it. A row is accepted once; one of
/// another person, or one that is decided already, is not found. The plan is made again.
/// </summary>
[NoTool("page action")]
public sealed class AcceptTaskImport : Service<AcceptInput, TaskRow>
{
    public override ServiceInfo Info => new(Op.Write, "tasks.write");

    protected override async ValueTask<Result<TaskRow>> Run(Call<AcceptInput> c)
    {
        if ((await c.Tx.QueryAsync(TaskImportStore.FindSql, TaskImportStore.Read, c.Ct, c.UserId, c.In.Id)).FirstOrDefault() is not { State: "new" or "proposed" } row) return Error.NotFound();
        var made = await TaskImports.MakeTaskAsync(c.Tx, c.UserId, row, c.In, createAreas: true, c.Ct);
        if (!made.Ok) return made.Error!;
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);
        return (await c.Tx.QueryAsync(TaskStore.FindSql, TaskStore.Read, c.Ct, c.UserId, made.Value))[0];
    }
}

/// <summary>Accepts every proposal the person has seen (state <c>proposed</c>, at most 200), exactly as proposed, in one step. An area the AI proposed is not made here (only when the person accepts that one task). Rows that cannot become a task are counted as failed.</summary>
[NoTool("page action")]
public sealed class AcceptAllTaskImport : Service<None, AcceptAllResult>
{
    public override ServiceInfo Info => new(Op.Write, "tasks.write");

    protected override async ValueTask<Result<AcceptAllResult>> Run(Call<None> c)
    {
        int made = 0, failed = 0;
        foreach (var row in await c.Tx.QueryAsync(TaskImportStore.OfStateSql, TaskImportStore.Read, c.Ct, c.UserId, "proposed", TaskImports.AcceptAllMax))
        {
            if ((await c.Tx.QueryAsync(TaskStore.OpenCountSql, r => r.GetInt64(0), c.Ct, c.UserId))[0] >= TaskStore.MaxOpenTasks) break;
            var r = await TaskImports.MakeTaskAsync(c.Tx, c.UserId, row, new AcceptInput(row.Id, null, row.PMinutes, null, row.PAreaName, row.PDueOn?.ToString("yyyy-MM-dd"), row.PPriority), createAreas: false, c.Ct);
            if (r.Ok) made++; else failed++;
        }
        if (made > 0) await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);
        return new AcceptAllResult(made, failed);
    }
}

/// <summary>
/// Makes a proposal for every row still to be decided (at most 200; one run every five seconds): first by the rules, which always work, then, when asked and the person switched the AI on, by the AI through the base's client (30 rows to a call,
/// titles, list names and dates only; notes only when asked). Whatever the AI does not answer for keeps its rule proposal; a refused or failed call keeps all of them. Nothing becomes a task and no area is made here. Execute: it calls the AI (PERF-01);
/// the proposals are saved by the store in transactions of its own.
/// </summary>
[NoTool("page action; uses the AI itself")]
public sealed class ProposeTaskImport(TaskImportStore imports, TaskStore tasks, HubAi ai, Throttle throttle) : Service<ProposeInput, ProposeResult>
{
    public const int MaxRows = 200;

    public override ServiceInfo Info => new(Op.Execute, "tasks.write");

    protected override async ValueTask<Result<ProposeResult>> Run(Call<ProposeInput> c)
    {
        var me = c.UserId;
        if (throttle.Check(me, "propose", TimeSpan.FromSeconds(5)) is > 0 and var wait) return Error.TooMany(wait);
        var areas = (await tasks.AreasAsync(me, c.Ct)).Select(a => a.Name).ToList();
        var rows = await imports.PendingAsync(me, MaxRows, c.Ct);
        var proposals = new Dictionary<Guid, Proposal>();
        foreach (var r in rows) proposals[r.Id] = RuleSorter.Propose(r.Title, r.Note, r.ListTitle, r.DueOn, areas);

        string? aiStatus = null;
        if (c.In.UseAi == true)
        {
            var state = await ai.StateAsync(me, c.Ct);
            if (!state.Configured) aiStatus = "not_configured";
            else if (!state.Enabled) aiStatus = "not_enabled";
            else
                foreach (var batch in rows.Chunk(AiSorting.Batch))
                {
                    var answer = await ai.AskAsync(me, "calendar.sort", AiSorting.System, AiSorting.Prompt(areas, batch, c.In.IncludeNotes == true), c.Ct);      // counts the call first; a failed call counts too
                    if (!answer.Ok) { aiStatus = answer.Error!.Code == AiCodes.Limit ? "limit" : "unavailable"; break; }
                    foreach (var (i, p) in AiSorting.Parse(answer.Value, batch.Length, areas)) proposals[batch[i].Id] = p;     // a task the answer did not cover keeps its rule proposal
                    aiStatus = "ok";
                }
        }
        foreach (var r in rows) { var p = proposals[r.Id]; await imports.SaveProposalAsync(me, r.Id, p.Area, p.Minutes, p.Due, p.Priority, p.MadeBy, p.Reason, c.Ct); }
        if (rows.Count > 0) c.Wrote();
        return new ProposeResult(rows.Count, aiStatus, proposals.Values.Count(p => p.MadeBy == "ai"));
    }
}

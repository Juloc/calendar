using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Plans;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>Pause, resume, delete and change of a routine, each with its undo (ARCHITECTURE.md 4.9), and the migrations on filled databases.</summary>
public class RoutineUndoTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);

    private static Task<List<string>> Snapshot(PlanWorld w) => w.Db.Data.QueryAsync("""
        select concat_ws('|', id, starts_at, ends_at, state, pinned, deleted_at is null, title, routine_id) from entry where origin = 'routine' order by id
        """, r => r.GetString(0), Ct);
    private static Task<string?> Stored(PlanWorld w, Guid id) => w.Db.Data.ScalarAsync<string?>("select (to_jsonb(r) - 'removed_run' - 'changed_from' - 'revision')::text from routine r where id = $1", Ct, id);

    private static async Task<RoutineChange> Now(PlanWorld w, Guid id) => new(id, await w.Db.Data.ScalarAsync<int>("select revision from routine where id = $1", Ct, id));

    private static async Task<(PlanWorld W, Guid Id)> PlannedAsync()
    {
        var w = await PlanWorld.StartAsync();
        var id = (await w.AddRoutine(w.Anna, PlanWorld.Walk() with { Colour = 4 })).Id;
        await w.Run(w.Anna);
        return (w, id);
    }

    [Fact]
    public async Task A_delete_takes_the_blocks_ahead_and_the_undo_brings_everything_back_as_it_was()
    {
        var (w, id) = await PlannedAsync();
        await using var _ = w;
        var (before, row) = (await Snapshot(w), await Stored(w, id));
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<DeleteRoutine>(), id)).Error!.Kind);
        var revision = Ok(await w.Anna.Run(w.Svc<ReadRoutines>(), new None())).Single().Routine.Revision;
        Ok(await w.Anna.Run(w.Svc<DeleteRoutine>(), id));
        var gone = await Now(w, id);
        Assert.Equal(revision + 1, gone.Mark);          // what the page offers the undo with
        Assert.Empty(Ok(await w.Anna.Run(w.Svc<ReadRoutines>(), new None())));
        Assert.NotEqual(before, await Snapshot(w));
        Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<DeleteRoutine>(), id)).Error!.Kind);
        var run = (await w.Run(w.Anna));
        Assert.Equal(0, run.Created);          // a set aside routine is not laid

        // taking the run back on the Changes page does not bring blocks of a deleted routine
        var removal = await w.Db.Data.ScalarAsync<Guid>("select removed_run from routine where id = $1", Ct, id);
        Assert.Equal(0, Ok(await w.Anna.Run(w.Svc<UndoRun>(), removal)).Undone);
        await w.Db.Data.ExecAsync("update plan_run set undone_at = null where id = $1", Ct, removal);
        await w.Db.Data.ExecAsync("update plan_change set undone = false where run_id = $1", Ct, removal);

        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoDeleteRoutine>(), gone)).Error!.Kind);
        Ok(await w.Anna.Run(w.Svc<UndoDeleteRoutine>(), gone));
        Assert.Equal(before, await Snapshot(w));
        Assert.Equal(row, await Stored(w, id));
        Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<UndoDeleteRoutine>(), gone)).Error!.Kind);
        Ok(await w.Anna.Run(w.Svc<DeleteRoutine>(), id));          // deleted again: the old offer is not for this delete
        Assert.Equal("routine.changed_since", (await w.Anna.Run(w.Svc<UndoDeleteRoutine>(), gone)).Error!.Code);
    }

    [Fact]
    public async Task A_deleted_routine_leaves_after_thirty_days_and_is_then_gone_for_good()
    {
        var (w, id) = await PlannedAsync();
        await using var _ = w;
        Ok(await w.Anna.Run(w.Svc<DeleteRoutine>(), id));
        var gone = await Now(w, id);
        await w.Db.Data.ExecAsync("update routine set deleted_at = now() - interval '31 days'", Ct);
        Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<UndoDeleteRoutine>(), gone)).Error!.Kind);
        Assert.Contains("routine", w.App.Services.GetRequiredService<Base.Web.BinTables>().Names);
        await Bin.PurgeAsync(w.Db.Data, "routine", DateTimeOffset.UtcNow, Ct);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from routine", Ct));
    }

    [Fact]
    public async Task A_pause_takes_the_blocks_ahead_and_its_undo_and_a_resume_work()
    {
        var (w, id) = await PlannedAsync();
        await using var _ = w;
        var before = await Snapshot(w);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<PauseRoutine>(), id)).Error!.Kind);
        var paused = new RoutineChange(id, Ok(await w.Anna.Run(w.Svc<PauseRoutine>(), id)));
        Assert.Equal(0, Ok(await w.Anna.Run(w.Svc<PauseRoutine>(), id)));          // paused already: nothing to offer
        Assert.False(Ok(await w.Anna.Run(w.Svc<ReadRoutines>(), new None())).Single().Routine.Active);
        Assert.NotEqual(before, await Snapshot(w));
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoPauseRoutine>(), paused)).Error!.Kind);
        Ok(await w.Anna.Run(w.Svc<UndoPauseRoutine>(), paused));
        Assert.Equal(before, await Snapshot(w));
        Assert.Equal("calendar.already_undone", (await w.Anna.Run(w.Svc<UndoPauseRoutine>(), paused)).Error!.Code);

        Ok(await w.Anna.Run(w.Svc<PauseRoutine>(), id));
        Assert.Equal("routine.changed_since", (await w.Anna.Run(w.Svc<UndoPauseRoutine>(), paused)).Error!.Code);          // the offer of the first pause does not resume the second
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<ResumeRoutine>(), id)).Error!.Kind);
        var resumed = new RoutineChange(id, Ok(await w.Anna.Run(w.Svc<ResumeRoutine>(), id)));
        Assert.True((await w.Run(w.Anna)).Created > 0);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoResumeRoutine>(), resumed)).Error!.Kind);
        Ok(await w.Anna.Run(w.Svc<UndoResumeRoutine>(), resumed));
        Assert.False(Ok(await w.Anna.Run(w.Svc<ReadRoutines>(), new None())).Single().Routine.Active);
        Assert.Equal("calendar.already_undone", (await w.Anna.Run(w.Svc<UndoResumeRoutine>(), resumed)).Error!.Code);
    }

    [Fact]
    public async Task A_change_is_taken_back_value_for_value_once()
    {
        var (w, id) = await PlannedAsync();
        await using var _ = w;
        var row = await Stored(w, id);
        var change = new RoutineRequest("Run (example)", "break", 20, "week", 2, 3, "07:00", "09:00", false, 15, 60, 1, false, "2027-01-01", "2027-02-01", Colour: null, Icon: "star", SetMark: true);
        var made = new RoutineChange(id, Ok(await w.Anna.Run(w.Svc<UpdateRoutine>(), new UpdateRoutineInput(id, change with { Flexible = true, PerPeriod = "day", Times = 1 }))).Revision);
        Assert.NotEqual(row, await Stored(w, id));
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoUpdateRoutine>(), made)).Error!.Kind);
        Ok(await w.Anna.Run(w.Svc<UndoUpdateRoutine>(), made));
        Assert.Equal(row, await Stored(w, id));
        Assert.Equal("calendar.already_undone", (await w.Anna.Run(w.Svc<UndoUpdateRoutine>(), made)).Error!.Code);
    }

    [Theory]
    [InlineData("change")]
    [InlineData("pause")]
    public async Task The_undo_of_a_change_does_nothing_once_the_routine_was_changed_again(string then)
    {
        var (w, id) = await PlannedAsync();
        await using var _ = w;
        var first = new RoutineChange(id, Ok(await w.Anna.Run(w.Svc<UpdateRoutine>(), new UpdateRoutineInput(id, PlanWorld.Walk("Run (example)")))).Revision);
        if (then == "change") Ok(await w.Anna.Run(w.Svc<UpdateRoutine>(), new UpdateRoutineInput(id, PlanWorld.Walk("Swim (example)"))));
        else Ok(await w.Anna.Run(w.Svc<PauseRoutine>(), id));
        var row = await Stored(w, id);
        Assert.Equal("routine.changed_since", (await w.Anna.Run(w.Svc<UndoUpdateRoutine>(), first)).Error!.Code);
        Assert.Equal(row, await Stored(w, id));          // still paused, or still the second change
    }

    [Theory]
    [InlineData("017")]          // the database of 1.0.0
    [InlineData("040")]          // the database of dev before this
    public async Task The_migrations_run_on_a_filled_database(string cut)
    {
        await using var db = await TestDb.CreateAsync();
        var app = MigrationSet.FromAssembly(typeof(Program).Assembly, "app");
        MigrationSet[] Sets(Func<Migration, bool> keep) => [Base.Accounts.AccountsModule.Migrations, Base.Web.BaseApp.Migrations, MigrationSet.From("app", [.. app.Scripts.Where(keep)])];
        await new Migrator(db.Data, Sets(m => string.CompareOrdinal(Path.GetFileName(m.Id), cut) < 0)).RunAsync(Ct);
        Guid user = Guid.CreateVersion7(), routine = Guid.CreateVersion7(), skipped = Guid.CreateVersion7(), done = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into users (id, name, password_hash, totp_secret, totp_confirmed, roles) values ($1, 'anna', 'x', 'x', true, '{member}')", Ct, user);
        await db.Data.ExecAsync("insert into routine (id, user_id, title, minutes, window_from, window_to) values ($1, $2, 'Walk (example)', 30, '12:00', '18:00')", Ct, routine, user);
        foreach (var (id, state, key) in new[] { (skipped, "skipped", "a"), (done, "done", "b") })
            await db.Data.ExecAsync("insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, routine_id, plan_key, state) values ($1, $2, 'routine', 'routine', 'Walk (example)', now() - interval '2 days', now() - interval '2 days' + interval '30 minutes', 'UTC', $3, $4, $5)",
                Ct, id, user, routine, key, state);

        await new Migrator(db.Data, Sets(_ => true)).RunAsync(Ct);
        Assert.True(await db.Data.ScalarAsync<bool>("select lapsed from entry where id = $1", Ct, skipped));
        Assert.False(await db.Data.ScalarAsync<bool>("select lapsed from entry where id = $1", Ct, done));
        using var server = new TestApp(db);
        var store = server.Services.GetRequiredService<RoutineStore>();
        var row = Assert.Single(await store.ListAsync(user, ct: Ct));
        Assert.Equal((null, null), (row.Colour, row.Icon));
        await server.Services.GetRequiredService<PlanService>().RunAsync(user, "person", Ct);
    }
}

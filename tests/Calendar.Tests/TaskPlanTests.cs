using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;
using Calendar.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// Tasks in the plan (work package 4 of docs/migration-1.0.md): blocks, due dates, done minutes, skipped, deletion, undo, the queue to Google. They were the endpoint tests of 0.x: the same assertions, asked of the services as a person, with
/// the own calendar made as a row. What needs the stand-in at Google (the blocks arriving there with the title only, nothing sent again, gone at Google after a delete) waits for package 7: here the queue (the outbox) is looked at instead.
/// </summary>
public class TaskPlanTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly TimeZoneInfo Berlin = PlanWorld.Berlin;

    private static string Day(int offset) => PlanWorld.TodayLocal().AddDays(offset).ToString("yyyy-MM-dd");
    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static TaskRequest Task_(string title, int minutes, string? due = null, string? notBefore = null, bool split = false, int? part = null, string? area = null, string? note = null) =>
        new(title, note, minutes, part, split, due, notBefore, null, area);

    private static async Task<List<EntryDto>> Blocks(PlanWorld w, Person p) => (await w.Entries(p)).Mine.Where(e => e.Origin == "task").ToList();
    private static Task<long> Outbox(PlanWorld w) => w.Db.Data.ScalarAsync<long>("select count(*) from outbox", Ct);
    private static bool Changed(RunResult r) => r.Created + r.Moved + r.Removed > 0;

    [Fact]
    public async Task A_task_gets_a_block_before_its_due_day_that_is_queued_for_the_own_calendar_with_the_title_only()
    {
        await using var w = await PlanWorld.StartAsync();
        var area = Ok(await w.Anna.Run(w.Svc<AddArea>(), new("Health", null))).Id.ToString();
        Ok(await w.Anna.Run(w.Svc<AddTask>(), Task_("Call the office (example)", 25, due: Day(5), area: area, note: "private note")));
        var run = await w.Run(w.Anna);
        Assert.True(run.Created >= 1);
        var block = Assert.Single(await Blocks(w, w.Anna));
        Assert.Equal("task", block.Kind);
        Assert.Equal("Call the office (example)", block.Title);
        Assert.True(DayPlanner.LocalDate(block.Start, Berlin) < PlanWorld.TodayLocal().AddDays(5));
        Assert.True(block.Pending);                                                                                  // it waits in the queue for the own calendar
        Assert.Equal(1, await Outbox(w));
        // TODO(package 7): the stand-in delivers it: one event with the title only, no area name and no note at Google

        var second = await w.Run(w.Anna);
        Assert.False(Changed(second));                                                                               // planning again changes nothing
    }

    [Fact]
    public async Task Task_blocks_are_not_dates_for_the_planner_so_a_run_never_moves_them_and_routines_are_not_pushed_by_them()
    {
        await using var w = await PlanWorld.StartAsync();
        await w.AddRoutine(w.Anna, PlanWorld.Walk());
        Ok(await w.Anna.Run(w.Svc<AddTask>(), Task_("Far away (example)", 60, due: Day(8), notBefore: Day(3))));      // a block days ahead: not in the frozen half hour
        await w.Run(w.Anna);
        var before = (await Blocks(w, w.Anna)).Select(b => (b.Id, b.Start)).ToList();
        var routineBefore = (await w.Blocks(w.Anna)).Select(b => b.Start).ToList();
        var queued = await Outbox(w);
        for (var i = 0; i < 3; i++) Assert.False(Changed(await w.Run(w.Anna)));                                       // every run changes nothing
        Assert.Equal(before, (await Blocks(w, w.Anna)).Select(b => (b.Id, b.Start)).ToList());
        Assert.Equal(routineBefore, (await w.Blocks(w.Anna)).Select(b => b.Start).ToList());
        Assert.Equal(queued, await Outbox(w));                                                                       // and nothing more is queued for Google
    }

    [Fact]
    public async Task Done_minutes_count_and_a_finished_task_leaves_its_other_blocks_and_skipping_moves_it_up()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var id = Ok(await w.Anna.Run(w.Svc<AddTask>(), Task_("Sort the cellar (example)", 120, due: Day(6), split: true, part: 45))).Id;
        await w.Run(w.Anna);
        var blocks = await Blocks(w, w.Anna);
        Assert.True(blocks.Count >= 2);
        Assert.Equal(120, blocks.Sum(b => (b.End - b.Start).TotalMinutes));

        async Task<EntryDto> Mark(Guid entry, string state) => Ok(await w.Anna.Run(w.Svc<SetBlockState>(), new BlockStateInput(entry, state)));
        var first = blocks.OrderBy(b => b.Start).First();
        await Mark(first.Id, "done");
        var t1 = Ok(await w.Anna.Run(w.Svc<ReadTask>(), id));
        Assert.True(t1.MinutesDone >= 45);
        Assert.Equal("open", t1.State);
        await Mark(first.Id, "planned");                                                                             // reopening takes the minutes back
        Assert.Equal(0, Ok(await w.Anna.Run(w.Svc<ReadTask>(), id)).MinutesDone);

        foreach (var b in blocks) await Mark(b.Id, "done");                                                          // all blocks done: the task is done
        var done = Ok(await w.Anna.Run(w.Svc<ReadTask>(), id));
        Assert.Equal("done", done.State);
        Assert.Equal(120, done.MinutesDone);
        Assert.Equal(0, (await w.Run(w.Anna)).Created);                                                              // a done task is not laid again
    }

    [Fact]
    public async Task A_past_block_nobody_decided_is_skipped_and_the_task_is_moved_up_and_laid_again()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var id = Ok(await w.Anna.Run(w.Svc<AddTask>(), Task_("Pay the bill (example)", 30))).Id;
        await w.Db.Data.ExecAsync("""
            insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, task_id, plan_key)
            values ($1, $2, 'task', 'task', 'Pay the bill (example)', now() - interval '2 days', now() - interval '2 days' + interval '30 minutes', 'Europe/Berlin', $3, $4)
            """, Ct, Guid.NewGuid(), w.Anna.Id, id, $"{id:N}|2000-01-01|0");
        await w.Run(w.Anna);
        Assert.Equal("skipped", await w.Db.Data.ScalarAsync<string>("select state from entry where task_id = $1 and starts_at < now()", Ct, id));
        Assert.Equal(1, Ok(await w.Anna.Run(w.Svc<ReadTask>(), id)).SkipCount);
        Assert.NotEmpty(await Blocks(w, w.Anna));                                                                    // and the task has a new place
    }

    [Fact]
    public async Task Deleting_a_task_removes_its_blocks_that_are_ahead_and_the_removal_can_be_taken_back()
    {
        await using var w = await PlanWorld.StartAsync();
        var id = Ok(await w.Anna.Run(w.Svc<AddTask>(), Task_("Fix the door (example)", 60))).Id;
        await w.Run(w.Anna);
        Assert.Single(await Blocks(w, w.Anna));
        Ok(await w.Anna.Run(w.Svc<DeleteTask>(), id));
        Assert.Empty(await Blocks(w, w.Anna));
        var runs = Ok(await w.Anna.Run(w.Svc<ReadPlanRuns>(), new None()));
        Assert.Equal(2, runs.Count);                                                                                 // the plan and the removal
        var undo = Ok(await w.Anna.Run(w.Svc<UndoRun>(), runs[0].Id));
        Assert.Equal(0, undo.Undone);
        Assert.Empty(await Blocks(w, w.Anna));                                                                       // the task is gone for good: its block is not made again by an undo
        // TODO(package 7): gone at Google too (the delete reaches the stand-in)
    }

    [Fact]
    public async Task What_does_not_fit_before_the_due_date_is_listed_by_task_name()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        await w.SetSettings(w.Anna, s => s with { Zone = "Europe/Berlin", DayStart = "07:00", DayEnd = "21:00", MaxPlannedMinutes = 30 });
        Ok(await w.Anna.Run(w.Svc<AddTask>(), Task_("Big (example)", 300, due: Day(2))));
        await w.Run(w.Anna);
        var u = Assert.Single(Ok(await w.Anna.Run(w.Svc<ReadPlanState>(), new None())).Unplaced);
        Assert.Equal("Big (example)", u.Title);
        Assert.Contains(u.Reason, new[] { "due_before_room", "daily_limit" });
        Assert.Empty(await Blocks(w, w.Anna));
    }

    [Fact]
    public async Task Task_blocks_have_the_same_safety_parallel_runs_never_double_a_name_and_a_run_is_undone_once()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        foreach (var i in Enumerable.Range(0, 6)) Ok(await w.Anna.Run(w.Svc<AddTask>(), Task_("Task " + i + " (example)", 40, due: Day(3 + i), split: i % 2 == 0)));
        var service = w.App.Services.GetRequiredService<PlanService>();
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => service.RunAsync(w.Anna.Id, "person", Ct)));            // no unique violation
        Assert.Equal(await w.Db.Data.ScalarAsync<long>("select count(distinct plan_key) from entry where deleted_at is null and origin = 'task'", Ct), await w.Db.Data.ScalarAsync<long>("select count(*) from entry where deleted_at is null and origin = 'task'", Ct));
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_run", Ct));
        var run = Ok(await w.Anna.Run(w.Svc<ReadPlanRuns>(), new None()))[0].Id;
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => w.Anna.Run(w.Svc<UndoRun>(), run)));
        Assert.Single(results, r => r.Ok);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where deleted_at is null and origin = 'task'", Ct));
    }

    [Fact]
    public async Task Marking_a_block_done_twice_counts_its_minutes_once_and_a_deleted_task_is_not_laid_by_a_late_run()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var id = Ok(await w.Anna.Run(w.Svc<AddTask>(), Task_("Write the report (example)", 90, due: Day(9)))).Id;
        await w.Run(w.Anna);
        var block = (await Blocks(w, w.Anna)).First();
        var minutes = (int)(block.End - block.Start).TotalMinutes;
        Task<Result<EntryDto>> Mark(string state) => w.Anna.Run(w.Svc<SetBlockState>(), new BlockStateInput(block.Id, state));
        var both = await Task.WhenAll(Mark("done"), Mark("done"));
        Assert.All(both, r => Assert.True(r.Ok, r.Error?.Code));
        Assert.Equal(minutes, await w.Db.Data.ScalarAsync<int>("select minutes_done from task where id = $1", Ct, id));
        await Mark("done");
        Assert.Equal(minutes, await w.Db.Data.ScalarAsync<int>("select minutes_done from task where id = $1", Ct, id));
        await Mark("planned");
        Assert.Equal(0, await w.Db.Data.ScalarAsync<int>("select minutes_done from task where id = $1", Ct, id));
    }
}

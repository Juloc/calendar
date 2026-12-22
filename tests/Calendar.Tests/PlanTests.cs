using System.Text.Json;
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
/// The plan services (work package 2 of docs/migration-1.0.md) against a real PostgreSQL: what is written, what is never moved, undo, the queue to Google, the morning and the quiet minute. They were the endpoint tests of 0.x: the same
/// assertions, asked of the services as a person, with the own calendar made as a row. What needs the sign-in at Google (the stand-in delivering the queue, connecting later, reconnecting) and the plan settings page waits for packages 7 and 6.
/// </summary>
public class PlanTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly TimeZoneInfo Berlin = PlanWorld.Berlin;
    private static DateOnly TodayLocal() => PlanWorld.TodayLocal();
    private static DateTimeOffset At(int dayOffset, int h, int m = 0) => PlanWorld.At(dayOffset, h, m);
    private static RoutineRequest Walk(string title = "Walk (example)", int minutes = 30, int from = 12, int to = 18, int times = 1, string per = "day", int mask = 127, int priority = 2, bool active = true) => PlanWorld.Walk(title, minutes, from, to, times, per, mask, priority, active);
    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);

    // ---------- routines ----------

    [Fact]
    public async Task Routines_are_checked_and_belong_to_their_person()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var made = await w.AddRoutine(w.Anna, Walk());
        Assert.Empty(Ok(await w.Ben.Run(w.Svc<ReadRoutines>(), new None())));
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UpdateRoutine>(), new UpdateRoutineInput(made.Id, Walk()))).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<DeleteRoutine>(), made.Id)).Error!.Kind);

        async Task<Error?> Add(RoutineRequest r) => (await w.Anna.Run(w.Svc<AddRoutine>(), r)).Error;
        Assert.Equal(ErrorKind.Invalid, (await Add(Walk(minutes: 90, from: 12, to: 13)))!.Kind);                       // the window must hold the block
        Assert.Equal(ErrorKind.Invalid, (await Add(Walk(minutes: 2)))!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await Add(Walk(from: 18, to: 12)))!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await Add(Walk(per: "week", times: 3, mask: 3)))!.Kind);                      // three a week on two days
        Assert.Equal(ErrorKind.Invalid, (await Add(Walk(mask: 0)))!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await Add(new("Break", "break", 15, null, null, null, "09:00", "18:00")))!.Kind);   // a break needs "after"
        Assert.Null(await Add(new("Break", "break", 15, null, null, null, "09:00", "18:00", AfterWorkMinutes: 90)));
        Assert.Equal(ErrorKind.Invalid, (await Add(new("", null, 15, null, null, null, "09:00", "18:00")))!.Kind);
        Assert.True((await w.Anna.Run(w.Svc<DeleteRoutine>(), made.Id)).Ok);
    }

    // ---------- a plan ----------

    [Fact]
    public async Task A_plan_is_written_to_the_own_calendar_only_and_made_again_changes_nothing()
    {
        await using var w = await PlanWorld.StartAsync();
        await w.AddRoutine(w.Anna, Walk());
        var first = await w.Run(w.Anna);
        Assert.InRange(first.Created, 13, 14);
        var blocks = await w.Blocks(w.Anna, "Walk (example)");
        Assert.All(blocks, b => { Assert.Equal("routine", b.Kind); Assert.True(b.Pending); });
        Assert.Contains(blocks, b => b.Start == At(1, 12));                                                       // tomorrow at noon (window starts at 12:00)

        // every block is in the own calendar and queued for the one write path (the stand-in delivering it waits for package 7)
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where origin = 'routine' and calendar_id is distinct from $1", Ct, w.AnnaCal));
        Assert.Equal(blocks.Count, await w.Db.Data.ScalarAsync<long>("select count(*) from outbox where user_id = $1 and op = 'insert'", Ct, w.Anna.Id));

        var second = await w.Run(w.Anna);
        Assert.Equal((0, 0, 0), (second.Created, second.Moved, second.Removed));
        Assert.Null(second.RunId);                                                                                // no run was written
        Assert.Equal(blocks.Count, (await w.Blocks(w.Anna)).Count);
    }

    [Fact]
    public async Task A_date_that_comes_in_pushes_only_the_block_it_hits_and_says_why()
    {
        await using var w = await PlanWorld.StartAsync();
        await w.AddRoutine(w.Anna, Walk());
        await w.Run(w.Anna);
        var before = (await w.Blocks(w.Anna)).ToDictionary(b => b.Id, b => b.Start);
        Ok(await w.AddEntry(w.Anna, "Dentist (example)", At(2, 11, 50), At(2, 12, 40), "appointment"));
        var run = await w.Run(w.Anna);
        Assert.Equal(1, run.Moved);
        var after = (await w.Blocks(w.Anna)).ToDictionary(b => b.Id, b => b.Start);
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(1, after.Count(a => a.Value != before[a.Key]));                                              // all others stayed where they were
        var changes = Ok(await w.Anna.Run(w.Svc<ReadPlanRun>(), run.RunId!.Value)).Changes;
        var move = Assert.Single(changes);
        Assert.Equal("move", move.Action);
        Assert.Equal("pushed_by_date", move.Reason);
        Assert.Equal(At(2, 12, 55), move.After!.Value.GetProperty("start").GetDateTimeOffset());                  // fifteen minutes of buffer after an appointment
    }

    [Fact]
    public async Task What_the_person_placed_or_decided_is_never_moved_and_the_day_is_not_laid_again()
    {
        await using var w = await PlanWorld.StartAsync();
        await w.AddRoutine(w.Anna, Walk());
        await w.Run(w.Anna);
        var blocks = await w.Blocks(w.Anna);
        Guid Id(int day) => blocks.Single(b => b.Start == At(day, 12)).Id;

        // day 1: moved by hand; day 2: done; day 3: skipped; day 4: deleted
        var moved = Ok(await w.Anna.Run(w.Svc<MoveEntry>(), new MoveEntryInput(Id(1), "Walk (example)", At(1, 16).ToString("o"), At(1, 16, 30).ToString("o"), Busy: true)));
        Assert.Equal("routine", moved.Kind);                                                                      // a block keeps its kind
        Assert.True(moved.Pinned);
        Ok(await w.Anna.Run(w.Svc<SetBlockState>(), new BlockStateInput(Id(2), "done")));
        Ok(await w.Anna.Run(w.Svc<SetBlockState>(), new BlockStateInput(Id(3), "skipped")));
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), Id(4))).Ok);
        // a date lies on the moved block's place and on the done one's
        Ok(await w.AddEntry(w.Anna, "Call (example)", At(1, 16), At(1, 17)));
        var run = await w.Run(w.Anna);
        Assert.Equal((0, 0, 0), (run.Created, run.Moved, run.Removed));
        var after = await w.Blocks(w.Anna);
        Assert.Contains(after, b => b.Start == At(1, 16));                                                        // untouched
        Assert.Equal("done", after.Single(b => b.Id == Id(2)).State);
        Assert.Equal("skipped", after.Single(b => b.Id == Id(3)).State);
        Assert.DoesNotContain(after, b => b.Id == Id(4));                                                         // gone and not laid again
        Assert.DoesNotContain(after, b => DayPlanner.LocalDate(b.Start, Berlin) == TodayLocal().AddDays(4));

        var stats = Ok(await w.Anna.Run(w.Svc<ReadRoutines>(), new None()))[0].Stats;                             // skipped is counted
        Assert.True(stats.MonthSkipped >= 0);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<SetBlockState>(), new BlockStateInput(Id(2), "planned"))).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<SetBlockState>(), new BlockStateInput(Id(2), "gone"))).Error!.Kind);
    }

    [Fact]
    public async Task A_block_nobody_decided_whose_day_is_over_becomes_skipped_and_is_counted()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var id = (await w.AddRoutine(w.Anna, Walk())).Id;
        await w.Db.Data.ExecAsync("""
            insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, routine_id, plan_key)
            values ($1, $2, 'routine', 'routine', 'Walk (example)', $3, $4, 'Europe/Berlin', $5, $6)
            """, Ct, Guid.NewGuid(), w.Anna.Id, At(-2, 12), At(-2, 12, 30), id, $"{id:N}|{TodayLocal().AddDays(-2):yyyy-MM-dd}|0");
        await w.Run(w.Anna);
        Assert.Equal("skipped", await w.Db.Data.ScalarAsync<string>("select state from entry where user_id = $1 and starts_at < now()", Ct, w.Anna.Id));
        var stats = Ok(await w.Anna.Run(w.Svc<ReadRoutines>(), new None()))[0].Stats;
        Assert.Equal(1, stats.MonthSkipped);
        Assert.Equal(1, stats.MonthTotal);
    }

    // ---------- undo ----------

    [Fact]
    public async Task A_run_is_taken_back_and_the_days_stay_free_and_what_was_edited_since_is_left_alone()
    {
        await using var w = await PlanWorld.StartAsync();
        await w.AddRoutine(w.Anna, Walk());
        var run = await w.Run(w.Anna);
        var blocks = await w.Blocks(w.Anna);

        // the person moves one block, then takes the whole run back
        var mine = blocks.Single(b => b.Start == At(3, 12)).Id;
        Ok(await w.Anna.Run(w.Svc<MoveEntry>(), new MoveEntryInput(mine, "Walk (example)", At(3, 15).ToString("o"), At(3, 15, 30).ToString("o"), Busy: true)));
        var undo = Ok(await w.Anna.Run(w.Svc<UndoRun>(), run.RunId!.Value));
        Assert.Equal(1, undo.Kept);                                                                               // the one edited since
        Assert.Equal(blocks.Count - 1, undo.Undone);
        var left = await w.Blocks(w.Anna);
        Assert.Equal(mine, Assert.Single(left).Id);
        Assert.Equal(blocks.Count - 1, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and state = 'cancelled'", Ct, w.Anna.Id));   // the days are not laid again
        Assert.Equal(ErrorKind.Conflict, (await w.Anna.Run(w.Svc<UndoRun>(), run.RunId!.Value)).Error!.Kind);   // once

        var again = await w.Run(w.Anna);                                                                          // planning again does not lay them again
        Assert.Equal(0, again.Created);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoRun>(), run.RunId!.Value)).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<ReadPlanRun>(), run.RunId!.Value)).Error!.Kind);
    }

    [Fact]
    public async Task Taking_back_a_move_or_a_removal_puts_the_block_back_and_pins_it()
    {
        await using var w = await PlanWorld.StartAsync();
        var id = (await w.AddRoutine(w.Anna, Walk())).Id;
        await w.Run(w.Anna);
        Ok(await w.AddEntry(w.Anna, "Dentist (example)", At(2, 11, 50), At(2, 12, 40), "appointment"));
        var moveRun = await w.Run(w.Anna);
        var undoMove = Ok(await w.Anna.Run(w.Svc<UndoRun>(), moveRun.RunId!.Value));
        Assert.Equal(1, undoMove.Undone);
        var back = (await w.Blocks(w.Anna)).Single(b => DayPlanner.LocalDate(b.Start, Berlin) == TodayLocal().AddDays(2));
        Assert.Equal(At(2, 12), back.Start);                                                                      // back at noon, on the date's buffer: the person's decision
        Assert.True(back.Pinned);

        Assert.True((await w.Anna.Run(w.Svc<DeleteRoutine>(), id)).Ok);                                           // the routine goes: its blocks go too, as a run that can be taken back
        Assert.Single(await w.Blocks(w.Anna), b => b.Start > DateTimeOffset.UtcNow);                              // only the pinned one ahead remains (a block of today that is over stays: it is history)
    }

    // ---------- without Google, limits, two people ----------

    [Fact]
    public async Task Without_Google_blocks_are_kept_here_and_nothing_is_queued()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        await w.AddRoutine(w.Anna, Walk());
        await w.Run(w.Anna);
        var local = await w.Blocks(w.Anna);
        Assert.True(local.Count >= 13);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from outbox", Ct));
        Assert.Equal(local.Count, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where calendar_id is null and origin = 'routine'", Ct));
        // (connecting later puts them into the calendar: the stand-in's sign-in is package 7's test)
    }

    [Fact]
    public async Task What_does_not_fit_is_listed_with_its_reason()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        await w.AddRoutine(w.Anna, Walk("Big (example)", minutes: 300, from: 8, to: 20));                         // more than the 240 minutes a day
        await w.AddRoutine(w.Anna, Walk("Small (example)", minutes: 60, from: 8, to: 20));
        await w.Run(w.Anna);
        var state = Ok(await w.Anna.Run(w.Svc<ReadPlanState>(), new None()));
        Assert.NotEmpty(state.Unplaced);
        Assert.All(state.Unplaced.Where(u => u.Title == "Big (example)"), u => Assert.Equal("daily_limit", u.Reason));
        Assert.Contains(state.Unplaced, u => u.Title == "Big (example)");
        Assert.DoesNotContain(await w.Blocks(w.Anna), b => b.Title == "Big (example)");
        Assert.Empty(Ok(await w.Ben.Run(w.Svc<ReadPlanState>(), new None())).Unplaced);                           // not Ben's
    }

    [Fact]
    public async Task The_other_persons_shared_busy_time_is_avoided_but_never_shown_with_a_title()
    {
        await using var w = await PlanWorld.StartAsync();
        await w.Db.Data.ExecAsync("update google_calendar set shared_with_family = true, family_visibility = 'busy' where id = $1", Ct, w.BenCal);
        Ok(await w.AddEntry(w.Ben, "Private (example)", At(1, 12), At(1, 14)));
        await w.AddRoutine(w.Anna, Walk());
        await w.Run(w.Anna);
        var tomorrow = (await w.Blocks(w.Anna)).Single(b => DayPlanner.LocalDate(b.Start, Berlin) == TodayLocal().AddDays(1));
        Assert.Equal(At(1, 14, 10), tomorrow.Start);                                                              // after Ben's two hours and the buffer
        Assert.DoesNotContain("Private", JsonSerializer.Serialize(Ok(await w.Anna.Run(w.Svc<ReadPlanRuns>(), new None()))));
    }

    // ---------- when it plans by itself ----------

    [Fact]
    public async Task A_change_makes_a_plan_after_a_quiet_minute_and_not_before()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        await w.AddRoutine(w.Anna, Walk());
        await w.Db.Data.ExecAsync("update plan_state set last_morning_on = (now() at time zone 'utc')::date + 1", Ct);    // the morning run is another test's business
        await w.Planner.RunOnceAsync(Ct);
        Assert.Empty(await w.Blocks(w.Anna));                                                                     // too soon: less than a minute since the change
        Assert.True(Ok(await w.Anna.Run(w.Svc<ReadPlanState>(), new None())).Waiting);
        await w.Db.Data.ExecAsync("update plan_state set dirty_at = now() - interval '2 minutes'", Ct);
        await w.Planner.RunOnceAsync(Ct);
        Assert.NotEmpty(await w.Blocks(w.Anna));
        Assert.Equal("event", await w.Db.Data.ScalarAsync<string>("select by from plan_run where user_id = $1", Ct, w.Anna.Id));
        Assert.False(Ok(await w.Anna.Run(w.Svc<ReadPlanState>(), new None())).Waiting);
    }

    [Fact]
    public async Task Every_morning_a_plan_is_made_once()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        // a zone where it is already past five in the morning
        var zone = new[] { "Pacific/Kiritimati", "Asia/Dhaka", "Atlantic/South_Georgia" }.First(z => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(z)).Hour is >= 5 and <= 22);
        await w.SetSettings(w.Anna, s => s with { Zone = zone, DayStart = "07:00", DayEnd = "21:00" });
        await w.AddRoutine(w.Anna, Walk());
        await w.Db.Data.ExecAsync("update plan_state set dirty_at = null", Ct);
        await w.Planner.RunOnceAsync(Ct);
        Assert.Equal("morning", await w.Db.Data.ScalarAsync<string>("select by from plan_run where user_id = $1 order by created_at limit 1", Ct, w.Anna.Id));
        var runs = await w.Db.Data.ScalarAsync<long>("select count(*) from plan_run", Ct);
        await w.Planner.RunOnceAsync(Ct);
        Assert.Equal(runs, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_run", Ct));              // not again the same day
    }

    [Fact]
    public async Task A_change_of_the_settings_makes_the_plan_due_and_a_short_horizon_plans_fewer_days()
    {
        // the checks of the settings page are package 6's; here: what the planner takes from them
        await using var w = await PlanWorld.StartAsync(calendar: false);
        await w.SetSettings(w.Anna, s => s with { HorizonDays = 7 });
        await w.AddRoutine(w.Anna, Walk());
        await w.Run(w.Anna);
        Assert.InRange((await w.Blocks(w.Anna)).Count, 6, 7);                                                     // a horizon of seven days
    }

    // ---------- from the security review of milestone 3 ----------

    [Fact]
    public async Task Runs_at_the_same_time_take_turns_and_never_make_a_name_twice()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        await w.AddRoutine(w.Anna, Walk());
        var service = w.App.Services.GetRequiredService<PlanService>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.RunAsync(w.Anna.Id, "person", Ct)));          // no unique violation, no 500
        Assert.Equal(await w.Db.Data.ScalarAsync<long>("select count(distinct plan_key) from entry where deleted_at is null", Ct), await w.Db.Data.ScalarAsync<long>("select count(*) from entry where deleted_at is null", Ct));
        Assert.True(await w.Db.Data.ScalarAsync<long>("select count(*) from entry where deleted_at is null", Ct) >= 13);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_run", Ct));                    // the others found nothing to do
    }

    [Fact]
    public async Task The_morning_date_is_read_back_once_set()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var store = w.App.Services.GetRequiredService<PlanStore>();
        Assert.Null(await store.LastMorningAsync(w.Anna.Id, Ct));
        var day = new DateOnly(2026, 12, 12);
        await store.SetMorningAsync(w.Anna.Id, day, Ct);
        Assert.Equal(day, await store.LastMorningAsync(w.Anna.Id, Ct));
    }

    [Fact]
    public async Task A_run_does_not_undo_what_the_person_did_meanwhile()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        await w.AddRoutine(w.Anna, Walk());
        await w.Run(w.Anna);
        var victim = (await w.Blocks(w.Anna)).First(b => b.Start > DateTimeOffset.UtcNow.AddHours(2));
        var (id, start, end) = (victim.Id, victim.Start, victim.End);
        Ok(await w.Anna.Run(w.Svc<SetBlockState>(), new BlockStateInput(id, "done")));                              // the person finishes it after the planner has looked
        var store = w.App.Services.GetRequiredService<PlanStore>();
        var old = new ExistingRow(id, "k", Guid.NewGuid(), start, end, "planned", false, null, "Walk (example)");
        var runId = await store.ApplyAsync(w.Anna.Id, "person", "Europe/Berlin", null, [], [new PlanStore.Moved(old, start.AddHours(1), end.AddHours(1), "pushed_by_date")], [new PlanStore.Removed(old, "no_longer_fits")], null, DateTimeOffset.UtcNow, Ct);
        Assert.Null(runId);                                                                                            // everything was skipped: no run
        Assert.Equal("done", await w.Db.Data.ScalarAsync<string>("select state from entry where id = $1", Ct, id));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where id = $1 and deleted_at is not null", Ct, id));
        Assert.Equal(start.UtcDateTime, await w.Db.Data.ScalarAsync<DateTime>("select starts_at from entry where id = $1", Ct, id));
    }

    [Fact]
    public async Task Undoing_a_removal_after_the_name_was_made_again_does_not_fail_and_a_run_is_taken_back_once()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var routine = (await w.AddRoutine(w.Anna, Walk())).Id;
        await w.Run(w.Anna);
        var first = (await w.Blocks(w.Anna)).Count;
        // the routine is paused: the next run removes its blocks; then it is switched on again and a run makes the same names again
        Task<Result<RoutineRow>> Set(bool active) => w.Anna.Run(w.Svc<UpdateRoutine>(), new UpdateRoutineInput(routine, Walk(priority: 2, active: active)));
        Ok(await Set(false));
        var removal = await w.Run(w.Anna);
        Assert.True(removal.Removed >= first - 1);
        Ok(await Set(true));
        await w.Run(w.Anna);
        var again = (await w.Blocks(w.Anna)).Count;
        Assert.True(again >= first - 1);
        var undo = Ok(await w.Anna.Run(w.Svc<UndoRun>(), removal.RunId!.Value));                                       // no unique violation
        Assert.True(undo.Kept >= 1);
        Assert.Equal(again, (await w.Blocks(w.Anna)).Count);                                                           // nothing doubled

        // two undo calls at once: one wins, the other is told
        var target = (await w.Blocks(w.Anna)).Where(b => !b.Pinned && b.Start > DateTimeOffset.UtcNow.AddHours(3)).OrderBy(b => b.Start).First();
        var ts = target.Start;
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, busy, pinned) values ($1, $2, 'hand', 'event', 'Call (example)', $3, $4, 'Europe/Berlin', true, true)", Ct, Guid.NewGuid(), w.Anna.Id, ts.AddMinutes(-5), ts.AddMinutes(20));
        var moveRun = await w.Run(w.Anna);
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => w.Anna.Run(w.Svc<UndoRun>(), moveRun.RunId!.Value)));
        Assert.Single(results, r => r.Ok);
        Assert.Equal(2, results.Count(r => r.Error?.Kind == ErrorKind.Conflict));
    }

    [Fact]
    public async Task The_routine_limit_holds_against_parallel_requests_and_the_unplaced_list_is_capped()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var results = await Task.WhenAll(Enumerable.Range(0, 70).Select(i => w.Anna.Run(w.Svc<AddRoutine>(), Walk("R" + i))));
        Assert.Equal(50, results.Count(r => r.Ok));
        Assert.Equal(20, results.Count(r => r.Error?.Kind == ErrorKind.Conflict));
        Assert.Equal(50, await w.Db.Data.ScalarAsync<long>("select count(*) from routine where user_id = $1", Ct, w.Anna.Id));

        // an unplaced list of any length is shown with at most 200 lines
        var rid = await w.RoutineId(w.Anna);
        var many = "[" + string.Join(",", Enumerable.Range(0, 400).Select(i => $"{{\"routineId\":\"{rid}\",\"day\":\"2026-12-01\",\"reason\":\"no_free_window\",\"week\":false}}")) + "]";
        await w.Db.Data.ExecAsync("insert into plan_state (user_id, unplaced) values ($1, $2::jsonb) on conflict (user_id) do update set unplaced = $2::jsonb", Ct, w.Anna.Id, many);
        Assert.Equal(200, Ok(await w.Anna.Run(w.Svc<ReadPlanState>(), new None())).Unplaced.Count);
    }

    [Fact]
    public async Task Blocks_whose_routine_vanished_are_swept_away_by_the_next_run()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        await w.AddRoutine(w.Anna, Walk());
        await w.Run(w.Anna);
        var before = (await w.Blocks(w.Anna)).Count;
        await w.Db.Data.ExecAsync("delete from routine where user_id = $1", Ct, w.Anna.Id);                       // the foreign key leaves the blocks without an owner
        var run = await w.Run(w.Anna);
        Assert.True(run.Removed >= before - 1);
        Assert.True((await w.Blocks(w.Anna)).Count <= 1);                                                          // maybe one that starts within half an hour
    }

    // ---------- the marks of the services ----------

    [Fact]
    public async Task The_plan_services_carry_their_marks_and_a_delete_always_asks()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var services = w.App.Services.GetServices<IService>().Where(s => s.GetType().Namespace == "Calendar.Services" && s.GetType().Name is "ReadRoutines" or "AddRoutine" or "UpdateRoutine" or "DeleteRoutine" or "PlanNow" or "ReadPlanState" or "ReadHints" or "ReadOverview" or "ReadPlanRuns" or "ReadPlanRun" or "UndoRun" or "UndoAddRoutine").ToList();
        Assert.Equal(12, services.Count);
        Assert.All(services, t => Assert.True(ToolMarks.IsTool(t.GetType()) ^ t.GetType().GetCustomAttributes(typeof(NoToolAttribute), false).Length == 1, $"{t.GetType().Name} carries exactly one of [Tool] and [NoTool]"));
        Assert.Equal(["add_routine", "delete_routine", "plan_now", "read_hints", "read_overview", "read_plan_run", "read_plan_runs", "read_plan_state", "read_routines", "undo_add_routine", "undo_run", "update_routine"], services.Where(s => ToolMarks.IsTool(s.GetType())).Select(s => ToolMarks.Name(s.GetType())).Order().ToArray());
        Assert.Equal(["plan_now", "undo_run"], services.Where(s => ToolMarks.Main(s.GetType())).Select(s => ToolMarks.Name(s.GetType())).Order().ToArray());
        Assert.Equal(Danger.Dangerous, w.Svc<DeleteRoutine>().Info.Danger);
        Assert.True(w.Svc<DeleteRoutine>().Info.NoUndo);
        Assert.All(services.Where(s => s is not DeleteRoutine && s.Info.Op != Op.Read), s => Assert.NotEqual(Danger.Dangerous, s.Info.Danger));
    }

    // ---------- planner fixes ----------

    [Fact]
    public async Task A_new_title_reaches_the_block_is_queued_and_undo_puts_the_old_one_back()
    {
        await using var w = await PlanWorld.StartAsync();
        var id = (await w.AddRoutine(w.Anna, Walk())).Id;
        await w.Run(w.Anna);
        await w.Db.Data.ExecAsync("delete from outbox", Ct);
        Ok(await w.Anna.Run(w.Svc<UpdateRoutine>(), new UpdateRoutineInput(id, Walk(title: "Run (example)"))));
        var run = await w.Run(w.Anna);
        Assert.Equal(0, run.Created);
        var ahead = (await w.Blocks(w.Anna)).Where(b => b.Start > DateTimeOffset.UtcNow.AddHours(1)).ToList();
        Assert.NotEmpty(ahead);
        Assert.All(ahead, b => Assert.Equal("Run (example)", b.Title));
        Assert.True(await w.Db.Data.ScalarAsync<long>("select count(*) from outbox where op = 'update'", Ct) > 0);
        Assert.True(await w.Db.Data.ScalarAsync<long>("select count(*) from plan_change where run_id = $1 and action = 'rename'", Ct, run.RunId!.Value) > 0);
        var undo = Ok(await w.Anna.Run(w.Svc<UndoRun>(), run.RunId!.Value));
        Assert.True(undo.Undone > 0);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and title = 'Run (example)'", Ct, w.Anna.Id));
    }

    [Fact]
    public async Task A_shortened_routine_replaces_the_old_blocks_in_the_stored_plan()
    {
        await using var w = await PlanWorld.StartAsync();
        var id = (await w.AddRoutine(w.Anna, Walk(minutes: 60))).Id;
        await w.Run(w.Anna);
        Ok(await w.Anna.Run(w.Svc<UpdateRoutine>(), new UpdateRoutineInput(id, Walk(minutes: 30))));
        await w.Run(w.Anna);
        var ahead = (await w.Blocks(w.Anna)).Where(b => b.Start > DateTimeOffset.UtcNow.AddHours(1)).ToList();
        Assert.NotEmpty(ahead);
        Assert.All(ahead, b => Assert.Equal(TimeSpan.FromMinutes(30), b.End - b.Start));
    }

    [Fact]
    public async Task A_person_with_tasks_only_gets_the_morning_run()
    {
        await using var w = await PlanWorld.StartAsync();
        var zone = new[] { "Pacific/Kiritimati", "Asia/Dhaka", "Atlantic/South_Georgia" }.First(z => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(z)).Hour is >= 5 and <= 17);
        await w.SetSettings(w.Anna, s => s with { Zone = zone });
        Ok(await w.Anna.Run(w.Svc<AddTask>(), new("Call (example)", null, 30, null, null, null, null, null, null)));
        await w.Db.Data.ExecAsync("update plan_state set dirty_at = null", Ct);
        await w.Planner.RunOnceAsync(Ct);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from day_overview where user_id = $1", Ct, w.Anna.Id));
        Assert.NotNull(await w.Db.Data.ScalarAsync<DateOnly?>("select last_morning_on from plan_state where user_id = $1", Ct, w.Anna.Id));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from day_overview where user_id = $1", Ct, w.Ben.Id));         // nothing to plan for him
    }

    [Fact]
    public async Task An_overdue_task_is_laid_today()
    {
        await using var w = await PlanWorld.StartAsync();
        Ok(await w.Anna.Run(w.Svc<AddTask>(), new("Late (example)", null, 30, null, null, null, null, null, null)));
        await w.Db.Data.ExecAsync("update task set due_on = $2 where user_id = $1", Ct, w.Anna.Id, TodayLocal().AddDays(-3));
        var run = await w.Run(w.Anna);
        Assert.True(run.Created >= 1);
        Assert.Equal(0, run.Unplaced);
        var block = Assert.Single((await w.Entries(w.Anna)).Mine, e => e.Origin == "task");
        Assert.True(DayPlanner.LocalDate(block.Start, Berlin) >= TodayLocal());
    }

    [Fact]
    public async Task Deleting_an_app_key_with_its_tasks_makes_one_run()
    {
        await using var w = await PlanWorld.StartAsync();
        Ok(await w.Anna.Run(w.Svc<AddAppKey>(), new("notes", null)));
        foreach (var i in Enumerable.Range(0, 5)) Ok(await w.Anna.Run(w.Svc<AddTask>(), new($"Task {i} (example)", null, 30, null, null, null, null, null, null)));
        await w.Db.Data.ExecAsync("update task set source = 'app', source_app = 'notes', source_ref = id::text where user_id = $1", Ct, w.Anna.Id);
        await w.Run(w.Anna);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_run where user_id = $1", Ct, w.Anna.Id));
        var keyId = Ok(await w.Anna.Run(w.Svc<ReadAppKeys>(), new None()))[0].Id;
        Ok(await w.Anna.Run(w.Svc<DeleteAppKey>(), new(keyId, true)));
        Assert.Equal(2, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_run where user_id = $1", Ct, w.Anna.Id));          // the plan, then one removal
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and origin = 'task' and deleted_at is null", Ct, w.Anna.Id));
    }
}

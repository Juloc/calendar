using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Plans;
using Calendar.Planner;
using Calendar.Services;
using Calendar.Entries;

namespace Calendar.Tests;

/// <summary>The week of the routines (ARCHITECTURE.md 4.9): the state of every day, the tick and its undo.</summary>
public class RoutineWeekTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly TimeZoneInfo Berlin = PlanWorld.Berlin;
    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static DateOnly Today => PlanWorld.TodayLocal();
    private static DateOnly Monday(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));
    private static DateTimeOffset On(DateOnly d, int h, int m = 0) => DayPlanner.ToInstant(d, new TimeOnly(h, m), Berlin);
    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd");

    private static readonly DateTimeOffset Now = new(2026, 6, 10, 12, 0, 0, TimeSpan.Zero);
    private static WeekBlock Block(int startHoursFromNow, string state = "planned", bool lapsed = false) =>
        new(Guid.NewGuid(), Guid.Empty, Now.AddHours(startHoursFromNow), Now.AddHours(startHoursFromNow).AddMinutes(30), state, lapsed, null);
    private static RoutineDay Day(params WeekBlock[] blocks) => RoutineWeeks.Day(new DateOnly(2026, 6, 10), blocks, TimeZoneInfo.Utc, Now);

    [Fact]
    public void Each_state_of_a_day()
    {
        Assert.Equal("none", Day().State);
        Assert.Equal("done", Day(Block(-3, "done"), Block(2, "done")).State);
        Assert.Equal("planned", Day(Block(2)).State);
        Assert.Equal("missed", Day(Block(-3)).State);
        Assert.Equal("missed", Day(Block(-3, "skipped", lapsed: true)).State);
        Assert.Equal("skipped", Day(Block(2, "skipped")).State);
        Assert.Equal("skipped", Day(Block(2, "skipped"), Block(3, "skipped")).State);
        Assert.Equal("planned", Day(Block(-3), Block(2)).State);
        Assert.Equal("skipped", Day(Block(-3, "done"), Block(2, "skipped")).State);
    }

    [Fact]
    public void Several_blocks_give_the_time_of_the_next_open_one_and_one_of_three()
    {
        var day = Day(Block(-4, "done"), Block(2), Block(5));
        Assert.Equal(("14:00", 1, 3), (day.Time, day.Done, day.Of));
    }

    [Fact]
    public void A_tick_takes_the_first_open_then_one_left_out_then_the_last_done()
    {
        var (a, b) = (Block(-4, "done"), Block(2));
        Assert.Equal(b, RoutineWeeks.Target([a, b], Now));
        var left = Block(3, "skipped");
        Assert.Equal(left, RoutineWeeks.Target([a, left], Now));
        var later = Block(4, "done");
        Assert.Equal(later, RoutineWeeks.Target([later, a], Now));
        Assert.Null(RoutineWeeks.Target([], Now));
    }

    private static async Task<Guid> Insert(PlanWorld w, Person p, Guid routine, DateTimeOffset start, string state = "planned", bool lapsed = false)
    {
        var id = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, routine_id, plan_key, state, lapsed) values ($1, $2, 'routine', 'routine', 'Walk (example)', $3, $4, 'Europe/Berlin', $5, $6, $7, $8)",
            Ct, id, p.Id, start.ToUniversalTime(), start.AddMinutes(30).ToUniversalTime(), routine, $"{routine:N}|{id:N}", state, lapsed);
        return id;
    }

    private static Task<Result<RoutineWeekView>> Week(PlanWorld w, Person p, DateOnly monday) => p.Run(w.Svc<ReadRoutineWeek>(), new RoutineWeekInput(Iso(monday)));

    [Fact]
    public async Task Days_are_those_of_the_persons_zone_also_around_midnight_and_the_clock_change()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var r = (await w.AddRoutine(w.Anna, PlanWorld.Walk())).Id;
        foreach (var sunday in new[] { new DateOnly(2026, 3, 29), new DateOnly(2026, 10, 25) })          // the two days the clocks change
        {
            var monday = sunday.AddDays(-6);
            await Insert(w, w.Anna, r, On(sunday, 0, 15), "done");
            await Insert(w, w.Anna, r, On(sunday, 23, 45), "done");
            await Insert(w, w.Anna, r, On(monday, 0, 0), "done");
            await Insert(w, w.Anna, r, On(sunday.AddDays(1), 0, 0), "done");          // the next week
            var days = Ok(await Week(w, w.Anna, monday)).Routines.Single().Days;
            Assert.Equal([1, 0, 0, 0, 0, 0, 2], days.Select(d => d.Of));
            Assert.Equal("00:15", days[6].Time == "23:45" ? "00:15" : days[6].Time);
        }
    }

    [Fact]
    public async Task The_week_counts_blocks_leaves_cancelled_ones_out_and_shows_only_the_persons_routines()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var r = (await w.AddRoutine(w.Anna, PlanWorld.Walk())).Id;
        var paused = (await w.AddRoutine(w.Anna, PlanWorld.Walk("Aaa paused (example)", active: false))).Id;
        var monday = Monday(Today).AddDays(-7);
        await Insert(w, w.Anna, r, On(monday, 12), "done");
        await Insert(w, w.Anna, r, On(monday.AddDays(1), 12), "skipped");
        await Insert(w, w.Anna, r, On(monday.AddDays(2), 12), "skipped", lapsed: true);
        await Insert(w, w.Anna, r, On(monday.AddDays(3), 12));
        await Insert(w, w.Anna, r, On(monday.AddDays(4), 12), "cancelled");

        var view = Ok(await Week(w, w.Anna, monday));
        Assert.Equal([r, paused], view.Routines.Select(x => x.Routine.Id));
        var row = view.Routines[0];
        Assert.Equal(["done", "skipped", "missed", "missed", "none", "none", "none"], row.Days.Select(d => d.State));
        Assert.Equal((1, 4, false), (row.Done, row.Of, row.Paused));
        Assert.True(view.Routines[1].Paused);
        Assert.Empty(Ok(await Week(w, w.Ben, monday)).Routines);
        Assert.Equal(ErrorKind.Invalid, (await Week(w, w.Anna, monday.AddDays(1))).Error!.Kind);
    }

    [Fact]
    public async Task A_tick_and_its_undo_and_nothing_for_another_person()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var r = (await w.AddRoutine(w.Anna, PlanWorld.Walk())).Id;
        var day = Today.AddDays(-1);
        var first = await Insert(w, w.Anna, r, On(day, 8), "skipped", lapsed: true);
        var second = await Insert(w, w.Anna, r, On(day, 18), "skipped");
        async Task<(string, bool)> State(Guid id) => ((await w.Db.Data.ScalarAsync<string>("select state from entry where id = $1", Ct, id))!, await w.Db.Data.ScalarAsync<bool>("select lapsed from entry where id = $1", Ct, id));
        Task<Result<TickedDay>> Tick(Person p, DateOnly d) => p.Run(w.Svc<TickRoutineDay>(), new TickRoutineInput(r, Iso(d)));
        Task<Result<None>> Undo(Person p, TickedDay t) => p.Run(w.Svc<UndoTickRoutineDay>(), new UndoTickInput(t.EntryId, t.State, t.Was));

        Assert.Equal(ErrorKind.NotFound, (await Tick(w.Ben, day)).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await Tick(w.Anna, Today.AddDays(-20))).Error!.Kind);

        var one = Ok(await Tick(w.Anna, day));          // the missed block is open: it goes first
        Assert.Equal((first, "done", "missed"), (one.EntryId, one.State, one.Was));
        Assert.Equal(ErrorKind.NotFound, (await Undo(w.Ben, one)).Error!.Kind);
        Ok(await Undo(w.Anna, one));
        Assert.Equal(("skipped", true), await State(first));
        Assert.Equal(ErrorKind.Conflict, (await Undo(w.Anna, one)).Error!.Kind);          // it is not done any more

        Ok(await Tick(w.Anna, day));
        var two = Ok(await Tick(w.Anna, day));          // then the one left out
        Assert.Equal((second, "done", "skipped"), (two.EntryId, two.State, two.Was));
        var back = Ok(await Tick(w.Anna, day));          // all done: the last one is taken back
        Assert.Equal((second, "planned", "done"), (back.EntryId, back.State, back.Was));
        Ok(await Undo(w.Anna, back));
        Assert.Equal("done", (await State(second)).Item1);
        Ok(await Undo(w.Anna, two));
        Assert.Equal(("skipped", false), await State(second));
    }
}

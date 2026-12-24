using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>"Passt nicht" (ARCHITECTURE.md 4.9): the reason, the one suggestion, taking it and taking that back.</summary>
public class RoutineFitTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly TimeZoneInfo Berlin = PlanWorld.Berlin;
    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static DateOnly Today => PlanWorld.TodayLocal();
    private static DateOnly Saturday => Enumerable.Range(1, 7).Select(i => Today.AddDays(i)).First(d => d.DayOfWeek == DayOfWeek.Saturday);
    private static DateOnly Monday(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));
    private static DateTimeOffset On(DateOnly d, int h) => DayPlanner.ToInstant(d, new TimeOnly(h, 0), Berlin);
    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd");

    private static RoutineRequest Cleaning => PlanWorld.Walk("Cleaning (example)", 90, 9, 12, 1, "week", 32);

    private static async Task<RoutineWeekRow> Row(PlanWorld w) => Ok(await w.Anna.Run(w.Svc<ReadRoutineWeek>(), new RoutineWeekInput(Iso(Monday(Saturday))))).Routines.Single();

    private static async Task<(PlanWorld W, Guid Routine)> FullSaturdayAsync(Func<PlanWorld, Task>? more = null)
    {
        var w = await PlanWorld.StartAsync();
        var id = (await w.AddRoutine(w.Anna, Cleaning)).Id;
        Ok(await w.AddEntry(w.Anna, "Visit (example)", On(Saturday, 8), On(Saturday, 20), "appointment"));
        if (more is not null) await more(w);
        await w.Run(w.Anna);
        return (w, id);
    }

    [Fact]
    public async Task A_date_that_fills_the_day_is_named_and_the_free_place_can_be_taken_and_taken_back()
    {
        var (w, id) = await FullSaturdayAsync();
        await using var _ = w;
        var note = (await Row(w)).NoFit!;
        Assert.Equal(("full", Saturday), (note.Code, note.Day));
        Assert.Contains("Visit (example)", note.Sentence);
        var best = note.Suggestion!;
        Assert.InRange(best.Day, Today, Today.AddDays(6));
        Assert.False(best.Start < On(Saturday, 20).AddMinutes(15) && best.Start.AddMinutes(90) > On(Saturday, 8).AddMinutes(-30));

        var input = new PlaceRoutineInput(id, best.Start.ToString("o"), Iso(note.For));
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<PlaceRoutine>(), input)).Error!.Kind);
        var placed = Ok(await w.Anna.Run(w.Svc<PlaceRoutine>(), input));
        Assert.Null((await Row(w)).NoFit);
        var block = (await w.Blocks(w.Anna)).Single(b => b.Id == placed.EntryId);
        Assert.True(block.Pinned);
        Assert.Equal("routine.slot_taken", (await w.Anna.Run(w.Svc<PlaceRoutine>(), input)).Error!.Code);
        Assert.Contains(Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items, i => i.Lines.Any(l => l.EntryId == placed.EntryId && l.Action == "create"));
        await w.Run(w.Anna);          // a plan run leaves it where it is
        Assert.Equal(block.Start, (await w.Blocks(w.Anna)).Single(b => b.Id == placed.EntryId).Start);

        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoPlaceRoutine>(), placed.EntryId)).Error!.Kind);
        Ok(await w.Anna.Run(w.Svc<UndoPlaceRoutine>(), placed.EntryId));
        Assert.DoesNotContain(await w.Blocks(w.Anna), b => b.Id == placed.EntryId);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where id = $1 and state = 'cancelled'", Ct, placed.EntryId));
        await w.Run(w.Anna);
        Assert.Equal("full", (await Row(w)).NoFit!.Code);
    }

    [Fact]
    public async Task A_placed_block_that_lies_long_before_the_day_it_stands_for_still_counts_for_it()
    {
        var w = await PlanWorld.StartAsync();
        await using var _ = w;
        var id = (await w.AddRoutine(w.Anna, PlanWorld.Walk())).Id;
        var day = Today.AddDays(2);
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, routine_id, plan_key, pinned) values ($1, $2, 'routine', 'routine', 'Walk (example)', $3, $3 + interval '30 minutes', 'Europe/Berlin', $4, $5, true)",
            Ct, Guid.CreateVersion7(), w.Anna.Id, On(Today.AddDays(-4), 12), id, $"{id:N}|{Iso(day)}|pabc");
        await w.Run(w.Anna);
        var laid = (await w.Blocks(w.Anna)).Select(b => DayPlanner.LocalDate(b.Start, Berlin)).ToList();
        Assert.DoesNotContain(day, laid);
        Assert.Contains(day.AddDays(1), laid);
    }

    [Fact]
    public async Task A_block_whose_routine_is_gone_still_takes_its_time()
    {
        var (w, id) = await FullSaturdayAsync();
        await using var _ = w;
        var note = (await Row(w)).NoFit!;
        var start = note.Suggestion!.Start;
        // a ticked block of a routine that was removed for good: routine_id is empty
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, plan_key, state) values ($1, $2, 'routine', 'routine', 'Gone (example)', $3, $3 + interval '90 minutes', 'Europe/Berlin', 'gone', 'done')",
            Ct, Guid.CreateVersion7(), w.Anna.Id, start.ToUniversalTime());
        var next = (await Row(w)).NoFit!.Suggestion!;
        Assert.False(next.Start < start.AddMinutes(90) && next.Start.AddMinutes(90) > start);
        Assert.Equal("routine.slot_taken", (await w.Anna.Run(w.Svc<PlaceRoutine>(), new PlaceRoutineInput(id, start.ToString("o"), Iso(note.For)))).Error!.Code);
    }

    [Fact]
    public async Task A_place_taken_in_between_is_refused()
    {
        var (w, id) = await FullSaturdayAsync();
        await using var _ = w;
        var note = (await Row(w)).NoFit!;
        Ok(await w.AddEntry(w.Anna, "Late call (example)", note.Suggestion!.Start, note.Suggestion.Start.AddMinutes(30)));
        var result = await w.Anna.Run(w.Svc<PlaceRoutine>(), new PlaceRoutineInput(id, note.Suggestion.Start.ToString("o"), Iso(note.For)));
        Assert.Equal("routine.slot_taken", result.Error!.Code);
        Assert.DoesNotContain(await w.Blocks(w.Anna), b => b.Pinned);
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("all")]
    public async Task A_date_of_the_family_is_never_named(string visibility)
    {
        var w = await PlanWorld.StartAsync();
        await using var _ = w;
        await w.AddRoutine(w.Anna, Cleaning);
        await w.Db.Data.ExecAsync("update google_calendar set shared_with_family = true, family_visibility = $2 where id = $1", Ct, w.BenCal, visibility);
        Ok(await w.AddEntry(w.Ben, "Secret party (example)", On(Saturday, 8), On(Saturday, 20)));
        await w.Db.Data.ExecAsync("update entry set calendar_id = $2 where user_id = $1", Ct, w.Ben.Id, w.BenCal);
        await w.Run(w.Anna);
        var note = (await Row(w)).NoFit!;
        Assert.Equal("full", note.Code);
        Assert.DoesNotContain("Secret", note.Sentence);
    }

    [Fact]
    public async Task Two_dates_to_blame_give_the_planners_reason()
    {
        var (w, _) = await FullSaturdayAsync(async w => Ok(await w.AddEntry(w.Anna, "Fair (example)", On(Saturday, 9), On(Saturday, 13))));
        await using var __ = w;
        var note = (await Row(w)).NoFit!;
        Assert.Equal((null, "no_free_window"), (note.Day, note.Code));
        Assert.DoesNotContain("(example)", note.Sentence);
    }
}

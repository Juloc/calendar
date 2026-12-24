using Calendar.Planner;

namespace Calendar.Tests;

/// <summary>The planner's rules for tasks (docs/MILESTONE-4.md section 3): pure, no database.</summary>
public class PlannerTaskTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly DateOnly Mon = new(2026, 12, 7);
    private static DateTimeOffset L(int day, int h, int m = 0) => DayPlanner.ToInstant(Mon.AddDays(day), new TimeOnly(h, m), Berlin);
    private static readonly DateTimeOffset Now = L(0, 6);
    private static readonly PlanRules Rules = new(new TimeOnly(7, 0), new TimeOnly(21, 0), 240, 10, 10, 30, 15);
    private static readonly Guid A = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001"), B = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002"), C = Guid.Parse("cccccccc-0000-0000-0000-000000000003"), Walk = Guid.Parse("11111111-1111-1111-1111-111111111111");

    private static TaskSpec Task(Guid id, int minutes = 30, int? due = null, int? notBefore = null, bool split = false, int part = 30, int priority = 2, int order = 0, string title = "Task") =>
        new(id, title, minutes, part, split, due is { } d ? Mon.AddDays(d) : null, notBefore is { } n ? Mon.AddDays(n) : null, priority, 0, order);

    private static RoutineSpec Routine(int minutes = 200, int from = 8, int to = 20) => new(Walk, "Training", "routine", minutes, "day", 1, 127, new TimeOnly(from, 0), new TimeOnly(to, 0), true, 0, null, 1, null, null);

    private static PlanInput Input(IEnumerable<TaskSpec> tasks, IEnumerable<RoutineSpec>? routines = null, IEnumerable<BusySpan>? busy = null, IEnumerable<ExistingBlock>? existing = null, int days = 7, PlanRules? rules = null) =>
        new(Now, Berlin, Mon, Mon.AddDays(days - 1), rules ?? Rules, (busy ?? []).ToList(), (routines ?? []).ToList(), (existing ?? []).ToList(), tasks.ToList());

    private static DateOnly DayOf(PlannedBlock b) => DayPlanner.LocalDate(b.Start, Berlin);

    [Fact]
    public void A_repeating_task_is_not_laid_before_its_due_day_an_overdue_one_at_once_and_a_single_one_as_soon_as_it_can()
    {
        Guid later = Guid.NewGuid(), over = Guid.NewGuid(), once = Guid.NewGuid(), far = Guid.NewGuid();
        var result = DayPlanner.Plan(Input([
            Task(later, due: 5) with { Repeats = true }, Task(over, due: -2, order: 1) with { Repeats = true }, Task(once, due: 5, order: 2), Task(far, due: 30, order: 3) with { Repeats = true }]));
        DateOnly Day(Guid id) => DayPlanner.LocalDate(Assert.Single(result.Blocks, b => b.RoutineId == id).Start, Berlin);
        Assert.Equal(Mon.AddDays(5), Day(later));
        Assert.Equal(Mon, Day(over));
        Assert.Equal(Mon, Day(once));
        Assert.DoesNotContain(result.Blocks, b => b.RoutineId == far);
        Assert.DoesNotContain(result.Unplaced, u => u.RoutineId == far);
    }

    [Fact]
    public void A_task_with_a_due_date_is_laid_before_the_due_day()
    {
        var o = DayPlanner.Plan(Input([Task(A, 60, due: 2)]));
        var b = Assert.Single(o.Blocks);
        Assert.True(DayOf(b) < Mon.AddDays(2));                                                    // by the end of the day before
        Assert.Equal(TimeSpan.FromMinutes(60), b.End - b.Start);
        Assert.Empty(o.Unplaced);
        Assert.Equal(L(0, 7), b.Start);                                                            // the earliest free time
    }

    [Fact]
    public void The_due_day_itself_is_used_when_the_days_before_are_full_and_a_task_that_cannot_make_it_is_told()
    {
        var full = Enumerable.Range(0, 2).Select(d => new BusySpan(L(d, 6), L(d, 22), "event")).ToList();     // Monday and Tuesday are full
        var o = DayPlanner.Plan(Input([Task(A, 60, due: 2)], busy: full));
        Assert.Equal(Mon.AddDays(2), DayOf(Assert.Single(o.Blocks)));                              // the due day, as a second choice
        var none = DayPlanner.Plan(Input([Task(A, 60, due: 2)], busy: full.Append(new BusySpan(L(2, 6), L(2, 22), "event")).ToList()));
        Assert.Empty(none.Blocks);
        var u = Assert.Single(none.Unplaced);
        Assert.Equal((A, "due_before_room"), (u.RoutineId, u.Reason));
    }

    [Fact]
    public void A_task_without_a_date_only_takes_days_that_stay_under_eighty_percent_of_the_limit()
    {
        // the routine takes 180 of the 240 minutes of every day: 30 more would be 210, over 192
        var o = DayPlanner.Plan(Input([Task(A, 30)], [Routine(180)], days: 3));
        Assert.DoesNotContain(o.Blocks, b => b.RoutineId == A);
        Assert.Equal(A, Assert.Single(o.Unplaced).RoutineId);
        var roomy = DayPlanner.Plan(Input([Task(A, 30)], [Routine(120)], days: 1));               // 120 + 30 is fine
        Assert.Contains(roomy.Blocks, b => b.RoutineId == A);
        // with a due date the whole limit may be used
        var dated = DayPlanner.Plan(Input([Task(A, 30, due: 3)], [Routine(180)], days: 4));
        Assert.Contains(dated.Blocks, b => b.RoutineId == A);
    }

    [Fact]
    public void Routines_win_the_free_time_and_tasks_take_what_is_left()
    {
        var routines = DayPlanner.Plan(Input([], [Routine(60, 7, 12)])).Blocks.Where(b => b.RoutineId == Walk).Select(b => (b.Key, b.Start, b.End)).ToList();
        var both = DayPlanner.Plan(Input([Task(A, 60, due: 5), Task(B, 45)], [Routine(60, 7, 12)]));
        Assert.Equal(routines, both.Blocks.Where(b => b.RoutineId == Walk).Select(b => (b.Key, b.Start, b.End)).ToList());      // the routine's blocks did not move
        var day = both.Blocks.Where(b => DayOf(b) == Mon).OrderBy(b => b.Start).ToList();
        Assert.All(day.Zip(day.Skip(1)), p => Assert.True(p.First.End <= p.Second.Start));         // and nothing overlaps
    }

    [Fact]
    public void A_task_that_may_be_split_gets_parts_spread_over_days_and_no_sliver()
    {
        var o = DayPlanner.Plan(Input([Task(A, 150, split: true, part: 45)])).Blocks.Where(b => b.RoutineId == A).OrderBy(b => b.Start).ToList();
        Assert.Equal(150, o.Sum(b => (b.End - b.Start).TotalMinutes));
        Assert.Equal(3, o.Count);
        Assert.Equal(3, o.Select(DayOf).Distinct().Count());                                       // one part a day
        Assert.All(o, b => Assert.True((b.End - b.Start).TotalMinutes >= 45));
        var whole = DayPlanner.Plan(Input([Task(B, 150)])).Blocks.Single(b => b.RoutineId == B);   // not splittable: one block
        Assert.Equal(TimeSpan.FromMinutes(150), whole.End - whole.Start);
    }

    [Fact]
    public void The_order_is_due_date_then_priority_and_a_date_in_the_future_is_respected()
    {
        var o = DayPlanner.Plan(Input([Task(A, 60, order: 0), Task(B, 60, due: 4, order: 1), Task(C, 60, due: 1, priority: 3, order: 2)], days: 1));
        var starts = o.Blocks.OrderBy(b => b.Start).Select(b => b.RoutineId).ToList();
        Assert.Equal([C, B, A], starts);                                                           // earliest due first, no date last
        var later = DayPlanner.Plan(Input([Task(A, 30, notBefore: 3)]));
        Assert.Equal(Mon.AddDays(3), DayOf(Assert.Single(later.Blocks)));
    }

    [Fact]
    public void What_is_already_placed_counts_and_a_second_plan_changes_nothing()
    {
        var input = Input([Task(A, 60, due: 4), Task(B, 120, split: true, part: 45)]);
        var first = DayPlanner.Plan(input);
        var second = DayPlanner.Plan(input with { Existing = first.Blocks.Select(b => new ExistingBlock(b.Key, b.RoutineId, b.Start, b.End, "planned", false)).ToList() });
        Assert.Equal(first.Blocks.Select(b => (b.Key, b.Start, b.End)), second.Blocks.Select(b => (b.Key, b.Start, b.End)));
        Assert.All(second.Blocks, b => Assert.Equal("kept", b.Reason));
        // a part the person placed and pinned counts toward the task
        var pinned = new ExistingBlock($"{A:N}|{Mon:yyyy-MM-dd}|0", A, L(0, 15), L(0, 16), "planned", true);
        Assert.DoesNotContain(DayPlanner.Plan(Input([Task(A, 60)], existing: [pinned])).Blocks, b => b.RoutineId == A);
    }

    [Fact]
    public void A_new_date_moves_only_the_block_it_hits()
    {
        var first = DayPlanner.Plan(Input([Task(A, 60), Task(B, 30)]));
        var mine = first.Blocks.Single(b => b.RoutineId == A);
        var hit = new BusySpan(mine.Start.AddMinutes(10), mine.End.AddMinutes(-10), "event");
        var o = DayPlanner.Plan(Input([Task(A, 60), Task(B, 30)], busy: [hit], existing: first.Blocks.Select(b => new ExistingBlock(b.Key, b.RoutineId, b.Start, b.End, "planned", false))));
        Assert.Equal("pushed_by_date", o.Blocks.Single(b => b.RoutineId == A).Reason);
        Assert.Equal(first.Blocks.Single(b => b.RoutineId == A).Key, o.Blocks.Single(b => b.RoutineId == A).Key);
        Assert.Equal("kept", o.Blocks.Single(b => b.RoutineId == B).Reason);
    }

    [Fact]
    public void The_same_tasks_in_any_order_give_the_same_plan_and_two_hundred_tasks_are_fast()
    {
        var tasks = Enumerable.Range(0, 200).Select(i => Task(Guid.NewGuid(), 20 + i % 4 * 15, due: i % 3 == 0 ? 1 + i % 10 : null, split: i % 5 == 0, order: i)).ToList();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var a = DayPlanner.Plan(Input(tasks, days: 14));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
        var b = DayPlanner.Plan(Input(Enumerable.Reverse(tasks), days: 14));
        Assert.Equal(a.Blocks, b.Blocks);
        foreach (var d in a.Blocks.GroupBy(DayOf)) Assert.True(d.Sum(x => (x.End - x.Start).TotalMinutes) <= 240);
    }

    [Fact]
    public void An_overdue_task_is_laid_today_in_its_order_and_when_it_does_not_fit_it_says_overdue()
    {
        var o = DayPlanner.Plan(Input([Task(B, 60, due: 3, order: 0), Task(A, 60, due: -2, order: 1)]));
        var first = o.Blocks.OrderBy(b => b.Start).First();
        Assert.Equal(A, first.RoutineId);                                                          // overdue goes first
        Assert.Equal(Mon, DayOf(first));
        Assert.Empty(o.Unplaced);

        var full = Enumerable.Range(0, 7).Select(d => new BusySpan(L(d, 6), L(d, 22), "event")).ToList();
        var u = Assert.Single(DayPlanner.Plan(Input([Task(A, 60, due: -2)], busy: full)).Unplaced);
        Assert.Equal((A, "overdue"), (u.RoutineId, u.Reason));
    }
}

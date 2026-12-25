using Calendar.Planner;

namespace Calendar.Tests;

/// <summary>The planner is a pure function, so it is tested thoroughly without a database: buffers, the daily limit, a full day, overlapping windows, two people's busy times, no churn, what is never moved, DST days.</summary>
public class PlannerTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly Guid Walk = Guid.Parse("11111111-1111-1111-1111-111111111111"), Stretch = Guid.Parse("22222222-2222-2222-2222-222222222222"), Pause = Guid.Parse("33333333-3333-3333-3333-333333333333");

    // Monday 7 December 2026, seven in the morning local time
    private static readonly DateOnly Mon = new(2026, 12, 7);
    private static DateTimeOffset L(DateOnly d, int h, int m = 0) => DayPlanner.ToInstant(d, new TimeOnly(h, m), Berlin);
    private static DateTimeOffset L(int day, int h, int m = 0) => L(Mon.AddDays(day), h, m);
    private static readonly DateTimeOffset Now = L(0, 7);
    private static readonly PlanRules Rules = new(new TimeOnly(7, 0), new TimeOnly(21, 0), 240, 10, 10, 30, 15);

    private static RoutineSpec Routine(Guid? id = null, string title = "Walk", int minutes = 30, string per = "day", int times = 1, int mask = 127, int from = 12, int to = 18, bool flexible = true,
        int gap = 0, int priority = 2, string kind = "routine", int? afterWork = null, DateOnly? starts = null, DateOnly? ends = null) =>
        new(id ?? Walk, title, kind, minutes, per, times, mask, new TimeOnly(from, 0), new TimeOnly(to, 0), flexible, gap, afterWork, priority, starts, ends);

    private static BusySpan Meeting(int day, int h1, int m1, int h2, int m2, string kind = "event", bool other = false) => new(L(day, h1, m1), L(day, h2, m2), kind, other);

    private static PlanInput Input(IEnumerable<RoutineSpec> routines, IEnumerable<BusySpan>? busy = null, IEnumerable<ExistingBlock>? existing = null, int days = 7, PlanRules? rules = null, DateTimeOffset? now = null, TimeZoneInfo? zone = null, DateOnly? from = null) =>
        new(now ?? Now, zone ?? Berlin, from ?? Mon, (from ?? Mon).AddDays(days - 1), rules ?? Rules, (busy ?? []).ToList(), routines.ToList(), (existing ?? []).ToList());

    private static DateOnly DayOf(PlannedBlock b) => DayPlanner.LocalDate(b.Start, Berlin);
    private static string Hm(DateTimeOffset t, TimeZoneInfo? z = null) => TimeZoneInfo.ConvertTime(t, z ?? Berlin).ToString("HH:mm");
    private static ExistingBlock Exist(PlannedBlock b, string state = "planned", bool pinned = false) => new(b.Key, b.RoutineId, b.Start, b.End, state, pinned);

    // ---------- the basics ----------

    [Fact]
    public void A_daily_routine_gets_one_block_a_day_at_the_start_of_its_window()
    {
        var o = DayPlanner.Plan(Input([Routine()]));
        Assert.Equal(7, o.Blocks.Count);
        Assert.All(o.Blocks, b => { Assert.Equal("12:00", Hm(b.Start)); Assert.Equal("12:30", Hm(b.End)); Assert.Equal("new", b.Reason); });
        Assert.Equal(7, o.Blocks.Select(DayOf).Distinct().Count());
        Assert.Empty(o.Unplaced);
        Assert.Equal(7, o.Blocks.Select(b => b.Key).Distinct().Count());                       // every block has its own stable name
    }

    [Fact]
    public void Days_of_the_week_and_the_dates_a_routine_runs_are_respected()
    {
        var mwf = DayPlanner.Plan(Input([Routine(mask: 1 | 4 | 16)]));                          // Monday, Wednesday, Friday
        Assert.Equal([Mon, Mon.AddDays(2), Mon.AddDays(4)], mwf.Blocks.Select(DayOf));
        var limited = DayPlanner.Plan(Input([Routine(starts: Mon.AddDays(2), ends: Mon.AddDays(3))]));
        Assert.Equal([Mon.AddDays(2), Mon.AddDays(3)], limited.Blocks.Select(DayOf));
    }

    [Fact]
    public void Nothing_is_laid_before_now_or_on_past_days()
    {
        var now = L(2, 14, 3);                                                                    // Wednesday 14:03
        var o = DayPlanner.Plan(Input([Routine(from: 7, to: 21)], now: now));
        Assert.Equal(Mon.AddDays(2), DayOf(o.Blocks.First()));                                    // Monday and Tuesday are past
        Assert.Equal("14:05", Hm(o.Blocks.First().Start));                                        // rounded up to five minutes
        Assert.Equal(5, o.Blocks.Count);
    }

    [Fact]
    public void A_block_the_person_placed_counts_for_the_day_it_stands_for_not_the_day_it_lies_on()
    {
        // Monday did not fit and was placed on Wednesday: Wednesday keeps its own block, Monday gets no second one
        var placed = new ExistingBlock($"{Walk:N}|{Mon:yyyy-MM-dd}|pabc", Walk, L(2, 19), L(2, 19, 30), "planned", true);
        var o = DayPlanner.Plan(Input([Routine()], existing: [placed], days: 4));
        Assert.Equal([Mon.AddDays(1), Mon.AddDays(2), Mon.AddDays(3)], o.Blocks.Select(DayOf));
    }

    [Fact]
    public void A_placed_block_counts_for_its_week_also_when_it_lies_in_the_week_before()
    {
        var next = Mon.AddDays(7);
        var placed = new ExistingBlock($"{Walk:N}|{next:yyyy-MM-dd}|pabc", Walk, L(6, 19), L(6, 19, 30), "planned", true);
        var o = DayPlanner.Plan(Input([Routine(per: "week", mask: 31)], existing: [placed], days: 14));
        Assert.Equal(Mon, DayPlanner.Monday(DayOf(Assert.Single(o.Blocks))));
        Assert.Empty(o.Unplaced);
    }

    // ---------- buffers, dates and the people's busy times ----------

    [Fact]
    public void A_buffer_is_kept_around_a_date_and_the_buffer_of_a_trip_is_longer()
    {
        var meeting = DayPlanner.Plan(Input([Routine()], [Meeting(0, 12, 0, 13, 0)], days: 1));
        Assert.Equal("13:10", Hm(meeting.Blocks.Single().Start));                                 // ten minutes after
        var trip = DayPlanner.Plan(Input([Routine()], [Meeting(0, 12, 0, 13, 0, "appointment")], days: 1));
        Assert.Equal("13:15", Hm(trip.Blocks.Single().Start));                                    // fifteen after, thirty before
        var before = DayPlanner.Plan(Input([Routine()], [Meeting(0, 12, 20, 13, 0, "appointment")], days: 1));
        Assert.Equal("13:15", Hm(before.Blocks.Single().Start));                                  // 11:50 to 12:00 is thirty minutes before, outside the window or too short
    }

    [Fact]
    public void The_other_persons_busy_times_are_avoided_too()
    {
        var o = DayPlanner.Plan(Input([Routine()], [Meeting(0, 12, 0, 14, 0, other: true)], days: 1));
        Assert.Equal("14:10", Hm(o.Blocks.Single().Start));
        var both = DayPlanner.Plan(Input([Routine()], [Meeting(0, 12, 0, 13, 0, other: true), Meeting(0, 13, 30, 15, 0)], days: 1));
        Assert.Equal("15:10", Hm(both.Blocks.Single().Start));                                    // between them is too short for ten minutes of buffer on both sides
    }

    [Fact]
    public void A_full_day_gives_nothing_and_says_why()
    {
        var o = DayPlanner.Plan(Input([Routine()], [Meeting(0, 6, 0, 22, 0)], days: 2));
        Assert.Single(o.Blocks);
        var u = Assert.Single(o.Unplaced);
        Assert.Equal((Mon, "no_free_window", false), (u.Day, u.Reason, u.Week));
    }

    [Fact]
    public void Free_time_that_is_in_pieces_too_short_is_told_apart()
    {
        // 12:00 to 18:00 window, dates leave two gaps of 20 minutes each (with their buffers): 40 free minutes, no gap for a 30 minute walk
        var busy = new[] { Meeting(0, 11, 0, 12, 10), Meeting(0, 12, 50, 13, 0, "event"), Meeting(0, 13, 40, 17, 40) };
        var o = DayPlanner.Plan(Input([Routine()], busy, days: 1));
        Assert.Empty(o.Blocks);
        Assert.Equal("no_gap_long_enough", o.Unplaced.Single().Reason);
    }

    [Fact]
    public void A_fixed_habit_is_never_shifted()
    {
        var fixedWalk = Routine(flexible: false, from: 12, to: 13);
        Assert.Equal("12:00", Hm(DayPlanner.Plan(Input([fixedWalk], days: 1)).Blocks.Single().Start));
        var blocked = DayPlanner.Plan(Input([fixedWalk], [Meeting(0, 12, 0, 12, 20)], days: 1));
        Assert.Empty(blocked.Blocks);                                                              // not moved to 12:30
        Assert.Equal("no_free_window", blocked.Unplaced.Single().Reason);
    }

    // ---------- the limit, priorities, windows that overlap ----------

    [Fact]
    public void The_daily_limit_holds_and_the_lower_priority_loses()
    {
        var big = Routine(Walk, "Training", 150, priority: 1, from: 8, to: 20);
        var small = Routine(Stretch, "Reading", 150, priority: 2, from: 8, to: 20);
        var o = DayPlanner.Plan(Input([small, big], days: 1));                                      // limit 240: only one of the two
        Assert.Equal(Walk, o.Blocks.Single().RoutineId);
        Assert.Equal((Stretch, "daily_limit"), (o.Unplaced.Single().RoutineId, o.Unplaced.Single().Reason));
        Assert.True(o.Blocks.Sum(b => (b.End - b.Start).TotalMinutes) <= 240);
    }

    [Fact]
    public void Priority_decides_who_gets_the_only_free_place()
    {
        var urgent = Routine(Walk, "Urgent", 60, priority: 1, from: 12, to: 13);
        var later = Routine(Stretch, "Later", 60, priority: 3, from: 12, to: 13);
        var o = DayPlanner.Plan(Input([later, urgent], days: 1));
        Assert.Equal(Walk, o.Blocks.Single().RoutineId);
        Assert.Equal(Stretch, o.Unplaced.Single().RoutineId);
    }

    [Fact]
    public void Overlapping_windows_share_the_time_in_turn()
    {
        var a = Routine(Walk, "A", 60, from: 12, to: 14, priority: 1);
        var b = Routine(Stretch, "B", 60, from: 13, to: 15, priority: 2);
        var o = DayPlanner.Plan(Input([b, a], days: 1)).Blocks.OrderBy(x => x.Start).ToList();
        Assert.Equal(["12:00", "13:00"], o.Select(x => Hm(x.Start)));
        Assert.Equal([Walk, Stretch], o.Select(x => x.RoutineId));
        Assert.True(o[0].End <= o[1].Start);
    }

    [Fact]
    public void The_limit_counts_what_is_done_or_placed_by_hand_that_day()
    {
        var done = new ExistingBlock($"{Stretch:N}|{Mon:yyyy-MM-dd}|0", Stretch, L(0, 8), L(0, 8, 0).AddMinutes(200), "done", false);   // 200 minutes already done today
        var o = DayPlanner.Plan(Input([Routine(minutes: 60, from: 12, to: 18)], existing: [done], days: 1, now: L(0, 6)));
        Assert.Empty(o.Blocks);
        Assert.Equal("daily_limit", o.Unplaced.Single().Reason);
    }

    [Fact]
    public void Two_blocks_a_day_keep_their_distance()
    {
        var o = DayPlanner.Plan(Input([Routine(times: 2, gap: 120, from: 9, to: 21)], days: 1)).Blocks.OrderBy(b => b.Start).ToList();
        Assert.Equal(2, o.Count);
        Assert.True(o[1].Start - o[0].End >= TimeSpan.FromMinutes(120));
        Assert.Equal(2, o.Select(b => b.Key).Distinct().Count());
    }

    // ---------- once a week ----------

    [Fact]
    public void A_routine_three_times_a_week_is_spread_and_does_not_take_three_days_in_a_row()
    {
        var workdays = DayPlanner.Plan(Input([Routine(per: "week", times: 3, mask: 31)])).Blocks.Select(DayOf).OrderBy(d => d).ToList();
        Assert.Equal([Mon, Mon.AddDays(2), Mon.AddDays(4)], workdays);
        var all = DayPlanner.Plan(Input([Routine(per: "week", times: 3)])).Blocks.Select(DayOf).OrderBy(d => d).ToList();
        Assert.Equal(3, all.Count);
        Assert.All(all.Zip(all.Skip(1)), p => Assert.True(p.Second.DayNumber - p.First.DayNumber >= 2));
    }

    [Fact]
    public void A_weekly_routine_that_cannot_get_all_its_days_says_so_for_the_week()
    {
        var busy = Enumerable.Range(1, 6).Select(d => Meeting(d, 6, 0, 22, 0)).ToList();           // only Monday is free
        var o = DayPlanner.Plan(Input([Routine(per: "week", times: 3)], busy));
        Assert.Single(o.Blocks);
        var u = Assert.Single(o.Unplaced);
        Assert.True(u.Week);
        Assert.Equal(Mon, u.Day);
    }

    [Fact]
    public void A_weekly_routine_counts_what_is_already_done_this_week()
    {
        var done = new ExistingBlock($"{Walk:N}|{Mon:yyyy-MM-dd}|0", Walk, L(0, 12), L(0, 12, 30), "done", false);
        var o = DayPlanner.Plan(Input([Routine(per: "week", times: 2)], existing: [done], now: L(1, 6)));
        Assert.Single(o.Blocks, b => DayOf(b) < Mon.AddDays(7));                               // one more this week, not two
    }

    [Fact]
    public void A_week_that_the_horizon_cuts_off_is_not_demanded_in_full()
    {
        // ten days from Monday: the second week has only Monday to Wednesday inside
        var o = DayPlanner.Plan(Input([Routine(per: "week", times: 3, mask: 31)], days: 10));
        Assert.Equal(3, o.Blocks.Count);
        Assert.All(o.Blocks, b => Assert.True(DayOf(b) < Mon.AddDays(7)));
        Assert.Empty(o.Unplaced);                                                                  // nothing is reported for the week that is not planned yet
        var seven = DayPlanner.Plan(Input([Routine(per: "week", times: 3, mask: 31)], days: 3, now: L(0, 6)));
        Assert.Equal(3, seven.Blocks.Count);                                                       // the current week is planned even when the horizon is shorter than the week
    }

    [Fact]
    public void A_weekly_routine_is_not_planned_into_a_week_before_its_start_date_nor_reported_as_not_fitting()
    {
        // 21 days from Monday; the routine starts on the Monday of the third week: the first two weeks are not its weeks
        var o = DayPlanner.Plan(Input([Routine(per: "week", times: 3, starts: Mon.AddDays(14))], days: 21));
        Assert.Equal(3, o.Blocks.Count);
        Assert.All(o.Blocks, b => Assert.True(DayOf(b) >= Mon.AddDays(14)));
        Assert.Empty(o.Unplaced);                                                                  // the current week is not "did not fit" for a routine that has not begun
        var far = DayPlanner.Plan(Input([Routine(per: "week", times: 3, starts: Mon.AddDays(60))], days: 14));
        Assert.Empty(far.Blocks);
        Assert.Empty(far.Unplaced);
        var ended = DayPlanner.Plan(Input([Routine(per: "week", times: 3, ends: Mon.AddDays(-1))], days: 14));          // the same at the other end
        Assert.Empty(ended.Blocks);
        Assert.Empty(ended.Unplaced);
    }

    [Fact]
    public void In_the_week_that_holds_the_start_date_only_the_days_from_it_count()
    {
        var wed = DayPlanner.Plan(Input([Routine(per: "week", times: 3, starts: Mon.AddDays(2))], days: 7));
        Assert.Equal([Mon.AddDays(2), Mon.AddDays(4), Mon.AddDays(6)], wed.Blocks.Select(DayOf).OrderBy(d => d));     // spread over Wednesday to Sunday, none before the start
        Assert.All(wed.Blocks, b => Assert.True(DayOf(b) >= Mon.AddDays(2)));
        Assert.Empty(wed.Unplaced);
        var sat = DayPlanner.Plan(Input([Routine(per: "week", times: 3, starts: Mon.AddDays(5))], days: 7));           // only two days left in that week: two blocks, nothing "did not fit"
        Assert.Equal([Mon.AddDays(5), Mon.AddDays(6)], sat.Blocks.Select(DayOf).OrderBy(d => d));
        Assert.Empty(sat.Unplaced);
    }

    // ---------- breaks ----------

    [Fact]
    public void A_break_follows_a_long_stretch_of_dates_and_not_a_short_one()
    {
        var pause = Routine(Pause, "Break", 15, kind: "break", afterWork: 90, from: 9, to: 18);
        var long90 = DayPlanner.Plan(Input([pause], [Meeting(0, 9, 0, 10, 0), Meeting(0, 10, 3, 10, 35)], days: 1));   // 95 minutes with a gap of three minutes
        Assert.Equal("10:45", Hm(long90.Blocks.Single().Start));                                     // after the end and its buffer
        Assert.Empty(DayPlanner.Plan(Input([pause], [Meeting(0, 9, 0, 10, 0)], days: 1)).Blocks);
        Assert.Empty(DayPlanner.Plan(Input([pause], [Meeting(0, 9, 0, 10, 0), Meeting(0, 10, 20, 10, 50)], days: 1)).Blocks);   // 20 minutes apart: two stretches
    }

    [Fact]
    public void Breaks_keep_their_names_over_later_runs_and_a_stretch_that_is_over_does_not_clash_with_the_next()
    {
        var pause = Routine(Pause, "Break", 15, kind: "break", afterWork: 90, from: 9, to: 18);
        var busy = new[] { Meeting(0, 9, 0, 11, 0), Meeting(0, 13, 0, 15, 0) };
        var first = DayPlanner.Plan(Input([pause], busy, days: 1, now: L(0, 6)));
        Assert.Equal(["11:10", "15:10"], first.Blocks.OrderBy(b => b.Start).Select(b => Hm(b.Start)));
        Assert.Equal(2, first.Blocks.Select(b => b.Key).Distinct().Count());
        // a run at 14:00: the first stretch is over, the first break is in the past; the second break keeps its name and is not laid a second time under the first's
        var later = DayPlanner.Plan(Input([pause], busy, first.Blocks.Select(b => Exist(b)), days: 1, now: L(0, 14)));
        Assert.Equal([first.Blocks.Single(b => Hm(b.Start) == "15:10").Key], later.Blocks.Select(b => b.Key));
        Assert.Equal("kept", later.Blocks.Single().Reason);
        // the first break done: the second is still laid
        var firstDone = first.Blocks.Select(b => Exist(b, Hm(b.Start) == "11:10" ? "done" : "planned")).ToList();
        var afterDone = DayPlanner.Plan(Input([pause], busy, firstDone, days: 1, now: L(0, 12)));
        Assert.Equal(["15:10"], afterDone.Blocks.Select(b => Hm(b.Start)));
        // a single break about to start (inside the next half hour) is left alone, not laid again
        var soon = DayPlanner.Plan(Input([pause], [Meeting(0, 9, 0, 11, 0)], [Exist(DayPlanner.Plan(Input([pause], [Meeting(0, 9, 0, 11, 0)], days: 1, now: L(0, 6))).Blocks.Single())], days: 1, now: L(0, 11, 0)));
        Assert.Empty(soon.Blocks);
    }

    [Fact]
    public void A_break_that_has_no_room_is_told()
    {
        var pause = Routine(Pause, "Break", 15, kind: "break", afterWork: 60, from: 9, to: 11);
        var o = DayPlanner.Plan(Input([pause], [Meeting(0, 9, 0, 10, 30), Meeting(0, 10, 35, 11, 0)], days: 1));
        Assert.Empty(o.Blocks);
        Assert.Equal(Pause, o.Unplaced.Single().RoutineId);
    }

    // ---------- no churn, a new date, what is never moved ----------

    [Fact]
    public void Planning_again_changes_nothing()
    {
        var input = Input([Routine(), Routine(Stretch, "Reading", 45, from: 18, to: 21)], [Meeting(1, 12, 0, 13, 0)]);
        var first = DayPlanner.Plan(input);
        var second = DayPlanner.Plan(input with { Existing = first.Blocks.Select(b => Exist(b)).ToList() });
        Assert.Equal(first.Blocks.Select(b => (b.Key, b.Start, b.End)), second.Blocks.Select(b => (b.Key, b.Start, b.End)));
        Assert.All(second.Blocks, b => Assert.Equal("kept", b.Reason));
        Assert.Equal(first.Unplaced, second.Unplaced);
    }

    [Fact]
    public void A_new_date_pushes_only_the_blocks_it_hits()
    {
        var first = DayPlanner.Plan(Input([Routine()]));
        var input = Input([Routine()], [Meeting(2, 11, 50, 12, 40)], first.Blocks.Select(b => Exist(b)));
        var o = DayPlanner.Plan(input);
        var moved = o.Blocks.Where(b => b.Reason != "kept").ToList();
        var one = Assert.Single(moved);
        Assert.Equal(Mon.AddDays(2), DayOf(one));
        Assert.Equal("pushed_by_date", one.Reason);
        Assert.Equal("12:50", Hm(one.Start));
        Assert.Equal(first.Blocks.Single(b => DayOf(b) == Mon.AddDays(2)).Key, one.Key);            // the same block, moved: its name stays
        Assert.Equal(first.Blocks.Single(b => DayOf(b) == Mon.AddDays(2)).Start, one.PreviousStart);
    }

    [Fact]
    public void What_the_person_placed_or_did_is_never_moved_and_counts_as_the_routine_for_that_day()
    {
        var key = (int d) => $"{Walk:N}|{Mon.AddDays(d):yyyy-MM-dd}|0";
        var existing = new[]
        {
            new ExistingBlock(key(0), Walk, L(0, 15), L(0, 15, 30), "planned", true),            // moved by hand: pinned
            new ExistingBlock(key(1), Walk, L(1, 12), L(1, 12, 30), "done", false),
            new ExistingBlock(key(2), Walk, L(2, 12), L(2, 12, 30), "skipped", false),
            new ExistingBlock(key(3), Walk, L(3, 12), L(3, 12, 30), "cancelled", false),           // deleted by the person: the day is not laid again
        };
        var o = DayPlanner.Plan(Input([Routine()], [Meeting(0, 15, 0, 16, 0)], existing));          // a date even lies on the pinned block
        Assert.Equal([Mon.AddDays(4), Mon.AddDays(5), Mon.AddDays(6)], o.Blocks.Select(DayOf));     // nothing for Monday to Thursday
        Assert.Empty(o.Unplaced);
    }

    [Fact]
    public void A_block_that_starts_within_half_an_hour_is_left_alone()
    {
        var soon = new ExistingBlock($"{Walk:N}|{Mon:yyyy-MM-dd}|0", Walk, L(0, 7, 20), L(0, 7, 50), "planned", false);
        var o = DayPlanner.Plan(Input([Routine(from: 7, to: 21)], existing: [soon], days: 1));
        Assert.Empty(o.Blocks);                                                                    // it is happening: neither moved nor made again
    }

    [Fact]
    public void A_block_whose_routine_is_gone_or_off_is_simply_not_kept()
    {
        var first = DayPlanner.Plan(Input([Routine()]));
        var o = DayPlanner.Plan(Input([], existing: first.Blocks.Select(b => Exist(b))));
        Assert.Empty(o.Blocks);                                                                    // the service removes the old blocks
    }

    // ---------- time ----------

    [Fact]
    public void A_daily_habit_keeps_its_local_time_over_the_change_to_summer_time()
    {
        var sat = new DateOnly(2027, 3, 27);
        var o = DayPlanner.Plan(Input([Routine(flexible: false, from: 8, to: 9)], days: 3, from: sat, now: L(sat, 6))).Blocks;
        Assert.Equal(["08:00", "08:00", "08:00"], o.Select(b => Hm(b.Start)));
        Assert.Equal([7, 6, 6], o.Select(b => b.Start.UtcDateTime.Hour));                           // the same local time is an hour earlier in UTC after the change
    }

    [Fact]
    public void The_short_day_of_the_change_to_summer_time_has_five_hours_between_midnight_and_six()
    {
        var sun = new DateOnly(2027, 3, 28);
        var rules = Rules with { DayStart = new TimeOnly(0, 0), DayEnd = new TimeOnly(6, 0), MaxPlannedMinutes = 960 };
        Assert.Single(DayPlanner.Plan(Input([Routine(minutes: 300, from: 0, to: 6)], days: 1, from: sun, now: L(sun.AddDays(-1), 20), rules: rules)).Blocks);
        var tooLong = DayPlanner.Plan(Input([Routine(minutes: 301, from: 0, to: 6)], days: 1, from: sun, now: L(sun.AddDays(-1), 20), rules: rules));
        Assert.Empty(tooLong.Blocks);
    }

    [Fact]
    public void The_long_day_of_the_change_to_winter_time_has_seven_hours_between_midnight_and_six()
    {
        var sun = new DateOnly(2026, 10, 25);
        var rules = Rules with { DayStart = new TimeOnly(0, 0), DayEnd = new TimeOnly(6, 0), MaxPlannedMinutes = 960 };
        Assert.Single(DayPlanner.Plan(Input([Routine(minutes: 420, from: 0, to: 6)], days: 1, from: sun, now: L(sun.AddDays(-1), 20), rules: rules)).Blocks);
        Assert.Empty(DayPlanner.Plan(Input([Routine(minutes: 421, from: 0, to: 6)], days: 1, from: sun, now: L(sun.AddDays(-1), 20), rules: rules)).Blocks);
    }

    [Fact]
    public void A_time_that_does_not_exist_or_exists_twice_is_settled()
    {
        Assert.Equal(DayPlanner.ToInstant(new DateOnly(2027, 3, 28), new TimeOnly(3, 30), Berlin), DayPlanner.ToInstant(new DateOnly(2027, 3, 28), new TimeOnly(2, 30), Berlin));   // 02:30 does not exist: 03:30
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero), DayPlanner.ToInstant(new DateOnly(2026, 10, 25), new TimeOnly(2, 30), Berlin));                   // twice: the first
    }

    // ---------- order does not matter, speed ----------

    [Fact]
    public void The_same_input_in_any_order_gives_the_same_plan()
    {
        var routines = new[] { Routine(), Routine(Stretch, "Reading", 45, from: 12, to: 20, priority: 1), Routine(Pause, "Break", 15, kind: "break", afterWork: 60, from: 9, to: 18) };
        var busy = new[] { Meeting(0, 9, 0, 10, 30), Meeting(0, 12, 0, 13, 0, other: true), Meeting(1, 14, 0, 15, 0, "appointment"), Meeting(2, 9, 0, 10, 0) };
        var a = DayPlanner.Plan(Input(routines, busy));
        var b = DayPlanner.Plan(Input(routines.Reverse(), busy.Reverse()));
        Assert.Equal(a.Blocks, b.Blocks);
        Assert.Equal(a.Unplaced, b.Unplaced);
    }

    [Fact]
    public void A_full_plan_is_fast()
    {
        var routines = Enumerable.Range(0, 30).Select(i => Routine(Guid.NewGuid(), "R" + i, 20 + i % 3 * 10, per: i % 4 == 0 ? "week" : "day", times: 1 + i % 3, from: 7 + i % 8, to: 21)).ToList();
        var busy = Enumerable.Range(0, 14).SelectMany(d => new[] { Meeting(d, 9, 0, 10, 0), Meeting(d, 13, 0, 14, 30, "appointment") }).ToList();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var o = DayPlanner.Plan(Input(routines, busy, days: 14));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(2), watch.Elapsed.ToString());
        Assert.NotEmpty(o.Blocks);
        // nothing overlaps a date with its buffer or another block, and no day goes over the limit
        foreach (var d in o.Blocks.GroupBy(DayOf))
        {
            Assert.True(d.Sum(b => (b.End - b.Start).TotalMinutes) <= Rules.MaxPlannedMinutes);
            var ordered = d.OrderBy(b => b.Start).ToList();
            Assert.All(ordered.Zip(ordered.Skip(1)), p => Assert.True(p.First.End <= p.Second.Start));
            Assert.DoesNotContain(d, b => busy.Any(m => b.Start < m.End.AddMinutes(m.Kind == "appointment" ? 15 : 10) && b.End > m.Start.AddMinutes(m.Kind == "appointment" ? -30 : -10)));
        }
    }

    [Fact]
    public void The_spread_of_a_weekly_routine_picks_evenly()
    {
        var days = Enumerable.Range(0, 5).Select(i => Mon.AddDays(i)).ToList();
        Assert.Equal([Mon, Mon.AddDays(2), Mon.AddDays(4)], DayPlanner.SpreadOrder(days, 3).Take(3));
        Assert.Equal([Mon.AddDays(2)], DayPlanner.SpreadOrder(days, 1).Take(1));
        Assert.Equal(5, DayPlanner.SpreadOrder(days, 2).Count);                                     // the rest follow as fall-backs
        Assert.Empty(DayPlanner.SpreadOrder([], 2));
    }

    [Fact]
    public void A_shortened_routine_and_a_fixed_routine_with_another_start_do_not_keep_the_old_block()
    {
        var first = DayPlanner.Plan(Input([Routine(minutes: 60)], days: 1)).Blocks.Single();
        var shorter = DayPlanner.Plan(Input([Routine(minutes: 30)], days: 1, existing: [Exist(first)]));
        var b = Assert.Single(shorter.Blocks);
        Assert.Equal(first.Key, b.Key);                                                         // the same block, laid again at the new length
        Assert.Equal(TimeSpan.FromMinutes(30), b.End - b.Start);
        Assert.NotEqual("kept", b.Reason);

        var fixedAt12 = DayPlanner.Plan(Input([Routine(flexible: false)], days: 1)).Blocks.Single();
        var moved = DayPlanner.Plan(Input([Routine(flexible: false, from: 14, to: 18)], days: 1, existing: [Exist(fixedAt12)])).Blocks.Single();
        Assert.Equal("14:00", Hm(moved.Start));                                                 // a fixed routine is exactly at its start
    }

    [Fact]
    public void A_fixed_routine_more_than_once_a_day_is_refused_with_a_field_error()
    {
        var twice = new Calendar.Plans.RoutineRequest("Walk", "routine", 30, "day", 2, 127, "12:00", "18:00", false);
        var (v, input) = Calendar.Plans.RoutineRules.Check(twice);
        Assert.Null(input);
        Assert.Contains("times", System.Text.Json.JsonSerializer.Serialize(v.Error));
        Assert.NotNull(Calendar.Plans.RoutineRules.Check(twice with { Flexible = true }).Input);        // flexible: fine
        Assert.NotNull(Calendar.Plans.RoutineRules.Check(twice with { Times = 1 }).Input);             // fixed once a day: fine
    }
}

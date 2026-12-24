using System.Globalization;

namespace Calendar.Planner;

public sealed record PlanRules(TimeOnly DayStart, TimeOnly DayEnd, int MaxPlannedMinutes, int BufferEventBefore, int BufferEventAfter, int BufferAppointmentBefore, int BufferAppointmentAfter);

/// <summary>A time somebody is busy: a date of the person, or of the other person where it is shared. Kind is "event" or "appointment" (the buffers differ).</summary>
public sealed record BusySpan(DateTimeOffset Start, DateTimeOffset End, string Kind, bool Other = false);

public sealed record RoutineSpec(Guid Id, string Title, string Kind, int Minutes, string PerPeriod, int Times, int DaysMask, TimeOnly WindowFrom, TimeOnly WindowTo, bool Flexible,
    int MinGapMinutes, int? AfterWorkMinutes, int Priority, DateOnly? StartsOn, DateOnly? EndsOn);

/// <summary>A block that already exists. <c>State</c> is planned, done, skipped or cancelled (removed by the person or taken back: the day is not laid again).</summary>
public sealed record ExistingBlock(string Key, Guid RoutineId, DateTimeOffset Start, DateTimeOffset End, string State, bool Pinned);

/// <summary>A task to lay into free time: a size, not a time. <c>Order</c> breaks ties by when it was written down.</summary>
public sealed record TaskSpec(Guid Id, string Title, int MinutesLeft, int MinPart, bool Splittable, DateOnly? DueOn, DateOnly? NotBefore, int Priority, int SkipCount, int Order, bool Repeats = false);

public sealed record PlanInput(DateTimeOffset Now, TimeZoneInfo Zone, DateOnly From, DateOnly To, PlanRules Rules, IReadOnlyList<BusySpan> Busy, IReadOnlyList<RoutineSpec> Routines, IReadOnlyList<ExistingBlock> Existing,
    IReadOnlyList<TaskSpec>? Tasks = null);

/// <summary><c>Reason</c>: new, kept, pushed_by_date (the old place collides with a date), rearranged (the old place no longer fits for another reason).</summary>
public sealed record PlannedBlock(string Key, Guid RoutineId, DateTimeOffset Start, DateTimeOffset End, string Reason, DateTimeOffset? PreviousStart);

/// <summary>What did not fit: <c>Reason</c> is no_free_window, no_gap_long_enough or daily_limit. For a routine "per week" the day is the Monday of that week.</summary>
/// <summary>For a task <c>Reason</c> can also be due_before_room.</summary>
public sealed record Unplaced(Guid RoutineId, DateOnly Day, string Reason, bool Week);

public sealed record PlanOutput(IReadOnlyList<PlannedBlock> Blocks, IReadOnlyList<Unplaced> Unplaced);

/// <summary>
/// The planner (ARCHITECTURE.md 4): a pure function. No clock, no database, no network: the time and everything else come in as <see cref="PlanInput"/>, and the same
/// input always gives the same output (all orders are fixed by explicit tie-breakers). It never moves what the person placed (pinned, done, a date) and keeps the blocks
/// it made before where they still fit (no churn).
/// </summary>
public static class DayPlanner
{
    public const int MaxDays = 62, FrozenMinutes = 30, RoundMinutes = 5, RunGapMinutes = 5;

    private sealed class Day
    {
        public DateOnly Date;
        public TimeZoneInfo Zone = TimeZoneInfo.Utc;
        public DateTimeOffset WindowStart, WindowEnd;
        public List<(DateTimeOffset S, DateTimeOffset E)> Free = [];
        public int PlannedMinutes;
        public List<(Guid Routine, DateTimeOffset S, DateTimeOffset E)> Placed = [];
        public List<(DateTimeOffset S, DateTimeOffset E)> WorkRuns = [];
    }

    public static PlanOutput Plan(PlanInput input)
    {
        var zone = input.Zone;
        var today = LocalDate(input.Now, zone);
        var first = input.From > today ? input.From : today;
        var last = input.To < first.AddDays(MaxDays - 1) ? input.To : first.AddDays(MaxDays - 1);
        var days = new Dictionary<DateOnly, Day>();
        var frozenUntil = input.Now.AddMinutes(FrozenMinutes);
        var from = RoundUp(input.Now);
        for (var d = first; d <= last; d = d.AddDays(1)) days[d] = BuildDay(input, d, d == today ? from : null, frozenUntil);

        var routines = input.Routines.OrderBy(r => r.Priority).ThenBy(r => (r.WindowTo.ToTimeSpan() - r.WindowFrom.ToTimeSpan()).TotalMinutes).ThenBy(r => r.Title, StringComparer.Ordinal).ThenBy(r => r.Id).ToList();
        var blocks = new List<PlannedBlock>();
        var unplaced = new List<Unplaced>();
        var usedKeys = input.Existing.Select(e => e.Key).ToHashSet();
        var previous = input.Existing.Where(e => e.State == "planned" && !e.Pinned && e.Start >= frozenUntil).ToDictionary(e => e.Key);

        // what exists and is not ours to move counts toward the quota of its routine and of the day it stands for (StandsFor)
        int Count(Guid routine, DateOnly day) =>
            input.Existing.Count(e => e.RoutineId == routine && StandsFor(e, zone) == day && !previous.ContainsKey(e.Key));
        // one block of a routine a day: does one that is not ours to move lie on it?
        bool Lies(Guid routine, DateOnly day) =>
            input.Existing.Any(e => e.RoutineId == routine && LocalDate(e.Start, zone) == day && !previous.ContainsKey(e.Key));

        foreach (var r in routines.Where(r => r.Kind != "break"))
        {
            // pass A: keep the blocks made before where they still fit (no churn)
            foreach (var prev in previous.Values.Where(p => p.RoutineId == r.Id).OrderBy(p => p.Start).ThenBy(p => p.Key, StringComparer.Ordinal))
            {
                var day = LocalDate(prev.Start, zone);
                if (!days.TryGetValue(day, out var ds) || !Allowed(r, day)) continue;
                if (blocks.Count(b => b.RoutineId == r.Id && LocalDate(b.Start, zone) == day) + Count(r.Id, day) >= r.Times) continue;
                if (r.PerPeriod == "week" && WeekCount(r, day, blocks, input, previous, zone) >= r.Times) continue;
                // a block that no longer has the routine's length, or (fixed routine) its start, is not kept: it is laid again
                if (prev.End - prev.Start != TimeSpan.FromMinutes(r.Minutes) || (!r.Flexible && prev.Start != Window(r, day, ds).From)) continue;
                if (Fits(r, ds, prev.Start, prev.End, input.Rules.MaxPlannedMinutes)) { Put(ds, r, prev.Start, prev.End); blocks.Add(new(prev.Key, r.Id, prev.Start, prev.End, "kept", null)); }
            }
        }

        foreach (var r in routines)
        {
            if (r.Kind == "break") { PlanBreaks(r, days, input, blocks, unplaced, usedKeys, previous); continue; }
            if (r.PerPeriod == "day")
            {
                foreach (var d in days.Keys.OrderBy(x => x).Where(x => Allowed(r, x)))
                {
                    var need = r.Times - Count(r.Id, d) - blocks.Count(b => b.RoutineId == r.Id && LocalDate(b.Start, zone) == d);
                    for (var i = 0; i < need; i++) PlaceOne(r, days[d], d, input, blocks, unplaced, usedKeys, previous, week: false, d);
                }
            }
            else
            {
                foreach (var monday in days.Keys.Select(Monday).Distinct().OrderBy(x => x))
                {
                    // a week that the horizon cuts off is not demanded in full: it is planned when the horizon reaches its end (the current week is always planned)
                    if (monday.AddDays(6) > last && monday > Monday(today)) continue;
                    // a week the routine has not begun (or has ended) is not its week; in the week of its start or end date only the days it runs count toward its quota (so nothing "did not fit" for days it never had)
                    var runs = Enumerable.Range(0, 7).Count(i => Allowed(r, monday.AddDays(i)));
                    if (runs == 0) continue;
                    var need = Math.Min(r.Times, runs) - WeekCount(r, monday, blocks, input, previous, zone);
                    if (need <= 0) continue;
                    var candidates = Enumerable.Range(0, 7).Select(i => monday.AddDays(i)).Where(d => days.ContainsKey(d) && Allowed(r, d)
                        && !Lies(r.Id, d) && Count(r.Id, d) == 0 && !blocks.Any(b => b.RoutineId == r.Id && LocalDate(b.Start, zone) == d)).ToList();
                    var order = SpreadOrder(candidates, need);
                    var placed = 0; string? failure = null;
                    foreach (var d in order)
                    {
                        if (placed >= need) break;
                        var before = unplaced.Count;
                        if (PlaceOne(r, days[d], d, input, blocks, unplaced, usedKeys, previous, week: true, monday)) placed++;
                        else { failure = unplaced[^1].Reason; unplaced.RemoveAt(unplaced.Count - 1); }
                    }
                    if (placed < need) unplaced.Add(new(r.Id, monday, failure ?? "no_free_window", true));
                }
            }
        }

        // tasks take what the routines left (routines win the free time)
        if (input.Tasks is { Count: > 0 } tasks) PlanTasks(input, tasks, days, today, blocks, unplaced, usedKeys, previous);

        return new(blocks.OrderBy(b => b.Start).ThenBy(b => b.Key, StringComparer.Ordinal).ToList(), unplaced.OrderBy(u => u.Day).ThenBy(u => u.RoutineId).ToList());
    }

    // ---------- one day ----------

    private static Day BuildDay(PlanInput input, DateOnly date, DateTimeOffset? notBefore, DateTimeOffset frozenUntil)
    {
        var zone = input.Zone;
        var day = new Day { Date = date, Zone = zone, WindowStart = ToInstant(date, input.Rules.DayStart, zone), WindowEnd = ToInstant(date, input.Rules.DayEnd, zone) };
        if (notBefore is { } nb && nb > day.WindowStart) day.WindowStart = nb;
        var obstacles = new List<(DateTimeOffset S, DateTimeOffset E)>();
        foreach (var b in input.Busy.Where(b => b.End > b.Start))
        {
            var (before, after) = b.Kind == "appointment" ? (input.Rules.BufferAppointmentBefore, input.Rules.BufferAppointmentAfter) : (input.Rules.BufferEventBefore, input.Rules.BufferEventAfter);
            obstacles.Add((b.Start.AddMinutes(-before), b.End.AddMinutes(after)));
            if (!b.Other && Overlaps(b.Start, b.End, day.WindowStart.AddHours(-12), day.WindowEnd.AddHours(12))) day.WorkRuns.Add((b.Start, b.End));
        }
        foreach (var e in input.Existing)
        {
            var frozen = e.State == "done" || (e.State == "planned" && (e.Pinned || e.Start < frozenUntil));
            if (!frozen) continue;
            obstacles.Add((e.Start, e.End));
            if (LocalDate(e.Start, zone) == date) day.PlannedMinutes += (int)(e.End - e.Start).TotalMinutes;
        }
        day.Free = Subtract([(day.WindowStart, day.WindowEnd)], Merge(obstacles));
        return day;
    }

    private static bool Fits(RoutineSpec r, Day day, DateTimeOffset start, DateTimeOffset end, int maxMinutes)
    {
        var (wf, wt) = Window(r, day.Date, day);
        if (start < wf || end > wt) return false;
        if (day.PlannedMinutes + (int)(end - start).TotalMinutes > maxMinutes) return false;
        if (!day.Free.Any(f => f.S <= start && f.E >= end)) return false;
        var gap = TimeSpan.FromMinutes(r.MinGapMinutes);
        return !day.Placed.Any(p => p.Routine == r.Id && start < p.E + gap && end > p.S - gap);
    }

    private static (DateTimeOffset From, DateTimeOffset To) Window(RoutineSpec r, DateOnly date, Day day) => (ToInstant(date, r.WindowFrom, day.Zone), ToInstant(date, r.WindowTo, day.Zone));

    private static void Put(Day day, RoutineSpec r, DateTimeOffset start, DateTimeOffset end)
    {
        day.Free = Subtract(day.Free, [(start, end)]);
        day.PlannedMinutes += (int)(end - start).TotalMinutes;
        day.Placed.Add((r.Id, start, end));
    }

    /// <returns>true when a block was placed; otherwise an <see cref="Unplaced"/> with the reason is added.</returns>
    private static bool PlaceOne(RoutineSpec r, Day day, DateOnly date, PlanInput input, List<PlannedBlock> blocks, List<Unplaced> unplaced, HashSet<string> usedKeys,
        Dictionary<string, ExistingBlock> previous, bool week, DateOnly unplacedDay)
    {
        var minutes = TimeSpan.FromMinutes(r.Minutes);
        var gap = TimeSpan.FromMinutes(r.MinGapMinutes);
        var (wf, wt) = Window(r, date, day);
        DateTimeOffset? at = null;
        if (day.PlannedMinutes + r.Minutes <= input.Rules.MaxPlannedMinutes)
        {
            if (!r.Flexible)
            {
                if (wf >= day.WindowStart && wf + minutes <= wt && wf + minutes <= day.WindowEnd && day.Free.Any(f => f.S <= wf && f.E >= wf + minutes) && !Collides(day, r.Id, wf, wf + minutes, gap)) at = wf;
            }
            else
            {
                foreach (var f in day.Free)
                {
                    var s = f.S > wf ? f.S : wf;
                    var e = f.E < wt ? f.E : wt;
                    // push the start past siblings of the same routine (the gap between two blocks of one routine)
                    foreach (var p in day.Placed.Where(p => p.Routine == r.Id).OrderBy(p => p.S))
                        if (s < p.E + gap && s + minutes > p.S - gap) s = p.E + gap;
                    if (s + minutes <= e && s >= f.S) { at = s; break; }
                }
            }
        }
        if (at is not { } start)
        {
            unplaced.Add(new(r.Id, unplacedDay, WhyNot(r, day, date, input.Rules.MaxPlannedMinutes, wf, wt, minutes), week));
            return false;
        }
        Put(day, r, start, start + minutes);
        var key = NewKey(r.Id, date, usedKeys, blocks);
        var old = previous.Values.Where(p => p.RoutineId == r.Id && LocalDate(p.Start, input.Zone) == date && !blocks.Any(b => b.Key == p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal).FirstOrDefault();
        string reason = "new"; DateTimeOffset? prevStart = null;
        if (old is not null)
        {
            key = old.Key; prevStart = old.Start;
            reason = input.Busy.Any(b => Overlaps(old.Start, old.End, b.Start.AddMinutes(-BufferBefore(input.Rules, b)), b.End.AddMinutes(BufferAfter(input.Rules, b)))) ? "pushed_by_date" : "rearranged";
        }
        blocks.Add(new(key, r.Id, start, start + minutes, reason, prevStart));
        return true;
    }

    private static string WhyNot(RoutineSpec r, Day day, DateOnly date, int maxMinutes, DateTimeOffset wf, DateTimeOffset wt, TimeSpan minutes)
    {
        if (day.PlannedMinutes + r.Minutes > maxMinutes) return "daily_limit";
        var inWindow = day.Free.Select(f => (S: f.S > wf ? f.S : wf, E: f.E < wt ? f.E : wt)).Where(x => x.E > x.S).ToList();
        if (r.Flexible && inWindow.Sum(x => (x.E - x.S).TotalMinutes) >= r.Minutes && !inWindow.Any(x => x.E - x.S >= minutes)) return "no_gap_long_enough";
        return "no_free_window";
    }

    private static bool Collides(Day day, Guid routine, DateTimeOffset s, DateTimeOffset e, TimeSpan gap) => day.Placed.Any(p => p.Routine == routine && s < p.E + gap && e > p.S - gap);

    private static string NewKey(Guid routine, DateOnly date, HashSet<string> used, List<PlannedBlock> blocks)
    {
        for (var n = 0; ; n++)
        {
            var key = $"{routine:N}|{date:yyyy-MM-dd}|{n}";
            if (!used.Contains(key) && !blocks.Any(b => b.Key == key)) return key;
        }
    }

    // ---------- tasks ----------

    public const double NoDueShare = 0.8;

    private static void PlanTasks(PlanInput input, IReadOnlyList<TaskSpec> tasks, Dictionary<DateOnly, Day> days, DateOnly today, List<PlannedBlock> blocks, List<Unplaced> unplaced, HashSet<string> usedKeys, Dictionary<string, ExistingBlock> previous)
    {
        var zone = input.Zone;
        var ordered = tasks.OrderBy(t => t.DueOn is null).ThenBy(t => t.DueOn).ThenBy(t => t.Priority).ThenByDescending(t => t.SkipCount).ThenBy(t => t.Order).ThenBy(t => t.Id).ToList();
        var left = new Dictionary<Guid, int>();
        foreach (var task in ordered)
        {
            // what the person placed or what is under way counts as laid
            var remaining = task.MinutesLeft - (int)input.Existing.Where(e => e.RoutineId == task.Id && e.State == "planned" && !previous.ContainsKey(e.Key)).Sum(e => (e.End - e.Start).TotalMinutes);
            bool DayOk(DateOnly d, bool strict) => !Removed(d) && d >= Earliest(task, today) && (task.DueOn is not { } due || due < today || d <= (strict ? due.AddDays(-1) : due));      // overdue (due before today): as soon as possible from today
            // a block the person removed or took back: that day is not laid again
            bool Removed(DateOnly d) => input.Existing.Any(e => e.RoutineId == task.Id && e.State == "cancelled" && LocalDate(e.Start, zone) == d);
            int Limit(DateOnly d) => task.DueOn is null ? (int)(input.Rules.MaxPlannedMinutes * NoDueShare) : input.Rules.MaxPlannedMinutes;

            // keep the blocks made before where they still fit
            foreach (var prev in previous.Values.Where(p => p.RoutineId == task.Id).OrderBy(p => p.Start).ThenBy(p => p.Key, StringComparer.Ordinal))
            {
                var d = LocalDate(prev.Start, zone);
                var minutes = (int)(prev.End - prev.Start).TotalMinutes;
                if (remaining < minutes || !days.TryGetValue(d, out var ds) || !DayOk(d, strict: false)) continue;
                if (ds.PlannedMinutes + minutes > Limit(d) || prev.Start < ds.WindowStart || prev.End > ds.WindowEnd || !ds.Free.Any(f => f.S <= prev.Start && f.E >= prev.End)) continue;
                PutRaw(ds, task.Id, prev.Start, prev.End);
                blocks.Add(new(prev.Key, task.Id, prev.Start, prev.End, "kept", null));
                remaining -= minutes;
            }
            left[task.Id] = remaining;
        }

        // then the rest is placed, in the same order (the blocks that stay were reserved first: no churn)
        foreach (var task in ordered)
        {
            // a repeating task whose day lies behind the plan's days waits for it: nothing is missing
            if (task.Repeats && Earliest(task, today) > days.Keys.Max()) continue;
            var remaining = left[task.Id];
            bool DayOk(DateOnly d, bool strict) => !Removed(d) && d >= Earliest(task, today) && (task.DueOn is not { } due || due < today || d <= (strict ? due.AddDays(-1) : due));      // overdue (due before today): as soon as possible from today
            // a block the person removed or took back: that day is not laid again
            bool Removed(DateOnly d) => input.Existing.Any(e => e.RoutineId == task.Id && e.State == "cancelled" && LocalDate(e.Start, zone) == d);
            int Limit(DateOnly d) => task.DueOn is null ? (int)(input.Rules.MaxPlannedMinutes * NoDueShare) : input.Rules.MaxPlannedMinutes;
            string? failure = null;
            while (remaining > 0)
            {
                var chunk = !task.Splittable ? remaining : Math.Min(remaining, Math.Max(task.MinPart, 45));
                if (task.Splittable && remaining - chunk is > 0 and var rest && rest < task.MinPart) chunk = remaining;      // no sliver at the end
                var length = TimeSpan.FromMinutes(chunk);
                var placed = false;
                foreach (var strict in new[] { true, false })
                {
                    foreach (var d in days.Keys.OrderBy(x => x).Where(x => DayOk(x, strict)))
                    {
                        var ds = days[d];
                        if (task.Splittable && strict && blocks.Any(b => b.RoutineId == task.Id && LocalDate(b.Start, zone) == d)) continue;        // spread the parts over days first
                        if (ds.PlannedMinutes + chunk > Limit(d)) { failure ??= "daily_limit"; continue; }
                        var f = ds.Free.FirstOrDefault(f => f.E - f.S >= length);
                        if (f.E == default) { failure = ds.Free.Sum(x => (x.E - x.S).TotalMinutes) >= chunk ? "no_gap_long_enough" : (failure ?? "no_free_window"); continue; }
                        var start = f.S;
                        PutRaw(ds, task.Id, start, start + length);
                        var old = previous.Values.Where(p => p.RoutineId == task.Id && LocalDate(p.Start, zone) == d && !blocks.Any(b => b.Key == p.Key)).OrderBy(p => p.Key, StringComparer.Ordinal).FirstOrDefault();
                        var key = old?.Key ?? NewKey(task.Id, d, usedKeys, blocks);
                        var reason = old is null ? "new" : input.Busy.Any(b => Overlaps(old.Start, old.End, b.Start.AddMinutes(-BufferBefore(input.Rules, b)), b.End.AddMinutes(BufferAfter(input.Rules, b)))) ? "pushed_by_date" : "rearranged";
                        blocks.Add(new(key, task.Id, start, start + length, reason, old?.Start));
                        placed = true;
                        break;
                    }
                    if (placed) break;
                }
                if (!placed)
                {
                    var reason = task.DueOn is { } dd && dd < today ? "overdue" : task.DueOn is not null && failure is not "daily_limit" ? "due_before_room" : (failure ?? "no_free_window");     // "this does not fit before Friday"
                    unplaced.Add(new(task.Id, task.DueOn is { } du && du >= today ? du : days.Keys.Min(), reason, false));
                    break;
                }
                remaining -= chunk;
            }
        }
    }

    /// <summary>The first day a task may be laid: not before today and its start; one of a repeating task not before its due day either (done today, its next one is not for today). Overdue: at once.</summary>
    private static DateOnly Earliest(TaskSpec task, DateOnly today)
    {
        var from = task.NotBefore is { } nb && nb > today ? nb : today;
        return task.Repeats && task.DueOn is { } due && due > from ? due : from;
    }

    private static void PutRaw(Day day, Guid owner, DateTimeOffset start, DateTimeOffset end)
    {
        day.Free = Subtract(day.Free, [(start, end)]);
        day.PlannedMinutes += (int)(end - start).TotalMinutes;
        day.Placed.Add((owner, start, end));
    }

    // ---------- breaks after a stretch of dates ----------

    private static void PlanBreaks(RoutineSpec r, Dictionary<DateOnly, Day> days, PlanInput input, List<PlannedBlock> blocks, List<Unplaced> unplaced, HashSet<string> usedKeys, Dictionary<string, ExistingBlock> previous)
    {
        if (r.AfterWorkMinutes is not { } after) return;
        foreach (var d in days.Keys.OrderBy(x => x).Where(x => Allowed(r, x)))
        {
            var day = days[d];
            // stretches of dates with less than five minutes between them are one stretch
            var runs = new List<(DateTimeOffset S, DateTimeOffset E)>();
            foreach (var w in day.WorkRuns.Where(w => w.E > day.WindowStart && w.S < day.WindowEnd).OrderBy(w => w.S).ThenBy(w => w.E))
            {
                if (runs.Count > 0 && w.S <= runs[^1].E.AddMinutes(RunGapMinutes)) runs[^1] = (runs[^1].S, w.E > runs[^1].E ? w.E : runs[^1].E);
                else runs.Add(w);
            }
            foreach (var run in runs.Where(x => (x.E - x.S).TotalMinutes >= after))
            {
                // the name of a break is the start of the stretch it follows: it does not depend on which stretches are still ahead, so a later run finds the same name
                var startLocal = TimeZoneInfo.ConvertTime(run.S, input.Zone);
                var key = $"{r.Id:N}|{d:yyyy-MM-dd}|b{startLocal:HHmm}";
                // done, skipped, removed, moved by the person, or already laid and about to start (not ours to move any more): this stretch has its break
                if (input.Existing.Any(e => e.Key == key && (e.State != "planned" || e.Pinned || !previous.ContainsKey(e.Key)))) continue;
                var minutes = TimeSpan.FromMinutes(r.Minutes);
                var (wf, wt) = Window(r, d, day);
                DateTimeOffset? at = null;
                if (day.PlannedMinutes + r.Minutes <= input.Rules.MaxPlannedMinutes)
                    foreach (var f in day.Free)
                    {
                        var s = new[] { f.S, wf, run.E }.Max();
                        var e = f.E < wt ? f.E : wt;
                        if (s + minutes <= e) { at = s; break; }
                    }
                if (at is not { } start) { unplaced.Add(new(r.Id, d, WhyNot(r, day, d, input.Rules.MaxPlannedMinutes, wf, wt, minutes), false)); continue; }
                Put(day, r, start, start + minutes);
                previous.TryGetValue(key, out var old);
                var reason = old is null ? "new" : old.Start == start ? "kept" : "rearranged";
                blocks.Add(new(key, r.Id, start, start + minutes, reason, old?.Start));
            }
        }
    }

    // ---------- rules of a routine ----------

    private static bool Allowed(RoutineSpec r, DateOnly d) =>
        (r.DaysMask & (1 << (((int)d.DayOfWeek + 6) % 7))) != 0 && (r.StartsOn is not { } s || d >= s) && (r.EndsOn is not { } e || d <= e);

    private static int WeekCount(RoutineSpec r, DateOnly anyDay, List<PlannedBlock> blocks, PlanInput input, Dictionary<string, ExistingBlock> previous, TimeZoneInfo zone)
    {
        var monday = Monday(anyDay);
        bool InDay(DateOnly d) => d >= monday && d < monday.AddDays(7);
        return blocks.Count(b => b.RoutineId == r.Id && InDay(LocalDate(b.Start, zone)))
            + input.Existing.Count(e => e.RoutineId == r.Id && InDay(StandsFor(e, zone)) && !previous.ContainsKey(e.Key) && (e.State == "done" || (e.State == "planned")));
    }

    /// <summary>The days a weekly routine is tried on, in order: spread over the week (a routine three times a week prefers Monday, Wednesday and Friday to three days in a row), then the rest.</summary>
    public static List<DateOnly> SpreadOrder(List<DateOnly> candidates, int need)
    {
        var ordered = candidates.OrderBy(d => d).ToList();
        if (ordered.Count == 0) return ordered;
        var picks = new List<DateOnly>();
        var k = Math.Min(need, ordered.Count);
        for (var i = 0; i < k; i++) { var d = ordered[(int)Math.Floor((i + 0.5) * ordered.Count / k)]; if (!picks.Contains(d)) picks.Add(d); }
        picks.AddRange(ordered.Where(d => !picks.Contains(d)));
        return picks;
    }

    private static int BufferBefore(PlanRules r, BusySpan b) => b.Kind == "appointment" ? r.BufferAppointmentBefore : r.BufferEventBefore;
    private static int BufferAfter(PlanRules r, BusySpan b) => b.Kind == "appointment" ? r.BufferAppointmentAfter : r.BufferEventAfter;

    // ---------- time ----------

    /// <summary>The day a block counts for: one the person placed or moved (pinned) keeps the day in its name (<c>routine|day|number</c>; of a weekly routine the Monday), wherever it lies now; any other the day it lies on.</summary>
    public static DateOnly StandsFor(ExistingBlock e, TimeZoneInfo zone) =>
        e.Pinned && e.Key.Split('|') is [_, var name, ..] && DateOnly.TryParseExact(name, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : LocalDate(e.Start, zone);

    public static DateOnly LocalDate(DateTimeOffset t, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, zone).DateTime);
    public static DateOnly Monday(DateOnly d) => d.AddDays(-(((int)d.DayOfWeek + 6) % 7));

    /// <summary>A local date and time as an instant. A time that does not exist (the hour skipped in spring) moves forward; one that exists twice (autumn) is the first.</summary>
    public static DateTimeOffset ToInstant(DateOnly date, TimeOnly time, TimeZoneInfo zone)
    {
        var local = date.ToDateTime(time);
        if (zone.IsInvalidTime(local)) local = local.AddHours(1);
        var offset = zone.IsAmbiguousTime(local) ? zone.GetAmbiguousTimeOffsets(local).Max() : zone.GetUtcOffset(local);
        return new DateTimeOffset(local, offset).ToUniversalTime();
    }

    private static DateTimeOffset RoundUp(DateTimeOffset t)
    {
        var ticks = TimeSpan.FromMinutes(RoundMinutes).Ticks;
        return new DateTimeOffset((t.UtcTicks + ticks - 1) / ticks * ticks, TimeSpan.Zero);
    }

    private static bool Overlaps(DateTimeOffset a, DateTimeOffset b, DateTimeOffset c, DateTimeOffset d) => a < d && b > c;

    private static List<(DateTimeOffset S, DateTimeOffset E)> Merge(List<(DateTimeOffset S, DateTimeOffset E)> spans)
    {
        var result = new List<(DateTimeOffset S, DateTimeOffset E)>();
        foreach (var s in spans.OrderBy(x => x.S).ThenBy(x => x.E))
            if (result.Count > 0 && s.S <= result[^1].E) result[^1] = (result[^1].S, s.E > result[^1].E ? s.E : result[^1].E);
            else result.Add(s);
        return result;
    }

    private static List<(DateTimeOffset S, DateTimeOffset E)> Subtract(List<(DateTimeOffset S, DateTimeOffset E)> free, List<(DateTimeOffset S, DateTimeOffset E)> cut)
    {
        var result = new List<(DateTimeOffset S, DateTimeOffset E)>();
        foreach (var f in free)
        {
            var parts = new List<(DateTimeOffset S, DateTimeOffset E)> { f };
            foreach (var c in cut)
            {
                var next = new List<(DateTimeOffset S, DateTimeOffset E)>();
                foreach (var p in parts)
                {
                    if (c.E <= p.S || c.S >= p.E) { next.Add(p); continue; }
                    if (c.S > p.S) next.Add((p.S, c.S));
                    if (c.E < p.E) next.Add((c.E, p.E));
                }
                parts = next;
            }
            result.AddRange(parts);
        }
        return result.Where(x => x.E > x.S).OrderBy(x => x.S).ToList();
    }
}

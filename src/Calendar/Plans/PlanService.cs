using System.Text.Json;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Planner;
using Calendar.Sync;

namespace Calendar.Plans;

public sealed record RunResult(Guid? RunId, int Created, int Moved, int Removed, int Unplaced);

/// <summary>
/// Makes a plan for a person: loads what the planner needs, calls the pure planner, and writes the result as one run (ARCHITECTURE.md 4 and 5). Blocks go into the own
/// calendar only through the queue that the one write path sends (GoogleWriter); without Google they are kept here and put into the calendar when it is connected.
/// </summary>
public sealed class PlanService(PlanStore plans, RoutineStore routines, Calendar.Tasks.TaskStore taskStore, PlanSettingsStore settingsStore, EntryStore entries, GoogleStore google, GoogleSyncWorker worker, TimeProvider clock)
{
    public async Task<RunResult> RunAsync(Guid userId, string by, CancellationToken ct)
    {
        var started = clock.GetUtcNow();
        var s = await settingsStore.GetAsync(userId, ct);
        var zone = GoogleWriter.Zone(s.Zone);
        var today = DayPlanner.LocalDate(started, zone);
        var last = today.AddDays(s.HorizonDays - 1);
        var from = DayPlanner.ToInstant(today, new TimeOnly(0, 0), zone);
        var to = DayPlanner.ToInstant(last.AddDays(1), new TimeOnly(0, 0), zone);

        // blocks nobody decided and whose day is over are skipped: counted, not dropped
        await entries.SkipPastBlocksAsync(userId, from, ct);

        var all = await routines.ListAsync(userId, activeOnly: false, ct);
        var specs = all.Where(r => r.Active).Select(r => new RoutineSpec(r.Id, r.Title, r.Kind, r.Minutes, r.PerPeriod, r.Times, r.DaysOfWeek, TimeOnly.Parse(r.WindowFrom), TimeOnly.Parse(r.WindowTo),
            r.Flexible, r.MinGapMinutes, r.AfterWorkMinutes, r.Priority, r.StartsOn, r.EndsOn)).ToList();
        var openTasks = await taskStore.OpenAsync(userId, ct);
        var taskSpecs = openTasks.Select((t, i) => new TaskSpec(t.Id, t.Title, Math.Max(0, t.Minutes - t.MinutesDone), t.MinPartMinutes, t.Splittable, t.DueOn, t.NotBefore, t.Priority, t.SkipCount, i)).Where(t => t.MinutesLeft > 0).ToList();
        var existing = await plans.ExistingAsync(userId, from.AddDays(-1), to.AddDays(1), ct);
        existing = [.. existing, .. await plans.OrphansAsync(userId, started, ct)];        // blocks of a routine or task that is gone are swept away by this run
        var mine = await plans.BusyAsync(userId, from.AddDays(-1), to.AddDays(1), ct);
        var others = (await entries.ListFamilyAsync(userId, from.AddDays(-1), to.AddDays(1), 1000, ct)).Where(e => !e.AllDay).Select(e => new BusySpan(e.Start, e.End, "event", Other: true));

        var rules = new PlanRules(TimeOnly.Parse(s.DayStart), TimeOnly.Parse(s.DayEnd), s.MaxPlannedMinutes, s.BufferEventBefore, s.BufferEventAfter, s.BufferAppointmentBefore, s.BufferAppointmentAfter);
        var input = new PlanInput(started, zone, today, last, rules, [.. mine, .. others],
            specs, existing.Select(e => new ExistingBlock(e.Key, e.RoutineId, e.Start, e.End, e.State, e.Pinned)).ToList(), taskSpecs);
        var output = DayPlanner.Plan(input);

        // what the planner may change: blocks it made, still planned, not placed by hand, not starting within the next half hour, from today on
        var frozenUntil = started.AddMinutes(DayPlanner.FrozenMinutes);
        var movable = existing.Where(e => e.State == "planned" && !e.Pinned && e.Start >= frozenUntil && DayPlanner.LocalDate(e.Start, zone) >= today).ToDictionary(e => e.Key);
        var titles = all.ToDictionary(r => r.Id);
        var created = new List<PlanStore.Created>(); var moved = new List<PlanStore.Moved>(); var kept = new HashSet<string>();
        foreach (var b in output.Blocks)
        {
            if (movable.TryGetValue(b.Key, out var old))
            {
                kept.Add(b.Key);
                if (old.Start != b.Start || old.End != b.End) moved.Add(new(old, b.Start, b.End, b.Reason));
            }
            else
            {
                if (titles.TryGetValue(b.RoutineId, out var r)) created.Add(new(Guid.CreateVersion7(), b.Key, b.RoutineId, r.Title, r.Kind == "break" ? "break" : "routine", b.Start, b.End, b.Reason));
                else { var task = openTasks.First(t => t.Id == b.RoutineId); created.Add(new(Guid.CreateVersion7(), b.Key, b.RoutineId, task.Title, "task", b.Start, b.End, b.Reason, "task")); }
            }
        }
        var removed = movable.Values.Where(e => !kept.Contains(e.Key)).Select(e => new PlanStore.Removed(e, (titles.TryGetValue(e.RoutineId, out var rr) && rr.Active) || openTasks.Any(t => t.Id == e.RoutineId) ? "no_longer_fits" : "routine_gone")).ToList();

        var unplaced = JsonSerializer.SerializeToElement(output.Unplaced.Take(200).Select(u => new { u.RoutineId, day = u.Day.ToString("yyyy-MM-dd"), u.Reason, u.Week }), JsonSerializerOptions.Web);
        var own = await google.OwnCalendarAsync(userId, ct);
        var run = await plans.ApplyAsync(userId, by, s.Zone, own?.Id, created, moved, removed, unplaced, started, ct);
        if (run is not null && own is not null) worker.Nudge();
        return new(run, created.Count, moved.Count, removed.Count, output.Unplaced.Count);
    }

    /// <summary>
    /// A routine is deleted: its blocks that are still ahead and were not placed or decided by the person are removed, as a run that can be taken back. What is done,
    /// skipped or placed by hand stays as an entry of its own.
    /// </summary>
    public async Task RemoveRoutineAsync(Guid userId, Guid routineId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var existing = await plans.ExistingAsync(userId, now, now.AddYears(1), ct);
        var removed = existing.Where(e => e.RoutineId == routineId && e.State == "planned" && !e.Pinned && e.Start >= now).Select(e => new PlanStore.Removed(e, "routine_gone")).ToList();
        if (removed.Count > 0) await plans.ApplyAsync(userId, "person", "UTC", null, [], [], removed, null, now, ct);
        if (removed.Count > 0) worker.Nudge();
    }

    /// <summary>Takes a run back (see <see cref="PlanStore.UndoAsync"/>); the writes to Google follow through the queue.</summary>
    public async Task<(int Undone, int Kept)?> UndoAsync(Guid userId, Guid runId, CancellationToken ct)
    {
        var result = await plans.UndoAsync(userId, runId, ct);
        worker.Nudge();
        return result;
    }
}

/// <summary>
/// Plans again when something came in (a date, a changed routine or setting: after a quiet minute, so ten changes make one run) and once every morning.
/// It works without Google. State is in the tables, not in memory.
/// </summary>
public sealed class PlanWorker(PlanStore plans, RoutineStore routines, PlanSettingsStore settings, PlanService service, OverviewService overview, OverviewStore overviews, TimeProvider clock, ILogger<PlanWorker> log) : BackgroundService
{
    public const int MorningHour = 5;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnceAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogError("Planning round failed: {Type}", e.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(15), stop); } catch (OperationCanceledException) { return; }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        await plans.PurgeOldRunsAsync(ct);
        await overviews.PurgeOldAsync(ct);
        foreach (var user in await plans.DueUsersAsync(ct))
        {
            try { await service.RunAsync(user, "event", ct); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError("A plan failed: {Type}", e.GetType().Name); await plans.MarkDirtyAsync(user, ct); }
        }
        var now = clock.GetUtcNow();
        foreach (var user in await routines.UsersWithActiveRoutinesAsync(ct))
        {
            try
            {
                var zone = GoogleWriter.Zone((await settings.GetAsync(user, ct)).Zone);
                var local = TimeZoneInfo.ConvertTime(now, zone);
                var day = DateOnly.FromDateTime(local.DateTime);
                if (local.Hour < MorningHour || await plans.LastMorningAsync(user, ct) is { } last && last >= day) continue;
                await service.RunAsync(user, "morning", ct);
                try { await overview.StoreAsync(user, day, ct); }          // the plain overview of the day; if it fails the plan stays and the page makes it on the spot
                catch (Exception e) when (e is not OperationCanceledException) { log.LogError("The overview failed: {Type}", e.GetType().Name); }
                await plans.SetMorningAsync(user, day, ct);          // only after it worked: a failed morning run is tried again
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError("The morning plan failed: {Type}", e.GetType().Name); }
        }
    }
}

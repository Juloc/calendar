using Calendar.Entries;
using Calendar.Google;
using Microsoft.Extensions.Hosting;

namespace Calendar.Plans;

/// <summary>
/// Plans again when something came in (a date, a changed routine or setting: after a quiet minute, so ten changes make one run) and once every morning.
/// It works without Google. State is in the tables, not in memory.
/// </summary>
public sealed class PlanWorker(PlanStore plans, PlanSettingsStore settings, PlanService service, OverviewService overview, OverviewStore overviews, Calendar.Notices.DayNotices notices, TimeProvider clock, ILogger<PlanWorker> log) : BackgroundService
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
        foreach (var user in await plans.MorningUsersAsync(ct))
        {
            try
            {
                var zone = GoogleWriter.Zone((await settings.GetAsync(user, ct)).Zone);
                var local = TimeZoneInfo.ConvertTime(now, zone);
                var day = DateOnly.FromDateTime(local.DateTime);
                if (local.Hour < MorningHour || await plans.LastMorningAsync(user, ct) is { } last && last >= day) continue;
                if (await plans.IsDirtyAsync(user, ct)) continue;          // a change waits: its own run comes first and is labelled "event"; the morning run follows on a later round
                await service.RunAsync(user, "morning", ct);
                try { await overview.StoreAsync(user, day, ct); }          // the plain overview of the day; if it fails the plan stays and the page makes it on the spot
                catch (Exception e) when (e is not OperationCanceledException) { log.LogError("The overview failed: {Type}", e.GetType().Name); }
                await plans.SetMorningAsync(user, day, ct);          // only after it worked: a failed morning run is tried again
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError("The morning plan failed: {Type}", e.GetType().Name); }
        }
        await notices.RunOnceAsync(now, ct);          // after the plans: the morning line and what did not fit are of the plan just made
    }
}

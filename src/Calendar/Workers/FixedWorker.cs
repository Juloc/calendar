namespace Calendar.Fixed;

/// <summary>Background work for fixed dates (SVC-01: the job is a worker, the reading of a feed is <see cref="FixedService"/>). It works without a Google connection. One bad feed never stops the others.</summary>
public sealed class FixedWorker(FixedStore store, FixedService service, ILogger<FixedWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnceAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogError("Fixed dates round failed: {Type}", e.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(60), stop); } catch (OperationCanceledException) { return; }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        foreach (var source in await store.DueAsync(5, ct))                    // a few per round: a slow feed cannot hold up the rest for long
        {
            try { await service.RefreshAsync(source, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError("A feed round failed: {Type}", e.GetType().Name); }
        }
        foreach (var userId in await store.DueBirthdayUsersAsync(ct))
        {
            try { await service.RebuildBirthdaysAsync(userId, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError("The birthdays failed: {Type}", e.GetType().Name); }
        }
    }
}

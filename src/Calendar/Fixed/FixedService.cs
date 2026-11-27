using Calendar.Entries;
using Calendar.Google;

namespace Calendar.Fixed;

/// <summary>Reads a link, or builds the birthdays, and replaces what the source shows. A feed that fails keeps what it showed and is tried again later with a growing wait.</summary>
public sealed class FixedService(FixedStore store, FeedFetcher fetcher, PlanSettingsStore plan, TimeProvider clock, ILogger<FixedService> log)
{
    public static readonly TimeSpan Ok = TimeSpan.FromHours(6);

    /// <summary>The window the entries are made for (the same as for Google events): a week back, a hundred and twenty days ahead.</summary>
    public (DateTimeOffset From, DateTimeOffset To) Window() { var now = clock.GetUtcNow(); return (now.AddDays(-7), now.AddDays(120)); }

    /// <summary>The wait after a failure: an hour, doubling, at most a day.</summary>
    public static TimeSpan FailWait(int streak) => TimeSpan.FromHours(Math.Min(Math.Pow(2, Math.Clamp(streak, 0, 5)), 24));

    public const int ParseSeconds = 5;

    /// <summary>
    /// Reads the text of a feed into occurrences inside the window, off the calling thread, with one budget of steps for the whole feed and a time limit
    /// (a hostile feed is refused as "too_complex" and ties up nothing).
    /// </summary>
    public async Task<List<Occurrence>> ExpandAsync(string text, TimeZoneInfo zone, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(ParseSeconds));
        var (from, to) = Window();
        try { return await Task.Run(() => IcsParser.Expand(IcsParser.Parse(text, zone, out _), from, to, new ParseBudget(ParseBudget.DefaultSteps, limit.Token)), limit.Token); }
        catch (IcsTooComplexException) { throw new FeedException("too_complex"); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new FeedException("too_complex"); }
    }

    /// <summary>Fetches the link and checks that it can be read (used before a link is kept); returns the text so it is not fetched twice.</summary>
    public async Task<string> CheckAsync(string url, Guid userId, CancellationToken ct)
    {
        var text = await fetcher.FetchAsync(url, ct);
        await ExpandAsync(text, GoogleWriter.Zone((await plan.GetAsync(userId, ct)).Zone), ct);
        return text;
    }

    /// <returns>null when it worked, else a fixed error code. <paramref name="text"/>: the feed as it was just fetched, if it was.</returns>
    public async Task<string?> RefreshAsync(SourceRow source, CancellationToken ct, string? text = null)
    {
        var settings = await plan.GetAsync(source.UserId, ct);
        var zone = GoogleWriter.Zone(settings.Zone);
        try
        {
            text ??= await fetcher.FetchAsync(source.Url, ct);
            var items = await ExpandAsync(text, zone, ct);
            await store.ReplaceEntriesAsync(source.UserId, source.Id, settings.Zone, "other", items, ct);
            await store.SaveResultAsync(source.Id, null, clock.GetUtcNow() + Ok, 0, ct);
            return null;
        }
        catch (FeedException e)
        {
            log.LogWarning("A feed failed: {Code}", e.Code);                 // the code only, never the address
            await store.SaveResultAsync(source.Id, e.Code, clock.GetUtcNow() + FailWait(source.FailStreak + 1), source.FailStreak + 1, ct);
            return e.Code;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError("A feed could not be read: {Type} {State} {Constraint}", e.GetType().Name, (e as Npgsql.PostgresException)?.SqlState, (e as Npgsql.PostgresException)?.ConstraintName);
            await store.SaveResultAsync(source.Id, "unreadable", clock.GetUtcNow() + FailWait(source.FailStreak + 1), source.FailStreak + 1, ct);
            return "unreadable";
        }
    }

    /// <summary>Makes the entries of all the person's birthdays inside the window (also when there are none: it then removes the old ones).</summary>
    public async Task RebuildBirthdaysAsync(Guid userId, CancellationToken ct)
    {
        var settings = await plan.GetAsync(userId, ct);
        var zone = GoogleWriter.Zone(settings.Zone);
        var (from, to) = Window();
        var items = (await store.BirthdaysAsync(userId, ct)).SelectMany(b => IcsParser.BirthdayOccurrences(b.Name, b.Month, b.Day, b.Year, from, to, zone)).OrderBy(o => o.Start).ToList();
        var source = await store.BirthdaySourceAsync(userId, ct);
        await store.ReplaceEntriesAsync(userId, source, settings.Zone, "birthday", items, ct);
        await store.ScheduleBirthdaysAsync(userId, clock.GetUtcNow().AddHours(12), ct);           // the window moves with the days
    }
}

/// <summary>Background work for fixed dates. It works without a Google connection. One bad feed never stops the others.</summary>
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

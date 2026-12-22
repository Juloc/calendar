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

    /// <summary>Fetches the link and reads it (used before a link is kept); returns the occurrences, so the feed is neither fetched nor read twice.</summary>
    public async Task<List<Occurrence>> CheckAsync(string url, Guid userId, CancellationToken ct)
    {
        var text = await fetcher.FetchAsync(url, ct);
        return await ExpandAsync(text, GoogleWriter.Zone((await plan.GetAsync(userId, ct)).Zone), ct);
    }

    /// <returns>null when it worked, else a fixed error code. <paramref name="items"/>: the feed as it was just fetched and read (by <see cref="CheckAsync"/>); then nothing is fetched or read again.</returns>
    public async Task<string?> RefreshAsync(SourceRow source, CancellationToken ct, List<Occurrence>? items = null)
    {
        var settings = await plan.GetAsync(source.UserId, ct);
        var zone = GoogleWriter.Zone(settings.Zone);
        try
        {
            items ??= await ExpandAsync(await fetcher.FetchAsync(source.Url, ct), zone, ct);
            await store.ReplaceEntriesAsync(source.UserId, source.Id, settings.Zone, "other", items, ct);
            await store.SaveResultAsync(source.UserId, source.Id, null, clock.GetUtcNow() + Ok, 0, ct);
            return null;
        }
        catch (FeedException e)
        {
            log.LogWarning("A feed failed: {Code}", e.Code);                 // the code only, never the address
            await store.SaveResultAsync(source.UserId, source.Id, e.Code, clock.GetUtcNow() + FailWait(source.FailStreak + 1), source.FailStreak + 1, ct);
            return e.Code;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError("A feed could not be read: {Type} {State} {Constraint}", e.GetType().Name, (e as Npgsql.PostgresException)?.SqlState, (e as Npgsql.PostgresException)?.ConstraintName);
            await store.SaveResultAsync(source.UserId, source.Id, "unreadable", clock.GetUtcNow() + FailWait(source.FailStreak + 1), source.FailStreak + 1, ct);
            return "unreadable";
        }
    }

    private List<Occurrence> BirthdayDates(IEnumerable<BirthdayRow> birthdays, TimeZoneInfo zone)
    {
        var (from, to) = Window();
        return [.. birthdays.SelectMany(b => IcsParser.BirthdayOccurrences(b.Name, b.Month, b.Day, b.Year, from, to, zone)).OrderBy(o => o.Start)];
    }

    /// <summary>The same in the transaction of a change to a birthday, so the dates and the journal go with it.</summary>
    public async ValueTask RebuildBirthdaysAsync(Base.Data.SqlTx tx, Guid userId, CancellationToken ct)
    {
        var settings = await plan.GetAsync(userId, ct);
        var source = await FixedStore.BirthdaySourceAsync(tx, userId, ct);
        var rows = await tx.QueryAsync(FixedStore.BirthdaysSql, FixedStore.ReadBirthday, ct, userId);
        await FixedStore.ReplaceEntriesAsync(tx, userId, source, settings.Zone, "birthday", BirthdayDates(rows, GoogleWriter.Zone(settings.Zone)), ct);
        await tx.ExecAsync("update fixed_source set next_fetch_at = $2 where user_id = $1 and kind = 'birthdays'", ct, userId, clock.GetUtcNow().AddHours(12));
    }

    /// <summary>Makes the entries of all the person's birthdays inside the window (also when there are none: it then removes the old ones).</summary>
    public async Task RebuildBirthdaysAsync(Guid userId, CancellationToken ct)
    {
        var settings = await plan.GetAsync(userId, ct);
        var zone = GoogleWriter.Zone(settings.Zone);
        var items = BirthdayDates(await store.BirthdaysAsync(userId, ct), zone);
        var source = await store.BirthdaySourceAsync(userId, ct);
        await store.ReplaceEntriesAsync(userId, source, settings.Zone, "birthday", items, ct);
        await store.ScheduleBirthdaysAsync(userId, clock.GetUtcNow().AddHours(12), ct);           // the window moves with the days
    }
}

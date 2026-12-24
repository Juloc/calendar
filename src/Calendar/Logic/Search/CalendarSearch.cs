using System.Globalization;
using Base.Accounts;
using Base.Service;
using Base.Ui;
using Base.Web.Desk;
using Calendar.Entries;
using Calendar.Fixed;
using Calendar.Pages;
using Calendar.Plans;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Search;

/// <summary>What the search found, apart by what it is: routines, birthdays, then entries (the person's own and of the calendars they read).</summary>
public sealed record CalendarHits(IReadOnlyList<SearchHit> Routines, IReadOnlyList<SearchHit> Birthdays, IReadOnlyList<SearchHit> Entries)
{
    public static readonly CalendarHits None = new([], [], []);

    /// <summary>The colour of each of <see cref="Entries"/> (0 to 9), in their order; the search page shows it (base's search panel has no colour).</summary>
    public IReadOnlyList<int> EntryCats { get; init; } = [];

    /// <summary>There are more entries after <see cref="Entries"/>: the search page loads them as the person scrolls.</summary>
    public bool More { get; init; }
}

/// <summary>
/// The words of the search turned into hits, pure. The entries come from <see cref="SearchEntries"/> (its SQL, its rights, its rule that % and _ are letters); routines and birthdays are matched here the same way (every word, plain letters).
/// A birthday is one hit at its next date and a routine one hit of its own, so the entries of birthdays and the planner's blocks are left out. The family's shared times are never searched: they have no words.
/// </summary>
public static class CalendarSearchHits
{
    /// <summary>The words as <see cref="SearchEntries"/> takes them: at most five, each at most 50 characters.</summary>
    public static string[] Words(string text) => [.. (text ?? "").Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Distinct(StringComparer.OrdinalIgnoreCase).Take(SearchEntries.MaxWords).Select(w => w.Length > SearchEntries.MaxWordLength ? w[..SearchEntries.MaxWordLength] : w)];

    public static bool Matches(string title, string[] words) => words.Length > 0 && words.All(w => title.Contains(w, StringComparison.OrdinalIgnoreCase));

    public static CalendarHits Make(TextSet set, TimeZoneInfo zone, DateOnly today, string[] words, int limit,
        IReadOnlyList<EntryDto> entries, IReadOnlyList<RoutineRow> routines, IReadOnlyList<BirthdayRow> birthdays, int skip = 0)
    {
        var found = new List<SearchHit>();
        foreach (var r in routines.Where(r => Matches(r.Title, words)).Take(limit))
            found.Add(new SearchHit(r.Title, "/routines/" + r.Id.ToString("D")) { Icon = Ic.Refresh, Sub = DateWords.Plain(set, "search.routine") });
        var born = new List<SearchHit>();
        foreach (var (b, next) in birthdays.Where(b => Matches(b.Name, words)).Select(b => (b, Next(b, today))).OrderBy(x => x.Item2).Take(limit))
            born.Add(new SearchHit(b.Name, Day(next)) { Icon = Ic.Calendar, Sub = DateWords.Plain(set, "search.birthday") + " · " + When(set, next, today) });
        var rest = new List<SearchHit>();
        var cats = new List<int>();
        // what comes next stands first, then what is over, the latest first
        var midnight = Days.Start(today, zone);
        var ordered = entries.Where(e => e.Kind != "birthday").Select(e => (Entry: e, Start: Upcoming(e, today, zone)))
            .OrderBy(x => x.Start < midnight).ThenBy(x => x.Start < midnight ? -x.Start.UtcTicks : x.Start.UtcTicks).ThenBy(x => x.Entry.Id).ToList();
        foreach (var (e, start) in ordered.Skip(skip).Take(limit))
        {
            cats.Add(Rail.Cat(e));
            var local = TimeZoneInfo.ConvertTime(start, zone);
            var day = DateOnly.FromDateTime(local.DateTime);
            var sub = When(set, day, today) + (e.AllDay ? "" : " · " + local.ToString("HH:mm", CultureInfo.InvariantCulture)) + (string.IsNullOrWhiteSpace(e.Location) ? "" : " · " + e.Location.Trim());
            rest.Add(new SearchHit(string.IsNullOrWhiteSpace(e.Title) ? "-" : e.Title!, Day(day)) { Icon = Ic.Calendar, Sub = sub });
        }
        return new CalendarHits(found, born, rest) { EntryCats = cats, More = ordered.Count > skip + limit };
    }

    private static string Day(DateOnly day) => "/?view=day&date=" + Days.Iso(day);

    private static string When(TextSet set, DateOnly day, DateOnly today) => DateWords.WeekdayShort(set, day) + (day.Year == today.Year ? "" : " " + day.Year.ToString(CultureInfo.InvariantCulture));

    /// <summary>A repeating entry leads to its next date from today on (its first date when the series is over).</summary>
    private static DateTimeOffset Upcoming(EntryDto e, DateOnly today, TimeZoneInfo zone)
    {
        if (e.Recur is null || e.Zone is null) return e.Start;
        var from = Days.Start(today, zone);
        var next = Recurrence.Expand(e.Start, e.End, e.AllDay, e.Zone, e.Recur, e.Exdates ?? [], from, from.AddDays(800)).FirstOrDefault();
        return next == default ? e.Start : next.Start;
    }

    /// <summary>The next date of a birthday from today on; 29 February is 28 February in years without it.</summary>
    public static DateOnly Next(BirthdayRow b, DateOnly today)
    {
        DateOnly In(int year) => new(year, b.Month, Math.Min(b.Day, DateTime.DaysInMonth(year, b.Month)));
        var next = In(today.Year);
        return next < today ? In(today.Year + 1) : next;
    }
}

/// <summary>
/// The calendar as a source of base's search (decision 398). It reads through the app's own services as the person who searches, so their rights hold and nobody else's entry is ever found.
/// </summary>
public sealed class CalendarSearchSource(IServiceScopeFactory scopes, TextCatalog texts, TimeProvider clock) : ISearchSource
{
    public string Id => "calendar";
    public string NameKey => "search.source.calendar";
    public string Permission => "entries.read";
    public bool OnByDefault => true;

    public async ValueTask<IReadOnlyList<SearchHit>> SearchAsync(SearchQuery query, CancellationToken ct)
    {
        var hits = await FindAsync(query.Caller, query.Text, query.Limit, ct);
        return [.. hits.Routines.Concat(hits.Birthdays).Concat(hits.Entries)];
    }

    /// <param name="skip">How many entries the pages before showed.</param>
    public async Task<CalendarHits> FindAsync(Caller caller, string text, int limit, CancellationToken ct, int skip = 0)
    {
        var words = CalendarSearchHits.Words(text);
        if (words.Length == 0) return CalendarHits.None;
        await using var scope = scopes.CreateAsyncScope();
        var request = scope.ServiceProvider.GetRequiredService<RequestScope>();
        request.UseCaller(caller);
        T Service<T>() where T : class, IService => scope.ServiceProvider.GetServices<IService>().OfType<T>().Single();

        var settings = await request.Run(Service<ReadPlanSettings>(), new None(), ct);
        var zone = Days.Zone(settings.Ok ? settings.Value.Zone : PlanSettingsStore.Defaults.Zone);
        var today = Days.Today(clock, zone);
        // one more than shown says whether the list goes on
        var entries = await request.Run(Service<SearchEntries>(), new EntrySearch(string.Join(' ', words), WithoutBlocks: true) { WithoutHidden = true, NearFrom = Days.Start(today, zone), Take = skip + limit + 1 }, ct);
        var routines = await request.Run(Service<ReadRoutines>(), new None(), ct);
        var birthdays = await request.Run(Service<ReadFixedBirthdays>(), new None(), ct);
        return CalendarSearchHits.Make(texts.For(caller.Language, null), zone, today, words, limit,
            entries.Ok ? entries.Value.Items : [], routines.Ok ? [.. routines.Value.Select(r => r.Routine)] : [], birthdays.Ok ? birthdays.Value : [], skip);
    }
}

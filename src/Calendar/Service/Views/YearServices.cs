using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Plans;

namespace Calendar.Services;

/// <summary>The year of the year view (2001 to 2099), the zone its days are counted in, and whether the family's busy times count too.</summary>
public sealed record YearInput(int Year, string Zone, bool Family);

/// <summary>The days whose dots the small month shows, <c>To</c> not included, and the zone they are counted in.</summary>
public sealed record DotSpan(DateOnly First, DateOnly To, TimeZoneInfo Zone)
{
    public DateTimeOffset Start => Calendar.Planner.DayPlanner.ToInstant(First, TimeOnly.MinValue, Zone);
    public DateTimeOffset End => Calendar.Planner.DayPlanner.ToInstant(To, TimeOnly.MinValue, Zone);
}

/// <summary>The local days of the year that hold something, each with the colours of its entries: at most three, different, in the order of the first entry.</summary>
public sealed record YearDays(IReadOnlyDictionary<DateOnly, IReadOnlyList<int>> Colours);

/// <summary>
/// The days of one year that hold an entry, with the colours of their entries (the calendar's or the entry's own), for the dots of the year view and the small month: the person's own entries without the blocks of routines (a daily one would put a dot on every day, and the dots would say nothing) and, asked for, what the family shares (the same filters as the day view, only the columns a day and its colour need). A year is longer than the range
/// <see cref="ReadEntries"/> reads, so it is its own lean read: one batch. Every statement names the person (DATA-03); no title leaves the database.
/// </summary>
[NoTool("only the dots of the year view")]
public sealed class ReadYearDays : Service<YearInput, YearDays>
{
    internal const int MaxRows = 20_000;

    internal static readonly string MineSql = $"""
        select e.starts_at, e.ends_at, e.all_day, e.recur, e.zone, e.exdates, e.origin, e.kind, e.readonly, e.color, e.calendar_id is not null, coalesce(g.is_own, false), g.color_choice, g.google_color_hex from entry e left join google_calendar g on g.id = e.calendar_id
        where e.user_id = $1 and e.deleted_at is null and e.state <> 'cancelled' and e.origin <> 'routine' and e.starts_at < $3 and (e.ends_at > $2 or e.recur is not null) and (g.id is null or g.hidden_at is null)
          and {EntryStore.ShownSql}
        limit $4
        """;

    internal const string FamilySql = """
        select e.starts_at, e.ends_at, e.all_day, e.recur, e.zone, e.exdates, 'family', 'event', true, null::text, false, false, null::smallint, null::text from entry e join google_calendar g on g.id = e.calendar_id
        where e.user_id <> $1 and g.shared_with_family and g.family_visibility <> 'none' and g.chosen and g.hidden_at is null
          and e.busy and e.deleted_at is null and e.state <> 'cancelled' and e.starts_at < $3 and (e.ends_at > $2 or e.recur is not null)
        limit $4
        """;

    public override ServiceInfo Info => new(Op.Read, "entries.read");

    protected override Error? Validate(YearInput input) => input.Year is >= 2001 and <= 2099 ? null : Error.Invalid("year.range", "The year is out of range.");

    protected override async ValueTask<Result<YearDays>> Run(Call<YearInput> c)
    {
        var zone = Calendar.Google.GoogleWriter.Zone(c.In.Zone);
        var first = new DateOnly(c.In.Year, 1, 1);
        var from = Calendar.Planner.DayPlanner.ToInstant(first, TimeOnly.MinValue, zone);
        var to = Calendar.Planner.DayPlanner.ToInstant(first.AddYears(1), TimeOnly.MinValue, zone);
        var batch = c.Sql.Batch();
        var mine = batch.Add(MineSql, Row, c.UserId, from, to, MaxRows);
        var family = c.In.Family ? batch.Add(FamilySql, Row, c.UserId, from, to, MaxRows) : null;
        await batch.RunAsync(c.Ct);
        var rows = family is null ? mine.Items : [.. mine.Items, .. family.Items];
        return new YearDays(Colours(EntryStore.Occurrences(rows, from, to, MaxRows), first, first.AddYears(1).AddDays(-1), zone));
    }

    /// <summary>Every local day from <paramref name="first"/> to <paramref name="last"/> (both included) that an entry touches, with up to three colours of those entries in the order they come (<paramref name="entries"/> in order of their start).</summary>
    public static IReadOnlyDictionary<DateOnly, IReadOnlyList<int>> Colours(IReadOnlyList<EntryDto> entries, DateOnly first, DateOnly last, TimeZoneInfo zone)
    {
        var days = new Dictionary<DateOnly, List<int>>();
        foreach (var e in entries)
        {
            var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(e.Start, zone).DateTime);
            var end = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(e.End > e.Start ? e.End.AddTicks(-1) : e.Start, zone).DateTime);
            var colour = Calendar.Views.CalendarColours.OfEntry(e);
            if (day < first) day = first;
            if (end > last) end = last;
            for (; day <= end; day = day.AddDays(1))
            {
                if (!days.TryGetValue(day, out var colours)) days[day] = colours = [];
                if (colours.Count < 3 && !colours.Contains(colour)) colours.Add(colour);
            }
        }
        return days.ToDictionary(d => d.Key, d => (IReadOnlyList<int>)d.Value);
    }

    internal static EntryDto Row(Npgsql.NpgsqlDataReader r) => new(Guid.Empty, null, r.GetFieldValue<DateTimeOffset>(0), r.GetFieldValue<DateTimeOffset>(1), r.GetBoolean(2), true, r.GetString(6), r.GetString(7), r.GetBoolean(8), false, false, false, false, "planned", null,
        Color: r.TextOrNull(9), Recur: r.IsDBNull(3) ? null : r.GetString(3), Zone: r.GetString(4), Exdates: r.GetFieldValue<DateOnly[]>(5))
    {
        CalendarCat = r.GetBoolean(10) ? Calendar.Views.CalendarColours.OfCalendar(Calendar.Views.CalendarColours.Of(r.IsDBNull(12) ? null : r.GetInt16(12), r.TextOrNull(13)), r.GetBoolean(11)) : null,
    };
}

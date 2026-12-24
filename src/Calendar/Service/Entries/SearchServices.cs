using System.Globalization;
using Base.Core;
using Base.Service;
using Calendar.Entries;

namespace Calendar.Services;

/// <summary>Words to look for (at most five, each at most 50 characters, all must be found), the page size (1 to 50, default 20) the cursor of the page before (<c>NextCursor</c> of the last answer), and whether the planner's blocks are left out (one hit for each day of a routine otherwise).</summary>
public sealed record EntrySearch(string Words, int? Limit = null, string? Cursor = null, bool WithoutBlocks = false)
{
    /// <summary>The search page leaves out what is hidden from view. Never part of the tool's input: a tool loses nothing by it.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool WithoutHidden { get; init; }

    /// <summary>The search page asks by nearness instead: set to today's first instant, the answer holds every repeating entry (their next date is only known after reading) and the first <see cref="Take"/> single ones, what comes next first, then what is over, the latest first. No birthdays, no cursor.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public DateTimeOffset? NearFrom { get; init; }

    [System.Text.Json.Serialization.JsonIgnore] public int Take { get; init; }
}

/// <summary>A page of hits, newest first, and the cursor of the next page (null at the end).</summary>
public sealed record EntrySearchView(IReadOnlyList<EntryDto> Items, string? NextCursor);

/// <summary>
/// Finds the person's own entries (their own calendar and the calendars they read) by words in the title, the place or the note, as the person sees them, newest first, in pages of at most 50 with a cursor. A repeating entry is one hit, at its first date.
/// The family's calendars are not searched: what others share is only a busy time without a title, so there is no word to find (the busy times are in read_entries with scope "family"). Every statement names the owner (DATA-03); an entry of another person is never found.
/// </summary>
[Tool]
public sealed class SearchEntries : Service<EntrySearch, EntrySearchView>
{
    public const int MaxWords = 5, MaxWordLength = 50, MaxLimit = 50, DefaultLimit = 20;
    private const int MaxSeries = 200;

    public override ServiceInfo Info => new(Op.Read, "entries.read") { ForeignText = true };

    protected override Error? Validate(EntrySearch input) => Check(input).V.Error;

    /// <summary>The words as LIKE patterns of their own (a percent sign or an underscore in a word is a letter, not a wildcard), the limit, and the cursor read back into its start and id.</summary>
    internal static (Validator V, string[] Patterns, int Limit, DateTimeOffset? CursorStart, Guid? CursorId) Check(EntrySearch r)
    {
        var v = new Validator();
        var words = (r.Words ?? "").Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (words.Length == 0) v.Fail("words", Validator.Required);
        else if (words.Length > MaxWords || words.Any(w => w.Length > MaxWordLength)) v.Fail("words", Validator.OutOfRange);
        var limit = v.Int("limit", r.Limit ?? DefaultLimit, 1, MaxLimit);
        DateTimeOffset? start = null; Guid? id = null;
        if (!string.IsNullOrEmpty(r.Cursor))
        {
            var parts = r.Cursor.Split('|');
            if (parts.Length == 2 && long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks is > 0 and < 3155378975999999999 && Guid.TryParseExact(parts[1], "D", out var g)) { start = new DateTimeOffset(ticks, TimeSpan.Zero); id = g; }
            else v.Fail("cursor", Validator.NotValid);
        }
        return (v, [.. words.Select(w => "%" + w.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%")], limit, start, id);
    }

    // what is "read only" differs for the AI ($6): it needs the person's switch for it
    private static readonly string Columns = EntryStore.Cols.Replace(EntryStore.EditableSql, "case when $6 then " + EntryStore.AiEditableSql + " else " + EntryStore.EditableSql + " end");

    private static readonly string Sql = $"""
        select {Columns}, {EntryStore.CalCols} from entry e left join google_calendar g on g.id = e.calendar_id
        where e.user_id = $1 and e.deleted_at is null and e.state <> 'cancelled' and (g.id is null or g.hidden_at is null)
          and not exists (select 1 from unnest($2::text[]) w where not (e.title ilike w or coalesce(e.location, '') ilike w or coalesce(e.notes, '') ilike w))
          and ($3::timestamptz is null or (e.starts_at, e.id) < ($3::timestamptz, $4::uuid))
          and (not $6 or {EntryStore.AiOpen})
          and (not $7 or e.origin not in ('routine', 'task'))
          and (not $8 or {EntryStore.ShownSql})
        order by e.starts_at desc, e.id desc limit $5
        """;

    // by nearness to today: the order stands in the statement, so the limit never cuts off what is near
    private static string Near(string series, string order) => $"""
        select {Columns.Replace("$6", "$5")}, {EntryStore.CalCols} from entry e left join google_calendar g on g.id = e.calendar_id
        where e.user_id = $1 and e.deleted_at is null and e.state <> 'cancelled' and (g.id is null or g.hidden_at is null)
          and not exists (select 1 from unnest($2::text[]) w where not (e.title ilike w or coalesce(e.location, '') ilike w or coalesce(e.notes, '') ilike w))
          and e.kind <> 'birthday' and e.recur {series} and $3::timestamptz is not null
          and (not $5 or {EntryStore.AiOpen})
          and (not $6 or e.origin not in ('routine', 'task'))
          and (not $7 or {EntryStore.ShownSql})
        order by {order} limit $4
        """;

    private static readonly string Singles = Near("is null", "(e.starts_at < $3), case when e.starts_at >= $3 then e.starts_at end, e.starts_at desc, e.id"), Series = Near("is not null", "e.starts_at desc, e.id");

    protected override async ValueTask<Result<EntrySearchView>> Run(Call<EntrySearch> c)
    {
        var (_, patterns, limit, cursorStart, cursorId) = Check(c.In);
        if (c.In.NearFrom is { } midnight)
        {
            ValueTask<List<EntryDto>> Ask(string sql, int take) => c.Sql.QueryAsync(sql, EntryStore.ReadMine, c.Ct, c.UserId, patterns, midnight.ToUniversalTime(), take, c.Caller.SeesAsAi(), c.In.WithoutBlocks, c.In.WithoutHidden);
            var near = await Ask(Singles, c.In.Take);
            near.AddRange(await Ask(Series, MaxSeries));
            return new EntrySearchView([.. near], null);
        }
        var rows = await c.Sql.QueryAsync(Sql, EntryStore.ReadMine, c.Ct, c.UserId, patterns, cursorStart, cursorId, limit + 1, c.Caller.SeesAsAi(), c.In.WithoutBlocks, c.In.WithoutHidden);          // the AI searches only the words it may read, so an "only busy" entry is never found by them
        var page = rows.Take(limit).ToList();
        var next = rows.Count > limit ? page[^1].Start.UtcTicks.ToString(CultureInfo.InvariantCulture) + "|" + page[^1].Id.ToString("D") : null;
        return new EntrySearchView(page, next);
    }
}

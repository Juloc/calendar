using System.Text.Json;
using Base.Core;
using Base.Data;
using Npgsql;

namespace Calendar.Entries;

public sealed record EntryRow(Guid Id, Guid UserId, Guid? CalendarId, string? GoogleEventId, string? GoogleEtag, DateTimeOffset? GoogleUpdated, string Origin, string Kind, string Title,
    DateTimeOffset StartsAt, DateTimeOffset EndsAt, bool AllDay, string Zone, bool Busy, bool Pinned, bool Readonly, string State, DateTimeOffset? DeletedAt, bool Pending,
    string? Location = null, string? Notes = null, string? Color = null, string? Recur = null, DateOnly[]? Exdates = null, int[]? Reminders = null, string? GoogleColor = null, bool RemindDefault = false,
    string? GSeries = null, DateTimeOffset? GOriginal = null, string? GFixed = null, int Guests = 0, bool Editable = false)
{
    /// <summary>Lives in a calendar that is only read for this caller: not one the app made and not one of the person's own Google calendars that may be written.</summary>
    public bool Closed => Readonly && !Editable;
}

/// <summary>
/// What a page gets. <c>Title</c> is null for somebody else's entry that is shared as "busy" only. An entry that repeats comes as its occurrences: <c>Id</c> and <c>SeriesId</c> are the series' id, <c>Start</c> and <c>End</c> are the
/// occurrence's, <c>OccurrenceDate</c> is its local date (in <c>Zone</c>); a link to one occurrence is <c>/entries/{id}?on={date}</c>. A single entry has no series id and no date.
/// </summary>
public sealed record EntryDto(Guid Id, string? Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay, bool Busy, string Origin, string Kind, bool Readonly, bool Own, bool Mine, bool Pending, bool Pinned, string State, Guid? CalendarId,
    Guid? SeriesId = null, DateOnly? OccurrenceDate = null, string? Location = null, string? Notes = null, string? Color = null, string? Recur = null, int[]? Reminders = null, string? Zone = null, DateOnly[]? Exdates = null)
{
    /// <summary>The colour of the entry's calendar (0 to 9), for the pages; not part of what a tool reads.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int? CalendarCat { get; init; }

    /// <summary>The entry's calendar is hidden from view: the views, the search and the widgets leave it out. Nothing else does (a tool, the planner, the hints and the free time see it).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Hidden { get; init; }

    /// <summary>How many guests the entry has (never who); 0 is left out. The AI may not change or delete an entry with guests.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] public int Guests { get; init; }

    /// <summary>In a Google calendar the app did not make (<c>Foreign</c>), the series there it is a date of, and why Google's event is not the person's to change; for the pages only.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Foreign { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? GoogleSeries { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public string? Fixed { get; init; }
}

public static class EntryDtos
{
    /// <summary>The row of the person's own entry as a page gets it (no Google ids, no user id).</summary>
    public static EntryDto Own(EntryRow e, bool own = true) => new(e.Id, e.Title, e.StartsAt, e.EndsAt, e.AllDay, e.Busy, e.Origin, e.Kind, e.Closed, own, true, e.Pending, e.Pinned, e.State, e.CalendarId,
        null, null, e.Location, e.Notes, e.Color, e.Recur, e.Reminders, e.Zone, e.Exdates) { Guests = e.Guests, Foreign = e.Readonly, GoogleSeries = e.GSeries, Fixed = e.GFixed };
}

/// <summary>
/// A queued write. <paramref name="Version"/> changes with every change merged into the row, so a send acknowledges only what it read (ARCHITECTURE.md 3.2). <paramref name="Sent"/> is what was tried already (<c>Calendar.Google.Sent</c>);
/// null: never begun.
/// </summary>
public sealed record OutboxRow(Guid EntryId, Guid UserId, string Op, int Attempts, long Version = 0, string? Removals = null, string? Google = null, string? Sent = null);

/// <summary>
/// An event still to be removed from the calendar an entry has left: the calendar's row and the event id. With it what the app knew of the event when the entry left (<c>Tried</c>: the states a try without an answer may have left it in,
/// <see cref="Calendar.Google.Sent"/>; <c>Etag</c>: the version an answer named): an entry that moves back before the removal writes over that event, and must know it as its own.
/// </summary>
public sealed record Removal(Guid C, string E, string[]? Tried = null, string? Etag = null);

/// <summary>What Google knows of an event besides title and time: place, note, colour name, repeat (canonical rule, dates taken out), reminder minutes.</summary>
/// <param name="GoogleColor">The Google colour id when it is one the app shows as another colour (1, 2, 4); kept so a save without a colour change writes it back.</param>
/// <param name="RemindDefault">The event uses the calendar's default reminders (<c>Reminders</c> holds its popups, for display).</param>
public sealed record EntryExtras(string? Location, string? Notes, string? Color, string? Recur, DateOnly[] Exdates, int[] Reminders, string? GoogleColor = null, bool RemindDefault = false);

/// <summary>The series at Google an event is one date of (with the start it had there), why it is not the person's to change, and how many guests it has.</summary>
public readonly record struct GoogleFacts(string? Series, DateTimeOffset? Original, string? Fixed, int Guests);

public sealed record NoticeRow(Guid Id, Guid EntryId, string Kind, JsonElement Lost, DateTimeOffset CreatedAt)
{
    /// <summary>The address of the Google account the entry's calendar is in; only of a person with several accounts.</summary>
    public string? Account { get; init; }
}

/// <summary>An event of the app's calendar <c>Calendar</c> (Google's id <c>Google</c>) that still has to be removed: its entry moved to a calendar of another account.</summary>
public sealed record DueRemoval(Guid Calendar, string Google, string Event, string? Notify, int Attempts);

/// <summary>An event an entry left in <c>Calendar</c> that is to hold the entry's values as they were at <c>Version</c>, with what the person chose for the guests and who wrote.</summary>
public sealed record DueFollow(Guid EntryId, Guid Calendar, string Event, string? Notify, string By, DateTimeOffset Version);

/// <summary>
/// The entries of a person and the queue of writes to Google. Every statement names the owner (DATA-03); the one query that reaches another person's rows
/// is <see cref="ListFamilyAsync"/>, which goes through the sharing flags of the calendar and never returns a title the owner did not open.
/// </summary>
public sealed class EntryStore(NpgsqlDataSource db, TimeProvider clock)
{
    // an entry of a calendar the app did not make is written only when that calendar is the person's own, the right was given, their switch is on and Google's event is theirs to change (rules A to C)
    private const string EditableFrom = "exists (select 1 from google_calendar c join outside_accounts a on a.id = c.account_id and a.user_id = c.user_id and a.provider = 'google' where c.id = e.calendar_id and c.user_id = e.user_id"
        + " and c.owned and not c.is_own and c.app_edit and c.chosen and c.hidden_at is null and '" + Calendar.Google.GoogleScopes.EventsOwned + "' = any (string_to_array(a.scopes, ' '))";
    internal const string EditableSql = "(e.readonly and e.g_fixed is null and " + EditableFrom + "))";
    /// <summary>The same for the AI: the person's switch for the AI on top of what it may see of the calendar, and never an entry with guests.</summary>
    internal const string AiEditableSql = "(e.readonly and e.g_fixed is null and e.g_guests = 0 and " + EditableFrom + " and c.ai_edit and c.ai_visibility = 'all'))";

    internal const string Cols = """
        e.id, e.user_id, e.calendar_id, e.google_event_id, e.google_etag, e.google_updated, e.origin, e.kind, e.title, e.starts_at, e.ends_at, e.all_day, e.zone, e.busy, e.pinned,
        e.readonly, e.state, e.deleted_at, exists (select 1 from outbox o where o.entry_id = e.id),
        e.location, e.notes, e.color, e.recur, e.exdates, e.reminders, e.google_color, e.remind_default, e.g_series, e.g_original, e.g_fixed, e.g_guests,
        """ + " " + EditableSql;

    /// <summary>How many columns <see cref="Cols"/> has: what is selected after it starts here.</summary>
    internal const int Width = 32;

    internal static EntryRow Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.IsDBNull(2) ? null : r.GetGuid(2), r.TextOrNull(3), r.TextOrNull(4), r.IsDBNull(5) ? null : r.Time(5),
        r.GetString(6), r.GetString(7), r.TextOrNull(8)! /* null only in the AI reads, which make an EntryDto at once */, r.Time(9), r.Time(10), r.GetBoolean(11), r.GetString(12), r.GetBoolean(13), r.GetBoolean(14), r.GetBoolean(15), r.GetString(16),
        r.IsDBNull(17) ? null : r.Time(17), r.GetBoolean(18), r.TextOrNull(19), r.TextOrNull(20), r.TextOrNull(21), r.TextOrNull(22), r.GetFieldValue<DateOnly[]>(23), Minutes(r, 24), r.TextOrNull(25), r.GetBoolean(26),
        r.TextOrNull(27), r.IsDBNull(28) ? null : r.Time(28), r.TextOrNull(29), r.GetInt32(30), r.GetBoolean(31));

    internal static int[] Minutes(NpgsqlDataReader r, int column) => [.. r.GetFieldValue<short[]>(column).Select(m => (int)m)];

    /// <summary>The reminders as the database takes them.</summary>
    internal static short[] Smallints(IEnumerable<int>? minutes) => [.. (minutes ?? []).Select(m => (short)m)];

    public Task<EntryRow?> FindAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        db.FirstAsync($"select {Cols} from entry e where e.user_id = $1 and e.id = $2", Read, ct, userId, id);

    public Task<EntryRow?> FindByGoogleAsync(Guid userId, Guid calendarId, string googleEventId, CancellationToken ct = default) =>
        db.FirstAsync($"select {Cols} from entry e where e.user_id = $1 and e.calendar_id = $2 and e.google_event_id = $3", Read, ct, userId, calendarId, googleEventId);

    // ---------- the views ----------

    /// <summary>
    /// Whether the views draw the entry <c>e</c> (with its calendar <c>g</c>): the switch of where it comes from. A routine or task block follows its own switch (not the calendar it is written into), a fixed date that of its feed,
    /// app or birthdays, anything else its calendar's. Drawn or not only: what is hidden is still busy.
    /// </summary>
    internal const string ShownSql = """
        case when e.origin = 'routine' then coalesce((select v.routines from view_settings v where v.user_id = e.user_id), true)
             when e.origin = 'task' then coalesce((select v.tasks from view_settings v where v.user_id = e.user_id), true)
             when e.fixed_source_id is not null then coalesce((select f.shown from fixed_source f where f.id = e.fixed_source_id and f.user_id = e.user_id), true)
             else coalesce(g.shown, true) end
        """;

    /// <summary>What a read of entries joins from the calendar <c>g</c>: whether the app made it, its colour and whether the entry is drawn (<see cref="ReadMine"/>).</summary>
    internal const string CalCols = "coalesce(g.is_own, false), g.color_choice, g.google_color_hex, " + ShownSql;

    /// <summary>The person's own entries of a range ($1 owner, $2 from, $3 to, $4 limit); the statement of <see cref="ListMineAsync"/> and of the service that reads it on the request's connection.</summary>
    internal static readonly string MineSql = $"""
        select {Cols}, {CalCols} from entry e left join google_calendar g on g.id = e.calendar_id
        where e.user_id = $1 and e.deleted_at is null and e.state <> 'cancelled' and e.starts_at < $3 and (e.ends_at > $2 or e.recur is not null) and (g.id is null or g.hidden_at is null)
        order by e.starts_at, e.id limit $4
        """;

    /// <summary>One of the person's own entries ($1 owner, $2 id): the columns and the filters of <see cref="MineSql"/>, for the page of one entry.</summary>
    internal static readonly string OneSql = $"""
        select {Cols}, {CalCols} from entry e left join google_calendar g on g.id = e.calendar_id
        where e.user_id = $1 and e.id = $2 and e.deleted_at is null and e.state <> 'cancelled' and (g.id is null or g.hidden_at is null)
        """;

    // ---------- the same reads for a caller that sees with the AI's eyes (ARCHITECTURE.md 6.6) ----------

    /// <summary>The words of an entry (title, place, note, colour) are open to the AI: no calendar, the AI's own, or a calendar the person set to "everything".</summary>
    internal const string AiOpen = $"({Calendar.Google.GoogleStore.AiLoose} or {Calendar.Google.GoogleStore.AiAll})";

    /// <summary>The entry is there at all for the AI: open, or a busy one of a calendar set to "only busy". "Nothing" never leaves the database.</summary>
    private const string AiThere = $"({AiOpen} or (g.ai_visibility = 'busy' and e.busy))";

    /// <summary><see cref="Cols"/> with the words chosen in the database, so a hidden one never leaves it.</summary>
    private static readonly string AiCols = Cols
        .Replace("e.title", $"case when {AiOpen} then e.title end")
        .Replace("e.location", $"case when {AiOpen} then e.location end")
        .Replace("e.notes", $"case when {AiOpen} then e.notes end")
        .Replace("e.color,", $"case when {AiOpen} then e.color end,")
        .Replace(EditableSql, AiEditableSql);

    internal static readonly string MineAiSql = $"""
        select {AiCols}, {CalCols} from entry e left join google_calendar g on g.id = e.calendar_id
        where e.user_id = $1 and e.deleted_at is null and e.state <> 'cancelled' and e.starts_at < $3 and (e.ends_at > $2 or e.recur is not null) and (g.id is null or g.hidden_at is null)
          and {AiThere}
        order by e.starts_at, e.id limit $4
        """;

    internal static readonly string OneAiSql = $"""
        select {AiCols}, {CalCols} from entry e left join google_calendar g on g.id = e.calendar_id
        where e.user_id = $1 and e.id = $2 and e.deleted_at is null and e.state <> 'cancelled' and (g.id is null or g.hidden_at is null)
          and {AiThere}
        """;

    internal static EntryDto ReadMine(NpgsqlDataReader r)
    {
        var e = Read(r);
        return new EntryDto(e.Id, e.Title, e.StartsAt, e.EndsAt, e.AllDay, e.Busy, e.Origin, e.Kind, e.Closed, r.GetBoolean(Width), true, e.Pending, e.Pinned, e.State, e.CalendarId,
            null, null, e.Location, e.Notes, e.Color, e.Recur, e.Reminders, e.Zone, e.Exdates)
        {
            CalendarCat = e.CalendarId is null ? null : Calendar.Views.CalendarColours.OfCalendar(Calendar.Views.CalendarColours.Of(r.IsDBNull(Width + 1) ? null : r.GetInt16(Width + 1), r.TextOrNull(Width + 2)), r.GetBoolean(Width)),
            Hidden = !r.GetBoolean(Width + 3),
            Guests = e.Guests, Foreign = e.Readonly, GoogleSeries = e.GSeries, Fixed = e.GFixed,
        };
    }

    /// <summary>
    /// The rows of <see cref="MineSql"/> as the views need them: an entry that repeats is replaced by its occurrences inside [from, to) (each with its series id and date), the rest passes. In order of the start; at most <paramref name="limit"/>.
    /// Every read that a page, the overview or the planner makes goes through here, so a repeat shows everywhere without the page knowing.
    /// </summary>
    public static List<EntryDto> Occurrences(IEnumerable<EntryDto> rows, DateTimeOffset from, DateTimeOffset to, int limit)
    {
        var all = new List<EntryDto>();
        foreach (var e in rows)
        {
            if (e.Recur is null || e.Zone is null) { if (e.End > from) all.Add(e); continue; }
            foreach (var o in Recurrence.Expand(e.Start, e.End, e.AllDay, e.Zone, e.Recur, e.Exdates ?? [], from, to))
                all.Add(e with { Start = o.Start, End = o.End, SeriesId = e.Id, OccurrenceDate = o.Date });
        }
        return all.OrderBy(e => e.Start).ThenBy(e => e.Id).Take(limit).ToList();
    }

    public async Task<List<EntryDto>> ListMineAsync(Guid userId, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken ct = default, bool aiEyes = false) =>
        Occurrences(await db.QueryAsync(aiEyes ? MineAiSql : MineSql, ReadMine, ct, userId, from, to, limit), from, to, limit);

    /// <summary>
    /// What the other people share with the viewer: only busy entries of calendars their owner shared, and the title only where the owner chose "everything".
    /// This is the one query across people; it selects the title through a CASE, so a hidden title never leaves the database.
    /// </summary>
    internal const string FamilySql = """
        select e.id, case when g.family_visibility = 'all' then e.title else null end, e.starts_at, e.ends_at, e.all_day, e.state, e.recur, e.zone, e.exdates
        from entry e join google_calendar g on g.id = e.calendar_id
        where e.user_id <> $1 and g.shared_with_family and g.family_visibility <> 'none' and g.chosen and g.hidden_at is null
          and e.busy and e.deleted_at is null and e.state <> 'cancelled' and e.starts_at < $3 and (e.ends_at > $2 or e.recur is not null)
        order by e.starts_at, e.id limit $4
        """;

    /// <summary><see cref="FamilySql"/> for the AI: the lower of what the owner lets the AI see and what the owner shares with the family; a title only when both are "everything" (DECISIONS "My visibility").</summary>
    internal const string FamilyAiSql = """
        select e.id, case when g.family_visibility = 'all' and g.ai_visibility = 'all' then e.title else null end, e.starts_at, e.ends_at, e.all_day, e.state, e.recur, e.zone, e.exdates
        from entry e join google_calendar g on g.id = e.calendar_id
        where e.user_id <> $1 and g.user_id = e.user_id and g.shared_with_family and g.family_visibility <> 'none' and g.ai_visibility <> 'none' and g.chosen and g.hidden_at is null
          and e.busy and e.deleted_at is null and e.state <> 'cancelled' and e.starts_at < $3 and (e.ends_at > $2 or e.recur is not null)
        order by e.starts_at, e.id limit $4
        """;

    internal static EntryDto ReadFamily(NpgsqlDataReader r) => new(r.GetGuid(0), r.TextOrNull(1), r.Time(2), r.Time(3), r.GetBoolean(4), true, "family", "event", true, false, false, false, false, r.GetString(5), null,
        Recur: r.TextOrNull(6), Zone: r.GetString(7), Exdates: r.GetFieldValue<DateOnly[]>(8));

    /// A shared calendar may hold a repeat (the own calendar is read as series), so the family gets its occurrences too; the rule itself stays here.
    public async Task<List<EntryDto>> ListFamilyAsync(Guid viewerId, DateTimeOffset from, DateTimeOffset to, int limit, CancellationToken ct = default, bool aiEyes = false) =>
        FamilyOccurrences(await db.QueryAsync(aiEyes ? FamilyAiSql : FamilySql, ReadFamily, ct, viewerId, from, to, limit), from, to, limit);

    /// <summary>The family's rows as occurrences, without the rule and the dates taken out (the viewer gets times, not the series).</summary>
    public static List<EntryDto> FamilyOccurrences(IEnumerable<EntryDto> rows, DateTimeOffset from, DateTimeOffset to, int limit) =>
        Occurrences(rows, from, to, limit).Select(e => e with { Recur = null, Exdates = null }).ToList();

    // The changes by the person (create, edit, delete a hand entry) are in Logic/Entries/EntryWrites.cs: they run in the transaction of their service.

    // ---------- the outbox: one row per entry, merged (ARCHITECTURE.md 3.2) ----------

    /// <summary>The merge rule as a pure function: what is queued after <paramref name="wanted"/> arrives on top of <paramref name="existing"/> (null = nothing queued, "none" = nothing to send).</summary>
    public static string MergeOp(string? existing, string wanted) => (existing, wanted) switch
    {
        (null, _) => wanted,
        ("insert", "update") => "insert",
        ("insert", "delete") => "none",            // never begun: the entry never existed at Google (a begun one stays a delete, EnqueueAsync)
        (_, "delete") => "delete",
        ("delete", _) => "delete",
        (_, "update") => "update",
        _ => wanted,
    };

    /// <summary>Whether Google may hold an event of the entry ($1 owner, $2 entry): it has an id, or one is still to be removed from a calendar it left.</summary>
    internal const string HasEventSql = "select google_event_id is not null or exists (select 1 from outbox o where o.user_id = $1 and o.entry_id = $2 and o.removals is not null) from entry where user_id = $1 and id = $2";

    /// <summary>The events of a calendar that are about to be removed from it, because their entries moved away: a read of that calendar leaves them alone.</summary>
    public async Task<HashSet<string>> LeavingAsync(Guid userId, Guid calendarId, CancellationToken ct = default) =>
        [.. await db.QueryAsync("""
            select x->>'E' from outbox o, jsonb_array_elements(o.removals) x where o.user_id = $1 and x->>'C' = $2
            union select event_id from google_removal where user_id = $1 and calendar_id = $3
            """, r => r.GetString(0), ct, userId, calendarId.ToString("D"), calendarId)];

    /// <summary>
    /// Drops a row that was never begun ($1 owner, $2 entry): nothing of it can be at Google. A split that waited for it now waits for what it waited for itself.
    /// </summary>
    internal const string DropUnbegunSql = """
        with gone as (delete from outbox where user_id = $1 and entry_id = $2 and sent is null returning google->>'old' as old)
        update outbox o set google = case when gone.old is null then o.google - 'old' else jsonb_set(o.google, '{old}', to_jsonb(gone.old)) end
        from gone where o.user_id = $1 and o.google->>'old' = $2::text
        """;

    internal static async Task EnqueueAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid entryId, Guid userId, string wanted, CancellationToken ct)
    {
        string? existing = null;
        var begun = false;
        await using (var cmd = conn.Cmd(tx, "select op, sent is not null from outbox where user_id = $1 and entry_id = $2 for update", userId, entryId))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            if (await r.ReadAsync(ct)) (existing, begun) = (r.GetString(0), r.GetBoolean(1));
        var op = MergeOp(existing, wanted);
        // "none" holds only while Google has never heard of it: a write that was begun may be there, and then the event must be deleted
        if (op == "none")
        {
            await using var has = conn.Cmd(tx, HasEventSql, userId, entryId);
            if (begun || await has.ExecuteScalarAsync(ct) is true) op = "delete";
        }
        if (op == "none") { await conn.ExecAsync(tx, DropUnbegunSql, ct, userId, entryId); return; }
        await conn.ExecAsync(tx, """
            insert into outbox (entry_id, user_id, op) values ($1, $2, $3)
            on conflict (entry_id) do update set op = $3, attempts = 0, next_try_at = now(), last_error = null, version = nextval('outbox_version')
            """, ct, entryId, userId, op);
    }

    // what waits of an entry that is kept over a disconnect is not tried, dropped or counted as stuck until the entry is back in its calendar
    private const string NotKept = "not exists (select 1 from entry k where k.id = o.entry_id and k.kept_calendar is not null)";

    // a split's new half is sent after the series it was cut from. The account is the one of the calendar the entry is in; a write without a calendar (it is only given up) goes with the person's default account
    public Task<List<OutboxRow>> DueOutboxAsync(Calendar.Google.AccountKey account, int limit, CancellationToken ct = default) =>
        db.QueryAsync("""
            select o.entry_id, o.user_id, o.op, o.attempts, o.version, o.removals::text, o.google::text, o.sent::text from outbox o
            join entry e on e.id = o.entry_id and e.user_id = o.user_id left join google_calendar g on g.id = e.calendar_id and g.user_id = e.user_id
            where o.user_id = $1 and o.next_try_at <= $2 and (g.account_id = $4 or g.id is null and exists (select 1 from outside_accounts a where a.id = $4 and a.is_default))
              and
            """ + " " + NotKept + " order by o.bulk, (o.google->>'old') is not null, o.created_at limit $3",
            r => new OutboxRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt32(3), r.GetInt64(4), r.TextOrNull(5), r.TextOrNull(6), r.TextOrNull(7)), ct, account.UserId, clock.GetUtcNow(), limit, account.Id);

    // ---------- events that wait to be removed in another account than the entry's ----------

    /// <summary>
    /// The entry of this row is in its new calendar at Google: the events it left in calendars of OTHER accounts are removed by those accounts' rounds from now on, so a broken account never loses the entry and never holds it up.
    /// Only while the row is in the version that was sent (a change made meanwhile keeps its removals).
    /// </summary>
    public Task DeferRemovalsAsync(OutboxRow sent, IReadOnlyList<Removal> removals, string? notify, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            await using (var cmd = conn.Cmd(tx, "select 1 from outbox where user_id = $1 and entry_id = $2 and version = $3 for update", sent.UserId, sent.EntryId, sent.Version))
                if (await cmd.ExecuteScalarAsync(ct) is null) return;
            foreach (var gone in removals)
                await conn.ExecAsync(tx, "insert into google_removal (user_id, calendar_id, event_id, notify) values ($1, $2, $3, $4) on conflict do nothing", ct, sent.UserId, gone.C, gone.E, notify);
        }, ct);

    /// <summary>The removals that wait for this account.</summary>
    public Task<List<DueRemoval>> DueRemovalsAsync(Calendar.Google.AccountKey account, int limit, CancellationToken ct = default) =>
        db.QueryAsync("""
            select r.calendar_id, g.google_id, r.event_id, r.notify, r.attempts from google_removal r join google_calendar g on g.id = r.calendar_id and g.user_id = r.user_id
            where r.user_id = $1 and g.account_id = $2 and r.next_try_at <= $3 order by r.created_at limit $4
            """, r => new DueRemoval(r.GetGuid(0), r.GetString(1), r.GetString(2), r.TextOrNull(3), r.GetInt32(4)), ct, account.UserId, account.Id, clock.GetUtcNow(), limit);

    /// <summary>
    /// The events entries left in calendars of this account while the new calendar cannot take them (its account is broken or gone, or the write keeps failing) and that are not current yet: the person's change must not leave them at the old time.
    /// </summary>
    public Task<List<DueFollow>> DueFollowsAsync(Calendar.Google.AccountKey account, int limit, CancellationToken ct = default) =>
        db.QueryAsync("""
            select o.entry_id, f.id, x->>'E', o.google->>'notify', coalesce(o.google->>'by', 'person'), e.updated_at
            from outbox o cross join lateral jsonb_array_elements(o.removals) x
            join entry e on e.id = o.entry_id and e.user_id = o.user_id
            join google_calendar f on f.id = (x->>'C')::uuid and f.user_id = o.user_id
            left join google_calendar t on t.id = e.calendar_id and t.user_id = o.user_id
            left join outside_accounts b on b.id = t.account_id and b.user_id = o.user_id
            where o.user_id = $1 and o.removals is not null and f.account_id = $2 and t.account_id is distinct from f.account_id and e.deleted_at is null
              and coalesce(o.google->>'kind', '') <> 'return' and (b.state is distinct from 'connected' or o.attempts > 0) and o.followed is distinct from e.updated_at
            order by o.created_at limit $3
            """, r => new DueFollow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.TextOrNull(3), r.GetString(4), r.Time(5)), ct, account.UserId, account.Id, limit);

    public Task FollowedAsync(Guid userId, Guid entryId, DateTimeOffset version, CancellationToken ct = default) =>
        db.ExecAsync("update outbox set followed = $3 where user_id = $1 and entry_id = $2", ct, userId, entryId, version);

    /// <summary>
    /// An event was moved to the entry's calendar at Google (events.move, guests and all): the entry is that event, the removal it was is done, and a later failure does not take the move back.
    /// </summary>
    public Task MovedAsync(Guid userId, Guid entryId, Removal from, Guid into, string? etag, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            if (await conn.ExecAsync(tx, "update entry set google_event_id = $3, google_etag = $4 where user_id = $1 and id = $2 and calendar_id = $5", ct, userId, entryId, from.E, etag, into) == 0) return;          // moved again meanwhile
            await conn.ExecAsync(tx, """
                update outbox o set removals = (select jsonb_agg(x) from jsonb_array_elements(o.removals) x where not (x->>'C' = $3 and x->>'E' = $4)), google = o.google - 'home'
                where o.user_id = $1 and o.entry_id = $2 and o.removals is not null
                """, ct, userId, entryId, from.C.ToString("D"), from.E);
        }, ct);

    public Task RemovedAsync(Guid userId, Guid calendarId, string eventId, CancellationToken ct = default) =>
        db.ExecAsync("delete from google_removal where user_id = $1 and calendar_id = $2 and event_id = $3", ct, userId, calendarId, eventId);

    public Task FailRemovalAsync(Guid userId, Guid calendarId, string eventId, TimeSpan wait, CancellationToken ct = default) =>
        db.ExecAsync("update google_removal set attempts = attempts + 1, next_try_at = $4 where user_id = $1 and calendar_id = $2 and event_id = $3", ct, userId, calendarId, eventId, clock.GetUtcNow() + wait);

    /// <summary>
    /// Marks the row as begun, committed before the first call to Google: from now on it is never dropped unsent. False when the row is not in this version any more (changed or taken back meanwhile): then nothing is sent now.
    /// </summary>
    public async Task<bool> BeginAsync(OutboxRow row, CancellationToken ct = default) =>
        await db.ExecAsync("update outbox set sent = coalesce(sent, '{}'::jsonb) where user_id = $1 and entry_id = $2 and version = $3", ct, row.UserId, row.EntryId, row.Version) == 1;

    /// <summary>What is about to be tried (<c>Calendar.Google.Sent</c>), committed before the call. Kept whatever the row's version: the try is a fact.</summary>
    public Task RecordAsync(Guid userId, Guid entryId, string sent, CancellationToken ct = default) =>
        db.ExecAsync("update outbox set sent = $3::jsonb where user_id = $1 and entry_id = $2", ct, userId, entryId, sent);

    /// <summary>What waits for one entry, or null.</summary>
    public Task<OutboxRow?> WaitingAsync(Guid userId, Guid entryId, CancellationToken ct = default) =>
        db.FirstAsync("select entry_id, user_id, op, attempts, version, removals::text, google::text, sent::text from outbox where user_id = $1 and entry_id = $2",
            r => new OutboxRow(r.GetGuid(0), r.GetGuid(1), r.GetString(2), r.GetInt32(3), r.GetInt64(4), r.TextOrNull(5), r.TextOrNull(6), r.TextOrNull(7)), ct, userId, entryId);

    /// <summary>
    /// The row is done, but only in the version that was sent: a change that came in while the write was on its way has a new version and stays queued
    /// (else the acknowledgement of the first write would delete the second, and Google would never get it).
    /// </summary>
    public Task<int> CompleteOutboxAsync(OutboxRow sent, CancellationToken ct = default) =>
        db.ExecAsync("delete from outbox where user_id = $1 and entry_id = $2 and version = $3", ct, sent.UserId, sent.EntryId, sent.Version);

    /// <summary>A failed try backs off, again only for the version that was sent: a newer change is due at once and keeps its count.</summary>
    public Task FailOutboxAsync(OutboxRow sent, string code, TimeSpan wait, CancellationToken ct = default) =>
        db.ExecAsync("update outbox set attempts = attempts + 1, last_error = $4, next_try_at = $5 where user_id = $1 and entry_id = $2 and version = $3", ct, sent.UserId, sent.EntryId, sent.Version, code, clock.GetUtcNow() + wait);

    /// <summary>A write that could not even be tried (no token): it waits, the count of attempts stays as it was (R3-6).</summary>
    public Task DeferOutboxAsync(OutboxRow sent, string code, TimeSpan wait, CancellationToken ct = default) =>
        db.ExecAsync("update outbox set last_error = $4, next_try_at = $5 where user_id = $1 and entry_id = $2 and version = $3", ct, sent.UserId, sent.EntryId, sent.Version, code, clock.GetUtcNow() + wait);

    // ---------- giving a write up, never silently ----------

    /// <summary>
    /// What the person wanted, as a notice keeps it (<c>o</c> the outbox row, <c>e</c> the entry, <c>j</c> the journal row of a series step, whose wanted values the entry does not hold yet).
    /// </summary>
    internal const string LostSql = """
        coalesce(j.after_json, jsonb_build_object('title', e.title, 'start', e.starts_at, 'end', e.ends_at, 'allDay', e.all_day, 'location', e.location, 'notes', e.notes, 'color', e.color,
          'reminders', to_jsonb(e.reminders), 'busy', e.busy, 'recur', e.recur, 'deleted', e.deleted_at is not null)) || jsonb_build_object('op', o.op)
        """;
    internal const string LostFrom = """
        outbox o join entry e on e.id = o.entry_id and e.user_id = o.user_id
        left join entry_change j on j.user_id = o.user_id and j.id = (o.google->>'change')::bigint and o.google->>'kind' in ('series', 'series-delete', 'series-restore', 'split', 'unsplit')
        """;

    /// <summary>
    /// A write is given up (Google's version is newer, or the event may not be written after all): the entry is Google's again with the next read, what the person wanted is kept in a notice, and the row leaves the queue, with it what
    /// waited for it (the new half of a split). False when a newer change was merged into the row meanwhile: that is tried first.
    /// </summary>
    public Task<bool> GiveUpAsync(OutboxRow sent, string notice, CancellationToken ct = default) =>
        db.InTransactionAsync((conn, tx) => DropAsync(conn, tx, sent.UserId, sent.EntryId, sent.Version, notice, ct), ct);

    /// <summary>The same inside a transaction, also for a row the read of a calendar gives up (<paramref name="notice"/> null: nothing to tell).</summary>
    public async Task<bool> DropAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid userId, Guid entryId, long? version, string? notice, CancellationToken ct)
    {
        (long Version, string Op, bool Begun, string? Sent, string? Google)? row = null;
        await using (var cmd = conn.Cmd(tx, "select version, op, sent is not null, sent::text, google::text from outbox where user_id = $1 and entry_id = $2 for update", userId, entryId))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            if (await r.ReadAsync(ct)) row = (r.GetInt64(0), r.GetString(1), r.GetBoolean(2), r.TextOrNull(3), r.TextOrNull(4));
        if (row is not { } waiting || version is { } v && waiting.Version != v) return false;
        var write = Calendar.Google.GoogleWrite.From(waiting.Google);
        if (notice is not null)
            await conn.ExecAsync(tx, $"insert into sync_notice (id, user_id, entry_id, kind, lost) select $3, o.user_id, o.entry_id, $4, {LostSql} from {LostFrom} where o.user_id = $1 and o.entry_id = $2", ct, userId, entryId, Ids.New(), notice);
        // a move that is given up is never a loss: the entry goes back where its event is (or was, when it was taken out already)
        if (write is { Home: { } home, Kind: not Calendar.Google.GoogleWrite.Return } && await GoHomeAsync(conn, tx, userId, entryId, write, home, waiting.Sent, ct)) return true;
        var step = write is not null && Calendar.Google.GoogleWrite.Protected.Contains(write.Kind);
        // "-" is no version Google has: nothing is written over what is there before the read has said what it is
        if (step) await conn.ExecAsync(tx, "update entry set google_etag = null where user_id = $1 and id = $2", ct, userId, entryId);          // the entry itself was not changed
        else
        {
            // an insert that was never begun never existed. Anything else may be at Google: the entry is kept under the id it was sent with, alive, and the read of the whole calendar says whether it is there
            var id = Calendar.Google.Sent.From(waiting.Sent)?.Id ?? Calendar.Google.GoogleClient.EventId(entryId);
            await conn.ExecAsync(tx, """
                update entry e set google_etag = '-',
                  google_event_id = case when google_event_id is null and $3 and not exists (select 1 from entry x where x.calendar_id = e.calendar_id and x.google_event_id = $4) then $4 else google_event_id end,
                  exdates = case when readonly or google_event_id is null and not $3 and $5 then exdates else '{}' end,          -- the dates taken out come again with Google's version
                  deleted_at = case when google_event_id is null and not $3 and $5 then now() when (google_event_id is not null or $3) and ends_at > now() - interval '7 days' then null else deleted_at end,
                  state = case when (google_event_id is not null or $3) and deleted_at is not null and state = 'cancelled' and origin in ('routine', 'task') then 'planned' else state end
                where user_id = $1 and id = $2
                """, ct, userId, entryId, waiting.Begun, id, waiting.Op == "insert");
        }
        if (write?.Change is { } change) await NeverArrivedAsync(conn, tx, userId, change, ct);
        await conn.ExecAsync(tx, "update google_calendar set sync_token = null, sync_state = 'needs_full', next_sync_at = now() where user_id = $1 and id = (select calendar_id from entry where user_id = $1 and id = $2)", ct, userId, entryId);
        var waited = new List<Guid>();
        await using (var cmd = conn.Cmd(tx, "select entry_id from outbox where user_id = $1 and google->>'old' = $2::text", userId, entryId))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) waited.Add(r.GetGuid(0));
        await conn.ExecAsync(tx, "delete from outbox where user_id = $1 and entry_id = $2", ct, userId, entryId);
        foreach (var next in waited) await DropAsync(conn, tx, userId, next, null, notice ?? "google_won", ct);
        return true;
    }

    /// <summary>
    /// The waiting writes named by <paramref name="which"/> (over <c>o</c> and <c>e</c>, $1 the owner, $2 on the rest) go, as their entries or their calendar do (it left the list, a disconnect): each is told, a taking back among them
    /// never happened, and the rows leave the queue.
    /// </summary>
    internal static async Task DroppedAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid userId, string which, object[] args, CancellationToken ct)
    {
        await using var sql = SqlTx.Over(conn, tx);
        await DroppedAsync(sql, userId, which, args, ct);
    }

    internal static async Task DroppedAsync(SqlTx tx, Guid userId, string which, object[] args, CancellationToken ct)
    {
        object?[] all = [userId, .. args];
        await tx.ExecAsync($"""
            insert into sync_notice (id, user_id, entry_id, kind, lost)
            select gen_random_uuid(), o.user_id, o.entry_id, case when o.sent is not null and o.google->>'kind' in ('split', 'unsplit') then 'half' else 'dropped' end, {LostSql}
            from {LostFrom} where o.user_id = $1 and {which}
            """, ct, all);
        var changes = await tx.QueryAsync($"select (o.google->>'change')::bigint from outbox o join entry e on e.id = o.entry_id and e.user_id = o.user_id where o.user_id = $1 and o.google->>'change' is not null and {which}",
            r => r.GetInt64(0), ct, all);
        foreach (var change in changes)
        {
            await tx.ExecAsync(NeverArrivedUndoneSql, ct, userId, change);
            await tx.ExecAsync(NeverArrivedDropSql, ct, userId, change);
        }
        await tx.ExecAsync($"delete from outbox o using entry e where e.id = o.entry_id and e.user_id = o.user_id and o.user_id = $1 and {which}", ct, all);
    }

    /// <summary>
    /// The entry of a move that was given up stands in the calendar it really is in at Google again, as it is there: a step looks whether the event was taken out already and confirms it again if so, what the move may have made in the
    /// other calendar is removed, and the calendars are read, so the entry holds what Google holds. False when that calendar is not the app's any more.
    /// </summary>
    private static async Task<bool> GoHomeAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid userId, Guid entryId, Calendar.Google.GoogleWrite write, Removal home, string? sent, CancellationToken ct)
    {
        await using (var cmd = conn.Cmd(tx, "select 1 from google_calendar where user_id = $1 and id = $2 and is_own", userId, home.C))
            if (await cmd.ExecuteScalarAsync(ct) is null) return false;
        Guid? target = null;
        string? removals = null;
        await using (var cmd = conn.Cmd(tx, "select e.calendar_id, o.removals::text from outbox o join entry e on e.id = o.entry_id and e.user_id = o.user_id where o.user_id = $1 and o.entry_id = $2", userId, entryId))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            if (await r.ReadAsync(ct)) (target, removals) = (r.IsDBNull(0) ? null : r.GetGuid(0), r.TextOrNull(1));
        var leftovers = removals is null ? [] : JsonSerializer.Deserialize<List<Removal>>(removals)!;
        if (target is { } into) leftovers.Add(new Removal(into, Calendar.Google.Sent.From(sent) is { Id: { } tried, Cal: var of } && of == into ? tried : Calendar.Google.GoogleClient.EventId(entryId)));
        leftovers = [.. leftovers.Where(x => (x.C, x.E) != (home.C, home.E)).DistinctBy(x => (x.C, x.E))];
        // the event at home is wanted again, whatever was still to remove of it
        await conn.ExecAsync(tx, "delete from google_removal where user_id = $1 and calendar_id = $2 and event_id = $3", ct, userId, home.C, home.E);
        await conn.ExecAsync(tx, "update entry set calendar_id = $3, google_event_id = $4, google_etag = '-', deleted_at = null, state = case when state = 'cancelled' and origin in ('routine', 'task') then 'planned' else state end where user_id = $1 and id = $2", ct,
            userId, entryId, home.C, home.E);
        await conn.ExecAsync(tx, "update outbox set op = 'update', google = $3::jsonb, removals = $4::jsonb, sent = $5::jsonb, created_at = now(), attempts = 0, next_try_at = now(), last_error = null, version = nextval('outbox_version') where user_id = $1 and entry_id = $2", ct,
            userId, entryId, new Calendar.Google.GoogleWrite { Kind = Calendar.Google.GoogleWrite.Return, Home = home, Change = write.Change }.ToJson(),
            leftovers.Count == 0 ? null : JsonSerializer.Serialize(leftovers), new Calendar.Google.Sent(home.C, home.E, [Calendar.Google.EventState.Cancelled]).ToJson());
        await conn.ExecAsync(tx, "update google_calendar set sync_token = null, sync_state = 'needs_full', next_sync_at = now() where user_id = $1 and id = any($2)", ct, userId, new[] { home.C, target ?? home.C });
        return true;
    }

    // a taking back that never arrived is not in the journal: the change it was to take back stands
    private const string NeverArrivedUndoneSql = "update entry_change set google = google - 'undoing' where user_id = $1 and google->>'undoing' = $2::text";
    private const string NeverArrivedDropSql = "delete from entry_change where user_id = $1 and id = $2 and google->>'kind' = 'undo' and jsonb_exists(google, 'pending')";

    private static async Task NeverArrivedAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid userId, long change, CancellationToken ct)
    {
        await conn.ExecAsync(tx, NeverArrivedUndoneSql, ct, userId, change);
        await conn.ExecAsync(tx, NeverArrivedDropSql, ct, userId, change);
    }

    /// <summary>A step that takes a change back arrived at Google: only now the journal says it was taken back.</summary>
    public Task ArrivedAsync(Guid userId, long change, CancellationToken ct = default) =>
        db.InTransactionAsync((conn, tx) => ArrivedAsync(conn, tx, userId, change, ct), ct);

    private static async Task ArrivedAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid userId, long change, CancellationToken ct)
    {
        await conn.ExecAsync(tx, "update entry_change set undone_at = coalesce(undone_at, now()), google = google - 'undoing' where user_id = $1 and google->>'undoing' = $2::text", ct, userId, change);
        await conn.ExecAsync(tx, "update entry_change set google = google - 'pending' where user_id = $1 and id = $2 and google->>'kind' = 'undo'", ct, userId, change);
    }

    /// <summary>
    /// Rows that never got through for a week are dropped (ARCHITECTURE.md 2.5). Never silently: each dropped row becomes a notice (<c>not_sent</c>, or <c>half</c> for a series cut that may be half there) for its owner, with what
    /// the person wanted. An entry of the app's calendars stays as it is here; one of the person's own Google calendars is Google's again.
    /// </summary>
    public async Task<int> DropStaleOutboxAsync(CancellationToken ct = default)
    {
        var stale = await db.QueryAsync("""
            select o.user_id, o.entry_id, e.readonly or o.google->>'home' is not null, o.sent is not null and coalesce(o.google->>'kind', '') in ('split', 'unsplit') from outbox o join entry e on e.id = o.entry_id and e.user_id = o.user_id
            where o.created_at < now() - interval '7 days' and e.kept_calendar is null and coalesce(o.google->>'kind', '') <> 'return'
            """, r => (User: r.GetGuid(0), Entry: r.GetGuid(1), GoesBack: r.GetBoolean(2), Half: r.GetBoolean(3)), ct);
        var dropped = 0;
        foreach (var row in stale)
            if (await db.InTransactionAsync(async (conn, tx) =>
            {
                var kind = row.Half ? "half" : "not_sent";
                // an entry of the person's own Google calendars is Google's again, and a move goes back where the event is
                if (row.GoesBack) return await DropAsync(conn, tx, row.User, row.Entry, null, kind, ct);
                await conn.ExecAsync(tx, $"insert into sync_notice (id, user_id, entry_id, kind, lost) select $3, o.user_id, o.entry_id, $4, {LostSql} from {LostFrom} where o.user_id = $1 and o.entry_id = $2", ct, row.User, row.Entry, Ids.New(), kind);
                if (await conn.ExecAsync(tx, "delete from outbox where user_id = $1 and entry_id = $2", ct, row.User, row.Entry) != 1) return false;          // gone with what it waited for
                // a new half whose old series never ended at Google would double its dates: it goes too
                var waited = new List<Guid>();
                await using (var cmd = conn.Cmd(tx, "select entry_id from outbox where user_id = $1 and google->>'old' = $2::text", row.User, row.Entry))
                await using (var r = await cmd.ExecuteReaderAsync(ct))
                    while (await r.ReadAsync(ct)) waited.Add(r.GetGuid(0));
                foreach (var next in waited) await DropAsync(conn, tx, row.User, next, null, kind, ct);
                return true;
            }, ct)) dropped++;
        return dropped;
    }

    /// <summary>The attempts after which a write to Google counts as failing: the person is told (F37).</summary>
    public const int FailingAttempts = 3;

    /// <summary>How many of the person's own rows keep failing to be written to Google, and the last error of the newest of them. Only this person's rows (DATA-03).</summary>
    public static readonly string FailingSql = $"""
        select count(*), (select f.last_error from outbox f where f.user_id = $1 and f.attempts >= {FailingAttempts} order by f.created_at desc limit 1)
        from outbox o where o.user_id = $1 and o.attempts >= {FailingAttempts}
        """;

    /// <summary>F37: whether the person's writes keep failing because the own calendar is gone at Google (the newest failing row says NotFound). Only her rows (DATA-03).</summary>
    public async Task<bool> OwnCalendarMissingAsync(Guid userId, CancellationToken ct = default) =>
        (await db.QueryAsync(FailingSql, r => (Count: r.GetInt64(0), Error: r.IsDBNull(1) ? null : r.GetString(1)), ct, userId)) is [{ Count: > 0, Error: "NotFound" }];

    /// <summary>The calendars whose writes keep failing because they are gone at Google. Only this person's rows (DATA-03).</summary>
    public Task<List<Guid>> MissingCalendarsAsync(Guid userId, CancellationToken ct = default) =>
        db.QueryAsync($"select distinct e.calendar_id from outbox o join entry e on e.id = o.entry_id and e.user_id = o.user_id where o.user_id = $1 and o.attempts >= {FailingAttempts} and o.last_error = 'NotFound' and e.calendar_id is not null",
            r => r.GetGuid(0), ct, userId);

    /// <summary>Whether this one entry of the person keeps failing to be written to Google.</summary>
    public static readonly string EntryFailingSql = $"select exists (select 1 from outbox o where o.user_id = $1 and o.entry_id = $2 and o.attempts >= {FailingAttempts})";

    public Task<int> OutboxCountAsync(Guid userId, CancellationToken ct = default) => db.ScalarAsync<long>("select count(*) from outbox where user_id = $1", ct, userId).ContinueWith(t => (int)t.Result);

    public Task<bool> HasOldOutboxAsync(CancellationToken ct = default) =>
        db.ScalarAsync<bool>("select exists (select 1 from outbox o where created_at < now() - interval '1 hour' and (not bulk or attempts > 0) and " + NotKept + ")", ct);

    // ---------- applying what came from Google (no outbox) ----------

    /// <summary>
    /// Stores what Google answered, only while the entry is still in the calendar it was written into (<paramref name="calendarId"/>). When the entry was deleted here meanwhile and nothing waits, a delete is queued in the same
    /// statement; what waits already (with the person's choice for the guests and the author) stays as it is.
    /// </summary>
    public Task SetSentAsync(Guid entryId, string googleEventId, string? etag, DateTimeOffset? updated, CancellationToken ct = default, Guid? calendarId = null) =>
        db.ExecAsync("""
            with sent as (update entry set google_event_id = $2, google_etag = $3, google_updated = $4 where id = $1 and ($5::uuid is null or calendar_id = $5) returning id, user_id, deleted_at, calendar_id, readonly)
            insert into outbox (entry_id, user_id, op, google) select id, user_id, 'delete', case when readonly then '{"kind":"delete","by":"person"}'::jsonb end from sent where deleted_at is not null and calendar_id is not null
            on conflict (entry_id) do nothing
            """, ct, entryId, googleEventId, etag, updated, calendarId);

    /// <summary>The event id the entry goes by from now on, with no version known: found by a read (a write whose answer was lost), or chosen for a new event before it is sent.</summary>
    public Task AttachAsync(Guid userId, Guid entryId, string googleEventId, CancellationToken ct = default) =>
        db.ExecAsync("update entry set google_event_id = $3, google_etag = null where user_id = $1 and id = $2", ct, userId, entryId, googleEventId);

    /// <summary>The version of an event that is as the app left it, while a change of it still waits.</summary>
    public Task SetSeenAsync(Guid userId, Guid entryId, string etag, DateTimeOffset? updated, CancellationToken ct = default) =>
        db.ExecAsync("update entry set google_etag = $3, google_updated = $4 where user_id = $1 and id = $2", ct, userId, entryId, etag, updated);

    /// <summary>The calendar is read whole again at the next round: after a series step, and after a write Google did not take (the values here are Google's again).</summary>
    public Task RereadAsync(Guid userId, Guid calendarId, CancellationToken ct = default) =>
        db.ExecAsync("update google_calendar set sync_token = null, sync_state = 'needs_full', next_sync_at = now() where user_id = $1 and id = $2", ct, userId, calendarId);

    /// <summary>The way back of a series step learns which version of the event the write made (only then it may be taken back).</summary>
    public Task SetWrittenAsync(Guid userId, long change, string? etag, string? newEtag, CancellationToken ct = default) =>
        db.ExecAsync("update entry_change set google = google || jsonb_strip_nulls(jsonb_build_object('etag', $3::text, 'newEtag', $4::text)) where user_id = $1 and id = $2 and google is not null", ct, userId, change, etag, newEtag);

    public Task InsertFromGoogleAsync(Guid userId, Guid calendarId, bool own, string zone, string googleEventId, string title, DateTimeOffset start, DateTimeOffset end, bool allDay, bool busy,
        string? etag, DateTimeOffset? updated, EntryExtras? extras = null, CancellationToken ct = default, GoogleFacts facts = default) =>
        db.ExecAsync("""
            insert into entry (id, user_id, calendar_id, google_event_id, google_etag, google_updated, origin, title, starts_at, ends_at, all_day, zone, busy, pinned, readonly, location, notes, color, recur, exdates, reminders, google_color, remind_default, g_series, g_original, g_fixed, g_guests)
            values ($1, $2, $3, $4, $5, $6, 'google', $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22, $23, $24, $25, $26)
            on conflict (calendar_id, google_event_id) where google_event_id is not null do nothing
            """, ct, Ids.New(), userId, calendarId, googleEventId, etag, updated, title, start, end, allDay, zone, busy, own, !own,
            extras?.Location, extras?.Notes, extras?.Color, extras?.Recur, extras?.Exdates ?? [], Smallints(extras?.Reminders), extras?.GoogleColor, extras?.RemindDefault ?? false, facts.Series, facts.Original, facts.Fixed, facts.Guests);

    /// <summary>A date of a series changed at Google is an entry of its own: it shows the series' files.</summary>
    public Task CopyFilesByEventAsync(Guid userId, Guid calendarId, string seriesEvent, string dateEvent, CancellationToken ct = default) => EntryFiles.CopyByEventAsync(db, userId, calendarId, seriesEvent, dateEvent, ct);

    /// <param name="keepExdates">Dates taken out here that Google's version does not name (an edited occurrence of the series, told by its own event) stay out.</param>
    public Task UpdateFromGoogleAsync(Guid id, string title, DateTimeOffset start, DateTimeOffset end, bool allDay, bool busy, string? etag, DateTimeOffset? updated, bool pin, EntryExtras? extras = null, CancellationToken ct = default) =>
        db.ExecAsync("""
            update entry set title = $2, starts_at = $3, ends_at = $4, all_day = $5, busy = $6, google_etag = $7, google_updated = $8, pinned = pinned or $9, deleted_at = null, updated_at = now(),
              location = $10, notes = $11, color = $12, recur = $13, reminders = $15, google_color = $16, remind_default = $17,
              exdates = (select coalesce(array_agg(distinct d order by d), '{}') from unnest(exdates || $14::date[]) d)
            where id = $1
            """, ct, id, title, start, end, allDay, busy, etag, updated, pin, extras?.Location, extras?.Notes, extras?.Color, extras?.Recur, extras?.Exdates ?? [], Smallints(extras?.Reminders), extras?.GoogleColor, extras?.RemindDefault ?? false);

    /// <summary>What Google says of an event besides its values, kept also when the event itself did not change (an echo of the app's own write, a calendar read again).</summary>
    public Task SetFactsAsync(Guid userId, Guid id, GoogleFacts facts, CancellationToken ct = default) =>
        db.ExecAsync("update entry set g_series = $3, g_original = $4, g_fixed = $5, g_guests = $6 where user_id = $1 and id = $2 and (g_series, g_original, g_fixed, g_guests) is distinct from ($3, $4, $5, $6)", ct,
            userId, id, facts.Series, facts.Original, facts.Fixed, facts.Guests);

    /// <summary>One occurrence of a series is gone or was edited at Google: its date is taken out of the series here (no write back).</summary>
    public Task AddExdateFromGoogleAsync(Guid userId, Guid id, DateOnly date, CancellationToken ct = default) =>
        db.ExecAsync("update entry set exdates = (select array_agg(distinct d order by d) from unnest(exdates || $3::date) d), updated_at = now() where user_id = $1 and id = $2 and recur is not null and not ($3 = any(exdates)) and cardinality(exdates) < 500", ct, userId, id, date);

    public Task SoftDeleteFromGoogleAsync(Guid id, CancellationToken ct = default) =>
        db.ExecAsync("update entry set deleted_at = coalesce(deleted_at, now()), updated_at = now(), state = case when origin in ('routine', 'task') then 'cancelled' else state end where id = $1", ct, id);

    /// <summary>
    /// Google's version won (3.3): the queued change of this entry is dropped, whatever its version, and with it what waited for it (the person is told by a notice). A step that is not about this one event's values (a series) stays.
    /// </summary>
    public Task DropPendingAsync(Guid userId, Guid entryId, bool reached, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            // a taking back that is dropped here is settled: it arrived when Google already is as it wanted (<paramref name="reached"/>), else it never happened
            long? change = null;
            await using (var cmd = conn.Cmd(tx, "select (google->>'change')::bigint from outbox where user_id = $1 and entry_id = $2 and coalesce(google->>'kind', '') <> all ($3) for update", userId, entryId, Calendar.Google.GoogleWrite.Protected))
                if (await cmd.ExecuteScalarAsync(ct) is long found) change = found;
            if (change is { } step)
            {
                if (reached) await ArrivedAsync(conn, tx, userId, step, ct);
                else await NeverArrivedAsync(conn, tx, userId, step, ct);
            }
            var waited = new List<Guid>();
            await using (var cmd = conn.Cmd(tx, "select entry_id from outbox where user_id = $1 and google->>'old' = $2::text", userId, entryId))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) waited.Add(r.GetGuid(0));
            // a move whose new event Google already holds (it was read there): the events in the calendars it left are still removed, whatever becomes of this row
            await conn.ExecAsync(tx, """
                insert into google_removal (user_id, calendar_id, event_id, notify)
                select o.user_id, (x->>'C')::uuid, x->>'E', o.google->>'notify' from outbox o join entry e on e.id = o.entry_id and e.user_id = o.user_id, jsonb_array_elements(o.removals) x
                where o.user_id = $1 and o.entry_id = $2 and o.removals is not null and (x->>'C')::uuid is distinct from e.calendar_id and coalesce(o.google->>'kind', '') <> all ($3)
                on conflict do nothing
                """, ct, userId, entryId, Calendar.Google.GoogleWrite.Protected);
            await conn.ExecAsync(tx, "delete from outbox where user_id = $1 and entry_id = $2 and coalesce(google->>'kind', '') <> all ($3)", ct, userId, entryId, Calendar.Google.GoogleWrite.Protected);
            foreach (var next in waited) await DropAsync(conn, tx, userId, next, null, "google_won", ct);
        }, ct);

    /// <summary>Before Google's version replaces a change that waited: the dates taken out of a series here go, and Google's come with its version (else one that never reached Google stayed out here only).</summary>
    public Task ClearExdatesAsync(Guid userId, Guid id, CancellationToken ct = default) =>
        db.ExecAsync("update entry set exdates = '{}' where user_id = $1 and id = $2 and not readonly", ct, userId, id);

    /// <summary>Entries of a calendar that Google did not list in a full read: gone at Google.</summary>
    public Task<List<EntryRow>> LiveOfCalendarAsync(Guid userId, Guid calendarId, CancellationToken ct = default) =>
        db.QueryAsync($"select {Cols} from entry e where e.user_id = $1 and e.calendar_id = $2 and e.google_event_id is not null and e.deleted_at is null", Read, ct, userId, calendarId);

    // the purge of deleted entries after 30 days is base's (Bin, AddBinPurge("entry") in Program.cs); its outbox row goes with the entry (on delete cascade)

    // ---------- the AI's right taken back under a write that holds the person's change too ----------

    /// <summary>
    /// The entry is again as the person left it (the journal's values before the AI's first change after theirs), the AI's rows are taken back, the person is told what was not sent, and what waits is the person's write.
    /// </summary>
    public async Task TakeBackAiAsync(Guid userId, Guid entryId, CancellationToken ct = default)
    {
        await using var tx = await SqlTx.BeginAsync(db, ct);
        const string AiSince = "user_id = $1 and entry_id = $2 and who = 'ai' and undone_at is null and id > coalesce((select max(id) from entry_change where user_id = $1 and entry_id = $2 and who = 'person'), 0)";
        var told = (await tx.QueryAsync("select title from entry where user_id = $1 and id = $2 for update", r => r.GetString(0), ct, userId, entryId)).FirstOrDefault();
        if (told is null) return;
        await tx.ExecAsync($"""
            update entry e set title = b->>'title', starts_at = (b->>'start')::timestamptz, ends_at = (b->>'end')::timestamptz, all_day = (b->>'allDay')::boolean, busy = (b->>'busy')::boolean, kind = b->>'kind',
              pinned = (b->>'pinned')::boolean, state = b->>'state', location = b->>'location', notes = b->>'notes', color = b->>'color', recur = b->>'recur', google_color = b->>'googleColor',
              remind_default = coalesce((b->>'remindDefault')::boolean, false), reminders = array(select x::smallint from jsonb_array_elements_text(b->'reminders') x),
              exdates = array(select x::date from jsonb_array_elements_text(b->'exdates') x), deleted_at = case when (b->>'deleted')::boolean then coalesce(e.deleted_at, now()) end, updated_at = now()
            from (select before_json as b from entry_change where {AiSince} and before_json is not null order by id limit 1) was
            where e.user_id = $1 and e.id = $2
            """, ct, userId, entryId);
        await tx.ExecAsync($"update entry_change set undone_at = now() where {AiSince}", ct, userId, entryId);
        await tx.ExecAsync("""
            update outbox o set google = o.google || '{"by":"person","mine":false}'::jsonb || case when o.google->>'kind' = 'delete' and e.deleted_at is null then '{"kind":"patch"}'::jsonb else '{}'::jsonb end,
              op = case when e.deleted_at is not null then 'delete' when e.google_event_id is null then 'insert' else 'update' end, attempts = 0, next_try_at = now(), last_error = null, version = nextval('outbox_version')
            from entry e where o.user_id = $1 and o.entry_id = $2 and e.id = o.entry_id and e.user_id = o.user_id
            """, ct, userId, entryId);
        await tx.ExecAsync("insert into sync_notice (id, user_id, entry_id, kind, lost) values ($1, $2, $3, 'refused', $4::jsonb)", ct, Ids.New(), userId, entryId, JsonSerializer.Serialize(new { title = told }, JsonSerializerOptions.Web));
        await tx.CommitAsync(ct);
    }

    // ---------- notices of edits Google replaced ----------

    public Task AddNoticeAsync(Guid userId, Guid entryId, string kind, object lost, CancellationToken ct = default) =>
        db.ExecAsync("insert into sync_notice (id, user_id, entry_id, kind, lost) values ($1, $2, $3, $4, $5::jsonb)", ct, Ids.New(), userId, entryId, kind, JsonSerializer.Serialize(lost, JsonSerializerOptions.Web));

    /// <summary>The notices a person has not seen yet ($1 owner), newest last; read on the request's connection by the service that shows them.</summary>
    internal const string UnseenNoticesSql = """
        select n.id, n.entry_id, n.kind, n.lost::text, n.created_at,
          (select a.account_label from entry e join google_calendar g on g.id = e.calendar_id and g.user_id = e.user_id join outside_accounts a on a.id = g.account_id and a.user_id = g.user_id
           where e.id = n.entry_id and e.user_id = n.user_id and (select count(*) from outside_accounts x where x.user_id = n.user_id and x.provider = 'google') > 1)
        from sync_notice n where n.user_id = $1 and n.seen_at is null order by n.created_at limit 50
        """;

    internal static NoticeRow ReadNotice(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetString(2), JsonDocument.Parse(r.GetString(3)).RootElement.Clone(), r.Time(4)) { Account = r.TextOrNull(5) };

    public Task<List<NoticeRow>> UnseenNoticesAsync(Guid userId, CancellationToken ct = default) => db.QueryAsync(UnseenNoticesSql, ReadNotice, ct, userId);

    public Task<Guid?> TaskOfAsync(Guid userId, Guid entryId, CancellationToken ct = default) => db.ScalarAsync<Guid?>("select task_id from entry where user_id = $1 and id = $2", ct, userId, entryId);

    // ---------- blocks of routines ----------

    /// <summary>Done, skipped or open again. Only for the blocks of routines; nothing changes at Google (the state is the app's).</summary>
    public async Task<bool> SetStateAsync(Guid userId, Guid id, string state, CancellationToken ct = default) =>
        await db.ExecAsync("update entry set state = $3, updated_at = now() where user_id = $1 and id = $2 and origin in ('routine', 'task') and deleted_at is null and state <> 'cancelled'", ct, userId, id, state) == 1;

    /// <summary>Blocks that were never decided and whose day is over become "skipped": counted, not dropped (ARCHITECTURE.md 4.6).</summary>
    public async Task<int> SkipPastBlocksAsync(Guid userId, DateTimeOffset before, CancellationToken ct = default)
    {
        // a task that was skipped moves up in the order (skip_count), so it does not sink for ever
        await db.ExecAsync("update task set skip_count = skip_count + 1 where user_id = $1 and id in (select task_id from entry where user_id = $1 and origin = 'task' and state = 'planned' and deleted_at is null and ends_at < $2)", ct, userId, before);
        return await db.ExecAsync("update entry set state = 'skipped', updated_at = now() where user_id = $1 and origin in ('routine', 'task') and state = 'planned' and deleted_at is null and ends_at < $2", ct, userId, before);
    }

    /// <summary>
    /// After Google was connected: the blocks made while there was no own calendar are attached to it, but not sent yet. A calendar that was kept at a disconnect may still
    /// hold their events: the first full read of the calendar finds them again (by the private mark of each event) and only what is still missing is sent, see
    /// <see cref="EnqueueUnsentAsync"/>.
    /// </summary>
    public Task AdoptLocalPlanAsync(Guid userId, Guid ownCalendarId, CancellationToken ct = default) =>
        db.ExecAsync("update entry set calendar_id = $2 where user_id = $1 and origin in ('routine', 'task') and calendar_id is null and kept_calendar is null and deleted_at is null and state in ('planned', 'done')", ct, userId, ownCalendarId);

    /// <summary>The same for the AI's calendar and the entries the AI made (origin 'ai'), which were kept at a disconnect.</summary>
    public Task AdoptAiEntriesAsync(Guid userId, Guid aiCalendarId, CancellationToken ct = default) =>
        db.ExecAsync("update entry set calendar_id = $2 where user_id = $1 and origin = 'ai' and calendar_id is null and kept_calendar is null and deleted_at is null", ct, userId, aiCalendarId);

    /// <summary>
    /// The calendar kept at a disconnect (<paramref name="which"/>: "own", "ai" or "extra") is the one connected again: its entries go back into it under their event ids, so the first read finds them and nothing comes twice. What waited
    /// to be sent still waits, with its author, its moves and its tries; what was changed or deleted here meanwhile is queued for Google, and whoever acted last on such an entry is the author of what waits for it.
    /// </summary>
    public Task AdoptKeptAsync(Guid userId, Guid calendarId, string which, CancellationToken ct = default, string? googleCalendar = null) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            var back = new List<(Guid Id, string? Send, string? Latest)>();
            await using (var cmd = conn.Cmd(tx, """
                select id, case when google_event_id is null then null when kept_at is null or updated_at > kept_at then case when deleted_at is not null then 'delete' else 'update' end end,
                  (select c.who from entry_change c where c.user_id = e.user_id and c.entry_id = e.id and c.at > e.kept_at order by c.id desc limit 1)
                from entry e where user_id = $1 and kept_calendar = $2 and calendar_id is null and ($3::text is null or kept_google_calendar = $3) for update
                """, userId, which, googleCalendar))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) back.Add((r.GetGuid(0), r.TextOrNull(1), r.TextOrNull(2)));
            // the kept entries win over copies read while the calendar stood for an ordinary one (the same events, read only): they go in the same transaction, else one event would stand twice in one calendar
            const string Copies = "e.readonly and e.calendar_id = $2 and e.google_event_id in (select k.google_event_id from entry k where k.user_id = $1 and k.kept_calendar = $3 and k.calendar_id is null and k.google_event_id is not null and ($4::text is null or k.kept_google_calendar = $4))";
            object[] of = [calendarId, which, (object?)googleCalendar ?? DBNull.Value];
            await DroppedAsync(conn, tx, userId, Copies, of, ct);
            await conn.ExecAsync(tx, $"delete from entry e where e.user_id = $1 and {Copies}", ct, userId, calendarId, which, googleCalendar);
            await conn.ExecAsync(tx, "update entry set calendar_id = $3, kept_calendar = null, kept_google_calendar = null, kept_at = null where user_id = $1 and kept_calendar = $2 and calendar_id is null and ($4::text is null or kept_google_calendar = $4)", ct, userId, which, calendarId, googleCalendar);
            foreach (var (id, send, latest) in back)
            {
                if (send is not null)
                {
                    await EnqueueAsync(conn, tx, id, userId, send, ct);
                    // what was changed here meanwhile is another act: an earlier choice to tell the guests does not travel to it
                    await conn.ExecAsync(tx, "update outbox set google = google - 'notify' where user_id = $1 and entry_id = $2", ct, userId, id);
                }
                if (latest is not null)
                    await conn.ExecAsync(tx, "update outbox set google = jsonb_set(coalesce(google, '{\"kind\":\"own\"}'::jsonb), '{by}', to_jsonb($3::text)) where user_id = $1 and entry_id = $2", ct, userId, id, latest);
                // the AI's right in a calendar the person made went with the connection: what waits as the AI's is given up now, whatever the switch says later
                if (which == "extra")
                {
                    await using var ai = conn.Cmd(tx, "select 1 from outbox where user_id = $1 and entry_id = $2 and google->>'by' = 'ai'", userId, id);
                    if (await ai.ExecuteScalarAsync(ct) is not null) await DropAsync(conn, tx, userId, id, null, "refused", ct);
                }
            }
        }, ct);

    /// <summary>
    /// The kept calendar is not there any more, or another account is connected: its event ids mean nothing, and what waited for it cannot be sent (each is told). The entries stay here (the blocks and the AI's own are attached to the
    /// new calendar by the adopt methods).
    /// </summary>
    public Task ForgetKeptAsync(Guid userId, string which, CancellationToken ct = default, string? googleCalendar = null) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            await DroppedAsync(conn, tx, userId, "e.kept_calendar = $2 and ($3::text is null or e.kept_google_calendar = $3)", [which, (object?)googleCalendar ?? DBNull.Value], ct);
            await conn.ExecAsync(tx, "update entry set google_event_id = null, google_etag = null, google_updated = null, kept_calendar = null, kept_google_calendar = null, kept_at = null where user_id = $1 and kept_calendar = $2 and ($3::text is null or kept_google_calendar = $3)",
                ct, userId, which, googleCalendar);
        }, ct);

    /// <summary>Entries of the own calendar that Google does not have (no event id after the first full read) are queued for sending, once.</summary>
    public Task EnqueueUnsentAsync(Guid userId, Guid calendarId, CancellationToken ct = default) =>
        db.InTransactionAsync(async (conn, tx) =>
        {
            var ids = new List<Guid>();
            await using (var cmd = conn.Cmd(tx, "select id from entry e where e.user_id = $1 and e.calendar_id = $2 and e.google_event_id is null and e.origin in ('hand', 'routine', 'task', 'ai') and e.deleted_at is null and e.state in ('planned', 'done') and not exists (select 1 from outbox o where o.entry_id = e.id)", userId, calendarId))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) ids.Add(r.GetGuid(0));
            foreach (var id in ids) await EnqueueAsync(conn, tx, id, userId, "insert", ct);
        }, ct);
}

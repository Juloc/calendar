using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Fixed;
using Calendar.Plans;
using Npgsql;

namespace Calendar.Services;

// The list of what changed in the person's calendar and taking one change back (ARCHITECTURE.md 3.8). The rows come from the journal (entry_change) and the planner's runs (plan_run, plan_change); every statement names the owner (DATA-03).

/// <summary>Which changes to list. <c>run</c> lists one planner run with up to 200 of its changes. <c>who</c> is <c>all</c> (default), <c>ai</c>, <c>planner</c> or <c>person</c>; <c>deleted</c> lists the bin instead (entries deleted in the last 30 days). <c>cursor</c> is <c>next</c> of the page before; at most 50 items.</summary>
public sealed record ChangesInput(string? Who = null, bool? Deleted = null, string? Cursor = null, int? Limit = null, Guid? Run = null)
{
    /// <summary>How many changes of a planner run come with it; the page shows fewer than a tool gets. Never part of the tool's input.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int RunLines { get; init; } = 50;

    public static readonly string[] Whos = ["all", "ai", "planner", "person"];
}

/// <summary>
/// One entry's change. <c>Id</c> is the id <c>undo_change</c> takes (<c>Planner</c> says which kind it is); <c>Action</c> is create, change, delete, restore, move, remove or rename. The old values are filled when they differ. Of an entry whose words the caller may not see, <c>Title</c> is null.
/// </summary>
public sealed record ChangeLine(long Id, bool Planner, Guid EntryId, string Action, string? Title, DateTimeOffset? Start, DateTimeOffset? End, bool AllDay,
    DateTimeOffset? OldStart, DateTimeOffset? OldEnd, string? OldTitle, string? Reason, bool Undone, IReadOnlyList<string> Changed)
{
    /// <summary>Set for a change of a birthday (then <c>EntryId</c> is the birthday's id and there are no times): the birth date, "--MM-dd" or "yyyy-MM-dd", and the date before when it changed.</summary>
    public string? Birthday { get; init; }
    public string? OldBirthday { get; init; }

    /// <summary>Set when the change was one of a whole series ("all") or of a date and all following ("following").</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] public string? Scope { get; init; }

    /// <summary>A row that took back a series step: it is not taken back itself; for the pages only.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Final { get; init; }

    /// <summary>The change is being taken back: the step that does it has not arrived at Google yet.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] public bool Undoing { get; init; }

    /// <summary>A step of a series of a Google calendar: taking it back is sent first; for the pages only.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Step { get; init; }

    /// <summary>The address of the Google account the entry's calendar is in, only of a person with several accounts; for the pages only.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? Account { get; init; }
}

/// <summary>One change of the person or the AI, or one run of the planner with its changes. <c>By</c>: person, ai, morning or event. <c>RunId</c> is set for a run (<c>undo_run</c> takes it). <c>InBin</c>: a deleted entry that can be brought back.</summary>
public sealed record ChangeItem(DateTimeOffset At, string By, string? Client, Guid? RunId, bool Undone, bool InBin, IReadOnlyList<ChangeLine> Lines)
{
    /// <summary>Of a run: how many changes it made and how many of them still stand (the list above may be cut).</summary>
    public int Total { get; init; }
    public int Standing { get; init; }

    /// <summary>Set for the one line of a calendar file read in (then <c>Lines</c> is empty); for the pages only.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public ImportLine? Import { get; init; }
}

/// <summary>One reading of a calendar file: how many entries it made and updated, into which calendar, and when taken back how many stayed.</summary>
public sealed record ImportLine(Guid Id, int Created, int Updated, string Calendar, bool Undone, int Kept)
{
    /// <summary>Not all entries of the file were gone through (the app stopped, or it runs right now): how many of how many.</summary>
    public bool Done { get; init; }
    public int Processed { get; init; }
    public int Total { get; init; }
    /// <summary>A take back was started and has not reached the end.</summary>
    public bool UndoStarted { get; init; }
}

/// <summary>A page of changes, newest first, the cursor of the next one (null at the end) and how many entries the bin holds.</summary>
public sealed record ChangesView(IReadOnlyList<ChangeItem> Items, string? Next, int InBin);

/// <summary>
/// What changed in the person's calendar, newest first, in pages: every change the person or the AI made to entries and birthdays (create, change, delete, restore) and every run of the planner with its changes and their reasons. <c>deleted</c> lists the bin instead.
/// Use it to tell the person what was done and to find the id <c>undo_change</c> takes. A tool sees no more than the person lets it see of a calendar.
/// </summary>
[Tool]
public sealed class ReadChanges(TimeProvider clock) : Service<ChangesInput, ChangesView>
{
    public const int DefaultLimit = 30, MaxLimit = 50;

    public override ServiceInfo Info => new(Op.Read, "entries.read") { ForeignText = true };

    protected override Error? Validate(ChangesInput input) => Check(input).V.Error;

    private static (Validator V, string Who, int Limit, (DateTimeOffset At, string Kind, string Key)? After) Check(ChangesInput r)
    {
        var v = new Validator();
        var who = string.IsNullOrEmpty(r.Who) ? "all" : r.Who;
        v.OneOf("who", who, ChangesInput.Whos);
        var limit = v.Int("limit", r.Limit ?? DefaultLimit, 1, MaxLimit);
        (DateTimeOffset, string, string)? after = null;
        if (!string.IsNullOrEmpty(r.Cursor))
        {
            if (Base.Core.Cursor.TryDecode(r.Cursor, 3, out var p) && long.TryParse(p[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) && ticks is > 0 and < 3155378975999999999 && p[1] is "c" or "r" or "b" or "i" && p[2].Length <= 40)
                after = (new DateTimeOffset(ticks, TimeSpan.Zero), p[1], p[2]);
            else v.Fail("cursor", Validator.NotValid);
        }
        return (v, who, limit, after);
    }

    private static string CursorOf(DateTimeOffset at, string kind, string key) => Base.Core.Cursor.Encode(at.UtcTicks.ToString(CultureInfo.InvariantCulture), kind, key);

    // what a tool may not see at all (a calendar set to "nothing") and what it may see only as a time ("only busy")
    private static string Hidden(string entry, string snapshot, string level) => $"""
        exists (select 1 from google_calendar g where g.user_id = $1 and not g.is_ai and g.ai_visibility {level}
          and (g.id = (select e.calendar_id from entry e where e.id = {entry} and e.user_id = $1) or g.id::text = {snapshot}))
        """;

    // the bin: what was deleted of the app's calendars, and of the person's own Google calendars what was deleted here
    private const string InTheBin = "(not e.readonly or exists (select 1 from entry_change j where j.user_id = $1 and j.entry_id = e.id and j.action = 'delete' and j.undone_at is null))";

    private const string SnapshotCalendar = "coalesce(c.after_json->>'calendarId', c.before_json->>'calendarId')";

    // which account the entry's calendar is in ($1 the person): only said of a person with several, and only for a calendar of another account than the default one
    private static string AccountOf(string entry) => $"""
        (select a.account_label from entry n join google_calendar g on g.id = n.calendar_id and g.user_id = n.user_id join outside_accounts a on a.id = g.account_id and a.user_id = g.user_id
          where n.id = {entry} and n.user_id = $1 and not a.is_default and (select count(*) from outside_accounts z where z.user_id = $1 and z.provider = 'google') > 1)
        """;

    protected override async ValueTask<Result<ChangesView>> Run(Call<ChangesInput> c)
    {
        var (_, who, limit, after) = Check(c.In);
        var ai = c.Caller.SeesAsAi();
        var since = clock.GetUtcNow() - Base.Data.Bin.Keep;
        // one trip for how many the bin holds and which items the page has
        var batch = c.Sql.Batch();
        var count = batch.Add($"""
            select count(*) from entry e left join google_calendar g on g.id = e.calendar_id
            where e.user_id = $1 and e.deleted_at > $2 and {InTheBin} and (not $3 or {Calendar.Google.GoogleStore.AiLoose} or {Calendar.Google.GoogleStore.AiAny})
            """, r => r.GetInt64(0), c.UserId, since, ai);
        return c.In.Deleted == true ? await BinAsync(c, batch, count, ai, since, limit, after) : await JournalAsync(c, batch, count, ai, who, limit, after);
    }

    private static async ValueTask<ChangesView> BinAsync(Call<ChangesInput> c, SqlBatch batch, SqlBatch.Rows<long> count, bool ai, DateTimeOffset since, int limit, (DateTimeOffset At, string Kind, string Key)? after)
    {
        Guid.TryParse(after?.Key, out var lastId);
        var found = batch.Add($"""
            select {EntryStore.Cols}, not {EntryStore.AiOpen}, {AccountOf("e.id")} from entry e left join google_calendar g on g.id = e.calendar_id
            where e.user_id = $1 and e.deleted_at > $2 and {InTheBin} and (not $3 or {Calendar.Google.GoogleStore.AiLoose} or {Calendar.Google.GoogleStore.AiAny})
              and ($4::timestamptz is null or (e.deleted_at, e.id) < ($4, $5))
            order by e.deleted_at desc, e.id desc limit $6
            """, r => (Row: EntryStore.Read(r), Closed: r.GetBoolean(EntryStore.Width), Account: r.TextOrNull(EntryStore.Width + 1)), c.UserId, since, ai, after?.At, lastId, limit + 1);
        await batch.RunAsync(c.Ct);
        var (rows, inBin) = (found.Items, (int)count.Items[0]);
        var page = rows.Take(limit).Select(x =>
        {
            var e = x.Row;
            var line = new ChangeLine(0, false, e.Id, EntryJournal.Delete, ai && x.Closed ? null : e.Title, e.StartsAt, e.EndsAt, e.AllDay, null, null, null, null, false, []) { Account = x.Account };
            return new ChangeItem(e.DeletedAt!.Value, "", null, null, false, true, [line]);
        }).ToList();
        var next = rows.Count > limit ? CursorOf(page[^1].At, "b", page[^1].Lines[0].EntryId.ToString("D")) : null;
        return new ChangesView(page, next, inBin);
    }

    private async ValueTask<ChangesView> JournalAsync(Call<ChangesInput> c, SqlBatch batch, SqlBatch.Rows<long> count, bool ai, string who, int limit, (DateTimeOffset At, string Kind, string Key)? after)
    {
        // the journal's ids are numbers: padded so they order as text beside the runs' ids
        var found = batch.Add($"""
            select at, k, key from (
              select c.at as at, 'c' as k, lpad(c.id::text, 19, '0') as key from entry_change c
                where c.user_id = $1 and $8::uuid is null and $2 in ('all', c.who) and (not $3 or not {Hidden("c.entry_id", SnapshotCalendar, "= 'none'")})
                  and (c.google is null or not jsonb_exists(c.google, 'pending'))          -- a taking back that has not arrived is not listed yet
              union all
              select p.created_at, 'r', p.id::text from plan_run p
                where p.user_id = $1 and ($2 = 'all' or ($2 = 'ai' and p.by = 'ai') or ($2 = 'planner' and p.by <> 'ai')) and ($8::uuid is null or p.id = $8)
              union all
              select i.at, 'i', i.id::text from import_run i
                where i.user_id = $1 and not $3 and $8::uuid is null and $2 in ('all', 'person')
            ) x
            where $4::timestamptz is null or (at, k, key) < ($4, $5, $6)
            order by at desc, k desc, key desc limit $7
            """, r => (At: r.Time(0), Kind: r.GetString(1), Key: r.GetString(2)), c.UserId, who, ai, after?.At, after?.Kind ?? "", after?.Key ?? "", limit + 1, c.In.Run);
        await batch.RunAsync(c.Ct);
        var (heads, inBin) = (found.Items, (int)count.Items[0]);
        var next = heads.Count > limit ? CursorOf(heads[limit - 1].At, heads[limit - 1].Kind, heads[limit - 1].Key) : null;
        var page = heads.Take(limit).ToList();
        var ids = page.Where(h => h.Kind == "c").Select(h => long.Parse(h.Key, CultureInfo.InvariantCulture)).ToArray();
        var runIds = page.Where(h => h.Kind == "r").Select(h => Guid.Parse(h.Key)).ToArray();

        // one trip for what the items of the page hold
        var details = c.Sql.Batch();
        var rows = ids.Length == 0 ? null : details.Add($"""
            select c.id, c.at, c.who, c.client, c.action, c.entry_id, c.before_json::text, c.after_json::text, c.undone_at is not null, $3 and {Hidden("c.entry_id", SnapshotCalendar, "<> 'all'")}, c.kind,
                   c.google->>'kind', c.google->>'scope', coalesce(jsonb_exists(c.google, 'undoing'), false), {AccountOf("c.entry_id")},
                   (select n.zone from entry n where n.id = c.entry_id and n.user_id = $1)
            from entry_change c where c.user_id = $1 and c.id = any($2)
            """, r => (Id: r.GetInt64(0), Item: ReadChange(r)), c.UserId, ids, ai);
        var lineRows = runIds.Length == 0 ? null : details.Add($"""
            select p.run_id, p.id, p.entry_id, p.action, p.before_json::text, p.after_json::text, p.reason, p.undone, $3 and {Hidden("p.entry_id", "null", "<> 'all'")}, p.total, p.standing, {AccountOf("p.entry_id")}
            from (select *, row_number() over (partition by run_id order by id) as n, count(*) over (partition by run_id) as total, count(*) filter (where not undone) over (partition by run_id) as standing
                  from plan_change where user_id = $1 and run_id = any($2)) p
            where p.n <= $4 order by p.id
            """, r => (Run: r.GetGuid(0), Line: ReadPlanLine(r), Total: (int)r.GetInt64(9), Standing: (int)r.GetInt64(10)), c.UserId, runIds, ai, c.In.Run is null ? c.In.RunLines : 200);
        var runRows = runIds.Length == 0 ? null : details.Add("select id, by, created_at, undone_at is not null from plan_run where user_id = $1 and id = any($2)",
            r => (Id: r.GetGuid(0), By: r.GetString(1), At: r.Time(2), Undone: r.GetBoolean(3)), c.UserId, runIds);
        var importIds = page.Where(h => h.Kind == "i").Select(h => Guid.Parse(h.Key)).ToArray();
        var importRows = importIds.Length == 0 ? null : details.Add("""
            select r.id, r.at, r.calendar_name, r.undone_at is not null, r.kept, r.done, r.processed, r.total, r.undo_started is not null, count(c.id) filter (where c.before is null or (c.before->>'deleted')::boolean), count(c.id) filter (where not (c.before->>'deleted')::boolean)
            from import_run r left join import_change c on c.run_id = r.id and c.user_id = r.user_id where r.user_id = $1 and r.id = any($2) group by r.id
            """, r => (Id: r.GetGuid(0), Item: new ChangeItem(r.Time(1), "person", null, null, r.GetBoolean(3), false, [])
        {
            Import = new ImportLine(r.GetGuid(0), (int)r.GetInt64(9), (int)r.GetInt64(10), r.GetString(2), r.GetBoolean(3), r.GetInt32(4)) { Done = r.GetBoolean(5), Processed = r.GetInt32(6), Total = r.GetInt32(7), UndoStarted = r.GetBoolean(8) },
        }), c.UserId, importIds);
        if (page.Count > 0) await details.RunAsync(c.Ct);
        var imports = importRows?.Items.ToDictionary(x => x.Id, x => x.Item) ?? [];

        var changes = rows?.Items.ToDictionary(x => x.Id, x => x.Item) ?? [];
        var lines = lineRows?.Items.ToLookup(x => x.Run);
        var runs = runRows?.Items.ToDictionary(x => x.Id, x => new ChangeItem(x.At, x.By, null, x.Id, x.Undone, false, [.. lines![x.Id].Select(l => l.Line)])
        {
            Total = lines![x.Id].FirstOrDefault().Total, Standing = lines[x.Id].FirstOrDefault().Standing,
        }) ?? [];

        var items = new List<ChangeItem>(page.Count);
        foreach (var h in page)
            if (h.Kind == "c" ? changes.TryGetValue(long.Parse(h.Key, CultureInfo.InvariantCulture), out var item) : h.Kind == "i" ? imports.TryGetValue(Guid.Parse(h.Key), out item) : runs.TryGetValue(Guid.Parse(h.Key), out item)) items.Add(item);
        return new ChangesView(items, next, inBin);
    }

    private static ChangeItem ReadChange(NpgsqlDataReader r)
    {
        var before = r.IsDBNull(6) ? null : JsonNode.Parse(r.GetString(6))!.AsObject();
        var after = r.IsDBNull(7) ? null : JsonNode.Parse(r.GetString(7))!.AsObject();
        var action = r.GetString(4);
        var hidden = r.GetBoolean(9);
        if (r.GetString(10) == EntryJournal.Birthday) return new ChangeItem(r.Time(1), r.GetString(2), r.TextOrNull(3), null, false, false, [BirthdayLine(r.GetInt64(0), r.GetGuid(5), action, before, after, r.GetBoolean(8))]);
        var shown = action == EntryJournal.Delete ? before ?? after! : after ?? before!;
        var old = action == EntryJournal.Change ? before : null;
        var movedCalendar = old is not null && (string?)old["calendarId"] is { } was && (string?)after!["calendarId"] is { } now_ && was != now_;
        var changed = old is null ? [] : new[] { "title", "start", "end", "allDay", "location", "notes", "color", "recur", "reminders", "exdates", "busy", "kind", "state" }.Where(k => !JsonNode.DeepEquals(old[k], after![k])).Concat(movedCalendar ? ["calendarId"] : []).ToArray();
        static DateTimeOffset? At(JsonObject? o, string key) => o is null ? null : DateTimeOffset.Parse((string)o[key]!, CultureInfo.InvariantCulture);
        // only what really changed is named: a rule written another way that means the same dates is the same rule
        if (old is not null && changed.Contains("recur") && (string?)old["recur"] is { } ruleWas && (string?)after!["recur"] is { } ruleNow
            && Recurrence.SameDates(ruleWas, At(old, "start")!.Value, ruleNow, At(after, "start")!.Value, r.TextOrNull(15) ?? "UTC"))
            changed = [.. changed.Where(k => k != "recur")];
        var moved = changed.Contains("start") || changed.Contains("end");
        var line = new ChangeLine(r.GetInt64(0), false, r.GetGuid(5), action, hidden ? null : (string?)shown["title"], At(shown, "start"), At(shown, "end"), (bool)shown["allDay"]!,
            moved ? At(old, "start") : null, moved ? At(old, "end") : null, !hidden && changed.Contains("title") ? (string?)old!["title"] : null, null, r.GetBoolean(8), changed)
        {
            Scope = r.TextOrNull(12), Final = r.TextOrNull(11) == "undo", Undoing = r.GetBoolean(13), Step = SeriesUndo.Is(r.TextOrNull(11)), Account = r.TextOrNull(14),
        };
        return new ChangeItem(r.Time(1), r.GetString(2), r.TextOrNull(3), null, false, false, [line]);
    }

    private static ChangeLine BirthdayLine(long id, Guid birthday, string action, JsonObject? before, JsonObject? after, bool undone)
    {
        static string Date(JsonObject o) => (o["year"] is { } y ? ((int)y).ToString("0000", CultureInfo.InvariantCulture) : "-") + "-" + ((int)o["month"]!).ToString("00", CultureInfo.InvariantCulture) + "-" + ((int)o["day"]!).ToString("00", CultureInfo.InvariantCulture);
        var shown = after ?? before!;
        var old = action == EntryJournal.Change ? before : null;
        var renamed = old is not null && (string?)old["name"] != (string?)shown["name"];
        var redated = old is not null && Date(old) != Date(shown);
        return new ChangeLine(id, false, birthday, action, (string?)shown["name"], null, null, true, null, null, renamed ? (string?)old!["name"] : null, null, undone, [])
        {
            Birthday = Date(shown), OldBirthday = redated ? Date(old!) : null,
        };
    }

    private static ChangeLine ReadPlanLine(NpgsqlDataReader r)
    {
        JsonElement? Json(int i) => r.IsDBNull(i) ? null : JsonDocument.Parse(r.GetString(i)).RootElement.Clone();
        var before = Json(4);
        var after = Json(5);
        var action = r.GetString(3);
        var hidden = r.GetBoolean(8);
        var shown = after ?? before;
        static string? Text(JsonElement? j, string name) => j is { } o && o.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        static DateTimeOffset? At(JsonElement? j, string name) => j is { } o && o.TryGetProperty(name, out var p) && p.TryGetDateTimeOffset(out var d) ? d : null;
        var moved = action == "move";
        return new ChangeLine(r.GetInt64(1), true, r.GetGuid(2), action, hidden ? null : Text(shown, "title"), At(shown, "start"), At(shown, "end"), false,
            moved ? At(before, "start") : null, moved ? At(before, "end") : null, !hidden && action == "rename" ? Text(before, "title") : null, r.GetString(6), r.GetBoolean(7), []) { Account = r.TextOrNull(11) };
    }
}

/// <summary>One change to take back: its id from <c>read_changes</c>, and <c>planner</c> true when it is a change of a run of the planner.</summary>
public sealed record UndoChangeInput(long Id, bool? Planner = null)
{
    /// <summary>What the person chose for the guests of an entry with guests, asked by the page; never part of a tool's input.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? Notify { get; init; }
}

/// <summary>
/// Takes one change back: the entry is as it was before it. Only while the entry is still as the change left it (else <c>calendar.changed_since</c>, nothing is touched), and once (<c>calendar.already_undone</c>). Taking back is a change itself and is listed.
/// A tool takes back only the AI's own changes, in the AI's calendar or one the person freed, and only while nobody changed the entry since; the person takes back every one on the Changes page. An entry with guests asks what they are told.
/// </summary>
[Tool]
public sealed class UndoChange(PlanStore plans, Calendar.Fixed.FixedService dates, TimeProvider clock, Calendar.TodoLine.TodoTicks ticks) : Service<UndoChangeInput, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { GoesOut = false };

    private static readonly Error ChangedSince = Error.Conflict("calendar.changed_since", "The entry was changed since, so nothing was undone.");
    private static readonly Error Already = Error.Conflict("calendar.already_undone", "This change was taken back already.");
    private static readonly Error OnlyAi = Error.Conflict("calendar.only_ai_calendar", "You can only take back your own changes, in the calendar for the AI or one the person freed. The person takes back the others on the Changes page of this app.");

    protected override async ValueTask<Result<None>> Run(Call<UndoChangeInput> c)
    {
        await c.Tx.ExecAsync("select pg_advisory_xact_lock(hashtextextended($1::text, 7))", c.Ct, c.UserId.ToString());          // the lock of the planner's runs
        var error = c.In.Planner == true ? await PlannerAsync(c) : await JournalAsync(c);
        if (error is not null) return error;
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        return new None();
    }

    private async ValueTask<Error?> JournalAsync(Call<UndoChangeInput> c)
    {
        var rows = await c.Tx.QueryAsync("select entry_id, before_json::text, after_json::text, undone_at is not null, kind, who, google->>'kind', google->>'other', google->>'main' from entry_change where user_id = $1 and id = $2 for update",
            r => (Entry: r.GetGuid(0), Before: r.TextOrNull(1), After: r.TextOrNull(2), Undone: r.GetBoolean(3), Kind: r.GetString(4), Who: r.GetString(5), Google: r.TextOrNull(6), Other: r.TextOrNull(7), Main: r.TextOrNull(8)), c.Ct, c.UserId, c.In.Id);
        if (rows.Count == 0) return Error.NotFound();
        var row = rows[0];
        if (!WriteGate.NotifyOk(c.In.Notify)) return Error.Invalid("validation_failed", "The choice for the guests is \"all\" or \"none\".");
        if (row.Kind == EntryJournal.Birthday) return await BirthdayAsync(c, row.Entry, row.Before, row.After, row.Undone);
        if (row.Google == "undo") return Already;
        if (SeriesUndo.Is(row.Google)) return c.Caller.SeesAsAi() ? OnlyAi : await SeriesUndo.RunAsync(c.Tx, Writers.By(c), c.In.Id, c.In.Notify, c.Ct);
        // "this and all following" of the app's calendars is two rows and one step: both are taken back together
        if (row.Google == "split-part" && long.TryParse(row.Main, out var main)) return c.Caller.SeesAsAi() ? OnlyAi : await SplitAsync(c, main);
        if (row.Google == "split-own") return c.Caller.SeesAsAi() ? OnlyAi : await SplitAsync(c, c.In.Id);
        var after = JsonNode.Parse(row.After!)!.AsObject();
        var current = await EntryWrites.LockedAsync(c.Tx, c.UserId, row.Entry, c.Ct);
        if (c.Caller.SeesAsAi())
        {
            var calendar = current?.CalendarId ?? (Guid.TryParse((string?)after["calendarId"], out var was) ? was : null);
            // the AI takes back only what it did itself, where the person allows it (its own calendar always), and never of an entry with guests
            if (row.Who != Author.Ai) return OnlyAi;
            if (await AiFreed.RefusalAsync(c, calendar) is { } closed) return closed;
            if (current is { Guests: > 0 }) return WriteGate.HasGuests;
        }
        if (row.Undone) return Already;
        // an entry the bin removed is as a delete left it
        if (current is null ? !((bool?)after["deleted"] ?? false) : !EntryJournal.Same(EntryJournal.Snapshot(current), after)) return ChangedSince;
        if (c.Caller.SeesAsAi() && current is not null)
        {
            if (!await EntryJournal.SameCalendarAsync(c.Tx, c.UserId, current.CalendarId, after, c.Ct)) return ChangedSince;
            // taking back deletes (the entry, a date, a repeat) only what the AI made itself
            if (Removes(current, row.Before is null ? null : JsonNode.Parse(row.Before)!.AsObject()) && !await AiOwn.MadeAsync(c.Tx, c.UserId, row.Entry, c.Ct))
                return Error.Conflict("calendar.not_your_change", "Taking this back would delete something you did not make, so nothing was undone. The delete tools ask the person.");
        }
        var by = Writers.By(c);
        var before = row.Before is null ? null : JsonNode.Parse(row.Before)!.AsObject();
        // only a change that moved the entry between calendars moves it back, and only when it is still where that change put it
        if (before is not null && (string?)before["calendarId"] == (string?)after["calendarId"]) before.Remove("calendarId");
        else if (before?["calendarId"] is not null)
        {
            if (current is not null && current.CalendarId?.ToString("D") != (string?)after["calendarId"]) return ChangedSince;
            if (c.Caller.SeesAsAi()) return OnlyAi;          // the other calendar is not the AI's
        }
        if (current is { Readonly: true } && !current.Editable) return WriteGate.ReadOnly;
        if (current is { Guests: > 0 } && c.In.Notify is null && Heard(current, before)) return WriteGate.AskGuests;
        var told = current is { Guests: > 0 } ? c.In.Notify ?? "none" : null;
        if (row.Before is null) return await EntryWrites.DeleteAsync(c.Tx, by, row.Entry, clock.GetUtcNow(), c.Ct, c.In.Id, told) ? null : ChangedSince;
        // a tick taken back (or made again) counts in To-Do too
        if (current is { DeletedAt: null } && (string?)before!["state"] is { } state && state != current.State && await ticks.BlockAsync(c.UserId, row.Entry, state, c.Ct) is { } todo) return todo;
        return await EntryWrites.PutAsync(c.Tx, by, row.Entry, before!, clock.GetUtcNow(), c.Ct, undoes: c.In.Id, notify: told) is null ? Error.Conflict("entry.not_restorable", "This entry cannot be put back.") : null;
    }

    /// <summary>Whether putting <paramref name="before"/> back takes something away: the entry itself, a date of it, or its repeat.</summary>
    private static bool Removes(EntryRow current, JsonObject? before)
    {
        if (before is null) return current.DeletedAt is null;
        if (current.DeletedAt is null && ((bool?)before["deleted"] ?? false)) return true;
        var had = (current.Exdates ?? []).Select(d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToHashSet();
        if (before["exdates"] is JsonArray out_ && out_.Any(d => !had.Contains((string)d!))) return true;
        return current.Recur is not null && (string?)before["recur"] != current.Recur;
    }

    /// <summary>Whether taking back would be heard of by guests: the entry goes or comes back, or its title, time or place change.</summary>
    private static bool Heard(EntryRow current, JsonObject? before)
    {
        if (before is null) return true;
        var now = EntryJournal.Snapshot(current);
        // a value that was empty before is empty again: that is heard of too (the key is there, its value is null)
        return new[] { "title", "start", "end", "allDay", "location", "recur", "exdates", "deleted" }.Any(k => before.ContainsKey(k) && !JsonNode.DeepEquals(before[k], now[k]));
    }

    /// <summary>"This and all following" of the app's calendars taken back: the old series is whole again and the new one goes, only while both are as the step left them.</summary>
    private async ValueTask<Error?> SplitAsync(Call<UndoChangeInput> c, long mainId)
    {
        var rows = await c.Tx.QueryAsync("select id, entry_id, before_json::text, after_json::text, undone_at is not null from entry_change where user_id = $1 and (id = $2 or google->>'main' = $2::text) order by id for update",
            r => (Id: r.GetInt64(0), Entry: r.GetGuid(1), Before: r.TextOrNull(2), After: r.TextOrNull(3), Undone: r.GetBoolean(4)), c.Ct, c.UserId, mainId);
        if (rows.Count != 2 || rows[0].Id != mainId) return Error.NotFound();
        var (cut, added) = (rows[0], rows[1]);
        if (cut.Undone) return Already;
        var old = await EntryWrites.LockedAsync(c.Tx, c.UserId, cut.Entry, c.Ct);
        var next = await EntryWrites.LockedAsync(c.Tx, c.UserId, added.Entry, c.Ct);
        if (old is null || !EntryJournal.Same(EntryJournal.Snapshot(old), JsonNode.Parse(cut.After!)!.AsObject())) return ChangedSince;
        var gone = added.Undone || next is null || next.DeletedAt is not null;
        if (!gone && !EntryJournal.Same(EntryJournal.Snapshot(next!), JsonNode.Parse(added.After!)!.AsObject())) return ChangedSince;
        var by = Writers.By(c);
        var before = JsonNode.Parse(cut.Before!)!.AsObject();
        before.Remove("calendarId");
        if (await EntryWrites.PutAsync(c.Tx, by, cut.Entry, before, clock.GetUtcNow(), c.Ct, undoes: cut.Id) is null) return ChangedSince;
        if (!gone && !await EntryWrites.DeleteAsync(c.Tx, by, added.Entry, clock.GetUtcNow(), c.Ct, added.Id)) return ChangedSince;
        return null;
    }

    /// <summary>A change of a birthday taken back: the same rules (only while it is still as the change left it, once), and the change of the take back is listed too. Never by a tool: a birthday is not in the AI's calendar.</summary>
    private async ValueTask<Error?> BirthdayAsync(Call<UndoChangeInput> c, Guid id, string? before, string? after, bool undone)
    {
        if (c.Caller.SeesAsAi()) return OnlyAi;
        if (undone) return Already;
        var current = await Birthdays.LockedAsync(c.Tx, c.UserId, id, c.Ct);
        if (current is null ? after is not null : after is null || !JsonNode.DeepEquals(EntryJournal.Snapshot(current), JsonNode.Parse(after))) return ChangedSince;
        var by = Writers.By(c);
        var old = before is null ? null : JsonNode.Parse(before)!.AsObject();
        var back = old is null ? null : new Calendar.Fixed.BirthdayRow(id, (string)old["name"]!, (int)old["month"]!, (int)old["day"]!, (int?)old["year"]);
        if (back is null) await Birthdays.DeleteAsync(c.Tx, c.UserId, id, c.Ct);
        else if (current is null) await Birthdays.InsertAsync(c.Tx, c.UserId, back, c.Ct);
        else await Birthdays.UpdateAsync(c.Tx, c.UserId, back, c.Ct);
        await EntryJournal.WriteBirthdayAsync(c.Tx, by, back is null ? EntryJournal.Delete : current is null ? EntryJournal.Restore : EntryJournal.Change, id, current, back, c.Ct, c.In.Id);
        await dates.RebuildBirthdaysAsync(c.Tx, c.UserId, c.Ct);
        return null;
    }

    private static async ValueTask<Error?> PlannerAsync(Call<UndoChangeInput> c)
    {
        var rows = await c.Tx.QueryAsync("select id, entry_id, action, before_json::text, after_json::text, undone, run_id from plan_change where user_id = $1 and id = $2 for update",
            r => (Change: PlanStore.PlanUndo.Read(r), Undone: r.GetBoolean(5), Run: r.GetGuid(6)), c.Ct, c.UserId, c.In.Id);
        if (rows.Count == 0) return Error.NotFound();
        var row = rows[0];
        if (c.Caller.SeesAsAi() && !await InAiCalendarAsync(c, (await EntryWrites.FirstAsync(c.Tx, c.UserId, row.Change.Entry, c.Ct))?.CalendarId)) return OnlyAi;
        if (row.Undone) return Already;
        if (!await PlanStore.TakeBackAsync(c.Tx, Writers.By(c), row.Change, c.Ct)) return ChangedSince;
        // nothing of the run is left standing: the run is taken back
        await c.Tx.ExecAsync("update plan_run set undone_at = now() where user_id = $1 and id = $2 and undone_at is null and not exists (select 1 from plan_change where run_id = $2 and not undone)", c.Ct, c.UserId, row.Run);
        return null;
    }

    private static async ValueTask<bool> InAiCalendarAsync(Call<UndoChangeInput> c, Guid? calendar) =>
        calendar is { } id && (await c.Tx.QueryAsync("select id from google_calendar where user_id = $1 and id = $2 and is_ai", r => r.GetGuid(0), c.Ct, c.UserId, id)).Count > 0;
}

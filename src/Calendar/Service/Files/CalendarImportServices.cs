using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Files;
using Calendar.Google;
using Calendar.Plans;

namespace Calendar.Services;

/// <summary>What an entry of a file is beside what is there: new, there already, newer than the one an import made, changed here since and therefore left alone, or deleted here (it comes back).</summary>
public enum ImportClass { New, Same, Update, Kept, Back }

/// <summary>A file read and waiting for "Einlesen": never the file itself, only what it asks for. In memory, at most <see cref="ImportDrafts.Life"/>, one per person.</summary>
public sealed class ImportDraft
{
    public required string Token { get; init; }
    public required Guid CalendarId { get; init; }
    public required string CalendarName { get; init; }
    public required ImportFile File { get; init; }
    public required string FileHash { get; init; }
    /// <summary>The person's own entries by the UID an export gives them.</summary>
    public required IReadOnlyDictionary<string, Guid> Own { get; init; }
    public DateTimeOffset Until { get; set; }

    // how far "Einlesen" got
    public int Next { get; set; }
    public int Created { get; set; }
    public int Updated { get; set; }
    public int Same { get; set; }
    public int Kept { get; set; }
    public int Removed { get; set; }
    public int Back { get; set; }

    /// <summary>The line of the journal this import writes into, once there is one.</summary>
    public Guid? RunId { get; set; }
    /// <summary>How many entries a batch takes at least; a series and its changed dates are never parted.</summary>
    public int Batch { get; set; } = ImportStep.Step;
}

/// <summary>
/// The files read and not yet imported (ARCHITECTURE.md 3.12): the parsed entries, in memory only, one per person, gone after 10 minutes, on "Einlesen", on "Abbrechen" and at a restart. The file itself is never kept.
/// </summary>
public sealed class ImportDrafts(TimeProvider clock) : IDisposable
{
    public static readonly TimeSpan Life = TimeSpan.FromMinutes(10);
    public const int Max = 4;
    private readonly ConcurrentDictionary<Guid, ImportDraft> _drafts = new();
    private ITimer? _timer;

    public void Put(Guid userId, ImportDraft draft)
    {
        draft.Until = clock.GetUtcNow() + Life;
        _drafts[userId] = draft;
        while (_drafts.Count > Max) _drafts.TryRemove(_drafts.MinBy(d => d.Value.Until).Key, out _);
        _timer ??= clock.CreateTimer(_ => Sweep(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    /// <summary>The draft, taken out: it is used once.</summary>
    public ImportDraft? Take(Guid userId, string token)
    {
        Sweep();
        return _drafts.TryGetValue(userId, out var d) && d.Token == token && _drafts.TryRemove(KeyValuePair.Create(userId, d)) ? d : null;
    }

    public void Drop(Guid userId) => _drafts.TryRemove(userId, out _);

    public bool Has(Guid userId) { Sweep(); return _drafts.ContainsKey(userId); }

    private void Sweep()
    {
        foreach (var (user, d) in _drafts) if (d.Until <= clock.GetUtcNow()) _drafts.TryRemove(KeyValuePair.Create(user, d));
    }

    public void Dispose() => _timer?.Dispose();
}

/// <summary>What the import table says of an entry that came from a file.</summary>
internal sealed record Imported(Guid EntryId, string Uid, string Rid, int Sequence, DateTimeOffset? Modified, JsonObject File, JsonObject After);

/// <summary>Sorting the entries of a file into new, there already, to update and left alone; reads only.</summary>
internal static class ImportMatch
{
    public sealed record Found(ImportClass Class, Imported? Imported = null, EntryRow? Current = null);

    /// <summary>
    /// For a caller that writes: the rows are held until its transaction ends and are read as they are then. So an edit the person makes meanwhile is either seen here (and left alone) or comes after the write and wins.
    /// </summary>
    private static string Hold(bool hold) => hold ? " for update of e" : "";

    /// <summary>
    /// The rule both directions keep: a living series never shows a date that lives as a changed entry of its own too. A date missing from the series' removed ones is removed (queued like every write of an import), and what the import
    /// says the entry was moves along when it was unchanged until then.
    /// </summary>
    public static async ValueTask ReconcileAsync(SqlTx tx, Guid userId, string[] uids, CancellationToken ct)
    {
        var pairs = await tx.QueryAsync("""
            select m.entry_id, array_agg(o.rid) from import_entry m
            join entry s on s.id = m.entry_id and s.user_id = m.user_id and s.deleted_at is null and s.recur is not null
            join import_entry o on o.user_id = m.user_id and o.uid = m.uid and o.rid <> ''
            join entry d on d.id = o.entry_id and d.user_id = o.user_id and d.deleted_at is null
            where m.user_id = $1 and m.rid = '' and m.uid = any($2) group by m.entry_id
            """, r => (Master: r.GetGuid(0), Dates: r.GetFieldValue<string[]>(1)), ct, userId, uids);
        foreach (var (master, dates) in pairs)
        {
            var row = await EntryWrites.LockedAsync(tx, userId, master, ct);
            if (row is null) continue;
            var have = (row.Exdates ?? []).ToHashSet();
            var missing = dates.Select(d => DateOnly.ParseExact(d, "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture)).Where(d => !have.Contains(d)).ToList();
            if (missing.Count == 0) continue;
            var old = ImportValues.State(row).ToJsonString();
            var values = ImportValues.Of(row);
            values["exdates"] = new JsonArray(have.Concat(missing).Order().Select(d => (JsonNode)d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).ToArray());
            var now = ImportValues.State((await EntryWrites.ImportSetAsync(tx, userId, master, values, ct))!).ToJsonString();
            await tx.ExecAsync("update import_entry set after = $4::jsonb where user_id = $1 and entry_id = $2 and after = $3::jsonb", ct, userId, master, old, now);
            await tx.ExecAsync("update import_change set after = $4::jsonb where user_id = $1 and entry_id = $2 and after = $3::jsonb", ct, userId, master, old, now);
        }
    }

    /// <summary>The line an earlier reading of the same file into the same calendar left unfinished ($1 owner, $2 calendar, $3 the file's hash): not one that is being or was taken back.</summary>
    public const string OpenRunSql = "select id from import_run where user_id = $1 and calendar_id = $2 and file_hash = $3 and undo_started is null and undone_at is null and not done order by at desc limit 1";

    private static bool Older(ImportItem item, Imported had) => item.Sequence < had.Sequence || item.Sequence == had.Sequence && item.Modified < had.Modified;

    /// <summary>
    /// The changed dates an earlier import made of these series that the file does not hold any more (the date is cancelled there, or it is as the series says again): the entries would stand beside what the file now says.
    /// Only those still as the import left them; a changed one stays. Nothing for a series that was left alone or whose file is older than what is here.
    /// </summary>
    public static async ValueTask<List<(string Uid, string Rid, EntryRow Row)>> GoneAsync(ISqlRead sql, Guid userId, IReadOnlyList<ImportItem> masters, IReadOnlyDictionary<(string Uid, string Rid), Found> found, ImportFile file, CancellationToken ct, bool hold = false)
    {
        var uids = masters.Where(m => m.Rid.Length == 0 && found[(m.Uid, "")] is { Class: not ImportClass.Kept, Imported: { } had } && !Older(m, had))
            .Select(m => m.Uid).ToHashSet();
        if (uids.Count == 0) return [];
        var still = file.Items.Where(i => i.Rid.Length > 0 && uids.Contains(i.Uid)).Select(i => (i.Uid, i.Rid)).ToHashSet();
        var had = (await sql.QueryAsync("select entry_id, uid, rid, after::text from import_entry where user_id = $1 and uid = any($2) and rid <> ''",
            r => (Id: r.GetGuid(0), Uid: r.GetString(1), Rid: r.GetString(2), After: r.GetString(3)), ct, userId, uids.ToArray())).Where(x => !still.Contains((x.Uid, x.Rid))).ToDictionary(x => x.Id);
        if (had.Count == 0) return [];
        var rows = await sql.QueryAsync($"select {EntryStore.Cols} from entry e where e.user_id = $1 and e.id = any($2) and e.deleted_at is null and not e.readonly" + Hold(hold), EntryStore.Read, ct, userId, had.Keys.ToArray());
        return rows.Where(r => JsonNode.DeepEquals(ImportValues.State(r), JsonNode.Parse(had[r.Id].After))).Select(r => (had[r.Id].Uid, had[r.Id].Rid, r)).ToList();
    }

    public static async ValueTask<Dictionary<(string Uid, string Rid), Found>> ClassifyAsync(ISqlRead sql, Guid userId, IReadOnlyList<ImportItem> items, ImportFile all, IReadOnlyDictionary<string, Guid> own, CancellationToken ct, bool hold = false)
    {
        var series = all.Items.Where(i => i.Rid.Length == 0).ToDictionary(i => i.Uid);
        var imported = (await sql.QueryAsync("select entry_id, uid, rid, sequence, modified, file::text, after::text from import_entry where user_id = $1 and uid = any($2)",
            r => new Imported(r.GetGuid(0), r.GetString(1), r.GetString(2), r.GetInt32(3), r.IsDBNull(4) ? null : r.Time(4), JsonNode.Parse(r.GetString(5))!.AsObject(), JsonNode.Parse(r.GetString(6))!.AsObject()),
            ct, userId, items.Select(i => i.Uid).Distinct().ToArray())).GroupBy(i => (i.Uid, i.Rid)).ToDictionary(g => g.Key, g => g.First());
        var ids = imported.Values.Select(i => i.EntryId).Concat(items.Where(i => i.Rid.Length == 0 && own.ContainsKey(i.Uid)).Select(i => own[i.Uid])).Distinct().ToArray();
        var rows = (await sql.QueryAsync($"select {EntryStore.Cols} from entry e where e.user_id = $1 and e.id = any($2)" + Hold(hold), EntryStore.Read, ct, userId, ids)).ToDictionary(r => r.Id);
        var found = new Dictionary<(string, string), Found>(items.Count);
        foreach (var item in items)
        {
            var key = (item.Uid, item.Rid);
            var file = ImportValues.Of(item);
            if (imported.TryGetValue(key, out var had) && rows.TryGetValue(had.EntryId, out var row))
            {
                // deleted by the person (also with its calendar) or by a take back: it counts as not there. An import that removed it itself (a date the file dropped) left no values: that one follows the file's age
                if (row.DeletedAt is not null && had.File.Count > 0) { found[key] = new(ImportClass.Back, had, row); continue; }
                // a changed date of an older series is as old as its series
                var older = Older(item, had) || item.Rid.Length > 0 && series.TryGetValue(item.Uid, out var master) && imported.TryGetValue((item.Uid, ""), out var seen) && Older(master, seen);
                found[key] = JsonNode.DeepEquals(file, had.File) || older ? new(ImportClass.Same, had, row)
                    : JsonNode.DeepEquals(ImportValues.State(row), had.After) && !row.Readonly ? new(ImportClass.Update, had, row) : new(ImportClass.Kept, had, row);
            }
            // the person's own entry that stands in a file they exported: there already, or changed since
            else if (item.Rid.Length == 0 && own.TryGetValue(item.Uid, out var id) && rows.TryGetValue(id, out var mine))
                found[key] = new(mine.DeletedAt is not null ? ImportClass.Back : JsonNode.DeepEquals(file, ImportValues.Of(mine)) ? ImportClass.Same : ImportClass.Kept, null, mine);
            else found[key] = new(ImportClass.New);
        }
        return found;
    }
}

/// <summary>A file the person chose and the calendar of the app it shall go into. <c>Untitled</c> is the title of an entry without one.</summary>
public sealed record PreviewImportInput(Guid CalendarId, byte[] File, string Untitled);

/// <summary>What "Einlesen" would do: nothing is written yet.</summary>
public sealed record ImportPreview(string Token, string Calendar, int Entries, int Series, DateTimeOffset? From, DateTimeOffset? To, int New, int Same, int Update, int Kept, int Removed, int Back, int Shortened, int RemindersDropped,
    IReadOnlyList<ImportRejected> Rejected, string Zone);

/// <summary>
/// Step one of reading a calendar file: reads it (base's reader, its limits) and says what it holds. Only a calendar the app made takes it, never one read from Google. Nothing is written; the parsed entries wait in memory
/// (<see cref="ImportDrafts"/>) for <see cref="ImportStep"/>.
/// </summary>
[NoTool("reads a file the person chose; the person does it on the page")]
public sealed class PreviewImport(ImportDrafts drafts) : Service<PreviewImportInput, ImportPreview>
{
    public static readonly Error TooLarge = Error.Invalid("calendar.import_too_large", "The file is larger than 10 MB.");
    public static readonly Error NotCalendar = Error.Invalid("calendar.import_not_calendar", "This is not a calendar file (.ics).");
    public static readonly Error TooMany = Error.Invalid("calendar.import_too_many", "The file holds more than 5000 entries.");
    public static readonly Error Empty = Error.Invalid("calendar.import_empty", "The file holds nothing that can be read in.");

    public override ServiceInfo Info => new(Op.Read, "entries.write");

    protected override async ValueTask<Result<ImportPreview>> Run(Call<PreviewImportInput> c)
    {
        drafts.Drop(c.UserId);
        var target = await c.Sql.QueryAsync("select summary from google_calendar where user_id = $1 and id = $2 and is_own and hidden_at is null", r => r.GetString(0), c.Ct, c.UserId, c.In.CalendarId);
        if (target.Count == 0) return Error.NotFound();
        var zone = (await c.Sql.QueryAsync(PlanSettingsStore.GetSql, PlanSettingsStore.Read, c.Ct, c.UserId)).FirstOrDefault()?.Zone ?? PlanSettingsStore.Defaults.Zone;
        var file = IcsImport.Read(c.In.File, GoogleWriter.Zone(zone), c.In.Untitled);
        if (file.Refused is { } why) return why switch { "too_large" => TooLarge, "not_calendar" => NotCalendar, _ => TooMany };
        if (file.Items.Count == 0 && file.Rejected.Count == 0) return Empty;
        var own = file.Items.Any(i => i.Uid.EndsWith("@calendar", StringComparison.Ordinal))
            ? (await c.Sql.QueryAsync("select id from entry where user_id = $1 and origin <> 'fixed'", r => r.GetGuid(0), c.Ct, c.UserId)).ToDictionary(IcsExport.UidOf)
            : [];
        var found = await ImportMatch.ClassifyAsync(c.Sql, c.UserId, file.Items, file, own, c.Ct);
        int Count(ImportClass k) => file.Items.Count(i => found[(i.Uid, i.Rid)].Class == k);
        var gone = await ImportMatch.GoneAsync(c.Sql, c.UserId, file.Items.Where(i => i.Rid.Length == 0).ToList(), found, file, c.Ct);
        var draft = new ImportDraft
        {
            Token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)), CalendarId = c.In.CalendarId, CalendarName = target[0], File = file, FileHash = Convert.ToHexStringLower(SHA256.HashData(c.In.File)), Own = own,
        };
        // the line it would go on writing into: taken back from now on, a step of this draft writes nothing (pressing "Einlesen" settles it again)
        draft.RunId = (await c.Sql.QueryAsync(ImportMatch.OpenRunSql, r => (Guid?)r.GetGuid(0), c.Ct, c.UserId, c.In.CalendarId, draft.FileHash)).FirstOrDefault();
        drafts.Put(c.UserId, draft);
        return new ImportPreview(draft.Token, target[0], file.Items.Count, file.Series, file.Items.Count == 0 ? null : file.Items.Min(i => i.E.Start), file.Items.Count == 0 ? null : file.Items.Max(i => i.E.Start),
            Count(ImportClass.New), Count(ImportClass.Same), Count(ImportClass.Update), Count(ImportClass.Kept), gone.Count, Count(ImportClass.Back), file.Shortened, file.RemindersDropped, file.Rejected, zone);
    }
}

/// <summary><c>Stopped</c>: the line of the journal was taken back meanwhile, so the import ended before the end of the file.</summary>
public sealed record ImportProgress(int Remaining, int Created, int Updated, int Same, int Kept, int Removed, int Back, bool Stopped = false);

/// <summary>
/// "Einlesen": writes the next <see cref="Step"/> entries of a draft (more when a series and its changed dates would be parted) in one transaction (through <see cref="EntryWrites"/>); <see cref="ImportRunner"/> calls it until
/// nothing remains. A stop in the middle leaves what was written; reading the same file again goes on (what is there is not made twice) and counts into the same line of the journal. Once that line is being taken back, nothing
/// more is written. One order of locks with <see cref="UndoImport"/>: the person's advisory lock, then the run's row.
/// </summary>
[NoTool("writes a file's entries after the person saw what it holds")]
public sealed class ImportStep(TimeProvider clock) : Service<ImportDraft, ImportProgress>
{
    public const int Step = 250;

    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override async ValueTask<Result<ImportProgress>> Run(Call<ImportDraft> c)
    {
        var d = c.In;
        var me = c.UserId;
        await c.Tx.ExecAsync("select pg_advisory_xact_lock(hashtextextended($1::text, 7))", c.Ct, me.ToString());          // one writer of the person's entries at a time, like the planner
        var target = await c.Tx.QueryAsync("select summary from google_calendar where user_id = $1 and id = $2 and is_own and hidden_at is null", r => r.GetString(0), c.Ct, me, d.CalendarId);
        if (target.Count == 0) return Error.NotFound();
        // the line this import goes on writing into: that of an earlier reading of the same file that did not finish
        d.RunId ??= (await c.Tx.QueryAsync(ImportMatch.OpenRunSql, r => (Guid?)r.GetGuid(0), c.Ct, me, d.CalendarId, d.FileHash)).FirstOrDefault();
        if (d.RunId is { } mine && (await c.Tx.QueryAsync("select undo_started is not null or undone_at is not null from import_run where user_id = $1 and id = $2 for update", r => r.GetBoolean(0), c.Ct, me, mine)).FirstOrDefault())
        {
            d.Next = d.File.Items.Count;          // it is being taken back: the import ends here
            return new ImportProgress(0, d.Created, d.Updated, d.Same, d.Kept, d.Removed, d.Back, Stopped: true);
        }
        var all = d.File.Items;
        var take = Math.Min(Math.Max(1, d.Batch), all.Count - d.Next);
        while (take > 0 && d.Next + take < all.Count && all[d.Next + take].Uid == all[d.Next + take - 1].Uid) take++;
        var items = all.Skip(d.Next).Take(take).ToList();
        var found = await ImportMatch.ClassifyAsync(c.Tx, me, items, d.File, d.Own, c.Ct, hold: true);
        // a new changed date of a series that was left alone would stand beside the date the series still shows
        var masters = items.Any(i => i.Rid.Length > 0) ? await ImportMatch.ClassifyAsync(c.Tx, me, d.File.Items.Where(i => i.Rid.Length == 0 && items.Any(x => x.Rid.Length > 0 && x.Uid == i.Uid)).ToList(), d.File, d.Own, c.Ct, hold: true) : [];

        Guid? made = null;          // kept on the draft only once this transaction stands
        async ValueTask<Guid> RunIdAsync()
        {
            if ((d.RunId ?? made) is { } known) return known;
            var id = Ids.New();
            await c.Tx.ExecAsync("insert into import_run (id, user_id, calendar_id, calendar_name, file_hash, total) values ($1, $2, $3, $4, $5, $6)", c.Ct, id, me, d.CalendarId, target[0], d.FileHash, d.File.Items.Count);
            return (made = id).Value;
        }

        var by = Writers.By(c);
        var touched = items.Select(i => i.Uid).ToHashSet(StringComparer.Ordinal);          // whose dates to look at afterwards
        foreach (var (uid, gone, before) in await ImportMatch.GoneAsync(c.Tx, me, items.Where(i => i.Rid.Length == 0).ToList(), found, d.File, c.Ct, hold: true))
        {
            if (!await EntryWrites.ImportDeleteAsync(c.Tx, by, before.Id, clock.GetUtcNow(), c.Ct)) continue;
            var after = ImportValues.State((await EntryWrites.FirstAsync(c.Tx, me, before.Id, c.Ct))!).ToJsonString();
            await c.Tx.ExecAsync("update import_entry set after = $3::jsonb, file = '{}' where user_id = $1 and entry_id = $2", c.Ct, me, before.Id, after);
            await c.Tx.ExecAsync("insert into import_change (run_id, user_id, entry_id, before, after, uid, rid) values ($1, $2, $3, $4::jsonb, $5::jsonb, $6, $7)", c.Ct, await RunIdAsync(), me, before.Id, ImportValues.State(before).ToJsonString(), after, uid, gone);
            // the series is as new as this file from here on, so an older one brings the date not back
            var now = d.File.Items.First(i => i.Uid == uid && i.Rid.Length == 0);
            await c.Tx.ExecAsync("update import_entry set sequence = $3, modified = $4 where user_id = $1 and uid = $2 and rid = ''", c.Ct, me, uid, now.Sequence, now.Modified?.ToUniversalTime());
            d.Removed++;
        }
        foreach (var item in items)
        {
            var f = found[(item.Uid, item.Rid)];
            var kind = f.Class;
            if (kind == ImportClass.New && item.Rid.Length > 0 && masters.TryGetValue((item.Uid, ""), out var master) && master.Class == ImportClass.Kept) kind = ImportClass.Kept;
            var file = ImportValues.Of(item);
            switch (kind)
            {
                case ImportClass.Same: d.Same++; break;
                case ImportClass.Kept: d.Kept++; break;
                case ImportClass.New:
                {
                    var row = await EntryWrites.ImportCreateAsync(c.Tx, me, d.CalendarId, item, c.Ct);
                    var after = ImportValues.State(row).ToJsonString();
                    await c.Tx.ExecAsync("insert into import_entry (entry_id, user_id, uid, rid, rid_at, sequence, modified, file, after) values ($1, $2, $3, $4, $5, $6, $7, $8::jsonb, $9::jsonb)", c.Ct,
                        row.Id, me, item.Uid, item.Rid, item.RidAt, item.Sequence, item.Modified?.ToUniversalTime(), file.ToJsonString(), after);
                    await c.Tx.ExecAsync("insert into import_change (run_id, user_id, entry_id, after, uid, rid) values ($1, $2, $3, $4::jsonb, $5, $6)", c.Ct, await RunIdAsync(), me, row.Id, after, item.Uid, item.Rid);
                    d.Created++;
                    break;
                }
                case ImportClass.Back:
                {
                    var before = f.Current!;
                    var was = ImportValues.State(before);
                    // an entry of the person's own export can be one an import knows under another UID (a changed date exported without its series): what that import noted stays, and it decides whose date it is
                    var known = f.Imported is not null ? default : (await c.Tx.QueryAsync("select uid, rid, after::text from import_entry where user_id = $1 and entry_id = $2",
                        r => (Uid: r.GetString(0), Rid: r.GetString(1), After: r.GetString(2)), c.Ct, me, before.Id)).FirstOrDefault();
                    var (uid, rid) = known.Uid is null ? (item.Uid, item.Rid) : (known.Uid, known.Rid);
                    touched.Add(uid);
                    // as the import left it but for the deletion: the file's values. Changed by the person before they deleted it, or an entry of their own: as it was
                    var untouched = f.Imported is { } left && ImportValues.UnchangedButDeleted(was, left.After);
                    await EntryWrites.ImportReviveAsync(c.Tx, me, before.Id, d.CalendarId, c.Ct);
                    var row = untouched ? await EntryWrites.ImportSetAsync(c.Tx, me, before.Id, file, c.Ct) : await EntryWrites.FirstAsync(c.Tx, me, before.Id, c.Ct);
                    var after = ImportValues.State(row!).ToJsonString();
                    // what the import last wrote is not moved to what the person had: else the next newer file would take it for untouched and write over it
                    var noted = untouched ? after : f.Imported?.After.ToJsonString() ?? "{}";
                    // for the take back: an entry of the person's own has nothing an import wrote, and stays theirs afterwards too
                    was["mapping"] = f.Imported?.After.DeepClone() ?? (known.After is null ? new JsonObject() : JsonNode.Parse(known.After));
                    await c.Tx.ExecAsync("""
                        insert into import_entry (entry_id, user_id, uid, rid, rid_at, sequence, modified, file, after) values ($1, $2, $3, $4, $5, $6, $7, $8::jsonb, $9::jsonb)
                        on conflict (entry_id) do update set sequence = $6, modified = $7, file = $8::jsonb, after = $9::jsonb where $10
                        """, c.Ct, before.Id, me, item.Uid, item.Rid, item.RidAt, item.Sequence, item.Modified?.ToUniversalTime(), file.ToJsonString(), noted, known.Uid is null);
                    await c.Tx.ExecAsync("insert into import_change (run_id, user_id, entry_id, before, after, uid, rid) values ($1, $2, $3, $4::jsonb, $5::jsonb, $6, $7)", c.Ct, await RunIdAsync(), me, before.Id, was.ToJsonString(), after, uid, rid);
                    d.Back++;
                    break;
                }
                case ImportClass.Update:
                {
                    var before = f.Current!;
                    var was = ImportValues.State(before);
                    // a changed date an earlier import removed comes back (and says so, for the take back)
                    if (before.DeletedAt is not null) { await EntryWrites.ImportReviveAsync(c.Tx, me, before.Id, d.CalendarId, c.Ct); was["gone"] = true; }
                    if (await EntryWrites.ImportSetAsync(c.Tx, me, before.Id, file, c.Ct) is not { } row) { d.Kept++; break; }
                    var after = ImportValues.State(row).ToJsonString();
                    await c.Tx.ExecAsync("update import_entry set sequence = $3, modified = $4, file = $5::jsonb, after = $6::jsonb where user_id = $1 and entry_id = $2", c.Ct,
                        me, row.Id, item.Sequence, item.Modified?.ToUniversalTime(), file.ToJsonString(), after);
                    await c.Tx.ExecAsync("insert into import_change (run_id, user_id, entry_id, before, after, uid, rid) values ($1, $2, $3, $4::jsonb, $5::jsonb, $6, $7)", c.Ct,
                        await RunIdAsync(), me, row.Id, was.ToJsonString(), after, item.Uid, item.Rid);
                    d.Updated++;
                    break;
                }
            }
        }
        await ImportMatch.ReconcileAsync(c.Tx, me, [.. touched], c.Ct);
        d.Next += items.Count;
        var remaining = d.File.Items.Count - d.Next;
        if ((d.RunId ??= made) is { } line) await c.Tx.ExecAsync("update import_run set total = $3, processed = $4, done = $5 where user_id = $1 and id = $2", c.Ct, me, line, d.File.Items.Count, d.Next, remaining == 0);
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, me);
        return new ImportProgress(remaining, d.Created, d.Updated, d.Same, d.Kept, d.Removed, d.Back);
    }
}

/// <summary>The run to take back, and how many changes a batch takes at least.</summary>
public sealed record UndoImportInput(Guid Run, int Batch = ImportStep.Step);

public sealed record UndoImportProgress(int Remaining, int Kept, int Total);

/// <summary>
/// Takes a whole import back, <see cref="ImportStep.Step"/> entries at a time: what the import made and nobody changed since is removed (into the bin), what it updated and nobody changed since gets its values from before; the rest
/// stays and is counted.
/// </summary>
[NoTool("an import is the person's own act, taken back on the Changes page")]
public sealed class UndoImport(TimeProvider clock) : Service<UndoImportInput, UndoImportProgress>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override async ValueTask<Result<UndoImportProgress>> Run(Call<UndoImportInput> c)
    {
        var me = c.UserId;
        await c.Tx.ExecAsync("select pg_advisory_xact_lock(hashtextextended($1::text, 7))", c.Ct, me.ToString());
        var run = await c.Tx.QueryAsync("select undone_at is not null, kept, (select count(*) from import_change x where x.user_id = $1 and x.run_id = $2) from import_run where user_id = $1 and id = $2 for update",
            r => (Undone: r.GetBoolean(0), Kept: r.GetInt32(1), Total: (int)r.GetInt64(2)), c.Ct, me, c.In.Run);
        if (run.Count == 0) return Error.NotFound();
        if (run[0].Undone) return new UndoImportProgress(0, run[0].Kept, run[0].Total);
        await c.Tx.ExecAsync("update import_run set undo_started = coalesce(undo_started, $3) where user_id = $1 and id = $2", c.Ct, me, c.In.Run, clock.GetUtcNow().ToUniversalTime());
        // a batch never parts a series from its changed dates: everything of the series of the newest changes comes with them
        var changes = await c.Tx.QueryAsync("""
            select id, entry_id, before::text, after::text, uid, rid from import_change where user_id = $1 and run_id = $2 and not handled
              and uid in (select uid from import_change where user_id = $1 and run_id = $2 and not handled order by id desc limit $3)
            order by id desc
            """, r => (Id: r.GetInt64(0), Entry: r.GetGuid(1), Before: r.TextOrNull(2), After: r.GetString(3), Uid: r.GetString(4), Rid: r.GetString(5)), c.Ct, me, c.In.Run, Math.Max(1, c.In.Batch));
        var uids = changes.Select(x => x.Uid).Distinct().ToArray();
        // a series the person changed since stays, and so do its changed dates: never a hole in a series that stays
        var series = (await c.Tx.QueryAsync("""
            select m.uid, m.entry_id, m.after::text from import_entry m join entry s on s.id = m.entry_id and s.user_id = m.user_id and s.deleted_at is null and s.recur is not null
            where m.user_id = $1 and m.rid = '' and m.uid = any($2)
            """, r => (Uid: r.GetString(0), Entry: r.GetGuid(1), After: r.GetString(2)), c.Ct, me, uids)).ToList();
        var stays = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in series)
        {
            var left = changes.Where(x => x.Entry == s.Entry).Select(x => x.After).FirstOrDefault() ?? s.After;
            if (await EntryWrites.LockedAsync(c.Tx, me, s.Entry, c.Ct) is { } now && !JsonNode.DeepEquals(ImportValues.State(now), JsonNode.Parse(left))) stays.Add(s.Uid);
        }
        var kept = 0;
        var by = Writers.By(c);
        foreach (var change in changes)
        {
            if (change.Rid.Length > 0 && stays.Contains(change.Uid)) { kept++; continue; }
            var current = await EntryWrites.LockedAsync(c.Tx, me, change.Entry, c.Ct);
            var left = JsonNode.Parse(change.After)!.AsObject();
            if (current is null || current.DeletedAt is not null && !(bool)left["deleted"]!) continue;          // gone already
            if (!JsonNode.DeepEquals(ImportValues.State(current), left)) { kept++; continue; }
            if (change.Before is null)
            {
                if (!await EntryWrites.ImportDeleteAsync(c.Tx, by, change.Entry, clock.GetUtcNow(), c.Ct)) { kept++; continue; }
                // the entry stays known by its UID: reading the file again brings this one back, never a second one
                await c.Tx.ExecAsync("update import_entry set after = $3::jsonb where user_id = $1 and entry_id = $2", c.Ct, me, change.Entry,
                    ImportValues.State((await EntryWrites.FirstAsync(c.Tx, me, change.Entry, c.Ct))!).ToJsonString());
            }
            else
            {
                var before = JsonNode.Parse(change.Before)!.AsObject();
                if (current.DeletedAt is not null) await EntryWrites.ImportReviveAsync(c.Tx, me, change.Entry, current.CalendarId, c.Ct);
                if (await EntryWrites.ImportSetAsync(c.Tx, me, change.Entry, before, c.Ct) is not { } row) { kept++; continue; }
                // it was deleted before the run wrote it: deleted again
                if ((bool?)before["deleted"] == true)
                {
                    await EntryWrites.ImportDeleteAsync(c.Tx, by, change.Entry, clock.GetUtcNow(), c.Ct);
                    row = (await EntryWrites.FirstAsync(c.Tx, me, change.Entry, c.Ct))!;
                }
                await c.Tx.ExecAsync("update import_entry set file = $3::jsonb, after = $4::jsonb, sequence = 0, modified = null where user_id = $1 and entry_id = $2", c.Ct,
                    me, change.Entry, (bool?)before["gone"] == true ? "{}" : ImportValues.Of(row).ToJsonString(), before["mapping"]?.ToJsonString() ?? ImportValues.State(row).ToJsonString());
            }
        }
        await c.Tx.ExecAsync("update import_change set handled = true where user_id = $1 and id = any($2)", c.Ct, me, changes.Select(x => x.Id).ToArray());
        await ImportMatch.ReconcileAsync(c.Tx, me, uids, c.Ct);
        var remaining = (int)(await c.Tx.QueryAsync("select count(*) from import_change where user_id = $1 and run_id = $2 and not handled", r => r.GetInt64(0), c.Ct, me, c.In.Run))[0];
        await c.Tx.ExecAsync("update import_run set kept = kept + $3, undone_at = case when $4 then now() end where user_id = $1 and id = $2", c.Ct, me, c.In.Run, kept, remaining == 0);
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, me);
        return new UndoImportProgress(remaining, run[0].Kept + kept, run[0].Total);
    }
}

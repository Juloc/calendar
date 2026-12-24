using System.Globalization;
using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Calendar.Files;

namespace Calendar.Entries;

/// <summary>
/// What reading a calendar file writes (ARCHITECTURE.md 3.12). These writes leave no row in the journal of entries: the whole import is one line there, kept in <c>import_run</c> with what each entry was before and after
/// (<c>import_change</c>), and that is what takes it back. Their writes to Google wait behind every other write of the person (<c>outbox.bulk</c>).
/// </summary>
public static partial class EntryWrites
{
    public static async ValueTask<EntryRow> ImportCreateAsync(SqlTx tx, Guid userId, Guid calendarId, ImportItem item, CancellationToken ct)
    {
        var id = Ids.New();
        var e = item.E;
        await tx.ExecAsync("""
            insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, pinned, location, notes, recur, exdates, reminders)
            values ($1, $2, $3, 'hand', $4, $5, $6, $7, $8, $9, $10, true, $11, $12, $13, $14, $15)
            """, ct, id, userId, calendarId, e.Kind, e.Title, e.Start, e.End, e.AllDay, item.Zone, e.Busy, e.Location, e.Notes, e.Recur, item.Exdates, EntryStore.Smallints(e.Reminders));
        await ImportQueueAsync(tx, id, userId, "insert", ct);
        return (await FirstAsync(tx, userId, id, ct))!;
    }

    /// <summary>Sets the values a file holds (<see cref="ImportValues"/>) on an entry of a calendar of the app: an update of a newer file, or an import taken back. The colour and everything else stay.</summary>
    public static async ValueTask<EntryRow?> ImportSetAsync(SqlTx tx, Guid userId, Guid id, JsonObject v, CancellationToken ct)
    {
        static DateTimeOffset At(JsonNode n) => DateTimeOffset.Parse((string)n!, CultureInfo.InvariantCulture).ToUniversalTime();
        var exdates = v["exdates"]!.AsArray().Select(d => DateOnly.ParseExact((string)d!, "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray();
        var n = await tx.ExecAsync("""
            update entry set title = $3, starts_at = $4, ends_at = $5, all_day = $6, busy = $7, location = $8, notes = $9, recur = $10, exdates = $11, reminders = $12, updated_at = now()
            where user_id = $1 and id = $2 and not readonly and deleted_at is null
            """, ct, userId, id, (string)v["title"]!, At(v["start"]!), At(v["end"]!), (bool)v["allDay"]!, (bool)v["busy"]!, (string?)v["location"], (string?)v["notes"], (string?)v["recur"], exdates,
            EntryStore.Smallints(v["reminders"]!.AsArray().Select(m => (int)m!)));
        if (n == 0) return null;
        var row = (await FirstAsync(tx, userId, id, ct))!;
        if (row.CalendarId is not null) await ImportQueueAsync(tx, id, userId, "update", ct);
        return row;
    }

    /// <summary>Brings a deleted entry back (the same one, so the bin cannot bring a second), into <paramref name="calendarId"/> when it lived elsewhere; the write to Google follows.</summary>
    public static async ValueTask ImportReviveAsync(SqlTx tx, Guid userId, Guid id, Guid? calendarId, CancellationToken ct)
    {
        if (await tx.ExecAsync("update entry set deleted_at = null, updated_at = now() where user_id = $1 and id = $2 and not readonly and deleted_at is not null", ct, userId, id) == 0) return;
        await RequeueRestoredAsync(tx, userId, id, ct);
        var row = (await FirstAsync(tx, userId, id, ct))!;
        if (calendarId is { } target && row.CalendarId != target)
        {
            if (row.CalendarId is null) await tx.ExecAsync("update entry set calendar_id = $3 where user_id = $1 and id = $2", ct, userId, id, target);
            else await RehomeAsync(tx, userId, row, target, Author.Person, ct);
            if (row.CalendarId is null) await EnqueueAsync(tx, id, userId, "insert", ct);
        }
        await tx.ExecAsync("update outbox set bulk = true where user_id = $1 and entry_id = $2", ct, userId, id);
    }

    /// <summary>
    /// The person brought an entry back that came from a file: if it is a series or a changed date of one, the series must not show a date that lives as a changed entry too (<see cref="Calendar.Services.ImportMatch.ReconcileAsync"/>).
    /// </summary>
    private static async ValueTask ReconcileImportAsync(SqlTx tx, Guid userId, Guid id, CancellationToken ct)
    {
        var uid = await tx.QueryAsync("select uid from import_entry where user_id = $1 and entry_id = $2", r => r.GetString(0), ct, userId, id);
        if (uid.Count > 0) await Calendar.Services.ImportMatch.ReconcileAsync(tx, userId, [uid[0]], ct);
    }

    /// <summary>Takes an imported entry out again (it goes to the bin like any deleted one).</summary>
    public static async ValueTask<bool> ImportDeleteAsync(SqlTx tx, Author by, Guid id, DateTimeOffset now, CancellationToken ct)
    {
        if (!await DeleteAsync(tx, by, id, now, ct, journal: false)) return false;
        await tx.ExecAsync("update outbox set bulk = true where user_id = $1 and entry_id = $2", ct, by.UserId, id);
        return true;
    }

    private static async ValueTask ImportQueueAsync(SqlTx tx, Guid id, Guid userId, string op, CancellationToken ct)
    {
        await EnqueueAsync(tx, id, userId, op, ct);
        await tx.ExecAsync("update outbox set bulk = true where user_id = $1 and entry_id = $2", ct, userId, id);
    }
}

/// <summary>The values an import compares: what a file can say about an entry, and, for taking back, where the entry stands now.</summary>
public static class ImportValues
{
    private static readonly string[] Keys = ["title", "start", "end", "allDay", "location", "notes", "recur", "reminders", "exdates", "busy"];

    public static JsonObject Of(ImportItem i) => new()
    {
        ["title"] = i.E.Title, ["start"] = At(i.E.Start), ["end"] = At(i.E.End), ["allDay"] = i.E.AllDay, ["location"] = i.E.Location, ["notes"] = i.E.Notes, ["recur"] = i.E.Recur,
        ["reminders"] = new JsonArray((i.E.Reminders ?? []).Select(m => (JsonNode)m).ToArray()),
        ["exdates"] = new JsonArray(i.Exdates.Select(d => (JsonNode)d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).ToArray()),
        ["busy"] = i.E.Busy,
    };

    public static JsonObject Of(EntryRow e) => Pick(EntryJournal.Snapshot(e), Keys);

    /// <summary>Everything a person can change that an import must not undo: the values, the colour, whether it is deleted and which calendar it is in.</summary>
    public static JsonObject State(EntryRow e) => Pick(EntryJournal.Snapshot(e), [.. Keys, "color", "deleted", "calendarId"]);

    /// <summary>Whether a deleted entry is as the import left it in everything but the deletion.</summary>
    public static bool UnchangedButDeleted(JsonObject now, JsonObject left)
    {
        static JsonObject Without(JsonObject o) { var copy = (JsonObject)o.DeepClone(); copy.Remove("deleted"); copy.Remove("calendarId"); return copy; }
        return JsonNode.DeepEquals(Without(now), Without(left));
    }

    private static JsonObject Pick(JsonObject from, string[] keys) => new(keys.Select(k => KeyValuePair.Create(k, from[k]?.DeepClone())));

    private static string At(DateTimeOffset t) => t.ToUniversalTime().ToString("o", CultureInfo.InvariantCulture);
}

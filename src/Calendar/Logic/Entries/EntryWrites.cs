using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Calendar.Google;

namespace Calendar.Entries;

/// <summary>
/// What a person or a tool changes in entries, in the transaction of the service that calls it (SVC-01: a method takes the transaction and never opens one). Every write of an entry by a person or a tool goes through here
/// and needs an <see cref="Author"/>: each leaves its row in the journal (<see cref="EntryJournal"/>). The one other place is the planner (PlanStore), with its own runs. Every statement names the owner (DATA-03).
/// Every change that reaches a calendar of the app queues a write to Google in the same transaction (ARCHITECTURE.md 3.2).
/// </summary>
public static partial class EntryWrites
{
    public static async ValueTask<EntryRow> CreateHandAsync(SqlTx tx, Author by, Guid calendarId, CheckedEntry e, string zone, CancellationToken ct, string origin = "hand", JsonObject? from = null)
    {
        // a Google calendar of the person's own (the caller checked that it may be written): stored as one of a calendar the app did not make
        if ((await tx.QueryAsync("select 1 from google_calendar where user_id = $1 and id = $2 and not is_own", r => r.GetInt32(0), ct, by.UserId, calendarId)).Count > 0)
            return await CreateTheirsAsync(tx, by, calendarId, e, zone, ct);
        var id = Ids.New();
        await tx.ExecAsync("""
            insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, pinned, location, notes, color, recur, reminders)
            values ($1, $2, $3, $16, $4, $5, $6, $7, $8, $9, $10, true, $11, $12, $13, $14, $15)
            """, ct, id, by.UserId, calendarId, e.Kind, e.Title, e.Start, e.End, e.AllDay, zone, e.Busy, e.Location, e.Notes, e.Color, e.Recur, EntryStore.Smallints(e.Reminders), origin);
        await EnqueueAsync(tx, id, by.UserId, "insert", ct);
        await TellAsync(tx, by, id, null, tells: true, ct);
        var row = (await FirstAsync(tx, by.UserId, id, ct))!;
        // <paramref name="from"/> says what the new entry came out of (a date of a series): such an entry is not "made" by its writer
        await EntryJournal.WriteAsync(tx, by, EntryJournal.Create, id, null, row, ct, google: from?.ToJsonString());
        return row;
    }

    /// <summary>
    /// Puts a block of a routine at a time the person chose ("passt nicht"): pinned, like a block moved by hand, so the planner leaves it; journalled. The calendar is the person's own, or none while Google is not connected.
    /// </summary>
    public static async ValueTask<EntryRow> PlaceBlockAsync(SqlTx tx, Author by, Guid? calendarId, Guid routineId, string title, string kind, DateTimeOffset start, DateTimeOffset end, string zone, string planKey, CancellationToken ct)
    {
        var id = Ids.New();
        await tx.ExecAsync("""
            insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, zone, busy, pinned, readonly, routine_id, plan_key)
            values ($1, $2, $3, 'routine', $4, $5, $6, $7, $8, true, true, false, $9, $10)
            """, ct, id, by.UserId, calendarId, kind, title, start, end, zone, routineId, planKey);
        if (calendarId is not null) await EnqueueAsync(tx, id, by.UserId, "insert", ct);
        var row = (await FirstAsync(tx, by.UserId, id, ct))!;
        await EntryJournal.WriteAsync(tx, by, EntryJournal.Create, id, null, row, ct);
        return row;
    }

    /// <summary>
    /// Takes a placed block away again (<paramref name="undoes"/>: the journal row of the placing). Deleted but not "cancelled": the day is free to be laid again, as if it had never been there.
    /// </summary>
    public static async ValueTask<bool> UnplaceBlockAsync(SqlTx tx, Author by, Guid id, long undoes, DateTimeOffset now, CancellationToken ct)
    {
        if (!await DeleteAsync(tx, by, id, now, ct, undoes)) return false;
        await tx.ExecAsync("update entry set state = 'planned' where user_id = $1 and id = $2 and deleted_at is not null and origin = 'routine'", ct, by.UserId, id);
        return true;
    }

    /// <summary>
    /// Edits an entry that may be written. Pins it (the person has placed it) and queues the write. An entry with guests is changed in time, place or title only with <paramref name="notify"/> ("all" or "none": what the person chose
    /// for the guests), and never by the AI. Null when no row changed.
    /// </summary>
    public static async ValueTask<EntryRow?> UpdateAsync(SqlTx tx, Author by, Guid id, CheckedEntry e, CancellationToken ct, Guid? calendarId = null, string? notify = null, long? undoes = null)
    {
        var before = await LockedAsync(tx, by.UserId, id, ct);
        if (before is null) return null;
        if (before.Readonly) return calendarId is { } other && other != before.CalendarId ? null : await UpdateTheirsAsync(tx, by, before, e, notify, ct, undoes);
        // guests are asked before a move to any other calendar, as before a change they would hear of
        var leaves = calendarId is { } to && before.CalendarId is { } now && to != now;
        if (before.GFixed is not null || before.Guests > 0 && (by.Who == Author.Ai || notify is null && (leaves || EventBody.Tells(Differences(before, e))))) return null;
        // a series that moves to other days takes the dates taken out along, so they stay taken out
        var shift = before.Recur is not null && e.Recur is not null ? LocalDay(e.Start, before.Zone) - LocalDay(before.StartsAt, before.Zone) : 0;
        var n = await tx.ExecAsync("""
            update entry set title = $3, starts_at = $4, ends_at = $5, all_day = $6, busy = $7, kind = $8, pinned = true, updated_at = now(),
              location = $9, notes = $10, color = $11, recur = $12, reminders = $13,
              google_color = case when $11 is not distinct from color then google_color end,
              remind_default = remind_default and $13 = reminders,
              exdates = (select coalesce(array_agg(d + $14 order by d), '{}') from unnest(exdates) d)
            where user_id = $1 and id = $2 and not readonly and deleted_at is null
            """, ct, by.UserId, id, e.Title, e.Start, e.End, e.AllDay, e.Busy, e.Kind, e.Location, e.Notes, e.Color, e.Recur, EntryStore.Smallints(e.Reminders), shift);
        if (n == 0) return null;
        var moved = calendarId is { } target && before.CalendarId is { } from && target != from;
        if (moved) await RehomeAsync(tx, by.UserId, before, calendarId!.Value, by.Who, ct);
        var row = (await FirstAsync(tx, by.UserId, id, ct))!;
        if (row.CalendarId is not null && !moved) await EnqueueAsync(tx, id, by.UserId, "update", ct);
        if (row.CalendarId is not null) await TellAsync(tx, by, id, notify, moved || EventBody.Tells(Differences(before, e)), ct);
        await EntryJournal.WriteAsync(tx, by, EntryJournal.Change, id, before, row, ct, undoes);
        return row;
    }

    /// <summary>
    /// A deleted entry that was on its way to a calendar of another account: its event in the account it left is removed now, not after the new one has it (it never needs to), and a given-up write does not bring the entry back. The delete for the
    /// calendar it is in stays queued: that one looks there, also when the entry came back to it, and finds nothing when nothing was ever made.
    /// </summary>
    private static async ValueTask LeftNowAsync(SqlTx tx, Guid userId, Guid id, CancellationToken ct)
    {
        const string Elsewhere = """
            exists (select 1 from google_calendar f join entry n on n.user_id = f.user_id and n.id = o.entry_id left join google_calendar t on t.id = n.calendar_id and t.user_id = n.user_id
                    where f.user_id = o.user_id and f.id = (x->>'C')::uuid and f.account_id is distinct from t.account_id)
              or not exists (select 1 from google_calendar f where f.user_id = o.user_id and f.id = (x->>'C')::uuid)
            """;
        var moved = await tx.ExecAsync($"""
            insert into google_removal (user_id, calendar_id, event_id, notify)
            select o.user_id, (x->>'C')::uuid, x->>'E', o.google->>'notify' from outbox o, jsonb_array_elements(o.removals) x
            where o.user_id = $1 and o.entry_id = $2 and o.removals is not null and ({Elsewhere})
            on conflict (user_id, calendar_id, event_id) do update set notify = excluded.notify
            """, ct, userId, id);
        if (moved == 0) return;
        await tx.ExecAsync($"""
            update outbox o set removals = (select jsonb_agg(x) from jsonb_array_elements(o.removals) x where not ({Elsewhere})), google = o.google - 'home'
            where o.user_id = $1 and o.entry_id = $2 and o.removals is not null
            """, ct, userId, id);
    }

    /// <summary>The local date of a moment as a day number, in the zone of an entry.</summary>
    private static int LocalDay(DateTimeOffset at, string zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, GoogleWriter.Zone(zone)).DateTime).DayNumber;

    /// <summary>
    /// Moves an entry into another calendar the app made (the caller checked both are the person's). At Google the event is removed from the old calendar and made in the new one in one outbox step; the entry keeps its id, reminders and repeats.
    /// </summary>
    private static async ValueTask RehomeAsync(SqlTx tx, Guid userId, EntryRow before, Guid target, string who, CancellationToken ct)
    {
        var row = (await tx.QueryAsync("select removals::text, google::text, sent is not null, sent::text from outbox where user_id = $1 and entry_id = $2 for update",
            r => (Removals: r.TextOrNull(0), Google: r.TextOrNull(1), Begun: r.GetBoolean(2), Sent: r.TextOrNull(3)), ct, userId, before.Id)).FirstOrDefault();
        var removals = row.Removals is null ? [] : JsonSerializer.Deserialize<List<Removal>>(row.Removals)!;
        var id = Calendar.Google.GoogleClient.EventId(before.Id);
        var waiting = GoogleWrite.From(row.Google);
        // where the entry really is at Google, noted at the first move: null when Google cannot have it anywhere
        var home = row.Removals is not null ? waiting?.Home : before.GoogleEventId is not null || row.Begun ? new Removal(before.CalendarId!.Value, before.GoogleEventId ?? id) : null;
        // always asked to be removed, also when the insert was never confirmed: an answer that was lost would leave the event behind
        var leaving = before.GoogleEventId ?? id;
        var tried = Sent.From(row.Sent) is { } sent && sent.Tried(before.CalendarId!.Value, leaving) ? sent.States : null;
        removals.Add(new Removal(before.CalendarId!.Value, leaving, tried, before.GoogleEtag is "-" ? null : before.GoogleEtag));
        // back where it was: the insert under this id finds the event and writes it again, over what the app left there
        var back = removals.FirstOrDefault(r => r.C == target && r.E == id);
        removals.RemoveAll(r => r.C == target && r.E == id);
        await tx.ExecAsync("delete from google_removal where user_id = $1 and calendar_id = $2 and event_id = $3", ct, userId, target, id);          // nor is it removed there any more
        await tx.ExecAsync("update entry set calendar_id = $3, google_event_id = $4, google_etag = $5, google_updated = null where user_id = $1 and id = $2", ct, userId, before.Id, target, back?.Etag is null ? null : id, back?.Etag);
        await tx.ExecAsync("""
            insert into outbox (entry_id, user_id, op, removals, google) values ($1, $2, 'insert', $3::jsonb, $4::jsonb)
            on conflict (entry_id) do update set op = 'insert', removals = $3::jsonb, google = $4::jsonb, attempts = 0, next_try_at = now(), last_error = null, version = nextval('outbox_version')
            """, ct, before.Id, userId, JsonSerializer.Serialize(removals), new GoogleWrite { Kind = GoogleWrite.Own, By = waiting?.By ?? who, Mine = waiting?.Mine ?? false, Old = waiting?.Old, Home = home }.ToJson());
        await OwnCancelledAsync(tx, userId, before.Id, target, ct, back?.Tried);
    }

    /// <summary>
    /// Notes on a queued new event that a cancelled one under its id in that calendar is the app's own doing (a delete taken back, a move back): the writer confirms it again, also when the first try did not get that far.
    /// </summary>
    private static async ValueTask OwnCancelledAsync(SqlTx tx, Guid userId, Guid entryId, Guid calendarId, CancellationToken ct, string[]? tried = null) =>
        await tx.ExecAsync("update outbox set sent = $3::jsonb where user_id = $1 and entry_id = $2", ct, userId, entryId,
            new Sent(calendarId, Calendar.Google.GoogleClient.EventId(entryId), [EventState.Cancelled, .. tried ?? []]).ToJson());

    /// <summary>The new values of an existing entry, for move_entry and move_plan_entry: a block of a routine or task keeps its kind, and a kept repeat stays the entry's own rule.</summary>
    public static ValueTask<EntryRow?> MoveAsync(SqlTx tx, Author by, EntryRow existing, CheckedEntry e, bool keepRepeat, CancellationToken ct, Guid? calendarId = null, string? notify = null) =>
        UpdateAsync(tx, by, existing.Id, e with { Kind = existing.Origin is "routine" or "task" ? existing.Kind : e.Kind, Recur = keepRepeat ? existing.Recur : e.Recur }, ct, calendarId, notify);

    /// <summary>Marks an entry deleted. <paramref name="undoes"/>: the journal row this delete takes back (an undo of an add).</summary>
    public static async ValueTask<bool> DeleteAsync(SqlTx tx, Author by, Guid id, DateTimeOffset now, CancellationToken ct, long? undoes = null, string? notify = null, bool journal = true)
    {
        var before = await LockedAsync(tx, by.UserId, id, ct);
        if (before is null) return false;
        if (before.Readonly) return await DeleteTheirsAsync(tx, by, before, now, notify, ct, undoes);
        if (before.GFixed is not null || before.Guests > 0 && (by.Who == Author.Ai || notify is null)) return false;
        // a block the planner made is not laid again that day when the person deletes it: it becomes "cancelled" (the planner counts it)
        var n = await tx.ExecAsync("update entry set deleted_at = $3, updated_at = $3, state = case when origin in ('routine', 'task') then 'cancelled' else state end where user_id = $1 and id = $2 and not readonly and deleted_at is null", ct, by.UserId, id, now);
        if (n == 0) return false;
        var row = (await FirstAsync(tx, by.UserId, id, ct))!;
        if (row.CalendarId is not null) { await EnqueueAsync(tx, id, by.UserId, "delete", ct); await TellAsync(tx, by, id, notify, tells: true, ct); await LeftNowAsync(tx, by.UserId, id, ct); }
        if (journal) await EntryJournal.WriteAsync(tx, by, EntryJournal.Delete, id, before, row, ct, undoes);          // an import taken back is one line of its own
        return true;
    }

    /// <summary>
    /// A calendar the person made is deleted: each of its entries is deleted like any entry (journalled, nothing to send: the calendar is gone at Google) and then stands as one of the own calendar, so the bin brings it back there.
    /// </summary>
    public static async ValueTask LeaveCalendarAsync(SqlTx tx, Author by, Guid calendarId, Guid ownCalendarId, DateTimeOffset now, CancellationToken ct)
    {
        var all = await tx.QueryAsync("select id, deleted_at is null from entry where user_id = $1 and calendar_id = $2 for update", r => (Id: r.GetGuid(0), Live: r.GetBoolean(1)), ct, by.UserId, calendarId);
        // an entry that was on its way into this calendar: its event in the one it left goes all the same (the person deletes the entry with the calendar)
        var moves = await tx.QueryAsync("select o.entry_id, o.removals::text from outbox o join entry e on e.id = o.entry_id and e.user_id = o.user_id where o.user_id = $1 and e.calendar_id = $2 and o.removals is not null",
            r => (Id: r.GetGuid(0), Removals: r.GetString(1)), ct, by.UserId, calendarId);
        await tx.ExecAsync("delete from outbox where user_id = $1 and entry_id in (select id from entry where user_id = $1 and calendar_id = $2)", ct, by.UserId, calendarId);
        // without a calendar while they are deleted, so nothing is queued; the ones deleted before move along. Their events went with the calendar: nothing of them is asked any more
        await tx.ExecAsync("update entry set calendar_id = null, google_event_id = null, google_etag = null, google_updated = null, g_guests = 0, g_fixed = null where user_id = $1 and calendar_id = $2", ct, by.UserId, calendarId);
        foreach (var (id, live) in all) if (live) await DeleteAsync(tx, by, id, now, ct);
        await tx.ExecAsync("update entry set calendar_id = $3 where user_id = $1 and id = any($2)", ct, by.UserId, all.Select(x => x.Id).ToArray(), ownCalendarId);
        foreach (var (id, removals) in moves) await tx.ExecAsync("insert into outbox (entry_id, user_id, op, removals) values ($1, $2, 'delete', $3::jsonb)", ct, id, by.UserId, removals);
    }

    /// <summary>Takes one local date out of a series and queues the write (an EXDATE at Google). False when the series already has the most dates (500) taken out.</summary>
    public static async ValueTask<bool> AddExdateAsync(SqlTx tx, Author by, Guid id, DateOnly date, CancellationToken ct, string? notify = null)
    {
        var before = await LockedAsync(tx, by.UserId, id, ct);
        if (before is null || before.GFixed is not null || before.Guests > 0 && (by.Who == Author.Ai || notify is null)) return false;
        var n = await tx.ExecAsync("""
            update entry set exdates = (select array_agg(distinct d order by d) from unnest(exdates || $3::date) d), pinned = true, updated_at = now()
            where user_id = $1 and id = $2 and not readonly and deleted_at is null and recur is not null and cardinality(exdates) < 500
            """, ct, by.UserId, id, date);
        if (n == 0) return false;
        await EnqueueAsync(tx, id, by.UserId, "update", ct);
        await TellAsync(tx, by, id, notify, tells: true, ct);
        await EntryJournal.WriteAsync(tx, by, EntryJournal.Change, id, before, await FirstAsync(tx, by.UserId, id, ct), ct);
        return true;
    }

    /// <summary>Takes a deleted entry back (the toast's Undo): not deleted any more, a block the planner made is planned again, and Google hears of it (<see cref="RequeueRestoredAsync"/>). False when it is not the person's, not deleted, or read only.</summary>
    public static async ValueTask<bool> RestoreAsync(SqlTx tx, Author by, Guid id, CancellationToken ct, string? notify = null)
    {
        var before = await LockedAsync(tx, by.UserId, id, ct);
        if (before is null) return false;
        if (before.Readonly) return await RestoreTheirsAsync(tx, by, before, notify, ct);
        if (before.Guests > 0 && (by.Who == Author.Ai || notify is null)) return false;
        var n = await tx.ExecAsync("update entry set deleted_at = null, updated_at = now(), state = case when origin in ('routine', 'task') and state = 'cancelled' then 'planned' else state end where user_id = $1 and id = $2 and not readonly and deleted_at is not null", ct, by.UserId, id);
        if (n == 0) return false;
        var row = (await FirstAsync(tx, by.UserId, id, ct))!;
        if (row.CalendarId is not null) { await RequeueRestoredAsync(tx, by.UserId, id, ct); await TellAsync(tx, by, id, notify, tells: true, ct); }
        await EntryJournal.WriteAsync(tx, by, EntryJournal.Restore, id, before, row, ct, await EntryJournal.ReversedAsync(tx, by.UserId, id, EntryJournal.Delete, ct));
        await ReconcileImportAsync(tx, by.UserId, id, ct);
        return true;
    }

    /// <summary>
    /// Google's side of an entry that is alive again. A delete that still waits, sent or not, becomes a write of the entry as it is now (it may have swallowed a change that waited before it, and if it arrived the writer brings the event
    /// back). Nothing waits any more: the delete was made, a new event is made.
    /// </summary>
    public static async ValueTask RequeueRestoredAsync(SqlTx tx, Guid userId, Guid id, CancellationToken ct)
    {
        var waits = await tx.ExecAsync("""
            update outbox o set op = case when e.google_event_id is null then 'insert' else 'update' end, attempts = 0, next_try_at = now(), last_error = null, version = nextval('outbox_version')
            from entry e where o.user_id = $1 and o.entry_id = $2 and e.id = o.entry_id and e.user_id = o.user_id
            """, ct, userId, id);
        if (waits > 0) return;
        await tx.ExecAsync("update entry set google_event_id = null, google_etag = null where user_id = $1 and id = $2", ct, userId, id);          // sent already: the event is gone, a new one is made
        await EnqueueAsync(tx, id, userId, "insert", ct);
        if ((await FirstAsync(tx, userId, id, ct))?.CalendarId is { } calendar) await OwnCancelledAsync(tx, userId, id, calendar, ct);
    }

    /// <summary>Puts a date back into a series ("delete this one only" taken back) and queues the write. False when it is not the person's series, is deleted, read only, or the date was not taken out.</summary>
    public static async ValueTask<bool> RemoveExdateAsync(SqlTx tx, Author by, Guid id, DateOnly date, CancellationToken ct, string? notify = null)
    {
        var before = await LockedAsync(tx, by.UserId, id, ct);
        if (before is null || before.Guests > 0 && (by.Who == Author.Ai || notify is null)) return false;
        var n = await tx.ExecAsync("update entry set exdates = array_remove(exdates, $3::date), updated_at = now() where user_id = $1 and id = $2 and not readonly and deleted_at is null and recur is not null and $3::date = any(exdates)", ct, by.UserId, id, date);
        if (n == 0) return false;
        await EnqueueAsync(tx, id, by.UserId, "update", ct);
        await TellAsync(tx, by, id, notify, tells: true, ct);
        await EntryJournal.WriteAsync(tx, by, EntryJournal.Restore, id, before, await FirstAsync(tx, by.UserId, id, ct), ct, await EntryJournal.TookOutAsync(tx, by.UserId, id, date, ct));
        return true;
    }

    /// <summary>Done, skipped or open again for a block, with the task's minutes (<see cref="Calendar.Tasks.TaskBlocks.SetStateAsync"/>).</summary>
    public static async ValueTask<bool> SetStateAsync(SqlTx tx, Author by, Guid id, string state, CancellationToken ct)
    {
        var before = await LockedAsync(tx, by.UserId, id, ct);
        if (!await Calendar.Tasks.TaskBlocks.SetStateAsync(tx, by.UserId, id, state, ct)) return false;
        await EntryJournal.WriteAsync(tx, by, EntryJournal.Change, id, before, await FirstAsync(tx, by.UserId, id, ct), ct);
        return true;
    }

    /// <summary>
    /// Writes an entry as a snapshot of the journal (or the archive of an AI delete) has it: values the snapshot does not name stay as they are. An entry the bin removed is made again with the same id, but only into a calendar of the app
    /// that is still the person's. A read only entry is never touched. Null when nothing could be written.
    /// </summary>
    public static async ValueTask<EntryRow?> PutAsync(SqlTx tx, Author by, Guid id, JsonObject target, DateTimeOffset now, CancellationToken ct, string? action = null, long? undoes = null, string? notify = null)
    {
        var existing = await LockedAsync(tx, by.UserId, id, ct);
        if (existing is { Readonly: true }) return await PutTheirsAsync(tx, by, existing, target, now, notify, ct, undoes);
        if (existing is { Guests: > 0 } && (by.Who == Author.Ai || notify is null)) return null;
        var deleted = (bool?)target["deleted"] ?? false;
        var values = existing is null ? target : Merge(EntryJournal.Snapshot(existing), target);
        static DateTimeOffset At(JsonNode n) => DateTimeOffset.Parse((string)n!, CultureInfo.InvariantCulture).ToUniversalTime();
        var exdates = values["exdates"] is JsonArray ex ? ex.Select(d => DateOnly.ParseExact((string)d!, "yyyy-MM-dd", CultureInfo.InvariantCulture)).Distinct().Order().ToArray() : [];
        // an archive made before there were several says it with one value
        if (!target.ContainsKey("reminders") && target.ContainsKey("remindMinutes")) values["reminders"] = target["remindMinutes"] is { } one ? new JsonArray((int)one) : new JsonArray();
        var reminders = values["reminders"] is JsonArray rs ? EntryStore.Smallints(rs.Select(m => (int)m!)) : [];
        var state = (string?)values["state"] ?? "planned";
        object?[] args = [by.UserId, id, (string)values["title"]!, At(values["start"]!), At(values["end"]!), (bool)values["allDay"]!, (bool)values["busy"]!, (string)values["kind"]!, (bool)values["pinned"]!,
            (string?)values["location"], (string?)values["notes"], (string?)values["color"], (string?)values["recur"], exdates, reminders, (string?)values["googleColor"], (bool?)values["remindDefault"] ?? false];
        if (existing is null)
        {
            var calendar = Guid.TryParse((string?)values["calendarId"], out var cal) ? cal : (Guid?)null;
            if (calendar is not null && (await tx.QueryAsync("select id from google_calendar where id = $1 and user_id = $2 and is_own", x => x.GetGuid(0), ct, calendar, by.UserId)).Count == 0) return null;
            await tx.ExecAsync("""
                insert into entry (user_id, id, title, starts_at, ends_at, all_day, busy, kind, pinned, location, notes, color, recur, exdates, reminders, google_color, remind_default, calendar_id, origin, zone, state, deleted_at)
                values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19, $20, $21, $22)
                """, ct, [.. args, calendar, (string)values["origin"]!, (string)values["zone"]!, state, deleted ? now : null]);
            if (calendar is { } into && !deleted) { await EnqueueAsync(tx, id, by.UserId, "insert", ct); await TellAsync(tx, by, id, notify, tells: true, ct); await OwnCancelledAsync(tx, by.UserId, id, into, ct); }
        }
        else
        {
            // a block's state moves the minutes of its task with it
            if (!deleted && existing.DeletedAt is null && state != existing.State && existing.Origin is "routine" or "task") await Calendar.Tasks.TaskBlocks.SetStateAsync(tx, by.UserId, id, state, ct);
            await tx.ExecAsync("""
                update entry set title = $3, starts_at = $4, ends_at = $5, all_day = $6, busy = $7, kind = $8, pinned = $9, location = $10, notes = $11, color = $12, recur = $13, exdates = $14, reminders = $15,
                  google_color = $16, remind_default = $17, state = $18, deleted_at = case when $19 then coalesce(deleted_at, $20) end, updated_at = now() where user_id = $1 and id = $2
                """, ct, [.. args, state, deleted, now]);
            // a move taken back: the entry returns to the calendar it left, when that is still one of the person's the app made
            if (!deleted && existing.CalendarId is { } now_ && Guid.TryParse((string?)target["calendarId"], out var back) && back != now_
                && (await tx.QueryAsync("select id from google_calendar where id = $1 and user_id = $2 and is_own", x => x.GetGuid(0), ct, back, by.UserId)).Count > 0)
                await RehomeAsync(tx, by.UserId, existing, back, by.Who, ct);
            else if (existing.CalendarId is not null)
            {
                if (deleted) { if (existing.DeletedAt is null) await EnqueueAsync(tx, id, by.UserId, "delete", ct); }
                else if (existing.DeletedAt is not null) await RequeueRestoredAsync(tx, by.UserId, id, ct);
                else await EnqueueAsync(tx, id, by.UserId, "update", ct);
                await TellAsync(tx, by, id, notify, deleted || existing.DeletedAt is not null || (string?)values["title"] != existing.Title || (string?)values["location"] != existing.Location
                    || At(values["start"]!) != existing.StartsAt || At(values["end"]!) != existing.EndsAt || (string?)values["recur"] != existing.Recur || !exdates.SequenceEqual(existing.Exdates ?? []), ct);
                if (deleted) await LeftNowAsync(tx, by.UserId, id, ct);
            }
        }
        var row = (await FirstAsync(tx, by.UserId, id, ct))!;
        action ??= deleted ? EntryJournal.Delete : existing is null || existing.DeletedAt is not null ? EntryJournal.Restore : EntryJournal.Change;
        await EntryJournal.WriteAsync(tx, by, action, id, existing, row, ct, undoes);
        if (!deleted) await ReconcileImportAsync(tx, by.UserId, id, ct);
        return (await FirstAsync(tx, by.UserId, id, ct))!;
    }

    private static JsonObject Merge(JsonObject into, JsonObject from)
    {
        foreach (var (key, value) in from) into[key] = value?.DeepClone();
        return into;
    }

    /// <summary>The row as it is, held until the transaction ends.</summary>
    public static async ValueTask<EntryRow?> LockedAsync(SqlTx tx, Guid userId, Guid id, CancellationToken ct) =>
        (await tx.QueryAsync($"select {EntryStore.Cols} from entry e where e.user_id = $1 and e.id = $2 for update of e", EntryStore.Read, ct, userId, id)).FirstOrDefault();

    public static async ValueTask<EntryRow?> FirstAsync(SqlTx tx, Guid userId, Guid id, CancellationToken ct) =>
        (await tx.QueryAsync($"select {EntryStore.Cols} from entry e where e.user_id = $1 and e.id = $2", EntryStore.Read, ct, userId, id)).FirstOrDefault();

    /// <summary>One queue row per entry, merged by <see cref="EntryStore.MergeOp"/>.</summary>
    public static async ValueTask EnqueueAsync(SqlTx tx, Guid entryId, Guid userId, string wanted, CancellationToken ct)
    {
        var row = (await tx.QueryAsync("select op, sent is not null from outbox where user_id = $1 and entry_id = $2 for update", r => (Op: r.GetString(0), Begun: r.GetBoolean(1)), ct, userId, entryId)).FirstOrDefault();
        var op = EntryStore.MergeOp(row.Op, wanted);
        // "none" holds only while Google has never heard of it: a write that was begun may be there, and then the event must be deleted
        if (op == "none" && (row.Begun || (await tx.QueryAsync(EntryStore.HasEventSql, r => r.GetBoolean(0), ct, userId, entryId)).FirstOrDefault())) op = "delete";
        if (op == "none") { await tx.ExecAsync(EntryStore.DropUnbegunSql, ct, userId, entryId); return; }
        await tx.ExecAsync("""
            insert into outbox (entry_id, user_id, op) values ($1, $2, $3)
            on conflict (entry_id) do update set op = $3, bulk = false, attempts = 0, next_try_at = now(), last_error = null, version = nextval('outbox_version')
            """, ct, entryId, userId, op);
    }
}

using System.Text.Json.Nodes;
using Base.Data;
using Calendar.Google;

namespace Calendar.Entries;

/// <summary>
/// The part of <see cref="EntryWrites"/> for a Google calendar of the person's own that the app did not make (its entries are stored as "read only", so no other path can touch them). A write is made only when the entry is editable
/// (<see cref="EntryRow.Editable"/>: theirs, the right granted, their switch on, Google's event theirs to change); for the AI also its switch and never with guests. Each change queues only the fields that changed (rule D).
/// </summary>
public static partial class EntryWrites
{
    /// <summary>Whether the person let the AI change entries of this calendar (their switch, only while the AI may see everything of it; the AI's own calendar is free by its making).</summary>
    public static async ValueTask<bool> AiMayAsync(SqlTx tx, Guid userId, Guid calendarId, CancellationToken ct) =>
        (await tx.QueryAsync("select 1 from google_calendar g where g.user_id = $1 and g.id = $2 and (g.is_ai or g.ai_edit and coalesce(g.ai_visibility = 'all', false))", r => r.GetInt32(0), ct, userId, calendarId)).Count > 0;

    private static async ValueTask<bool> WritableAsync(SqlTx tx, Author by, EntryRow e, CancellationToken ct) =>
        e.Editable && e.CalendarId is { } calendar && (by.Who != Author.Ai || e.Guests == 0 && await AiMayAsync(tx, by.UserId, calendar, ct))
        && !await Calendar.Services.WriteGate.SeriesWaitsAsync(tx, by.UserId, e.Id, ct);          // a step of a series that waits on this row is never written over

    /// <summary>
    /// The queued write of one entry, merged with what waits (<see cref="GoogleWrite.Merge"/>). Only a row that was never begun may be cancelled out; one that was begun may be at Google and is answered by a further step.
    /// </summary>
    public static async ValueTask EnqueueGoogleAsync(SqlTx tx, Guid userId, Guid entryId, GoogleWrite next, CancellationToken ct)
    {
        var row = (await tx.QueryAsync("select google::text, sent is not null from outbox where user_id = $1 and entry_id = $2 for update", r => (Google: r.TextOrNull(0), Begun: r.GetBoolean(1)), ct, userId, entryId)).FirstOrDefault();
        var waiting = GoogleWrite.From(row.Google);
        if (waiting is not null && !row.Begun && GoogleWrite.Cancels(waiting, next)) { await tx.ExecAsync(EntryStore.DropUnbegunSql, ct, userId, entryId); return; }
        var write = GoogleWrite.Merge(waiting, next);
        var op = write.Kind switch { GoogleWrite.Insert => "insert", GoogleWrite.Delete or GoogleWrite.SeriesDelete => "delete", _ => "update" };
        await tx.ExecAsync("""
            insert into outbox (entry_id, user_id, op, google) values ($1, $2, $3, $4::jsonb)
            on conflict (entry_id) do update set op = $3, google = $4::jsonb, attempts = 0, next_try_at = now(), last_error = null, version = nextval('outbox_version')
            """, ct, entryId, userId, op, write.ToJson());
    }

    /// <summary>
    /// The latest actor decides (<see cref="GoogleWrite.Merge"/>), also when the person's act queues nothing (a save or an undo that changes no value): what waits as the AI's is the person's from then on. The row gets a new version, so
    /// a try that is on its way does not decide over it.
    /// </summary>
    private static async ValueTask ConfirmedAsync(SqlTx tx, Author by, Guid entryId, CancellationToken ct)
    {
        if (by.Who == Author.Ai) return;
        await tx.ExecAsync("""
            update outbox set google = jsonb_set(google, '{by}', '"person"'), version = nextval('outbox_version'), attempts = 0, next_try_at = now() where user_id = $1 and entry_id = $2 and google->>'by' = 'ai'
            """, ct, by.UserId, entryId);
    }

    /// <summary>
    /// Says on the queued write of an app calendar's entry what the person chose for its guests (null: nothing was asked, nothing is sent) and whether the AI wrote. <paramref name="tells"/>: this act is one guests would hear of (a new
    /// entry, a delete, a restore, another title, time, place or repeat), so its choice holds and no earlier one; else the choice of the change that is still sent with it stays.
    /// </summary>
    private static async ValueTask TellAsync(SqlTx tx, Author by, Guid entryId, string? notify, bool tells, CancellationToken ct)
    {
        var rows = await tx.QueryAsync("select google::text from outbox where user_id = $1 and entry_id = $2 for update", r => r.TextOrNull(0), ct, by.UserId, entryId);
        if (rows.Count == 0) return;
        var waiting = GoogleWrite.From(rows[0]);
        // written also for a plain write of the person: a change of the AI on top must know that theirs waits (GoogleWrite.Mine)
        var write = new GoogleWrite
        {
            Kind = GoogleWrite.Own, By = by.Who, Mine = by.Who == Author.Ai && waiting is not null && (waiting.By == GoogleWrite.Person || waiting.Mine), Notify = tells ? notify : waiting?.Notify, Old = waiting?.Old, Home = waiting?.Home,          // the latest actor; the choice of the latest act guests hear of
        };
        await tx.ExecAsync("update outbox set google = $3::jsonb where user_id = $1 and entry_id = $2", ct, by.UserId, entryId, write.ToJson());
    }

    /// <summary>The fields in which the values the person gave differ from the entry's (the names of <see cref="EventBody"/>).</summary>
    public static string[] Differences(EntryRow before, CheckedEntry e)
    {
        var list = new List<string>();
        if (e.Title != before.Title) list.Add(EventBody.Title);
        if (e.Start != before.StartsAt || e.End != before.EndsAt || e.AllDay != before.AllDay) list.Add(EventBody.Time);
        if (e.Busy != before.Busy) list.Add(EventBody.Busy);
        if (e.Location != before.Location) list.Add(EventBody.Location);
        if (e.Notes != before.Notes) list.Add(EventBody.Notes);
        if (e.Color != before.Color) list.Add(EventBody.Color);
        if (!(e.Reminders ?? []).SequenceEqual(before.Reminders ?? [])) list.Add(EventBody.Reminders);
        if (e.Recur is not null && e.Recur != before.Recur) list.Add(EventBody.Recur);
        return [.. list];
    }

    /// <summary>A new entry into a Google calendar of the person's own (the caller checked that it may be written).</summary>
    private static async ValueTask<EntryRow> CreateTheirsAsync(SqlTx tx, Author by, Guid calendarId, CheckedEntry e, string zone, CancellationToken ct)
    {
        var id = Base.Core.Ids.New();
        await tx.ExecAsync("""
            insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, pinned, readonly, location, notes, color, recur, reminders)
            values ($1, $2, $3, 'google', $4, $5, $6, $7, $8, $9, $10, true, true, $11, $12, $13, $14, $15)
            """, ct, id, by.UserId, calendarId, e.Kind, e.Title, e.Start, e.End, e.AllDay, zone, e.Busy, e.Location, e.Notes, e.Color, e.Recur, EntryStore.Smallints(e.Reminders));
        var row = (await FirstAsync(tx, by.UserId, id, ct))!;
        // a repeating one stays at Google as a series: its way back names the series, not this row
        var series = e.Recur is null ? null : new JsonObject { ["kind"] = "series-insert", ["target"] = GoogleClient.EventId(id) };
        var change = await EntryJournal.WriteAsync(tx, by, EntryJournal.Create, id, null, row, ct, google: series?.ToJsonString());
        await EnqueueGoogleAsync(tx, by.UserId, id, new GoogleWrite { Kind = GoogleWrite.Insert, By = by.Who, Change = series is null ? null : change }, ct);
        return (await FirstAsync(tx, by.UserId, id, ct))!;
    }

    /// <summary>New values for an editable entry of the person's own calendar. A repeat is not set here (that is a change of a series). Null when it may not be written.</summary>
    private static async ValueTask<EntryRow?> UpdateTheirsAsync(SqlTx tx, Author by, EntryRow before, CheckedEntry e, string? notify, CancellationToken ct, long? undoes = null)
    {
        if (!await WritableAsync(tx, by, before, ct) || before.DeletedAt is not null || before.Recur is not null || e.Recur is not null) return null;
        var fields = Differences(before, e);
        if (before.Guests > 0 && notify is null && EventBody.Tells(fields)) return null;          // no answer, no write (rule E)
        await tx.ExecAsync("""
            update entry set title = $3, starts_at = $4, ends_at = $5, all_day = $6, busy = $7, kind = $8, updated_at = now(), location = $9, notes = $10, color = $11, reminders = $12,
              google_color = case when $11 is not distinct from color then google_color end, remind_default = remind_default and $12 = reminders
            where user_id = $1 and id = $2
            """, ct, by.UserId, before.Id, e.Title, e.Start, e.End, e.AllDay, e.Busy, e.Kind, e.Location, e.Notes, e.Color, EntryStore.Smallints(e.Reminders));
        if (fields.Length > 0) await EnqueueGoogleAsync(tx, by.UserId, before.Id, new GoogleWrite { Kind = GoogleWrite.Patch, By = by.Who, Notify = notify, Fields = fields }, ct);
        else await ConfirmedAsync(tx, by, before.Id, ct);
        var row = (await FirstAsync(tx, by.UserId, before.Id, ct))!;
        await EntryJournal.WriteAsync(tx, by, EntryJournal.Change, before.Id, before, row, ct, undoes);
        return row;
    }

    /// <summary>The row that stands for a new series of the person's own Google calendar until Google's dates come is removed (its series is taken back).</summary>
    public static ValueTask<int> DropSeriesStandInAsync(SqlTx tx, Guid userId, Guid id, CancellationToken ct) =>
        tx.ExecAsync("update entry set deleted_at = coalesce(deleted_at, now()) where user_id = $1 and id = $2 and readonly and recur is not null", ct, userId, id);

    /// <summary>An entry of the person's own calendar written back to a snapshot of the journal (deleted, restored, or other values).</summary>
    private static async ValueTask<EntryRow?> PutTheirsAsync(SqlTx tx, Author by, EntryRow existing, JsonObject target, DateTimeOffset now, string? notify, CancellationToken ct, long? undoes)
    {
        var deleted = (bool?)target["deleted"] ?? false;
        if (deleted && existing.DeletedAt is null) return await DeleteTheirsAsync(tx, by, existing, now, notify, ct, undoes) ? await FirstAsync(tx, by.UserId, existing.Id, ct) : null;
        if (!deleted && existing.DeletedAt is not null)
        {
            if (!await RestoreTheirsAsync(tx, by, existing, notify, ct, undoes)) return null;
            existing = (await LockedAsync(tx, by.UserId, existing.Id, ct))!;
            undoes = null;
        }
        if (deleted) { await ConfirmedAsync(tx, by, existing.Id, ct); return existing; }
        var values = Merge(EntryJournal.Snapshot(existing), target);
        static DateTimeOffset At(JsonNode n) => DateTimeOffset.Parse((string)n!, System.Globalization.CultureInfo.InvariantCulture).ToUniversalTime();
        var wanted = new CheckedEntry((string)values["title"]!, At(values["start"]!), At(values["end"]!), (bool)values["allDay"]!, (bool)values["busy"]!, (string)values["kind"]!,
            (string?)values["location"], (string?)values["notes"], (string?)values["color"], null, values["reminders"] is JsonArray rs ? [.. rs.Select(m => (int)m!)] : []);
        if (Differences(existing, wanted).Length > 0 || wanted.Kind != existing.Kind) return await UpdateTheirsAsync(tx, by, existing, wanted, notify, ct, undoes);
        await ConfirmedAsync(tx, by, existing.Id, ct);
        return existing;
    }

    private static async ValueTask<bool> DeleteTheirsAsync(SqlTx tx, Author by, EntryRow before, DateTimeOffset now, string? notify, CancellationToken ct, long? undoes = null)
    {
        if (!await WritableAsync(tx, by, before, ct) || before.DeletedAt is not null || before.Recur is not null || before.Guests > 0 && notify is null) return false;
        await tx.ExecAsync("update entry set deleted_at = $3, updated_at = $3 where user_id = $1 and id = $2", ct, by.UserId, before.Id, now);
        await EnqueueGoogleAsync(tx, by.UserId, before.Id, new GoogleWrite { Kind = GoogleWrite.Delete, By = by.Who, Notify = notify }, ct);
        await EntryJournal.WriteAsync(tx, by, EntryJournal.Delete, before.Id, before, await FirstAsync(tx, by.UserId, before.Id, ct), ct, undoes);
        return true;
    }

    /// <summary>A deleted entry comes back: a delete that waits is withdrawn, one that was sent is taken back at Google (<see cref="GoogleWrite.Restore"/>). The guests are told as the person says.</summary>
    private static async ValueTask<bool> RestoreTheirsAsync(SqlTx tx, Author by, EntryRow before, string? notify, CancellationToken ct, long? undoes = null)
    {
        if (!await WritableAsync(tx, by, before, ct) || before.DeletedAt is null || before.Guests > 0 && notify is null) return false;          // (a series step that waits is left alone)
        await tx.ExecAsync("update entry set deleted_at = null, updated_at = now() where user_id = $1 and id = $2", ct, by.UserId, before.Id);
        // Google never heard of it (made and deleted before the first try, nothing waits): it is a new entry still, and a delete before it is sent takes it back again
        var unsent = before.GoogleEventId is null && (await tx.QueryAsync("select 1 from outbox where user_id = $1 and entry_id = $2", r => r.GetInt32(0), ct, by.UserId, before.Id)).Count == 0;
        await EnqueueGoogleAsync(tx, by.UserId, before.Id, new GoogleWrite { Kind = unsent ? GoogleWrite.Insert : GoogleWrite.Restore, By = by.Who, Notify = notify }, ct);
        await EntryJournal.WriteAsync(tx, by, EntryJournal.Restore, before.Id, before, await FirstAsync(tx, by.UserId, before.Id, ct), ct,
            undoes ?? await EntryJournal.ReversedAsync(tx, by.UserId, before.Id, EntryJournal.Delete, ct));
        return true;
    }
}

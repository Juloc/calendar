using System.Text.Json;
using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Calendar.Google;

namespace Calendar.Entries;

/// <summary>
/// "This and all following" of a series of the app's own calendars (rule F): the series ends the day before, and for a change a new one begins. The end of the old one is queued as any change of it, so nothing done to the new one can drop
/// it; the new one waits until that is at Google (<c>GoogleWrite.Old</c>).
/// </summary>
public static partial class EntryWrites
{
    /// <summary>Why a series of the app cannot be cut at a date; null when it can.</summary>
    public static string? CannotSplit(EntryRow series, DateOnly at)
    {
        if (series.Readonly || series.Recur is null || series.CalendarId is null || series.GFixed is not null) return "cannot_split";
        if (!Recurrence.Exact(series.Recur, series.StartsAt, series.AllDay, series.Zone)) return "series_rule";
        if (Recurrence.On(series.StartsAt, series.EndsAt, series.AllDay, series.Zone, series.Recur, series.Exdates ?? [], at) is null) return "cannot_split";
        return Recurrence.Split(series.Recur, series.StartsAt, series.AllDay, series.Zone, at) is null ? "cannot_split" : null;
    }

    /// <summary>Ends a series of the app the day before <paramref name="at"/> ("delete this and all following"). False when it cannot (<see cref="CannotSplit"/>, guests without an answer).</summary>
    public static async ValueTask<bool> EndSeriesAsync(SqlTx tx, Author by, Guid id, DateOnly at, string? notify, CancellationToken ct)
    {
        var before = await LockedAsync(tx, by.UserId, id, ct);
        if (before is null || before.DeletedAt is not null || CannotSplit(before, at) is not null || before.Guests > 0 && (by.Who == Author.Ai || notify is null)) return false;
        var cut = Recurrence.Split(before.Recur!, before.StartsAt, before.AllDay, before.Zone, at)!.Value;
        await tx.ExecAsync("update entry set recur = $3, exdates = $4, pinned = true, updated_at = now() where user_id = $1 and id = $2", ct, by.UserId, id, Recurrence.Check(cut.Old, fromGoogle: true), (before.Exdates ?? []).Where(d => d < at).ToArray());
        await EnqueueAsync(tx, id, by.UserId, "update", ct);
        await TellAsync(tx, by, id, notify, tells: true, ct);
        // listed as a delete (of this date and all following): the toast's Undo and "take back" put the old series back whole
        await EntryJournal.WriteAsync(tx, by, EntryJournal.Delete, id, before, await FirstAsync(tx, by.UserId, id, ct), ct);
        return true;
    }

    /// <summary>
    /// "This and all following" with new values: the series ends the day before <paramref name="at"/>, and a new one with <paramref name="e"/> (the values of that date) begins. Its rule is <paramref name="e"/>'s own, or with
    /// <paramref name="keepRepeat"/> the rest of the old one. A series with guests is not cut here (they would be lost from the new one). Null when it cannot.
    /// </summary>
    public static async ValueTask<EntryRow?> SplitAsync(SqlTx tx, Author by, Guid id, DateOnly at, CheckedEntry e, bool keepRepeat, CancellationToken ct)
    {
        var before = await LockedAsync(tx, by.UserId, id, ct);
        if (before is null || before.DeletedAt is not null || CannotSplit(before, at) is not null || before.Guests > 0) return null;
        if ((await tx.QueryAsync("select 1 from outbox where user_id = $1 and entry_id = $2 and removals is not null", r => r.GetInt32(0), ct, by.UserId, id)).Count > 0) return null;          // on its way to another calendar
        var cut = Recurrence.Split(before.Recur!, before.StartsAt, before.AllDay, before.Zone, at)!.Value;
        var zone = GoogleWriter.Zone(before.Zone);
        var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(e.Start, zone).DateTime);
        var shift = date.DayNumber - at.DayNumber;
        var rule = keepRepeat ? Recurrence.Moved(cut.Kept, shift, date.DayOfWeek) : e.Recur;
        if (keepRepeat && rule is null) return null;
        var exdates = before.Exdates ?? [];
        await tx.ExecAsync("update entry set recur = $3, exdates = $4, pinned = true, updated_at = now() where user_id = $1 and id = $2", ct, by.UserId, id, Recurrence.Check(cut.Old, fromGoogle: true), exdates.Where(d => d < at).ToArray());
        await EnqueueAsync(tx, id, by.UserId, "update", ct);
        await TellAsync(tx, by, id, null, tells: true, ct);
        var newId = Ids.New();
        await tx.ExecAsync("""
            insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, pinned, location, notes, color, recur, reminders, exdates)
            values ($1, $2, $3, $16, $4, $5, $6, $7, $8, $9, $10, true, $11, $12, $13, $14, $15, $17)
            """, ct, newId, by.UserId, before.CalendarId, e.Kind, e.Title, e.Start, e.End, e.AllDay, before.Zone, e.Busy, e.Location, e.Notes, e.Color, rule, EntryStore.Smallints(e.Reminders),
            before.Origin == "google" ? "hand" : before.Origin, exdates.Where(d => d >= at).Select(d => d.AddDays(shift)).ToArray());
        await tx.ExecAsync("insert into outbox (entry_id, user_id, op, google) values ($1, $2, 'insert', $3::jsonb)", ct, newId, by.UserId, new GoogleWrite { Kind = GoogleWrite.Own, By = by.Who, Old = id }.ToJson());
        await EntryFiles.CopyAsync(tx, by.UserId, id, newId, ct);          // both sides show them
        var row = (await FirstAsync(tx, by.UserId, newId, ct))!;
        var cutRow = (await FirstAsync(tx, by.UserId, id, ct))!;
        var main = await EntryJournal.WriteAsync(tx, by, EntryJournal.Change, id, before, cutRow, ct, google: new JsonObject { ["kind"] = "split-own", ["other"] = newId.ToString("D") }.ToJsonString());
        await EntryJournal.WriteAsync(tx, by, EntryJournal.Create, newId, null, row, ct, google: new JsonObject { ["kind"] = "split-part", ["main"] = main }.ToJsonString());
        return row;
    }
}

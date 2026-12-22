using Calendar.Entries;

namespace Calendar.Google;

/// <summary>OwnGone: the own calendar itself is gone at Google (not one event); the caller backs off and does not try the other rows (F6).</summary>
public enum WriteResult { Done, Retry, Conflict, Refused, OwnGone }

/// <summary>
/// THE write path to Google (ARCHITECTURE.md 2.2). It takes an outbox row, finds the entry's calendar among the person's rows and writes the entry there, only when the app made that calendar (the own one or the AI's).
/// There is no parameter for a calendar id: an entry of a read calendar (or of any calendar the app did not make) is refused here and cannot reach Google.
/// </summary>
public sealed class GoogleWriter(GoogleStore store, GoogleAccess access, GoogleClient client, EntryStore entries)
{
    public async Task<(WriteResult Result, string? Code)> SendAsync(OutboxRow row, CancellationToken ct)
    {
        var entry = await entries.FindAsync(row.UserId, row.EntryId, ct);
        if (entry is null) return (WriteResult.Refused, "entry_gone");
        var own = entry.CalendarId is { } calendarId ? await store.FindCalendarAsync(row.UserId, calendarId, ct) : null;          // this person's row (DATA-03)
        if (entry.Readonly || own is not { IsOwn: true }) return (WriteResult.Refused, "not_own_calendar");

        // the token is the base's (GoogleAccess): fresh, refreshed when due, and a 401 is told to the base, which may end the connection (needs_reconnect)
        var zone = Zone(entry.Zone);
        var inserting = false;
        try
        {
            // the entry moved here from another calendar: its event is taken out of that one first (again and again is harmless)
            foreach (var gone in row.Removals is null ? [] : System.Text.Json.JsonSerializer.Deserialize<List<Removal>>(row.Removals)!)
            {
                if (await store.FindCalendarAsync(row.UserId, gone.C, ct) is not { IsOwn: true } left) continue;
                try { await access.RunAsync(row.UserId, t => client.DeleteEvent(t, left.GoogleId, gone.E, ct), ct); }
                catch (GoogleException e) when (e.Failure is GoogleFailure.NotFound or GoogleFailure.Gone) { /* not there (any more) */ }
            }
            switch (row.Op)
            {
                case "delete":
                    if (entry.GoogleEventId is not null) await access.RunAsync(row.UserId, t => client.DeleteEvent(t, own.GoogleId, entry.GoogleEventId, ct), ct);
                    return (WriteResult.Done, null);
                case "insert" or "update" when entry.DeletedAt is not null:
                    return (WriteResult.Done, null);
                case "insert" or "update" when entry.GoogleEventId is not null:       // (an insert whose id arrived meanwhile: the sync found the event, so it is updated, not made twice)
                {
                    var ev = await access.RunAsync(row.UserId, t => client.UpdateEvent(t, own.GoogleId, entry.GoogleEventId, Body(entry, zone, patch: true), entry.GoogleEtag, zone, ct), ct);
                    await entries.SetSentAsync(entry.Id, ev.Id, ev.Etag, ev.Updated, ct);
                    return (WriteResult.Done, null);
                }
                default:                                       // insert, or an update of an entry that never got an id
                {
                    inserting = true;
                    var id = GoogleClient.EventId(entry.Id);
                    GoogleEvent ev;
                    try { ev = await access.RunAsync(row.UserId, t => client.InsertEvent(t, own.GoogleId, id, Body(entry, zone), zone, ct), ct); }
                    catch (GoogleException e) when (e.Failure == GoogleFailure.Duplicate)
                    {
                        inserting = false;          // a 404 below is the event or the calendar, to be told apart
                        // F1: this insert was made before and its answer was lost: the event is there. It is read, then brought to what the entry is now (a deleted one is made again).
                        var there = await access.RunAsync(row.UserId, t => client.GetEventAsync(t, own.GoogleId, id, zone, ct), ct);
                        var body = Body(entry, zone, patch: true);
                        body["status"] = "confirmed";
                        ev = await access.RunAsync(row.UserId, t => client.UpdateEvent(t, own.GoogleId, id, body, there.Cancelled ? null : there.Etag, zone, ct), ct);
                    }
                    await entries.SetSentAsync(entry.Id, ev.Id, ev.Etag, ev.Updated, ct);
                    return (WriteResult.Done, null);
                }
            }
        }
        catch (GoogleException e) { return await ResultOfAsync(e, row, own.GoogleId, inserting, ct); }
    }

    /// <summary>What a failed call means for the row. A 404 of an insert, or of an update with the own calendar gone from the list, is <see cref="WriteResult.OwnGone"/>; a 404 of one event is a conflict (the read decides).</summary>
    private async Task<(WriteResult, string?)> ResultOfAsync(GoogleException e, OutboxRow row, string calendarId, bool inserting, CancellationToken ct)
    {
        switch (e.Failure)
        {
            case GoogleFailure.NotConnected: return (WriteResult.Retry, "no_token");
            case GoogleFailure.NotFound or GoogleFailure.Gone when row.Op == "delete": return (WriteResult.Done, null);
            case GoogleFailure.NotFound when inserting: return (WriteResult.OwnGone, "NotFound");            // an insert has no event that could be missing: the calendar is
            case GoogleFailure.NotFound:
                try { if (!await access.RunAsync(row.UserId, t => client.CalendarExistsAsync(t, calendarId, ct), ct)) return (WriteResult.OwnGone, "NotFound"); }
                catch (GoogleException other) { return (WriteResult.Retry, other.Failure.ToString()); }
                return (WriteResult.Conflict, "NotFound");
            case GoogleFailure.PreconditionFailed or GoogleFailure.Gone: return (WriteResult.Conflict, e.Failure.ToString());
            case GoogleFailure.Forbidden: return (WriteResult.Refused, "refused");
            default: return (WriteResult.Retry, e.Failure.ToString());
        }
    }

    private static System.Text.Json.Nodes.JsonObject Body(EntryRow e, TimeZoneInfo zone, bool patch = false) => EventJson.Body(e.Id, e.Title, e.StartsAt, e.EndsAt, e.AllDay, e.Busy, zone, e.Zone, new EntryExtras(e.Location, e.Notes, e.Color, e.Recur, e.Exdates ?? [], e.Reminders ?? [], e.GoogleColor, e.RemindDefault), patch);

    public static TimeZoneInfo Zone(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var z) ? z : TimeZoneInfo.Utc;

    /// <summary>The wait before the next try: 2^n seconds with a little jitter, at most 10 minutes (the cap of ARCHITECTURE.md 3.6).</summary>
    public static TimeSpan Backoff(int attempts, Random? rng = null) =>
        TimeSpan.FromSeconds(Math.Min(Math.Pow(2, Math.Min(attempts, 10)), 600) + (rng ?? Random.Shared).NextDouble());
}

using Calendar.Entries;

namespace Calendar.Google;

public enum WriteResult { Done, Retry, Conflict, Refused }

/// <summary>
/// THE write path to Google (ARCHITECTURE.md 2.2). It takes an outbox row, finds the person's own calendar in the database and writes the entry there.
/// There is no parameter for a calendar id: an entry of a read calendar (or of any calendar but the own one) is refused here and cannot reach Google.
/// </summary>
public sealed class GoogleWriter(GoogleStore store, GoogleAccess access, GoogleClient client, EntryStore entries)
{
    public async Task<(WriteResult Result, string? Code)> SendAsync(OutboxRow row, CancellationToken ct)
    {
        var entry = await entries.FindAsync(row.UserId, row.EntryId, ct);
        if (entry is null) return (WriteResult.Refused, "entry_gone");
        var own = await store.OwnCalendarAsync(row.UserId, ct);
        if (own is null) return (WriteResult.Retry, "no_own_calendar");
        if (entry.Readonly || entry.CalendarId != own.Id) return (WriteResult.Refused, "not_own_calendar");

        // the token is the base's (GoogleAccess): fresh, refreshed when due, and a 401 is told to the base, which may end the connection (needs_reconnect)
        var zone = Zone(entry.Zone);
        try
        {
            switch (row.Op)
            {
                case "delete":
                    if (entry.GoogleEventId is not null) await access.RunAsync(row.UserId, t => client.DeleteEvent(t, own.GoogleId, entry.GoogleEventId, ct), ct);
                    return (WriteResult.Done, null);
                case "insert" or "update" when entry.DeletedAt is not null:
                    return (WriteResult.Done, null);
                case "update" when entry.GoogleEventId is not null:
                {
                    var ev = await access.RunAsync(row.UserId, t => client.UpdateEvent(t, own.GoogleId, entry.GoogleEventId, Body(entry, zone), entry.GoogleEtag, zone, ct), ct);
                    await entries.SetSentAsync(entry.Id, ev.Id, ev.Etag, ev.Updated, ct);
                    return (WriteResult.Done, null);
                }
                case "insert" when entry.GoogleEventId is not null:       // an id arrived meanwhile (the sync found the event): it is there already, so it is updated, not made twice
                {
                    var ev = await access.RunAsync(row.UserId, t => client.UpdateEvent(t, own.GoogleId, entry.GoogleEventId, Body(entry, zone), entry.GoogleEtag, zone, ct), ct);
                    await entries.SetSentAsync(entry.Id, ev.Id, ev.Etag, ev.Updated, ct);
                    return (WriteResult.Done, null);
                }
                default:                                       // insert, or an update of an entry that never got an id
                {
                    var ev = await access.RunAsync(row.UserId, t => client.InsertEvent(t, own.GoogleId, Body(entry, zone), zone, ct), ct);
                    await entries.SetSentAsync(entry.Id, ev.Id, ev.Etag, ev.Updated, ct);
                    return (WriteResult.Done, null);
                }
            }
        }
        catch (GoogleException e) when (e.Failure == GoogleFailure.NotConnected) { return (WriteResult.Retry, "no_token"); }
        catch (GoogleException e) when (row.Op == "delete" && e.Failure is GoogleFailure.NotFound or GoogleFailure.Gone) { return (WriteResult.Done, null); }
        catch (GoogleException e) when (e.Failure is GoogleFailure.PreconditionFailed or GoogleFailure.NotFound or GoogleFailure.Gone) { return (WriteResult.Conflict, e.Failure.ToString()); }
        catch (GoogleException e) when (e.Failure == GoogleFailure.Forbidden) { return (WriteResult.Refused, "refused"); }
        catch (GoogleException e) { return (WriteResult.Retry, e.Failure.ToString()); }
    }

    private static System.Text.Json.Nodes.JsonObject Body(EntryRow e, TimeZoneInfo zone) => EventJson.Body(e.Id, e.Title, e.StartsAt, e.EndsAt, e.AllDay, e.Busy, zone, e.Zone, new EntryExtras(e.Location, e.Notes, e.Color, e.Recur, e.Exdates ?? [], e.RemindMinutes, e.GoogleColor, e.RemindDefault));

    public static TimeZoneInfo Zone(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var z) ? z : TimeZoneInfo.Utc;

    /// <summary>The wait before the next try: 2^n seconds with a little jitter, at most 10 minutes (the cap of ARCHITECTURE.md 3.6).</summary>
    public static TimeSpan Backoff(int attempts, Random? rng = null) =>
        TimeSpan.FromSeconds(Math.Min(Math.Pow(2, Math.Min(attempts, 10)), 600) + (rng ?? Random.Shared).NextDouble());
}

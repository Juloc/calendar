using System.Text.Json;
using System.Text.Json.Nodes;
using Calendar.Entries;

namespace Calendar.Google;

/// <summary>OwnGone: the own calendar itself is gone at Google (not one event); the caller backs off and does not try the other rows (F6).</summary>
public enum WriteResult { Done, Retry, Conflict, Refused, OwnGone }

/// <summary>
/// THE write path to Google (ARCHITECTURE.md 2.2). It takes an outbox row, finds the entry's calendar among the person's rows and writes there, and only in one of two cases: the app made that calendar (the person's own one, the AI's, one the
/// person made in the app), or it is a Google calendar of the person's own (role "owner" and data owner), the right was granted and the person's switch is on. There is no parameter for a calendar id: an entry of any other calendar is refused
/// here and cannot reach Google. Every rule of the second case is asked again here, of the row and of the event as Google holds it right before the write.
/// </summary>
public sealed class GoogleWriter(GoogleStore store, GoogleAccess access, GoogleClient client, EntryStore entries)
{
    public async Task<(WriteResult Result, string? Code)> SendAsync(OutboxRow row, CancellationToken ct)
    {
        var entry = await entries.FindAsync(row.UserId, row.EntryId, ct);
        if (entry is null) return (WriteResult.Refused, "entry_gone");
        var calendar = entry.CalendarId is { } calendarId ? await store.FindCalendarAsync(row.UserId, calendarId, ct) : null;          // this person's row (DATA-03)
        var write = GoogleWrite.From(row.Google);
        if (entry.Readonly)
            return calendar is { IsOwn: false } && write is not null ? await TheirsAsync(row, entry, calendar, write, ct) : (WriteResult.Refused, "not_own_calendar");
        if (calendar is not { IsOwn: true }) return (WriteResult.Refused, "not_own_calendar");
        if (write is { Kind: GoogleWrite.SplitOwn, Old: { } old })
        {
            // this and all following, in one step: first the series that ends (as it is here now), then the new one. Both can be sent again after a crash between them.
            if (await entries.FindAsync(row.UserId, old, ct) is { Readonly: false, DeletedAt: null } before && before.CalendarId == entry.CalendarId)
            {
                // Google's version of the old series won meanwhile (it does not end any more): the new one would double its dates
                if (before.Recur is null || !before.Recur.Contains("UNTIL=", StringComparison.Ordinal))
                {
                    await entries.GiveUpAsync(row, "google_won", ct);
                    return (WriteResult.Done, null);
                }
                var first = await AppAsync(new OutboxRow(before.Id, row.UserId, before.GoogleEventId is null ? "insert" : "update", row.Attempts), before, calendar, write with { Kind = GoogleWrite.Own }, ct);
                if (first.Result != WriteResult.Done) return first;
            }
            return await AppAsync(row, entry, calendar, write with { Kind = GoogleWrite.Own }, ct);
        }
        return await AppAsync(row, entry, calendar, write, ct);
    }

    // ---------- the calendars the app made ----------

    private async Task<(WriteResult Result, string? Code)> AppAsync(OutboxRow row, EntryRow entry, CalendarRow own, GoogleWrite? write, CancellationToken ct)
    {
        // the token is the base's (GoogleAccess): fresh, refreshed when due, and a 401 is told to the base, which may end the connection (needs_reconnect)
        var zone = Zone(entry.Zone);
        var inserting = false;
        var send = write?.Notify ?? GoogleClient.Silent;
        // rule E: an entry with guests is deleted only after the person said whether they are told, and never by the AI
        if (entry.Guests > 0 && (write?.By == "ai" || write?.Notify is null && row.Op == "delete")) return (WriteResult.Refused, "has_guests");
        try
        {
            // the entry moved here from another calendar: its event is taken out of that one first (again and again is harmless)
            foreach (var gone in row.Removals is null ? [] : JsonSerializer.Deserialize<List<Removal>>(row.Removals)!)
            {
                if (await store.FindCalendarAsync(row.UserId, gone.C, ct) is not { IsOwn: true } left) continue;
                try { await access.RunAsync(row.UserId, t => client.DeleteEvent(t, left.GoogleId, gone.E, ct), ct); }
                catch (GoogleException e) when (e.Failure is GoogleFailure.NotFound or GoogleFailure.Gone) { /* not there (any more) */ }
            }
            switch (row.Op)
            {
                case "delete":
                    if (entry.GoogleEventId is not null) await access.RunAsync(row.UserId, t => client.DeleteEvent(t, own.GoogleId, entry.GoogleEventId, ct, send), ct);
                    return (WriteResult.Done, null);
                case "insert" or "update" when entry.DeletedAt is not null:
                    return (WriteResult.Done, null);
                case "insert" or "update" when entry.GoogleEventId is not null:       // (an insert whose id arrived meanwhile: the sync found the event, so it is updated, not made twice)
                {
                    var body = Body(entry, zone, patch: true);
                    if (entry.Guests > 0 && write?.Notify is null && await ToldAsync(row.UserId, own.GoogleId, entry.GoogleEventId, body, ct)) return (WriteResult.Refused, "ask_guests");
                    GoogleEvent ev;
                    try { ev = await access.RunAsync(row.UserId, t => client.UpdateEvent(t, own.GoogleId, entry.GoogleEventId, body, entry.GoogleEtag, zone, ct, send), ct); }
                    catch (GoogleException e) when (e.Failure == GoogleFailure.PreconditionFailed)
                    {
                        // the version moved on: when the event holds exactly what is sent, this change was made before and its answer was lost
                        if (await RawAsync(row.UserId, own.GoogleId, entry.GoogleEventId, ct) is not { } there || !EventBody.Holds(there, body)) throw;
                        ev = EventJson.Parse(there, zone);
                    }
                    await entries.SetSentAsync(entry.Id, ev.Id, ev.Etag, ev.Updated, ct);
                    return (WriteResult.Done, null);
                }
                default:                                       // insert, or an update of an entry that never got an id
                {
                    inserting = true;
                    var id = GoogleClient.EventId(entry.Id);
                    GoogleEvent ev;
                    try { ev = await access.RunAsync(row.UserId, t => client.InsertEvent(t, own.GoogleId, id, Body(entry, zone), zone, ct, send), ct); }
                    catch (GoogleException e) when (e.Failure == GoogleFailure.Duplicate)
                    {
                        inserting = false;          // a 404 below is the event or the calendar, to be told apart
                        // F1: this insert was made before and its answer was lost: the event is there. It is read, then brought to what the entry is now (a deleted one is made again).
                        var there = await access.RunAsync(row.UserId, t => client.GetEventAsync(t, own.GoogleId, id, zone, ct), ct);
                        var body = Body(entry, zone, patch: true);
                        body["status"] = "confirmed";
                        ev = await access.RunAsync(row.UserId, t => client.UpdateEvent(t, own.GoogleId, id, body, there.Cancelled ? null : there.Etag, zone, ct, send), ct);
                    }
                    await entries.SetSentAsync(entry.Id, ev.Id, ev.Etag, ev.Updated, ct);
                    return (WriteResult.Done, null);
                }
            }
        }
        catch (GoogleException e) { return await ResultOfAsync(e, row, own.GoogleId, inserting, ct); }
    }

    /// <summary>Whether a PATCH of the app's own path would change what guests hear of (title, time, place).</summary>
    private async Task<bool> ToldAsync(Guid userId, string calendarId, string eventId, JsonObject body, CancellationToken ct)
    {
        if (await RawAsync(userId, calendarId, eventId, ct) is not { } there) return false;
        var told = new JsonObject();
        foreach (var name in new[] { "summary", "start", "end", "location", "recurrence" }) if (body[name] is { } v) told[name] = v.DeepClone();
        return !EventBody.Holds(there, told);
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

    // ---------- the person's own Google calendars (rules A to F) ----------

    /// <summary>A write that may not or cannot happen, said by the steps below.</summary>
    private sealed class Stop(WriteResult result, string code) : Exception(code)
    {
        public WriteResult Result { get; } = result;
    }

    private static Stop Changed() => new(WriteResult.Conflict, "changed");
    private static Stop Refuse(string code) => new(WriteResult.Refused, code);

    /// <summary>Where one write goes: the person, the calendar, what was asked and who is told.</summary>
    private sealed record Target(Guid User, string Calendar, GoogleWrite Write, TimeZoneInfo Zone, CancellationToken Ct)
    {
        public string Send => Write.Notify ?? GoogleClient.Silent;
    }

    private async Task<(WriteResult, string?)> TheirsAsync(OutboxRow row, EntryRow entry, CalendarRow calendar, GoogleWrite write, CancellationToken ct)
    {
        // rules A to C again, of the rows as they are now: theirs, the right granted, their switch, and for the AI its own switch on top of "everything"
        if (calendar is not { Owned: true, AppEdit: true, MayWrite: true, Chosen: true } || entry.GFixed is not null || write.By == "ai" && calendar is not { AiEdit: true, AiVisibility: "all" })
            return (WriteResult.Refused, "not_allowed");
        var at = new Target(row.UserId, calendar.GoogleId, write, Zone(entry.Zone), ct);
        var id = entry.GoogleEventId ?? GoogleClient.EventId(entry.Id);
        try
        {
            switch (write.Kind)
            {
                case GoogleWrite.Insert:
                    var made = await InsertOnceAsync(at, GoogleClient.EventId(entry.Id), EventBody.New(entry, GoogleClient.EventId(entry.Id), at.Zone));
                    await entries.SetSentAsync(entry.Id, made.Id, made.Etag, made.Updated, ct);
                    await WrittenAsync(at, made.Etag, null);
                    if (entry.Recur is not null) await entries.RereadAsync(row.UserId, calendar.Id, ct);          // Google keeps the series: its dates come with the next read
                    break;
                case GoogleWrite.Patch:
                    await PatchAsync(at, entry, id);
                    break;
                case GoogleWrite.Delete:
                    await DeleteAsync(at, id, entry.GoogleEventId is null ? null : entry.GoogleEtag ?? "");
                    break;
                case GoogleWrite.Restore:
                    await RestoreAsync(at, entry, id);
                    break;
                case GoogleWrite.Series or GoogleWrite.SeriesDelete or GoogleWrite.SeriesRestore or GoogleWrite.Split or GoogleWrite.Unsplit:
                    await SeriesAsync(at, entry);
                    await entries.RereadAsync(row.UserId, calendar.Id, ct);
                    break;
                default: return (WriteResult.Refused, "unknown");
            }
            return (WriteResult.Done, null);
        }
        catch (Stop s) { return (s.Result, s.Message); }
        catch (GoogleException e)
        {
            return e.Failure switch
            {
                GoogleFailure.NotConnected => (WriteResult.Retry, "no_token"),
                GoogleFailure.NotFound when write.Kind == GoogleWrite.Insert => (WriteResult.Refused, "refused"),          // the calendar is not there
                GoogleFailure.PreconditionFailed or GoogleFailure.Gone or GoogleFailure.NotFound or GoogleFailure.Duplicate => (WriteResult.Conflict, e.Failure.ToString()),
                GoogleFailure.Forbidden or GoogleFailure.Other => (WriteResult.Refused, "refused"),          // asking again would be answered the same
                _ => (WriteResult.Retry, e.Failure.ToString()),
            };
        }
    }

    private static bool Cancelled(JsonElement e) => e.TryGetProperty("status", out var s) && s.GetString() == "cancelled";
    private static string? Etag(JsonElement e) => e.TryGetProperty("etag", out var t) ? t.GetString() : null;

    private Task<JsonElement?> RawAsync(Guid user, string calendar, string eventId, CancellationToken ct) =>
        access.RunAsync(user, t => client.GetRawAsync(t, calendar, eventId, ct), ct);

    private Task<JsonElement?> GetAsync(Target at, string eventId) => RawAsync(at.User, at.Calendar, eventId, at.Ct);

    /// <summary>The event as it is, when it is there and not deleted; else the write stops as a conflict.</summary>
    private async Task<JsonElement> AliveAsync(Target at, string eventId) =>
        await GetAsync(at, eventId) is { } e && !Cancelled(e) ? e : throw Changed();

    private Task<GoogleEvent> PatchRawAsync(Target at, string eventId, JsonObject body, string? etag) =>
        access.RunAsync(at.User, t => client.PatchEvent(t, at.Calendar, eventId, body, etag, at.Send, at.Zone, at.Ct), at.Ct);

    /// <summary>Rules C and E, of the event as Google holds it now.</summary>
    private static void Allowed(Target at, JsonElement current, bool tells)
    {
        var (notTheirs, guests) = WriteRules.Facts(current);
        if (notTheirs is not null) throw Refuse("fixed");
        if (guests > 0 && at.Write.By == "ai") throw Refuse("has_guests");
        if (guests > 0 && tells && at.Write.Notify is null) throw Refuse("ask_guests");          // no answer, no write
    }

    /// <summary>An insert under an id of the app: sent twice it makes one event.</summary>
    private async Task<GoogleEvent> InsertOnceAsync(Target at, string id, JsonObject body)
    {
        try { return await access.RunAsync(at.User, t => client.InsertEvent(t, at.Calendar, id, body, at.Zone, at.Ct, at.Send), at.Ct); }
        catch (GoogleException e) when (e.Failure == GoogleFailure.Duplicate)
        {
            var there = await GetAsync(at, id) ?? throw Changed();
            if (!Cancelled(there)) return EventJson.Parse(there, at.Zone);          // made before, its answer was lost
            var again = (JsonObject)body.DeepClone();
            again.Remove("id");
            again["status"] = "confirmed";
            return await PatchRawAsync(at, id, again, Etag(there));
        }
    }

    private Task WrittenAsync(Target at, string? etag, string? newEtag) =>
        at.Write.Change is { } change ? entries.SetWrittenAsync(at.User, change, etag, newEtag, at.Ct) : Task.CompletedTask;

    /// <summary>Rule D: only the changed fields, on the version that was read; a newer one at Google is never overwritten.</summary>
    private async Task PatchAsync(Target at, EntryRow entry, string id)
    {
        var current = await AliveAsync(at, id);
        var fields = at.Write.Fields;
        var body = EventBody.Changed(entry, fields, at.Zone);
        if (Etag(current) != entry.GoogleEtag)
        {
            if (!EventBody.Holds(current, body)) throw Changed();
            var made = EventJson.Parse(current, at.Zone);          // made before, its answer was lost
            await entries.SetSentAsync(entry.Id, made.Id, made.Etag, made.Updated, at.Ct);
            return;
        }
        Allowed(at, current, EventBody.Tells(fields));
        if (!EventBody.SeenWhole(current, fields)) throw Refuse("too_long");
        if (!EventBody.KeepOtherReminders(body, current)) throw Refuse("reminders");
        if (body.Count == 0) return;
        var ev = await PatchRawAsync(at, id, body, Etag(current));
        await entries.SetSentAsync(entry.Id, ev.Id, ev.Etag, ev.Updated, at.Ct);
    }

    /// <param name="read">The version of the event that was read (null: the event was never read, it is one the app sent and whose answer may be lost).</param>
    private async Task DeleteAsync(Target at, string id, string? read)
    {
        if (await GetAsync(at, id) is not { } current || Cancelled(current)) return;          // gone already
        if (read is not null && Etag(current) != read) throw Changed();
        Allowed(at, current, tells: true);
        try { await access.RunAsync(at.User, t => client.DeleteEvent(t, at.Calendar, id, at.Ct, at.Send, Etag(current)), at.Ct); }
        catch (GoogleException e) when (e.Failure is GoogleFailure.NotFound or GoogleFailure.Gone) { /* gone meanwhile */ }
    }

    /// <summary>A deleted event is confirmed again; when Google does not do that any more, a new event with the same content is made (without guests, and the person is told).</summary>
    private async Task RestoreAsync(Target at, EntryRow entry, string id)
    {
        var current = await GetAsync(at, id);
        if (current is { } alive && !Cancelled(alive))
        {
            var found = EventJson.Parse(alive, at.Zone);
            await entries.SetSentAsync(entry.Id, found.Id, found.Etag, found.Updated, at.Ct);
            return;
        }
        GoogleEvent? back = null;
        if (current is { } gone)
        {
            try { back = await PatchRawAsync(at, id, new JsonObject { ["status"] = "confirmed" }, Etag(gone)); }
            catch (GoogleException e) when (e.Failure is GoogleFailure.Forbidden or GoogleFailure.NotFound or GoogleFailure.Gone or GoogleFailure.Other) { /* made new below */ }
        }
        if (back is null)
        {
            var newId = id + "r";          // 'r' is one of the letters Google allows in an id; the same restore makes one event
            back = await InsertOnceAsync(at, newId, EventBody.New(entry, newId, at.Zone));
            await entries.AddNoticeAsync(at.User, entry.Id, "remade", new { title = entry.Title }, at.Ct);
        }
        await entries.SetSentAsync(entry.Id, back.Id, back.Etag, back.Updated, at.Ct);
        if (at.Write.Fields.Length > 0 && EventBody.Changed(entry, at.Write.Fields, at.Zone) is { Count: > 0 } body)
        {
            var ev = await PatchRawAsync(at, back.Id, body, back.Etag);
            await entries.SetSentAsync(entry.Id, ev.Id, ev.Etag, ev.Updated, at.Ct);
        }
    }

    /// <summary>The steps of a whole series or of "this and all following" (rule F). Each can be sent again: what was done already is seen and left out.</summary>
    private async Task SeriesAsync(Target at, EntryRow entry)
    {
        var w = at.Write;
        var master = w.Target ?? throw Refuse("unknown");
        switch (w.Kind)
        {
            case GoogleWrite.Series:
            {
                var current = await AliveAsync(at, master);
                if (EventBody.Holds(current, w.Body!)) return;
                if (Etag(current) != w.Etag) throw Changed();
                Allowed(at, current, EventBody.Tells(w.Fields));
                var ev = await PatchRawAsync(at, master, (JsonObject)w.Body!.DeepClone(), Etag(current));
                await WrittenAsync(at, ev.Etag, null);
                return;
            }
            case GoogleWrite.SeriesDelete:
                await DeleteAsync(at, master, w.Etag ?? "");
                return;
            case GoogleWrite.SeriesRestore:
            {
                var current = await GetAsync(at, master);
                if (current is { } alive && !Cancelled(alive)) return;
                if (current is { } gone)
                {
                    try
                    {
                        var ev = await PatchRawAsync(at, master, new JsonObject { ["status"] = "confirmed" }, Etag(gone));
                        await WrittenAsync(at, ev.Etag, null);
                        return;
                    }
                    catch (GoogleException e) when (e.Failure is GoogleFailure.Forbidden or GoogleFailure.NotFound or GoogleFailure.Gone or GoogleFailure.Other) { /* made new below */ }
                }
                var copy = (JsonObject)w.New!.DeepClone();
                copy["id"] = master + "r";
                await InsertOnceAsync(at, master + "r", copy);
                await entries.AddNoticeAsync(at.User, entry.Id, "remade", new { title = entry.Title }, at.Ct);
                return;
            }
            case GoogleWrite.Split:
            {
                var current = await AliveAsync(at, master);
                if (!EventBody.Holds(current, w.Body!))
                {
                    if (Etag(current) != w.Etag) throw Changed();
                    Allowed(at, current, tells: true);
                    // a new event could not take these along: they would be lost from all following dates
                    if (w.New is not null && SeriesRules.CannotSplit(current) is not null) throw Refuse("cannot_split");
                    var ended = await PatchRawAsync(at, master, (JsonObject)w.Body!.DeepClone(), Etag(current));
                    await WrittenAsync(at, ended.Etag, null);
                }
                else await WrittenAsync(at, Etag(current), null);
                if (w.New is null) return;          // "delete this and all following": the series just ends earlier
                try
                {
                    var next = await InsertOnceAsync(at, w.NewId!, (JsonObject)w.New.DeepClone());
                    await WrittenAsync(at, null, next.Etag);
                }
                catch (GoogleException e) when (e.Failure is GoogleFailure.Forbidden or GoogleFailure.Other)
                {
                    await PatchRawAsync(at, master, (JsonObject)w.Back!.DeepClone(), null);          // the new series was refused for good: the old one is whole again
                    throw Refuse("refused");
                }
                return;
            }
            case GoogleWrite.Unsplit:
            {
                var current = await AliveAsync(at, master);
                JsonElement? next = w.NewId is not null && await GetAsync(at, w.NewId) is { } n && !Cancelled(n) ? n : null;
                var whole = EventBody.Holds(current, w.Back!);
                // both are checked before anything is written: taken back only while both are as the split left them
                if (!whole && Etag(current) != w.Etag) throw Changed();
                if (next is { } there && w.NewEtag is not null && Etag(there) != w.NewEtag) throw Changed();
                if (!whole)
                {
                    Allowed(at, current, tells: true);
                    await PatchRawAsync(at, master, (JsonObject)w.Back!.DeepClone(), Etag(current));
                }
                if (next is { } added) await DeleteAsync(at, w.NewId!, Etag(added));
                return;
            }
        }
    }

    private static JsonObject Body(EntryRow e, TimeZoneInfo zone, bool patch = false) => EventJson.Body(e.Id, e.Title, e.StartsAt, e.EndsAt, e.AllDay, e.Busy, zone, e.Zone, new EntryExtras(e.Location, e.Notes, e.Color, e.Recur, e.Exdates ?? [], e.Reminders ?? [], e.GoogleColor, e.RemindDefault), patch);

    public static TimeZoneInfo Zone(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var z) ? z : TimeZoneInfo.Utc;

    /// <summary>The wait before the next try: 2^n seconds with a little jitter, at most 10 minutes (the cap of ARCHITECTURE.md 3.6).</summary>
    public static TimeSpan Backoff(int attempts, Random? rng = null) =>
        TimeSpan.FromSeconds(Math.Min(Math.Pow(2, Math.Min(attempts, 10)), 600) + (rng ?? Random.Shared).NextDouble());
}

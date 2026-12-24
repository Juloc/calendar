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
    /// <summary>The code of a row that is not to be tried now: it changed since it was read, or it waits for another row. No failed try.</summary>
    public const string Waits = "waits";

    public async Task<(WriteResult Result, string? Code)> SendAsync(OutboxRow row, CancellationToken ct)
    {
        var entry = await entries.FindAsync(row.UserId, row.EntryId, ct);
        if (entry is null) return (WriteResult.Refused, "entry_gone");
        var calendar = entry.CalendarId is { } calendarId ? await store.FindCalendarAsync(row.UserId, calendarId, ct) : null;          // this person's row (DATA-03)
        var write = GoogleWrite.From(row.Google);
        if (entry.Readonly)
            return calendar is { IsOwn: false } && write is not null ? await TheirsAsync(row, entry, calendar, write, ct) : (WriteResult.Refused, "not_own_calendar");
        if (calendar is not { IsOwn: true }) return (WriteResult.Refused, "not_own_calendar");
        if (calendar.AccountId is null) return (WriteResult.Retry, "no_token");
        if (write?.Old is { } old)
        {
            // this and all following: the series that ends is at Google before the new one is made
            if (await entries.WaitingAsync(row.UserId, old, ct) is not null) return (WriteResult.Retry, Waits);
            // Google's version of the old series won meanwhile (it does not end any more): the new one would double its dates
            if (entry.DeletedAt is null && await entries.FindAsync(row.UserId, old, ct) is { Readonly: false, DeletedAt: null } before && before.CalendarId == entry.CalendarId
                && (before.Recur is null || !before.Recur.Contains("UNTIL=", StringComparison.Ordinal)))
                return (WriteResult.Conflict, "changed");
        }
        // the events the entry left: those in the same account are removed before it is written (as ever); those in ANOTHER account only after it stands in its new calendar, by that account's own round, so the entry is never gone at both ends
        List<Removal> removals = row.Removals is null ? [] : JsonSerializer.Deserialize<List<Removal>>(row.Removals)!;
        List<Removal> here = [], elsewhere = [];
        foreach (var gone in removals)
        {
            var left = await store.FindCalendarAsync(row.UserId, gone.C, ct);
            if (left is { IsOwn: true } && left.AccountId == calendar.AccountId) here.Add(gone);
            // a calendar of an account that is disconnected: its event waits for the reconnect. One that was deleted took its events with it
            else if (left is { IsOwn: true } || left is null && await store.IsKeptCalendarAsync(row.UserId, gone.C, ct)) elsewhere.Add(gone);
        }
        var done = await AppAsync(row, entry, calendar, write, removals, here, elsewhere.Count > 0, ct);
        if (done.Result == WriteResult.Done && elsewhere.Count > 0) await entries.DeferRemovalsAsync(row, elsewhere, entry.Guests > 0 ? write?.Notify : null, ct);
        return done;
    }

    /// <summary>
    /// Takes an event out of a calendar of the app that its entry left for a calendar of ANOTHER account (it stands there already). The calendar is the person's row and the account that row's. Null when the event is gone (also: it was gone before),
    /// else what failed.
    /// </summary>
    public async Task<GoogleFailure?> RemoveAsync(AccountKey account, DueRemoval gone, CancellationToken ct)
    {
        try { await access.RunAsync(account, t => client.DeleteEvent(t, gone.Google, gone.Event, ct, gone.Notify ?? GoogleClient.Silent), ct); }
        catch (GoogleException e) when (e.Failure is GoogleFailure.NotFound or GoogleFailure.Gone) { /* not there (any more) */ }
        catch (GoogleException e) { return e.Failure; }
        return null;
    }

    /// <summary>
    /// Keeps the event an entry left current while the calendar it moved to cannot take it: it never stands at an old time. Nothing happens when the event is gone, holds the values already, or somebody changed it at Google in that moment.
    /// Guests are told only as the person chose, and the AI writes only where it may. Null when done, else what failed (tried again).
    /// </summary>
    public async Task<GoogleFailure?> FollowAsync(AccountKey account, DueFollow due, CancellationToken ct)
    {
        var entry = await entries.FindAsync(account.UserId, due.EntryId, ct);
        var calendar = await store.FindCalendarAsync(account.UserId, due.Calendar, ct);
        if (entry is null || calendar is not { IsOwn: true } || calendar.AccountId != account.Id || due.By == GoogleWrite.Ai && calendar is { IsAi: false, AiEdit: false }) return null;
        try
        {
            if (await RawAsync(account, calendar.GoogleId, due.Event, ct) is not { } there || Cancelled(there)) return null;
            var zone = Zone(entry.Zone);
            var body = Body(entry, zone, patch: true);
            var held = (JsonObject)body.DeepClone();
            held.Remove("extendedProperties");
            if (EventBody.Holds(there, held)) return null;
            var heard = WriteRules.Facts(there).Guests > 0 && Told(there, body);
            if (heard && (due.Notify is null || due.By == GoogleWrite.Ai)) return null;
            await access.RunAsync(account, t => client.PatchEvent(t, calendar.GoogleId, due.Event, body, Etag(there), heard ? due.Notify! : GoogleClient.Silent, zone, ct), ct);
        }
        catch (GoogleException e) when (e.Failure is GoogleFailure.NotFound or GoogleFailure.Gone or GoogleFailure.PreconditionFailed) { /* gone or changed at Google meanwhile: what happened there stands */ }
        catch (GoogleException e) { return e.Failure; }
        return null;
    }

    /// <summary>What this row tried so far (<see cref="Sent"/>), and the note of the next try, made before the call.</summary>
    private sealed class Attempt(EntryStore entries, OutboxRow row, Guid calendar)
    {
        private Sent _sent = Sent.From(row.Sent) ?? new Sent();

        public bool Tried(string id) => _sent.Tried(calendar, id);
        public bool Left(string id, string state) => _sent.Left(calendar, id, state);
        public bool Any => _sent.Cal == calendar;

        /// <summary>The event was looked at: it is <paramref name="now"/>, and what is sent next leaves it <paramref name="after"/>.</summary>
        public Task SeenAsync(string id, string now, string after, CancellationToken ct) => SaveAsync(Sent.Seen(calendar, id, now, after), ct);

        /// <summary>A new event sent without a look first (the id makes it one, however often it is sent).</summary>
        public Task BlindAsync(string id, string after, CancellationToken ct) => SaveAsync(_sent.Blind(calendar, id, after), ct);

        /// <summary>An event taken out of the calendar the entry left, noted only while nothing was tried in the calendar it is in now: should it move back, its deletion was the app's.</summary>
        public Task LeftBehindAsync(Guid from, string id, CancellationToken ct) => Any ? Task.CompletedTask : entries.RecordAsync(row.UserId, row.EntryId, new Sent(from, id, [EventState.Cancelled]).ToJson(), ct);

        private Task SaveAsync(Sent sent, CancellationToken ct)
        {
            _sent = sent;
            return entries.RecordAsync(row.UserId, row.EntryId, sent.ToJson(), ct);
        }
    }

    private async Task<(WriteResult, string?)> KeepPersonsAsync(OutboxRow row, CancellationToken ct)
    {
        await entries.TakeBackAiAsync(row.UserId, row.EntryId, ct);
        return (WriteResult.Retry, Waits);          // the row is the person's now and has a new version: this try decides nothing
    }

    // ---------- the calendars the app made ----------

    private async Task<(WriteResult Result, string? Code)> AppAsync(OutboxRow row, EntryRow entry, CalendarRow own, GoogleWrite? write, List<Removal> removals, List<Removal> here, bool leavesAccount, CancellationToken ct)
    {
        var account = new AccountKey(row.UserId, own.AccountId!.Value);          // the calendar row's own account, never one of a request
        // the token is the base's (GoogleAccess): fresh, refreshed when due, and a 401 is told to the base, which may end the connection (needs_reconnect)
        var zone = Zone(entry.Zone);
        var ai = write?.By == GoogleWrite.Ai;
        var send = write?.Notify ?? GoogleClient.Silent;
        var deleting = row.Op == "delete" || entry.DeletedAt is not null;
        // the AI writes into a calendar of the app only while the person's switch says so ("Plan" too; the AI's own is free)
        var closed = ai && !own.IsAi && !own.AiEdit;
        // nor out of one, by moving an entry away: the move is refused as a whole
        foreach (var from in ai ? removals : [])
            closed |= await store.FindCalendarAsync(row.UserId, from.C, ct) is { IsAi: false, AiEdit: false };
        // what of the person's waits with it is sent all the same
        if (write is { Mine: true } && ai && removals.Count == 0 && (closed || entry.Guests > 0)) return await KeepPersonsAsync(row, ct);
        if (closed) return (WriteResult.Refused, "not_allowed");
        // rule E: an entry with guests is deleted only after the person said whether they are told, and never written by the AI
        if (entry.Guests > 0 && (ai || write?.Notify is null && (deleting || leavesAccount))) return (WriteResult.Refused, "has_guests");
        if (!await entries.BeginAsync(row, ct)) return (WriteResult.Retry, Waits);
        var attempt = new Attempt(entries, row, own.Id);
        var inserting = false;
        var returning = write?.Home is { } home && home.C == own.Id && entry.GoogleEtag == "-";
        try
        {
            // the entry moved here from another calendar: its event is taken out of that one first (again and again is harmless)
            foreach (var gone in here)
            {
                if (await store.FindCalendarAsync(row.UserId, gone.C, ct) is not { IsOwn: true } left) continue;
                var source = await RawAsync(account, left.GoogleId, gone.E, ct);
                var alive = source is { } s && !Cancelled(s);
                // an event with guests is never deleted and made anew, which would drop them without a word
                if (alive && !deleting && WriteRules.Facts(source!.Value).Guests > 0)
                {
                    // the entry came back to the calendar this very event is in (it was made at Google, under an id of its own): it stays, and takes the entry's values
                    if (left.Id == own.Id)
                    {
                        await entries.MovedAsync(row.UserId, entry.Id, gone, own.Id, null, ct);
                        entry = entry with { GoogleEventId = gone.E, GoogleEtag = null };
                        continue;
                    }
                    // the person says whether the guests hear of the move; a move that was given up goes back without telling anybody
                    if (!returning && (ai || write?.Notify is null)) return (WriteResult.Refused, "ask_guests");
                    if (await RawAsync(account, own.GoogleId, gone.E, ct) is not { } held || Cancelled(held))
                    {
                        // events.move keeps the event and its guests
                        await attempt.SeenAsync(gone.E, EventState.Absent, EventState.Of(source), ct);
                        var moved = await access.RunAsync(account, t => client.MoveEvent(t, left.GoogleId, gone.E, own.GoogleId, returning ? GoogleClient.Silent : send, zone, ct), ct);
                        await entries.MovedAsync(row.UserId, entry.Id, gone, own.Id, moved.Etag, ct);
                        entry = entry with { GoogleEventId = gone.E, GoogleEtag = moved.Etag };
                        continue;
                    }
                    // that calendar holds an event under this id already: the one with the guests stays where it is
                    if (!returning) return (WriteResult.Refused, "refused");
                }
                // moved before and the answer was lost: it is here already, as it was moved (never an event that was here all along, or one changed at Google since)
                if (!alive && !deleting && attempt.Any && await RawAsync(account, own.GoogleId, gone.E, ct) is { } arrived && !Cancelled(arrived) && attempt.Left(gone.E, EventState.Of(arrived)))
                {
                    await entries.MovedAsync(row.UserId, entry.Id, gone, own.Id, Etag(arrived), ct);
                    entry = entry with { GoogleEventId = gone.E, GoogleEtag = Etag(arrived) };
                    continue;
                }
                await attempt.LeftBehindAsync(left.Id, gone.E, ct);
                if (!alive) continue;          // not there (any more)
                try { await access.RunAsync(account, t => client.DeleteEvent(t, left.GoogleId, gone.E, ct, WriteRules.Facts(source!.Value).Guests > 0 ? send : GoogleClient.Silent), ct); }
                catch (GoogleException e) when (e.Failure is GoogleFailure.NotFound or GoogleFailure.Gone) { /* gone meanwhile */ }
            }
            // a move that was given up and has not been made good yet: first the event stands where it was, then whatever else waits for the entry is written
            if (returning && !deleting)
            {
                inserting = true;          // a 404 of a new event below is the calendar
                var back = await ReturnAsync(account, row, entry, own, zone, ct);
                inserting = false;
                if (write!.Kind == GoogleWrite.Return)
                {
                    await entries.RereadAsync(row.UserId, own.Id, ct);
                    return (WriteResult.Done, null);
                }
                await entries.SetSentAsync(entry.Id, back.Id, back.Etag, back.Updated, ct, own.Id);
                entry = entry with { GoogleEventId = back.Id, GoogleEtag = back.Etag };
            }
            var id = entry.GoogleEventId ?? GoogleClient.EventId(entry.Id);
            if (deleting)
            {
                if (entry.GoogleEventId is null && row.Sent is null) return (WriteResult.Done, null);          // never begun: Google never heard of it
                if (await RawAsync(account, own.GoogleId, id, ct) is not { } current || Cancelled(current)) return (WriteResult.Done, null);
                await attempt.SeenAsync(id, EventState.Of(current), EventState.Cancelled, ct);
                await access.RunAsync(account, t => client.DeleteEvent(t, own.GoogleId, id, ct, WriteRules.Facts(current).Guests > 0 ? send : GoogleClient.Silent), ct);
                return (WriteResult.Done, null);
            }

            // the version the event had when it was last known, and whether nothing was tried under this id: then it is the app's to write
            var known = entry.GoogleEtag;
            var untried = known is null && !attempt.Tried(id);
            async Task<bool> InsertAsync()
            {
                var fresh = Body(entry, zone);
                await attempt.BlindAsync(id, EventState.After(null, fresh), ct);
                try
                {
                    var made = await access.RunAsync(account, t => client.InsertEvent(t, own.GoogleId, id, fresh, zone, ct), ct);
                    await entries.SetSentAsync(entry.Id, made.Id, made.Etag, made.Updated, ct, own.Id);
                    return true;
                }
                catch (GoogleException e) when (e.Failure == GoogleFailure.Duplicate) { return false; }          // made before: it is looked at
            }

            if (entry.GoogleEventId is null)
            {
                inserting = true;
                if (await InsertAsync()) return (WriteResult.Done, null);
                inserting = false;          // a 404 below is the event or the calendar, to be told apart
            }
            var body = Body(entry, zone, patch: true);
            var there = await RawAsync(account, own.GoogleId, id, ct);
            if (there is not { } found)
            {
                if (known is not null)
                    // an event that had a version is gone for good, or the calendar with it
                    return await access.RunAsync(account, t => client.CalendarExistsAsync(t, own.GoogleId, ct), ct) ? (WriteResult.Conflict, "NotFound") : (WriteResult.OwnGone, "NotFound");
                inserting = true;
                return await InsertAsync() ? (WriteResult.Done, null) : (WriteResult.Conflict, "changed");
            }
            if (Cancelled(found))
            {
                // deleted by this app (a delete that arrived before it was taken back, a move back), else by somebody at Google, which stands
                if (!(attempt.Left(id, EventState.Cancelled) || untried)) return (WriteResult.Conflict, "NotFound");
                body["status"] = "confirmed";
            }
            else
            {
                var held = (JsonObject)body.DeepClone();
                held.Remove("extendedProperties");
                if (EventBody.Holds(found, held))
                {
                    var same = EventJson.Parse(found, zone);          // it holds what the entry says: made before, its answer was lost
                    await entries.SetSentAsync(entry.Id, same.Id, same.Etag, same.Updated, ct, own.Id);
                    return (WriteResult.Done, null);
                }
                // anything else is written only over a state the app left: what somebody else changed at Google stands
                if (!(Etag(found) == known && known is not null || attempt.Left(id, EventState.Of(found)) || untried)) return (WriteResult.Conflict, "changed");
                if (entry.Guests > 0 && write?.Notify is null && Told(found, body)) return (WriteResult.Refused, "ask_guests");
            }
            await attempt.SeenAsync(id, EventState.Of(found), EventState.After(found, body), ct);
            var mail = !Cancelled(found) && WriteRules.Facts(found).Guests > 0 && Told(found, body) ? send : GoogleClient.Silent;          // only guests are told, and only what they hear of
            var ev = await access.RunAsync(account, t => client.UpdateEvent(t, own.GoogleId, id, body, Etag(found), zone, ct, mail), ct);
            await entries.SetSentAsync(entry.Id, ev.Id, ev.Etag, ev.Updated, ct, own.Id);
            return (WriteResult.Done, null);
        }
        catch (GoogleException e)
        {
            var failed = await ResultOfAsync(e, account, row, own.GoogleId, inserting, ct);
            // making a given-up move good only restores what was: it is never given up itself, it is tried again
            return returning && failed.Item1 is WriteResult.Refused or WriteResult.Conflict ? (WriteResult.Retry, failed.Item2) : failed;
        }
    }

    /// <summary>
    /// A move that was given up: the event stands in its old calendar again, as it was there. It is still there when the move never got that far; taken out already, it is confirmed again (its content is kept), and when Google does not
    /// do that any more, an event with the same content is made. Nothing of the change that was given up is written.
    /// </summary>
    private async Task<GoogleEvent> ReturnAsync(AccountKey account, OutboxRow row, EntryRow entry, CalendarRow own, TimeZoneInfo zone, CancellationToken ct)
    {
        var id = entry.GoogleEventId ?? GoogleClient.EventId(entry.Id);
        var there = await RawAsync(account, own.GoogleId, id, ct);
        if (there is { } found)
        {
            if (!Cancelled(found)) return EventJson.Parse(found, zone);
            try
            {
                return await access.RunAsync(account, t => client.PatchEvent(t, own.GoogleId, id, new JsonObject { ["status"] = "confirmed" }, Etag(found), GoogleClient.Silent, zone, ct), ct);
            }
            catch (GoogleException e) when (e.Failure is GoogleFailure.Forbidden or GoogleFailure.NotFound or GoogleFailure.Gone or GoogleFailure.Other) { /* made new below */ }
            id += "r";
            await entries.AttachAsync(row.UserId, entry.Id, id, ct);
        }
        var body = there is { } old ? SeriesRules.Whole(old) : Body(entry, zone);
        try { return await access.RunAsync(account, t => client.InsertEvent(t, own.GoogleId, id, body, zone, ct), ct); }
        catch (GoogleException e) when (e.Failure == GoogleFailure.Duplicate)
        {
            return await RawAsync(account, own.GoogleId, id, ct) is { } made ? EventJson.Parse(made, zone) : throw new GoogleException(GoogleFailure.Other, "duplicate");          // made before
        }
    }

    /// <summary>Whether a PATCH of the app's own path would change what guests hear of (title, time, place).</summary>
    private static bool Told(JsonElement there, JsonObject body)
    {
        var told = new JsonObject();
        foreach (var name in new[] { "summary", "start", "end", "location", "recurrence" }) if (body.ContainsKey(name)) told[name] = body[name]?.DeepClone();
        return !EventBody.Holds(there, told);
    }

    /// <summary>What a failed call means for the row. A 404 of an insert, or of an update with the own calendar gone from the list, is <see cref="WriteResult.OwnGone"/>; a 404 of one event is a conflict (the read decides).</summary>
    private async Task<(WriteResult, string?)> ResultOfAsync(GoogleException e, AccountKey account, OutboxRow row, string calendarId, bool inserting, CancellationToken ct)
    {
        switch (e.Failure)
        {
            case GoogleFailure.NotConnected: return (WriteResult.Retry, "no_token");
            case GoogleFailure.NotFound or GoogleFailure.Gone when row.Op == "delete": return (WriteResult.Done, null);
            case GoogleFailure.NotFound when inserting: return (WriteResult.OwnGone, "NotFound");            // an insert has no event that could be missing: the calendar is
            case GoogleFailure.NotFound:
                try { if (!await access.RunAsync(account, t => client.CalendarExistsAsync(t, calendarId, ct), ct)) return (WriteResult.OwnGone, "NotFound"); }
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

    /// <summary>Where one write goes: the person, the calendar, what was asked, who is told and what was tried.</summary>
    private sealed record Target(Guid User, AccountKey Account, string Calendar, Guid CalendarId, GoogleWrite Write, TimeZoneInfo Zone, Attempt Attempt, CancellationToken Ct)
    {
        public string Send => Write.Notify ?? GoogleClient.Silent;
    }

    private async Task<(WriteResult, string?)> TheirsAsync(OutboxRow row, EntryRow entry, CalendarRow calendar, GoogleWrite write, CancellationToken ct)
    {
        if (write is { Mine: true, By: GoogleWrite.Ai } && (calendar is not { AiEdit: true, AiVisibility: "all" } || entry.Guests > 0)) return await KeepPersonsAsync(row, ct);
        // rules A to C again, of the rows as they are now: theirs, the right granted, their switch, and for the AI its own switch on top of "everything"
        if (calendar is not { Owned: true, AppEdit: true, MayWrite: true, Chosen: true } || entry.GFixed is not null || write.By == GoogleWrite.Ai && calendar is not { AiEdit: true, AiVisibility: "all" })
            return (WriteResult.Refused, "not_allowed");
        if (calendar.AccountId is not { } of) return (WriteResult.Retry, "no_token");
        if (!await entries.BeginAsync(row, ct)) return (WriteResult.Retry, Waits);
        var at = new Target(row.UserId, new(row.UserId, of), calendar.GoogleId, calendar.Id, write, Zone(entry.Zone), new Attempt(entries, row, calendar.Id), ct);
        try
        {
            switch (write.Kind)
            {
                case GoogleWrite.Insert or GoogleWrite.Patch or GoogleWrite.Delete or GoogleWrite.Restore:
                    await OneAsync(at, entry);
                    break;
                case GoogleWrite.Series or GoogleWrite.SeriesDelete or GoogleWrite.SeriesRestore or GoogleWrite.Split or GoogleWrite.Unsplit:
                    await SeriesAsync(at, entry);
                    await entries.RereadAsync(row.UserId, calendar.Id, ct);
                    break;
                default: return (WriteResult.Refused, "unknown");
            }
            if (write.Change is { } change) await entries.ArrivedAsync(row.UserId, change, ct);          // a taking back is in the journal only now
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

    private Task<JsonElement?> RawAsync(AccountKey account, string calendar, string eventId, CancellationToken ct) =>
        access.RunAsync(account, t => client.GetRawAsync(t, calendar, eventId, ct), ct);

    private Task<JsonElement?> GetAsync(Target at, string eventId) => RawAsync(at.Account, at.Calendar, eventId, at.Ct);

    /// <summary>The event as it is, when it is there and not deleted; else the write stops as a conflict.</summary>
    private async Task<JsonElement> AliveAsync(Target at, string eventId) =>
        await GetAsync(at, eventId) is { } e && !Cancelled(e) ? e : throw Changed();

    private Task<GoogleEvent> PatchRawAsync(Target at, string eventId, JsonObject body, string? etag, string send) =>
        access.RunAsync(at.Account, t => client.PatchEvent(t, at.Calendar, eventId, body, etag, send, at.Zone, at.Ct), at.Ct);

    /// <summary>
    /// Who is told of a write of this event: nobody, unless the event has guests, the write is one they hear of and the person chose for this act to tell them. So a choice never reaches an event without guests (the new half of a split,
    /// a date of it) or a change they would not hear of.
    /// </summary>
    private static string Mail(Target at, JsonElement there, bool tells = true) => tells && WriteRules.Facts(there).Guests > 0 ? at.Send : GoogleClient.Silent;

    /// <summary>Rules C and E, of the event as Google holds it now.</summary>
    private static void Allowed(Target at, JsonElement current, bool tells)
    {
        var (notTheirs, guests) = WriteRules.Facts(current);
        if (notTheirs is not null) throw Refuse("fixed");
        if (guests > 0 && at.Write.By == GoogleWrite.Ai) throw Refuse("has_guests");
        if (guests > 0 && tells && at.Write.Notify is null) throw Refuse("ask_guests");          // no answer, no write
    }

    private Task WrittenAsync(Target at, string? etag, string? newEtag) =>
        at.Write.Change is { } change ? entries.SetWrittenAsync(at.User, change, etag, newEtag, at.Ct) : Task.CompletedTask;

    private Task SentAsync(Target at, EntryRow entry, GoogleEvent ev) => entries.SetSentAsync(entry.Id, ev.Id, ev.Etag, ev.Updated, at.Ct, at.CalendarId);

    // ---------- one entry ----------

    /// <summary>
    /// Brings the event of one entry to what the entry is here, looking first at what is there: it may be tried again after a stop at any point, and it is right whether the try before arrived, arrived half or not at all. Rule D: only the
    /// changed fields are sent. What somebody else changed at Google is never written over.
    /// </summary>
    private async Task OneAsync(Target at, EntryRow entry)
    {
        var w = at.Write;
        var id = entry.GoogleEventId ?? GoogleClient.EventId(entry.Id);
        if (entry.DeletedAt is not null)
        {
            // a series whose dates may have been read already (its insert arrived without an answer): they are read again, so they go with it
            if (entry.Recur is not null) await entries.RereadAsync(at.User, at.CalendarId, at.Ct);
            if (await GetAsync(at, id) is not { } current || Cancelled(current)) return;          // gone already
            if (!(Etag(current) == entry.GoogleEtag || at.Attempt.Left(id, EventState.Of(current)))) throw Changed();
            Allowed(at, current, tells: true);
            await at.Attempt.SeenAsync(id, EventState.Of(current), EventState.Cancelled, at.Ct);
            try { await access.RunAsync(at.Account, t => client.DeleteEvent(t, at.Calendar, id, at.Ct, Mail(at, current), Etag(current)), at.Ct); }
            catch (GoogleException e) when (e.Failure is GoogleFailure.NotFound or GoogleFailure.Gone) { /* gone meanwhile */ }
            return;
        }

        if (w.Kind == GoogleWrite.Insert && entry.GoogleEtag is null && await InsertAsync(at, entry, id)) return;
        // a series that turns out made before: its dates are read, as after the insert itself
        if (w.Kind == GoogleWrite.Insert && entry.Recur is not null) await entries.RereadAsync(at.User, at.CalendarId, at.Ct);
        var found = await GetAsync(at, id);
        if (found is not { } there)
        {
            // brought back before it ever arrived, or a new event that took an old one's place: it is made now
            if (w.Kind != GoogleWrite.Restore) throw new Stop(WriteResult.Conflict, "NotFound");
            if (!await InsertAsync(at, entry, id)) throw Changed();
            return;
        }
        if (Cancelled(there))
        {
            // deleted at Google: only the app's own delete is taken back
            if (!(w.Kind == GoogleWrite.Restore || at.Attempt.Left(id, EventState.Cancelled))) throw new Stop(WriteResult.Conflict, "NotFound");
            if (await ReviveAsync(at, entry, id, there) is not { } revived) return;
            there = revived;
        }

        var mine = entry.GoogleEtag is not null && Etag(there) == entry.GoogleEtag || at.Attempt.Left(id, EventState.Of(there));
        // what to compare. An insert that was sent before and changed here since: everything the entry holds, also what is empty now (a new event's body would leave that out). A restore of an event that is as the app left it: also
        // whatever differs, as a change that still waited when the delete was sent is in no row any more. Else what was changed
        var compare = w.Kind == GoogleWrite.Insert ? EventBody.All : w.Kind == GoogleWrite.Restore && mine ? [.. w.Fields.Union(EventBody.Differing(entry, EventJson.Parse(there, at.Zone)))] : w.Fields;
        var want = EventBody.Changed(entry, compare, at.Zone);
        var todo = new JsonObject();
        foreach (var (key, value) in want)
            if (!EventBody.Holds(there, new JsonObject { [key] = value?.DeepClone() })) todo[key] = value?.DeepClone();
        foreach (var (one, other) in new[] { ("start", "end"), ("end", "start") })          // the two times go together
            if (todo.ContainsKey(one) && !todo.ContainsKey(other) && want.ContainsKey(other)) todo[other] = want[other]?.DeepClone();
        if (todo.Count == 0)
        {
            var same = EventJson.Parse(there, at.Zone);          // made before, its answer was lost
            if (mine) await SentAsync(at, entry, same);
            else
            {
                // Google's newer version wins over what was brought back here: never without a notice that keeps the person's version
                if (w.Kind == GoogleWrite.Restore && EventBody.Differing(entry, same).Any())
                    await entries.AddNoticeAsync(at.User, entry.Id, "google_won", new { entry.Title, Start = entry.StartsAt, End = entry.EndsAt, entry.AllDay, entry.Location, entry.Notes, entry.Color, entry.Reminders, entry.Busy }, at.Ct);
                await entries.AttachAsync(at.User, entry.Id, id, at.Ct);          // somebody else changed something besides: the read brings it
                await entries.RereadAsync(at.User, at.CalendarId, at.Ct);
            }
            return;
        }
        if (!mine) throw Changed();
        var fields = todo.Select(x => Field(x.Key)).Distinct().ToArray();
        Allowed(at, there, EventBody.Tells(fields));
        if (!EventBody.SeenWhole(there, fields)) throw Refuse("too_long");
        if (!EventBody.KeepOtherReminders(todo, there)) throw Refuse("reminders");
        await at.Attempt.SeenAsync(id, EventState.Of(there), EventState.After(there, todo), at.Ct);
        await SentAsync(at, entry, await PatchRawAsync(at, id, todo, Etag(there), Mail(at, there, EventBody.Tells(fields))));
    }

    /// <summary>A new event under an id of the app. It has no guests (the app never sends any), so nobody is told. False when there is one under it already (made before): it is looked at then.</summary>
    private async Task<bool> InsertAsync(Target at, EntryRow entry, string id)
    {
        var body = EventBody.New(entry, id, at.Zone);
        await at.Attempt.BlindAsync(id, EventState.After(null, Without((JsonObject)body.DeepClone(), "id")), at.Ct);
        GoogleEvent made;
        try { made = await access.RunAsync(at.Account, t => client.InsertEvent(t, at.Calendar, id, body, at.Zone, at.Ct, GoogleClient.Silent), at.Ct); }
        catch (GoogleException e) when (e.Failure == GoogleFailure.Duplicate) { return false; }
        await SentAsync(at, entry, made);
        if (at.Write.Kind == GoogleWrite.Insert) await WrittenAsync(at, made.Etag, null);
        if (entry.Recur is not null) await entries.RereadAsync(at.User, at.CalendarId, at.Ct);          // Google keeps the series: its dates come with the next read
        return true;
    }

    /// <summary>
    /// A deleted event is confirmed again and answered as it is then. When Google does not do that any more, a new event with the same content is made (without guests, and the person is told); it is the entry's from before it is sent, so
    /// a try that is cut short is finished by the next one. Null when a new one was made.
    /// </summary>
    private async Task<JsonElement?> ReviveAsync(Target at, EntryRow entry, string id, JsonElement gone)
    {
        Allowed(at, gone, tells: true);
        await at.Attempt.SeenAsync(id, EventState.Cancelled, EventState.After(gone, new JsonObject()), at.Ct);
        try
        {
            await PatchRawAsync(at, id, new JsonObject { ["status"] = "confirmed" }, Etag(gone), Mail(at, gone));
            return await AliveAsync(at, id);
        }
        catch (GoogleException e) when (e.Failure is GoogleFailure.Forbidden or GoogleFailure.NotFound or GoogleFailure.Gone or GoogleFailure.Other) { /* made new below */ }
        var newId = id + "r";          // 'r' is one of the letters Google allows in an id
        await entries.AttachAsync(at.User, entry.Id, newId, at.Ct);
        await entries.AddNoticeAsync(at.User, entry.Id, "remade", new { title = entry.Title }, at.Ct);
        if (!await InsertAsync(at, entry, newId)) throw Changed();
        return null;
    }

    private static JsonObject Without(JsonObject body, string key)
    {
        body.Remove(key);
        return body;
    }

    private static string Field(string key) => key switch
    {
        "summary" => EventBody.Title, "start" or "end" => EventBody.Time, "transparency" => EventBody.Busy, "location" => EventBody.Location, "description" => EventBody.Notes,
        "colorId" => EventBody.Color, "reminders" => EventBody.Reminders, _ => EventBody.Recur,
    };

    // ---------- the steps of a series ----------

    /// <summary>An insert under an id of the app: sent twice it makes one event. <c>Made</c>: by this call.</summary>
    private async Task<(GoogleEvent Event, bool Made)> InsertOnceAsync(Target at, string id, JsonObject body)
    {
        try { return (await access.RunAsync(at.Account, t => client.InsertEvent(t, at.Calendar, id, body, at.Zone, at.Ct, GoogleClient.Silent), at.Ct), true); }
        catch (GoogleException e) when (e.Failure == GoogleFailure.Duplicate)
        {
            var there = await GetAsync(at, id) ?? throw Changed();
            if (!Cancelled(there)) return (EventJson.Parse(there, at.Zone), false);          // made before, its answer was lost
            var again = (JsonObject)body.DeepClone();
            again.Remove("id");
            again["status"] = "confirmed";
            return (await PatchRawAsync(at, id, again, Etag(there), GoogleClient.Silent), true);          // a new event of the app: no guests
        }
    }

    /// <summary>
    /// Whether nobody touched the event since the step this one follows: it has the version that step made (<c>Etag</c>), or the one before it (<c>Was</c>: it never arrived), or its answer was lost and the event holds what it sent.
    /// </summary>
    private static bool Untouched(JsonElement current, GoogleWrite w) =>
        Etag(current) is { } now && (now == w.Etag || now == w.Was) || w.Etag is null && w.Forward is not null && EventBody.Holds(current, w.Forward);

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
                if (EventBody.Holds(current, w.Body!)) return;          // made, now or before
                if (!Untouched(current, w)) throw Changed();
                Allowed(at, current, EventBody.Tells(w.Fields));
                var ev = await PatchRawAsync(at, master, (JsonObject)w.Body!.DeepClone(), Etag(current), Mail(at, current, EventBody.Tells(w.Fields)));
                await WrittenAsync(at, ev.Etag, null);
                return;
            }
            case GoogleWrite.SeriesDelete:
            {
                if (await GetAsync(at, master) is not { } current || Cancelled(current)) return;          // gone already
                if (Etag(current) != w.Etag) throw Changed();
                Allowed(at, current, tells: true);
                try { await access.RunAsync(at.Account, t => client.DeleteEvent(t, at.Calendar, master, at.Ct, Mail(at, current), Etag(current)), at.Ct); }
                catch (GoogleException e) when (e.Failure is GoogleFailure.NotFound or GoogleFailure.Gone) { /* gone meanwhile */ }
                return;
            }
            case GoogleWrite.SeriesRestore:
            {
                var current = await GetAsync(at, master);
                if (current is { } alive && !Cancelled(alive)) return;          // the delete never arrived, or it is back already
                if (current is { } gone)
                {
                    try
                    {
                        var ev = await PatchRawAsync(at, master, new JsonObject { ["status"] = "confirmed" }, Etag(gone), Mail(at, gone));
                        await WrittenAsync(at, ev.Etag, null);
                        return;
                    }
                    catch (GoogleException e) when (e.Failure is GoogleFailure.Forbidden or GoogleFailure.NotFound or GoogleFailure.Gone or GoogleFailure.Other) { /* made new below */ }
                }
                var copy = (JsonObject)w.New!.DeepClone();
                copy["id"] = master + "r";
                if ((await InsertOnceAsync(at, master + "r", copy)).Made) await entries.AddNoticeAsync(at.User, entry.Id, "remade", new { title = entry.Title }, at.Ct);
                return;
            }
            case GoogleWrite.Split:
            {
                var current = await AliveAsync(at, master);
                if (!EventBody.Holds(current, w.Body!))
                {
                    if (!Untouched(current, w)) throw Changed();
                    Allowed(at, current, tells: true);
                    // a new event could not take these along: they would be lost from all following dates
                    if (w.New is not null && SeriesRules.CannotSplit(current) is not null) throw Refuse("cannot_split");
                    var ended = await PatchRawAsync(at, master, (JsonObject)w.Body!.DeepClone(), Etag(current), Mail(at, current));
                    await WrittenAsync(at, ended.Etag, null);
                }
                if (w.New is null) return;          // "delete this and all following": the series just ends earlier
                try
                {
                    var (next, made) = await InsertOnceAsync(at, w.NewId!, (JsonObject)w.New.DeepClone());
                    if (made) await WrittenAsync(at, null, next.Etag);
                }
                catch (GoogleException e) when (e.Failure is GoogleFailure.Forbidden or GoogleFailure.Other)
                {
                    await PatchRawAsync(at, master, (JsonObject)w.Back!.DeepClone(), null, Mail(at, current));          // the new series was refused for good: the old one is whole again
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
                if (!whole && !Untouched(current, w)) throw Changed();
                if (next is { } there && !(w.NewEtag is not null ? Etag(there) == w.NewEtag : w.New is not null && EventBody.Holds(there, w.New))) throw Changed();
                if (!whole)
                {
                    Allowed(at, current, tells: true);
                    await PatchRawAsync(at, master, (JsonObject)w.Back!.DeepClone(), Etag(current), Mail(at, current));
                }
                if (next is { } added)
                {
                    try { await access.RunAsync(at.Account, t => client.DeleteEvent(t, at.Calendar, w.NewId!, at.Ct, Mail(at, added), Etag(added)), at.Ct); }
                    catch (GoogleException e) when (e.Failure is GoogleFailure.NotFound or GoogleFailure.Gone) { /* gone meanwhile */ }
                }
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

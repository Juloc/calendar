using Calendar.Entries;
using Calendar.Google;

namespace Calendar.Sync;

/// <summary>
/// Reads one calendar incrementally and applies what changed, by the rules of <see cref="SyncRules"/>. Never writes to Google (that is GoogleWriter's job).
/// A 410 makes a full read; in a full read, entries that Google no longer lists are treated as deleted there (an event listed but unreadable counts as listed).
/// </summary>
public sealed class GoogleSync(GoogleStore store, GoogleAccess access, GoogleClient client, EntryStore entries, PlanSettingsStore plan, Calendar.Plans.PlanStore plans, TimeProvider clock, ILogger<GoogleSync> log)
{
    public async Task SyncCalendarAsync(CalendarRow cal, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        // the account is the calendar row's own: never one named by a request
        var account = cal.AccountId is { } of ? await store.FindAccountAsync(cal.UserId, of, ct) : null;
        if (account is not { Connected: true }) { await store.RescheduleAsync(cal, now.AddMinutes(5), ct); return; }          // not connected, or it must be connected again (needs_reconnect): nothing is tried until then
        var active = account.ActiveUntil > now;
        var settings = await plan.GetAsync(cal.UserId, ct);
        var zone = GoogleWriter.Zone(settings.Zone);

        try
        {
            var full = cal.SyncToken is null || cal.SyncState == "needs_full";
            string? syncToken = full ? null : cal.SyncToken;
            Read read;
            try { read = await ReadAllAsync(cal, syncToken, zone, now, ct); }
            catch (GoogleException e) when (e.Failure == GoogleFailure.Gone && !full)
            {
                full = true;
                read = await ReadAllAsync(cal, null, zone, now, ct);
            }
            var (events, nextToken) = (read.Events, read.NextToken);
            if (read.Skipped.Count > 0 || read.SkippedWithoutId) log.LogWarning("Events that could not be read were skipped: {Count}", read.Skipped.Count + (read.SkippedWithoutId ? 1 : 0));

            var changed = false;
            // an entry that moved to another calendar of the app and is not out of this one yet: what this one still says of it is over
            var leaving = cal.IsOwn ? await entries.LeavingAsync(cal.UserId, cal.Id, ct) : [];
            // a series before the occurrences of it that were changed or cancelled (those take their date out of the series, which must be there first)
            foreach (var ev in events.Where(e => !leaving.Contains(e.Id) && !leaving.Contains(e.RecurringEventId ?? "")).OrderBy(e => e.RecurringEventId is null ? 0 : 1)) changed |= await ApplyAsync(cal, settings.Zone, ev, now, ct);
            // in a full read, what Google no longer lists is gone there. An event that was listed but could not be read is still there (it is kept as it was);
            // one without an id makes the whole list uncertain, so nothing is removed this time
            if (full && !read.SkippedWithoutId)
            {
                var seen = events.Select(e => e.Id).Concat(read.Skipped).ToHashSet();
                foreach (var gone in await entries.LiveOfCalendarAsync(cal.UserId, cal.Id, ct))
                    // the full read starts at the window's start (F7): a single event that ended before it is not listed, which is not "gone at Google"
                    if (!seen.Contains(gone.GoogleEventId!) && (gone.Recur is not null || gone.EndsAt > SyncRules.WindowStart(now)))
                        changed |= await ApplyAsync(cal, settings.Zone, new GoogleEvent(gone.GoogleEventId!, "cancelled", null, null, null, false, true, null, null, null), now, ct);
            }
            if (full && cal.IsOwn) await entries.EnqueueUnsentAsync(cal.UserId, cal.Id, ct);          // what the calendar does not hold yet is sent now (after the events it already had were found again)
            if (changed) await plans.MarkDirtyAsync(cal.UserId, ct);          // a date came in or changed: the plan is made again after a quiet minute
            var streak = changed ? 0 : cal.IdleStreak + 1;
            await store.SaveSyncAsync(cal, nextToken, "idle", now + SyncRules.Interval(cal.IsOwn, active, streak, false), streak, read: true, ct);
        }
        catch (GoogleException e) when (e.Failure == GoogleFailure.NotConnected)
        {
            await store.RescheduleAsync(cal, now.AddMinutes(5), ct);          // the base ended the connection (needs_reconnect) or there is no token: this person's sync stops until they connect again
        }
        catch (GoogleException e)
        {
            // rate limit: wait longer; refused read calendar: mark and try again later; everything else: try again at the normal pace
            var wait = e.Failure switch
            {
                GoogleFailure.RateLimited => SyncRules.Interval(cal.IsOwn, active, cal.IdleStreak, true),
                GoogleFailure.Forbidden or GoogleFailure.NotFound or GoogleFailure.Other => TimeSpan.FromMinutes(30),
                _ => SyncRules.Interval(cal.IsOwn, active, cal.IdleStreak, false),
            };
            await store.SaveSyncAsync(cal, cal.SyncToken, e.Failure is GoogleFailure.Forbidden or GoogleFailure.NotFound or GoogleFailure.Other ? "error" : cal.SyncState, now + wait, cal.IdleStreak, read: false, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // anything else (a value the database refuses, a bug) must not stop the person's other calendars: this one is marked and tried again later
            log.LogError("Reading a calendar failed: {Type}", e.GetType().Name);
            await store.SaveSyncAsync(cal, cal.SyncToken, "error", now.AddMinutes(30), cal.IdleStreak, read: false, ct);
        }
    }

    private sealed record Read(List<GoogleEvent> Events, string? NextToken, List<string> Skipped, bool SkippedWithoutId);

    private async Task<Read> ReadAllAsync(CalendarRow cal, string? syncToken, TimeZoneInfo zone, DateTimeOffset now, CancellationToken ct)
    {
        var all = new List<GoogleEvent>();
        var skipped = new List<string>();
        var withoutId = false;
        string? page = null, next = null;
        var pages = 0;
        do
        {
            // a full read starts at the window's start (F7), so the calendar's whole history is not paged through; MaxPages is only a guard: a stranger's shared calendar with endless events must not load everything into memory
            if (++pages > GoogleClient.MaxPages) throw new GoogleException(GoogleFailure.Other, "too_many_events");
            var pageToken = page;
            var p = await access.RunAsync(new(cal.UserId, cal.AccountId!.Value), token => client.ListEventsAsync(token, cal.GoogleId, syncToken, pageToken, zone, cal.IsOwn, ct, cal.DefaultReminders, SyncRules.WindowStart(now)), ct);
            all.AddRange(p.Events);
            if (p.Skipped is not null) skipped.AddRange(p.Skipped);
            withoutId |= p.SkippedWithoutId;
            page = p.NextPageToken;
            next = p.NextSyncToken ?? next;
        } while (page is not null);
        return new(all, next, skipped, withoutId);
    }

    /// <returns>true when something here changed (an echo of our own write or a no-op is not a change).</returns>
    private async Task<bool> ApplyAsync(CalendarRow cal, string zoneId, GoogleEvent ev, DateTimeOffset now, CancellationToken ct)
    {
        // an occurrence of a series (read as series, own calendar) that was cancelled or changed at Google: its date is taken out of the series here; a changed one is also stored as an entry of its own, below
        if (cal.IsOwn && ev.RecurringEventId is not null && ev.OriginalDate is { } original && await entries.FindByGoogleAsync(cal.UserId, cal.Id, ev.RecurringEventId, ct) is { Recur: not null } series)
            await entries.AddExdateFromGoogleAsync(cal.UserId, series.Id, original, ct);
        // outside the window nothing is stored or looked up (only a cancellation may touch what is there); a series is in while it has not ended
        if (!ev.Cancelled && !SyncRules.InWindow(now, ev.Start!.Value, ev.End!.Value, ev.Extras?.Recur)) return false;
        var local = await entries.FindByGoogleAsync(cal.UserId, cal.Id, ev.Id, ct);
        // an event the app sent whose answer was lost: it is known by the id (in a calendar of the person's own) or the mark the app gave it. Only the id is kept: whether its version is the app's is judged below like any other
        if (local is null && !cal.IsOwn && cal.Owned && Guid.TryParseExact(ev.Id, "N", out var sent) && await entries.FindAsync(cal.UserId, sent, ct) is { GoogleEventId: null, CalendarId: { } into } unsure && into == cal.Id)
        {
            await entries.AttachAsync(cal.UserId, unsure.Id, ev.Id, ct);
            local = await entries.FindAsync(cal.UserId, sent, ct);
        }
        if (local is null && cal.IsOwn && Guid.TryParse(ev.CalEntry, out var mine) && await entries.FindAsync(cal.UserId, mine, ct) is { GoogleEventId: null, CalendarId: { } c } lost && c == cal.Id)
        {
            await entries.AttachAsync(cal.UserId, lost.Id, ev.Id, ct);
            local = await entries.FindAsync(cal.UserId, mine, ct);
        }

        var waiting = local is { Pending: true } ? await entries.WaitingAsync(cal.UserId, local.Id, ct) : null;
        // a move that was given up is on its way back: what is read of the entry now says nothing until the event stands in its calendar again
        if (GoogleWrite.From(waiting?.Google)?.Kind == GoogleWrite.Return) return false;
        // a step about a whole series waits: this read neither drops it nor counts it as a lost edit
        var pending = waiting is not null && !(GoogleWrite.From(waiting.Google) is { } step && GoogleWrite.Protected.Contains(step.Kind));
        var state = local is null ? null : new LocalState(local.Id, local.Title, local.StartsAt, local.EndsAt, local.AllDay, local.Busy, local.GoogleEtag, pending, local.DeletedAt is not null, SyncRules.Words(local.Location, local.Notes));
        var d = SyncRules.Decide(cal.IsOwn, state, ev, cal.Owned);
        if (d.Action == SyncAction.Create && !SyncRules.InWindow(now, ev.Start!.Value, ev.End!.Value, ev.Extras?.Recur)) return false;
        // place, note, colour, repeat and reminder are kept of the calendars that can be written here (the app's and the person's own); of the others only title and time
        var extras = cal.IsOwn || cal.Owned ? ev.Extras : null;
        // the series a date belongs to counts where Google's dates are kept one by one; the app's own calendars hold their series whole
        var facts = new GoogleFacts(cal.IsOwn ? null : ev.RecurringEventId, cal.IsOwn ? null : ev.OriginalStart, ev.Fixed, ev.Guests);
        if (local is not null && !ev.Cancelled) await entries.SetFactsAsync(cal.UserId, local.Id, facts, ct);
        // Google holds what the app left there (a write that arrived and whose answer was lost, or not there yet): the waiting write stands, nobody else changed anything
        if (pending && AsLeft(waiting!, local!, cal.Id, ev))
        {
            if (!ev.Cancelled && ev.Etag is not null) await entries.SetSeenAsync(cal.UserId, local!.Id, ev.Etag, ev.Updated, ct);
            return false;
        }
        // what the person wanted and Google's version replaces is kept, whichever field it is
        var kind = d.Lost?.Kind ?? (pending && d.DropPending && !ev.Cancelled && (cal.IsOwn || cal.Owned) && Differs(local!, ev) ? "google_won" : null);
        object? wanted = kind is null ? null : new { local!.Title, Start = local.StartsAt, End = local.EndsAt, local.AllDay, local.Location, local.Notes, local.Color, local.Reminders, local.Busy, googleTitle = ev.Title };
        if (d.DropPending)
        {
            await entries.DropPendingAsync(cal.UserId, local!.Id, ev.Cancelled && local.DeletedAt is not null, ct);
            if (d.Action == SyncAction.Update) await entries.ClearExdatesAsync(cal.UserId, local.Id, ct);
        }
        switch (d.Action)
        {
            case SyncAction.Create:
                await entries.InsertFromGoogleAsync(cal.UserId, cal.Id, cal.IsOwn, zoneId, ev.Id, ev.Title ?? "", ev.Start!.Value, ev.End!.Value, ev.AllDay, ev.Busy, ev.Etag, ev.Updated, extras, ct, facts);
                if (cal.IsOwn && ev.RecurringEventId is { } of) await entries.CopyFilesByEventAsync(cal.UserId, cal.Id, of, ev.Id, ct);
                return true;
            case SyncAction.Update:
                await entries.UpdateFromGoogleAsync(local!.Id, ev.Title ?? "", ev.Start!.Value, ev.End!.Value, ev.AllDay, ev.Busy, ev.Etag, ev.Updated, d.Pin, extras, ct);
                if (wanted is not null) await entries.AddNoticeAsync(cal.UserId, local.Id, kind!, wanted, ct);
                return true;
            case SyncAction.SoftDelete:
                await entries.SoftDeleteFromGoogleAsync(local!.Id, ct);
                if (wanted is not null) await entries.AddNoticeAsync(cal.UserId, local.Id, kind!, wanted, ct);
                return true;
            default:
                return false;
        }
    }

    /// <summary>Whether the event is in a state the waiting write may have left it in (<see cref="Sent"/>).</summary>
    private static bool AsLeft(OutboxRow waiting, EntryRow local, Guid calendar, GoogleEvent ev)
    {
        var id = local.GoogleEventId ?? ev.Id;
        var sent = Sent.From(waiting.Sent);
        if (sent is not null && sent.Tried(calendar, id)) return sent.Left(calendar, id, ev.Raw is { } raw ? EventState.Of(raw) : EventState.Absent);
        // nothing was tried under this id and no version is known: that it is not there says nothing
        return local.GoogleEtag is null && ev.Cancelled;
    }

    // the dates taken out of a series count too: a date that comes back was deleted by the person, and that is not lost in silence
    private static bool Differs(EntryRow local, GoogleEvent ev) => EventBody.Differing(local, ev).Any() || ev.Extras is { } x && (local.Recur != x.Recur || local.Recur is not null && !(local.Exdates ?? []).Order().SequenceEqual(x.Exdates.Order()));
}

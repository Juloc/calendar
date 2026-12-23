using Calendar.Google;

namespace Calendar.Sync;

/// <summary>What this side knows about an entry when an event from Google arrives.</summary>
public sealed record LocalState(Guid Id, string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay, bool Busy, string? Etag, bool Pending, bool Deleted, string? Words = null);

public enum SyncAction { Ignore, Create, Update, SoftDelete }

/// <summary>The values of a person's own edit that Google's version replaced (shown once to the person).</summary>
public sealed record LostEdit(string Kind, string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay);

public sealed record SyncDecision(SyncAction Action, bool Pin, bool DropPending, LostEdit? Lost);

/// <summary>
/// The rules of the two-way sync as pure functions (ARCHITECTURE.md 3.3), so they are tested without a database or a network.
/// Google's version wins when both sides changed; what was lost is returned so the person can see it once.
/// </summary>
public static class SyncRules
{
    /// <param name="ownCalendar">A calendar the app made.</param>
    /// <param name="writable">A Google calendar of the person's own the app did not make: a change made here can be lost there too.</param>
    public static SyncDecision Decide(bool ownCalendar, LocalState? local, GoogleEvent incoming, bool writable = false)
    {
        if (local is null)
            return incoming.Cancelled ? new(SyncAction.Ignore, false, false, null) : new(SyncAction.Create, ownCalendar, false, null);

        if (incoming.Cancelled)
        {
            if (local.Deleted) return new(SyncAction.Ignore, false, local.Pending, null);
            // somebody deleted it at Google: our pending change (if any) is replaced, and the person is told once
            var lost = local.Pending && (ownCalendar || writable) ? new LostEdit("deleted_in_google", local.Title, local.Start, local.End, local.AllDay) : null;
            return new(SyncAction.SoftDelete, false, local.Pending, lost);
        }

        // deleted here: our delete is on its way. Of a calendar that is not the app's and with nothing waiting, what Google holds is the truth: the event is there again (brought back there, or a series step was taken back)
        if (local.Deleted) return ownCalendar || local.Pending ? new(SyncAction.Ignore, false, false, null) : new(SyncAction.Update, false, false, null);
        if (local.Etag is not null && local.Etag == incoming.Etag) return new(SyncAction.Ignore, false, false, null);   // our own echo

        var differs = local.Title != incoming.Title || local.Start != incoming.Start || local.End != incoming.End || local.AllDay != incoming.AllDay
            || local.Words is not null && incoming.Extras is { } x && local.Words != Words(x.Location, x.Notes);
        var lostEdit = local.Pending && (ownCalendar || writable) && differs ? new LostEdit("google_won", local.Title, local.Start, local.End, local.AllDay) : null;
        // an edit in Google's app of an entry in the own calendar pins it: the person has placed it
        return new(SyncAction.Update, ownCalendar, local.Pending, lostEdit);
    }

    /// <summary>The place and the note as one value to compare.</summary>
    public static string Words(string? location, string? notes) => (location ?? "") + "\n" + (notes ?? "");

    /// <summary>
    /// The wait until the next read of a calendar. Own calendar about every minute while the person has the app open, else every ten; read calendars every five or
    /// thirty. Both double after every read that found nothing (up to a cap) and after a quota answer (ARCHITECTURE.md 3.4).
    /// </summary>
    public static TimeSpan Interval(bool own, bool active, int idleStreak, bool rateLimited)
    {
        double start = own ? (active ? 60 : 600) : (active ? 300 : 1800);
        double cap = own ? (active ? 300 : 1800) : (active ? 900 : 3600);
        var seconds = Math.Min(start * Math.Pow(2, Math.Min(Math.Max(idleStreak, 0), 6)), cap);
        if (rateLimited) seconds = Math.Min(Math.Max(seconds * 2, 120), cap * 2);
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>Where the window starts: what ended before it is not stored, and a full read of a calendar asks Google for events from here on (F7).</summary>
    public static DateTimeOffset WindowStart(DateTimeOffset now) => now.AddDays(-7);

    /// <summary>Events further away than this are not stored (the sync token cannot be combined with a time window, so the window is applied here).</summary>
    public static bool InWindow(DateTimeOffset now, DateTimeOffset start, DateTimeOffset end) => end > WindowStart(now) && start < now.AddDays(120);

    /// <summary>The same for an event that may repeat: a series is kept from its first day until its end (UNTIL), however long ago it began (the views expand it inside their window).</summary>
    public static bool InWindow(DateTimeOffset now, DateTimeOffset start, DateTimeOffset end, string? recur)
    {
        if (recur is null) return InWindow(now, start, end);
        if (start >= now.AddDays(120)) return false;
        var until = recur.Split(';').FirstOrDefault(p => p.StartsWith("UNTIL=", StringComparison.Ordinal));
        return until is null || !DateOnly.TryParseExact(until[6..], "yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var u) || u.ToDateTime(TimeOnly.MaxValue) > WindowStart(now).UtcDateTime;
    }
}

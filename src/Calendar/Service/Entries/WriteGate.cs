using Base.Core;
using Base.Data;
using Calendar.Entries;

namespace Calendar.Services;

/// <summary>
/// The rules of a write of an existing entry that the services say in words (ARCHITECTURE.md 2.2, rules C and E). <see cref="EntryWrites"/> and <see cref="Calendar.Google.GoogleWriter"/> ask them again. When a case is unclear: refused.
/// </summary>
internal static class WriteGate
{
    public static readonly Error ReadOnly = Error.Conflict("entry.read_only", "This entry belongs to a calendar that is only read.");
    public static readonly Error HasGuests = Error.Conflict("entry.has_guests", "This entry has guests: only the person changes or deletes it, on the page of the entry.");
    public static readonly Error AskGuests = Error.Conflict("entry.ask_guests", "This entry has guests. Say whether Google tells them.");
    public static readonly Error NotFreed = Error.Conflict("calendar.not_free", "The person has not allowed you to change entries of this calendar.");
    public static readonly Error Pending = Error.Conflict("entry.pending", "A change of this series is still on its way to Google. Try again in a moment.");
    public static readonly Error SameCalendar = Error.Conflict("entry.calendar_fixed", "An entry of a Google calendar is not moved to another calendar here.");

    /// <summary>Why Google's event is not the person's to change.</summary>
    public static Error Fixed(string why) => why switch
    {
        "invited" => Error.Conflict("entry.fixed_invited", "Somebody else organises this entry, so it is only read."),
        "locked" => Error.Conflict("entry.fixed_locked", "Google has locked this entry, so it is only read."),
        _ => Error.Conflict("entry.fixed_type", "Google keeps this kind of entry itself (a birthday, an absence, from a mail), so it is only read."),
    };

    /// <summary>The choice for the guests: "all" or "none", or nothing.</summary>
    public static bool NotifyOk(string? notify) => notify is null or "all" or "none";

    /// <summary>
    /// Whether this writer may change (<paramref name="tells"/>: the guests would hear of it) or delete the entry. Null lets the write go on.
    /// </summary>
    public static async ValueTask<Error?> CheckAsync(SqlTx tx, Author by, EntryRow e, bool tells, string? notify, CancellationToken ct)
    {
        if (!NotifyOk(notify)) return Error.Invalid("validation_failed", "The choice for the guests is \"all\" or \"none\".");
        var ai = by.Who == Author.Ai;
        if (e.GFixed is { } why) return Fixed(why);
        if (e.Readonly)
        {
            if (!e.Editable) return ReadOnly;
            if (ai && (e.CalendarId is not { } calendar || !await EntryWrites.AiMayAsync(tx, by.UserId, calendar, ct))) return NotFreed;
            // a repeating one that was just made here stands for the series until Google's dates come
            if (e.Recur is not null) return Pending;
            if (await SeriesWaitsAsync(tx, by.UserId, e.Id, ct)) return Pending;
        }
        if (e.Guests > 0)
        {
            if (ai) return HasGuests;
            if (tells && notify is null) return AskGuests;
        }
        return null;
    }

    /// <summary>
    /// Whether a step of a series waits that this entry is part of: one queued on it, one of the series it is a date of (also the new series of a split), or the taking back of a new series. What the person would change of such a date
    /// could be gone or written over when the step arrives, so it is refused.
    /// </summary>
    public static async ValueTask<bool> SeriesWaitsAsync(SqlTx tx, Guid userId, Guid entryId, CancellationToken ct) =>
        (await tx.QueryAsync("""
            select 1 from entry e join outbox o on o.user_id = e.user_id join entry x on x.id = o.entry_id and x.user_id = o.user_id
            where e.user_id = $1 and e.id = $2 and x.calendar_id = e.calendar_id and (
              o.google->>'kind' = any ($3) and (o.entry_id = e.id or o.google->>'target' = e.g_series or o.google->>'newId' = e.g_series)
              or o.google->>'kind' = 'delete' and x.recur is not null and x.readonly and e.g_series = coalesce(x.google_event_id, replace(x.id::text, '-', '')))
            limit 1
            """, r => r.GetInt32(0), ct, userId, entryId, Calendar.Google.GoogleWrite.Protected)).Count > 0;

    /// <summary>The same moment to the minute stays as it was: a form says no seconds, and a time the person did not change is not sent.</summary>
    public static CheckedEntry KeepTimes(CheckedEntry next, EntryRow was)
    {
        static DateTimeOffset Keep(DateTimeOffset now, DateTimeOffset before) => now.UtcTicks / TimeSpan.TicksPerMinute == before.UtcTicks / TimeSpan.TicksPerMinute ? before : now;
        return next with { Start = Keep(next.Start, was.StartsAt), End = Keep(next.End, was.EndsAt) };
    }
}

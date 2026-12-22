using Calendar.Entries;

namespace Calendar.Reminders;

/// <summary>One reminder that is due: the entry, the start of the occurrence it is about, the moment it was due and which of the entry's reminders it is (its minutes).</summary>
public sealed record DueReminder(EntryRow Entry, DateTimeOffset OccurrenceStart, DateTimeOffset DueAt, DateOnly Date, int Minutes);

/// <summary>When a reminder is due, as a pure function (no database, no clock). Only what became due in the last <see cref="Lookback"/> is sent: after a restart or a long stop an old reminder is dropped, never sent late.</summary>
public static class ReminderRules
{
    public static readonly TimeSpan Lookback = TimeSpan.FromMinutes(15);
    public const int MaxPerRound = 1000;

    public static List<DueReminder> Due(IEnumerable<EntryRow> rows, DateTimeOffset now)
    {
        var from = now - Lookback;
        var result = new List<DueReminder>();
        foreach (var e in rows)
        {
            if (e.DeletedAt is not null || e.State == "cancelled") continue;
            foreach (var minutes in e.Reminders ?? [])
            {
                if (minutes is < 0 or > EntryRules.MaxRemindMinutes) continue;
                var before = TimeSpan.FromMinutes(minutes);
                if (e.Recur is null)
                {
                    var due = e.StartsAt - before;
                    if (due > from && due <= now) result.Add(new(e, e.StartsAt, due, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(e.StartsAt, Zone(e.Zone)).DateTime), minutes));
                    continue;
                }
                foreach (var o in Recurrence.Expand(e.StartsAt, e.EndsAt, e.AllDay, e.Zone, e.Recur, e.Exdates ?? [], from + before, now + before + TimeSpan.FromSeconds(1), 20))
                {
                    var due = o.Start - before;
                    if (due > from && due <= now) result.Add(new(e, o.Start, due, o.Date, minutes));
                }
            }
        }
        return result.OrderBy(d => d.DueAt).Take(MaxPerRound).ToList();
    }

    private static TimeZoneInfo Zone(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var z) ? z : TimeZoneInfo.Utc;
}

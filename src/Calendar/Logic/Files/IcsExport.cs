using System.Security.Cryptography;
using System.Text;
using Base.Core.Ics;

namespace Calendar.Files;

/// <summary>An entry as an export needs it: its own values, and, when it came from a file, the file's UID and, for a changed date of a series, which date.</summary>
public sealed record ExportRow(Guid Id, string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay, bool Busy, string Zone, string? Location, string? Notes, string? Recur, DateOnly[] Exdates, int[] Reminders,
    DateTimeOffset Updated, string? Uid, string Rid, DateTimeOffset? RidAt);

/// <summary>A birthday of the person, as an export writes it: a yearly all-day date.</summary>
public sealed record ExportBirthday(Guid Id, string Name, int Month, int Day, int? Year);

/// <summary>
/// A calendar file (.ics) from the person's entries (ARCHITECTURE.md 3.12), with base's writer. Pure. Only what the entry itself holds goes in: title, times, place, note, repeat with removed and changed dates, reminders and busy or free.
/// Never an account, an id of Google, guests, a link or anything of somebody else. A colour is not written: base's writer has no field for one.
/// </summary>
public static class IcsExport
{
    public const string ProdId = "-//Calendar//Export//EN";

    /// <summary>The UID of an entry that did not come from a file: the same at every export, and it tells nothing about the entry's own id (from which Google's event id is made).</summary>
    public static string UidOf(Guid entry) => Convert.ToHexStringLower(SHA256.HashData(Encoding.ASCII.GetBytes("calendar:" + entry.ToString("N"))))[..32] + "@calendar";

    public static string Write(IReadOnlyList<ExportRow> rows, IReadOnlyList<ExportBirthday> birthdays, string? name, DateTimeOffset now)
    {
        // a changed date is written as such only when its series is in the file too; else it is a date of its own
        var series = rows.Where(r => r.Recur is not null && r.Uid is not null && r.Rid.Length == 0).GroupBy(r => r.Uid!).ToDictionary(g => g.Key, g => g.First());
        var changed = rows.Where(r => r.Rid.Length > 0 && r.RidAt is not null && r.Uid is not null && series.ContainsKey(r.Uid)).ToList();
        var changedDates = changed.ToLookup(r => r.Uid!, r => r.Rid);
        var events = new List<IcsEvent>(rows.Count + birthdays.Count);
        foreach (var r in rows)
        {
            if (changed.Contains(r))
            {
                var master = series[r.Uid!];
                var zone = ZoneOf(master.Zone);
                var rid = master.AllDay ? IcsTime.Date(Local(r.RidAt!.Value, zone), zone) : Time(r.RidAt!.Value, zone);
                events.Add(Event(r, r.Uid!) with { RecurrenceId = rid });
                continue;
            }
            var uid = r.Uid is null ? UidOf(r.Id) : r.Rid.Length == 0 ? r.Uid : UidOf(r.Id);
            var e = Event(r, uid);
            if (r.Recur is not null && IcsRule.Parse(r.Recur) is { } rule)
            {
                var zone = ZoneOf(r.Zone);
                var time = TimeZoneInfo.ConvertTime(r.Start, zone).TimeOfDay;
                // a date that stands in the file as a changed one is not taken out as well
                var replaced = r.Uid is null ? [] : changedDates[r.Uid].ToHashSet();
                var removed = r.Exdates.Where(d => !replaced.Contains(d.ToString("yyyyMMdd"))).Order()
                    .Select(d => r.AllDay ? IcsTime.Date(d, zone) : IcsTime.Zoned(d.ToDateTime(TimeOnly.FromTimeSpan(time)), zone)).ToList();
                e = e with { Rule = rule, ExDates = removed };
            }
            events.Add(e);
        }
        foreach (var b in birthdays)
        {
            var year = b.Year ?? 2000;
            var day = new DateOnly(year, b.Month, Math.Min(b.Day, DateTime.DaysInMonth(year, b.Month)));
            // 29 February is kept on the last day of February, as the app shows it
            var rule = IcsRule.Parse(b is { Month: 2, Day: 29 } ? "FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=-1" : "FREQ=YEARLY");
            events.Add(new IcsEvent { Uid = UidOf(b.Id), Summary = b.Name, Start = IcsTime.Date(day, TimeZoneInfo.Utc), End = IcsTime.Date(day.AddDays(1), TimeZoneInfo.Utc), Rule = rule, Free = true });
        }
        return IcsWriter.Write(events, new IcsWriteOptions(ProdId, now) { Name = name });
    }

    private static IcsEvent Event(ExportRow r, string uid)
    {
        var zone = ZoneOf(r.Zone);
        IcsTime start, end;
        if (r.AllDay)
        {
            var first = Local(r.Start, zone);
            start = IcsTime.Date(first, zone);
            end = IcsTime.Date(first.AddDays(Math.Max(1, (int)Math.Round((r.End - r.Start).TotalDays))), zone);
        }
        else (start, end) = (Time(r.Start, zone), Time(r.End, zone));
        return new IcsEvent
        {
            Uid = uid, Summary = r.Title, Start = start, End = end, Location = r.Location, Description = r.Notes, Free = !r.Busy, AlarmMinutes = r.Reminders, LastModified = r.Updated,
        };
    }

    private static TimeZoneInfo ZoneOf(string id) => TimeZoneInfo.TryFindSystemTimeZoneById(id, out var z) ? z : TimeZoneInfo.Utc;

    private static DateOnly Local(DateTimeOffset at, TimeZoneInfo zone) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);

    /// <summary>The wall-clock time of a zone; in UTC where that wall-clock time means another instant (the hour that comes twice when summer time ends).</summary>
    private static IcsTime Time(DateTimeOffset at, TimeZoneInfo zone)
    {
        var time = IcsTime.Zoned(TimeZoneInfo.ConvertTime(at, zone).DateTime, zone);
        return time.ToInstant() == at ? time : IcsTime.Utc(at);
    }

    /// <summary>The name of the download: letters, digits, blank, dash and underscore of the calendar's name; a name with an "@" (Google names a main calendar by the account's address) is never used.</summary>
    public static string FileName(string? calendar, DateOnly today)
    {
        var safe = calendar is null || calendar.Contains('@') ? "" : new string([.. calendar.Where(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_').Take(60)]).Trim();
        return (safe.Length == 0 ? "calendar" : safe) + "-" + today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) + ".ics";
    }
}

using Calendar.Planner;
using Calendar.TodoLine;

namespace Calendar.Entries;

/// <summary>One entry on one day of the schedule: for a timed entry the minute of the local day it starts (0 when it began on an earlier day), for an all-day entry <see cref="AllDay"/>.</summary>
public readonly record struct ScheduleItem(EntryDto Entry, int Start, bool AllDay);

/// <summary>A local day of the schedule with what it holds: the all-day entries first, then the timed ones in time order.</summary>
public readonly record struct ScheduleDay(DateOnly Day, IReadOnlyList<ScheduleItem> Items, IReadOnlyList<TodoDue>? Todo = null);

/// <summary>The pure part of the schedule and the month: which entries stand on which local day. No database, no page (ARCHITECTURE.md 1.4: a day is a date in the zone of the person's plan settings).</summary>
public static class ScheduleDays
{
    /// <summary>
    /// The days from <paramref name="from"/> for <paramref name="days"/> days that hold something, in order; a day with nothing is left out. An entry that spans several days stands on each of them (cut to the day); a cancelled one stands nowhere.
    /// <paramref name="todo"/> are To-Do's items with a due day: a day that holds only those stays in, and they come before everything (the page puts them first). Within a day the all-day entries come first (by title), then the timed ones by start (the longer first), then by title.
    /// </summary>
    public static List<ScheduleDay> Group(IReadOnlyList<EntryDto> entries, DateOnly from, int days, TimeZoneInfo zone, IReadOnlyList<TodoDue>? todo = null)
    {
        var result = new List<ScheduleDay>();
        for (var i = 0; i < days; i++)
        {
            var day = from.AddDays(i);
            var start = DayPlanner.ToInstant(day, TimeOnly.MinValue, zone);
            var end = DayPlanner.ToInstant(day.AddDays(1), TimeOnly.MinValue, zone);
            var allDay = new List<ScheduleItem>();
            var timed = new List<ScheduleItem>();
            foreach (var e in entries)
            {
                if (e.State == "cancelled" || e.Start >= end || e.End <= start) continue;
                if (e.AllDay) allDay.Add(new ScheduleItem(e, 0, true));
                else timed.Add(new ScheduleItem(e, e.Start < start ? 0 : Minute(e.Start, zone), false));
            }
            var due = todo is null ? null : todo.Where(t => t.Day == day).ToList();
            if (allDay.Count == 0 && timed.Count == 0 && (due is null || due.Count == 0)) continue;
            allDay.Sort(static (a, b) => string.CompareOrdinal(a.Entry.Title, b.Entry.Title));
            timed.Sort(static (a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : a.Entry.End != b.Entry.End ? b.Entry.End.CompareTo(a.Entry.End) : string.CompareOrdinal(a.Entry.Title, b.Entry.Title));
            allDay.AddRange(timed);
            result.Add(new ScheduleDay(day, allDay, due));
        }
        return result;
    }

    /// <summary>How many chips a month cell shows and how many more it counts: all of them up to <paramref name="max"/>, else one less than the maximum and "+n" (a "+1" would take the room of the chip it hides).</summary>
    public static (int Shown, int More) Cut(int total, int max = 3) => total <= max ? (total, 0) : (max - 1, total - (max - 1));

    /// <summary>"9:00" / "15:30": the time of a minute of the day on the schedule (no leading zero, as the approved mockup writes it).</summary>
    public static string Clock(int minute)
    {
        var m = ((minute % 1440) + 1440) % 1440;
        return (m / 60).ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + (m % 60).ToString("00", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static int Minute(DateTimeOffset instant, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        return local.Hour * 60 + local.Minute;
    }
}

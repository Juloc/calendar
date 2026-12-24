using Base.Core;
using Calendar.Entries;

namespace Calendar.Services;

/// <summary>
/// A change of the AI says what it changes: what it leaves out stays as it is, in every calendar (a real appointment must not lose its note because a model did not repeat it; an empty text removes it). Ending or shortening a repeat takes dates
/// away, which is a delete, and a delete asks: it is refused with the tool that does. The person's own pages send every value and are not asked here.
/// </summary>
internal static class AiKeeps
{
    public static CheckedEntry LeftOut(EntryInput said, CheckedEntry e, EntryRow was) => e with
    {
        Location = said.Location is null ? was.Location : e.Location, Notes = said.Notes is null ? was.Notes : e.Notes, Color = said.Color is null ? was.Color : e.Color,
        Reminders = said.Reminders is null && said.RemindMinutes is null ? was.Reminders : e.Reminders,
        Busy = said.Busy is null ? was.Busy : e.Busy, AllDay = said.AllDay is null ? was.AllDay : e.AllDay, Kind = said.Kind is null ? was.Kind : e.Kind,
        Recur = said.Recur is null ? was.Recur : e.Recur,
    };

    public static Error? Shortens(EntryRow was, CheckedEntry next, string delete) => was.Recur is not null && Takes(was, next)
        ? Error.Conflict("calendar.series_shorten", $"Nothing was changed: this would end or shorten a repeating entry, which counts as deleting. {delete} asks the person.")
        : null;

    private static bool Takes(EntryRow was, CheckedEntry next)
    {
        if (next.Recur is null || Recurrence.Check(was.Recur, fromGoogle: true) is not { } before || Recurrence.Check(next.Recur, fromGoogle: true) is not { } after) return true;
        static Dictionary<string, string> Parts(string rule) => rule.Split(';').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var (old, now) = (Parts(before), Parts(after));
        static string Base(Dictionary<string, string> p) => string.Join(';', p.Where(x => x.Key is not ("COUNT" or "UNTIL")).OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => x.Key + "=" + x.Value));
        if (Base(old) != Base(now)) return true;
        // an end only goes away or moves out
        if (now.TryGetValue("COUNT", out var count) && !(old.TryGetValue("COUNT", out var had) && int.Parse(count, System.Globalization.CultureInfo.InvariantCulture) >= int.Parse(had, System.Globalization.CultureInfo.InvariantCulture))) return true;
        if (now.TryGetValue("UNTIL", out var until) && !(old.TryGetValue("UNTIL", out var ended) && string.CompareOrdinal(until[..8], ended[..8]) >= 0)) return true;
        // a start that reaches the next date drops the first one; one that goes back by as much drops the last of a counted series
        var dates = Recurrence.Expand(was.StartsAt, was.EndsAt, was.AllDay, was.Zone, before, [], was.StartsAt.AddDays(-1), was.StartsAt.AddYears(3), 2);
        if (dates.Count < 2) return false;
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(was.Zone, out var z) ? z : TimeZoneInfo.Utc;
        var moved = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(next.Start, zone).DateTime).DayNumber - dates[0].Date.DayNumber;
        var gap = dates[1].Date.DayNumber - dates[0].Date.DayNumber;
        return moved >= gap || now.ContainsKey("COUNT") && -moved >= gap;
    }
}

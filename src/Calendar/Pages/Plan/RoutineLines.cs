using System.Globalization;
using Base.Ui;
using Calendar.Plans;

namespace Calendar.Pages;

/// <summary>The words of a routine: the line of its row and the values of the window's rows. Plain strings made from the texts of the page (the writer encodes them once).</summary>
internal static class RoutineLines
{
    private static readonly string[] DayKeys = ["dow.mon", "dow.tue", "dow.wed", "dow.thu", "dow.fri", "dow.sat", "dow.sun"];

    /// <summary>The quiet line of a row: "15 min · daily · 7–9", "90 min · Saturdays · 9–12", "15 min · a break after 90 min of dates".</summary>
    public static string Row(TextSet set, RoutineRow r)
    {
        var minutes = Minutes(set, r.Minutes);
        if (r.Kind == "break") return minutes + " · " + DateWords.Say(set, "routine.row.after", ("n", N(r.AfterWorkMinutes ?? 0)));
        var often = r.Times == 1 && r.DaysOfWeek != 127 && int.IsPow2(r.DaysOfWeek) ? DateWords.Plain(set, "routine.weekdays." + N(int.Log2(r.DaysOfWeek) + 1))
            : r.PerPeriod == "day" && r.Times == 1 && r.DaysOfWeek != 127 ? Days(set, r.DaysOfWeek)
            : Often(set, new RoutineRequest(r.Title, r.Kind, r.Minutes, r.PerPeriod, r.Times, r.DaysOfWeek));
        return minutes + " · " + often + " · " + Window(set, r.WindowFrom, r.WindowTo);
    }

    /// <summary>"30 min".</summary>
    public static string Minutes(TextSet set, int minutes) => N(minutes) + " " + DateWords.Plain(set, "routine.min");

    /// <summary>"daily", "5 times a week", "twice a day".</summary>
    public static string Often(TextSet set, RoutineRequest r)
    {
        var times = r.Times ?? 1;
        if (r.PerPeriod == "week") return DateWords.Say(set, "routine.per_week", ("n", N(times)));
        return times == 1 && (r.DaysOfWeek ?? 127) == 127 ? DateWords.Plain(set, "routine.daily") : DateWords.Say(set, "routine.per_day", ("n", N(times)));
    }

    /// <summary>"12–18 Uhr"; with minutes "07:30–09:00 Uhr".</summary>
    public static string Window(TextSet set, string from, string to)
    {
        var whole = from.EndsWith(":00", StringComparison.Ordinal) && to.EndsWith(":00", StringComparison.Ordinal);
        string Hour(string t) => whole && int.TryParse(t.AsSpan(0, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var h) ? N(h) : t;
        return DateWords.Say(set, "routine.window", ("from", Hour(from)), ("to", Hour(to)));
    }

    /// <summary>What "Genauer" holds that differs from the plain routine, else null.</summary>
    public static string? More(TextSet set, RoutineRequest r)
    {
        var parts = new List<string>(4);
        if (r.Kind == "break") parts.Add(DateWords.Say(set, "routine.after_work", ("n", N(r.AfterWorkMinutes ?? 0))));
        if (r.Flexible == false) parts.Add(DateWords.Plain(set, "routine.fixed"));
        if (r.MinGapMinutes > 0) parts.Add(DateWords.Say(set, "routine.gap", ("n", N(r.MinGapMinutes ?? 0))));
        if (Pages.Days.Parse(r.StartsOn) is { } starts) parts.Add(DateWords.Say(set, "routine.from", ("d", DateWords.Short(set, starts))));
        if (Pages.Days.Parse(r.EndsOn) is { } ends) parts.Add(DateWords.Say(set, "routine.until", ("d", DateWords.Short(set, ends))));
        return parts.Count == 0 ? null : string.Join(" · ", parts);
    }

    /// <summary>"Mon, Wed, Fri" from the mask of days (bit 0 is Monday, as the planner reads it).</summary>
    public static string Days(TextSet set, int mask)
    {
        var names = new List<string>(7);
        for (var i = 0; i < 7; i++)
            if ((mask & (1 << i)) != 0) names.Add(DateWords.Plain(set, DayKeys[i]));
        return string.Join(", ", names);
    }

    /// <summary>The sign of a day's state (<see cref="RoutineWeeks"/>).</summary>
    public static MarkState Mark(string state) => state switch
    {
        RoutineWeeks.Done => MarkState.Done, RoutineWeeks.Planned => MarkState.Planned, RoutineWeeks.Missed => MarkState.Missed, RoutineWeeks.Skipped => MarkState.Skipped, _ => MarkState.None,
    };

    private static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
}

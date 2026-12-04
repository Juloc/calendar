using System.Globalization;
using Base.Ui;
using Calendar.Plans;

namespace Calendar.Pages;

/// <summary>The words of a routine for its row: "45 min · 3 times a week · Mon, Wed, Fri · 17:00–20:00 · at a fixed time" and the line about how it went lately. Plain strings made from the texts of the page (the writer encodes them once).</summary>
internal static class RoutineLines
{
    private static readonly string[] DayKeys = ["dow.mon", "dow.tue", "dow.wed", "dow.thu", "dow.fri", "dow.sat", "dow.sun"];

    public static string Details(TextSet set, RoutineRow r)
    {
        var parts = new List<string>(5) { N(r.Minutes) + " " + DateWords.Plain(set, "routine.min") };
        if (r.Kind == "break") parts.Add(DateWords.Say(set, "routine.after_work", ("n", N(r.AfterWorkMinutes ?? 0))));
        else if (r.PerPeriod == "week") parts.Add(DateWords.Say(set, "routine.per_week", ("n", N(r.Times))));
        else if (r.Times > 1) parts.Add(DateWords.Say(set, "routine.per_day", ("n", N(r.Times))));
        else if (r.DaysOfWeek == 127) parts.Add(DateWords.Plain(set, "routine.every_day"));
        if (r.DaysOfWeek != 127) parts.Add(Days(set, r.DaysOfWeek));
        parts.Add(r.WindowFrom + "–" + r.WindowTo);
        if (!r.Flexible) parts.Add(DateWords.Plain(set, "routine.fixed"));
        return string.Join(" · ", parts);
    }

    /// <summary>"Mon, Wed, Fri" from the mask of days (bit 0 is Monday, as the planner reads it).</summary>
    public static string Days(TextSet set, int mask)
    {
        var names = new List<string>(7);
        for (var i = 0; i < 7; i++)
            if ((mask & (1 << i)) != 0) names.Add(DateWords.Plain(set, DayKeys[i]));
        return string.Join(", ", names);
    }

    public static string Stats(TextSet set, RoutineStats s) => s.WeekTotal + s.MonthTotal == 0
        ? DateWords.Plain(set, "routine.no_stats")
        : DateWords.Say(set, "routine.stats", ("wd", N(s.WeekDone)), ("wt", N(s.WeekTotal)), ("ws", N(s.WeekSkipped)), ("md", N(s.MonthDone)), ("mt", N(s.MonthTotal)));

    /// <summary>The test of the 0.x page: three or more skipped in the last four weeks, and at least half of the blocks due.</summary>
    public static bool OftenSkipped(RoutineStats s) => s.MonthSkipped >= 3 && s.MonthSkipped * 2 >= s.MonthTotal;

    private static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
}

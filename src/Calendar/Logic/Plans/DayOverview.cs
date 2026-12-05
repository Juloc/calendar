using System.Globalization;
using Calendar.Entries;

namespace Calendar.Planner;

/// <summary>
/// One line of the overview, neutral: <c>Key</c> says what it is (dates, routines, tasks, unplaced, warning, free), <c>Items</c> are the things (a time and a title each; for
/// "warning": kind, title, other, minutes, buffer), <c>More</c> how many were left out. The page words it in the language of the person (a key per line in de.js and en.js).
/// </summary>
public sealed record OverviewLine(string Key, IReadOnlyList<string> Items, int More = 0);

/// <summary>
/// The overview of a day made by plain code from the day's entries (ARCHITECTURE.md 6.4): at most six lines, at most 600 characters worded. Pure. It works without any AI;
/// a later slice lets the AI reword it, and a failed call leaves this.
/// </summary>
public static class DayOverview
{
    public const int MaxLines = 6, MaxChars = 600, MaxItems = 3, TitleChars = 24;
    private const int WordsPerLine = 40;          // what the page adds to a line (the wording around the items), counted generously

    public static IReadOnlyList<OverviewLine> Build(DateOnly day, TimeZoneInfo zone, IReadOnlyList<EntryDto> entries, IReadOnlyList<string> unplacedTitles, PlanWarning? warning)
    {
        var start = DayPlanner.ToInstant(day, new TimeOnly(0, 0), zone);
        var end = DayPlanner.ToInstant(day.AddDays(1), new TimeOnly(0, 0), zone);
        var today = entries.Where(e => e.Start < end && e.End > start && e.State is "planned" or "done").OrderByDescending(e => e.AllDay).ThenBy(e => e.Start).ThenBy(e => e.Title, StringComparer.Ordinal).ToList();
        string Item(EntryDto e) => (e.AllDay ? "" : TimeZoneInfo.ConvertTime(e.Start < start ? start : e.Start, zone).ToString("HH:mm", CultureInfo.InvariantCulture) + " ") + Cut(e.Title ?? "");

        var lines = new List<OverviewLine>();
        void Add(string key, IReadOnlyList<string> all, int max = MaxItems) { if (all.Count > 0) lines.Add(new(key, [.. all.Take(max)], Math.Max(0, all.Count - max))); }
        Add("dates", today.Where(e => e.Origin is not ("routine" or "task")).Select(Item).ToList());
        Add("routines", today.Where(e => e.Origin == "routine").Select(Item).ToList());
        Add("tasks", today.Where(e => e.Origin == "task").Select(Item).ToList());
        Add("unplaced", unplacedTitles.Select(Cut).ToList(), 2);
        if (warning is { Kind: "overlap" or "buffer" } w)
            lines.Add(new("warning", [w.Kind, Cut(w.Title ?? ""), Cut(w.Other ?? ""), w.Minutes.ToString(CultureInfo.InvariantCulture), w.Buffer.ToString(CultureInfo.InvariantCulture)]));
        if (lines.Count == 0) return [new("free", [])];

        // the worded text must stay short: while the estimate is too long, the longest list loses its last item
        while (Estimate(lines) > MaxChars)
        {
            var i = lines.Select((l, ix) => (l, ix)).Where(x => x.l.Key != "warning" && x.l.Items.Count > 1).OrderByDescending(x => x.l.Items.Sum(s => s.Length)).Select(x => x.ix).DefaultIfEmpty(-1).First();
            if (i < 0) break;
            lines[i] = lines[i] with { Items = [.. lines[i].Items.Take(lines[i].Items.Count - 1)], More = lines[i].More + 1 };
        }
        return lines.Take(MaxLines).ToList();
    }

    /// <summary>The length of the worded text, estimated: the items, a separator each, and a fixed wording per line.</summary>
    public static int Estimate(IReadOnlyList<OverviewLine> lines) => lines.Sum(l => WordsPerLine + l.Items.Sum(s => s.Length + 2) + (l.More > 0 ? 6 : 0));

    private static string Cut(string s) => s.Length <= TitleChars ? s : s[..(TitleChars - 1)].TrimEnd() + "…";
}

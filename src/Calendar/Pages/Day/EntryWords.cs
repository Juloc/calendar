using System.Globalization;
using Base.Ui;
using Calendar.Planner;

namespace Calendar.Pages;

// The words of a closed row of the entry window ("10 Min., 1 Std. und 1 Tag vorher", "Jede Woche am Dienstag, bis 3. März"). Pure: no database.
internal static class EntryWords
{
    /// <summary>"10 min, 1 hour and 1 day before"; null without a reminder.</summary>
    public static string? Reminders(TextSet set, IReadOnlyList<string> values)
    {
        var minutes = values.Select(v => int.TryParse(v, NumberStyles.None, CultureInfo.InvariantCulture, out var m) ? m : -1).Where(m => m >= 0).Distinct().Order().ToList();
        if (minutes.Count == 0) return null;
        var before = minutes.Where(m => m > 0).Select(m => m % 1440 == 0 ? Many(set, "entry.words.day", m / 1440) : m % 60 == 0 ? Many(set, "entry.words.hour", m / 60) : Many(set, "entry.words.minute", m)).ToList();
        var parts = new List<string>(2);
        if (minutes[0] == 0) parts.Add(DateWords.Plain(set, "entry.remind.0"));
        if (before.Count > 0) parts.Add(DateWords.Say(set, "entry.words.before", ("list", Listed(set, before))));
        return Listed(set, parts);
    }

    /// <summary>The repeat in words; null when the entry does not repeat.</summary>
    public static string? Repeat(TextSet set, Sheet s)
    {
        if (s.Repeat == "keep") return DateWords.Plain(set, "entry.repeat.keep");
        var day = Days.Parse(s.Date);
        var weekday = day is { } d ? DateWords.Plain(set, "date.wd." + Days.Weekday(d)) : "";
        string words;
        switch (s.Repeat)
        {
            case "daily": words = DateWords.Plain(set, "entry.repeat.daily"); break;
            case "weekly": words = day is null ? DateWords.Plain(set, "entry.repeat.weekly") : DateWords.Say(set, "entry.words.weekly", ("wd", weekday)); break;
            case "monthly": words = day is { } m ? DateWords.Say(set, "entry.words.monthly", ("d", m.Day.ToString(CultureInfo.InvariantCulture))) : DateWords.Plain(set, "entry.repeat.monthly"); break;
            case "yearly": words = day is { } y ? DateWords.Say(set, "entry.words.yearly", ("day", DayMonth(set, y))) : DateWords.Plain(set, "entry.repeat.yearly"); break;
            case "custom":
                var unit = s.Unit.Length == 0 ? "week" : s.Unit;
                words = DateWords.Say(set, "entry.repeat.every_n", ("n", s.Every), ("unit", DateWords.Plain(set, "entry.repeat.unit." + unit)));
                words = words.Length == 0 ? words : char.ToUpperInvariant(words[0]) + words[1..];
                if (unit == "week" && day is not null) words = DateWords.Say(set, "entry.words.on", ("what", words), ("wd", weekday));
                break;
            default: return null;
        }
        if (Days.Parse(s.Until) is not { } until) return words;
        var last = DayMonth(set, until);
        if (day is null || until.Year != day.Value.Year) last += " " + until.Year.ToString(CultureInfo.InvariantCulture);
        return DateWords.Say(set, "entry.words.until", ("what", words), ("day", last));
    }

    /// <summary>"Colour of the calendar · busy".</summary>
    public static string Look(TextSet set, Sheet s) =>
        DateWords.Plain(set, s.Color.Length == 0 ? "entry.color.none" : "entry.color." + s.Color) + " · " + DateWords.Plain(set, s.Busy ? "entry.words.busy" : "entry.words.free");

    private static string DayMonth(TextSet set, DateOnly d) => DateWords.Say(set, "entry.words.day_month", ("d", d.Day.ToString(CultureInfo.InvariantCulture)), ("month", DateWords.Plain(set, "date.month." + d.Month)));

    private static string Many(TextSet set, string key, int n) => DateWords.Say(set, key + (n == 1 ? ".one" : ".other"), ("n", n.ToString(CultureInfo.InvariantCulture)));

    private static string Listed(TextSet set, IReadOnlyList<string> parts) =>
        parts.Count < 2 ? string.Concat(parts) : DateWords.Say(set, "entry.words.and", ("first", string.Join(", ", parts.Take(parts.Count - 1))), ("last", parts[^1]));
}

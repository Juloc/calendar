using System.Globalization;
using System.Text.RegularExpressions;

namespace Calendar.Entries;

/// <summary>What a quick entry line says. <see cref="Day"/>, <see cref="Start"/> and <see cref="End"/> are null when the line does not name them; <see cref="Recognised"/> is false when nothing but a title was found.</summary>
public sealed record QuickResult(string Title, DateOnly? Day, TimeOnly? Start, TimeOnly? End, bool AllDay, string? Recur)
{
    public bool Recognised => Day is not null || Start is not null || AllDay || Recur is not null;
}

/// <summary>
/// The quick entry without AI: one line in German or English ("Zahnarzt Fr 15 Uhr", "Dentist tomorrow 3pm", "Meeting 14:30-15:15", "jeden Montag 8 Uhr Schule", "Party 24.12.") turned into title, day, times and repeat by patterns.
/// Pure: the day of "today" is given. What is not understood stays in the title; nothing is guessed beyond the patterns. No time but a day or a repeat means all day; no end means 60 minutes.
/// </summary>
public static class QuickEntry
{
    public const int MaxLine = 300, DefaultMinutes = 60;
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);
    private const RegexOptions O = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

    private static readonly (string[] Names, DayOfWeek Day)[] Weekdays =
    [
        (["montag", "monday", "mon"], DayOfWeek.Monday), (["dienstag", "tuesday", "tue", "tues"], DayOfWeek.Tuesday), (["mittwoch", "wednesday", "wed"], DayOfWeek.Wednesday),
        (["donnerstag", "thursday", "thu", "thur", "thurs"], DayOfWeek.Thursday), (["freitag", "friday", "fri"], DayOfWeek.Friday), (["samstag", "sonnabend", "saturday", "sat"], DayOfWeek.Saturday),
        (["sonntag", "sunday", "sun"], DayOfWeek.Sunday),
    ];
    private static readonly Dictionary<string, DayOfWeek> ShortDe = new() { ["mo"] = DayOfWeek.Monday, ["di"] = DayOfWeek.Tuesday, ["mi"] = DayOfWeek.Wednesday, ["do"] = DayOfWeek.Thursday, ["fr"] = DayOfWeek.Friday, ["sa"] = DayOfWeek.Saturday, ["so"] = DayOfWeek.Sunday };
    private static readonly string[][] Months =
    [
        ["januar", "jänner", "january", "jan"], ["februar", "february", "feb"], ["märz", "maerz", "march", "mär", "mar"], ["april", "apr"], ["mai", "may"], ["juni", "june", "jun"],
        ["juli", "july", "jul"], ["august", "aug"], ["september", "sept", "sep"], ["oktober", "october", "okt", "oct"], ["november", "nov"], ["dezember", "december", "dez", "dec"],
    ];

    private static string Alt(IEnumerable<string> words) => string.Join('|', words.OrderByDescending(w => w.Length).Select(Regex.Escape));
    private static readonly string WeekdayAlt = Alt(Weekdays.SelectMany(w => w.Names));
    private static readonly string MonthAlt = Alt(Months.SelectMany(m => m));

    public static QuickResult Parse(string? line, DateOnly today)
    {
        var text = (line ?? "").Trim();
        if (text.Length > MaxLine) text = text[..MaxLine];
        try { return Run(text, today); }
        catch (RegexMatchTimeoutException) { return new(text, null, null, null, false, null); }
    }

    private static QuickResult Run(string text, DateOnly today)
    {
        DateOnly? day = null; TimeOnly? start = null, end = null; var allDay = false; var dayPart = false; string? recur = null; int? minutes = null;

        // 1. all day
        text = Take(text, @"\b(?:ganzt(?:ä|ae)gig|ganzen\s+tag|all[\s-]?day)\b", _ => allDay = true);

        // 2. repeat: "jeden Montag", "every day", "täglich", "alle 2 Wochen", "every 2 weeks"
        DayOfWeek? repeatDay = null;
        text = Take(text, $@"\b(?:jede[nrs]?|every)\s+(?<d>{WeekdayAlt})\b", m => { repeatDay = WeekdayOf(m.Groups["d"].Value); recur = "FREQ=WEEKLY;BYDAY=" + Recurrence.Code(repeatDay.Value); });
        if (recur is null)
            text = Take(text, @"\b(?:(?:jede[nrs]?|every)(?:\s+(?<o>other|zweite[nrs]?))?|alle|every)\s*(?<n>\d{1,2}|zwei|drei|vier)?\s*(?<u>tage?|tagen|days?|wochen?|weeks?|monate?n?|months?|jahre?n?|years?)\b", m =>
            {
                var n = m.Groups["n"].Value.ToLowerInvariant() switch { "" => m.Groups["o"].Success ? 2 : 1, "zwei" => 2, "drei" => 3, "vier" => 4, var s => int.Parse(s, CultureInfo.InvariantCulture) };
                var u = m.Groups["u"].Value.ToLowerInvariant();
                var freq = u.StartsWith("tag") || u.StartsWith("day") ? "DAILY" : u.StartsWith("woche") || u.StartsWith("week") ? "WEEKLY" : u.StartsWith("monat") || u.StartsWith("month") ? "MONTHLY" : "YEARLY";
                if (n is >= 1 and <= 99) recur = "FREQ=" + freq + (n > 1 ? ";INTERVAL=" + n.ToString(CultureInfo.InvariantCulture) : "");
            });
        if (recur is null)
            text = Take(text, @"\b(?<f>t(?:ä|ae)glich|daily|w(?:ö|oe)chentlich|weekly|monatlich|monthly|j(?:ä|ae)hrlich|yearly|annually)\b", m =>
            {
                var f = m.Groups["f"].Value.ToLowerInvariant();
                recur = "FREQ=" + (f.StartsWith('t') || f == "daily" ? "DAILY" : f.StartsWith('w') ? "WEEKLY" : f.StartsWith("mon") ? "MONTHLY" : "YEARLY");
            });

        // 3. a date: 2026-12-24, 24.12. / 24.12.2026, "24. Dezember", "Dec 24", "in 3 days"
        text = Take(text, @"(?<![\d.:-])(?<y>\d{4})-(?<m>\d{2})-(?<d>\d{2})(?![\d:])", m => day ??= Make(Int(m, "y"), Int(m, "m"), Int(m, "d"), today, yearGiven: true));
        text = Take(text, @"(?:\b(?:am|on|den|bis)\s+)?(?<![\d.:])(?<d>\d{1,2})\.(?<m>\d{1,2})\.?(?:(?<y>\d{4}|\d{2})(?![\d:]))?(?![\d:])", m =>
        {
            if (day is not null) return;
            var y = m.Groups["y"].Success ? (m.Groups["y"].Value.Length == 2 ? 2000 + Int(m, "y") : Int(m, "y")) : 0;
            day = Make(y, Int(m, "m"), Int(m, "d"), today, yearGiven: y != 0);
        }, accept: m => Int(m, "m") is >= 1 and <= 12 && Int(m, "d") is >= 1 and <= 31
            && !Regex.IsMatch(text[(m.Index + m.Length)..], @"^\s?(?:h|hr|hrs|hours?|std|stunden?|min|uhr)\b", O, Limit)          // "1.5 hours" and "14.30 Uhr" are no dates
            && !Regex.IsMatch(text[..m.Index], @"(?:\b(?:um|at|ab|von|from)|@)\s*$", O, Limit));                                  // "um 10.05" is a time
        text = Take(text, $@"(?:\b(?:am|on|den|the)\s+)?(?<![\d.:])(?<d>\d{{1,2}})(?:st|nd|rd|th)?\.?\s*(?:of\s+)?(?<mo>{MonthAlt})\b\.?(?:,?\s+(?<y>\d{{4}}))?", m => day ??= Make(m.Groups["y"].Success ? Int(m, "y") : 0, MonthOf(m.Groups["mo"].Value), Int(m, "d"), today, m.Groups["y"].Success));
        text = Take(text, $@"(?:\b(?:am|on)\s+)?\b(?<mo>{MonthAlt})\b\.?\s+(?<d>\d{{1,2}})(?:st|nd|rd|th)?\b(?![:.]\d)(?!\s?(?:am|pm|uhr)\b)(?:,?\s+(?<y>\d{{4}}))?", m => day ??= Make(m.Groups["y"].Success ? Int(m, "y") : 0, MonthOf(m.Groups["mo"].Value), Int(m, "d"), today, m.Groups["y"].Success));
        text = Take(text, @"\b(?:in)\s+(?<n>\d{1,3})\s+(?<u>tagen?|days?|wochen?|weeks?)\b", m => day ??= today.AddDays(Int(m, "n") * (m.Groups["u"].Value.StartsWith("w", StringComparison.OrdinalIgnoreCase) ? 7 : 1)));

        // 4. a day by name: today, tomorrow, the day after, a weekday ("Fr", "next friday", "am Freitag")
        text = Take(text, @"\b(?:(?:the\s+)?day\s+after\s+tomorrow|(?:ü|ue)bermorgen)\b", _ => day ??= today.AddDays(2));
        text = Take(text, @"\b(?:heute|today)\s+(?:morgen|früh|frueh|morning)\b", _ => { day ??= today; dayPart = true; });          // "heute Morgen" is today, in the morning
        text = Take(text, @"\b(?:tomorrow|tmrw|morgen)(?:\s+(?:früh|frueh|vormittag|morning)\b)?", m => { day ??= today.AddDays(1); if (m.Value.Contains(' ')) dayPart = true; });
        text = Take(text, @"\b(?:heute|today)\b", _ => day ??= today);
        text = Take(text, $@"(?:\b(?<pre>am|on|next|n(?:ä|ae)chste[nrm]?|kommende[nrm]?)\s+)?\b(?<d>{WeekdayAlt})\b(?<dot>\.?)", m =>
        {
            var wd = WeekdayOf(m.Groups["d"].Value);
            var next = m.Groups["pre"].Value.StartsWith("n", StringComparison.OrdinalIgnoreCase) || m.Groups["pre"].Value.StartsWith("k", StringComparison.OrdinalIgnoreCase);
            if (repeatDay is null) day ??= NextWeekday(today, wd, next);
        });
        text = Take(text, @"(?<![\p{L}\d])(?<d>Mo|Di|Mi|Do|Fr|Sa|So)(?<dot>\.?)(?![\p{L}\d])", m => day ??= NextWeekday(today, ShortDe[m.Groups["d"].Value.ToLowerInvariant()], false),
            accept: m => m.Groups["dot"].Length > 0 || Regex.IsMatch(text[(m.Index + m.Length)..], @"^\s*(?:\d|um\b|at\b|am\b|ab\b)", O, Limit));          // "Do the taxes" is no Thursday: a short weekday needs a dot or a time after it
        if (repeatDay is { } rd && day is null) day = NextWeekday(today, rd, false);

        // 5. a time or a range: "15 Uhr", "15:30", "3pm", "14:30-15:15", "14-15 Uhr", "10 bis 11:30", "from 9 to 10"
        const string T = @"(?<![\d:.])(\d{1,2})(?:(?::|(?<=(?:\b(?:um|at|ab|von|from)|@)\s*\d{1,2})\.)(\d{2}))?(?:\s?(pm|uhr)|(am))?(?![\d:])";          // "3pm", "15 Uhr", "3am" (a loose "am" is German "at the")
        var range = new Regex(@"(?:\b(?:um|at|ab|from|von)\s+)?" + T + @"\s*(?:-|–|—|bis|to|until|till)\s*" + T, O, Limit);
        if (range.Match(text) is { Success: true } rm)
        {
            var s1 = (rm.Groups[3].Value + rm.Groups[4].Value).ToLowerInvariant(); var s2 = (rm.Groups[7].Value + rm.Groups[8].Value).ToLowerInvariant();
            var explicit1 = rm.Groups[2].Success || s1.Length > 0; var explicit2 = rm.Groups[6].Success || s2.Length > 0;
            var a = Clock(rm.Groups[1].Value, rm.Groups[2].Value, s1.Length > 0 ? s1 : s2);
            var b = Clock(rm.Groups[5].Value, rm.Groups[6].Value, s2.Length > 0 ? s2 : s1);
            // a bare side takes the other's am/pm only when that keeps start before end ("10-2pm" is 10:00-14:00, "7-9pm" is 19:00-21:00)
            if (a is { } ta && b is { } tb && ta >= tb)
            {
                if (s1.Length == 0 && s2 is "am" or "pm" && Clock(rm.Groups[1].Value, rm.Groups[2].Value, s2 == "pm" ? "am" : "pm") is { } a2 && a2 < tb) a = a2;
                else if (s2.Length == 0 && s1 is "am" or "pm" && Clock(rm.Groups[5].Value, rm.Groups[6].Value, s1 == "pm" ? "am" : "pm") is { } b2 && b2 > ta) b = b2;
            }
            if (a is not null && b is not null && (explicit1 || explicit2)) { start = a; end = b; text = Cut(text, rm); }
        }
        if (start is null)
        {
            var single = new Regex(@"(?<pre>\b(?:um|at|ab|from|von|@)\s*)?" + T, O, Limit);
            foreach (Match sm in single.Matches(text))
            {
                var suffix = sm.Groups[3].Value + sm.Groups[4].Value;
                var bare = dayPart && Regex.IsMatch(text[(sm.Index + sm.Length)..], @"^\s?(?!(?:h|hr|hrs|hours?|std|stunden?|min|uhr)\b)", O, Limit);          // "morgen früh 8": a bare hour after a part of the day
                if (!(sm.Groups[2].Success || suffix.Length > 0 || sm.Groups["pre"].Success || bare)) continue;
                if (Clock(sm.Groups[1].Value, sm.Groups[2].Value, suffix) is { } t) { start = t; text = Cut(text, sm); break; }
            }
        }

        // 6. a length: "30 min", "2 Stunden", "for 1.5 hours"
        text = Take(text, @"(?:\b(?:für|fuer|for|dauer)\s+)?(?<![\d:.])(?<n>\d{1,3}(?:[.,]\d)?)\s?(?<u>min(?:uten|utes|s)?|std\.?|stunden?|hours?|hrs?|h)\b", m =>
        {
            var n = double.Parse(m.Groups["n"].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
            minutes = (int)Math.Round(m.Groups["u"].Value.StartsWith("m", StringComparison.OrdinalIgnoreCase) ? n : n * 60);
        }, accept: m => start is not null || day is not null);

        // 7. the rest is the title: the little words of the patterns are cut where they stand at the ends
        var title = Regex.Replace(text, @"\s{2,}", " ", O, Limit).Trim(' ', ',', ';', '-', '–', '—', ':');
        title = Regex.Replace(title, @"^(?:um|at|am|on|ab|den|für|for|von|from|bis|to|next|jeden?|jede|every)\s+|\s+(?:um|at|am|on|ab|den|für|for|von|from|bis|to|next|jeden?|jede|every|in)$", "", O, Limit).Trim(' ', ',', ';', '-', '–', '—', ':');

        if (start is null && end is null) { allDay = allDay || day is not null || recur is not null; }
        else { allDay = false; }
        if (allDay) { start = null; end = null; }
        else if (start is { } st)
        {
            if (end is null)
            {
                var len = Math.Clamp(minutes ?? DefaultMinutes, 1, 24 * 60 - 1);
                var e = st.AddMinutes(len);
                end = e > st ? e : new TimeOnly(23, 59);                   // an entry stays on its day: what would pass midnight ends at 23:59
            }
            if (end <= start) end = new TimeOnly(23, 59);
        }
        return new(title, day, start, end, allDay, recur);
    }

    private static string Take(string text, string pattern, Action<Match> on, Func<Match, bool>? accept = null)
    {
        foreach (Match m in Regex.Matches(text, pattern, O, Limit))
        {
            if (accept is not null && !accept(m)) continue;
            on(m);
            return Cut(text, m);
        }
        return text;
    }

    private static string Cut(string text, Match m) => (text[..m.Index] + " " + text[(m.Index + m.Length)..]).Trim();

    private static int Int(Match m, string group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);

    private static DayOfWeek WeekdayOf(string word) => Weekdays.First(w => w.Names.Contains(word.ToLowerInvariant())).Day;

    private static int MonthOf(string word) => Array.FindIndex(Months, m => m.Contains(word.ToLowerInvariant())) + 1;

    /// <summary>The next day with this weekday: today counts, unless "next" was said (then the following one).</summary>
    private static DateOnly NextWeekday(DateOnly today, DayOfWeek wd, bool strictlyAfter)
    {
        var diff = ((int)wd - (int)today.DayOfWeek + 7) % 7;
        if (diff == 0 && strictlyAfter) diff = 7;
        return today.AddDays(diff);
    }

    /// <summary>A date; without a year it is the next one that is not past (24.12. in January is this year's, 5.1. in December is next year's). A date that does not exist is none.</summary>
    private static DateOnly? Make(int year, int month, int d, DateOnly today, bool yearGiven)
    {
        try
        {
            if (yearGiven) return year is >= 2000 and <= 2100 ? new DateOnly(year, month, d) : null;
            var date = new DateOnly(today.Year, month, d);
            return date < today ? new DateOnly(today.Year + 1, month, d) : date;
        }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    private static TimeOnly? Clock(string hour, string minute, string suffix)
    {
        if (!int.TryParse(hour, NumberStyles.None, CultureInfo.InvariantCulture, out var h)) return null;
        var m = minute.Length > 0 && int.TryParse(minute, NumberStyles.None, CultureInfo.InvariantCulture, out var mm) ? mm : 0;
        var s = suffix.ToLowerInvariant();
        if (s is "am" or "pm") { if (h is < 1 or > 12) return null; h = h % 12 + (s == "pm" ? 12 : 0); }
        return h is >= 0 and <= 23 && m is >= 0 and <= 59 ? new TimeOnly(h, m) : null;
    }
}

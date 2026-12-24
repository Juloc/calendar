using System.Globalization;
using Calendar.Fixed;

namespace Calendar.Entries;

/// <summary>A repeat rule the entry sheet can show: the part of RFC 5545 that a person needs. <see cref="Days"/> is for weekly rules only.</summary>
public sealed record RecurRule(string Freq, int Interval, IReadOnlyList<DayOfWeek> Days, DateOnly? Until, int? Count);

/// <summary>One occurrence of a series: where it is in time and its local date (in the zone of the entry).</summary>
public sealed record SeriesOccurrence(DateTimeOffset Start, DateTimeOffset End, DateOnly Date);

/// <summary>
/// The repeat of an entry as pure functions (no database): checking a rule, writing it, and expanding a series into the occurrences of a window. The expansion is the reader of feeds (<see cref="IcsParser"/>): one rule engine for both,
/// time zone aware (a series keeps its local time over a change of summer time), with a cap per window.
/// </summary>
public static class Recurrence
{
    public const int MaxRule = 200, MaxExdates = 500, MaxPerWindow = 500, MaxInterval = 99, MaxCount = 999;
    private static readonly string[] Codes = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];            // index = (int)DayOfWeek
    private static readonly string[] Freqs = ["DAILY", "WEEKLY", "MONTHLY", "YEARLY"];

    public static string Code(DayOfWeek d) => Codes[(int)d];

    /// <summary>
    /// Checks a rule and returns it in one canonical form, or null when it is not valid. The person's rules are the small set (FREQ, INTERVAL, BYDAY for weekly, UNTIL as a date, COUNT, not both);
    /// with <paramref name="fromGoogle"/> a rule of Google's own app is taken too (BYMONTHDAY, BYMONTH, ordinals in BYDAY, UNTIL with a time), so that it is shown and kept as it is.
    /// </summary>
    public static string? Check(string? text, bool fromGoogle = false)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var t = text.Trim();
        if (t.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase)) t = t[6..];
        if (t.Length is 0 or > MaxRule) return null;
        var parts = new Dictionary<string, string>();
        foreach (var p in t.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = p.Split('=', 2);
            if (kv.Length != 2 || kv[1].Length == 0 || !parts.TryAdd(kv[0].ToUpperInvariant(), kv[1].ToUpperInvariant())) return null;
        }
        string[] allowed = fromGoogle ? ["FREQ", "INTERVAL", "BYDAY", "UNTIL", "COUNT", "BYMONTHDAY", "BYMONTH", "WKST"] : ["FREQ", "INTERVAL", "BYDAY", "UNTIL", "COUNT"];
        if (parts.Keys.Any(k => !allowed.Contains(k)) || !parts.TryGetValue("FREQ", out var freq) || !Freqs.Contains(freq)) return null;
        var interval = 1;
        if (parts.TryGetValue("INTERVAL", out var iv) && (!int.TryParse(iv, NumberStyles.None, CultureInfo.InvariantCulture, out interval) || interval is < 1 or > MaxInterval)) return null;
        string? byday = null;
        if (parts.TryGetValue("BYDAY", out var bd))
        {
            if (freq != "WEEKLY" && !fromGoogle) return null;
            var items = bd.Split(',');
            if (items.Length is 0 or > 7) return null;
            foreach (var i in items)
            {
                var code = i.Length >= 2 ? i[^2..] : "";
                if (!Codes.Contains(code)) return null;
                if (i.Length > 2 && (!fromGoogle || !int.TryParse(i[..^2], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var ord) || ord is 0 or < -5 or > 5)) return null;
            }
            if (items.Distinct().Count() != items.Length) return null;
            byday = freq == "WEEKLY" && items.All(i => i.Length == 2) ? string.Join(',', items.OrderBy(i => (Array.IndexOf(Codes, i) + 6) % 7)) : string.Join(',', items);
        }
        int? count = null; string? until = null;
        if (parts.TryGetValue("COUNT", out var cv))
        {
            if (!int.TryParse(cv, NumberStyles.None, CultureInfo.InvariantCulture, out var c) || c is < 1 or > MaxCount) return null;
            count = c;
        }
        if (parts.TryGetValue("UNTIL", out var uv))
        {
            if (count is not null) return null;                              // both ends at once: refused (the rule says "not both")
            var ok = uv.Length == 8 || (fromGoogle && uv.Length is 15 or 16);
            if (!ok || !uv.Take(8).All(char.IsAsciiDigit) || !DateOnly.TryParseExact(uv[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) || d.Year is < 2000 or > 2100) return null;
            until = d.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        }
        var extra = "";
        if (fromGoogle)
        {
            if (parts.TryGetValue("BYMONTHDAY", out var md)) { if (!Ints(md, -31, 31)) return null; extra += ";BYMONTHDAY=" + md; }
            if (parts.TryGetValue("BYMONTH", out var mo)) { if (!Ints(mo, 1, 12)) return null; extra += ";BYMONTH=" + mo; }
        }
        var s = "FREQ=" + freq + (interval > 1 ? ";INTERVAL=" + interval.ToString(CultureInfo.InvariantCulture) : "") + (byday is null ? "" : ";BYDAY=" + byday) + extra
            + (until is null ? "" : ";UNTIL=" + until) + (count is null ? "" : ";COUNT=" + count.Value.ToString(CultureInfo.InvariantCulture));
        return s.Length <= MaxRule ? s : null;
    }

    private static bool Ints(string v, int min, int max) => v.Split(',').Length <= 31 && v.Split(',').All(x => int.TryParse(x, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max && n != 0);

    /// <summary>Whether two rules mean the same dates, each beside its own start: what the rule leaves unsaid is the start's (a weekly rule without BYDAY is its weekday), so "FREQ=WEEKLY" and "FREQ=WEEKLY;BYDAY=FR" of a Friday are one.</summary>
    public static bool SameDates(string a, DateTimeOffset startA, string b, DateTimeOffset startB, string zoneId)
    {
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var z) ? z : TimeZoneInfo.Utc;
        string? Full(string text, DateTimeOffset start)
        {
            if (Check(text, fromGoogle: true) is not { } canonical) return null;
            var parts = canonical.Split(';').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
            var local = TimeZoneInfo.ConvertTime(start, zone);
            if (parts.TryGetValue("INTERVAL", out var interval) && interval == "1") parts.Remove("INTERVAL");
            if (!parts.ContainsKey("INTERVAL")) parts.Remove("WKST");
            var day = local.Day.ToString(CultureInfo.InvariantCulture);
            if (parts["FREQ"] == "WEEKLY") parts.TryAdd("BYDAY", Code(local.DayOfWeek));
            if (parts["FREQ"] == "MONTHLY" && !parts.ContainsKey("BYDAY")) parts.TryAdd("BYMONTHDAY", day);
            if (parts["FREQ"] == "YEARLY" && !parts.ContainsKey("BYDAY")) { parts.TryAdd("BYMONTH", local.Month.ToString(CultureInfo.InvariantCulture)); parts.TryAdd("BYMONTHDAY", day); }
            return string.Join(';', parts.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key + "=" + p.Value));
        }
        return Full(a, startA) is { } one && one == Full(b, startB);
    }

    /// <summary>The rule as the entry sheet shows it; null when the rule has more than the sheet can show (Google's own rules): then the sheet keeps it as it is.</summary>
    public static RecurRule? Parse(string? canonical)
    {
        if (Check(canonical) is not { } c || c != canonical?.Trim()) return null;
        var d = c.Split(';').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        return new(d["FREQ"], d.TryGetValue("INTERVAL", out var iv) ? int.Parse(iv, CultureInfo.InvariantCulture) : 1,
            d.TryGetValue("BYDAY", out var bd) ? bd.Split(',').Select(x => (DayOfWeek)Array.IndexOf(Codes, x)).ToList() : [],
            d.TryGetValue("UNTIL", out var u) ? DateOnly.ParseExact(u, "yyyyMMdd", CultureInfo.InvariantCulture) : null,
            d.TryGetValue("COUNT", out var cn) ? int.Parse(cn, CultureInfo.InvariantCulture) : null);
    }

    public static string Format(RecurRule r) =>
        "FREQ=" + r.Freq + (r.Interval > 1 ? ";INTERVAL=" + r.Interval.ToString(CultureInfo.InvariantCulture) : "")
        + (r.Freq == "WEEKLY" && r.Days.Count > 0 ? ";BYDAY=" + string.Join(',', r.Days.Distinct().OrderBy(x => ((int)x + 6) % 7).Select(Code)) : "")
        + (r.Until is { } u ? ";UNTIL=" + u.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : "") + (r.Count is { } c ? ";COUNT=" + c.ToString(CultureInfo.InvariantCulture) : "");

    /// <summary>The occurrences of a series inside [from, to), at most <paramref name="cap"/>. Local time stays the same over a change of summer time; a day that does not exist moves forward by an hour; a date in <paramref name="exdates"/> is left out.</summary>
    public static List<SeriesOccurrence> Expand(DateTimeOffset start, DateTimeOffset end, bool allDay, string zoneId, string recur, IEnumerable<DateOnly> exdates, DateTimeOffset from, DateTimeOffset to, int cap = MaxPerWindow)
    {
        if (Check(recur, fromGoogle: true) is not { } rule) return [];
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var z) ? z : TimeZoneInfo.Utc;
        var local = TimeZoneInfo.ConvertTime(start, zone).DateTime;
        if (allDay) local = local.Date;
        var duration = allDay ? TimeSpan.FromDays(Math.Max(1, Math.Round((end - start).TotalDays))) : end - start;
        var dict = rule.Split(';').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);
        var tod = local.TimeOfDay;
        var ex = exdates.Select(d => d.ToDateTime(TimeOnly.MinValue) + tod).ToHashSet();
        var ev = new FeedEvent("series", "", local, zone, allDay, duration, dict, ex, null, false);
        List<Occurrence> found;
        try { found = IcsParser.Expand([ev], from, to); }
        catch (IcsTooComplexException) { return []; }
        return found.OrderBy(o => o.Start).Take(Math.Clamp(cap, 1, MaxPerWindow)).Select(o => new SeriesOccurrence(o.Start, o.End, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(o.Start, zone).DateTime))).ToList();
    }

    /// <summary>The occurrence of a series on a local date, or null when there is none (the rule does not reach it, or it was taken out).</summary>
    public static SeriesOccurrence? On(DateTimeOffset start, DateTimeOffset end, bool allDay, string zoneId, string recur, IEnumerable<DateOnly> exdates, DateOnly date)
    {
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var z) ? z : TimeZoneInfo.Utc;
        var from = new DateTimeOffset(date.ToDateTime(TimeOnly.MinValue), zone.GetUtcOffset(date.ToDateTime(TimeOnly.MinValue))).AddHours(-3);
        var occ = Expand(start, end, allDay, zoneId, recur, exdates, from, from.AddDays(1).AddHours(6), 10);
        return occ.FirstOrDefault(o => o.Date == date);
    }

    // ---------- rewriting a series (rule F) ----------

    private static Dictionary<string, string> Parts(string rule) => rule.Split(';').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);

    /// <summary>
    /// Whether the app expands the rule exactly as Google does. Only then is a series of such a rule rewritten (its time, its rule, "this and all following"): a rule the app might read differently is left alone, and only single dates of it are changed.
    /// </summary>
    public static bool Exact(string rule, DateTimeOffset start, bool allDay, string zoneId)
    {
        if (Check(rule, fromGoogle: true) is not { } canonical) return false;
        var p = Parts(canonical);
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var z) ? z : TimeZoneInfo.Utc;
        var local = TimeZoneInfo.ConvertTime(start, zone).DateTime;
        var days = p.TryGetValue("BYDAY", out var bd) ? bd.Split(',') : [];
        var ordinals = days.Any(d => d.Length > 2);
        var weekStart = Parts(rule.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase) ? rule[6..] : rule).GetValueOrDefault("WKST", "MO");
        var interval = p.TryGetValue("INTERVAL", out var iv) ? int.Parse(iv, CultureInfo.InvariantCulture) : 1;
        var understood = p["FREQ"] switch
        {
            "DAILY" => !ordinals,
            // another start of the week moves the weeks of "every second week" when Sunday takes part
            "WEEKLY" => !ordinals && !p.ContainsKey("BYMONTHDAY") && !p.ContainsKey("BYMONTH")
                        && (interval == 1 || weekStart == "MO" || weekStart == "SU" && local.DayOfWeek != DayOfWeek.Sunday && !days.Contains("SU")),
            "MONTHLY" => true,
            // without a month these parts mean the days of the whole year, which the app does not read so
            "YEARLY" => p.ContainsKey("BYMONTH") || !p.ContainsKey("BYDAY") && !p.ContainsKey("BYMONTHDAY"),
            _ => false,
        };
        // Google takes the start as the first date also when the rule would not name it: then the two count differently
        return understood && Expand(start, start.AddMinutes(1), allDay, zoneId, canonical, [], start.AddDays(-1), start.AddDays(1), 10).Any(o => o.Date == DateOnly.FromDateTime(local));
    }

    /// <summary>
    /// The rule of a series cut before the date <paramref name="at"/> (an occurrence of it): the old one ends the day before, the rest keeps its end (a COUNT less the dates before). Null when that date is the first, or the dates before it
    /// cannot be counted.
    /// </summary>
    public static (string Old, string Kept)? Split(string rule, DateTimeOffset start, bool allDay, string zoneId, DateOnly at)
    {
        if (Check(rule, fromGoogle: true) is not { } canonical) return null;
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var z) ? z : TimeZoneInfo.Utc;
        var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime);
        if (at <= first) return null;
        var kept = canonical.Split(';').Where(x => !x.StartsWith("COUNT=", StringComparison.Ordinal) && !x.StartsWith("UNTIL=", StringComparison.Ordinal)).ToList();
        var until = at.AddDays(-1).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var old = string.Join(';', kept) + ";UNTIL=" + until;
        var rest = canonical;
        if (Parts(canonical).TryGetValue("COUNT", out var cv))
        {
            var midnight = at.ToDateTime(TimeOnly.MinValue);
            var before = Expand(start, start.AddMinutes(1), allDay, zoneId, canonical, [], start.AddDays(-1), new DateTimeOffset(midnight, zone.GetUtcOffset(midnight)), MaxPerWindow).Count;
            var left = int.Parse(cv, CultureInfo.InvariantCulture) - before;
            if (before == 0 || before >= MaxPerWindow || left <= 0) return null;
            rest = string.Join(';', kept) + ";COUNT=" + left.ToString(CultureInfo.InvariantCulture);
        }
        return (old, rest);
    }

    /// <summary>
    /// The rule of a series whose dates move by <paramref name="days"/> days, onto <paramref name="to"/>: a plain rule follows its start, one weekday of a week becomes the new one. Null for a rule that names days another way: it cannot be
    /// moved without guessing.
    /// </summary>
    public static string? Moved(string rule, int days, DayOfWeek to)
    {
        if (days == 0) return rule;
        var p = Parts(rule);
        if (p.ContainsKey("BYMONTHDAY") || p.ContainsKey("BYMONTH")) return null;
        if (p.TryGetValue("BYDAY", out var bd))
        {
            if (p["FREQ"] != "WEEKLY" || bd.Contains(',') || bd.Length != 2) return null;
            rule = rule.Replace("BYDAY=" + bd, "BYDAY=" + Code(to), StringComparison.Ordinal);
        }
        if (p.TryGetValue("UNTIL", out var u) && DateOnly.TryParseExact(u[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
            rule = rule.Replace("UNTIL=" + u, "UNTIL=" + end.AddDays(days).ToString("yyyyMMdd", CultureInfo.InvariantCulture), StringComparison.Ordinal);
        return rule;
    }

    // ---------- the lines Google takes ----------

    /// <summary>The <c>recurrence</c> of an event: the RRULE and, when dates are taken out, one EXDATE line. UNTIL of a timed event is a UTC time (Google wants the same kind as the start).</summary>
    public static List<string> GoogleLines(string recur, IEnumerable<DateOnly> exdates, DateTimeOffset start, bool allDay, string zoneId)
    {
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var z) ? z : TimeZoneInfo.Utc;
        var rule = Check(recur, fromGoogle: true) ?? recur;
        var parts = rule.Split(';').Select(p => p.Split('=', 2)).ToList();
        for (var i = 0; i < parts.Count; i++)
            if (parts[i][0] == "UNTIL" && !allDay)
            {
                var d = DateOnly.ParseExact(parts[i][1][..8], "yyyyMMdd", CultureInfo.InvariantCulture);
                var endOfDay = d.ToDateTime(new TimeOnly(23, 59, 59));
                var utc = TimeZoneInfo.ConvertTimeToUtc(zone.IsInvalidTime(endOfDay) ? endOfDay.AddHours(1) : endOfDay, zone);
                parts[i][1] = utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
            }
        var lines = new List<string> { "RRULE:" + string.Join(';', parts.Select(p => p[0] + "=" + p[1])) };
        var ex = exdates.Distinct().OrderBy(d => d).Take(MaxExdates).ToList();
        if (ex.Count > 0)
        {
            var tod = TimeZoneInfo.ConvertTime(start, zone).ToString("HHmmss", CultureInfo.InvariantCulture);
            lines.Add(allDay ? "EXDATE;VALUE=DATE:" + string.Join(',', ex.Select(d => d.ToString("yyyyMMdd", CultureInfo.InvariantCulture)))
                : "EXDATE;TZID=" + zoneId + ":" + string.Join(',', ex.Select(d => d.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + "T" + tod)));
        }
        return lines;
    }

    /// <summary>An UNTIL in UTC (what Google keeps for a timed event) as the local date it falls on in the zone of the entry.</summary>
    private static string UntilToLocalDate(string line, TimeZoneInfo zone)
    {
        var m = System.Text.RegularExpressions.Regex.Match(line, @"UNTIL=(\d{8}T\d{6})Z", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
        if (!m.Success || !DateTime.TryParseExact(m.Groups[1].Value.ToUpperInvariant(), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var utc)) return line;
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);
        return line.Replace(m.Value, "UNTIL=" + local.ToString("yyyyMMdd", CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>What an event of Google says about its repeat: the canonical rule (null when it has none or one that is not understood) and the dates taken out (a time in UTC is turned into the local date).</summary>
    public static (string? Rule, DateOnly[] Exdates) FromGoogleLines(IEnumerable<string> lines, string zoneId)
    {
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out var z) ? z : TimeZoneInfo.Utc;
        string? rule = null; var ex = new SortedSet<DateOnly>();
        foreach (var line in lines.Take(20))
        {
            if (line.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase)) rule ??= Check(UntilToLocalDate(line, zone), fromGoogle: true);
            else if (line.StartsWith("EXDATE", StringComparison.OrdinalIgnoreCase) && line.IndexOf(':') is var i and > 0)
                foreach (var v in line[(i + 1)..].Split(',').Take(MaxExdates))
                {
                    var s = v.Trim();
                    if (s.Length >= 15 && s.EndsWith('Z') && DateTime.TryParseExact(s.TrimEnd('Z'), "yyyyMMdd'T'HHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var utc))
                        ex.Add(DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone)));
                    else if (s.Length >= 8 && DateOnly.TryParseExact(s[..8], "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) ex.Add(d);
                }
        }
        return (rule, ex.Take(MaxExdates).ToArray());
    }
}

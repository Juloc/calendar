using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Base.Core.Ics;
using Calendar.Entries;

namespace Calendar.Files;

/// <summary>One entry a file asks for. <c>Rid</c> is set (yyyyMMdd) for the changed form of one date of a series, with the moment the date had there.</summary>
public sealed record ImportItem(string Uid, string Rid, DateTimeOffset? RidAt, CheckedEntry E, string Zone, DateOnly[] Exdates, int Sequence, DateTimeOffset? Modified);

/// <summary>What was not taken: a fixed reason (a text <c>files.reason.*</c>), how many, and up to three of their titles.</summary>
public sealed record ImportRejected(string Reason, int Count, IReadOnlyList<string> Titles);

/// <summary>What a file gives. <c>Refused</c> (<c>too_large</c>, <c>not_calendar</c>, <c>too_many</c>): nothing of it is taken.</summary>
public sealed record ImportFile(IReadOnlyList<ImportItem> Items, IReadOnlyList<ImportRejected> Rejected, int Shortened, int RemindersDropped, string? Refused)
{
    public int Series => Items.Count(i => i.E.Recur is not null);
}

/// <summary>
/// A calendar file from outside as entries of the app (ARCHITECTURE.md 3.12). Pure; base's reader does the reading (nothing is fetched, texts are cleaned). What the app cannot keep exactly is left out and said why, never changed to fit:
/// a repeat the app's expansion would not show as written, "this and all following", extra single dates of a series, an unknown time zone, an entry longer than the app's limit or outside the years 2000 to 2100. Guests, organiser,
/// attachments, links, colours and alarms by mail are not taken.
/// </summary>
public static class IcsImport
{
    public const int MaxBytes = 10 * 1024 * 1024, MaxEntries = 5000, MaxTitle = 200;
    private const int Titles = 3;

    public static ImportFile Refuse(string why) => new([], [], 0, 0, why);

    /// <param name="zone">The person's zone: of dates and times without a zone, and of the all-day entries.</param>
    /// <param name="untitled">The title of an entry that has none.</param>
    public static ImportFile Read(byte[] file, TimeZoneInfo zone, string untitled)
    {
        if (file.Length > MaxBytes) return Refuse("too_large");
        var text = WithoutMailAlarms(Encoding.UTF8.GetString(file));
        var read = IcsReader.Read(text, zone, new IcsLimits { MaxBytes = 2 * MaxBytes, MaxEvents = MaxEntries });
        if (read.Refused is not null) return Refuse("too_large");
        if (!read.IsCalendar) return Refuse("not_calendar");
        // a file cut off at the limit could take a series without its changed dates: nothing of it is taken
        if (read.Problems.Any(p => p.Code == IcsCodes.TooManyEvents)) return Refuse("too_many");
        var work = new Work(zone, untitled);
        foreach (var p in read.Problems) work.Reject("unreadable_" + p.Code, null);
        if (read.Skipped > read.Problems.Count) work.Reject("unreadable_other", null, read.Skipped - read.Problems.Count);
        // a series one of whose changed dates the reader left out would show that date as it was before: not taken at all
        var written = read.Skipped == 0 ? [] : ChangedDates(text);
        foreach (var group in read.Events.GroupBy(UidOf))
        {
            if (written.TryGetValue(group.Key, out var changed) && changed > group.Count(e => e.RecurrenceId is not null))
            {
                work.Reject("unreadable_change", (group.FirstOrDefault(e => e.RecurrenceId is null) ?? group.First()).Summary);
                continue;
            }
            work.Group(group.Key, [.. group]);
        }
        return new ImportFile(work.Items, work.Rejected.Select(r => new ImportRejected(r.Key, r.Value.Count, r.Value.Titles)).ToList(), work.Shortened, work.Dropped, null);
    }

    /// <summary>The file's UID; for an event without one, one made of what it says, so the same file gives the same again.</summary>
    private static string UidOf(IcsEvent e) => e.Uid.Length > 0 ? e.Uid
        : "nouid-" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', e.Start.Local.ToString("o", CultureInfo.InvariantCulture), e.End.Local.ToString("o", CultureInfo.InvariantCulture), e.Summary, e.Rule?.Text))))[..32];

    /// <summary>
    /// How many changed dates (events with a RECURRENCE-ID) the text holds of each UID, also of events the reader cannot read: it does not say whose an event was that it left out (a base gap). One pass over the same
    /// bounded text: lines unfolded, only the two names looked at, only directly inside an event.
    /// </summary>
    private static Dictionary<string, int> ChangedDates(string text)
    {
        var found = new Dictionary<string, int>(StringComparer.Ordinal);
        string? uid = null;
        bool inside = false, changed = false;
        var depth = 0;
        var line = new StringBuilder();
        void Line()
        {
            var l = line.ToString();
            line.Clear();
            var colon = l.IndexOf(':');
            if (colon < 0) return;
            var name = l[..colon];
            if (name.IndexOf(';') is var semi and >= 0) name = name[..semi];
            if (name.Equals("BEGIN", StringComparison.OrdinalIgnoreCase))
            {
                if (l[(colon + 1)..].Trim().Equals("VEVENT", StringComparison.OrdinalIgnoreCase)) { Close(); inside = true; }
                else if (inside) depth++;
            }
            else if (name.Equals("END", StringComparison.OrdinalIgnoreCase))
            {
                if (l[(colon + 1)..].Trim().Equals("VEVENT", StringComparison.OrdinalIgnoreCase)) Close();
                else if (depth > 0) depth--;
            }
            else if (!inside || depth > 0) return;
            else if (name.Equals("UID", StringComparison.OrdinalIgnoreCase)) uid ??= IcsText.Clean(System.Text.RegularExpressions.Regex.Replace(l[(colon + 1)..], @"\\([\\;,nN])", m => m.Groups[1].Value is "n" or "N" ? "\n" : m.Groups[1].Value, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1)), int.MaxValue);
            // the value may hold a colon only inside a quoted parameter: the name is enough
            else if (name.Equals("RECURRENCE-ID", StringComparison.OrdinalIgnoreCase)) changed = true;
        }
        void Close()
        {
            if (inside && changed && !string.IsNullOrEmpty(uid)) found[uid] = found.GetValueOrDefault(uid) + 1;
            (uid, inside, changed, depth) = (null, false, false, 0);
        }
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            if (raw.Length > 0 && raw[0] is ' ' or '\t') { if (line.Length < 2000) line.Append(raw[1..]); continue; }
            Line();
            line.Append(raw.Length > 2000 ? raw[..2000] : raw);
        }
        Line();
        Close();
        return found;
    }

    /// <summary>The text without the alarms that send a mail: base's reader gives every alarm as a reminder and does not say its kind (a base gap).</summary>
    private static string WithoutMailAlarms(string text)
    {
        if (!text.Contains("EMAIL", StringComparison.OrdinalIgnoreCase)) return text;
        var kept = new StringBuilder(text.Length);
        List<string>? alarm = null;
        var mail = false;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (line.Equals("BEGIN:VALARM", StringComparison.OrdinalIgnoreCase)) { alarm ??= []; mail = false; }
            if (alarm is null) { kept.Append(raw).Append('\n'); continue; }
            alarm.Add(raw);
            if (line.StartsWith("ACTION", StringComparison.OrdinalIgnoreCase) && line.EndsWith(":EMAIL", StringComparison.OrdinalIgnoreCase)) mail = true;
            if (line.Equals("END:VALARM", StringComparison.OrdinalIgnoreCase)) { if (!mail) foreach (var l in alarm) kept.Append(l).Append('\n'); alarm = null; }
        }
        if (alarm is not null) foreach (var l in alarm) kept.Append(l).Append('\n');
        return kept.ToString();
    }

    private sealed class Work(TimeZoneInfo person, string untitled)
    {
        public List<ImportItem> Items { get; } = [];
        public Dictionary<string, (int Count, List<string> Titles)> Rejected { get; } = [];
        public int Shortened, Dropped;

        public void Reject(string reason, string? title, int count = 1)
        {
            var (had, titles) = Rejected.TryGetValue(reason, out var r) ? r : (0, []);
            if (!string.IsNullOrEmpty(title) && titles.Count < Titles && !titles.Contains(title)) titles.Add(title);
            Rejected[reason] = (had + count, titles);
        }

        public void Group(string uid, List<IcsEvent> events)
        {
            var masters = events.Where(e => e.RecurrenceId is null).OrderByDescending(e => e.Sequence).ThenByDescending(e => e.LastModified).ToList();
            var changes = events.Where(e => e.RecurrenceId is not null).ToList();
            var master = masters.FirstOrDefault();
            if (masters.Count > 1) Reject("doubled", master!.Summary, masters.Count - 1);
            var title = (master ?? changes[0]).Summary;
            if (master is null)
            {
                // changed dates whose series is not in the file: dates of their own
                foreach (var change in changes.Where(c => c.Status != IcsStatus.Cancelled))
                    if (One(uid, change) is { Item: { } item }) Items.Add(item with { Rid = change.RecurrenceId!.Local.ToString("yyyyMMdd", CultureInfo.InvariantCulture), RidAt = change.RecurrenceId.ToInstant() });
                    else Reject(One(uid, change).Reason!, change.Summary);
                return;
            }
            if (master.Status == IcsStatus.Cancelled) { Reject("cancelled", title); return; }
            if (changes.Any(c => c.ThisAndFuture)) { Reject("following", title); return; }
            if (master.RDates.Count > 0) { Reject("rdate", title); return; }
            var (made, why) = One(uid, master);
            if (made is null) { Reject(why!, title); return; }
            if (made.E.Recur is null)
            {
                Items.Add(made);
                foreach (var change in changes) Reject("not_in_series", change.Summary);
                return;
            }
            var zone = TimeZoneInfo.FindSystemTimeZoneById(made.Zone);
            var at = TimeZoneInfo.ConvertTime(made.E.Start, zone).TimeOfDay;
            var removed = new SortedSet<DateOnly>();
            foreach (var x in master.ExDates)
            {
                if (x.Kind == IcsTimeKind.Date) { removed.Add(DateOnly.FromDateTime(x.Local)); continue; }
                var local = TimeZoneInfo.ConvertTime(x.ToInstant(), zone);
                if (local.TimeOfDay == at) removed.Add(DateOnly.FromDateTime(local.DateTime));          // another time of day names no date of the series
            }
            var own = new List<ImportItem>();
            var seen = new HashSet<DateOnly>();
            foreach (var change in changes)
            {
                var rid = change.RecurrenceId!;
                var date = rid.Kind == IcsTimeKind.Date ? DateOnly.FromDateTime(rid.Local) : DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(rid.ToInstant(), zone).DateTime);
                if (Recurrence.On(made.E.Start, made.E.End, made.E.AllDay, made.Zone, made.E.Recur, [], date) is not { } occurrence) { Reject("not_in_series", change.Summary); continue; }
                if (!seen.Add(date)) { Reject("doubled", change.Summary); continue; }
                removed.Add(date);
                if (change.Status == IcsStatus.Cancelled) continue;
                var (changed, bad) = One(uid, change);
                // a changed date that cannot be kept would show as it was before: the series is not taken at all
                if (changed is null) { Reject(bad!, title); return; }
                own.Add(changed with { E = changed.E with { Recur = null }, Rid = date.ToString("yyyyMMdd", CultureInfo.InvariantCulture), RidAt = occurrence.Start });
            }
            if (removed.Count > Recurrence.MaxExdates) { Reject("exdates", title); return; }
            Items.Add(made with { Exdates = [.. removed] });
            Items.AddRange(own);
        }

        private (ImportItem? Item, string? Reason) One(string uid, IcsEvent e)
        {
            if (e.Start.ZoneUnknown || e.End.ZoneUnknown) return (null, "zone");
            var allDay = e.AllDay;
            var zoneId = person.Id;
            var recurs = e.Rule is not null && e.RecurrenceId is null;
            DateTimeOffset start, end;
            if (allDay) (start, end) = (Midnight(e.Start.Local, person), Midnight(e.End.Local, person));
            else
            {
                (start, end) = (e.Start.ToInstant(), e.End.ToInstant());
                if (e.Start.Kind == IcsTimeKind.Utc && recurs) zoneId = "UTC";
                else if (e.Start.Kind == IcsTimeKind.Zoned)
                {
                    var id = !e.Start.Zone.HasIanaId && TimeZoneInfo.TryConvertWindowsIdToIanaId(e.Start.Zone.Id, out var iana) ? iana : e.Start.Zone.Id;
                    if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var known) && known.GetUtcOffset(e.Start.Local) == e.Start.Zone.GetUtcOffset(e.Start.Local)) zoneId = id;
                    else if (recurs) return (null, "zone");          // a zone only the file describes: a series could not follow its summer time
                }
            }
            if (end <= start) end = allDay ? start.AddDays(1) : start.AddMinutes(1);
            if (end - start > TimeSpan.FromDays(EntryRules.MaxEntryDays)) return (null, "too_long");
            if (start.Year < 2000 || end.Year > 2100) return (null, "year");

            string? rule = null;
            if (recurs && (rule = Rule(e.Rule!, start, allDay, zoneId)) is null) return (null, "rule");

            var cut = false;
            string Cut(string? text, int max)
            {
                var t = (text ?? "").Trim();
                if (t.Length <= max) return t;
                cut = true;
                return t[..(char.IsHighSurrogate(t[max - 1]) ? max - 1 : max)].TrimEnd();
            }
            var title = Cut(e.Summary, MaxTitle);
            var reminders = e.AlarmMinutes.Where(m => m is >= 0 and <= EntryRules.MaxRemindMinutes).Distinct().Order().Take(EntryRules.MaxReminders).ToArray();
            var input = new EntryInput(title.Length == 0 ? untitled : title, start.ToString("o", CultureInfo.InvariantCulture), end.ToString("o", CultureInfo.InvariantCulture), allDay, !e.Free, "event",
                Cut(e.Location, EntryRules.MaxLocation), Cut(e.Description, EntryRules.MaxNotes), Reminders: reminders);
            var (v, entry) = EntryRules.Check(input);
            if (!v.Ok) return (null, "invalid");
            if (cut) Shortened++;
            Dropped += e.AlarmMinutes.Count - reminders.Length;
            return (new ImportItem(uid, "", null, entry with { Recur = rule }, zoneId, [], e.Sequence, e.LastModified), null);
        }

        /// <summary>The rule as the app stores it, or null when the app's expansion would not show it exactly as written.</summary>
        private static string? Rule(IcsRule rule, DateTimeOffset start, bool allDay, string zoneId)
        {
            var text = rule.Text;
            if (rule.Until is { } until && rule.UntilKind != IcsTimeKind.Date)
            {
                var zone = TimeZoneInfo.FindSystemTimeZoneById(zoneId);
                var local = rule.UntilKind == IcsTimeKind.Utc ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(until, DateTimeKind.Utc), zone) : until;
                if (local.Year < 2000) return null;          // ends before anything the app holds (and the date before it might not exist)
                // the app ends a rule with a whole date: the date before when the end of the rule comes before that day's time
                var last = allDay || local.TimeOfDay >= TimeZoneInfo.ConvertTime(start, zone).TimeOfDay ? local.Date : local.Date.AddDays(-1);
                text = string.Join(';', text.Split(';').Select(p => p.StartsWith("UNTIL=", StringComparison.Ordinal) ? "UNTIL=" + last.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : p));
            }
            return Recurrence.Check(text, fromGoogle: true) is { } canonical && Recurrence.Exact(text, start, allDay, zoneId) ? canonical : null;
        }

        private static DateTimeOffset Midnight(DateTime day, TimeZoneInfo zone) => IcsTime.Zoned(day.Date, zone).ToInstant();
    }
}

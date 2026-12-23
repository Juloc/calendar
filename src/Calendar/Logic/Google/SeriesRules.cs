using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calendar.Entries;

namespace Calendar.Google;

/// <summary>A series as Google keeps it (the master event): its start and length, its zone, its rule and the dates taken out. <c>Exact</c>: the app expands the rule as Google does, so it may rewrite it.</summary>
public sealed record SeriesMaster(string Id, string? Etag, DateTimeOffset Start, DateTimeOffset End, bool AllDay, TimeZoneInfo Zone, string ZoneName, string? Rule, DateOnly[] Exdates, bool Exact, JsonElement Json)
{
    public DateOnly FirstDate => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(Start, Zone).DateTime);
}

/// <summary>What is sent for a change of a series: <c>Body</c> (the PATCH of the master), <c>Back</c> (the PATCH that takes it back) and, for "this and all following", <c>New</c> (the series that begins).</summary>
public sealed record SeriesPlan(JsonObject Body, JsonObject Back, JsonObject? New, string[] Fields);

/// <summary>Rule F for a series of the person's own Google calendar, as pure functions. Times are moved in the zone of the series, so a series keeps its local time over a change of summer time.</summary>
public static class SeriesRules
{
    /// <summary>What a new series can take along from the old one. Anything else (guests, attachments, a video call, the visibility, a field the app does not know) would be lost from all following dates.</summary>
    private static readonly string[] Carried = ["kind", "etag", "id", "status", "htmlLink", "created", "updated", "summary", "description", "location", "colorId", "creator", "organizer", "start", "end", "recurrence", "iCalUID", "sequence",
        "reminders", "eventType", "transparency", "extendedProperties"];

    /// <summary>Why "this and all following" cannot be changed (only one date or all): <c>guests</c> or <c>extras</c>; null when a new series can hold everything.</summary>
    public static string? CannotSplit(JsonElement master)
    {
        if (WriteRules.Facts(master).Guests > 0) return "guests";
        foreach (var p in master.EnumerateObject())
            if (!Carried.Contains(p.Name)) return "extras";
        if (master.TryGetProperty("extendedProperties", out var ep))
        {
            if (ep.ValueKind != JsonValueKind.Object || ep.EnumerateObject().Any(x => x.Name != "private")) return "extras";
            if (ep.TryGetProperty("private", out var mine) && mine.EnumerateObject().Any(x => x.Name is not (EventJson.AppMark or EventJson.EntryKey))) return "extras";
        }
        return null;
    }

    public static SeriesMaster? Read(JsonElement e, TimeZoneInfo personZone)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty("start", out var s) || !e.TryGetProperty("end", out var f) || !e.TryGetProperty("id", out var id)) return null;
        var zoneName = s.TryGetProperty("timeZone", out var tz) && tz.GetString() is { Length: > 0 } named && TimeZoneInfo.TryFindSystemTimeZoneById(named, out _) ? named : personZone.Id;
        var zone = GoogleWriter.Zone(zoneName);
        var allDay = s.TryGetProperty("date", out _);
        DateTimeOffset At(JsonElement t) => t.TryGetProperty("dateTime", out var dt)
            ? DateTimeOffset.Parse(dt.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime()
            : EventJson.LocalMidnight(DateOnly.ParseExact(t.GetProperty("date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture), personZone);
        DateTimeOffset start, end;
        try { (start, end) = (At(s), At(f)); }
        catch (Exception ex) when (ex is FormatException or KeyNotFoundException or InvalidOperationException) { return null; }
        if (allDay) { zoneName = personZone.Id; zone = personZone; }
        var lines = e.TryGetProperty("recurrence", out var r) && r.ValueKind == JsonValueKind.Array ? r.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];
        var (rule, exdates) = Recurrence.FromGoogleLines(lines, zoneName);
        var plain = lines.Count(l => l.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase)) == 1 && lines.All(l => l.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase) || l.StartsWith("EXDATE", StringComparison.OrdinalIgnoreCase));
        var raw = lines.FirstOrDefault(l => l.StartsWith("RRULE:", StringComparison.OrdinalIgnoreCase));
        var exact = plain && rule is not null && Recurrence.Exact(raw!, start, allDay, zoneName);          // the raw line: it names the start of the week
        return new(id.GetString()!, e.TryGetProperty("etag", out var et) ? et.GetString() : null, start, end, allDay, zone, zoneName, rule, exdates, exact, e.Clone());
    }

    /// <summary>The values of one date as the person sees it and as they want it.</summary>
    public sealed record Dates(DateTimeOffset Start, DateTimeOffset End, bool AllDay);

    /// <summary>The fields of an event that hold words, from the person's new values (only the changed ones).</summary>
    private static JsonObject Words(CheckedEntry next, IReadOnlyCollection<string> fields)
    {
        var body = new JsonObject();
        var all = EventJson.Body(Guid.Empty, next.Title, next.Start, next.End, next.AllDay, next.Busy, TimeZoneInfo.Utc, "UTC", new EntryExtras(next.Location, next.Notes, next.Color, null, [], next.Reminders ?? []));
        void Take(string field, string name) { if (fields.Contains(field)) body[name] = all[name]?.DeepClone(); }
        Take(EventBody.Title, "summary"); Take(EventBody.Busy, "transparency"); Take(EventBody.Location, "location"); Take(EventBody.Notes, "description"); Take(EventBody.Color, "colorId"); Take(EventBody.Reminders, "reminders");
        return body;
    }

    /// <summary>What the event holds now for the fields of <paramref name="body"/>, as a PATCH that puts it back: as Google has it, also what the app does not show (a long note, an e-mail reminder).</summary>
    public static JsonObject Before(JsonElement current, JsonObject body)
    {
        var back = new JsonObject();
        foreach (var (key, value) in body)
        {
            var has = current.TryGetProperty(key, out var now);
            var old = has ? JsonNode.Parse(now.GetRawText()) : key switch
            {
                "summary" or "location" or "description" => "",
                "transparency" => "opaque",
                "recurrence" => new JsonArray(),
                "reminders" => new JsonObject { ["useDefault"] = true },
                _ => null,
            };
            if (key is "start" or "end" && old is JsonObject o && value is JsonObject v)          // the form the change made goes by name
                foreach (var (part, _) in v) if (!o.ContainsKey(part)) o[part] = null;
            // the same for reminders: what the change added and was not there before goes by name
            if (key == "reminders" && old is JsonObject reminders && !reminders.ContainsKey("overrides")) reminders["overrides"] = null;
            back[key] = old;
        }
        return back;
    }

    /// <summary>
    /// The change of all dates of a series, from what was changed at one of them: words are taken as they are; a move shifts the whole series by the same days to the new time of day and length, a new repeat replaces the rule.
    /// Null error codes: <c>series_day</c> when the rule cannot be moved to other days without guessing.
    /// </summary>
    public static (string? Error, SeriesPlan? Plan) All(SeriesMaster m, Dates old, CheckedEntry next, string[] fields, string? newRule)
    {
        var body = Words(next, fields);
        if (fields.Contains(EventBody.Time) || fields.Contains(EventBody.Recur))
        {
            var was = TimeZoneInfo.ConvertTime(old.Start, m.Zone).DateTime;
            var now = TimeZoneInfo.ConvertTime(next.Start, m.Zone).DateTime;
            var shift = DateOnly.FromDateTime(now).DayNumber - DateOnly.FromDateTime(was).DayNumber;
            var date = m.FirstDate.AddDays(shift);
            // a change of the rule only keeps the series' own time, also when the date that was open had been moved by itself
            var timed = fields.Contains(EventBody.Time);
            var allDay = timed ? next.AllDay : m.AllDay;
            var (start, end) = timed ? Place(m, date, now.TimeOfDay, next) : Same(m, date);
            string? rule = fields.Contains(EventBody.Recur) ? newRule : m.Rule is null ? null : Recurrence.Moved(m.Rule, shift, date.DayOfWeek);
            if (rule is null && !fields.Contains(EventBody.Recur) && m.Rule is not null) return ("series_day", null);
            body["start"] = EventBody.Moment(start, allDay, m.Zone, allDay ? null : m.ZoneName, patch: true);
            body["end"] = EventBody.Moment(end, allDay, m.Zone, allDay ? null : m.ZoneName, patch: true);
            body["recurrence"] = Lines(rule, m.Exdates.Select(d => d.AddDays(shift)), start, allDay, m.ZoneName);
        }
        return (null, new SeriesPlan(body, Before(m.Json, body), null, fields));
    }

    /// <summary>
    /// This date and all following (<paramref name="at"/>: the date it has in the series): the series ends the day before, and a new one begins with the person's values. <paramref name="next"/> null: they are deleted.
    /// <c>cannot_split</c> when the dates before cannot be counted, <c>series_day</c> as for all.
    /// </summary>
    public static (string? Error, SeriesPlan? Plan) Following(SeriesMaster m, DateOnly at, Dates old, CheckedEntry? next, string[] fields, string? newRule, string newId)
    {
        if (m.Rule is null || Recurrence.Split(m.Rule, m.Start, m.AllDay, m.ZoneName, at) is not { } cut) return ("cannot_split", null);
        var body = new JsonObject { ["recurrence"] = Lines(cut.Old, m.Exdates.Where(d => d < at), m.Start, m.AllDay, m.ZoneName) };
        var back = Before(m.Json, body);
        if (next is null) return (null, new SeriesPlan(body, back, null, [EventBody.Recur]));
        var was = TimeZoneInfo.ConvertTime(old.Start, m.Zone).DateTime;
        var now = TimeZoneInfo.ConvertTime(next.Start, m.Zone).DateTime;
        var shift = DateOnly.FromDateTime(now).DayNumber - DateOnly.FromDateTime(was).DayNumber;
        var date = at.AddDays(shift);
        var newTime = fields.Contains(EventBody.Time);
        var wholeDay = newTime ? next.AllDay : m.AllDay;
        var (start, end) = newTime ? Place(m, date, now.TimeOfDay, next) : Same(m, date);
        var rule = fields.Contains(EventBody.Recur) ? newRule : Recurrence.Moved(cut.Kept, shift, date.DayOfWeek);
        if (rule is null && !fields.Contains(EventBody.Recur)) return ("series_day", null);
        var copy = Copy(m);
        foreach (var (key, value) in Words(next, fields)) if (value is null) copy.Remove(key); else copy[key] = value.DeepClone();
        copy["start"] = EventBody.Moment(start, wholeDay, m.Zone, wholeDay ? null : m.ZoneName, patch: false);
        copy["end"] = EventBody.Moment(end, wholeDay, m.Zone, wholeDay ? null : m.ZoneName, patch: false);
        var lines = Lines(rule, m.Exdates.Where(d => d >= at).Select(d => d.AddDays(shift)), start, wholeDay, m.ZoneName);
        if (lines.Count > 0) copy["recurrence"] = lines; else copy.Remove("recurrence");
        copy["id"] = newId;
        return (null, new SeriesPlan(body, back, copy, fields));
    }

    /// <summary>The master's own content, as far as the app may send it in a new event: never guests, attachments or anything unknown.</summary>
    public static JsonObject Copy(SeriesMaster m)
    {
        var copy = new JsonObject();
        foreach (var name in new[] { "summary", "description", "location", "colorId", "reminders", "transparency", "start", "end", "recurrence" })
            if (m.Json.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null) copy[name] = JsonNode.Parse(v.GetRawText());
        return copy;
    }

    /// <summary>The content of an event the app made, for a new one in its place: everything the app writes, also its own marks.</summary>
    public static JsonObject Whole(JsonElement current)
    {
        var copy = new JsonObject();
        foreach (var name in new[] { "summary", "description", "location", "colorId", "reminders", "transparency", "start", "end", "recurrence", "extendedProperties" })
            if (current.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null) copy[name] = JsonNode.Parse(v.GetRawText());
        return copy;
    }

    /// <summary>The series' own time and length on another date.</summary>
    private static (DateTimeOffset, DateTimeOffset) Same(SeriesMaster m, DateOnly date)
    {
        var own = TimeZoneInfo.ConvertTime(m.Start, m.Zone).TimeOfDay;
        return Place(m, date, own, new CheckedEntry("", m.Start, m.End, m.AllDay, true, "event"));
    }

    private static (DateTimeOffset, DateTimeOffset) Place(SeriesMaster m, DateOnly date, TimeSpan time, CheckedEntry next)
    {
        if (next.AllDay)
        {
            var days = Math.Max(1, (int)Math.Round((next.End - next.Start).TotalDays));
            return (EventJson.LocalMidnight(date, m.Zone), EventJson.LocalMidnight(date.AddDays(days), m.Zone));
        }
        var local = date.ToDateTime(TimeOnly.FromTimeSpan(time));
        if (m.Zone.IsInvalidTime(local)) local = local.AddHours(1);          // a time that does not exist on that day moves forward
        var start = new DateTimeOffset(local, m.Zone.GetUtcOffset(local)).ToUniversalTime();
        return (start, start + (next.End - next.Start));
    }

    private static JsonArray Lines(string? rule, IEnumerable<DateOnly> exdates, DateTimeOffset start, bool allDay, string zone) =>
        rule is null or "" ? [] : new JsonArray(Recurrence.GoogleLines(rule, exdates, start, allDay, zone).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
}

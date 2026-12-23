using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calendar.Entries;

namespace Calendar.Google;

/// <summary>
/// The bodies sent into a calendar of the person's own, as pure functions: only the fields that changed (a PATCH), never a guest, an attachment, a video call, the visibility or anything the app does not know.
/// The names of the fields are the app's: <c>title</c>, <c>time</c> (start, end, all day), <c>busy</c>, <c>location</c>, <c>notes</c>, <c>color</c>, <c>reminders</c>, <c>recur</c>.
/// </summary>
public static class EventBody
{
    public const string Title = "title", Time = "time", Busy = "busy", Location = "location", Notes = "notes", Color = "color", Reminders = "reminders", Recur = "recur";

    /// <summary>Every field of one entry (a repeat is set for a whole series, not here).</summary>
    public static readonly string[] All = [Title, Time, Busy, Location, Notes, Color, Reminders];

    /// <summary>
    /// The fields in which the entry differs from what the app reads of the event: everything read from Google is cleaned and cut the same way, so what the app does not show never counts as a difference.
    /// </summary>
    public static IEnumerable<string> Differing(EntryRow e, GoogleEvent g)
    {
        if (g.Title != e.Title) yield return Title;
        if (g.Start != e.StartsAt || g.End != e.EndsAt || g.AllDay != e.AllDay) yield return Time;
        if (g.Busy != e.Busy) yield return Busy;
        if (g.Extras is not { } x) yield break;
        if (x.Location != e.Location) yield return Location;
        if (x.Notes != e.Notes) yield return Notes;
        if (x.Color != e.Color) yield return Color;
        if (x.RemindDefault != e.RemindDefault || !x.RemindDefault && !x.Reminders.SequenceEqual(e.Reminders ?? [])) yield return Reminders;
    }

    /// <summary>A change of one of these is a change the guests hear of: the person says first whether they are told (rule E).</summary>
    public static bool Tells(IEnumerable<string> fields) => fields.Any(f => f is Title or Time or Location or Recur);

    /// <summary>A moment as Google takes it. In a PATCH the form of the other kind is removed by name, as a merge would keep it.</summary>
    public static JsonObject Moment(DateTimeOffset at, bool allDay, TimeZoneInfo zone, string? zoneName, bool patch)
    {
        if (!allDay)
        {
            var timed = new JsonObject { ["dateTime"] = at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) };
            if (zoneName is not null) timed["timeZone"] = zoneName;
            if (patch) timed["date"] = null;
            return timed;
        }
        var day = new JsonObject { ["date"] = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        if (patch) { day["dateTime"] = null; day["timeZone"] = null; }
        return day;
    }

    /// <summary>The PATCH of the changed <paramref name="fields"/> of an entry.</summary>
    public static JsonObject Changed(EntryRow e, IReadOnlyCollection<string> fields, TimeZoneInfo zone)
    {
        var all = EventJson.Body(e.Id, e.Title, e.StartsAt, e.EndsAt, e.AllDay, e.Busy, zone, e.Zone, Extras(e), patch: true);
        var body = new JsonObject();
        void Take(string name) => body[name] = all[name]?.DeepClone();
        if (fields.Contains(Title)) Take("summary");
        if (fields.Contains(Time)) { body["start"] = Moment(e.StartsAt, e.AllDay, zone, null, patch: true); body["end"] = Moment(e.EndsAt, e.AllDay, zone, null, patch: true); }
        if (fields.Contains(Busy)) Take("transparency");
        if (fields.Contains(Location)) Take("location");
        if (fields.Contains(Notes)) Take("description");
        if (fields.Contains(Color)) Take("colorId");
        if (fields.Contains(Reminders)) Take("reminders");
        return body;
    }

    /// <summary>A new event: what the person typed, under the id the entry gives it (a repeated send makes one event).</summary>
    public static JsonObject New(EntryRow e, string id, TimeZoneInfo zone)
    {
        var all = EventJson.Body(e.Id, e.Title, e.StartsAt, e.EndsAt, e.AllDay, e.Busy, zone, e.Zone, Extras(e));
        all.Remove("extendedProperties");
        if (all["colorId"] is null) all.Remove("colorId");
        if (all["recurrence"] is null) all.Remove("recurrence");
        if (e.Location is null) all.Remove("location");
        if (e.Notes is null) all.Remove("description");
        all["id"] = id;
        return all;
    }

    private static EntryExtras Extras(EntryRow e) => new(e.Location, e.Notes, e.Color, e.Recur, e.Exdates ?? [], e.Reminders ?? [], e.GoogleColor, e.RemindDefault);

    /// <summary>Whether the event already holds every value of <paramref name="want"/>: the change was made and only its answer was lost.</summary>
    public static bool Holds(JsonElement current, JsonObject want)
    {
        foreach (var (key, value) in want)
        {
            var has = current.TryGetProperty(key, out var now) && now.ValueKind != JsonValueKind.Null;
            switch (key)
            {
                case "start" or "end":
                    if (!has || !SameMoment(now, (JsonObject)value!)) return false;
                    break;
                case "location" or "description" or "summary":
                    if ((has ? now.GetString() ?? "" : "") != (value?.GetValue<string>() ?? "")) return false;
                    break;
                case "recurrence":
                    // the rule and the dates taken out, not their spelling
                    var lines = has ? now.EnumerateArray().Select(x => x.GetString() ?? "").ToArray() : [];
                    var wanted = value is JsonArray a ? a.Select(x => x!.GetValue<string>()).ToArray() : [];
                    var (rule, taken) = Recurrence.FromGoogleLines(lines, "UTC");
                    var (ruleWanted, takenWanted) = Recurrence.FromGoogleLines(wanted, "UTC");
                    if ((lines.Length == 0) != (wanted.Length == 0) || wanted.Length > 0 && (rule is null || rule != ruleWanted || !taken.SequenceEqual(takenWanted))) return false;
                    break;
                case "reminders":
                    // the same reminders, in whatever order Google lists them
                    if (!has || EventState.Reminders(JsonNode.Parse(now.GetRawText())) != EventState.Reminders(value)) return false;
                    break;
                case "transparency":
                    if ((has ? now.GetString() : "opaque") != value!.GetValue<string>()) return false;
                    break;
                default:
                    if (value is null) { if (has) return false; }
                    else if (!has || !JsonNode.DeepEquals(JsonNode.Parse(now.GetRawText()), value)) return false;
                    break;
            }
        }
        return true;
    }

    private static bool SameMoment(JsonElement now, JsonObject want)
    {
        if (want["date"] is { } day) return now.TryGetProperty("date", out var d) && d.GetString() == day.GetValue<string>();
        return now.TryGetProperty("dateTime", out var at) && DateTimeOffset.TryParse(at.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var a)
            && DateTimeOffset.TryParse(want["dateTime"]!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var b) && a == b;
    }

    /// <summary>
    /// The reminders of a PATCH with what the app does not handle kept: the e-mail reminders the event has stay beside the popups the person chose. Null when that would be more than Google's five.
    /// </summary>
    public static bool KeepOtherReminders(JsonObject body, JsonElement current)
    {
        if (body["reminders"] is not JsonObject { } mine || mine["overrides"] is not JsonArray popups) return true;
        if (!current.TryGetProperty("reminders", out var r) || r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("overrides", out var list) || list.ValueKind != JsonValueKind.Array) return true;
        foreach (var other in list.EnumerateArray().Where(o => o.TryGetProperty("method", out var m) && m.GetString() != "popup")) popups.Add(JsonNode.Parse(other.GetRawText()));
        return popups.Count <= EntryRules.MaxReminders;
    }

    /// <summary>Whether the app shows all of a note and a place of the event: a longer one is not rewritten, what the person did not see would be lost.</summary>
    public static bool SeenWhole(JsonElement current, IReadOnlyCollection<string> fields)
    {
        string Text(string name) => current.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        if (fields.Contains(Notes) && (Text("description").Length > EntryRules.MaxNotes || Text("description").Count(c => c == '\n') >= 200)) return false;
        return !fields.Contains(Location) || Text("location").Length <= EntryRules.MaxLocation;
    }
}

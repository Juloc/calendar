using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calendar.Entries;

namespace Calendar.Google;

/// <summary>
/// What the app has tried at Google for a write that waits (<c>outbox.sent</c>): in which calendar, under which event id, and every state the event may be in because of it (<see cref="EventState"/>). A row with no record was never begun
/// and only such a row may be dropped; a row that was begun is answered by a further step, which looks at the event and tells by these states whether it is as the app left it or somebody else changed it.
/// </summary>
public sealed record Sent(Guid? Cal = null, string? Id = null, string[]? States = null)
{
    /// <summary>States kept of blind tries (an insert that is sent again): more would only be years of an unreachable Google.</summary>
    private const int Most = 50;

    public static Sent? From(string? json) => json is null ? null : JsonSerializer.Deserialize<Sent>(json, JsonSerializerOptions.Web);
    public string ToJson() => JsonSerializer.Serialize(this, JsonSerializerOptions.Web);

    /// <summary>Whether something was tried under this id in this calendar.</summary>
    public bool Tried(Guid calendar, string id) => Cal == calendar && Id == id && States is { Length: > 0 };

    /// <summary>Whether the app may have left the event in this state.</summary>
    public bool Left(Guid calendar, string id, string state) => Tried(calendar, id) && (States!.Contains(state)
        // a full read that does not list an event says no more than "not there": deleted or never made
        || state == EventState.Absent && (States.Contains(EventState.None) || States.Contains(EventState.Cancelled)));

    /// <summary>After the event was looked at: it is as <paramref name="now"/> says, and the try may leave it as <paramref name="after"/>.</summary>
    public static Sent Seen(Guid calendar, string id, string now, string after) => new(calendar, id, now == after ? [now] : [now, after]);

    /// <summary>A try without a look (an insert under an id of the app): what was possible before stays possible.</summary>
    public Sent Blind(Guid calendar, string id, string after) =>
        new(calendar, id, [.. (Tried(calendar, id) ? States! : [EventState.None]).Append(after).Distinct().TakeLast(Most)]);
}

/// <summary>The state of an event as one text, over the fields the app writes, however Google spells them.</summary>
public static class EventState
{
    /// <summary>There is no event under the id (never made).</summary>
    public const string None = "none";
    /// <summary>The event is deleted.</summary>
    public const string Cancelled = "cancelled";
    /// <summary>A full read did not list it (deleted or never made).</summary>
    public const string Absent = "absent";

    public static string Of(JsonElement? e) => e is not { ValueKind: JsonValueKind.Object } o ? None : Of(JsonNode.Parse(o.GetRawText())!.AsObject());

    private static string Of(JsonObject e)
    {
        if ((string?)e["status"] == "cancelled") return Cancelled;
        return new JsonArray(
            Text(e["summary"]), Moment(e["start"]), Moment(e["end"]), Text(e["transparency"]) is { Length: > 0 } t ? t : "opaque",
            Text(e["location"]), Text(e["description"]), Text(e["colorId"]), Reminders(e["reminders"]), Rule(e["recurrence"])).ToJsonString();
    }

    /// <summary>The state after a PATCH of <paramref name="body"/> on <paramref name="current"/> (null: a new event), which is alive then.</summary>
    public static string After(JsonElement? current, JsonObject body)
    {
        var into = current is { ValueKind: JsonValueKind.Object } o ? JsonNode.Parse(o.GetRawText())!.AsObject() : new JsonObject();
        Merge(into, body);
        into.Remove("status");
        return Of(into);
    }

    /// <summary>The merge of a PATCH: objects by their fields, anything else is replaced, null removes.</summary>
    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch)
        {
            if (value is null) target.Remove(key);
            else if (value is JsonObject po && target[key] is JsonObject to) Merge(to, po);
            else target[key] = value.DeepClone();
        }
    }

    private static string Text(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s ?? "" : "";

    private static string Moment(JsonNode? n)
    {
        if (n is not JsonObject o) return "";
        if (Text(o["date"]) is { Length: > 0 } day) return day;
        var at = Text(o["dateTime"]);
        return DateTimeOffset.TryParse(at, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture) : at;
    }

    public static string Reminders(JsonNode? n)
    {
        if (n is not JsonObject o || o["useDefault"] is JsonValue d && d.TryGetValue(out bool use) && use) return "default";
        return o["overrides"] is JsonArray list
            ? string.Join(',', list.OfType<JsonObject>().Select(x => Text(x["method"]) + ":" + (x["minutes"]?.ToJsonString() ?? "")).Order(StringComparer.Ordinal)) : "";
    }

    private static string Rule(JsonNode? n)
    {
        if (n is not JsonArray { Count: > 0 } a) return "";
        var lines = a.Select(Text).ToArray();
        var (rule, taken) = Recurrence.FromGoogleLines(lines, "UTC");
        return rule is null ? string.Join('\n', lines) : rule + "|" + string.Join(',', taken.Select(d => d.ToString("yyyyMMdd", CultureInfo.InvariantCulture)));
    }
}

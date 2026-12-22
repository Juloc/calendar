using System.Text.Json;

namespace Calendar.Google;

/// <summary>
/// The rules of writing into a calendar of the person's own that the app did not make, as pure functions (ARCHITECTURE.md 2.2). The services and <see cref="GoogleWriter"/> both ask them, the writer about the event as Google holds it
/// right before it writes. When a case is unclear the answer is "do not write".
/// </summary>
public static class WriteRules
{
    /// <summary>Why an event is not the person's to change: <c>type</c> (a birthday, out of office, focus time, working location, from Gmail or a kind the app does not know), <c>invited</c> (somebody else organises it), <c>locked</c>.</summary>
    public const string NotPlain = "type", Invited = "invited", Locked = "locked";

    /// <summary>Why the event is not to be changed (null: nothing speaks against it) and how many guests it has: everybody on it besides the account itself. Never who.</summary>
    public static (string? Fixed, int Guests) Facts(JsonElement e)
    {
        var guests = 0;
        if (e.TryGetProperty("attendees", out var list) && list.ValueKind == JsonValueKind.Array)
            guests = list.EnumerateArray().Count(a => !IsTrue(a, "self"));
        if (IsTrue(e, "attendeesOmitted")) guests = Math.Max(guests, 1);          // not all of them were told: there are guests
        string? why = null;
        if (e.TryGetProperty("eventType", out var t) && (t.ValueKind != JsonValueKind.String || t.GetString() != "default")) why = NotPlain;
        else if (e.TryGetProperty("organizer", out var o) && o.ValueKind == JsonValueKind.Object && !IsTrue(o, "self")) why = Invited;
        else if (IsTrue(e, "locked") || IsTrue(e, "privateCopy")) why = Locked;
        return (why, guests);
    }

    private static bool IsTrue(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
}

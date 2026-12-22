using Base.Core.Ics;
using System.Text.Json;
using Base.Core;
using Base.Web;
using Calendar.Fixed;

namespace Calendar.Ai;

/// <summary>The one code of calendar's own beside the base's five (AI-01): the answer was well formed but asks for something that may not be done (a time in the past, an unknown label); nothing is proposed. Its text is <c>err.ai_refused</c> (I18N-02).</summary>
public static class AiRefused
{
    public const string Code = "ai_refused";
    public static Error Error() => new((ErrorKind)422, Code, "The AI proposed something that cannot be done.");
}

/// <summary>Text that goes into a prompt: one line, none of the characters of the data block, no control characters, cut (MILESTONE-5.md 7, point 2).</summary>
public static class AiText
{
    public static string Plain(string? s, int max) => IcsText.Clean((s ?? "").Replace('<', ' ').Replace('>', ' ').Replace('\n', ' ').Replace('\r', ' ').Replace('|', '/'), max);
}

/// <summary>
/// The strict reading of an answer: the whole text is exactly one JSON value (no prose before or after, no markdown fence, no second object), an object has
/// only the keys of its schema and none twice. Anything else is <c>ai_failed</c>; the caller keeps the plain result (MILESTONE-5.md 7, point 3).
/// </summary>
public static class AiJson
{
    public const int MaxChars = 100_000;

    public static Result<JsonElement> Root(string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer) || answer.Length > MaxChars) return AiCodes.FailedError();
        try
        {
            using var doc = JsonDocument.Parse(answer.Trim(), new JsonDocumentOptions { MaxDepth = 8 });      // a second value or text around it makes the parser throw
            return doc.RootElement.Clone();
        }
        catch (JsonException) { return AiCodes.FailedError(); }
    }

    /// <summary>The answer as one object with only the given keys.</summary>
    public static Result<JsonElement> Object(string? answer, params string[] keys)
    {
        var root = Root(answer);
        if (!root.Ok) return root;
        return KeysOk(root.Value, keys) ? root : AiCodes.FailedError();
    }

    /// <summary>The answer as one array of objects with only the given keys (the shape of the task sorter).</summary>
    public static Result<List<JsonElement>> Array(string? answer, int max, params string[] keys)
    {
        var root = Root(answer);
        if (!root.Ok) return root.Error!;
        if (root.Value.ValueKind != JsonValueKind.Array || root.Value.GetArrayLength() > max) return AiCodes.FailedError();
        var items = new List<JsonElement>();
        foreach (var o in root.Value.EnumerateArray())
        {
            if (!KeysOk(o, keys)) return AiCodes.FailedError();
            items.Add(o);
        }
        return items;
    }

    public static bool KeysOk(JsonElement o, params string[] keys)
    {
        if (o.ValueKind != JsonValueKind.Object) return false;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in o.EnumerateObject())
            if (!keys.Contains(p.Name, StringComparer.Ordinal) || !seen.Add(p.Name)) return false;
        return true;
    }

    /// <summary>A string value, cleaned and cut; "" when the key is missing or not a string. Never HTML: the page shows it as text.</summary>
    public static string Text(JsonElement o, string key, int max) =>
        o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? IcsText.Clean(v.GetString(), max) : "";
}

/// <summary>What a label of the context stands for. The id stays on the server; the AI only ever sees the label.</summary>
/// <remarks><c>Series</c>: an occurrence of one of the person's repeating entries; named in the context, never resolved (moving a series from the AI is out of scope).</remarks>
public enum LabelKind { Own, Read, Family, Series }

public sealed record LabelRef(LabelKind Kind, Guid Id, string Origin, bool Pinned, string State = "planned");

/// <summary>
/// The references of an answer (MILESTONE-5.md 7, point 4): the AI names a thing by the label the context gave it, and the server turns the label into one of the
/// person's own planner blocks. Anything else, an unknown label, an id, an event of a read calendar, a pinned or hand entry, somebody else's, is dropped (null).
/// </summary>
public static class AiRefs
{
    /// <summary>
    /// A label to the id of one of the person's own entries, or null. By default only a planner block (origin routine or task) that is not pinned and still planned.
    /// <paramref name="allowHand"/> (the parse preview only, DECISIONS.md 5c): the person's hand-made entries too, pinned or not, because the person confirms the move
    /// themself, as if they pressed the button. A done, skipped or cancelled entry never resolves; nor does an event of a read calendar, a fixed date or somebody else's row.
    /// </summary>
    public static Guid? Resolve(IReadOnlyDictionary<string, LabelRef> labels, string? label, bool allowHand = false) =>
        label is not null && labels.TryGetValue(label.Trim(), out var r) && r is { Kind: LabelKind.Own, State: "planned" } && r.Id != Guid.Empty
            && ((r.Origin is "routine" or "task" && !r.Pinned) || (allowHand && r.Origin is "hand" or "ai")) ? r.Id : null;
}

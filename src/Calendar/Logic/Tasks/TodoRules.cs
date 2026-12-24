using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Calendar.TodoLine;

// The open items of To-Do: the planner lays them as blocks, and the ones with a due day show on their day (docs/DATES-WITH-TODO.md). To-Do's door is GET /api/v1/plannable (its ARCHITECTURE.md, section 9). Everything the other side says is data: it is cut to
// these limits and a row that does not fit is skipped, never repaired into something it did not say.

/// <summary>One open item, for one person (by the hub's <c>sub</c>), as it is kept. <c>Minutes</c> and <c>MinPart</c> are null when the person gave none.</summary>
public sealed record TodoItem(string Sub, Guid Id, string Occurrence, string Title, DateOnly? DueOn, TimeOnly? DueTime, int Version)
{
    public int? Minutes { get; init; }
    public int? MinPart { get; init; }
    public bool Splittable { get; init; }
    public DateOnly? NotBefore { get; init; }
    public int Priority { get; init; } = 2;
}

/// <summary>
/// What a read of the door says, after the limits. <see cref="Open"/> are the items to keep; <see cref="Touched"/> is every well-formed item the answer names (open or not): what the person had of it before goes first, so a done item, a changed
/// occurrence disappears. <see cref="Gone"/> are ids that no longer exist at all. <see cref="Skipped"/> counts the rows that did not fit; <see cref="Cut"/> says the answer was longer than <see cref="TodoRules.MaxItems"/>.
/// </summary>
public sealed record TodoBatch(string Cursor, bool Full, IReadOnlyList<TodoItem> Open, IReadOnlyList<(string Sub, Guid Id)> Touched, IReadOnlyList<Guid> Gone, int Skipped, bool Cut);

/// <summary>One item on one day, for the pages: where it leads is already built on the origin of To-Do (its <c>/items/{id}</c>). <c>Done</c>: ticked off here, it can be taken back.</summary>
public sealed record TodoDue(Guid Id, string Title, DateOnly Day, TimeOnly? Time, string Href, string Occurrence = "-", bool Done = false);

/// <summary>The days a page asks for: <see cref="From"/> up to, not including, <see cref="To"/>.</summary>
public sealed record TodoSpan(DateOnly From, DateOnly To);

public static class TodoRules
{
    public const int MaxItems = 2000, MaxTitle = 200, MaxSub = 200, MaxCursor = 200, MaxPerPage = 500;

    /// <summary>The mapper: the answer of the door as text to a batch; null when it is not an answer of the door at all (no cursor, not an object).</summary>
    public static TodoBatch? Map(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (Prop(root, "cursor") is not { ValueKind: JsonValueKind.String } c || c.GetString() is not { Length: > 0 and <= MaxCursor } cursor) return null;
            var full = Prop(root, "full") is { ValueKind: JsonValueKind.True };
            List<TodoItem> open = [];
            List<(string, Guid)> touched = [];
            List<Guid> gone = [];
            int skipped = 0, seen = 0;
            var cut = false;

            if (Prop(root, "gone") is { ValueKind: JsonValueKind.Array } g)
                foreach (var x in g.EnumerateArray())
                {
                    if (gone.Count >= MaxItems) break;
                    if (x.ValueKind == JsonValueKind.String && Guid.TryParse(x.GetString(), out var id)) gone.Add(id); else skipped++;
                }

            if (Prop(root, "people") is { ValueKind: JsonValueKind.Array } people)
                foreach (var p in people.EnumerateArray())
                {
                    if (p.ValueKind != JsonValueKind.Object || Prop(p, "sub") is not { ValueKind: JsonValueKind.String } s || s.GetString() is not { Length: > 0 and <= MaxSub } sub) { skipped++; continue; }
                    if (Prop(p, "items") is not { ValueKind: JsonValueKind.Array } items) continue;
                    foreach (var i in items.EnumerateArray())
                    {
                        if (seen >= MaxItems) { cut = true; break; }
                        seen++;
                        if (Item(sub, i, out var item, out var id, out var isOpen) is false) { skipped++; continue; }
                        touched.Add((sub, id));
                        if (item is not null) open.Add(item);
                    }
                }
            return new TodoBatch(cursor, full, open, touched, gone, skipped, cut);
        }
        catch (JsonException) { return null; }
    }

    /// <returns>false: the row is not usable at all (nothing is touched). True with <paramref name="isOpen"/> false: the item is named but is not open. True, open, <paramref name="item"/> null: open but it has no title.</returns>
    private static bool Item(string sub, JsonElement e, out TodoItem? item, out Guid id, out bool isOpen)
    {
        item = null; id = default; isOpen = false;
        if (e.ValueKind != JsonValueKind.Object) return false;
        if (Prop(e, "id") is not { ValueKind: JsonValueKind.String } idText || !Guid.TryParse(idText.GetString(), out id)) return false;
        if (Prop(e, "state") is not { ValueKind: JsonValueKind.String } st) return false;
        isOpen = st.GetString() == "open";
        if (!isOpen) return true;
        if (Prop(e, "occurrence") is not { ValueKind: JsonValueKind.String } occ || Occurrence(occ.GetString()) is not { } occurrence) return false;
        if (Prop(e, "version") is not { ValueKind: JsonValueKind.Number } v || !v.TryGetInt32(out var version) || version < 0) return false;
        if (Prop(e, "title") is not { ValueKind: JsonValueKind.String } t || Title(t.GetString()) is not { } title) return true;
        TimeOnly? time = Prop(e, "dueTime") is { ValueKind: JsonValueKind.String } tt && TimeOnly.TryParseExact(tt.GetString(), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var tm) ? tm : null;
        // a due day that is not as To-Do writes one: the row is not kept (nothing is guessed)
        if (Prop(e, "dueOn") is { ValueKind: JsonValueKind.String } dd && Day(dd.GetString()) is null) return true;
        DateOnly? Date(string name) => Prop(e, name) is { ValueKind: JsonValueKind.String } d ? Day(d.GetString()) : null;
        int? Whole(string name, int max) => Prop(e, name) is { ValueKind: JsonValueKind.Number } n && n.TryGetInt32(out var x) && x >= 1 && x <= max ? x : null;
        item = new TodoItem(sub, id, occurrence, title, Date("dueOn"), time, version)
        {
            Minutes = Whole("minutes", 600), MinPart = Whole("minPartMinutes", 600), Splittable = Prop(e, "splittable") is { ValueKind: JsonValueKind.True }, NotBefore = Date("notBefore"), Priority = Whole("priority", 3) ?? 2,
        };
        return true;
    }

    private static JsonElement? Prop(JsonElement o, string name)
    {
        foreach (var p in o.EnumerateObject()) if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    /// <summary>A title as it may be shown: no control and no format characters (a right-to-left override changes how a line reads), blanks collapsed, cut to <see cref="MaxTitle"/>; null when nothing is left.</summary>
    public static string? Title(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var b = new StringBuilder(Math.Min(raw.Length, MaxTitle));
        var space = false;
        foreach (var ch in raw)
        {
            var cat = char.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.Format || cat == UnicodeCategory.PrivateUse || cat == UnicodeCategory.OtherNotAssigned) continue;
            if (char.IsWhiteSpace(ch) || char.IsControl(ch)) { space = b.Length > 0; continue; }
            if (space) { b.Append(' '); space = false; }
            b.Append(ch);
        }
        if (b.Length == 0) return null;
        var text = b.ToString();
        if (text.Length > MaxTitle) { var n = char.IsHighSurrogate(text[MaxTitle - 1]) ? MaxTitle - 1 : MaxTitle; text = text[..n]; }
        return text;
    }

    /// <summary>The due day as To-Do writes it (<c>2026-12-14</c>), 2001 to 2099; null for anything else.</summary>
    public static DateOnly? Day(string? text) =>
        text is { Length: 10 } && DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 2001 and <= 2099 ? d : null;

    /// <summary>The occurrence: a due day, or <c>-</c> for a task.</summary>
    public static string? Occurrence(string? text) => text == "-" ? text : Day(text) is { } d ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null;

    /// <summary>The address of an item in To-Do, built on the origin of the connection (never on anything the answer says).</summary>
    public static string Href(string origin, Guid id) => origin.TrimEnd('/') + "/items/" + id.ToString("D");
}

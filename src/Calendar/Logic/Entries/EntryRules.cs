using System.Globalization;
using Base.Core;

namespace Calendar.Entries;

/// <summary>
/// An entry as a person (or a model) gives it. Only the title and the two moments are needed; the rest has a default (an entry is busy, lasts no all day and is an "event"). Place, note, colour (one of <see cref="EntryRules.Colors"/>),
/// repeat (an RRULE, see <see cref="Recurrence"/>) and reminders (up to five, each the minutes before the start, 0 to 10080; <c>RemindMinutes</c> is the old single field) are optional; an empty text is "none".
/// </summary>
public sealed record EntryInput(string Title, string Start, string End, bool? AllDay = null, bool? Busy = null, string? Kind = null,
    string? Location = null, string? Notes = null, string? Color = null, string? Recur = null, int? RemindMinutes = null, int[]? Reminders = null)
{
    /// <summary>The person's calendar of the app it goes into (the sheets' choice); null: THE own one for a new entry, the calendar it is in for an existing one. Never part of a tool's input: a tool writes where it always did.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public Guid? CalendarId { get; init; }
}

/// <summary>An entry that passed its checks, with the defaults filled in.</summary>
public sealed record CheckedEntry(string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay, bool Busy, string Kind,
    string? Location = null, string? Notes = null, string? Color = null, string? Recur = null, int[]? Reminders = null);

/// <summary>The rules of an entry that are more than one statement or no statement at all: the moments, the bounds, the kinds (ARCHITECTURE.md 10). Pure: no database.</summary>
public static class EntryRules
{
    /// <summary>The code of an end that is not after the start (the text is <c>form.error.end_before_start</c>).</summary>
    public const string EndBeforeStart = "end_before_start";

    public const int MaxRangeDays = 42, MaxRows = 1000, MaxEntryDays = 14;
    public const int MaxLocation = 200, MaxNotes = 2000, MaxRemindMinutes = 10080, MaxReminders = 5;          // five is Google's limit
    public static readonly string[] Kinds = ["event", "appointment", "other"];
    /// <summary>The names of the colours (Google's event colours that the app writes; the names are stored, <see cref="Calendar.Google.EventJson"/> maps them to Google's ids).</summary>
    public static readonly string[] Colors = ["tomato", "tangerine", "banana", "basil", "peacock", "blueberry", "grape", "graphite"];

    /// <summary>A moment as text, in the years 2000 to 2100; the database takes UTC only. A missing value is "required", a wrong one "invalid".</summary>
    public static DateTimeOffset Instant(Validator v, string field, string? value)
    {
        if (value is not null && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) && t.Year is >= 2000 and <= 2100) return t.ToUniversalTime();
        v.Fail(field, value is null ? Validator.Required : Validator.NotValid);
        return default;
    }

    /// <summary>The range of a read: both ends valid, the end after the start, at most <see cref="MaxRangeDays"/> long.</summary>
    public static (Validator V, DateTimeOffset From, DateTimeOffset To) Range(string? from, string? to)
    {
        var v = new Validator();
        var f = Instant(v, "from", from);
        var t = Instant(v, "to", to);
        if (v.Ok && (t <= f || t - f > TimeSpan.FromDays(MaxRangeDays))) v.Fail("to", Validator.OutOfRange);
        return (v, f, t);
    }

    public static (Validator V, CheckedEntry Entry) Check(EntryInput b)
    {
        var v = new Validator();
        var title = v.Text("title", b.Title, 200);
        var start = Instant(v, "start", b.Start);
        var end = Instant(v, "end", b.End);
        if (v.Ok && end <= start) v.Fail("end", EndBeforeStart);
        else if (v.Ok && end - start > TimeSpan.FromDays(MaxEntryDays)) v.Fail("end", Validator.OutOfRange);
        var kind = b.Kind is null ? "event" : v.OneOf("kind", b.Kind, Kinds);
        var location = v.OptionalText("location", b.Location, MaxLocation);
        var notes = v.OptionalText("notes", b.Notes, MaxNotes, multiline: true);
        var color = string.IsNullOrEmpty(b.Color) ? null : v.OneOf("color", b.Color, Colors);
        string? recur = null;
        if (!string.IsNullOrWhiteSpace(b.Recur) && (recur = Recurrence.Check(b.Recur)) is null) v.Fail("recur", Validator.NotValid);
        // the list wins; without one the old single field says it
        var asked = b.Reminders ?? (b.RemindMinutes is { } single ? [single] : []);
        var reminders = asked.Distinct().Order().ToArray();
        if (reminders.Length > MaxReminders || reminders.Any(m => m is < 0 or > MaxRemindMinutes)) v.Fail("remind", Validator.OutOfRange);
        return (v, new CheckedEntry(title, start, end, b.AllDay ?? false, b.Busy ?? true, kind, location.Length == 0 ? null : location, notes.Length == 0 ? null : notes, color, recur, reminders));
    }
}

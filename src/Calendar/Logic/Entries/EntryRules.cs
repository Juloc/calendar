using System.Globalization;
using Base.Core;

namespace Calendar.Entries;

/// <summary>An entry as a person (or a model) gives it. Only the title and the two moments are needed; the rest has a default (an entry is busy, lasts no all day and is an "event").</summary>
public sealed record EntryInput(string Title, string Start, string End, bool? AllDay = null, bool? Busy = null, string? Kind = null);

/// <summary>An entry that passed its checks, with the defaults filled in.</summary>
public sealed record CheckedEntry(string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay, bool Busy, string Kind);

/// <summary>The rules of an entry that are more than one statement or no statement at all: the moments, the bounds, the kinds (ARCHITECTURE.md 10). Pure: no database.</summary>
public static class EntryRules
{
    public const int MaxRangeDays = 42, MaxRows = 1000, MaxEntryDays = 14;
    public static readonly string[] Kinds = ["event", "appointment", "other"];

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
        if (v.Ok && (end <= start || end - start > TimeSpan.FromDays(MaxEntryDays))) v.Fail("end", Validator.OutOfRange);
        var kind = b.Kind is null ? "event" : v.OneOf("kind", b.Kind, Kinds);
        return (v, new CheckedEntry(title, start, end, b.AllDay ?? false, b.Busy ?? true, kind));
    }
}

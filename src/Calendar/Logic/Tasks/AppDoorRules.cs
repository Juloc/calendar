using Base.Core.Ics;
using System.Globalization;
using System.Text.RegularExpressions;
using Base.Core;
using Base.Data;
using Calendar.Fixed;

namespace Calendar.Tasks;

// What other apps send through the door /api/v1 and how it is read (docs/MILESTONE-4.md 5). The person and the app come from the key, never from the request.

/// <summary>What an app asks to take back: the reference only.</summary>
public sealed record AppRefInput(string? Reference);

/// <summary>A date of an app (an exam, a trip): moments as text (2026-12-31T08:00:00+01:00), a day for an all-day date; without an end it lasts an hour, or a day.</summary>
public sealed record PutDateV1Input(string? Reference, string? Title, string? Start, string? End, bool? AllDay);

/// <summary>What an app is told of a date it sent.</summary>
public sealed record AppDateAck(string Reference);

public static class AppDoorRules
{
    public static readonly Regex RefRule = new("^[A-Za-z0-9._:-]{1,100}$", RegexOptions.Compiled, TimeSpan.FromMilliseconds(50));

    /// <summary>A reference of 1 to 100 letters, digits and . _ : - (anything else is <c>bad_request</c>).</summary>
    public static Error? Reference(string? reference) =>
        reference is not null && RefRule.IsMatch(reference) ? null : Error.Invalid("bad_request", "The reference is not valid.");

    public static (Validator V, string Title, DateTimeOffset Start, DateTimeOffset End, bool AllDay) DateCheck(PutDateV1Input b)
    {
        var v = new Validator();
        var title = IcsText.Clean(v.Text("title", b.Title, 200), 200);
        var start = Instant(v, "start", b.Start);
        var allDay = b.AllDay ?? false;
        var end = b.End is null ? start + (allDay ? TimeSpan.FromDays(1) : TimeSpan.FromHours(1)) : Instant(v, "end", b.End);
        if (v.Ok && (end <= start || end - start > TimeSpan.FromDays(31))) v.Fail("end", Validator.OutOfRange);
        if (v.Ok && title.Length == 0) v.Fail("title", Validator.Required);
        return (v, title, start, end, allDay);
    }

    private static DateTimeOffset Instant(Validator v, string field, string? value)
    {
        if (value is not null && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) && t.Year is >= 2000 and <= 2100) return t.ToUniversalTime();
        v.Fail(field, value is null ? Validator.Required : Validator.NotValid);
        return default;
    }
}


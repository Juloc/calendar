using Base.Core.Ics;
using Base.Core;

namespace Calendar.Fixed;

/// <summary>A subscription link as a person gives it: a name and the address of the feed. On a change the address may be left out (a rename needs no fetch).</summary>
public sealed record SourceInput(string? Title, string? Url);

/// <summary>A link with its new values.</summary>
public sealed record UpdateSourceInput(Guid Id, string? Title, string? Url);

/// <summary>A birthday as a person gives it. The year is optional (without it no age is shown).</summary>
public sealed record BirthdayInput(string? Name, int? Month, int? Day, int? Year);

/// <summary>A birthday with its new values.</summary>
public sealed record UpdateBirthdayInput(Guid Id, string? Name, int? Month, int? Day, int? Year);

/// <summary>What a person sees of a link. The address is never returned: only the host it points to.</summary>
public sealed record SourceView(Guid Id, string Title, string Host, DateTimeOffset? FetchedAt, string? Error, int Entries)
{
    public static SourceView From(SourceRow s) => new(s.Id, s.Title, FeedUrl.Host(s.Url), s.FetchedAt, s.Error, s.Entries);
}

/// <summary>The rules of fixed dates that are more than one statement: what a link and a birthday must look like. Pure: no database, no network.</summary>
public static class FixedRules
{
    public const int AddSeconds = 3, RefreshSeconds = 30, BirthdaySeconds = 1;

    /// <summary>A link to add: a name and an address that passes <see cref="FeedUrl.Check"/> (https, public host; a loopback address only when local feeds are allowed).</summary>
    public static (Validator V, string Title, string Url) Source(SourceInput b, bool allowLocal)
    {
        var v = new Validator();
        var title = v.Text("title", b.Title, 100);
        var url = v.Text("url", b.Url, FeedUrl.MaxLength);
        if (v.Ok && FeedUrl.Check(url, allowLocal) is null) v.Fail("url", Validator.NotValid);
        return (v, title, url.Trim());
    }

    /// <summary>A link to change: the name, and the address only when one is given (then it is checked like a new one).</summary>
    public static (Validator V, string Title, string? Url) SourceChange(UpdateSourceInput b, bool allowLocal)
    {
        var v = new Validator();
        var title = v.Text("title", b.Title, 100);
        string? url = null;
        if (!string.IsNullOrWhiteSpace(b.Url))
        {
            url = v.Text("url", b.Url, FeedUrl.MaxLength).Trim();
            if (v.Ok && FeedUrl.Check(url, allowLocal) is null) v.Fail("url", Validator.NotValid);
        }
        return (v, title, url);
    }

    public static (Validator V, string Name, int Month, int Day, int? Year) Birthday(string? rawName, int? rawMonth, int? rawDay, int? rawYear)
    {
        var v = new Validator();
        var name = IcsText.Clean(v.Text("name", rawName, 100), IcsParser.MaxTitle);
        if (v.Ok && name.Length == 0) v.Fail("name", Validator.Required);
        var month = v.Int("month", rawMonth, 1, 12);
        var day = v.Int("day", rawDay, 1, 31);
        int? year = null;
        if (rawYear is { } y) year = v.Int("year", y, 1900, 2100);
        if (v.Ok && day > DateTime.DaysInMonth(2000, month)) v.Fail("day", Validator.OutOfRange);       // 2000 is a leap year: 29 February is allowed
        return (v, name, month, day, year);
    }
}

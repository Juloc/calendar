using System.Globalization;
using System.Text.Json.Serialization;
using Base.Core;

namespace Calendar.Plans;

/// <summary>
/// A routine as a person (or a model) gives it. What is left out has a default: a routine, one a day, every day, active, flexible, priority 2. The mark (colour and symbol) is the person's page only, no tool takes or says it; on a
/// change it is kept unless <c>SetMark</c> says to write it (then an empty one is the app's default).
/// </summary>
public sealed record RoutineRequest(string? Title, string? Kind = null, int? Minutes = null, string? PerPeriod = null, int? Times = null, int? DaysOfWeek = null, string? WindowFrom = null, string? WindowTo = null, bool? Flexible = null,
    int? MinGapMinutes = null, int? AfterWorkMinutes = null, int? Priority = null, bool? Active = null, string? StartsOn = null, string? EndsOn = null,
    [property: JsonIgnore] int? Colour = null, [property: JsonIgnore] string? Icon = null, [property: JsonIgnore] bool SetMark = false);

/// <summary>A routine to change: its id and all the values it has afterwards.</summary>
public sealed record UpdateRoutineInput(Guid Id, RoutineRequest Routine);

/// <summary>The local days a read asks for (<c>yyyy-MM-dd</c>, both included; at most <see cref="RoutineRules.MaxHintDays"/> days).</summary>
public sealed record HintRange(string From, string To);

/// <summary>One local day (<c>yyyy-MM-dd</c>, 2000 to 2100).</summary>
public sealed record DayInput(string Day);

/// <summary>The rules of a routine and of the days a read asks for that are more than one statement: the bounds, the window, the days of a week (ARCHITECTURE.md 4). Pure: no database.</summary>
public static class RoutineRules
{
    public const int MaxHintDays = 14;
    public static readonly string[] Kinds = ["routine", "break"], Periods = ["day", "week"];

    public static (Validator V, RoutineInput? Input) Check(RoutineRequest b)
    {
        var v = new Validator();
        var title = v.Text("title", b.Title, 100);
        var kind = v.OneOf("kind", b.Kind ?? "routine", Kinds);
        var minutes = v.Int("minutes", b.Minutes, 5, 480);
        var per = v.OneOf("perPeriod", b.PerPeriod ?? "day", Periods);
        var times = kind == "break" ? 1 : v.Int("times", b.Times ?? 1, 1, 14);
        var days = v.Int("daysOfWeek", b.DaysOfWeek ?? 127, 1, 127);
        var from = Time(v, "windowFrom", b.WindowFrom);
        var to = Time(v, "windowTo", b.WindowTo);
        var gap = v.Int("minGapMinutes", b.MinGapMinutes ?? 0, 0, 240);
        int? after = null;
        if (kind == "break") after = v.Int("afterWorkMinutes", b.AfterWorkMinutes, 15, 480);
        var priority = v.Int("priority", b.Priority ?? 2, 1, 3);
        var starts = Date(v, "startsOn", b.StartsOn);
        var ends = Date(v, "endsOn", b.EndsOn);
        if (b.Colour is < 0 or > 9) v.Fail("colour", Validator.OutOfRange);
        if (b.Icon is not null && !RoutineMarks.Icons.Contains(b.Icon)) v.Fail("icon", Validator.NotValid);
        if (v.Ok && (to.CompareTo(from) <= 0 || (TimeOnly.Parse(to) - TimeOnly.Parse(from)).TotalMinutes < minutes)) v.Fail("windowTo", Validator.OutOfRange);      // the window must hold the block
        if (v.Ok && starts is { } s && ends is { } e && e < s) v.Fail("endsOn", Validator.OutOfRange);
        if (v.Ok && per == "week" && times > BitCount(days)) v.Fail("times", Validator.OutOfRange);
        if (v.Ok && !(b.Flexible ?? true) && per == "day" && times > 1) v.Fail("times", Validator.OutOfRange);      // a fixed routine sits at the start of its window: twice a day cannot be
        return v.Ok ? (v, new RoutineInput(title, kind, minutes, per, times, days, from, to, b.Flexible ?? true, gap, after, priority, b.Active ?? true, starts, ends, b.Colour, b.Icon, b.SetMark)) : (v, null);
    }

    public static (Validator V, DateOnly From, DateOnly To) Hints(HintRange r)
    {
        var v = new Validator();
        var f = RequiredDate(v, "from", r.From);
        var t = RequiredDate(v, "to", r.To);
        if (v.Ok && (t < f || t.DayNumber - f.DayNumber >= MaxHintDays)) v.Fail("to", Validator.OutOfRange);
        return (v, f, t);
    }

    public static (Validator V, DateOnly Day) Day(DayInput i)
    {
        var v = new Validator();
        return (v, RequiredDate(v, "day", i.Day));
    }

    private static int BitCount(int mask) => Convert.ToString(mask, 2).Count(c => c == '1');

    private static string Time(Validator v, string field, string? value)
    {
        if (value is { Length: 5 } && TimeOnly.TryParseExact(value, "HH:mm", out _)) return value;
        v.Fail(field, value is null ? Validator.Required : Validator.NotValid);
        return "00:00";
    }

    private static DateOnly RequiredDate(Validator v, string field, string? value)
    {
        if (string.IsNullOrEmpty(value)) { v.Fail(field, Validator.Required); return default; }
        return Date(v, field, value) ?? default;
    }

    private static DateOnly? Date(Validator v, string field, string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 2000 and <= 2100) return d;
        v.Fail(field, Validator.NotValid);
        return null;
    }
}

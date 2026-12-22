using Base.Core.Ics;
using System.Globalization;
using Base.Core;
using Calendar.Fixed;

namespace Calendar.Tasks;

/// <summary>An area as a person gives it: a name (at most 50 characters) and a hue (0 to 359; 200 when left out).</summary>
public sealed record AreaInput(string? Name, int? Hue);

/// <summary>An area with its new values.</summary>
public sealed record UpdateAreaInput(Guid Id, string? Name, int? Hue);

/// <summary>A task as a person gives it. Dates are in the form 2026-12-31; <c>AreaId</c> names one of the person's own areas.</summary>
public sealed record TaskRequest(string? Title, string? Note, int? Minutes, int? MinPartMinutes, bool? Splittable, string? DueOn, string? NotBefore, int? Priority, string? AreaId);

/// <summary>A task with all the values it has afterwards.</summary>
public sealed record UpdateTaskInput(Guid Id, string? Title, string? Note, int? Minutes, int? MinPartMinutes, bool? Splittable, string? DueOn, string? NotBefore, int? Priority, string? AreaId)
{
    public TaskRequest Task => new(Title, Note, Minutes, MinPartMinutes, Splittable, DueOn, NotBefore, Priority, AreaId);
}

/// <summary>The state of a task: <c>open</c>, <c>done</c> or <c>dropped</c>.</summary>
public sealed record TaskStateInput(Guid Id, string? State);

/// <summary>Which tasks, a page at a time (newest first): by state, by area (an id, or "none") and by due date ("soon" is the next seven days of the person's own day, "none" is without a date).</summary>
public sealed record TaskQuery(string? State = null, string? Area = null, string? Due = null, int? Limit = null, string? Cursor = null);

/// <summary>The rules of areas and tasks that are more than one statement: what each input must look like. Pure: no database (that an area belongs to the person is asked where the input is used).</summary>
public static class TaskRules
{
    public static readonly string[] States = ["open", "done", "dropped"];

    public static (Validator V, string Name, int Hue) Area(string? rawName, int? rawHue)
    {
        var v = new Validator();
        var name = TextCheck(v, "name", rawName, 50);
        var hue = v.Int("hue", rawHue ?? 200, 0, 359);
        return (v, name, hue);
    }

    /// <summary>The input of a task. An area id that is no id is wrong here; whether the area is the person's own is asked by the service (<see cref="NotYourArea"/>).</summary>
    public static (Validator V, TaskInput? Input) Check(TaskRequest b)
    {
        var v = new Validator();
        var title = TextCheck(v, "title", b.Title, 200);
        var note = v.OptionalText("note", b.Note, 4000, multiline: true);
        var minutes = v.Int("minutes", b.Minutes ?? 30, 5, 600);
        var part = v.Int("minPartMinutes", Math.Min(b.MinPartMinutes ?? 30, Math.Max(5, b.Minutes ?? 30)), 5, 240);
        var priority = v.Int("priority", b.Priority ?? 2, 1, 3);
        var due = Date(v, "dueOn", b.DueOn);
        var notBefore = Date(v, "notBefore", b.NotBefore);
        if (v.Ok && due is { } d && notBefore is { } n && d < n) v.Fail("dueOn", Validator.OutOfRange);
        Guid? area = null;
        if (!string.IsNullOrEmpty(b.AreaId))
        {
            if (Guid.TryParse(b.AreaId, out var g)) area = g;
            else v.Fail("areaId", Validator.NotValid);
        }
        return v.Ok ? (v, new TaskInput(area, title, note, minutes, part, b.Splittable ?? false, due, notBefore, priority)) : (v, null);
    }

    /// <summary>An area of another person is never accepted: the same answer as for a wrong value.</summary>
    public static Error NotYourArea()
    {
        var v = new Validator();
        v.Fail("areaId", Validator.NotValid);
        return v.Error!;
    }

    public static Error? State(string? state, out string value)
    {
        var v = new Validator();
        value = v.OneOf("state", state, States);
        return v.Error;
    }

    /// <summary>The filter of the inbox: <c>Soon</c> is asked for (the service knows the person's day), <c>NoArea</c> and <c>NoDue</c> are the words "none".</summary>
    public static (Validator V, Guid? Area, bool NoArea, bool Soon, bool NoDue) Query(TaskQuery q)
    {
        var v = new Validator();
        if (q.State is not null) v.OneOf("state", q.State, States);
        Guid? areaId = null;
        var noArea = q.Area == "none";
        if (q.Area is not null && !noArea) { if (Guid.TryParse(q.Area, out var g)) areaId = g; else v.Fail("area", Validator.NotValid); }
        var soon = q.Due == "soon";
        var noDue = q.Due == "none";
        if (q.Due is not null && !soon && !noDue) v.Fail("due", Validator.NotValid);
        return (v, areaId, noArea, soon, noDue);
    }

    public static string TextCheck(Validator v, string field, string? value, int max)
    {
        var t = v.Text(field, value, max);
        if (v.Ok && IcsText.Clean(t, IcsParser.MaxTitle).Length == 0) v.Fail(field, Validator.Required);
        return v.Ok ? IcsText.Clean(t, max) : t;
    }

    public static DateOnly? Date(Validator v, string field, string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        if (DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) && d.Year is >= 2000 and <= 2100) return d;
        v.Fail(field, Validator.NotValid);
        return null;
    }
}

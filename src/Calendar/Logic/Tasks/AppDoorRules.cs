using Base.Core.Ics;
using System.Globalization;
using System.Text.RegularExpressions;
using Base.Core;
using Base.Data;
using Calendar.Fixed;

namespace Calendar.Tasks;

// What other apps send through the door /api/v1 and how it is read (docs/MILESTONE-4.md 5). The person and the app come from the key, never from the request.

/// <summary>A task of an app: <c>Reference</c> is the app's own name for it (the address <c>/api/v1/tasks/{reference}</c>), the area is named, never made.</summary>
public sealed record PutTaskV1Input(string? Reference, string? Title, int? Minutes, string? DueOn, string? NotBefore, string? AreaName, string? Note);

/// <summary>What an app asks for its task: the reference only.</summary>
public sealed record AppRefInput(string? Reference);

/// <summary>What an app is told of a task it sent.</summary>
public sealed record AppTaskAck(string Reference, string State);

/// <summary>The state of a task of an app and when its next block is planned.</summary>
public sealed record AppTaskState(string State, DateTimeOffset? PlannedAt);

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

    public static (Validator V, string Title, string Note, int Minutes, DateOnly? Due, DateOnly? NotBefore) TaskCheck(PutTaskV1Input b)
    {
        var v = new Validator();
        var title = v.Text("title", b.Title, 200);
        var note = v.OptionalText("note", b.Note, 4000, multiline: true);
        var minutes = v.Int("minutes", b.Minutes ?? 30, 5, 600);
        var due = TaskRules.Date(v, "dueOn", b.DueOn);
        var notBefore = TaskRules.Date(v, "notBefore", b.NotBefore);
        return (v, title, note, minutes, due, notBefore);
    }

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

/// <summary>What an app writes into the tasks of its person, in the transaction of the service that calls it (SVC-01).</summary>
public static class AppTaskWrites
{
    /// <summary>
    /// What an app sends, in one locked step: two first calls with the same reference make one task, the limits (500 open tasks for the app, 2000 for the person) are counted with the insert, an update keeps the area the person
    /// chose and the part size fits the new size.
    /// </summary>
    /// <returns>null when a limit is reached; otherwise the id of the task.</returns>
    public static async ValueTask<Guid?> UpsertAsync(SqlTx tx, Guid userId, string app, string reference, TaskInput i, Guid? areaFromName, Guid? defaultArea, int appLimit, CancellationToken ct)
    {
        await tx.ExecAsync("select pg_advisory_xact_lock(hashtextextended($1::text, 9))", ct, userId.ToString());
        var exists = (await tx.QueryAsync("select exists (select 1 from task where user_id = $1 and source_app = $2 and source_ref = $3)", r => r.GetBoolean(0), ct, userId, app, reference))[0];
        if (!exists)
        {
            var (open, ofApp) = (await tx.QueryAsync("select count(*) filter (where state = 'open'), count(*) filter (where state = 'open' and source_app = $2) from task where user_id = $1", r => (r.GetInt64(0), r.GetInt64(1)), ct, userId, app))[0];
            if (open >= TaskStore.MaxOpenTasks || ofApp >= appLimit) return null;
        }
        return (await tx.QueryAsync("""
            insert into task (id, user_id, area_id, title, note, minutes, min_part_minutes, splittable, due_on, not_before, priority, source, source_app, source_ref)
            values ($1, $2, $3, $4, $5, $6, $7, false, $8, $9, 2, 'app', $10, $11)
            on conflict (user_id, source_app, source_ref) where source_app is not null do update set
              title = $4, note = $5, minutes = $6, min_part_minutes = least(task.min_part_minutes, $6), due_on = $8, not_before = $9,
              area_id = case when $12 then $3 else task.area_id end, updated_at = now()
            returning id
            """, r => r.GetGuid(0), ct, Ids.New(), userId, areaFromName ?? defaultArea, i.Title, i.Note, i.Minutes, Math.Min(i.MinPartMinutes, i.Minutes), i.DueOn, i.NotBefore, app, reference, areaFromName is not null))[0];
    }
}

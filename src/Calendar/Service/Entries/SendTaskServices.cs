using System.Globalization;
using Base.Core;
using Base.Service;
using Calendar.TodoLine;

namespace Calendar.Services;

/// <summary>A line sent to To-Do as a task: the day it is due (<c>yyyy-MM-dd</c>), a time only when it has one (<c>HH:mm</c>), a note, and the sheet's own id (<c>Ref</c>, a GUID) so a double press answers the same item.</summary>
public sealed record TaskSendInput(string Title, string Date, string? Time, string? Note, string Ref);

/// <summary>
/// "No time? As a task to To-Do": sends the line through To-Do's door (<c>POST /api/v1/items</c>) instead of making an entry. Needs the connection with the scope <c>plan</c> and a person who signs in through the hub: the person is the caller's own
/// <c>users.hub_sub</c> (DATA-03: never an input). Whatever the other side answers becomes a fixed error code; its words are never shown. It changes nothing here (a write service for the permission and the rate, not for a row).
/// </summary>
[NoTool("the AI plans through the calendar; sending a line to To-Do is the person's own button")]
public sealed class SendAsTask(TodoLink link, TodoClient client) : Service<TaskSendInput, None>
{
    public const int MaxTitle = 200, MaxNote = 2000;

    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override Error? Validate(TaskSendInput input) => Check(input).V.Error;

    private static (Validator V, string Title, string? DueOn, string? DueTime, string? Note) Check(TaskSendInput b)
    {
        var v = new Validator();
        var title = v.Text("title", b.Title, MaxTitle);
        var note = v.OptionalText("notes", b.Note, MaxNote, multiline: true);
        string? due = null, time = null;
        if (!DateOnly.TryParseExact(b.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) v.Fail("date", string.IsNullOrWhiteSpace(b.Date) ? Validator.Required : Validator.NotValid);
        else due = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        if (!string.IsNullOrEmpty(b.Time))
        {
            if (TimeOnly.TryParseExact(b.Time, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t)) time = t.ToString("HH:mm", CultureInfo.InvariantCulture);
            else v.Fail("start", Validator.NotValid);
        }
        if (!Guid.TryParseExact(b.Ref, "D", out _)) v.Fail("ref", Validator.NotValid);
        return (v, title, due, time, note.Length == 0 ? null : note);
    }

    protected override async ValueTask<Result<None>> Run(Call<TaskSendInput> c)
    {
        var (_, title, due, time, note) = Check(c.In);
        var sub = (await c.Tx.QueryAsync("select hub_sub from users where id = $1", r => r.IsDBNull(0) ? null : r.GetString(0), c.Ct, c.UserId)).FirstOrDefault();
        if (string.IsNullOrEmpty(sub)) return Error.Conflict("todo.no_hub", "Only people who sign in through the hub can send tasks to To-Do.");
        if (await link.FindAsync(c.Ct) is not { } connection) return Error.Conflict("todo.not_connected", "Calendar is not connected to To-Do.");
        return await client.SendTaskAsync(connection, new TodoTask(sub, c.In.Ref, title, due, time, note), c.Ct) switch
        {
            TodoSend.Sent => new None(),
            TodoSend.Off => Error.Conflict("todo.off", "To-Do does not take tasks from Calendar for this person."),
            TodoSend.Invalid => Error.Invalid("todo.invalid", "To-Do did not accept the task."),
            TodoSend.Taken => Error.Conflict("todo.taken", "This task was already sent."),
            TodoSend.Refused => new Error(ErrorKind.BadGateway, "todo.refused", "To-Do refused the connection."),
            _ => new Error(ErrorKind.Unavailable, "todo.unreachable", "To-Do cannot be reached."),
        };
    }
}

/// <summary>Whether the person's sheet may offer "As a task to To-Do": a connection with the scope <c>plan</c> exists and the caller signs in through the hub. Reads the caller's own row only (DATA-03).</summary>
[NoTool("the page of the entry sheet decides which buttons it shows")]
public sealed class CanSendTask(TodoLink link) : Service<None, bool>
{
    public override ServiceInfo Info => new(Op.Read, "entries.write");

    protected override async ValueTask<Result<bool>> Run(Call<None> c)
    {
        var sub = (await c.Sql.QueryAsync("select hub_sub from users where id = $1", r => r.IsDBNull(0) ? null : r.GetString(0), c.Ct, c.UserId)).FirstOrDefault();
        return !string.IsNullOrEmpty(sub) && await link.FindAsync(c.Ct) is not null;
    }
}

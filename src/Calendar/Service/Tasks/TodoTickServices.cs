using Base.Core;
using Base.Service;
using Calendar.TodoLine;

namespace Calendar.Services;

/// <summary>The tick of a To-Do chip in the all-day row: <c>Done</c> true ticks the item off in To-Do, false takes that back.</summary>
public sealed record TodoTickInput(Guid Id, string Occurrence, bool Done);

/// <summary>The person's tick of a To-Do item (<see cref="TodoTicks"/>). An item that is not theirs is not found. Execute: the call to To-Do stands outside any transaction.</summary>
[NoTool("the tick of the page; the AI ticks a block with set_block_state")]
public sealed class TickTodo(TodoTicks ticks) : Service<TodoTickInput, None>
{
    public override ServiceInfo Info => new(Op.Execute, "entries.write");

    protected override Error? Validate(TodoTickInput input)
    {
        var v = new Validator();
        if (TodoRules.Occurrence(input.Occurrence) is null) v.Fail("occurrence", Validator.NotValid);
        return v.Error;
    }

    protected override async ValueTask<Result<None>> Run(Call<TodoTickInput> c)
    {
        var (id, occurrence, done) = c.In;
        if (!await ticks.KnownAsync(c.UserId, id, occurrence, c.Ct)) return Error.NotFound();
        if ((done ? await ticks.DoneAsync(c.UserId, id, occurrence, c.Ct) : await ticks.UndoneAsync(c.UserId, id, occurrence, c.Ct)) is { } error) return error;
        if (!done) await ticks.ReopenAsync(c.UserId, id, occurrence, c.Ct);
        c.Wrote();
        return new None();
    }
}

/// <summary><c>Block</c>: the entry is the block of a To-Do item of the person; <c>Href</c>: where it opens in To-Do (null without a connection).</summary>
public sealed record TodoHref(bool Block, string? Href);

[NoTool("page state")]
public sealed class ReadBlockTodo : Service<Guid, TodoHref>
{
    public override ServiceInfo Info => new(Op.Read, "entries.read");

    protected override async ValueTask<Result<TodoHref>> Run(Call<Guid> c)
    {
        var rows = await c.Sql.QueryAsync("select k.origin, e.todo_item_id from entry e left join todo_cursor k on k.only_row where e.user_id = $1 and e.id = $2 and e.todo_item_id is not null",
            r => r.IsDBNull(0) ? null : TodoRules.Href(r.GetString(0), r.GetGuid(1)), c.Ct, c.UserId, c.In);
        return new TodoHref(rows.Count > 0, rows.FirstOrDefault());
    }
}

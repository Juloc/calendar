using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Entries;
using Calendar.Services;

namespace Calendar.Pages;

// The pages of the Day that only take a post (a get answers 405): they have no page of their own, the answer is the page the person came from (SEC-04: the origin and the form token are checked before any of this runs).

/// <summary>"Plan now": makes the plan and goes back with the toast "The plan: 9 new, 2 moved. Undo" (the undo is one tap, a post to <see cref="UndoRunPage"/>). A second press within five seconds is told to wait.</summary>
[Page("/plan/now", "plans.write", PostOnly = true, MaxBody = 4096)]
public sealed class PlanNowPage(PlanNow plan) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var next = RequestChecks.LocalOrNull(form.Get("next")) ?? "/";
        var result = await c.Run(plan, new None());
        if (!result.Ok) return result.Error!.Kind == ErrorKind.TooMany ? PageResult.Redirect(next, "day.hint.wait") : PageResult.From(result.Error);
        var run = result.Value;
        if (run.RunId is not { } id) return PageResult.Redirect(next, "day.hint.same");
        return PageResult.Redirect(next, "day.hint.planned", [("made", run.Created), ("moved", run.Moved)], new HintAction("/plan/runs/" + id.ToString("D") + "/undo", "common.undo", Post: true));
    }
}

/// <summary>Takes a run of the planner back (what the toast of "Plan now" offers). Goes to the start page: the run does not say which day the person was on.</summary>
[Page("/plan/runs/{id:guid}/undo", "plans.write", PostOnly = true, MaxBody = 4096)]
public sealed class UndoRunPage(UndoRun undo) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(undo, c.RouteGuid("id") ?? Guid.Empty);
        var next = RequestChecks.LocalOrNull(form.Get("next")) ?? RequestChecks.LocalOrNull(c.Query("next")) ?? "/";      // the Changes page and the page of a run say where the person was
        return result.Ok ? PageResult.Redirect(next, DateWords.Form("day.hint.undone", result.Value.Undone), [("n", result.Value.Undone)]) : PageResult.From(result.Error!);
    }
}

/// <summary>A tick To-Do did not take is said on the page the person came from (the tick stays as it was); anything else is the error it is.</summary>
internal static class TodoSaidResult
{
    public static PageResult TodoSaid(Error error, string next) => error.Code.StartsWith("todo.", StringComparison.Ordinal) ? PageResult.Redirect(next, "err." + error.Code) : PageResult.From(error);
}

/// <summary>Ticks a To-Do chip of the all-day row, or takes it back (<c>id</c>, <c>occurrence</c>, <c>done</c>).</summary>
[Page("/todo/tick", "entries.write", PostOnly = true, MaxBody = 4096)]
public sealed class TodoTickPage(TickTodo tick) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var next = RequestChecks.LocalOrNull(form.Get("next")) ?? "/";
        if (!Guid.TryParse(form.Get("id"), out var id)) return PageResult.Fail(Error.NotFound());
        var result = await c.Run(tick, new TodoTickInput(id, form.Get("occurrence"), TickButton.Wanted(form)));
        return result.Ok ? PageResult.Redirect(next) : TodoSaidResult.TodoSaid(result.Error!, next);
    }
}

/// <summary>Ticks a block of a routine or task off, skips it, or opens it again (<c>state</c> is <c>done</c>, <c>skipped</c> or <c>planned</c>); goes back to the page it came from (<c>next</c>).</summary>
[Page("/entries/{id:guid}/state", "entries.write", PostOnly = true, MaxBody = 4096)]
public sealed class BlockStatePage(SetBlockState set) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var id = c.RouteGuid("id") ?? Guid.Empty;
        var state = form.Get("state") is { Length: > 0 } given ? given : c.Query("state") ?? "";          // the toast's Undo is a post with the state in the address
        var result = await c.Run(set, new BlockStateInput(id, state));
        var next = RequestChecks.LocalOrNull(form.Get("next")) ?? RequestChecks.LocalOrNull(c.Query("next")) ?? "/";
        if (!result.Ok) return TodoSaidResult.TodoSaid(result.Error!, next);
        // Done and Skip stand at once with Undo (pattern sheet P4): Undo plans the block again; "Open again" is the way back itself, it has no Undo
        HintAction? undo = state is "done" or "skipped" ? new("/entries/" + id.ToString("D") + "/state?state=planned&next=" + Uri.EscapeDataString(next), "common.undo", Post: true) : null;
        return PageResult.Redirect(next, "block.said." + state, null, undo);          // the state was checked by the service: done, skipped or planned
    }
}

/// <summary>The person has read a notice of an edit that Google replaced: it is not shown again.</summary>
[Page("/notices/{id:guid}/seen", "entries.write", PostOnly = true, MaxBody = 4096)]
public sealed class NoticeSeenPage(WriteNoticeSeen seen) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(seen, c.RouteGuid("id") ?? Guid.Empty);
        return result.Ok || result.Error!.Kind == ErrorKind.NotFound ? PageResult.Redirect(RequestChecks.LocalOrNull(form.Get("next")) ?? "/", "notice.seen_ok") : PageResult.From(result.Error!);
    }
}

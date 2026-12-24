using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The taps of the routine page and their Undo (<c>do</c>): tick a day, take the suggested place, resume, and the Undo of each of these and of a change, pause, delete or new routine made in a window. A tap posts its fields, the Undo of
/// a toast posts with them in the address. The answer is the page again (<c>next</c>), of which only the parts that changed are swapped in (decision 731).
/// </summary>
[Page("/plan/act", "plans.write", PostOnly = true, MaxBody = 4096)]
public sealed class RoutineActPage(TickRoutineDay tick, UndoTickRoutineDay untick, PlaceRoutine place, UndoPlaceRoutine unplace, ResumeRoutine resume, UndoResumeRoutine unresume, UndoPauseRoutine unpause,
    UndoUpdateRoutine unchange, UndoDeleteRoutine undelete, ReadRoutines read, DeleteRoutine delete) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        string Get(string name) => form.Get(name) is { Length: > 0 } given ? given : c.Query(name) ?? "";
        var next = RequestChecks.LocalOrNull(Get("next")) ?? "/plan";
        Guid.TryParse(Get("id"), out var id);
        int.TryParse(Get("mark"), NumberStyles.None, CultureInfo.InvariantCulture, out var mark);
        var change = new RoutineChange(id, mark);
        switch (Get("do"))
        {
            case "tick":
            {
                var done = await c.Run(tick, new TickRoutineInput(id, Get("day")));
                if (!done.Ok) return TodoSaidResult.TodoSaid(done.Error!, next);
                var t = done.Value;
                return PageResult.Redirect(next, t.State == "done" ? "routine.ticked" : "routine.unticked", null,
                    new HintAction("/plan/act?do=undo-tick&id=" + t.EntryId.ToString("D") + "&state=" + t.State + "&was=" + t.Was + "&next=" + Uri.EscapeDataString(next), "common.undo", Post: true));
            }
            case "undo-tick":
            {
                var back = await c.Run(untick, new UndoTickInput(id, Get("state"), Get("was")));
                return back.Ok ? Undone(next) : Refused(back.Error!, next);
            }
            case "take":
            {
                var placed = await c.Run(place, new PlaceRoutineInput(id, Get("start"), Get("for")));
                if (!placed.Ok) return Refused(placed.Error!, next);
                return PageResult.Redirect(next, "routine.taken", null,
                    new HintAction("/plan/act?do=undo-take&id=" + placed.Value.EntryId.ToString("D") + "&next=" + Uri.EscapeDataString(next), "common.undo", Post: true));
            }
            case "undo-take":
            {
                var back = await c.Run(unplace, id);
                return back.Ok ? Undone(next) : Refused(back.Error!, next);
            }
            case "resume":
            {
                var running = await c.Run(resume, id);
                return running.Ok ? PageResult.Redirect(next, "routine.was_resumed", null, RoutineLinks.Undo("resume", id, running.Value, next)) : Refused(running.Error!, next);
            }
            case "undo-resume": return Said(await c.Run(unresume, change), next);
            case "undo-pause": return Said(await c.Run(unpause, change), next);
            case "undo-change":
            {
                var back = await c.Run(unchange, change);
                return back.Ok ? Undone(next) : Refused(back.Error!, next);
            }
            case "undo-delete": return Said(await c.Run(undelete, change), next);
            case "undo-add":
            {
                // the new routine goes again only while it is as it was added
                var all = await c.Run(read, new None());
                if (!all.Ok) return PageResult.From(all.Error!);
                if (all.Value.FirstOrDefault(r => r.Routine.Id == id) is not { } now) return Refused(Error.NotFound(), next);
                if (now.Routine.Revision != mark) return PageResult.Redirect(next, "err.routine.changed_since");
                return Said(await c.Run(delete, id), next);
            }
            default: return PageResult.Fail(Error.NotFound());
        }
    }

    private static PageResult Undone(string next) => PageResult.Redirect(next, "routine.undone");

    private static PageResult Said(Result<None> result, string next) => result.Ok ? Undone(next) : Refused(result.Error!, next);

    // what the person can do nothing about but look again stands as a line on the page they are on (the row is as it is); anything else is the error it is
    private static PageResult Refused(Error error, string next) =>
        error.Code is "routine.changed_since" or "routine.slot_taken" or "calendar.already_undone" or "calendar.changed_since" ? PageResult.Redirect(next, "err." + error.Code) : PageResult.From(error);
}

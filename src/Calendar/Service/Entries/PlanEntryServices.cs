using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Plans;

namespace Calendar.Services;

// The three tools of the AI's own calendar (ARCHITECTURE.md 3.7) and their undos. Each reaches only entries of the calendar the person gave the AI: an id of any other calendar, of no calendar or of another person is not found.
// The checks and the writes are those of add_entry and move_entry (EntryRules, EntryWrites). The other write tools refuse an entry of the AI's calendar at the tool door (AiCalendar.RefusalAsync).

/// <summary>The AI's calendar as the write tools see it.</summary>
internal static class AiCalendar
{
    public static readonly Error Missing = Error.Conflict("calendar.no_ai_calendar", "You have no calendar of your own yet. Ask the person to make it in this app: Settings, Calendars, \"Calendar for the AI\".");
    public static readonly Error UseMove = Error.Conflict("calendar.use_move_plan_entry", "This entry is in the calendar for the AI. Change it with move_plan_entry.");
    public static readonly Error UseDelete = Error.Conflict("calendar.use_delete_plan_entry", "This entry is in the calendar for the AI. Delete it with delete_plan_entry.");
    public static readonly Error UseUndoDelete = Error.Conflict("calendar.use_undo_delete_plan_entry", "This entry is in the calendar for the AI. Bring it back with undo_delete_plan_entry.");

    /// <summary>The person's entry of this id when it lives in the AI's calendar (deleted ones included), else null.</summary>
    public static async ValueTask<EntryRow?> EntryAsync(SqlTx tx, Guid userId, Guid id, CancellationToken ct) =>
        (await tx.QueryAsync($"select {EntryStore.Cols} from entry e join google_calendar g on g.id = e.calendar_id and g.user_id = e.user_id and g.is_ai where e.user_id = $1 and e.id = $2", EntryStore.Read, ct, userId, id)).FirstOrDefault();

    /// <summary>For the other write tools: a caller that did not come in a browser is sent to the AI calendar's own tool; null lets the call go on (the person on the pages edits these like any entry).</summary>
    public static async ValueTask<Error?> RefusalAsync<T>(Call<T> c, Guid id, Error use) =>
        c.Caller.SeesAsAi() && await EntryAsync(c.Tx, c.UserId, id, c.Ct) is not null ? use : null;
}

/// <summary>Adds an entry into the calendar the person gave the AI (origin "ai": made by the AI; pinned, so the planner never moves it). Its undo is <see cref="DeletePlanEntry"/>.</summary>
[Tool(Main = true)]
public sealed class AddPlanEntry(GoogleStore google, PlanSettingsStore settings, PlanStore plans) : Service<EntryInput, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Undo = typeof(DeletePlanEntry) };

    protected override Error? Validate(EntryInput input) => EntryRules.Check(input).V.Error;

    protected override async ValueTask<Result<EntryDto>> Run(Call<EntryInput> c)
    {
        var (_, entry) = EntryRules.Check(c.In);
        if (await google.AiCalendarAsync(c.UserId, c.Ct) is not { } calendar) return AiCalendar.Missing;
        var zone = (await settings.GetAsync(c.UserId, c.Ct)).Zone;
        var row = await EntryWrites.CreateHandAsync(c.Tx, c.UserId, calendar.Id, entry, zone, c.Ct, origin: "ai");
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        if (c.Recording) c.Changed("create", AiRecords.EntryEntity, row.Id.ToString("D"), null, AiRecords.Shown(row));
        return EntryDtos.Own(row);
    }
}

/// <summary>Changes or moves an entry of the AI's calendar, like <see cref="MoveEntry"/>. The values it replaces are kept on the entry, so <see cref="UndoMovePlanEntry"/> puts them back.</summary>
[Tool(Main = true)]
public sealed class MovePlanEntry(GoogleStore google, PlanStore plans) : Service<MoveEntryInput, EntryDto>
{
    /// <summary>How many moves of one entry can be taken back.</summary>
    public const int Kept = 20;

    public override ServiceInfo Info => new(Op.Write, "entries.write") { Undo = typeof(UndoMovePlanEntry) };

    protected override Error? Validate(MoveEntryInput input) => EntryRules.Check(input.Entry).V.Error;

    protected override async ValueTask<Result<EntryDto>> Run(Call<MoveEntryInput> c)
    {
        var (_, entry) = EntryRules.Check(c.In.Entry);
        if (await google.AiCalendarAsync(c.UserId, c.Ct) is null) return AiCalendar.Missing;
        var existing = await AiCalendar.EntryAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        var row = await EntryWrites.MoveAsync(c.Tx, c.UserId, existing, entry, c.In.KeepRepeat, c.Ct);
        if (row is null) return Error.NotFound();
        var history = await UndoHistory.ReadAsync(c.Tx, c.UserId, row.Id, c.Ct);
        history.Add(new JsonObject { ["before"] = UndoHistory.State(existing), ["after"] = UndoHistory.State(row) });
        while (history.Count > Kept) history.RemoveAt(0);
        await UndoHistory.WriteAsync(c.Tx, c.UserId, row.Id, history, c.Ct);
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        if (c.Recording) c.Changed("update", AiRecords.EntryEntity, row.Id.ToString("D"), AiRecords.Shown(existing), AiRecords.Shown(row));
        return EntryDtos.Own(row);
    }
}

/// <summary>Takes back the last move of an entry of the AI's calendar: every value as it was before. Only while the entry is still as the move left it (else somebody changed it since: <c>calendar.changed_since</c>, nothing is touched). No move left is not found.</summary>
[Tool]
public sealed class UndoMovePlanEntry(PlanStore plans) : Service<Guid, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override async ValueTask<Result<EntryDto>> Run(Call<Guid> c)
    {
        var existing = await AiCalendar.EntryAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        var history = await UndoHistory.ReadAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (history.Count == 0 || history[^1] is not JsonObject last) return Error.NotFound();
        if (!JsonNode.DeepEquals(JsonNode.Parse(UndoHistory.State(existing).ToJsonString()), last["after"])) return Error.Conflict("calendar.changed_since", "The entry was changed since that move, so nothing was undone.");
        var b = last["before"]!;
        await c.Tx.ExecAsync("""
            update entry set title = $3, starts_at = $4, ends_at = $5, all_day = $6, busy = $7, kind = $8, pinned = $9, location = $10, notes = $11, color = $12, recur = $13, remind_minutes = $14,
              google_color = $15, remind_default = $16, updated_at = now() where user_id = $1 and id = $2
            """, c.Ct, c.UserId, c.In, (string)b["title"]!, DateTimeOffset.Parse((string)b["start"]!, System.Globalization.CultureInfo.InvariantCulture), DateTimeOffset.Parse((string)b["end"]!, System.Globalization.CultureInfo.InvariantCulture),
            (bool)b["allDay"]!, (bool)b["busy"]!, (string)b["kind"]!, (bool)b["pinned"]!, (string?)b["location"], (string?)b["notes"], (string?)b["color"], (string?)b["recur"],
            b["remindMinutes"] is { } r ? (short?)(int)r : null, (string?)b["googleColor"], (bool)b["remindDefault"]!);
        history.RemoveAt(history.Count - 1);
        await UndoHistory.WriteAsync(c.Tx, c.UserId, c.In, history, c.Ct);
        await EntryWrites.EnqueueAsync(c.Tx, c.In, c.UserId, "update", c.Ct);
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        var row = (await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In, c.Ct))!;
        if (c.Recording) c.Changed("update", AiRecords.EntryEntity, row.Id.ToString("D"), AiRecords.Shown(existing), AiRecords.Shown(row));
        return EntryDtos.Own(row);
    }
}

/// <summary>Deletes an entry of the AI's calendar (a whole series when it repeats). Only marked deleted, so <see cref="UndoDeletePlanEntry"/> brings back everything.</summary>
[Tool]
public sealed class DeletePlanEntry(GoogleStore google, PlanStore plans, TimeProvider clock) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Undo = typeof(UndoDeletePlanEntry) };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (await google.AiCalendarAsync(c.UserId, c.Ct) is null) return AiCalendar.Missing;
        var existing = await AiCalendar.EntryAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        if (!await EntryWrites.DeleteAsync(c.Tx, c.UserId, c.In, clock.GetUtcNow(), c.Ct)) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        if (c.Recording) c.Changed("delete", AiRecords.EntryEntity, existing.Id.ToString("D"), AiRecords.Shown(existing), null);
        return new None();
    }
}

/// <summary>Brings back a deleted entry of the AI's calendar, as it was (repeat, dates taken out, reminder: the row was only marked deleted; the bin keeps it 30 days).</summary>
[Tool]
public sealed class UndoDeletePlanEntry(PlanStore plans) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        var existing = await AiCalendar.EntryAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (existing is null || existing.DeletedAt is null) return Error.NotFound();
        var queued = (await c.Tx.QueryAsync("select op from outbox where user_id = $1 and entry_id = $2 for update", r => r.GetString(0), c.Ct, c.UserId, c.In)).FirstOrDefault();
        if (!await EntryWrites.RestoreAsync(c.Tx, c.UserId, c.In, c.Ct)) return Error.NotFound();
        // a delete that was still waiting may have swallowed a change that waited before it: the event is written once more, as the entry is now
        if (queued == "delete" && existing.GoogleEventId is not null) await EntryWrites.EnqueueAsync(c.Tx, c.In, c.UserId, "update", c.Ct);
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        if (c.Recording) c.Changed("create", AiRecords.EntryEntity, existing.Id.ToString("D"), null, AiRecords.Shown(existing));
        return new None();
    }
}

/// <summary>What the moves of an entry replaced (<c>entry.ai_undo</c>): a list of before and after, newest last.</summary>
internal static class UndoHistory
{
    /// <summary>Every value a move changes, and what goes to Google with it.</summary>
    public static JsonObject State(EntryRow e)
    {
        var state = AiRecords.Archived(e);
        state["googleColor"] = e.GoogleColor;
        state["remindDefault"] = e.RemindDefault;
        return state;
    }

    public static async ValueTask<JsonArray> ReadAsync(SqlTx tx, Guid userId, Guid id, CancellationToken ct) =>
        (await tx.QueryAsync("select ai_undo::text from entry where user_id = $1 and id = $2 for update", r => r.IsDBNull(0) ? null : r.GetString(0), ct, userId, id)).FirstOrDefault() is { } json ? JsonNode.Parse(json)!.AsArray() : [];

    public static async ValueTask WriteAsync(SqlTx tx, Guid userId, Guid id, JsonArray history, CancellationToken ct) =>
        await tx.ExecAsync("update entry set ai_undo = $3::jsonb where user_id = $1 and id = $2", ct, userId, id, history.ToJsonString());
}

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

    /// <summary>
    /// For the other write tools: a caller that did not come in a browser is sent to the AI calendar's own tool, and an entry of a calendar the person did not open to the AI ("everything") is not there for it. Null lets the call go on (the person
    /// on the pages edits every entry of theirs).
    /// </summary>
    public static async ValueTask<Error?> RefusalAsync<T>(Call<T> c, Guid id, Error use)
    {
        if (!c.Caller.SeesAsAi()) return null;
        var found = await c.Tx.QueryAsync($"select coalesce(g.is_ai, false), {EntryStore.AiOpen}, coalesce(g.is_extra and not g.ai_edit, false), e.g_guests from entry e left join google_calendar g on g.id = e.calendar_id where e.user_id = $1 and e.id = $2",
            r => (Ai: r.GetBoolean(0), Open: r.GetBoolean(1), Closed: r.GetBoolean(2), Guests: r.GetInt32(3)), c.Ct, c.UserId, id);
        if (found.Count == 0) return null;
        if (!found[0].Open && !found[0].Ai) return Error.NotFound();
        // never an entry with guests (rule E); a calendar the person made takes the AI's writing only with their switch
        if (found[0].Guests > 0) return WriteGate.HasGuests;
        return found[0].Ai ? use : found[0].Closed ? WriteGate.NotFreed : null;
    }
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
        var row = await EntryWrites.CreateHandAsync(c.Tx, Writers.By(c), calendar.Id, entry, zone, c.Ct, origin: "ai");
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        if (c.Recording) c.Changed("create", AiRecords.EntryEntity, row.Id.ToString("D"), null, AiRecords.Shown(row));
        return EntryDtos.Own(row);
    }
}

/// <summary>Changes or moves an entry of the AI's calendar, like <see cref="MoveEntry"/>. The journal keeps what it replaced, so <see cref="UndoMovePlanEntry"/> puts it back.</summary>
[Tool(Main = true)]
public sealed class MovePlanEntry(GoogleStore google, PlanStore plans) : Service<MoveEntryInput, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Undo = typeof(UndoMovePlanEntry) };

    protected override Error? Validate(MoveEntryInput input) => EntryRules.Check(input.Entry).V.Error;

    protected override async ValueTask<Result<EntryDto>> Run(Call<MoveEntryInput> c)
    {
        var (_, entry) = EntryRules.Check(c.In.Entry);
        if (await google.AiCalendarAsync(c.UserId, c.Ct) is null) return AiCalendar.Missing;
        var existing = await AiCalendar.EntryAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        if (existing.Guests > 0) return WriteGate.HasGuests;
        if (existing.GFixed is { } why) return WriteGate.Fixed(why);
        var row = await EntryWrites.MoveAsync(c.Tx, Writers.By(c), existing, entry, c.In.KeepRepeat, c.Ct);
        if (row is null) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        if (c.Recording) c.Changed("update", AiRecords.EntryEntity, row.Id.ToString("D"), AiRecords.Shown(existing), AiRecords.Shown(row));
        return EntryDtos.Own(row);
    }
}

/// <summary>Takes back the AI's last move of an entry of its calendar: every value as it was before. Only while the entry is still as the move left it (else somebody changed it since: <c>calendar.changed_since</c>, nothing is touched). No move left is not found.</summary>
[Tool]
public sealed class UndoMovePlanEntry(PlanStore plans, TimeProvider clock) : Service<Guid, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override async ValueTask<Result<EntryDto>> Run(Call<Guid> c)
    {
        var existing = await AiCalendar.EntryAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        var moves = await c.Tx.QueryAsync("""
            select id, before_json::text, after_json::text from entry_change where user_id = $1 and entry_id = $2 and who = 'ai' and action = 'change' and undoes is null and undone_at is null order by id desc limit 1
            """, r => (Id: r.GetInt64(0), Before: r.GetString(1), After: r.GetString(2)), c.Ct, c.UserId, c.In);
        if (moves.Count == 0) return Error.NotFound();
        if (!EntryJournal.Same(EntryJournal.Snapshot(existing), JsonNode.Parse(moves[0].After)!.AsObject())) return Error.Conflict("calendar.changed_since", "The entry was changed since that move, so nothing was undone.");
        var row = await EntryWrites.PutAsync(c.Tx, Writers.By(c), c.In, JsonNode.Parse(moves[0].Before)!.AsObject(), clock.GetUtcNow(), c.Ct, undoes: moves[0].Id);
        if (row is null) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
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
        if (existing.Guests > 0) return WriteGate.HasGuests;
        if (existing.GFixed is { } why) return WriteGate.Fixed(why);
        if (!await EntryWrites.DeleteAsync(c.Tx, Writers.By(c), c.In, clock.GetUtcNow(), c.Ct)) return Error.NotFound();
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
        if (!await EntryWrites.RestoreAsync(c.Tx, Writers.By(c), c.In, c.Ct)) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        if (c.Recording) c.Changed("create", AiRecords.EntryEntity, existing.Id.ToString("D"), null, AiRecords.Shown(existing));
        return new None();
    }
}

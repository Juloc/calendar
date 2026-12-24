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
    /// For the other write tools: a caller that did not come in a browser is sent to the AI calendar's own tool, an entry of a calendar the person did not open to the AI ("everything") is not there for it, one with guests is the person's,
    /// and any other calendar takes the AI's writing only once the person freed it (<see cref="AiFreed"/>). Null lets the call go on (the person on the pages edits every entry of theirs).
    /// </summary>
    public static async ValueTask<Error?> RefusalAsync<T>(Call<T> c, Guid id, Error? use)
    {
        if (!c.Caller.SeesAsAi()) return null;
        var found = await c.Tx.QueryAsync($"select coalesce(g.is_ai, false), {EntryStore.AiOpen}, e.readonly and not {EntryStore.EditableSql}, e.g_guests, e.calendar_id from entry e left join google_calendar g on g.id = e.calendar_id where e.user_id = $1 and e.id = $2",
            r => (Ai: r.GetBoolean(0), Open: r.GetBoolean(1), ReadOnly: r.GetBoolean(2), Guests: r.GetInt32(3), Calendar: r.IsDBNull(4) ? (Guid?)null : r.GetGuid(4)), c.Ct, c.UserId, id);
        if (found.Count == 0) return null;
        var it = found[0];
        if (!it.Open && !it.Ai) return Error.NotFound();
        // never an entry with guests (rule E)
        if (it.Guests > 0) return WriteGate.HasGuests;
        if (it.Ai) return use;
        // what is only read is refused as that by the write itself: there is no switch for it
        return it.ReadOnly ? null : await AiFreed.RefusalAsync(c, it.Calendar);
    }
}

/// <summary>
/// The person's switch "the AI may change entries here", for every write of the AI: a calendar takes it only when freed (THE own one "Plan" too; the AI's own is free by its making). What has no calendar (routines, the plan's settings,
/// birthdays, feeds) counts as "Plan". The refusal names the calendar and where the person frees it.
/// </summary>
internal static class AiFreed
{
    public const string Code = "calendar.not_free";

    private static Error Refuse(AiTarget? to)
    {
        if (to is null) return Error.Conflict(Code, "Nothing was changed: the calendar \"Plan\" is not there, so it is not freed for the AI. The person connects Google and frees it in this app: /settings/google.");
        var name = to.IsPlan ? "\"Plan\"" : to.Seen ? "\"" + to.Summary + "\"" : "This calendar";          // a name the AI may not see stays unsaid
        return Error.Conflict(Code, $"Nothing was changed: {name} is not freed for the AI. The person frees it in this app at /settings/calendars/{to.Id:D} (\"The AI may see\": everything, then \"The AI may change entries here\").");
    }

    private static Error? Of(AiTarget? to) => to is { Freed: true } ? null : Refuse(to);

    /// <summary>For a write service (null calendar: "Plan"). Null when the caller is the person, or the calendar is freed.</summary>
    public static async ValueTask<Error?> RefusalAsync<T>(Call<T> c, Guid? calendar) =>
        c.Caller.SeesAsAi() ? Of((await c.Tx.QueryAsync(GoogleStore.AiTargetSql, GoogleStore.ReadAiTarget, c.Ct, c.UserId, calendar)).FirstOrDefault()) : null;

    /// <summary>The same for an execute service, which has no transaction of its own.</summary>
    public static async ValueTask<Error?> RefusalAsync<T>(Call<T> c, GoogleStore store, Guid? calendar = null) =>
        c.Caller.SeesAsAi() ? Of(await store.AiTargetAsync(c.UserId, calendar, c.Ct)) : null;
}

/// <summary>"Undo without asking": only what the AI did itself and nobody changed since. Everything else is refused, with the way that asks.</summary>
internal static class AiOwn
{
    /// <summary>Whether the AI made this entry anew. A date that came out of a series is the series', not made.</summary>
    public static async ValueTask<bool> MadeAsync(SqlTx tx, Guid userId, Guid entryId, CancellationToken ct) =>
        (await tx.QueryAsync("select 1 from entry_change where user_id = $1 and entry_id = $2 and action = 'create' and who = 'ai' and undone_at is null and undoes is null and coalesce(google->>'kind', '') <> 'from-series'",
            r => r.GetInt32(0), ct, userId, entryId)).Count > 0;

    public static async ValueTask<Error?> RefusalAsync(SqlTx tx, Guid userId, EntryRow now, string action, string instead, CancellationToken ct)
    {
        var last = (await tx.QueryAsync("select who, after_json::text, coalesce(google->>'kind', '') from entry_change where user_id = $1 and entry_id = $2 and action = $3 and undone_at is null and undoes is null order by id desc limit 1",
            r => (Who: r.GetString(0), After: r.TextOrNull(1), Kind: r.GetString(2)), ct, userId, now.Id, action)).FirstOrDefault();
        if (last.Who != Author.Ai || last.After is null || last.Kind == "from-series") return Error.Conflict("calendar.not_your_change", "This was not made by you, so nothing was undone. " + instead);
        var after = JsonNode.Parse(last.After)!.AsObject();
        return EntryJournal.Same(EntryJournal.Snapshot(now), after) && await EntryJournal.SameCalendarAsync(tx, userId, now.CalendarId, after, ct) ? null
            : Error.Conflict("calendar.changed_since", "It was changed since, so nothing was undone. " + instead);
    }
}

/// <summary>Adds an entry into the calendar the person gave the AI (origin "ai": made by the AI; pinned, so the planner never moves it). Its undo is <see cref="DeletePlanEntry"/>.</summary>
[Tool(Main = true)]
public sealed class AddPlanEntry(GoogleStore google, PlanSettingsStore settings, PlanStore plans) : Service<EntryInput, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Undo = typeof(UndoAddEntry), GoesOut = false, ForeignText = true };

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
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Undo = typeof(UndoMovePlanEntry), GoesOut = false, ForeignText = true };

    protected override Error? Validate(MoveEntryInput input) => EntryRules.Check(input.Entry).V.Error;

    protected override async ValueTask<Result<EntryDto>> Run(Call<MoveEntryInput> c)
    {
        var (_, entry) = EntryRules.Check(c.In.Entry);
        if (await google.AiCalendarAsync(c.UserId, c.Ct) is null) return AiCalendar.Missing;
        var existing = await AiCalendar.EntryAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        if (existing.Guests > 0) return WriteGate.HasGuests;
        if (existing.GFixed is { } why) return WriteGate.Fixed(why);
        entry = AiKeeps.LeftOut(c.In.Entry, entry, existing);
        if (!c.In.KeepRepeat && AiKeeps.Shortens(existing, entry, "delete_plan_entry") is { } shorter) return shorter;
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
    public override ServiceInfo Info => new(Op.Write, "entries.write") { GoesOut = false, ForeignText = true };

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

/// <summary>Deletes an entry of the AI's calendar (a whole series when it repeats). Like every delete it always asks; the person puts it back from "what my AI did" (<see cref="RestoreEntry"/>), and it is only marked deleted for 30 days.</summary>
[Tool]
public sealed class DeletePlanEntry(GoogleStore google, PlanStore plans, TimeProvider clock) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Danger = Danger.Dangerous, Restore = typeof(RestoreEntry), GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (await google.AiCalendarAsync(c.UserId, c.Ct) is null) return AiCalendar.Missing;
        var existing = await AiCalendar.EntryAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        if (existing.Guests > 0) return WriteGate.HasGuests;
        if (existing.GFixed is { } why) return WriteGate.Fixed(why);
        if (!await EntryWrites.DeleteAsync(c.Tx, Writers.By(c), c.In, clock.GetUtcNow(), c.Ct)) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Archive(AiRecords.EntryEntity, existing.Id.ToString("D"), AiRecords.Archived(existing));          // TOOL-06: the AI's delete is never final
        return new None();
    }
}

/// <summary>
/// Brings back a deleted entry of the AI's calendar, as it was (repeat, dates taken out, reminder: the row was only marked deleted; the bin keeps it 30 days). The AI brings back only what it deleted itself and nobody changed since.
/// </summary>
[Tool]
public sealed class UndoDeletePlanEntry(PlanStore plans) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        var existing = await AiCalendar.EntryAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (existing is null || existing.DeletedAt is null) return Error.NotFound();
        if (c.Caller.SeesAsAi() && await AiOwn.RefusalAsync(c.Tx, c.UserId, existing, EntryJournal.Delete, "The person brings it back on the Changes page of this app.", c.Ct) is { } not) return not;
        if (!await EntryWrites.RestoreAsync(c.Tx, Writers.By(c), c.In, c.Ct)) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        if (c.Recording) c.Changed("create", AiRecords.EntryEntity, existing.Id.ToString("D"), null, AiRecords.Shown(existing));
        return new None();
    }
}

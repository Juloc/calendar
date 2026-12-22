using Base.Core;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Plans;
using Calendar.Tasks;
using System.Text.Json.Nodes;

namespace Calendar.Services;

// The day and week views' data and the editing of the person's own entries (ARCHITECTURE.md 10), as services (work package 1 of docs/migration-1.0.md). Every statement names the owner (DATA-03); the person is c.UserId, never an input.
// The Google writer is not called here: a change queues a row in the outbox in the same transaction, and the sync worker (nudged after the commit, see Program.cs) sends it, as in 0.x.

/// <summary>The range of the day or week asked for (the moments as text, 2000 to 2100, at most 42 days) and whether the other people's shared busy times come along (<c>family</c>).</summary>
public sealed record EntryRange(string From, string To, string? Scope = null)
{
    /// <summary>The pages ask for To-Do's due items of these days along with the entries (one more statement in the same trip). Never part of the AI tool's input.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public Calendar.TodoLine.TodoSpan? Todo { get; init; }
}

/// <summary>What a day or week shows: the person's own entries, the busy times the family shares with them, and whether a list was cut at its limit.</summary>
public sealed record EntriesView(IReadOnlyList<EntryDto> Mine, IReadOnlyList<EntryDto> Family, bool Truncated)
{
    /// <summary>The person's own open items of To-Do with a due day in the range asked for (<see cref="EntryRange.Todo"/>); read only, never part of what the AI reads.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<Calendar.TodoLine.TodoDue> Todo { get; init; } = [];
}

/// <summary>
/// The person's entries of a range, and with <c>scope = "family"</c> what the others share (busy, a title only where the owner opened it: one query, the title chosen in the database). Marks the person's Google connection as in use, so the sync
/// looks more often while they look. stopgap: that mark is a write by the store's own connection (a read service cannot write); it goes with the Google package, which moves the keep-alive to the page.
/// </summary>
[Tool]
public sealed class ReadEntries(GoogleStore google) : Service<EntryRange, EntriesView>
{
    private static readonly TimeSpan ActiveFor = TimeSpan.FromMinutes(10);     // the same as the Google door's (Old/Google/GoogleApi.cs) until that package moves

    public override ServiceInfo Info => new(Op.Read, "entries.read");

    protected override Error? Validate(EntryRange input) => EntryRules.Range(input.From, input.To).V.Error;

    protected override async ValueTask<Result<EntriesView>> Run(Call<EntryRange> c)
    {
        var (_, from, to) = EntryRules.Range(c.In.From, c.In.To);
        await google.TouchActiveAsync(c.UserId, ActiveFor, c.Ct);
        var batch = c.Sql.Batch();
        var ai = c.Caller.SeesAsAi();
        var mine = batch.Add(ai ? EntryStore.MineAiSql : EntryStore.MineSql, EntryStore.ReadMine, c.UserId, from, to, EntryRules.MaxRows);
        var family = c.In.Scope == "family" ? batch.Add(ai ? EntryStore.FamilyAiSql : EntryStore.FamilySql, EntryStore.ReadFamily, c.UserId, from, to, EntryRules.MaxRows) : null;
        // To-Do's due items of the person (DATA-03: by their id), in the same trip
        var due = c.In.Todo is { } span ? batch.Add(Calendar.TodoLine.TodoStore.DueSql, Calendar.TodoLine.TodoStore.ReadDue, c.UserId, span.From, span.To) : null;
        var origin = due is null ? null : batch.Add(Calendar.TodoLine.TodoStore.OriginSql, r => r.GetString(0));
        await batch.RunAsync(c.Ct);
        var others = family is null ? [] : EntryStore.FamilyOccurrences(family.Items, from, to, EntryRules.MaxRows);
        IReadOnlyList<Calendar.TodoLine.TodoDue> todo = due is null || origin!.Items.Count == 0 ? [] : [.. due.Items.Select(d => new Calendar.TodoLine.TodoDue(d.Id, d.Title, d.Day, d.Time, Calendar.TodoLine.TodoRules.Href(origin.Items[0], d.Id)))];
        return new EntriesView(EntryStore.Occurrences(mine.Items, from, to, EntryRules.MaxRows), others, mine.Items.Count >= EntryRules.MaxRows || others.Count >= EntryRules.MaxRows) { Todo = todo };
    }
}

/// <summary>
/// One of the person's own entries by its id, as the day shows it (for the page of an entry). One of another person, one that is gone or one that does not exist is not found. Added with the Day page: a small read in the pattern of
/// <see cref="ReadEntries"/> (the same columns and the same filters, one more condition: the id).
/// </summary>
[Tool]
public sealed class ReadEntry : Service<Guid, EntryDto>
{
    public override ServiceInfo Info => new(Op.Read, "entries.read");

    protected override async ValueTask<Result<EntryDto>> Run(Call<Guid> c)
    {
        var rows = await c.Sql.QueryAsync(c.Caller.SeesAsAi() ? EntryStore.OneAiSql : EntryStore.OneSql, EntryStore.ReadMine, c.Ct, c.UserId, c.In);
        return rows.Count == 0 ? Error.NotFound() : rows[0];
    }
}

/// <summary>
/// Adds an entry the person made by hand, into their own calendar (it is pinned: the planner never moves it) and queues it for Google. Needs the connection to Google: the entry lives in the own calendar, so without one the answer is
/// <c>google.not_connected</c>. The plan is made again after the change.
/// </summary>
[Tool(Main = true)]
public sealed class AddEntry(GoogleStore google, PlanSettingsStore settings, PlanStore plans) : Service<EntryInput, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Undo = typeof(UndoAddEntry) };

    protected override Error? Validate(EntryInput input) => EntryRules.Check(input).V.Error;

    protected override async ValueTask<Result<EntryDto>> Run(Call<EntryInput> c)
    {
        var (_, entry) = EntryRules.Check(c.In);
        var own = await google.OwnCalendarAsync(c.UserId, c.Ct);
        if (own is null) return Error.Conflict("google.not_connected", "Connect Google first: entries live in your own calendar.");
        var zone = (await settings.GetAsync(c.UserId, c.Ct)).Zone;
        var row = await EntryWrites.CreateHandAsync(c.Tx, c.UserId, own.Id, entry, zone, c.Ct);
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        if (c.Recording) c.Changed("create", AiRecords.EntryEntity, row.Id.ToString("D"), null, AiRecords.Shown(row));          // TOOL-06; its undo is UndoAddEntry
        return EntryDtos.Own(row);
    }
}

/// <summary>An entry with its new values. Only the id, the title and the two moments are needed.</summary>
public sealed record MoveEntryInput(Guid Id, string Title, string Start, string End, bool? AllDay = null, bool? Busy = null, string? Kind = null,
    string? Location = null, string? Notes = null, string? Color = null, string? Recur = null, int? RemindMinutes = null)
{
    /// <summary>The rule the entry has stays as it is (the sheet could not show it: a rule of Google's own app); <c>Recur</c> is ignored then.</summary>
    public bool KeepRepeat { get; init; }

    public EntryInput Entry => new(Title, Start, End, AllDay, Busy, Kind, Location, Notes, Color, Recur, RemindMinutes);
}

/// <summary>One occurrence of a series: the series' id and the local date of the occurrence (2000 to 2100).</summary>
public sealed record OccurrenceRef(Guid Id, string Date)
{
    public DateOnly? Day => DateOnly.TryParseExact(Date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d) && d.Year is >= 2000 and <= 2100 ? d : null;
}

/// <summary>"This one only" of a series: its values become a single entry of their own, and the date is taken out of the series (an EXDATE at Google).</summary>
public sealed record MoveOccurrenceInput(OccurrenceRef At, EntryInput Entry);

/// <summary>
/// Changes or moves one of the person's own entries and pins it (the person has placed it). An entry of a calendar that is only read is <c>entry.read_only</c> (the app writes only into its own calendar); one of another person, one that is gone
/// or one that does not exist is not found. A block of a routine or task keeps its kind. The change is queued for Google; the plan is made again.
/// </summary>
[Tool(Main = true)]
public sealed class MoveEntry(PlanStore plans) : Service<MoveEntryInput, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override Error? Validate(MoveEntryInput input) => EntryRules.Check(input.Entry).V.Error;

    protected override async ValueTask<Result<EntryDto>> Run(Call<MoveEntryInput> c)
    {
        var (_, entry) = EntryRules.Check(c.In.Entry);
        if (await AiCalendar.RefusalAsync(c, c.In.Id, AiCalendar.UseMove) is { } refused) return refused;
        var existing = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        if (existing.Readonly) return Error.Conflict("entry.read_only", "This entry belongs to a calendar that is only read.");
        var row = await EntryWrites.MoveAsync(c.Tx, c.UserId, existing, entry, c.In.KeepRepeat, c.Ct);          // moving it pins it
        if (row is null) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        if (c.Recording) c.Changed("update", AiRecords.EntryEntity, row.Id.ToString("D"), AiRecords.Shown(existing), AiRecords.Shown(row));          // TOOL-06: before and after (no undo: the base's undo works from an id alone)
        return EntryDtos.Own(row);
    }
}

/// <summary>
/// Changes one occurrence of a series only: the date is taken out of the series and the values the person gave are made a single entry in the same calendar, in one transaction (both are queued for Google). The date must be an occurrence of
/// the series; a series of another person, a read only one or one that does not repeat is not found or a conflict, like <see cref="MoveEntry"/>.
/// </summary>
[Tool(Main = true)]
public sealed class MoveOccurrence(PlanStore plans) : Service<MoveOccurrenceInput, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override Error? Validate(MoveOccurrenceInput input)
    {
        var v = EntryRules.Check(input.Entry with { Recur = null }).V;
        if (input.At.Day is null) v.Fail("date", Validator.NotValid);
        if (!string.IsNullOrWhiteSpace(input.Entry.Recur)) v.Fail("recur", Validator.NotValid);          // one occurrence is one entry: it does not repeat
        return v.Error;
    }

    protected override async ValueTask<Result<EntryDto>> Run(Call<MoveOccurrenceInput> c)
    {
        var (_, entry) = EntryRules.Check(c.In.Entry);
        if (await AiCalendar.RefusalAsync(c, c.In.At.Id, AiCalendar.UseMove) is { } refused) return refused;
        var series = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In.At.Id, c.Ct);
        if (series is null || series.DeletedAt is not null || series.Recur is null) return Error.NotFound();
        if (series.Readonly || series.CalendarId is null) return Error.Conflict("entry.read_only", "This entry belongs to a calendar that is only read.");
        if (Recurrence.On(series.StartsAt, series.EndsAt, series.AllDay, series.Zone, series.Recur, series.Exdates ?? [], c.In.At.Day!.Value) is null) return Error.NotFound();
        if (!await EntryWrites.AddExdateAsync(c.Tx, c.UserId, series.Id, c.In.At.Day!.Value, c.Ct)) return Error.Conflict("entry.too_many_changes", "This series has too many changed days.");
        var row = await EntryWrites.CreateHandAsync(c.Tx, c.UserId, series.CalendarId.Value, entry with { Recur = null }, series.Zone, c.Ct);
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        return EntryDtos.Own(row);
    }
}

/// <summary>"This one only" of a delete: the date is taken out of the series (queued for Google as an EXDATE).</summary>
[Tool]
public sealed class DeleteOccurrence(PlanStore plans) : Service<OccurrenceRef, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Danger = Danger.Dangerous, Restore = typeof(RestoreOccurrence) };

    protected override Error? Validate(OccurrenceRef input) { var v = new Validator(); if (input.Day is null) v.Fail("date", Validator.NotValid); return v.Error; }

    protected override async ValueTask<Result<None>> Run(Call<OccurrenceRef> c)
    {
        if (await AiCalendar.RefusalAsync(c, c.In.Id, AiCalendar.UseDelete) is { } refused) return refused;
        var series = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        if (series is null || series.DeletedAt is not null || series.Recur is null) return Error.NotFound();
        if (series.Readonly || series.CalendarId is null) return Error.Conflict("entry.read_only", "This entry belongs to a calendar that is only read.");
        if (Recurrence.On(series.StartsAt, series.EndsAt, series.AllDay, series.Zone, series.Recur, series.Exdates ?? [], c.In.Day!.Value) is null) return Error.NotFound();
        if (!await EntryWrites.AddExdateAsync(c.Tx, c.UserId, series.Id, c.In.Day!.Value, c.Ct)) return Error.Conflict("entry.too_many_changes", "This series has too many changed days.");
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Archive(AiRecords.OccurrenceEntity, AiRecords.OccurrenceId(series.Id, c.In.Day!.Value), AiRecords.ArchivedOccurrence(series.Id, series.Title, c.In.Day!.Value));          // TOOL-06: the AI's delete is never final; RestoreOccurrence puts the date back
        return new None();
    }
}

/// <summary>
/// Puts back a date that the AI took out of a series (TOOL-06), for the person who asks: the date leaves the dates taken out again and the change is queued for Google like any edit. A series that is gone, a read only one or one of another person is not found
/// (nothing of it is told); a date that is back already is <c>entry.exists</c>.
/// </summary>
[NoTool("the base puts back what the AI deleted: the button on 'what my AI did'")]
public sealed class RestoreOccurrence(PlanStore plans) : Service<AiArchived, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override async ValueTask<Result<None>> Run(Call<AiArchived> c)
    {
        if (c.In.Entity != AiRecords.OccurrenceEntity || JsonNode.Parse(c.In.Json) is not JsonObject row || !Guid.TryParse((string?)row["seriesId"], out var id)
            || new OccurrenceRef(id, (string?)row["date"] ?? "").Day is not { } day) return Error.Conflict("entry.not_restorable", "This date cannot be put back.");
        var series = await EntryWrites.FirstAsync(c.Tx, c.UserId, id, c.Ct);
        if (series is null || series.DeletedAt is not null || series.Recur is null) return Error.NotFound();
        if (series.Readonly) return Error.Conflict("entry.read_only", "This entry belongs to a calendar that is only read.");
        if (!await EntryWrites.RemoveExdateAsync(c.Tx, c.UserId, id, day, c.Ct)) return Error.Conflict("entry.exists", "This date is back already.");
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        return new None();
    }
}

/// <summary>
/// Deletes one of the person's own entries (it is queued for deletion at Google; a block the planner made becomes "cancelled", so it is not laid again that day). Read only entries and those of others cannot be deleted. Dangerous: a tool of the AI
/// always asks first.
/// </summary>
[Tool]
public sealed class DeleteEntry(PlanStore plans, TimeProvider clock) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Danger = Danger.Dangerous, Restore = typeof(RestoreEntry) };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (await AiCalendar.RefusalAsync(c, c.In, AiCalendar.UseDelete) is { } refused) return refused;
        var existing = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        if (existing.Readonly) return Error.Conflict("entry.read_only", "This entry belongs to a calendar that is only read.");
        if (!await EntryWrites.DeleteAsync(c.Tx, c.UserId, c.In, clock.GetUtcNow(), c.Ct)) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Archive(AiRecords.EntryEntity, existing.Id.ToString("D"), AiRecords.Archived(existing));          // TOOL-06: the AI's delete is never final (false for a page); RestoreEntry puts it back
        return new None();
    }
}

/// <summary>The notices of edits Google replaced (both sides changed an entry, Google's version won, the values lost are kept in the notice): the ones the person has not seen yet.</summary>
[Tool]
public sealed class ReadNotices : Service<None, IReadOnlyList<NoticeRow>>
{
    public override ServiceInfo Info => new(Op.Read, "entries.read");

    protected override async ValueTask<Result<IReadOnlyList<NoticeRow>>> Run(Call<None> c) =>
        await c.Sql.QueryAsync(EntryStore.UnseenNoticesSql, EntryStore.ReadNotice, c.Ct, c.UserId);
}

/// <summary>The person has seen a notice: it is not shown again. Another person's notice, one seen already, or one that does not exist is not found.</summary>
[Tool]
public sealed class WriteNoticeSeen : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c) =>
        await c.Tx.ExecAsync("update sync_notice set seen_at = now() where user_id = $1 and id = $2 and seen_at is null", c.Ct, c.UserId, c.In) == 1 ? new None() : Error.NotFound();
}

/// <summary>A block of a routine or task: <c>done</c>, <c>skipped</c> or <c>planned</c> (open again).</summary>
public sealed record BlockStateInput(Guid Id, string State)
{
    public static readonly string[] States = ["done", "skipped", "planned"];
}

/// <summary>
/// Marks a block of a routine or task done, skipped or open again. The state and the minutes done of its task move in one step under the person's lock (<see cref="TaskBlocks.SetStateAsync"/>: marking done twice counts once). When time came
/// free (anything but done) the plan is made again. Only blocks of routines and tasks can be marked; nothing changes at Google (the state is the app's).
/// </summary>
[Tool(Main = true)]
public sealed class SetBlockState : Service<BlockStateInput, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override Error? Validate(BlockStateInput input)
    {
        var v = new Validator();
        v.OneOf("state", input.State, BlockStateInput.States);
        return v.Error;
    }

    protected override async ValueTask<Result<EntryDto>> Run(Call<BlockStateInput> c)
    {
        if (await AiCalendar.RefusalAsync(c, c.In.Id, AiCalendar.UseMove) is { } refused) return refused;
        var before = c.Recording ? await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In.Id, c.Ct) : null;
        if (!await TaskBlocks.SetStateAsync(c.Tx, c.UserId, c.In.Id, c.In.State, c.Ct)) return Error.NotFound();          // state and done minutes in one step
        if (c.In.State != "done") await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);                          // time came free (or was taken back): the plan is made again
        var row = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        if (row is null) return Error.NotFound();
        if (before is not null) c.Changed("update", AiRecords.EntryEntity, row.Id.ToString("D"), AiRecords.Shown(before), AiRecords.Shown(row));          // TOOL-06 (no undo: it would need the before state, the base's undo has an id only)
        return EntryDtos.Own(row);
    }
}

/// <summary>
/// The undo of <see cref="AddEntry"/> (TOOL-03): takes back the entry the AI made, by its id. Only an entry made by hand goes; one of another person, one that is gone or one that does not exist is not found. It is queued for deletion at Google like
/// any delete.
/// </summary>
[Tool]
public sealed class UndoAddEntry(PlanStore plans, TimeProvider clock) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (await AiCalendar.RefusalAsync(c, c.In, AiCalendar.UseDelete) is { } refused) return refused;
        var existing = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (existing is null || existing.DeletedAt is not null || existing.Origin != "hand") return Error.NotFound();
        if (existing.Readonly) return Error.Conflict("entry.read_only", "This entry belongs to a calendar that is only read.");
        if (!await EntryWrites.DeleteAsync(c.Tx, c.UserId, c.In, clock.GetUtcNow(), c.Ct)) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        return new None();
    }
}

/// <summary>
/// Puts back an entry the AI deleted (TOOL-06), for the person who asks: the archived row brings the entry back as it was (title, times, calendar, origin, kind, state, place, note, colour, repeat, dates taken out, reminder; an archive from before these were kept restores without them). An entry is only marked deleted for 30 days, so it is made alive again;
/// when it was purged meanwhile it is made again with the same id. At Google: a delete that was not sent yet is withdrawn, one that was sent is answered by a new event. An entry that is alive is <c>entry.exists</c>, a calendar that is not the person's own or is gone is not found
/// An entry of a calendar that is only read is never touched.
/// </summary>
[NoTool("the base puts back what the AI deleted: the button on 'what my AI did'")]
public sealed class RestoreEntry(PlanStore plans) : Service<AiArchived, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override async ValueTask<Result<None>> Run(Call<AiArchived> c)
    {
        if (c.In.Entity != AiRecords.EntryEntity || JsonNode.Parse(c.In.Json) is not JsonObject row || !Guid.TryParse(c.In.Id, out var id)) return Error.Conflict("entry.not_restorable", "This entry cannot be put back.");
        var existing = await EntryWrites.FirstAsync(c.Tx, c.UserId, id, c.Ct);
        if (existing is not null && existing.DeletedAt is null) return Error.Conflict("entry.exists", "This entry exists again.");
        if (existing is { Readonly: true }) return Error.Conflict("entry.read_only", "This entry belongs to a calendar that is only read.");
        var calendar = Guid.TryParse((string?)row["calendarId"], out var cal) ? cal : (Guid?)null;
        var title = (string)row["title"]!; var start = DateTimeOffset.Parse((string)row["start"]!); var end = DateTimeOffset.Parse((string)row["end"]!);
        var kind = (string)row["kind"]!; var state = (string)row["state"]!; var allDay = (bool)row["allDay"]!; var busy = (bool)row["busy"]!; var pinned = (bool)row["pinned"]!;
        // the extras of an archive made before they were kept are missing: null, no dates taken out (an old archive restores as it always did)
        var location = (string?)row["location"]; var notes = (string?)row["notes"]; var color = (string?)row["color"]; var recur = (string?)row["recur"];
        var remind = row["remindMinutes"] is { } rm ? (short?)(int)rm : null;
        var exdates = row["exdates"] is JsonArray ex ? ex.Select(d => DateOnly.ParseExact((string)d!, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)).Distinct().Order().ToArray() : [];
        if (existing is null)
        {
            if (calendar is not null && (await c.Tx.QueryAsync("select id from google_calendar where id = $1 and user_id = $2 and is_own", r => r.GetGuid(0), c.Ct, calendar, c.UserId)).Count == 0)
                return Error.NotFound();          // a calendar that is not the person's own (or gone): nothing to put it back into, and a stranger learns nothing
            await c.Tx.ExecAsync("insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, pinned, state, location, notes, color, recur, exdates, remind_minutes) values ($1, $2, $3, $4, $5, $6, $7, $8, $9, $10, $11, $12, $13, $14, $15, $16, $17, $18, $19)", c.Ct,
                id, c.UserId, calendar, (string)row["origin"]!, kind, title, start, end, allDay, (string)row["zone"]!, busy, pinned, state, location, notes, color, recur, exdates, remind);
            if (calendar is not null) await EntryWrites.EnqueueAsync(c.Tx, id, c.UserId, "insert", c.Ct);
        }
        else
        {
            await c.Tx.ExecAsync("update entry set deleted_at = null, state = $3, title = $4, starts_at = $5, ends_at = $6, all_day = $7, busy = $8, kind = $9, pinned = $10, location = $11, notes = $12, color = $13, recur = $14, exdates = $15, remind_minutes = $16, updated_at = now() where user_id = $1 and id = $2", c.Ct,
                c.UserId, id, state, title, start, end, allDay, busy, kind, pinned, location, notes, color, recur, exdates, remind);
            if (existing.CalendarId is not null)
            {
                var pending = (await c.Tx.QueryAsync("select op from outbox where user_id = $1 and entry_id = $2 for update", r => r.GetString(0), c.Ct, c.UserId, id)).FirstOrDefault();
                if (pending == "delete") await c.Tx.ExecAsync("delete from outbox where user_id = $1 and entry_id = $2", c.Ct, c.UserId, id);          // not sent yet: the event is still there, unchanged
                else
                {
                    await c.Tx.ExecAsync("update entry set google_event_id = null, google_etag = null where user_id = $1 and id = $2", c.Ct, c.UserId, id);          // sent already: the event is gone, a new one is made
                    await EntryWrites.EnqueueAsync(c.Tx, id, c.UserId, "insert", c.Ct);
                }
            }
        }
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        return new None();
    }
}

/// <summary>What the toast of a delete takes back: the entry (<c>Date</c> null) or one date of a series that "delete this one" took out.</summary>
public sealed record UndoDeleteInput(Guid Id, string? Date)
{
    public DateOnly? Day => Date is null ? null : new OccurrenceRef(Id, Date).Day;
}

/// <summary>
/// "Undo" in the toast after a delete from the sheet: clears <c>deleted_at</c> of the person's own entry (or puts the date of "delete this one" back into the series) and queues the write to Google again. Another person's entry, one that is not
/// deleted, or a read-only one is not found: nothing changes (DATA-03, the owner is in every statement).
/// </summary>
[Tool]
public sealed class UndoDelete(PlanStore plans) : Service<UndoDeleteInput, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override Error? Validate(UndoDeleteInput input) { var v = new Validator(); if (input.Date is not null && input.Day is null) v.Fail("date", Validator.NotValid); return v.Error; }

    protected override async ValueTask<Result<None>> Run(Call<UndoDeleteInput> c)
    {
        if (await AiCalendar.RefusalAsync(c, c.In.Id, AiCalendar.UseUndoDelete) is { } refused) return refused;
        var restored = c.In.Day is { } day
            ? await EntryWrites.RemoveExdateAsync(c.Tx, c.UserId, c.In.Id, day, c.Ct)
            : await EntryWrites.RestoreAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        if (!restored) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        return new None();
    }
}

/// <summary>What keeps failing to be written to Google for the person: how many entries, and whether the last error says the own calendar is gone at Google (NotFound).</summary>
public sealed record SendFailures(int Count, bool OwnCalendarMissing);

/// <summary>F37: the entries whose write to Google failed at least three times (nothing else told the person). Reads only the person's own outbox rows (DATA-03).</summary>
[NoTool("the warning on the Google card in the settings; not a step for the AI")]
public sealed class ReadSendFailures : Service<None, SendFailures>
{
    public override ServiceInfo Info => new(Op.Read, "entries.read");

    protected override async ValueTask<Result<SendFailures>> Run(Call<None> c)
    {
        var rows = await c.Sql.QueryAsync(EntryStore.FailingSql, r => (Count: (int)r.GetInt64(0), Error: r.IsDBNull(1) ? null : r.GetString(1)), c.Ct, c.UserId);
        var (count, error) = rows.Count == 0 ? (0, null) : rows[0];
        return new SendFailures(count, count > 0 && error == "NotFound");
    }
}

/// <summary>F37: whether one entry of the person keeps failing to be written to Google (the sheet then says so instead of "Waiting for Google").</summary>
[NoTool("the entry sheet's own warning; the AI reads entries through read_entries")]
public sealed class ReadEntryFailing : Service<Guid, bool>
{
    public override ServiceInfo Info => new(Op.Read, "entries.read");

    protected override async ValueTask<Result<bool>> Run(Call<Guid> c) =>
        (await c.Sql.QueryAsync(EntryStore.EntryFailingSql, r => r.GetBoolean(0), c.Ct, c.UserId, c.In)) is [true];
}

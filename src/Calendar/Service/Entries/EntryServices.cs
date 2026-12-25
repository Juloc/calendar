using Base.Core;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Plans;
using System.Text.Json.Nodes;

namespace Calendar.Services;

// The day and week views' data and the editing of the person's own entries (ARCHITECTURE.md 10), as services (work package 1 of docs/migration-1.0.md). Every statement names the owner (DATA-03); the person is c.UserId, never an input.
// The Google writer is not called here: a change queues a row in the outbox in the same transaction, and the sync worker (nudged after the commit, see Program.cs) sends it, as in 0.x.

/// <summary>The range of the day or week asked for (the moments as text, 2000 to 2100, at most 42 days) and whether the other people's shared busy times come along (<c>family</c>).</summary>
public sealed record EntryRange(string From, string To, string? Scope = null)
{
    /// <summary>The pages ask for To-Do's due items of these days along with the entries (one more statement in the same trip). Never part of the AI tool's input.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public Calendar.TodoLine.TodoSpan? Todo { get; init; }

    /// <summary>The calendar page asks for the days of its small month that hold something (two more statements in the same trip). Never part of the AI tool's input.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public DotSpan? Dots { get; init; }
}

/// <summary>What a day or week shows: the person's own entries, the busy times the family shares with them, and whether a list was cut at its limit.</summary>
public sealed record EntriesView(IReadOnlyList<EntryDto> Mine, IReadOnlyList<EntryDto> Family, bool Truncated)
{
    /// <summary>The person's own items of To-Do with a due day (open, or ticked here) in the range asked for (<see cref="EntryRange.Todo"/>); read only, never part of what the AI reads.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyList<Calendar.TodoLine.TodoDue> Todo { get; init; } = [];

    /// <summary>The days of <see cref="EntryRange.Dots"/> with something that is drawn, each with the colours of its entries.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public IReadOnlyDictionary<DateOnly, IReadOnlyList<int>> Dots { get; init; } = new Dictionary<DateOnly, IReadOnlyList<int>>();
}

/// <summary>
/// The person's entries of a range, and with <c>scope = "family"</c> what the others share (busy, a title only where the owner opened it: one query, the title chosen in the database). Marks the person's Google connection as in use, so the sync
/// looks more often while they look. stopgap: that mark is a write by the store's own connection (a read service cannot write); it goes with the Google package, which moves the keep-alive to the page.
/// </summary>
[Tool]
public sealed class ReadEntries(GoogleStore google) : Service<EntryRange, EntriesView>
{
    private static readonly TimeSpan ActiveFor = TimeSpan.FromMinutes(10);     // the same as the Google door's (Old/Google/GoogleApi.cs) until that package moves

    public override ServiceInfo Info => new(Op.Read, "entries.read") { ForeignText = true };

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
        var dots = c.In.Dots;
        var dotsMine = dots is null || ai ? null : batch.Add(ReadYearDays.MineSql, ReadYearDays.Row, c.UserId, dots.Start, dots.End, ReadYearDays.MaxRows);
        var dotsFamily = dotsMine is null || family is null ? null : batch.Add(ReadYearDays.FamilySql, ReadYearDays.Row, c.UserId, dots!.Start, dots.End, ReadYearDays.MaxRows);
        await batch.RunAsync(c.Ct);
        var others = family is null ? [] : EntryStore.FamilyOccurrences(family.Items, from, to, EntryRules.MaxRows);
        IReadOnlyList<Calendar.TodoLine.TodoDue> todo = due is null || origin!.Items.Count == 0 ? [] : [.. due.Items.Select(d => new Calendar.TodoLine.TodoDue(d.Id, d.Title, d.Day, d.Time, Calendar.TodoLine.TodoRules.Href(origin.Items[0], d.Id), d.Occurrence, d.Done))];
        return new EntriesView(EntryStore.Occurrences(mine.Items, from, to, EntryRules.MaxRows), others, mine.Items.Count >= EntryRules.MaxRows || others.Count >= EntryRules.MaxRows) { Todo = todo, Dots = dotsMine is null ? new Dictionary<DateOnly, IReadOnlyList<int>>() : ReadYearDays.Colours(EntryStore.Occurrences(dotsFamily is null ? dotsMine.Items : [.. dotsMine.Items, .. dotsFamily.Items], dots!.Start, dots.End, ReadYearDays.MaxRows), dots.First, dots.To.AddDays(-1), dots.Zone) };
    }
}

/// <summary>
/// One of the person's own entries by its id, as the day shows it (for the page of an entry). One of another person, one that is gone or one that does not exist is not found. Added with the Day page: a small read in the pattern of
/// <see cref="ReadEntries"/> (the same columns and the same filters, one more condition: the id).
/// </summary>
[Tool]
public sealed class ReadEntry : Service<Guid, EntryDto>
{
    public override ServiceInfo Info => new(Op.Read, "entries.read") { ForeignText = true };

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
public sealed class AddEntry(GoogleStore google, PlanSettingsStore settings, PlanStore plans) : Service<AddEntryInput, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Undo = typeof(UndoAddEntry), GoesOut = false, ForeignText = true };

    protected override Error? Validate(AddEntryInput input) => EntryRules.Check(input).V.Error;

    protected override async ValueTask<Result<EntryDto>> Run(Call<AddEntryInput> c)
    {
        var (_, entry) = EntryRules.Check(c.In);
        var own = await google.OwnCalendarAsync(c.UserId, c.Ct);
        if (own is null) return Error.Conflict("google.not_connected", "Connect Google first: entries live in your own calendar.");
        var ai = c.Caller.SeesAsAi();
        if ((c.In.Calendar ?? c.In.CalendarId) is { } wanted && wanted != own.Id)
        {
            if (await google.FindCalendarAsync(c.UserId, wanted, c.Ct) is not { } picked) return Error.NotFound();
            if (ai)
            {
                if (picked.IsAi) return Error.Conflict("calendar.use_add_plan_entry", "This is the calendar for the AI. Add into it with add_plan_entry.");
                if (await AiFreed.RefusalAsync(c, picked.Id) is { } closed) return closed;
                if (!picked.IsOwn && !picked.Editable) return WriteGate.NotFreed;          // freed once, but no longer the app's to write
            }
            else if (!picked.IsOwn && !picked.Editable)
                return picked.Owned && !picked.MayWrite ? Error.Conflict("google.reconnect_to_edit", "Connect Google again to edit your own calendars.") : WriteGate.ReadOnly;
            own = picked;
        }
        else if (await AiFreed.RefusalAsync(c, own.Id) is { } closed) return closed;
        var zone = (await settings.GetAsync(c.UserId, c.Ct)).Zone;
        var row = await EntryWrites.CreateHandAsync(c.Tx, Writers.By(c), own.Id, entry, zone, c.Ct);
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        if (c.Recording) c.Changed("create", AiRecords.EntryEntity, row.Id.ToString("D"), null, AiRecords.Shown(row));          // TOOL-06; its undo is UndoAddEntry
        return EntryDtos.Own(row);
    }
}

/// <summary>A new entry, with the calendar it goes into (none: the person's own one). <c>read_calendars</c> says in which of the others the AI may add (<c>aiMayEdit</c>).</summary>
public sealed record AddEntryInput(string Title, string Start, string End, bool? AllDay = null, bool? Busy = null, string? Kind = null,
    string? Location = null, string? Notes = null, string? Color = null, string? Recur = null, int? RemindMinutes = null, int[]? Reminders = null, Guid? Calendar = null)
    : EntryInput(Title, Start, End, AllDay, Busy, Kind, Location, Notes, Color, Recur, RemindMinutes, Reminders)
{
    /// <summary>The values of the entry sheet (and the calendar it chose).</summary>
    public static AddEntryInput From(EntryInput e) => new(e.Title, e.Start, e.End, e.AllDay, e.Busy, e.Kind, e.Location, e.Notes, e.Color, e.Recur, e.RemindMinutes, e.Reminders) { CalendarId = e.CalendarId };
}

/// <summary>An entry with its new values. Only the id, the title and the two moments are needed.</summary>
public sealed record MoveEntryInput(Guid Id, string Title, string Start, string End, bool? AllDay = null, bool? Busy = null, string? Kind = null,
    string? Location = null, string? Notes = null, string? Color = null, string? Recur = null, int? RemindMinutes = null, int[]? Reminders = null)
{
    /// <summary>The rule the entry has stays as it is (the sheet could not show it: a rule of Google's own app); <c>Recur</c> is ignored then.</summary>
    public bool KeepRepeat { get; init; }

    /// <summary>Another of the person's calendars of the app to move it into (the sheet's choice). Never part of a tool's input.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public Guid? CalendarId { get; init; }

    /// <summary>What the person chose for the guests ("all" or "none"), asked by the page. Never part of a tool's input: the AI does not change an entry with guests.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? Notify { get; init; }

    public EntryInput Entry => new(Title, Start, End, AllDay, Busy, Kind, Location, Notes, Color, Recur, RemindMinutes, Reminders);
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
public sealed class MoveEntry(GoogleStore google, PlanStore plans) : Service<MoveEntryInput, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { GoesOut = false, ForeignText = true };

    protected override Error? Validate(MoveEntryInput input) => EntryRules.Check(input.Entry).V.Error;

    protected override async ValueTask<Result<EntryDto>> Run(Call<MoveEntryInput> c)
    {
        var (_, entry) = EntryRules.Check(c.In.Entry);
        if (await AiCalendar.RefusalAsync(c, c.In.Id, AiCalendar.UseMove) is { } refused) return refused;
        var existing = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        if (c.Caller.SeesAsAi())
        {
            entry = AiKeeps.LeftOut(c.In.Entry, entry, existing);
            if (!c.In.KeepRepeat && AiKeeps.Shortens(existing, entry, "delete_entry (delete_occurrence for one date)") is { } shorter) return shorter;
        }
        entry = WriteGate.KeepTimes(entry, existing);
        var wantsRepeat = c.In.KeepRepeat ? existing.Recur : entry.Recur;
        if (await Calendar.TodoLine.TodoTicks.IsBlockAsync(c.Tx, c.UserId, existing.Id, c.Ct)
            && (entry.AllDay != existing.AllDay || wantsRepeat != existing.Recur || c.In.CalendarId is { } moved && moved != existing.CalendarId
                || EntryWrites.Differences(existing, entry with { Recur = null }).Any(f => f != Calendar.Google.EventBody.Time)))
            return Calendar.TodoLine.TodoTicks.BlockFixed;
        var tells = Calendar.Google.EventBody.Tells(EntryWrites.Differences(existing, entry with { Recur = wantsRepeat }))
            || c.In.CalendarId is { } to && existing.CalendarId is { } now && to != now;          // guests are asked before a move to any other calendar
        if (await WriteGate.CheckAsync(c.Tx, Writers.By(c), existing, tells, c.In.Notify, c.Ct) is { } closed) return closed;
        if (existing.Readonly)
        {
            if (c.In.CalendarId is { } other && other != existing.CalendarId) return WriteGate.SameCalendar;
            // a repeat of a Google event is set for the whole series (ChangeSeries), not by a change of one entry
            if (wantsRepeat is not null) return Error.Conflict("entry.one_date", "A repeat is set for the whole series, on the page of the entry.");
        }
        else if (c.In.CalendarId is { } wanted && wanted != existing.CalendarId && await google.FindCalendarAsync(c.UserId, wanted, c.Ct) is var target && target is not { IsOwn: true })
            return target is { Editable: true } ? WriteGate.SameCalendar : Error.NotFound();          // an entry is not moved into a Google calendar; anybody else's is not there
        var row = await EntryWrites.MoveAsync(c.Tx, Writers.By(c), existing, entry, c.In.KeepRepeat, c.Ct, c.In.CalendarId, c.In.Notify);          // moving it pins it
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
public sealed class MoveOccurrence(GoogleStore google, PlanStore plans) : Service<MoveOccurrenceInput, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { GoesOut = false, ForeignText = true };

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
        if (series.Readonly || series.CalendarId is null) return WriteGate.ReadOnly;
        if (series.GFixed is { } why) return WriteGate.Fixed(why);
        // "this one only" makes an entry of its own without the guests: they would lose this date
        if (series.Guests > 0) return Error.Conflict("entry.series_guests", "This series has guests: one date of it is not changed here. Change all dates, or change this one at Google.");
        if (Recurrence.On(series.StartsAt, series.EndsAt, series.AllDay, series.Zone, series.Recur, series.Exdates ?? [], c.In.At.Day!.Value) is null) return Error.NotFound();
        if (c.Caller.SeesAsAi()) entry = AiKeeps.LeftOut(c.In.Entry, entry, series);          // the new single entry has what the series has, where the AI says nothing
        if (!await EntryWrites.AddExdateAsync(c.Tx, Writers.By(c), series.Id, c.In.At.Day!.Value, c.Ct)) return Error.Conflict("entry.too_many_changes", "This series has too many changed days.");
        var into = c.In.Entry.CalendarId ?? series.CalendarId.Value;
        if (into != series.CalendarId && await google.FindCalendarAsync(c.UserId, into, c.Ct) is var target && target is not { IsOwn: true })
            return target is { Editable: true } ? WriteGate.SameCalendar : Error.NotFound();
        var row = await EntryWrites.CreateHandAsync(c.Tx, Writers.By(c), into, entry with { Recur = null }, series.Zone, c.Ct,
            from: new JsonObject { ["kind"] = "from-series", ["series"] = series.Id.ToString("D"), ["date"] = c.In.At.Date });
        await EntryFiles.CopyAsync(c.Tx, c.UserId, series.Id, row.Id, c.Ct);
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        return EntryDtos.Own(row);
    }
}

/// <summary>"This one only" of a delete: the date is taken out of the series (queued for Google as an EXDATE).</summary>
[Tool]
public sealed class DeleteOccurrence(PlanStore plans) : Service<OccurrenceRef, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Danger = Danger.Dangerous, Restore = typeof(RestoreOccurrence), GoesOut = false };

    protected override Error? Validate(OccurrenceRef input) { var v = new Validator(); if (input.Day is null) v.Fail("date", Validator.NotValid); return v.Error; }

    protected override async ValueTask<Result<None>> Run(Call<OccurrenceRef> c)
    {
        if (await AiCalendar.RefusalAsync(c, c.In.Id, AiCalendar.UseDelete) is { } refused) return refused;
        var series = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        if (series is null || series.DeletedAt is not null || series.Recur is null) return Error.NotFound();
        if (series.Readonly || series.CalendarId is null) return WriteGate.ReadOnly;
        if (await WriteGate.CheckAsync(c.Tx, Writers.By(c), series, tells: true, notify: null, c.Ct) is { } closed) return closed;
        if (Recurrence.On(series.StartsAt, series.EndsAt, series.AllDay, series.Zone, series.Recur, series.Exdates ?? [], c.In.Day!.Value) is null) return Error.NotFound();
        if (!await EntryWrites.AddExdateAsync(c.Tx, Writers.By(c), series.Id, c.In.Day!.Value, c.Ct)) return Error.Conflict("entry.too_many_changes", "This series has too many changed days.");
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
        if (!await EntryWrites.RemoveExdateAsync(c.Tx, Writers.By(c), id, day, c.Ct)) return Error.Conflict("entry.exists", "This date is back already.");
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
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Danger = Danger.Dangerous, Restore = typeof(RestoreEntry), GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        if (await AiCalendar.RefusalAsync(c, c.In, AiCalendar.UseDelete) is { } refused) return refused;
        var existing = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        // an entry with guests is deleted after the person chose whether they are told (DeleteAsked)
        if (await WriteGate.CheckAsync(c.Tx, Writers.By(c), existing, tells: true, notify: null, c.Ct) is { } closed) return closed;
        if (!await EntryWrites.DeleteAsync(c.Tx, Writers.By(c), c.In, clock.GetUtcNow(), c.Ct)) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Archive(AiRecords.EntryEntity, existing.Id.ToString("D"), AiRecords.Archived(existing));          // TOOL-06: the AI's delete is never final (false for a page); RestoreEntry puts it back
        return new None();
    }
}

/// <summary>The notices of edits Google replaced (both sides changed an entry, Google's version won, the values lost are kept in the notice): the ones the person has not seen yet.</summary>
[Tool]
public sealed class ReadNotices : Service<None, IReadOnlyList<NoticeRow>>
{
    public override ServiceInfo Info => new(Op.Read, "entries.read") { ForeignText = true };

    protected override async ValueTask<Result<IReadOnlyList<NoticeRow>>> Run(Call<None> c) =>
        (await c.Sql.QueryAsync(EntryStore.UnseenNoticesSql, EntryStore.ReadNotice, c.Ct, c.UserId)).Select(n => c.Caller.SeesAsAi() ? n with { Account = null } : n).ToList();          // the AI is told no address
}

/// <summary>The person has seen a notice: it is not shown again. Another person's notice, one seen already, or one that does not exist is not found.</summary>
[Tool]
public sealed class WriteNoticeSeen : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c) =>
        await c.Tx.ExecAsync("update sync_notice set seen_at = now() where user_id = $1 and id = $2 and seen_at is null", c.Ct, c.UserId, c.In) == 1 ? new None() : Error.NotFound();
}

/// <summary>A block of a routine or task: <c>done</c>, <c>skipped</c> or <c>planned</c> (open again).</summary>
public sealed record BlockStateInput(Guid Id, string State)
{
    public static readonly string[] States = ["done", "skipped", "planned"];
}

/// <summary>
/// Marks a block of a routine or task done, skipped or open again. For a block of a To-Do item the tick counts in To-Do and can be taken back (<see cref="Calendar.TodoLine.TodoTicks"/>): To-Do is asked first, and without it nothing is marked. When time came
/// free (anything but done) the plan is made again. Only blocks of routines and tasks can be marked; nothing changes at Google (the state is the app's).
/// </summary>
[Tool(Main = true)]
public sealed class SetBlockState(Calendar.TodoLine.TodoTicks ticks) : Service<BlockStateInput, EntryDto>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { GoesOut = false, ForeignText = true };

    protected override Error? Validate(BlockStateInput input)
    {
        var v = new Validator();
        v.OneOf("state", input.State, BlockStateInput.States);
        return v.Error;
    }

    protected override ValueTask<Result<EntryDto>> Run(Call<BlockStateInput> c) => BlockStates.SetAsync(c, ticks, c.In.Id, c.In.State);
}

/// <summary>The one way the state of a block changes, for <see cref="SetBlockState"/> and the routine week's tick.</summary>
internal static class BlockStates
{
    public static async ValueTask<Result<EntryDto>> SetAsync<T>(Call<T> c, Calendar.TodoLine.TodoTicks ticks, Guid id, string state)
    {
        if (await AiCalendar.RefusalAsync(c, id, AiCalendar.UseMove) is { } refused) return refused;
        var before = c.Recording ? await EntryWrites.FirstAsync(c.Tx, c.UserId, id, c.Ct) : null;
        if (await ticks.BlockAsync(c.UserId, id, state, c.Ct) is { } todo) return todo;
        if (!await EntryWrites.SetStateAsync(c.Tx, Writers.By(c), id, state, c.Ct)) return Error.NotFound();
        if (state != "done") await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);                          // time came free (or was taken back): the plan is made again
        var row = await EntryWrites.FirstAsync(c.Tx, c.UserId, id, c.Ct);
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
    public override ServiceInfo Info => new(Op.Write, "entries.write") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        // also the undo of add_plan_entry, so the AI's own calendar goes on here
        if (await AiCalendar.RefusalAsync(c, c.In, use: null) is { } refused) return refused;
        var existing = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In, c.Ct);
        // a repeating entry added into a Google calendar of the person's own stays at Google as a series: its way back is the series'
        if (await SeriesUndo.LastAsync(c.Tx, c.UserId, c.In, EntryJournal.Create, c.Ct) is { } series)
        {
            if (await SeriesUndo.RunAsync(c.Tx, Writers.By(c), series, null, c.Ct) is { } not) return not;
            await plans.MarkDirtyAsync(c.UserId, c.Ct);
            return new None();
        }
        if (c.Caller.SeesAsAi() && existing is { DeletedAt: null }
            && await AiOwn.RefusalAsync(c.Tx, c.UserId, existing, EntryJournal.Create, "delete_entry (delete_plan_entry in the calendar for the AI) asks the person.", c.Ct) is { } notMine) return notMine;
        var added = await EntryJournal.ReversedAsync(c.Tx, c.UserId, c.In, EntryJournal.Create, c.Ct);
        // made by hand in the app: in a calendar of the person's own at Google it is told by the journal's "create"
        if (existing is null || existing.DeletedAt is not null || existing.Origin is not ("hand" or "ai") && (!existing.Readonly || added is null)) return Error.NotFound();
        if (await WriteGate.CheckAsync(c.Tx, Writers.By(c), existing, tells: true, notify: null, c.Ct) is { } closed) return closed;
        if (!await EntryWrites.DeleteAsync(c.Tx, Writers.By(c), c.In, clock.GetUtcNow(), c.Ct, added)) return Error.NotFound();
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
public sealed class RestoreEntry(PlanStore plans, TimeProvider clock) : Service<AiArchived, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override async ValueTask<Result<None>> Run(Call<AiArchived> c)
    {
        if (c.In.Entity != AiRecords.EntryEntity || JsonNode.Parse(c.In.Json) is not JsonObject row || !Guid.TryParse(c.In.Id, out var id)) return Error.Conflict("entry.not_restorable", "This entry cannot be put back.");
        var existing = await EntryWrites.FirstAsync(c.Tx, c.UserId, id, c.Ct);
        if (existing is not null && existing.DeletedAt is null) return Error.Conflict("entry.exists", "This entry exists again.");
        if (existing is { Closed: true }) return WriteGate.ReadOnly;
        // the extras of an archive made before they were kept are missing: what the row has stays (a row the bin removed gets none)
        row["deleted"] = false;
        var deleted = await EntryJournal.ReversedAsync(c.Tx, c.UserId, id, EntryJournal.Delete, c.Ct);
        // null: a calendar that is not the person's own (or gone), nothing to put it back into, and a stranger learns nothing
        if (await EntryWrites.PutAsync(c.Tx, Writers.By(c), id, row, clock.GetUtcNow(), c.Ct, EntryJournal.Restore, deleted) is null) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        return new None();
    }
}

/// <summary>What the toast of a delete takes back: the entry (<c>Date</c> null) or one date of a series that "delete this one" took out.</summary>
public sealed record UndoDeleteInput(Guid Id, string? Date)
{
    /// <summary>What the person chose for the guests, asked by the page; never part of a tool's input.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? Notify { get; init; }

    public DateOnly? Day => Date is null ? null : new OccurrenceRef(Id, Date).Day;
}

/// <summary>
/// "Undo" in the toast after a delete from the sheet: clears <c>deleted_at</c> of the person's own entry (or puts the date of "delete this one" back into the series) and queues the write to Google again. Another person's entry, one that is not
/// deleted, or a read-only one is not found: nothing changes (DATA-03, the owner is in every statement).
/// </summary>
[Tool]
public sealed class UndoDelete(PlanStore plans) : Service<UndoDeleteInput, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Danger = Danger.Dangerous, GoesOut = false };          // it can bring back what the person deleted: the tool door asks

    protected override Error? Validate(UndoDeleteInput input) { var v = new Validator(); if (input.Date is not null && input.Day is null) v.Fail("date", Validator.NotValid); return v.Error; }

    protected override async ValueTask<Result<None>> Run(Call<UndoDeleteInput> c)
    {
        if (await AiCalendar.RefusalAsync(c, c.In.Id, AiCalendar.UseUndoDelete) is { } refused) return refused;
        if (!WriteGate.NotifyOk(c.In.Notify)) return Error.Invalid("validation_failed", "The choice for the guests is \"all\" or \"none\".");
        var existing = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        if (c.In.Date is null)
        {
            // "delete all" or "this and all following" of a series: the step is taken back, not the one date the person had open
            if (await SeriesUndo.LastAsync(c.Tx, c.UserId, c.In.Id, EntryJournal.Delete, c.Ct) is { } step)
            {
                if (await SeriesUndo.RunAsync(c.Tx, Writers.By(c), step, c.In.Notify, c.Ct) is { } not) return not;
                await plans.MarkDirtyAsync(c.UserId, c.Ct);
                return new None();
            }
        }
        if (existing is { Guests: > 0 } && c.In.Notify is null) return WriteGate.AskGuests;
        bool restored;
        if (c.In.Day is { } day) restored = await EntryWrites.RemoveExdateAsync(c.Tx, Writers.By(c), c.In.Id, day, c.Ct, c.In.Notify);
        else if (existing is { DeletedAt: null, Readonly: false })
        {
            // a series of the app that was ended before a date: it is as before, only while it is still as that left it
            var ended = (await c.Tx.QueryAsync("select id, before_json::text, after_json::text from entry_change where user_id = $1 and entry_id = $2 and action = 'delete' and undone_at is null and undoes is null order by id desc limit 1",
                r => (Id: r.GetInt64(0), Before: r.GetString(1), After: r.GetString(2)), c.Ct, c.UserId, c.In.Id)).FirstOrDefault();
            if (ended.Before is null || !EntryJournal.Same(EntryJournal.Snapshot(existing), JsonNode.Parse(ended.After)!.AsObject())) return Error.NotFound();
            var before = JsonNode.Parse(ended.Before)!.AsObject();
            before.Remove("calendarId");
            restored = await EntryWrites.PutAsync(c.Tx, Writers.By(c), c.In.Id, before, DateTimeOffset.UtcNow, c.Ct, undoes: ended.Id, notify: c.In.Notify) is not null;
        }
        else restored = await EntryWrites.RestoreAsync(c.Tx, Writers.By(c), c.In.Id, c.Ct, c.In.Notify);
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

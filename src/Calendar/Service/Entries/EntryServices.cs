using Base.Core;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Plans;
using Calendar.Tasks;

namespace Calendar.Services;

// The day and week views' data and the editing of the person's own entries (ARCHITECTURE.md 10), as services (work package 1 of docs/migration-1.0.md). Every statement names the owner (DATA-03); the person is c.UserId, never an input.
// The Google writer is not called here: a change queues a row in the outbox in the same transaction, and the sync worker (nudged after the commit, see Program.cs) sends it, as in 0.x.

/// <summary>The range of the day or week asked for (the moments as text, 2000 to 2100, at most 42 days) and whether the other people's shared busy times come along (<c>family</c>).</summary>
public sealed record EntryRange(string From, string To, string? Scope = null);

/// <summary>What a day or week shows: the person's own entries, the busy times the family shares with them, and whether a list was cut at its limit.</summary>
public sealed record EntriesView(IReadOnlyList<EntryDto> Mine, IReadOnlyList<EntryDto> Family, bool Truncated);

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
        var mine = batch.Add(EntryStore.MineSql, EntryStore.ReadMine, c.UserId, from, to, EntryRules.MaxRows);
        var family = c.In.Scope == "family" ? batch.Add(EntryStore.FamilySql, EntryStore.ReadFamily, c.UserId, from, to, EntryRules.MaxRows) : null;
        await batch.RunAsync(c.Ct);
        var others = family?.Items ?? [];
        return new EntriesView(mine.Items, others, mine.Items.Count >= EntryRules.MaxRows || others.Count >= EntryRules.MaxRows);
    }
}

/// <summary>
/// One of the person's own entries by its id, as the day shows it (for the page of an entry). One of another person, one that is gone or one that does not exist is not found. Added with the Day page: a small read in the pattern of
/// <see cref="ReadEntries"/> (the same columns and the same filters, one more condition: the id).
/// </summary>
[NoTool("the page of one entry; the AI reads a day or a week through read_entries")]
public sealed class ReadEntry : Service<Guid, EntryDto>
{
    public override ServiceInfo Info => new(Op.Read, "entries.read");

    protected override async ValueTask<Result<EntryDto>> Run(Call<Guid> c)
    {
        var rows = await c.Sql.QueryAsync(EntryStore.OneSql, EntryStore.ReadMine, c.Ct, c.UserId, c.In);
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
    public override ServiceInfo Info => new(Op.Write, "entries.write");

    protected override Error? Validate(EntryInput input) => EntryRules.Check(input).V.Error;

    protected override async ValueTask<Result<EntryDto>> Run(Call<EntryInput> c)
    {
        var (_, entry) = EntryRules.Check(c.In);
        var own = await google.OwnCalendarAsync(c.UserId, c.Ct);
        if (own is null) return Error.Conflict("google.not_connected", "Connect Google first: entries live in your own calendar.");
        var zone = (await settings.GetAsync(c.UserId, c.Ct)).Zone;
        var row = await EntryWrites.CreateHandAsync(c.Tx, c.UserId, own.Id, entry, zone, c.Ct);
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        return EntryDtos.Own(row);
    }
}

/// <summary>An entry with its new values. Only the id, the title and the two moments are needed.</summary>
public sealed record MoveEntryInput(Guid Id, string Title, string Start, string End, bool? AllDay = null, bool? Busy = null, string? Kind = null)
{
    public EntryInput Entry => new(Title, Start, End, AllDay, Busy, Kind);
}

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
        var existing = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        if (existing.Readonly) return Error.Conflict("entry.read_only", "This entry belongs to a calendar that is only read.");
        var kind = existing.Origin is "routine" or "task" ? existing.Kind : entry.Kind;     // a block of a routine keeps its kind; moving it pins it
        var row = await EntryWrites.UpdateAsync(c.Tx, c.UserId, c.In.Id, entry with { Kind = kind }, c.Ct);
        if (row is null) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        return EntryDtos.Own(row);
    }
}

/// <summary>
/// Deletes one of the person's own entries (it is queued for deletion at Google; a block the planner made becomes "cancelled", so it is not laid again that day). Read only entries and those of others cannot be deleted. Dangerous: a tool of the AI
/// always asks first.
/// </summary>
[Tool]
public sealed class DeleteEntry(PlanStore plans, TimeProvider clock) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { Danger = Danger.Dangerous };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        var existing = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In, c.Ct);
        if (existing is null || existing.DeletedAt is not null) return Error.NotFound();
        if (existing.Readonly) return Error.Conflict("entry.read_only", "This entry belongs to a calendar that is only read.");
        if (!await EntryWrites.DeleteAsync(c.Tx, c.UserId, c.In, clock.GetUtcNow(), c.Ct)) return Error.NotFound();
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        return new None();
    }
}

/// <summary>The notices of edits Google replaced (both sides changed an entry, Google's version won, the values lost are kept in the notice): the ones the person has not seen yet.</summary>
[NoTool("a screen notice for the person, no use for the AI")]
public sealed class ReadNotices : Service<None, IReadOnlyList<NoticeRow>>
{
    public override ServiceInfo Info => new(Op.Read, "entries.read");

    protected override async ValueTask<Result<IReadOnlyList<NoticeRow>>> Run(Call<None> c) =>
        await c.Sql.QueryAsync(EntryStore.UnseenNoticesSql, EntryStore.ReadNotice, c.Ct, c.UserId);
}

/// <summary>The person has seen a notice: it is not shown again. Another person's notice, one seen already, or one that does not exist is not found.</summary>
[NoTool("clears a screen notice")]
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
        if (!await TaskBlocks.SetStateAsync(c.Tx, c.UserId, c.In.Id, c.In.State, c.Ct)) return Error.NotFound();          // state and done minutes in one step
        if (c.In.State != "done") await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);                          // time came free (or was taken back): the plan is made again
        var row = await EntryWrites.FirstAsync(c.Tx, c.UserId, c.In.Id, c.Ct);
        return row is null ? Error.NotFound() : EntryDtos.Own(row);
    }
}

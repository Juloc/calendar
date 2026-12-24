using Base.Core;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Tasks;
using Calendar.TodoLine;
using Npgsql;

namespace Calendar.Services;

// The week of the routines (ARCHITECTURE.md 4.9): what the page reads and the person's one tap. All [NoTool]: the AI's tools and rights stay as they are (it ticks a block with set_block_state).

/// <summary>A Monday (<c>yyyy-MM-dd</c>).</summary>
public sealed record RoutineWeekInput(string Monday);

/// <summary>One routine in a week: seven days from Monday, how many of its blocks are done of how many, whether it is paused.</summary>
public sealed record RoutineWeekRow(RoutineRow Routine, IReadOnlyList<RoutineDay> Days, int Done, int Of, bool Paused);

public sealed record RoutineWeekView(DateOnly Monday, DateOnly Today, IReadOnlyList<RoutineWeekRow> Routines);

/// <summary>A day of a routine to tick (<c>yyyy-MM-dd</c>).</summary>
public sealed record TickRoutineInput(Guid RoutineId, string Day);

/// <summary>What the tick did: the block, its state now and what it was (planned, done, skipped or missed), which is what the undo takes back.</summary>
public sealed record TickedDay(Guid EntryId, DateOnly Day, string State, string Was);

/// <summary>Takes a tick back: only while the block is still in <c>State</c>.</summary>
public sealed record UndoTickInput(Guid EntryId, string State, string Was);

internal static class RoutineWeekSql
{
    public const string Blocks = """
        select id, routine_id, starts_at, ends_at, state, lapsed, plan_key from entry
        where user_id = $1 and origin = 'routine' and routine_id is not null and deleted_at is null and state <> 'cancelled' and starts_at >= $2 and starts_at < $3
        """;

    public static WeekBlock Read(NpgsqlDataReader r) => new(r.GetGuid(0), r.GetGuid(1), r.GetFieldValue<DateTimeOffset>(2), r.GetFieldValue<DateTimeOffset>(3), r.GetString(4), r.GetBoolean(5), r.IsDBNull(6) ? null : r.GetString(6));

    public static (Validator V, DateOnly Day) Date(string field, string value)
    {
        var (v, day) = RoutineRules.Day(new DayInput(value));
        return (v, day);
    }
}

/// <summary>The week of the person's routines from a Monday, in the person's time zone.</summary>
[NoTool("the week of the routine page; the AI reads routines and entries")]
public sealed class ReadRoutineWeek(PlanSettingsStore settings, TimeProvider clock) : Service<RoutineWeekInput, RoutineWeekView>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read") { ForeignText = true };

    protected override Error? Validate(RoutineWeekInput input) => Check(input).V.Error;

    private static (Validator V, DateOnly Monday) Check(RoutineWeekInput input)
    {
        var (v, day) = RoutineWeekSql.Date("day", input.Monday);
        if (v.Ok && day.DayOfWeek != DayOfWeek.Monday) v.Fail("day", Validator.NotValid);
        return (v, day);
    }

    protected override async ValueTask<Result<RoutineWeekView>> Run(Call<RoutineWeekInput> c)
    {
        var (_, monday) = Check(c.In);
        var zone = GoogleWriter.Zone((await settings.GetAsync(c.UserId, c.Ct)).Zone);
        var now = clock.GetUtcNow();
        var batch = c.Sql.Batch();
        var routines = batch.Add(RoutineStore.ListSql, RoutineStore.Read, c.UserId);
        var stored = batch.Add(RoutineStore.MarksSql, RoutineStore.ReadMark, c.UserId);
        var blocks = batch.Add(RoutineWeekSql.Blocks, RoutineWeekSql.Read, c.UserId,
            DayPlanner.ToInstant(monday, TimeOnly.MinValue, zone), DayPlanner.ToInstant(monday.AddDays(7), TimeOnly.MinValue, zone));
        await batch.RunAsync(c.Ct);
        var marks = RoutineMarks.Effective(stored.Items);
        var byDay = blocks.Items.ToLookup(b => (b.RoutineId, DayPlanner.LocalDate(b.Start, zone)));
        var rows = routines.Items.Select(r =>
        {
            var days = Enumerable.Range(0, 7).Select(i => RoutineWeeks.Day(monday.AddDays(i), [.. byDay[(r.Id, monday.AddDays(i))]], zone, now)).ToList();
            return new RoutineWeekRow(r with { Colour = marks[r.Id].Colour, Icon = marks[r.Id].Icon }, days, days.Sum(d => d.Done), days.Sum(d => d.Of), !r.Active);
        }).OrderBy(r => r.Paused).ToList();          // a stable sort: paused ones go last, the rest keeps the order of the list
        return new RoutineWeekView(monday, DayPlanner.LocalDate(now, zone), rows);
    }
}

/// <summary>
/// The one tap on a day: the first open block is done (one left out too); when all are done, the last one is open again. The state is set the way <see cref="SetBlockState"/> sets it. A day without a block has nothing to tick (not found).
/// </summary>
[NoTool("the tick of the routine page; the AI ticks a block with set_block_state")]
public sealed class TickRoutineDay(TodoTicks ticks, PlanSettingsStore settings, TimeProvider clock) : Service<TickRoutineInput, TickedDay>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { GoesOut = false };

    protected override Error? Validate(TickRoutineInput input) => RoutineWeekSql.Date("day", input.Day).V.Error;

    protected override async ValueTask<Result<TickedDay>> Run(Call<TickRoutineInput> c)
    {
        var (_, day) = RoutineWeekSql.Date("day", c.In.Day);
        var zone = GoogleWriter.Zone((await settings.GetAsync(c.UserId, c.Ct)).Zone);
        var now = clock.GetUtcNow();
        await c.Tx.ExecAsync("select pg_advisory_xact_lock(hashtextextended($1::text, 7))", c.Ct, c.UserId.ToString());          // two taps at once: one after the other
        var blocks = (await c.Tx.QueryAsync(RoutineWeekSql.Blocks, RoutineWeekSql.Read, c.Ct, c.UserId,
            DayPlanner.ToInstant(day, TimeOnly.MinValue, zone), DayPlanner.ToInstant(day.AddDays(1), TimeOnly.MinValue, zone))).Where(b => b.RoutineId == c.In.RoutineId).ToList();
        if (RoutineWeeks.Target(blocks, now) is not { } target) return Error.NotFound();
        var was = RoutineWeeks.Of(target, now) == RoutineWeeks.Missed && target.State == "skipped" ? RoutineWeeks.Missed : target.State;
        var state = target.State == "done" ? "planned" : "done";
        var set = await BlockStates.SetAsync(c, ticks, target.EntryId, state);
        return set.Ok ? new TickedDay(target.EntryId, day, state, was) : set.Error!;
    }
}

/// <summary>Takes the tick back, only while the block is as the tick left it.</summary>
[NoTool("the undo of the tick on the routine page")]
public sealed class UndoTickRoutineDay(TodoTicks ticks) : Service<UndoTickInput, None>
{
    public override ServiceInfo Info => new(Op.Write, "entries.write") { GoesOut = false };

    protected override Error? Validate(UndoTickInput input)
    {
        var v = new Validator();
        v.OneOf("state", input.State, BlockStateInput.States);
        v.OneOf("was", input.Was, [.. BlockStateInput.States, RoutineWeeks.Missed]);
        return v.Error;
    }

    protected override async ValueTask<Result<None>> Run(Call<UndoTickInput> c)
    {
        var now = (await c.Tx.QueryAsync("select state from entry where user_id = $1 and id = $2 and origin = 'routine' and deleted_at is null for update", r => r.GetString(0), c.Ct, c.UserId, c.In.EntryId)).FirstOrDefault();
        if (now is null) return Error.NotFound();
        if (now != c.In.State) return Error.Conflict("calendar.changed_since", "The entry was changed since, so nothing was undone.");
        var missed = c.In.Was == RoutineWeeks.Missed;
        var set = await BlockStates.SetAsync(c, ticks, c.In.EntryId, missed ? "skipped" : c.In.Was);
        if (!set.Ok) return set.Error!;
        if (missed) await TaskBlocks.LapsedAsync(c.Tx, c.UserId, c.In.EntryId, c.Ct);
        return new None();
    }
}

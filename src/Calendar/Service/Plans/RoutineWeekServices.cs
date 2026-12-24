using Base.Core;
using Base.Data;
using Base.Service;
using Base.Ui;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Pages;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Tasks;
using Calendar.TodoLine;
using Npgsql;

namespace Calendar.Services;

// The week of the routines (ARCHITECTURE.md 4.9): what the page reads and the person's one tap. All [NoTool]: the AI's tools and rights stay as they are (it ticks a block with set_block_state).

/// <summary>A Monday (<c>yyyy-MM-dd</c>); empty: the week of today in the person's time zone.</summary>
public sealed record RoutineWeekInput(string Monday);

/// <summary>The one suggestion for a routine that does not fit: a free place of the next seven days.</summary>
public sealed record RoutineSuggestion(DateTimeOffset Start, DateOnly Day, string Time);

/// <summary>
/// The planner found no place: <c>For</c> is the day (the Monday of a weekly routine) it was looked for, which <see cref="PlaceRoutine"/> takes back; <c>Day</c> the day a date is to blame for, else null; <c>Code</c> "full" or the planner's
/// reason (<c>plan.why.*</c>); <c>Sentence</c> in the person's language.
/// </summary>
public sealed record RoutineNoFit(DateOnly For, DateOnly? Day, string Code, string Sentence, RoutineSuggestion? Suggestion);

/// <summary>One routine in a week: seven days from Monday, how many of its blocks are done of how many, whether it is paused, and why it does not fit (else null).</summary>
public sealed record RoutineWeekRow(RoutineRow Routine, IReadOnlyList<RoutineDay> Days, int Done, int Of, bool Paused, RoutineNoFit? NoFit = null);

public sealed record RoutineWeekView(DateOnly Monday, DateOnly Today, IReadOnlyList<RoutineWeekRow> Routines);

/// <summary>One of the four weeks before and with this one: its Monday, how many of the routine's blocks were done of how many.</summary>
public sealed record RoutinePastWeek(DateOnly Monday, int Done, int Of, IReadOnlyList<string> States);

/// <summary>The last four weeks of one routine, the oldest first, the running one last.</summary>
[NoTool("the window of the routine page; the AI reads routines and entries")]
public sealed class ReadRoutinePast(PlanSettingsStore settings, TimeProvider clock) : Service<Guid, IReadOnlyList<RoutinePastWeek>>
{
    public const int Weeks = 4;

    public override ServiceInfo Info => new(Op.Read, "plans.read");

    protected override async ValueTask<Result<IReadOnlyList<RoutinePastWeek>>> Run(Call<Guid> c)
    {
        var zone = GoogleWriter.Zone((await settings.GetAsync(c.UserId, c.Ct)).Zone);
        var now = clock.GetUtcNow();
        var first = DayPlanner.Monday(DayPlanner.LocalDate(now, zone)).AddDays(-7 * (Weeks - 1));
        var blocks = (await c.Sql.QueryAsync(RoutineWeekSql.Blocks, RoutineWeekSql.Read, c.Ct, c.UserId,
            DayPlanner.ToInstant(first, TimeOnly.MinValue, zone), DayPlanner.ToInstant(first.AddDays(7 * Weeks), TimeOnly.MinValue, zone))).Where(b => b.RoutineId == c.In).ToList();
        return Enumerable.Range(0, Weeks).Select(i =>
        {
            var monday = first.AddDays(7 * i);
            var own = blocks.Where(b => DayPlanner.Monday(DayPlanner.LocalDate(b.Start, zone)) == monday).ToList();
            var states = Enumerable.Range(0, 7).Select(d => RoutineWeeks.Day(monday.AddDays(d), [.. own.Where(b => DayPlanner.LocalDate(b.Start, zone) == monday.AddDays(d))], zone, now).State).ToList();
            return new RoutinePastWeek(monday, own.Count(b => RoutineWeeks.Of(b, now) == RoutineWeeks.Done), own.Count, states);
        }).ToList();
    }
}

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
public sealed class ReadRoutineWeek(PlanSettingsStore settings, TimeProvider clock, TextCatalog texts) : Service<RoutineWeekInput, RoutineWeekView>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read") { ForeignText = true };

    protected override Error? Validate(RoutineWeekInput input) => Check(input).V.Error;

    private static (Validator V, DateOnly Monday) Check(RoutineWeekInput input)
    {
        if (input.Monday.Length == 0) return (new Validator(), default);
        var (v, day) = RoutineWeekSql.Date("day", input.Monday);
        if (v.Ok && day.DayOfWeek != DayOfWeek.Monday) v.Fail("day", Validator.NotValid);
        return (v, day);
    }

    protected override async ValueTask<Result<RoutineWeekView>> Run(Call<RoutineWeekInput> c)
    {
        var (_, monday) = Check(c.In);
        var s = await settings.GetAsync(c.UserId, c.Ct);
        var zone = GoogleWriter.Zone(s.Zone);
        var now = clock.GetUtcNow();
        var today = DayPlanner.LocalDate(now, zone);
        if (monday == default) monday = DayPlanner.Monday(today);
        var batch = c.Sql.Batch();
        var routines = batch.Add(RoutineStore.ListSql, RoutineStore.Read, c.UserId);
        var stored = batch.Add(RoutineStore.MarksSql, RoutineStore.ReadMark, c.UserId);
        var blocks = batch.Add(RoutineWeekSql.Blocks, RoutineWeekSql.Read, c.UserId,
            DayPlanner.ToInstant(monday, TimeOnly.MinValue, zone), DayPlanner.ToInstant(monday.AddDays(7), TimeOnly.MinValue, zone));
        var state = batch.Add(PlanStore.StateSql, PlanStore.ReadState, c.UserId);
        await batch.RunAsync(c.Ct);
        var marks = RoutineMarks.Effective(stored.Items);
        var byDay = blocks.Items.ToLookup(b => (b.RoutineId, DayPlanner.LocalDate(b.Start, zone)));
        var rows = routines.Items.Select(r =>
        {
            var days = Enumerable.Range(0, 7).Select(i => RoutineWeeks.Day(monday.AddDays(i), [.. byDay[(r.Id, monday.AddDays(i))]], zone, now)).ToList();
            return new RoutineWeekRow(r with { Colour = marks[r.Id].Colour, Icon = marks[r.Id].Icon }, days, days.Sum(d => d.Done), days.Sum(d => d.Of), !r.Active);
        }).OrderBy(r => r.Paused).ThenBy(r => r.Routine.WindowFrom, StringComparer.Ordinal).ToList();          // as the day goes, paused ones last; a stable sort, so the same hour keeps the order of the list
        var unplaced = state.Items.Count == 0 ? [] : RoutineFit.Unplaced(state.Items[0].Unplaced, monday, today);
        if (unplaced.Count > 0) rows = await RoutineFit.WithNoFitAsync(c.Sql, c.UserId, rows, unplaced, s, zone, now, texts.For(c.Caller.Language, null), c.Ct);
        return new RoutineWeekView(monday, today, rows);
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

/// <summary>The planner's "does not fit" turned into what the week says, and the free places for it (also checked again when one is taken).</summary>
internal static class RoutineFit
{
    public sealed record Missing(Guid RoutineId, DateOnly Day, string Reason, bool Week);

    /// <summary>What did not fit of the last run for the week: the day (or week) still ahead.</summary>
    public static List<Missing> Unplaced(System.Text.Json.JsonElement unplaced, DateOnly monday, DateOnly today) =>
        unplaced.EnumerateArray()
            .Select(u => new Missing(u.GetProperty("routineId").GetGuid(), DateOnly.ParseExact(u.GetProperty("day").GetString()!, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), u.GetProperty("reason").GetString()!, u.GetProperty("week").GetBoolean()))
            .Where(u => u.Day >= monday && u.Day < monday.AddDays(7) && (u.Week ? u.Day.AddDays(6) : u.Day) >= today)
            .OrderBy(u => u.Day).ToList();

    private const string BlocksSql = """
        select id, coalesce(routine_id, todo_item_id, task_id, '00000000-0000-0000-0000-000000000000'), starts_at, ends_at, state, false, plan_key from entry
        where user_id = $1 and origin in ('routine', 'task') and deleted_at is null and state <> 'cancelled' and starts_at < $3 and ends_at > $2
        """;

    /// <summary>The dates, the family's busy times and the blocks (also one whose routine or task is gone: it still takes its time) from a day on (one day more on each side: a buffer reaches over midnight).</summary>
    public static async ValueTask<(List<Blocker> Dates, List<WeekBlock> Blocks)> LoadAsync(ISqlRead sql, Guid userId, DateOnly from, DateOnly to, TimeZoneInfo zone, CancellationToken ct)
    {
        var start = DayPlanner.ToInstant(from, TimeOnly.MinValue, zone).AddDays(-1);
        var end = DayPlanner.ToInstant(to.AddDays(1), TimeOnly.MinValue, zone).AddDays(1);
        var mine = await sql.QueryAsync(PlanStore.BusySql, PlanStore.ReadBusy, ct, userId, start, end, false);
        var family = EntryStore.FamilyOccurrences(await sql.QueryAsync(EntryStore.FamilySql, EntryStore.ReadFamily, ct, userId, start, end, 1000), start, end, 1000);
        var dates = mine.SelectMany(r => PlanStore.Expand(r, start, end)).Select(x => new Blocker(x.Span.Start, x.Span.End, x.Span.Kind, true, x.Title))
            .Concat(family.Where(e => !e.AllDay).Select(e => new Blocker(e.Start, e.End, "event", false, null))).ToList();
        var blocks = await sql.QueryAsync(BlocksSql, RoutineWeekSql.Read, ct, userId, start, end);
        return (dates, blocks);
    }

    public static PlanRules Rules(PlanSettings s) => new(TimeOnly.Parse(s.DayStart, System.Globalization.CultureInfo.InvariantCulture), TimeOnly.Parse(s.DayEnd, System.Globalization.CultureInfo.InvariantCulture),
        s.MaxPlannedMinutes, s.BufferEventBefore, s.BufferEventAfter, s.BufferAppointmentBefore, s.BufferAppointmentAfter);

    private static bool Runs(RoutineRow r, DateOnly day) => (r.StartsOn is null || day >= r.StartsOn) && (r.EndsOn is null || day <= r.EndsOn);

    /// <summary>The free places of a routine in the days from..to, by the rules of the planner (the person's day window and buffers), outside its own window too.</summary>
    public static List<FreeRange> Free(RoutineRow r, DateOnly from, DateOnly to, TimeZoneInfo zone, PlanRules rules, IReadOnlyList<Blocker> dates, IReadOnlyList<WeekBlock> blocks, DateTimeOffset now) =>
        RoutineSlots.Free(from, to, zone, rules, dates, [.. blocks.Select(b => new FreeRange(b.Start, b.End))], r.Minutes, now).Where(f => Runs(r, DayPlanner.LocalDate(f.Start, zone))).ToList();

    public static async ValueTask<List<RoutineWeekRow>> WithNoFitAsync(ISqlRead sql, Guid userId, List<RoutineWeekRow> rows, List<Missing> unplaced, PlanSettings settings, TimeZoneInfo zone,
        DateTimeOffset now, TextSet set, CancellationToken ct)
    {
        var today = DayPlanner.LocalDate(now, zone);
        var rules = Rules(settings);
        var first = unplaced.Min(u => u.Day) < today ? unplaced.Min(u => u.Day) : today;
        var last = unplaced.Max(u => u.Day).AddDays(6);
        if (last < today.AddDays(6)) last = today.AddDays(6);
        var (dates, blocks) = await LoadAsync(sql, userId, first, last, zone, ct);
        return rows.Select(row =>
        {
            var r = row.Routine;
            if (row.Paused) return row;
            var own = blocks.Where(b => b.RoutineId == r.Id).ToList();
            var u = unplaced.FirstOrDefault(u => u.RoutineId == r.Id && !Covered(r, u, own, zone));
            return u is null ? row : row with { NoFit = NoFit(r, u, own, dates, blocks, zone, rules, now, set) };
        }).ToList();
    }

    // the person may have placed it since the run (a key "routine|day|p..."), also on another day or next week: then nothing is missing
    private static bool Covered(RoutineRow r, Missing u, List<WeekBlock> own, TimeZoneInfo zone)
    {
        var end = u.Week ? u.Day.AddDays(6) : u.Day;
        var prefix = PlaceKeyPrefix(r.Id, u.Day);
        // a placed block counts for the day in its name only, any other for the day it lies on
        var there = own.Count(b => b.Key?.Contains("|p", StringComparison.Ordinal) == true ? b.Key.StartsWith(prefix, StringComparison.Ordinal) : DayPlanner.LocalDate(b.Start, zone) is var d && d >= u.Day && d <= end);
        var needed = u.Week ? Math.Min(r.Times, Enumerable.Range(0, 7).Count(i => Allowed(r, u.Day.AddDays(i)))) : r.Times;
        return there >= needed;
    }

    public static string PlaceKeyPrefix(Guid routine, DateOnly day) => $"{routine:N}|{day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)}|p";

    private static bool Allowed(RoutineRow r, DateOnly day) => Runs(r, day) && (r.DaysOfWeek & (1 << (((int)day.DayOfWeek + 6) % 7))) != 0;

    private static RoutineNoFit NoFit(RoutineRow r, Missing u, List<WeekBlock> own, List<Blocker> dates, List<WeekBlock> blocks, TimeZoneInfo zone, PlanRules rules, DateTimeOffset now, TextSet set)
    {
        var today = DayPlanner.LocalDate(now, zone);
        // the days the planner could have taken: the day itself, or the week's open days
        var candidates = !u.Week ? [u.Day]
            : Enumerable.Range(0, 7).Select(i => u.Day.AddDays(i)).Where(d => d >= today && Allowed(r, d) && !own.Any(b => DayPlanner.LocalDate(b.Start, zone) == d)).ToList();
        DateOnly? day = null;
        string code = u.Reason, sentence = set.TryGet("plan.why." + u.Reason, out _) ? DateWords.Plain(set, "plan.why." + u.Reason) : u.Reason;
        if (candidates is [var only] && RoutineSlots.Culprit(only, zone, TimeOnly.Parse(r.WindowFrom, System.Globalization.CultureInfo.InvariantCulture), TimeOnly.Parse(r.WindowTo, System.Globalization.CultureInfo.InvariantCulture), r.Minutes, rules, dates) is { } blame)
        {
            var name = DateWords.Plain(set, "fmt.weekday_long." + ((((int)only.DayOfWeek + 6) % 7) + 1));
            (day, code) = (only, "full");
            sentence = blame is { Own: true, Title: { Length: > 0 } title } ? DateWords.Say(set, "routine.nofit.full_by", ("day", name), ("title", title)) : DateWords.Say(set, "routine.nofit.full", ("day", name));
        }
        var free = Free(r, today, today.AddDays(6), zone, rules, dates, blocks, now);
        var best = free.FirstOrDefault(f => !own.Any(b => DayPlanner.LocalDate(b.Start, zone) == DayPlanner.LocalDate(f.Start, zone))) ?? free.FirstOrDefault();
        RoutineSuggestion? suggestion = best is null ? null
            : new(TimeZoneInfo.ConvertTime(best.Start, zone), DayPlanner.LocalDate(best.Start, zone), TimeZoneInfo.ConvertTime(best.Start, zone).ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture));
        return new RoutineNoFit(u.Day, day, code, sentence, suggestion);
    }
}

/// <summary>Where to put a routine that does not fit: the start (with offset) and the day the planner looked for (<c>For</c> of the week's note).</summary>
public sealed record PlaceRoutineInput(Guid RoutineId, string Start, string For);

public sealed record PlacedRoutine(Guid EntryId, DateTimeOffset Start, DateOnly Day);

/// <summary>
/// Takes the suggested place: a block there, pinned like one moved by hand, so a plan run leaves it. Checked again in the same transaction that writes it (under the planner's lock): a place taken since is refused. It is listed on the
/// Changes page like every write of the person.
/// </summary>
[NoTool("the person's choice on the routine page; the AI adds and moves entries itself")]
public sealed class PlaceRoutine(PlanSettingsStore settings, TimeProvider clock) : Service<PlaceRoutineInput, PlacedRoutine>
{
    public static readonly Error SlotTaken = Error.Conflict("routine.slot_taken", "That place is taken by now.");

    public override ServiceInfo Info => new(Op.Write, "plans.write") { GoesOut = false };

    protected override Error? Validate(PlaceRoutineInput input) => Check(input).V.Error;

    private static (Validator V, DateTimeOffset Start, DateOnly For) Check(PlaceRoutineInput i)
    {
        var (v, day) = RoutineWeekSql.Date("for", i.For);
        if (!DateTimeOffset.TryParse(i.Start, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var start) || start.Year is < 2000 or > 2100) v.Fail("start", Validator.NotValid);
        return (v, start.ToUniversalTime(), day);
    }

    protected override async ValueTask<Result<PlacedRoutine>> Run(Call<PlaceRoutineInput> c)
    {
        var (_, start, forDay) = Check(c.In);
        var s = await settings.GetAsync(c.UserId, c.Ct);
        var zone = GoogleWriter.Zone(s.Zone);
        await c.Tx.ExecAsync("select pg_advisory_xact_lock(hashtextextended($1::text, 7))", c.Ct, c.UserId.ToString());
        if ((await c.Tx.QueryAsync(RoutineStore.FindSql, RoutineStore.Read, c.Ct, c.UserId, c.In.RoutineId)).FirstOrDefault() is not { } r) return Error.NotFound();
        var day = DayPlanner.LocalDate(start, zone);
        var (dates, blocks) = await RoutineFit.LoadAsync(c.Tx, c.UserId, day, day, zone, c.Ct);
        var end = start.AddMinutes(r.Minutes);
        if (!r.Active || !RoutineFit.Free(r, day, day, zone, RoutineFit.Rules(s), dates, blocks, clock.GetUtcNow()).Any(f => f.Start <= start && f.End >= end)) return SlotTaken;
        var calendar = (await c.Tx.QueryAsync("select id from google_calendar where user_id = $1 and is_own and not is_ai and not is_extra", x => (Guid?)x.GetGuid(0), c.Ct, c.UserId)).FirstOrDefault();
        var row = await EntryWrites.PlaceBlockAsync(c.Tx, Writers.By(c), calendar, r.Id, r.Title, r.Kind == "break" ? "break" : "routine", start, end, s.Zone, RoutineFit.PlaceKeyPrefix(r.Id, forDay) + Guid.NewGuid().ToString("N"), c.Ct);
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);
        return new PlacedRoutine(row.Id, TimeZoneInfo.ConvertTime(start, zone), day);
    }
}

/// <summary>Takes a placed block away again, while it is as it was placed: the routine does not fit again.</summary>
[NoTool("the undo of placing a routine on the routine page")]
public sealed class UndoPlaceRoutine(TimeProvider clock) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Write, "plans.write") { GoesOut = false };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        await c.Tx.ExecAsync("select pg_advisory_xact_lock(hashtextextended($1::text, 7))", c.Ct, c.UserId.ToString());
        var placed = (await c.Tx.QueryAsync("""
            select c.id, c.after_json::text from entry_change c join entry e on e.id = c.entry_id and e.user_id = c.user_id
            where c.user_id = $1 and c.entry_id = $2 and c.action = 'create' and c.undone_at is null and e.origin = 'routine' and e.plan_key like '%|p%' and e.deleted_at is null
            """, r => (Id: r.GetInt64(0), After: r.GetString(1)), c.Ct, c.UserId, c.In)).FirstOrDefault();
        if (placed.After is null || await EntryWrites.LockedAsync(c.Tx, c.UserId, c.In, c.Ct) is not { } now) return Error.NotFound();
        if (!EntryJournal.Same(EntryJournal.Snapshot(now), System.Text.Json.Nodes.JsonNode.Parse(placed.After)!.AsObject())) return Error.Conflict("calendar.changed_since", "The entry was changed since, so nothing was undone.");
        if (!await EntryWrites.UnplaceBlockAsync(c.Tx, Writers.By(c), c.In, placed.Id, clock.GetUtcNow(), c.Ct)) return Error.NotFound();
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);
        return new None();
    }
}

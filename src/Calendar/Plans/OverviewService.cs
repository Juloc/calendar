using System.Text.Json;
using Base.Data;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Planner;
using Npgsql;

namespace Calendar.Plans;

public sealed record StoredOverview(DateOnly Day, string Text, string MadeBy);

/// <summary>The stored overview of a day (<c>day_overview</c>). Every statement names the owner (DATA-03).</summary>
public sealed class OverviewStore(NpgsqlDataSource db)
{
    public Task<StoredOverview?> GetAsync(Guid userId, DateOnly day, CancellationToken ct = default) =>
        db.FirstAsync("select day, text, made_by from day_overview where user_id = $1 and day = $2", r => new StoredOverview(r.GetFieldValue<DateOnly>(0), r.GetString(1), r.GetString(2)), ct, userId, day);

    public Task SetAsync(Guid userId, DateOnly day, string text, string madeBy, CancellationToken ct = default) =>
        db.ExecAsync("""
            insert into day_overview (user_id, day, text, made_by) values ($1, $2, $3, $4)
            on conflict (user_id, day) do update set text = $3, made_by = $4, created_at = now()
            """, ct, userId, day, text, madeBy);

    /// <summary>Overviews of days that are long past go; nobody reads them any more.</summary>
    public Task PurgeOldAsync(CancellationToken ct = default) => db.ExecAsync("delete from day_overview where day < (now() at time zone 'utc')::date - 60", ct);
}

/// <summary>
/// The hints about the plan (overlaps, buffers, what did not fit) and the plain overview of a day, both from what is stored. No AI, no network. The pure parts are
/// <see cref="PlanHints"/> and <see cref="DayOverview"/>.
/// </summary>
public sealed class OverviewService(EntryStore entries, PlanStore plans, PlanSettingsStore settingsStore, RoutineStore routines, Calendar.Tasks.TaskStore taskStore, OverviewStore store)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The warnings for the local days from..to (both included), in the person's zone.</summary>
    public async Task<IReadOnlyList<PlanWarning>> HintsAsync(Guid userId, DateOnly from, DateOnly to, CancellationToken ct) =>
        (await LoadAsync(userId, from, to, ct)).Warnings;

    /// <summary>The plain overview of one local day, made now from the entries.</summary>
    public async Task<IReadOnlyList<OverviewLine>> BuildAsync(Guid userId, DateOnly day, CancellationToken ct)
    {
        var d = await LoadAsync(userId, day, day, ct);
        return DayOverview.Build(day, d.Zone, d.Mine, d.Warnings.Where(w => w.Kind == "unplaced").Select(w => w.Title ?? "").ToList(), d.Warnings.FirstOrDefault(w => w.Kind is "overlap" or "buffer"));
    }

    /// <summary>Makes the plain overview of a day and keeps it (the morning run does this).</summary>
    public async Task StoreAsync(Guid userId, DateOnly day, CancellationToken ct) =>
        await store.SetAsync(userId, day, JsonSerializer.Serialize(await BuildAsync(userId, day, ct), Json), "plain", ct);

    /// <summary>
    /// What the page shows: the AI's wording when one is stored, else the plain overview made on the spot from what is stored now, so a change made after the
    /// morning run (a moved walk, a new entry) shows at once. The stored plain row stays the record of the morning; <c>Stored</c> says whether there is one.
    /// </summary>
    public async Task<(string MadeBy, IReadOnlyList<OverviewLine>? Lines, string? Text, bool Stored)> GetAsync(Guid userId, DateOnly day, CancellationToken ct)
    {
        var s = await store.GetAsync(userId, day, ct);
        if (s is { MadeBy: "ai" }) return ("ai", null, s.Text, true);
        return ("plain", await BuildAsync(userId, day, ct), null, s is not null);
    }

    private const int MaxRows = 1000;   // was EntryApi.MaxRows (Old/Entries/EntryApi.cs)

    private sealed record Loaded(TimeZoneInfo Zone, IReadOnlyList<EntryDto> Mine, IReadOnlyList<PlanWarning> Warnings);

    private async Task<Loaded> LoadAsync(Guid userId, DateOnly from, DateOnly to, CancellationToken ct)
    {
        var s = await settingsStore.GetAsync(userId, ct);
        var zone = GoogleWriter.Zone(s.Zone);
        var start = DayPlanner.ToInstant(from, new TimeOnly(0, 0), zone);
        var end = DayPlanner.ToInstant(to.AddDays(1), new TimeOnly(0, 0), zone);
        var mine = await entries.ListMineAsync(userId, start.AddDays(-1), end.AddDays(1), MaxRows, ct);
        var family = await entries.ListFamilyAsync(userId, start.AddDays(-1), end.AddDays(1), MaxRows, ct);

        var blocks = mine.Where(e => e.Origin is "routine" or "task" && e.State == "planned" && !e.AllDay).Select(e => new HintBlock(e.Title ?? "", e.Start, e.End)).ToList();
        var dates = mine.Where(e => e.Origin is not ("routine" or "task") && e.Busy && !e.AllDay && e.State is "planned" or "done").Select(e => new HintDate(e.Title, e.Start, e.End, e.Kind))
            .Concat(family.Where(e => !e.AllDay).Select(e => new HintDate(e.Title, e.Start, e.End, "event"))).ToList();

        var unplaced = new List<HintUnplaced>();
        if (await plans.StateAsync(userId, ct) is { } state)
        {
            var titles = (await routines.ListAsync(userId, false, ct)).ToDictionary(r => r.Id, r => r.Title);
            foreach (var task in await taskStore.OpenAsync(userId, ct)) titles[task.Id] = task.Title;
            foreach (var u in state.Unplaced.EnumerateArray().Take(200))
                if (titles.TryGetValue(u.GetProperty("routineId").GetGuid(), out var title) && DateOnly.TryParseExact(u.GetProperty("day").GetString(), "yyyy-MM-dd", out var day) && day >= from && day <= to)
                    unplaced.Add(new(title, day, u.GetProperty("reason").GetString() ?? ""));
        }
        var rules = new PlanRules(TimeOnly.Parse(s.DayStart), TimeOnly.Parse(s.DayEnd), s.MaxPlannedMinutes, s.BufferEventBefore, s.BufferEventAfter, s.BufferAppointmentBefore, s.BufferAppointmentAfter);
        var warnings = PlanHints.Compute(blocks, dates, rules, zone, unplaced).Where(w => w.Day >= from && w.Day <= to).ToList();
        return new(zone, mine, warnings);
    }
}

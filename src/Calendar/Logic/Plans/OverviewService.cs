using System.Text.Json;
using Base.Data;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Planner;
using Npgsql;

namespace Calendar.Plans;

/// <summary>
/// The hints about the plan (overlaps, buffers, what did not fit) and the plain overview of a day, both from what is stored. No AI, no network. The pure parts are
/// <see cref="PlanHints"/> and <see cref="DayOverview"/>.
/// </summary>
public sealed class OverviewService(EntryStore entries, PlanStore plans, PlanSettingsStore settingsStore, RoutineStore routines, Calendar.TodoLine.TodoStore todoStore, OverviewStore store)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>The warnings for the local days from..to (both included), in the person's zone.</summary>
    public async Task<IReadOnlyList<PlanWarning>> HintsAsync(Guid userId, DateOnly from, DateOnly to, CancellationToken ct, bool aiEyes = false) =>
        (await LoadAsync(userId, from, to, ct, aiEyes)).Warnings;

    /// <summary>The plain overview of one local day, made now from the entries.</summary>
    public async Task<IReadOnlyList<OverviewLine>> BuildAsync(Guid userId, DateOnly day, CancellationToken ct, bool aiEyes = false)
    {
        var d = await LoadAsync(userId, day, day, ct, aiEyes);
        return DayOverview.Build(day, d.Zone, d.Mine, d.Warnings.Where(w => w.Kind == "unplaced").Select(w => w.Title ?? "").ToList(), d.Warnings.FirstOrDefault(w => w.Kind is "overlap" or "buffer"));
    }

    /// <summary>Makes the plain overview of a day and keeps it (the morning run does this).</summary>
    public async Task StoreAsync(Guid userId, DateOnly day, CancellationToken ct) =>
        await store.SetAsync(userId, day, JsonSerializer.Serialize(await BuildAsync(userId, day, ct), Json), "plain", ct);

    /// <summary>
    /// What the page shows: the AI's wording when one is stored, else the plain overview made on the spot from what is stored now, so a change made after the
    /// morning run (a moved walk, a new entry) shows at once. The stored plain row stays the record of the morning; <c>Stored</c> says whether there is one.
    /// </summary>
    public async Task<(string MadeBy, IReadOnlyList<OverviewLine>? Lines, string? Text, bool Stored)> GetAsync(Guid userId, DateOnly day, CancellationToken ct, bool aiEyes = false)
    {
        var s = await store.GetAsync(userId, day, ct);
        if (s is { MadeBy: "ai" } && !aiEyes) return ("ai", null, s.Text, true);          // a stored wording may hold a title the AI may no longer see
        return ("plain", await BuildAsync(userId, day, ct, aiEyes), null, s is not null);
    }

    private const int MaxRows = 1000;   // was EntryApi.MaxRows (Old/Entries/EntryApi.cs)

    private sealed record Loaded(TimeZoneInfo Zone, IReadOnlyList<EntryDto> Mine, IReadOnlyList<PlanWarning> Warnings);

    private async Task<Loaded> LoadAsync(Guid userId, DateOnly from, DateOnly to, CancellationToken ct, bool aiEyes)
    {
        var s = await settingsStore.GetAsync(userId, ct);
        var zone = GoogleWriter.Zone(s.Zone);
        var start = DayPlanner.ToInstant(from, new TimeOnly(0, 0), zone);
        var end = DayPlanner.ToInstant(to.AddDays(1), new TimeOnly(0, 0), zone);
        var mine = await entries.ListMineAsync(userId, start.AddDays(-1), end.AddDays(1), MaxRows, ct, aiEyes);
        var family = await entries.ListFamilyAsync(userId, start.AddDays(-1), end.AddDays(1), MaxRows, ct, aiEyes);

        var blocks = mine.Where(e => e.Origin is "routine" or "task" && e.State == "planned" && !e.AllDay).Select(e => new HintBlock(e.Title ?? "", e.Start, e.End)).ToList();
        var dates = mine.Where(e => e.Origin is not ("routine" or "task") && e.Busy && !e.AllDay && e.State is "planned" or "done").Select(e => new HintDate(e.Title, e.Start, e.End, e.Kind))
            .Concat(family.Where(e => !e.AllDay).Select(e => new HintDate(e.Title, e.Start, e.End, "event"))).ToList();

        var unplaced = new List<HintUnplaced>();
        if (await plans.StateAsync(userId, ct) is { } state)
        {
            var titles = (await routines.ListAsync(userId, false, ct)).ToDictionary(r => r.Id, r => r.Title);
            foreach (var task in await todoStore.PlannableAsync(userId, ct)) titles[task.Id] = task.Title;
            foreach (var u in state.Unplaced.EnumerateArray().Take(200))
                if (titles.TryGetValue(u.GetProperty("routineId").GetGuid(), out var title) && DateOnly.TryParseExact(u.GetProperty("day").GetString(), "yyyy-MM-dd", out var day) && day >= from && day <= to)
                    unplaced.Add(new(title, day, u.GetProperty("reason").GetString() ?? ""));
        }
        var rules = new PlanRules(TimeOnly.Parse(s.DayStart), TimeOnly.Parse(s.DayEnd), s.MaxPlannedMinutes, s.BufferEventBefore, s.BufferEventAfter, s.BufferAppointmentBefore, s.BufferAppointmentAfter);
        var warnings = PlanHints.Compute(blocks, dates, rules, zone, unplaced).Where(w => w.Day >= from && w.Day <= to).ToList();
        return new(zone, mine, warnings);
    }
}

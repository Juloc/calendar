using System.Globalization;
using Base.Core;
using Base.Service;
using Calendar.Ai;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Planner;
using Calendar.Plans;

namespace Calendar.Services;

/// <summary>The local days to look at (<c>yyyy-MM-dd</c>, both included, at most 14 days) and the least length of a slot in minutes (5 to 480, default 30).</summary>
public sealed record FreeTimeRange(string From, string To, int? Minutes = null);

/// <summary>One free slot: its start and end (with the offset of the person's zone) and its length.</summary>
public sealed record FreeSlot(string Start, string End, int Minutes);

/// <summary><c>SomeCalendarsHidden</c>: a calendar the person reads was left out because the AI may see nothing of it, so a slot may be taken. Always false for a page.</summary>
public sealed record FreeTimeView(IReadOnlyList<FreeSlot> Slots, bool Truncated, bool SomeCalendarsHidden = false);

/// <summary>
/// The free slots between two local days: inside the person's day window, with the buffers around their dates and appointments, from the same busy times the planner uses (the person's own dates, the busy times the family shares, never a title). Blocks the
/// planner made itself count as free, because the planner moves them. Nothing is changed. At most 100 slots; the logic is <see cref="AiFreeTime.Slots"/>.
/// </summary>
[Tool]
public sealed class FindFreeTime(PlanSettingsStore settings, PlanStore plans, EntryStore entries, TimeProvider clock) : Service<FreeTimeRange, FreeTimeView>
{
    public const int MaxSlots = 100, DefaultMinutes = 30;

    public override ServiceInfo Info => new(Op.Read, "plans.read");

    protected override Error? Validate(FreeTimeRange input) => Check(input).V.Error;

    private static (Validator V, DateOnly From, DateOnly To, int Minutes) Check(FreeTimeRange r)
    {
        var (v, from, to) = RoutineRules.Hints(new HintRange(r.From, r.To));          // the same days as the hints: yyyy-MM-dd, at most 14
        var minutes = v.Int("minutes", r.Minutes ?? DefaultMinutes, 5, 480);
        return (v, from, to, minutes);
    }

    protected override async ValueTask<Result<FreeTimeView>> Run(Call<FreeTimeRange> c)
    {
        var (_, from, to, minutes) = Check(c.In);
        var s = await settings.GetAsync(c.UserId, c.Ct);
        var zone = GoogleWriter.Zone(s.Zone);
        var start = DayPlanner.ToInstant(from, TimeOnly.MinValue, zone).AddDays(-1);
        var end = DayPlanner.ToInstant(to.AddDays(1), TimeOnly.MinValue, zone).AddDays(1);          // a day more on each side: a buffer reaches over midnight
        var ai = c.Caller.SeesAsAi();
        var hidden = ai && (await c.Sql.QueryAsync(GoogleStore.HiddenFromAiSql, r => r.GetBoolean(0), c.Ct, c.UserId)) is [true];
        var mine = await plans.BusyAsync(c.UserId, start, end, c.Ct, ai);
        var others = (await entries.ListFamilyAsync(c.UserId, start, end, 1000, c.Ct, ai)).Where(e => !e.AllDay).Select(e => new BusySpan(e.Start, e.End, "event", Other: true));
        var slots = AiFreeTime.Slots(from, to, zone, TimeOnly.Parse(s.DayStart, CultureInfo.InvariantCulture), TimeOnly.Parse(s.DayEnd, CultureInfo.InvariantCulture), [.. mine, .. others],
            s.BufferEventBefore, s.BufferEventAfter, s.BufferAppointmentBefore, s.BufferAppointmentAfter, minutes, clock.GetUtcNow());
        var shown = slots.Take(MaxSlots).Select(x => new FreeSlot(TimeZoneInfo.ConvertTime(x.Start, zone).ToString("o", CultureInfo.InvariantCulture), TimeZoneInfo.ConvertTime(x.End, zone).ToString("o", CultureInfo.InvariantCulture), (int)(x.End - x.Start).TotalMinutes)).ToList();
        return new FreeTimeView(shown, slots.Count > MaxSlots, hidden);
    }
}

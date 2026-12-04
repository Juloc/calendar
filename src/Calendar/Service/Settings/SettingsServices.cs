using Base.Core;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Plans;

namespace Calendar.Services;

// The person's own settings of this app (work package 6 of docs/migration-1.0.md): the plan settings and the choices about their calendars. None is a tool: they are privacy and rights (BASE-MOVE 6); the AI never changes what it may see.
// The keys for other apps are in Service/Tasks/AppKeyServices.cs (built with package 4). The person is c.UserId, never an input; every statement names the owner (DATA-03).

/// <summary>The person's time zone, day window, the most planned time a day, the buffers around dates and how many days ahead the planner lays blocks (the defaults until they change something).</summary>
[NoTool("plan settings are the person's own choice (BASE-MOVE 6)")]
public sealed class ReadPlanSettings : Service<None, PlanSettings>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read");

    protected override async ValueTask<Result<PlanSettings>> Run(Call<None> c) =>
        (await c.Sql.QueryAsync(PlanSettingsStore.GetSql, PlanSettingsStore.Read, c.Ct, c.UserId)).FirstOrDefault() ?? PlanSettingsStore.Defaults;
}

/// <summary>
/// Changes the plan settings; what is not sent stays as it is. The zone must be a known one, the day must end after it starts, minutes a day 30 to 960, buffers 0 to 240, the horizon 1 to 42 days (<see cref="PlanSettingsRules"/>). The plan is made
/// again with the new rules (the plan is marked as out of date in the same step). Answers the settings as they are now.
/// </summary>
[NoTool("plan settings are the person's own choice (BASE-MOVE 6)")]
public sealed class UpdatePlanSettings : Service<PlanSettingsInput, PlanSettings>
{
    public override ServiceInfo Info => new(Op.Write, "plans.write");

    protected override Error? Validate(PlanSettingsInput input) => PlanSettingsRules.Check(input, PlanSettingsStore.Defaults).V.Error;      // the bounds do not depend on what is stored

    protected override async ValueTask<Result<PlanSettings>> Run(Call<PlanSettingsInput> c)
    {
        var now = (await c.Tx.QueryAsync(PlanSettingsStore.GetSql, PlanSettingsStore.Read, c.Ct, c.UserId)).FirstOrDefault() ?? PlanSettingsStore.Defaults;
        var (v, next) = PlanSettingsRules.Check(c.In, now);
        if (v.Error is { } error) return error;
        await c.Tx.ExecAsync(PlanSettingsStore.SetSql, c.Ct, PlanSettingsStore.Values(c.UserId, next));
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);                      // the plan is made again with the new rules
        return next;
    }
}

/// <summary>A calendar of the person as they see it: name, their role in it, whether it is read, what the AI may see of it and what the family may see.</summary>
public sealed record CalendarDto(Guid Id, string Summary, string Role, bool IsOwn, bool Chosen, string AiVisibility, bool SharedWithFamily, string FamilyVisibility, DateTimeOffset? SyncedAt, string SyncState)
{
    public static CalendarDto From(CalendarRow c) => new(c.Id, c.Summary, c.AccessRole, c.IsOwn, c.Chosen, c.AiVisibility, c.SharedWithFamily, c.FamilyVisibility, c.SyncedAt, c.SyncState);
}

/// <summary>The choices for one calendar; what is left out stays as it is. Visibility is "all", "busy" or "none".</summary>
public sealed record CalendarChoiceInput(Guid Id, bool? Chosen, string? AiVisibility, bool? SharedWithFamily, string? FamilyVisibility);

/// <summary>The person's calendars (the own one first): which are read, what the AI may see of each and what is shared with the family. Never a token, never an account.</summary>
[NoTool("what the AI may see is the family's privacy; the person decides")]
public sealed class ReadCalendars(GoogleStore store) : Service<None, IReadOnlyList<CalendarDto>>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read");

    protected override async ValueTask<Result<IReadOnlyList<CalendarDto>>> Run(Call<None> c) =>
        (await store.ListCalendarsAsync(c.UserId, c.Ct)).Select(CalendarDto.From).ToList();
}

/// <summary>
/// Changes the choices for one of the person's calendars: read it or not, what the AI may see of it, whether it is shared with the family and what they see. Un-ticking a calendar that is not the own one forgets what was read from it and takes it from
/// the AI too. One of another person, or one that does not exist, is not found. stopgap: Execute, the store of the Google connection works on its own connections (package 7 moves it).
/// </summary>
[NoTool("what the AI may see is the family's privacy; the person decides")]
public sealed class UpdateCalendar(GoogleStore store) : Service<CalendarChoiceInput, CalendarDto>
{
    private static readonly string[] Visibilities = ["all", "busy", "none"];

    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override Error? Validate(CalendarChoiceInput input)
    {
        var v = new Validator();
        if (input.AiVisibility is not null) v.OneOf("aiVisibility", input.AiVisibility, Visibilities);
        if (input.FamilyVisibility is not null) v.OneOf("familyVisibility", input.FamilyVisibility, Visibilities);
        return v.Error;
    }

    protected override async ValueTask<Result<CalendarDto>> Run(Call<CalendarChoiceInput> c)
    {
        var me = c.UserId;
        if (await store.FindCalendarAsync(me, c.In.Id, c.Ct) is not { } cal) return Error.NotFound();
        await store.SetCalendarFlagsAsync(me, c.In.Id, c.In.Chosen, c.In.AiVisibility, c.In.SharedWithFamily, c.In.FamilyVisibility, c.Ct);
        // un-ticking forgets what was read from the calendar, and the AI loses it too
        if (c.In.Chosen == false && !cal.IsOwn) { await store.ForgetCalendarContentAsync(me, c.In.Id, c.Ct); await store.SetCalendarFlagsAsync(me, c.In.Id, null, "none", false, null, c.Ct); }
        c.Wrote();
        return CalendarDto.From((await store.FindCalendarAsync(me, c.In.Id, c.Ct))!);
    }
}

using Base.Core;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Plans;

namespace Calendar.Services;

// The person's own settings of this app (work package 6 of docs/migration-1.0.md): the plan settings and the choices about their calendars. The plan settings and reading the calendars are tools; what the AI may see of a calendar, and what the family may see, is the person's alone (UpdateCalendar is no tool, ChooseCalendar is the tool: read or not, nothing of the sharing).
// The keys for other apps are in Service/Tasks/AppKeyServices.cs (built with package 4). The person is c.UserId, never an input; every statement names the owner (DATA-03).

/// <summary>The person's time zone, day window, the most planned time a day, the buffers around dates and how many days ahead the planner lays blocks (the defaults until they change something).</summary>
[Tool]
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
[Tool(Main = true)]
public sealed class UpdatePlanSettings : Service<PlanSettingsInput, PlanSettings>
{
    public override ServiceInfo Info => new(Op.Write, "plans.write") { GoesOut = false };

    protected override Error? Validate(PlanSettingsInput input) => PlanSettingsRules.Check(input, PlanSettingsStore.Defaults).V.Error;      // the bounds do not depend on what is stored

    protected override async ValueTask<Result<PlanSettings>> Run(Call<PlanSettingsInput> c)
    {
        if (await AiFreed.RefusalAsync(c, calendar: null) is { } closed) return closed;
        var now = (await c.Tx.QueryAsync(PlanSettingsStore.GetSql, PlanSettingsStore.Read, c.Ct, c.UserId)).FirstOrDefault() ?? PlanSettingsStore.Defaults;
        var (v, next) = PlanSettingsRules.Check(c.In, now);
        if (v.Error is { } error) return error;
        await c.Tx.ExecAsync(PlanSettingsStore.SetSql, c.Ct, PlanSettingsStore.Values(c.UserId, next));
        await c.Tx.ExecAsync(PlanStore.MarkDirtySql, c.Ct, c.UserId);                      // the plan is made again with the new rules
        return next;
    }
}

/// <summary>A calendar of the person as they see it: name, their role in it, whether it is read, what the AI may see of it and what the family may see.</summary>
public sealed record CalendarDto(Guid Id, string Summary, string Role, bool IsOwn, bool Chosen, string AiVisibility, bool SharedWithFamily, string FamilyVisibility, DateTimeOffset? SyncedAt, string SyncState, bool IsAi = false)
{
    /// <summary>The colour in the views (0 to 9, null: none known) and the person's own choice of it (null: as in Google); for the pages only.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public int? Colour { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public int? ColourChoice { get; init; }

    /// <summary>Drawn in the views, the search and the widgets; for the pages only.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Shown { get; init; } = true;

    /// <summary>A calendar the person made besides the own one (it can be renamed and deleted); for the pages only.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool IsExtra { get; init; }

    /// <summary>The person freed this calendar for the AI (their switch; "Plan" too): <c>add_entry</c>, <c>move_entry</c> and <c>delete_entry</c> work in it. The AI's own calendar has its own tools.</summary>
    public bool AiMayEdit { get; init; }

    /// <summary>A Google calendar of the person's own that the app did not make; their switch "edit in the app"; whether the connection has the right to write it; for the pages only.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Owned { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool AppEdit { get; init; }
    [System.Text.Json.Serialization.JsonIgnore] public bool MayWrite { get; init; }

    /// <summary>Entries of this Google calendar can be added and changed in the app.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool Editable { get; init; }

    /// <summary>The address of the Google account the calendar is read through; of a caller that sees with the AI's eyes only for a calendar it may see.</summary>
    public string? Account { get; init; }

    /// <summary>That account's number; for the pages only.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public Guid? AccountId { get; init; }

    /// <summary>With <paramref name="aiEyes"/> the name of a calendar the person did not open to the AI ("everything") is empty; only the AI's own keeps its name always.</summary>
    public static CalendarDto From(CalendarRow c, bool aiEyes) => new(c.Id, aiEyes && !c.IsAi && c.AiVisibility != "all" ? "" : c.Summary, c.AccessRole, c.IsOwn, c.Chosen, c.AiVisibility, c.SharedWithFamily, c.FamilyVisibility, c.SyncedAt, c.SyncState, c.IsAi) { Account = aiEyes && !c.IsAi && c.AiVisibility != "all" ? null : c.Account, AccountId = c.AccountId, Colour = c.Colour, ColourChoice = c.ColorChoice, Shown = c.Shown, IsExtra = c.IsExtra, AiMayEdit = !c.IsAi && c.AiEdit && (c.IsOwn || c.Editable), Owned = c.Owned && !c.IsOwn, AppEdit = c.AppEdit, MayWrite = c.MayWrite, Editable = c.Editable };
}

/// <summary>The choices for one calendar; what is left out stays as it is. Visibility is "all", "busy" or "none".</summary>
public sealed record CalendarChoiceInput(Guid Id, bool? Chosen, string? AiVisibility, bool? SharedWithFamily, string? FamilyVisibility, bool? AppEdit = null, bool? AiEdit = null);

/// <summary>The person's calendars (the own one first): which are read, what the AI may see of each and what is shared with the family. Never a token, never an account, never the Google id.</summary>
[Tool]
public sealed class ReadCalendars(GoogleStore store) : Service<None, IReadOnlyList<CalendarDto>>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read") { ForeignText = true };

    protected override async ValueTask<Result<IReadOnlyList<CalendarDto>>> Run(Call<None> c) =>
        (await store.ListCalendarsAsync(c.UserId, c.Ct)).Select(x => CalendarDto.From(x, c.Caller.SeesAsAi())).ToList();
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
        // only the person says what the AI may see and change, whatever way a call came
        if (c.Caller.SeesAsAi() && (c.In.AiVisibility is not null || c.In.AiEdit is not null)) return Error.Forbidden("calendar.ai_choice", "Only the person says what the AI may see and change, on the page of the calendar.");
        if (await store.FindCalendarAsync(me, c.In.Id, c.Ct) is not { } cal) return Error.NotFound();
        if (c.In.Chosen == false && !cal.IsOwn && await store.WritesWaitAsync(me, c.In.Id, c.Ct)) return CalendarNames.WritesPending;
        await store.SetCalendarFlagsAsync(me, c.In.Id, c.In.Chosen, c.In.AiVisibility, c.In.SharedWithFamily, c.In.FamilyVisibility, c.Ct, c.In.AppEdit, c.In.AiEdit);
        // un-ticking forgets what was read from the calendar, and the AI loses it too
        if (c.In.Chosen == false && !cal.IsOwn) { await store.ForgetCalendarContentAsync(me, c.In.Id, c.Ct); await store.SetCalendarFlagsAsync(me, c.In.Id, null, "none", false, null, c.Ct); }
        c.Wrote();
        return CalendarDto.From((await store.FindCalendarAsync(me, c.In.Id, c.Ct))!, c.Caller.SeesAsAi());
    }
}

/// <summary>Whether one of the person's calendars is read (the tool's own input: it has no field for what the AI may see or what the family may see).</summary>
public sealed record CalendarChooseInput(Guid Id, bool Chosen);

/// <summary>
/// The tool's way to choose whether a calendar is read. It changes that and nothing else: never what the AI may see of the calendar and never what is shared with the family (the AI must not give itself more sight, <see cref="UpdateCalendar"/> is no tool).
/// Un-ticking a calendar that is not the own one forgets what was read from it and takes it from the AI too (as the page does); ticking it reads it again with the next sync. The own calendar is always read (<c>calendar.own</c>); one of another person, or one that
/// does not exist, is not found. Execute: as <see cref="UpdateCalendar"/>.
/// </summary>
[Tool]
public sealed class ChooseCalendar(GoogleStore store) : Service<CalendarChooseInput, CalendarDto>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { Danger = Danger.Dangerous, GoesOut = false, ForeignText = true };          // un-ticking forgets what was read: it asks

    protected override async ValueTask<Result<CalendarDto>> Run(Call<CalendarChooseInput> c)
    {
        var me = c.UserId;
        if (await store.FindCalendarAsync(me, c.In.Id, c.Ct) is not { } cal) return Error.NotFound();
        if (cal.IsOwn) return Error.Conflict("calendar.own", "The own calendar is always read.");
        if (!c.In.Chosen && await store.WritesWaitAsync(me, c.In.Id, c.Ct)) return CalendarNames.WritesPending;
        await store.SetCalendarFlagsAsync(me, c.In.Id, c.In.Chosen, null, null, null, c.Ct);
        if (!c.In.Chosen) { await store.ForgetCalendarContentAsync(me, c.In.Id, c.Ct); await store.SetCalendarFlagsAsync(me, c.In.Id, null, "none", false, null, c.Ct); }
        c.Wrote();
        return CalendarDto.From((await store.FindCalendarAsync(me, c.In.Id, c.Ct))!, c.Caller.SeesAsAi());
    }
}

/// <summary>The colour of one calendar in the views: one of the ten category colours, or none (as in Google).</summary>
public sealed record CalendarColourInput(Guid Id, int? Colour);

/// <summary>Picks the colour of one of the person's calendars. Kept by the app only: nothing changes at Google (the scopes do not allow it). Another person's calendar is not found.</summary>
[NoTool("how the person's calendar looks on their own screen")]
public sealed class SetCalendarColour(GoogleStore store) : Service<CalendarColourInput, None>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override Error? Validate(CalendarColourInput input) => input.Colour is null or >= 0 and < Calendar.Views.CalendarColours.Count ? null : Error.Invalid("calendar.colour", "Unknown colour.");

    protected override async ValueTask<Result<None>> Run(Call<CalendarColourInput> c)
    {
        if (await store.SetColourAsync(c.UserId, c.In.Id, c.In.Colour, c.Ct) == 0) return Error.NotFound();
        c.Wrote();
        return new None();
    }
}

/// <summary>Shows or hides one calendar.</summary>
public sealed record CalendarShownInput(Guid Id, bool Shown);

/// <summary>
/// Shows or hides one of the person's calendars in the views, the search and the widgets. It is still read and still counts as busy for the planner, the hints and the free time. One statement, so a tick in a menu answers at once.
/// Another person's calendar is not found.
/// </summary>
[NoTool("what the person sees on their own screen")]
public sealed class SetCalendarShown : Service<CalendarShownInput, None>
{
    public override ServiceInfo Info => new(Op.Write, "plans.write");

    protected override async ValueTask<Result<None>> Run(Call<CalendarShownInput> c) =>
        await c.Tx.ExecAsync("update google_calendar set shown = $3 where user_id = $1 and id = $2", c.Ct, c.UserId, c.In.Id, c.In.Shown) == 1 ? new None() : Error.NotFound();
}

/// <summary>A calendar to make: its name and colour (none: as Google colours it).</summary>
public sealed record NewCalendarInput(string Name, int? Colour = null, Guid? AccountId = null);

/// <summary>A new name for a calendar the person made.</summary>
public sealed record RenameCalendarInput(Guid Id, string Name);

/// <summary>The rules of a calendar's name.</summary>
internal static class CalendarNames
{
    public const int Max = 100;

    public static readonly Error WritesPending = Error.Conflict("calendar.writes_pending", "Changes of this calendar are still on their way to Google. Try again in a moment.");

    public static (Validator V, string Name) Check(string? name, int? colour)
    {
        var v = new Validator();
        var clean = v.Text("name", name, Max);
        if (colour is not (null or >= 0 and < Calendar.Views.CalendarColours.Count)) v.Fail("colour", Validator.NotValid);
        return (v, clean);
    }
}

/// <summary>Makes another calendar of the person's own at Google (at most 20). Execute: it calls Google.</summary>
[NoTool("how many calendars the person has is the person's decision")]
public sealed class MakeCalendar(GoogleService google, PlanSettingsStore plan, Throttle throttle) : Service<NewCalendarInput, CalendarDto>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override Error? Validate(NewCalendarInput input) => CalendarNames.Check(input.Name, input.Colour).V.Error;

    protected override async ValueTask<Result<CalendarDto>> Run(Call<NewCalendarInput> c)
    {
        if (throttle.Check(c.UserId, "google-calendar-new", TimeSpan.FromSeconds(2)) is > 0 and var wait) return Error.TooMany(wait);
        var (_, name) = CalendarNames.Check(c.In.Name, c.In.Colour);
        var made = await google.MakeCalendarAsync(c.UserId, c.In.AccountId, name, c.In.Colour, (await plan.GetAsync(c.UserId, c.Ct)).Zone, c.Ct);
        if (!made.Ok) return made.Error!;
        c.Wrote();
        return new CalendarDto(made.Value, name, "owner", true, true, "all", false, "busy", null, "idle") { IsExtra = true, ColourChoice = c.In.Colour, Colour = c.In.Colour };
    }
}

/// <summary>Renames a calendar the person made; also at Google. The own calendar, the AI's, a read one and another person's are not found.</summary>
[NoTool("the names of the person's calendars are the person's")]
public sealed class RenameCalendar(GoogleService google) : Service<RenameCalendarInput, None>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write");

    protected override Error? Validate(RenameCalendarInput input) => CalendarNames.Check(input.Name, null).V.Error;

    protected override async ValueTask<Result<None>> Run(Call<RenameCalendarInput> c)
    {
        var done = await google.RenameCalendarAsync(c.UserId, c.In.Id, CalendarNames.Check(c.In.Name, null).Name, c.Ct);
        if (!done.Ok) return done.Error!;
        c.Wrote();
        return new None();
    }
}

/// <summary>Deletes a calendar the person made. At Google it is gone for good; the app keeps its entries in the bin for 30 days.</summary>
[NoTool("deleting a calendar cannot be undone; the person does it")]
public sealed class DeleteCalendar(GoogleService google, PlanStore plans) : Service<Guid, None>
{
    public override ServiceInfo Info => new(Op.Execute, "plans.write") { Danger = Danger.Dangerous, NoUndo = true };

    protected override async ValueTask<Result<None>> Run(Call<Guid> c)
    {
        var done = await google.DeleteCalendarAsync(Writers.By(c), c.In, c.Ct);
        if (!done.Ok) return done.Error!;
        await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Wrote();
        return new None();
    }
}

/// <summary>How many entries the app knows in one of the person's calendars (the question before a delete).</summary>
[NoTool("the question of the delete page")]
public sealed class CountCalendarEntries : Service<Guid, int>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read");

    protected override async ValueTask<Result<int>> Run(Call<Guid> c) =>
        (int)(await c.Sql.QueryAsync("select count(*) from entry where user_id = $1 and calendar_id = $2 and deleted_at is null", r => r.GetInt64(0), c.Ct, c.UserId, c.In))[0];
}

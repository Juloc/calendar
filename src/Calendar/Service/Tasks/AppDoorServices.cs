using Base.Core;
using Base.Service;
using Calendar.Entries;
using Calendar.Fixed;
using Calendar.Plans;
using Microsoft.AspNetCore.Http;

namespace Calendar.Tasks;

// The door for other apps, /api/v1 (docs/MILESTONE-4.md 5): the dates of the person behind the key. Tasks of other apps go to To-Do, not here. The door itself (the key, the limits of 120 calls a minute for a key and 10 wrong keys a
// minute for an address, 64 KiB) is the ApiDoor of Program.cs with the check of AppKeys; these are the two services of the area Door behind it, with the paths, bodies and codes of 0.x. A Door service gets no caller of the framework, so the
// person and the app come from the check (HttpContext.Items): AppDoor. An app can send dates of its own person; it can never read anything of the plan, the calendars or the
// other person and never write to Google. None of them is a tool: a door for other apps, not for the AI (TOOL-04).

/// <summary>Who stands behind the key of this request (set by the check of the door, <see cref="AppKeys.CheckAsync"/>) and whether it is over its calls of the minute.</summary>
public sealed class AppDoor(IHttpContextAccessor http)
{
    /// <summary>The caller the check identified; null when there is none (a service of the area Door runs only behind the check, so this does not happen).</summary>
    public AppCaller? Caller => http.HttpContext?.Items["caller"] as AppCaller;

    /// <summary>The key is over its calls of the minute (the check passed it on): the answer is 429 with <c>Retry-After: 60</c>, before anything of the body is looked at.</summary>
    public Error? Limited => http.HttpContext?.Items.ContainsKey("limited") == true ? Error.TooMany(60) : null;
}

/// <summary>An app sends a date (an exam, a trip), made the first time and updated after. It becomes a read-only entry of its person and never goes to Google. At most 500 dates for the app, a date at most 31 days long, 200 changes an hour for the key.</summary>
[NoTool("a door for other apps, not a tool")]
[ServiceEndpoint("PUT", "/api/v1/dates/{reference}")]
public sealed class UpdateDateV1(AppKeys keys, AppDoor door) : Service<PutDateV1Input, AppDateAck>
{
    public override ServiceInfo Info => ServiceInfo.Door(Op.Write);

    protected override Error? Validate(PutDateV1Input input) => door.Limited ?? AppDoorRules.Reference(input.Reference) ?? AppDoorRules.DateCheck(input).V.Error;

    protected override async ValueTask<Result<AppDateAck>> Run(Call<PutDateV1Input> c)
    {
        if (door.Caller is not { } who) return Error.Unauthorized();
        var (_, title, start, end, allDay) = AppDoorRules.DateCheck(c.In);
        if (keys.ChangeLimited(who.KeyId)) return Error.TooMany(3600);
        var source = await AppDates.SourceAsync(c.Tx, who.UserId, who.App, c.Ct);
        var zone = (await c.Tx.QueryAsync(PlanSettingsStore.ZoneSql, r => r.GetString(0), c.Ct, who.UserId)).FirstOrDefault() ?? PlanSettingsStore.DefaultZone;
        if (!await AppDates.UpsertAsync(c.Tx, who.UserId, source, zone, c.In.Reference!, title, start, end, allDay, c.Ct)) return Error.Conflict("date.too_many", "That is enough dates.");
        return new AppDateAck(c.In.Reference!);
    }
}

/// <summary>An app takes a date it sent back. 200 changes an hour for the key.</summary>
[NoTool("a door for other apps, not a tool")]
[ServiceEndpoint("DELETE", "/api/v1/dates/{reference}")]
public sealed class DeleteDateV1(AppKeys keys, AppDoor door) : Service<AppRefInput, None>
{
    public override ServiceInfo Info => ServiceInfo.Door(Op.Write) with { Danger = Danger.Dangerous };

    protected override Error? Validate(AppRefInput input) => door.Limited;

    protected override async ValueTask<Result<None>> Run(Call<AppRefInput> c)
    {
        if (door.Caller is not { } who) return Error.Unauthorized();
        if (keys.ChangeLimited(who.KeyId)) return Error.TooMany(3600);
        return await AppDates.DeleteAsync(c.Tx, who.UserId, who.App, c.In.Reference!, c.Ct) ? new None() : Error.NotFound();
    }
}

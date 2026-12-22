using Calendar.Services;
using Base.Core;
using Base.Service;
using Calendar.Plans;

namespace Calendar.Tasks;

// The keys of other apps (work package 4 of docs/migration-1.0.md; the page "app keys" is package 6). A key is a right: whoever holds it may send tasks and dates of the person, so no key service is a tool. Only the hash of the secret is
// stored (SHA-256, compared in constant time by the check of the door, Logic/Tasks/AppKeys.cs: unchanged); the key itself is shown once, when it is made.

/// <summary>Which app the key is for (2 to 31 characters: a to z, digits, dash; one key per app and person) and, optionally, the area a task of that app lands in when it names none.</summary>
public sealed record AppKeyInput(string? App, string? AreaId);

/// <summary>A key as the person sees it: never the secret, never its hash.</summary>
public sealed record AppKeyView(Guid Id, string App, Guid? AreaId, DateTimeOffset? LastUsedAt, DateTimeOffset CreatedAt, int CallsToday);

/// <summary>A new key: <c>Key</c> is shown now and never again.</summary>
public sealed record NewAppKey(Guid Id, string App, string Key);

/// <summary>A key to delete; with <c>WithData</c> also the tasks and dates that app sent, and the blocks of those tasks.</summary>
public sealed record DeleteAppKeyInput(Guid Id, bool? WithData = null);

/// <summary>The person's keys for other apps: the app, whether it is on, its default area, when it was last used and how many calls it made today.</summary>
[NoTool("keys are rights")]
public sealed class ReadAppKeys : Service<None, IReadOnlyList<AppKeyView>>
{
    public override ServiceInfo Info => new(Op.Read, "keys.read");

    protected override async ValueTask<Result<IReadOnlyList<AppKeyView>>> Run(Call<None> c) =>
        (await c.Sql.QueryAsync(AppKeys.ListSql, AppKeys.Read, c.Ct, c.UserId)).Select(k => new AppKeyView(k.Id, k.App, k.AreaId, k.LastUsedAt, k.CreatedAt, k.Calls)).ToList();
}

/// <summary>
/// Makes a key for an app of the person (at most <see cref="AppKeys.MaxKeysPerPerson"/>; one per app). The answer holds the key, the only time it is shown. An area is taken only when it is the person's own. Execute: the secret and its hash
/// are made and stored by <see cref="AppKeys.CreateAsync"/> in one statement of its own (the same code as in 0.x).
/// </summary>
[NoTool("keys are rights")]
public sealed class AddAppKey(AppKeys keys, TaskStore tasks) : Service<AppKeyInput, NewAppKey>
{
    public override ServiceInfo Info => new(Op.Execute, "keys.write") { Secret = true };

    protected override Error? Validate(AppKeyInput input) => Check(input).V.Error;

    private static (Validator V, string App, Guid? Area) Check(AppKeyInput b)
    {
        var v = new Validator();
        var name = v.Text("app", b.App, 31, 2);
        if (v.Ok && !AppKeys.AppOk(name)) v.Fail("app", Validator.NotValid);
        Guid? area = null;
        if (!string.IsNullOrEmpty(b.AreaId)) { if (Guid.TryParse(b.AreaId, out var g)) area = g; else v.Fail("areaId", Validator.NotValid); }
        return (v, name, area);
    }

    protected override async ValueTask<Result<NewAppKey>> Run(Call<AppKeyInput> c)
    {
        var (_, name, area) = Check(c.In);
        if (area is { } a && !await tasks.OwnsAreaAsync(c.UserId, a, c.Ct)) return TaskRules.NotYourArea();
        if (await keys.CountAsync(c.UserId, c.Ct) >= AppKeys.MaxKeysPerPerson) return Error.Conflict("appkey.too_many", "That is enough keys.");
        if (await keys.CreateAsync(c.UserId, name, area, c.Ct) is not { } k) return Error.Conflict("appkey.exists", "This app has a key already.");
        c.Wrote();
        return new NewAppKey(k.Id, name, k.Key);                  // the key is shown only now
    }
}

/// <summary>
/// Deletes a key: the app can send nothing any more. With <c>WithData</c> what the app sent goes with it, and so do the blocks of those tasks (they would stay for ever at Google otherwise). One of another person, or one that does not exist,
/// is not found. stopgap: Execute, because the removal of the blocks is a run of the planner in a transaction of its own (see the note at the top of Service/Plans/PlanServices.cs).
/// </summary>
[NoTool("keys are rights")]
public sealed class DeleteAppKey(AppKeys keys, TaskStore tasks, PlanStore plans, PlanService service) : Service<DeleteAppKeyInput, None>
{
    public override ServiceInfo Info => new(Op.Execute, "keys.write") { Danger = Danger.Dangerous };

    protected override async ValueTask<Result<None>> Run(Call<DeleteAppKeyInput> c)
    {
        if ((await keys.ListAsync(c.UserId, c.Ct)).FirstOrDefault(k => k.Id == c.In.Id) is not { } key) return Error.NotFound();
        var withData = c.In.WithData == true;
        if (withData) await service.RemoveOwnersAsync(c.UserId, await tasks.AppTaskIdsAsync(c.UserId, key.App, c.Ct), c.Ct, c.Caller.SeesAsAi() ? "ai" : "person");
        await keys.DeleteAsync(c.UserId, c.In.Id, withData, c.Ct);
        if (withData) await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Wrote();
        return new None();
    }
}

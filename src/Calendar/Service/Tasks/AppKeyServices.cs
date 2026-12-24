using Base.Core;
using Base.Service;
using Calendar.Plans;

namespace Calendar.Tasks;

// The keys of other apps (work package 4 of docs/migration-1.0.md; the page "app keys" is package 6). A key is a right: whoever holds it may send dates of the person, so no key service is a tool. Only the hash of the secret is
// stored (SHA-256, compared in constant time by the check of the door, Logic/Tasks/AppKeys.cs: unchanged); the key itself is shown once, when it is made.

/// <summary>Which app the key is for (2 to 31 characters: a to z, digits, dash; one key per app and person).</summary>
public sealed record AppKeyInput(string? App);

/// <summary>A key as the person sees it: never the secret, never its hash.</summary>
public sealed record AppKeyView(Guid Id, string App, DateTimeOffset? LastUsedAt, DateTimeOffset CreatedAt, int CallsToday);

/// <summary>A new key: <c>Key</c> is shown now and never again.</summary>
public sealed record NewAppKey(Guid Id, string App, string Key);

/// <summary>A key to delete; with <c>WithData</c> also the dates that app sent.</summary>
public sealed record DeleteAppKeyInput(Guid Id, bool? WithData = null);

/// <summary>The person's keys for other apps: the app, whether it is on, when it was last used and how many calls it made today.</summary>
[NoTool("keys are rights")]
public sealed class ReadAppKeys : Service<None, IReadOnlyList<AppKeyView>>
{
    public override ServiceInfo Info => new(Op.Read, "keys.read");

    protected override async ValueTask<Result<IReadOnlyList<AppKeyView>>> Run(Call<None> c) =>
        (await c.Sql.QueryAsync(AppKeys.ListSql, AppKeys.Read, c.Ct, c.UserId)).Select(k => new AppKeyView(k.Id, k.App, k.LastUsedAt, k.CreatedAt, k.Calls)).ToList();
}

/// <summary>
/// Makes a key for an app of the person (at most <see cref="AppKeys.MaxKeysPerPerson"/>; one per app). The answer holds the key, the only time it is shown. Execute: the secret and its hash
/// are made and stored by <see cref="AppKeys.CreateAsync"/> in one statement of its own (the same code as in 0.x).
/// </summary>
[NoTool("keys are rights")]
public sealed class AddAppKey(AppKeys keys) : Service<AppKeyInput, NewAppKey>
{
    public override ServiceInfo Info => new(Op.Execute, "keys.write") { Secret = true };

    protected override Error? Validate(AppKeyInput input) => Check(input).V.Error;

    private static (Validator V, string App) Check(AppKeyInput b)
    {
        var v = new Validator();
        var name = v.Text("app", b.App, 31, 2);
        if (v.Ok && !AppKeys.AppOk(name)) v.Fail("app", Validator.NotValid);
        return (v, name);
    }

    protected override async ValueTask<Result<NewAppKey>> Run(Call<AppKeyInput> c)
    {
        var (_, name) = Check(c.In);
        if (await keys.CountAsync(c.UserId, c.Ct) >= AppKeys.MaxKeysPerPerson) return Error.Conflict("appkey.too_many", "That is enough keys.");
        if (await keys.CreateAsync(c.UserId, name, c.Ct) is not { } k) return Error.Conflict("appkey.exists", "This app has a key already.");
        c.Wrote();
        return new NewAppKey(k.Id, name, k.Key);                  // the key is shown only now
    }
}

/// <summary>
/// Deletes a key: the app can send nothing any more. With <c>WithData</c> the dates the app sent go with it. One of another person, or one that does not exist, is not found.
/// </summary>
[NoTool("keys are rights")]
public sealed class DeleteAppKey(AppKeys keys, PlanStore plans) : Service<DeleteAppKeyInput, None>
{
    public override ServiceInfo Info => new(Op.Execute, "keys.write") { Danger = Danger.Dangerous };

    protected override async ValueTask<Result<None>> Run(Call<DeleteAppKeyInput> c)
    {
        var withData = c.In.WithData == true;
        if (!await keys.DeleteAsync(c.UserId, c.In.Id, withData, c.Ct)) return Error.NotFound();
        if (withData) await plans.MarkDirtyAsync(c.UserId, c.Ct);
        c.Wrote();
        return new None();
    }
}

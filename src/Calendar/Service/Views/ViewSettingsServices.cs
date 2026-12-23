using Base.Core;
using Base.Service;
using Calendar.Entries;
using Calendar.Views;

namespace Calendar.Services;

/// <summary>What the calendar page needs before it reads entries: the person's day window and zone, and their view choices.</summary>
public sealed record ViewSetup(PlanSettings Plan, ViewSettings View);

/// <summary>The person's plan settings and view choices in one trip.</summary>
[NoTool("how the calendar looks on the person's own screen")]
public sealed class ReadViewSetup : Service<None, ViewSetup>
{
    public override ServiceInfo Info => new(Op.Read, "plans.read");

    protected override async ValueTask<Result<ViewSetup>> Run(Call<None> c)
    {
        var (plan, view) = (await c.Sql.QueryAsync(ViewSettingsStore.ReadSql, ViewSettingsStore.Read, c.Ct, c.UserId))[0];
        return new ViewSetup(plan, view);
    }
}

/// <summary>One or more view choices; what is left out stays as it is.</summary>
public sealed record ViewChoiceInput(bool? Weekend = null, int? Days = null, bool? Done = null);

/// <summary>Saves the person's view choices. Days is 2 to 7.</summary>
[NoTool("how the calendar looks on the person's own screen")]
public sealed class SetViewSettings : Service<ViewChoiceInput, None>
{
    public override ServiceInfo Info => new(Op.Write, "plans.read");

    protected override Error? Validate(ViewChoiceInput input)
    {
        var v = new Validator();
        if (input.Days is < ViewSettings.MinDays or > ViewSettings.MaxDays) v.Fail("days", Validator.NotValid);
        return v.Error;
    }

    protected override async ValueTask<Result<None>> Run(Call<ViewChoiceInput> c)
    {
        await c.Tx.ExecAsync(ViewSettingsStore.SetSql, c.Ct, c.UserId, c.In.Weekend, c.In.Days, c.In.Done);
        return new None();
    }
}

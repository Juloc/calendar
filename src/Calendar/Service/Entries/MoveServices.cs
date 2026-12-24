using Base.Core;
using Base.Service;

namespace Calendar.Services;

/// <summary>Which journal rows to look for: those after <c>After</c> of these entries of the person.</summary>
public sealed record StepsInput(long After, Guid[] Entries);

/// <summary><c>Last</c>: the newest journal row of the person (0: none). <c>Ids</c>: the rows of <see cref="StepsInput"/> that taking a move back needs, newest first.</summary>
public sealed record Steps(long Last, IReadOnlyList<long> Ids);

/// <summary>
/// What a write just put into the journal, so the toast of a drag can take exactly that back with <see cref="UndoChange"/>. A split of a series of the app is two rows and one step: one of them is enough. Every statement names the
/// person (DATA-03).
/// </summary>
[NoTool("the Undo of the toast after a drag")]
public sealed class ReadSteps : Service<StepsInput, Steps>
{
    public override ServiceInfo Info => new(Op.Read, "entries.read");

    protected override async ValueTask<Result<Steps>> Run(Call<StepsInput> c)
    {
        var last = (await c.Sql.QueryAsync("select coalesce(max(id), 0) from entry_change where user_id = $1", r => r.GetInt64(0), c.Ct, c.UserId))[0];
        if (c.In.Entries.Length == 0) return new Steps(last, []);
        var rows = await c.Sql.QueryAsync("select id, coalesce(google->>'kind', '') from entry_change where user_id = $1 and id > $2 and entry_id = any($3) and undoes is null order by id desc limit 8",
            r => (Id: r.GetInt64(0), Kind: r.GetString(1)), c.Ct, c.UserId, c.In.After, c.In.Entries);
        var split = rows.FirstOrDefault(r => r.Kind.StartsWith("split", StringComparison.Ordinal));
        return new Steps(last, split.Id != 0 ? [split.Id] : [.. rows.Select(r => r.Id)]);
    }
}

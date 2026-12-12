using Base.Accounts;
using Base.Data;
using Npgsql;

namespace Calendar.TodoLine;

/// <summary>
/// The one lookup of the connection to To-Do, shared by the sync worker and the entry sheet: the connection of another app that holds the scope <c>plan</c> (the newest one), with its key. The key goes only to that connection's own address
/// (<see cref="AppConnection.Base"/>).
/// </summary>
public sealed class TodoLink(NpgsqlDataSource db, AppConnections connections)
{
    public const string Scope = "plan";

    /// <returns>The connection with the key; null when there is none (or it lost the scope).</returns>
    public async Task<AppConnection?> FindAsync(CancellationToken ct)
    {
        var rows = await db.QueryAsync(AppConnectionStore.ListSql, AppConnectionStore.Read, ct);
        var row = rows.FirstOrDefault(r => r.Kind == ConnectionKind.App && r.Scopes.Contains(Scope));
        return row is null ? null : await connections.GetAsync(row.Origin, ct);
    }
}

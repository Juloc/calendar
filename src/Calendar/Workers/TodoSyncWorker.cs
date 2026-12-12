using Base.Accounts;
using Base.Data;
using Microsoft.Extensions.Hosting;
using Npgsql;

namespace Calendar.TodoLine;

/// <summary>
/// Every five minutes, while this app is connected to a To-Do (the administrator's "Another app" connect at <c>/settings/connect</c> with the scope <c>plan</c>): reads To-Do's open items with a due day through its door and keeps them as a copy, so the
/// pages can show them as a small line on their day. The first read, and a read after the cursor is too old or the origin changed, is a full one and replaces the copy; later reads bring only what changed. The key is the base's
/// (<see cref="AppConnections"/>) and goes only to the connection's own address. A person is matched by <c>users.hub_sub</c>; people who do not sign in through the hub get nothing. Without such a connection (or when it lost the scope) the copy is removed.
/// Nothing but a fixed code is logged: never the other side's words, a title or the key.
/// </summary>
public sealed class TodoSyncWorker(NpgsqlDataSource db, AppConnections connections, TodoClient client, TodoStore store, ILogger<TodoSyncWorker> log) : BackgroundService
{
    public const string Scope = "plan";
    public static readonly TimeSpan Every = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(20), stop); } catch (OperationCanceledException) { return; }
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnceAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogError("To-Do sync round failed: {Type}", e.GetType().Name); }
            try { await Task.Delay(Every, stop); } catch (OperationCanceledException) { return; }
        }
    }

    /// <returns><c>none</c> (no connection with the scope), <c>ok</c>, or the fixed code of the failure.</returns>
    public async Task<string> RunOnceAsync(CancellationToken ct)
    {
        var link = await FindAsync(ct);
        if (link is null)
        {
            if (await store.CursorAsync(ct) is not null) await store.ClearAsync(ct);
            return "none";
        }
        var saved = await store.CursorAsync(ct);
        string? since = saved is { } s && string.Equals(s.Origin, link.Origin, StringComparison.OrdinalIgnoreCase) ? s.Cursor : null;
        var (batch, failure) = await client.ReadAsync(link, since, ct);
        if (failure == TodoFailure.Expired && since is not null) (batch, failure) = await client.ReadAsync(link, null, ct);       // "read all again"
        if (batch is null)
        {
            log.LogWarning("To-Do read failed: {Code}", failure.ToString());
            return failure.ToString();
        }
        var people = await store.PeopleAsync(batch.Touched.Select(t => t.Sub).Concat(batch.Open.Select(i => i.Sub)), ct);
        await store.ApplyAsync(link.Origin, batch, people, ct);
        if (batch.Skipped > 0 || batch.Cut) log.LogInformation("To-Do read: {Skipped} rows skipped, cut {Cut}", batch.Skipped, batch.Cut);
        return "ok";
    }

    /// <summary>The connection of another app that holds the scope <c>plan</c> (the newest one), with its key; null when there is none.</summary>
    private async Task<AppConnection?> FindAsync(CancellationToken ct)
    {
        var rows = await db.QueryAsync(AppConnectionStore.ListSql, AppConnectionStore.Read, ct);
        var row = rows.FirstOrDefault(r => r.Kind == ConnectionKind.App && r.Scopes.Contains(Scope));
        return row is null ? null : await connections.GetAsync(row.Origin, ct);
    }
}

using Base.Core;
using Calendar.Google;

namespace Calendar.Tasks;

// The one-time read-in of Google Tasks (GET only). It needs the person's Google token, so it waits for work package 7 (base 1.5's connection) and no service calls it yet.

public sealed class TaskImportService(GoogleStore store, GoogleTokens tokens, GoogleClient client, TaskImportStore imports)
{
    /// <summary>Reads the lists and tasks (GET only). Needs the tasks scope on the stored grant.</summary>
    public async Task<Result<(int Read, int New)>> RunAsync(Guid userId, bool includeCompleted, CancellationToken ct)
    {
        var conn = await store.GetConnectionAsync(userId, ct);
        if (conn is not { Status: "connected" } || !GoogleScopes.HasTasks(conn.Scopes)) return Error.Conflict("tasks.no_permission", "The permission to read tasks has not been given.");
        var token = await tokens.AccessAsync(userId, ct);
        if (token is null) return Error.Conflict("google.not_connected", "Google is not connected.");
        try
        {
            int read = 0, added = 0;
            foreach (var (id, title) in await client.ListTaskListsAsync(token, ct))
            {
                if (read >= TaskImportStore.MaxPerImport) break;
                var tasks = await client.ListTasksAsync(token, id, includeCompleted, TaskImportStore.MaxPerImport - read, ct);
                read += tasks.Count;
                added += await imports.AddAsync(userId, id, title, tasks.Where(t => includeCompleted || !t.Completed), ct);
            }
            return (read, added);
        }
        catch (GoogleException e) { return e.Failure is GoogleFailure.RateLimited ? Error.TooMany(60) : e.Failure is GoogleFailure.Forbidden ? Error.Forbidden("google.refused", "Google refused the request.") : Error.Conflict("google.unreachable", "Google is not reachable."); }
    }
}

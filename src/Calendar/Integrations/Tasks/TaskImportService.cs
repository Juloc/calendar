using Base.Core;
using Calendar.Google;

namespace Calendar.Tasks;

// The one-time read-in of Google Tasks (GET only). No service calls it: it waits for the todo app (docs/DECISIONS.md), and the app does not ask Google for the tasks scope any more (the base refuses a grant with other scopes
// than the provider's), so on a connection made by the app it answers "no permission". The token is the base's, through GoogleAccess.

public sealed class TaskImportService(GoogleStore store, GoogleAccess access, GoogleClient client, TaskImportStore imports)
{
    /// <summary>Reads the lists and tasks (GET only). Needs the tasks scope on the stored grant.</summary>
    public async Task<Result<(int Read, int New)>> RunAsync(Guid userId, bool includeCompleted, CancellationToken ct)
    {
        var conn = await store.GetConnectionAsync(userId, ct);
        if (conn is not { Status: "connected" } || !GoogleScopes.HasTasks(conn.Scopes)) return Error.Conflict("tasks.no_permission", "The permission to read tasks has not been given.");
        try
        {
            int read = 0, added = 0;
            foreach (var (id, title) in await access.RunAsync(userId, token => client.ListTaskListsAsync(token, ct), ct))
            {
                if (read >= TaskImportStore.MaxPerImport) break;
                var tasks = await access.RunAsync(userId, token => client.ListTasksAsync(token, id, includeCompleted, TaskImportStore.MaxPerImport - read, ct), ct);
                read += tasks.Count;
                added += await imports.AddAsync(userId, id, title, tasks.Where(t => includeCompleted || !t.Completed), ct);
            }
            return (read, added);
        }
        catch (GoogleException e) { return e.Failure is GoogleFailure.NotConnected ? Error.Conflict("google.not_connected", "Google is not connected.") : e.Failure is GoogleFailure.RateLimited ? Error.TooMany(60) : e.Failure is GoogleFailure.Forbidden ? Error.Forbidden("google.refused", "Google refused the request.") : Error.Conflict("google.unreachable", "Google is not reachable."); }
    }
}

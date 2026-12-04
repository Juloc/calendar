using Base.Core;
using Base.Web;
using Base.Web.Auth;
using Calendar.Google;
using Calendar.Plans;

namespace Calendar.Tasks;

// What is left of the 0.x read-in endpoints for work package 7 (Google on base 1.5): the two that need the person's Google token. Everything else of the import (state, list, skip, accept, accept all, propose) is a service now
// (Service/Tasks/ImportServices.cs); the store is Data/Tasks/TaskImportStore.cs and the read itself Integrations/Tasks/TaskImportService.cs.
//   POST /api/tasks/import/start  asks for the second consent (the permission to read Google Tasks)
//   POST /api/tasks/import/run    reads the lists and tasks (one read per 30 seconds per person; Integrations/Tasks/TaskImportService.RunAsync)
internal static class TaskImportApi
{
    public static void MapTaskImport(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/tasks/import/start", async (HttpContext ctx, GoogleService google, CancellationToken ct) =>
        {
            var r = await google.StartAsync(ctx.Person().UserId, ctx.Person().Hash, GoogleApi.RedirectUri(ctx.Request), ct, forTasks: true);
            if (!r.Ok) return r.Error!.ToHttp();
            ctx.Response.Cookies.Append(GoogleApi.FlowCookieName(ctx.Request), r.Value.State, new CookieOptions { HttpOnly = true, SameSite = SameSiteMode.Lax, Secure = ctx.Request.IsHttps, MaxAge = TimeSpan.FromMinutes(10), Path = "/" });
            return Results.Ok(new { url = r.Value.Url });
        });

        app.MapPost("/api/tasks/import/run", async (ImportRequest body, HttpContext ctx, TaskImportService service, Throttle throttle, CancellationToken ct) =>
        {
            var me = ctx.Person().UserId;
            if (throttle.Check(me, "tasks-import", TimeSpan.FromSeconds(30)) is > 0 and var wait) return Error.TooMany(wait).ToHttp();
            var r = await service.RunAsync(me, body.IncludeCompleted ?? false, ct);
            return r.Ok ? Results.Ok(new { read = r.Value.Read, added = r.Value.New }) : r.Error!.ToHttp();
        });
    }
}

public sealed record ImportRequest(bool? IncludeCompleted);

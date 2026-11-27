using System.Net;
using System.Text.Json;
using Base.Data;
using Calendar.Google;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>The one-time read-in of Google Tasks: the second consent, reading only, idempotent, only a person's own, and the path to a task.</summary>
public class TaskImportTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public GoogleStandIn Google => App.Google;
    }

    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.AdminAsync(app, "anna");
        var ben = await TestPeople.MemberAsync(app, anna.Cookie.Split('=')[0], "ben");
        await anna.Put("/api/google/client", new { clientId = GoogleStandIn.ClientId, clientSecret = GoogleStandIn.ClientSecret });
        Assert.Equal("ok", await anna.ConnectAsync());
        return new World(db, app, anna, ben);
    }

    private static async Task<List<JsonElement>> Rows(Person p, string? state = null) =>
        (await p.Get("/api/tasks/import" + (state is null ? "" : "?state=" + state))).Body.GetProperty("items").EnumerateArray().ToList();

    [Fact]
    public async Task The_permission_is_asked_in_a_second_consent_for_the_same_account_and_read_only()
    {
        await using var w = await StartAsync();
        var st = (await w.Anna.Get("/api/tasks/import/state")).Body;
        Assert.True(st.GetProperty("connected").GetBoolean());
        Assert.False(st.GetProperty("hasPermission").GetBoolean());
        var none = await w.Anna.Post("/api/tasks/import/run", new { });
        Assert.Equal(HttpStatusCode.Conflict, none.Status);
        Assert.Equal("tasks.no_permission", none.Body.GetProperty("error").GetString());

        // another Google account in the second consent is refused and its token revoked
        Assert.Equal("google.other_account", await w.Anna.ConnectTasksAsync(email: "ben@example.com"));
        Assert.Equal(0, w.Google.RefreshTokenCount("ben@example.com"));
        Assert.False((await w.Anna.Get("/api/tasks/import/state")).Body.GetProperty("hasPermission").GetBoolean());

        Assert.Equal("ok", await w.Anna.ConnectTasksAsync());
        Assert.True((await w.Anna.Get("/api/tasks/import/state")).Body.GetProperty("hasPermission").GetBoolean());
        var scopes = await w.Db.Data.ScalarAsync<string>("select scopes from google_connection where user_id = $1", Ct, w.Anna.Id);
        Assert.Contains(GoogleScopes.TasksRead, scopes);
        Assert.All(GoogleScopes.Wanted, s => Assert.Contains(s, scopes));                                                  // the first three are still there
        Assert.Single((await w.Anna.Get("/api/calendars")).Body.EnumerateArray(), c => c.GetProperty("isOwn").GetBoolean());   // nothing about the calendars changed
        // the other person has nothing to do with it
        Assert.Equal("google.not_connected", await w.Ben.ConnectTasksAsync());
    }

    [Fact]
    public async Task A_failed_second_consent_never_ends_the_calendar_connection_or_somebody_elses()
    {
        await using var w = await StartAsync();
        var annaToken = w.Google.RefreshTokens("anna@example.com").Single();
        // the tick for the tasks permission was removed: the calendar connection must survive (the new token is dropped here, not revoked at Google)
        Assert.Equal("tasks.scope_missing", await w.Anna.ConnectTasksAsync(scopes: []));
        Assert.Contains(annaToken, w.Google.RefreshTokens("anna@example.com"));
        Assert.Equal("connected", (await w.Anna.Get("/api/google/status")).Body.GetProperty("status").GetString());
        Assert.Equal("ok", await w.Anna.ConnectTasksAsync());                                                               // and the real thing still works afterwards
        // Ben is connected with his own account; the device has his account active when Anna gives the permission
        Assert.Equal("ok", await w.Ben.ConnectAsync());
        var benToken = w.Google.RefreshTokens("ben@example.com").Single();
        Assert.Equal("google.other_account", await w.Anna.ConnectTasksAsync(email: "ben@example.com"));
        Assert.Contains(benToken, w.Google.RefreshTokens("ben@example.com"));                                              // Ben's grant was not revoked
        Assert.Equal("connected", (await w.Ben.Get("/api/google/status")).Body.GetProperty("status").GetString());
        // a connect with an account that is already somebody else's does not revoke that person's grant either
        Assert.Equal("google.account_in_use", await w.Anna.ConnectAsync(email: "ben@example.com"));
        Assert.Contains(benToken, w.Google.RefreshTokens("ben@example.com"));
        // a token that holds nothing but the tasks permission is revoked (nothing else depends on it)
        Assert.Equal("google.other_account", await w.Anna.ConnectTasksAsync(email: "cara@example.com"));
        Assert.Empty(w.Google.RefreshTokens("cara@example.com"));
    }

    [Fact]
    public async Task Reading_is_once_idempotent_and_only_ever_a_GET()
    {
        await using var w = await StartAsync();
        Assert.Equal("ok", await w.Anna.ConnectTasksAsync());
        var run = await w.Anna.Post("/api/tasks/import/run", new { });
        Assert.Equal(HttpStatusCode.OK, run.Status);
        Assert.Equal(4, run.Body.GetProperty("added").GetInt32());                                                         // the finished one is not read by default
        var rows = await Rows(w.Anna);
        Assert.Equal(4, rows.Count);
        Assert.All(rows, r => Assert.Equal("new", r.GetProperty("state").GetString()));
        Assert.Contains(rows, r => r.GetProperty("title").GetString() == "Fix the leaking tap (example)" && r.GetProperty("listTitle").GetString() == "House" && r.GetProperty("dueOn").ValueKind == JsonValueKind.String);

        var service = w.App.Services.GetRequiredService<Calendar.Tasks.TaskImportService>();                                // the button is throttled, the service is not
        Assert.Equal(0, (await service.RunAsync(w.Anna.Id, false, Ct)).Value.New);                                           // a second read makes no doubles
        w.Google.AddTask("anna@example.com", "House", "t9", "A new one (example)");
        Assert.Equal(2, (await service.RunAsync(w.Anna.Id, true, Ct)).Value.New);                                           // the finished one and the new one
        Assert.Equal(0, w.Google.TaskWrites);
        Assert.All(w.Google.Requests.Where(r => r.Contains("/tasks/v1")), r => Assert.StartsWith("GET", r));
        Assert.Equal(HttpStatusCode.TooManyRequests, (await w.Anna.Post("/api/tasks/import/run", new { })).Status);      // throttled
        Assert.Empty(await Rows(w.Ben));                                                                                    // private
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from task", Ct));                              // nothing is a task before it is accepted
    }

    [Fact]
    public void The_client_has_no_way_to_write_to_Google_Tasks()
    {
        var root = Path.Combine(AppContext.BaseDirectory);
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent) if (File.Exists(Path.Combine(d.FullName, "Calendar.slnx"))) root = d.FullName;
        var text = File.ReadAllText(Path.Combine(root, "src", "Calendar", "Google", "GoogleClient.cs"));
        var a = text.IndexOf("Google Tasks: reads only", StringComparison.Ordinal);
        var b = text.IndexOf("writes (see the class remark)", StringComparison.Ordinal);
        var section = text[a..b];
        Assert.Contains("HttpMethod.Get", section);
        foreach (var verb in new[] { "HttpMethod.Post", "HttpMethod.Put", "HttpMethod.Delete", "HttpMethod.Patch", "WriteAsync" }) Assert.DoesNotContain(verb, section);
        var wide = GoogleScopes.Compare(string.Join(' ', GoogleScopes.Wanted) + " " + GoogleScopes.TasksRead + " https://www.googleapis.com/auth/tasks");   // the writing tasks scope is still refused
        Assert.Equal(["https://www.googleapis.com/auth/tasks"], wide.Extra);
        var fine = GoogleScopes.Compare(string.Join(' ', GoogleScopes.Wanted) + " " + GoogleScopes.TasksRead);
        Assert.Empty(fine.Missing); Assert.Empty(fine.Extra);
    }

    [Fact]
    public async Task Only_the_persons_accept_makes_a_task_and_the_person_may_change_it_or_refuse()
    {
        await using var w = await StartAsync();
        await w.Anna.ConnectTasksAsync();
        await w.Anna.Post("/api/tasks/import/run", new { });
        var rows = await Rows(w.Anna);
        string Id(string title) => rows.Single(r => r.GetProperty("title").GetString() == title).GetProperty("id").GetString()!;
        var tap = Id("Fix the leaking tap (example)");

        var ok = await w.Anna.Post($"/api/tasks/import/{tap}/accept", new { minutes = 45, areaName = "House", priority = 1 });     // the area is new: the accept makes it
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        Assert.Equal("google_tasks", ok.Body.GetProperty("source").GetString());
        Assert.Equal(45, ok.Body.GetProperty("minutes").GetInt32());
        Assert.Equal("washer is in the drawer", ok.Body.GetProperty("note").GetString());
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from area where lower(name) = 'house'", Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await w.Anna.Post($"/api/tasks/import/{tap}/accept", new { minutes = 45 })).Status);   // once
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Post($"/api/tasks/import/{Id("Book a check-up (example)")}/accept", new { minutes = 20 })).Status);   // not Ben's
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Post($"/api/tasks/import/{Id("Book a check-up (example)")}/skip")).Status);

        var benArea = (await w.Ben.Post("/api/areas", new { name = "Health" })).Body.GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post($"/api/tasks/import/{Id("Book a check-up (example)")}/accept", new { minutes = 20, areaId = benArea })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post($"/api/tasks/import/{Id("Book a check-up (example)")}/accept", new { minutes = 1 })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Post($"/api/tasks/import/{Id("something odd 3 h (example)")}/skip")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Anna.Post($"/api/tasks/import/{Id("something odd 3 h (example)")}/skip")).Status);
        Assert.Equal(2, (await Rows(w.Anna, "new")).Count);
        Assert.Single(await Rows(w.Anna, "accepted"));
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from task", Ct));                                     // only the one that was accepted
        var all = await w.Anna.Post("/api/tasks/import/accept-all");
        Assert.Equal(0, all.Body.GetProperty("made").GetInt32());                                                               // nothing was proposed: nothing is accepted for the person
    }

    [Fact]
    public async Task Giving_the_permission_up_again_keeps_what_was_read()
    {
        await using var w = await StartAsync();
        await w.Anna.ConnectTasksAsync();
        await w.Anna.Post("/api/tasks/import/run", new { });
        await w.Anna.Post("/api/google/disconnect", new { deleteOwnCalendar = false });                                          // the way to narrow a token: disconnect ...
        Assert.Equal("ok", await w.Anna.ConnectAsync());                                                                         // ... and connect with the first three only
        Assert.DoesNotContain(GoogleScopes.TasksRead, await w.Db.Data.ScalarAsync<string>("select scopes from google_connection where user_id = $1", Ct, w.Anna.Id));
        Assert.False((await w.Anna.Get("/api/tasks/import/state")).Body.GetProperty("hasPermission").GetBoolean());
        Assert.Equal(4, (await Rows(w.Anna)).Count);                                                                             // what was read stays
        var again = await w.App.Services.GetRequiredService<Calendar.Tasks.TaskImportService>().RunAsync(w.Anna.Id, false, Ct);
        Assert.Equal("tasks.no_permission", again.Error!.Code);
    }
}

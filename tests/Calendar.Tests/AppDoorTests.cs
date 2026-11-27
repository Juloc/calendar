using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Base.Data;
using Calendar.Google;

namespace Calendar.Tests;

/// <summary>The small interface other apps deliver through: the key check, what an app can and cannot do, limits.</summary>
public class AppDoorTests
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
        return new World(db, app, anna, ben);
    }

    private static async Task<string> KeyFor(Person p, string app = "notes", string? areaId = null)
    {
        var r = await p.Post("/api/app-keys", new { app, areaId });
        Assert.Equal(HttpStatusCode.OK, r.Status);
        return r.Body.GetProperty("key").GetString()!;
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> V1(World w, HttpMethod method, string path, string? key, object? body = null, string? remote = null)
    {
        var http = w.App.Http();
        var req = new HttpRequestMessage(method, "/api/v1" + path);                              // no cookie, no X-Base, no Origin: a program, not a browser
        if (key is not null) req.Headers.Add("Authorization", "Bearer " + key);
        if (remote is not null) req.Headers.Add("X-Test-Remote", remote);
        if (body is not null) req.Content = JsonContent.Create(body);
        var res = await http.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        return (res.StatusCode, string.IsNullOrEmpty(text) ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static object Task_(string title = "Hand in the essay (example)", int minutes = 90, string? due = "2026-12-18", string? area = null) => new { title, minutes, dueOn = due, areaName = area };

    [Fact]
    public async Task A_key_is_checked_strictly_and_a_deleted_key_stops_working()
    {
        await using var w = await StartAsync();
        var key = await KeyFor(w.Anna);
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Put, "/tasks/e1", key, Task_())).Status);
        var id = key[3..35];
        var secret = key[36..];
        var n = 10;
        foreach (var bad in new[] { null, "", "nonsense", key + "x", "ck_" + id + "." + secret[..^1] + (secret[^1] == 'A' ? "B" : "A"), "ck_" + id + "." , "ck_" + id, "ck_" + id + secret, "ck_" + id[..30] + "." + secret,
            "ck_" + Guid.NewGuid().ToString("N") + "." + secret, "ck_" + id + "..", "CK_" + id + "." + secret, new string('x', 500) })
            Assert.Equal(HttpStatusCode.Unauthorized, (await V1(w, HttpMethod.Get, "/tasks/e1", bad, remote: "198.51.100." + n++)).Status);      // each from another address: the wrong-key limit is another test
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Get, "/tasks/e1", key)).Status);                            // the right one still works

        var keyId = (await w.Anna.Get("/api/app-keys")).Body[0].GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Delete("/api/app-keys/" + keyId)).Status);                       // not Ben's to delete
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Delete("/api/app-keys/" + keyId)).Status);
        Assert.Equal(HttpStatusCode.Unauthorized, (await V1(w, HttpMethod.Get, "/tasks/e1", key)).Status);                  // after the delete
        Assert.Equal(HttpStatusCode.Unauthorized, (await V1(w, HttpMethod.Put, "/tasks/e1", key, Task_())).Status);
    }

    [Fact]
    public async Task The_key_is_shown_once_and_only_its_hash_is_kept()
    {
        await using var w = await StartAsync();
        var key = await KeyFor(w.Anna);
        var secret = key[36..];
        Assert.DoesNotContain(secret, (await w.Anna.Get("/api/app-keys")).Body.GetRawText());
        var stored = await w.Db.Data.ScalarAsync<string>("select key_hash from app_key", Ct);
        Assert.DoesNotContain(secret, stored!);
        Assert.Equal(64, stored!.Length);
        Assert.Equal(HttpStatusCode.Conflict, (await w.Anna.Post("/api/app-keys", new { app = "notes" })).Status);          // one key per app and person
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/app-keys", new { app = "Not A Slug!" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/app-keys", new { app = "x" })).Status);
        Assert.Equal("[]", (await w.Ben.Get("/api/app-keys")).Body.GetRawText());
    }

    [Fact]
    public async Task An_app_sends_tasks_of_its_person_idempotently_and_cannot_create_areas()
    {
        await using var w = await StartAsync();
        var house = (await w.Anna.Post("/api/areas", new { name = "House" })).Body.GetProperty("id").GetString();
        var key = await KeyFor(w.Anna, "notes", house);
        var first = await V1(w, HttpMethod.Put, "/tasks/exam-1", key, Task_(area: "Nonexistent"));
        Assert.Equal(HttpStatusCode.OK, first.Status);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from area", Ct));                                // no area was made
        var again = await V1(w, HttpMethod.Put, "/tasks/exam-1", key, Task_(title: "Hand in the essay v2 (example)", area: "house"));
        Assert.Equal(HttpStatusCode.OK, again.Status);
        var list = (await w.Anna.Get("/api/tasks")).Body.GetProperty("items").EnumerateArray().ToList();
        var task = Assert.Single(list);                                                                                       // idempotent: one task
        Assert.Equal("Hand in the essay v2 (example)", task.GetProperty("title").GetString());
        Assert.Equal(house, task.GetProperty("areaId").GetString());
        Assert.Equal("app", task.GetProperty("source").GetString());
        Assert.Empty((await w.Ben.Get("/api/tasks")).Body.GetProperty("items").EnumerateArray());                            // only Anna's

        var state = await V1(w, HttpMethod.Get, "/tasks/exam-1", key);
        Assert.Equal("open", state.Body.GetProperty("state").GetString());
        Assert.Equal(HttpStatusCode.NotFound, (await V1(w, HttpMethod.Get, "/tasks/unknown", key)).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await V1(w, HttpMethod.Delete, "/tasks/exam-1", key)).Status);
        Assert.Equal("dropped", (await V1(w, HttpMethod.Get, "/tasks/exam-1", key)).Body.GetProperty("state").GetString());
    }

    [Fact]
    public async Task An_app_never_touches_what_is_not_its_own_and_reads_nothing_of_the_plan()
    {
        await using var w = await StartAsync();
        var mine = (await w.Anna.Post("/api/tasks", new { title = "Mine (example)", minutes = 30 })).Body.GetProperty("id").GetString();
        var notes = await KeyFor(w.Anna, "notes");
        var receipts = await KeyFor(w.Anna, "receipts");
        await V1(w, HttpMethod.Put, "/tasks/same-ref", notes, Task_());
        // another app with the same reference neither sees nor deletes it, and makes its own task
        Assert.Equal(HttpStatusCode.NotFound, (await V1(w, HttpMethod.Get, "/tasks/same-ref", receipts)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await V1(w, HttpMethod.Delete, "/tasks/same-ref", receipts)).Status);
        // the person's own task has no reference an app could name
        Assert.Equal(HttpStatusCode.NotFound, (await V1(w, HttpMethod.Delete, "/tasks/" + mine, notes)).Status);
        Assert.Equal("open", (await w.Anna.Get("/api/tasks/" + mine)).Body.GetProperty("state").GetString());
        // nothing else is reachable with a key: no route under the door, and the session routes want a session
        foreach (var path in new[] { "/plan", "/entries", "/tasks", "/calendars", "/areas", "/google/status", "/routines" })
            Assert.Equal(HttpStatusCode.NotFound, (await V1(w, HttpMethod.Get, path, notes)).Status);
        var http = w.App.Http();
        foreach (var url in new[] { "/api/entries?from=2026-01-01&to=2026-01-02", "/api/tasks", "/api/plan/state", "/api/google/status", "/api/areas", "/api/app-keys" })
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url); req.Headers.Add("Authorization", "Bearer " + notes);
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.SendAsync(req)).StatusCode);                                // a key is no session
        }
        // a bad body and a bad reference
        Assert.Equal(HttpStatusCode.BadRequest, (await V1(w, HttpMethod.Put, "/tasks/ok-1", notes, new { title = "", minutes = 30 })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await V1(w, HttpMethod.Put, "/tasks/ok-2", notes, Task_(due: "garbage"))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await V1(w, HttpMethod.Put, "/tasks/bad%20ref%3F", notes, Task_())).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await V1(w, HttpMethod.Put, "/tasks/ok-3", notes, new { title = new string('x', 300), minutes = 30 })).Status);
    }

    [Fact]
    public async Task Dates_from_an_app_are_read_only_entries_of_their_person_and_never_go_to_Google()
    {
        await using var w = await StartAsync();
        await w.Anna.Put("/api/google/client", new { clientId = GoogleStandIn.ClientId, clientSecret = GoogleStandIn.ClientSecret });
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        var key = await KeyFor(w.Anna);
        var day = DateTimeOffset.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Put, "/dates/exam-7", key, new { title = "Maths exam (example)", start = day + "T08:00:00+01:00", end = day + "T10:00:00+01:00" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Put, "/dates/exam-7", key, new { title = "Maths exam moved (example)", start = day + "T09:00:00Z", end = day + "T11:00:00Z" })).Status);   // idempotent
        var range = $"from={Uri.EscapeDataString(DateTimeOffset.UtcNow.ToString("o"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(10).ToString("o"))}";
        var mine = (await w.Anna.Get("/api/entries?" + range)).Body.GetProperty("mine").EnumerateArray().Where(e => e.GetProperty("origin").GetString() == "fixed").ToList();
        var date = Assert.Single(mine);
        Assert.Equal("Maths exam moved (example)", date.GetProperty("title").GetString());
        Assert.True(date.GetProperty("readonly").GetBoolean());
        Assert.Empty((await w.Ben.Get("/api/entries?" + range)).Body.GetProperty("mine").EnumerateArray());
        await w.App.Worker.RunOnceAsync(Ct);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from outbox", Ct));                                // nothing queued for Google
        Assert.Empty(w.Google.EventsOf("anna@example.com", w.Google.OwnCalendarId("anna@example.com")!));
        Assert.Equal(HttpStatusCode.Conflict, (await w.Anna.Delete("/api/entries/" + date.GetProperty("id").GetString())).Status);   // the person does not edit it either
        Assert.Equal(HttpStatusCode.BadRequest, (await V1(w, HttpMethod.Put, "/dates/x1", key, new { title = "No start" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await V1(w, HttpMethod.Put, "/dates/x2", key, new { title = "Backwards", start = day + "T10:00:00Z", end = day + "T09:00:00Z" })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await V1(w, HttpMethod.Delete, "/dates/exam-7", key)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await V1(w, HttpMethod.Delete, "/dates/exam-7", key)).Status);
    }

    [Fact]
    public async Task One_tap_removes_an_app_with_everything_it_sent()
    {
        await using var w = await StartAsync();
        var key = await KeyFor(w.Anna);
        var day = DateTimeOffset.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        await V1(w, HttpMethod.Put, "/tasks/t1", key, Task_());
        await V1(w, HttpMethod.Put, "/dates/d1", key, new { title = "Exam (example)", start = day + "T08:00:00Z" });
        await w.Anna.Post("/api/tasks", new { title = "Mine (example)", minutes = 30 });
        var id = (await w.Anna.Get("/api/app-keys")).Body[0].GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Delete($"/api/app-keys/{id}?withData=true")).Status);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from task", Ct));                                   // only the person's own is left
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where fixed_source_id is not null", Ct));
    }

    [Fact]
    public async Task Size_rate_and_wrong_key_limits_hold()
    {
        await using var w = await StartAsync();
        var key = await KeyFor(w.Anna);
        var big = await V1(w, HttpMethod.Put, "/tasks/big", key, new { title = "x", minutes = 30, note = new string('n', 70_000) });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.Status);                                                      // 64 KiB at most
        // many wrong keys from one address: the address waits, even with the right key
        for (var i = 0; i < 12; i++) await V1(w, HttpMethod.Get, "/tasks/x", "ck_" + Guid.NewGuid().ToString("N") + ".wrong", remote: "198.51.100.5");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await V1(w, HttpMethod.Get, "/tasks/x", key, remote: "198.51.100.5")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await V1(w, HttpMethod.Get, "/tasks/x", key, remote: "198.51.100.6")).Status);   // another address is fine
        // calls per key per minute
        var last = HttpStatusCode.OK;
        for (var i = 0; i < 125; i++) last = (await V1(w, HttpMethod.Get, "/tasks/x", key, remote: "198.51.100.7")).Status;
        Assert.Equal(HttpStatusCode.TooManyRequests, last);
    }

    [Fact]
    public async Task An_app_may_hold_only_so_many_tasks_and_make_so_many_changes()
    {
        await using var w = await StartAsync();
        var key = await KeyFor(w.Anna, "notes");
        for (var i = 0; i < 500; i++) await w.Db.Data.ExecAsync("insert into task (id, user_id, title, source, source_app, source_ref) values ($1, $2, 'T', 'app', 'notes', $3)", Ct, Guid.NewGuid(), w.Anna.Id, "r" + i);
        var over = await V1(w, HttpMethod.Put, "/tasks/one-more", key, Task_());
        Assert.Equal(HttpStatusCode.Conflict, over.Status);
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Put, "/tasks/r1", key, Task_())).Status);                    // an existing one can still be updated
    }

    [Fact]
    public async Task A_new_size_keeps_the_part_size_valid_the_persons_area_stays_and_bad_input_is_refused()
    {
        await using var w = await StartAsync();
        var key = await KeyFor(w.Anna);
        var area = (await w.Anna.Post("/api/areas", new { name = "Study" })).Body.GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Put, "/tasks/r1", key, Task_(minutes: 120, area: "Study"))).Status);
        var id = await w.Db.Data.ScalarAsync<Guid>("select id from task where user_id = $1 and source_ref = 'r1'", Ct, w.Anna.Id);
        var other = (await w.Anna.Post("/api/areas", new { name = "Home" })).Body.GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.OK, (await w.Anna.Put("/api/tasks/" + id, new { title = "Hand in the essay (example)", minutes = 120, areaId = other, dueOn = "2026-12-18" })).Status);   // the person moves it
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Put, "/tasks/r1", key, Task_(minutes: 10, area: null))).Status);               // smaller than the part size of 30: no 500
        Assert.Equal(10, await w.Db.Data.ScalarAsync<int>("select min_part_minutes from task where id = $1", Ct, id));
        Assert.Equal(Guid.Parse(other!), await w.Db.Data.ScalarAsync<Guid>("select area_id from task where id = $1", Ct, id));                    // the area of the person was not overwritten
        Assert.Equal(HttpStatusCode.BadRequest, (await V1(w, HttpMethod.Put, "/tasks/r2", key, new { title = "  ", minutes = 30 })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await V1(w, HttpMethod.Put, "/tasks/r2", key, new { title = "x (example)", minutes = 30, dueOn = "2026-12-01", notBefore = "2026-12-10" })).Status);
    }

    [Fact]
    public async Task Parallel_first_calls_make_one_task_and_one_hidden_source_and_the_open_limit_of_the_person_counts_app_tasks()
    {
        await using var w = await StartAsync();
        var key = await KeyFor(w.Anna);
        var calls = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => V1(w, HttpMethod.Put, "/tasks/same", key, Task_())));
        Assert.All(calls, c => Assert.Equal(HttpStatusCode.OK, c.Status));
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from task where user_id = $1 and source_ref = 'same'", Ct, w.Anna.Id));
        var dates = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => V1(w, HttpMethod.Put, "/dates/d1", key, new { title = "Exam (example)", start = "2026-12-20", allDay = true })));
        Assert.All(dates, c => Assert.True(c.Status == HttpStatusCode.OK, c.Status.ToString()));
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from fixed_source where user_id = $1 and kind = 'app'", Ct, w.Anna.Id));

        await w.Db.Data.ExecAsync("insert into task (id, user_id, title, minutes, min_part_minutes, source) select gen_random_uuid(), $1, 'filler ' || g, 15, 15, 'hand' from generate_series(1, 1999) g", Ct, w.Anna.Id);
        Assert.Equal(HttpStatusCode.Conflict, (await V1(w, HttpMethod.Put, "/tasks/over", key, Task_())).Status);                          // 1 + 1999 open: the 2000 is reached
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Put, "/tasks/same", key, Task_(title: "Renamed (example)"))).Status);       // an update is no new task
    }

    [Fact]
    public async Task Deleting_a_key_with_its_data_removes_the_blocks_of_its_tasks_too()
    {
        await using var w = await StartAsync();
        await w.Anna.Put("/api/google/client", new { clientId = GoogleStandIn.ClientId, clientSecret = GoogleStandIn.ClientSecret });
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        var key = await KeyFor(w.Anna);
        await V1(w, HttpMethod.Put, "/tasks/b1", key, Task_(due: "2026-12-30", minutes: 40));
        var run = await w.Anna.Post("/api/plan/run");
        Assert.Equal(HttpStatusCode.OK, run.Status);
        Assert.True(await w.Db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and origin = 'task' and deleted_at is null", Ct, w.Anna.Id) > 0);
        await w.App.Worker.RunOnceAsync(Ct);
        var keyId = (await w.Anna.Get("/api/app-keys")).Body[0].GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Delete($"/api/app-keys/{keyId}?withData=true")).Status);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from task where user_id = $1", Ct, w.Anna.Id));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and origin = 'task' and deleted_at is null and state <> 'cancelled'", Ct, w.Anna.Id));
        await w.App.Worker.RunOnceAsync(Ct);
        Assert.Empty(w.Google.EventsOf("anna@example.com", w.Google.OwnCalendarId("anna@example.com")!));                                 // nothing stays at Google
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Services;
using Calendar.Tasks;

namespace Calendar.Tests;

/// <summary>
/// The small interface other apps deliver through, /api/v1 (work package 4 of docs/migration-1.0.md): the key check, what an app can and cannot do, limits. Tasks of other apps go to To-Do; only dates come in here. A program calls the door over HTTP with a key (no cookie, no X-Base, no Origin), so
/// those calls stay HTTP; the keys and the person's own view are asked of the services as a person. The same assertions as in 0.x.
/// </summary>
public class AppDoorTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static void Is<T>(ErrorKind kind, Result<T> r) => Assert.Equal(kind, r.Error?.Kind);

    private static async Task<string> KeyFor(PlanWorld w, Person p, string app = "notes") => Ok(await p.Run(w.Svc<AddAppKey>(), new(app))).Key;

    private static async Task<(HttpStatusCode Status, JsonElement Body)> V1(PlanWorld w, HttpMethod method, string path, string? key, object? body = null, string? remote = null)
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

    private static object Date_(string title = "Maths exam (example)", string start = "2026-12-20T08:00:00Z") => new { title, start };

    [Fact]
    public async Task A_key_is_checked_strictly_and_a_deleted_key_stops_working()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var key = await KeyFor(w, w.Anna);
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Put, "/dates/e1", key, Date_())).Status);
        var id = key[3..35];
        var secret = key[36..];
        var n = 10;
        foreach (var bad in new[] { null, "", "nonsense", key + "x", "ck_" + id + "." + secret[..^1] + (secret[^1] == 'A' ? "B" : "A"), "ck_" + id + "." , "ck_" + id, "ck_" + id + secret, "ck_" + id[..30] + "." + secret,
            "ck_" + Guid.NewGuid().ToString("N") + "." + secret, "ck_" + id + "..", "CK_" + id + "." + secret, new string('x', 500) })
            Assert.Equal(HttpStatusCode.Unauthorized, (await V1(w, HttpMethod.Put, "/dates/e1", bad, Date_(), remote: "198.51.100." + n++)).Status);      // each from another address: the wrong-key limit is another test
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Put, "/dates/e1", key, Date_())).Status);                            // the right one still works

        var keyId = Ok(await w.Anna.Run(w.Svc<ReadAppKeys>(), new None()))[0].Id;
        Is(ErrorKind.NotFound, await w.Ben.Run(w.Svc<DeleteAppKey>(), new(keyId)));                                           // not Ben's to delete
        Ok(await w.Anna.Run(w.Svc<DeleteAppKey>(), new(keyId)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await V1(w, HttpMethod.Put, "/dates/e1", key, Date_())).Status);
    }

    [Fact]
    public async Task The_key_of_a_person_who_is_no_longer_active_is_refused_like_a_wrong_key()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var key = await KeyFor(w, w.Anna);
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Put, "/dates/e1", key, Date_())).Status);
        await w.Db.Data.ExecAsync("update users set state = 'blocked' where id = $1", Ct, w.Anna.Id);
        Assert.Equal(HttpStatusCode.Unauthorized, (await V1(w, HttpMethod.Put, "/dates/e1", key, Date_(), remote: "198.51.100.77")).Status);          // the same answer as for a wrong key
        await w.Db.Data.ExecAsync("update users set state = 'active' where id = $1", Ct, w.Anna.Id);
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Put, "/dates/e1", key, Date_())).Status);                                         // active again: the key works again
    }

    [Fact]
    public async Task The_key_is_shown_once_and_only_its_hash_is_kept()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var key = await KeyFor(w, w.Anna);
        var secret = key[36..];
        Assert.DoesNotContain(secret, JsonSerializer.Serialize(Ok(await w.Anna.Run(w.Svc<ReadAppKeys>(), new None()))));
        var stored = await w.Db.Data.ScalarAsync<string>("select key_hash from app_key", Ct);
        Assert.DoesNotContain(secret, stored!);
        Assert.Equal(64, stored!.Length);
        Is(ErrorKind.Conflict, await w.Anna.Run(w.Svc<AddAppKey>(), new("notes")));                                     // one key per app and person
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AddAppKey>(), new("Not A Slug!")));
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AddAppKey>(), new("x")));
        Assert.Empty(Ok(await w.Ben.Run(w.Svc<ReadAppKeys>(), new None())));
        Assert.True(w.Svc<AddAppKey>().Info.Secret);                                                                          // it shows a key: never a tool
    }

    [Fact]
    public async Task The_door_takes_no_tasks_and_reads_nothing_of_the_plan()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var notes = await KeyFor(w, w.Anna);
        Assert.Equal(HttpStatusCode.NotFound, (await V1(w, HttpMethod.Put, "/tasks/t1", notes, new { title = "x (example)", minutes = 30 })).Status);
        foreach (var path in new[] { "/plan", "/entries", "/tasks", "/tasks/t1", "/calendars", "/google/status", "/routines" })
            Assert.Equal(HttpStatusCode.NotFound, (await V1(w, HttpMethod.Get, path, notes)).Status);
        var http = w.App.Http();
        foreach (var url in new[] { "/api/entries?from=2026-01-01&to=2026-01-02", "/api/plan/state", "/api/google/status", "/api/app-keys" })
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url); req.Headers.Add("Authorization", "Bearer " + notes);
            Assert.Contains((await http.SendAsync(req)).StatusCode, new[] { HttpStatusCode.Unauthorized, HttpStatusCode.NotFound });                // a key is no session
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await V1(w, HttpMethod.Put, "/dates/bad%20ref%3F", notes, Date_())).Status);
    }

    [Fact]
    public async Task Dates_from_an_app_are_read_only_entries_of_their_person_and_never_go_to_Google()
    {
        await using var w = await PlanWorld.StartAsync();                                                                       // Anna has an own calendar at Google (as a row): an entry of hers would be queued for it
        var key = await KeyFor(w, w.Anna);
        var day = DateTimeOffset.UtcNow.AddDays(3).ToString("yyyy-MM-dd");
        Assert.Equal(HttpStatusCode.OK, (await V1(w, HttpMethod.Put, "/dates/exam-7", key, new { title = "Maths exam (example)", start = day + "T08:00:00+01:00", end = day + "T10:00:00+01:00" })).Status);
        var again = await V1(w, HttpMethod.Put, "/dates/exam-7", key, new { title = "Maths exam moved (example)", start = day + "T09:00:00Z", end = day + "T11:00:00Z" });   // idempotent
        Assert.Equal(HttpStatusCode.OK, again.Status);
        Assert.Equal("exam-7", again.Body.GetProperty("reference").GetString());
        var date = Assert.Single((await w.Entries(w.Anna)).Mine, e => e.Origin == "fixed");
        Assert.Equal("Maths exam moved (example)", date.Title);
        Assert.True(date.Readonly);
        Assert.Empty((await w.Entries(w.Ben)).Mine);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from outbox", Ct));                                // nothing queued for Google
        Is(ErrorKind.Conflict, await w.Anna.Run(w.Svc<DeleteEntry>(), date.Id));                                              // the person does not edit it either
        Assert.Equal(HttpStatusCode.BadRequest, (await V1(w, HttpMethod.Put, "/dates/x1", key, new { title = "No start" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await V1(w, HttpMethod.Put, "/dates/x2", key, new { title = "Backwards", start = day + "T10:00:00Z", end = day + "T09:00:00Z" })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await V1(w, HttpMethod.Delete, "/dates/exam-7", key)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await V1(w, HttpMethod.Delete, "/dates/exam-7", key)).Status);
        // TODO(package 7): the sync round against the stand-in sends nothing of it to Google
    }

    [Fact]
    public async Task One_tap_removes_an_app_with_everything_it_sent()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var key = await KeyFor(w, w.Anna);
        await V1(w, HttpMethod.Put, "/dates/d1", key, Date_(start: DateTimeOffset.UtcNow.AddDays(2).ToString("yyyy-MM-dd") + "T08:00:00Z"));
        var id = Ok(await w.Anna.Run(w.Svc<ReadAppKeys>(), new None()))[0].Id;
        Ok(await w.Anna.Run(w.Svc<DeleteAppKey>(), new(id, true)));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where fixed_source_id is not null", Ct));
    }

    [Fact]
    public async Task Size_rate_and_wrong_key_limits_hold()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var key = await KeyFor(w, w.Anna);
        var big = await V1(w, HttpMethod.Put, "/dates/big", key, new { title = new string('n', 70_000), start = "2026-12-20" });
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.Status);                                                      // 64 KiB at most
        // many wrong keys from one address: the address waits, even with the right key
        for (var i = 0; i < 12; i++) await V1(w, HttpMethod.Delete, "/dates/x", "ck_" + Guid.NewGuid().ToString("N") + ".wrong", remote: "198.51.100.5");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await V1(w, HttpMethod.Delete, "/dates/x", key, remote: "198.51.100.5")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await V1(w, HttpMethod.Delete, "/dates/x", key, remote: "198.51.100.6")).Status);   // another address is fine
        // calls per key per minute
        var last = HttpStatusCode.OK;
        for (var i = 0; i < 125; i++) last = (await V1(w, HttpMethod.Delete, "/dates/x", key, remote: "198.51.100.7")).Status;
        Assert.Equal(HttpStatusCode.TooManyRequests, last);
        // and a key over its calls is told so before its body is looked at
        var late = await V1(w, HttpMethod.Put, "/dates/x", key, new { title = "" }, remote: "198.51.100.7");
        Assert.Equal(HttpStatusCode.TooManyRequests, late.Status);
    }

    [Fact]
    public async Task Parallel_first_calls_make_one_hidden_source()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var key = await KeyFor(w, w.Anna);
        var dates = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => V1(w, HttpMethod.Put, "/dates/d1", key, new { title = "Exam (example)", start = "2026-12-20", allDay = true })));
        Assert.All(dates, c => Assert.True(c.Status == HttpStatusCode.OK, c.Status.ToString()));
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from fixed_source where user_id = $1 and kind = 'app'", Ct, w.Anna.Id));
    }

    [Fact]
    public async Task The_door_services_are_no_tools_and_the_deletes_are_dangerous()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var door = new IService[] { w.Svc<UpdateDateV1>(), w.Svc<DeleteDateV1>() };
        Assert.All(door, s => { Assert.Equal(Area.Door, s.Info.Area); Assert.NotNull(s.GetType().GetCustomAttributes(typeof(NoToolAttribute), false).SingleOrDefault()); });
        Assert.All(new IService[] { w.Svc<DeleteDateV1>(), w.Svc<DeleteAppKey>() }, s => Assert.Equal(Danger.Dangerous, s.Info.Danger));
        Assert.All(new IService[] { w.Svc<ReadAppKeys>(), w.Svc<AddAppKey>(), w.Svc<DeleteAppKey>() }, s => Assert.NotNull(s.GetType().GetCustomAttributes(typeof(NoToolAttribute), false).SingleOrDefault()));
    }
}

using System.Net;
using System.Text.Json;
using Base.Data;

namespace Calendar.Tests;

/// <summary>Areas and tasks: validation, who sees what, paging, filters, state.</summary>
public class TaskTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
    }

    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.AdminAsync(app, "anna");
        var ben = await TestPeople.MemberAsync(app, anna.Cookie.Split('=')[0], "ben");
        return new World(db, app, anna, ben);
    }

    private static object Task_(string title = "Call the office (example)", int minutes = 20, string? due = null, string? area = null, int priority = 2, bool split = false) =>
        new { title, minutes, dueOn = due, areaId = area, priority, splittable = split };

    [Fact]
    public async Task Areas_are_checked_unique_per_person_and_private()
    {
        await using var w = await StartAsync();
        var made = await w.Anna.Post("/api/areas", new { name = "House", hue = 120 });
        Assert.Equal(HttpStatusCode.OK, made.Status);
        Assert.Equal(HttpStatusCode.Conflict, (await w.Anna.Post("/api/areas", new { name = "house" })).Status);               // the same name, any case
        Assert.Equal(HttpStatusCode.OK, (await w.Ben.Post("/api/areas", new { name = "House" })).Status);                        // another person may use it
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/areas", new { name = "" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/areas", new { name = "X", hue = 400 })).Status);
        var id = made.Body.GetProperty("id").GetString();
        Assert.Equal("[]", (await w.Ben.Get("/api/areas")).Body.EnumerateArray().Count(a => a.GetProperty("id").GetString() == id).ToString() == "0" ? "[]" : "x");
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Put("/api/areas/" + id, new { name = "Mine", hue = 5 })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Delete("/api/areas/" + id)).Status);
        Assert.Equal(HttpStatusCode.OK, (await w.Anna.Put("/api/areas/" + id, new { name = "Home", hue = 30 })).Status);
        for (var i = 0; i < 19; i++) await w.Db.Data.ExecAsync("insert into area (id, user_id, name) values ($1, $2, $3)", Ct, Guid.NewGuid(), w.Anna.Id, "F" + i);
        Assert.Equal(HttpStatusCode.Conflict, (await w.Anna.Post("/api/areas", new { name = "One too many" })).Status);        // 20 at most
    }

    [Fact]
    public async Task Tasks_are_validated_private_and_never_take_an_area_of_somebody_else()
    {
        await using var w = await StartAsync();
        var area = (await w.Anna.Post("/api/areas", new { name = "Health" })).Body.GetProperty("id").GetString();
        var benArea = (await w.Ben.Post("/api/areas", new { name = "Health" })).Body.GetProperty("id").GetString();
        var made = await w.Anna.Post("/api/tasks", Task_(area: area, due: "2026-12-18"));
        Assert.Equal(HttpStatusCode.OK, made.Status);
        Assert.Equal(20, made.Body.GetProperty("minutes").GetInt32());
        var id = made.Body.GetProperty("id").GetString();

        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/tasks", Task_(area: benArea))).Status);              // an area of the other person
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/tasks", Task_(title: ""))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/tasks", Task_(minutes: 2))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/tasks", Task_(minutes: 9000))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/tasks", Task_(due: "not a date"))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/tasks", Task_(priority: 7))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/tasks", new { title = "X", dueOn = "2026-12-01", notBefore = "2026-12-05" })).Status);

        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Get("/api/tasks/" + id)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Put("/api/tasks/" + id, Task_())).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Delete("/api/tasks/" + id)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Post($"/api/tasks/{id}/state", new { state = "done" })).Status);
        Assert.Empty((await w.Ben.Get("/api/tasks")).Body.GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post($"/api/tasks/{id}/state", new { state = "gone" })).Status);

        var done = await w.Anna.Post($"/api/tasks/{id}/state", new { state = "done" });
        Assert.Equal("done", done.Body.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.String, done.Body.GetProperty("createdAt").ValueKind);
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Delete("/api/areas/" + area)).Status);
        Assert.Equal(JsonValueKind.Undefined, JsonKind.Of((await w.Anna.Get("/api/tasks/" + id)).Body, "areaId"));            // deleting an area leaves the task without one
    }

    [Fact]
    public async Task The_inbox_comes_in_pages_and_can_be_filtered()
    {
        await using var w = await StartAsync();
        var area = (await w.Anna.Post("/api/areas", new { name = "House" })).Body.GetProperty("id").GetString();
        for (var i = 0; i < 5; i++) await w.Anna.Post("/api/tasks", Task_("T" + i, area: i < 2 ? area : null, due: i == 0 ? DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd") : null));
        var first = (await w.Anna.Get("/api/tasks?limit=2")).Body;
        Assert.Equal(2, first.GetProperty("items").GetArrayLength());
        var next = first.GetProperty("next").GetString();
        var second = (await w.Anna.Get($"/api/tasks?limit=2&cursor={Uri.EscapeDataString(next!)}")).Body;
        Assert.Equal(2, second.GetProperty("items").GetArrayLength());
        Assert.DoesNotContain(second.GetProperty("items").EnumerateArray().Select(x => x.GetProperty("id").GetString()), id => first.GetProperty("items").EnumerateArray().Any(x => x.GetProperty("id").GetString() == id));
        Assert.Equal(2, (await w.Anna.Get("/api/tasks?area=" + area)).Body.GetProperty("items").GetArrayLength());
        Assert.Equal(3, (await w.Anna.Get("/api/tasks?area=none")).Body.GetProperty("items").GetArrayLength());
        Assert.Equal(1, (await w.Anna.Get("/api/tasks?due=soon")).Body.GetProperty("items").GetArrayLength());
        Assert.Equal(4, (await w.Anna.Get("/api/tasks?due=none")).Body.GetProperty("items").GetArrayLength());
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Get("/api/tasks?area=nonsense")).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Get("/api/tasks?state=gone")).Status);
        Assert.Equal(5, (await w.Anna.Get("/api/tasks?state=open")).Body.GetProperty("items").GetArrayLength());
    }
}

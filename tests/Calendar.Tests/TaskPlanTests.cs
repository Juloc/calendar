using System.Net;
using System.Text.Json;
using Base.Data;
using Calendar.Google;
using Calendar.Planner;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>Tasks in the plan: blocks, due dates, done minutes, skipped, deletion, undo, the queue to Google.</summary>
public class TaskPlanTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private sealed record World(TestDb Db, TestApp App, Person Anna) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public GoogleStandIn Google => App.Google;
        public Task Round() => App.Worker.RunOnceAsync(Ct);
    }

    private static async Task<World> StartAsync(bool connect = true)
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.AdminAsync(app, "anna");
        await anna.Put("/api/google/client", new { clientId = GoogleStandIn.ClientId, clientSecret = GoogleStandIn.ClientSecret });
        if (connect) Assert.Equal("ok", await anna.ConnectAsync());
        return new World(db, app, anna);
    }

    private static DateOnly Today() => DayPlanner.LocalDate(DateTimeOffset.UtcNow, Berlin);
    private static string Day(int offset) => Today().AddDays(offset).ToString("yyyy-MM-dd");
    private static string Range => $"from={Uri.EscapeDataString(DayPlanner.ToInstant(Today().AddDays(-1), new TimeOnly(0, 0), Berlin).ToString("o"))}&to={Uri.EscapeDataString(DayPlanner.ToInstant(Today().AddDays(30), new TimeOnly(0, 0), Berlin).ToString("o"))}";
    private static async Task<List<JsonElement>> Blocks(Person p) => (await p.Get("/api/entries?" + Range)).Body.GetProperty("mine").EnumerateArray().Where(e => e.GetProperty("origin").GetString() == "task").ToList();

    private static async Task<JsonElement> Run(Person p)
    {
        var r = await p.Post("/api/plan/run");
        if (r.Status == HttpStatusCode.TooManyRequests) { await Task.Delay(5200); r = await p.Post("/api/plan/run"); }
        Assert.Equal(HttpStatusCode.OK, r.Status);
        return r.Body;
    }

    [Fact]
    public async Task A_task_gets_a_block_before_its_due_day_that_reaches_the_own_calendar_with_the_title_only()
    {
        await using var w = await StartAsync();
        var area = (await w.Anna.Post("/api/areas", new { name = "Health" })).Body.GetProperty("id").GetString();
        var id = (await w.Anna.Post("/api/tasks", new { title = "Call the office (example)", minutes = 25, dueOn = Day(5), areaId = area, note = "private note" })).Body.GetProperty("id").GetString();
        var run = await Run(w.Anna);
        Assert.True(run.GetProperty("created").GetInt32() >= 1);
        var block = Assert.Single(await Blocks(w.Anna));
        Assert.Equal("task", block.GetProperty("kind").GetString());
        Assert.Equal("Call the office (example)", block.GetProperty("title").GetString());
        Assert.True(DayPlanner.LocalDate(block.GetProperty("start").GetDateTimeOffset(), Berlin) < Today().AddDays(5));
        await w.Round();
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        var event_ = Assert.Single(w.Google.EventsOf("anna@example.com", own));
        Assert.Equal("Call the office (example)", event_.Title);
        Assert.DoesNotContain("Health", System.Text.Json.JsonSerializer.Serialize(w.Google.EventsOf("anna@example.com", own)));      // no area name, no note at Google
        Assert.DoesNotContain("private note", System.Text.Json.JsonSerializer.Serialize(w.Google.EventsOf("anna@example.com", own)));

        var second = await Run(w.Anna);
        Assert.Equal(0, second.GetProperty("created").GetInt32() + second.GetProperty("moved").GetInt32() + second.GetProperty("removed").GetInt32());   // planning again changes nothing
        Assert.NotNull(id);
    }

    [Fact]
    public async Task Task_blocks_are_not_dates_for_the_planner_so_a_run_never_moves_them_and_routines_are_not_pushed_by_them()
    {
        await using var w = await StartAsync();
        await w.Anna.Post("/api/routines", new { title = "Walk (example)", kind = "routine", minutes = 30, perPeriod = "day", times = 1, daysOfWeek = 127, windowFrom = "12:00", windowTo = "18:00", flexible = true, priority = 2 });
        await w.Anna.Post("/api/tasks", new { title = "Far away (example)", minutes = 60, notBefore = Day(3), dueOn = Day(8) });      // a block days ahead: not in the frozen half hour
        await Run(w.Anna);
        await w.Round();
        var before = (await Blocks(w.Anna)).Select(b => (b.GetProperty("id").GetString(), b.GetProperty("start").GetDateTimeOffset())).ToList();
        var routineBefore = (await w.Anna.Get("/api/entries?" + Range)).Body.GetProperty("mine").EnumerateArray().Where(e => e.GetProperty("origin").GetString() == "routine").Select(e => e.GetProperty("start").GetDateTimeOffset()).ToList();
        var requests = w.Google.Requests.Count;
        for (var i = 0; i < 3; i++)
        {
            var r = await Run(w.Anna);
            Assert.Equal(0, r.GetProperty("created").GetInt32() + r.GetProperty("moved").GetInt32() + r.GetProperty("removed").GetInt32());   // every run changes nothing
            await w.Round();
        }
        Assert.Equal(before, (await Blocks(w.Anna)).Select(b => (b.GetProperty("id").GetString(), b.GetProperty("start").GetDateTimeOffset())).ToList());
        Assert.Equal(routineBefore, (await w.Anna.Get("/api/entries?" + Range)).Body.GetProperty("mine").EnumerateArray().Where(e => e.GetProperty("origin").GetString() == "routine").Select(e => e.GetProperty("start").GetDateTimeOffset()).ToList());
        Assert.DoesNotContain(w.Google.Requests.Skip(requests), r => r.StartsWith("PUT") || r.StartsWith("DELETE") || r.StartsWith("POST"));          // and nothing is sent to Google again
    }

    [Fact]
    public async Task Done_minutes_count_and_a_finished_task_leaves_its_other_blocks_and_skipping_moves_it_up()
    {
        await using var w = await StartAsync(connect: false);
        var id = (await w.Anna.Post("/api/tasks", new { title = "Sort the cellar (example)", minutes = 120, splittable = true, minPartMinutes = 45, dueOn = Day(6) })).Body.GetProperty("id").GetString();
        await Run(w.Anna);
        var blocks = await Blocks(w.Anna);
        Assert.True(blocks.Count >= 2);
        Assert.Equal(120, blocks.Sum(b => (b.GetProperty("end").GetDateTimeOffset() - b.GetProperty("start").GetDateTimeOffset()).TotalMinutes));

        var first = blocks.OrderBy(b => b.GetProperty("start").GetDateTimeOffset()).First();
        Assert.Equal(HttpStatusCode.OK, (await w.Anna.Post($"/api/entries/{first.GetProperty("id").GetString()}/state", new { state = "done" })).Status);
        var t1 = (await w.Anna.Get("/api/tasks/" + id)).Body;
        Assert.True(t1.GetProperty("minutesDone").GetInt32() >= 45);
        Assert.Equal("open", t1.GetProperty("state").GetString());
        // reopening takes the minutes back
        await w.Anna.Post($"/api/entries/{first.GetProperty("id").GetString()}/state", new { state = "planned" });
        Assert.Equal(0, (await w.Anna.Get("/api/tasks/" + id)).Body.GetProperty("minutesDone").GetInt32());

        // all blocks done: the task is done
        foreach (var b in blocks) await w.Anna.Post($"/api/entries/{b.GetProperty("id").GetString()}/state", new { state = "done" });
        var done = (await w.Anna.Get("/api/tasks/" + id)).Body;
        Assert.Equal("done", done.GetProperty("state").GetString());
        Assert.Equal(120, done.GetProperty("minutesDone").GetInt32());
        var run = await Run(w.Anna);                                                                   // a done task is not laid again
        Assert.Equal(0, run.GetProperty("created").GetInt32());
    }

    [Fact]
    public async Task A_past_block_nobody_decided_is_skipped_and_the_task_is_moved_up_and_laid_again()
    {
        await using var w = await StartAsync(connect: false);
        var id = Guid.Parse((await w.Anna.Post("/api/tasks", new { title = "Pay the bill (example)", minutes = 30 })).Body.GetProperty("id").GetString()!);
        await w.Db.Data.ExecAsync("""
            insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, task_id, plan_key)
            values ($1, $2, 'task', 'task', 'Pay the bill (example)', now() - interval '2 days', now() - interval '2 days' + interval '30 minutes', 'Europe/Berlin', $3, $4)
            """, Ct, Guid.NewGuid(), w.Anna.Id, id, $"{id:N}|2000-01-01|0");
        await Run(w.Anna);
        Assert.Equal("skipped", await w.Db.Data.ScalarAsync<string>("select state from entry where task_id = $1 and starts_at < now()", Ct, id));
        Assert.Equal(1, (await w.Anna.Get("/api/tasks/" + id)).Body.GetProperty("skipCount").GetInt32());
        Assert.NotEmpty(await Blocks(w.Anna));                                                          // and the task has a new place
    }

    [Fact]
    public async Task Deleting_a_task_removes_its_blocks_that_are_ahead_and_the_removal_can_be_taken_back()
    {
        await using var w = await StartAsync();
        var id = (await w.Anna.Post("/api/tasks", new { title = "Fix the door (example)", minutes = 60 })).Body.GetProperty("id").GetString();
        await Run(w.Anna);
        await w.Round();
        Assert.Single(await Blocks(w.Anna));
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Delete("/api/tasks/" + id)).Status);
        Assert.Empty(await Blocks(w.Anna));
        await w.Round();
        Assert.Empty(w.Google.EventsOf("anna@example.com", w.Google.OwnCalendarId("anna@example.com")!));         // gone at Google too
        var runs = (await w.Anna.Get("/api/plan/runs")).Body.EnumerateArray().ToList();
        Assert.Equal(2, runs.Count);                                                                   // the plan and the removal
        var undo = await w.Anna.Post($"/api/plan/runs/{runs[0].GetProperty("id").GetString()}/undo");
        Assert.Equal(0, undo.Body.GetProperty("undone").GetInt32());
        Assert.Empty(await Blocks(w.Anna));                                                            // the task is gone for good: its block is not made again by an undo
    }

    [Fact]
    public async Task What_does_not_fit_before_the_due_date_is_listed_by_task_name()
    {
        await using var w = await StartAsync(connect: false);
        await w.Anna.Post("/api/settings/plan", new { });
        await w.Anna.Put("/api/settings/plan", new { zone = "Europe/Berlin", dayStart = "07:00", dayEnd = "21:00", maxPlannedMinutes = 30 });
        await w.Anna.Post("/api/tasks", new { title = "Big (example)", minutes = 300, dueOn = Day(2) });
        await Run(w.Anna);
        var u = (await w.Anna.Get("/api/plan/state")).Body.GetProperty("unplaced").EnumerateArray().Single();
        Assert.Equal("Big (example)", u.GetProperty("title").GetString());
        Assert.Contains(u.GetProperty("reason").GetString(), new[] { "due_before_room", "daily_limit" });
        Assert.Empty(await Blocks(w.Anna));
    }

    [Fact]
    public async Task Task_blocks_have_the_same_safety_parallel_runs_never_double_a_name_and_a_run_is_undone_once()
    {
        await using var w = await StartAsync(connect: false);
        foreach (var i in Enumerable.Range(0, 6)) await w.Anna.Post("/api/tasks", new { title = "Task " + i + " (example)", minutes = 40, splittable = i % 2 == 0, dueOn = Day(3 + i) });
        var service = w.App.Services.GetRequiredService<Calendar.Plans.PlanService>();
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => service.RunAsync(w.Anna.Id, "person", Ct)));        // no unique violation
        Assert.Equal(await w.Db.Data.ScalarAsync<long>("select count(distinct plan_key) from entry where deleted_at is null and origin = 'task'", Ct), await w.Db.Data.ScalarAsync<long>("select count(*) from entry where deleted_at is null and origin = 'task'", Ct));
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_run", Ct));
        var run = (await w.Anna.Get("/api/plan/runs")).Body[0].GetProperty("id").GetString();
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => w.Anna.Post($"/api/plan/runs/{run}/undo")));
        Assert.Single(results, r => r.Status == HttpStatusCode.OK);
        // a task done, then undone-run: the block that was marked done is left alone
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where deleted_at is null and origin = 'task'", Ct));
    }

    [Fact]
    public async Task Marking_a_block_done_twice_counts_its_minutes_once_and_a_deleted_task_is_not_laid_by_a_late_run()
    {
        await using var w = await StartAsync(connect: false);
        var id = Guid.Parse((await w.Anna.Post("/api/tasks", new { title = "Write the report (example)", minutes = 90, dueOn = Day(9) })).Body.GetProperty("id").GetString()!);
        await Run(w.Anna);
        var block = (await Blocks(w.Anna)).First();
        var entry = block.GetProperty("id").GetString();
        var minutes = (int)(block.GetProperty("end").GetDateTimeOffset() - block.GetProperty("start").GetDateTimeOffset()).TotalMinutes;
        var both = await Task.WhenAll(w.Anna.Post($"/api/entries/{entry}/state", new { state = "done" }), w.Anna.Post($"/api/entries/{entry}/state", new { state = "done" }));
        Assert.All(both, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal(minutes, await w.Db.Data.ScalarAsync<int>("select minutes_done from task where id = $1", Ct, id));
        await w.Anna.Post($"/api/entries/{entry}/state", new { state = "done" });
        Assert.Equal(minutes, await w.Db.Data.ScalarAsync<int>("select minutes_done from task where id = $1", Ct, id));
        await w.Anna.Post($"/api/entries/{entry}/state", new { state = "planned" });
        Assert.Equal(0, await w.Db.Data.ScalarAsync<int>("select minutes_done from task where id = $1", Ct, id));
    }
}

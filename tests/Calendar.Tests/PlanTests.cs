using System.Net;
using System.Text.Json;
using Base.Data;
using Calendar.Google;
using Calendar.Plans;
using Calendar.Planner;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>Planning against a real PostgreSQL and the stand-in for Google: what is written, what is never moved, undo, the queue to Google, the morning and the quiet minute.</summary>
public class PlanTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public GoogleStandIn Google => App.Google;
        public Task Round() => App.Worker.RunOnceAsync(Ct);
        public PlanWorker Planner => App.Services.GetRequiredService<PlanWorker>();
    }

    private static async Task<World> StartAsync(bool connect = true)
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.AdminAsync(app, "anna");
        var ben = await TestPeople.MemberAsync(app, anna.Cookie.Split('=')[0], "ben");
        await anna.Put("/api/google/client", new { clientId = GoogleStandIn.ClientId, clientSecret = GoogleStandIn.ClientSecret });
        var w = new World(db, app, anna, ben);
        if (connect) foreach (var p in new[] { anna, ben }) Assert.Equal("ok", await p.ConnectAsync());
        return w;
    }

    private static DateOnly TodayLocal() => DayPlanner.LocalDate(DateTimeOffset.UtcNow, Berlin);
    private static DateTimeOffset At(int dayOffset, int h, int m = 0) => DayPlanner.ToInstant(TodayLocal().AddDays(dayOffset), new TimeOnly(h, m), Berlin);
    private static string Range => $"from={Uri.EscapeDataString(At(-1, 0).ToString("o"))}&to={Uri.EscapeDataString(At(30, 0).ToString("o"))}";

    private static object Walk(string title = "Walk (example)", int minutes = 30, int from = 12, int to = 18, int times = 1, string per = "day", int mask = 127, int priority = 2) =>
        new { title, kind = "routine", minutes, perPeriod = per, times, daysOfWeek = mask, windowFrom = $"{from:00}:00", windowTo = $"{to:00}:00", flexible = true, priority };

    private static async Task<List<JsonElement>> Blocks(Person p, string? title = null) =>
        (await p.Get("/api/entries?" + Range)).Body.GetProperty("mine").EnumerateArray().Where(e => e.GetProperty("origin").GetString() == "routine" && (title is null || e.GetProperty("title").GetString() == title)).ToList();

    private static async Task<JsonElement> Run(Person p, int wait = 5200)
    {
        var r = await p.Post("/api/plan/run");
        if (r.Status == HttpStatusCode.TooManyRequests) { await Task.Delay(wait); r = await p.Post("/api/plan/run"); }
        Assert.Equal(HttpStatusCode.OK, r.Status);
        return r.Body;
    }

    // ---------- routines ----------

    [Fact]
    public async Task Routines_are_checked_and_belong_to_their_person()
    {
        await using var w = await StartAsync(connect: false);
        var made = await w.Anna.Post("/api/routines", Walk());
        Assert.Equal(HttpStatusCode.OK, made.Status);
        var id = made.Body.GetProperty("id").GetString();
        Assert.Equal("[]", (await w.Ben.Get("/api/routines")).Body.GetRawText());
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Put("/api/routines/" + id, Walk())).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Delete("/api/routines/" + id)).Status);

        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/routines", Walk(minutes: 90, from: 12, to: 13))).Status);                    // the window must hold the block
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/routines", Walk(minutes: 2))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/routines", Walk(from: 18, to: 12))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/routines", Walk(per: "week", times: 3, mask: 3))).Status);                   // three a week on two days
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/routines", Walk(mask: 0))).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/routines", new { title = "Break", kind = "break", minutes = 15, windowFrom = "09:00", windowTo = "18:00" })).Status);   // a break needs "after"
        Assert.Equal(HttpStatusCode.OK, (await w.Anna.Post("/api/routines", new { title = "Break", kind = "break", minutes = 15, afterWorkMinutes = 90, windowFrom = "09:00", windowTo = "18:00" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/routines", new { title = "", minutes = 15, windowFrom = "09:00", windowTo = "18:00" })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Delete("/api/routines/" + id)).Status);
    }

    // ---------- a plan ----------

    [Fact]
    public async Task A_plan_is_made_written_to_the_own_calendar_only_and_made_again_changes_nothing()
    {
        await using var w = await StartAsync();
        await w.Anna.Post("/api/routines", Walk());
        var first = await Run(w.Anna);
        Assert.InRange(first.GetProperty("created").GetInt32(), 13, 14);
        var blocks = await Blocks(w.Anna, "Walk (example)");
        Assert.All(blocks, b => { Assert.Equal("routine", b.GetProperty("kind").GetString()); Assert.True(b.GetProperty("pending").GetBoolean()); });
        Assert.Contains(blocks, b => b.GetProperty("start").GetDateTimeOffset() == At(1, 12));                   // tomorrow at noon (window starts at 12:00)

        await w.Round();                                                                                          // the one write path sends them
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        Assert.Equal(blocks.Count, w.Google.EventsOf("anna@example.com", own).Count(e => e.Title == "Walk (example)"));
        Assert.All(w.Google.Requests.Where(r => !r.StartsWith("GET") && r.Contains("/events")), r => Assert.True(r.Contains(own) || r.Contains(Uri.EscapeDataString(own)), r));   // only the own calendar

        var second = await Run(w.Anna);
        Assert.Equal((0, 0, 0), (second.GetProperty("created").GetInt32(), second.GetProperty("moved").GetInt32(), second.GetProperty("removed").GetInt32()));
        Assert.False(second.TryGetProperty("runId", out _));                                                         // no run was written
        Assert.Equal(blocks.Count, (await Blocks(w.Anna)).Count);
    }

    [Fact]
    public async Task A_date_that_comes_in_pushes_only_the_block_it_hits_and_says_why()
    {
        await using var w = await StartAsync();
        await w.Anna.Post("/api/routines", Walk());
        await Run(w.Anna);
        var before = (await Blocks(w.Anna)).ToDictionary(b => b.GetProperty("id").GetString()!, b => b.GetProperty("start").GetDateTimeOffset());
        await w.Anna.Post("/api/entries", new { title = "Dentist (example)", start = At(2, 11, 50).ToString("o"), end = At(2, 12, 40).ToString("o"), busy = true, kind = "appointment" });
        var run = await Run(w.Anna);
        Assert.Equal(1, run.GetProperty("moved").GetInt32());
        var after = (await Blocks(w.Anna)).ToDictionary(b => b.GetProperty("id").GetString()!, b => b.GetProperty("start").GetDateTimeOffset());
        Assert.Equal(before.Count, after.Count);
        Assert.Equal(1, after.Count(a => a.Value != before[a.Key]));                                              // all others stayed where they were
        var changes = (await w.Anna.Get("/api/plan/runs/" + run.GetProperty("runId").GetString())).Body.GetProperty("changes").EnumerateArray().ToList();
        var move = Assert.Single(changes);
        Assert.Equal("move", move.GetProperty("action").GetString());
        Assert.Equal("pushed_by_date", move.GetProperty("reason").GetString());
        Assert.Equal(At(2, 12, 55), move.GetProperty("after").GetProperty("start").GetDateTimeOffset());          // fifteen minutes of buffer after an appointment
    }

    [Fact]
    public async Task What_the_person_placed_or_decided_is_never_moved_and_the_day_is_not_laid_again()
    {
        await using var w = await StartAsync();
        await w.Anna.Post("/api/routines", Walk());
        await Run(w.Anna);
        var blocks = await Blocks(w.Anna);
        string Id(int day) => blocks.Single(b => b.GetProperty("start").GetDateTimeOffset() == At(day, 12)).GetProperty("id").GetString()!;

        // day 1: moved by hand; day 2: done; day 3: skipped; day 4: deleted
        var moved = await w.Anna.Put("/api/entries/" + Id(1), new { title = "Walk (example)", start = At(1, 16).ToString("o"), end = At(1, 16, 30).ToString("o"), busy = true });
        Assert.Equal(HttpStatusCode.OK, moved.Status);
        Assert.Equal("routine", moved.Body.GetProperty("kind").GetString());                                      // a block keeps its kind
        Assert.True(moved.Body.GetProperty("pinned").GetBoolean());
        Assert.Equal(HttpStatusCode.OK, (await w.Anna.Post($"/api/entries/{Id(2)}/state", new { state = "done" })).Status);
        Assert.Equal(HttpStatusCode.OK, (await w.Anna.Post($"/api/entries/{Id(3)}/state", new { state = "skipped" })).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Delete("/api/entries/" + Id(4))).Status);
        // a date lies on the moved block's place and on the done one's
        await w.Anna.Post("/api/entries", new { title = "Call (example)", start = At(1, 16).ToString("o"), end = At(1, 17).ToString("o"), busy = true });
        var run = await Run(w.Anna);
        Assert.Equal((0, 0, 0), (run.GetProperty("created").GetInt32(), run.GetProperty("moved").GetInt32(), run.GetProperty("removed").GetInt32()));
        var after = await Blocks(w.Anna);
        Assert.Contains(after, b => b.GetProperty("start").GetDateTimeOffset() == At(1, 16));                    // untouched
        Assert.Equal("done", after.Single(b => b.GetProperty("id").GetString() == Id(2)).GetProperty("state").GetString());
        Assert.Equal("skipped", after.Single(b => b.GetProperty("id").GetString() == Id(3)).GetProperty("state").GetString());
        Assert.DoesNotContain(after, b => b.GetProperty("id").GetString() == Id(4));                              // gone and not laid again
        Assert.DoesNotContain(after, b => DayPlanner.LocalDate(b.GetProperty("start").GetDateTimeOffset(), Berlin) == TodayLocal().AddDays(4));

        var stats = (await w.Anna.Get("/api/routines")).Body[0].GetProperty("stats");                             // skipped is counted
        Assert.Equal(JsonValueKind.Number, stats.GetProperty("monthSkipped").ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Post($"/api/entries/{Id(2)}/state", new { state = "planned" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post($"/api/entries/{Id(2)}/state", new { state = "gone" })).Status);
    }

    [Fact]
    public async Task A_block_nobody_decided_whose_day_is_over_becomes_skipped_and_is_counted()
    {
        await using var w = await StartAsync(connect: false);
        var id = (await w.Anna.Post("/api/routines", Walk())).Body.GetProperty("id").GetString();
        await w.Db.Data.ExecAsync("""
            insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, routine_id, plan_key)
            values ($1, $2, 'routine', 'routine', 'Walk (example)', $3, $4, 'Europe/Berlin', $5, $6)
            """, Ct, Guid.NewGuid(), w.Anna.Id, At(-2, 12), At(-2, 12, 30), Guid.Parse(id!), $"{Guid.Parse(id!):N}|{TodayLocal().AddDays(-2):yyyy-MM-dd}|0");
        await Run(w.Anna);
        Assert.Equal("skipped", await w.Db.Data.ScalarAsync<string>("select state from entry where user_id = $1 and starts_at < now()", Ct, w.Anna.Id));
        var stats = (await w.Anna.Get("/api/routines")).Body[0].GetProperty("stats");
        Assert.Equal(1, stats.GetProperty("monthSkipped").GetInt32());
        Assert.Equal(1, stats.GetProperty("monthTotal").GetInt32());
    }

    // ---------- undo ----------

    [Fact]
    public async Task A_run_is_taken_back_and_the_days_stay_free_and_what_was_edited_since_is_left_alone()
    {
        await using var w = await StartAsync();
        await w.Anna.Post("/api/routines", Walk());
        var run = await Run(w.Anna);
        await w.Round();
        var blocks = await Blocks(w.Anna);
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        Assert.Equal(blocks.Count, w.Google.EventsOf("anna@example.com", own).Count);

        // the person moves one block, then takes the whole run back
        var mine = blocks.Single(b => b.GetProperty("start").GetDateTimeOffset() == At(3, 12)).GetProperty("id").GetString();
        await w.Anna.Put("/api/entries/" + mine, new { title = "Walk (example)", start = At(3, 15).ToString("o"), end = At(3, 15, 30).ToString("o"), busy = true });
        var undo = await w.Anna.Post($"/api/plan/runs/{run.GetProperty("runId").GetString()}/undo");
        Assert.Equal(HttpStatusCode.OK, undo.Status);
        Assert.Equal(1, undo.Body.GetProperty("kept").GetInt32());                                                // the one edited since
        Assert.Equal(blocks.Count - 1, undo.Body.GetProperty("undone").GetInt32());
        var left = await Blocks(w.Anna);
        Assert.Single(left);
        Assert.Equal(mine, left[0].GetProperty("id").GetString());
        await w.Round();
        Assert.Single(w.Google.EventsOf("anna@example.com", own));                                                // Google follows through the queue
        Assert.Equal(HttpStatusCode.Conflict, (await w.Anna.Post($"/api/plan/runs/{run.GetProperty("runId").GetString()}/undo")).Status);   // once

        var again = await Run(w.Anna);                                                                            // planning again does not lay them again
        Assert.Equal(0, again.GetProperty("created").GetInt32());
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Post($"/api/plan/runs/{run.GetProperty("runId").GetString()}/undo")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Get($"/api/plan/runs/{run.GetProperty("runId").GetString()}")).Status);
    }

    [Fact]
    public async Task Taking_back_a_move_or_a_removal_puts_the_block_back_and_pins_it()
    {
        await using var w = await StartAsync();
        var id = (await w.Anna.Post("/api/routines", Walk())).Body.GetProperty("id").GetString();
        await Run(w.Anna);
        await w.Round();
        await w.Anna.Post("/api/entries", new { title = "Dentist (example)", start = At(2, 11, 50).ToString("o"), end = At(2, 12, 40).ToString("o"), busy = true, kind = "appointment" });
        var moveRun = await Run(w.Anna);
        var undoMove = await w.Anna.Post($"/api/plan/runs/{moveRun.GetProperty("runId").GetString()}/undo");
        Assert.Equal(1, undoMove.Body.GetProperty("undone").GetInt32());
        var back = (await Blocks(w.Anna)).Single(b => DayPlanner.LocalDate(b.GetProperty("start").GetDateTimeOffset(), Berlin) == TodayLocal().AddDays(2));
        Assert.Equal(At(2, 12), back.GetProperty("start").GetDateTimeOffset());                                  // back at noon, on the date's buffer: the person's decision
        Assert.True(back.GetProperty("pinned").GetBoolean());

        await w.Anna.Delete("/api/routines/" + id);                                                               // the routine goes: its blocks go too, as a run that can be taken back
        Assert.Single(await Blocks(w.Anna), b => b.GetProperty("start").GetDateTimeOffset() > DateTimeOffset.UtcNow);     // only the pinned one ahead remains (a block of today that is over stays: it is history)
    }

    // ---------- without Google, limits, two people ----------

    [Fact]
    public async Task Without_Google_blocks_are_kept_here_and_go_into_the_calendar_when_it_is_connected()
    {
        await using var w = await StartAsync(connect: false);
        await w.Anna.Post("/api/routines", Walk());
        await Run(w.Anna);
        var local = await Blocks(w.Anna);
        Assert.True(local.Count >= 13);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from outbox", Ct));
        Assert.Equal(local.Count, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where calendar_id is null and origin = 'routine'", Ct));

        Assert.Equal("ok", await w.Anna.ConnectAsync());
        await w.Round();                                                                                               // the first full read of the new calendar queues what it does not hold ...
        await w.Round();                                                                                               // ... and the next round sends it
        Assert.Equal(local.Count, w.Google.EventsOf("anna@example.com", w.Google.OwnCalendarId("anna@example.com")!).Count);
    }

    [Fact]
    public async Task What_does_not_fit_is_listed_with_its_reason()
    {
        await using var w = await StartAsync(connect: false);
        await w.Anna.Post("/api/routines", Walk("Big (example)", minutes: 300, from: 8, to: 20));              // more than the 240 minutes a day
        await w.Anna.Post("/api/routines", Walk("Small (example)", minutes: 60, from: 8, to: 20));
        await Run(w.Anna);
        var state = (await w.Anna.Get("/api/plan/state")).Body;
        var unplaced = state.GetProperty("unplaced").EnumerateArray().ToList();
        Assert.NotEmpty(unplaced);
        Assert.All(unplaced.Where(u => u.GetProperty("title").GetString() == "Big (example)"), u => Assert.Equal("daily_limit", u.GetProperty("reason").GetString()));
        Assert.Contains(unplaced, u => u.GetProperty("title").GetString() == "Big (example)");
        Assert.DoesNotContain(await Blocks(w.Anna), b => b.GetProperty("title").GetString() == "Big (example)");
        Assert.Equal("[]", (await w.Ben.Get("/api/plan/state")).Body.GetProperty("unplaced").GetRawText());     // not Ben's
    }

    [Fact]
    public async Task The_other_persons_shared_busy_time_is_avoided_but_never_shown_with_a_title()
    {
        await using var w = await StartAsync();
        var benOwn = (await w.Ben.Get("/api/calendars")).Body.EnumerateArray().Single(c => c.GetProperty("isOwn").GetBoolean()).GetProperty("id").GetString();
        await w.Ben.Put("/api/calendars/" + benOwn, new { sharedWithFamily = true, familyVisibility = "busy" });
        await w.Ben.Post("/api/entries", new { title = "Private (example)", start = At(1, 12).ToString("o"), end = At(1, 14).ToString("o"), busy = true });
        await w.Anna.Post("/api/routines", Walk());
        await Run(w.Anna);
        var tomorrow = (await Blocks(w.Anna)).Single(b => DayPlanner.LocalDate(b.GetProperty("start").GetDateTimeOffset(), Berlin) == TodayLocal().AddDays(1));
        Assert.Equal(At(1, 14, 10), tomorrow.GetProperty("start").GetDateTimeOffset());                          // after Ben's two hours and the buffer
        Assert.DoesNotContain("Private", (await w.Anna.Get("/api/plan/runs")).Body.GetRawText());
    }

    // ---------- when it plans by itself ----------

    [Fact]
    public async Task A_change_makes_a_plan_after_a_quiet_minute_and_not_before()
    {
        await using var w = await StartAsync(connect: false);
        await w.Anna.Post("/api/routines", Walk());
        await w.Db.Data.ExecAsync("update plan_state set last_morning_on = (now() at time zone 'utc')::date + 1", Ct);    // the morning run is another test's business
        await w.Planner.RunOnceAsync(Ct);
        Assert.Empty(await Blocks(w.Anna));                                                                       // too soon: less than a minute since the change
        Assert.True((await w.Anna.Get("/api/plan/state")).Body.GetProperty("waiting").GetBoolean());
        await w.Db.Data.ExecAsync("update plan_state set dirty_at = now() - interval '2 minutes'", Ct);
        await w.Planner.RunOnceAsync(Ct);
        Assert.NotEmpty(await Blocks(w.Anna));
        Assert.Equal("event", await w.Db.Data.ScalarAsync<string>("select by from plan_run where user_id = $1", Ct, w.Anna.Id));
        Assert.False((await w.Anna.Get("/api/plan/state")).Body.GetProperty("waiting").GetBoolean());
    }

    [Fact]
    public async Task Every_morning_a_plan_is_made_once()
    {
        await using var w = await StartAsync(connect: false);
        // a zone where it is already past five in the morning
        var zone = new[] { "Pacific/Kiritimati", "Asia/Dhaka", "Atlantic/South_Georgia" }.First(z => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(z)).Hour is >= 5 and <= 22);
        await w.Anna.Put("/api/settings/plan", new { zone, dayStart = "07:00", dayEnd = "21:00" });
        await w.Anna.Post("/api/routines", Walk());
        await w.Db.Data.ExecAsync("update plan_state set dirty_at = null", Ct);
        await w.Planner.RunOnceAsync(Ct);
        Assert.Equal("morning", await w.Db.Data.ScalarAsync<string>("select by from plan_run where user_id = $1 order by created_at limit 1", Ct, w.Anna.Id));
        var runs = await w.Db.Data.ScalarAsync<long>("select count(*) from plan_run", Ct);
        await w.Planner.RunOnceAsync(Ct);
        Assert.Equal(runs, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_run", Ct));              // not again the same day
    }

    [Fact]
    public async Task The_settings_are_checked_and_a_change_makes_the_plan_due()
    {
        await using var w = await StartAsync(connect: false);
        var ok = await w.Anna.Put("/api/settings/plan", new { zone = "Europe/Berlin", dayStart = "06:30", dayEnd = "22:00", maxPlannedMinutes = 180, bufferEventBefore = 5, horizonDays = 7 });
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        Assert.Equal(180, ok.Body.GetProperty("maxPlannedMinutes").GetInt32());
        Assert.Equal(30, ok.Body.GetProperty("bufferAppointmentBefore").GetInt32());                              // what was not sent stays
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Put("/api/settings/plan", new { zone = "Europe/Berlin", dayStart = "06:30", dayEnd = "22:00", maxPlannedMinutes = 5 })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Put("/api/settings/plan", new { zone = "Europe/Berlin", dayStart = "06:30", dayEnd = "22:00", horizonDays = 100 })).Status);
        Assert.True(await w.Db.Data.ScalarAsync<bool>("select dirty_at is not null from plan_state where user_id = $1", Ct, w.Anna.Id));
        await w.Anna.Post("/api/routines", Walk());
        await Run(w.Anna);
        Assert.InRange((await Blocks(w.Anna)).Count, 6, 7);                                                       // a horizon of seven days
        Assert.Equal("06:30", (await w.Anna.Get("/api/settings/plan")).Body.GetProperty("dayStart").GetString());
    }

    // ---------- from the security review of milestone 3 ----------

    [Fact]
    public async Task Reconnecting_to_a_kept_calendar_does_not_make_the_events_twice()
    {
        await using var w = await StartAsync();
        await w.Anna.Post("/api/routines", Walk());
        await Run(w.Anna);
        await w.Round();
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        var events = w.Google.EventsOf("anna@example.com", own).Count;
        Assert.True(events >= 13);
        await w.Anna.Post("/api/google/disconnect", new { deleteOwnCalendar = false });                                 // the calendar and its events stay at Google
        Assert.Equal("ok", await w.Anna.ConnectAsync());                                                                // the kept calendar is taken back
        await w.Round(); await w.Round(); await w.Round();
        Assert.Equal(events, w.Google.EventsOf("anna@example.com", own).Count);                                         // no second event for any block
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where origin = 'google' and user_id = $1", Ct, w.Anna.Id));   // and the old ones did not come back as somebody else's dates
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where origin = 'routine' and google_event_id is null and deleted_at is null", Ct));
    }


    [Fact]
    public async Task Runs_at_the_same_time_take_turns_and_never_make_a_name_twice()
    {
        await using var w = await StartAsync(connect: false);
        await w.Anna.Post("/api/routines", Walk());
        var service = w.App.Services.GetRequiredService<PlanService>();
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => service.RunAsync(w.Anna.Id, "person", Ct)));          // no unique violation, no 500
        Assert.Equal(await w.Db.Data.ScalarAsync<long>("select count(distinct plan_key) from entry where deleted_at is null", Ct), await w.Db.Data.ScalarAsync<long>("select count(*) from entry where deleted_at is null", Ct));
        Assert.True(await w.Db.Data.ScalarAsync<long>("select count(*) from entry where deleted_at is null", Ct) >= 13);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_run", Ct));                    // the others found nothing to do
    }

    [Fact]
    public async Task A_run_does_not_undo_what_the_person_did_meanwhile()
    {
        await using var w = await StartAsync(connect: false);
        await w.Anna.Post("/api/routines", Walk());
        await Run(w.Anna);
        var blocks = await Blocks(w.Anna);
        var victim = blocks.First(b => b.GetProperty("start").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddHours(2));
        var id = Guid.Parse(victim.GetProperty("id").GetString()!);
        var start = victim.GetProperty("start").GetDateTimeOffset(); var end = victim.GetProperty("end").GetDateTimeOffset();
        await w.Anna.Post($"/api/entries/{id}/state", new { state = "done" });                                         // the person finishes it after the planner has looked
        var store = w.App.Services.GetRequiredService<PlanStore>();
        var old = new ExistingRow(id, "k", Guid.NewGuid(), start, end, "planned", false, null, "Walk (example)");
        var runId = await store.ApplyAsync(w.Anna.Id, "person", "Europe/Berlin", null, [], [new PlanStore.Moved(old, start.AddHours(1), end.AddHours(1), "pushed_by_date")], [new PlanStore.Removed(old, "no_longer_fits")], null, DateTimeOffset.UtcNow, Ct);
        Assert.Null(runId);                                                                                            // everything was skipped: no run
        Assert.Equal("done", await w.Db.Data.ScalarAsync<string>("select state from entry where id = $1", Ct, id));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where id = $1 and deleted_at is not null", Ct, id));
        Assert.Equal(start.UtcDateTime, await w.Db.Data.ScalarAsync<DateTime>("select starts_at from entry where id = $1", Ct, id));
    }

    [Fact]
    public async Task Undoing_a_removal_after_the_name_was_made_again_does_not_fail_and_a_run_is_taken_back_once()
    {
        await using var w = await StartAsync(connect: false);
        var routine = (await w.Anna.Post("/api/routines", Walk())).Body.GetProperty("id").GetString();
        await Run(w.Anna);
        var first = (await Blocks(w.Anna)).Count;
        // the routine is paused: the next run removes its blocks; then it is switched on again and a run makes the same names again
        var body = (await w.Anna.Get("/api/routines")).Body[0].GetProperty("routine");
        await w.Anna.Put("/api/routines/" + routine, new { title = "Walk (example)", kind = "routine", minutes = 30, perPeriod = "day", times = 1, daysOfWeek = 127, windowFrom = "12:00", windowTo = "18:00", flexible = true, priority = 2, active = false });
        var removal = await Run(w.Anna);
        Assert.True(removal.GetProperty("removed").GetInt32() >= first - 1);
        await w.Anna.Put("/api/routines/" + routine, new { title = "Walk (example)", kind = "routine", minutes = 30, perPeriod = "day", times = 1, daysOfWeek = 127, windowFrom = "12:00", windowTo = "18:00", flexible = true, priority = 2, active = true });
        await Run(w.Anna);
        var again = (await Blocks(w.Anna)).Count;
        Assert.True(again >= first - 1);
        var undo = await w.Anna.Post($"/api/plan/runs/{removal.GetProperty("runId").GetString()}/undo");
        Assert.Equal(HttpStatusCode.OK, undo.Status);                                                                  // no unique violation
        Assert.True(undo.Body.GetProperty("kept").GetInt32() >= 1);
        Assert.Equal(again, (await Blocks(w.Anna)).Count);                                                             // nothing doubled

        // two undo calls at once: one wins, the other is told
        var target = (await Blocks(w.Anna)).Where(b => !b.GetProperty("pinned").GetBoolean() && b.GetProperty("start").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddHours(3)).OrderBy(b => b.GetProperty("start").GetDateTimeOffset()).First();
        var ts = target.GetProperty("start").GetDateTimeOffset();
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, busy, pinned) values ($1, $2, 'hand', 'event', 'Call (example)', $3, $4, 'Europe/Berlin', true, true)", Ct, Guid.NewGuid(), w.Anna.Id, ts.AddMinutes(-5), ts.AddMinutes(20));
        var moveRun = await Run(w.Anna);
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => w.Anna.Post($"/api/plan/runs/{moveRun.GetProperty("runId").GetString()}/undo")));
        Assert.Single(results, r => r.Status == HttpStatusCode.OK);
        Assert.Equal(2, results.Count(r => r.Status == HttpStatusCode.Conflict));
        Assert.NotNull(body.GetProperty("id").GetString());
    }

    [Fact]
    public async Task The_routine_limit_holds_against_parallel_requests_the_unplaced_list_is_capped_and_orphans_are_swept()
    {
        await using var w = await StartAsync(connect: false);
        var results = await Task.WhenAll(Enumerable.Range(0, 70).Select(i => w.Anna.Post("/api/routines", Walk("R" + i))));
        Assert.Equal(50, results.Count(r => r.Status == HttpStatusCode.OK));
        Assert.Equal(20, results.Count(r => r.Status == HttpStatusCode.Conflict));
        Assert.Equal(50, await w.Db.Data.ScalarAsync<long>("select count(*) from routine where user_id = $1", Ct, w.Anna.Id));

        // an unplaced list of any length is shown with at most 200 lines
        var rid = (await w.Anna.Get("/api/routines")).Body[0].GetProperty("routine").GetProperty("id").GetString();
        var many = "[" + string.Join(",", Enumerable.Range(0, 400).Select(i => $"{{\"routineId\":\"{rid}\",\"day\":\"2026-12-01\",\"reason\":\"no_free_window\",\"week\":false}}")) + "]";
        await w.Db.Data.ExecAsync("insert into plan_state (user_id, unplaced) values ($1, $2::jsonb) on conflict (user_id) do update set unplaced = $2::jsonb", Ct, w.Anna.Id, many);
        Assert.Equal(200, (await w.Anna.Get("/api/plan/state")).Body.GetProperty("unplaced").GetArrayLength());
    }

    [Fact]
    public async Task Blocks_whose_routine_vanished_are_swept_away_by_the_next_run()
    {
        await using var w = await StartAsync(connect: false);
        await w.Anna.Post("/api/routines", Walk());
        await Run(w.Anna);
        var before = (await Blocks(w.Anna)).Count;
        await w.Db.Data.ExecAsync("delete from routine where user_id = $1", Ct, w.Anna.Id);                       // the foreign key leaves the blocks without an owner
        var run = await Run(w.Anna);
        Assert.True(run.GetProperty("removed").GetInt32() >= before - 1);
        Assert.True((await Blocks(w.Anna)).Count <= 1);                                                            // maybe one that starts within half an hour
    }
}

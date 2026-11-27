using System.Net;
using System.Text.Json;
using Base.Data;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Planner;
using Calendar.Plans;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>Slice 5a: the hints about the plan and the plain overview of a day (pure rules), and what is stored and shown (database).</summary>
public class OverviewTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly DateOnly Day = new(2026, 3, 10);
    private static readonly PlanRules Rules = new(new(7, 0), new(21, 0), 240, 10, 10, 30, 15);

    private static DateTimeOffset At(int h, int m = 0) => DayPlanner.ToInstant(Day, new TimeOnly(h, m), Berlin);
    private static EntryDto E(string title, string origin, int h, int m, int minutes, string kind = "event", string state = "planned", bool allDay = false) =>
        new(Guid.NewGuid(), title, At(h, m), At(h, m).AddMinutes(minutes), allDay, true, origin, kind, false, true, true, false, false, state, null);

    // ---------- the hints ----------

    [Fact]
    public void A_block_on_a_date_overlaps_and_one_close_to_it_is_short_of_buffer()
    {
        var dates = new[] { new HintDate("Dentist (example)", At(10), At(11), "appointment"), new HintDate(null, At(15), At(16), "event") };
        var blocks = new[] { new HintBlock("Walk (example)", At(10, 30), At(11, 0)), new HintBlock("Reading (example)", At(11, 10), At(11, 40)), new HintBlock("Far away", At(13), At(13, 30)) };
        var w = PlanHints.Compute(blocks, dates, Rules, Berlin, []);
        Assert.Equal(2, w.Count);
        Assert.Equal(new PlanWarning("overlap", Day, "Walk (example)", "Dentist (example)"), w[0]);
        Assert.Equal(new PlanWarning("buffer", Day, "Reading (example)", "Dentist (example)", 10, 15), w[1]);         // the buffer after an appointment is 15, the gap 10
    }

    [Fact]
    public void The_buffer_before_a_date_counts_and_a_busy_time_without_a_title_has_no_name()
    {
        var w = PlanHints.Compute([new HintBlock("Walk", At(14, 55), At(15, 0))], [new HintDate(null, At(15), At(16), "event")], Rules, Berlin, []);
        Assert.Equal(new PlanWarning("buffer", Day, "Walk", null, 0, 10), Assert.Single(w));
        Assert.Empty(PlanHints.Compute([new HintBlock("Walk", At(14, 50), At(14, 50))], [new HintDate(null, At(15), At(16), "event")], Rules, Berlin, []));     // an empty block is nothing
        Assert.Empty(PlanHints.Compute([new HintBlock("Walk", At(14, 40), At(14, 50))], [new HintDate(null, At(15), At(16), "event")], Rules, Berlin, []));      // exactly the buffer is fine
    }

    [Fact]
    public void What_did_not_fit_is_a_hint_and_the_order_is_by_day_then_kind()
    {
        var w = PlanHints.Compute([new HintBlock("Walk", At(10), At(11))], [new HintDate("Date", At(10), At(11), "event")], Rules, Berlin,
            [new HintUnplaced("Tax", Day.AddDays(-1), "no_free_window"), new HintUnplaced("Gym", Day, "daily_limit")]);
        Assert.Equal(["unplaced", "overlap", "unplaced"], w.Select(x => x.Kind));
        Assert.Equal("no_free_window", w[0].Other);
    }

    // ---------- the overview ----------

    [Fact]
    public void The_overview_names_dates_the_walk_tasks_and_what_did_not_fit()
    {
        var entries = new[]
        {
            E("Dentist (example)", "google", 15, 0, 60, "appointment"), E("Holiday (example)", "fixed", 0, 0, 1440, allDay: true),
            E("Walk (example)", "routine", 12, 0, 30, "routine"), E("Break (example)", "routine", 10, 0, 15, "break"),
            E("Tax (example)", "task", 9, 0, 30, "other"), E("Skipped", "routine", 8, 0, 30, "routine", state: "skipped"),
        };
        var lines = DayOverview.Build(Day, Berlin, entries, ["Gym (example)"], new PlanWarning("buffer", Day, "Walk (example)", "Dentist (example)", 10, 15));
        Assert.Equal(["dates", "routines", "tasks", "unplaced", "warning"], lines.Select(l => l.Key));
        Assert.Equal(["Holiday (example)", "15:00 Dentist (example)"], lines[0].Items);                       // all day first, then by time
        Assert.Equal(["10:00 Break (example)", "12:00 Walk (example)"], lines[1].Items);                      // the skipped block is not there
        Assert.Equal(["09:00 Tax (example)"], lines[2].Items);
        Assert.Equal(["Gym (example)"], lines[3].Items);
        Assert.Equal(["buffer", "Walk (example)", "Dentist (example)", "10", "15"], lines[4].Items);
    }

    [Fact]
    public void An_empty_day_is_free_and_other_days_do_not_leak_in()
    {
        Assert.Equal("free", Assert.Single(DayOverview.Build(Day, Berlin, [], [], null)).Key);
        var other = new EntryDto(Guid.NewGuid(), "Tomorrow", At(9).AddDays(1), At(10).AddDays(1), false, true, "google", "event", false, true, true, false, false, "planned", null);
        Assert.Equal("free", Assert.Single(DayOverview.Build(Day, Berlin, [other], [], null)).Key);
        Assert.Equal("free", Assert.Single(DayOverview.Build(Day, Berlin, [], [], new PlanWarning("unplaced", Day, "x", "y"))).Key);         // "did not fit" has its own line, it is not the one warning
    }

    [Fact]
    public void The_overview_is_at_most_six_lines_and_600_characters_even_with_a_full_day_of_long_titles()
    {
        var long1 = new string('x', 200);
        var entries = Enumerable.Range(0, 30).Select(i => E(long1 + i, i % 3 == 0 ? "google" : i % 3 == 1 ? "routine" : "task", 7 + i / 3, 0, 20)).ToList();
        var lines = DayOverview.Build(Day, Berlin, entries, [long1, long1, long1, long1], new PlanWarning("overlap", Day, long1, long1));
        Assert.InRange(lines.Count, 1, DayOverview.MaxLines);
        Assert.True(DayOverview.Estimate(lines) <= DayOverview.MaxChars, "estimate " + DayOverview.Estimate(lines));
        Assert.All(lines.SelectMany(l => l.Items), s => Assert.True(s.Length <= DayOverview.TitleChars + 6));
        Assert.All(lines.Where(l => l.Key != "warning"), l => Assert.True(l.Items.Count <= DayOverview.MaxItems));
        Assert.Contains(lines, l => l.More > 0);                                                                  // what is left out is counted
    }

    // ---------- stored, shown, and kept apart ----------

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
        await anna.Put("/api/google/client", new { clientId = GoogleStandIn.ClientId, clientSecret = GoogleStandIn.ClientSecret });
        foreach (var p in new[] { anna, ben }) Assert.Equal("ok", await p.ConnectAsync());
        return new World(db, app, anna, ben);
    }

    private static object Walk() => new { title = "Walk (example)", kind = "routine", minutes = 30, perPeriod = "day", times = 1, daysOfWeek = 127, windowFrom = "07:00", windowTo = "20:00", flexible = true, priority = 2 };

    [Fact]
    public async Task The_morning_run_stores_the_plain_overview_and_the_endpoint_shows_it_or_makes_it()
    {
        await using var w = await StartAsync();
        // a zone where it is already past five in the morning
        var zone = new[] { "Pacific/Kiritimati", "Asia/Dhaka", "Atlantic/South_Georgia" }.First(z => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(z)).Hour is >= 5 and <= 22);
        var tz = TimeZoneInfo.FindSystemTimeZoneById(zone);
        var today = DayPlanner.LocalDate(DateTimeOffset.UtcNow, tz);
        await w.Anna.Put("/api/settings/plan", new { zone, dayStart = "00:00", dayEnd = "23:59" });
        await w.Anna.Post("/api/routines", Walk());
        await w.Db.Data.ExecAsync("update plan_state set dirty_at = null", Ct);
        await w.App.Services.GetRequiredService<PlanWorker>().RunOnceAsync(Ct);

        var row = await w.Db.Data.FirstAsync("select made_by, text from day_overview where user_id = $1 and day = $2", r => Tuple.Create(r.GetString(0), r.GetString(1)), Ct, w.Anna.Id, today);
        Assert.NotNull(row);
        Assert.Equal("plain", row!.Item1);
        Assert.Contains("routines", row.Item2);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from day_overview where user_id = $1", Ct, w.Ben.Id));       // only for the person it is made for

        var shown = await w.Anna.Get($"/api/overview?day={today:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, shown.Status);
        Assert.True(shown.Body.GetProperty("stored").GetBoolean());
        Assert.Equal("plain", shown.Body.GetProperty("madeBy").GetString());
        Assert.Equal("routines", shown.Body.GetProperty("lines")[0].GetProperty("key").GetString());

        // a day without a stored overview is made on the spot, and nothing is written
        var tomorrow = await w.Anna.Get($"/api/overview?day={today.AddDays(1):yyyy-MM-dd}");
        Assert.False(tomorrow.Body.GetProperty("stored").GetBoolean());
        Assert.Equal("routines", tomorrow.Body.GetProperty("lines")[0].GetProperty("key").GetString());
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from day_overview", Ct));

        // a change after the morning run shows at once: the plain overview is made from what is stored now
        await w.Db.Data.ExecAsync("update entry set deleted_at = now() where user_id = $1 and origin = 'routine'", Ct, w.Anna.Id);
        var changed = await w.Anna.Get($"/api/overview?day={today:yyyy-MM-dd}");
        Assert.True(changed.Body.GetProperty("stored").GetBoolean());
        Assert.DoesNotContain(changed.Body.GetProperty("lines").EnumerateArray(), l => l.GetProperty("key").GetString() == "routines");

        // the other person has no routine: a free day, not Anna's walk
        Assert.Equal("free", (await w.Ben.Get($"/api/overview?day={today:yyyy-MM-dd}")).Body.GetProperty("lines")[0].GetProperty("key").GetString());

        // a second morning run the same day changes nothing; the stored row is replaced, not doubled
        await w.Db.Data.ExecAsync("update plan_state set last_morning_on = null", Ct);
        await w.App.Services.GetRequiredService<PlanWorker>().RunOnceAsync(Ct);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from day_overview", Ct));
    }

    [Fact]
    public async Task The_overview_and_the_hints_check_their_input_and_need_a_session()
    {
        await using var w = await StartAsync();
        foreach (var bad in new[] { "/api/overview", "/api/overview?day=", "/api/overview?day=tomorrow", "/api/overview?day=1999-01-01", "/api/hints", "/api/hints?from=2026-03-10", "/api/hints?from=2026-03-10&to=2026-03-01", "/api/hints?from=2026-03-01&to=2026-04-30" })
            Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Get(bad)).Status);
        var anonymous = w.App.Http();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/overview?day=2026-03-10")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/hints?from=2026-03-10&to=2026-03-11")).StatusCode);
    }

    [Fact]
    public async Task A_date_put_on_a_block_shows_as_a_hint_for_that_person_only()
    {
        await using var w = await StartAsync();
        await w.Anna.Post("/api/routines", Walk());
        Assert.Equal(HttpStatusCode.OK, (await w.Anna.Post("/api/plan/run")).Status);
        var range = $"from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-1).ToString("o"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(10).ToString("o"))}";
        var block = (await w.Anna.Get("/api/entries?" + range)).Body.GetProperty("mine").EnumerateArray().First(e => e.GetProperty("origin").GetString() == "routine");
        Assert.Equal(HttpStatusCode.OK, (await w.Anna.Post("/api/entries", new { title = "Visit (example)", start = block.GetProperty("start").GetString(), end = block.GetProperty("end").GetString(), kind = "appointment" })).Status);
        var zone = GoogleWriter.Zone((await w.Anna.Get("/api/settings/plan")).Body.GetProperty("zone").GetString()!);
        var day = DayPlanner.LocalDate(block.GetProperty("start").GetDateTimeOffset(), zone);

        var hints = await w.Anna.Get($"/api/hints?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}");
        Assert.Equal(HttpStatusCode.OK, hints.Status);
        var first = hints.Body.GetProperty("warnings")[0];
        Assert.Equal("overlap", first.GetProperty("kind").GetString());
        Assert.Equal("Walk (example)", first.GetProperty("title").GetString());
        Assert.Equal("Visit (example)", first.GetProperty("other").GetString());
        Assert.Equal(0, (await w.Ben.Get($"/api/hints?from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}")).Body.GetProperty("warnings").GetArrayLength());

        // and it is the one warning of the day's overview
        var lines = (await w.Anna.Get($"/api/overview?day={day:yyyy-MM-dd}")).Body.GetProperty("lines").EnumerateArray().ToList();
        Assert.Equal("warning", lines[^1].GetProperty("key").GetString());
    }
}

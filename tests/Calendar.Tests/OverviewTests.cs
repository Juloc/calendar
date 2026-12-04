using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>The hints about the plan and the plain overview of a day (pure rules), and what is stored and shown (the services ReadHints and ReadOverview against a database).</summary>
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

    [Fact]
    public async Task The_morning_run_stores_the_plain_overview_and_the_service_shows_it_or_makes_it()
    {
        await using var w = await PlanWorld.StartAsync();
        // a zone where it is already past five in the morning
        var zone = new[] { "Pacific/Kiritimati", "Asia/Dhaka", "Atlantic/South_Georgia" }.First(z => TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(z)).Hour is >= 5 and <= 17);
        var tz = TimeZoneInfo.FindSystemTimeZoneById(zone);
        var today = DayPlanner.LocalDate(DateTimeOffset.UtcNow, tz);
        await w.SetSettings(w.Anna, s => s with { Zone = zone, DayStart = "00:00", DayEnd = "23:59" });
        await w.AddRoutine(w.Anna, PlanWorld.Walk(from: 7, to: 20));
        await w.Db.Data.ExecAsync("update plan_state set dirty_at = null", Ct);
        await w.Planner.RunOnceAsync(Ct);

        var row = await w.Db.Data.FirstAsync("select made_by, text from day_overview where user_id = $1 and day = $2", r => Tuple.Create(r.GetString(0), r.GetString(1)), Ct, w.Anna.Id, today);
        Assert.NotNull(row);
        Assert.Equal("plain", row!.Item1);
        Assert.Contains("routines", row.Item2);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from day_overview where user_id = $1", Ct, w.Ben.Id));       // only for the person it is made for

        async Task<OverviewView> Overview(Person p, DateOnly d) => PlanWorld.Ok(await p.Run(w.Svc<ReadOverview>(), new DayInput(d.ToString("yyyy-MM-dd"))));
        var shown = await Overview(w.Anna, today);
        Assert.True(shown.Stored);
        Assert.Equal("plain", shown.MadeBy);
        Assert.Equal("routines", shown.Lines![0].Key);

        // a day without a stored overview is made on the spot, and nothing is written
        var tomorrow = await Overview(w.Anna, today.AddDays(1));
        Assert.False(tomorrow.Stored);
        Assert.Equal("routines", tomorrow.Lines![0].Key);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from day_overview", Ct));

        // a change after the morning run shows at once: the plain overview is made from what is stored now
        await w.Db.Data.ExecAsync("update entry set deleted_at = now() where user_id = $1 and origin = 'routine'", Ct, w.Anna.Id);
        var changed = await Overview(w.Anna, today);
        Assert.True(changed.Stored);
        Assert.DoesNotContain(changed.Lines!, l => l.Key == "routines");

        // the other person has no routine: a free day, not Anna's walk
        Assert.Equal("free", (await Overview(w.Ben, today)).Lines![0].Key);

        // a second morning run the same day changes nothing; the stored row is replaced, not doubled
        await w.Db.Data.ExecAsync("update plan_state set last_morning_on = null", Ct);
        await w.Planner.RunOnceAsync(Ct);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from day_overview", Ct));
    }

    [Fact]
    public async Task The_overview_and_the_hints_check_their_input_and_need_the_permission()
    {
        await using var w = await PlanWorld.StartAsync();
        foreach (var bad in new[] { "", "tomorrow", "1999-01-01", "2026-3-10" })
            Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<ReadOverview>(), new DayInput(bad))).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<ReadOverview>(), new DayInput(null!))).Error!.Kind);
        foreach (var (from, to) in new[] { ("", ""), ("2026-03-10", ""), ("", "2026-03-10"), ("2026-03-10", "2026-03-01"), ("2026-03-01", "2026-04-30") })
            Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<ReadHints>(), new HintRange(from, to))).Error!.Kind);
        Assert.True((await w.Anna.Run(w.Svc<ReadHints>(), new HintRange("2026-03-01", "2026-03-14"))).Ok);                 // fourteen days are the most

        var nobody = await TestPeople.PersonAsync(w.App, "nobody", "guest");                                                // a role without the permission
        Assert.Equal(ErrorKind.Forbidden, (await nobody.Run(w.Svc<ReadOverview>(), new DayInput("2026-03-10"))).Error!.Kind);
        Assert.Equal(ErrorKind.Forbidden, (await nobody.Run(w.Svc<ReadHints>(), new HintRange("2026-03-10", "2026-03-11"))).Error!.Kind);
    }

    [Fact]
    public async Task A_date_put_on_a_block_shows_as_a_hint_for_that_person_only()
    {
        await using var w = await PlanWorld.StartAsync();
        await w.AddRoutine(w.Anna, PlanWorld.Walk(from: 7, to: 20));
        await w.Run(w.Anna);
        var block = (await w.Blocks(w.Anna)).First();
        Assert.True((await w.AddEntry(w.Anna, "Visit (example)", block.Start, block.End, "appointment")).Ok);
        var zone = GoogleZone(await w.App.Services.GetRequiredService<PlanSettingsStore>().GetAsync(w.Anna.Id, Ct));
        var day = DayPlanner.LocalDate(block.Start, zone);
        var range = new HintRange(day.ToString("yyyy-MM-dd"), day.ToString("yyyy-MM-dd"));

        var hints = PlanWorld.Ok(await w.Anna.Run(w.Svc<ReadHints>(), range));
        var first = hints.Warnings[0];
        Assert.Equal("overlap", first.Kind);
        Assert.Equal("Walk (example)", first.Title);
        Assert.Equal("Visit (example)", first.Other);
        Assert.Empty(PlanWorld.Ok(await w.Ben.Run(w.Svc<ReadHints>(), range)).Warnings);

        // and it is the one warning of the day's overview
        var lines = PlanWorld.Ok(await w.Anna.Run(w.Svc<ReadOverview>(), new DayInput(range.From))).Lines!;
        Assert.Equal("warning", lines[^1].Key);
    }

    private static TimeZoneInfo GoogleZone(PlanSettings s) => Calendar.Google.GoogleWriter.Zone(s.Zone);
}

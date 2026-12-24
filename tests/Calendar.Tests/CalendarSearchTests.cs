using Base.Accounts;
using Base.Core;
using Base.Service;
using Base.Data;
using Calendar.Fixed;
using Calendar.Planner;
using Calendar.Search;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

public sealed class CalendarSearchTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static Caller As(Person p, string role) => new(p.Id, role, p.Name, "en", Caller.DefaultTheme, null, Guid.Empty, "", false, Via: Via.Browser);

    [Fact]
    public async Task The_search_never_crosses_people_and_takes_percent_and_underscore_as_letters()
    {
        await using var w = await PlanWorld.StartAsync();
        async Task Add(Guid user, string title, string? place = null, string? notes = null) =>
            await w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, title, starts_at, ends_at, zone, location, notes) values ($1, $2, 'hand', $3, $4, $5, 'Europe/Berlin', $6, $7)",
                Ct, Guid.CreateVersion7(), user, title, PlanWorld.At(1, 9), PlanWorld.At(1, 10), place, notes);
        await Add(w.Anna.Id, "Dentist Alex", "Main Street");
        await Add(w.Anna.Id, "100% sure", notes: "a_b");
        await Add(w.Anna.Id, "100 percent sure");
        await Add(w.Ben.Id, "Dentist Sam");
        await w.Db.Data.ExecAsync("insert into routine (id, user_id, title, minutes, per_period, times, window_from, window_to) values ($1, $2, 'Stretching Paul', 20, 'day', 1, '07:00', '08:00')", Ct, Guid.CreateVersion7(), w.Ben.Id);
        await w.Db.Data.ExecAsync("insert into birthday (id, user_id, name, month, day) values ($1, $2, 'Sam Example', 3, 4)", Ct, Guid.CreateVersion7(), w.Ben.Id);
        var source = w.App.Services.GetRequiredService<CalendarSearchSource>();
        async Task<CalendarHits> Find(Person p, string role, string words) => await source.FindAsync(As(p, role), words, 8, Ct);

        var anna = await Find(w.Anna, "admin", "dentist");
        Assert.Equal(["Dentist Alex"], anna.Entries.Select(h => h.Title));
        Assert.Equal("/?view=day&date=" + PlanWorld.TodayLocal().AddDays(1).ToString("yyyy-MM-dd"), anna.Entries[0].Href);
        Assert.Contains("Main Street", anna.Entries[0].Sub);
        Assert.Equal(["Dentist Alex"], (await Find(w.Anna, "admin", "main street")).Entries.Select(h => h.Title));
        Assert.Equal(["Dentist Sam"], (await Find(w.Ben, "member", "dentist")).Entries.Select(h => h.Title));
        Assert.Empty((await Find(w.Anna, "admin", "stretching")).Routines);
        Assert.Empty((await Find(w.Anna, "admin", "sam")).Birthdays);
        Assert.Single((await Find(w.Ben, "member", "stretching")).Routines);
        Assert.Single((await Find(w.Ben, "member", "sam example")).Birthdays);

        Assert.Equal(["100% sure"], (await Find(w.Anna, "admin", "100%")).Entries.Select(h => h.Title));
        Assert.Equal(["100% sure"], (await Find(w.Anna, "admin", "a_b")).Entries.Select(h => h.Title));
        Assert.Empty((await Find(w.Anna, "admin", "%%")).Entries);
        Assert.Empty((await Find(w.Ben, "member", "_")).Entries);
    }

    [Fact]
    public async Task What_comes_next_stands_first_and_the_planners_blocks_are_not_hits_of_their_own()
    {
        await using var w = await PlanWorld.StartAsync();
        async Task Add(string origin, string title, int inDays) =>
            await w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, title, starts_at, ends_at, zone) values ($1, $2, $3, $4, $5, $6, 'Europe/Berlin')",
                Ct, Guid.CreateVersion7(), w.Anna.Id, origin, title, PlanWorld.At(inDays, 9), PlanWorld.At(inDays, 10));
        await Add("hand", "Walk far", 9);
        await Add("hand", "Walk soon", 2);
        await Add("hand", "Walk long ago", -9);
        await Add("hand", "Walk last week", -5);
        for (var i = 1; i <= 60; i++) await Add("routine", "Walk", i);          // more than one read of the search holds: they must not push the real entries out
        var source = w.App.Services.GetRequiredService<CalendarSearchSource>();
        Assert.Equal(["Walk soon", "Walk far", "Walk last week", "Walk long ago"], (await source.FindAsync(As(w.Anna, "admin"), "walk", 8, Ct)).Entries.Select(h => h.Title));
    }

    [Fact]
    public async Task A_near_hit_is_found_behind_more_than_a_page_of_far_ones_and_the_list_goes_on()
    {
        await using var w = await PlanWorld.StartAsync();
        async Task Add(string title, int inDays, string? recur = null) =>
            await w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, title, starts_at, ends_at, zone, recur) values ($1, $2, 'hand', $3, $4, $5, 'Europe/Berlin', $6)",
                Ct, Guid.CreateVersion7(), w.Anna.Id, title, PlanWorld.At(inDays, 9), PlanWorld.At(inDays, 10), recur);
        for (var i = 0; i < 60; i++) await Add("Swim far " + i.ToString("D2"), 100 + i);
        await Add("Swim tomorrow", 1);
        await Add("Swim daily", -400, "FREQ=DAILY");
        var source = w.App.Services.GetRequiredService<CalendarSearchSource>();

        var first = await source.FindAsync(As(w.Anna, "admin"), "swim", 20, Ct);
        Assert.Contains("Swim tomorrow", first.Entries.Take(2).Select(h => h.Title));
        Assert.Contains("Swim daily", first.Entries.Take(2).Select(h => h.Title));
        Assert.True(first.More);
        var second = await source.FindAsync(As(w.Anna, "admin"), "swim", 20, Ct, 20);
        Assert.Equal("Swim far 18", second.Entries[0].Title);
        var last = await source.FindAsync(As(w.Anna, "admin"), "swim", 20, Ct, 60);
        Assert.Equal(["Swim far 58", "Swim far 59"], last.Entries.Select(h => h.Title));
        Assert.False(last.More);

        var html = await w.Anna.GetPageAsync("/search?q=swim");
        Assert.Contains("page=2", html);
    }

    [Fact]
    public void A_birthday_leads_to_its_next_date_and_29_february_to_the_28th()
    {
        var today = new DateOnly(2026, 12, 22);
        Assert.Equal(new DateOnly(2027, 2, 28), CalendarSearchHits.Next(new BirthdayRow(Guid.Empty, "Paul", 2, 29, null), today));
        Assert.Equal(new DateOnly(2026, 12, 22), CalendarSearchHits.Next(new BirthdayRow(Guid.Empty, "Paul", 12, 22, null), today));
    }

    [Fact]
    public async Task The_search_page_shows_the_hits_and_only_the_persons_own()
    {
        await using var w = await PlanWorld.StartAsync();
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, title, starts_at, ends_at, zone) values ($1, $2, 'hand', 'Picnic Alex', $3, $4, 'Europe/Berlin')", Ct, Guid.CreateVersion7(), w.Ben.Id, PlanWorld.At(2, 9), PlanWorld.At(2, 10));
        var ben = await w.Ben.GetPageAsync("/search?q=picnic");
        Assert.Contains("Picnic Alex", ben);
        Assert.Matches("Nothing found|Nichts gefunden", await w.Ben.GetPageAsync("/search?q=nowhere"));          // in the language of the page
        Assert.DoesNotContain("Picnic Alex", await w.Anna.GetPageAsync("/search?q=picnic"));
        Assert.Contains("href=\"/search\"", await w.Ben.GetPageAsync("/"));
    }
}

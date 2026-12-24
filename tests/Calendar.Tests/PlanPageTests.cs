using System.Net;
using Base.Core;
using Base.Data;
using Base.Service;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>
/// The guard of the Plan, Changes and Run pages and of the pages of a routine: a person sees only their own routines and runs there, and another person's routine or run is not found (404, never "forbidden": the page does not say that it
/// exists). The pages are asked as a browser would ask: with the session cookie, and what comes back is the page's HTML.
/// </summary>
public class PlanPageTests
{
    private static async Task<(HttpStatusCode Status, string Html)> GetAsync(Person p, string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("Cookie", p.Cookie);
        var res = await p.Http.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public void The_notice_of_a_waiting_plan_shows_only_while_a_change_is_newer_than_the_last_plan()
    {
        var t = new DateTimeOffset(2026, 12, 12, 9, 0, 0, TimeSpan.Zero);
        Assert.False(PlanPending.Is(null, t));                      // nothing marked
        Assert.False(PlanPending.Is(t, t));                         // the change is part of the plan made at that moment
        Assert.False(PlanPending.Is(t.AddMinutes(-1), t));          // the change came before the plan
        Assert.True(PlanPending.Is(t.AddMinutes(1), t));            // changed after the plan: a new plan is due
        Assert.True(PlanPending.Is(t, null));                       // never planned
    }

    [Fact]
    public async Task A_person_sees_only_their_own_routines_and_runs_and_cannot_open_another_persons()
    {
        await using var w = await PlanWorld.StartAsync();
        var annas = await w.AddRoutine(w.Anna, PlanWorld.Walk("Annas walk (example)"));
        var bens = await w.AddRoutine(w.Ben, PlanWorld.Walk("Bens swim (example)"));
        await w.Run(w.Anna);                                                                         // a run of Anna's, with changes behind it
        var run = PlanWorld.Ok(await w.Anna.Run(w.Svc<ReadPlanRuns>(), new None())).Single();

        // the Plan page lists her routine and not his; his page the other way round
        var (status, html) = await GetAsync(w.Anna, "/plan");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Annas walk (example)", html);
        Assert.DoesNotContain("Bens swim", html);
        (status, html) = await GetAsync(w.Ben, "/plan");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Bens swim (example)", html);
        Assert.DoesNotContain("Annas walk", html);

        // the Changes page: her run is listed for her, and he has none
        var changes = (await GetAsync(w.Anna, "/changes")).Html;
        Assert.Contains($"/plan/runs/{run.Id}/undo", changes);                                         // she may write: her run is there with its undo
        Assert.DoesNotContain("/plan/runs/" + run.Id, (await GetAsync(w.Ben, "/changes")).Html);

        // the pages of her routine and of her run: found for her, not found for him (a post to change or delete would be as little found)
        foreach (var url in new[] { "/routines/" + annas.Id })
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(w.Anna, url)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(w.Ben, url)).Status);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(w.Anna, "/routines/" + bens.Id)).Status);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(w.Ben, "/routines/new")).Status);

        // what the pages did not touch
        Assert.Equal("Annas walk (example)", await w.Db.Data.ScalarAsync<string>("select title from routine where id = $1", PlanWorld.Ct, annas.Id));
    }

    private static async Task<HttpStatusCode> TapAsync(Person p, string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent([new("_token", await p.FormTokenAsync())]) };
        req.Headers.Add("Cookie", p.Cookie);
        req.Headers.Add("Origin", TestApp.Origin);
        return (await p.Http.SendAsync(req)).StatusCode;
    }

    [Fact]
    public async Task The_window_of_a_routine_says_its_values_shows_an_error_at_its_row_and_deletes_with_an_undo()
    {
        await using var w = await PlanWorld.StartAsync();
        var id = (await w.AddRoutine(w.Anna, PlanWorld.Walk("Annas walk (example)") with { Minutes = 50 })).Id;
        var page = "/routines/" + id;
        var html = (await GetAsync(w.Anna, page)).Html;
        foreach (var word in new[] { "50 Min", "täglich", "Jeden Tag", "12–18 Uhr", "Automatisch", "nichts Besonderes", "Letzte vier Wochen" }) Assert.Contains(word, html);
        Assert.DoesNotContain("fr invalid", html);

        var fields = new (string, string)[] { ("title", "Annas walk (example)"), ("kind", "routine"), ("minutes", "50"), ("perPeriod", "day"), ("times", "1"), ("days", "1"), ("windowFrom", "18:00"), ("windowTo", "12:00"), ("priority", "2"), ("flexible", "1"), ("active", "1") };
        (_, html) = await SettingsPageTests.PostAsync(w.Anna, page, page, fields);
        Assert.Contains("fr invalid", html);                                                          // the row of the time window opens with its error
        (_, html) = await SettingsPageTests.PostAsync(w.Anna, page, page, [.. fields.Where(f => f.Item1 != "days")]);
        Assert.Contains("fr invalid", html);                                                          // no day chosen: at the row of the days

        var (status, _) = await SettingsPageTests.PostAsync(w.Anna, page, page, [.. fields, ("act", "delete")]);
        Assert.Equal(HttpStatusCode.SeeOther, status);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(w.Anna, page)).Status);
        var mark = await w.Db.Data.ScalarAsync<int>("select revision from routine where id = $1", PlanWorld.Ct, id);
        Assert.Equal(HttpStatusCode.SeeOther, await TapAsync(w.Anna, $"/plan/act?do=undo-delete&id={id}&mark={mark}"));
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(w.Anna, page)).Status);
    }

    [Fact]
    public async Task The_week_ticks_in_one_tap_takes_the_free_place_and_keeps_old_addresses()
    {
        await using var w = await PlanWorld.StartAsync();
        var id = (await w.AddRoutine(w.Anna, PlanWorld.Walk("Annas walk (example)"))).Id;
        var paused = (await w.AddRoutine(w.Anna, PlanWorld.Walk("Annas swim (example)") with { Active = false })).Id;
        await w.Run(w.Anna);
        var today = PlanWorld.TodayLocal();
        var html = (await GetAsync(w.Anna, "/plan?view=tiles&filter=paused")).Html;          // an address of the old page
        Assert.Contains("data-swap=\"dm-r" + id.ToString("N") + "\"", html);
        Assert.Contains("data-swap=\"rt-grid\"", html);
        Assert.Contains("12–18 Uhr", html);
        Assert.Contains("Fortsetzen", html);
        Assert.DoesNotContain("data-swap=\"dm-r" + paused.ToString("N") + "\"><div class=\"dm-line\"><form", html);

        var day = today.AddDays(1).ToString("yyyy-MM-dd");          // tomorrow's block is planned whatever the hour now
        var week = DayPlanner.Monday(today.AddDays(1)).ToString("yyyy-MM-dd");
        var (status, _) = await SettingsPageTests.PostAsync(w.Anna, "/plan?w=" + week, "/plan/act", ("do", "tick"), ("id", id.ToString("D")), ("day", day));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where routine_id = $1 and state = 'done'", PlanWorld.Ct, id));
        var entry = await w.Db.Data.ScalarAsync<Guid>("select id from entry where routine_id = $1 and state = 'done'", PlanWorld.Ct, id);
        Assert.Equal(HttpStatusCode.SeeOther, await TapAsync(w.Anna, $"/plan/act?do=undo-tick&id={entry}&state=done&was=planned"));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where routine_id = $1 and state = 'done'", PlanWorld.Ct, id));

        (status, _) = await SettingsPageTests.PostAsync(w.Anna, "/plan", "/plan/act", ("do", "resume"), ("id", paused.ToString("D")));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        Assert.True(await w.Db.Data.ScalarAsync<bool>("select active from routine where id = $1", PlanWorld.Ct, paused));
        var mark = await w.Db.Data.ScalarAsync<int>("select revision from routine where id = $1", PlanWorld.Ct, paused);
        Assert.Equal(HttpStatusCode.SeeOther, await TapAsync(w.Anna, $"/plan/act?do=undo-resume&id={paused}&mark={mark}"));
        Assert.False(await w.Db.Data.ScalarAsync<bool>("select active from routine where id = $1", PlanWorld.Ct, paused));
    }

    [Fact]
    public async Task A_person_who_may_only_read_sees_the_list_of_runs_without_the_undo()
    {
        await using var w = await PlanWorld.StartAsync();
        await w.AddRoutine(w.Anna, PlanWorld.Walk("Annas walk (example)"));
        await w.Run(w.Anna);
        var run = PlanWorld.Ok(await w.Anna.Run(w.Svc<ReadPlanRuns>(), new None())).Single();
        // the person is made a "viewer" (no such role in the app: the table of roles is replaced in a second host on the same database, only for this test)
        await w.Db.Data.ExecAsync("update users set roles = '{viewer}' where id = $1", PlanWorld.Ct, w.Anna.Id);
        await using var readOnly = w.App.WithWebHostBuilder(b => b.ConfigureServices(s => s.AddSingleton(new Permissions(new Dictionary<string, string[]> { ["viewer"] = ["plans.read", "entries.read"] }))));
        var http = readOnly.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false, AllowAutoRedirect = false, BaseAddress = new Uri(TestApp.Origin) });
        var req = new HttpRequestMessage(HttpMethod.Get, "/changes");
        req.Headers.Add("Cookie", w.Anna.Cookie);
        var res = await http.SendAsync(req);
        var html = await res.Content.ReadAsStringAsync();
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Contains("Annas walk (example)", html);                                               // the list is there
        Assert.DoesNotContain("/undo", html);                                                          // the undo is not
    }
}

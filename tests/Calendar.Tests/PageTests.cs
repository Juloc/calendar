using System.Net;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>
/// The guard of the calendar's views (and the old addresses that lead to them): a person sees only their own entries there, and cannot open or change another person's entry through the page of an entry. The pages are asked as a real
/// browser would ask: with the session cookie, and what comes back is the page's HTML.
/// </summary>
public class PageTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static async Task<Guid> OwnCalendarAsync(TestDb db, Person p)
    {
        var id = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family, ai_visibility) values ($1, $2, $3, 'Plan (example)', 'owner', true, true, false, 'all')", Ct, id, p.Id, id + "@example.com");
        return id;
    }

    private static async Task<(HttpStatusCode Status, string Html)> GetAsync(Person p, string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("Cookie", p.Cookie);
        var res = await p.Http.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task A_person_sees_only_their_own_entries_in_every_view_of_the_calendar()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        await OwnCalendarAsync(db, anna);
        await OwnCalendarAsync(db, ben);

        // two entries on the same day, at the same hour (10:00 UTC is inside the local day of the default zone)
        var day = DateTimeOffset.UtcNow.Date.AddDays(1);
        var at = new DateTimeOffset(day.AddHours(10), TimeSpan.Zero);
        var mine = await anna.Run(app.Svc<AddEntry>(), new AddEntryInput("Annas dentist (example)", at.ToString("o"), at.AddHours(1).ToString("o")));
        var his = await ben.Run(app.Svc<AddEntry>(), new AddEntryInput("Bens meeting (example)", at.ToString("o"), at.AddHours(1).ToString("o")));
        Assert.True(mine.Ok && his.Ok, mine.Error?.Code + his.Error?.Code);
        var iso = day.ToString("yyyy-MM-dd");

        foreach (var url in new[] { "/?view=day&date=" + iso, "/?view=3day&date=" + iso, "/?view=week&date=" + iso, "/?view=day&date=" + iso + "&family=1", "/?view=week&date=" + iso + "&family=1", "/?view=agenda&date=" + iso, "/?view=month&date=" + iso })
        {
            var (status, html) = await GetAsync(anna, url);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains("Annas dentist (example)", html);                         // her entry is there ...
            Assert.DoesNotContain("Bens meeting", html);                              // ... his is not, not even as a busy time while his calendar is not shared

            (status, html) = await GetAsync(ben, url);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains("Bens meeting (example)", html);
            Assert.DoesNotContain("Annas dentist", html);
        }

        // the small new-entry dialog: "More options" is a quiet button at the start of the foot (base dev.74 keeps that foot in one row at 375)
        var (qs, quick) = await GetAsync(anna, "/entries/quick?day=" + iso);
        Assert.Equal(HttpStatusCode.OK, qs);
        var more = quick.IndexOf("href=\"/entries/new?day=" + iso, StringComparison.Ordinal);
        Assert.True(more >= 0, "More options link");
        var foot = quick.IndexOf("sheet-foot", StringComparison.Ordinal);
        Assert.True(foot >= 0 && more > foot, "More options is in the foot");
        Assert.DoesNotContain("<b-changed", quick);

        // the page of an entry: her entry is not found for him, and a post to change or delete it changes nothing
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(ben, "/entries/" + mine.Value.Id)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(ben, "/entries/" + mine.Value.Id + "/delete")).Status);
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(anna, "/entries/" + mine.Value.Id)).Status);
        Assert.Equal("Annas dentist (example)", await db.Data.ScalarAsync<string>("select title from entry where id = $1", Ct, mine.Value.Id));
    }

    [Fact]
    public async Task The_entry_links_and_the_plus_of_every_view_carry_the_view_as_from()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        await OwnCalendarAsync(db, anna);
        var day = DateTimeOffset.UtcNow.Date.AddDays(1);
        var at = new DateTimeOffset(day.AddHours(10), TimeSpan.Zero);
        var mine = await anna.Run(app.Svc<AddEntry>(), new AddEntryInput("From view (example)", at.ToString("o"), at.AddHours(1).ToString("o")));
        Assert.True(mine.Ok, mine.Error?.Code);
        var iso = day.ToString("yyyy-MM-dd");
        foreach (var view in new[] { "day", "3day", "week", "agenda", "month" })
        {
            var (status, html) = await GetAsync(anna, "/?view=" + view + "&date=" + iso);
            Assert.Equal(HttpStatusCode.OK, status);
            var from = "%2F%3Fview%3D" + view + "%26date%3D" + iso;
            Assert.Contains("href=\"/entries/quick?day=", html);          // the small dialog of a new entry (data-dialog); "More options" leads on to /entries/new
            Assert.DoesNotContain("app-fab", html);
            Assert.Contains("from=" + from, html);
            if (view != "month") Assert.Contains("/entries/" + mine.Value.Id.ToString("D") + "?from=" + from, html);
        }
        var back = "%2F%3Fview%3Dweek%26date%3D" + iso + "%26family%3D1";
        Assert.Contains("/entries/" + mine.Value.Id.ToString("D") + "?from=" + back, (await GetAsync(anna, "/?view=week&date=" + iso + "&family=1")).Html);
        var (_, sheet) = await GetAsync(anna, "/entries/" + mine.Value.Id.ToString("D") + "?from=" + back);
        Assert.Contains("action=\"/entries/" + mine.Value.Id.ToString("D") + "/delete\"", sheet);          // a single entry is deleted by a post at once, from the view it was opened from
        Assert.Contains("name=\"from\" value=\"/?view=week&amp;date=" + iso + "&amp;family=1\"", sheet);
    }

    [Fact]
    public async Task The_count_of_entries_that_fail_to_reach_Google_counts_only_the_persons_own_rows()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        await OwnCalendarAsync(db, anna);
        await OwnCalendarAsync(db, ben);
        var at = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(10), TimeSpan.Zero);
        var mine = await anna.Run(app.Svc<AddEntry>(), new AddEntryInput("Annas (example)", at.ToString("o"), at.AddHours(1).ToString("o")));
        var his = await ben.Run(app.Svc<AddEntry>(), new AddEntryInput("Bens (example)", at.ToString("o"), at.AddHours(1).ToString("o")));
        Assert.True(mine.Ok && his.Ok);
        Assert.Equal(0, (await anna.Run(app.Svc<ReadSendFailures>(), new None())).Value.Count);       // a first try is not a failure
        await db.Data.ExecAsync("update outbox set attempts = 3, last_error = 'NotFound'", Ct);        // both keep failing
        var seen = (await anna.Run(app.Svc<ReadSendFailures>(), new None())).Value;
        Assert.Equal(1, seen.Count);                                                                      // hers only, not his
        Assert.True(seen.OwnCalendarMissing);
        Assert.True((await anna.Run(app.Svc<ReadEntryFailing>(), mine.Value.Id)).Value);
        Assert.False((await anna.Run(app.Svc<ReadEntryFailing>(), his.Value.Id)).Value);               // an entry of his says nothing to her
    }
}

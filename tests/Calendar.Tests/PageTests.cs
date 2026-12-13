using System.Net;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>
/// The guard of the Day and Week pages (work package 8 of docs/migration-1.0.md): a person sees only their own entries there, and cannot open or change another person's entry through the page of an entry. The pages are asked as a real
/// browser would ask: with the session cookie, and what comes back is the page's HTML.
/// </summary>
public class PageTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static async Task<Guid> OwnCalendarAsync(TestDb db, Person p)
    {
        var id = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family) values ($1, $2, $3, 'Plan (example)', 'owner', true, true, false)", Ct, id, p.Id, id + "@example.com");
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
    public async Task A_person_sees_only_their_own_entries_on_the_Day_and_the_Week_page()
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
        var mine = await anna.Run(app.Svc<AddEntry>(), new EntryInput("Annas dentist (example)", at.ToString("o"), at.AddHours(1).ToString("o")));
        var his = await ben.Run(app.Svc<AddEntry>(), new EntryInput("Bens meeting (example)", at.ToString("o"), at.AddHours(1).ToString("o")));
        Assert.True(mine.Ok && his.Ok, mine.Error?.Code + his.Error?.Code);
        var iso = day.ToString("yyyy-MM-dd");

        foreach (var url in new[] { "/day?day=" + iso, "/week?day=" + iso, "/day?day=" + iso + "&family=1", "/week?day=" + iso + "&family=1", "/?from=" + iso, "/month?m=" + iso[..7] })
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

        // the small new-entry dialog: "More options" is a link in the body, so the foot holds only Cancel and Add (three foot buttons overflow at 375 px)
        var (qs, quick) = await GetAsync(anna, "/entries/quick?day=" + iso);
        Assert.Equal(HttpStatusCode.OK, qs);
        var more = quick.IndexOf("href=\"/entries/new?day=" + iso, StringComparison.Ordinal);
        Assert.True(more >= 0 && more < quick.IndexOf("</form>", StringComparison.Ordinal) + 400, "More options link");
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
        var mine = await anna.Run(app.Svc<AddEntry>(), new EntryInput("From view (example)", at.ToString("o"), at.AddHours(1).ToString("o")));
        Assert.True(mine.Ok, mine.Error?.Code);
        var iso = day.ToString("yyyy-MM-dd");
        foreach (var (url, from) in new[] { ("/day?day=" + iso, "%2Fday%3Fday%3D" + iso), ("/week?day=" + iso, "%2Fweek%3Fday%3D" + iso), ("/?from=" + iso, "%2F%3Fday%3D" + iso), ("/month?m=" + iso[..7], "%2Fmonth%3Fday%3D" + iso[..7] + "-01") })
        {
            var (status, html) = await GetAsync(anna, url);
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains("href=\"/entries/quick?day=", html);          // the small dialog of a new entry (data-dialog); "More options" leads on to /entries/new
            Assert.Contains("pill-add", html);                 // the base's round "+" of the pill (the primary link of the page's ActionBar) carries the address with from
            Assert.DoesNotContain("app-fab", html);
            Assert.Contains("from=" + from, html);
            if (!url.StartsWith("/month")) Assert.Contains("/entries/" + mine.Value.Id.ToString("D") + "?from=" + from, html);
        }
        var (_, sheet) = await GetAsync(anna, "/entries/" + mine.Value.Id.ToString("D") + "?from=%2Fday%3Fday%3D" + iso);
        Assert.Contains("action=\"/entries/" + mine.Value.Id.ToString("D") + "/delete\"", sheet);          // a single entry is deleted by a post at once, from the view it was opened from
        Assert.Contains("name=\"from\" value=\"/day?day=" + iso, sheet);
        var id = mine.Value.Id.ToString("D");
        Assert.Contains("<button", sheet);
        Assert.Contains("formaction=\"/entries/" + id + "/delete\"", sheet);          // the dialog page posts to the submitter's formaction (DialogHost): the trash button must carry it
        Assert.Contains("formaction=\"/entries/" + id + "/state\"", sheet);           // and so must Done, Skip, Open again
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
        var mine = await anna.Run(app.Svc<AddEntry>(), new EntryInput("Annas (example)", at.ToString("o"), at.AddHours(1).ToString("o")));
        var his = await ben.Run(app.Svc<AddEntry>(), new EntryInput("Bens (example)", at.ToString("o"), at.AddHours(1).ToString("o")));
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

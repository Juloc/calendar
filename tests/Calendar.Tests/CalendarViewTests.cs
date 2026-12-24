using System.Net;
using Base.Data;
using Microsoft.Extensions.DependencyInjection;
using Calendar.Pages;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>The one calendar page: what its address means, the steps and the date words of each view, the old addresses, the family choice and the all-day row.</summary>
public class CalendarViewTests
{
    private static DateOnly D(string iso) => DateOnly.ParseExact(iso, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<(HttpStatusCode Status, string Html, string? Location)> GetAsync(Person p, string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("Cookie", p.Cookie);
        var res = await p.Http.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync(), res.Headers.Location?.ToString());
    }

    [Theory]
    [InlineData(null, CalView.Day)]
    [InlineData("", CalView.Day)]
    [InlineData("WEEK", CalView.Day)]
    [InlineData("3day", CalView.ThreeDay)]
    [InlineData("week", CalView.Week)]
    [InlineData("month", CalView.Month)]
    [InlineData("year", CalView.Year)]
    [InlineData("agenda", CalView.Agenda)]
    public void A_wrong_view_falls_back_to_the_day(string? text, CalView view) => Assert.Equal(view, CalendarViews.Parse(text));

    [Theory]
    [InlineData(null, 14)]
    [InlineData("x", 14)]
    [InlineData("-28", 14)]
    [InlineData("28", 28)]
    [InlineData("30", 28)]
    [InlineData("900", 42)]
    public void The_overview_holds_whole_steps_inside_the_limit(string? text, int days) => Assert.Equal(days, CalendarViews.Days(text));

    [Theory]
    [InlineData(CalView.Day, "2026-12-31", 1, "2027-01-01")]
    [InlineData(CalView.ThreeDay, "2026-12-22", -1, "2026-12-19")]
    [InlineData(CalView.Week, "2026-12-22", 1, "2026-12-29")]
    [InlineData(CalView.Month, "2027-01-31", 1, "2027-02-28")]
    [InlineData(CalView.Year, "2028-02-29", 1, "2029-02-28")]
    [InlineData(CalView.Agenda, "2026-12-22", 1, "2027-01-05")]
    [InlineData(CalView.Year, "2099-06-01", 1, "2099-06-01")]
    public void Back_and_forward_step_by_the_view(CalView view, string from, int direction, string to) => Assert.Equal(D(to), CalendarViews.Move(view, D(from), direction));

    [Fact]
    public void Each_view_reads_its_own_range()
    {
        Assert.Equal((D("2026-12-21"), D("2026-12-28")), CalendarViews.Range(CalView.Week, D("2026-12-27")));
        Assert.Equal((D("2026-11-30"), D("2027-01-04")), CalendarViews.Range(CalView.Month, D("2026-12-27")));          // whole weeks, with the neighbouring months
        Assert.Equal((D("2026-12-27"), D("2026-12-30")), CalendarViews.Range(CalView.ThreeDay, D("2026-12-27")));
        Assert.Equal((D("2026-12-27"), D("2027-01-24")), CalendarViews.Range(CalView.Agenda, D("2026-12-27"), 28));
    }

    [Fact]
    public async Task The_bar_words_the_date_as_the_view_shows_it()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var set = app.Services.GetRequiredService<Base.Ui.TextCatalog>().For("de", null);
        string Say(CalView view, string date, bool phone = false) => CalendarViews.Label(set, view, D(date), phone);
        Assert.Equal("Dienstag, 22. Dezember 2026", Say(CalView.Day, "2026-12-22"));
        Assert.Equal("21.–27. Dezember 2026 · KW 52", Say(CalView.Week, "2026-12-22"));
        Assert.Equal("22.–24. Dezember 2026", Say(CalView.ThreeDay, "2026-12-22"));
        Assert.Equal("30. Dezember 2026 – 1. Januar 2027", Say(CalView.ThreeDay, "2026-12-30"));
        Assert.Equal("Dezember 2026", Say(CalView.Month, "2026-12-22"));
        Assert.Equal("Dezember 2026", Say(CalView.Agenda, "2026-12-22"));
        Assert.Equal("2026", Say(CalView.Year, "2026-12-22"));
        Assert.DoesNotContain("2026", Say(CalView.Week, "2026-12-22", phone: true));
        Assert.Equal("31.12.–2.1.", Say(CalView.ThreeDay, "2026-12-31", phone: true));          // one line of a phone
    }

    [Fact]
    public async Task The_old_addresses_lead_to_the_calendar_with_day_and_family_and_a_wrong_value_is_no_error()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        foreach (var (old, to) in new[]
        {
            ("/day?day=2026-12-14", "/?view=day&date=2026-12-14"), ("/week?day=2026-12-14&family=1", "/?view=week&date=2026-12-14&family=1"), ("/month?m=2026-12", "/?view=month&date=2026-12-01"),
            ("/week", "/?view=week"), ("/day?day=nonsense&family=1", "/?view=day&family=1"),
        })
        {
            var (status, _, location) = await GetAsync(anna, old);
            Assert.True((int)status is 302 or 303, old + " " + status);
            Assert.Equal(to, location);
        }
        foreach (var url in new[] { "/?view=nope&date=2026-99-99", "/?view=agenda&n=abc", "/?view=year&date=1-1-1", "/date?view=nope&date=x", "/plan?view=x&filter=y", "/?view=day" })
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(anna, url)).Status);
    }

    [Fact]
    public async Task The_family_choice_shows_shared_busy_time_and_the_all_day_row_holds_all_day_entries()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        var calendar = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family, family_visibility, ai_visibility) values ($1, $2, $3, 'Shared (example)', 'owner', true, true, true, 'busy', 'all')", CancellationToken.None, calendar, ben.Id, calendar + "@example.com");
        await db.Data.ExecAsync("insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, zone) values (gen_random_uuid(), $1, $2, 'google', 'event', 'Secret (example)', '2026-12-14T10:00Z', '2026-12-14T11:00Z', 'Europe/Berlin')", CancellationToken.None, ben.Id, calendar);
        await db.Data.ExecAsync("insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, all_day, zone) values (gen_random_uuid(), $1, 'hand', 'event', 'All day thing (example)', '2026-12-13T23:00Z', '2026-12-14T23:00Z', true, 'Europe/Berlin')", CancellationToken.None, anna.Id);

        var week = (await GetAsync(anna, "/?view=week&date=2026-12-14")).Html;
        Assert.Contains("All day thing (example)", week);
        Assert.Contains("ad-cell", week);
        Assert.DoesNotContain("is-busy", week);
        var family = (await GetAsync(anna, "/?view=week&date=2026-12-14&family=1")).Html;
        Assert.Contains("is-busy", family);
        Assert.DoesNotContain("Secret", family);
        // the year view marks the day, without and with the family
        var year = (await GetAsync(anna, "/?view=year&date=2026-01-01&family=1")).Html;
        Assert.Matches("class=\"ym-d busy\" href=\"/\\?view=day&amp;date=2026-12-14&amp;family=1\"", year);
        Assert.DoesNotMatch("class=\"ym-d busy\" href=\"/\\?view=day&amp;date=2026-12-16&amp;", year);
    }

    [Fact]
    public async Task A_day_with_nothing_but_a_routine_has_no_dot_in_the_year_view()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        foreach (var (origin, kind, day) in new[] { ("routine", "routine", "2026-12-15"), ("hand", "event", "2026-12-16") })
            await db.Data.ExecAsync($"insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone) values (gen_random_uuid(), $1, '{origin}', '{kind}', 'Example', '{day}T10:00Z', '{day}T11:00Z', 'Europe/Berlin')", CancellationToken.None, anna.Id);

        var year = (await GetAsync(anna, "/?view=year&date=2026-01-01")).Html;
        Assert.Matches("class=\"ym-d busy\" href=\"/\\?view=day&amp;date=2026-12-16", year);
        Assert.DoesNotMatch("class=\"ym-d busy\" href=\"/\\?view=day&amp;date=2026-12-15", year);
    }
}

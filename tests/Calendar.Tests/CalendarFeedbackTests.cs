using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Base.Data;

namespace Calendar.Tests;

/// <summary>What the calendar draws after the owner's first look (made-up persons Anna and Ben): month chips and bars, calendar stripes, the all-day row, clashes, the dots of the year and the menu of the calendar list.</summary>
public partial class CalendarFeedbackTests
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
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        return new World(db, app, anna, ben);
    }

    private static async Task<Guid> CalendarAsync(World w, Person p, string name, int colour, bool shared = false, string visibility = "all")
    {
        var id = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, is_extra, chosen, ai_visibility, shared_with_family, family_visibility, color_choice) values ($1, $2, $3, $4, 'owner', true, true, true, 'none', $5, $6, $7)",
            Ct, id, p.Id, id + "@example.com", name, shared, visibility, colour);
        return id;
    }

    /// <summary>An entry of Berlin's wall clock, from <paramref name="from"/> to <paramref name="to"/> ("2027-03-10T09:00").</summary>
    private static async Task<Guid> EntryAsync(World w, Person p, string title, string from, string to, Guid? calendar = null, bool allDay = false, string origin = "hand", string? colour = null, string state = "planned", bool busy = true)
    {
        var id = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("""
            insert into entry (id, user_id, calendar_id, google_event_id, origin, kind, title, starts_at, ends_at, all_day, zone, color, state, busy)
            values ($1, $2, $3, case when $3::uuid is null then null else $1::text end, $4, 'event', $5, ($6::timestamp at time zone 'Europe/Berlin'), ($7::timestamp at time zone 'Europe/Berlin'), $8, 'Europe/Berlin', $9, $10, $11)
            """, Ct, id, p.Id, calendar, origin, title, DateTime.Parse(from, CultureInfo.InvariantCulture), DateTime.Parse(to, CultureInfo.InvariantCulture), allDay, colour, state, busy);
        return id;
    }

    private static async Task<string> Page(Person p, string url)
    {
        var (status, html) = await SettingsPageTests.GetAsync(p, url);
        Assert.Equal(HttpStatusCode.OK, status);
        return WebUtility.HtmlDecode(html);
    }

    /// <summary>The drawn view only: the calendar list and the small month stand outside it.</summary>
    private static string View(string html) => Regex.Match(html, "data-swap=\"cal-view\".*?data-swap=\"cal-mini\"", RegexOptions.Singleline) is { Success: true } m ? m.Value : html;

    private static int Count(string html, string pattern) => Regex.Matches(html, pattern).Count;

    [Fact]
    public async Task A_stripe_marks_the_calendar_only_when_the_entry_has_another_colour_of_its_own()
    {
        await using var w = await StartAsync();
        var sport = await CalendarAsync(w, w.Anna, "Sport (example)", 4);
        await EntryAsync(w, w.Anna, "Plain (example)", "2027-03-10T08:00", "2027-03-10T09:00", sport);
        // tomato is 8, the calendar is 4; peacock is 4 and so no other colour
        await EntryAsync(w, w.Anna, "Red (example)", "2027-03-10T10:00", "2027-03-10T11:00", sport, colour: "tomato");
        await EntryAsync(w, w.Anna, "Same (example)", "2027-03-10T12:00", "2027-03-10T13:00", sport, colour: "peacock");

        foreach (var view in new[] { "day", "week", "month", "agenda" })
        {
            var html = View(await Page(w.Anna, "/?view=" + view + "&date=2027-03-10"));
            // the overview is written twice: below 1280 px and beside the chosen entry
            Assert.Equal((view, view == "agenda" ? 2 : 1), (view, Count(html, "edged edge-4")));
        }
    }

    [Fact]
    public async Task The_all_day_row_draws_one_bar_square_at_the_edges_and_leads_to_the_day_when_full()
    {
        await using var w = await StartAsync();
        await EntryAsync(w, w.Anna, "Trip (example)", "2027-03-05T00:00", "2027-03-17T00:00", allDay: true);
        foreach (var n in new[] { 1, 2, 3, 4, 5 }) await EntryAsync(w, w.Anna, "Extra " + n + " (example)", "2027-03-10T00:00", "2027-03-11T00:00", allDay: true);

        var week = View(await Page(w.Anna, "/?view=week&date=2027-03-10"));
        Assert.Equal(1, Count(week, "class=\"wd-t\">Trip "));
        Assert.Contains("href=\"/?view=day&date=2027-03-10\"", week);
        Assert.Matches("\\+\\d", week);
        var three = View(await Page(w.Anna, "/?view=3day&date=2027-03-10"));
        Assert.Equal(1, Count(three, "class=\"wd-t\">Trip "));
    }

    [Fact]
    public async Task A_night_shift_does_not_open_the_day_at_midnight()
    {
        await using var w = await StartAsync();
        await EntryAsync(w, w.Anna, "Shift (example)", "2027-03-09T22:00", "2027-03-10T04:30");
        await EntryAsync(w, w.Anna, "Taxi (example)", "2027-03-10T03:00", "2027-03-10T03:30");
        await EntryAsync(w, w.Anna, "Early (example)", "2027-03-10T05:30", "2027-03-10T06:30");

        foreach (var view in new[] { "day", "week" })
        {
            var html = View(await Page(w.Anna, "/?view=" + view + "&date=2027-03-10"));
            Assert.Contains("data-from=\"300\"", html);                                   // 05:00, for the early entry; not 00:00
            Assert.DoesNotContain(">04:00<", html);
            Assert.Matches("wd-early[^>]*>\\s*<span class=\"wd-t\">Shift \\(example\\) (bis|until) 04:30<", html);
            Assert.Contains("<span class=\"wd-t\">03:00 Taxi (example)<", html);
            Assert.Equal(view == "week" ? 2 : 1, Count(html, "class=\"tg-block"));          // the shift's evening on the 9th and the early entry
        }
    }

    [Fact]
    public async Task A_block_on_another_entry_says_so_in_the_views_and_in_its_window()
    {
        await using var w = await StartAsync();
        await EntryAsync(w, w.Anna, "Dentist (example)", "2027-03-10T09:00", "2027-03-10T11:00");
        var block = await EntryAsync(w, w.Anna, "Run (example)", "2027-03-10T10:00", "2027-03-10T12:00", origin: "routine");

        foreach (var view in new[] { "day", "week" })
        {
            var html = View(await Page(w.Anna, "/?view=" + view + "&date=2027-03-10"));
            Assert.Equal((view, 1), (view, Count(html, "class=\"tg-alert\"")));
            Assert.Contains("Liegt auf „Dentist (example)“", html);
        }
        Assert.Contains("Liegt auf „Dentist (example)“", await Page(w.Anna, "/entries/" + block.ToString("D")));
    }

    /// <summary>The colours of the dots of a day in the year view ("4,8"), empty without any.</summary>
    private static string Dots(string html, string day)
    {
        var m = Regex.Match(html, "class=\"ym-d[^\"]*\" href=\"/\\?view=day&date=" + day + "[^\"]*\"[^>]*>\\d+<span class=\"day-dots\"[^>]*>(.*?)</span>");
        return string.Join(',', Regex.Matches(m.Groups[1].Value, "cat-(\\d)").Select(x => x.Groups[1].Value));
    }

    [Fact]
    public async Task The_year_has_one_dot_for_each_colour_of_a_day_at_most_three_and_only_of_what_is_drawn()
    {
        await using var w = await StartAsync();
        var sport = await CalendarAsync(w, w.Anna, "Sport (example)", 4);
        var school = await CalendarAsync(w, w.Anna, "School (example)", 7);
        var shared = await CalendarAsync(w, w.Ben, "Ben (example)", 0, shared: true);
        await EntryAsync(w, w.Anna, "First (example)", "2027-03-10T07:00", "2027-03-10T08:00", school);
        await EntryAsync(w, w.Anna, "Second (example)", "2027-03-10T09:00", "2027-03-10T10:00", sport);
        await EntryAsync(w, w.Anna, "Again (example)", "2027-03-10T10:00", "2027-03-10T11:00", sport);
        await EntryAsync(w, w.Anna, "Red (example)", "2027-03-10T12:00", "2027-03-10T13:00", sport, colour: "tomato");
        await EntryAsync(w, w.Anna, "Fourth (example)", "2027-03-10T14:00", "2027-03-10T15:00", sport, colour: "banana");
        await EntryAsync(w, w.Anna, "Run (example)", "2027-03-11T07:00", "2027-03-11T08:00", sport, origin: "routine");
        await EntryAsync(w, w.Ben, "Family (example)", "2027-03-12T09:00", "2027-03-12T10:00", shared);

        var year = await Page(w.Anna, "/?view=year&date=2027-01-01");
        Assert.Equal("7,4,8", Dots(year, "2027-03-10"));
        Assert.Equal("", Dots(year, "2027-03-11"));
        Assert.Equal("", Dots(year, "2027-03-12"));
        Assert.Equal("3", Dots(await Page(w.Anna, "/?view=year&date=2027-01-01&family=1"), "2027-03-12"));
        // Ben sees his own calendar's colour, nothing of Anna's
        Assert.Equal("", Dots(await Page(w.Ben, "/?view=year&date=2027-01-01"), "2027-03-10"));

        await w.Db.Data.ExecAsync("update google_calendar set shown = false where id = $1", Ct, school);
        Assert.Equal("4,8,1", Dots(await Page(w.Anna, "/?view=year&date=2027-01-01"), "2027-03-10"));
    }

    [Fact]
    public async Task The_overview_shows_the_next_or_the_chosen_entry_beside_its_list()
    {
        await using var w = await StartAsync();
        var now = DateTime.UtcNow;
        var day = DateOnly.FromDateTime(now).AddDays(1).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var later = DateOnly.FromDateTime(now).AddDays(3).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var first = await EntryAsync(w, w.Anna, "Sooner (example)", day + "T09:00", day + "T10:00");
        var second = await EntryAsync(w, w.Anna, "Later (example)", later + "T09:00", later + "T10:00");
        var today = DateOnly.FromDateTime(now).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        static string Heading(string html) => Regex.Match(html, "class=\"split-title\" aria-hidden=\"true\"[^>]*>([^<]*)<").Groups[1].Value;

        var plain = await Page(w.Anna, "/?view=agenda&date=" + today);
        Assert.Contains("split-narrow", plain);
        Assert.Contains("card sched narrow", plain);
        Assert.Equal("Sooner (example)", Heading(plain));
        Assert.Contains("href=\"/?view=agenda&date=" + today + "&sel=" + second.ToString("D") + "\"", plain);
        var chosen = await Page(w.Anna, "/?view=agenda&date=" + today + "&sel=" + second.ToString("D"));
        Assert.Equal("Later (example)", Heading(chosen));
        Assert.Contains("aria-current=\"true\"", chosen);
        Assert.Contains("action=\"/entries/" + second.ToString("D") + "/delete\"", chosen);
        // the id of another person's entry is not shown
        var theirs = await EntryAsync(w, w.Ben, "Bens (example)", day + "T09:00", day + "T10:00");
        Assert.DoesNotContain("Bens (example)", await Page(w.Anna, "/?view=agenda&date=" + today + "&sel=" + theirs.ToString("D")));
        Assert.NotEqual(first, second);
        // the rows loaded later for the list beside the entry lead the same way; asked from the entry's own day, as one piece ends with its month
        Assert.Contains("href=\"/?view=agenda&date=" + today + "&sel=" + second.ToString("D"), await Page(w.Anna, "/schedule/rows?date=" + later + "&pane=" + today));
    }

    [Fact]
    public async Task The_month_draws_one_day_with_its_time_and_all_day_or_longer_as_bars()
    {
        await using var w = await StartAsync();
        await EntryAsync(w, w.Anna, "Timed (example)", "2027-03-10T08:30", "2027-03-10T09:00");
        await EntryAsync(w, w.Anna, "Whole (example)", "2027-03-11T00:00", "2027-03-12T00:00", allDay: true);
        // over a week's end (Sunday 14 March) and over the month's end
        await EntryAsync(w, w.Anna, "Trip (example)", "2027-03-13T00:00", "2027-03-17T00:00", allDay: true);
        await EntryAsync(w, w.Anna, "Night (example)", "2027-03-31T22:00", "2027-04-01T02:00");

        var month = View(await Page(w.Anna, "/?view=month&date=2027-03-01"));
        Assert.Matches("mg-timed[^\"]*\"><i class=\"mg-dot\"[^>]*></i><span class=\"mg-time\">08:30</span>", month);
        Assert.Matches("class=\"mg-chip[^\"]*mg-bar[^\"]*\">Whole \\(example\\)<", month);
        // one title in each week the bar runs through
        Assert.Equal(2, Count(month, "mg-bar[^\"]*\">Trip \\(example\\)<"));
        // under 24 hours past midnight: its time, on its first day only; from 24 hours on a bar
        Assert.Equal(1, Count(month, "Night \\(example\\)"));
        Assert.Contains("mg-time\">22:00", month);
        await EntryAsync(w, w.Anna, "Long (example)", "2027-03-22T10:00", "2027-03-23T10:00");
        Assert.Matches("mg-bar[^\"]*\">Long \\(example\\)<", View(await Page(w.Anna, "/?view=month&date=2027-03-01")));
        // the last week drawn ends on Sunday 4 April, the first begins on Monday 1 March: a bar that goes on there says so
        await EntryAsync(w, w.Anna, "Over (example)", "2027-04-02T00:00", "2027-04-08T00:00", allDay: true);
        await EntryAsync(w, w.Anna, "Since (example)", "2027-02-26T00:00", "2027-03-03T00:00", allDay: true);
        month = View(await Page(w.Anna, "/?view=month&date=2027-03-01"));
        Assert.Matches("mg-bar[^\"]* mg-cr\">Over \\(example\\)<", month);
        Assert.Matches("mg-bar[^\"]* mg-cl\">Since \\(example\\)<", month);
    }
}

using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Base.Core;
using Base.Data;
using Calendar.Planner;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>
/// The calendar list of the side menu and of a phone's view sheet, the small month, and the drag of a block (persons Anna and Ben, made-up names). Every source of entries has a tick that only draws it or not.
/// </summary>
public partial class SideMenuTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Day = "2027-03-10";          // a Wednesday, winter time in Berlin (UTC+1)

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben, Guid Plan, Guid Sport, Guid School, Guid Feed, Guid Birthdays) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
    }

    private static async Task<Guid> CalendarAsync(TestDb db, Person p, string name, bool own, bool extra = false, string role = "owner", bool shared = false, string? hex = null)
    {
        var id = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, is_extra, chosen, ai_visibility, shared_with_family, family_visibility, google_color_hex) values ($1, $2, $3, $4, $5, $6, $7, true, 'none', $8, 'all', $9)",
            Ct, id, p.Id, id + "@example.com", name, role, own, extra, shared, hex);
        return id;
    }

    private static async Task<Guid> EntryAsync(TestDb db, Person p, string title, Guid? calendar, string at, string origin = "hand", string kind = "event", Guid? source = null, bool readOnly = false, int hours = 1, bool allDay = false, string? recur = null, Guid? id = null)
    {
        var entry = id ?? Guid.CreateVersion7();
        await db.Data.ExecAsync("""
            insert into entry (id, user_id, calendar_id, google_event_id, origin, kind, title, starts_at, ends_at, all_day, zone, readonly, fixed_source_id, recur)
            values ($1, $2, $3, case when $3::uuid is null then null else $1::text end, $4, $5, $6, ($7::timestamp at time zone 'Europe/Berlin'), ($7::timestamp at time zone 'Europe/Berlin') + make_interval(hours => $8), $9, 'Europe/Berlin', $10, $11, $12)
            """, Ct, entry, p.Id, calendar, origin, kind, title, DateTime.Parse(at, CultureInfo.InvariantCulture), hours, allDay, readOnly, source, recur);
        return entry;
    }

    private static async Task<Guid> SourceAsync(TestDb db, Person p, string kind, string title)
    {
        var id = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into fixed_source (id, user_id, kind, title, fetched_at, next_fetch_at) values ($1, $2, $3, $4, now(), now() + interval '1 day')", Ct, id, p.Id, kind, title);
        return id;
    }

    /// <summary>Anna has one entry of every source on <see cref="Day"/>; Ben shares a calendar with the family.</summary>
    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        var plan = await CalendarAsync(db, anna, "Plan (example)", own: true);
        var sport = await CalendarAsync(db, anna, "Sport (example)", own: true, extra: true);
        var school = await CalendarAsync(db, anna, "School (example)", own: false, role: "reader", hex: "#d50000");
        var feed = await SourceAsync(db, anna, "ics", "Waste (example)");
        var birthdays = await SourceAsync(db, anna, "birthdays", "");
        var shared = await CalendarAsync(db, ben, "Ben (example)", own: true, shared: true);
        await EntryAsync(db, anna, "Own-entry", plan, Day + "T08:00");
        await EntryAsync(db, anna, "Sport-entry", sport, Day + "T09:00");
        await EntryAsync(db, anna, "School-entry", school, Day + "T10:00", "google", readOnly: true);
        await EntryAsync(db, anna, "Feed-entry", null, Day + "T11:00", "fixed", "other", feed, readOnly: true);
        await EntryAsync(db, anna, "Birthday-entry", null, Day + "T12:00", "fixed", "birthday", birthdays, readOnly: true);
        await EntryAsync(db, anna, "Routine-entry", plan, Day + "T13:00", "routine", "routine");
        await EntryAsync(db, anna, "Task-entry", plan, Day + "T14:00", "task");
        await EntryAsync(db, ben, "Family-entry", shared, Day + "T15:00");
        return new World(db, app, anna, ben, plan, sport, school, feed, birthdays);
    }

    private static async Task<string> Page(Person p, string url)
    {
        var (status, html) = await SettingsPageTests.GetAsync(p, url);
        Assert.Equal(HttpStatusCode.OK, status);
        return WebUtility.HtmlDecode(html);
    }

    private static Task Tick(Person p, string source, bool on) =>
        SettingsPageTests.PostAsync(p, "/?view=day&date=" + Day, "/calendars/shown", ("source", source), ("on", on ? "true" : "false"), ("next", "/?view=day&date=" + Day));

    private static (string Source, string Title)[] Sources(World w) =>
    [
        ("cal-" + w.Plan.ToString("N"), "Own-entry"), ("cal-" + w.Sport.ToString("N"), "Sport-entry"), ("cal-" + w.School.ToString("N"), "School-entry"),
        ("feed-" + w.Feed.ToString("N"), "Feed-entry"), ("feed-" + w.Birthdays.ToString("N"), "Birthday-entry"), ("routines", "Routine-entry"), ("tasks", "Task-entry"), ("family", "Family-entry"),
    ];

    /// <summary>The words of the drawn view only (the list and the small month stand outside it).</summary>
    private static string View(string html)
    {
        var from = html.IndexOf("data-swap=\"cal-view\"", StringComparison.Ordinal);
        Assert.True(from >= 0, "no view");
        var to = html.IndexOf("</main>", from, StringComparison.Ordinal);
        return html[from..(to < 0 ? html.Length : to)];
    }

    [Fact]
    public async Task Every_source_is_hidden_and_shown_in_every_view_and_stays_busy()
    {
        await using var w = await StartAsync();
        var views = new[] { "day", "3day", "week", "month", "agenda" };
        async Task<string[]> Drawn() => await Task.WhenAll(views.Select(async v => View(await Page(w.Anna, "/?view=" + v + "&date=" + Day))));

        await Tick(w.Anna, "family", true);
        foreach (var html in await Drawn())
            foreach (var (_, title) in Sources(w)) Assert.Contains(title, html);

        foreach (var (source, title) in Sources(w))
        {
            await Tick(w.Anna, source, false);
            foreach (var html in await Drawn())
            {
                Assert.DoesNotContain(title, html);
                foreach (var other in Sources(w).Where(o => o.Source != source)) Assert.Contains(other.Title, html);
            }
            // the search and the widgets leave it out too
            if (source != "family")
            {
                Assert.DoesNotContain(">" + title, await Page(w.Anna, "/search?q=" + title));
                // still busy: what the planner and the free time read does not ask what is drawn
                var read = await w.Anna.Run(w.App.Svc<ReadEntries>(), new EntryRange(Day + "T00:00:00Z", Day + "T23:00:00Z"));
                Assert.Contains(read.Value.Mine, e => e.Title == title && e.Busy);
            }
            await Tick(w.Anna, source, true);
            Assert.Contains(title, View(await Page(w.Anna, "/?view=week&date=" + Day)));
        }
    }

    [Fact]
    public async Task The_dots_of_the_small_month_and_of_the_year_follow_the_ticks()
    {
        await using var w = await StartAsync();
        var only = await EntryAsync(w.Db, w.Anna, "Lonely-entry", w.Sport, "2027-03-23T09:00");
        const string dot = "2027-03-23";
        bool Marked(string html) => Regex.IsMatch(html, "class=\"mm-d[^\"]*\"[^>]*date=" + dot + "[^>]*>\\d+<span class=\"day-dots\"");
        Assert.True(Marked(await Page(w.Anna, "/?view=day&date=" + Day)));
        await Tick(w.Anna, "cal-" + w.Sport.ToString("N"), false);
        Assert.False(Marked(await Page(w.Anna, "/?view=day&date=" + Day)));
        Assert.NotEqual(Guid.Empty, only);
        // another month of the small month leaves the view where it is
        var turned = await Page(w.Anna, "/?view=week&date=" + Day + "&m=2027-04");
        Assert.Contains("April 2027", turned);
        Assert.Contains("Own-entry", View(turned));
    }

    [Fact]
    public async Task A_persons_ticks_never_change_another_persons()
    {
        await using var w = await StartAsync();
        var before = await Page(w.Anna, "/?view=week&date=" + Day);
        // Ben posts Anna's ids: not found, nothing changes
        foreach (var (source, _) in Sources(w).Where(s => s.Source.Contains('-')))
        {
            await SettingsPageTests.PostAsync(w.Ben, "/?view=day&date=" + Day, "/calendars/shown", ("source", source), ("on", "false"), ("next", "/"));
        }
        foreach (var source in new[] { "routines", "tasks", "family" })
            await SettingsPageTests.PostAsync(w.Ben, "/?view=day&date=" + Day, "/calendars/shown", ("source", source), ("on", "false"), ("next", "/"));
        Assert.Equal(0L, await w.Db.Data.ScalarAsync<long>("select count(*) from google_calendar where user_id = $1 and not shown", Ct, w.Anna.Id));
        Assert.Equal(0L, await w.Db.Data.ScalarAsync<long>("select count(*) from fixed_source where user_id = $1 and not shown", Ct, w.Anna.Id));
        var after = View(await Page(w.Anna, "/?view=week&date=" + Day));
        foreach (var (source, title) in Sources(w).Where(s => s.Source != "family")) { Assert.Contains(title, after); Assert.Contains(title, View(before)); }
        // and Anna's list holds nothing of Ben's
        Assert.DoesNotContain("Ben (example)", before);
    }

    [Fact]
    public async Task The_box_of_a_source_has_exactly_the_colour_of_its_blocks()
    {
        await using var w = await StartAsync();
        await w.Db.Data.ExecAsync("update google_calendar set color_choice = 7 where id = $1", Ct, w.Sport);
        await Tick(w.Anna, "family", true);
        var html = await Page(w.Anna, "/?view=week&date=" + Day);
        foreach (var (source, title) in Sources(w))
        {
            var row = Regex.Match(html, "data-swap=\"cs-" + source + "\".*?class=\"cl-row[^\"]*?cat-(\\d)", RegexOptions.Singleline);
            var block = Regex.Match(html, "class=\"tg-block[^\"]*?cat-(\\d)[^\"]*\"[^>]*>(?:(?!tg-block).)*?" + (source == "family" ? "Family-entry" : title), RegexOptions.Singleline);
            Assert.True(row.Success && block.Success, source);
            Assert.Equal((source, row.Groups[1].Value), (source, block.Groups[1].Value));
        }
    }

    [Fact]
    public async Task Without_script_every_tick_the_views_the_search_and_the_date_have_a_way()
    {
        await using var w = await StartAsync();
        var html = await Page(w.Anna, "/?view=week&date=" + Day);
        foreach (var (source, _) in Sources(w))
        {
            Assert.Contains("data-swap=\"cs-" + source + "\"", html);          // the side menu
            Assert.Contains("data-swap=\"cm-" + source + "\"", html);          // the view sheet of a phone
        }
        Assert.Contains("action=\"/calendars/shown\"", html);
        Assert.Contains("href=\"/search\"", html);
        Assert.Contains("href=\"/date?view=week&date=" + Day + "\"", html);
        Assert.Contains("popover", html);
        Assert.Contains("KW 10", html);
    }

    [Fact]
    public async Task An_empty_time_leads_to_the_small_new_entry_only_for_who_may_add()
    {
        await using var w = await StartAsync();
        var html = await Page(w.Anna, "/?view=week&date=" + Day);
        Assert.Contains("data-slot=\"/entries/quick?day=" + Day + "&at={time}", html);
        Assert.Contains("data-slot=\"/entries/quick?day=" + Day + "&at={time}", await Page(w.Anna, "/?view=day&date=" + Day));
    }

    [Fact]
    public async Task The_overview_loads_on_by_itself_and_the_link_stays_without_script()
    {
        await using var w = await StartAsync();
        await EntryAsync(w.Db, w.Anna, "Later-entry", w.Plan, "2027-04-05T09:00");
        var html = await Page(w.Anna, "/?view=agenda&date=" + Day);
        Assert.Contains("data-part=\"/schedule/rows?date=2027-04-01", html);
        Assert.Contains("href=\"/?view=agenda&date=" + Day + "&n=28\"", html);
        var next = await Page(w.Anna, "/schedule/rows?date=2027-04-01");
        Assert.Contains("Later-entry", next);
        Assert.Contains("data-part=\"/schedule/rows?date=2027-05-01", next);
        // rows only: they go into the card that stands
        Assert.DoesNotContain("class=\"card sched", next);
        // nothing on a stretch: it stops by itself, the link stays; another person sees nothing of Anna's
        Assert.DoesNotContain("data-part", await Page(w.Anna, "/schedule/rows?date=2027-06-01"));
        Assert.DoesNotContain("Later-entry", await Page(w.Ben, "/schedule/rows?date=2027-04-01"));
    }

    [Fact]
    public async Task Only_this_one_draws_one_source_and_undo_brings_back_what_was_drawn()
    {
        await using var w = await StartAsync();
        await Tick(w.Anna, "tasks", false);
        const string from = "/?view=day&date=" + Day;
        var school = "cal-" + w.School.ToString("N");
        async Task<string> Ticks() => await w.Db.Data.ScalarAsync<string>("""
            select concat_ws(' ', (select string_agg(shown::text, ',' order by id) from google_calendar where user_id = $1),
              (select string_agg(shown::text, ',' order by id) from fixed_source where user_id = $1),
              (select concat_ws(',', routines::text, tasks::text, family::text) from view_settings where user_id = $1))
            """, Ct, w.Anna.Id) ?? "";
        var before = await Ticks();

        var (status, _) = await SettingsPageTests.PostAsync(w.Anna, from, "/calendars/only", ("source", school), ("next", from));
        Assert.True((int)status is 302 or 303, status.ToString());
        var only = View(await Page(w.Anna, "/?view=week&date=" + Day));
        foreach (var (source, title) in Sources(w))
            if (source == school) Assert.Contains(title, only);
            else Assert.DoesNotContain(title, only);
        // Ben cannot show only one of Anna's
        var mine = await Ticks();
        await SettingsPageTests.PostAsync(w.Ben, from, "/calendars/only", ("source", school), ("next", from));
        Assert.Equal(mine, await Ticks());

        var sources = await w.Anna.Run(w.App.Svc<ShowOnly>(), new ShowOnlyInput("routines"));
        Assert.True(sources.Ok);
        Assert.True((await w.Anna.Run(w.App.Svc<ShowAgain>(), sources.Value)).Ok);
        Assert.Equal(mine, await Ticks());
        // the mask of the first post is what was drawn at the start
        var first = await w.Anna.Run(w.App.Svc<ShowOnly>(), new ShowOnlyInput(school));
        await w.Anna.Run(w.App.Svc<ShowAgain>(), first.Value);
        Assert.Equal(mine, await Ticks());
        Assert.NotEqual(before, mine);
        Assert.False((await w.Anna.Run(w.App.Svc<ShowAgain>(), new ShownBefore("2.3"))).Ok);
    }

    [Fact]
    public async Task The_menu_of_a_row_offers_only_this_one_the_colour_and_the_settings()
    {
        await using var w = await StartAsync();
        var html = await Page(w.Anna, "/?view=week&date=" + Day);
        Assert.Contains("action=\"/calendars/only\"", html);
        Assert.Contains("Show only this one", html);
        Assert.Contains("Change colour", html);
        Assert.Contains("href=\"/settings/calendars/" + w.School.ToString("D") + "\"", html);
    }
}

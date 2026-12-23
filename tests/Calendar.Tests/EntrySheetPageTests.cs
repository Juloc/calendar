using System.Net;
using Base.Data;

namespace Calendar.Tests;

/// <summary>The entry sheet posted as a browser posts it: "Read the line" fills the fields, Save adds the entry (a post does not run the page's Load, so the page must find its texts itself).</summary>
public class EntrySheetPageTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Read_the_line_fills_the_fields_and_save_adds_the_entry()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family, ai_visibility) values ($1, $2, 'own@example.com', 'Plan (example)', 'owner', true, true, false, 'all')", Ct, Guid.CreateVersion7(), anna.Id);
        var day = DateTime.UtcNow.Date.AddDays(3).ToString("yyyy-MM-dd");
        var form = "/entries/new?day=" + day;

        var (status, html) = await SettingsPageTests.PostAsync(anna, form, form, ("title", "Dentist (example) 3 pm"), ("act", "read"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("value=\"15:00\"", html);

        // Save straight from the line, the other fields as the sheet shows them: the line is read on save
        (status, _) = await SettingsPageTests.PostAsync(anna, form, form, ("title", "Dentist (example) 3 pm"), ("date", day), ("start", "09:00"), ("end", "10:00"), ("busy", "1"), ("kind", "event"),
            ("repeat", "none"), ("every", "2"), ("unit", "week"));
        Assert.True(status is HttpStatusCode.Redirect or HttpStatusCode.SeeOther, "save answered " + status);
        Assert.Equal(1L, await db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and title like 'Dentist (example)%'", Ct, anna.Id));
    }
    [Fact]
    public async Task Hidden_repeat_fields_are_ignored_by_the_server()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family, ai_visibility) values ($1, $2, 'own@example.com', 'Plan (example)', 'owner', true, true, false, 'all')", Ct, Guid.NewGuid(), anna.Id);
        var day = DateTime.UtcNow.Date.AddDays(3).ToString("yyyy-MM-dd");
        var form = "/entries/new?day=" + day;
        // no repeat: the custom fields and "until" may hold anything (they are hidden), the entry is saved and does not repeat
        var (status, _) = await SettingsPageTests.PostAsync(anna, form, form, ("title", "Sheet (example)"), ("date", day), ("start", "09:00"), ("end", "10:00"), ("busy", "1"), ("kind", "event"),
            ("repeat", "none"), ("every", "abc"), ("unit", "zzz"), ("until", "garbage"));
        Assert.True(status is HttpStatusCode.Redirect or HttpStatusCode.SeeOther, "save answered " + status);
        Assert.Equal(1L, await db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and title = 'Sheet (example)' and recur is null", Ct, anna.Id));
    }

    private static async Task<(Person Anna, string Day, string Form)> SheetAsync(TestDb db, TestApp app)
    {
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family, ai_visibility) values ($1, $2, 'own@example.com', 'Plan (example)', 'owner', true, true, false, 'all')", Ct, Guid.CreateVersion7(), anna.Id);
        var day = DateTime.UtcNow.Date.AddDays(3).ToString("yyyy-MM-dd");
        return (anna, day, "/entries/new?day=" + day);
    }

    private static bool Saved(HttpStatusCode s) => s is HttpStatusCode.Redirect or HttpStatusCode.SeeOther;

    [Fact]
    public async Task A_three_day_all_day_entry_saved_unchanged_stays_three_days()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var (anna, day, form) = await SheetAsync(db, app);
        var last = DateTime.Parse(day).AddDays(2).ToString("yyyy-MM-dd");
        var (status, _) = await SettingsPageTests.PostAsync(anna, form, form, ("title", "Trip (example)"), ("date", day), ("endDate", last), ("days", "1"), ("allDay", "1"), ("start", "09:00"), ("end", "10:00"), ("busy", "1"), ("kind", "event"), ("repeat", "none"), ("every", "2"), ("unit", "week"));
        Assert.True(Saved(status), "add answered " + status);
        var id = await db.Data.ScalarAsync<Guid>("select id from entry where user_id = $1 and title = 'Trip (example)'", Ct, anna.Id);
        var before = await db.Data.ScalarAsync<double>("select extract(epoch from ends_at - starts_at)::float8 from entry where id = $1", Ct, id);
        Assert.Equal(3 * 86400d, before);

        // open it again and save the sheet as it is shown: the end date is filled and nothing is cut
        var edit = "/entries/" + id.ToString("D");
        var html = (await SettingsPageTests.GetAsync(anna, edit)).Html;
        Assert.Contains("value=\"" + last + "\"", html);          // the date field is the base's (ControlKind.Date): its value is ISO in every language; the page's language is the picker's
        (status, _) = await SettingsPageTests.PostAsync(anna, edit, edit, ("title", "Trip (example)"), ("date", day), ("endDate", last), ("days", "1"), ("allDay", "1"), ("start", "09:00"), ("end", "10:00"), ("busy", "1"), ("kind", "event"), ("repeat", "none"), ("every", "2"), ("unit", "week"));
        Assert.True(Saved(status), "save answered " + status);
        Assert.Equal(before, await db.Data.ScalarAsync<double>("select extract(epoch from ends_at - starts_at)::float8 from entry where id = $1", Ct, id));
    }

    [Fact]
    public async Task An_entry_from_22_00_to_02_00_saves_with_the_end_on_the_next_day()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var (anna, day, form) = await SheetAsync(db, app);
        var next = DateTime.Parse(day).AddDays(1).ToString("yyyy-MM-dd");
        var (status, _) = await SettingsPageTests.PostAsync(anna, form, form, ("title", "Night (example)"), ("date", day), ("endDate", next), ("days", "1"), ("start", "22:00"), ("end", "02:00"), ("busy", "1"), ("kind", "event"), ("repeat", "none"), ("every", "2"), ("unit", "week"));
        Assert.True(Saved(status), "save answered " + status);
        Assert.Equal(4 * 3600d, await db.Data.ScalarAsync<double>("select extract(epoch from ends_at - starts_at)::float8 from entry where user_id = $1 and title = 'Night (example)'", Ct, anna.Id));
    }

    [Fact]
    public async Task An_end_date_before_the_date_is_refused_at_the_end_date_field()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var (anna, day, form) = await SheetAsync(db, app);
        var before = DateTime.Parse(day).AddDays(-1).ToString("yyyy-MM-dd");
        var (status, html) = await SettingsPageTests.PostAsync(anna, form, form, ("title", "Back (example)"), ("date", day), ("endDate", before), ("days", "1"), ("start", "09:00"), ("end", "10:00"), ("busy", "1"), ("kind", "event"), ("repeat", "none"), ("every", "2"), ("unit", "week"));
        Assert.False(Saved(status));
        Assert.Contains("Das Ende muss nach dem Beginn liegen.", html);
        Assert.Equal(0L, await db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and title = 'Back (example)'", Ct, anna.Id));
    }

    [Theory]
    [InlineData("/", "/")]
    [InlineData("/?view=day&date=2026-12-14", "/?view=day&date=2026-12-14")]
    [InlineData("/?view=week&date=2026-12-14&family=1", "/?view=week&date=2026-12-14&family=1")]
    [InlineData("/?view=agenda&date=2026-12-14&n=28", "/?view=agenda&date=2026-12-14&n=28")]
    [InlineData("https://evil.example.com/", null)]
    [InlineData("//evil.example.com", null)]
    [InlineData("/\\evil.example.com", null)]
    [InlineData("/settings", null)]
    [InlineData("/entries/new", null)]
    [InlineData("/?view=week&date=2026-13-40", null)]
    [InlineData("/?view=week&date=2026-12-14&x=1", null)]
    [InlineData("/?view=nope&date=2026-12-14", null)]
    [InlineData("/week?day=2026-12-14", null)]
    [InlineData("/?next=https://evil.example.com", null)]
    [InlineData("", null)]
    public void The_view_to_go_back_to_is_the_calendar_as_the_app_writes_it_and_nothing_else(string raw, string? expected) =>
        Assert.Equal(expected, Calendar.Pages.FromView.Parse(raw));
}

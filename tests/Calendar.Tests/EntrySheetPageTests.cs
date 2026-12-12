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
        await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family) values ($1, $2, 'own@example.com', 'Plan (example)', 'owner', true, true, false)", Ct, Guid.CreateVersion7(), anna.Id);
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
        await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family) values ($1, $2, 'own@example.com', 'Plan (example)', 'owner', true, true, false)", Ct, Guid.NewGuid(), anna.Id);
        var day = DateTime.UtcNow.Date.AddDays(3).ToString("yyyy-MM-dd");
        var form = "/entries/new?day=" + day;
        // no repeat: the custom fields and "until" may hold anything (they are hidden), the entry is saved and does not repeat
        var (status, _) = await SettingsPageTests.PostAsync(anna, form, form, ("title", "Sheet (example)"), ("date", day), ("start", "09:00"), ("end", "10:00"), ("busy", "1"), ("kind", "event"),
            ("repeat", "none"), ("every", "abc"), ("unit", "zzz"), ("until", "garbage"));
        Assert.True(status is HttpStatusCode.Redirect or HttpStatusCode.SeeOther, "save answered " + status);
        Assert.Equal(1L, await db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and title = 'Sheet (example)' and recur is null", Ct, anna.Id));
    }

    [Theory]
    [InlineData("/", "/")]
    [InlineData("/week?day=2026-12-14", "/week?day=2026-12-14")]
    [InlineData("/month", "/month")]
    [InlineData("/week?day=2026-12-14&family=1", "/week?day=2026-12-14&family=1")]
    [InlineData("/day?day=2026-12-14", "/day?day=2026-12-14")]
    [InlineData("https://evil.example.com/", null)]
    [InlineData("//evil.example.com", null)]
    [InlineData("/\\evil.example.com", null)]
    [InlineData("/settings", null)]
    [InlineData("/entries/new", null)]
    [InlineData("/week?day=2026-13-40", null)]
    [InlineData("/week?day=2026-12-14&x=1", null)]
    [InlineData("/week?next=https://evil.example.com", null)]
    [InlineData("", null)]
    public void The_view_to_go_back_to_is_one_of_four_paths_with_a_valid_day_and_nothing_else(string raw, string? expected) =>
        Assert.Equal(expected, Calendar.Pages.FromView.Parse(raw));
}

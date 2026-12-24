using System.Net;
using Base.Core;
using Base.Data;
using Calendar.Entries;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>"Duplicate" of the entry sheet and the further reminder rows, as the browser does them without script.</summary>
public class DuplicateTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static Task<long> Count(TestDb db, Person p) => db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and deleted_at is null", Ct, p.Id);

    [Fact]
    public async Task A_copy_opens_filled_with_its_date_saves_nothing_by_itself_and_is_the_persons_own()
    {
        await using var w = await PlanWorld.StartAsync();
        var (db, anna, ben) = (w.Db, w.Anna, w.Ben);
        var start = DateTimeOffset.UtcNow.Date.AddDays(3).AddHours(12);
        var made = PlanWorld.Ok(await anna.Run(w.App.Svc<AddEntry>(), new AddEntryInput("Original (example)", new DateTimeOffset(start, TimeSpan.Zero).ToString("o"), new DateTimeOffset(start.AddDays(1).AddHours(1), TimeSpan.Zero).ToString("o"),
            Location: "Hall (example)", Notes: "note (example)", Color: "grape", Recur: "FREQ=WEEKLY", Reminders: [10, 60])));
        var copy = "/entries/new?copy=" + made.Id.ToString("D");

        var sheet = await anna.GetPageAsync(copy);
        Assert.Contains("Original (example)", sheet);
        Assert.Contains("Hall (example)", sheet);
        Assert.Contains("value=\"" + start.ToString("yyyy-MM-dd") + "\"", sheet);
        Assert.Contains("data-guard", sheet);          // what was typed is not left without asking
        Assert.Contains("name=\"remind1\"", sheet);
        Assert.Matches("<input[^>]*name=\"date\"[^>]*autofocus", sheet);
        Assert.Matches("name=\"days\"[^>]*checked", sheet);          // the original goes on into the next day
        Assert.Contains("entries/new?copy=" + made.Id.ToString("D"), await anna.GetPageAsync("/entries/" + made.Id.ToString("D")));
        Assert.Equal(1, await Count(db, anna));          // opening it saves nothing

        var foreign = new HttpRequestMessage(HttpMethod.Get, copy);
        foreign.Headers.Add("Cookie", ben.Cookie);
        Assert.Equal(HttpStatusCode.NotFound, (await ben.Http.SendAsync(foreign)).StatusCode);

        var day = DateTime.UtcNow.Date.AddDays(10).ToString("yyyy-MM-dd");
        var action = "/entries/new?day=" + day;
        var (status, html) = await SettingsPageTests.PostAsync(anna, copy + "&day=" + day, action, ("title", "Original (example)"), ("date", day), ("start", "12:00"), ("end", "13:00"), ("busy", "1"), ("kind", "event"),
            ("repeat", "weekly"), ("every", "2"), ("unit", "week"), ("place", "Hall (example)"), ("remind0", "10"), ("remind1", "60"), ("color", "grape"), ("notes", "note (example)"), ("days", "1"), ("span", "1"));
        Assert.True(status is HttpStatusCode.Redirect or HttpStatusCode.SeeOther, "save answered " + status);
        Assert.Equal(2, await Count(db, anna));
        Assert.Equal("{10,60}|Hall (example)|1", await db.Data.ScalarAsync<string>(
            "select reminders::text || '|' || location || '|' || ((ends_at at time zone zone)::date - (starts_at at time zone zone)::date) from entry where user_id = $1 and id <> $2", Ct, anna.Id, made.Id));
    }

    [Fact]
    public async Task Add_reminder_gives_one_more_row_and_saves_nothing()
    {
        await using var w = await PlanWorld.StartAsync();
        var page = "/entries/new?day=" + DateTime.UtcNow.Date.AddDays(3).ToString("yyyy-MM-dd");
        Assert.DoesNotContain("name=\"remind1\"", await w.Anna.GetPageAsync(page));
        var (status, html) = await SettingsPageTests.PostAsync(w.Anna, page, page, ("title", "Rows (example)"), ("remind0", "30"), ("act", "remind"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("name=\"remind1\"", html);
        Assert.Equal(0, await Count(w.Db, w.Anna));

        var made = PlanWorld.Ok(await w.Anna.Run(w.App.Svc<AddEntry>(), new AddEntryInput("Kept (example)", DateTimeOffset.UtcNow.AddDays(2).ToString("o"), DateTimeOffset.UtcNow.AddDays(2).AddHours(1).ToString("o"), Reminders: [30])));
        var edit = "/entries/" + made.Id.ToString("D");
        (status, html) = await SettingsPageTests.PostAsync(w.Anna, edit, edit, ("title", "Kept (example)"), ("remind0", "30"), ("act", "remind"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("name=\"remind1\"", html);
    }
}

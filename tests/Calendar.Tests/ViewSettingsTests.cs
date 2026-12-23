using Base.Data;
using Base.Service;
using Base.Ui;
using Calendar.Pages;
using Microsoft.Extensions.DependencyInjection;
using Calendar.Services;
using Calendar.Views;

namespace Calendar.Tests;

/// <summary>The view choices of the calendar (weekend, days of the days view, done blocks): each person's own, with defaults.</summary>
public class ViewSettingsTests
{
    [Fact]
    public async Task A_persons_choices_never_change_another_persons_and_what_is_left_out_stays()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");

        Assert.Equal(ViewSettings.Defaults, (await anna.Run(app.Svc<ReadViewSetup>(), new None())).Value.View);
        Assert.True((await anna.Run(app.Svc<SetViewSettings>(), new ViewChoiceInput(Weekend: false))).Ok);
        Assert.True((await anna.Run(app.Svc<SetViewSettings>(), new ViewChoiceInput(Days: 5))).Ok);
        Assert.True((await ben.Run(app.Svc<SetViewSettings>(), new ViewChoiceInput(Done: false))).Ok);

        Assert.Equal(new ViewSettings(false, 5, true), (await anna.Run(app.Svc<ReadViewSetup>(), new None())).Value.View);
        Assert.Equal(new ViewSettings(true, 3, false), (await ben.Run(app.Svc<ReadViewSetup>(), new None())).Value.View);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(0)]
    public async Task A_number_of_days_outside_2_to_7_is_refused(int days)
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        Assert.False((await anna.Run(app.Svc<SetViewSettings>(), new ViewChoiceInput(Days: days))).Ok);
        Assert.Equal(3, (await anna.Run(app.Svc<ReadViewSetup>(), new None())).Value.View.Days);
    }

    [Theory]
    [InlineData(5, "2026-12-30", "30. Dezember 2026 – 3. Januar 2027")]
    [InlineData(7, "2026-12-28", "28. Dezember 2026 – 3. Januar 2027")]
    [InlineData(7, "2027-01-31", "31. Januar 2027 – 6. Februar 2027")]
    [InlineData(5, "2027-02-24", "24. Februar 2027 – 28. Februar 2027")]
    [InlineData(2, "2026-12-22", "22.–23. Dezember 2026")]
    public async Task The_days_view_words_its_span_across_months_and_years(int span, string from, string words)
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var set = app.Services.GetRequiredService<TextCatalog>().For("de", null);
        var date = D(from);
        var label = CalendarViews.Label(set, CalView.ThreeDay, date, false, span);
        if (date.Month == date.AddDays(span - 1).Month) Assert.StartsWith(date.Day + ".", label); else Assert.Equal(words, label);
        Assert.Equal((date, date.AddDays(span)), CalendarViews.Range(CalView.ThreeDay, date, span: span));
        Assert.Equal(date.AddDays(span), CalendarViews.Move(CalView.ThreeDay, date, 1, span));
    }

    [Fact]
    public void Without_the_weekend_the_week_ends_after_Friday_and_still_steps_a_week()
    {
        Assert.Equal((D("2026-12-28"), D("2027-01-02")), CalendarViews.Range(CalView.Week, D("2027-01-02"), weekend: false));
        Assert.Equal(D("2026-12-29"), CalendarViews.Move(CalView.Week, D("2026-12-22"), 1));
        Assert.Equal((D("2026-12-27"), D("2027-01-24")), CalendarViews.Range(CalView.Agenda, D("2026-12-27"), 28, span: 7, weekend: false));
    }

    private static DateOnly D(string iso) => DateOnly.ParseExact(iso, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    private static Task<int> BlockAsync(TestDb db, Person p, string title, string state, string day) =>
        db.Data.ExecAsync("insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, state) values (gen_random_uuid(), $1, 'routine', 'event', $2, $3::timestamptz, $3::timestamptz + interval '1 hour', 'Europe/Berlin', $4)",
            CancellationToken.None, p.Id, title, day + "T10:00:00Z", state);

    [Fact]
    public async Task The_menu_saves_the_choices_and_every_view_draws_by_them()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        await BlockAsync(db, anna, "Open block (example)", "planned", "2026-12-15");
        await BlockAsync(db, anna, "Done block (example)", "done", "2026-12-15");
        await BlockAsync(db, anna, "Skipped block (example)", "skipped", "2026-12-16");
        await BlockAsync(db, anna, "Saturday block (example)", "planned", "2026-12-19");
        var views = new[] { "day", "3day", "week", "month", "agenda" };
        async Task<string> Page(string view) => (await SettingsPageTests.GetAsync(anna, "/?view=" + view + "&date=2026-12-15")).Html;
        Task Post(params (string, string)[] fields) => SettingsPageTests.PostAsync(anna, "/?view=week&date=2026-12-15", "/", fields);

        Assert.Contains("Done block (example)", await Page("week"));
        Assert.Contains("Saturday block (example)", await Page("week"));
        await Post(("done", "0"), ("next", "/"));
        await Post(("weekend", "0"), ("next", "/"));
        foreach (var view in views)
        {
            var html = await Page(view);
            Assert.DoesNotContain("Done block", html);
            Assert.Contains("Open block (example)", html);
            if (view is "week" or "agenda" or "month") Assert.DoesNotContain("Skipped block", html);
        }
        var week = await Page("week");
        Assert.DoesNotContain("Saturday block", week);                          // the week is Monday to Friday
        Assert.Contains("Erledigtes ausgeblendet (2)", week);                        // said where it is switched on again
        Assert.Contains("Saturday block (example)", await Page("month"));       // the month stays complete
        Assert.Contains("Saturday block (example)", (await SettingsPageTests.GetAsync(anna, "/?view=day&date=2026-12-19")).Html);

        // the days view: the number is the person's, a wrong one changes nothing
        await Post(("days", "5"), ("next", "/"));
        foreach (var wrong in new[] { "1", "8", "x" }) await Post(("days", wrong), ("next", "/"));
        var days = await Page("3day");
        Assert.Contains("tg-cols-5", days);
        Assert.Contains("5 Tage", days);
        Assert.Contains("Saturday block (example)", days);                      // 15 to 19 December: complete, weekend or not
        Assert.Equal(new ViewSettings(false, 5, false), (await anna.Run(app.Svc<ReadViewSetup>(), new None())).Value.View);

        // the planner's own data is untouched
        Assert.Equal(4L, await db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and deleted_at is null", CancellationToken.None, anna.Id));
        Assert.Equal(System.Net.HttpStatusCode.OK, (await SettingsPageTests.GetAsync(anna, "/?view=week&date=2026-12-15&ahead=1")).Status);
    }
}

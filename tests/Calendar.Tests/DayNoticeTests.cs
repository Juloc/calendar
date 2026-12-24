using Base.Data;
using Calendar.Notices;
using Calendar.Planner;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

public sealed class DayNoticeTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record Told(string Kind, string Title, string Body, string Link);

    private static DateTimeOffset At(DateOnly day, int h, int m = 0) => DayPlanner.ToInstant(day, new TimeOnly(h, m), PlanWorld.Berlin);

    // a fresh object for each call: what was told must live in the database, so a restart sends nothing twice
    private static Task Run(PlanWorld w, DateTimeOffset now) => ActivatorUtilities.CreateInstance<DayNotices>(w.App.Services).RunOnceAsync(now, Ct);

    private static Task<List<Told>> Notices(PlanWorld w, Guid user) =>
        w.Db.Data.QueryAsync("select kind, title, body, link from notifications where user_id = $1 and kind in ('day', 'unfit', 'google') order by id",
            r => new Told(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)), Ct, user);

    private static Task Entry(PlanWorld w, Guid user, string title, DateOnly day, int h) =>
        w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, title, starts_at, ends_at, zone) values ($1, $2, 'hand', $3, $4, $5, 'Europe/Berlin')", Ct, Guid.CreateVersion7(), user, title, At(day, h), At(day, h + 1));

    private static async Task LeftOut(PlanWorld w, Guid user, string title, DateOnly day)
    {
        var id = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into routine (id, user_id, title, minutes, per_period, times, window_from, window_to) values ($1, $2, $3, 20, 'day', 1, '07:00', '08:00')", Ct, id, user, title);
        await w.Db.Data.ExecAsync("insert into plan_state (user_id, unplaced, planned_at) values ($1, $2::jsonb, now()) on conflict (user_id) do update set unplaced = $2::jsonb", Ct, user,
            $$"""[{"routineId":"{{id}}","day":"{{day:yyyy-MM-dd}}","reason":"no_room","week":false}]""");
    }

    [Fact]
    public async Task The_morning_says_the_day_once_and_nothing_on_an_empty_day()
    {
        await using var w = await PlanWorld.StartAsync();
        var day = new DateOnly(2027, 1, 12);
        await Entry(w, w.Anna.Id, "Dentist\tAlex", day, 9);          // a tab, as a feed may send it

        await Run(w, At(day, 6, 59));
        Assert.Empty(await Notices(w, w.Anna.Id));
        await Run(w, At(day, 7));
        await Run(w, At(day, 7, 1));
        await Run(w, At(day, 11));
        var told = Assert.Single(await Notices(w, w.Anna.Id));
        Assert.Equal("day", told.Kind);
        Assert.Contains("09:00 Dentist Alex", told.Body);
        Assert.Equal("/?view=day&date=2027-01-12", told.Link);
        Assert.Empty(await Notices(w, w.Ben.Id));          // an empty day

        // an entry made later the same morning brings no second look
        await Entry(w, w.Ben.Id, "Picnic Sam", day, 15);
        await Run(w, At(day, 8));
        Assert.Empty(await Notices(w, w.Ben.Id));
        // after noon there is no morning any more
        await Entry(w, w.Anna.Id, "Walk Paul", day.AddDays(1), 9);
        await Run(w, At(day.AddDays(1), 13));
        Assert.Single(await Notices(w, w.Anna.Id));
    }

    [Fact]
    public async Task A_lost_edit_rings_the_bell_once_and_leads_to_changes()
    {
        await using var w = await PlanWorld.StartAsync();
        var day = new DateOnly(2027, 1, 12);
        Task Lost(Guid user, string title, string kind) =>
            w.Db.Data.ExecAsync("insert into sync_notice (id, user_id, entry_id, kind, lost) values ($1, $2, $3, $4, jsonb_build_object('title', $5::text))", Ct, Guid.CreateVersion7(), user, Guid.CreateVersion7(), kind, title);
        Task<List<Told>> Bell(Guid user) => w.Db.Data.QueryAsync("select kind, title, body, link from notifications where user_id = $1 and kind = 'lost' order by id",
            r => new Told(r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3)), Ct, user);

        await Lost(w.Anna.Id, "Dentist Alex", "not_sent");
        await Run(w, At(day, 3));
        await Run(w, At(day, 3, 1));
        var told = Assert.Single(await Bell(w.Anna.Id));
        Assert.Contains("Dentist Alex", told.Body);
        Assert.Equal("/changes", told.Link);
        Assert.Empty(await Bell(w.Ben.Id));
        // a further one is told too; a seen one is not
        await Lost(w.Anna.Id, "Walk Paul", "refused");
        await Lost(w.Anna.Id, "Old Sam", "refused");
        await w.Db.Data.ExecAsync("update sync_notice set seen_at = now() where lost ->> 'title' = 'Old Sam'", Ct);
        await Run(w, At(day, 3, 2));
        Assert.Equal(2, (await Bell(w.Anna.Id)).Count);
    }

    [Fact]
    public async Task The_morning_starts_when_the_persons_day_starts()
    {
        Assert.Equal((TimeSpan.FromHours(7), TimeSpan.FromHours(12)), DayNotices.Morning(new TimeOnly(7, 0)));
        Assert.Equal((TimeSpan.FromHours(5), TimeSpan.FromHours(12)), DayNotices.Morning(new TimeOnly(0, 0)));          // never before the morning run
        Assert.Equal((TimeSpan.FromHours(13), TimeSpan.FromHours(16)), DayNotices.Morning(new TimeOnly(13, 0)));

        await using var w = await PlanWorld.StartAsync();
        var day = new DateOnly(2027, 1, 12);
        await Entry(w, w.Anna.Id, "Dentist Alex", day, 15);
        await w.Db.Data.ExecAsync("insert into plan_settings (user_id, day_start) values ($1, '09:30') on conflict (user_id) do update set day_start = '09:30'", Ct, w.Anna.Id);
        await Run(w, At(day, 9, 29));
        Assert.Empty(await Notices(w, w.Anna.Id));
        await Run(w, At(day, 9, 30));
        Assert.Single(await Notices(w, w.Anna.Id));
    }

    [Theory]
    [InlineData(2027, 3, 27)]          // the clocks go forward on 28 March 2027
    [InlineData(2027, 10, 30)]         // and back on 31 October 2027
    public async Task Each_day_is_told_once_across_the_change_of_the_clocks(int year, int month, int from)
    {
        await using var w = await PlanWorld.StartAsync();
        var first = new DateOnly(year, month, from);
        for (var i = 0; i < 3; i++) await Entry(w, w.Anna.Id, "Training " + i, first.AddDays(i), 10);
        for (var i = 0; i < 3; i++)
        {
            await Run(w, At(first.AddDays(i), 6, 30));
            await Run(w, At(first.AddDays(i), 7));
            await Run(w, At(first.AddDays(i), 8));
        }
        var told = await Notices(w, w.Anna.Id);
        Assert.Equal(3, told.Count);
        Assert.All(told.Select((t, i) => (t, i)), x => Assert.Contains("10:00 Training " + x.i, x.t.Body));
    }

    [Fact]
    public async Task What_does_not_fit_is_told_once_a_day_and_inside_the_morning_when_both_come_together()
    {
        await using var w = await PlanWorld.StartAsync();
        var day = new DateOnly(2027, 1, 12);
        await Entry(w, w.Anna.Id, "Dentist Alex", day, 9);
        await LeftOut(w, w.Anna.Id, "Stretching", day);
        await Run(w, At(day, 7));
        await Run(w, At(day, 8));
        var told = Assert.Single(await Notices(w, w.Anna.Id));
        Assert.Equal("day", told.Kind);
        Assert.Contains("Stretching", told.Body);

        // Ben's day is empty: no morning line, but what does not fit is said, once
        await LeftOut(w, w.Ben.Id, "Walk", day);
        await Run(w, At(day, 7));
        await Run(w, At(day, 15));
        var bens = Assert.Single(await Notices(w, w.Ben.Id));
        Assert.Equal("unfit", bens.Kind);
        Assert.Contains("Walk", bens.Body);
        Assert.Single(await Notices(w, w.Anna.Id));

        // it comes up later in the day, after the morning notice
        var next = day.AddDays(1);
        await Entry(w, w.Anna.Id, "Picnic", next, 9);
        await Run(w, At(next, 7));
        await LeftOut(w, w.Anna.Id, "Training", next);
        await Run(w, At(next, 14));
        await Run(w, At(next, 16));
        Assert.Equal(["day", "day", "unfit"], (await Notices(w, w.Anna.Id)).Select(t => t.Kind));
    }

    [Fact]
    public async Task A_lost_Google_connection_is_told_once_until_it_is_back()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        await w.App.Services.GetRequiredService<Base.Accounts.OutsideStore>().SetClientAsync("google", Calendar.Google.GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        var day = new DateOnly(2027, 1, 12);
        Task State(string state) => w.Db.Data.ExecAsync("update outside_accounts set state = $2 where user_id = $1", Ct, w.Anna.Id, state);

        await Run(w, At(day, 1));
        Assert.Empty(await Notices(w, w.Anna.Id));
        await State("needs_reconnect");
        await Run(w, At(day, 2));
        await Run(w, At(day, 3));
        await Run(w, At(day.AddDays(3), 2));
        var told = Assert.Single(await Notices(w, w.Anna.Id), t => t.Kind == "google");
        Assert.Equal("/settings/google", told.Link);
        await State("connected");
        await Run(w, At(day.AddDays(4), 2));
        await State("needs_reconnect");
        await Run(w, At(day.AddDays(4), 3));
        Assert.Equal(2, (await Notices(w, w.Anna.Id)).Count(t => t.Kind == "google"));
        Assert.Empty(await Notices(w, w.Ben.Id));
    }
}

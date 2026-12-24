using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// "What is not up to date" (<see cref="ReadSyncHealth"/>): each cause, only for its owner, gone when the sync works again, nothing for a short failure. Against the stand-ins; persons A (anna) and B (ben); every name is made up.
/// </summary>
public class SyncHealthTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public async Task Sync(Person p) { await Sql("update google_calendar set next_sync_at = now() where user_id = $1", p.Id); await App.Worker.RunOnceAsync(Ct); }
        public Task Sql(string sql, params object?[] args) => Db.Data.ExecAsync(sql, Ct, args);
        public async Task<SyncHealth> Health(Person p) { var r = await p.Run(App.Svc<ReadSyncHealth>(), new None()); Assert.True(r.Ok, r.Error?.Code); return r.Value; }
        /// <summary>The person's calendar of that name was last read that long ago.</summary>
        public Task ReadAgo(Person p, string summary, TimeSpan ago) => Sql("update google_calendar set synced_at = $3 where user_id = $1 and summary = $2", p.Id, summary, DateTimeOffset.UtcNow - ago);
        public Task<string> CalendarState(Person p, string summary) => Db.Data.ScalarAsync<string>("select sync_state from google_calendar where user_id = $1 and summary = $2", Ct, p.Id, summary)!;
    }

    private const string Family = "Family dates";

    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        await app.Services.GetRequiredService<Base.Accounts.OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        var w = new World(db, app, anna, ben);
        foreach (var p in new[] { anna, ben })
        {
            Assert.Equal("ok", await p.ConnectAsync());
            foreach (var cal in (await p.Run(app.Svc<ReadCalendars>(), new None())).Value.Where(c => c.Summary == Family))
                Assert.True((await p.Run(app.Svc<UpdateCalendar>(), new CalendarChoiceInput(cal.Id, true, null, null, null))).Ok);
            await w.Sync(p);
        }
        return w;
    }

    [Fact]
    public async Task A_refused_calendar_is_named_only_to_its_owner_and_only_after_the_normal_retry_and_goes_away_when_read_again()
    {
        await using var w = await StartAsync();
        Assert.False((await w.Health(w.Anna)).Any);

        await w.ReadAgo(w.Anna, Family, TimeSpan.FromMinutes(20));
        w.App.Google.FailNext(403, "forbidden");
        await w.Sql("update google_calendar set next_sync_at = now() where user_id = $1 and summary = $2", w.Anna.Id, Family);
        await w.App.Worker.RunOnceAsync(Ct);
        Assert.Equal("error", await w.CalendarState(w.Anna, Family));
        Assert.False((await w.Health(w.Anna)).Any);                                   // one failed round: the retry comes

        await w.ReadAgo(w.Anna, Family, TimeSpan.FromHours(3));
        var bad = Assert.Single((await w.Health(w.Anna)).Calendars);
        Assert.Equal((Family, "error"), (bad.Name, bad.Code));
        Assert.True(bad.Since < DateTimeOffset.UtcNow.AddHours(-2));
        Assert.False((await w.Health(w.Ben)).Any);

        await w.Sync(w.Anna);
        Assert.False((await w.Health(w.Anna)).Any);
    }

    [Fact]
    public async Task A_short_network_failure_shows_nothing_and_does_not_count_as_a_read_and_a_day_without_one_does()
    {
        await using var w = await StartAsync();
        await w.ReadAgo(w.Anna, Family, TimeSpan.FromMinutes(20));
        w.App.Google.SetDown(true);
        await w.Sync(w.Anna);
        Assert.False((await w.Health(w.Anna)).Any);
        var last = await w.Db.Data.ScalarAsync<DateTime>("select synced_at from google_calendar where user_id = $1 and summary = $2", Ct, w.Anna.Id, Family);
        Assert.True(last < DateTime.UtcNow.AddMinutes(-19));                    // the failed read did not move "last read"

        await w.ReadAgo(w.Anna, Family, TimeSpan.FromHours(25));
        await w.Sync(w.Anna);
        var bad = Assert.Single((await w.Health(w.Anna)).Calendars);
        Assert.Equal("stale", bad.Code);
        Assert.False((await w.Health(w.Ben)).Any);

        w.App.Google.SetDown(false);
        await w.Sync(w.Anna);
        Assert.False((await w.Health(w.Anna)).Any);
    }

    [Fact]
    public async Task A_lost_connection_is_said_once_to_its_owner_and_a_reconnect_removes_it()
    {
        await using var w = await StartAsync();
        await w.ReadAgo(w.Anna, Family, TimeSpan.FromHours(30));
        await w.Sql("update outside_accounts set state = 'needs_reconnect' where user_id = $1", w.Anna.Id);
        var health = await w.Health(w.Anna);
        Assert.True(health.ConnectionLost);
        Assert.NotNull(health.LostSince);
        Assert.Empty(health.Calendars);                                               // the cause, not every calendar
        Assert.False((await w.Health(w.Ben)).Any);

        Assert.Equal("ok", await w.Anna.ConnectAsync());
        await w.Sync(w.Anna);
        Assert.False((await w.Health(w.Anna)).Any);
    }

    [Fact]
    public async Task Writes_that_keep_failing_are_said_after_a_while_and_only_to_their_owner()
    {
        await using var w = await StartAsync();
        var start = DateTimeOffset.UtcNow.AddDays(1);
        w.App.Google.SetDown(true);
        Assert.True((await w.Anna.Run(w.App.Svc<AddEntry>(), new AddEntryInput("Swim (example)", start.ToString("o"), start.AddHours(1).ToString("o"), null, true))).Ok);
        await w.App.Worker.RunOnceAsync(Ct);
        await w.Sql("update outbox set attempts = 5 where user_id = $1", w.Anna.Id);
        Assert.Null((await w.Health(w.Anna)).WritesSince);                            // failing for seconds: the retries are still running

        await w.Sql("update outbox set created_at = now() - interval '1 hour' where user_id = $1", w.Anna.Id);
        Assert.NotNull((await w.Health(w.Anna)).WritesSince);
        Assert.Null((await w.Health(w.Ben)).WritesSince);

        w.App.Google.SetDown(false);
        await w.Sql("update outbox set next_try_at = now() where user_id = $1", w.Anna.Id);
        await w.App.Worker.RunOnceAsync(Ct);
        Assert.False((await w.Health(w.Anna)).Any);
    }

    [Fact]
    public async Task A_calendar_the_person_hid_from_the_AI_keeps_its_name_hidden_at_the_tool_door()
    {
        await using var w = await StartAsync();
        await w.Sql("update google_calendar set sync_state = 'error' where user_id = $1 and summary = $2", w.Anna.Id, Family);
        await w.ReadAgo(w.Anna, Family, TimeSpan.FromHours(3));
        Assert.Equal(Family, Assert.Single((await w.Health(w.Anna)).Calendars).Name);
        var ai = await AsVia(w.App, w.Anna, Via.Token, w.App.Svc<ReadSyncHealth>(), new None());
        Assert.True(ai.Ok, ai.Error?.Code);
        Assert.Equal("", Assert.Single(ai.Value.Calendars).Name);
    }

    private static async Task<string> Page(World w, Person p, string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("Cookie", p.Cookie);
        req.Headers.Add("Accept-Language", "en");
        var res = await p.Http.SendAsync(req);
        return System.Net.WebUtility.HtmlDecode(await res.Content.ReadAsStringAsync());
    }

    private static Task Refused(World w, Person p, TimeSpan ago) =>
        w.Sql("update google_calendar set sync_state = 'error', synced_at = $3, next_sync_at = now() + interval '30 minutes' where user_id = $1 and summary = $2", p.Id, Family, DateTimeOffset.UtcNow - ago);

    [Fact]
    public async Task The_changes_page_says_it_once_the_settings_mark_the_row_and_nothing_stands_above_the_calendar()
    {
        await using var w = await StartAsync();
        Assert.DoesNotContain("Try again", await Page(w, w.Anna, "/changes"));
        await Refused(w, w.Anna, TimeSpan.FromHours(30));
        var day = await Page(w, w.Anna, "/changes");
        Assert.Contains("“Family dates” has not been read since", day);
        Assert.Contains("name=\"next\" value=\"/changes\"", day);
        Assert.DoesNotContain("family-dates@example.com", day);                       // never an id of Google's
        Assert.Contains("Not read since", await Page(w, w.Anna, "/settings/google"));
        Assert.DoesNotContain("has not been read", await Page(w, w.Ben, "/changes"));
        Assert.DoesNotContain("Not read since", await Page(w, w.Ben, "/settings/google"));

        await w.Sql("update outside_accounts set state = 'needs_reconnect' where user_id = $1", w.Anna.Id);
        var lost = await Page(w, w.Anna, "/changes");
        Assert.Contains("Google is no longer connected.", lost);
        Assert.Contains("Connect again", lost);
        Assert.DoesNotContain("Try again", lost);
        Assert.Contains("Google is no longer connected.", await Page(w, w.Anna, "/settings/google"));

        // whatever is wrong, lost or empty: nothing comes between the bar and the calendar, so the layout never jumps
        var entry = await w.Anna.Run(w.App.Svc<AddEntry>(), new AddEntryInput("Lost (example)", "2026-03-04T10:00:00Z", "2026-03-04T11:00:00Z"));
        await w.App.Services.GetRequiredService<Calendar.Entries.EntryStore>().AddNoticeAsync(w.Anna.Id, entry.Value.Id, "google_won", new { title = "Mine (example)" }, TestContext.Current.CancellationToken);
        Assert.Contains("Mine (example)", await Page(w, w.Anna, "/changes"));
        foreach (var view in new[] { "day", "3day", "week", "month", "year", "agenda" })
        {
            var html = await Page(w, w.Anna, "/?view=" + view + "&date=2026-03-04&family=1");
            Assert.DoesNotContain("class=\"notice", html);
            Assert.DoesNotContain("Mine (example)", html);
            Assert.DoesNotContain("no longer connected", html);
        }
    }

    [Fact]
    public async Task Try_again_reads_a_calendar_in_error_at_once_says_whether_it_worked_and_is_throttled()
    {
        await using var w = await StartAsync();
        await Refused(w, w.Anna, TimeSpan.FromHours(30));
        w.App.Google.SetDown(true);
        var token = await w.Anna.FormTokenAsync();
        async Task<(string? Location, string Toast)> Press()
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/settings/google/sync") { Content = new FormUrlEncodedContent([new("_token", token), new("next", "/?view=week")]) };
            req.Headers.Add("Cookie", w.Anna.Cookie);
            req.Headers.Add("Origin", TestApp.Origin);
            var res = await w.Anna.Http.SendAsync(req);
            return (res.Headers.Location?.ToString(), string.Join(' ', res.Headers.TryGetValues("Set-Cookie", out var c) ? c : []));
        }
        var (location, toast) = await Press();
        Assert.StartsWith("/?view=week", location);
        Assert.Contains("sync.failed_again", location + toast);
        var (again, wait) = await Press();                                            // within ten seconds
        Assert.StartsWith("/?view=week", again);
        Assert.Contains("google.hint.wait", again + wait);
        Assert.Equal(ErrorKind.TooMany, (await w.Anna.Run(w.App.Svc<SyncGoogleNow>(), new None())).Error!.Kind);

        await Refused(w, w.Ben, TimeSpan.FromHours(30));
        w.App.Google.SetDown(false);
        var ran = await w.Ben.Run(w.App.Svc<SyncGoogleNow>(), new None());            // its wait of 30 minutes is skipped
        Assert.True(ran.Ok && ran.Value.Worked, ran.Error?.Code);
        Assert.False((await w.Health(w.Ben)).Any);
    }

    /// <summary>The call as the tool door makes it: the person's caller with the way in it came by.</summary>
    private static async Task<Result<TOut>> AsVia<TIn, TOut>(TestApp app, Person p, Via via, Service<TIn, TOut> service, TIn input)
    {
        await using var probe = app.Services.CreateAsyncScope();
        var first = probe.ServiceProvider.GetRequiredService<RequestScope>();
        first.Enter();
        first.SetClient(new ClientInfo("127.0.0.1", "test agent"));
        var caller = await first.ResolveCallerAsync(p.Cookie[(p.Cookie.IndexOf('=') + 1)..], default);
        await using var scope = app.Services.CreateAsyncScope();
        var rs = scope.ServiceProvider.GetRequiredService<RequestScope>();
        rs.Enter();
        rs.SetClient(new ClientInfo("127.0.0.1", "test agent"));
        rs.UseCaller(caller! with { Via = via });
        return await rs.Run(service, input, default);
    }
}

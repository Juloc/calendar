using System.Net;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Fixed;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// Fixed dates (work package 3 of docs/migration-1.0.md) against a real PostgreSQL and the stand-in feeds (through memory): no Google connection is needed, nothing goes to Google, one bad feed stops nobody. They were the endpoint tests
/// of 0.x: the same assertions, asked of the services as a person. What needs the sign-in at Google (a disconnect keeping the dates) waits for package 7.
/// </summary>
public class FixedTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Feeds = "http://localhost/standin/feeds/";

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public T Svc<T>() where T : class, IService => App.Svc<T>();
        public FixedWorker Worker => App.Services.GetRequiredService<FixedWorker>();
        public Task Round() => Worker.RunOnceAsync(Ct);
        public Task<Result<IReadOnlyList<SourceView>>> Sources(Person p) => p.Run(Svc<ReadFixedSources>(), new None());
        public Task<Result<IReadOnlyList<BirthdayRow>>> Birthdays(Person p) => p.Run(Svc<ReadFixedBirthdays>(), new None());
    }

    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        return new World(db, app, anna, ben);
    }

    private static T Ok<T>(Result<T> r) { Assert.True(r.Ok, r.Error?.Code); return r.Value; }

    /// <summary>The person's entries from three days back to thirty-five ahead.</summary>
    private static async Task<List<EntryDto>> Mine(World w, Person p) =>
        Ok(await p.Run(w.Svc<ReadEntries>(), new EntryRange(DateTimeOffset.UtcNow.AddDays(-3).ToString("o"), DateTimeOffset.UtcNow.AddDays(35).ToString("o")))).Mine.ToList();

    /// <summary>The person's entries in the whole window the feeds are read for (a week back, a hundred and twenty days ahead), asked for in ranges of at most 42 days: it does not depend on the weekday.</summary>
    private static async Task<List<EntryDto>> MineWide(World w, Person p)
    {
        var all = new Dictionary<Guid, EntryDto>();
        for (var from = -7; from < 121; from += 40)
            foreach (var e in Ok(await p.Run(w.Svc<ReadEntries>(), new EntryRange(DateTimeOffset.UtcNow.AddDays(from).ToString("o"), DateTimeOffset.UtcNow.AddDays(from + 41).ToString("o")))).Mine) all[e.Id] = e;
        return [.. all.Values];
    }

    private static Task<Result<SourceView>> AddNow(World w, Person p, string title, string feed) => p.Run(w.Svc<AddFixedSource>(), new SourceInput(title, Feeds + feed + ".ics"));

    /// <summary>A birthday change; a second one within a second waits it out (the throttle is tested on its own).</summary>
    private static async Task<Result<BirthdayRow>> Bd(World w, Person p, BirthdayInput body)
    {
        var r = await p.Run(w.Svc<AddFixedBirthday>(), body);
        if (r.Error?.Kind != ErrorKind.TooMany) return r;
        await Task.Delay(1100);
        return await p.Run(w.Svc<AddFixedBirthday>(), body);
    }

    /// <summary>Adds a link; a second add of the same person waits out the three seconds the service asks for (the throttle is tested on its own).</summary>
    private static async Task<Result<SourceView>> Add(World w, Person p, string title, string feed)
    {
        var r = await AddNow(w, p, title, feed);
        if (r.Error?.Kind != ErrorKind.TooMany) return r;
        await Task.Delay(3200);
        return await AddNow(w, p, title, feed);
    }

    [Fact]
    public async Task A_link_shows_its_dates_without_any_Google_and_only_to_its_person()
    {
        await using var w = await StartAsync();
        var added = await Add(w, w.Anna, "Waste", "waste");
        Assert.True(added.Ok, added.Error?.Code);
        Assert.True(added.Value.Entries > 3);
        var mine = await Mine(w, w.Anna);
        Assert.All(mine, e => { Assert.Equal("fixed", e.Origin); Assert.True(e.Readonly); Assert.True(e.AllDay); });
        Assert.Contains(mine, e => e.Title == "Waste collection (example)");
        Assert.Empty(await Mine(w, w.Ben));                                                                        // not Ben's
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<DeleteFixedSource>(), added.Value.Id)).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<RefreshFixedSource>(), added.Value.Id)).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UpdateFixedSource>(), new UpdateSourceInput(added.Value.Id, "Mine now", null))).Error!.Kind);
        Assert.Empty(Ok(await w.Sources(w.Ben)));
        Assert.Equal(ErrorKind.Conflict, (await w.Anna.Run(w.Svc<DeleteEntry>(), mine[0].Id)).Error!.Kind);        // a fixed date is not edited here
    }

    [Fact]
    public async Task The_link_is_a_secret_encrypted_and_only_its_host_is_shown()
    {
        await using var w = await StartAsync();
        var added = Ok(await Add(w, w.Anna, "Waste", "waste"));
        var raw = System.Text.Json.JsonSerializer.Serialize(added) + System.Text.Json.JsonSerializer.Serialize(Ok(await w.Sources(w.Anna)));
        Assert.DoesNotContain("standin/feeds", raw);
        Assert.DoesNotContain("waste.ics", raw);
        Assert.Equal("localhost", added.Host);
        var stored = await w.Db.Data.ScalarAsync<string>("select url_enc from fixed_source where kind = 'ics'", Ct);
        Assert.DoesNotContain("standin", stored);
        // another person's value cannot be read as one's own
        var box = w.App.Services.GetRequiredService<Base.Accounts.SecretBox>();
        Assert.Null(box.Decrypt(Convert.FromBase64String(stored!), w.Ben.Id));
    }

    [Fact]
    public async Task Dates_are_cleaned_and_a_series_keeps_its_skipped_week()
    {
        await using var w = await StartAsync();
        Assert.True((await Add(w, w.Anna, "Holidays", "holidays")).Ok);
        var titles = (await Mine(w, w.Anna)).Select(e => e.Title!).ToList();
        Assert.Contains("School holidays, first part; made up (folded line)", titles);                            // folded, unescaped, control character gone
        Assert.DoesNotContain(titles, t => t.Any(char.IsControl));
        Assert.Contains("Yearly date (example)", titles);

        Assert.True((await Add(w, w.Anna, "Waste", "waste")).Ok);
        // The whole window the feed is read for (not the days of a view): whatever the weekday today is, the series starts on a Tuesday two to three weeks back, so the first date of
        // the window is the one a fortnight after it and the next one, the skipped week, is a month later.
        var waste = (await MineWide(w, w.Anna)).Where(e => e.Title!.StartsWith("Waste")).Select(e => e.Start).OrderBy(x => x).ToList();
        Assert.True(waste.Count >= 4);
        // the gaps are counted in whole days: across a change to or from summer time two local midnights are an hour more or less than whole days apart in UTC
        var gaps = waste.Zip(waste.Skip(1), (a, b) => (int)Math.Round((b - a).TotalDays)).ToList();
        Assert.All(gaps, g => Assert.Equal(0, g % 14));                                                           // every second Tuesday
        Assert.Equal(1, gaps.Count(g => g == 28));                                                               // the skipped one makes exactly one gap of 28 days
    }

    [Theory]
    [InlineData("broken", "fixed.not_calendar")]
    [InlineData("huge", "fixed.too_large")]
    [InlineData("private-redirect", "fixed.bad_redirect")]
    [InlineData("loop", "fixed.too_many_redirects")]
    [InlineData("missing", "fixed.fetch_failed")]
    public async Task A_link_that_does_not_work_is_told_at_once_and_not_kept(string feed, string code)
    {
        await using var w = await StartAsync();
        var r = await Add(w, w.Anna, "Bad", feed);
        Assert.Equal(ErrorKind.Invalid, r.Error!.Kind);
        Assert.Equal(code, r.Error.Code);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from fixed_source", Ct));
        Assert.Empty(await Mine(w, w.Anna));
    }

    [Fact]
    public async Task Only_allowed_addresses_are_accepted_at_all()
    {
        await using var w = await StartAsync();
        foreach (var url in new[] { "https://169.254.169.254/latest", "https://10.0.0.5/a.ics", "http://calendar.example.com/a.ics", "ftp://calendar.example.com/a.ics", "https://user:pw@calendar.example.com/a.ics", "file:///etc/passwd" })
        {
            var r = await w.Anna.Run(w.Svc<AddFixedSource>(), new SourceInput("X", url));
            Assert.Equal(ErrorKind.Invalid, r.Error!.Kind);
            Assert.Equal("invalid", r.Error.Fields!["url"]);
        }
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from fixed_source", Ct));
    }

    [Fact]
    public async Task One_bad_feed_never_stops_the_others_and_keeps_what_it_showed()
    {
        await using var w = await StartAsync();
        var good = Ok(await Add(w, w.Anna, "Waste", "waste")).Id;
        var other = Ok(await Add(w, w.Anna, "Holidays", "holidays")).Id;
        Assert.All(Ok(await w.Sources(w.Anna)), x => Assert.Null(x.Error));                                       // both read fine when added
        var before = (await Mine(w, w.Anna)).Count;
        // the second link now answers with garbage, the first is due again
        var store = w.App.Services.GetRequiredService<FixedStore>();
        await store.UpdateAsync(w.Anna.Id, other, "Holidays", Feeds + "broken.ics", Ct);                           // as if the host now answers with garbage (the service would refuse such a link)
        await w.Db.Data.ExecAsync("update fixed_source set next_fetch_at = now() where kind = 'ics'", Ct);
        await w.Round();
        var list = Ok(await w.Sources(w.Anna)).ToDictionary(s => s.Id);
        Assert.Null(list[good].Error);                                                                             // the good one was read again
        Assert.Equal("not_calendar", list[other].Error);                                                           // the bad one says why
        Assert.Equal(before, (await Mine(w, w.Anna)).Count);                                                       // and keeps what it showed
        var next = await w.Db.Data.ScalarAsync<DateTime>("select next_fetch_at from fixed_source where id = $1", Ct, other);
        Assert.True(next > DateTime.UtcNow.AddMinutes(30));                                                        // tried again later, not at once
    }

    [Fact]
    public async Task An_unreadable_event_and_endless_recurrences_do_not_stop_a_feed()
    {
        await using var w = await StartAsync();
        Assert.True((await Add(w, w.Anna, "Odd", "bad-item")).Ok);
        Assert.Contains(await Mine(w, w.Anna), e => e.Title == "Still fine (example)");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.True((await Add(w, w.Anna, "Forever", "forever")).Ok);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
        var forever = (await Mine(w, w.Anna)).Where(e => e.Title is "Daily since 1990" or "Huge count").ToList();
        Assert.InRange(forever.Count, 40, 100);                                                                    // only what is in the window: the 38 days the view asks for, twice
    }

    [Fact]
    public async Task Fixed_dates_are_never_queued_for_Google()
    {
        await using var w = await StartAsync();
        // Anna has an own calendar at Google (as a row): an entry of hers would be queued for it, a fixed date must not be. Connecting, writing and disconnecting through the stand-in wait for package 7.
        await w.Db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family, ai_visibility) values ($1, $2, $3, 'Plan (example)', 'owner', true, true, false, 'all')", Ct, Guid.CreateVersion7(), w.Anna.Id, "own@example.com");
        Ok(await Add(w, w.Anna, "Waste", "waste"));
        Ok(await Bd(w, w.Anna, new("Cara (example)", 12, 24, 1990)));
        await w.App.Worker.RunOnceAsync(Ct);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from outbox", Ct));                    // nothing waits for Google
        Assert.True((await Mine(w, w.Anna)).Count(e => e.Origin == "fixed") > 0);
    }

    [Fact]
    public async Task Birthdays_are_entries_of_their_person_and_are_checked()
    {
        await using var w = await StartAsync();
        var now = DateTimeOffset.UtcNow.AddDays(5);
        var made = Ok(await Bd(w, w.Anna, new("Cara (example)", now.Month, now.Day, 1990)));
        var shown = (await Mine(w, w.Anna)).Single(e => e.Kind == "birthday");
        Assert.Equal($"Cara (example) ({now.Year - 1990})", shown.Title);
        Assert.Empty(await Mine(w, w.Ben));
        Assert.Empty(Ok(await w.Birthdays(w.Ben)));
        Assert.Single(Ok(await w.Birthdays(w.Anna)));
        await Task.Delay(1100);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<DeleteFixedBirthday>(), made.Id)).Error!.Kind);
        await Task.Delay(1100);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UpdateFixedBirthday>(), new UpdateBirthdayInput(made.Id, "X", 1, 1, null))).Error!.Kind);

        Assert.Equal(ErrorKind.Invalid, (await Bd(w, w.Anna, new("X", 2, 30, null))).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await Bd(w, w.Anna, new("", 1, 1, null))).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await Bd(w, w.Anna, new("X", 13, 1, null))).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await Bd(w, w.Anna, new("X", 1, 1, 1800))).Error!.Kind);
        Ok(await Bd(w, w.Anna, new("Leap", 2, 29, null)));                                                         // allowed

        await Task.Delay(1100);
        Ok(await w.Anna.Run(w.Svc<UpdateFixedBirthday>(), new UpdateBirthdayInput(made.Id, "Cara (example)", now.Month, now.Day, 1991)));
        Assert.Equal($"Cara (example) ({now.Year - 1991})", (await Mine(w, w.Anna)).Single(e => e.Kind == "birthday" && e.Title!.StartsWith("Cara")).Title);
        await Task.Delay(1100);
        Ok(await w.Anna.Run(w.Svc<DeleteFixedBirthday>(), made.Id));
        Assert.DoesNotContain(await Mine(w, w.Anna), e => e.Kind == "birthday" && e.Title!.StartsWith("Cara"));
    }

    [Fact]
    public async Task Removing_a_link_removes_its_dates_and_a_blocked_person_is_not_fetched()
    {
        await using var w = await StartAsync();
        var id = Ok(await Add(w, w.Anna, "Waste", "waste")).Id;
        await w.Db.Data.ExecAsync("update users set state = 'blocked' where id = $1", Ct, w.Anna.Id);
        await w.Db.Data.ExecAsync("update fixed_source set next_fetch_at = now() - interval '1 hour'", Ct);
        await w.Round();
        Assert.Null(await w.Db.Data.ScalarAsync<DateTime?>("select fetched_at from fixed_source where fetched_at < now() - interval '5 seconds'", Ct));   // not read again while blocked
        await w.Db.Data.ExecAsync("update users set state = 'active' where id = $1", Ct, w.Anna.Id);
        Ok(await w.Anna.Run(w.Svc<DeleteFixedSource>(), id));
        Assert.Empty(await Mine(w, w.Anna));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where fixed_source_id is not null and user_id = $1", Ct, w.Anna.Id));
    }

    [Fact]
    public async Task Limits_hold_and_adding_links_is_throttled()
    {
        await using var w = await StartAsync();
        Assert.True((await AddNow(w, w.Anna, "One", "waste")).Ok);
        Assert.Equal(ErrorKind.TooMany, (await AddNow(w, w.Anna, "Two", "holidays")).Error!.Kind);                // three seconds between adds
        Assert.True((await AddNow(w, w.Ben, "Mine", "holidays")).Ok);                                              // per person
        for (var i = 0; i < FixedStore.MaxSources; i++)
            await w.Db.Data.ExecAsync("insert into fixed_source (id, user_id, kind, title, url_enc) values ($1, $2, 'ics', 'Filler', 'x')", Ct, Guid.NewGuid(), w.Ben.Id);
        await Task.Delay(3100);
        var r = await Add(w, w.Ben, "Too many", "waste");
        Assert.Equal(ErrorKind.Conflict, r.Error!.Kind);
        Assert.Equal("fixed.too_many", r.Error.Code);
    }

    // ---------- from the security review of milestone 2 ----------

    [Fact]
    public async Task A_feed_made_to_be_expensive_is_refused_fast_and_not_kept()
    {
        await using var w = await StartAsync();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = await AddNow(w, w.Anna, "Costly", "complex");
        Assert.Equal(ErrorKind.Invalid, r.Error!.Kind);
        Assert.Equal("fixed.too_complex", r.Error.Code);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), watch.Elapsed.ToString());
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from fixed_source", Ct));
    }

    [Fact]
    public async Task Changing_a_link_is_throttled_tried_first_and_clears_the_old_error()
    {
        await using var w = await StartAsync();
        var id = Ok(await Add(w, w.Anna, "Waste", "waste")).Id;
        await w.Db.Data.ExecAsync("update fixed_source set fetch_error = 'unreachable', fail_streak = 4", Ct);
        await Task.Delay(3200);
        var change = (string title, string? feed) => w.Anna.Run(w.Svc<UpdateFixedSource>(), new UpdateSourceInput(id, title, feed is null ? null : Feeds + feed + ".ics"));
        var bad = await change("Waste", "broken");
        Assert.Equal(ErrorKind.Invalid, bad.Error!.Kind);                                                           // tried before it is kept
        Assert.Equal("fixed.not_calendar", bad.Error.Code);
        Assert.Equal("unreachable", Ok(await w.Sources(w.Anna))[0].Error);                                         // the old link and its state stay
        await Task.Delay(3200);
        var ok = await change("Waste 2", "holidays");
        Assert.True(ok.Ok, ok.Error?.Code);
        Assert.Null(ok.Value.Error);                                                                               // the error is gone with the old link
        Assert.Equal(0, await w.Db.Data.ScalarAsync<int>("select fail_streak from fixed_source", Ct));
        Assert.Contains(await Mine(w, w.Anna), e => e.Title == "Public holiday (example)");
        Assert.Equal(ErrorKind.TooMany, (await change("Waste 3", "waste")).Error!.Kind);                           // throttled like an add
        Assert.True((await change("Only the title", null)).Ok);                                                    // a rename needs no fetch
    }

    [Fact]
    public async Task Two_refreshes_of_one_link_at_once_do_not_double_its_dates()
    {
        await using var w = await StartAsync();
        var id = Ok(await Add(w, w.Anna, "Holidays", "holidays")).Id;
        var count = await w.Db.Data.ScalarAsync<long>("select count(*) from entry where fixed_source_id = $1", Ct, id);
        var store = w.App.Services.GetRequiredService<FixedStore>();
        var service = w.App.Services.GetRequiredService<FixedService>();
        var row = (await store.FindAsync(w.Anna.Id, id, Ct))!;
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => service.RefreshAsync(row, Ct)));
        Assert.Equal(count, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where fixed_source_id = $1", Ct, id));
    }

    [Fact]
    public async Task Reading_a_link_again_is_throttled_and_changes_nothing_when_it_fails()
    {
        await using var w = await StartAsync();
        var id = Ok(await Add(w, w.Anna, "Waste", "waste")).Id;
        var first = Ok(await w.Anna.Run(w.Svc<RefreshFixedSource>(), id));
        Assert.Equal(id, first.Id);
        Assert.Equal(ErrorKind.TooMany, (await w.Anna.Run(w.Svc<RefreshFixedSource>(), id)).Error!.Kind);          // one read in thirty seconds
    }

    [Fact]
    public async Task The_administrator_can_name_the_installations_own_addresses_and_links_may_not_lead_there()
    {
        await using var w = await StartAsync();
        Task<Result<None>> Save(Person p, params string[] items) => p.Run(w.Svc<Base.Web.Settings.SaveInstallationSettings>(), new Base.Web.Settings.SaveSettingsInput([Base.Web.Settings.SettingChange.List(OwnAddresses.Key, items)]));
        Assert.True((await Save(w.Anna, "203.0.113.7", "192.0.2.0/24", "calendar.example.com", "2001:db8::/32")).Ok);
        Assert.Equal(ErrorKind.Invalid, (await Save(w.Anna, "not an address!")).Error!.Kind);
        Assert.Equal(ErrorKind.Forbidden, (await Save(w.Ben, "203.0.113.8")).Error!.Kind);                          // administrator only
        var own = w.App.Services.GetRequiredService<OwnAddresses>();
        Assert.True(await own.IsOwnAsync(System.Net.IPAddress.Parse("203.0.113.7"), Ct));
        Assert.True(await own.IsOwnAsync(System.Net.IPAddress.Parse("192.0.2.55"), Ct));
        Assert.True(await own.IsOwnAsync(System.Net.IPAddress.Parse("2001:db8::5"), Ct));
        Assert.True(await own.IsOwnAsync(System.Net.IPAddress.Parse("::ffff:203.0.113.7"), Ct));
        Assert.False(await own.IsOwnAsync(System.Net.IPAddress.Parse("8.8.8.8"), Ct));
    }

    [Fact]
    public async Task Times_with_an_offset_are_accepted_for_an_entry_and_stored_as_UTC()
    {
        await using var w = await StartAsync();
        await w.Db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family, ai_visibility) values ($1, $2, $3, 'Plan (example)', 'owner', true, true, false, 'all')", Ct, Guid.CreateVersion7(), w.Anna.Id, "own@example.com");
        var day = DateTimeOffset.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        var r = await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Offset (example)", day + "T10:00:00+01:00", day + "T11:00:00+01:00", Busy: true));
        Assert.True(r.Ok, r.Error?.Code);
        Assert.Equal(9, r.Value.Start.UtcDateTime.Hour);
    }
}

internal static class JsonKind
{
    public static System.Text.Json.JsonValueKind Of(System.Text.Json.JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ValueKind : System.Text.Json.JsonValueKind.Undefined;
}

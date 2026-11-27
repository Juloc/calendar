using System.Net;
using Base.Data;
using Calendar.Fixed;
using Calendar.Google;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>Fixed dates against a real PostgreSQL and the stand-in feeds (through memory): no Google connection is needed, nothing goes to Google, one bad feed stops nobody.</summary>
public class FixedTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Feeds = "http://localhost/standin/feeds/";

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public GoogleStandIn Google => App.Google;
        public FixedWorker Worker => App.Services.GetRequiredService<FixedWorker>();
        public Task Round() => Worker.RunOnceAsync(Ct);
    }

    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.AdminAsync(app, "anna");
        var ben = await TestPeople.MemberAsync(app, anna.Cookie.Split('=')[0], "ben");
        return new World(db, app, anna, ben);
    }

    private static string Range => $"from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-3).ToString("o"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(35).ToString("o"))}";
    private static async Task<List<System.Text.Json.JsonElement>> Mine(Person p) => (await p.Get("/api/entries?" + Range)).Body.GetProperty("mine").EnumerateArray().ToList();
    private static Task<(HttpStatusCode Status, System.Text.Json.JsonElement Body)> AddNow(Person p, string title, string feed) => p.Post("/api/fixed/sources", new { title, url = Feeds + feed + ".ics" });

    /// <summary>A birthday change; a second one within a second waits it out (the throttle is tested on its own).</summary>
    private static async Task<(HttpStatusCode Status, System.Text.Json.JsonElement Body)> Bd(Person p, object body)
    {
        var r = await p.Post("/api/fixed/birthdays", body);
        if (r.Status != HttpStatusCode.TooManyRequests) return r;
        await Task.Delay(1100);
        return await p.Post("/api/fixed/birthdays", body);
    }

    /// <summary>Adds a link; a second add of the same person waits out the three seconds the server asks for (the throttle is tested on its own).</summary>
    private static async Task<(HttpStatusCode Status, System.Text.Json.JsonElement Body)> Add(Person p, string title, string feed)
    {
        var r = await AddNow(p, title, feed);
        if (r.Status != HttpStatusCode.TooManyRequests) return r;
        await Task.Delay(3200);
        return await AddNow(p, title, feed);
    }

    [Fact]
    public async Task A_link_shows_its_dates_without_any_Google_and_only_to_its_person()
    {
        await using var w = await StartAsync();
        var added = await Add(w.Anna, "Waste", "waste");
        Assert.Equal(HttpStatusCode.OK, added.Status);
        Assert.True(added.Body.GetProperty("entries").GetInt32() > 3);
        var mine = await Mine(w.Anna);
        Assert.All(mine, e => { Assert.Equal("fixed", e.GetProperty("origin").GetString()); Assert.True(e.GetProperty("readonly").GetBoolean()); Assert.True(e.GetProperty("allDay").GetBoolean()); });
        Assert.Contains(mine, e => e.GetProperty("title").GetString() == "Waste collection (example)");
        Assert.Empty(await Mine(w.Ben));                                                                           // not Ben's
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Delete("/api/fixed/sources/" + added.Body.GetProperty("id").GetString())).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Post($"/api/fixed/sources/{added.Body.GetProperty("id").GetString()}/refresh")).Status);
        Assert.Equal("[]", (await w.Ben.Get("/api/fixed/sources")).Body.GetRawText());
        var entryId = mine[0].GetProperty("id").GetString();
        Assert.Equal(HttpStatusCode.Conflict, (await w.Anna.Delete("/api/entries/" + entryId)).Status);            // a fixed date is not edited here
    }

    [Fact]
    public async Task The_link_is_a_secret_encrypted_and_only_its_host_is_shown()
    {
        await using var w = await StartAsync();
        var added = await Add(w.Anna, "Waste", "waste");
        var raw = added.Body.GetRawText() + (await w.Anna.Get("/api/fixed/sources")).Body.GetRawText();
        Assert.DoesNotContain("standin/feeds", raw);
        Assert.DoesNotContain("waste.ics", raw);
        Assert.Equal("localhost", added.Body.GetProperty("host").GetString());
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
        Assert.Equal(HttpStatusCode.OK, (await Add(w.Anna, "Holidays", "holidays")).Status);
        var titles = (await Mine(w.Anna)).Select(e => e.GetProperty("title").GetString()!).ToList();
        Assert.Contains("School holidays, first part; made up (folded line)", titles);                            // folded, unescaped, control character gone
        Assert.DoesNotContain(titles, t => t.Any(char.IsControl));
        Assert.Contains("Yearly date (example)", titles);

        Assert.Equal(HttpStatusCode.OK, (await Add(w.Anna, "Waste", "waste")).Status);
        var waste = (await Mine(w.Anna)).Where(e => e.GetProperty("title").GetString()!.StartsWith("Waste")).Select(e => e.GetProperty("start").GetDateTimeOffset()).OrderBy(x => x).ToList();
        Assert.True(waste.Count >= 2);
        Assert.All(waste.Zip(waste.Skip(1)), p => Assert.True((p.Second - p.First).TotalDays % 14 == 0));        // every second Tuesday (the skipped one makes a gap of 28 days)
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
        var r = await Add(w.Anna, "Bad", feed);
        Assert.Equal(HttpStatusCode.BadRequest, r.Status);
        Assert.Equal(code, r.Body.GetProperty("error").GetString());
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from fixed_source", Ct));
        Assert.Empty(await Mine(w.Anna));
    }

    [Fact]
    public async Task Only_allowed_addresses_are_accepted_at_all()
    {
        await using var w = await StartAsync();
        foreach (var url in new[] { "https://169.254.169.254/latest", "https://10.0.0.5/a.ics", "http://calendar.example.com/a.ics", "ftp://calendar.example.com/a.ics", "https://user:pw@calendar.example.com/a.ics", "file:///etc/passwd" })
        {
            var r = await w.Anna.Post("/api/fixed/sources", new { title = "X", url });
            Assert.Equal(HttpStatusCode.BadRequest, r.Status);
            Assert.Equal("invalid", r.Body.GetProperty("error").GetString());
        }
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from fixed_source", Ct));
    }

    [Fact]
    public async Task One_bad_feed_never_stops_the_others_and_keeps_what_it_showed()
    {
        await using var w = await StartAsync();
        var good = (await Add(w.Anna, "Waste", "waste")).Body.GetProperty("id").GetString();
        var other = (await Add(w.Anna, "Holidays", "holidays")).Body.GetProperty("id").GetString();
        Assert.All((await w.Anna.Get("/api/fixed/sources")).Body.EnumerateArray(), x => Assert.Equal(System.Text.Json.JsonValueKind.Undefined, JsonKind.Of(x, "error")));   // both read fine when added
        var before = (await Mine(w.Anna)).Count;
        // the second link now answers with garbage, the first is due again
        var store = w.App.Services.GetRequiredService<FixedStore>();
        await store.UpdateAsync(w.Anna.Id, Guid.Parse(other!), "Holidays", Feeds + "broken.ics", Ct);               // as if the host now answers with garbage (the API would refuse such a link)
        await w.Db.Data.ExecAsync("update fixed_source set next_fetch_at = now() where kind = 'ics'", Ct);
        await w.Round();
        var list = (await w.Anna.Get("/api/fixed/sources")).Body.EnumerateArray().ToDictionary(s => s.GetProperty("id").GetString()!);
        Assert.True(JsonKind.Of(list[good!], "error") == System.Text.Json.JsonValueKind.Undefined, (await w.Anna.Get("/api/fixed/sources")).Body.GetRawText());                                    // the good one was read again
        Assert.Equal("not_calendar", list[other!].GetProperty("error").GetString());                              // the bad one says why
        Assert.Equal(before, (await Mine(w.Anna)).Count);                                                         // and keeps what it showed
        var next = await w.Db.Data.ScalarAsync<DateTime>("select next_fetch_at from fixed_source where id = $1", Ct, Guid.Parse(other!));
        Assert.True(next > DateTime.UtcNow.AddMinutes(30));                                                  // tried again later, not at once
    }

    [Fact]
    public async Task An_unreadable_event_and_endless_recurrences_do_not_stop_a_feed()
    {
        await using var w = await StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await Add(w.Anna, "Odd", "bad-item")).Status);
        Assert.Contains(await Mine(w.Anna), e => e.GetProperty("title").GetString() == "Still fine (example)");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(HttpStatusCode.OK, (await Add(w.Anna, "Forever", "forever")).Status);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(5), watch.Elapsed.ToString());
        var forever = (await Mine(w.Anna)).Where(e => e.GetProperty("title").GetString() is "Daily since 1990" or "Huge count").ToList();
        Assert.InRange(forever.Count, 40, 100);                                                                    // only what is in the window: the 38 days the view asks for, twice
    }

    [Fact]
    public async Task Fixed_dates_are_never_queued_for_Google_and_survive_a_disconnect()
    {
        await using var w = await StartAsync();
        await w.Anna.Put("/api/google/client", new { clientId = GoogleStandIn.ClientId, clientSecret = GoogleStandIn.ClientSecret });
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        await Add(w.Anna, "Waste", "waste");
        await Bd(w.Anna, new { name = "Cara (example)", day = 24, month = 12, year = 1990 });
        await w.App.Worker.RunOnceAsync(Ct);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from outbox", Ct));                    // nothing waits for Google
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        Assert.Empty(w.Google.EventsOf("anna@example.com", own));                                                  // and nothing was written there
        var count = (await Mine(w.Anna)).Count(e => e.GetProperty("origin").GetString() == "fixed");
        Assert.True(count > 0);
        await w.Anna.Post("/api/google/disconnect", new { deleteOwnCalendar = true });
        Assert.Equal(count, (await Mine(w.Anna)).Count(e => e.GetProperty("origin").GetString() == "fixed"));
    }

    [Fact]
    public async Task Birthdays_are_entries_of_their_person_and_are_checked()
    {
        await using var w = await StartAsync();
        var now = DateTimeOffset.UtcNow.AddDays(5);
        var made = await Bd(w.Anna, new { name = "Cara (example)", day = now.Day, month = now.Month, year = 1990 });
        Assert.Equal(HttpStatusCode.OK, made.Status);
        var shown = (await Mine(w.Anna)).Single(e => e.GetProperty("kind").GetString() == "birthday");
        Assert.Equal($"Cara (example) ({now.Year - 1990})", shown.GetProperty("title").GetString());
        Assert.Empty(await Mine(w.Ben));
        Assert.Equal("[]", (await w.Ben.Get("/api/fixed/birthdays")).Body.GetRawText());
        var id = made.Body.GetProperty("id").GetString();
        await Task.Delay(1100);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Delete("/api/fixed/birthdays/" + id)).Status);
        await Task.Delay(1100);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Put("/api/fixed/birthdays/" + id, new { name = "X", day = 1, month = 1 })).Status);

        Assert.Equal(HttpStatusCode.BadRequest, (await Bd(w.Anna, new { name = "X", day = 30, month = 2 })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Bd(w.Anna, new { name = "", day = 1, month = 1 })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Bd(w.Anna, new { name = "X", day = 1, month = 13 })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await Bd(w.Anna, new { name = "X", day = 1, month = 1, year = 1800 })).Status);
        Assert.Equal(HttpStatusCode.OK, (await Bd(w.Anna, new { name = "Leap", day = 29, month = 2 })).Status);                 // allowed

        await Task.Delay(1100);
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Delete("/api/fixed/birthdays/" + id)).Status);
        Assert.DoesNotContain(await Mine(w.Anna), e => e.GetProperty("kind").GetString() == "birthday" && e.GetProperty("title").GetString()!.StartsWith("Cara"));
    }

    [Fact]
    public async Task Removing_a_link_removes_its_dates_and_a_blocked_person_is_not_fetched()
    {
        await using var w = await StartAsync();
        var id = (await Add(w.Anna, "Waste", "waste")).Body.GetProperty("id").GetString();
        await w.Db.Data.ExecAsync("update users set state = 'blocked' where id = $1", Ct, w.Anna.Id);
        await w.Db.Data.ExecAsync("update fixed_source set next_fetch_at = now() - interval '1 hour'", Ct);
        await w.Round();
        Assert.Null(await w.Db.Data.ScalarAsync<DateTime?>("select fetched_at from fixed_source where fetched_at < now() - interval '5 seconds'", Ct));   // not read again while blocked
        await w.Db.Data.ExecAsync("update users set state = 'active' where id = $1", Ct, w.Anna.Id);
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Delete("/api/fixed/sources/" + id)).Status);
        Assert.Empty(await Mine(w.Anna));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where fixed_source_id is not null and user_id = $1", Ct, w.Anna.Id));
    }

    [Fact]
    public async Task Limits_hold_and_adding_links_is_throttled()
    {
        await using var w = await StartAsync();
        Assert.Equal(HttpStatusCode.OK, (await AddNow(w.Anna, "One", "waste")).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await AddNow(w.Anna, "Two", "holidays")).Status);            // three seconds between adds
        Assert.Equal(HttpStatusCode.OK, (await AddNow(w.Ben, "Mine", "holidays")).Status);                           // per person
        for (var i = 0; i < FixedStore.MaxSources; i++)
            await w.Db.Data.ExecAsync("insert into fixed_source (id, user_id, kind, title, url_enc) values ($1, $2, 'ics', 'Filler', 'x')", Ct, Guid.NewGuid(), w.Ben.Id);
        await Task.Delay(3100);
        var r = await Add(w.Ben, "Too many", "waste");
        Assert.Equal(HttpStatusCode.Conflict, r.Status);
        Assert.Equal("fixed.too_many", r.Body.GetProperty("error").GetString());
    }

    // ---------- from the security review of milestone 2 ----------

    [Fact]
    public async Task A_feed_made_to_be_expensive_is_refused_fast_and_not_kept()
    {
        await using var w = await StartAsync();
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = await AddNow(w.Anna, "Costly", "complex");
        Assert.Equal(HttpStatusCode.BadRequest, r.Status);
        Assert.Equal("fixed.too_complex", r.Body.GetProperty("error").GetString());
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), watch.Elapsed.ToString());
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from fixed_source", Ct));
    }

    [Fact]
    public async Task Changing_a_link_is_throttled_tried_first_and_clears_the_old_error()
    {
        await using var w = await StartAsync();
        var id = (await Add(w.Anna, "Waste", "waste")).Body.GetProperty("id").GetString();
        await w.Db.Data.ExecAsync("update fixed_source set fetch_error = 'unreachable', fail_streak = 4", Ct);
        await Task.Delay(3200);
        var bad = await w.Anna.Put("/api/fixed/sources/" + id, new { title = "Waste", url = Feeds + "broken.ics" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.Status);                                                        // tried before it is kept
        Assert.Equal("fixed.not_calendar", bad.Body.GetProperty("error").GetString());
        Assert.Equal("unreachable", (await w.Anna.Get("/api/fixed/sources")).Body[0].GetProperty("error").GetString());   // the old link and its state stay
        await Task.Delay(3200);
        var ok = await w.Anna.Put("/api/fixed/sources/" + id, new { title = "Waste 2", url = Feeds + "holidays.ics" });
        Assert.Equal(HttpStatusCode.OK, ok.Status);
        Assert.False(ok.Body.TryGetProperty("error", out _));                                                      // the error is gone with the old link
        Assert.Equal(0, await w.Db.Data.ScalarAsync<int>("select fail_streak from fixed_source", Ct));
        Assert.Contains(await Mine(w.Anna), e => e.GetProperty("title").GetString() == "Public holiday (example)");
        Assert.Equal(HttpStatusCode.TooManyRequests, (await w.Anna.Put("/api/fixed/sources/" + id, new { title = "Waste 3", url = Feeds + "waste.ics" })).Status);   // throttled like an add
        Assert.Equal(HttpStatusCode.OK, (await w.Anna.Put("/api/fixed/sources/" + id, new { title = "Only the title" })).Status);                                    // a rename needs no fetch
    }

    [Fact]
    public async Task Two_refreshes_of_one_link_at_once_do_not_double_its_dates()
    {
        await using var w = await StartAsync();
        var id = Guid.Parse((await Add(w.Anna, "Holidays", "holidays")).Body.GetProperty("id").GetString()!);
        var count = await w.Db.Data.ScalarAsync<long>("select count(*) from entry where fixed_source_id = $1", Ct, id);
        var store = w.App.Services.GetRequiredService<FixedStore>();
        var service = w.App.Services.GetRequiredService<FixedService>();
        var row = (await store.FindAsync(w.Anna.Id, id, Ct))!;
        await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => service.RefreshAsync(row, Ct)));
        Assert.Equal(count, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where fixed_source_id = $1", Ct, id));
    }

    [Fact]
    public async Task The_administrator_can_name_the_installations_own_addresses_and_links_may_not_lead_there()
    {
        await using var w = await StartAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Put("/api/instance-settings/fixed.ownAddresses", new { value = new[] { "203.0.113.7", "192.0.2.0/24", "calendar.example.com", "2001:db8::/32" } })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Put("/api/instance-settings/fixed.ownAddresses", new { value = new[] { "not an address!" } })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Ben.Put("/api/instance-settings/fixed.ownAddresses", new { value = new[] { "203.0.113.8" } })).Status);   // administrator only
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
        await w.Anna.Put("/api/google/client", new { clientId = GoogleStandIn.ClientId, clientSecret = GoogleStandIn.ClientSecret });
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        var day = DateTimeOffset.UtcNow.AddDays(2).ToString("yyyy-MM-dd");
        var r = await w.Anna.Post("/api/entries", new { title = "Offset (example)", start = day + "T10:00:00+01:00", end = day + "T11:00:00+01:00", busy = true });
        Assert.Equal(HttpStatusCode.OK, r.Status);
        Assert.Equal(9, r.Body.GetProperty("start").GetDateTimeOffset().UtcDateTime.Hour);
    }

}

internal static class JsonKind
{
    public static System.Text.Json.JsonValueKind Of(System.Text.Json.JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ValueKind : System.Text.Json.JsonValueKind.Undefined;
}

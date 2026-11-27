using System.Net;
using System.Text.Json;
using Base.Data;
using Calendar.Entries;
using Calendar.Google;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>Against a real PostgreSQL and the stand-in for Google: who sees what, where the tokens live, the one write path, the sync.</summary>
public class IntegrationTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public GoogleStandIn Google => App.Google;
        public Task Round() => App.Worker.RunOnceAsync(Ct);
        /// <summary>Makes every calendar of the person due now (the button is throttled, the tests are not) and runs a round.</summary>
        public async Task Sync(Person p) { await Db.Data.ExecAsync("update google_calendar set next_sync_at = now() where user_id = $1", Ct, p.Id); await Round(); }
    }

    /// <summary>Two people, the client entered by the administrator, both connected through the stand-in.</summary>
    private static async Task<World> StartAsync(bool connect = true)
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.AdminAsync(app, "anna");
        var ben = await TestPeople.MemberAsync(app, anna.Cookie.Split('=')[0], "ben");
        var set = await anna.Put("/api/google/client", new { clientId = GoogleStandIn.ClientId, clientSecret = GoogleStandIn.ClientSecret });
        Assert.Equal(HttpStatusCode.OK, set.Status);
        var w = new World(db, app, anna, ben);
        if (connect) foreach (var p in new[] { anna, ben }) Assert.Equal("ok", await p.ConnectAsync());
        return w;
    }

    private static async Task<string> OwnCalendarIdAsync(Person p) =>
        (await p.Get("/api/calendars")).Body.EnumerateArray().First(c => c.GetProperty("isOwn").GetBoolean()).GetProperty("id").GetString()!;

    private static object Entry(string title, DateTimeOffset start, int minutes = 60) => new { title, start = start.ToString("o"), end = start.AddMinutes(minutes).ToString("o"), busy = true };

    private static DateTimeOffset Tomorrow(int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(hour), TimeSpan.Zero);
    private static string Range => $"from={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(-1).ToString("o"))}&to={Uri.EscapeDataString(DateTimeOffset.UtcNow.AddDays(10).ToString("o"))}";

    // ---------- who sees what ----------

    [Fact]
    public async Task A_person_sees_and_changes_only_their_own_rows()
    {
        await using var w = await StartAsync();
        var made = await w.Anna.Post("/api/entries", Entry("Annas dentist (example)", Tomorrow(10)));
        Assert.Equal(HttpStatusCode.OK, made.Status);
        var id = made.Body.GetProperty("id").GetString()!;
        var annasCalendar = await OwnCalendarIdAsync(w.Anna);

        var list = await w.Ben.Get("/api/entries?" + Range + "&scope=family");
        Assert.DoesNotContain("Annas dentist", list.Body.GetRawText());                                  // not in his list, not as family while unshared
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Put("/api/entries/" + id, Entry("Hijack", Tomorrow(11)))).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Delete("/api/entries/" + id)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Put("/api/calendars/" + annasCalendar, new { chosen = false, aiVisibility = "all", sharedWithFamily = true })).Status);
        Assert.DoesNotContain(annasCalendar, (await w.Ben.Get("/api/calendars")).Body.GetRawText());
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Delete("/api/entries/" + id)).Status);        // and she can
    }

    [Fact]
    public async Task What_a_person_shares_reaches_the_other_as_busy_without_a_title_unless_everything_is_opened()
    {
        await using var w = await StartAsync();
        await w.Anna.Post("/api/entries", Entry("Private appointment (example)", Tomorrow(10)));
        var own = await OwnCalendarIdAsync(w.Anna);

        await w.Anna.Put("/api/calendars/" + own, new { sharedWithFamily = true, familyVisibility = "busy" });
        var busy = await w.Ben.Get("/api/entries?" + Range + "&scope=family");
        var family = busy.Body.GetProperty("family").EnumerateArray().ToList();
        Assert.Single(family);
        Assert.DoesNotContain("Private appointment", busy.Body.GetRawText());                            // the title never left the database
        Assert.False(family[0].TryGetProperty("title", out _));                                           // no title in the answer at all

        await w.Anna.Put("/api/calendars/" + own, new { familyVisibility = "all" });
        Assert.Contains("Private appointment", (await w.Ben.Get("/api/entries?" + Range + "&scope=family")).Body.GetRawText());

        await w.Anna.Put("/api/calendars/" + own, new { familyVisibility = "none" });
        Assert.Empty((await w.Ben.Get("/api/entries?" + Range + "&scope=family")).Body.GetProperty("family").EnumerateArray());
        await w.Anna.Put("/api/calendars/" + own, new { familyVisibility = "all", sharedWithFamily = false });
        Assert.Empty((await w.Ben.Get("/api/entries?" + Range + "&scope=family")).Body.GetProperty("family").EnumerateArray());
        Assert.Empty((await w.Ben.Get("/api/entries?" + Range)).Body.GetProperty("family").EnumerateArray());   // without scope=family nothing of hers is asked for
    }

    [Fact]
    public async Task The_client_is_for_the_administrator_and_the_secret_is_write_only()
    {
        await using var w = await StartAsync(connect: false);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Ben.Get("/api/google/client")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.Ben.Put("/api/google/client", new { clientId = "x-client", clientSecret = "x-secret" })).Status);
        var read = await w.Anna.Get("/api/google/client");
        Assert.DoesNotContain(GoogleStandIn.ClientSecret, read.Body.GetRawText());
        Assert.DoesNotContain("ecret", read.Body.GetRawText());
        var stored = await w.Db.Data.ScalarAsync<string>("select client_secret_enc from google_client", Ct);
        Assert.DoesNotContain(GoogleStandIn.ClientSecret, stored);
    }

    // ---------- tokens ----------

    [Fact]
    public async Task Tokens_are_encrypted_never_returned_and_gone_after_a_disconnect()
    {
        await using var w = await StartAsync();
        var refresh = w.Google.RefreshTokens("anna@example.com").Single();
        var access = w.Google.AccessTokens("anna@example.com").First();

        var row = (await w.Db.Data.QueryAsync("select refresh_token_enc, access_token_enc from google_connection where user_id = $1", r => (r.GetString(0), r.GetString(1)), Ct, w.Anna.Id)).Single();
        Assert.DoesNotContain(refresh, row.Item1);
        Assert.DoesNotContain(access, row.Item2);
        foreach (var url in new[] { "/api/google/status", "/api/calendars", "/api/settings/plan", "/api/entries?" + Range })
        {
            var body = (await w.Anna.Get(url)).Body.GetRawText();
            Assert.DoesNotContain(refresh, body);
            Assert.DoesNotContain(access, body);
            Assert.DoesNotContain("token", body, StringComparison.OrdinalIgnoreCase);
        }
        // another person's row cannot be read as one's own: the value is bound to its owner
        var box = w.App.Services.GetRequiredService<Base.Accounts.SecretBox>();
        Assert.Null(box.Decrypt(Convert.FromBase64String(row.Item1), w.Ben.Id));

        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Post("/api/google/disconnect", new { deleteOwnCalendar = false })).Status);
        var after = (await w.Db.Data.QueryAsync("select refresh_token_enc, access_token_enc, status from google_connection where user_id = $1", r => (r.TextOrNull(0), r.TextOrNull(1), r.GetString(2)), Ct, w.Anna.Id)).Single();
        Assert.Equal((null, null, "revoked"), after);
        Assert.Equal(0, w.Google.RefreshTokenCount("anna@example.com"));                                    // revoked at Google too
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from google_calendar where user_id = $1", Ct, w.Anna.Id));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and readonly", Ct, w.Anna.Id));
        Assert.Equal(1, w.Google.RefreshTokenCount("ben@example.com"));                                     // his connection is untouched
    }

    [Fact]
    public async Task Disconnect_can_delete_the_own_calendar_or_keep_it()
    {
        await using var w = await StartAsync();
        Assert.Single(w.Google.ByAppCalendars("anna@example.com"));
        await w.Anna.Post("/api/google/disconnect", new { deleteOwnCalendar = false });
        Assert.Single(w.Google.ByAppCalendars("anna@example.com"));                                         // kept at Google
        await w.Ben.Post("/api/google/disconnect", new { deleteOwnCalendar = true });
        Assert.Empty(w.Google.ByAppCalendars("ben@example.com"));                                           // deleted at Google
    }

    [Fact]
    public async Task A_grant_that_is_too_wide_or_too_small_is_refused_and_revoked()
    {
        await using var w = await StartAsync(connect: false);
        w.Google.ExtraScope = "https://www.googleapis.com/auth/calendar";
        Assert.Equal("google.scope_too_wide", await w.Anna.ConnectAsync());
        Assert.Equal(0, w.Google.RefreshTokenCount("anna@example.com"));
        Assert.Equal("new", (await w.Anna.Get("/api/google/status")).Body.GetProperty("status").GetString());

        w.Google.ExtraScope = null;
        Assert.Equal("google.scope_missing", await w.Anna.ConnectAsync([GoogleScopes.CalendarList, GoogleScopes.EventsRead]));       // the person unticked the permission to write
        Assert.Equal(0, w.Google.RefreshTokenCount("anna@example.com"));
    }

    private static async Task<(string State, string Back)> StartFlowAsync(Person p, string? email = null)
    {
        var started = await p.Post("/api/google/connect");
        var q = System.Web.HttpUtility.ParseQueryString(new Uri(TestApp.Origin + started.Body.GetProperty("url").GetString()!).Query);
        Assert.Equal("S256", q["code_challenge_method"]);                                                      // PKCE is sent
        return (q["state"]!, await p.ConsentAsync(q, null, email));
    }

    [Fact]
    public async Task The_return_from_Google_connects_nothing_and_the_flow_is_spent_by_the_first_look()
    {
        await using var w = await StartAsync(connect: false);
        // another browser (no flow cookie) opens the return: nothing is connected and the flow is spent, also for the right browser afterwards
        var (state, back) = await StartFlowAsync(w.Anna);
        Assert.Contains("flow_expired", (await w.Ben.ReturnAsync(back, null)).Headers.Location!.ToString());
        Assert.Contains("flow_expired", (await w.Anna.ReturnAsync(back, "calendar-flow=" + state)).Headers.Location!.ToString());
        Assert.Equal("flow_expired", (await w.Anna.Post("/api/google/finish", new { state })).Body.GetProperty("error").GetString()!.Split('.')[1]);
        Assert.Equal(0, w.Google.RefreshTokenCount("anna@example.com"));

        // the right browser, but the finishing POST comes from somebody else's session: refused and spent
        (state, back) = await StartFlowAsync(w.Anna);
        Assert.Contains("google=pending", (await w.Anna.ReturnAsync(back, "calendar-flow=" + state)).Headers.Location!.ToString());
        Assert.Equal(0, w.Google.RefreshTokenCount("anna@example.com"));                                       // the return alone connected nothing
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Ben.Post("/api/google/finish", new { state })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/google/finish", new { state })).Status);   // spent

        // another session of the same person is not the session that started it
        (state, back) = await StartFlowAsync(w.Anna);
        await w.Anna.ReturnAsync(back, "calendar-flow=" + state);
        var other = new Person(w.App, "anna", w.Anna.Id, w.Anna.Cookie.Split('=')[0] + "=" + await w.App.Services.GetRequiredService<Base.Accounts.SessionStore>().CreateAsync(w.Anna.Id, "127.0.0.1", "other"));
        Assert.Equal(HttpStatusCode.BadRequest, (await other.Post("/api/google/finish", new { state })).Status);
        Assert.Equal(0, w.Google.RefreshTokenCount("anna@example.com"));

        // a refusal at Google (an error in the return) also spends the flow and redirects into the app
        (state, back) = await StartFlowAsync(w.Anna);
        var denied = await w.Anna.ReturnAsync("/google/callback?error=access_denied&state=" + state, "calendar-flow=" + state);
        Assert.Contains("google=denied", denied.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Post("/api/google/finish", new { state })).Status);

        // and the real thing works
        Assert.Equal("ok", await w.Anna.ConnectAsync());
    }

    // ---------- the one write path ----------

    [Fact]
    public async Task Nothing_but_the_own_calendar_is_ever_written()
    {
        await using var w = await StartAsync();
        var readCal = (await w.Anna.Get("/api/calendars")).Body.EnumerateArray().First(c => c.GetProperty("summary").GetString() == "Family dates");
        await w.Anna.Put("/api/calendars/" + readCal.GetProperty("id").GetString(), new { chosen = true });
        await w.Round();                                                                                      // read it
        var read = (await w.Anna.Get("/api/entries?" + Range)).Body.GetProperty("mine").EnumerateArray().First(e => e.GetProperty("readonly").GetBoolean());
        Assert.Equal(HttpStatusCode.Conflict, (await w.Anna.Put("/api/entries/" + read.GetProperty("id").GetString(), Entry("Changed", Tomorrow(9)))).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await w.Anna.Delete("/api/entries/" + read.GetProperty("id").GetString())).Status);

        // even a queue row made behind the API's back for an entry of a read calendar is refused and never sent
        var entryId = Guid.Parse(read.GetProperty("id").GetString()!);
        await w.Db.Data.ExecAsync("insert into outbox (entry_id, user_id, op) values ($1, $2, 'update')", Ct, entryId, w.Anna.Id);
        var before = w.Google.Requests.Count;
        var (result, code) = await w.App.Services.GetRequiredService<GoogleWriter>().SendAsync(new OutboxRow(entryId, w.Anna.Id, "update", 0), Ct);
        Assert.Equal((WriteResult.Refused, "not_own_calendar"), (result, code));
        Assert.Equal(before, w.Google.Requests.Count);

        await w.Anna.Post("/api/entries", Entry("Mine (example)", Tomorrow(10)));
        await w.Round();
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        var writes = w.Google.Requests.Where(r => !r.StartsWith("GET")).ToList();
        Assert.NotEmpty(writes);
        Assert.All(writes, r => Assert.True(r.Contains(Uri.EscapeDataString(own)) || r.Contains(own) || r == "POST /calendar/v3/calendars", r));      // creating the calendar, then events in it only
        Assert.DoesNotContain(w.Google.Requests, r => r.StartsWith("PUT") && r.Contains("family-dates"));
    }

    [Fact]
    public void The_sources_have_one_write_path()
    {
        var src = Path.Combine(Root(), "src", "Calendar");
        var files = Directory.GetFiles(src, "*.cs", SearchOption.AllDirectories).Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar)).ToArray();
        foreach (var f in files.Where(f => !f.EndsWith("GoogleClient.cs") && !f.EndsWith("GoogleStandIn.cs") && !f.EndsWith("AiGateway.cs")))       // AiGateway.cs: the one POST to the hub's AI gateway, never to Google
        {
            var text = File.ReadAllText(f);
            Assert.DoesNotContain("HttpMethod.Post", text);      // only GoogleClient sends anything but a read
            Assert.DoesNotContain("HttpMethod.Put", text);
            Assert.DoesNotContain("HttpMethod.Delete", text);
            Assert.DoesNotContain("HttpMethod.Patch", text);
        }
        foreach (var f in files.Where(f => !f.EndsWith("GoogleWriter.cs") && !f.EndsWith("GoogleClient.cs")))
        {
            var text = File.ReadAllText(f);
            Assert.DoesNotContain(".InsertEvent(", text);        // event writes are made by GoogleWriter only, which takes the calendar from the person's own-calendar row
            Assert.DoesNotContain(".UpdateEvent(", text);
            Assert.DoesNotContain(".DeleteEvent(", text);
        }
        foreach (var f in files.Where(f => !f.EndsWith("GoogleService.cs") && !f.EndsWith("GoogleClient.cs")))
        {
            var text = File.ReadAllText(f);
            Assert.DoesNotContain(".InsertCalendar(", text);     // the own calendar is made and deleted by the connection service only
            Assert.DoesNotContain(".DeleteCalendar(", text);
        }
        Assert.Contains("OwnCalendarAsync", File.ReadAllText(Path.Combine(src, "Google", "GoogleWriter.cs")));
        Assert.DoesNotContain("calendarId", File.ReadAllText(Path.Combine(src, "Google", "GoogleWriter.cs")).Split("SendAsync(OutboxRow")[1].Split('\n')[0]);   // no parameter names a calendar
    }

    [Fact]
    public async Task The_stand_in_answers_only_to_a_local_connection_and_the_production_compose_file_does_not_switch_it_on()
    {
        Assert.DoesNotContain("CALENDAR_GOOGLE_STANDIN", File.ReadAllText(Path.Combine(Root(), "docker-compose.yml")));
        Assert.DoesNotContain("CALENDAR_GOOGLE_STANDIN", File.ReadAllText(Path.Combine(Root(), "deploy", "stack", "docker-compose.yml")));      // nor the production stack
        await using var w = await StartAsync(connect: false);
        foreach (var (remote, expected) in new[] { ("127.0.0.1", HttpStatusCode.OK), ("172.23.0.1", HttpStatusCode.OK), ("203.0.113.9", HttpStatusCode.NotFound) })
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/standin/google/"); req.Headers.Add("X-Test-Remote", remote); req.Headers.Host = "localhost";   // a local Host header proves nothing
            Assert.Equal(expected, (await w.Anna.Http.SendAsync(req)).StatusCode);
        }
        // no open redirect: the consent only returns to the app's own address
        var bad = await w.Anna.Http.PostAsync("/standin/google/auth/approve", new FormUrlEncodedContent([new("client_id", GoogleStandIn.ClientId), new("redirect_uri", "https://evil.example.com/google/callback"), new("state", "x"), new("email", "anna@example.com")]));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        // and a real client is refused while the stand-in is on
        Assert.Equal(HttpStatusCode.Conflict, (await w.Anna.Put("/api/google/client", new { clientId = "real-looking.apps.example.com", clientSecret = "not-a-secret" })).Status);
    }

    private static string Root()
    {
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent)
            if (File.Exists(Path.Combine(d.FullName, "Calendar.slnx"))) return d.FullName;
        throw new InvalidOperationException("Calendar.slnx not found");
    }

    // ---------- the sync ----------

    [Fact]
    public async Task The_own_calendar_is_made_once_and_found_again_after_a_reconnect()
    {
        await using var w = await StartAsync();
        var first = w.Google.OwnCalendarId("anna@example.com");
        Assert.NotNull(first);
        await w.Anna.Post("/api/google/disconnect", new { deleteOwnCalendar = false });
        Assert.Equal("ok", await w.Anna.ConnectAsync());                                                      // the id was remembered at the disconnect
        Assert.Equal(first, w.Google.OwnCalendarId("anna@example.com"));
        Assert.Single(w.Google.ByAppCalendars("anna@example.com"));
    }

    [Fact]
    public async Task What_is_entered_here_reaches_Google_and_an_edit_there_comes_back_pinned()
    {
        await using var w = await StartAsync();
        var made = await w.Anna.Post("/api/entries", Entry("Walk (example)", Tomorrow(12)));
        var id = made.Body.GetProperty("id").GetString()!;
        Assert.True(made.Body.GetProperty("pending").GetBoolean());
        await w.Round();
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        Assert.Contains(w.Google.EventsOf("anna@example.com", own), e => e.Title == "Walk (example)");
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from outbox", Ct));

        // the person moves it in Google's app
        var gid = w.Google.EventsOf("anna@example.com", own).Single(e => e.Title == "Walk (example)").Id;
        w.Google.EditEvent("anna@example.com", own, gid, title: "Walk with Ben (example)", start: Tomorrow(15), end: Tomorrow(16));
        await w.Sync(w.Anna);
        var row = (await w.Anna.Get("/api/entries?" + Range)).Body.GetProperty("mine").EnumerateArray().Single(e => e.GetProperty("id").GetString() == id);
        Assert.Equal("Walk with Ben (example)", row.GetProperty("title").GetString());
        Assert.Equal(Tomorrow(15), row.GetProperty("start").GetDateTimeOffset());
        Assert.True(row.GetProperty("pinned").GetBoolean());
        Assert.Empty((await w.Anna.Get("/api/notices")).Body.EnumerateArray());                              // nothing of the person's was lost

        // an event made on the phone arrives as the person's own, and a delete there removes it here
        var phone = w.Google.AddEvent("anna@example.com", own, "Made on the phone (example)", Tomorrow(18), Tomorrow(19));
        await w.Sync(w.Anna);
        Assert.Contains("Made on the phone", (await w.Anna.Get("/api/entries?" + Range)).Body.GetRawText());
        w.Google.DeleteEventAtGoogle("anna@example.com", own, phone);
        await w.Sync(w.Anna);
        Assert.DoesNotContain("Made on the phone", (await w.Anna.Get("/api/entries?" + Range)).Body.GetRawText());
    }

    [Fact]
    public async Task When_both_sides_changed_Google_wins_and_the_person_is_told_once()
    {
        await using var w = await StartAsync();
        var id = (await w.Anna.Post("/api/entries", Entry("Report (example)", Tomorrow(9)))).Body.GetProperty("id").GetString()!;
        await w.Round();
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        var gid = w.Google.EventsOf("anna@example.com", own).Single().Id;

        w.Google.SetDown(true);                                                                               // the person edits here while Google is away...
        await w.Anna.Put("/api/entries/" + id, Entry("Report v2 (mine)", Tomorrow(10)));
        await w.Round();
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from outbox", Ct));              // ...it waits, nothing is lost
        w.Google.SetDown(false);
        w.Google.EditEvent("anna@example.com", own, gid, title: "Report (moved by the phone)", start: Tomorrow(14), end: Tomorrow(15));
        await w.Db.Data.ExecAsync("update outbox set next_try_at = now()", Ct);
        await w.Round(); await w.Sync(w.Anna); await w.Round();

        var row = (await w.Anna.Get("/api/entries?" + Range)).Body.GetProperty("mine").EnumerateArray().Single(e => e.GetProperty("id").GetString() == id);
        Assert.Equal("Report (moved by the phone)", row.GetProperty("title").GetString());                  // Google's version won
        Assert.False(row.GetProperty("pending").GetBoolean());
        var notices = (await w.Anna.Get("/api/notices")).Body.EnumerateArray().ToList();
        Assert.Single(notices);
        Assert.Equal("google_won", notices[0].GetProperty("kind").GetString());
        Assert.Equal("Report v2 (mine)", notices[0].GetProperty("lost").GetProperty("title").GetString());   // the lost values are kept
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Post("/api/notices/" + notices[0].GetProperty("id").GetString() + "/seen")).Status);
        Assert.Empty((await w.Anna.Get("/api/notices")).Body.EnumerateArray());                              // shown once
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Post("/api/notices/" + notices[0].GetProperty("id").GetString() + "/seen")).Status);
    }

    [Fact]
    public async Task Writes_wait_through_an_outage_and_a_quota_answer_and_then_go_through()
    {
        await using var w = await StartAsync();
        w.Google.SetDown(true);
        await w.Anna.Post("/api/entries", Entry("During the outage (example)", Tomorrow(9)));
        await w.Round();
        Assert.Equal(1, (await w.Anna.Get("/api/google/status")).Body.GetProperty("waiting").GetInt32());
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where deleted_at is null and user_id = $1 and origin = 'hand'", Ct, w.Anna.Id));   // still shown here

        w.Google.SetDown(false);
        w.Google.FailNext(429, "rateLimitExceeded");
        await w.Db.Data.ExecAsync("update outbox set next_try_at = now()", Ct);
        await w.Round();
        Assert.Equal(1, (await w.Anna.Get("/api/google/status")).Body.GetProperty("waiting").GetInt32());     // told to slow down: still waiting
        await w.Db.Data.ExecAsync("update outbox set next_try_at = now()", Ct);
        await w.Round();
        Assert.Equal(0, (await w.Anna.Get("/api/google/status")).Body.GetProperty("waiting").GetInt32());
        Assert.Contains(w.Google.EventsOf("anna@example.com", w.Google.OwnCalendarId("anna@example.com")!), e => e.Title.StartsWith("During the outage"));
    }

    [Fact]
    public async Task A_sync_token_that_Google_forgets_leads_to_a_full_read_that_removes_what_is_gone()
    {
        await using var w = await StartAsync();
        var cal = (await w.Anna.Get("/api/calendars")).Body.EnumerateArray().First(c => c.GetProperty("summary").GetString() == "Anna's work").GetProperty("id").GetString();
        await w.Anna.Put("/api/calendars/" + cal, new { chosen = true });
        await w.Round();
        Assert.Contains("Team meeting", (await w.Anna.Get("/api/entries?" + Range)).Body.GetRawText());
        var gid = w.Google.EventsOf("anna@example.com", "work-anna@example.com").Single().Id;
        w.Google.ExpireSyncTokens();
        w.Google.DeleteEventAtGoogle("anna@example.com", "work-anna@example.com", gid);                       // gone while Google forgot the token
        w.Google.AddEvent("anna@example.com", "work-anna@example.com", "New one (example)", Tomorrow(13), Tomorrow(14));
        await w.Sync(w.Anna);
        var body = (await w.Anna.Get("/api/entries?" + Range)).Body.GetRawText();
        Assert.DoesNotContain("Team meeting", body);
        Assert.Contains("New one", body);
    }

    [Fact]
    public async Task Un_ticking_a_calendar_deletes_what_was_read_from_it()
    {
        await using var w = await StartAsync();
        var cal = (await w.Anna.Get("/api/calendars")).Body.EnumerateArray().First(c => c.GetProperty("summary").GetString() == "Anna's work").GetProperty("id").GetString();
        await w.Anna.Put("/api/calendars/" + cal, new { chosen = true, aiVisibility = "all" });
        await w.Round();
        Assert.Contains("Team meeting", (await w.Anna.Get("/api/entries?" + Range)).Body.GetRawText());
        var off = await w.Anna.Put("/api/calendars/" + cal, new { chosen = false });
        Assert.Equal("none", off.Body.GetProperty("aiVisibility").GetString());                                // the AI loses it too
        Assert.DoesNotContain("Team meeting", (await w.Anna.Get("/api/entries?" + Range)).Body.GetRawText());
    }

    [Fact]
    public async Task A_lost_refresh_token_stops_the_connection_and_asks_to_connect_again()
    {
        await using var w = await StartAsync();
        w.Google.RevokeAll("anna@example.com");                                                                // revoked in the Google account
        await w.Db.Data.ExecAsync("update google_connection set access_expires_at = now() - interval '1 hour'", Ct);
        await w.Anna.Post("/api/entries", Entry("Waits (example)", Tomorrow(9)));
        await w.Round();
        var status = (await w.Anna.Get("/api/google/status")).Body;
        Assert.Equal("needs_reconnect", status.GetProperty("status").GetString());
        Assert.Equal("invalid_grant", status.GetProperty("reason").GetString());
        Assert.Equal("connected", (await w.Ben.Get("/api/google/status")).Body.GetProperty("status").GetString());   // the other person is unaffected
    }

    [Fact]
    public async Task The_planning_settings_are_checked()
    {
        await using var w = await StartAsync(connect: false);
        Assert.Equal(HttpStatusCode.OK, (await w.Anna.Put("/api/settings/plan", new { zone = "Europe/Berlin", dayStart = "06:30", dayEnd = "22:00" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Put("/api/settings/plan", new { zone = "Mars/Olympus", dayStart = "06:30", dayEnd = "22:00" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await w.Anna.Put("/api/settings/plan", new { zone = "Europe/Berlin", dayStart = "22:00", dayEnd = "06:30" })).Status);
        Assert.Equal("07:00", (await w.Ben.Get("/api/settings/plan")).Body.GetProperty("dayStart").GetString());   // his are his own
    }

    // ---------- from the security review ----------

    [Fact]
    public async Task One_Google_account_belongs_to_one_person_and_another_account_replaces_the_first()
    {
        await using var w = await StartAsync();
        // Ben tries to attach Anna's Google account: refused, and the token Google issued is revoked again
        var firstRefresh = w.Google.RefreshTokens("anna@example.com").Single();
        var before = w.Google.RefreshTokens("anna@example.com").Length;
        Assert.Equal("google.account_in_use", await w.Ben.ConnectAsync(email: "anna@example.com"));
        Assert.True(w.Google.RefreshTokens("anna@example.com").Length >= before);                               // not revoked: that would end the grant of the person who holds the account (Google revokes by grant)

        // Anna connects another account: the first one is disconnected and forgotten, nothing of it is mixed in
        var oldOwn = w.Google.OwnCalendarId("anna@example.com");
        Assert.Equal("ok", await w.Anna.ConnectAsync(email: "cara@example.com"));
        Assert.DoesNotContain(firstRefresh, w.Google.RefreshTokens("anna@example.com"));                       // the old access was revoked
        var cals = (await w.Anna.Get("/api/calendars")).Body.EnumerateArray().ToList();
        Assert.Single(cals, c => c.GetProperty("isOwn").GetBoolean());
        Assert.NotEqual(oldOwn, w.Google.OwnCalendarId("cara@example.com"));                                    // a fresh own calendar in the new account, not the old one adopted
        Assert.Equal("cara@example.com", await w.Db.Data.ScalarAsync<string>("select account_label from google_connection where user_id = $1", Ct, w.Anna.Id));
    }

    [Fact]
    public async Task A_calendar_with_our_marker_that_somebody_else_shared_is_never_adopted()
    {
        await using var w = await StartAsync(connect: false);
        // a calendar shared with "manage sharing" lists as owner and may carry a description that looks like ours
        w.Google.AddSharedOwnerCalendar("anna@example.com", "foreign@group.calendar.example.com", "Plan", GoogleService.Marker(w.Anna.Id));
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        var own = (await w.Anna.Get("/api/calendars")).Body.EnumerateArray().Single(c => c.GetProperty("isOwn").GetBoolean());
        Assert.NotEqual("foreign@group.calendar.example.com", await w.Db.Data.ScalarAsync<string>("select google_id from google_calendar where user_id = $1 and is_own", Ct, w.Anna.Id));
        Assert.Single(w.Google.ByAppCalendars("anna@example.com"));                                            // a new one was made
        Assert.True(own.GetProperty("isOwn").GetBoolean());
        await w.Anna.Post("/api/entries", Entry("Private (example)", Tomorrow(10)));
        await w.Round();
        Assert.DoesNotContain(w.Google.Requests, r => r.Contains("foreign@group"));                           // nothing was ever written there
    }

    [Fact]
    public async Task Events_of_a_calendar_Google_no_longer_lists_are_deleted_here()
    {
        await using var w = await StartAsync();
        var cal = (await w.Anna.Get("/api/calendars")).Body.EnumerateArray().First(c => c.GetProperty("summary").GetString() == "Anna's work").GetProperty("id").GetString();
        await w.Anna.Put("/api/calendars/" + cal, new { chosen = true });
        await w.Round();
        Assert.Contains("Team meeting", (await w.Anna.Get("/api/entries?" + Range)).Body.GetRawText());
        w.Google.RemoveCalendarFromList("anna@example.com", "work-anna@example.com");
        await w.Anna.Post("/api/calendars/refresh");
        Assert.DoesNotContain("Team meeting", (await w.Anna.Get("/api/entries?" + Range)).Body.GetRawText());
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry e join google_calendar g on g.id = e.calendar_id where g.hidden_at is not null", Ct));
    }

    [Fact]
    public async Task A_blocked_person_is_not_read_or_written_and_a_deleted_one_is_revoked_at_Google()
    {
        await using var w = await StartAsync();
        await w.Anna.Post("/api/entries", Entry("Waits (example)", Tomorrow(9)));
        await w.Db.Data.ExecAsync("update users set state = 'blocked' where id = $1", Ct, w.Anna.Id);
        await w.Round();
        Assert.DoesNotContain(w.Google.EventsOf("anna@example.com", w.Google.OwnCalendarId("anna@example.com")!), e => e.Title.StartsWith("Waits"));   // blocked: nothing is written for her
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from outbox where user_id = $1", Ct, w.Anna.Id));
        await w.Db.Data.ExecAsync("update users set state = 'active' where id = $1", Ct, w.Anna.Id);

        Assert.Equal(1, w.Google.RefreshTokenCount("ben@example.com"));
        await w.Db.Data.ExecAsync("delete from users where id = $1", Ct, w.Ben.Id);                           // what deleting a person does (cascade)
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from google_revoke_queue", Ct));   // the trigger kept the token
        await w.Round();
        Assert.Equal(0, w.Google.RefreshTokenCount("ben@example.com"));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from google_revoke_queue", Ct));
    }

    [Fact]
    public async Task A_refresh_that_finishes_after_a_disconnect_cannot_write_a_token_back()
    {
        await using var w = await StartAsync();
        var store = w.App.Services.GetRequiredService<GoogleStore>();
        await w.Anna.Post("/api/google/disconnect", new { deleteOwnCalendar = false });
        await store.SaveAccessTokenAsync(w.Anna.Id, "late-token", DateTimeOffset.UtcNow.AddHours(1), Ct);      // the in-flight refresh arrives late
        Assert.Null(await w.Db.Data.ScalarAsync<string>("select access_token_enc from google_connection where user_id = $1", Ct, w.Anna.Id));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from sync_notice where user_id = $1", Ct, w.Anna.Id));
        Assert.Null(await w.Db.Data.ScalarAsync<string>("select account_label from google_connection where user_id = $1", Ct, w.Anna.Id));   // not kept after a disconnect
    }

    [Fact]
    public async Task One_bad_item_does_not_stop_a_calendar_or_the_others()
    {
        await using var w = await StartAsync();
        foreach (var name in new[] { "Anna's work", "Family dates" })
            await w.Anna.Put("/api/calendars/" + (await w.Anna.Get("/api/calendars")).Body.EnumerateArray().First(c => c.GetProperty("summary").GetString() == name).GetProperty("id").GetString(), new { chosen = true });
        // an event whose date overflows, one with a hostile title, one that is fine
        w.Google.AddRawEvent("anna@example.com", "work-anna@example.com", System.Text.Json.Nodes.JsonNode.Parse("""{"summary":"Broken","start":{"dateTime":"0001-01-01T00:00:00+14:00"},"end":{"dateTime":"0001-01-01T01:00:00+14:00"}}""")!.AsObject());
        w.Google.AddEvent("anna@example.com", "work-anna@example.com", "Bad\u0000title " + new string('y', 2000), Tomorrow(8), Tomorrow(9));
        w.Google.AddEvent("anna@example.com", "work-anna@example.com", "Fine (example)", Tomorrow(10), Tomorrow(11));
        await w.Round();
        var body = (await w.Anna.Get("/api/entries?" + Range)).Body.GetRawText();
        Assert.Contains("Fine (example)", body);
        Assert.Contains("Team meeting", body);                                                                 // the other calendar was read too
        Assert.DoesNotContain("\\u0000", body);
        Assert.All((await w.Anna.Get("/api/entries?" + Range)).Body.GetProperty("mine").EnumerateArray(), e => Assert.True(e.GetProperty("title").GetString()!.Length <= 500));
        Assert.Equal("idle", await w.Db.Data.ScalarAsync<string>("select sync_state from google_calendar where google_id = 'work-anna@example.com' and user_id = $1", Ct, w.Anna.Id));
    }

    [Fact]
    public async Task A_token_that_cannot_be_read_is_a_lost_token()
    {
        await using var w = await StartAsync();
        await w.Db.Data.ExecAsync("update google_connection set refresh_token_enc = 'AAAA', access_expires_at = now() - interval '1 hour' where user_id = $1", Ct, w.Anna.Id);   // stored under another key
        await w.Round();
        var status = (await w.Anna.Get("/api/google/status")).Body;
        Assert.Equal("needs_reconnect", status.GetProperty("status").GetString());
        Assert.Equal("token_unreadable", status.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Calls_that_make_the_server_talk_to_Google_are_throttled_and_answers_hold_no_internal_ids()
    {
        await using var w = await StartAsync();
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Post("/api/sync")).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await w.Anna.Post("/api/sync")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await w.Ben.Post("/api/sync")).Status);                      // per person
        Assert.Equal(HttpStatusCode.NoContent, (await w.Anna.Post("/api/calendars/refresh")).Status);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await w.Anna.Post("/api/calendars/refresh")).Status);

        var cal = (await w.Anna.Get("/api/calendars")).Body.EnumerateArray().First(c => !c.GetProperty("isOwn").GetBoolean()).GetProperty("id").GetString();
        var put = (await w.Anna.Put("/api/calendars/" + cal, new { chosen = true })).Body.GetRawText();
        var made = (await w.Anna.Post("/api/entries", Entry("Check (example)", Tomorrow(9)))).Body.GetRawText();
        foreach (var raw in new[] { put, made })
            foreach (var forbidden in new[] { "googleId", "syncToken", "userId", "googleEventId", "googleEtag", "refresh", "token" })
                Assert.DoesNotContain(forbidden, raw, StringComparison.OrdinalIgnoreCase);
    }
}

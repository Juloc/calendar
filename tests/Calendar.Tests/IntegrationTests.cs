using System.Net;
using System.Text.Json;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// Against a real PostgreSQL and the stand-ins: the base's stand-in is the Google sign-in (consent, token, revoke), the app's stand-in is the Calendar API. Where the tokens live (the base's outside account), the one write path, the sync.
/// The people act through the services, as a page does (there are no /api endpoints in 1.0). What the base's part does on its own (the flow, the PKCE, the sealing, the rotation) is the base's tests.
/// </summary>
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
        public T Svc<T>() where T : class, IService => App.Svc<T>();

        public Task<Result<EntryDto>> Add(Person p, string title, DateTimeOffset start, int minutes = 60) => p.Run(Svc<AddEntry>(), new AddEntryInput(title, start.ToString("o"), start.AddMinutes(minutes).ToString("o"), null, true));
        public Task<Result<EntryDto>> Move(Person p, Guid id, string title, DateTimeOffset start) => p.Run(Svc<MoveEntry>(), new MoveEntryInput(id, title, start.ToString("o"), start.AddMinutes(60).ToString("o")));
        public async Task<EntryDto> Make(Person p, string title, DateTimeOffset start) { var r = await Add(p, title, start); Assert.True(r.Ok, r.Error?.Code); return r.Value; }
        public async Task<IReadOnlyList<EntryDto>> Mine(Person p) => (await p.Run(Svc<ReadEntries>(), new EntryRange(RangeFrom, RangeTo))).Value.Mine;
        public async Task<string> Text(Person p) => JsonSerializer.Serialize(await Mine(p));
        public async Task<IReadOnlyList<CalendarDto>> Cals(Person p) => (await p.Run(Svc<ReadCalendars>(), new None())).Value;
        public async Task<Guid> CalId(Person p, string summary) => (await Cals(p)).First(c => c.Summary == summary).Id;
        public Task<Result<CalendarDto>> Choose(Person p, Guid id, bool chosen, string? ai = null) => p.Run(Svc<UpdateCalendar>(), new CalendarChoiceInput(id, chosen, ai, null, null));
        public Task<string?> State(Person p) => Db.Data.ScalarAsync<string?>("select state from outside_accounts where user_id = $1 and provider = 'google'", Ct, p.Id);
        public Task<long> Count(string sql, params object?[] args) => Db.Data.ScalarAsync<long>(sql, Ct, args);
        public Task RefreshCalendars(Person p) => App.Services.GetRequiredService<GoogleService>().RefreshCalendarsAsync(p.Id, "UTC", Ct);
    }

    /// <summary>Two people, the client entered (the base keeps it; the stand-in takes only its own), both connected through the base's stand-in.</summary>
    private static async Task<World> StartAsync(bool connect = true)
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        await app.Services.GetRequiredService<Base.Accounts.OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        var w = new World(db, app, anna, ben);
        if (connect) foreach (var p in new[] { anna, ben }) Assert.Equal("ok", await p.ConnectAsync());
        return w;
    }

    private static DateTimeOffset Tomorrow(int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(hour), TimeSpan.Zero);
    private static string RangeFrom => DateTimeOffset.UtcNow.AddDays(-1).ToString("o");
    private static string RangeTo => DateTimeOffset.UtcNow.AddDays(10).ToString("o");

    // ---------- who sees what ----------

    // The entry halves of "who sees what" are in EntryTests, the choices about the calendars are in SettingsTests; the client (who may enter it, that the secret is write-only) is the base's (OutsideDoorTests).

    // ---------- tokens ----------

    [Fact]
    public async Task Tokens_are_sealed_by_the_base_never_returned_and_gone_after_a_disconnect()
    {
        await using var w = await StartAsync();
        var refresh = w.Google.RefreshTokens("anna@example.com").Single();
        var access = w.Google.AccessTokens("anna@example.com").First();

        var row = (await w.Db.Data.QueryAsync("select refresh_sealed, access_sealed from outside_accounts where user_id = $1 and provider = 'google'", r => (r.GetString(0), r.GetString(1)), Ct, w.Anna.Id)).Single();
        Assert.DoesNotContain(refresh, row.Item1);
        Assert.DoesNotContain(access, row.Item2);
        foreach (var body in new[] { await w.Text(w.Anna), JsonSerializer.Serialize(await w.Cals(w.Anna)), JsonSerializer.Serialize((await w.Anna.Run(w.Svc<ReadPlanSettings>(), new None())).Value) })
        {
            Assert.DoesNotContain(refresh, body);
            Assert.DoesNotContain(access, body);
            Assert.DoesNotContain("token", body, StringComparison.OrdinalIgnoreCase);
        }

        Assert.True((await w.Anna.DisconnectAsync()).Ok);
        Assert.Equal(0, await w.Count("select count(*) from outside_accounts where user_id = $1", w.Anna.Id));                       // the base took the row
        Assert.Equal(0, w.Google.RefreshTokenCount("anna@example.com"));                                    // revoked at Google too
        Assert.Equal(0, await w.Count("select count(*) from google_calendar where user_id = $1", w.Anna.Id));
        Assert.Equal(0, await w.Count("select count(*) from entry where user_id = $1 and readonly", w.Anna.Id));
        Assert.Equal(1, w.Google.RefreshTokenCount("ben@example.com"));                                     // his connection is untouched
        Assert.Equal("connected", await w.State(w.Ben));
    }

    [Fact]
    public async Task A_consent_through_the_base_stand_in_without_a_chosen_account_connects_as_the_first_made_up_account()
    {
        await using var w = await StartAsync(connect: false);
        Assert.Equal("ok", await w.Anna.ConnectAsync("account-1"));                                          // what a developer's browser gets: the base's stand-in signs in "account-1"
        Assert.Equal("connected", await w.State(w.Anna));
        Assert.Equal("anna@example.com", await w.Db.Data.ScalarAsync<string>("select account_label from outside_accounts where user_id = $1", Ct, w.Anna.Id));
    }

    [Fact]
    public async Task Sync_now_and_refresh_calendars_work_for_the_connected_person_and_are_throttled()
    {
        await using var w = await StartAsync();
        Assert.True((await w.Anna.Run(w.Svc<SyncGoogleNow>(), new None())).Ok);
        Assert.Equal(ErrorKind.TooMany, (await w.Anna.Run(w.Svc<SyncGoogleNow>(), new None())).Error!.Kind);          // a second press within ten seconds
        Assert.True((await w.Anna.Run(w.Svc<RefreshGoogleCalendars>(), new None())).Ok);
        Assert.Equal(ErrorKind.TooMany, (await w.Anna.Run(w.Svc<RefreshGoogleCalendars>(), new None())).Error!.Kind);
        await w.Anna.DisconnectAsync();
        Assert.Equal("google.not_connected", (await w.Anna.Run(w.Svc<SyncGoogleNow>(), new None())).Error!.Code);
    }

    [Fact]
    public async Task Disconnect_can_delete_the_own_calendar_or_keep_it()
    {
        await using var w = await StartAsync();
        Assert.Single(w.Google.ByAppCalendars("anna@example.com"));
        await w.Anna.DisconnectAsync(deleteOwnCalendar: false);
        Assert.Single(w.Google.ByAppCalendars("anna@example.com"));                                         // kept at Google
        await w.Ben.DisconnectAsync(deleteOwnCalendar: true);
        Assert.Empty(w.Google.ByAppCalendars("ben@example.com"));                                           // deleted at Google
    }

    [Fact]
    public async Task A_grant_that_is_too_wide_or_too_small_is_refused_and_revoked()
    {
        await using var w = await StartAsync(connect: false);
        lock (w.Anna.Stand.Gate) w.Anna.Stand.GrantedScope = string.Join(' ', GoogleScopes.Wanted) + " https://www.googleapis.com/auth/calendar";
        var wide = await w.Anna.ConnectAsync();
        Assert.NotEqual("ok", wide);
        Assert.Equal(0, w.Google.RefreshTokenCount("anna@example.com"));
        Assert.Null(await w.State(w.Anna));

        lock (w.Anna.Stand.Gate) w.Anna.Stand.GrantedScope = GoogleScopes.CalendarList + " " + GoogleScopes.EventsRead;        // the person unticked the permission to write
        Assert.NotEqual("ok", await w.Anna.ConnectAsync());
        Assert.Equal(0, w.Google.RefreshTokenCount("anna@example.com"));
        Assert.Null(await w.State(w.Anna));

        lock (w.Anna.Stand.Gate) w.Anna.Stand.GrantedScope = null;
        Assert.Equal("ok", await w.Anna.ConnectAsync());
    }

    [Fact]
    public async Task The_return_from_Google_connects_nothing_and_only_the_own_session_finishes()
    {
        await using var w = await StartAsync(connect: false);
        // another browser (no flow cookie) opens the return: nothing is connected
        var (state, code, cookie) = await w.Anna.BeginConnectAsync();
        Assert.DoesNotContain("result=ready", await w.Ben.CallbackAsync(state, code, null));
        Assert.Equal(0, w.Google.RefreshTokenCount("anna@example.com"));
        Assert.NotEqual("ok", await w.Anna.FinishAsync());                                                      // the flow was spent by the first look

        // the right browser, but the finishing comes from somebody else's session: refused, nothing connected
        (state, code, cookie) = await w.Anna.BeginConnectAsync();
        Assert.Contains("result=ready", await w.Anna.CallbackAsync(state, code, cookie));
        Assert.Equal(0, await w.Count("select count(*) from outside_accounts"));                                // the return alone connected nothing
        Assert.NotEqual("ok", await w.Ben.FinishAsync());
        Assert.Equal(0, await w.Count("select count(*) from outside_accounts"));

        // a refusal at Google (an error in the return) is an error in the app, not a connection
        (state, code, cookie) = await w.Anna.BeginConnectAsync();
        var denied = await w.Anna.Http.SendAsync(new HttpRequestMessage(HttpMethod.Get, "/outside/google/callback?error=access_denied&state=" + Uri.EscapeDataString(state)) { Headers = { { "Cookie", cookie } } });
        Assert.Contains("result=denied", System.Net.WebUtility.HtmlDecode(await denied.Content.ReadAsStringAsync()));
        Assert.NotEqual("ok", await w.Anna.FinishAsync());

        // and the real thing works
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        Assert.Equal("connected", await w.State(w.Anna));
    }

    // ---------- the one write path ----------

    [Fact]
    public async Task Nothing_but_the_own_calendar_is_ever_written()
    {
        await using var w = await StartAsync();
        await w.Choose(w.Anna, await w.CalId(w.Anna, "Family dates"), true);
        await w.Round();                                                                                      // read it
        var read = (await w.Mine(w.Anna)).First(e => e.Readonly);
        Assert.Equal(ErrorKind.Conflict, (await w.Move(w.Anna, read.Id, "Changed", Tomorrow(9))).Error!.Kind);
        Assert.Equal(ErrorKind.Conflict, (await w.Anna.Run(w.Svc<DeleteEntry>(), read.Id)).Error!.Kind);

        // even a queue row made behind the service's back for an entry of a read calendar is refused and never sent
        await w.Db.Data.ExecAsync("insert into outbox (entry_id, user_id, op) values ($1, $2, 'update')", Ct, read.Id, w.Anna.Id);
        var before = w.Google.Requests.Count;
        var (result, code) = await w.App.Services.GetRequiredService<GoogleWriter>().SendAsync(new OutboxRow(read.Id, w.Anna.Id, "update", 0), Ct);
        Assert.Equal((WriteResult.Refused, "not_own_calendar"), (result, code));
        Assert.Equal(before, w.Google.Requests.Count);

        await w.Make(w.Anna, "Mine (example)", Tomorrow(10));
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
        foreach (var f in files.Where(f => !f.EndsWith("GoogleClient.cs") && !f.EndsWith("GoogleStandIn.cs")))
        {
            var text = File.ReadAllText(f);
            if (!f.EndsWith("TodoClient.cs")) Assert.DoesNotContain("HttpMethod.Post", text);      // only GoogleClient sends anything but a read (TodoClient's POST and PUT go to To-Do's door, not to Google)
            if (!f.EndsWith("TodoClient.cs")) Assert.DoesNotContain("HttpMethod.Put", text);      // the progress report to To-Do's door
            Assert.DoesNotContain("HttpMethod.Delete", text);
            Assert.DoesNotContain("HttpMethod.Patch", text);
        }
        foreach (var f in files.Where(f => !f.EndsWith("GoogleWriter.cs") && !f.EndsWith("GoogleClient.cs")))
        {
            var text = File.ReadAllText(f);
            Assert.DoesNotContain(".InsertEvent(", text);        // event writes are made by GoogleWriter only, which takes the calendar from the person's own row
            Assert.DoesNotContain(".UpdateEvent(", text);
            Assert.DoesNotContain(".DeleteEvent(", text);
            Assert.DoesNotContain(".PatchEvent(", text);
        }
        foreach (var f in files.Where(f => !f.EndsWith("GoogleService.cs") && !f.EndsWith("GoogleClient.cs")))
        {
            var text = File.ReadAllText(f);
            Assert.DoesNotContain(".InsertCalendar(", text);     // the own calendar is made and deleted by the connection service only
            Assert.DoesNotContain(".DeleteCalendar(", text);
        }
        var writer = File.ReadAllText(Path.Combine(src, "Integrations", "Google", "GoogleWriter.cs"));
        Assert.Contains("FindCalendarAsync(row.UserId", writer);                     // the calendar of the entry, among this person's rows
        Assert.Contains("calendar is not { IsOwn: true }) return (WriteResult.Refused", writer);          // else only one the app made
        Assert.Contains("calendar is not { Owned: true, AppEdit: true, MayWrite: true, Chosen: true }", writer);       // or the person's own Google calendar, with the right and their switch
        Assert.DoesNotContain("calendarId", writer.Split("SendAsync(OutboxRow")[1].Split('\n')[0]);   // no parameter names a calendar
    }

    [Fact]
    public async Task The_stand_ins_answer_only_to_a_local_connection_and_the_production_compose_files_do_not_switch_them_on()
    {
        foreach (var name in new[] { "CALENDAR_GOOGLE_STANDIN", "BASE_OUTSIDE_STANDIN" })
        {
            Assert.DoesNotContain(name, File.ReadAllText(Path.Combine(Root(), "docker-compose.yml")));
            Assert.DoesNotContain(name, File.ReadAllText(Path.Combine(Root(), "deploy", "stack", "docker-compose.yml")));      // nor the production stack
        }
        await using var w = await StartAsync(connect: false);
        foreach (var (remote, expected) in new[] { ("127.0.0.1", HttpStatusCode.OK), ("172.23.0.1", HttpStatusCode.OK), ("203.0.113.9", HttpStatusCode.NotFound) })
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/standin/google/"); req.Headers.Add("X-Test-Remote", remote); req.Headers.Host = "localhost";   // a local Host header proves nothing
            Assert.Equal(expected, (await w.Anna.Http.SendAsync(req)).StatusCode);
        }
        // no open redirect at the base's consent: it only returns to the app's own address
        var bad = await w.Anna.Http.GetAsync("/standin/outside/google/auth?response_type=code&client_id=" + GoogleStandIn.ClientId + "&redirect_uri=" + Uri.EscapeDataString("https://evil.example.com/outside/google/callback") + "&state=x&code_challenge=x&code_challenge_method=S256");
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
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
        await w.Anna.DisconnectAsync(deleteOwnCalendar: false);
        Assert.Equal("ok", await w.Anna.ConnectAsync());                                                      // the id was remembered at the disconnect
        Assert.Equal(first, w.Google.OwnCalendarId("anna@example.com"));
        Assert.Single(w.Google.ByAppCalendars("anna@example.com"));
    }

    [Fact]
    public async Task What_is_entered_here_reaches_Google_and_an_edit_there_comes_back_pinned()
    {
        await using var w = await StartAsync();
        var made = await w.Make(w.Anna, "Walk (example)", Tomorrow(12));
        Assert.True(made.Pending);
        await w.Round();
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        Assert.Contains(w.Google.EventsOf("anna@example.com", own), e => e.Title == "Walk (example)");
        Assert.Equal(0, await w.Count("select count(*) from outbox"));

        // the person moves it in Google's app
        var gid = w.Google.EventsOf("anna@example.com", own).Single(e => e.Title == "Walk (example)").Id;
        w.Google.EditEvent("anna@example.com", own, gid, title: "Walk with Ben (example)", start: Tomorrow(15), end: Tomorrow(16));
        await w.Sync(w.Anna);
        var row = (await w.Mine(w.Anna)).Single(e => e.Id == made.Id);
        Assert.Equal("Walk with Ben (example)", row.Title);
        Assert.Equal(Tomorrow(15), row.Start);
        Assert.True(row.Pinned);
        Assert.Empty((await w.Anna.Run(w.Svc<ReadNotices>(), new None())).Value);                              // nothing of the person's was lost

        // an event made on the phone arrives as the person's own, and a delete there removes it here
        var phone = w.Google.AddEvent("anna@example.com", own, "Made on the phone (example)", Tomorrow(18), Tomorrow(19));
        await w.Sync(w.Anna);
        Assert.Contains("Made on the phone", await w.Text(w.Anna));
        w.Google.DeleteEventAtGoogle("anna@example.com", own, phone);
        await w.Sync(w.Anna);
        Assert.DoesNotContain("Made on the phone", await w.Text(w.Anna));
    }

    [Fact]
    public async Task When_both_sides_changed_Google_wins_and_the_person_is_told_once()
    {
        await using var w = await StartAsync();
        var id = (await w.Make(w.Anna, "Report (example)", Tomorrow(9))).Id;
        await w.Round();
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        var gid = w.Google.EventsOf("anna@example.com", own).Single().Id;

        w.Google.SetDown(true);                                                                               // the person edits here while Google is away...
        Assert.True((await w.Move(w.Anna, id, "Report v2 (mine)", Tomorrow(10))).Ok);
        await w.Round();
        Assert.Equal(1, await w.Count("select count(*) from outbox"));                                        // ...it waits, nothing is lost
        w.Google.SetDown(false);
        w.Google.EditEvent("anna@example.com", own, gid, title: "Report (moved by the phone)", start: Tomorrow(14), end: Tomorrow(15));
        await w.Db.Data.ExecAsync("update outbox set next_try_at = now()", Ct);
        await w.Round(); await w.Sync(w.Anna); await w.Round();

        var row = (await w.Mine(w.Anna)).Single(e => e.Id == id);
        Assert.Equal("Report (moved by the phone)", row.Title);                                               // Google's version won
        Assert.False(row.Pending);
        var notices = (await w.Anna.Run(w.Svc<ReadNotices>(), new None())).Value;
        Assert.Single(notices);
        Assert.Equal("google_won", notices[0].Kind);
        Assert.Equal("Report v2 (mine)", notices[0].Lost.GetProperty("title").GetString());                   // the lost values are kept
        Assert.True((await w.Anna.Run(w.Svc<WriteNoticeSeen>(), notices[0].Id)).Ok);
        Assert.Empty((await w.Anna.Run(w.Svc<ReadNotices>(), new None())).Value);                              // shown once
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<WriteNoticeSeen>(), notices[0].Id)).Error!.Kind);
    }

    [Fact]
    public async Task A_change_made_while_the_last_one_is_on_its_way_reaches_Google_too()
    {
        await using var w = await StartAsync();
        var entries = w.App.Services.GetRequiredService<EntryStore>();
        var writer = w.App.Services.GetRequiredService<GoogleWriter>();
        var id = (await w.Make(w.Anna, "Lunch (example)", Tomorrow(12))).Id;
        await w.Round();
        var own = w.Google.OwnCalendarId("anna@example.com")!;

        // the worker's steps one by one: it takes the row and sends it, the person moves the entry again, then the first send is acknowledged
        Assert.True((await w.Move(w.Anna, id, "Lunch at two (example)", Tomorrow(14))).Ok);
        var sending = (await entries.DueOutboxAsync(await w.Anna.AccountAsync(), 25, Ct)).Single();
        Assert.Equal(WriteResult.Done, (await writer.SendAsync(sending, Ct)).Result);
        Assert.True((await w.Move(w.Anna, id, "Lunch at four (example)", Tomorrow(16))).Ok);
        Assert.Equal(0, await entries.CompleteOutboxAsync(sending, Ct));                                     // the acknowledgement is for the first change only...
        Assert.Equal(1, await w.Count("select count(*) from outbox where user_id = $1 and entry_id = $2", w.Anna.Id, id));     // ...the second still waits

        await w.Round();
        Assert.Contains(w.Google.EventsOf("anna@example.com", own), e => e.Title == "Lunch at four (example)" && e.Start == Tomorrow(16));
        Assert.Equal(0, await w.Count("select count(*) from outbox"));
        Assert.Equal("Lunch at four (example)", (await w.Mine(w.Anna)).Single(e => e.Id == id).Title);
    }

    [Fact]
    public async Task Delete_goes_to_the_bin_removes_the_event_at_Google_and_Undo_writes_it_back()
    {
        await using var w = await StartAsync();
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        var id = (await w.Make(w.Anna, "Bin test (example)", Tomorrow(9))).Id;
        await w.Round();
        Assert.Contains(w.Google.EventsOf("anna@example.com", own), e => e.Title == "Bin test (example)");

        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), id)).Ok);                                            // at once, the row stays in the bin
        Assert.Equal(1L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where id = $1 and deleted_at is not null", Ct, id));
        await w.Round();
        Assert.DoesNotContain(w.Google.EventsOf("anna@example.com", own), e => e.Title == "Bin test (example)");   // the delete reached Google through the outbox

        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(id, null))).Error!.Kind);   // a second person cannot undo it
        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(id, null))).Ok);
        Assert.Equal(1L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where id = $1 and deleted_at is null", Ct, id));
        await w.Round();
        Assert.Contains(w.Google.EventsOf("anna@example.com", own), e => e.Title == "Bin test (example)");         // Undo wrote it back
    }

    [Fact]
    public async Task The_bin_purge_removes_only_what_is_older_than_30_days()
    {
        await using var w = await StartAsync();
        var old = (await w.Make(w.Anna, "Old (example)", Tomorrow(9))).Id;
        var fresh = (await w.Make(w.Anna, "Fresh (example)", Tomorrow(10))).Id;
        var others = (await w.Make(w.Ben, "Bens live (example)", Tomorrow(11))).Id;
        foreach (var id in new[] { old, fresh }) Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), id)).Ok);
        await w.Db.Data.ExecAsync("update entry set deleted_at = now() - interval '31 days' where id = $1", Ct, old);
        await w.Db.Data.ExecAsync("update entry set deleted_at = now() - interval '29 days' where id = $1", Ct, fresh);

        var tables = w.App.Services.GetRequiredService<Base.Web.BinTables>();          // the test host removes the hosted services; the worker is made by hand
        Assert.Contains("entry", tables.Names);
        var worker = new Base.Web.BinPurgeWorker(w.Db.Data, TimeProvider.System, tables, Microsoft.Extensions.Logging.Abstractions.NullLogger<Base.Web.BinPurgeWorker>.Instance);
        Assert.Equal(1, await worker.RunOnceAsync(Ct));
        Assert.Equal(0L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where id = $1", Ct, old));
        Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(old, null))).Error!.Kind);   // too old: gone
        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(fresh, null))).Ok);                              // 29 days: still there
        Assert.Equal(1L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where id = $1 and user_id = $2 and deleted_at is null", Ct, others, w.Ben.Id));   // a live entry of another person is not touched
    }

    [Fact]
    public async Task An_entry_deleted_while_its_insert_is_on_its_way_is_deleted_at_Google_too()
    {
        await using var w = await StartAsync();
        var entries = w.App.Services.GetRequiredService<EntryStore>();
        var writer = w.App.Services.GetRequiredService<GoogleWriter>();
        var own = w.Google.OwnCalendarId("anna@example.com")!;

        // sent, not yet acknowledged, then deleted: the queued insert must not just vanish, the event exists at Google
        var first = (await w.Make(w.Anna, "Short-lived (example)", Tomorrow(9))).Id;
        var sending = (await entries.DueOutboxAsync(await w.Anna.AccountAsync(), 25, Ct)).Single();
        Assert.Equal(WriteResult.Done, (await writer.SendAsync(sending, Ct)).Result);
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), first)).Ok);
        await entries.CompleteOutboxAsync(sending, Ct);
        Assert.Equal("delete", await w.Db.Data.ScalarAsync<string>("select op from outbox where user_id = $1 and entry_id = $2", Ct, w.Anna.Id, first));

        // deleted before Google's answer was stored: storing it queues the delete
        var second = (await w.Make(w.Anna, "Gone at once (example)", Tomorrow(11))).Id;
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), second)).Ok);
        Assert.Equal(0, await w.Count("select count(*) from outbox where entry_id = $1", second));           // nothing was sent yet, so nothing waits (as before)
        await entries.SetSentAsync(second, "ev-answer-late", null, null, Ct);                                // the answer of an insert that was on its way
        Assert.Equal("delete", await w.Db.Data.ScalarAsync<string>("select op from outbox where user_id = $1 and entry_id = $2", Ct, w.Anna.Id, second));

        await w.Db.Data.ExecAsync("delete from outbox where entry_id = $1", Ct, second);                       // (the made-up event id is not at the stand-in)
        await w.Round();
        Assert.DoesNotContain(w.Google.EventsOf("anna@example.com", own), e => e.Title == "Short-lived (example)");
        Assert.Equal(0, await w.Count("select count(*) from outbox"));
    }

    [Fact]
    public async Task A_write_that_does_not_get_through_for_a_week_is_dropped_with_a_notice()
    {
        await using var w = await StartAsync();
        w.Google.SetDown(true);
        var id = (await w.Make(w.Anna, "Never arrived (example)", Tomorrow(9))).Id;
        await w.Round();
        await w.Db.Data.ExecAsync("update outbox set created_at = now() - interval '8 days'", Ct);
        await w.Round();

        Assert.Equal(0, await w.Count("select count(*) from outbox"));
        Assert.Contains("Never arrived", await w.Text(w.Anna));                                                // the entry stays here
        var notice = Assert.Single((await w.Anna.Run(w.Svc<ReadNotices>(), new None())).Value);              // and the person is told, not left to guess
        Assert.Equal("not_sent", notice.Kind);
        Assert.Equal(id, notice.EntryId);
        Assert.Equal("Never arrived (example)", notice.Lost.GetProperty("title").GetString());
        Assert.Empty((await w.Ben.Run(w.Svc<ReadNotices>(), new None())).Value);
    }

    [Fact]
    public async Task Without_a_connection_a_waiting_write_is_not_tried_or_counted_and_goes_through_at_once_when_connected()
    {
        await using var w = await StartAsync();
        await w.Make(w.Anna, "Waiting for Google (example)", Tomorrow(9));
        await w.Db.Data.ExecAsync("update outside_accounts set state = 'needs_reconnect' where user_id = $1 and provider = 'google'", Ct, w.Anna.Id);
        for (var i = 0; i < 3; i++) await w.App.Worker.SyncPersonAsync(w.Anna.Id, Ct);
        Assert.Equal(0, await w.Count("select count(*) from outbox where user_id = $1 and attempts > 0", w.Anna.Id));          // no attempt counted while not connected
        Assert.Empty(w.Google.EventsOf("anna@example.com", w.Google.OwnCalendarId("anna@example.com")!));

        await w.Db.Data.ExecAsync("update outside_accounts set state = 'connected' where user_id = $1 and provider = 'google'", Ct, w.Anna.Id);
        await w.App.Worker.SyncPersonAsync(w.Anna.Id, Ct);
        Assert.Equal(0, await w.Count("select count(*) from outbox"));                                        // connected again: sent at once
    }

    [Fact]
    public async Task Sync_now_makes_the_persons_waiting_writes_due_at_once_and_only_hers()
    {
        await using var w = await StartAsync();
        await w.Make(w.Anna, "Anna waits (example)", Tomorrow(9));
        await w.Make(w.Ben, "Ben waits (example)", Tomorrow(9));
        await w.Db.Data.ExecAsync("update outbox set next_try_at = now() + interval '1 hour'", Ct);
        await w.App.Services.GetRequiredService<GoogleStore>().SyncNowAsync(w.Anna.Id, Ct);
        Assert.Equal(1, await w.Count("select count(*) from outbox where user_id = $1 and next_try_at <= now()", w.Anna.Id));
        Assert.Equal(0, await w.Count("select count(*) from outbox where user_id = $1 and next_try_at <= now()", w.Ben.Id));
    }

    [Fact]
    public async Task Writes_wait_through_an_outage_and_a_quota_answer_and_then_go_through()
    {
        await using var w = await StartAsync();
        w.Google.SetDown(true);
        await w.Make(w.Anna, "During the outage (example)", Tomorrow(9));
        await w.Round();
        Assert.Equal(1, await w.Count("select count(*) from outbox where user_id = $1", w.Anna.Id));
        Assert.Equal(1, await w.Count("select count(*) from entry where deleted_at is null and user_id = $1 and origin = 'hand'", w.Anna.Id));   // still shown here

        w.Google.SetDown(false);
        w.Google.FailNext(429, "rateLimitExceeded");
        await w.Db.Data.ExecAsync("update outbox set next_try_at = now()", Ct);
        await w.Round();
        Assert.Equal(1, await w.Count("select count(*) from outbox where user_id = $1", w.Anna.Id));          // told to slow down: still waiting
        await w.Db.Data.ExecAsync("update outbox set next_try_at = now()", Ct);
        await w.Round();
        Assert.Equal(0, await w.Count("select count(*) from outbox where user_id = $1", w.Anna.Id));
        Assert.Contains(w.Google.EventsOf("anna@example.com", w.Google.OwnCalendarId("anna@example.com")!), e => e.Title.StartsWith("During the outage"));
    }

    [Fact]
    public async Task A_sync_token_that_Google_forgets_leads_to_a_full_read_that_removes_what_is_gone()
    {
        await using var w = await StartAsync();
        await w.Choose(w.Anna, await w.CalId(w.Anna, "Anna's work"), true);
        await w.Round();
        Assert.Contains("Team meeting", await w.Text(w.Anna));
        var gid = w.Google.EventsOf("anna@example.com", "work-anna@example.com").Single().Id;
        w.Google.ExpireSyncTokens();
        w.Google.DeleteEventAtGoogle("anna@example.com", "work-anna@example.com", gid);                       // gone while Google forgot the token
        w.Google.AddEvent("anna@example.com", "work-anna@example.com", "New one (example)", Tomorrow(13), Tomorrow(14));
        await w.Sync(w.Anna);
        var body = await w.Text(w.Anna);
        Assert.DoesNotContain("Team meeting", body);
        Assert.Contains("New one", body);
    }

    [Fact]
    public async Task An_event_that_cannot_be_read_is_not_taken_for_deleted_in_a_full_read()
    {
        await using var w = await StartAsync();
        await w.Choose(w.Anna, await w.CalId(w.Anna, "Anna's work"), true);
        await w.Round();
        Assert.Contains("Team meeting", await w.Text(w.Anna));
        var gid = w.Google.EventsOf("anna@example.com", "work-anna@example.com").Single().Id;
        var gone = w.Google.AddEvent("anna@example.com", "work-anna@example.com", "Cancelled later (example)", Tomorrow(15), Tomorrow(16));
        await w.Sync(w.Anna);
        Assert.Contains("Cancelled later", await w.Text(w.Anna));

        w.Google.BreakEvent("anna@example.com", "work-anna@example.com", gid);                                // still there, but the app cannot read it now
        w.Google.ExpireSyncTokens();
        w.Google.DeleteEventAtGoogle("anna@example.com", "work-anna@example.com", gone);
        await w.Sync(w.Anna);
        var body = await w.Text(w.Anna);
        Assert.Contains("Team meeting", body);                                                                // kept as it was
        Assert.DoesNotContain("Cancelled later", body);                                                       // what is really gone still goes
    }

    [Fact]
    public async Task Un_ticking_a_calendar_deletes_what_was_read_from_it()
    {
        await using var w = await StartAsync();
        var cal = await w.CalId(w.Anna, "Anna's work");
        await w.Choose(w.Anna, cal, true, "all");
        await w.Round();
        Assert.Contains("Team meeting", await w.Text(w.Anna));
        var off = await w.Choose(w.Anna, cal, false);
        Assert.Equal("none", off.Value.AiVisibility);                                                          // the AI loses it too
        Assert.DoesNotContain("Team meeting", await w.Text(w.Anna));
    }

    [Fact]
    public async Task A_lost_refresh_token_stops_the_connection_and_asks_to_connect_again()
    {
        await using var w = await StartAsync();
        w.Google.RevokeAll("anna@example.com");                                                                // revoked in the Google account
        await w.Db.Data.ExecAsync("update outside_accounts set access_expires_at = now() - interval '1 hour' where provider = 'google'", Ct);
        await w.Make(w.Anna, "Waits (example)", Tomorrow(9));
        await w.Round();
        Assert.Equal("needs_reconnect", await w.State(w.Anna));
        Assert.Equal("connected", await w.State(w.Ben));                                                       // the other person is unaffected
        Assert.Equal(1, await w.Count("select count(*) from outbox where user_id = $1", w.Anna.Id));          // nothing was lost, it waits
        // the sync stands still for her until she connects again, and takes up again after
        var before = w.Google.Requests.Count;
        await w.Round();
        Assert.DoesNotContain(w.Google.Requests.Skip(before), r => r.Contains("anna"));
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        Assert.Equal("connected", await w.State(w.Anna));
        await w.Db.Data.ExecAsync("update outbox set next_try_at = now()", Ct);                                // (it backed off while the connection was lost)
        await w.Round();
        Assert.Equal(0, await w.Count("select count(*) from outbox where user_id = $1", w.Anna.Id));
    }

    // ---------- from the security review ----------

    [Fact]
    public async Task One_Google_account_belongs_to_one_person_and_another_account_is_added_beside_the_first()
    {
        await using var w = await StartAsync();
        // Ben tries to attach Anna's Google account: refused
        var firstRefresh = w.Google.RefreshTokens("anna@example.com").Single();
        Assert.NotEqual("ok", await w.Ben.ConnectAsync(email: "anna@example.com"));
        Assert.Contains(firstRefresh, w.Google.RefreshTokens("anna@example.com"));                              // her grant still stands (Google revokes by grant)
        Assert.Equal("anna@example.com", await w.Db.Data.ScalarAsync<string>("select account_label from outside_accounts where user_id = $1", Ct, w.Anna.Id));

        // Anna connects another account: the first one stays as it is, and the own calendar stays where it is
        var oldOwn = w.Google.OwnCalendarId("anna@example.com");
        Assert.Equal("ok", await w.Anna.ConnectAsync(email: "cara@example.com"));
        Assert.Contains(firstRefresh, w.Google.RefreshTokens("anna@example.com"));
        Assert.Single(await w.Cals(w.Anna), c => c.IsOwn);
        Assert.Equal(oldOwn, w.Google.OwnCalendarId("anna@example.com"));
        Assert.Null(w.Google.OwnCalendarId("cara@example.com"));                                                // no second own calendar
        Assert.Equal(2, await w.Count("select count(*) from outside_accounts where user_id = $1", w.Anna.Id));
    }

    [Fact]
    public async Task A_calendar_with_our_marker_that_somebody_else_shared_is_never_adopted()
    {
        await using var w = await StartAsync(connect: false);
        // a calendar shared with "manage sharing" lists as owner and may carry a description that looks like ours
        w.Google.AddSharedOwnerCalendar("anna@example.com", "foreign@group.calendar.example.com", "Plan", GoogleService.Marker(w.Anna.Id));
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        Assert.Single(await w.Cals(w.Anna), c => c.IsOwn);
        Assert.NotEqual("foreign@group.calendar.example.com", await w.Db.Data.ScalarAsync<string>("select google_id from google_calendar where user_id = $1 and is_own", Ct, w.Anna.Id));
        Assert.Single(w.Google.ByAppCalendars("anna@example.com"));                                            // a new one was made
        await w.Make(w.Anna, "Private (example)", Tomorrow(10));
        await w.Round();
        Assert.DoesNotContain(w.Google.Requests, r => r.Contains("foreign@group"));                           // nothing was ever written there
    }

    [Fact]
    public async Task F37_when_the_own_calendar_is_gone_at_Google_the_button_makes_it_again_and_the_waiting_entries_are_written()
    {
        await using var w = await StartAsync();
        var oldOwn = w.Google.OwnCalendarId("anna@example.com")!;
        await w.Make(w.Anna, "Waits for the new calendar (example)", Tomorrow(9));
        w.Google.RemoveCalendarFromList("anna@example.com", oldOwn);                                          // gone at Google
        await w.Db.Data.ExecAsync("update outbox set attempts = 3, last_error = 'NotFound'", Ct);           // what three failed tries leave
        Assert.True((await w.Anna.Run(w.App.Svc<ReadSendFailures>(), new None())).Value.OwnCalendarMissing);
        var done = await w.Anna.Run(w.App.Svc<RecreateOwnCalendar>(), new None());
        Assert.True(done.Ok, done.Error?.Code);
        var made = w.Google.OwnCalendarId("anna@example.com")!;
        Assert.NotEqual(oldOwn, made);
        Assert.Equal(made, await w.Db.Data.ScalarAsync<string>("select google_id from google_calendar where user_id = $1 and is_own", Ct, w.Anna.Id));
        Assert.Equal(0, await w.Count("select count(*) from outbox where attempts > 0 or last_error is not null"));
        await w.Round();
        Assert.Contains(w.Google.EventsOf("anna@example.com", made), e => e.Title == "Waits for the new calendar (example)");   // written after the button
        Assert.Equal(0, await w.Count("select count(*) from outbox where user_id = $1", w.Anna.Id));
    }

    [Fact]
    public async Task F37_the_button_works_only_for_the_person_whose_own_writes_fail_with_NotFound()
    {
        await using var w = await StartAsync();
        await w.Make(w.Anna, "Annas (example)", Tomorrow(9));
        await w.Db.Data.ExecAsync("update outbox set attempts = 3, last_error = 'NotFound' where user_id = $1", Ct, w.Anna.Id);
        var before = await w.Db.Data.ScalarAsync<string>("select google_id from google_calendar where user_id = $1 and is_own", Ct, w.Anna.Id);
        var his = await w.Ben.Run(w.App.Svc<RecreateOwnCalendar>(), new None());                              // Ben has nothing failing: he cannot touch hers
        Assert.False(his.Ok);
        Assert.Equal("google.own_not_missing", his.Error!.Code);
        Assert.Equal(before, await w.Db.Data.ScalarAsync<string>("select google_id from google_calendar where user_id = $1 and is_own", Ct, w.Anna.Id));
        Assert.Equal(3, await w.Db.Data.ScalarAsync<int>("select attempts from outbox where user_id = $1", Ct, w.Anna.Id));
        await w.Db.Data.ExecAsync("update outbox set last_error = 'Other' where user_id = $1", Ct, w.Anna.Id);   // failing, but not for a missing calendar
        var other = await w.Anna.Run(w.App.Svc<RecreateOwnCalendar>(), new None());
        Assert.False(other.Ok);
        Assert.Equal(before, await w.Db.Data.ScalarAsync<string>("select google_id from google_calendar where user_id = $1 and is_own", Ct, w.Anna.Id));
    }

    [Fact]
    public async Task Events_of_a_calendar_Google_no_longer_lists_are_deleted_here()
    {
        await using var w = await StartAsync();
        await w.Choose(w.Anna, await w.CalId(w.Anna, "Anna's work"), true);
        await w.Round();
        Assert.Contains("Team meeting", await w.Text(w.Anna));
        w.Google.RemoveCalendarFromList("anna@example.com", "work-anna@example.com");
        await w.RefreshCalendars(w.Anna);
        Assert.DoesNotContain("Team meeting", await w.Text(w.Anna));
        Assert.Equal(0, await w.Count("select count(*) from entry e join google_calendar g on g.id = e.calendar_id where g.hidden_at is not null"));
    }

    [Fact]
    public async Task A_blocked_person_is_not_read_or_written_and_a_deleted_one_is_revoked_at_Google()
    {
        await using var w = await StartAsync();
        await w.Make(w.Anna, "Waits (example)", Tomorrow(9));
        await w.Db.Data.ExecAsync("update users set state = 'blocked' where id = $1", Ct, w.Anna.Id);
        await w.Round();
        Assert.DoesNotContain(w.Google.EventsOf("anna@example.com", w.Google.OwnCalendarId("anna@example.com")!), e => e.Title.StartsWith("Waits"));   // blocked: nothing is written for her
        Assert.Equal(1, await w.Count("select count(*) from outbox where user_id = $1", w.Anna.Id));
        await w.Db.Data.ExecAsync("update users set state = 'active' where id = $1", Ct, w.Anna.Id);

        Assert.Equal(1, w.Google.RefreshTokenCount("ben@example.com"));
        await w.Db.Data.ExecAsync("delete from users where id = $1", Ct, w.Ben.Id);                           // what deleting a person does (cascade)
        Assert.Equal(1, await w.Count("select count(*) from outside_revoke_queue"));                           // the base's trigger kept the token
        await ActivatorUtilities.CreateInstance<Base.Web.OutsideRevoker>(w.App.Services).RunDueAsync(Ct);     // the base's worker, driven by hand
        Assert.Equal(0, w.Google.RefreshTokenCount("ben@example.com"));
        Assert.Equal(0, await w.Count("select count(*) from outside_revoke_queue"));
    }

    [Fact]
    public async Task After_a_disconnect_a_round_reads_and_writes_nothing_for_the_person()
    {
        await using var w = await StartAsync();
        await w.Anna.DisconnectAsync();
        var before = w.Google.Requests.Count;
        await w.Round();
        Assert.DoesNotContain(w.Google.Requests.Skip(before), r => r.Contains("anna"));
        Assert.Equal(0, await w.Count("select count(*) from outside_accounts where user_id = $1", w.Anna.Id));
        Assert.Equal(0, await w.Count("select count(*) from sync_notice where user_id = $1", w.Anna.Id));
        Assert.Equal(0, w.Google.RefreshTokenCount("anna@example.com"));
    }

    [Fact]
    public async Task One_bad_item_does_not_stop_a_calendar_or_the_others()
    {
        await using var w = await StartAsync();
        foreach (var name in new[] { "Anna's work", "Family dates" }) await w.Choose(w.Anna, await w.CalId(w.Anna, name), true);
        // an event whose date overflows, one with a hostile title, one that is fine
        w.Google.AddRawEvent("anna@example.com", "work-anna@example.com", System.Text.Json.Nodes.JsonNode.Parse("""{"summary":"Broken","start":{"dateTime":"0001-01-01T00:00:00+14:00"},"end":{"dateTime":"0001-01-01T01:00:00+14:00"}}""")!.AsObject());
        w.Google.AddEvent("anna@example.com", "work-anna@example.com", "Bad\u0000title " + new string('y', 2000), Tomorrow(8), Tomorrow(9));
        w.Google.AddEvent("anna@example.com", "work-anna@example.com", "Fine (example)", Tomorrow(10), Tomorrow(11));
        await w.Round();
        var body = await w.Text(w.Anna);
        Assert.Contains("Fine (example)", body);
        Assert.Contains("Team meeting", body);                                                                 // the other calendar was read too
        Assert.DoesNotContain("\\u0000", body);
        Assert.All(await w.Mine(w.Anna), e => Assert.True(e.Title!.Length <= 500));
        Assert.Equal("idle", await w.Db.Data.ScalarAsync<string>("select sync_state from google_calendar where google_id = 'work-anna@example.com' and user_id = $1", Ct, w.Anna.Id));
    }

    [Fact]
    public async Task Answers_hold_no_internal_ids_and_no_token()
    {
        await using var w = await StartAsync();
        var cal = (await w.Cals(w.Anna)).First(c => !c.IsOwn).Id;
        var put = JsonSerializer.Serialize((await w.Choose(w.Anna, cal, true)).Value);
        var made = JsonSerializer.Serialize(await w.Make(w.Anna, "Check (example)", Tomorrow(9)));
        foreach (var raw in new[] { put, made })
            foreach (var forbidden in new[] { "googleId", "syncToken", "userId", "googleEventId", "googleEtag", "refresh", "token" })
                Assert.DoesNotContain(forbidden, raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_google_colour_the_app_has_no_name_for_and_the_default_reminder_survive_a_save_that_changed_only_the_title()
    {
        await using var w = await StartAsync();
        var made = await w.Make(w.Anna, "Colour (example)", Tomorrow(12));
        await w.Round();
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        var gid = w.Google.EventsOf("anna@example.com", own).Single(e => e.Title == "Colour (example)").Id;

        // the person gives it lavender and "default reminder" in Google's app; the calendar's default is 10 minutes
        w.Google.SetDefaultReminder("anna@example.com", own, 10);
        w.Google.SetField("anna@example.com", own, gid, "colorId", "1");
        w.Google.SetField("anna@example.com", own, gid, "reminders", new System.Text.Json.Nodes.JsonObject { ["useDefault"] = true });
        await w.RefreshCalendars(w.Anna);
        await w.Sync(w.Anna);
        var shown = (await w.Mine(w.Anna)).Single(e => e.Id == made.Id);
        Assert.Equal(("grape", 10), (shown.Color, shown.Reminders!.Single()));                                       // shown as the nearest colour and the default

        // a save that changes the title only (the form sends back what it showed)
        var saved = await w.Anna.Run(w.Svc<MoveEntry>(), new MoveEntryInput(made.Id, "Colour v2 (example)", Tomorrow(12).ToString("o"), Tomorrow(13).ToString("o"), Color: shown.Color, Reminders: shown.Reminders));
        Assert.True(saved.Ok, saved.Error?.Code);
        await w.Round();
        var body = w.Google.BodyOf("anna@example.com", own, gid)!;
        Assert.Equal("Colour v2 (example)", body["summary"]!.GetValue<string>());
        Assert.Equal("1", body["colorId"]!.GetValue<string>());
        Assert.True(body["reminders"]!["useDefault"]!.GetValue<bool>());

        // a changed colour is written as the app knows it, a changed reminder as an override
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), new MoveEntryInput(made.Id, "Colour v2 (example)", Tomorrow(12).ToString("o"), Tomorrow(13).ToString("o"), Color: "tomato", RemindMinutes: 30))).Ok);
        await w.Round();
        body = w.Google.BodyOf("anna@example.com", own, gid)!;
        Assert.Equal("11", body["colorId"]!.GetValue<string>());
        Assert.False(body["reminders"]!["useDefault"]!.GetValue<bool>());
        Assert.Equal(30, body["reminders"]!["overrides"]![0]!["minutes"]!.GetValue<int>());
    }

    // ---------- one write, one round, PATCH, a calendar that is gone, the bounded read (the Google review's F1 to F7) ----------

    private static int Count(IEnumerable<string> requests, string method, string pathPart) => requests.Count(r => r.StartsWith(method + " ") && r.Contains(pathPart));

    [Fact]
    public async Task F1_an_insert_whose_answer_was_lost_is_made_again_without_a_second_event()
    {
        await using var w = await StartAsync();
        var made = await w.Make(w.Anna, "Lost answer (example)", Tomorrow(9));
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        var entries = w.App.Services.GetRequiredService<EntryStore>();
        var writer = w.App.Services.GetRequiredService<GoogleWriter>();

        w.Google.LoseNextWriteAnswer();                                                                        // the event is made at Google, the answer does not arrive
        var sent = (await entries.DueOutboxAsync(await w.Anna.AccountAsync(), 25, Ct)).Single();
        Assert.Equal((WriteResult.Retry, "Unavailable"), await writer.SendAsync(sent, Ct));
        Assert.Single(w.Google.EventsOf("anna@example.com", own), e => e.Title == "Lost answer (example)");
        Assert.Equal(1, await w.Count("select count(*) from outbox where entry_id = $1", made.Id));

        await w.Round();                                                                                      // the retry: the same id, so 409, the event is found and kept
        Assert.Single(w.Google.EventsOf("anna@example.com", own), e => e.Title == "Lost answer (example)");
        Assert.Equal(GoogleClient.EventId(made.Id), w.Google.EventsOf("anna@example.com", own).Single(e => e.Title == "Lost answer (example)").Id);
        Assert.Equal(0, await w.Count("select count(*) from outbox where entry_id = $1", made.Id));
        Assert.Equal(GoogleClient.EventId(made.Id), await w.Db.Data.ScalarAsync<string>("select google_event_id from entry where id = $1", Ct, made.Id));
        await w.Sync(w.Anna);                                                                                 // the read finds no second entry for it
        Assert.Single(await w.Mine(w.Anna), e => e.Title == "Lost answer (example)");
    }

    [Fact]
    public async Task F2_two_rounds_of_one_person_at_once_send_each_row_once()
    {
        await using var w = await StartAsync();
        await w.Make(w.Anna, "Once (example)", Tomorrow(9));
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        w.Google.WriteLatency = TimeSpan.FromMilliseconds(400);                                               // the first send is still on its way when the second round looks at the outbox
        var before = w.Google.Requests.Count;
        var worker = w.App.Worker;
        var results = await Task.WhenAll(worker.SyncPersonAsync(w.Anna.Id, Ct), worker.SyncPersonAsync(w.Anna.Id, Ct, wait: true));
        w.Google.WriteLatency = TimeSpan.Zero;
        Assert.Equal(1, Count(w.Google.Requests.Skip(before), "POST", "/events"));
        Assert.Single(w.Google.EventsOf("anna@example.com", own), e => e.Title == "Once (example)");
        Assert.Equal(0, await w.Count("select count(*) from outbox where user_id = $1", w.Anna.Id));
        Assert.Contains(true, results);
        Assert.True(await worker.SyncPersonAsync(w.Anna.Id, Ct));                                             // the turn is free again
    }

    [Fact]
    public async Task F3_two_refreshes_of_the_calendar_list_at_once_make_one_own_calendar()
    {
        await using var w = await StartAsync();
        var google = w.App.Services.GetRequiredService<GoogleService>();
        var gone = w.Google.OwnCalendarId("anna@example.com")!;
        w.Google.RemoveCalendarFromList("anna@example.com", gone);
        await w.Db.Data.ExecAsync("delete from google_calendar where user_id = $1 and is_own", Ct, w.Anna.Id);   // as before the own calendar was made (a connect just finished)
        w.Google.WriteLatency = TimeSpan.FromMilliseconds(400);
        var both = await Task.WhenAll(google.RefreshCalendarsAsync(w.Anna.Id, "UTC", Ct), google.RefreshCalendarsAsync(w.Anna.Id, "UTC", Ct));
        w.Google.WriteLatency = TimeSpan.Zero;
        Assert.All(both, r => Assert.True(r.Ok, r.Error?.Code));
        Assert.Single(w.Google.ByAppCalendars("anna@example.com"));
        Assert.Equal(1, await w.Count("select count(*) from google_calendar where user_id = $1 and is_own", w.Anna.Id));
    }

    [Fact]
    public async Task F4_an_edit_here_changes_only_what_the_app_owns_and_keeps_what_Google_holds_on_the_event()
    {
        await using var w = await StartAsync();
        var made = await w.Make(w.Anna, "Patched (example)", Tomorrow(12));
        await w.Round();
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        var gid = w.Google.EventsOf("anna@example.com", own).Single(e => e.Title == "Patched (example)").Id;

        // a guest, a property of another app and a video call are added in Google's app
        w.Google.SetField("anna@example.com", own, gid, "attendees", new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["email"] = "guest@example.com" }));
        w.Google.SetField("anna@example.com", own, gid, "hangoutLink", "https://meet.example.com/abc");
        var kept = w.Google.BodyOf("anna@example.com", own, gid)!;
        kept["extendedProperties"]!["private"]!["other"] = "keep me";
        kept["extendedProperties"]!["shared"] = new System.Text.Json.Nodes.JsonObject { ["k"] = "v" };
        w.Google.SetField("anna@example.com", own, gid, "extendedProperties", kept["extendedProperties"]!.DeepClone());
        await w.Sync(w.Anna);

        // with a guest the person is asked first whether Google tells them
        Assert.Equal("entry.ask_guests", (await w.Move(w.Anna, made.Id, "Patched v2 (example)", Tomorrow(14))).Error!.Code);
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), new MoveEntryInput(made.Id, "Patched v2 (example)", Tomorrow(14).ToString("o"), Tomorrow(15).ToString("o")) { Notify = "none" })).Ok);
        var before = w.Google.Requests.Count;
        await w.Round();
        var body = w.Google.BodyOf("anna@example.com", own, gid)!;
        Assert.Equal("Patched v2 (example)", body["summary"]!.GetValue<string>());
        Assert.Equal("guest@example.com", body["attendees"]![0]!["email"]!.GetValue<string>());
        Assert.Equal("https://meet.example.com/abc", body["hangoutLink"]!.GetValue<string>());
        Assert.Equal("keep me", body["extendedProperties"]!["private"]!["other"]!.GetValue<string>());
        Assert.Equal("v", body["extendedProperties"]!["shared"]!["k"]!.GetValue<string>());
        Assert.Equal(made.Id.ToString(), body["extendedProperties"]!["private"]!["calEntry"]!.GetValue<string>());       // the app's own mark stays
        Assert.Equal(1, Count(w.Google.Requests.Skip(before), "PATCH", "/events/" + gid));
        Assert.Equal(0, Count(w.Google.Requests.Skip(before), "PUT", "/events/"));
        Assert.Equal(Tomorrow(14), w.Google.EventsOf("anna@example.com", own).Single(e => e.Id == gid).Start);
    }

    [Fact]
    public async Task F6_when_the_own_calendar_is_gone_writes_back_off_and_the_reads_wait_is_not_cut_short()
    {
        await using var w = await StartAsync();
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        foreach (var t in new[] { "One (example)", "Two (example)", "Three (example)" }) await w.Make(w.Anna, t, Tomorrow(9));
        w.Google.RemoveCalendarFromList("anna@example.com", own);                                             // gone at Google
        await w.Db.Data.ExecAsync("update google_calendar set next_sync_at = now() + interval '1 hour' where user_id = $1", Ct, w.Anna.Id);
        var before = w.Google.Requests.Count;
        var mine = "/calendars/" + own.Split('@')[0];

        await w.Round();
        await w.Db.Data.ExecAsync("update outbox set next_try_at = now()", Ct);
        await w.Round();
        var seen = w.Google.Requests.Skip(before).ToList();
        Assert.Equal(2, Count(seen, "POST", mine));                                                            // one write per round, not one per waiting row
        Assert.Equal(0, Count(seen, "GET", mine));                                                             // the calendar was not read ahead of its time
        Assert.Equal(1, await w.Db.Data.ScalarAsync<int>("select count(*)::int from outbox where attempts = 2 and last_error = 'NotFound'", Ct));
        Assert.Equal(3, await w.Count("select count(*) from outbox where user_id = $1", w.Anna.Id));
        Assert.True(await w.Db.Data.ScalarAsync<bool>("select next_sync_at > now() + interval '30 minutes' from google_calendar where user_id = $1 and is_own", Ct, w.Anna.Id));
    }

    [Fact]
    public async Task F6_an_update_with_the_own_calendar_gone_also_backs_off_but_one_missing_event_is_still_a_conflict()
    {
        await using var w = await StartAsync();
        var own = w.Google.OwnCalendarId("anna@example.com")!;
        var gone = await w.Make(w.Anna, "Event gone (example)", Tomorrow(9));
        await w.Round();
        w.Google.DeleteEventAtGoogle("anna@example.com", own, w.Google.EventsOf("anna@example.com", own).Single(e => e.Title == "Event gone (example)").Id);
        Assert.True((await w.Move(w.Anna, gone.Id, "Event gone v2 (example)", Tomorrow(10))).Ok);
        var entries = w.App.Services.GetRequiredService<EntryStore>();
        var writer = w.App.Services.GetRequiredService<GoogleWriter>();
        Assert.Equal((WriteResult.Conflict, "NotFound"), await writer.SendAsync((await entries.DueOutboxAsync(await w.Anna.AccountAsync(), 25, Ct)).Single(), Ct));      // the calendar is there: one event is missing, the read decides

        var other = await w.Make(w.Anna, "Calendar gone (example)", Tomorrow(11));
        await w.Round();                                                                                      // (reads the deletion, then sends the new one)
        Assert.Single(w.Google.EventsOf("anna@example.com", own), e => e.Title == "Calendar gone (example)");
        Assert.True((await w.Move(w.Anna, other.Id, "Calendar gone v2 (example)", Tomorrow(12))).Ok);
        w.Google.RemoveCalendarFromList("anna@example.com", own);
        Assert.Equal((WriteResult.OwnGone, "NotFound"), await writer.SendAsync((await entries.DueOutboxAsync(await w.Anna.AccountAsync(), 25, Ct)).Single(e => e.EntryId == other.Id), Ct));
    }

    [Fact]
    public async Task F7_a_full_read_asks_for_events_from_the_start_of_the_window_and_an_incremental_read_does_not()
    {
        await using var w = await StartAsync();
        w.Google.EventListQueries.Clear();
        await w.Sync(w.Anna);
        var full = w.Google.EventListQueries.ToList();
        Assert.NotEmpty(full);
        Assert.All(full, q => Assert.Contains("timeMin=", q));
        Assert.All(full, q => Assert.DoesNotContain("syncToken=", q));
        var min = DateTimeOffset.Parse(full[0].Split("timeMin=")[1].Split('&')[0], System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange((DateTimeOffset.UtcNow.AddDays(-7) - min).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(5));

        w.Google.EventListQueries.Clear();
        await w.Sync(w.Anna);                                                                                 // now with the sync tokens: Google refuses timeMin with them
        Assert.NotEmpty(w.Google.EventListQueries);
        Assert.All(w.Google.EventListQueries, q => { Assert.Contains("syncToken=", q); Assert.DoesNotContain("timeMin=", q); });
    }
}

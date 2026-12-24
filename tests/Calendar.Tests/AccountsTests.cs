using System.Net;
using System.Text.Json.Nodes;
using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// Several Google accounts of one person (ARCHITECTURE.md 13): each by itself, nothing to the wrong one, nothing lost or doubled when an entry moves between them or one is broken or disconnected. Anna has two accounts, Ben his own.
/// All names are made up.
/// </summary>
public class AccountsTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Anna = "anna@example.com", Job = "anna-job@example.com", Club = "club@group.calendar.example.com";

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public GoogleStandIn Google => App.Google;
        public T Svc<T>() where T : class, IService => App.Svc<T>();

        /// <summary>Everything is due at once; two rounds, so what one account's round left for another's is done too.</summary>
        public async Task Sync()
        {
            foreach (var table in new[] { "update google_calendar set next_sync_at = now()", "update outbox set next_try_at = now()", "update google_removal set next_try_at = now()" }) await Db.Data.ExecAsync(table, Ct);
            await App.Worker.RunOnceAsync(Ct);
            await Db.Data.ExecAsync("update google_calendar set next_sync_at = now()", Ct);
            await App.Worker.RunOnceAsync(Ct);
        }

        public async Task<IReadOnlyList<CalendarDto>> Cals(Person p) => (await p.Run(Svc<ReadCalendars>(), new None())).Value;
        public async Task<IReadOnlyList<EntryDto>> Mine(Person p) => (await p.Run(Svc<ReadEntries>(), new EntryRange(DateTimeOffset.UtcNow.AddDays(-1).ToString("o"), DateTimeOffset.UtcNow.AddDays(10).ToString("o")))).Value.Mine;
        public async Task<List<EntryDto>> Titled(Person p, string title) => [.. (await Mine(p)).Where(e => e.Title == title)];
        public async Task<GoogleAccountsView> Accounts(Person p) => (await p.Run(Svc<ReadGoogleAccounts>(), new None())).Value;
        public Task<long> Count(string sql, params object?[] args) => Db.Data.ScalarAsync<long>(sql, Ct, args);
        public Task<string> Google_(Guid calendar) => Db.Data.ScalarAsync<string>("select google_id from google_calendar where id = $1", Ct, calendar)!;
        public string[] There(string account, string calendar) => [.. Google.EventsOf(account, calendar).Select(e => e.Title)];
        public Task Break(Person p, string email) => Db.Data.ExecAsync("update outside_accounts set state = 'needs_reconnect' where user_id = $1 and account_label = $2", Ct, p.Id, email);
        public Task<Guid> OwnRow(Person p) => Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and is_own and not is_ai and not is_extra", Ct, p.Id);

        public async Task<EntryDto> Add(Person p, string title, int hour, Guid? calendar = null)
        {
            var start = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(hour), TimeSpan.Zero);
            var r = await p.Run(Svc<AddEntry>(), new AddEntryInput(title, start.ToString("o"), start.AddHours(1).ToString("o"), null, true, Calendar: calendar));
            Assert.True(r.Ok, r.Error?.Code);
            return r.Value;
        }

        public static MoveEntryInput Into(EntryDto e, Guid calendar, string? notify = null) =>
            new(e.Id, e.Title!, e.Start.ToString("o"), e.End.ToString("o"), e.AllDay, e.Busy, e.Kind, e.Location, e.Notes, e.Color, null, null, e.Reminders) { CalendarId = calendar, Notify = notify };

        /// <summary>Anna's second account, with another calendar the app made in it.</summary>
        public async Task<(Guid Account, Guid Calendar, string Google)> SecondAccountAsync()
        {
            Google.AddAccount(Job, "AnnaJob");
            Assert.Equal("ok", await Anna.ConnectAsync(Job));
            var account = (await Anna.AccountAsync(Job)).Id;
            var made = await Anna.Run(Svc<MakeCalendar>(), new NewCalendarInput("Job (example)", AccountId: account));
            Assert.True(made.Ok, made.Error?.Code);
            return (account, made.Value.Id, await Google_(made.Value.Id));
        }
    }

    /// <summary>A page as this person, in English.</summary>
    private static async Task<string> Page(Person p, string address)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Add("Cookie", p.Cookie);
        request.Headers.Add("Accept-Language", "en");
        return WebUtility.HtmlDecode(await (await p.Http.SendAsync(request)).Content.ReadAsStringAsync());
    }

    private static async Task<World> StartAsync(bool freePlan = true)
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        await app.Services.GetRequiredService<OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        foreach (var p in new[] { anna, ben }) Assert.Equal("ok", await p.ConnectAsync(freePlan: freePlan));
        return new World(db, app, anna, ben);
    }

    [Fact]
    public async Task Each_account_brings_its_own_calendars_and_nothing_is_freed_for_the_AI_by_itself()
    {
        await using var w = await StartAsync(freePlan: false);
        w.Google.AddAccount(Job, "AnnaJob");
        Assert.Equal("ok", await w.Anna.ConnectAsync(Job, freePlan: false));

        var cals = await w.Cals(w.Anna);
        Assert.Equal(Anna, Assert.Single(cals, c => c.IsOwn).Account);                          // "Plan" stays where it is, no second one is made
        Assert.Empty(w.Google.ByAppCalendars(Job));
        Assert.Equal(Job, Assert.Single(cals, c => c.Summary == Job).Account);
        Assert.Single(cals, c => c.Summary == "Family dates");                                  // both accounts see it: once
        Assert.Equal(0, await w.Count("select count(*) from google_calendar where user_id = $1 and (ai_visibility <> 'none' or ai_edit)", w.Anna.Id));
        var ai = (await w.Anna.RunVia(Via.Platform, w.Svc<ReadCalendars>(), new None())).Value;
        Assert.All(ai, c => { Assert.Null(c.Account); Assert.Equal("", c.Summary); });          // not freed: neither a name nor an address
    }

    [Fact]
    public async Task Nobody_else_can_see_use_or_remove_an_account_or_a_calendar_of_hers()
    {
        await using var w = await StartAsync();
        var job = await w.SecondAccountAsync();
        var twin = await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and twin", Ct, w.Anna.Id);
        var held = w.Google.RefreshTokens(Job).Single();
        var before = await w.Count("select count(*) from google_calendar where user_id = $1", w.Anna.Id);
        var writes = w.Google.Requests.Count(r => !r.StartsWith("GET", StringComparison.Ordinal));

        Assert.Equal("google.no_account", (await w.Ben.Run(w.Svc<DisconnectGoogle>(), new DisconnectGoogleInput(true) { AccountId = job.Account })).Error!.Code);
        Assert.Equal("google.no_account", (await w.Ben.Run(w.Svc<DisconnectGoogle>(), new DisconnectGoogleInput(true, Job))).Error!.Code);
        Assert.Equal("google.no_account", (await w.Ben.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("His (example)", AccountId: job.Account))).Error!.Code);
        Assert.Equal("google.no_account", (await w.Ben.Run(w.Svc<MakeAiCalendar>(), new MakeAiCalendarInput(job.Account))).Error!.Code);
        Assert.False((await w.Ben.Run(w.Svc<MakeOwnCalendarHere>(), job.Account)).Ok);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UseAccountForCalendar>(), twin)).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(job.Calendar, true, "all", null, null))).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<DeleteCalendar>(), job.Calendar)).Error!.Kind);
        Assert.All((await w.Accounts(w.Ben)).Accounts, a => Assert.Equal(w.Ben.Id, a.UserId));
        var page = new HttpRequestMessage(HttpMethod.Get, "/settings/google/disconnect?account=" + job.Account.ToString("D"));
        page.Headers.Add("Cookie", w.Ben.Cookie);
        Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Http.SendAsync(page)).StatusCode);
        Assert.NotEqual("ok", await w.Ben.ConnectAsync(Job));                                   // one Google account belongs to one person

        Assert.Equal(writes, w.Google.Requests.Count(r => !r.StartsWith("GET", StringComparison.Ordinal)));          // nothing of hers was written or deleted at Google
        Assert.Equal(before, await w.Count("select count(*) from google_calendar where user_id = $1", w.Anna.Id));
        Assert.Equal(2, await w.Count("select count(*) from outside_accounts where user_id = $1 and state = 'connected'", w.Anna.Id));
        Assert.Contains(held, w.Google.RefreshTokens(Job));                                      // her grant still stands (Google revokes by grant)
    }

    [Fact]
    public async Task An_entry_moved_to_another_account_is_made_there_first_and_removed_here_and_is_never_lost_or_doubled()
    {
        await using var w = await StartAsync();
        var job = await w.SecondAccountAsync();
        var entry = await w.Add(w.Anna, "Moves (example)", 9);
        await w.Sync();
        var plan = w.Google.ByAppCalendars(Anna).Single();
        Assert.Contains("Moves (example)", w.There(Anna, plan));

        // the account it moves to does not work: it stays where it was at Google, and waits
        await w.Break(w.Anna, Job);
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), World.Into(entry, job.Calendar))).Ok);
        await w.Sync();
        Assert.Contains("Moves (example)", w.There(Anna, plan));
        Assert.DoesNotContain("Moves (example)", w.There(Job, job.Google));
        Assert.Equal(job.Calendar, Assert.Single(await w.Titled(w.Anna, "Moves (example)")).CalendarId);
        Assert.Equal(1, (await w.Accounts(w.Anna)).Waiting[job.Account]);

        // now the account it left does not work: it is made in the new one, and the removal waits for the old one
        await w.Break(w.Anna, Anna);
        Assert.Equal("ok", await w.Anna.ConnectAsync(Job));
        await w.Sync();
        Assert.Contains("Moves (example)", w.There(Job, job.Google));
        Assert.Contains("Moves (example)", w.There(Anna, plan));
        Assert.Equal(1, await w.Count("select count(*) from google_removal where user_id = $1", w.Anna.Id));
        Assert.Single(await w.Titled(w.Anna, "Moves (example)"));

        Assert.Equal("ok", await w.Anna.ConnectAsync(Anna));
        await w.Sync();
        Assert.DoesNotContain("Moves (example)", w.There(Anna, plan));
        Assert.Single(w.There(Job, job.Google), t => t == "Moves (example)");
        Assert.Equal(job.Calendar, Assert.Single(await w.Titled(w.Anna, "Moves (example)")).CalendarId);
        Assert.Equal(0, await w.Count("select (select count(*) from outbox) + (select count(*) from google_removal)"));
    }

    [Fact]
    public async Task A_move_to_another_account_asks_about_the_guests_and_the_AI_never_makes_it()
    {
        await using var w = await StartAsync();
        var job = await w.SecondAccountAsync();
        var entry = await w.Add(w.Anna, "With guests (example)", 10);
        await w.Sync();
        var plan = w.Google.ByAppCalendars(Anna).Single();
        var id = await w.Db.Data.ScalarAsync<string>("select google_event_id from entry where id = $1", Ct, entry.Id);
        w.Google.SetField(Anna, plan, id!, "attendees", new JsonArray(new JsonObject { ["email"] = "guest@example.com" }));
        await w.Sync();

        Assert.False((await w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), World.Into(entry, job.Calendar))).Ok);
        Assert.Equal("entry.ask_guests", (await w.Anna.Run(w.Svc<MoveEntry>(), World.Into(entry, job.Calendar))).Error!.Code);
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), World.Into(entry, job.Calendar, "all"))).Ok);
        await w.Sync();
        var removal = Assert.Single(w.Google.Writes, x => x.Method == "DELETE" && x.Calendar == plan);
        Assert.Equal("all", removal.SendUpdates);
    }

    [Fact]
    public async Task Disconnecting_one_account_leaves_the_other_makes_nothing_a_second_time_and_a_reconnect_finds_the_calendars()
    {
        await using var w = await StartAsync();
        var job = await w.SecondAccountAsync();
        await w.Add(w.Anna, "Stays (example)", 9);
        await w.Add(w.Anna, "At work (example)", 11, job.Calendar);
        await w.Sync();
        var row = await w.OwnRow(w.Anna);
        var plan = w.Google.ByAppCalendars(Anna).Single();

        Assert.True((await w.Anna.DisconnectAsync(account: Anna)).Ok);
        await w.Sync();
        var accounts = await w.Accounts(w.Anna);
        Assert.Equal(Job, Assert.Single(accounts.Accounts).Label);
        Assert.Equal(Anna, accounts.OwnWas);                                                    // asked, not made
        Assert.Equal(new[] { job.Google }, w.Google.ByAppCalendars(Job));
        Assert.Single(await w.Titled(w.Anna, "Stays (example)"));
        Assert.Single(await w.Titled(w.Anna, "At work (example)"));
        Assert.Equal(0, w.Google.RefreshTokenCount(Anna));
        Assert.Equal(1, w.Google.RefreshTokenCount(Job));

        Assert.Equal("ok", await w.Anna.ConnectAsync(Anna));
        await w.Sync();
        Assert.Equal(row, await w.OwnRow(w.Anna));
        Assert.Null((await w.Accounts(w.Anna)).OwnWas);
        Assert.Equal(new[] { plan }, w.Google.ByAppCalendars(Anna));
        Assert.Single(await w.Titled(w.Anna, "Stays (example)"));
        Assert.Single(w.There(Anna, plan), t => t == "Stays (example)");
    }

    [Fact]
    public async Task The_own_calendar_is_made_in_another_account_only_by_the_button_and_the_AI_is_not_freed_there()
    {
        await using var w = await StartAsync();
        var job = await w.SecondAccountAsync();
        Assert.True((await w.Anna.DisconnectAsync(account: Anna)).Ok);
        await w.Sync();
        Assert.Equal(0, await w.Count("select count(*) from google_calendar where user_id = $1 and is_own and not is_extra", w.Anna.Id));

        var made = await w.Anna.Run(w.Svc<MakeOwnCalendarHere>(), job.Account);
        Assert.True(made.Ok, made.Error?.Code);
        Assert.Equal(2, w.Google.ByAppCalendars(Job).Length);
        Assert.Equal("none", await w.Db.Data.ScalarAsync<string>("select ai_visibility from google_calendar where id = $1", Ct, await w.OwnRow(w.Anna)));
        Assert.Null((await w.Accounts(w.Anna)).OwnWas);

        Assert.Equal("ok", await w.Anna.ConnectAsync(Anna));                                    // the old "Plan" is an ordinary calendar there now, not read
        Assert.Equal(1, await w.Count("select count(*) from google_calendar where user_id = $1 and is_own and not is_extra", w.Anna.Id));
    }

    [Fact]
    public async Task A_calendar_two_accounts_see_is_read_once_through_the_larger_right_and_choosing_the_other_frees_nothing()
    {
        await using var w = await StartAsync();
        w.Google.AddCalendar(Anna, Club, "Club (example)", "reader", "club@example.com");
        Assert.True((await w.Anna.Run(w.Svc<RefreshGoogleCalendars>(), new None())).Ok);
        w.Google.AddAccount(Job, "AnnaJob");
        w.Google.AddCalendar(Job, Club, "Club (example)", "writer", "club@example.com");
        Assert.Equal("ok", await w.Anna.ConnectAsync(Job));

        var club = Assert.Single(await w.Cals(w.Anna), c => c.Summary == "Club (example)");
        Assert.Equal(Job, club.Account);                                                        // writer before reader
        var twin = Assert.Single((await w.Accounts(w.Anna)).Twins, t => t.Calendar.Summary == "Club (example)");
        Assert.Equal((Anna, Job), (twin.Calendar.Account, twin.Through));
        Assert.True((await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(club.Id, true, "all", null, null))).Ok);
        var at = DateTimeOffset.UtcNow.Date.AddDays(2).AddHours(18);
        foreach (var account in new[] { Anna, Job }) w.Google.AddEvent(account, Club, "Practice (example)", at, at.AddHours(1));
        await w.Sync();
        Assert.Single(await w.Titled(w.Anna, "Practice (example)"));
        var file = await w.Anna.Run(w.Svc<ExportCalendar>(), new ExportInput(null, false, false, "Calendar"));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(System.Text.Encoding.UTF8.GetString(file.Value.Data), "SUMMARY:Practice"));          // once, in the file too

        Assert.True((await w.Anna.Run(w.Svc<UseAccountForCalendar>(), twin.Calendar.Id)).Ok);
        await w.Sync();
        var chosen = Assert.Single(await w.Cals(w.Anna), c => c.Summary == "Club (example)");
        Assert.Equal((club.Id, Anna, true, "none"), (chosen.Id, chosen.Account, chosen.Chosen, chosen.AiVisibility));          // the same calendar, the AI's switches off
        Assert.Single(await w.Titled(w.Anna, "Practice (example)"));

        // its account is disconnected: it goes on through the other one
        Assert.True((await w.Anna.DisconnectAsync(account: Anna)).Ok);
        await w.Sync();
        var left = Assert.Single(await w.Cals(w.Anna), c => c.Summary == "Club (example)");
        Assert.Equal((club.Id, Job, true, "none"), (left.Id, left.Account, left.Chosen, left.AiVisibility));
        Assert.Single(await w.Titled(w.Anna, "Practice (example)"));
    }

    [Fact]
    public async Task A_broken_account_stops_no_other_and_is_named()
    {
        await using var w = await StartAsync();
        var job = await w.SecondAccountAsync();
        var work = Assert.Single(await w.Cals(w.Anna), c => c.Summary == "Anna's work");
        Assert.True((await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(work.Id, true, null, null, null))).Ok);
        await w.Sync();
        await w.Add(w.Anna, "Never gets there (example)", 8, job.Calendar);
        w.Google.RevokeAll(Job);                                                                // Google takes the access back
        var at = DateTimeOffset.UtcNow.Date.AddDays(2).AddHours(12);
        w.Google.AddEvent(Anna, "work-anna@example.com", "Still read (example)", at, at.AddHours(1));
        await w.Sync();
        await w.Sync();

        var accounts = (await w.Accounts(w.Anna)).Accounts;
        Assert.Equal("needs_reconnect", accounts.Single(a => a.Label == Job).Status);
        Assert.Equal("connected", accounts.Single(a => a.Label == Anna).Status);
        Assert.Single(await w.Titled(w.Anna, "Still read (example)"));
        var health = (await w.Anna.Run(w.Svc<ReadSyncHealth>(), new None())).Value;
        Assert.Equal(Job, Assert.Single(health.Lost).Label);
        foreach (var address in new[] { "/changes", "/settings/google" })
        {
            var html = await Page(w.Anna, address);
            Assert.Contains(Job, html);
            Assert.DoesNotContain("Google is no longer connected", html);                       // never as if everything were lost
        }
    }

    [Fact]
    public async Task A_first_list_read_that_fails_is_not_tried_again_at_once()
    {
        await using var w = await StartAsync();
        await w.Db.Data.ExecAsync("delete from google_account where user_id = $1", Ct, w.Anna.Id);          // as right after a connect whose list was never read
        w.Google.SetDown(true);
        await w.App.Worker.RunOnceAsync(Ct);
        var asked = w.Google.Requests.Count(r => r.Contains("calendarList", StringComparison.Ordinal));
        await w.App.Worker.RunOnceAsync(Ct);
        Assert.Equal(asked, w.Google.Requests.Count(r => r.Contains("calendarList", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_slow_account_holds_up_no_other()
    {
        await using var w = await StartAsync();
        var job = await w.SecondAccountAsync();
        await w.Sync();
        using var release = new ManualResetEventSlim(false);
        w.Google.Slow = (Job, release);
        await w.Db.Data.ExecAsync("update google_calendar set next_sync_at = now(), synced_at = now() - interval '1 hour' where user_id = $1", Ct, w.Anna.Id);
        const string Read = "select count(*) from google_calendar where user_id = $1 and chosen and account_id = (select id from outside_accounts where account_label = $2) and synced_at > now() - interval '1 minute'";
        try
        {
            await w.App.Worker.TickAsync(Ct);
            for (var i = 0; i < 200 && await w.Count(Read, w.Anna.Id, Anna) == 0; i++) await Task.Delay(50, Ct);
            Assert.True(await w.Count(Read, w.Anna.Id, Anna) > 0, "the other account was not read while one hangs");
            Assert.Equal(0, await w.Count(Read, w.Anna.Id, Job));
        }
        finally { release.Set(); w.Google.Slow = null; }
        for (var i = 0; i < 200 && await w.Count(Read, w.Anna.Id, Job) == 0; i++) await Task.Delay(50, Ct);
        Assert.True(await w.Count(Read, w.Anna.Id, Job) > 0);
    }

    [Fact]
    public async Task A_file_read_into_a_calendar_of_the_second_account_is_written_there_and_taken_back_there()
    {
        await using var w = await StartAsync();
        var job = await w.SecondAccountAsync();
        var day = DateTimeOffset.UtcNow.Date.AddDays(3).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        var file = string.Join("\r\n", "BEGIN:VCALENDAR", "VERSION:2.0", "PRODID:-//Example//EN", "BEGIN:VEVENT", "UID:one@example.com", "SUMMARY:From a file (example)", $"DTSTART:{day}T100000Z", $"DTEND:{day}T110000Z", "END:VEVENT", "END:VCALENDAR", "");
        var preview = await w.Anna.Run(w.Svc<PreviewImport>(), new PreviewImportInput(job.Calendar, System.Text.Encoding.UTF8.GetBytes(file), "(no title)"));
        Assert.True(preview.Ok, preview.Error?.Code);
        var draft = w.App.Services.GetRequiredService<ImportDrafts>().Take(w.Anna.Id, preview.Value.Token)!;
        Assert.True((await w.Anna.Run(w.Svc<ImportStep>(), draft)).Ok);
        await w.Sync();
        Assert.Contains("From a file (example)", w.There(Job, job.Google));
        Assert.DoesNotContain("From a file (example)", w.There(Anna, w.Google.ByAppCalendars(Anna).Single()));

        var run = await w.Db.Data.ScalarAsync<Guid>("select id from import_run where user_id = $1", Ct, w.Anna.Id);
        Assert.True((await w.Anna.Run(w.Svc<UndoImport>(), new UndoImportInput(run))).Ok);
        await w.Sync();
        Assert.DoesNotContain("From a file (example)", w.There(Job, job.Google));
        Assert.Empty(await w.Titled(w.Anna, "From a file (example)"));
    }

    /// <summary>"Plan" of the first account is shared with the second: the second sees it as an ordinary calendar once the first is disconnected, and reads it there.</summary>
    private static async Task<(Guid Account, Guid Calendar, string Google, string Plan)> SharedPlanAsync(World w)
    {
        var plan = await w.Google_(await w.OwnRow(w.Anna));
        w.Google.AddAccount(Job, "AnnaJob");
        w.Google.Share(Anna, plan, Job);
        Assert.Equal("ok", await w.Anna.ConnectAsync(Job));
        var account = (await w.Anna.AccountAsync(Job)).Id;
        var made = await w.Anna.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Job (example)", AccountId: account));
        Assert.True(made.Ok, made.Error?.Code);
        return (account, made.Value.Id, await w.Google_(made.Value.Id), plan);
    }

    private static async Task ReadSharedAsync(World w, string google)
    {
        var view = await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and google_id = $2 and not twin", Ct, w.Anna.Id, google);
        Assert.True((await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(view, true, null, null, null))).Ok);
        await w.Sync();
    }

    [Fact]
    public async Task A_reconnect_takes_the_kept_entries_back_though_the_other_account_read_the_same_calendar_meanwhile()
    {
        await using var w = await StartAsync();
        var extra = (await w.App.Services.GetRequiredService<GoogleService>().MakeCalendarAsync(w.Anna.Id, null, "Sport (example)", null, "UTC", Ct)).Value;          // (the button is throttled)
        var sport = await w.Google_(extra);
        var job = await SharedPlanAsync(w);
        w.Google.Share(Anna, sport, Job);
        Assert.True((await w.Anna.Run(w.Svc<RefreshGoogleCalendars>(), new None())).Ok);
        await w.Add(w.Anna, "In Plan (example)", 9);
        await w.Add(w.Anna, "In Sport (example)", 11, extra);
        await w.Sync();
        var row = await w.OwnRow(w.Anna);

        Assert.True((await w.Anna.DisconnectAsync(account: Anna)).Ok);
        await ReadSharedAsync(w, job.Plan);
        await ReadSharedAsync(w, sport);
        Assert.Single(await w.Titled(w.Anna, "In Plan (example)"), e => !e.Foreign && e.CalendarId is null);

        Assert.Equal("ok", await w.Anna.ConnectAsync(Anna));
        await w.Sync();
        var plan = Assert.Single(await w.Titled(w.Anna, "In Plan (example)"));
        Assert.Equal((row, false), (plan.CalendarId!.Value, plan.Foreign));
        Assert.Equal(extra, Assert.Single(await w.Titled(w.Anna, "In Sport (example)")).CalendarId);
        Assert.Single(w.There(Anna, job.Plan), t => t == "In Plan (example)");
        Assert.Equal(Anna, Assert.Single(await w.Cals(w.Anna), c => c.Id == row).Account);
    }

    [Fact]
    public async Task A_removal_that_waits_is_still_made_after_a_reconnect_though_the_other_account_read_the_calendar()
    {
        await using var w = await StartAsync();
        var job = await SharedPlanAsync(w);
        var entry = await w.Add(w.Anna, "Moves away (example)", 9);
        await w.Sync();
        await w.Break(w.Anna, Job);
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), World.Into(entry, job.Calendar))).Ok);
        Assert.True((await w.Anna.DisconnectAsync(account: Anna)).Ok);
        Assert.Equal("ok", await w.Anna.ConnectAsync(Job));
        await ReadSharedAsync(w, job.Plan);
        Assert.Equal("ok", await w.Anna.ConnectAsync(Anna));
        await w.Sync();
        await w.Sync();
        Assert.DoesNotContain("Moves away (example)", w.There(Anna, job.Plan));
        Assert.Single(w.There(Job, job.Google), t => t == "Moves away (example)");
        Assert.Equal(job.Calendar, Assert.Single(await w.Titled(w.Anna, "Moves away (example)")).CalendarId);
    }

    /// <summary>An entry of "Plan" that moved to the second account, which does not work: it is still at Google only in the first one.</summary>
    private static async Task<(EntryDto Entry, Guid Calendar, string Google, string Plan)> StuckMoveAsync(World w)
    {
        var job = await w.SecondAccountAsync();
        var entry = await w.Add(w.Anna, "Waits (example)", 9);
        await w.Sync();
        await w.Break(w.Anna, Job);
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), World.Into(entry, job.Calendar))).Ok);
        await w.Sync();
        var plan = w.Google.ByAppCalendars(Anna).Single();
        Assert.Contains("Waits (example)", w.There(Anna, plan));
        return ((await w.Titled(w.Anna, "Waits (example)")).Single(), job.Calendar, job.Google, plan);
    }

    [Fact]
    public async Task Deleting_an_entry_that_never_reached_its_new_account_removes_it_from_the_old_one_at_once()
    {
        await using var w = await StartAsync();
        var stuck = await StuckMoveAsync(w);
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), stuck.Entry.Id)).Ok);
        await w.Sync();
        Assert.DoesNotContain("Waits (example)", w.There(Anna, stuck.Plan));
        Assert.Equal("ok", await w.Anna.ConnectAsync(Job));
        await w.Sync();
        Assert.DoesNotContain("Waits (example)", w.There(Job, stuck.Google));
        Assert.Empty(await w.Titled(w.Anna, "Waits (example)"));
        Assert.Equal(0, await w.Count("select (select count(*) from outbox) + (select count(*) from google_removal)"));
    }

    [Fact]
    public async Task A_change_of_an_entry_that_waits_for_its_new_account_reaches_the_event_in_the_old_one_so_it_never_stands_at_the_old_time()
    {
        await using var w = await StartAsync();
        var stuck = await StuckMoveAsync(w);
        var e = stuck.Entry;
        var later = e.Start.AddHours(5);
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), new MoveEntryInput(e.Id, "Waits, later (example)", later.ToString("o"), later.AddHours(1).ToString("o")))).Ok);
        await w.Sync();
        var old = Assert.Single(w.Google.EventsOf(Anna, stuck.Plan));
        Assert.Equal(("Waits, later (example)", later), (old.Title, old.Start));

        Assert.Equal("ok", await w.Anna.ConnectAsync(Job));
        await w.Sync();
        Assert.Empty(w.Google.EventsOf(Anna, stuck.Plan));
        var there = Assert.Single(w.Google.EventsOf(Job, stuck.Google));
        Assert.Equal(("Waits, later (example)", later), (there.Title, there.Start));
        Assert.Single(await w.Titled(w.Anna, "Waits, later (example)"));
    }

    [Fact]
    public async Task Making_the_own_calendar_here_finds_the_kept_one_and_makes_nothing_without_the_list()
    {
        await using var w = await StartAsync();
        await w.SecondAccountAsync();
        var plan = w.Google.ByAppCalendars(Anna).Single();
        Assert.True((await w.Anna.DisconnectAsync(account: Anna)).Ok);
        w.Google.ListsBeforeFailure = 1;          // the connect itself may ask; the read after it fails
        await w.Anna.ConnectAsync(Anna);
        var account = (await w.Anna.AccountAsync(Anna)).Id;

        var refused = await w.Anna.Run(w.Svc<MakeOwnCalendarHere>(), account);
        Assert.Equal("google.own_list", refused.Error?.Code);
        Assert.Equal(new[] { plan }, w.Google.ByAppCalendars(Anna));

        w.Google.ListsBeforeFailure = null;
        var made = await w.App.Services.GetRequiredService<GoogleService>().MakeOwnCalendarAsync(w.Anna.Id, account, "UTC", Ct);          // (the button itself is throttled)
        Assert.True(made.Ok, made.Error?.Code);
        Assert.Equal(new[] { plan }, w.Google.ByAppCalendars(Anna));
        Assert.Equal(plan, await w.Google_(await w.OwnRow(w.Anna)));
    }

    [Fact]
    public async Task A_read_that_was_overtaken_by_a_change_of_account_saves_nothing_of_the_old_one()
    {
        await using var w = await StartAsync();
        w.Google.AddCalendar(Anna, Club, "Club (example)", "reader", "club@example.com");
        Assert.True((await w.Anna.Run(w.Svc<RefreshGoogleCalendars>(), new None())).Ok);
        w.Google.AddAccount(Job, "AnnaJob");
        w.Google.AddCalendar(Job, Club, "Club (example)", "writer", "club@example.com");
        Assert.Equal("ok", await w.Anna.ConnectAsync(Job));
        var club = Assert.Single(await w.Cals(w.Anna), c => c.Summary == "Club (example)");
        Assert.True((await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(club.Id, true, null, null, null))).Ok);
        var twin = await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and google_id = $2 and twin", Ct, w.Anna.Id, Club);
        var done = false;
        w.Google.BeforeEvents = calendar =>
        {
            if (calendar != Club || done) return;
            done = true;
            Assert.True(w.App.Services.GetRequiredService<GoogleStore>().PickAsync(w.Anna.Id, twin, Ct).GetAwaiter().GetResult());
        };
        await w.Db.Data.ExecAsync("update google_calendar set next_sync_at = now() where id = $1", Ct, club.Id);
        await w.App.Worker.RunOnceAsync(Ct);
        Assert.True(done);
        Assert.Null(await w.Db.Data.ScalarAsync<string>("select sync_token from google_calendar where id = $1", Ct, club.Id));          // the job account's token is not kept for the other account
        Assert.Equal("needs_full", await w.Db.Data.ScalarAsync<string>("select sync_state from google_calendar where id = $1", Ct, club.Id));
    }

    [Fact]
    public async Task A_move_within_one_account_asks_about_the_guests_and_keeps_them_also_when_the_answer_is_lost()
    {
        await using var w = await StartAsync();
        var made = await w.Anna.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Sport (example)"));
        var sport = await w.Google_(made.Value.Id);
        var plan = w.Google.ByAppCalendars(Anna).First(c => c != sport);
        var entry = await w.Add(w.Anna, "With guests (example)", 10);
        await w.Sync();
        var id = await w.Db.Data.ScalarAsync<string>("select google_event_id from entry where id = $1", Ct, entry.Id);
        w.Google.SetField(Anna, plan, id!, "attendees", new JsonArray(new JsonObject { ["email"] = "guest@example.com" }));
        await w.Sync();

        Assert.Equal("entry.ask_guests", (await w.Anna.Run(w.Svc<MoveEntry>(), World.Into(entry, made.Value.Id))).Error?.Code);
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), World.Into(entry, made.Value.Id, "all"))).Ok);
        w.Google.LoseNextWriteAnswer();
        await w.Sync();
        await w.Sync();
        Assert.Empty(w.Google.EventsOf(Anna, plan));
        Assert.Equal("guest@example.com", w.Google.BodyOf(Anna, sport, id!)?["attendees"]?[0]?["email"]?.GetValue<string>());
        Assert.Single(w.Google.EventsOf(Anna, sport));
        Assert.Contains(w.Google.Writes, x => x.SendUpdates == "all" && x.Calendar == plan);
        Assert.Equal(made.Value.Id, Assert.Single(await w.Titled(w.Anna, "With guests (example)")).CalendarId);
        Assert.Equal(0, await w.Count("select count(*) from outbox"));
    }

    [Fact]
    public async Task A_move_there_and_back_of_an_event_made_at_Google_keeps_that_event_and_its_guests()
    {
        await using var w = await StartAsync();
        var made = await w.Anna.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Sport (example)"));
        var sport = await w.Google_(made.Value.Id);
        var plan = w.Google.ByAppCalendars(Anna).First(c => c != sport);
        var at = DateTimeOffset.UtcNow.Date.AddDays(2).AddHours(10);
        var id = w.Google.AddEvent(Anna, plan, "From the phone (example)", at, at.AddHours(1));
        w.Google.SetField(Anna, plan, id, "attendees", new JsonArray(new JsonObject { ["email"] = "guest@example.com" }));
        await w.Sync();
        var entry = Assert.Single(await w.Titled(w.Anna, "From the phone (example)"));
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), World.Into(entry, made.Value.Id, "none"))).Ok);
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), World.Into(entry, entry.CalendarId!.Value, "none"))).Ok);
        await w.Sync();
        Assert.Equal(0, await w.Count("select count(*) from outbox"));
        Assert.Equal(id, Assert.Single(w.Google.EventsOf(Anna, plan)).Id);
        Assert.Equal("guest@example.com", w.Google.BodyOf(Anna, plan, id)?["attendees"]?[0]?["email"]?.GetValue<string>());
        Assert.Empty(w.Google.EventsOf(Anna, sport));
    }

    [Fact]
    public async Task A_sync_notice_and_the_changes_name_the_account_only_when_there_are_several()
    {
        await using var w = await StartAsync();
        var job = await w.SecondAccountAsync();
        var hers = await w.Add(w.Anna, "Noted (example)", 9, job.Calendar);
        var his = await w.Add(w.Ben, "Noted (example)", 9);
        var entries = w.App.Services.GetRequiredService<EntryStore>();
        foreach (var (person, entry) in new[] { (w.Anna, hers), (w.Ben, his) }) await entries.AddNoticeAsync(person.Id, entry.Id, "refused", new { title = entry.Title }, Ct);
        Assert.Contains("Account: " + Job, await Page(w.Anna, "/"));
        Assert.Contains(Job, await Page(w.Anna, "/changes"));
        Assert.DoesNotContain("Account: ", await Page(w.Ben, "/"));
        Assert.DoesNotContain("ben@example.com", await Page(w.Ben, "/changes"));
    }

    [Fact]
    public async Task Five_accounts_are_the_most()
    {
        await using var w = await StartAsync();
        for (var i = 2; i <= GoogleStore.MaxAccounts; i++)
        {
            w.Google.AddAccount($"anna{i}@example.com", "Anna" + i);
            Assert.Equal("ok", await w.Anna.ConnectAsync($"anna{i}@example.com"));
        }
        var (_, sixth) = await w.Anna.PostConnectAsync();          // the start is refused already: nobody is sent to Google
        Assert.DoesNotContain("/standin/outside/google/auth", sixth);
        Assert.Equal(GoogleStore.MaxAccounts, (await w.Accounts(w.Anna)).Accounts.Count);
        var html = await Page(w.Anna, "/settings/google");
        Assert.Contains("Five accounts are connected", html);
        Assert.DoesNotContain("name=\"add\"", html);
    }

    [Fact]
    public async Task The_AI_disconnects_only_an_account_it_names_exactly()
    {
        await using var w = await StartAsync();
        await w.SecondAccountAsync();
        Task<Result<None>> Ask(string? account) => w.Anna.RunVia(Via.Platform, w.Svc<DisconnectGoogle>(), new DisconnectGoogleInput(false, account));
        Assert.Equal("google.which_account", (await Ask(null)).Error!.Code);
        Assert.Equal("google.no_account", (await Ask("anna-job")).Error!.Code);
        Assert.Equal(2, (await w.Accounts(w.Anna)).Accounts.Count);
        var done = await Ask(Job);
        Assert.True(done.Ok, done.Error?.Code);
        Assert.Equal(Anna, Assert.Single((await w.Accounts(w.Anna)).Accounts).Label);
    }

    /// <summary>The update of a filled database (DATA-02): from 1.0.0 and from dev, with a connected person, a disconnected one whose calendars are kept, and calendars left without a connection.</summary>
    [Theory]
    [InlineData("1.0.0", 16, 26)]
    [InlineData("dev", 34, 99)]
    public async Task The_update_to_several_accounts_keeps_what_there_is(string from, int lastApp, int lastAccounts)
    {
        await using var db = await TestDb.CreateAsync();
        var old = from == "1.0.0";
        static bool UpTo(Migration m, int last) => int.Parse(m.Id[(m.Id.IndexOf('/') + 1)..][..3], System.Globalization.CultureInfo.InvariantCulture) <= last;
        static MigrationSet Cut(MigrationSet set, int last) => MigrationSet.From(set.Name, [.. set.Scripts.Where(m => UpTo(m, last))]);
        await new Migrator(db.Data, [Cut(Base.Accounts.AccountsModule.Migrations, lastAccounts), Cut(Base.Web.BaseApp.Migrations, old ? 5 : 999), Cut(MigrationSet.FromAssembly(typeof(Program).Assembly, "app"), lastApp)]).RunAsync(Ct);

        Guid one = Guid.NewGuid(), two = Guid.NewGuid(), three = Guid.NewGuid(), plan = Guid.NewGuid(), kept = Guid.NewGuid();
        Task Sql(string sql, params object?[] args) => db.Data.ExecAsync(sql, Ct, args);
        foreach (var (id, name) in new[] { (one, "one"), (two, "two"), (three, "three") })
            await Sql("insert into users (id, name, password_hash, totp_secret, totp_confirmed, roles) values ($1, $2, 'x', 'x', true, '{member}')", id, name);
        await Sql("insert into outside_accounts (user_id, provider, account_label, scopes) values ($1, 'google', 'One@example.com', '')", one);
        const string Calendar = "insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, ai_visibility) values ($1, $2, $3, $3, 'owner', $4, true, $5)";
        await Sql(Calendar, Guid.NewGuid(), one, "one@example.com", false, "busy");
        await Sql(Calendar, plan, one, "plan-one@example.com", true, "all");
        await Sql("insert into google_state (user_id, calendars_synced_at) values ($1, now())", one);
        const string Entry = "insert into entry (id, user_id, calendar_id, origin, title, starts_at, ends_at, zone) values ($1, $2, $3, 'hand', 'Kept (example)', now(), now() + interval '1 hour', 'UTC')";
        await Sql(Entry, Guid.NewGuid(), one, plan);
        await Sql("insert into google_state (user_id, kept_own_calendar_id) values ($1, $2)", two, "Two@example.com\nplan-two@example.com");
        await Sql(Entry, kept, two, null);
        await Sql(Calendar, Guid.NewGuid(), three, "three@example.com", false, "none");
        if (!old)
        {
            await Sql("update google_state set kept_ai_calendar_id = $2, kept_extra_calendars = $3, kept_ids = $4::jsonb where user_id = $1", two, "two@example.com\nai-two@example.com",
                "{\"Account\":\"Two@example.com\",\"Calendars\":[{\"Id\":\"sport-two@example.com\",\"Name\":\"Sport\",\"Colour\":2,\"Shown\":true}]}", "{\"plan-two@example.com\":\"" + Guid.NewGuid().ToString("D") + "\"}");
            await Sql("update entry set kept_calendar = 'own', kept_at = now() where id = $1", kept);
            await Sql("insert into day_notice (user_id, kind, key) values ($1, 'google', 'lost')", one);
        }

        await new Migrator(db.Data, [Base.Accounts.AccountsModule.Migrations, Base.Web.BaseApp.Migrations, MigrationSet.FromAssembly(typeof(Program).Assembly, "app")]).RunAsync(Ct);

        Task<T?> One<T>(string sql, params object?[] args) => db.Data.ScalarAsync<T>(sql, Ct, args);
        var account = await One<Guid>("select id from outside_accounts where user_id = $1", one);
        Assert.Equal(2, await One<long>("select count(*) from google_calendar where user_id = $1 and account_id = $2 and not twin", one, account));
        Assert.Equal("all", await One<string>("select ai_visibility from google_calendar where id = $1", plan));                // what was chosen stays
        Assert.True(await One<bool>("select exists (select 1 from google_account where user_id = $1 and label = 'one@example.com' and account_id = $2)", one, account));
        Assert.Equal(1, await One<long>("select count(*) from entry where user_id = $1 and calendar_id = $2", one, plan));
        Assert.Equal("plan-two@example.com", await One<string>("select kept_own_calendar_id from google_account where user_id = $1 and label = 'two@example.com' and account_id is null", two));
        Assert.Equal(1, await One<long>("select count(*) from google_calendar where user_id = $1 and account_id is null", three));          // left for the connect that lists it
        Assert.Equal(0, await One<long>("select count(*) from google_state where own_left is not null"));
        Assert.Equal(0, await One<long>("select count(*) from google_calendar where ai_edit"));          // the update frees nothing for the AI
        if (old) return;
        Assert.Equal("plan-two@example.com", await One<string>("select kept_google_calendar from entry where id = $1", kept));
        Assert.Equal("ai-two@example.com", await One<string>("select kept_ai_calendar_id from google_account where user_id = $1", two));
        Assert.Equal("sport-two@example.com", await One<string>("select kept_extra_calendars -> 0 ->> 'Id' from google_account where user_id = $1", two));
        Assert.True(await One<bool>("select kept_ids ? 'plan-two@example.com' from google_account where user_id = $1", two));
        Assert.Equal(account.ToString(), await One<string>("select key from day_notice where user_id = $1", one));
    }
}

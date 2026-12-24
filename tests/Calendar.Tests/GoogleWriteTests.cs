using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Services;
using Calendar.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// Writing into a person's own Google calendars (ARCHITECTURE.md 2.2, rules A to I). Persons Anna and Ben at the stand-in for Google, which records every write and who was told. Anna's "work" calendar is her own (role owner, she is the data owner);
/// the others are not. Made-up names only.
/// </summary>
public partial class GoogleWriteTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Anna = "anna@example.com", Work = "work-anna@example.com";
    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public GoogleStandIn Google => App.Google;
        public T Svc<T>() where T : class, IService => App.Svc<T>();

        /// <summary>One round as the worker makes it: what waits is sent, then the calendars are read.</summary>
        public async Task Round(Person? p = null)
        {
            var who = p ?? Anna;
            await Db.Data.ExecAsync("update google_calendar set next_sync_at = now() where user_id = $1", Ct, who.Id);
            await Db.Data.ExecAsync("update outbox set next_try_at = now() where user_id = $1", Ct, who.Id);
            await App.Worker.SyncPersonAsync(who.Id, Ct, wait: true);
        }

        public Task<Guid> CalendarId(string googleId, Person? p = null) => Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and google_id = $2", Ct, (p ?? Anna).Id, googleId);

        /// <summary>Ticks a calendar (and sets what the AI may see and do there), then reads it.</summary>
        public async Task<Guid> Read(string googleId, string? aiSees = null, bool? aiEdit = null)
        {
            var id = await CalendarId(googleId);
            Ok(await Anna.Run(Svc<UpdateCalendar>(), new CalendarChoiceInput(id, true, aiSees, null, null, null, aiEdit)));
            await Round();
            return id;
        }

        public async Task<List<EntryDto>> Entries(Person? p = null) =>
            [.. Ok(await (p ?? Anna).Run(Svc<ReadEntries>(), new EntryRange(DateTimeOffset.UtcNow.AddDays(-6).ToString("o"), DateTimeOffset.UtcNow.AddDays(35).ToString("o")))).Mine];

        public async Task<EntryDto> Entry(string title) => (await Entries()).Where(e => e.Title == title).OrderBy(e => e.Start).First();

        public List<GoogleStandIn.Write> Writes(string calendar) => [.. Google.Writes.Where(w => w.Calendar == calendar)];

        public Task<List<string>> Notices() => Db.Data.QueryAsync("select kind from sync_notice where user_id = $1 order by created_at", r => r.GetString(0), Ct, Anna.Id);
        public Task<long> Waiting() => Db.Data.ScalarAsync<long>("select count(*) from outbox where user_id = $1", Ct, Anna.Id);
    }

    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        await app.Services.GetRequiredService<Base.Accounts.OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        foreach (var p in new[] { anna, ben }) Assert.Equal("ok", await p.ConnectAsync());
        return new World(db, app, anna, ben);
    }

    // ---------- made-up events ----------

    private static DateTimeOffset At(int days, int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(days).AddHours(hour), TimeSpan.Zero);
    private static string Iso(DateTimeOffset t) => t.ToString("o");
    private static JsonObject Moment(DateTimeOffset t, string zone = "UTC") => new() { ["dateTime"] = t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), ["timeZone"] = zone };

    private static JsonObject Event(string title, int days = 1, int hour = 10) => new() { ["summary"] = title, ["start"] = Moment(At(days, hour)), ["end"] = Moment(At(days, hour + 1)) };

    private static JsonArray Guests(int n) => new([.. Enumerable.Range(1, n).Select(i => (JsonNode)new JsonObject { ["email"] = $"guest{i}@example.com", ["responseStatus"] = "accepted" })]);

    /// <summary>Everything a change must leave as it is.</summary>
    private static JsonObject Rich(string title, int guests = 0)
    {
        var e = Event(title);
        e["description"] = "Bring the notes (example)";
        e["location"] = "Room 2 (example)";
        e["visibility"] = "private";
        e["attachments"] = new JsonArray(new JsonObject { ["fileUrl"] = "https://files.example.com/plan.pdf", ["title"] = "plan.pdf" });
        e["conferenceData"] = new JsonObject { ["conferenceId"] = "abc-defg", ["entryPoints"] = new JsonArray(new JsonObject { ["uri"] = "https://meet.example.com/abc" }) };
        e["extendedProperties"] = new JsonObject { ["private"] = new JsonObject { ["other"] = "keep me" }, ["shared"] = new JsonObject { ["k"] = "v" } };
        e["somethingNew"] = new JsonObject { ["a"] = 1 };
        if (guests > 0) e["attendees"] = Guests(guests);
        return e;
    }

    private static string Add(World w, JsonObject body, string calendar = Work)
    {
        var before = w.Google.StoredIds(Anna, calendar);
        w.Google.AddRawEvent(Anna, calendar, body);
        return w.Google.StoredIds(Anna, calendar).Except(before).Single();
    }

    private static MoveEntryInput Change(EntryDto e, string? title = null, DateTimeOffset? start = null, DateTimeOffset? end = null, bool? allDay = null, string? notify = null, string? location = null, string? notes = null) =>
        new(e.Id, title ?? e.Title!, Iso(start ?? e.Start), Iso(end ?? (start is { } s ? s + (e.End - e.Start) : e.End)), allDay ?? e.AllDay, e.Busy, e.Kind, location ?? e.Location, notes ?? e.Notes, e.Color, null, null, e.Reminders) { Notify = notify };

    // ---------- rule A: whose calendar ----------

    [Fact]
    public async Task Only_calendars_the_person_owns_can_be_written_and_no_call_reaches_another()
    {
        await using var w = await StartAsync();
        w.Google.AddSharedOwnerCalendar(Anna, "partner@group.example.com", "Partner (example)", "");          // role owner, somebody else's data
        w.Google.AddCalendar(Anna, "other@example.com", "Other person (example)", "owner");                    // another person's primary calendar: no data owner named
        w.Google.AddCalendar(Anna, "club@group.example.com", "Club (example)", "writer", "club@example.com");
        Ok(await w.Anna.Run(w.Svc<RefreshGoogleCalendars>(), new None()));
        string[] notOwned = ["family-dates@example.com", "partner@group.example.com", "other@example.com", "club@group.example.com"];
        foreach (var c in notOwned) Add(w, Event("Theirs " + c), c);
        Add(w, Event("Mine (example)"));
        foreach (var c in notOwned) await w.Read(c);
        await w.Read(Work, "all", aiEdit: true);

        var cals = Ok(await w.Anna.Run(w.Svc<ReadCalendars>(), new None()));
        Assert.Equal([await w.CalendarId(Work)], cals.Where(c => c.Editable).Select(c => c.Id));
        foreach (var c in notOwned)
        {
            var id = await w.CalendarId(c);
            var entry = (await w.Entries()).Single(e => e.CalendarId == id && e.Title == "Theirs " + c);
            Assert.True(entry.Readonly);
            // the switches cannot be given to such a calendar
            Ok(await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(id, null, "all", null, null, true, true)));
            Assert.False(await w.Db.Data.ScalarAsync<bool>("select ai_edit from google_calendar where id = $1", Ct, id));
            foreach (var via in new[] { Via.Browser, Via.Platform })
            {
                Assert.False((via == Via.Browser ? await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, "Taken over")) : await w.Anna.RunVia(via, w.Svc<MoveEntry>(), Change(entry, "Taken over"))).Ok);
                Assert.False((via == Via.Browser ? await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id) : await w.Anna.RunVia(via, w.Svc<DeleteEntry>(), entry.Id)).Ok);
                var add = new AddEntryInput("Intruder (example)", Iso(At(2, 9)), Iso(At(2, 10)), Calendar: id);
                Assert.False((via == Via.Browser ? await w.Anna.Run(w.Svc<AddEntry>(), add) : await w.Anna.RunVia(via, w.Svc<AddEntry>(), add)).Ok);
            }
            // a write that got into the queue anyway is refused by the writer
            await w.Db.Data.ExecAsync("insert into outbox (entry_id, user_id, op, google) values ($1, $2, 'delete', '{\"kind\":\"delete\",\"by\":\"person\"}')", Ct, entry.Id, w.Anna.Id);
            var (result, _) = await w.App.Services.GetRequiredService<GoogleWriter>().SendAsync(new OutboxRow(entry.Id, w.Anna.Id, "delete", 0, Google: "{\"kind\":\"delete\",\"by\":\"person\"}"), Ct);
            Assert.Equal(WriteResult.Refused, result);
            await w.Db.Data.ExecAsync("delete from outbox where entry_id = $1", Ct, entry.Id);
            Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<MoveEntry>(), Change(entry, "Bens"))).Error!.Kind);
        }
        await w.Round();
        foreach (var c in notOwned) Assert.Empty(w.Writes(c));
        Assert.DoesNotContain(w.Google.Requests, r => r.Contains("/events") && !r.StartsWith("GET", StringComparison.Ordinal) && notOwned.Any(c => r.Contains(c, StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_connection_made_before_the_write_right_keeps_reading_and_is_offered_to_connect_again()
    {
        await using var w = await StartAsync();
        Add(w, Event("Read only for now (example)"));
        await w.Read(Work);
        await w.Db.Data.ExecAsync("update outside_accounts set scopes = $2 where user_id = $1", Ct, w.Anna.Id, $"{GoogleScopes.CalendarList} {GoogleScopes.EventsRead} {GoogleScopes.AppCreated}");
        await w.Round();

        var entry = await w.Entry("Read only for now (example)");
        Assert.True(entry.Readonly);
        var cal = Ok(await w.Anna.Run(w.Svc<ReadCalendars>(), new None())).Single(c => c.Id == entry.CalendarId);
        Assert.True(cal is { Owned: true, MayWrite: false, Editable: false });
        Assert.Equal("entry.read_only", (await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, "Changed"))).Error!.Code);
        Assert.Equal("google.reconnect_to_edit", (await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("New (example)", Iso(At(2, 9)), Iso(At(2, 10)), Calendar: entry.CalendarId))).Error!.Code);
        foreach (var url in new[] { "/settings/google", "/entries/" + entry.Id.ToString("D") })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", w.Anna.Cookie);
            var html = await (await w.Anna.Http.SendAsync(request)).Content.ReadAsStringAsync();
            Assert.Contains("/outside/google/connect", html);
        }
        Assert.Empty(w.Writes(Work));
    }

    // ---------- rules C and E: which entries ----------

    public static TheoryData<string, string> NotTheirs() => new()
    {
        { "invitation", """{"organizer":{"email":"host@example.com"}}""" },
        { "birthday", """{"eventType":"birthday"}""" },
        { "out of office", """{"eventType":"outOfOffice"}""" },
        { "focus time", """{"eventType":"focusTime"}""" },
        { "working location", """{"eventType":"workingLocation"}""" },
        { "from a mail", """{"eventType":"fromGmail"}""" },
        { "a new kind", """{"eventType":"somethingElse"}""" },
        { "locked", """{"locked":true}""" },
        { "private copy", """{"privateCopy":true}""" },
    };

    [Theory, MemberData(nameof(NotTheirs))]
    public async Task An_entry_that_is_not_the_persons_to_change_is_only_read(string what, string extra)
    {
        await using var w = await StartAsync();
        var body = Event(what);
        foreach (var (key, value) in JsonNode.Parse(extra)!.AsObject()) body[key] = value!.DeepClone();
        Add(w, body);
        await w.Read(Work, "all", aiEdit: true);

        var entry = await w.Entry(what);
        Assert.True(entry.Readonly);
        foreach (var run in new Func<Task<Result<EntryDto>>>[] { () => w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, "Changed")), () => w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), Change(entry, "Changed")) })
            Assert.StartsWith("entry.fixed_", (await run()).Error!.Code);
        Assert.StartsWith("entry.fixed_", (await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id)).Error!.Code);
        Assert.StartsWith("entry.fixed_", (await w.Anna.RunVia(Via.Platform, w.Svc<DeleteEntry>(), entry.Id)).Error!.Code);
        Assert.StartsWith("entry.fixed_", (await w.Anna.Run(w.Svc<DeleteAsked>(), new DeleteAskedInput(entry.Id, "none"))).Error!.Code);
        await w.Round();
        Assert.Empty(w.Writes(Work));
    }

    [Fact]
    public async Task The_writer_asks_Google_again_and_refuses_what_changed_hands_since()
    {
        await using var w = await StartAsync();
        var id = Add(w, Event("Was mine (example)"));
        await w.Read(Work);
        var entry = await w.Entry("Was mine (example)");
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, "Mine no more"))).Ok);
        // guests appear at Google before the change is sent, without a new version the app could see
        var raw = w.Google.Raw(Anna, Work, id)!;
        var etag = raw["etag"]!.GetValue<string>();
        w.Google.SetField(Anna, Work, id, "attendees", Guests(2));
        await w.Db.Data.ExecAsync("update entry set google_etag = $2 where id = $1", Ct, entry.Id, w.Google.Raw(Anna, Work, id)!["etag"]!.GetValue<string>());
        Assert.NotEqual(etag, w.Google.Raw(Anna, Work, id)!["etag"]!.GetValue<string>());
        await w.Round();
        Assert.Empty(w.Writes(Work));
        Assert.Equal(["guests"], await w.Notices());
        Assert.Equal("Was mine (example)", (await w.Entry("Was mine (example)")).Title);          // shown as Google has it
    }

    [Fact]
    public async Task With_guests_the_person_is_asked_and_the_answer_is_what_Google_gets()
    {
        await using var w = await StartAsync();
        var id = Add(w, Rich("Board (example)", guests: 3));
        await w.Read(Work, "all", aiEdit: true);
        var entry = await w.Entry("Board (example)");
        Assert.Equal(3, entry.Guests);
        Assert.False(entry.Readonly);
        // only the number is kept, never who
        foreach (var table in new[] { "entry", "entry_change", "outbox", "sync_notice" })
            Assert.False(await w.Db.Data.ScalarAsync<bool>($"select exists (select 1 from {table} t where t::text like '%guest1@example.com%')", Ct));

        // no answer, no write
        foreach (var change in new[] { Change(entry, "Board moved (example)"), Change(entry, start: entry.Start.AddHours(1)), Change(entry, location: "Room 9 (example)") })
            Assert.Equal("entry.ask_guests", (await w.Anna.Run(w.Svc<MoveEntry>(), change)).Error!.Code);
        Assert.Equal("entry.ask_guests", (await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id)).Error!.Code);
        Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, "Board moved (example)", notify: "some"))).Error!.Kind);
        // the AI and another caller never, also where the AI may write
        Assert.Equal("entry.has_guests", (await w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), Change(entry, "AI title", notify: "none"))).Error!.Code);
        Assert.Equal("entry.has_guests", (await w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), Change(entry, notes: "AI note"))).Error!.Code);
        Assert.Equal("entry.has_guests", (await w.Anna.RunVia(Via.Platform, w.Svc<DeleteEntry>(), entry.Id)).Error!.Code);
        Assert.Equal("entry.has_guests", (await w.Anna.RunVia(Via.Platform, w.Svc<DeleteAsked>(), new DeleteAskedInput(entry.Id, "all"))).Error!.Code);
        await w.Round();
        Assert.Empty(w.Writes(Work));

        // a note is no news for the guests: sent silently
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, notes: "New note (example)"))).Ok);
        await w.Round();
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(await w.Entry("Board (example)"), start: entry.Start.AddHours(1), notify: "all"))).Ok);
        await w.Round();
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(await w.Entry("Board (example)"), "Board still (example)", notify: "none"))).Ok);
        await w.Round();
        var patches = w.Writes(Work);
        Assert.Equal(["none", "all", "none"], patches.Select(p => p.SendUpdates));
        Assert.Equal([["description"], ["end", "start"], ["summary"]], patches.Select(p => p.Body!.Select(x => x.Key).Order(StringComparer.Ordinal).ToArray()));          // only what changed
        Assert.All(patches, p => { Assert.Equal("PATCH", p.Method); Assert.NotNull(p.IfMatch); });

        var now = w.Google.Raw(Anna, Work, id)!;
        foreach (var kept in new[] { "attendees", "attachments", "conferenceData", "extendedProperties", "somethingNew", "visibility" })
            Assert.Equal(Rich("x", 3)[kept]!.ToJsonString(), now[kept]!.ToJsonString());

        // deleting asks too, and taking it back asks again
        entry = await w.Entry("Board still (example)");
        Assert.True((await w.Anna.Run(w.Svc<DeleteAsked>(), new DeleteAskedInput(entry.Id, "all"))).Ok);
        await w.Round();
        Assert.Equal(("DELETE", "all"), (w.Writes(Work)[^1].Method, w.Writes(Work)[^1].SendUpdates));
        Assert.Equal("entry.ask_guests", (await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(entry.Id, null))).Error!.Code);
        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(entry.Id, null) { Notify = "none" })).Ok);
        await w.Round();
        Assert.Equal("none", w.Writes(Work)[^1].SendUpdates);
        Assert.Equal("confirmed", w.Google.Raw(Anna, Work, id)!["status"]!.GetValue<string>());
        Assert.Equal(3, w.Google.Raw(Anna, Work, id)!["attendees"]!.AsArray().Count);
        Assert.Empty(await w.Notices());
    }

    [Fact]
    public async Task A_change_of_time_of_all_day_and_back_leaves_everything_else_and_is_taken_back()
    {
        await using var w = await StartAsync();
        var id = Add(w, Rich("Workshop (example)"));
        await w.Read(Work);
        var entry = await w.Entry("Workshop (example)");
        var day = new DateTimeOffset(DateTimeOffset.UtcNow.Date.AddDays(3), TimeSpan.Zero);
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, start: day.AddHours(-1), end: day.AddHours(23), allDay: true))).Ok);          // midnight in the person's zone, one day
        await w.Round();
        var now = w.Google.Raw(Anna, Work, id)!;
        Assert.NotNull(now["start"]!["date"]);
        Assert.Null(now["start"]!["dateTime"]);
        foreach (var kept in new[] { "attachments", "conferenceData", "extendedProperties", "somethingNew", "visibility" })
            Assert.Equal(Rich("x")[kept]!.ToJsonString(), now[kept]!.ToJsonString());
        Assert.Equal("Bring the notes (example)", now["description"]!.GetValue<string>());

        var change = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items[0].Lines[0];
        Assert.True((await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(change.Id))).Ok);
        await w.Round();
        now = w.Google.Raw(Anna, Work, id)!;
        Assert.Equal(Moment(At(1, 10))["dateTime"]!.GetValue<string>(), now["start"]!["dateTime"]!.GetValue<string>());
        Assert.Null(now["start"]!["date"]);
        Assert.All(w.Writes(Work), p => Assert.Equal("none", p.SendUpdates));
        Assert.Empty(await w.Notices());
    }

    [Fact]
    public async Task A_newer_version_at_Google_wins_and_ours_is_kept_in_a_notice()
    {
        await using var w = await StartAsync();
        var id = Add(w, Event("Both (example)"));
        await w.Read(Work);
        var entry = await w.Entry("Both (example)");
        w.Google.EditEvent(Anna, Work, id, "Phone wins (example)");          // not read yet: the change here is made on the old version
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, "Here (example)"))).Ok);
        await w.Round();
        Assert.Equal("Phone wins (example)", w.Google.Raw(Anna, Work, id)!["summary"]!.GetValue<string>());
        Assert.Equal(["google_won"], await w.Notices());
        var lost = await w.Db.Data.ScalarAsync<string>("select lost->>'title' from sync_notice where user_id = $1", Ct, w.Anna.Id);
        Assert.Equal("Here (example)", lost);
        Assert.Equal(0, await w.Waiting());
        Assert.Equal("Phone wins (example)", (await w.Entry("Phone wins (example)")).Title);

        // the same for a delete: what is newer at Google is not deleted
        entry = await w.Entry("Phone wins (example)");
        w.Google.EditEvent(Anna, Work, id, "Kept (example)");
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id)).Ok);
        await w.Round();
        Assert.Equal("confirmed", w.Google.Raw(Anna, Work, id)!["status"]!.GetValue<string>());
        Assert.Equal("Kept (example)", (await w.Entry("Kept (example)")).Title);
    }

    [Fact]
    public async Task A_change_at_Google_between_the_read_and_the_write_is_answered_412_and_nothing_is_overwritten()
    {
        await using var w = await StartAsync();
        var id = Add(w, Event("Race (example)"));
        await w.Read(Work);
        foreach (var delete in new[] { false, true })
        {
            var entry = (await w.Entries()).Single(e => e.GoogleSeries is null && (e.Title == "Race (example)" || e.Title == "changed meanwhile (example)"));
            if (delete) Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id)).Ok);
            else Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, "Here (example)"))).Ok);
            w.Google.ChangeBeforeNextWrite = true;
            await w.Round();
            Assert.Equal("changed meanwhile (example)", w.Google.Raw(Anna, Work, id)!["summary"]!.GetValue<string>());
            Assert.Equal("confirmed", w.Google.Raw(Anna, Work, id)!["status"]!.GetValue<string>());
            Assert.NotNull(w.Writes(Work)[^1].IfMatch);
            Assert.Equal(0, await w.Waiting());
            Assert.Contains(await w.Entries(), e => e.Title == "changed meanwhile (example)");
        }
        Assert.Equal(["google_won", "google_won"], await w.Notices());
    }

    [Fact]
    public async Task A_delete_is_taken_back_also_when_Google_no_longer_confirms_the_event()
    {
        await using var w = await StartAsync();
        var id = Add(w, Rich("Gone (example)"));
        await w.Read(Work);
        var entry = await w.Entry("Gone (example)");
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id)).Ok);
        await w.Round();
        Assert.Equal("cancelled", w.Google.Raw(Anna, Work, id)!["status"]!.GetValue<string>());
        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(entry.Id, null))).Ok);
        await w.Round();
        Assert.Equal("confirmed", w.Google.Raw(Anna, Work, id)!["status"]!.GetValue<string>());
        Assert.Equal("keep me", w.Google.Raw(Anna, Work, id)!["extendedProperties"]!["private"]!["other"]!.GetValue<string>());
        Assert.Empty(await w.Notices());

        entry = await w.Entry("Gone (example)");
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id)).Ok);
        await w.Round();
        w.Google.RefuseRestore = true;
        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(entry.Id, null))).Ok);
        await w.Round();
        Assert.Equal(["remade"], await w.Notices());
        var again = await w.Entry("Gone (example)");
        Assert.Equal(entry.Id, again.Id);
        Assert.Equal("Room 2 (example)", again.Location);
        Assert.Single(w.Google.Listed(Anna, Work), e => e["summary"]!.GetValue<string>() == "Gone (example)");
    }

    [Fact]
    public async Task A_new_entry_goes_into_the_chosen_calendar_once_and_is_taken_back()
    {
        await using var w = await StartAsync();
        var work = await w.Read(Work);
        var made = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Fresh (example)", Iso(At(2, 9)), Iso(At(2, 10)), Location: "Hall (example)", Calendar: work)));
        Assert.False(made.Readonly);
        w.Google.LoseNextWriteAnswer();
        await w.Round();
        await w.Round();
        var there = Assert.Single(w.Google.Listed(Anna, Work), e => e["summary"]!.GetValue<string>() == "Fresh (example)");
        Assert.Equal("Hall (example)", there["location"]!.GetValue<string>());
        Assert.All(w.Writes(Work), p => Assert.Equal("none", p.SendUpdates));
        Assert.Single(await w.Entries(), e => e.Title == "Fresh (example)");

        var created = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items[0].Lines[0];
        Assert.True((await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(created.Id))).Ok);
        await w.Round();
        Assert.DoesNotContain(w.Google.Listed(Anna, Work), e => e["summary"]!.GetValue<string>() == "Fresh (example)");
        Assert.DoesNotContain(await w.Entries(), e => e.Title == "Fresh (example)");
    }

    // ---------- rule F: repeats ----------

    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    /// <summary>A date <paramref name="days"/> from today at a local time of Berlin.</summary>
    private static DateTimeOffset Local(int days, int hour) => Calendar.Planner.DayPlanner.ToInstant(DateOnly.FromDateTime(DateTime.UtcNow).AddDays(days), new TimeOnly(hour, 0), Berlin);
    private static string Wall(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, Berlin).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string Series(World w, string title, string rule, bool allDay = false, int guests = 0, bool attached = false)
    {
        JsonObject Day(int d) => new() { ["date"] = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(d).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        var body = new JsonObject
        {
            ["summary"] = title, ["start"] = allDay ? Day(1) : Moment(Local(1, 18), "Europe/Berlin"), ["end"] = allDay ? Day(2) : Moment(Local(1, 19), "Europe/Berlin"),
            ["recurrence"] = new JsonArray("RRULE:" + rule),
        };
        if (guests > 0) body["attendees"] = Guests(guests);
        if (guests > 0 || attached)
        {
            body["attachments"] = Rich("x")["attachments"]!.DeepClone();
            body["conferenceData"] = Rich("x")["conferenceData"]!.DeepClone();
            body["somethingNew"] = Rich("x")["somethingNew"]!.DeepClone();
        }
        return Add(w, body);
    }

    private static List<DateTimeOffset> Starts(World w, string title) =>
        [.. w.Google.Listed(Anna, Work).Where(e => e["summary"]!.GetValue<string>() == title)
            .Select(e => DateTimeOffset.Parse((e["start"]!["dateTime"] ?? e["start"]!["date"])!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)).Order()];

    private static EntryInput Values(EntryDto e, string? title = null, DateTimeOffset? start = null, string? recur = null) =>
        new(title ?? e.Title!, Iso(start ?? e.Start), Iso((start ?? e.Start) + (e.End - e.Start)), e.AllDay, e.Busy, e.Kind, e.Location, e.Notes, e.Color, recur, null, e.Reminders);

    private static async Task<List<EntryDto>> Dates(World w, string title) => [.. (await w.Entries()).Where(e => e.Title == title).OrderBy(e => e.Start)];

    [Fact]
    public async Task One_date_of_a_series_is_changed_and_deleted_alone()
    {
        await using var w = await StartAsync();
        var master = Series(w, "Choir (example)", "FREQ=WEEKLY");
        await w.Read(Work);
        var dates = await Dates(w, "Choir (example)");
        Assert.True(dates.Count >= 4);
        Assert.All(dates, d => { Assert.False(d.Readonly); Assert.Equal(master, d.GoogleSeries); });

        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(dates[1], "Choir special (example)"))).Ok);
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), dates[2].Id)).Ok);
        await w.Round();
        Assert.Equal(dates.Count - 2, Starts(w, "Choir (example)").Count(s => s <= dates[^1].Start));
        Assert.Single(Starts(w, "Choir special (example)"));
        Assert.DoesNotContain(dates[2].Start, Starts(w, "Choir (example)"));
        Assert.All(w.Writes(Work), p => Assert.Contains("_", p.Event!));          // the instance, not the series
    }

    [Fact]
    public async Task A_new_repeat_for_all_keeps_the_series_time_also_from_a_date_that_was_moved()
    {
        await using var w = await StartAsync();
        Series(w, "Dance (example)", "FREQ=WEEKLY");
        await w.Read(Work);
        var one = (await Dates(w, "Dance (example)"))[1];
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(one, start: one.Start.AddHours(-2)))).Ok);
        await w.Round();
        var moved = (await Dates(w, "Dance (example)"))[1];
        Assert.Equal("16:00", Wall(moved.Start));
        var facts = Ok(await w.Anna.Run(w.Svc<ReadSeries>(), moved.Id));
        Assert.True(facts is { Exact: true, Changed: true });          // the sheet says that changed dates can be lost

        Assert.True((await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(moved.Id, "all", Values(moved, recur: "FREQ=WEEKLY;INTERVAL=2"), KeepRepeat: false))).Ok);
        Assert.All(Starts(w, "Dance (example)").Where(s => s != moved.Start), s => Assert.Equal("18:00", Wall(s)));
    }

    [Theory]
    [InlineData("FREQ=WEEKLY")]
    [InlineData("FREQ=WEEKLY;COUNT=30")]
    public async Task All_dates_keep_their_local_time_over_the_change_to_summer_time_and_are_taken_back(string rule)
    {
        await using var w = await StartAsync();
        var master = Series(w, "Run (example)", rule);
        await w.Read(Work);
        var dates = await Dates(w, "Run (example)");
        var rich = w.Google.Raw(Anna, Work, master)!.ToJsonString();

        Assert.True((await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(dates[1].Id, "all", Values(dates[1], "Morning run (example)", dates[1].Start.AddHours(-11)), KeepRepeat: true))).Ok);
        var after = Starts(w, "Morning run (example)");
        Assert.True(after.Count >= 20);
        Assert.All(after, s => Assert.Equal("07:00", Wall(s)));                  // also after the last Sunday of March
        Assert.True(after.Select(s => TimeZoneInfo.ConvertTime(s, Berlin).Offset).Distinct().Count() > 1);          // the 200 days listed hold a change of the clocks
        Assert.Empty(Starts(w, "Run (example)"));
        Assert.All(await Dates(w, "Morning run (example)"), d => Assert.Equal("07:00", Wall(d.Start)));

        var line = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items[0].Lines[0];
        Assert.Equal("all", line.Scope);
        Assert.True((await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(line.Id))).Ok);
        await w.Round();
        Assert.All(Starts(w, "Run (example)"), s => Assert.Equal("18:00", Wall(s)));
        Assert.NotEmpty(await Dates(w, "Run (example)"));
        Assert.Equal("calendar.already_undone", (await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(line.Id))).Error!.Code);
        Assert.All(w.Writes(Work), p => Assert.Equal("none", p.SendUpdates));
    }

    [Theory]
    [InlineData("FREQ=WEEKLY", false)]
    [InlineData("FREQ=WEEKLY;COUNT=10", false)]
    [InlineData("FREQ=WEEKLY;UNTIL=UNTIL", false)]
    [InlineData("FREQ=DAILY;COUNT=20", true)]
    public async Task This_and_all_following_ends_the_old_series_and_begins_a_new_one_once_also_after_a_crash(string rule, bool allDay)
    {
        await using var w = await StartAsync();
        rule = rule.Replace("UNTIL=UNTIL", "UNTIL=" + DateTime.UtcNow.AddDays(70).ToString("yyyyMMdd", CultureInfo.InvariantCulture) + (allDay ? "" : "T230000Z"), StringComparison.Ordinal);
        var master = Series(w, "Team (example)", rule, allDay);
        await w.Read(Work);
        var dates = await Dates(w, "Team (example)");
        var all = Starts(w, "Team (example)");
        var from = dates[2];
        var before = all.Count(s => s < from.Start);

        w.Google.LoseNextWriteAnswer();          // the first of the two calls is made and its answer lost
        Assert.True((await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(from.Id, "following", Values(from, "New team (example)"), KeepRepeat: true))).Ok);
        Assert.Equal(1, await w.Waiting());
        w.Google.LoseNextWriteAnswer();          // and then the second
        await w.Round();
        await w.Round();
        await w.Round();
        Assert.Equal(0, await w.Waiting());
        Assert.Equal(all.Take(before), Starts(w, "Team (example)"));
        Assert.Equal(all.Skip(before), Starts(w, "New team (example)"));
        Assert.Equal(2, w.Google.StoredIds(Anna, Work).Count(i => i != "" && w.Google.Raw(Anna, Work, i)!["recurrence"] is not null));
        Assert.Empty(await w.Notices());
        Assert.Equal(before, (await Dates(w, "Team (example)")).Count);

        var line = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items[0].Lines[0];
        Assert.True((await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(line.Id))).Ok);
        await w.Round();
        Assert.Equal(all, Starts(w, "Team (example)"));
        Assert.Empty(Starts(w, "New team (example)"));
    }

    [Fact]
    public async Task Deleting_following_or_all_dates_is_taken_back()
    {
        await using var w = await StartAsync();
        Series(w, "Swim (example)", "FREQ=WEEKLY");
        await w.Read(Work);
        var all = Starts(w, "Swim (example)");
        var dates = await Dates(w, "Swim (example)");
        foreach (var scope in new[] { "following", "all" })
        {
            var at = (await Dates(w, "Swim (example)"))[1];
            Assert.True((await w.Anna.Run(w.Svc<DeleteSeries>(), new SeriesDeleteInput(at.Id, scope))).Ok);
            Assert.Equal(scope == "all" ? 0 : 1, Starts(w, "Swim (example)").Count);
            Assert.Equal(scope == "all" ? 0 : 1, (await Dates(w, "Swim (example)")).Count);
            Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(at.Id, null))).Ok);
            await w.Round();
            await w.Round();
            Assert.Equal(all, Starts(w, "Swim (example)"));
            Assert.Equal(dates.Count, (await Dates(w, "Swim (example)")).Count);
        }
    }

    [Fact]
    public async Task A_rule_the_app_cannot_read_exactly_is_never_rewritten_and_guests_stop_this_and_following()
    {
        await using var w = await StartAsync();
        Series(w, "Odd (example)", "FREQ=MONTHLY;BYDAY=MO,TU,WE,TH,FR;BYSETPOS=-1");
        Series(w, "Guests (example)", "FREQ=WEEKLY", guests: 3);
        Series(w, "Papers (example)", "FREQ=WEEKLY", attached: true);
        await w.Read(Work);
        var papers = (await Dates(w, "Papers (example)"))[1];
        Assert.Equal("entry.series_extras", (await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(papers.Id, "following", Values(papers, "Without (example)"), true))).Error!.Code);
        var guests = (await Dates(w, "Guests (example)"))[1];
        var writes = w.Writes(Work).Count;
        Assert.Equal("entry.series_guests", (await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(guests.Id, "following", Values(guests, "Without (example)"), true, Notify: "all"))).Error!.Code);
        Assert.Equal("entry.ask_guests", (await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(guests.Id, "all", Values(guests, "Renamed (example)"), true))).Error!.Code);
        Assert.Equal("entry.ask_guests", (await w.Anna.Run(w.Svc<DeleteSeries>(), new SeriesDeleteInput(guests.Id, "all"))).Error!.Code);
        Assert.False((await w.Anna.RunVia(Via.Platform, w.Svc<ChangeSeries>(), new SeriesChangeInput(guests.Id, "all", Values(guests, "AI (example)"), true, Notify: "none"))).Ok);
        Assert.False((await w.Anna.RunVia(Via.Platform, w.Svc<DeleteSeries>(), new SeriesDeleteInput(guests.Id, "all", Notify: "none"))).Ok);
        Assert.Equal(writes, w.Writes(Work).Count);
        Assert.True((await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(guests.Id, "all", Values(guests, "Renamed (example)"), true, Notify: "all"))).Ok);
        Assert.Equal("all", w.Writes(Work)[^1].SendUpdates);
        Assert.All(w.Google.Listed(Anna, Work).Where(e => e["summary"]!.GetValue<string>() == "Renamed (example)"), e =>
        {
            Assert.Equal(3, e["attendees"]!.AsArray().Count);
            foreach (var kept in new[] { "attachments", "conferenceData", "somethingNew" }) Assert.Equal(Rich("x")[kept]!.ToJsonString(), e[kept]!.ToJsonString());
        });

        var odd = (await w.Entries()).FirstOrDefault(e => e.Title == "Odd (example)");
        if (odd is not null)
        {
            var facts = await w.Anna.Run(w.Svc<ReadSeries>(), odd.Id);
            Assert.False(facts.Ok && facts.Value.Exact);
            Assert.Equal("entry.series_rule", (await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(odd.Id, "all", Values(odd, "No (example)"), true))).Error!.Code);
            Assert.Equal("entry.series_rule", (await w.Anna.Run(w.Svc<DeleteSeries>(), new SeriesDeleteInput(odd.Id, "following"))).Error!.Code);
        }
    }

    // ---------- the AI and the planner ----------

    [Fact]
    public async Task The_ai_writes_only_where_the_person_allows_it_and_only_while_it_may_see_everything()
    {
        await using var w = await StartAsync();
        Add(w, Event("Lunch (example)"));
        var work = await w.Read(Work, "all");
        var entry = await w.Entry("Lunch (example)");
        var add = new AddEntryInput("AI adds (example)", Iso(At(2, 9)), Iso(At(2, 10)), Calendar: work);
        Task<Result<EntryDto>> Move() => w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), Change(entry, "AI moves (example)"));
        async Task<bool> MayEdit() => Ok(await w.Anna.RunVia(Via.Platform, w.Svc<ReadCalendars>(), new None())).Single(c => c.Id == work).AiMayEdit;

        // off
        Assert.False(await MayEdit());
        Assert.Equal("calendar.not_free", (await Move()).Error!.Code);
        Assert.Equal("calendar.not_free", (await w.Anna.RunVia(Via.Platform, w.Svc<DeleteEntry>(), entry.Id)).Error!.Code);
        Assert.Equal("calendar.not_free", (await w.Anna.RunVia(Via.Platform, w.Svc<AddEntry>(), add)).Error!.Code);
        // on: the person alone switches it
        Assert.Null(typeof(UpdateCalendar).GetCustomAttributes(typeof(ToolAttribute), false).FirstOrDefault());
        Ok(await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(work, null, null, null, null, null, true)));
        Assert.True(await MayEdit());
        Assert.True((await Move()).Ok);
        var added = Ok(await w.Anna.RunVia(Via.Platform, w.Svc<AddEntry>(), add));
        await w.Round();
        Assert.Contains(w.Google.Listed(Anna, Work), e => e["summary"]!.GetValue<string>() == "AI adds (example)");
        Assert.True((await w.Anna.Run(w.Svc<UndoAddEntry>(), added.Id)).Ok);
        await w.Round();
        // turning down what the AI may see turns the right off, and turning it up again does not give it back
        Ok(await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(work, null, "busy", null, null)));
        Assert.False(await MayEdit());
        Ok(await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(work, null, "all", null, null)));
        Assert.False(await MayEdit());
        Assert.Equal("calendar.not_free", (await Move()).Error!.Code);
        // and it cannot be on without "everything"
        Ok(await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(work, null, "none", null, null, null, true)));
        Assert.False(await w.Db.Data.ScalarAsync<bool>("select ai_edit from google_calendar where id = $1", Ct, work));
    }

    [Fact]
    public async Task A_queued_change_of_the_ai_is_refused_when_the_person_takes_the_right_back_before_it_is_sent()
    {
        await using var w = await StartAsync();
        Add(w, Event("Lunch (example)"));
        var work = await w.Read(Work, "all", aiEdit: true);
        var entry = await w.Entry("Lunch (example)");
        Assert.True((await w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), Change(entry, "AI (example)"))).Ok);
        Ok(await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(work, null, null, null, null, null, false)));
        await w.Round();
        Assert.Empty(w.Writes(Work));
        Assert.Equal(["refused"], await w.Notices());
    }

    [Fact]
    public async Task A_calendar_the_person_made_takes_the_ai_only_with_the_switch_and_Plan_stays_as_it_was()
    {
        await using var w = await StartAsync();
        var sport = Ok(await w.Anna.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Sport (example)"))).Id;
        var mine = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Swim (example)", Iso(At(2, 9)), Iso(At(2, 10)), Calendar: sport)));
        var plan = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("In plan (example)", Iso(At(2, 11)), Iso(At(2, 12)))));
        Ok(await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(sport, null, "all", null, null)));          // it may see the calendar; that is not writing it
        Assert.Equal("calendar.not_free", (await w.Anna.RunVia(Via.Platform, w.Svc<DeleteEntry>(), mine.Id)).Error!.Code);
        Assert.Equal("calendar.not_free", (await w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), Change(mine, "AI (example)"))).Error!.Code);
        Assert.True((await w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), Change(plan, "AI in plan (example)"))).Ok);
        Ok(await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(sport, null, "all", null, null, null, true)));
        Assert.True((await w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), Change(mine, "AI (example)"))).Ok);
    }

    [Fact]
    public async Task The_planner_writes_into_Plan_only_and_an_app_key_reaches_no_entry_at_Google()
    {
        await using var w = await StartAsync();
        Add(w, Event("Meeting (example)", 1, 10));
        await w.Read(Work, "all", aiEdit: true);
        var entry = await w.Entry("Meeting (example)");
        Ok(await w.Anna.Run(w.Svc<AddRoutine>(), new("Walk (example)", null, 30, "day", 1, 127, "09:00", "20:00")));
        Ok(await w.Anna.Run(w.Svc<PlanNow>(), new None()));
        await w.Round();
        var plan = w.Google.OwnCalendarId(Anna)!;
        Assert.NotEmpty(w.Writes(plan));
        Assert.All(w.Google.Writes, x => Assert.Equal(plan, x.Calendar));

        // another app's key can send tasks and dates of its own, never touch an entry of a calendar
        var key = Ok(await w.Anna.Run(w.Svc<AddAppKey>(), new("notes", null))).Key;
        var http = w.App.Http();
        foreach (var (method, path) in new[] { (HttpMethod.Delete, "/api/v1/dates/" + entry.Id), (HttpMethod.Delete, "/api/v1/dates/" + entry.Id.ToString("N")) })
        {
            var request = new HttpRequestMessage(method, path);
            request.Headers.Add("Authorization", "Bearer " + key);
            Assert.Equal(HttpStatusCode.NotFound, (await http.SendAsync(request)).StatusCode);
        }
        foreach (var path in new[] { "/api/tools/move_entry", "/api/entries/" + entry.Id })
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json") };
            request.Headers.Add("Authorization", "Bearer " + key);
            Assert.False((await http.SendAsync(request)).IsSuccessStatusCode);
        }
        await w.Round();
        Assert.Empty(w.Writes(Work));
        Assert.Equal("Meeting (example)", (await w.Entry("Meeting (example)")).Title);
    }

    // ---------- the app's own calendars: the same three choices ----------

    [Fact]
    public async Task A_series_of_the_apps_own_calendar_splits_once_after_a_crash_and_is_taken_back()
    {
        await using var w = await StartAsync();
        var made = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Yoga (example)", Iso(Local(1, 7)), Iso(Local(1, 8)), Recur: "FREQ=WEEKLY;COUNT=5")));
        await w.Round();
        var plan = w.Google.OwnCalendarId(Anna)!;
        var dates = await Dates(w, "Yoga (example)");
        var third = dates[2];
        var date = third.OccurrenceDate!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        Assert.True((await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(made.Id, "following", Values(third, "Pilates (example)"), true, date))).Ok == true);
        // the worker's round inside the service sent both; again with a lost answer between them
        var fourth = (await Dates(w, "Pilates (example)"))[1];
        w.Google.LoseNextWriteAnswer();
        Assert.True((await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(fourth.Id, "following", Values(fourth, "Stretch (example)"), true, fourth.OccurrenceDate!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))).Ok);
        await w.Round();
        await w.Round();
        Assert.Equal(0, await w.Waiting());
        Assert.Equal((2, 1, 2), ((await Dates(w, "Yoga (example)")).Count, (await Dates(w, "Pilates (example)")).Count, (await Dates(w, "Stretch (example)")).Count));
        Assert.Equal(3, w.Google.StoredIds(Anna, plan).Count);

        var line = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items.SelectMany(i => i.Lines).First(l => l.Action == "change");
        Assert.True((await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(line.Id))).Ok);
        await w.Round();
        Assert.Equal((2, 3, 0), ((await Dates(w, "Yoga (example)")).Count, (await Dates(w, "Pilates (example)")).Count, (await Dates(w, "Stretch (example)")).Count));

        // and delete this and all following, taken back by the toast
        var from = (await Dates(w, "Pilates (example)"))[1];
        Assert.True((await w.Anna.Run(w.Svc<DeleteSeries>(), new SeriesDeleteInput(from.Id, "following", from.OccurrenceDate!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))).Ok);
        Assert.Single(await Dates(w, "Pilates (example)"));
        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(from.Id, null))).Ok);
        Assert.Equal(3, (await Dates(w, "Pilates (example)")).Count);
    }

    // ---------- the pages ----------

    private static async Task<(HttpStatusCode Status, string Html)> Send(World w, string url, params (string Name, string Value)[] fields)
    {
        var values = fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)).Append(new("_token", await w.Anna.FormTokenAsync())).ToList();
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(values) };
        request.Headers.Add("Cookie", w.Anna.Cookie);
        request.Headers.Add("Origin", TestApp.Origin);
        var response = await w.Anna.Http.SendAsync(request);
        return (response.StatusCode, System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    private static async Task<string> Page(World w, string url)
    {
        var (status, html) = await SettingsPageTests.GetAsync(w.Anna, url);
        Assert.Equal(HttpStatusCode.OK, status);
        return System.Net.WebUtility.HtmlDecode(html);
    }

    private static (string, string)[] Sheet(EntryDto e, string title, string scope, params (string, string)[] more) =>
    [
        ("title", title), ("date", DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(e.Start, Berlin).DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)), ("start", Wall(e.Start)), ("end", Wall(e.End)),
        ("busy", "1"), ("kind", "event"), ("repeat", "weekly"), ("every", "2"), ("unit", "week"), ("scope", scope), .. more,
    ];

    [Fact]
    public async Task A_save_Google_has_moved_past_is_refused_and_keeps_what_was_typed()
    {
        await using var w = await StartAsync();
        var there = Add(w, Event("Single (example)", 3));
        await w.Read(Work, "all");
        var entry = await w.Entry("Single (example)");
        w.Google.EditEvent(Anna, Work, there, "Changed there (example)");          // not read yet
        var (status, html) = await Send(w, "/entries/" + entry.Id, Sheet(entry, "Typed here (example)", "", ("place", "Room (example)")));          // the sheet posts "weekly": the single event would become a series
        Assert.NotEqual(HttpStatusCode.SeeOther, status);
        Assert.Contains("value=\"Typed here (example)\"", html);
        Assert.Contains("value=\"Room (example)\"", html);
    }

    [Fact]
    public async Task The_pages_offer_the_three_choices_ask_about_guests_and_take_back()
    {
        await using var w = await StartAsync();
        Series(w, "Plain (example)", "FREQ=WEEKLY");
        Series(w, "Board (example)", "FREQ=WEEKLY", guests: 3);
        var invited = Event("Invited (example)", 2);
        invited["organizer"] = new JsonObject { ["email"] = "host@example.com" };
        Add(w, invited);
        var work = await w.Read(Work, "all");
        var plain = (await Dates(w, "Plain (example)"))[1];
        var board = (await Dates(w, "Board (example)"))[1];

        // the sheet asks nothing when it is opened
        var sheet = await Page(w, "/entries/" + plain.Id);
        Assert.DoesNotContain("name=\"scope\"", sheet);
        var shown = await Page(w, "/entries/" + (await w.Entry("Invited (example)")).Id);
        Assert.DoesNotContain("name=\"title\"", shown);
        Assert.Contains("name=\"calendar\"", await Page(w, "/entries/new"));

        // saving a change of the title of all dates with guests: asked first, then sent as answered
        var before = w.Writes(Work).Count;
        var (status, html) = await Send(w, "/entries/" + board.Id, Sheet(board, "Board renamed (example)", "all"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("name=\"notify\"", html);
        Assert.Contains("value=\"Board renamed (example)\"", html);
        Assert.Equal(before, w.Writes(Work).Count);
        (status, _) = await Send(w, "/entries/" + board.Id, Sheet(board, "Board renamed (example)", "all", ("notify", "none")));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        Assert.Equal("none", w.Writes(Work)[^1].SendUpdates);

        // a changed date of a series is asked about, with all three choices and the typed values kept
        (status, html) = await Send(w, "/entries/" + plain.Id, Sheet(plain, "Plain once (example)", ""));
        Assert.Equal(HttpStatusCode.OK, status);
        foreach (var scope in new[] { "this", "following", "all" }) Assert.Contains($"value=\"{scope}\"", html);
        Assert.Contains("value=\"Plain once (example)\"", html);
        Assert.DoesNotContain("name=\"notify\"", html);
        // a changed repeat is the series': "only this date" is not offered, even when it was posted
        (status, html) = await Send(w, "/entries/" + plain.Id, Sheet(plain, "Plain (example)", "this", ("repeat", "daily")));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.DoesNotContain("value=\"this\"", html);
        Assert.Contains("value=\"following\"", html);
        // only this date, then this and all following
        (status, _) = await Send(w, "/entries/" + plain.Id, Sheet(plain, "Plain once (example)", "this"));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        await w.Round();
        Assert.Single(await Dates(w, "Plain once (example)"));
        var third = (await Dates(w, "Plain (example)"))[2];
        (status, _) = await Send(w, "/entries/" + third.Id, Sheet(third, "Plain later (example)", "following"));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        Assert.NotEmpty(await Dates(w, "Plain later (example)"));

        // delete: the question, the two answers, and the toast's undo asks again
        var one = (await Dates(w, "Board renamed (example)"))[2];
        var question = await Page(w, "/entries/" + one.Id + "/delete");
        Assert.Contains("name=\"notify\"", question);
        (status, _) = await Send(w, "/entries/" + one.Id + "/delete", ("scope", "this"), ("notify", "all"));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        await w.Round();
        Assert.Equal(("DELETE", "all"), (w.Writes(Work)[^1].Method, w.Writes(Work)[^1].SendUpdates));
        (status, html) = await Send(w, "/entries/" + one.Id + "/undo");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("name=\"notify\"", html);
        var change = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items[0].Lines[0];
        (status, html) = await Send(w, "/changes", ("do", "undo"), ("id", change.Id.ToString(CultureInfo.InvariantCulture)), ("planner", "0"), ("next", "/changes"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("name=\"notify\"", html);
        (status, _) = await Send(w, "/entries/" + one.Id + "/undo", ("notify", "none"));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        await w.Round();
        Assert.Equal("none", w.Writes(Work)[^1].SendUpdates);
        Assert.Contains(await Dates(w, "Board renamed (example)"), d => d.Start == one.Start);

        // without guests the delete page has the three buttons
        var last = (await Dates(w, "Plain (example)"))[1];
        var three = await Page(w, "/entries/" + last.Id + "/delete");
        foreach (var scope in new[] { "this", "following", "all" }) Assert.Contains($"value=\"{scope}\"", three);
        (status, _) = await Send(w, "/entries/" + last.Id + "/delete", ("scope", "following"));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        Assert.Single(await Dates(w, "Plain (example)"));

        // the calendar's two switches
        var settings = await Page(w, "/settings/calendars/" + work);
        Assert.Contains("name=\"appEdit\"", settings);
        Assert.Contains("name=\"aiEdit\"", settings);
        (status, _) = await Send(w, "/settings/calendars/" + work + "/ai", ("seenVisibility", "all"), ("seenEdit", "0"), ("aiVisibility", "all"), ("aiEdit", "1"));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        Assert.Equal((true, true), await Switches());
        (status, _) = await Send(w, "/settings/calendars/" + work, ("read", "1"), ("shown", "1"), ("share", "off"));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        Assert.Equal((false, false), await Switches());          // without "edit in the app" the AI has no right either
        async Task<(bool, bool)> Switches() => (await w.Db.Data.ScalarAsync<bool>("select app_edit from google_calendar where id = $1", Ct, work), await w.Db.Data.ScalarAsync<bool>("select ai_edit from google_calendar where id = $1", Ct, work));
        var off = (await w.Entries()).First(e => e.Title == "Board renamed (example)");
        Assert.True(off.Readonly);
    }

    // ---------- pure rules ----------

    [Fact]
    public void Ownership_needs_the_role_and_the_data()
    {
        static GoogleCalendarInfo C(string role, bool primary, string? owner) => new("x@example.com", "x", role, primary, DataOwner: owner);
        Assert.True(C("owner", true, null).OwnedBy("anna@example.com"));
        Assert.True(C("owner", false, "Anna@example.com").OwnedBy("anna@example.com"));
        Assert.False(C("owner", false, "ben@example.com").OwnedBy("anna@example.com"));
        Assert.False(C("owner", false, null).OwnedBy("anna@example.com"));
        Assert.False(C("owner", false, "anna@example.com").OwnedBy(null));
        foreach (var role in new[] { "writer", "reader", "freeBusyReader", "writerWithoutPrivateAccess", "none" }) Assert.False(C(role, false, "anna@example.com").OwnedBy("anna@example.com"));
    }

    [Theory]
    [InlineData("FREQ=DAILY", true)]
    [InlineData("FREQ=WEEKLY;BYDAY=MO", true)]
    [InlineData("FREQ=MONTHLY;BYDAY=2MO", true)]
    [InlineData("FREQ=YEARLY", true)]
    [InlineData("FREQ=YEARLY;BYDAY=MO", false)]
    [InlineData("FREQ=WEEKLY;BYDAY=TU", false)]          // the start is a Monday: the rule does not name it
    [InlineData("FREQ=MONTHLY;BYSETPOS=1", false)]
    [InlineData("FREQ=HOURLY", false)]
    public void Only_rules_the_app_reads_as_Google_does_are_rewritten(string rule, bool exact)
    {
        var monday = new DateTimeOffset(2027, 3, 8, 17, 0, 0, TimeSpan.Zero);
        Assert.Equal(exact, Recurrence.Exact(rule, monday, false, "Europe/Berlin"));
    }

    [Fact]
    public void A_split_keeps_the_end_of_the_rule()
    {
        var start = new DateTimeOffset(2027, 3, 8, 17, 0, 0, TimeSpan.Zero);
        var at = new DateOnly(2027, 3, 29);
        Assert.Equal(("FREQ=WEEKLY;UNTIL=20270328", "FREQ=WEEKLY;COUNT=7"), Recurrence.Split("FREQ=WEEKLY;COUNT=10", start, false, "Europe/Berlin", at));
        Assert.Equal(("FREQ=WEEKLY;UNTIL=20270328", "FREQ=WEEKLY;UNTIL=20270601"), Recurrence.Split("FREQ=WEEKLY;UNTIL=20270601", start, false, "Europe/Berlin", at));
        Assert.Null(Recurrence.Split("FREQ=WEEKLY;COUNT=10", start, false, "Europe/Berlin", new DateOnly(2027, 3, 8)));
    }
}

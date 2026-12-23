using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Services;
using Calendar.Views;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>The person's calendars (ARCHITECTURE.md 3.9): colour, hidden from view, more calendars of their own. Persons Anna (A) and Ben (B), the stand-in for Google, made-up names only.</summary>
public class CalendarsTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public GoogleStandIn Google => App.Google;
        public T Svc<T>() where T : class, IService => App.Svc<T>();
        public async Task Sync(Person p) { await Db.Data.ExecAsync("update google_calendar set next_sync_at = now() where user_id = $1", Ct, p.Id); await App.Worker.RunOnceAsync(Ct); }
        public async Task<IReadOnlyList<CalendarDto>> Calendars(Person p) => Ok(await p.Run(Svc<ReadCalendars>(), new None()));
        public async Task<string> Html(Person p, string url)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", p.Cookie);
            var response = await p.Http.SendAsync(request);
            Assert.True(response.IsSuccessStatusCode, url + ": " + (int)response.StatusCode);
            return System.Net.WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        }
        public Task<Guid> CalendarId(Person p, string googleId) => Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and google_id = $2", Ct, p.Id, googleId);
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

    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static DateTimeOffset At(int days, int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(days).AddHours(hour), TimeSpan.Zero);
    private static EntryRange Range() => new(At(0, 0).ToString("o"), At(7, 0).ToString("o"));

    // Google's own calendar colours (the 24 of the classic list)
    private static readonly string[] Palette =
    [
        "#ac725e", "#d06b64", "#f83a22", "#fa573c", "#ff7537", "#ffad46", "#42d692", "#16a765", "#7bd148", "#b3dc6c", "#fbe983", "#fad165",
        "#92e1c0", "#9fe1e7", "#9fc6e7", "#4986e7", "#9a9cff", "#b99aff", "#c2c2c2", "#cabdbf", "#cca6ac", "#f691b2", "#cd74e6", "#a47ae2",
    ];

    [Fact]
    public void A_google_colour_becomes_the_nearest_category_colour()
    {
        Assert.Equal(8, CalendarColours.Nearest("#d50000"));          // red: coral
        Assert.Equal(0, CalendarColours.Nearest("#4986e7"));          // blue
        Assert.Equal(2, CalendarColours.Nearest("#16a765"));          // green
        Assert.Equal(6, CalendarColours.Nearest("#8e24aa"));          // purple
        Assert.Equal(1, CalendarColours.Nearest("#fad165"));          // amber
        foreach (var hex in Palette)
        {
            var cat = CalendarColours.Nearest(hex);
            Assert.InRange(cat!.Value, 0, 9);
            Assert.Equal(cat, CalendarColours.Nearest(hex.ToUpperInvariant()));          // stable
        }
        // neighbours in Google's palette do not all land on one colour
        for (var i = 0; i + 4 <= Palette.Length; i++) Assert.True(Palette.Skip(i).Take(4).Select(CalendarColours.Nearest).Distinct().Count() > 1, "one colour for " + Palette[i]);
        Assert.True(Palette.Select(CalendarColours.Nearest).Distinct().Count() >= 8);
        Assert.Null(CalendarColours.Nearest(null));
        Assert.Null(CalendarColours.Nearest("red"));
        Assert.Null(CalendarColours.Nearest("#12345g"));
        Assert.Equal(4, CalendarColours.Of(4, "#d50000"));          // the person's choice wins
        Assert.Equal(8, CalendarColours.Of(null, "#d50000"));
    }

    [Fact]
    public async Task An_entry_has_its_calendars_colour_until_one_is_chosen_and_B_cannot_change_As()
    {
        await using var w = await StartAsync();
        var family = await w.CalendarId(w.Anna, "family-dates@example.com");
        Ok(await w.Anna.Run(w.Svc<ChooseCalendar>(), new CalendarChooseInput(family, true)));
        await w.Sync(w.Anna);
        var read = Ok(await w.Anna.Run(w.Svc<ReadEntries>(), Range())).Mine.Single(e => e.CalendarId == family);
        Assert.Equal(2, CalendarColours.OfEntry(read));                                                             // Google's green
        Assert.Equal(2, (await w.Calendars(w.Anna)).Single(c => c.Id == family).Colour);

        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<SetCalendarColour>(), new CalendarColourInput(family, 6))).Error!.Kind);
        Ok(await w.Anna.Run(w.Svc<SetCalendarColour>(), new CalendarColourInput(family, 6)));
        Assert.Equal(6, CalendarColours.OfEntry(Ok(await w.Anna.Run(w.Svc<ReadEntries>(), Range())).Mine.Single(e => e.CalendarId == family)));
        Assert.Contains("cat-6", await w.Html(w.Anna, "/?view=agenda&date=" + At(0, 0).ToString("yyyy-MM-dd")));
        Ok(await w.Anna.Run(w.Svc<SetCalendarColour>(), new CalendarColourInput(family, null)));
        Assert.Equal(2, (await w.Calendars(w.Anna)).Single(c => c.Id == family).Colour);

        // the colour chosen for an entry wins over its calendar's
        var own = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Painted (example)", At(1, 9).ToString("o"), At(1, 10).ToString("o"), Color: "grape")));
        Assert.Equal(6, CalendarColours.OfEntry(Ok(await w.Anna.Run(w.Svc<ReadEntry>(), own.Id))));
    }

    [Fact]
    public async Task A_hidden_calendar_is_not_drawn_but_still_blocks_the_planner_and_stays_read()
    {
        await using var w = await StartAsync();
        var family = await w.CalendarId(w.Anna, "family-dates@example.com");
        Ok(await w.Anna.Run(w.Svc<ChooseCalendar>(), new CalendarChooseInput(family, true)));
        w.Google.AddEvent(w.Anna.Email, "family-dates@example.com", "Hidden visit (example)", At(2, 10), At(2, 11));
        await w.Sync(w.Anna);
        var views = new[] { "/?view=agenda", "/?view=month&date=" + At(2, 0).ToString("yyyy-MM-dd"), "/search?q=hidden" };
        foreach (var url in views) Assert.Contains("Hidden visit (example)", await w.Html(w.Anna, url));

        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<SetCalendarShown>(), new CalendarShownInput(family, false))).Error!.Kind);
        Ok(await w.Anna.Run(w.Svc<SetCalendarShown>(), new CalendarShownInput(family, false)));
        foreach (var url in views) Assert.DoesNotContain("Hidden visit (example)", await w.Html(w.Anna, url));
        Assert.False((await w.Calendars(w.Anna)).Single(c => c.Id == family).Shown);
        // still read, still there for a tool, still busy
        Assert.Contains(Ok(await w.Anna.Run(w.Svc<ReadEntries>(), Range())).Mine, e => e.Title == "Hidden visit (example)");
        Assert.Single(Ok(await w.Anna.Run(w.Svc<SearchEntries>(), new EntrySearch("hidden"))).Items);
        var day = DateOnly.FromDateTime(At(2, 0).UtcDateTime).ToString("yyyy-MM-dd");
        var free = Ok(await w.Anna.Run(w.Svc<FindFreeTime>(), new FreeTimeRange(day, day, 30)));
        Assert.DoesNotContain(free.Slots, s => DateTimeOffset.Parse(s.Start) < At(2, 11) && DateTimeOffset.Parse(s.End) > At(2, 10));
        var busy = await w.App.Services.GetRequiredService<Calendar.Plans.PlanStore>().BusyAsync(w.Anna.Id, At(2, 0), At(3, 0), Ct);          // what the planner reads
        Assert.Contains(busy, b => b.Start == At(2, 10));
    }

    private static AddEntryInput Entry(string title, int days, int hour, Guid? calendar = null, string? recur = null) =>
        new(title, At(days, hour).ToString("o"), At(days, hour + 1).ToString("o"), Recur: recur) { CalendarId = calendar };
    private static MoveEntryInput Move(Guid id, string title, int days, int hour, Guid? calendar) =>
        new(id, title, At(days, hour).ToString("o"), At(days, hour + 1).ToString("o")) { CalendarId = calendar };
    private static Task<string> GoogleId(World w, Guid calendar) => w.Db.Data.ScalarAsync<string>("select google_id from google_calendar where id = $1", Ct, calendar)!;
    private static string[] Titles(World w, Person p, string google) => [.. w.Google.EventsOf(p.Email, google).Select(e => e.Title).Order(StringComparer.Ordinal)];

    [Fact]
    public async Task A_person_makes_renames_and_deletes_calendars_of_their_own_and_only_their_own()
    {
        await using var w = await StartAsync();
        var sport = Ok(await w.Anna.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Sport (example)", 7)));
        var google = await GoogleId(w, sport.Id);
        Assert.True(w.Google.HasCalendar(w.Anna.Email, google));
        var made = (await w.Calendars(w.Anna)).Single(c => c.Id == sport.Id);
        Assert.Equal((true, true, true, 7), (made.IsOwn, made.IsExtra, made.Chosen, made.Colour));
        Assert.DoesNotContain(await w.Calendars(w.Ben), c => c.Id == sport.Id);

        foreach (var other in new[] { await w.CalendarId(w.Anna, "family-dates@example.com"), await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and is_own and not is_extra", Ct, w.Anna.Id) })
        {
            Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<RenameCalendar>(), new RenameCalendarInput(other, "Taken (example)"))).Error!.Kind);
            Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<DeleteCalendar>(), other)).Error!.Kind);
        }
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<RenameCalendar>(), new RenameCalendarInput(sport.Id, "Taken (example)"))).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<DeleteCalendar>(), sport.Id)).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<AddEntry>(), Entry("Intruder (example)", 1, 9, sport.Id))).Error!.Kind);

        Ok(await w.Anna.Run(w.Svc<RenameCalendar>(), new RenameCalendarInput(sport.Id, "Training (example)")));
        Assert.Equal("Training (example)", w.Google.SummaryOf(w.Anna.Email, google));

        var entry = Ok(await w.Anna.Run(w.Svc<AddEntry>(), Entry("Run (example)", 1, 9, sport.Id)));
        await w.Sync(w.Anna);
        Assert.Equal(["Run (example)"], Titles(w, w.Anna, google));
        var page = await w.Html(w.Anna, "/settings/calendars/" + sport.Id.ToString("D") + "/delete");
        Assert.Contains("Darin stehen 1 Termine", page);
        Assert.Equal(Danger.Dangerous, w.Svc<DeleteCalendar>().Info.Danger);

        Ok(await w.Anna.Run(w.Svc<DeleteCalendar>(), sport.Id));
        Assert.False(w.Google.HasCalendar(w.Anna.Email, google));
        Assert.DoesNotContain(await w.Calendars(w.Anna), c => c.Id == sport.Id);
        Assert.DoesNotContain(Ok(await w.Anna.Run(w.Svc<ReadEntries>(), Range())).Mine, e => e.Id == entry.Id);
        // not lost: it is in the bin and comes back into the own calendar
        Ok(await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(entry.Id, null)));
        await w.Sync(w.Anna);
        Assert.Contains("Run (example)", Titles(w, w.Anna, w.Google.OwnCalendarId(w.Anna.Email)!));
    }

    [Fact]
    public async Task No_more_than_twenty_calendars_are_made()
    {
        await using var w = await StartAsync();
        for (var i = 0; i < 20; i++)
            await w.Db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, is_extra, chosen, ai_visibility) values ($1, $2, $3, 'Extra (example)', 'owner', true, true, true, 'all')", Ct, Guid.CreateVersion7(), w.Anna.Id, "x" + i);
        Assert.Equal("calendar.too_many", (await w.Anna.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("One more (example)"))).Error!.Code);
    }

    [Fact]
    public async Task An_entry_moves_between_the_apps_calendars_at_Google_with_its_id_and_repeat_and_back()
    {
        await using var w = await StartAsync();
        var sport = Ok(await w.Anna.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Sport (example)")));
        var bens = Ok(await w.Ben.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Bens (example)")));
        var own = await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and is_own and not is_extra", Ct, w.Anna.Id);
        var (ownG, sportG) = (await GoogleId(w, own), await GoogleId(w, sport.Id));

        var entry = Ok(await w.Anna.Run(w.Svc<AddEntry>(), Entry("Swim (example)", 1, 9, recur: "FREQ=WEEKLY")));
        await w.Sync(w.Anna);
        Assert.Equal(["Swim (example)"], Titles(w, w.Anna, ownG));

        foreach (var foreign in new[] { bens.Id, await w.CalendarId(w.Anna, "family-dates@example.com") })
            Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<MoveEntry>(), Move(entry.Id, "Swim (example)", 1, 9, foreign) with { Recur = "FREQ=WEEKLY" })).Error!.Kind);

        var moved = Ok(await w.Anna.Run(w.Svc<MoveEntry>(), Move(entry.Id, "Swim (example)", 1, 9, sport.Id) with { Recur = "FREQ=WEEKLY" }));
        Assert.Equal((entry.Id, sport.Id, "FREQ=WEEKLY"), (moved.Id, moved.CalendarId, moved.Recur));
        await w.Sync(w.Anna);
        await w.Sync(w.Anna);
        Assert.Empty(Titles(w, w.Anna, ownG));
        Assert.Equal(["Swim (example)"], Titles(w, w.Anna, sportG));
        Assert.Contains("RRULE", w.Google.BodyOf(w.Anna.Email, sportG, GoogleClient.EventId(entry.Id))!["recurrence"]!.ToJsonString());
        Assert.Single(Ok(await w.Anna.Run(w.Svc<ReadEntries>(), Range())).Mine, e => e.Title == "Swim (example)");

        // taken back on the Changes page: it is in the own calendar again, once
        var change = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items[0].Lines[0];
        Assert.Contains("calendarId", change.Changed);
        Ok(await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(change.Id)));
        await w.Sync(w.Anna);
        await w.Sync(w.Anna);
        Assert.Equal(["Swim (example)"], Titles(w, w.Anna, ownG));
        Assert.Empty(Titles(w, w.Anna, sportG));
        Assert.Single(Ok(await w.Anna.Run(w.Svc<ReadEntries>(), Range())).Mine, e => e.Title == "Swim (example)");

        // moved and moved back before anything was sent, then deleted: nothing stays anywhere
        Ok(await w.Anna.Run(w.Svc<MoveEntry>(), Move(entry.Id, "Swim (example)", 1, 9, sport.Id)));
        Ok(await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id));
        await w.Sync(w.Anna);
        Assert.Empty(Titles(w, w.Anna, ownG));
        Assert.Empty(Titles(w, w.Anna, sportG));
    }

    [Fact]
    public async Task A_read_of_the_old_calendar_before_the_move_is_sent_makes_no_second_entry()
    {
        await using var w = await StartAsync();
        var sport = Ok(await w.Anna.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Sport (example)")));
        var own = await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and is_own and not is_extra", Ct, w.Anna.Id);
        var entry = Ok(await w.Anna.Run(w.Svc<AddEntry>(), Entry("Ride (example)", 1, 9)));
        await w.Sync(w.Anna);
        Ok(await w.Anna.Run(w.Svc<MoveEntry>(), Move(entry.Id, "Ride (example)", 1, 9, sport.Id)));
        // the write fails, the full read of the old calendar still lists the event
        await w.Db.Data.ExecAsync("update outbox set next_try_at = now() + interval '1 hour' where user_id = $1", Ct, w.Anna.Id);
        await w.Db.Data.ExecAsync("update google_calendar set sync_token = null where id = $1", Ct, own);
        await w.Sync(w.Anna);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and title = 'Ride (example)' and deleted_at is null", Ct, w.Anna.Id));
    }

    [Fact]
    public async Task A_disconnect_keeps_the_calendars_and_a_reconnect_takes_them_back()
    {
        await using var w = await StartAsync();
        var sport = Ok(await w.Anna.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Sport (example)", 7)));
        var google = await GoogleId(w, sport.Id);
        Ok(await w.Anna.Run(w.Svc<AddEntry>(), Entry("Climb (example)", 1, 9, sport.Id)));
        await w.Sync(w.Anna);
        Ok(await w.Anna.DisconnectAsync());
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        await w.Sync(w.Anna);
        var back = (await w.Calendars(w.Anna)).Single(c => c.IsExtra);
        Assert.Equal(7, back.Colour);
        Assert.Equal(["Climb (example)"], Titles(w, w.Anna, google));
        Assert.Equal(back.Id, Assert.Single(Ok(await w.Anna.Run(w.Svc<ReadEntries>(), Range())).Mine, e => e.Title == "Climb (example)").CalendarId);
    }

    [Fact]
    public async Task The_sheet_offers_the_calendar_only_when_there_is_more_than_one()
    {
        await using var w = await StartAsync();
        Assert.DoesNotContain("name=\"calendar\"", await w.Html(w.Anna, "/entries/new"));
        Ok(await w.Anna.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Sport (example)")));
        foreach (var url in new[] { "/entries/new", "/entries/quick" }) Assert.Contains("name=\"calendar\"", await w.Html(w.Anna, url));
    }
}

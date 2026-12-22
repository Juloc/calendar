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
        Assert.Contains("cat-6", await w.Html(w.Anna, "/?view=agenda"));
        Ok(await w.Anna.Run(w.Svc<SetCalendarColour>(), new CalendarColourInput(family, null)));
        Assert.Equal(2, (await w.Calendars(w.Anna)).Single(c => c.Id == family).Colour);

        // the colour chosen for an entry wins over its calendar's
        var own = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new EntryInput("Painted (example)", At(1, 9).ToString("o"), At(1, 10).ToString("o"), Color: "grape")));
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
}

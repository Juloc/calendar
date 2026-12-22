using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>
/// The person's own settings (work package 6 of docs/migration-1.0.md): the plan settings and the choices about their calendars, against a real PostgreSQL. The same assertions as in 0.x (IntegrationTests: "The planning settings are checked", "A person
/// changes only their own calendars"), asked of the services as a person, with the bounds of every number added. The keys for other apps are tested with the door (AppDoorTests).
/// </summary>
public class SettingsTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben, Guid AnnaOwn, Guid AnnaRead) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public T Svc<T>() where T : class, IService => App.Svc<T>();
        public Task<Result<PlanSettings>> Plan(Person p, PlanSettingsInput input) => p.Run(Svc<UpdatePlanSettings>(), input);
        public Task<Result<CalendarDto>> Choose(Person p, Guid id, bool? chosen = null, string? ai = null, bool? shared = null, string? family = null) => p.Run(Svc<UpdateCalendar>(), new CalendarChoiceInput(id, chosen, ai, shared, family));
    }

    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        var own = await CalendarAsync(db, anna, "Plan (example)", own: true);
        var read = await CalendarAsync(db, anna, "Family dates (example)", own: false);
        return new World(db, app, anna, ben, own, read);
    }

    private static async Task<Guid> CalendarAsync(TestDb db, Person p, string summary, bool own)
    {
        var id = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, ai_visibility) values ($1, $2, $3, $4, $5, $6, true, 'all')", Ct, id, p.Id, id + "@example.com", summary, own ? "owner" : "reader", own);
        return id;
    }

    private static PlanSettingsInput Good(string? zone = "Europe/Berlin", string? from = "06:30", string? to = "22:00") => new(zone, from, to, null, null, null, null, null, null);

    // ---------- plan settings ----------

    [Fact]
    public async Task The_planning_settings_are_checked()
    {
        await using var w = await StartAsync();
        var ok = await w.Plan(w.Anna, Good());
        Assert.True(ok.Ok, ok.Error?.Code);
        Assert.Equal(("Europe/Berlin", "06:30", "22:00"), (ok.Value.Zone, ok.Value.DayStart, ok.Value.DayEnd));
        Assert.Equal(ErrorKind.Invalid, (await w.Plan(w.Anna, Good(zone: "Mars/Olympus"))).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await w.Plan(w.Anna, Good(from: "22:00", to: "06:30"))).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await w.Plan(w.Anna, Good(from: "08:00", to: "08:00"))).Error!.Kind);                       // the day must end after it starts
        foreach (var bad in new[] { Good(zone: null), Good(zone: ""), Good(zone: new string('x', 65)), Good(from: "7:00"), Good(from: "25:00"), Good(from: null), Good(to: "21:00:00"), Good(to: "later") })
            Assert.Equal(ErrorKind.Invalid, (await w.Plan(w.Anna, bad)).Error!.Kind);
        Assert.Equal("07:00", (await w.Ben.Run(w.Svc<ReadPlanSettings>(), new None())).Value.DayStart);                              // his are his own: the defaults
        Assert.Equal("06:30", (await w.Anna.Run(w.Svc<ReadPlanSettings>(), new None())).Value.DayStart);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_settings where user_id = $1", Ct, w.Ben.Id));     // a read makes no row
    }

    [Fact]
    public async Task Every_number_has_its_bounds_and_what_is_not_sent_stays()
    {
        await using var w = await StartAsync();
        var bounds = new (string Name, Func<int, PlanSettingsInput> Make, int Low, int High)[]
        {
            ("max", n => Good() with { MaxPlannedMinutes = n }, 30, 960),
            ("event before", n => Good() with { BufferEventBefore = n }, 0, 240),
            ("event after", n => Good() with { BufferEventAfter = n }, 0, 240),
            ("appointment before", n => Good() with { BufferAppointmentBefore = n }, 0, 240),
            ("appointment after", n => Good() with { BufferAppointmentAfter = n }, 0, 240),
            ("horizon", n => Good() with { HorizonDays = n }, 1, 42),
        };
        foreach (var (name, make, low, high) in bounds)
        {
            Assert.True((await w.Plan(w.Anna, make(low))).Ok, name + " low");
            Assert.True((await w.Plan(w.Anna, make(high))).Ok, name + " high");
            Assert.Equal(ErrorKind.Invalid, (await w.Plan(w.Anna, make(low - 1))).Error!.Kind);
            Assert.Equal(ErrorKind.Invalid, (await w.Plan(w.Anna, make(high + 1))).Error!.Kind);
        }
        var set = (await w.Plan(w.Anna, Good() with { MaxPlannedMinutes = 300, HorizonDays = 7 })).Value;
        var again = (await w.Plan(w.Anna, Good(from: "08:00") with { BufferEventBefore = 5 })).Value;                                  // the rest is not sent: it stays
        Assert.Equal((300, 7, 5, "08:00"), (again.MaxPlannedMinutes, again.HorizonDays, again.BufferEventBefore, again.DayStart));
        Assert.Equal(set.BufferAppointmentAfter, again.BufferAppointmentAfter);
        Assert.Equal(PlanSettingsStore.Defaults.MaxPlannedMinutes, (await w.Ben.Run(w.Svc<ReadPlanSettings>(), new None())).Value.MaxPlannedMinutes);
    }

    [Fact]
    public async Task A_change_marks_the_plan_as_out_of_date_and_a_refused_one_changes_nothing()
    {
        await using var w = await StartAsync();
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_state where user_id = $1", Ct, w.Anna.Id));
        Assert.False((await w.Plan(w.Anna, Good(zone: "Mars/Olympus"))).Ok);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_state where user_id = $1", Ct, w.Anna.Id));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_settings where user_id = $1", Ct, w.Anna.Id));
        Assert.True((await w.Plan(w.Anna, Good())).Ok);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_state where user_id = $1 and dirty_at is not null", Ct, w.Anna.Id));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from plan_state where user_id = $1", Ct, w.Ben.Id));
    }

    // ---------- calendar choices ----------

    [Fact]
    public async Task A_person_changes_only_their_own_calendars()
    {
        await using var w = await StartAsync();
        Assert.Equal(ErrorKind.NotFound, (await w.Choose(w.Ben, w.AnnaOwn, chosen: false, ai: "all", shared: true)).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Choose(w.Ben, Guid.NewGuid(), ai: "all")).Error!.Kind);
        Assert.DoesNotContain(w.AnnaOwn.ToString(), System.Text.Json.JsonSerializer.Serialize((await w.Ben.Run(w.Svc<ReadCalendars>(), new None())).Value));
        Assert.Empty((await w.Ben.Run(w.Svc<ReadCalendars>(), new None())).Value);
        var mine = (await w.Anna.Run(w.Svc<ReadCalendars>(), new None())).Value;
        Assert.Equal([w.AnnaOwn, w.AnnaRead], mine.Select(c => c.Id));                                                                // the own calendar first
        Assert.Equal("all", mine.Single(c => c.Id == w.AnnaOwn).AiVisibility);                                                       // nothing of Ben's request changed it
    }

    [Fact]
    public async Task The_choices_are_checked_and_what_is_not_sent_stays_the_own_calendar_is_always_read()
    {
        await using var w = await StartAsync();
        foreach (var bad in new[] { "everything", "", "ALL" })
        {
            Assert.Equal(ErrorKind.Invalid, (await w.Choose(w.Anna, w.AnnaRead, ai: bad)).Error!.Kind);
            Assert.Equal(ErrorKind.Invalid, (await w.Choose(w.Anna, w.AnnaRead, family: bad)).Error!.Kind);
        }
        var r = (await w.Choose(w.Anna, w.AnnaRead, ai: "busy", shared: true, family: "none")).Value;
        Assert.Equal(("busy", true, "none", true), (r.AiVisibility, r.SharedWithFamily, r.FamilyVisibility, r.Chosen));
        var same = (await w.Choose(w.Anna, w.AnnaRead, family: "all")).Value;                                                        // only what is sent changes
        Assert.Equal(("busy", true, "all"), (same.AiVisibility, same.SharedWithFamily, same.FamilyVisibility));
        Assert.True((await w.Choose(w.Anna, w.AnnaOwn, chosen: false)).Value.Chosen);                                                // the own calendar cannot be unticked
    }

    [Fact]
    public async Task Unticking_a_read_calendar_forgets_what_was_read_from_it_and_takes_it_from_the_ai_and_the_family()
    {
        await using var w = await StartAsync();
        await w.Choose(w.Anna, w.AnnaRead, ai: "all", shared: true, family: "all");
        var start = DateTimeOffset.UtcNow.AddDays(1);
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, calendar_id, google_event_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, readonly) values ($1, $2, $3, 'ev1', 'google', 'event', 'From a read calendar (example)', $4, $5, false, 'UTC', true, true)", Ct, Guid.NewGuid(), w.Anna.Id, w.AnnaRead, start, start.AddHours(1));
        var r = (await w.Choose(w.Anna, w.AnnaRead, chosen: false)).Value;
        Assert.Equal((false, "none", false), (r.Chosen, r.AiVisibility, r.SharedWithFamily));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where calendar_id = $1", Ct, w.AnnaRead));
        Assert.Equal("needs_full", await w.Db.Data.ScalarAsync<string>("select sync_state from google_calendar where id = $1", Ct, w.AnnaRead));
    }

    [Fact]
    public async Task The_settings_are_tools_but_what_the_ai_may_see_is_not_and_they_need_the_rights_of_a_member()
    {
        await using var w = await StartAsync();
        foreach (var t in new[] { typeof(ReadPlanSettings), typeof(UpdatePlanSettings), typeof(ReadCalendars), typeof(ChooseCalendar) })
        {
            Assert.NotNull(t.GetCustomAttributes(typeof(ToolAttribute), false).SingleOrDefault());
            Assert.Empty(t.GetCustomAttributes(typeof(NoToolAttribute), false));
        }
        Assert.NotNull(typeof(UpdateCalendar).GetCustomAttributes(typeof(NoToolAttribute), false).SingleOrDefault());          // the one that sets "what the AI may see" is never a tool
        Assert.Empty(typeof(UpdateCalendar).GetCustomAttributes(typeof(ToolAttribute), false));
        Assert.DoesNotContain(typeof(CalendarChooseInput).GetProperties(), p => p.Name.Contains("Visibility") || p.Name.Contains("Family"));          // and the tool's input has no field for it
        Assert.False((await new Person(w.App, "nobody", Guid.NewGuid(), "x=y").Run(w.Svc<ReadPlanSettings>(), new None())).Ok);      // behind the guard
    }
}

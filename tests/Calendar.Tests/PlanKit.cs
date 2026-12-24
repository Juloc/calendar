using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// The world of the plan and overview tests: two people (Anna the administrator, Ben a member), each with an own calendar as the app made it at Google (a row: the Google connection is package 7's to test), and the calls of the plan
/// services as a person.
/// </summary>
internal sealed record PlanWorld(TestDb Db, TestApp App, Person Anna, Person Ben, Guid AnnaCal, Guid BenCal) : IAsyncDisposable
{
    public static readonly CancellationToken Ct = CancellationToken.None;
    public static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
    public T Svc<T>() where T : class, IService => App.Svc<T>();
    public PlanWorker Planner => App.Services.GetRequiredService<PlanWorker>();

    /// <summary>The two people; <c>calendar</c> false leaves them without an own calendar (the person has not connected Google: blocks are kept here).</summary>
    public static async Task<PlanWorld> StartAsync(bool calendar = true)
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        async Task<Guid> Own(Person p)
        {
            if (!calendar) return Guid.Empty;
            var id = Guid.CreateVersion7();
            await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family, ai_visibility, ai_edit) values ($1, $2, $3, 'Plan (example)', 'owner', true, true, false, 'all', true)", Ct, id, p.Id, id + "@example.com");
            return id;
        }
        return new PlanWorld(db, app, anna, ben, await Own(anna), await Own(ben));
    }

    public static DateOnly TodayLocal() => DayPlanner.LocalDate(DateTimeOffset.UtcNow, Berlin);
    public static DateTimeOffset At(int dayOffset, int h, int m = 0) => DayPlanner.ToInstant(TodayLocal().AddDays(dayOffset), new TimeOnly(h, m), Berlin);

    public static RoutineRequest Walk(string title = "Walk (example)", int minutes = 30, int from = 12, int to = 18, int times = 1, string per = "day", int mask = 127, int priority = 2, bool active = true) =>
        new(title, "routine", minutes, per, times, mask, $"{from:00}:00", $"{to:00}:00", true, Priority: priority, Active: active);

    public static T Ok<T>(Result<T> r) { Assert.True(r.Ok, r.Error?.Code); return r.Value; }

    /// <summary>An open To-Do item in the person's copy, as the sync would leave it.</summary>
    public async Task<Guid> TodoItem(Person p, string title, int minutes = 30, DateOnly? due = null)
    {
        var id = Guid.CreateVersion7();
        await Db.Data.ExecAsync("insert into todo_item (user_id, item_id, occurrence, title, due_on, version, minutes) values ($1, $2, '-', $3, $4, 1, $5)", Ct, p.Id, id, title, due, minutes);
        return id;
    }

    public async Task<RoutineRow> AddRoutine(Person p, RoutineRequest r) => Ok(await p.Run(Svc<AddRoutine>(), r));

    /// <summary>The routine services' answer of a routine's id.</summary>
    public async Task<Guid> RoutineId(Person p) => (await p.Run(Svc<ReadRoutines>(), new None())).Value[0].Routine.Id;

    /// <summary>The person's entries from yesterday to thirty days ahead.</summary>
    public async Task<EntriesView> Entries(Person p) => Ok(await p.Run(Svc<ReadEntries>(), new EntryRange(At(-1, 0).ToString("o"), At(30, 0).ToString("o"))));

    public async Task<List<EntryDto>> Blocks(Person p, string? title = null) => (await Entries(p)).Mine.Where(e => e.Origin == "routine" && (title is null || e.Title == title)).ToList();

    /// <summary>Plans now; a second call within five seconds is refused, so it waits and asks again.</summary>
    public async Task<RunResult> Run(Person p, int wait = 5200)
    {
        var r = await p.Run(Svc<PlanNow>(), new None());
        if (r.Error?.Kind == ErrorKind.TooMany) { await Task.Delay(wait); r = await p.Run(Svc<PlanNow>(), new None()); }
        return Ok(r);
    }

    public Task<Result<EntryDto>> AddEntry(Person p, string title, DateTimeOffset start, DateTimeOffset end, string? kind = null) => p.Run(Svc<AddEntry>(), new AddEntryInput(title, start.ToString("o"), end.ToString("o"), Busy: true, Kind: kind));

    public Task SetSettings(Person p, Func<PlanSettings, PlanSettings> change) => App.Services.GetRequiredService<PlanSettingsStore>().GetAsync(p.Id, Ct).ContinueWith(t => App.Services.GetRequiredService<PlanSettingsStore>().SetAsync(p.Id, change(t.Result), Ct)).Unwrap();
}

internal static class PageGets
{
    /// <summary>A page or widget as this person sees it, which must answer 200.</summary>
    public static async Task<string> GetPageAsync(this Person p, string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("Cookie", p.Cookie);
        var res = await p.Http.SendAsync(req);
        Assert.Equal(System.Net.HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadAsStringAsync();
    }
}

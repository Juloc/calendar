using System.Net;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Plans;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// The AI's own calendar (ARCHITECTURE.md 3.7) against PostgreSQL and the Google stand-ins: it is made once and only by the person, its three tools reach nothing else, each undo restores exactly, and both calendars of the app sync to their own
/// Google calendar. Every name and text is made up.
/// </summary>
public class AiCalendarTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public GoogleStandIn Google => App.Google;
        public T Svc<T>() where T : class, IService => App.Svc<T>();
        public async Task Sync(Person p) { await Db.Data.ExecAsync("update google_calendar set next_sync_at = now() where user_id = $1", Ct, p.Id); await App.Worker.RunOnceAsync(Ct); }
        public Task<string?> GoogleId(Person p, bool ai) => Db.Data.ScalarAsync<string?>("select google_id from google_calendar where user_id = $1 and is_own and is_ai = $2", Ct, p.Id, ai);
        public Task<long> Count(string sql, params object?[] args) => Db.Data.ScalarAsync<long>(sql, Ct, args);
        public async Task<EntryRow> Row(Person p, Guid id) => (await App.Services.GetRequiredService<EntryStore>().FindAsync(p.Id, id, Ct))!;
        public IReadOnlyList<(string Id, string Title, DateTimeOffset Start)> Events(Person p, string? calendar) => Google.EventsOf(p.Email, calendar!);
        public async Task<EntryDto> Plan(Person p, EntryInput input) => Ok(await p.RunVia(Via.Platform, Svc<AddPlanEntry>(), input));
        public async Task Make(Person p) => Ok(await p.Run(Svc<MakeAiCalendar>(), new MakeAiCalendarInput()));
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
    private static DateTimeOffset Tomorrow(int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(hour), TimeSpan.Zero);
    private static AddEntryInput Input(string title, int hour) => new(title, Tomorrow(hour).ToString("o"), Tomorrow(hour + 1).ToString("o"));
    private static MoveEntryInput Move(Guid id, string title, int hour) => new(id, title, Tomorrow(hour).ToString("o"), Tomorrow(hour + 1).ToString("o"));

    /// <summary>Everything of an entry that is the person's: not what Google answered and not when it was touched.</summary>
    private static string Values(EntryRow e) => System.Text.Json.JsonSerializer.Serialize(e with { GoogleEventId = null, GoogleEtag = null, GoogleUpdated = null, Pending = false });

    [Fact]
    public async Task Without_a_calendar_the_tools_say_so_and_making_it_twice_makes_one()
    {
        await using var w = await StartAsync();
        var id = Guid.CreateVersion7();
        Assert.Equal("calendar.no_ai_calendar", (await w.Anna.RunVia(Via.Platform, w.Svc<AddPlanEntry>(), Input("Plan (example)", 9))).Error!.Code);
        Assert.Equal("calendar.no_ai_calendar", (await w.Anna.RunVia(Via.Platform, w.Svc<MovePlanEntry>(), Move(id, "Plan (example)", 9))).Error!.Code);
        Assert.Equal("calendar.no_ai_calendar", (await w.Anna.RunVia(Via.Platform, w.Svc<DeletePlanEntry>(), id)).Error!.Code);

        var before = w.Google.ByAppCalendars(w.Anna.Email).Length;
        await w.Make(w.Anna);
        await w.Make(w.Anna);
        Assert.Equal(before + 1, w.Google.ByAppCalendars(w.Anna.Email).Length);
        Assert.Equal(1, await w.Count("select count(*) from google_calendar where user_id = $1 and is_ai and is_own and chosen", w.Anna.Id));
        Assert.Equal(1, await w.Count("select count(*) from google_calendar where user_id = $1 and is_own and not is_ai", w.Anna.Id));
        Assert.Equal(0, await w.Count("select count(*) from google_calendar where user_id = $1 and is_ai", w.Ben.Id));
        Assert.Single(Ok(await w.Anna.Run(w.Svc<ReadCalendars>(), new None())), c => c.IsAi);
        Assert.Equal(typeof(UndoAddEntry), w.Svc<AddPlanEntry>().Info.Undo);
        Assert.Equal(typeof(UndoMovePlanEntry), w.Svc<MovePlanEntry>().Info.Undo);
        Assert.Equal(typeof(RestoreEntry), w.Svc<DeletePlanEntry>().Info.Restore);
        Assert.All(new IService[] { w.Svc<AddPlanEntry>(), w.Svc<MovePlanEntry>() }, s => Assert.Equal(Danger.Routine, s.Info.Danger));
        Assert.Equal(Danger.Dangerous, w.Svc<DeletePlanEntry>().Info.Danger);
        Assert.NotNull(typeof(MakeAiCalendar).GetCustomAttributes(typeof(NoToolAttribute), false).SingleOrDefault());
    }

    [Fact]
    public async Task The_three_tools_never_reach_the_own_calendar_a_read_one_or_another_persons()
    {
        await using var w = await StartAsync();
        await w.Make(w.Anna);
        await w.Make(w.Ben);
        var own = Ok(await w.Anna.Run(w.Svc<AddEntry>(), Input("Own date (example)", 9)));
        var bens = await w.Plan(w.Ben, Input("Bens plan (example)", 10));
        var family = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, chosen) values ($1, $2, 'family@example.com', 'Family (example)', 'reader', false)", Ct, family, w.Anna.Id);
        var store = w.App.Services.GetRequiredService<EntryStore>();
        await store.InsertFromGoogleAsync(w.Anna.Id, family, false, "UTC", "ev-family", "Read date (example)", Tomorrow(11), Tomorrow(12), false, true, null, null, null, Ct);
        var read = (await store.FindByGoogleAsync(w.Anna.Id, family, "ev-family", Ct))!;

        foreach (var (id, owner) in new[] { (own.Id, w.Anna), (read.Id, w.Anna), (bens.Id, w.Ben) })
        {
            var before = Values(await w.Row(owner, id));
            Assert.Equal(ErrorKind.NotFound, (await w.Anna.RunVia(Via.Platform, w.Svc<MovePlanEntry>(), Move(id, "Taken (example)", 15))).Error!.Kind);
            Assert.Equal(ErrorKind.NotFound, (await w.Anna.RunVia(Via.Platform, w.Svc<DeletePlanEntry>(), id)).Error!.Kind);
            Assert.Equal(ErrorKind.NotFound, (await w.Anna.RunVia(Via.Platform, w.Svc<UndoMovePlanEntry>(), id)).Error!.Kind);
            Assert.Equal(ErrorKind.NotFound, (await w.Anna.RunVia(Via.Platform, w.Svc<UndoDeletePlanEntry>(), id)).Error!.Kind);
            Assert.Equal(before, Values(await w.Row(owner, id)));
        }
        // a deleted entry of the own calendar is not brought back by the AI calendar's undo
        Ok(await w.Anna.Run(w.Svc<DeleteEntry>(), own.Id));
        Assert.Equal(ErrorKind.NotFound, (await w.Anna.RunVia(Via.Platform, w.Svc<UndoDeletePlanEntry>(), own.Id)).Error!.Kind);
        Assert.NotNull((await w.Row(w.Anna, own.Id)).DeletedAt);
    }

    [Fact]
    public async Task Each_undo_restores_the_entry_exactly_here_and_at_Google()
    {
        await using var w = await StartAsync();
        await w.Make(w.Anna);
        var ai = await w.GoogleId(w.Anna, true);
        var made = await w.Plan(w.Anna, new AddEntryInput("Study (example)", Tomorrow(9).ToString("o"), Tomorrow(10).ToString("o"), Busy: false, Kind: "appointment", Location: "Room (example)", Notes: "Note (example)", Color: "grape", Recur: "FREQ=WEEKLY", RemindMinutes: 30));
        Assert.Equal("ai", made.Origin);
        await w.Sync(w.Anna);
        var first = Values(await w.Row(w.Anna, made.Id));

        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<MovePlanEntry>(), Move(made.Id, "Study moved (example)", 14)));
        await w.Sync(w.Anna);
        var second = Values(await w.Row(w.Anna, made.Id));
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<MovePlanEntry>(), Move(made.Id, "Study again (example)", 16)));
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<UndoMovePlanEntry>(), made.Id));
        Assert.Equal(second, Values(await w.Row(w.Anna, made.Id)));
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<UndoMovePlanEntry>(), made.Id));
        Assert.Equal(first, Values(await w.Row(w.Anna, made.Id)));
        Assert.Equal(ErrorKind.NotFound, (await w.Anna.RunVia(Via.Platform, w.Svc<UndoMovePlanEntry>(), made.Id)).Error!.Kind);
        await w.Sync(w.Anna);
        Assert.Equal("Study (example)", Assert.Single(w.Events(w.Anna, ai)).Title);

        // the person changed it since: nothing is undone
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<MovePlanEntry>(), Move(made.Id, "By the AI (example)", 12)));
        Ok(await w.Anna.Run(w.Svc<MoveEntry>(), Move(made.Id, "By Anna (example)", 13)));
        Assert.Equal("calendar.changed_since", (await w.Anna.RunVia(Via.Platform, w.Svc<UndoMovePlanEntry>(), made.Id)).Error!.Code);
        await w.Sync(w.Anna);

        // delete with a move still waiting to be sent, then undo: Google gets the entry as it is
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<MovePlanEntry>(), Move(made.Id, "Waiting change (example)", 17)));
        var whole = Values(await w.Row(w.Anna, made.Id));
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<DeletePlanEntry>(), made.Id));
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<UndoDeletePlanEntry>(), made.Id));
        Assert.Equal(whole, Values(await w.Row(w.Anna, made.Id)));
        await w.Sync(w.Anna);
        Assert.Equal("Waiting change (example)", Assert.Single(w.Events(w.Anna, ai)).Title);

        // and after the delete was sent: the event is made again
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<DeletePlanEntry>(), made.Id));
        await w.Sync(w.Anna);
        Assert.Empty(w.Events(w.Anna, ai));
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<UndoDeletePlanEntry>(), made.Id));
        Assert.Equal(whole, Values(await w.Row(w.Anna, made.Id)));
        await w.Sync(w.Anna);
        Assert.Equal("Waiting change (example)", Assert.Single(w.Events(w.Anna, ai)).Title);
    }

    [Fact]
    public async Task Each_calendar_syncs_to_its_own_Google_calendar_and_the_other_write_tools_keep_to_the_own_one()
    {
        await using var w = await StartAsync();
        await w.Make(w.Anna);
        var own = await w.GoogleId(w.Anna, false);
        var ai = await w.GoogleId(w.Anna, true);
        Assert.NotEqual(own, ai);
        var mine = Ok(await w.Anna.RunVia(Via.Platform, w.Svc<AddEntry>(), Input("Own date (example)", 9)));
        var plan = await w.Plan(w.Anna, Input("Plan date (example)", 11));
        w.Google.AddEvent(w.Anna.Email, ai!, "Typed at Google (example)", Tomorrow(13), Tomorrow(14));
        await w.Sync(w.Anna);
        Assert.Equal(["Own date (example)"], w.Events(w.Anna, own).Select(e => e.Title));
        Assert.Equal(["Plan date (example)", "Typed at Google (example)"], w.Events(w.Anna, ai).Select(e => e.Title).Order(StringComparer.Ordinal));
        Assert.Equal(1, await w.Count("select count(*) from entry where user_id = $1 and title = 'Typed at Google (example)' and not readonly and calendar_id = (select id from google_calendar where user_id = $1 and is_ai)", w.Anna.Id));

        var before = Values(await w.Row(w.Anna, plan.Id));
        Assert.Equal("calendar.use_move_plan_entry", (await w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), Move(plan.Id, "x", 15))).Error!.Code);
        Assert.Equal("calendar.use_move_plan_entry", (await w.Anna.RunVia(Via.Platform, w.Svc<MoveOccurrence>(), new MoveOccurrenceInput(new OccurrenceRef(plan.Id, "2030-01-01"), Input("x", 15)))).Error!.Code);
        Assert.Equal("calendar.use_delete_plan_entry", (await w.Anna.RunVia(Via.Platform, w.Svc<DeleteEntry>(), plan.Id)).Error!.Code);
        Assert.Equal("calendar.use_delete_plan_entry", (await w.Anna.RunVia(Via.Platform, w.Svc<DeleteOccurrence>(), new OccurrenceRef(plan.Id, "2030-01-01"))).Error!.Code);
        Assert.Equal("calendar.use_undo_delete_plan_entry", (await w.Anna.RunVia(Via.Platform, w.Svc<UndoDelete>(), new UndoDeleteInput(plan.Id, null))).Error!.Code);
        Assert.Equal("calendar.use_move_plan_entry", (await w.Anna.RunVia(Via.Platform, w.Svc<SetBlockState>(), new BlockStateInput(plan.Id, "done"))).Error!.Code);
        Assert.Equal(before, Values(await w.Row(w.Anna, plan.Id)));
        // the undo of add_plan_entry is undo_add_entry, for what the AI just added
        var fresh = await w.Plan(w.Anna, Input("Fresh plan (example)", 16));
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<UndoAddEntry>(), fresh.Id));
        Assert.NotNull((await w.Row(w.Anna, fresh.Id)).DeletedAt);
        // the own entry is still theirs to change, and the person on the pages changes the AI's like any other
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), Move(mine.Id, "Own moved (example)", 10)));
        Ok(await w.Anna.Run(w.Svc<MoveEntry>(), Move(plan.Id, "Anna moved the plan (example)", 12)));
        Ok(await w.Anna.Run(w.Svc<DeleteEntry>(), plan.Id));
        await w.Sync(w.Anna);
        Assert.Equal(["Own moved (example)"], w.Events(w.Anna, own).Select(e => e.Title));
        Assert.Equal(["Typed at Google (example)"], w.Events(w.Anna, ai).Select(e => e.Title));

        // the planner counts an AI entry as a date and never moves it
        var held = await w.Plan(w.Anna, Input("Held (example)", 18));
        var busy = await w.App.Services.GetRequiredService<PlanStore>().BusyAsync(w.Anna.Id, Tomorrow(0), Tomorrow(23), Ct);
        Assert.Contains(busy, b => b.Start == Tomorrow(18));
        Assert.True((await w.Row(w.Anna, held.Id)).Pinned);
    }

    [Fact]
    public async Task A_disconnect_keeps_or_deletes_it_like_the_own_one_and_a_reconnect_takes_it_back()
    {
        await using var w = await StartAsync();
        await w.Make(w.Anna);
        var ai = await w.GoogleId(w.Anna, true);
        var own = await w.GoogleId(w.Anna, false);
        var plan = await w.Plan(w.Anna, Input("Kept plan (example)", 9));
        await w.Sync(w.Anna);

        Assert.True((await w.Anna.DisconnectAsync()).Ok);
        Assert.True(w.Google.HasCalendar(w.Anna.Email, ai!));
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        Assert.Equal(ai, await w.GoogleId(w.Anna, true));
        Assert.Equal(own, await w.GoogleId(w.Anna, false));
        await w.Sync(w.Anna);
        Assert.Equal(1, await w.Count("select count(*) from entry where user_id = $1 and title = 'Kept plan (example)'", w.Anna.Id));
        Assert.Single(w.Events(w.Anna, ai));
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<MovePlanEntry>(), Move(plan.Id, "Still the AI's (example)", 10)));

        Assert.True((await w.Anna.DisconnectAsync(deleteOwnCalendar: true)).Ok);
        Assert.False(w.Google.HasCalendar(w.Anna.Email, ai!));
        Assert.False(w.Google.HasCalendar(w.Anna.Email, own!));
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        Assert.Null(await w.GoogleId(w.Anna, true));          // only the person gives the AI a calendar
    }

    [Fact]
    public async Task When_the_AI_calendar_is_gone_at_Google_the_button_makes_it_again_and_the_own_one_stays()
    {
        await using var w = await StartAsync();
        await w.Make(w.Anna);
        var own = await w.GoogleId(w.Anna, false);
        var gone = await w.GoogleId(w.Anna, true);
        await w.Plan(w.Anna, Input("Waits (example)", 9));
        w.Google.RemoveCalendarFromList(w.Anna.Email, gone!);
        await w.Db.Data.ExecAsync("update outbox set attempts = 3, last_error = 'NotFound'", Ct);
        Ok(await w.Anna.Run(w.Svc<RecreateOwnCalendar>(), new None()));
        var made = await w.GoogleId(w.Anna, true);
        Assert.NotEqual(gone, made);
        Assert.Equal(own, await w.GoogleId(w.Anna, false));
        await w.Sync(w.Anna);
        Assert.Equal(["Waits (example)"], w.Events(w.Anna, made).Select(e => e.Title));
        Assert.Empty(w.Events(w.Anna, own));
    }

    [Fact]
    public async Task The_AI_area_offers_the_row_until_the_calendar_is_made()
    {
        await using var w = await StartAsync();
        async Task<string> Page()
        {
            var req = new HttpRequestMessage(HttpMethod.Get, "/settings/ai-calendar");
            req.Headers.Add("Cookie", w.Anna.Cookie);
            var res = await w.Anna.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, res.StatusCode);
            return await res.Content.ReadAsStringAsync();
        }
        Assert.Contains("/settings/google/ai-calendar", await Page());
        var post = new HttpRequestMessage(HttpMethod.Post, "/settings/google/ai-calendar") { Content = new FormUrlEncodedContent([new("_token", await w.Anna.FormTokenAsync())]) };
        post.Headers.Add("Cookie", w.Anna.Cookie);
        post.Headers.Add("Origin", TestApp.Origin);
        await w.Anna.Http.SendAsync(post);
        Assert.Equal(1, await w.Count("select count(*) from google_calendar where user_id = $1 and is_ai", w.Anna.Id));
        var after = await Page();
        Assert.DoesNotContain("/settings/google/ai-calendar", after);
        Assert.Matches("AI plan|KI-Plan", after);
    }
}

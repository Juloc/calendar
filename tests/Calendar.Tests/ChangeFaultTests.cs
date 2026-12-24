using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Plans;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>Ways something could get lost when a change is taken back or the connection is made again. Every name and text is made up.</summary>
public class ChangeFaultTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record World(TestDb Db, TestApp App, Person Anna) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public T Svc<T>() where T : class, IService => App.Svc<T>();
        public async Task Sync() { await Db.Data.ExecAsync("update google_calendar set next_sync_at = now() where user_id = $1", Ct, Anna.Id); await App.Worker.RunOnceAsync(Ct); }
        public Task<string?> GoogleId(bool ai) => Db.Data.ScalarAsync<string?>("select google_id from google_calendar where user_id = $1 and is_own and is_ai = $2", Ct, Anna.Id, ai);
        public Task<long> Count(string sql, params object?[] args) => Db.Data.ScalarAsync<long>(sql, Ct, args);
        public IReadOnlyList<string> Titles(string? calendar) => [.. App.Google.EventsOf(Anna.Email, calendar!).Select(e => e.Title).Order(StringComparer.Ordinal)];
    }

    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        await app.Services.GetRequiredService<Base.Accounts.OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        Assert.Equal("ok", await anna.ConnectAsync());
        return new World(db, app, anna);
    }

    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static DateTimeOffset Tomorrow(int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(hour), TimeSpan.Zero);
    private static AddEntryInput Input(string title, int hour) => new(title, Tomorrow(hour).ToString("o"), Tomorrow(hour + 1).ToString("o"));
    private static MoveEntryInput Move(Guid id, string title, int hour) => new(id, title, Tomorrow(hour).ToString("o"), Tomorrow(hour + 1).ToString("o"));

    /// <summary>The archive row of an AI delete, as the app writes it.</summary>
    private static string Archived(EntryRow e) => new JsonObject
    {
        ["calendarId"] = e.CalendarId?.ToString("D"), ["origin"] = e.Origin, ["kind"] = e.Kind, ["title"] = e.Title, ["start"] = e.StartsAt.ToString("o"), ["end"] = e.EndsAt.ToString("o"),
        ["allDay"] = e.AllDay, ["zone"] = e.Zone, ["busy"] = e.Busy, ["pinned"] = e.Pinned, ["state"] = e.State,
    }.ToJsonString();

    [Theory]
    [InlineData("toast")]
    [InlineData("archive")]
    public async Task A_change_that_still_waited_when_the_entry_was_deleted_reaches_Google_after_the_undo(string way)
    {
        await using var w = await StartAsync();
        var own = await w.GoogleId(false);
        var made = Ok(await w.Anna.Run(w.Svc<AddEntry>(), Input("First (example)", 9)));
        await w.Sync();
        Ok(await w.Anna.Run(w.Svc<MoveEntry>(), Move(made.Id, "Second (example)", 10)));
        var row = (await w.App.Services.GetRequiredService<EntryStore>().FindAsync(w.Anna.Id, made.Id, Ct))!;
        Ok(await w.Anna.Run(w.Svc<DeleteEntry>(), made.Id));
        if (way == "toast") Ok(await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(made.Id, null)));
        else Ok(await w.Anna.Run(w.Svc<RestoreEntry>(), new AiArchived("entry", made.Id.ToString("D"), Archived(row))));
        await w.Sync();
        Assert.Equal(["Second (example)"], w.Titles(own));
    }

    [Fact]
    public async Task A_disconnect_that_keeps_the_calendar_and_a_reconnect_leave_every_entry_once_here_and_at_Google()
    {
        await using var w = await StartAsync();
        Ok(await w.Anna.Run(w.Svc<MakeAiCalendar>(), new MakeAiCalendarInput()));
        var own = await w.GoogleId(false);
        var ai = await w.GoogleId(true);
        Ok(await w.Anna.Run(w.Svc<AddEntry>(), Input("Hand (example)", 9)));
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<AddPlanEntry>(), Input("By the AI (example)", 10)));
        w.App.Google.AddEvent(w.Anna.Email, own!, "Typed own (example)", Tomorrow(11), Tomorrow(12));
        w.App.Google.AddEvent(w.Anna.Email, ai!, "Typed ai (example)", Tomorrow(12), Tomorrow(13));
        await w.Sync();
        var gone = Ok(await w.Anna.Run(w.Svc<AddEntry>(), Input("Deleted unsent (example)", 14)));
        var edited = Ok(await w.Anna.Run(w.Svc<AddEntry>(), Input("Edited before (example)", 15)));
        await w.Sync();
        Ok(await w.Anna.Run(w.Svc<DeleteEntry>(), gone.Id));                                                    // the delete still waits at the disconnect
        Ok(await w.Anna.Run(w.Svc<AddEntry>(), Input("Never sent (example)", 16)));

        Assert.True((await w.Anna.DisconnectAsync()).Ok);
        Ok(await w.Anna.Run(w.Svc<MoveEntry>(), Move(edited.Id, "Edited while away (example)", 15)));           // the person goes on while disconnected
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        await w.Sync();
        await w.Sync();

        string[] mine = ["Edited while away (example)", "Hand (example)", "Never sent (example)", "Typed own (example)"];
        string[] its = ["By the AI (example)", "Typed ai (example)"];
        Assert.Equal(mine, w.Titles(own));
        Assert.Equal(its, w.Titles(ai));
        var rows = await w.Db.Data.QueryAsync("select title from entry where user_id = $1 and deleted_at is null", r => r.GetString(0), Ct, w.Anna.Id);
        Assert.Equal(mine.Concat(its).Order(StringComparer.Ordinal), rows.Order(StringComparer.Ordinal));
        Assert.Equal(0, await w.Count("select count(*) from entry where user_id = $1 and calendar_id is null and deleted_at is null", w.Anna.Id));
    }

    [Fact]
    public async Task Making_the_calendar_again_through_the_tool_door_never_makes_the_AIs()
    {
        await using var w = await StartAsync();
        Ok(await w.Anna.Run(w.Svc<MakeAiCalendar>(), new MakeAiCalendarInput()));
        var own = await w.GoogleId(false);
        var ai = await w.GoogleId(true);
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<AddPlanEntry>(), Input("Waits (example)", 9)));
        Ok(await w.Anna.Run(w.Svc<AddEntry>(), Input("Own waits (example)", 10)));
        w.App.Google.RemoveCalendarFromList(w.Anna.Email, own!);
        w.App.Google.RemoveCalendarFromList(w.Anna.Email, ai!);
        await w.Db.Data.ExecAsync("update outbox set attempts = 3, last_error = 'NotFound'", Ct);
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<RecreateOwnCalendar>(), new None()));
        Assert.NotEqual(own, await w.GoogleId(false));
        Assert.Equal(ai, await w.GoogleId(true));
    }

    [Fact]
    public async Task A_move_of_a_series_leaves_the_dates_taken_out_alone_and_its_undo_keeps_them()
    {
        await using var w = await StartAsync();
        Ok(await w.Anna.Run(w.Svc<MakeAiCalendar>(), new MakeAiCalendarInput()));
        var made = Ok(await w.Anna.RunVia(Via.Platform, w.Svc<AddPlanEntry>(), Input("Series (example)", 9) with { Recur = "FREQ=DAILY" }));
        var day = DateOnly.FromDateTime(Tomorrow(9).UtcDateTime).AddDays(2);
        Ok(await w.Anna.Run(w.Svc<DeleteOccurrence>(), new OccurrenceRef(made.Id, day.ToString("yyyy-MM-dd"))));
        async Task<string> Ex() => (await w.Db.Data.ScalarAsync<string>("select exdates::text from entry where id = $1", Ct, made.Id))!;
        var before = await Ex();
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<MovePlanEntry>(), Move(made.Id, "Series later (example)", 11)));                 // without a repeat: the entry becomes a single one
        Assert.Equal(before, await Ex());
        Ok(await w.Anna.RunVia(Via.Platform, w.Svc<UndoMovePlanEntry>(), made.Id));
        Assert.Equal(before, await Ex());
    }

    [Fact]
    public async Task A_new_title_that_still_waited_when_a_run_removed_the_block_reaches_Google_after_the_undo()
    {
        await using var w = await StartAsync();
        Ok(await w.Anna.Run(w.Svc<AddRoutine>(), PlanWorld.Walk()));
        var plans = w.App.Services.GetRequiredService<PlanStore>();
        Ok(await w.Anna.Run(w.Svc<PlanNow>(), new None()));
        await w.Sync();
        var from = DateTimeOffset.UtcNow.AddDays(-1);
        var block = (await plans.ExistingAsync(w.Anna.Id, from, from.AddDays(30), Ct)).OrderByDescending(b => b.Start).First();
        await plans.ApplyAsync(w.Anna.Id, "event", "Europe/Berlin", block.CalendarId, [], [], [], null, DateTimeOffset.UtcNow, Ct, [new PlanStore.Renamed(block, "Renamed (example)")]);
        var run = await plans.ApplyAsync(w.Anna.Id, "event", "Europe/Berlin", block.CalendarId, [], [], [new PlanStore.Removed(block with { Title = "Renamed (example)" }, "no_longer_fits")], null, DateTimeOffset.UtcNow, Ct);
        Ok(await w.Anna.Run(w.Svc<UndoRun>(), run!.Value));
        await w.Sync();
        Assert.Contains("Renamed (example)", w.Titles(await w.GoogleId(false)));
    }
}

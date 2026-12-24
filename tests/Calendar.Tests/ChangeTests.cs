using System.Net;
using System.Text.Json;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Plans;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>The journal of changes, the list and taking one change back (ARCHITECTURE.md 3.8). Every name and text is made up.</summary>
public class ChangeTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public T Svc<T>() where T : class, IService => App.Svc<T>();
        public async Task Sync() { await Db.Data.ExecAsync("update google_calendar set next_sync_at = now()", Ct); await App.Worker.RunOnceAsync(Ct); }
        public Task<long> Rows(Person p) => Db.Data.ScalarAsync<long>("select count(*) from entry_change where user_id = $1", Ct, p.Id);
        public Task<long> Last(Person p, Guid entry) => Db.Data.ScalarAsync<long>("select max(id) from entry_change where user_id = $1 and entry_id = $2", Ct, p.Id, entry);
        public async Task<EntryRow> Row(Person p, Guid id) => (await App.Services.GetRequiredService<EntryStore>().FindAsync(p.Id, id, Ct))!;
        public async Task<ChangesView> List(Person p, ChangesInput? input = null) => Ok(await p.Run(Svc<ReadChanges>(), input ?? new()));
        public async Task<ChangesView> ListAsAi(Person p, ChangesInput? input = null) => Ok(await p.RunVia(Via.Platform, Svc<ReadChanges>(), input ?? new()));
    }

    private static async Task<World> StartAsync(bool aiCalendar = true)
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        await app.Services.GetRequiredService<Base.Accounts.OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        foreach (var p in new[] { anna, ben }) Assert.Equal("ok", await p.ConnectAsync());
        var w = new World(db, app, anna, ben);
        if (aiCalendar) Ok(await anna.Run(w.Svc<MakeAiCalendar>(), new MakeAiCalendarInput()));
        return w;
    }

    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static DateTimeOffset Tomorrow(int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(hour), TimeSpan.Zero);
    private static string Day(int ahead) => DateOnly.FromDateTime(Tomorrow(9).UtcDateTime).AddDays(ahead).ToString("yyyy-MM-dd");
    private static AddEntryInput Input(string title, int hour) => new(title, Tomorrow(hour).ToString("o"), Tomorrow(hour + 1).ToString("o"));
    private static MoveEntryInput Move(Guid id, string title, int hour) => new(id, title, Tomorrow(hour).ToString("o"), Tomorrow(hour + 1).ToString("o"));
    private static string Values(EntryRow e) => JsonSerializer.Serialize(e with { GoogleEventId = null, GoogleEtag = null, GoogleUpdated = null, Pending = false });

    [Fact]
    public async Task The_list_names_only_what_really_changed_a_longer_end_and_no_rule_that_means_the_same_dates()
    {
        await using var w = await StartAsync();
        var p = w.Anna;
        var one = Ok(await p.Run(w.Svc<AddEntry>(), Input("Swim (example)", 12)));
        Ok(await p.Run(w.Svc<MoveEntry>(), new MoveEntryInput(one.Id, "Swim (example)", Tomorrow(12).ToString("o"), Tomorrow(14).ToString("o"))));
        var html = await p.GetPageAsync("/changes");
        Assert.Matches("(Ende von|end from) [^<]*?[0-9]{2}:[0-9]{2} (auf|to) [0-9]{2}:[0-9]{2}", html);          // with its day
        Assert.DoesNotMatch("Swim \\(example\\) (verschoben|moved)", html);

        var series = Ok(await p.Run(w.Svc<AddEntry>(), Input("Choir (example)", 11) with { Recur = "FREQ=WEEKLY" }));
        Ok(await p.Run(w.Svc<MoveEntry>(), Move(series.Id, "Band (example)", 11) with { Recur = "FREQ=WEEKLY;BYDAY=" + Recurrence.Code(Tomorrow(11).DayOfWeek) }));
        var changed = (await w.List(p)).Items[0].Lines[0].Changed;
        Assert.Contains("title", changed);
        Assert.DoesNotContain("recur", changed);
    }

    [Fact]
    public async Task Every_write_of_the_person_and_the_AI_leaves_one_row_per_entry()
    {
        await using var w = await StartAsync();
        var p = w.Anna;
        long expected = 0;
        async Task One(string what, Func<Task> write, int rows = 1)
        {
            await write();
            expected += rows;
            Assert.Equal((what, expected), (what, await w.Rows(p)));
        }
        EntryDto own = null!, ai = null!, series = null!;
        await One("add", async () => own = Ok(await p.Run(w.Svc<AddEntry>(), Input("Own (example)", 9))));
        await One("move", async () => Ok(await p.Run(w.Svc<MoveEntry>(), Move(own.Id, "Own moved (example)", 10))));
        await One("delete", async () => Ok(await p.Run(w.Svc<DeleteEntry>(), own.Id)));
        await One("undo delete", async () => Ok(await p.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(own.Id, null))));
        await One("undo add", async () => Ok(await p.Run(w.Svc<UndoAddEntry>(), own.Id)));
        await One("series", async () => series = Ok(await p.Run(w.Svc<AddEntry>(), Input("Series (example)", 11) with { Recur = "FREQ=DAILY" })));
        await One("one only", async () => Ok(await p.Run(w.Svc<MoveOccurrence>(), new MoveOccurrenceInput(new OccurrenceRef(series.Id, Day(1)), Input("One (example)", 13)))), 2);
        await One("delete one", async () => Ok(await p.Run(w.Svc<DeleteOccurrence>(), new OccurrenceRef(series.Id, Day(2)))));
        await One("undo delete one", async () => Ok(await p.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(series.Id, Day(2)))));
        await One("delete one again", async () => Ok(await p.Run(w.Svc<DeleteOccurrence>(), new OccurrenceRef(series.Id, Day(3)))));
        await One("restore one", async () => Ok(await p.Run(w.Svc<RestoreOccurrence>(), new AiArchived("occurrence", "x", $$"""{"seriesId":"{{series.Id}}","date":"{{Day(3)}}"}"""))));
        await One("ai add", async () => ai = Ok(await p.RunVia(Via.Platform, w.Svc<AddPlanEntry>(), Input("AI (example)", 15))));
        await One("ai move", async () => Ok(await p.RunVia(Via.Platform, w.Svc<MovePlanEntry>(), Move(ai.Id, "AI moved (example)", 16))));
        await One("ai undo move", async () => Ok(await p.RunVia(Via.Platform, w.Svc<UndoMovePlanEntry>(), ai.Id)));
        await One("ai delete", async () => Ok(await p.RunVia(Via.Platform, w.Svc<DeletePlanEntry>(), ai.Id)));
        await One("ai undo delete", async () => Ok(await p.RunVia(Via.Platform, w.Svc<UndoDeletePlanEntry>(), ai.Id)));
        var archive = $$"""{"calendarId":null,"origin":"hand","kind":"event","title":"Back (example)","start":"{{Tomorrow(17):o}}","end":"{{Tomorrow(18):o}}","allDay":false,"zone":"Europe/Berlin","busy":true,"pinned":true,"state":"planned"}""";
        await One("restore", async () => Ok(await p.Run(w.Svc<RestoreEntry>(), new AiArchived("entry", Guid.CreateVersion7().ToString("D"), archive))));
        await One("undo change", async () => Ok(await p.Run(w.Svc<UndoChange>(), new UndoChangeInput(await w.Last(p, ai.Id)))));
        await One("nothing changed", async () => Ok(await p.Run(w.Svc<MoveEntry>(), Move(series.Id, "Series (example)", 11) with { KeepRepeat = true })), 0);

        Ok(await p.Run(w.Svc<AddRoutine>(), PlanWorld.Walk()));
        Ok(await p.Run(w.Svc<PlanNow>(), new None()));
        Assert.Equal(expected, await w.Rows(p));                                                            // the planner keeps its own list
        var run = Ok(await p.Run(w.Svc<ReadPlanRuns>(), new None()))[0];
        var block = await w.Db.Data.ScalarAsync<Guid>("select entry_id from plan_change where run_id = $1 order by id limit 1", Ct, run.Id);
        await One("block done", async () => Ok(await p.Run(w.Svc<SetBlockState>(), new BlockStateInput(block, "done"))));
        await One("block open", async () => Ok(await p.Run(w.Svc<SetBlockState>(), new BlockStateInput(block, "planned"))));
        var made = Ok(await p.Run(w.Svc<ReadPlanRun>(), run.Id)).Changes.Count;
        await One("undo run", async () => Ok(await p.Run(w.Svc<UndoRun>(), run.Id)), made);
    }

    [Fact]
    public async Task Each_undo_restores_every_value_here_and_at_Google_and_refuses_what_was_changed_since()
    {
        await using var w = await StartAsync();
        var p = w.Anna;
        var calendar = (await w.Db.Data.ScalarAsync<string>("select google_id from google_calendar where user_id = $1 and is_own and not is_ai", Ct, p.Id))!;
        string[] Titles() => [.. w.App.Google.EventsOf(p.Email, calendar).Select(e => e.Title)];
        var made = Ok(await p.Run(w.Svc<AddEntry>(), new AddEntryInput("Full (example)", Tomorrow(9).ToString("o"), Tomorrow(10).ToString("o"), Busy: false, Kind: "appointment",
            Location: "Room (example)", Notes: "Note (example)", Color: "grape", Recur: "FREQ=WEEKLY", RemindMinutes: 30)));
        var created = await w.Last(p, made.Id);
        await w.Sync();
        var first = Values(await w.Row(p, made.Id));

        Ok(await p.Run(w.Svc<MoveEntry>(), Move(made.Id, "Plain (example)", 14)));
        var moved = await w.Last(p, made.Id);
        await w.Sync();
        Ok(await p.Run(w.Svc<UndoChange>(), new UndoChangeInput(moved)));
        Assert.Equal(first, Values(await w.Row(p, made.Id)));
        await w.Sync();
        Assert.Equal(["Full (example)"], Titles());
        Assert.Equal("calendar.already_undone", (await p.Run(w.Svc<UndoChange>(), new UndoChangeInput(moved))).Error!.Code);
        // the taking back is a change itself
        var undoRow = await w.Last(p, made.Id);
        Assert.True(undoRow > moved);

        Ok(await p.Run(w.Svc<DeleteEntry>(), made.Id));
        var deleted = await w.Last(p, made.Id);
        await w.Sync();
        Assert.Empty(Titles());
        Ok(await p.Run(w.Svc<UndoChange>(), new UndoChangeInput(deleted)));
        Assert.Equal(first, Values(await w.Row(p, made.Id)));
        await w.Sync();
        Assert.Equal(["Full (example)"], Titles());

        // it is as the add left it again, until it is changed
        Ok(await p.Run(w.Svc<MoveEntry>(), Move(made.Id, "Later (example)", 16)));
        Assert.Equal("calendar.changed_since", (await p.Run(w.Svc<UndoChange>(), new UndoChangeInput(created))).Error!.Code);
    }

    [Fact]
    public async Task An_entry_changed_since_is_not_touched_and_a_series_day_and_a_purged_entry_come_back()
    {
        await using var w = await StartAsync(aiCalendar: false);
        var p = w.Anna;
        var made = Ok(await p.Run(w.Svc<AddEntry>(), Input("One (example)", 9)));
        Ok(await p.Run(w.Svc<MoveEntry>(), Move(made.Id, "Two (example)", 10)));
        var two = await w.Last(p, made.Id);
        Ok(await p.Run(w.Svc<MoveEntry>(), Move(made.Id, "Three (example)", 11)));
        var before = Values(await w.Row(p, made.Id));
        Assert.Equal("calendar.changed_since", (await p.Run(w.Svc<UndoChange>(), new UndoChangeInput(two))).Error!.Code);
        Assert.Equal(before, Values(await w.Row(p, made.Id)));

        var series = Ok(await p.Run(w.Svc<AddEntry>(), Input("Series (example)", 12) with { Recur = "FREQ=DAILY" }));
        Ok(await p.Run(w.Svc<DeleteOccurrence>(), new OccurrenceRef(series.Id, Day(2))));
        Ok(await p.Run(w.Svc<UndoChange>(), new UndoChangeInput(await w.Last(p, series.Id))));
        Assert.Empty((await w.Row(p, series.Id)).Exdates ?? []);

        Ok(await p.Run(w.Svc<DeleteEntry>(), made.Id));
        var deleted = await w.Last(p, made.Id);
        var gone = Values(await w.Row(p, made.Id));
        await w.Db.Data.ExecAsync("delete from entry where id = $1", Ct, made.Id);                          // the bin removed it
        Ok(await p.Run(w.Svc<UndoChange>(), new UndoChangeInput(deleted)));
        var back = await w.Row(p, made.Id);
        Assert.Equal(("Three (example)", (DateTimeOffset?)null), (back.Title, back.DeletedAt));
        Assert.NotEqual(gone, Values(back));
    }

    [Fact]
    public async Task A_person_never_sees_or_undoes_another_persons_change()
    {
        await using var w = await StartAsync();
        var made = Ok(await w.Anna.Run(w.Svc<AddEntry>(), Input("Annas (example)", 9)));
        var row = await w.Last(w.Anna, made.Id);
        Ok(await w.Anna.Run(w.Svc<AddRoutine>(), PlanWorld.Walk()));
        Ok(await w.Anna.Run(w.Svc<PlanNow>(), new None()));
        var planned = await w.Db.Data.ScalarAsync<long>("select min(id) from plan_change where user_id = $1", Ct, w.Anna.Id);

        foreach (var input in new[] { new ChangesInput(), new ChangesInput(Deleted: true), new ChangesInput("planner"), new ChangesInput("ai") })
            Assert.Empty((await w.List(w.Ben, input)).Items);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoChange>(), new UndoChangeInput(row))).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoChange>(), new UndoChangeInput(planned, true))).Error!.Kind);
        Assert.Null((await w.Row(w.Anna, made.Id)).DeletedAt);
    }

    [Fact]
    public async Task A_tool_takes_back_only_changes_of_the_AIs_own_calendar()
    {
        await using var w = await StartAsync();
        var p = w.Anna;
        var own = Ok(await p.RunVia(Via.Platform, w.Svc<AddEntry>(), Input("Own (example)", 9)));
        var created = await w.Last(p, own.Id);
        await w.Db.Data.ExecAsync("update google_calendar set ai_edit = false where user_id = $1 and is_own and not is_ai", Ct, p.Id);          // the person took the right back
        Assert.Equal("calendar.not_free", (await p.RunVia(Via.Platform, w.Svc<UndoChange>(), new UndoChangeInput(created))).Error!.Code);
        Ok(await p.Run(w.Svc<DeleteEntry>(), own.Id));
        Assert.Equal("calendar.only_ai_calendar", (await p.RunVia(Via.Platform, w.Svc<UndoChange>(), new UndoChangeInput(await w.Last(p, own.Id)))).Error!.Code);
        Assert.NotNull((await w.Row(p, own.Id)).DeletedAt);
        Ok(await p.Run(w.Svc<AddRoutine>(), PlanWorld.Walk()));
        Ok(await p.Run(w.Svc<PlanNow>(), new None()));
        var planned = await w.Db.Data.ScalarAsync<long>("select min(id) from plan_change where user_id = $1", Ct, p.Id);
        Assert.Equal("calendar.only_ai_calendar", (await p.RunVia(Via.Platform, w.Svc<UndoChange>(), new UndoChangeInput(planned, true))).Error!.Code);
        // the person takes the same one back on the page
        Ok(await p.Run(w.Svc<UndoChange>(), new UndoChangeInput(planned, true)));
        Assert.Equal("calendar.already_undone", (await p.Run(w.Svc<UndoChange>(), new UndoChangeInput(planned, true))).Error!.Code);

        var ai = Ok(await p.RunVia(Via.Platform, w.Svc<AddPlanEntry>(), Input("AI (example)", 15)));
        Ok(await p.RunVia(Via.Platform, w.Svc<UndoChange>(), new UndoChangeInput(await w.Last(p, ai.Id))));
        Assert.NotNull((await w.Row(p, ai.Id)).DeletedAt);
        Assert.Equal(Danger.Routine, w.Svc<UndoChange>().Info.Danger);
    }

    [Fact]
    public async Task The_list_is_newest_first_pages_and_filters_and_keeps_hidden_words_hidden()
    {
        await using var w = await StartAsync();
        var p = w.Anna;
        var own = Ok(await p.Run(w.Svc<AddEntry>(), Input("Own (example)", 9)));
        var ai = Ok(await p.RunVia(Via.Platform, w.Svc<AddPlanEntry>(), Input("AI (example)", 10)));
        Ok(await p.Run(w.Svc<MoveEntry>(), Move(own.Id, "Own later (example)", 11)));
        Ok(await p.Run(w.Svc<AddRoutine>(), PlanWorld.Walk()));
        Ok(await p.Run(w.Svc<PlanNow>(), new None()));
        Ok(await p.Run(w.Svc<DeleteEntry>(), own.Id));

        var all = (await w.List(p)).Items;
        Assert.Equal(all.OrderByDescending(i => i.At).Select(i => i.At), all.Select(i => i.At));
        Assert.Equal(5, all.Count);
        Assert.Single((await w.List(p, new("ai"))).Items);
        Assert.Equal(3, (await w.List(p, new("person"))).Items.Count);
        Assert.NotNull(Assert.Single((await w.List(p, new("planner"))).Items).RunId);
        var moved = (await w.List(p, new("person"))).Items[1].Lines[0];
        Assert.Equal(("Own later (example)", "Own (example)", Tomorrow(9)), (moved.Title, moved.OldTitle, moved.OldStart));

        var seen = new List<ChangeItem>();
        string? cursor = null;
        do
        {
            var page = await w.List(p, new(Cursor: cursor, Limit: 2));
            seen.AddRange(page.Items);
            cursor = page.Next;
        } while (cursor is not null);
        Assert.Equal(all.Select(i => i.At), seen.Select(i => i.At));

        var bin = await w.List(p, new(Deleted: true));
        Assert.Equal((1, "Own later (example)", true), (bin.InBin, bin.Items.Single().Lines[0].Title, bin.Items.Single().InBin));
        Assert.Equal(ErrorKind.Invalid, (await p.Run(w.Svc<ReadChanges>(), new ChangesInput("nobody"))).Error!.Kind);

        // an entry that now lies in a read calendar: its words are the person's to open
        var read = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, chosen, ai_visibility) values ($1, $2, 'family@example.com', 'Family (example)', 'reader', true, 'busy')", Ct, read, p.Id);
        await w.Db.Data.ExecAsync("update entry set calendar_id = $2 where id = $1", Ct, ai.Id, read);
        var busy = JsonSerializer.Serialize(await w.ListAsAi(p));
        Assert.DoesNotContain("AI (example)", busy);
        Assert.Contains("AI (example)", JsonSerializer.Serialize(await w.List(p)));
        Assert.Single((await w.ListAsAi(p, new("ai"))).Items);
        await w.Db.Data.ExecAsync("update google_calendar set ai_visibility = 'none' where id = $1", Ct, read);
        Assert.Empty((await w.ListAsAi(p, new("ai"))).Items);
    }

    [Fact]
    public async Task The_page_lists_takes_back_and_brings_back_without_script_and_old_rows_go()
    {
        await using var w = await StartAsync();
        var p = w.Anna;
        var made = Ok(await p.Run(w.Svc<AddEntry>(), Input("Cinema (example)", 20)));
        Ok(await p.Run(w.Svc<DeleteEntry>(), made.Id));
        async Task<(HttpStatusCode Status, string Html, string? To)> Get(string url)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Add("Cookie", p.Cookie);
            var res = await p.Http.SendAsync(req);
            return (res.StatusCode, await res.Content.ReadAsStringAsync(), res.Headers.Location?.ToString());
        }
        async Task Post(params (string, string)[] fields)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/changes") { Content = new FormUrlEncodedContent([new("_token", await p.FormTokenAsync()), .. fields.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2))]) };
            req.Headers.Add("Cookie", p.Cookie);
            req.Headers.Add("Origin", TestApp.Origin);
            var res = await p.Http.SendAsync(req);
            Assert.Equal(HttpStatusCode.SeeOther, res.StatusCode);
        }
        var page = await Get("/changes");
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("Cinema (example)", page.Html);
        Assert.Contains("Cinema (example)", (await Get("/changes?deleted=1")).Html);
        await Post(("do", "restore"), ("entry", made.Id.ToString("D")));
        Assert.Null((await w.Row(p, made.Id)).DeletedAt);
        await Post(("do", "undo"), ("id", (await w.Last(p, made.Id)).ToString()));
        Assert.NotNull((await w.Row(p, made.Id)).DeletedAt);
        var other = Guid.CreateVersion7();
        Assert.Equal("/changes?run=" + other.ToString("D"), (await Get("/plan/runs/" + other)).To);

        await w.Db.Data.ExecAsync("update entry_change set at = now() - interval '91 days'", Ct);
        await w.App.Services.GetRequiredService<PlanStore>().PurgeOldRunsAsync(Ct);
        Assert.Equal(0, await w.Rows(p));
    }

    /// <summary>A new place that writes entries fails here until it is journalled (or is one that must not be: Google's side, fixed dates, the planner).</summary>
    [Fact]
    public void Entries_are_written_only_by_the_places_the_journal_knows()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "src", "Calendar"))) root = root.Parent;
        Assert.NotNull(root);
        var writes = new System.Text.RegularExpressions.Regex(@"\b(insert into|update|delete from) entry\b(?!_)");
        var found = Directory.EnumerateFiles(Path.Combine(root.FullName, "src", "Calendar"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar) && writes.IsMatch(File.ReadAllText(f)))
            .Select(Path.GetFileName).Order(StringComparer.Ordinal);
        string[] known =
        [
            "EntryStore.cs",   // what Google answered and the planner's housekeeping: not a person's write
            "EntryWrites.cs",  // the person and the tools: journalled
            "EntryWrites.Google.cs",  // the same, into a Google calendar of the person's own
            "EntryWrites.Import.cs",  // a calendar file read in: one line of the journal for the whole of it (import_run, import_change)
            "EntryWrites.Split.cs",   // the same, "this and all following"
            "FixedStore.cs",   // fixed dates (feeds, birthdays, other apps): read only entries of a source
            "GoogleStore.Accounts.cs",  // one account's disconnect and which account a shared calendar is read through
            "GoogleStore.cs",  // connect and disconnect
            "PlanStore.cs",    // the planner's runs (plan_change); taking one back is journalled
            "TaskBlocks.cs",   // a block's state, only through EntryWrites
        ];
        Assert.Equal(known.Order(StringComparer.Ordinal), found!);
    }
}

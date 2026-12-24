using System.Net;
using System.Text.Json;
using Base.Accounts;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Plans;
using Calendar.Services;
using Calendar.TodoLine;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>To-Do's open items as time blocks, the slot that is told back and the tick that counts there (docs/ARCHITECTURE.md, "To-Do blocks"), against a stand-in of the door that answers as To-Do's ARCHITECTURE section 9 says.</summary>
public class TodoBlockTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Origin = "https://todo.example.com";

    private sealed record Item(Guid Id, string Sub, string Title, string? Due, int? Minutes, bool Splittable)
    {
        public string Occurrence { get; init; } = "-";
        public string? NotBefore { get; init; }
    }
    private sealed record Report(Guid Id, string Sub, string State, DateTimeOffset? Start, DateTimeOffset? End);

    /// <summary>The door: every read is a full one; progress is kept as To-Do keeps it (a done item is not open and has no slot).</summary>
    private sealed class Door
    {
        public List<Item> Items { get; } = [];
        public HashSet<Guid> Done { get; } = [];
        public Dictionary<(string Sub, Guid Id), (DateTimeOffset, DateTimeOffset)> Slots { get; } = [];
        public List<Report> Calls { get; } = [];
        public HttpStatusCode? Fails { get; set; }                                  // every call answers this
        public bool NewerTick { get; set; }                                         // "undone" answers 409 item.changed

        public Door(TestApp app) => app.Todo.Respond = url => Answer(url, app.Todo.Sent[^1].Body);

        private (HttpStatusCode, string) Answer(string url, string body)
        {
            if (Fails is { } f) return (f, "");
            if (url.Contains("/api/v1/plannable"))
            {
                var people = Items.Select(i => i.Sub).Distinct().Select(sub => new
                {
                    sub,
                    items = Items.Where(i => i.Sub == sub && !Done.Contains(i.Id)).Select(i => new { id = i.Id, occurrence = i.Occurrence, version = 1, title = i.Title, minutes = i.Minutes, splittable = i.Splittable, dueOn = i.Due, notBefore = i.NotBefore, priority = 2, state = "open" }),
                });
                return (HttpStatusCode.OK, JsonSerializer.Serialize(new { cursor = "c", full = true, people, gone = Array.Empty<Guid>() }));
            }
            var id = Guid.Parse(url.Split("/items/")[1].Split('/')[0]);
            using var doc = JsonDocument.Parse(body);
            var o = doc.RootElement;
            var (who, state) = (o.GetProperty("sub").GetString()!, o.GetProperty("state").GetString()!);
            DateTimeOffset? At(string name) => o.TryGetProperty(name, out var v) ? v.GetDateTimeOffset() : null;
            Calls.Add(new(id, who, state, At("start"), At("end")));
            if (!Items.Any(i => i.Id == id && i.Sub == who)) return (HttpStatusCode.NotFound, "");
            static (HttpStatusCode, string) Said(string state, bool changed) => (HttpStatusCode.OK, JsonSerializer.Serialize(new { state, changed }));
            switch (state)
            {
                case "done":
                    Slots.Remove((who, id));
                    return Said("done", Done.Add(id));
                case "undone":
                    if (NewerTick) return (HttpStatusCode.Conflict, "");
                    var had = Done.Remove(id);
                    return Said("open", had);
                default:
                    if (At("start") is { } start && At("end") is { } end) { var same = Slots.TryGetValue((who, id), out var s) && s == (start, end); Slots[(who, id)] = (start, end); return Said("planned", !same); }
                    return Said("planned", Slots.Remove((who, id)));
            }
        }
    }

    private sealed record World(PlanWorld Plan, Door Door, TodoSyncWorker Sync) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Plan.DisposeAsync();
        public Task<string> Read() => Sync.RunOnceAsync(Ct);

        public Guid Add(string sub, string title, int minutes = 30, int? dueIn = null, bool splittable = false)
        {
            var id = Guid.CreateVersion7();
            Door.Items.Add(new(id, sub, title, dueIn is { } d ? PlanWorld.TodayLocal().AddDays(d).ToString("yyyy-MM-dd") : null, minutes, splittable));
            return id;
        }

        /// <summary>Read, plan, tell: what happens after an item appears.</summary>
        public async Task Lay()
        {
            await Read();
            await Plan.Run(Plan.Anna);
            await Read();
        }

        public async Task<List<EntryDto>> Blocks(Person? p = null) => (await Plan.Entries(p ?? Plan.Anna)).Mine.Where(e => e.Origin == "task").OrderBy(e => e.Start).ToList();
        public Task<Result<EntryDto>> Mark(Guid block, string state) => Plan.Anna.Run(Plan.Svc<SetBlockState>(), new BlockStateInput(block, state));
        public Task<Result<None>> Tick(Person p, Guid item, bool done) => p.Run(Plan.Svc<TickTodo>(), new TodoTickInput(item, "-", done));
        public int Told(string state) => Door.Calls.Count(c => c.State == state);
    }

    private static async Task ConnectAsync(PlanWorld w, string[] scopes)
    {
        var store = w.App.Services.GetRequiredService<AppConnectionStore>();
        await w.App.Db.InTransactionAsync(async (conn, tx) =>
            await store.SaveAsync(SqlTx.Over(conn, tx), Origin, ConnectionKind.App, "To-Do", Origin, "key-example-123", scopes, "todo", null, null, null, null, null, null, Ct), Ct);
    }

    private static async Task<World> StartAsync(bool connect = true)
    {
        var w = await PlanWorld.StartAsync();
        await w.Db.Data.ExecAsync("update users set hub_sub = 'sub-anna' where id = $1", Ct, w.Anna.Id);
        await w.Db.Data.ExecAsync("update users set hub_sub = 'sub-ben' where id = $1", Ct, w.Ben.Id);
        if (connect) await ConnectAsync(w, ["plan"]);
        return new World(w, new Door(w.App), w.App.Services.GetRequiredService<TodoSyncWorker>());
    }

    [Fact]
    public async Task An_open_item_is_laid_as_a_block_and_its_slot_is_told_once()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Sort the cellar (example)", 45, dueIn: 5);
        await w.Lay();
        var block = Assert.Single(await w.Blocks());
        Assert.Equal("Sort the cellar (example)", block.Title);
        Assert.Equal(45, (block.End - block.Start).TotalMinutes);
        var told = Assert.Single(w.Door.Calls);
        Assert.Equal((item, "sub-anna", "planned"), (told.Id, told.Sub, told.State));
        Assert.Equal((block.Start, block.End), (told.Start!.Value, told.End!.Value));
        await w.Plan.Run(w.Plan.Anna);
        await w.Read();
        Assert.Single(w.Door.Calls);                                                        // the same slot is not told again
    }

    [Fact]
    public async Task A_block_the_person_moved_stays_and_is_told_and_goes_when_the_item_is_done_there()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Call the office (example)", dueIn: 5);
        await w.Lay();
        var block = Assert.Single(await w.Blocks());
        var (start, end) = (PlanWorld.At(2, 15), PlanWorld.At(2, 15, 30));
        PlanWorld.Ok(await w.Plan.Anna.Run(w.Plan.Svc<MoveEntry>(), new MoveEntryInput(block.Id, block.Title!, start.ToString("o"), end.ToString("o"))));
        await w.Plan.Run(w.Plan.Anna);
        await w.Read();
        Assert.Equal(start, Assert.Single(await w.Blocks()).Start);                          // it stays where it was put
        Assert.Equal((start, end), (w.Door.Calls[^1].Start!.Value, w.Door.Calls[^1].End!.Value));
        w.Door.Done.Add(item);
        await w.Read();
        Assert.Empty(await w.Blocks());
        Assert.Null(w.Door.Calls[^1].Start);                                                 // planned without times
    }

    [Fact]
    public async Task A_dropped_item_and_a_moved_due_day_take_the_block_away()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Water the plants (example)", dueIn: 3);
        await w.Lay();
        var first = Assert.Single(await w.Blocks());
        w.Door.Items[0] = w.Door.Items[0] with { Due = PlanWorld.TodayLocal().AddDays(9).ToString("yyyy-MM-dd") };
        await w.Read();
        Assert.Empty(await w.Blocks());                                                      // moved there
        await w.Plan.Run(w.Plan.Anna);
        await w.Read();
        Assert.NotEqual(first.Id, Assert.Single(await w.Blocks()).Id);                       // laid again
        Assert.True(w.Door.Slots.ContainsKey(("sub-anna", item)));
        w.Door.Items.Clear();                                                                // deleted or dropped
        await w.Read();
        Assert.Empty(await w.Blocks());
    }

    [Fact]
    public async Task A_tick_on_the_block_counts_in_To_Do_and_can_be_taken_back()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Pay the bill (example)", dueIn: 4);
        await w.Lay();
        var block = Assert.Single(await w.Blocks());
        Assert.Equal("done", PlanWorld.Ok(await w.Mark(block.Id, "done")).State);
        Assert.Contains(item, w.Door.Done);
        await w.Read();
        Assert.Equal("done", Assert.Single(await w.Blocks()).State);                          // a done block stays
        Assert.Equal("planned", PlanWorld.Ok(await w.Mark(block.Id, "planned")).State);
        Assert.DoesNotContain(item, w.Door.Done);
        await w.Read();
        Assert.Single(await w.Blocks());
        Assert.True(w.Door.Slots.ContainsKey(("sub-anna", item)));                            // told again
    }

    [Fact]
    public async Task The_chip_ticks_and_unticks_and_a_newer_tick_there_keeps_it()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Post the letter (example)", dueIn: 1);
        await w.Lay();
        var day = "/?view=day&date=" + PlanWorld.TodayLocal().AddDays(1).ToString("yyyy-MM-dd");
        var page = await w.Plan.Anna.GetPageAsync(day);
        Assert.Contains("action=\"/todo/tick\"", page);
        Assert.Contains($"href=\"{Origin}/items/{item:D}\"", page);
        Assert.True((await w.Tick(w.Plan.Anna, item, true)).Ok);
        await w.Read();
        Assert.Empty(await w.Blocks());                                                       // done: its block goes
        Assert.Contains("name=\"done\" value=\"false\"", await w.Plan.Anna.GetPageAsync(day));          // the chip stays, ticked

        w.Door.NewerTick = true;
        Assert.Equal("todo.changed", (await w.Tick(w.Plan.Anna, item, false)).Error!.Code);
        Assert.True(w.Sync.Nudged);                                                           // read again
        Assert.Contains("name=\"done\" value=\"false\"", await w.Plan.Anna.GetPageAsync(day));
        w.Door.NewerTick = false;
        Assert.True((await w.Tick(w.Plan.Anna, item, false)).Ok);
        Assert.DoesNotContain(item, w.Door.Done);
        Assert.Contains("name=\"done\" value=\"true\"", await w.Plan.Anna.GetPageAsync(day));
    }

    [Fact]
    public async Task Without_To_Do_nothing_is_ticked_and_the_slot_is_told_at_the_next_run()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Fix the tap (example)", dueIn: 4);
        await w.Read();
        w.Door.Fails = HttpStatusCode.ServiceUnavailable;
        await w.Plan.Run(w.Plan.Anna);
        await w.Read();
        var block = Assert.Single(await w.Blocks());
        Assert.Empty(w.Door.Slots);
        Assert.Equal("todo.unreachable", (await w.Mark(block.Id, "done")).Error!.Code);
        Assert.Equal("todo.unreachable", (await w.Tick(w.Plan.Anna, item, true)).Error!.Code);
        Assert.Equal("planned", Assert.Single(await w.Blocks()).State);
        Assert.Equal(0, await w.Plan.Db.Data.ScalarAsync<long>("select count(*) from todo_tick", Ct));
        w.Door.Fails = null;
        await w.Read();
        Assert.True(w.Door.Slots.ContainsKey(("sub-anna", item)));
    }

    [Fact]
    public async Task Not_connected_ticks_nothing()
    {
        await using var w = await StartAsync(connect: false);
        var id = await w.Plan.TodoItem(w.Plan.Anna, "Left over (example)");
        Assert.Equal("todo.not_connected", (await w.Tick(w.Plan.Anna, id, true)).Error!.Code);
        Assert.Empty(w.Door.Calls);
    }

    [Fact]
    public async Task Another_persons_items_are_never_seen_or_ticked()
    {
        await using var w = await StartAsync();
        var bens = w.Add("sub-ben", "Bens task (example)", dueIn: 1);
        await w.Lay();
        Assert.Empty(await w.Blocks());
        Assert.DoesNotContain("Bens task", await w.Plan.Anna.GetPageAsync("/?view=week&date=" + PlanWorld.TodayLocal().AddDays(1).ToString("yyyy-MM-dd")));
        Assert.Equal(ErrorKind.NotFound, (await w.Tick(w.Plan.Anna, bens, true)).Error!.Kind);
        Assert.Empty(w.Door.Done);
    }

    [Fact]
    public async Task A_part_of_an_item_ticks_it_only_when_the_parts_cover_its_length()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Paint the fence (example)", 90, dueIn: 6, splittable: true);
        await w.Lay();
        var blocks = await w.Blocks();
        Assert.True(blocks.Count >= 2);
        PlanWorld.Ok(await w.Mark(blocks[0].Id, "done"));
        Assert.DoesNotContain(item, w.Door.Done);
        foreach (var b in blocks.Skip(1)) PlanWorld.Ok(await w.Mark(b.Id, "done"));
        Assert.Contains(item, w.Door.Done);
    }

    [Fact]
    public async Task A_block_without_To_Do_is_marked_as_before()
    {
        await using var w = await StartAsync();
        await w.Plan.AddRoutine(w.Plan.Anna, PlanWorld.Walk());
        await w.Plan.Run(w.Plan.Anna);
        var walk = (await w.Plan.Blocks(w.Plan.Anna))[0];
        Assert.Equal("done", PlanWorld.Ok(await w.Mark(walk.Id, "done")).State);
        Assert.Empty(w.Door.Calls);
    }

    [Fact]
    public async Task The_update_keeps_the_own_tasks_and_lays_none_of_them()
    {
        await using var db = await TestDb.CreateAsync();
        var app = MigrationSet.FromAssembly(typeof(Program).Assembly, "app");
        MigrationSet[] Sets(Func<Migration, bool> keep) => [Base.Accounts.AccountsModule.Migrations, Base.Web.BaseApp.Migrations, MigrationSet.From("app", [.. app.Scripts.Where(keep)])];
        await new Migrator(db.Data, Sets(m => string.CompareOrdinal(Path.GetFileName(m.Id), "038") < 0)).RunAsync(Ct);
        Guid user = Guid.CreateVersion7(), area = Guid.CreateVersion7(), task = Guid.CreateVersion7(), entry = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into users (id, name, password_hash, totp_secret, totp_confirmed, roles) values ($1, 'anna', 'x', 'x', true, '{member}')", Ct, user);
        await db.Data.ExecAsync("insert into area (id, user_id, name) values ($1, $2, 'House (example)')", Ct, area, user);
        await db.Data.ExecAsync("insert into task (id, user_id, area_id, title) values ($1, $2, $3, 'Old task (example)')", Ct, task, user, area);
        await db.Data.ExecAsync("insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, task_id, plan_key) values ($1, $2, 'task', 'task', 'Old task (example)', now() + interval '1 day', now() + interval '1 day 30 minutes', 'UTC', $3, 'k')", Ct, entry, user, task);

        await new Migrator(db.Data, Sets(_ => true)).RunAsync(Ct);
        Assert.Equal(1, await db.Data.ScalarAsync<long>("select count(*) from task", Ct));
        Assert.Equal(1, await db.Data.ScalarAsync<long>("select count(*) from area", Ct));
        Assert.Equal(task, await db.Data.ScalarAsync<Guid>("select task_id from entry where id = $1", Ct, entry));
        using var server = new TestApp(db);
        var plans = server.Services.GetRequiredService<PlanService>();
        await plans.RunAsync(user, "person", Ct);
        Assert.Equal(0, await db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and origin = 'task' and deleted_at is null", Ct, user));          // the former task is laid no more
        Assert.Equal(1, await db.Data.ScalarAsync<long>("select count(*) from task", Ct));
    }

    // ---------- what goes wrong, and what comes back ----------

    [Fact]
    public async Task What_is_open_again_in_To_Do_is_planned_again()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Mow the lawn (example)", dueIn: 4);
        await w.Lay();
        PlanWorld.Ok(await w.Mark(Assert.Single(await w.Blocks()).Id, "done"));
        await w.Read();
        w.Door.Done.Remove(item);                                                             // taken back over there
        await w.Read();
        Assert.Equal("planned", Assert.Single(await w.Blocks()).State);
        Assert.Equal(0, await w.Plan.Db.Data.ScalarAsync<long>("select count(*) from todo_tick", Ct));
    }

    [Fact]
    public async Task A_switch_that_is_off_in_To_Do_ticks_nothing()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Sweep (example)", dueIn: 4);
        await w.Lay();
        w.Door.Fails = HttpStatusCode.Forbidden;
        Assert.Equal("todo.off", (await w.Tick(w.Plan.Anna, item, true)).Error!.Code);
        Assert.Equal("todo.off", (await w.Mark(Assert.Single(await w.Blocks()).Id, "done")).Error!.Code);
        Assert.Equal("planned", Assert.Single(await w.Blocks()).State);
    }

    [Fact]
    public async Task Taking_the_change_back_takes_the_tick_back_in_To_Do()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Wash the car (example)", dueIn: 4);
        await w.Lay();
        var block = Assert.Single(await w.Blocks());
        PlanWorld.Ok(await w.Mark(block.Id, "done"));
        var change = await w.Plan.Db.Data.ScalarAsync<long>("select max(id) from entry_change where entry_id = $1", Ct, block.Id);
        PlanWorld.Ok(await w.Plan.Anna.Run(w.Plan.Svc<UndoChange>(), new UndoChangeInput(change)));
        Assert.DoesNotContain(item, w.Door.Done);
        Assert.Equal("planned", Assert.Single(await w.Blocks()).State);
    }

    [Fact]
    public async Task A_connection_that_is_gone_takes_the_copy_with_it()
    {
        await using var w = await StartAsync();
        w.Add("sub-anna", "Tidy up (example)", dueIn: 4);
        await w.Read();
        await ConnectAsync(w.Plan, ["things.read"]);
        Assert.Equal("none", await w.Read());
        Assert.Equal(0, await w.Plan.Db.Data.ScalarAsync<long>("select count(*) from todo_item", Ct));
    }

    [Fact]
    public async Task The_next_occurrence_of_a_chore_is_laid_and_the_old_block_goes()
    {
        await using var w = await StartAsync();
        var first = PlanWorld.TodayLocal().AddDays(3).ToString("yyyy-MM-dd");
        var next = PlanWorld.TodayLocal().AddDays(10).ToString("yyyy-MM-dd");
        w.Add("sub-anna", "Take the bins out (example)", dueIn: 3);
        w.Door.Items[0] = w.Door.Items[0] with { Occurrence = first };
        await w.Lay();
        var old = Assert.Single(await w.Blocks());
        w.Door.Items[0] = w.Door.Items[0] with { Occurrence = next, Due = next };
        await w.Read();
        Assert.Empty(await w.Blocks());
        await w.Plan.Run(w.Plan.Anna);
        var fresh = Assert.Single(await w.Blocks());
        Assert.NotEqual(old.Id, fresh.Id);
        Assert.Equal(next, await w.Plan.Db.Data.ScalarAsync<string>("select todo_occurrence from entry where id = $1", Ct, fresh.Id));
    }

    [Fact]
    public async Task The_AI_ticks_a_task_block_only_where_Plan_is_freed()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Order the oil (example)", dueIn: 4);
        await w.Lay();
        var block = Assert.Single(await w.Blocks());
        await w.Plan.Db.Data.ExecAsync("update google_calendar set ai_edit = false where id = $1", Ct, w.Plan.AnnaCal);
        Assert.False((await w.Plan.Anna.RunVia(Via.Platform, w.Plan.Svc<SetBlockState>(), new BlockStateInput(block.Id, "done"))).Ok);
        Assert.Empty(w.Door.Done);
        await w.Plan.Db.Data.ExecAsync("update google_calendar set ai_edit = true where id = $1", Ct, w.Plan.AnnaCal);
        Assert.True((await w.Plan.Anna.RunVia(Via.Platform, w.Plan.Svc<SetBlockState>(), new BlockStateInput(block.Id, "done"))).Ok);
        Assert.Contains(item, w.Door.Done);
    }

    [Fact]
    public async Task An_item_without_a_length_takes_half_an_hour()
    {
        await using var w = await StartAsync();
        w.Add("sub-anna", "Ring the bank (example)", dueIn: 4);
        w.Door.Items[0] = w.Door.Items[0] with { Minutes = null };
        await w.Lay();
        var block = Assert.Single(await w.Blocks());
        Assert.Equal(30, (block.End - block.Start).TotalMinutes);
    }

    [Fact]
    public async Task An_item_is_not_laid_before_its_earliest_day()
    {
        await using var w = await StartAsync();
        var from = PlanWorld.TodayLocal().AddDays(3);
        w.Add("sub-anna", "Plant bulbs (example)", dueIn: 6);
        w.Door.Items[0] = w.Door.Items[0] with { NotBefore = from.ToString("yyyy-MM-dd") };
        await w.Lay();
        Assert.True(Calendar.Planner.DayPlanner.LocalDate(Assert.Single(await w.Blocks()).Start, PlanWorld.Berlin) >= from);
    }

    [Fact]
    public async Task A_skipped_block_and_a_deleted_block_take_the_slot_back()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Clean the windows (example)", dueIn: 4);
        await w.Lay();
        PlanWorld.Ok(await w.Mark(Assert.Single(await w.Blocks()).Id, "skipped"));
        await w.Read();
        Assert.Empty(w.Door.Slots);
        Assert.Empty(w.Door.Done);
        await w.Plan.Run(w.Plan.Anna);
        await w.Read();
        var again = Assert.Single(await w.Blocks(), b => b.State == "planned");
        Assert.True(w.Door.Slots.ContainsKey(("sub-anna", item)));
        PlanWorld.Ok(await w.Plan.Anna.Run(w.Plan.Svc<DeleteEntry>(), again.Id));
        await w.Read();
        Assert.Empty(w.Door.Slots);
    }

    [Fact]
    public async Task A_read_that_was_cut_takes_no_block_away()
    {
        await using var w = await StartAsync();
        w.Add("sub-anna", "Last in line (example)", dueIn: 4);
        await w.Lay();
        for (var i = 0; i < TodoRules.MaxItems; i++) w.Door.Items.Insert(0, new(Guid.CreateVersion7(), "sub-ben", "Filler (example)", null, 30, false));
        await w.Read();
        Assert.Single(await w.Blocks());
    }

    [Fact]
    public async Task The_sheet_of_a_task_block_leads_to_the_item_in_To_Do()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Read the meter (example)", dueIn: 4);
        await w.Lay();
        var block = Assert.Single(await w.Blocks());
        Assert.Contains($"href=\"{Origin}/items/{item:D}\"", await w.Plan.Anna.GetPageAsync("/entries/" + block.Id.ToString("D")));
    }

    [Fact]
    public async Task Taking_a_tick_back_without_To_Do_keeps_it()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Feed the cat (example)", dueIn: 4);
        await w.Read();
        Assert.True((await w.Tick(w.Plan.Anna, item, true)).Ok);
        w.Door.Fails = HttpStatusCode.ServiceUnavailable;
        Assert.Equal("todo.unreachable", (await w.Tick(w.Plan.Anna, item, false)).Error!.Code);
        Assert.Equal(1, await w.Plan.Db.Data.ScalarAsync<long>("select count(*) from todo_tick", Ct));
    }

    [Fact]
    public async Task The_form_of_the_chip_comes_back_to_the_page_when_To_Do_is_not_there()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Pack the bag (example)", dueIn: 4);
        await w.Read();
        w.Door.Fails = HttpStatusCode.ServiceUnavailable;
        var anna = w.Plan.Anna;
        var req = new HttpRequestMessage(HttpMethod.Post, "/todo/tick") { Content = new FormUrlEncodedContent([new("_token", await anna.FormTokenAsync()), new("id", item.ToString("D")), new("occurrence", "-"), new("done", "true"), new("next", "/?view=day")]) };
        req.Headers.Add("Cookie", anna.Cookie);
        req.Headers.Add("Origin", TestApp.Origin);
        var res = await anna.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.SeeOther, res.StatusCode);
        Assert.StartsWith("/?view=day", res.Headers.Location!.ToString());
        Assert.Equal(0, await w.Plan.Db.Data.ScalarAsync<long>("select count(*) from todo_tick", Ct));
    }

    [Fact]
    public async Task An_occurrence_that_is_none_is_refused()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Air the room (example)", dueIn: 4);
        await w.Read();
        Assert.Equal(ErrorKind.Invalid, (await w.Plan.Anna.Run(w.Plan.Svc<TickTodo>(), new TodoTickInput(item, "../x", true))).Error!.Kind);
        Assert.Empty(w.Door.Calls);
    }

    [Fact]
    public async Task What_was_done_there_already_leaves_nothing_to_take_back()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Buy stamps (example)", dueIn: 4);
        await w.Read();
        w.Door.Done.Add(item);
        Assert.True((await w.Tick(w.Plan.Anna, item, true)).Ok);
        Assert.Equal(0, await w.Plan.Db.Data.ScalarAsync<long>("select count(*) from todo_tick", Ct));
    }

    [Fact]
    public async Task A_person_who_does_not_sign_in_through_the_hub_ticks_nothing()
    {
        await using var w = await StartAsync();
        var item = await w.Plan.TodoItem(w.Plan.Anna, "Left over (example)");
        await w.Plan.Db.Data.ExecAsync("update users set hub_sub = null where id = $1", Ct, w.Plan.Anna.Id);
        Assert.Equal("todo.off", (await w.Tick(w.Plan.Anna, item, true)).Error!.Code);
        Assert.Empty(w.Door.Calls);
    }

    [Fact]
    public async Task Another_To_Do_starts_with_a_fresh_copy()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Sort the mail (example)", dueIn: 4);
        await w.Read();
        Assert.True((await w.Tick(w.Plan.Anna, item, true)).Ok);
        await w.Plan.Db.Data.ExecAsync("update todo_cursor set origin = 'https://old.example.com'", Ct);
        await w.Read();
        Assert.Equal(0, await w.Plan.Db.Data.ScalarAsync<long>("select count(*) from todo_tick", Ct));
        Assert.Equal(Origin, await w.Plan.Db.Data.ScalarAsync<string>("select origin from todo_cursor", Ct));
    }

    [Fact]
    public async Task An_old_tick_is_forgotten()
    {
        await using var w = await StartAsync();
        var item = w.Add("sub-anna", "Call a friend (example)", dueIn: 4);
        await w.Read();
        Assert.True((await w.Tick(w.Plan.Anna, item, true)).Ok);
        await w.Plan.Db.Data.ExecAsync("update todo_tick set done_at = now() - interval '36 days'", Ct);
        await w.Read();
        Assert.Equal(0, await w.Plan.Db.Data.ScalarAsync<long>("select count(*) from todo_tick", Ct));
    }

    [Theory]
    [InlineData(403, TodoReport.Off)]
    [InlineData(401, TodoReport.Refused)]
    [InlineData(404, TodoReport.Gone)]
    [InlineData(409, TodoReport.Changed)]
    [InlineData(400, TodoReport.Invalid)]
    [InlineData(503, TodoReport.Unreachable)]
    [InlineData(200, TodoReport.Unreachable)]          // an answer that is not the door's
    public async Task The_client_reads_the_doors_answers_as_fixed_codes(int status, object expected)
    {
        var stub = new StubTodo { Respond = _ => ((HttpStatusCode)status, "words of the other side") };
        var client = new TodoClient(new TodoHttp(new HttpClient(stub)));
        var item = Guid.CreateVersion7();
        var said = await client.ReportAsync(new AppConnection(Origin, Origin, "key-example-123", ["plan"]), item, "2026-12-14", "sub-anna", "done", Ct);
        Assert.Equal((TodoReport)expected, said.Result);
        Assert.Equal($"{Origin}/api/v1/items/{item:D}/2026-12-14/progress", stub.Seen[0].Url);
        Assert.Equal("PUT", stub.Sent[0].Method);
    }

    [Fact]
    public void The_copy_keeps_what_the_planner_needs()
    {
        var batch = TodoRules.Map($$"""{"cursor":"c","full":true,"people":[{"sub":"s","items":[{"id":"{{Guid.CreateVersion7()}}","occurrence":"-","version":1,"title":"x","state":"open","minutes":90,"minPartMinutes":45,"splittable":true,"notBefore":"2026-12-20","priority":1}]}]}""")!;
        var one = Assert.Single(batch.Open);
        Assert.Equal((90, 45, true, new DateOnly(2026, 12, 20), 1), (one.Minutes, one.MinPart, one.Splittable, one.NotBefore, one.Priority));
        Assert.Null(one.DueOn);
    }

    [Fact]
    public async Task An_overdue_item_is_laid_as_soon_as_possible()
    {
        await using var w = await StartAsync();
        w.Add("sub-anna", "Return the books (example)", dueIn: -3);
        await w.Lay();
        Assert.True(Calendar.Planner.DayPlanner.LocalDate(Assert.Single(await w.Blocks()).Start, PlanWorld.Berlin) >= PlanWorld.TodayLocal());
    }

    // ---------- the window of a task block ----------

    [Fact]
    public async Task The_window_of_a_task_block_has_its_name_as_title_and_only_day_and_times()
    {
        await using var w = await StartAsync();
        w.Add("sub-anna", "Water the roses (example)", dueIn: 4);
        await w.Lay();
        await w.Plan.AddRoutine(w.Plan.Anna, PlanWorld.Walk());
        await w.Plan.Run(w.Plan.Anna);
        var block = Assert.Single(await w.Blocks());
        var html = await w.Plan.Anna.GetPageAsync("/entries/" + block.Id.ToString("D"));
        Assert.Contains("Water the roses (example)", html);
        Assert.Contains("name=\"date\"", html);
        Assert.Contains("name=\"start\"", html);
        foreach (var field in new[] { "title", "place", "notes", "color", "repeat", "calendar", "kind", "allDay" }) Assert.DoesNotContain($"name=\"{field}\"", html);
        Assert.DoesNotContain("/files", html);
        var walk = (await w.Plan.Blocks(w.Plan.Anna))[0];
        Assert.Contains("name=\"title\"", await w.Plan.Anna.GetPageAsync("/entries/" + walk.Id.ToString("D")));          // a routine's block keeps its window
    }

    [Fact]
    public async Task A_task_block_takes_new_times_and_nothing_else_from_the_tool_or_the_page()
    {
        await using var w = await StartAsync();
        w.Add("sub-anna", "Oil the hinges (example)", dueIn: 4);
        await w.Lay();
        var block = Assert.Single(await w.Blocks());
        var (start, end) = (PlanWorld.At(2, 14).ToString("o"), PlanWorld.At(2, 14, 30).ToString("o"));
        foreach (var change in new[]
        {
            new MoveEntryInput(block.Id, "Another name (example)", start, end), new MoveEntryInput(block.Id, block.Title!, start, end, Notes: "note"), new MoveEntryInput(block.Id, block.Title!, start, end, Location: "here"),
            new MoveEntryInput(block.Id, block.Title!, start, end, Color: "tomato"), new MoveEntryInput(block.Id, block.Title!, start, end, Recur: "FREQ=DAILY"), new MoveEntryInput(block.Id, block.Title!, start, end, Reminders: [10]),
        })
        {
            Assert.Equal("todo.block_fixed", (await w.Plan.Anna.Run(w.Plan.Svc<MoveEntry>(), change)).Error!.Code);
            Assert.Equal("todo.block_fixed", (await w.Plan.Anna.RunVia(Via.Platform, w.Plan.Svc<MoveEntry>(), change)).Error!.Code);
        }
        var anna = w.Plan.Anna;
        async Task<HttpResponseMessage> Save(params (string Name, string Value)[] more)
        {
            var day = PlanWorld.TodayLocal().AddDays(2).ToString("yyyy-MM-dd");
            var req = new HttpRequestMessage(HttpMethod.Post, "/entries/" + block.Id.ToString("D"))
            {
                Content = new FormUrlEncodedContent([new("_token", await anna.FormTokenAsync()), new("date", day), new("start", "14:00"), new("end", "14:30"), .. more.Select(m => new KeyValuePair<string, string>(m.Name, m.Value))]),
            };
            req.Headers.Add("Cookie", anna.Cookie);
            req.Headers.Add("Origin", TestApp.Origin);
            return await anna.Http.SendAsync(req);
        }
        Assert.NotEqual(HttpStatusCode.SeeOther, (await Save(("notes", "note"))).StatusCode);
        Assert.Equal(block.Start, Assert.Single(await w.Blocks()).Start);
        Assert.Equal(HttpStatusCode.SeeOther, (await Save()).StatusCode);
        var moved = Assert.Single(await w.Blocks());
        Assert.Equal((PlanWorld.At(2, 14), true), (moved.Start, moved.Pinned));
        Assert.Equal("Oil the hinges (example)", moved.Title);
    }

    [Fact]
    public async Task A_task_block_takes_no_file()
    {
        await using var w = await StartAsync();
        w.Add("sub-anna", "Scan the form (example)", dueIn: 4);
        await w.Lay();
        var block = Assert.Single(await w.Blocks());
        var file = new Calendar.Entries.EntryFile(Guid.CreateVersion7(), "form.txt", 1, "text/plain");
        Assert.Equal("todo.block_fixed", (await w.Plan.Anna.Run(w.Plan.Svc<WriteEntryFiles>(), new EntryFilesChange(block.Id, [], [file]))).Error!.Code);
    }

    [Fact]
    public async Task A_deleted_task_block_is_not_laid_on_that_day_again()
    {
        await using var w = await StartAsync();
        w.Add("sub-anna", "Dust the shelves (example)", dueIn: 6);
        await w.Lay();
        var block = Assert.Single(await w.Blocks());
        PlanWorld.Ok(await w.Plan.Anna.Run(w.Plan.Svc<DeleteEntry>(), block.Id));
        await w.Plan.Run(w.Plan.Anna);
        var day = Calendar.Planner.DayPlanner.LocalDate(block.Start, PlanWorld.Berlin);
        Assert.DoesNotContain(await w.Blocks(), b => Calendar.Planner.DayPlanner.LocalDate(b.Start, PlanWorld.Berlin) == day);
    }
}

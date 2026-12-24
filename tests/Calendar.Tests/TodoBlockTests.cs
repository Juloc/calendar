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

    private sealed record Item(Guid Id, string Sub, string Title, string? Due, int Minutes, bool Splittable);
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
                    items = Items.Where(i => i.Sub == sub && !Done.Contains(i.Id)).Select(i => new { id = i.Id, occurrence = "-", version = 1, title = i.Title, minutes = i.Minutes, splittable = i.Splittable, dueOn = i.Due, priority = 2, state = "open" }),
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

    private static async Task<World> StartAsync(bool connect = true)
    {
        var w = await PlanWorld.StartAsync();
        await w.Db.Data.ExecAsync("update users set hub_sub = 'sub-anna' where id = $1", Ct, w.Anna.Id);
        await w.Db.Data.ExecAsync("update users set hub_sub = 'sub-ben' where id = $1", Ct, w.Ben.Id);
        if (connect)
        {
            var store = w.App.Services.GetRequiredService<AppConnectionStore>();
            await w.App.Db.InTransactionAsync(async (conn, tx) =>
                await store.SaveAsync(SqlTx.Over(conn, tx), Origin, ConnectionKind.App, "To-Do", Origin, "key-example-123", ["plan"], "todo", null, null, null, null, null, null, Ct), Ct);
        }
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
}

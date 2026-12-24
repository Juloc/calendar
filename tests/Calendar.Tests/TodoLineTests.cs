using System.Net;
using System.Text.Json;
using Base.Accounts;
using Base.Data;
using Calendar.TodoLine;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>The line of To-Do's due items on their day: the mapper's limits (pure), the sync worker against a stand-in door and a real database, and the owner guard on the four views (DATA-03).</summary>
public class TodoLineTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Origin = "https://todo.example.com";

    // ---------- the client's time limit ----------

    private sealed class SlowBody : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new HangingStream()) });

        private sealed class HangingStream : Stream
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default) { await Task.Delay(Timeout.Infinite, ct); return 0; }
            public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
            public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException(); public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }

    [Fact]
    public async Task Reading_the_door_ends_when_the_body_stalls_and_is_told_as_unreachable()
    {
        var client = new TodoClient(new TodoHttp(new HttpClient(new SlowBody())), TimeSpan.FromMilliseconds(200));
        var link = new AppConnection(Origin, Origin, "key-example-123", ["plan"]);
        var read = client.ReadAsync(link, null, Ct);
        Assert.Same(read, await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(10))));
        Assert.Equal(TodoFailure.Unreachable, (await read).Failure);
    }

    // ---------- the mapper (pure) ----------

    private static string Answer(string items, string cursor = "c1", bool full = true, string gone = "") =>
        $$"""{"cursor":"{{cursor}}","full":{{(full ? "true" : "false")}},"people":[{"sub":"sub-a","items":[{{items}}]}],"gone":[{{gone}}]}""";

    private static string Item(Guid id, string title = "Buy a present (example)", string state = "open", string? dueOn = "2026-12-14", string occurrence = "-", string? dueTime = null, int version = 1) =>
        JsonSerializer.Serialize(new Dictionary<string, object?> { ["id"] = id, ["occurrence"] = occurrence, ["version"] = version, ["title"] = title, ["dueOn"] = dueOn, ["dueTime"] = dueTime, ["state"] = state, ["note"] = "never kept" });

    [Fact]
    public void The_mapper_keeps_open_items_and_cuts_a_long_title()
    {
        var id = Guid.NewGuid();
        var b = TodoRules.Map(Answer(Item(id, title: new string('x', 500), dueTime: "15:30")))!;
        var one = Assert.Single(b.Open);
        Assert.Equal(TodoRules.MaxTitle, one.Title.Length);
        Assert.Equal(new TimeOnly(15, 30), one.DueTime);
        Assert.Equal(new DateOnly(2026, 12, 14), one.DueOn);
        Assert.Equal("c1", b.Cursor);
        Assert.True(b.Full);
        // a title that ends in the middle of a pair of surrogates loses the pair, not half of it
        var emoji = TodoRules.Title(new string('a', TodoRules.MaxTitle - 1) + "\U0001F600")!;
        Assert.Equal(TodoRules.MaxTitle - 1, emoji.Length);
    }

    [Fact]
    public void The_mapper_touches_items_that_are_not_open_but_keeps_none_of_them_and_keeps_those_without_a_day()
    {
        var done = Guid.NewGuid(); var open = Guid.NewGuid(); var noDay = Guid.NewGuid();
        var b = TodoRules.Map(Answer(Item(done, state: "done") + "," + Item(open) + "," + Item(noDay, dueOn: null)))!;
        Assert.Equal([open, noDay], b.Open.Select(i => i.Id));          // an item without a day is planned too
        Assert.Null(b.Open[1].DueOn);
        Assert.Equal(3, b.Touched.Count);
    }

    [Fact]
    public void The_mapper_skips_hostile_rows_and_never_throws()
    {
        var ok = Guid.NewGuid();
        var rows = string.Join(",",
            """{"id":"not-a-guid","state":"open","occurrence":"-","version":1,"title":"x","dueOn":"2026-12-14"}""",
            """{"id":"%1","state":"open","occurrence":"2026-13-45","version":1,"title":"x","dueOn":"2026-12-14"}""".Replace("%1", Guid.NewGuid().ToString()),
            """{"id":"%1","state":"open","occurrence":"-","version":-5,"title":"x","dueOn":"2026-12-14"}""".Replace("%1", Guid.NewGuid().ToString()),
            """{"id":"%1","state":"open","occurrence":"-","version":99999999999,"title":"x","dueOn":"2026-12-14"}""".Replace("%1", Guid.NewGuid().ToString()),
            """{"id":"%1","occurrence":"-","version":1,"title":"x","dueOn":"2026-12-14"}""".Replace("%1", Guid.NewGuid().ToString()),
            "42", "null", "[]", "\"text\"",
            Item(Guid.NewGuid(), dueOn: "9999-12-31"),
            Item(Guid.NewGuid(), title: "   ‮\u0007  "),                    // nothing left of it once control and direction characters are gone
            Item(ok, title: "A‮b\tc\n  d"));
        var b = TodoRules.Map(Answer(rows))!;
        Assert.Equal([ok], b.Open.Select(i => i.Id));
        Assert.Equal("Ab c d", b.Open[0].Title);                               // no override character, a tab and a newline are blanks, collapsed
        Assert.True(b.Skipped >= 8);
    }

    [Fact]
    public void The_mapper_takes_at_most_2000_items_and_refuses_what_is_not_an_answer()
    {
        var many = string.Join(",", Enumerable.Range(0, TodoRules.MaxItems + 50).Select(_ => Item(Guid.NewGuid())));
        var b = TodoRules.Map(Answer(many))!;
        Assert.Equal(TodoRules.MaxItems, b.Open.Count);
        Assert.True(b.Cut);
        Assert.Null(TodoRules.Map("not json"));
        Assert.Null(TodoRules.Map("[]"));
        Assert.Null(TodoRules.Map("""{"full":true,"people":[]}"""));                                 // no cursor
        Assert.Null(TodoRules.Map($$"""{"cursor":"{{new string('c', 500)}}","people":[]}"""));        // a cursor that is no cursor of theirs
        Assert.Null(TodoRules.Map(new string('[', 5000)));                                           // nested too deep
        // the link is built on the origin of the connection, never on what the answer says
        Assert.Equal("https://todo.example.com/items/" + ok(), TodoRules.Href("https://todo.example.com/", Guid.Parse(ok())));
        static string ok() => "11111111-1111-1111-1111-111111111111";
    }

    // ---------- the worker, with a real database ----------

    private static async Task ConnectAsync(TestApp app, string[] scopes, string key = "key-example-123")
    {
        var store = app.Services.GetRequiredService<AppConnectionStore>();
        await app.Db.InTransactionAsync(async (conn, tx) =>
            await store.SaveAsync(SqlTx.Over(conn, tx), Origin, ConnectionKind.App, "To-Do", Origin, key, scopes, "todo", null, null, null, null, null, null, Ct), Ct);
    }

    private static async Task<List<(string Title, string Day)>> RowsAsync(TestApp app, Guid user) =>
        await app.Db.QueryAsync("select title, due_on::text from todo_item where user_id = $1 order by title", r => (r.GetString(0), r.GetString(1)), Ct, user);

    private static string People(params (string Sub, string Items)[] people) => string.Join(",", people.Select(p => $$"""{"sub":"{{p.Sub}}","items":[{{p.Items}}]}"""));

    [Fact]
    public async Task A_full_read_replaces_the_copy_and_a_read_since_removes_a_done_item()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        await db.Data.ExecAsync("update users set hub_sub = 'sub-anna' where id = $1", Ct, anna.Id);
        await ConnectAsync(app, ["plan"]);
        var worker = app.Services.GetRequiredService<TodoSyncWorker>();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), c = Guid.NewGuid();
        await db.Data.ExecAsync("insert into todo_item (user_id, item_id, occurrence, title, due_on, version) values ($1, $2, '-', 'Stale item (example)', '2026-12-20', 1)", Ct, anna.Id, c);   // not in the full read: it must go

        app.Todo.Respond = _ => (HttpStatusCode.OK, $$"""{"cursor":"cur-1","full":true,"people":[{{People(("sub-anna", Item(a, "Pay the bill (example)", dueOn: "2026-12-14") + "," + Item(b, "Call the dentist (example)", dueOn: "2026-12-15", dueTime: "09:00")))}}],"gone":[]}""");
        Assert.Equal("ok", await worker.RunOnceAsync(Ct));
        Assert.Equal(["Call the dentist (example)", "Pay the bill (example)"], (await RowsAsync(app, anna.Id)).Select(r => r.Title));
        Assert.Equal("cur-1", await db.Data.ScalarAsync<string>("select cursor from todo_cursor", Ct));
        Assert.Equal(Origin, await db.Data.ScalarAsync<string>("select origin from todo_cursor", Ct));
        var first = Assert.Single(app.Todo.Seen);
        Assert.Equal(Origin + "/api/v1/plannable", first.Url);                      // a full read: no cursor
        Assert.Equal("Bearer key-example-123", first.Authorization);

        // the next read asks since the cursor; a done item goes, a changed title is kept as it is now, a new item comes
        var d = Guid.NewGuid();
        app.Todo.Respond = _ => (HttpStatusCode.OK, $$"""{"cursor":"cur-2","full":false,"people":[{{People(("sub-anna", Item(a, state: "done") + "," + Item(b, "Call the dentist, then the bank (example)", dueOn: "2026-12-15", version: 2) + "," + Item(d, "New thing (example)", dueOn: "2026-12-16")))}}],"gone":["{{c}}"]}""");
        Assert.Equal("ok", await worker.RunOnceAsync(Ct));
        Assert.Equal(["Call the dentist, then the bank (example)", "New thing (example)"], (await RowsAsync(app, anna.Id)).Select(r => r.Title));
        Assert.Equal(Origin + "/api/v1/plannable?since=cur-1", app.Todo.Seen[1].Url);
        Assert.Equal("cur-2", await db.Data.ScalarAsync<string>("select cursor from todo_cursor", Ct));

        // "read all again" (410): the worker starts over with a full read and replaces the copy
        var calls = app.Todo.Seen.Count;
        app.Todo.Respond = url => url.Contains("since") ? ((HttpStatusCode)410, "") : (HttpStatusCode.OK, $$"""{"cursor":"cur-3","full":true,"people":[{{People(("sub-anna", Item(a, "Only this (example)", dueOn: "2026-12-18")))}}],"gone":[]}""");
        Assert.Equal("ok", await worker.RunOnceAsync(Ct));
        Assert.Equal(calls + 2, app.Todo.Seen.Count);
        Assert.Equal(["Only this (example)"], (await RowsAsync(app, anna.Id)).Select(r => r.Title));

        // a failure keeps what there is and says a fixed code; nothing of the other side's words is logged
        app.Todo.Respond = _ => (HttpStatusCode.InternalServerError, "secret words of the other side");
        Assert.Equal("Unreachable", await worker.RunOnceAsync(Ct));
        Assert.Single(await RowsAsync(app, anna.Id));
        Assert.DoesNotContain(app.Log, l => l.Contains("secret words") || l.Contains("key-example-123") || l.Contains("Only this"));
    }

    [Fact]
    public async Task No_key_is_sent_when_the_connection_lacks_the_plan_scope_and_the_copy_goes()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        await db.Data.ExecAsync("update users set hub_sub = 'sub-anna' where id = $1", Ct, anna.Id);
        await ConnectAsync(app, ["things.read"]);
        await db.Data.ExecAsync("insert into todo_item (user_id, item_id, occurrence, title, due_on, version) values ($1, $2, '-', 'Old (example)', '2026-12-20', 1)", Ct, anna.Id, Guid.NewGuid());
        await db.Data.ExecAsync("insert into todo_cursor (origin, cursor) values ($1, 'old')", Ct, Origin);
        app.Todo.Respond = _ => (HttpStatusCode.OK, "{}");
        var worker = app.Services.GetRequiredService<TodoSyncWorker>();
        Assert.Equal("none", await worker.RunOnceAsync(Ct));
        Assert.Empty(app.Todo.Seen);                                                  // nothing was sent, so no key was either
        Assert.Empty(await RowsAsync(app, anna.Id));
        Assert.Equal(0, await db.Data.ScalarAsync<long>("select count(*) from todo_cursor", Ct));
    }

    // ---------- the views, and the owner guard ----------

    private static async Task<string> PageAsync(Person p, string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("Cookie", p.Cookie);
        var res = await p.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Content.ReadAsStringAsync();
    }

    [Fact]
    public async Task A_person_sees_only_their_own_items_on_the_four_views_and_each_leads_to_To_Do()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        await db.Data.ExecAsync("update users set hub_sub = 'sub-anna' where id = $1", Ct, anna.Id);
        await db.Data.ExecAsync("update users set hub_sub = 'sub-ben' where id = $1", Ct, ben.Id);
        await ConnectAsync(app, ["plan"]);
        var day = DateTime.UtcNow.Date.AddDays(1);
        var iso = day.ToString("yyyy-MM-dd");
        Guid ida = Guid.NewGuid(), idb = Guid.NewGuid();
        app.Todo.Respond = _ => (HttpStatusCode.OK, $$"""{"cursor":"c","full":true,"people":[{{People(("sub-anna", Item(ida, "Annas task (example)", dueOn: iso)), ("sub-ben", Item(idb, "Bens task (example)", dueOn: iso)))}}],"gone":[]}""");
        Assert.Equal("ok", await app.Services.GetRequiredService<TodoSyncWorker>().RunOnceAsync(Ct));

        foreach (var url in new[] { "/?view=day&date=" + iso, "/?view=week&date=" + iso, "/?view=agenda&date=" + iso, "/?view=month&date=" + iso, "/?view=day&date=" + iso + "&family=1", "/?view=week&date=" + iso + "&family=1" })
        {
            var mine = await PageAsync(anna, url);
            Assert.Contains("Annas task (example)", mine);
            Assert.DoesNotContain("Bens task", mine);
            var his = await PageAsync(ben, url);
            Assert.Contains("Bens task (example)", his);
            Assert.DoesNotContain("Annas task", his);
        }
        // read only, and the tap opens the item in To-Do (built on the origin of the connection)
        var schedule = await PageAsync(anna, "/?view=agenda&date=" + iso);
        Assert.Contains($"href=\"{Origin}/items/{ida:D}\"", schedule);
        Assert.Contains("☐ Annas task (example)", schedule);
        Assert.Contains($"href=\"{Origin}/items/{ida:D}\"", await PageAsync(anna, "/?view=day&date=" + iso));
        // a person who does not sign in through the hub has no match and gets nothing
        var carl = await TestPeople.PersonAsync(app, "carl", "member");
        Assert.DoesNotContain("task (example)", await PageAsync(carl, "/?view=agenda&date=" + iso));
    }
}

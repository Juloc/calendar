using System.Net;
using System.Text.Json;
using Base.Accounts;
using Base.Data;
using Calendar.Services;
using Calendar.TodoLine;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>"No time? As a task to To-Do": the client against a stand-in door, the service (DATA-03, no hub_sub) and the sheet's button.</summary>
public class TodoSendTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Origin = "https://todo.example.com";

    // ---------- the client ----------

    [Fact]
    public async Task The_client_sends_the_key_only_to_the_links_base_and_maps_the_answers_to_fixed_codes()
    {
        var stub = new StubTodo();
        var client = new TodoClient(new TodoHttp(new HttpClient(stub)));
        var link = new AppConnection(Origin, "https://inner.example.org/", "key-example-123", ["plan"]);
        var task = new TodoTask("sub-anna", "11111111-1111-1111-1111-111111111111", "Call the dentist (example)", "2026-12-14", null, null);
        foreach (var (status, want) in new[] { (HttpStatusCode.OK, TodoSend.Sent), (HttpStatusCode.NotFound, TodoSend.Off), (HttpStatusCode.BadRequest, TodoSend.Invalid), (HttpStatusCode.Conflict, TodoSend.Taken),
                     (HttpStatusCode.Unauthorized, TodoSend.Refused), (HttpStatusCode.InternalServerError, TodoSend.Unreachable), (HttpStatusCode.Redirect, TodoSend.Unreachable) })
        {
            stub.Respond = _ => (status, "words of the other side");
            Assert.Equal(want, await client.SendTaskAsync(link, task, Ct));
        }
        Assert.All(stub.Seen, s => { Assert.Equal("https://inner.example.org/api/v1/items", s.Url); Assert.Equal("Bearer key-example-123", s.Authorization); });
        Assert.All(stub.Sent, s => Assert.Equal("POST", s.Method));
        var body = JsonDocument.Parse(stub.Sent[0].Body).RootElement;
        Assert.Equal("sub-anna", body.GetProperty("sub").GetString());
        Assert.Equal("2026-12-14", body.GetProperty("dueOn").GetString());
        Assert.False(body.TryGetProperty("dueTime", out _));                                  // what is not given is left out
        Assert.False(body.TryGetProperty("minutes", out _));
    }

    // ---------- the service ----------

    private static async Task ConnectAsync(TestApp app, string[] scopes)
    {
        var store = app.Services.GetRequiredService<AppConnectionStore>();
        await app.Db.InTransactionAsync(async (conn, tx) =>
            await store.SaveAsync(SqlTx.Over(conn, tx), Origin, ConnectionKind.App, "To-Do", Origin, "key-example-123", scopes, "todo", null, null, null, null, null, null, Ct), Ct);
    }

    private static TaskSendInput Input(string title = "Pay the bill (example)") => new(title, "2026-12-14", null, "a note", Guid.NewGuid().ToString("D"));

    [Fact]
    public async Task The_service_sends_for_the_caller_only_and_refuses_a_person_without_hub_sub()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        var cem = await TestPeople.PersonAsync(app, "cem", "member");
        await db.Data.ExecAsync("update users set hub_sub = 'sub-anna' where id = $1", Ct, anna.Id);
        await db.Data.ExecAsync("update users set hub_sub = 'sub-ben' where id = $1", Ct, ben.Id);
        await ConnectAsync(app, ["plan"]);
        app.Todo.Respond = _ => (HttpStatusCode.OK, "{}");
        var send = app.Svc<SendAsTask>();

        Assert.True((await ben.Run(send, Input())).Ok);
        var body = JsonDocument.Parse(Assert.Single(app.Todo.Sent).Body).RootElement;
        Assert.Equal("sub-ben", body.GetProperty("sub").GetString());                         // the caller's own sub, never another person's (DATA-03)
        Assert.DoesNotContain("sub-anna", app.Todo.Sent[0].Body);

        var none = await cem.Run(send, Input());                                              // does not sign in through the hub
        Assert.Equal("todo.no_hub", none.Error!.Code);
        Assert.Single(app.Todo.Sent);                                                         // nothing was sent for her

        Assert.Equal("title", (await anna.Run(send, Input(" "))).Error!.Fields!.Keys.Single());
        Assert.Equal("ref", (await anna.Run(send, Input() with { Ref = "not-a-guid" })).Error!.Fields!.Keys.Single());
        Assert.Single(app.Todo.Sent);

        app.Todo.Respond = _ => (HttpStatusCode.NotFound, "");
        Assert.Equal("todo.off", (await anna.Run(send, Input())).Error!.Code);
    }

    // ---------- the sheet ----------

    private static async Task<string> SheetAsync(Person p)
    {
        var (status, html) = await SettingsPageTests.GetAsync(p, "/entries/new?day=2026-12-14");
        Assert.Equal(HttpStatusCode.OK, status);
        return html;
    }

    [Fact]
    public async Task The_sheet_sends_the_line_as_a_task_once_and_makes_no_entry_and_the_button_needs_a_plan_connection()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        await db.Data.ExecAsync("update users set hub_sub = 'sub-anna' where id = $1", Ct, anna.Id);
        app.Todo.Respond = _ => (HttpStatusCode.OK, "{}");

        Assert.DoesNotContain("value=\"todo\"", await SheetAsync(anna));                  // no connection: no button
        await ConnectAsync(app, ["things.read"]);
        Assert.DoesNotContain("value=\"todo\"", await SheetAsync(anna));                  // a connection without the scope plan
        await ConnectAsync(app, ["plan"]);
        Assert.Contains("value=\"todo\"", await SheetAsync(anna));

        var form = "/entries/new?day=2026-12-14";
        var (status, _) = await SettingsPageTests.PostAsync(anna, form, form, ("title", "Water the plants (example)"), ("date", "2026-12-14"), ("start", "09:00"), ("end", "10:00"), ("busy", "1"), ("kind", "event"),
            ("repeat", "none"), ("every", "2"), ("unit", "week"), ("notes", "the ones on the sill"), ("act", "todo"));
        Assert.True(status is HttpStatusCode.Redirect or HttpStatusCode.SeeOther, "answered " + status);
        var sent = Assert.Single(app.Todo.Sent);
        var body = JsonDocument.Parse(sent.Body).RootElement;
        Assert.Equal("Water the plants (example)", body.GetProperty("title").GetString());
        Assert.Equal("2026-12-14", body.GetProperty("dueOn").GetString());
        Assert.False(body.TryGetProperty("dueTime", out _));                                  // never a time, whatever the time fields hold (they hold 09:00 here)
        Assert.Equal("the ones on the sill", body.GetProperty("note").GetString());
        Assert.True(Guid.TryParse(body.GetProperty("ref").GetString(), out _));
        Assert.Equal(0L, await db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1", Ct, anna.Id));
    }
}

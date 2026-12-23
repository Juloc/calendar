using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// The entry services (work package 1 of docs/migration-1.0.md) against a real PostgreSQL: who sees and changes what, what is shared with the family, the bounds of the input, the one write path, the notices, the marks of the tools.
/// They were the endpoint tests of 0.x (IntegrationTests): the same assertions, asked of the services as a person, with the own calendar made as a row (the Google connection is not what is tested here).
/// </summary>
public class EntryTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben, Guid AnnaCal, Guid BenCal) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public T Svc<T>() where T : class, IService => App.Svc<T>();
        public Task<Result<EntriesView>> List(Person p, bool family = false) => p.Run(Svc<ReadEntries>(), new EntryRange(Range.From, Range.To, family ? "family" : null));
        public Task<Result<EntryDto>> Add(Person p, string title, DateTimeOffset start, int minutes = 60) => p.Run(Svc<AddEntry>(), new AddEntryInput(title, start.ToString("o"), start.AddMinutes(minutes).ToString("o"), null, true));
        public Task<Result<EntryDto>> Move(Person p, Guid id, string title, DateTimeOffset start, string? kind = null) => p.Run(Svc<MoveEntry>(), new MoveEntryInput(id, title, start.ToString("o"), start.AddMinutes(60).ToString("o"), Kind: kind));
        public Task<long> Count(string sql, params object?[] args) => Db.Data.ScalarAsync<long>(sql, Ct, args);
    }

    /// <summary>Two people (Anna the administrator, Ben a member), each with an own calendar as the app made it at Google.</summary>
    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        return new World(db, app, anna, ben, await OwnCalendarAsync(db, anna, shared: false), await OwnCalendarAsync(db, ben, shared: false));
    }

    private static async Task<Guid> OwnCalendarAsync(TestDb db, Person p, bool shared)
    {
        var id = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family, ai_visibility) values ($1, $2, $3, 'Plan (example)', 'owner', true, true, $4, 'all')", Ct, id, p.Id, id + "@example.com", shared);
        return id;
    }

    private static (string From, string To) Range => (DateTimeOffset.UtcNow.AddDays(-1).ToString("o"), DateTimeOffset.UtcNow.AddDays(10).ToString("o"));
    private static DateTimeOffset Tomorrow(int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(hour), TimeSpan.Zero);

    private static EntryDto Ok(Result<EntryDto> r) { Assert.True(r.Ok, r.Error?.Code); return r.Value; }

    // ---------- who sees what ----------

    [Fact]
    public async Task A_person_sees_and_changes_only_their_own_rows()
    {
        await using var w = await StartAsync();
        var made = Ok(await w.Add(w.Anna, "Annas dentist (example)", Tomorrow(10)));

        var list = await w.List(w.Ben, family: true);
        Assert.DoesNotContain(list.Value.Mine.Concat(list.Value.Family), e => e.Title is not null && e.Title.Contains("Annas dentist"));     // not in his list, not as family while unshared
        Assert.Empty(list.Value.Family);
        Assert.Equal(ErrorKind.NotFound, (await w.Move(w.Ben, made.Id, "Hijack", Tomorrow(11))).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<DeleteEntry>(), made.Id)).Error!.Kind);
        Assert.Equal("Annas dentist (example)", await w.Db.Data.ScalarAsync<string>("select title from entry where id = $1", Ct, made.Id));      // nothing of his changed it
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), made.Id)).Ok);                                    // and she can
        Assert.Empty((await w.List(w.Anna)).Value.Mine);
        Assert.Equal(0, await w.Count("select count(*) from outbox"));                                        // made and deleted before it was sent: it never existed at Google
    }

    [Fact]
    public async Task What_a_person_shares_reaches_the_other_as_busy_without_a_title_unless_everything_is_opened()
    {
        await using var w = await StartAsync();
        Ok(await w.Add(w.Anna, "Private appointment (example)", Tomorrow(10)));

        async Task Set(bool shared, string visibility) => await w.Db.Data.ExecAsync("update google_calendar set shared_with_family = $2, family_visibility = $3 where id = $1", Ct, w.AnnaCal, shared, visibility);
        await Set(true, "busy");
        var busy = (await w.List(w.Ben, family: true)).Value;
        Assert.Single(busy.Family);
        Assert.Null(busy.Family[0].Title);                                                                      // the title never left the database
        Assert.DoesNotContain("Private appointment", System.Text.Json.JsonSerializer.Serialize(busy));

        await Set(true, "all");
        Assert.Equal("Private appointment (example)", (await w.List(w.Ben, family: true)).Value.Family.Single().Title);

        await Set(true, "none");
        Assert.Empty((await w.List(w.Ben, family: true)).Value.Family);
        await Set(false, "all");
        Assert.Empty((await w.List(w.Ben, family: true)).Value.Family);
        await Set(true, "all");
        Assert.Empty((await w.List(w.Ben)).Value.Family);                                                      // without scope=family nothing of hers is asked for
    }

    // ---------- the bounds of the input ----------

    [Fact]
    public async Task The_input_is_checked_before_anything_is_asked_of_the_database_and_every_wrong_field_is_named()
    {
        await using var w = await StartAsync();
        var start = Tomorrow(10);
        string S(DateTimeOffset t) => t.ToString("o");
        (string Field, string Code)[] Wrong(Result<EntryDto> r) => [.. r.Error!.Fields!.Select(f => (f.Key, f.Value))];

        Assert.Equal([("title", "required")], Wrong(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("", S(start), S(start.AddHours(1))))));
        Assert.Equal([("title", "too_long")], Wrong(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput(new string('x', 201), S(start), S(start.AddHours(1))))));
        Assert.Equal([("end", "end_before_start")], Wrong(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("X", S(start), S(start)))));                      // ends when it starts
        Assert.Equal([("end", "out_of_range")], Wrong(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("X", S(start), S(start.AddDays(15))))));          // longer than 14 days
        Assert.True((await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("X", S(start), S(start.AddDays(14))))).Ok);                                         // exactly 14 days is allowed
        Assert.Equal([("start", "invalid")], Wrong(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("X", "1999-12-31T10:00:00Z", S(start)))));          // before the year 2000
        Assert.Equal([("start", "invalid")], Wrong(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("X", "tomorrow", S(start)))));
        Assert.Equal([("start", "required")], Wrong(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("X", null!, S(start)))));
        Assert.Equal([("kind", "invalid")], Wrong(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("X", S(start), S(start.AddHours(1)), Kind: "holiday"))));      // a kind only the app makes
        Assert.Equal(1, await w.Count("select count(*) from entry"));                                                                                  // only the 14-day one was made

        var read = (string? from, string? to) => w.Anna.Run(w.Svc<ReadEntries>(), new EntryRange(from!, to!));
        Assert.Equal(ErrorKind.Invalid, (await read(S(start), S(start))).Error!.Kind);                                                                 // an empty range
        Assert.Equal(ErrorKind.Invalid, (await read(S(start), S(start.AddDays(43)))).Error!.Kind);                                                     // more than 42 days
        Assert.True((await read(S(start), S(start.AddDays(42)))).Ok);
        Assert.Equal("required", (await read(null, S(start))).Error!.Fields!["from"]);
    }

    [Fact]
    public async Task An_entry_needs_the_own_calendar_and_is_queued_for_Google_with_the_plan_marked_dirty()
    {
        await using var w = await StartAsync();
        await w.Db.Data.ExecAsync("delete from google_calendar where id = $1", Ct, w.BenCal);
        var none = await w.Add(w.Ben, "Without Google (example)", Tomorrow(9));
        Assert.Equal((ErrorKind.Conflict, "google.not_connected"), (none.Error!.Kind, none.Error.Code));
        Assert.Equal(0, await w.Count("select count(*) from entry where user_id = $1", w.Ben.Id));

        var made = Ok(await w.Add(w.Anna, "Walk (example)", Tomorrow(12)));
        Assert.True(made.Pending);
        Assert.True(made.Pinned);                                                                              // placed by hand: the planner never moves it
        Assert.Equal(w.AnnaCal, made.CalendarId);
        Assert.Equal("insert", await w.Db.Data.ScalarAsync<string>("select op from outbox where entry_id = $1 and user_id = $2", Ct, made.Id, w.Anna.Id));
        Assert.Equal(1, await w.Count("select count(*) from plan_state where user_id = $1 and dirty_at is not null", w.Anna.Id));
        var moved = Ok(await w.Move(w.Anna, made.Id, "Walk v2 (example)", Tomorrow(15)));
        Assert.Equal("Walk v2 (example)", moved.Title);
        Assert.Equal("insert", await w.Db.Data.ScalarAsync<string>("select op from outbox where entry_id = $1", Ct, made.Id));             // not sent yet: still one insert, with the new values
        Assert.Equal(Tomorrow(15), (await w.List(w.Anna)).Value.Mine.Single().Start);
    }

    // ---------- the one write path ----------

    [Fact]
    public async Task An_entry_of_a_calendar_that_is_only_read_is_never_changed()
    {
        await using var w = await StartAsync();
        var read = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, chosen) values ($1, $2, 'family-dates@example.com', 'Family dates (example)', 'reader', true)", Ct, read, w.Anna.Id);
        var entry = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, calendar_id, google_event_id, origin, title, starts_at, ends_at, zone, readonly) values ($1, $2, $3, 'e1', 'google', 'Birthday party (example)', $4, $5, 'Europe/Berlin', true)", Ct, entry, w.Anna.Id, read, Tomorrow(9), Tomorrow(10));
        Assert.True((await w.List(w.Anna)).Value.Mine.Single().Readonly);

        var changed = await w.Move(w.Anna, entry, "Changed", Tomorrow(9));
        Assert.Equal((ErrorKind.Conflict, "entry.read_only"), (changed.Error!.Kind, changed.Error.Code));
        var deleted = await w.Anna.Run(w.Svc<DeleteEntry>(), entry);
        Assert.Equal((ErrorKind.Conflict, "entry.read_only"), (deleted.Error!.Kind, deleted.Error.Code));
        Assert.Equal("Birthday party (example)", await w.Db.Data.ScalarAsync<string>("select title from entry where id = $1", Ct, entry));
        Assert.Equal(0, await w.Count("select count(*) from outbox"));                                          // nothing was queued for a calendar the app does not write
    }

    [Fact]
    public async Task A_block_of_a_routine_keeps_its_kind_when_it_is_moved_and_is_cancelled_when_it_is_deleted()
    {
        await using var w = await StartAsync();
        var block = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, zone) values ($1, $2, $3, 'routine', 'routine', 'Stretch (example)', $4, $5, 'Europe/Berlin')", Ct, block, w.Anna.Id, w.AnnaCal, Tomorrow(8), Tomorrow(9));
        var moved = Ok(await w.Move(w.Anna, block, "Stretch (example)", Tomorrow(17), kind: "event"));
        Assert.Equal("routine", moved.Kind);                                                                    // the kind of the block, not the one asked for
        Assert.True(moved.Pinned);                                                                              // moving it pins it
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), block)).Ok);
        Assert.Equal("cancelled", await w.Db.Data.ScalarAsync<string>("select state from entry where id = $1", Ct, block));   // the planner does not lay it again that day
        Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<DeleteEntry>(), block)).Error!.Kind);         // gone is gone
    }

    [Fact]
    public async Task Undo_of_a_delete_works_only_for_the_owner_and_only_for_a_deleted_entry()
    {
        await using var w = await StartAsync();
        var made = Ok(await w.Add(w.Anna, "Annas dentist (example)", Tomorrow(10)));
        Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(made.Id, null))).Error!.Kind);   // not deleted: nothing to take back
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), made.Id)).Ok);

        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(made.Id, null))).Error!.Kind);       // another person: nothing changes
        Assert.Equal(1L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where id = $1 and deleted_at is not null", Ct, made.Id));

        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(made.Id, null))).Ok);
        Assert.Equal(1L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where id = $1 and deleted_at is null", Ct, made.Id));
    }

    // ---------- done and skipped ----------

    [Fact]
    public async Task A_block_is_marked_done_or_skipped_only_by_its_person_and_only_when_it_is_a_block()
    {
        await using var w = await StartAsync();
        var block = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, zone) values ($1, $2, $3, 'routine', 'routine', 'Stretch (example)', $4, $5, 'Europe/Berlin')", Ct, block, w.Anna.Id, w.AnnaCal, Tomorrow(8), Tomorrow(9));
        var hand = Ok(await w.Add(w.Anna, "Dentist (example)", Tomorrow(10)));
        var set = (Person p, Guid id, string state) => p.Run(w.Svc<SetBlockState>(), new BlockStateInput(id, state));

        Assert.Equal(ErrorKind.NotFound, (await set(w.Ben, block, "done")).Error!.Kind);                        // another person's block
        Assert.Equal(ErrorKind.NotFound, (await set(w.Anna, hand.Id, "done")).Error!.Kind);                     // a date of her own is no block
        Assert.Equal("invalid", (await set(w.Anna, block, "cancelled")).Error!.Code);                           // only done, skipped, planned
        Assert.Equal("planned", await w.Db.Data.ScalarAsync<string>("select state from entry where id = $1", Ct, block));

        await w.Db.Data.ExecAsync("delete from plan_state", Ct);
        Assert.Equal("done", Ok(await set(w.Anna, block, "done")).State);
        Assert.Equal(0, await w.Count("select count(*) from plan_state"));                                      // done takes nothing free: no new plan
        Assert.Equal("skipped", Ok(await set(w.Anna, block, "skipped")).State);
        Assert.Equal(1, await w.Count("select count(*) from plan_state where user_id = $1 and dirty_at is not null", w.Anna.Id));   // time came free: the plan is made again
        Assert.Equal(0, await w.Count("select count(*) from outbox where entry_id = $1", block));              // nothing changes at Google
    }

    // ---------- notices ----------

    [Fact]
    public async Task A_notice_is_shown_to_its_person_once_and_only_its_person_clears_it()
    {
        await using var w = await StartAsync();
        var entry = Ok(await w.Add(w.Anna, "Report (example)", Tomorrow(9)));
        await w.App.Services.GetRequiredService<EntryStore>().AddNoticeAsync(w.Anna.Id, entry.Id, "google_won", new { title = "Report v2 (mine)" }, Ct);

        Assert.Empty((await w.Ben.Run(w.Svc<ReadNotices>(), new None())).Value);
        var notices = (await w.Anna.Run(w.Svc<ReadNotices>(), new None())).Value;
        Assert.Single(notices);
        Assert.Equal("google_won", notices[0].Kind);
        Assert.Equal("Report v2 (mine)", notices[0].Lost.GetProperty("title").GetString());                      // the lost values are kept

        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<WriteNoticeSeen>(), notices[0].Id)).Error!.Kind);
        Assert.Single((await w.Anna.Run(w.Svc<ReadNotices>(), new None())).Value);                              // his try changed nothing
        Assert.True((await w.Anna.Run(w.Svc<WriteNoticeSeen>(), notices[0].Id)).Ok);
        Assert.Empty((await w.Anna.Run(w.Svc<ReadNotices>(), new None())).Value);                               // shown once
        Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<WriteNoticeSeen>(), notices[0].Id)).Error!.Kind);
    }

    // ---------- the permission and the marks of the tools ----------

    [Fact]
    public async Task A_member_holds_the_entry_permissions_and_every_entry_service_carries_one_mark_for_the_tool_door()
    {
        await using var w = await StartAsync();
        var services = w.App.Services.GetServices<IService>().Where(s => s.GetType().Namespace == "Calendar.Services" && s.GetType().Name is "ReadEntries" or "AddEntry" or "MoveEntry" or "DeleteEntry" or "ReadNotices" or "WriteNoticeSeen" or "SetBlockState" or "UndoAddEntry").ToList();
        Assert.Equal(8, services.Count);
        foreach (var s in services)
        {
            var t = s.GetType();
            Assert.True(ToolMarks.IsTool(t) ^ t.GetCustomAttributes(typeof(NoToolAttribute), false).Length == 1, $"{t.Name} carries exactly one of [Tool] and [NoTool]");
            Assert.Equal(Area.User, s.Info.Area);
        }
        Assert.Equal(["add_entry", "delete_entry", "move_entry", "read_entries", "read_notices", "set_block_state", "undo_add_entry", "write_notice_seen"], services.Where(s => ToolMarks.IsTool(s.GetType())).Select(s => ToolMarks.Name(s.GetType())).Order().ToArray());
        Assert.Equal(["add_entry", "move_entry", "set_block_state"], services.Where(s => ToolMarks.Main(s.GetType())).Select(s => ToolMarks.Name(s.GetType())).Order().ToArray());
        Assert.Equal(Danger.Dangerous, w.Svc<DeleteEntry>().Info.Danger);                                      // a delete always asks
        Assert.All(services.Where(s => s.Info.Op != Op.Read && s is not DeleteEntry), s => Assert.NotEqual(Danger.Dangerous, s.Info.Danger));
        Assert.True((await w.Ben.Run(w.Svc<ReadEntries>(), new EntryRange(Range.From, Range.To))).Ok);          // a member reads and writes entries
        Assert.True((await w.Ben.Run(w.Svc<AddEntry>(), new AddEntryInput("Mine (example)", Tomorrow(9).ToString("o"), Tomorrow(10).ToString("o")))).Ok);
    }
}

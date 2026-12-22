using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>
/// What the AI's write tools tell the base's "AI changes" part (TOOL-06) and how each is taken back: an add, a move, a delete, a block state and a routine are told with before and after, an AI delete is archived and a restore brings the entry back
/// unchanged, an undo of an add removes it, and nobody else can undo or restore. The base stores the journal and shows the page; here the journal a tool call carries is read (the base's own tests cover the tables and the page).
/// </summary>
public class AiChangeTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static DateTimeOffset Tomorrow(int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(1).AddHours(hour), TimeSpan.Zero);

    private static Task<(Result<EntryDto> Result, AiChangeJournal Journal)> Add(PlanWorld w, string title, DateTimeOffset start) =>
        w.Anna.RunRecorded(w.Svc<AddEntry>(), new EntryInput(title, start.ToString("o"), start.AddHours(1).ToString("o"), Busy: true));

    /// <summary>The columns an entry is made of, as text, to compare a restored entry with the original.</summary>
    private static async Task<string> Snapshot(PlanWorld w, Guid id) => (await w.Db.Data.ScalarAsync<string?>(
        "select concat_ws('|', calendar_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, pinned, readonly, state, location, notes, color, recur, exdates::text, remind_minutes, coalesce(deleted_at::text, 'alive')) from entry where id = $1", Ct, id))!;

    [Fact]
    public async Task An_add_is_told_with_its_after_and_the_undo_takes_the_entry_back_for_its_person_only()
    {
        await using var w = await PlanWorld.StartAsync();
        var (result, journal) = await Add(w, "Dentist (example)", Tomorrow(10));
        var made = Ok(result);
        var change = Assert.Single(journal.Changes);
        Assert.Equal(("create", "entry", made.Id.ToString("D")), (change.Kind, change.Entity, change.Id));
        Assert.Null(change.Before);
        Assert.Equal("Dentist (example)", (string?)change.After!["title"]);
        Assert.Empty(journal.Archives);
        Assert.Equal(typeof(UndoAddEntry), w.Svc<AddEntry>().Info.Undo);

        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoAddEntry>(), made.Id)).Error!.Kind);                // nobody else can undo it (404)
        Assert.Empty((await w.Entries(w.Ben)).Mine);
        Assert.Single((await w.Entries(w.Anna)).Mine);
        Assert.True((await w.Anna.Run(w.Svc<UndoAddEntry>(), made.Id)).Ok);
        Assert.Empty((await w.Entries(w.Anna)).Mine);                                                                      // the before state: no entry
        Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<UndoAddEntry>(), made.Id)).Error!.Kind);               // once
    }

    [Fact]
    public async Task A_page_call_is_never_recorded_and_a_delete_by_a_page_stays_a_delete()
    {
        await using var w = await PlanWorld.StartAsync();
        var made = Ok(await w.AddEntry(w.Anna, "By hand (example)", Tomorrow(9), Tomorrow(10)));
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), made.Id)).Ok);                                                // no journal: nothing archived, as before
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from outbox", Ct));
    }

    [Fact]
    public async Task A_move_and_a_block_state_are_told_with_before_and_after()
    {
        await using var w = await PlanWorld.StartAsync();
        var made = Ok((await Add(w, "Call (example)", Tomorrow(10))).Result);
        var (moved, journal) = await w.Anna.RunRecorded(w.Svc<MoveEntry>(), new MoveEntryInput(made.Id, "Call moved (example)", Tomorrow(14).ToString("o"), Tomorrow(15).ToString("o")));
        Ok(moved);
        var change = Assert.Single(journal.Changes);
        Assert.Equal(("update", "entry"), (change.Kind, change.Entity));
        Assert.Equal("Call (example)", (string?)change.Before!["title"]);
        Assert.Equal("Call moved (example)", (string?)change.After!["title"]);
        Assert.NotEqual((string?)change.Before["start"], (string?)change.After["start"]);

        await w.AddRoutine(w.Anna, PlanWorld.Walk());
        await w.Run(w.Anna);
        var block = (await w.Blocks(w.Anna))[0];
        var (done, stateJournal) = await w.Anna.RunRecorded(w.Svc<SetBlockState>(), new BlockStateInput(block.Id, "done"));
        Ok(done);
        var state = Assert.Single(stateJournal.Changes);
        Assert.Equal(("planned", "done"), ((string?)state.Before!["state"], (string?)state.After!["state"]));
        Assert.Equal(block.Id.ToString("D"), state.Id);
    }

    [Fact]
    public async Task A_delete_of_the_AI_is_archived_whole_and_a_restore_brings_the_entry_back_unchanged()
    {
        await using var w = await PlanWorld.StartAsync();
        var made = Ok((await Add(w, "Dentist (example)", Tomorrow(10))).Result);
        var original = await Snapshot(w, made.Id);
        Assert.Equal(typeof(RestoreEntry), w.Svc<DeleteEntry>().Info.Restore);

        var (deleted, journal) = await w.Anna.RunRecorded(w.Svc<DeleteEntry>(), made.Id);
        Assert.True(deleted.Ok);
        var archived = Assert.Single(journal.Archives);
        Assert.Equal(("entry", made.Id.ToString("D")), (archived.Entity, archived.Id));
        Assert.Empty(journal.Changes);                                                            // the base makes the change "delete" from the archive
        Assert.Empty((await w.Entries(w.Anna)).Mine);

        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<RestoreEntry>(), archived)).Error!.Kind);                // another person's session cannot restore it
        Assert.Empty((await w.Entries(w.Anna)).Mine);
        Assert.True((await w.Anna.Run(w.Svc<RestoreEntry>(), archived)).Ok);
        Assert.Equal(original, await Snapshot(w, made.Id));                                                                // title, times, calendar, origin: equal
        Assert.Single((await w.Entries(w.Anna)).Mine);
        Assert.Equal("exists", (await w.Anna.Run(w.Svc<RestoreEntry>(), archived)).Error!.Code!.Split('.')[^1]);          // once
    }

    [Fact]
    public async Task A_restore_keeps_place_note_colour_repeat_dates_taken_out_and_reminder_also_after_the_purge()
    {
        await using var w = await PlanWorld.StartAsync();
        var start = Tomorrow(10);
        var made = Ok((await w.Anna.RunRecorded(w.Svc<AddEntry>(), new EntryInput("Choir (example)", start.ToString("o"), start.AddHours(1).ToString("o"), Busy: true,
            Location: "Hall (example)", Notes: "bring the sheets", Color: "tomato", Recur: "FREQ=WEEKLY", RemindMinutes: 30))).Result);
        await w.Db.Data.ExecAsync("update entry set exdates = '{2031-03-04,2031-03-11}' where id = $1", Ct, made.Id);
        var original = await Snapshot(w, made.Id);
        Assert.Contains("Hall (example)|bring the sheets|tomato|FREQ=WEEKLY|{2031-03-04,2031-03-11}|30", original);

        var (_, journal) = await w.Anna.RunRecorded(w.Svc<DeleteEntry>(), made.Id);
        var archived = journal.Archives[0];
        Assert.Equal("Hall (example)", (string?)JsonNode.Parse(archived.Json)!["location"]);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<RestoreEntry>(), archived)).Error!.Kind);                // the owner check stays
        Assert.True((await w.Anna.Run(w.Svc<RestoreEntry>(), archived)).Ok);                                               // the entry is still in the bin: made alive again
        Assert.Equal(original, await Snapshot(w, made.Id));

        var (_, again) = await w.Anna.RunRecorded(w.Svc<DeleteEntry>(), made.Id);
        await w.Db.Data.ExecAsync("delete from outbox", Ct);
        await w.Db.Data.ExecAsync("delete from entry where id = $1", Ct, made.Id);                                         // purged after 30 days
        Assert.True((await w.Anna.Run(w.Svc<RestoreEntry>(), again.Archives[0])).Ok);                                      // made again with the same id
        Assert.Equal(original, await Snapshot(w, made.Id));
    }

    [Fact]
    public async Task An_archive_from_before_the_extras_were_kept_still_restores()
    {
        await using var w = await PlanWorld.StartAsync();
        var made = Ok((await Add(w, "Old (example)", Tomorrow(10))).Result);
        var (_, journal) = await w.Anna.RunRecorded(w.Svc<DeleteEntry>(), made.Id);
        var json = JsonNode.Parse(journal.Archives[0].Json)!.AsObject();
        foreach (var key in new[] { "location", "notes", "color", "recur", "exdates", "remindMinutes" }) json.Remove(key);          // the old format
        var old = journal.Archives[0] with { Json = json.ToJsonString() };
        await w.Db.Data.ExecAsync("delete from outbox", Ct);
        await w.Db.Data.ExecAsync("delete from entry where id = $1", Ct, made.Id);
        Assert.True((await w.Anna.Run(w.Svc<RestoreEntry>(), old)).Ok);
        Assert.Equal(("Old (example)", null, null, null, null, "{}", null), (await w.Db.Data.QueryAsync("select title, location, notes, color, recur, exdates::text, remind_minutes from entry where id = $1",
            r => (r.GetString(0), r.TextOrNull(1), r.TextOrNull(2), r.TextOrNull(3), r.TextOrNull(4), r.GetString(5), r.IsDBNull(6) ? (short?)null : r.GetInt16(6)), Ct, made.Id)).Single());
    }

    [Fact]
    public async Task A_restore_after_the_delete_was_sent_makes_a_new_event_and_after_the_purge_makes_the_entry_again()
    {
        await using var w = await PlanWorld.StartAsync();
        var made = Ok((await Add(w, "Sent (example)", Tomorrow(10))).Result);
        await w.Db.Data.ExecAsync("delete from outbox", Ct);
        await w.Db.Data.ExecAsync("update entry set google_event_id = 'ev1', google_etag = 'e1' where id = $1", Ct, made.Id);             // it reached Google
        var (_, journal) = await w.Anna.RunRecorded(w.Svc<DeleteEntry>(), made.Id);
        Assert.Equal("delete", await w.Db.Data.ScalarAsync<string>("select op from outbox where entry_id = $1", Ct, made.Id));
        await w.Db.Data.ExecAsync("delete from outbox", Ct);                                                                            // the delete was sent
        var archived = journal.Archives[0];
        Assert.True((await w.Anna.Run(w.Svc<RestoreEntry>(), archived)).Ok);
        Assert.Equal("insert", await w.Db.Data.ScalarAsync<string>("select op from outbox where entry_id = $1", Ct, made.Id));         // a new event is made
        Assert.Null(await w.Db.Data.ScalarAsync<string?>("select google_event_id from entry where id = $1", Ct, made.Id));

        var original = await Snapshot(w, made.Id);
        var (_, again) = await w.Anna.RunRecorded(w.Svc<DeleteEntry>(), made.Id);
        await w.Db.Data.ExecAsync("delete from outbox", Ct);
        await w.Db.Data.ExecAsync("delete from entry where id = $1", Ct, made.Id);                                                       // purged after 30 days
        Assert.True((await w.Anna.Run(w.Svc<RestoreEntry>(), again.Archives[0])).Ok);
        Assert.Equal(original, await Snapshot(w, made.Id));
    }

    [Fact]
    public async Task A_delete_not_yet_sent_is_withdrawn_by_the_restore()
    {
        await using var w = await PlanWorld.StartAsync();
        var made = Ok((await Add(w, "Pending (example)", Tomorrow(10))).Result);
        await w.Db.Data.ExecAsync("delete from outbox", Ct);
        await w.Db.Data.ExecAsync("update entry set google_event_id = 'ev2' where id = $1", Ct, made.Id);
        var (_, journal) = await w.Anna.RunRecorded(w.Svc<DeleteEntry>(), made.Id);
        Assert.True((await w.Anna.Run(w.Svc<RestoreEntry>(), journal.Archives[0])).Ok);
        Assert.Equal("update", await w.Db.Data.ScalarAsync<string>("select op from outbox", Ct));          // the event is still at Google: it is written once more, in case the delete had swallowed a change
        Assert.Equal("ev2", await w.Db.Data.ScalarAsync<string>("select google_event_id from entry where id = $1", Ct, made.Id));
    }

    [Fact]
    public async Task An_entry_of_a_read_only_calendar_is_never_deleted_archived_or_restored()
    {
        await using var w = await PlanWorld.StartAsync();
        var cal = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen) values ($1, $2, 'family@example.com', 'Family (example)', 'reader', false, true)", Ct, cal, w.Anna.Id);
        var id = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, all_day, zone, busy, pinned, readonly) values ($1, $2, $3, 'google', 'event', 'Family dinner (example)', $4, $5, false, 'UTC', true, false, true)",
            Ct, id, w.Anna.Id, cal, Tomorrow(18), Tomorrow(19));
        var before = await Snapshot(w, id);
        var (deleted, journal) = await w.Anna.RunRecorded(w.Svc<DeleteEntry>(), id);
        Assert.Equal("entry.read_only", deleted.Error!.Code);
        Assert.Empty(journal.Archives);
        var forged = new AiArchived("entry", id.ToString("D"), new JsonObject { ["calendarId"] = cal.ToString("D"), ["origin"] = "google", ["kind"] = "event", ["title"] = "X", ["start"] = Tomorrow(1).ToString("o"), ["end"] = Tomorrow(2).ToString("o"), ["allDay"] = false, ["zone"] = "UTC", ["busy"] = true, ["pinned"] = false, ["state"] = "planned" }.ToJsonString());
        Assert.Equal("entry.exists", (await w.Anna.Run(w.Svc<RestoreEntry>(), forged)).Error!.Code);                                      // alive: not touched
        await w.Db.Data.ExecAsync("update entry set deleted_at = now() where id = $1", Ct, id);
        Assert.Equal("entry.read_only", (await w.Anna.Run(w.Svc<RestoreEntry>(), forged)).Error!.Code);                                  // a forged archive never opens a read-only entry
        Assert.Contains("Family dinner (example)", await Snapshot(w, id));
        Assert.EndsWith("alive", before);
    }

    [Fact]
    public async Task A_routine_added_by_the_AI_is_told_and_its_undo_removes_it_for_its_person_only()
    {
        await using var w = await PlanWorld.StartAsync();
        var (result, journal) = await w.Anna.RunRecorded(w.Svc<AddRoutine>(), PlanWorld.Walk());
        var routine = Ok(result);
        var change = Assert.Single(journal.Changes);
        Assert.Equal(("create", "routine", routine.Id.ToString("D")), (change.Kind, change.Entity, change.Id));
        Assert.Equal("Walk (example)", (string?)change.After!["title"]);
        Assert.Equal(typeof(UndoAddRoutine), w.Svc<AddRoutine>().Info.Undo);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoAddRoutine>(), routine.Id)).Error!.Kind);
        Assert.Single(Ok(await w.Anna.Run(w.Svc<ReadRoutines>(), new None())));
        Assert.True((await w.Anna.Run(w.Svc<UndoAddRoutine>(), routine.Id)).Ok);
        Assert.Empty(Ok(await w.Anna.Run(w.Svc<ReadRoutines>(), new None())));                                                           // the before state: no routine
    }
}

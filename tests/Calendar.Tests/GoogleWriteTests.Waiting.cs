using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// What the person does while a write waits, is on its way, was answered with an error, or was made and its answer lost: in the end the app and Google hold the same, or the person was told by a notice that keeps their version. One test
/// for each way a change was once lost or doubled.
/// </summary>
public partial class GoogleWriteTests
{
    private const string Plan = "plan";

    private static async Task<string> CalendarFor(World w, string which)
    {
        if (which == Plan) return w.Google.OwnCalendarId(Anna)!;
        await w.Read(Work, "all", aiEdit: true);
        return Work;
    }

    private static async Task<EntryDto> NewEntry(World w, string which, string title, int days = 2, int hour = 9) =>
        Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput(title, Iso(At(days, hour)), Iso(At(days, hour + 1)), Calendar: which == Plan ? null : await w.CalendarId(Work))));

    private static List<string> Titles(World w, string calendar) => [.. w.Google.Listed(Anna, calendar).Select(e => e["summary"]!.GetValue<string>()).Order(StringComparer.Ordinal)];

    // ---------- 1: an insert or a restore that arrived without an answer, changed since ----------

    [Theory]
    [InlineData(Work)]
    [InlineData(Plan)]
    public async Task A_change_made_after_a_lost_insert_reaches_Google(string which)
    {
        await using var w = await StartAsync();
        var calendar = await CalendarFor(w, which);
        var made = await NewEntry(w, which, "Draft (example)");
        w.Google.LoseNextWriteAnswer();
        await w.Round();
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(made, "Final (example)", location: "Hall (example)"))).Ok);
        await w.Round();
        await w.Round();
        var there = Assert.Single(w.Google.Listed(Anna, calendar), e => e["summary"]!.GetValue<string>() is "Draft (example)" or "Final (example)");
        Assert.Equal(("Final (example)", "Hall (example)"), (there["summary"]!.GetValue<string>(), there["location"]!.GetValue<string>()));
        Assert.Equal("Final (example)", (await w.Entry("Final (example)")).Title);
        Assert.Equal(0, await w.Waiting());
        Assert.Empty(await w.Notices());
    }

    [Fact]
    public async Task A_place_taken_away_after_a_lost_insert_is_taken_away_at_Google_too()
    {
        await using var w = await StartAsync();
        var work = await w.Read(Work);
        var made = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Placed (example)", Iso(At(2, 9)), Iso(At(2, 10)), Location: "Hall (example)", Calendar: work)));
        w.Google.LoseNextWriteAnswer();
        await w.Round();
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(made, location: ""))).Ok);
        await w.Round();
        await w.Round();
        var there = Assert.Single(w.Google.Listed(Anna, Work), e => e["summary"]!.GetValue<string>() == "Placed (example)");
        Assert.True(string.IsNullOrEmpty(there["location"]?.GetValue<string>()));
        Assert.Null((await w.Entry("Placed (example)")).Location);
        Assert.Equal(0, await w.Waiting());
    }

    [Fact]
    public async Task A_change_made_after_a_restore_whose_answer_was_lost_reaches_Google()
    {
        await using var w = await StartAsync();
        var id = Add(w, Event("Back (example)"));
        await w.Read(Work);
        var entry = await w.Entry("Back (example)");
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id)).Ok);
        await w.Round();
        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(entry.Id, null))).Ok);
        w.Google.LoseNextWriteAnswer();
        await w.Round();
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, "Back and renamed (example)"))).Ok);
        await w.Round();
        await w.Round();
        Assert.Equal("Back and renamed (example)", w.Google.Raw(Anna, Work, id)!["summary"]!.GetValue<string>());
        Assert.Equal("Back and renamed (example)", (await w.Entry("Back and renamed (example)")).Title);
        Assert.Equal(0, await w.Waiting());
        Assert.Empty(await w.Notices());
    }

    // ---------- 2: add, delete, undo; a delete that arrived without an answer, taken back ----------

    [Theory]
    [InlineData(Work, false)]
    [InlineData(Work, true)]
    [InlineData(Plan, false)]
    [InlineData(Plan, true)]
    public async Task An_entry_added_deleted_and_brought_back_before_Google_is_reached_is_sent(string which, bool tried)
    {
        await using var w = await StartAsync();
        var calendar = await CalendarFor(w, which);
        w.Google.SetDown(true);
        var made = await NewEntry(w, which, "Offline (example)");
        if (tried) await w.Round();
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), made.Id)).Ok);
        if (tried) await w.Round();
        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(made.Id, null))).Ok);
        w.Google.SetDown(false);
        await w.Round();
        await w.Round();
        Assert.Single(Titles(w, calendar), t => t == "Offline (example)");
        Assert.Equal("Offline (example)", (await w.Entry("Offline (example)")).Title);
        Assert.Equal(0, await w.Waiting());
        Assert.Empty(await w.Notices());
    }

    // the change waits when the delete goes out: the event is deleted without it, and must not come back without it
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_change_still_unsent_when_its_delete_went_out_comes_with_the_restore(bool answerLost)
    {
        await using var w = await StartAsync();
        var id = Add(w, Event("Noted (example)"));
        await w.Read(Work);
        var entry = await w.Entry("Noted (example)");
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, notes: "Bring cake (example)"))).Ok);
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id)).Ok);
        await w.Round();
        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(entry.Id, null))).Ok);
        if (answerLost) w.Google.LoseNextWriteAnswer();
        await w.Round();
        await w.Round();
        Assert.Equal("Bring cake (example)", w.Google.Raw(Anna, Work, id)!["description"]?.GetValue<string>());
        Assert.Equal("Bring cake (example)", (await w.Entry("Noted (example)")).Notes);
        Assert.Equal(0, await w.Waiting());
        Assert.Empty(await w.Notices());
    }

    // add, delete, undo, take the undo back and undo again, all before anything was sent: the entry is still new for Google
    [Theory]
    [InlineData(Work)]
    [InlineData(Plan)]
    public async Task An_entry_deleted_and_brought_back_twice_before_it_was_sent_is_sent(string which)
    {
        await using var w = await StartAsync();
        var calendar = await CalendarFor(w, which);
        var made = await NewEntry(w, which, "Twice (example)");
        for (var i = 0; i < 2; i++)
        {
            Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), made.Id)).Ok);
            Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(made.Id, null))).Ok);
        }
        await w.Round();
        await w.Round();
        Assert.Single(Titles(w, calendar), t => t == "Twice (example)");
        Assert.Equal("Twice (example)", (await w.Entry("Twice (example)")).Title);
        Assert.Equal(0, await w.Waiting());
    }

    // a delete was sent; then restore, delete and restore wait for the next send: the event must come back
    [Fact]
    public async Task A_restore_stays_when_a_delete_and_another_restore_wait_on_top_of_it()
    {
        await using var w = await StartAsync();
        var id = Add(w, Event("Twice back (example)"));
        await w.Read(Work);
        var entry = await w.Entry("Twice back (example)");
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id)).Ok);
        await w.Round();
        for (var i = 0; i < 2; i++)
        {
            Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(entry.Id, null))).Ok);
            if (i == 0) Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id)).Ok);
        }
        await w.Round();
        await w.Round();
        Assert.Equal("confirmed", w.Google.Raw(Anna, Work, id)!["status"]!.GetValue<string>());
        Assert.Equal("Twice back (example)", (await w.Entry("Twice back (example)")).Title);
        Assert.Equal(0, await w.Waiting());
        Assert.Empty(await w.Notices());
    }

    // ---------- Google wins over a date taken out that never reached it ----------

    [Fact]
    public async Task A_date_taken_out_that_Google_never_got_comes_back_when_Googles_version_wins()
    {
        await using var w = await StartAsync();
        var plan = w.Google.OwnCalendarId(Anna)!;
        var made = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Yoga (example)", Iso(Local(1, 7)), Iso(Local(1, 8)), Recur: "FREQ=WEEKLY;COUNT=4")));
        await w.Round();
        var dates = await Dates(w, "Yoga (example)");
        Assert.True((await w.Anna.Run(w.Svc<DeleteOccurrence>(), new OccurrenceRef(made.Id, dates[1].OccurrenceDate!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))).Ok);
        w.Google.EditEvent(Anna, plan, w.Google.StoredIds(Anna, plan).Single(), "Phone (example)");
        await w.Round();
        await w.Round();
        Assert.Equal(Starts2(w, plan, "Phone (example)").Count, (await Dates(w, "Phone (example)")).Count);
        Assert.Equal(4, (await Dates(w, "Phone (example)")).Count);
        Assert.Equal(["google_won"], await w.Notices());
    }

    [Theory]
    [InlineData(Work)]
    [InlineData(Plan)]
    public async Task A_delete_whose_answer_was_lost_is_taken_back_and_stays_taken_back(string which)
    {
        await using var w = await StartAsync();
        var calendar = await CalendarFor(w, which);
        var made = await NewEntry(w, which, "Stays (example)");
        await w.Round();
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), made.Id)).Ok);
        w.Google.LoseNextWriteAnswer();
        await w.Round();
        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(made.Id, null))).Ok);
        await w.Round();
        await w.Round();
        Assert.Single(Titles(w, calendar), t => t == "Stays (example)");
        Assert.Single(await w.Entries(), e => e.Title == "Stays (example)");
        Assert.Equal(0, await w.Waiting());
        Assert.Empty(await w.Notices());
    }

    // ---------- 3: a series step that arrived in part, or without an answer, taken back ----------

    [Theory]
    [InlineData("following")]
    [InlineData("all")]
    [InlineData("delete-all")]
    [InlineData("delete-following")]
    public async Task A_series_step_that_may_have_arrived_is_taken_back_by_a_step_and_not_dropped(string what)
    {
        await using var w = await StartAsync();
        Series(w, "Team (example)", "FREQ=WEEKLY");
        await w.Read(Work);
        var all = Starts(w, "Team (example)");
        var from = (await Dates(w, "Team (example)"))[2];
        w.Google.LoseNextWriteAnswer();          // the (first) call arrives and its answer is lost
        if (what.StartsWith("delete-", StringComparison.Ordinal))
            Assert.True((await w.Anna.Run(w.Svc<DeleteSeries>(), new SeriesDeleteInput(from.Id, what["delete-".Length..]))).Ok);
        else
            Assert.True((await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(from.Id, what, Values(from, "New team (example)"), KeepRepeat: true))).Ok);
        Assert.Equal(1, await w.Waiting());
        var line = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items[0].Lines[0];
        Assert.True((await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(line.Id))).Ok);
        for (var i = 0; i < 3; i++) await w.Round();
        Assert.Equal(all, Starts(w, "Team (example)"));
        Assert.Empty(Starts(w, "New team (example)"));
        Assert.Equal(all.Count(s => s < DateTimeOffset.UtcNow.AddDays(35)), (await Dates(w, "Team (example)")).Count(d => d.Start < DateTimeOffset.UtcNow.AddDays(35)));
        Assert.Equal(0, await w.Waiting());
        Assert.Empty(await w.Notices());
    }

    // ---------- 4: the new half of a split in the app's own calendars is deleted before it was sent ----------

    [Fact]
    public async Task Deleting_the_new_half_before_it_is_sent_still_ends_the_old_series_at_Google()
    {
        await using var w = await StartAsync();
        var plan = w.Google.OwnCalendarId(Anna)!;
        var made = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Yoga (example)", Iso(Local(1, 7)), Iso(Local(1, 8)), Recur: "FREQ=WEEKLY;COUNT=5")));
        await w.Round();
        var third = (await Dates(w, "Yoga (example)"))[2];
        w.Google.SetDown(true);
        Assert.True((await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(made.Id, "following", Values(third, "Pilates (example)"), true, third.OccurrenceDate!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))).Ok);
        var half = (await Dates(w, "Pilates (example)"))[0];
        Assert.True((await w.Anna.Run(w.Svc<DeleteSeries>(), new SeriesDeleteInput(half.Id, "all"))).Ok);
        w.Google.SetDown(false);
        await w.Round();
        await w.Round();
        Assert.Equal(2, Starts2(w, plan, "Yoga (example)").Count);
        Assert.Empty(Starts2(w, plan, "Pilates (example)"));
        Assert.Equal(2, (await Dates(w, "Yoga (example)")).Count);
        Assert.Equal(0, await w.Waiting());
    }

    private static List<DateTimeOffset> Starts2(World w, string calendar, string title) =>
        [.. w.Google.Listed(Anna, calendar).Where(e => e["summary"]!.GetValue<string>() == title)
            .Select(e => DateTimeOffset.Parse((e["start"]!["dateTime"] ?? e["start"]!["date"])!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal)).Order()];

    // ---------- 5: a value that was empty before is heard of when it is emptied again ----------

    [Fact]
    public async Task Taking_back_a_place_that_was_added_asks_about_the_guests()
    {
        await using var w = await StartAsync();
        var body = Event("Board (example)");
        body["attendees"] = Guests(2);
        Add(w, body);
        await w.Read(Work);
        var entry = await w.Entry("Board (example)");
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, location: "Room 9 (example)", notify: "none"))).Ok);
        await w.Round();
        var writes = w.Writes(Work).Count;
        var line = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items[0].Lines[0];
        Assert.Equal("entry.ask_guests", (await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(line.Id))).Error!.Code);
        await w.Round();
        Assert.Equal(writes, w.Writes(Work).Count);
    }

    // ---------- 6: the answer of an earlier write does not take over a delete that waits ----------

    [Fact]
    public async Task A_late_answer_leaves_the_waiting_delete_with_its_guest_choice()
    {
        await using var w = await StartAsync();
        var body = Event("Board (example)");
        body["attendees"] = Guests(2);
        var id = Add(w, body);
        await w.Read(Work);
        var entry = await w.Entry("Board (example)");
        Assert.True((await w.Anna.Run(w.Svc<DeleteAsked>(), new DeleteAskedInput(entry.Id, "all"))).Ok);
        await w.App.Services.GetRequiredService<EntryStore>().SetSentAsync(entry.Id, id, w.Google.Raw(Anna, Work, id)!["etag"]!.GetValue<string>(), null, Ct);
        await w.Round();
        Assert.Equal(("DELETE", "all"), (w.Writes(Work)[^1].Method, w.Writes(Work)[^1].SendUpdates));
        Assert.Empty(await w.Notices());
    }

    // ---------- 7: a change of a series keeps what the app does not show ----------

    private static JsonObject Mail() => new()
    {
        ["useDefault"] = false,
        ["overrides"] = new JsonArray(new JsonObject { ["method"] = "popup", ["minutes"] = 10 }, new JsonObject { ["method"] = "email", ["minutes"] = 60 }),
    };

    private static string Methods(JsonNode? reminders) => string.Join(",", reminders!["overrides"]!.AsArray().Select(o => o!["method"]!.GetValue<string>() + ":" + o["minutes"]!.GetValue<int>()).Order(StringComparer.Ordinal));

    [Theory]
    [InlineData("all")]
    [InlineData("following")]
    [InlineData("becomes")]
    public async Task A_change_of_a_series_keeps_the_email_reminder(string what)
    {
        await using var w = await StartAsync();
        var body = what == "becomes" ? Event("Plants (example)") : new JsonObject { ["summary"] = "Plants (example)", ["start"] = Moment(Local(1, 18), "Europe/Berlin"), ["end"] = Moment(Local(1, 19), "Europe/Berlin"), ["recurrence"] = new JsonArray("RRULE:FREQ=WEEKLY") };
        body["reminders"] = Mail();
        var master = Add(w, body);
        await w.Read(Work);
        var one = (await Dates(w, "Plants (example)"))[what == "becomes" ? 0 : 2];
        var values = Values(one, "Water (example)", recur: what == "becomes" ? "FREQ=WEEKLY" : null) with { Reminders = [30] };
        var scope = what == "following" ? "following" : "all";
        Ok(await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(one.Id, scope, values, KeepRepeat: what != "becomes")));
        await w.Round();
        var changed = w.Google.StoredIds(Anna, Work).Select(i => w.Google.Raw(Anna, Work, i)!).Single(e => e["summary"]!.GetValue<string>() == "Water (example)" && e["recurrence"] is not null);
        Assert.Equal("email:60,popup:30", Methods(changed["reminders"]));
        var line = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items[0].Lines[0];
        Ok(await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(line.Id)));
        await w.Round();
        Assert.Equal("email:60,popup:10", Methods(w.Google.Raw(Anna, Work, master)!["reminders"]));
        Assert.Empty(await w.Notices());
    }

    [Theory]
    [InlineData("all")]
    [InlineData("following")]
    [InlineData("becomes")]
    public async Task A_change_of_a_series_never_writes_over_a_note_longer_than_the_app_shows(string what)
    {
        await using var w = await StartAsync();
        var body = what == "becomes" ? Event("Long (example)") : new JsonObject { ["summary"] = "Long (example)", ["start"] = Moment(Local(1, 18), "Europe/Berlin"), ["end"] = Moment(Local(1, 19), "Europe/Berlin"), ["recurrence"] = new JsonArray("RRULE:FREQ=WEEKLY") };
        body["description"] = new string('n', EntryRules.MaxNotes + 500);
        var master = Add(w, body);
        await w.Read(Work);
        var one = (await Dates(w, "Long (example)"))[what == "becomes" ? 0 : 2];
        var values = Values(one, recur: what == "becomes" ? "FREQ=WEEKLY" : null) with { Notes = "Short (example)" };
        var writes = w.Writes(Work).Count;
        var result = await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(one.Id, what == "following" ? "following" : "all", values, KeepRepeat: what != "becomes"));
        Assert.Equal("entry.too_long", result.Error?.Code);
        await w.Round();
        Assert.Equal(writes, w.Writes(Work).Count);
        Assert.Equal(EntryRules.MaxNotes + 500, w.Google.Raw(Anna, Work, master)!["description"]!.GetValue<string>().Length);
    }

    // ---------- 8: the latest actor decides whose rules a waiting change is held to ----------

    [Fact]
    public async Task A_waiting_change_the_ai_made_last_is_not_sent_once_its_switch_is_off()
    {
        await using var w = await StartAsync();
        var id = Add(w, Event("Lunch (example)"));
        var work = await w.Read(Work, "all", aiEdit: true);
        var entry = await w.Entry("Lunch (example)");
        w.Google.SetDown(true);
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, location: "Hall (example)"))).Ok);
        Assert.True((await w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), Change(entry, "By the AI (example)"))).Ok);
        Ok(await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(work, null, null, null, null, null, false)));
        w.Google.SetDown(false);
        await w.Round();
        await w.Round();
        Assert.Empty(w.Writes(Work));
        Assert.Equal("Lunch (example)", w.Google.Raw(Anna, Work, id)!["summary"]!.GetValue<string>());
        Assert.Equal(["refused"], await w.Notices());
        Assert.Equal("Hall (example)", await w.Db.Data.ScalarAsync<string>("select lost->>'location' from sync_notice where user_id = $1", Ct, w.Anna.Id));
    }

    [Theory]
    [InlineData("save")]
    [InlineData("save unchanged")]
    [InlineData("delete and restore")]
    public async Task A_person_who_acts_after_the_ai_makes_the_waiting_change_their_own(string act)
    {
        await using var w = await StartAsync();
        var id = Add(w, Event("Lunch (example)"));
        var work = await w.Read(Work, "all", aiEdit: true);
        var entry = await w.Entry("Lunch (example)");
        w.Google.SetDown(true);
        Assert.True((await w.Anna.RunVia(Via.Platform, w.Svc<MoveEntry>(), Change(entry, "By the AI (example)"))).Ok);
        var now = await w.Entry("By the AI (example)");
        if (act == "delete and restore")
        {
            Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), entry.Id)).Ok);
            Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(entry.Id, null))).Ok);
        }
        else Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), act == "save" ? Change(now, location: "Hall (example)") : Change(now))).Ok);
        Ok(await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(work, null, null, null, null, null, false)));
        w.Google.SetDown(false);
        await w.Round();
        await w.Round();
        Assert.Equal("By the AI (example)", w.Google.Raw(Anna, Work, id)!["summary"]!.GetValue<string>());
        Assert.Empty(await w.Notices());
        Assert.Equal(0, await w.Waiting());
    }

    [Fact]
    public async Task An_entry_the_ai_added_and_the_person_deleted_and_restored_is_sent()
    {
        await using var w = await StartAsync();
        var work = await w.Read(Work, "all", aiEdit: true);
        var made = Ok(await w.Anna.RunVia(Via.Platform, w.Svc<AddEntry>(), new AddEntryInput("By the AI (example)", Iso(At(2, 9)), Iso(At(2, 10)), Calendar: work)));
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), made.Id)).Ok);
        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(made.Id, null))).Ok);
        Ok(await w.Anna.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(work, null, null, null, null, null, false)));
        await w.Round();
        Assert.Single(Titles(w, Work), t => t == "By the AI (example)");
        Assert.Empty(await w.Notices());
    }

    // ---------- 9: a waiting change whose calendar goes is told ----------

    [Theory]
    [InlineData("list")]
    [InlineData("disconnect")]
    public async Task A_waiting_change_whose_calendar_goes_is_told(string how)
    {
        await using var w = await StartAsync();
        Add(w, Event("Lunch (example)"));
        await w.Read(Work);
        var entry = await w.Entry("Lunch (example)");
        w.Google.SetDown(true);
        Assert.True((await w.Anna.Run(w.Svc<MoveEntry>(), Change(entry, "Lunch at one (example)"))).Ok);
        await w.Round();
        w.Google.SetDown(false);
        if (how == "list")
        {
            w.Google.RemoveCalendarFromList(Anna, Work);
            Ok(await w.Anna.Run(w.Svc<RefreshGoogleCalendars>(), new None()));
        }
        else
        {
            Assert.Matches("(angekommen|at Google): 1 ", await Page(w, "/settings/google/disconnect"));
            Ok(await w.Anna.DisconnectAsync());
        }
        Assert.Equal(["dropped"], await w.Notices());
        Assert.Equal("Lunch at one (example)", await w.Db.Data.ScalarAsync<string>("select lost->>'title' from sync_notice where user_id = $1", Ct, w.Anna.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_new_entry_of_a_kept_calendar_that_still_waits_at_a_disconnect_is_sent_after_the_reconnect(bool arrived)
    {
        await using var w = await StartAsync();
        var plan = w.Google.OwnCalendarId(Anna)!;
        if (!arrived) w.Google.SetDown(true);
        await NewEntry(w, Plan, "Kept (example)");
        if (arrived) w.Google.LoseNextWriteAnswer();
        await w.Round();
        w.Google.SetDown(false);
        Ok(await w.Anna.DisconnectAsync());
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        await w.Round();
        await w.Round();
        Assert.Single(Titles(w, plan), t => t == "Kept (example)");
        Assert.Single(await w.Entries(), e => e.Title == "Kept (example)");
    }

    // ---------- 10: the journal says "taken back" only once it arrived ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_series_taken_back_is_said_to_be_only_once_Google_has_it(bool refused)
    {
        await using var w = await StartAsync();
        Series(w, "Run (example)", "FREQ=WEEKLY");
        await w.Read(Work);
        var one = (await Dates(w, "Run (example)"))[1];
        Ok(await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(one.Id, "all", Values(one, "Walk (example)"), KeepRepeat: true)));
        var line = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items[0].Lines[0];
        Ok(await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(line.Id)));
        var waiting = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items.SelectMany(i => i.Lines).ToList();
        Assert.False(waiting.Single(l => l.Id == line.Id).Undone);
        Assert.True(waiting.Single(l => l.Id == line.Id).Undoing);
        Assert.Single(waiting);          // the taking back itself is not listed yet
        Assert.Equal("calendar.already_undone", (await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(line.Id))).Error!.Code);
        Assert.Contains("wird zurückgenommen", (await Page(w, "/changes")).Replace("being taken back", "wird zurückgenommen", StringComparison.Ordinal));

        if (refused) w.Google.FailNext(403, "forbidden");
        await w.Round();
        await w.Round();
        var after = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items.SelectMany(i => i.Lines).ToList();
        Assert.Equal(!refused, after.Single(l => l.Id == line.Id).Undone);
        Assert.False(after.Single(l => l.Id == line.Id).Undoing);
        Assert.Equal(refused ? 1 : 2, after.Count);
        string[] told = refused ? ["refused"] : [];
        Assert.Equal(told, await w.Notices());
        Assert.NotEmpty(Starts(w, refused ? "Walk (example)" : "Run (example)"));
    }

    // ---------- a series that is being taken back ----------

    [Fact]
    public async Task A_date_of_a_series_that_is_being_taken_back_is_not_changed()
    {
        await using var w = await StartAsync();
        var id = Add(w, Event("Course (example)"));
        await w.Read(Work);
        var entry = await w.Entry("Course (example)");
        Ok(await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(entry.Id, "all", Values(entry, recur: "FREQ=WEEKLY;COUNT=4") with { Reminders = [20] }, KeepRepeat: false)));
        await w.Round();
        var dates = await Dates(w, "Course (example)");
        Assert.Equal(4, dates.Count);
        var line = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items[0].Lines[0];
        w.Google.SetDown(true);
        Ok(await w.Anna.Run(w.Svc<UndoChange>(), new UndoChangeInput(line.Id)));
        // the second date goes when the step arrives: what was made of it now would go with it
        Assert.Equal("entry.pending", (await w.Anna.Run(w.Svc<MoveEntry>(), Change(dates[1], "Course extra (example)"))).Error!.Code);
        Assert.Equal("entry.pending", (await w.Anna.Run(w.Svc<DeleteEntry>(), dates[1].Id)).Error!.Code);
        w.Google.SetDown(false);
        await w.Round();
        await w.Round();
        Assert.Single(await Dates(w, "Course (example)"));
        // and Google holds the default reminders again, not its own ones beside them
        var there = w.Google.Raw(Anna, Work, id)!["reminders"];
        Assert.True(there is null || there["overrides"] is null);
        Assert.Empty(await w.Notices());
    }

    // ---------- the calendar's page saves at once ----------

    [Fact]
    public async Task The_two_switches_hold_with_a_page_that_saves_at_once()
    {
        await using var w = await StartAsync();
        var work = await w.Read(Work, "all", aiEdit: true);
        var page = "/settings/calendars/" + work;
        var html = await Page(w, page);
        // written again when the AI's sight or "read" changes, so no switch is left standing that no longer belongs there
        Assert.Contains("data-autosave=\"aiVisibility read\"", html);
        Assert.Contains("name=\"appEdit\"", html);
        Assert.Contains("name=\"aiEdit\"", html);
        async Task<(bool App, bool Ai)> Switches() => (await w.Db.Data.ScalarAsync<bool>("select app_edit from google_calendar where id = $1", Ct, work), await w.Db.Data.ScalarAsync<bool>("select ai_edit from google_calendar where id = $1", Ct, work));
        // "everything" taken back while the form still says the AI may change: it may not
        var (status, _) = await Send(w, page, ("read", "1"), ("shown", "1"), ("aiVisibility", "busy"), ("share", "off"), ("appEdit", "1"), ("aiEdit", "1"));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        Assert.Equal((true, false), await Switches());
        Assert.DoesNotContain("name=\"aiEdit\"", await Page(w, page));
        // "everything" again does not give the right back by itself
        (status, _) = await Send(w, page, ("read", "1"), ("shown", "1"), ("aiVisibility", "all"), ("share", "off"), ("appEdit", "1"));
        Assert.Equal((true, false), await Switches());
    }

    // ---------- the merge of two waiting changes ----------

    [Fact]
    public void A_merge_loses_no_field_and_no_choice_and_the_latest_actor_decides()
    {
        static GoogleWrite W(string kind, string by = "person", string? notify = null, params string[] fields) => new() { Kind = kind, By = by, Notify = notify, Fields = fields };
        var merged = GoogleWrite.Merge(W(GoogleWrite.Patch, "ai", null, "title"), W(GoogleWrite.Patch, "person", "all", "time"));
        Assert.Equal((GoogleWrite.Patch, "person", "all"), (merged.Kind, merged.By, merged.Notify));
        Assert.Equal("ai", GoogleWrite.Merge(W(GoogleWrite.Patch), W(GoogleWrite.Patch, "ai")).By);          // the latest actor decides
        Assert.Equal(["title", "time"], merged.Fields);
        // a delete and a restore are their own choice for the guests: an earlier "tell them" does not carry over
        Assert.Equal("none", GoogleWrite.Merge(W(GoogleWrite.Patch, notify: "all"), W(GoogleWrite.Delete, notify: "none")).Notify);
        Assert.Equal("none", GoogleWrite.Merge(W(GoogleWrite.Delete, notify: "all"), W(GoogleWrite.Restore, notify: "none")).Notify);
        Assert.Equal(GoogleWrite.Restore, GoogleWrite.Merge(W(GoogleWrite.Delete), W(GoogleWrite.Restore)).Kind);
        Assert.Equal("person", GoogleWrite.Merge(W(GoogleWrite.Delete, "ai"), W(GoogleWrite.Restore)).By);
        Assert.True(GoogleWrite.Cancels(W(GoogleWrite.Insert), W(GoogleWrite.Delete)));
        Assert.False(GoogleWrite.Cancels(W(GoogleWrite.Delete), W(GoogleWrite.Restore)));          // an earlier delete may be at Google
        Assert.False(GoogleWrite.Cancels(W(GoogleWrite.Patch), W(GoogleWrite.Delete)));
    }
}

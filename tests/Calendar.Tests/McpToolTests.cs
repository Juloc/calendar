using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Ai;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Fixed;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// The tools of the MCP door (TOOL-01 to TOOL-06) as the AI of one person calls them: person B never reads or changes person A's entries through any of them, the new reads (search_entries, find_free_time) answer as specified, a delete of the AI
/// can be put back, and what the AI may see of a calendar is no field of any tool. The door itself (approval, history) is the base's; here the services run as a person, and as a recorded call where the tool records (as the door runs them).
/// </summary>
public class McpToolTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static string Iso(DateTimeOffset t) => t.ToString("o");

    [Fact]
    public async Task Person_B_gets_not_found_for_A_entry_on_read_entry_move_entry_delete_entry_and_search_entries()
    {
        await using var w = await PlanWorld.StartAsync();
        var made = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Annas dentist (example)", Iso(PlanWorld.At(1, 10)), Iso(PlanWorld.At(1, 11)), Location: "Annas street (example)", Notes: "Annas note (example)")));

        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<ReadEntry>(), made.Id)).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<MoveEntry>(), new MoveEntryInput(made.Id, "Bens now (example)", Iso(PlanWorld.At(2, 10)), Iso(PlanWorld.At(2, 11))))).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<DeleteEntry>(), made.Id)).Error!.Kind);
        var (moved, _) = await w.Ben.RunRecorded(w.Svc<MoveEntry>(), new MoveEntryInput(made.Id, "Bens now (example)", Iso(PlanWorld.At(2, 10)), Iso(PlanWorld.At(2, 11))));          // as the tool door runs it
        Assert.Equal(ErrorKind.NotFound, moved.Error!.Kind);
        var (deleted, journal) = await w.Ben.RunRecorded(w.Svc<DeleteEntry>(), made.Id);
        Assert.Equal(ErrorKind.NotFound, deleted.Error!.Kind);
        Assert.Empty(journal.Archives);

        foreach (var words in new[] { "dentist", "Annas", "street", "note", "Annas dentist" })
        {
            var ben = Ok(await w.Ben.Run(w.Svc<SearchEntries>(), new EntrySearch(words)));
            Assert.Empty(ben.Items);
            Assert.Null(ben.NextCursor);
            Assert.Single(Ok(await w.Anna.Run(w.Svc<SearchEntries>(), new EntrySearch(words))).Items);          // the same search finds it for A
        }
        // nothing changed
        var after = Ok(await w.Anna.Run(w.Svc<ReadEntry>(), made.Id));
        Assert.Equal(("Annas dentist (example)", made.Start), (after.Title, after.Start));
        // the other new tool doors, same answer
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<DeleteOccurrence>(), new OccurrenceRef(made.Id, "2030-01-01"))).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<MoveOccurrence>(), new MoveOccurrenceInput(new OccurrenceRef(made.Id, "2030-01-01"), new AddEntryInput("x", Iso(PlanWorld.At(2, 10)), Iso(PlanWorld.At(2, 11)))))).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<ReadPlanRun>(), Guid.NewGuid())).Error!.Kind);
    }

    [Fact]
    public async Task Search_pages_newest_first_takes_wildcards_as_letters_and_finds_only_own_not_deleted_entries()
    {
        await using var w = await PlanWorld.StartAsync();
        var ids = new List<Guid>();
        for (var i = 1; i <= 5; i++) ids.Add(Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput($"Choir {i} (example)", Iso(PlanWorld.At(i, 18)), Iso(PlanWorld.At(i, 19))))).Id);
        Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Plumber 100% (example)", Iso(PlanWorld.At(7, 9)), Iso(PlanWorld.At(7, 10)))));
        Ok(await w.Ben.Run(w.Svc<AddEntry>(), new AddEntryInput("Choir of Ben (example)", Iso(PlanWorld.At(3, 18)), Iso(PlanWorld.At(3, 19)))));
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), ids[0])).Ok);

        var first = Ok(await w.Anna.Run(w.Svc<SearchEntries>(), new EntrySearch("choir", 2)));
        Assert.Equal([ids[4], ids[3]], first.Items.Select(e => e.Id));                                  // newest first
        Assert.NotNull(first.NextCursor);
        var second = Ok(await w.Anna.Run(w.Svc<SearchEntries>(), new EntrySearch("choir", 2, first.NextCursor)));
        Assert.Equal([ids[2], ids[1]], second.Items.Select(e => e.Id));
        Assert.Null(second.NextCursor);                                                                    // the deleted one is not found, so this was the last page

        Assert.Single(Ok(await w.Anna.Run(w.Svc<SearchEntries>(), new EntrySearch("100%"))).Items);
        Assert.All(Ok(await w.Anna.Run(w.Svc<SearchEntries>(), new EntrySearch("%"))).Items, e => Assert.Contains('%', e.Title!));          // a percent sign is a letter, not "everything"
        Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<SearchEntries>(), new EntrySearch("  "))).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<SearchEntries>(), new EntrySearch("a", 51))).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<SearchEntries>(), new EntrySearch("a", 5, "bad"))).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<SearchEntries>(), new EntrySearch("a b c d e f"))).Error!.Kind);
    }

    [Fact]
    public async Task Find_free_time_answers_inside_the_day_window_and_keeps_the_buffers_and_never_shows_a_title()
    {
        await using var w = await PlanWorld.StartAsync();
        var day = PlanWorld.TodayLocal().AddDays(2);
        var from = day.ToString("yyyy-MM-dd");
        Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Secret meeting (example)", Iso(PlanWorld.At(2, 12)), Iso(PlanWorld.At(2, 13)))));
        var view = Ok(await w.Anna.Run(w.Svc<FindFreeTime>(), new FreeTimeRange(from, from, 60)));
        Assert.NotEmpty(view.Slots);
        Assert.All(view.Slots, s => Assert.True(s.Minutes >= 60));
        Assert.DoesNotContain(view.Slots, s => DateTimeOffset.Parse(s.Start) < PlanWorld.At(2, 13) && DateTimeOffset.Parse(s.End) > PlanWorld.At(2, 12));          // the busy hour is not offered
        Assert.DoesNotContain("Secret", System.Text.Json.JsonSerializer.Serialize(view));
        Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<FindFreeTime>(), new FreeTimeRange(from, from, 3))).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<FindFreeTime>(), new FreeTimeRange(from, day.AddDays(20).ToString("yyyy-MM-dd")))).Error!.Kind);
        // Ben has no such date: his whole day is free
        var ben = Ok(await w.Ben.Run(w.Svc<FindFreeTime>(), new FreeTimeRange(from, from, 60)));
        Assert.Single(ben.Slots);
    }

    // ---------- the pure edges of the free time ----------

    private static readonly TimeZoneInfo Utc = TimeZoneInfo.Utc;
    private static DateTimeOffset T(int h, int m = 0) => new(2030, 1, 7, h, m, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Past = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static List<(DateTimeOffset Start, DateTimeOffset End)> Slots(IReadOnlyList<BusySpan> busy, int minutes = 30, int bufEv = 0, int bufEvAfter = 0, int bufApp = 0, int bufAppAfter = 0, int fromH = 8, int toH = 18, DateTimeOffset? now = null) =>
        AiFreeTime.Slots(new DateOnly(2030, 1, 7), new DateOnly(2030, 1, 7), Utc, new TimeOnly(fromH, 0), new TimeOnly(toH, 0), busy, bufEv, bufEvAfter, bufApp, bufAppAfter, minutes, now ?? Past);

    [Fact]
    public void Free_time_without_anything_busy_is_the_whole_day_window()
    {
        var slots = Slots([]);
        Assert.Equal([(T(8), T(18))], slots);
    }

    [Fact]
    public void Free_time_is_cut_at_the_window_and_a_block_outside_it_changes_nothing()
    {
        Assert.Equal([(T(8), T(18))], Slots([new BusySpan(T(5), T(7), "event"), new BusySpan(T(19), T(20), "event")]));          // outside, no buffer reaches in
        Assert.Equal([(T(9), T(18))], Slots([new BusySpan(T(6), T(9), "event")]));                                                  // a block that starts before the window is clipped
        Assert.Equal([(T(8), T(17))], Slots([new BusySpan(T(17), T(23), "event")]));
    }

    [Fact]
    public void Free_time_keeps_the_buffer_of_the_kind_before_and_after()
    {
        var busy = new[] { new BusySpan(T(12), T(13), "event") };
        Assert.Equal([(T(8), T(11, 45)), (T(13, 15), T(18))], Slots(busy, bufEv: 15, bufEvAfter: 15));
        var appointment = new[] { new BusySpan(T(12), T(13), "appointment") };
        Assert.Equal([(T(8), T(11, 30)), (T(13, 45), T(18))], Slots(appointment, bufEv: 15, bufEvAfter: 15, bufApp: 30, bufAppAfter: 45));          // an appointment has its own buffers
        Assert.Equal([(T(9), T(18))], Slots([new BusySpan(T(6), T(7), "event")], bufEv: 0, bufEvAfter: 120));                       // a buffer after a block before the window reaches into it
    }

    [Fact]
    public void Free_time_drops_gaps_shorter_than_asked_and_joins_overlapping_blocks()
    {
        var busy = new[] { new BusySpan(T(9), T(10), "event"), new BusySpan(T(9, 30), T(11), "event"), new BusySpan(T(11, 20), T(12), "event") };
        Assert.Equal([(T(8), T(9)), (T(12), T(18))], Slots(busy, minutes: 30));                  // the gap of 20 minutes is too short, the overlap counts once
        Assert.Equal([(T(8), T(9)), (T(11), T(11, 20)), (T(12), T(18))], Slots(busy, minutes: 20));
    }

    [Fact]
    public void Free_time_is_empty_when_nothing_is_free_or_the_window_is_empty_or_the_day_is_over()
    {
        Assert.Empty(Slots([new BusySpan(T(7), T(19), "event")]));                                  // all busy
        Assert.Empty(Slots([new BusySpan(T(8), T(17, 45), "event")], minutes: 30));                // 15 minutes left only
        Assert.Empty(Slots([], fromH: 10, toH: 10));                                                // an empty window
        Assert.Empty(Slots([], fromH: 12, toH: 9));                                                 // a window that ends before it starts
        Assert.Empty(Slots([], now: T(19)));                                                        // the day is over
        Assert.Equal([(T(14), T(18))], Slots([], now: T(14)));                                      // nothing before now
        Assert.Empty(AiFreeTime.Slots(new DateOnly(2030, 1, 8), new DateOnly(2030, 1, 7), Utc, new TimeOnly(8, 0), new TimeOnly(18, 0), [], 0, 0, 0, 0, 30, Past));
    }

    [Fact]
    public void Free_time_over_several_days_gives_each_day_its_own_window()
    {
        var slots = AiFreeTime.Slots(new DateOnly(2030, 1, 7), new DateOnly(2030, 1, 9), Utc, new TimeOnly(8, 0), new TimeOnly(18, 0), [new BusySpan(T(8), T(18), "event")], 0, 0, 0, 0, 30, Past);
        Assert.Equal(2, slots.Count);
        Assert.Equal(new DateTimeOffset(2030, 1, 8, 8, 0, 0, TimeSpan.Zero), slots[0].Start);
        Assert.Equal(new DateTimeOffset(2030, 1, 9, 18, 0, 0, TimeSpan.Zero), slots[1].End);
    }

    // ---------- the labels ----------

    [Fact]
    public async Task A_delete_of_one_date_by_the_ai_asks_and_the_person_can_put_it_back_once_and_B_never()
    {
        await using var w = await PlanWorld.StartAsync();
        Assert.Equal(Danger.Dangerous, w.Svc<DeleteOccurrence>().Info.Danger);
        Assert.Equal(typeof(RestoreOccurrence), w.Svc<DeleteOccurrence>().Info.Restore);
        var series = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Choir (example)", Iso(PlanWorld.At(-7, 18)), Iso(PlanWorld.At(-7, 19)), Recur: "FREQ=WEEKLY")));
        var date = (await w.Entries(w.Anna)).Mine.First(e => e.SeriesId == series.Id).OccurrenceDate!.Value;
        var (deleted, journal) = await w.Anna.RunRecorded(w.Svc<DeleteOccurrence>(), new OccurrenceRef(series.Id, date.ToString("yyyy-MM-dd")));
        Ok(deleted);
        var archived = Assert.Single(journal.Archives);
        Assert.DoesNotContain((await w.Entries(w.Anna)).Mine, e => e.SeriesId == series.Id && e.OccurrenceDate == date);

        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<RestoreOccurrence>(), archived)).Error!.Kind);
        Assert.True((await w.Anna.Run(w.Svc<RestoreOccurrence>(), archived)).Ok);
        Assert.Contains((await w.Entries(w.Anna)).Mine, e => e.SeriesId == series.Id && e.OccurrenceDate == date);
        Assert.Equal("exists", (await w.Anna.Run(w.Svc<RestoreOccurrence>(), archived)).Error!.Code!.Split('.')[^1]);          // once
    }

    [Fact]
    public async Task Plan_now_is_an_execute_tool_without_an_undo_mark_and_undo_run_takes_the_run_back_for_its_person_only()
    {
        await using var w = await PlanWorld.StartAsync();
        Assert.Equal(Op.Execute, w.Svc<PlanNow>().Info.Op);
        Assert.Null(w.Svc<PlanNow>().Info.Undo);                                                           // an Execute service gets no journal from the door: no change would be recorded, so an undo mark would promise what the history cannot offer
        await w.AddRoutine(w.Anna, PlanWorld.Walk());
        var run = await w.Run(w.Anna);
        Assert.NotNull(run.RunId);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoRun>(), run.RunId!.Value)).Error!.Kind);
        Assert.True((await w.Anna.Run(w.Svc<UndoRun>(), run.RunId!.Value)).Ok);
    }

    [Fact]
    public async Task The_calendar_tool_changes_only_whether_a_calendar_is_read_never_what_the_ai_may_see()
    {
        await using var w = await PlanWorld.StartAsync();
        var other = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, ai_visibility, shared_with_family, family_visibility) values ($1, $2, 'gid-x', 'Family (example)', 'reader', false, true, 'busy', true, 'busy')", Ct, other, w.Anna.Id);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<ChooseCalendar>(), new CalendarChooseInput(other, false))).Error!.Kind);
        Assert.Equal("calendar.own", (await w.Anna.Run(w.Svc<ChooseCalendar>(), new CalendarChooseInput(w.AnnaCal, false))).Error!.Code);
        var off = Ok(await w.Anna.Run(w.Svc<ChooseCalendar>(), new CalendarChooseInput(other, false)));
        Assert.False(off.Chosen);
        Assert.Equal("none", off.AiVisibility);                                                                                            // un-ticking only takes sight away
        var on = Ok(await w.Anna.Run(w.Svc<ChooseCalendar>(), new CalendarChooseInput(other, true)));
        Assert.True(on.Chosen);
        Assert.Equal("none", on.AiVisibility);                                                                                             // ticking never gives the AI sight back
        Assert.DoesNotContain(Ok(await w.Ben.Run(w.Svc<ReadCalendars>(), new None())), x => x.Id == other);
        Assert.DoesNotContain("gid-x", System.Text.Json.JsonSerializer.Serialize(Ok(await w.Anna.Run(w.Svc<ReadCalendars>(), new None()))));          // no Google id
    }

    [Fact]
    public async Task The_seventeen_person_actions_are_tools_with_their_danger_and_the_rights_stay_no_tools()
    {
        await using var w = await PlanWorld.StartAsync();
        var tools = w.App.Services.GetServices<IService>().Where(s => ToolMarks.IsTool(s.GetType())).ToDictionary(s => ToolMarks.Name(s.GetType()), s => s);          // the start check (ToolMarks.Verify) ran when the app started
        string[] dangerous = ["delete_fixed_birthday", "delete_fixed_source", "delete_occurrence", "delete_routine", "disconnect_google"];
        string[] routine = ["add_fixed_birthday", "update_fixed_birthday", "refresh_fixed_source", "move_occurrence", "undo_delete", "update_routine", "recreate_own_calendar", "refresh_google_calendars", "sync_google_now", "send_as_task", "update_plan_settings", "write_notice_seen"];
        Assert.Equal(17, dangerous.Length + routine.Length);
        Assert.All(dangerous, n => Assert.Equal(Danger.Dangerous, tools[n].Info.Danger));
        Assert.All(routine, n => Assert.Equal(Danger.Routine, tools[n].Info.Danger));
        Assert.All(new[] { "move_occurrence", "sync_google_now", "update_plan_settings" }, n => Assert.True(ToolMarks.Main(tools[n].GetType())));
        Assert.DoesNotContain(tools.Keys, n => n is "update_calendar" or "restore_entry" or "parse_words" or "add_fixed_source" or "update_fixed_source" or "add_area" or "update_area" or "delete_area");
        foreach (var t in new[] { typeof(UpdateCalendar), typeof(RestoreEntry), typeof(ParseWords), typeof(AddFixedSource) }) Assert.NotNull(t.GetCustomAttributes(typeof(NoToolAttribute), false).SingleOrDefault());
    }
}

using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Fixed;
using Calendar.Google;
using Calendar.Plans;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// The owner's decision of 23 Dec: the AI adds and changes without asking only in a calendar the person freed one by one ("Plan" too; the AI's own is free by its making), deleting always asks, guests are never touched and the AI cannot free
/// anything for itself. Every writing tool, two persons, "Plan", an own further calendar, Google's and a second account. Every name and text is made up.
/// </summary>
public class AiFreedTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Job = "anna-job@example.com";

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public T Svc<T>() where T : class, IService => App.Svc<T>();
        public Task<Guid> Plan(Person p) => Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and is_own and not is_ai and not is_extra", Ct, p.Id);
        public Task<long> Journal(Person p) => Db.Data.ScalarAsync<long>("select (select count(*) from entry_change where user_id = $1) + (select count(*) from plan_run where user_id = $1) + (select count(*) from routine where user_id = $1) + (select count(*) from birthday where user_id = $1)", Ct, p.Id);

        /// <summary>What the person's page does: "everything", and the switch when <paramref name="edit"/> says so.</summary>
        public async Task Free(Person p, Guid calendar, bool? edit = true) => Ok(await p.Run(Svc<UpdateCalendar>(), new CalendarChoiceInput(calendar, null, "all", null, null, null, edit)));
        public Task<Result<TOut>> Ai<TIn, TOut>(Person p, Service<TIn, TOut> service, TIn input) => p.RunVia(Via.Platform, service, input);
    }

    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        await app.Services.GetRequiredService<Base.Accounts.OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        foreach (var p in new[] { anna, ben }) Assert.Equal("ok", await p.ConnectAsync(freePlan: false));
        return new World(db, app, anna, ben);
    }

    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static DateTimeOffset At(int days, int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(days).AddHours(hour), TimeSpan.Zero);
    private static string Iso(DateTimeOffset t) => t.ToString("o");
    private static AddEntryInput New(string title, int hour, Guid? calendar = null, string? recur = null) => new(title, Iso(At(2, hour)), Iso(At(2, hour + 1)), Recur: recur, Calendar: calendar);
    private static MoveEntryInput Move(Guid id, string title, int hour) => new(id, title, Iso(At(2, hour)), Iso(At(2, hour + 1)));

    private static void Refused<T>(Result<T> r, Guid calendar, string name)
    {
        Assert.False(r.Ok);
        Assert.Equal("calendar.not_free", r.Error!.Code);
        Assert.Contains("/settings/calendars/" + calendar.ToString("D"), r.Error.Message);
        Assert.Contains(name, r.Error.Message);
    }

    [Fact]
    public async Task Every_writing_tool_is_refused_while_Plan_is_not_freed_and_the_person_goes_on()
    {
        await using var w = await StartAsync();
        var a = w.Anna;
        var plan = await w.Plan(a);
        await w.Free(a, plan, edit: null);          // the AI may see everything of "Plan"; that is not writing it
        var entry = Ok(await a.Run(w.Svc<AddEntry>(), New("Own (example)", 9)));
        var series = Ok(await a.Run(w.Svc<AddEntry>(), New("Daily (example)", 11, recur: "FREQ=DAILY")));
        var gone = Ok(await a.Run(w.Svc<AddEntry>(), New("Gone (example)", 13)));
        Ok(await a.Run(w.Svc<DeleteEntry>(), gone.Id));
        var routine = Ok(await a.Run(w.Svc<AddRoutine>(), PlanWorld.Walk()));
        var run = Ok(await a.Run(w.Svc<PlanNow>(), new None()));
        var birthday = Ok(await a.Run(w.Svc<AddFixedBirthday>(), new BirthdayInput("Paula (example)", 5, 5, 1990)));
        var day = At(3, 0).ToString("yyyy-MM-dd");
        var before = await w.Journal(a);

        Refused(await w.Ai(a, w.Svc<AddEntry>(), New("AI (example)", 15)), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<MoveEntry>(), Move(entry.Id, "AI (example)", 15)), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<MoveOccurrence>(), new MoveOccurrenceInput(new OccurrenceRef(series.Id, day), New("AI (example)", 15))), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<DeleteOccurrence>(), new OccurrenceRef(series.Id, day)), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<DeleteEntry>(), entry.Id), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<SetBlockState>(), new BlockStateInput(entry.Id, "done")), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<UndoAddEntry>(), entry.Id), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<UndoDelete>(), new UndoDeleteInput(gone.Id, null)), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<AddRoutine>(), PlanWorld.Walk("AI (example)")), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<UpdateRoutine>(), new UpdateRoutineInput(routine.Id, PlanWorld.Walk("AI (example)"))), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<UndoAddRoutine>(), routine.Id), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<DeleteRoutine>(), routine.Id), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<PlanNow>(), new None()), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<UndoRun>(), run.RunId!.Value), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<UpdatePlanSettings>(), new PlanSettingsInput("Europe/Berlin", "08:00", "22:00", null, null, null, null, null, 3)), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<AddFixedBirthday>(), new BirthdayInput("AI (example)", 6, 6, null)), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<UpdateFixedBirthday>(), new UpdateBirthdayInput(birthday.Id, "AI (example)", 6, 6, null)), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<DeleteFixedBirthday>(), birthday.Id), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<DeleteFixedSource>(), Guid.NewGuid()), plan, "\"Plan\"");
        Refused(await w.Ai(a, w.Svc<RecreateOwnCalendar>(), new None()), plan, "\"Plan\"");
        Assert.Equal("calendar.only_ai_calendar", (await w.Ai(a, w.Svc<UndoChange>(), new UndoChangeInput(await w.Db.Data.ScalarAsync<long>("select max(id) from entry_change where user_id = $1", Ct, a.Id)))).Error!.Code);
        Assert.Equal(before, await w.Journal(a));          // nothing was written
    }

    [Fact]
    public async Task Freeing_Plan_frees_it_for_its_person_only()
    {
        await using var w = await StartAsync();
        var plan = await w.Plan(w.Anna);
        await w.Free(w.Anna, plan);
        var made = Ok(await w.Ai(w.Anna, w.Svc<AddEntry>(), New("AI (example)", 9)));
        Ok(await w.Ai(w.Anna, w.Svc<MoveEntry>(), Move(made.Id, "AI moved (example)", 10)));
        var routine = Ok(await w.Ai(w.Anna, w.Svc<AddRoutine>(), PlanWorld.Walk()));
        Ok(await w.Ai(w.Anna, w.Svc<UpdateRoutine>(), new UpdateRoutineInput(routine.Id, PlanWorld.Walk("Longer (example)", 45))));
        Ok(await w.Ai(w.Anna, w.Svc<PlanNow>(), new None()));
        Ok(await w.Ai(w.Anna, w.Svc<UpdatePlanSettings>(), new PlanSettingsInput("Europe/Berlin", "08:00", "22:00", null, null, null, null, null, 3)));
        Ok(await w.Ai(w.Anna, w.Svc<AddFixedBirthday>(), new BirthdayInput("Paula (example)", 6, 6, null)));
        Ok(await w.Ai(w.Anna, w.Svc<DeleteEntry>(), made.Id));          // the door asks first: it is dangerous

        var bens = Ok(await w.Ben.Run(w.Svc<AddEntry>(), New("Bens (example)", 9)));
        var benPlan = await w.Plan(w.Ben);
        Refused(await w.Ai(w.Ben, w.Svc<AddEntry>(), New("AI (example)", 15)), benPlan, "\"Plan\"");
        Assert.Equal(ErrorKind.NotFound, (await w.Ai(w.Anna, w.Svc<MoveEntry>(), Move(bens.Id, "Taken (example)", 15))).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ai(w.Anna, w.Svc<AddEntry>(), New("Into his (example)", 15, benPlan))).Error!.Kind);
    }

    [Fact]
    public async Task Further_calendars_Google_ones_and_a_second_account_are_freed_one_by_one()
    {
        await using var w = await StartAsync();
        var a = w.Anna;
        var plan = await w.Plan(a);
        await w.Free(a, plan);
        var extra = Ok(await a.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Sport (example)"))).Id;
        w.App.Google.AddAccount(Job, "AnnaJob");
        Assert.Equal("ok", await a.ConnectAsync(Job, freePlan: false));
        var account = (await a.AccountAsync(Job)).Id;
        await Task.Delay(TimeSpan.FromSeconds(2.1), Ct);          // making a calendar is throttled
        var second = Ok(await a.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Job (example)", AccountId: account))).Id;
        var theirs = await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and account_id = $2 and google_id = $3", Ct, a.Id, account, Job);
        Ok(await a.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(theirs, true, null, null, null)));

        foreach (var (calendar, name) in new[] { (extra, "Sport (example)"), (theirs, Job), (second, "Job (example)") })
        {
            await w.Free(a, calendar, edit: null);
            Refused(await w.Ai(a, w.Svc<AddEntry>(), New("AI (example)", 9, calendar)), calendar, name);
            var mine = Ok(await a.Run(w.Svc<AddEntry>(), New("Mine (example)", 12, calendar)));
            Refused(await w.Ai(a, w.Svc<MoveEntry>(), Move(mine.Id, "AI (example)", 13)), calendar, name);
            Refused(await w.Ai(a, w.Svc<DeleteEntry>(), mine.Id), calendar, name);

            await w.Free(a, calendar);
            var made = Ok(await w.Ai(a, w.Svc<AddEntry>(), New("AI (example)", 15, calendar)));
            Ok(await w.Ai(a, w.Svc<MoveEntry>(), Move(mine.Id, "AI moved (example)", 13)));
            Ok(await w.Ai(a, w.Svc<UndoAddEntry>(), made.Id));
        }
        // a name the AI may not see is not said
        await Task.Delay(TimeSpan.FromSeconds(2.1), Ct);
        var hidden = Ok(await a.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Secret (example)"))).Id;
        var error = (await w.Ai(a, w.Svc<AddEntry>(), New("AI (example)", 9, hidden))).Error!;
        Assert.Equal("calendar.not_free", error.Code);
        Assert.DoesNotContain("Secret", error.Message);
    }

    [Fact]
    public async Task The_AI_cannot_free_a_calendar_for_itself()
    {
        await using var w = await StartAsync();
        var plan = await w.Plan(w.Anna);
        foreach (var via in new[] { Via.Platform, Via.Hub, Via.Token, Via.Rule })
        {
            Assert.Equal("calendar.ai_choice", (await w.Anna.RunVia(via, w.Svc<UpdateCalendar>(), new CalendarChoiceInput(plan, null, "all", null, null))).Error!.Code);
            Assert.Equal("calendar.ai_choice", (await w.Anna.RunVia(via, w.Svc<UpdateCalendar>(), new CalendarChoiceInput(plan, null, null, null, null, null, true))).Error!.Code);
        }
        var read = await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and not is_own order by google_id limit 1", Ct, w.Anna.Id);
        Ok(await w.Ai(w.Anna, w.Svc<ChooseCalendar>(), new CalendarChooseInput(read, true)));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from google_calendar where user_id = $1 and (ai_edit or (not is_ai and ai_visibility <> 'none'))", Ct, w.Anna.Id));
        Assert.False(ToolMarks.IsTool(typeof(UpdateCalendar)));
    }

    [Fact]
    public async Task The_AI_takes_back_without_asking_only_what_it_made_itself_and_nobody_changed()
    {
        await using var w = await StartAsync();
        var a = w.Anna;
        await w.Free(a, await w.Plan(a));
        var theirs = Ok(await a.Run(w.Svc<AddEntry>(), New("By Anna (example)", 9)));
        Assert.Equal("calendar.not_your_change", (await w.Ai(a, w.Svc<UndoAddEntry>(), theirs.Id)).Error!.Code);
        var made = Ok(await w.Ai(a, w.Svc<AddEntry>(), New("By the AI (example)", 11)));
        Ok(await a.Run(w.Svc<MoveEntry>(), Move(made.Id, "Changed by Anna (example)", 12)));
        Assert.Equal("calendar.changed_since", (await w.Ai(a, w.Svc<UndoAddEntry>(), made.Id)).Error!.Code);
        var fresh = Ok(await w.Ai(a, w.Svc<AddEntry>(), New("Fresh (example)", 14)));
        Ok(await w.Ai(a, w.Svc<UndoAddEntry>(), fresh.Id));

        var routine = Ok(await a.Run(w.Svc<AddRoutine>(), PlanWorld.Walk()));
        Assert.Equal("routine.not_your_change", (await w.Ai(a, w.Svc<UndoAddRoutine>(), routine.Id)).Error!.Code);
        var mine = Ok(await w.Ai(a, w.Svc<AddRoutine>(), PlanWorld.Walk("AI walk (example)")));
        Ok(await a.Run(w.Svc<UpdateRoutine>(), new UpdateRoutineInput(mine.Id, PlanWorld.Walk("Anna renamed (example)"))));
        Assert.Equal("routine.not_your_change", (await w.Ai(a, w.Svc<UndoAddRoutine>(), mine.Id)).Error!.Code);
        var newest = Ok(await w.Ai(a, w.Svc<AddRoutine>(), PlanWorld.Walk("Again (example)")));
        Ok(await w.Ai(a, w.Svc<UndoAddRoutine>(), newest.Id));

        var run = Ok(await a.Run(w.Svc<PlanNow>(), new None()));
        Assert.Equal("plan.not_your_run", (await w.Ai(a, w.Svc<UndoRun>(), run.RunId!.Value)).Error!.Code);
    }

    [Fact]
    public async Task The_AI_never_touches_an_entry_with_guests_even_in_a_freed_calendar()
    {
        await using var w = await StartAsync();
        var a = w.Anna;
        await w.Free(a, await w.Plan(a));
        var made = Ok(await w.Ai(a, w.Svc<AddEntry>(), New("With guests (example)", 9)));
        await w.Db.Data.ExecAsync("update entry set g_guests = 2 where id = $1", Ct, made.Id);
        Assert.Equal("entry.has_guests", (await w.Ai(a, w.Svc<MoveEntry>(), Move(made.Id, "AI (example)", 10))).Error!.Code);
        Assert.Equal("entry.has_guests", (await w.Ai(a, w.Svc<DeleteEntry>(), made.Id)).Error!.Code);
        Assert.Equal("entry.has_guests", (await w.Ai(a, w.Svc<UndoAddEntry>(), made.Id)).Error!.Code);
        Assert.Equal("entry.has_guests", (await w.Ai(a, w.Svc<SetBlockState>(), new BlockStateInput(made.Id, "done"))).Error!.Code);
        // no tool has a field that invites anybody or says who is told
        foreach (var t in Tools())
            foreach (var name in ToolMarks.Types(t).In.GetProperties().Where(p => p.GetCustomAttributes(typeof(System.Text.Json.Serialization.JsonIgnoreAttribute), false).Length == 0).Select(p => p.Name))
                Assert.DoesNotContain(name, new[] { "Guests", "Attendees", "Invite", "Notify" });
    }

    [Fact]
    public async Task A_date_moved_out_of_a_series_is_not_made_by_the_AI_and_its_undo_deletes_nothing()
    {
        await using var w = await StartAsync();
        var a = w.Anna;
        await w.Free(a, await w.Plan(a));
        var series = Ok(await a.Run(w.Svc<AddEntry>(), New("Daily (example)", 11, recur: "FREQ=DAILY")));
        var day = At(3, 0).ToString("yyyy-MM-dd");
        var one = Ok(await w.Ai(a, w.Svc<MoveOccurrence>(), new MoveOccurrenceInput(new OccurrenceRef(series.Id, day), New("Moved by the AI (example)", 15))));
        Assert.Equal("calendar.not_your_change", (await w.Ai(a, w.Svc<UndoAddEntry>(), one.Id)).Error!.Code);
        var create = await w.Db.Data.ScalarAsync<long>("select id from entry_change where entry_id = $1 and action = 'create'", Ct, one.Id);
        Assert.Equal("calendar.not_your_change", (await w.Ai(a, w.Svc<UndoChange>(), new UndoChangeInput(create))).Error!.Code);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where id = $1 and deleted_at is not null", Ct, one.Id));
    }

    [Fact]
    public async Task An_entry_the_person_moved_to_another_calendar_counts_as_changed()
    {
        await using var w = await StartAsync();
        var a = w.Anna;
        await w.Free(a, await w.Plan(a));
        var extra = Ok(await a.Run(w.Svc<MakeCalendar>(), new NewCalendarInput("Sport (example)"))).Id;
        await w.Free(a, extra);
        var made = Ok(await w.Ai(a, w.Svc<AddEntry>(), New("By the AI (example)", 9)));
        Ok(await a.Run(w.Svc<MoveEntry>(), Move(made.Id, "By the AI (example)", 9) with { CalendarId = extra }));
        Assert.Equal("calendar.changed_since", (await w.Ai(a, w.Svc<UndoAddEntry>(), made.Id)).Error!.Code);
    }

    [Fact]
    public async Task The_AI_takes_back_a_series_of_Googles_calendar_only_while_it_never_left()
    {
        await using var w = await StartAsync();
        var a = w.Anna;
        await w.Free(a, await w.Plan(a));
        var theirs = await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and not is_own and owned limit 1", Ct, a.Id);
        Ok(await a.Run(w.Svc<UpdateCalendar>(), new CalendarChoiceInput(theirs, true, "all", null, null, null, true)));
        var fresh = Ok(await w.Ai(a, w.Svc<AddEntry>(), New("Fresh course (example)", 9, theirs, "FREQ=WEEKLY;COUNT=3")));
        Ok(await w.Ai(a, w.Svc<UndoAddEntry>(), fresh.Id));
        var sent = Ok(await w.Ai(a, w.Svc<AddEntry>(), New("Sent course (example)", 12, theirs, "FREQ=WEEKLY;COUNT=3")));
        await w.App.Worker.SyncPersonAsync(a.Id, Ct, wait: true);
        Assert.Equal("calendar.changed_since", (await w.Ai(a, w.Svc<UndoAddEntry>(), sent.Id)).Error!.Code);
    }

    [Fact]
    public async Task A_change_of_the_AI_keeps_what_it_leaves_out_and_does_not_end_or_shorten_a_repeat()
    {
        await using var w = await StartAsync();
        var a = w.Anna;
        await w.Free(a, await w.Plan(a));
        var made = Ok(await a.Run(w.Svc<AddEntry>(), New("Course (example)", 9) with { Location = "Room (example)", Notes = "Note (example)", Recur = "FREQ=WEEKLY;COUNT=5", RemindMinutes = 30 }));
        var moved = Ok(await w.Ai(a, w.Svc<MoveEntry>(), Move(made.Id, "Course later (example)", 10)));
        Assert.Equal(("Room (example)", "Note (example)", "FREQ=WEEKLY;COUNT=5"), (moved.Location, moved.Notes, moved.Recur));
        Assert.Equal([30], moved.Reminders!);
        foreach (var rule in new[] { "", "FREQ=WEEKLY;COUNT=2", "FREQ=MONTHLY;COUNT=5" })
            Assert.Equal("calendar.series_shorten", (await w.Ai(a, w.Svc<MoveEntry>(), Move(made.Id, "Course (example)", 10) with { Recur = rule })).Error!.Code);
        Assert.Equal("calendar.series_shorten", (await w.Ai(a, w.Svc<MoveEntry>(), new MoveEntryInput(made.Id, "Course (example)", Iso(At(16, 10)), Iso(At(16, 11))))).Error!.Code);
        Ok(await w.Ai(a, w.Svc<MoveEntry>(), Move(made.Id, "Course (example)", 10) with { Recur = "FREQ=WEEKLY;COUNT=8" }));
        Ok(await a.Run(w.Svc<MoveEntry>(), Move(made.Id, "Course (example)", 10)));          // the person's page sends every value and may end it
    }

    [Fact]
    public async Task The_persons_waiting_entry_is_sent_when_the_right_is_taken_back_under_the_AIs_change()
    {
        await using var w = await StartAsync();
        var a = w.Anna;
        var plan = await w.Plan(a);
        await w.Free(a, plan);
        var mine = Ok(await a.Run(w.Svc<AddEntry>(), New("By Anna (example)", 9)));
        Ok(await w.Ai(a, w.Svc<MoveEntry>(), Move(mine.Id, "By the AI (example)", 14)));
        await w.Free(a, plan, edit: false);
        for (var i = 0; i < 2; i++)
        {
            await w.Db.Data.ExecAsync("update outbox set next_try_at = now()", Ct);
            await w.App.Worker.SyncPersonAsync(a.Id, Ct, wait: true);
        }
        var there = await w.Db.Data.ScalarAsync<string>("select google_id from google_calendar where id = $1", Ct, plan);
        Assert.Equal(["By Anna (example)"], w.App.Google.EventsOf(a.Email, there!).Select(e => e.Title));
        Assert.Equal("By Anna (example)", await w.Db.Data.ScalarAsync<string>("select title from entry where id = $1", Ct, mine.Id));
    }

    [Fact]
    public async Task Plan_settings_that_are_left_out_stay()
    {
        await using var w = await StartAsync();
        await w.Free(w.Anna, await w.Plan(w.Anna));
        var before = Ok(await w.Anna.Run(w.Svc<ReadPlanSettings>(), new None()));
        var after = Ok(await w.Ai(w.Anna, w.Svc<UpdatePlanSettings>(), new PlanSettingsInput(HorizonDays: 3)));
        Assert.Equal(before with { HorizonDays = 3 }, after);
    }

    private static List<Type> Tools() => [.. typeof(AddEntry).Assembly.GetTypes().Where(ToolMarks.IsTool)];

    [Fact]
    public async Task Every_tool_says_whether_it_asks_and_whether_its_answer_holds_foreign_text()
    {
        await using var w = await StartAsync();
        var all = w.App.Services.GetServices<IService>().Where(s => s.GetType().Assembly == typeof(AddEntry).Assembly && ToolMarks.IsTool(s.GetType())).ToList();
        Assert.Equal(Tools().Count, all.Count);
        Assert.Empty(ToolMarks.UnsaidOut(w.App.Services.GetServices<IService>()));
        var writes = all.Where(s => !s.Info.IsRead).ToList();
        Assert.All(writes, s => Assert.False(s.Info.GoesOut ?? true, ToolMarks.Name(s.GetType())));
        // deleting always asks, and so do the two that could drop what the person did
        Assert.Equal(["choose_calendar", "delete_entry", "delete_fixed_birthday", "delete_fixed_source", "delete_occurrence", "delete_plan_entry", "delete_routine", "disconnect_google", "undo_delete"],
            writes.Where(s => s.Info.AlwaysAsks).Select(s => ToolMarks.Name(s.GetType())).Order(StringComparer.Ordinal));
        Assert.All(all.Where(s => ToolMarks.Name(s.GetType()).StartsWith("delete_", StringComparison.Ordinal)), s => Assert.Equal(Danger.Dangerous, s.Info.Danger));
        Assert.Equal(["add_entry", "add_fixed_birthday", "add_plan_entry", "add_routine", "choose_calendar", "move_entry", "move_occurrence", "move_plan_entry", "read_calendars", "read_changes", "read_entries", "read_entry", "read_fixed_birthdays",
            "read_fixed_sources", "read_hints", "read_notices", "read_overview", "read_plan_run", "read_plan_runs", "read_plan_state", "read_routines", "refresh_fixed_source", "search_entries", "set_block_state", "undo_move_plan_entry",
            "update_fixed_birthday", "update_routine"], all.Where(s => s.Info.ForeignText).Select(s => ToolMarks.Name(s.GetType())).Order(StringComparer.Ordinal));
    }
}

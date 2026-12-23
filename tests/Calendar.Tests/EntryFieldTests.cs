using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Reminders;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>Place, note, colour, repeat and reminder of an entry against a real PostgreSQL: the bounds, the occurrences, one occurrence changed or deleted, the reminder worker, and that another person can never reach any of it (DATA-03).</summary>
public class EntryFieldTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public T Svc<T>() where T : class, IService => App.Svc<T>();
        public Task<Result<EntryDto>> Add(Person p, EntryInput i) => p.Run(Svc<AddEntry>(), AddEntryInput.From(i));
        public async Task<List<EntryDto>> List(Person p, DateTimeOffset from, DateTimeOffset to) => [.. (await p.Run(Svc<ReadEntries>(), new EntryRange(from.ToString("o"), to.ToString("o")))).Value.Mine];
    }

    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        foreach (var p in new[] { anna, ben })
            await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family, ai_visibility) values ($1, $2, $3, 'Plan (example)', 'owner', true, true, false, 'all')", Ct, Guid.CreateVersion7(), p.Id, "own-" + p.Id.ToString("N"));
        return new World(db, app, anna, ben);
    }

    private static DateTimeOffset Day(int offset, int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(offset).AddHours(hour), TimeSpan.Zero);
    private static AddEntryInput Input(string title, DateTimeOffset start, int minutes = 60, string? location = null, string? notes = null, string? color = null, string? recur = null, int? remind = null) =>
        new(title, start.ToString("o"), start.AddMinutes(minutes).ToString("o"), null, null, null, location, notes, color, recur, remind);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    private static EntryDto Ok(Result<EntryDto> r) { Assert.True(r.Ok, r.Error?.Code); return r.Value; }

    [Fact]
    public async Task The_new_fields_are_kept_and_read_back()
    {
        await using var w = await StartAsync();
        var made = Ok(await w.Add(w.Anna, Input("Dentist (example)", Day(1, 10), location: "Dental practice (example)", notes: "bring the card", color: "tomato", remind: 30)));
        Assert.Equal(("Dental practice (example)", "bring the card", "tomato", 30, null), (made.Location, made.Notes, made.Color, made.Reminders![0], made.Recur));
        var read = Ok(await w.Anna.Run(w.Svc<ReadEntry>(), made.Id));
        Assert.Equal(("Dental practice (example)", "tomato", 30), (read.Location, read.Color, read.Reminders![0]));
        var moved = Ok(await w.Anna.Run(w.Svc<MoveEntry>(), new MoveEntryInput(made.Id, "Dentist (example)", Day(1, 10).ToString("o"), Day(1, 11).ToString("o"), Location: "", Color: "", RemindMinutes: null)));
        Assert.Equal((null, null, 0), (moved.Location, moved.Color, moved.Reminders!.Length));          // taken away
    }

    [Theory]
    [InlineData("location", 201)]
    [InlineData("notes", 2001)]
    public async Task Text_fields_have_their_limits(string field, int length)
    {
        await using var w = await StartAsync();
        var text = new string('x', length);
        var r = await w.Add(w.Anna, Input("Limit (example)", Day(1, 10), location: field == "location" ? text : null, notes: field == "notes" ? text : null));
        Assert.False(r.Ok);
        Assert.Equal(Validator.TooLong, r.Error!.Fields![field]);
        Assert.True((await w.Add(w.Anna, Input("Limit (example)", Day(1, 10), location: field == "location" ? text[..^1] : null, notes: field == "notes" ? text[..^1] : null))).Ok);
    }

    [Theory]
    [InlineData("color", "pink", null, null)]
    [InlineData("recur", null, "FREQ=HOURLY", null)]
    [InlineData("recur", null, "FREQ=DAILY;COUNT=5;UNTIL=20301231", null)]
    [InlineData("remind", null, null, 10081)]
    [InlineData("remind", null, null, -1)]
    public async Task Colour_repeat_and_reminder_are_checked(string field, string? color, string? recur, int? remind)
    {
        await using var w = await StartAsync();
        var r = await w.Add(w.Anna, Input("Check (example)", Day(1, 10), color: color, recur: recur, remind: remind));
        Assert.False(r.Ok);
        Assert.True(r.Error!.Fields!.ContainsKey(field));
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1", Ct, w.Anna.Id));
        Assert.True((await w.Add(w.Anna, Input("Edge (example)", Day(1, 10), remind: 10080))).Ok);
        Assert.True((await w.Add(w.Anna, Input("Edge (example)", Day(1, 10), remind: 0))).Ok);
    }

    [Fact]
    public async Task The_database_refuses_what_the_rules_would_let_through_by_mistake()
    {
        await using var w = await StartAsync();
        var e = Ok(await w.Add(w.Anna, Input("Row (example)", Day(1, 10))));
        await Assert.ThrowsAnyAsync<Exception>(() => w.Db.Data.ExecAsync("update entry set color = 'pink' where id = $1", Ct, e.Id));
        await Assert.ThrowsAnyAsync<Exception>(() => w.Db.Data.ExecAsync("update entry set reminders = '{20000}' where id = $1", Ct, e.Id));
        await Assert.ThrowsAnyAsync<Exception>(() => w.Db.Data.ExecAsync("update entry set location = repeat('x', 201) where id = $1", Ct, e.Id));
    }

    [Fact]
    public async Task A_repeating_entry_is_read_as_its_occurrences_with_series_id_and_date()
    {
        await using var w = await StartAsync();
        var made = Ok(await w.Add(w.Anna, Input("Choir (example)", Day(-14, 18), recur: "FREQ=WEEKLY")));
        var list = (await w.List(w.Anna, Day(0, 0), Day(14, 0))).Where(e => e.Title == "Choir (example)").ToList();
        Assert.Equal(2, list.Count);
        Assert.All(list, e => { Assert.Equal(made.Id, e.SeriesId); Assert.Equal(made.Id, e.Id); Assert.NotNull(e.OccurrenceDate); Assert.Equal(TimeSpan.FromHours(1), e.End - e.Start); });
        Assert.Equal(list[0].OccurrenceDate!.Value.AddDays(7), list[1].OccurrenceDate);
        Assert.Contains((await w.List(w.Anna, Day(-14, 0), Day(-13, 0))), e => e.SeriesId == made.Id);          // the first one, in the past
    }

    [Fact]
    public async Task A_shared_repeat_reaches_the_family_as_occurrences_without_its_rule()
    {
        await using var w = await StartAsync();
        await w.Db.Data.ExecAsync("update google_calendar set shared_with_family = true, family_visibility = 'all' where user_id = $1", Ct, w.Anna.Id);
        var made = Ok(await w.Add(w.Anna, Input("Choir (example)", Day(-14, 18), recur: "FREQ=WEEKLY")));
        var seen = (await w.Ben.Run(w.Svc<ReadEntries>(), new EntryRange(Day(0, 0).ToString("o"), Day(14, 0).ToString("o"), "family"))).Value.Family.Where(e => e.Id == made.Id).ToList();
        Assert.Equal(2, seen.Count);
        Assert.All(seen, e => { Assert.Null(e.Recur); Assert.Null(e.Exdates); Assert.False(e.Mine); });
    }

    [Fact]
    public async Task One_occurrence_changed_becomes_a_single_entry_and_its_date_leaves_the_series()
    {
        await using var w = await StartAsync();
        var series = Ok(await w.Add(w.Anna, Input("Choir (example)", Day(-7, 18), recur: "FREQ=WEEKLY", location: "Hall (example)", remind: 10)));
        var date = (await w.List(w.Anna, Day(0, 0), Day(8, 0))).First(e => e.SeriesId == series.Id).OccurrenceDate!.Value;
        var one = Ok(await w.Anna.Run(w.Svc<MoveOccurrence>(), new MoveOccurrenceInput(new OccurrenceRef(series.Id, Iso(date)), Input("Choir, moved (example)", Day(0, 20).AddDays((date.DayNumber - DateOnly.FromDateTime(DateTime.UtcNow).DayNumber)), location: "Church (example)"))));
        Assert.NotEqual(series.Id, one.Id);
        Assert.Null(one.Recur);
        var list = await w.List(w.Anna, Day(0, 0), Day(8, 0));
        Assert.DoesNotContain(list, e => e.SeriesId == series.Id && e.OccurrenceDate == date);
        Assert.Contains(list, e => e.Id == one.Id);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select cardinality(exdates)::bigint from entry where id = $1", Ct, series.Id));
        Assert.Equal(2, await w.Db.Data.ScalarAsync<long>("select count(*) from outbox where user_id = $1", Ct, w.Anna.Id));          // the series (EXDATE) and the new entry are queued for Google
        // a date that is no occurrence, and a repeat on the one entry, are refused
        Assert.False((await w.Anna.Run(w.Svc<MoveOccurrence>(), new MoveOccurrenceInput(new OccurrenceRef(series.Id, Iso(date.AddDays(1))), Input("x", Day(1, 9))))).Ok);
        Assert.False((await w.Anna.Run(w.Svc<MoveOccurrence>(), new MoveOccurrenceInput(new OccurrenceRef(series.Id, Iso(date.AddDays(7))), Input("x", Day(1, 9), recur: "FREQ=DAILY")))).Ok);
    }

    [Fact]
    public async Task One_occurrence_deleted_leaves_the_others_and_all_deleted_removes_the_series()
    {
        await using var w = await StartAsync();
        var series = Ok(await w.Add(w.Anna, Input("Choir (example)", Day(-7, 18), recur: "FREQ=WEEKLY")));
        var date = (await w.List(w.Anna, Day(0, 0), Day(8, 0))).First(e => e.SeriesId == series.Id).OccurrenceDate!.Value;
        Assert.True((await w.Anna.Run(w.Svc<DeleteOccurrence>(), new OccurrenceRef(series.Id, Iso(date)))).Ok);
        var list = await w.List(w.Anna, Day(0, 0), Day(15, 0));
        Assert.DoesNotContain(list, e => e.OccurrenceDate == date);
        Assert.Contains(list, e => e.OccurrenceDate == date.AddDays(7));
        Assert.False((await w.Anna.Run(w.Svc<DeleteOccurrence>(), new OccurrenceRef(series.Id, Iso(date)))).Ok);          // already gone
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), series.Id)).Ok);
        Assert.DoesNotContain(await w.List(w.Anna, Day(0, 0), Day(15, 0)), e => e.SeriesId == series.Id);
    }

    [Fact]
    public async Task Another_person_can_never_read_edit_or_delete_a_series_or_its_occurrences()
    {
        await using var w = await StartAsync();
        var series = Ok(await w.Add(w.Anna, Input("Annas choir (example)", Day(-7, 18), recur: "FREQ=WEEKLY", location: "Annas hall (example)", notes: "private (example)", remind: 10)));
        var date = Iso(DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-7)));
        Assert.DoesNotContain(await w.List(w.Ben, Day(-1, 0), Day(30, 0)), e => e.Title is not null && e.Title.Contains("Annas"));
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<ReadEntry>(), series.Id)).Error!.Kind);
        Assert.False((await w.Ben.Run(w.Svc<MoveOccurrence>(), new MoveOccurrenceInput(new OccurrenceRef(series.Id, date), Input("mine now", Day(1, 9))))).Ok);
        Assert.False((await w.Ben.Run(w.Svc<DeleteOccurrence>(), new OccurrenceRef(series.Id, date))).Ok);
        Assert.False((await w.Ben.Run(w.Svc<MoveEntry>(), new MoveEntryInput(series.Id, "mine now", Day(1, 9).ToString("o"), Day(1, 10).ToString("o"), Recur: "FREQ=DAILY"))).Ok);
        Assert.False((await w.Ben.Run(w.Svc<DeleteEntry>(), series.Id)).Ok);
        var row = (await w.Db.Data.QueryAsync("select title, recur, cardinality(exdates), deleted_at is null from entry where id = $1", r => (r.GetString(0), r.GetString(1), r.GetInt32(2), r.GetBoolean(3)), Ct, series.Id)).Single();
        Assert.Equal(("Annas choir (example)", "FREQ=WEEKLY", 0, true), row);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1", Ct, w.Ben.Id));
    }

    [Fact]
    public async Task A_reminder_is_sent_once_to_the_owner_only_and_never_late()
    {
        await using var w = await StartAsync();
        var now = DateTimeOffset.UtcNow;
        Ok(await w.Add(w.Anna, Input("Due soon (example)", now.AddMinutes(9), location: "Practice (example)", remind: 10)));                    // was due a minute ago
        Ok(await w.Add(w.Anna, Input("Too old (example)", now.AddMinutes(-60), remind: 10)));                                                     // was due an hour ago: a restart does not send it late
        Ok(await w.Add(w.Anna, Input("Later (example)", now.AddHours(5), remind: 10)));
        Ok(await w.Add(w.Anna, Input("No reminder (example)", now.AddMinutes(9))));
        Ok(await w.Add(w.Ben, Input("Bens (example)", now.AddMinutes(9), remind: 10)));
        var worker = w.App.Services.GetRequiredService<ReminderWorker>();
        Assert.Equal(2, await worker.RunOnceAsync(Ct));
        Assert.Equal(0, await worker.RunOnceAsync(Ct));          // once per occurrence
        var annas = await w.Db.Data.QueryAsync("select title, body, link from notifications where user_id = $1 and kind = 'reminder'", r => (r.GetString(0), r.GetString(1), r.GetString(2)), Ct, w.Anna.Id);
        var only = Assert.Single(annas);
        Assert.Equal("Due soon (example)", only.Item1);
        Assert.Contains("Practice (example)", only.Item2);
        Assert.StartsWith("/?date=", only.Item3);
        var bens = await w.Db.Data.QueryAsync("select title from notifications where user_id = $1 and kind = 'reminder'", r => r.GetString(0), Ct, w.Ben.Id);
        Assert.Equal(["Bens (example)"], bens);          // each gets only their own
    }

    [Fact]
    public async Task A_deleted_entry_and_a_taken_out_occurrence_send_no_reminder()
    {
        await using var w = await StartAsync();
        var now = DateTimeOffset.UtcNow;
        var gone = Ok(await w.Add(w.Anna, Input("Gone (example)", now.AddMinutes(9), remind: 10)));
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), gone.Id)).Ok);
        var worker = w.App.Services.GetRequiredService<ReminderWorker>();
        Assert.Equal(0, await worker.RunOnceAsync(Ct));
    }

    [Fact]
    public async Task Undo_of_delete_this_one_puts_the_date_back_only_for_the_owner()
    {
        await using var w = await StartAsync();
        var series = Ok(await w.Add(w.Anna, Input("Choir (example)", Day(-7, 18), recur: "FREQ=WEEKLY")));
        var date = Iso((await w.List(w.Anna, Day(0, 0), Day(8, 0))).First(e => e.SeriesId == series.Id).OccurrenceDate!.Value);
        Assert.True((await w.Anna.Run(w.Svc<DeleteOccurrence>(), new OccurrenceRef(series.Id, date))).Ok);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select cardinality(exdates)::bigint from entry where id = $1", Ct, series.Id));

        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(series.Id, date))).Error!.Kind);          // another person: nothing changes
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select cardinality(exdates)::bigint from entry where id = $1", Ct, series.Id));
        Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(series.Id, "not-a-date"))).Error!.Kind);
        Assert.True((await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(series.Id, date))).Ok);
        Assert.Equal(0, await w.Db.Data.ScalarAsync<long>("select cardinality(exdates)::bigint from entry where id = $1", Ct, series.Id));
    }
}

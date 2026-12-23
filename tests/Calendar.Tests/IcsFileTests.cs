using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Files;
using Calendar.Google;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>Calendars as files (ARCHITECTURE.md 3.12). Persons Anna (A) and Ben (B), the stand-in for Google, made-up names only.</summary>
public partial class IcsFileTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private sealed record World(TestDb Db, TestApp App, Person Anna, Person Ben) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() { App.Dispose(); await Db.DisposeAsync(); }
        public T Svc<T>() where T : class, IService => App.Svc<T>();
        public ImportDrafts Drafts => App.Services.GetRequiredService<ImportDrafts>();
        public Task<Guid> Own(Person p) => Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and is_own and not is_ai and not is_extra", Ct, p.Id);
        public Task<long> Count(string sql, params object?[] args) => Db.Data.ScalarAsync<long>(sql, Ct, args);
        public Task<string> Text(string sql, params object?[] args) => Db.Data.ScalarAsync<string>(sql, Ct, args)!;

        public async Task<ImportPreview> Look(Person p, string file, Guid? into = null) =>
            Ok(await p.Run(Svc<PreviewImport>(), new PreviewImportInput(into ?? await Own(p), Encoding.UTF8.GetBytes(file), "(no title)")));

        /// <summary>Look and "Einlesen", as the page does it.</summary>
        public async Task<(ImportPreview Preview, ImportProgress Done)> Import(Person p, string file, Guid? into = null)
        {
            var preview = await Look(p, file, into);
            return (preview, await Apply(p, preview));
        }

        public async Task<ImportProgress> Apply(Person p, ImportPreview preview)
        {
            var draft = Drafts.Take(p.Id, preview.Token)!;
            while (true)
            {
                var done = Ok(await p.Run(Svc<ImportStep>(), draft));
                if (done.Remaining == 0) return done;
            }
        }

        public async Task<string> Export(Person p, Guid? calendar = null, bool birthdays = false, bool plan = false) =>
            Encoding.UTF8.GetString(Ok(await p.Run(Svc<ExportCalendar>(), new ExportInput(calendar, birthdays, plan, "Calendar"))).Data);

        public Task<Guid> RunOf(Person p) => Db.Data.ScalarAsync<Guid>("select id from import_run where user_id = $1 order by at desc, id desc limit 1", Ct, p.Id);

        public async Task<UndoImportProgress> Undo(Person p, Guid run)
        {
            while (true)
            {
                var step = Ok(await p.Run(Svc<UndoImport>(), new UndoImportInput(run)));
                if (step.Remaining == 0) return step;
            }
        }
    }

    private static async Task<World> StartAsync()
    {
        var db = await TestDb.CreateAsync();
        var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        await app.Services.GetRequiredService<Base.Accounts.OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        foreach (var p in new[] { anna, ben }) Assert.Equal("ok", await p.ConnectAsync());
        return new World(db, app, anna, ben);
    }

    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);

    // ---------- files ----------

    private static string File(params string[] events) => "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nPRODID:-//Example//Test//EN\r\n" + string.Concat(events) + "END:VCALENDAR\r\n";

    private static string Event(string uid, string title, string start, string end, params string[] more) =>
        "BEGIN:VEVENT\r\nUID:" + uid + "\r\nDTSTAMP:20270101T000000Z\r\nSUMMARY:" + title + "\r\n" + (start.StartsWith(';') ? "DTSTART" + start : "DTSTART:" + start) + "\r\n"
        + (end.StartsWith(';') ? "DTEND" + end : "DTEND:" + end) + "\r\n" + string.Concat(more.Select(l => l + "\r\n")) + "END:VEVENT\r\n";

    private const string Berlin = ";TZID=Europe/Berlin:";

    /// <summary>What Google's export looks like: a zone block, a weekly series with UNTIL in UTC, a removed date, a changed date and a cancelled one, guests, an attachment and two alarms.</summary>
    private static readonly string Google = File(
        "BEGIN:VTIMEZONE\r\nTZID:Europe/Berlin\r\nX-LIC-LOCATION:Europe/Berlin\r\nBEGIN:DAYLIGHT\r\nTZOFFSETFROM:+0100\r\nTZOFFSETTO:+0200\r\nDTSTART:19700329T020000\r\nRRULE:FREQ=YEARLY;BYMONTH=3;BYDAY=-1SU\r\nEND:DAYLIGHT\r\nBEGIN:STANDARD\r\nTZOFFSETFROM:+0200\r\nTZOFFSETTO:+0100\r\nDTSTART:19701025T030000\r\nRRULE:FREQ=YEARLY;BYMONTH=10;BYDAY=-1SU\r\nEND:STANDARD\r\nEND:VTIMEZONE\r\n",
        Event("g1@example.org", "Choir practice", Berlin + "20270308T190000", Berlin + "20270308T203000", "RRULE:FREQ=WEEKLY;BYDAY=MO;UNTIL=20270426T165959Z", "EXDATE" + Berlin + "20270315T190000",
            "LOCATION:Hall B", "DESCRIPTION:Bring the folder\\, please\\nSecond line", "ORGANIZER;CN=Somebody:mailto:somebody@example.org", "ATTENDEE;CN=Guest:mailto:guest@example.org", "ATTACH:https://example.org/file.pdf", "URL:https://example.org/page",
            "BEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER:-PT30M\r\nEND:VALARM", "BEGIN:VALARM\r\nACTION:EMAIL\r\nTRIGGER:-PT2H\r\nSUMMARY:mail\r\nEND:VALARM"),
        Event("g1@example.org", "Choir practice (church)", Berlin + "20270322T180000", Berlin + "20270322T193000", "RECURRENCE-ID" + Berlin + "20270322T190000"),
        Event("g1@example.org", "Choir practice", Berlin + "20270405T190000", Berlin + "20270405T203000", "RECURRENCE-ID" + Berlin + "20270405T190000", "STATUS:CANCELLED"));

    private static readonly string Apple = File(
        Event("A1-0000-APPLE", "Holiday", ";VALUE=DATE:20270705", ";VALUE=DATE:20270712", "TRANSP:TRANSPARENT", "X-APPLE-TRAVEL-ADVISORY-BEHAVIOR:AUTOMATIC"),
        "BEGIN:VEVENT\r\nUID:A2-0000-APPLE\r\nSUMMARY:Bins out\r\nDTSTART;TZID=Europe/Berlin:20270107T073000\r\nDURATION:PT15M\r\nRRULE:FREQ=WEEKLY;INTERVAL=2;COUNT=20\r\nBEGIN:VALARM\r\nACTION:DISPLAY\r\nTRIGGER;VALUE=DATE-TIME:20270107T060000Z\r\nEND:VALARM\r\nEND:VEVENT\r\n",
        Event("A3-0000-APPLE", "Yearly check", ";VALUE=DATE:20270228", ";VALUE=DATE:20270301", "RRULE:FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=-1"));

    private static readonly string Outlook = File(
        Event("040000008200E000-OUTLOOK-1", "Team round", ";TZID=W. Europe Standard Time:20270104T090000", ";TZID=W. Europe Standard Time:20270104T100000", "RRULE:FREQ=MONTHLY;BYDAY=1MO", "X-MICROSOFT-CDO-BUSYSTATUS:BUSY"),
        Event("040000008200E000-OUTLOOK-2", "Last Friday by set position", "20270129T150000Z", "20270129T160000Z", "RRULE:FREQ=MONTHLY;BYDAY=FR;BYSETPOS=-1"),
        Event("040000008200E000-OUTLOOK-3", "UTC series", "20270106T120000Z", "20270106T130000Z", "RRULE:FREQ=WEEKLY;COUNT=4"));

    private static List<string> Body(string ics) => ics.Replace("\r\n ", "").Split("\r\n").Where(l => !l.StartsWith("DTSTAMP", StringComparison.Ordinal) && !l.StartsWith("LAST-MODIFIED", StringComparison.Ordinal) && !l.Contains("NAME")).ToList();

    /// <summary>The events of a file, each as its lines without the times of writing, in an order that does not depend on the database.</summary>
    private static List<string> Events(string ics) => Regex.Matches(string.Join('\n', Body(ics)), "BEGIN:VEVENT.*?END:VEVENT", RegexOptions.Singleline).Select(m => m.Value).Order(StringComparer.Ordinal).ToList();

    // ---------- tests ----------

    [Fact]
    public async Task Out_in_and_out_again_gives_the_same_and_ones_own_file_makes_nothing_twice()
    {
        await using var w = await StartAsync();
        var (preview, done) = await w.Import(w.Anna, Google);
        Assert.Equal(2, preview.Entries);                          // the series and its changed date
        Assert.Equal(2, done.Created);
        await w.Import(w.Anna, Apple);
        Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Dentist", "2027-03-30T08:00:00Z", "2027-03-30T09:00:00Z", Location: "Main Street", Notes: "a; b, c\nd", Reminders: [10, 60])));
        Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Away", "2027-04-01T22:00:00Z", "2027-04-03T22:00:00Z", AllDay: true, Busy: false)));

        var first = await w.Export(w.Anna, await w.Own(w.Anna));
        Assert.Contains("RECURRENCE-ID;TZID=Europe/Berlin:20270322T190000", first);
        Assert.Contains("EXDATE;TZID=Europe/Berlin:20270315T190000,20270405T190000", first.Replace("\r\n ", ""));
        Assert.Contains("BEGIN:VTIMEZONE", first);
        Assert.Contains("UID:g1@example.org", first);
        Assert.Equal(first.Split("UID:").Length, (await w.Export(w.Anna, await w.Own(w.Anna))).Split("UID:").Length);
        Assert.Equal(Events(first), Events(await w.Export(w.Anna, await w.Own(w.Anna))));          // the UIDs are the same at every export

        // into the person's own calendar again: nothing is new and nothing is touched
        var again = await w.Look(w.Anna, first);
        Assert.Equal((0, 0, 0, again.Entries), (again.New, again.Update, again.Kept, again.Same));

        // into Ben's calendar and out again
        var (in_, _) = await w.Import(w.Ben, first);
        Assert.Empty(in_.Rejected);
        var second = await w.Export(w.Ben, await w.Own(w.Ben));
        Assert.Equal(Events(first), Events(second));
    }

    [Fact]
    public async Task Files_of_Google_Apple_and_Outlook_are_read_as_written_and_what_cannot_be_kept_is_named()
    {
        await using var w = await StartAsync();
        var (g, _) = await w.Import(w.Anna, Google);
        Assert.Equal(1, g.Series);
        var series = (await w.Db.Data.QueryAsync("select recur, exdates, reminders, location, notes, zone, starts_at from entry where user_id = $1 and title = 'Choir practice'",
            r => (Recur: r.GetString(0), Out: r.GetFieldValue<DateOnly[]>(1), Remind: r.GetFieldValue<short[]>(2), Place: r.GetString(3), Notes: r.GetString(4), Zone: r.GetString(5), Start: r.Time(6)), Ct, w.Anna.Id)).Single();
        Assert.Equal("FREQ=WEEKLY;BYDAY=MO;UNTIL=20270425", series.Recur);          // the UNTIL comes before 19:00 of the 26th: the 26th is not part
        Assert.Equal([new DateOnly(2027, 3, 15), new DateOnly(2027, 3, 22), new DateOnly(2027, 4, 5)], series.Out);
        Assert.Equal([(short)30], series.Remind);          // the alarm by mail is not taken
        Assert.Equal(("Hall B", "Bring the folder, please\nSecond line", "Europe/Berlin"), (series.Place, series.Notes, series.Zone));
        // 19:00 local before and after the change to summer time
        var occurrences = Recurrence.Expand(series.Start, series.Start.AddMinutes(90), false, series.Zone, series.Recur, series.Out, series.Start.AddDays(-1), series.Start.AddDays(90));
        Assert.Equal([18, 17, 17, 17], occurrences.Select(o => o.Start.UtcDateTime.Hour));          // 8 March (winter), 29 March, 12 and 19 April (summer)
        Assert.DoesNotContain("example.org", await w.Text("select string_agg(title || coalesce(location, '') || coalesce(notes, ''), '|') from entry where user_id = $1 and origin = 'hand'", w.Anna.Id));

        var (a, ad) = await w.Import(w.Anna, Apple);
        Assert.Equal((3, 3, 2), (a.Entries, ad.Created, a.Series));
        Assert.Equal("FREQ=WEEKLY;INTERVAL=2;COUNT=20", await w.Text("select recur from entry where title = 'Bins out'"));
        Assert.Equal(7 * 24, (int)await w.Count("select (extract(epoch from ends_at - starts_at) / 3600)::bigint from entry where title = 'Holiday' and all_day and not busy"));
        Assert.Equal(1, await w.Count("select count(*) from entry where title = 'Bins out' and reminders = '{30}'"));

        var (o, _) = await w.Import(w.Anna, Outlook);
        Assert.Equal(2, o.Entries);
        Assert.Equal("rule", Assert.Single(o.Rejected).Reason);
        Assert.Equal("Last Friday by set position", o.Rejected[0].Titles.Single());
        Assert.Equal("Europe/Berlin", await w.Text("select zone from entry where title = 'Team round'"));
        Assert.Equal("UTC", await w.Text("select zone from entry where title = 'UTC series'"));
    }

    [Fact]
    public async Task What_cannot_be_kept_exactly_is_not_taken()
    {
        await using var w = await StartAsync();
        var file = File(
            Event("r1", "Extra dates", "20270101T100000Z", "20270101T110000Z", "RRULE:FREQ=WEEKLY", "RDATE:20270103T100000Z"),
            Event("r2", "Following", "20270101T100000Z", "20270101T110000Z", "RRULE:FREQ=WEEKLY"),
            Event("r2", "Following", "20270115T120000Z", "20270115T130000Z", "RECURRENCE-ID;RANGE=THISANDFUTURE:20270115T100000Z"),
            Event("r3", "Every hour", "20270101T100000Z", "20270101T110000Z", "RRULE:FREQ=HOURLY"),
            Event("r4", "Unknown zone", ";TZID=Nowhere/Special:20270101T100000", ";TZID=Nowhere/Special:20270101T110000"),
            Event("r5", "A month long", ";VALUE=DATE:20270101", ";VALUE=DATE:20270201"),
            Event("r6", "Long ago", "19850101T100000Z", "19850101T110000Z"),
            Event("r7", "Off", "20270101T100000Z", "20270101T110000Z", "STATUS:CANCELLED"),
            Event("r8", "Starts beside its rule", "20270101T100000Z", "20270101T110000Z", "RRULE:FREQ=WEEKLY;BYDAY=MO"),
            "BEGIN:VEVENT\r\nUID:r9\r\nSUMMARY:No start\r\nEND:VEVENT\r\n",
            Event("ok", "Fine", "20270101T100000Z", "20270101T110000Z"));
        var preview = await w.Look(w.Anna, file);
        Assert.Equal(1, preview.Entries);
        Assert.Equal(["cancelled", "following", "rdate", "rule", "too_long", "unreadable_no_start", "year", "zone"], preview.Rejected.Select(r => r.Reason).Order(StringComparer.Ordinal));
        Assert.Equal(2, preview.Rejected.Single(r => r.Reason == "rule").Count);
        Assert.Equal(0, await w.Count("select count(*) from entry where user_id = $1 and origin = 'hand'", w.Anna.Id));          // looking writes nothing
        Assert.Equal(0, await w.Count("select count(*) from import_run"));
    }

    [Fact]
    public async Task Broken_and_hostile_files_are_refused_or_read_as_text()
    {
        await using var w = await StartAsync();
        var own = await w.Own(w.Anna);
        async Task<string> Refused(byte[] file) => (await w.Anna.Run(w.Svc<PreviewImport>(), new PreviewImportInput(own, file, "x"))).Error!.Code;
        Assert.Equal("calendar.import_not_calendar", await Refused(Encoding.UTF8.GetBytes("<html><script>alert(1)</script></html>")));
        Assert.Equal("calendar.import_not_calendar", await Refused([0xFF, 0xFE, 0x00, 0x01, 0x80]));
        Assert.Equal("calendar.import_too_large", await Refused(new byte[IcsImport.MaxBytes + 1]));
        Assert.Equal("calendar.import_empty", await Refused(Encoding.UTF8.GetBytes(File())));
        Assert.Equal("calendar.import_too_many", await Refused(Encoding.UTF8.GetBytes(File([.. Enumerable.Range(0, 5001).Select(i => Event("m" + i, "n", "20270101T100000Z", "20270101T110000Z"))]))));

        var nasty = File(
            Event("x1", "<script>alert('t')</script>", "20270101T100000Z", "20270101T110000Z", "DESCRIPTION:<img src=x onerror=alert(1)> ftp://example.invalid", "LOCATION:'; drop table entry; --"),
            Event("x2", new string('T', 900), "20270102T100000Z", "20270102T110000Z", "DESCRIPTION:" + new string('n', 5000)),
            Event("x3", "Endless", "20270103T100000Z", "20270103T110000Z", "RRULE:FREQ=DAILY;INTERVAL=1000000;COUNT=1000000"),
            Event("x4", "Long line", "20270104T100000Z", "20270104T110000Z", "SUMMARY:" + new string('z', 70_000)),
            "BEGIN:VEVENT\r\nUID:x5\r\nSUMMARY:not closed\r\nDTSTART:20270105T100000Z\r\n");
        var (preview, done) = await w.Import(w.Anna, nasty);
        Assert.Equal((2, 2, 1), (preview.Entries, done.Created, preview.Shortened));
        Assert.Equal("<script>alert('t')</script>", await w.Text("select title from entry where user_id = $1 and title like '<%'", w.Anna.Id));
        Assert.Equal(200, await w.Count("select char_length(title)::bigint from entry where title like 'TTT%'"));
        Assert.Equal(2000, await w.Count("select char_length(notes)::bigint from entry where title like 'TTT%'"));
        var page = await (await Get(w.Anna, "/?view=agenda&date=2027-01-01")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("<script>alert('t')", page);          // texts are written as text
    }

    [Fact]
    public async Task The_same_file_twice_a_newer_one_and_what_was_changed_here()
    {
        await using var w = await StartAsync();
        string V(string one, string two, int sequence) => File(
            Event("c1", one, "20270201T100000Z", "20270201T110000Z", "SEQUENCE:" + sequence),
            Event("c2", two, "20270202T100000Z", "20270202T110000Z", "SEQUENCE:" + sequence),
            Event("c3", "Three", "20270203T100000Z", "20270203T110000Z", "SEQUENCE:" + sequence));
        var v1 = V("One", "Two", 1);
        var (_, first) = await w.Import(w.Anna, v1);
        Assert.Equal(3, first.Created);
        var (p2, second) = await w.Import(w.Anna, v1);
        Assert.Equal((0, 3), (p2.New, p2.Same));
        Assert.Equal((0, 0, 3), (second.Created, second.Updated, second.Same));
        Assert.Equal(1, await w.Count("select count(*) from import_run"));          // nothing made, no second line

        // Anna changes "Two" here; the file changes "One" and "Two"
        var two = await w.Db.Data.ScalarAsync<Guid>("select id from entry where title = 'Two'", Ct);
        Ok(await w.Anna.Run(w.Svc<MoveEntry>(), new MoveEntryInput(two, "Two, as Anna wrote it", "2027-02-02T12:00:00Z", "2027-02-02T13:00:00Z")));
        var (p3, third) = await w.Import(w.Anna, V("One new", "Two new", 2));
        Assert.Equal((0, 1, 1, 1), (p3.New, p3.Update, p3.Kept, p3.Same));
        Assert.Equal((1, 1), (third.Updated, third.Kept));
        Assert.Equal(1, await w.Count("select count(*) from entry where title = 'One new'"));
        Assert.Equal(1, await w.Count("select count(*) from entry where title = 'Two, as Anna wrote it'"));
        // the older file does not turn the newer one back
        var (p4, _) = await w.Import(w.Anna, v1);
        Assert.Equal((0, 0), (p4.New, p4.Update));
        Assert.Equal(1, await w.Count("select count(*) from entry where title = 'One new'"));

        // the second import taken back: "One" has its values from before
        Assert.Equal(0, (await w.Undo(w.Anna, await w.RunOf(w.Anna))).Kept);
        Assert.Equal(1, await w.Count("select count(*) from entry where title = 'One' and deleted_at is null"));

        // the first one taken back: what is unchanged goes, what Anna changed stays
        var runs = await w.Db.Data.QueryAsync("select id from import_run where user_id = $1 and undone_at is null", r => r.GetGuid(0), Ct, w.Anna.Id);
        var undone = await w.Undo(w.Anna, Assert.Single(runs));
        Assert.Equal(1, undone.Kept);
        Assert.Equal(1, await w.Count("select count(*) from entry where user_id = $1 and origin = 'hand' and deleted_at is null", w.Anna.Id));
        Assert.Equal(1, (await w.Undo(w.Anna, runs[0])).Kept);          // a second time changes nothing
        // what was taken back can be read in again
        var (p5, fifth) = await w.Import(w.Anna, v1);
        Assert.Equal((2, 2), (p5.Back, fifth.Back));
        Assert.Equal(3, await w.Count("select count(*) from entry where user_id = $1 and origin = 'hand'", w.Anna.Id));
    }

    [Fact]
    public async Task A_changed_date_a_newer_file_drops_or_cancels_does_not_stay_beside_the_series()
    {
        await using var w = await StartAsync();
        string Series(int sequence, params string[] more) => File([Event("g", "Lesson", "20270104T100000Z", "20270104T110000Z", "RRULE:FREQ=WEEKLY;COUNT=4", "SEQUENCE:" + sequence), .. more]);
        string Changed(string date, params string[] more) => Event("g", "Lesson moved", date + "T140000Z", date + "T150000Z", ["RECURRENCE-ID:" + date + "T100000Z", .. more]);
        var v1 = Series(1, Changed("20270111"), Changed("20270118"));
        await w.Import(w.Anna, v1);
        Task<long> Moved() => w.Count("select count(*) from entry where title = 'Lesson moved' and deleted_at is null");
        Assert.Equal(2, await Moved());

        // the first date is as the series says again, the second is cancelled
        var v2 = Series(2, Changed("20270118", "STATUS:CANCELLED"));
        var (preview, done) = await w.Import(w.Anna, v2);
        Assert.Equal((2, 2), (preview.Removed, done.Removed));
        Assert.Equal(0, await Moved());
        Assert.Equal("{2027-01-18}", await w.Text("select exdates::text from entry where title = 'Lesson' and deleted_at is null"));
        var (again, nothing) = await w.Import(w.Anna, v2);
        Assert.Equal((0, 0, 0), (again.New, again.Update, nothing.Removed));
        Assert.Equal(0, (await w.Look(w.Anna, v1)).Removed);          // the older file removes nothing and brings nothing back
        Assert.Equal(0, (await w.Look(w.Anna, v1)).New);

        // taken back: both are there again
        Assert.Equal(0, (await w.Undo(w.Anna, await w.RunOf(w.Anna))).Kept);
        Assert.Equal(2, await Moved());
    }

    [Fact]
    public async Task The_journal_shows_one_line_and_Google_gets_an_import_behind_the_persons_own_writes()
    {
        await using var w = await StartAsync();
        var own = await w.Own(w.Anna);
        await w.Import(w.Anna, File([.. Enumerable.Range(1, 30).Select(i => Event("q" + i, "Training " + i, $"202702{(i % 27) + 1:00}T100000Z", $"202702{(i % 27) + 1:00}T110000Z"))]));
        var view = Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput()));
        var line = Assert.Single(view.Items);
        Assert.Equal((30, 0), (line.Import!.Created, line.Import.Updated));
        Assert.Empty((Ok(await w.Anna.RunVia(Via.Platform, w.Svc<ReadChanges>(), new ChangesInput()))).Items);          // not a thing of the AI's
        Assert.Equal(0, await w.Count("select count(*) from entry_change"));
        var page = await (await Get(w.Anna, "/changes")).Content.ReadAsStringAsync();
        Assert.Contains("undoimport", page);

        // the person adds an entry after the import: it is sent in the next round, before the rest of the import
        var mine = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Now", "2027-03-01T10:00:00Z", "2027-03-01T11:00:00Z")));
        await w.App.Worker.RunOnceAsync(Ct);
        Assert.Equal(0, await w.Count("select count(*) from outbox where entry_id = $1", mine.Id));
        Assert.Equal(6, await w.Count("select count(*) from outbox where user_id = $1 and bulk", w.Anna.Id));          // 25 a round, one of them "Now"
        await w.App.Worker.RunOnceAsync(Ct);
        Assert.Equal(0, await w.Count("select count(*) from outbox where user_id = $1", w.Anna.Id));

        // reading back from Google does not make them "changed here": taking back removes all of them, also at Google
        await w.Db.Data.ExecAsync("update google_calendar set next_sync_at = now(), sync_token = null, sync_state = 'needs_full' where id = $1", Ct, own);
        await w.App.Worker.RunOnceAsync(Ct);
        var undone = await w.Undo(w.Anna, await w.RunOf(w.Anna));
        Assert.Equal(0, undone.Kept);
        Assert.Equal(1, await w.Count("select count(*) from entry where user_id = $1 and origin = 'hand' and deleted_at is null", w.Anna.Id));
        Assert.Equal(30, await w.Count("select count(*) from outbox where user_id = $1 and op = 'delete' and bulk", w.Anna.Id));
    }

    [Fact]
    public async Task Stopped_in_the_middle_it_goes_on_when_read_again()
    {
        await using var w = await StartAsync();
        var file = File([.. Enumerable.Range(1, 600).Select(i => Event("s" + i, "S" + i, "20270301T100000Z", "20270301T110000Z"))]);
        var preview = await w.Look(w.Anna, file);
        var draft = w.Drafts.Take(w.Anna.Id, preview.Token)!;
        Assert.Null(w.Drafts.Take(w.Anna.Id, preview.Token));          // used once
        Assert.Equal(350, Ok(await w.Anna.Run(w.Svc<ImportStep>(), draft)).Remaining);
        var (again, done) = await w.Import(w.Anna, file);
        Assert.Equal((350, 250), (again.New, again.Same));
        Assert.Equal(350, done.Created);
        Assert.Equal(1, await w.Count("select count(*) from import_run where done"));
        Assert.Equal(600, await w.Count("select count(*) from import_change"));
    }

    [Fact]
    public async Task An_export_never_holds_accounts_Google_ids_guests_links_or_another_persons_entries()
    {
        await using var w = await StartAsync();
        var family = await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and google_id = 'family-dates@example.com'", Ct, w.Anna.Id);
        Ok(await w.Anna.Run(w.Svc<ChooseCalendar>(), new CalendarChooseInput(family, true)));
        w.App.Google.AddRawEvent("anna@example.com", "anna@example.com", new System.Text.Json.Nodes.JsonObject
        {
            ["summary"] = "Planning with a guest", ["start"] = new System.Text.Json.Nodes.JsonObject { ["dateTime"] = "2027-03-02T10:00:00Z" }, ["end"] = new System.Text.Json.Nodes.JsonObject { ["dateTime"] = "2027-03-02T11:00:00Z" },
            ["organizer"] = new System.Text.Json.Nodes.JsonObject { ["self"] = true }, ["attendees"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject { ["email"] = "guest@example.org" }),
        });
        var primary = await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and google_id = 'anna@example.com'", Ct, w.Anna.Id);
        Ok(await w.Anna.Run(w.Svc<ChooseCalendar>(), new CalendarChooseInput(primary, true)));
        Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Mine", "2027-03-03T10:00:00Z", "2027-03-03T11:00:00Z")));
        Ok(await w.Ben.Run(w.Svc<AddEntry>(), new AddEntryInput("Ben's secret", "2027-03-03T10:00:00Z", "2027-03-03T11:00:00Z")));
        await w.Db.Data.ExecAsync("update google_calendar set shared_with_family = true, family_visibility = 'all' where user_id = $1", Ct, w.Ben.Id);
        for (var i = 0; i < 2; i++) { await w.Db.Data.ExecAsync("update google_calendar set next_sync_at = now()", Ct); await w.App.Worker.RunOnceAsync(Ct); }
        // a subscribed link with a secret address, and its entry
        var source = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into fixed_source (id, user_id, kind, title, url_enc) values ($1, $2, 'ics', 'Feed', 'https://example.net/secret-link.ics')", Ct, source, w.Anna.Id);
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, kind, title, starts_at, ends_at, zone, readonly, fixed_source_id) values ($1, $2, 'fixed', 'event', 'From the feed', '2027-03-04T10:00Z', '2027-03-04T11:00Z', 'Europe/Berlin', true, $3)", Ct, Guid.CreateVersion7(), w.Anna.Id, source);
        await w.Db.Data.ExecAsync("insert into birthday (id, user_id, name, month, day, year) values ($1, $2, 'Grandpa Example', 2, 29, 1948)", Ct, Guid.CreateVersion7(), w.Anna.Id);

        var all = await w.Export(w.Anna, birthdays: true, plan: true);
        var whole = all.Replace("\r\n ", "");
        Assert.Contains("Planning with a guest", whole);
        Assert.Contains("Mine", whole);
        Assert.Contains("Dentist (example)", whole);          // of a calendar she only reads: what she sees
        Assert.Contains("SUMMARY:Grandpa Example", whole);
        Assert.Contains("RRULE:FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=-1", whole);
        var googleIds = await w.Db.Data.QueryAsync("select google_event_id from entry where google_event_id is not null union select google_id from google_calendar", r => r.GetString(0), Ct);
        Assert.NotEmpty(googleIds);
        foreach (var never in googleIds.Concat(["@example.com", "guest@", "ATTENDEE", "ORGANIZER", "secret-link", "From the feed", "Ben's secret", "URL:", "anna@"])) Assert.DoesNotContain(never, whole, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Grandpa", await w.Export(w.Anna));
        Assert.DoesNotContain("Mine", await w.Export(w.Anna, family));
    }

    [Fact]
    public async Task Ben_never_sees_reads_into_or_takes_back_anything_of_Annas()
    {
        await using var w = await StartAsync();
        await w.Import(w.Anna, File(Event("p1", "Anna's own", "20270301T100000Z", "20270301T110000Z")));
        var annas = await w.Own(w.Anna);
        var run = await w.RunOf(w.Anna);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<ExportCalendar>(), new ExportInput(annas, false, false, "x"))).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<PreviewImport>(), new PreviewImportInput(annas, Encoding.UTF8.GetBytes(Apple), "x"))).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<UndoImport>(), new UndoImportInput(run))).Error!.Kind);
        Assert.Empty(Ok(await w.Ben.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items);
        Assert.DoesNotContain("Anna's own", await w.Export(w.Ben));
        // Anna's preview is hers: Ben cannot take it with its token
        var preview = await w.Look(w.Anna, Apple);
        Assert.Null(w.Drafts.Take(w.Ben.Id, preview.Token));
        // the same UID in Ben's file is new for Ben
        Assert.Equal(1, (await w.Look(w.Ben, File(Event("p1", "Anna's own", "20270301T100000Z", "20270301T110000Z")))).New);
        // a calendar read from Google never takes a file
        var readOnly = await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and google_id = 'work-anna@example.com'", Ct, w.Anna.Id);
        Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<PreviewImport>(), new PreviewImportInput(readOnly, Encoding.UTF8.GetBytes(Apple), "x"))).Error!.Kind);
        // without the right to write entries nothing is read in
        await w.Db.Data.ExecAsync("update users set roles = '{}' where id = $1", Ct, w.Ben.Id);
        Assert.Equal(ErrorKind.Forbidden, (await w.Ben.Run(w.Svc<PreviewImport>(), new PreviewImportInput(await w.Own(w.Ben), Encoding.UTF8.GetBytes(Apple), "x"))).Error!.Kind);
        Assert.Equal(ErrorKind.Forbidden, (await w.Ben.Run(w.Svc<ExportCalendar>(), new ExportInput(null, false, false, "x"))).Error!.Kind);
        foreach (var t in new[] { typeof(ExportCalendar), typeof(PreviewImport), typeof(ImportStep), typeof(UndoImport) }) Assert.Single(t.GetCustomAttributes(typeof(NoToolAttribute), false));
    }

    [Fact]
    public async Task The_pages_work_without_script()
    {
        await using var w = await StartAsync();
        var own = await w.Own(w.Anna);
        var download = await Get(w.Anna, "/settings/calendar-export/file?cal=" + own);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("text/calendar", download.Content.Headers.ContentType!.MediaType);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.EndsWith(".ics", download.Content.Headers.ContentDisposition.FileName!.Trim('"'));
        Assert.DoesNotContain("@", download.Content.Headers.ContentDisposition.FileName!);
        Assert.True(download.Headers.CacheControl!.NoStore);
        Assert.Equal(HttpStatusCode.NotFound, (await Get(w.Ben, "/settings/calendar-export/file?cal=" + own)).StatusCode);
        Assert.Contains("action=\"/settings/calendar-export/file\"", await (await Get(w.Anna, "/settings/calendar-export")).Content.ReadAsStringAsync());

        var form = new MultipartFormDataContent
        {
            { new StringContent(await w.Anna.FormTokenAsync()), "_token" }, { new StringContent("preview"), "do" },
            { new ByteArrayContent(Encoding.UTF8.GetBytes(Apple)), "file", "made-up.ics" }, { new StringContent(own.ToString()), "calendar" },
        };
        var (status, html) = await Post(w.Anna, "/settings/calendar-import", form);
        Assert.Equal(HttpStatusCode.OK, status);
        var token = Regex.Match(html, "name=\"token\" value=\"([0-9a-f]{32})\"").Groups[1].Value;
        Assert.NotEmpty(token);
        Assert.Equal(0, await w.Count("select count(*) from entry where user_id = $1 and origin = 'hand'", w.Anna.Id));
        var (applied, result) = await Post(w.Anna, "/settings/calendar-import", new FormUrlEncodedContent([new("_token", await w.Anna.FormTokenAsync()), new("do", "apply"), new("token", token)]));
        Assert.Equal(HttpStatusCode.OK, applied);
        Assert.Contains("href=\"/changes\"", result);
        Assert.Equal(3, await w.Count("select count(*) from entry where user_id = $1 and origin = 'hand'", w.Anna.Id));

        var (_, back) = await Post(w.Anna, "/changes", new FormUrlEncodedContent([new("_token", await w.Anna.FormTokenAsync()), new("do", "undoimport"), new("import", (await w.RunOf(w.Anna)).ToString()), new("next", "/changes")]));
        Assert.Equal(0, await w.Count("select count(*) from entry where user_id = $1 and origin = 'hand' and deleted_at is null", w.Anna.Id));
    }

    [Fact]
    public async Task Five_thousand_entries()
    {
        await using var w = await StartAsync();
        var file = File([.. Enumerable.Range(0, 5000).Select(i => Event("b" + i, "Entry " + i, Day(i) + "T100000Z", Day(i) + "T110000Z", "LOCATION:Room " + i % 9, "DESCRIPTION:" + new string('n', 200)))]);
        var watch = Stopwatch.StartNew();
        var preview = await w.Look(w.Anna, file);
        var looked = watch.Elapsed;
        var done = await w.Apply(w.Anna, preview);
        var read = watch.Elapsed - looked;
        var again = await w.Look(w.Anna, file);
        var second = watch.Elapsed - looked - read;
        var exported = await w.Export(w.Anna);
        var written = watch.Elapsed - looked - read - second;
        Assert.Equal((5000, 5000), (done.Created, again.Same));
        Assert.True(exported.Split("BEGIN:VEVENT").Length > 5000);
        await w.Undo(w.Anna, await w.RunOf(w.Anna));
        var undone = watch.Elapsed - looked - read - second - written;
        TestContext.Current.TestOutputHelper?.WriteLine($"5000: look {looked.TotalSeconds:0.0}s, read in {read.TotalSeconds:0.0}s, look again {second.TotalSeconds:0.0}s, export {written.TotalSeconds:0.0}s, take back {undone.TotalSeconds:0.0}s, {file.Length / 1024} kB");
        Assert.True(read < TimeSpan.FromMinutes(3));

        static string Day(int i) => new DateOnly(2027, 1, 1).AddDays(i % 365).ToString("yyyyMMdd");
    }

    private static async Task<HttpResponseMessage> Get(Person p, string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", p.Cookie);
        return await p.Http.SendAsync(request);
    }

    private static async Task<(HttpStatusCode, string)> Post(Person p, string url, HttpContent content)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.Add("Cookie", p.Cookie);
        request.Headers.Add("Origin", TestApp.Origin);
        var response = await p.Http.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadAsStringAsync());
    }
}

using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Base.Data;
using Calendar.Entries;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>The seven findings of the review of calendar files, one test each, and the bound of one huge series.</summary>
public partial class IcsFileTests
{
    private static string Weekly(int sequence, params string[] more) => File([Event("g", "Lesson", "20270104T100000Z", "20270104T110000Z", "RRULE:FREQ=WEEKLY;COUNT=4", "SEQUENCE:" + sequence), .. more]);

    private static string Moved(string date, params string[] more) => Event("g", "Lesson moved", date + "T140000Z", date + "T150000Z", ["RECURRENCE-ID:" + date + "T100000Z", .. more]);

    private static Task<long> Alive(World w, string title) => w.Count("select count(*) from entry where title = $1 and deleted_at is null", title);

    private static string Many(int n) => File([.. Enumerable.Range(1, n).Select(i => Event("m" + i, "M" + i, "20270301T100000Z", "20270301T110000Z"))]);

    [Fact]
    public async Task An_import_goes_on_when_the_browser_leaves()
    {
        await using var w = await StartAsync();
        var form = new MultipartFormDataContent
        {
            { new StringContent(await w.Anna.FormTokenAsync()), "_token" }, { new StringContent("preview"), "do" },
            { new ByteArrayContent(Encoding.UTF8.GetBytes(Many(3000))), "file", "made-up.ics" }, { new StringContent((await w.Own(w.Anna)).ToString()), "calendar" },
        };
        var (_, html) = await Post(w.Anna, "/settings/calendar-import", form);
        var token = Regex.Match(html, "name=\"token\" value=\"([0-9a-f]{32})\"").Groups[1].Value;
        var apply = new HttpRequestMessage(HttpMethod.Post, "/settings/calendar-import") { Content = new FormUrlEncodedContent([new("_token", await w.Anna.FormTokenAsync()), new("do", "apply"), new("token", token)]) };
        apply.Headers.Add("Cookie", w.Anna.Cookie);
        apply.Headers.Add("Origin", TestApp.Origin);
        using var leave = new CancellationTokenSource();
        var sent = w.Anna.Http.SendAsync(apply, leave.Token);
        var made = () => w.Count("select count(*) from entry where user_id = $1 and origin = 'hand'", w.Anna.Id);
        for (var i = 0; i < 600 && await made() == 0; i++) await Task.Delay(50, Ct);

        // a second tap while it runs: the progress, not "gone", and nothing starts twice
        var (status, second) = await Post(w.Anna, "/settings/calendar-import", new FormUrlEncodedContent([new("_token", await w.Anna.FormTokenAsync()), new("do", "apply"), new("token", token)]));
        leave.Cancel();
        try { await sent; } catch (Exception e) when (e is OperationCanceledException or HttpRequestException or IOException) { }
        for (var i = 0; i < 1200 && await made() < 3000; i++) await Task.Delay(100, Ct);
        Assert.Equal(3000, await made());
        Assert.True(status is HttpStatusCode.OK or HttpStatusCode.SeeOther, status.ToString());
        Assert.DoesNotContain("expired", second, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("run out", second, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, await w.Count("select count(*) from import_run"));
    }

    [Fact]
    public async Task Taking_back_while_the_import_runs_stops_it()
    {
        await using var w = await StartAsync();
        var preview = await w.Look(w.Anna, Many(600));
        var draft = w.Drafts.Take(w.Anna.Id, preview.Token)!;
        Assert.Equal(350, Ok(await w.Anna.Run(w.Svc<ImportStep>(), draft)).Remaining);
        await w.Undo(w.Anna, await w.RunOf(w.Anna));
        Assert.Equal(0, Ok(await w.Anna.Run(w.Svc<ImportStep>(), draft)).Remaining);
        Assert.Equal(0, await w.Count("select count(*) from entry where user_id = $1 and origin = 'hand' and deleted_at is null", w.Anna.Id));
        Assert.Equal(1, await w.Count("select count(*) from import_run"));
    }

    [Fact]
    public async Task A_stop_in_the_middle_is_said_on_the_line_and_reading_again_completes_it()
    {
        await using var w = await StartAsync();
        var preview = await w.Look(w.Anna, Many(600));
        var draft = w.Drafts.Take(w.Anna.Id, preview.Token)!;
        Ok(await w.Anna.Run(w.Svc<ImportStep>(), draft));
        async Task<ImportLine> Line() => Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput())).Items.Single().Import!;
        var half = await Line();
        Assert.Equal((false, 250, 600), (half.Done, half.Processed, half.Total));
        Assert.Contains("unvollständig: 250 von 600", WebUtility.HtmlDecode(await (await Get(w.Anna, "/changes")).Content.ReadAsStringAsync()));
        await w.Import(w.Anna, Many(600));
        var whole = await Line();
        Assert.Equal((true, 600), (whole.Done, whole.Created));

        // a take back broken off says so and goes on
        Ok(await w.Anna.Run(w.Svc<UndoImport>(), new UndoImportInput(await w.RunOf(w.Anna))));
        Assert.True((await Line()).UndoStarted);
        var page = WebUtility.HtmlDecode(await (await Get(w.Anna, "/changes")).Content.ReadAsStringAsync());
        Assert.Contains("teilweise zurückgenommen", page);
        Assert.Contains("Zurücknehmen fortsetzen", page);
        // nobody else sees the progress of a job of Anna's
        Assert.Equal(HttpStatusCode.NotFound, (await Get(w.Ben, "/settings/calendar-import/progress?job=1")).StatusCode);
    }

    [Fact]
    public async Task A_series_with_an_unreadable_changed_date_is_not_taken()
    {
        await using var w = await StartAsync();
        var broken = "BEGIN:VEVENT\r\nUID:g\r\nRECURRENCE-ID:20270111T100000Z\r\nDTSTART:nonsense\r\nSUMMARY:Lesson moved\r\nEND:VEVENT\r\n";
        var preview = await w.Look(w.Anna, Weekly(1, broken, Event("ok", "Fine", "20270101T100000Z", "20270101T110000Z")));
        Assert.Equal(1, preview.Entries);
        Assert.Contains(preview.Rejected, r => r.Reason == "unreadable_change" && r.Titles.Contains("Lesson"));
    }

    [Fact]
    public async Task What_was_deleted_comes_back_when_the_file_is_read_again_and_never_twice()
    {
        await using var w = await StartAsync();
        var file = File(Event("a", "Alpha", "20270201T100000Z", "20270201T110000Z"), Event("b", "Beta", "20270202T100000Z", "20270202T110000Z"));
        await w.Import(w.Anna, file);
        var alpha = await w.Db.Data.ScalarAsync<Guid>("select id from entry where title = 'Alpha'", Ct);
        Ok(await w.Anna.Run(w.Svc<DeleteEntry>(), alpha));
        var (preview, _) = await w.Import(w.Anna, file);
        Assert.Equal(1, preview.Back);
        Assert.Equal(1, await Alive(w, "Alpha"));
        // the person takes it out of the bin afterwards: still once
        await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(alpha, null));
        Assert.Equal(1, await Alive(w, "Alpha"));
        // an own export: an entry deleted since comes back as itself
        var mine = Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput("Mine", "2027-03-01T10:00:00Z", "2027-03-01T11:00:00Z")));
        var exported = await w.Export(w.Anna);
        Ok(await w.Anna.Run(w.Svc<DeleteEntry>(), mine.Id));
        await w.Import(w.Anna, exported);
        await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(mine.Id, null));
        Assert.Equal(1, await Alive(w, "Mine"));
    }

    [Fact]
    public async Task A_series_the_person_changed_keeps_its_changed_dates_when_the_import_is_taken_back()
    {
        await using var w = await StartAsync();
        await w.Import(w.Anna, Weekly(1, Moved("20270111")));
        var series = await w.Db.Data.ScalarAsync<Guid>("select id from entry where title = 'Lesson'", Ct);
        await w.Db.Data.ExecAsync("update entry set title = 'My lesson' where id = $1", Ct, series);
        var undone = await w.Undo(w.Anna, await w.RunOf(w.Anna));
        Assert.Equal(2, undone.Kept);
        Assert.Equal((1L, 1L), (await Alive(w, "My lesson"), await Alive(w, "Lesson moved")));
    }

    [Fact]
    public async Task Taking_back_an_update_that_revived_an_entry_deletes_it_again()
    {
        await using var w = await StartAsync();
        await w.Import(w.Anna, Weekly(1, Moved("20270111")));
        await w.Import(w.Anna, Weekly(2, Moved("20270111", "STATUS:CANCELLED")));
        Assert.Equal(0, await Alive(w, "Lesson moved"));
        await w.Import(w.Anna, Weekly(3, Moved("20270111", "SEQUENCE:3")));
        Assert.Equal(1, await Alive(w, "Lesson moved"));
        await w.Undo(w.Anna, await w.RunOf(w.Anna));
        Assert.Equal(0, await Alive(w, "Lesson moved"));
    }

    [Fact]
    public async Task An_edit_made_while_the_import_writes_wins()
    {
        await using var w = await StartAsync();
        await w.Import(w.Anna, File(Event("e", "Before", "20270201T100000Z", "20270201T110000Z", "SEQUENCE:1")));
        var preview = await w.Look(w.Anna, File(Event("e", "From the file", "20270201T100000Z", "20270201T110000Z", "SEQUENCE:2")));
        var draft = w.Drafts.Take(w.Anna.Id, preview.Token)!;
        await using var conn = await w.Db.Data.OpenConnectionAsync(Ct);
        await using var tx = await conn.BeginTransactionAsync(Ct);
        await using (var edit = new Npgsql.NpgsqlCommand("update entry set title = 'Typed by Anna' where title = 'Before'", conn, tx)) await edit.ExecuteNonQueryAsync(Ct);
        var step = Task.Run(() => w.Anna.Run(w.Svc<ImportStep>(), draft));
        await Task.Delay(1500, Ct);
        await tx.CommitAsync(Ct);
        var done = Ok(await step);
        Assert.Equal(1L, await Alive(w, "Typed by Anna"));
        Assert.Equal((0, 1), (done.Updated, done.Kept));
    }

    [Fact]
    public async Task One_series_with_five_thousand_changed_dates_is_looked_at_quickly()
    {
        await using var w = await StartAsync();
        var first = new DateOnly(2040, 1, 1);
        var file = File([Event("h", "Daily", "20000101T100000Z", "20000101T110000Z", "RRULE:FREQ=DAILY"), .. Enumerable.Range(0, 4999).Select(i => Event("h", "Changed", first.AddDays(i).ToString("yyyyMMdd") + "T140000Z",
            first.AddDays(i).ToString("yyyyMMdd") + "T150000Z", "RECURRENCE-ID:" + first.AddDays(i).ToString("yyyyMMdd") + "T100000Z"))]);
        var watch = Stopwatch.StartNew();
        var preview = await w.Look(w.Anna, file);
        TestContext.Current.TestOutputHelper?.WriteLine($"huge series: {watch.Elapsed.TotalSeconds:0.0}s");
        System.IO.File.WriteAllText(Path.Combine(Path.GetTempPath(), "ics-huge-series.txt"), $"{watch.Elapsed.TotalSeconds:0.00}s {string.Join(',', preview.Rejected.Select(r => r.Reason))}");
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
    }
}

using System.Net;
using System.Text;
using System.Text.Json;
using Base.Core;
using Base.Data;
using Base.Service;
using Base.Web;
using Base.Web.Files;
using Calendar.Entries;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Calendar.Tests;

/// <summary>Files attached to an entry (ARCHITECTURE.md 3.13): the page, who may reach a file, the limits, what a delete, a series and a split do with them, and that they never leave the app. All made up.</summary>
public class EntryFileTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static string Iso(DateTimeOffset t) => t.ToString("o");

    private static EntryInput Values(string title, int day, string? recur = null) =>
        new(title, Iso(PlanWorld.At(day, 10)), Iso(PlanWorld.At(day, 11)), false, true, "event", null, null, null, recur, null, []);

    private static async Task<Guid> Add(PlanWorld w, Person p, string title, string? recur = null) =>
        Ok(await w.Anna.Run(w.Svc<AddEntry>(), new AddEntryInput(title, Iso(PlanWorld.At(1, 10)), Iso(PlanWorld.At(1, 11)), Recur: recur))).Id;

    private static async Task<(HttpStatusCode Status, string Html)> Get(Person p, string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Add("Cookie", p.Cookie);
        var response = await p.Http.SendAsync(request);
        return (response.StatusCode, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    /// <summary>The page's form as a browser posts it: the files of the device, here: the files of the device.</summary>
    private static async Task<(HttpStatusCode Status, string Html)> Post(Person p, Guid entry, (string Name, byte[] Bytes)[] files, string? token = null)
    {
        var form = new MultipartFormDataContent { { new StringContent(token ?? await p.FormTokenAsync()), "_token" } };
        foreach (var (name, bytes) in files) form.Add(new ByteArrayContent(bytes), "files", name);
        var request = new HttpRequestMessage(HttpMethod.Post, "/entries/" + entry.ToString("D") + "/files") { Content = form };
        request.Headers.Add("Cookie", p.Cookie);
        request.Headers.Add("Origin", TestApp.Origin);
        var response = await p.Http.SendAsync(request);
        return (response.StatusCode, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    /// <summary>A post of the form token alone ("remove", "undo"); where it leads.</summary>
    private static async Task<(HttpStatusCode Status, string To)> Press(Person p, string url, string? token = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent([new("_token", token ?? await p.FormTokenAsync())]) };
        request.Headers.Add("Cookie", p.Cookie);
        request.Headers.Add("Origin", TestApp.Origin);
        var response = await p.Http.SendAsync(request);
        return (response.StatusCode, response.Headers.Location?.OriginalString ?? "");
    }

    private static (string, byte[]) File(string name, string text = "made up (example)") => (name, Encoding.UTF8.GetBytes(text));
    private static bool Saved(HttpStatusCode s) => s is HttpStatusCode.Redirect or HttpStatusCode.SeeOther;

    private static async Task<IReadOnlyList<EntryFile>> Files(PlanWorld w, Person p, Guid entry) => Ok(await p.Run(w.Svc<ReadEntryFiles>(), entry));
    private static async Task<string> Names(PlanWorld w, Guid entry) => string.Join(',', (await Files(w, w.Anna, entry)).Select(f => f.Name));
    private static Task<long> Count(PlanWorld w, string sql, params object?[] args) => w.Db.Data.ScalarAsync<long>(sql, Ct, args);

    private static async Task<Caller> CallerOf(PlanWorld w, Person p)
    {
        await using var scope = w.App.Services.CreateAsyncScope();
        var rs = scope.ServiceProvider.GetRequiredService<RequestScope>();
        rs.Enter();
        rs.SetClient(new ClientInfo("127.0.0.1", "test agent"));
        return (await rs.ResolveCallerAsync(p.Cookie[(p.Cookie.IndexOf('=') + 1)..], default))!;
    }

    [Fact]
    public async Task A_file_is_attached_opened_and_removed_and_another_person_finds_nothing()
    {
        await using var w = await PlanWorld.StartAsync();
        var id = await Add(w, w.Anna, "Dentist (example)");
        var (status, _) = await Post(w.Anna, id, [File("note.txt"), File("page.html", "<!doctype html><script>alert(1)</script>")]);
        Assert.True(Saved(status), "save answered " + status);
        Assert.Equal("note.txt,page.html", await Names(w, id));

        var (_, sheet) = await Get(w.Anna, "/entries/" + id);
        Assert.Contains("Anhang", sheet);
        Assert.Contains("note.txt, page.html", sheet);
        Assert.Contains("/entries/" + id + "/files", sheet);
        Assert.Contains("page.html", (await Get(w.Anna, "/entries/" + id + "/files")).Html);

        // html is a download, never shown by the browser
        var html = (await Files(w, w.Anna, id))[1];
        var request = new HttpRequestMessage(HttpMethod.Get, "/files/" + html.Id + "?inline=1");
        request.Headers.Add("Cookie", w.Anna.Cookie);
        var download = await w.Anna.Http.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.NotEqual("text/html", download.Content.Headers.ContentType!.MediaType);

        // Ben: the page, the post, the file and the save hook
        Assert.Equal(HttpStatusCode.NotFound, (await Get(w.Ben, "/entries/" + id + "/files")).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await Get(w.Ben, "/files/" + html.Id)).Status);
        var token = await w.Anna.FormTokenAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await Post(w.Ben, id, [File("bens.txt")])).Status);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<ReadEntryFiles>(), id)).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<WriteEntryFiles>(), new EntryFilesChange(id, [html.Id], []))).Error!.Kind);
        var mine = await Add(w, w.Anna, "Second (example)");
        Assert.Equal(ErrorKind.NotFound, (await w.Ben.Run(w.Svc<WriteEntryFiles>(), new EntryFilesChange(mine, [], [html]))).Error!.Kind);
        var hook = w.App.Services.GetRequiredService<IFileSaveSource>();
        Assert.Null(await hook.DescribeAsync(await CallerOf(w, w.Ben), html.Id.ToString("D"), Ct));
        Assert.Null(await hook.OpenAsync(await CallerOf(w, w.Ben), html.Id.ToString("D"), Ct));
        Assert.Equal("page.html", (await hook.DescribeAsync(await CallerOf(w, w.Anna), html.Id.ToString("D"), Ct))!.Name);
        await using (var open = await hook.OpenAsync(await CallerOf(w, w.Anna), html.Id.ToString("D"), Ct)) Assert.Equal(html.Size, open!.Length);
        Assert.Equal(2, await Count(w, "select count(*) from entry_file"));

        // one list, each file with its menu; "remove" takes one off at once, "undo" brings it back
        var listed = (await Get(w.Anna, "/entries/" + id + "/files")).Html;
        Assert.DoesNotContain("files.keep", listed);
        var remove = "/entries/" + id + "/files/" + html.Id + "/remove";
        Assert.Contains("action=\"" + remove, listed);
        Assert.Contains("data-guard", (await Get(w.Anna, "/entries/" + id)).Html);
        Assert.Equal(HttpStatusCode.NotFound, (await Press(w.Ben, remove)).Status);
        Assert.True(Saved((await Press(w.Anna, remove)).Status));
        Assert.Equal("note.txt", await Names(w, id));
        Assert.Equal(1, await Count(w, "select count(*) from files where id = $1 and deleted_at is not null", html.Id));
        Assert.Null(await hook.DescribeAsync(await CallerOf(w, w.Anna), html.Id.ToString("D"), Ct));
        var undo = "/entries/" + id + "/files/" + html.Id + "/undo";
        Assert.False(Saved((await Press(w.Ben, undo)).Status));
        Assert.True(Saved((await Press(w.Anna, undo)).Status));
        Assert.Equal("note.txt,page.html", await Names(w, id));

        // saving goes back to the calendar the person came from
        var request2 = new MultipartFormDataContent { { new StringContent(token), "_token" }, { new ByteArrayContent([1, 2, 3]), "files", "more.bin" } };
        var view = "/?view=week&date=" + PlanWorld.TodayLocal().ToString("yyyy-MM-dd");
        var posted = new HttpRequestMessage(HttpMethod.Post, "/entries/" + id + "/files?from=" + Uri.EscapeDataString(view)) { Content = request2 };
        posted.Headers.Add("Cookie", w.Anna.Cookie);
        posted.Headers.Add("Origin", TestApp.Origin);
        Assert.Equal(view, (await w.Anna.Http.SendAsync(posted)).Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task An_eleventh_file_and_a_too_large_one_are_refused_in_words()
    {
        await using var w = await PlanWorld.StartAsync();
        var id = await Add(w, w.Anna, "Dentist (example)");
        Assert.True(Saved((await Post(w.Anna, id, [.. Enumerable.Range(1, 10).Select(i => File($"f{i}.txt"))])).Status));
        var (status, html) = await Post(w.Anna, id, [File("eleventh.txt")]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Contains("Höchstens 10 Dateien je Termin.", html);
        Assert.Equal(10, (await Files(w, w.Anna, id)).Count);
        Assert.Equal(10, await Count(w, "select count(*) from files where deleted_at is null"));

        await w.App.Services.GetRequiredService<Base.Web.Settings.SettingsStore>().SetInstanceAsync("files.max_mb", "1", Ct);
        var other = await Add(w, w.Anna, "Second (example)");
        var (refused, said) = await Post(w.Anna, other, [File("small.txt"), ("big.bin", new byte[(1 << 20) + 1])]);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, refused);
        Assert.Contains("größer als erlaubt", said);
        Assert.Empty(await Files(w, w.Anna, other));
        Assert.Equal(10, await Count(w, "select count(*) from files where deleted_at is null"));
    }

    [Fact]
    public async Task A_deleted_entry_keeps_its_files_for_the_undo_and_loses_them_at_the_final_removal()
    {
        await using var w = await PlanWorld.StartAsync();
        var id = await Add(w, w.Anna, "Dentist (example)");
        Assert.True(Saved((await Post(w.Anna, id, [File("note.txt")])).Status));
        var file = (await Files(w, w.Anna, id))[0].Id;
        var disk = w.App.Services.GetRequiredService<FileDisk>();

        Ok(await w.Anna.Run(w.Svc<DeleteEntry>(), id));
        Assert.Equal(ErrorKind.NotFound, (await w.Anna.Run(w.Svc<ReadEntryFiles>(), id)).Error!.Kind);
        Assert.Equal(1, await Count(w, "select count(*) from files where id = $1 and deleted_at is null", file));
        Ok(await w.Anna.Run(w.Svc<UndoDelete>(), new UndoDeleteInput(id, null)));
        Assert.Equal("note.txt", await Names(w, id));

        Ok(await w.Anna.Run(w.Svc<DeleteEntry>(), id));
        await w.Db.Data.ExecAsync("delete from outbox", Ct);
        await w.Db.Data.ExecAsync("update entry set deleted_at = now() - interval '31 days' where id = $1", Ct, id);
        await Bin.PurgeAsync(w.Db.Data, "entry", DateTimeOffset.UtcNow, Ct);
        Assert.Equal(0, await Count(w, "select count(*) from entry_file"));
        Assert.Equal(1, await Count(w, "select count(*) from files where id = $1 and deleted_at is not null", file));
        // the 30 days are over: the next round removes row and bytes
        await new FilePurgeWorker(w.Db.Data, disk, [], TimeProvider.System, NullLogger<FilePurgeWorker>.Instance).RunOnceAsync(Ct);
        Assert.Equal(0, await Count(w, "select count(*) from files"));
        Assert.False(System.IO.File.Exists(disk.PathOf(file)));
    }

    [Fact]
    public async Task A_changed_date_and_both_sides_of_a_split_show_the_series_files()
    {
        await using var w = await PlanWorld.StartAsync();
        var id = await Add(w, w.Anna, "Choir (example)", "FREQ=DAILY");
        Assert.True(Saved((await Post(w.Anna, id, [File("songs.txt")])).Status));
        string Day(int d) => PlanWorld.TodayLocal().AddDays(d).ToString("yyyy-MM-dd");

        var one = Ok(await w.Anna.Run(w.Svc<MoveOccurrence>(), new MoveOccurrenceInput(new OccurrenceRef(id, Day(3)), new AddEntryInput("Choir later (example)", Iso(PlanWorld.At(3, 18)), Iso(PlanWorld.At(3, 19))))));
        Assert.Equal("songs.txt", await Names(w, one.Id));

        Ok(await w.Anna.Run(w.Svc<ChangeSeries>(), new SeriesChangeInput(id, "following", Values("Choir new (example)", 5, "FREQ=DAILY"), KeepRepeat: true, Day(5))));
        var next = await w.Db.Data.ScalarAsync<Guid>("select id from entry where title = 'Choir new (example)'", Ct);
        Assert.Equal("songs.txt", await Names(w, id));
        Assert.Equal("songs.txt", await Names(w, next));

        // taking it off one side leaves the others, and the stored file
        var file = (await Files(w, w.Anna, id))[0].Id;
        Ok(await w.Anna.Run(w.Svc<WriteEntryFiles>(), new EntryFilesChange(id, [file], [])));
        Assert.Equal("songs.txt", await Names(w, next));
        Assert.Equal(1, await Count(w, "select count(*) from files where id = $1 and deleted_at is null", file));
    }

    [Fact]
    public async Task Every_date_of_a_google_series_shows_its_files_also_when_only_read_and_the_holder_hands_them_on()
    {
        await using var w = await PlanWorld.StartAsync();
        var calendar = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family, ai_visibility) values ($1, $2, 'club@example.com', 'Club (example)', 'reader', false, true, false, 'all')", Ct, calendar, w.Anna.Id);
        async Task<Guid> Date(int day)
        {
            var date = Guid.CreateVersion7();
            await w.Db.Data.ExecAsync("insert into entry (id, user_id, calendar_id, google_event_id, origin, title, starts_at, ends_at, zone, readonly, g_series) values ($1, $2, $3, $4, 'google', 'Training (example)', $5, $6, 'Europe/Berlin', true, 'serie1')", Ct,
                date, w.Anna.Id, calendar, "serie1_" + day, PlanWorld.At(day, 18).ToUniversalTime(), PlanWorld.At(day, 19).ToUniversalTime());
            return date;
        }
        var first = await Date(1);
        var second = await Date(8);

        Assert.Contains("Anhang", (await Get(w.Anna, "/entries/" + first)).Html);
        Assert.True(Saved((await Post(w.Anna, first, [File("plan.txt")])).Status));
        Assert.Equal("plan.txt", await Names(w, second));

        await w.Db.Data.ExecAsync("delete from entry where id = $1", Ct, first);
        Assert.Equal("plan.txt", await Names(w, second));
        await w.Db.Data.ExecAsync("delete from entry where user_id = $1 and calendar_id = $2", Ct, w.Anna.Id, calendar);
        Assert.Equal(0, await Count(w, "select count(*) from entry_file"));
        Assert.Equal(1, await Count(w, "select count(*) from files where deleted_at is not null"));
    }

    [Fact]
    public async Task Attachments_never_leave_the_app()
    {
        await using var w = await PlanWorld.StartAsync();
        var id = await Add(w, w.Anna, "Dentist (example)");
        Assert.True(Saved((await Post(w.Anna, id, [File("secretfile.txt", "secretbytes")])).Status));

        var ics = Encoding.UTF8.GetString(Ok(await w.Anna.Run(w.Svc<ExportCalendar>(), new ExportInput(null, false, false, "Calendar"))).Data);
        Assert.Contains("Dentist (example)", ics);
        Assert.DoesNotContain("secret", ics);
        Assert.DoesNotContain("ATTACH", ics);

        var answers = new StringBuilder();
        answers.Append(JsonSerializer.Serialize(Ok(await w.Anna.Run(w.Svc<ReadEntry>(), id))));
        answers.Append(JsonSerializer.Serialize(Ok(await w.Anna.Run(w.Svc<ReadEntries>(), new EntryRange(Iso(PlanWorld.At(0, 0)), Iso(PlanWorld.At(3, 0)), "family")))));
        answers.Append(JsonSerializer.Serialize(Ok(await w.Anna.Run(w.Svc<SearchEntries>(), new EntrySearch("Dentist")))));
        answers.Append(JsonSerializer.Serialize(Ok(await w.Anna.Run(w.Svc<ReadChanges>(), new ChangesInput()))));
        Assert.Contains("Dentist", answers.ToString());
        Assert.DoesNotContain("secret", answers.ToString());

        // no tool is about files, and no tool's answer has a place for one
        var tools = typeof(ReadEntries).Assembly.GetTypes().Where(t => !t.IsAbstract && typeof(IService).IsAssignableFrom(t) && ToolMarks.IsTool(t)).ToList();
        var seen = new HashSet<Type>();
        bool Holds(Type t) => t == typeof(EntryFile) || seen.Add(t) && (t.IsGenericType && t.GetGenericArguments().Any(Holds) || t.Assembly == typeof(ReadEntries).Assembly && t.GetProperties().Any(p => Holds(p.PropertyType)));
        foreach (var tool in tools)
        {
            var service = tool;
            while (service is not null && !(service.IsGenericType && service.GetGenericTypeDefinition() == typeof(Service<,>))) service = service.BaseType;
            foreach (var part in service!.GetGenericArguments()) { seen.Clear(); Assert.False(Holds(part), tool.Name); }
        }
    }
}

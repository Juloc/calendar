using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web;
using Base.Web.Pages;
using Calendar.Files;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// Reading a calendar file into a calendar of the app, three steps on one address and without script (ARCHITECTURE.md 3.12): choose the file and the calendar; see what it holds (nothing is written); "Einlesen".
/// The file is read at the first post and not kept: what waits for the second post is the parsed entries (<see cref="ImportDrafts"/>), named by a token in the form. "Einlesen" runs on its own (<see cref="ImportRunner"/>): while it
/// does, this address shows how far it is, for whoever opens it.
/// </summary>
[Page("/settings/calendar-import", "entries.write", MaxBody = IcsImport.MaxBytes + 64 * 1024)]
[Budget(Calls = 2, Trips = 8)]          // the calendars, then the file read and compared (the writing of "Einlesen" is one call for every 250 entries)
public sealed class CalendarImportPage(ReadCalendars read, PreviewImport preview, ImportRunner runner, IClientReader clients, ImportDrafts drafts, JobRuns jobs, TextCatalog texts) : Page
{
    private const string Here = "/settings/calendar-import";

    private TextSet _texts = TextSet.Empty;
    private IReadOnlyList<CalendarDto> _targets = [];
    private ImportPreview? _preview;
    private ImportProgress? _done;
    private string? _error;
    private string _calendar = "";
    private StepJobView? _running;
    private long _job;
    private ImportRunner.Work? _broken;
    private string? _again;          // the token of a preview that was not started because something else runs

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        var calendars = await c.Run(read, new None());
        if (!calendars.Ok) { c.Fail(calendars.Error!); return; }
        _targets = calendars.Value.Where(x => x.IsOwn).ToList();          // only calendars the app made, never one read from Google
        if (!HttpMethods.IsGet(c.Request.Method) || runner.Import(c.Caller!.UserId) is not { } work) return;
        if (work.Running) await ShowRunningAsync(work, c.Ct);
        else if (c.Query("job") == work.Job.ToString(CultureInfo.InvariantCulture)) Show(work);
    }

    /// <summary>A finished import: its result, or, when it did not reach the end of the file, how far it came and why.</summary>
    private void Show(ImportRunner.Work work)
    {
        if (work.Why is not null || work.Result is null or { Stopped: true }) _broken = work;
        else _done = work.Result;
    }

    private async Task ShowRunningAsync(ImportRunner.Work work, CancellationToken ct)
    {
        if (await jobs.ReadViewAsync(work.Job, ct) is not { } found) return;
        (_running, _job) = (found.View, work.Job);
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        await Load(c);
        switch (form.Get("do"))
        {
            case "cancel":
                drafts.Drop(c.Caller!.UserId);
                return PageResult.Redirect(Here);
            case "apply":
            {
                var (work, refused) = await runner.StartImportAsync(c.Caller!, clients.Read(c.Request.HttpContext), drafts, form.Get("token"), DateWords.Plain(_texts, "files.job_import"));
                if (work is null)
                {
                    _error = refused;
                    if (refused != "files.gone") _again = form.Get("token");
                    return PageResult.Render();
                }
                // a short import is answered with its result; a long one (and a second tap) goes to the page that shows how far it is
                await Task.WhenAny(work.Task, Task.Delay(TimeSpan.FromSeconds(3), c.Ct));
                if (work.Running) return PageResult.Redirect(Here + "?job=" + work.Job.ToString(CultureInfo.InvariantCulture));
                Show(work);
                return PageResult.Render();
            }
            default:
            {
                _calendar = form.Get("calendar");
                if (!Guid.TryParse(_calendar, out var target)) { _error = "files.no_calendar"; return PageResult.Render(); }
                var file = c.Request.HasFormContentType ? c.Request.Form.Files.GetFile("file") : null;
                if (file is null || file.Length == 0) { _error = "files.no_file"; return PageResult.Render(); }
                if (file.Length > IcsImport.MaxBytes) { _error = "err.calendar.import_too_large"; return PageResult.Render(); }
                var bytes = new byte[file.Length];
                await using (var stream = file.OpenReadStream()) await stream.ReadExactlyAsync(bytes, c.Ct);
                var made = await c.Run(preview, new PreviewImportInput(target, bytes, DateWords.Plain(_texts, "files.untitled")));
                if (made.Ok) _preview = made.Value;
                else if (made.Error!.Kind == ErrorKind.Invalid) _error = "err." + made.Error.Code;
                else return PageResult.Fail(made.Error);
                return PageResult.Render();
            }
        }
    }

    private static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
    private string Say(string key, params (string Name, string Value)[] values) => DateWords.Say(_texts, key, values);

    public override void Define(PageBody page)
    {
        page.Title("files.import_title").Back("/settings/google").Layout("columns");
        if (_running is { } running) { page.Add(new JobPanel(running, "/settings/calendar-import/progress?job=" + _job.ToString(CultureInfo.InvariantCulture)) { StepPrefix = "files.step." }); return; }
        if (_done is { } done) { Result(page, done); return; }
        if (_broken is { } broken) { Broken(page, broken); return; }
        if (_again is { } token)
        {
            // the preview is kept: pressing again later reads it in
            page.Add(new Card("files.choose_card", new El(Tag.Div, new Notice("warn", new T(_error!)),
                new Form(Here, new HiddenField("do", "apply"), new HiddenField("token", token), new Button("files.read_in", ButtonKind.Primary) { IconName = Ic.Check, Wide = true })).Class("stack")));
            return;
        }
        if (_preview is { } p) { Preview(page, p); return; }
        if (_targets.Count == 0) { page.Add(new EmptyState(Ic.Calendar, "files.no_target_title", "files.no_target_text")); return; }
        var choices = _targets.Select(x => new Choice(x.Id.ToString("D"), "", Text: x.Summary)).ToArray();
        var body = new List<IComponent>(2);
        if (_error is { } error) body.Add(new Notice("warn", new T(error)));
        body.Add(new Form(Here,
            new HiddenField("do", "preview"),
            FilePick.Field("file", "files.file", multiple: false, accept: ".ics,text/calendar"),
            new Muted("files.file_hint"),
            new FormSelect("calendar", "files.target", Form, choices, _calendar.Length > 0 ? _calendar : choices[0].Value),
            new Button("files.look", ButtonKind.Primary) { IconName = Ic.Eye, Wide = true }) { Multipart = true });
        page.Add(new Card("files.choose_card", new El(Tag.Div, [.. body]).Class("stack")));
    }

    private void Preview(PageBody page, ImportPreview p)
    {
        var zone = Days.Zone(p.Zone);
        string Day(DateTimeOffset at) => DateWords.Long(_texts, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime));
        var rows = new List<IComponent>(6) { Row(Ic.Calendar, Say("files.p_entries", ("n", N(p.Entries)), ("calendar", p.Calendar)), p.From is { } from && p.To is { } to ? Say("files.p_range", ("a", Day(from)), ("b", Day(to))) : null) };
        if (p.Series > 0) rows.Add(Row(Ic.Refresh, Say("files.p_series", ("n", N(p.Series))), null));
        rows.Add(Row(Ic.Plus, Say("files.p_new", ("n", N(p.New))), null));
        if (p.Same > 0) rows.Add(Row(Ic.Check, Say("files.p_same", ("n", N(p.Same))), null));
        if (p.Back > 0) rows.Add(Row(Ic.Reply, Say("files.p_back", ("n", N(p.Back))), DateWords.Plain(_texts, "files.p_back_sub")));
        if (p.Update > 0) rows.Add(Row(Ic.Edit, Say("files.p_update", ("n", N(p.Update))), null));
        if (p.Removed > 0) rows.Add(Row(Ic.Trash, Say("files.p_removed", ("n", N(p.Removed))), DateWords.Plain(_texts, "files.p_removed_sub")));
        if (p.Kept > 0) rows.Add(Row(Ic.User, Say("files.p_kept", ("n", N(p.Kept))), DateWords.Plain(_texts, "files.p_kept_sub")));
        // two cards: what would be read in with its buttons, and beside it (below it on a phone) what is left out
        var body = new List<IComponent>(8) { new RowList(rows) };
        if (p.Shortened > 0) body.Add(new Muted(new Say(DateWords.Form("files.shortened", p.Shortened), ("n", N(p.Shortened)))));
        if (p.RemindersDropped > 0) body.Add(new Muted(new Say(DateWords.Form("files.reminders_dropped", p.RemindersDropped), ("n", N(p.RemindersDropped)))));
        if (p.New + p.Update + p.Removed + p.Back > 0)
        {
            body.Add(new Muted("files.google_later"));
            body.Add(new Form(Here, new HiddenField("do", "apply"), new HiddenField("token", p.Token), new Button("files.read_in", ButtonKind.Primary) { IconName = Ic.Check, Wide = true }));
        }
        else body.Add(new Notice("info", new T("files.nothing")));
        body.Add(new Form(Here, new HiddenField("do", "cancel"), new Button("common.cancel", ButtonKind.Quiet) { IconName = Ic.X, Wide = true }));
        page.Add(new Card("files.preview_card", new El(Tag.Div, [.. body]).Class("stack")));
        var left = new List<IComponent>(2);
        if (p.Rejected.Count > 0) left.Add(new RowList(p.Rejected.Select(r => (IComponent)Row(Ic.Alert, Reason(r), r.Titles.Count > 0 ? string.Join(", ", r.Titles) : null)).ToList()));
        left.Add(new Muted("files.never"));
        page.Add(new Card("files.rejected_card", new El(Tag.Div, [.. left]).Class("stack")));
    }

    /// <summary>"Not finished: 500 of 5000", why, and what to do. Nothing that looks like a result.</summary>
    private void Broken(PageBody page, ImportRunner.Work work)
    {
        var stopped = work.Result is { Stopped: true } && work.Why is null;
        var head = stopped ? DateWords.Plain(_texts, "files.broken_undone") : work.Done == 0 ? DateWords.Plain(_texts, "files.broken_none")
            : Say("files.broken_part", ("done", work.Done.ToString(CultureInfo.InvariantCulture)), ("total", work.Total.ToString(CultureInfo.InvariantCulture)));
        var body = new List<IComponent>(4) { new Notice("warn", new El(Tag.B, new Text(head)), new Text(" "), new Text(stopped ? "" : DateWords.Plain(_texts, work.Why ?? "files.why.error"))) };
        if (!stopped) body.Add(new Muted(work.Done == 0 ? "files.broken_again" : "files.broken_do"));
        var rows = new List<IComponent>(2) { new ListRow(new Lead(Ic.Plus), new T("files.import_title"), new T("files.import_sub"), [new Icon(Ic.Right, "chev")]) { Href = Here } };
        if (work.Done > 0 || stopped) rows.Add(new ListRow(new Lead(Ic.Activity), new T("files.to_changes"), new T("files.to_changes_sub"), [new Icon(Ic.Right, "chev")]) { Href = "/changes" });
        body.Add(new RowList(rows));
        page.Add(new Card("files.broken_card", new El(Tag.Div, [.. body]).Class("stack")));
    }

    private string Reason(ImportRejected r) => N(r.Count) + " × " + DateWords.Plain(_texts, _texts.Has("files.reason." + r.Reason) ? "files.reason." + r.Reason : "files.reason.unreadable_other");

    private static ListRow Row(string icon, string title, string? sub) => new(new Lead(icon), new Text(title), sub is null ? null : new Text(sub));

    private void Result(PageBody page, ImportProgress done)
    {
        var rows = new List<IComponent>(4) { Row(Ic.Plus, Say("files.r_new", ("n", N(done.Created))), null) };
        if (done.Back > 0) rows.Add(Row(Ic.Reply, Say("files.r_back", ("n", N(done.Back))), null));
        if (done.Updated > 0) rows.Add(Row(Ic.Edit, Say("files.r_updated", ("n", N(done.Updated))), null));
        if (done.Same > 0) rows.Add(Row(Ic.Check, Say("files.r_same", ("n", N(done.Same))), null));
        if (done.Removed > 0) rows.Add(Row(Ic.Trash, Say("files.r_removed", ("n", N(done.Removed))), null));
        if (done.Kept > 0) rows.Add(Row(Ic.User, Say("files.r_kept", ("n", N(done.Kept))), null));
        var body = new List<IComponent>(3) { new RowList(rows) };
        if (done.Created + done.Updated + done.Removed + done.Back > 0)
        {
            body.Add(new Muted("files.google_later"));
            body.Add(new RowList([new ListRow(new Lead(Ic.Activity), new T("files.to_changes"), new T("files.to_changes_sub"), [new Icon(Ic.Right, "chev")]) { Href = "/changes" }]));
        }
        page.Add(new Card("files.done_card", new El(Tag.Div, [.. body]).Class("stack")));
    }
}

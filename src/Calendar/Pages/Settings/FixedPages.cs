using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Components;
using Calendar.Fixed;
using Calendar.Services;

namespace Calendar.Pages;

// The pages of the fixed dates (the approved mock live/calendar/fixed.html): subscription links (waste collection, holidays) and birthdays. They are read and shown on the Day and Week page and never copied to Google. A link is a secret: only its host
// is shown. The person is the caller and the services name the owner in every statement (DATA-03), so another person's link or birthday is "not found" (a page never says that it exists).

/// <summary>The second line of a link: its host, how many dates it gives and when it was read.</summary>
internal sealed class SourceLine(SourceView s) : IComponent
{
    public void Write(ref Html h)
    {
        if (s.Host.Length > 0) { h.Text(s.Host); h.Text(" · "); }
        h.T(DateWords.Form("fixed.entries", s.Entries), ("n", s.Entries));
        if (s.FetchedAt is { } at) { h.Text(" · "); new SayAt("fixed.fetched", "when", at).Write(ref h); }
    }
}

/// <summary>"The link cannot be reached." for the code a failed read left on a link; a code this version has no text for is written as it is.</summary>
internal static class FixedWords
{
    /// <summary>A refused add: at its field when the service names one, else on top of the form.</summary>
    public static PageResult Again(Error e) => e.Fields is { Count: > 0 } ? PageResult.From(e) : PageResult.Again(e);

    public static string Failure(TextSet set, string code) =>
        set.Has("err." + code) ? DateWords.Plain(set, "err." + code) : set.Has("err.fixed." + code) ? DateWords.Plain(set, "err.fixed." + code) : code;

    /// <summary>"12. Dec." or "9. Dec. 1948": the day of a birthday, with the year when it is known.</summary>
    public static string Birthday(TextSet set, BirthdayRow b)
    {
        var day = DateWords.Short(set, new DateOnly(2000, b.Month, b.Day));            // 2000 is a leap year: 29 February is a day
        return b.Year is { } y ? DateWords.Say(set, "fixed.birthday_year", ("day", day), ("y", y.ToString(CultureInfo.InvariantCulture))) : day;
    }
}

/// <summary>
/// The Fixed dates page: the links with how each read lately (read it again, remove it) and the birthdays (remove one), side by side on a wide screen. "Add a link" and "Add a birthday" are the page's actions and open their form as a dialog
/// (<see cref="FixedLinkNewPage"/>, <see cref="FixedBirthdayNewPage"/>). Not here: a birthday is changed by removing and adding it again.
/// </summary>
// BUDGET (PERF-02): two reads (the links, the birthdays). The links' store opens a connection of its own, so the page declares what it asks for.
[Page("/settings/fixed", "fixed.read")]
[Budget(Calls = 2, Trips = 5)]
public sealed class FixedPage(ReadFixedSources readSources, ReadFixedBirthdays readBirthdays, TextCatalog texts) : Page
{
    private const int MaxBirthdayRows = 100;      // PERF-02: the page stays under 100 kB; the service allows 500 birthdays, the rest is counted, not drawn

    private TextSet _texts = TextSet.Empty;
    private IReadOnlyList<SourceView> _sources = [];
    private IReadOnlyList<BirthdayRow> _birthdays = [];
    private bool _canWrite;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canWrite = c.Allows("fixed.write");
        var sources = await c.Run(readSources, new None());
        if (!sources.Ok) { c.Fail(sources.Error!); return; }
        _sources = sources.Value;
        var birthdays = await c.Run(readBirthdays, new None());
        if (!birthdays.Ok) { c.Fail(birthdays.Error!); return; }
        _birthdays = birthdays.Value;
    }

    public override void Define(PageBody page)
    {
        page.Title("fixed.page").Back("/settings").Layout("columns");          // short: it stands whole in a phone's bar beside its two keys
        if (_canWrite)
            page.Add(new ActionBar(null, null,
                new LinkButton(FixedLinkNewPage.Address, "fixed.add", ButtonKind.Primary) { IconName = Ic.Plus, Dialog = true },
                new LinkButton(FixedBirthdayNewPage.Address, "bd.add", ButtonKind.Quiet) { IconName = Ic.Calendar, Dialog = true }));
        page.Add(Links());
        page.Add(Birthdays());
    }

    private IComponent Links()
    {
        var rows = new List<IComponent>(_sources.Count);
        foreach (var s in _sources)
        {
            var id = s.Id.ToString("D");
            var failed = s.Error is { Length: > 0 };
            // no tile before a link that reads well: then its name and both keys stand on one line at 375 px
            IComponent[] end = _canWrite
                ? [new PostButton("/settings/fixed/links/" + id + "/refresh", "fixed.refresh") { Kind = ButtonKind.Quiet, IconOnly = true, IconName = Ic.Refresh },
                   new LinkButton("/settings/fixed/links/" + id + "/delete", "common.delete", ButtonKind.Danger) { IconName = Ic.Trash, IconOnly = true, Mini = true, Dialog = true }]
                : [];
            rows.Add(new ListRow(failed ? new Lead(Ic.Alert, "d") : null, new Text(s.Title), new SourceLine(s), end) { Danger = failed, Extra = failed ? [new RowNote(new Text(FixedWords.Failure(_texts, s.Error!)))] : null });
        }
        return new Card("fixed.title", rows.Count == 0 ? new EmptyState(Ic.Calendar, "fixed.empty_title", "fixed.empty") : new RowList(rows));
    }

    /// <summary>Low rows with every second one tinted, so a long list stays readable: the name, its day at the end of the row.</summary>
    private IComponent Birthdays()
    {
        var parts = new List<IComponent>(3);
        if (_birthdays.Count == 0) parts.Add(new EmptyState(Ic.Calendar, "bd.empty_title", "bd.empty"));
        else
            parts.Add(new RowList(_birthdays.Take(MaxBirthdayRows).Select(b => (IComponent)new ListRow(null, new Text(b.Name), null,
                _canWrite
                    ? [new Text(FixedWords.Birthday(_texts, b)), new LinkButton("/settings/fixed/birthdays/" + b.Id.ToString("D") + "/delete", "common.delete", ButtonKind.Danger) { IconName = Ic.Trash, IconOnly = true, Mini = true, Dialog = true }]
                    : [new Text(FixedWords.Birthday(_texts, b))])))
            { Variant = ListVariant.Dense });
        if (_birthdays.Count > MaxBirthdayRows) parts.Add(new Muted(new Say(DateWords.Form("bd.more", _birthdays.Count - MaxBirthdayRows), ("n", (_birthdays.Count - MaxBirthdayRows).ToString(CultureInfo.InvariantCulture)))));
        return new Card("bd.title", [.. parts]) { Id = "birthdays" };
    }
}

/// <summary>"Add a link" as a dialog page. Adding tries the link first (the service says why one does not give a calendar), a wrong field is named in the dialog (FORM-02).</summary>
// BUDGET (PERF-02): the service of adding a link works through a store of the fixed package with a connection of its own.
[Page(Address, "fixed.write")]
[Budget(Calls = 2, Trips = 5)]
public sealed class FixedLinkNewPage(AddFixedSource add) : Page
{
    public const string Address = "/settings/fixed/links/new";

    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var added = await c.Run(add, new SourceInput(form.Get("title"), form.Get("url")));
        return added.Ok ? PageResult.Redirect("/settings/fixed", "fixed.added") : FixedWords.Again(added.Error!);
    }

    public override void Define(PageBody page) =>
        page.Title("fixed.new_link").AddDialog(new FormDialog<None>("fixed.new_link", Address, "/settings/fixed", default, _ =>
            [new FormControl("title", "fixed.field.title", Form, maxLength: 100).Required().Hints("off"),
             new FormControl("url", "fixed.field.url", Form, maxLength: 2000).Required().Hint("fixed.field.url_hint").Placeholder("fixed.url_placeholder").Hints("off", "url")])
        { FormId = "fixed-link", SubmitKey = "fixed.add_button", SubmitIcon = Ic.Plus });
}

/// <summary>"Add a birthday" as a dialog page.</summary>
// BUDGET (PERF-02): as <see cref="FixedLinkNewPage"/>.
[Page(Address, "fixed.write")]
[Budget(Calls = 2, Trips = 5)]
public sealed class FixedBirthdayNewPage(AddFixedBirthday add) : Page
{
    public const string Address = "/settings/fixed/birthdays/new";

    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var v = new Validator();
        int? day = Int(v, form, "day"), month = Int(v, form, "month"), year = Int(v, form, "year", optional: true);
        if (v.Error is { } bad) return PageResult.From(bad);
        var added = await c.Run(add, new BirthdayInput(form.Get("name"), month, day, year));
        return added.Ok ? PageResult.Redirect("/settings/fixed#birthdays", "bd.saved") : FixedWords.Again(added.Error!);
    }

    private static int? Int(Validator v, FormData form, string field, bool optional = false)
    {
        var text = form.Get(field).Trim();
        if (text.Length == 0)
        {
            if (!optional) v.Fail(field, Validator.Required);
            return null;
        }
        if (int.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n)) return n;
        v.Fail(field, Validator.NotValid);
        return null;
    }

    public override void Define(PageBody page) =>
        page.Title("bd.new").AddDialog(new FormDialog<None>("bd.new", Address, "/settings/fixed#birthdays", default, _ =>
            [new FormControl("name", "bd.name", Form, maxLength: 100).Required().Hints("off"),
             new FieldPair(
                 new FormControl("day", "bd.day", Form, ControlKind.Number).Required().Range("1", "31").Hints(null, "numeric"),
                 new FormControl("month", "bd.month", Form, ControlKind.Number).Required().Range("1", "12").Hints(null, "numeric")),
             new FormControl("year", "bd.year", Form, ControlKind.Number).Range("1900", "2100").Hint("bd.year_hint").Hints(null, "numeric")])
        { FormId = "fixed-birthday" });
}

/// <summary>The question before a link is removed (its dates disappear with it, nothing else is changed). "Cancel" leads back to the list.</summary>
[Page("/settings/fixed/links/{id:guid}/delete", "fixed.write")]
public sealed class FixedLinkDeletePage(ReadFixedSources read, DeleteFixedSource delete) : Page
{
    private SourceView _source = default!;

    public override async ValueTask Load(PageContext c)
    {
        var sources = await c.Run(read, new None());
        if (!sources.Ok) { c.Fail(sources.Error!); return; }
        var id = c.RouteGuid("id") ?? Guid.Empty;
        if (sources.Value.FirstOrDefault(x => x.Id == id) is not { } found) { c.Fail(Error.NotFound()); return; }
        _source = found;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(delete, c.RouteGuid("id") ?? Guid.Empty);
        return result.Ok ? PageResult.Redirect("/settings/fixed", "fixed.removed") : PageResult.From(result.Error!);       // a link of another person is "not found"
    }

    public override void Define(PageBody page) =>
        page.Title("fixed.remove_title").AddDialog(new Confirm("fixed.remove_named", "fixed.remove_text", "title", _source.Title, "common.delete", "/settings/fixed/links/" + _source.Id.ToString("D") + "/delete", "/settings/fixed") { IconName = Ic.Trash, TitleValues = [("title", _source.Title)] });
}

/// <summary>Reads a link again now (the service allows one read in thirty seconds); goes back to the list. A failure stays on the link and is shown there.</summary>
// BUDGET (PERF-02): the read calls the link's address; the service is an Execute that works through the store of the fixed package.
[Page("/settings/fixed/links/{id:guid}/refresh", "fixed.write", PostOnly = true, MaxBody = 4096)]
public sealed class FixedLinkRefreshPage(RefreshFixedSource refresh) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(refresh, c.RouteGuid("id") ?? Guid.Empty);
        return result.Ok ? PageResult.Redirect("/settings/fixed", "fixed.refreshed") : result.Error!.Kind == ErrorKind.TooMany ? PageResult.Redirect("/settings/fixed", "fixed.wait") : PageResult.From(result.Error!);
    }
}

/// <summary>The question before a birthday is removed. "Cancel" leads back to the list.</summary>
[Page("/settings/fixed/birthdays/{id:guid}/delete", "fixed.write")]
public sealed class FixedBirthdayDeletePage(ReadFixedBirthdays read, DeleteFixedBirthday delete) : Page
{
    private BirthdayRow _birthday = default!;

    public override async ValueTask Load(PageContext c)
    {
        var all = await c.Run(read, new None());
        if (!all.Ok) { c.Fail(all.Error!); return; }
        var id = c.RouteGuid("id") ?? Guid.Empty;
        if (all.Value.FirstOrDefault(x => x.Id == id) is not { } found) { c.Fail(Error.NotFound()); return; }
        _birthday = found;
    }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var result = await c.Run(delete, c.RouteGuid("id") ?? Guid.Empty);
        return result.Ok ? PageResult.Redirect("/settings/fixed#birthdays", "bd.deleted") : PageResult.From(result.Error!);
    }

    public override void Define(PageBody page) =>
        page.Title("fixed.birthday_remove_title").AddDialog(new Confirm("fixed.birthday_remove_named", "fixed.birthday_remove_text", "name", _birthday.Name, "common.delete", "/settings/fixed/birthdays/" + _birthday.Id.ToString("D") + "/delete", "/settings/fixed#birthdays") { IconName = Ic.Trash, TitleValues = [("name", _birthday.Name)] });
}

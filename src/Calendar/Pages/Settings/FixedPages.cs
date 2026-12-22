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
        h.Text(s.Host); h.Text(" · ");
        h.T("fixed.entries", ("n", s.Entries));
        if (s.FetchedAt is { } at) { h.Text(" · "); new SayAt("fixed.fetched", "when", at).Write(ref h); }
    }
}

/// <summary>"The link cannot be reached." for the code a failed read left on a link; a code this version has no text for is written as it is.</summary>
internal static class FixedWords
{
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
/// The Fixed dates page: the links with how each read lately (read it again, remove it), the form for a new link, the birthdays (remove one) and the form for a new birthday. Both forms post to this page; the hidden <c>_form</c> field says which one
/// was sent, so a wrong field is named in its own form (FORM-02). Adding a link tries it first (the service says why one does not give a calendar). Not here: a birthday is changed by removing and adding it again.
/// </summary>
// BUDGET (PERF-02): two reads (the links, the birthdays). The links' store opens a connection of its own, and the services of adding a link or a birthday work through stores of the fixed package (package 3), so the page declares what it asks for.
[Page("/settings/fixed", "fixed.read")]
[Budget(Calls = 2, Trips = 5)]
public sealed class FixedPage(ReadFixedSources readSources, ReadFixedBirthdays readBirthdays, AddFixedSource addSource, AddFixedBirthday addBirthday, TextCatalog texts) : Page
{
    private const string LinkForm = "fixed-link", BirthdayForm = "fixed-birthday";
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

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        if (form.Get(StateField) == BirthdayForm)
        {
            var v = new Validator();
            int? day = Int(v, form, "day"), month = Int(v, form, "month"), year = Int(v, form, "year", optional: true);
            if (v.Error is { } bad) return PageResult.From(bad);
            var added = await c.Run(addBirthday, new BirthdayInput(form.Get("name"), month, day, year));
            if (!added.Ok) return Again(added.Error!);
            return PageResult.Redirect("/settings/fixed#birthdays", "bd.saved");
        }
        var link = await c.Run(addSource, new SourceInput(form.Get("title"), form.Get("url")));
        if (!link.Ok) return Again(link.Error!);
        return PageResult.Redirect("/settings/fixed", "fixed.added");
    }

    private const string StateField = FormState.FormField;

    private static PageResult Again(Error e) => e.Fields is { Count: > 0 } ? PageResult.From(e) : PageResult.Again(e);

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

    public override void Define(PageBody page)
    {
        page.Title("fixed.page_title").Back("/settings").Layout("columns");
        page.Add(Links());
        if (_canWrite) page.Add(NewLink());
        page.Add(Birthdays());
        if (_canWrite) page.Add(NewBirthday());
    }

    private IComponent Links()
    {
        var rows = new List<IComponent>(_sources.Count + 1);
        foreach (var s in _sources)
        {
            var id = s.Id.ToString("D");
            var failed = s.Error is { Length: > 0 };
            IComponent[] end = _canWrite
                ? [new PostButton("/settings/fixed/links/" + id + "/refresh", "fixed.refresh") { Kind = ButtonKind.Quiet, IconOnly = true, IconName = Ic.Refresh },
                   new LinkButton("/settings/fixed/links/" + id + "/delete", "common.delete", ButtonKind.QuietDanger) { IconName = Ic.Trash, IconOnly = true, Mini = true }]
                : [];
            rows.Add(new ListRow(new Lead(failed ? Ic.Alert : Ic.Calendar, failed ? "d" : null), new Text(s.Title), new SourceLine(s), end) { Danger = failed, Extra = failed ? [new RowNote(new Text(FixedWords.Failure(_texts, s.Error!)))] : null });
        }
        if (_canWrite) rows.Add(new AddRow("#new-link", "fixed.add"));
        return new Card("fixed.title", new Muted("fixed.intro"), rows.Count == 0 ? new EmptyState(Ic.Calendar, "fixed.empty_title", "fixed.empty") : new RowList(rows));
    }

    private IComponent NewLink() =>
        new Card("fixed.new_link",
            new Form("/settings/fixed",
                new FormControl("title", "fixed.field.title", Form, maxLength: 100).Required().Hints("off"),
                new FormControl("url", "fixed.field.url", Form, maxLength: 2000).Required().Hint("fixed.field.url_hint").Placeholder("fixed.url_placeholder").Hints("off", "url"),
                new Button("fixed.add_button", ButtonKind.Primary) { IconName = Ic.Plus, Wide = true }) { Id = LinkForm }) { Id = "new-link" };

    private IComponent Birthdays()
    {
        var rows = new List<IComponent>(_birthdays.Count + 1);
        foreach (var b in _birthdays.Take(MaxBirthdayRows))
            rows.Add(new ListRow(new Lead(Ic.Calendar), new Text(b.Name), new Text(FixedWords.Birthday(_texts, b)),
                _canWrite ? [new LinkButton("/settings/fixed/birthdays/" + b.Id.ToString("D") + "/delete", "common.delete", ButtonKind.QuietDanger) { IconName = Ic.Trash, IconOnly = true, Mini = true }] : []));
        if (_birthdays.Count > MaxBirthdayRows) rows.Add(new ListRow(null, new Say("bd.more", ("n", (_birthdays.Count - MaxBirthdayRows).ToString(CultureInfo.InvariantCulture))), null));
        if (_canWrite) rows.Add(new AddRow("#new-birthday", "bd.add"));
        return new Card("bd.title", new Muted("bd.intro"), rows.Count == 0 ? new EmptyState(Ic.Calendar, "bd.empty_title", "bd.empty") : new RowList(rows)) { Id = "birthdays" };
    }

    private IComponent NewBirthday() =>
        new Card("bd.new",
            new Form("/settings/fixed",
                new FormControl("name", "bd.name", Form, maxLength: 100).Required().Hints("off"),
                new El(Tag.Div,
                    new FormControl("day", "bd.day", Form, ControlKind.Number).Required().Range("1", "31").Hints(null, "numeric"),
                    new FormControl("month", "bd.month", Form, ControlKind.Number).Required().Range("1", "12").Hints(null, "numeric"),
                    new FormControl("year", "bd.year", Form, ControlKind.Number).Range("1900", "2100").Hint("bd.year_hint").Hints(null, "numeric")).Class("cluster"),
                new Button("common.save", ButtonKind.Primary) { IconName = Ic.Check, Wide = true }) { Id = BirthdayForm }) { Id = "new-birthday" };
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

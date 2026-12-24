using Base.Ui;
using Calendar.Search;

namespace Calendar.Pages;

/// <summary>
/// The search of the calendar as a page (<c>/search?q=</c>), a GET form that works without script (PAGE-01). The calendar has no desk of its own, so base's search panel is not there: this page shows base's search field and its normal lists with what the
/// calendar's search source finds.
/// </summary>
// BUDGET (PERF-02): the search reads through the services of the app in a scope of its own (the same road as the desk's search), so the page itself asks for nothing.
[Page("/search", "entries.read")]
public sealed class SearchPage(CalendarSearchSource source) : Page
{
    public const int PerGroup = 20, MaxQuery = 100, MaxPage = 100;

    private string _query = "";
    private int _page = 1;
    private CalendarHits _hits = CalendarHits.None;

    public override async ValueTask Load(PageContext c)
    {
        _query = (c.Query("q") ?? "").Trim();
        if (_query.Length > MaxQuery) _query = _query[..MaxQuery];
        _page = int.TryParse(c.Query("page"), out var page) ? Math.Clamp(page, 1, MaxPage) : 1;
        if (_query.Length > 0 && c.Caller is { } caller) _hits = await source.FindAsync(caller, _query, PerGroup, default, (_page - 1) * PerGroup);
    }

    public override void Define(PageBody page)
    {
        page.Title("search.title");
        page.Add(new SearchField("/search", _query) { Focus = _query.Length == 0 });
        if (_query.Length == 0) return;
        if (_hits.Entries.Count + _hits.Routines.Count + _hits.Birthdays.Count == 0) { page.Add(new EmptyState(Ic.Search, "search.nothing")); return; }
        // the entries take the width, routines and birthdays stand beside them (below them on a narrow screen)
        var main = new List<IComponent>(2);
        var side = new List<IComponent>(2);
        if (_hits.Entries.Count > 0) main.Add(Entries());
        if (_hits.Routines.Count > 0) side.Add(Group("search.routines", _hits.Routines));
        if (_hits.Birthdays.Count > 0) side.Add(Group("search.birthdays", _hits.Birthdays));
        if (main.Count == 0) (main, side) = ([side[0]], side.GetRange(1, side.Count - 1));
        if (side.Count == 0) foreach (var part in main) page.Add(part);
        else page.Add(new MainSide([.. main], [.. side]));
    }

    private IComponent Entries()
    {
        var rows = _hits.Entries.Select((h, i) => new Hit(h, _hits.EntryCats[i])).ToList();
        var table = new Table<Hit>(rows,
            [
                new Column<Hit>("search.col.title", static (ref Html h, Hit row) => { new TintDot(row.Cat).Write(ref h); h.Gap(); h.Text(row.Found.Title); }) { Link = static (ref Html h, Hit row) => h.Set(Attr.Href, row.Found.Href) },
                new Column<Hit>("search.col.when", static (ref Html h, Hit row) => h.Text(row.Found.Sub ?? "")),
            ], "search.nothing")
        {
            Explorer = true, LabelKey = "search.entries",
            // endless: base's pager asks the next page and adds its rows to this table
            Foot = _hits.More && _page < MaxPage ? new Pager("/search?q=" + Uri.EscapeDataString(_query) + "&page=" + (_page + 1)) : null,
        };
        return new El(Tag.Div, new BlockTitle(new T("search.entries")), table).Class("stack");
    }

    private sealed record Hit(SearchHit Found, int Cat);

    private static IComponent Group(string key, IReadOnlyList<SearchHit> hits) =>
        new El(Tag.Div, new BlockTitle(new T(key)), new Card(null, new RowList(hits.Select(h => (IComponent)new ListRow(new Lead(h.Icon ?? Ic.Calendar), new Text(h.Title), h.Sub is { } sub ? new Text(sub) : null) { Href = h.Href })))).Class("stack");
}

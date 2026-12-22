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
    public const int PerGroup = 20, MaxQuery = 100;

    private string _query = "";
    private CalendarHits _hits = CalendarHits.None;

    public override async ValueTask Load(PageContext c)
    {
        _query = (c.Query("q") ?? "").Trim();
        if (_query.Length > MaxQuery) _query = _query[..MaxQuery];
        if (_query.Length > 0 && c.Caller is { } caller) _hits = await source.FindAsync(caller, _query, PerGroup, default);
    }

    public override void Define(PageBody page)
    {
        page.Title("search.title").HeadUnseen().Layout("narrow stack");
        page.Add(new SearchField("/search", _query) { Focus = _query.Length == 0 });
        if (_query.Length == 0) return;
        if (_hits.Entries.Count + _hits.Routines.Count + _hits.Birthdays.Count == 0) { page.Add(new EmptyState(Ic.Search, "search.nothing")); return; }
        Group(page, "search.entries", _hits.Entries, _hits.EntryCats);
        Group(page, "search.routines", _hits.Routines);
        Group(page, "search.birthdays", _hits.Birthdays);
    }

    private static void Group(PageBody page, string key, IReadOnlyList<SearchHit> hits, IReadOnlyList<int>? cats = null)
    {
        if (hits.Count > 0) page.Add(new Card(key, new RowList(hits.Select((h, i) => (IComponent)new ListRow(cats is null ? new Lead(h.Icon ?? Ic.Calendar) : new TintDot(cats[i]), new Text(h.Title), h.Sub is { } sub ? new Text(sub) : null) { Href = h.Href }))));
    }
}

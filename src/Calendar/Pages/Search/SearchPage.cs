using Base.Ui;
using Calendar.Search;

namespace Calendar.Pages;

/// <summary>
/// The search of the calendar as a page (<c>/search?q=</c>), a GET form that works without script (PAGE-01). The calendar has no desk of its own, so base's search panel is not there: this page shows base's search field and results with what the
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
        page.Title("search.title").Layout("narrow stack");
        page.Add(new SearchField("/search", _query) { Focus = _query.Length == 0 });
        var groups = new List<SearchGroup>();
        void Group(string id, string key, IReadOnlyList<SearchHit> hits) { if (hits.Count > 0) groups.Add(new SearchGroup(id, key, hits)); }
        Group("routines", "search.routines", _hits.Routines);
        Group("birthdays", "search.birthdays", _hits.Birthdays);
        Group("entries", "search.entries", _hits.Entries);
        page.Add(new SearchResults(_query, groups));
    }
}

using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Components;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;
using Calendar.TodoLine;

namespace Calendar.Pages;

/// <summary>
/// The month (the approved mockup of 2026-12-11): seven columns, every entry a coloured chip with its title (cut with an ellipsis, also on a phone), "+n" when a day has more, today marked, and a day is a link to the Day page. The month is
/// <c>?m=YYYY-MM</c>; the arrows and "Today" in the heading move it. Only the days of the month show chips. The person is the caller (DATA-03).
/// </summary>
// BUDGET (PERF-02): two reads (the person's day window, the entries of the month); the entries read marks the Google connection as in use through the store's connection (the same reason as the Day page).
[Page("/month", "entries.read")]
[Budget(Calls = 2, Trips = 6)]
public sealed class MonthPage(ReadPlanSettings readSettings, ReadEntries readEntries, TextCatalog texts, TimeProvider clock) : Page
{
    private TextSet _texts = TextSet.Empty;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private DateOnly _today, _first, _last;
    private bool _canAdd, _family, _noFamily;
    private Func<string, bool> _allows = static _ => false;
    private List<ScheduleDay> _shown = [];

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canAdd = c.Allows("entries.write");
        _allows = c.Allows;
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _zone = Days.Zone(settings.Value.Zone);
        _today = Days.Today(clock, _zone);
        (_first, _last) = ViewKit.MonthOf(ParseMonth(c.Query("m")) ?? Days.Parse(c.Query("day")) ?? _today);

        _family = c.QueryFlag("family") == true;
        var view = await c.Run(readEntries, new EntryRange(Days.Start(_first, _zone).ToString("o"), Days.Start(_last.AddDays(1), _zone).ToString("o"), _family ? "family" : null) { Todo = new TodoSpan(_first, _last.AddDays(1)) });
        if (!view.Ok) { c.Fail(view.Error!); return; }
        _noFamily = _family && view.Value.Family.Count == 0;
        _shown = ScheduleDays.Group([.. view.Value.Mine, .. view.Value.Family], _first, _last.Day, _zone, view.Value.Todo);
    }

    /// <summary>The first day of a month of the address (<c>2026-12</c>); null for anything else and for a year outside 2001 to 2099.</summary>
    internal static DateOnly? ParseMonth(string? text) => Days.Parse(text + "-01");

    private string Address(DateOnly day, bool? family = null) => "/month?m=" + day.ToString("yyyy-MM", CultureInfo.InvariantCulture) + ViewKit.FamilyQuery(family ?? _family, false);

    public override void Define(PageBody page)
    {
        page.TitleOf(ViewKit.MonthYear(_texts, _first));
        page.TopBarSlot(new MenuDrawer(_allows, "/month"));
        page.Action(new LinkButton(Address(_first.AddMonths(-1)), "month.prev", ButtonKind.Quiet) { IconName = Ic.Left, IconOnly = true })
            .Action(new LinkButton("/month" + ViewKit.FamilyQuery(_family, true), "day.today", ButtonKind.Outline))
            .Action(new LinkButton(Address(_first.AddMonths(1)), "month.next", ButtonKind.Quiet) { IconName = Ic.Right, IconOnly = true });

        ViewKit.AddFamily(page, Address(_first, !_family), _family, _noFamily);
        var byDay = new Dictionary<DateOnly, ScheduleDay>(_shown.Count);
        foreach (var d in _shown) byDay[d.Day] = d;
        var lead = (Days.Weekday(_first) - 1);
        var start = _first.AddDays(-lead);
        var weeks = (lead + _last.Day + 6) / 7;
        var cells = new List<MonthCell>(weeks * 7);
        for (var i = 0; i < weeks * 7; i++)
        {
            var day = start.AddDays(i);
            var inMonth = day >= _first && day <= _last;
            var chips = new List<ChipItem>();
            var more = 0;
            if (inMonth && byDay.TryGetValue(day, out var held))
            {
                // To-Do's items first, then the entries; the cell is a link already, so a chip has none of its own
                var all = new List<ChipItem>(held.Items.Count + (held.Todo?.Count ?? 0));
                foreach (var due in held.Todo ?? []) all.Add(ViewKit.TodoChip(due, false) with { Href = null });
                foreach (var item in held.Items) all.Add(ViewKit.Chip(_texts, item, false) with { Href = null });
                var (shown, rest) = ScheduleDays.Cut(all.Count);
                chips.AddRange(all.Take(shown));
                more = rest;
            }
            cells.Add(new MonthCell(day, inMonth, day == _today, "/day?day=" + Days.Iso(day) + ViewKit.FamilyQuery(_family, false), chips, more));
        }
        page.Add(new MonthChips("month.label", cells));
        if (_canAdd) page.Add(new AddFab(FromView.Add("/entries/new?day=" + Days.Iso(_today >= _first && _today <= _last ? _today : _first), "/month?day=" + Days.Iso(_first) + ViewKit.FamilyQuery(_family, false))));
    }
}

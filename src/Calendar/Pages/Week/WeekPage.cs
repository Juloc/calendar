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
/// The Week page (the approved mockup of 2026-12-11): the week as a grid of blocks, a column for each day, with the titles on the blocks. Below 600 px it is three days (the shown day and the two after it), from 600 px seven (the week of the shown day);
/// both are written and the style shows one of them (<c>WeekPage.css</c>), so there is no script (PAGE-01). The hints of the week, the all-day things as chips and the one choice "Show the family" (a link that toggles it) stand above the grid. The
/// arrows and "Today" in the heading move by three days on a phone and by a week on a wide screen. The person is the caller; the services read only their own rows (DATA-03).
/// </summary>
// BUDGET (PERF-02): four reads (the day window, the week's entries, the hints, the notices); the hints read through the planner's own connection and the entries read marks the Google connection as in use through the store's connection,
// so the page declares what it asks for, with the numbers the budget test holds (the same reason as the Day page).
[Page("/week", "entries.read")]
[Budget(Calls = 4, Trips = 12)]
public sealed class WeekPage(ReadPlanSettings readSettings, ReadEntries readEntries, ReadHints readHints, ReadNotices readNotices, TextCatalog texts, TimeProvider clock) : Page
{
    private const int MaxNotices = 5, MaxHints = 6;

    private TextSet _texts = TextSet.Empty;
    private PlanSettings _settings = PlanSettingsStore.Defaults;
    private TimeZoneInfo _zone = TimeZoneInfo.Utc;
    private DateOnly _today, _day, _monday;
    private bool _family, _canAdd, _noFamily;
    private Func<string, bool> _allows = static _ => false;
    private string _here = "/week";
    private IReadOnlyList<EntryDto> _entries = [];
    private IReadOnlyList<TodoDue> _todo = [];
    private IReadOnlyList<HintDto> _hints = [];
    private readonly List<(Guid Id, string Kind, string Title)> _notices = [];
    private int? _now;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canAdd = c.Allows("entries.write");
        _allows = c.Allows;
        _here = c.Here;
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        _settings = settings.Value;
        _zone = Days.Zone(_settings.Zone);
        _today = Days.Today(clock, _zone);
        _day = Days.Parse(c.Query("day")) ?? _today;
        _monday = Days.Monday(_day);
        _family = c.QueryFlag("family") == true;
        _now = Days.Now(_today, _today, clock.GetUtcNow(), _zone);

        // the week of the shown day, and the three days of a phone from it (they may reach into the next week)
        var last = _monday.AddDays(7) > _day.AddDays(3) ? _monday.AddDays(7) : _day.AddDays(3);
        var range = new EntryRange(Days.Start(_monday, _zone).ToString("o"), Days.Start(last, _zone).ToString("o"), _family ? "family" : null) { Todo = new TodoSpan(_monday, last) };
        var view = await c.Run(readEntries, range);
        if (!view.Ok) { c.Fail(view.Error!); return; }
        _entries = [.. view.Value.Mine, .. view.Value.Family];
        _noFamily = _family && view.Value.Family.Count == 0;
        _todo = view.Value.Todo;

        // the hints and the notices are a help: when one fails the page shows the week without it
        if ((await c.Run(readHints, new HintRange(Days.Iso(_monday), Days.Iso(_monday.AddDays(6))))) is { Ok: true } hints) _hints = hints.Value.Warnings;
        if ((await c.Run(readNotices, new None())) is { Ok: true } notices)
            foreach (var n in notices.Value)
                if (_texts.Has("notice." + n.Kind)) _notices.Add((n.Id, n.Kind, n.Lost.ValueKind == System.Text.Json.JsonValueKind.Object && n.Lost.TryGetProperty("title", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString()! : ""));
    }

    /// <summary>The address of a week of this page (the family choice travels with it); <paramref name="day"/> is any day of it.</summary>
    private string Week(DateOnly day, bool family) => "/week?day=" + Days.Iso(day) + (family ? "&family=1" : "");

    private string From => "/week?day=" + Days.Iso(_day);

    private const int PhoneDays = 3;

    public override void Define(PageBody page)
    {
        page.TitleOf(ViewKit.MonthYear(_texts, _day));
        page.TopBarSlot(new MenuDrawer(_allows, "/week"));
        // a phone moves by its three days, a wide screen by a week: both pairs are links, the style shows one pair
        page.Action(Only("v-phone", new LinkButton(Week(_day.AddDays(-PhoneDays), _family), "day.prev", ButtonKind.Quiet) { IconName = Ic.Left, IconOnly = true }))
            .Action(Only("v-wide", new LinkButton(Week(_day.AddDays(-7), _family), "week.prev", ButtonKind.Quiet) { IconName = Ic.Left, IconOnly = true }))
            .Action(new LinkButton(_family ? "/week?family=1" : "/week", "day.today", ButtonKind.Outline))
            .Action(Only("v-phone", new LinkButton(Week(_day.AddDays(PhoneDays), _family), "day.next", ButtonKind.Quiet) { IconName = Ic.Right, IconOnly = true }))
            .Action(Only("v-wide", new LinkButton(Week(_day.AddDays(7), _family), "week.next", ButtonKind.Quiet) { IconName = Ic.Right, IconOnly = true }));

        var week = new List<DateOnly>(7);
        for (var i = 0; i < 7; i++) week.Add(_monday.AddDays(i));
        var phone = new List<DateOnly>(PhoneDays);
        for (var i = 0; i < PhoneDays; i++) phone.Add(_day.AddDays(i));
        var placed = new Dictionary<DateOnly, List<Placed>>(10);
        foreach (var d in week.Concat(phone)) if (!placed.ContainsKey(d)) placed[d] = Rail.Timed(_entries, d, _zone);

        page.Add(new El(Tag.Div, new FamilyToggle(Week(_day, !_family), _family)).Class("cluster"));
        if (_noFamily) page.Add(new Muted("week.family_none"));      // F29: pressing "show family" must say something when nothing comes
        foreach (var hint in _hints.Take(MaxHints))
        {
            var prefix = Days.Parse(hint.Day) is { } d ? DateWords.WeekdayShort(_texts, d) + " · " : "";
            page.Add(new Notice("warn", new Text(prefix), new HintLine(hint)));
        }
        if (_hints.Count > MaxHints) page.Add(new Muted(new Say("hint.more", ("n", (_hints.Count - MaxHints).ToString(CultureInfo.InvariantCulture)))));
        foreach (var (id, kind, title) in _notices.Take(MaxNotices))
            page.Add(new Notice("warn", new Say("notice." + kind, ("title", title)),
                new El(Tag.Div, new PostButton("/notices/" + id.ToString("D") + "/seen", "notice.ok") { Mini = true, Fields = [("next", _here)] }).Class("cluster")));
        if (_notices.Count > MaxNotices) page.Add(new Muted(new Say("notice.more", ("n", (_notices.Count - MaxNotices).ToString(System.Globalization.CultureInfo.InvariantCulture)))));

        var (from, to) = Rail.Window(_settings.DayStart, _settings.DayEnd, placed.Values.SelectMany(p => p));
        page.Add(Variant("v-wide", week, placed, from, to, DateWords.WeekRange(_texts, _monday), "week.grid"));
        page.Add(Variant("v-phone", phone, placed, from, to, DateWords.Short(_texts, phone[0]) + " – " + DateWords.Short(_texts, phone[^1]), "week.grid"));
        if (_canAdd) page.Add(new AddFab(FromView.Add("/entries/new?day=" + Days.Iso(week.Contains(_today) ? _today : _monday), From)));
    }

    private static IComponent Only(string cls, IComponent part) => new El(Tag.Span, part).Class(cls);

    /// <summary>One form of the week (three days or seven): the all-day things of its days above a grid of blocks, in a card.</summary>
    private IComponent Variant(string cls, List<DateOnly> days, Dictionary<DateOnly, List<Placed>> placed, int from, int to, string heading, string labelKey)
    {
        // STOPGAP until base fixes: no all-day row in WeekGrid (see Components/Stopgaps.cs): the all-day things stand above the grid, each with its day in front
        var chips = new List<AllDayItem>();
        foreach (var d in days)
        {
            foreach (var due in _todo.Where(t => t.Day == d)) chips.Add(DayPage.ToAllDay(due, DateWords.WeekdayShort(_texts, d) + " · "));
            foreach (var e in Rail.AllDay(_entries, d, _zone))
                chips.Add(new AllDayItem(DateWords.WeekdayShort(_texts, d) + " · " + Rail.Title(_texts, e), Rail.Cat(e), e.Mine ? Rail.Href(e, From) : null));
        }
        var heads = new List<DayHead>(days.Count);
        var blocks = new List<(int Day, TimeBlock Block)>();
        for (var i = 0; i < days.Count; i++)
        {
            heads.Add(new DayHead(Days.Weekday(days[i]), days[i].Day, days[i] == _today));
            foreach (var p in placed[days[i]]) blocks.Add((i, Rail.Block(_texts, p, From)));
        }
        return new El(Tag.Section,
            new El(Tag.H2, new Text(heading)).Class("ct"),
            new AllDayChips(chips),
            new WeekGrid(labelKey, heads, blocks) { FromHour = from, ToHour = to, Now = days.Contains(_today) ? _now : null }).Class("card").Class("pad").Class("stack").Class("wk-card").Class(cls);
    }
}

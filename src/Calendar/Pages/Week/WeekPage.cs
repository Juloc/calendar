using System.Globalization;
using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Components;
using Calendar.Entries;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>
/// The Week page (the approved mock <c>live/calendar/week.html</c>): the seven days as a strip, the hints of the week with the day in front, the all-day things as chips, the choice "Show family" (a get form, so it works without script),
/// and the week as a grid of blocks, a column for each day. Moving between weeks is the arrows and "Today" in the heading; a day of the strip leads to its Day page. The person is the caller; the services read only their own rows (DATA-03).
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
    private bool _family, _canAdd, _canPlan;
    private string _here = "/week";
    private IReadOnlyList<EntryDto> _entries = [];
    private IReadOnlyList<HintDto> _hints = [];
    private readonly List<(Guid Id, string Kind, string Title)> _notices = [];
    private int? _now;

    public override async ValueTask Load(PageContext c)
    {
        _texts = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        _canAdd = c.Allows("entries.write");
        _canPlan = c.Allows("plans.write");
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

        var range = new EntryRange(Days.Start(_monday, _zone).ToString("o"), Days.Start(_monday.AddDays(7), _zone).ToString("o"), _family ? "family" : null);
        var view = await c.Run(readEntries, range);
        if (!view.Ok) { c.Fail(view.Error!); return; }
        _entries = [.. view.Value.Mine, .. view.Value.Family];

        // the hints and the notices are a help: when one fails the page shows the week without it
        if ((await c.Run(readHints, new HintRange(Days.Iso(_monday), Days.Iso(_monday.AddDays(6))))) is { Ok: true } hints) _hints = hints.Value.Warnings;
        if ((await c.Run(readNotices, new None())) is { Ok: true } notices)
            foreach (var n in notices.Value)
                if (_texts.Has("notice." + n.Kind)) _notices.Add((n.Id, n.Kind, n.Lost.ValueKind == System.Text.Json.JsonValueKind.Object && n.Lost.TryGetProperty("title", out var t) && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString()! : ""));
    }

    /// <summary>The address of a week of this page (the family choice travels with it); <paramref name="day"/> is any day of it.</summary>
    private string Week(DateOnly day) => "/week?day=" + Days.Iso(day) + (_family ? "&family=1" : "");

    private string DayAddress(DateOnly day) => "/?day=" + Days.Iso(day) + (_family ? "&family=1" : "");

    public override void Define(PageBody page)
    {
        page.TitleOf(DateWords.Say(_texts, "week.page_title", ("d", DateWords.Short(_texts, _monday))));
        page.Action(new LinkButton(Week(_monday.AddDays(-7)), "week.prev", ButtonKind.Quiet) { IconName = Ic.Left, IconOnly = true })
            .Action(new LinkButton(_family ? "/week?family=1" : "/week", "day.today", ButtonKind.Outline))
            .Action(new LinkButton(Week(_monday.AddDays(7)), "week.next", ButtonKind.Quiet) { IconName = Ic.Right, IconOnly = true });

        var days = new List<DateOnly>(7);
        for (var i = 0; i < 7; i++) days.Add(_monday.AddDays(i));
        var placed = new List<Placed>[7];
        for (var i = 0; i < 7; i++) placed[i] = Rail.Timed(_entries, days[i], _zone);

        page.Add(Strip(days, placed));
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

        // STOPGAP until base fixes: no all-day row in WeekGrid (see Components/Stopgaps.cs): the all-day things stand above the grid, each with its day in front
        var chips = new List<AllDayItem>();
        foreach (var d in days)
            foreach (var e in Rail.AllDay(_entries, d, _zone))
                chips.Add(new AllDayItem(DateWords.WeekdayShort(_texts, d) + " · " + Rail.Title(_texts, e), Rail.Cat(e), e.Mine ? Rail.Href(e) : null));
        page.Add(new AllDayChips(chips));

        page.Add(new Form("/week", new HiddenField("day", Days.Iso(_day)), new FormSwitch("family", "week.family", Form, _family, "week.family_hint"), new Button("week.apply", ButtonKind.Outline)) { Get = true, Layout = "stack" });

        var (from, to) = Rail.Window(_settings.DayStart, _settings.DayEnd, placed.SelectMany(p => p));
        var heads = new List<DayHead>(7);
        var blocks = new List<(int Day, TimeBlock Block)>();
        for (var i = 0; i < 7; i++)
        {
            heads.Add(new DayHead(Days.Weekday(days[i]), days[i].Day, days[i] == _today));
            foreach (var p in placed[i]) blocks.Add((i, Rail.Block(_texts, p)));
        }
        page.Add(new El(Tag.Section,
            new El(Tag.H2, new Text(DateWords.WeekRange(_texts, _monday))).Class("ct"),
            new WeekGrid("week.grid", heads, blocks) { FromHour = from, ToHour = to, Now = days.Contains(_today) ? _now : null }).Class("card").Class("pad").Class("stack"));

        // STOPGAP until base fixes: WeekGrid hides the titles of its blocks below 600 px (see Components/Stopgaps.cs)
        var agenda = new List<AgendaDay>(7);
        for (var i = 0; i < 7; i++)
        {
            var rows = new List<AgendaRow>(placed[i].Count);
            foreach (var p in placed[i]) rows.Add(new AgendaRow(TimeGrid.Range(p.Start, p.Minutes), Rail.Title(_texts, p.Entry), Rail.Cat(p.Entry), p.Entry.Mine ? Rail.Href(p.Entry) : null));
            agenda.Add(new AgendaDay(DateWords.WeekdayShort(_texts, days[i]), DayAddress(days[i]), rows));
        }
        page.Add(new WeekAgenda("week.agenda", agenda));

        var actions = new List<IComponent>(2);
        if (_canAdd) actions.Add(new LinkButton("/entries/new?day=" + Days.Iso(days.Contains(_today) ? _today : _monday), "day.add", ButtonKind.Primary) { IconName = Ic.Plus });
        if (_canPlan) actions.Add(new PostButton("/plan/now", "day.plan_now") { Kind = ButtonKind.Outline, Mini = false, IconName = Ic.Refresh, Fields = [("next", _here)] });
        if (actions.Count > 0) page.Add(new ActionBar(null, null, [.. actions]));
    }

    private IComponent Strip(List<DateOnly> days, List<Placed>[] placed)
    {
        var strip = new StripDay[7];
        for (var i = 0; i < 7; i++)
        {
            var due = 0;
            foreach (var p in placed[i]) if (p.Entry.Origin == "task" && p.Entry.State != "skipped") due++;
            strip[i] = new StripDay(new DayHead(Days.Weekday(days[i]), days[i].Day, days[i] == _today), due, days[i] == _today, DayAddress(days[i]));
        }
        return new WeekStrip("day.strip", strip);
    }
}

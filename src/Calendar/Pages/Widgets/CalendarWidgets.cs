using System.Globalization;
using Base.Accounts;
using Base.Core;
using Base.Service;
using Base.Ui;
using Base.Web;
using Base.Web.Desk;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>The widgets the app declares (<c>BaseAppOptions.Widgets</c>, SHELL-04): "Today" (2x1), "Next appointment" (1x1) and "Day plan" (2x2).</summary>
public static class CalendarWidgetList
{
    public static readonly WidgetInfo[] All =
    [
        new("today", new Localized("Today", "Heute"), [WidgetSize.Wide], "/widgets/today", "entries.read"),
        new("next", new Localized("Next appointment", "Nächster Termin"), [WidgetSize.Small], "/widgets/next", "entries.read"),
        new("plan", new Localized("Day plan", "Tagesplan"), [WidgetSize.Large], "/widgets/plan", "entries.read"),
    ];
}

/// <summary>
/// What the three widgets share: the person's own entries of a few days in their time zone (their own calendar and the ones they read, never the family's), read as the person who looks, and whether the Google connection was lost
/// (the widget then says so; the entries shown are the last ones the app knows). Cancelled and skipped entries are not listed.
/// </summary>
public abstract class CalendarWidget(ReadPlanSettings readSettings, ReadEntries readEntries, ReadOutsideAccounts readGoogle, TextCatalog texts, TimeProvider clock) : Widget
{
    protected TextSet Words { get; private set; } = TextSet.Empty;
    protected TimeZoneInfo Zone { get; private set; } = TimeZoneInfo.Utc;
    protected DateTimeOffset Now { get; private set; }
    protected DateOnly Day { get; private set; }
    protected IReadOnlyList<EntryDto> Entries { get; private set; } = [];
    protected bool Disconnected { get; private set; }

    /// <summary>Of several accounts: the address of the one that is disconnected, so it is never read as "everything is lost".</summary>
    private string? _which;

    /// <summary>How many days from today the widget reads.</summary>
    protected virtual int DaysAhead => 1;

    protected override async ValueTask LoadData(PageContext c)
    {
        Words = texts.For(c.Caller?.Language, c.Request.Headers.AcceptLanguage);
        var settings = await c.Run(readSettings, new None());
        if (!settings.Ok) { c.Fail(settings.Error!); return; }
        Zone = Days.Zone(settings.Value.Zone);
        Now = clock.GetUtcNow();
        Day = Days.Today(clock, Zone);
        var view = await c.Run(readEntries, new EntryRange(Days.Start(Day, Zone).ToString("o"), Days.Start(Day.AddDays(DaysAhead), Zone).ToString("o")));
        if (!view.Ok) { c.Fail(view.Error!); return; }
        Entries = [.. view.Value.Mine.Where(e => !e.Hidden && e.State is "planned" or "done").OrderBy(e => e.Start).ThenByDescending(e => e.AllDay).ThenBy(e => e.Title, StringComparer.Ordinal)];
        var google = await c.Run(readGoogle, new OutsideProviderInput(GoogleProvider.Name));
        var lost = google.Ok ? google.Value.Accounts.FirstOrDefault(a => a.State == "needs_reconnect") : null;
        Disconnected = lost is not null;
        _which = google is { Ok: true } && google.Value.Accounts.Count > 1 ? lost?.Label : null;
    }

    protected string Clock(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, Zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    protected string Title(EntryDto e) => Rail.Plain(Words, e);

    protected bool Running(EntryDto e) => !e.AllDay && e.State != "done" && e.Start <= Now && Now < e.End;

    protected IComponent Head() => new El(Tag.Div, new El(Tag.Strong, new Text(DateWords.Long(Words, Day))));

    protected IComponent? Lost() => !Disconnected ? null : _which is { } account ? new Muted(new Say("widget.google_lost_account", ("account", account))) : new Muted("widget.google_lost");

    protected static IComponent Box(params IComponent?[] parts) => new El(Tag.Div, [.. parts.OfType<IComponent>()]).Class("stack");

    protected IComponent Empty(string titleKey) => new EmptyState(Ic.Calendar, titleKey) { Compact = true };
}

/// <summary>"Today" (2x1): the date and the next entries of today that are not over yet, all-day first.</summary>
[Part("/widgets/today", "entries.read")]
[Budget(Calls = 4, Trips = 12)]
public sealed class TodayWidget(ReadPlanSettings s, ReadEntries e, ReadOutsideAccounts g, TextCatalog t, TimeProvider clock) : CalendarWidget(s, e, g, t, clock)
{
    public override string? TitleKey => "widget.today";
    protected override IReadOnlyList<string> Sizes => [WidgetSize.Wide];

    protected override IComponent Content(string size)
    {
        var open = Entries.Where(x => x.State != "done" && x.End > Now).OrderByDescending(x => x.AllDay).ThenBy(x => x.Start).ToList();
        // two rows when the line about the lost connection needs its place
        var shown = open.Take(Disconnected ? 2 : 3).ToList();
        IComponent body = shown.Count == 0 ? Empty(Entries.Count == 0 ? "widget.nothing" : "widget.done")
            : new RowList(shown.Select(x => (IComponent)new ListRow(new TintDot(Rail.Cat(x)), new Text(Title(x)), null, new Text(x.AllDay ? DateWords.Plain(Words, "day.all_day") : Clock(x.Start))))) { Variant = ListVariant.Dense };
        return Box(Head(), Lost(), body);
    }
}

/// <summary>"Next appointment" (1x1): the next timed appointment of the coming two weeks (not the planner's blocks), its time and in how long it starts.</summary>
[Part("/widgets/next", "entries.read")]
[Budget(Calls = 4, Trips = 12)]
public sealed class NextWidget(ReadPlanSettings s, ReadEntries e, ReadOutsideAccounts g, TextCatalog t, TimeProvider clock) : CalendarWidget(s, e, g, t, clock)
{
    public override string? TitleKey => "widget.next";
    protected override int DaysAhead => 14;
    protected override IReadOnlyList<string> Sizes => [WidgetSize.Small];

    protected override IComponent Content(string size)
    {
        var next = Entries.FirstOrDefault(x => !x.AllDay && x.Origin is not ("routine" or "task") && x.State == "planned" && x.Start > Now);
        if (next is null) return Box(Lost(), Empty("widget.no_next"));
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(next.Start, Zone).DateTime);
        return Box(Lost(), new WidgetNumber(new Text(Clock(next.Start)), new Text(Title(next))), new Muted(new Text(In(next.Start, day))));
    }

    private string In(DateTimeOffset start, DateOnly day)
    {
        var minutes = (int)Math.Ceiling((start - Now).TotalMinutes);
        static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
        if (day == Day) return minutes < 60 ? DateWords.Say(Words, "widget.in_min", ("n", N(minutes)))
            : DateWords.Say(Words, "widget.in_hours", ("h", N(minutes / 60)), ("m", N(minutes % 60)));
        var days = day.DayNumber - Day.DayNumber;
        return days == 1 ? DateWords.Plain(Words, "widget.tomorrow") : DateWords.Say(Words, "widget.in_days", ("n", N(days)));
    }
}

/// <summary>"Day plan" (2x2): today as a short list; what is done has a mark, what runs now says so. When the day is longer than the tile it starts just before now and says how many more there are.</summary>
[Part("/widgets/plan", "entries.read")]
[Budget(Calls = 4, Trips = 12)]
public sealed class PlanWidget(ReadPlanSettings s, ReadEntries e, ReadOutsideAccounts g, TextCatalog t, TimeProvider clock) : CalendarWidget(s, e, g, t, clock)
{
    private const int Rows = 7;

    public override string? TitleKey => "widget.plan";
    protected override IReadOnlyList<string> Sizes => [WidgetSize.Large];

    protected override IComponent Content(string size)
    {
        var all = Entries.OrderByDescending(x => x.AllDay).ThenBy(x => x.Start).ToList();
        if (all.Count == 0) return Box(Head(), Lost(), Empty("widget.nothing"));
        var rows = Disconnected ? Rows - 1 : Rows;
        // the window of rows: it starts one before the first entry that is not over, and never leaves empty room at the end
        var first = all.FindIndex(x => !x.AllDay && x.State != "done" && x.End > Now);
        var from = all.Count <= rows ? 0 : Math.Clamp((first < 0 ? all.Count : first) - 1, 0, all.Count - rows);
        var shown = all.Skip(from).Take(rows).ToList();
        var list = new RowList(shown.Select(x => (IComponent)new ListRow(new TintDot(Rail.Cat(x)), new Text((x.State == "done" ? "✓ " : "") + Title(x)), null,
            Running(x) ? new Badge("widget.running", "ok") : new Text(x.AllDay ? DateWords.Plain(Words, "day.all_day") : Clock(x.Start))))) { Variant = ListVariant.Dense };
        var more = all.Count - shown.Count;
        return Box(Head(), Lost(), list, more > 0 ? new Muted(new Say("widget.more", ("n", more.ToString(CultureInfo.InvariantCulture)))) : null);
    }
}

using System.Globalization;
using Base.Ui;

namespace Calendar.Pages;

/// <summary>The views of the calendar page, in the order of the view menu. <c>ThreeDay</c> is the days view: its address stays <c>view=3day</c>, the number of days is the person's choice.</summary>
public enum CalView { Day, ThreeDay, Week, Month, Year, Agenda }

/// <summary>
/// The address of the calendar page and what follows from it, as pure code: <c>/?view=week&amp;date=2026-12-21</c> (and <c>n</c>, the days of the overview, and <c>family=1</c>). A wrong value falls back to its default, never an error.
/// </summary>
public static class CalendarViews
{
    /// <summary>The days a first look of the overview holds, and the step of "load more" up to <see cref="MaxDays"/> (the entries service reads at most 42 days).</summary>
    public const int Step = 14, MaxDays = 42;

    private static readonly string[] Names = ["day", "3day", "week", "month", "year", "agenda"];

    public static string Name(CalView view) => Names[(int)view];

    public static CalView Parse(string? text) => Array.IndexOf(Names, text) is var i and >= 0 ? (CalView)i : CalView.Day;

    /// <summary>The number of days of the overview: whole steps, inside the limits.</summary>
    public static int Days(string? text) => int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? Math.Clamp(n / Step * Step, Step, MaxDays) : Step;

    /// <remarks><paramref name="chosen"/> is the entry the overview shows beside its list (<c>sel</c>, and <c>on</c> for a date of a series).</remarks>
    public static string Url(CalView view, DateOnly date, bool family = false, int days = Step, Guid? chosen = null, DateOnly? on = null) =>
        "/?view=" + Name(view) + "&date=" + Pages.Days.Iso(date)
        + (view == CalView.Agenda && days > Step ? "&n=" + days.ToString(CultureInfo.InvariantCulture) : "")
        + (family ? "&family=1" : "")
        + (view == CalView.Agenda && chosen is { } id ? "&sel=" + id.ToString("D") + (on is { } d ? "&on=" + Pages.Days.Iso(d) : "") : "");

    /// <summary>The first day and the day after the last day that the view reads. <paramref name="span"/> is the number of days of the days view; without the weekend the week ends after Friday.</summary>
    public static (DateOnly From, DateOnly To) Range(CalView view, DateOnly date, int days = Step, int span = 3, bool weekend = true) => view switch
    {
        CalView.Day => (date, date.AddDays(1)),
        CalView.ThreeDay => (date, date.AddDays(span)),
        CalView.Week => (Pages.Days.Monday(date), Pages.Days.Monday(date).AddDays(weekend ? 7 : 5)),
        CalView.Month => Weeks(date),
        CalView.Year => (new DateOnly(date.Year, 1, 1), new DateOnly(date.Year + 1, 1, 1)),
        _ => (date, date.AddDays(days)),
    };

    // the month's grid shows whole weeks, with the days of the neighbouring months
    private static (DateOnly From, DateOnly To) Weeks(DateOnly date)
    {
        var (from, to) = MonthGrid.Weeks(Period.Of(PeriodKind.Month, date));
        return (from, to.AddDays(1));
    }

    /// <summary>The date one step before (<paramref name="direction"/> -1) or after (+1): a day, the days of the days view, a week, a month, a year, two weeks. Stays inside the years the pages take (2001 to 2099).</summary>
    public static DateOnly Move(CalView view, DateOnly date, int direction, int span = 3)
    {
        var next = view switch
        {
            CalView.Day => date.AddDays(direction),
            CalView.ThreeDay => date.AddDays(span * direction),
            CalView.Week => date.AddDays(7 * direction),
            CalView.Month => date.AddMonths(direction),
            CalView.Year => date.AddYears(direction),
            _ => date.AddDays(Step * direction),
        };
        return next.Year is >= 2001 and <= 2099 ? next : date;
    }

    /// <summary>The date in the bar, in Google's wording for the view; <paramref name="phone"/> is the short form.</summary>
    public static string Label(TextSet set, CalView view, DateOnly date, bool phone, int span = 3, bool weekend = true)
    {
        switch (view)
        {
            case CalView.Day:
                return DateWords.Say(set, phone ? "cal.day_short" : "cal.day", ("wd", DateWords.Plain(set, (phone ? "fmt.weekday." : "date.wd.") + Pages.Days.Weekday(date))), ("d", N(date.Day)),
                    ("month", Month(set, date, phone)), ("y", N(date.Year)));
            case CalView.ThreeDay:
                return Span(set, date, date.AddDays(span - 1), phone);
            case CalView.Week:
                var monday = Pages.Days.Monday(date);
                // a phone's bar has room for the week's number only; the grid under it names the days
                if (phone) return DateWords.Say(set, "cal.kw", ("n", N(DateWords.WeekNumber(monday))));
                var week = Span(set, monday, monday.AddDays(weekend ? 6 : 4), phone);
                return week + " · " + DateWords.Say(set, "cal.kw", ("n", N(DateWords.WeekNumber(monday))));
            case CalView.Year:
                return N(date.Year);
            default:
                return DateWords.Say(set, "cal.month_year", ("month", Month(set, date, phone)), ("y", N(date.Year)));
        }
    }

    private static string Span(TextSet set, DateOnly a, DateOnly b, bool phone)
    {
        var key = phone ? "_short" : "";
        if (a.Month == b.Month)
            return DateWords.Say(set, "cal.span" + key, ("a", N(a.Day)), ("b", N(b.Day)), ("month", Month(set, b, phone)), ("y", N(b.Year)));
        // two months do not fit a phone's one line in words: "31.12.–2.1."
        if (phone) return Digits(a) + "–" + Digits(b);
        string Digits(DateOnly d) => DateWords.Say(set, "cal.date_digits", ("d", N(d.Day)), ("m", N(d.Month)));
        string One(DateOnly d) => DateWords.Say(set, "cal.date", ("d", N(d.Day)), ("month", Month(set, d, false)), ("y", N(d.Year)));
        return One(a) + " – " + One(b);
    }

    private static string Month(TextSet set, DateOnly d, bool phone) => DateWords.Plain(set, (phone ? "fmt.month." : "date.month.") + d.Month);

    private static string N(int n) => n.ToString(CultureInfo.InvariantCulture);
}

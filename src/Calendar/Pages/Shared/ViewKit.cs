using Base.Ui;
using Calendar.Components;
using Calendar.Entries;
using Calendar.TodoLine;

namespace Calendar.Pages;

/// <summary>What the schedule and the month pages share: an entry of a day as a coloured chip, and the page title of a month.</summary>
internal static class ViewKit
{
    /// <summary>"Title · 9:00" for a timed entry, the title alone for an all-day one; the colour is the entry's, it leads to its page when the person may open it.</summary>
    public static ChipItem Chip(TextSet set, ScheduleItem item, bool withTime, string? from = null)
    {
        var title = Rail.Title(set, item.Entry);
        return new ChipItem(withTime && !item.AllDay ? title + " · " + ScheduleDays.Clock(item.Start) : title, Rail.Cat(item.Entry), item.Entry.Mine ? Rail.Href(item.Entry, from) : null);
    }

    /// <summary>"☐ Title" (with " · 9:00" when To-Do has a time) for an item of To-Do: read only, in a neutral colour; the link leads to the item in To-Do (the month's cell is itself a link, so it passes none).</summary>
    public static ChipItem TodoChip(TodoDue due, bool withTime) =>
        new("☐ " + due.Title + (withTime && due.Time is { } t ? " · " + ScheduleDays.Clock(t.Hour * 60 + t.Minute) : ""), 0, due.Href, Todo: true, OpenTitle: due.Title);

    /// <summary>The one choice "show the family", the same on every view: the toggle first on the page (its link flips the choice), and the note when nobody shares.</summary>
    public static void AddFamily(PageBody page, string toggleHref, bool on, bool nobody)
    {
        page.Add(new El(Tag.Div, new ToggleChip(toggleHref, "week.family", on) { IconName = Ic.User }).Class("cluster"));
        if (nobody) page.Add(new Muted("week.family_none"));          // F29: pressing "show family" must say something when nothing comes
    }

    /// <summary>
    /// The one way to add: base's <see cref="ActionBar"/> with <c>InHeadWide</c> (dev.71): "+ New" in the page head on a PC, the round "+" above the pill on a phone. It opens the small dialog of a new entry
    /// (<c>/entries/quick</c>, UI-22); with script it stands over the view, without it is a page.
    /// </summary>
    public static void AddNew(PageBody page, string href) =>
        page.Add(new ActionBar(null, null, new LinkButton(href, "day.new", ButtonKind.Primary) { IconName = Ic.Plus, Dialog = true }) { InHeadWide = true });

    /// <summary>"?family=1" for the views' links when the choice is on.</summary>
    public static string FamilyQuery(bool family, bool first) => family ? (first ? "?family=1" : "&family=1") : "";

    /// <summary>"December 2026" / "Dezember 2026".</summary>
    public static string MonthYear(TextSet set, DateOnly day) => DateWords.Plain(set, "date.month." + day.Month) + " " + day.Year.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The first and last local day of the month of <paramref name="day"/>.</summary>
    public static (DateOnly First, DateOnly Last) MonthOf(DateOnly day) => (new DateOnly(day.Year, day.Month, 1), new DateOnly(day.Year, day.Month, DateTime.DaysInMonth(day.Year, day.Month)));
}

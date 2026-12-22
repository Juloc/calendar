using Base.Ui;

namespace Calendar.Pages;

// The addresses of the views before they became one page (bookmarks, links of other apps): they lead to the calendar with their day and family choice.

internal static class OldView
{
    public static void Redirect(PageContext c, CalView view, DateOnly? date) =>
        c.Redirect(date is { } d ? CalendarViews.Url(view, d, c.QueryFlag("family") == true)
            : "/?view=" + CalendarViews.Name(view) + (c.QueryFlag("family") == true ? "&family=1" : ""));
}

[Page("/day", "entries.read")]
public sealed class OldDayPage : Page
{
    public override ValueTask Load(PageContext c)
    {
        OldView.Redirect(c, CalView.Day, Days.Parse(c.Query("day")));
        return ValueTask.CompletedTask;
    }

    public override void Define(PageBody page) { }
}

[Page("/week", "entries.read")]
public sealed class OldWeekPage : Page
{
    public override ValueTask Load(PageContext c)
    {
        OldView.Redirect(c, CalView.Week, Days.Parse(c.Query("day")));
        return ValueTask.CompletedTask;
    }

    public override void Define(PageBody page) { }
}

[Page("/month", "entries.read")]
public sealed class OldMonthPage : Page
{
    public override ValueTask Load(PageContext c)
    {
        OldView.Redirect(c, CalView.Month, Days.Parse(c.Query("m") + "-01") ?? Days.Parse(c.Query("day")));
        return ValueTask.CompletedTask;
    }

    public override void Define(PageBody page) { }
}

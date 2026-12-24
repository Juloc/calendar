using Base.Core;
using Base.Service;
using Base.Ui;
using Calendar.Services;
using Calendar.Views;

namespace Calendar.Pages;

// The calendar list of the calendar page (the side menu of a wide screen; the view sheet of a phone): one foldable group for each Google account, one for what is the app's, every row with a tick that draws it or not.

/// <summary>Builds the groups of base's <see cref="CalendarList"/> from what <see cref="ReadViewSetup"/> read. A box has exactly the colour of its blocks: both ask <see cref="CalendarColours"/>.</summary>
internal static class SideCalendars
{
    /// <summary>Where a tick posts (<see cref="CalendarShownPage"/>).</summary>
    public const string Action = "/calendars/shown";

    /// <summary>"Show only this one" and its Undo (<see cref="CalendarOnlyPage"/>).</summary>
    public const string Only = "/calendars/only";

    /// <summary>The values of the posted field <c>source</c>: a calendar and a source of fixed dates carry their id after the dash.</summary>
    public const string Calendar = "cal-", Feed = "feed-", Routines = "routines", Tasks = "tasks", Family = "family";

    public static CalendarList List(string id, TextSet set, ViewSetup setup, SyncHealth sync, bool familyShown, bool mayTick, string next, IReadOnlyList<string> swap)
    {
        var sources = setup.Sources;
        var unread = sync.Calendars.Select(c => c.Id).ToHashSet();
        var lost = sync.ConnectionLost ? DateWords.Plain(set, "cal.list.unread") : null;

        // what a right click or a long press opens; a calendar has its colour on its own page, which is its settings
        MenuItem[]? Menu(string source, string? settings)
        {
            var items = new List<MenuItem>(3);
            if (mayTick) items.Add(MenuItem.Post("cal.list.only", Only, Ic.Eye, fields: [("source", source), ("next", next)]));
            if (settings is not null && source.StartsWith(Calendar, StringComparison.Ordinal)) items.Add(MenuItem.Link("cal.list.colour", settings, Ic.Palette));
            if (settings is not null) items.Add(MenuItem.Link("callist.settings", settings, Ic.Settings));
            return items.Count > 0 ? [.. items] : null;
        }
        CalendarRow Row(string source, string name, bool on, CalendarColour colour, string? settings, string? mark = null) => mayTick
            ? new CalendarRow(source, name, on, colour) { Action = Action, Fields = [("source", source), ("next", next)], SettingsHref = settings, Mark = mark, Menu = Menu(source, settings) }
            : new CalendarRow(source, name, on, colour) { Href = next, SettingsHref = settings, Mark = mark, Menu = Menu(source, settings) };

        // with the connection lost the account's head says it once; else the calendar that is no longer read
        CalendarRow Of(SideCalendar c) => Row(Calendar + c.Id.ToString("N"), c.Name, c.Shown, CalendarColour.Category(c.Colour), "/settings/calendars/" + c.Id.ToString("D"),
            unread.Contains(c.Id) ? DateWords.Plain(set, "cal.list.unread") : null);
        CalendarColour Kind(string origin, string kind = "event") => CalendarColour.Category(CalendarColours.OfSource(origin, kind, true, null));

        var groups = new List<CalendarGroup>(2);
        // one group for each account (its name is the address); with one, or none, a single group as it always was
        if (sources.Accounts.Count > 1)
            foreach (var account in sources.Accounts)
                groups.Add(new CalendarGroup(account.Label, sources.Calendars.Where(c => !c.Made && c.AccountId == account.Id).Select(Of).ToList())
                {
                    SettingsHref = "/settings/google", Mark = sync.Lost.Any(l => l.Id == account.Id) ? DateWords.Plain(set, "cal.list.unread") : null,
                });
        else
        {
            var google = sources.Calendars.Where(c => !c.Made).Select(Of).ToList();
            if (sources.Accounts.Count > 0 || google.Count > 0) groups.Add(new CalendarGroup(sources.Accounts.Count > 0 ? sources.Accounts[0].Label : "Google", google) { SettingsHref = "/settings/google", Mark = lost });
        }

        var own = new List<CalendarRow>(sources.Calendars.Where(c => c.Made).Select(Of));
        foreach (var feed in sources.Feeds)
        {
            var birthdays = feed.Kind == "birthdays";
            own.Add(Row(Feed + feed.Id.ToString("N"), birthdays ? DateWords.Plain(set, "cal.list.birthdays") : feed.Title, feed.Shown, Kind("fixed", birthdays ? "birthday" : "other"), "/settings/fixed"));
        }
        if (sources.Routines) own.Add(Row(Routines, DateWords.Plain(set, "cal.list.routines"), setup.View.Routines, Kind("routine"), "/plan"));
        if (sources.Tasks) own.Add(Row(Tasks, DateWords.Plain(set, "cal.list.tasks"), setup.View.Tasks, Kind("task"), null));
        if (sources.Family) own.Add(Row(Family, DateWords.Plain(set, "cal.list.family"), familyShown, Kind("family"), null));
        if (own.Count > 0) groups.Add(new CalendarGroup("", own) { NameKey = "cal.list.app" });

        return new CalendarList(id, [.. groups]) { AddHref = "/settings/google", AddKey = "cal.list.add", SwapParts = swap };
    }
}

/// <summary>
/// "Show only this one" of a row's menu: ticks it and unticks all others, with Undo in the toast; the Undo posts what was drawn before (<c>undo</c>).
/// </summary>
[Page(SideCalendars.Only, "plans.write", PostOnly = true, MaxBody = 4096)]
public sealed class CalendarOnlyPage(ShowOnly only, ShowAgain again) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        if (c.Query("undo") is { } mask)
        {
            var back = RequestChecks.LocalOrNull(c.Query("next")) ?? "/";
            var undone = await c.Run(again, new ShownBefore(mask));
            return undone.Ok ? PageResult.Redirect(back) : PageResult.From(undone.Error!);
        }
        var next = RequestChecks.LocalOrNull(form.Get("next")) ?? "/";
        var done = await c.Run(only, new ShowOnlyInput(form.Get("source")));
        if (!done.Ok) return PageResult.From(done.Error!);
        return PageResult.Redirect(next, "cal.list.only_done", null, new HintAction(SideCalendars.Only + "?undo=" + done.Value.Mask + "&next=" + Uri.EscapeDataString(next), "common.undo", Post: true));
    }
}

/// <summary>The page's part of the side menu: the small month and under it the calendar list.</summary>
internal sealed class SidePanel(params IComponent[] parts) : IComponent
{
    public void Write(ref Html h)
    {
        foreach (var part in parts) part.Write(ref h);
    }
}

/// <summary>
/// A tick of the calendar list: <c>source</c> says what, <c>on</c> whether it is drawn. Saved for the person and back to where they are (<c>next</c>); with script the page swaps the ticked row and the view.
/// The services name the owner in every statement (DATA-03), so another person's calendar or source is not found.
/// </summary>
[Page(SideCalendars.Action, "plans.write", PostOnly = true, MaxBody = 4096)]
public sealed class CalendarShownPage(SetCalendarShown calendar, SetFeedShown feed, SetViewSettings choices) : Page
{
    public override ValueTask Load(PageContext c) => ValueTask.CompletedTask;

    public override void Define(PageBody page) { }

    public override async ValueTask<PageResult> Post(PageContext c, FormData form)
    {
        var source = form.Get("source");
        var on = CalendarList.Wanted(form);
        var next = RequestChecks.LocalOrNull(form.Get("next")) ?? "/";
        static Guid? Id(string source, string prefix) => source.StartsWith(prefix, StringComparison.Ordinal) && Guid.TryParseExact(source[prefix.Length..], "N", out var id) ? id : null;
        Error? error;
        if (Id(source, SideCalendars.Calendar) is { } cal) error = (await c.Run(calendar, new CalendarShownInput(cal, on))).Error;
        else if (Id(source, SideCalendars.Feed) is { } fixedId) error = (await c.Run(feed, new FeedShownInput(fixedId, on))).Error;
        else if (source == SideCalendars.Routines) error = (await c.Run(choices, new ViewChoiceInput(Routines: on))).Error;
        else if (source == SideCalendars.Tasks) error = (await c.Run(choices, new ViewChoiceInput(Tasks: on))).Error;
        else if (source == SideCalendars.Family) error = (await c.Run(choices, new ViewChoiceInput(Family: on))).Error;
        else error = Error.NotFound();
        return error is null ? PageResult.Redirect(next) : PageResult.From(error);
    }
}

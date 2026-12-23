using Base.Ui;
using Base.Web;
using Calendar.Google;
using Calendar.Services;

namespace Calendar.Pages;

/// <summary>What <see cref="ReadSyncHealth"/> says, in the person's words: one notice for the calendar page, short lines for the settings.</summary>
internal static class SyncWords
{
    /// <summary>"heute, 14:05", "gestern, 14:05" or "18. Dez., 14:05" in the person's zone.</summary>
    public static string Since(TextSet set, DateTimeOffset at, DateOnly today, TimeZoneInfo zone)
    {
        var day = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(at, zone).DateTime);
        var time = EntryForm.Clock(at, zone);
        return day == today ? DateWords.Say(set, "sync.today", ("time", time))
            : day == today.AddDays(-1) ? DateWords.Say(set, "sync.yesterday", ("time", time))
            : DateWords.Say(set, "sync.day", ("date", DateWords.Short(set, day)), ("time", time));
    }

    public static string Lost(TextSet set, DateTimeOffset? at, DateOnly today, TimeZoneInfo zone) =>
        at is { } t ? DateWords.Say(set, "sync.lost", ("since", Since(set, t, today, zone))) : DateWords.Plain(set, "sync.lost_never");

    /// <summary>The one sentence for all calendars that are not up to date: the one that waits longest by name.</summary>
    private static string Calendars(TextSet set, IReadOnlyList<SyncProblemCalendar> calendars, DateOnly today, TimeZoneInfo zone)
    {
        var first = calendars[0];
        var more = (calendars.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (first.Since is not { } at)
            return DateWords.Say(set, calendars.Count == 1 ? "sync.cal_never" : "sync.cal_never_more", ("name", first.Name), ("n", more));
        return DateWords.Say(set, calendars.Count == 1 ? "sync.cal" : "sync.cal_more", ("name", first.Name), ("n", more), ("since", Since(set, at, today, zone)));
    }

    /// <summary>The connect form of the base's door (the session's token and the own origin are checked there).</summary>
    public static IComponent Connect(string labelKey) => new El(Tag.Div, ConnectForm(labelKey)).Class("cluster");

    private static Form ConnectForm(string labelKey) => new(OutsidePaths.Connect(GoogleProvider.Name), new Button(labelKey, ButtonKind.Primary) { IconName = Ic.Calendar }) { Layout = "" };

    /// <summary>At most one notice, whatever is wrong: what is not up to date, since when, and what to do. "Try again" comes back to <paramref name="here"/>.</summary>
    public static IComponent Notice(TextSet set, SyncHealth health, DateOnly today, TimeZoneInfo zone, string here, bool canWrite)
    {
        var lines = new List<IComponent>(4);
        var buttons = new List<IComponent>(2);
        if (health.ConnectionLost)
        {
            lines.Add(new El(Tag.P, new Text(Lost(set, health.LostSince, today, zone))));
            if (canWrite) buttons.Add(ConnectForm("google.again_go"));
        }
        else
        {
            if (health.Calendars.Count > 0) lines.Add(new El(Tag.P, new Text(Calendars(set, health.Calendars, today, zone))));
            if (health.WritesSince is { } writes) lines.Add(new El(Tag.P, new Text(DateWords.Say(set, "sync.writes", ("since", Since(set, writes, today, zone))))));
            if (canWrite) buttons.Add(new PostButton("/settings/google/sync", "sync.retry") { IconName = Ic.Refresh, Fields = [("next", here)] });
        }
        buttons.Add(new LinkButton("/settings/google", "sync.settings", ButtonKind.Quiet) { IconName = Ic.Sliders });
        lines.Add(new El(Tag.Div, [.. buttons]).Class("cluster"));
        return new Notice("warn", [.. lines]);
    }
}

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

    /// <summary>"x@example.com ist nicht mehr verbunden. Seit ... Die anderen Konten laufen weiter."</summary>
    private static string LostLine(TextSet set, LostAccount lost, DateOnly today, TimeZoneInfo zone) =>
        lost.Since is { } at ? DateWords.Say(set, "sync.lost_account", ("account", lost.Label), ("since", Since(set, at, today, zone))) : DateWords.Say(set, "sync.lost_account_never", ("account", lost.Label));

    /// <summary>The one sentence for all calendars that are not up to date: the one that waits longest by name.</summary>
    private static string Calendars(TextSet set, IReadOnlyList<SyncProblemCalendar> calendars, DateOnly today, TimeZoneInfo zone)
    {
        var first = calendars[0];
        var more = (calendars.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (first.Since is not { } at)
            return DateWords.Say(set, calendars.Count == 1 ? "sync.cal_never" : DateWords.Form("sync.cal_never_more", calendars.Count - 1), ("name", first.Name), ("n", more));
        return DateWords.Say(set, calendars.Count == 1 ? "sync.cal" : DateWords.Form("sync.cal_more", calendars.Count - 1), ("name", first.Name), ("n", more), ("since", Since(set, at, today, zone)));
    }

    /// <summary>The connect form of the base's door (the session's token and the own origin are checked there); with <paramref name="account"/> exactly that account is connected again.</summary>
    public static IComponent Connect(string labelKey, Guid? account = null) => new El(Tag.Div, ConnectForm(labelKey, account)).Class("cluster");

    private static Form ConnectForm(string labelKey, Guid? account)
    {
        var button = new Button(labelKey, ButtonKind.Primary) { IconName = Ic.Calendar };
        IComponent[] content = account is { } id ? [new HiddenField("account", id.ToString("D")), button] : [button];
        return new Form(OutsidePaths.Connect(GoogleProvider.Name), content) { Layout = "" };
    }

    /// <summary>At most one notice, whatever is wrong: what is not up to date, since when, and what to do. "Try again" comes back to <paramref name="here"/>.</summary>
    public static IComponent Notice(TextSet set, SyncHealth health, DateOnly today, TimeZoneInfo zone, string here, bool canWrite)
    {
        var lines = new List<IComponent>(4);
        var buttons = new List<IComponent>(2);
        // the only account is lost: everything is; with several the lost ones are named and the others go on
        var all = health.ConnectionLost && health.Accounts <= 1;
        if (all)
        {
            lines.Add(new El(Tag.P, new Text(Lost(set, health.LostSince, today, zone))));
            if (canWrite) buttons.Add(ConnectForm("google.again_go", health.Lost[0].Id));
        }
        else
        {
            foreach (var lost in health.Lost)
            {
                lines.Add(new El(Tag.P, new Text(LostLine(set, lost, today, zone))));
                if (canWrite) lines.Add(new El(Tag.Div, ConnectForm("google.again_go", lost.Id)).Class("cluster"));
            }
            if (health.Calendars.Count > 0) lines.Add(new El(Tag.P, new Text(Calendars(set, health.Calendars, today, zone))));
            if (health.WritesSince is { } writes) lines.Add(new El(Tag.P, new Text(DateWords.Say(set, "sync.writes", ("since", Since(set, writes, today, zone))))));
            if (canWrite && (health.Calendars.Count > 0 || health.WritesSince is not null)) buttons.Add(new PostButton("/settings/google/sync", "sync.retry") { IconName = Ic.Refresh, Fields = [("next", here)] });
        }
        buttons.Add(new LinkButton("/settings/google", "sync.settings", ButtonKind.Quiet) { IconName = Ic.Sliders });
        lines.Add(new El(Tag.Div, [.. buttons]).Class("cluster"));
        return new Notice("warn", [.. lines]);
    }
}

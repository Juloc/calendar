using System.Globalization;
using Base.Accounts;
using Base.Ui;
using Base.Web.Notifications;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Pages;
using Calendar.Planner;
using Calendar.Plans;
using Calendar.Reminders;

namespace Calendar.Notices;

/// <summary>
/// What the app tells a person about their day, through base's <see cref="Notifier"/> (the bell, and the phones that switched push on; no push of its own), each once:
/// in the morning one line about what the day holds, with a link to the day (nothing on an empty day); "does not fit today" when the plan leaves a routine out, at most once a day and inside the morning notice when both come together;
/// "Google is disconnected" when the connection was lost, once until it is back; an edit that was lost or replaced at Google, once, with a link to "Changes". The morning starts when the person's day starts (their own setting, 07:00 at first; never before the planner's morning run) and ends at noon, or three hours later for a late start; the day is their local day.
/// </summary>
public sealed class DayNotices(NoticeStore store, EntryStore entries, PlanStore plans, PlanSettingsStore settings, RoutineStore routines, ReminderStore languages, Notifier notifier, TextCatalog texts, ILogger<DayNotices> log)
{
    public const int ShownItems = 3;
    private static readonly TimeSpan Noon = TimeSpan.FromHours(12), LateMorning = TimeSpan.FromHours(3);

    /// <summary>From when to when the morning notice may come, for a day that starts at <paramref name="dayStart"/>.</summary>
    public static (TimeSpan From, TimeSpan To) Morning(TimeOnly dayStart)
    {
        var from = TimeSpan.FromHours(Math.Max(PlanWorker.MorningHour, dayStart.ToTimeSpan().TotalHours));
        return (from, from + LateMorning > Noon ? from + LateMorning : Noon);
    }

    public async Task RunOnceAsync(DateTimeOffset now, CancellationToken ct)
    {
        await store.PurgeOldAsync(ct);
        await store.ForgetBackConnectionsAsync(ct);
        foreach (var (user, account, label, accounts) in await store.LostConnectionsAsync(ct))
            await GuardAsync(async () =>
            {
                var set = texts.For(await languages.LanguageAsync(user, ct));
                // with several accounts the one is named: the others go on
                var body = accounts > 1 ? DateWords.Say(set, "notify.google.body_account", ("account", label)) : DateWords.Plain(set, "notify.google.body");
                if (await store.MarkAsync(user, "google", account.ToString(), ct))
                    await notifier.SendAsync(user, new NotificationDraft("google", DateWords.Plain(set, "notify.google.title"), Cut(body, NotificationRules.MaxBody), "/settings/google", "warn"), ct);
            }, ct);
        foreach (var (user, notice, kind, title) in await store.LostEditsAsync(ct))
            await GuardAsync(async () =>
            {
                var set = texts.For(await languages.LanguageAsync(user, ct));
                if (set.Has("notice." + kind) && await store.MarkAsync(user, "lost", notice.ToString("N"), ct))
                    await notifier.SendAsync(user, new NotificationDraft("lost", DateWords.Plain(set, "change.lost"), Cut(DateWords.Say(set, "notice." + kind, ("title", Plain(title))), NotificationRules.MaxBody), "/changes", "warn", "lost-" + notice.ToString("N")), ct);
            }, ct);
        foreach (var user in await store.ActiveUsersAsync(ct))
            await GuardAsync(() => DayAsync(user, now, ct), ct);
    }

    private async Task GuardAsync(Func<Task> work, CancellationToken ct)
    {
        try { await work(); }
        catch (Exception e) when (e is not OperationCanceledException) { log.LogError("A day notice failed: {Type}", e.GetType().Name); }
    }

    private async Task DayAsync(Guid user, DateTimeOffset now, CancellationToken ct)
    {
        var own = await settings.GetAsync(user, ct);
        var zone = GoogleWriter.Zone(own.Zone);
        var (from, to) = Morning(TimeOnly.Parse(own.DayStart, CultureInfo.InvariantCulture));
        var local = TimeZoneInfo.ConvertTime(now, zone);
        if (local.TimeOfDay < from) return;
        var day = DateOnly.FromDateTime(local.DateTime);
        var key = Days.Iso(day);
        var morning = local.TimeOfDay < to && !await store.ToldAsync(user, "day", key, ct);
        var unfit = !await store.ToldAsync(user, "unfit", key, ct);
        if (!morning && !unfit) return;
        if (await plans.IsDirtyAsync(user, ct)) return;          // a change waits for its plan run: what did not fit is known after it

        var left = unfit ? await LeftOutAsync(user, day, ct) : [];
        var set = texts.For(await languages.LanguageAsync(user, ct));
        var line = "";
        if (morning)
        {
            line = Line(set, await TodayAsync(user, day, zone, ct), zone);
            // marked also when the day is empty: the morning has been looked at, so an entry made later does not bring a "morning" notice
            if (!await store.MarkAsync(user, "day", key, ct)) return;
        }
        if (left.Count > 0 && !await store.MarkAsync(user, "unfit", key, ct)) left = [];
        var notFit = left.Count == 0 ? "" : DateWords.Say(set, "notify.unfit.line", ("what", Cut(string.Join(", ", left.Select(Plain)), 120)));
        if (line.Length > 0)
            await notifier.SendAsync(user, new NotificationDraft("day", DateWords.Say(set, "notify.day.title", ("day", DateWords.WeekdayShort(set, day))),
                Cut(notFit.Length > 0 ? line + "\n" + notFit : line, NotificationRules.MaxBody), "/?view=day&date=" + key, "info", "day-" + key), ct);
        else if (notFit.Length > 0)
            await notifier.SendAsync(user, new NotificationDraft("unfit", DateWords.Plain(set, "notify.unfit.title"), Cut(notFit, NotificationRules.MaxBody), "/plan", "warn", "unfit-" + key), ct);
    }

    private async Task<List<EntryDto>> TodayAsync(Guid user, DateOnly day, TimeZoneInfo zone, CancellationToken ct)
    {
        var from = Days.Start(day, zone);
        var to = Days.Start(day.AddDays(1), zone);
        var mine = await entries.ListMineAsync(user, from, to, 500, ct);
        return [.. mine.Where(e => e.State is "planned" or "done" && e.Start < to && e.End > from).OrderByDescending(e => e.AllDay).ThenBy(e => e.Start).ThenBy(e => e.Title, StringComparer.Ordinal)];
    }

    /// <summary>"3 today: 09:00 Dentist · 14:00 Walk · +1"; empty on an empty day.</summary>
    public static string Line(TextSet set, IReadOnlyList<EntryDto> today, TimeZoneInfo zone)
    {
        if (today.Count == 0) return "";
        var items = today.Take(ShownItems).Select(e => (e.AllDay ? "" : TimeZoneInfo.ConvertTime(e.Start, zone).ToString("HH:mm", CultureInfo.InvariantCulture) + " ") + Cut(Plain(e.Title), 40));
        var more = today.Count - ShownItems;
        return DateWords.Say(set, today.Count == 1 ? "notify.day.one" : "notify.day.many", ("n", today.Count.ToString(CultureInfo.InvariantCulture)))
            + " " + string.Join(" · ", items) + (more > 0 ? " · +" + more.ToString(CultureInfo.InvariantCulture) : "");
    }

    /// <summary>The routines the stored plan leaves out today (not the weekly ones that are still open this week), by their title.</summary>
    private async Task<List<string>> LeftOutAsync(Guid user, DateOnly day, CancellationToken ct)
    {
        if (await plans.StateAsync(user, ct) is not { } state) return [];
        var titles = (await routines.ListAsync(user, true, ct)).ToDictionary(r => r.Id, r => r.Title);
        var left = new List<string>();
        foreach (var u in state.Unplaced.EnumerateArray())
            if (u.GetProperty("day").GetString() == Days.Iso(day) && !(u.TryGetProperty("week", out var w) && w.GetBoolean())
                && titles.TryGetValue(u.GetProperty("routineId").GetGuid(), out var title) && !left.Contains(title)) left.Add(title);
        return left;
    }

    /// <summary>A title of a feed or of Google may hold a line break or a tab, which a notification refuses.</summary>
    private static string Plain(string? s) => string.Concat((s ?? "").Select(c => char.IsControl(c) ? ' ' : c));

    private static string Cut(string s, int max) => s.Length <= max ? s : s[..(max - 1)].TrimEnd() + "…";
}

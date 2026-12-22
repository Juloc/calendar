using Base.Accounts;
using Base.Ui;
using Base.Web.Notifications;
using Calendar.Entries;
using Calendar.Pages;
using Microsoft.Extensions.Hosting;
using System.Globalization;

namespace Calendar.Reminders;

/// <summary>
/// Sends the reminder of an entry (title, time, place; a link to its day) to its owner at its start minus each of the minutes chosen, once per reminder and occurrence, through the base's notifier (so it reaches the bell and the phones that switched push on).
/// State is in the table <c>entry_reminder</c>, not in memory: after a restart nothing is sent twice, and a reminder that was due more than 15 minutes ago is not sent late. Works without a Google connection.
/// </summary>
public sealed class ReminderWorker(ReminderStore store, Notifier notifier, TextCatalog texts, TimeProvider clock, ILogger<ReminderWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await RunOnceAsync(stop); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception e) { log.LogError("Reminder round failed: {Type}", e.GetType().Name); }
            try { await Task.Delay(TimeSpan.FromSeconds(30), stop); } catch (OperationCanceledException) { return; }
        }
    }

    /// <returns>How many reminders were sent.</returns>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var rows = await store.CandidatesAsync(now - ReminderRules.Lookback, now, ct);
        var sent = 0;
        foreach (var due in ReminderRules.Due(rows, now))
        {
            try
            {
                if (!await store.MarkSentAsync(due.Entry.Id, due.Entry.UserId, due.OccurrenceStart, due.Minutes, ct)) continue;          // marked first: a crash loses one reminder, it never doubles it
                await notifier.SendAsync(due.Entry.UserId, await DraftAsync(due, ct), ct);
                sent++;
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogError("A reminder failed: {Type}", e.GetType().Name); }
        }
        return sent;
    }

    private async Task<NotificationDraft> DraftAsync(DueReminder due, CancellationToken ct)
    {
        var e = due.Entry;
        var set = texts.For(await store.LanguageAsync(e.UserId, ct));
        var zone = TimeZoneInfo.TryFindSystemTimeZoneById(e.Zone, out var z) ? z : TimeZoneInfo.Utc;
        var time = e.AllDay ? DateWords.Plain(set, "day.all_day") : TimeZoneInfo.ConvertTime(due.OccurrenceStart, zone).ToString("HH:mm", CultureInfo.InvariantCulture);
        var place = string.IsNullOrWhiteSpace(e.Location) ? "" : " · " + e.Location.Trim();
        var title = e.Title.Length > NotificationRules.MaxTitle ? e.Title[..NotificationRules.MaxTitle] : e.Title;
        var body = DateWords.Say(set, "entry.reminder.body", ("time", time), ("place", place));
        if (body.Length > NotificationRules.MaxBody) body = body[..NotificationRules.MaxBody];
        var key = "entry-" + e.Id.ToString("N") + "-" + due.OccurrenceStart.UtcDateTime.ToString("yyyyMMddHHmm", CultureInfo.InvariantCulture) + "-" + due.Minutes.ToString(CultureInfo.InvariantCulture);
        return new NotificationDraft("reminder", string.IsNullOrWhiteSpace(title) ? "-" : title, body, "/?date=" + due.Date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "info", key);
    }
}

using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Reminders;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>Several reminders per entry (ARCHITECTURE.md, reminders): both ways with Google, each sent once, and the single values of before the migration.</summary>
public class ReminderListTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static DateTimeOffset At(int days, int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(days).AddHours(hour), TimeSpan.Zero);
    private static AddEntryInput Input(string title, int[] reminders) => new(title, At(1, 9).ToString("o"), At(1, 10).ToString("o"), Reminders: reminders);

    [Fact]
    public async Task Five_reminders_go_to_Google_and_come_back_and_six_are_refused()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        await app.Services.GetRequiredService<Base.Accounts.OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        Assert.Equal("ok", await anna.ConnectAsync());
        var add = app.Svc<AddEntry>();
        Assert.Equal(ErrorKind.Invalid, (await anna.Run(add, Input("Six (example)", [0, 1, 2, 3, 4, 5]))).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await anna.Run(add, Input("Far (example)", [10081]))).Error!.Kind);

        var made = Ok(await anna.Run(add, Input("Five (example)", [1440, 0, 60, 10, 30, 10])));
        Assert.Equal([0, 10, 30, 60, 1440], made.Reminders!);
        await app.Worker.RunOnceAsync(Ct);
        var own = app.Google.OwnCalendarId(anna.Email)!;
        var id = GoogleClient.EventId(made.Id);
        var sent = app.Google.BodyOf(anna.Email, own, id)!["reminders"]!["overrides"]!.AsArray();
        Assert.Equal([0, 10, 30, 60, 1440], sent.Select(o => o!["minutes"]!.GetValue<int>()));

        app.Google.SetField(anna.Email, own, id, "reminders", JsonNode.Parse("""{"useDefault":false,"overrides":[{"method":"popup","minutes":45},{"method":"email","minutes":5}]}"""));
        await db.Data.ExecAsync("update google_calendar set next_sync_at = now()", Ct);
        await app.Worker.RunOnceAsync(Ct);
        int[] five = [0, 10, 30, 60, 1440];
        Assert.Equal(five, sent.Select(o => o!["minutes"]!.GetValue<int>()).ToArray());

        // the old single field is still taken
        var old = Ok(await anna.Run(add, new AddEntryInput("Old (example)", At(1, 9).ToString("o"), At(1, 10).ToString("o"), RemindMinutes: 30)));
        Assert.Equal([30], old.Reminders!);
    }

    [Fact]
    public async Task The_worker_sends_each_reminder_of_an_entry_once()
    {
        await using var w = await PlanWorld.StartAsync();
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, title, starts_at, ends_at, zone, reminders) values ($1, $2, 'hand', 'Twice (example)', $3, $4, 'Europe/Berlin', '{0,10,1440}')",
            Ct, Guid.CreateVersion7(), w.Anna.Id, start, start.AddHours(1));
        var worker = w.App.Services.GetRequiredService<ReminderWorker>();
        Assert.Equal(2, await worker.RunOnceAsync(Ct));          // 0 and 10 minutes are due, the day before is too old
        Assert.Equal(0, await worker.RunOnceAsync(Ct));
        Assert.Equal(2, await w.Db.Data.ScalarAsync<long>("select count(*) from entry_reminder", Ct));
    }

    [Fact]
    public void A_series_with_five_reminders_has_each_due_once_across_the_change_to_summer_time()
    {
        // Saturday 27 to Monday 29 March 2027: the clocks go forward in the night to the 28th; every day at 09:00 Berlin
        var first = new DateTimeOffset(2027, 3, 26, 8, 0, 0, TimeSpan.Zero);
        var row = new EntryRow(Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, "hand", "event", "x (example)", first, first.AddHours(1), false, "Europe/Berlin", true, true, false, "planned", null, false,
            null, null, null, "FREQ=DAILY;UNTIL=20270329", null, [0, 10, 60, 720, 1440]);
        var seen = new Dictionary<(DateTimeOffset, int), DateTimeOffset>();
        for (var now = first.AddDays(-2); now < first.AddDays(5); now = now.AddMinutes(5))
            foreach (var due in ReminderRules.Due([row], now)) seen.TryAdd((due.OccurrenceStart, due.Minutes), due.DueAt);
        Assert.Equal(4 * 5, seen.Count);
        Assert.All(seen, x => Assert.Equal(x.Key.Item1.AddMinutes(-x.Key.Item2), x.Value));
        // 09:00 stays 09:00 on the wall: an hour earlier in UTC from the 28th on
        Assert.Contains(seen.Keys, k => k.Item1 == new DateTimeOffset(2027, 3, 27, 8, 0, 0, TimeSpan.Zero));
        Assert.Contains(seen.Keys, k => k.Item1 == new DateTimeOffset(2027, 3, 28, 7, 0, 0, TimeSpan.Zero));
    }

    [Fact]
    public async Task The_single_reminders_of_before_move_over_and_nothing_sent_comes_again()
    {
        await using var db = await TestDb.CreateAsync();
        var app = Base.Data.MigrationSet.FromAssembly(typeof(Program).Assembly, "app");
        Base.Data.MigrationSet[] Sets(Func<Base.Data.Migration, bool> keep) => [Base.Accounts.AccountsModule.Migrations, Base.Web.BaseApp.Migrations, Base.Data.MigrationSet.From("app", [.. app.Scripts.Where(keep)])];
        static bool Before(Base.Data.Migration m) => string.CompareOrdinal(Path.GetFileName(m.Id), "027") < 0;
        await new Base.Data.Migrator(db.Data, Sets(Before)).RunAsync(Ct);

        var user = Guid.CreateVersion7();
        var entry = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into users (id, name, password_hash, totp_secret, totp_confirmed, roles) values ($1, 'anna', 'x', 'x', true, '{member}')", Ct, user);
        await db.Data.ExecAsync("insert into entry (id, user_id, origin, title, starts_at, ends_at, zone, remind_minutes) values ($1, $2, 'hand', 'Old (example)', now(), now() + interval '1 hour', 'Europe/Berlin', 30)", Ct, entry, user);
        await db.Data.ExecAsync("insert into entry_reminder (entry_id, user_id, occurrence_start) select id, user_id, starts_at from entry where id = $1", Ct, entry);
        await db.Data.ExecAsync("""insert into entry_change (user_id, who, action, entry_id, before_json, after_json) values ($1, 'person', 'change', $2, '{"remindMinutes":null}', '{"remindMinutes":30}')""", Ct, user, entry);

        await new Base.Data.Migrator(db.Data, Sets(_ => true)).RunAsync(Ct);
        Assert.Equal("{30}", await db.Data.ScalarAsync<string>("select reminders::text from entry where id = $1", Ct, entry));
        Assert.Equal(30, await db.Data.ScalarAsync<short>("select minutes_before from entry_reminder where entry_id = $1", Ct, entry));
        Assert.Equal("[]|[30]", await db.Data.ScalarAsync<string>("select (before_json->'reminders')::text || '|' || (after_json->'reminders')::text from entry_change", Ct));
    }
}

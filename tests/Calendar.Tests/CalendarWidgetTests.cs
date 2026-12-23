using System.Net;
using System.Text.RegularExpressions;
using Base.Core;
using Base.Data;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

public sealed class CalendarWidgetTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly string[] All = ["/widgets/today?size=2x1", "/widgets/next?size=1x1", "/widgets/plan?size=2x2"];

    private static Task Add(PlanWorld w, Guid user, string title, DateTimeOffset from, DateTimeOffset to, bool allDay = false, string state = "planned") =>
        w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, title, starts_at, ends_at, all_day, zone, state) values ($1, $2, 'hand', $3, $4, $5, $6, 'Europe/Berlin', $7)",
            Ct, Guid.CreateVersion7(), user, title, from, to, allDay, state);

    [Fact]
    public async Task A_full_day_shows_in_each_widget_and_only_to_its_person()
    {
        await using var w = await PlanWorld.StartAsync();
        var now = DateTimeOffset.UtcNow;
        await Add(w, w.Anna.Id, "Running (example)", now.AddMinutes(-1), now.AddMinutes(20));
        await Add(w, w.Anna.Id, "Holiday (example)", PlanWorld.At(0, 0), PlanWorld.At(1, 0), allDay: true);
        await Add(w, w.Anna.Id, "Done (example)", PlanWorld.At(0, 0), PlanWorld.At(0, 0, 1), state: "done");
        await Add(w, w.Anna.Id, "Skipped (example)", PlanWorld.At(0, 0), PlanWorld.At(1, 0), state: "skipped");
        await Add(w, w.Anna.Id, "Later (example)", PlanWorld.At(2, 9), PlanWorld.At(2, 10));
        await Add(w, w.Ben.Id, "Private of Ben (example)", now.AddMinutes(-1), now.AddMinutes(20));

        var today = await w.Anna.GetPageAsync("/widgets/today?size=2x1");
        Assert.Contains("Running (example)", today);
        Assert.Contains("Holiday (example)", today);
        var next = await w.Anna.GetPageAsync("/widgets/next?size=1x1");
        Assert.Contains("Later (example)", next);
        var plan = await w.Anna.GetPageAsync("/widgets/plan?size=2x2");
        Assert.Contains("Running (example)", plan);
        Assert.Contains("✓ Done (example)", WebUtility.HtmlDecode(plan));
        Assert.True(plan.Contains("Läuft"), plan);
        foreach (var page in new[] { today, next, plan })
        {
            Assert.DoesNotContain("Skipped (example)", page);
            Assert.DoesNotContain("Private of Ben", page);
            Assert.DoesNotContain("getrennt", page);
        }

        // "done blocks hidden" is about the calendar page only
        Assert.True((await w.Anna.Run(w.App.Svc<Calendar.Services.SetViewSettings>(), new Calendar.Services.ViewChoiceInput(Done: false))).Ok);
        Assert.Contains("✓ Done (example)", WebUtility.HtmlDecode(await w.Anna.GetPageAsync("/widgets/plan?size=2x2")));
    }

    [Fact]
    public async Task An_empty_day_and_a_lost_connection_have_their_own_words_and_the_budgets_hold()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var empty = await w.Anna.GetPageAsync("/widgets/today?size=2x1");
        Assert.True(empty.Contains("Heute nichts"), empty);
        Assert.Contains("Kein Termin in Sicht", await w.Anna.GetPageAsync("/widgets/next?size=1x1"));
        Assert.Contains("Heute nichts", await w.Anna.GetPageAsync("/widgets/plan?size=2x2"));

        await w.App.Services.GetRequiredService<Base.Accounts.OutsideStore>().SetClientAsync("google", Calendar.Google.GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        Assert.Equal("ok", await w.Anna.ConnectAsync());
        await w.Db.Data.ExecAsync("update outside_accounts set state = 'needs_reconnect' where user_id = $1", Ct, w.Anna.Id);
        foreach (var url in All)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", w.Anna.Cookie);
            var response = await w.Anna.Http.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("Google ist getrennt", await response.Content.ReadAsStringAsync());
            var counts = Regex.Match(response.Headers.GetValues("X-Base-Counts").Single(), @"calls=(\d+), trips=(\d+)");
            var budget = Regex.Match(response.Headers.GetValues("X-Base-Budget").Single(), @"calls=(\d+), trips=(\d+)");
            Assert.True(int.Parse(counts.Groups[1].Value) <= int.Parse(budget.Groups[1].Value) && int.Parse(counts.Groups[2].Value) <= int.Parse(budget.Groups[2].Value), url + " " + counts.Value + " / " + budget.Value);
        }
    }
}

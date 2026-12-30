using System.Net;
using System.Net.Http.Json;
using Base.Accounts;
using Base.Core;
using Base.Data;
using Calendar.Google;
using Calendar.Plans;
using Calendar.Services;
using Calendar.Tasks;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>A person whose access ends (C-32): their keys for other apps are gone and nothing runs for them in the background. Every value is made up.</summary>
public class AccessEndingTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static async Task<HttpStatusCode> Deliver(PlanWorld w, string key, string remote)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, "/api/v1/dates/e1") { Content = JsonContent.Create(new { title = "Exam (example)", start = "2026-12-20T08:00:00Z" }) };
        request.Headers.Add("Authorization", "Bearer " + key);
        request.Headers.Add("X-Test-Remote", remote);
        return (await w.App.Http().SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task The_keys_for_other_apps_end_with_the_access_and_do_not_come_back()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var anna = PlanWorld.Ok(await w.Anna.Run(w.Svc<AddAppKey>(), new("notes"))).Key;
        var ben = PlanWorld.Ok(await w.Ben.Run(w.Svc<AddAppKey>(), new("notes"))).Key;

        await using (var tx = await SqlTx.BeginAsync(w.Db.Data, Ct))
        {
            foreach (var hook in w.App.Services.GetServices<IAccessEnding>()) await hook.EndAsync(tx, w.Anna.Id, Ct);
            await tx.CommitAsync(Ct);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await Deliver(w, anna, "198.51.100.7"));
        Assert.Equal(HttpStatusCode.OK, await Deliver(w, ben, "198.51.100.8"));
    }

    [Fact]
    public async Task While_the_access_does_not_hold_no_key_works_and_nothing_runs_for_the_person()
    {
        await using var w = await PlanWorld.StartAsync();
        var key = PlanWorld.Ok(await w.Anna.Run(w.Svc<AddAppKey>(), new("notes"))).Key;
        var accounts = w.App.Services.GetRequiredService<GoogleStore>();
        await w.Db.Data.ExecAsync("insert into outside_accounts (user_id, provider, account_label, scopes) values ($1, 'google', 'anna@example.com', '')", Ct, w.Anna.Id);
        Assert.Contains(await accounts.ConnectedAccountsAsync(Ct), a => a.UserId == w.Anna.Id);
        await w.Db.Data.ExecAsync("insert into plan_state (user_id, dirty_at) values ($1, now() - interval '1 hour') on conflict (user_id) do update set dirty_at = excluded.dirty_at", Ct, w.Anna.Id);
        Assert.Contains(w.Anna.Id, await w.App.Services.GetRequiredService<PlanStore>().DueUsersAsync(Ct));

        await w.Db.Data.ExecAsync("update users set hub_ended_at = now() where id = $1", Ct, w.Anna.Id);

        Assert.Equal(HttpStatusCode.Unauthorized, await Deliver(w, key, "198.51.100.9"));
        Assert.DoesNotContain(await accounts.ConnectedAccountsAsync(Ct), a => a.UserId == w.Anna.Id);
        Assert.DoesNotContain(w.Anna.Id, await w.App.Services.GetRequiredService<PlanStore>().DueUsersAsync(Ct));
    }
}

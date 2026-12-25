using System.Net;
using System.Text.RegularExpressions;
using Base.Accounts;
using Base.Core;
using Base.Data;
using Calendar.Google;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>The pages of connecting Google (the owner, 24 Dec): the last step presses itself, the own calendars are there at once, one page says which to show, and an error leads on instead of ending there.</summary>
public class ConnectPagesTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<string> PageAsync(Person who, string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("Cookie", who.Cookie);
        return WebUtility.HtmlDecode(await (await who.Http.SendAsync(req, Ct)).Content.ReadAsStringAsync(Ct));
    }

    private static async Task<HttpResponseMessage> PostAsync(Person who, string url, string token, params string[] ticks)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent([new("_token", token), .. ticks.Select(t => new KeyValuePair<string, string>(t, "1"))]) };
        req.Headers.Add("Cookie", who.Cookie);
        req.Headers.Add("Origin", TestApp.Origin);
        return await who.Http.SendAsync(req, Ct);
    }

    [Fact]
    public async Task The_way_back_from_google_finishes_by_itself_ticks_the_own_calendars_and_asks_which_to_show()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        await app.Services.GetRequiredService<OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var token = await anna.FormTokenAsync();
        var (state, code, cookie) = await anna.BeginConnectAsync();
        Assert.Contains("result=ready", await anna.CallbackAsync(state, code, cookie));

        // the page Google leads to presses the last step; the post is the person's own
        var html = await PageAsync(anna, "/settings/google?outside=google&result=ready");
        Assert.Matches("<b-autostart>.*action=\"/settings/google/finish\"", html.ReplaceLineEndings(""));
        var done = await PostAsync(anna, "/settings/google/finish", token);
        Assert.Equal("/settings/google/choose", done.Headers.Location?.ToString());

        // nothing has to be pressed for the own ones; another person's ticks are not there
        var owners = await app.Db.ScalarAsync<long>("select count(*) from google_calendar where user_id = $1 and access_role = 'owner' and not chosen", Ct, anna.Id);
        Assert.Equal(0, owners);
        html = await PageAsync(anna, "/settings/google/choose");
        var boxes = Regex.Matches(html, "<input[^>]*name=\"(c[0-9a-f]{32})\"[^>]*>");
        Assert.NotEmpty(boxes);
        Assert.Equal(await app.Db.ScalarAsync<long>("select count(*) from google_calendar where user_id = $1 and not is_own and not is_ai and hidden_at is null", Ct, anna.Id), boxes.Count);

        // one press keeps exactly what is ticked, then the entries are read
        var last = boxes[^1].Groups[1].Value;
        var saved = await PostAsync(anna, "/settings/google/choose", token, last);
        Assert.Equal("/settings/google/read", saved.Headers.Location?.ToString());
        Assert.Equal(last, "c" + (await app.Db.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and chosen and not is_own", Ct, anna.Id)).ToString("N"));
        Assert.Contains("<b-autostart>", await PageAsync(anna, "/settings/google/read"));
        Assert.Equal("/", (await PostAsync(anna, "/settings/google/read", token)).Headers.Location?.ToString());
        Assert.NotNull(await app.Db.ScalarAsync<DateTime?>("select synced_at from google_calendar where user_id = $1 and chosen and not is_own", Ct, anna.Id));

        // "back" presses the finish once more: no error, the account is there
        Assert.Equal("/settings/google", (await PostAsync(anna, "/settings/google/finish", token)).Headers.Location?.ToString());
    }

    [Fact]
    public async Task A_finish_with_nothing_to_finish_says_so_never_presses_itself_again_and_offers_the_connect()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        await app.Services.GetRequiredService<OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var answer = await PostAsync(anna, "/settings/google/finish", await anna.FormTokenAsync());
        var html = await answer.Content.ReadAsStringAsync(Ct);
        Assert.Null(answer.Headers.Location);
        Assert.Contains("action=\"/outside/google/connect\"", html);
        Assert.DoesNotContain("b-autostart", html);
    }

    [Fact]
    public async Task A_calendar_of_another_person_cannot_be_ticked()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        await app.Services.GetRequiredService<OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        Assert.Equal("ok", await anna.ConnectAsync());
        Assert.Equal("ok", await ben.ConnectAsync());
        var theirs = await app.Db.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and not is_own order by summary limit 1", Ct, ben.Id);
        var before = await app.Db.ScalarAsync<long>("select count(*) from google_calendar where chosen", Ct);
        var tried = await anna.Run(app.Svc<ChooseGoogleCalendars>(), new ChooseCalendarsInput([theirs]));
        Assert.Equal(ErrorKind.NotFound, tried.Error?.Kind);
        Assert.Equal(before, await app.Db.ScalarAsync<long>("select count(*) from google_calendar where chosen", Ct));
    }
}

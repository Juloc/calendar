using System.Net;
using System.Text.RegularExpressions;
using Base.Core;
using Base.Data;
using Calendar.Entries;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>
/// The guard of the Settings, calendar, Fixed dates and Words pages: a person sees only their own calendars, links and birthdays there, and another person's calendar, link, birthday or entry is not found (404, never "forbidden": a page does
/// not say that it exists). A delete or a change posted by the other person changes nothing. The Words sheet shows a proposal and makes nothing until the person confirms. The pages are asked as a browser would ask: with the session cookie.
/// </summary>
public partial class SettingsPageTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [GeneratedRegex("""<input[^>]*type="hidden"[^>]*>""")]
    private static partial Regex Hidden();

    internal static async Task<(HttpStatusCode Status, string Html)> GetAsync(Person p, string url)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        req.Headers.Add("Cookie", p.Cookie);
        var res = await p.Http.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    /// <summary>Posts a form as the page's own form would: the hidden fields of the form on the page <paramref name="from"/> (its token) travel along with the fields given.</summary>
    internal static Task<(HttpStatusCode Status, string Html)> PostAsync(Person p, string from, string action, params (string Name, string Value)[] fields) => PostToAsync(p, from, action, action, fields);

    /// <summary>The same, sent to another address than the form's own (what a person who knows another person's address would try).</summary>
    private static async Task<(HttpStatusCode Status, string Html)> PostToAsync(Person p, string from, string action, string target, params (string Name, string Value)[] fields)
    {
        var page = (await GetAsync(p, from)).Html;
        var start = page.IndexOf("action=\"" + action + "\"", StringComparison.Ordinal);
        Assert.True(start >= 0, "no form for " + action + " on " + from);
        var end = page.IndexOf("</form>", start, StringComparison.Ordinal);
        var values = new List<KeyValuePair<string, string>>();
        foreach (Match m in Hidden().Matches(page[start..end]))
        {
            var name = Regex.Match(m.Value, "name=\"([^\"]*)\"").Groups[1].Value;
            var value = System.Net.WebUtility.HtmlDecode(Regex.Match(m.Value, "value=\"([^\"]*)\"").Groups[1].Value);
            if (!fields.Any(f => f.Name == name)) values.Add(new(name, value));
        }
        values.AddRange(fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)));
        var req = new HttpRequestMessage(HttpMethod.Post, target) { Content = new FormUrlEncodedContent(values) };
        req.Headers.Add("Cookie", p.Cookie);
        req.Headers.Add("Origin", TestApp.Origin);
        var res = await p.Http.SendAsync(req);
        return (res.StatusCode, await res.Content.ReadAsStringAsync());
    }

    private static async Task<Guid> CalendarAsync(TestDb db, Person p, string name, bool own = false)
    {
        var id = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, shared_with_family) values ($1, $2, $3, $4, 'owner', $5, true, false)", Ct, id, p.Id, id + "@example.com", name, own);
        return id;
    }

    private static async Task<Guid> LinkAsync(TestDb db, Person p, string title)
    {
        var id = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into fixed_source (id, user_id, kind, title) values ($1, $2, 'ics', $3)", Ct, id, p.Id, title);
        return id;
    }

    private static async Task<Guid> BirthdayAsync(TestDb db, Person p, string name)
    {
        var id = Guid.CreateVersion7();
        await db.Data.ExecAsync("insert into birthday (id, user_id, name, month, day) values ($1, $2, $3, 5, 17)", Ct, id, p.Id, name);
        return id;
    }

    [Fact]
    public async Task Both_pages_for_calendar_files_are_linked_from_the_google_page_also_with_no_account()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");

        var (status, html) = await GetAsync(anna, "/settings/google");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("href=\"/settings/calendar-export\"", html);
        Assert.Contains("href=\"/settings/calendar-import\"", html);
    }

    [Fact]
    public async Task One_entry_of_a_link_is_said_in_the_singular()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var link = await LinkAsync(db, anna, "Bins (example)");
        await db.Data.ExecAsync("insert into entry (id, user_id, origin, title, starts_at, ends_at, zone, fixed_source_id) values ($1, $2, 'fixed', 'Bins', now() + interval '1 day', now() + interval '2 days', 'Europe/Berlin', $3)", Ct, Guid.CreateVersion7(), anna.Id, link);

        var (_, html) = await GetAsync(anna, "/settings/fixed");

        Assert.Matches("1 (Termin|date)[^es]", html);
    }

    [Fact]
    public async Task The_settings_are_areas_each_only_with_its_right_and_old_addresses_lead_on()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var guest = await TestPeople.PersonAsync(app, "gus", "guest");          // a role the app does not name: no right but being signed in
        string[] areas = ["/settings/google", "/settings/fixed", "/settings/day", "/settings/ai-calendar"];

        var (status, html) = await GetAsync(anna, "/settings");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("area-list", html);
        foreach (var area in areas.Take(3)) Assert.Contains("class=\"area-item\" href=\"" + area + "\"", html);
        Assert.DoesNotContain("name=\"dayStart\"", html);                   // the list holds only entries
        foreach (var area in areas) Assert.Equal(HttpStatusCode.OK, (await GetAsync(anna, area)).Status);

        (_, html) = await GetAsync(anna, "/settings/day");
        Assert.Contains("name=\"dayStart\"", html);
        Assert.Contains("action=\"/settings/day\"", html);
        (_, html) = await GetAsync(anna, "/plan");
        Assert.DoesNotContain("name=\"dayStart\"", html);

        foreach (var area in areas) Assert.NotEqual(HttpStatusCode.OK, (await GetAsync(guest, area)).Status);
        (status, html) = await GetAsync(guest, "/settings/appearance");        // a page of the base every person has: no area of the app in its menu
        Assert.Equal(HttpStatusCode.OK, status);
        foreach (var area in areas.Take(3)) Assert.DoesNotContain("href=\"" + area + "\"", html);

        // Google used to send the person back to /settings
        var request = new HttpRequestMessage(HttpMethod.Get, "/settings?outside=google&result=ready");
        request.Headers.Add("Cookie", anna.Cookie);
        var response = await anna.Http.SendAsync(request);
        Assert.Equal("/settings/google?outside=google&result=ready", response.Headers.Location?.ToString());
    }

    [Fact]
    public async Task A_person_sees_only_their_own_calendars_links_and_birthdays_and_cannot_open_or_change_another_persons()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");
        var annaCal = await CalendarAsync(db, anna, "Annas choir (example)");
        await CalendarAsync(db, ben, "Bens club (example)");
        var annaLink = await LinkAsync(db, anna, "Annas waste (example)");
        await LinkAsync(db, ben, "Bens holidays (example)");
        var annaBirthday = await BirthdayAsync(db, anna, "Annas aunt (example)");
        await BirthdayAsync(db, ben, "Bens uncle (example)");

        // the lists: each sees theirs and not the other's
        var (status, html) = await GetAsync(anna, "/settings/google");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Annas choir (example)", html);
        Assert.DoesNotContain("Bens club", html);
        (status, html) = await GetAsync(ben, "/settings/google");
        Assert.Contains("Bens club (example)", html);
        Assert.DoesNotContain("Annas choir", html);
        foreach (var (who, mine, other) in new[] { (anna, "Annas waste (example)", "Bens"), (ben, "Bens holidays (example)", "Annas") })
        {
            (status, html) = await GetAsync(who, "/settings/fixed");
            Assert.Equal(HttpStatusCode.OK, status);
            Assert.Contains(mine, html);
            Assert.DoesNotContain(other + " waste", html);
            Assert.DoesNotContain(other + " holidays", html);
            Assert.DoesNotContain(other + " aunt", html);
            Assert.DoesNotContain(other + " uncle", html);
        }

        // the pages of her calendar, her link and her birthday: found for her, not found for him
        foreach (var url in new[] { "/settings/calendars/" + annaCal, "/settings/fixed/links/" + annaLink + "/delete", "/settings/fixed/birthdays/" + annaBirthday + "/delete" })
        {
            Assert.Equal(HttpStatusCode.OK, (await GetAsync(anna, url)).Status);
            Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(ben, url)).Status);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(ben, "/settings/calendars/" + Guid.NewGuid())).Status);

        // what he posts at her things changes nothing (the form of his own page carries his token; the address is hers)
        var own = await CalendarAsync(db, ben, "Bens other (example)");
        await PostToAsync(ben, "/settings/calendars/" + own, "/settings/calendars/" + own, "/settings/calendars/" + annaCal, ("share", "all"), ("read", "1"));
        await PostToAsync(ben, "/settings/calendars/" + own, "/settings/calendars/" + own + "/ai", "/settings/calendars/" + annaCal + "/ai", ("aiVisibility", "all"));
        var bensLink = "/settings/fixed/links/" + (await LinkAsync(db, ben, "Bens third (example)")) + "/delete";
        await PostToAsync(ben, bensLink, bensLink, "/settings/fixed/links/" + annaLink + "/delete");
        var bensBirthday = "/settings/fixed/birthdays/" + (await BirthdayAsync(db, ben, "Bens third (example)")) + "/delete";
        await PostToAsync(ben, bensBirthday, bensBirthday, "/settings/fixed/birthdays/" + annaBirthday + "/delete");
        Assert.Equal("none", await db.Data.ScalarAsync<string>("select ai_visibility from google_calendar where id = $1", Ct, annaCal));
        Assert.Equal(1L, await db.Data.ScalarAsync<long>("select count(*) from fixed_source where id = $1", Ct, annaLink));
        Assert.Equal(1L, await db.Data.ScalarAsync<long>("select count(*) from birthday where id = $1", Ct, annaBirthday));
    }

    [Fact]
    public async Task The_choices_of_a_calendar_and_a_new_birthday_are_saved_and_a_wrong_field_is_named_at_its_field()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var cal = await CalendarAsync(db, anna, "Choir (example)");
        var page = "/settings/calendars/" + cal;

        var (status, _) = await PostAsync(anna, page, page, ("share", "all"), ("read", "1"));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        // what the AI may see has a form of its own
        (status, _) = await PostAsync(anna, page, page + "/ai", ("aiVisibility", "busy"));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        Assert.Equal("busy", await db.Data.ScalarAsync<string>("select ai_visibility from google_calendar where id = $1", Ct, cal));
        Assert.True(await db.Data.ScalarAsync<bool>("select shared_with_family from google_calendar where id = $1", Ct, cal));
        Assert.Equal("all", await db.Data.ScalarAsync<string>("select family_visibility from google_calendar where id = $1", Ct, cal));

        // a birthday on the 31st of February is told at its field, and nothing is stored
        (status, var html) = await PostAsync(anna, "/settings/fixed/birthdays/new", "/settings/fixed/birthdays/new", ("name", "Sam (example)"), ("day", "31"), ("month", "2"), ("year", ""));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Contains("Sam (example)", html);                                  // what was typed comes back
        Assert.Equal(0L, await db.Data.ScalarAsync<long>("select count(*) from birthday where user_id = $1", Ct, anna.Id));
        (status, _) = await PostAsync(anna, "/settings/fixed/birthdays/new", "/settings/fixed/birthdays/new", ("name", "Sam (example)"), ("day", "29"), ("month", "2"), ("year", ""));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        Assert.Equal(1L, await db.Data.ScalarAsync<long>("select count(*) from birthday where user_id = $1", Ct, anna.Id));
    }

    [Fact]
    public async Task The_Words_sheet_shows_the_sentence_and_the_proposal_and_makes_nothing_until_the_person_confirms()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        await CalendarAsync(db, anna, "Plan (example)", own: true);
        await TestApp.ConnectHubAsync(app, anna, anna);
        var day = DateTime.UtcNow.Date.AddDays(3);
        app.Gateway.Answer = "{\"intent\":\"add_entry\",\"title\":\"Dentist (example)\",\"start\":\"" + day.ToString("yyyy-MM-dd") + "T15:00\",\"minutes\":60,\"reason\":\"Because it is a Tuesday.\"}";

        var (status, html) = await PostAsync(anna, "/words?day=2026-12-14", "/words", ("text", "Dentist at three (example)"));
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Contains("Dentist at three (example)", html);                      // the person's own words ...
        Assert.Contains("Dentist (example)", html);                               // ... and the AI's suggestion, side by side
        Assert.Contains("Because it is a Tuesday.", html);
        Assert.Equal(0L, await db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1", Ct, anna.Id));      // nothing is made by the proposal

        // the yes: the proposed values go to the normal service
        var start = Regex.Match(html, "name=\"start\" value=\"([^\"]*)\"").Groups[1].Value;
        var end = Regex.Match(html, "name=\"end\" value=\"([^\"]*)\"").Groups[1].Value;
        Assert.NotEmpty(start);
        (status, _) = await PostAsync(anna, "/words?day=2026-12-14", "/words", ("_form", "words-confirm"), ("kind", "add_entry"), ("title", "Dentist (example)"), ("start", System.Net.WebUtility.HtmlDecode(start)), ("end", System.Net.WebUtility.HtmlDecode(end)));
        Assert.Equal(HttpStatusCode.SeeOther, status);
        Assert.Equal("Dentist (example)", await db.Data.ScalarAsync<string>("select title from entry where user_id = $1", Ct, anna.Id));
    }

    [Fact]
    public async Task Without_the_hubs_AI_the_Words_page_leads_to_the_form_for_an_entry_with_the_typed_text_as_title()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        await CalendarAsync(db, anna, "Plan (example)", own: true);

        Assert.DoesNotContain("action=\"/words\"", (await GetAsync(anna, "/?view=day")).Html);        // no words field without the AI
        var req = new HttpRequestMessage(HttpMethod.Get, "/words?day=2026-12-14&text=Dentist%20at%20three%20(example)");
        req.Headers.Add("Cookie", anna.Cookie);
        var res = await anna.Http.SendAsync(req);
        Assert.Equal(HttpStatusCode.SeeOther, res.StatusCode);                    // one way to make an entry: the form
        var to = res.Headers.Location!.OriginalString;
        Assert.StartsWith("/entries/new?day=2026-12-14&title=Dentist%20at%20three%20%28example%29", to);
        Assert.Contains("Dentist at three (example)", System.Net.WebUtility.HtmlDecode((await GetAsync(anna, to)).Html));      // the typed text is the title
        Assert.Empty(app.Gateway.Received);                                       // nothing was asked
        Assert.Equal(0L, await db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1", Ct, anna.Id));
    }
}

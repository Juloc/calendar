using System.Net;
using Base.Data;
using Calendar.Entries;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>The window of an entry and the small one, posted as a browser posts them: every field comes back, the questions appear exactly when they must, a refused save keeps what was typed, another person finds nothing.</summary>
public class EntryWindowTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    private static DateOnly Soon => PlanWorld.TodayLocal().AddDays(5);
    private static bool Saved(HttpStatusCode s) => s is HttpStatusCode.Redirect or HttpStatusCode.SeeOther;
    private static async Task<string> Page(Person p, string url) => WebUtility.HtmlDecode(await p.GetPageAsync(url));

    private static async Task<(HttpStatusCode Status, string Html)> Post(Person p, string from, string action, params (string, string)[] fields)
    {
        var (status, html) = await SettingsPageTests.PostAsync(p, from, action, fields);
        return (status, WebUtility.HtmlDecode(html));
    }

    private static async Task<string> Row(PlanWorld w, string title) => await w.Db.Data.ScalarAsync<string>("""
        select concat_ws('|', title, to_char(starts_at at time zone 'Europe/Berlin', 'YYYY-MM-DD HH24:MI'), to_char(ends_at at time zone 'Europe/Berlin', 'YYYY-MM-DD HH24:MI'), all_day, busy, kind, coalesce(location, '-'), coalesce(notes, '-'), coalesce(color, '-'), coalesce(recur, '-'), coalesce(reminders::text, '-'))
        from entry where title = $1 and deleted_at is null order by starts_at limit 1
        """, Ct, title) ?? "";

    /// <summary>A post with the form token alone, for an address the page writes encoded.</summary>
    private static async Task<(HttpStatusCode Status, string Html)> Send(Person p, string url, params (string Name, string Value)[] fields)
    {
        var values = fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value)).Append(new("_token", await p.FormTokenAsync())).ToList();
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent(values) };
        request.Headers.Add("Cookie", p.Cookie);
        request.Headers.Add("Origin", TestApp.Origin);
        var response = await p.Http.SendAsync(request);
        return (response.StatusCode, WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
    }

    private static Task<Guid> Id(PlanWorld w, string title) => w.Db.Data.ScalarAsync<Guid>("select id from entry where title = $1 and deleted_at is null order by starts_at limit 1", Ct, title);

    /// <summary>The fields of a sheet as the browser sends them for a timed entry of one day.</summary>
    private static (string, string)[] Sheet(string title, DateOnly day, params (string, string)[] more)
    {
        (string, string)[] plain = [("title", title), ("date", Iso(day)), ("endDate", Iso(day)), ("start", "18:00"), ("end", "19:00"), ("busy", "1"), ("kind", "event"), ("repeat", "none"), ("every", ""), ("unit", ""), ("until", ""), ("place", ""), ("color", ""), ("notes", "")];
        return [.. plain.Where(f => !more.Any(m => m.Item1 == f.Item1)), .. more];
    }

    [Fact]
    public async Task Every_field_goes_round_through_the_whole_window_and_the_closed_rows_say_it()
    {
        await using var w = await PlanWorld.StartAsync();
        var day = Soon;
        var page = "/entries/new?day=" + Iso(day);
        var (status, _) = await Post(w.Anna, page, page, Sheet("Swim (example)", day, ("remind0", "10"), ("remind1", "60"), ("remind2", "1440"), ("place", "Pool, Example Way 1"), ("notes", "bring a towel\r\n(example)"),
            ("color", "grape"), ("kind", "appointment"), ("repeat", "weekly"), ("until", Iso(day.AddDays(60)))));
        Assert.True(Saved(status), "add answered " + status);
        var row = await Row(w, "Swim (example)");
        Assert.Equal($"Swim (example)|{Iso(day)} 18:00|{Iso(day)} 19:00|f|t|appointment|Pool, Example Way 1|bring a towel\r\n(example)|grape", row[..row.IndexOf("|FREQ", StringComparison.Ordinal)]);
        Assert.Contains("FREQ=WEEKLY", row);
        Assert.EndsWith("|{10,60,1440}", row);

        var id = await Id(w, "Swim (example)");
        var html = await Page(w.Anna, "/entries/" + id);
        foreach (var value in new[] { "value=\"Swim (example)\"", "value=\"18:00\"", "value=\"19:00\"", "value=\"Pool, Example Way 1\"", "bring a towel", "10 Min., 1 Std. und 1 Tag vorher", "Jede Woche am ", ", bis " }) Assert.Contains(value, html);
        Assert.Contains("Zeigt mich als beschäftigt", html);
        Assert.DoesNotContain("name=\"scope\"", html);          // nothing is asked before the save
        Assert.DoesNotContain("Zahnarzt", html);          // the reader's example does not stand in the change window
        Assert.DoesNotContain("Zahnarzt", await Page(w.Anna, "/entries/new?copy=" + id));
        Assert.Contains("Zahnarzt", await Page(w.Anna, page));
    }

    [Fact]
    public async Task The_small_window_starts_at_the_tapped_time_ends_before_the_next_entry_and_More_carries_it_over()
    {
        await using var w = await PlanWorld.StartAsync();
        var day = Soon;
        PlanWorld.Ok(await w.AddEntry(w.Anna, "Next (example)", Calendar.Planner.DayPlanner.ToInstant(day, new TimeOnly(14, 30), PlanWorld.Berlin), Calendar.Planner.DayPlanner.ToInstant(day, new TimeOnly(15, 30), PlanWorld.Berlin)));
        var quick = "/entries/quick?day=" + Iso(day) + "&at=14:00";
        var html = await Page(w.Anna, quick);
        Assert.Contains("value=\"14:00\"", html);
        Assert.Contains("value=\"14:30\"", html);          // until the next entry
        Assert.Matches("<input[^>]*name=\"title\"[^>]*autofocus", html);
        Assert.Contains("value=\"09:00\"", await Page(w.Ben, quick.Replace("&at=14:00", "")));
        Assert.Contains("value=\"15:00\"", await Page(w.Ben, quick));          // Anna's entry does not shorten Ben's
        Assert.Contains("value=\"23:59\"", await Page(w.Anna, "/entries/quick?day=" + Iso(day) + "&at=23:30"));

        var was = ("was", Iso(day) + "|14:00|14:30");
        var (status, _) = await Send(w.Anna, quick, ("title", "Call (example)"), ("date", Iso(day)), ("start", "14:00"), ("end", "14:30"), was);
        Assert.True(Saved(status), "save answered " + status);
        Assert.StartsWith($"Call (example)|{Iso(day)} 14:00|{Iso(day)} 14:30|f|t|event|", await Row(w, "Call (example)"));

        // "More": the whole window with what was typed, nothing saved
        var (more, whole) = await Send(w.Anna, "/entries/new", ("title", "Carried (example)"), ("date", Iso(day)), ("start", "16:00"), ("end", "16:45"), ("act", "more"), was);
        Assert.Equal(HttpStatusCode.OK, more);
        foreach (var value in new[] { "value=\"Carried (example)\"", "value=\"16:00\"", "value=\"16:45\"", "Farbe und Verfügbarkeit" }) Assert.Contains(value, whole);
        Assert.Matches("name=\"busy\"[^>]*checked", whole);          // what the small window does not show starts as for a new entry
        Assert.Equal(0L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where title = 'Carried (example)'", Ct));
    }

    private static async Task<(Guid Id, DateOnly Second)> SeriesAsync(PlanWorld w, DateOnly day)
    {
        var page = "/entries/new?day=" + Iso(day);
        var (status, _) = await Post(w.Anna, page, page, Sheet("Course (example)", day, ("repeat", "weekly")));
        Assert.True(Saved(status), "add answered " + status);
        return (await Id(w, "Course (example)"), day.AddDays(7));
    }

    [Fact]
    public async Task A_series_is_asked_about_only_when_a_date_changed()
    {
        await using var w = await PlanWorld.StartAsync();
        var day = Soon;
        var (id, second) = await SeriesAsync(w, day);
        var sheet = "/entries/" + id + "?on=" + Iso(second);

        // unchanged: saved without a question, and no date is taken out of the series
        var (status, _) = await Post(w.Anna, sheet, sheet, Sheet("Course (example)", second, ("repeat", "weekly")));
        Assert.True(Saved(status), "unchanged answered " + status);
        Assert.Equal(1L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where title = 'Course (example)' and coalesce(cardinality(exdates), 0) = 0", Ct));

        // a note changed: the three choices, the typed values travel, nothing written yet
        var (code, html) = await Post(w.Anna, sheet, sheet, Sheet("Course (example)", second, ("repeat", "weekly"), ("notes", "new note (example)")));
        Assert.Equal(HttpStatusCode.OK, code);
        foreach (var value in new[] { "value=\"this\"", "value=\"following\"", "value=\"all\"", "new note (example)", "Nur dieser Termin", "Dieser und alle folgenden", "Alle Termine" }) Assert.Contains(value, html);
        Assert.DoesNotContain("name=\"notify\"", html);
        Assert.Equal(0L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where notes is not null", Ct));

        // "Cancel" of the question gives the window back with what was typed
        (code, html) = await Post(w.Anna, sheet, sheet, Sheet("Course (example)", second, ("repeat", "weekly"), ("notes", "new note (example)"), ("act", "back")));
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.Contains("new note (example)", html);
        Assert.Contains("Farbe und Verfügbarkeit", html);

        // another calendar: "this and all following" is not offered, with why
        // (only one calendar here: covered by the repeat instead) a changed repeat is the series'
        (code, html) = await Post(w.Anna, sheet, sheet, Sheet("Course (example)", second, ("repeat", "daily")));
        Assert.Equal(HttpStatusCode.OK, code);
        Assert.DoesNotContain("value=\"this\"", html);
        Assert.Contains("Die Wiederholung gilt für die Serie", html);

        (status, _) = await Post(w.Anna, sheet, sheet, Sheet("Course (example)", second, ("repeat", "weekly"), ("notes", "new note (example)"), ("scope", "this")));
        Assert.True(Saved(status), "this answered " + status);
        Assert.Equal(1L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where notes = 'new note (example)' and recur is null", Ct));
    }

    [Fact]
    public async Task Guests_are_asked_about_only_when_they_would_hear_of_it_and_together_with_the_dates()
    {
        await using var w = await PlanWorld.StartAsync();
        var day = Soon;
        var page = "/entries/new?day=" + Iso(day);
        var (status, _) = await Post(w.Anna, page, page, Sheet("Meet (example)", day));
        Assert.True(Saved(status));
        var (series, second) = await SeriesAsync(w, day.AddDays(1));
        await w.Db.Data.ExecAsync("update entry set g_guests = 3 where title in ('Meet (example)', 'Course (example)')", Ct);
        var meet = "/entries/" + await Id(w, "Meet (example)");

        // a note is not for the guests: no question
        (status, _) = await Post(w.Anna, meet, meet, Sheet("Meet (example)", day, ("notes", "for me (example)")));
        Assert.True(Saved(status), "note answered " + status);
        // the time is
        var (code, html) = await Post(w.Anna, meet, meet, Sheet("Meet (example)", day, ("notes", "for me (example)"), ("start", "17:00")));
        Assert.Equal(HttpStatusCode.OK, code);
        foreach (var value in new[] { "Gäste informieren", "Still ändern", "value=\"17:00\"" }) Assert.Contains(value, html);
        Assert.DoesNotContain("name=\"scope\"", html);
        (status, _) = await Post(w.Anna, meet, meet, Sheet("Meet (example)", day, ("notes", "for me (example)"), ("start", "17:00"), ("notify", "none")));
        Assert.True(Saved(status), "answered " + status);

        // a series of the app with guests: both questions in one, only "all dates"
        var course = "/entries/" + series + "?on=" + Iso(second);
        (code, html) = await Post(w.Anna, course, course, Sheet("Course renamed (example)", second, ("repeat", "weekly")));
        Assert.Equal(HttpStatusCode.OK, code);
        foreach (var value in new[] { "value=\"all\"", "name=\"notify\"", "Das ändert alle Termine der Serie." }) Assert.Contains(value, html);
        Assert.DoesNotContain("type=\"radio\" name=\"scope\"", html);          // one possible answer: a sentence, nothing to choose
        Assert.DoesNotContain("value=\"this\"", html);

        // delete: "Still löschen", never "Still ändern"
        foreach (var url in new[] { meet + "/delete", "/entries/" + series + "/delete?on=" + Iso(second) })
        {
            var question = await Page(w.Anna, url);
            Assert.Contains("Still löschen", question);
            Assert.Contains("Gäste informieren", question);
            Assert.DoesNotContain("Still ändern", question);
        }
    }

    [Fact]
    public async Task A_series_delete_offers_the_choices_below_each_other_with_one_red_button()
    {
        await using var w = await PlanWorld.StartAsync();
        var (id, second) = await SeriesAsync(w, Soon);
        var html = await Page(w.Anna, "/entries/" + id + "/delete?on=" + Iso(second));
        foreach (var value in new[] { "value=\"this\"", "value=\"following\"", "value=\"all\"", "Löschen" }) Assert.Contains(value, html);
        Assert.DoesNotContain("Gäste", html);
    }

    [Fact]
    public async Task A_refused_save_keeps_what_was_typed_and_opens_the_row_with_the_mistake()
    {
        await using var w = await PlanWorld.StartAsync();
        var day = Soon;
        var page = "/entries/new?day=" + Iso(day);
        var (status, html) = await Post(w.Anna, page, page, Sheet("Backwards (example)", day, ("start", "19:00"), ("end", "18:00"), ("place", "Hall (example)")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        foreach (var value in new[] { "value=\"Backwards (example)\"", "value=\"19:00\"", "value=\"18:00\"", "value=\"Hall (example)\"" }) Assert.Contains(value, html);
        (status, html) = await Post(w.Anna, page, page, Sheet("Rule (example)", day, ("repeat", "custom"), ("every", ""), ("notes", "kept (example)")));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, status);
        Assert.Contains("kept (example)", html);
        Assert.Matches("<details class=\"fr invalid\" open", html);
        Assert.Equal(0L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry", Ct));
    }

    [Fact]
    public async Task Over_midnight_several_days_and_the_change_of_the_clocks_are_kept_as_meant()
    {
        await using var w = await PlanWorld.StartAsync();
        var day = Soon;
        var page = "/entries/new?day=" + Iso(day);
        var (status, _) = await Post(w.Anna, page, page, Sheet("Night (example)", day, ("start", "22:00"), ("end", "02:00"), ("days", "1"), ("endDate", Iso(day.AddDays(1)))));
        Assert.True(Saved(status), "night answered " + status);
        Assert.StartsWith($"Night (example)|{Iso(day)} 22:00|{Iso(day.AddDays(1))} 02:00|", await Row(w, "Night (example)"));
        // typed without the colon, as a phone's numeric keyboard writes it
        (status, _) = await Post(w.Anna, page, page, Sheet("Typed (example)", day, ("start", "930"), ("end", "11")));
        Assert.True(Saved(status));
        Assert.StartsWith($"Typed (example)|{Iso(day)} 09:30|{Iso(day)} 11:00|", await Row(w, "Typed (example)"));
        // a hidden last day does not count while "several days" is off
        (status, _) = await Post(w.Anna, page, page, Sheet("One (example)", day, ("endDate", Iso(day.AddDays(3)))));
        Assert.True(Saved(status));
        Assert.StartsWith($"One (example)|{Iso(day)} 18:00|{Iso(day)} 19:00|", await Row(w, "One (example)"));
        // the night the clocks go forward in Berlin: 01:00 to 04:00 is two hours
        (status, _) = await Post(w.Anna, page, page, Sheet("Spring (example)", new DateOnly(2027, 3, 28), ("start", "01:00"), ("end", "04:00")));
        Assert.True(Saved(status));
        Assert.Equal(7200d, await w.Db.Data.ScalarAsync<double>("select extract(epoch from ends_at - starts_at)::float8 from entry where title = 'Spring (example)'", Ct));
    }

    [Fact]
    public async Task Another_person_never_opens_changes_or_deletes_an_entry()
    {
        await using var w = await PlanWorld.StartAsync();
        var (id, _) = await SeriesAsync(w, Soon);
        foreach (var url in new[] { "/entries/" + id, "/entries/" + id + "/delete", "/entries/new?copy=" + id })
        {
            var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.Add("Cookie", w.Ben.Cookie);
            Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Http.SendAsync(request)).StatusCode);
        }
        foreach (var url in new[] { "/entries/" + id, "/entries/" + id + "/delete" })
        {
            var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new FormUrlEncodedContent([new("title", "Taken (example)"), new("scope", "all"), new("notify", "none"), new("_token", await w.Ben.FormTokenAsync())]) };
            request.Headers.Add("Cookie", w.Ben.Cookie);
            request.Headers.Add("Origin", TestApp.Origin);
            Assert.Equal(HttpStatusCode.NotFound, (await w.Ben.Http.SendAsync(request)).StatusCode);
        }
        Assert.Equal(1L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where title = 'Course (example)' and deleted_at is null", Ct));
    }
}

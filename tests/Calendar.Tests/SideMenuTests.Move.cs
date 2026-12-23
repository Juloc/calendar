using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Base.Data;

namespace Calendar.Tests;

public partial class SideMenuTests
{
    private sealed record Posted(HttpStatusCode Status, string Html, string? Location);

    /// <summary>The drag as the block's form posts it, with the token of a form on the page.</summary>
    private static async Task<Posted> PostTo(Person p, string target, params (string Name, string Value)[] fields)
    {
        var page = (await SettingsPageTests.GetAsync(p, "/?view=day&date=" + Day)).Html;
        var token = Regex.Match(page, "name=\"_token\" value=\"([^\"]*)\"").Groups[1].Value;
        var req = new HttpRequestMessage(HttpMethod.Post, target) { Content = new FormUrlEncodedContent([new("_token", token), .. fields.Select(f => new KeyValuePair<string, string>(f.Name, f.Value))]) };
        req.Headers.Add("Cookie", p.Cookie);
        req.Headers.Add("Origin", TestApp.Origin);
        var res = await p.Http.SendAsync(req);
        return new Posted(res.StatusCode, WebUtility.HtmlDecode(await res.Content.ReadAsStringAsync()), res.Headers.Location?.ToString());
    }

    /// <summary>The fields of the block's form on the page, or null when the block may not be dragged.</summary>
    private static async Task<Dictionary<string, string>?> Handle(Person p, Guid entry, string url)
    {
        var html = await Page(p, url);
        var form = Regex.Matches(html, "<form[^>]*action=\"/entries/move\".*?</form>", RegexOptions.Singleline).Select(m => m.Value).FirstOrDefault(f => f.Contains("value=\"" + entry.ToString("D") + "\""));
        return form is null ? null : Regex.Matches(form, "name=\"([^\"]*)\" value=\"([^\"]*)\"").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
    }

    private static Task<Posted> Drag(Person p, Dictionary<string, string> handle, string day, string start, string end, params (string, string)[] more) =>
        PostTo(p, "/entries/move", [.. handle.Where(f => f.Key is not ("_token" or "day" or "start" or "end")).Select(f => (f.Key, f.Value)), ("day", day), ("start", start), ("end", end), .. more]);

    private static Task<string> When(World w, Guid id) => w.Db.Data.ScalarAsync<string>(
        "select to_char(starts_at at time zone 'Europe/Berlin', 'YYYY-MM-DD HH24:MI') || '-' || to_char(ends_at at time zone 'Europe/Berlin', 'HH24:MI') from entry where id = $1", Ct, id)!;

    private static string DayView(string day = Day) => "/?view=day&date=" + day;

    [Fact]
    public async Task A_drag_moves_and_stretches_pins_a_routine_and_one_tap_takes_it_back()
    {
        await using var w = await StartAsync();
        var id = await w.Db.Data.ScalarAsync<Guid>("select id from entry where title = 'Routine-entry'", Ct);
        var handle = await Handle(w.Anna, id, DayView());
        Assert.NotNull(handle);

        var moved = await Drag(w.Anna, handle!, "2027-03-11", "15:15", "17:00");
        Assert.Equal((HttpStatusCode.SeeOther, DayView()), (moved.Status, moved.Location));
        Assert.Equal("2027-03-11 15:15-17:00", await When(w, id));
        Assert.True(await w.Db.Data.ScalarAsync<bool>("select pinned from entry where id = $1", Ct, id));

        var change = await w.Db.Data.ScalarAsync<long>("select max(id) from entry_change where user_id = $1", Ct, w.Anna.Id);
        // another person takes nothing back
        await PostTo(w.Ben, "/entries/move/undo?c=" + change.ToString(CultureInfo.InvariantCulture));
        Assert.Equal("2027-03-11 15:15-17:00", await When(w, id));
        var undone = await PostTo(w.Anna, "/entries/move/undo?c=" + change.ToString(CultureInfo.InvariantCulture) + "&from=" + Uri.EscapeDataString(DayView()));
        Assert.Equal((HttpStatusCode.SeeOther, DayView()), (undone.Status, undone.Location));
        Assert.Equal(Day + " 13:00-14:00", await When(w, id));
    }

    [Fact]
    public async Task What_the_person_may_not_change_has_no_handle_and_a_forged_post_is_refused()
    {
        await using var w = await StartAsync();
        var whole = await EntryAsync(w.Db, w.Anna, "Whole-day", w.Plan, Day + "T00:00", hours: 24, allDay: true);
        var night = await EntryAsync(w.Db, w.Anna, "Over-night", w.Plan, Day + "T23:00", hours: 3);
        var mine = await w.Db.Data.ScalarAsync<Guid>("select id from entry where title = 'Own-entry'", Ct);
        var handle = (await Handle(w.Anna, mine, DayView()))!;
        foreach (var title in new[] { "School-entry", "Feed-entry", "Birthday-entry" })
        {
            var id = await w.Db.Data.ScalarAsync<Guid>("select id from entry where title = $1", Ct, title);
            Assert.Null(await Handle(w.Anna, id, DayView()));
            var before = await When(w, id);
            var was = await w.Db.Data.QueryAsync("select starts_at, ends_at from entry where id = $1", r => r.GetFieldValue<DateTimeOffset>(0).UtcTicks + "-" + r.GetFieldValue<DateTimeOffset>(1).UtcTicks, Ct, id);
            await Drag(w.Anna, new(handle) { ["id"] = id.ToString("D"), ["was"] = was[0] }, Day, "16:00", "17:00");
            Assert.Equal(before, await When(w, id));
        }
        Assert.Null(await Handle(w.Anna, whole, DayView()));
        Assert.Null(await Handle(w.Anna, night, DayView()));
        // Ben moves nothing of Anna's
        await Drag(w.Ben, handle, Day, "16:00", "17:00");
        Assert.Equal(Day + " 08:00-09:00", await When(w, mine));
        // the family's time is not Ben's alone to move from Anna's page either
        var family = await w.Db.Data.ScalarAsync<Guid>("select id from entry where title = 'Family-entry'", Ct);
        await Drag(w.Anna, new(handle) { ["id"] = family.ToString("D") }, Day, "16:00", "17:00");
        Assert.Equal(Day + " 15:00-16:00", await When(w, family));
        // an end before the start is not a drag
        await Drag(w.Anna, handle, Day, "16:00", "16:00");
        Assert.Equal(Day + " 08:00-09:00", await When(w, mine));
    }

    [Fact]
    public async Task A_stale_page_moves_nothing()
    {
        await using var w = await StartAsync();
        var id = await w.Db.Data.ScalarAsync<Guid>("select id from entry where title = 'Own-entry'", Ct);
        var handle = (await Handle(w.Anna, id, DayView()))!;
        await w.Db.Data.ExecAsync("update entry set starts_at = starts_at + interval '2 hours', ends_at = ends_at + interval '2 hours' where id = $1", Ct, id);
        var late = await Drag(w.Anna, handle, Day, "16:00", "17:00");
        Assert.Equal(HttpStatusCode.SeeOther, late.Status);
        Assert.Equal(Day + " 10:00-11:00", await When(w, id));
    }

    [Fact]
    public async Task A_day_change_over_summer_time_keeps_the_clock_time()
    {
        await using var w = await StartAsync();
        var id = await EntryAsync(w.Db, w.Anna, "Before-the-change", w.Plan, "2027-03-27T10:00");
        var handle = (await Handle(w.Anna, id, DayView("2027-03-27")))!;
        await Drag(w.Anna, handle, "2027-03-28", "10:00", "11:00");          // the clocks go forward in the night to the 28th
        Assert.Equal("2027-03-28 10:00-11:00", await When(w, id));
        Assert.Equal(23, (int)await w.Db.Data.ScalarAsync<int>("select (extract(epoch from starts_at - '2027-03-27T09:00:00Z'::timestamptz) / 3600)::int from entry where id = $1", Ct, id));
    }

    [Theory]
    [InlineData("this")]
    [InlineData("following")]
    [InlineData("all")]
    public async Task A_series_asks_first_and_changes_the_dates_chosen_and_one_tap_takes_it_back(string scope)
    {
        await using var w = await StartAsync();
        var id = await EntryAsync(w.Db, w.Anna, "Weekly-thing", w.Plan, "2027-03-03T17:00", recur: "FREQ=WEEKLY;BYDAY=WE");
        var handle = (await Handle(w.Anna, id, DayView()))!;
        Assert.Equal(Day, handle["on"]);
        async Task<string> Starts(string from = "2027-03-01", string to = "2027-03-31") => string.Join(' ', (await w.Anna.Run(w.App.Svc<Calendar.Services.ReadEntries>(), new Calendar.Services.EntryRange(from + "T00:00:00Z", to + "T00:00:00Z"))).Value.Mine
            .Where(e => e.Title == "Weekly-thing").OrderBy(e => e.Start).Select(e => TimeZoneInfo.ConvertTime(e.Start, PlanWorld.Berlin).ToString("dd.HH:mm", CultureInfo.InvariantCulture)));
        var before = await Starts();

        var asked = await Drag(w.Anna, handle, "2027-03-11", "18:00", "19:00");          // the date of the 10th, a day later and an hour later
        Assert.Equal(HttpStatusCode.OK, asked.Status);
        Assert.Contains("move-question", asked.Html);
        foreach (var choice in new[] { "this", "following", "all" }) Assert.Contains("value=\"" + choice + "\"", asked.Html);
        Assert.Equal(before, await Starts());          // nothing yet

        var last = await w.Db.Data.ScalarAsync<long>("select coalesce(max(id), 0) from entry_change where user_id = $1", Ct, w.Anna.Id);
        var done = await Drag(w.Anna, handle, "2027-03-11", "18:00", "19:00", ("scope", scope));
        Assert.Equal(HttpStatusCode.SeeOther, done.Status);
        Assert.Equal(scope switch
        {
            "this" => "03.17:00 11.18:00 17.17:00 24.17:00",
            "following" => "03.17:00 11.18:00 18.18:00 25.18:00",
            _ => "04.18:00 11.18:00 18.18:00 25.18:00",
        }, await Starts());

        var split = await w.Db.Data.QueryAsync("select id, coalesce(google->>'kind','') from entry_change where user_id = $1 and id > $2 order by id desc", r => (r.GetInt64(0), r.GetString(1)), Ct, w.Anna.Id, last);
        var ids = split.Any(r => r.Item2.StartsWith("split", StringComparison.Ordinal)) ? [split.First(r => r.Item2.StartsWith("split", StringComparison.Ordinal)).Item1] : split.Select(r => r.Item1).ToArray();
        await PostTo(w.Anna, "/entries/move/undo?c=" + string.Join(',', ids));
        Assert.Equal(before, await Starts());
    }
}

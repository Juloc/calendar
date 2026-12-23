using System.Net;
using Calendar.Fixed;

namespace Calendar.Tests;

/// <summary>The feed reader, the expansion of recurrences inside a window, the birthdays, the address rules and the bounds of fetching: no database, no network.</summary>
public class FixedPureTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static string Cal(params string[] events) => "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + string.Concat(events) + "END:VCALENDAR\r\n";
    private static string Ev(string body) => "BEGIN:VEVENT\r\nUID:u1@example.com\r\n" + body + "END:VEVENT\r\n";
    private static DateTimeOffset At(int y, int m, int d, int h = 0) => new(new DateTime(y, m, d, h, 0, 0), TimeSpan.Zero);
    private static List<Occurrence> Run(string ics, DateTimeOffset from, DateTimeOffset to) => IcsParser.Expand(IcsParser.Read(ics, Berlin, out _), from, to);
    private static List<string> Days(List<Occurrence> o) => o.Select(x => TimeZoneInfo.ConvertTime(x.Start, Berlin).ToString("yyyy-MM-dd")).OrderBy(x => x).ToList();

    // ---------- reading ----------

    [Fact]
    public void A_date_event_folded_lines_escapes_and_control_characters()
    {
        var ics = Cal(Ev("SUMMARY:School holidays\\, part one\\; made\r\n  up\u0007\r\nDTSTART;VALUE=DATE:20261210\r\nDTEND;VALUE=DATE:20261217\r\n"));
        var o = Run(ics, At(2026, 12, 1), At(2027, 1, 1)).Single();
        Assert.Equal("School holidays, part one; made up", o.Title);
        Assert.True(o.AllDay);
        Assert.Equal(TimeSpan.FromDays(7), o.End - o.Start);
    }

    [Fact]
    public void Titles_are_capped()
    {
        var o = Run(Cal(Ev("SUMMARY:" + new string('x', 5000) + "\r\nDTSTART;VALUE=DATE:20261210\r\n")), At(2026, 12, 1), At(2027, 1, 1)).Single();
        Assert.Equal(200, o.Title.Length);
        Assert.Equal(TimeSpan.FromDays(1), o.End - o.Start);          // no end: one day
    }

    [Fact]
    public void Times_in_UTC_in_a_named_zone_and_floating_are_read_in_their_zone()
    {
        var o = Run(Cal(
            Ev("SUMMARY:Utc\r\nDTSTART:20261210T100000Z\r\nDTEND:20261210T110000Z\r\n"),
            Ev("SUMMARY:Berlin\r\nDTSTART;TZID=Europe/Berlin:20261210T100000\r\nDURATION:PT90M\r\n"),
            Ev("SUMMARY:Floating\r\nDTSTART:20261210T100000\r\nDTEND:20261210T110000\r\n"),
            Ev("SUMMARY:Unknown zone\r\nDTSTART;TZID=Not/AZone:20261210T100000\r\nDTEND:20261210T110000\r\n")), At(2026, 12, 1), At(2027, 1, 1)).ToDictionary(x => x.Title);
        Assert.Equal(At(2026, 12, 10, 10), o["Utc"].Start);
        Assert.Equal(At(2026, 12, 10, 9), o["Berlin"].Start);                              // 10:00 in Berlin in winter is 09:00 UTC
        Assert.Equal(TimeSpan.FromMinutes(90), o["Berlin"].End - o["Berlin"].Start);
        Assert.Equal(At(2026, 12, 10, 9), o["Floating"].Start);                            // floating: the person's zone
        Assert.Equal(At(2026, 12, 10, 9), o["Unknown zone"].Start);
    }

    [Fact]
    public void A_cancelled_event_and_an_event_without_a_start_make_nothing()
    {
        var ics = Cal(Ev("SUMMARY:Gone\r\nSTATUS:CANCELLED\r\nDTSTART;VALUE=DATE:20261210\r\n"), Ev("SUMMARY:No start\r\n"));
        Assert.Empty(Run(ics, At(2026, 12, 1), At(2027, 1, 1)));
    }

    [Fact]
    public void An_event_that_cannot_be_read_is_skipped_and_counted_never_thrown()
    {
        var ics = Cal(Ev("SUMMARY:Bad\r\nDTSTART:not a date\r\n"), Ev("SUMMARY:Overflow\r\nDTSTART:00010101T000000\r\nDTEND:99991231T235959\r\n"), Ev("SUMMARY:Fine\r\nDTSTART;VALUE=DATE:20261210\r\n"));
        var events = IcsParser.Read(ics, Berlin, out var skipped);
        Assert.Equal(2, skipped);
        Assert.Single(IcsParser.Expand(events, At(2026, 12, 1), At(2027, 1, 1)), x => x.Title == "Fine");
    }

    [Fact]
    public void At_most_five_thousand_events_are_read()
    {
        var ics = Cal(Enumerable.Range(0, 6000).Select(i => $"BEGIN:VEVENT\r\nUID:e{i}\r\nSUMMARY:E\r\nDTSTART;VALUE=DATE:20261210\r\nEND:VEVENT\r\n").ToArray());
        var events = IcsParser.Read(ics, Berlin, out var skipped);
        Assert.Equal(IcsParser.MaxEvents, events.Count);
        Assert.Equal(1000, skipped);
    }

    [Fact]
    public void Zone_names_of_Outlook_an_end_in_another_zone_and_an_alarm_inside_the_event()
    {
        var o = Run(Cal(
            Ev("SUMMARY:Outlook\r\nDTSTART;TZID=Eastern Standard Time:20261210T080000\r\nDTEND;TZID=Eastern Standard Time:20261210T090000\r\n"),
            Ev("SUMMARY:Flight\r\nDTSTART;TZID=Europe/London:20261210T080000\r\nDTEND;TZID=Europe/Berlin:20261210T110000\r\n"),
            Ev("SUMMARY:Alarm\r\nDTSTART:20261210T080000Z\r\nBEGIN:VALARM\r\nTRIGGER:-PT10M\r\nDURATION:PT5M\r\nACTION:DISPLAY\r\nEND:VALARM\r\n")), At(2026, 12, 1), At(2027, 1, 1)).ToDictionary(x => x.Title);
        Assert.Equal(At(2026, 12, 10, 13), o["Outlook"].Start);
        Assert.Equal(TimeSpan.FromHours(2), o["Flight"].End - o["Flight"].Start);          // 08:00 London to 11:00 Berlin
        Assert.Equal(TimeSpan.FromMinutes(1), o["Alarm"].End - o["Alarm"].Start);          // the alarm's duration is not the event's
    }

    [Fact]
    public void An_event_without_a_UID_and_a_rule_with_an_unknown_part_are_skipped()
    {
        var events = IcsParser.Read(Cal("BEGIN:VEVENT\r\nSUMMARY:No uid\r\nDTSTART;VALUE=DATE:20261210\r\nEND:VEVENT\r\n",
            Ev("SUMMARY:Unknown part\r\nDTSTART;VALUE=DATE:20261210\r\nRRULE:FREQ=YEARLY;X-FOO=1\r\n")), Berlin, out var skipped);
        Assert.Empty(events);
        Assert.Equal(2, skipped);
    }

    // ---------- recurrences, only inside the window ----------

    [Fact]
    public void Every_second_Tuesday_with_a_skipped_week_inside_the_window_only()
    {
        var ics = Cal(Ev("SUMMARY:Waste\r\nDTSTART;VALUE=DATE:20261103\r\nRRULE:FREQ=WEEKLY;INTERVAL=2;BYDAY=TU\r\nEXDATE;VALUE=DATE:20261201\r\n"));
        var days = Days(Run(ics, At(2026, 11, 1), At(2027, 1, 10)));
        Assert.Equal(["2026-11-03", "2026-11-17", "2026-12-15", "2026-12-29"], days);          // 1 December is skipped, 12 January is outside the window
    }

    [Fact]
    public void Monthly_rules_by_weekday_ordinal_and_month_day()
    {
        var first = Days(Run(Cal(Ev("SUMMARY:A\r\nDTSTART;VALUE=DATE:20260105\r\nRRULE:FREQ=MONTHLY;BYDAY=1MO\r\n")), At(2026, 11, 1), At(2027, 2, 1)));
        Assert.Equal(["2026-11-02", "2026-12-07", "2027-01-04", "2027-02-01"], first);        // 1 February starts before the window ends (23:00 UTC the evening before)
        var last = Days(Run(Cal(Ev("SUMMARY:B\r\nDTSTART;VALUE=DATE:20260130\r\nRRULE:FREQ=MONTHLY;BYDAY=-1FR\r\n")), At(2026, 11, 1), At(2027, 1, 31)));
        Assert.Equal(3, last.Count);
        var thirty = Days(Run(Cal(Ev("SUMMARY:C\r\nDTSTART;VALUE=DATE:20260131\r\nRRULE:FREQ=MONTHLY;BYMONTHDAY=31\r\n")), At(2026, 11, 1), At(2027, 4, 1)));
        Assert.DoesNotContain(thirty, d => d.EndsWith("-30") || d.EndsWith("-02-28"));          // months without a 31st have none
        Assert.Contains("2026-12-31", thirty);
    }

    [Fact]
    public void Yearly_count_and_until_end_the_rule()
    {
        Assert.Single(Run(Cal(Ev("SUMMARY:Y\r\nDTSTART;VALUE=DATE:20260301\r\nRRULE:FREQ=YEARLY\r\n")), At(2026, 1, 1), At(2026, 12, 31)));
        Assert.Equal(2, Run(Cal(Ev("SUMMARY:C\r\nDTSTART;VALUE=DATE:20261101\r\nRRULE:FREQ=DAILY;COUNT=2\r\n")), At(2026, 10, 1), At(2027, 1, 1)).Count);
        Assert.Equal(3, Run(Cal(Ev("SUMMARY:U\r\nDTSTART;VALUE=DATE:20261101\r\nRRULE:FREQ=DAILY;UNTIL=20261103\r\n")), At(2026, 10, 1), At(2027, 1, 1)).Count);
        Assert.Empty(Run(Cal(Ev("SUMMARY:Past\r\nDTSTART;VALUE=DATE:20200101\r\nRRULE:FREQ=DAILY;COUNT=5\r\n")), At(2026, 10, 1), At(2027, 1, 1)));   // counted from the start, all long past
    }

    [Fact]
    public void A_changed_instance_replaces_the_one_it_names_and_a_cancelled_one_disappears()
    {
        var ics = Cal(
            "BEGIN:VEVENT\r\nUID:r@example.com\r\nSUMMARY:Series\r\nDTSTART:20261201T100000Z\r\nDTEND:20261201T110000Z\r\nRRULE:FREQ=DAILY;COUNT=4\r\nEND:VEVENT\r\n",
            "BEGIN:VEVENT\r\nUID:r@example.com\r\nSUMMARY:Moved\r\nRECURRENCE-ID:20261202T100000Z\r\nDTSTART:20261202T140000Z\r\nDTEND:20261202T150000Z\r\nEND:VEVENT\r\n",
            "BEGIN:VEVENT\r\nUID:r@example.com\r\nSTATUS:CANCELLED\r\nRECURRENCE-ID:20261203T100000Z\r\nDTSTART:20261203T100000Z\r\nEND:VEVENT\r\n");
        var o = Run(ics, At(2026, 12, 1), At(2026, 12, 10)).OrderBy(x => x.Start).ToList();
        Assert.Equal(["Series", "Moved", "Series"], o.Select(x => x.Title));
        Assert.Equal(At(2026, 12, 2, 14), o[1].Start);
    }

    [Fact]
    public void A_daily_rule_limited_to_weekdays_has_no_weekend_dates()
    {
        var o = Run(Cal(Ev("SUMMARY:Work\r\nDTSTART;VALUE=DATE:20261201\r\nRRULE:FREQ=DAILY;BYDAY=MO,TU,WE,TH,FR\r\n")), At(2026, 12, 1), At(2026, 12, 15));
        Assert.Equal(11, o.Count);          // 1 to 15 December inclusive in Berlin (the window ends at 00:00 UTC, one hour into the 15th): 11 weekdays
        Assert.DoesNotContain(o, x => TimeZoneInfo.ConvertTime(x.Start, Berlin).DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
    }

    [Fact]
    public void A_monthly_rule_with_a_weekday_and_a_day_of_the_month_gives_the_days_that_fit_both()
    {
        var o = Run(Cal(Ev("SUMMARY:F13\r\nDTSTART;VALUE=DATE:20260101\r\nRRULE:FREQ=MONTHLY;BYDAY=FR;BYMONTHDAY=13\r\n")), At(2026, 1, 1), At(2027, 1, 1));
        Assert.Equal(["2026-02-13", "2026-03-13", "2026-11-13"], Days(o));
    }

    [Fact]
    public void BYMONTH_limits_daily_weekly_and_monthly_rules()
    {
        Assert.Equal(["2026-12-01", "2026-12-08"], Days(Run(Cal(Ev("SUMMARY:W\r\nDTSTART;VALUE=DATE:20261201\r\nRRULE:FREQ=WEEKLY;BYMONTH=12;COUNT=2\r\n")), At(2026, 1, 1), At(2027, 1, 1))));
        Assert.Equal(["2026-03-15", "2026-06-15"], Days(Run(Cal(Ev("SUMMARY:M\r\nDTSTART;VALUE=DATE:20260115\r\nRRULE:FREQ=MONTHLY;BYMONTH=3,6\r\n")), At(2026, 1, 1), At(2027, 1, 1))));
        Assert.Equal(31, Run(Cal(Ev("SUMMARY:D\r\nDTSTART;VALUE=DATE:20260101\r\nRRULE:FREQ=DAILY;BYMONTH=3\r\n")), At(2026, 1, 1), At(2027, 1, 1)).Count);
    }

    [Theory]
    [InlineData("FREQ=WEEKLY;BYWEEKNO=20")]
    [InlineData("FREQ=YEARLY;BYYEARDAY=100")]
    [InlineData("FREQ=DAILY;BYHOUR=9")]
    [InlineData("FREQ=DAILY;BYMINUTE=30")]
    [InlineData("FREQ=MONTHLY;BYDAY=MO;BYSETPOS=1")]
    [InlineData("FREQ=WEEKLY;BYMONTHDAY=3")]
    [InlineData("FREQ=DAILY;BYDAY=1MO")]
    [InlineData("FREQ=DAILY;BYMONTH=13")]
    public void A_rule_with_a_part_that_is_not_applied_is_refused_not_widened(string rule)
    {
        var events = IcsParser.Read(Cal(Ev("SUMMARY:No\r\nDTSTART;VALUE=DATE:20261201\r\nRRULE:" + rule + "\r\n")), Berlin, out var skipped);
        Assert.Empty(events);
        Assert.Equal(1, skipped);
    }

    [Fact]
    public void An_EXDATE_in_UTC_removes_the_occurrence_of_a_series_with_a_TZID_also_across_summer_time()
    {
        // 08:00 in Berlin: 07:00 UTC in winter, 06:00 UTC after 29 March 2026
        var ics = Cal(Ev("SUMMARY:S\r\nDTSTART;TZID=Europe/Berlin:20260326T080000\r\nDTEND;TZID=Europe/Berlin:20260326T090000\r\nRRULE:FREQ=DAILY;COUNT=5\r\nEXDATE:20260327T070000Z,20260330T060000Z\r\n"));
        Assert.Equal(["2026-03-26", "2026-03-28", "2026-03-29"], Days(Run(ics, At(2026, 3, 25), At(2026, 4, 5))));
    }

    [Fact]
    public void A_RECURRENCE_ID_in_UTC_and_an_EXDATE_in_another_zone_match_by_instant()
    {
        var ics = Cal(
            "BEGIN:VEVENT\r\nUID:r@example.com\r\nSUMMARY:Series\r\nDTSTART;TZID=Europe/Berlin:20261201T100000\r\nDTEND;TZID=Europe/Berlin:20261201T110000\r\nRRULE:FREQ=DAILY;COUNT=4\r\nEXDATE;TZID=Europe/London:20261204T090000\r\nEND:VEVENT\r\n",
            "BEGIN:VEVENT\r\nUID:r@example.com\r\nSUMMARY:Moved\r\nRECURRENCE-ID:20261202T090000Z\r\nDTSTART:20261202T140000Z\r\nDTEND:20261202T150000Z\r\nEND:VEVENT\r\n");
        var o = Run(ics, At(2026, 12, 1), At(2026, 12, 10)).OrderBy(x => x.Start).ToList();
        Assert.Equal(["Series", "Moved", "Series"], o.Select(x => x.Title));
    }

    [Fact]
    public void An_all_day_EXDATE_is_matched_by_date()
    {
        var o = Run(Cal(Ev("SUMMARY:A\r\nDTSTART;VALUE=DATE:20261201\r\nRRULE:FREQ=DAILY;COUNT=3\r\nEXDATE;VALUE=DATE:20261202\r\n")), At(2026, 11, 30), At(2026, 12, 10));
        Assert.Equal(["2026-12-01", "2026-12-03"], Days(o));
    }

    [Fact]
    public void A_daily_event_keeps_its_local_time_over_a_change_of_summer_time()
    {
        var o = Run(Cal(Ev("SUMMARY:Daily\r\nDTSTART;TZID=Europe/Berlin:20260320T080000\r\nDTEND;TZID=Europe/Berlin:20260320T090000\r\nRRULE:FREQ=DAILY\r\n")), At(2026, 3, 25), At(2026, 3, 30)).OrderBy(x => x.Start).ToList();
        Assert.Equal(5, o.Count);
        Assert.Equal(7, o[0].Start.UtcDateTime.Hour);               // 25 March 08:00 in Berlin (winter time) is 07:00 UTC
        Assert.Equal(6, o[^1].Start.UtcDateTime.Hour);              // 29 March (summer time since the 29th at night... 08:00 local) is 06:00 UTC
    }

    [Fact]
    public void Endless_and_huge_recurrences_are_jumped_to_the_window_and_bounded()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var jump = Run(Cal(Ev("SUMMARY:Since 1990\r\nDTSTART:19900101T080000Z\r\nDTEND:19900101T083000Z\r\nRRULE:FREQ=DAILY\r\n")), At(2026, 12, 1), At(2027, 3, 31));
        Assert.InRange(jump.Count, 120, 125);
        Assert.Equal(At(2026, 12, 1, 8), jump.Min(x => x.Start));
        var counted = Run(Cal(Ev("SUMMARY:Huge\r\nDTSTART:19900101T080000Z\r\nRRULE:FREQ=DAILY;COUNT=100000\r\n")), At(2026, 12, 1), At(2027, 3, 31));
        Assert.InRange(counted.Count, 1, 1000);
        var far = Run(Cal(Ev("SUMMARY:Never\r\nDTSTART;VALUE=DATE:20260101\r\nRRULE:FREQ=YEARLY;INTERVAL=1000;COUNT=3\r\n")), At(2026, 12, 1), At(2027, 3, 31));
        Assert.Empty(far);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
        var many = Run(Cal(Ev("SUMMARY:Often\r\nDTSTART:20261201T000000Z\r\nDTEND:20261201T000100Z\r\nRRULE:FREQ=DAILY\r\n")), At(2026, 12, 1), At(2036, 12, 1));
        Assert.Equal(IcsParser.MaxOccurrencesPerEvent, many.Count);      // at most a thousand per event
    }

    // ---------- birthdays ----------

    [Fact]
    public void Birthdays_come_every_year_inside_the_window_with_the_age_when_the_year_is_known()
    {
        var o = IcsParser.BirthdayOccurrences("Cara (example)", 12, 24, 1990, At(2026, 12, 1), At(2027, 6, 1), Berlin);
        Assert.Single(o);
        Assert.Equal("Cara (example) (36)", o[0].Title);
        Assert.True(o[0].AllDay);
        Assert.Equal(2, IcsParser.BirthdayOccurrences("Ben (example)", 1, 5, null, At(2026, 1, 1), At(2027, 12, 31), Berlin).Count);
        Assert.Equal("Ben (example)", IcsParser.BirthdayOccurrences("Ben (example)", 1, 5, null, At(2026, 1, 1), At(2026, 12, 31), Berlin)[0].Title);
    }

    [Fact]
    public void The_twenty_ninth_of_February_falls_on_the_twenty_eighth_in_other_years()
    {
        Assert.Equal(28, IcsParser.BirthdayOccurrences("Leap", 2, 29, 2000, At(2027, 1, 1), At(2027, 12, 31), Berlin).Single().Start.ToOffset(TimeSpan.FromHours(1)).Day);
        Assert.Equal(29, IcsParser.BirthdayOccurrences("Leap", 2, 29, 2000, At(2028, 1, 1), At(2028, 12, 31), Berlin).Single().Start.ToOffset(TimeSpan.FromHours(1)).Day);
    }

    // ---------- the address and the fetch ----------

    [Theory]
    [InlineData("https://calendar.example.com/feed.ics", true)]
    [InlineData("http://calendar.example.com/feed.ics", false)]                 // https only
    [InlineData("https://user:pass@calendar.example.com/feed.ics", false)]
    [InlineData("https://calendar.example.com:8443/feed.ics", false)]
    [InlineData("https://127.0.0.1/feed.ics", false)]
    [InlineData("https://10.0.0.5/feed.ics", false)]
    [InlineData("https://[::1]/feed.ics", false)]
    [InlineData("https://192.168.1.10/feed.ics", false)]
    [InlineData("https://169.254.169.254/latest", false)]
    [InlineData("https://intranet/feed.ics", false)]
    [InlineData("https://printer.local/feed.ics", false)]
    [InlineData("ftp://calendar.example.com/feed.ics", false)]
    [InlineData("file:///etc/passwd", false)]
    [InlineData("calendar.example.com/feed.ics", false)]
    [InlineData("", false)]
    public void Only_https_links_to_public_hosts_are_accepted(string url, bool ok) => Assert.Equal(ok, FeedUrl.Check(url, allowLocal: false) is not null);

    [Fact]
    public void Local_feeds_are_allowed_only_when_the_stand_in_is_on_and_only_on_this_machine()
    {
        Assert.NotNull(FeedUrl.Check("http://localhost/standin/feeds/waste.ics", true));
        Assert.NotNull(FeedUrl.Check("http://127.0.0.1:8080/standin/feeds/waste.ics", true));
        Assert.Null(FeedUrl.Check("http://localhost/standin/feeds/waste.ics", false));
        Assert.Null(FeedUrl.Check("http://10.0.0.5/feed.ics", true));
        Assert.Null(FeedUrl.Check("http://169.254.169.254/", true));
    }

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("93.184.216.34", true)]
    [InlineData("127.0.0.1", false)]
    [InlineData("10.1.2.3", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.32.0.1", true)]
    [InlineData("192.168.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("0.0.0.0", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("::1", false)]
    [InlineData("fe80::1", false)]
    [InlineData("fd00::1", false)]
    [InlineData("::ffff:10.0.0.1", false)]
    [InlineData("::ffff:8.8.8.8", true)]
    [InlineData("2606:4700:4700::1111", true)]
    public void Public_addresses_are_told_from_private_ones(string ip, bool pub) => Assert.Equal(pub, IpRules.IsPublic(IPAddress.Parse(ip)));

    private sealed class Fake(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public List<string> Seen { get; } = [];
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) { Seen.Add(request.RequestUri!.ToString()); return Task.FromResult(answer(request)); }
    }

    private static FeedFetcher Fetcher(Func<HttpRequestMessage, HttpResponseMessage> answer, out Fake fake) => new(new FeedHttp(new HttpClient(fake = new Fake(answer)), AllowLocal: false));
    private static HttpResponseMessage Ok(string text) => new(HttpStatusCode.OK) { Content = new StringContent(text) };
    private static HttpResponseMessage Redirect(string to) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(to, UriKind.RelativeOrAbsolute) } };
    private static async Task<string> CodeOf(Task<string> t) { try { await t; return "ok"; } catch (FeedException e) { return e.Code; } }

    [Fact]
    public async Task A_feed_is_fetched_within_bounds()
    {
        var f = Fetcher(_ => Ok(Cal()), out _);
        Assert.Contains("BEGIN:VCALENDAR", await f.FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None));
        Assert.Equal("not_calendar", await CodeOf(Fetcher(_ => Ok("hello"), out _).FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None)));
        Assert.Equal("fetch_failed", await CodeOf(Fetcher(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError), out _).FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None)));
        Assert.Equal("bad_url", await CodeOf(Fetcher(_ => Ok(Cal()), out var untouched).FetchAsync("http://calendar.example.com/a.ics", CancellationToken.None)));
        Assert.Empty(untouched.Seen);                                                  // nothing was even sent
        // too large: by the announced length and by what really arrives
        var big = new string('a', FeedFetcher.MaxBytes + 10);
        Assert.Equal("too_large", await CodeOf(Fetcher(_ => Ok("BEGIN:VCALENDAR" + big), out _).FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None)));
        Assert.Equal("too_large", await CodeOf(Fetcher(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(System.Text.Encoding.UTF8.GetBytes("BEGIN:VCALENDAR" + big))) }, out _).FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None)));
    }

    [Fact]
    public async Task Redirects_are_followed_a_few_times_and_every_hop_is_checked()
    {
        var f = Fetcher(r => r.RequestUri!.AbsolutePath == "/a.ics" ? Redirect("/b.ics") : Ok(Cal()), out var seen);
        Assert.Contains("BEGIN", await f.FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None));
        Assert.Equal(["https://calendar.example.com/a.ics", "https://calendar.example.com/b.ics"], seen.Seen);

        Assert.Equal("bad_redirect", await CodeOf(Fetcher(_ => Redirect("http://169.254.169.254/latest/meta-data/"), out var meta).FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None)));
        Assert.Single(meta.Seen);                                                      // the private address was never asked
        Assert.Equal("bad_redirect", await CodeOf(Fetcher(_ => Redirect("https://192.168.0.1/x.ics"), out _).FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None)));
        Assert.Equal("bad_redirect", await CodeOf(Fetcher(_ => Redirect("http://calendar.example.com/x.ics"), out _).FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None)));   // back to http
        Assert.Equal("too_many_redirects", await CodeOf(Fetcher(_ => Redirect("https://calendar.example.com/loop.ics"), out _).FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None)));
        Assert.Equal("bad_redirect", await CodeOf(Fetcher(_ => new HttpResponseMessage(HttpStatusCode.Found), out _).FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None)));   // no Location
    }

    [Fact]
    public void The_wait_after_a_failed_feed_grows_to_a_day()
    {
        Assert.Equal(TimeSpan.FromHours(2), FixedService.FailWait(1));
        Assert.Equal(TimeSpan.FromHours(24), FixedService.FailWait(5));
        Assert.Equal(TimeSpan.FromHours(24), FixedService.FailWait(50));
    }

    // ---------- from the security review of milestone 2 ----------

    private static string Heavy(string rule, int n) => Cal(Enumerable.Range(0, n).Select(i => $"BEGIN:VEVENT\r\nUID:h{i}\r\nSUMMARY:H\r\nDTSTART:19000101T080000Z\r\nRRULE:{rule}\r\nEND:VEVENT\r\n").ToArray());

    [Theory]
    [InlineData("FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=30")]
    [InlineData("FREQ=DAILY;COUNT=100000")]
    [InlineData("FREQ=YEARLY;COUNT=100000;BYMONTH=1,2,3,4,5,6,7,8,9,10,11,12;BYDAY=MO,TU,WE,TH,FR,SA,SU")]
    public void Rules_made_to_cost_a_lot_end_in_well_under_a_second_for_the_whole_feed(string rule)
    {
        var events = IcsParser.Read(Heavy(rule, 200), Berlin, out _);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try { IcsParser.Expand(events, At(2026, 12, 1), At(2027, 4, 1), new ParseBudget()); } catch (IcsTooComplexException) { /* refused: also fine */ }
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"{rule}: {watch.Elapsed}");
        // and with the full count of events a feed may have, the budget stops it
        var all = IcsParser.Read(Heavy(rule, 5000), Berlin, out _);
        watch.Restart();
        try { IcsParser.Expand(all, At(2026, 12, 1), At(2027, 4, 1), new ParseBudget()); } catch (IcsTooComplexException) { }
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1), $"{rule} (5000): {watch.Elapsed}");
    }

    [Fact]
    public void A_period_that_starts_after_the_window_ends_the_search_even_without_a_candidate()
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Empty(Run(Cal(Ev("SUMMARY:Never\r\nDTSTART;VALUE=DATE:19000101\r\nRRULE:FREQ=YEARLY;BYMONTH=2;BYMONTHDAY=30\r\n")), At(2026, 12, 1), At(2027, 4, 1)));
        Assert.True(watch.Elapsed < TimeSpan.FromMilliseconds(200), watch.Elapsed.ToString());
        Assert.Empty(Run(Cal(Ev("SUMMARY:Counted\r\nDTSTART;VALUE=DATE:19000101\r\nRRULE:FREQ=DAILY;COUNT=100000\r\n")), At(2026, 12, 1), At(2027, 4, 1)));    // counted from so long ago that it is cut off
    }

    [Fact]
    public void Many_ordinary_events_spend_one_budget_together()
    {
        var feed = Cal(Enumerable.Range(0, 5000).Select(i => $"BEGIN:VEVENT\r\nUID:d{i}\r\nSUMMARY:D\r\nDTSTART;VALUE=DATE:20261201\r\nRRULE:FREQ=DAILY\r\nEND:VEVENT\r\n").ToArray());
        var events = IcsParser.Read(feed, Berlin, out _);
        Assert.Throws<IcsTooComplexException>(() => IcsParser.Expand(events, At(2026, 12, 1), At(2027, 4, 1), new ParseBudget(50_000, CancellationToken.None)));
        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => IcsParser.Expand(events, At(2026, 12, 1), At(2027, 4, 1), new ParseBudget(10_000_000, cancelled.Token)));
    }

    [Fact]
    public void Rules_the_reader_does_not_know_refuse_the_event_instead_of_giving_wrong_dates()
    {
        var events = IcsParser.Read(Cal(Ev("SUMMARY:A\r\nDTSTART;VALUE=DATE:20261201\r\nRRULE:FREQ=MONTHLY;BYDAY=MO;BYSETPOS=-1\r\n"), Ev("SUMMARY:B\r\nDTSTART:20261201T080000Z\r\nRRULE:FREQ=HOURLY\r\n"),
            Ev("SUMMARY:C\r\nDTSTART;VALUE=DATE:20261201\r\nRRULE:FREQ=WEEKLY\r\n")), Berlin, out var skipped);
        Assert.Equal(2, skipped);
        Assert.Equal("C", Assert.Single(events).Title);
    }

    [Theory]
    [InlineData("2002:808:808::1", false)]
    [InlineData("64:ff9b::808:808", false)]
    [InlineData("64:ff9b:1::1", false)]
    [InlineData("2001::1", false)]
    [InlineData("2001:db8::1", false)]
    [InlineData("3fff::1", false)]
    [InlineData("::808:808", false)]
    [InlineData("192.88.99.1", false)]
    [InlineData("2a00:1450:4001::1", true)]
    public void More_ranges_that_are_not_public_hosts(string ip, bool pub) => Assert.Equal(pub, IpRules.IsPublic(IPAddress.Parse(ip)));

    private sealed class SlowStream(int millisecondsPerByte, bool breakAfter = false) : Stream
    {
        private int _n;
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (breakAfter && ++_n > 3) throw new IOException("connection dropped");
            await Task.Delay(millisecondsPerByte, ct);
            buffer.Span[0] = (byte)'x';
            return 1;
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false; public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_host_that_drips_its_answer_is_stopped_by_one_limit_over_the_whole_fetch()
    {
        var f = new FeedFetcher(new FeedHttp(new HttpClient(new Fake(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(150)) })), false), TimeSpan.FromMilliseconds(600));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal("timeout", await CodeOf(f.FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None)));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(3), watch.Elapsed.ToString());
        // a caller that cancels is not a timeout
        using var cancel = new CancellationTokenSource(100);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => f.FetchAsync("https://calendar.example.com/a.ics", cancel.Token));
    }

    [Fact]
    public async Task A_dropped_connection_while_the_body_arrives_is_unreachable_not_a_crash()
    {
        var f = new FeedFetcher(new FeedHttp(new HttpClient(new Fake(_ => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new SlowStream(1, breakAfter: true)) })), false));
        Assert.Equal("unreachable", await CodeOf(f.FetchAsync("https://calendar.example.com/a.ics", CancellationToken.None)));
    }
}

using System.Text.Json;
using System.Text.Json.Nodes;
using Calendar.Entries;
using Calendar.Google;

namespace Calendar.Tests;

/// <summary>The repeat of an entry without a database: the rule check, the expansion in a window (Europe/Berlin), and the lines Google takes and gives.</summary>
public class RecurrenceTests
{
    private const string Berlin = "Europe/Berlin";
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById(Berlin);

    private static DateTimeOffset Local(int y, int m, int d, int h = 0, int min = 0) => new DateTimeOffset(new DateTime(y, m, d, h, min, 0), Zone.GetUtcOffset(new DateTime(y, m, d, h, min, 0))).ToUniversalTime();
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    private static List<SeriesOccurrence> Expand(DateTimeOffset start, string rule, DateTimeOffset from, DateTimeOffset to, DateOnly[]? ex = null, bool allDay = false, int cap = Recurrence.MaxPerWindow) =>
        Recurrence.Expand(start, allDay ? start.AddDays(1) : start.AddHours(1), allDay, Berlin, rule, ex ?? [], from, to, cap);

    [Fact]
    public void Weekly_on_given_days_gives_those_days_in_order()
    {
        var o = Expand(Local(2026, 12, 7, 8), "FREQ=WEEKLY;BYDAY=MO,WE", Local(2026, 12, 7), Local(2026, 12, 22));
        Assert.Equal([D(2026, 12, 7), D(2026, 12, 9), D(2026, 12, 14), D(2026, 12, 16), D(2026, 12, 21)], o.Select(x => x.Date));
    }

    [Fact]
    public void Every_second_week_skips_the_weeks_between()
    {
        var o = Expand(Local(2026, 12, 7, 8), "FREQ=WEEKLY;INTERVAL=2", Local(2026, 12, 1), Local(2027, 1, 12));
        Assert.Equal([D(2026, 12, 7), D(2026, 12, 21), D(2027, 1, 4)], o.Select(x => x.Date));
    }

    [Fact]
    public void Monthly_on_the_31st_skips_the_months_without_a_31st()
    {
        var o = Expand(Local(2026, 1, 31, 10), "FREQ=MONTHLY", Local(2026, 1, 1), Local(2026, 7, 1));
        Assert.Equal([D(2026, 1, 31), D(2026, 3, 31), D(2026, 5, 31)], o.Select(x => x.Date));
    }

    [Fact]
    public void Yearly_on_29_February_comes_in_leap_years_only()
    {
        var o = Expand(Local(2024, 2, 29, 9), "FREQ=YEARLY", Local(2024, 1, 1), Local(2030, 1, 1));
        Assert.Equal([D(2024, 2, 29), D(2028, 2, 29)], o.Select(x => x.Date));
    }

    [Fact]
    public void Count_and_until_end_the_series()
    {
        var count = Expand(Local(2026, 12, 7, 8), "FREQ=DAILY;COUNT=3", Local(2026, 12, 1), Local(2027, 3, 1));
        Assert.Equal([D(2026, 12, 7), D(2026, 12, 8), D(2026, 12, 9)], count.Select(x => x.Date));
        var until = Expand(Local(2026, 12, 7, 8), "FREQ=DAILY;UNTIL=20261210", Local(2026, 12, 1), Local(2027, 3, 1));
        Assert.Equal([D(2026, 12, 7), D(2026, 12, 8), D(2026, 12, 9), D(2026, 12, 10)], until.Select(x => x.Date));          // the last day counts whole
    }

    [Fact]
    public void A_date_taken_out_is_left_out_and_the_series_start_before_the_window_is_found()
    {
        var o = Expand(Local(2026, 1, 5, 8), "FREQ=WEEKLY", Local(2026, 12, 1), Local(2026, 12, 22), [D(2026, 12, 14)]);
        Assert.Equal([D(2026, 12, 7), D(2026, 12, 21)], o.Select(x => x.Date));
    }

    [Fact]
    public void A_summer_time_change_keeps_the_local_time()
    {
        var o = Expand(Local(2026, 3, 26, 8), "FREQ=DAILY", Local(2026, 3, 26), Local(2026, 4, 2));
        Assert.Equal(7, o.Count);
        Assert.All(o, x => Assert.Equal(8, TimeZoneInfo.ConvertTime(x.Start, Zone).Hour));
        Assert.Equal(7, o.First(x => x.Date == D(2026, 3, 28)).Start.UtcDateTime.Hour);          // before the change: 08:00 is 07:00 UTC
        Assert.Equal(6, o.First(x => x.Date == D(2026, 3, 30)).Start.UtcDateTime.Hour);          // after it: 06:00 UTC
        Assert.All(o, x => Assert.Equal(TimeSpan.FromHours(1), x.End - x.Start));
    }

    [Fact]
    public void A_series_has_a_cap_per_window()
    {
        Assert.Equal(5, Expand(Local(2026, 1, 1, 8), "FREQ=DAILY", Local(2026, 1, 1), Local(2027, 12, 1), cap: 5).Count);
        Assert.True(Expand(Local(2026, 1, 1, 8), "FREQ=DAILY", Local(2026, 1, 1), Local(2027, 12, 1)).Count <= Recurrence.MaxPerWindow);
    }

    [Fact]
    public void An_all_day_series_stays_all_day()
    {
        var o = Expand(Local(2026, 12, 24), "FREQ=YEARLY", Local(2026, 12, 1), Local(2028, 1, 1), allDay: true);
        Assert.Equal([D(2026, 12, 24), D(2027, 12, 24)], o.Select(x => x.Date));
        Assert.All(o, x => Assert.Equal(TimeSpan.FromDays(1), x.End - x.Start));
    }

    [Fact]
    public void The_occurrence_of_a_date_is_found_or_not()
    {
        var s = Local(2026, 12, 7, 8);
        Assert.NotNull(Recurrence.On(s, s.AddHours(1), false, Berlin, "FREQ=WEEKLY", [], D(2026, 12, 14)));
        Assert.Null(Recurrence.On(s, s.AddHours(1), false, Berlin, "FREQ=WEEKLY", [], D(2026, 12, 15)));
        Assert.Null(Recurrence.On(s, s.AddHours(1), false, Berlin, "FREQ=WEEKLY", [D(2026, 12, 14)], D(2026, 12, 14)));
    }

    [Theory]
    [InlineData("FREQ=DAILY", "FREQ=DAILY")]
    [InlineData("RRULE:FREQ=WEEKLY;BYDAY=WE,MO;INTERVAL=2", "FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE")]
    [InlineData("freq=monthly;count=12", "FREQ=MONTHLY;COUNT=12")]
    [InlineData("FREQ=YEARLY;UNTIL=20301231", "FREQ=YEARLY;UNTIL=20301231")]
    public void A_rule_is_checked_and_written_in_one_form(string given, string canonical) => Assert.Equal(canonical, Recurrence.Check(given));

    [Theory]
    [InlineData("")]
    [InlineData("FREQ=HOURLY")]
    [InlineData("FREQ=DAILY;BYDAY=MO")]                 // BYDAY is for weekly
    [InlineData("FREQ=DAILY;INTERVAL=0")]
    [InlineData("FREQ=DAILY;INTERVAL=100")]
    [InlineData("FREQ=DAILY;COUNT=1000")]
    [InlineData("FREQ=DAILY;COUNT=3;UNTIL=20271231")]   // not both
    [InlineData("FREQ=DAILY;UNTIL=1999-01-01")]
    [InlineData("FREQ=MONTHLY;BYMONTHDAY=1")]           // a person's rule is the small set
    [InlineData("FREQ=WEEKLY;BYDAY=2MO")]
    [InlineData("FREQ=DAILY;FREQ=WEEKLY")]
    [InlineData("nonsense")]
    public void A_rule_that_is_not_in_the_set_is_refused(string rule) => Assert.Null(Recurrence.Check(rule));

    [Fact]
    public void A_rule_of_googles_own_app_is_taken_when_it_comes_from_google()
    {
        Assert.Equal("FREQ=MONTHLY;BYDAY=2TU", Recurrence.Check("RRULE:FREQ=MONTHLY;BYDAY=2TU", fromGoogle: true));
        Assert.Equal("FREQ=MONTHLY;BYMONTHDAY=15", Recurrence.Check("RRULE:FREQ=MONTHLY;BYMONTHDAY=15;WKST=MO", fromGoogle: true));
        Assert.Null(Recurrence.Parse("FREQ=MONTHLY;BYDAY=2TU"));          // the sheet cannot show it: it keeps it as it is
        var parsed = Recurrence.Parse("FREQ=WEEKLY;INTERVAL=2;BYDAY=MO,WE")!;
        Assert.Equal(("WEEKLY", 2, null, null), (parsed.Freq, parsed.Interval, parsed.Until, parsed.Count));
        Assert.Equal([DayOfWeek.Monday, DayOfWeek.Wednesday], parsed.Days);
        var o = Expand(Local(2026, 12, 8, 8), "FREQ=MONTHLY;BYDAY=2TU", Local(2026, 12, 1), Local(2027, 3, 1));
        Assert.Equal([D(2026, 12, 8), D(2027, 1, 12), D(2027, 2, 9)], o.Select(x => x.Date));
    }

    [Fact]
    public void The_lines_for_google_carry_the_rule_and_the_dates_taken_out_and_come_back_the_same()
    {
        var start = Local(2026, 12, 7, 8);
        var timed = Recurrence.GoogleLines("FREQ=WEEKLY;UNTIL=20261231", [D(2026, 12, 21), D(2026, 12, 14)], start, false, Berlin);
        Assert.Equal(["RRULE:FREQ=WEEKLY;UNTIL=20261231T225959Z", "EXDATE;TZID=Europe/Berlin:20261214T080000,20261221T080000"], timed);
        var (rule, ex) = Recurrence.FromGoogleLines(timed, Berlin);
        Assert.Equal("FREQ=WEEKLY;UNTIL=20261231", rule);
        Assert.Equal([D(2026, 12, 14), D(2026, 12, 21)], ex);

        var allDay = Recurrence.GoogleLines("FREQ=YEARLY", [D(2027, 12, 24)], Local(2026, 12, 24), true, Berlin);
        Assert.Equal(["RRULE:FREQ=YEARLY", "EXDATE;VALUE=DATE:20271224"], allDay);
        Assert.Equal([D(2027, 12, 24)], Recurrence.FromGoogleLines(allDay, Berlin).Exdates);
        Assert.Equal([D(2026, 12, 24)], Recurrence.FromGoogleLines(["EXDATE:20261223T230000Z"], Berlin).Exdates);          // UTC time: the local date
        Assert.Null(Recurrence.FromGoogleLines(["RRULE:FREQ=SECONDLY"], Berlin).Rule);
    }

    // ---------- the event JSON of Google ----------

    [Fact]
    public void The_new_fields_of_an_event_make_the_round_trip_through_google_json()
    {
        var id = Guid.NewGuid();
        var start = Local(2026, 12, 7, 8);
        var extras = new EntryExtras("Dental practice (example)", "bring the card\nsecond line", "tomato", "FREQ=WEEKLY;BYDAY=MO", [D(2026, 12, 14)], [30]);
        var body = EventJson.Body(id, "Dentist (example)", start, start.AddHours(1), false, true, Zone, Berlin, extras);
        Assert.Equal("Dental practice (example)", body["location"]!.GetValue<string>());
        Assert.Equal("bring the card\nsecond line", body["description"]!.GetValue<string>());
        Assert.Equal("11", body["colorId"]!.GetValue<string>());
        Assert.Equal(30, body["reminders"]!["overrides"]![0]!["minutes"]!.GetValue<int>());
        Assert.Equal("popup", body["reminders"]!["overrides"]![0]!["method"]!.GetValue<string>());
        Assert.Equal("RRULE:FREQ=WEEKLY;BYDAY=MO", body["recurrence"]![0]!.GetValue<string>());
        Assert.StartsWith("EXDATE;TZID=Europe/Berlin:20261214", body["recurrence"]![1]!.GetValue<string>());

        var back = EventJson.Parse(JsonDocument.Parse("{\"id\":\"x\"," + body.ToJsonString()[1..]).RootElement, Zone);
        var got = back.Extras!;
        Assert.Equal((extras.Location, extras.Notes, extras.Color, extras.Recur), (got.Location, got.Notes, got.Color, got.Recur));
        Assert.Equal(extras.Reminders, got.Reminders);
        Assert.Equal(extras.Exdates, got.Exdates);
        Assert.Equal((start, start.AddHours(1)), (back.Start, back.End));
    }

    [Fact]
    public void No_reminder_and_no_place_are_written_empty_and_read_as_none()
    {
        var body = EventJson.Body(Guid.NewGuid(), "x", Local(2026, 12, 7, 8), Local(2026, 12, 7, 9), false, true, Zone, Berlin, new EntryExtras(null, null, null, null, [], []));
        Assert.Equal("", body["location"]!.GetValue<string>());
        Assert.Empty(body["reminders"]!["overrides"]!.AsArray());
        Assert.Null(body["recurrence"]);
        var back = EventJson.Parse(JsonDocument.Parse("{\"id\":\"x\"," + body.ToJsonString()[1..]).RootElement, Zone).Extras!;
        Assert.Equal((null, null, null, null, 0, 0), (back.Location, back.Notes, back.Color, back.Recur, back.Exdates.Length, back.Reminders.Length));
    }

    [Fact]
    public void An_event_of_googles_own_app_is_read_with_default_reminders_as_none_and_hostile_values_are_bounded()
    {
        var json = JsonNode.Parse("""{"id":"e","start":{"dateTime":"2026-12-07T08:00:00+01:00"},"end":{"dateTime":"2026-12-07T09:00:00+01:00"},"colorId":"1","reminders":{"useDefault":true},"location":"x","recurrence":["RRULE:FREQ=DAILY;BYSETPOS=1"]}""")!;
        var e = EventJson.Parse(JsonDocument.Parse(json.ToJsonString()).RootElement, Zone).Extras!;
        Assert.Equal((0, "grape", "x", "1", true), (e.Reminders.Length, e.Color, e.Location, e.GoogleColor, e.RemindDefault));
        Assert.Null(e.Recur);
        var big = JsonNode.Parse("{\"id\":\"e\",\"start\":{\"dateTime\":\"2026-12-07T08:00:00Z\"},\"end\":{\"dateTime\":\"2026-12-07T09:00:00Z\"},\"description\":\"" + new string('n', 5000) + "\",\"reminders\":{\"useDefault\":false,\"overrides\":[{\"method\":\"popup\",\"minutes\":99999999}]}}")!;
        var b = EventJson.Parse(JsonDocument.Parse(big.ToJsonString()).RootElement, Zone).Extras!;
        Assert.Equal(EntryRules.MaxNotes, b.Notes!.Length);
        Assert.Empty(b.Reminders);
    }

    [Theory]
    [InlineData("1", "grape")]
    [InlineData("2", "basil")]
    [InlineData("4", "tomato")]
    [InlineData("11", "tomato")]
    public void The_google_colours_without_a_name_in_the_app_are_shown_as_the_nearest_and_kept_for_the_write(string id, string shown)
    {
        var e = EventJson.Extras(JsonDocument.Parse("{\"colorId\":\"" + id + "\"}").RootElement, Zone);
        Assert.Equal(shown, e.Color);
        Assert.Equal(id == "11" ? null : id, e.GoogleColor);
        var body = EventJson.Body(Guid.NewGuid(), "x", Local(2026, 12, 7, 8), Local(2026, 12, 7, 9), false, true, Zone, Berlin, e);
        Assert.Equal(id, body["colorId"]!.GetValue<string>());                         // written back as it was
        var changed = EventJson.Body(Guid.NewGuid(), "x", Local(2026, 12, 7, 8), Local(2026, 12, 7, 9), false, true, Zone, Berlin, e with { Color = "peacock", GoogleColor = null });
        Assert.Equal("7", changed["colorId"]!.GetValue<string>());
    }

    [Fact]
    public void An_event_with_the_default_reminder_shows_the_calendars_popups_and_is_written_as_default()
    {
        var json = JsonDocument.Parse("{\"reminders\":{\"useDefault\":true}}").RootElement;
        var e = EventJson.Extras(json, Zone, [15]);
        Assert.Equal((15, true), (e.Reminders.Single(), e.RemindDefault));
        Assert.Empty(EventJson.Extras(json, Zone).Reminders);                        // the calendar has no default popup
        var body = EventJson.Body(Guid.NewGuid(), "x", Local(2026, 12, 7, 8), Local(2026, 12, 7, 9), false, true, Zone, Berlin, e);
        Assert.True(body["reminders"]!["useDefault"]!.GetValue<bool>());
        Assert.Null(body["reminders"]!["overrides"]);
        var own = EventJson.Extras(JsonDocument.Parse("{\"reminders\":{\"useDefault\":false,\"overrides\":[{\"method\":\"popup\",\"minutes\":5}]}}").RootElement, Zone, [15]);
        Assert.Equal((5, false), (own.Reminders.Single(), own.RemindDefault));
        Assert.Equal([20], EventJson.DefaultReminders(JsonDocument.Parse("{\"defaultReminders\":[{\"method\":\"email\",\"minutes\":99},{\"method\":\"popup\",\"minutes\":20}]}").RootElement));
        Assert.Empty(EventJson.DefaultReminders(JsonDocument.Parse("{\"defaultReminders\":[]}").RootElement));
    }

    [Fact]
    public void An_occurrence_cancelled_at_google_names_its_series_and_date()
    {
        var e = EventJson.Parse(JsonDocument.Parse("""{"id":"s_20261214T070000Z","status":"cancelled","recurringEventId":"s","originalStartTime":{"dateTime":"2026-12-14T08:00:00+01:00"}}""").RootElement, Zone);
        Assert.True(e.Cancelled);
        Assert.Equal(("s", (DateOnly?)D(2026, 12, 14)), (e.RecurringEventId, e.OriginalDate));
    }
}

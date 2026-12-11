using Calendar.Entries;

namespace Calendar.Tests;

/// <summary>The pure grouping of the schedule and the month: which entries stand on which local day (no database, no page).</summary>
public class ScheduleDaysTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");

    private static EntryDto Entry(string title, DateTimeOffset start, TimeSpan length, bool allDay = false, string state = "active") =>
        new(Guid.NewGuid(), title, start, start + length, allDay, true, "event", "event", false, true, true, false, false, state, null);

    // 2026-12-11 is a Friday; Berlin is UTC+1 in winter
    private static DateTimeOffset At(int day, int hour, int minute = 0) => new(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(1));

    [Fact]
    public void Days_without_entries_are_left_out_and_the_rest_stays_in_order()
    {
        var days = ScheduleDays.Group([Entry("Later", At(14, 9), TimeSpan.FromHours(1)), Entry("First", At(11, 15), TimeSpan.FromHours(1))], new DateOnly(2026, 12, 11), 14, Berlin);
        Assert.Equal([new DateOnly(2026, 12, 11), new DateOnly(2026, 12, 14)], days.Select(d => d.Day));
    }

    [Fact]
    public void All_day_entries_come_first_then_timed_ones_by_start()
    {
        var entries = new[]
        {
            Entry("Dentist", At(11, 15), TimeSpan.FromHours(1)),
            Entry("Run", At(11, 7, 30), TimeSpan.FromMinutes(45)),
            Entry("Day off", At(11, 0), TimeSpan.FromDays(1), allDay: true),
        };
        var day = Assert.Single(ScheduleDays.Group(entries, new DateOnly(2026, 12, 11), 1, Berlin));
        Assert.Equal(["Day off", "Run", "Dentist"], day.Items.Select(i => i.Entry.Title));
        Assert.True(day.Items[0].AllDay);
        Assert.Equal(7 * 60 + 30, day.Items[1].Start);
    }

    [Fact]
    public void An_entry_over_midnight_stands_on_both_days_and_a_cancelled_one_on_none()
    {
        var entries = new[] { Entry("Late", At(11, 23), TimeSpan.FromHours(2)), Entry("Gone", At(12, 9), TimeSpan.FromHours(1), state: "cancelled") };
        var days = ScheduleDays.Group(entries, new DateOnly(2026, 12, 11), 3, Berlin);
        Assert.Equal([new DateOnly(2026, 12, 11), new DateOnly(2026, 12, 12)], days.Select(d => d.Day));
        Assert.Equal(23 * 60, days[0].Items[0].Start);
        Assert.Equal(0, days[1].Items[0].Start);          // the part after midnight starts the next day at 0:00
    }

    [Fact]
    public void The_day_is_the_local_day_not_the_UTC_day()
    {
        // 23:30 Berlin on the 11th is 22:30 UTC on the 11th; 00:30 Berlin on the 12th is 23:30 UTC on the 11th: it belongs to the 12th
        var days = ScheduleDays.Group([Entry("Night", At(12, 0, 30), TimeSpan.FromMinutes(30))], new DateOnly(2026, 12, 11), 2, Berlin);
        Assert.Equal(new DateOnly(2026, 12, 12), Assert.Single(days).Day);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(3, 3, 0)]
    [InlineData(4, 2, 2)]
    [InlineData(5, 2, 3)]
    public void A_month_cell_shows_three_chips_or_two_and_the_rest_as_a_count(int total, int shown, int more) => Assert.Equal((shown, more), ScheduleDays.Cut(total));

    [Theory]
    [InlineData(0, "0:00")]
    [InlineData(450, "7:30")]
    [InlineData(15 * 60, "15:00")]
    public void The_time_has_no_leading_zero_on_the_hour(int minute, string text) => Assert.Equal(text, ScheduleDays.Clock(minute));
}

using Calendar.Entries;

namespace Calendar.Tests;

public sealed class NewEntryTimesTests
{
    [Fact]
    public void Today_starts_at_the_next_full_hour_another_day_at_nine_and_late_at_night_at_23()
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
        var today = new DateOnly(2026, 12, 22);
        DateTimeOffset At(int hour, int minute) => new(2026, 12, 22, hour, minute, 0, TimeSpan.FromHours(1));
        Assert.Equal(new TimeOnly(12, 0), NewEntryTimes.Start(today, At(11, 49), zone));
        Assert.Equal(new TimeOnly(9, 0), NewEntryTimes.Start(today.AddDays(1), At(11, 49), zone));
        Assert.Equal(new TimeOnly(23, 0), NewEntryTimes.Start(today, At(23, 30), zone));
        Assert.Equal(new TimeOnly(23, 59), NewEntryTimes.End(new TimeOnly(23, 0)));
    }
}

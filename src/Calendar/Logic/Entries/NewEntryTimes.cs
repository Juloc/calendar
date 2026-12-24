namespace Calendar.Entries;

/// <summary>Where a new entry starts when no time was tapped: today at the next full hour, every other day at 09:00. Late in the evening it is 23:00: the next day is never chosen by itself.</summary>
public static class NewEntryTimes
{
    public static TimeOnly Start(DateOnly day, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        return day == DateOnly.FromDateTime(local.DateTime) ? new TimeOnly(Math.Min(local.Hour + 1, 23), 0) : new TimeOnly(9, 0);
    }

    /// <summary>One hour from <paramref name="start"/>, never past midnight.</summary>
    public static TimeOnly End(TimeOnly start) => start.Hour >= 23 ? new TimeOnly(23, 59) : start.AddHours(1);
}

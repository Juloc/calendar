using Calendar.Entries;

namespace Calendar.Tests;

/// <summary>The quick entry line (German and English) without a database. "Today" is Wednesday 2026-12-09.</summary>
public class QuickEntryTests
{
    private static readonly DateOnly Today = new(2026, 12, 9);
    private static QuickResult P(string s) => QuickEntry.Parse(s, Today);
    private static TimeOnly T(int h, int m = 0) => new(h, m);
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    [Fact]
    public void Dentist_Friday_3_oclock_in_German()
    {
        Assert.Equal(new QuickResult("Zahnarzt", D(2026, 12, 11), T(15), T(16), false, null), P("Zahnarzt Fr 15 Uhr"));
    }

    [Fact]
    public void Dentist_tomorrow_3pm_in_English()
    {
        Assert.Equal(new QuickResult("Dentist", D(2026, 12, 10), T(15), T(16), false, null), P("Dentist tomorrow 3pm"));
    }

    [Fact]
    public void A_time_range_gives_start_and_end()
    {
        var r = P("Meeting 14:30-15:15");
        Assert.Equal(("Meeting", T(14, 30), T(15, 15), false), (r.Title, r.Start, r.End, r.AllDay));
        Assert.Null(r.Day);          // no day named: the sheet keeps its own
    }

    [Fact]
    public void Every_Monday_is_a_weekly_repeat_starting_next_Monday()
    {
        Assert.Equal(new QuickResult("Schule", D(2026, 12, 14), T(8), T(9), false, "FREQ=WEEKLY;BYDAY=MO"), P("jeden Montag 8 Uhr Schule"));
    }

    [Fact]
    public void A_date_without_a_time_is_all_day()
    {
        Assert.Equal(new QuickResult("Party", D(2026, 12, 24), null, null, true, null), P("Party 24.12."));
    }

    [Theory]
    [InlineData("Lunch with Anna tomorrow at 12:30", "Lunch with Anna", 2026, 12, 10, 12, 30, 13, 30)]
    [InlineData("Sport heute 18 Uhr", "Sport", 2026, 12, 9, 18, 0, 19, 0)]
    [InlineData("Call Bob on Friday 10am", "Call Bob", 2026, 12, 11, 10, 0, 11, 0)]
    [InlineData("Team sync next monday 9:00 to 9:30", "Team sync", 2026, 12, 14, 9, 0, 9, 30)]
    [InlineData("Arzt am Freitag um 9 Uhr", "Arzt", 2026, 12, 11, 9, 0, 10, 0)]
    [InlineData("Training 14-15 Uhr morgen", "Training", 2026, 12, 10, 14, 0, 15, 0)]
    [InlineData("Film 2026-12-20 20:15", "Film", 2026, 12, 20, 20, 15, 21, 15)]
    [InlineData("Flug 5. Januar 6 Uhr", "Flug", 2027, 1, 5, 6, 0, 7, 0)]
    [InlineData("Concert Dec 31 8pm", "Concert", 2026, 12, 31, 20, 0, 21, 0)]
    [InlineData("Besprechung übermorgen 10:00 bis 11:30", "Besprechung", 2026, 12, 11, 10, 0, 11, 30)]
    public void Many_lines_in_both_languages(string line, string title, int y, int mo, int d, int sh, int sm, int eh, int em)
    {
        var r = P(line);
        Assert.Equal((title, (DateOnly?)D(y, mo, d), (TimeOnly?)T(sh, sm), (TimeOnly?)T(eh, em), false), (r.Title, r.Day, r.Start, r.End, r.AllDay));
    }

    [Theory]
    [InlineData("every day 7am run", "run", "FREQ=DAILY", 7)]
    [InlineData("täglich 7 Uhr Laufen", "Laufen", "FREQ=DAILY", 7)]
    [InlineData("alle 2 Wochen Donnerstag 18 Uhr Chor", "Chor", "FREQ=WEEKLY;INTERVAL=2", 18)]
    [InlineData("every friday 5pm drinks", "drinks", "FREQ=WEEKLY;BYDAY=FR", 17)]
    public void Repeats(string line, string title, string recur, int hour)
    {
        var r = P(line);
        Assert.Equal((title, recur, (TimeOnly?)T(hour)), (r.Title, r.Recur, r.Start));
    }

    [Fact]
    public void A_length_sets_the_end()
    {
        var r = P("Zahnreinigung morgen 9 Uhr 30 min");
        Assert.Equal((T(9), T(9, 30)), (r.Start!.Value, r.End!.Value));
        Assert.Equal(T(11), P("Workshop tomorrow 9am for 2 hours").End);
    }

    [Fact]
    public void All_day_words_and_a_day_name_without_a_time()
    {
        var r = P("Urlaub ganztägig 21.12.");
        Assert.Equal(("Urlaub", true, (DateOnly?)D(2026, 12, 21)), (r.Title, r.AllDay, r.Day));
        Assert.True(P("Dentist tomorrow").AllDay);
    }

    [Fact]
    public void A_date_already_past_this_year_is_next_year()
    {
        Assert.Equal(D(2027, 3, 3), P("Geburtstag 3.3.").Day);
        Assert.Equal(D(2028, 2, 29), P("Geburtstag 29.2.2028").Day);
    }

    [Theory]
    [InlineData("Do the taxes")]
    [InlineData("Buy 3 apples")]
    [InlineData("Plan 1.5 hours of reading")]
    [InlineData("")]
    public void A_line_without_a_day_or_time_is_only_a_title(string line)
    {
        var r = P(line);
        Assert.False(r.Recognised);
        Assert.Equal(line.Trim(), r.Title.Replace("1.5 hours", "1.5 hours"));
    }

    [Fact]
    public void A_time_that_would_pass_midnight_ends_at_the_end_of_the_day_and_bad_times_are_not_times()
    {
        Assert.Equal(T(23, 59), P("Party heute 23:30").End);
        Assert.Null(P("Raum 25:00").Start);
        Assert.Null(P("Raum 12:75").Start);
    }

    [Fact]
    public void A_long_or_hostile_line_is_bounded()
    {
        var r = P(new string('1', 5000) + " " + new string('a', 5000));
        Assert.True(r.Title.Length <= QuickEntry.MaxLine);
        _ = P(string.Concat(Enumerable.Repeat("1.1.1.1.1.1. 12:12-12:12-", 12)));          // no hang
    }

    [Fact]
    public void Heute_Morgen_is_today_in_the_morning()
    {
        Assert.Equal(new QuickResult("Joggen", D(2026, 12, 9), T(7), T(8), false, null), P("Joggen heute Morgen 7"));
    }

    [Fact]
    public void Morgen_frueh_is_tomorrow_and_the_words_are_cut()
    {
        Assert.Equal(new QuickResult("Arzt", D(2026, 12, 10), T(8), T(9), false, null), P("Arzt morgen früh 8"));
    }

    [Fact]
    public void Um_10_05_is_a_time_not_a_date()
    {
        var r = P("Call um 10.05");
        Assert.Equal(("Call", T(10, 5), (DateOnly?)null), (r.Title, r.Start, r.Day));
    }

    [Fact]
    public void A_d_m_without_um_is_still_a_date()
    {
        var r = P("Meeting 9.10.");
        Assert.Equal(("Meeting", (DateOnly?)D(2027, 10, 9), true), (r.Title, r.Day, r.AllDay));
    }

    [Fact]
    public void A_range_with_one_pm_keeps_start_before_end()
    {
        var a = P("Workshop 10-2pm");
        Assert.Equal(("Workshop", T(10), T(14)), (a.Title, a.Start, a.End));
        var b = P("Dinner 7-9pm");
        Assert.Equal(("Dinner", T(19), T(21)), (b.Title, b.Start, b.End));
    }
}

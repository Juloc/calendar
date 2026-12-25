using System.Buffers;
using System.Text;
using Base.Ui;
using Calendar.Entries;
using Calendar.Pages;

namespace Calendar.Tests;

/// <summary>The bands of the overview (no database, no page): which entries are bands, what the days keep, the lanes that go on.</summary>
public class ScheduleRunsTests
{
    private static readonly TimeZoneInfo Berlin = TimeZoneInfo.FindSystemTimeZoneById("Europe/Berlin");
    private static readonly DateOnly From = new(2026, 12, 24);
    private static readonly TextSet Set = Base.Ui.Texts.Load(typeof(Agenda).Assembly, typeof(Schedule).Assembly)["de"];

    private static DateTimeOffset At(int month, int day, int hour = 0) => new(month == 1 ? 2027 : 2026, month, day, hour, 0, 0, TimeSpan.FromHours(1));

    private static EntryDto E(string title, DateTimeOffset start, DateTimeOffset end, bool allDay = true, bool mine = true, string state = "active") =>
        new(Guid.NewGuid(), title, start, end, allDay, true, "google", "event", false, mine, mine, false, false, state, null);

    private static Schedule.Stretch Read(DateOnly from, int count, params EntryDto[] entries) =>
        Schedule.Read(Set, entries, [], from, count, From, Berlin, "/", d => "/d/" + d.Day);

    [Fact]
    public void Entries_over_several_days_are_bands_and_stand_on_no_day_again()
    {
        var holiday = E("Holiday", At(12, 23), At(1, 9));
        var trip = E("Trip", At(12, 26, 18), At(12, 28, 9), allDay: false);          // under 48 hours but over a day
        var night = E("Night", At(12, 26, 22), At(12, 27, 2), allDay: false);          // under 24 hours: a normal entry, also over midnight
        var feast = E("Feast", At(12, 25), At(12, 26));
        var stretch = Read(From, 8, holiday, trip, night, feast);
        Assert.Equal(["Holiday", "Trip"], stretch.Runs.Select(r => r.Title));
        var run = stretch.Runs[0];
        Assert.Equal((new DateOnly(2026, 12, 23), new DateOnly(2027, 1, 8), "bis 8. Jan."), (run.From, run.To, run.When));
        Assert.DoesNotContain(stretch.Days, d => d.Entries.Any(x => x.Title is "Holiday" or "Trip"));
        // today keeps its row, a day with only bands has none
        Assert.Equal([24, 25, 26, 27], stretch.Days.Select(d => d.Day.Day));
        Assert.Empty(stretch.Days[0].Entries);
        Assert.Equal("26. Dez. bis 28. Dez.", stretch.Runs[1].When);
    }

    [Fact]
    public void Two_lanes_stay_the_same_over_two_pieces_and_the_address_carries_only_keys()
    {
        var a = E("A", At(12, 28), At(1, 4));
        var b = E("B", At(12, 30), At(1, 3));
        var first = Read(From, 8, a, b);
        var lanes = Schedule.LanesParam(first.Runs, null, From.AddDays(8));
        var parsed = Schedule.ParseLanes(Uri.UnescapeDataString(lanes["&lanes=".Length..]));
        Assert.Equal(Agenda.LanesOf(first.Runs), parsed);
        Assert.DoesNotContain("A\"", lanes);
        // the next piece alone would give B the first lane were A gone; the address keeps it where it was
        var second = Read(new DateOnly(2027, 1, 1), 31, a, b);
        Assert.Equal(parsed, Agenda.LanesOf(second.Runs, parsed));
        Assert.Equal(1, Agenda.LanesOf([second.Runs.Single(r => r.Title == "B")], parsed).Values.Single());
        Assert.Empty(Schedule.ParseLanes("x:9,:1,nothing"));
    }

    [Fact]
    public void A_family_entry_has_no_way_and_a_cancelled_one_none_at_all()
    {
        var stretch = Read(From, 8, E("Theirs", At(12, 24), At(12, 28), mine: false), E("Gone", At(12, 24), At(12, 28), state: "cancelled"));
        var run = Assert.Single(stretch.Runs);
        Assert.Null(run.Href);
    }
}

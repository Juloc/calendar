using Base.Ui;
using Calendar.Pages;

namespace Calendar.Tests;

/// <summary>Where the Changes page parts into its two columns.</summary>
public class ChangeColumnsTests
{
    private static ChangeCard Of(int day, int rows, bool run = false) => new(new DateOnly(2026, 12, day), [.. Enumerable.Range(0, rows).Select(_ => (IComponent)new Text("row (example)"))], run);

    [Fact]
    public void Two_days_part_between_the_days()
    {
        Assert.Equal(2, ChangeColumns.Split([Of(22, 4, true), Of(22, 2), Of(21, 3)]));
    }

    [Fact]
    public void A_heavy_day_is_not_cut_while_another_day_is_there_and_one_day_parts_between_its_cards()
    {
        Assert.Equal(2, ChangeColumns.Split([Of(22, 6, true), Of(22, 5), Of(21, 1)]));
        Assert.Equal(1, ChangeColumns.Split([Of(22, 6, true), Of(22, 5)]));
    }

    [Fact]
    public void One_long_card_of_single_changes_is_cut_in_two_and_a_run_never_is()
    {
        var singles = new List<ChangeCard> { Of(22, 5) };
        Assert.Equal(1, ChangeColumns.Split(singles));
        Assert.Equal([3, 2], singles.Select(c => c.Rows.Count));
        var run = new List<ChangeCard> { Of(22, 8, true) };
        Assert.Equal(1, ChangeColumns.Split(run));
        Assert.Single(run);
    }
}

using Calendar.Entries;

namespace Calendar.Tests;

/// <summary>Which block says that it lies on another entry (pure; made-up titles).</summary>
public class ClashTests
{
    private static EntryDto E(string title, int from, int to, string origin = "hand", bool mine = true, bool readOnly = false, bool busy = true, string state = "planned", bool allDay = false) =>
        new(Guid.NewGuid(), title.Length == 0 ? null : title, new DateTimeOffset(2027, 3, 10, from, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 3, 10, to, 0, 0, TimeSpan.Zero), allDay, busy, origin, "event", readOnly, true, mine,
            false, false, state, null);

    private static (string On, string Under)[] Found(params EntryDto[] entries) =>
        [.. Clashes.Find(entries).Select(x => (entries.Single(e => e.Id == x.Key.Id).Title!, x.Value.Title!)).Order()];

    [Fact]
    public void The_sign_stands_on_one_block_the_planners_else_the_later_one()
    {
        Assert.Equal([("Run", "Dentist")], Found(E("Run", 9, 11, "routine"), E("Dentist", 10, 12)));
        Assert.Equal([("Run", "Dentist")], Found(E("Dentist", 9, 11), E("Run", 10, 12, "task")));
        Assert.Equal([("Call", "Dentist")], Found(E("Dentist", 9, 11), E("Call", 10, 12)));
        // of two planned blocks the later one
        Assert.Equal([("Read", "Run")], Found(E("Run", 9, 11, "routine"), E("Read", 10, 12, "task")));
        // an entry that cannot be changed never carries it: the person's own one does, also when it is the earlier
        Assert.Equal([("Call", "School")], Found(E("Call", 9, 11), E("School", 10, 12, "google", readOnly: true)));
        Assert.Empty(Found(E("School", 9, 11, "google", readOnly: true), E("Club", 10, 12, "google", readOnly: true)));
    }

    [Fact]
    public void Free_done_skipped_all_day_touching_and_hidden_ones_do_not_clash()
    {
        Assert.Empty(Found(E("Run", 9, 10, "routine"), E("Dentist", 10, 11)));
        Assert.Empty(Found(E("Run", 9, 11, "routine"), E("Note", 10, 12, readOnly: true, busy: false)));
        Assert.Empty(Found(E("Run", 9, 11, "routine", state: "done"), E("Dentist", 10, 12)));
        Assert.Empty(Found(E("Run", 9, 11, "routine"), E("Dentist", 10, 12, state: "skipped")));
        Assert.Empty(Found(E("Run", 9, 11, "routine"), E("Holiday", 0, 23, allDay: true)));
        Assert.Empty(Found(E("Run", 9, 11, "routine"), E("", 10, 12, "family", mine: false, readOnly: true)));
        Assert.Equal([("Run", "Ben")], Found(E("Run", 9, 11, "routine"), E("Ben", 10, 12, "family", mine: false, readOnly: true)));
    }
}

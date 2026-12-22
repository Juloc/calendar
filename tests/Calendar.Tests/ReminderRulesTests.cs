using Calendar.Entries;
using Calendar.Reminders;

namespace Calendar.Tests;

/// <summary>When a reminder is due: pure, with a given "now".</summary>
public class ReminderRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 14, 7, 0, 0, TimeSpan.Zero);

    private static EntryRow Row(DateTimeOffset start, int? remind, string? recur = null, DateOnly[]? ex = null, string state = "planned") =>
        new(Guid.NewGuid(), Guid.NewGuid(), null, null, null, null, "hand", "event", "x (example)", start, start.AddHours(1), false, "Europe/Berlin", true, true, false, state, null, false, null, null, null, recur, ex, remind is { } m ? [m] : []);

    [Fact]
    public void A_single_entry_is_due_at_its_start_minus_the_minutes_for_15_minutes_only()
    {
        Assert.Single(ReminderRules.Due([Row(Now.AddMinutes(30), 30)], Now));                       // due exactly now
        Assert.Single(ReminderRules.Due([Row(Now.AddMinutes(20), 30)], Now));                       // due 10 minutes ago: still sent
        Assert.Empty(ReminderRules.Due([Row(Now.AddMinutes(10), 30)], Now));                        // due 20 minutes ago: dropped, not sent late
        Assert.Empty(ReminderRules.Due([Row(Now.AddMinutes(31), 30)], Now));                        // not yet
        Assert.Single(ReminderRules.Due([Row(Now, 0)], Now));                                       // at the start
        Assert.Empty(ReminderRules.Due([Row(Now.AddMinutes(30), null)], Now));                      // no reminder
        Assert.Empty(ReminderRules.Due([Row(Now.AddMinutes(30), 30, state: "cancelled")], Now));
    }

    [Fact]
    public void A_series_is_due_for_the_occurrence_that_is_near_and_a_taken_out_one_is_not()
    {
        var first = Now.AddDays(-14).AddHours(1);          // Mondays 08:00 Berlin
        var due = ReminderRules.Due([Row(first, 60, "FREQ=WEEKLY")], Now);
        var d = Assert.Single(due);
        Assert.Equal(new DateOnly(2026, 12, 14), d.Date);
        Assert.Equal(Now, d.DueAt);
        Assert.Empty(ReminderRules.Due([Row(first, 60, "FREQ=WEEKLY", [new DateOnly(2026, 12, 14)])], Now));
        Assert.Empty(ReminderRules.Due([Row(first, 60, "FREQ=WEEKLY")], Now.AddMinutes(20)));          // 20 minutes late: dropped
    }

    [Fact]
    public void A_reminder_of_a_week_before_is_found()
    {
        var start = Now.AddDays(7);
        Assert.Single(ReminderRules.Due([Row(start, 10080)], Now));
    }
}

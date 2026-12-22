using Base.Data;

namespace Calendar.Tests;

public sealed class PersonCardTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task The_person_page_says_only_yes_or_no_and_a_number()
    {
        await using var w = await PlanWorld.StartAsync();
        await w.Db.Data.ExecAsync("update google_calendar set summary = 'Secret calendar name', shared_with_family = true, is_own = false where user_id = $1", Ct, w.Ben.Id);
        var page = await w.Anna.GetPageAsync("/people/" + w.Ben.Id);
        Assert.Contains("Geteilte Kalender", page);
        Assert.Contains("Nicht verbunden", page);
        Assert.DoesNotContain("Secret calendar name", page);
    }
}

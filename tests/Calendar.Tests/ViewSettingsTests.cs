using Base.Service;
using Calendar.Services;
using Calendar.Views;

namespace Calendar.Tests;

/// <summary>The view choices of the calendar (weekend, days of the days view, done blocks): each person's own, with defaults.</summary>
public class ViewSettingsTests
{
    [Fact]
    public async Task A_persons_choices_never_change_another_persons_and_what_is_left_out_stays()
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        var ben = await TestPeople.PersonAsync(app, "ben", "member");

        Assert.Equal(ViewSettings.Defaults, (await anna.Run(app.Svc<ReadViewSetup>(), new None())).Value.View);
        Assert.True((await anna.Run(app.Svc<SetViewSettings>(), new ViewChoiceInput(Weekend: false))).Ok);
        Assert.True((await anna.Run(app.Svc<SetViewSettings>(), new ViewChoiceInput(Days: 5))).Ok);
        Assert.True((await ben.Run(app.Svc<SetViewSettings>(), new ViewChoiceInput(Done: false))).Ok);

        Assert.Equal(new ViewSettings(false, 5, true), (await anna.Run(app.Svc<ReadViewSetup>(), new None())).Value.View);
        Assert.Equal(new ViewSettings(true, 3, false), (await ben.Run(app.Svc<ReadViewSetup>(), new None())).Value.View);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(8)]
    [InlineData(0)]
    public async Task A_number_of_days_outside_2_to_7_is_refused(int days)
    {
        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var anna = await TestPeople.PersonAsync(app, "anna", "admin");
        Assert.False((await anna.Run(app.Svc<SetViewSettings>(), new ViewChoiceInput(Days: days))).Ok);
        Assert.Equal(3, (await anna.Run(app.Svc<ReadViewSetup>(), new None())).Value.View.Days);
    }
}

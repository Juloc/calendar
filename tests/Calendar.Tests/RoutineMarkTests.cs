using System.Text.Json;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Plans;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>The colour and symbol of a routine (ARCHITECTURE.md 4.8).</summary>
public class RoutineMarkTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Theory]
    [InlineData("Spaziergang (example)", "map-pin")]
    [InlineData("Morning walk", "map-pin")]
    [InlineData("Lesen", "book")]
    [InlineData("Read a book", "book")]
    [InlineData("Training", "bolt")]
    [InlineData("Sport", "bolt")]
    [InlineData("Dehnen", "activity")]
    [InlineData("Yoga", "activity")]
    [InlineData("Klavier üben", "music")]
    [InlineData("Gitarre", "music")]
    [InlineData("Wohnung putzen", "spark")]
    [InlineData("Clean the desk", "spark")]
    [InlineData("Pause", "timer")]
    [InlineData("Coffee break", "timer")]
    [InlineData("Schlafenszeit", "moon")]
    [InlineData("Abendrunde", "moon")]
    [InlineData("Bread for the week", "check-circle")]
    [InlineData("Transport (example)", "check-circle")]
    public void The_symbol_follows_a_word_of_the_title(string title, string icon) => Assert.Equal(icon, RoutineMarks.IconFor(title));

    [Fact]
    public void Colours_are_given_in_the_order_of_creation_never_red_and_twice_only_when_all_are_taken()
    {
        var all = Enumerable.Range(0, 11).Select(i => new StoredMark(Guid.NewGuid(), "x", i == 3 ? 2 : null, i == 4 ? "star" : null)).ToList();
        var marks = RoutineMarks.Effective(all);
        var colours = all.Select(r => marks[r.Id].Colour).ToList();
        Assert.Equal(colours, all.Select(r => RoutineMarks.Effective(all)[r.Id].Colour));
        Assert.DoesNotContain(8, colours);
        Assert.Equal(2, colours[3]);                                                            // its own stays
        Assert.Equal(9, colours.Take(9).Distinct().Count());                                   // nine colours, one each, while some are free
        Assert.All(colours.Skip(9), c => Assert.Contains(c, colours.Take(9)));
        Assert.Equal("star", marks[all[4].Id].Icon);
        Assert.All(RoutineMarks.Icons, i => Assert.Matches("^[a-z-]+$", i));
    }

    [Fact]
    public async Task The_page_stores_a_mark_the_ai_cannot_and_a_change_keeps_it()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var made = await w.AddRoutine(w.Anna, PlanWorld.Walk() with { Colour = 6, Icon = "star" });
        async Task<RoutineRow> Read() => PlanWorld.Ok(await w.Anna.Run(w.Svc<ReadRoutines>(), new None())).Single().Routine;
        Assert.Equal((6, "star"), ((await Read()).Colour, (await Read()).Icon));

        PlanWorld.Ok(await w.Anna.Run(w.Svc<UpdateRoutine>(), new UpdateRoutineInput(made.Id, PlanWorld.Walk("Walk again (example)"))));          // a change that says nothing of the mark
        Assert.Equal((6, "star"), ((await Read()).Colour, (await Read()).Icon));

        PlanWorld.Ok(await w.Anna.Run(w.Svc<UpdateRoutine>(), new UpdateRoutineInput(made.Id, PlanWorld.Walk() with { SetMark = true })));          // "none" chosen: the default again
        Assert.Equal((0, "map-pin"), ((await Read()).Colour, (await Read()).Icon));
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from routine where colour is null and icon is null", Ct));

        Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<AddRoutine>(), PlanWorld.Walk() with { Colour = 10 })).Error!.Kind);
        Assert.Equal(ErrorKind.Invalid, (await w.Anna.Run(w.Svc<AddRoutine>(), PlanWorld.Walk() with { Icon = "no-such" })).Error!.Kind);
    }

    [Fact]
    public void The_mark_is_no_part_of_what_a_tool_reads_or_says()
    {
        var json = JsonSerializer.Serialize(new RoutineRequest("x", Colour: 3, Icon: "star", SetMark: true), JsonSerializerOptions.Web);
        Assert.DoesNotContain("colour", json);
        Assert.DoesNotContain("icon", json);
        var back = JsonSerializer.Deserialize<RoutineRequest>("""{"title":"x","colour":3,"icon":"star","setMark":true}""", JsonSerializerOptions.Web)!;
        Assert.Equal((null, null, false), (back.Colour, back.Icon, back.SetMark));
    }
}

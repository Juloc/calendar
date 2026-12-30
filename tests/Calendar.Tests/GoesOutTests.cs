using Base.Service;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>A write tool that does not say whether it goes out asks every time (TOOL-03), so every write says it.</summary>
public sealed class GoesOutTests
{
    [Fact]
    public async Task Every_write_tool_says_whether_it_goes_out()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);

        var unsaid = w.App.Services.GetServices<IService>().Where(s => ToolMarks.IsTool(s.GetType()) && !s.Info.IsRead && s.Info.GoesOut is null).Select(s => s.GetType().Name).Order().ToList();

        Assert.Empty(unsaid);
    }
}

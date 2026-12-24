// Made from the base (templates/app/tests/PageBudgetTests.cs, base 1.4.0): the budgets of every page of the app, by count (the gate of CI). It is run on the app's own TestApp and test database.
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using Base.Data;
using Base.Ui;

namespace Calendar.Tests;

/// <summary>
/// Every page of the app that has a fixed address is asked once, as an administrator (who holds every permission), with the rows of <c>budget-seed.sql</c> behind it (10 000 entries, a dense week of today, notices). Its service calls, its
/// trips to the database and the size of its HTML are read from the answer's headers and compared with the budgets the page declares (<c>[Budget]</c>; the default is 3 calls, 3 trips and 100 kB). A page that asks in a loop, or draws every
/// row, is red here. Milliseconds are measured by the walkthrough of <c>base/tools/check.sh</c>, never asserted here. Pages with a value in their address (an id) are walked by the walkthrough.
/// </summary>
public partial class PageBudgetTests
{
    [GeneratedRegex(@"calls=(\d+), trips=(\d+), statements=(\d+), bytes=(\d+)")]
    private static partial Regex Counts();

    [GeneratedRegex(@"calls=(\d+), trips=(\d+), kb=(\d+)")]
    private static partial Regex Budget();

    [Fact]
    public async Task Every_page_with_a_fixed_address_keeps_its_budgets_with_10000_rows()
    {
        var routes = typeof(Program).Assembly.GetTypes()
            .Select(t => t.GetCustomAttribute<PageAttribute>())
            .Where(a => a is not null && !a.Route.Contains('{') && !a.IsPublic)
            .Select(a => a!.Route).Distinct().Order().ToList();
        // every view of the calendar and both views of the routines: one page each, its budget holds for all of them
        routes.AddRange(["/?view=3day", "/?view=week&family=1", "/?view=month&family=1", "/?view=year&family=1", "/?view=agenda&family=1", "/?view=day&family=1", "/plan?w=2026-12-14"]);
        Assert.NotEmpty(routes);

        await using var db = await TestDb.CreateAsync();
        using var app = new TestApp(db);
        var admin = await TestPeople.PersonAsync(app, "anna", "admin");
        // one statement after the other: the file ends each with a semicolon at the end of a line
        foreach (var statement in (await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "budget-seed.sql"))).ReplaceLineEndings("\n").Split(";\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            await db.Data.ExecAsync(statement, CancellationToken.None, admin.Id);

        var asked = 0;
        var answered = new List<string>();
        foreach (var route in routes)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, route);
            request.Headers.Add("Cookie", admin.Cookie);
            var response = await admin.Http.SendAsync(request);
            if (response.StatusCode != HttpStatusCode.OK) continue;       // an address that only takes a form (a post) or leads on: the walkthrough sees it
            asked++;
            answered.Add(route);
            var header = response.Headers.GetValues("X-Base-Counts").Single();
            var counts = Counts().Match(header);
            var budget = Budget().Match(response.Headers.GetValues("X-Base-Budget").Single());
            Assert.True(counts.Success && budget.Success, $"{route}: X-Base-Counts or X-Base-Budget is missing");
            Assert.True(int.Parse(counts.Groups[1].Value) <= int.Parse(budget.Groups[1].Value), $"{route}: {counts.Groups[1]} service calls, budget {budget.Groups[1]}");
            Assert.True(int.Parse(counts.Groups[2].Value) <= int.Parse(budget.Groups[2].Value), $"{route}: {counts.Groups[2]} trips to the database, budget {budget.Groups[2]}");
            Assert.True(int.Parse(counts.Groups[4].Value) <= int.Parse(budget.Groups[3].Value) * 1000, $"{route}: {counts.Groups[4]} bytes of HTML, budget {budget.Groups[3]} kB");
            // PERF-02: every connection of the request is counted. A page whose Execute service opens its own connection (fconns) must declare a [Budget], with the reason as a comment
            var own = int.Parse(Regex.Match(header, @"fconns=(\d+)").Groups[1].Value);
            Assert.True(own == 0 || response.Headers.GetValues("X-Base-Budget").Single().Contains("declared=1"), $"{route}: {own} connection(s) of its own behind an Execute service and no [Budget] that says why");
        }
        Assert.True(asked > 0, "no page answered 200: the test asked nothing");
        // the daily-use views must be among the pages that were asked (a route that moved or a page that answered otherwise must not slip through)
        foreach (var view in new[] { "/", "/?view=week&family=1", "/?view=month&family=1", "/?view=year&family=1", "/?view=agenda&family=1", "/plan" }) Assert.Contains(view, answered);
    }
}

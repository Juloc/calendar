using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Google;
using Calendar.Tasks;

namespace Calendar.Tests;

/// <summary>
/// What the person does with the tasks read from Google Tasks (work package 4 of docs/migration-1.0.md): only the person's accept makes a task, and the person may change it or refuse. The rows are put into the table the way the read-in makes
/// them; the read itself (the second consent, reading only, idempotent) needs the Google token and waits for package 7 (TaskImportGoogleTests, not in the build).
/// </summary>
public class TaskImportTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static void Is<T>(ErrorKind kind, Result<T> r) => Assert.Equal(kind, r.Error?.Kind);

    private static async Task<List<ImportRow>> Rows(PlanWorld w, Person p, string? state = null) => Ok(await p.Run(w.Svc<ReadTaskImport>(), new(state))).Items.ToList();

    [Fact]
    public async Task The_state_of_the_read_in_counts_the_rows_of_each_state_and_is_private()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        await ImportKit.ReadAsync(w.Db, w.Anna);
        var state = Ok(await w.Anna.Run(w.Svc<ReadTaskImportState>(), new None()));
        Assert.False(state.Connected);                                                                                       // no Google here
        Assert.False(state.HasPermission);
        Assert.Equal(4, state.Counts["new"]);
        Assert.Empty(Ok(await w.Ben.Run(w.Svc<ReadTaskImportState>(), new None())).Counts);
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<ReadTaskImport>(), new("gone")));
        Assert.Equal(2, Ok(await w.Anna.Run(w.Svc<ReadTaskImport>(), new(Limit: 2))).Items.Count);
    }

    [Fact]
    public void The_client_has_no_way_to_write_to_Google_Tasks()
    {
        var root = Path.Combine(AppContext.BaseDirectory);
        for (var d = new DirectoryInfo(AppContext.BaseDirectory); d is not null; d = d.Parent) if (File.Exists(Path.Combine(d.FullName, "Calendar.slnx"))) root = d.FullName;
        var text = File.ReadAllText(Path.Combine(root, "src", "Calendar", "Google", "GoogleClient.cs"));
        var a = text.IndexOf("Google Tasks: reads only", StringComparison.Ordinal);
        var b = text.IndexOf("writes (see the class remark)", StringComparison.Ordinal);
        var section = text[a..b];
        Assert.Contains("HttpMethod.Get", section);
        foreach (var verb in new[] { "HttpMethod.Post", "HttpMethod.Put", "HttpMethod.Delete", "HttpMethod.Patch", "WriteAsync" }) Assert.DoesNotContain(verb, section);
        var wide = GoogleScopes.Compare(string.Join(' ', GoogleScopes.Wanted) + " " + GoogleScopes.TasksRead + " https://www.googleapis.com/auth/tasks");   // the writing tasks scope is still refused
        Assert.Equal(["https://www.googleapis.com/auth/tasks"], wide.Extra);
        var fine = GoogleScopes.Compare(string.Join(' ', GoogleScopes.Wanted) + " " + GoogleScopes.TasksRead);
        Assert.Empty(fine.Missing); Assert.Empty(fine.Extra);
    }

    [Fact]
    public async Task Only_the_persons_accept_makes_a_task_and_the_person_may_change_it_or_refuse()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        await ImportKit.ReadAsync(w.Db, w.Anna);
        var rows = await Rows(w, w.Anna);
        Assert.Equal(4, rows.Count);
        Assert.All(rows, r => Assert.Equal("new", r.State));
        Guid Id(string title) => rows.Single(r => r.Title == title).Id;
        var tap = Id("Fix the leaking tap (example)");
        var checkup = Id("Book a check-up (example)");

        var ok = Ok(await w.Anna.Run(w.Svc<AcceptTaskImport>(), new(tap, Minutes: 45, AreaName: "House", Priority: 1)));            // the area is new: the accept makes it
        Assert.Equal("google_tasks", ok.Source);
        Assert.Equal(45, ok.Minutes);
        Assert.Equal("washer is in the drawer", ok.Note);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from area where lower(name) = 'house'", Ct));
        Is(ErrorKind.NotFound, await w.Anna.Run(w.Svc<AcceptTaskImport>(), new(tap, Minutes: 45)));                                  // once
        Is(ErrorKind.NotFound, await w.Ben.Run(w.Svc<AcceptTaskImport>(), new(checkup, Minutes: 20)));                               // not Ben's
        Is(ErrorKind.NotFound, await w.Ben.Run(w.Svc<SkipTaskImport>(), checkup));

        var benArea = Ok(await w.Ben.Run(w.Svc<AddArea>(), new("Health", null))).Id.ToString();
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AcceptTaskImport>(), new(checkup, Minutes: 20, AreaId: benArea)));
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AcceptTaskImport>(), new(checkup, Minutes: 1)));
        var odd = Id("something odd 3 h (example)");
        Ok(await w.Anna.Run(w.Svc<SkipTaskImport>(), odd));
        Is(ErrorKind.NotFound, await w.Anna.Run(w.Svc<SkipTaskImport>(), odd));
        Assert.Equal(2, (await Rows(w, w.Anna, "new")).Count);
        Assert.Single(await Rows(w, w.Anna, "accepted"));
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from task", Ct));                                          // only the one that was accepted
        Assert.Equal(0, Ok(await w.Anna.Run(w.Svc<AcceptAllTaskImport>(), new None())).Made);                                        // nothing was proposed: nothing is accepted for the person
    }

    [Fact]
    public async Task A_failed_accept_leaves_the_row_to_decide_and_two_accepts_at_once_make_one_task()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        await ImportKit.ReadAsync(w.Db, w.Anna);
        var row = (await Rows(w, w.Anna)).First();
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AcceptTaskImport>(), new(row.Id, DueOn: "not a date")));
        Assert.Equal("new", (await Rows(w, w.Anna)).Single(r => r.Id == row.Id).State);                                             // nothing was claimed
        var both = await Task.WhenAll(w.Anna.Run(w.Svc<AcceptTaskImport>(), new(row.Id)), w.Anna.Run(w.Svc<AcceptTaskImport>(), new(row.Id)));
        Assert.Single(both, r => r.Ok);
        Assert.Equal(1, await w.Db.Data.ScalarAsync<long>("select count(*) from task", Ct));                                          // one row, one task
    }
}

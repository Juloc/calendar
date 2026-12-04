using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Tasks;

namespace Calendar.Tests;

/// <summary>
/// Areas and tasks (work package 4 of docs/migration-1.0.md): validation, who sees what, paging, filters, state. They were the endpoint tests of 0.x: the same assertions, asked of the services as a person.
/// </summary>
public class TaskTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static TaskRequest Task_(string title = "Call the office (example)", int minutes = 20, string? due = null, string? area = null, int priority = 2, bool split = false, string? notBefore = null) =>
        new(title, null, minutes, null, split, due, notBefore, priority, area);

    private static T Ok<T>(Result<T> r) { Assert.True(r.Ok, r.Error?.Code); return r.Value; }
    private static void Is<T>(ErrorKind kind, Result<T> r) => Assert.Equal(kind, r.Error?.Kind);

    [Fact]
    public async Task Areas_are_checked_unique_per_person_and_private()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var made = Ok(await w.Anna.Run(w.Svc<AddArea>(), new("House", 120)));
        var duplicate = await w.Anna.Run(w.Svc<AddArea>(), new("house", null));                                                           // the same name, any case
        Is(ErrorKind.Conflict, duplicate);
        Assert.Equal("area.exists", duplicate.Error!.Code);
        Ok(await w.Ben.Run(w.Svc<AddArea>(), new("House", null)));                                                                       // another person may use it
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AddArea>(), new("", null)));
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AddArea>(), new("X", 400)));
        Assert.DoesNotContain(Ok(await w.Ben.Run(w.Svc<ReadAreas>(), new None())), a => a.Id == made.Id || a.Hue == 120);
        Is(ErrorKind.NotFound, await w.Ben.Run(w.Svc<UpdateArea>(), new(made.Id, "Mine", 5)));
        Is(ErrorKind.NotFound, await w.Ben.Run(w.Svc<DeleteArea>(), made.Id));
        Assert.Equal("Home", Ok(await w.Anna.Run(w.Svc<UpdateArea>(), new(made.Id, "Home", 30))).Name);
        for (var i = 0; i < 18; i++) await w.Db.Data.ExecAsync("insert into area (id, user_id, name) values ($1, $2, $3)", Ct, Guid.NewGuid(), w.Anna.Id, "F" + i);
        var other = Ok(await w.Anna.Run(w.Svc<AddArea>(), new("Other", null)));                                                          // 20 in all now
        var tooMany = await w.Anna.Run(w.Svc<AddArea>(), new("One too many", null));
        Is(ErrorKind.Conflict, tooMany);
        Assert.Equal("area.too_many", tooMany.Error!.Code);
        var clash = await w.Anna.Run(w.Svc<UpdateArea>(), new(other.Id, "home", 30));                                                     // another area has this name
        Assert.Equal("area.exists", clash.Error?.Code);
    }

    [Fact]
    public async Task Tasks_are_validated_private_and_never_take_an_area_of_somebody_else()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var area = Ok(await w.Anna.Run(w.Svc<AddArea>(), new("Health", null))).Id.ToString();
        var benArea = Ok(await w.Ben.Run(w.Svc<AddArea>(), new("Health", null))).Id.ToString();
        var made = Ok(await w.Anna.Run(w.Svc<AddTask>(), Task_(area: area, due: "2026-12-18")));
        Assert.Equal(20, made.Minutes);
        var id = made.Id;

        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AddTask>(), Task_(area: benArea)));                                                  // an area of the other person
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AddTask>(), Task_(title: "")));
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AddTask>(), Task_(minutes: 2)));
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AddTask>(), Task_(minutes: 9000)));
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AddTask>(), Task_(due: "not a date")));
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AddTask>(), Task_(priority: 7)));
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<AddTask>(), Task_("X", due: "2026-12-01", notBefore: "2026-12-05")));
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<UpdateTask>(), new(id, "X", null, 30, null, null, null, null, null, benArea)));       // nor when it is changed

        Is(ErrorKind.NotFound, await w.Ben.Run(w.Svc<ReadTask>(), id));
        var task = Task_();
        Is(ErrorKind.NotFound, await w.Ben.Run(w.Svc<UpdateTask>(), new(id, task.Title, null, task.Minutes, null, null, null, null, null, null)));
        Is(ErrorKind.NotFound, await w.Ben.Run(w.Svc<DeleteTask>(), id));
        Is(ErrorKind.NotFound, await w.Ben.Run(w.Svc<SetTaskState>(), new(id, "done")));
        Assert.Empty(Ok(await w.Ben.Run(w.Svc<ReadTasks>(), new())).Items);
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<SetTaskState>(), new(id, "gone")));

        var done = Ok(await w.Anna.Run(w.Svc<SetTaskState>(), new(id, "done")));
        Assert.Equal("done", done.State);
        Assert.NotEqual(default, done.CreatedAt);
        Ok(await w.Anna.Run(w.Svc<DeleteArea>(), Guid.Parse(area)));
        Assert.Null(Ok(await w.Anna.Run(w.Svc<ReadTask>(), id)).AreaId);                                                                 // deleting an area leaves the task without one
    }

    [Fact]
    public async Task The_inbox_comes_in_pages_and_can_be_filtered()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        var area = Ok(await w.Anna.Run(w.Svc<AddArea>(), new("House", null))).Id.ToString();
        for (var i = 0; i < 5; i++) Ok(await w.Anna.Run(w.Svc<AddTask>(), Task_("T" + i, area: i < 2 ? area : null, due: i == 0 ? DateTime.UtcNow.AddDays(2).ToString("yyyy-MM-dd") : null)));
        Page<TaskRow> Items(Result<Page<TaskRow>> r) => Ok(r);
        var first = Items(await w.Anna.Run(w.Svc<ReadTasks>(), new(Limit: 2)));
        Assert.Equal(2, first.Items.Count);
        var second = Items(await w.Anna.Run(w.Svc<ReadTasks>(), new(Limit: 2, Cursor: first.Next)));
        Assert.Equal(2, second.Items.Count);
        Assert.DoesNotContain(second.Items, x => first.Items.Any(y => y.Id == x.Id));
        async Task<int> Count(TaskQuery q) => Items(await w.Anna.Run(w.Svc<ReadTasks>(), q)).Items.Count;
        Assert.Equal(2, await Count(new(Area: area)));
        Assert.Equal(3, await Count(new(Area: "none")));
        Assert.Equal(1, await Count(new(Due: "soon")));
        Assert.Equal(4, await Count(new(Due: "none")));
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<ReadTasks>(), new(Area: "nonsense")));
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<ReadTasks>(), new(State: "gone")));
        Is(ErrorKind.Invalid, await w.Anna.Run(w.Svc<ReadTasks>(), new(Due: "tomorrow")));
        Assert.Equal(5, await Count(new(State: "open")));
    }

    [Fact]
    public async Task The_tools_and_rights_of_the_task_services_are_marked_as_planned()
    {
        await using var w = await PlanWorld.StartAsync(calendar: false);
        // reading is a tool; every write and delete is not (tasks move to todo), a delete is dangerous
        foreach (var read in new Base.Service.IService[] { w.Svc<ReadAreas>(), w.Svc<ReadTasks>(), w.Svc<ReadTask>() })
            Assert.NotNull(read.GetType().GetCustomAttributes(typeof(Base.Service.ToolAttribute), false).SingleOrDefault());
        foreach (var write in new Base.Service.IService[] { w.Svc<AddArea>(), w.Svc<UpdateArea>(), w.Svc<DeleteArea>(), w.Svc<AddTask>(), w.Svc<UpdateTask>(), w.Svc<SetTaskState>(), w.Svc<DeleteTask>() })
            Assert.NotNull(write.GetType().GetCustomAttributes(typeof(Base.Service.NoToolAttribute), false).SingleOrDefault());
        Assert.All(new Base.Service.IService[] { w.Svc<DeleteArea>(), w.Svc<DeleteTask>() }, s => Assert.Equal(Base.Service.Danger.Dangerous, s.Info.Danger));
        Assert.Equal(Base.Service.Danger.None, w.Svc<ReadTasks>().Info.Danger);
    }
}

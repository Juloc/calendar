using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Fixed;
using Calendar.Services;

namespace Calendar.Tests;

/// <summary>Birthdays on the Changes page (ARCHITECTURE.md 3.8): added, changed and deleted by the person or the AI, and taken back. Made-up names.</summary>
public class BirthdayJournalTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);

    [Fact]
    public async Task A_birthday_is_listed_and_every_change_can_be_taken_back_once_by_its_person_only()
    {
        await using var w = await PlanWorld.StartAsync();
        var anna = w.Anna;
        Task<string?> Names() => w.Db.Data.ScalarAsync<string?>("select string_agg(name || ' ' || month || '-' || day, ', ') from birthday where user_id = $1", Ct, anna.Id);
        Task<long> Dates() => w.Db.Data.ScalarAsync<long>("select count(distinct title) from entry where user_id = $1 and kind = 'birthday'", Ct, anna.Id);
        async Task<ChangeLine> Newest() => Ok(await anna.Run(w.App.Svc<ReadChanges>(), new ChangesInput())).Items[0].Lines[0];
        async Task<Result<None>> Undo(Person p, long id) => await p.Run(w.App.Svc<UndoChange>(), new UndoChangeInput(id));
        async Task Wait() => await Task.Delay(TimeSpan.FromSeconds(FixedRules.BirthdaySeconds + 0.1));          // one change a second

        var soon = DateTime.UtcNow.Date.AddDays(10);
        var made = Ok(await anna.RunVia(Via.Platform, w.App.Svc<AddFixedBirthday>(), new BirthdayInput("Paula (example)", soon.Month, soon.Day, 1990)));
        var added = await Newest();
        Assert.Equal((made.Id, "create", "Paula (example)"), (added.EntryId, added.Action, added.Title));
        Assert.StartsWith("1990-", added.Birthday);
        Assert.Equal(1, await Dates());

        await Wait();
        Ok(await anna.Run(w.App.Svc<UpdateFixedBirthday>(), new UpdateBirthdayInput(made.Id, "Paul (example)", soon.Month, soon.Day, 1990)));
        var changed = await Newest();
        Assert.Equal(("change", "Paula (example)"), (changed.Action, changed.OldTitle));
        Assert.Equal("calendar.changed_since", (await Undo(anna, added.Id)).Error!.Code);
        Assert.Equal(ErrorKind.NotFound, (await Undo(w.Ben, changed.Id)).Error!.Kind);
        Assert.Equal("calendar.only_ai_calendar", (await anna.RunVia(Via.Platform, w.App.Svc<UndoChange>(), new UndoChangeInput(changed.Id))).Error!.Code);

        await Wait();
        Ok(await anna.Run(w.App.Svc<DeleteFixedBirthday>(), made.Id));
        var deleted = await Newest();
        Assert.Equal("delete", deleted.Action);
        Assert.Equal(0, await Dates());
        var page = await anna.GetPageAsync("/changes");
        Assert.Contains("Paul (example)", page);

        Ok(await Undo(anna, deleted.Id));
        Assert.Equal($"Paul (example) {soon.Month}-{soon.Day}", await Names());
        Assert.Equal(1, await Dates());
        Assert.Equal("calendar.already_undone", (await Undo(anna, deleted.Id)).Error!.Code);
        Ok(await Undo(anna, changed.Id));
        Assert.Equal($"Paula (example) {soon.Month}-{soon.Day}", await Names());
        Ok(await Undo(anna, added.Id));
        Assert.Null(await Names());
        Assert.Equal(0, await Dates());
    }
}

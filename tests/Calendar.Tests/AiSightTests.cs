using System.Text.Json;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Plans;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// "What the AI may see" at the tool door (ARCHITECTURE.md 6.6): a caller that did not come in a browser gets of each calendar no more than its <c>ai_visibility</c> ("all", "busy", "none") allows, for the family the lower of that and what is
/// shared; the pages are unchanged. Every text here is made up.
/// </summary>
public class AiSightTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly string[] Secrets = ["Bravo", "Charlie", "Quiet", "Delta"];

    private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
    private static string Iso(DateTimeOffset t) => t.ToString("o");
    private static string Day2 => PlanWorld.TodayLocal().AddDays(2).ToString("yyyy-MM-dd");
    private static EntryRange Range(string? scope = null) => new(Iso(PlanWorld.At(1, 0)), Iso(PlanWorld.At(4, 0)), scope);
    private static string Json(object o) => JsonSerializer.Serialize(o);

    private static Task<Result<TOut>> As<TIn, TOut>(PlanWorld w, Person p, Via via, Service<TIn, TOut> service, TIn input) => p.RunVia(via, service, input);

    private static async Task<Guid> Calendar(PlanWorld w, Person p, string name, string ai, bool shared = false, string family = "none")
    {
        var id = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into google_calendar (id, user_id, google_id, summary, access_role, is_own, chosen, ai_visibility, shared_with_family, family_visibility) values ($1, $2, $3, $4, 'reader', false, true, $5, $6, $7)",
            Ct, id, p.Id, id + "@example.com", name, ai, shared, family);
        return id;
    }

    private static async Task<Guid> Event(PlanWorld w, Person p, Guid calendar, string word, int hour, bool busy = true)
    {
        var store = w.App.Services.GetRequiredService<EntryStore>();
        var gid = Guid.NewGuid().ToString("N");
        await store.InsertFromGoogleAsync(p.Id, calendar, false, "Europe/Berlin", gid, word + " title (example)", PlanWorld.At(2, hour), PlanWorld.At(2, hour + 1), false, busy, null, null,
            new EntryExtras(word + " place (example)", word + " note (example)", "tomato", null, [], []), Ct);
        return (await store.FindByGoogleAsync(p.Id, calendar, gid, Ct))!.Id;
    }

    /// <summary>Anna with a calendar of each kind: Alpha ("all", 10), Bravo ("busy", 12, and a free date Quiet at 18), Charlie ("none", 14); and a date without a calendar (16).</summary>
    private static async Task<(Guid All, Guid Busy, Guid Free, Guid None, Guid NoCalendar)> ThreeCalendars(PlanWorld w)
    {
        var all = await Calendar(w, w.Anna, "Open calendar (example)", "all");
        var busy = await Calendar(w, w.Anna, "Bravo calendar (example)", "busy");
        var none = await Calendar(w, w.Anna, "Charlie calendar (example)", "none");
        var plain = Guid.CreateVersion7();
        await w.Db.Data.ExecAsync("insert into entry (id, user_id, origin, title, starts_at, ends_at, zone, busy, readonly) values ($1, $2, 'fixed', 'Echo title (example)', $3, $4, 'Europe/Berlin', true, true)",
            Ct, plain, w.Anna.Id, PlanWorld.At(2, 16).ToUniversalTime(), PlanWorld.At(2, 17).ToUniversalTime());
        return (await Event(w, w.Anna, all, "Alpha", 10), await Event(w, w.Anna, busy, "Bravo", 12), await Event(w, w.Anna, busy, "Quiet", 18, busy: false), await Event(w, w.Anna, none, "Charlie", 14), plain);
    }

    private static bool FreeAt(FreeTimeView v, int hour) => v.Slots.Any(s => DateTimeOffset.Parse(s.Start) <= PlanWorld.At(2, hour) && DateTimeOffset.Parse(s.End) >= PlanWorld.At(2, hour + 1));

    [Theory]
    [InlineData(Via.Hub)]
    [InlineData(Via.Token)]
    [InlineData(Via.Rule)]
    public async Task The_tool_door_reads_and_searches_no_more_than_the_ai_may_see(Via via)
    {
        await using var w = await PlanWorld.StartAsync();
        var ids = await ThreeCalendars(w);

        var list = Ok(await As(w, w.Anna, via, w.Svc<ReadEntries>(), Range())).Mine;
        Assert.Equal([ids.All, ids.Busy, ids.NoCalendar], list.Select(e => e.Id));
        var open = list[0];
        Assert.Equal(("Alpha title (example)", "Alpha place (example)", "Alpha note (example)", "tomato"), (open.Title, open.Location, open.Notes, open.Color));
        Assert.Equal((null, null, null, null), (list[1].Title, list[1].Location, list[1].Notes, list[1].Color));
        Assert.Equal(PlanWorld.At(2, 12), list[1].Start);
        Assert.Equal("Echo title (example)", list[2].Title);
        Assert.All(Secrets, s => Assert.DoesNotContain(s, Json(list)));

        Assert.Equal("Alpha title (example)", Ok(await As(w, w.Anna, via, w.Svc<ReadEntry>(), ids.All)).Title);
        var masked = Ok(await As(w, w.Anna, via, w.Svc<ReadEntry>(), ids.Busy));
        Assert.Equal((null, null, null, null), (masked.Title, masked.Location, masked.Notes, masked.Color));
        Assert.Equal(ErrorKind.NotFound, (await As(w, w.Anna, via, w.Svc<ReadEntry>(), ids.Free)).Error!.Kind);
        Assert.Equal(ErrorKind.NotFound, (await As(w, w.Anna, via, w.Svc<ReadEntry>(), ids.None)).Error!.Kind);

        foreach (var word in new[] { "Alpha", "Echo" }) Assert.Single(Ok(await As(w, w.Anna, via, w.Svc<SearchEntries>(), new EntrySearch(word))).Items);
        foreach (var word in new[] { "Bravo", "Quiet", "Charlie" }) Assert.Empty(Ok(await As(w, w.Anna, via, w.Svc<SearchEntries>(), new EntrySearch(word))).Items);
        Assert.Equal(2, Ok(await As(w, w.Anna, via, w.Svc<SearchEntries>(), new EntrySearch("title"))).Items.Count);

        var free = Ok(await As(w, w.Anna, via, w.Svc<FindFreeTime>(), new FreeTimeRange(Day2, Day2, 30)));
        Assert.True(free.SomeCalendarsHidden);
        Assert.False(FreeAt(free, 10));
        Assert.False(FreeAt(free, 12));          // "only busy" counts
        Assert.True(FreeAt(free, 14));           // "nothing" is not counted, the flag says so

        var calendars = Ok(await As(w, w.Anna, via, w.Svc<ReadCalendars>(), new None()));
        Assert.Equal(["", "", "Open calendar (example)", "Plan (example)"], calendars.Select(c => c.Summary).Order(StringComparer.Ordinal));
        var none = calendars.First(c => c.AiVisibility == "none" && !c.IsOwn);
        Assert.Equal("", Ok(await As(w, w.Anna, via, w.Svc<ChooseCalendar>(), new CalendarChooseInput(none.Id, true))).Summary);
    }

    [Fact]
    public async Task The_choice_holds_on_the_calendars_the_app_made_too_and_what_is_closed_cannot_be_written_either()
    {
        await using var w = await PlanWorld.StartAsync();
        async Task<Guid> Made(string name, string ai)
        {
            var id = await Calendar(w, w.Anna, name, ai);
            await w.Db.Data.ExecAsync("update google_calendar set is_own = true, is_extra = true, access_role = 'owner' where id = $1", Ct, id);
            return id;
        }
        async Task<Guid> Hand(Guid? calendar, string title, int hour, string? kept = null)
        {
            var id = Guid.CreateVersion7();
            await w.Db.Data.ExecAsync("insert into entry (id, user_id, calendar_id, origin, title, location, starts_at, ends_at, zone, kept_calendar) values ($1, $2, $3, 'hand', $4, $4, $5, $6, 'Europe/Berlin', $7)",
                Ct, id, w.Anna.Id, calendar, title, PlanWorld.At(2, hour).ToUniversalTime(), PlanWorld.At(2, hour + 1).ToUniversalTime(), kept);
            return id;
        }
        var closed = await Hand(await Made("Charlie health (example)", "none"), "Charlie doctor (example)", 9);
        var open = await Hand(await Made("Sport (example)", "all"), "Alpha match (example)", 11);
        var kept = await Hand(null, "Quiet kept (example)", 13, "extra");          // its calendar was kept at a disconnect: closed until it is back
        var own = await w.Db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and is_own and not is_extra", Ct, w.Anna.Id);
        var planned = await Hand(own, "Bravo plan (example)", 15);

        Assert.Equal([open, planned], Ok(await As(w, w.Anna, Via.Hub, w.Svc<ReadEntries>(), Range())).Mine.Select(e => e.Id));          // "Plan" is open from the start
        await w.Db.Data.ExecAsync("update google_calendar set ai_visibility = 'busy', ai_edit = false where id = $1", Ct, own);          // turning the sight down turns the switch off
        var list = Ok(await As(w, w.Anna, Via.Hub, w.Svc<ReadEntries>(), Range())).Mine;
        Assert.Equal([open, planned], list.Select(e => e.Id));
        Assert.Equal((null, null), (list[1].Title, list[1].Location));
        Assert.All(Secrets, s => Assert.DoesNotContain(s, Json(list)));
        foreach (var word in new[] { "Charlie", "Quiet", "Bravo" }) Assert.Empty(Ok(await As(w, w.Anna, Via.Hub, w.Svc<SearchEntries>(), new EntrySearch(word))).Items);
        var names = Ok(await As(w, w.Anna, Via.Hub, w.Svc<ReadCalendars>(), new None())).Select(c => c.Summary);
        Assert.Equal(["", "", "Sport (example)"], names.Order(StringComparer.Ordinal));
        Assert.True(Ok(await As(w, w.Anna, Via.Hub, w.Svc<FindFreeTime>(), new FreeTimeRange(Day2, Day2, 30))).SomeCalendarsHidden);

        foreach (var id in new[] { closed, planned, kept })
            Assert.Equal(ErrorKind.NotFound, (await As(w, w.Anna, Via.Platform, w.Svc<DeleteEntry>(), id)).Error!.Kind);
        Assert.Equal(0L, await w.Db.Data.ScalarAsync<long>("select count(*) from entry where user_id = $1 and deleted_at is not null", Ct, w.Anna.Id));
        // seeing a calendar the person made is not writing it: that takes their switch
        Assert.Equal("calendar.not_free", (await As(w, w.Anna, Via.Platform, w.Svc<DeleteEntry>(), open)).Error!.Code);
        await w.Db.Data.ExecAsync("update google_calendar set ai_edit = true where id = (select calendar_id from entry where id = $1)", Ct, open);
        Assert.True((await As(w, w.Anna, Via.Platform, w.Svc<DeleteEntry>(), open)).Ok);
        await w.Db.Data.ExecAsync("update entry set deleted_at = now() where id = any($1)", Ct, new[] { closed, planned, kept });          // the bin tells no more than the calendar did
        var bin = Ok(await As(w, w.Anna, Via.Hub, w.Svc<ReadChanges>(), new ChangesInput(Deleted: true)));
        Assert.Equal([open, planned], bin.Items.Select(i => i.Lines[0].EntryId).OrderBy(id => id == planned));
        Assert.All(Secrets, s => Assert.DoesNotContain(s, Json(bin)));
        await w.Db.Data.ExecAsync("update entry set deleted_at = null where id = $1", Ct, closed);
        Assert.True((await w.Anna.Run(w.Svc<DeleteEntry>(), closed)).Ok);          // the person on the page may
    }

    [Fact]
    public async Task A_page_reads_everything_as_before()
    {
        await using var w = await PlanWorld.StartAsync();
        var ids = await ThreeCalendars(w);

        var list = Ok(await w.Anna.Run(w.Svc<ReadEntries>(), Range())).Mine;
        Assert.Equal([ids.All, ids.Busy, ids.None, ids.NoCalendar, ids.Free], list.Select(e => e.Id));
        Assert.Equal(("Bravo title (example)", "Bravo place (example)", "Bravo note (example)", "tomato"), (list[1].Title, list[1].Location, list[1].Notes, list[1].Color));
        Assert.Equal("Charlie title (example)", Ok(await w.Anna.Run(w.Svc<ReadEntry>(), ids.None)).Title);
        foreach (var word in new[] { "Alpha", "Bravo", "Quiet", "Charlie" }) Assert.Single(Ok(await w.Anna.Run(w.Svc<SearchEntries>(), new EntrySearch(word))).Items);
        var free = Ok(await w.Anna.Run(w.Svc<FindFreeTime>(), new FreeTimeRange(Day2, Day2, 30)));
        Assert.False(free.SomeCalendarsHidden);
        Assert.False(FreeAt(free, 14));
        Assert.Contains(Ok(await w.Anna.Run(w.Svc<ReadCalendars>(), new None())), c => c.Summary == "Charlie calendar (example)");
    }

    [Theory]
    [InlineData(Via.Hub)]
    [InlineData(Via.Token)]
    public async Task The_family_shows_the_lower_of_what_the_ai_may_see_and_what_is_shared(Via via)
    {
        await using var w = await PlanWorld.StartAsync();
        async Task Ben(string word, string ai, string family, int hour) => await Event(w, w.Ben, await Calendar(w, w.Ben, word + " calendar (example)", ai, true, family), word, hour);
        await Ben("Alpha", "all", "all", 9);
        await Ben("Bravo", "busy", "all", 11);
        await Ben("Quiet", "all", "busy", 13);
        await Ben("Charlie", "none", "all", 15);
        await Ben("Delta", "all", "none", 17);

        var family = Ok(await As(w, w.Anna, via, w.Svc<ReadEntries>(), Range("family"))).Family;
        Assert.Equal(["Alpha title (example)", null, null], family.Select(e => e.Title));
        Assert.Equal([PlanWorld.At(2, 9), PlanWorld.At(2, 11), PlanWorld.At(2, 13)], family.Select(e => e.Start));
        Assert.All(Secrets, s => Assert.DoesNotContain(s, Json(family)));
        var free = Ok(await As(w, w.Anna, via, w.Svc<FindFreeTime>(), new FreeTimeRange(Day2, Day2, 30)));
        Assert.False(FreeAt(free, 11));
        Assert.True(FreeAt(free, 15));
        Assert.False(free.SomeCalendarsHidden);          // the flag is about the person's own calendars

        var page = Ok(await w.Anna.Run(w.Svc<ReadEntries>(), Range("family"))).Family;
        Assert.Equal(["Alpha title (example)", "Bravo title (example)", null, "Charlie title (example)"], page.Select(e => e.Title));
    }

    [Theory]
    [InlineData(Via.Hub)]
    [InlineData(Via.Token)]
    public async Task Hints_and_overview_carry_no_hidden_title_or_time(Via via)
    {
        await using var w = await PlanWorld.StartAsync();
        await ThreeCalendars(w);
        foreach (var hour in new[] { 10, 12, 14 })          // a planned block on each of the three dates
            await w.Db.Data.ExecAsync("insert into entry (id, user_id, calendar_id, origin, kind, title, starts_at, ends_at, zone, busy) values ($1, $2, $3, 'routine', 'routine', $4, $5, $6, 'Europe/Berlin', true)",
                Ct, Guid.CreateVersion7(), w.Anna.Id, w.AnnaCal, $"Walk {hour} (example)", PlanWorld.At(2, hour).ToUniversalTime(), PlanWorld.At(2, hour + 1).ToUniversalTime());

        var hints = Ok(await As(w, w.Anna, via, w.Svc<ReadHints>(), new HintRange(Day2, Day2))).Warnings.Where(h => h.Kind == "overlap").ToList();
        Assert.Equal([("Walk 10 (example)", "Alpha title (example)"), ("Walk 12 (example)", null)], hints.Select(h => (h.Title!, h.Other)));
        var overview = Json(Ok(await As(w, w.Anna, via, w.Svc<ReadOverview>(), new DayInput(Day2))));
        Assert.Contains("Alpha", overview);
        Assert.All(Secrets, s => Assert.DoesNotContain(s, overview));
        Assert.DoesNotContain("14:00 ", overview.Replace("14:00 Walk", ""));

        Assert.Equal(3, Ok(await w.Anna.Run(w.Svc<ReadHints>(), new HintRange(Day2, Day2))).Warnings.Count(h => h.Kind == "overlap"));
        Assert.Contains("Bravo", Json(Ok(await w.Anna.Run(w.Svc<ReadOverview>(), new DayInput(Day2)))));

        // a stored wording may be older than the person's choice: the AI gets the plain lines made now
        await w.Db.Data.ExecAsync("insert into day_overview (user_id, day, text, made_by) values ($1, $2, 'Charlie stored (example)', 'ai')", Ct, w.Anna.Id, PlanWorld.TodayLocal().AddDays(2));
        Assert.DoesNotContain("Charlie", Json(Ok(await As(w, w.Anna, via, w.Svc<ReadOverview>(), new DayInput(Day2)))));
        Assert.Equal("Charlie stored (example)", Ok(await w.Anna.Run(w.Svc<ReadOverview>(), new DayInput(Day2))).Text);
    }

    /// <summary>Every tool that reads was looked at for what it tells of a calendar (ARCHITECTURE.md 6.6). A new one fails here until it was: then it is added.</summary>
    [Fact]
    public void Every_reading_tool_was_reviewed_for_what_the_ai_may_see()
    {
        string[] reviewed =
        [
            // filtered by AiSight
            "find_free_time", "read_calendars", "read_entries", "read_entry", "read_hints", "read_overview", "search_entries",
            // nothing of a calendar that is read: the own calendar, the person's own routines, feeds, birthdays and settings
            "read_changes", "read_fixed_birthdays", "read_fixed_sources", "read_notices", "read_plan_run", "read_plan_runs", "read_plan_settings", "read_plan_state", "read_routines",
        ];
        var reading = typeof(ReadEntries).Assembly.GetTypes()
            .Where(t => !t.IsAbstract && typeof(IService).IsAssignableFrom(t) && ToolMarks.IsTool(t) && ((IService)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(t)).Info.Op == Op.Read)
            .Select(ToolMarks.Name);
        Assert.Equal(reviewed.Order(StringComparer.Ordinal), reading.Order(StringComparer.Ordinal));
    }
}

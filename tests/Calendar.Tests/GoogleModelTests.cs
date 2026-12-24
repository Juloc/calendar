using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using Base.Core;
using Base.Data;
using Base.Service;
using Calendar.Entries;
using Calendar.Google;
using Calendar.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Calendar.Tests;

/// <summary>
/// The proof for the write path: random but seeded sequences of what a person and the AI do (add, change, delete, take back, series changes), of changes at Google itself and of sync rounds, while the stand-in refuses, fails, loses answers
/// and the app is stopped between two calls. At the end everything runs until the queue is empty. Then the app and Google hold the same (or a notice names the entry), nothing is there twice, no guest was told unless somebody chose it,
/// nothing the person did is gone without a notice, and the AI wrote nothing after its switch was turned off. The seed and every step are printed on a failure; MODEL_SEEDS=from-to runs other seeds.
/// </summary>
public class GoogleModelTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private const string Anna = "anna@example.com", Work = "work-anna@example.com";
    /// <summary>Anna's second account in the runs with the app's calendars: the calendar with the switch ("sport") lives in it, "Plan" and the AI's calendar in her first one.</summary>
    private const string Job = "anna-job@example.com";
    private const int Steps = 15, Seeds = 150, Workers = 4;

    /// <summary>
    /// Seeds that failed once: they stay. <c>Between</c> and <c>Extra</c> say whether the fault between two calls and the extra steps (moves, calendars, reconnect, the AI's rights) were on when the seed failed: each has its own
    /// chance, so the sequence depends on it.
    /// </summary>
    public static TheoryData<bool, int, bool, bool> Failed()
    {
        var seeds = new TheoryData<bool, int, bool, bool>();
        foreach (var (app, seed) in new[] { (false, 1009), (false, 1023), (false, 1025), (true, 1056), (false, 1155), (false, 1333), (false, 1381), (false, 1424), (false, 1462), (false, 1470), (false, 11527),
            (true, 1659), (true, 1803), (true, 1940), (true, 2131), (true, 2500), (true, 2574) }) seeds.Add(app, seed, false, false);
        foreach (var seed in new[] { 10532, 10661, 10763, 11527, 20493, 21730 }) seeds.Add(false, seed, true, false);
        foreach (var seed in new[] { 1023, 30574, 30763, 31757 }) seeds.Add(true, seed, true, true);
        // two accounts with shared calendars: a delete after a move back dropped the write while the event still stood at home
        foreach (var seed in new[] { 50001, 50360, 50394, 51074, 51274, 51428, 51495, 51774, 51987 }) seeds.Add(true, seed, true, true);
        seeds.Add(true, 1047, true, true);          // an event made at Google, with guests, moved away and back: events.move into its own calendar, for ever
        seeds.Add(true, 57189, true, true);          // a moved event keeps its id: what the person chose for its guests counts for it (the model's own record)
        seeds.Add(true, 71763, true, true);          // moved away and back with an insert's answer lost: what was sent there was forgotten, and Google's old event won
        seeds.Add(true, 70795, true, true);          // "Plan" not freed, the right taken back under the person's write: their values are sent (the model's own record)
        return seeds;
    }

    [Theory, MemberData(nameof(Failed))]
    public async Task A_sequence_that_failed_once_holds(bool app, int seed, bool between, bool extra)
    {
        await using var run = await Run.StartAsync(app);
        run.PlanFreed = seed != 70795;          // it failed after an earlier seed's reconnect had left "Plan" unfreed
        var problem = await run.SequenceAsync(seed, between, extra);
        Assert.True(problem is null, problem);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Random_sequences_end_with_the_same_at_both_ends(bool app)
    {
        var (from, to) = (1000, 1000 + Seeds - 1);
        if (Environment.GetEnvironmentVariable("MODEL_SEEDS")?.Split('-') is [var a, var b]) (from, to) = (int.Parse(a, CultureInfo.InvariantCulture), int.Parse(b, CultureInfo.InvariantCulture));
        var seeds = new ConcurrentQueue<int>(Enumerable.Range(from, to - from + 1));
        var problems = new ConcurrentBag<(int Seed, string Text)>();
        await Task.WhenAll(Enumerable.Range(0, Workers).Select(_ => Task.Run(async () =>
        {
            await using var run = await Run.StartAsync(app);
            while (problems.Count < 6 && seeds.TryDequeue(out var seed))
                if (await run.SequenceAsync(seed, between: true, extra: true) is { } problem) problems.Add((seed, problem));
        })));
        Assert.True(problems.IsEmpty, "failed seeds: " + string.Join(",", problems.Select(p => p.Seed).Order()) + "\n" + string.Join("\n", problems.OrderBy(p => p.Seed).Take(3).Select(p => p.Text)));
    }

    /// <summary>One app with its stand-in, used for one sequence after the other. <c>App</c>: the calendars the app made (own and one more); else the person's own Google calendar.</summary>
    private sealed class Run : IAsyncDisposable
    {
        private readonly bool _app;
        private TestDb _db = null!;
        private TestApp _host = null!;
        private Person _anna = null!;
        private Guid _calendar;          // the calendar with the AI's switch: theirs the work calendar, else the calendar the person made
        private string _google = "";          // its id at Google
        private string _plan = "";
        private Guid _planId, _aiCalendar;
        private string _aiGoogle = "";
        private readonly List<(Guid Id, string Google)> _more = [];          // calendars made in this sequence
        private readonly HashSet<string> _inJob = new(StringComparer.Ordinal);    // the ids at Google of the calendars in the second account

        /// <summary>The account a calendar is in at Google.</summary>
        private string At(string google) => _inJob.Contains(google) ? Job : Anna;

        // what one sequence did
        private Random _random = null!;
        private Random? _between, _extra;
        private readonly HashSet<Guid> _noticed = [];                       // entries and words of notices a disconnect took away
        private readonly HashSet<string> _noticedTitles = new(StringComparer.Ordinal);
        private readonly HashSet<Guid> _aiPending = [];                      // the AI's, waiting in the calendar with the switch when it went off
        private readonly List<string> _log = [];
        private int _names;
        private bool _aiOn;
        /// <summary>Whether "Plan" is freed for the AI when a sequence starts. Each sequence starts the same, whatever the one before did.</summary>
        public bool PlanFreed { get; set; } = true;
        private readonly Dictionary<Guid, HashSet<string>> _confirmed = [];          // words the person saved over, also ones the AI wrote first: theirs
        private readonly HashSet<string> _told = new(StringComparer.Ordinal);          // events whose guests the person chose to tell
        private readonly Dictionary<Guid, List<string>?> _wanted = [];                 // what the person last made of an entry (null: deleted)
        private readonly HashSet<Guid> _outside = [];                                  // entries Google's own app changed: what they end as is Google's to decide
        // the latest actor decides: what the AI changed and nobody acted on since is the AI's, else the person's
        private readonly Dictionary<Guid, bool> _latestAi = [];
        private readonly HashSet<string> _aiWrote = new(StringComparer.Ordinal);                  // titles, places and notes the AI wrote
        private readonly HashSet<Guid> _aiDeleted = [];
        private readonly Dictionary<string, HashSet<Guid>> _aiWaits = new(StringComparer.Ordinal);       // such a value that had not arrived when the switch went off, and whose entries hold it as the AI's
        private readonly Dictionary<string, Guid> _aiWaitsGone = new(StringComparer.Ordinal);             // events the AI's delete had not reached then
        private int _writesAtOff;
        private string? _broken;

        private Run(bool app) => _app = app;

        public static async Task<Run> StartAsync(bool app)
        {
            var run = new Run(app) { _db = await TestDb.CreateAsync() };
            run._host = new TestApp(run._db);
            run._anna = await TestPeople.PersonAsync(run._host, "anna", "admin");
            await run._host.Services.GetRequiredService<Base.Accounts.OutsideStore>().SetClientAsync("google", GoogleStandIn.ClientId, Base.Web.OutsideStandInGuard.Secret, Ct);
            Assert.Equal("ok", await run._anna.ConnectAsync());
            run._plan = run.Google.OwnCalendarId(Anna)!;
            if (app)
            {
                run.Google.AddAccount(Job, "AnnaJob");
                Assert.Equal("ok", await run._anna.ConnectAsync(Job));
                var job = (await run._anna.AccountAsync(Job)).Id;
                run._calendar = Ok(await run._anna.Run(run._host.Svc<MakeCalendar>(), new NewCalendarInput("Sport (example)", AccountId: job))).Id;
                run._google = await run._db.Data.ScalarAsync<string>("select google_id from google_calendar where id = $1", Ct, run._calendar) ?? "";
                run._inJob.Add(run._google);
                Ok(await run._anna.Run(run._host.Svc<MakeAiCalendar>(), new MakeAiCalendarInput()));
                run._aiCalendar = await run._db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and is_ai", Ct, run._anna.Id);
                run._aiGoogle = await run._db.Data.ScalarAsync<string>("select google_id from google_calendar where id = $1", Ct, run._aiCalendar) ?? "";
                run._planId = await run._db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and google_id = $2", Ct, run._anna.Id, run._plan);
                // each account sees one calendar of the other: "Plan" the second, the calendar with the switch the first
                run.Google.Share(Anna, run._plan, Job);
                run.Google.Share(Job, run._google, Anna);
                Ok(await run._anna.Run(run._host.Svc<RefreshGoogleCalendars>(), new None()));
            }
            else
            {
                run._google = Work;
                run._calendar = await run._db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and google_id = $2", Ct, run._anna.Id, Work);
            }
            return run;
        }

        public async ValueTask DisposeAsync() { _host.Dispose(); await _db.DisposeAsync(); }

        private GoogleStandIn Google => _host.Google;
        private static T Ok<T>(Result<T> r) => PlanWorld.Ok(r);
        /// <summary>Both accounts of Anna are connected (a sequence may end with one broken or disconnected).</summary>
        private async Task ConnectBothAsync()
        {
            Google.ClearFaults();          // the account is told by its calendar list: a fault would refuse the connect itself
            foreach (var email in new[] { Anna, Job })
                if (await _db.Data.ScalarAsync<long>("select count(*) from outside_accounts where user_id = $1 and account_label = $2 and state = 'connected'", Ct, _anna.Id, email) == 0)
                {
                    Assert.Equal("ok", await _anna.ConnectAsync(email));
                    _log.Add($"  {(email == Job ? "job" : "anna")} connected again");
                }
        }

        private IEnumerable<(Guid Id, string Google)> Calendars => _app ? [(_planId, _plan), (_calendar, _google), (_aiCalendar, _aiGoogle), .. _more] : [(_calendar, _google)];

        private async Task ResetAsync(int seed)
        {
            _random = new Random(seed);
            _log.Clear(); _told.Clear(); _wanted.Clear(); _outside.Clear(); _added.Clear(); _deleted.Clear();
            _latestAi.Clear(); _aiWrote.Clear(); _aiDeleted.Clear(); _aiWaits.Clear(); _aiWaitsGone.Clear(); _noticed.Clear(); _noticedTitles.Clear(); _aiPending.Clear(); _confirmed.Clear();
            (_names, _broken, _writesAtOff) = (0, null, 0);
            Google.ClearFaults();
            if (_app) await ConnectBothAsync();
            foreach (var (id, google) in _more)
            {
                Google.RemoveCalendarFromList(At(google), google);
                await _db.Data.ExecAsync("delete from google_calendar where id = $1", Ct, id);
            }
            _more.Clear();
            await _db.Data.ExecAsync("delete from google_removal where user_id = $1", Ct, _anna.Id);
            foreach (var calendar in Calendars.Select(c => c.Google).Append(_plan).Distinct()) Google.Empty(At(calendar), calendar);
            foreach (var table in new[] { "entry", "entry_change", "sync_notice" }) await _db.Data.ExecAsync($"delete from {table} where user_id = $1", Ct, _anna.Id);
            await _db.Data.ExecAsync("update google_calendar set sync_token = null, sync_state = 'needs_full' where user_id = $1", Ct, _anna.Id);
            _aiOn = true;
            await _db.Data.ExecAsync("update google_calendar set ai_visibility = 'all', ai_edit = $2 where user_id = $1 and is_own and not is_ai and not is_extra", Ct, _anna.Id, PlanFreed);
            Ok(await _anna.Run(_host.Svc<UpdateCalendar>(), new CalendarChoiceInput(_calendar, true, "all", null, null, null, true)));
            await RoundAsync();
        }

        /// <param name="between">Also stop Google between two calls of a step a page sends at once, by chance of its own: the sequence of the seed stays.</param>
        /// <param name="extra">Also the extra steps, by chance of their own.</param>
        public async Task<string?> SequenceAsync(int seed, bool between, bool extra)
        {
            try
            {
                _between = between ? new Random(seed * 31 + 7) : null;
                _extra = extra ? new Random(seed * 7919 + 1) : null;
                await ResetAsync(seed);
                for (var i = 0; i < Steps && _broken is null; i++)
                {
                    await StepAsync();
                    await CheckWritesAsync();
                    if (_extra is not null && _broken is null && _extra.Next(4) == 0)
                    {
                        await ExtraAsync();
                        await CheckWritesAsync();
                    }
                }
                if (_broken is null) await SettleAsync();
                if (_broken is null) await CompareAsync();
            }
            catch (Exception e) { _broken = e.ToString(); }
            // one line per failed seed: a CI log shows only the first lines of a failure
            if (_broken is null) return null;
            var writes = Google.Writes.Select(w => $"{w.Method} {Short(w.Event)} {w.SendUpdates} {Cut(w.Body?.ToJsonString() ?? "", 250)}");
            return $"seed {seed} ({(_app ? "app" : "theirs")}): {_broken.ReplaceLineEndings(" | ")} STEPS: " + string.Join(" ;; ", _log.Select(l => Cut(l.Trim(), 400))) + " WRITES: " + string.Join(" ;; ", writes);
        }

        private static string Cut(string s, int max) => s.Length <= max ? s : s[..max];
        private static string Short(string? id) => id is null ? "" : id.Length <= 16 ? id : id[^16..];

        private async Task<string> QueueAsync() => string.Join(", ", await _db.Data.QueryAsync(
            "select right(entry_id::text, 4) || ':' || op || ':' || coalesce(google->>'kind', '') || ':' || (sent is not null)::text || ':' || coalesce(last_error, '') from outbox where user_id = $1", r => r.GetString(0), Ct, _anna.Id));

        // ---------- what is there ----------

        private async Task<List<EntryDto>> EntriesAsync() =>
            [.. Ok(await _anna.Run(_host.Svc<ReadEntries>(), new EntryRange(DateTimeOffset.UtcNow.AddDays(-6).ToString("o"), DateTimeOffset.UtcNow.AddDays(35).ToString("o")))).Mine];

        private async Task<List<EntryDto>> MineAsync() => [.. (await EntriesAsync()).Where(e => e.CalendarId is { } c && (c == _calendar || _app))];

        private static string Line(string title, DateTimeOffset start, DateTimeOffset end, string? location, string? notes, IEnumerable<int>? reminders, bool busy) =>
            string.Create(CultureInfo.InvariantCulture, $"{title} | {start.UtcDateTime:MM-dd HH:mm}-{end.UtcDateTime:HH:mm} | {location} | {notes} | {string.Join(',', (reminders ?? []).Order())} | {(busy ? "busy" : "free")}");

        private static string Line(EntryDto e) => Line(e.Title ?? "", e.Start, e.End, e.Location, e.Notes, e.Reminders, e.Busy);

        private static string Line(JsonObject e)
        {
            static DateTimeOffset At(JsonNode t) => DateTimeOffset.Parse((t["dateTime"] ?? t["date"])!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
            static string? Text(JsonNode? n) => n?.GetValue<string>() is { Length: > 0 } s ? s : null;
            var popups = e["reminders"]?["overrides"] is JsonArray list ? list.Where(o => o!["method"]!.GetValue<string>() == "popup").Select(o => o!["minutes"]!.GetValue<int>()) : [];
            return Line(Text(e["summary"]) ?? "", At(e["start"]!), At(e["end"]!), Text(e["location"]), Text(e["description"]), popups, Text(e["transparency"]) != "transparent");
        }

        private List<(Guid Calendar, string Id, JsonObject Body)> AtGoogle() =>
            [.. Calendars.SelectMany(c => (Google.SummaryOf(At(c.Google), c.Google) is null
                    ? throw new InvalidOperationException($"a calendar is gone at Google: {(c.Id == _planId ? "plan" : c.Id == _calendar ? "sport" : c.Id == _aiCalendar ? "the AI's" : "another")} {c.Google}")
                    : Google.Listed(At(c.Google), c.Google)).Select(e => (c.Id, e)))
                .Where(x => DateTimeOffset.Parse((x.e["start"]!["dateTime"] ?? x.e["start"]!["date"])!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) is var s && s > DateTimeOffset.UtcNow.AddDays(-6) && s < DateTimeOffset.UtcNow.AddDays(35))
                .Select(x => (x.Id, x.e["id"]!.GetValue<string>(), x.e))];

        private Task<long> WaitingAsync() => _db.Data.ScalarAsync<long>("select (select count(*) from outbox where user_id = $1) + (select count(*) from google_removal where user_id = $1)", Ct, _anna.Id);

        private Task<List<(Guid Entry, string Kind, string Title)>> NoticesAsync() =>
            _db.Data.QueryAsync("select entry_id, kind, coalesce(lost->>'title', '') from sync_notice where user_id = $1", r => (r.GetGuid(0), r.GetString(1), r.GetString(2)), Ct, _anna.Id);

        private async Task RoundAsync(CancellationToken ct = default)
        {
            await _db.Data.ExecAsync("update google_calendar set next_sync_at = now() where user_id = $1", Ct, _anna.Id);
            await _db.Data.ExecAsync("update outbox set next_try_at = now() where user_id = $1", Ct, _anna.Id);
            await _db.Data.ExecAsync("update google_removal set next_try_at = now() where user_id = $1", Ct, _anna.Id);
            await _host.Worker.SyncPersonAsync(_anna.Id, ct, wait: true, inOrder: true);
        }

        // ---------- the steps ----------

        private T Pick<T>(IReadOnlyList<T> list) => list[_random.Next(list.Count)];
        private string Name(string kind) => kind + (++_names).ToString(CultureInfo.InvariantCulture) + " (example)";
        private string? Notify() => _random.Next(3) switch { 0 => "all", 1 => "none", _ => null };
        private DateTimeOffset Day(int days, int hour) => new(DateTimeOffset.UtcNow.Date.AddDays(days).AddHours(hour), TimeSpan.Zero);
        private static string Iso(DateTimeOffset t) => t.ToString("o");
        private static string DayOf(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        private async Task<Dictionary<Guid, string>> SnapshotAsync() =>
            (await EntriesAsync()).GroupBy(e => e.Id).ToDictionary(g => g.Key, g => string.Join(" / ", g.Select(Line).Order(StringComparer.Ordinal)));

        private static Guid? Target<TIn>(TIn input) => input switch
        {
            Guid id => id, MoveEntryInput m => m.Id, DeleteAskedInput d => d.Id, UndoDeleteInput u => u.Id, SeriesChangeInput c => c.Id, SeriesDeleteInput s => s.Id, MoveOccurrenceInput o => o.At.Id,
            OccurrenceRef o => o.Id, _ => null,
        };

        /// <summary>A call that went through: the entry it was about and every entry it changed have their latest actor now.</summary>
        private void Acted(Guid id, bool ai)
        {
            _latestAi[id] = ai;
            if (ai) return;
            _aiDeleted.Remove(id);
            _aiPending.Remove(id);
            foreach (var entries in _aiWaits.Values) entries.Remove(id);
            foreach (var gone in _aiWaitsGone.Where(x => x.Value == id).Select(x => x.Key).ToList()) _aiWaitsGone.Remove(gone);
        }

        private async Task<Result<TOut>> CallAsync<TIn, TOut>(bool ai, Service<TIn, TOut> service, TIn input, Guid? target = null)
        {
            var before = await SnapshotAsync();
            var result = ai ? await _anna.RunVia(Via.Platform, service, input) : await _anna.Run(service, input);
            if (result.Ok)
            {
                var after = await SnapshotAsync();
                var touched = before.Keys.Union(after.Keys).Where(id => before.GetValueOrDefault(id) != after.GetValueOrDefault(id)).ToHashSet();
                if ((target ?? Target(input)) is { } about) touched.Add(about);
                foreach (var id in touched) Acted(id, ai);
                if (!ai)
                    foreach (var e in (await EntriesAsync()).Where(e => touched.Contains(e.Id)))
                    {
                        if (!_confirmed.TryGetValue(e.Id, out var words)) _confirmed[e.Id] = words = new(StringComparer.Ordinal);
                        foreach (var word in new[] { e.Title, e.Location, e.Notes }) if (word is not null) words.Add(word);
                    }
            }
            var sent = System.Text.Json.JsonSerializer.Serialize(input).Replace(".0000000\\u002B00:00", "", StringComparison.Ordinal).Replace("\"AllDay\":null,", "", StringComparison.Ordinal).Replace(":null", "", StringComparison.Ordinal);
            var told = typeof(TIn).GetProperty("Notify")?.GetValue(input) is string choice ? " tell=" + choice : "";
            _log.Add($"    {(ai ? "AI " : "")}{typeof(TIn).Name}{told} {sent} -> {(result.Ok ? "ok" : result.Error!.Code)}");
            return result;
        }

        private async Task StepAsync()
        {
            var roll = _random.Next(100);
            if (roll < 12) await AddAsync();
            else if (roll < 30) await ChangeAsync();
            else if (roll < 39) await DeleteAsync();
            else if (roll < 45) await UndoToastAsync();
            else if (roll < 52) await UndoJournalAsync();
            else if (roll < 60) await SeriesChangeAsync();
            else if (roll < 65) await SeriesDeleteAsync();
            else if (roll < 73) await AtGoogleAsync();
            else if (roll < 85) Fault();
            else if (roll < 88) await AiSwitchAsync();
            else await SyncAsync();
        }

        private readonly List<Guid> _added = [], _deleted = [];

        private async Task AddAsync()
        {
            var ai = _random.Next(5) == 0;
            var start = Day(_random.Next(1, 8), _random.Next(6, 18));
            var series = _random.Next(3) == 0;
            Guid? calendar = _app && _random.Next(2) == 0 ? null : _calendar;
            var title = Name(ai ? "ai" : "add");
            var result = await CallAsync(ai, _host.Svc<AddEntry>(), new AddEntryInput(title, Iso(start), Iso(start.AddHours(1)), Recur: series ? "FREQ=WEEKLY;COUNT=4" : null, Calendar: calendar));
            if (!result.Ok) return;
            if (ai) _aiWrote.Add(title);
            _added.Add(result.Value.Id);
            await WantedAsync(result.Value.Id);
        }

        /// <summary>What the person sees of an entry now is what they made of it. A new series of the person's own Google calendar is one row until its dates are read: not noted.</summary>
        private async Task WantedAsync(Guid id)
        {
            // what the app shows is old while a calendar of the person's own waits to be read again (after a series step): what is saved of it then changes nothing
            if (_outside.Contains(id) || !_app && await _db.Data.ScalarAsync<bool>("select sync_state = 'needs_full' from google_calendar where id = $1", Ct, _calendar)) { _wanted.Remove(id); return; }
            var dates = (await MineAsync()).Where(e => e.Id == id).ToList();
            if (!_app && dates.Any(e => e.Recur is not null)) { _wanted.Remove(id); return; }
            _wanted[id] = dates.Count == 0 ? null : [.. dates.Select(Line).Order(StringComparer.Ordinal)];
            _log.Add($"      expects {id.ToString("N")[^6..]} [{string.Join(" / ", _wanted[id] ?? [])}]");
        }

        private async Task ChangeAsync()
        {
            var mine = await MineAsync();
            if (mine.Count == 0) { await AddAsync(); return; }
            var e = Pick(mine);
            var ai = _random.Next(4) == 0;
            var (title, start, length, location, notes, reminders) = (e.Title!, e.Start, e.End - e.Start, e.Location, e.Notes, e.Reminders ?? []);
            switch (_random.Next(5))
            {
                case 0: title = Name(ai ? "ai" : "title"); break;
                case 1: start = Day(_random.Next(1, 8), _random.Next(6, 18)); break;
                case 2: location = _random.Next(4) == 0 ? "" : Name("room"); break;
                case 3: notes = _random.Next(4) == 0 ? "" : Name("note"); break;
                default: reminders = _random.Next(3) == 0 ? [] : [5 * _random.Next(1, 10)]; break;
            }
            var notify = Notify();
            // a change of a series of the app is one of all its dates; its day stays, the time of day may move
            if (_app && e.SeriesId is not null) start = new DateTimeOffset(e.Start.UtcDateTime.Date + start.UtcDateTime.TimeOfDay, TimeSpan.Zero);
            if (_app && e.SeriesId is not null && _random.Next(3) == 0)
            {
                var one = await CallAsync(ai, _host.Svc<MoveOccurrence>(), new MoveOccurrenceInput(new OccurrenceRef(e.Id, DayOf(e.OccurrenceDate!.Value)),
                    new EntryInput(Name(ai ? "ai" : "one"), Iso(start), Iso(start + length), Location: location, Notes: notes, Reminders: reminders)));
                if (!one.Ok) return;
                if (ai) AiWrote(e, one.Value.Title, one.Value.Location, one.Value.Notes);
                await WantedAsync(e.Id);
                await WantedAsync(one.Value.Id);
                _added.Add(one.Value.Id);
                return;
            }
            var input = new MoveEntryInput(e.Id, title, Iso(start), Iso(start + length), e.AllDay, e.Busy, e.Kind, location, notes, e.Color, null, null, reminders) { Notify = ai ? null : notify };
            if (_app && e.SeriesId is not null)
            {
                // the series keeps its first day: the form sends the series' own day with the chosen time
                var first = (await _db.Data.QueryAsync("select starts_at from entry where id = $1", r => r.Time(0), Ct, e.Id))[0];
                var moved = new DateTimeOffset(first.UtcDateTime.Date + start.UtcDateTime.TimeOfDay, TimeSpan.Zero);
                input = input with { Start = Iso(moved), End = Iso(moved + length), KeepRepeat = true };
            }
            await NoteToldAsync(ai ? null : notify, e);
            var changed = await CallAsync(ai, _host.Svc<MoveEntry>(), input);
            if (!changed.Ok) return;
            if (ai) AiWrote(e, changed.Value.Title, changed.Value.Location, changed.Value.Notes);
            await WantedAsync(e.Id);
        }

        private void AiWrote(EntryDto was, string? title, string? location, string? notes)
        {
            foreach (var (now, before) in new[] { (title, was.Title), (location, was.Location), (notes, was.Notes) })
                if (now is not null && now != before) _aiWrote.Add(now);
        }

        private async Task NoteToldAsync(string? notify, EntryDto e)
        {
            if (notify != "all") return;
            _told.Add(e.Id.ToString("N"));
            if (e.GoogleSeries is { } series) _told.Add(series);
            if (await _db.Data.ScalarAsync<string>("select google_event_id from entry where id = $1", Ct, e.Id) is { } id) _told.Add(id);
            await NoteLeftAsync(e.Id);
        }

        /// <summary>An event on its way to another calendar keeps its id (events.move): the choice for the entry is one for it too.</summary>
        private async Task NoteLeftAsync(Guid entry)
        {
            foreach (var moving in await _db.Data.QueryAsync("select x->>'E' from outbox o, jsonb_array_elements(o.removals) x where o.entry_id = $1", r => r.GetString(0), Ct, entry)) _told.Add(moving);
        }

        private async Task DeleteAsync()
        {
            var mine = await MineAsync();
            if (mine.Count == 0) return;
            var e = Pick(mine);
            var ai = _random.Next(4) == 0;
            bool ok;
            if (e.Guests > 0 && !ai)
            {
                var notify = _random.Next(2) == 0 ? "all" : "none";
                await NoteToldAsync(notify, e);
                ok = (await CallAsync(false, _host.Svc<DeleteAsked>(), new DeleteAskedInput(e.Id, notify))).Ok;
            }
            else ok = (await CallAsync(ai, _host.Svc<DeleteEntry>(), e.Id)).Ok;
            if (!ok) return;
            if (ai) _aiDeleted.Add(e.Id);
            _deleted.Add(e.Id);
            await WantedAsync(e.Id);
        }

        private async Task UndoToastAsync()
        {
            var notify = Notify();
            if (_deleted.Count > 0 && _random.Next(4) > 0)
            {
                var id = Pick(_deleted);
                await NoteByIdAsync(notify, id);
                if ((await CallAsync(false, _host.Svc<UndoDelete>(), new UndoDeleteInput(id, null) { Notify = notify })).Ok) await ForgetAsync(id);
            }
            else if (_added.Count > 0)
            {
                var id = Pick(_added);
                if ((await CallAsync(false, _host.Svc<UndoAddEntry>(), id)).Ok) await ForgetAsync(id);
            }
        }

        private async Task NoteByIdAsync(string? notify, Guid id)
        {
            if (notify != "all") return;
            _told.Add(id.ToString("N"));
            foreach (var x in await _db.Data.QueryAsync("select coalesce(google_event_id, ''), coalesce(g_series, '') from entry where id = $1", r => (r.GetString(0), r.GetString(1)), Ct, id)) { _told.Add(x.Item1); _told.Add(x.Item2); }
            await NoteLeftAsync(id);
        }

        /// <summary>After a taking back: what the app shows now is what the person made of it.</summary>
        private async Task ForgetAsync(Guid id)
        {
            // a series of the person's own Google calendar shows a taking back only once it was sent
            if (!_app && (await _db.Data.QueryAsync("select 1 from entry where id = $1 and (g_series is not null or recur is not null)", r => r.GetInt32(0), Ct, id)).Count > 0) _wanted.Clear();
            else await WantedAsync(id);
        }

        private async Task UndoJournalAsync()
        {
            var read = await _anna.Run(_host.Svc<ReadChanges>(), new ChangesInput(Limit: 10));
            var lines = Ok(read).Items.SelectMany(i => i.Lines).Where(l => !l.Undone && !l.Undoing && !l.Final).ToList();
            if (lines.Count == 0) return;
            var line = Pick(lines);
            var notify = Notify();
            await NoteByIdAsync(notify, line.EntryId);
            if (!(await CallAsync(false, _host.Svc<UndoChange>(), new UndoChangeInput(line.Id) { Notify = notify }, line.EntryId)).Ok) return;
            // a split of the app is two entries: both are what the app shows now
            if (_app) foreach (var id in _wanted.Keys.Append(line.EntryId).ToList()) await WantedAsync(id);
            else if (line.Step) _wanted.Clear();          // every date of the series is read anew
            else await WantedAsync(line.EntryId);
        }

        private async Task SeriesChangeAsync()
        {
            var mine = (await MineAsync()).Where(e => _app ? e.SeriesId is not null : e.GoogleSeries is not null || e.Recur is null).ToList();
            if (mine.Count == 0) { await AddAsync(); return; }
            var series = mine.Where(e => e.GoogleSeries is not null).ToList();
            var e = series.Count > 0 && _random.Next(5) > 0 ? Pick(series) : Pick(mine);
            var scope = _app || _random.Next(2) == 0 ? "following" : "all";
            var (title, start) = (e.Title!, e.Start);
            if (_random.Next(2) == 0) title = Name("series"); else start = new DateTimeOffset(e.Start.UtcDateTime.Date.AddHours(_random.Next(6, 18)), TimeSpan.Zero);
            var becomes = !_app && e.GoogleSeries is null;
            var values = new EntryInput(title, Iso(start), Iso(start + (e.End - e.Start)), e.AllDay, e.Busy, e.Kind, e.Location, e.Notes, e.Color, becomes ? "FREQ=WEEKLY;COUNT=4" : null, null, _random.Next(3) == 0 ? [20] : e.Reminders);
            var notify = Notify();
            await NoteToldAsync(notify, e);
            var date = _app ? DayOf(e.OccurrenceDate!.Value) : null;
            Between();
            if (!(await CallAsync(false, _host.Svc<ChangeSeries>(), new SeriesChangeInput(e.Id, scope, values, KeepRepeat: !becomes, date, notify))).Ok) return;
            await SeriesDoneAsync(e);
        }

        private void Between()
        {
            if (_between is null || _between.Next(4) != 0) return;
            _log.Add("  fault: Google gone after the next write");
            Google.AfterWrite = () => { Google.AfterWrite = null; Google.SetDown(true); };
        }

        private async Task SeriesDoneAsync(EntryDto e)
        {
            // every date of the person's own Google calendar is read anew after a series step: what was made of one date is not what it shows then
            if (!_app) { _wanted.Clear(); return; }
            _wanted.Remove(e.Id);
            foreach (var id in (await MineAsync()).Select(x => x.Id).Append(e.Id).Distinct().ToList())
                if (id == e.Id || !_wanted.ContainsKey(id)) await WantedAsync(id);
        }

        private async Task SeriesDeleteAsync()
        {
            var mine = (await MineAsync()).Where(e => _app ? e.SeriesId is not null : e.GoogleSeries is not null).ToList();
            if (mine.Count == 0) return;
            var e = Pick(mine);
            var scope = _random.Next(3) == 0 ? "all" : "following";
            if (_app && _random.Next(3) == 0)
            {
                if ((await CallAsync(false, _host.Svc<DeleteOccurrence>(), new OccurrenceRef(e.Id, DayOf(e.OccurrenceDate!.Value)))).Ok) await WantedAsync(e.Id);
                return;
            }
            var notify = Notify();
            await NoteToldAsync(notify, e);
            Between();
            if (!(await CallAsync(false, _host.Svc<DeleteSeries>(), new SeriesDeleteInput(e.Id, scope, _app ? DayOf(e.OccurrenceDate!.Value) : null, notify))).Ok) return;
            _deleted.Add(e.Id);
            await SeriesDoneAsync(e);
        }

        /// <summary>Somebody changes something in Google's own app. What was made of it here may rightly be replaced then.</summary>
        private async Task AtGoogleAsync()
        {
            var calendar = _app && _random.Next(2) == 0 ? _plan : _google;
            var ids = _app ? Google.StoredIds(At(calendar), calendar) : [.. Google.Listed(Anna, calendar).Select(x => x["id"]!.GetValue<string>())];
            var roll = _random.Next(10);
            if (ids.Count == 0 || roll == 0)
            {
                var at = Day(_random.Next(1, 8), _random.Next(6, 18));
                _log.Add("  Google: add");
                Google.AddEvent(At(calendar), calendar, Name("there"), at, at.AddHours(1));
                return;
            }
            var id = Pick(ids);
            var guests = new JsonArray(new JsonObject { ["email"] = "guest1@example.com" });
            switch (roll)
            {
                case 1 or 2:
                    _log.Add($"  Google: delete {id}");
                    Google.DeleteEventAtGoogle(At(calendar), calendar, id);
                    break;
                case 3 or 4:
                    _log.Add($"  Google: guests on {id}");
                    Google.SetField(At(calendar), calendar, id, "attendees", guests);
                    break;
                case 5 or 6:
                    var place = Name("place");
                    _log.Add($"  Google: place of {id} {place}");
                    Google.SetField(At(calendar), calendar, id, "location", place);
                    break;
                default:
                    var title = Name("phone");
                    _log.Add($"  Google: title of {id} {title}");
                    Google.EditEvent(At(calendar), calendar, id, title);
                    break;
            }
            // what the person made of entries that Google's app now changed is Google's to decide
            var touched = await _db.Data.QueryAsync("select id from entry where user_id = $1 and ($2 = google_event_id or $3 = google_event_id or $3 = g_series or replace(id::text, '-', '') = $3)", r => r.GetGuid(0), Ct, _anna.Id, id, id.Split('_')[0]);
            foreach (var entry in touched.Concat((await MineAsync()).Where(x => x.GoogleSeries == id.Split('_')[0]).Select(x => x.Id))) { _wanted.Remove(entry); _outside.Add(entry); }
        }

        private void Fault()
        {
            switch (_random.Next(8))
            {
                case 0: _log.Add("  fault: next write refused"); Google.RefuseNextWrite(); break;
                case 1: _log.Add("  fault: next call 503"); Google.FailNext(503); break;
                case 2 or 3: _log.Add("  fault: next answer lost"); Google.LoseNextWriteAnswer(); break;
                case 4: _log.Add("  fault: Google down"); Google.SetDown(true); break;
                case 5: _log.Add("  fault: Google up"); Google.SetDown(false); break;
                case 6: _log.Add("  fault: next write meets a newer version"); Google.ChangeBeforeNextWrite = true; break;
                default:
                    _log.Add("  fault: two answers lost");
                    Google.LoseNextWriteAnswer(2);
                    break;
            }
        }

        private async Task SyncAsync()
        {
            if (_random.Next(4) > 0) { await RoundAsync(); _log.Add($"  round, waiting [{await QueueAsync()}]"); }
            else
            {
                // the app is stopped right after a write reached Google: nothing after it is done
                _log.Add("  round, stopped after the first write");
                using var stop = new CancellationTokenSource();
                Google.AfterWrite = () => stop.Cancel();
                try { await RoundAsync(stop.Token); }
                catch (OperationCanceledException) { }
                finally { Google.AfterWrite = null; }
                _log.Add($"    waiting [{await QueueAsync()}]");
            }
            await CheckWritesAsync();
            if (await WaitingAsync() == 0) { _aiWaits.Clear(); _aiWaitsGone.Clear(); _aiPending.Clear(); }
        }

        private async Task ExtraAsync()
        {
            var roll = _extra!.Next(100);
            if (_app && roll < 40) await MoveCalendarAsync();
            else if (_app && roll < 49) await NewCalendarAsync();
            else if (_app && roll < 55) await DropCalendarAsync();
            else if (_app && roll < 66) await BreakOrHealAsync();
            else if (roll < 88) await RightsAsync();
            else await ReconnectAsync();
        }

        /// <summary>One of the two accounts stops working (Google takes its access back), or is connected again.</summary>
        private async Task BreakOrHealAsync()
        {
            var email = _extra!.Next(2) == 0 ? Anna : Job;
            var broken = await _db.Data.ScalarAsync<long>("select count(*) from outside_accounts where user_id = $1 and account_label = $2 and state <> 'connected'", Ct, _anna.Id, email) > 0;
            if (broken || _extra.Next(3) == 0) { await ConnectBothAsync(); return; }
            _log.Add($"  the account of {(email == Job ? "job" : "anna")} is broken");
            await _db.Data.ExecAsync("update outside_accounts set state = 'needs_reconnect' where user_id = $1 and account_label = $2", Ct, _anna.Id, email);
        }

        /// <summary>One entry (a series whole) into another of the app's calendars, by the person or the AI.</summary>
        private async Task MoveCalendarAsync()
        {
            var mine = await MineAsync();
            if (mine.Count == 0) return;
            var e = mine[_extra!.Next(mine.Count)];
            Guid[] targets = [.. Calendars.Select(c => c.Id).Where(id => id != e.CalendarId)];
            var target = targets[_extra.Next(targets.Length)];
            var ai = _extra.Next(3) == 0;
            var input = new MoveEntryInput(e.Id, e.Title!, Iso(e.Start), Iso(e.End), e.AllDay, e.Busy, e.Kind, e.Location, e.Notes, e.Color, null, null, e.Reminders) { CalendarId = target, Notify = ai ? null : "none" };
            if (e.SeriesId is not null)
            {
                var first = (await _db.Data.QueryAsync("select starts_at from entry where id = $1", r => r.Time(0), Ct, e.Id))[0];
                input = input with { Start = Iso(first), End = Iso(first + (e.End - e.Start)), KeepRepeat = true };
            }
            _log.Add($"  move {e.Id.ToString("N")[^6..]} to {(target == _planId ? "plan" : target == _calendar ? "sport" : target == _aiCalendar ? "the AI's" : "another")}");
            if ((await CallAsync(ai, _host.Svc<MoveEntry>(), input)).Ok) await WantedAsync(e.Id);
        }

        private async Task NewCalendarAsync()
        {
            if (_more.Count >= 2) return;
            var email = _extra!.Next(2) == 0 ? Anna : Job;
            var account = (await _db.Data.QueryAsync("select id from outside_accounts where user_id = $1 and account_label = $2", r => r.GetGuid(0), Ct, _anna.Id, email)).FirstOrDefault();
            if (account == default) return;
            var made = await _anna.Run(_host.Svc<MakeCalendar>(), new NewCalendarInput(Name("calendar"), AccountId: account));
            _log.Add($"  a new calendar -> {(made.Ok ? "ok" : made.Error!.Code)}");
            if (!made.Ok) return;
            _more.Add((made.Value.Id, await _db.Data.ScalarAsync<string>("select google_id from google_calendar where id = $1", Ct, made.Value.Id) ?? ""));
            if (email == Job) _inJob.Add(_more[^1].Google);
            if (_extra!.Next(2) == 0) Ok(await _anna.Run(_host.Svc<UpdateCalendar>(), new CalendarChoiceInput(made.Value.Id, null, "all", null, null, null, true)));
        }

        private async Task DropCalendarAsync()
        {
            if (_more.Count == 0) return;
            var calendar = _more[_extra!.Next(_more.Count)];
            var inside = (await MineAsync()).Where(e => e.CalendarId == calendar.Id).Select(e => e.Id).Distinct().ToList();
            var done = await _anna.Run(_host.Svc<DeleteCalendar>(), calendar.Id);
            _log.Add($"  a calendar deleted -> {(done.Ok ? "ok" : done.Error!.Code)}");
            if (!done.Ok && Google.SummaryOf(At(calendar.Google), calendar.Google) is null)
            {
                // the answer was lost: the calendar is gone at Google, and the person presses delete again
                Google.ClearFaults();
                done = await _anna.Run(_host.Svc<DeleteCalendar>(), calendar.Id);
                _log.Add($"  again -> {(done.Ok ? "ok" : done.Error!.Code)}");
            }
            if (!done.Ok) return;
            _more.Remove(calendar);
            foreach (var id in inside)
            {
                Acted(id, false);
                _deleted.Add(id);
                await WantedAsync(id);
            }
        }

        /// <summary>"Die KI darf hier ändern" and "was die KI sehen darf" of the calendar with the switch, on and off.</summary>
        private async Task RightsAsync()
        {
            switch (_extra!.Next(4))
            {
                case 0: await SetRightsAsync("all", false); break;
                case 1: await SetRightsAsync("all", true); break;
                case 2: await SetRightsAsync(_extra.Next(2) == 0 ? "busy" : "none", null); break;
                default: await SetRightsAsync("all", null); break;          // seen again: that alone gives no right back
            }
        }

        private async Task ReconnectAsync()
        {
            // with two accounts one of them is disconnected, the other goes on
            var email = _app && _extra!.Next(2) == 0 ? Job : Anna;
            _log.Add($"  disconnect {(email == Job ? "job" : "anna")}, keep");
            foreach (var n in await NoticesAsync()) { _noticed.Add(n.Entry); _noticedTitles.Add(n.Title); }
            // the AI's right is gone with the connection: what waits of the AI's in that calendar must not be sent after it
            await TakenBackAsync();
            var gone = await _anna.DisconnectAsync(account: email);
            if (!gone.Ok) return;
            // sometimes the person ticks what the other account sees of a calendar that just left, and it is read there, read only, until the account is back
            if (_app && _extra!.Next(2) == 0)
            {
                var views = await _db.Data.QueryAsync("select id from google_calendar where user_id = $1 and google_id = any($2) and not twin and not is_own", r => r.GetGuid(0), Ct, _anna.Id, new[] { _plan, _google });
                foreach (var view in views) Ok(await _anna.Run(_host.Svc<UpdateCalendar>(), new CalendarChoiceInput(view, true, null, null, null)));
                if (views.Count > 0)
                {
                    _log.Add("  the other account's view is read");
                    await RoundAsync();
                }
            }
            // sometimes the person changes something while Google is not connected
            var here = (await EntriesAsync()).Where(e => e.CalendarId is null && e.SeriesId is null).ToList();
            if (here.Count > 0 && _extra!.Next(2) == 0)
            {
                var e = here[_extra.Next(here.Count)];
                var input = new MoveEntryInput(e.Id, Name("offline"), Iso(e.Start), Iso(e.End), e.AllDay, e.Busy, e.Kind, e.Location, e.Notes, e.Color, null, null, e.Reminders);
                await CallAsync(false, _host.Svc<MoveEntry>(), input);
                _wanted.Remove(e.Id);
            }
            Google.ClearFaults();
            Assert.Equal("ok", await _anna.ConnectAsync(email));
            _log.Add("  connected again");
            if (!_app)
            {
                // everything of the person's own Google calendars is read anew
                _calendar = await _db.Data.ScalarAsync<Guid>("select id from google_calendar where user_id = $1 and google_id = $2", Ct, _anna.Id, Work);
                _wanted.Clear(); _latestAi.Clear(); _outside.Clear(); _added.Clear(); _deleted.Clear(); _aiDeleted.Clear(); _aiPending.Clear(); _aiWaits.Clear(); _aiWaitsGone.Clear();
                Ok(await _anna.Run(_host.Svc<UpdateCalendar>(), new CalendarChoiceInput(_calendar, true, "all", null, null)));
            }
            await RoundAsync();
        }

        private async Task AiSwitchAsync()
        {
            _log.Add("  the AI's switch " + (_aiOn ? "off" : "on"));
            await SetRightsAsync("all", !_aiOn);
        }

        private async Task SetRightsAsync(string sight, bool? edit)
        {
            var on = sight == "all" && (edit ?? _aiOn);
            _log.Add($"  the AI sees {sight}{(edit is null ? "" : edit.Value ? ", may change" : ", may not change")}");
            if (!on) await TakenBackAsync();
            else { _aiWaits.Clear(); _aiWaitsGone.Clear(); _aiPending.Clear(); }
            _aiOn = on;
            Ok(await _anna.Run(_host.Svc<UpdateCalendar>(), new CalendarChoiceInput(_calendar, true, sight, null, null, null, edit)));
        }

        /// <summary>The AI's right to change goes: what of the AI's has not arrived by now must not arrive any more.</summary>
        private async Task TakenBackAsync()
        {
            var there = string.Join('\n', AtGoogle().Select(x => Line(x.Body)));
            // only of the calendar with the switch (THE own one stays open to the AI) and only what is still the AI's: the latest actor decides
            foreach (var e in (await MineAsync()).Where(e => e.CalendarId == _calendar && _latestAi.GetValueOrDefault(e.Id)))
                foreach (var value in new[] { e.Title, e.Location, e.Notes })
                    if (value is not null && _aiWrote.Contains(value) && !there.Contains(value, StringComparison.Ordinal))
                    {
                        if (!_aiWaits.TryGetValue(value, out var entries)) _aiWaits[value] = entries = [];
                        entries.Add(e.Id);
                    }
            foreach (var id in _aiDeleted.Where(id => _latestAi.GetValueOrDefault(id)))
            {
                var events = await _db.Data.QueryAsync("select coalesce(google_event_id, replace(id::text, '-', '')) from entry where id = $1 and calendar_id = $2", r => r.GetString(0), Ct, id, _calendar);
                foreach (var gid in events.Where(gid => Google.StoredIds(At(_google), _google).Contains(gid))) _aiWaitsGone[gid] = id;
            }
            foreach (var e in (await MineAsync()).Where(e => e.CalendarId == _calendar && e.Pending && _latestAi.GetValueOrDefault(e.Id))) _aiPending.Add(e.Id);
            // what already waited keeps being watched: the count starts where the right went
            if (_aiOn) _writesAtOff = Google.Writes.Count;
        }

        // ---------- what must hold ----------

        private Task CheckWritesAsync()
        {
            var writes = Google.Writes;
            foreach (var w in writes.Where(w => w.SendUpdates == "all"))
            {
                var id = w.Event ?? w.Body?["id"]?.GetValue<string>() ?? "";
                if (!_told.Contains(id) && !_told.Contains(id.Split('_')[0]) && !_told.Contains(id.TrimEnd('r'))) _broken ??= $"guests told of {w.Method} {id}, which nobody chose";
            }
            if (!_aiOn)
                foreach (var w in writes.Skip(_writesAtOff).Where(w => w.Calendar == _google))
                {
                    // nothing of an entry that waited as the AI's is written there; a delete (a move taken back) and confirming an event again restore what was
                    var of = w.Body?["extendedProperties"]?["private"]?["calEntry"]?.GetValue<string>() ?? w.Event;
                    if (w.Method != "DELETE" && w.Body?.ContainsKey("summary") == true && Guid.TryParse(of, out var entry) && _aiPending.Contains(entry) && _aiWrote.Contains(w.Body["summary"]!.GetValue<string>())
                        && !(_confirmed.TryGetValue(entry, out var saved) && saved.Contains(w.Body["summary"]!.GetValue<string>()))) _broken ??= $"the AI's waiting change of {of} was sent with its switch off";
                    if (w.Method == "DELETE" && w.Event is not null && _aiWaitsGone.ContainsKey(w.Event)) _broken ??= $"the AI's delete of {w.Event} was sent with its switch off";
                    foreach (var name in new[] { "summary", "location", "description" })
                        if (w.Body?[name]?.GetValue<string>() is { } value && _aiWaits.TryGetValue(value, out var entries) && entries.Any(id => !(_confirmed.TryGetValue(id, out var saved) && saved.Contains(value)))) _broken ??= $"the AI wrote \"{value}\" with its switch off";
                }
            return Task.CompletedTask;
        }

        private async Task SettleAsync()
        {
            Google.ClearFaults();
            _log.Add("  settle");
            if (_app) await ConnectBothAsync();
            for (var i = 0; i < 8; i++)
            {
                await RoundAsync();
                if (await WaitingAsync() == 0) break;
            }
            await RoundAsync();
            await CheckWritesAsync();
            if (await WaitingAsync() is > 0 and var left)
                _broken ??= $"{left} writes never leave the queue: " + string.Join("; ", await _db.Data.QueryAsync("select op || ' ' || coalesce(last_error, '') || ' ' || coalesce(google::text, '') from outbox", r => r.GetString(0), Ct));
        }

        private async Task CompareAsync()
        {
            var here = await MineAsync();
            var there = AtGoogle();
            var notices = await NoticesAsync();
            var told = notices.Select(n => n.Entry).Concat(_noticed).ToHashSet();
            var said = notices.Select(n => n.Title).Concat(_noticedTitles).ToHashSet(StringComparer.Ordinal);
            string In(Guid? calendar) => " @" + (calendar == _planId ? "plan" : calendar == _calendar ? "sport" : calendar == _aiCalendar ? "ai" : calendar?.ToString("N")[^4..]);

            // the same at both ends, as often at one as at the other
            var missing = there.Select(x => (x.Id, Line: Line(x.Body) + In(x.Calendar))).ToList();
            var extra = new List<EntryDto>();
            foreach (var e in here)
            {
                var i = missing.FindIndex(x => x.Line == Line(e) + In(e.CalendarId));
                if (i >= 0) missing.RemoveAt(i);
                else extra.Add(e);
            }
            var open = new List<string>();
            foreach (var e in extra) if (!told.Contains(e.Id) && !said.Contains(e.Title!)) open.Add("only in the app: " + Line(e) + In(e.CalendarId));
            foreach (var (id, line) in missing)
                if (!said.Contains(line.Split(" | ")[0]) && !await _db.Data.ScalarAsync<bool>("select exists (select 1 from sync_notice n join entry e on e.id = n.entry_id where n.user_id = $1 and e.google_event_id = $2)", Ct, _anna.Id, id))
                    open.Add($"only at Google ({id}): {line}");
            // never twice: the same words and times from two events. Two dates of one series may stand at the same time, when the person moved one there
            foreach (var twice in there.GroupBy(x => Line(x.Body), StringComparer.Ordinal).Where(g => g.Select(x => x.Body["recurringEventId"]?.GetValue<string>() ?? x.Id).Distinct().Count() > 1)) open.Add("twice at Google: " + twice.Key);
            // nothing the person made of an entry is gone in silence
            foreach (var (id, wanted) in _wanted)
            {
                var now = here.Where(e => e.Id == id).Select(Line).Order(StringComparer.Ordinal).ToList();
                if (!now.SequenceEqual(wanted ?? []) && !told.Contains(id)) open.Add($"lost without a word ({id}): wanted [{string.Join(" / ", wanted ?? [])}], is [{string.Join(" / ", now)}]");
            }
            if (open.Count > 0)
            {
                var text = new StringBuilder();
                foreach (var line in open.Take(8)) text.AppendLine(line);
                text.Append("notices: ").Append(string.Join("; ", notices.Select(n => $"{n.Kind} {n.Title}")));
                _broken = text.ToString();
            }
        }
    }
}

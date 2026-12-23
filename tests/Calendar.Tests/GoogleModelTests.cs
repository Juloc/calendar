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
    private const int Steps = 15, Seeds = 150, Workers = 4;

    /// <summary>Seeds that failed once: they stay. The last value says whether the fault between two calls was on when the seed failed (it has its own chance, so the sequence depends on it).</summary>
    public static TheoryData<bool, int, bool> Failed() => new()
    {
        { false, 1009, false }, { false, 1023, false }, { false, 1025, false }, { true, 1056, false },
        { false, 1155, false }, { false, 1333, false }, { false, 1381, false }, { false, 1424, false }, { false, 1462, false }, { false, 1470, false },
        { true, 1659, false }, { true, 1803, false }, { true, 1940, false }, { true, 2131, false }, { true, 2500, false }, { true, 2574, false },
        { false, 10532, true }, { false, 10661, true }, { false, 10763, true }, { false, 11527, true }, { false, 11527, false },
    };

    [Theory, MemberData(nameof(Failed))]
    public async Task A_sequence_that_failed_once_holds(bool app, int seed, bool between)
    {
        await using var run = await Run.StartAsync(app);
        var problem = await run.SequenceAsync(seed, between);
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
                if (await run.SequenceAsync(seed, between: true) is { } problem) problems.Add((seed, problem));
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

        // what one sequence did
        private Random _random = null!;
        private Random? _between;
        private readonly List<string> _log = [];
        private int _names;
        private bool _aiOn;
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
                run._calendar = Ok(await run._anna.Run(run._host.Svc<MakeCalendar>(), new NewCalendarInput("Sport (example)"))).Id;
                run._google = await run._db.Data.ScalarAsync<string>("select google_id from google_calendar where id = $1", Ct, run._calendar) ?? "";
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
        private IEnumerable<string> Calendars => _app ? [_plan, _google] : [_google];

        private async Task ResetAsync(int seed)
        {
            _random = new Random(seed);
            _log.Clear(); _told.Clear(); _wanted.Clear(); _outside.Clear(); _added.Clear(); _deleted.Clear();
            _latestAi.Clear(); _aiWrote.Clear(); _aiDeleted.Clear(); _aiWaits.Clear(); _aiWaitsGone.Clear();
            (_names, _broken, _writesAtOff) = (0, null, 0);
            Google.ClearFaults();
            foreach (var calendar in new[] { _plan, _google }) Google.Empty(Anna, calendar);
            foreach (var table in new[] { "entry", "entry_change", "sync_notice" }) await _db.Data.ExecAsync($"delete from {table} where user_id = $1", Ct, _anna.Id);
            await _db.Data.ExecAsync("update google_calendar set sync_token = null, sync_state = 'needs_full' where user_id = $1", Ct, _anna.Id);
            _aiOn = true;
            Ok(await _anna.Run(_host.Svc<UpdateCalendar>(), new CalendarChoiceInput(_calendar, true, "all", null, null, null, true)));
            await RoundAsync();
        }

        /// <param name="between">Also stop Google between two calls of a step a page sends at once, by chance of its own: the sequence of the seed stays.</param>
        public async Task<string?> SequenceAsync(int seed, bool between)
        {
            try
            {
                _between = between ? new Random(seed * 31 + 7) : null;
                await ResetAsync(seed);
                for (var i = 0; i < Steps && _broken is null; i++)
                {
                    await StepAsync();
                    await CheckWritesAsync();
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

        private List<(string Id, JsonObject Body)> AtGoogle() =>
            [.. Calendars.SelectMany(c => Google.Listed(Anna, c))
                .Where(e => DateTimeOffset.Parse((e["start"]!["dateTime"] ?? e["start"]!["date"])!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) is var s && s > DateTimeOffset.UtcNow.AddDays(-6) && s < DateTimeOffset.UtcNow.AddDays(35))
                .Select(e => (e["id"]!.GetValue<string>(), e))];

        private Task<long> WaitingAsync() => _db.Data.ScalarAsync<long>("select count(*) from outbox where user_id = $1", Ct, _anna.Id);

        private Task<List<(Guid Entry, string Kind, string Title)>> NoticesAsync() =>
            _db.Data.QueryAsync("select entry_id, kind, coalesce(lost->>'title', '') from sync_notice where user_id = $1", r => (r.GetGuid(0), r.GetString(1), r.GetString(2)), Ct, _anna.Id);

        private async Task RoundAsync(CancellationToken ct = default)
        {
            await _db.Data.ExecAsync("update google_calendar set next_sync_at = now() where user_id = $1", Ct, _anna.Id);
            await _db.Data.ExecAsync("update outbox set next_try_at = now() where user_id = $1", Ct, _anna.Id);
            await _host.Worker.SyncPersonAsync(_anna.Id, ct, wait: true);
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
            }
            var sent = System.Text.Json.JsonSerializer.Serialize(input).Replace(".0000000\\u002B00:00", "", StringComparison.Ordinal).Replace("\"AllDay\":null,", "", StringComparison.Ordinal).Replace(":null", "", StringComparison.Ordinal);
            _log.Add($"    {(ai ? "AI " : "")}{typeof(TIn).Name} {sent} -> {(result.Ok ? "ok" : result.Error!.Code)}");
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
            var ids = _app ? Google.StoredIds(Anna, calendar) : [.. Google.Listed(Anna, calendar).Select(x => x["id"]!.GetValue<string>())];
            var roll = _random.Next(10);
            if (ids.Count == 0 || roll == 0)
            {
                var at = Day(_random.Next(1, 8), _random.Next(6, 18));
                _log.Add("  Google: add");
                Google.AddEvent(Anna, calendar, Name("there"), at, at.AddHours(1));
                return;
            }
            var id = Pick(ids);
            var guests = new JsonArray(new JsonObject { ["email"] = "guest1@example.com" });
            switch (roll)
            {
                case 1 or 2:
                    _log.Add($"  Google: delete {id}");
                    Google.DeleteEventAtGoogle(Anna, calendar, id);
                    break;
                case 3 or 4:
                    _log.Add($"  Google: guests on {id}");
                    Google.SetField(Anna, calendar, id, "attendees", guests);
                    break;
                case 5 or 6:
                    var place = Name("place");
                    _log.Add($"  Google: place of {id} {place}");
                    Google.SetField(Anna, calendar, id, "location", place);
                    break;
                default:
                    var title = Name("phone");
                    _log.Add($"  Google: title of {id} {title}");
                    Google.EditEvent(Anna, calendar, id, title);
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
            if (await WaitingAsync() == 0) { _aiWaits.Clear(); _aiWaitsGone.Clear(); }
        }

        private async Task AiSwitchAsync()
        {
            _aiOn = !_aiOn;
            _log.Add("  the AI's switch " + (_aiOn ? "on" : "off"));
            _aiWaits.Clear();
            _aiWaitsGone.Clear();
            if (!_aiOn)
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
                    foreach (var gid in events.Where(gid => Google.StoredIds(Anna, _google).Contains(gid))) _aiWaitsGone[gid] = id;
                }
                _writesAtOff = Google.Writes.Count;
            }
            Ok(await _anna.Run(_host.Svc<UpdateCalendar>(), new CalendarChoiceInput(_calendar, true, "all", null, null, null, _aiOn)));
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
                    if (w.Method == "DELETE" && w.Event is not null && _aiWaitsGone.ContainsKey(w.Event)) _broken ??= $"the AI's delete of {w.Event} was sent with its switch off";
                    foreach (var name in new[] { "summary", "location", "description" })
                        if (w.Body?[name]?.GetValue<string>() is { } value && _aiWaits.TryGetValue(value, out var entries) && entries.Count > 0) _broken ??= $"the AI wrote \"{value}\" with its switch off";
                }
            return Task.CompletedTask;
        }

        private async Task SettleAsync()
        {
            Google.ClearFaults();
            _log.Add("  settle");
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
            var told = notices.Select(n => n.Entry).ToHashSet();
            var said = notices.Select(n => n.Title).ToHashSet(StringComparer.Ordinal);

            // the same at both ends, as often at one as at the other
            var missing = there.Select(x => (x.Id, Line: Line(x.Body))).ToList();
            var extra = new List<EntryDto>();
            foreach (var e in here)
            {
                var i = missing.FindIndex(x => x.Line == Line(e));
                if (i >= 0) missing.RemoveAt(i);
                else extra.Add(e);
            }
            var open = new List<string>();
            foreach (var e in extra) if (!told.Contains(e.Id) && !said.Contains(e.Title!)) open.Add("only in the app: " + Line(e));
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

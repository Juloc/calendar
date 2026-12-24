using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calendar.Entries;
using Microsoft.Extensions.Primitives;

namespace Calendar.Google;

/// <summary>
/// A stand-in for the Google Calendar API, for the tests and for running the app locally without any real account (CLAUDE.md rule 6). The OAuth side (consent, token, refresh, revoke) is the base's stand-in (<c>OutsideStandIn</c>, switched on by
/// <c>BASE_OUTSIDE_STANDIN</c>); this one answers only the few Calendar calls the app makes: the calendar list, calendars (create, delete), events (list with sync tokens, get, insert with the client's id, update by PUT or PATCH, delete), and the reads of Tasks. A request is allowed by
/// the access token the base's stand-in handed out (the account it belongs to is the account the consent signed in). It is mapped only while BOTH are on: the environment variable CALENDAR_GOOGLE_STANDIN (never in the production Compose file) in the Development
/// environment, and the base's stand-in (which refuses a real client: the start stops when one is stored); it answers only to a connection from this machine or a private network. It enforces the rule the app relies on: a calendar that is neither
/// made by the app nor the account's own refuses every write (403). All names are made up.
/// </summary>
public sealed class GoogleStandIn
{
    private readonly Base.Web.OutsideStandInState outside;
    private readonly TimeProvider time;     // CODE-05

    /// <summary>The client a test or a local run enters: the base's stand-in takes only an id with this start and the secret <see cref="Base.Web.OutsideStandInGuard.Secret"/>.</summary>
    public const string ClientId = Base.Web.OutsideStandInGuard.ClientPrefix + "client.example.com";

    private readonly object _gate = new();
    private readonly Dictionary<string, Account> _accounts = new();
    private readonly List<string> _seedOrder = [];            // the made-up accounts in the order they were made: "account-N" of the base's stand-in is the Nth
    private readonly Dictionary<string, List<(string List, string Id, string Title, string Notes, string? Due, bool Completed)>> _tasks = new();
    private int _failStatus; private string _failReason = ""; private int _failCount; private bool _down; private bool _forgetSyncTokens; private int _loseAnswers; private int _refuseWrites;

    /// <summary>Every request the stand-in saw: "METHOD path" (tests assert that no write went to a calendar the app did not create).</summary>
    public List<string> Requests { get; } = [];

    /// <summary>The query strings of the event lists ("calendar-id?query"), newest last (tests assert what a full read asks for).</summary>
    public List<string> EventListQueries { get; } = [];

    /// <summary>A write of an event the stand-in was asked for (also one it refused): which calendar, which event, who is told, and what was sent.</summary>
    public sealed record Write(string Method, string Calendar, string? Event, string? SendUpdates, string? IfMatch, JsonObject? Body);
    public List<Write> Writes { get; } = [];

    /// <summary>Called after a write was done, before it is answered (tests stop the app there, between two calls of a step).</summary>
    public Action? AfterWrite { get; set; }

    /// <summary>The next write (POST, PUT, PATCH, DELETE) is refused (403) and not done.</summary>
    public void RefuseNextWrite() { lock (_gate) _refuseWrites++; }

    /// <summary>A deleted event cannot be confirmed again (403), as Google may answer after a while.</summary>
    public bool RefuseRestore { get; set; }

    /// <summary>The next write of an event meets a newer version: the event is changed at Google between the app's last read and its write (what <c>If-Match</c> answers with 412).</summary>
    public bool ChangeBeforeNextWrite { get; set; }

    private sealed class Account { public string Email = ""; public Dictionary<string, Cal> Calendars = new(); }
    private sealed class Cal
    {
        /// <summary>Set on a calendar that another account owns and this one only sees: its events are that one's.</summary>
        public Cal? Of;
        /// <summary>The ids of the instances of each series already listed, so a later read can say which are gone.</summary>
        public Dictionary<string, HashSet<string>> Reported = new();
        public string Id = "", Summary = "", Description = "", Role = "owner", Background = "#9fe1e7"; public bool Primary, ByApp; public int Rev; public string? DataOwner; public int[] DefaultReminders = [];
        public List<Ev> Events = [];
    }
    private sealed class Ev { public string Id = ""; public string Status = "confirmed"; public JsonObject Body = new(); public int Rev; public DateTimeOffset Updated; }

    public GoogleStandIn(Base.Web.OutsideStandInState outside, TimeProvider time)
    {
        this.outside = outside; this.time = time;
        Seed("anna@example.com", "Anna");
        Seed("ben@example.com", "Ben");
        Seed("cara@example.com", "Cara");
    }

    // ---------- the world: made-up people and dates ----------

    private void Seed(string email, string who)
    {
        var a = new Account { Email = email };
        a.Calendars[email] = new Cal { Id = email, Summary = email, Primary = true, Role = "owner" };
        _tasks[email] =
        [
            ("House", "t1", "Fix the leaking tap (example)", "washer is in the drawer", time.GetUtcNow().UtcDateTime.Date.AddDays(10).ToString("yyyy-MM-dd") + "T00:00:00.000Z", false),
            ("House", "t2", "Order paint for the hallway (example)", "", null, false),
            ("Health", "t3", "Book a check-up (example)", "", time.GetUtcNow().UtcDateTime.Date.AddDays(20).ToString("yyyy-MM-dd") + "T00:00:00.000Z", false),
            ("Random", "t4", "something odd 3 h (example)", "", null, false),
            ("Random", "t5", "Already finished (example)", "", null, true),
        ];
        a.Calendars["family-dates@example.com"] = new Cal { Id = "family-dates@example.com", Summary = "Family dates", Role = "reader", Background = "#16a765" };
        a.Calendars["work-" + who.ToLowerInvariant() + "@example.com"] = new Cal { Id = "work-" + who.ToLowerInvariant() + "@example.com", Summary = who + "'s work", Role = "owner", Background = "#d50000", DataOwner = email };
        _accounts[email] = a;
        _seedOrder.Add(email);
        var day = time.GetUtcNow().UtcDateTime.Date.AddHours(9);
        AddEvent(email, "family-dates@example.com", "Dentist (example)", day.AddHours(1), day.AddHours(2));
        AddEvent(email, "work-" + who.ToLowerInvariant() + "@example.com", "Team meeting (example)", day.AddHours(3), day.AddHours(4));
        AddEvent(email, email, "Lunch with a friend (example)", day.AddHours(4), day.AddHours(5));
    }

    // ---------- controls for tests ----------

    /// <summary>Another account sees this account's calendar (as Google shares it): the same events under the same ids, with the role given.</summary>
    public void Share(string owner, string calendarId, string with, string role = "writer")
    {
        lock (_gate) { var cal = _accounts[owner].Calendars[calendarId]; _accounts[with].Calendars[calendarId] = new Cal { Id = calendarId, Summary = cal.Summary, Role = role, DataOwner = owner, Of = cal }; }
    }

    /// <summary>How many more reads of a calendar list are answered before they all fail with 503; null: none fails.</summary>
    public int? ListsBeforeFailure { get; set; }

    /// <summary>Called before the events of a calendar are listed (tests do something while a read is on its way).</summary>
    public Action<string>? BeforeEvents { get; set; }

    /// <summary>One more made-up Google account (a person's second or third): its primary calendar, the shared "Family dates" every account sees, and a work calendar of its own.</summary>
    public void AddAccount(string email, string who) { lock (_gate) Seed(email, who); }

    /// <summary>Makes an event "on the phone" in any calendar of the account (this is how a person's edit in Google's app is simulated).</summary>
    public string AddEvent(string email, string calendarId, string title, DateTimeOffset start, DateTimeOffset end, bool busy = true)
    {
        lock (_gate)
        {
            var cal = _accounts[email].Calendars[calendarId];
            var ev = new Ev { Id = "ev" + Guid.NewGuid().ToString("N")[..12], Body = new JsonObject { ["summary"] = title, ["start"] = Dt(start), ["end"] = Dt(end), ["transparency"] = busy ? "opaque" : "transparent" } };
            Touch(cal, ev);
            cal.Events.Add(ev);
            return ev.Id;
        }
    }

    public void EditEvent(string email, string calendarId, string eventId, string? title = null, DateTimeOffset? start = null, DateTimeOffset? end = null)
    {
        lock (_gate)
        {
            var cal = _accounts[email].Calendars[calendarId];
            var ev = Find(cal, eventId) is { } found ? Keep(cal, found) : throw new InvalidOperationException("no such event");
            if (title is not null) ev.Body["summary"] = title;
            if (start is { } s) ev.Body["start"] = Dt(s);
            if (end is { } e) ev.Body["end"] = Dt(e);
            Touch(cal, ev);
        }
    }

    /// <summary>The JSON the app wrote or Google holds for an event, with place, note, colour, repeat and reminder as they were stored (the stand-in keeps the whole body, as Google does); null when there is none.</summary>
    public JsonObject? BodyOf(string email, string calendarId, string eventId)
    {
        lock (_gate) return Find(_accounts[email].Calendars[calendarId], eventId) is { Status: not "cancelled" } e ? (JsonObject)e.Body.DeepClone() : null;
    }

    /// <summary>Sets any field of an event (a person's edit in Google's app of place, note, colour, repeat or reminder); null removes it.</summary>
    public void SetField(string email, string calendarId, string eventId, string field, JsonNode? value)
    {
        lock (_gate) { var cal = _accounts[email].Calendars[calendarId]; var ev = Keep(cal, Find(cal, eventId)!); ev.Body[field] = value; Touch(cal, ev); }
    }

    /// <summary>Makes an event one that the app cannot read (a start that is no date), as a real calendar may hold one; its id stays.</summary>
    public void BreakEvent(string email, string calendarId, string eventId)
    {
        lock (_gate) { var cal = _accounts[email].Calendars[calendarId]; var ev = cal.Events.Single(e => e.Id == eventId); ev.Body["start"] = new JsonObject { ["date"] = "not a date" }; Touch(cal, ev); }
    }

    /// <summary>The event (or one date of a series) as Google holds it, deleted ones too; null when there is none.</summary>
    public JsonObject? Raw(string email, string calendarId, string eventId)
    {
        lock (_gate) { var cal = _accounts[email].Calendars[calendarId]; return Find(cal, eventId) is { } e ? (JsonObject)EventJson(e) : null; }
    }

    /// <summary>The events of a calendar as Google lists them one by one (a series as its dates), not deleted ones.</summary>
    public List<JsonObject> Listed(string email, string calendarId)
    {
        lock (_gate) { var cal = _accounts[email].Calendars[calendarId]; return [.. Expanded(cal).Where(e => e.Status != "cancelled").Select(e => (JsonObject)EventJson(e))]; }
    }

    /// <summary>The ids of the series and single events of a calendar that are not deleted.</summary>
    public List<string> StoredIds(string email, string calendarId)
    {
        lock (_gate) return [.. _accounts[email].Calendars[calendarId].Events.Where(e => e.Status != "cancelled").Select(e => e.Id)];
    }

    public void DeleteEventAtGoogle(string email, string calendarId, string eventId)
    {
        lock (_gate) { var cal = _accounts[email].Calendars[calendarId]; var ev = Keep(cal, Find(cal, eventId)!); ev.Status = "cancelled"; Touch(cal, ev); }
    }

    public IReadOnlyList<(string Id, string Title, DateTimeOffset Start)> EventsOf(string email, string calendarId)
    {
        lock (_gate)
            return _accounts[email].Calendars[calendarId].Events.Where(e => e.Status != "cancelled")
                .Select(e => (e.Id, e.Body["summary"]?.GetValue<string>() ?? "", DateTimeOffset.Parse((e.Body["start"]!["dateTime"] ?? e.Body["start"]!["date"])!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal))).ToList();
    }

    /// <summary>A calendar of somebody else that is shared with the account with the manage-sharing right: it lists as 'owner' (used to test that such a calendar is never adopted).</summary>
    public void AddSharedOwnerCalendar(string email, string id, string summary, string description) { lock (_gate) _accounts[email].Calendars[id] = new Cal { Id = id, Summary = summary, Description = description, Role = "owner", DataOwner = "somebody@example.com" }; }
    /// <summary>Any calendar of the account's list: its role and who owns its data (null: Google names none).</summary>
    public void AddCalendar(string email, string id, string summary, string role = "owner", string? dataOwner = null) { lock (_gate) _accounts[email].Calendars[id] = new Cal { Id = id, Summary = summary, Role = role, DataOwner = dataOwner }; }
    /// <summary>An event with any JSON body (to test that a malformed or hostile one does not stop the calendar).</summary>
    public void AddRawEvent(string email, string calendarId, JsonObject body) { lock (_gate) { var cal = _accounts[email].Calendars[calendarId]; var ev = new Ev { Id = "ev" + Guid.NewGuid().ToString("N")[..12], Body = body }; Touch(cal, ev); cal.Events.Add(ev); } }
    /// <summary>The calendar's default reminders (popups this many minutes before), as the calendar list reports them; an event with <c>reminders.useDefault</c> true gets them.</summary>
    public void SetDefaultReminder(string email, string calendarId, params int[] minutes) { lock (_gate) _accounts[email].Calendars[calendarId].DefaultReminders = minutes; }
    /// <summary>The colour the calendar list reports for a calendar.</summary>
    public void SetBackground(string email, string calendarId, string hex) { lock (_gate) _accounts[email].Calendars[calendarId].Background = hex; }
    public void RemoveCalendarFromList(string email, string id) { lock (_gate) _accounts[email].Calendars.Remove(id); }
    /// <summary>How many writes to Google Tasks were attempted (always refused).</summary>
    public int TaskWrites { get; private set; }
    public void AddTask(string email, string list, string id, string title, string notes = "", string? due = null, bool completed = false) { lock (_gate) _tasks[email].Add((list, id, title, notes, due, completed)); }
    public string? SummaryOf(string email, string id) { lock (_gate) return _accounts[email].Calendars.GetValueOrDefault(id)?.Summary; }
    public string? OwnCalendarId(string email) { lock (_gate) return _accounts[email].Calendars.Values.FirstOrDefault(c => c.ByApp)?.Id; }
    public bool HasCalendar(string email, string id) { lock (_gate) return _accounts[email].Calendars.ContainsKey(id); }
    public string[] ByAppCalendars(string email) { lock (_gate) return _accounts[email].Calendars.Values.Where(c => c.ByApp).Select(c => c.Id).ToArray(); }

    public void FailNext(int status, string reason = "", int times = 1) { lock (_gate) { _failStatus = status; _failReason = reason; _failCount = times; } }
    /// <summary>Nothing fails any more.</summary>
    public void ClearFaults() { lock (_gate) { _failCount = 0; _down = false; _loseAnswers = 0; _refuseWrites = 0; ChangeBeforeNextWrite = false; AfterWrite = null; } }
    /// <summary>Empties a calendar and what was recorded of the writes (a test that runs many sequences in one app).</summary>
    public void Empty(string email, string calendarId) { lock (_gate) { var cal = _accounts[email].Calendars[calendarId]; cal.Events.Clear(); cal.Reported.Clear(); Writes.Clear(); Requests.Clear(); EventListQueries.Clear(); } }
    public void SetDown(bool down) { lock (_gate) _down = down; }
    /// <summary>The next write (POST, PUT, PATCH, DELETE) is done at Google but its answer never arrives (the app sees a 503): what a timeout after the request left looks like.</summary>
    public void LoseNextWriteAnswer(int times = 1) { lock (_gate) _loseAnswers = times; }
    /// <summary>Every write takes this long (tests make two requests overlap with it); the stand-in handles one request at a time, so the writes of two callers queue behind each other.</summary>
    public TimeSpan WriteLatency { get; set; }
    /// <summary>Every sync token handed out so far stops working (answer 410).</summary>
    public void ExpireSyncTokens() { lock (_gate) _forgetSyncTokens = true; }
    /// <summary>The tokens the person's account holds at the base's stand-in (what the app was handed): refresh tokens that were not revoked.</summary>
    public string[] RefreshTokens(string email) { lock (outside.Gate) return outside.Refresh.Where(r => r.Value == email && !outside.Revoked.Contains(r.Key)).Select(r => r.Key).ToArray(); }
    public string[] AccessTokens(string email) { lock (outside.Gate) return outside.Access.Where(r => r.Value == email && !outside.Revoked.Contains(r.Key)).Select(r => r.Key).ToArray(); }
    public int RefreshTokenCount(string email) => RefreshTokens(email).Length;
    /// <summary>Takes the account's access back at the provider: every token of it stops working (the person revoked it in the Google account).</summary>
    public void RevokeAll(string email) { lock (outside.Gate) foreach (var k in outside.Refresh.Where(r => r.Value == email).Select(r => r.Key).Concat(outside.Access.Where(r => r.Value == email).Select(r => r.Key)).ToList()) outside.Revoked.Add(k); }

    private static JsonObject Dt(DateTimeOffset t) => new() { ["dateTime"] = t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), ["timeZone"] = "UTC" };

    private void Touch(Cal cal, Ev ev) { ev.Rev = ++cal.Rev; ev.Updated = time.GetUtcNow(); }

    // ---------- the HTTP side ----------

    public void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/standin/google");
        // guard: the stand-in answers only to a connection from this machine or a private network (the Docker bridge counts); the Host header is never trusted
        g.AddEndpointFilter(async (ctx, next) => IsLocalConnection(ctx.HttpContext) ? await next(ctx) : Results.NotFound());
        g.MapGet("/", () => Results.Text($"Stand-in for the Google Calendar API (made-up data). The sign-in is the base's stand-in. Client id: {ClientId}  Client secret: {Base.Web.OutsideStandInGuard.Secret}", "text/plain"));

        var tasks = g.MapGroup("/tasks/v1");
        tasks.MapGet("/users/@me/lists", (HttpContext c) => Call(c, (a, email) => Results.Json(new { items = _tasks[email].Select(t => t.List).Distinct().Select(l => new { id = "list-" + l.ToLowerInvariant(), title = l }) })));
        tasks.MapGet("/lists/{id}/tasks", (string id, HttpContext c) => Call(c, (a, email) =>
            Results.Json(new { items = _tasks[email].Where(t => "list-" + t.List.ToLowerInvariant() == id && (c.Request.Query["showCompleted"] == "true" || !t.Completed)).Select(t => new { id = t.Id, title = t.Title, notes = t.Notes, due = t.Due, status = t.Completed ? "completed" : "needsAction" }) })));
        // Google Tasks is read only for this app: every write is refused (and counted, so a test can see none was tried)
        tasks.MapMethods("/{**rest}", ["POST", "PUT", "PATCH", "DELETE"], (HttpContext c) => { lock (_gate) TaskWrites++; return Error(403, "insufficientPermissions"); });

        var api = g.MapGroup("/calendar/v3");
        api.MapGet("/users/me/calendarList", (HttpContext c) => Call(c, (a, _) => ListCalendars(a)));
        api.MapPost("/calendars", async (HttpContext c) => { var body = await Body(c); return Call(c, (a, _) => InsertCalendar(a, body)); });
        api.MapMethods("/calendars/{id}", ["PATCH"], async (string id, HttpContext c) => { var body = await Body(c); return Call(c, (a, _) => RenameCalendar(a, id, body)); });
        api.MapDelete("/calendars/{id}", (string id, HttpContext c) => Call(c, (a, _) => DeleteCalendar(a, id)));
        api.MapGet("/calendars/{id}/events", (string id, HttpContext c) => Call(c, (a, _) => ListEvents(a, id, c.Request.Query)));
        api.MapGet("/users/me/calendarList/{id}", (string id, HttpContext c) => Call(c, (a, _) => a.Calendars.ContainsKey(id) ? Results.Json(new { id }) : Error(404, "notFound")));
        api.MapGet("/calendars/{id}/events/{eid}", (string id, string eid, HttpContext c) => Call(c, (a, _) => GetEvent(a, id, eid)));
        api.MapMethods("/calendars/{id}/events/{eid}", ["PATCH"], async (string id, string eid, HttpContext c) => { var body = await Body(c); return Call(c, (a, _) => WriteEvent(a, id, eid, c, body, merge: true)); });
        api.MapPost("/calendars/{id}/events", async (string id, HttpContext c) => { var body = await Body(c); return Call(c, (a, _) => WriteEvent(a, id, null, c, body)); });
        api.MapPut("/calendars/{id}/events/{eid}", async (string id, string eid, HttpContext c) => { var body = await Body(c); return Call(c, (a, _) => WriteEvent(a, id, eid, c, body)); });
        api.MapDelete("/calendars/{id}/events/{eid}", (string id, string eid, HttpContext c) => Call(c, (a, _) => DeleteEvent(a, id, eid, c)));
        api.MapPost("/calendars/{id}/events/{eid}/move", (string id, string eid, HttpContext c) => Call(c, (a, _) => MoveEvent(a, id, eid, c)));
    }

    private static async Task<JsonObject> Body(HttpContext c) => (await JsonNode.ParseAsync(c.Request.Body) as JsonObject) ?? new JsonObject();

    public static bool IsLocalConnection(HttpContext c) => IsPrivate(c.Connection.RemoteIpAddress) && IsPrivate(c.Connection.LocalIpAddress ?? System.Net.IPAddress.Loopback);

    private static bool IsPrivate(System.Net.IPAddress? ip)
    {
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
            ? b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254)
            : (b[0] & 0xfe) == 0xfc;                                  // fc00::/7
    }

    /// <summary>Common frame of every calendar call: records it, applies "down" and a scheduled failure, checks the token (one the base's stand-in handed out and did not revoke; its account is the account that signed in at the consent).</summary>
    /// <summary>Requests of this account are not answered until <see cref="Release"/> is set (tests: a slow account must hold up no other).</summary>
    public (string Email, ManualResetEventSlim Release)? Slow { get; set; }

    private IResult Call(HttpContext c, Func<Account, string, IResult> run)
    {
        if (Slow is { } slow && c.Request.Headers.Authorization.ToString() is ['B', 'e', 'a', 'r', 'e', 'r', ' ', .. var held] && outside.AccountOf(held) is { } waits && Resolve(waits) == slow.Email)
            slow.Release.Wait(TimeSpan.FromSeconds(30));
        lock (_gate)
        {
            Requests.Add($"{c.Request.Method} {c.Request.Path.Value!["/standin/google".Length..]}");
            if (Requests.Count > 2000) Requests.RemoveRange(0, 1000);
            if (_down) return Results.StatusCode(503);
            if (_failCount > 0) { _failCount--; return Error(_failStatus, _failReason); }
            var bearer = c.Request.Headers.Authorization.ToString();
            if (!bearer.StartsWith("Bearer ") || outside.AccountOf(bearer[7..]) is not { } who || Resolve(who) is not { } email || !_accounts.TryGetValue(email, out var account)) return Error(401, "authError");
            var write = c.Request.Method != "GET";
            if (write && WriteLatency > TimeSpan.Zero) Thread.Sleep(WriteLatency);
            if (write && _refuseWrites > 0) { _refuseWrites--; return Error(403, "forbidden"); }
            var result = run(account, email);
            if (write) AfterWrite?.Invoke();
            if (write && _loseAnswers > 0) { _loseAnswers--; return Results.StatusCode(503); }
            return result;
        }
    }

    /// <summary>The made-up account a consent signed in: an address of ours as it is; "account-N" (what the base's stand-in signs in when nobody chose: N from 1) is the Nth made-up account (anna, ben, cara), so a local connect finds a primary calendar.</summary>
    private string? Resolve(string who)
    {
        if (_accounts.ContainsKey(who)) return who;
        return who.StartsWith("account-", StringComparison.Ordinal) && int.TryParse(who["account-".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= _seedOrder.Count ? _seedOrder[n - 1] : null;
    }

    private static IResult Error(int status, string reason) => Results.Json(new { error = new { code = status, errors = new[] { new { reason } } } }, statusCode: status);

    private IResult ListCalendars(Account a) =>
        ListsBeforeFailure is { } left && (ListsBeforeFailure = Math.Max(left - 1, 0)) >= 0 && left <= 0 ? Error(503, "backendError") : Results.Json(new JsonObject { ["items"] = new JsonArray(a.Calendars.Values.Select(c => (JsonNode)new JsonObject
        {
            ["id"] = c.Id, ["summary"] = c.Summary, ["backgroundColor"] = c.Background, ["accessRole"] = c.Role, ["description"] = c.Description, ["primary"] = c.Primary, ["dataOwner"] = c.Primary ? null : c.DataOwner,
            ["defaultReminders"] = new JsonArray(c.DefaultReminders.Select(m => (JsonNode)new JsonObject { ["method"] = "popup", ["minutes"] = m }).ToArray()),
        }).ToArray()) });

    private IResult InsertCalendar(Account a, JsonObject body)
    {
        var id = "app-" + Random() + "@group.calendar.example.com";
        a.Calendars[id] = new Cal { Id = id, Summary = body["summary"]?.GetValue<string>() ?? "", Description = body["description"]?.GetValue<string>() ?? "", Role = "owner", ByApp = true, DataOwner = a.Email };
        return Results.Json(new { id, summary = a.Calendars[id].Summary });
    }

    private IResult RenameCalendar(Account a, string id, JsonObject body)
    {
        if (!a.Calendars.TryGetValue(id, out var c)) return Error(404, "notFound");
        if (!c.ByApp) return Error(403, "forbidden");
        c.Summary = body["summary"]?.GetValue<string>() ?? c.Summary;
        return Results.Json(new { id, summary = c.Summary });
    }

    private IResult DeleteCalendar(Account a, string id) =>
        a.Calendars.TryGetValue(id, out var c) && c.ByApp ? (a.Calendars.Remove(id) ? Results.NoContent() : Results.NotFound()) : (a.Calendars.ContainsKey(id) ? Error(403, "forbidden") : Error(404, "notFound"));

    private IResult ListEvents(Account a, string id, IQueryCollection q)
    {
        BeforeEvents?.Invoke(id);
        if (!a.Calendars.TryGetValue(id, out var cal)) return Error(404, "notFound");
        cal = cal.Of ?? cal;
        EventListQueries.Add(id + "?" + string.Join("&", q.Select(x => x.Key + "=" + x.Value)));
        var sinceRev = 0;
        if (q.TryGetValue("syncToken", out var tok))
        {
            if (_forgetSyncTokens || !tok.ToString().StartsWith("st-") || !int.TryParse(tok.ToString()[3..], out sinceRev)) return Error(410, "fullSyncRequired");
        }
        else _forgetSyncTokens = false;         // a full read makes the world consistent again
        // timeMin (a full read only; Google refuses it with a sync token): what ended before it is not listed
        var since = sinceRev == 0 && q.TryGetValue("timeMin", out var tm) && DateTimeOffset.TryParse(tm.ToString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t0) ? t0 : (DateTimeOffset?)null;
        bool Ended(Ev e) => since is { } f && e.Body["end"]?["dateTime"]?.GetValue<string>() is { } end && DateTimeOffset.TryParse(end, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t1) && t1 <= f;
        var events = q["singleEvents"] == "true" ? Singly(cal, sinceRev) : cal.Events.Where(e => e.Rev > sinceRev && (sinceRev > 0 || e.Status != "cancelled"));
        var items = events.Where(e => !Ended(e)).Select(e => EventJson(e)).ToArray();
        return Results.Json(new JsonObject { ["items"] = new JsonArray(items), ["nextSyncToken"] = "st-" + cal.Rev });
    }

    // ---------- series, listed one by one as Google does with singleEvents=true ----------

    private static bool IsSeries(Ev e) => e.Body["recurrence"] is JsonArray { Count: > 0 };

    /// <summary>Every single event and every date of every series (changed dates as they are).</summary>
    private IEnumerable<Ev> Expanded(Cal cal) =>
        cal.Events.Where(e => !IsSeries(e)).Concat(cal.Events.Where(e => IsSeries(e) && e.Status != "cancelled").SelectMany(m => Dates(m).Where(d => cal.Events.All(x => x.Id != d.Id))));

    private List<Ev> Singly(Cal cal, int sinceRev)
    {
        var list = new List<Ev>();
        list.AddRange(cal.Events.Where(e => !IsSeries(e) && e.Rev > sinceRev && (sinceRev > 0 || e.Status != "cancelled")));
        foreach (var m in cal.Events.Where(IsSeries).ToList())
        {
            if (sinceRev > 0 && m.Rev <= sinceRev) continue;
            var now = m.Status == "cancelled" ? [] : Dates(m).Where(d => cal.Events.All(x => x.Id != d.Id)).ToList();
            list.AddRange(now);
            var ids = now.Select(d => d.Id).Concat(cal.Events.Where(x => x.Id.StartsWith(m.Id + "_", StringComparison.Ordinal) && x.Status != "cancelled" && m.Status != "cancelled").Select(x => x.Id)).ToHashSet();
            if (sinceRev > 0 && cal.Reported.TryGetValue(m.Id, out var before)) list.AddRange(before.Where(x => !ids.Contains(x) && list.All(l => l.Id != x)).Select(x => new Ev { Id = x, Status = "cancelled" }));
            cal.Reported[m.Id] = ids;
        }
        return list;
    }

    private static string Key(SeriesOccurrence o, bool allDay) => allDay ? o.Date.ToString("yyyyMMdd", CultureInfo.InvariantCulture) : o.Start.UtcDateTime.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    /// <summary>The dates of a series from 40 days ago to 200 days ahead, each as Google lists it (id "series_start").</summary>
    private IEnumerable<Ev> Dates(Ev master)
    {
        var body = master.Body;
        var allDay = body["start"]?["date"] is not null;
        var zone = body["start"]?["timeZone"]?.GetValue<string>() ?? "UTC";
        DateTimeOffset At(string name) => DateTimeOffset.Parse((body[name]!["dateTime"] ?? body[name]!["date"])!.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime();
        var start = At("start");
        var (rule, exdates) = Recurrence.FromGoogleLines(body["recurrence"]!.AsArray().Select(x => x!.GetValue<string>()), allDay ? "UTC" : zone);
        if (rule is null) yield break;
        var now = time.GetUtcNow();
        foreach (var o in Recurrence.Expand(start, At("end"), allDay, allDay ? "UTC" : zone, rule, exdates, now.AddDays(-40), now.AddDays(200)))
        {
            var copy = (JsonObject)body.DeepClone();
            copy.Remove("recurrence");
            JsonObject Moment(DateTimeOffset at) => allDay ? new() { ["date"] = at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) }
                : new() { ["dateTime"] = at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), ["timeZone"] = zone };
            copy["start"] = Moment(o.Start);
            copy["end"] = Moment(o.End);
            copy["recurringEventId"] = master.Id;
            copy["originalStartTime"] = Moment(o.Start);
            yield return new Ev { Id = master.Id + "_" + Key(o, allDay), Body = copy, Rev = master.Rev, Updated = master.Updated };
        }
    }

    /// <summary>A stored event, or one date of a series that was never changed by itself (deleted when its series is).</summary>
    private Ev? Find(Cal cal, string id)
    {
        if (cal.Events.FirstOrDefault(e => e.Id == id) is { } stored) return stored;
        if (id.LastIndexOf('_') is var cut and > 0 && cal.Events.FirstOrDefault(e => e.Id == id[..cut] && IsSeries(e)) is { } master && Dates(master).FirstOrDefault(d => d.Id == id) is { } date)
        {
            if (master.Status == "cancelled") date.Status = "cancelled";
            return date;
        }
        return null;
    }

    /// <summary>A date of a series that is changed becomes an event of its own (an exception).</summary>
    private static Ev Keep(Cal cal, Ev ev)
    {
        if (!cal.Events.Contains(ev)) cal.Events.Add(ev);
        return ev;
    }

    private static JsonNode EventJson(Ev e)
    {
        if (e.Status == "cancelled") return new JsonObject { ["id"] = e.Id, ["status"] = "cancelled" };
        var o = (JsonObject)e.Body.DeepClone();
        o["id"] = e.Id; o["status"] = e.Status; o["etag"] = $"\"{e.Rev}\""; o["updated"] = e.Updated.ToString("o", CultureInfo.InvariantCulture);
        return o;
    }

    private IResult GetEvent(Account a, string calId, string eventId)
    {
        if (!a.Calendars.TryGetValue(calId, out var cal)) return Error(404, "notFound");
        cal = cal.Of ?? cal;
        if (Find(cal, eventId) is not { } ev) return Error(404, "notFound");
        // a deleted event still says what it was (the organizer's calendar keeps the details)
        if (ev.Status != "cancelled") return Results.Json(EventJson(ev));
        var o = (JsonObject)ev.Body.DeepClone();
        o["id"] = ev.Id; o["status"] = "cancelled"; o["etag"] = $"\"{ev.Rev}\"";
        return Results.Json(o);
    }

    /// <summary>What the account may write: calendars the app created, and those that are the account's own.</summary>
    private static bool Writable(Account a, Cal c) => c.ByApp || c.Role == "owner" && (c.Primary || string.Equals(c.DataOwner, a.Email, StringComparison.OrdinalIgnoreCase));

    private void Seen(HttpContext c, string calendar, string? eventId, JsonObject? body)
    {
        Writes.Add(new(c.Request.Method, calendar, eventId, c.Request.Query["sendUpdates"].FirstOrDefault(), c.Request.Headers.IfMatch.FirstOrDefault(), (JsonObject?)body?.DeepClone()));
    }

    /// <summary>An insert (the id is the client's when it sends one; a repeat of it is 409, also for a deleted event, as Google answers), an update that replaces (PUT) or one that only changes what the body names (PATCH: <paramref name="merge"/>; null removes a field).</summary>
    private IResult WriteEvent(Account a, string calId, string? eventId, HttpContext c, JsonObject body, bool merge = false)
    {
        Seen(c, calId, eventId, body);
        if (!a.Calendars.TryGetValue(calId, out var cal)) return Error(404, "notFound");
        if (!Writable(a, cal)) return Error(403, "forbidden");           // the rule the app relies on: no write outside its own calendars and the account's own
        cal = cal.Of ?? cal;
        Ev? ev;
        if (eventId is null)
        {
            var wanted = body["id"] is { } idNode && idNode.GetValueKind() == JsonValueKind.String ? idNode.GetValue<string>() : null;
            if (wanted is not null && (wanted.Length is < 5 or > 1024 || wanted.Any(ch => !(ch is >= '0' and <= '9' || ch is >= 'a' and <= 'v')))) return Error(400, "invalid");      // base32hex
            if (wanted is not null && cal.Events.Any(e => e.Id == wanted)) return Error(409, "duplicate");
            ev = new Ev { Id = wanted ?? "ev" + Random() }; cal.Events.Add(ev);
        }
        else
        {
            ev = Find(cal, eventId);
            Meanwhile(cal, ev);
            var restoring = merge && body["status"] is { } st && st.GetValueKind() == JsonValueKind.String && st.GetValue<string>() == "confirmed";          // a deleted event is made again by an update that confirms it
            if (ev is null || (ev.Status == "cancelled" && !restoring)) return Error(404, "notFound");
            if (restoring && ev.Status == "cancelled" && RefuseRestore) return Error(403, "forbidden");
            if (c.Request.Headers.TryGetValue("If-Match", out StringValues im) && im.ToString() != $"\"{ev.Rev}\"") return Error(412, "conditionNotMet");
        }
        // Google knows the event colours 1 to 11 only
        if (body["colorId"] is { } ci && (ci.GetValueKind() != JsonValueKind.String || !int.TryParse(ci.GetValue<string>(), out var cid) || cid is < 1 or > 11)) return Error(400, "invalid");
        if (body["reminders"]?["overrides"] is JsonArray { Count: > 5 }) return Error(400, "invalid");
        body.Remove("id"); body.Remove("status");
        var series = IsSeries(ev);
        var whenBefore = series ? ev.Body["start"]!.ToJsonString() + ev.Body["recurrence"]!.ToJsonString() : "";
        if (eventId is not null) Keep(cal, ev);
        if (merge && eventId is not null) Merge(ev.Body, body);
        else ev.Body = body;
        ev.Status = "confirmed"; Touch(cal, ev);
        // a series that moved or got another rule loses the dates that were changed by themselves and are none of its dates any more
        if (series && whenBefore != ev.Body["start"]!.ToJsonString() + (ev.Body["recurrence"]?.ToJsonString() ?? "[]"))
        {
            var still = IsSeries(ev) ? Dates(ev).Select(d => d.Id).ToHashSet() : [];
            foreach (var changed in cal.Events.Where(e => e.Id.StartsWith(ev.Id + "_", StringComparison.Ordinal) && !still.Contains(e.Id)).ToList()) { changed.Status = "cancelled"; Touch(cal, changed); }
        }
        return Results.Json(EventJson(ev));
    }

    /// <summary>The merge of a PATCH: objects are merged by their fields, anything else (arrays too) is replaced, null removes.</summary>
    private static void Merge(JsonObject target, JsonObject patch)
    {
        foreach (var (key, value) in patch.ToList())
        {
            if (value is null) target.Remove(key);
            else if (value is JsonObject po && target[key] is JsonObject to) Merge(to, po);
            else target[key] = value.DeepClone();
        }
    }

    private void Meanwhile(Cal cal, Ev? ev)
    {
        if (!ChangeBeforeNextWrite || ev is null) return;
        ChangeBeforeNextWrite = false;
        Keep(cal, ev);
        ev.Body["summary"] = "changed meanwhile (example)";
        Touch(cal, ev);
    }

    /// <summary>events.move: the event goes to another calendar of the same account with everything it holds, guests too; where it was, it is gone.</summary>
    private IResult MoveEvent(Account a, string calId, string eventId, HttpContext c)
    {
        Seen(c, calId, eventId, null);
        var destination = c.Request.Query["destination"].ToString();
        if (!a.Calendars.TryGetValue(calId, out var from) || !a.Calendars.TryGetValue(destination, out var to)) return Error(404, "notFound");
        if (!Writable(a, from) || !Writable(a, to)) return Error(403, "forbidden");
        (from, to) = (from.Of ?? from, to.Of ?? to);
        if (Find(from, eventId) is not { } ev || ev.Status == "cancelled") return Error(404, "notFound");
        if (to.Events.FirstOrDefault(e => e.Id == eventId) is { } there)
        {
            if (there.Status != "cancelled") return Error(409, "duplicate");
            to.Events.Remove(there);          // moved back to where it was: what was left of it gives way
        }
        var moved = new Ev { Id = ev.Id, Body = (JsonObject)ev.Body.DeepClone() };
        to.Events.Add(moved);
        Touch(to, moved);
        Keep(from, ev); ev.Status = "cancelled"; Touch(from, ev);
        return Results.Json(EventJson(moved));
    }

    private IResult DeleteEvent(Account a, string calId, string eventId, HttpContext c)
    {
        Seen(c, calId, eventId, null);
        if (!a.Calendars.TryGetValue(calId, out var cal)) return Error(404, "notFound");
        if (!Writable(a, cal)) return Error(403, "forbidden");
        cal = cal.Of ?? cal;
        var ev = Find(cal, eventId);
        Meanwhile(cal, ev);
        if (ev is null || ev.Status == "cancelled") return Error(410, "deleted");
        if (c.Request.Headers.TryGetValue("If-Match", out StringValues im) && im.ToString() != $"\"{ev.Rev}\"") return Error(412, "conditionNotMet");
        Keep(cal, ev); ev.Status = "cancelled"; Touch(cal, ev);
        return Results.NoContent();
    }

    private static string Random() => Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant();
}

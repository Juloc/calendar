using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Primitives;

namespace Calendar.Google;

/// <summary>
/// A stand-in for the Google Calendar API, for the tests and for running the app locally without any real account (CLAUDE.md rule 6). The OAuth side (consent, token, refresh, revoke) is the base's stand-in (<c>OutsideStandIn</c>, switched on by
/// <c>BASE_OUTSIDE_STANDIN</c>); this one answers only the few Calendar calls the app makes: the calendar list, calendars (create, delete), events (list with sync tokens, get, insert with the client's id, update by PUT or PATCH, delete), and the reads of Tasks. A request is allowed by
/// the access token the base's stand-in handed out (the account it belongs to is the account the consent signed in). It is mapped only while BOTH are on: the environment variable CALENDAR_GOOGLE_STANDIN (never in the production Compose file) in the Development
/// environment, and the base's stand-in (which refuses a real client: the start stops when one is stored); it answers only to a connection from this machine or a private network. It enforces the rule the app relies on: a calendar the app did not create
/// refuses every write (403). All names are made up.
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
    private int _failStatus; private string _failReason = ""; private int _failCount; private bool _down; private bool _forgetSyncTokens; private int _loseAnswers;

    /// <summary>Every request the stand-in saw: "METHOD path" (tests assert that no write went to a calendar the app did not create).</summary>
    public List<string> Requests { get; } = [];

    /// <summary>The query strings of the event lists ("calendar-id?query"), newest last (tests assert what a full read asks for).</summary>
    public List<string> EventListQueries { get; } = [];

    private sealed class Account { public string Email = ""; public Dictionary<string, Cal> Calendars = new(); }
    private sealed class Cal
    {
        public string Id = "", Summary = "", Description = "", Role = "owner", Background = "#9fe1e7"; public bool Primary, ByApp; public int Rev; public int[] DefaultReminders = [];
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
        a.Calendars["work-" + who.ToLowerInvariant() + "@example.com"] = new Cal { Id = "work-" + who.ToLowerInvariant() + "@example.com", Summary = who + "'s work", Role = "owner", Background = "#d50000" };
        _accounts[email] = a;
        _seedOrder.Add(email);
        var day = time.GetUtcNow().UtcDateTime.Date.AddHours(9);
        AddEvent(email, "family-dates@example.com", "Dentist (example)", day.AddHours(1), day.AddHours(2));
        AddEvent(email, "work-" + who.ToLowerInvariant() + "@example.com", "Team meeting (example)", day.AddHours(3), day.AddHours(4));
        AddEvent(email, email, "Lunch with a friend (example)", day.AddHours(4), day.AddHours(5));
    }

    // ---------- controls for tests ----------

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
            var ev = cal.Events.Single(e => e.Id == eventId);
            if (title is not null) ev.Body["summary"] = title;
            if (start is { } s) ev.Body["start"] = Dt(s);
            if (end is { } e) ev.Body["end"] = Dt(e);
            Touch(cal, ev);
        }
    }

    /// <summary>The JSON the app wrote or Google holds for an event, with place, note, colour, repeat and reminder as they were stored (the stand-in keeps the whole body, as Google does); null when there is none.</summary>
    public JsonObject? BodyOf(string email, string calendarId, string eventId)
    {
        lock (_gate) return _accounts[email].Calendars[calendarId].Events.FirstOrDefault(e => e.Id == eventId && e.Status != "cancelled")?.Body.DeepClone() as JsonObject;
    }

    /// <summary>Sets any field of an event (a person's edit in Google's app of place, note, colour, repeat or reminder); null removes it.</summary>
    public void SetField(string email, string calendarId, string eventId, string field, JsonNode? value)
    {
        lock (_gate) { var cal = _accounts[email].Calendars[calendarId]; var ev = cal.Events.Single(e => e.Id == eventId); ev.Body[field] = value; Touch(cal, ev); }
    }

    /// <summary>Makes an event one that the app cannot read (a start that is no date), as a real calendar may hold one; its id stays.</summary>
    public void BreakEvent(string email, string calendarId, string eventId)
    {
        lock (_gate) { var cal = _accounts[email].Calendars[calendarId]; var ev = cal.Events.Single(e => e.Id == eventId); ev.Body["start"] = new JsonObject { ["date"] = "not a date" }; Touch(cal, ev); }
    }

    public void DeleteEventAtGoogle(string email, string calendarId, string eventId)
    {
        lock (_gate) { var cal = _accounts[email].Calendars[calendarId]; var ev = cal.Events.Single(e => e.Id == eventId); ev.Status = "cancelled"; Touch(cal, ev); }
    }

    public IReadOnlyList<(string Id, string Title, DateTimeOffset Start)> EventsOf(string email, string calendarId)
    {
        lock (_gate)
            return _accounts[email].Calendars[calendarId].Events.Where(e => e.Status != "cancelled")
                .Select(e => (e.Id, e.Body["summary"]?.GetValue<string>() ?? "", DateTimeOffset.Parse(e.Body["start"]!["dateTime"]!.GetValue<string>(), CultureInfo.InvariantCulture))).ToList();
    }

    /// <summary>A calendar of somebody else that is shared with the account with the manage-sharing right: it lists as 'owner' (used to test that such a calendar is never adopted).</summary>
    public void AddSharedOwnerCalendar(string email, string id, string summary, string description) { lock (_gate) _accounts[email].Calendars[id] = new Cal { Id = id, Summary = summary, Description = description, Role = "owner" }; }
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
        api.MapDelete("/calendars/{id}/events/{eid}", (string id, string eid, HttpContext c) => Call(c, (a, _) => DeleteEvent(a, id, eid)));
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
    private IResult Call(HttpContext c, Func<Account, string, IResult> run)
    {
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
            var result = run(account, email);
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
        Results.Json(new JsonObject { ["items"] = new JsonArray(a.Calendars.Values.Select(c => (JsonNode)new JsonObject
        {
            ["id"] = c.Id, ["summary"] = c.Summary, ["backgroundColor"] = c.Background, ["accessRole"] = c.Role, ["description"] = c.Description, ["primary"] = c.Primary,
            ["defaultReminders"] = new JsonArray(c.DefaultReminders.Select(m => (JsonNode)new JsonObject { ["method"] = "popup", ["minutes"] = m }).ToArray()),
        }).ToArray()) });

    private IResult InsertCalendar(Account a, JsonObject body)
    {
        var id = "app-" + Random() + "@group.calendar.example.com";
        a.Calendars[id] = new Cal { Id = id, Summary = body["summary"]?.GetValue<string>() ?? "", Description = body["description"]?.GetValue<string>() ?? "", Role = "owner", ByApp = true };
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
        if (!a.Calendars.TryGetValue(id, out var cal)) return Error(404, "notFound");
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
        var items = cal.Events.Where(e => e.Rev > sinceRev && (sinceRev > 0 || e.Status != "cancelled") && !Ended(e)).Select(e => EventJson(e)).ToArray();
        return Results.Json(new JsonObject { ["items"] = new JsonArray(items), ["nextSyncToken"] = "st-" + cal.Rev });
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
        return cal.Events.FirstOrDefault(e => e.Id == eventId) is { } ev ? Results.Json(EventJson(ev)) : Error(404, "notFound");
    }

    /// <summary>An insert (the id is the client's when it sends one; a repeat of it is 409, also for a deleted event, as Google answers), an update that replaces (PUT) or one that only changes what the body names (PATCH: <paramref name="merge"/>; null removes a field).</summary>
    private IResult WriteEvent(Account a, string calId, string? eventId, HttpContext c, JsonObject body, bool merge = false)
    {
        if (!a.Calendars.TryGetValue(calId, out var cal)) return Error(404, "notFound");
        if (!cal.ByApp) return Error(403, "forbidden");           // the rule the app relies on: no write outside the calendar it created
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
            ev = cal.Events.FirstOrDefault(e => e.Id == eventId);
            var restoring = merge && body["status"] is { } st && st.GetValueKind() == JsonValueKind.String && st.GetValue<string>() == "confirmed";          // a deleted event is made again by an update that confirms it
            if (ev is null || (ev.Status == "cancelled" && !restoring)) return Error(404, "notFound");
            if (c.Request.Headers.TryGetValue("If-Match", out StringValues im) && im.ToString() != $"\"{ev.Rev}\"") return Error(412, "conditionNotMet");
        }
        // Google knows the event colours 1 to 11 only
        if (body["colorId"] is { } ci && (ci.GetValueKind() != JsonValueKind.String || !int.TryParse(ci.GetValue<string>(), out var cid) || cid is < 1 or > 11)) return Error(400, "invalid");
        if (body["reminders"]?["overrides"] is JsonArray { Count: > 5 }) return Error(400, "invalid");
        body.Remove("id"); body.Remove("status");
        if (merge && eventId is not null) { if (ev.Status == "cancelled") ev.Body = new JsonObject(); Merge(ev.Body, body); }
        else ev.Body = body;
        ev.Status = "confirmed"; Touch(cal, ev);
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

    private IResult DeleteEvent(Account a, string calId, string eventId)
    {
        if (!a.Calendars.TryGetValue(calId, out var cal)) return Error(404, "notFound");
        if (!cal.ByApp) return Error(403, "forbidden");
        var ev = cal.Events.FirstOrDefault(e => e.Id == eventId);
        if (ev is null || ev.Status == "cancelled") return Error(410, "deleted");
        ev.Status = "cancelled"; Touch(cal, ev);
        return Results.NoContent();
    }

    private static string Random() => Convert.ToHexString(RandomNumberGenerator.GetBytes(10)).ToLowerInvariant();
}

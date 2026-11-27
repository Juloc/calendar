using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Primitives;

namespace Calendar.Google;

/// <summary>
/// A stand-in for Google, for the tests and for running the app locally without any real account (CLAUDE.md rule 6). It is mapped only when the
/// environment variable CALENDAR_GOOGLE_STANDIN is set (never in the production Compose file) and answers the few calls the app makes:
/// the consent page, token exchange and refresh, revoke, the calendar list, calendars (create, delete), events (list with sync tokens, insert, update, delete).
/// It enforces the rule the app relies on: a calendar the app did not create refuses every write (403). All names are made up.
/// </summary>
public sealed class GoogleStandIn
{
    public const string ClientId = "standin-client.example.com", ClientSecret = "standin-secret-not-real";

    private readonly object _gate = new();
    private readonly Dictionary<string, Account> _accounts = new();
    private readonly Dictionary<string, (string Email, string Scopes, string Redirect, string Challenge)> _codes = new();
    private readonly Dictionary<string, (string Email, string Scopes)> _refresh = new();
    private readonly Dictionary<string, (string Email, string Scopes, DateTimeOffset Expires)> _access = new();
    private readonly Dictionary<string, HashSet<string>> _granted = new();
    private readonly Dictionary<string, List<(string List, string Id, string Title, string Notes, string? Due, bool Completed)>> _tasks = new();
    private int _failStatus; private string _failReason = ""; private int _failCount; private bool _down; private bool _forgetSyncTokens;

    public int AccessLifetimeSeconds { get; set; } = 3600;
    /// <summary>Every request the stand-in saw: "METHOD path" (tests assert that no write went to a calendar the app did not create).</summary>
    public List<string> Requests { get; } = [];
    /// <summary>A scope the stand-in adds to every grant (to prove the app refuses a grant that is too wide).</summary>
    public string? ExtraScope { get; set; }

    private sealed class Account { public string Email = ""; public Dictionary<string, Cal> Calendars = new(); }
    private sealed class Cal
    {
        public string Id = "", Summary = "", Description = "", Role = "owner"; public bool Primary, ByApp; public int Rev;
        public List<Ev> Events = [];
    }
    private sealed class Ev { public string Id = ""; public string Status = "confirmed"; public JsonObject Body = new(); public int Rev; public DateTimeOffset Updated; }

    public GoogleStandIn()
    {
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
            ("House", "t1", "Fix the leaking tap (example)", "washer is in the drawer", DateTime.UtcNow.Date.AddDays(10).ToString("yyyy-MM-dd") + "T00:00:00.000Z", false),
            ("House", "t2", "Order paint for the hallway (example)", "", null, false),
            ("Health", "t3", "Book a check-up (example)", "", DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd") + "T00:00:00.000Z", false),
            ("Random", "t4", "something odd 3 h (example)", "", null, false),
            ("Random", "t5", "Already finished (example)", "", null, true),
        ];
        a.Calendars["family-dates@example.com"] = new Cal { Id = "family-dates@example.com", Summary = "Family dates", Role = "reader" };
        a.Calendars["work-" + who.ToLowerInvariant() + "@example.com"] = new Cal { Id = "work-" + who.ToLowerInvariant() + "@example.com", Summary = who + "'s work", Role = "owner" };
        _accounts[email] = a;
        var day = DateTimeOffset.UtcNow.Date.AddHours(9);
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
    public void RemoveCalendarFromList(string email, string id) { lock (_gate) _accounts[email].Calendars.Remove(id); }
    /// <summary>How many writes to Google Tasks were attempted (always refused).</summary>
    public int TaskWrites { get; private set; }
    public void AddTask(string email, string list, string id, string title, string notes = "", string? due = null, bool completed = false) { lock (_gate) _tasks[email].Add((list, id, title, notes, due, completed)); }
    public string? OwnCalendarId(string email) { lock (_gate) return _accounts[email].Calendars.Values.FirstOrDefault(c => c.ByApp)?.Id; }
    public bool HasCalendar(string email, string id) { lock (_gate) return _accounts[email].Calendars.ContainsKey(id); }
    public string[] ByAppCalendars(string email) { lock (_gate) return _accounts[email].Calendars.Values.Where(c => c.ByApp).Select(c => c.Id).ToArray(); }

    public void FailNext(int status, string reason = "", int times = 1) { lock (_gate) { _failStatus = status; _failReason = reason; _failCount = times; } }
    public void SetDown(bool down) { lock (_gate) _down = down; }
    /// <summary>Every sync token handed out so far stops working (answer 410).</summary>
    public void ExpireSyncTokens() { lock (_gate) _forgetSyncTokens = true; }
    public void RevokeAll(string email) { lock (_gate) { foreach (var k in _refresh.Where(r => r.Value.Email == email).Select(r => r.Key).ToList()) _refresh.Remove(k); foreach (var k in _access.Where(r => r.Value.Email == email).Select(r => r.Key).ToList()) _access.Remove(k); } }
    public string[] RefreshTokens(string email) { lock (_gate) return _refresh.Where(r => r.Value.Email == email).Select(r => r.Key).ToArray(); }
    public string[] AccessTokens(string email) { lock (_gate) return _access.Where(r => r.Value.Email == email).Select(r => r.Key).ToArray(); }
    public int RefreshTokenCount(string email) { lock (_gate) return _refresh.Count(r => r.Value.Email == email); }

    private static JsonObject Dt(DateTimeOffset t) => new() { ["dateTime"] = t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), ["timeZone"] = "UTC" };

    private static void Touch(Cal cal, Ev ev) { ev.Rev = ++cal.Rev; ev.Updated = DateTimeOffset.UtcNow; }

    // ---------- the HTTP side ----------

    public void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/standin/google");
        // guard: the stand-in answers only to a connection from this machine or a private network (the Docker bridge counts); the Host header is never trusted
        g.AddEndpointFilter(async (ctx, next) => IsLocalConnection(ctx.HttpContext) ? await next(ctx) : Results.NotFound());
        g.MapGet("/", () => Results.Text($"Stand-in for Google (made-up data). Client id: {ClientId}  Client secret: {ClientSecret}", "text/plain"));
        g.MapGet("/auth", Auth);
        g.MapPost("/auth/approve", Approve);
        g.MapPost("/token", Token);
        g.MapPost("/revoke", Revoke);

        var tasks = g.MapGroup("/tasks/v1");
        tasks.MapGet("/users/@me/lists", (HttpContext c) => Call(c, GoogleScopes.TasksRead, (a, email) => Results.Json(new { items = _tasks[email].Select(t => t.List).Distinct().Select(l => new { id = "list-" + l.ToLowerInvariant(), title = l }) })));
        tasks.MapGet("/lists/{id}/tasks", (string id, HttpContext c) => Call(c, GoogleScopes.TasksRead, (a, email) =>
            Results.Json(new { items = _tasks[email].Where(t => "list-" + t.List.ToLowerInvariant() == id && (c.Request.Query["showCompleted"] == "true" || !t.Completed)).Select(t => new { id = t.Id, title = t.Title, notes = t.Notes, due = t.Due, status = t.Completed ? "completed" : "needsAction" }) })));
        // Google Tasks is read only for this app: every write is refused (and counted, so a test can see none was tried)
        tasks.MapMethods("/{**rest}", ["POST", "PUT", "PATCH", "DELETE"], (HttpContext c) => { lock (_gate) TaskWrites++; return Error(403, "insufficientPermissions"); });

        var api = g.MapGroup("/calendar/v3");
        api.MapGet("/users/me/calendarList", (HttpContext c) => Call(c, GoogleScopes.CalendarList, (a, _) => ListCalendars(a)));
        api.MapPost("/calendars", async (HttpContext c) => { var body = await Body(c); return Call(c, GoogleScopes.AppCreated, (a, _) => InsertCalendar(a, body)); });
        api.MapDelete("/calendars/{id}", (string id, HttpContext c) => Call(c, GoogleScopes.AppCreated, (a, _) => DeleteCalendar(a, id)));
        api.MapGet("/calendars/{id}/events", (string id, HttpContext c) => Call(c, GoogleScopes.EventsRead, (a, _) => ListEvents(a, id, c.Request.Query)));
        api.MapPost("/calendars/{id}/events", async (string id, HttpContext c) => { var body = await Body(c); return Call(c, GoogleScopes.AppCreated, (a, _) => WriteEvent(a, id, null, c, body)); });
        api.MapPut("/calendars/{id}/events/{eid}", async (string id, string eid, HttpContext c) => { var body = await Body(c); return Call(c, GoogleScopes.AppCreated, (a, _) => WriteEvent(a, id, eid, c, body)); });
        api.MapDelete("/calendars/{id}/events/{eid}", (string id, string eid, HttpContext c) => Call(c, GoogleScopes.AppCreated, (a, _) => DeleteEvent(a, id, eid)));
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

    private IResult Auth(HttpContext c)
    {
        var q = c.Request.Query;
        var html = new StringBuilder("<!doctype html><meta charset=utf-8><title>Stand-in for Google</title><link rel=stylesheet href=/base/base.css><main class=\"page narrow stack\"><section class=\"card stack\"><h1>Stand-in for Google</h1><p>Made-up accounts. No real Google account is involved.</p>");
        html.Append("<form method=post action=/standin/google/auth/approve class=\"form stack\">");
        foreach (var k in new[] { "client_id", "redirect_uri", "state", "code_challenge", "include_granted_scopes" })
            html.Append($"<input type=hidden name={k} value=\"{WebUtility.HtmlEncode(q[k].ToString())}\">");
        foreach (var scope in q["scope"].ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            html.Append($"<label class=check><input type=checkbox name=scope value=\"{WebUtility.HtmlEncode(scope)}\" checked> {WebUtility.HtmlEncode(scope.Replace("https://www.googleapis.com/auth/", ""))}</label>");
        lock (_gate) foreach (var email in _accounts.Keys)
            html.Append($"<button class=\"btn primary\" name=email value=\"{email}\">Continue as {email}</button>");
        html.Append("</form></section></main>");
        return Results.Content(html.ToString(), "text/html");
    }

    private IResult Approve(HttpContext c)
    {
        var f = c.Request.Form;
        var email = f["email"].ToString();
        lock (_gate)
        {
            // only the app's own return address (path /google/callback on a local host) is a valid target: no open redirect
            if (!_accounts.ContainsKey(email) || f["client_id"] != ClientId || !Uri.TryCreate(f["redirect_uri"].ToString(), UriKind.Absolute, out var back)
                || back.AbsolutePath != "/google/callback" || !(back.IsLoopback || back.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))) return Results.BadRequest();
            var code = "code-" + Random();
            var union = f["scope"].Select(s => s!).Concat(ExtraScope is null ? [] : [ExtraScope]).ToHashSet();
            if (f["include_granted_scopes"] == "true" && _granted.TryGetValue(email, out var before)) union.UnionWith(before);          // the second consent adds to the first
            _granted[email] = union;
            var scopes = string.Join(' ', union);
            _codes[code] = (email, scopes, f["redirect_uri"].ToString(), f["code_challenge"].ToString());
            var sep = f["redirect_uri"].ToString().Contains('?') ? '&' : '?';
            return Results.Redirect($"{f["redirect_uri"]}{sep}code={code}&state={Uri.EscapeDataString(f["state"].ToString())}&scope={Uri.EscapeDataString(scopes)}");
        }
    }

    private IResult Token(HttpContext c)
    {
        var f = c.Request.Form;
        lock (_gate)
        {
            if (_down) return Results.StatusCode(503);
            if (f["client_id"] != ClientId || f["client_secret"] != ClientSecret) return Results.Json(new { error = "invalid_client" }, statusCode: 401);
            switch (f["grant_type"].ToString())
            {
                case "authorization_code":
                    if (!_codes.Remove(f["code"].ToString(), out var grant) || grant.Redirect != f["redirect_uri"].ToString()) return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                    // PKCE: when a challenge was sent, the verifier must match it
                    if (grant.Challenge.Length > 0 && Pkce.Challenge(f["code_verifier"].ToString()) != grant.Challenge) return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                    var rt = "rt-" + Random();
                    _refresh[rt] = (grant.Email, grant.Scopes);
                    return Results.Json(NewAccess(grant.Email, grant.Scopes, rt));
                case "refresh_token":
                    if (!_refresh.TryGetValue(f["refresh_token"].ToString(), out var r)) return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
                    return Results.Json(NewAccess(r.Email, r.Scopes, null));
                default:
                    return Results.Json(new { error = "unsupported_grant_type" }, statusCode: 400);
            }
        }
    }

    private object NewAccess(string email, string scopes, string? refresh)
    {
        var at = "at-" + Random();
        _access[at] = (email, scopes, DateTimeOffset.UtcNow.AddSeconds(AccessLifetimeSeconds));
        return refresh is null ? new { access_token = at, expires_in = AccessLifetimeSeconds, scope = scopes, token_type = "Bearer" }
                               : new { access_token = at, refresh_token = refresh, expires_in = AccessLifetimeSeconds, scope = scopes, token_type = "Bearer" };
    }

    private IResult Revoke(HttpContext c)
    {
        var t = c.Request.Form["token"].ToString();
        lock (_gate)
        {
            if (_refresh.Remove(t, out var r)) foreach (var k in _access.Where(a => a.Value.Email == r.Email).Select(a => a.Key).ToList()) _access.Remove(k);
            else _access.Remove(t);
        }
        return Results.Ok();
    }

    /// <summary>Common frame of every calendar call: records it, applies "down" and a scheduled failure, checks the token and the scope.</summary>
    private IResult Call(HttpContext c, string scope, Func<Account, string, IResult> run)
    {
        lock (_gate)
        {
            Requests.Add($"{c.Request.Method} {c.Request.Path.Value!["/standin/google".Length..]}");
            if (Requests.Count > 2000) Requests.RemoveRange(0, 1000);
            if (_down) return Results.StatusCode(503);
            if (_failCount > 0) { _failCount--; return Error(_failStatus, _failReason); }
            var bearer = c.Request.Headers.Authorization.ToString();
            if (!bearer.StartsWith("Bearer ") || !_access.TryGetValue(bearer[7..], out var t) || t.Expires < DateTimeOffset.UtcNow) return Error(401, "authError");
            if (!t.Scopes.Split(' ').Contains(scope)) return Error(403, "insufficientPermissions");
            return run(_accounts[t.Email], t.Email);
        }
    }

    private static IResult Error(int status, string reason) => Results.Json(new { error = new { code = status, errors = new[] { new { reason } } } }, statusCode: status);

    private IResult ListCalendars(Account a) =>
        Results.Json(new JsonObject { ["items"] = new JsonArray(a.Calendars.Values.Select(c => (JsonNode)new JsonObject
        {
            ["id"] = c.Id, ["summary"] = c.Summary, ["accessRole"] = c.Role, ["description"] = c.Description, ["primary"] = c.Primary,
        }).ToArray()) });

    private IResult InsertCalendar(Account a, JsonObject body)
    {
        var id = "app-" + Random() + "@group.calendar.example.com";
        a.Calendars[id] = new Cal { Id = id, Summary = body["summary"]?.GetValue<string>() ?? "", Description = body["description"]?.GetValue<string>() ?? "", Role = "owner", ByApp = true };
        return Results.Json(new { id, summary = a.Calendars[id].Summary });
    }

    private IResult DeleteCalendar(Account a, string id) =>
        a.Calendars.TryGetValue(id, out var c) && c.ByApp ? (a.Calendars.Remove(id) ? Results.NoContent() : Results.NotFound()) : (a.Calendars.ContainsKey(id) ? Error(403, "forbidden") : Error(404, "notFound"));

    private IResult ListEvents(Account a, string id, IQueryCollection q)
    {
        if (!a.Calendars.TryGetValue(id, out var cal)) return Error(404, "notFound");
        var sinceRev = 0;
        if (q.TryGetValue("syncToken", out var tok))
        {
            if (_forgetSyncTokens || !tok.ToString().StartsWith("st-") || !int.TryParse(tok.ToString()[3..], out sinceRev)) return Error(410, "fullSyncRequired");
        }
        else _forgetSyncTokens = false;         // a full read makes the world consistent again
        var items = cal.Events.Where(e => e.Rev > sinceRev && (sinceRev > 0 || e.Status != "cancelled")).Select(e => EventJson(e)).ToArray();
        return Results.Json(new JsonObject { ["items"] = new JsonArray(items), ["nextSyncToken"] = "st-" + cal.Rev });
    }

    private static JsonNode EventJson(Ev e)
    {
        if (e.Status == "cancelled") return new JsonObject { ["id"] = e.Id, ["status"] = "cancelled" };
        var o = (JsonObject)e.Body.DeepClone();
        o["id"] = e.Id; o["status"] = e.Status; o["etag"] = $"\"{e.Rev}\""; o["updated"] = e.Updated.ToString("o", CultureInfo.InvariantCulture);
        return o;
    }

    private IResult WriteEvent(Account a, string calId, string? eventId, HttpContext c, JsonObject body)
    {
        if (!a.Calendars.TryGetValue(calId, out var cal)) return Error(404, "notFound");
        if (!cal.ByApp) return Error(403, "forbidden");           // the rule the app relies on: no write outside the calendar it created
        Ev? ev;
        if (eventId is null) { ev = new Ev { Id = "ev" + Random() }; cal.Events.Add(ev); }
        else
        {
            ev = cal.Events.FirstOrDefault(e => e.Id == eventId);
            if (ev is null || ev.Status == "cancelled") return Error(404, "notFound");
            if (c.Request.Headers.TryGetValue("If-Match", out StringValues im) && im.ToString() != $"\"{ev.Rev}\"") return Error(412, "conditionNotMet");
        }
        ev.Body = body; ev.Status = "confirmed"; Touch(cal, ev);
        return Results.Json(EventJson(ev));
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

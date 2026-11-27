using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calendar.Fixed;

namespace Calendar.Google;

/// <summary>Where Google's three services are. The real addresses are the defaults; the stand-in (GoogleStandIn) replaces them for tests and local runs.</summary>
public sealed record GoogleUrls(string AuthUrl, string TokenUrl, string RevokeUrl, string CalendarBase, string TasksBase)
{
    public static readonly GoogleUrls Real = new("https://accounts.google.com/o/oauth2/v2/auth", "https://oauth2.googleapis.com/token",
        "https://oauth2.googleapis.com/revoke", "https://www.googleapis.com/calendar/v3", "https://tasks.googleapis.com/tasks/v1");

    /// <param name="origin">The address the server itself reaches the stand-in at (it runs inside the app).</param>
    public bool IsStandIn => AuthUrl.StartsWith("/standin/", StringComparison.Ordinal);

    public static GoogleUrls StandIn(string origin) => new("/standin/google/auth", origin + "/standin/google/token", origin + "/standin/google/revoke", origin + "/standin/google/calendar/v3", origin + "/standin/google/tasks/v1");
}

/// <summary>The scopes the app asks for and nothing else (ARCHITECTURE.md 2.1).</summary>
public static class GoogleScopes
{
    public const string CalendarList = "https://www.googleapis.com/auth/calendar.calendarlist.readonly";
    public const string EventsRead = "https://www.googleapis.com/auth/calendar.events.readonly";
    public const string AppCreated = "https://www.googleapis.com/auth/calendar.app.created";
    public static readonly string[] Wanted = [CalendarList, EventsRead, AppCreated];
    /// <summary>The one optional scope: only for the one-time read-in of Google Tasks, asked for in a second consent and given up again afterwards (docs/MILESTONE-4.md 6).</summary>
    public const string TasksRead = "https://www.googleapis.com/auth/tasks.readonly";

    /// <summary>missing: asked but not granted; extra: granted but never asked for (the connection is refused and the token revoked). The tasks scope is allowed, never required.</summary>
    public static (string[] Missing, string[] Extra) Compare(string granted)
    {
        var got = granted.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (Wanted.Where(w => !got.Contains(w)).ToArray(), got.Where(g => !Wanted.Contains(g) && g != TasksRead).ToArray());
    }

    public static bool HasTasks(string granted) => granted.Split(' ').Contains(TasksRead);
}

public enum GoogleFailure { Auth, InvalidGrant, Forbidden, RateLimited, NotFound, Gone, PreconditionFailed, Unavailable, Other }

/// <summary>A failed call, reduced to a fixed class. The text of Google's answer is never kept (it may carry names).</summary>
public sealed class GoogleException(GoogleFailure failure, string code) : Exception(code)
{
    public GoogleFailure Failure { get; } = failure;
}

public sealed record GoogleCalendarInfo(string Id, string Summary, string AccessRole, bool Primary, string? Description = null);
public sealed record TokenResponse(string AccessToken, string? RefreshToken, int ExpiresIn, string Scope);
public sealed record GoogleEvent(string Id, string Status, string? Title, DateTimeOffset? Start, DateTimeOffset? End, bool AllDay, bool Busy, string? Etag, DateTimeOffset? Updated, string? CalEntry)
{
    public bool Cancelled => Status == "cancelled";
}
public sealed record EventPage(List<GoogleEvent> Events, string? NextPageToken, string? NextSyncToken);

/// <summary>
/// The HTTP side of Google. This class is the only place that sends anything but a plain read: the token calls (a POST by definition), and the
/// write calls <see cref="InsertEvent"/>, <see cref="UpdateEvent"/>, <see cref="DeleteEvent"/>, <see cref="InsertCalendar"/>, <see cref="DeleteCalendar"/>.
/// The event writes are <c>internal</c> and called from <see cref="GoogleWriter"/> only, which takes the calendar from the person's own-calendar row
/// (a test scans the sources for both rules).
/// </summary>
public sealed class GoogleClient(HttpClient http, GoogleUrls endpoints)
{
    public GoogleUrls Endpoints => endpoints;

    // ---------- sign-in and tokens ----------

    /// <summary>PKCE for the web-server flow is not confirmed by Google's page (ARCHITECTURE.md 2.3): one switch if the first real trial shows Google refuses it.</summary>
    public const bool UsePkce = true;

    public string AuthorizeUrl(string clientId, string redirectUri, string state, string verifier, bool forTasks = false, string? loginHint = null)
    {
        var q = new Dictionary<string, string>
        {
            ["response_type"] = "code", ["client_id"] = clientId, ["redirect_uri"] = redirectUri, ["scope"] = forTasks ? GoogleScopes.TasksRead : string.Join(' ', GoogleScopes.Wanted),
            ["access_type"] = "offline", ["prompt"] = forTasks ? "consent" : "consent select_account", ["include_granted_scopes"] = forTasks ? "true" : "false", ["state"] = state,   // the second consent adds to the first
        };
        if (loginHint is { Length: > 0 }) q["login_hint"] = loginHint;          // the account that is connected: the second consent opens for it, not for whichever account is active on the device
        if (UsePkce) { q["code_challenge"] = Pkce.Challenge(verifier); q["code_challenge_method"] = "S256"; }
        return endpoints.AuthUrl + "?" + string.Join('&', q.Select(kv => kv.Key + "=" + Uri.EscapeDataString(kv.Value)));
    }

    public Task<TokenResponse> ExchangeCodeAsync(string clientId, string clientSecret, string code, string redirectUri, string verifier, CancellationToken ct)
    {
        var form = new Dictionary<string, string> { ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = redirectUri, ["client_id"] = clientId, ["client_secret"] = clientSecret };
        if (UsePkce) form["code_verifier"] = verifier;
        return TokenAsync(form, ct);
    }

    public Task<TokenResponse> RefreshAsync(string clientId, string clientSecret, string refreshToken, CancellationToken ct) =>
        TokenAsync(new() { ["grant_type"] = "refresh_token", ["refresh_token"] = refreshToken, ["client_id"] = clientId, ["client_secret"] = clientSecret }, ct);

    private async Task<TokenResponse> TokenAsync(Dictionary<string, string> form, CancellationToken ct)
    {
        using var res = await SendAsync(new HttpRequestMessage(HttpMethod.Post, endpoints.TokenUrl) { Content = new FormUrlEncodedContent(form) }, ct);
        var body = await ReadAsync(res, ct);
        if (!res.IsSuccessStatusCode)
            throw new GoogleException(body.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String && e.GetString() == "invalid_grant" ? GoogleFailure.InvalidGrant : Classify(res.StatusCode, body), "token");
        return new TokenResponse(body.GetProperty("access_token").GetString()!, body.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null,
            body.TryGetProperty("expires_in", out var ex) ? ex.GetInt32() : 3600, body.TryGetProperty("scope", out var sc) ? sc.GetString() ?? "" : "");
    }

    /// <summary>Best effort: the answer is not needed, the token is forgotten locally in any case.</summary>
    public async Task RevokeAsync(string token, CancellationToken ct)
    {
        try
        {
            using var res = await SendAsync(new HttpRequestMessage(HttpMethod.Post, endpoints.RevokeUrl) { Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["token"] = token }) }, ct);
        }
        catch (GoogleException) { /* unreachable or refused: forgotten locally anyway */ }
    }

    // ---------- reads ----------

    public const int PageSize = 250, MaxPages = 20, MaxBodyBytes = 8 << 20;
    private const string EventFields = "items(id,status,summary,start,end,transparency,etag,updated,extendedProperties/private/calEntry),nextPageToken,nextSyncToken";

    public async Task<List<GoogleCalendarInfo>> ListCalendarsAsync(string token, CancellationToken ct)
    {
        var list = new List<GoogleCalendarInfo>();
        string? page = null;
        var pages = 0;
        do
        {
            var body = await GetAsync(token, "/users/me/calendarList?minAccessRole=freeBusyReader&maxResults=250&fields=" + Uri.EscapeDataString("items(id,summary,summaryOverride,accessRole,primary,description),nextPageToken") + (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page)), ct);
            if (++pages > MaxPages) throw new GoogleException(GoogleFailure.Other, "too_many_calendars");
            if (body.TryGetProperty("items", out var items))
                foreach (var i in items.EnumerateArray())
                    list.Add(new(i.GetProperty("id").GetString()!, EventJson.Clean((i.TryGetProperty("summaryOverride", out var so) ? so.GetString() : null) ?? (i.TryGetProperty("summary", out var sm) ? sm.GetString() : null), 200),
                        i.TryGetProperty("accessRole", out var ar) ? ar.GetString()! : "reader", i.TryGetProperty("primary", out var p) && p.GetBoolean(),
                        i.TryGetProperty("description", out var ds) ? ds.GetString() : null));
            page = body.TryGetProperty("nextPageToken", out var np) ? np.GetString() : null;
        } while (page is not null);
        return list;
    }

    /// <summary>One page of events. With a sync token the parameters must match the first call (Google refuses others), so there are none besides it.</summary>
    public async Task<EventPage> ListEventsAsync(string token, string calendarId, string? syncToken, string? pageToken, TimeZoneInfo zone, CancellationToken ct)
    {
        // no timeMin/timeMax: Google does not allow them together with a sync token (events.list reference); the window is applied by the caller
        var q = "singleEvents=true&maxResults=" + PageSize + "&fields=" + Uri.EscapeDataString(EventFields) + (syncToken is null ? "" : "&syncToken=" + Uri.EscapeDataString(syncToken)) + (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken));
        var body = await GetAsync(token, $"/calendars/{Uri.EscapeDataString(calendarId)}/events?{q}", ct);
        // an event that cannot be read (a date that overflows, a missing id) is skipped, never allowed to stop the calendar
        var events = body.TryGetProperty("items", out var items) ? items.EnumerateArray().Select(e => EventJson.TryParse(e, zone)).OfType<GoogleEvent>().ToList() : [];
        return new(events, body.TryGetProperty("nextPageToken", out var np) ? np.GetString() : null, body.TryGetProperty("nextSyncToken", out var ns) ? ns.GetString() : null);
    }

    // ---------- Google Tasks: reads only, there is no method here that sends anything else ----------

    public async Task<List<(string Id, string Title)>> ListTaskListsAsync(string token, CancellationToken ct)
    {
        var all = new List<(string, string)>();
        string? page = null; var pages = 0;
        do
        {
            var body = await CallAsync(HttpMethod.Get, token, "/users/@me/lists?maxResults=100&fields=" + Uri.EscapeDataString("items(id,title),nextPageToken") + (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page)), null, null, ct, endpoints.TasksBase);
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("items", out var items))
                foreach (var i in items.EnumerateArray()) if (i.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 and <= 300 } ident) all.Add((ident, TextClean.Clean(i.TryGetProperty("title", out var t) ? t.GetString() : "", 200)));
            page = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("nextPageToken", out var np) ? np.GetString() : null;
            if (++pages > 10 || all.Count > 50) break;
        } while (page is not null);
        return all.Take(50).ToList();
    }

    public sealed record GoogleTask(string Id, string Title, string Notes, DateOnly? Due, bool Completed);

    public async Task<List<GoogleTask>> ListTasksAsync(string token, string listId, bool includeCompleted, int max, CancellationToken ct)
    {
        var all = new List<GoogleTask>();
        string? page = null; var pages = 0;
        do
        {
            var q = $"?maxResults=100&showCompleted={(includeCompleted ? "true" : "false")}&showHidden={(includeCompleted ? "true" : "false")}&showDeleted=false&fields=" + Uri.EscapeDataString("items(id,title,notes,status,due,deleted,hidden),nextPageToken") + (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page));
            var body = await CallAsync(HttpMethod.Get, token, $"/lists/{Uri.EscapeDataString(listId)}/tasks" + q, null, null, ct, endpoints.TasksBase);
            if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("items", out var items))
                foreach (var i in items.EnumerateArray())
                {
                    try
                    {
                        if ((i.TryGetProperty("deleted", out var d) && d.ValueKind == JsonValueKind.True) || (i.TryGetProperty("hidden", out var hd) && hd.ValueKind == JsonValueKind.True && !includeCompleted)) continue;
                        var id = i.GetProperty("id").GetString()!;
                        var title = TextClean.Clean(i.TryGetProperty("title", out var t) ? t.GetString() : "", 200);
                        if (id.Length is 0 or > 300 || title.Length == 0) continue;
                        DateOnly? due = i.TryGetProperty("due", out var du) && DateTimeOffset.TryParse(du.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) && dt.Year is >= 2000 and <= 2100 ? DateOnly.FromDateTime(dt.UtcDateTime) : null;   // only the date counts
                        all.Add(new(id, title, TextClean.Clean(i.TryGetProperty("notes", out var n) ? n.GetString() : "", 4000), due, i.TryGetProperty("status", out var s) && s.GetString() == "completed"));
                    }
                    catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { /* an item that cannot be read is skipped */ }
                    if (all.Count >= max) return all;
                }
            page = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("nextPageToken", out var np) ? np.GetString() : null;
        } while (page is not null && ++pages <= MaxPages);
        return all;
    }

    // ---------- writes (see the class remark) ----------

    internal async Task<GoogleEvent> InsertEvent(string token, string calendarId, JsonObject body, TimeZoneInfo zone, CancellationToken ct) =>
        EventJson.Parse(await WriteAsync(HttpMethod.Post, token, $"/calendars/{Uri.EscapeDataString(calendarId)}/events", body, null, ct), zone);

    internal async Task<GoogleEvent> UpdateEvent(string token, string calendarId, string eventId, JsonObject body, string? etag, TimeZoneInfo zone, CancellationToken ct) =>
        EventJson.Parse(await WriteAsync(HttpMethod.Put, token, $"/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}", body, etag, ct), zone);

    internal Task DeleteEvent(string token, string calendarId, string eventId, CancellationToken ct) =>
        WriteAsync(HttpMethod.Delete, token, $"/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}", null, null, ct);

    /// <summary>Creates a secondary calendar. Allowed by the scope calendar.app.created.</summary>
    internal async Task<GoogleCalendarInfo> InsertCalendar(string token, string summary, string description, string timeZone, CancellationToken ct)
    {
        var body = await WriteAsync(HttpMethod.Post, token, "/calendars", new JsonObject { ["summary"] = summary, ["description"] = description, ["timeZone"] = timeZone }, null, ct);
        return new(body.GetProperty("id").GetString()!, summary, "owner", false);
    }

    /// <summary>Deletes a secondary calendar the app made (the disconnect dialog's second choice).</summary>
    internal Task DeleteCalendar(string token, string calendarId, CancellationToken ct) =>
        WriteAsync(HttpMethod.Delete, token, $"/calendars/{Uri.EscapeDataString(calendarId)}", null, null, ct);

    // ---------- plumbing ----------

    private Task<JsonElement> GetAsync(string token, string path, CancellationToken ct) => CallAsync(HttpMethod.Get, token, path, null, null, ct);
    private Task<JsonElement> WriteAsync(HttpMethod method, string token, string path, JsonObject? body, string? etag, CancellationToken ct) => CallAsync(method, token, path, body, etag, ct);

    private async Task<JsonElement> CallAsync(HttpMethod method, string token, string path, JsonObject? body, string? etag, CancellationToken ct, string? baseUrl = null)
    {
        using var req = new HttpRequestMessage(method, (baseUrl ?? endpoints.CalendarBase) + path);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (body is not null) req.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
        if (etag is not null) req.Headers.TryAddWithoutValidation("If-Match", etag);
        using var res = await SendAsync(req, ct);
        var json = await ReadAsync(res, ct);
        if (!res.IsSuccessStatusCode) throw new GoogleException(Classify(res.StatusCode, json), "call");
        return json;
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        try { return await http.SendAsync(req, ct); }
        catch (HttpRequestException) { throw new GoogleException(GoogleFailure.Unavailable, "network"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new GoogleException(GoogleFailure.Unavailable, "timeout"); }
    }

    private static async Task<JsonElement> ReadAsync(HttpResponseMessage res, CancellationToken ct)
    {
        string text;
        try { await res.Content.LoadIntoBufferAsync(MaxBodyBytes, ct); text = await res.Content.ReadAsStringAsync(ct); }
        catch (HttpRequestException) { throw new GoogleException(GoogleFailure.Other, "too_large"); }
        if (string.IsNullOrWhiteSpace(text)) return default;
        try { return JsonDocument.Parse(text).RootElement.Clone(); }
        catch (JsonException) { return default; }
    }

    /// <summary>Quota answers are 429 or 403 with a rate reason (ARCHITECTURE.md 3.2); any other 403 is a refusal.</summary>
    private static GoogleFailure Classify(HttpStatusCode status, JsonElement body)
    {
        var reason = "";
        if (body.ValueKind == JsonValueKind.Object && body.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.Object && e.TryGetProperty("errors", out var errs) && errs.ValueKind == JsonValueKind.Array && errs.GetArrayLength() > 0
            && errs[0].TryGetProperty("reason", out var r)) reason = r.GetString() ?? "";
        return (int)status switch
        {
            401 => GoogleFailure.Auth,
            403 when reason is "rateLimitExceeded" or "userRateLimitExceeded" or "quotaExceeded" => GoogleFailure.RateLimited,
            403 => GoogleFailure.Forbidden,
            429 => GoogleFailure.RateLimited,
            404 => GoogleFailure.NotFound,
            410 => GoogleFailure.Gone,
            412 => GoogleFailure.PreconditionFailed,
            >= 500 => GoogleFailure.Unavailable,
            _ => GoogleFailure.Other,
        };
    }
}

/// <summary>Reading and writing the JSON of an event (pure; tested).</summary>
public static class EventJson
{
    public const string AppMark = "calApp", EntryKey = "calEntry";

    public static GoogleEvent? TryParse(JsonElement e, TimeZoneInfo zone)
    {
        try { return Parse(e, zone); }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or KeyNotFoundException or OverflowException) { return null; }
    }

    /// <summary>Text from outside: control characters (also NUL) removed, at most <paramref name="max"/> characters.</summary>
    public static string Clean(string? text, int max = 500) => TextClean.Clean(text, max);

    public static GoogleEvent Parse(JsonElement e, TimeZoneInfo zone)
    {
        var id = e.GetProperty("id").GetString()!;
        if (id.Length is 0 or > 1024) throw new FormatException("event id");
        var status = e.TryGetProperty("status", out var st) ? st.GetString() ?? "confirmed" : "confirmed";
        if (status == "cancelled") return new(id, status, null, null, null, false, true, null, null, null);
        var (start, allDay) = Time(e.GetProperty("start"), zone);
        var (end, _) = Time(e.GetProperty("end"), zone);
        if (end <= start) end = allDay ? start.AddDays(1) : start.AddMinutes(1);
        string? cal = null;
        if (e.TryGetProperty("extendedProperties", out var ep) && ep.TryGetProperty("private", out var pr) && pr.TryGetProperty(EntryKey, out var ce)) cal = ce.GetString();
        return new(id, status, Clean(e.TryGetProperty("summary", out var s) ? s.GetString() : ""), start, end, allDay,
            !(e.TryGetProperty("transparency", out var tr) && tr.GetString() == "transparent"), e.TryGetProperty("etag", out var et) ? et.GetString() : null,
            e.TryGetProperty("updated", out var up) && DateTimeOffset.TryParse(up.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var u) ? u.ToUniversalTime() : null, cal);
    }

    private static (DateTimeOffset, bool) Time(JsonElement t, TimeZoneInfo zone)
    {
        if (t.TryGetProperty("dateTime", out var dt)) return (DateTimeOffset.Parse(dt.GetString()!, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime(), false);   // real Google sends offsets such as +01:00; the database takes UTC only
        var d = DateOnly.ParseExact(t.GetProperty("date").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        return (LocalMidnight(d, zone), true);
    }

    public static DateTimeOffset LocalMidnight(DateOnly d, TimeZoneInfo zone)
    {
        var local = d.ToDateTime(TimeOnly.MinValue);
        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    /// <summary>The body written to the own calendar: title, time, free/busy and two private marks. No note, no area, nothing else (ARCHITECTURE.md 2.2).</summary>
    public static JsonObject Body(Guid entryId, string title, DateTimeOffset start, DateTimeOffset end, bool allDay, bool busy, TimeZoneInfo zone, string zoneId)
    {
        JsonObject Moment(DateTimeOffset t)
        {
            if (!allDay) return new() { ["dateTime"] = t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), ["timeZone"] = zoneId };
            return new() { ["date"] = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, zone).DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
        }
        return new()
        {
            ["summary"] = title, ["start"] = Moment(start), ["end"] = Moment(end), ["transparency"] = busy ? "opaque" : "transparent",
            ["extendedProperties"] = new JsonObject { ["private"] = new JsonObject { [AppMark] = "1", [EntryKey] = entryId.ToString() } },
        };
    }
}

/// <summary>PKCE (RFC 7636): a random verifier kept in the flow row, and its S256 challenge sent to Google.</summary>
public static class Pkce
{
    public static string NewVerifier() => Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(48)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Challenge(string verifier) =>
        Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}

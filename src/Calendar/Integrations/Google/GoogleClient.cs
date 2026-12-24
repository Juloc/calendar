using Base.Core.Ics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Calendar.Fixed;

namespace Calendar.Google;

/// <summary>
/// Where the Google APIs of this app are (Calendar, and Tasks for the one-time read-in). The sign-in, token and revoke addresses are the base's (<c>OutsideProviders.Google</c>); the stand-in (GoogleStandIn) replaces these for tests and local runs.
/// </summary>
public sealed record GoogleUrls(string CalendarBase, string TasksBase)
{
    public static readonly GoogleUrls Real = new("https://www.googleapis.com/calendar/v3", "https://tasks.googleapis.com/tasks/v1");

    /// <param name="origin">The address the server itself reaches the stand-in at (it runs inside the app); the base's stand-in guard names it.</param>
    public static GoogleUrls StandIn(string origin) => new(origin + "/standin/google/calendar/v3", origin + "/standin/google/tasks/v1");
}

/// <summary>The scopes the app asks for and nothing else (ARCHITECTURE.md 2.1).</summary>
public static class GoogleScopes
{
    public const string CalendarList = "https://www.googleapis.com/auth/calendar.calendarlist.readonly";
    public const string EventsRead = "https://www.googleapis.com/auth/calendar.events.readonly";
    public const string AppCreated = "https://www.googleapis.com/auth/calendar.app.created";
    /// <summary>"See, create, change, and delete events on Google calendars you own": the write right for the person's own Google calendars (ARCHITECTURE.md 2.1). Never <c>calendar.events</c> or <c>calendar</c>.</summary>
    public const string EventsOwned = "https://www.googleapis.com/auth/calendar.events.owned";
    public static readonly string[] Wanted = [CalendarList, EventsRead, AppCreated, EventsOwned];
    /// <summary>
    /// Not asked for any more: the one-time read-in of Google Tasks waits for the todo app (docs/DECISIONS.md). The base refuses a grant with other scopes than <see cref="Wanted"/>, so a person's grant never holds it;
    /// the name stays for the code of the read-in that is not built into the app.
    /// </summary>
    public const string TasksRead = "https://www.googleapis.com/auth/tasks.readonly";

    public static bool HasTasks(string granted) => granted.Split(' ').Contains(TasksRead);
}

/// <summary>NotConnected: there is no token to use (the person is not connected, or must connect again); it is not an answer of Google.</summary>
public enum GoogleFailure { Auth, InvalidGrant, Forbidden, RateLimited, NotFound, Gone, PreconditionFailed, Unavailable, Other, NotConnected,
    /// <summary>409: an event with this id exists already (the insert was made before and its answer was lost).</summary>
    Duplicate }

/// <summary>A failed call, reduced to a fixed class. The text of Google's answer is never kept (it may carry names).</summary>
public sealed class GoogleException(GoogleFailure failure, string code) : Exception(code)
{
    public GoogleFailure Failure { get; } = failure;
}

/// <param name="DataOwner">The address of the one who owns a secondary calendar (Google sets it for secondary calendars only).</param>
public sealed record GoogleCalendarInfo(string Id, string Summary, string AccessRole, bool Primary, string? Description = null, int[]? DefaultReminders = null, string? BackgroundColor = null, string? DataOwner = null)
{
    /// <summary>
    /// The calendar is the person's own (rule A): their role is "owner" and they are its data owner, or it is their primary calendar. The role alone is not enough: a calendar of somebody else shared with the right to manage sharing lists as
    /// "owner" too. A secondary calendar without a named data owner is not taken as their own.
    /// </summary>
    public bool OwnedBy(string? account) => AccessRole == "owner" && (Primary || account is { Length: > 0 } && string.Equals(DataOwner, account, StringComparison.OrdinalIgnoreCase));
}
/// <param name="Extras">Place, note, colour, repeat and reminder (only the own calendar is read as series, see <see cref="GoogleClient.ListEventsAsync"/>).</param>
/// <param name="RecurringEventId">Set on one occurrence of a series that was changed or cancelled at Google (read as series): the id of the series, with <paramref name="OriginalDate"/>, the local date the occurrence had.</param>
public sealed record GoogleEvent(string Id, string Status, string? Title, DateTimeOffset? Start, DateTimeOffset? End, bool AllDay, bool Busy, string? Etag, DateTimeOffset? Updated, string? CalEntry,
    Calendar.Entries.EntryExtras? Extras = null, string? RecurringEventId = null, DateOnly? OriginalDate = null, DateTimeOffset? OriginalStart = null, string? Fixed = null, int Guests = 0)
{
    public bool Cancelled => Status == "cancelled";

    /// <summary>The event as Google sent it (null for one a full read did not list): what tells whether it is as the app left it.</summary>
    public JsonElement? Raw { get; init; }
}
/// <param name="Skipped">The ids of events on the page that could not be read. They exist at Google, so a full read must not take them for deleted.</param>
/// <param name="SkippedWithoutId">An event could not be read and had no id either: a full read cannot tell what is gone, so it removes nothing.</param>
public sealed record EventPage(List<GoogleEvent> Events, string? NextPageToken, string? NextSyncToken, List<string>? Skipped = null, bool SkippedWithoutId = false);

/// <summary>
/// The HTTP side of the Google APIs of this app (Calendar, and the reads of Tasks). The sign-in, the tokens and the revoke are the base's (<c>OutsideClient</c>); a token is handed in by the caller (<see cref="GoogleAccess"/>).
/// This class is the only place that sends anything but a plain read: the write calls <see cref="InsertEvent"/>, <see cref="PatchEvent"/>, <see cref="UpdateEvent"/>, <see cref="DeleteEvent"/>, <see cref="InsertCalendar"/>, <see cref="DeleteCalendar"/>.
/// The event writes are <c>internal</c> and called from <see cref="GoogleWriter"/> only, which takes the calendar from the person's own-calendar row
/// (a test scans the sources for both rules).
/// </summary>
public sealed class GoogleClient(HttpClient http, GoogleUrls endpoints)
{
    public GoogleUrls Endpoints => endpoints;

    // ---------- reads ----------

    public const int PageSize = 250, MaxPages = 20, MaxBodyBytes = 8 << 20;
    // never a name or an address: of the guests only whether an entry is the account itself, of the organizer only whether it is
    private const string EventFields = "items(id,status,summary,start,end,transparency,etag,updated,extendedProperties/private/calEntry,location,description,recurrence,colorId,reminders,recurringEventId,originalStartTime,eventType,organizer(self),locked,privateCopy,attendees(self),attendeesOmitted),nextPageToken,nextSyncToken";

    public async Task<List<GoogleCalendarInfo>> ListCalendarsAsync(string token, CancellationToken ct)
    {
        var list = new List<GoogleCalendarInfo>();
        string? page = null;
        var pages = 0;
        do
        {
            var body = await GetAsync(token, "/users/me/calendarList?minAccessRole=freeBusyReader&maxResults=250&fields=" + Uri.EscapeDataString("items(id,summary,summaryOverride,accessRole,primary,description,defaultReminders,backgroundColor,dataOwner),nextPageToken") + (page is null ? "" : "&pageToken=" + Uri.EscapeDataString(page)), ct);
            if (++pages > MaxPages) throw new GoogleException(GoogleFailure.Other, "too_many_calendars");
            if (body.TryGetProperty("items", out var items))
                foreach (var i in items.EnumerateArray())
                    list.Add(new(i.GetProperty("id").GetString()!, EventJson.Clean((i.TryGetProperty("summaryOverride", out var so) ? so.GetString() : null) ?? (i.TryGetProperty("summary", out var sm) ? sm.GetString() : null), 200),
                        i.TryGetProperty("accessRole", out var ar) ? ar.GetString()! : "reader", i.TryGetProperty("primary", out var p) && p.GetBoolean(),
                        i.TryGetProperty("description", out var ds) ? ds.GetString() : null, EventJson.DefaultReminders(i), Calendar.Views.CalendarColours.Clean(i.TryGetProperty("backgroundColor", out var bg) && bg.ValueKind == JsonValueKind.String ? bg.GetString() : null),
                        i.TryGetProperty("dataOwner", out var ow) && ow.ValueKind == JsonValueKind.String ? ow.GetString() : null));
            page = body.TryGetProperty("nextPageToken", out var np) ? np.GetString() : null;
        } while (page is not null);
        return list;
    }

    /// <summary>
    /// One page of events. With a sync token the parameters must match the first call (Google refuses others), so there are none besides it. The own calendar is read as series (<c>singleEvents=false</c>: the repeat, its dates taken out
    /// and the changed occurrences come as Google keeps them); the calendars that are only read as single instances, as before.
    /// </summary>
    public async Task<EventPage> ListEventsAsync(string token, string calendarId, string? syncToken, string? pageToken, TimeZoneInfo zone, bool asSeries, CancellationToken ct, int[]? defaultReminders = null, DateTimeOffset? timeMin = null)
    {
        // Google does not allow timeMin/timeMax together with a sync token (events.list reference), so only a full read (no token) is bounded: it starts at the window's start and the calendar's whole history is not paged through
        // (F7); a first request with timeMin still returns a nextSyncToken. The caller applies the window's end.
        var q = "singleEvents=" + (asSeries ? "false" : "true") + "&maxResults=" + PageSize + "&fields=" + Uri.EscapeDataString(EventFields) + (syncToken is null ? "" : "&syncToken=" + Uri.EscapeDataString(syncToken))
            + (syncToken is null && timeMin is { } since ? "&timeMin=" + Uri.EscapeDataString(since.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)) : "") + (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken));
        var body = await GetAsync(token, $"/calendars/{Uri.EscapeDataString(calendarId)}/events?{q}", ct);
        // an event that cannot be read (a date that overflows, a missing id) is skipped, never allowed to stop the calendar; its id is kept so a full read still counts it as there
        var events = new List<GoogleEvent>();
        var skipped = new List<string>();
        var withoutId = false;
        if (body.TryGetProperty("items", out var items))
            foreach (var e in items.EnumerateArray())
            {
                if (EventJson.TryParse(e, zone, defaultReminders) is { } ev) events.Add(ev);
                else if (EventJson.IdOf(e) is { } id) skipped.Add(id);
                else withoutId = true;
            }
        return new(events, body.TryGetProperty("nextPageToken", out var np) ? np.GetString() : null, body.TryGetProperty("nextSyncToken", out var ns) ? ns.GetString() : null, skipped, withoutId);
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
                foreach (var i in items.EnumerateArray()) if (i.TryGetProperty("id", out var id) && id.GetString() is { Length: > 0 and <= 300 } ident) all.Add((ident, IcsText.Clean(i.TryGetProperty("title", out var t) ? t.GetString() : "", 200)));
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
                        var title = IcsText.Clean(i.TryGetProperty("title", out var t) ? t.GetString() : "", 200);
                        if (id.Length is 0 or > 300 || title.Length == 0) continue;
                        DateOnly? due = i.TryGetProperty("due", out var du) && DateTimeOffset.TryParse(du.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dt) && dt.Year is >= 2000 and <= 2100 ? DateOnly.FromDateTime(dt.UtcDateTime) : null;   // only the date counts
                        all.Add(new(id, title, IcsText.Clean(i.TryGetProperty("notes", out var n) ? n.GetString() : "", 4000), due, i.TryGetProperty("status", out var s) && s.GetString() == "completed"));
                    }
                    catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException or FormatException) { /* an item that cannot be read is skipped */ }
                    if (all.Count >= max) return all;
                }
            page = body.ValueKind == JsonValueKind.Object && body.TryGetProperty("nextPageToken", out var np) ? np.GetString() : null;
        } while (page is not null && ++pages <= MaxPages);
        return all;
    }

    // ---------- writes (see the class remark) ----------

    /// <summary>The id is the client's (<see cref="EventId"/>): the same insert sent twice makes one event, the second answer is 409 (<see cref="GoogleFailure.Duplicate"/>).</summary>
    internal async Task<GoogleEvent> InsertEvent(string token, string calendarId, string eventId, JsonObject body, TimeZoneInfo zone, CancellationToken ct, string sendUpdates = Silent)
    {
        var withId = (JsonObject)body.DeepClone();
        withId["id"] = eventId;
        return EventJson.Parse(await WriteAsync(HttpMethod.Post, token, $"/calendars/{Uri.EscapeDataString(calendarId)}/events?sendUpdates={Updates(sendUpdates)}", withId, null, ct), zone);
    }

    /// <summary>
    /// Who Google tells of a write (events.insert, patch, delete: <c>sendUpdates</c>). Google's default is not "nobody", so every write of an event names it: <see cref="Silent"/> unless the person chose to inform the guests.
    /// </summary>
    public const string Silent = "none", Tell = "all";
    private static string Updates(string value) => value == Tell ? Tell : Silent;

    /// <summary>One event with every field Google has (a read), or null when there is none any more (404, 410). What the writer checks right before it writes.</summary>
    public async Task<JsonElement?> GetRawAsync(string token, string calendarId, string eventId, CancellationToken ct)
    {
        try { return await GetAsync(token, $"/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}", ct) is { ValueKind: JsonValueKind.Object } found ? found : throw new GoogleException(GoogleFailure.Other, "no_event"); }
        catch (GoogleException e) when (e.Failure is GoogleFailure.NotFound or GoogleFailure.Gone) { return null; }
    }

    /// <summary>events.move: the event goes to another calendar of the same account, with its id, its guests and everything it holds.</summary>
    internal async Task<GoogleEvent> MoveEvent(string token, string calendarId, string eventId, string destination, string sendUpdates, TimeZoneInfo zone, CancellationToken ct) =>
        EventJson.Parse(await WriteAsync(HttpMethod.Post, token, $"/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}/move?destination={Uri.EscapeDataString(destination)}&sendUpdates={Updates(sendUpdates)}", null, null, ct), zone);

    /// <summary>A PATCH with the fields of <paramref name="body"/> only, on the version <paramref name="etag"/> (412 when it is another by now).</summary>
    internal async Task<GoogleEvent> PatchEvent(string token, string calendarId, string eventId, JsonObject body, string? etag, string sendUpdates, TimeZoneInfo zone, CancellationToken ct) =>
        EventJson.Parse(await WriteAsync(HttpMethod.Patch, token, $"/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}?sendUpdates={Updates(sendUpdates)}", body, etag, ct), zone);

    /// <summary>PATCH, not PUT: only the fields in the body change; what Google keeps on the event besides (guests, other private properties, the video call) stays (F4).</summary>
    internal Task<GoogleEvent> UpdateEvent(string token, string calendarId, string eventId, JsonObject body, string? etag, TimeZoneInfo zone, CancellationToken ct, string sendUpdates = Silent) =>
        PatchEvent(token, calendarId, eventId, body, etag, sendUpdates, zone, ct);

    /// <summary>One event as Google holds it (a read; a deleted event comes back with status "cancelled").</summary>
    public async Task<GoogleEvent> GetEventAsync(string token, string calendarId, string eventId, TimeZoneInfo zone, CancellationToken ct) =>
        EventJson.Parse(await GetAsync(token, $"/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}", ct), zone);

    /// <summary>Whether the calendar is still in the person's list (a read: calendarList.get). False only for a 404.</summary>
    public async Task<bool> CalendarExistsAsync(string token, string calendarId, CancellationToken ct)
    {
        try { await GetAsync(token, $"/users/me/calendarList/{Uri.EscapeDataString(calendarId)}?fields=id", ct); return true; }
        catch (GoogleException e) when (e.Failure == GoogleFailure.NotFound) { return false; }
    }

    /// <summary>The id an entry's event gets at Google: the entry's id as 32 lowercase hex characters (valid base32hex, as events.insert demands). The same entry always has the same event id.</summary>
    public static string EventId(Guid entryId) => entryId.ToString("N");

    internal Task DeleteEvent(string token, string calendarId, string eventId, CancellationToken ct, string sendUpdates = Silent, string? etag = null) =>
        WriteAsync(HttpMethod.Delete, token, $"/calendars/{Uri.EscapeDataString(calendarId)}/events/{Uri.EscapeDataString(eventId)}?sendUpdates={Updates(sendUpdates)}", null, etag, ct);

    /// <summary>Creates a secondary calendar. Allowed by the scope calendar.app.created.</summary>
    internal async Task<GoogleCalendarInfo> InsertCalendar(string token, string summary, string description, string timeZone, CancellationToken ct)
    {
        var body = await WriteAsync(HttpMethod.Post, token, "/calendars", new JsonObject { ["summary"] = summary, ["description"] = description, ["timeZone"] = timeZone }, null, ct);
        return new(body.GetProperty("id").GetString()!, summary, "owner", false);
    }

    /// <summary>Renames a secondary calendar the app made (calendar.app.created).</summary>
    internal Task RenameCalendar(string token, string calendarId, string summary, CancellationToken ct) =>
        WriteAsync(HttpMethod.Patch, token, $"/calendars/{Uri.EscapeDataString(calendarId)}", new JsonObject { ["summary"] = summary }, null, ct);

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
            409 => GoogleFailure.Duplicate,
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

    public static GoogleEvent? TryParse(JsonElement e, TimeZoneInfo zone, int[]? defaultReminders = null)
    {
        try { return Parse(e, zone, defaultReminders); }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidOperationException or KeyNotFoundException or OverflowException) { return null; }
    }

    /// <summary>The id of an event that may not be readable otherwise; null when there is none that <see cref="Parse"/> would take.</summary>
    public static string? IdOf(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 and <= 1024 } s ? s : null;

    /// <summary>The minutes of the popups of a calendar's <c>defaultReminders</c>.</summary>
    public static int[] DefaultReminders(JsonElement calendar) =>
        calendar.TryGetProperty("defaultReminders", out var dr) ? Minutes(dr, popupOnly: true) : [];

    /// <summary>The reminder minutes of a list Google writes: in range, each once, in order, at most five.</summary>
    private static int[] Minutes(JsonElement list, bool popupOnly = false)
    {
        var minutes = new SortedSet<int>();
        if (list.ValueKind == JsonValueKind.Array)
            foreach (var o in list.EnumerateArray())
                if (o.ValueKind == JsonValueKind.Object && (!popupOnly || o.TryGetProperty("method", out var me) && me.GetString() == "popup")
                    && o.TryGetProperty("minutes", out var mi) && mi.ValueKind == JsonValueKind.Number && mi.TryGetInt32(out var m) && m is >= 0 and <= Calendar.Entries.EntryRules.MaxRemindMinutes) minutes.Add(m);
        return [.. minutes.Take(Calendar.Entries.EntryRules.MaxReminders)];
    }

    /// <summary>Text from outside: control characters (also NUL) removed, at most <paramref name="max"/> characters.</summary>
    public static string Clean(string? text, int max = 500) => IcsText.Clean(text, max);

    public static GoogleEvent Parse(JsonElement e, TimeZoneInfo zone, int[]? defaultReminders = null)
    {
        var id = e.GetProperty("id").GetString()!;
        if (id.Length is 0 or > 1024) throw new FormatException("event id");
        var status = e.TryGetProperty("status", out var st) ? st.GetString() ?? "confirmed" : "confirmed";
        if (status == "cancelled")
        {
            var (rid, orig, origStart) = Original(e, zone);
            return new(id, status, null, null, null, false, true, null, null, null, null, rid, orig, origStart) { Raw = e.Clone() };
        }
        var (start, allDay) = Time(e.GetProperty("start"), zone);
        var (end, _) = Time(e.GetProperty("end"), zone);
        if (end <= start) end = allDay ? start.AddDays(1) : start.AddMinutes(1);
        string? cal = null;
        if (e.TryGetProperty("extendedProperties", out var ep) && ep.TryGetProperty("private", out var pr) && pr.TryGetProperty(EntryKey, out var ce)) cal = ce.GetString();
        var (recurringId, originalDate, originalStart) = Original(e, zone);
        var (notTheirs, guests) = Calendar.Google.WriteRules.Facts(e);
        return new(id, status, Clean(e.TryGetProperty("summary", out var s) ? s.GetString() : ""), start, end, allDay,
            !(e.TryGetProperty("transparency", out var tr) && tr.GetString() == "transparent"), e.TryGetProperty("etag", out var et) ? et.GetString() : null,
            e.TryGetProperty("updated", out var up) && DateTimeOffset.TryParse(up.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var u) ? u.ToUniversalTime() : null, cal,
            Extras(e, zone, defaultReminders), recurringId, originalDate, originalStart, notTheirs, guests) { Raw = e.Clone() };
    }

    /// <summary>For one occurrence of a series: the id of the series and the local date the occurrence had; otherwise (null, null).</summary>
    private static (string?, DateOnly?, DateTimeOffset?) Original(JsonElement e, TimeZoneInfo zone)
    {
        if (!e.TryGetProperty("recurringEventId", out var r) || r.ValueKind != JsonValueKind.String || r.GetString() is not { Length: > 0 and <= 1024 } rid) return (null, null, null);
        DateOnly? date = null;
        DateTimeOffset? start = null;
        if (e.TryGetProperty("originalStartTime", out var o) && o.ValueKind == JsonValueKind.Object)
        {
            try { var (t, _) = Time(o, zone); start = t; date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, zone).DateTime); }
            catch (Exception ex) when (ex is FormatException or KeyNotFoundException or InvalidOperationException) { }
        }
        return (rid, date, start);
    }

    /// <summary>Place, note, colour, repeat and reminder of an event, bounded like the person's own input (text from outside is cleaned).</summary>
    public static Calendar.Entries.EntryExtras Extras(JsonElement e, TimeZoneInfo zone, int[]? defaultReminders = null)
    {
        string? Text(string name, int max) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && IcsText.Clean(v.GetString(), max) is { Length: > 0 } t ? t : null;
        string? color = null, googleColor = null;
        if (e.TryGetProperty("colorId", out var ci) && ci.ValueKind == JsonValueKind.String && ci.GetString() is { } cid)
        {
            if (ColorNames.TryGetValue(cid, out var cn)) color = cn;
            else if (ShownAs.TryGetValue(cid, out var near)) { color = near; googleColor = cid; }     // shown as the nearest colour of the app; the id is kept so a save without a colour change writes it back
        }
        string? rule = null; DateOnly[] ex = [];
        if (e.TryGetProperty("recurrence", out var rec) && rec.ValueKind == JsonValueKind.Array)
            (rule, ex) = Calendar.Entries.Recurrence.FromGoogleLines(rec.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!), zone.Id);
        int[] reminders = [];
        var useDefault = e.TryGetProperty("reminders", out var rd) && rd.ValueKind == JsonValueKind.Object && rd.TryGetProperty("useDefault", out var ud0) && ud0.ValueKind == JsonValueKind.True;
        if (useDefault) reminders = defaultReminders ?? [];
        else if (e.TryGetProperty("reminders", out var rm) && rm.ValueKind == JsonValueKind.Object && rm.TryGetProperty("overrides", out var ov)) reminders = Minutes(ov);
        // a note keeps its line breaks: each line is cleaned on its own
        string? notes = null;
        if (e.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String && d.GetString() is { } raw)
        {
            var joined = string.Join('\n', raw.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Take(200).Select(l => IcsText.Clean(l, Calendar.Entries.EntryRules.MaxNotes))).Trim('\n', ' ');
            notes = joined.Length == 0 ? null : joined.Length > Calendar.Entries.EntryRules.MaxNotes ? joined[..Calendar.Entries.EntryRules.MaxNotes] : joined;
        }
        return new(Text("location", Calendar.Entries.EntryRules.MaxLocation), notes, color, rule, ex, reminders, googleColor, useDefault);
    }

    // the names of the colours of the app and the ids Google knows them by (events.colors)
    private static readonly Dictionary<string, string> ColorIds = new() { ["tomato"] = "11", ["tangerine"] = "6", ["banana"] = "5", ["basil"] = "10", ["peacock"] = "7", ["blueberry"] = "9", ["grape"] = "3", ["graphite"] = "8" };
    // the Google colours the app has no name for, shown as the nearest one (display only)
    private static readonly Dictionary<string, string> ShownAs = new() { ["1"] = "grape", ["2"] = "basil", ["4"] = "tomato" };
    private static readonly Dictionary<string, string> ColorNames = ColorIds.ToDictionary(x => x.Value, x => x.Key);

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

    /// <summary>
    /// The body written to the own calendar: the fields the app owns (title, time, free/busy, the place, note, colour, reminder and repeat of <paramref name="extras"/>) and two private marks. An insert sends it whole;
    /// a PATCH (<paramref name="patch"/>) sends the same fields and nothing else, so what Google keeps on the event stays. In a PATCH a time of the other kind (a date for a time and the reverse) is removed explicitly, as the merge would keep it.
    /// </summary>
    public static JsonObject Body(Guid entryId, string title, DateTimeOffset start, DateTimeOffset end, bool allDay, bool busy, TimeZoneInfo zone, string zoneId, Calendar.Entries.EntryExtras? extras = null, bool patch = false)
    {
        JsonObject Moment(DateTimeOffset t)
        {
            if (!allDay)
            {
                var timed = new JsonObject { ["dateTime"] = t.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), ["timeZone"] = zoneId };
                if (patch) timed["date"] = null;
                return timed;
            }
            var day = new JsonObject { ["date"] = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(t, zone).DateTime).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            if (patch) { day["dateTime"] = null; day["timeZone"] = null; }
            return day;
        }
        var body = new JsonObject
        {
            ["summary"] = title, ["start"] = Moment(start), ["end"] = Moment(end), ["transparency"] = busy ? "opaque" : "transparent",
            ["extendedProperties"] = new JsonObject { ["private"] = new JsonObject { [AppMark] = "1", [EntryKey] = entryId.ToString() } },
        };
        if (extras is null) return body;
        // what is empty is written empty (and null removes the field in a PATCH), so a place taken away here is taken away at Google too
        body["location"] = extras.Location ?? "";
        body["description"] = extras.Notes ?? "";
        // a colour Google has and the app shows as another stays as it was while the person did not change it (GoogleColor is cleared by a change)
        body["colorId"] = extras.GoogleColor is { } g && ShownAs.ContainsKey(g) ? g : extras.Color is { } c && ColorIds.TryGetValue(c, out var id) ? id : null;
        // a PATCH merges: own reminders are taken away by name when the default ones come back
        body["reminders"] = extras.RemindDefault ? patch ? new JsonObject { ["useDefault"] = true, ["overrides"] = null } : new JsonObject { ["useDefault"] = true }
            : new JsonObject { ["useDefault"] = false, ["overrides"] = new JsonArray(extras.Reminders.Select(m => (JsonNode?)new JsonObject { ["method"] = "popup", ["minutes"] = m }).ToArray()) };
        body["recurrence"] = extras.Recur is { } r ? new JsonArray(Calendar.Entries.Recurrence.GoogleLines(r, extras.Exdates, start, allDay, zoneId).Select(x => (JsonNode?)JsonValue.Create(x)).ToArray()) : null;
        return body;
    }
}

using System.Net;
using System.Net.Http.Headers;
using Base.Accounts;

namespace Calendar.TodoLine;

/// <summary>The HTTP client the calls to To-Do's door go through (a test replaces it by one that answers in memory). No redirect is followed (the key must reach only the address it was given for), a time limit.</summary>
public sealed record TodoHttp(HttpClient Client)
{
    public static TodoHttp Create() => new(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(20) });
}

/// <summary>Why a read of the door gave nothing. Fixed codes: the other side's own words never leave this class (they would be logged and shown).</summary>
public enum TodoFailure { None, Unreachable, Refused, Expired, Bad, TooLarge }

/// <summary>What the person sends as a task (To-Do's <c>POST /api/v1/items</c>, ARCHITECTURE.md section 9): <c>Ref</c> is the sheet's own id, so a repeat of the same press answers the same item.</summary>
public sealed record TodoTask(string Sub, string Ref, string Title, string? DueOn = null, string? DueTime = null, string? Note = null);

/// <summary>The answer of the door to a task, as a fixed code (404: the person's switch is off or unknown; 400: a field is wrong; 409: the ref is taken by something else; 401/403: the key is refused).</summary>
public enum TodoSend { Sent, Off, Invalid, Taken, Refused, Unreachable }

/// <summary>The answer of the door to a report of progress, as a fixed code (403: the person's switch is off; 404: no such item; 409: it changed there; 503 and anything else: not reachable).</summary>
public enum TodoReport { Ok, Off, Gone, Changed, Invalid, Refused, Unreachable }

/// <summary><c>State</c> is what To-Do holds now, <c>Changed</c> whether anything was written.</summary>
public sealed record TodoProgress(TodoReport Result, string? State = null, bool Changed = false);

/// <summary>
/// Reads <c>GET /api/v1/plannable</c> of To-Do (its ARCHITECTURE.md, section 9). The key is sent only to the address of its own connection (<see cref="AppConnection.Base"/>), as a bearer. The answer is read up to <see cref="MaxBytes"/> and handed
/// to <see cref="TodoRules.Map"/>; whatever goes wrong comes back as a <see cref="TodoFailure"/>.
/// </summary>
public sealed class TodoClient(TodoHttp http)
{
    public const int MaxBytes = 8 << 20;
    /// <summary>The whole read, the body too, must be over in this time (HttpClient's own timeout ends when the headers arrive).</summary>
    public static readonly TimeSpan ReadLimit = TimeSpan.FromSeconds(20);
    private readonly TimeSpan _limit = ReadLimit;
    public TodoClient(TodoHttp http, TimeSpan limit) : this(http) => _limit = limit;

    public async Task<(TodoBatch? Batch, TodoFailure Failure)> ReadAsync(AppConnection link, string? since, CancellationToken ct)
    {
        if (!Uri.TryCreate(link.Base.TrimEnd('/') + "/api/v1/plannable" + (string.IsNullOrEmpty(since) ? "" : "?since=" + Uri.EscapeDataString(since)), UriKind.Absolute, out var url)
            || url.Scheme is not ("https" or "http") || string.IsNullOrEmpty(link.Key)) return (null, TodoFailure.Bad);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_limit);
        var token = limit.Token;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", link.Key);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var res = await http.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, token);
            if (res.StatusCode == (HttpStatusCode)410) return (null, TodoFailure.Expired);
            if (res.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden) return (null, TodoFailure.Refused);
            if (res.StatusCode == HttpStatusCode.RequestEntityTooLarge) return (null, TodoFailure.TooLarge);
            if (!res.IsSuccessStatusCode) return (null, TodoFailure.Unreachable);
            if (res.Content.Headers.ContentLength > MaxBytes) return (null, TodoFailure.TooLarge);
            await using var stream = await res.Content.ReadAsStreamAsync(token);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int n;
            while ((n = await stream.ReadAsync(chunk, token)) > 0)
            {
                if (buffer.Length + n > MaxBytes) return (null, TodoFailure.TooLarge);
                buffer.Write(chunk, 0, n);
            }
            return TodoRules.Map(System.Text.Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length)) is { } batch ? (batch, TodoFailure.None) : (null, TodoFailure.Bad);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException && !ct.IsCancellationRequested) { return (null, TodoFailure.Unreachable); }
    }

    /// <summary>Sends one task to <c>POST /api/v1/items</c>. Same safety as the read: the key goes only to <see cref="AppConnection.Base"/>, no redirect, a time limit, and only a fixed code comes back (the other side's words are never read).</summary>
    public async Task<TodoSend> SendTaskAsync(AppConnection link, TodoTask task, CancellationToken ct)
    {
        if (!Uri.TryCreate(link.Base.TrimEnd('/') + "/api/v1/items", UriKind.Absolute, out var url)
            || url.Scheme is not ("https" or "http") || string.IsNullOrEmpty(link.Key)) return TodoSend.Unreachable;
        try
        {
            var body = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, string?> { ["sub"] = task.Sub, ["ref"] = task.Ref, ["title"] = task.Title, ["dueOn"] = task.DueOn, ["dueTime"] = task.DueTime, ["note"] = task.Note }
                .Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value));
            using var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", link.Key);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var res = await http.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            return res.StatusCode switch
            {
                HttpStatusCode.OK => TodoSend.Sent,
                HttpStatusCode.NotFound => TodoSend.Off,
                HttpStatusCode.BadRequest => TodoSend.Invalid,
                HttpStatusCode.Conflict => TodoSend.Taken,
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => TodoSend.Refused,
                _ => TodoSend.Unreachable,
            };
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException && !ct.IsCancellationRequested) { return TodoSend.Unreachable; }
    }

    /// <summary>
    /// <c>PUT /api/v1/items/{id}/{occurrence|-}/progress</c> (ARCHITECTURE.md of To-Do, section 9): <c>planned</c> (with or without a span), <c>done</c> or <c>undone</c>. Same safety as the read; of the answer only <c>state</c> and
    /// <c>changed</c> are read.
    /// </summary>
    public async Task<TodoProgress> ReportAsync(AppConnection link, Guid item, string occurrence, string sub, string state, CancellationToken ct, DateTimeOffset? at = null, DateTimeOffset? start = null, DateTimeOffset? end = null)
    {
        if (!Uri.TryCreate(link.Base.TrimEnd('/') + "/api/v1/items/" + item.ToString("D") + "/" + Uri.EscapeDataString(occurrence) + "/progress", UriKind.Absolute, out var url)
            || url.Scheme is not ("https" or "http") || string.IsNullOrEmpty(link.Key)) return new(TodoReport.Unreachable);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_limit);
        try
        {
            var body = new Dictionary<string, object> { ["sub"] = sub, ["state"] = state };
            if (at is { } a) body["at"] = a;
            if (start is { } s) body["start"] = s;
            if (end is { } e) body["end"] = e;
            using var req = new HttpRequestMessage(HttpMethod.Put, url) { Content = new StringContent(System.Text.Json.JsonSerializer.Serialize(body), System.Text.Encoding.UTF8, "application/json") };
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", link.Key);
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            using var res = await http.Client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            switch (res.StatusCode)
            {
                case HttpStatusCode.OK: break;
                case HttpStatusCode.Forbidden: return new(TodoReport.Off);
                case HttpStatusCode.Unauthorized: return new(TodoReport.Refused);
                case HttpStatusCode.NotFound: return new(TodoReport.Gone);
                case HttpStatusCode.Conflict: return new(TodoReport.Changed);
                case HttpStatusCode.BadRequest: return new(TodoReport.Invalid);
                default: return new(TodoReport.Unreachable);
            }
            if (res.Content.Headers.ContentLength > 4096) return new(TodoReport.Unreachable);
            var buffer = new byte[4096];
            await using var stream = await res.Content.ReadAsStreamAsync(limit.Token);
            var n = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, limit.Token);
            using var doc = System.Text.Json.JsonDocument.Parse(buffer.AsMemory(0, n));
            var root = doc.RootElement;
            return root.ValueKind == System.Text.Json.JsonValueKind.Object && root.TryGetProperty("state", out var st) && st.ValueKind == System.Text.Json.JsonValueKind.String
                ? new(TodoReport.Ok, st.GetString(), root.TryGetProperty("changed", out var ch) && ch.ValueKind == System.Text.Json.JsonValueKind.True)
                : new(TodoReport.Unreachable);
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException or System.Text.Json.JsonException && !ct.IsCancellationRequested) { return new(TodoReport.Unreachable); }
    }
}
